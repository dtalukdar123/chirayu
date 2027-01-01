using System.Data;
using Dapper;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Scm;

/// <summary>
/// Change 097: purchase.
///   Purchase request (PRQ)  a store asks Purchase to buy items.
///   Purchase order (PO)     to one vendor; quantities in purchase packs, rate per pack before GST, discount %, free packs.
///                           CGST + SGST, or IGST when the vendor is in another state. Saved as a draft, then sent for approval.
///   PO approval             levels by PO value (scm.PoApprovalLevel): every active level whose "from amount" the PO reaches,
///                           one after another, each by its role. A rejection sends the PO back to draft with the reason.
///   Goods receipt (GRN)     against an approved PO: vendor invoice, batch, expiry, MRP; stock goes into the PO's store.
///                           Cost per issue unit includes GST and spreads free packs (GST on medicines is not claimed back).
///   Purchase return (PRT)   stock sent back to the vendor: a debit note.
/// </summary>
public sealed partial class ScmService
{
    public sealed record PrLineIn(int ItemId, decimal Qty, string? Remarks);
    public sealed record PrIn(int StoreId, string? Priority, DateOnly? NeededBy, string? Remarks, List<PrLineIn>? Lines);
    public sealed record PoLineIn(int ItemId, decimal Qty, decimal? FreeQty, decimal Rate, decimal? DiscountPercent, long? PrId, short? PrLineNum, string? Remarks);
    public sealed record PoIn(long? Id, int VendorId, int StoreId, DateOnly? DeliveryBy, string? PaymentTerms, string? Remarks, List<PoLineIn>? Lines);
    public sealed record DecisionIn(bool Approve, string? Note);
    public sealed record GrnLineIn(short PoLineNum, string? BatchNo, DateOnly? Expiry, decimal Qty, decimal? FreeQty, decimal? Rate, decimal? DiscountPercent, decimal? MrpPerPack);
    public sealed record GrnIn(long PoId, string? InvoiceNo, DateOnly? InvoiceDate, decimal InvoiceAmount, string? Remarks, List<GrnLineIn>? Lines);
    public sealed record PurchaseReturnLineIn(long BatchId, decimal Qty, string? ReasonCode);
    public sealed record PurchaseReturnIn(int StoreId, int? VendorId, string? Reason, List<PurchaseReturnLineIn>? Lines);

    private static decimal M2(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

    private static async Task<string[]> RolesOf(SqlConnection c, IDbTransaction? tx, string username) =>
        (await c.QueryAsync<string>(@"SELECT r.Code FROM sec.UserRole ur JOIN sec.Role r ON r.RoleId = ur.RoleId JOIN sec.AppUser u ON u.UserId = ur.UserId WHERE u.Username = @username",
            new { username }, tx)).ToArray();

    private sealed class GrnPoLine
    {
        public int ItemId { get; set; } public string Name { get; set; } = ""; public int Pack { get; set; } public bool BatchCtl { get; set; } public bool ExpCtl { get; set; }
        public bool Saleable { get; set; } public decimal Qty { get; set; } public decimal Free { get; set; } public decimal Rate { get; set; } public decimal Pct { get; set; }
        public decimal Gst { get; set; } public decimal RQty { get; set; } public decimal RFree { get; set; }
    }

    /// <summary>The facility's state (CGST + SGST or IGST) and the approval levels.</summary>
    public async Task<object> PurchaseSetupAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var f = await c.QuerySingleOrDefaultAsync("SELECT Name AS name, StateCode AS stateCode, Gstin AS gstin, AddressLine AS address, City AS city, DrugLicenceNo AS drugLicence FROM core.Facility WHERE FacilityId = @facilityId", new { facilityId });
        var levels = await c.QueryAsync("SELECT LevelNo AS levelNo, Name AS name, RoleCode AS roleCode, FromAmount AS fromAmount FROM scm.PoApprovalLevel WHERE FacilityId = @facilityId AND IsActive = 1 ORDER BY LevelNo", new { facilityId });
        return new { facility = f, levels };
    }

    public async Task CheckAccessAsync(int storeId, int facilityId, string by, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        await CheckStoreAccess(c, null, storeId, facilityId, by, allStores);
    }

    // ================================================================== items for purchase

    /// <summary>Items with the stock in the store (issue units), reorder level, pack, GST and the last purchase rate (per pack).</summary>
    public async Task<IEnumerable<dynamic>> PurchaseItemsAsync(int storeId, string? q, int facilityId)
    {
        var term = Clean(q, 60);
        if (term is null || term.Length < 2) return Array.Empty<object>();
        await using var c = await _db.OpenAsync();
        var ids = await ItemFinder.FindAsync(c, term, 60, "i.IsActive = 1 AND i.ItemStatus <> 'NO_PURCHASE'");
        if (ids.Count == 0) return Array.Empty<object>();
        return await c.QueryAsync(@"
            SELECT TOP 30 i.ItemId AS id, i.Code AS code, i.Name AS name, i.GenericName AS generic, i.PurchaseUom AS purchaseUom, i.PackSize AS packSize, i.IssueUom AS issueUom,
                   i.GstPercent AS gstPercent,
                   ISNULL((SELECT SUM(b.Qty) FROM scm.StockBatch b WHERE b.StoreId = @storeId AND b.ItemId = i.ItemId), 0) AS stock,
                   COALESCE(l.ReorderLevel, i.ReorderLevel) AS reorderLevel, COALESCE(l.MaxLevel, i.MaxLevel) AS maxLevel,
                   lr.Rate AS lastRate, lr.VendorName AS lastVendor, lr.InvoiceDate AS lastDate
              FROM OPENJSON(@ids) j JOIN scm.Item i ON i.ItemId = CAST(j.[value] AS int)
              LEFT JOIN scm.ItemStoreLevel l ON l.StoreId = @storeId AND l.ItemId = i.ItemId
              OUTER APPLY (SELECT TOP 1 gl.Rate, v.Name AS VendorName, g.InvoiceDate FROM scm.GrnLine gl JOIN scm.Grn g ON g.GrnId = gl.GrnId JOIN scm.Vendor v ON v.VendorId = g.VendorId
                            WHERE gl.ItemId = i.ItemId AND g.FacilityId = @facilityId ORDER BY g.GrnId DESC) lr
             ORDER BY CAST(j.[key] AS int)", new { storeId, facilityId, ids = System.Text.Json.JsonSerializer.Serialize(ids) });
    }

    // ================================================================== purchase requests

    public async Task<object> CreatePrAsync(PrIn b, int facilityId, string by, bool allStores)
    {
        var priority = (b.Priority ?? "NORMAL").Trim().ToUpperInvariant();
        if (priority is not ("NORMAL" or "URGENT")) throw Invalid("priority", "Normal or urgent");
        var lines = (b.Lines ?? new()).Where(x => x.Qty != 0).ToList();
        if (lines.Count == 0) throw Invalid("lines", "Add the items to buy");
        if (lines.Count > 200) throw Invalid("lines", "Up to 200 items");
        if (lines.Any(x => x.Qty <= 0 || Q3(x.Qty) != x.Qty)) throw Invalid("lines", "Enter the quantity in purchase packs");
        if (lines.GroupBy(x => x.ItemId).Any(g => g.Count() > 1)) throw Invalid("lines", "Each item once");
        if (b.NeededBy is { } nb && nb < Today) throw Invalid("neededBy", "Needed by cannot be in the past");
        await using var c = await _db.OpenAsync();
        await CheckStoreAccess(c, null, b.StoreId, facilityId, by, allStores);
        var itemIds = lines.Select(x => x.ItemId).ToArray();
        if ((await c.QueryAsync<int>("SELECT ItemId FROM scm.Item WHERE ItemId IN @itemIds AND IsActive = 1 AND ItemStatus <> 'NO_PURCHASE'", new { itemIds })).Count() != itemIds.Length)
            throw Invalid("lines", "An item on the request cannot be bought. Remove it.");
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var fy = FinancialYear;
        var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "SPR");
        var id = await c.ExecuteScalarAsync<long>(@"INSERT scm.PurchaseRequest (PrNo, FacilityId, StoreId, Priority, NeededBy, Remarks, CreatedBy) OUTPUT INSERTED.PrId
            VALUES (@no, @facilityId, @StoreId, @priority, @nb, @remarks, @by)", new { no, facilityId, b.StoreId, priority, nb = b.NeededBy?.ToDateTime(TimeOnly.MinValue), remarks = Clean(b.Remarks, 300), by }, tx);
        short n = 0;
        foreach (var l in lines)
            await c.ExecuteAsync("INSERT scm.PurchaseRequestLine (PrId, LineNum, ItemId, Qty, Remarks) VALUES (@id, @n, @ItemId, @Qty, @r)", new { id, n = ++n, l.ItemId, l.Qty, r = Clean(l.Remarks, 200) }, tx);
        await Audit(c, tx, "scm.PurchaseRequest", no, "C", null, new { b.StoreId, priority, lines = lines.Count }, by);
        await tx.CommitAsync();
        return await PrAsync(id, facilityId);
    }

    private const string PrHeadSql = @"SELECT r.PrId AS id, r.PrNo AS prNo, r.StoreId AS storeId, s.Name AS storeName, r.Priority AS priority, r.NeededBy AS neededBy, r.Status AS status,
               r.Remarks AS remarks, r.CreatedAt AS createdAt, r.CreatedBy AS createdBy, r.ClosedAt AS closedAt, r.ClosedBy AS closedBy, r.CloseReason AS closeReason,
               (SELECT COUNT(*) FROM scm.PurchaseRequestLine l WHERE l.PrId = r.PrId) AS lineCount
          FROM scm.PurchaseRequest r JOIN scm.Store s ON s.StoreId = r.StoreId";

    /// <summary>storeId empty: all stores (purchase department). status: open, done, all.</summary>
    public async Task<IEnumerable<dynamic>> PrsAsync(int? storeId, string? status, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var st = status switch { "done" => "AND r.Status IN ('ORDERED', 'CLOSED', 'CANCELLED') AND r.CreatedAt >= DATEADD(day, -90, SYSUTCDATETIME())", "all" => "AND r.CreatedAt >= DATEADD(day, -90, SYSUTCDATETIME())", _ => "AND r.Status IN ('SUBMITTED', 'PARTIAL')" };
        return await c.QueryAsync(PrHeadSql + $" WHERE r.FacilityId = @facilityId AND (@storeId IS NULL OR r.StoreId = @storeId) {st} ORDER BY CASE WHEN r.Priority = 'URGENT' AND r.Status IN ('SUBMITTED', 'PARTIAL') THEN 0 ELSE 1 END, r.PrId DESC",
            new { facilityId, storeId });
    }

    public async Task<object> PrAsync(long id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var head = await c.QuerySingleOrDefaultAsync(PrHeadSql + " WHERE r.PrId = @id AND r.FacilityId = @facilityId", new { id, facilityId }) ?? throw new NotFound("Purchase request not found");
        int storeId = head.storeId;
        var lines = await c.QueryAsync(@"SELECT l.LineNum AS lineNum, l.ItemId AS itemId, i.Name AS itemName, i.Code AS itemCode, i.PurchaseUom AS purchaseUom, i.PackSize AS packSize,
                   i.GstPercent AS gstPercent, l.Qty AS qty, l.OrderedQty AS orderedQty, l.Remarks AS remarks,
                   ISNULL((SELECT SUM(b.Qty) FROM scm.StockBatch b WHERE b.StoreId = @storeId AND b.ItemId = l.ItemId), 0) AS stock,
                   (SELECT TOP 1 gl.Rate FROM scm.GrnLine gl WHERE gl.ItemId = l.ItemId ORDER BY gl.GrnId DESC) AS lastRate
              FROM scm.PurchaseRequestLine l JOIN scm.Item i ON i.ItemId = l.ItemId WHERE l.PrId = @id ORDER BY l.LineNum", new { id, storeId });
        var orders = await c.QueryAsync(@"SELECT DISTINCT o.PoId AS id, o.PoNo AS poNo, o.Status AS status, v.Name AS vendorName FROM scm.PurchaseOrderLine pl
              JOIN scm.PurchaseOrder o ON o.PoId = pl.PoId JOIN scm.Vendor v ON v.VendorId = o.VendorId WHERE pl.PrId = @id", new { id });
        return new { head, lines, orders };
    }

    public async Task EndPrAsync(long id, bool cancel, string? reason, int facilityId, string by, bool allStores, bool purchase)
    {
        var why = Clean(reason, 200) ?? throw Invalid("reason", "Give the reason");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var r = await c.QuerySingleOrDefaultAsync<(string No, int StoreId, string Status)>("SELECT PrNo, StoreId, Status FROM scm.PurchaseRequest WITH (UPDLOCK) WHERE PrId = @id AND FacilityId = @facilityId", new { id, facilityId }, tx);
        if (r.No is null) throw new NotFound("Purchase request not found");
        if (!purchase) await CheckStoreAccess(c, tx, r.StoreId, facilityId, by, allStores);
        if (r.Status is not ("SUBMITTED" or "PARTIAL")) throw new OpdConflict("This request is already finished.");
        if (cancel && (r.Status != "SUBMITTED" || await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM scm.PurchaseOrderLine pl JOIN scm.PurchaseOrder o ON o.PoId = pl.PoId
                WHERE pl.PrId = @id AND o.Status <> 'CANCELLED'", new { id }, tx) > 0))
            throw new OpdConflict("A purchase order already uses this request. Close it instead.");
        await c.ExecuteAsync("UPDATE scm.PurchaseRequest SET Status = @st, ClosedAt = SYSUTCDATETIME(), ClosedBy = @by, CloseReason = @why WHERE PrId = @id",
            new { st = cancel ? "CANCELLED" : "CLOSED", by, why, id }, tx);
        await Audit(c, tx, "scm.PurchaseRequest", r.No, "U", new { r.Status }, new { status = cancel ? "CANCELLED" : "CLOSED", why }, by);
        await tx.CommitAsync();
    }

    private static Task RefreshPrStatus(SqlConnection c, IDbTransaction tx, IEnumerable<long> prIds) =>
        c.ExecuteAsync(@"UPDATE r SET Status = CASE WHEN x.OpenLines = 0 THEN 'ORDERED' WHEN x.Ordered > 0 THEN 'PARTIAL' ELSE 'SUBMITTED' END
              FROM scm.PurchaseRequest r CROSS APPLY (SELECT SUM(CASE WHEN l.OrderedQty < l.Qty THEN 1 ELSE 0 END) AS OpenLines, SUM(l.OrderedQty) AS Ordered
                                                       FROM scm.PurchaseRequestLine l WHERE l.PrId = r.PrId) x
             WHERE r.PrId IN @ids AND r.Status IN ('SUBMITTED', 'PARTIAL', 'ORDERED')", new { ids = prIds.Distinct().ToArray() }, tx);

    // ================================================================== purchase orders

    /// <summary>Creates or changes a draft PO.</summary>
    public async Task<object> SavePoAsync(PoIn b, int facilityId, string by)
    {
        var lines = (b.Lines ?? new()).ToList();
        if (lines.Count == 0) throw Invalid("lines", "Add the items to order");
        if (lines.Count > 300) throw Invalid("lines", "Up to 300 items on one PO");
        if (lines.Any(x => x.Qty <= 0 || Q3(x.Qty) != x.Qty || (x.FreeQty ?? 0) < 0)) throw Invalid("lines", "Enter the quantity in purchase packs");
        if (lines.Any(x => x.Rate < 0 || Math.Round(x.Rate, 4) != x.Rate)) throw Invalid("lines", "Enter the rate per pack");
        if (lines.Any(x => x.DiscountPercent is < 0 or > 100)) throw Invalid("lines", "Discount: 0 to 100%");
        if (lines.GroupBy(x => (x.ItemId, x.PrId, x.PrLineNum)).Any(g => g.Count() > 1)) throw Invalid("lines", "Each item once (per request line)");
        if (b.DeliveryBy is { } d && d < Today) throw Invalid("deliveryBy", "Delivery date cannot be in the past");
        await using var c = await _db.OpenAsync();
        var v = await c.QuerySingleOrDefaultAsync<(string Name, bool Active, string? State, DateTime? LicTill)>("SELECT Name, IsActive, StateCode, DrugLicenceValidTill FROM scm.Vendor WHERE VendorId = @VendorId", new { b.VendorId });
        if (v.Name is null || !v.Active) throw Invalid("vendorId", "Choose an active vendor");
        var st = await StoreInfo(c, null, b.StoreId);
        if (st.Name is null || !st.Active || st.Facility != facilityId) throw Invalid("storeId", "Choose the store to deliver to");
        var facState = await c.ExecuteScalarAsync<string?>("SELECT StateCode FROM core.Facility WHERE FacilityId = @facilityId", new { facilityId });
        var inter = v.State is not null && facState is not null && !string.Equals(v.State, facState, StringComparison.OrdinalIgnoreCase);
        var itemIds = lines.Select(x => x.ItemId).Distinct().ToArray();
        var items = (await c.QueryAsync<(int Id, string Name, decimal Gst, bool Active, string Status)>("SELECT ItemId, Name, GstPercent, IsActive, ItemStatus FROM scm.Item WHERE ItemId IN @itemIds", new { itemIds }))
            .ToDictionary(x => x.Id);
        foreach (var l in lines)
            if (!items.TryGetValue(l.ItemId, out var it) || !it.Active || it.Status == "NO_PURCHASE") throw Invalid("lines", "An item on the PO cannot be bought. Remove it.");
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        long id; string no;
        if (b.Id is { } pid)
        {
            var cur = await c.QuerySingleOrDefaultAsync<(string No, string Status)>("SELECT PoNo, Status FROM scm.PurchaseOrder WITH (UPDLOCK) WHERE PoId = @pid AND FacilityId = @facilityId", new { pid, facilityId }, tx);
            if (cur.No is null) throw new NotFound("PO not found");
            if (cur.Status != "DRAFT") throw new OpdConflict("Only a draft PO can be changed.");
            id = pid; no = cur.No;
            await c.ExecuteAsync("DELETE scm.PurchaseOrderLine WHERE PoId = @id", new { id }, tx);
            await c.ExecuteAsync(@"UPDATE scm.PurchaseOrder SET VendorId = @VendorId, StoreId = @StoreId, DeliveryBy = @db, PaymentTerms = @pt, Remarks = @rm, InterState = @inter,
                UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE PoId = @id",
                new { b.VendorId, b.StoreId, db = b.DeliveryBy?.ToDateTime(TimeOnly.MinValue), pt = Clean(b.PaymentTerms, 200), rm = Clean(b.Remarks, 500), inter, by, id }, tx);
        }
        else
        {
            var fy = FinancialYear;
            no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "SPO");
            var terms = Clean(b.PaymentTerms, 200) ?? await c.ExecuteScalarAsync<string?>("SELECT COALESCE(PaymentTerms, CASE WHEN CreditDays IS NULL THEN NULL ELSE CONCAT(CreditDays, ' days credit') END) FROM scm.Vendor WHERE VendorId = @VendorId", new { b.VendorId }, tx);
            id = await c.ExecuteScalarAsync<long>(@"INSERT scm.PurchaseOrder (PoNo, FacilityId, VendorId, StoreId, DeliveryBy, PaymentTerms, Remarks, InterState, CreatedBy) OUTPUT INSERTED.PoId
                VALUES (@no, @facilityId, @VendorId, @StoreId, @db, @terms, @rm, @inter, @by)",
                new { no, facilityId, b.VendorId, b.StoreId, db = b.DeliveryBy?.ToDateTime(TimeOnly.MinValue), terms, rm = Clean(b.Remarks, 500), inter, by }, tx);
        }
        short n = 0; decimal gross = 0, disc = 0, taxable = 0, gst = 0, total = 0;
        foreach (var l in lines)
        {
            if (l.PrId is { } pr)
            {
                var pl = await c.QuerySingleOrDefaultAsync<(int ItemId, string Status)>(@"SELECT l.ItemId, r.Status FROM scm.PurchaseRequestLine l JOIN scm.PurchaseRequest r ON r.PrId = l.PrId
                    WHERE l.PrId = @pr AND l.LineNum = @PrLineNum AND r.FacilityId = @facilityId", new { pr, l.PrLineNum, facilityId }, tx);
                if (pl.ItemId != l.ItemId) throw Invalid("lines", "A request line does not match its item. Reload the screen.");
                if (pl.Status is not ("SUBMITTED" or "PARTIAL")) throw Invalid("lines", "A purchase request on the PO is closed.");
            }
            var g = M2(l.Qty * l.Rate); var dc = M2(g * (l.DiscountPercent ?? 0) / 100); var tx1 = g - dc; var gp = items[l.ItemId].Gst; var ga = M2(tx1 * gp / 100);
            await c.ExecuteAsync(@"INSERT scm.PurchaseOrderLine (PoId, LineNum, ItemId, PrId, PrLineNum, Qty, FreeQty, Rate, DiscountPercent, GstPercent, TaxableAmount, GstAmount, Amount, Remarks)
                VALUES (@id, @n, @ItemId, @PrId, @PrLineNum, @Qty, @free, @Rate, @pct, @gp, @tx1, @ga, @amt, @rm)",
                new { id, n = ++n, l.ItemId, l.PrId, l.PrLineNum, l.Qty, free = l.FreeQty ?? 0, l.Rate, pct = l.DiscountPercent ?? 0, gp, tx1, ga, amt = tx1 + ga, rm = Clean(l.Remarks, 200) }, tx);
            gross += g; disc += dc; taxable += tx1; gst += ga; total += tx1 + ga;
        }
        var net = Math.Round(total, 0, MidpointRounding.AwayFromZero);
        await c.ExecuteAsync(@"UPDATE scm.PurchaseOrder SET GrossAmount = @gross, DiscountAmount = @disc, TaxableAmount = @taxable, GstAmount = @gst, RoundOff = @ro, NetAmount = @net WHERE PoId = @id",
            new { gross, disc, taxable, gst, ro = net - total, net, id }, tx);
        await Audit(c, tx, "scm.PurchaseOrder", no, b.Id is null ? "C" : "U", null, new { b.VendorId, b.StoreId, lines = n, net }, by);
        await tx.CommitAsync();
        return await PoAsync(id, facilityId, by);
    }

    private static async Task<List<(byte LevelNo, string Name, string RoleCode, decimal From)>> LevelsFor(SqlConnection c, IDbTransaction? tx, int facilityId, decimal net) =>
        (await c.QueryAsync<(byte, string, string, decimal)>(@"SELECT LevelNo, Name, RoleCode, FromAmount FROM scm.PoApprovalLevel
            WHERE FacilityId = @facilityId AND IsActive = 1 AND FromAmount <= @net ORDER BY LevelNo", new { facilityId, net }, tx)).ToList();

    /// <summary>Sends a draft for approval (or approves it at once when no level applies). The quantities go against the purchase requests.</summary>
    public async Task<object> SubmitPoAsync(long id, int facilityId, string by)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var po = await c.QuerySingleOrDefaultAsync<(string No, string Status, decimal Net)>("SELECT PoNo, Status, NetAmount FROM scm.PurchaseOrder WITH (UPDLOCK) WHERE PoId = @id AND FacilityId = @facilityId", new { id, facilityId }, tx);
        if (po.No is null) throw new NotFound("PO not found");
        if (po.Status != "DRAFT") throw new OpdConflict("This PO has already been sent.");
        var prLines = (await c.QueryAsync<(long PrId, short PrLine, decimal Qty, string Name)>(@"SELECT pl.PrId, pl.PrLineNum, pl.Qty, i.Name FROM scm.PurchaseOrderLine pl JOIN scm.Item i ON i.ItemId = pl.ItemId
            WHERE pl.PoId = @id AND pl.PrId IS NOT NULL", new { id }, tx)).ToList();
        foreach (var p in prLines)
        {
            var left = await c.ExecuteScalarAsync<decimal>("SELECT Qty - OrderedQty FROM scm.PurchaseRequestLine WITH (UPDLOCK) WHERE PrId = @PrId AND LineNum = @PrLine", new { p.PrId, p.PrLine }, tx);
            if (p.Qty > left) throw new OpdConflict($"{p.Name}: the request has only {left:0.###} still to order. Change the quantity.");
            await c.ExecuteAsync("UPDATE scm.PurchaseRequestLine SET OrderedQty = OrderedQty + @Qty WHERE PrId = @PrId AND LineNum = @PrLine", new { p.Qty, p.PrId, p.PrLine }, tx);
        }
        if (prLines.Count > 0) await RefreshPrStatus(c, tx, prLines.Select(x => x.PrId));
        var levels = await LevelsFor(c, tx, facilityId, po.Net);
        var status = levels.Count == 0 ? "APPROVED" : "PENDING";
        await c.ExecuteAsync(@"UPDATE scm.PurchaseOrder SET Status = @status, LevelsNeeded = @n, SubmittedAt = SYSUTCDATETIME(), RejectNote = NULL,
                ApprovedAt = CASE WHEN @status = 'APPROVED' THEN SYSUTCDATETIME() END WHERE PoId = @id", new { status, n = (byte)levels.Count, id }, tx);
        await Audit(c, tx, "scm.PurchaseOrder", po.No, "U", new { status = "DRAFT" }, new { status, levels = levels.Count }, by);
        await tx.CommitAsync();
        return await PoAsync(id, facilityId, by);
    }

    private static async Task UndoPrOrdered(SqlConnection c, IDbTransaction tx, long poId)
    {
        var prLines = (await c.QueryAsync<(long PrId, short PrLine, decimal Qty)>("SELECT PrId, PrLineNum, Qty FROM scm.PurchaseOrderLine WHERE PoId = @poId AND PrId IS NOT NULL", new { poId }, tx)).ToList();
        foreach (var p in prLines)
            await c.ExecuteAsync("UPDATE scm.PurchaseRequestLine SET OrderedQty = CASE WHEN OrderedQty > @Qty THEN OrderedQty - @Qty ELSE 0 END WHERE PrId = @PrId AND LineNum = @PrLine", new { p.Qty, p.PrId, p.PrLine }, tx);
        if (prLines.Count > 0) await RefreshPrStatus(c, tx, prLines.Select(x => x.PrId));
    }

    /// <summary>The approver of the next level decides. Approve: on to the next level, or approved at the last. Reject: back to draft with the reason.</summary>
    public async Task<object> DecidePoAsync(long id, DecisionIn b, int facilityId, string by)
    {
        var note = Clean(b.Note, 300);
        if (!b.Approve && note is null) throw Invalid("note", "Give the reason for rejecting");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var po = await c.QuerySingleOrDefaultAsync<(string No, string Status, decimal Net, string CreatedBy)>("SELECT PoNo, Status, NetAmount, CreatedBy FROM scm.PurchaseOrder WITH (UPDLOCK) WHERE PoId = @id AND FacilityId = @facilityId", new { id, facilityId }, tx);
        if (po.No is null) throw new NotFound("PO not found");
        if (po.Status != "PENDING") throw new OpdConflict("This PO is not waiting for approval.");
        var levels = await LevelsFor(c, tx, facilityId, po.Net);
        var done = (await c.QueryAsync<byte>("SELECT LevelNo FROM scm.PoApproval WHERE PoId = @id AND Decision = 'APPROVED' AND Superseded = 0", new { id }, tx)).ToHashSet();
        var next = levels.FirstOrDefault(l => !done.Contains(l.LevelNo));
        if (next.Name is null)
        {
            await c.ExecuteAsync("UPDATE scm.PurchaseOrder SET Status = 'APPROVED', ApprovedAt = SYSUTCDATETIME() WHERE PoId = @id", new { id }, tx);
            await tx.CommitAsync();
            return await PoAsync(id, facilityId, by);
        }
        var roles = await RolesOf(c, tx, by);
        if (!roles.Contains(next.RoleCode) && !roles.Contains("ADMIN")) throw new OpdConflict($"This PO is waiting for {next.Name}.");
        if (string.Equals(po.CreatedBy, by, StringComparison.OrdinalIgnoreCase) && !roles.Contains("ADMIN"))
            throw new OpdConflict("You made this PO; someone else approves it.");
        await c.ExecuteAsync("INSERT scm.PoApproval (PoId, LevelNo, LevelName, Decision, Note, Amount, DecidedBy) VALUES (@id, @LevelNo, @Name, @d, @note, @Net, @by)",
            new { id, next.LevelNo, next.Name, d = b.Approve ? "APPROVED" : "REJECTED", note, po.Net, by }, tx);
        string status;
        if (!b.Approve)
        {
            status = "DRAFT";
            await c.ExecuteAsync("UPDATE scm.PoApproval SET Superseded = 1 WHERE PoId = @id", new { id }, tx);
            await c.ExecuteAsync("UPDATE scm.PurchaseOrder SET Status = 'DRAFT', RejectNote = @note WHERE PoId = @id", new { note = $"{next.Name}: {note}", id }, tx);
            await UndoPrOrdered(c, tx, id);
        }
        else
        {
            var last = levels.All(l => l.LevelNo == next.LevelNo || done.Contains(l.LevelNo));
            status = last ? "APPROVED" : "PENDING";
            if (last) await c.ExecuteAsync("UPDATE scm.PurchaseOrder SET Status = 'APPROVED', ApprovedAt = SYSUTCDATETIME() WHERE PoId = @id", new { id }, tx);
        }
        await Audit(c, tx, "scm.PurchaseOrder", po.No, "U", new { status = "PENDING" }, new { level = next.LevelNo, decision = b.Approve ? "APPROVED" : "REJECTED", note, status }, by);
        await tx.CommitAsync();
        return await PoAsync(id, facilityId, by);
    }

    /// <summary>Cancel (nothing received) or close short (part received: the rest will not come).</summary>
    public async Task EndPoAsync(long id, bool cancel, string? reason, int facilityId, string by)
    {
        var why = Clean(reason, 200) ?? throw Invalid("reason", "Give the reason");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var po = await c.QuerySingleOrDefaultAsync<(string No, string Status)>("SELECT PoNo, Status FROM scm.PurchaseOrder WITH (UPDLOCK) WHERE PoId = @id AND FacilityId = @facilityId", new { id, facilityId }, tx);
        if (po.No is null) throw new NotFound("PO not found");
        var received = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM scm.Grn WHERE PoId = @id", new { id }, tx) > 0;
        if (cancel)
        {
            if (received || po.Status is not ("DRAFT" or "PENDING" or "APPROVED")) throw new OpdConflict("Goods have been received on this PO. Close it short instead.");
            if (po.Status != "DRAFT") await UndoPrOrdered(c, tx, id);
        }
        else if (po.Status is not ("PARTIAL" or "APPROVED")) throw new OpdConflict("Only an approved or part-received PO can be closed.");
        await c.ExecuteAsync("UPDATE scm.PurchaseOrder SET Status = @st, ClosedAt = SYSUTCDATETIME(), ClosedBy = @by, CloseReason = @why WHERE PoId = @id",
            new { st = cancel ? "CANCELLED" : "CLOSED", by, why, id }, tx);
        await Audit(c, tx, "scm.PurchaseOrder", po.No, "U", new { po.Status }, new { status = cancel ? "CANCELLED" : "CLOSED", why }, by);
        await tx.CommitAsync();
    }

    private const string PoHeadSql = @"SELECT o.PoId AS id, o.PoNo AS poNo, o.VendorId AS vendorId, v.Name AS vendorName, v.Gstin AS vendorGstin, v.AddressLine AS vendorAddress, v.City AS vendorCity,
               v.Mobile AS vendorMobile, v.Email AS vendorEmail, v.DrugLicenceNo AS vendorDl, o.StoreId AS storeId, s.Name AS storeName, o.Status AS status, o.DeliveryBy AS deliveryBy,
               o.PaymentTerms AS paymentTerms, o.Remarks AS remarks, o.InterState AS interState, o.GrossAmount AS grossAmount, o.DiscountAmount AS discountAmount,
               o.TaxableAmount AS taxableAmount, o.GstAmount AS gstAmount, o.RoundOff AS roundOff, o.NetAmount AS netAmount, o.LevelsNeeded AS levelsNeeded, o.RejectNote AS rejectNote,
               o.CreatedAt AS createdAt, o.CreatedBy AS createdBy, o.SubmittedAt AS submittedAt, o.ApprovedAt AS approvedAt, o.ClosedAt AS closedAt, o.ClosedBy AS closedBy, o.CloseReason AS closeReason,
               (SELECT COUNT(*) FROM scm.PurchaseOrderLine l WHERE l.PoId = o.PoId) AS lineCount
          FROM scm.PurchaseOrder o JOIN scm.Vendor v ON v.VendorId = o.VendorId JOIN scm.Store s ON s.StoreId = o.StoreId";

    /// <summary>status: open (draft, pending, approved, part received), toapprove (waiting for me), toreceive (approved or part), done, all.</summary>
    public async Task<IEnumerable<dynamic>> PosAsync(string? status, int? storeId, string? q, int facilityId, string username)
    {
        await using var c = await _db.OpenAsync();
        var term = Clean(q, 60);
        if (status == "toapprove")
        {
            var roles = await RolesOf(c, null, username);
            var all = (await c.QueryAsync(PoHeadSql + " WHERE o.FacilityId = @facilityId AND o.Status = 'PENDING' ORDER BY o.PoId", new { facilityId })).ToList();
            var mine = new List<dynamic>();
            foreach (var p in all)
            {
                var (lv, _) = await NextLevel(c, facilityId, (long)p.id, (decimal)p.netAmount);
                if (lv.Name is not null && (roles.Contains(lv.RoleCode) || roles.Contains("ADMIN")) && !string.Equals((string)p.createdBy, username, StringComparison.OrdinalIgnoreCase)) mine.Add(p);
            }
            return mine;
        }
        var st = status switch
        {
            "toreceive" => "AND o.Status IN ('APPROVED', 'PARTIAL')",
            "done" => "AND o.Status IN ('RECEIVED', 'CLOSED', 'CANCELLED') AND o.CreatedAt >= DATEADD(day, -180, SYSUTCDATETIME())",
            "all" => "AND o.CreatedAt >= DATEADD(day, -180, SYSUTCDATETIME())",
            _ => "AND o.Status IN ('DRAFT', 'PENDING', 'APPROVED', 'PARTIAL')"
        };
        return await c.QueryAsync(PoHeadSql + $@" WHERE o.FacilityId = @facilityId {st} AND (@storeId IS NULL OR o.StoreId = @storeId)
              AND (@term IS NULL OR o.PoNo LIKE '%' + @term + '%' OR v.Name LIKE '%' + @term + '%') ORDER BY o.PoId DESC", new { facilityId, storeId, term });
    }

    private static async Task<((byte LevelNo, string Name, string RoleCode, decimal From) Next, int Done)> NextLevel(SqlConnection c, int facilityId, long id, decimal net)
    {
        var levels = await LevelsFor(c, null, facilityId, net);
        var done = (await c.QueryAsync<byte>("SELECT LevelNo FROM scm.PoApproval WHERE PoId = @id AND Decision = 'APPROVED' AND Superseded = 0", new { id })).ToHashSet();
        return (levels.FirstOrDefault(l => !done.Contains(l.LevelNo)), done.Count);
    }

    public async Task<object> PoAsync(long id, int facilityId, string username)
    {
        await using var c = await _db.OpenAsync();
        var head = await c.QuerySingleOrDefaultAsync(PoHeadSql + " WHERE o.PoId = @id AND o.FacilityId = @facilityId", new { id, facilityId }) ?? throw new NotFound("PO not found");
        int storeId = head.storeId;
        var lines = await c.QueryAsync(@"SELECT l.LineNum AS lineNum, l.ItemId AS itemId, i.Name AS itemName, i.Code AS itemCode, i.HsnCode AS hsn, i.PurchaseUom AS purchaseUom, i.PackSize AS packSize,
                   i.IssueUom AS issueUom, i.BatchControl AS batchControl, i.ExpiryControl AS expiryControl, i.IsSaleable AS saleable,
                   l.PrId AS prId, l.PrLineNum AS prLineNum, r.PrNo AS prNo, l.Qty AS qty, l.FreeQty AS freeQty, l.Rate AS rate, l.DiscountPercent AS discountPercent, l.GstPercent AS gstPercent,
                   l.TaxableAmount AS taxableAmount, l.GstAmount AS gstAmount, l.Amount AS amount, l.ReceivedQty AS receivedQty, l.ReceivedFree AS receivedFree, l.Remarks AS remarks,
                   ISNULL((SELECT SUM(b.Qty) FROM scm.StockBatch b WHERE b.StoreId = @storeId AND b.ItemId = l.ItemId), 0) AS stock,
                   (SELECT TOP 1 gl.MrpPerPack FROM scm.GrnLine gl WHERE gl.ItemId = l.ItemId ORDER BY gl.GrnId DESC) AS lastMrp
              FROM scm.PurchaseOrderLine l JOIN scm.Item i ON i.ItemId = l.ItemId LEFT JOIN scm.PurchaseRequest r ON r.PrId = l.PrId
             WHERE l.PoId = @id ORDER BY l.LineNum", new { id, storeId });
        var approvals = await c.QueryAsync(@"SELECT LevelNo AS levelNo, LevelName AS levelName, Decision AS decision, Note AS note, Amount AS amount, DecidedAt AS decidedAt, DecidedBy AS decidedBy, Superseded AS superseded
              FROM scm.PoApproval WHERE PoId = @id ORDER BY PoApprovalId", new { id });
        var grns = await c.QueryAsync(@"SELECT GrnId AS id, GrnNo AS grnNo, InvoiceNo AS invoiceNo, InvoiceDate AS invoiceDate, NetAmount AS netAmount, ReceivedAt AS receivedAt, ReceivedBy AS receivedBy
              FROM scm.Grn WHERE PoId = @id ORDER BY GrnId", new { id });
        string? waitingFor = null; var canApprove = false;
        if ((string)head.status == "PENDING")
        {
            var (lv, _) = await NextLevel(c, facilityId, id, (decimal)head.netAmount);
            if (lv.Name is not null)
            {
                waitingFor = lv.Name;
                var roles = await RolesOf(c, null, username);
                canApprove = (roles.Contains(lv.RoleCode) || roles.Contains("ADMIN")) && (roles.Contains("ADMIN") || !string.Equals((string)head.createdBy, username, StringComparison.OrdinalIgnoreCase));
            }
        }
        var levels = await LevelsFor(c, null, facilityId, (decimal)head.netAmount);
        return new { head, lines, approvals, grns, waitingFor, canApprove, levels = levels.Select(l => new { levelNo = l.LevelNo, name = l.Name, from = l.From }) };
    }

    // ================================================================== goods receipt

    public async Task<object> CreateGrnAsync(GrnIn b, int facilityId, string by, bool allStores)
    {
        var invNo = Clean(b.InvoiceNo, 40)?.ToUpperInvariant() ?? throw Invalid("invoiceNo", "Enter the vendor's invoice number");
        if (b.InvoiceDate is not { } invDate) throw Invalid("invoiceDate", "Enter the invoice date");
        if (invDate > Today) throw Invalid("invoiceDate", "Invoice date cannot be in the future");
        if (b.InvoiceAmount <= 0) throw Invalid("invoiceAmount", "Enter the invoice amount");
        var want = (b.Lines ?? new()).Where(x => x.Qty > 0 || (x.FreeQty ?? 0) > 0).ToList();
        if (want.Count == 0) throw Invalid("lines", "Enter what was received");
        if (want.Any(x => x.Qty < 0 || (x.FreeQty ?? 0) < 0 || Q3(x.Qty) != x.Qty)) throw Invalid("lines", "Quantities in purchase packs");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var po = await c.QuerySingleOrDefaultAsync<(string No, string Status, int VendorId, int StoreId)>("SELECT PoNo, Status, VendorId, StoreId FROM scm.PurchaseOrder WITH (UPDLOCK) WHERE PoId = @PoId AND FacilityId = @facilityId", new { b.PoId, facilityId }, tx);
        if (po.No is null) throw new NotFound("PO not found");
        await CheckStoreAccess(c, tx, po.StoreId, facilityId, by, allStores);
        if (po.Status is not ("APPROVED" or "PARTIAL")) throw new OpdConflict("Goods can be received only on an approved PO.");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM scm.Grn WHERE VendorId = @VendorId AND InvoiceNo = @invNo", new { po.VendorId, invNo }, tx) > 0)
            throw Invalid("invoiceNo", "This vendor's invoice is already received");
        var fy = FinancialYear;
        var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "SGRN");
        var gid = await c.ExecuteScalarAsync<long>(@"INSERT scm.Grn (GrnNo, FacilityId, PoId, VendorId, StoreId, InvoiceNo, InvoiceDate, InvoiceAmount, TaxableAmount, GstAmount, RoundOff, NetAmount, Remarks, ReceivedBy)
            OUTPUT INSERTED.GrnId VALUES (@no, @facilityId, @PoId, @VendorId, @StoreId, @invNo, @d, @InvoiceAmount, 0, 0, 0, 0, @rm, @by)",
            new { no, facilityId, b.PoId, po.VendorId, po.StoreId, invNo, d = invDate.ToDateTime(TimeOnly.MinValue), b.InvoiceAmount, rm = Clean(b.Remarks, 300), by }, tx);
        short n = 0; decimal taxable = 0, gst = 0, total = 0;
        foreach (var w in want)
        {
            var pl = await c.QuerySingleOrDefaultAsync<GrnPoLine>(@"
                SELECT l.ItemId, i.Name, i.PackSize AS Pack, i.BatchControl AS BatchCtl, i.ExpiryControl AS ExpCtl, i.IsSaleable AS Saleable, l.Qty, l.FreeQty AS Free, l.Rate,
                       l.DiscountPercent AS Pct, l.GstPercent AS Gst, l.ReceivedQty AS RQty, l.ReceivedFree AS RFree
                  FROM scm.PurchaseOrderLine l WITH (UPDLOCK) JOIN scm.Item i ON i.ItemId = l.ItemId WHERE l.PoId = @PoId AND l.LineNum = @PoLineNum", new { b.PoId, w.PoLineNum }, tx);
            if (pl is null) throw Invalid("lines", "A line is not on this PO. Reload the screen.");
            var free = w.FreeQty ?? 0;
            if (w.Qty > pl.Qty - pl.RQty) throw Invalid("lines", $"{pl.Name}: only {pl.Qty - pl.RQty:0.###} still to come on the PO");
            if (free > Math.Max(0, pl.Free - pl.RFree)) throw Invalid("lines", $"{pl.Name}: only {Math.Max(0, pl.Free - pl.RFree):0.###} free packs on the PO");
            var batch = Clean(w.BatchNo, 40)?.ToUpperInvariant();
            if (pl.BatchCtl && batch is null) throw Invalid("lines", $"{pl.Name}: enter the batch number");
            if (pl.ExpCtl && w.Expiry is null) throw Invalid("lines", $"{pl.Name}: enter the expiry date");
            if (w.Expiry is { } ex && ex <= Today) throw Invalid("lines", $"{pl.Name}: this batch has already expired");
            var mrp = w.MrpPerPack ?? 0;
            if (mrp < 0 || (pl.Saleable && mrp <= 0)) throw Invalid("lines", $"{pl.Name}: enter the MRP per pack");
            var rate = w.Rate ?? pl.Rate; var pct = w.DiscountPercent ?? pl.Pct;
            if (rate < 0 || pct is < 0 or > 100) throw Invalid("lines", $"{pl.Name}: check the rate and discount");
            var g = M2(w.Qty * rate); var tx1 = g - M2(g * pct / 100); var ga = M2(tx1 * pl.Gst / 100); var amt = tx1 + ga;
            if (mrp > 0 && w.Qty > 0 && rate * (1 + pl.Gst / 100) > mrp * 1.0001m) throw Invalid("lines", $"{pl.Name}: the rate with GST is more than the MRP. Check the MRP.");
            var units = (w.Qty + free) * pl.Pack;
            var unitCost = Math.Round(amt / units, 4);
            var batchId = await StockIn(c, tx, facilityId, po.StoreId, pl.ItemId, batch ?? "", w.Expiry, Math.Round(mrp / pl.Pack, 4), unitCost, units, "GRN", "GRN", gid, no, by);
            await c.ExecuteAsync(@"INSERT scm.GrnLine (GrnId, LineNum, PoLineNum, ItemId, BatchNo, ExpiryDate, Qty, FreeQty, Rate, DiscountPercent, GstPercent, MrpPerPack, TaxableAmount, GstAmount, Amount, UnitCost, BatchId)
                VALUES (@gid, @n, @PoLineNum, @ItemId, @batch, @exp, @Qty, @free, @rate, @pct, @Gst, @mrp, @tx1, @ga, @amt, @unitCost, @batchId)",
                new { gid, n = ++n, w.PoLineNum, pl.ItemId, batch = batch ?? "", exp = w.Expiry?.ToDateTime(TimeOnly.MinValue), w.Qty, free, rate, pct, pl.Gst, mrp, tx1, ga, amt, unitCost, batchId }, tx);
            await c.ExecuteAsync("UPDATE scm.PurchaseOrderLine SET ReceivedQty = ReceivedQty + @Qty, ReceivedFree = ReceivedFree + @free WHERE PoId = @PoId AND LineNum = @PoLineNum",
                new { w.Qty, free, b.PoId, w.PoLineNum }, tx);
            taxable += tx1; gst += ga; total += amt;
        }
        var net = Math.Round(total, 0, MidpointRounding.AwayFromZero);
        await c.ExecuteAsync("UPDATE scm.Grn SET TaxableAmount = @taxable, GstAmount = @gst, RoundOff = @ro, NetAmount = @net WHERE GrnId = @gid", new { taxable, gst, ro = net - total, net, gid }, tx);
        await c.ExecuteAsync(@"UPDATE scm.PurchaseOrder SET Status = CASE WHEN NOT EXISTS (SELECT 1 FROM scm.PurchaseOrderLine l WHERE l.PoId = @PoId AND l.ReceivedQty < l.Qty) THEN 'RECEIVED' ELSE 'PARTIAL' END
            WHERE PoId = @PoId", new { b.PoId }, tx);
        await Audit(c, tx, "scm.Grn", no, "C", null, new { po = po.No, invNo, lines = n, net, b.InvoiceAmount }, by);
        await tx.CommitAsync();
        return await GrnOneAsync(gid, facilityId);
    }

    public async Task<IEnumerable<dynamic>> GrnsAsync(int? storeId, DateOnly? from, DateOnly? to, string? q, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var f = from ?? Today.AddDays(-30); var t = to ?? Today;
        return await c.QueryAsync(@"SELECT g.GrnId AS id, g.GrnNo AS grnNo, o.PoNo AS poNo, v.Name AS vendorName, s.Name AS storeName, g.InvoiceNo AS invoiceNo, g.InvoiceDate AS invoiceDate,
                   g.InvoiceAmount AS invoiceAmount, g.NetAmount AS netAmount, g.ReceivedAt AS receivedAt, g.ReceivedBy AS receivedBy
              FROM scm.Grn g JOIN scm.PurchaseOrder o ON o.PoId = g.PoId JOIN scm.Vendor v ON v.VendorId = g.VendorId JOIN scm.Store s ON s.StoreId = g.StoreId
             WHERE g.FacilityId = @facilityId AND (@storeId IS NULL OR g.StoreId = @storeId) AND g.ReceivedAt >= @f0 AND g.ReceivedAt < @t1
               AND (@q IS NULL OR g.GrnNo LIKE '%' + @q + '%' OR g.InvoiceNo LIKE '%' + @q + '%' OR v.Name LIKE '%' + @q + '%' OR o.PoNo LIKE '%' + @q + '%')
             ORDER BY g.GrnId DESC",
            new { facilityId, storeId, q = Clean(q, 60), f0 = f.ToDateTime(TimeOnly.MinValue).AddMinutes(-_utcOffsetMinutes), t1 = t.AddDays(1).ToDateTime(TimeOnly.MinValue).AddMinutes(-_utcOffsetMinutes) });
    }

    public async Task<object> GrnOneAsync(long id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var head = await c.QuerySingleOrDefaultAsync(@"SELECT g.GrnId AS id, g.GrnNo AS grnNo, g.PoId AS poId, o.PoNo AS poNo, v.Name AS vendorName, v.Gstin AS vendorGstin, s.Name AS storeName,
                   g.InvoiceNo AS invoiceNo, g.InvoiceDate AS invoiceDate, g.InvoiceAmount AS invoiceAmount, g.TaxableAmount AS taxableAmount, g.GstAmount AS gstAmount,
                   g.RoundOff AS roundOff, g.NetAmount AS netAmount, g.Remarks AS remarks, g.ReceivedAt AS receivedAt, g.ReceivedBy AS receivedBy, o.InterState AS interState
              FROM scm.Grn g JOIN scm.PurchaseOrder o ON o.PoId = g.PoId JOIN scm.Vendor v ON v.VendorId = g.VendorId JOIN scm.Store s ON s.StoreId = g.StoreId
             WHERE g.GrnId = @id AND g.FacilityId = @facilityId", new { id, facilityId }) ?? throw new NotFound("GRN not found");
        var lines = await c.QueryAsync(@"SELECT l.LineNum AS lineNum, i.Name AS itemName, i.PurchaseUom AS purchaseUom, i.PackSize AS packSize, NULLIF(l.BatchNo, '') AS batchNo, l.ExpiryDate AS expiry,
                   l.Qty AS qty, l.FreeQty AS freeQty, l.Rate AS rate, l.DiscountPercent AS discountPercent, l.GstPercent AS gstPercent, l.MrpPerPack AS mrpPerPack,
                   l.TaxableAmount AS taxableAmount, l.GstAmount AS gstAmount, l.Amount AS amount, l.UnitCost AS unitCost
              FROM scm.GrnLine l JOIN scm.Item i ON i.ItemId = l.ItemId WHERE l.GrnId = @id ORDER BY l.LineNum", new { id });
        return new { head, lines };
    }

    // ================================================================== purchase return

    public async Task<object> CreatePurchaseReturnAsync(PurchaseReturnIn b, int facilityId, string by, bool allStores)
    {
        var reason = Clean(b.Reason, 300) ?? throw Invalid("reason", "Give the reason for the return");
        var lines = (b.Lines ?? new()).Where(x => x.Qty != 0).ToList();
        if (lines.Count == 0) throw Invalid("lines", "Add the stock going back");
        if (lines.Any(x => x.Qty < 0 || Q3(x.Qty) != x.Qty)) throw Invalid("lines", "Quantity in issue units");
        if (lines.GroupBy(x => x.BatchId).Any(g => g.Count() > 1)) throw Invalid("lines", "Each batch once");
        await using var c = await _db.OpenAsync();
        await CheckStoreAccess(c, null, b.StoreId, facilityId, by, allStores);
        foreach (var l in lines)
            if (!await LookupOk(c, null, "SCM_RETURN_REASON", (l.ReasonCode ?? "").Trim().ToUpperInvariant())) throw Invalid("lines", "Choose why each item goes back");
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        // The vendor: the one the batches came from (GRN), unless given.
        var src = new Dictionary<long, (int? Vendor, long? Grn)>();
        foreach (var l in lines)
        {
            var bt = await c.QuerySingleOrDefaultAsync<(int StoreId, int? Vendor, long? Grn)>(@"SELECT b.StoreId,
                    (SELECT TOP 1 g.VendorId FROM scm.GrnLine gl JOIN scm.Grn g ON g.GrnId = gl.GrnId WHERE gl.BatchId = b.BatchId ORDER BY g.GrnId DESC),
                    (SELECT TOP 1 gl.GrnId FROM scm.GrnLine gl WHERE gl.BatchId = b.BatchId ORDER BY gl.GrnId DESC)
                  FROM scm.StockBatch b WHERE b.BatchId = @BatchId", new { l.BatchId }, tx);
            if (bt.StoreId != b.StoreId) throw Invalid("lines", "A batch is not in this store. Reload the screen.");
            src[l.BatchId] = (bt.Vendor, bt.Grn);
        }
        var vendors = src.Values.Where(x => x.Vendor is not null).Select(x => x.Vendor!.Value).Distinct().ToList();
        if (b.VendorId is null && vendors.Count > 1) throw Invalid("lines", "These batches came from different vendors: make one return per vendor");
        var vendorId = b.VendorId ?? (vendors.Count == 1 ? vendors[0] : throw Invalid("vendorId", "Choose the vendor"));
        if (vendors.Any(v => v != vendorId)) throw Invalid("vendorId", "A batch came from another vendor");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM scm.Vendor WHERE VendorId = @vendorId", new { vendorId }, tx) == 0) throw Invalid("vendorId", "Choose the vendor");
        var fy = FinancialYear;
        var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "SPRT");
        var rid = await c.ExecuteScalarAsync<long>(@"INSERT scm.PurchaseReturn (ReturnNo, FacilityId, VendorId, StoreId, Reason, Amount, CreatedBy) OUTPUT INSERTED.ReturnId
            VALUES (@no, @facilityId, @vendorId, @StoreId, @reason, 0, @by)", new { no, facilityId, vendorId, b.StoreId, reason, by }, tx);
        short n = 0; decimal value = 0;
        foreach (var l in lines)
        {
            var item = await c.ExecuteScalarAsync<int>("SELECT ItemId FROM scm.StockBatch WHERE BatchId = @BatchId", new { l.BatchId }, tx);
            var cost = await StockOut(c, tx, facilityId, l.BatchId, l.Qty, "PUR_RETURN", "PRET", rid, no, by);
            var amt = M2(l.Qty * cost);
            await c.ExecuteAsync(@"INSERT scm.PurchaseReturnLine (ReturnId, LineNum, BatchId, ItemId, GrnId, Qty, UnitCost, Amount, ReasonCode) VALUES (@rid, @n, @BatchId, @item, @grn, @Qty, @cost, @amt, @rc)",
                new { rid, n = ++n, l.BatchId, item, grn = src[l.BatchId].Grn, l.Qty, cost, amt, rc = l.ReasonCode!.Trim().ToUpperInvariant() }, tx);
            value += amt;
        }
        await c.ExecuteAsync("UPDATE scm.PurchaseReturn SET Amount = @value WHERE ReturnId = @rid", new { value, rid }, tx);
        await Audit(c, tx, "scm.PurchaseReturn", no, "C", null, new { vendorId, b.StoreId, lines = n, value, reason }, by);
        await tx.CommitAsync();
        return await PurchaseReturnAsync(rid, facilityId);
    }

    public async Task<IEnumerable<dynamic>> PurchaseReturnsAsync(int? storeId, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(@"SELECT r.ReturnId AS id, r.ReturnNo AS returnNo, v.Name AS vendorName, s.Name AS storeName, r.Amount AS amount, r.Reason AS reason, r.CreatedAt AS createdAt, r.CreatedBy AS createdBy,
                   (SELECT COUNT(*) FROM scm.PurchaseReturnLine l WHERE l.ReturnId = r.ReturnId) AS lineCount
              FROM scm.PurchaseReturn r JOIN scm.Vendor v ON v.VendorId = r.VendorId JOIN scm.Store s ON s.StoreId = r.StoreId
             WHERE r.FacilityId = @facilityId AND (@storeId IS NULL OR r.StoreId = @storeId) AND r.CreatedAt >= DATEADD(day, -180, SYSUTCDATETIME()) ORDER BY r.ReturnId DESC", new { facilityId, storeId });
    }

    public async Task<object> PurchaseReturnAsync(long id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var head = await c.QuerySingleOrDefaultAsync(@"SELECT r.ReturnId AS id, r.ReturnNo AS returnNo, v.Name AS vendorName, v.Gstin AS vendorGstin, v.AddressLine AS vendorAddress, v.City AS vendorCity,
                   s.Name AS storeName, r.Amount AS amount, r.Reason AS reason, r.CreatedAt AS createdAt, r.CreatedBy AS createdBy
              FROM scm.PurchaseReturn r JOIN scm.Vendor v ON v.VendorId = r.VendorId JOIN scm.Store s ON s.StoreId = r.StoreId WHERE r.ReturnId = @id AND r.FacilityId = @facilityId", new { id, facilityId })
            ?? throw new NotFound("Purchase return not found");
        var lines = await c.QueryAsync(@"SELECT l.LineNum AS lineNum, i.Name AS itemName, i.IssueUom AS issueUom, NULLIF(b.BatchNo, '') AS batchNo, b.ExpiryDate AS expiry, l.Qty AS qty, l.UnitCost AS unitCost,
                   l.Amount AS amount, rv.Name AS reason, g.GrnNo AS grnNo, g.InvoiceNo AS invoiceNo
              FROM scm.PurchaseReturnLine l JOIN scm.Item i ON i.ItemId = l.ItemId JOIN scm.StockBatch b ON b.BatchId = l.BatchId
              LEFT JOIN core.LookupValue rv ON rv.TypeCode = 'SCM_RETURN_REASON' AND rv.Code = l.ReasonCode LEFT JOIN scm.Grn g ON g.GrnId = l.GrnId
             WHERE l.ReturnId = @id ORDER BY l.LineNum", new { id });
        return new { head, lines };
    }
}
