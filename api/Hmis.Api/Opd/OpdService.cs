using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Opd;

internal sealed class LastVisitRow
{
    public long VisitId { get; set; }
    public DateOnly VisitDate { get; set; }
}

internal sealed class PatientRef
{
    public long PatientId { get; set; }
    public string Uhid { get; set; } = "";
    public bool IsDeceased { get; set; }
    public string? MergedUhid { get; set; }
}

internal sealed class VisitState
{
    public long Id { get; set; }
    public string VisitNo { get; set; } = "";
    public string Status { get; set; } = "";
    public string BillStatus { get; set; } = "";
}

/// <summary>
/// OPD set-up, appointments, visits (tokens) and the consultation queue.
/// Business rules live here; OpdEndpoints only maps HTTP to these methods.
/// </summary>
public sealed partial class OpdService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] Sources = { "DESK", "PHONE", "ONLINE", "REFERRAL" };
    private static readonly string[] Kinds = { "CLINICAL", "DIAGNOSTIC", "SUPPORT", "ADMIN" };
    private static readonly Dictionary<string, string[]> NextStatus = new()
    {
        ["WAITING"] = new[] { "CALLED", "IN_CONSULT", "CANCELLED" },
        ["CALLED"] = new[] { "CALLED", "IN_CONSULT", "WAITING", "CANCELLED" },
        ["IN_CONSULT"] = new[] { "COMPLETED", "CANCELLED" },
        ["COMPLETED"] = Array.Empty<string>(),
        ["CANCELLED"] = Array.Empty<string>()
    };

    // Monday = 1 ... Sunday = 7, whatever SET DATEFIRST the server uses.
    private const string IsoDaySql = "((DATEPART(weekday, {0}) + @@DATEFIRST - 2) % 7) + 1";
    // The room for a day: the session's room if it has one, else the doctor's usual room.
    private static readonly string RoomSql =
        "COALESCE((SELECT TOP 1 s.RoomNo FROM opd.DoctorSession s WHERE s.DoctorId = d.DoctorId AND s.DayOfWeek = "
        + string.Format(IsoDaySql, "{0}") + " AND s.RoomNo IS NOT NULL ORDER BY s.StartTime), d.RoomNo)";

    private const string DoctorSql = @"
        SELECT d.DoctorId AS Id, d.Code, d.FullName AS Name, d.GenderCode AS Gender, d.Qualification, d.RegistrationNo,
               d.DepartmentId, dep.Name AS DepartmentName, d.Designation, d.DesignationCode, d.QualificationCodes, d.RoomNo, d.Mobile, d.Email,
               d.NewVisitFee, d.EmergencyFee, d.DaycareFee, d.FollowUpFee, CAST(d.FollowUpDays AS int) AS FollowUpDays,
               CAST(d.FreeFollowUps AS int) AS FreeFollowUps, d.IsActive AS Active,
               d.EmployeeId, emp.EmpCode AS EmployeeCode, d.UserId, au.Username
          FROM opd.Doctor d
          JOIN core.Department dep ON dep.DepartmentId = d.DepartmentId
          LEFT JOIN hr.Employee emp ON emp.EmployeeId = d.EmployeeId
          LEFT JOIN sec.AppUser au ON au.UserId = d.UserId";

    private const string AppointmentSql = @"
        SELECT a.AppointmentId AS Id, a.DoctorId, d.FullName AS DoctorName, dep.Name AS DepartmentName, a.ApptDate AS [Date],
               a.StartTime, a.EndTime, a.PatientId, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName,
               p.GenderCode AS Gender, p.DateOfBirth AS Dob, p.Mobile, a.ProvisionalName, a.ProvisionalMobile,
               a.VisitType, a.Source, a.Status, a.Remarks, a.VisitId, v.TokenNo, a.CancelReason, a.CreatedAt, a.CreatedBy
          FROM opd.Appointment a
          JOIN opd.Doctor d ON d.DoctorId = a.DoctorId
          JOIN core.Department dep ON dep.DepartmentId = d.DepartmentId
          LEFT JOIN pat.Patient p ON p.PatientId = a.PatientId
          LEFT JOIN opd.Visit v ON v.VisitId = a.VisitId";

    private static readonly string VisitSql = @"
        SELECT v.VisitId AS Id, v.VisitNo, v.VisitDate, v.TokenNo, p.Uhid,
               CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName,
               p.GenderCode AS Gender, p.DateOfBirth AS Dob, p.Mobile, p.IsVip,
               v.DoctorId, d.FullName AS DoctorName, dep.Name AS DepartmentName, " + string.Format(RoomSql, "v.VisitDate") + @" AS RoomNo,
               v.VisitType, v.VisitCategory, v.Fee, v.Status, v.BillStatus, v.AppointmentId, a.StartTime AS AppointmentStart,
               v.ArrivedAt, v.CalledAt, v.StartedAt, v.CompletedAt, v.CancelReason, v.CreatedBy
          FROM opd.Visit v
          JOIN pat.Patient p ON p.PatientId = v.PatientId
          JOIN opd.Doctor d ON d.DoctorId = v.DoctorId
          JOIN core.Department dep ON dep.DepartmentId = v.DepartmentId
          LEFT JOIN opd.Appointment a ON a.AppointmentId = v.AppointmentId";

    [GeneratedRegex(@"^(dr\.?\s+)+", RegexOptions.IgnoreCase)] private static partial Regex DrPrefixRx();
    [GeneratedRegex("^[6-9][0-9]{9}$")] private static partial Regex MobileRx();
    [GeneratedRegex(@"^[^\s@]+@[^\s@]+\.[^\s@]{2,}$")] private static partial Regex EmailRx();
    [GeneratedRegex("^([01][0-9]|2[0-3]):[0-5][0-9]$")] private static partial Regex TimeRx();

    private readonly Db _db;
    private readonly int _utcOffsetMinutes;

    public OpdService(Db db, IConfiguration cfg)
    {
        _db = db;
        _utcOffsetMinutes = cfg.GetValue("Hospital:UtcOffsetMinutes", 330);   // India: UTC + 5:30
    }

    // ------------------------------------------------------------------ clock and small helpers

    private DateTime LocalNow => DateTime.UtcNow.AddMinutes(_utcOffsetMinutes);
    public DateOnly Today => DateOnly.FromDateTime(LocalNow);
    private TimeSpan NowTime => LocalNow.TimeOfDay;

    private static int IsoDay(DateOnly d) => d.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)d.DayOfWeek;
    private static string Hm(TimeSpan t) => t.ToString(@"hh\:mm");
    private static TimeSpan? ParseHm(string? s) =>
        s is not null && TimeRx().IsMatch(s.Trim()) ? TimeSpan.ParseExact(s.Trim(), @"hh\:mm", null) : null;
    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static ValidationFailed Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = new[] { message } });
    private static bool IsUniqueViolation(SqlException ex, string index) => ex.Number is 2601 or 2627 && ex.Message.Contains(index);

    private static Task Audit(SqlConnection c, IDbTransaction? tx, string entity, string key, string action,
        object? oldValues, object? newValues, string by, string? reason = null) =>
        c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, Reason, OldValues, NewValues, ChangedBy)
                         VALUES (@entity, @key, @action, @reason, @oldJson, @newJson, @by)",
            new
            {
                entity, key, action, reason, by,
                oldJson = oldValues is null ? null : JsonSerializer.Serialize(oldValues, Json),
                newJson = newValues is null ? null : JsonSerializer.Serialize(newValues, Json)
            }, tx);

    private static SessionDto SessionToDto(SessionRow s) => new()
    {
        DayOfWeek = s.DayOfWeek, StartTime = Hm(s.StartTime), EndTime = Hm(s.EndTime), SlotMinutes = s.SlotMinutes, RoomNo = s.RoomNo
    };

    private static AppointmentDto ApptToDto(AppointmentRow r) => new()
    {
        Id = r.Id, DoctorId = r.DoctorId, DoctorName = r.DoctorName, DepartmentName = r.DepartmentName, Date = r.Date,
        StartTime = Hm(r.StartTime), EndTime = Hm(r.EndTime), Uhid = r.Uhid,
        PatientName = r.PatientId is null ? r.ProvisionalName ?? "" : r.PatientName ?? "",
        Gender = r.Gender, Dob = r.Dob, Mobile = r.PatientId is null ? r.ProvisionalMobile : r.Mobile,
        Provisional = r.PatientId is null, VisitType = r.VisitType, Source = r.Source, Status = r.Status, Remarks = r.Remarks,
        VisitId = r.VisitId, TokenNo = r.TokenNo, CancelReason = r.CancelReason, CreatedAt = r.CreatedAt, CreatedBy = r.CreatedBy
    };

    private static VisitDto VisitToDto(VisitRow r) => new()
    {
        Id = r.Id, VisitCategory = r.VisitCategory, VisitNo = r.VisitNo, VisitDate = r.VisitDate, TokenNo = r.TokenNo, Uhid = r.Uhid, PatientName = r.PatientName,
        Gender = r.Gender, Dob = r.Dob, Mobile = r.Mobile, IsVip = r.IsVip, DoctorId = r.DoctorId, DoctorName = r.DoctorName,
        DepartmentName = r.DepartmentName, RoomNo = r.RoomNo, VisitType = r.VisitType, Fee = r.Fee, Status = r.Status,
        BillStatus = r.BillStatus, AppointmentId = r.AppointmentId,
        AppointmentTime = r.AppointmentStart is { } st ? Hm(st) : null,
        ArrivedAt = r.ArrivedAt, CalledAt = r.CalledAt, StartedAt = r.StartedAt, CompletedAt = r.CompletedAt,
        CancelReason = r.CancelReason, CreatedBy = r.CreatedBy
    };

    private static async Task<PatientRef> FindPatient(SqlConnection c, IDbTransaction? tx, string? uhid, string field = "uhid")
    {
        var u = (uhid ?? "").Trim().ToUpperInvariant();
        if (u.Length == 0) throw Invalid(field, "Choose the patient");
        var p = await c.QuerySingleOrDefaultAsync<PatientRef>(@"
            SELECT p.PatientId, p.Uhid, p.IsDeceased, m.Uhid AS MergedUhid
              FROM pat.Patient p LEFT JOIN pat.Patient m ON m.PatientId = p.MergedIntoPatientId
             WHERE p.Uhid = @u", new { u }, tx);
        if (p is null) throw Invalid(field, $"No patient with UHID {u}");
        if (p.MergedUhid is not null) throw Invalid(field, $"This record was merged into {p.MergedUhid}. Use that UHID.");
        if (p.IsDeceased) throw Invalid(field, "This patient is recorded as deceased");
        return p;
    }

    private static async Task<DoctorDto> FindDoctor(SqlConnection c, IDbTransaction? tx, int? doctorId, int facilityId, string field = "doctorId")
    {
        if (doctorId is null or 0) throw Invalid(field, "Choose the doctor");
        var d = await c.QuerySingleOrDefaultAsync<DoctorDto>(DoctorSql + " WHERE d.DoctorId = @doctorId AND d.FacilityId = @facilityId",
            new { doctorId, facilityId }, tx);
        if (d is null) throw Invalid(field, "This doctor is not in the list");
        if (!d.Active) throw Invalid(field, $"Dr {d.Name} is marked inactive");
        return d;
    }

    private static Task<LeaveDto?> LeaveOn(SqlConnection c, IDbTransaction? tx, int doctorId, DateOnly date) =>
        c.QuerySingleOrDefaultAsync<LeaveDto>(@"SELECT TOP 1 LeaveId AS Id, FromDate, ToDate, Reason FROM opd.DoctorLeave
             WHERE DoctorId = @doctorId AND @date BETWEEN FromDate AND ToDate ORDER BY FromDate", new { doctorId, date }, tx);

    private static async Task<List<SessionRow>> SessionsOn(SqlConnection c, IDbTransaction? tx, int doctorId, DateOnly date) =>
        (await c.QueryAsync<SessionRow>(@"SELECT DoctorId, CAST(DayOfWeek AS int) AS DayOfWeek, StartTime, EndTime,
                CAST(SlotMinutes AS int) AS SlotMinutes, RoomNo
              FROM opd.DoctorSession WHERE DoctorId = @doctorId AND DayOfWeek = @day ORDER BY StartTime",
            new { doctorId, day = IsoDay(date) }, tx)).ToList();

    /// <summary>Every slot start in the given sessions, with its end time and session.</summary>
    private static IEnumerable<(TimeSpan Start, TimeSpan End, SessionRow Session)> SlotsOf(IEnumerable<SessionRow> sessions)
    {
        foreach (var s in sessions)
        {
            var step = TimeSpan.FromMinutes(s.SlotMinutes);
            for (var t = s.StartTime; t + step <= s.EndTime; t += step) yield return (t, t + step, s);
        }
    }

    // ------------------------------------------------------------------ departments

    public async Task<IEnumerable<DepartmentRow>> DepartmentsAsync(int facilityId, string? kind, bool includeInactive)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<DepartmentRow>(@"
            SELECT dep.DepartmentId AS Id, dep.Code, dep.Name, dep.Kind, dep.IsActive AS Active,
                   (SELECT COUNT(*) FROM opd.Doctor x WHERE x.DepartmentId = dep.DepartmentId AND x.IsActive = 1) AS DoctorCount
              FROM core.Department dep
             WHERE dep.FacilityId = @facilityId AND (@kind IS NULL OR dep.Kind = @kind) AND (@all = 1 OR dep.IsActive = 1)
             ORDER BY dep.Name", new { facilityId, kind, all = includeInactive ? 1 : 0 });
    }

    public async Task<DepartmentRow> SaveDepartmentAsync(int? id, DepartmentEdit body, int facilityId, string by)
    {
        var name = Clean(body.Name, 120);
        var kind = (body.Kind ?? "CLINICAL").Trim().ToUpperInvariant();
        await using var c = await _db.OpenAsync();
        if (id is null)
        {
            var errors = new Dictionary<string, string[]>();
            if (name is null || name.Length < 2) errors["name"] = new[] { "Enter the department name" };
            if (!Kinds.Contains(kind)) errors["kind"] = new[] { "Choose clinical, diagnostic, support or admin" };
            if (errors.Count > 0) throw new ValidationFailed(errors);
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE FacilityId = @facilityId AND Name = @name", new { facilityId, name }) > 0)
                throw new OpdConflict($"A department named {name} already exists");
            // The code is made from the name (e.g. "Plastic Surgery" -> PLASTICSUR), with a number added if it is taken.
            var used = (await c.QueryAsync<string>("SELECT Code FROM core.Department WHERE FacilityId = @facilityId", new { facilityId })).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var stem = new string(name!.ToUpperInvariant().Where(char.IsLetterOrDigit).Take(10).ToArray());
            if (stem.Length == 0) stem = "DEPT";
            var code = stem;
            for (var n = 2; used.Contains(code); n++) code = stem + n;
            var newId = await c.ExecuteScalarAsync<int>(@"INSERT core.Department (FacilityId, Code, Name, Kind, IsActive, CreatedBy)
                OUTPUT INSERTED.DepartmentId VALUES (@facilityId, @code, @name, @kind, @active, @by)",
                new { facilityId, code, name, kind, active = body.Active ?? true, by });
            await Audit(c, null, "Department", code, "C", null, new { code, name, kind, active = body.Active ?? true }, by);
            return new DepartmentRow { Id = newId, Code = code, Name = name!, Kind = kind, Active = body.Active ?? true };
        }

        var old = await c.QuerySingleOrDefaultAsync<DepartmentRow>(
            "SELECT DepartmentId AS Id, Code, Name, Kind, IsActive AS Active FROM core.Department WHERE DepartmentId = @id AND FacilityId = @facilityId",
            new { id, facilityId });
        if (old is null) throw new NotFound("Department not found");
        var upd = new DepartmentRow
        {
            Id = old.Id, Code = old.Code, Name = name ?? old.Name,
            Kind = body.Kind is null ? old.Kind : kind, Active = body.Active ?? old.Active
        };
        if (!Kinds.Contains(upd.Kind)) throw Invalid("kind", "Choose clinical, diagnostic, support or admin");
        if (upd.Name.Length < 2) throw Invalid("name", "Enter the department name");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE FacilityId = @facilityId AND Name = @Name AND DepartmentId <> @Id",
                new { facilityId, upd.Name, upd.Id }) > 0)
            throw new OpdConflict($"A department named {upd.Name} already exists");
        if (!upd.Active && old.Active &&
            await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opd.Doctor WHERE DepartmentId = @id AND IsActive = 1", new { id }) > 0)
            throw new OpdConflict("Active doctors belong to this department. Move them or mark them inactive first.");
        await c.ExecuteAsync(@"UPDATE core.Department SET Name = @Name, Kind = @Kind, IsActive = @Active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
            WHERE DepartmentId = @Id", new { upd.Name, upd.Kind, upd.Active, upd.Id, by });
        await Audit(c, null, "Department", old.Code, "U", old, upd, by);
        return upd;
    }

    // ------------------------------------------------------------------ doctors

    public async Task<IEnumerable<DoctorDto>> DoctorsAsync(int facilityId, int? departmentId, bool includeInactive)
    {
        await using var c = await _db.OpenAsync();
        var list = (await c.QueryAsync<DoctorDto>(DoctorSql + @"
             WHERE d.FacilityId = @facilityId AND (@departmentId IS NULL OR d.DepartmentId = @departmentId) AND (@all = 1 OR d.IsActive = 1)
             ORDER BY d.FullName", new { facilityId, departmentId, all = includeInactive ? 1 : 0 })).ToList();
        var ids = list.Select(x => x.Id).ToArray();
        if (ids.Length == 0) return list;
        var sessions = await c.QueryAsync<SessionRow>(@"SELECT DoctorId, CAST(DayOfWeek AS int) AS DayOfWeek, StartTime, EndTime,
                CAST(SlotMinutes AS int) AS SlotMinutes, RoomNo FROM opd.DoctorSession WHERE DoctorId IN @ids ORDER BY DayOfWeek, StartTime", new { ids });
        var byDoctor = sessions.GroupBy(s => s.DoctorId).ToDictionary(g => g.Key, g => g.Select(SessionToDto).ToList());
        foreach (var doc in list) doc.Sessions = byDoctor.TryGetValue(doc.Id, out var ss) ? ss : new List<SessionDto>();
        return list;
    }

    public async Task<DoctorDto> DoctorAsync(int id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var d = await c.QuerySingleOrDefaultAsync<DoctorDto>(DoctorSql + " WHERE d.DoctorId = @id AND d.FacilityId = @facilityId", new { id, facilityId })
                ?? throw new NotFound("Doctor not found");
        var sessions = await c.QueryAsync<SessionRow>(@"SELECT DoctorId, CAST(DayOfWeek AS int) AS DayOfWeek, StartTime, EndTime,
                CAST(SlotMinutes AS int) AS SlotMinutes, RoomNo FROM opd.DoctorSession WHERE DoctorId = @id ORDER BY DayOfWeek, StartTime", new { id });
        d.Sessions = sessions.Select(SessionToDto).ToList();
        d.Leaves = (await c.QueryAsync<LeaveDto>(@"SELECT LeaveId AS Id, FromDate, ToDate, Reason FROM opd.DoctorLeave
                WHERE DoctorId = @id AND ToDate >= @from ORDER BY FromDate", new { id, from = Today.AddDays(-30) })).ToList();
        return d;
    }

    public async Task<DoctorDto> SaveDoctorAsync(int? id, DoctorEdit b, int facilityId, string by)
    {
        var errors = new Dictionary<string, string[]>();
        var name = DrPrefixRx().Replace((b.Name ?? "").Trim(), "");
        var mobile = Clean(b.Mobile, 15);
        var email = Clean(b.Email, 120);
        if (name.Length is < 2 or > 120) errors["name"] = new[] { "Enter the doctor's name (without Dr)" };
        if (b.DepartmentId is null or 0) errors["departmentId"] = new[] { "Choose the department" };
        if (mobile is not null && !MobileRx().IsMatch(mobile)) errors["mobile"] = new[] { "Enter a 10-digit mobile number" };
        if (email is not null && !EmailRx().IsMatch(email)) errors["email"] = new[] { "Enter a valid email address" };
        if (b.NewVisitFee is < 0 or > 100000) errors["newVisitFee"] = new[] { "Fee must be between 0 and 1,00,000" };
        if (b.EmergencyFee is < 0 or > 100000) errors["emergencyFee"] = new[] { "Fee must be between 0 and 1,00,000" };
        if (b.DaycareFee is < 0 or > 100000) errors["daycareFee"] = new[] { "Fee must be between 0 and 1,00,000" };
        if (b.FollowUpFee is < 0 or > 100000) errors["followUpFee"] = new[] { "Fee must be between 0 and 1,00,000" };
        if (b.FollowUpDays is < 0 or > 365) errors["followUpDays"] = new[] { "Between 0 and 365 days" };
        if (b.FreeFollowUps is < 0 or > 10) errors["freeFollowUps"] = new[] { "Between 0 and 10" };
        if (errors.Count > 0) throw new ValidationFailed(errors);

        await using var c = await _db.OpenAsync();
        var deptOk = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE DepartmentId = @dep AND FacilityId = @facilityId AND IsActive = 1",
            new { dep = b.DepartmentId, facilityId });
        if (deptOk == 0) throw Invalid("departmentId", "Choose an active department");

        // Designation and qualifications come from Lists and codes (DESIGNATION, DOC_QUAL). The names are kept as display text.
        var desigCode = Clean(b.DesignationCode, 20)?.ToUpperInvariant();
        string? desigName = null;
        if (desigCode is not null)
        {
            desigName = await c.ExecuteScalarAsync<string?>(
                "SELECT Name FROM core.LookupValue WHERE TypeCode = 'DESIGNATION' AND Code = @desigCode AND IsActive = 1", new { desigCode });
            if (desigName is null) throw Invalid("designationCode", "Choose a designation from the list");
        }
        var qualCodes = (b.QualificationCodes ?? Array.Empty<string>())
            .Select(q => (q ?? "").Trim().ToUpperInvariant()).Where(q => q.Length > 0).Distinct().ToArray();
        if (qualCodes.Length > 8) throw Invalid("qualificationCodes", "Choose up to 8 qualifications");
        var qualNames = qualCodes.Length == 0 ? new Dictionary<string, string>() :
            (await c.QueryAsync<CodeName>("SELECT Code, Name FROM core.LookupValue WHERE TypeCode = 'DOC_QUAL' AND Code IN @qualCodes AND IsActive = 1",
                new { qualCodes })).ToDictionary(x => x.Code, x => x.Name, StringComparer.OrdinalIgnoreCase);
        var unknown = qualCodes.FirstOrDefault(q => !qualNames.ContainsKey(q));
        if (unknown is not null) throw Invalid("qualificationCodes", $"Qualification {unknown} is not in the list any more");
        var qualText = qualCodes.Length == 0 ? null : string.Join(", ", qualCodes.Select(q => qualNames[q]));
        if (qualText is { Length: > 150 }) qualText = qualText[..150];

        // On the payroll: link to the employee record. The doctor then uses that employee's login (if any).
        int? employeeUserId = null;
        if (b.EmployeeId is { } empId)
        {
            var emp = await c.QuerySingleOrDefaultAsync<EmployeeLinkRow>(@"
                SELECT e.EmployeeId, e.EmpCode, e.IsActive, u.UserId, od.DoctorId AS OtherDoctorId, od.FullName AS OtherDoctorName
                  FROM hr.Employee e
                  LEFT JOIN sec.AppUser u ON u.EmployeeId = e.EmployeeId
                  LEFT JOIN opd.Doctor od ON od.EmployeeId = e.EmployeeId
                 WHERE e.EmployeeId = @empId AND e.FacilityId = @facilityId", new { empId, facilityId })
                ?? throw Invalid("employeeId", "Choose the employee from the list");
            if (!emp.IsActive) throw Invalid("employeeId", $"Employee {emp.EmpCode} is not active");
            if (emp.OtherDoctorId is { } od && od != id) throw new OpdConflict($"Employee {emp.EmpCode} is already linked to Dr {emp.OtherDoctorName}");
            employeeUserId = emp.UserId;
        }

        var values = new
        {
            name, gender = Clean(b.Gender, 20), qualification = qualText, qualCodes = qualCodes.Length == 0 ? null : string.Join(",", qualCodes),
            regNo = Clean(b.RegistrationNo, 40),
            dep = b.DepartmentId, designation = desigName, desigCode, room = Clean(b.RoomNo, 20), mobile, email,
            newFee = b.NewVisitFee ?? 0, erFee = b.EmergencyFee, dcFee = b.DaycareFee, fuFee = b.FollowUpFee ?? 0, fuDays = b.FollowUpDays ?? 7, freeFu = b.FreeFollowUps ?? 1,
            active = b.Active ?? true, employeeId = b.EmployeeId
        };

        try
        {
        if (id is null)
        {
            // The code is issued by the system: DR0001, DR0002, ... per facility. The lock stops two users getting the same number.
            await using var tx = await c.BeginTransactionAsync();
            var last = await c.ExecuteScalarAsync<int?>(@"SELECT MAX(TRY_CAST(SUBSTRING(Code, 3, 18) AS int))
                  FROM opd.Doctor WITH (UPDLOCK, HOLDLOCK) WHERE FacilityId = @facilityId AND Code LIKE 'DR[0-9]%'", new { facilityId }, tx);
            var code = "DR" + ((last ?? 0) + 1).ToString("D4");
            var newId = await c.ExecuteScalarAsync<int>(@"
                INSERT opd.Doctor (FacilityId, Code, FullName, GenderCode, Qualification, QualificationCodes, RegistrationNo, DepartmentId,
                                   Designation, DesignationCode, RoomNo, Mobile, Email, NewVisitFee, EmergencyFee, DaycareFee, FollowUpFee, FollowUpDays, FreeFollowUps, IsActive,
                                   EmployeeId, UserId, CreatedBy)
                OUTPUT INSERTED.DoctorId
                VALUES (@facilityId, @code, @name, @gender, @qualification, @qualCodes, @regNo, @dep,
                        @designation, @desigCode, @room, @mobile, @email, @newFee, @erFee, @dcFee, @fuFee, @fuDays, @freeFu, @active,
                        @employeeId, @employeeUserId, @by)",
                new
                {
                    facilityId, code, by, values.name, values.gender, values.qualification, values.qualCodes, values.regNo, values.dep,
                    values.designation, values.desigCode,
                    values.room, values.mobile, values.email, values.newFee, values.erFee, values.dcFee, values.fuFee, values.fuDays, values.freeFu, values.active,
                    values.employeeId, employeeUserId
                }, tx);
            await Audit(c, tx, "Doctor", code, "C", null, values, by);
            await tx.CommitAsync();
            id = newId;
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<DoctorDto>(DoctorSql + " WHERE d.DoctorId = @id AND d.FacilityId = @facilityId", new { id, facilityId })
                      ?? throw new NotFound("Doctor not found");
            await c.ExecuteAsync(@"
                UPDATE opd.Doctor SET FullName = @name, GenderCode = @gender, Qualification = @qualification, QualificationCodes = @qualCodes,
                       RegistrationNo = @regNo, DepartmentId = @dep, Designation = @designation, DesignationCode = @desigCode,
                       RoomNo = @room, Mobile = @mobile, Email = @email,
                       NewVisitFee = @newFee, EmergencyFee = @erFee, DaycareFee = @dcFee, FollowUpFee = @fuFee, FollowUpDays = @fuDays, FreeFollowUps = @freeFu, IsActive = @active,
                       EmployeeId = @employeeId,
                       UserId = CASE WHEN @employeeId IS NOT NULL THEN @employeeUserId WHEN @hadEmployee = 1 THEN NULL ELSE UserId END,
                       UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                 WHERE DoctorId = @id",
                new
                {
                    id, by, values.name, values.gender, values.qualification, values.qualCodes, values.regNo, values.dep,
                    values.designation, values.desigCode,
                    values.room, values.mobile, values.email, values.newFee, values.erFee, values.dcFee, values.fuFee, values.fuDays, values.freeFu, values.active,
                    values.employeeId, employeeUserId, hadEmployee = old.EmployeeId is null ? 0 : 1
                });
            old.Sessions = new List<SessionDto>();
            await Audit(c, null, "Doctor", old.Code, "U", old, values, by);
        }
        }
        catch (SqlException ex) when (IsUniqueViolation(ex, "UX_Doctor_Employee") || IsUniqueViolation(ex, "UX_Doctor_User"))
        {
            throw new OpdConflict("This employee or login is already linked to another doctor");
        }
        await c.DisposeAsync();
        return await DoctorAsync(id.Value, facilityId);
    }

    /// <summary>Replaces the doctor's weekly sessions. Booked appointments are kept even if they no longer fit.</summary>
    public async Task<DoctorDto> SaveSessionsAsync(int id, List<SessionDto>? sessions, int facilityId, string by)
    {
        sessions ??= new List<SessionDto>();
        if (sessions.Count > 40) throw Invalid("sessions", "Up to 40 sessions a week");
        var errors = new Dictionary<string, string[]>();
        var rows = new List<SessionRow>();
        for (var n = 0; n < sessions.Count; n++)
        {
            var s = sessions[n];
            var from = ParseHm(s.StartTime);
            var to = ParseHm(s.EndTime);
            var key = $"sessions.{n}";
            if (s.DayOfWeek is < 1 or > 7) errors[key] = new[] { "Choose the day" };
            else if (from is null || to is null) errors[key] = new[] { "Enter start and end times as HH:mm" };
            else if (to <= from) errors[key] = new[] { "The end time must be after the start time" };
            else if (s.SlotMinutes is < 5 or > 120) errors[key] = new[] { "Slot length must be 5 to 120 minutes" };
            else if ((to.Value - from.Value).TotalMinutes < s.SlotMinutes) errors[key] = new[] { "The session is shorter than one slot" };
            else rows.Add(new SessionRow { DayOfWeek = s.DayOfWeek, StartTime = from.Value, EndTime = to.Value, SlotMinutes = s.SlotMinutes, RoomNo = Clean(s.RoomNo, 20) });
        }
        if (errors.Count == 0)
        {
            foreach (var day in rows.GroupBy(r => r.DayOfWeek))
            {
                var ordered = day.OrderBy(r => r.StartTime).ToList();
                for (var k = 1; k < ordered.Count; k++)
                    if (ordered[k].StartTime < ordered[k - 1].EndTime)
                        errors["sessions"] = new[] { $"Two sessions overlap on {DayName(day.Key)}" };
            }
        }
        if (errors.Count > 0) throw new ValidationFailed(errors);

        await using (var c = await _db.OpenAsync())
        {
            var exists = await c.ExecuteScalarAsync<string?>("SELECT Code FROM opd.Doctor WHERE DoctorId = @id AND FacilityId = @facilityId", new { id, facilityId })
                         ?? throw new NotFound("Doctor not found");
            var old = (await c.QueryAsync<SessionRow>(@"SELECT DoctorId, CAST(DayOfWeek AS int) AS DayOfWeek, StartTime, EndTime,
                    CAST(SlotMinutes AS int) AS SlotMinutes, RoomNo FROM opd.DoctorSession WHERE DoctorId = @id ORDER BY DayOfWeek, StartTime", new { id }))
                .Select(SessionToDto).ToList();
            await using var tx = await c.BeginTransactionAsync();
            await c.ExecuteAsync("DELETE opd.DoctorSession WHERE DoctorId = @id", new { id }, tx);
            foreach (var r in rows)
                await c.ExecuteAsync(@"INSERT opd.DoctorSession (DoctorId, DayOfWeek, StartTime, EndTime, SlotMinutes, RoomNo)
                    VALUES (@id, @DayOfWeek, @StartTime, @EndTime, @SlotMinutes, @RoomNo)",
                    new { id, r.DayOfWeek, r.StartTime, r.EndTime, r.SlotMinutes, r.RoomNo }, tx);
            await Audit(c, tx, "DoctorSession", exists, "U", old, rows.Select(SessionToDto).ToList(), by);
            await tx.CommitAsync();
        }
        return await DoctorAsync(id, facilityId);
    }

    private static string DayName(int d) => d switch
    {
        1 => "Monday", 2 => "Tuesday", 3 => "Wednesday", 4 => "Thursday", 5 => "Friday", 6 => "Saturday", _ => "Sunday"
    };

    /// <summary>Adds leave. Returns the booked appointments in that period, so the desk can call those patients.</summary>
    public async Task<(LeaveDto Leave, List<AppointmentDto> Affected)> AddLeaveAsync(int id, LeaveEdit b, int facilityId, string by)
    {
        if (b.FromDate is null) throw Invalid("fromDate", "Enter the first day of leave");
        var to = b.ToDate ?? b.FromDate.Value;
        if (to < b.FromDate) throw Invalid("toDate", "The last day must be on or after the first day");
        if (to.DayNumber - b.FromDate.Value.DayNumber > 366) throw Invalid("toDate", "Enter leave of up to one year at a time");
        if (to < Today) throw Invalid("toDate", "This leave is entirely in the past");
        var reason = Clean(b.Reason, 150);

        await using var c = await _db.OpenAsync();
        var code = await c.ExecuteScalarAsync<string?>("SELECT Code FROM opd.Doctor WHERE DoctorId = @id AND FacilityId = @facilityId", new { id, facilityId })
                   ?? throw new NotFound("Doctor not found");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opd.DoctorLeave WHERE DoctorId = @id AND FromDate <= @to AND ToDate >= @from",
                new { id, from = b.FromDate, to }) > 0)
            throw new OpdConflict("This overlaps leave already entered. Remove that first.");
        var leaveId = await c.ExecuteScalarAsync<int>(@"INSERT opd.DoctorLeave (DoctorId, FromDate, ToDate, Reason, CreatedBy)
            OUTPUT INSERTED.LeaveId VALUES (@id, @from, @to, @reason, @by)", new { id, from = b.FromDate, to, reason, by });
        var leave = new LeaveDto { Id = leaveId, FromDate = b.FromDate.Value, ToDate = to, Reason = reason };
        await Audit(c, null, "DoctorLeave", code, "C", null, leave, by);
        var affected = (await c.QueryAsync<AppointmentRow>(AppointmentSql +
            " WHERE a.DoctorId = @id AND a.ApptDate BETWEEN @from AND @to AND a.Status = 'BOOKED' ORDER BY a.ApptDate, a.StartTime",
            new { id, from = b.FromDate, to })).Select(ApptToDto).ToList();
        return (leave, affected);
    }

    public async Task RemoveLeaveAsync(int leaveId, int facilityId, string by)
    {
        await using var c = await _db.OpenAsync();
        var old = await c.QuerySingleOrDefaultAsync<LeaveDto>(@"SELECT l.LeaveId AS Id, l.FromDate, l.ToDate, l.Reason
              FROM opd.DoctorLeave l JOIN opd.Doctor d ON d.DoctorId = l.DoctorId WHERE l.LeaveId = @leaveId AND d.FacilityId = @facilityId",
            new { leaveId, facilityId }) ?? throw new NotFound("Leave not found");
        var code = await c.ExecuteScalarAsync<string>("SELECT d.Code FROM opd.DoctorLeave l JOIN opd.Doctor d ON d.DoctorId = l.DoctorId WHERE l.LeaveId = @leaveId", new { leaveId });
        await c.ExecuteAsync("DELETE opd.DoctorLeave WHERE LeaveId = @leaveId", new { leaveId });
        await Audit(c, null, "DoctorLeave", code ?? leaveId.ToString(), "D", old, null, by);
    }

    // ------------------------------------------------------------------ slots

    public async Task<SlotDay> SlotsAsync(int doctorId, DateOnly date, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var doc = await c.QuerySingleOrDefaultAsync<DoctorDto>(DoctorSql + " WHERE d.DoctorId = @doctorId AND d.FacilityId = @facilityId", new { doctorId, facilityId })
                  ?? throw new NotFound("Doctor not found");
        var sessions = await SessionsOn(c, null, doctorId, date);
        var leave = await LeaveOn(c, null, doctorId, date);
        var appts = (await c.QueryAsync<AppointmentRow>(AppointmentSql +
                " WHERE a.DoctorId = @doctorId AND a.ApptDate = @date AND a.Status IN ('BOOKED', 'ARRIVED', 'NOSHOW') ORDER BY a.StartTime",
                new { doctorId, date })).ToList();

        var today = Today;
        var now = NowTime;
        var day = new SlotDay
        {
            DoctorId = doctorId, Date = date, OnLeave = leave is not null, LeaveReason = leave?.Reason,
            Sessions = sessions.Select(SessionToDto).ToList()
        };
        var byTime = appts.GroupBy(a => a.StartTime).ToDictionary(g => g.Key, g => g.First());
        foreach (var (start, end, session) in SlotsOf(sessions))
        {
            var slot = new SlotDto { Time = Hm(start), End = Hm(end), RoomNo = session.RoomNo ?? doc.RoomNo };
            if (byTime.Remove(start, out var appt))
            {
                slot.Appointment = ApptToDto(appt);
                slot.Status = appt.Status.ToLowerInvariant();
            }
            else if (date < today || (date == today && start < now)) slot.Status = "past";
            else if (leave is not null || !doc.Active) slot.Status = "leave";
            day.Slots.Add(slot);
        }
        // Bookings that no longer match the schedule (the timings were changed after booking).
        foreach (var appt in byTime.Values)
            day.Slots.Add(new SlotDto
            {
                Time = Hm(appt.StartTime), End = Hm(appt.EndTime), Status = appt.Status.ToLowerInvariant(),
                RoomNo = doc.RoomNo, OffSchedule = true, Appointment = ApptToDto(appt)
            });
        day.Slots = day.Slots.OrderBy(s => s.Time, StringComparer.Ordinal).ToList();
        return day;
    }

    // ------------------------------------------------------------------ visit type (new / follow-up)

    /// <summary>Visit category (change 120): OPD, ER (emergency) or DAYCARE; each has its own number series and fee.</summary>
    internal static string Category(string? v)
    {
        var x = (v ?? "").Trim().ToUpperInvariant();
        return x switch { "" or "OPD" => "OPD", "ER" or "EMERGENCY" => "ER", "DAYCARE" or "DC" => "DAYCARE",
            _ => throw new ValidationFailed(new() { ["category"] = new[] { "Choose OPD, emergency or day care" } }) };
    }
    internal static string SeriesKey(string cat) => cat switch { "ER" => "ERVISIT", "DAYCARE" => "DCVISIT", _ => "VISIT" };

    private static async Task<VisitTypeInfo> ComputeVisitType(SqlConnection c, IDbTransaction? tx, long patientId, DoctorDto d, DateOnly date, string cat = "OPD")
    {
        // Emergency and day care: their own fee (the new-visit fee when not set); the follow-up rules are for OPD visits.
        if (cat == "ER") return new VisitTypeInfo { VisitType = "EMERGENCY", Fee = d.EmergencyFee ?? d.NewVisitFee };
        if (cat == "DAYCARE") return new VisitTypeInfo { VisitType = "NEW", Fee = d.DaycareFee ?? d.NewVisitFee };
        var info = new VisitTypeInfo { VisitType = "NEW", Fee = d.NewVisitFee };
        if (d.FollowUpDays <= 0) return info;
        var last = await c.QuerySingleOrDefaultAsync<LastVisitRow>(@"
            SELECT TOP 1 VisitId, VisitDate FROM opd.Visit
             WHERE PatientId = @patientId AND DoctorId = @doctorId AND VisitType = 'NEW' AND Status <> 'CANCELLED' AND VisitDate <= @date
             ORDER BY VisitDate DESC, VisitId DESC", new { patientId, doctorId = d.Id, date }, tx);
        if (last is null) return info;
        var till = last.VisitDate.AddDays(d.FollowUpDays);
        if (date > till) return info;
        var usedFree = await c.ExecuteScalarAsync<int>(@"
            SELECT COUNT(*) FROM opd.Visit WHERE PatientId = @patientId AND DoctorId = @doctorId
               AND VisitType = 'FREE_FOLLOWUP' AND Status <> 'CANCELLED' AND VisitId > @lastId",
            new { patientId, doctorId = d.Id, lastId = last.VisitId }, tx);
        info.LastNewVisit = last.VisitDate;
        info.FollowUpTill = till;
        info.FreeFollowUpsLeft = Math.Max(0, d.FreeFollowUps - usedFree);
        if (info.FreeFollowUpsLeft > 0) { info.VisitType = "FREE_FOLLOWUP"; info.Fee = 0; }
        else { info.VisitType = "FOLLOWUP"; info.Fee = d.FollowUpFee; }
        return info;
    }

    public async Task<VisitTypeInfo> VisitTypeAsync(string? uhid, int? doctorId, DateOnly? date, int facilityId, string? category = null)
    {
        await using var c = await _db.OpenAsync();
        var p = await FindPatient(c, null, uhid);
        var d = await FindDoctor(c, null, doctorId, facilityId);
        return await ComputeVisitType(c, null, p.PatientId, d, date ?? Today, Category(category));
    }

    // ------------------------------------------------------------------ appointments

    /// <summary>Checks a slot can be booked: in the doctor's sessions, not past, not on leave. Returns the slot end time.</summary>
    private async Task<TimeSpan> CheckSlot(SqlConnection c, IDbTransaction? tx, DoctorDto d, DateOnly? date, string? startTime)
    {
        if (date is null) throw Invalid("date", "Choose the date");
        var start = ParseHm(startTime) ?? throw Invalid("startTime", "Choose the time");
        var today = Today;
        if (date < today || (date == today && start < NowTime.Subtract(TimeSpan.FromMinutes(5))))
            throw Invalid("startTime", "This time has already passed");
        if (date.Value.DayNumber - today.DayNumber > 120) throw Invalid("date", "Appointments can be booked up to 120 days ahead");
        var leave = await LeaveOn(c, tx, d.Id, date.Value);
        if (leave is not null) throw Invalid("date", $"Dr {d.Name} is on leave{(leave.Reason is null ? "" : " (" + leave.Reason + ")")} that day");
        var sessions = await SessionsOn(c, tx, d.Id, date.Value);
        foreach (var (s, e, _) in SlotsOf(sessions)) if (s == start) return e;
        throw Invalid("startTime", $"Dr {d.Name} has no OPD slot at {Hm(start)} that day");
    }

    private static async Task<AppointmentDto> LoadAppointment(SqlConnection c, IDbTransaction? tx, long id) =>
        ApptToDto(await c.QuerySingleOrDefaultAsync<AppointmentRow>(AppointmentSql + " WHERE a.AppointmentId = @id", new { id }, tx)
              ?? throw new NotFound("Appointment not found"));

    public async Task<IEnumerable<AppointmentDto>> AppointmentsAsync(int facilityId, DateOnly? from, DateOnly? to, int? doctorId, string? status, string? uhid)
    {
        await using var c = await _db.OpenAsync();
        var f = from ?? Today;
        var t = to ?? f;
        var rows = await c.QueryAsync<AppointmentRow>(AppointmentSql + @"
             WHERE a.FacilityId = @facilityId AND a.ApptDate BETWEEN @f AND @t
               AND (@doctorId IS NULL OR a.DoctorId = @doctorId) AND (@status IS NULL OR a.Status = @status)
               AND (@uhid IS NULL OR p.Uhid = @uhid)
             ORDER BY a.ApptDate, a.StartTime, d.FullName",
            new { facilityId, f, t, doctorId, status = Clean(status, 10)?.ToUpperInvariant(), uhid = Clean(uhid, 20)?.ToUpperInvariant() });
        return rows.Select(ApptToDto);
    }

    public async Task<AppointmentDto> BookAsync(BookRequest b, int facilityId, string by)
    {
        var source = (b.Source ?? "DESK").Trim().ToUpperInvariant();
        if (!Sources.Contains(source)) throw Invalid("source", "Choose how the booking came in");
        var remarks = Clean(b.Remarks, 250);

        await using var c = await _db.OpenAsync();
        var d = await FindDoctor(c, null, b.DoctorId, facilityId);
        var end = await CheckSlot(c, null, d, b.Date, b.StartTime);
        var start = ParseHm(b.StartTime)!.Value;
        var date = b.Date!.Value;

        long? patientId = null;
        string? provName = null, provMobile = null;
        var visitType = "NEW";
        if (!string.IsNullOrWhiteSpace(b.Uhid))
        {
            var p = await FindPatient(c, null, b.Uhid);
            patientId = p.PatientId;
            var already = await c.ExecuteScalarAsync<string?>(@"SELECT TOP 1 CONVERT(varchar(5), StartTime, 108) FROM opd.Appointment
                 WHERE PatientId = @pid AND DoctorId = @did AND ApptDate = @date AND Status IN ('BOOKED', 'ARRIVED')",
                new { pid = p.PatientId, did = d.Id, date });
            if (already is not null) throw new OpdConflict($"This patient already has an appointment with Dr {d.Name} that day at {already}");
            visitType = (await ComputeVisitType(c, null, p.PatientId, d, date)).VisitType;
        }
        else
        {
            provName = Clean(b.ProvisionalName, 120);
            provMobile = (b.ProvisionalMobile ?? "").Trim();
            var errors = new Dictionary<string, string[]>();
            if (provName is null || provName.Length < 2) errors["provisionalName"] = new[] { "Enter the caller's name, or choose a registered patient" };
            if (!MobileRx().IsMatch(provMobile)) errors["provisionalMobile"] = new[] { "Enter a 10-digit mobile number" };
            if (errors.Count > 0) throw new ValidationFailed(errors);
        }

        long id;
        try
        {
            id = await c.ExecuteScalarAsync<long>(@"
                INSERT opd.Appointment (FacilityId, DoctorId, PatientId, ProvisionalName, ProvisionalMobile, ApptDate, StartTime, EndTime,
                                        VisitType, Source, Remarks, CreatedBy)
                OUTPUT INSERTED.AppointmentId
                VALUES (@facilityId, @doctorId, @patientId, @provName, @provMobile, @date, @start, @end, @visitType, @source, @remarks, @by)",
                new { facilityId, doctorId = d.Id, patientId, provName, provMobile = patientId is null ? provMobile : null, date, start, end, visitType, source, remarks, by });
        }
        catch (SqlException ex) when (IsUniqueViolation(ex, "UX_Appointment_Slot"))
        {
            throw new OpdConflict("Someone has just booked this slot. Pick another time.");
        }
        var dto = await LoadAppointment(c, null, id);
        await Audit(c, null, "Appointment", id.ToString(), "C", null, dto, by);
        return dto;
    }

    public async Task<AppointmentDto> RescheduleAsync(long id, RescheduleRequest b, int facilityId, string by)
    {
        await using var c = await _db.OpenAsync();
        var old = await LoadAppointment(c, null, id);
        if (old.Status != "BOOKED") throw new OpdConflict("Only a booked appointment can be moved");
        var d = await FindDoctor(c, null, b.DoctorId ?? old.DoctorId, facilityId);
        var end = await CheckSlot(c, null, d, b.Date, b.StartTime);
        var start = ParseHm(b.StartTime)!.Value;
        var date = b.Date!.Value;
        var visitType = old.VisitType;
        if (old.Uhid is not null)
        {
            var p = await FindPatient(c, null, old.Uhid);
            visitType = (await ComputeVisitType(c, null, p.PatientId, d, date)).VisitType;
        }
        try
        {
            var n = await c.ExecuteAsync(@"UPDATE opd.Appointment SET DoctorId = @doctorId, ApptDate = @date, StartTime = @start, EndTime = @end,
                    VisitType = @visitType, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                 WHERE AppointmentId = @id AND Status = 'BOOKED'", new { doctorId = d.Id, date, start, end, visitType, by, id });
            if (n == 0) throw new OpdConflict("This appointment was changed by someone else. Refresh and try again.");
        }
        catch (SqlException ex) when (IsUniqueViolation(ex, "UX_Appointment_Slot"))
        {
            throw new OpdConflict("That slot is already booked. Pick another time.");
        }
        var dto = await LoadAppointment(c, null, id);
        await Audit(c, null, "Appointment", id.ToString(), "U", old, dto, by, "Rescheduled");
        return dto;
    }

    public async Task<AppointmentDto> CancelAppointmentAsync(long id, string? reason, string by)
    {
        var why = Clean(reason, 150);
        if (why is null || why.Length < 3) throw Invalid("reason", "Give a reason for cancelling");
        await using var c = await _db.OpenAsync();
        var old = await LoadAppointment(c, null, id);
        if (old.Status != "BOOKED") throw new OpdConflict(old.Status == "ARRIVED" ? "The patient has arrived. Cancel the visit in the queue instead." : "This appointment is not open");
        var n = await c.ExecuteAsync(@"UPDATE opd.Appointment SET Status = 'CANCELLED', CancelReason = @why, CancelledAt = SYSUTCDATETIME(), CancelledBy = @by,
                UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE AppointmentId = @id AND Status = 'BOOKED'", new { why, by, id });
        if (n == 0) throw new OpdConflict("This appointment was changed by someone else. Refresh and try again.");
        var dto = await LoadAppointment(c, null, id);
        await Audit(c, null, "Appointment", id.ToString(), "U", new { old.Status }, new { dto.Status }, by, why);
        return dto;
    }

    public async Task<AppointmentDto> NoShowAsync(long id, string by)
    {
        await using var c = await _db.OpenAsync();
        var old = await LoadAppointment(c, null, id);
        if (old.Status != "BOOKED") throw new OpdConflict("Only a booked appointment can be marked as not attended");
        var start = ParseHm(old.StartTime)!.Value;
        if (old.Date > Today || (old.Date == Today && start > NowTime))
            throw new OpdConflict("The appointment time has not come yet");
        await c.ExecuteAsync(@"UPDATE opd.Appointment SET Status = 'NOSHOW', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
             WHERE AppointmentId = @id AND Status = 'BOOKED'", new { by, id });
        var dto = await LoadAppointment(c, null, id);
        await Audit(c, null, "Appointment", id.ToString(), "U", new { old.Status }, new { dto.Status }, by);
        return dto;
    }

    // ------------------------------------------------------------------ visits (arrival, token)

    private static async Task<int> NextNumber(SqlConnection c, IDbTransaction tx, int facilityId, DateOnly date, string kind, int scopeId)
    {
        var p = new DynamicParameters();
        p.Add("@FacilityId", facilityId);
        p.Add("@CounterDate", date.ToDateTime(TimeOnly.MinValue), DbType.Date);
        p.Add("@Kind", kind);
        p.Add("@ScopeId", scopeId);
        p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
        await c.ExecuteAsync("opd.usp_NextDailyNumber", p, tx, commandType: CommandType.StoredProcedure);
        return p.Get<int>("@Number");
    }

    /// <summary>Registers an OPD visit and issues a token: for an appointment that has arrived, or a walk-in.</summary>
    public async Task<VisitDto> CreateVisitAsync(VisitRequest b, int facilityId, string by)
    {
        var today = Today;
        await using var c = await _db.OpenAsync();
        AppointmentDto? appt = null;
        if (b.AppointmentId is { } apptId)
        {
            appt = await LoadAppointment(c, null, apptId);
            if (appt.Status != "BOOKED") throw new OpdConflict(appt.Status == "ARRIVED" ? $"Already arrived (token {appt.TokenNo})" : "This appointment is not open");
            if (appt.Date != today) throw new OpdConflict("Only today's appointments can be marked as arrived");
        }
        var doctor = await FindDoctor(c, null, appt?.DoctorId ?? b.DoctorId, facilityId);
        var patient = await FindPatient(c, null, appt?.Uhid ?? b.Uhid);
        var leave = await LeaveOn(c, null, doctor.Id, today);
        if (leave is not null) throw new OpdConflict($"Dr {doctor.Name} is on leave today. Choose another doctor.");

        var cat = Category(b.Category);
        var existing = await c.ExecuteScalarAsync<int?>(@"SELECT TOP 1 TokenNo FROM opd.Visit
             WHERE PatientId = @pid AND DoctorId = @did AND VisitDate = @today AND VisitCategory = @cat AND Status <> 'CANCELLED'",
            new { pid = patient.PatientId, did = doctor.Id, today, cat });
        if (existing is not null) throw new OpdConflict($"This patient is already in Dr {doctor.Name}'s queue today with token {existing}");

        await using var tx = await c.BeginTransactionAsync();
        var vt = await ComputeVisitType(c, tx, patient.PatientId, doctor, today, cat);
        if (cat == "OPD" && (b.VisitType ?? "").Trim().ToUpperInvariant() == "NEW") { vt.VisitType = "NEW"; vt.Fee = doctor.NewVisitFee; }
        var visitNo = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, SeriesKey(cat));
        var token = await NextNumber(c, tx, facilityId, today, "TOKEN", doctor.Id);
        long visitId;
        try
        {
            visitId = await c.ExecuteScalarAsync<long>(@"
                INSERT opd.Visit (VisitNo, FacilityId, PatientId, DoctorId, DepartmentId, VisitDate, TokenNo, VisitType, VisitCategory, Fee, AppointmentId, BillStatus, CreatedBy)
                OUTPUT INSERTED.VisitId
                VALUES (@visitNo, @facilityId, @pid, @did, @dep, @today, @token, @type, @cat, @fee, @apptId, @bill, @by)",
                new
                {
                    visitNo, facilityId, pid = patient.PatientId, did = doctor.Id, dep = doctor.DepartmentId, today, token,
                    type = vt.VisitType, cat, fee = vt.Fee, apptId = appt?.Id, bill = vt.Fee == 0 ? "FREE" : "UNBILLED", by
                }, tx);
        }
        catch (SqlException ex) when (IsUniqueViolation(ex, "UX_Visit_PatientDoctorDay"))
        {
            throw new OpdConflict($"This patient is already in Dr {doctor.Name}'s queue today");
        }
        if (appt is not null)
        {
            var n = await c.ExecuteAsync(@"UPDATE opd.Appointment SET Status = 'ARRIVED', VisitId = @visitId, PatientId = COALESCE(PatientId, @pid),
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE AppointmentId = @apptId AND Status = 'BOOKED'",
                new { visitId, pid = patient.PatientId, by, apptId = appt.Id }, tx);
            if (n == 0) throw new OpdConflict("This appointment was changed by someone else. Refresh and try again.");
        }
        await Audit(c, tx, "Visit", visitNo, "C", null,
            new { visitNo, uhid = patient.Uhid, doctorId = doctor.Id, token, vt.VisitType, category = cat, vt.Fee, appointmentId = appt?.Id }, by);
        await tx.CommitAsync();
        return await VisitAsync(visitId);
    }

    public async Task<VisitDto> VisitAsync(long id)
    {
        await using var c = await _db.OpenAsync();
        var row = await c.QuerySingleOrDefaultAsync<VisitRow>(VisitSql + " WHERE v.VisitId = @id", new { id })
                  ?? throw new NotFound("Visit not found");
        var dto = VisitToDto(row);
        if (dto.Status is "WAITING" or "CALLED")
            dto.WaitingAhead = await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM opd.Visit
                WHERE DoctorId = @DoctorId AND VisitDate = @VisitDate AND Status IN ('WAITING', 'CALLED') AND TokenNo < @TokenNo",
                new { dto.DoctorId, dto.VisitDate, dto.TokenNo });
        return dto;
    }

    public async Task<IEnumerable<VisitDto>> VisitsAsync(int facilityId, DateOnly? date, int? doctorId, int? departmentId, string? status, string? uhid, string? category = null)
    {
        await using var c = await _db.OpenAsync();
        var rows = await c.QueryAsync<VisitRow>(VisitSql + @"
             WHERE v.FacilityId = @facilityId AND v.VisitDate = @date
               AND (@doctorId IS NULL OR v.DoctorId = @doctorId) AND (@departmentId IS NULL OR v.DepartmentId = @departmentId)
               AND (@status IS NULL OR v.Status = @status) AND (@uhid IS NULL OR p.Uhid = @uhid) AND (@cat IS NULL OR v.VisitCategory = @cat)
             ORDER BY d.FullName, v.TokenNo",
            new { cat = string.IsNullOrWhiteSpace(category) ? null : Category(category), facilityId, date = date ?? Today, doctorId, departmentId, status = Clean(status, 12)?.ToUpperInvariant(), uhid = Clean(uhid, 20)?.ToUpperInvariant() });
        return rows.Select(VisitToDto);
    }

    public async Task<VisitDto> SetVisitStatusAsync(long id, VisitStatusRequest b, string by)
    {
        var to = (b.Status ?? "").Trim().ToUpperInvariant();
        if (!NextStatus.ContainsKey(to)) throw Invalid("status", "Unknown status");
        var reason = Clean(b.Reason, 150);
        if (to == "CANCELLED" && (reason is null || reason.Length < 3)) throw Invalid("reason", "Give a reason for cancelling");

        await using (var c = await _db.OpenAsync())
        {
            var cur = await c.QuerySingleOrDefaultAsync<VisitState>("SELECT VisitId AS Id, VisitNo, Status, BillStatus FROM opd.Visit WHERE VisitId = @id", new { id })
                      ?? throw new NotFound("Visit not found");
            if (!NextStatus[cur.Status].Contains(to))
                throw new OpdConflict($"A visit that is {cur.Status.Replace('_', ' ').ToLowerInvariant()} cannot be changed to {to.Replace('_', ' ').ToLowerInvariant()}");
            if (to == "CANCELLED" && cur.BillStatus == "BILLED")
                throw new OpdConflict("This visit has been billed. Cancel or refund the bill first.");
            var n = await c.ExecuteAsync(@"
                UPDATE opd.Visit SET Status = @to,
                       CalledAt = CASE WHEN @to = 'CALLED' THEN SYSUTCDATETIME() ELSE CalledAt END,
                       StartedAt = CASE WHEN @to = 'IN_CONSULT' THEN COALESCE(StartedAt, SYSUTCDATETIME()) ELSE StartedAt END,
                       CompletedAt = CASE WHEN @to = 'COMPLETED' THEN SYSUTCDATETIME() ELSE CompletedAt END,
                       CancelReason = CASE WHEN @to = 'CANCELLED' THEN @reason ELSE CancelReason END,
                       UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                 WHERE VisitId = @id AND Status = @from", new { to, reason, by, id, from = cur.Status });
            if (n == 0) throw new OpdConflict("Someone else has just changed this visit. Refresh and try again.");
            await Audit(c, null, "Visit", cur.VisitNo, "U", new { status = cur.Status }, new { status = to }, by, reason);
        }
        return await VisitAsync(id);
    }

    // ------------------------------------------------------------------ waiting-hall display

    public async Task<IEnumerable<DepartmentRow>> DisplayDepartmentsAsync()
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<DepartmentRow>(@"SELECT DepartmentId AS Id, Code, Name, Kind, IsActive AS Active
              FROM core.Department WHERE Kind = 'CLINICAL' AND IsActive = 1 ORDER BY Name");
    }

    public async Task<List<DisplayDoctor>> DisplayAsync(int? departmentId, int[]? doctorIds)
    {
        await using var c = await _db.OpenAsync();
        var ids = doctorIds is { Length: > 0 } ? doctorIds : null;
        var rows = await c.QueryAsync<DisplayRow>(@"
            SELECT v.DoctorId, d.FullName AS DoctorName, dep.Name AS DepartmentName, " + string.Format(RoomSql, "v.VisitDate") + @" AS RoomNo,
                   v.TokenNo, v.Status, v.CalledAt, v.StartedAt
              FROM opd.Visit v
              JOIN opd.Doctor d ON d.DoctorId = v.DoctorId
              JOIN core.Department dep ON dep.DepartmentId = v.DepartmentId
             WHERE v.VisitDate = @today AND v.Status <> 'CANCELLED'
               AND (@departmentId IS NULL OR v.DepartmentId = @departmentId)
               AND (@all = 1 OR v.DoctorId IN @idList)",
            new { today = Today, departmentId, all = ids is null ? 1 : 0, idList = ids ?? new[] { 0 } });
        return rows.GroupBy(r => r.DoctorId).Select(g =>
        {
            var first = g.First();
            var inConsult = g.Where(r => r.Status == "IN_CONSULT").OrderByDescending(r => r.StartedAt).FirstOrDefault();
            var called = g.Where(r => r.Status == "CALLED").OrderByDescending(r => r.CalledAt).ToList();
            return new DisplayDoctor
            {
                DoctorId = g.Key, DoctorName = first.DoctorName, DepartmentName = first.DepartmentName, RoomNo = first.RoomNo,
                NowServing = inConsult?.TokenNo ?? called.FirstOrDefault()?.TokenNo,
                Calling = called.Select(r => r.TokenNo).ToList(),
                Next = g.Where(r => r.Status == "WAITING").OrderBy(r => r.TokenNo).Take(5).Select(r => r.TokenNo).ToList(),
                Waiting = g.Count(r => r.Status == "WAITING"),
                LastCalledAt = g.Max(r => r.CalledAt)
            };
        }).OrderBy(x => x.DepartmentName).ThenBy(x => x.DoctorName).ToList();
    }
}
