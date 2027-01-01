using System.Data;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Hr;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Crm;

/* ---------------------------------------------------------------- inputs (change 108) */
public sealed record ReferrerInput(string? Kind, string? Name, string? Speciality, string? Qualification, string? RegNo, string? Organisation, string? Mobile, string? Phone,
    string? Email, string? Address, string? City, string? Area, string? Category, int? OwnerUserId, int? VisitEveryDays, decimal? OpPct, decimal? IpPct, decimal? PhPct,
    int? PayoutDays, decimal? TdsPct, string? Pan, string? Notes, bool? Active);
public sealed record FieldVisitInput(DateOnly? VisitDate, int? ReferrerId, string? PlaceName, string? Purpose, string? Status, string? MetWith, string? Outcome,
    DateOnly? NextVisit, decimal? Lat, decimal? Lng, int? UserId);
public sealed record CrmTaskInput(string? Title, string? Detail, DateOnly? DueDate, string? Priority, List<int>? AssigneeIds, int? ReferrerId, long? LeadId);
public sealed record CrmTaskDoneInput(string? Note);
public sealed record TargetRowInput(int UserId, int? Visits, int? Leads, int? Referrals, decimal? Revenue);
public sealed record TargetsInput(DateOnly? Month, List<TargetRowInput>? Rows);
public sealed record PayoutInput(int? ReferrerId, DateOnly? From, DateOnly? To);
public sealed record PayoutPayInput(string? Mode, string? Reference);
public sealed record PayoutCancelInput(string? Reason);

/// <summary>
/// CRM part 2 (change 108): referrers (doctors, hospitals, clinics, agents, corporates), referral tracking from the patient's
/// registration, field visits (DCR), tasks (MDL), monthly targets, and referral payout statements.
/// A bill counts for a referrer when the patient's first referral on the list names them and the bill is within the referrer's
/// payout days from the day the referral was noted.
/// </summary>
public sealed partial class CrmService
{
    private static readonly Dictionary<string, string> ReferrerKinds = new()
    { ["DOCTOR"] = "Doctor", ["HOSPITAL"] = "Hospital", ["CLINIC"] = "Clinic or nursing home", ["AGENT"] = "Agent or facilitator", ["CORPORATE"] = "Corporate", ["OTHER"] = "Other" };
    private static readonly Dictionary<string, string> VisitPurposes = new()
    { ["INTRO"] = "Introduction", ["FOLLOWUP"] = "Follow-up", ["RELATION"] = "Relationship visit", ["CAMP"] = "Camp planning", ["ISSUE"] = "Complaint or issue", ["COLLECT"] = "Collect a referral", ["OTHER"] = "Other" };
    private static decimal R2(decimal x) => Math.Round(x, 2, MidpointRounding.AwayFromZero);
    [GeneratedRegex("^[A-Z]{5}[0-9]{4}[A-Z]$")] private static partial Regex PanRx();

    /// <summary>Bills that count for referrers: the patient's first listed referral to a referrer, within its payout days.</summary>
    private const string RefBills = @"WITH ref AS (
            SELECT pr.PatientId, pr.ReferrerId, pr.ReferredAt, ROW_NUMBER() OVER (PARTITION BY pr.PatientId ORDER BY pr.SortOrder) AS rn
              FROM pat.PatientReferral pr WHERE pr.ReferrerId IS NOT NULL),
          rb AS (
            SELECT b.BillId, b.BillNo, b.BillKind, b.BillDate, b.NetAmount, b.PatientId, r.ReferrerId, r.ReferredAt, x.OpPct, x.IpPct, x.PhPct, x.OwnerUserId
              FROM bill.Bill b JOIN ref r ON r.PatientId = b.PatientId AND r.rn = 1 JOIN crm.Referrer x ON x.ReferrerId = r.ReferrerId
             WHERE b.FacilityId = @f AND b.Status = 'FINAL' AND b.BillDate >= r.ReferredAt AND b.BillDate < DATEADD(day, x.PayoutDays, r.ReferredAt)
               AND b.BillDate >= @fromUtc AND b.BillDate < @toUtc)";
    private static DynamicParameters Range(int f, DateOnly from, DateOnly to, object? more = null)
    {
        var p = new DynamicParameters(more);
        p.Add("f", f); p.Add("fromUtc", D(from).AddMinutes(-330)); p.Add("toUtc", D(to.AddDays(1)).AddMinutes(-330));
        p.Add("fromD", D(from)); p.Add("toD", D(to)); p.Add("today", D(TodayIst));
        return p;
    }

    /* ================================================================ referrers */

    public async Task<object> ReferrersAsync(HrCaller who, string? q, string? kind, string? owner, bool all)
    {
        await using var c = await _db.OpenAsync();
        var me = await MyUserId(c, null, who.Username);
        var where = new List<string> { "x.FacilityId = @f" };
        if (!all) where.Add("x.IsActive = 1");
        q = Clean(q, 60);
        if (q is not null) where.Add("(x.Name LIKE @like OR x.Code LIKE @like OR x.Organisation LIKE @like OR x.Mobile LIKE @like OR x.City LIKE @like OR x.Area LIKE @like OR x.Speciality LIKE @like)");
        if (Clean(kind, 10) is { } k) { kind = k.ToUpperInvariant(); where.Add("x.Kind = @kind"); }
        int? oid = owner == "me" ? me ?? -1 : int.TryParse(owner, out var o) ? o : null;
        if (oid is not null) where.Add("x.OwnerUserId = @oid");
        else if (owner == "none") where.Add("x.OwnerUserId IS NULL");
        var p = Range(who.FacilityId, TodayIst.AddDays(-89), TodayIst, new { like = "%" + q + "%", kind, oid });
        var rows = await c.QueryAsync(RefBills + @"
            SELECT TOP 1000 x.ReferrerId AS id, x.Code AS code, x.Kind AS kind, x.Name AS name, x.Speciality AS speciality, x.Organisation AS organisation, x.Mobile AS mobile,
                x.City AS city, x.Area AS area, x.Category AS category, x.OwnerUserId AS ownerUserId, u.DisplayName AS ownerName, x.VisitEveryDays AS visitEveryDays,
                x.OpPct AS opPct, x.IpPct AS ipPct, x.PhPct AS phPct, x.IsActive AS active,
                (SELECT COUNT(*) FROM pat.PatientReferral pr WHERE pr.ReferrerId = x.ReferrerId AND pr.ReferredAt >= @fromUtc) AS patients90,
                (SELECT COUNT(*) FROM pat.PatientReferral pr WHERE pr.ReferrerId = x.ReferrerId) AS patientsAll,
                ISNULL((SELECT SUM(rb.NetAmount) FROM rb WHERE rb.ReferrerId = x.ReferrerId), 0) AS revenue90,
                (SELECT MAX(v.VisitDate) FROM crm.FieldVisit v WHERE v.ReferrerId = x.ReferrerId AND v.Status = 'DONE') AS lastVisit,
                (SELECT MIN(v.VisitDate) FROM crm.FieldVisit v WHERE v.ReferrerId = x.ReferrerId AND v.Status = 'PLANNED' AND v.VisitDate >= @today) AS nextVisit
              FROM crm.Referrer x LEFT JOIN sec.AppUser u ON u.UserId = x.OwnerUserId
             WHERE " + string.Join(" AND ", where) + " ORDER BY x.IsActive DESC, x.Category, x.Name", p);
        return rows;
    }

    /// <summary>Short list for the registration screen and lead form.</summary>
    public async Task<object> PickReferrersAsync(HrCaller who, string? q)
    {
        await using var c = await _db.OpenAsync();
        q = Clean(q, 60);
        return await c.QueryAsync(@"SELECT TOP 30 ReferrerId AS id, Code AS code, Kind AS kind, Name AS name, Organisation AS organisation, City AS city, Mobile AS mobile, Speciality AS speciality
              FROM crm.Referrer WHERE FacilityId = @f AND IsActive = 1 AND (@q IS NULL OR Name LIKE @like OR Code LIKE @like OR Organisation LIKE @like OR Mobile LIKE @like OR City LIKE @like)
              ORDER BY Category, Name", new { f = who.FacilityId, q, like = "%" + q + "%" });
    }

    public async Task<object> ReferrerAsync(HrCaller who, int id)
    {
        await using var c = await _db.OpenAsync();
        var x = await c.QuerySingleOrDefaultAsync(@"SELECT x.ReferrerId AS id, x.Code AS code, x.Kind AS kind, x.Name AS name, x.Speciality AS speciality, x.Qualification AS qualification,
                x.RegNo AS regNo, x.Organisation AS organisation, x.Mobile AS mobile, x.Phone AS phone, x.Email AS email, x.Address AS address, x.City AS city, x.Area AS area,
                x.Category AS category, x.OwnerUserId AS ownerUserId, u.DisplayName AS ownerName, x.VisitEveryDays AS visitEveryDays, x.OpPct AS opPct, x.IpPct AS ipPct, x.PhPct AS phPct,
                x.PayoutDays AS payoutDays, x.TdsPct AS tdsPct, x.Pan AS pan, x.Notes AS notes, x.IsActive AS active, x.CreatedAt AS createdAt
              FROM crm.Referrer x LEFT JOIN sec.AppUser u ON u.UserId = x.OwnerUserId WHERE x.ReferrerId = @id AND x.FacilityId = @f", new { id, f = who.FacilityId })
            ?? throw new NotFound("No such referrer");
        var p = Range(who.FacilityId, TodayIst.AddDays(-365), TodayIst, new { id });
        var patients = await c.QueryAsync(RefBills + @"
            SELECT TOP 200 pt.Uhid AS uhid, CONCAT(pt.FirstName, ' ' + pt.MiddleName, ' ' + pt.LastName) AS name, pr.ReferredAt AS referredAt,
                ISNULL((SELECT SUM(rb.NetAmount) FROM rb WHERE rb.PatientId = pr.PatientId AND rb.ReferrerId = @id AND rb.BillKind = 'OP'), 0) AS op,
                ISNULL((SELECT SUM(rb.NetAmount) FROM rb WHERE rb.PatientId = pr.PatientId AND rb.ReferrerId = @id AND rb.BillKind = 'IP'), 0) AS ip,
                ISNULL((SELECT SUM(rb.NetAmount) FROM rb WHERE rb.PatientId = pr.PatientId AND rb.ReferrerId = @id AND rb.BillKind = 'PH'), 0) AS ph,
                CAST(CASE WHEN EXISTS (SELECT 1 FROM ipd.Admission a WHERE a.PatientId = pr.PatientId AND a.AdmittedAt >= pr.ReferredAt AND a.Status <> 'CANCELLED') THEN 1 ELSE 0 END AS bit) AS admitted
              FROM pat.PatientReferral pr JOIN pat.Patient pt ON pt.PatientId = pr.PatientId
             WHERE pr.ReferrerId = @id ORDER BY pr.ReferredAt DESC", p);
        var visits = await c.QueryAsync(@"SELECT TOP 50 v.VisitId AS id, v.VisitDate AS visitDate, v.Purpose AS purpose, v.Status AS status, v.MetWith AS metWith, v.Outcome AS outcome,
                v.NextVisit AS nextVisit, u.DisplayName AS byName FROM crm.FieldVisit v JOIN sec.AppUser u ON u.UserId = v.UserId WHERE v.ReferrerId = @id ORDER BY v.VisitDate DESC, v.VisitId DESC", new { id });
        var payouts = await c.QueryAsync(@"SELECT PayoutId AS id, PayoutNo AS no, FromDate AS fromDate, ToDate AS toDate, Gross AS gross, Net AS net, Status AS status, PaidAt AS paidAt
              FROM crm.Payout WHERE ReferrerId = @id ORDER BY PayoutId DESC", new { id });
        var leads = await c.QueryAsync(@"SELECT TOP 50 LeadId AS id, LeadNo AS leadNo, Name AS name, Stage AS stage, CreatedAt AS createdAt FROM crm.Lead WHERE ReferrerId = @id ORDER BY LeadId DESC", new { id });
        return new { referrer = x, patients, visits, payouts, leads, purposes = VisitPurposes.Select(k => new { code = k.Key, name = k.Value }) };
    }

    public async Task<object> SaveReferrerAsync(HrCaller who, int? id, ReferrerInput b)
    {
        var errors = new Dictionary<string, string[]>();
        var kind = (Clean(b.Kind, 10) ?? "").ToUpperInvariant();
        if (!ReferrerKinds.ContainsKey(kind)) errors["kind"] = new[] { "Choose doctor, hospital, clinic, agent, corporate or other" };
        var name = Clean(b.Name, 120);
        if (name is null || name.Length < 2) errors["name"] = new[] { "Enter the name" };
        var mobile = Clean(b.Mobile, 15) is { } m0 ? Regex.Replace(m0, @"[\s-]", "") : null;
        if (mobile is not null && mobile.StartsWith("+91")) mobile = mobile[3..];
        if (mobile is not null && !MobileRx().IsMatch(mobile)) errors["mobile"] = new[] { "Enter a 10-digit mobile number" };
        var email = Clean(b.Email, 120);
        if (email is not null && !EmailRx().IsMatch(email)) errors["email"] = new[] { "Enter a valid e-mail address" };
        var cat = (Clean(b.Category, 1) ?? "B").ToUpperInvariant();
        if (cat is not ("A" or "B" or "C")) errors["category"] = new[] { "Category is A, B or C" };
        if (b.VisitEveryDays is < 1 or > 365) errors["visitEveryDays"] = new[] { "Visit every 1 to 365 days" };
        var pan = Clean(b.Pan, 10)?.ToUpperInvariant();
        if (pan is not null && !PanRx().IsMatch(pan)) errors["pan"] = new[] { "Enter a valid PAN, e.g. ABCDE1234F" };
        foreach (var (k, v) in new[] { ("opPct", b.OpPct), ("ipPct", b.IpPct), ("phPct", b.PhPct) })
            if (v is < 0 or > 50) errors[k] = new[] { "Payout is 0% to 50%" };
        if (b.TdsPct is < 0 or > 40) errors["tdsPct"] = new[] { "TDS is 0% to 40%" };
        if (b.PayoutDays is < 1 or > 3650) errors["payoutDays"] = new[] { "Counted for 1 to 3650 days from the referral" };
        if (errors.Count > 0) throw new ValidationFailed(errors);
        var payTerms = who.Can("crm.manage") || who.Can("crm.payout");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await CheckUser(c, tx, b.OwnerUserId, "ownerUserId");
        var v0 = new
        {
            kind, name, sp = Clean(b.Speciality, 100), q = Clean(b.Qualification, 100), reg = Clean(b.RegNo, 40), org = Clean(b.Organisation, 150), mobile, phone = Clean(b.Phone, 20),
            email, addr = Clean(b.Address, 250), city = Clean(b.City, 60), area = Clean(b.Area, 60), cat, owner = b.OwnerUserId, every = b.VisitEveryDays, pan, notes = Clean(b.Notes, 1000),
            active = b.Active ?? true
        };
        int rid;
        if (id is null)
        {
            var dup = await c.QueryFirstOrDefaultAsync<string?>("SELECT TOP 1 Code FROM crm.Referrer WHERE FacilityId = @f AND Name = @name AND ISNULL(Mobile, '') = ISNULL(@mobile, '')",
                new { f = who.FacilityId, name, mobile }, tx);
            if (dup is not null) throw new OpdConflict($"{name} is already on the list as {dup}.");
            var n = await c.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(TRY_CAST(SUBSTRING(Code, 4, 10) AS int)), 0) + 1 FROM crm.Referrer WITH (UPDLOCK, HOLDLOCK) WHERE FacilityId = @f AND Code LIKE 'REF%'",
                new { f = who.FacilityId }, tx);
            rid = await c.ExecuteScalarAsync<int>(@"INSERT crm.Referrer (FacilityId, Code, Kind, Name, Speciality, Qualification, RegNo, Organisation, Mobile, Phone, Email, Address, City, Area,
                    Category, OwnerUserId, VisitEveryDays, OpPct, IpPct, PhPct, PayoutDays, TdsPct, Pan, Notes, IsActive, CreatedBy) OUTPUT INSERTED.ReferrerId
                VALUES (@f, @code, @kind, @name, @sp, @q, @reg, @org, @mobile, @phone, @email, @addr, @city, @area, @cat, @owner, @every, @op, @ip, @ph, @days, @tds, @pan, @notes, @active, @by)",
                new { f = who.FacilityId, code = $"REF{n:D5}", v0.kind, v0.name, v0.sp, v0.q, v0.reg, v0.org, v0.mobile, v0.phone, v0.email, v0.addr, v0.city, v0.area, v0.cat, v0.owner, v0.every,
                      op = payTerms ? b.OpPct ?? 0 : 0, ip = payTerms ? b.IpPct ?? 0 : 0, ph = payTerms ? b.PhPct ?? 0 : 0, days = payTerms ? b.PayoutDays ?? 90 : 90, tds = payTerms ? b.TdsPct ?? 10 : 10,
                      v0.pan, v0.notes, v0.active, by = who.Username }, tx);
        }
        else
        {
            rid = id.Value;
            var n = await c.ExecuteAsync(@"UPDATE crm.Referrer SET Kind = @kind, Name = @name, Speciality = @sp, Qualification = @q, RegNo = @reg, Organisation = @org, Mobile = @mobile,
                    Phone = @phone, Email = @email, Address = @addr, City = @city, Area = @area, Category = @cat, OwnerUserId = @owner, VisitEveryDays = @every, Pan = @pan, Notes = @notes,
                    IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by" +
                    (payTerms ? ", OpPct = ISNULL(@op, OpPct), IpPct = ISNULL(@ip, IpPct), PhPct = ISNULL(@ph, PhPct), PayoutDays = ISNULL(@days, PayoutDays), TdsPct = ISNULL(@tds, TdsPct)" : "") +
                    " WHERE ReferrerId = @rid AND FacilityId = @f",
                new { v0.kind, v0.name, v0.sp, v0.q, v0.reg, v0.org, v0.mobile, v0.phone, v0.email, v0.addr, v0.city, v0.area, v0.cat, v0.owner, v0.every, v0.pan, v0.notes, v0.active,
                      by = who.Username, op = b.OpPct, ip = b.IpPct, ph = b.PhPct, days = b.PayoutDays, tds = b.TdsPct, rid, f = who.FacilityId }, tx);
            if (n == 0) throw new NotFound("No such referrer");
        }
        await Audit(c, tx, "CrmReferrer", rid.ToString(), id is null ? "C" : "U", new { v0, b.OpPct, b.IpPct, b.PhPct, b.PayoutDays, b.TdsPct }, who.Username);
        await tx.CommitAsync();
        return new { id = rid };
    }

    /* ================================================================ referral tracking */

    /// <summary>By referrer: patients referred (referral noted in the period) and what referred patients were billed in the period.</summary>
    public async Task<object> ReferralSummaryAsync(HrCaller who, DateOnly? from, DateOnly? to, string? owner)
    {
        var f0 = from ?? new DateOnly(TodayIst.Year, TodayIst.Month, 1); var t0 = to ?? TodayIst;
        if (t0 < f0) throw Invalid("to", "The end date is before the start");
        await using var c = await _db.OpenAsync();
        var me = await MyUserId(c, null, who.Username);
        int? oid = owner == "me" ? me ?? -1 : int.TryParse(owner, out var o) ? o : null;
        var p = Range(who.FacilityId, f0, t0, new { oid });
        var rows = (await c.QueryAsync(RefBills + @"
            SELECT x.ReferrerId AS id, x.Code AS code, x.Name AS name, x.Kind AS kind, x.Organisation AS organisation, x.Category AS category, u.DisplayName AS ownerName,
                (SELECT COUNT(*) FROM pat.PatientReferral pr WHERE pr.ReferrerId = x.ReferrerId AND pr.ReferredAt >= @fromUtc AND pr.ReferredAt < @toUtc) AS referred,
                (SELECT COUNT(DISTINCT a.PatientId) FROM pat.PatientReferral pr JOIN ipd.Admission a ON a.PatientId = pr.PatientId AND a.AdmittedAt >= pr.ReferredAt AND a.Status <> 'CANCELLED'
                  WHERE pr.ReferrerId = x.ReferrerId AND a.AdmittedAt >= @fromUtc AND a.AdmittedAt < @toUtc) AS admitted,
                ISNULL((SELECT SUM(NetAmount) FROM rb WHERE rb.ReferrerId = x.ReferrerId AND rb.BillKind = 'OP'), 0) AS op,
                ISNULL((SELECT SUM(NetAmount) FROM rb WHERE rb.ReferrerId = x.ReferrerId AND rb.BillKind = 'IP'), 0) AS ip,
                ISNULL((SELECT SUM(NetAmount) FROM rb WHERE rb.ReferrerId = x.ReferrerId AND rb.BillKind = 'PH'), 0) AS ph,
                (SELECT COUNT(*) FROM crm.FieldVisit v WHERE v.ReferrerId = x.ReferrerId AND v.Status = 'DONE' AND v.VisitDate BETWEEN @fromD AND @toD) AS visits
              FROM crm.Referrer x LEFT JOIN sec.AppUser u ON u.UserId = x.OwnerUserId
             WHERE x.FacilityId = @f AND (@oid IS NULL OR x.OwnerUserId = @oid)", p)).ToList();
        var used = rows.Where(r => r.referred > 0 || r.op > 0 || r.ip > 0 || r.ph > 0 || r.visits > 0).OrderByDescending(r => (decimal)r.op + (decimal)r.ip + (decimal)r.ph).ThenByDescending(r => (int)r.referred).ToList();
        var byMonth = await c.QueryAsync(@"SELECT FORMAT(DATEADD(minute, 330, pr.ReferredAt), 'yyyy-MM') AS month, COUNT(*) AS referred FROM pat.PatientReferral pr
              JOIN crm.Referrer x ON x.ReferrerId = pr.ReferrerId WHERE x.FacilityId = @f AND pr.ReferredAt >= DATEADD(month, -11, @fromUtc) AND pr.ReferredAt < @toUtc AND (@oid IS NULL OR x.OwnerUserId = @oid)
              GROUP BY FORMAT(DATEADD(minute, 330, pr.ReferredAt), 'yyyy-MM') ORDER BY month", p);
        var unlisted = await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM pat.PatientReferral pr JOIN pat.Patient pt ON pt.PatientId = pr.PatientId
              WHERE pt.FacilityId = @f AND pr.ReferrerId IS NULL AND pr.TypeCode <> 'DOCTOR_IN' AND pr.ReferredAt >= @fromUtc AND pr.ReferredAt < @toUtc", p);
        return new { from = f0, to = t0, rows = used, byMonth, unlisted };
    }

    /// <summary>Referrals noted at registration with a name but no referrer from the list: to link them to the list.</summary>
    public async Task<object> UnlistedAsync(HrCaller who)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(@"SELECT TOP 300 pr.PatientReferralId AS id, pr.TypeCode AS type, pr.Name AS name, pr.Place AS place, pr.Phone AS phone, pr.ReferredAt AS referredAt,
                pt.Uhid AS uhid, CONCAT(pt.FirstName, ' ' + pt.LastName) AS patient
              FROM pat.PatientReferral pr JOIN pat.Patient pt ON pt.PatientId = pr.PatientId
             WHERE pt.FacilityId = @f AND pr.ReferrerId IS NULL AND pr.TypeCode <> 'DOCTOR_IN' AND pr.ReferredAt >= DATEADD(day, -180, SYSUTCDATETIME())
             ORDER BY pr.ReferredAt DESC", new { f = who.FacilityId });
    }

    public async Task LinkReferralAsync(HrCaller who, long id, int referrerId)
    {
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM crm.Referrer WHERE ReferrerId = @referrerId AND FacilityId = @f", new { referrerId, f = who.FacilityId }) == 0)
            throw Invalid("referrerId", "Choose the referrer from the list");
        var n = await c.ExecuteAsync(@"UPDATE pr SET ReferrerId = @referrerId FROM pat.PatientReferral pr JOIN pat.Patient pt ON pt.PatientId = pr.PatientId
              WHERE pr.PatientReferralId = @id AND pt.FacilityId = @f", new { id, referrerId, f = who.FacilityId });
        if (n == 0) throw new NotFound("No such referral");
        await Audit(c, null, "PatientReferral", id.ToString(), "U", new { referrerId }, who.Username);
    }

    /* ================================================================ field visits (DCR) */

    public async Task<object> VisitsAsync(HrCaller who, DateOnly? from, DateOnly? to, string? user)
    {
        var f0 = from ?? TodayIst; var t0 = to ?? f0;
        if (t0 < f0) throw Invalid("to", "The end date is before the start");
        if (t0.DayNumber - f0.DayNumber > 92) throw Invalid("to", "Up to three months at a time");
        await using var c = await _db.OpenAsync();
        var me = await MyUserId(c, null, who.Username);
        int? uid = user == "all" ? null : int.TryParse(user, out var u0) ? u0 : me ?? -1;
        if (uid != me && !who.Can("crm.manage")) uid = me ?? -1;   // a field executive sees their own day
        // planned visits whose day is past are missed
        await c.ExecuteAsync("UPDATE crm.FieldVisit SET Status = 'MISSED' WHERE FacilityId = @f AND Status = 'PLANNED' AND VisitDate < @today", new { f = who.FacilityId, today = D(TodayIst) });
        var rows = await c.QueryAsync(@"SELECT v.VisitId AS id, v.VisitDate AS visitDate, v.UserId AS userId, u.DisplayName AS userName, v.ReferrerId AS referrerId, x.Code AS referrerCode,
                ISNULL(x.Name, v.PlaceName) AS name, x.Organisation AS organisation, x.Area AS area, x.Category AS category, x.Mobile AS mobile, v.Purpose AS purpose, v.Status AS status,
                v.MetWith AS metWith, v.Outcome AS outcome, v.NextVisit AS nextVisit, v.DoneAt AS doneAt, v.Lat AS lat, v.Lng AS lng
              FROM crm.FieldVisit v JOIN sec.AppUser u ON u.UserId = v.UserId LEFT JOIN crm.Referrer x ON x.ReferrerId = v.ReferrerId
             WHERE v.FacilityId = @f AND v.VisitDate BETWEEN @a AND @b AND (@uid IS NULL OR v.UserId = @uid)
             ORDER BY v.VisitDate, u.DisplayName, CASE v.Status WHEN 'DONE' THEN 1 WHEN 'PLANNED' THEN 0 ELSE 2 END, v.VisitId", new { f = who.FacilityId, a = D(f0), b = D(t0), uid });
        // referrers given to this person that are due a visit (none in their visit interval and none planned)
        var due = uid is null ? Enumerable.Empty<object>() : await c.QueryAsync(@"SELECT TOP 50 x.ReferrerId AS id, x.Code AS code, x.Name AS name, x.Organisation AS organisation, x.Area AS area,
                x.Category AS category, x.VisitEveryDays AS every, lv.last AS lastVisit
              FROM crm.Referrer x OUTER APPLY (SELECT MAX(VisitDate) AS last FROM crm.FieldVisit v WHERE v.ReferrerId = x.ReferrerId AND v.Status = 'DONE') lv
             WHERE x.FacilityId = @f AND x.IsActive = 1 AND x.OwnerUserId = @uid AND x.VisitEveryDays IS NOT NULL
               AND (lv.last IS NULL OR DATEADD(day, x.VisitEveryDays, lv.last) <= @today)
               AND NOT EXISTS (SELECT 1 FROM crm.FieldVisit p WHERE p.ReferrerId = x.ReferrerId AND p.Status = 'PLANNED' AND p.VisitDate >= @today)
             ORDER BY x.Category, lv.last", new { f = who.FacilityId, uid, today = D(TodayIst) });
        var people = who.Can("crm.manage") ? await c.QueryAsync(@"SELECT u.UserId AS id, u.DisplayName AS name,
                SUM(CASE WHEN v.Status = 'DONE' THEN 1 ELSE 0 END) AS done, SUM(CASE WHEN v.Status = 'PLANNED' THEN 1 ELSE 0 END) AS planned, SUM(CASE WHEN v.Status = 'MISSED' THEN 1 ELSE 0 END) AS missed
              FROM crm.FieldVisit v JOIN sec.AppUser u ON u.UserId = v.UserId WHERE v.FacilityId = @f AND v.VisitDate BETWEEN @a AND @b GROUP BY u.UserId, u.DisplayName ORDER BY u.DisplayName",
            new { f = who.FacilityId, a = D(f0), b = D(t0) }) : Enumerable.Empty<object>();
        return new { from = f0, to = t0, userId = uid, me, rows, due, people, purposes = VisitPurposes.Select(k => new { code = k.Key, name = k.Value }) };
    }

    public async Task<object> SaveVisitAsync(HrCaller who, long? id, FieldVisitInput b)
    {
        var purpose = (Clean(b.Purpose, 12) ?? "FOLLOWUP").ToUpperInvariant();
        if (!VisitPurposes.ContainsKey(purpose)) throw Invalid("purpose", "Choose why the visit is made");
        var status = (Clean(b.Status, 8) ?? "DONE").ToUpperInvariant();
        if (status is not ("PLANNED" or "DONE" or "MISSED")) throw Invalid("status", "Planned, done or missed");
        if (b.VisitDate is not { } day) throw Invalid("visitDate", "Choose the day");
        if (status == "DONE" && day > TodayIst) throw Invalid("visitDate", "A visit in the future can only be planned");
        if (status == "PLANNED" && day < TodayIst) throw Invalid("visitDate", "A planned visit cannot be in the past");
        if (day < TodayIst.AddDays(-7) && !who.Can("crm.manage")) throw Invalid("visitDate", "Visits older than a week are added by a CRM manager");
        var place = Clean(b.PlaceName, 150);
        if (b.ReferrerId is null && place is null) throw Invalid("referrerId", "Choose whom you visited, or write the place");
        var outcome = Clean(b.Outcome, 1000);
        if (status == "DONE" && outcome is null) throw Invalid("outcome", "Write what came of the visit");
        if (b.NextVisit is { } nv && nv <= day) throw Invalid("nextVisit", "The next visit is after this one");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var me = await MyUserId(c, tx, who.Username) ?? throw new Forbidden("Your user is not found.");
        var uid = b.UserId is { } bu && bu != me ? (who.Can("crm.manage") ? bu : throw new Forbidden("Only a CRM manager logs visits for someone else.")) : me;
        await CheckUser(c, tx, uid, "userId");
        if (b.ReferrerId is { } rid && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM crm.Referrer WHERE ReferrerId = @rid AND FacilityId = @f", new { rid, f = who.FacilityId }, tx) == 0)
            throw Invalid("referrerId", "Choose whom you visited from the list");
        long vid;
        var pr = new { f = who.FacilityId, uid, day = D(day), rid = b.ReferrerId, place = b.ReferrerId is null ? place : null, purpose, status, met = Clean(b.MetWith, 120), outcome,
                       next = b.NextVisit is { } n0 ? D(n0) : (DateTime?)null, lat = b.Lat, lng = b.Lng, by = who.Username };
        if (id is null)
            vid = await c.ExecuteScalarAsync<long>(@"INSERT crm.FieldVisit (FacilityId, UserId, VisitDate, ReferrerId, PlaceName, Purpose, Status, MetWith, Outcome, NextVisit, DoneAt, Lat, Lng, CreatedBy)
                OUTPUT INSERTED.VisitId VALUES (@f, @uid, @day, @rid, @place, @purpose, @status, @met, @outcome, @next, CASE WHEN @status = 'DONE' THEN SYSUTCDATETIME() END, @lat, @lng, @by)", pr, tx);
        else
        {
            vid = id.Value;
            var owner = await c.ExecuteScalarAsync<int?>("SELECT UserId FROM crm.FieldVisit WHERE VisitId = @vid AND FacilityId = @f", new { vid, f = who.FacilityId }, tx) ?? throw new NotFound("No such visit");
            if (owner != me && !who.Can("crm.manage")) throw new Forbidden("This visit is someone else's.");
            await c.ExecuteAsync(@"UPDATE crm.FieldVisit SET VisitDate = @day, ReferrerId = @rid, PlaceName = @place, Purpose = @purpose, Status = @status, MetWith = @met, Outcome = @outcome,
                    NextVisit = @next, DoneAt = CASE WHEN @status = 'DONE' THEN ISNULL(DoneAt, SYSUTCDATETIME()) END, Lat = ISNULL(@lat, Lat), Lng = ISNULL(@lng, Lng) WHERE VisitId = @vid",
                new { pr.day, pr.rid, pr.place, pr.purpose, pr.status, pr.met, pr.outcome, pr.next, pr.lat, pr.lng, vid }, tx);
        }
        // the next visit to a referrer is planned on that person's list
        if (status == "DONE" && b.NextVisit is { } next && b.ReferrerId is { } r2
            && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM crm.FieldVisit WHERE ReferrerId = @r2 AND UserId = @uid AND Status = 'PLANNED' AND VisitDate = @d", new { r2, uid, d = D(next) }, tx) == 0)
            await c.ExecuteAsync(@"INSERT crm.FieldVisit (FacilityId, UserId, VisitDate, ReferrerId, Purpose, Status, CreatedBy) VALUES (@f, @uid, @d, @r2, 'FOLLOWUP', 'PLANNED', @by)",
                new { f = who.FacilityId, uid, d = D(next), r2, by = who.Username }, tx);
        await tx.CommitAsync();
        return new { id = vid };
    }

    /* ================================================================ tasks (MDL) */

    public async Task<object> TasksAsync(HrCaller who, string? scope, string? status)
    {
        await using var c = await _db.OpenAsync();
        var me = await MyUserId(c, null, who.Username);
        scope = scope is "byme" or "all" ? scope : "mine";
        if (scope == "all" && !who.Can("crm.manage")) scope = "mine";
        var open = (Clean(status, 10) ?? "OPEN").ToUpperInvariant() == "OPEN";
        var tasks = (await c.QueryAsync(@"SELECT t.TaskId AS id, t.Title AS title, t.Detail AS detail, t.DueDate AS dueDate, t.Priority AS priority, t.Status AS status, t.CreatedBy AS createdBy,
                cu.DisplayName AS createdByName, t.CreatedAt AS createdAt, t.ClosedAt AS closedAt, t.ReferrerId AS referrerId, x.Name AS referrerName, t.LeadId AS leadId, l.LeadNo AS leadNo, l.Name AS leadName,
                CAST(CASE WHEN EXISTS (SELECT 1 FROM crm.TaskAssignee a WHERE a.TaskId = t.TaskId AND a.UserId = @me) THEN 1 ELSE 0 END AS bit) AS mine,
                (SELECT a.DoneAt FROM crm.TaskAssignee a WHERE a.TaskId = t.TaskId AND a.UserId = @me) AS myDoneAt
              FROM crm.Task t LEFT JOIN sec.AppUser cu ON cu.Username = t.CreatedBy LEFT JOIN crm.Referrer x ON x.ReferrerId = t.ReferrerId LEFT JOIN crm.Lead l ON l.LeadId = t.LeadId
             WHERE t.FacilityId = @f AND " + (open ? "t.Status = 'OPEN'" : "t.Status <> 'OPEN' AND t.ClosedAt >= DATEADD(day, -60, SYSUTCDATETIME())") +
             (scope == "mine" ? " AND EXISTS (SELECT 1 FROM crm.TaskAssignee a WHERE a.TaskId = t.TaskId AND a.UserId = @me)" : scope == "byme" ? " AND t.CreatedBy = @u" : "") +
             (open ? " ORDER BY t.DueDate, CASE t.Priority WHEN 'HIGH' THEN 0 WHEN 'NORMAL' THEN 1 ELSE 2 END, t.TaskId" : " ORDER BY t.ClosedAt DESC"),
            new { f = who.FacilityId, me, u = who.Username })).ToList();
        var ids = tasks.Select(t => (long)t.id).ToArray();
        var assignees = ids.Length == 0 ? new List<dynamic>() : (await c.QueryAsync(@"SELECT a.TaskId AS taskId, a.UserId AS userId, u.DisplayName AS name, a.DoneAt AS doneAt, a.Note AS note
              FROM crm.TaskAssignee a JOIN sec.AppUser u ON u.UserId = a.UserId WHERE a.TaskId IN @ids ORDER BY u.DisplayName", new { ids })).ToList();
        return new
        {
            me, scope,
            tasks = tasks.Select(t => new
            {
                t.id, t.title, t.detail, t.dueDate, t.priority, t.status, t.createdBy, t.createdByName, t.createdAt, t.closedAt, t.referrerId, t.referrerName, t.leadId, t.leadNo, t.leadName,
                t.mine, t.myDoneAt, assignees = assignees.Where(a => a.taskId == t.id).ToList()
            })
        };
    }

    public async Task<object> SaveTaskAsync(HrCaller who, long? id, CrmTaskInput b)
    {
        var title = Clean(b.Title, 150) ?? throw Invalid("title", "Write what is to be done");
        if (b.DueDate is not { } due) throw Invalid("dueDate", "Choose the day it is due");
        if (id is null && due < TodayIst) throw Invalid("dueDate", "The day cannot be in the past");
        var prio = (Clean(b.Priority, 6) ?? "NORMAL").ToUpperInvariant();
        if (prio is not ("HIGH" or "NORMAL" or "LOW")) throw Invalid("priority", "High, normal or low");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var me = await MyUserId(c, tx, who.Username) ?? throw new Forbidden("Your user is not found.");
        var people = (b.AssigneeIds ?? new()).Distinct().ToList();
        if (people.Count == 0) people.Add(me);
        if (people.Count > 20) throw Invalid("assigneeIds", "Up to 20 people on a task");
        foreach (var u in people) await CheckUser(c, tx, u, "assigneeIds");
        if (b.ReferrerId is { } rid && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM crm.Referrer WHERE ReferrerId = @rid AND FacilityId = @f", new { rid, f = who.FacilityId }, tx) == 0)
            throw Invalid("referrerId", "Choose the referrer from the list");
        if (b.LeadId is { } lid && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM crm.Lead WHERE LeadId = @lid AND FacilityId = @f", new { lid, f = who.FacilityId }, tx) == 0)
            throw Invalid("leadId", "No such lead");
        long tid;
        if (id is null)
            tid = await c.ExecuteScalarAsync<long>(@"INSERT crm.Task (FacilityId, Title, Detail, DueDate, Priority, ReferrerId, LeadId, CreatedBy) OUTPUT INSERTED.TaskId
                VALUES (@f, @title, @detail, @due, @prio, @rid, @lid, @by)",
                new { f = who.FacilityId, title, detail = Clean(b.Detail, 1000), due = D(due), prio, rid = b.ReferrerId, lid = b.LeadId, by = who.Username }, tx);
        else
        {
            tid = id.Value;
            var t = await c.QuerySingleOrDefaultAsync<(string CreatedBy, string Status)>("SELECT CreatedBy, Status FROM crm.Task WITH (UPDLOCK) WHERE TaskId = @tid AND FacilityId = @f", new { tid, f = who.FacilityId }, tx);
            if (t.CreatedBy is null) throw new NotFound("No such task");
            if (t.CreatedBy != who.Username && !who.Can("crm.manage")) throw new Forbidden("Only the person who gave the task, or a CRM manager, can change it.");
            if (t.Status != "OPEN") throw new OpdConflict("This task is closed.");
            await c.ExecuteAsync("UPDATE crm.Task SET Title = @title, Detail = @detail, DueDate = @due, Priority = @prio, ReferrerId = @rid, LeadId = @lid WHERE TaskId = @tid",
                new { title, detail = Clean(b.Detail, 1000), due = D(due), prio, rid = b.ReferrerId, lid = b.LeadId, tid }, tx);
            await c.ExecuteAsync("DELETE crm.TaskAssignee WHERE TaskId = @tid AND UserId NOT IN @people", new { tid, people }, tx);
        }
        foreach (var u in people)
            await c.ExecuteAsync("IF NOT EXISTS (SELECT 1 FROM crm.TaskAssignee WHERE TaskId = @tid AND UserId = @u) INSERT crm.TaskAssignee (TaskId, UserId) VALUES (@tid, @u)", new { tid, u }, tx);
        await tx.CommitAsync();
        return new { id = tid };
    }

    /// <summary>An assignee marks their part done; the task is done once everyone has. close: the giver (or a manager) closes it; cancel likewise.</summary>
    public async Task TaskDoneAsync(HrCaller who, long id, CrmTaskDoneInput b, string how)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var me = await MyUserId(c, tx, who.Username);
        var t = await c.QuerySingleOrDefaultAsync<(string CreatedBy, string Status)>("SELECT CreatedBy, Status FROM crm.Task WITH (UPDLOCK) WHERE TaskId = @id AND FacilityId = @f", new { id, f = who.FacilityId }, tx);
        if (t.CreatedBy is null) throw new NotFound("No such task");
        if (t.Status != "OPEN") throw new OpdConflict("This task is already closed.");
        var giver = t.CreatedBy == who.Username || who.Can("crm.manage");
        if (how == "done")
        {
            var n = await c.ExecuteAsync("UPDATE crm.TaskAssignee SET DoneAt = SYSUTCDATETIME(), Note = @note WHERE TaskId = @id AND UserId = @me AND DoneAt IS NULL", new { id, me, note = Clean(b.Note, 300) }, tx);
            if (n == 0) throw new Forbidden("This task is not given to you, or your part is already done.");
            await c.ExecuteAsync(@"UPDATE crm.Task SET Status = 'DONE', ClosedAt = SYSUTCDATETIME(), ClosedBy = @by WHERE TaskId = @id
                  AND NOT EXISTS (SELECT 1 FROM crm.TaskAssignee WHERE TaskId = @id AND DoneAt IS NULL)", new { id, by = who.Username }, tx);
        }
        else
        {
            if (!giver) throw new Forbidden("Only the person who gave the task, or a CRM manager, can close it.");
            await c.ExecuteAsync("UPDATE crm.Task SET Status = @s, ClosedAt = SYSUTCDATETIME(), ClosedBy = @by WHERE TaskId = @id", new { id, s = how == "cancel" ? "CANCELLED" : "DONE", by = who.Username }, tx);
        }
        await tx.CommitAsync();
    }

    /* ================================================================ targets */

    public async Task<object> TargetsAsync(HrCaller who, DateOnly? month)
    {
        var m = month is { } mm ? new DateOnly(mm.Year, mm.Month, 1) : new DateOnly(TodayIst.Year, TodayIst.Month, 1);
        var end = m.AddMonths(1).AddDays(-1);
        await using var c = await _db.OpenAsync();
        var p = Range(who.FacilityId, m, end, new { m = D(m) });
        var me = await MyUserId(c, null, who.Username);
        p.Add("me", me); p.Add("all", who.Can("crm.manage"));
        var rows = await c.QueryAsync(RefBills + @"
            SELECT u.UserId AS userId, u.DisplayName AS name, t.Visits AS visitsTarget, t.Leads AS leadsTarget, t.Referrals AS referralsTarget, t.Revenue AS revenueTarget,
                (SELECT COUNT(*) FROM crm.FieldVisit v WHERE v.UserId = u.UserId AND v.Status = 'DONE' AND v.VisitDate BETWEEN @fromD AND @toD) AS visits,
                (SELECT COUNT(*) FROM crm.Lead l WHERE l.FacilityId = @f AND l.CreatedBy = u.Username AND l.CreatedAt >= @fromUtc AND l.CreatedAt < @toUtc) AS leads,
                (SELECT COUNT(*) FROM crm.Lead l WHERE l.FacilityId = @f AND l.OwnerUserId = u.UserId AND l.Stage = 'CONVERTED' AND l.ConvertedAt >= @fromUtc AND l.ConvertedAt < @toUtc) AS converted,
                (SELECT COUNT(*) FROM pat.PatientReferral pr JOIN crm.Referrer x ON x.ReferrerId = pr.ReferrerId WHERE x.OwnerUserId = u.UserId AND pr.ReferredAt >= @fromUtc AND pr.ReferredAt < @toUtc) AS referrals,
                ISNULL((SELECT SUM(rb.NetAmount) FROM rb WHERE rb.OwnerUserId = u.UserId), 0) AS revenue
              FROM sec.AppUser u LEFT JOIN crm.Target t ON t.UserId = u.UserId AND t.Month = @m AND t.FacilityId = @f
             WHERE u.IsActive = 1 AND (@all = 1 OR u.UserId = @me) AND (t.TargetId IS NOT NULL OR EXISTS (SELECT 1 FROM sec.UserRole ur JOIN sec.RolePermission rp ON rp.RoleId = ur.RoleId
                    WHERE ur.UserId = u.UserId AND rp.PermissionCode IN ('crm.field', 'crm.leads')))
             ORDER BY u.DisplayName", p);
        return new { month = m, rows, canSet = who.Can("crm.manage") };
    }

    public async Task SaveTargetsAsync(HrCaller who, TargetsInput b)
    {
        if (b.Month is not { } mm) throw Invalid("month", "Choose the month");
        var m = new DateOnly(mm.Year, mm.Month, 1);
        var rows = b.Rows ?? new();
        if (rows.Count > 200) throw Invalid("rows", "Up to 200 people at a time");
        foreach (var r in rows)
            if (r.Visits is < 0 or > 10000 || r.Leads is < 0 or > 10000 || r.Referrals is < 0 or > 10000 || r.Revenue is < 0 or > 10_000_000_000) throw Invalid("rows", "Targets are 0 or more");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        foreach (var r in rows)
        {
            await CheckUser(c, tx, r.UserId, "rows");
            if (r.Visits is null && r.Leads is null && r.Referrals is null && r.Revenue is null)
                await c.ExecuteAsync("DELETE crm.Target WHERE FacilityId = @f AND UserId = @u AND Month = @m", new { f = who.FacilityId, u = r.UserId, m = D(m) }, tx);
            else
                await c.ExecuteAsync(@"MERGE crm.Target AS t USING (SELECT @f AS F, @u AS U, @m AS M) s ON t.FacilityId = s.F AND t.UserId = s.U AND t.Month = s.M
                    WHEN MATCHED THEN UPDATE SET Visits = @v, Leads = @l, Referrals = @r, Revenue = @rev, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                    WHEN NOT MATCHED THEN INSERT (FacilityId, UserId, Month, Visits, Leads, Referrals, Revenue, UpdatedBy) VALUES (@f, @u, @m, @v, @l, @r, @rev, @by);",
                    new { f = who.FacilityId, u = r.UserId, m = D(m), v = r.Visits, l = r.Leads, r = r.Referrals, rev = r.Revenue, by = who.Username }, tx);
        }
        await Audit(c, tx, "CrmTarget", m.ToString("yyyy-MM"), "U", rows, who.Username);
        await tx.CommitAsync();
    }

    /* ================================================================ payouts */

    private async Task<(dynamic Referrer, List<dynamic> Lines)> EligibleAsync(SqlConnection c, IDbTransaction? tx, int f, int referrerId, DateOnly from, DateOnly to)
    {
        var x = await c.QuerySingleOrDefaultAsync("SELECT ReferrerId AS id, Code AS code, Name AS name, Kind AS kind, OpPct AS opPct, IpPct AS ipPct, PhPct AS phPct, TdsPct AS tdsPct, PayoutDays AS payoutDays, Pan AS pan FROM crm.Referrer WHERE ReferrerId = @referrerId AND FacilityId = @f",
            new { referrerId, f }, tx) ?? throw new NotFound("No such referrer");
        var p = Range(f, from, to, new { referrerId });
        var lines = (await c.QueryAsync(RefBills + @"
            SELECT rb.BillId AS billId, rb.BillNo AS billNo, rb.BillKind AS billKind, rb.BillDate AS billDate, rb.NetAmount AS billAmount, pt.Uhid AS uhid,
                CONCAT(pt.FirstName, ' ' + pt.LastName) AS patient, CASE rb.BillKind WHEN 'OP' THEN rb.OpPct WHEN 'IP' THEN rb.IpPct ELSE rb.PhPct END AS pct
              FROM rb JOIN pat.Patient pt ON pt.PatientId = rb.PatientId
             WHERE rb.ReferrerId = @referrerId AND NOT EXISTS (SELECT 1 FROM crm.PayoutLine pl WHERE pl.BillId = rb.BillId AND pl.IsLive = 1)
             ORDER BY rb.BillDate", p, tx)).Where(l => (decimal)l.pct > 0 && (decimal)l.billAmount > 0).ToList();
        return (x, lines);
    }

    public async Task<object> PayoutPreviewAsync(HrCaller who, PayoutInput b)
    {
        var (from, to) = PayoutDates(b);
        await using var c = await _db.OpenAsync();
        var (x, lines) = await EligibleAsync(c, null, who.FacilityId, b.ReferrerId ?? 0, from, to);
        var rows = lines.Select(l => new { l.billId, l.billNo, l.billKind, l.billDate, l.billAmount, l.uhid, l.patient, l.pct, amount = R2((decimal)l.billAmount * (decimal)l.pct / 100) }).ToList();
        var gross = rows.Sum(r => r.amount); var tds = R2(gross * (decimal)x.tdsPct / 100);
        return new { referrer = x, from, to, lines = rows, gross, tds, net = gross - tds };
    }

    private static (DateOnly, DateOnly) PayoutDates(PayoutInput b)
    {
        if (b.ReferrerId is null) throw Invalid("referrerId", "Choose the referrer");
        if (b.From is not { } f || b.To is not { } t) throw Invalid("from", "Choose the period");
        if (t < f) throw Invalid("to", "The end date is before the start");
        if (t > TodayIst) throw Invalid("to", "The period cannot run past today");
        if (t.DayNumber - f.DayNumber > 370) throw Invalid("to", "Up to a year at a time");
        return (f, t);
    }

    public async Task<object> CreatePayoutAsync(HrCaller who, PayoutInput b)
    {
        var (from, to) = PayoutDates(b);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable);
        var (x, lines) = await EligibleAsync(c, tx, who.FacilityId, b.ReferrerId!.Value, from, to);
        if (lines.Count == 0) throw new OpdConflict("Nothing to pay for this referrer in the period: no bills under their payout terms, or all are on earlier statements.");
        var amounts = lines.Select(l => R2((decimal)l.billAmount * (decimal)l.pct / 100)).ToList();
        var gross = amounts.Sum(); var tdsPct = (decimal)x.tdsPct; var tds = R2(gross * tdsPct / 100);
        var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, who.FacilityId, "CRMPAY");
        var pid = await c.ExecuteScalarAsync<int>(@"INSERT crm.Payout (FacilityId, PayoutNo, ReferrerId, FromDate, ToDate, Gross, TdsPct, Tds, Net, CreatedBy) OUTPUT INSERTED.PayoutId
            VALUES (@f, @no, @rid, @from, @to, @gross, @tdsPct, @tds, @net, @by)",
            new { f = who.FacilityId, no, rid = (int)x.id, from = D(from), to = D(to), gross, tdsPct, tds, net = gross - tds, by = who.Username }, tx);
        for (var i = 0; i < lines.Count; i++)
            await c.ExecuteAsync("INSERT crm.PayoutLine (PayoutId, BillId, BillKind, BillAmount, Pct, Amount) VALUES (@pid, @bill, @kind, @amt, @pct, @a)",
                new { pid, bill = (long)lines[i].billId, kind = (string)lines[i].billKind, amt = (decimal)lines[i].billAmount, pct = (decimal)lines[i].pct, a = amounts[i] }, tx);
        await Audit(c, tx, "CrmPayout", pid.ToString(), "C", new { no, referrer = (int)x.id, from, to, gross, tds }, who.Username);
        await tx.CommitAsync();
        return new { id = pid, no };
    }

    public async Task<object> PayoutsAsync(HrCaller who, string? status, int? referrerId)
    {
        await using var c = await _db.OpenAsync();
        status = Clean(status, 10)?.ToUpperInvariant();
        return await c.QueryAsync(@"SELECT TOP 500 p.PayoutId AS id, p.PayoutNo AS no, p.ReferrerId AS referrerId, x.Code AS referrerCode, x.Name AS referrerName, x.Kind AS referrerKind,
                p.FromDate AS fromDate, p.ToDate AS toDate, p.Gross AS gross, p.Tds AS tds, p.Net AS net, p.Status AS status, p.CreatedAt AS createdAt, p.CreatedBy AS createdBy,
                p.ApprovedBy AS approvedBy, p.ApprovedAt AS approvedAt, p.PaidAt AS paidAt, p.PayMode AS payMode, p.PayRef AS payRef, (SELECT COUNT(*) FROM crm.PayoutLine l WHERE l.PayoutId = p.PayoutId) AS bills
              FROM crm.Payout p JOIN crm.Referrer x ON x.ReferrerId = p.ReferrerId
             WHERE p.FacilityId = @f AND (@status IS NULL OR p.Status = @status) AND (@referrerId IS NULL OR p.ReferrerId = @referrerId) ORDER BY p.PayoutId DESC",
            new { f = who.FacilityId, status, referrerId });
    }

    public async Task<object> PayoutAsync(HrCaller who, int id)
    {
        await using var c = await _db.OpenAsync();
        var p = await c.QuerySingleOrDefaultAsync(@"SELECT p.PayoutId AS id, p.PayoutNo AS no, p.FromDate AS fromDate, p.ToDate AS toDate, p.Gross AS gross, p.TdsPct AS tdsPct, p.Tds AS tds, p.Net AS net,
                p.Status AS status, p.CreatedAt AS createdAt, p.CreatedBy AS createdBy, p.ApprovedAt AS approvedAt, p.ApprovedBy AS approvedBy, p.PaidAt AS paidAt, p.PaidBy AS paidBy,
                p.PayMode AS payMode, p.PayRef AS payRef, p.CancelReason AS cancelReason, x.ReferrerId AS referrerId, x.Code AS referrerCode, x.Name AS referrerName, x.Kind AS referrerKind,
                x.Organisation AS organisation, x.Address AS address, x.City AS city, x.Pan AS pan
              FROM crm.Payout p JOIN crm.Referrer x ON x.ReferrerId = p.ReferrerId WHERE p.PayoutId = @id AND p.FacilityId = @f", new { id, f = who.FacilityId })
            ?? throw new NotFound("No such payout statement");
        var lines = await c.QueryAsync(@"SELECT l.BillId AS billId, b.BillNo AS billNo, l.BillKind AS billKind, b.BillDate AS billDate, l.BillAmount AS billAmount, l.Pct AS pct, l.Amount AS amount,
                pt.Uhid AS uhid, CONCAT(pt.FirstName, ' ' + pt.LastName) AS patient, b.Status AS billStatus
              FROM crm.PayoutLine l JOIN bill.Bill b ON b.BillId = l.BillId JOIN pat.Patient pt ON pt.PatientId = b.PatientId WHERE l.PayoutId = @id ORDER BY b.BillDate", new { id });
        return new { payout = p, lines };
    }

    public async Task PayoutStepAsync(HrCaller who, int id, string step, PayoutPayInput? pay, PayoutCancelInput? cancel)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var st = await c.QuerySingleOrDefaultAsync<(string Status, string CreatedBy)>("SELECT Status, CreatedBy FROM crm.Payout WITH (UPDLOCK) WHERE PayoutId = @id AND FacilityId = @f", new { id, f = who.FacilityId }, tx);
        if (st.Status is null) throw new NotFound("No such payout statement");
        switch (step)
        {
            case "approve":
                if (!who.Can("crm.payout")) throw new Forbidden("Approving payouts needs the payout right.");
                if (st.Status != "DRAFT") throw new OpdConflict("Only a draft statement can be approved.");
                if (st.CreatedBy == who.Username && !who.Admin) throw new Forbidden("Someone other than the person who made the statement approves it.");
                await c.ExecuteAsync("UPDATE crm.Payout SET Status = 'APPROVED', ApprovedAt = SYSUTCDATETIME(), ApprovedBy = @by WHERE PayoutId = @id", new { id, by = who.Username }, tx);
                break;
            case "pay":
                if (!who.Can("crm.payout")) throw new Forbidden("Recording a payment needs the payout right.");
                if (st.Status != "APPROVED") throw new OpdConflict("Only an approved statement can be paid.");
                var mode = (Clean(pay?.Mode, 10) ?? "").ToUpperInvariant();
                if (mode is not ("NEFT" or "CHEQUE" or "CASH" or "UPI")) throw Invalid("mode", "Choose how it was paid");
                var r = Clean(pay?.Reference, 60);
                if (r is null && mode != "CASH") throw Invalid("reference", "Enter the UTR, cheque or transaction number");
                await c.ExecuteAsync("UPDATE crm.Payout SET Status = 'PAID', PaidAt = SYSUTCDATETIME(), PaidBy = @by, PayMode = @mode, PayRef = @r WHERE PayoutId = @id", new { id, by = who.Username, mode, r }, tx);
                break;
            case "cancel":
                if (!who.Can("crm.payout") && !who.Can("crm.manage")) throw new Forbidden("You cannot cancel payout statements.");
                if (st.Status == "PAID") throw new OpdConflict("A paid statement cannot be cancelled.");
                if (st.Status == "CANCELLED") throw new OpdConflict("Already cancelled.");
                var why = Clean(cancel?.Reason, 200) ?? throw Invalid("reason", "Say why it is cancelled");
                await c.ExecuteAsync("UPDATE crm.Payout SET Status = 'CANCELLED', CancelReason = @why WHERE PayoutId = @id; UPDATE crm.PayoutLine SET IsLive = 0 WHERE PayoutId = @id", new { id, why }, tx);
                break;
            default: throw Invalid("step", "Unknown step");
        }
        await Audit(c, tx, "CrmPayout", id.ToString(), "U", new { step, pay, cancel }, who.Username);
        await tx.CommitAsync();
    }
}
