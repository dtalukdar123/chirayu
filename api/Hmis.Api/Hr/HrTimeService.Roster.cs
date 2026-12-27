using System.Data;
using System.Globalization;
using Dapper;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Hr;

public sealed record RosterCell(int EmployeeId, DateOnly Date, int? ShiftId, bool Off, bool Clear);
public sealed record RosterSave(int? DepartmentId, List<RosterCell>? Cells);
public sealed record RosterCopy(int? DepartmentId, DateOnly? FromDate, DateOnly? ToDate, int? Days);
public sealed record PunchRow(string? Code, string? At, string? Device);
public sealed record PunchImportBody(string? FileName, List<PunchRow>? Rows);
public sealed record PunchManual(int EmployeeId, string? At, string? Note);
public sealed record AttendanceProcess(DateOnly? From, DateOnly? To, int? DepartmentId);
public sealed record AttendanceFix(int EmployeeId, DateOnly Date, string? Status, string? InAt, string? OutAt, string? Remarks, bool Reset);

public sealed partial class HrTimeService
{
    internal sealed class ShiftRow { public int Id { get; set; } public string Code { get; set; } = ""; public string Name { get; set; } = ""; public TimeSpan Start { get; set; } public TimeSpan End { get; set; } public int Break { get; set; } public int Grace { get; set; } public bool Active { get; set; } }
    private static async Task<Dictionary<int, ShiftRow>> ShiftsAsync(SqlConnection c, int fac, IDbTransaction? tx = null) =>
        (await c.QueryAsync<ShiftRow>("SELECT ShiftId AS Id, Code, Name, StartTime AS Start, EndTime AS [End], BreakMinutes AS [Break], GraceMinutes AS Grace, IsActive AS Active FROM hr.Shift WHERE FacilityId = @fac", new { fac }, tx)).ToDictionary(s => s.Id);

    private static int IsoDow(DateOnly d) => d.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)d.DayOfWeek;

    /// <summary>Who may see or change the roster of a department: HR and viewers any; hr.roster holders their own department.</summary>
    private async Task<int> RosterDeptAsync(SqlConnection c, HrCaller w, int? departmentId, bool write)
    {
        if (write ? Manage(w) : ViewAll(w)) return departmentId ?? throw Invalid("departmentId", "Choose the department");
        if (!w.Can("hr.roster")) throw new Forbidden("You cannot see duty rosters");
        var me = await MeAsync(c, w);
        if (me?.DepartmentId is null) throw new Forbidden("Your login is not linked to an employee with a department");
        if (departmentId is { } d && d != me.DepartmentId) throw new Forbidden("You can make the roster of your own department only");
        return me.DepartmentId.Value;
    }

    private const string ActiveIn = "e.FacilityId = @f AND e.IsActive = 1 AND (e.DateOfJoining IS NULL OR e.DateOfJoining <= @to) AND (e.DateOfLeaving IS NULL OR e.DateOfLeaving >= @from)";

    public async Task<object> RosterAsync(HrCaller w, int? departmentId, DateOnly? from, int? days)
    {
        await using var c = await _db.OpenAsync();
        var dep = await RosterDeptAsync(c, w, departmentId, false);
        var f = from ?? TodayIst; var n = Math.Clamp(days ?? 7, 1, 31); var t = f.AddDays(n - 1);
        var p = new { f = w.FacilityId, dep, from = f.ToDateTime(TimeOnly.MinValue), to = t.ToDateTime(TimeOnly.MinValue) };
        var emps = await c.QueryAsync($@"SELECT e.EmployeeId AS id, e.EmpCode AS code, {EmpName} AS name, dg.Name AS designation
              FROM hr.Employee e LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = e.DesignationCode
             WHERE {ActiveIn} AND e.DepartmentId = @dep ORDER BY dg.Name, {EmpName}", p);
        var cells = await c.QueryAsync(@"SELECT r.EmployeeId AS employeeId, CONVERT(char(10), r.DutyDate, 23) AS date, r.ShiftId AS shiftId
              FROM hr.Roster r JOIN hr.Employee e ON e.EmployeeId = r.EmployeeId WHERE e.DepartmentId = @dep AND e.FacilityId = @f AND r.DutyDate BETWEEN @from AND @to", p);
        var leaves = await c.QueryAsync(@"SELECT la.EmployeeId AS employeeId, CONVERT(char(10), la.FromDate, 23) AS fromDate, CONVERT(char(10), la.ToDate, 23) AS toDate, lt.Code AS code, la.Status AS status
              FROM hr.LeaveApplication la JOIN hr.LeaveType lt ON lt.LeaveTypeId = la.LeaveTypeId JOIN hr.Employee e ON e.EmployeeId = la.EmployeeId
             WHERE e.DepartmentId = @dep AND e.FacilityId = @f AND la.Status IN ('APPROVED', 'PENDING') AND la.FromDate <= @to AND la.ToDate >= @from", p);
        var hol = await c.QueryAsync("SELECT CONVERT(char(10), HolidayDate, 23) AS date, Name AS name FROM hr.Holiday WHERE FacilityId = @f AND HolidayDate BETWEEN @from AND @to", p);
        return new { departmentId = dep, from = f, to = t, days = n, employees = emps, cells, leaves, holidays = hol, canEdit = Manage(w) || w.Can("hr.roster") };
    }

    public async Task<object> SaveRosterAsync(HrCaller w, RosterSave b)
    {
        var cells = b.Cells ?? new();
        if (cells.Count == 0) throw Invalid("cells", "Nothing to save");
        if (cells.Count > 5000) throw Invalid("cells", "Save at most a month at a time");
        await using var c = await _db.OpenAsync();
        if (!Manage(w) && !w.Can("hr.roster")) throw new Forbidden("You cannot make duty rosters");
        var dep = Manage(w) ? (b.DepartmentId ?? 0) : await RosterDeptAsync(c, w, b.DepartmentId, true);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var ids = cells.Select(x => x.EmployeeId).Distinct().ToArray();
        var ok = (await c.QueryAsync<int>("SELECT EmployeeId FROM hr.Employee WHERE EmployeeId IN @ids AND FacilityId = @f AND (@dep = 0 OR DepartmentId = @dep)", new { ids, f = w.FacilityId, dep }, tx)).ToHashSet();
        if (ids.Any(i => !ok.Contains(i))) throw Invalid("cells", "One of the employees is not in this department");
        var shifts = await ShiftsAsync(c, w.FacilityId, tx);
        var bad = cells.FirstOrDefault(x => !x.Clear && !x.Off && (x.ShiftId is null || !shifts.TryGetValue(x.ShiftId.Value, out var s) || !s.Active));
        if (bad is not null) throw Invalid("cells", "Choose an active shift or weekly off for every day");
        foreach (var x in cells.Where(x => x.Clear))
            await c.ExecuteAsync("DELETE hr.Roster WHERE EmployeeId = @EmployeeId AND DutyDate = @d", new { x.EmployeeId, d = x.Date.ToDateTime(TimeOnly.MinValue) }, tx);
        var set = cells.Where(x => !x.Clear).Select(x => new { x.EmployeeId, d = x.Date.ToDateTime(TimeOnly.MinValue), sid = x.Off ? null : x.ShiftId, u = w.Username }).ToList();
        if (set.Count > 0)
            await c.ExecuteAsync(@"MERGE hr.Roster AS t USING (SELECT @EmployeeId AS EmployeeId, @d AS DutyDate) s ON t.EmployeeId = s.EmployeeId AND t.DutyDate = s.DutyDate
                WHEN MATCHED THEN UPDATE SET ShiftId = @sid, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
                WHEN NOT MATCHED THEN INSERT (EmployeeId, DutyDate, ShiftId, UpdatedBy) VALUES (@EmployeeId, @d, @sid, @u);", set, tx);
        await tx.CommitAsync();
        return new { saved = cells.Count };
    }

    /// <summary>Copies a department's roster (e.g. last week) onto the days starting at ToDate.</summary>
    public async Task<object> CopyRosterAsync(HrCaller w, RosterCopy b)
    {
        var from = b.FromDate ?? throw Invalid("fromDate", "Choose the week to copy");
        var to = b.ToDate ?? throw Invalid("toDate", "Choose where to copy it");
        var n = Math.Clamp(b.Days ?? 7, 1, 31);
        if (Math.Abs(to.DayNumber - from.DayNumber) < n) throw Invalid("toDate", "The two periods overlap");
        await using var c = await _db.OpenAsync();
        if (!Manage(w) && !w.Can("hr.roster")) throw new Forbidden("You cannot make duty rosters");
        var dep = await RosterDeptAsync(c, w, b.DepartmentId, true);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var p = new { f = w.FacilityId, dep, a = from.ToDateTime(TimeOnly.MinValue), z = from.AddDays(n - 1).ToDateTime(TimeOnly.MinValue), shift = to.DayNumber - from.DayNumber,
                      b0 = to.ToDateTime(TimeOnly.MinValue), b1 = to.AddDays(n - 1).ToDateTime(TimeOnly.MinValue), u = w.Username };
        await c.ExecuteAsync(@"DELETE r FROM hr.Roster r JOIN hr.Employee e ON e.EmployeeId = r.EmployeeId WHERE e.DepartmentId = @dep AND e.FacilityId = @f AND r.DutyDate BETWEEN @b0 AND @b1", p, tx);
        var copied = await c.ExecuteAsync(@"INSERT hr.Roster (EmployeeId, DutyDate, ShiftId, UpdatedBy)
            SELECT r.EmployeeId, DATEADD(DAY, @shift, r.DutyDate), r.ShiftId, @u FROM hr.Roster r JOIN hr.Employee e ON e.EmployeeId = r.EmployeeId
             WHERE e.DepartmentId = @dep AND e.FacilityId = @f AND e.IsActive = 1 AND r.DutyDate BETWEEN @a AND @z", p, tx);
        await tx.CommitAsync();
        return new { copied };
    }

    // ================================================================== punches

    private static readonly string[] PunchFormats = {
        "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm", "yyyy/MM/dd HH:mm:ss", "yyyy/MM/dd HH:mm",
        "dd-MM-yyyy HH:mm:ss", "dd-MM-yyyy HH:mm", "dd/MM/yyyy HH:mm:ss", "dd/MM/yyyy HH:mm", "d/M/yyyy H:mm", "d/M/yyyy H:mm:ss", "d-M-yyyy H:mm", "dd.MM.yyyy HH:mm",
        "dd-MMM-yyyy HH:mm:ss", "dd-MMM-yyyy HH:mm", "dd MMM yyyy HH:mm", "d/M/yyyy h:mm tt", "dd/MM/yyyy hh:mm tt", "dd-MM-yyyy hh:mm tt", "yyyy-MM-dd hh:mm tt" };
    private static DateTime? PunchTime(string? s)
    {
        var t = System.Text.RegularExpressions.Regex.Replace((s ?? "").Trim(), @"\s+", " ");
        if (t.Length == 0) return null;
        if (DateTime.TryParseExact(t, PunchFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return new DateTime(d.Year, d.Month, d.Day, d.Hour, d.Minute, d.Second);
        return null;
    }

    /// <summary>Punches from the biometric machine's file: employee code, date and time, device. Each punch is kept once.</summary>
    public async Task<object> ImportPunchesAsync(HrCaller w, PunchImportBody b)
    {
        NeedManage(w);
        var rows = b.Rows ?? new();
        if (rows.Count == 0) throw Invalid("rows", "The file has no punches");
        if (rows.Count > 100000) throw Invalid("rows", "Send at most 100,000 punches at a time");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var codes = (await c.QueryAsync<(string Code, int Id)>("SELECT EmpCode, EmployeeId FROM hr.Employee WHERE FacilityId = @f", new { f = w.FacilityId }, tx))
            .ToDictionary(x => x.Code.Trim(), x => x.Id, StringComparer.OrdinalIgnoreCase);
        var unreadable = 0; var unmatched = new SortedSet<string>(StringComparer.OrdinalIgnoreCase); var unmatchedRows = 0;
        var seen = new HashSet<(int, DateTime)>();
        var good = new List<(int Emp, DateTime At, string? Device)>();
        foreach (var r in rows)
        {
            var code = Clean(r.Code, 20); var at = PunchTime(r.At);
            if (code is null || at is null) { unreadable++; continue; }
            if (!codes.TryGetValue(code, out var emp) && !codes.TryGetValue(code.TrimStart('0'), out emp)) { unmatched.Add(code); unmatchedRows++; continue; }
            if (seen.Add((emp, at.Value))) good.Add((emp, at.Value, Clean(r.Device, 40)));
        }
        var dupInFile = rows.Count - unreadable - unmatchedRows - good.Count;
        var importId = await c.ExecuteScalarAsync<int>(@"INSERT hr.PunchImport (FacilityId, FileName, TotalRows, Added, Duplicates, Unmatched, Unreadable, UnmatchedCodes, FirstAt, LastAt, ImportedBy)
            OUTPUT INSERTED.ImportId VALUES (@f, @file, @total, 0, 0, @unm, @unr, @codes, @first, @last, @u)",
            new { f = w.FacilityId, file = Clean(b.FileName, 200), total = rows.Count, unm = unmatchedRows, unr = unreadable, codes = unmatched.Count == 0 ? null : Clean(string.Join(", ", unmatched), 500),
                  first = good.Count == 0 ? (DateTime?)null : good.Min(x => x.At), last = good.Count == 0 ? (DateTime?)null : good.Max(x => x.At), u = w.Username }, tx);
        var added = 0;
        if (good.Count > 0)
        {
            await c.ExecuteAsync("CREATE TABLE #p (EmployeeId int NOT NULL, PunchAt datetime2(0) NOT NULL, Device nvarchar(40) NULL)", transaction: tx);
            var dt = new DataTable();
            dt.Columns.Add("EmployeeId", typeof(int)); dt.Columns.Add("PunchAt", typeof(DateTime)); dt.Columns.Add("Device", typeof(string));
            foreach (var g in good) dt.Rows.Add(g.Emp, g.At, (object?)g.Device ?? DBNull.Value);
            using (var bulk = new SqlBulkCopy(c, SqlBulkCopyOptions.Default, tx) { DestinationTableName = "#p", BulkCopyTimeout = 300 })
            {
                foreach (DataColumn col in dt.Columns) bulk.ColumnMappings.Add(col.ColumnName, col.ColumnName);
                await bulk.WriteToServerAsync(dt);
            }
            added = await c.ExecuteAsync(@"INSERT hr.Punch (FacilityId, EmployeeId, PunchAt, Device, Source, ImportId, CreatedBy)
                SELECT @f, p.EmployeeId, p.PunchAt, p.Device, 'IMPORT', @importId, @u FROM #p p
                 WHERE NOT EXISTS (SELECT 1 FROM hr.Punch x WHERE x.EmployeeId = p.EmployeeId AND x.PunchAt = p.PunchAt);
                DROP TABLE #p;", new { f = w.FacilityId, importId, u = w.Username }, tx, commandTimeout: 300);
        }
        var dup = dupInFile + (good.Count - added);
        await c.ExecuteAsync("UPDATE hr.PunchImport SET Added = @added, Duplicates = @dup WHERE ImportId = @importId", new { added, dup, importId }, tx);
        await tx.CommitAsync();
        return new { importId, total = rows.Count, added, duplicates = dup, unmatched = unmatchedRows, unreadable, unmatchedCodes = unmatched.Take(30),
                     first = good.Count == 0 ? (DateTime?)null : good.Min(x => x.At), last = good.Count == 0 ? (DateTime?)null : good.Max(x => x.At) };
    }

    public async Task<object> ImportsAsync(HrCaller w)
    {
        if (!ViewAll(w)) throw new Forbidden("Only HR can see punch imports");
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(@"SELECT TOP 20 i.ImportId AS id, i.FileName AS fileName, i.TotalRows AS total, i.Added AS added, i.Duplicates AS duplicates, i.Unmatched AS unmatched, i.Unreadable AS unreadable,
                i.UnmatchedCodes AS unmatchedCodes, i.FirstAt AS firstAt, i.LastAt AS lastAt, i.ImportedAt AS importedAt, ISNULL(u.DisplayName, i.ImportedBy) AS importedBy
              FROM hr.PunchImport i LEFT JOIN sec.AppUser u ON u.Username = i.ImportedBy WHERE i.FacilityId = @f ORDER BY i.ImportId DESC", new { f = w.FacilityId });
    }

    public async Task AddPunchAsync(HrCaller w, PunchManual b)
    {
        NeedManage(w);
        var at = PunchTime(b.At) ?? throw Invalid("at", "Enter the date and time of the punch");
        if (at > DateTime.UtcNow.AddMinutes(330).AddMinutes(5)) throw Invalid("at", "The punch is in the future");
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Employee WHERE EmployeeId = @id AND FacilityId = @f", new { id = b.EmployeeId, f = w.FacilityId }) == 0) throw new NotFound("Employee not found");
        if (await c.ExecuteAsync(@"IF NOT EXISTS (SELECT 1 FROM hr.Punch WHERE EmployeeId = @id AND PunchAt = @at)
                INSERT hr.Punch (FacilityId, EmployeeId, PunchAt, Device, Source, CreatedBy) VALUES (@f, @id, @at, @note, 'MANUAL', @u)",
                new { f = w.FacilityId, id = b.EmployeeId, at, note = Clean(b.Note, 40), u = w.Username }) <= 0)
            throw new OpdConflict("That punch is already there");
    }

    // ================================================================== attendance

    private sealed class EmpRow { public int Id { get; set; } public DateTime? Doj { get; set; } public DateTime? Dol { get; set; } }
    private sealed class LeaveSpan { public int Id { get; set; } public int EmployeeId { get; set; } public DateTime FromDate { get; set; } public DateTime ToDate { get; set; } public string? HalfDay { get; set; } }

    /// <summary>Works out each employee's days from the roster (or the default shift and weekly off), holidays, approved leave and punches.
    /// Days corrected by HR are kept. First punch in the shift's window is the in time, the last the out time.</summary>
    public async Task<object> ProcessAsync(HrCaller w, AttendanceProcess b)
    {
        NeedManage(w);
        var from = b.From ?? TodayIst.AddDays(-1); var to = b.To ?? from;
        if (to < from) throw Invalid("to", "The end date is before the start");
        if (to > TodayIst) throw Invalid("to", "Attendance can be worked out up to today");
        if (to.DayNumber - from.DayNumber > 62) throw Invalid("from", "Work out at most two months at a time");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var s = await SettingAsync(c, w.FacilityId, tx);
        var shifts = await ShiftsAsync(c, w.FacilityId, tx);
        ShiftRow? defShift = s.DefaultShiftId is { } ds && shifts.TryGetValue(ds, out var dsh) ? dsh : shifts.Values.Where(x => x.Active).OrderBy(x => x.Code).FirstOrDefault();
        var p = new { f = w.FacilityId, dep = b.DepartmentId, from = from.ToDateTime(TimeOnly.MinValue), to = to.ToDateTime(TimeOnly.MinValue) };
        var emps = (await c.QueryAsync<EmpRow>($"SELECT e.EmployeeId AS Id, e.DateOfJoining AS Doj, e.DateOfLeaving AS Dol FROM hr.Employee e WHERE {ActiveIn} AND (@dep IS NULL OR e.DepartmentId = @dep)", p, tx)).ToList();
        var ids = emps.Select(e => e.Id).ToArray();
        if (ids.Length == 0) return new { employees = 0, days = 0 };
        await c.ExecuteAsync("CREATE TABLE #e (EmployeeId int NOT NULL PRIMARY KEY)", transaction: tx);
        await c.ExecuteAsync("INSERT #e (EmployeeId) SELECT value FROM OPENJSON(@j)", new { j = System.Text.Json.JsonSerializer.Serialize(ids) }, tx);
        var roster = (await c.QueryAsync<(int Emp, DateTime Day, int? Shift)>("SELECT r.EmployeeId, r.DutyDate, r.ShiftId FROM hr.Roster r JOIN #e ON #e.EmployeeId = r.EmployeeId WHERE r.DutyDate BETWEEN @from AND @to", p, tx))
            .ToDictionary(x => (x.Emp, DateOnly.FromDateTime(x.Day)), x => x.Shift);
        var holidays = (await c.QueryAsync<DateTime>("SELECT HolidayDate FROM hr.Holiday WHERE FacilityId = @f AND HolidayDate BETWEEN @from AND @to", p, tx)).Select(DateOnly.FromDateTime).ToHashSet();
        var leaves = (await c.QueryAsync<LeaveSpan>(@"SELECT la.LeaveId AS Id, la.EmployeeId, la.FromDate, la.ToDate, la.HalfDay FROM hr.LeaveApplication la JOIN #e ON #e.EmployeeId = la.EmployeeId
              WHERE la.Status = 'APPROVED' AND la.FromDate <= @to AND la.ToDate >= @from", p, tx)).ToLookup(x => x.EmployeeId);
        var punches = (await c.QueryAsync<(int Emp, DateTime At)>(@"SELECT pu.EmployeeId, pu.PunchAt FROM hr.Punch pu JOIN #e ON #e.EmployeeId = pu.EmployeeId
              WHERE pu.PunchAt >= DATEADD(DAY, -1, @from) AND pu.PunchAt < DATEADD(DAY, 2, @to) ORDER BY pu.EmployeeId, pu.PunchAt", p, tx)).ToLookup(x => x.Emp, x => x.At);
        var manual = (await c.QueryAsync<(int Emp, DateTime Day)>("SELECT a.EmployeeId, a.WorkDate FROM hr.Attendance a JOIN #e ON #e.EmployeeId = a.EmployeeId WHERE a.IsManual = 1 AND a.WorkDate BETWEEN @from AND @to", p, tx))
            .Select(x => (x.Emp, DateOnly.FromDateTime(x.Day))).ToHashSet();

        var dt = new DataTable();
        foreach (var (n, ty) in new (string, Type)[] { ("EmployeeId", typeof(int)), ("WorkDate", typeof(DateTime)), ("ShiftId", typeof(int)), ("InAt", typeof(DateTime)), ("OutAt", typeof(DateTime)),
                 ("WorkedMinutes", typeof(short)), ("LateMinutes", typeof(short)), ("EarlyMinutes", typeof(short)), ("Status", typeof(string)), ("LeaveId", typeof(int)), ("IsManual", typeof(bool)),
                 ("Remarks", typeof(string)), ("UpdatedBy", typeof(string)) })
            dt.Columns.Add(n, ty);
        var counts = new Dictionary<string, int>();
        foreach (var e in emps)
        {
            var my = punches[e.Id].ToList(); var used = new HashSet<DateTime>();
            for (var d = from; d <= to; d = d.AddDays(1))
            {
                if (e.Doj is { } j && d < DateOnly.FromDateTime(j)) continue;
                if (e.Dol is { } l && d > DateOnly.FromDateTime(l)) continue;
                if (manual.Contains((e.Id, d))) continue;
                ShiftRow? sh; bool off;
                if (roster.TryGetValue((e.Id, d), out var rs)) { off = rs is null; sh = rs is { } rsi && shifts.TryGetValue(rsi, out var x) ? x : null; if (!off && sh is null) sh = defShift; }
                else { off = s.WeeklyOff != 0 && IsoDow(d) == s.WeeklyOff; sh = off ? null : defShift; }
                var hol = holidays.Contains(d);
                var lv = leaves[e.Id].FirstOrDefault(x => DateOnly.FromDateTime(x.FromDate) <= d && DateOnly.FromDateTime(x.ToDate) >= d);
                var day = d.ToDateTime(TimeOnly.MinValue);
                DateTime ws, we, ss = day, se = day;
                if (sh is not null && !off && !hol)
                {
                    ss = day + sh.Start; se = day + sh.End; if (sh.End <= sh.Start) se = se.AddDays(1);
                    ws = ss.AddHours(-3); we = se.AddHours(6);
                }
                else { ws = day.AddHours(4); we = day.AddDays(1).AddHours(4); }
                var inWin = my.Where(t => t >= ws && t < we && !used.Contains(t)).ToList();
                foreach (var t in inWin) used.Add(t);
                DateTime? inAt = inWin.Count > 0 ? inWin[0] : null;
                DateTime? outAt = inWin.Count > 1 && (inWin[^1] - inWin[0]).TotalMinutes >= 10 ? inWin[^1] : null;
                int worked = 0, late = 0, early = 0; string status; string? remark = null;
                if (inAt is null) status = lv is not null ? "LEAVE" : hol ? "HOLIDAY" : off ? "OFF" : "ABSENT";
                else if (outAt is null) status = "MISSING";
                else
                {
                    var mins = (int)(outAt.Value - inAt.Value).TotalMinutes;
                    if (sh is not null && !off && !hol)
                    {
                        worked = Math.Max(0, mins - (mins > sh.Break * 2 ? sh.Break : 0));
                        var len = (int)(se - ss).TotalMinutes - sh.Break;
                        var pct = len <= 0 ? 100 : 100.0 * worked / len;
                        status = pct >= s.PresentPct ? "PRESENT" : pct >= s.HalfPct ? "HALF" : lv is not null ? "LEAVE" : "ABSENT";
                        if (lv is not null && status == "PRESENT" && lv.HalfDay is null) remark = "Worked on a day of leave";
                        if (lv?.HalfDay is not null && status is "PRESENT" or "HALF") status = "HALF";
                        var lt = (int)(inAt.Value - ss).TotalMinutes; if (lt > sh.Grace) late = lt;
                        var er = (int)(se - outAt.Value).TotalMinutes; if (er > 0) early = er;
                        if (status == "ABSENT") remark = $"Worked {worked / 60}h {worked % 60:D2}m only";
                    }
                    else { worked = mins; status = "PRESENT"; remark = hol ? "Worked on a holiday" : "Worked on a weekly off"; }
                }
                counts[status] = counts.GetValueOrDefault(status) + 1;
                dt.Rows.Add(e.Id, day, (object?)sh?.Id ?? DBNull.Value, (object?)inAt ?? DBNull.Value, (object?)outAt ?? DBNull.Value,
                    (short)Math.Min(worked, short.MaxValue), (short)Math.Min(late, 1440), (short)Math.Min(early, 1440), status,
                    (object?)(status is "LEAVE" or "HALF" ? lv?.Id : null) ?? DBNull.Value, false, (object?)remark ?? DBNull.Value, w.Username);
            }
        }
        await c.ExecuteAsync("DELETE a FROM hr.Attendance a JOIN #e ON #e.EmployeeId = a.EmployeeId WHERE a.IsManual = 0 AND a.WorkDate BETWEEN @from AND @to", p, tx, commandTimeout: 300);
        using (var bulk = new SqlBulkCopy(c, SqlBulkCopyOptions.CheckConstraints, tx) { DestinationTableName = "hr.Attendance", BulkCopyTimeout = 300, BatchSize = 5000 })
        {
            foreach (DataColumn col in dt.Columns) bulk.ColumnMappings.Add(col.ColumnName, col.ColumnName);
            await bulk.WriteToServerAsync(dt);
        }
        await c.ExecuteAsync("DROP TABLE #e", transaction: tx);
        await tx.CommitAsync();
        return new { employees = emps.Count, days = dt.Rows.Count, kept = manual.Count, counts };
    }

    private const string AttSql = $@"
        SELECT e.EmployeeId AS employeeId, e.EmpCode AS code, {EmpName} AS name, d.Name AS department, dg.Name AS designation,
               a.Status AS status, sh.Code AS shiftCode, sh.Name AS shiftName, CONVERT(char(5), sh.StartTime, 108) AS shiftStart, CONVERT(char(5), sh.EndTime, 108) AS shiftEnd,
               a.InAt AS inAt, a.OutAt AS outAt, a.WorkedMinutes AS worked, a.LateMinutes AS late, a.EarlyMinutes AS early, a.IsManual AS manual, a.Remarks AS remarks, lt.Code AS leaveCode,
               (SELECT COUNT(*) FROM hr.Punch pu WHERE pu.EmployeeId = e.EmployeeId AND pu.PunchAt >= @day AND pu.PunchAt < DATEADD(DAY, 1, @day)) AS punches
          FROM hr.Employee e LEFT JOIN core.Department d ON d.DepartmentId = e.DepartmentId
          LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = e.DesignationCode
          LEFT JOIN hr.Attendance a ON a.EmployeeId = e.EmployeeId AND a.WorkDate = @day
          LEFT JOIN hr.Shift sh ON sh.ShiftId = a.ShiftId
          LEFT JOIN hr.LeaveApplication la ON la.LeaveId = a.LeaveId LEFT JOIN hr.LeaveType lt ON lt.LeaveTypeId = la.LeaveTypeId";

    /// <summary>One day's attendance for a department (or everyone, for HR).</summary>
    public async Task<object> DayAsync(HrCaller w, DateOnly? date, int? departmentId)
    {
        await using var c = await _db.OpenAsync();
        int? dep = departmentId;
        if (!ViewAll(w)) dep = await RosterDeptAsync(c, w, departmentId, false);
        var day = (date ?? TodayIst).ToDateTime(TimeOnly.MinValue);
        var rows = await c.QueryAsync(AttSql + " WHERE e.FacilityId = @f AND e.IsActive = 1 AND (e.DateOfJoining IS NULL OR e.DateOfJoining <= @day) AND (@dep IS NULL OR e.DepartmentId = @dep) ORDER BY d.Name, " + EmpName,
            new { f = w.FacilityId, day, dep });
        return new { date = DateOnly.FromDateTime(day), departmentId = dep, rows };
    }

    /// <summary>A month's muster: each employee's status for every day and the totals. mine = only me.</summary>
    public async Task<object> MusterAsync(HrCaller w, string? month, int? departmentId, bool mine)
    {
        var m = DateOnly.TryParseExact((month ?? "") + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var md) ? md : new DateOnly(TodayIst.Year, TodayIst.Month, 1);
        var end = m.AddMonths(1).AddDays(-1);
        await using var c = await _db.OpenAsync();
        int? dep = departmentId, emp = null;
        if (mine)
        {
            var me = await MeAsync(c, w) ?? throw new Forbidden("Your login is not linked to an employee. Ask HR.");
            emp = me.Id; dep = null;
        }
        else if (!ViewAll(w)) dep = await RosterDeptAsync(c, w, departmentId, false);
        else if (dep is null) throw Invalid("departmentId", "Choose the department");
        var p = new { f = w.FacilityId, dep, emp, from = m.ToDateTime(TimeOnly.MinValue), to = end.ToDateTime(TimeOnly.MinValue) };
        var emps = (await c.QueryAsync($@"SELECT e.EmployeeId AS id, e.EmpCode AS code, {EmpName} AS name, dg.Name AS designation
              FROM hr.Employee e LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = e.DesignationCode
             WHERE {ActiveIn} AND (@dep IS NULL OR e.DepartmentId = @dep) AND (@emp IS NULL OR e.EmployeeId = @emp) ORDER BY {EmpName}", p)).ToList();
        var days = (await c.QueryAsync<(int Emp, DateTime Day, string Status, bool Manual, bool? Paid, short Late, string? LeaveCode)>(@"
            SELECT a.EmployeeId, a.WorkDate, a.Status, a.IsManual, lt.Paid, a.LateMinutes, lt.Code FROM hr.Attendance a JOIN hr.Employee e ON e.EmployeeId = a.EmployeeId
              LEFT JOIN hr.LeaveApplication la ON la.LeaveId = a.LeaveId LEFT JOIN hr.LeaveType lt ON lt.LeaveTypeId = la.LeaveTypeId
             WHERE e.FacilityId = @f AND (@dep IS NULL OR e.DepartmentId = @dep) AND (@emp IS NULL OR e.EmployeeId = @emp) AND a.WorkDate BETWEEN @from AND @to", p)).ToLookup(x => x.Emp);
        var holidays = await c.QueryAsync("SELECT CONVERT(char(10), HolidayDate, 23) AS date, Name AS name FROM hr.Holiday WHERE FacilityId = @f AND HolidayDate BETWEEN @from AND @to", p);
        var rows = emps.Select(e =>
        {
            int id = e.id;
            var map = days[id].ToDictionary(x => DateOnly.FromDateTime(x.Day));
            var cells = new List<object?>();
            decimal pay = 0; int pr = 0, ha = 0, ab = 0, lv = 0, of = 0, ho = 0, mi = 0, lateDays = 0;
            for (var d = m; d <= end; d = d.AddDays(1))
            {
                if (!map.TryGetValue(d, out var x)) { cells.Add(null); continue; }
                cells.Add(new { s = x.Status, m = x.Manual, l = x.LeaveCode, late = x.Late > 0 });
                if (x.Late > 0) lateDays++;
                switch (x.Status)
                {
                    case "PRESENT": pr++; pay += 1; break;
                    case "HALF": ha++; pay += x.Paid == true ? 1 : 0.5m; break;
                    case "LEAVE": lv++; pay += x.Paid == true ? 1 : 0; break;
                    case "OFF": of++; pay += 1; break;
                    case "HOLIDAY": ho++; pay += 1; break;
                    case "MISSING": mi++; break;
                    default: ab++; break;
                }
            }
            return (object)new { id, code = (string)e.code, name = (string)e.name, designation = (string?)e.designation, cells, present = pr, half = ha, absent = ab, leave = lv, off = of, holiday = ho, missing = mi, lateDays, payable = pay };
        }).ToList();
        return new { month = m.ToString("yyyy-MM"), from = m, to = end, departmentId = dep, holidays, rows };
    }

    private static readonly string[] Statuses = { "PRESENT", "HALF", "ABSENT", "OFF", "HOLIDAY", "LEAVE", "MISSING" };
    /// <summary>HR corrects a day (forgot to punch, on duty outside, …). Reset gives the day back to the next working out.</summary>
    public async Task FixDayAsync(HrCaller w, AttendanceFix b)
    {
        NeedManage(w);
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Employee WHERE EmployeeId = @id AND FacilityId = @f", new { id = b.EmployeeId, f = w.FacilityId }) == 0) throw new NotFound("Employee not found");
        var day = b.Date.ToDateTime(TimeOnly.MinValue);
        if (b.Date > TodayIst) throw Invalid("date", "The day has not come yet");
        if (b.Reset)
        {
            await c.ExecuteAsync("UPDATE hr.Attendance SET IsManual = 0, Remarks = N'Correction removed; work out the day again', UpdatedBy = @u, ProcessedAt = SYSUTCDATETIME() WHERE EmployeeId = @id AND WorkDate = @day",
                new { id = b.EmployeeId, day, u = w.Username });
            return;
        }
        var st = (Clean(b.Status, 8) ?? "").ToUpperInvariant();
        if (!Statuses.Contains(st)) throw Invalid("status", "Choose the day's status");
        var why = Clean(b.Remarks, 200) ?? throw Invalid("remarks", "Write why the day is corrected");
        DateTime? Tm(string? s, string f) { if (Clean(s, 5) is null) return null; return Hm(s) is { } t ? day + t : throw Invalid(f, "Enter the time as hh:mm"); }
        var inAt = Tm(b.InAt, "inAt"); var outAt = Tm(b.OutAt, "outAt");
        if (inAt is not null && outAt is not null && outAt < inAt) outAt = outAt.Value.AddDays(1);
        var worked = inAt is not null && outAt is not null ? (int)(outAt.Value - inAt.Value).TotalMinutes : 0;
        await c.ExecuteAsync(@"MERGE hr.Attendance AS t USING (SELECT @id AS EmployeeId, @day AS WorkDate) s ON t.EmployeeId = s.EmployeeId AND t.WorkDate = s.WorkDate
            WHEN MATCHED THEN UPDATE SET Status = @st, InAt = ISNULL(@inAt, t.InAt), OutAt = ISNULL(@outAt, t.OutAt), WorkedMinutes = CASE WHEN @worked > 0 THEN @worked ELSE t.WorkedMinutes END,
                 LateMinutes = CASE WHEN @st = 'PRESENT' THEN 0 ELSE t.LateMinutes END, IsManual = 1, Remarks = @why, UpdatedBy = @u, ProcessedAt = SYSUTCDATETIME()
            WHEN NOT MATCHED THEN INSERT (EmployeeId, WorkDate, InAt, OutAt, WorkedMinutes, Status, IsManual, Remarks, UpdatedBy) VALUES (@id, @day, @inAt, @outAt, @worked, @st, 1, @why, @u);",
            new { id = b.EmployeeId, day, st, inAt, outAt, worked, why, u = w.Username });
    }
}
