using System.Data;
using System.Text.Json;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Hr;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Billing;

/* ---------------------------------------------------------------- inputs (change 090) */
public sealed record PlanBenefitInput(string? Kind, string? GroupCode, int? ServiceId, decimal? Pct, int? Quantity, decimal? Amount);
public sealed record PlanInput(string? Code, string? Name, decimal Fee, int ValidityMonths, int MaxMembers, string? Description, string? Terms, bool? Active,
    List<PlanBenefitInput>? Benefits);
public sealed record EnrolMemberInput(string? Uhid, string? Relation);
public sealed record EnrolInput(string? Uhid, int PlanId, DateOnly? StartDate, List<EnrolMemberInput>? Members, string? Mode, string? Reference, long? RenewOf);
public sealed record EnrolCancelInput(string? Reason, decimal? RefundAmount);
public sealed record WalletPayInput(long EnrolmentId, string? Uhid, long BillId, decimal Amount);

/// <summary>
/// Health plans (change 090): membership plans with a fee, a term and a family size; what members get
/// (a discount, a number of free services, wallet credit); enrolment; the plan ledger; the patient wallet.
/// Plan benefits are worked out here and put on OP bills by BillingService.
/// </summary>
public sealed class HealthPlanService
{
    private readonly Db _db;
    public HealthPlanService(Db db) => _db = db;

    private static DateTime NowIst => DateTime.UtcNow.AddMinutes(330);
    private static DateOnly TodayIst => DateOnly.FromDateTime(NowIst);
    private static string Fy { get { var n = NowIst; var s = n.Month >= 4 ? n.Year : n.Year - 1; return $"{s % 100:D2}-{(s + 1) % 100:D2}"; } }
    private static decimal R2(decimal x) => Math.Round(x, 2, MidpointRounding.AwayFromZero);
    private static string? Clean(string? s, int max) { s = s?.Trim(); return string.IsNullOrEmpty(s) ? null : s.Length > max ? s[..max] : s; }
    private static ValidationFailed Invalid(string f, string m) => new(new() { [f] = new[] { m } });
    private static readonly string[] PayModes = { "CASH", "CARD", "UPI", "CHEQUE", "NEFT" };
    /// <summary>How a member is related to the main member: the family relations of change 086, and "Other".</summary>
    private static readonly Dictionary<string, string> RelationNames =
        new Dictionary<string, string> { ["SELF"] = "Self" }.Concat(PatientRecordsService.Relations).Append(new("OTHER", "Other")).ToDictionary(x => x.Key, x => x.Value);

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

    internal sealed class Pt { public long Id { get; set; } public string Uhid { get; set; } = ""; public string Name { get; set; } = ""; public string? Mobile { get; set; } public string Gender { get; set; } = ""; public int FacilityId { get; set; } public bool Deceased { get; set; } }

    /// <summary>The patient by UHID (a merged UHID finds the kept record).</summary>
    private static async Task<Pt> PatientAsync(SqlConnection c, IDbTransaction? tx, string? uhid, HrCaller who, string field = "uhid")
    {
        uhid = uhid?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(uhid)) throw Invalid(field, "Pick the patient");
        var p = await c.QuerySingleOrDefaultAsync<Pt>(@"SELECT k.PatientId AS Id, k.Uhid, CONCAT(k.FirstName, ' ' + k.MiddleName, ' ' + k.LastName) AS Name, k.Mobile,
                k.GenderCode AS Gender, k.FacilityId, CAST(CASE WHEN EXISTS (SELECT 1 FROM pat.PatientDeath d WHERE d.PatientId = k.PatientId AND d.ReversedAt IS NULL) THEN 1 ELSE 0 END AS bit) AS Deceased
              FROM pat.Patient p JOIN pat.Patient k ON k.PatientId = ISNULL(p.MergedIntoPatientId, p.PatientId) WHERE p.Uhid = @uhid", new { uhid }, tx)
            ?? throw new NotFound($"No patient has UHID {uhid}");
        if (!who.Admin && p.FacilityId != who.FacilityId) throw new Forbidden("This patient is registered at another hospital.");
        return p;
    }

    /* ================================================================ plans */

    private const string BenefitSql = @"SELECT b.BenefitId AS id, b.PlanId AS planId, b.Kind AS kind, b.GroupCode AS groupCode, g.Name AS groupName, b.ServiceId AS serviceId,
            s.Name AS serviceName, b.Pct AS pct, b.Quantity AS quantity, b.Amount AS amount
          FROM hp.PlanBenefit b LEFT JOIN bill.Service s ON s.ServiceId = b.ServiceId
          LEFT JOIN core.LookupValue g ON g.TypeCode = 'SERVICE_GROUP' AND g.Code = b.GroupCode";

    public async Task<object> PlansAsync(HrCaller who, bool all)
    {
        await using var c = await _db.OpenAsync();
        var plans = (await c.QueryAsync(@"SELECT p.PlanId AS id, p.Code AS code, p.Name AS name, p.Fee AS fee, p.ValidityMonths AS validityMonths, p.MaxMembers AS maxMembers,
                p.Description AS description, p.Terms AS terms, p.IsActive AS active, p.UpdatedAt AS updatedAt, ISNULL(p.UpdatedBy, p.CreatedBy) AS updatedBy,
                (SELECT COUNT(*) FROM hp.Enrolment e WHERE e.PlanId = p.PlanId AND e.Status = 'ACTIVE' AND e.EndDate >= @today) AS activeCount,
                (SELECT COUNT(*) FROM hp.Enrolment e WHERE e.PlanId = p.PlanId) AS enrolCount
              FROM hp.HealthPlan p WHERE p.FacilityId = @f AND (@all = 1 OR p.IsActive = 1) ORDER BY p.IsActive DESC, p.Name",
            new { f = who.FacilityId, all, today = TodayIst.ToDateTime(TimeOnly.MinValue) })).ToList();
        var ids = plans.Select(p => (int)p.id).ToArray();
        var benefits = ids.Length == 0 ? new List<dynamic>() : (await c.QueryAsync(BenefitSql + " WHERE b.PlanId IN @ids ORDER BY b.SortOrder, b.BenefitId", new { ids })).ToList();
        return plans.Select(p => new
        {
            p.id, p.code, p.name, p.fee, p.validityMonths, p.maxMembers, p.description, p.terms, p.active, p.updatedAt, p.updatedBy, p.activeCount, p.enrolCount,
            benefits = benefits.Where(b => b.planId == p.id).ToList()
        });
    }

    public async Task<object> SetupAsync(HrCaller who)
    {
        await using var c = await _db.OpenAsync();
        var groups = await c.QueryAsync("SELECT Code AS code, Name AS name FROM core.LookupValue WHERE TypeCode = 'SERVICE_GROUP' AND IsActive = 1 ORDER BY SortOrder, Name");
        var services = await c.QueryAsync(@"SELECT ServiceId AS id, Code AS code, Name AS name, GroupCode AS groupCode, Price AS price FROM bill.Service
              WHERE FacilityId = @f AND IsActive = 1 ORDER BY Name", new { f = who.FacilityId });
        return new { groups, services, relations = RelationNames.Select(r => new { code = r.Key, name = r.Value }) };
    }

    public async Task<object> SavePlanAsync(HrCaller who, int? id, PlanInput b)
    {
        var code = Clean(b.Code, 20)?.ToUpperInvariant() ?? throw Invalid("code", "Give the plan a short code");
        if (!System.Text.RegularExpressions.Regex.IsMatch(code, "^[A-Z0-9_-]+$")) throw Invalid("code", "Use letters, digits, - and _ in the code");
        var name = Clean(b.Name, 120) ?? throw Invalid("name", "Give the plan a name");
        var fee = R2(b.Fee);
        if (fee < 0 || fee > 1_000_000) throw Invalid("fee", "Enter the fee");
        if (b.ValidityMonths is < 1 or > 60) throw Invalid("validityMonths", "The plan lasts 1 to 60 months");
        if (b.MaxMembers is < 1 or > 20) throw Invalid("maxMembers", "A plan covers 1 to 20 people");
        var list = b.Benefits ?? new();
        if (list.Count == 0) throw Invalid("benefits", "Add at least one benefit");
        if (list.Count > 50) throw Invalid("benefits", "Up to 50 benefits on a plan");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var groups = (await c.QueryAsync<string>("SELECT Code FROM core.LookupValue WHERE TypeCode = 'SERVICE_GROUP'", transaction: tx)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var clean = new List<(string Kind, string? Group, int? Service, decimal? Pct, int? Qty, decimal? Amount)>();
        foreach (var x in list)
        {
            var kind = (x.Kind ?? "").ToUpperInvariant();
            var group = kind == "WALLET" ? null : Clean(x.GroupCode, 20)?.ToUpperInvariant();
            var svc = kind == "WALLET" ? null : x.ServiceId;
            if (group is not null && !groups.Contains(group)) throw Invalid("benefits", "Choose the service group from the list");
            if (svc is { } sid)
            {
                if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bill.Service WHERE ServiceId = @sid AND FacilityId = @f", new { sid, f = who.FacilityId }, tx) == 0)
                    throw Invalid("benefits", "Choose the service from the list");
                group = null;
            }
            switch (kind)
            {
                case "DISCOUNT":
                    if (x.Pct is not { } pct || pct <= 0 || pct > 100) throw Invalid("benefits", "A discount is more than 0% and up to 100%");
                    clean.Add((kind, group, svc, R2(pct), null, null)); break;
                case "FREE":
                    if (svc is null) throw Invalid("benefits", "Choose the service given free");
                    if (x.Quantity is not { } q || q < 1 || q > 999) throw Invalid("benefits", "Say how many are free in the plan's term (1 to 999)");
                    clean.Add((kind, null, svc, null, q, null)); break;
                case "WALLET":
                    if (x.Amount is not { } a || a <= 0 || a > 1_000_000) throw Invalid("benefits", "Enter the wallet credit");
                    clean.Add((kind, null, null, null, null, R2(a))); break;
                default: throw Invalid("benefits", "A benefit is a discount, free services or wallet credit");
            }
        }
        if (clean.Count(x => x.Kind == "WALLET") > 1) throw Invalid("benefits", "Put the wallet credit in one line");
        if (clean.Where(x => x.Kind == "DISCOUNT").GroupBy(x => (x.Group, x.Service)).Any(g => g.Count() > 1)) throw Invalid("benefits", "The same discount is listed twice");
        if (clean.Where(x => x.Kind == "FREE").GroupBy(x => x.Service).Any(g => g.Count() > 1)) throw Invalid("benefits", "The same free service is listed twice");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hp.HealthPlan WHERE FacilityId = @f AND Code = @code AND PlanId <> ISNULL(@id, 0)", new { f = who.FacilityId, code, id }, tx) > 0)
            throw Invalid("code", $"Another plan has the code {code}");
        var active = b.Active ?? true;
        if (id is { } pid)
        {
            var n = await c.ExecuteAsync(@"UPDATE hp.HealthPlan SET Code = @code, Name = @name, Fee = @fee, ValidityMonths = @m, MaxMembers = @mm, Description = @d, Terms = @t, IsActive = @active,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE PlanId = @pid AND FacilityId = @f",
                new { code, name, fee, m = b.ValidityMonths, mm = b.MaxMembers, d = Clean(b.Description, 500), t = Clean(b.Terms, 1000), active, u = who.Username, pid, f = who.FacilityId }, tx);
            if (n == 0) throw new NotFound("Plan not found");
            // Benefits already used on bills stay (the ledger points at them); others are replaced.
            var usedIds = (await c.QueryAsync<int>("SELECT DISTINCT u.BenefitId FROM hp.Usage u JOIN hp.PlanBenefit b ON b.BenefitId = u.BenefitId WHERE b.PlanId = @pid", new { pid }, tx)).ToList();
            var old = (await c.QueryAsync<(int Id, string Kind, string? Group, int? Service, decimal? Pct, short? Qty, decimal? Amount)>(
                "SELECT BenefitId, Kind, GroupCode, ServiceId, Pct, Quantity, Amount FROM hp.PlanBenefit WHERE PlanId = @pid", new { pid }, tx)).ToList();
            foreach (var o in old.Where(o => usedIds.Contains(o.Id)))
            {
                var same = clean.FirstOrDefault(x => x.Kind == o.Kind && x.Group == o.Group && x.Service == o.Service);
                if (same.Kind is null) throw Invalid("benefits", "A benefit already used on bills cannot be removed. Close the plan and make a new one instead.");
                await c.ExecuteAsync("UPDATE hp.PlanBenefit SET Pct = @Pct, Quantity = @Qty, Amount = @Amount WHERE BenefitId = @id",
                    new { same.Pct, Qty = (short?)same.Qty, same.Amount, id = o.Id }, tx);
                clean.Remove(same);
            }
            await c.ExecuteAsync("DELETE hp.PlanBenefit WHERE PlanId = @pid AND BenefitId NOT IN @usedIds", new { pid, usedIds = usedIds.Count == 0 ? new List<int> { 0 } : usedIds }, tx);
        }
        else
        {
            id = await c.ExecuteScalarAsync<int>(@"INSERT hp.HealthPlan (FacilityId, Code, Name, Fee, ValidityMonths, MaxMembers, Description, Terms, IsActive, CreatedBy)
                OUTPUT INSERTED.PlanId VALUES (@f, @code, @name, @fee, @m, @mm, @d, @t, @active, @u)",
                new { f = who.FacilityId, code, name, fee, m = b.ValidityMonths, mm = b.MaxMembers, d = Clean(b.Description, 500), t = Clean(b.Terms, 1000), active, u = who.Username }, tx);
        }
        var sort = 0;
        foreach (var x in clean)
            await c.ExecuteAsync("INSERT hp.PlanBenefit (PlanId, Kind, GroupCode, ServiceId, Pct, Quantity, Amount, SortOrder) VALUES (@id, @Kind, @Group, @Service, @Pct, @Qty, @Amount, @sort)",
                new { id, x.Kind, x.Group, x.Service, x.Pct, Qty = (short?)x.Qty, x.Amount, sort = ++sort }, tx);
        await Audit(c, tx, "HealthPlan", code, "C", new { id, name, fee, months = b.ValidityMonths, members = b.MaxMembers, benefits = clean.Count }, who.Username);
        await tx.CommitAsync();
        return new { id };
    }

    /* ================================================================ enrolment */

    public async Task<object> EnrolAsync(HrCaller who, EnrolInput b)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var main = await PatientAsync(c, tx, b.Uhid, who);
        if (main.Deceased) throw Invalid("uhid", $"{main.Name} is recorded as deceased");
        var plan = await c.QuerySingleOrDefaultAsync<(int Id, string Code, string Name, decimal Fee, byte Months, byte MaxMembers, bool Active)>(
            "SELECT PlanId, Code, Name, Fee, ValidityMonths, MaxMembers, IsActive FROM hp.HealthPlan WHERE PlanId = @id AND FacilityId = @f", new { id = b.PlanId, f = main.FacilityId }, tx);
        if (plan.Id == 0) throw Invalid("planId", "Choose the plan");
        if (!plan.Active) throw Invalid("planId", $"The plan {plan.Name} is closed to new members");
        var today = TodayIst;
        var start = b.StartDate ?? today;
        long? renewOf = null;
        var latest = today.AddDays(90);
        if (b.RenewOf is { } rid)
        {
            var old = await c.QuerySingleOrDefaultAsync<(long Id, long PatientId, int PlanId, DateTime End, string Status)>(
                "SELECT EnrolmentId, PatientId, PlanId, CAST(EndDate AS datetime2), Status FROM hp.Enrolment WITH (UPDLOCK) WHERE EnrolmentId = @rid", new { rid }, tx);
            if (old.Id == 0 || old.PatientId != main.Id) throw Invalid("renewOf", "Renew a plan of this patient");
            if (old.Status != "ACTIVE") throw Invalid("renewOf", "A cancelled plan cannot be renewed; enrol afresh");
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hp.Enrolment WHERE RenewedFrom = @rid AND Status = 'ACTIVE'", new { rid }, tx) > 0)
                throw Invalid("renewOf", "This plan is already renewed");
            var after = DateOnly.FromDateTime(old.End).AddDays(1);
            if (b.StartDate is null) start = after > today ? after : today;
            renewOf = rid;
            if (after > latest) latest = after;   // a renewal may start the day after the present term ends
        }
        if (start < today.AddDays(-7) || start > latest) throw Invalid("startDate", "The plan starts within a week before or 90 days after today");
        var end = start.AddMonths(plan.Months).AddDays(-1);

        // Members: the main member and the family named (one plan of a kind at a time for each person).
        var members = new List<(Pt P, string Relation)> { (main, "SELF") };
        foreach (var m in b.Members ?? new())
        {
            if (string.IsNullOrWhiteSpace(m.Uhid)) continue;
            var p = await PatientAsync(c, tx, m.Uhid, who, "members");
            if (members.Any(x => x.P.Id == p.Id)) continue;
            if (p.Deceased) throw Invalid("members", $"{p.Name} is recorded as deceased");
            var rel = (m.Relation ?? "OTHER").ToUpperInvariant();
            if (!RelationNames.ContainsKey(rel) || rel == "SELF") throw Invalid("members", $"Choose how {p.Name} is related");
            members.Add((p, rel));
        }
        if (members.Count > plan.MaxMembers) throw Invalid("members", $"{plan.Name} covers up to {plan.MaxMembers} {(plan.MaxMembers == 1 ? "person" : "people")}");
        var ids = members.Select(x => x.P.Id).ToArray();
        var clash = await c.QueryFirstOrDefaultAsync<(string No, string Name)>(@"SELECT TOP 1 e.EnrolmentNo, CONCAT(p.FirstName, ' ' + p.LastName)
              FROM hp.EnrolmentMember m JOIN hp.Enrolment e ON e.EnrolmentId = m.EnrolmentId JOIN pat.Patient p ON p.PatientId = m.PatientId
             WHERE m.PatientId IN @ids AND e.PlanId = @plan AND e.Status = 'ACTIVE' AND e.StartDate <= @end AND e.EndDate >= @start AND e.EnrolmentId <> ISNULL(@renewOf, 0)",
            new { ids, plan = plan.Id, start = start.ToDateTime(TimeOnly.MinValue), end = end.ToDateTime(TimeOnly.MinValue), renewOf }, tx);
        if (clash.No is not null) throw Invalid("members", $"{clash.Name} is already in this plan ({clash.No}) for these dates");

        string? mode = null, reference = null, receipt = null;
        if (plan.Fee > 0)
        {
            mode = (b.Mode ?? "").ToUpperInvariant();
            if (!PayModes.Contains(mode)) throw Invalid("mode", "Choose how the fee is paid");
            reference = Clean(b.Reference, 60);
            if (mode != "CASH" && reference is null) throw Invalid("reference", "Enter the card, UPI, cheque or bank transfer reference");
            receipt = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, main.FacilityId, "PLANFEE");
        }
        var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, main.FacilityId, "PLAN");
        var eid = await c.ExecuteScalarAsync<long>(@"INSERT hp.Enrolment (FacilityId, EnrolmentNo, PlanId, PatientId, StartDate, EndDate, Fee, ReceiptNo, PayMode, PayRef, RenewedFrom, CreatedBy)
            OUTPUT INSERTED.EnrolmentId VALUES (@f, @no, @plan, @pid, @start, @end, @fee, @receipt, @mode, @reference, @renewOf, @u)",
            new { f = main.FacilityId, no, plan = plan.Id, pid = main.Id, start = start.ToDateTime(TimeOnly.MinValue), end = end.ToDateTime(TimeOnly.MinValue), fee = plan.Fee, receipt, mode, reference, renewOf, u = who.Username }, tx);
        foreach (var m in members)
            await c.ExecuteAsync("INSERT hp.EnrolmentMember (EnrolmentId, PatientId, Relation) VALUES (@eid, @pid, @rel)", new { eid, pid = m.P.Id, rel = m.Relation }, tx);
        var credit = await c.ExecuteScalarAsync<decimal?>("SELECT SUM(Amount) FROM hp.PlanBenefit WHERE PlanId = @plan AND Kind = 'WALLET'", new { plan = plan.Id }, tx) ?? 0m;
        if (credit > 0)
            await c.ExecuteAsync("INSERT hp.Wallet (EnrolmentId, Kind, Amount, Remarks, DoneBy) VALUES (@eid, 'LOAD', @credit, @rem, @u)",
                new { eid, credit, rem = $"Credit with {plan.Name}", u = who.Username }, tx);
        await Audit(c, tx, "PlanEnrolment", no, "C", new { plan = plan.Code, uhid = main.Uhid, members = members.Select(m => m.P.Uhid), start, end, fee = plan.Fee, receipt, renewOf }, who.Username);
        await tx.CommitAsync();
        return new { id = eid, enrolmentNo = no, receiptNo = receipt, startDate = start, endDate = end };
    }

    public async Task CancelAsync(HrCaller who, long id, EnrolCancelInput b)
    {
        var why = Clean(b.Reason, 200);
        if (why is null || why.Length < 3) throw Invalid("reason", "Say why the plan is cancelled");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var e = await c.QuerySingleOrDefaultAsync<(long Id, string No, int FacilityId, long PatientId, decimal Fee, string Status)>(
            "SELECT EnrolmentId, EnrolmentNo, FacilityId, PatientId, Fee, Status FROM hp.Enrolment WITH (UPDLOCK) WHERE EnrolmentId = @id", new { id }, tx);
        if (e.Id == 0 || (!who.Admin && e.FacilityId != who.FacilityId)) throw new NotFound("Plan enrolment not found");
        if (e.Status != "ACTIVE") throw Invalid("id", "This plan is already cancelled");
        var refund = R2(b.RefundAmount ?? 0);
        if (refund < 0 || refund > e.Fee) throw Invalid("refundAmount", $"Up to the fee of ₹{e.Fee:0.00} can be given back");
        await c.ExecuteAsync("UPDATE hp.Enrolment SET Status = 'CANCELLED', CancelReason = @why, CancelledAt = SYSUTCDATETIME(), CancelledBy = @u WHERE EnrolmentId = @id",
            new { why, u = who.Username, id }, tx);
        var left = await WalletBalanceAsync(c, tx, id);
        if (left > 0)
            await c.ExecuteAsync("INSERT hp.Wallet (EnrolmentId, Kind, Amount, Remarks, DoneBy) VALUES (@id, 'LAPSE', -@left, N'Plan cancelled', @u)", new { id, left, u = who.Username }, tx);
        if (refund > 0)
        {
            var (limit, _, _) = await FrontMoneyService.TierAsync(c, tx, e.FacilityId, refund);
            await c.ExecuteAsync(@"INSERT bill.Refund (FacilityId, PatientId, Source, Amount, Reason, RuleLimit, RequestedBy)
                VALUES (@f, @p, 'PLAN', @refund, @reason, @limit, @u)",
                new { f = e.FacilityId, p = e.PatientId, refund, reason = $"Plan {e.No} cancelled: {why}", limit, u = who.Username }, tx);
        }
        await Audit(c, tx, "PlanEnrolment", e.No, "U", new { status = "CANCELLED", walletLapsed = left, refund }, who.Username, why);
        await tx.CommitAsync();
    }

    /* ================================================================ ledger */

    private const string EnrolSql = @"SELECT e.EnrolmentId AS id, e.EnrolmentNo AS enrolmentNo, e.PlanId AS planId, pl.Code AS planCode, pl.Name AS planName,
            p.Uhid AS uhid, CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName) AS name, p.Mobile AS mobile,
            e.StartDate AS startDate, e.EndDate AS endDate, e.Fee AS fee, e.ReceiptNo AS receiptNo, e.PayMode AS payMode, e.PayRef AS payRef,
            e.Status AS status, CASE WHEN e.Status = 'CANCELLED' THEN 'CANCELLED' WHEN e.EndDate < @today THEN 'EXPIRED' WHEN e.StartDate > @today THEN 'UPCOMING'
                 WHEN e.EndDate < DATEADD(day, 30, @today) THEN 'EXPIRING' ELSE 'ACTIVE' END AS state,
            e.CancelReason AS cancelReason, e.CancelledAt AS cancelledAt, e.CancelledBy AS cancelledBy, e.CreatedAt AS createdAt, e.CreatedBy AS createdBy,
            e.RenewedFrom AS renewedFrom, (SELECT TOP 1 r.EnrolmentNo FROM hp.Enrolment r WHERE r.RenewedFrom = e.EnrolmentId AND r.Status = 'ACTIVE') AS renewedBy,
            (SELECT COUNT(*) FROM hp.EnrolmentMember m WHERE m.EnrolmentId = e.EnrolmentId) AS memberCount,
            (SELECT ISNULL(SUM(w.Amount), 0) FROM hp.Wallet w WHERE w.EnrolmentId = e.EnrolmentId) AS wallet,
            (SELECT ISNULL(SUM(u.Amount), 0) FROM hp.Usage u WHERE u.EnrolmentId = e.EnrolmentId AND u.Status = 'OK') AS benefitGiven
          FROM hp.Enrolment e JOIN hp.HealthPlan pl ON pl.PlanId = e.PlanId JOIN pat.Patient p ON p.PatientId = e.PatientId";

    public async Task<object> EnrolmentsAsync(HrCaller who, string? q, int? planId, string? state)
    {
        await using var c = await _db.OpenAsync();
        var today = TodayIst.ToDateTime(TimeOnly.MinValue);
        q = Clean(q, 60);
        var rows = (await c.QueryAsync(@"SELECT TOP 500 * FROM (" + EnrolSql + @"
             WHERE e.FacilityId = @f AND (@planId IS NULL OR e.PlanId = @planId)
               AND (@q IS NULL OR e.EnrolmentNo LIKE '%' + @q + '%' OR EXISTS (SELECT 1 FROM hp.EnrolmentMember m JOIN pat.Patient mp ON mp.PatientId = m.PatientId
                    WHERE m.EnrolmentId = e.EnrolmentId AND (mp.Uhid = @q OR mp.Mobile = @q OR CONCAT(mp.FirstName, ' ' + mp.LastName) LIKE '%' + @q + '%')))) x
             WHERE (@state IS NULL OR @state = 'ALL' OR x.state = @state OR (@state = 'ACTIVE' AND x.state = 'EXPIRING'))
             ORDER BY x.createdAt DESC", new { f = who.FacilityId, planId, q, state = state?.ToUpperInvariant(), today })).ToList();
        var counts = await c.QuerySingleAsync(@"SELECT
                SUM(CASE WHEN Status = 'ACTIVE' AND StartDate <= @today AND EndDate >= @today THEN 1 ELSE 0 END) AS active,
                SUM(CASE WHEN Status = 'ACTIVE' AND EndDate >= @today AND EndDate < DATEADD(day, 30, @today) THEN 1 ELSE 0 END) AS expiring,
                SUM(CASE WHEN Status = 'ACTIVE' AND EndDate < @today THEN 1 ELSE 0 END) AS expired,
                (SELECT COUNT(*) FROM hp.EnrolmentMember m JOIN hp.Enrolment x ON x.EnrolmentId = m.EnrolmentId WHERE x.FacilityId = @f AND x.Status = 'ACTIVE' AND x.StartDate <= @today AND x.EndDate >= @today) AS members
              FROM hp.Enrolment WHERE FacilityId = @f", new { f = who.FacilityId, today });
        return new { items = rows, counts };
    }

    public async Task<object> EnrolmentAsync(HrCaller who, long id)
    {
        await using var c = await _db.OpenAsync();
        var today = TodayIst.ToDateTime(TimeOnly.MinValue);
        var e = await c.QuerySingleOrDefaultAsync(EnrolSql + " WHERE e.EnrolmentId = @id AND (e.FacilityId = @f OR @admin = 1)", new { id, f = who.FacilityId, admin = who.Admin, today })
                ?? throw new NotFound("Plan enrolment not found");
        var members = await c.QueryAsync(@"SELECT p.Uhid AS uhid, CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName) AS name, p.GenderCode AS gender, p.DateOfBirth AS dob,
                m.Relation AS relation, (SELECT ISNULL(SUM(u.Amount), 0) FROM hp.Usage u WHERE u.EnrolmentId = m.EnrolmentId AND u.PatientId = m.PatientId AND u.Status = 'OK') AS benefitGiven
              FROM hp.EnrolmentMember m JOIN pat.Patient p ON p.PatientId = m.PatientId WHERE m.EnrolmentId = @id ORDER BY CASE m.Relation WHEN 'SELF' THEN 0 ELSE 1 END, p.FirstName", new { id });
        var benefits = await BenefitsLeftAsync(c, null, id);
        var usage = await c.QueryAsync(@"SELECT u.UsageId AS id, u.At AS at, b.BillNo AS billNo, u.BillId AS billId, p.Uhid AS uhid, CONCAT(p.FirstName, ' ' + p.LastName) AS name,
                u.ServiceName AS serviceName, u.Qty AS qty, u.Amount AS amount, pb.Kind AS kind, pb.Pct AS pct, u.Status AS status, u.DoneBy AS [by]
              FROM hp.Usage u JOIN bill.Bill b ON b.BillId = u.BillId JOIN pat.Patient p ON p.PatientId = u.PatientId JOIN hp.PlanBenefit pb ON pb.BenefitId = u.BenefitId
             WHERE u.EnrolmentId = @id ORDER BY u.At DESC, u.UsageId DESC", new { id });
        var wallet = await c.QueryAsync(@"SELECT w.WalletId AS id, w.At AS at, w.Kind AS kind, w.Amount AS amount, b.BillNo AS billNo, w.Remarks AS remarks, w.DoneBy AS [by],
                p.Uhid AS uhid, CONCAT(p.FirstName, ' ' + p.LastName) AS name
              FROM hp.Wallet w LEFT JOIN bill.Bill b ON b.BillId = w.BillId LEFT JOIN pat.Patient p ON p.PatientId = w.PatientId
             WHERE w.EnrolmentId = @id ORDER BY w.At DESC, w.WalletId DESC", new { id });
        return new { enrolment = e, members, benefits, usage, wallet };
    }

    /// <summary>Each benefit of an enrolment with what is used and left (free services).</summary>
    private static async Task<List<BenefitLeft>> BenefitsLeftAsync(SqlConnection c, IDbTransaction? tx, long enrolmentId) =>
        (await c.QueryAsync<BenefitLeft>(@"SELECT b.BenefitId AS Id, b.Kind, b.GroupCode, g.Name AS GroupName, b.ServiceId, s.Name AS ServiceName, b.Pct, b.Quantity, b.Amount,
                ISNULL((SELECT SUM(u.Qty) FROM hp.Usage u WHERE u.EnrolmentId = e.EnrolmentId AND u.BenefitId = b.BenefitId AND u.Status = 'OK'), 0) AS UsedQty,
                ISNULL((SELECT SUM(u.Amount) FROM hp.Usage u WHERE u.EnrolmentId = e.EnrolmentId AND u.BenefitId = b.BenefitId AND u.Status = 'OK'), 0) AS UsedAmount
              FROM hp.Enrolment e JOIN hp.PlanBenefit b ON b.PlanId = e.PlanId LEFT JOIN bill.Service s ON s.ServiceId = b.ServiceId
              LEFT JOIN core.LookupValue g ON g.TypeCode = 'SERVICE_GROUP' AND g.Code = b.GroupCode
             WHERE e.EnrolmentId = @enrolmentId ORDER BY b.SortOrder, b.BenefitId", new { enrolmentId }, tx)).ToList();

    public sealed class BenefitLeft
    {
        public int Id { get; set; } public string Kind { get; set; } = ""; public string? GroupCode { get; set; } public string? GroupName { get; set; }
        public int? ServiceId { get; set; } public string? ServiceName { get; set; } public decimal? Pct { get; set; } public short? Quantity { get; set; } public decimal? Amount { get; set; }
        public int UsedQty { get; set; } public decimal UsedAmount { get; set; }
        public int? LeftQty => Kind == "FREE" ? Math.Max(0, (Quantity ?? 0) - UsedQty) : null;
        public string Scope => ServiceName ?? (GroupName ?? GroupCode) ?? "All services";
    }

    /// <summary>Money in and benefits out over a period, by plan.</summary>
    public async Task<object> SummaryAsync(HrCaller who, DateOnly? from, DateOnly? to)
    {
        var t = to ?? TodayIst; var f = from ?? new DateOnly(t.Year, t.Month, 1);
        if (f > t) (f, t) = (t, f);
        await using var c = await _db.OpenAsync();
        var a = f.ToDateTime(TimeOnly.MinValue).AddMinutes(-330); var z = t.AddDays(1).ToDateTime(TimeOnly.MinValue).AddMinutes(-330);
        var rows = await c.QueryAsync(@"SELECT pl.PlanId AS planId, pl.Name AS planName,
                (SELECT COUNT(*) FROM hp.Enrolment e WHERE e.PlanId = pl.PlanId AND e.CreatedAt >= @a AND e.CreatedAt < @z) AS enrolled,
                (SELECT ISNULL(SUM(e.Fee), 0) FROM hp.Enrolment e WHERE e.PlanId = pl.PlanId AND e.CreatedAt >= @a AND e.CreatedAt < @z) AS fees,
                (SELECT ISNULL(SUM(r.Amount), 0) FROM bill.Refund r WHERE r.Source = 'PLAN' AND r.Status = 'PAID' AND r.PaidAt >= @a AND r.PaidAt < @z
                    AND r.Reason LIKE 'Plan HP/%' AND EXISTS (SELECT 1 FROM hp.Enrolment e WHERE e.PlanId = pl.PlanId AND r.Reason LIKE 'Plan ' + e.EnrolmentNo + ' %')) AS feesBack,
                (SELECT ISNULL(SUM(u.Amount), 0) FROM hp.Usage u JOIN hp.PlanBenefit b ON b.BenefitId = u.BenefitId WHERE b.PlanId = pl.PlanId AND b.Kind = 'DISCOUNT' AND u.Status = 'OK' AND u.At >= @a AND u.At < @z) AS discount,
                (SELECT ISNULL(SUM(u.Amount), 0) FROM hp.Usage u JOIN hp.PlanBenefit b ON b.BenefitId = u.BenefitId WHERE b.PlanId = pl.PlanId AND b.Kind = 'FREE' AND u.Status = 'OK' AND u.At >= @a AND u.At < @z) AS free,
                (SELECT ISNULL(-SUM(w.Amount), 0) FROM hp.Wallet w JOIN hp.Enrolment e ON e.EnrolmentId = w.EnrolmentId WHERE e.PlanId = pl.PlanId AND w.Kind IN ('USE', 'RETURN') AND w.At >= @a AND w.At < @z) AS walletUsed
              FROM hp.HealthPlan pl WHERE pl.FacilityId = @fac ORDER BY pl.Name", new { a, z, fac = who.FacilityId });
        return new { from = f, to = t, rows };
    }

    /* ================================================================ for one patient: plans in force, and the wallet */

    /// <summary>Plans that cover the patient today (as main member or family), with what is left.</summary>
    public async Task<object> ForPatientAsync(HrCaller who, string? uhid)
    {
        await using var c = await _db.OpenAsync();
        var p = await PatientAsync(c, null, uhid, who);
        return new { patient = new { p.Uhid, p.Name }, plans = await PlansInForceAsync(c, p.Id) };
    }

    private static async Task<List<object>> PlansInForceAsync(SqlConnection c, long patientId)
    {
        var today = TodayIst.ToDateTime(TimeOnly.MinValue);
        var list = (await c.QueryAsync(EnrolSql + @" WHERE e.Status = 'ACTIVE' AND e.StartDate <= @today AND e.EndDate >= @today
                AND EXISTS (SELECT 1 FROM hp.EnrolmentMember m WHERE m.EnrolmentId = e.EnrolmentId AND m.PatientId = @patientId) ORDER BY e.EndDate", new { patientId, today })).ToList();
        var result = new List<object>();
        foreach (var e in list)
            result.Add(new { enrolment = e, benefits = await BenefitsLeftAsync(c, null, (long)e.id),
                relation = await c.ExecuteScalarAsync<string>("SELECT Relation FROM hp.EnrolmentMember WHERE EnrolmentId = @id AND PatientId = @patientId", new { id = (long)e.id, patientId }) });
        return result;
    }

    public async Task<object> WalletAsync(HrCaller who, string? uhid)
    {
        await using var c = await _db.OpenAsync();
        var p = await PatientAsync(c, null, uhid, who);
        var advance = await c.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(Amount), 0) FROM bill.Advance WHERE PatientId = @pid AND Status = 'OK'", new { pid = p.Id });
        var held = await c.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(Amount), 0) FROM bill.Refund WHERE PatientId = @pid AND Source = 'ADVANCE' AND Status IN ('PENDING', 'APPROVED')", new { pid = p.Id });
        var plans = await PlansInForceAsync(c, p.Id);
        var ledger = await c.QueryAsync(@"SELECT * FROM (
                SELECT 'ADVANCE' AS pot, a.At AS at, a.Kind AS kind, a.Amount AS amount, a.DocNo AS docNo, a.Mode AS mode, a.Remarks AS remarks, a.DoneBy AS [by], a.Status AS status, NULL AS planNo
                  FROM bill.Advance a WHERE a.PatientId = @pid
                UNION ALL
                SELECT 'PLAN', w.At, w.Kind, w.Amount, b.BillNo, NULL, w.Remarks, w.DoneBy, 'OK', e.EnrolmentNo
                  FROM hp.Wallet w JOIN hp.Enrolment e ON e.EnrolmentId = w.EnrolmentId LEFT JOIN bill.Bill b ON b.BillId = w.BillId
                 WHERE EXISTS (SELECT 1 FROM hp.EnrolmentMember m WHERE m.EnrolmentId = e.EnrolmentId AND m.PatientId = @pid)) x
              ORDER BY x.at DESC", new { pid = p.Id });
        var dueBills = await c.QueryAsync(@"SELECT BillId AS id, BillNo AS billNo, BillDate AS billDate, NetAmount AS netAmount, PaidAmount AS paidAmount, DueAmount AS dueAmount
              FROM bill.Bill WHERE PatientId = @pid AND Status = 'FINAL' AND BillKind = 'OP' AND DueAmount > 0 ORDER BY BillDate", new { pid = p.Id });
        return new { patient = new { p.Uhid, p.Name, p.Mobile }, advance = new { balance = advance, held, available = advance - held }, plans, ledger, dueBills };
    }

    /// <summary>Pays part or all of an OP bill's due from a plan wallet (a payment of mode WALLET).</summary>
    public async Task<object> PayFromWalletAsync(HrCaller who, WalletPayInput b)
    {
        var amount = R2(b.Amount);
        if (amount <= 0) throw Invalid("amount", "Enter the amount to pay from the wallet");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var p = await PatientAsync(c, tx, b.Uhid, who);
        var e = await InForceAsync(c, tx, b.EnrolmentId, p.Id, "enrolmentId");
        var bill = await c.QuerySingleOrDefaultAsync<(long Id, string BillNo, long PatientId, string Status, string Kind, decimal Due, int FacilityId)>(
            "SELECT BillId, BillNo, PatientId, Status, BillKind, DueAmount, FacilityId FROM bill.Bill WITH (UPDLOCK) WHERE BillId = @id", new { id = b.BillId }, tx);
        if (bill.Id == 0 || bill.PatientId != p.Id) throw Invalid("billId", "Choose a bill of this patient");
        if (bill.Status != "FINAL" || bill.Kind != "OP") throw Invalid("billId", "Only a standing OP bill can be paid from the wallet");
        if (amount > bill.Due) throw Invalid("amount", $"Only ₹{bill.Due:0.00} is due on {bill.BillNo}");
        var left = await WalletBalanceAsync(c, tx, e.Id);
        if (amount > left) throw Invalid("amount", $"The plan wallet has ₹{left:0.00}");
        var rct = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, bill.FacilityId, "RECEIPT");
        await c.ExecuteAsync(@"INSERT bill.Payment (BillId, ReceiptNo, Mode, Amount, Reference, ReceivedBy) VALUES (@bill, @rct, 'WALLET', @amount, @ref, @u);
            UPDATE bill.Bill SET PaidAmount = PaidAmount + @amount, DueAmount = DueAmount - @amount WHERE BillId = @bill;
            INSERT hp.Wallet (EnrolmentId, Kind, Amount, BillId, PatientId, Remarks, DoneBy) VALUES (@eid, 'USE', -@amount, @bill, @pid, @rct, @u);",
            new { bill = bill.Id, rct, amount, @ref = e.No, u = who.Username, eid = e.Id, pid = p.Id }, tx);
        await Audit(c, tx, "PlanWallet", e.No, "U", new { bill = bill.BillNo, amount, receipt = rct }, who.Username);
        await tx.CommitAsync();
        return new { receiptNo = rct, walletLeft = left - amount };
    }

    /* ================================================================ used by OP billing */

    public static Task<decimal> WalletBalanceAsync(SqlConnection c, IDbTransaction? tx, long enrolmentId) =>
        c.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(Amount), 0) FROM hp.Wallet WHERE EnrolmentId = @enrolmentId", new { enrolmentId }, tx);

    internal sealed record InForce(long Id, string No, string PlanName);

    /// <summary>The enrolment, locked, if it covers the patient today.</summary>
    private static async Task<InForce> InForceAsync(SqlConnection c, IDbTransaction? tx, long enrolmentId, long patientId, string field)
    {
        var e = await c.QuerySingleOrDefaultAsync<(long Id, string No, string PlanName, string Status, DateTime Start, DateTime End)>(
            @"SELECT e.EnrolmentId, e.EnrolmentNo, p.Name, e.Status, CAST(e.StartDate AS datetime2), CAST(e.EndDate AS datetime2)
                FROM hp.Enrolment e " + (tx is null ? "" : "WITH (UPDLOCK) ") + "JOIN hp.HealthPlan p ON p.PlanId = e.PlanId WHERE e.EnrolmentId = @enrolmentId", new { enrolmentId }, tx);
        if (e.Id == 0) throw Invalid(field, "Choose the health plan");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hp.EnrolmentMember WHERE EnrolmentId = @enrolmentId AND PatientId = @patientId", new { enrolmentId, patientId }, tx) == 0)
            throw Invalid(field, $"The patient is not a member of plan {e.No}");
        var today = TodayIst;
        if (e.Status != "ACTIVE" || DateOnly.FromDateTime(e.Start) > today || DateOnly.FromDateTime(e.End) < today)
            throw Invalid(field, $"Plan {e.No} is not in force today");
        return new InForce(e.Id, e.No, e.PlanName);
    }

    public sealed class Applied
    {
        public long EnrolmentId { get; set; } public string EnrolmentNo { get; set; } = ""; public string PlanName { get; set; } = "";
        public List<decimal> LineAmounts { get; set; } = new();
        public List<(int BenefitId, int Line, int Qty, decimal Amount)> Usage { get; set; } = new();
        public decimal Total => LineAmounts.Sum();
        public decimal WalletBalance { get; set; }
    }

    /// <summary>
    /// The money off each line of a priced bill under the plan: free services first (from what is left of the
    /// plan's count, for the whole family), then the best matching discount on the rest of the line.
    /// The enrolment row is locked when inside a transaction, so two bills cannot use the same free service.
    /// </summary>
    public static async Task<Applied> ApplyAsync(SqlConnection c, IDbTransaction? tx, long patientId, long enrolmentId, Quote q)
    {
        var e = await InForceAsync(c, tx, enrolmentId, patientId, "planEnrolmentId");
        var benefits = await BenefitsLeftAsync(c, tx, enrolmentId);
        var left = benefits.Where(b => b.Kind == "FREE").ToDictionary(b => b.Id, b => b.LeftQty ?? 0);
        var r = new Applied { EnrolmentId = e.Id, EnrolmentNo = e.No, PlanName = e.PlanName, WalletBalance = await WalletBalanceAsync(c, tx, enrolmentId) };
        static int Fit(BenefitLeft b, QuoteLine l) =>
            b.ServiceId is { } s ? (s == l.ServiceId ? 2 : -1) : b.GroupCode is { } g ? (string.Equals(g, l.GroupCode, StringComparison.OrdinalIgnoreCase) ? 1 : -1) : 0;
        for (var i = 0; i < q.Lines.Count; i++)
        {
            var l = q.Lines[i];
            decimal amt = 0;
            if (l.GrossAmount > 0 && l.Qty > 0)
            {
                var freeQty = 0;
                foreach (var b in benefits.Where(b => b.Kind == "FREE" && Fit(b, l) >= 0).OrderByDescending(b => Fit(b, l)))
                {
                    var take = Math.Min(l.Qty - freeQty, left[b.Id]);
                    if (take <= 0) continue;
                    var a = take == l.Qty - freeQty ? l.GrossAmount - amt : R2(l.GrossAmount * take / l.Qty);
                    r.Usage.Add((b.Id, i, take, a));
                    left[b.Id] -= take; freeQty += take; amt += a;
                    if (freeQty >= l.Qty) break;
                }
                var rest = l.GrossAmount - amt;
                var disc = benefits.Where(b => b.Kind == "DISCOUNT" && Fit(b, l) >= 0).OrderByDescending(b => b.Pct).ThenByDescending(b => Fit(b, l)).FirstOrDefault();
                if (rest > 0 && disc is not null)
                {
                    var a = Math.Min(rest, R2(rest * (disc.Pct ?? 0) / 100));
                    if (a > 0) { r.Usage.Add((disc.Id, i, l.Qty - freeQty, a)); amt += a; }
                }
            }
            r.LineAmounts.Add(amt);
        }
        return r;
    }

    /// <summary>After the bill is saved: the ledger rows, and the wallet payment if any.</summary>
    public static async Task RecordAsync(SqlConnection c, IDbTransaction tx, Applied plan, long billId, long patientId, List<QuoteLine> lines, decimal walletAmount, string? receiptNo, string by)
    {
        foreach (var u in plan.Usage)
            await c.ExecuteAsync(@"INSERT hp.Usage (EnrolmentId, BenefitId, PatientId, BillId, ServiceId, ServiceName, Qty, Amount, DoneBy)
                VALUES (@e, @b, @p, @billId, @s, @n, @qty, @a, @by)",
                new { e = plan.EnrolmentId, b = u.BenefitId, p = patientId, billId, s = lines[u.Line].ServiceId, n = lines[u.Line].ServiceName, qty = (short)u.Qty, a = u.Amount, by }, tx);
        if (walletAmount > 0)
            await c.ExecuteAsync(@"INSERT bill.Payment (BillId, ReceiptNo, Mode, Amount, Reference, ReceivedBy) VALUES (@billId, @receiptNo, 'WALLET', @walletAmount, @no, @by);
                INSERT hp.Wallet (EnrolmentId, Kind, Amount, BillId, PatientId, Remarks, DoneBy) VALUES (@e, 'USE', -@walletAmount, @billId, @p, @receiptNo, @by);",
                new { billId, receiptNo, walletAmount, no = plan.EnrolmentNo, by, e = plan.EnrolmentId, p = patientId }, tx);
    }

    /// <summary>Called when an OP bill is cancelled: plan benefits on it are given back, and wallet money returns to the wallet.</summary>
    public static async Task AfterBillCancelAsync(SqlConnection c, IDbTransaction tx, long billId, string by)
    {
        await c.ExecuteAsync("UPDATE hp.Usage SET Status = 'REVERSED' WHERE BillId = @billId AND Status = 'OK'", new { billId }, tx);
        var uses = (await c.QueryAsync<(long EnrolmentId, decimal Amount, long? PatientId)>(
            "SELECT EnrolmentId, -SUM(Amount), MAX(PatientId) FROM hp.Wallet WHERE BillId = @billId GROUP BY EnrolmentId HAVING SUM(Amount) < 0", new { billId }, tx)).ToList();
        foreach (var u in uses)
            await c.ExecuteAsync("INSERT hp.Wallet (EnrolmentId, Kind, Amount, BillId, PatientId, Remarks, DoneBy) VALUES (@e, 'RETURN', @a, @billId, @p, N'Bill cancelled', @by)",
                new { e = u.EnrolmentId, a = u.Amount, billId, p = u.PatientId, by }, tx);
    }
}
