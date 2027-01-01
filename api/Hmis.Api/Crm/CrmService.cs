using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Hr;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Crm;

/* ---------------------------------------------------------------- inputs (change 107) */
public sealed record LeadInput(string? Name, string? Mobile, string? Email, string? Gender, int? AgeYears, string? City, string? SourceCode, int? CampaignId,
    int? DepartmentId, string? Interest, string? Priority, int? OwnerUserId, string? Notes, DateOnly? FollowUpDate, string? FollowUpNote, string? Uhid, bool? Force, int? ReferrerId = null);
public sealed record LeadActivityInput(string? Kind, string? Outcome, string? StageTo, string? LostCode, string? LostNote, DateOnly? FollowUpDate, string? FollowUpNote);
public sealed record LeadAssignInput(int? OwnerUserId);
public sealed record LeadBookInput(int? DoctorId, DateOnly? Date, string? StartTime, string? Remarks);
public sealed record LeadConvertInput(string? Uhid);
public sealed record FollowUpInput(long? LeadId, string? Uhid, string? Kind, DateOnly? DueDate, int? AssignedUserId, int? DoctorId, string? Note);
public sealed record FollowUpDoneInput(string? Outcome, DateOnly? NextDate, string? NextNote);
public sealed record CampaignInput(string? Name, string? Kind, DateOnly? StartDate, DateOnly? EndDate, decimal? Budget, int? TargetLeads, string? Place, string? Description, bool? Active);

/// <summary>
/// CRM part 1 (change 107): leads and enquiries through their stages, follow-ups, booking an OPD appointment for a lead,
/// conversion to a patient, campaigns, patient reminders (made by hand or from the doctor's follow-up date in an OPD
/// consultation or a discharge summary), and the CRM dashboard.
/// </summary>
public sealed partial class CrmService
{
    private readonly Db _db;
    private readonly OpdService _opd;
    public CrmService(Db db, OpdService opd) { _db = db; _opd = opd; }

    private static DateTime NowIst => DateTime.UtcNow.AddMinutes(330);
    private static DateOnly TodayIst => DateOnly.FromDateTime(NowIst);
    private static DateTime D(DateOnly d) => d.ToDateTime(TimeOnly.MinValue);
    private static string Fy { get { var n = NowIst; var s = n.Month >= 4 ? n.Year : n.Year - 1; return $"{s % 100:D2}-{(s + 1) % 100:D2}"; } }
    private static string? Clean(string? s, int max) { s = s?.Trim(); return string.IsNullOrEmpty(s) ? null : s.Length > max ? s[..max] : s; }
    private static ValidationFailed Invalid(string f, string m) => new(new() { [f] = new[] { m } });
    [GeneratedRegex("^[6-9][0-9]{9}$")] private static partial Regex MobileRx();
    [GeneratedRegex(@"^[^\s@]+@[^\s@]+\.[^\s@]{2,}$")] private static partial Regex EmailRx();

    public static readonly string[] Stages = { "NEW", "CONTACTED", "INTERESTED", "BOOKED", "CONVERTED", "LOST" };
    private static readonly Dictionary<string, string> StageNames = new()
    { ["NEW"] = "New", ["CONTACTED"] = "Contacted", ["INTERESTED"] = "Interested", ["BOOKED"] = "Appointment booked", ["CONVERTED"] = "Converted", ["LOST"] = "Lost" };
    private static readonly Dictionary<string, string> ActivityKinds = new()
    { ["CALL"] = "Call", ["VISIT"] = "Visit", ["WHATSAPP"] = "WhatsApp", ["SMS"] = "SMS", ["EMAIL"] = "E-mail", ["NOTE"] = "Note" };
    private static readonly Dictionary<string, string> CampaignKinds = new()
    { ["CAMP"] = "Health camp", ["PACKAGE"] = "Package or offer", ["DIGITAL"] = "Online advert", ["PRINT"] = "Print, radio or hoarding", ["EVENT"] = "Event or talk", ["OTHER"] = "Other" };
    private static readonly Dictionary<string, string> ReminderKinds = new()
    { ["REVISIT"] = "Revisit (follow-up visit)", ["CHECKUP"] = "Health check-up", ["VACCINATION"] = "Vaccination", ["OTHER"] = "Other" };

    private static async Task<int> NextNumber(SqlConnection c, IDbTransaction tx, int facilityId, string kind)
    {
        var p = new DynamicParameters();
        p.Add("@FacilityId", facilityId); p.Add("@Kind", kind); p.Add("@Period", Fy);
        p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
        await c.ExecuteAsync("bill.usp_NextNumber", p, tx, commandType: CommandType.StoredProcedure);
        return p.Get<int>("@Number");
    }

    private static Task Audit(SqlConnection c, IDbTransaction? tx, string entity, string key, string action, object values, string by) =>
        c.ExecuteAsync("INSERT audit.ChangeLog (EntityName, EntityKey, Action, NewValues, ChangedBy) VALUES (@entity, @key, @action, @json, @by)",
            new { entity, key, action, json = JsonSerializer.Serialize(values), by }, tx);

    private static Task Log(SqlConnection c, IDbTransaction? tx, long leadId, string kind, string? outcome, string by, string? from = null, string? to = null) =>
        c.ExecuteAsync("INSERT crm.LeadActivity (LeadId, Kind, Outcome, StageFrom, StageTo, ByUser) VALUES (@leadId, @kind, @outcome, @from, @to, @by)",
            new { leadId, kind, outcome, from, to, by }, tx);

    private static Task<int?> MyUserId(SqlConnection c, IDbTransaction? tx, string username) =>
        c.ExecuteScalarAsync<int?>("SELECT UserId FROM sec.AppUser WHERE Username = @username", new { username }, tx);

    private sealed class PtRow { public long Id { get; set; } public string Uhid { get; set; } = ""; public string Name { get; set; } = ""; public string? Mobile { get; set; } public int FacilityId { get; set; } }
    private static async Task<PtRow> PatientAsync(SqlConnection c, IDbTransaction? tx, string? uhid, HrCaller who, string field = "uhid")
    {
        uhid = uhid?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(uhid)) throw Invalid(field, "Pick the patient");
        var p = await c.QuerySingleOrDefaultAsync<PtRow>(@"SELECT k.PatientId AS Id, k.Uhid, CONCAT(k.FirstName, ' ' + k.MiddleName, ' ' + k.LastName) AS Name, k.Mobile, k.FacilityId
              FROM pat.Patient p JOIN pat.Patient k ON k.PatientId = ISNULL(p.MergedIntoPatientId, p.PatientId) WHERE p.Uhid = @uhid", new { uhid }, tx)
            ?? throw new NotFound($"No patient has UHID {uhid}");
        if (!who.Admin && p.FacilityId != who.FacilityId) throw new Forbidden("This patient is registered at another hospital.");
        return p;
    }

    private static async Task CheckUser(SqlConnection c, IDbTransaction? tx, int? userId, string field)
    {
        if (userId is null) return;
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sec.AppUser WHERE UserId = @userId AND IsActive = 1", new { userId }, tx) == 0)
            throw Invalid(field, "Choose the person from the list");
    }

    /// <summary>Keeps leads and reminders up to date: a booked lead whose patient has come is converted; doctors' follow-up dates
    /// become reminders; a reminder is closed when the patient comes back.</summary>
    private static async Task SyncAsync(SqlConnection c, int f)
    {
        var today = D(TodayIst);
        // booked leads whose appointment has turned into a visit
        var arrived = (await c.QueryAsync<(long LeadId, long PatientId, string Stage)>(@"SELECT l.LeadId, ISNULL(a.PatientId, v.PatientId) AS PatientId, l.Stage
              FROM crm.Lead l JOIN opd.Appointment a ON a.AppointmentId = l.AppointmentId LEFT JOIN opd.Visit v ON v.VisitId = a.VisitId
             WHERE l.FacilityId = @f AND l.Stage = 'BOOKED' AND a.Status = 'ARRIVED' AND ISNULL(a.PatientId, v.PatientId) IS NOT NULL", new { f })).ToList();
        foreach (var x in arrived)
        {
            await c.ExecuteAsync(@"UPDATE crm.Lead SET Stage = 'CONVERTED', PatientId = @pid, ConvertedAt = SYSUTCDATETIME(), ClosedAt = SYSUTCDATETIME(), NextFollowUp = NULL,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = 'system' WHERE LeadId = @id AND Stage = 'BOOKED';
                UPDATE crm.FollowUp SET Status = 'DONE', Outcome = N'Patient came for the appointment', DoneAt = SYSUTCDATETIME(), DoneBy = 'system' WHERE LeadId = @id AND Status = 'OPEN'",
                new { id = x.LeadId, pid = x.PatientId });
            await Log(c, null, x.LeadId, "STAGE", "Came for the appointment", "system", "BOOKED", "CONVERTED");
        }
        // reminders from the doctor's follow-up date (only dates from 3 days ago on, so old records are not brought in)
        await c.ExecuteAsync(@"INSERT crm.FollowUp (FacilityId, PatientId, Kind, DueDate, DoctorId, Note, Source, SourceRef, FromDate, TargetDate, CreatedBy)
            SELECT e.FacilityId, e.PatientId, 'REVISIT', CASE WHEN DATEADD(day, -1, e.FollowUpDate) < v.VisitDate THEN e.FollowUpDate ELSE DATEADD(day, -1, e.FollowUpDate) END,
                   e.DoctorId, LEFT(e.FollowUpNote, 300), 'OPD', e.EncounterId, v.VisitDate, e.FollowUpDate, 'system'
              FROM emr.Encounter e JOIN opd.Visit v ON v.VisitId = e.VisitId
             WHERE e.FacilityId = @f AND e.Status = 'FINAL' AND e.FollowUpDate IS NOT NULL AND e.FollowUpDate >= DATEADD(day, -3, @today)
               AND NOT EXISTS (SELECT 1 FROM crm.FollowUp x WHERE x.Source = 'OPD' AND x.SourceRef = e.EncounterId)", new { f, today });
        await c.ExecuteAsync(@"INSERT crm.FollowUp (FacilityId, PatientId, Kind, DueDate, DoctorId, Note, Source, SourceRef, FromDate, TargetDate, CreatedBy)
            SELECT s.FacilityId, s.PatientId, 'REVISIT', CASE WHEN DATEADD(day, -1, s.FollowUpDate) < CAST(s.FinalisedAt AS date) THEN s.FollowUpDate ELSE DATEADD(day, -1, s.FollowUpDate) END,
                   ISNULL(s.FollowUpDoctorId, s.DoctorId), LEFT(s.FollowUpNotes, 300), 'DISCHARGE', s.SummaryId, CAST(s.FinalisedAt AS date), s.FollowUpDate, 'system'
              FROM emr.DischargeSummary s
             WHERE s.FacilityId = @f AND s.Status = 'FINAL' AND s.FollowUpDate IS NOT NULL AND s.FollowUpDate >= DATEADD(day, -3, @today)
               AND NOT EXISTS (SELECT 1 FROM crm.FollowUp x WHERE x.Source = 'DISCHARGE' AND x.SourceRef = s.SummaryId)", new { f, today });
        // a revisit reminder is done once the patient has come to the OPD after the day it came from
        await c.ExecuteAsync(@"UPDATE r SET Status = 'DONE', Outcome = CONCAT(N'Came back on ', FORMAT(v.VisitDate, 'dd MMM yyyy')), DoneAt = SYSUTCDATETIME(), DoneBy = 'system'
              FROM crm.FollowUp r CROSS APPLY (SELECT TOP 1 v.VisitDate FROM opd.Visit v WHERE v.PatientId = r.PatientId AND v.VisitDate > ISNULL(r.FromDate, CAST(r.CreatedAt AS date))
                                                AND v.Status <> 'CANCELLED' ORDER BY v.VisitDate) v
             WHERE r.FacilityId = @f AND r.Status = 'OPEN' AND r.Kind = 'REVISIT' AND r.PatientId IS NOT NULL", new { f });
    }

    /// <summary>Keeps Lead.NextFollowUp equal to its earliest open follow-up.</summary>
    private static Task NextDue(SqlConnection c, IDbTransaction? tx, long leadId) =>
        c.ExecuteAsync("UPDATE crm.Lead SET NextFollowUp = (SELECT MIN(DueDate) FROM crm.FollowUp WHERE LeadId = @leadId AND Status = 'OPEN') WHERE LeadId = @leadId", new { leadId }, tx);

    /* ================================================================ set-up */

    public async Task<object> SetupAsync(HrCaller who)
    {
        await using var c = await _db.OpenAsync();
        var sources = await c.QueryAsync("SELECT Code AS code, Name AS name FROM core.LookupValue WHERE TypeCode = 'CRM_SOURCE' AND IsActive = 1 ORDER BY SortOrder, Name");
        var lost = await c.QueryAsync("SELECT Code AS code, Name AS name FROM core.LookupValue WHERE TypeCode = 'CRM_LOST' AND IsActive = 1 ORDER BY SortOrder, Name");
        var departments = await c.QueryAsync(@"SELECT DepartmentId AS id, Name AS name FROM core.Department WHERE FacilityId = @f AND IsActive = 1 AND Kind IN ('CLINICAL', 'DIAGNOSTIC') ORDER BY Name",
            new { f = who.FacilityId });
        var users = await c.QueryAsync(@"SELECT u.UserId AS id, u.DisplayName AS name, u.Username AS username FROM sec.AppUser u
              WHERE u.IsActive = 1 AND EXISTS (SELECT 1 FROM sec.UserRole ur JOIN sec.Role r ON r.RoleId = ur.RoleId
                    WHERE ur.UserId = u.UserId AND (r.Code = 'ADMIN' OR EXISTS (SELECT 1 FROM sec.RolePermission rp WHERE rp.RoleId = r.RoleId AND rp.PermissionCode IN ('crm.leads', 'crm.manage', 'crm.field', 'crm.grievance'))))
              ORDER BY u.DisplayName");
        var campaigns = await c.QueryAsync(@"SELECT CampaignId AS id, CampaignNo AS no, Name AS name, Kind AS kind FROM crm.Campaign
              WHERE FacilityId = @f AND IsActive = 1 AND (EndDate IS NULL OR EndDate >= DATEADD(day, -60, @today)) ORDER BY StartDate DESC", new { f = who.FacilityId, today = D(TodayIst) });
        var doctors = await c.QueryAsync(@"SELECT d.DoctorId AS id, CONCAT('Dr ', d.FullName) AS name, dp.Name AS department, d.DepartmentId AS departmentId FROM opd.Doctor d
              LEFT JOIN core.Department dp ON dp.DepartmentId = d.DepartmentId WHERE d.FacilityId = @f AND d.IsActive = 1 ORDER BY d.FullName", new { f = who.FacilityId });
        var me = await MyUserId(c, null, who.Username);
        return new
        {
            sources, lost, departments, users, campaigns, doctors, me,
            stages = Stages.Select(s => new { code = s, name = StageNames[s] }),
            activityKinds = ActivityKinds.Select(k => new { code = k.Key, name = k.Value }),
            campaignKinds = CampaignKinds.Select(k => new { code = k.Key, name = k.Value }),
            reminderKinds = ReminderKinds.Select(k => new { code = k.Key, name = k.Value }),
            canManage = who.Can("crm.manage"), canWork = who.Can("crm.leads"), canFeedback = who.Can("crm.feedback") || who.Can("crm.manage"), canGrievance = who.Can("crm.grievance") || who.Can("crm.manage")
        };
    }

    /* ================================================================ leads */

    private const string LeadCols = @"l.LeadId AS id, l.LeadNo AS leadNo, l.Name AS name, l.Mobile AS mobile, l.Email AS email, l.GenderCode AS gender, l.AgeYears AS ageYears,
        l.City AS city, l.SourceCode AS sourceCode, src.Name AS sourceName, l.CampaignId AS campaignId, cp.Name AS campaignName, l.DepartmentId AS departmentId,
        dp.Name AS departmentName, l.Interest AS interest, l.Priority AS priority, l.Stage AS stage, l.LostCode AS lostCode, lr.Name AS lostName, l.LostNote AS lostNote,
        l.OwnerUserId AS ownerUserId, ou.DisplayName AS ownerName, l.PatientId AS patientId, pt.Uhid AS uhid, l.AppointmentId AS appointmentId,
        l.NextFollowUp AS nextFollowUp, l.Notes AS notes, l.ConvertedAt AS convertedAt, l.ClosedAt AS closedAt, l.CreatedAt AS createdAt, l.CreatedBy AS createdBy,
        l.UpdatedAt AS updatedAt, l.ReferrerId AS referrerId, rf.Name AS referrerName,
        (SELECT TOP 1 a.At FROM crm.LeadActivity a WHERE a.LeadId = l.LeadId AND a.Kind IN ('CALL', 'VISIT', 'WHATSAPP', 'SMS', 'EMAIL') ORDER BY a.At DESC) AS lastContactAt";
    private const string LeadFrom = @" FROM crm.Lead l
        LEFT JOIN core.LookupValue src ON src.TypeCode = 'CRM_SOURCE' AND src.Code = l.SourceCode
        LEFT JOIN core.LookupValue lr ON lr.TypeCode = 'CRM_LOST' AND lr.Code = l.LostCode
        LEFT JOIN crm.Campaign cp ON cp.CampaignId = l.CampaignId
        LEFT JOIN core.Department dp ON dp.DepartmentId = l.DepartmentId
        LEFT JOIN sec.AppUser ou ON ou.UserId = l.OwnerUserId
        LEFT JOIN pat.Patient pt ON pt.PatientId = l.PatientId
        LEFT JOIN crm.Referrer rf ON rf.ReferrerId = l.ReferrerId";

    /// <summary>Leads, newest first. owner: me, none (not given to anyone) or a user id; due: today (follow-up due today or before), overdue.</summary>
    public async Task<object> LeadsAsync(HrCaller who, string? q, string? stage, string? source, int? campaignId, string? owner, string? due, DateOnly? from, DateOnly? to, bool open)
    {
        await using var c = await _db.OpenAsync();
        await SyncAsync(c, who.FacilityId);
        var me = await MyUserId(c, null, who.Username);
        var where = new List<string> { "l.FacilityId = @f" };
        q = Clean(q, 60);
        if (q is not null) where.Add("(l.Name LIKE @like OR l.Mobile LIKE @like OR l.LeadNo LIKE @like OR pt.Uhid LIKE @like OR l.Interest LIKE @like)");
        stage = Clean(stage, 10)?.ToUpperInvariant();
        if (stage is not null) where.Add("l.Stage = @stage");
        else if (open) where.Add("l.Stage NOT IN ('CONVERTED', 'LOST')");
        if (Clean(source, 20) is { } sc) { source = sc.ToUpperInvariant(); where.Add("l.SourceCode = @source"); }
        if (campaignId is not null) where.Add("l.CampaignId = @campaignId");
        int? ownerId = null;
        if (owner == "me") { ownerId = me ?? -1; where.Add("l.OwnerUserId = @ownerId"); }
        else if (owner == "none") where.Add("l.OwnerUserId IS NULL");
        else if (int.TryParse(owner, out var oid)) { ownerId = oid; where.Add("l.OwnerUserId = @ownerId"); }
        if (due == "today") where.Add("l.NextFollowUp <= @today");
        else if (due == "overdue") where.Add("l.NextFollowUp < @today");
        if (from is not null) where.Add("l.CreatedAt >= @fromUtc");
        if (to is not null) where.Add("l.CreatedAt < @toUtc");
        var p = new
        {
            f = who.FacilityId, like = "%" + q + "%", stage, source, campaignId, ownerId, today = D(TodayIst),
            fromUtc = from is { } fd ? D(fd).AddMinutes(-330) : (DateTime?)null, toUtc = to is { } td ? D(td.AddDays(1)).AddMinutes(-330) : (DateTime?)null
        };
        var rows = await c.QueryAsync("SELECT TOP 500 " + LeadCols + LeadFrom + " WHERE " + string.Join(" AND ", where) +
            " ORDER BY CASE WHEN l.Stage IN ('CONVERTED', 'LOST') THEN 1 ELSE 0 END, CASE WHEN l.NextFollowUp IS NULL THEN 1 ELSE 0 END, l.NextFollowUp, l.CreatedAt DESC", p);
        var counts = await c.QueryAsync(@"SELECT Stage AS stage, COUNT(*) AS n FROM crm.Lead WHERE FacilityId = @f AND (Stage NOT IN ('CONVERTED', 'LOST') OR ClosedAt >= DATEADD(day, -30, SYSUTCDATETIME()))
              GROUP BY Stage", new { f = who.FacilityId });
        var dueToday = await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM crm.Lead WHERE FacilityId = @f AND Stage NOT IN ('CONVERTED', 'LOST') AND NextFollowUp <= @today
              AND (@me IS NULL OR OwnerUserId = @me OR OwnerUserId IS NULL)", new { f = who.FacilityId, today = D(TodayIst), me });
        return new { leads = rows, counts, dueToday, me };
    }

    public async Task<object> LeadAsync(HrCaller who, long id)
    {
        await using var c = await _db.OpenAsync();
        await SyncAsync(c, who.FacilityId);
        var l = await c.QuerySingleOrDefaultAsync("SELECT " + LeadCols + LeadFrom + " WHERE l.LeadId = @id AND l.FacilityId = @f", new { id, f = who.FacilityId })
            ?? throw new NotFound("No such lead");
        var activities = await c.QueryAsync(@"SELECT a.ActivityId AS id, a.Kind AS kind, a.Outcome AS outcome, a.StageFrom AS stageFrom, a.StageTo AS stageTo, a.At AS at,
                a.ByUser AS byUser, u.DisplayName AS byName FROM crm.LeadActivity a LEFT JOIN sec.AppUser u ON u.Username = a.ByUser WHERE a.LeadId = @id ORDER BY a.At DESC, a.ActivityId DESC", new { id });
        var followUps = await c.QueryAsync(@"SELECT f.FollowUpId AS id, f.DueDate AS dueDate, f.Note AS note, f.Status AS status, f.Outcome AS outcome, f.DoneAt AS doneAt, f.DoneBy AS doneBy,
                f.AssignedUserId AS assignedUserId, u.DisplayName AS assignedName FROM crm.FollowUp f LEFT JOIN sec.AppUser u ON u.UserId = f.AssignedUserId
              WHERE f.LeadId = @id ORDER BY CASE f.Status WHEN 'OPEN' THEN 0 ELSE 1 END, f.DueDate DESC", new { id });
        // registered patients with the same mobile number: the lead may already be one of them
        var matches = await c.QueryAsync(@"SELECT TOP 5 p.Uhid AS uhid, CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName) AS name, p.GenderCode AS gender, p.Mobile AS mobile
              FROM pat.Patient p WHERE p.Mobile = @m AND p.MergedIntoPatientId IS NULL AND p.FacilityId = @f ORDER BY p.PatientId DESC", new { m = (string)l.mobile, f = who.FacilityId });
        var others = await c.QueryAsync(@"SELECT TOP 5 LeadId AS id, LeadNo AS leadNo, Stage AS stage, CreatedAt AS createdAt, Interest AS interest FROM crm.Lead
              WHERE Mobile = @m AND FacilityId = @f AND LeadId <> @id ORDER BY CreatedAt DESC", new { m = (string)l.mobile, f = who.FacilityId, id });
        object? appointment = null;
        if (l.appointmentId is long aid)
            appointment = await c.QuerySingleOrDefaultAsync(@"SELECT a.AppointmentId AS id, a.ApptDate AS date, CONVERT(varchar(5), a.StartTime, 108) AS startTime, a.Status AS status,
                    CONCAT('Dr ', d.FullName) AS doctorName, dp.Name AS departmentName FROM opd.Appointment a JOIN opd.Doctor d ON d.DoctorId = a.DoctorId
                    LEFT JOIN core.Department dp ON dp.DepartmentId = d.DepartmentId WHERE a.AppointmentId = @aid", new { aid });
        return new { lead = l, activities, followUps, matches, others, appointment };
    }

    public async Task<object> SaveLeadAsync(HrCaller who, long? id, LeadInput b)
    {
        var errors = new Dictionary<string, string[]>();
        var name = Clean(b.Name, 120);
        if (name is null || name.Length < 2) errors["name"] = new[] { "Enter the name" };
        var mobile = Regex.Replace(b.Mobile ?? "", @"[\s-]", "");
        if (mobile.StartsWith("+91")) mobile = mobile[3..];
        if (mobile.Length == 11 && mobile.StartsWith('0')) mobile = mobile[1..];
        if (!MobileRx().IsMatch(mobile)) errors["mobile"] = new[] { "Enter a 10-digit mobile number" };
        var email = Clean(b.Email, 120);
        if (email is not null && !EmailRx().IsMatch(email)) errors["email"] = new[] { "Enter a valid e-mail address" };
        if (b.AgeYears is < 0 or > 120) errors["ageYears"] = new[] { "Age is 0 to 120 years" };
        var gender = Clean(b.Gender, 20)?.ToUpperInvariant();
        var source = Clean(b.SourceCode, 20)?.ToUpperInvariant();
        if (source is null) errors["sourceCode"] = new[] { "Choose where the lead came from" };
        var priority = (Clean(b.Priority, 4) ?? "WARM").ToUpperInvariant();
        if (priority is not ("HOT" or "WARM" or "COLD")) errors["priority"] = new[] { "Choose hot, warm or cold" };
        if (id is null && b.FollowUpDate is { } fu && fu < TodayIst) errors["followUpDate"] = new[] { "The follow-up cannot be in the past" };
        if (errors.Count > 0) throw new ValidationFailed(errors);

        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = 'CRM_SOURCE' AND Code = @source", new { source }, tx) == 0)
            throw Invalid("sourceCode", "Choose where the lead came from");
        if (b.CampaignId is { } cid && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM crm.Campaign WHERE CampaignId = @cid AND FacilityId = @f", new { cid, f = who.FacilityId }, tx) == 0)
            throw Invalid("campaignId", "Choose the campaign from the list");
        if (b.DepartmentId is { } did && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE DepartmentId = @did AND FacilityId = @f", new { did, f = who.FacilityId }, tx) == 0)
            throw Invalid("departmentId", "Choose the department from the list");
        if (b.ReferrerId is { } rfid && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM crm.Referrer WHERE ReferrerId = @rfid AND FacilityId = @f", new { rfid, f = who.FacilityId }, tx) == 0)
            throw Invalid("referrerId", "Choose the referrer from the list");
        await CheckUser(c, tx, b.OwnerUserId, "ownerUserId");
        long? patientId = null;
        if (!string.IsNullOrWhiteSpace(b.Uhid)) patientId = (await PatientAsync(c, tx, b.Uhid, who)).Id;
        var me = await MyUserId(c, tx, who.Username);
        var values = new
        {
            name, mobile, email, gender, age = b.AgeYears, city = Clean(b.City, 60), source, campaignId = b.CampaignId, departmentId = b.DepartmentId,
            interest = Clean(b.Interest, 200), priority, notes = Clean(b.Notes, 1000), referrerId = b.ReferrerId
        };
        long leadId;
        if (id is null)
        {
            if (b.Force != true)
            {
                var open = await c.QueryFirstOrDefaultAsync<string?>(@"SELECT TOP 1 LeadNo FROM crm.Lead WHERE FacilityId = @f AND Mobile = @mobile AND Stage NOT IN ('CONVERTED', 'LOST')",
                    new { f = who.FacilityId, mobile }, tx);
                if (open is not null) throw new OpdConflict($"Lead {open} for this mobile number is still open. Open it instead, or save this one as a new lead anyway.");
            }
            // a lead someone adds is theirs unless they give it to another person (or have no right to work leads)
            var ownerId = b.OwnerUserId ?? (who.Can("crm.leads") ? me : null);
            if (ownerId is not null && ownerId != me && !who.Can("crm.manage")) throw new Forbidden("Only a CRM manager can give a lead to someone else.");
            var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, who.FacilityId, "CRMLEAD");
            leadId = await c.ExecuteScalarAsync<long>(@"INSERT crm.Lead (FacilityId, LeadNo, Name, Mobile, Email, GenderCode, AgeYears, City, SourceCode, CampaignId, DepartmentId,
                    Interest, Priority, Stage, OwnerUserId, PatientId, Notes, ReferrerId, CreatedBy) OUTPUT INSERTED.LeadId
                VALUES (@f, @no, @name, @mobile, @email, @gender, @age, @city, @source, @campaignId, @departmentId, @interest, @priority, 'NEW', @ownerId, @patientId, @notes, @referrerId, @by)",
                new { f = who.FacilityId, no, values.name, values.mobile, values.email, values.gender, values.age, values.city, values.source, values.campaignId,
                      values.departmentId, values.interest, values.priority, ownerId, patientId, values.notes, values.referrerId, by = who.Username }, tx);
            await Log(c, tx, leadId, "CREATE", values.interest, who.Username, null, "NEW");
            var fuDate = b.FollowUpDate ?? TodayIst;
            await c.ExecuteAsync(@"INSERT crm.FollowUp (FacilityId, LeadId, Kind, DueDate, AssignedUserId, Note, CreatedBy)
                VALUES (@f, @leadId, 'LEAD', @due, @ownerId, @note, @by)",
                new { f = who.FacilityId, leadId, due = D(fuDate), ownerId, note = Clean(b.FollowUpNote, 300) ?? "First call", by = who.Username }, tx);
            await NextDue(c, tx, leadId);
            await Audit(c, tx, "CrmLead", leadId.ToString(), "C", values, who.Username);
        }
        else
        {
            leadId = id.Value;
            var cur = await c.QuerySingleOrDefaultAsync<(string Stage, int? Owner)>("SELECT Stage, OwnerUserId AS Owner FROM crm.Lead WHERE LeadId = @leadId AND FacilityId = @f",
                new { leadId, f = who.FacilityId }, tx);
            if (cur.Stage is null) throw new NotFound("No such lead");
            await c.ExecuteAsync(@"UPDATE crm.Lead SET Name = @name, Mobile = @mobile, Email = @email, GenderCode = @gender, AgeYears = @age, City = @city, SourceCode = @source,
                    CampaignId = @campaignId, DepartmentId = @departmentId, Interest = @interest, Priority = @priority, Notes = @notes, ReferrerId = @referrerId,
                    PatientId = ISNULL(@patientId, PatientId), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE LeadId = @leadId",
                new { values.name, values.mobile, values.email, values.gender, values.age, values.city, values.source, values.campaignId, values.departmentId,
                      values.interest, values.priority, values.notes, values.referrerId, patientId, by = who.Username, leadId }, tx);
            await Audit(c, tx, "CrmLead", leadId.ToString(), "U", values, who.Username);
        }
        await tx.CommitAsync();
        return new { id = leadId };
    }

    /// <summary>Records a call, visit, message or note; may move the lead's stage and plan the next follow-up (the open one is then done).</summary>
    public async Task<object> ActivityAsync(HrCaller who, long id, LeadActivityInput b)
    {
        var kind = (Clean(b.Kind, 10) ?? "NOTE").ToUpperInvariant();
        if (!ActivityKinds.ContainsKey(kind)) throw Invalid("kind", "Choose what was done");
        var outcome = Clean(b.Outcome, 500);
        var to = Clean(b.StageTo, 10)?.ToUpperInvariant();
        if (to is not null && !(to is "NEW" or "CONTACTED" or "INTERESTED" or "LOST")) throw Invalid("stageTo", "Book an appointment or convert the lead with their own buttons");
        if (outcome is null && to is null && b.FollowUpDate is null) throw Invalid("outcome", "Write what happened");
        if (b.FollowUpDate is { } fd && fd < TodayIst) throw Invalid("followUpDate", "The next follow-up cannot be in the past");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var cur = await c.QuerySingleOrDefaultAsync<(string Stage, int? Owner)>("SELECT Stage, OwnerUserId AS Owner FROM crm.Lead WITH (UPDLOCK) WHERE LeadId = @id AND FacilityId = @f",
            new { id, f = who.FacilityId }, tx);
        if (cur.Stage is null) throw new NotFound("No such lead");
        if (cur.Stage is "CONVERTED" or "LOST" && to is null && kind != "NOTE") throw new OpdConflict("This lead is closed. Reopen it first, or add a note.");
        string? lostCode = null;
        if (to == "LOST")
        {
            lostCode = Clean(b.LostCode, 20)?.ToUpperInvariant() ?? throw Invalid("lostCode", "Say why the lead is lost");
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = 'CRM_LOST' AND Code = @lostCode", new { lostCode }, tx) == 0)
                throw Invalid("lostCode", "Say why the lead is lost");
        }
        await Log(c, tx, id, kind, outcome, who.Username);
        // a contact moves a new lead on to Contacted by itself
        if (to is null && cur.Stage == "NEW" && kind != "NOTE") to = "CONTACTED";
        if (to is not null && to != cur.Stage)
        {
            await c.ExecuteAsync(@"UPDATE crm.Lead SET Stage = @to, LostCode = @lostCode, LostNote = @lostNote, ClosedAt = CASE WHEN @to = 'LOST' THEN SYSUTCDATETIME() ELSE NULL END,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE LeadId = @id",
                new { to, lostCode, lostNote = Clean(b.LostNote, 200), by = who.Username, id }, tx);
            await Log(c, tx, id, "STAGE", to == "LOST" ? Clean(b.LostNote, 200) : null, who.Username, cur.Stage, to);
        }
        // the open follow-ups are done by this contact (all of them when the lead is lost); a next date makes a new one
        if (kind != "NOTE" || to == "LOST")
            await c.ExecuteAsync(@"UPDATE crm.FollowUp SET Status = CASE WHEN @lost = 1 THEN 'CANCELLED' ELSE 'DONE' END, Outcome = @outcome, DoneAt = SYSUTCDATETIME(), DoneBy = @by
                  WHERE LeadId = @id AND Status = 'OPEN' AND (@lost = 1 OR DueDate <= @today OR @next IS NOT NULL)",
                new { id, outcome = outcome ?? ActivityKinds[kind], by = who.Username, lost = to == "LOST", today = D(TodayIst), next = b.FollowUpDate is { } n1 ? D(n1) : (DateTime?)null }, tx);
        if (b.FollowUpDate is { } next && to != "LOST")
            await c.ExecuteAsync(@"INSERT crm.FollowUp (FacilityId, LeadId, Kind, DueDate, AssignedUserId, Note, CreatedBy) VALUES (@f, @id, 'LEAD', @due, @owner, @note, @by)",
                new { f = who.FacilityId, id, due = D(next), owner = cur.Owner, note = Clean(b.FollowUpNote, 300), by = who.Username }, tx);
        await NextDue(c, tx, id);
        await c.ExecuteAsync("UPDATE crm.Lead SET UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE LeadId = @id", new { id, by = who.Username }, tx);
        await tx.CommitAsync();
        return new { id };
    }

    public async Task AssignAsync(HrCaller who, long id, LeadAssignInput b)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var me = await MyUserId(c, tx, who.Username);
        var cur = await c.QuerySingleOrDefaultAsync<(string Stage, int? Owner)>("SELECT Stage, OwnerUserId AS Owner FROM crm.Lead WITH (UPDLOCK) WHERE LeadId = @id AND FacilityId = @f",
            new { id, f = who.FacilityId }, tx);
        if (cur.Stage is null) throw new NotFound("No such lead");
        // anyone who works leads can take a lead nobody has; giving it to another person is for a CRM manager
        if (!who.Can("crm.manage") && !(b.OwnerUserId == me && cur.Owner is null)) throw new Forbidden("Only a CRM manager can give a lead to someone else.");
        await CheckUser(c, tx, b.OwnerUserId, "ownerUserId");
        var name = b.OwnerUserId is { } uid ? await c.ExecuteScalarAsync<string>("SELECT DisplayName FROM sec.AppUser WHERE UserId = @uid", new { uid }, tx) : null;
        await c.ExecuteAsync("UPDATE crm.Lead SET OwnerUserId = @o, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE LeadId = @id; UPDATE crm.FollowUp SET AssignedUserId = @o WHERE LeadId = @id AND Status = 'OPEN'",
            new { o = b.OwnerUserId, by = who.Username, id }, tx);
        await Log(c, tx, id, "ASSIGN", name is null ? "Not given to anyone" : "Given to " + name, who.Username);
        await tx.CommitAsync();
    }

    /// <summary>A doctor's slots on a day, for booking a lead (the CRM team may not have the OPD screens).</summary>
    public Task<SlotDay> SlotsAsync(HrCaller who, int doctorId, DateOnly date) => _opd.SlotsAsync(doctorId, date, who.FacilityId);

    /// <summary>Books an OPD appointment for the lead (as the patient, when linked; else under the lead's name and mobile).</summary>
    public async Task<object> BookAsync(HrCaller who, long id, LeadBookInput b)
    {
        string uhid; string name; string mobile; string stage; string source;
        await using (var c = await _db.OpenAsync())
        {
            var l = await c.QuerySingleOrDefaultAsync(@"SELECT l.Name AS name, l.Mobile AS mobile, l.Stage AS stage, l.SourceCode AS source, p.Uhid AS uhid, l.AppointmentId AS appointmentId,
                    a.Status AS apptStatus FROM crm.Lead l LEFT JOIN pat.Patient p ON p.PatientId = l.PatientId LEFT JOIN opd.Appointment a ON a.AppointmentId = l.AppointmentId
                  WHERE l.LeadId = @id AND l.FacilityId = @f", new { id, f = who.FacilityId }) ?? throw new NotFound("No such lead");
            if ((string)l.stage is "CONVERTED" or "LOST") throw new OpdConflict("This lead is closed. Reopen it first.");
            if (l.appointmentId is not null && (string?)l.apptStatus == "BOOKED") throw new OpdConflict("This lead already has an appointment booked. Move or cancel it at the front office first.");
            uhid = (string?)l.uhid ?? ""; name = l.name; mobile = l.mobile; stage = l.stage; source = l.source;
        }
        var apptSource = source switch { "WEBSITE" or "SOCIAL" or "WHATSAPP" => "ONLINE", "REFERRAL" => "REFERRAL", "WALK_IN" => "DESK", _ => "PHONE" };
        var appt = await _opd.BookAsync(new BookRequest(b.DoctorId, b.Date, b.StartTime, uhid.Length > 0 ? uhid : null, uhid.Length > 0 ? null : name, uhid.Length > 0 ? null : mobile,
            apptSource, Clean(b.Remarks, 200) ?? "From CRM lead"), who.FacilityId, who.Username);
        await using var c2 = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c2.BeginTransactionAsync();
        await c2.ExecuteAsync(@"UPDATE crm.Lead SET AppointmentId = @aid, Stage = 'BOOKED', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE LeadId = @id;
              UPDATE crm.FollowUp SET Status = 'DONE', Outcome = N'Appointment booked', DoneAt = SYSUTCDATETIME(), DoneBy = @by WHERE LeadId = @id AND Status = 'OPEN'",
            new { aid = appt.Id, by = who.Username, id }, tx);
        await Log(c2, tx, id, "BOOK", $"Appointment with {appt.DoctorName} on {appt.Date:dd MMM yyyy} at {appt.StartTime}", who.Username);
        if (stage != "BOOKED") await Log(c2, tx, id, "STAGE", null, who.Username, stage, "BOOKED");
        await NextDue(c2, tx, id);
        await tx.CommitAsync();
        return appt;
    }

    /// <summary>The lead became a patient (registered, billed or admitted): links the UHID and closes the lead.</summary>
    public async Task ConvertAsync(HrCaller who, long id, LeadConvertInput b)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var p = await PatientAsync(c, tx, b.Uhid, who);
        var stage = await c.ExecuteScalarAsync<string?>("SELECT Stage FROM crm.Lead WITH (UPDLOCK) WHERE LeadId = @id AND FacilityId = @f", new { id, f = who.FacilityId }, tx)
            ?? throw new NotFound("No such lead");
        if (stage == "CONVERTED") throw new OpdConflict("This lead is already converted.");
        await c.ExecuteAsync(@"UPDATE crm.Lead SET Stage = 'CONVERTED', PatientId = @pid, ConvertedAt = SYSUTCDATETIME(), ClosedAt = SYSUTCDATETIME(), LostCode = NULL, LostNote = NULL,
                UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE LeadId = @id;
              UPDATE crm.FollowUp SET Status = 'DONE', Outcome = N'Converted', DoneAt = SYSUTCDATETIME(), DoneBy = @by WHERE LeadId = @id AND Status = 'OPEN'",
            new { pid = p.Id, by = who.Username, id }, tx);
        await Log(c, tx, id, "STAGE", $"Patient {p.Uhid}", who.Username, stage, "CONVERTED");
        await NextDue(c, tx, id);
        await tx.CommitAsync();
    }

    public async Task ReopenAsync(HrCaller who, long id)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var stage = await c.ExecuteScalarAsync<string?>("SELECT Stage FROM crm.Lead WITH (UPDLOCK) WHERE LeadId = @id AND FacilityId = @f", new { id, f = who.FacilityId }, tx)
            ?? throw new NotFound("No such lead");
        if (stage != "LOST") throw new OpdConflict("Only a lost lead can be reopened.");
        await c.ExecuteAsync(@"UPDATE crm.Lead SET Stage = 'CONTACTED', LostCode = NULL, LostNote = NULL, ClosedAt = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE LeadId = @id;
              INSERT crm.FollowUp (FacilityId, LeadId, Kind, DueDate, AssignedUserId, Note, CreatedBy)
              SELECT FacilityId, LeadId, 'LEAD', @today, OwnerUserId, N'Reopened', @by FROM crm.Lead WHERE LeadId = @id",
            new { by = who.Username, id, today = D(TodayIst) }, tx);
        await Log(c, tx, id, "STAGE", "Reopened", who.Username, "LOST", "CONTACTED");
        await NextDue(c, tx, id);
        await tx.CommitAsync();
    }

    /* ================================================================ follow-ups and reminders */

    /// <summary>Open follow-ups. kind: lead or patient; scope: mine (given to me or to nobody) or all; when: today (due today or before), week, all; status OPEN or DONE.</summary>
    public async Task<object> FollowUpsAsync(HrCaller who, string? kind, string? scope, string? when, string? status, string? q)
    {
        await using var c = await _db.OpenAsync();
        await SyncAsync(c, who.FacilityId);
        var me = await MyUserId(c, null, who.Username);
        var where = new List<string> { "f.FacilityId = @f" };
        status = (Clean(status, 10) ?? "OPEN").ToUpperInvariant();
        where.Add(status == "DONE" ? "f.Status IN ('DONE', 'CANCELLED') AND f.DoneAt >= DATEADD(day, -30, SYSUTCDATETIME())" : "f.Status = 'OPEN'");
        if (kind == "lead") where.Add("f.Kind = 'LEAD'");
        else if (kind == "patient") where.Add("f.Kind <> 'LEAD'");
        if (scope == "mine") where.Add("(f.AssignedUserId = @me OR f.AssignedUserId IS NULL)");
        if (status == "OPEN")
        {
            if (when == "today") where.Add("f.DueDate <= @today");
            else if (when == "week") where.Add("f.DueDate <= DATEADD(day, 7, @today)");
        }
        q = Clean(q, 60);
        if (q is not null) where.Add("(l.Name LIKE @like OR l.Mobile LIKE @like OR p.Uhid LIKE @like OR p.Mobile LIKE @like OR p.FirstName LIKE @like OR p.LastName LIKE @like)");
        var rows = await c.QueryAsync(@"SELECT TOP 500 f.FollowUpId AS id, f.Kind AS kind, f.DueDate AS dueDate, f.Note AS note, f.Source AS source, f.FromDate AS fromDate,
                f.TargetDate AS targetDate, f.Status AS status, f.Outcome AS outcome, f.DoneAt AS doneAt, f.DoneBy AS doneBy, f.AssignedUserId AS assignedUserId, u.DisplayName AS assignedName,
                f.LeadId AS leadId, l.LeadNo AS leadNo, l.Stage AS leadStage, l.Interest AS interest, l.Priority AS priority,
                ISNULL(l.Name, CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName)) AS name, ISNULL(l.Mobile, p.Mobile) AS mobile, p.Uhid AS uhid,
                CONCAT('Dr ', d.FullName) AS doctorName, f.DoctorId AS doctorId,
                CASE WHEN f.DueDate < @today THEN DATEDIFF(day, f.DueDate, @today) ELSE 0 END AS daysLate
              FROM crm.FollowUp f LEFT JOIN crm.Lead l ON l.LeadId = f.LeadId LEFT JOIN pat.Patient p ON p.PatientId = ISNULL(f.PatientId, l.PatientId)
              LEFT JOIN sec.AppUser u ON u.UserId = f.AssignedUserId LEFT JOIN opd.Doctor d ON d.DoctorId = f.DoctorId
             WHERE " + string.Join(" AND ", where) + (status == "OPEN" ? " ORDER BY f.DueDate, f.FollowUpId" : " ORDER BY f.DoneAt DESC"),
            new { f = who.FacilityId, me, today = D(TodayIst), like = "%" + q + "%" });
        return new { rows, me };
    }

    /// <summary>A follow-up on a lead, or a reminder for a patient (by UHID).</summary>
    public async Task<object> AddFollowUpAsync(HrCaller who, FollowUpInput b)
    {
        var kind = (Clean(b.Kind, 12) ?? (b.LeadId is null ? "REVISIT" : "LEAD")).ToUpperInvariant();
        if (b.DueDate is not { } due) throw Invalid("dueDate", "Choose the day");
        if (due < TodayIst) throw Invalid("dueDate", "The day cannot be in the past");
        var note = Clean(b.Note, 300);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await CheckUser(c, tx, b.AssignedUserId, "assignedUserId");
        long newId;
        if (b.LeadId is { } lid)
        {
            var owner = await c.QuerySingleOrDefaultAsync<(string Stage, int? Owner)>("SELECT Stage, OwnerUserId AS Owner FROM crm.Lead WHERE LeadId = @lid AND FacilityId = @f", new { lid, f = who.FacilityId }, tx);
            if (owner.Stage is null) throw new NotFound("No such lead");
            if (owner.Stage is "CONVERTED" or "LOST") throw new OpdConflict("This lead is closed.");
            newId = await c.ExecuteScalarAsync<long>(@"INSERT crm.FollowUp (FacilityId, LeadId, Kind, DueDate, AssignedUserId, Note, CreatedBy) OUTPUT INSERTED.FollowUpId
                VALUES (@f, @lid, 'LEAD', @due, @a, @note, @by)", new { f = who.FacilityId, lid, due = D(due), a = b.AssignedUserId ?? owner.Owner, note, by = who.Username }, tx);
            await NextDue(c, tx, lid);
        }
        else
        {
            if (!ReminderKinds.ContainsKey(kind)) throw Invalid("kind", "Choose the kind of reminder");
            var p = await PatientAsync(c, tx, b.Uhid, who);
            if (b.DoctorId is { } did && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opd.Doctor WHERE DoctorId = @did AND FacilityId = @f", new { did, f = who.FacilityId }, tx) == 0)
                throw Invalid("doctorId", "Choose the doctor from the list");
            if (note is null) throw Invalid("note", "Write what the reminder is for");
            newId = await c.ExecuteScalarAsync<long>(@"INSERT crm.FollowUp (FacilityId, PatientId, Kind, DueDate, AssignedUserId, DoctorId, Note, CreatedBy) OUTPUT INSERTED.FollowUpId
                VALUES (@f, @pid, @kind, @due, @a, @did, @note, @by)", new { f = who.FacilityId, pid = p.Id, kind, due = D(due), a = b.AssignedUserId, did = b.DoctorId, note, by = who.Username }, tx);
        }
        await tx.CommitAsync();
        return new { id = newId };
    }

    public async Task DoneAsync(HrCaller who, long id, FollowUpDoneInput b, bool cancel)
    {
        var outcome = Clean(b.Outcome, 300) ?? throw Invalid("outcome", cancel ? "Say why it is not needed" : "Write what happened");
        if (b.NextDate is { } nd && nd < TodayIst) throw Invalid("nextDate", "The next day cannot be in the past");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var r = await c.QuerySingleOrDefaultAsync<(long? LeadId, long? PatientId, string Kind, int? Assigned, int? Doctor, string Status)>(
            "SELECT LeadId, PatientId, Kind, AssignedUserId AS Assigned, DoctorId AS Doctor, Status FROM crm.FollowUp WITH (UPDLOCK) WHERE FollowUpId = @id AND FacilityId = @f",
            new { id, f = who.FacilityId }, tx);
        if (r.Kind is null) throw new NotFound("No such follow-up");
        if (r.Status != "OPEN") throw new OpdConflict("This follow-up is already closed.");
        await c.ExecuteAsync("UPDATE crm.FollowUp SET Status = @s, Outcome = @outcome, DoneAt = SYSUTCDATETIME(), DoneBy = @by WHERE FollowUpId = @id",
            new { s = cancel ? "CANCELLED" : "DONE", outcome, by = who.Username, id }, tx);
        if (!cancel && b.NextDate is { } next)
            await c.ExecuteAsync(@"INSERT crm.FollowUp (FacilityId, LeadId, PatientId, Kind, DueDate, AssignedUserId, DoctorId, Note, CreatedBy)
                VALUES (@f, @lead, @pid, @kind, @due, @a, @d, @note, @by)",
                new { f = who.FacilityId, lead = r.LeadId, pid = r.LeadId is null ? r.PatientId : null, kind = r.Kind, due = D(next), a = r.Assigned, d = r.Doctor,
                      note = Clean(b.NextNote, 300) ?? "Call again", by = who.Username }, tx);
        if (r.LeadId is { } lid)
        {
            await Log(c, tx, lid, "CALL", outcome, who.Username);
            var st = await c.ExecuteScalarAsync<string>("SELECT Stage FROM crm.Lead WHERE LeadId = @lid", new { lid }, tx);
            if (st == "NEW" && !cancel)
            {
                await c.ExecuteAsync("UPDATE crm.Lead SET Stage = 'CONTACTED', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE LeadId = @lid", new { lid, by = who.Username }, tx);
                await Log(c, tx, lid, "STAGE", null, who.Username, "NEW", "CONTACTED");
            }
            await NextDue(c, tx, lid);
        }
        await tx.CommitAsync();
    }

    /* ================================================================ campaigns */

    public async Task<object> CampaignsAsync(HrCaller who, bool all)
    {
        await using var c = await _db.OpenAsync();
        await SyncAsync(c, who.FacilityId);
        return await c.QueryAsync(@"SELECT cp.CampaignId AS id, cp.CampaignNo AS no, cp.Name AS name, cp.Kind AS kind, cp.StartDate AS startDate, cp.EndDate AS endDate,
                cp.Budget AS budget, cp.TargetLeads AS targetLeads, cp.Place AS place, cp.Description AS description, cp.IsActive AS active,
                s.leads, s.[open], s.booked, s.converted, s.lost,
                ISNULL((SELECT SUM(b.NetAmount) FROM bill.Bill b JOIN crm.Lead l ON l.PatientId = b.PatientId
                         WHERE l.CampaignId = cp.CampaignId AND l.Stage = 'CONVERTED' AND b.Status = 'FINAL' AND b.BillDate >= l.CreatedAt), 0) AS revenue
              FROM crm.Campaign cp
              OUTER APPLY (SELECT COUNT(*) AS leads, SUM(CASE WHEN l.Stage IN ('NEW', 'CONTACTED', 'INTERESTED') THEN 1 ELSE 0 END) AS [open],
                                  SUM(CASE WHEN l.Stage = 'BOOKED' THEN 1 ELSE 0 END) AS booked, SUM(CASE WHEN l.Stage = 'CONVERTED' THEN 1 ELSE 0 END) AS converted,
                                  SUM(CASE WHEN l.Stage = 'LOST' THEN 1 ELSE 0 END) AS lost FROM crm.Lead l WHERE l.CampaignId = cp.CampaignId) s
             WHERE cp.FacilityId = @f AND (@all = 1 OR cp.IsActive = 1) ORDER BY cp.IsActive DESC, cp.StartDate DESC", new { f = who.FacilityId, all });
    }

    public async Task<object> SaveCampaignAsync(HrCaller who, int? id, CampaignInput b)
    {
        var errors = new Dictionary<string, string[]>();
        var name = Clean(b.Name, 120);
        if (name is null) errors["name"] = new[] { "Give the campaign a name" };
        var kind = (Clean(b.Kind, 10) ?? "").ToUpperInvariant();
        if (!CampaignKinds.ContainsKey(kind)) errors["kind"] = new[] { "Choose the kind of campaign" };
        if (b.StartDate is null) errors["startDate"] = new[] { "Choose the start date" };
        if (b.EndDate is { } e && b.StartDate is { } s && e < s) errors["endDate"] = new[] { "The end date is before the start" };
        if (b.Budget is < 0 or > 100_000_000) errors["budget"] = new[] { "Enter the budget in rupees" };
        if (b.TargetLeads is < 1 or > 1_000_000) errors["targetLeads"] = new[] { "Enter the number of leads hoped for" };
        if (errors.Count > 0) throw new ValidationFailed(errors);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var v = new { name, kind, start = D(b.StartDate!.Value), end = b.EndDate is { } ed ? D(ed) : (DateTime?)null, budget = b.Budget, target = b.TargetLeads,
                      place = Clean(b.Place, 150), description = Clean(b.Description, 1000), active = b.Active ?? true };
        int cid;
        if (id is null)
        {
            var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, who.FacilityId, "CRMCMP");
            cid = await c.ExecuteScalarAsync<int>(@"INSERT crm.Campaign (FacilityId, CampaignNo, Name, Kind, StartDate, EndDate, Budget, TargetLeads, Place, Description, IsActive, CreatedBy)
                OUTPUT INSERTED.CampaignId VALUES (@f, @no, @name, @kind, @start, @end, @budget, @target, @place, @description, @active, @by)",
                new { f = who.FacilityId, no, v.name, v.kind, v.start, v.end, v.budget, v.target, v.place, v.description, v.active, by = who.Username }, tx);
        }
        else
        {
            cid = id.Value;
            var n = await c.ExecuteAsync(@"UPDATE crm.Campaign SET Name = @name, Kind = @kind, StartDate = @start, EndDate = @end, Budget = @budget, TargetLeads = @target, Place = @place,
                    Description = @description, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE CampaignId = @cid AND FacilityId = @f",
                new { v.name, v.kind, v.start, v.end, v.budget, v.target, v.place, v.description, v.active, by = who.Username, cid, f = who.FacilityId }, tx);
            if (n == 0) throw new NotFound("No such campaign");
        }
        await Audit(c, tx, "CrmCampaign", cid.ToString(), id is null ? "C" : "U", v, who.Username);
        await tx.CommitAsync();
        return new { id = cid };
    }

    /* ================================================================ dashboard */

    public async Task<object> DashboardAsync(HrCaller who, DateOnly? from, DateOnly? to)
    {
        var f0 = from ?? TodayIst.AddDays(-29); var t0 = to ?? TodayIst;
        if (t0 < f0) throw Invalid("to", "The end date is before the start");
        await using var c = await _db.OpenAsync();
        await SyncAsync(c, who.FacilityId);
        var p = new { f = who.FacilityId, fromUtc = D(f0).AddMinutes(-330), toUtc = D(t0.AddDays(1)).AddMinutes(-330), today = D(TodayIst) };
        const string inRange = "l.FacilityId = @f AND l.CreatedAt >= @fromUtc AND l.CreatedAt < @toUtc";
        var totals = await c.QuerySingleAsync(@"SELECT COUNT(*) AS leads,
                SUM(CASE WHEN l.Stage = 'CONVERTED' THEN 1 ELSE 0 END) AS converted, SUM(CASE WHEN l.Stage = 'LOST' THEN 1 ELSE 0 END) AS lost,
                SUM(CASE WHEN l.Stage = 'BOOKED' THEN 1 ELSE 0 END) AS booked, SUM(CASE WHEN l.Stage IN ('NEW', 'CONTACTED', 'INTERESTED') THEN 1 ELSE 0 END) AS [open],
                SUM(CASE WHEN l.Priority = 'HOT' AND l.Stage NOT IN ('CONVERTED', 'LOST') THEN 1 ELSE 0 END) AS hot,
                AVG(CASE WHEN l.Stage = 'CONVERTED' THEN DATEDIFF(hour, l.CreatedAt, l.ConvertedAt) / 24.0 END) AS daysToConvert,
                AVG(DATEDIFF(minute, l.CreatedAt, fc.firstAt) / 60.0) AS hoursToFirstContact
              FROM crm.Lead l OUTER APPLY (SELECT MIN(a.At) AS firstAt FROM crm.LeadActivity a
                                           WHERE a.LeadId = l.LeadId AND a.Kind IN ('CALL', 'VISIT', 'WHATSAPP', 'SMS', 'EMAIL')) fc WHERE " + inRange, p);
        var overdue = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM crm.FollowUp WHERE FacilityId = @f AND Status = 'OPEN' AND DueDate < @today", p);
        var dueToday = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM crm.FollowUp WHERE FacilityId = @f AND Status = 'OPEN' AND DueDate = @today", p);
        var reminders = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM crm.FollowUp WHERE FacilityId = @f AND Status = 'OPEN' AND Kind <> 'LEAD' AND DueDate <= @today", p);
        var bySource = await c.QueryAsync(@"SELECT l.SourceCode AS code, ISNULL(v.Name, l.SourceCode) AS name, COUNT(*) AS leads, SUM(CASE WHEN l.Stage = 'CONVERTED' THEN 1 ELSE 0 END) AS converted
              FROM crm.Lead l LEFT JOIN core.LookupValue v ON v.TypeCode = 'CRM_SOURCE' AND v.Code = l.SourceCode WHERE " + inRange + " GROUP BY l.SourceCode, v.Name ORDER BY COUNT(*) DESC", p);
        var byStage = await c.QueryAsync("SELECT l.Stage AS stage, COUNT(*) AS n FROM crm.Lead l WHERE " + inRange + " GROUP BY l.Stage", p);
        var byOwner = await c.QueryAsync(@"SELECT ISNULL(u.DisplayName, N'Not given to anyone') AS name, COUNT(*) AS leads, SUM(CASE WHEN l.Stage = 'CONVERTED' THEN 1 ELSE 0 END) AS converted,
                SUM(CASE WHEN l.Stage NOT IN ('CONVERTED', 'LOST') AND l.NextFollowUp < @today THEN 1 ELSE 0 END) AS overdue
              FROM crm.Lead l LEFT JOIN sec.AppUser u ON u.UserId = l.OwnerUserId WHERE " + inRange + " GROUP BY u.DisplayName ORDER BY COUNT(*) DESC", p);
        var byLost = await c.QueryAsync(@"SELECT ISNULL(v.Name, l.LostCode) AS name, COUNT(*) AS n FROM crm.Lead l LEFT JOIN core.LookupValue v ON v.TypeCode = 'CRM_LOST' AND v.Code = l.LostCode
              WHERE " + inRange + " AND l.Stage = 'LOST' GROUP BY v.Name, l.LostCode ORDER BY COUNT(*) DESC", p);
        var byDepartment = await c.QueryAsync(@"SELECT ISNULL(d.Name, N'Not given') AS name, COUNT(*) AS leads, SUM(CASE WHEN l.Stage = 'CONVERTED' THEN 1 ELSE 0 END) AS converted
              FROM crm.Lead l LEFT JOIN core.Department d ON d.DepartmentId = l.DepartmentId WHERE " + inRange + " GROUP BY d.Name ORDER BY COUNT(*) DESC", p);
        var byDay = await c.QueryAsync(@"SELECT CAST(DATEADD(minute, 330, l.CreatedAt) AS date) AS day, COUNT(*) AS leads, SUM(CASE WHEN l.Stage = 'CONVERTED' THEN 1 ELSE 0 END) AS converted
              FROM crm.Lead l WHERE " + inRange + " GROUP BY CAST(DATEADD(minute, 330, l.CreatedAt) AS date) ORDER BY day", p);
        return new { from = f0, to = t0, totals, overdue, dueToday, reminders, bySource, byStage, byOwner, byLost, byDepartment, byDay };
    }
}
