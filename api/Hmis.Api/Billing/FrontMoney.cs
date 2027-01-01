using System.Data;
using System.Text.Json;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Hr;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Billing;

/* ---------------------------------------------------------------- inputs (change 087) */
public sealed record AdvanceReceiptInput(string? Uhid, decimal Amount, string? Mode, string? Reference, string? Purpose, string? Remarks);
public sealed record AdvanceApplyInput(string? Uhid, long BillId, decimal Amount);
public sealed record AdvanceTransferInput(string? Uhid, decimal Amount);
public sealed record ReasonInput(string? Reason);
public sealed record RefundRequestInput(string? Uhid, string? Source, long? BillId, decimal Amount, string? Reason);
public sealed record RefundDecision(string? Action, string? Note);
public sealed record RefundPayInput(string? Mode, string? Reference, bool? ToAdvance);
public sealed record RefundTier(decimal? UpTo, List<int>? RoleIds);
public sealed record RefundRulesInput(List<RefundTier>? Tiers);
public sealed record EstimateLineInput(string? Section, int? ServiceId, string? Name, decimal Qty, decimal Rate);
public sealed record EstimateInput(string? Kind, string? Uhid, string? PatientName, string? Mobile, string? Title, int? DoctorId, int? BedTypeId, int WardDays,
    int? IcuBedTypeId, int IcuDays, int? TariffId, decimal ContingencyPercent, string? Notes, DateOnly? ValidTill, List<EstimateLineInput>? Lines);

internal sealed class MoneyPatient { public long Id { get; set; } public string Uhid { get; set; } = ""; public string Name { get; set; } = ""; public string? Mobile { get; set; } public string Gender { get; set; } = ""; public DateTime? Dob { get; set; } public int FacilityId { get; set; } }
internal sealed class RefundRow
{
    public long Id { get; set; } public int FacilityId { get; set; } public long PatientId { get; set; } public string Source { get; set; } = ""; public long? BillId { get; set; }
    public decimal Amount { get; set; } public string Status { get; set; } = ""; public string RequestedBy { get; set; } = ""; public decimal? RuleLimit { get; set; }
}

/// <summary>
/// Front Office money (change 087): a patient's advance (OP deposit) account, refunds with an approval matrix by amount,
/// surgery and medical estimates, and the price enquiry.
/// </summary>
public sealed class FrontMoneyService
{
    private readonly Db _db;
    public FrontMoneyService(Db db) => _db = db;

    private static DateTime NowIst => DateTime.UtcNow.AddMinutes(330);
    private static string Fy { get { var n = NowIst; var s = n.Month >= 4 ? n.Year : n.Year - 1; return $"{s % 100:D2}-{(s + 1) % 100:D2}"; } }
    private static decimal R2(decimal x) => Math.Round(x, 2, MidpointRounding.AwayFromZero);
    private static string? Clean(string? s, int max) { s = s?.Trim(); return string.IsNullOrEmpty(s) ? null : s.Length > max ? s[..max] : s; }
    private static ValidationFailed Invalid(string f, string m) => new(new() { [f] = new[] { m } });
    private static readonly string[] PayModes = { "CASH", "CARD", "UPI", "CHEQUE", "NEFT" };
    private static readonly string[] Purposes = { "GENERAL", "PRE_ADMISSION", "PROCEDURE", "PACKAGE" };

    private static async Task<int> NextNumber(SqlConnection c, IDbTransaction tx, int facilityId, string kind)
    {
        var p = new DynamicParameters();
        p.Add("@FacilityId", facilityId); p.Add("@Kind", kind); p.Add("@Period", Fy);
        p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
        await c.ExecuteAsync("bill.usp_NextNumber", p, tx, commandType: CommandType.StoredProcedure);
        return p.Get<int>("@Number");
    }

    private static Task Audit(SqlConnection c, IDbTransaction? tx, string entity, string key, string action, object values, string by, string? reason = null) =>
        c.ExecuteAsync("INSERT audit.ChangeLog (EntityName, EntityKey, Action, Reason, NewValues, ChangedBy) VALUES (@entity, @key, @action, @reason, @json, @by)",
            new { entity, key, action, reason, json = JsonSerializer.Serialize(values), by }, tx);

    private static void CheckMode(string? mode, string? reference, string field = "mode")
    {
        var m = (mode ?? "").ToUpperInvariant();
        if (!PayModes.Contains(m)) throw Invalid(field, "Choose cash, card, UPI, cheque or bank transfer");
        if (m != "CASH" && Clean(reference, 60) is null) throw Invalid("reference", "Enter the card, UPI, cheque or bank transfer reference");
    }

    /// <summary>The patient by UHID (a merged UHID finds the kept record).</summary>
    private static async Task<MoneyPatient> PatientAsync(SqlConnection c, IDbTransaction? tx, string? uhid, HrCaller who)
    {
        uhid = uhid?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(uhid)) throw Invalid("uhid", "Pick the patient");
        var p = await c.QuerySingleOrDefaultAsync<MoneyPatient>(@"SELECT k.PatientId AS Id, k.Uhid, CONCAT(k.FirstName, ' ' + k.MiddleName, ' ' + k.LastName) AS Name, k.Mobile,
                k.GenderCode AS Gender, CAST(k.DateOfBirth AS datetime2) AS Dob, k.FacilityId
              FROM pat.Patient p JOIN pat.Patient k ON k.PatientId = ISNULL(p.MergedIntoPatientId, p.PatientId) WHERE p.Uhid = @uhid", new { uhid }, tx)
            ?? throw new NotFound($"No patient has UHID {uhid}");
        if (!who.Admin && p.FacilityId != who.FacilityId) throw new Forbidden("This patient is registered at another hospital.");
        return p;
    }

    private static Task<decimal> BalanceAsync(SqlConnection c, IDbTransaction? tx, long pid) =>
        c.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(Amount), 0) FROM bill.Advance WHERE PatientId = @pid AND Status = 'OK'", new { pid }, tx);

    /// <summary>Advance kept back for refunds asked for and not yet paid or turned down.</summary>
    private static Task<decimal> HeldAsync(SqlConnection c, IDbTransaction? tx, long pid) =>
        c.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(Amount), 0) FROM bill.Refund WHERE PatientId = @pid AND Source = 'ADVANCE' AND Status IN ('PENDING', 'APPROVED')", new { pid }, tx);

    /* ================================================================ advance account */

    public async Task<object> AccountAsync(HrCaller who, string? uhid)
    {
        await using var c = await _db.OpenAsync();
        var p = await PatientAsync(c, null, uhid, who);
        var balance = await BalanceAsync(c, null, p.Id); var held = await HeldAsync(c, null, p.Id);
        var ledger = await c.QueryAsync(@"SELECT AdvanceId AS id, Kind AS kind, Amount AS amount, DocNo AS docNo, Mode AS mode, Reference AS reference, Purpose AS purpose,
                Remarks AS remarks, At AS at, DoneBy AS [by], Status AS status, CancelReason AS cancelReason, CancelledBy AS cancelledBy, CancelledAt AS cancelledAt
              FROM bill.Advance WHERE PatientId = @pid ORDER BY At DESC, AdvanceId DESC", new { pid = p.Id });
        var dueBills = await c.QueryAsync(@"SELECT BillId AS id, BillNo AS billNo, BillDate AS billDate, NetAmount AS netAmount, PaidAmount AS paidAmount, DueAmount AS dueAmount
              FROM bill.Bill WHERE PatientId = @pid AND Status = 'FINAL' AND BillKind = 'OP' AND DueAmount > 0 ORDER BY BillDate", new { pid = p.Id });
        var admission = await c.QuerySingleOrDefaultAsync("SELECT TOP 1 AdmissionId AS id, IpNo AS ipNo, AdmittedAt AS admittedAt FROM ipd.Admission WHERE PatientId = @pid AND Status = 'ADMITTED'", new { pid = p.Id });
        var refunds = await c.QueryAsync(RefundSql + " WHERE r.PatientId = @pid ORDER BY r.RequestedAt DESC", new { pid = p.Id });
        return new { patient = p, balance, held, available = balance - held, ledger, dueBills, admission, refunds };
    }

    public async Task<object> ReceiveAsync(HrCaller who, AdvanceReceiptInput b)
    {
        var amount = R2(b.Amount);
        if (amount <= 0) throw Invalid("amount", "Enter the amount received");
        if (amount > 10_000_000) throw Invalid("amount", "Check the amount");
        CheckMode(b.Mode, b.Reference);
        var purpose = (b.Purpose ?? "GENERAL").ToUpperInvariant();
        if (!Purposes.Contains(purpose)) throw Invalid("purpose", "Choose what the advance is for");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var p = await PatientAsync(c, tx, b.Uhid, who);
        var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, p.FacilityId, "ADVANCE");
        var id = await c.ExecuteScalarAsync<long>(@"INSERT bill.Advance (FacilityId, PatientId, Kind, Amount, DocNo, Mode, Reference, Purpose, Remarks, DoneBy)
            OUTPUT INSERTED.AdvanceId VALUES (@f, @p, 'RECEIPT', @amount, @no, @mode, @ref, @purpose, @rem, @u)",
            new { f = p.FacilityId, p = p.Id, amount, no, mode = b.Mode!.ToUpperInvariant(), @ref = Clean(b.Reference, 60), purpose, rem = Clean(b.Remarks, 250), u = who.Username }, tx);
        await Audit(c, tx, "Advance", no, "C", new { uhid = p.Uhid, amount, mode = b.Mode, purpose }, who.Username);
        var balance = await BalanceAsync(c, tx, p.Id);
        await tx.CommitAsync();
        return new { id, receiptNo = no, amount, balance };
    }

    public async Task CancelReceiptAsync(HrCaller who, long id, ReasonInput b)
    {
        var why = Clean(b.Reason, 200) ?? throw Invalid("reason", "Say why the receipt is cancelled");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var r = await c.QuerySingleOrDefaultAsync<(long Id, long PatientId, decimal Amount, string Kind, string Status, string DocNo, int FacilityId)>(
            "SELECT AdvanceId, PatientId, Amount, Kind, Status, DocNo, FacilityId FROM bill.Advance WITH (UPDLOCK) WHERE AdvanceId = @id", new { id }, tx);
        if (r.Id == 0 || (!who.Admin && r.FacilityId != who.FacilityId)) throw new NotFound("Receipt not found");
        if (r.Kind != "RECEIPT" || r.Status != "OK") throw Invalid("id", "Only a receipt that stands can be cancelled");
        if (await BalanceAsync(c, tx, r.PatientId) - await HeldAsync(c, tx, r.PatientId) < r.Amount)
            throw Invalid("id", "Part of this money has been used or is being refunded, so the receipt cannot be cancelled");
        await c.ExecuteAsync("UPDATE bill.Advance SET Status = 'CANCELLED', CancelReason = @why, CancelledAt = SYSUTCDATETIME(), CancelledBy = @u WHERE AdvanceId = @id",
            new { id, why, u = who.Username }, tx);
        await Audit(c, tx, "Advance", r.DocNo, "U", new { status = "CANCELLED" }, who.Username, why);
        await tx.CommitAsync();
    }

    /// <summary>Pays part or all of an OP bill's due from the advance (a payment of mode ADVANCE).</summary>
    public async Task<object> ApplyAsync(HrCaller who, AdvanceApplyInput b)
    {
        var amount = R2(b.Amount);
        if (amount <= 0) throw Invalid("amount", "Enter the amount to use");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var p = await PatientAsync(c, tx, b.Uhid, who);
        var bill = await c.QuerySingleOrDefaultAsync<(long Id, string BillNo, long PatientId, string Status, string Kind, decimal Due)>(
            "SELECT BillId, BillNo, PatientId, Status, BillKind, DueAmount FROM bill.Bill WITH (UPDLOCK) WHERE BillId = @id", new { id = b.BillId }, tx);
        if (bill.Id == 0 || bill.PatientId != p.Id) throw new NotFound("That bill is not this patient's");
        if (bill.Status != "FINAL" || bill.Kind != "OP") throw Invalid("billId", "Only a standing OP bill can be paid from the advance");
        if (amount > bill.Due) throw Invalid("amount", $"Only ₹{bill.Due:0.00} is due on {bill.BillNo}");
        await c.ExecuteAsync("SELECT PatientId FROM pat.Patient WITH (UPDLOCK) WHERE PatientId = @id", new { id = p.Id }, tx);
        var free = await BalanceAsync(c, tx, p.Id) - await HeldAsync(c, tx, p.Id);
        if (amount > free) throw Invalid("amount", $"Only ₹{free:0.00} of the advance can be used");
        var rct = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, p.FacilityId, "RECEIPT");
        await c.ExecuteAsync(@"INSERT bill.Payment (BillId, ReceiptNo, Mode, Amount, Reference, ReceivedBy) VALUES (@bill, @rct, 'ADVANCE', @amount, N'From the advance', @u);
            UPDATE bill.Bill SET PaidAmount = PaidAmount + @amount, DueAmount = DueAmount - @amount WHERE BillId = @bill;
            INSERT bill.Advance (FacilityId, PatientId, Kind, Amount, DocNo, BillId, Remarks, DoneBy) VALUES (@f, @p, 'APPLY', -@amount, @billNo, @bill, @rct, @u);",
            new { bill = bill.Id, rct, amount, u = who.Username, f = p.FacilityId, p = p.Id, billNo = bill.BillNo }, tx);
        await Audit(c, tx, "Bill", bill.BillNo, "U", new { fromAdvance = amount, receiptNo = rct }, who.Username, "Paid from the advance");
        await tx.CommitAsync();
        return new { receiptNo = rct, billNo = bill.BillNo, amount };
    }

    /// <summary>Moves advance money to the patient's open admission as an IP deposit.</summary>
    public async Task<object> TransferAsync(HrCaller who, AdvanceTransferInput b)
    {
        var amount = R2(b.Amount);
        if (amount <= 0) throw Invalid("amount", "Enter the amount to move");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var p = await PatientAsync(c, tx, b.Uhid, who);
        var adm = await c.QuerySingleOrDefaultAsync<(long Id, string IpNo)>("SELECT TOP 1 AdmissionId, IpNo FROM ipd.Admission WHERE PatientId = @pid AND Status = 'ADMITTED'", new { pid = p.Id }, tx);
        if (adm.Id == 0) throw Invalid("amount", "The patient is not admitted now");
        await c.ExecuteAsync("SELECT PatientId FROM pat.Patient WITH (UPDLOCK) WHERE PatientId = @id", new { id = p.Id }, tx);
        var free = await BalanceAsync(c, tx, p.Id) - await HeldAsync(c, tx, p.Id);
        if (amount > free) throw Invalid("amount", $"Only ₹{free:0.00} of the advance can be moved");
        var dep = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, p.FacilityId, "DEPOSIT");
        await c.ExecuteAsync(@"INSERT ipd.Deposit (AdmissionId, ReceiptNo, Mode, Amount, Reference, ReceivedBy) VALUES (@a, @dep, 'ADVANCE', @amount, 'From the OP advance', @u);
            INSERT bill.Advance (FacilityId, PatientId, Kind, Amount, DocNo, AdmissionId, Remarks, DoneBy) VALUES (@f, @p, 'TRANSFER', -@amount, @dep, @a, @ip, @u);",
            new { a = adm.Id, dep, amount, u = who.Username, f = p.FacilityId, p = p.Id, ip = adm.IpNo }, tx);
        await Audit(c, tx, "Advance", dep, "C", new { uhid = p.Uhid, ipNo = adm.IpNo, amount }, who.Username, "Moved to the admission");
        await tx.CommitAsync();
        return new { depositNo = dep, ipNo = adm.IpNo, amount };
    }

    /// <summary>The day's advance and refund money by cashier and mode (IST date).</summary>
    public async Task<object> DayAsync(HrCaller who, DateOnly? day, string? q)
    {
        await using var c = await _db.OpenAsync();
        var d = (day ?? DateOnly.FromDateTime(NowIst)).ToDateTime(TimeOnly.MinValue);
        q = Clean(q, 40);
        var rows = await c.QueryAsync(@"SELECT a.AdvanceId AS id, a.Kind AS kind, a.Amount AS amount, a.DocNo AS docNo, a.Mode AS mode, a.Reference AS reference, a.Purpose AS purpose,
                a.At AS at, a.DoneBy AS [by], a.Status AS status, p.Uhid AS uhid, CONCAT(p.FirstName, ' ' + p.LastName) AS name
              FROM bill.Advance a JOIN pat.Patient p ON p.PatientId = a.PatientId
             WHERE (@all = 1 OR a.FacilityId = @f) AND a.At >= DATEADD(minute, -330, @d) AND a.At < DATEADD(minute, -330, DATEADD(day, 1, @d))
               AND (@q IS NULL OR p.Uhid LIKE '%' + @q + '%' OR p.SearchName LIKE '%' + UPPER(@q) + '%' OR a.DocNo LIKE '%' + @q + '%')
             ORDER BY a.At DESC", new { f = who.FacilityId, all = who.Admin ? 1 : 0, d, q });
        var refunds = await c.QueryAsync(@"SELECT r.RefundNo AS refundNo, r.PaidMode AS mode, r.Amount AS amount, r.PaidBy AS [by], r.PaidAt AS at, p.Uhid AS uhid, CONCAT(p.FirstName, ' ' + p.LastName) AS name
              FROM bill.Refund r JOIN pat.Patient p ON p.PatientId = r.PatientId
             WHERE (@all = 1 OR r.FacilityId = @f) AND r.Status = 'PAID' AND r.PaidAt >= DATEADD(minute, -330, @d) AND r.PaidAt < DATEADD(minute, -330, DATEADD(day, 1, @d))
             ORDER BY r.PaidAt DESC", new { f = who.FacilityId, all = who.Admin ? 1 : 0, d });
        return new { rows, refunds };
    }

    /* ================================================================ refunds */
    private const string RefundSql = @"SELECT r.RefundId AS id, r.Source AS source, r.BillId AS billId, b.BillNo AS billNo, r.Amount AS amount, r.Reason AS reason, r.Status AS status,
            r.RuleLimit AS ruleLimit, r.RequestedAt AS requestedAt, r.RequestedBy AS requestedBy, r.DecidedAt AS decidedAt, r.DecidedBy AS decidedBy, r.DecisionNote AS decisionNote,
            r.RefundNo AS refundNo, r.PaidMode AS paidMode, r.PaidRef AS paidRef, r.PaidAt AS paidAt, r.PaidBy AS paidBy,
            p.Uhid AS uhid, CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName) AS name, p.Mobile AS mobile
          FROM bill.Refund r JOIN pat.Patient p ON p.PatientId = r.PatientId LEFT JOIN bill.Bill b ON b.BillId = r.BillId";

    /// <summary>The matrix row an amount falls in: the smallest "up to" that covers it, else the open-ended row.</summary>
    internal static async Task<(decimal? Limit, List<int> Roles, bool Found)> TierAsync(SqlConnection c, IDbTransaction? tx, int facilityId, decimal amount)
    {
        var rules = (await c.QueryAsync<(decimal? UpTo, int RoleId)>("SELECT UpToAmount, RoleId FROM bill.RefundRule WHERE FacilityId = @facilityId", new { facilityId }, tx)).ToList();
        var limit = rules.Where(r => r.UpTo is { } u && u >= amount).Select(r => r.UpTo).OrderBy(u => u).FirstOrDefault();
        if (limit is not null) return (limit, rules.Where(r => r.UpTo == limit).Select(r => r.RoleId).ToList(), true);
        var top = rules.Where(r => r.UpTo is null).Select(r => r.RoleId).ToList();
        return (null, top, top.Count > 0);
    }

    private static async Task<List<int>> MyRolesAsync(SqlConnection c, IDbTransaction? tx, string username) =>
        (await c.QueryAsync<int>("SELECT ur.RoleId FROM sec.UserRole ur JOIN sec.AppUser u ON u.UserId = ur.UserId WHERE u.Username = @username", new { username }, tx)).ToList();

    /// <summary>Called when an OP bill is cancelled: money paid from the advance goes back to it; money paid in cash becomes a refund to approve.</summary>
    public static async Task AfterBillCancelAsync(SqlConnection c, IDbTransaction tx, long billId, string reason, string by)
    {
        var b = await c.QuerySingleAsync<(long PatientId, int FacilityId, string BillNo)>("SELECT PatientId, FacilityId, BillNo FROM bill.Bill WHERE BillId = @billId", new { billId }, tx);
        var byMode = (await c.QueryAsync<(string Mode, decimal Amount)>("SELECT Mode, SUM(Amount) FROM bill.Payment WHERE BillId = @billId GROUP BY Mode", new { billId }, tx)).ToList();
        var adv = byMode.Where(x => x.Mode == "ADVANCE").Sum(x => x.Amount);
        var cash = byMode.Where(x => x.Mode is not ("ADVANCE" or "WALLET")).Sum(x => x.Amount);   // plan wallet money goes back to the wallet (change 090)
        if (adv > 0)
            await c.ExecuteAsync("INSERT bill.Advance (FacilityId, PatientId, Kind, Amount, DocNo, BillId, Remarks, DoneBy) VALUES (@f, @p, 'RETURN', @adv, @no, @billId, N'Bill cancelled', @by)",
                new { f = b.FacilityId, p = b.PatientId, adv, no = b.BillNo, billId, by }, tx);
        if (cash > 0)
        {
            var (limit, _, _) = await TierAsync(c, tx, b.FacilityId, cash);
            await c.ExecuteAsync(@"INSERT bill.Refund (FacilityId, PatientId, Source, BillId, Amount, Reason, RuleLimit, RequestedBy)
                VALUES (@f, @p, 'BILL', @billId, @cash, @why, @limit, @by)",
                new { f = b.FacilityId, p = b.PatientId, billId, cash, why = "Bill cancelled: " + reason, limit, by }, tx);
        }
    }

    public async Task<object> RefundsAsync(HrCaller who, string? view, string? status, DateOnly? from, DateOnly? to)
    {
        await using var c = await _db.OpenAsync();
        var mine = await MyRolesAsync(c, null, who.Username);
        var rules = (await c.QueryAsync<(decimal? UpTo, int RoleId)>("SELECT UpToAmount, RoleId FROM bill.RefundRule WHERE FacilityId = @f", new { f = who.FacilityId })).ToList();
        var f = from?.ToDateTime(TimeOnly.MinValue) ?? NowIst.Date.AddDays(-60);
        var t = (to?.ToDateTime(TimeOnly.MinValue) ?? NowIst.Date).AddDays(1);
        var rows = (await c.QueryAsync<RefundListRow>(RefundSql + @" WHERE (@all = 1 OR r.FacilityId = @fac)
              AND (r.Status IN ('PENDING', 'APPROVED') OR (r.RequestedAt >= DATEADD(minute, -330, @f) AND r.RequestedAt < DATEADD(minute, -330, @t)))
              AND (@status IS NULL OR r.Status = @status) ORDER BY r.RequestedAt DESC",
            new { fac = who.FacilityId, all = who.Admin ? 1 : 0, f, t, status = Clean(status, 10)?.ToUpperInvariant() })).ToList();
        var roleNames = (await c.QueryAsync<(int Id, string Name)>("SELECT RoleId, Name FROM sec.Role")).ToDictionary(x => x.Id, x => x.Name);
        foreach (var r in rows)
        {
            var tierRoles = rules.Where(x => x.UpTo == r.RuleLimit).Select(x => x.RoleId).ToList();
            r.Approvers = tierRoles.Count == 0 ? "Administrator" : string.Join(", ", tierRoles.Select(id => roleNames.GetValueOrDefault(id, "?")));
            r.CanDecide = r.Status == "PENDING" && (who.Admin || (r.RequestedBy != who.Username && tierRoles.Intersect(mine).Any()));
        }
        if (view == "mine") rows = rows.Where(r => r.CanDecide).ToList();
        return rows;
    }

    public sealed class RefundListRow
    {
        public long Id { get; set; } public string Source { get; set; } = ""; public long? BillId { get; set; } public string? BillNo { get; set; } public decimal Amount { get; set; }
        public string Reason { get; set; } = ""; public string Status { get; set; } = ""; public decimal? RuleLimit { get; set; } public DateTime RequestedAt { get; set; }
        public string RequestedBy { get; set; } = ""; public DateTime? DecidedAt { get; set; } public string? DecidedBy { get; set; } public string? DecisionNote { get; set; }
        public string? RefundNo { get; set; } public string? PaidMode { get; set; } public string? PaidRef { get; set; } public DateTime? PaidAt { get; set; } public string? PaidBy { get; set; }
        public string Uhid { get; set; } = ""; public string Name { get; set; } = ""; public string? Mobile { get; set; }
        public string Approvers { get; set; } = ""; public bool CanDecide { get; set; }
    }

    public async Task<object> RequestRefundAsync(HrCaller who, RefundRequestInput b)
    {
        var amount = R2(b.Amount);
        if (amount <= 0) throw Invalid("amount", "Enter the amount to refund");
        var reason = Clean(b.Reason, 300) ?? throw Invalid("reason", "Say why the money is refunded");
        var source = (b.Source ?? "ADVANCE").ToUpperInvariant();
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var p = await PatientAsync(c, tx, b.Uhid, who);
        await c.ExecuteAsync("SELECT PatientId FROM pat.Patient WITH (UPDLOCK) WHERE PatientId = @id", new { id = p.Id }, tx);
        long? billId = null;
        if (source == "ADVANCE")
        {
            var free = await BalanceAsync(c, tx, p.Id) - await HeldAsync(c, tx, p.Id);
            if (amount > free) throw Invalid("amount", $"Only ₹{free:0.00} of the advance can be refunded");
        }
        else if (source == "BILL")
        {
            var bill = await c.QuerySingleOrDefaultAsync<(long Id, long PatientId, string Status)>("SELECT BillId, PatientId, Status FROM bill.Bill WHERE BillId = @id", new { id = b.BillId ?? 0 }, tx);
            if (bill.Id == 0 || bill.PatientId != p.Id) throw Invalid("billId", "Pick one of the patient's bills");
            if (bill.Status != "CANCELLED") throw Invalid("billId", "Only a cancelled bill's money can be refunded");
            var paid = await c.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(Amount), 0) FROM bill.Payment WHERE BillId = @id AND Mode NOT IN ('ADVANCE', 'WALLET')", new { id = bill.Id }, tx);
            var asked = await c.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(Amount), 0) FROM bill.Refund WHERE BillId = @id AND Status NOT IN ('REJECTED', 'WITHDRAWN')", new { id = bill.Id }, tx);
            if (amount > paid - asked) throw Invalid("amount", $"Only ₹{paid - asked:0.00} of this bill is left to refund");
            billId = bill.Id;
        }
        else throw Invalid("source", "Choose where the money comes from");
        var (limit, _, _) = await TierAsync(c, tx, p.FacilityId, amount);
        var id = await c.ExecuteScalarAsync<long>(@"INSERT bill.Refund (FacilityId, PatientId, Source, BillId, Amount, Reason, RuleLimit, RequestedBy)
            OUTPUT INSERTED.RefundId VALUES (@f, @p, @source, @billId, @amount, @reason, @limit, @u)",
            new { f = p.FacilityId, p = p.Id, source, billId, amount, reason, limit, u = who.Username }, tx);
        await tx.CommitAsync();
        return new { id };
    }

    private static async Task<RefundRow> RefundForUpdateAsync(SqlConnection c, IDbTransaction tx, long id, HrCaller who)
    {
        var r = await c.QuerySingleOrDefaultAsync<RefundRow>(@"SELECT RefundId AS Id, FacilityId, PatientId, Source, BillId, Amount, Status, RequestedBy, RuleLimit
              FROM bill.Refund WITH (UPDLOCK) WHERE RefundId = @id", new { id }, tx);
        if (r is null || (!who.Admin && r.FacilityId != who.FacilityId)) throw new NotFound("Refund not found");
        return r;
    }

    public async Task DecideRefundAsync(HrCaller who, long id, RefundDecision d)
    {
        var action = (d.Action ?? "").ToLowerInvariant();
        if (action is not ("approve" or "reject")) throw Invalid("action", "Approve or reject");
        var note = Clean(d.Note, 300);
        if (action == "reject" && note is null) throw Invalid("note", "Say why the refund is turned down");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var r = await RefundForUpdateAsync(c, tx, id, who);
        if (r.Status != "PENDING") throw Invalid("id", "This refund is not waiting for approval");
        if (!who.Admin)
        {
            if (r.RequestedBy == who.Username) throw new Forbidden("You asked for this refund, so someone else must approve it.");
            var (_, roles, _) = await TierAsync(c, tx, r.FacilityId, r.Amount);
            if (!roles.Intersect(await MyRolesAsync(c, tx, who.Username)).Any()) throw new Forbidden("This amount needs a higher approver.");
        }
        await c.ExecuteAsync("UPDATE bill.Refund SET Status = @s, DecidedAt = SYSUTCDATETIME(), DecidedBy = @u, DecisionNote = @note WHERE RefundId = @id",
            new { s = action == "approve" ? "APPROVED" : "REJECTED", u = who.Username, note, id }, tx);
        await Audit(c, tx, "Refund", id.ToString(), "U", new { action, amount = r.Amount }, who.Username, note);
        await tx.CommitAsync();
    }

    public async Task<object> PayRefundAsync(HrCaller who, long id, RefundPayInput b)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var r = await RefundForUpdateAsync(c, tx, id, who);
        if (r.Status != "APPROVED") throw Invalid("id", "Only an approved refund can be paid");
        var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, r.FacilityId, "OPREFUND");
        if (b.ToAdvance == true)
        {
            if (r.Source == "ADVANCE") throw Invalid("toAdvance", "Advance money is already in the advance");
            await c.ExecuteAsync(@"INSERT bill.Advance (FacilityId, PatientId, Kind, Amount, DocNo, BillId, RefundId, Remarks, DoneBy) VALUES (@f, @p, 'RETURN', @a, @no, @bill, @id, N'Kept as advance', @u);
                UPDATE bill.Refund SET Status = 'ADVANCE', RefundNo = @no, PaidAt = SYSUTCDATETIME(), PaidBy = @u WHERE RefundId = @id;",
                new { f = r.FacilityId, p = r.PatientId, a = r.Amount, no, bill = r.BillId, id, u = who.Username }, tx);
        }
        else
        {
            CheckMode(b.Mode, b.Reference);
            if (r.Source == "ADVANCE")
            {
                await c.ExecuteAsync("SELECT PatientId FROM pat.Patient WITH (UPDLOCK) WHERE PatientId = @id", new { id = r.PatientId }, tx);
                if (await BalanceAsync(c, tx, r.PatientId) < r.Amount) throw Invalid("id", "The advance no longer holds this much; turn the refund down and ask again");
                await c.ExecuteAsync("INSERT bill.Advance (FacilityId, PatientId, Kind, Amount, DocNo, RefundId, Remarks, DoneBy) VALUES (@f, @p, 'REFUND', -@a, @no, @id, N'Refunded', @u)",
                    new { f = r.FacilityId, p = r.PatientId, a = r.Amount, no, id, u = who.Username }, tx);
            }
            else await c.ExecuteAsync("UPDATE bill.Bill SET RefundAmount = RefundAmount + @a WHERE BillId = @bill", new { a = r.Amount, bill = r.BillId }, tx);
            await c.ExecuteAsync("UPDATE bill.Refund SET Status = 'PAID', RefundNo = @no, PaidMode = @mode, PaidRef = @ref, PaidAt = SYSUTCDATETIME(), PaidBy = @u WHERE RefundId = @id",
                new { no, mode = b.Mode!.ToUpperInvariant(), @ref = Clean(b.Reference, 60), u = who.Username, id }, tx);
        }
        await Audit(c, tx, "Refund", no, "U", new { id, amount = r.Amount, toAdvance = b.ToAdvance == true, mode = b.Mode }, who.Username);
        await tx.CommitAsync();
        return new { refundNo = no };
    }

    public async Task WithdrawRefundAsync(HrCaller who, long id)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var r = await RefundForUpdateAsync(c, tx, id, who);
        if (r.Status is not ("PENDING" or "APPROVED")) throw Invalid("id", "This refund is already closed");
        if (!who.Admin && r.RequestedBy != who.Username) throw new Forbidden("Only the person who asked for it can withdraw this refund.");
        await c.ExecuteAsync("UPDATE bill.Refund SET Status = 'WITHDRAWN', DecidedAt = SYSUTCDATETIME(), DecidedBy = @u WHERE RefundId = @id", new { id, u = who.Username }, tx);
        await tx.CommitAsync();
    }

    public async Task<object> RulesAsync(HrCaller who)
    {
        await using var c = await _db.OpenAsync();
        var rules = (await c.QueryAsync<(decimal? UpTo, int RoleId)>("SELECT UpToAmount, RoleId FROM bill.RefundRule WHERE FacilityId = @f", new { f = who.FacilityId })).ToList();
        var tiers = rules.GroupBy(r => r.UpTo).OrderBy(g => g.Key ?? decimal.MaxValue).Select(g => new { upTo = g.Key, roleIds = g.Select(x => x.RoleId).ToList() });
        var roles = await c.QueryAsync("SELECT RoleId AS id, Code AS code, Name AS name FROM sec.Role WHERE IsActive = 1 AND Code <> 'ADMIN' ORDER BY Name");
        return new { tiers, roles };
    }

    public async Task SaveRulesAsync(HrCaller who, RefundRulesInput b)
    {
        var tiers = b.Tiers ?? new();
        if (tiers.Count(t => t.UpTo is null) > 1) throw Invalid("tiers", "Only one row can be for any amount above the others");
        if (tiers.Where(t => t.UpTo is not null).GroupBy(t => t.UpTo).Any(g => g.Count() > 1)) throw Invalid("tiers", "Two rows have the same amount");
        if (tiers.Any(t => t.UpTo is <= 0)) throw Invalid("tiers", "Amounts must be more than zero");
        if (tiers.Any(t => t.RoleIds is null || t.RoleIds.Count == 0)) throw Invalid("tiers", "Every row needs at least one approver role");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await c.ExecuteAsync("DELETE bill.RefundRule WHERE FacilityId = @f", new { f = who.FacilityId }, tx);
        foreach (var t in tiers)
            foreach (var role in t.RoleIds!.Distinct())
                await c.ExecuteAsync("INSERT bill.RefundRule (FacilityId, UpToAmount, RoleId, UpdatedBy) VALUES (@f, @up, @role, @u)", new { f = who.FacilityId, up = t.UpTo, role, u = who.Username }, tx);
        await Audit(c, tx, "RefundRule", who.FacilityId.ToString(), "U", tiers, who.Username);
        await tx.CommitAsync();
    }

    /* ================================================================ prices */
    /// <summary>The price rule of change 025 for one ward class: tariff by ward class, tariff, hospital by ward class, hospital price. OP (no ward class): tariff, hospital.</summary>
    private const string PriceSql = @"COALESCE(tr.Price, ti.Price, sr.Price, s.Price)";
    private const string PriceJoins = @"LEFT JOIN bill.TariffItemRate tr ON tr.TariffId = @tariff AND tr.ServiceId = s.ServiceId AND tr.WardClassCode = @wc
          LEFT JOIN bill.TariffItem ti ON ti.TariffId = @tariff AND ti.ServiceId = s.ServiceId
          LEFT JOIN bill.ServiceRate sr ON sr.ServiceId = s.ServiceId AND sr.WardClassCode = @wc";

    public async Task<object> PriceSetupAsync(HrCaller who)
    {
        await using var c = await _db.OpenAsync();
        var tariffs = await c.QueryAsync("SELECT TariffId AS id, Name AS name FROM bill.Tariff WHERE FacilityId = @f AND IsActive = 1 ORDER BY Name", new { f = who.FacilityId });
        var classes = await c.QueryAsync(@"SELECT v.Code AS code, v.Name AS name FROM core.LookupValue v WHERE v.TypeCode = 'WARD_CLASS' AND v.IsActive = 1
              AND EXISTS (SELECT 1 FROM ipd.BedType b WHERE b.WardClassCode = v.Code AND b.IsActive = 1 AND b.FacilityId = @f) ORDER BY v.SortOrder", new { f = who.FacilityId });
        var bedTypes = await c.QueryAsync("SELECT BedTypeId AS id, Name AS name, WardClassCode AS wardClass, IsCritical AS critical FROM ipd.BedType WHERE FacilityId = @f AND IsActive = 1 ORDER BY SortOrder, Name", new { f = who.FacilityId });
        var groups = await c.QueryAsync(@"SELECT DISTINCT s.GroupCode AS code, ISNULL(g.Name, s.GroupCode) AS name FROM bill.Service s
              LEFT JOIN core.LookupValue g ON g.TypeCode = 'SERVICE_GROUP' AND g.Code = s.GroupCode WHERE s.FacilityId = @f AND s.IsActive = 1 ORDER BY name", new { f = who.FacilityId });
        var doctors = await c.QueryAsync(@"SELECT d.DoctorId AS id, d.FullName AS name, dep.Name AS department, d.NewVisitFee AS newFee, d.FollowUpFee AS followUpFee
              FROM opd.Doctor d LEFT JOIN core.Department dep ON dep.DepartmentId = d.DepartmentId WHERE d.FacilityId = @f AND d.IsActive = 1 ORDER BY d.FullName", new { f = who.FacilityId });
        return new { tariffs, classes, bedTypes, groups, doctors };
    }

    /// <summary>Services with their OP price and their price in every ward class, for one tariff (or the hospital price).</summary>
    public async Task<object> PriceListAsync(HrCaller who, string? q, string? group, int? tariffId)
    {
        await using var c = await _db.OpenAsync();
        q = Clean(q, 60); group = Clean(group, 20);
        var classes = (await c.QueryAsync<string>(@"SELECT v.Code FROM core.LookupValue v WHERE v.TypeCode = 'WARD_CLASS' AND v.IsActive = 1
              AND EXISTS (SELECT 1 FROM ipd.BedType b WHERE b.WardClassCode = v.Code AND b.IsActive = 1 AND b.FacilityId = @f) ORDER BY v.SortOrder", new { f = who.FacilityId })).ToList();
        var list = (await c.QueryAsync<PriceRow>(@"SELECT TOP 300 s.ServiceId AS Id, s.Code, s.Name, s.GroupCode AS GroupCode, ISNULL(g.Name, s.GroupCode) AS GroupName, s.ChargeUnit AS Unit,
                s.GstPercent AS Gst, COALESCE(ti.Price, s.Price) AS Op
              FROM bill.Service s LEFT JOIN core.LookupValue g ON g.TypeCode = 'SERVICE_GROUP' AND g.Code = s.GroupCode
              LEFT JOIN bill.TariffItem ti ON ti.TariffId = @tariff AND ti.ServiceId = s.ServiceId
             WHERE s.FacilityId = @f AND s.IsActive = 1 AND (@group IS NULL OR s.GroupCode = @group)
               AND (@q IS NULL OR s.Name LIKE '%' + @q + '%' OR s.Code LIKE @q + '%')
             ORDER BY ISNULL(g.Name, s.GroupCode), s.Name", new { f = who.FacilityId, tariff = tariffId, group, q })).ToList();
        if (list.Count > 0 && classes.Count > 0)
        {
            var ids = list.Select(x => x.Id).ToArray();
            foreach (var wc in classes)
            {
                var prices = (await c.QueryAsync<(int Id, decimal Price)>($"SELECT s.ServiceId, {PriceSql} FROM bill.Service s {PriceJoins} WHERE s.ServiceId IN @ids",
                    new { ids, tariff = tariffId, wc })).ToDictionary(x => x.Id, x => x.Price);
                foreach (var r in list) r.ByClass[wc] = prices.GetValueOrDefault(r.Id, r.Op);
            }
        }
        return new { classes, rows = list, more = list.Count == 300 };
    }

    public sealed class PriceRow
    {
        public int Id { get; set; } public string Code { get; set; } = ""; public string Name { get; set; } = ""; public string GroupCode { get; set; } = "";
        public string GroupName { get; set; } = ""; public string Unit { get; set; } = "EACH"; public decimal Gst { get; set; } public decimal Op { get; set; }
        public Dictionary<string, decimal> ByClass { get; set; } = new();
    }

    /// <summary>A bed type's daily and once charges, priced for its ward class, for a number of days.</summary>
    public async Task<object> StayAsync(HrCaller who, int bedTypeId, int days, int? tariffId)
    {
        await using var c = await _db.OpenAsync();
        return await StayLinesAsync(c, null, who.FacilityId, bedTypeId, Math.Clamp(days, 0, 365), tariffId);
    }

    private static async Task<List<EstimateLineInput>> StayLinesAsync(SqlConnection c, IDbTransaction? tx, int facilityId, int bedTypeId, int days, int? tariffId)
    {
        var bt = await c.QuerySingleOrDefaultAsync<(int Id, string Name, string WardClass)>("SELECT BedTypeId, Name, WardClassCode FROM ipd.BedType WHERE BedTypeId = @bedTypeId AND FacilityId = @facilityId",
            new { bedTypeId, facilityId }, tx);
        if (bt.Id == 0) throw Invalid("bedTypeId", "Choose the room");
        var rows = await c.QueryAsync<(int ServiceId, string Name, string When, decimal Price)>($@"SELECT s.ServiceId, s.Name, btc.ChargeWhen, {PriceSql}
              FROM ipd.BedTypeCharge btc JOIN bill.Service s ON s.ServiceId = btc.ServiceId {PriceJoins}
             WHERE btc.BedTypeId = @bedTypeId ORDER BY btc.SortOrder", new { bedTypeId, tariff = tariffId, wc = bt.WardClass }, tx);
        return rows.Where(r => r.When == "ONCE" || days > 0)
            .Select(r => new EstimateLineInput("STAY", r.ServiceId, r.When == "DAILY" ? $"{r.Name} ({bt.Name})" : r.Name, r.When == "DAILY" ? days : 1, r.Price)).ToList();
    }

    /// <summary>Prices services for an estimate: the ward class of the chosen room, the tariff.</summary>
    public async Task<object> PriceForAsync(HrCaller who, int? bedTypeId, int? tariffId, int[] ids)
    {
        await using var c = await _db.OpenAsync();
        var wc = bedTypeId is { } b ? await c.ExecuteScalarAsync<string?>("SELECT WardClassCode FROM ipd.BedType WHERE BedTypeId = @b", new { b }) : null;
        var sql = wc is null
            ? "SELECT s.ServiceId AS id, s.Name AS name, s.GroupCode AS groupCode, COALESCE(ti.Price, s.Price) AS price FROM bill.Service s LEFT JOIN bill.TariffItem ti ON ti.TariffId = @tariff AND ti.ServiceId = s.ServiceId WHERE s.ServiceId IN @ids AND s.FacilityId = @f"
            : $"SELECT s.ServiceId AS id, s.Name AS name, s.GroupCode AS groupCode, {PriceSql} AS price FROM bill.Service s {PriceJoins} WHERE s.ServiceId IN @ids AND s.FacilityId = @f";
        return await c.QueryAsync(sql, new { ids, tariff = tariffId, wc, f = who.FacilityId });
    }

    /* ================================================================ estimates */
    private static readonly string[] Sections = { "STAY", "PROCEDURE", "DOCTOR", "INVESTIGATION", "MEDICINE", "OTHER" };

    public async Task<object> SaveEstimateAsync(HrCaller who, long? id, EstimateInput b)
    {
        var errors = new Dictionary<string, string[]>();
        void E(string f, string m) => errors[f] = new[] { m };
        var kind = (b.Kind ?? "").ToUpperInvariant();
        if (kind is not ("SURGERY" or "MEDICAL")) E("kind", "Choose surgery or medical");
        var title = Clean(b.Title, 200);
        if (title is null) E("title", kind == "SURGERY" ? "Enter the surgery" : "Enter the illness or treatment");
        if (b.WardDays is < 0 or > 365 || b.IcuDays is < 0 or > 365) E("wardDays", "Check the number of days");
        if (b.ContingencyPercent is < 0 or > 50) E("contingencyPercent", "Contingency is between 0 and 50%");
        var lines = (b.Lines ?? new()).Where(l => !string.IsNullOrWhiteSpace(l.Name)).ToList();
        if (lines.Count == 0) E("lines", "Add at least one item");
        if (lines.Any(l => l.Qty <= 0 || l.Rate < 0)) E("lines", "Every item needs a quantity and a rate");
        if (lines.Any(l => !Sections.Contains((l.Section ?? "").ToUpperInvariant()))) E("lines", "Every item needs a section");
        if (b.ValidTill is { } vt && vt < DateOnly.FromDateTime(NowIst)) E("validTill", "The valid-till date has passed");
        if (string.IsNullOrWhiteSpace(b.Uhid) && Clean(b.PatientName, 150) is null) E("patientName", "Pick the patient or type the name");
        var mobile = Clean(b.Mobile, 15);
        if (mobile is not null && (mobile.Length != 10 || mobile.Any(ch => !char.IsDigit(ch)))) E("mobile", "Enter a 10-digit mobile number");
        if (errors.Count > 0) throw new ValidationFailed(errors);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        MoneyPatient? p = string.IsNullOrWhiteSpace(b.Uhid) ? null : await PatientAsync(c, tx, b.Uhid, who);
        var sub = lines.Sum(l => R2(l.Qty * l.Rate));
        var cont = R2(sub * b.ContingencyPercent / 100);
        var total = Math.Round(sub + cont, 0, MidpointRounding.AwayFromZero);
        var args = new
        {
            f = who.FacilityId, kind, pid = p?.Id, pname = p is null ? Clean(b.PatientName, 150) : null, mobile = p is null ? mobile : null, title, doc = b.DoctorId,
            bt = b.BedTypeId, wd = b.WardDays, icu = b.IcuBedTypeId, id_ = b.IcuDays, tariff = b.TariffId, cp = b.ContingencyPercent, sub, cont, total,
            notes = Clean(b.Notes, 1000), vt = b.ValidTill?.ToDateTime(TimeOnly.MinValue), u = who.Username, id
        };
        string no;
        if (id is null)
        {
            no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, who.FacilityId, "ESTIMATE");
            id = await c.ExecuteScalarAsync<long>(@"INSERT bill.Estimate (FacilityId, EstimateNo, Kind, PatientId, PatientName, Mobile, Title, DoctorId, BedTypeId, WardDays, IcuBedTypeId, IcuDays,
                    TariffId, ContingencyPercent, SubTotal, Contingency, Total, Notes, ValidTill, CreatedBy)
                OUTPUT INSERTED.EstimateId VALUES (@f, @no, @kind, @pid, @pname, @mobile, @title, @doc, @bt, @wd, @icu, @id_, @tariff, @cp, @sub, @cont, @total, @notes, @vt, @u)",
                new { args.f, no, args.kind, args.pid, args.pname, args.mobile, args.title, args.doc, args.bt, args.wd, args.icu, args.id_, args.tariff, args.cp, args.sub, args.cont, args.total, args.notes, args.vt, args.u }, tx);
        }
        else
        {
            var cur = await c.QuerySingleOrDefaultAsync<(string No, string Status, int Fac)>("SELECT EstimateNo, Status, FacilityId FROM bill.Estimate WITH (UPDLOCK) WHERE EstimateId = @id", new { id }, tx);
            if (cur.No is null || (!who.Admin && cur.Fac != who.FacilityId)) throw new NotFound("Estimate not found");
            if (cur.Status != "ACTIVE") throw Invalid("id", "A cancelled estimate cannot be changed");
            no = cur.No;
            await c.ExecuteAsync(@"UPDATE bill.Estimate SET Kind = @kind, PatientId = @pid, PatientName = @pname, Mobile = @mobile, Title = @title, DoctorId = @doc, BedTypeId = @bt, WardDays = @wd,
                    IcuBedTypeId = @icu, IcuDays = @id_, TariffId = @tariff, ContingencyPercent = @cp, SubTotal = @sub, Contingency = @cont, Total = @total, Notes = @notes, ValidTill = @vt,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE EstimateId = @id;
                DELETE bill.EstimateLine WHERE EstimateId = @id;", args, tx);
        }
        short n = 0;
        foreach (var l in lines)
            await c.ExecuteAsync("INSERT bill.EstimateLine (EstimateId, [LineNo], Section, ServiceId, Name, Qty, Rate, Amount) VALUES (@id, @n, @s, @sid, @name, @q, @r, @a)",
                new { id, n = ++n, s = l.Section!.ToUpperInvariant(), sid = l.ServiceId, name = Clean(l.Name, 200), q = l.Qty, r = R2(l.Rate), a = R2(l.Qty * l.Rate) }, tx);
        await tx.CommitAsync();
        return new { id, estimateNo = no, total };
    }

    private const string EstSql = @"SELECT e.EstimateId AS id, e.EstimateNo AS estimateNo, e.Kind AS kind, p.Uhid AS uhid, ISNULL(CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName), e.PatientName) AS name,
            ISNULL(p.Mobile, e.Mobile) AS mobile, p.GenderCode AS gender, CAST(p.DateOfBirth AS datetime2) AS dob, e.PatientName AS patientName, e.Title AS title, e.DoctorId AS doctorId, d.FullName AS doctor,
            dep.Name AS department, e.BedTypeId AS bedTypeId, bt.Name AS bedType, e.WardDays AS wardDays, e.IcuBedTypeId AS icuBedTypeId, ib.Name AS icuBedType, e.IcuDays AS icuDays,
            e.TariffId AS tariffId, t.Name AS tariff, e.ContingencyPercent AS contingencyPercent, e.SubTotal AS subTotal, e.Contingency AS contingency, e.Total AS total,
            e.Notes AS notes, e.ValidTill AS validTill, e.Status AS status, e.CreatedAt AS createdAt, e.CreatedBy AS createdBy, e.UpdatedAt AS updatedAt, e.UpdatedBy AS updatedBy
          FROM bill.Estimate e LEFT JOIN pat.Patient p ON p.PatientId = e.PatientId LEFT JOIN opd.Doctor d ON d.DoctorId = e.DoctorId
          LEFT JOIN core.Department dep ON dep.DepartmentId = d.DepartmentId LEFT JOIN ipd.BedType bt ON bt.BedTypeId = e.BedTypeId
          LEFT JOIN ipd.BedType ib ON ib.BedTypeId = e.IcuBedTypeId LEFT JOIN bill.Tariff t ON t.TariffId = e.TariffId";

    public async Task<object> EstimatesAsync(HrCaller who, string? q, DateOnly? from, DateOnly? to, string? kind)
    {
        await using var c = await _db.OpenAsync();
        q = Clean(q, 60);
        var f = (from ?? DateOnly.FromDateTime(NowIst).AddDays(-30)).ToDateTime(TimeOnly.MinValue);
        var t = (to ?? DateOnly.FromDateTime(NowIst)).ToDateTime(TimeOnly.MinValue).AddDays(1);
        return await c.QueryAsync(EstSql + @" WHERE (@all = 1 OR e.FacilityId = @fac) AND e.CreatedAt >= DATEADD(minute, -330, @f) AND e.CreatedAt < DATEADD(minute, -330, @t)
              AND (@kind IS NULL OR e.Kind = @kind)
              AND (@q IS NULL OR e.EstimateNo LIKE '%' + @q + '%' OR p.Uhid LIKE '%' + @q + '%' OR e.Title LIKE '%' + @q + '%' OR p.SearchName LIKE '%' + UPPER(@q) + '%' OR e.PatientName LIKE '%' + @q + '%')
             ORDER BY e.CreatedAt DESC", new { fac = who.FacilityId, all = who.Admin ? 1 : 0, f, t, kind = Clean(kind, 10)?.ToUpperInvariant(), q });
    }

    public async Task<object> EstimateAsync(HrCaller who, long id)
    {
        await using var c = await _db.OpenAsync();
        var e = await c.QuerySingleOrDefaultAsync(EstSql + " WHERE e.EstimateId = @id AND (@all = 1 OR e.FacilityId = @fac)", new { id, fac = who.FacilityId, all = who.Admin ? 1 : 0 })
            ?? throw new NotFound("Estimate not found");
        var lines = await c.QueryAsync("SELECT [LineNo] AS [lineNo], Section AS section, ServiceId AS serviceId, Name AS name, Qty AS qty, Rate AS rate, Amount AS amount FROM bill.EstimateLine WHERE EstimateId = @id ORDER BY [LineNo]", new { id });
        return new { estimate = e, lines };
    }

    public async Task CancelEstimateAsync(HrCaller who, long id, ReasonInput b)
    {
        var why = Clean(b.Reason, 200) ?? throw Invalid("reason", "Say why the estimate is cancelled");
        await using var c = await _db.OpenAsync();
        var n = await c.ExecuteAsync("UPDATE bill.Estimate SET Status = 'CANCELLED', Notes = CONCAT(Notes, CASE WHEN Notes IS NULL THEN '' ELSE ' | ' END, N'Cancelled: ', @why), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE EstimateId = @id AND Status = 'ACTIVE' AND (@all = 1 OR FacilityId = @f)",
            new { id, why, u = who.Username, f = who.FacilityId, all = who.Admin ? 1 : 0 });
        if (n == 0) throw new NotFound("No active estimate with that number");
    }
}
