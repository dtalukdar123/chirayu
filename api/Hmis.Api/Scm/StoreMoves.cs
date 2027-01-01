using System.Data;
using Dapper;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Scm;

/// <summary>
/// Change 096: stock moving between stores.
///   Indent    a store (ward, department, sub-store, pharmacy) asks its supplying store for items.
///   Issue     the supplying store sends stock against the indent, batch by batch, by first expiry; the stock leaves
///             the supplying store at once and is "in transit" until the receiving store confirms it.
///   Receive   the receiving store confirms what arrived. What did not arrive goes back to the sender's batch
///             (and, for an issue, back to "still to issue" on the indent).
///   Return    a department sends stock back (excess, near expiry, damaged ...); received the same way.
///   Count     physical stock verification: the system quantity of every batch is frozen, the store counts,
///             and the differences are posted as stock adjustments by someone with scm.adjust.
/// </summary>
public sealed partial class ScmService
{
    public sealed record IndentLineIn(int ItemId, decimal Qty, string? Remarks);
    public sealed record IndentIn(int FromStoreId, int ToStoreId, string? Priority, DateOnly? NeededBy, string? Remarks, List<IndentLineIn>? Lines);
    public sealed record ReasonIn(string? Reason);
    public sealed record IssueLineIn(short LineNum, decimal Qty);
    public sealed record IssueIn(List<IssueLineIn>? Lines, string? Remarks);
    public sealed record ReceiveLineIn(short LineNum, decimal ReceivedQty, string? Note);
    public sealed record ReceiveIn(List<ReceiveLineIn>? Lines, string? Note);
    public sealed record ReturnLineIn(long BatchId, decimal Qty, string? ReasonCode, string? Note);
    public sealed record ReturnIn(int FromStoreId, int? ToStoreId, string? Remarks, List<ReturnLineIn>? Lines);
    public sealed record CountIn(int StoreId, int? ItemGroupId, int? CategoryId, string? Remarks);
    public sealed record CountLineIn(int LineNum, decimal? CountedQty, string? Note);
    public sealed record CountLinesIn(List<CountLineIn>? Lines);

    private static decimal Q3(decimal v) => Math.Round(v, 3, MidpointRounding.AwayFromZero);

    private async Task<(string Name, string Type, bool Active, int Facility, int? IndentTo)> StoreInfo(SqlConnection c, IDbTransaction? tx, int storeId) =>
        await c.QuerySingleOrDefaultAsync<(string, string, bool, int, int?)>("SELECT Name, StoreType, IsActive, FacilityId, IndentToStoreId FROM scm.Store WHERE StoreId = @storeId", new { storeId }, tx);

    // ================================================================== items for an indent or a return

    /// <summary>Items with the stock in the asking store and in the supplying store.</summary>
    public async Task<IEnumerable<dynamic>> IndentItemsAsync(int fromStoreId, int toStoreId, string? q, int facilityId, string username, bool allStores)
    {
        var term = Clean(q, 60);
        if (term is null || term.Length < 2) return Array.Empty<object>();
        await using var c = await _db.OpenAsync();
        await CheckStoreAccess(c, null, fromStoreId, facilityId, username, allStores);
        var ids = await ItemFinder.FindAsync(c, term, 60, "i.IsActive = 1");
        if (ids.Count == 0) return Array.Empty<object>();
        return await c.QueryAsync(@"
            SELECT TOP 30 i.ItemId AS id, i.Code AS code, i.Name AS name, i.GenericName AS generic, i.IssueUom AS uom,
                   ISNULL((SELECT SUM(b.Qty) FROM scm.StockBatch b WHERE b.StoreId = @fromStoreId AND b.ItemId = i.ItemId), 0) AS myStock,
                   ISNULL((SELECT SUM(b.Qty) FROM scm.StockBatch b WHERE b.StoreId = @toStoreId AND b.ItemId = i.ItemId AND (b.ExpiryDate IS NULL OR b.ExpiryDate >= @today)), 0) AS theirStock,
                   COALESCE(l.MaxLevel, i.MaxLevel) AS maxLevel, COALESCE(l.ReorderLevel, i.ReorderLevel) AS reorderLevel
              FROM OPENJSON(@ids) j JOIN scm.Item i ON i.ItemId = CAST(j.[value] AS int)
              LEFT JOIN scm.ItemStoreLevel l ON l.StoreId = @fromStoreId AND l.ItemId = i.ItemId
             ORDER BY CAST(j.[key] AS int)",
            new { fromStoreId, toStoreId, ids = System.Text.Json.JsonSerializer.Serialize(ids), today = Today.ToDateTime(TimeOnly.MinValue) });
    }

    /// <summary>Batches with stock in a store (for a department return).</summary>
    public async Task<IEnumerable<dynamic>> StoreBatchesAsync(int storeId, string? q, int facilityId, string username, bool allStores)
    {
        var term = Clean(q, 60);
        if (term is null || term.Length < 2) return Array.Empty<object>();
        await using var c = await _db.OpenAsync();
        await CheckStoreAccess(c, null, storeId, facilityId, username, allStores);
        var ids = await ItemFinder.FindAsync(c, term, 60, null);
        if (ids.Count == 0) return Array.Empty<object>();
        return await c.QueryAsync(@"
            SELECT TOP 60 b.BatchId AS batchId, i.ItemId AS itemId, i.Name AS name, i.IssueUom AS uom, NULLIF(b.BatchNo, '') AS batchNo, b.ExpiryDate AS expiry,
                   b.Qty AS qty, b.UnitCost AS unitCost, b.UnitMrp AS unitMrp, CAST(CASE WHEN b.ExpiryDate < @today THEN 1 ELSE 0 END AS bit) AS expired
              FROM OPENJSON(@ids) j JOIN scm.Item i ON i.ItemId = CAST(j.[value] AS int)
              JOIN scm.StockBatch b ON b.ItemId = i.ItemId AND b.StoreId = @storeId AND b.Qty > 0
             ORDER BY CAST(j.[key] AS int), ISNULL(b.ExpiryDate, '9999-12-31'), b.BatchId",
            new { storeId, ids = System.Text.Json.JsonSerializer.Serialize(ids), today = Today.ToDateTime(TimeOnly.MinValue) });
    }

    // ================================================================== indents

    public async Task<object> CreateIndentAsync(IndentIn b, int facilityId, string by, bool allStores)
    {
        var priority = (b.Priority ?? "NORMAL").Trim().ToUpperInvariant();
        if (priority is not ("NORMAL" or "URGENT")) throw Invalid("priority", "Normal or urgent");
        if (b.FromStoreId == b.ToStoreId) throw Invalid("toStoreId", "Choose another store to indent from");
        var lines = (b.Lines ?? new()).Where(x => x.Qty != 0).ToList();
        if (lines.Count == 0) throw Invalid("lines", "Add the items needed");
        if (lines.Count > 200) throw Invalid("lines", "Up to 200 items on one indent");
        if (lines.Any(x => x.Qty <= 0 || x.Qty > 1000000 || Q3(x.Qty) != x.Qty)) throw Invalid("lines", "Enter the quantity needed (up to 3 decimals)");
        if (lines.GroupBy(x => x.ItemId).Any(g => g.Count() > 1)) throw Invalid("lines", "Each item once: change its quantity");
        if (b.NeededBy is { } nb && nb < Today) throw Invalid("neededBy", "Needed by cannot be in the past");
        await using var c = await _db.OpenAsync();
        await CheckStoreAccess(c, null, b.FromStoreId, facilityId, by, allStores);
        var to = await StoreInfo(c, null, b.ToStoreId);
        if (to.Name is null || !to.Active || to.Facility != facilityId) throw Invalid("toStoreId", "Choose an active store");
        var itemIds = lines.Select(x => x.ItemId).ToArray();
        var ok = (await c.QueryAsync<int>("SELECT ItemId FROM scm.Item WHERE ItemId IN @itemIds AND IsActive = 1", new { itemIds })).ToHashSet();
        if (itemIds.Any(i => !ok.Contains(i))) throw Invalid("lines", "An item on the indent is not active. Remove it.");
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var fy = FinancialYear;
        var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "SINDENT");
        var id = await c.ExecuteScalarAsync<long>(@"INSERT scm.Indent (IndentNo, FacilityId, FromStoreId, ToStoreId, Priority, NeededBy, Remarks, CreatedBy)
            OUTPUT INSERTED.IndentId VALUES (@no, @facilityId, @FromStoreId, @ToStoreId, @priority, @nb, @remarks, @by)",
            new { no, facilityId, b.FromStoreId, b.ToStoreId, priority, nb = b.NeededBy?.ToDateTime(TimeOnly.MinValue), remarks = Clean(b.Remarks, 300), by }, tx);
        short n = 0;
        foreach (var l in lines)
            await c.ExecuteAsync("INSERT scm.IndentLine (IndentId, LineNum, ItemId, Qty, Remarks) VALUES (@id, @n, @ItemId, @Qty, @r)",
                new { id, n = ++n, l.ItemId, l.Qty, r = Clean(l.Remarks, 200) }, tx);
        await Audit(c, tx, "scm.Indent", no, "C", null, new { b.FromStoreId, b.ToStoreId, priority, lines = lines.Count }, by);
        await tx.CommitAsync();
        return await IndentAsync(id, facilityId, by, true);
    }

    private const string IndentHeadSql = @"SELECT d.IndentId AS id, d.IndentNo AS indentNo, d.FromStoreId AS fromStoreId, f.Name AS fromStore, d.ToStoreId AS toStoreId, t.Name AS toStore,
               d.Priority AS priority, d.NeededBy AS neededBy, d.Status AS status, d.Remarks AS remarks, d.CreatedAt AS createdAt, d.CreatedBy AS createdBy,
               d.ClosedAt AS closedAt, d.ClosedBy AS closedBy, d.CloseReason AS closeReason,
               (SELECT COUNT(*) FROM scm.IndentLine l WHERE l.IndentId = d.IndentId) AS lineCount,
               (SELECT COUNT(*) FROM scm.IndentLine l WHERE l.IndentId = d.IndentId AND l.IssuedQty < l.Qty) AS openLines,
               (SELECT COUNT(*) FROM scm.Transfer x WHERE x.IndentId = d.IndentId AND x.Status = 'SENT') AS inTransit
          FROM scm.Indent d JOIN scm.Store f ON f.StoreId = d.FromStoreId JOIN scm.Store t ON t.StoreId = d.ToStoreId";

    /// <summary>side: raised (by my stores) or issue (to be issued by my stores). status: open, done, all.</summary>
    public async Task<IEnumerable<dynamic>> IndentsAsync(int storeId, string? side, string? status, DateOnly? from, DateOnly? to, int facilityId, string username, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        await CheckStoreAccess(c, null, storeId, facilityId, username, allStores);
        var col = side == "raised" ? "d.FromStoreId" : "d.ToStoreId";
        var st = (status ?? "open") switch
        {
            "done" => "AND d.Status IN ('ISSUED', 'CLOSED', 'CANCELLED')",
            "all" => "",
            _ => "AND d.Status IN ('SUBMITTED', 'PARTIAL')"
        };
        var f = from ?? Today.AddDays(-90); var t = to ?? Today;
        var dates = st.Contains("'SUBMITTED'") ? "" : "AND d.CreatedAt >= @f0 AND d.CreatedAt < @t1";
        return await c.QueryAsync(IndentHeadSql + $@" WHERE {col} = @storeId {st} {dates}
            ORDER BY CASE WHEN d.Status IN ('SUBMITTED', 'PARTIAL') AND d.Priority = 'URGENT' THEN 0 ELSE 1 END, d.IndentId DESC",
            new { storeId, f0 = f.ToDateTime(TimeOnly.MinValue).AddMinutes(-_utcOffsetMinutes), t1 = t.AddDays(1).ToDateTime(TimeOnly.MinValue).AddMinutes(-_utcOffsetMinutes) });
    }

    public async Task<object> IndentAsync(long id, int facilityId, string username, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        var head = await c.QuerySingleOrDefaultAsync(IndentHeadSql + " WHERE d.IndentId = @id AND d.FacilityId = @facilityId", new { id, facilityId })
            ?? throw new NotFound("Indent not found");
        int fromId = head.fromStoreId, toId = head.toStoreId;
        if (!allStores)
        {
            var mine = await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM scm.UserStore us JOIN sec.AppUser u ON u.UserId = us.UserId
                WHERE u.Username = @username AND us.StoreId IN (@fromId, @toId)", new { username, fromId, toId });
            if (mine == 0) throw new OpdConflict("You are not assigned to either store of this indent.");
        }
        var lines = await c.QueryAsync(@"SELECT l.LineNum AS lineNum, l.ItemId AS itemId, i.Name AS itemName, i.Code AS itemCode, i.IssueUom AS uom, l.Qty AS qty, l.IssuedQty AS issuedQty,
                   l.Remarks AS remarks,
                   ISNULL((SELECT SUM(b.Qty) FROM scm.StockBatch b WHERE b.StoreId = @toId AND b.ItemId = l.ItemId AND (b.ExpiryDate IS NULL OR b.ExpiryDate >= @today)), 0) AS available,
                   ISNULL((SELECT SUM(b.Qty) FROM scm.StockBatch b WHERE b.StoreId = @fromId AND b.ItemId = l.ItemId), 0) AS askerStock
              FROM scm.IndentLine l JOIN scm.Item i ON i.ItemId = l.ItemId WHERE l.IndentId = @id ORDER BY l.LineNum",
            new { id, toId, fromId, today = Today.ToDateTime(TimeOnly.MinValue) });
        var transfers = await c.QueryAsync(@"SELECT TransferId AS id, TransferNo AS transferNo, Status AS status, TotalValue AS totalValue, SentAt AS sentAt, SentBy AS sentBy,
                   ReceivedAt AS receivedAt, ReceivedBy AS receivedBy FROM scm.Transfer WHERE IndentId = @id ORDER BY TransferId", new { id });
        return new { head, lines, transfers };
    }

    public async Task CancelIndentAsync(long id, string? reason, int facilityId, string by, bool allStores)
    {
        var why = Clean(reason, 200) ?? throw Invalid("reason", "Give the reason");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var d = await c.QuerySingleOrDefaultAsync<(string No, int From, string Status)>("SELECT IndentNo, FromStoreId, Status FROM scm.Indent WITH (UPDLOCK) WHERE IndentId = @id AND FacilityId = @facilityId", new { id, facilityId }, tx);
        if (d.No is null) throw new NotFound("Indent not found");
        await CheckStoreAccess(c, tx, d.From, facilityId, by, allStores);
        if (d.Status != "SUBMITTED" || await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM scm.Transfer WHERE IndentId = @id", new { id }, tx) > 0)
            throw new OpdConflict("Only an indent nothing has been issued against can be cancelled. Close it instead.");
        await c.ExecuteAsync("UPDATE scm.Indent SET Status = 'CANCELLED', ClosedAt = SYSUTCDATETIME(), ClosedBy = @by, CloseReason = @why WHERE IndentId = @id", new { id, by, why }, tx);
        await Audit(c, tx, "scm.Indent", d.No, "U", new { d.Status }, new { status = "CANCELLED", why }, by);
        await tx.CommitAsync();
    }

    /// <summary>Closes an indent short: what is still not issued will not be. Either store can close it.</summary>
    public async Task CloseIndentAsync(long id, string? reason, int facilityId, string by, bool allStores)
    {
        var why = Clean(reason, 200) ?? throw Invalid("reason", "Give the reason");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var d = await c.QuerySingleOrDefaultAsync<(string No, int From, int To, string Status)>("SELECT IndentNo, FromStoreId, ToStoreId, Status FROM scm.Indent WITH (UPDLOCK) WHERE IndentId = @id AND FacilityId = @facilityId", new { id, facilityId }, tx);
        if (d.No is null) throw new NotFound("Indent not found");
        try { await CheckStoreAccess(c, tx, d.To, facilityId, by, allStores); } catch (OpdConflict) { await CheckStoreAccess(c, tx, d.From, facilityId, by, allStores); }
        if (d.Status is not ("SUBMITTED" or "PARTIAL")) throw new OpdConflict("This indent is already finished.");
        await c.ExecuteAsync("UPDATE scm.Indent SET Status = 'CLOSED', ClosedAt = SYSUTCDATETIME(), ClosedBy = @by, CloseReason = @why WHERE IndentId = @id", new { id, by, why }, tx);
        await Audit(c, tx, "scm.Indent", d.No, "U", new { d.Status }, new { status = "CLOSED", why }, by);
        await tx.CommitAsync();
    }

    private static Task RefreshIndentStatus(SqlConnection c, IDbTransaction tx, long id) =>
        c.ExecuteAsync(@"UPDATE d SET Status = CASE WHEN x.OpenLines = 0 THEN 'ISSUED' WHEN x.Issued > 0 THEN 'PARTIAL' ELSE 'SUBMITTED' END
              FROM scm.Indent d CROSS APPLY (SELECT SUM(CASE WHEN l.IssuedQty < l.Qty THEN 1 ELSE 0 END) AS OpenLines, SUM(l.IssuedQty) AS Issued
                                               FROM scm.IndentLine l WHERE l.IndentId = d.IndentId) x
             WHERE d.IndentId = @id AND d.Status IN ('SUBMITTED', 'PARTIAL', 'ISSUED')", new { id }, tx);

    // ================================================================== issue against an indent

    /// <summary>Sends stock against an indent. Each line is taken from the supplying store's batches by first expiry (expired batches are left).</summary>
    public async Task<object> IssueAsync(long indentId, IssueIn b, int facilityId, string by, bool allStores)
    {
        var want = (b.Lines ?? new()).Where(x => x.Qty != 0).ToList();
        if (want.Count == 0) throw Invalid("lines", "Enter the quantity to issue");
        if (want.Any(x => x.Qty < 0 || Q3(x.Qty) != x.Qty)) throw Invalid("lines", "Quantity: a positive number, up to 3 decimals");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var d = await c.QuerySingleOrDefaultAsync<(string No, int From, int To, string Status)>(
            "SELECT IndentNo, FromStoreId, ToStoreId, Status FROM scm.Indent WITH (UPDLOCK) WHERE IndentId = @indentId AND FacilityId = @facilityId", new { indentId, facilityId }, tx);
        if (d.No is null) throw new NotFound("Indent not found");
        await CheckStoreAccess(c, tx, d.To, facilityId, by, allStores);
        if (d.Status is not ("SUBMITTED" or "PARTIAL")) throw new OpdConflict("This indent is not open for issue.");
        var fy = FinancialYear;
        var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "SISSUE");
        var tid = await c.ExecuteScalarAsync<long>(@"INSERT scm.Transfer (TransferNo, Kind, FacilityId, IndentId, FromStoreId, ToStoreId, Remarks, TotalValue, SentBy)
            OUTPUT INSERTED.TransferId VALUES (@no, 'ISSUE', @facilityId, @indentId, @To, @From, @remarks, 0, @by)",
            new { no, facilityId, indentId, d.To, d.From, remarks = Clean(b.Remarks, 300), by }, tx);
        short n = 0; decimal value = 0;
        var today = Today.ToDateTime(TimeOnly.MinValue);
        foreach (var w in want)
        {
            var l = await c.QuerySingleOrDefaultAsync<(int ItemId, string Name, decimal Qty, decimal Issued)>(@"SELECT l.ItemId, i.Name, l.Qty, l.IssuedQty FROM scm.IndentLine l WITH (UPDLOCK)
                JOIN scm.Item i ON i.ItemId = l.ItemId WHERE l.IndentId = @indentId AND l.LineNum = @LineNum", new { indentId, w.LineNum }, tx);
            if (l.Name is null) throw Invalid("lines", "A line is not on this indent. Reload the screen.");
            if (w.Qty > l.Qty - l.Issued) throw Invalid("lines", $"{l.Name}: only {l.Qty - l.Issued:0.###} is still to issue");
            var batches = (await c.QueryAsync<(long BatchId, decimal Qty, string BatchNo, DateTime? Expiry, decimal Mrp, decimal Cost)>(@"
                SELECT BatchId, Qty, BatchNo, ExpiryDate, UnitMrp, UnitCost FROM scm.StockBatch WITH (UPDLOCK)
                 WHERE StoreId = @To AND ItemId = @ItemId AND Qty > 0 AND (ExpiryDate IS NULL OR ExpiryDate >= @today)
                 ORDER BY ISNULL(ExpiryDate, '9999-12-31'), BatchId", new { d.To, l.ItemId, today }, tx)).ToList();
            if (batches.Sum(x => x.Qty) < w.Qty) throw new OpdConflict($"{l.Name}: only {batches.Sum(x => x.Qty):0.###} in stock that has not expired");
            var left = w.Qty;
            foreach (var bt in batches)
            {
                if (left <= 0) break;
                var take = Math.Min(left, bt.Qty);
                var cost = await StockOut(c, tx, facilityId, bt.BatchId, take, "ISSUE_OUT", "ISSUE", tid, no, by);
                await c.ExecuteAsync(@"INSERT scm.TransferLine (TransferId, LineNum, ItemId, IndentLineNum, FromBatchId, BatchNo, ExpiryDate, UnitMrp, UnitCost, Qty)
                    VALUES (@tid, @n, @ItemId, @LineNum, @BatchId, @BatchNo, @Expiry, @Mrp, @cost, @take)",
                    new { tid, n = ++n, l.ItemId, w.LineNum, bt.BatchId, bt.BatchNo, bt.Expiry, bt.Mrp, cost, take }, tx);
                value += Math.Round(take * cost, 2);
                left -= take;
            }
            await c.ExecuteAsync("UPDATE scm.IndentLine SET IssuedQty = IssuedQty + @Qty WHERE IndentId = @indentId AND LineNum = @LineNum", new { w.Qty, indentId, w.LineNum }, tx);
        }
        await c.ExecuteAsync("UPDATE scm.Transfer SET TotalValue = @value WHERE TransferId = @tid", new { value, tid }, tx);
        await RefreshIndentStatus(c, tx, indentId);
        await Audit(c, tx, "scm.Transfer", no, "C", null, new { kind = "ISSUE", indent = d.No, lines = n, value }, by);
        await tx.CommitAsync();
        return await TransferAsync(tid, facilityId, by, true);
    }

    // ================================================================== department return

    public async Task<object> CreateReturnAsync(ReturnIn b, int facilityId, string by, bool allStores)
    {
        var lines = (b.Lines ?? new()).Where(x => x.Qty != 0).ToList();
        if (lines.Count == 0) throw Invalid("lines", "Add the stock going back");
        if (lines.Any(x => x.Qty < 0 || Q3(x.Qty) != x.Qty)) throw Invalid("lines", "Quantity: a positive number, up to 3 decimals");
        if (lines.GroupBy(x => x.BatchId).Any(g => g.Count() > 1)) throw Invalid("lines", "Each batch once");
        var remarks = Clean(b.Remarks, 300);
        await using var c = await _db.OpenAsync();
        await CheckStoreAccess(c, null, b.FromStoreId, facilityId, by, allStores);
        var from = await StoreInfo(c, null, b.FromStoreId);
        var toId = b.ToStoreId ?? from.IndentTo ?? throw Invalid("toStoreId", "Choose the store to send it back to");
        if (toId == b.FromStoreId) throw Invalid("toStoreId", "Choose another store");
        var to = await StoreInfo(c, null, toId);
        if (to.Name is null || !to.Active || to.Facility != facilityId) throw Invalid("toStoreId", "Choose an active store");
        foreach (var l in lines)
        {
            var rc = (l.ReasonCode ?? "").Trim().ToUpperInvariant();
            if (!await LookupOk(c, null, "SCM_RETURN_REASON", rc)) throw Invalid("lines", "Choose why each item is going back");
            if (rc == "OTHER" && Clean(l.Note, 200) is null) throw Invalid("lines", "Write what the 'other' reason is");
        }
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var fy = FinancialYear;
        var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "SRETURN");
        var tid = await c.ExecuteScalarAsync<long>(@"INSERT scm.Transfer (TransferNo, Kind, FacilityId, FromStoreId, ToStoreId, Remarks, TotalValue, SentBy)
            OUTPUT INSERTED.TransferId VALUES (@no, 'RETURN', @facilityId, @FromStoreId, @toId, @remarks, 0, @by)", new { no, facilityId, b.FromStoreId, toId, remarks, by }, tx);
        short n = 0; decimal value = 0;
        foreach (var l in lines)
        {
            var bt = await c.QuerySingleOrDefaultAsync<(int StoreId, int ItemId, string BatchNo, DateTime? Expiry, decimal Mrp)>(
                "SELECT StoreId, ItemId, BatchNo, ExpiryDate, UnitMrp FROM scm.StockBatch WHERE BatchId = @BatchId", new { l.BatchId }, tx);
            if (bt.StoreId != b.FromStoreId) throw Invalid("lines", "A batch is not in this store. Reload the screen.");
            var cost = await StockOut(c, tx, facilityId, l.BatchId, l.Qty, "RET_OUT", "SRETURN", tid, no, by);
            await c.ExecuteAsync(@"INSERT scm.TransferLine (TransferId, LineNum, ItemId, FromBatchId, BatchNo, ExpiryDate, UnitMrp, UnitCost, Qty, ReasonCode, Note)
                VALUES (@tid, @n, @ItemId, @BatchId, @BatchNo, @Expiry, @Mrp, @cost, @Qty, @rc, @note)",
                new { tid, n = ++n, bt.ItemId, l.BatchId, bt.BatchNo, bt.Expiry, bt.Mrp, cost, l.Qty, rc = l.ReasonCode!.Trim().ToUpperInvariant(), note = Clean(l.Note, 200) }, tx);
            value += Math.Round(l.Qty * cost, 2);
        }
        await c.ExecuteAsync("UPDATE scm.Transfer SET TotalValue = @value WHERE TransferId = @tid", new { value, tid }, tx);
        await Audit(c, tx, "scm.Transfer", no, "C", null, new { kind = "RETURN", b.FromStoreId, toId, lines = n, value }, by);
        await tx.CommitAsync();
        return await TransferAsync(tid, facilityId, by, true);
    }

    // ================================================================== transfers: list, one, receive

    private const string TransferHeadSql = @"SELECT x.TransferId AS id, x.TransferNo AS transferNo, x.Kind AS kind, x.IndentId AS indentId, d.IndentNo AS indentNo,
               x.FromStoreId AS fromStoreId, f.Name AS fromStore, x.ToStoreId AS toStoreId, t.Name AS toStore, x.Status AS status, x.Remarks AS remarks,
               x.TotalValue AS totalValue, x.SentAt AS sentAt, x.SentBy AS sentBy, x.ReceivedAt AS receivedAt, x.ReceivedBy AS receivedBy, x.ReceiveNote AS receiveNote,
               (SELECT COUNT(*) FROM scm.TransferLine l WHERE l.TransferId = x.TransferId) AS lineCount
          FROM scm.Transfer x JOIN scm.Store f ON f.StoreId = x.FromStoreId JOIN scm.Store t ON t.StoreId = x.ToStoreId LEFT JOIN scm.Indent d ON d.IndentId = x.IndentId";

    /// <summary>dir: in (coming to the store) or out (sent by it). status: open (not yet received) or all. kind: ISSUE, RETURN or empty.</summary>
    public async Task<IEnumerable<dynamic>> TransfersAsync(int storeId, string? dir, string? status, string? kind, DateOnly? from, DateOnly? to, int facilityId, string username, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        await CheckStoreAccess(c, null, storeId, facilityId, username, allStores);
        var col = dir == "out" ? "x.FromStoreId" : "x.ToStoreId";
        var k = (kind ?? "").ToUpperInvariant() is "ISSUE" or "RETURN" ? kind!.ToUpperInvariant() : null;
        var f = from ?? Today.AddDays(-90); var t = to ?? Today;
        return await c.QueryAsync(TransferHeadSql + $@" WHERE {col} = @storeId AND (@k IS NULL OR x.Kind = @k)
               {(status == "all" ? "AND x.SentAt >= @f0 AND x.SentAt < @t1" : "AND x.Status = 'SENT'")} ORDER BY x.TransferId DESC",
            new { storeId, k, f0 = f.ToDateTime(TimeOnly.MinValue).AddMinutes(-_utcOffsetMinutes), t1 = t.AddDays(1).ToDateTime(TimeOnly.MinValue).AddMinutes(-_utcOffsetMinutes) });
    }

    public async Task<object> TransferAsync(long id, int facilityId, string username, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        var head = await c.QuerySingleOrDefaultAsync(TransferHeadSql + " WHERE x.TransferId = @id AND x.FacilityId = @facilityId", new { id, facilityId })
            ?? throw new NotFound("Not found");
        int fromId = head.fromStoreId, toId = head.toStoreId;
        if (!allStores && await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM scm.UserStore us JOIN sec.AppUser u ON u.UserId = us.UserId
                WHERE u.Username = @username AND us.StoreId IN (@fromId, @toId)", new { username, fromId, toId }) == 0)
            throw new OpdConflict("You are not assigned to either store.");
        var lines = await c.QueryAsync(@"SELECT l.LineNum AS lineNum, l.ItemId AS itemId, i.Name AS itemName, i.IssueUom AS uom, NULLIF(l.BatchNo, '') AS batchNo, l.ExpiryDate AS expiry,
                   l.UnitMrp AS unitMrp, l.UnitCost AS unitCost, l.Qty AS qty, l.ReceivedQty AS receivedQty, l.ReasonCode AS reasonCode, rv.Name AS reason, l.Note AS note
              FROM scm.TransferLine l JOIN scm.Item i ON i.ItemId = l.ItemId
              LEFT JOIN core.LookupValue rv ON rv.TypeCode = 'SCM_RETURN_REASON' AND rv.Code = l.ReasonCode
             WHERE l.TransferId = @id ORDER BY l.LineNum", new { id });
        return new { head, lines };
    }

    /// <summary>
    /// The receiving store confirms what arrived. It goes into the receiving store with the same batch, expiry, MRP and cost.
    /// Anything that did not arrive goes back to the batch it came from; for an issue, it is "still to issue" on the indent again.
    /// </summary>
    public async Task<object> ReceiveAsync(long id, ReceiveIn b, int facilityId, string by, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var x = await c.QuerySingleOrDefaultAsync<(string No, string Kind, long? IndentId, int From, int To, string Status)>(
            "SELECT TransferNo, Kind, IndentId, FromStoreId, ToStoreId, Status FROM scm.Transfer WITH (UPDLOCK) WHERE TransferId = @id AND FacilityId = @facilityId", new { id, facilityId }, tx);
        if (x.No is null) throw new NotFound("Not found");
        await CheckStoreAccess(c, tx, x.To, facilityId, by, allStores);
        if (x.Status != "SENT") throw new OpdConflict("This has already been received.");
        var lines = (await c.QueryAsync<(short LineNum, int ItemId, string Name, long FromBatchId, short? IndentLine, string BatchNo, DateTime? Expiry, decimal Mrp, decimal Cost, decimal Qty)>(@"
            SELECT l.LineNum, l.ItemId, i.Name, l.FromBatchId, l.IndentLineNum, l.BatchNo, l.ExpiryDate, l.UnitMrp, l.UnitCost, l.Qty FROM scm.TransferLine l JOIN scm.Item i ON i.ItemId = l.ItemId
             WHERE l.TransferId = @id ORDER BY l.LineNum", new { id }, tx)).ToList();
        var given = (b.Lines ?? new()).GroupBy(z => z.LineNum).ToDictionary(z => z.Key, z => z.Last());
        var note = Clean(b.Note, 300);
        var inType = x.Kind == "ISSUE" ? "ISSUE_IN" : "RET_IN";
        var shortAny = false;
        foreach (var l in lines)
        {
            var got = given.TryGetValue(l.LineNum, out var g) ? g.ReceivedQty : l.Qty;
            if (got < 0 || got > l.Qty || Q3(got) != got) throw Invalid("lines", $"{l.Name}: received can be 0 to {l.Qty:0.###}");
            var lineNote = g is null ? null : Clean(g.Note, 200);
            if (got < l.Qty && lineNote is null && note is null) throw Invalid("lines", $"{l.Name}: say why less arrived");
            long? toBatch = null;
            if (got > 0)
                toBatch = await StockIn(c, tx, facilityId, x.To, l.ItemId, l.BatchNo, l.Expiry is { } e ? DateOnly.FromDateTime(e) : null, l.Mrp, l.Cost, got, inType, x.Kind == "ISSUE" ? "ISSUE" : "SRETURN", id, x.No, by);
            if (got < l.Qty)
            {
                shortAny = true;
                await StockBack(c, tx, facilityId, l.FromBatchId, l.Qty - got, "RET_IN", "SHORT", id, x.No, by);
                if (x.IndentId is { } ind && l.IndentLine is { } il)
                    await c.ExecuteAsync("UPDATE scm.IndentLine SET IssuedQty = IssuedQty - @q WHERE IndentId = @ind AND LineNum = @il", new { q = l.Qty - got, ind, il }, tx);
            }
            await c.ExecuteAsync("UPDATE scm.TransferLine SET ReceivedQty = @got, ToBatchId = @toBatch, Note = COALESCE(@lineNote, Note) WHERE TransferId = @id AND LineNum = @LineNum",
                new { got, toBatch, lineNote, id, l.LineNum }, tx);
        }
        await c.ExecuteAsync("UPDATE scm.Transfer SET Status = @st, ReceivedAt = SYSUTCDATETIME(), ReceivedBy = @by, ReceiveNote = @note WHERE TransferId = @id",
            new { st = shortAny ? "SHORT" : "RECEIVED", by, note, id }, tx);
        if (x.IndentId is { } indentId && shortAny)
            await c.ExecuteAsync(@"UPDATE scm.Indent SET Status = 'PARTIAL' WHERE IndentId = @indentId AND Status = 'ISSUED'
                AND EXISTS (SELECT 1 FROM scm.IndentLine l WHERE l.IndentId = @indentId AND l.IssuedQty < l.Qty)", new { indentId }, tx);
        await Audit(c, tx, "scm.Transfer", x.No, "U", new { x.Status }, new { status = shortAny ? "SHORT" : "RECEIVED", note }, by);
        await tx.CommitAsync();
        return await TransferAsync(id, facilityId, by, true);
    }

    // ================================================================== physical stock verification

    private const string CountHeadSql = @"SELECT k.CountId AS id, k.CountNo AS countNo, k.StoreId AS storeId, s.Name AS storeName, k.Scope AS scope, k.Status AS status, k.Remarks AS remarks,
               k.CreatedAt AS createdAt, k.CreatedBy AS createdBy, k.PostedAt AS postedAt, k.PostedBy AS postedBy, k.PostNote AS postNote, k.ValuePlus AS valuePlus, k.ValueMinus AS valueMinus,
               (SELECT COUNT(*) FROM scm.StockCountLine l WHERE l.CountId = k.CountId) AS lineCount,
               (SELECT COUNT(*) FROM scm.StockCountLine l WHERE l.CountId = k.CountId AND l.CountedQty IS NOT NULL) AS countedLines,
               (SELECT COUNT(*) FROM scm.StockCountLine l WHERE l.CountId = k.CountId AND l.CountedQty IS NOT NULL AND l.CountedQty <> l.SystemQty) AS diffLines
          FROM scm.StockCount k JOIN scm.Store s ON s.StoreId = k.StoreId";

    public async Task<IEnumerable<dynamic>> CountsAsync(int storeId, int facilityId, string username, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        await CheckStoreAccess(c, null, storeId, facilityId, username, allStores);
        return await c.QueryAsync(CountHeadSql + " WHERE k.StoreId = @storeId ORDER BY CASE k.Status WHEN 'OPEN' THEN 0 ELSE 1 END, k.CountId DESC", new { storeId });
    }

    /// <summary>Starts a count: every batch of the store (optionally of one item group or category) with stock, frozen at today's quantity.</summary>
    public async Task<object> StartCountAsync(CountIn b, int facilityId, string by, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        await CheckStoreAccess(c, null, b.StoreId, facilityId, by, allStores);
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM scm.StockCount WHERE StoreId = @StoreId AND Status = 'OPEN'", new { b.StoreId }) > 0)
            throw new OpdConflict("This store already has a count open. Post or cancel it first.");
        string scope = "All items";
        if (b.ItemGroupId is { } gid) scope = "Item group: " + (await c.ExecuteScalarAsync<string?>("SELECT Name FROM scm.ItemGroup WHERE GroupId = @gid", new { gid }) ?? throw Invalid("itemGroupId", "Choose an item group"));
        else if (b.CategoryId is { } cid) scope = "Category: " + (await c.ExecuteScalarAsync<string?>("SELECT Name FROM scm.ItemCategory WHERE CategoryId = @cid", new { cid }) ?? throw Invalid("categoryId", "Choose a category"));
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var fy = FinancialYear;
        var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "SCOUNT");
        var id = await c.ExecuteScalarAsync<long>(@"INSERT scm.StockCount (CountNo, FacilityId, StoreId, Scope, Remarks, CreatedBy) OUTPUT INSERTED.CountId
            VALUES (@no, @facilityId, @StoreId, @scope, @remarks, @by)", new { no, facilityId, b.StoreId, scope, remarks = Clean(b.Remarks, 300), by }, tx);
        var n = await c.ExecuteAsync(@"
            WITH g AS (SELECT GroupId FROM scm.ItemGroup WHERE GroupId = @gid
                       UNION ALL SELECT x.GroupId FROM scm.ItemGroup x JOIN g ON x.ParentId = g.GroupId)
            INSERT scm.StockCountLine (CountId, LineNum, BatchId, ItemId, SystemQty, UnitCost)
            SELECT @id, ROW_NUMBER() OVER (ORDER BY i.Name, ISNULL(b.ExpiryDate, '9999-12-31'), b.BatchId), b.BatchId, b.ItemId, b.Qty, b.UnitCost
              FROM scm.StockBatch b WITH (UPDLOCK) JOIN scm.Item i ON i.ItemId = b.ItemId
             WHERE b.StoreId = @StoreId AND b.Qty > 0
               AND (@gid IS NULL OR i.ItemGroupId IN (SELECT GroupId FROM g)) AND (@cid IS NULL OR i.CategoryId = @cid)",
            new { id, b.StoreId, gid = b.ItemGroupId, cid = b.ItemGroupId is null ? b.CategoryId : null }, tx);
        if (n == 0) throw new OpdConflict("There is no stock to count in this store" + (scope == "All items" ? "." : " for " + scope.ToLowerInvariant() + "."));
        await Audit(c, tx, "scm.StockCount", no, "C", null, new { b.StoreId, scope, lines = n }, by);
        await tx.CommitAsync();
        return await CountAsync(id, facilityId, by, true);
    }

    public async Task<object> CountAsync(long id, int facilityId, string username, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        var head = await c.QuerySingleOrDefaultAsync(CountHeadSql + " WHERE k.CountId = @id AND k.FacilityId = @facilityId", new { id, facilityId }) ?? throw new NotFound("Count not found");
        await CheckStoreAccess(c, null, (int)head.storeId, facilityId, username, allStores);
        var lines = await c.QueryAsync(@"SELECT l.LineNum AS lineNum, l.ItemId AS itemId, i.Name AS itemName, i.Code AS itemCode, i.IssueUom AS uom, NULLIF(b.BatchNo, '') AS batchNo,
                   b.ExpiryDate AS expiry, lv.RackNo AS rack, l.SystemQty AS systemQty, l.CountedQty AS countedQty, b.Qty AS currentQty, l.UnitCost AS unitCost, l.Note AS note,
                   l.CountedBy AS countedBy
              FROM scm.StockCountLine l JOIN scm.StockBatch b ON b.BatchId = l.BatchId JOIN scm.Item i ON i.ItemId = l.ItemId
              LEFT JOIN scm.ItemStoreLevel lv ON lv.StoreId = b.StoreId AND lv.ItemId = l.ItemId
             WHERE l.CountId = @id ORDER BY l.LineNum", new { id });
        return new { head, lines };
    }

    public async Task<object> SaveCountLinesAsync(long id, CountLinesIn b, int facilityId, string by, bool allStores)
    {
        var lines = b.Lines ?? new();
        if (lines.Any(x => x.CountedQty is < 0 || (x.CountedQty is { } q && Q3(q) != q))) throw Invalid("lines", "Counted quantity: 0 or more, up to 3 decimals");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var k = await c.QuerySingleOrDefaultAsync<(int StoreId, string Status)>("SELECT StoreId, Status FROM scm.StockCount WITH (UPDLOCK) WHERE CountId = @id AND FacilityId = @facilityId", new { id, facilityId }, tx);
        if (k.Status is null) throw new NotFound("Count not found");
        await CheckStoreAccess(c, tx, k.StoreId, facilityId, by, allStores);
        if (k.Status != "OPEN") throw new OpdConflict("This count is closed.");
        foreach (var l in lines)
            await c.ExecuteAsync(@"UPDATE scm.StockCountLine SET CountedQty = @CountedQty, Note = @note,
                    CountedAt = CASE WHEN @CountedQty IS NULL THEN NULL ELSE SYSUTCDATETIME() END, CountedBy = CASE WHEN @CountedQty IS NULL THEN NULL ELSE @by END
                 WHERE CountId = @id AND LineNum = @LineNum", new { l.CountedQty, note = Clean(l.Note, 200), by, id, l.LineNum }, tx);
        await tx.CommitAsync();
        return await CountAsync(id, facilityId, by, true);
    }

    /// <summary>
    /// Posts the differences: counted minus the frozen system quantity, added to or taken from the batch as it is now
    /// (so issues made during the count are kept). Lines not counted are left as they are.
    /// </summary>
    public async Task<object> PostCountAsync(long id, string? note, int facilityId, string by, bool allStores)
    {
        var why = Clean(note, 300) ?? throw Invalid("note", "Write a note for the stock adjustment (who counted, why the differences)");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var k = await c.QuerySingleOrDefaultAsync<(string No, int StoreId, string Status)>("SELECT CountNo, StoreId, Status FROM scm.StockCount WITH (UPDLOCK) WHERE CountId = @id AND FacilityId = @facilityId", new { id, facilityId }, tx);
        if (k.No is null) throw new NotFound("Count not found");
        await CheckStoreAccess(c, tx, k.StoreId, facilityId, by, allStores);
        if (k.Status != "OPEN") throw new OpdConflict("This count is closed.");
        var lines = (await c.QueryAsync<(long BatchId, int ItemId, string Name, decimal SystemQty, decimal Counted, decimal Cost, string? Note)>(@"
            SELECT l.BatchId, l.ItemId, i.Name, l.SystemQty, l.CountedQty, l.UnitCost, l.Note FROM scm.StockCountLine l JOIN scm.Item i ON i.ItemId = l.ItemId
             WHERE l.CountId = @id AND l.CountedQty IS NOT NULL AND l.CountedQty <> l.SystemQty", new { id }, tx)).ToList();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM scm.StockCountLine WHERE CountId = @id AND CountedQty IS NOT NULL", new { id }, tx) == 0)
            throw new OpdConflict("Nothing has been counted yet.");
        decimal plus = 0, minus = 0;
        foreach (var l in lines)
        {
            var diff = l.Counted - l.SystemQty;
            if (diff > 0)
            {
                await StockBack(c, tx, facilityId, l.BatchId, diff, "ADJ_PLUS", "COUNT", id, k.No, by);
                plus += Math.Round(diff * l.Cost, 2);
            }
            else
            {
                var now = await c.ExecuteScalarAsync<decimal>("SELECT Qty FROM scm.StockBatch WITH (UPDLOCK) WHERE BatchId = @BatchId", new { l.BatchId }, tx);
                if (now < -diff) throw new OpdConflict($"{l.Name}: {-diff:0.###} short, but the batch now has only {now:0.###}. Count it again.");
                await StockOut(c, tx, facilityId, l.BatchId, -diff, "ADJ_MINUS", "COUNT", id, k.No, by);
                minus += Math.Round(-diff * l.Cost, 2);
            }
        }
        await c.ExecuteAsync("UPDATE scm.StockCount SET Status = 'POSTED', PostedAt = SYSUTCDATETIME(), PostedBy = @by, PostNote = @why, ValuePlus = @plus, ValueMinus = @minus WHERE CountId = @id",
            new { by, why, plus, minus, id }, tx);
        await Audit(c, tx, "scm.StockCount", k.No, "U", new { status = "OPEN" }, new { status = "POSTED", lines = lines.Count, plus, minus, why }, by);
        await tx.CommitAsync();
        return await CountAsync(id, facilityId, by, true);
    }

    public async Task CancelCountAsync(long id, string? reason, int facilityId, string by, bool allStores)
    {
        var why = Clean(reason, 300) ?? throw Invalid("reason", "Give the reason");
        await using var c = await _db.OpenAsync();
        var k = await c.QuerySingleOrDefaultAsync<(string No, int StoreId, string Status)>("SELECT CountNo, StoreId, Status FROM scm.StockCount WHERE CountId = @id AND FacilityId = @facilityId", new { id, facilityId });
        if (k.No is null) throw new NotFound("Count not found");
        await CheckStoreAccess(c, null, k.StoreId, facilityId, by, allStores);
        if (k.Status != "OPEN") throw new OpdConflict("This count is closed.");
        await c.ExecuteAsync("UPDATE scm.StockCount SET Status = 'CANCELLED', PostedAt = SYSUTCDATETIME(), PostedBy = @by, PostNote = @why WHERE CountId = @id", new { by, why, id });
        await Audit(c, null, "scm.StockCount", k.No, "U", new { status = "OPEN" }, new { status = "CANCELLED", why }, by);
    }
}
