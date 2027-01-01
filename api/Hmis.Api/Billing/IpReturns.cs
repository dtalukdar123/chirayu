using System.Data;
using Dapper;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Billing;

/* ---------------------------------------------------------------- change 092: medicines back from the ward */
public sealed record ReturnLineIn(long IssueId, int Qty);
public sealed record ReturnRequestIn(long AdmissionId, string? Reason, List<ReturnLineIn>? Lines);
public sealed record ReturnAcceptLine(long LineId, int Qty, string? Note);
public sealed record ReturnDecisionIn(List<ReturnAcceptLine>? Lines, string? Note);

public sealed class ReturnableRow
{
    public long IssueId { get; set; } public string IndentNo { get; set; } = ""; public string ItemName { get; set; } = ""; public string BatchNo { get; set; } = ""; public DateTime? Expiry { get; set; }
    public int Issued { get; set; } public int Returned { get; set; } public int Pending { get; set; } public int Returnable => Math.Max(0, Issued - Returned - Pending);
    public decimal UnitRate { get; set; } public decimal DiscountPercent { get; set; } public string PayMode { get; set; } = ""; public int StoreId { get; set; } public string StoreName { get; set; } = "";
    public DateTime IssuedAt { get; set; }
}

public sealed class ReturnLineDto
{
    public long Id { get; set; } public long IssueId { get; set; } public string ItemName { get; set; } = ""; public string BatchNo { get; set; } = ""; public DateTime? Expiry { get; set; }
    public int Qty { get; set; } public int? AcceptedQty { get; set; } public decimal UnitRate { get; set; } public decimal DiscountPercent { get; set; } public decimal Amount { get; set; }
    public string PayMode { get; set; } = ""; public string? Note { get; set; } public string IndentNo { get; set; } = "";
}

public sealed class ReturnDto
{
    public long Id { get; set; } public string ReturnNo { get; set; } = ""; public long AdmissionId { get; set; } public string IpNo { get; set; } = ""; public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = ""; public string? BedCode { get; set; } public int StoreId { get; set; } public string StoreName { get; set; } = ""; public string Reason { get; set; } = "";
    public string Status { get; set; } = ""; public DateTime RequestedAt { get; set; } public string RequestedBy { get; set; } = ""; public DateTime? DecidedAt { get; set; } public string? DecidedBy { get; set; }
    public string? DecisionNote { get; set; } public decimal CreditAmount { get; set; } public decimal RefundAmount { get; set; } public int LineCount { get; set; } public decimal Value { get; set; }
    public List<ReturnLineDto> Lines { get; set; } = new();
}

public sealed partial class IpBillingService
{
    private const string ReturnHeadSql = @"SELECT r.ReturnId AS Id, r.ReturnNo, r.AdmissionId, a.IpNo, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName,
            (SELECT TOP 1 b.Code FROM ipd.AdmissionBed ab JOIN ipd.Bed b ON b.BedId = ab.BedId WHERE ab.AdmissionId = a.AdmissionId ORDER BY CASE WHEN ab.ToAt IS NULL THEN 0 ELSE 1 END, ab.FromAt DESC) AS BedCode,
            r.StoreId, s.Name AS StoreName, r.Reason, r.Status, r.RequestedAt, r.RequestedBy, r.DecidedAt, r.DecidedBy, r.DecisionNote, r.CreditAmount, r.RefundAmount,
            (SELECT COUNT(*) FROM ipd.PharmacyReturnLine l WHERE l.ReturnId = r.ReturnId) AS LineCount,
            (SELECT ISNULL(SUM(l.Qty * i.UnitRate), 0) FROM ipd.PharmacyReturnLine l JOIN ipd.PharmacyIssue i ON i.IssueId = l.IssueId WHERE l.ReturnId = r.ReturnId) AS Value
          FROM ipd.PharmacyReturn r JOIN ipd.Admission a ON a.AdmissionId = r.AdmissionId JOIN pat.Patient p ON p.PatientId = r.PatientId JOIN scm.Store s ON s.StoreId = r.StoreId";

    internal static async Task<ReturnDto> LoadReturn(SqlConnection c, IDbTransaction? tx, long id)
    {
        var r = await c.QuerySingleOrDefaultAsync<ReturnDto>(ReturnHeadSql + " WHERE r.ReturnId = @id", new { id }, tx) ?? throw new NotFound("Return not found");
        r.Lines = (await c.QueryAsync<ReturnLineDto>(@"SELECT l.LineId AS Id, l.IssueId, l.ItemName, b.BatchNo, b.ExpiryDate AS Expiry, l.Qty, l.AcceptedQty, i.UnitRate, il.DiscountPercent, l.Amount,
                ind.PayMode, l.Note, ind.IndentNo
              FROM ipd.PharmacyReturnLine l JOIN ipd.PharmacyIssue i ON i.IssueId = l.IssueId JOIN scm.StockBatch b ON b.BatchId = i.BatchId
              JOIN ipd.PharmacyIndentLine il ON il.LineId = i.LineId JOIN ipd.PharmacyIndent ind ON ind.IndentId = il.IndentId
             WHERE l.ReturnId = @id ORDER BY l.LineId", new { id }, tx)).ToList();
        return r;
    }

    internal static async Task<List<ReturnDto>> ReturnListAsync(SqlConnection c, string where, object args)
        => (await c.QueryAsync<ReturnDto>(ReturnHeadSql + " WHERE " + where + " ORDER BY CASE r.Status WHEN 'REQUESTED' THEN 0 ELSE 1 END, r.RequestedAt DESC", args)).ToList();

    /// <summary>What was issued to this patient and can still go back: issued less returned less already asked to return.</summary>
    public async Task<List<ReturnableRow>> ReturnableAsync(long admissionId, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<ReturnableRow>(@"SELECT i.IssueId, ind.IndentNo, il.ItemName, b.BatchNo, b.ExpiryDate AS Expiry, i.Qty AS Issued, i.ReturnedQty AS Returned,
                ISNULL((SELECT SUM(rl.Qty) FROM ipd.PharmacyReturnLine rl JOIN ipd.PharmacyReturn r ON r.ReturnId = rl.ReturnId WHERE rl.IssueId = i.IssueId AND r.Status = 'REQUESTED'), 0) AS Pending,
                i.UnitRate, il.DiscountPercent, ind.PayMode, ind.StoreId, s.Name AS StoreName, i.IssuedAt
              FROM ipd.PharmacyIssue i JOIN ipd.PharmacyIndentLine il ON il.LineId = i.LineId JOIN ipd.PharmacyIndent ind ON ind.IndentId = il.IndentId
              JOIN scm.StockBatch b ON b.BatchId = i.BatchId JOIN scm.Store s ON s.StoreId = ind.StoreId
             WHERE ind.AdmissionId = @admissionId AND ind.FacilityId = @facilityId AND i.Qty > i.ReturnedQty
             ORDER BY il.ItemName, i.IssuedAt", new { admissionId, facilityId })).Where(x => x.Returnable > 0).ToList();
    }

    /// <summary>The ward asks to send medicines back: one return for each pharmacy they came from. The caller has checked the nurse's station.</summary>
    public async Task<List<ReturnDto>> RequestReturnAsync(ReturnRequestIn b, int facilityId, string by)
    {
        var why = Clean(b.Reason, 200) ?? throw Invalid("reason", "Say why the medicines are returned");
        var want = (b.Lines ?? new()).Where(x => x.Qty != 0).ToList();
        if (want.Count == 0) throw Invalid("lines", "Enter how many of each to return");
        if (want.Any(x => x.Qty < 0 || x.Qty > 999)) throw Invalid("lines", "Quantity: 1 to 999");
        if (want.GroupBy(x => x.IssueId).Any(g => g.Count() > 1)) throw Invalid("lines", "A batch is listed twice");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await Lock(c, tx, b.AdmissionId);
        var a = await LoadAdm(c, tx, b.AdmissionId, facilityId) ?? throw new NotFound("Admission not found");
        if (a.Status == "CANCELLED") throw new OpdConflict("This admission was cancelled.");
        var rows = new List<(ReturnLineIn W, int StoreId, string ItemName, string PayMode)>();
        foreach (var w in want)
        {
            var x = await c.QuerySingleOrDefaultAsync<(long AdmissionId, int StoreId, string ItemName, string PayMode, int Qty, int Returned, int Pending)>(@"
                SELECT ind.AdmissionId, ind.StoreId, il.ItemName, ind.PayMode, i.Qty, i.ReturnedQty,
                       ISNULL((SELECT SUM(rl.Qty) FROM ipd.PharmacyReturnLine rl JOIN ipd.PharmacyReturn r ON r.ReturnId = rl.ReturnId WHERE rl.IssueId = i.IssueId AND r.Status = 'REQUESTED'), 0)
                  FROM ipd.PharmacyIssue i WITH (UPDLOCK) JOIN ipd.PharmacyIndentLine il ON il.LineId = i.LineId JOIN ipd.PharmacyIndent ind ON ind.IndentId = il.IndentId
                 WHERE i.IssueId = @IssueId", new { w.IssueId }, tx);
            if (x.AdmissionId != b.AdmissionId) throw Invalid("lines", "A medicine is not this patient's. Reload the screen.");
            var left = x.Qty - x.Returned - x.Pending;
            if (w.Qty > left) throw Invalid("lines", $"{x.ItemName}: only {Math.Max(0, left)} can be returned");
            if (x.PayMode == "ACCOUNT" && a.FinalBillId is not null)
                throw new OpdConflict($"{x.ItemName} is on the final bill, so it cannot be returned to the account. Ask billing to cancel the final bill first.");
            rows.Add((w, x.StoreId, x.ItemName, x.PayMode));
        }
        var made = new List<long>();
        foreach (var g in rows.GroupBy(r => r.StoreId))
        {
            var fy = FinancialYear;
            var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "PHRETURN");
            var rid = await c.ExecuteScalarAsync<long>(@"INSERT ipd.PharmacyReturn (FacilityId, ReturnNo, AdmissionId, PatientId, StoreId, Reason, RequestedBy)
                OUTPUT INSERTED.ReturnId VALUES (@facilityId, @no, @aid, @pid, @store, @why, @by)", new { facilityId, no, aid = a.Id, pid = a.PatientId, store = g.Key, why, by }, tx);
            foreach (var r in g)
                await c.ExecuteAsync("INSERT ipd.PharmacyReturnLine (ReturnId, IssueId, ItemName, Qty) VALUES (@rid, @IssueId, @ItemName, @Qty)",
                    new { rid, r.W.IssueId, r.ItemName, r.W.Qty }, tx);
            await Audit(c, tx, "ipd.PharmacyReturn", no, "C", null, new { a.IpNo, why, lines = g.Select(r => new { r.ItemName, r.W.Qty }) }, by);
            made.Add(rid);
        }
        await tx.CommitAsync();
        var list = new List<ReturnDto>();
        foreach (var id in made) list.Add(await LoadReturn(c, null, id));
        return list;
    }

    /// <summary>The ward withdraws a return the pharmacy has not decided yet.</summary>
    public async Task WithdrawReturnAsync(long id, int facilityId, string by)
    {
        await using var c = await _db.OpenAsync();
        var n = await c.ExecuteAsync(@"UPDATE ipd.PharmacyReturn SET Status = 'CANCELLED', DecidedAt = SYSUTCDATETIME(), DecidedBy = @by, DecisionNote = N'Withdrawn by the ward'
              WHERE ReturnId = @id AND FacilityId = @facilityId AND Status = 'REQUESTED'", new { id, facilityId, by });
        if (n == 0) throw new OpdConflict("Only a return the pharmacy has not decided can be withdrawn.");
    }

    // ------------------------------------------------------------------ the pharmacy

    public async Task<List<ReturnDto>> PharmacyReturnsAsync(int storeId, string? status, int facilityId, string username, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        await CheckStore(c, null, storeId, facilityId, username, allStores);
        var st = (status ?? "open").ToLowerInvariant();
        return await ReturnListAsync(c, "r.FacilityId = @facilityId AND r.StoreId = @storeId AND (@st = 'all' OR (@st = 'open' AND r.Status = 'REQUESTED') OR (@st = 'done' AND r.Status <> 'REQUESTED' AND r.RequestedAt >= DATEADD(day, -30, SYSUTCDATETIME())))",
            new { facilityId, storeId, st });
    }

    public async Task<ReturnDto> PharmacyReturnAsync(long id, int facilityId, string username, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        var storeId = await c.ExecuteScalarAsync<int?>("SELECT StoreId FROM ipd.PharmacyReturn WHERE ReturnId = @id AND FacilityId = @facilityId", new { id, facilityId }) ?? throw new NotFound("Return not found");
        await CheckStore(c, null, storeId, facilityId, username, allStores);
        return await LoadReturn(c, null, id);
    }

    /// <summary>
    /// The pharmacy takes back what it checked: the stock goes back to the same batch, the account charge comes down,
    /// and for medicines paid at the pharmacy a refund goes for approval. Lines not taken back (0) need a note. All 0 = rejected.
    /// </summary>
    public async Task<ReturnDto> DecideReturnAsync(long id, ReturnDecisionIn b, bool reject, int facilityId, string username, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        var head = await c.QuerySingleOrDefaultAsync<(long AdmissionId, int StoreId, string ReturnNo, string Status)>(
            "SELECT AdmissionId, StoreId, ReturnNo, Status FROM ipd.PharmacyReturn WHERE ReturnId = @id AND FacilityId = @facilityId", new { id, facilityId });
        if (head.ReturnNo is null) throw new NotFound("Return not found");
        await CheckStore(c, null, head.StoreId, facilityId, username, allStores);
        var note = Clean(b.Note, 200);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await Lock(c, tx, head.AdmissionId);
        if (await c.ExecuteScalarAsync<string>("SELECT Status FROM ipd.PharmacyReturn WITH (UPDLOCK) WHERE ReturnId = @id", new { id }, tx) != "REQUESTED")
            throw new OpdConflict("This return is already decided. Reload the screen.");
        var a = await LoadAdm(c, tx, head.AdmissionId, facilityId, forUpdate: true) ?? throw new NotFound("Admission not found");
        var lines = (await c.QueryAsync<(long LineId, long IssueId, string ItemName, int Qty)>("SELECT LineId, IssueId, ItemName, Qty FROM ipd.PharmacyReturnLine WHERE ReturnId = @id", new { id }, tx)).ToList();
        var given = (b.Lines ?? new()).ToDictionary(x => x.LineId);
        decimal credit = 0; var refunds = new Dictionary<long, decimal>();
        int taken = 0, full = 0;
        foreach (var l in lines)
        {
            var g = given.GetValueOrDefault(l.LineId);
            var q = reject ? 0 : g?.Qty ?? 0;
            if (q < 0 || q > l.Qty) throw Invalid("lines", $"{l.ItemName}: take back 0 to {l.Qty}");
            var lineNote = Clean(g?.Note, 200);
            if (!reject && q < l.Qty && lineNote is null && note is null) throw Invalid("lines", $"{l.ItemName}: say why not all {l.Qty} are taken back");
            decimal net = 0;
            if (q > 0)
            {
                var i = await c.QuerySingleAsync<(long BatchId, decimal UnitRate, long IndentLineId, string PayMode, long? BillId, decimal DiscountPercent, int Qty, int Returned)>(@"
                    SELECT i.BatchId, i.UnitRate, i.LineId, ind.PayMode, i.BillId, il.DiscountPercent, i.Qty, i.ReturnedQty
                      FROM ipd.PharmacyIssue i WITH (UPDLOCK) JOIN ipd.PharmacyIndentLine il ON il.LineId = i.LineId JOIN ipd.PharmacyIndent ind ON ind.IndentId = il.IndentId
                     WHERE i.IssueId = @IssueId", new { l.IssueId }, tx);
                if (q > i.Qty - i.Returned) throw new OpdConflict($"{l.ItemName}: only {i.Qty - i.Returned} is still out with the ward.");
                if (i.PayMode == "ACCOUNT" && a.FinalBillId is not null)
                    throw new OpdConflict("The final bill is made, so the account is closed. Ask billing to cancel the final bill to take medicines back on the account.");
                await Hmis.Api.Scm.ScmService.StockBack(c, tx, facilityId, i.BatchId, q, "SALE_RETURN", "IPRETURN", id, head.ReturnNo, username);
                await c.ExecuteAsync("UPDATE ipd.PharmacyIssue SET ReturnedQty = ReturnedQty + @q WHERE IssueId = @IssueId", new { q, l.IssueId }, tx);
                var value = R2(q * i.UnitRate);
                net = value - R2(value * i.DiscountPercent / 100);
                if (i.PayMode == "ACCOUNT") { await SyncLineCharge(c, tx, i.IndentLineId, username); credit += net; }
                else if (i.BillId is { } bid) refunds[bid] = refunds.GetValueOrDefault(bid) + net;
                taken++; if (q == l.Qty) full++;
            }
            await c.ExecuteAsync("UPDATE ipd.PharmacyReturnLine SET AcceptedQty = @q, Amount = @net, Note = @lineNote WHERE LineId = @LineId", new { q, net, lineNote, l.LineId }, tx);
        }
        if ((reject || taken == 0) && note is null) throw Invalid("note", "Say why the return is not taken back");
        var status = taken == 0 ? "REJECTED" : full == lines.Count ? "ACCEPTED" : "PARTIAL";
        decimal refundTotal = 0;
        foreach (var (billId, amt) in refunds)
        {
            var bill = await c.QuerySingleAsync<(string BillNo, decimal Net, decimal Refunded)>(@"SELECT BillNo, NetAmount,
                    ISNULL((SELECT SUM(Amount) FROM bill.Refund WHERE BillId = @billId AND Status NOT IN ('REJECTED', 'WITHDRAWN')), 0) FROM bill.Bill WHERE BillId = @billId", new { billId }, tx);
            var give = Math.Min(R2(amt), bill.Net - bill.Refunded);
            if (give <= 0) continue;
            var (limit, _, _) = await FrontMoneyService.TierAsync(c, tx, facilityId, give);
            await c.ExecuteAsync(@"INSERT bill.Refund (FacilityId, PatientId, Source, BillId, Amount, Reason, RuleLimit, RequestedBy)
                VALUES (@facilityId, @pid, 'BILL', @billId, @give, @reason, @limit, @username)",
                new { facilityId, pid = a.PatientId, billId, give, reason = $"Medicines returned ({head.ReturnNo}) from pharmacy bill {bill.BillNo}", limit, username }, tx);
            refundTotal += give;
        }
        await c.ExecuteAsync(@"UPDATE ipd.PharmacyReturn SET Status = @status, DecidedAt = SYSUTCDATETIME(), DecidedBy = @username, DecisionNote = @note, CreditAmount = @credit, RefundAmount = @refundTotal
              WHERE ReturnId = @id", new { status, username, note, credit, refundTotal, id }, tx);
        await Audit(c, tx, "ipd.PharmacyReturn", head.ReturnNo, "U", null, new { status, credit, refund = refundTotal, note }, username);
        await tx.CommitAsync();
        return await LoadReturn(c, null, id);
    }
}
