using System.Data;
using System.Text.Json;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Emergency;

/// <summary>
/// Emergency (change 041). An attendance moves WAITING (registered) → TRIAGED → IN_TREATMENT (a doctor has it) ⇄ OBSERVATION → DISPOSED,
/// or CANCELLED when registered by mistake. The doctor's note is the doctor workbench note of the OPD visit of type EMERGENCY
/// made when a doctor takes the patient; its fee and orders are billed at OP Bill.
/// </summary>
public sealed class ErService
{
    public static readonly string[] Levels = { "RED", "YELLOW", "GREEN", "BLACK" };
    public static readonly string[] Arrivals = { "WALK_IN", "AMBULANCE", "REFERRED", "POLICE", "OTHER" };
    public static readonly string[] MlcTypes = { "RTA", "ASSAULT", "POISONING", "BURNS", "FALL", "HANGING", "DROWNING", "ANIMAL_BITE", "OTHER" };
    public static readonly string[] Dispositions = { "ADMIT", "OT", "DISCHARGE", "REFER", "LAMA", "ABSCONDED", "DEATH", "BROUGHT_DEAD" };
    private static readonly string[] Open = { "WAITING", "TRIAGED", "IN_TREATMENT", "OBSERVATION" };
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly Db _db;
    private readonly int _off;
    private readonly Hmis.Api.Emr.EmrService _emr;
    public ErService(Db db, IConfiguration cfg, Hmis.Api.Emr.EmrService emr) { _db = db; _off = cfg.GetValue("Hospital:UtcOffsetMinutes", 330); _emr = emr; }

    private DateTime LocalNow => DateTime.UtcNow.AddMinutes(_off);
    private DateOnly Today => DateOnly.FromDateTime(LocalNow);
    private string FinancialYear { get { var d = LocalNow; var s = d.Month >= 4 ? d.Year : d.Year - 1; return $"{s % 100:D2}-{(s + 1) % 100:D2}"; } }
    private static ValidationFailed Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = new[] { message } });
    private static string? Clean(string? v, int max) { var t = (v ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static async Task<int> NextNumber(SqlConnection c, IDbTransaction tx, int facilityId, string kind, string period)
    {
        var p = new DynamicParameters();
        p.Add("@FacilityId", facilityId); p.Add("@Kind", kind, DbType.AnsiString, size: 10); p.Add("@Period", period);
        p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
        await c.ExecuteAsync("bill.usp_NextNumber", p, tx, commandType: CommandType.StoredProcedure);
        return p.Get<int>("@Number");
    }
    private static Task Event(SqlConnection c, IDbTransaction tx, long id, string kind, string text, string by) =>
        c.ExecuteAsync("INSERT er.Event (ErVisitId, Kind, Text, By_) VALUES (@id, @kind, @text, @by)", new { id, kind, text = text.Length > 1000 ? text[..1000] : text, by }, tx);
    private static Task Audit(SqlConnection c, IDbTransaction tx, string key, string action, object? oldV, object? newV, string by, string? reason = null) =>
        c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, Reason, OldValues, NewValues, ChangedBy) VALUES ('ErVisit', @key, @action, @reason, @o, @n, @by)",
            new { key, action, reason, by, o = oldV is null ? null : JsonSerializer.Serialize(oldV, Json), n = newV is null ? null : JsonSerializer.Serialize(newV, Json) }, tx);
    private static string Who(string? first, string? last) => string.Join(' ', new[] { first, last }.Where(x => !string.IsNullOrWhiteSpace(x)));

    // ================================================================ set-up

    public async Task<object> SetupAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var bays = await BaysAsync(c, facilityId, false);
        var doctors = await c.QueryAsync<ErDoctorDto>(@"SELECT d.DoctorId AS Id, d.FullName AS Name, dep.Name AS DepartmentName,
                CAST(CASE WHEN dep.Name LIKE '%emergenc%' OR dep.Name LIKE '%casualty%' OR dep.Name LIKE '%trauma%' OR dep.Code IN ('ER', 'EM', 'EMR', 'CAS') THEN 1 ELSE 0 END AS bit) AS IsEmergency,
                d.NewVisitFee AS Fee
              FROM opd.Doctor d JOIN core.Department dep ON dep.DepartmentId = d.DepartmentId
             WHERE d.FacilityId = @facilityId AND d.IsActive = 1 ORDER BY 4 DESC, d.FullName", new { facilityId });
        var departments = await c.QueryAsync<ErDeptDto>("SELECT DepartmentId AS Id, Name FROM core.Department WHERE FacilityId = @facilityId AND IsActive = 1 AND Kind = 'CLINICAL' ORDER BY Name", new { facilityId });
        return new { bays, doctors, departments, levels = Levels, arrivals = Arrivals, mlcTypes = MlcTypes, dispositions = Dispositions };
    }

    private static Task<IEnumerable<ErBayDto>> BaysAsync(SqlConnection c, int facilityId, bool activeOnly) =>
        c.QueryAsync<ErBayDto>(@"SELECT b.BayId AS Id, b.Code, b.Name, b.Zone, b.SortOrder, b.IsActive AS Active, v.ErVisitId AS OccupiedBy, v.ErNo AS OccupiedByErNo,
                CONCAT_WS(' ', p.FirstName, p.LastName) AS OccupiedByName
              FROM er.Bay b
              LEFT JOIN er.Visit v ON v.BayId = b.BayId AND v.Status IN ('WAITING', 'TRIAGED', 'IN_TREATMENT', 'OBSERVATION')
              LEFT JOIN pat.Patient p ON p.PatientId = v.PatientId
             WHERE b.FacilityId = @facilityId AND (@activeOnly = 0 OR b.IsActive = 1) ORDER BY b.SortOrder, b.Code", new { facilityId, activeOnly });

    public async Task<IEnumerable<ErBayDto>> SaveBayAsync(int? id, ErBayEdit b, int facilityId, string by)
    {
        var code = Clean(b.Code, 10)?.ToUpperInvariant();
        var name = Clean(b.Name, 60);
        var zone = (b.Zone ?? "").ToUpperInvariant();
        if (code is null || !System.Text.RegularExpressions.Regex.IsMatch(code, "^[A-Z0-9-]{1,10}$")) throw Invalid("code", "1 to 10 capital letters, digits or dashes");
        if (name is null) throw Invalid("name", "Enter the name");
        if (zone is not ("RED" or "YELLOW" or "GREEN")) throw Invalid("zone", "Choose the zone");
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM er.Bay WHERE FacilityId = @facilityId AND Code = @code AND BayId <> ISNULL(@id, 0)", new { facilityId, code, id }, tx) > 0)
            throw Invalid("code", $"{code} is already used");
        if (id is { } bid)
        {
            if (b.Active == false && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM er.Visit WHERE BayId = @bid AND Status IN ('WAITING', 'TRIAGED', 'IN_TREATMENT', 'OBSERVATION')", new { bid }, tx) > 0)
                throw new OpdConflict("A patient is in this bay. Move the patient first.");
            var n = await c.ExecuteAsync("UPDATE er.Bay SET Code = @code, Name = @name, Zone = @zone, SortOrder = @sort, IsActive = @active WHERE BayId = @bid AND FacilityId = @facilityId",
                new { code, name, zone, sort = b.SortOrder ?? 0, active = b.Active ?? true, bid, facilityId }, tx);
            if (n == 0) throw new NotFound("Bay not found");
        }
        else await c.ExecuteAsync("INSERT er.Bay (FacilityId, Code, Name, Zone, SortOrder, IsActive) VALUES (@facilityId, @code, @name, @zone, @sort, @active)",
            new { facilityId, code, name, zone, sort = b.SortOrder ?? 0, active = b.Active ?? true }, tx);
        await c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, NewValues, ChangedBy) VALUES ('ErBay', @code, @a, @n, @by)",
            new { code, a = id is null ? "C" : "U", n = JsonSerializer.Serialize(new { code, name, zone, b.SortOrder, b.Active }, Json), by }, tx);
        await tx.CommitAsync();
        return await BaysAsync(c, facilityId, false);
    }

    // ================================================================ board and register

    private const string RowSql = @"
        SELECT v.ErVisitId AS Id, v.ErNo, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName, p.GenderCode AS Gender, p.DateOfBirth AS Dob,
               v.IsUnknown, v.ArrivedAt, v.ArrivalMode, v.ChiefComplaint, v.IsMlc, v.MlcNo, CAST(CASE WHEN v.PoliceInformedAt IS NULL THEN 0 ELSE 1 END AS bit) AS PoliceInformed,
               v.TriageLevel, v.TriagedAt, v.Pulse, v.BpSystolic, v.BpDiastolic, v.RespRate, v.SpO2, v.TempF, v.Gcs, v.PainScore, v.Rbs,
               v.BayId, b.Code AS BayCode, b.Zone AS BayZone, v.DoctorId, d.FullName AS DoctorName, v.VisitId, v.Status, v.SeenAt,
               e.Status AS NoteStatus,
               (SELECT COUNT(*) FROM emr.EncounterOrder o WHERE o.EncounterId = e.EncounterId AND o.Status = 'ORDERED') AS OrdersPending,
               aa.Status AS AdviceStatus, ad.IpNo, v.Disposition, v.DisposedAt, pc.Allergies
          FROM er.Visit v
          JOIN pat.Patient p ON p.PatientId = v.PatientId
          LEFT JOIN er.Bay b ON b.BayId = v.BayId
          LEFT JOIN opd.Doctor d ON d.DoctorId = v.DoctorId
          LEFT JOIN emr.Encounter e ON e.VisitId = v.VisitId
          LEFT JOIN emr.AdmissionAdvice aa ON aa.AdviceId = v.AdviceId
          LEFT JOIN ipd.Admission ad ON ad.AdmissionId = aa.AdmissionId
          LEFT JOIN emr.PatientClinical pc ON pc.PatientId = v.PatientId";

    /// <summary>Patients in the emergency now, most urgent first.</summary>
    public async Task<IEnumerable<ErRow>> BoardAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<ErRow>(RowSql + @"
             WHERE v.FacilityId = @facilityId AND v.Status IN ('WAITING', 'TRIAGED', 'IN_TREATMENT', 'OBSERVATION')
             ORDER BY CASE v.TriageLevel WHEN 'RED' THEN 0 WHEN 'YELLOW' THEN 1 WHEN 'GREEN' THEN 2 WHEN 'BLACK' THEN 4 ELSE 3 END, v.ArrivedAt", new { facilityId });
    }

    /// <summary>Emergency register: attendances between two dates (MLC only, a disposition, or words).</summary>
    public async Task<IEnumerable<ErRow>> RegisterAsync(int facilityId, DateOnly? from, DateOnly? to, string? q, bool mlcOnly, string? disposition)
    {
        var t = to ?? Today; var f = from ?? t.AddDays(-7);
        if (f > t) (f, t) = (t, f);
        if (t.DayNumber - f.DayNumber > 366) f = t.AddDays(-366);
        var term = Clean(q, 60);
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<ErRow>(RowSql + @"
             WHERE v.FacilityId = @facilityId AND v.ArrivedAt >= @fromUtc AND v.ArrivedAt < @toUtc
               AND (@mlc = 0 OR v.IsMlc = 1) AND (@disp IS NULL OR v.Disposition = @disp)
               AND (@term IS NULL OR v.ErNo LIKE '%' + @term + '%' OR v.MlcNo LIKE '%' + @term + '%' OR p.Uhid = @term OR p.Mobile = @term
                    OR CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) LIKE '%' + @term + '%' OR v.ChiefComplaint LIKE '%' + @term + '%')
             ORDER BY v.ArrivedAt DESC",
            new { facilityId, fromUtc = f.ToDateTime(TimeOnly.MinValue).AddMinutes(-_off), toUtc = t.AddDays(1).ToDateTime(TimeOnly.MinValue).AddMinutes(-_off),
                  mlc = mlcOnly ? 1 : 0, disp = Clean(disposition, 14)?.ToUpperInvariant(), term });
    }

    public async Task<object> SummaryAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QuerySingleAsync(@"SELECT
                ISNULL(SUM(CASE WHEN Status IN ('WAITING', 'TRIAGED', 'IN_TREATMENT', 'OBSERVATION') THEN 1 ELSE 0 END), 0) AS inside,
                ISNULL(SUM(CASE WHEN Status = 'WAITING' THEN 1 ELSE 0 END), 0) AS notTriaged,
                ISNULL(SUM(CASE WHEN Status = 'TRIAGED' THEN 1 ELSE 0 END), 0) AS notSeen,
                ISNULL(SUM(CASE WHEN Status IN ('WAITING', 'TRIAGED', 'IN_TREATMENT', 'OBSERVATION') AND TriageLevel = 'RED' THEN 1 ELSE 0 END), 0) AS red,
                ISNULL(SUM(CASE WHEN Status = 'OBSERVATION' THEN 1 ELSE 0 END), 0) AS observation,
                ISNULL(SUM(CASE WHEN ArrivedAt >= @dayStart THEN 1 ELSE 0 END), 0) AS today,
                ISNULL(SUM(CASE WHEN ArrivedAt >= @dayStart AND IsMlc = 1 THEN 1 ELSE 0 END), 0) AS mlcToday
            FROM er.Visit WHERE FacilityId = @facilityId AND (Status IN ('WAITING', 'TRIAGED', 'IN_TREATMENT', 'OBSERVATION') OR ArrivedAt >= @dayStart)",
            new { facilityId, dayStart = Today.ToDateTime(TimeOnly.MinValue).AddMinutes(-_off) });
    }

    public async Task<ErVisitDto> OneAsync(long id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await LoadAsync(c, null, id, facilityId);
    }

    private static async Task<ErVisitDto> LoadAsync(SqlConnection c, IDbTransaction? tx, long id, int facilityId)
    {
        var v = await c.QuerySingleOrDefaultAsync<ErVisitDto>(@"
            SELECT v.ErVisitId AS Id, v.ErNo, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName, p.GenderCode AS Gender, p.DateOfBirth AS Dob,
                   NULLIF(p.Mobile, '0000000000') AS Mobile, v.IsUnknown, v.IdentifyingMarks, v.ArrivedAt, v.ArrivalMode, v.ReferredFrom, v.BroughtBy, v.BroughtByPhone, v.BroughtByRelation,
                   v.ChiefComplaint, v.IsMlc, v.MlcNo, v.MlcType, v.PoliceStation, v.PoliceInformedAt, v.PoliceOfficer, v.MlcNotes,
                   v.TriageLevel, v.TriagedAt, v.TriagedBy, v.Pulse, v.BpSystolic, v.BpDiastolic, v.RespRate, v.SpO2, v.TempF, v.Gcs, v.PainScore, v.Rbs,
                   v.BayId, b.Code AS BayCode, b.Name AS BayName, b.Zone AS BayZone, v.DoctorId, d.FullName AS DoctorName, v.VisitId, ov.VisitNo, ov.BillStatus AS VisitBillStatus,
                   v.Status, v.SeenAt, v.Disposition, v.DisposedAt, v.DisposedBy, v.DispositionNote, v.ReferredTo, v.DeathAt, v.CauseOfDeath, v.AdviceId,
                   aa.Status AS AdviceStatus, ad.IpNo, v.CancelReason, v.OtProcedure, os.FullName AS OtSurgeonName, e.Status AS NoteStatus, e.Impression,
                   (SELECT STRING_AGG(x.Description, '; ') FROM emr.EncounterDiagnosis x WHERE x.EncounterId = e.EncounterId) AS Diagnoses,
                   (SELECT COUNT(*) FROM emr.EncounterOrder o WHERE o.EncounterId = e.EncounterId AND o.Status = 'ORDERED') AS OrdersPending,
                   pc.Allergies, CONVERT(varchar(20), CAST(v.RowVer AS bigint)) AS Version
              FROM er.Visit v JOIN pat.Patient p ON p.PatientId = v.PatientId
              LEFT JOIN er.Bay b ON b.BayId = v.BayId LEFT JOIN opd.Doctor d ON d.DoctorId = v.DoctorId LEFT JOIN opd.Doctor os ON os.DoctorId = v.OtSurgeonId LEFT JOIN opd.Visit ov ON ov.VisitId = v.VisitId
              LEFT JOIN emr.Encounter e ON e.VisitId = v.VisitId LEFT JOIN emr.AdmissionAdvice aa ON aa.AdviceId = v.AdviceId
              LEFT JOIN ipd.Admission ad ON ad.AdmissionId = aa.AdmissionId LEFT JOIN emr.PatientClinical pc ON pc.PatientId = v.PatientId
             WHERE v.ErVisitId = @id AND v.FacilityId = @facilityId", new { id, facilityId }, tx) ?? throw new NotFound("Emergency visit not found");
        v.Events = (await c.QueryAsync<ErEventDto>(@"SELECT e.At, e.Kind, e.Text, e.By_ AS [By], u.DisplayName AS ByName FROM er.Event e LEFT JOIN sec.AppUser u ON u.Username = e.By_
            WHERE e.ErVisitId = @id ORDER BY e.At, e.EventId", new { id }, tx)).ToList();
        return v;
    }

    // ================================================================ register a patient in the emergency

    public async Task<ErVisitDto> RegisterPatientAsync(ErRegister b, int facilityId, string by)
    {
        var arrival = (b.ArrivalMode ?? "WALK_IN").ToUpperInvariant();
        if (!Arrivals.Contains(arrival)) throw Invalid("arrivalMode", "Choose how the patient came");
        var complaint = Clean(b.ChiefComplaint, 300) ?? throw Invalid("chiefComplaint", "Write what the problem is");
        var phone = Clean(b.BroughtByPhone, 15);
        if (phone is not null && !System.Text.RegularExpressions.Regex.IsMatch(phone, "^[0-9]{6,15}$")) throw Invalid("broughtByPhone", "Enter the phone number in digits");
        if (arrival == "REFERRED" && Clean(b.ReferredFrom, 150) is null) throw Invalid("referredFrom", "Write which hospital or doctor referred the patient");
        if (b.Unknown && (b.Mlc is null || !b.Mlc.IsMlc)) { /* an unknown patient is usually a medico-legal case; the desk decides */ }
        CheckTriage(b.Triage);

        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        long pid; string uhid;
        var erSeq = await NextNumber(c, tx, facilityId, "ER", FinancialYear);
        var erNo = $"ER/{FinancialYear}/{erSeq:D6}";
        var uhidIn = Clean(b.Uhid, 20)?.ToUpperInvariant();
        if (uhidIn is not null)
        {
            var p = await c.QuerySingleOrDefaultAsync<(long Id, string Uhid)>("SELECT PatientId, Uhid FROM pat.Patient WHERE Uhid = @uhidIn AND MergedIntoPatientId IS NULL", new { uhidIn }, tx);
            if (p.Id == 0) throw Invalid("uhid", $"No patient with UHID {uhidIn}");
            (pid, uhid) = p;
            var open = await c.ExecuteScalarAsync<string?>("SELECT TOP 1 ErNo FROM er.Visit WHERE PatientId = @pid AND Status IN ('WAITING', 'TRIAGED', 'IN_TREATMENT', 'OBSERVATION')", new { pid }, tx);
            if (open is not null) throw new OpdConflict($"The patient is already in the emergency ({open})");
        }
        else (pid, uhid) = await QuickPatientAsync(c, tx, b, facilityId, erNo, by);

        string? mlcNo = null;
        var mlc = b.Mlc;
        if (mlc is { IsMlc: true })
        {
            CheckMlc(mlc);
            mlcNo = $"MLC/{FinancialYear}/{await NextNumber(c, tx, facilityId, "MLC", FinancialYear):D6}";
        }
        var t = b.Triage;
        var level = Clean(t?.Level, 6)?.ToUpperInvariant();
        var id = await c.ExecuteScalarAsync<long>(@"
            INSERT er.Visit (ErNo, FacilityId, PatientId, ArrivedAt, ArrivalMode, ReferredFrom, BroughtBy, BroughtByPhone, BroughtByRelation, IsUnknown, IdentifyingMarks,
                ChiefComplaint, IsMlc, MlcNo, MlcType, PoliceStation, PoliceInformedAt, PoliceOfficer, MlcNotes,
                TriageLevel, TriagedAt, TriagedBy, Pulse, BpSystolic, BpDiastolic, RespRate, SpO2, TempF, Gcs, PainScore, Rbs, BayId, Status, CreatedBy)
            OUTPUT INSERTED.ErVisitId
            VALUES (@erNo, @facilityId, @pid, SYSUTCDATETIME(), @arrival, @refFrom, @broughtBy, @phone, @rel, @unknown, @marks,
                @complaint, @isMlc, @mlcNo, @mlcType, @ps, @informed, @officer, @mlcNotes,
                @level, CASE WHEN @level IS NULL THEN NULL ELSE SYSUTCDATETIME() END, CASE WHEN @level IS NULL THEN NULL ELSE @by END,
                @Pulse, @BpSystolic, @BpDiastolic, @RespRate, @SpO2, @TempF, @Gcs, @PainScore, @Rbs, NULL, CASE WHEN @level IS NULL THEN 'WAITING' ELSE 'TRIAGED' END, @by)",
            new
            {
                erNo, facilityId, pid, arrival, refFrom = Clean(b.ReferredFrom, 150), broughtBy = Clean(b.BroughtBy, 100), phone, rel = Clean(b.BroughtByRelation, 50),
                unknown = b.Unknown && uhidIn is null, marks = Clean(b.IdentifyingMarks, 300), complaint,
                isMlc = mlcNo is not null, mlcNo, mlcType = mlcNo is null ? null : mlc!.MlcType!.ToUpperInvariant(), ps = mlcNo is null ? null : Clean(mlc!.PoliceStation, 100),
                informed = mlcNo is null ? null : mlc!.PoliceInformedAt, officer = mlcNo is null ? null : Clean(mlc!.PoliceOfficer, 100), mlcNotes = mlcNo is null ? null : Clean(mlc!.Notes, 500),
                level, t?.Pulse, t?.BpSystolic, t?.BpDiastolic, t?.RespRate, t?.SpO2, t?.TempF, t?.Gcs, t?.PainScore, t?.Rbs, by
            }, tx);
        await Event(c, tx, id, "ARRIVED", $"Arrived ({arrival.Replace('_', ' ').ToLowerInvariant()}): {complaint}" + (b.Unknown && uhidIn is null ? " · unknown patient" : ""), by);
        if (mlcNo is not null) await Event(c, tx, id, "MLC", $"Medico-legal case {mlcNo} ({mlc!.MlcType})", by);
        if (level is not null) await Event(c, tx, id, "TRIAGE", "Triage " + level + Vitals(t!), by);
        if (t?.BayId is { } bay) await PutInBay(c, tx, id, bay, facilityId, by);
        if (b.DoctorId is { } doc) await AssignDoctor(c, tx, id, doc, facilityId, by);
        await Audit(c, tx, erNo, "C", null, new { uhid, arrival, complaint, mlcNo, level, b.DoctorId }, by);
        await tx.CommitAsync();
        return await LoadAsync(c, null, id, facilityId);
    }

    /// <summary>A patient registered at the emergency desk with the least details; the rest is filled in at Front Office later.</summary>
    private async Task<(long, string)> QuickPatientAsync(SqlConnection c, IDbTransaction tx, ErRegister b, int facilityId, string erNo, string by)
    {
        var gender = (b.Gender ?? "").ToUpperInvariant();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = 'GENDER' AND Code = @gender AND IsActive = 1", new { gender }, tx) == 0)
            throw Invalid("gender", "Choose the gender");
        var today = Today;
        DateOnly dob; bool estimated;
        if (b.Dob is { } d) { if (d > today || d < today.AddYears(-120)) throw Invalid("dob", "Check the date of birth"); dob = d; estimated = false; }
        else if (b.AgeYears is { } age) { if (age is < 0 or > 120) throw Invalid("ageYears", "Age 0 to 120"); dob = new DateOnly(today.Year - age, 7, 1); estimated = true; }
        else if (b.Unknown) { dob = new DateOnly(today.Year - 35, 7, 1); estimated = true; }
        else throw Invalid("ageYears", "Enter the age or the date of birth");
        string first; string? last;
        string mobile;
        if (b.Unknown)
        {
            first = "Unknown";
            last = (gender == "F" ? "Female" : gender == "M" ? "Male" : "Patient") + " " + erNo.Split('/').Last().TrimStart('0');
            mobile = Clean(b.Mobile, 15) ?? "0000000000";
        }
        else
        {
            first = Clean(b.FirstName, 60) ?? throw Invalid("firstName", "Enter the name");
            last = Clean(b.LastName, 60);
            mobile = Clean(b.Mobile, 15) ?? Clean(b.BroughtByPhone, 15) ?? throw Invalid("mobile", "Enter a mobile number (the patient's or the attendant's)");
        }
        if (!System.Text.RegularExpressions.Regex.IsMatch(mobile, "^[0-9]{6,15}$")) throw Invalid("mobile", "Enter the mobile number in digits");
        // The same person registered twice (a double click, or registering again after an error): stop, and point to the first one.
        if (!b.Unknown)
        {
            var twice = await c.QuerySingleOrDefaultAsync<(string ErNo, string Uhid)>(@"SELECT TOP 1 v.ErNo, p.Uhid FROM pat.Patient p JOIN er.Visit v ON v.PatientId = p.PatientId
                 WHERE p.FirstName = @first AND ISNULL(p.LastName, '') = ISNULL(@last, '') AND p.Mobile = @mobile AND p.GenderCode = @gender
                   AND v.Status IN ('WAITING', 'TRIAGED', 'IN_TREATMENT', 'OBSERVATION') AND v.ArrivedAt > DATEADD(hour, -12, SYSUTCDATETIME())",
                new { first, last, mobile, gender }, tx);
            if (twice.ErNo is not null) throw new OpdConflict($"{first} {last} is already registered in the emergency as {twice.ErNo} (UHID {twice.Uhid}). Open that patient on the board.");
        }
        var args = new DynamicParameters();
        args.Add("@FacilityId", facilityId);
        args.Add("@Uhid", dbType: DbType.AnsiString, size: 20, direction: ParameterDirection.Output);
        await c.ExecuteAsync("pat.usp_NextUhid", args, tx, commandType: CommandType.StoredProcedure);
        var uhid = args.Get<string>("@Uhid");
        var remarks = b.Unknown ? $"Unknown patient brought to the emergency ({erNo}). Identity not known." : $"Registered in the emergency ({erNo}). Complete the details at Front Office.";
        var pid = await c.ExecuteScalarAsync<long>(@"INSERT pat.Patient (Uhid, FacilityId, FirstName, LastName, GenderCode, DateOfBirth, IsDobEstimated, NationalityCode, MobileCountryCode, Mobile, Remarks, CreatedBy)
            OUTPUT INSERTED.PatientId VALUES (@uhid, @facilityId, @first, @last, @gender, @dob, @estimated, 'IN', '+91', @mobile, @remarks, @by)",
            new { uhid, facilityId, first, last, gender, dob, estimated, mobile, remarks, by }, tx);
        await c.ExecuteAsync("INSERT pat.PatientPayer (PatientId, PayerType, IsDefault, IsActive, CreatedBy) VALUES (@pid, 'CASH', 1, 1, @by)", new { pid, by }, tx);
        if (Clean(b.BroughtBy, 100) is { } kin)
            await c.ExecuteAsync("INSERT pat.PatientKin (PatientId, Name, RelationCode, Phone, IsEmergencyContact, SortOrder) VALUES (@pid, @kin, NULL, @phone, 1, 1)",
                new { pid, kin, phone = Clean(b.BroughtByPhone, 15) }, tx);
        await c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, Reason, NewValues, ChangedBy) VALUES ('Patient', @uhid, 'C', @why, @n, @by)",
            new { uhid, why = "Emergency registration " + erNo, n = JsonSerializer.Serialize(new { first, last, gender, dob, estimated, unknown = b.Unknown }, Json), by }, tx);
        return (pid, uhid);
    }

    private static void CheckTriage(ErTriage? t)
    {
        if (t is null) return;
        var level = Clean(t.Level, 6)?.ToUpperInvariant();
        if (level is not null && !Levels.Contains(level)) throw Invalid("triage.level", "Choose red, yellow, green or black");
        if (t.Gcs is { } g && (g < 3 || g > 15)) throw Invalid("triage.gcs", "GCS is 3 to 15");
        if (t.PainScore is > 10) throw Invalid("triage.painScore", "Pain is 0 to 10");
        if (t.SpO2 is > 100) throw Invalid("triage.spO2", "SpO2 is up to 100");
        if (t.Pulse is > 300) throw Invalid("triage.pulse", "Check the pulse");
        if (t.RespRate is > 90) throw Invalid("triage.respRate", "Check the respiratory rate");
        if (t.TempF is { } tf && (tf < 80 || tf > 115)) throw Invalid("triage.tempF", "Temperature in °F, 80 to 115");
        if (t.Rbs is { } r && (r < 10 || r > 1500)) throw Invalid("triage.rbs", "Blood sugar 10 to 1500 mg/dl");
        if ((t.BpSystolic is null) != (t.BpDiastolic is null)) throw Invalid("triage.bpSystolic", "Enter both BP numbers");
        if (t.BpSystolic is { } sy && t.BpDiastolic is { } di && di >= sy && sy > 0) throw Invalid("triage.bpDiastolic", "Diastolic BP must be lower than systolic");
    }
    private static string Vitals(ErTriage t)
    {
        var parts = new List<string>();
        if (t.Pulse is { } p) parts.Add($"P {p}");
        if (t.BpSystolic is { } s) parts.Add($"BP {s}/{t.BpDiastolic}");
        if (t.RespRate is { } r) parts.Add($"RR {r}");
        if (t.SpO2 is { } o) parts.Add($"SpO2 {o}%");
        if (t.TempF is { } f) parts.Add($"T {f}°F");
        if (t.Gcs is { } g) parts.Add($"GCS {g}");
        if (t.PainScore is { } pa) parts.Add($"pain {pa}/10");
        if (t.Rbs is { } rb) parts.Add($"RBS {rb}");
        return parts.Count == 0 ? "" : " · " + string.Join(", ", parts);
    }
    private static void CheckMlc(ErMlc m)
    {
        var type = (m.MlcType ?? "").ToUpperInvariant();
        if (!MlcTypes.Contains(type)) throw Invalid("mlc.mlcType", "Choose the kind of medico-legal case");
        if (m.PoliceInformedAt is { } at && at > DateTime.UtcNow.AddMinutes(5)) throw Invalid("mlc.policeInformedAt", "The time cannot be in the future");
    }

    // ================================================================ on the board

    private async Task<(SqlConnection, SqlTransaction, ErHead)> Begin(long id, int facilityId, bool mustBeOpen = true)
    {
        var c = await _db.OpenAsync();
        var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var h = await c.QuerySingleOrDefaultAsync<ErHead>(@"SELECT ErVisitId AS Id, ErNo, PatientId, VisitId, DoctorId, Status, BayId, TriageLevel, IsMlc, MlcNo, AdviceId
            FROM er.Visit WITH (UPDLOCK, ROWLOCK) WHERE ErVisitId = @id AND FacilityId = @facilityId", new { id, facilityId }, tx);
        if (h is null) { await tx.DisposeAsync(); await c.DisposeAsync(); throw new NotFound("Emergency visit not found"); }
        if (mustBeOpen && !Open.Contains(h.Status)) { await tx.DisposeAsync(); await c.DisposeAsync(); throw new OpdConflict($"{h.ErNo} has left the emergency ({h.Status.ToLowerInvariant()})"); }
        return (c, tx, h);
    }
    private sealed class ErHead
    {
        public long Id { get; set; }
        public string ErNo { get; set; } = "";
        public long PatientId { get; set; }
        public long? VisitId { get; set; }
        public int? DoctorId { get; set; }
        public string Status { get; set; } = "";
        public int? BayId { get; set; }
        public string? TriageLevel { get; set; }
        public bool IsMlc { get; set; }
        public string? MlcNo { get; set; }
        public long? AdviceId { get; set; }
    }
    private async Task<ErVisitDto> Done(SqlConnection c, SqlTransaction tx, long id, int facilityId)
    {
        await tx.CommitAsync();
        try { return await LoadAsync(c, null, id, facilityId); }
        finally { await tx.DisposeAsync(); await c.DisposeAsync(); }
    }
    private static async Task Fail(SqlConnection c, SqlTransaction tx) { await tx.DisposeAsync(); await c.DisposeAsync(); }

    public async Task<ErVisitDto> TriageAsync(long id, ErTriage t, int facilityId, string by)
    {
        CheckTriage(t);
        var level = Clean(t.Level, 6)?.ToUpperInvariant() ?? throw Invalid("triage.level", "Choose red, yellow, green or black");
        var (c, tx, h) = await Begin(id, facilityId);
        try
        {
            await c.ExecuteAsync(@"UPDATE er.Visit SET TriageLevel = @level, TriagedAt = SYSUTCDATETIME(), TriagedBy = @by, Pulse = @Pulse, BpSystolic = @BpSystolic, BpDiastolic = @BpDiastolic,
                    RespRate = @RespRate, SpO2 = @SpO2, TempF = @TempF, Gcs = @Gcs, PainScore = @PainScore, Rbs = @Rbs,
                    Status = CASE WHEN Status = 'WAITING' THEN 'TRIAGED' ELSE Status END, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ErVisitId = @id",
                new { level, by, t.Pulse, t.BpSystolic, t.BpDiastolic, t.RespRate, t.SpO2, t.TempF, t.Gcs, t.PainScore, t.Rbs, id }, tx);
            await Event(c, tx, id, "TRIAGE", (h.TriageLevel is null ? "Triage " : h.TriageLevel == level ? "Vitals again: " : $"Re-triage {h.TriageLevel} → ") + level + Vitals(t), by);
            if (t.BayId is { } bay && bay != h.BayId) await PutInBay(c, tx, id, bay, facilityId, by);
            return await Done(c, tx, id, facilityId);
        }
        catch { await Fail(c, tx); throw; }
    }

    public async Task<ErVisitDto> BayAsync(long id, int? bayId, int facilityId, string by)
    {
        var (c, tx, h) = await Begin(id, facilityId);
        try
        {
            if (bayId is { } b) await PutInBay(c, tx, id, b, facilityId, by);
            else
            {
                await c.ExecuteAsync("UPDATE er.Visit SET BayId = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ErVisitId = @id", new { id, by }, tx);
                await Event(c, tx, id, "BAY", "Out of the bay (waiting area)", by);
            }
            return await Done(c, tx, id, facilityId);
        }
        catch { await Fail(c, tx); throw; }
    }
    private static async Task PutInBay(SqlConnection c, IDbTransaction tx, long id, int bayId, int facilityId, string by)
    {
        var bay = await c.QuerySingleOrDefaultAsync<(string Code, string Name, bool Active)>("SELECT Code, Name, IsActive FROM er.Bay WHERE BayId = @bayId AND FacilityId = @facilityId", new { bayId, facilityId }, tx);
        if (bay.Code is null) throw Invalid("bayId", "Choose a bay of this emergency");
        if (!bay.Active) throw Invalid("bayId", $"{bay.Code} is not in use");
        var who = await c.ExecuteScalarAsync<string?>(@"SELECT TOP 1 v.ErNo FROM er.Visit v WHERE v.BayId = @bayId AND v.ErVisitId <> @id AND v.Status IN ('WAITING', 'TRIAGED', 'IN_TREATMENT', 'OBSERVATION')", new { bayId, id }, tx);
        if (who is not null) throw new OpdConflict($"{bay.Code} has another patient ({who}). Choose a free bay.");
        await c.ExecuteAsync("UPDATE er.Visit SET BayId = @bayId, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ErVisitId = @id", new { bayId, by, id }, tx);
        await Event(c, tx, id, "BAY", $"Bay {bay.Code} ({bay.Name})", by);
    }

    public async Task<ErVisitDto> DoctorAsync(long id, int doctorId, int facilityId, string by)
    {
        var (c, tx, h) = await Begin(id, facilityId);
        try
        {
            await AssignDoctor(c, tx, id, doctorId, facilityId, by);
            return await Done(c, tx, id, facilityId);
        }
        catch { await Fail(c, tx); throw; }
    }
    /// <summary>The doctor takes the patient (change 091): the login's own doctor record is assigned.</summary>
    public async Task<ErVisitDto> TakeAsync(long id, int facilityId, string by)
    {
        var (c, tx, h) = await Begin(id, facilityId);
        try
        {
            var me = await c.ExecuteScalarAsync<int?>(@"SELECT TOP 1 d.DoctorId FROM opd.Doctor d JOIN sec.AppUser u ON u.UserId = d.UserId
                  WHERE u.Username = @by AND d.IsActive = 1 AND d.FacilityId = @facilityId", new { by, facilityId }, tx)
                ?? throw new ValidationFailed(new() { ["id"] = new[] { "Your login is not linked to a doctor. Ask IT to link it under Doctors." } });
            if (h.DoctorId is { } cur && cur != me) throw new OpdConflict("Another doctor already has this patient.");
            await AssignDoctor(c, tx, id, me, facilityId, by);
            return await Done(c, tx, id, facilityId);
        }
        catch { await Fail(c, tx); throw; }
    }
    private async Task AssignDoctor(SqlConnection c, IDbTransaction tx, long id, int doctorId, int facilityId, string by)
    {
        var h = await c.QuerySingleAsync<ErHead>("SELECT ErVisitId AS Id, ErNo, PatientId, VisitId, DoctorId, Status FROM er.Visit WHERE ErVisitId = @id", new { id }, tx);
        if (h.DoctorId == doctorId) return;
        string name;
        long visitId;
        if (h.VisitId is { } vid)
        {
            var note = await c.QuerySingleOrDefaultAsync<(long Id, string Status)>("SELECT EncounterId, Status FROM emr.Encounter WHERE VisitId = @vid", new { vid }, tx);
            if (note.Id != 0) throw new OpdConflict("The doctor has started the note. The doctor who wrote it stays; another doctor can see the patient on referral.");
            name = await OpdService.MoveEmergencyVisit(c, tx, vid, doctorId, facilityId, by);
            visitId = vid;
        }
        else
        {
            var uhid = await c.ExecuteScalarAsync<string>("SELECT Uhid FROM pat.Patient WHERE PatientId = @pid", new { pid = h.PatientId }, tx) ?? "";
            (visitId, _, name) = await OpdService.CreateEmergencyVisit(c, tx, h.PatientId, uhid, doctorId, facilityId, Today, h.ErNo, by);
        }
        await c.ExecuteAsync(@"UPDATE er.Visit SET DoctorId = @doctorId, VisitId = @visitId, SeenAt = ISNULL(SeenAt, SYSUTCDATETIME()),
                Status = CASE WHEN Status IN ('WAITING', 'TRIAGED') THEN 'IN_TREATMENT' ELSE Status END, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ErVisitId = @id",
            new { doctorId, visitId, by, id }, tx);
        await Event(c, tx, id, "DOCTOR", (h.DoctorId is null ? "Seen by Dr " : "Handed over to Dr ") + name, by);
    }

    public async Task<ErVisitDto> MlcAsync(long id, ErMlc m, int facilityId, string by)
    {
        var (c, tx, h) = await Begin(id, facilityId, mustBeOpen: false);
        try
        {
            if (!m.IsMlc)
            {
                if (h.IsMlc) throw new OpdConflict($"{h.MlcNo} is a medico-legal case. A medico-legal case is not undone; add a note if it was marked by mistake.");
                return await Done(c, tx, id, facilityId);
            }
            CheckMlc(m);
            var mlcNo = h.MlcNo ?? $"MLC/{FinancialYear}/{await NextNumber(c, tx, facilityId, "MLC", FinancialYear):D6}";
            await c.ExecuteAsync(@"UPDATE er.Visit SET IsMlc = 1, MlcNo = @mlcNo, MlcType = @type, PoliceStation = @ps, PoliceInformedAt = @at, PoliceOfficer = @officer, MlcNotes = @notes,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ErVisitId = @id",
                new { mlcNo, type = m.MlcType!.ToUpperInvariant(), ps = Clean(m.PoliceStation, 100), at = m.PoliceInformedAt, officer = Clean(m.PoliceOfficer, 100), notes = Clean(m.Notes, 500), by, id }, tx);
            await Event(c, tx, id, "MLC", h.IsMlc ? $"Medico-legal details changed" + (m.PoliceInformedAt is null ? "" : $"; police informed ({Clean(m.PoliceStation, 100) ?? "station not written"})")
                : $"Marked medico-legal case {mlcNo} ({m.MlcType})", by);
            await Audit(c, tx, h.ErNo, "U", null, new { mlcNo, m.MlcType, m.PoliceStation, m.PoliceInformedAt, m.PoliceOfficer }, by, "Medico-legal case");
            return await Done(c, tx, id, facilityId);
        }
        catch { await Fail(c, tx); throw; }
    }

    public async Task<ErVisitDto> NoteAsync(long id, string? text, int facilityId, string by)
    {
        var t = Clean(text, 1000) ?? throw Invalid("text", "Write the note");
        var (c, tx, _) = await Begin(id, facilityId, mustBeOpen: false);
        try { await Event(c, tx, id, "NOTE", t, by); return await Done(c, tx, id, facilityId); }
        catch { await Fail(c, tx); throw; }
    }

    public async Task<ErVisitDto> ObserveAsync(long id, bool on, int facilityId, string by)
    {
        var (c, tx, h) = await Begin(id, facilityId);
        try
        {
            if (on && h.DoctorId is null) throw new OpdConflict("A doctor has to see the patient before observation");
            await c.ExecuteAsync("UPDATE er.Visit SET Status = @st, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ErVisitId = @id",
                new { st = on ? "OBSERVATION" : (h.DoctorId is null ? (h.TriageLevel is null ? "WAITING" : "TRIAGED") : "IN_TREATMENT"), by, id }, tx);
            await Event(c, tx, id, "NOTE", on ? "Kept under observation" : "Observation ended", by);
            return await Done(c, tx, id, facilityId);
        }
        catch { await Fail(c, tx); throw; }
    }

    public async Task<ErVisitDto> DisposeAsync(long id, ErDispose b, int facilityId, string by)
    {
        var disp = (b.Disposition ?? "").ToUpperInvariant();
        if (!Dispositions.Contains(disp)) throw Invalid("disposition", "Choose how the patient leaves the emergency");
        var note = Clean(b.Note, 500);
        var referredTo = Clean(b.ReferredTo, 150);
        var cause = Clean(b.CauseOfDeath, 300);
        switch (disp)
        {
            case "REFER" when referredTo is null: throw Invalid("referredTo", "Write the hospital the patient is referred to");
            case "REFER" when note is null: throw Invalid("note", "Write why the patient is referred");
            case "LAMA" when note is null: throw Invalid("note", "Write what the patient or relatives were told, and that they chose to leave");
            case "ABSCONDED" when note is null: throw Invalid("note", "Write when the patient was last seen");
            case "DEATH" or "BROUGHT_DEAD" when b.DeathAt is null: throw Invalid("deathAt", "Enter the time of death");
            case "DEATH" or "BROUGHT_DEAD" when cause is null: throw Invalid("causeOfDeath", disp == "DEATH" ? "Write the cause of death" : "Write the findings (e.g. no pulse, no breathing, pupils fixed and dilated)");
            case "ADMIT" or "OT" when b.DepartmentId is null: throw Invalid("departmentId", disp == "OT" ? "Choose the surgical department" : "Choose the department to admit under");
            case "OT" when Clean(b.Procedure, 300) is null: throw Invalid("procedure", "Write the operation planned");
            case "OT" when b.SurgeonId is null: throw Invalid("surgeonId", "Choose the surgeon");
        }
        if (b.DeathAt is { } da && da > DateTime.UtcNow.AddMinutes(5)) throw Invalid("deathAt", "The time cannot be in the future");
        var (c, tx, h) = await Begin(id, facilityId);
        try
        {
            if (disp is not ("BROUGHT_DEAD" or "ABSCONDED" or "LAMA") && h.DoctorId is null) throw new OpdConflict("A doctor has to see the patient first");
            if (disp == "BROUGHT_DEAD" && h.DoctorId is null) throw new OpdConflict("A doctor has to declare the patient brought dead: assign the doctor first");
            long? adviceId = null;
            var procedure = disp == "OT" ? Clean(b.Procedure, 300) : null;
            string? surgeonName = null;
            if (disp == "OT")
            {
                surgeonName = await c.ExecuteScalarAsync<string?>("SELECT FullName FROM opd.Doctor WHERE DoctorId = @sid AND FacilityId = @facilityId AND IsActive = 1", new { sid = b.SurgeonId, facilityId }, tx)
                    ?? throw Invalid("surgeonId", "Choose the surgeon from the list");
            }
            if (disp is "ADMIT" or "OT")
            {
                var dep = b.DepartmentId!.Value;
                if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE DepartmentId = @dep AND FacilityId = @facilityId AND IsActive = 1", new { dep, facilityId }, tx) == 0)
                    throw Invalid("departmentId", "Choose a department of this unit");
                var admitDoc = disp == "OT" ? b.SurgeonId!.Value : b.AdmitDoctorId ?? h.DoctorId!.Value;
                if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opd.Doctor WHERE DoctorId = @admitDoc AND FacilityId = @facilityId AND IsActive = 1", new { admitDoc, facilityId }, tx) == 0)
                    throw Invalid("admitDoctorId", "Choose the consultant from the list");
                // An advice the doctor already gave from the note is used; otherwise one is made for the admission desk.
                adviceId = await c.ExecuteScalarAsync<long?>("SELECT TOP 1 AdviceId FROM emr.AdmissionAdvice WHERE PatientId = @pid AND Status = 'OPEN' ORDER BY CreatedAt DESC", new { pid = h.PatientId }, tx);
                if (adviceId is null)
                    adviceId = await c.ExecuteScalarAsync<long>(@"INSERT emr.AdmissionAdvice (FacilityId, PatientId, VisitId, DoctorId, DepartmentId, Urgency, WardClassCode, Diagnosis, Notes, CreatedBy)
                        OUTPUT INSERTED.AdviceId VALUES (@facilityId, @pid, @vid, @admitDoc, @dep, @urg, @wc, @diag, @notes, @by)",
                        new { facilityId, pid = h.PatientId, vid = h.VisitId, admitDoc, dep, urg = b.Urgent ? "URGENT" : "ROUTINE", wc = Clean(b.WardClassCode, 20)?.ToUpperInvariant(),
                              diag = Clean(b.Diagnosis, 300),
                              notes = (disp == "OT" ? $"Emergency surgery: {procedure} (Dr {surgeonName}). Shifted to OT from {h.ErNo}" : $"From the emergency, {h.ErNo}") + (note is null ? "" : ". " + note), by }, tx);
                else if (disp == "OT")
                    await c.ExecuteAsync("UPDATE emr.AdmissionAdvice SET Urgency = 'URGENT', Notes = LEFT(CONCAT(@n, ISNULL('. ' + Notes, '')), 300) WHERE AdviceId = @adviceId",
                        new { n = $"Emergency surgery: {procedure} (Dr {surgeonName}). Shifted to OT from {h.ErNo}", adviceId }, tx);
            }
            await c.ExecuteAsync(@"UPDATE er.Visit SET Status = 'DISPOSED', Disposition = @disp, DisposedAt = SYSUTCDATETIME(), DisposedBy = @by, DispositionNote = @note,
                    ReferredTo = @referredTo, DeathAt = @deathAt, CauseOfDeath = @cause, AdviceId = ISNULL(@adviceId, AdviceId), OtProcedure = @procedure, OtSurgeonId = @surgeonId,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                 WHERE ErVisitId = @id",
                new { disp, by, note, referredTo, deathAt = disp is "DEATH" or "BROUGHT_DEAD" ? b.DeathAt : null, cause = disp is "DEATH" or "BROUGHT_DEAD" ? cause : null, adviceId, procedure, surgeonId = disp == "OT" ? b.SurgeonId : null, id }, tx);
            if (h.VisitId is { } vid)
                await c.ExecuteAsync("UPDATE opd.Visit SET Status = 'COMPLETED', CompletedAt = ISNULL(CompletedAt, SYSUTCDATETIME()), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE VisitId = @vid AND Status IN ('WAITING', 'CALLED', 'IN_CONSULT')",
                    new { vid, by }, tx);
            var label = disp switch
            {
                "ADMIT" => "Admission advised; sent to the admission desk",
                "OT" => $"Shifted to the operation theatre: {procedure} (Dr {surgeonName}); admission advised", "DISCHARGE" => "Discharged from the emergency", "REFER" => "Referred to " + referredTo,
                "LAMA" => "Left against medical advice", "ABSCONDED" => "Absconded", "DEATH" => "Died", _ => "Brought dead"
            };
            await Event(c, tx, id, "DISPOSED", label + (note is null || disp is "ADMIT" or "OT" ? "" : ". " + note), by);
            await Audit(c, tx, h.ErNo, "U", new { h.Status }, new { disposition = disp, note, referredTo, b.DeathAt, cause, adviceId }, by, "Left the emergency");
            return await Done(c, tx, id, facilityId);
        }
        catch { await Fail(c, tx); throw; }
    }

    public async Task<ErVisitDto> CancelAsync(long id, string? reason, int facilityId, string by)
    {
        var why = Clean(reason, 200) ?? throw Invalid("text", "Say why the registration is cancelled");
        var (c, tx, h) = await Begin(id, facilityId);
        try
        {
            if (h.VisitId is { } vid)
            {
                var billed = await c.ExecuteScalarAsync<string>("SELECT BillStatus FROM opd.Visit WHERE VisitId = @vid", new { vid }, tx);
                if (billed == "BILLED") throw new OpdConflict("The emergency visit has been billed. Cancel the bill first.");
                if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM emr.Encounter WHERE VisitId = @vid", new { vid }, tx) > 0)
                    throw new OpdConflict("The doctor has written a note. Give the patient a disposition instead of cancelling.");
                await c.ExecuteAsync("UPDATE opd.Visit SET Status = 'CANCELLED', CancelReason = @why, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE VisitId = @vid", new { why = "Emergency registration cancelled: " + why, by, vid }, tx);
            }
            await c.ExecuteAsync("UPDATE er.Visit SET Status = 'CANCELLED', CancelReason = @why, BayId = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ErVisitId = @id", new { why, by, id }, tx);
            await Event(c, tx, id, "CANCELLED", "Registration cancelled: " + why, by);
            await Audit(c, tx, h.ErNo, "D", new { h.Status }, null, by, why);
            return await Done(c, tx, id, facilityId);
        }
        catch { await Fail(c, tx); throw; }
    }

    // ================================================================ case sheet (change 042)

    /// <summary>The emergency visit of an OPD visit of type EMERGENCY (the doctor workbench sends the doctor here).</summary>
    public async Task<long?> ByVisitAsync(long visitId, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.ExecuteScalarAsync<long?>("SELECT ErVisitId FROM er.Visit WHERE VisitId = @visitId AND FacilityId = @facilityId", new { visitId, facilityId });
    }

    public async Task<ErCaseSheetDto> CaseSheetAsync(long id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var dto = new ErCaseSheetDto { Visit = await LoadAsync(c, null, id, facilityId) };
        var row = await c.QuerySingleOrDefaultAsync<(string Data, long Version, DateTime? UpdatedAt, string? UpdatedBy)>(
            "SELECT Data, CAST(RowVer AS bigint), ISNULL(UpdatedAt, CreatedAt), ISNULL(UpdatedBy, CreatedBy) FROM er.CaseSheet WHERE ErVisitId = @id", new { id });
        if (row.Data is not null)
        {
            dto.Data = JsonDocument.Parse(row.Data).RootElement.Clone();
            dto.Version = row.Version; dto.UpdatedAt = row.UpdatedAt; dto.UpdatedBy = row.UpdatedBy;
        }
        if (dto.Visit.VisitId is { } vid) dto.Encounter = await _emr.EncounterAsync(vid, facilityId);
        return dto;
    }

    /// <summary>Re-opens a signed case sheet for a correction (the doctor's note is amended; the reason goes in the audit log).</summary>
    public async Task<ErCaseSheetDto> AmendCaseSheetAsync(long id, string? reason, int facilityId, string by)
    {
        long? visitId;
        await using (var c = await _db.OpenAsync())
            visitId = await c.ExecuteScalarAsync<long?>("SELECT VisitId FROM er.Visit WHERE ErVisitId = @id AND FacilityId = @facilityId", new { id, facilityId });
        if (visitId is null) throw new NotFound("Emergency visit not found");
        await _emr.AmendAsync(visitId.Value, reason, facilityId, by);
        await using (var c = await _db.OpenAsync())
        {
            await using var tx = await c.BeginTransactionAsync();
            await Event(c, tx, id, "NOTE", "Case sheet re-opened for a correction: " + (Clean(reason, 200) ?? ""), by);
            await tx.CommitAsync();
        }
        return await CaseSheetAsync(id, facilityId);
    }

    public async Task<ErCaseSheetDto> SaveCaseSheetAsync(long id, ErCaseSheetSave b, int facilityId, string by)
    {
        if (b.Data.ValueKind != JsonValueKind.Object) throw Invalid("data", "Nothing to save");
        var json = b.Data.GetRawText();
        if (json.Length > 200_000) throw Invalid("data", "The case sheet is too long");
        long visitId;
        await using (var c = await _db.OpenAsync())
        {
            var h = await c.QuerySingleOrDefaultAsync<(long? VisitId, string Status, string ErNo)>("SELECT VisitId, Status, ErNo FROM er.Visit WHERE ErVisitId = @id AND FacilityId = @facilityId", new { id, facilityId })
                ;
            if (h.ErNo is null) throw new NotFound("Emergency visit not found");
            if (h.Status == "CANCELLED") throw new OpdConflict($"{h.ErNo} was cancelled");
            visitId = h.VisitId ?? throw new OpdConflict("Assign the doctor first: the case sheet is written by the doctor who has the patient");
            var cur = await c.ExecuteScalarAsync<long?>("SELECT CAST(RowVer AS bigint) FROM er.CaseSheet WHERE ErVisitId = @id", new { id });
            if (cur is not null && cur != b.Version) throw new OpdConflict("Someone saved this case sheet just now. Reload it, then make your change again.");
        }
        // The doctor's note first: it checks the diagnoses, orders and medicines.
        if (b.Encounter is not null) await _emr.SaveEncounterAsync(visitId, b.Encounter, b.Finish, facilityId, by);
        await using (var c = await _db.OpenAsync())
        {
            await using var tx = await c.BeginTransactionAsync();
            var n = await c.ExecuteAsync("UPDATE er.CaseSheet SET Data = @json, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ErVisitId = @id", new { json, by, id }, tx);
            if (n == 0) await c.ExecuteAsync("INSERT er.CaseSheet (ErVisitId, Data, CreatedBy) VALUES (@id, @json, @by)", new { id, json, by }, tx);
            if (b.Finish) await Event(c, tx, id, "NOTE", "Case sheet signed by the doctor", by);
            await tx.CommitAsync();
        }
        return await CaseSheetAsync(id, facilityId);
    }
}
