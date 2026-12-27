using System.Data;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Hr;

public sealed record CycleCreate(string? Name, DateOnly? PeriodFrom, DateOnly? PeriodTo, DateOnly? SelfDue);
public sealed record AppraisalReview(List<int>? Ratings, string? Comments);
public sealed record AppraisalFinal(decimal? FinalRating, string? Recommendation, decimal? IncrementPct, string? Comments);
public sealed record CredTypeEdit(string? Name, int? ValidityMonths, string? StaffCategoryCode, bool? Mandatory, bool? Active);
public sealed record CredentialEdit(int EmployeeId, int TypeId, string? Number, string? IssuedBy, DateOnly? IssuedOn, DateOnly? ExpiresOn, string? Note);
public sealed record SessionCreate(string? Title, int? TypeId, DateOnly? SessionDate, decimal? Hours, string? Trainer, string? Venue, string? Notes, List<int>? EmployeeIds);
public sealed record SessionMark(List<int>? Attended);
public sealed record MovementCreate(int EmployeeId, string? Kind, int? ToDepartmentId, string? ToDesignation, int? ToReportsTo, DateOnly? EffectiveOn, string? Reason);
public sealed record CaseCreate(int? EmployeeId, string? Kind, string? Category, string? Subject, string? Details);
public sealed record CaseUpdate(string? Note, string? Status, string? Action, string? Outcome);

/// <summary>
/// HRMS part 4 — growth (change 102): appraisals, training and credentials, transfers and promotions, discipline and grievances.
/// Separation, no-dues, full and final and the HR dashboard are in HrPeopleService.Exit.cs.
/// hr.people.manage: HR. hr.people.view: see. Employees review themselves, see their credentials and raise grievances;
/// reporting officers review their team.
/// </summary>
public sealed partial class HrPeopleService
{
    private readonly Db _db;
    public HrPeopleService(Db db) { _db = db; }

    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static DateOnly TodayIst => DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330));
    private static ValidationFailed Invalid(string field, string msg) => new(new() { [field] = new[] { msg } });
    private static string Fy(DateOnly d) { var y = d.Month >= 4 ? d.Year : d.Year - 1; return $"{y}-{(y + 1) % 100:D2}"; }
    private static bool Manage(HrCaller w) => w.Can("hr.people.manage");
    private static bool View(HrCaller w) => Manage(w) || w.Can("hr.people.view");
    private static void NeedManage(HrCaller w) { if (!Manage(w)) throw new Forbidden("Only HR can do this"); }
    private static void NeedView(HrCaller w) { if (!View(w)) throw new Forbidden("Only HR can see this"); }
    private const string EmpName = "CONCAT_WS(' ', e.FirstName, e.MiddleName, e.LastName)";
    private const string EmpJoin = @"LEFT JOIN core.Department d ON d.DepartmentId = e.DepartmentId LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = e.DesignationCode";
    private static DateTime Dt(DateOnly d) => d.ToDateTime(TimeOnly.MinValue);

    private static async Task<string> NextAsync(SqlConnection c, SqlTransaction tx, string kind, string prefix)
    {
        var period = Fy(TodayIst);
        var dp = new DynamicParameters();
        dp.Add("@Kind", kind); dp.Add("@Period", period); dp.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
        await c.ExecuteAsync("fx.usp_NextNumber", dp, tx, commandType: CommandType.StoredProcedure);
        return $"{prefix}/{period}/{dp.Get<int>("@Number"):D4}";
    }
    private static Task<int?> MeAsync(SqlConnection c, HrCaller w, IDbTransaction? tx = null) =>
        c.ExecuteScalarAsync<int?>("SELECT u.EmployeeId FROM sec.AppUser u JOIN hr.Employee e ON e.EmployeeId = u.EmployeeId WHERE u.Username = @u AND e.FacilityId = @f", new { u = w.Username, f = w.FacilityId }, tx);
    private sealed class EmpRow { public int Id { get; set; } public int Fac { get; set; } public int? Dep { get; set; } public string? Des { get; set; } public int? Rep { get; set; } public string? Cat { get; set; } public DateTime? Doj { get; set; } public bool Active { get; set; } }
    private static async Task<(int Id, int? Dep, string? Des, int? Rep, string? Cat, DateTime? Doj)> EmpAsync(SqlConnection c, IDbTransaction? tx, int id, int fac, bool active = true)
    {
        var e = await c.QuerySingleOrDefaultAsync<EmpRow>(
            "SELECT EmployeeId AS Id, FacilityId AS Fac, DepartmentId AS Dep, DesignationCode AS Des, ReportsToEmployeeId AS Rep, StaffCategoryCode AS Cat, DateOfJoining AS Doj, IsActive AS Active FROM hr.Employee WHERE EmployeeId = @id", new { id }, tx);
        if (e is null || e.Fac != fac || (active && !e.Active)) throw new NotFound("Employee not found");
        return (e.Id, e.Dep, e.Des, e.Rep, e.Cat, e.Doj);
    }

    public async Task<object> SetupAsync(HrCaller w)
    {
        await using var c = await _db.OpenAsync();
        return new
        {
            can = new { manage = Manage(w), view = View(w), nodues = Manage(w) || w.Can("hr.nodues"), payroll = w.Can("hr.payroll.manage") },
            me = await MeAsync(c, w), today = TodayIst,
            areas = AppraisalAreas,
            departments = await c.QueryAsync("SELECT DepartmentId AS id, Name AS name FROM core.Department WHERE FacilityId = @f AND IsActive = 1 ORDER BY Name", new { f = w.FacilityId }),
            designations = await c.QueryAsync("SELECT Code AS code, Name AS name FROM core.LookupValue WHERE TypeCode = 'DESIGNATION' AND IsActive = 1 ORDER BY SortOrder, Name"),
            credentialTypes = await c.QueryAsync(@"SELECT TypeId AS id, Name AS name, ValidityMonths AS validityMonths, StaffCategoryCode AS staffCategoryCode, Mandatory AS mandatory, IsActive AS active
                FROM hr.CredentialType WHERE FacilityId = @f ORDER BY IsActive DESC, Name", new { f = w.FacilityId })
        };
    }

    public async Task<object> EmployeesAsync(HrCaller w, string? q)
    {
        NeedView(w);
        var t = Clean(q, 60);
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync($@"SELECT TOP 50 e.EmployeeId AS id, e.EmpCode AS code, {EmpName} AS name, d.Name AS department, dg.Name AS designation, e.DepartmentId AS departmentId,
                e.DesignationCode AS designationCode, e.ReportsToEmployeeId AS reportsToId, e.DateOfJoining AS joined
              FROM hr.Employee e {EmpJoin}
             WHERE e.FacilityId = @f AND e.IsActive = 1 AND (@t IS NULL OR e.EmpCode LIKE @t + '%' OR {EmpName} LIKE '%' + @t + '%' OR e.Mobile LIKE @t + '%')
             ORDER BY {EmpName}", new { f = w.FacilityId, t });
    }

    // ================================================================== appraisals

    public static readonly string[] AppraisalAreas = { "Quality of work", "Patient care and service", "Teamwork and communication", "Punctuality and discipline", "Learning and initiative" };

    public async Task<object> CreateCycleAsync(HrCaller w, CycleCreate b)
    {
        NeedManage(w);
        var name = Clean(b.Name, 80) ?? throw Invalid("name", "Name the appraisal (for example Annual appraisal 2026-27)");
        var f = b.PeriodFrom ?? throw Invalid("periodFrom", "From when?"); var t = b.PeriodTo ?? throw Invalid("periodTo", "Up to when?");
        if (t <= f) throw Invalid("periodTo", "The period ends before it starts");
        var due = b.SelfDue ?? TodayIst.AddDays(14);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var id = await c.ExecuteScalarAsync<int>("INSERT hr.AppraisalCycle (FacilityId, Name, PeriodFrom, PeriodTo, SelfDue, CreatedBy) OUTPUT INSERTED.CycleId VALUES (@fac, @name, @f, @t, @due, @u)",
            new { fac = w.FacilityId, name, f = Dt(f), t = Dt(t), due = Dt(due), u = w.Username }, tx);
        // everyone in service through the period's end who joined at least three months before it
        var n = await c.ExecuteAsync(@"INSERT hr.Appraisal (CycleId, EmployeeId, ManagerEmployeeId)
            SELECT @id, e.EmployeeId, e.ReportsToEmployeeId FROM hr.Employee e
             WHERE e.FacilityId = @fac AND e.IsActive = 1 AND (e.DateOfJoining IS NULL OR e.DateOfJoining <= DATEADD(MONTH, -3, @t))",
            new { id, fac = w.FacilityId, t = Dt(t) }, tx);
        await tx.CommitAsync();
        return new { id, employees = n };
    }

    public async Task<object> CyclesAsync(HrCaller w)
    {
        NeedView(w);
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(@"SELECT y.CycleId AS id, y.Name AS name, y.PeriodFrom AS periodFrom, y.PeriodTo AS periodTo, y.SelfDue AS selfDue, y.Status AS status,
                (SELECT COUNT(*) FROM hr.Appraisal a WHERE a.CycleId = y.CycleId) AS total,
                (SELECT COUNT(*) FROM hr.Appraisal a WHERE a.CycleId = y.CycleId AND a.Status = 'SELF') AS selfPending,
                (SELECT COUNT(*) FROM hr.Appraisal a WHERE a.CycleId = y.CycleId AND a.Status = 'MANAGER') AS managerPending,
                (SELECT COUNT(*) FROM hr.Appraisal a WHERE a.CycleId = y.CycleId AND a.Status = 'HR') AS hrPending,
                (SELECT COUNT(*) FROM hr.Appraisal a WHERE a.CycleId = y.CycleId AND a.Status = 'DONE') AS done
              FROM hr.AppraisalCycle y WHERE y.FacilityId = @f ORDER BY y.PeriodTo DESC, y.CycleId DESC", new { f = w.FacilityId });
    }

    private const string AppSql = $@"
        SELECT a.AppraisalId AS id, a.CycleId AS cycleId, y.Name AS cycle, y.Status AS cycleStatus, y.SelfDue AS selfDue, a.EmployeeId AS employeeId, e.EmpCode AS code, {EmpName} AS name,
               d.Name AS department, dg.Name AS designation, e.DateOfJoining AS joined, a.ManagerEmployeeId AS managerId, LTRIM(CONCAT(m.FirstName, ' ', m.LastName)) AS manager,
               a.Status AS status, a.SelfRatings AS selfRatings, a.SelfComments AS selfComments, a.SelfAt AS selfAt, a.MgrRatings AS mgrRatings, a.MgrComments AS mgrComments, a.MgrAt AS mgrAt,
               a.FinalRating AS finalRating, a.Recommendation AS recommendation, a.IncrementPct AS incrementPct, a.HrComments AS hrComments, a.DoneAt AS doneAt
          FROM hr.Appraisal a JOIN hr.AppraisalCycle y ON y.CycleId = a.CycleId JOIN hr.Employee e ON e.EmployeeId = a.EmployeeId {EmpJoin}
          LEFT JOIN hr.Employee m ON m.EmployeeId = a.ManagerEmployeeId";

    /// <summary>mine: my own appraisals; team: those I review as reporting officer; all: HR, one cycle.</summary>
    public async Task<object> AppraisalsAsync(HrCaller w, string? scope, int? cycleId, string? status)
    {
        await using var c = await _db.OpenAsync();
        var me = await MeAsync(c, w);
        if (scope == "all")
        {
            NeedView(w);
            return await c.QueryAsync(AppSql + " WHERE y.FacilityId = @f AND a.CycleId = @cycleId AND (@st IS NULL OR a.Status = @st) ORDER BY d.Name, " + EmpName,
                new { f = w.FacilityId, cycleId, st = Clean(status, 8) });
        }
        if (me is null) throw new Forbidden("Your login is not linked to an employee. Ask HR to link it.");
        if (scope == "team")
            return await c.QueryAsync(AppSql + " WHERE a.ManagerEmployeeId = @me AND y.Status = 'OPEN' ORDER BY CASE a.Status WHEN 'MANAGER' THEN 0 ELSE 1 END, " + EmpName, new { me });
        return await c.QueryAsync(AppSql + " WHERE a.EmployeeId = @me ORDER BY y.PeriodTo DESC", new { me });
    }

    private static string Ratings(List<int>? r)
    {
        if (r is null || r.Count != AppraisalAreas.Length || r.Any(x => x is < 1 or > 5)) throw Invalid("ratings", $"Rate all {AppraisalAreas.Length} areas from 1 to 5");
        return string.Join(",", r);
    }

    private async Task<(int Id, int Emp, int? Mgr, string Status, string CycleStatus)> AppRowAsync(SqlConnection c, SqlTransaction tx, int id, int fac)
    {
        var a = await c.QuerySingleOrDefaultAsync<(int Id, int Emp, int? Mgr, string Status, string Cs, int Fac)>(@"SELECT a.AppraisalId, a.EmployeeId, a.ManagerEmployeeId, a.Status, y.Status, y.FacilityId
              FROM hr.Appraisal a WITH (UPDLOCK) JOIN hr.AppraisalCycle y ON y.CycleId = a.CycleId WHERE a.AppraisalId = @id", new { id }, tx);
        if (a.Id == 0 || a.Fac != fac) throw new NotFound("Appraisal not found");
        if (a.Cs != "OPEN") throw new OpdConflict("This appraisal is closed");
        return (a.Id, a.Emp, a.Mgr, a.Status, a.Cs);
    }

    public async Task SelfReviewAsync(HrCaller w, int id, AppraisalReview b)
    {
        var r = Ratings(b.Ratings);
        var com = Clean(b.Comments, 1000) ?? throw Invalid("comments", "Write about your work this year: what went well, what you want to learn");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var a = await AppRowAsync(c, tx, id, w.FacilityId);
        if (await MeAsync(c, w, tx) != a.Emp) throw new Forbidden("This is not your appraisal");
        if (a.Status != "SELF") throw new OpdConflict("Your self review is already sent");
        await c.ExecuteAsync("UPDATE hr.Appraisal SET SelfRatings = @r, SelfComments = @com, SelfAt = SYSUTCDATETIME(), Status = CASE WHEN ManagerEmployeeId IS NULL THEN 'HR' ELSE 'MANAGER' END WHERE AppraisalId = @id",
            new { id, r, com }, tx);
        await tx.CommitAsync();
    }

    public async Task ManagerReviewAsync(HrCaller w, int id, AppraisalReview b)
    {
        var r = Ratings(b.Ratings);
        var com = Clean(b.Comments, 1000) ?? throw Invalid("comments", "Write your assessment");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var a = await AppRowAsync(c, tx, id, w.FacilityId);
        var me = await MeAsync(c, w, tx);
        if (me is null || me != a.Mgr) throw new Forbidden("Only the reporting officer reviews this appraisal");
        if (a.Status is not ("MANAGER" or "SELF")) throw new OpdConflict("The review is already with HR");
        await c.ExecuteAsync("UPDATE hr.Appraisal SET MgrRatings = @r, MgrComments = @com, MgrAt = SYSUTCDATETIME(), MgrBy = @u, Status = 'HR' WHERE AppraisalId = @id", new { id, r, com, u = w.Username }, tx);
        await tx.CommitAsync();
    }

    private static readonly string[] Recs = { "NONE", "INCREMENT", "PROMOTION", "PIP" };
    public async Task FinalAsync(HrCaller w, int id, AppraisalFinal b)
    {
        NeedManage(w);
        if (b.FinalRating is not { } fr || fr < 1 || fr > 5) throw Invalid("finalRating", "Give the final rating, 1 to 5");
        var rec = (Clean(b.Recommendation, 10) ?? "NONE").ToUpperInvariant();
        if (!Recs.Contains(rec)) throw Invalid("recommendation", "Choose the recommendation");
        if (rec == "INCREMENT" && b.IncrementPct is not (> 0 and <= 100)) throw Invalid("incrementPct", "Enter the increment %");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var a = await AppRowAsync(c, tx, id, w.FacilityId);
        if (a.Status == "DONE") throw new OpdConflict("This appraisal is already finalised");
        await c.ExecuteAsync(@"UPDATE hr.Appraisal SET FinalRating = @fr, Recommendation = @rec, IncrementPct = @inc, HrComments = @com, DoneAt = SYSUTCDATETIME(), DoneBy = @u, Status = 'DONE' WHERE AppraisalId = @id",
            new { id, fr, rec, inc = rec == "INCREMENT" ? b.IncrementPct : null, com = Clean(b.Comments, 1000), u = w.Username }, tx);
        await tx.CommitAsync();
    }

    public async Task CloseCycleAsync(HrCaller w, int id)
    {
        NeedManage(w);
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteAsync("UPDATE hr.AppraisalCycle SET Status = 'CLOSED', ClosedAt = SYSUTCDATETIME(), ClosedBy = @u WHERE CycleId = @id AND FacilityId = @f AND Status = 'OPEN'", new { id, f = w.FacilityId, u = w.Username }) == 0)
            throw new OpdConflict("The appraisal is not open");
    }

    // ================================================================== credentials and training

    public async Task<object> SaveCredTypeAsync(HrCaller w, int? id, CredTypeEdit b)
    {
        NeedManage(w);
        var name = Clean(b.Name, 100) ?? throw Invalid("name", "Name the licence, registration or certificate");
        if (b.ValidityMonths is < 1 or > 240) throw Invalid("validityMonths", "Valid for 1 to 240 months, or leave empty if it does not expire");
        await using var c = await _db.OpenAsync();
        var p = new { f = w.FacilityId, id, name, months = b.ValidityMonths, cat = Clean(b.StaffCategoryCode, 20), mand = b.Mandatory ?? false, act = b.Active ?? true, u = w.Username };
        if (id is not null)
        {
            if (await c.ExecuteAsync("UPDATE hr.CredentialType SET Name = @name, ValidityMonths = @months, StaffCategoryCode = @cat, Mandatory = @mand, IsActive = @act WHERE TypeId = @id AND FacilityId = @f", p) == 0)
                throw new NotFound("Not found");
            return new { id };
        }
        return new { id = await c.ExecuteScalarAsync<int>("INSERT hr.CredentialType (FacilityId, Name, ValidityMonths, StaffCategoryCode, Mandatory, IsActive, CreatedBy) OUTPUT INSERTED.TypeId VALUES (@f, @name, @months, @cat, @mand, @act, @u)", p) };
    }

    /// <summary>Credentials: expiring (in 60 days, or past), missing (mandatory for the staff category and not held), all, or one employee's; mine for the employee.</summary>
    public async Task<object> CredentialsAsync(HrCaller w, string? show, int? employeeId)
    {
        await using var c = await _db.OpenAsync();
        var me = await MeAsync(c, w);
        if (show == "mine") { employeeId = me ?? throw new Forbidden("Your login is not linked to an employee. Ask HR to link it."); show = "employee"; }
        else NeedView(w);
        var today = Dt(TodayIst);
        if (show == "missing")
            return await c.QueryAsync($@"SELECT e.EmployeeId AS employeeId, e.EmpCode AS code, {EmpName} AS name, d.Name AS department, dg.Name AS designation, t.TypeId AS typeId, t.Name AS credential,
                    (SELECT MAX(x.ExpiresOn) FROM hr.Credential x WHERE x.EmployeeId = e.EmployeeId AND x.TypeId = t.TypeId) AS lastExpired
                  FROM hr.Employee e {EmpJoin} JOIN hr.CredentialType t ON t.FacilityId = e.FacilityId AND t.IsActive = 1 AND t.Mandatory = 1 AND t.StaffCategoryCode = e.StaffCategoryCode
                 WHERE e.FacilityId = @f AND e.IsActive = 1
                   AND NOT EXISTS (SELECT 1 FROM hr.Credential x WHERE x.EmployeeId = e.EmployeeId AND x.TypeId = t.TypeId AND (x.ExpiresOn IS NULL OR x.ExpiresOn >= @today))
                 ORDER BY t.Name, {EmpName}", new { f = w.FacilityId, today });
        var sql = $@"SELECT cr.CredentialId AS id, cr.EmployeeId AS employeeId, e.EmpCode AS code, {EmpName} AS name, d.Name AS department, dg.Name AS designation, t.Name AS credential, cr.TypeId AS typeId,
                cr.Number AS number, cr.IssuedBy AS issuedBy, cr.IssuedOn AS issuedOn, cr.ExpiresOn AS expiresOn, cr.Note AS note, DATEDIFF(DAY, @today, cr.ExpiresOn) AS daysLeft,
                CASE WHEN EXISTS (SELECT 1 FROM hr.Credential n WHERE n.EmployeeId = cr.EmployeeId AND n.TypeId = cr.TypeId AND n.IssuedOn > cr.IssuedOn) THEN 1 ELSE 0 END AS renewed
              FROM hr.Credential cr JOIN hr.Employee e ON e.EmployeeId = cr.EmployeeId JOIN hr.CredentialType t ON t.TypeId = cr.TypeId {EmpJoin}
             WHERE e.FacilityId = @f";
        if (show == "employee")
            return await c.QueryAsync(sql + " AND cr.EmployeeId = @employeeId ORDER BY t.Name, cr.IssuedOn DESC", new { f = w.FacilityId, today, employeeId });
        if (show == "all")
            return await c.QueryAsync(sql + " AND e.IsActive = 1 ORDER BY t.Name, " + EmpName, new { f = w.FacilityId, today });
        return await c.QueryAsync(sql + @" AND e.IsActive = 1 AND cr.ExpiresOn <= DATEADD(DAY, 60, @today)
               AND NOT EXISTS (SELECT 1 FROM hr.Credential n WHERE n.EmployeeId = cr.EmployeeId AND n.TypeId = cr.TypeId AND n.IssuedOn > cr.IssuedOn)
             ORDER BY cr.ExpiresOn", new { f = w.FacilityId, today });
    }

    public async Task<object> AddCredentialAsync(HrCaller w, CredentialEdit b)
    {
        NeedManage(w);
        var issued = b.IssuedOn ?? throw Invalid("issuedOn", "When was it issued?");
        if (issued > TodayIst) throw Invalid("issuedOn", "The date is in the future");
        await using var c = await _db.OpenAsync();
        await EmpAsync(c, null, b.EmployeeId, w.FacilityId);
        var months = await c.QuerySingleOrDefaultAsync<(int Id, int Fac, int? Months)>("SELECT TypeId, FacilityId, CAST(ValidityMonths AS int) FROM hr.CredentialType WHERE TypeId = @id", new { id = b.TypeId });
        if (months.Id == 0 || months.Fac != w.FacilityId) throw Invalid("typeId", "Choose the licence or certificate");
        var exp = b.ExpiresOn ?? (months.Months is { } m ? issued.AddMonths(m) : null);
        if (exp is { } x && x <= issued) throw Invalid("expiresOn", "It expires before it was issued");
        var id = await c.ExecuteScalarAsync<int>(@"INSERT hr.Credential (EmployeeId, TypeId, Number, IssuedBy, IssuedOn, ExpiresOn, Note, CreatedBy) OUTPUT INSERTED.CredentialId
            VALUES (@e, @t, @no, @by, @iss, @exp, @note, @u)", new { e = b.EmployeeId, t = b.TypeId, no = Clean(b.Number, 60), by = Clean(b.IssuedBy, 100), iss = Dt(issued), exp = exp is { } y ? Dt(y) : (DateTime?)null, note = Clean(b.Note, 200), u = w.Username });
        return new { id, expiresOn = exp };
    }

    public async Task<object> SessionsAsync(HrCaller w)
    {
        NeedView(w);
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(@"SELECT s.SessionId AS id, s.Title AS title, s.SessionDate AS date, s.Hours AS hours, s.Trainer AS trainer, s.Venue AS venue, s.Notes AS notes, t.Name AS credential,
                (SELECT COUNT(*) FROM hr.TrainingAttendee a WHERE a.SessionId = s.SessionId) AS invited, (SELECT COUNT(*) FROM hr.TrainingAttendee a WHERE a.SessionId = s.SessionId AND a.Attended = 1) AS attended
              FROM hr.TrainingSession s LEFT JOIN hr.CredentialType t ON t.TypeId = s.TypeId WHERE s.FacilityId = @f ORDER BY s.SessionDate DESC, s.SessionId DESC", new { f = w.FacilityId });
    }

    public async Task<object> SessionAsync(HrCaller w, int id)
    {
        NeedView(w);
        await using var c = await _db.OpenAsync();
        dynamic? s = await c.QuerySingleOrDefaultAsync(@"SELECT s.SessionId AS id, s.Title AS title, s.SessionDate AS date, s.Hours AS hours, s.Trainer AS trainer, s.Venue AS venue, s.Notes AS notes, s.TypeId AS typeId, t.Name AS credential
              FROM hr.TrainingSession s LEFT JOIN hr.CredentialType t ON t.TypeId = s.TypeId WHERE s.SessionId = @id AND s.FacilityId = @f", new { id, f = w.FacilityId });
        if (s == null) throw new NotFound("Training not found");
        var people = await c.QueryAsync($@"SELECT e.EmployeeId AS id, e.EmpCode AS code, {EmpName} AS name, d.Name AS department, dg.Name AS designation, a.Attended AS attended
              FROM hr.TrainingAttendee a JOIN hr.Employee e ON e.EmployeeId = a.EmployeeId {EmpJoin} WHERE a.SessionId = @id ORDER BY {EmpName}", new { id });
        return new { session = s, people };
    }

    public async Task<object> CreateSessionAsync(HrCaller w, SessionCreate b)
    {
        NeedManage(w);
        var title = Clean(b.Title, 150) ?? throw Invalid("title", "Name the training");
        var d = b.SessionDate ?? throw Invalid("sessionDate", "When is it?");
        if (b.Hours is not (> 0 and <= 100)) throw Invalid("hours", "How many hours?");
        var ids = (b.EmployeeIds ?? new()).Distinct().ToArray();
        if (ids.Length == 0) throw Invalid("employeeIds", "Add the employees to be trained");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        if (b.TypeId is { } tid && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.CredentialType WHERE TypeId = @tid AND FacilityId = @f", new { tid, f = w.FacilityId }, tx) == 0) throw Invalid("typeId", "Choose the certificate");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Employee WHERE EmployeeId IN @ids AND FacilityId = @f AND IsActive = 1", new { ids, f = w.FacilityId }, tx) != ids.Length) throw Invalid("employeeIds", "One of the employees was not found");
        var id = await c.ExecuteScalarAsync<int>(@"INSERT hr.TrainingSession (FacilityId, Title, TypeId, SessionDate, Hours, Trainer, Venue, Notes, CreatedBy) OUTPUT INSERTED.SessionId
            VALUES (@f, @title, @tid, @d, @h, @tr, @v, @n, @u)", new { f = w.FacilityId, title, tid = b.TypeId, d = Dt(d), h = b.Hours, tr = Clean(b.Trainer, 100), v = Clean(b.Venue, 100), n = Clean(b.Notes, 300), u = w.Username }, tx);
        await c.ExecuteAsync("INSERT hr.TrainingAttendee (SessionId, EmployeeId) VALUES (@id, @e)", ids.Select(e => new { id, e }), tx);
        await tx.CommitAsync();
        return new { id };
    }

    /// <summary>Marks who attended. When the training gives a certificate, each one who attended gets it from the training date.</summary>
    public async Task<object> MarkSessionAsync(HrCaller w, int id, SessionMark b)
    {
        NeedManage(w);
        var att = (b.Attended ?? new()).Distinct().ToHashSet();
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var s = await c.QuerySingleOrDefaultAsync<(int Id, int Fac, int? Type, DateTime Date, string Title, int? Months)>(@"SELECT s.SessionId, s.FacilityId, s.TypeId, s.SessionDate, s.Title, CAST(t.ValidityMonths AS int)
              FROM hr.TrainingSession s LEFT JOIN hr.CredentialType t ON t.TypeId = s.TypeId WHERE s.SessionId = @id", new { id }, tx);
        if (s.Id == 0 || s.Fac != w.FacilityId) throw new NotFound("Training not found");
        if (DateOnly.FromDateTime(s.Date) > TodayIst) throw new OpdConflict("The training has not happened yet");
        var people = (await c.QueryAsync<int>("SELECT EmployeeId FROM hr.TrainingAttendee WHERE SessionId = @id", new { id }, tx)).ToHashSet();
        if (att.Any(x => !people.Contains(x))) throw Invalid("attended", "One of them was not on the list");
        await c.ExecuteAsync("UPDATE hr.TrainingAttendee SET Attended = CASE WHEN EmployeeId IN (SELECT value FROM OPENJSON(@j)) THEN 1 ELSE 0 END WHERE SessionId = @id",
            new { id, j = System.Text.Json.JsonSerializer.Serialize(att) }, tx);
        var given = 0;
        if (s.Type is { } tid)
        {
            await c.ExecuteAsync("DELETE hr.Credential WHERE SessionId = @id AND EmployeeId NOT IN (SELECT value FROM OPENJSON(@j))", new { id, j = System.Text.Json.JsonSerializer.Serialize(att) }, tx);
            given = await c.ExecuteAsync(@"INSERT hr.Credential (EmployeeId, TypeId, IssuedBy, IssuedOn, ExpiresOn, SessionId, Note, CreatedBy)
                SELECT a.EmployeeId, @tid, N'In-house training', @d, CASE WHEN @m IS NULL THEN NULL ELSE DATEADD(MONTH, @m, @d) END, @id, LEFT(@title, 200), @u
                  FROM hr.TrainingAttendee a WHERE a.SessionId = @id AND a.Attended = 1 AND NOT EXISTS (SELECT 1 FROM hr.Credential x WHERE x.SessionId = @id AND x.EmployeeId = a.EmployeeId)",
                new { id, tid, d = s.Date, m = s.Months, title = s.Title, u = w.Username }, tx);
        }
        await tx.CommitAsync();
        return new { attended = att.Count, credentialsGiven = given };
    }

    // ================================================================== transfers and promotions

    /// <summary>Puts into effect every movement whose date has come.</summary>
    private static async Task<int> ApplyDueAsync(SqlConnection c, SqlTransaction tx, int fac, string by)
    {
        var due = (await c.QueryAsync<(int Id, int Emp, int? Dep, string? Des, int? Rep)>(@"SELECT MovementId, EmployeeId, ToDepartmentId, ToDesignation, ToReportsTo FROM hr.Movement WITH (UPDLOCK)
              WHERE FacilityId = @fac AND Status = 'PENDING' AND EffectiveOn <= @today ORDER BY EffectiveOn, MovementId", new { fac, today = Dt(TodayIst) }, tx)).ToList();
        foreach (var m in due)
            await c.ExecuteAsync(@"UPDATE hr.Employee SET DepartmentId = ISNULL(@Dep, DepartmentId), DesignationCode = ISNULL(@Des, DesignationCode), ReportsToEmployeeId = ISNULL(@Rep, ReportsToEmployeeId),
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE EmployeeId = @Emp;
                UPDATE hr.Movement SET Status = 'APPLIED', AppliedAt = SYSUTCDATETIME() WHERE MovementId = @Id;", new { m.Id, m.Emp, m.Dep, m.Des, m.Rep, by }, tx);
        return due.Count;
    }

    public async Task<object> MovementsAsync(HrCaller w, int? employeeId)
    {
        NeedView(w);
        await using var c = await _db.OpenAsync();
        await using (var tx = (SqlTransaction)await c.BeginTransactionAsync()) { await ApplyDueAsync(c, tx, w.FacilityId, w.Username); await tx.CommitAsync(); }
        return await c.QueryAsync($@"SELECT mv.MovementId AS id, mv.MovementNo AS movementNo, mv.Kind AS kind, mv.EmployeeId AS employeeId, e.EmpCode AS code, {EmpName} AS name,
                fd.Name AS fromDepartment, td.Name AS toDepartment, fg.Name AS fromDesignation, tg.Name AS toDesignation, LTRIM(CONCAT(r.FirstName, ' ', r.LastName)) AS toReportsTo,
                mv.EffectiveOn AS effectiveOn, mv.Reason AS reason, mv.Status AS status, mv.AppliedAt AS appliedAt, mv.CreatedAt AS createdAt, ISNULL(u.DisplayName, mv.CreatedBy) AS createdBy,
                d.Name AS department, dg.Name AS designation
              FROM hr.Movement mv JOIN hr.Employee e ON e.EmployeeId = mv.EmployeeId {EmpJoin}
              LEFT JOIN core.Department fd ON fd.DepartmentId = mv.FromDepartmentId LEFT JOIN core.Department td ON td.DepartmentId = mv.ToDepartmentId
              LEFT JOIN core.LookupValue fg ON fg.TypeCode = 'DESIGNATION' AND fg.Code = mv.FromDesignation LEFT JOIN core.LookupValue tg ON tg.TypeCode = 'DESIGNATION' AND tg.Code = mv.ToDesignation
              LEFT JOIN hr.Employee r ON r.EmployeeId = mv.ToReportsTo LEFT JOIN sec.AppUser u ON u.Username = mv.CreatedBy
             WHERE mv.FacilityId = @f AND (@emp IS NULL OR mv.EmployeeId = @emp) ORDER BY mv.EffectiveOn DESC, mv.MovementId DESC", new { f = w.FacilityId, emp = employeeId });
    }

    public async Task<object> CreateMovementAsync(HrCaller w, MovementCreate b)
    {
        NeedManage(w);
        var kind = (Clean(b.Kind, 13) ?? "").ToUpperInvariant();
        if (kind is not ("TRANSFER" or "PROMOTION" or "REDESIGNATION")) throw Invalid("kind", "Transfer, promotion or change of designation?");
        var eff = b.EffectiveOn ?? throw Invalid("effectiveOn", "From which date?");
        var reason = Clean(b.Reason, 300) ?? throw Invalid("reason", "Write the reason (order no., appraisal, request …)");
        var des = Clean(b.ToDesignation, 20);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var e = await EmpAsync(c, tx, b.EmployeeId, w.FacilityId);
        if (kind == "TRANSFER" && (b.ToDepartmentId is null || b.ToDepartmentId == e.Dep)) throw Invalid("toDepartmentId", "Choose the new department");
        if (kind != "TRANSFER" && (des is null || des == e.Des)) throw Invalid("toDesignation", "Choose the new designation");
        if (b.ToDepartmentId is { } nd && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE DepartmentId = @nd AND FacilityId = @f AND IsActive = 1", new { nd, f = w.FacilityId }, tx) == 0)
            throw Invalid("toDepartmentId", "Choose the new department");
        if (des is not null && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = 'DESIGNATION' AND Code = @des", new { des }, tx) == 0) throw Invalid("toDesignation", "Choose the designation");
        if (b.ToReportsTo is { } rt && (rt == e.Id || await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Employee WHERE EmployeeId = @rt AND FacilityId = @f AND IsActive = 1", new { rt, f = w.FacilityId }, tx) == 0))
            throw Invalid("toReportsTo", "Choose who the employee will report to");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Movement WHERE EmployeeId = @id AND Status = 'PENDING'", new { id = e.Id }, tx) > 0)
            throw new OpdConflict("A movement for this employee is already waiting for its date");
        var no = await NextAsync(c, tx, "HRMOVE", "MV");
        var id = await c.ExecuteScalarAsync<int>(@"INSERT hr.Movement (MovementNo, FacilityId, EmployeeId, Kind, FromDepartmentId, ToDepartmentId, FromDesignation, ToDesignation, ToReportsTo, EffectiveOn, Reason, CreatedBy)
            OUTPUT INSERTED.MovementId VALUES (@no, @f, @e, @kind, @fd, @td, @fg, @tg, @rt, @eff, @reason, @u)",
            new { no, f = w.FacilityId, e = e.Id, kind, fd = e.Dep, td = b.ToDepartmentId ?? e.Dep, fg = e.Des, tg = des ?? e.Des, rt = b.ToReportsTo, eff = Dt(eff), reason, u = w.Username }, tx);
        var applied = await ApplyDueAsync(c, tx, w.FacilityId, w.Username) > 0 && eff <= TodayIst;
        await tx.CommitAsync();
        return new { id, movementNo = no, applied };
    }

    public async Task CancelMovementAsync(HrCaller w, int id)
    {
        NeedManage(w);
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteAsync("UPDATE hr.Movement SET Status = 'CANCELLED' WHERE MovementId = @id AND FacilityId = @f AND Status = 'PENDING'", new { id, f = w.FacilityId }) == 0)
            throw new OpdConflict("Only a movement waiting for its date can be cancelled");
    }

    // ================================================================== discipline and grievances

    private static readonly Dictionary<string, string[]> CaseCats = new()
    {
        ["GRIEVANCE"] = new[] { "PAY", "LEAVE", "WORKLOAD", "MANAGER", "COLLEAGUE", "HARASSMENT", "FACILITIES", "SAFETY", "OTHER" },
        ["DISCIPLINE"] = new[] { "ABSENCE", "LATE", "CONDUCT", "NEGLIGENCE", "POLICY", "PATIENT", "OTHER" }
    };
    private static readonly string[] CaseActions = { "NONE", "RESOLVED", "COUNSELLED", "VERBAL_WARNING", "WRITTEN_WARNING", "SHOW_CAUSE", "SUSPENSION", "TERMINATION" };
    private const string CaseSql = $@"
        SELECT k.CaseId AS id, k.CaseNo AS caseNo, k.Kind AS kind, k.Category AS category, k.Subject AS subject, k.Details AS details, k.Status AS status, k.Action AS action, k.Outcome AS outcome,
               k.EmployeeId AS employeeId, e.EmpCode AS code, {EmpName} AS name, d.Name AS department, dg.Name AS designation, k.RaisedAt AS raisedAt, ISNULL(u.DisplayName, k.RaisedBy) AS raisedBy,
               k.ClosedAt AS closedAt, ISNULL(uc.DisplayName, k.ClosedBy) AS closedBy
          FROM hr.[Case] k JOIN hr.Employee e ON e.EmployeeId = k.EmployeeId {EmpJoin}
          LEFT JOIN sec.AppUser u ON u.Username = k.RaisedBy LEFT JOIN sec.AppUser uc ON uc.Username = k.ClosedBy";

    /// <summary>HR sees every case; an employee sees the grievances they raised and the outcome of cases about them once closed.</summary>
    public async Task<object> CasesAsync(HrCaller w, string? scope, string? kind, string? status)
    {
        await using var c = await _db.OpenAsync();
        if (scope == "all")
        {
            NeedView(w);
            return await c.QueryAsync(CaseSql + " WHERE k.FacilityId = @f AND (@kind IS NULL OR k.Kind = @kind) AND (@st IS NULL OR k.Status = @st) ORDER BY CASE k.Status WHEN 'CLOSED' THEN 1 ELSE 0 END, k.CaseId DESC",
                new { f = w.FacilityId, kind = Clean(kind, 10)?.ToUpperInvariant(), st = Clean(status, 6)?.ToUpperInvariant() });
        }
        var me = await MeAsync(c, w) ?? throw new Forbidden("Your login is not linked to an employee. Ask HR to link it.");
        return await c.QueryAsync(CaseSql + " WHERE k.EmployeeId = @me AND (k.Kind = 'GRIEVANCE' OR k.Status = 'CLOSED') ORDER BY k.CaseId DESC", new { me });
    }

    public async Task<object> CaseOneAsync(HrCaller w, int id)
    {
        await using var c = await _db.OpenAsync();
        dynamic? k = await c.QuerySingleOrDefaultAsync(CaseSql + " WHERE k.CaseId = @id AND k.FacilityId = @f", new { id, f = w.FacilityId });
        if (k == null) throw new NotFound("Case not found");
        if (!View(w))
        {
            var me = await MeAsync(c, w);
            if (me != (int)k.employeeId || ((string)k.kind != "GRIEVANCE" && (string)k.status != "CLOSED")) throw new Forbidden("You cannot see this case");
        }
        var notes = View(w) ? await c.QueryAsync("SELECT n.Note AS note, n.At AS at, ISNULL(u.DisplayName, n.[By]) AS [by] FROM hr.CaseNote n LEFT JOIN sec.AppUser u ON u.Username = n.[By] WHERE n.CaseId = @id ORDER BY n.NoteId", new { id })
            : Enumerable.Empty<object>();
        return new { @case = k, notes };
    }

    public async Task<object> RaiseCaseAsync(HrCaller w, CaseCreate b)
    {
        var kind = (Clean(b.Kind, 10) ?? "GRIEVANCE").ToUpperInvariant();
        if (!CaseCats.TryGetValue(kind, out var cats)) throw Invalid("kind", "Grievance or disciplinary case?");
        var cat = (Clean(b.Category, 12) ?? "OTHER").ToUpperInvariant();
        if (!cats.Contains(cat)) throw Invalid("category", "Choose what it is about");
        var subject = Clean(b.Subject, 150) ?? throw Invalid("subject", "Give it a subject");
        var details = Clean(b.Details, 2000) ?? throw Invalid("details", "Write what happened");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var me = await MeAsync(c, w, tx);
        int emp;
        if (kind == "DISCIPLINE") { NeedManage(w); emp = b.EmployeeId ?? throw Invalid("employeeId", "Choose the employee"); }
        else if (b.EmployeeId is { } eid && eid != me) { NeedManage(w); emp = eid; }
        else emp = me ?? throw new Forbidden("Your login is not linked to an employee. Ask HR to link it.");
        await EmpAsync(c, tx, emp, w.FacilityId);
        var no = await NextAsync(c, tx, "HRCASE", "CS");
        var id = await c.ExecuteScalarAsync<int>(@"INSERT hr.[Case] (CaseNo, FacilityId, EmployeeId, Kind, Category, Subject, Details, RaisedBy) OUTPUT INSERTED.CaseId
            VALUES (@no, @f, @emp, @kind, @cat, @subject, @details, @u)", new { no, f = w.FacilityId, emp, kind, cat, subject, details, u = w.Username }, tx);
        await tx.CommitAsync();
        return new { id, caseNo = no };
    }

    public async Task UpdateCaseAsync(HrCaller w, int id, CaseUpdate b)
    {
        NeedManage(w);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var k = await c.QuerySingleOrDefaultAsync<(int Id, int Fac, string Status)>("SELECT CaseId, FacilityId, Status FROM hr.[Case] WITH (UPDLOCK) WHERE CaseId = @id", new { id }, tx);
        if (k.Id == 0 || k.Fac != w.FacilityId) throw new NotFound("Case not found");
        if (k.Status == "CLOSED") throw new OpdConflict("The case is closed");
        var st = (Clean(b.Status, 6) ?? k.Status).ToUpperInvariant();
        if (st is not ("OPEN" or "REVIEW" or "CLOSED")) throw Invalid("status", "Choose the status");
        var note = Clean(b.Note, 1000);
        if (st == "CLOSED")
        {
            var act = (Clean(b.Action, 16) ?? "").ToUpperInvariant();
            if (!CaseActions.Contains(act)) throw Invalid("action", "Choose the action taken");
            var outcome = Clean(b.Outcome, 1000) ?? throw Invalid("outcome", "Write the outcome");
            await c.ExecuteAsync("UPDATE hr.[Case] SET Status = 'CLOSED', Action = @act, Outcome = @outcome, ClosedAt = SYSUTCDATETIME(), ClosedBy = @u WHERE CaseId = @id", new { id, act, outcome, u = w.Username }, tx);
        }
        else
        {
            if (note is null && st == k.Status) throw Invalid("note", "Write the note");
            await c.ExecuteAsync("UPDATE hr.[Case] SET Status = @st WHERE CaseId = @id", new { id, st }, tx);
        }
        if (note is not null) await c.ExecuteAsync("INSERT hr.CaseNote (CaseId, Note, [By]) VALUES (@id, @note, @u)", new { id, note, u = w.Username }, tx);
        await tx.CommitAsync();
    }
}
