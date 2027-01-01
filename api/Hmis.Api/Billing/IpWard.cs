using System.Data;
using Dapper;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Billing;

/// <summary>
/// Change 054: the ward's view of an in-patient's money, priced ward orders, and the pharmacy's issue to in-patients.
///   - The advance left: deposits less refunds less the patient's share of what is on the account so far.
///   - Medicines and consumables the ward asks for (ipd.PharmacyIndent). The rate is the pharmacy store's: the first batch to
///     expire (MRP, or cost plus margin, as the item is set up). The payer type decides where they are paid:
///     ACCOUNT on the IP account (charged at once, source PHARM) or CASH at the pharmacy counter (a pharmacy bill when issued).
///   - The pharmacy issues by first expiry (stock ledger SALE, reference IPISSUE) and closes what it does not have.
///     An account charge follows what was issued; a cash issue is paid on a pharmacy bill (kind PH).
/// </summary>
public sealed partial class IpBillingService
{
    /// <summary>Sale rate of a batch b of item i.</summary>
    private const string BatchRate = @"CAST(ROUND(CASE WHEN i.SalePriceBasis = 'MARGIN' AND i.MarginPercent IS NOT NULL
            AND (b.UnitMrp = 0 OR b.UnitCost * (100 + i.MarginPercent) / 100 < b.UnitMrp) THEN b.UnitCost * (100 + i.MarginPercent) / 100 ELSE b.UnitMrp END, 2) AS decimal(12,2))";
    /// <summary>Batch b may be sold today: in stock, and not expired or inside the item's sale-block days.</summary>
    private const string Sellable = "(b.Qty > 0 AND (b.ExpiryDate IS NULL OR b.ExpiryDate >= DATEADD(day, ISNULL(i.SaleBlockDays, 0), @today)))";

    private async Task<string> PharmacyModeOf(SqlConnection c, IDbTransaction? tx, AdmRow a) =>
        await c.ExecuteScalarAsync<string?>("SELECT PharmacyMode FROM core.PayerType WHERE Code = @code", new { code = a.PayerTypeCode ?? a.PayerType }, tx) ?? "ACCOUNT";

    // ================================================================== balance

    /// <summary>The advance and what is left of it, with the automatic charges brought up to date first.</summary>
    public async Task<WardBalanceDto> WardBalanceAsync(long admissionId, int facilityId, string by)
    {
        var acc = await AccountAsync(admissionId, facilityId, by);
        await using var c = await _db.OpenAsync();
        var a = await LoadAdm(c, null, admissionId, facilityId) ?? throw new NotFound("Admission not found");
        var r = new WardBalanceDto
        {
            AdmissionId = a.Id, IpNo = a.IpNo, BillType = acc.BillType, PayerName = acc.PayerName,
            PharmacyMode = await PharmacyModeOf(c, null, a), Advance = acc.Deposits - acc.Refunded,
            PayerTypeName = await c.ExecuteScalarAsync<string?>("SELECT Name FROM core.PayerType WHERE Code = @code", new { code = a.PayerTypeCode ?? a.PayerType })
        };
        r.PendingCash = await c.ExecuteScalarAsync<decimal>(@"
            SELECT ISNULL(SUM(ROUND((l.Qty - l.IssuedQty) * l.UnitRate * (100 - l.DiscountPercent) / 100, 2)), 0)
              FROM ipd.PharmacyIndentLine l JOIN ipd.PharmacyIndent i ON i.IndentId = l.IndentId
             WHERE i.AdmissionId = @id AND i.PayMode = 'CASH' AND l.Status = 'PENDING'", new { id = a.Id });
        if (acc.Bill is { } bill)
        {
            r.FinalBilled = true;
            r.Charges = bill.NetAmount;
            r.PayerShare = bill.CreditAmount + bill.FreeAmount;
            r.PatientShare = bill.NetAmount - r.PayerShare;
            r.Balance = bill.DueAmount > 0 ? -bill.DueAmount : acc.DepositBalance;
            r.Note = bill.DueAmount > 0 ? $"Final bill {bill.BillNo} made; ₹{bill.DueAmount:0.00} is due." : $"Final bill {bill.BillNo} made.";
            return r;
        }
        r.Charges = acc.EstimatedNet;
        var upgrade = Math.Min(acc.UpgradeAmount, r.Charges);
        r.PatientShare = acc.BillType switch
        {
            "FREE" => upgrade,
            "CREDIT" => upgrade + Math.Round((r.Charges - upgrade) * acc.CopayPercent / 100, 0, MidpointRounding.AwayFromZero),
            _ => r.Charges
        };
        r.PayerShare = r.Charges - r.PatientShare;
        r.Balance = r.Advance - r.PatientShare;
        r.Note = acc.BillType switch
        {
            "FREE" => upgrade > 0 ? $"Free care ({acc.PayerName}); the patient pays the room upgrade." : $"Free care ({acc.PayerName}).",
            "CREDIT" => $"{acc.PayerName} pays{(acc.CopayPercent > 0 ? $", less {acc.CopayPercent:0.##}% co-payment" : "")}{(upgrade > 0 ? "; the patient pays the room upgrade" : "")}.",
            _ => null
        };
        if (r.PharmacyMode == "CASH") r.Note = ((r.Note ?? "") + " Medicines are paid at the pharmacy, not from the advance.").Trim();
        return r;
    }

    // ================================================================== what the ward orders from

    /// <summary>The pharmacies that sell to patients, the one this patient's ward indents from, and how medicines are paid.</summary>
    public async Task<WardPharmacySetup> WardPharmacyAsync(long admissionId, int facilityId, string by, bool mayDiscount)
    {
        await using var c = await _db.OpenAsync();
        var a = await LoadAdm(c, null, admissionId, facilityId) ?? throw new NotFound("Admission not found");
        var r = new WardPharmacySetup
        {
            Stores = (await c.QueryAsync<WardStoreDto>("SELECT StoreId AS Id, Name FROM scm.Store WHERE FacilityId = @facilityId AND IsActive = 1 AND IsSaleCounter = 1 ORDER BY Name",
                new { facilityId })).ToList(),
            PharmacyMode = await PharmacyModeOf(c, null, a),
            MayDiscount = mayDiscount,
            DiscountLimitPercent = mayDiscount ? (await CanApproveDiscount(c, null!, by) ? 100 : await DiscountLimit(c, null, by)) : 0
        };
        r.DefaultStoreId = await DefaultStore(c, null, a.Id) ?? r.Stores.FirstOrDefault()?.Id;
        return r;
    }

    /// <summary>The pharmacy the patient's ward indents from: its nursing station's store if that sells, else the store that store indents from.</summary>
    private static Task<int?> DefaultStore(SqlConnection c, IDbTransaction? tx, long admissionId) =>
        c.ExecuteScalarAsync<int?>(@"
            SELECT TOP 1 t.StoreId
              FROM ipd.AdmissionBed x
              JOIN ipd.Bed bd ON bd.BedId = x.BedId
              JOIN ipd.Room r ON r.RoomId = bd.RoomId
              JOIN ipd.Ward w ON w.WardId = r.WardId
              JOIN ipd.NursingStation ns ON ns.NursingStationId = w.NursingStationId
              JOIN scm.Store ws ON ws.StoreId = ns.StoreId
              JOIN scm.Store t ON t.StoreId = CASE WHEN ws.IsSaleCounter = 1 THEN ws.StoreId ELSE ws.IndentToStoreId END
             WHERE x.AdmissionId = @admissionId AND t.IsActive = 1 AND t.IsSaleCounter = 1
             ORDER BY CASE WHEN x.ToAt IS NULL THEN 0 ELSE 1 END, x.FromAt DESC", new { admissionId }, tx);

    /// <summary>Pharmacy items for the ward grid, with the rate and stock in that pharmacy.</summary>
    public async Task<List<WardItemDto>> WardItemsAsync(int storeId, string? q, int facilityId)
    {
        var term = Clean(q, 60);
        if (term is null || term.Length < 2) return new();
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM scm.Store WHERE StoreId = @storeId AND FacilityId = @facilityId AND IsActive = 1 AND IsSaleCounter = 1",
                new { storeId, facilityId }) == 0) throw new NotFound("Pharmacy not found");
        // Best matches first (fast on a big item master), then the 30 shown: in-stock ones first.
        var ids = await Hmis.Api.Scm.ItemFinder.FindAsync(c, term, 120, "i.IsActive = 1 AND i.IsSaleable = 1 AND i.ItemStatus IN ('ACTIVE', 'NO_PURCHASE')");
        if (ids.Count == 0) return new();
        return (await c.QueryAsync<WardItemDto>($@"
            SELECT TOP 30 i.ItemId AS Id, i.Code, i.Name, i.GenericName AS Generic, cat.ItemType, i.IssueUom, i.DrugId,
                   d.DefaultDose, COALESCE(d.DefaultRoute, i.RouteCode) AS DefaultRoute, d.DefaultFrequency, ISNULL(i.IpDiscountPercent, 0) AS DiscountPercent,
                   ISNULL((SELECT SUM(b.Qty) FROM scm.StockBatch b WHERE b.StoreId = @storeId AND b.ItemId = i.ItemId AND {Sellable}), 0) AS Stock,
                   (SELECT COUNT(*) FROM scm.StockBatch b WHERE b.StoreId = @storeId AND b.ItemId = i.ItemId AND {Sellable}) AS Batches,
                   r.Rate, r.Mrp, r.BatchNo, r.ExpiryDate, r.BatchQty, i.FormCode AS Form, i.Strength
              FROM OPENJSON(@ids) j
              JOIN scm.Item i ON i.ItemId = CAST(j.[value] AS int)
              JOIN scm.ItemCategory cat ON cat.CategoryId = i.CategoryId
              LEFT JOIN emr.Drug d ON d.DrugId = i.DrugId
              OUTER APPLY (SELECT TOP 1 {BatchRate} AS Rate, CAST(ROUND(b.UnitMrp, 2) AS decimal(12,2)) AS Mrp,
                                   NULLIF(b.BatchNo, '') AS BatchNo, b.ExpiryDate, CASE WHEN {Sellable} THEN b.Qty ELSE 0 END AS BatchQty
                             FROM scm.StockBatch b WHERE b.StoreId = @storeId AND b.ItemId = i.ItemId
                            ORDER BY CASE WHEN {Sellable} THEN 0 ELSE 1 END, CASE WHEN {Sellable} THEN ISNULL(b.ExpiryDate, '9999-12-31') END, b.BatchId DESC) r
             ORDER BY CASE WHEN r.Rate IS NULL THEN 1 ELSE 0 END, CAST(j.[key] AS int)",
            new { storeId, ids = global::System.Text.Json.JsonSerializer.Serialize(ids), today = Today.ToDateTime(TimeOnly.MinValue) })).ToList();
    }

    /// <summary>Today's in-patient prices of services for this patient's bed class and tariff.</summary>
    public async Task<List<WardServicePrice>> WardPricesAsync(long admissionId, int[] serviceIds, int facilityId)
    {
        var ids = serviceIds.Where(x => x > 0).Distinct().Take(100).ToArray();
        if (ids.Length == 0) return new();
        await using var c = await _db.OpenAsync();
        var a = await LoadAdm(c, null, admissionId, facilityId) ?? throw new NotFound("Admission not found");
        var stay = StayAt(await Stays(c, null, a.Id), DateTime.UtcNow);
        var prices = await Prices(c, null, ids, stay?.WardClassCode, a.TariffId);
        return prices.Values.Select(p => new WardServicePrice { ServiceId = p.ServiceId, Name = p.Name, Rate = p.Price, GstPercent = p.GstPercent }).ToList();
    }

    /// <summary>A discount above the item's own (or on a service): only IP billing users, up to their role's limit.</summary>
    internal async Task CheckLineDiscount(SqlConnection c, IDbTransaction tx, string field, decimal pct, decimal standard, bool mayDiscount, string by)
    {
        if (pct is < 0 or > 100) throw Invalid(field, "Discount: 0 to 100%");
        if (pct == standard) return;
        if (!mayDiscount) throw Invalid(field, "Only IP billing staff can change the discount");
        if (pct > standard && pct > await DiscountLimit(c, tx, by) && !await CanApproveDiscount(c, tx, by))
            throw Invalid(field, $"{pct:0.##}% is above your discount limit of {await DiscountLimit(c, tx, by):0.##}%");
    }

    // ================================================================== the ward asks the pharmacy

    private sealed class ItemRow
    {
        public int ItemId { get; set; }
        public string Name { get; set; } = "";
        public decimal DiscountPercent { get; set; }
        public decimal? Rate { get; set; }
    }

    /// <summary>
    /// Makes the pharmacy request in the caller's transaction (the ward's medicine orders are written in the same one).
    /// ACCOUNT requests are charged to the account at once, at the pharmacy's rate today.
    /// </summary>
    internal async Task<WardIndentResult> CreateIndentAsync(SqlConnection c, SqlTransaction tx, long admissionId, int facilityId, int? storeId, string priority,
        string? remarks, int? doctorId, IReadOnlyList<PharmLine> lines, bool mayDiscount, string by)
    {
        if (lines.Count == 0) throw Invalid("lines", "Add at least one medicine or item");
        await Lock(c, tx, admissionId);
        var a = await LoadAdm(c, tx, admissionId, facilityId, forUpdate: true) ?? throw new NotFound("Admission not found");
        if (a.Status != "ADMITTED") throw new OpdConflict("This patient is not admitted any more.");
        var mode = await PharmacyModeOf(c, tx, a);
        if (mode == "ACCOUNT" && a.FinalBillId is not null)
            throw new OpdConflict("The final bill is made, so nothing more can go on the account. Ask billing to cancel the final bill first.");
        var sid = storeId ?? await DefaultStore(c, tx, a.Id)
            ?? await c.ExecuteScalarAsync<int?>("SELECT TOP 1 StoreId FROM scm.Store WHERE FacilityId = @facilityId AND IsActive = 1 AND IsSaleCounter = 1 ORDER BY Name", new { facilityId }, tx)
            ?? throw new OpdConflict("No pharmacy is set up to sell to patients. Tick 'Sells to patients' on a store in the store master.");
        var storeName = await c.ExecuteScalarAsync<string?>("SELECT Name FROM scm.Store WHERE StoreId = @sid AND FacilityId = @facilityId AND IsActive = 1 AND IsSaleCounter = 1",
            new { sid, facilityId }, tx) ?? throw Invalid("storeId", "Choose the pharmacy");
        int? pharmSvc = null;
        if (mode == "ACCOUNT")
            pharmSvc = await c.ExecuteScalarAsync<int?>("SELECT ServiceId FROM bill.Service WHERE FacilityId = @facilityId AND Code = 'PHARMACY'", new { facilityId }, tx)
                ?? throw new OpdConflict("The service PHARMACY is missing. Run database change 054.");
        var today = Today.ToDateTime(TimeOnly.MinValue);
        var stay = StayAt(await Stays(c, tx, a.Id), DateTime.UtcNow);

        var fy = FinancialYear;
        var indentNo = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "PHIND");
        var indentId = await c.ExecuteScalarAsync<long>(@"INSERT ipd.PharmacyIndent (FacilityId, IndentNo, AdmissionId, PatientId, StoreId, PayMode, Priority, Remarks, DoctorId, OrderedBy)
            OUTPUT INSERTED.IndentId VALUES (@facilityId, @indentNo, @aid, @pid, @sid, @mode, @priority, @remarks, @doctorId, @by)",
            new { facilityId, indentNo, aid = a.Id, pid = a.PatientId, sid, mode, priority, remarks, doctorId, by }, tx);
        decimal total = 0;
        foreach (var l in lines)
        {
            var f = $"lines.{l.Row}.";
            if (l.Qty is < 1 or > 999) throw Invalid(f + "qty", $"Row {l.Row + 1}: quantity 1 to 999");
            var it = await c.QuerySingleOrDefaultAsync<ItemRow>($@"
                SELECT i.ItemId, i.Name, ISNULL(i.IpDiscountPercent, 0) AS DiscountPercent, r.Rate
                  FROM scm.Item i
                  OUTER APPLY (SELECT TOP 1 {BatchRate} AS Rate FROM scm.StockBatch b WHERE b.StoreId = @sid AND b.ItemId = i.ItemId
                                ORDER BY CASE WHEN {Sellable} THEN 0 ELSE 1 END, CASE WHEN {Sellable} THEN ISNULL(b.ExpiryDate, '9999-12-31') END, b.BatchId DESC) r
                 WHERE i.ItemId = @itemId AND i.IsActive = 1 AND i.IsSaleable = 1 AND i.ItemStatus IN ('ACTIVE', 'NO_PURCHASE')",
                new { itemId = l.ItemId, sid, today }, tx) ?? throw Invalid(f + "itemId", $"Row {l.Row + 1}: choose the item from the list");
            if (it.Rate is not { } rate) throw Invalid(f + "itemId", $"Row {l.Row + 1}: {it.Name} has never been stocked in {storeName}, so it has no rate. Choose another item or pharmacy.");
            var pct = l.DiscountPercent is { } dp ? Math.Round(dp, 2) : it.DiscountPercent;
            await CheckLineDiscount(c, tx, f + "discountPercent", pct, it.DiscountPercent, mayDiscount, by);
            var gross = R2(rate * l.Qty);
            var off = R2(gross * pct / 100);
            var lineId = await c.ExecuteScalarAsync<long>(@"INSERT ipd.PharmacyIndentLine (IndentId, ItemId, ItemName, MedOrderId, Qty, UnitRate, DiscountPercent, Amount)
                OUTPUT INSERTED.LineId VALUES (@indentId, @ItemId, @Name, @med, @qty, @rate, @pct, @net)",
                new { indentId, it.ItemId, it.Name, med = l.MedOrderId, qty = l.Qty, rate, pct, net = gross - off }, tx);
            if (pharmSvc is { } svc)
            {
                var chargeId = await c.ExecuteScalarAsync<long>(@"INSERT bill.IpCharge (AdmissionId, ChargeDate, ServiceId, ServiceCode, ServiceName, GroupCode, BedId, WardClassCode, Qty, UnitPrice, BasePrice,
                        GrossAmount, TaxPercent, Source, Remarks, CreatedBy, ItemId, DiscountPercent, DiscountAmount)
                    OUTPUT INSERTED.IpChargeId
                    VALUES (@aid, @today, @svc, 'PHARMACY', @Name, 'PHARM', @bed, @wc, @qty, @rate, @rate, @net, 0, 'PHARM', @indentNo, @by, @ItemId, @pct, @off)",
                    new { aid = a.Id, today, svc, it.Name, bed = stay?.BedId, wc = stay?.WardClassCode, qty = l.Qty, rate, net = gross - off, indentNo, by, it.ItemId, pct, off }, tx);
                await c.ExecuteAsync("UPDATE ipd.PharmacyIndentLine SET IpChargeId = @chargeId WHERE LineId = @lineId", new { chargeId, lineId }, tx);
            }
            total += gross - off;
        }
        await Audit(c, tx, "ipd.PharmacyIndent", indentNo, "C", null, new { what = "Pharmacy request", a.IpNo, store = storeName, mode, lines = lines.Count, total }, by);
        return new WardIndentResult { IndentId = indentId, IndentNo = indentNo, PayMode = mode, StoreName = storeName, Lines = lines.Count, Total = total };
    }

    /// <summary>The ward's pharmacy requests for a patient (latest first).</summary>
    public async Task<List<IndentDto>> WardIndentsAsync(long admissionId, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var ids = (await c.QueryAsync<long>("SELECT IndentId FROM ipd.PharmacyIndent WHERE AdmissionId = @admissionId AND FacilityId = @facilityId ORDER BY IndentId DESC",
            new { admissionId, facilityId })).Take(50).ToList();
        var list = new List<IndentDto>();
        foreach (var id in ids) list.Add(await LoadIndent(c, null, id, withStock: false));
        return list;
    }

    // ================================================================== a line not wanted, or not available

    /// <summary>
    /// Takes the rest of a line off the request. Nothing issued yet: the line (and its charge) is cancelled.
    /// Part issued: the line is cut to what was issued, and its charge follows.
    /// </summary>
    public async Task<IndentDto> CancelIndentLineAsync(long lineId, string? reason, int facilityId, string by, bool? pharmacyAllStores = null)
    {
        var why = Clean(reason, 200) ?? throw Invalid("reason", "Say why the line is taken off");
        await using var c = await _db.OpenAsync();
        var head = await c.QuerySingleOrDefaultAsync<(long IndentId, long AdmissionId, int StoreId)>(@"SELECT i.IndentId, i.AdmissionId, i.StoreId FROM ipd.PharmacyIndentLine l JOIN ipd.PharmacyIndent i ON i.IndentId = l.IndentId
             WHERE l.LineId = @lineId AND i.FacilityId = @facilityId", new { lineId, facilityId });
        if (head.IndentId == 0) throw new NotFound("Line not found");
        if (pharmacyAllStores is { } all) await CheckStore(c, null, head.StoreId, facilityId, by, all);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await Lock(c, tx, head.AdmissionId);
        await CloseLine(c, tx, lineId, why, by);
        await SetIndentStatus(c, tx, head.IndentId, by);
        await tx.CommitAsync();
        return await LoadIndent(c, null, head.IndentId, withStock: true);
    }

    private async Task CloseLine(SqlConnection c, SqlTransaction tx, long lineId, string why, string by)
    {
        var l = await c.QuerySingleAsync<(string Status, int Qty, int IssuedQty, string ItemName)>(
            "SELECT Status, Qty, IssuedQty, ItemName FROM ipd.PharmacyIndentLine WITH (UPDLOCK) WHERE LineId = @lineId", new { lineId }, tx);
        if (l.Status != "PENDING") throw new OpdConflict($"{l.ItemName} is already {(l.Status == "ISSUED" ? "issued" : "taken off")}.");
        if (l.IssuedQty == 0)
            await c.ExecuteAsync(@"UPDATE ipd.PharmacyIndentLine SET Status = 'CANCELLED', CancelReason = @why, CancelledAt = sysutcdatetime(), CancelledBy = @by WHERE LineId = @lineId",
                new { lineId, why, by }, tx);
        else
            await c.ExecuteAsync(@"UPDATE ipd.PharmacyIndentLine SET Qty = IssuedQty, Status = 'ISSUED', CancelReason = @why, CancelledAt = sysutcdatetime(), CancelledBy = @by WHERE LineId = @lineId",
                new { lineId, why = $"{l.Qty - l.IssuedQty} not issued: {why}", by }, tx);
        await SyncLineCharge(c, tx, lineId, by);
    }

    /// <summary>
    /// Brings a line's amount, and its account charge, in step with what was issued (at each batch's rate) and what is still to come
    /// (at the rate when ordered). A line taken off cancels its charge.
    /// </summary>
    private static async Task SyncLineCharge(SqlConnection c, SqlTransaction tx, long lineId, string by)
    {
        var l = await c.QuerySingleAsync<(int Qty, int IssuedQty, decimal UnitRate, decimal DiscountPercent, string Status, long? IpChargeId, string ItemName)>(
            "SELECT Qty, IssuedQty, UnitRate, DiscountPercent, Status, IpChargeId, ItemName FROM ipd.PharmacyIndentLine WHERE LineId = @lineId", new { lineId }, tx);
        // what came back to the pharmacy (change 092) is not charged
        var (issuedValue, returned) = await c.QuerySingleAsync<(decimal, int)>(
            "SELECT ISNULL(SUM((Qty - ReturnedQty) * UnitRate), 0), ISNULL(SUM(ReturnedQty), 0) FROM ipd.PharmacyIssue WHERE LineId = @lineId", new { lineId }, tx);
        var chargeQty = l.Qty - returned;
        var gross = l.Status == "CANCELLED" ? 0 : R2(issuedValue + (l.Qty - l.IssuedQty) * l.UnitRate);
        var off = R2(gross * l.DiscountPercent / 100);
        await c.ExecuteAsync("UPDATE ipd.PharmacyIndentLine SET Amount = @net WHERE LineId = @lineId", new { lineId, net = gross - off }, tx);
        if (l.IpChargeId is not { } chargeId) return;
        var ch = await c.QuerySingleAsync<(string Status, long? BillId, decimal GrossAmount, int Qty)>(
            "SELECT Status, BillId, GrossAmount, Qty FROM bill.IpCharge WITH (UPDLOCK) WHERE IpChargeId = @chargeId", new { chargeId }, tx);
        if (ch.Status != "ACTIVE") return;   // taken off by billing: stays off
        if (l.Status == "CANCELLED" || chargeQty <= 0)
        {
            if (ch.BillId is not null) throw new OpdConflict($"{l.ItemName} is already on the final bill. Ask billing to cancel the final bill first.");
            await c.ExecuteAsync(@"UPDATE bill.IpCharge SET Status = 'CANCELLED', CancelReason = @why, CancelledAt = sysutcdatetime(), CancelledBy = @by
                 WHERE IpChargeId = @chargeId", new { chargeId, by, why = l.Status == "CANCELLED" ? "Pharmacy request line taken off" : "All returned to the pharmacy" }, tx);
            return;
        }
        if (ch.GrossAmount == gross - off && ch.Qty == chargeQty) return;
        if (ch.BillId is not null) throw new OpdConflict($"{l.ItemName} is already on the final bill. Ask billing to cancel the final bill first.");
        var unit = R2(gross / chargeQty);
        await c.ExecuteAsync(@"UPDATE bill.IpCharge SET Qty = @qty, UnitPrice = @unit, BasePrice = @unit, GrossAmount = @net, DiscountAmount = @off WHERE IpChargeId = @chargeId",
            new { chargeId, qty = chargeQty, unit, net = gross - off, off }, tx);
    }

    private static async Task SetIndentStatus(SqlConnection c, SqlTransaction tx, long indentId, string by)
    {
        var s = await c.QuerySingleAsync<(int Total, int Pending, int Cancelled, int Issued)>(@"
            SELECT COUNT(*), SUM(CASE WHEN Status = 'PENDING' THEN 1 ELSE 0 END), SUM(CASE WHEN Status = 'CANCELLED' THEN 1 ELSE 0 END),
                   SUM(CASE WHEN IssuedQty > 0 THEN 1 ELSE 0 END)
              FROM ipd.PharmacyIndentLine WHERE IndentId = @indentId", new { indentId }, tx);
        var status = s.Pending > 0 ? (s.Issued > 0 ? "PARTIAL" : "PENDING") : s.Cancelled == s.Total ? "CANCELLED" : "ISSUED";
        await c.ExecuteAsync(@"UPDATE ipd.PharmacyIndent SET Status = @status,
                IssuedAt = CASE WHEN @status = 'ISSUED' AND IssuedAt IS NULL THEN sysutcdatetime() ELSE IssuedAt END,
                IssuedBy = CASE WHEN @status = 'ISSUED' AND IssuedBy IS NULL THEN @by ELSE IssuedBy END
             WHERE IndentId = @indentId", new { indentId, status, by }, tx);
    }

    // ================================================================== the pharmacy

    /// <summary>True for a pharmacy bill (kind PH) of this unit: the pharmacy may print it.</summary>
    public async Task<bool> IsPharmacyBillAsync(long billId, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bill.Bill WHERE BillId = @billId AND FacilityId = @facilityId AND BillKind = 'PH'", new { billId, facilityId }) > 0;
    }

    private static async Task CheckStore(SqlConnection c, IDbTransaction? tx, int storeId, int facilityId, string username, bool allStores)
    {
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM scm.Store WHERE StoreId = @storeId AND FacilityId = @facilityId", new { storeId, facilityId }, tx) == 0)
            throw new NotFound("Pharmacy not found");
        if (allStores) return;
        if (await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM scm.UserStore us JOIN sec.AppUser u ON u.UserId = us.UserId WHERE us.StoreId = @storeId AND u.Username = @username",
                new { storeId, username }, tx) == 0)
            throw new OpdConflict("You are not assigned to this pharmacy. Ask the administrator to add you in the store master.");
    }

    /// <summary>The pharmacies this user issues from: all selling stores for the administrator, else the ones assigned to them.</summary>
    public async Task<List<WardStoreDto>> PharmacyStoresAsync(int facilityId, string username, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<WardStoreDto>(@"SELECT s.StoreId AS Id, s.Name FROM scm.Store s
             WHERE s.FacilityId = @facilityId AND s.IsActive = 1 AND s.IsSaleCounter = 1
               AND (@allStores = 1 OR EXISTS (SELECT 1 FROM scm.UserStore us JOIN sec.AppUser u ON u.UserId = us.UserId WHERE us.StoreId = s.StoreId AND u.Username = @username))
             ORDER BY s.Name", new { facilityId, username, allStores })).ToList();
    }

    /// <summary>Requests to a pharmacy. status: open (default: pending or part issued), issued, cancelled, all.</summary>
    public async Task<List<IndentListItem>> PharmacyIndentsAsync(int storeId, string? status, DateOnly? from, DateOnly? to, string? q, int facilityId, string username, bool allStores)
    {
        var st = (Clean(status, 12) ?? "open").ToLowerInvariant();
        if (st is not ("open" or "issued" or "cancelled" or "all")) throw Invalid("status", "Status: open, issued, cancelled or all");
        var term = Clean(q, 60)?.ToUpperInvariant();
        var t = to ?? Today; var f = from ?? t.AddDays(-7);
        await using var c = await _db.OpenAsync();
        await CheckStore(c, null, storeId, facilityId, username, allStores);
        return (await c.QueryAsync<IndentListItem>(@"
            SELECT TOP 300 i.IndentId AS Id, i.IndentNo, i.OrderedAt, i.OrderedBy, i.Priority, i.Status, i.PayMode, i.StoreId, s.Name AS StoreName,
                   a.AdmissionId, a.IpNo, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName, bd.Code AS BedCode, w.Name AS WardName,
                   (SELECT COUNT(*) FROM ipd.PharmacyIndentLine l WHERE l.IndentId = i.IndentId) AS LineCount,
                   (SELECT COUNT(*) FROM ipd.PharmacyIndentLine l WHERE l.IndentId = i.IndentId AND l.Status = 'PENDING') AS PendingLines,
                   (SELECT ISNULL(SUM(l.Amount), 0) FROM ipd.PharmacyIndentLine l WHERE l.IndentId = i.IndentId AND l.Status <> 'CANCELLED') AS Amount
              FROM ipd.PharmacyIndent i
              JOIN scm.Store s ON s.StoreId = i.StoreId
              JOIN ipd.Admission a ON a.AdmissionId = i.AdmissionId
              JOIN pat.Patient p ON p.PatientId = i.PatientId
              OUTER APPLY (SELECT TOP 1 x.BedId FROM ipd.AdmissionBed x WHERE x.AdmissionId = a.AdmissionId ORDER BY CASE WHEN x.ToAt IS NULL THEN 0 ELSE 1 END, x.FromAt DESC) cb
              LEFT JOIN ipd.Bed bd ON bd.BedId = cb.BedId
              LEFT JOIN ipd.Room r ON r.RoomId = bd.RoomId
              LEFT JOIN ipd.Ward w ON w.WardId = r.WardId
             WHERE i.FacilityId = @facilityId AND i.StoreId = @storeId
               AND (   (@st = 'open' AND i.Status IN ('PENDING', 'PARTIAL'))
                    OR (@st <> 'open' AND (@st = 'all' OR i.Status = UPPER(@st))
                        AND i.OrderedAt >= DATEADD(minute, -@off, CAST(@f AS datetime2)) AND i.OrderedAt < DATEADD(minute, -@off, DATEADD(day, 1, CAST(@t AS datetime2)))))
               AND (@term IS NULL OR i.IndentNo LIKE '%' + @term + '%' OR a.IpNo LIKE @term + '%' OR p.Uhid LIKE @term + '%' OR p.SearchName LIKE '%' + @term + '%')
             ORDER BY CASE i.Priority WHEN 'STAT' THEN 0 WHEN 'URGENT' THEN 1 ELSE 2 END, i.OrderedAt",
            new { facilityId, storeId, st, f = f.ToDateTime(TimeOnly.MinValue), t = t.ToDateTime(TimeOnly.MinValue), off = _off, term })).ToList();
    }

    public async Task<IndentDto> PharmacyIndentAsync(long id, int facilityId, string username, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        var storeId = await c.ExecuteScalarAsync<int?>("SELECT StoreId FROM ipd.PharmacyIndent WHERE IndentId = @id AND FacilityId = @facilityId", new { id, facilityId })
            ?? throw new NotFound("Request not found");
        await CheckStore(c, null, storeId, facilityId, username, allStores);
        return await LoadIndent(c, null, id, withStock: true);
    }

    private sealed class IssueRow
    {
        public long LineId { get; set; }
        public long Id { get; set; }
        public string BatchNo { get; set; } = "";
        public DateTime? Expiry { get; set; }
        public int Qty { get; set; }
        public decimal UnitRate { get; set; }
        public long? BillId { get; set; }
        public string? BillNo { get; set; }
        public DateTime IssuedAt { get; set; }
        public string IssuedBy { get; set; } = "";
    }

    private async Task<IndentDto> LoadIndent(SqlConnection c, IDbTransaction? tx, long id, bool withStock)
    {
        var d = await c.QuerySingleOrDefaultAsync<IndentDto>(@"
            SELECT i.IndentId AS Id, i.IndentNo, i.OrderedAt, i.OrderedBy, doc.FullName AS DoctorName, i.Priority, i.Status, i.PayMode, i.Remarks, i.StoreId, s.Name AS StoreName,
                   a.AdmissionId, a.IpNo, a.Status AS AdmissionStatus, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName, p.GenderCode,
                   CAST(p.DateOfBirth AS datetime2) AS DateOfBirth, bd.Code AS BedCode, w.Name AS WardName, pt.Name AS PayerTypeName, i.IssuedAt, i.IssuedBy
              FROM ipd.PharmacyIndent i
              JOIN scm.Store s ON s.StoreId = i.StoreId
              JOIN ipd.Admission a ON a.AdmissionId = i.AdmissionId
              JOIN pat.Patient p ON p.PatientId = i.PatientId
              LEFT JOIN opd.Doctor doc ON doc.DoctorId = i.DoctorId
              LEFT JOIN core.PayerType pt ON pt.Code = ISNULL(a.PayerTypeCode, a.PayerType)
              OUTER APPLY (SELECT TOP 1 x.BedId FROM ipd.AdmissionBed x WHERE x.AdmissionId = a.AdmissionId ORDER BY CASE WHEN x.ToAt IS NULL THEN 0 ELSE 1 END, x.FromAt DESC) cb
              LEFT JOIN ipd.Bed bd ON bd.BedId = cb.BedId
              LEFT JOIN ipd.Room r ON r.RoomId = bd.RoomId
              LEFT JOIN ipd.Ward w ON w.WardId = r.WardId
             WHERE i.IndentId = @id", new { id }, tx) ?? throw new NotFound("Request not found");
        var today = Today.ToDateTime(TimeOnly.MinValue);
        d.Lines = (await c.QueryAsync<IndentLineDto>($@"
            SELECT l.LineId AS Id, l.ItemId, l.ItemName, i.GenericName AS Generic, i.IssueUom, l.MedOrderId, m.Dose, m.FrequencyCode, l.Qty, l.IssuedQty, l.UnitRate, l.DiscountPercent,
                   l.Amount, l.Status, l.CancelReason,
                   {(withStock ? $"ISNULL((SELECT SUM(b.Qty) FROM scm.StockBatch b WHERE b.StoreId = @storeId AND b.ItemId = l.ItemId AND {Sellable}), 0)" : "0")} AS Stock
              FROM ipd.PharmacyIndentLine l
              JOIN scm.Item i ON i.ItemId = l.ItemId
              LEFT JOIN nur.MedOrder m ON m.MedOrderId = l.MedOrderId
             WHERE l.IndentId = @id ORDER BY l.LineId", new { id, storeId = d.StoreId, today }, tx)).ToList();
        var issues = (await c.QueryAsync<IssueRow>(@"
            SELECT x.LineId, x.IssueId AS Id, b.BatchNo, CAST(b.ExpiryDate AS datetime2) AS Expiry, x.Qty, x.UnitRate, x.BillId, bl.BillNo, x.IssuedAt, x.IssuedBy
              FROM ipd.PharmacyIssue x JOIN scm.StockBatch b ON b.BatchId = x.BatchId LEFT JOIN bill.Bill bl ON bl.BillId = x.BillId
             WHERE x.LineId IN (SELECT LineId FROM ipd.PharmacyIndentLine WHERE IndentId = @id) ORDER BY x.IssueId", new { id }, tx)).ToList();
        foreach (var l in d.Lines)
            l.Issues = issues.Where(x => x.LineId == l.Id).Select(x => new IndentIssueDto
            {
                Id = x.Id, BatchNo = x.BatchNo, ExpiryDate = x.Expiry is { } e ? DateOnly.FromDateTime(e) : null, Qty = x.Qty, UnitRate = x.UnitRate,
                BillId = x.BillId, BillNo = x.BillNo, IssuedAt = x.IssuedAt, IssuedBy = x.IssuedBy
            }).ToList();
        if (withStock)
        {
            var itemIds = d.Lines.Where(l => l.Status == "PENDING").Select(l => l.ItemId).Distinct().ToArray();
            if (itemIds.Length > 0)
            {
                var batches = (await c.QueryAsync<(int ItemId, long BatchId, string BatchNo, DateTime? Expiry, decimal Qty, decimal Rate)>($@"
                    SELECT b.ItemId, b.BatchId, b.BatchNo, CAST(b.ExpiryDate AS datetime2), b.Qty, {BatchRate}
                      FROM scm.StockBatch b JOIN scm.Item i ON i.ItemId = b.ItemId
                     WHERE b.StoreId = @storeId AND b.ItemId IN @itemIds AND {Sellable}
                     ORDER BY ISNULL(b.ExpiryDate, '9999-12-31'), b.BatchId", new { storeId = d.StoreId, itemIds, today }, tx)).ToList();
                foreach (var l in d.Lines.Where(l => l.Status == "PENDING"))
                    l.Batches = batches.Where(b => b.ItemId == l.ItemId).Select(b => new IndentBatchDto
                    {
                        BatchId = b.BatchId, BatchNo = b.BatchNo, ExpiryDate = b.Expiry is { } e ? DateOnly.FromDateTime(e) : null, Qty = b.Qty, Rate = b.Rate
                    }).ToList();
            }
        }
        d.Bills = (await c.QueryAsync<IndentBillDto>(@"SELECT DISTINCT bl.BillId AS Id, bl.BillNo, bl.BillDate, bl.NetAmount, bl.PaidAmount, bl.Status
              FROM ipd.PharmacyIssue x JOIN bill.Bill bl ON bl.BillId = x.BillId
             WHERE x.LineId IN (SELECT LineId FROM ipd.PharmacyIndentLine WHERE IndentId = @id) ORDER BY bl.BillId", new { id }, tx)).ToList();
        return d;
    }

    /// <summary>
    /// Issues what the pharmacy has now, first expiry first, and closes what it does not have (CloseRest).
    /// An account request's charges follow what was issued; a cash request is paid now on a pharmacy bill.
    /// </summary>
    public async Task<IndentDto> IssueAsync(long indentId, IssueRequest b, int facilityId, string username, bool allStores)
    {
        var want = (b.Lines ?? new()).Where(x => x.Qty > 0 || x.CloseRest).ToList();
        if (want.Count == 0) throw Invalid("lines", "Enter the quantity to issue on at least one line");
        if (want.Any(x => x.Qty < 0 || x.Qty > 999)) throw Invalid("lines", "Quantity: 0 to 999");
        var payments = b.Payments ?? new List<PaymentInput>();
        foreach (var pm in payments)
        {
            var mode = (pm.Mode ?? "").Trim().ToUpperInvariant();
            if (!PayModes.Contains(mode)) throw Invalid("payments", "Choose how the money is paid");
            if (pm.Amount <= 0 || R2(pm.Amount) != pm.Amount) throw Invalid("payments", "Enter the amount received, in rupees and paise");
            if (mode != "CASH" && Clean(pm.Reference, 60) is null) throw Invalid("payments", "Enter the card, UPI, cheque or bank reference");
        }

        await using var c = await _db.OpenAsync();
        var head = await c.QuerySingleOrDefaultAsync<(long AdmissionId, int StoreId, string IndentNo, string PayMode)>(
            "SELECT AdmissionId, StoreId, IndentNo, PayMode FROM ipd.PharmacyIndent WHERE IndentId = @indentId AND FacilityId = @facilityId", new { indentId, facilityId })
            ;
        if (head.IndentNo is null) throw new NotFound("Request not found");
        await CheckStore(c, null, head.StoreId, facilityId, username, allStores);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await Lock(c, tx, head.AdmissionId);
        var a = await LoadAdm(c, tx, head.AdmissionId, facilityId, forUpdate: true) ?? throw new NotFound("Admission not found");
        if (head.PayMode == "ACCOUNT" && a.FinalBillId is not null)
            throw new OpdConflict("The final bill is made, so the account is closed. Ask billing to cancel the final bill to issue on the account.");
        var today = Today.ToDateTime(TimeOnly.MinValue);
        var issued = new List<(long LineId, string ItemName, int Qty, decimal Value, decimal Pct)>();
        var newIssueIds = new List<long>();
        foreach (var w in want)
        {
            var l = await c.QuerySingleOrDefaultAsync<(long IndentId, int ItemId, string ItemName, int Qty, int IssuedQty, string Status, decimal DiscountPercent)>(
                "SELECT IndentId, ItemId, ItemName, Qty, IssuedQty, Status, DiscountPercent FROM ipd.PharmacyIndentLine WITH (UPDLOCK) WHERE LineId = @LineId", new { w.LineId }, tx);
            if (l.IndentId != indentId) throw Invalid("lines", "A line is not on this request. Reload the screen.");
            if (l.Status != "PENDING") throw new OpdConflict($"{l.ItemName} is already {(l.Status == "ISSUED" ? "issued" : "taken off")}. Reload the screen.");
            if (w.Qty > l.Qty - l.IssuedQty) throw Invalid("lines", $"{l.ItemName}: only {l.Qty - l.IssuedQty} is left to issue");
            if (w.Qty > 0)
            {
                var batches = (await c.QueryAsync<(long BatchId, decimal Qty, decimal UnitMrp, decimal Rate)>($@"
                    SELECT b.BatchId, b.Qty, b.UnitMrp, {BatchRate} FROM scm.StockBatch b WITH (UPDLOCK) JOIN scm.Item i ON i.ItemId = b.ItemId
                     WHERE b.StoreId = @StoreId AND b.ItemId = @ItemId AND {Sellable}
                     ORDER BY ISNULL(b.ExpiryDate, '9999-12-31'), b.BatchId", new { head.StoreId, l.ItemId, today }, tx)).ToList();
                var have = batches.Sum(x => Math.Floor(x.Qty));
                if (have < w.Qty) throw new OpdConflict($"{l.ItemName}: only {have:0} in stock that can be sold. Issue that much and close the rest, or receive stock first.");
                var left = w.Qty;
                decimal value = 0;
                foreach (var bt in batches)
                {
                    if (left == 0) break;
                    var take = (int)Math.Min(left, Math.Floor(bt.Qty));
                    if (take <= 0) continue;
                    var cost = await Hmis.Api.Scm.ScmService.StockOut(c, tx, facilityId, bt.BatchId, take, "SALE", "IPISSUE", indentId, head.IndentNo, username);
                    newIssueIds.Add(await c.ExecuteScalarAsync<long>(@"INSERT ipd.PharmacyIssue (LineId, BatchId, Qty, UnitMrp, UnitCost, UnitRate, IssuedBy)
                        OUTPUT INSERTED.IssueId VALUES (@LineId, @BatchId, @take, @UnitMrp, @cost, @Rate, @username)",
                        new { w.LineId, bt.BatchId, take, bt.UnitMrp, cost, bt.Rate, username }, tx));
                    value += take * bt.Rate;
                    left -= take;
                }
                await c.ExecuteAsync("UPDATE ipd.PharmacyIndentLine SET IssuedQty = IssuedQty + @q, Status = CASE WHEN IssuedQty + @q = Qty THEN 'ISSUED' ELSE Status END WHERE LineId = @LineId",
                    new { q = w.Qty, w.LineId }, tx);
                issued.Add((w.LineId, l.ItemName, w.Qty, R2(value), l.DiscountPercent));
            }
            var stillPending = await c.ExecuteScalarAsync<string>("SELECT Status FROM ipd.PharmacyIndentLine WHERE LineId = @LineId", new { w.LineId }, tx) == "PENDING";
            if (w.CloseRest && stillPending) await CloseLine(c, tx, w.LineId, "Not available in the pharmacy", username);
            else await SyncLineCharge(c, tx, w.LineId, username);
        }

        // a cash request is paid now, on a pharmacy bill for what was issued
        long? billId = null;
        if (head.PayMode == "CASH" && issued.Count > 0)
        {
            var rows = issued.Select(x => new { x.LineId, x.ItemName, x.Qty, Gross = x.Value, Disc = R2(x.Value * x.Pct / 100) }).ToList();
            var gross = rows.Sum(x => x.Gross);
            var disc = rows.Sum(x => x.Disc);
            var exact = gross - disc;
            var net = Math.Round(exact, 0, MidpointRounding.AwayFromZero);
            var paid = payments.Sum(x => R2(x.Amount));
            if (paid != net) throw Invalid("payments", net == 0 ? "Nothing to collect" : $"Collect ₹{net:0.00} for what is issued now (entered ₹{paid:0.00})");
            var fy = FinancialYear;
            var billNo = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "PHBILL");
            var svc = await c.ExecuteScalarAsync<int?>("SELECT ServiceId FROM bill.Service WHERE FacilityId = @facilityId AND Code = 'PHARMACY'", new { facilityId }, tx)
                ?? throw new OpdConflict("The service PHARMACY is missing. Run database change 054.");
            billId = await c.ExecuteScalarAsync<long>(@"
                INSERT bill.Bill (BillNo, FacilityId, PatientId, PayerTypeCode, BillType, BillKind, GrossAmount, DiscountAmount, TaxAmount, RoundOff, NetAmount,
                                  PaidAmount, CreditAmount, FreeAmount, DueAmount, Remarks, CreatedBy, AdmissionId)
                OUTPUT INSERTED.BillId
                VALUES (@billNo, @facilityId, @pid, @ptype, 'CASH', 'PH', @gross, @disc, 0, @round, @net, @net, 0, 0, 0, @remarks, @username, @aid)",
                new { billNo, facilityId, pid = a.PatientId, ptype = a.PayerTypeCode ?? a.PayerType, gross, disc, round = net - exact, net, remarks = $"Pharmacy request {head.IndentNo}", username, aid = a.Id }, tx);
            short lineNo = 0;
            foreach (var x in rows)
                await c.ExecuteAsync(@"INSERT bill.BillLine (BillId, [LineNo], ServiceId, ServiceCode, ServiceName, Qty, UnitPrice, BasePrice, GrossAmount, DiscountAmount, TaxPercent, TaxAmount, NetAmount, ServiceDate)
                    VALUES (@billId, @lineNo, @svc, 'PHARMACY', @ItemName, @Qty, @unit, @unit, @Gross, @Disc, 0, 0, @net, @today)",
                    new { billId, lineNo = ++lineNo, svc, x.ItemName, x.Qty, unit = R2(x.Gross / x.Qty), x.Gross, x.Disc, net = x.Gross - x.Disc, today }, tx);
            if (payments.Count > 0)
            {
                var receiptNo = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "RECEIPT");
                foreach (var pm in payments)
                    await c.ExecuteAsync("INSERT bill.Payment (BillId, ReceiptNo, Mode, Amount, Reference, ReceivedBy) VALUES (@billId, @receiptNo, @mode, @amount, @reference, @username)",
                        new { billId, receiptNo, mode = pm.Mode!.Trim().ToUpperInvariant(), amount = R2(pm.Amount), reference = Clean(pm.Reference, 60), username }, tx);
            }
            await c.ExecuteAsync("UPDATE ipd.PharmacyIssue SET BillId = @billId WHERE IssueId IN @ids", new { billId, ids = newIssueIds }, tx);
            await Audit(c, tx, "Bill", billNo, "C", null, new { what = "Pharmacy bill", head.IndentNo, a.IpNo, gross, disc, net }, username);
        }
        else if (payments.Count > 0) throw Invalid("payments", head.PayMode == "ACCOUNT" ? "This request goes on the IP account: no payment is taken here" : "Nothing is issued, so nothing is collected");

        await SetIndentStatus(c, tx, indentId, username);
        await Audit(c, tx, "ipd.PharmacyIndent", head.IndentNo, "U", null,
            new { what = "Pharmacy issue", a.IpNo, issued = issued.Select(x => new { x.ItemName, x.Qty, x.Value }), closed = want.Where(x => x.CloseRest).Select(x => x.LineId), billId }, username);
        await tx.CommitAsync();
        return await LoadIndent(c, null, indentId, withStock: true);
    }
}
