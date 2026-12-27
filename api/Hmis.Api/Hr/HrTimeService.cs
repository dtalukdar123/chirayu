using System.Data;
using System.Globalization;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Hr;

public sealed record TimeSettingEdit(int? WeeklyOff, int? DefaultShiftId, int? ProbationMonths, int? PresentPct, int? HalfPct, int? NoticeDays = null);
public sealed record ShiftEdit(string? Name, string? Start, string? End, int? BreakMinutes, int? GraceMinutes, string? Color, bool? Active);
public sealed record HolidayEdit(DateOnly? Date, string? Name, string? Kind);
public sealed record LeaveTypeEdit(string? Code, string? Name, decimal? DaysPerYear, string? Accrual, decimal? CarryForwardMax, decimal? MaxAtOnce, int? NoticeDays,
    bool? HalfDay, bool? Paid, bool? NeedsBalance, bool? CountsOffDays, string? GenderCode, int? SortOrder, bool? Active);
public sealed record InductionItemEdit(string? Name, string? Owner, int? DueDays, string? StaffCategoryCode, int? SortOrder, bool? Active);
public sealed record InductionTick(int EmployeeId, int ItemId, bool Done, string? Note);
public sealed record ProbationDecision(int EmployeeId, string? Decision, int? Months, int? Rating, string? Remarks, DateOnly? EffectiveOn);

/// <summary>
/// HRMS part 2 — onboarding and time (change 100).
/// Induction checklist for new joiners; probation and confirmation; shifts and duty rosters (HrTimeService.Roster.cs);
/// biometric punches and daily attendance (HrTimeService.Roster.cs); holidays, leave types, balances and leave
/// applications with approval by the reporting officer (HrTimeService.Leave.cs).
/// hr.time.manage: HR time office, everything. hr.roster: the duty roster of one's own department. hr.time.view: see everyone.
/// Every employee whose login is linked to the employee record applies for leave and sees their own attendance.
/// </summary>
public sealed partial class HrTimeService
{
    private readonly Db _db;
    public HrTimeService(Db db) { _db = db; }

    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static DateOnly TodayIst => DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330));
    private static ValidationFailed Invalid(string field, string msg) => new(new() { [field] = new[] { msg } });
    private static string Fy(DateOnly d) { var y = d.Month >= 4 ? d.Year : d.Year - 1; return $"{y}-{(y + 1) % 100:D2}"; }
    private static bool Manage(HrCaller w) => w.Can("hr.time.manage");
    private static bool ViewAll(HrCaller w) => Manage(w) || w.Can("hr.time.view");
    private static void NeedManage(HrCaller w) { if (!Manage(w)) throw new Forbidden("Only the HR time office can do this"); }

    private static async Task<string> NextAsync(SqlConnection c, SqlTransaction tx, string kind, string prefix)
    {
        var period = Fy(TodayIst);
        var dp = new DynamicParameters();
        dp.Add("@Kind", kind); dp.Add("@Period", period); dp.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
        await c.ExecuteAsync("fx.usp_NextNumber", dp, tx, commandType: CommandType.StoredProcedure);
        return $"{prefix}/{period}/{dp.Get<int>("@Number"):D4}";
    }

    internal sealed class Me { public int Id { get; set; } public string Name { get; set; } = ""; public string EmpCode { get; set; } = ""; public int? DepartmentId { get; set; } public string? Department { get; set; } }
    private static Task<Me?> MeAsync(SqlConnection c, HrCaller w, IDbTransaction? tx = null) =>
        c.QuerySingleOrDefaultAsync<Me>(@"SELECT e.EmployeeId AS Id, CONCAT_WS(' ', e.FirstName, e.MiddleName, e.LastName) AS Name, e.EmpCode, e.DepartmentId, d.Name AS Department
              FROM sec.AppUser u JOIN hr.Employee e ON e.EmployeeId = u.EmployeeId LEFT JOIN core.Department d ON d.DepartmentId = e.DepartmentId
             WHERE u.Username = @u AND e.FacilityId = @f", new { u = w.Username, f = w.FacilityId }, tx);

    internal sealed class Setting { public int WeeklyOff { get; set; } public int? DefaultShiftId { get; set; } public int ProbationMonths { get; set; } public int PresentPct { get; set; } public int HalfPct { get; set; } public int NoticeDays { get; set; } = 30; }
    private static async Task<Setting> SettingAsync(SqlConnection c, int fac, IDbTransaction? tx = null)
    {
        var s = await c.QuerySingleOrDefaultAsync<Setting>("SELECT WeeklyOff, DefaultShiftId, ProbationMonths, PresentPct, HalfPct, NoticeDays FROM hr.TimeSetting WHERE FacilityId = @fac", new { fac }, tx);
        return s ?? new Setting { WeeklyOff = 7, ProbationMonths = 6, PresentPct = 75, HalfPct = 40 };
    }

    private const string EmpName = "CONCAT_WS(' ', e.FirstName, e.MiddleName, e.LastName)";

    // ================================================================== set-up

    public async Task<object> SetupAsync(HrCaller w, int? year)
    {
        await using var c = await _db.OpenAsync();
        var y = year ?? TodayIst.Year;
        var me = await MeAsync(c, w);
        return new
        {
            can = new { manage = Manage(w), view = ViewAll(w), roster = Manage(w) || w.Can("hr.roster") },
            me, year = y, today = TodayIst,
            settings = await SettingAsync(c, w.FacilityId),
            shifts = await c.QueryAsync(@"SELECT ShiftId AS id, Code AS code, Name AS name, CONVERT(char(5), StartTime, 108) AS start, CONVERT(char(5), EndTime, 108) AS [end],
                    BreakMinutes AS breakMinutes, GraceMinutes AS graceMinutes, Color AS color, IsActive AS active FROM hr.Shift WHERE FacilityId = @f ORDER BY IsActive DESC, StartTime, Code", new { f = w.FacilityId }),
            holidays = await c.QueryAsync(@"SELECT HolidayId AS id, HolidayDate AS date, Name AS name, Kind AS kind FROM hr.Holiday WHERE FacilityId = @f AND YEAR(HolidayDate) = @y ORDER BY HolidayDate", new { f = w.FacilityId, y }),
            leaveTypes = await c.QueryAsync(@"SELECT LeaveTypeId AS id, Code AS code, Name AS name, DaysPerYear AS daysPerYear, Accrual AS accrual, CarryForwardMax AS carryForwardMax, MaxAtOnce AS maxAtOnce,
                    NoticeDays AS noticeDays, HalfDay AS halfDay, Paid AS paid, NeedsBalance AS needsBalance, CountsOffDays AS countsOffDays, GenderCode AS genderCode, SortOrder AS sortOrder, IsActive AS active
                 FROM hr.LeaveType WHERE FacilityId = @f ORDER BY IsActive DESC, SortOrder, Code", new { f = w.FacilityId }),
            inductionItems = await c.QueryAsync(@"SELECT ItemId AS id, Name AS name, Owner AS owner, DueDays AS dueDays, StaffCategoryCode AS staffCategoryCode, SortOrder AS sortOrder, IsActive AS active
                 FROM hr.InductionItem WHERE FacilityId = @f ORDER BY IsActive DESC, SortOrder, ItemId", new { f = w.FacilityId }),
            departments = await c.QueryAsync("SELECT DepartmentId AS id, Name AS name FROM core.Department WHERE FacilityId = @f AND IsActive = 1 ORDER BY Name", new { f = w.FacilityId })
        };
    }

    public async Task SaveSettingsAsync(HrCaller w, TimeSettingEdit b)
    {
        NeedManage(w);
        var off = b.WeeklyOff ?? 7; var prob = b.ProbationMonths ?? 6; var pres = b.PresentPct ?? 75; var half = b.HalfPct ?? 40;
        if (off is < 0 or > 7) throw Invalid("weeklyOff", "Choose the weekly off day");
        if (prob is < 1 or > 24) throw Invalid("probationMonths", "Probation is 1 to 24 months");
        if (pres is < 10 or > 100 || half < 5 || half >= pres) throw Invalid("halfPct", "Half day must need fewer hours than a full day");
        var notice = b.NoticeDays ?? 30;
        if (notice is < 0 or > 180) throw Invalid("noticeDays", "Notice is 0 to 180 days");
        await using var c = await _db.OpenAsync();
        if (b.DefaultShiftId is { } sid && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Shift WHERE ShiftId = @sid AND FacilityId = @f AND IsActive = 1", new { sid, f = w.FacilityId }) == 0)
            throw Invalid("defaultShiftId", "Choose an active shift");
        await c.ExecuteAsync(@"MERGE hr.TimeSetting AS t USING (SELECT @f AS FacilityId) s ON t.FacilityId = s.FacilityId
            WHEN MATCHED THEN UPDATE SET WeeklyOff = @off, DefaultShiftId = @sid, ProbationMonths = @prob, PresentPct = @pres, HalfPct = @half, NoticeDays = @notice, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
            WHEN NOT MATCHED THEN INSERT (FacilityId, WeeklyOff, DefaultShiftId, ProbationMonths, PresentPct, HalfPct, NoticeDays, UpdatedAt, UpdatedBy) VALUES (@f, @off, @sid, @prob, @pres, @half, @notice, SYSUTCDATETIME(), @u);",
            new { f = w.FacilityId, off, sid = b.DefaultShiftId, prob, pres, half, notice, u = w.Username });
    }

    private static TimeSpan? Hm(string? s) => TimeSpan.TryParseExact((s ?? "").Trim(), new[] { @"hh\:mm", @"h\:mm", @"hh\:mm\:ss" }, CultureInfo.InvariantCulture, out var t) && t < TimeSpan.FromDays(1) ? t : null;

    public async Task<object> SaveShiftAsync(HrCaller w, int? id, ShiftEdit b)
    {
        NeedManage(w);
        var name = Clean(b.Name, 60) ?? throw Invalid("name", "Name the shift");
        var st = Hm(b.Start) ?? throw Invalid("start", "Enter the start time (hh:mm)");
        var en = Hm(b.End) ?? throw Invalid("end", "Enter the end time (hh:mm)");
        if (st == en) throw Invalid("end", "The shift must have some hours");
        var brk = b.BreakMinutes ?? 0; var grace = b.GraceMinutes ?? 10;
        var len = (en > st ? en - st : en + TimeSpan.FromDays(1) - st).TotalMinutes;
        if (brk is < 0 or > 240 || brk >= len) throw Invalid("breakMinutes", "Check the break");
        if (grace is < 0 or > 120) throw Invalid("graceMinutes", "Grace is 0 to 120 minutes");
        var color = Clean(b.Color, 7);
        if (color is not null && !System.Text.RegularExpressions.Regex.IsMatch(color, "^#[0-9a-fA-F]{6}$")) color = null;
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        if (id is { } sid)
        {
            var n = await c.ExecuteAsync(@"UPDATE hr.Shift SET Name = @name, StartTime = @st, EndTime = @en, BreakMinutes = @brk, GraceMinutes = @grace, Color = @color, IsActive = @act
                 WHERE ShiftId = @sid AND FacilityId = @f", new { sid, f = w.FacilityId, name, st, en, brk, grace, color, act = b.Active ?? true }, tx);
            if (n == 0) throw new NotFound("Shift not found");
            if (b.Active == false && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.TimeSetting WHERE FacilityId = @f AND DefaultShiftId = @sid", new { f = w.FacilityId, sid }, tx) > 0)
                throw Invalid("active", "This is the default shift. Choose another default first.");
        }
        else
        {
            var next = await c.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(TRY_CAST(SUBSTRING(Code, 3, 4) AS int)), 0) + 1 FROM hr.Shift WITH (UPDLOCK, HOLDLOCK) WHERE FacilityId = @f AND Code LIKE 'SH%'", new { f = w.FacilityId }, tx);
            id = await c.ExecuteScalarAsync<int>(@"INSERT hr.Shift (FacilityId, Code, Name, StartTime, EndTime, BreakMinutes, GraceMinutes, Color, CreatedBy)
                OUTPUT INSERTED.ShiftId VALUES (@f, @code, @name, @st, @en, @brk, @grace, @color, @u)", new { f = w.FacilityId, code = "SH" + next.ToString("D3"), name, st, en, brk, grace, color, u = w.Username }, tx);
        }
        await tx.CommitAsync();
        return new { id };
    }

    public async Task<object> AddHolidayAsync(HrCaller w, HolidayEdit b)
    {
        NeedManage(w);
        var d = b.Date ?? throw Invalid("date", "Pick the date");
        var name = Clean(b.Name, 80) ?? throw Invalid("name", "Name the holiday");
        var kind = (Clean(b.Kind, 10) ?? "FESTIVAL").ToUpperInvariant();
        if (kind is not ("NATIONAL" or "FESTIVAL" or "OPTIONAL")) throw Invalid("kind", "Choose the kind of holiday");
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Holiday WHERE FacilityId = @f AND HolidayDate = @d", new { f = w.FacilityId, d = d.ToDateTime(TimeOnly.MinValue) }) > 0)
            throw new OpdConflict($"{d:dd MMM yyyy} is already a holiday");
        var id = await c.ExecuteScalarAsync<int>("INSERT hr.Holiday (FacilityId, HolidayDate, Name, Kind, CreatedBy) OUTPUT INSERTED.HolidayId VALUES (@f, @d, @name, @kind, @u)",
            new { f = w.FacilityId, d = d.ToDateTime(TimeOnly.MinValue), name, kind, u = w.Username });
        return new { id };
    }

    public async Task RemoveHolidayAsync(HrCaller w, int id)
    {
        NeedManage(w);
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteAsync("DELETE hr.Holiday WHERE HolidayId = @id AND FacilityId = @f", new { id, f = w.FacilityId }) == 0) throw new NotFound("Holiday not found");
    }

    private static readonly string[] Accruals = { "YEARLY", "MONTHLY", "FIXED", "NONE" };
    public async Task<object> SaveLeaveTypeAsync(HrCaller w, int? id, LeaveTypeEdit b)
    {
        NeedManage(w);
        var code = Clean(b.Code, 6)?.ToUpperInvariant() ?? throw Invalid("code", "Give a short code (for example CL)");
        if (!System.Text.RegularExpressions.Regex.IsMatch(code, "^[A-Z][A-Z0-9]{0,5}$")) throw Invalid("code", "Use letters and digits only");
        var name = Clean(b.Name, 60) ?? throw Invalid("name", "Name the leave");
        var acc = (Clean(b.Accrual, 8) ?? "YEARLY").ToUpperInvariant();
        if (!Accruals.Contains(acc)) throw Invalid("accrual", "Choose how the leave is credited");
        var days = b.DaysPerYear ?? 0;
        if (days is < 0 or > 366 || (acc != "NONE" && days == 0)) throw Invalid("daysPerYear", "Enter the days a year");
        if (b.MaxAtOnce is <= 0 || b.CarryForwardMax is < 0 || b.NoticeDays is < 0 or > 90) throw Invalid("maxAtOnce", "Check the limits");
        var gen = Clean(b.GenderCode, 20);
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.LeaveType WHERE FacilityId = @f AND Code = @code AND LeaveTypeId <> ISNULL(@id, 0)", new { f = w.FacilityId, code, id }) > 0)
            throw Invalid("code", $"{code} is already used");
        var p = new { f = w.FacilityId, id, code, name, days, acc, carry = b.CarryForwardMax, maxOnce = b.MaxAtOnce, notice = b.NoticeDays, half = b.HalfDay ?? true, paid = b.Paid ?? true,
                      bal = b.NeedsBalance ?? (acc != "NONE"), off = b.CountsOffDays ?? false, gen, sort = b.SortOrder ?? 0, act = b.Active ?? true, u = w.Username };
        if (id is not null)
        {
            if (await c.ExecuteAsync(@"UPDATE hr.LeaveType SET Code = @code, Name = @name, DaysPerYear = @days, Accrual = @acc, CarryForwardMax = @carry, MaxAtOnce = @maxOnce, NoticeDays = @notice,
                    HalfDay = @half, Paid = @paid, NeedsBalance = @bal, CountsOffDays = @off, GenderCode = @gen, SortOrder = @sort, IsActive = @act WHERE LeaveTypeId = @id AND FacilityId = @f", p) == 0)
                throw new NotFound("Leave type not found");
            return new { id };
        }
        var nid = await c.ExecuteScalarAsync<int>(@"INSERT hr.LeaveType (FacilityId, Code, Name, DaysPerYear, Accrual, CarryForwardMax, MaxAtOnce, NoticeDays, HalfDay, Paid, NeedsBalance, CountsOffDays, GenderCode, SortOrder, IsActive, CreatedBy)
            OUTPUT INSERTED.LeaveTypeId VALUES (@f, @code, @name, @days, @acc, @carry, @maxOnce, @notice, @half, @paid, @bal, @off, @gen, @sort, @act, @u)", p);
        return new { id = nid };
    }

    private static readonly string[] Owners = { "HR", "IT", "DEPT", "ADMIN", "QUALITY", "OTHER" };
    public async Task<object> SaveInductionItemAsync(HrCaller w, int? id, InductionItemEdit b)
    {
        NeedManage(w);
        var name = Clean(b.Name, 150) ?? throw Invalid("name", "Write what is to be done");
        var owner = (Clean(b.Owner, 10) ?? "HR").ToUpperInvariant();
        if (!Owners.Contains(owner)) throw Invalid("owner", "Choose who does it");
        var due = b.DueDays ?? 7;
        if (due is < 0 or > 365) throw Invalid("dueDays", "Within 0 to 365 days of joining");
        await using var c = await _db.OpenAsync();
        var p = new { f = w.FacilityId, id, name, owner, due, cat = Clean(b.StaffCategoryCode, 20), sort = b.SortOrder ?? 0, act = b.Active ?? true, u = w.Username };
        if (id is not null)
        {
            if (await c.ExecuteAsync("UPDATE hr.InductionItem SET Name = @name, Owner = @owner, DueDays = @due, StaffCategoryCode = @cat, SortOrder = @sort, IsActive = @act WHERE ItemId = @id AND FacilityId = @f", p) == 0)
                throw new NotFound("Checklist item not found");
            return new { id };
        }
        return new { id = await c.ExecuteScalarAsync<int>(@"INSERT hr.InductionItem (FacilityId, Name, Owner, DueDays, StaffCategoryCode, SortOrder, IsActive, CreatedBy)
            OUTPUT INSERTED.ItemId VALUES (@f, @name, @owner, @due, @cat, @sort, @act, @u)", p) };
    }

    /// <summary>Employees to pick from (HR and viewers: everyone; roster makers: their department).</summary>
    public async Task<object> EmployeesAsync(HrCaller w, string? q, int? departmentId)
    {
        await using var c = await _db.OpenAsync();
        if (!ViewAll(w))
        {
            var me = await MeAsync(c, w);
            if (!w.Can("hr.roster") || me?.DepartmentId is null) throw new Forbidden("You can only see your own record");
            departmentId = me.DepartmentId;
        }
        var t = Clean(q, 60);
        return await c.QueryAsync($@"SELECT TOP 50 e.EmployeeId AS id, e.EmpCode AS code, {EmpName} AS name, d.Name AS department, dg.Name AS designation, e.DateOfJoining AS joined
              FROM hr.Employee e LEFT JOIN core.Department d ON d.DepartmentId = e.DepartmentId
              LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = e.DesignationCode
             WHERE e.FacilityId = @f AND e.IsActive = 1 AND (@dep IS NULL OR e.DepartmentId = @dep)
               AND (@t IS NULL OR e.EmpCode LIKE @t + '%' OR {EmpName} LIKE '%' + @t + '%' OR e.Mobile = @t)
             ORDER BY {EmpName}", new { f = w.FacilityId, dep = departmentId, t });
    }

    // ================================================================== induction

    private const string ItemsFor = @"FROM hr.InductionItem i WHERE i.FacilityId = e.FacilityId AND i.IsActive = 1 AND (i.StaffCategoryCode IS NULL OR i.StaffCategoryCode = e.StaffCategoryCode)";

    /// <summary>New joiners (last 90 days, or any with items still open from the last year) and how far their checklist is.</summary>
    public async Task<object> InductionAsync(HrCaller w, string? show)
    {
        if (!ViewAll(w)) throw new Forbidden("Only HR can see the induction checklist");
        await using var c = await _db.OpenAsync();
        var all = show == "all";
        return await c.QueryAsync($@"
            SELECT e.EmployeeId AS id, e.EmpCode AS code, {EmpName} AS name, d.Name AS department, dg.Name AS designation, e.DateOfJoining AS joined, e.StaffCategoryCode AS category,
                   (SELECT COUNT(*) {ItemsFor}) AS items,
                   (SELECT COUNT(*) {ItemsFor} AND EXISTS (SELECT 1 FROM hr.InductionDone x WHERE x.EmployeeId = e.EmployeeId AND x.ItemId = i.ItemId)) AS done,
                   (SELECT COUNT(*) {ItemsFor} AND DATEADD(DAY, i.DueDays, e.DateOfJoining) < @today AND NOT EXISTS (SELECT 1 FROM hr.InductionDone x WHERE x.EmployeeId = e.EmployeeId AND x.ItemId = i.ItemId)) AS overdue
              FROM hr.Employee e LEFT JOIN core.Department d ON d.DepartmentId = e.DepartmentId
              LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = e.DesignationCode
             WHERE e.FacilityId = @f AND e.IsActive = 1 AND e.DateOfJoining IS NOT NULL AND e.DateOfJoining <= DATEADD(DAY, 30, @today)
               AND (e.DateOfJoining >= DATEADD(DAY, -90, @today)
                    OR (e.DateOfJoining >= DATEADD(DAY, -365, @today) AND EXISTS (SELECT 1 {ItemsFor} AND NOT EXISTS (SELECT 1 FROM hr.InductionDone x WHERE x.EmployeeId = e.EmployeeId AND x.ItemId = i.ItemId)))
                    OR @all = 1 AND e.DateOfJoining >= DATEADD(DAY, -365, @today))
             ORDER BY e.DateOfJoining DESC, {EmpName}", new { f = w.FacilityId, today = TodayIst.ToDateTime(TimeOnly.MinValue), all = all ? 1 : 0 });
    }

    public async Task<object> InductionOneAsync(HrCaller w, int employeeId)
    {
        if (!ViewAll(w)) throw new Forbidden("Only HR can see the induction checklist");
        await using var c = await _db.OpenAsync();
        dynamic? e = await c.QuerySingleOrDefaultAsync($@"SELECT e.EmployeeId AS id, e.EmpCode AS code, {EmpName} AS name, d.Name AS department, dg.Name AS designation, e.DateOfJoining AS joined, e.StaffCategoryCode AS category
              FROM hr.Employee e LEFT JOIN core.Department d ON d.DepartmentId = e.DepartmentId LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = e.DesignationCode
             WHERE e.EmployeeId = @employeeId AND e.FacilityId = @f", new { employeeId, f = w.FacilityId });
        if (e == null) throw new NotFound("Employee not found");
        var items = await c.QueryAsync(@"SELECT i.ItemId AS id, i.Name AS name, i.Owner AS owner, i.DueDays AS dueDays, DATEADD(DAY, i.DueDays, e.DateOfJoining) AS dueOn,
                   x.DoneAt AS doneAt, x.DoneBy AS doneBy, ISNULL(u.DisplayName, x.DoneBy) AS doneByName, x.Note AS note
              FROM hr.Employee e JOIN hr.InductionItem i ON i.FacilityId = e.FacilityId AND i.IsActive = 1 AND (i.StaffCategoryCode IS NULL OR i.StaffCategoryCode = e.StaffCategoryCode)
              LEFT JOIN hr.InductionDone x ON x.EmployeeId = e.EmployeeId AND x.ItemId = i.ItemId LEFT JOIN sec.AppUser u ON u.Username = x.DoneBy
             WHERE e.EmployeeId = @employeeId ORDER BY i.SortOrder, i.ItemId", new { employeeId });
        return new { employee = e, items };
    }

    public async Task TickAsync(HrCaller w, InductionTick b)
    {
        NeedManage(w);
        await using var c = await _db.OpenAsync();
        var ok = await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM hr.Employee e JOIN hr.InductionItem i ON i.FacilityId = e.FacilityId
             WHERE e.EmployeeId = @EmployeeId AND i.ItemId = @ItemId AND e.FacilityId = @f AND (i.StaffCategoryCode IS NULL OR i.StaffCategoryCode = e.StaffCategoryCode)", new { b.EmployeeId, b.ItemId, f = w.FacilityId });
        if (ok == 0) throw new NotFound("That item is not on this employee's checklist");
        if (b.Done)
            await c.ExecuteAsync(@"IF NOT EXISTS (SELECT 1 FROM hr.InductionDone WHERE EmployeeId = @EmployeeId AND ItemId = @ItemId)
                    INSERT hr.InductionDone (EmployeeId, ItemId, DoneBy, Note) VALUES (@EmployeeId, @ItemId, @u, @note)
                ELSE UPDATE hr.InductionDone SET Note = @note WHERE EmployeeId = @EmployeeId AND ItemId = @ItemId", new { b.EmployeeId, b.ItemId, u = w.Username, note = Clean(b.Note, 200) });
        else await c.ExecuteAsync("DELETE hr.InductionDone WHERE EmployeeId = @EmployeeId AND ItemId = @ItemId", new { b.EmployeeId, b.ItemId });
    }

    // ================================================================== probation

    private const string ProbEnd = "COALESCE(e.ProbationEndDate, DATEADD(MONTH, @months, e.DateOfJoining))";

    /// <summary>Employees on probation: due = ending in the next 30 days or already past; all = everyone on probation. Also the decisions of the last 60 days.</summary>
    public async Task<object> ProbationAsync(HrCaller w, string? show)
    {
        if (!ViewAll(w)) throw new Forbidden("Only HR can see probation");
        await using var c = await _db.OpenAsync();
        var s = await SettingAsync(c, w.FacilityId);
        var today = TodayIst.ToDateTime(TimeOnly.MinValue);
        var rows = await c.QueryAsync($@"
            SELECT e.EmployeeId AS id, e.EmpCode AS code, {EmpName} AS name, d.Name AS department, dg.Name AS designation, e.DateOfJoining AS joined,
                   ISNULL(e.ProbationStatus, 'PROBATION') AS status, {ProbEnd} AS endsOn, DATEDIFF(DAY, @today, {ProbEnd}) AS daysLeft,
                   (SELECT COUNT(*) FROM hr.ProbationReview r WHERE r.EmployeeId = e.EmployeeId AND r.Decision = 'EXTEND') AS extensions,
                   LTRIM(CONCAT(m.FirstName, ' ', m.LastName)) AS reportsTo
              FROM hr.Employee e LEFT JOIN core.Department d ON d.DepartmentId = e.DepartmentId
              LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = e.DesignationCode
              LEFT JOIN hr.Employee m ON m.EmployeeId = e.ReportsToEmployeeId
             WHERE e.FacilityId = @f AND e.IsActive = 1 AND e.DateOfJoining IS NOT NULL AND ISNULL(e.ProbationStatus, 'PROBATION') IN ('PROBATION', 'EXTENDED')
               AND (@all = 1 OR {ProbEnd} <= DATEADD(DAY, 30, @today))
             ORDER BY {ProbEnd}, {EmpName}", new { f = w.FacilityId, months = s.ProbationMonths, today, all = show == "all" ? 1 : 0 });
        var decided = await c.QueryAsync($@"
            SELECT TOP 50 r.ReviewId AS reviewId, e.EmployeeId AS id, e.EmpCode AS code, {EmpName} AS name, d.Name AS department, dg.Name AS designation, e.DateOfJoining AS joined,
                   r.Decision AS decision, r.ExtendMonths AS months, r.EndDateBefore AS endDateBefore, r.EndDateAfter AS endDateAfter, r.Rating AS rating, r.Remarks AS remarks, r.EffectiveOn AS effectiveOn,
                   r.DecidedAt AS decidedAt, ISNULL(u.DisplayName, r.DecidedBy) AS decidedBy
              FROM hr.ProbationReview r JOIN hr.Employee e ON e.EmployeeId = r.EmployeeId LEFT JOIN core.Department d ON d.DepartmentId = e.DepartmentId
              LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = e.DesignationCode LEFT JOIN sec.AppUser u ON u.Username = r.DecidedBy
             WHERE e.FacilityId = @f AND r.DecidedAt >= DATEADD(DAY, -60, SYSUTCDATETIME()) ORDER BY r.DecidedAt DESC", new { f = w.FacilityId });
        return new { months = s.ProbationMonths, rows, decided };
    }

    public async Task<object> DecideProbationAsync(HrCaller w, ProbationDecision b)
    {
        NeedManage(w);
        var dec = (Clean(b.Decision, 8) ?? "").ToUpperInvariant();
        if (dec is not ("CONFIRM" or "EXTEND" or "END")) throw Invalid("decision", "Choose confirm, extend or end");
        var remarks = Clean(b.Remarks, 500) ?? throw Invalid("remarks", "Write the remarks (performance, conduct, the reporting officer's view)");
        if (b.Rating is < 1 or > 5) throw Invalid("rating", "Rate 1 to 5");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var s = await SettingAsync(c, w.FacilityId, tx);
        var e = await c.QuerySingleOrDefaultAsync<(int Id, int Fac, string? Status, DateTime? Doj, DateTime? End)>(
            "SELECT EmployeeId, FacilityId, ProbationStatus, DateOfJoining, ProbationEndDate FROM hr.Employee WITH (UPDLOCK) WHERE EmployeeId = @id", new { id = b.EmployeeId }, tx);
        if (e.Id == 0 || e.Fac != w.FacilityId) throw new NotFound("Employee not found");
        if (e.Status is "CONFIRMED" or "ENDED") throw new OpdConflict("The probation is already decided");
        if (e.Doj is null) throw Invalid("employeeId", "The employee has no joining date");
        var end = DateOnly.FromDateTime(e.End ?? e.Doj.Value.AddMonths(s.ProbationMonths));
        DateOnly? after = null; int? months = null;
        var eff = b.EffectiveOn ?? (dec == "CONFIRM" ? (end < TodayIst ? end : TodayIst) : TodayIst);
        if (dec == "EXTEND")
        {
            months = b.Months ?? 0;
            if (months is < 1 or > 6) throw Invalid("months", "Extend by 1 to 6 months");
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.ProbationReview WHERE EmployeeId = @id AND Decision = 'EXTEND'", new { id = e.Id }, tx) >= 2)
                throw new OpdConflict("Probation has been extended twice already. Confirm it or end it.");
            after = end.AddMonths(months.Value);
            await c.ExecuteAsync("UPDATE hr.Employee SET ProbationStatus = 'EXTENDED', ProbationEndDate = @after, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE EmployeeId = @id",
                new { id = e.Id, after = after.Value.ToDateTime(TimeOnly.MinValue), u = w.Username }, tx);
        }
        else
            await c.ExecuteAsync(@"UPDATE hr.Employee SET ProbationStatus = @st, ProbationEndDate = ISNULL(ProbationEndDate, @end), ConfirmedOn = CASE WHEN @st = 'CONFIRMED' THEN @eff END,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE EmployeeId = @id",
                new { id = e.Id, st = dec == "CONFIRM" ? "CONFIRMED" : "ENDED", end = end.ToDateTime(TimeOnly.MinValue), eff = eff.ToDateTime(TimeOnly.MinValue), u = w.Username }, tx);
        var rid = await c.ExecuteScalarAsync<int>(@"INSERT hr.ProbationReview (EmployeeId, Decision, ExtendMonths, EndDateBefore, EndDateAfter, Rating, Remarks, EffectiveOn, DecidedBy)
            OUTPUT INSERTED.ReviewId VALUES (@id, @dec, @months, @before, @after, @rating, @remarks, @eff, @u)",
            new { id = e.Id, dec, months, before = end.ToDateTime(TimeOnly.MinValue), after = after?.ToDateTime(TimeOnly.MinValue), rating = b.Rating, remarks, eff = eff.ToDateTime(TimeOnly.MinValue), u = w.Username }, tx);
        await tx.CommitAsync();
        return new { reviewId = rid, decision = dec, months, remarks, endDateBefore = end, endDateAfter = after, effectiveOn = eff };
    }
}
