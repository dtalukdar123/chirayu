using System.Data;
using System.Text.Json;
using Dapper;
using Hmis.Api.Billing;
using Hmis.Api.Data;
using Hmis.Api.Hr;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Ot;

/* ---------------------------------------------------------------- inputs (change 114) */
public sealed record TheatreInput(string? Code, string? Name, string? Kind, int? ServiceId, int? SortOrder, bool? Active);
public sealed record OtSettingInput(decimal? AnaesthesiaPct, decimal? AssistantPct, int? MinBillMinutes, int? BillStepMinutes);
public sealed record SurgeryInput(string? Uhid, int? ProcedureServiceId, string? ProcedureName, string? Side, string? Urgency, string? Diagnosis, int? SurgeonId,
    int? AssistantId, int? AnaesthetistId, string? AnaesthesiaType, DateOnly? PlannedDate, int? EstimatedMinutes, bool? ConsentTaken, string? PreOpNotes);
public sealed record OtScheduleInput(int? TheatreId, DateTime? Start, int? Minutes, int? AnaesthetistId, bool? Force);
public sealed record OtReasonInput(string? Reason);
public sealed record OtTimeInput(DateTime? At);
public sealed record OtChecklistInput(Dictionary<string, string>? Answers, string? Notes);
public sealed record OtStaffInput(string? Role, string? Name);
public sealed record SurgeryNotesInput(string? OperativeNotes, string? Findings, string? Implants, int? BloodLossMl, string? PostOpOrders, List<OtStaffInput>? Staff,
    int? AssistantId, int? AnaesthetistId, string? AnaesthesiaType);
public sealed record OtItemLine(int ItemId, int Qty);
public sealed record OtConsumablesInput(int? StoreId, List<OtItemLine>? Lines, string? Remarks);
public sealed record OtBillLine(string? Kind, int? ServiceId, int? DoctorId, decimal? Rate, string? Remarks);
public sealed record OtBillInput(List<OtBillLine>? Lines);

/// <summary>
/// Operation theatre (change 114): surgery requests, the OT schedule by theatre, the WHO surgical safety checklist (sign in,
/// time out, sign out), times in the theatre, operative notes, OT consumables (a pharmacy request charged to the IP account)
/// and surgery billing (surgeon, assistant, anaesthesia and OT time posted to the IP bill).
/// The checklist guards the theatre: no patient in without the sign in, no incision without the time out, no patient out
/// without the sign out.
/// </summary>
public sealed partial class OtService
{
    private readonly Db _db;
    private readonly IpBillingService _ip;
    private readonly int _off;
    public OtService(Db db, IpBillingService ip, IConfiguration cfg) { _db = db; _ip = ip; _off = cfg.GetValue("Hospital:UtcOffsetMinutes", 330); }

    private DateTime NowLocal => DateTime.UtcNow.AddMinutes(_off);
    private DateOnly Today => DateOnly.FromDateTime(NowLocal);
    private DateTime ToUtc(DateTime local) => DateTime.SpecifyKind(local, DateTimeKind.Unspecified).AddMinutes(-_off);
    private DateTime UtcStart(DateOnly d) => d.ToDateTime(TimeOnly.MinValue).AddMinutes(-_off);
    private string Fy { get { var n = NowLocal; var s = n.Month >= 4 ? n.Year : n.Year - 1; return $"{s % 100:D2}-{(s + 1) % 100:D2}"; } }
    private static string? Clean(string? s, int max) { s = s?.Trim(); return string.IsNullOrEmpty(s) ? null : s.Length > max ? s[..max] : s; }
    private static ValidationFailed Invalid(string f, string m) => new(new() { [f] = new[] { m } });

    public static readonly Dictionary<string, string> AnaesTypes = new()
    { ["GA"] = "General", ["SPINAL"] = "Spinal", ["EPIDURAL"] = "Epidural", ["BLOCK"] = "Nerve block", ["LOCAL"] = "Local", ["SEDATION"] = "Sedation" };
    private static readonly string[] Sides = { "NA", "LEFT", "RIGHT", "BOTH" };
    private static readonly string[] Urgencies = { "ELECTIVE", "URGENT", "EMERGENCY" };
    private static readonly string[] Kinds = { "MAJOR", "MINOR", "CATH", "DAYCARE" };

    /// <summary>The WHO surgical safety checklist. CONFIRM items must be YES (or NA where allowed); ASK items take YES or NO.</summary>
    public sealed record CheckItem(string Key, string Text, string Type, bool AllowNa = false);
    public static readonly Dictionary<string, CheckItem[]> Checklist = new()
    {
        ["SIGN_IN"] = new CheckItem[]
        {
            new("identity", "Patient has confirmed identity, site, procedure and consent", "CONFIRM"),
            new("site", "Site marked", "CONFIRM", true),
            new("anaes", "Anaesthesia machine and medication check complete", "CONFIRM"),
            new("oximeter", "Pulse oximeter on the patient and working", "CONFIRM"),
            new("allergy", "Does the patient have a known allergy?", "ASK"),
            new("airway", "Difficult airway or aspiration risk?", "ASK"),
            new("bloodloss", "Risk of more than 500 ml blood loss (7 ml/kg in children)?", "ASK"),
            new("access", "If so: two IVs or central access and fluids planned", "CONFIRM", true)
        },
        ["TIME_OUT"] = new CheckItem[]
        {
            new("team", "All team members have introduced themselves by name and role", "CONFIRM"),
            new("confirm", "Surgeon, anaesthetist and nurse confirm patient, site and procedure", "CONFIRM"),
            new("antibiotic", "Antibiotic prophylaxis given within the last 60 minutes", "CONFIRM", true),
            new("surgeon", "Surgeon: critical steps, case duration, anticipated blood loss reviewed", "CONFIRM"),
            new("anaesthetist", "Anaesthetist: patient-specific concerns reviewed", "CONFIRM"),
            new("sterility", "Nursing: sterility confirmed, equipment issues or concerns raised", "CONFIRM"),
            new("imaging", "Essential imaging displayed", "CONFIRM", true)
        },
        ["SIGN_OUT"] = new CheckItem[]
        {
            new("recorded", "Name of the procedure recorded", "CONFIRM"),
            new("counts", "Instrument, sponge and needle counts are correct", "CONFIRM"),
            new("specimen", "Specimen labelled (read aloud, with the patient's name)", "CONFIRM", true),
            new("equipment", "Equipment problems to be addressed noted", "CONFIRM"),
            new("recovery", "Key concerns for recovery and management reviewed", "CONFIRM")
        }
    };

    private static async Task<int> NextNumber(SqlConnection c, IDbTransaction tx, int f, string kind, string fy)
    {
        var p = new DynamicParameters();
        p.Add("@FacilityId", f); p.Add("@Kind", kind); p.Add("@Period", fy);
        p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
        await c.ExecuteAsync("bill.usp_NextNumber", p, tx, commandType: CommandType.StoredProcedure);
        return p.Get<int>("@Number");
    }

    private static Task Audit(SqlConnection c, IDbTransaction? tx, string key, string action, object values, string by) =>
        c.ExecuteAsync("INSERT audit.ChangeLog (EntityName, EntityKey, Action, NewValues, ChangedBy) VALUES ('ot.Surgery', @key, @action, @json, @by)",
            new { key, action, json = JsonSerializer.Serialize(values), by }, tx);

    private static async Task CheckDoctor(SqlConnection c, IDbTransaction? tx, int f, int? id, string field)
    {
        if (id is null) return;
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opd.Doctor WHERE DoctorId = @id AND FacilityId = @f AND IsActive = 1", new { id, f }, tx) == 0)
            throw Invalid(field, "Choose the doctor from the list");
    }

    /* ================================================================ set-up */

    public async Task<object> SetupAsync(HrCaller who)
    {
        await using var c = await _db.OpenAsync();
        var theatres = await c.QueryAsync(@"SELECT t.TheatreId AS id, t.Code AS code, t.Name AS name, t.Kind AS kind, t.ServiceId AS serviceId, s.Name AS serviceName,
                t.SortOrder AS sortOrder, t.IsActive AS active
              FROM ot.Theatre t LEFT JOIN bill.Service s ON s.ServiceId = t.ServiceId WHERE t.FacilityId = @f ORDER BY t.SortOrder, t.Name", new { f = who.FacilityId });
        var doctors = await c.QueryAsync(@"SELECT d.DoctorId AS id, CONCAT('Dr ', d.FullName) AS name, dp.Name AS department FROM opd.Doctor d
              LEFT JOIN core.Department dp ON dp.DepartmentId = d.DepartmentId WHERE d.FacilityId = @f AND d.IsActive = 1 ORDER BY d.FullName", new { f = who.FacilityId });
        var settings = await c.QuerySingleOrDefaultAsync(@"SELECT AnaesthesiaPct AS anaesthesiaPct, AssistantPct AS assistantPct, MinBillMinutes AS minBillMinutes, BillStepMinutes AS billStepMinutes
              FROM ot.Setting WHERE FacilityId = @f", new { f = who.FacilityId });
        var services = await c.QueryAsync(@"SELECT ServiceId AS id, Code AS code, Name AS name, GroupCode AS groupCode, Price AS price FROM bill.Service
              WHERE FacilityId = @f AND IsActive = 1 AND GroupCode IN ('SURG', 'PROC') ORDER BY GroupCode DESC, Name", new { f = who.FacilityId });
        return new
        {
            theatres, doctors, settings, services,
            anaesthesia = AnaesTypes.Select(a => new { code = a.Key, name = a.Value }),
            checklist = Checklist.ToDictionary(k => k.Key, v => v.Value.Select(i => new { key = i.Key, text = i.Text, type = i.Type, allowNa = i.AllowNa })),
            can = new { request = who.Can("ot.request") || who.Can("ot.schedule"), schedule = who.Can("ot.schedule"), nurse = who.Can("ot.nurse"), bill = who.Can("ot.bill"), anaes = who.Can("ot.anaes") }
        };
    }

    public async Task<object> SaveTheatreAsync(HrCaller who, int? id, TheatreInput b)
    {
        var code = Clean(b.Code, 20)?.ToUpperInvariant() ?? throw Invalid("code", "Give the theatre a short code, like OT1");
        var name = Clean(b.Name, 80) ?? throw Invalid("name", "Give the theatre a name");
        var kind = (Clean(b.Kind, 10) ?? "MAJOR").ToUpperInvariant();
        if (!Kinds.Contains(kind)) throw Invalid("kind", "Major, minor, cath lab or day care");
        await using var c = await _db.OpenAsync();
        if (b.ServiceId is { } sid && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bill.Service WHERE ServiceId = @sid AND FacilityId = @f AND IsActive = 1", new { sid, f = who.FacilityId }) == 0)
            throw Invalid("serviceId", "Choose the service from the list");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ot.Theatre WHERE FacilityId = @f AND Code = @code AND TheatreId <> ISNULL(@id, 0)", new { f = who.FacilityId, code, id }) > 0)
            throw new OpdConflict($"Another theatre has the code {code}.");
        if (id is null)
            id = await c.ExecuteScalarAsync<int>(@"INSERT ot.Theatre (FacilityId, Code, Name, Kind, ServiceId, SortOrder, IsActive, CreatedBy) OUTPUT INSERTED.TheatreId
                VALUES (@f, @code, @name, @kind, @sid, @sort, @active, @by)", new { f = who.FacilityId, code, name, kind, sid = b.ServiceId, sort = b.SortOrder ?? 0, active = b.Active ?? true, by = who.Username });
        else if (await c.ExecuteAsync("UPDATE ot.Theatre SET Code = @code, Name = @name, Kind = @kind, ServiceId = @sid, SortOrder = @sort, IsActive = @active WHERE TheatreId = @id AND FacilityId = @f",
                     new { code, name, kind, sid = b.ServiceId, sort = b.SortOrder ?? 0, active = b.Active ?? true, id, f = who.FacilityId }) == 0)
            throw new NotFound("No such theatre");
        return new { id };
    }

    public async Task SaveSettingsAsync(HrCaller who, OtSettingInput b)
    {
        if (b.AnaesthesiaPct is not { } an || an is < 0 or > 100) throw Invalid("anaesthesiaPct", "Anaesthesia: 0 to 100% of the surgeon's fee");
        if (b.AssistantPct is not { } asst || asst is < 0 or > 100) throw Invalid("assistantPct", "Assistant: 0 to 100% of the surgeon's fee");
        if (b.MinBillMinutes is not { } min || min is < 0 or > 600) throw Invalid("minBillMinutes", "Least OT time charged: 0 to 600 minutes");
        if (b.BillStepMinutes is not { } step || step is < 1 or > 120) throw Invalid("billStepMinutes", "Charged in steps of 1 to 120 minutes");
        await using var c = await _db.OpenAsync();
        await c.ExecuteAsync(@"MERGE ot.Setting AS t USING (SELECT @f AS FacilityId) s ON t.FacilityId = s.FacilityId
            WHEN MATCHED THEN UPDATE SET AnaesthesiaPct = @an, AssistantPct = @asst, MinBillMinutes = @min, BillStepMinutes = @step, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
            WHEN NOT MATCHED THEN INSERT (FacilityId, AnaesthesiaPct, AssistantPct, MinBillMinutes, BillStepMinutes, UpdatedAt, UpdatedBy) VALUES (@f, @an, @asst, @min, @step, SYSUTCDATETIME(), @by);",
            new { f = who.FacilityId, an, asst, min, step, by = who.Username });
    }

    /* ================================================================ lists */

    private const string ListCols = @"s.SurgeryId AS id, s.SurgeryNo AS no, s.Status AS status, s.Urgency AS urgency, s.ProcedureName AS procedureName, s.Side AS side,
        s.PlannedDate AS plannedDate, s.EstimatedMinutes AS estimatedMinutes, s.TheatreId AS theatreId, t.Name AS theatreName, s.ScheduledStart AS scheduledStart, s.ScheduledEnd AS scheduledEnd,
        s.InAt AS inAt, s.OutAt AS outAt, s.BilledAt AS billedAt, s.AdmissionId AS admissionId, a.IpNo AS ipNo, p.Uhid AS uhid,
        CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName) AS patientName, p.GenderCode AS gender, p.DateOfBirth AS dob,
        CONCAT('Dr ', sd.FullName) AS surgeonName, CASE WHEN ad.FullName IS NULL THEN NULL ELSE CONCAT('Dr ', ad.FullName) END AS anaesthetistName, s.AnaesthesiaType AS anaesthesiaType, s.ConsentTaken AS consentTaken,
        (SELECT STRING_AGG(c.Phase, ',') FROM ot.Checklist c WHERE c.SurgeryId = s.SurgeryId) AS checklist,
        (SELECT COUNT(*) FROM ot.SurgeryIndent i WHERE i.SurgeryId = s.SurgeryId) AS indents,
        (SELECT COUNT(*) FROM bill.IpCharge x WHERE x.AdmissionId = s.AdmissionId AND x.AutoKey LIKE CONCAT('OT:', s.SurgeryId, ':%') AND x.Status = 'ACTIVE') AS chargesPosted,
        (SELECT TOP 1 CONCAT(pc.Fitness, '|', CONVERT(varchar(10), pc.ValidUntil, 23), '|', pc.PacNo) FROM ot.Pac pc WHERE pc.PatientId = s.PatientId AND (pc.SurgeryId IS NULL OR pc.SurgeryId = s.SurgeryId)
          ORDER BY pc.DoneAt DESC, pc.PacId DESC) AS pac,
        (SELECT CASE WHEN r.OutAt IS NULL THEN 'IN' ELSE r.DischargeTo END FROM ot.Recovery r WHERE r.SurgeryId = s.SurgeryId) AS recovery";
    /// <summary>Open, not an emergency, and the latest PAC that counts is missing, not fit, or out of date.</summary>
    internal const string PacDue = @"s.Status IN ('REQUESTED', 'POSTPONED', 'SCHEDULED') AND s.Urgency <> 'EMERGENCY'
        AND ISNULL((SELECT TOP 1 CASE WHEN pc.Fitness IN ('FIT', 'FIT_RISK') AND pc.ValidUntil >= @today THEN 1 ELSE 0 END FROM ot.Pac pc
             WHERE pc.PatientId = s.PatientId AND (pc.SurgeryId IS NULL OR pc.SurgeryId = s.SurgeryId) ORDER BY pc.DoneAt DESC, pc.PacId DESC), 0) = 0";
    /// <summary>Out of the theatre in the last 24 hours and not yet in recovery, or in recovery now.</summary>
    internal const string RecoveryDue = @"(EXISTS (SELECT 1 FROM ot.Recovery r WHERE r.SurgeryId = s.SurgeryId AND r.OutAt IS NULL)
        OR (s.Status = 'DONE' AND s.OutAt >= DATEADD(hour, -24, SYSUTCDATETIME()) AND NOT EXISTS (SELECT 1 FROM ot.Recovery r WHERE r.SurgeryId = s.SurgeryId)))";
    private const string ListFrom = @"FROM ot.Surgery s JOIN pat.Patient p ON p.PatientId = s.PatientId JOIN opd.Doctor sd ON sd.DoctorId = s.SurgeonId
        LEFT JOIN opd.Doctor ad ON ad.DoctorId = s.AnaesthetistId LEFT JOIN ot.Theatre t ON t.TheatreId = s.TheatreId LEFT JOIN ipd.Admission a ON a.AdmissionId = s.AdmissionId";

    /// <summary>views: requests (to schedule), upcoming, today, checklist (in theatre or today, checklist not complete), consumables (today and yesterday),
    /// billing (done, not billed), done (last 30 days), all.</summary>
    public async Task<object> ListAsync(HrCaller who, string? view, string? q, DateOnly? from, DateOnly? to)
    {
        await using var c = await _db.OpenAsync();
        var today = Today;
        var t0 = UtcStart(today); var t1 = UtcStart(today.AddDays(1));
        var where = view switch
        {
            "requests" => "s.Status IN ('REQUESTED', 'POSTPONED')",
            "upcoming" => "s.Status = 'SCHEDULED' AND s.ScheduledStart >= @t0",
            "today" => "s.Status IN ('SCHEDULED', 'IN_OT', 'DONE') AND s.ScheduledStart >= @t0 AND s.ScheduledStart < @t1",
            "checklist" => "(s.Status = 'IN_OT' OR (s.Status = 'SCHEDULED' AND s.ScheduledStart < @t1)) AND (SELECT COUNT(*) FROM ot.Checklist c WHERE c.SurgeryId = s.SurgeryId) < 3",
            "consumables" => "s.Status IN ('SCHEDULED', 'IN_OT', 'DONE') AND s.ScheduledStart >= DATEADD(day, -1, @t0) AND s.ScheduledStart < @t1",
            "billing" => @"s.Status = 'DONE' AND s.AdmissionId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM bill.IpCharge x WHERE x.AdmissionId = s.AdmissionId AND x.AutoKey LIKE CONCAT('OT:', s.SurgeryId, ':%') AND x.Status = 'ACTIVE')",
            "done" => "s.Status = 'DONE' AND s.OutAt >= DATEADD(day, -30, @t0)",
            "pac" => PacDue,
            "recovery" => RecoveryDue,
            "range" => "s.PlannedDate BETWEEN @from AND @to",
            _ => "1 = 1"
        };
        q = Clean(q, 60);
        var rows = await c.QueryAsync($@"SELECT TOP 500 {ListCols} {ListFrom}
             WHERE s.FacilityId = @f AND {where} AND (@q IS NULL OR s.SurgeryNo LIKE @like OR p.Uhid LIKE @like OR p.FirstName LIKE @like OR p.LastName LIKE @like OR s.ProcedureName LIKE @like OR a.IpNo LIKE @like)
             ORDER BY CASE s.Urgency WHEN 'EMERGENCY' THEN 0 WHEN 'URGENT' THEN 1 ELSE 2 END, ISNULL(s.ScheduledStart, CAST(s.PlannedDate AS datetime2)), s.SurgeryId",
            new { f = who.FacilityId, t0, t1, today = today.ToDateTime(TimeOnly.MinValue), q, like = "%" + q + "%", from = (from ?? today.AddDays(-30)).ToDateTime(TimeOnly.MinValue), to = (to ?? today.AddDays(30)).ToDateTime(TimeOnly.MinValue) });
        var counts = await c.QuerySingleAsync(@"SELECT SUM(CASE WHEN s.Status IN ('REQUESTED', 'POSTPONED') THEN 1 ELSE 0 END) AS requests,
                SUM(CASE WHEN s.Status IN ('SCHEDULED', 'IN_OT', 'DONE') AND s.ScheduledStart >= @t0 AND s.ScheduledStart < @t1 THEN 1 ELSE 0 END) AS today,
                SUM(CASE WHEN s.Status = 'IN_OT' THEN 1 ELSE 0 END) AS inOt,
                SUM(CASE WHEN s.Status = 'DONE' AND s.AdmissionId IS NOT NULL AND b.n = 0 THEN 1 ELSE 0 END) AS toBill
              FROM ot.Surgery s
              OUTER APPLY (SELECT COUNT(*) AS n FROM bill.IpCharge x WHERE x.AdmissionId = s.AdmissionId AND x.AutoKey LIKE CONCAT('OT:', s.SurgeryId, ':%') AND x.Status = 'ACTIVE') b
             WHERE s.FacilityId = @f", new { f = who.FacilityId, t0, t1 });
        var more = await c.QuerySingleAsync($@"SELECT (SELECT COUNT(*) FROM ot.Surgery s WHERE s.FacilityId = @f AND {PacDue}) AS pac,
                (SELECT COUNT(*) FROM ot.Surgery s WHERE s.FacilityId = @f AND {RecoveryDue}) AS recovery", new { f = who.FacilityId, today = today.ToDateTime(TimeOnly.MinValue) });
        return new { rows, counts = new { requests = (int?)counts.requests, today = (int?)counts.today, inOt = (int?)counts.inOt, toBill = (int?)counts.toBill, pac = (int)more.pac, recovery = (int)more.recovery } };
    }

    /// <summary>One day's OT list by theatre, and what is waiting to be scheduled.</summary>
    public async Task<object> ScheduleAsync(HrCaller who, DateOnly? day)
    {
        var d = day ?? Today;
        await using var c = await _db.OpenAsync();
        var theatres = await c.QueryAsync("SELECT TheatreId AS id, Code AS code, Name AS name, Kind AS kind FROM ot.Theatre WHERE FacilityId = @f AND IsActive = 1 ORDER BY SortOrder, Name", new { f = who.FacilityId });
        var rows = await c.QueryAsync($@"SELECT {ListCols} {ListFrom}
             WHERE s.FacilityId = @f AND s.ScheduledStart >= @t0 AND s.ScheduledStart < @t1 AND s.Status IN ('SCHEDULED', 'IN_OT', 'DONE') ORDER BY s.ScheduledStart",
            new { f = who.FacilityId, t0 = UtcStart(d), t1 = UtcStart(d.AddDays(1)) });
        var waiting = await c.QueryAsync($@"SELECT TOP 200 {ListCols} {ListFrom}
             WHERE s.FacilityId = @f AND s.Status IN ('REQUESTED', 'POSTPONED')
             ORDER BY CASE s.Urgency WHEN 'EMERGENCY' THEN 0 WHEN 'URGENT' THEN 1 ELSE 2 END, s.PlannedDate, s.SurgeryId", new { f = who.FacilityId });
        return new { day = d, theatres, rows, waiting, offsetMinutes = _off };
    }

    /* ================================================================ one surgery */

    private sealed class SRow
    {
        public long Id { get; set; } public int FacilityId { get; set; } public string No { get; set; } = ""; public long PatientId { get; set; } public long? AdmissionId { get; set; }
        public string Status { get; set; } = ""; public int SurgeonId { get; set; } public int? AssistantId { get; set; } public int? AnaesthetistId { get; set; }
        public int? ProcedureServiceId { get; set; } public string ProcedureName { get; set; } = ""; public int? TheatreId { get; set; }
        public DateTime? ScheduledStart { get; set; } public DateTime? ScheduledEnd { get; set; } public DateTime? InAt { get; set; } public DateTime? OutAt { get; set; }
        public DateTime? IncisionAt { get; set; } public DateTime? ClosureAt { get; set; } public bool ConsentTaken { get; set; } public string Urgency { get; set; } = "";
    }

    private static async Task<SRow> LoadAsync(SqlConnection c, IDbTransaction? tx, long id, int f, bool lockRow = false) =>
        await c.QuerySingleOrDefaultAsync<SRow>($@"SELECT SurgeryId AS Id, FacilityId, SurgeryNo AS No, PatientId, AdmissionId, Status, SurgeonId, AssistantId, AnaesthetistId,
                ProcedureServiceId, ProcedureName, TheatreId, ScheduledStart, ScheduledEnd, InAt, OutAt, IncisionAt, ClosureAt, ConsentTaken, Urgency
              FROM ot.Surgery {(lockRow ? "WITH (UPDLOCK, ROWLOCK)" : "")} WHERE SurgeryId = @id AND FacilityId = @f", new { id, f }, tx)
        ?? throw new NotFound("No such surgery");

    /// <summary>A surgery made before admission picks up the patient's admission once there is one.</summary>
    private static async Task<long?> LinkAdmission(SqlConnection c, IDbTransaction tx, SRow s)
    {
        if (s.AdmissionId is not null) return s.AdmissionId;
        var a = await c.ExecuteScalarAsync<long?>("SELECT TOP 1 AdmissionId FROM ipd.Admission WHERE PatientId = @p AND FacilityId = @f AND Status = 'ADMITTED' ORDER BY AdmittedAt DESC",
            new { p = s.PatientId, f = s.FacilityId }, tx);
        if (a is not null) { await c.ExecuteAsync("UPDATE ot.Surgery SET AdmissionId = @a WHERE SurgeryId = @id", new { a, id = s.Id }, tx); s.AdmissionId = a; }
        return a;
    }

    public async Task<object> GetAsync(HrCaller who, long id)
    {
        await using var c = await _db.OpenAsync();
        var s = await c.QuerySingleOrDefaultAsync($@"SELECT {ListCols}, s.ProcedureServiceId AS procedureServiceId, s.Diagnosis AS diagnosis, s.SurgeonId AS surgeonId,
                s.AssistantId AS assistantId, CASE WHEN asd.FullName IS NULL THEN NULL ELSE CONCAT('Dr ', asd.FullName) END AS assistantName, s.AnaesthetistId AS anaesthetistId, s.PreOpNotes AS preOpNotes,
                s.AnaesStartAt AS anaesStartAt, s.IncisionAt AS incisionAt, s.ClosureAt AS closureAt, s.OperativeNotes AS operativeNotes, s.Findings AS findings,
                s.Implants AS implants, s.BloodLossMl AS bloodLossMl, s.PostOpOrders AS postOpOrders, s.CancelReason AS cancelReason, s.BilledBy AS billedBy,
                s.RequestedBy AS requestedBy, s.CreatedAt AS createdAt, p.Mobile AS mobile, a.Status AS admissionStatus
              {ListFrom} LEFT JOIN opd.Doctor asd ON asd.DoctorId = s.AssistantId WHERE s.SurgeryId = @id AND s.FacilityId = @f", new { id, f = who.FacilityId })
            ?? throw new NotFound("No such surgery");
        var staff = await c.QueryAsync("SELECT Role AS role, Name AS name FROM ot.SurgeryStaff WHERE SurgeryId = @id ORDER BY StaffId", new { id });
        var checks = (await c.QueryAsync<(string Phase, string Answers, string? Notes, DateTime DoneAt, string DoneBy)>(
                "SELECT Phase, Answers, Notes, DoneAt, DoneBy FROM ot.Checklist WHERE SurgeryId = @id", new { id }))
            .ToDictionary(x => x.Phase, x => (object)new { answers = JsonSerializer.Deserialize<Dictionary<string, string>>(x.Answers), notes = x.Notes, doneAt = x.DoneAt, doneBy = x.DoneBy });
        var indents = await c.QueryAsync(@"SELECT i.IndentId AS id, i.IndentNo AS no, i.Status AS status, i.OrderedAt AS orderedAt, i.OrderedBy AS orderedBy, st.Name AS storeName,
                (SELECT COUNT(*) FROM ipd.PharmacyIndentLine l WHERE l.IndentId = i.IndentId) AS lines,
                (SELECT SUM(l.Amount) FROM ipd.PharmacyIndentLine l WHERE l.IndentId = i.IndentId) AS amount,
                (SELECT STRING_AGG(CONCAT(l.ItemName, ' × ', l.Qty), ', ') FROM ipd.PharmacyIndentLine l WHERE l.IndentId = i.IndentId) AS items
              FROM ot.SurgeryIndent x JOIN ipd.PharmacyIndent i ON i.IndentId = x.IndentId JOIN scm.Store st ON st.StoreId = i.StoreId WHERE x.SurgeryId = @id ORDER BY i.IndentId", new { id });
        return new { surgery = s, staff, checklist = checks, indents };
    }

    public async Task<object> SaveAsync(HrCaller who, long? id, SurgeryInput b)
    {
        var errors = new Dictionary<string, string[]>();
        var side = (Clean(b.Side, 10) ?? "NA").ToUpperInvariant();
        if (!Sides.Contains(side)) errors["side"] = new[] { "Choose the side" };
        var urg = (Clean(b.Urgency, 10) ?? "ELECTIVE").ToUpperInvariant();
        if (!Urgencies.Contains(urg)) errors["urgency"] = new[] { "Elective, urgent or emergency" };
        if (b.SurgeonId is null) errors["surgeonId"] = new[] { "Choose the surgeon" };
        var anaes = Clean(b.AnaesthesiaType, 10)?.ToUpperInvariant();
        if (anaes is not null && !AnaesTypes.ContainsKey(anaes)) errors["anaesthesiaType"] = new[] { "Choose the anaesthesia" };
        var mins = b.EstimatedMinutes ?? 60;
        if (mins is < 10 or > 1440) errors["estimatedMinutes"] = new[] { "Time needed: 10 to 1440 minutes" };
        var planned = b.PlannedDate ?? Today;
        if (id is null && planned < Today) errors["plannedDate"] = new[] { "The planned date is in the past" };
        if (errors.Count > 0) throw new ValidationFailed(errors);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        string? procName = Clean(b.ProcedureName, 200);
        if (b.ProcedureServiceId is { } psid)
        {
            procName ??= await c.ExecuteScalarAsync<string?>("SELECT Name FROM bill.Service WHERE ServiceId = @psid AND FacilityId = @f AND IsActive = 1", new { psid, f = who.FacilityId }, tx)
                ?? throw Invalid("procedureServiceId", "Choose the procedure from the list");
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bill.Service WHERE ServiceId = @psid AND FacilityId = @f AND IsActive = 1", new { psid, f = who.FacilityId }, tx) == 0)
                throw Invalid("procedureServiceId", "Choose the procedure from the list");
        }
        if (procName is null) throw Invalid("procedureName", "Choose or type the procedure");
        await CheckDoctor(c, tx, who.FacilityId, b.SurgeonId, "surgeonId");
        await CheckDoctor(c, tx, who.FacilityId, b.AssistantId, "assistantId");
        await CheckDoctor(c, tx, who.FacilityId, b.AnaesthetistId, "anaesthetistId");
        long sid;
        if (id is null)
        {
            var uhid = Clean(b.Uhid, 30)?.ToUpperInvariant() ?? throw Invalid("uhid", "Enter the patient's UHID");
            var p = await c.QuerySingleOrDefaultAsync<(long Id, int FacilityId)>(@"SELECT k.PatientId, k.FacilityId FROM pat.Patient p JOIN pat.Patient k ON k.PatientId = ISNULL(p.MergedIntoPatientId, p.PatientId)
                  WHERE p.Uhid = @uhid", new { uhid }, tx);
            if (p.Id == 0) throw Invalid("uhid", $"No patient has UHID {uhid}");
            if (p.FacilityId != who.FacilityId && !who.Admin) throw new Hmis.Api.Hr.Forbidden("This patient is registered at another hospital.");
            var adm = await c.ExecuteScalarAsync<long?>("SELECT TOP 1 AdmissionId FROM ipd.Admission WHERE PatientId = @pid AND FacilityId = @f AND Status = 'ADMITTED' ORDER BY AdmittedAt DESC",
                new { pid = p.Id, f = who.FacilityId }, tx);
            var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, who.FacilityId, "OTSRG");
            sid = await c.ExecuteScalarAsync<long>(@"INSERT ot.Surgery (FacilityId, SurgeryNo, PatientId, AdmissionId, ProcedureServiceId, ProcedureName, Side, Urgency, Diagnosis, SurgeonId,
                    AssistantId, AnaesthetistId, AnaesthesiaType, PlannedDate, EstimatedMinutes, ConsentTaken, PreOpNotes, RequestedBy)
                OUTPUT INSERTED.SurgeryId VALUES (@f, @no, @pid, @adm, @psid, @procName, @side, @urg, @dx, @surg, @asst, @an, @anaes, @planned, @mins, @consent, @pre, @by)",
                new { f = who.FacilityId, no, pid = p.Id, adm, psid = b.ProcedureServiceId, procName, side, urg, dx = Clean(b.Diagnosis, 300), surg = b.SurgeonId, asst = b.AssistantId,
                      an = b.AnaesthetistId, anaes, planned = planned.ToDateTime(TimeOnly.MinValue), mins, consent = b.ConsentTaken ?? false, pre = Clean(b.PreOpNotes, 1000), by = who.Username }, tx);
            await Audit(c, tx, no, "C", new { what = "Surgery requested", procName, side, urg }, who.Username);
        }
        else
        {
            var s = await LoadAsync(c, tx, id.Value, who.FacilityId, true);
            if (s.Status is "DONE" or "CANCELLED") throw new OpdConflict("This surgery is closed.");
            sid = s.Id;
            await c.ExecuteAsync(@"UPDATE ot.Surgery SET ProcedureServiceId = @psid, ProcedureName = @procName, Side = @side, Urgency = @urg, Diagnosis = @dx, SurgeonId = @surg,
                    AssistantId = @asst, AnaesthetistId = @an, AnaesthesiaType = @anaes, PlannedDate = @planned, EstimatedMinutes = @mins, ConsentTaken = @consent, PreOpNotes = @pre,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE SurgeryId = @sid",
                new { psid = b.ProcedureServiceId, procName, side, urg, dx = Clean(b.Diagnosis, 300), surg = b.SurgeonId, asst = b.AssistantId, an = b.AnaesthetistId, anaes,
                      planned = planned.ToDateTime(TimeOnly.MinValue), mins, consent = b.ConsentTaken ?? false, pre = Clean(b.PreOpNotes, 1000), by = who.Username, sid }, tx);
            await Audit(c, tx, s.No, "U", new { what = "Surgery changed", procName, side, urg }, who.Username);
        }
        await tx.CommitAsync();
        return new { id = sid };
    }

    /// <summary>Puts the surgery in a theatre at a time. The theatre must be free; the surgeon too, unless forced.</summary>
    public async Task ScheduleSurgeryAsync(HrCaller who, long id, OtScheduleInput b)
    {
        if (b.TheatreId is null) throw Invalid("theatreId", "Choose the theatre");
        if (b.Start is not { } startLocal) throw Invalid("start", "Choose the start time");
        var mins = b.Minutes ?? 60;
        if (mins is < 10 or > 1440) throw Invalid("minutes", "Time needed: 10 to 1440 minutes");
        var start = ToUtc(startLocal); var end = start.AddMinutes(mins);
        if (start < DateTime.UtcNow.AddMinutes(-30)) throw Invalid("start", "The start time is in the past");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable);
        var s = await LoadAsync(c, tx, id, who.FacilityId, true);
        if (s.Status is not ("REQUESTED" or "POSTPONED" or "SCHEDULED")) throw new OpdConflict("Only a surgery not yet in the theatre can be scheduled.");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ot.Theatre WHERE TheatreId = @t AND FacilityId = @f AND IsActive = 1", new { t = b.TheatreId, f = who.FacilityId }, tx) == 0)
            throw Invalid("theatreId", "Choose the theatre from the list");
        await CheckDoctor(c, tx, who.FacilityId, b.AnaesthetistId, "anaesthetistId");
        var clash = await c.QueryFirstOrDefaultAsync<(string No, string Proc)>(@"SELECT SurgeryNo, ProcedureName FROM ot.Surgery WITH (UPDLOCK, HOLDLOCK)
              WHERE FacilityId = @f AND TheatreId = @t AND SurgeryId <> @id AND Status IN ('SCHEDULED', 'IN_OT') AND ScheduledStart < @end AND ScheduledEnd > @start",
            new { f = who.FacilityId, t = b.TheatreId, id, start, end }, tx);
        if (clash.No is not null) throw new OpdConflict($"The theatre is booked then for {clash.No} ({clash.Proc}). Choose another time or theatre.");
        if (b.Force != true)
        {
            var busy = await c.ExecuteScalarAsync<string?>(@"SELECT TOP 1 CONCAT(SurgeryNo, ' (', ProcedureName, ')') FROM ot.Surgery
                  WHERE FacilityId = @f AND SurgeryId <> @id AND Status IN ('SCHEDULED', 'IN_OT') AND ScheduledStart < @end AND ScheduledEnd > @start
                    AND (SurgeonId = @surg OR (@an IS NOT NULL AND AnaesthetistId = @an))", new { f = who.FacilityId, id, start, end, surg = s.SurgeonId, an = b.AnaesthetistId ?? s.AnaesthetistId }, tx);
            if (busy is not null) throw new OpdConflict($"The surgeon or anaesthetist is in another surgery then: {busy}. Schedule anyway?");
        }
        await c.ExecuteAsync(@"UPDATE ot.Surgery SET TheatreId = @t, ScheduledStart = @start, ScheduledEnd = @end, EstimatedMinutes = @mins, Status = 'SCHEDULED',
                AnaesthetistId = ISNULL(@an, AnaesthetistId), PlannedDate = @day, CancelReason = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE SurgeryId = @id",
            new { t = b.TheatreId, start, end, mins, an = b.AnaesthetistId, day = startLocal.Date, by = who.Username, id }, tx);
        await Audit(c, tx, s.No, "U", new { what = "Scheduled", theatre = b.TheatreId, start = startLocal, mins }, who.Username);
        await tx.CommitAsync();
    }

    /// <summary>postpone (back to the waiting list), cancel, reopen (a cancelled or postponed one back to requested).</summary>
    public async Task ActAsync(HrCaller who, long id, string act, OtReasonInput b)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var s = await LoadAsync(c, tx, id, who.FacilityId, true);
        var reason = Clean(b.Reason, 300);
        switch (act)
        {
            case "postpone":
            case "cancel":
                if (s.Status is not ("REQUESTED" or "SCHEDULED" or "POSTPONED")) throw new OpdConflict("A surgery in the theatre or done cannot be " + (act == "cancel" ? "cancelled." : "postponed."));
                if (reason is null) throw Invalid("reason", "Give the reason");
                await c.ExecuteAsync(@"UPDATE ot.Surgery SET Status = @st, TheatreId = NULL, ScheduledStart = NULL, ScheduledEnd = NULL, CancelReason = @reason,
                        UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE SurgeryId = @id", new { st = act == "cancel" ? "CANCELLED" : "POSTPONED", reason, by = who.Username, id }, tx);
                break;
            case "reopen":
                if (s.Status is not ("CANCELLED" or "POSTPONED")) throw new OpdConflict("Only a cancelled or postponed surgery can be reopened.");
                await c.ExecuteAsync("UPDATE ot.Surgery SET Status = 'REQUESTED', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE SurgeryId = @id", new { by = who.Username, id }, tx);
                break;
            default: throw Invalid("act", "Unknown action");
        }
        await Audit(c, tx, s.No, "U", new { what = act, reason }, who.Username);
        await tx.CommitAsync();
    }

    /// <summary>in, anaes, incision, closure, out. In needs the sign in and an admission; incision the time out; out the sign out.</summary>
    public async Task TimeAsync(HrCaller who, long id, string what, OtTimeInput b)
    {
        var at = b.At is { } l ? ToUtc(l) : DateTime.UtcNow;
        if (at > DateTime.UtcNow.AddMinutes(5)) throw Invalid("at", "The time is in the future");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var s = await LoadAsync(c, tx, id, who.FacilityId, true);
        var done = (await c.QueryAsync<string>("SELECT Phase FROM ot.Checklist WHERE SurgeryId = @id", new { id }, tx)).ToHashSet();
        string set;
        switch (what)
        {
            case "in":
                if (s.Status != "SCHEDULED") throw new OpdConflict(s.Status == "IN_OT" ? "The patient is already in the theatre." : "Schedule the surgery first.");
                if (!done.Contains("SIGN_IN")) throw new OpdConflict("Complete the sign in of the safety checklist before the patient goes into the theatre.");
                if (!s.ConsentTaken) throw new OpdConflict("The consent is not marked as taken. Take the consent and tick it on the surgery first.");
                if (await PacBlock(c, tx, s) is { } pacWhy) throw new OpdConflict(pacWhy);
                if (await LinkAdmission(c, tx, s) is null) throw new OpdConflict("The patient is not admitted. Admit the patient first, so the surgery and its consumables go on the IP account.");
                set = "InAt = @at, Status = 'IN_OT'";
                break;
            case "anaes":
                if (s.Status != "IN_OT") throw new OpdConflict("The patient is not in the theatre.");
                set = "AnaesStartAt = @at";
                break;
            case "incision":
                if (s.Status != "IN_OT") throw new OpdConflict("The patient is not in the theatre.");
                if (!done.Contains("TIME_OUT")) throw new OpdConflict("Complete the time out of the safety checklist before the incision.");
                set = "IncisionAt = @at";
                break;
            case "closure":
                if (s.Status != "IN_OT" || s.IncisionAt is null) throw new OpdConflict("Record the incision first.");
                if (at < s.IncisionAt) throw Invalid("at", "The closure is before the incision");
                set = "ClosureAt = @at";
                break;
            case "out":
                if (s.Status != "IN_OT") throw new OpdConflict("The patient is not in the theatre.");
                if (!done.Contains("SIGN_OUT")) throw new OpdConflict("Complete the sign out of the safety checklist before the patient leaves the theatre.");
                if (s.InAt is { } inAt && at < inAt) throw Invalid("at", "The time out is before the time in");
                set = "OutAt = @at, Status = 'DONE'";
                break;
            default: throw Invalid("what", "Unknown time");
        }
        await c.ExecuteAsync($"UPDATE ot.Surgery SET {set}, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE SurgeryId = @id", new { at, by = who.Username, id }, tx);
        await Audit(c, tx, s.No, "U", new { what = "Time " + what, at }, who.Username);
        await tx.CommitAsync();
    }

    public async Task SaveChecklistAsync(HrCaller who, long id, string phase, OtChecklistInput b)
    {
        phase = (phase ?? "").ToUpperInvariant();
        if (!Checklist.TryGetValue(phase, out var items)) throw Invalid("phase", "Sign in, time out or sign out");
        var ans = b.Answers ?? new();
        var clean = new Dictionary<string, string>();
        var errors = new Dictionary<string, string[]>();
        foreach (var it in items)
        {
            var v = (ans.GetValueOrDefault(it.Key) ?? "").ToUpperInvariant();
            if (it.Type == "ASK")
            {
                if (v is not ("YES" or "NO")) errors["answers." + it.Key] = new[] { "Answer yes or no: " + it.Text };
            }
            else if (!(v == "YES" || (it.AllowNa && v == "NA")))
                errors["answers." + it.Key] = new[] { (it.AllowNa ? "Confirm or mark not applicable: " : "Confirm: ") + it.Text };
            clean[it.Key] = v;
        }
        if (phase == "SIGN_IN" && clean.GetValueOrDefault("bloodloss") == "YES" && clean.GetValueOrDefault("access") != "YES")
            errors["answers.access"] = new[] { "With a risk of blood loss, confirm the IV access and fluids" };
        if (errors.Count > 0) throw new ValidationFailed(errors);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var s = await LoadAsync(c, tx, id, who.FacilityId, true);
        var need = phase switch { "SIGN_IN" => new[] { "SCHEDULED", "IN_OT" }, _ => new[] { "IN_OT" } };
        if (!need.Contains(s.Status)) throw new OpdConflict(phase == "SIGN_IN" ? "Schedule the surgery before the sign in." : "The patient is not in the theatre.");
        var have = (await c.QueryAsync<string>("SELECT Phase FROM ot.Checklist WHERE SurgeryId = @id", new { id }, tx)).ToHashSet();
        if (phase == "TIME_OUT" && !have.Contains("SIGN_IN")) throw new OpdConflict("Do the sign in first.");
        if (phase == "SIGN_OUT" && !have.Contains("TIME_OUT")) throw new OpdConflict("Do the time out first.");
        if (have.Contains(phase)) throw new OpdConflict("This part of the checklist is already done.");
        await c.ExecuteAsync("INSERT ot.Checklist (SurgeryId, Phase, Answers, Notes, DoneBy) VALUES (@id, @phase, @json, @notes, @by)",
            new { id, phase, json = JsonSerializer.Serialize(clean), notes = Clean(b.Notes, 1000), by = who.Username }, tx);
        await Audit(c, tx, s.No, "U", new { what = "Checklist " + phase }, who.Username);
        await tx.CommitAsync();
    }

    public async Task SaveNotesAsync(HrCaller who, long id, SurgeryNotesInput b)
    {
        if (b.BloodLossMl is { } bl && bl is < 0 or > 20000) throw Invalid("bloodLossMl", "Blood loss: 0 to 20000 ml");
        var anaes = Clean(b.AnaesthesiaType, 10)?.ToUpperInvariant();
        if (anaes is not null && !AnaesTypes.ContainsKey(anaes)) throw Invalid("anaesthesiaType", "Choose the anaesthesia");
        var staff = (b.Staff ?? new()).Where(x => Clean(x.Name, 120) is not null).Select(x => (Role: (x.Role ?? "OTHER").ToUpperInvariant(), Name: Clean(x.Name, 120)!)).ToList();
        if (staff.Any(x => x.Role is not ("SCRUB" or "CIRCULATING" or "TECHNICIAN" or "OTHER"))) throw Invalid("staff", "Choose each person's role");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var s = await LoadAsync(c, tx, id, who.FacilityId, true);
        if (s.Status is "CANCELLED") throw new OpdConflict("This surgery was cancelled.");
        await CheckDoctor(c, tx, who.FacilityId, b.AssistantId, "assistantId");
        await CheckDoctor(c, tx, who.FacilityId, b.AnaesthetistId, "anaesthetistId");
        await c.ExecuteAsync(@"UPDATE ot.Surgery SET OperativeNotes = @notes, Findings = @findings, Implants = @implants, BloodLossMl = @bl, PostOpOrders = @post,
                AssistantId = @asst, AnaesthetistId = @an, AnaesthesiaType = ISNULL(@anaes, AnaesthesiaType), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE SurgeryId = @id",
            new { notes = Clean(b.OperativeNotes, 4000), findings = Clean(b.Findings, 2000), implants = Clean(b.Implants, 1000), bl = b.BloodLossMl, post = Clean(b.PostOpOrders, 2000),
                  asst = b.AssistantId, an = b.AnaesthetistId, anaes, by = who.Username, id }, tx);
        await c.ExecuteAsync("DELETE ot.SurgeryStaff WHERE SurgeryId = @id", new { id }, tx);
        foreach (var x in staff) await c.ExecuteAsync("INSERT ot.SurgeryStaff (SurgeryId, Role, Name) VALUES (@id, @Role, @Name)", new { id, x.Role, x.Name }, tx);
        await Audit(c, tx, s.No, "U", new { what = "Notes and team" }, who.Username);
        await tx.CommitAsync();
    }

    /* ================================================================ consumables */

    public async Task<object> PharmacyAsync(HrCaller who, long id)
    {
        await using var c = await _db.OpenAsync();
        var s = await LoadAsync(c, null, id, who.FacilityId);
        var aid = s.AdmissionId ?? await c.ExecuteScalarAsync<long?>("SELECT TOP 1 AdmissionId FROM ipd.Admission WHERE PatientId = @p AND FacilityId = @f AND Status = 'ADMITTED'",
            new { p = s.PatientId, f = who.FacilityId });
        if (aid is null) return new { admitted = false };
        return new { admitted = true, setup = await _ip.WardPharmacyAsync(aid.Value, who.FacilityId, who.Username, false) };
    }

    public Task<List<WardItemDto>> ItemsAsync(HrCaller who, int storeId, string? q) => _ip.WardItemsAsync(storeId, q, who.FacilityId);

    public async Task<object> ConsumablesAsync(HrCaller who, long id, OtConsumablesInput b)
    {
        var lines = (b.Lines ?? new()).Select((l, i) => new PharmLine(i, l.ItemId, l.Qty, null, null)).ToList();
        if (lines.Count == 0) throw Invalid("lines", "Add at least one item");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var s = await LoadAsync(c, tx, id, who.FacilityId, true);
        if (s.Status is not ("SCHEDULED" or "IN_OT" or "DONE")) throw new OpdConflict("Consumables are asked for a scheduled surgery, in the theatre or just done.");
        var aid = await LinkAdmission(c, tx, s) ?? throw new OpdConflict("The patient is not admitted, so there is no IP account to charge the consumables to.");
        var res = await _ip.CreateIndentAsync(c, tx, aid, who.FacilityId, b.StoreId, "URGENT", Clean($"OT {s.No} {b.Remarks}".Trim(), 200), s.SurgeonId, lines, false, who.Username);
        await c.ExecuteAsync("INSERT ot.SurgeryIndent (SurgeryId, IndentId) VALUES (@id, @ind)", new { id, ind = res.IndentId }, tx);
        await tx.CommitAsync();
        return res;
    }

    /* ================================================================ billing */

    private sealed class Pricing { public int ServiceId { get; set; } public string Code { get; set; } = ""; public string Name { get; set; } = ""; }

    /// <summary>The lines proposed for the IP bill: surgeon (the procedure's price), assistant and anaesthesia (% of it), OT time.</summary>
    public async Task<object> BillPreviewAsync(HrCaller who, long id)
    {
        await using var c = await _db.OpenAsync();
        var s = await LoadAsync(c, null, id, who.FacilityId);
        var aid = s.AdmissionId;
        var set = await c.QuerySingleOrDefaultAsync<(decimal Anaes, decimal Asst, int Min, int Step)>("SELECT AnaesthesiaPct, AssistantPct, MinBillMinutes, BillStepMinutes FROM ot.Setting WHERE FacilityId = @f",
            new { f = who.FacilityId });
        if (set.Step == 0) set = (30, 20, 60, 30);
        var svc = (await c.QueryAsync<Pricing>("SELECT ServiceId, Code, Name FROM bill.Service WHERE FacilityId = @f AND Code IN ('OT_ROOM', 'OT_ANAES', 'OT_ASSIST')", new { f = who.FacilityId }))
            .ToDictionary(x => x.Code);
        var theatreSvc = s.TheatreId is { } tid ? await c.ExecuteScalarAsync<int?>("SELECT ServiceId FROM ot.Theatre WHERE TheatreId = @tid", new { tid }) : null;
        var posted = aid is null ? Enumerable.Empty<dynamic>() : await _ip.SurgeryChargesAsync(aid.Value, id);
        if (aid is null) return new { admitted = false, lines = Array.Empty<object>(), posted };
        var ids = new List<int>();
        if (s.ProcedureServiceId is { } p) ids.Add(p);
        var otSvc = theatreSvc ?? (svc.TryGetValue("OT_ROOM", out var r) ? r.ServiceId : (int?)null);
        if (otSvc is { } o) ids.Add(o);
        var prices = (await _ip.WardPricesAsync(aid.Value, ids.ToArray(), who.FacilityId)).ToDictionary(x => x.ServiceId);
        decimal surgeonFee = s.ProcedureServiceId is { } ps && prices.TryGetValue(ps, out var pp) ? pp.Rate : 0;
        var lines = new List<object>();
        if (s.ProcedureServiceId is { } ps2) lines.Add(new { kind = "SURGEON", serviceId = ps2, service = s.ProcedureName, doctorId = (int?)s.SurgeonId, rate = surgeonFee, remarks = "surgeon's fee", editable = false });
        if (s.AssistantId is { } asst && svc.TryGetValue("OT_ASSIST", out var a1))
            lines.Add(new { kind = "ASSISTANT", serviceId = a1.ServiceId, service = a1.Name, doctorId = (int?)asst, rate = Math.Round(surgeonFee * set.Asst / 100, 2), remarks = $"{set.Asst:0.##}% of the surgeon's fee", editable = true });
        if (s.AnaesthetistId is { } an && svc.TryGetValue("OT_ANAES", out var a2))
            lines.Add(new { kind = "ANAES", serviceId = a2.ServiceId, service = a2.Name, doctorId = (int?)an, rate = Math.Round(surgeonFee * set.Anaes / 100, 2), remarks = $"{set.Anaes:0.##}% of the surgeon's fee", editable = true });
        if (otSvc is { } os && prices.TryGetValue(os, out var op))
        {
            var used = s.InAt is { } i && s.OutAt is { } u ? (int)Math.Ceiling((u - i).TotalMinutes) : (int)((s.ScheduledEnd - s.ScheduledStart)?.TotalMinutes ?? 60);
            var billed = Math.Max(set.Min, (int)Math.Ceiling(used / (double)set.Step) * set.Step);
            lines.Add(new { kind = "OT", serviceId = os, service = op.Name, doctorId = (int?)null, rate = Math.Round(op.Rate * billed / 60, 2), remarks = $"{billed} min at {op.Rate:0.00}/hour (used {used} min)", editable = true });
        }
        return new { admitted = true, lines, posted, surgeonFeeMissing = s.ProcedureServiceId is null };
    }

    public async Task<IpAccountDto> PostBillAsync(HrCaller who, long id, OtBillInput b)
    {
        await using var c = await _db.OpenAsync();
        var s = await LoadAsync(c, null, id, who.FacilityId);
        if (s.Status != "DONE") throw new OpdConflict("Bill the surgery after the patient is out of the theatre.");
        if (s.AdmissionId is not { } aid) throw new OpdConflict("The surgery has no admission to bill to.");
        var lines = new List<OtChargeLine>();
        foreach (var (l, i) in (b.Lines ?? new()).Select((l, i) => (l, i)))
        {
            var kind = (l.Kind ?? "").ToUpperInvariant();
            if (kind is not ("SURGEON" or "ASSISTANT" or "ANAES" or "OT" or "OTHER")) throw Invalid($"lines.{i}.kind", "Unknown line");
            if (l.ServiceId is not { } sv) throw Invalid($"lines.{i}.serviceId", "Choose the service");
            if (l.Rate is not { } rate || rate < 0) throw Invalid($"lines.{i}.rate", "Enter the amount");
            var doc = kind switch { "SURGEON" => s.SurgeonId, "ASSISTANT" => s.AssistantId, "ANAES" => s.AnaesthetistId, _ => l.DoctorId };
            if (rate == 0 && kind != "OTHER") continue;
            lines.Add(new OtChargeLine(kind, sv, doc, rate, Clean(l.Remarks, 120)));
        }
        if (lines.Count == 0) throw Invalid("lines", "Nothing to post: every amount is zero");
        await c.CloseAsync();
        return await _ip.PostSurgeryChargesAsync(aid, id, s.No, lines, who.FacilityId, who.Username,
            (cn, tx) => cn.ExecuteAsync("UPDATE ot.Surgery SET BilledAt = SYSUTCDATETIME(), BilledBy = @by WHERE SurgeryId = @id", new { by = who.Username, id }, tx));
    }
}
