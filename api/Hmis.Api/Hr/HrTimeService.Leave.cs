using System.Data;
using Dapper;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Hr;

public sealed record LeaveApply(int? EmployeeId, int LeaveTypeId, DateOnly? From, DateOnly? To, string? HalfDay, string? Reason, string? Contact);
public sealed record LeaveDecide(bool Approve, string? Note);
public sealed record LeaveCancel(string? Reason);
public sealed record LeaveOpeningEdit(int EmployeeId, int LeaveTypeId, int Year, decimal? Opening, decimal? Adjust, string? Note);

public sealed partial class HrTimeService
{
    internal sealed class LeaveTypeRow
    {
        public int Id { get; set; } public string Code { get; set; } = ""; public string Name { get; set; } = ""; public decimal DaysPerYear { get; set; } public string Accrual { get; set; } = "";
        public decimal? CarryForwardMax { get; set; } public decimal? MaxAtOnce { get; set; } public int? NoticeDays { get; set; } public bool HalfDay { get; set; } public bool Paid { get; set; }
        public bool NeedsBalance { get; set; } public bool CountsOffDays { get; set; } public string? GenderCode { get; set; } public bool Active { get; set; } public int Fac { get; set; }
    }
    private const string TypeSql = @"SELECT LeaveTypeId AS Id, Code, Name, DaysPerYear, Accrual, CarryForwardMax, MaxAtOnce, NoticeDays, HalfDay, Paid, NeedsBalance, CountsOffDays, GenderCode, IsActive AS Active, FacilityId AS Fac
          FROM hr.LeaveType";

    internal sealed class LeaveRow { public int Id { get; set; } public int Fac { get; set; } public int Emp { get; set; } public int Type { get; set; } public DateTime From { get; set; } public DateTime To { get; set; } public decimal Days { get; set; } public string Status { get; set; } = ""; public int? Approver { get; set; } public string No { get; set; } = ""; }
    internal sealed class EmpInfo { public int Id { get; set; } public int Fac { get; set; } public string Name { get; set; } = ""; public string EmpCode { get; set; } = ""; public string? Gender { get; set; } public DateTime? Doj { get; set; } public int? ReportsTo { get; set; } public bool Active { get; set; } }
    internal static Task<EmpInfo?> EmpAsync(SqlConnection c, int id, IDbTransaction? tx = null) =>
        c.QuerySingleOrDefaultAsync<EmpInfo>($"SELECT e.EmployeeId AS Id, e.FacilityId AS Fac, {EmpName} AS Name, e.EmpCode, e.GenderCode AS Gender, e.DateOfJoining AS Doj, e.ReportsToEmployeeId AS ReportsTo, e.IsActive AS Active FROM hr.Employee e WHERE e.EmployeeId = @id", new { id }, tx);

    private static decimal Half(decimal x) => Math.Round(x * 2, MidpointRounding.AwayFromZero) / 2;

    /// <summary>Leave earned in a year: YEARLY the year's days (part of it in the joining year), MONTHLY a twelfth for each month completed,
    /// FIXED the full days, NONE nothing (only what HR adds). A month counts from joining if joined by the 15th.</summary>
    private static decimal Earned(LeaveTypeRow t, EmpInfo e, int year)
    {
        if (t.GenderCode is not null && !string.Equals(t.GenderCode, e.Gender, StringComparison.OrdinalIgnoreCase)) return 0;
        var today = TodayIst;
        var doj = e.Doj is { } d ? DateOnly.FromDateTime(d) : new DateOnly(year, 1, 1);
        if (doj.Year > year) return 0;
        var firstMonth = doj.Year < year ? 1 : doj.Day <= 15 ? doj.Month : doj.Month + 1;
        switch (t.Accrual)
        {
            case "YEARLY": return firstMonth > 12 ? 0 : Half(t.DaysPerYear * (13 - firstMonth) / 12m);
            case "MONTHLY":
                var lastDone = year < today.Year ? 12 : year > today.Year ? 0 : today.Month - 1;
                var months = Math.Max(0, lastDone - firstMonth + 1);
                return Half(t.DaysPerYear * months / 12m);
            case "FIXED": return t.DaysPerYear;
            default: return 0;
        }
    }

    internal sealed class Balance
    {
        public int LeaveTypeId { get; set; } public string Code { get; set; } = ""; public string Name { get; set; } = ""; public bool Paid { get; set; } public bool NeedsBalance { get; set; } public bool HalfDay { get; set; }
        public decimal? MaxAtOnce { get; set; } public int? NoticeDays { get; set; } public string Accrual { get; set; } = ""; public decimal DaysPerYear { get; set; } public bool Eligible { get; set; }
        public decimal Opening { get; set; } public decimal Earned { get; set; } public decimal Adjust { get; set; } public decimal Taken { get; set; } public decimal Pending { get; set; }
        public decimal Available => Opening + Earned + Adjust - Taken - Pending;
        public string? Note { get; set; }
    }
    internal static async Task<List<Balance>> BalancesAsync(SqlConnection c, EmpInfo e, int year, IDbTransaction? tx = null)
    {
        var types = (await c.QueryAsync<LeaveTypeRow>(TypeSql + " WHERE FacilityId = @f AND IsActive = 1 ORDER BY SortOrder, Code", new { f = e.Fac }, tx)).ToList();
        var op = (await c.QueryAsync<(int T, decimal O, decimal A, string? N)>("SELECT LeaveTypeId, Opening, Adjust, Note FROM hr.LeaveOpening WHERE EmployeeId = @id AND LeaveYear = @year", new { id = e.Id, year }, tx))
            .ToDictionary(x => x.T);
        var used = (await c.QueryAsync<(int T, string S, decimal D)>(@"SELECT LeaveTypeId, Status, SUM(Days) FROM hr.LeaveApplication WHERE EmployeeId = @id AND YEAR(FromDate) = @year AND Status IN ('APPROVED', 'PENDING')
              GROUP BY LeaveTypeId, Status", new { id = e.Id, year }, tx)).ToList();
        return types.Select(t =>
        {
            op.TryGetValue(t.Id, out var o);
            var eligible = t.GenderCode is null || string.Equals(t.GenderCode, e.Gender, StringComparison.OrdinalIgnoreCase);
            return new Balance
            {
                LeaveTypeId = t.Id, Code = t.Code, Name = t.Name, Paid = t.Paid, NeedsBalance = t.NeedsBalance, HalfDay = t.HalfDay, MaxAtOnce = t.MaxAtOnce, NoticeDays = t.NoticeDays,
                Accrual = t.Accrual, DaysPerYear = t.DaysPerYear, Eligible = eligible, Opening = o.O, Adjust = o.A, Note = o.N, Earned = Earned(t, e, year),
                Taken = used.Where(u => u.T == t.Id && u.S == "APPROVED").Sum(u => u.D), Pending = used.Where(u => u.T == t.Id && u.S == "PENDING").Sum(u => u.D)
            };
        }).ToList();
    }

    /// <summary>Days of leave between two dates: holidays and weekly offs (the roster's, else the weekly off day) are left out unless the leave counts them.</summary>
    private static async Task<decimal> LeaveDaysAsync(SqlConnection c, IDbTransaction tx, EmpInfo e, LeaveTypeRow t, DateOnly from, DateOnly to, string? half)
    {
        if (half is not null) return 0.5m;
        if (t.CountsOffDays) return to.DayNumber - from.DayNumber + 1;
        var s = await SettingAsync(c, e.Fac, tx);
        var p = new { f = e.Fac, id = e.Id, a = from.ToDateTime(TimeOnly.MinValue), z = to.ToDateTime(TimeOnly.MinValue) };
        var hol = (await c.QueryAsync<DateTime>("SELECT HolidayDate FROM hr.Holiday WHERE FacilityId = @f AND HolidayDate BETWEEN @a AND @z", p, tx)).Select(DateOnly.FromDateTime).ToHashSet();
        var ros = (await c.QueryAsync<(DateTime D, int? S)>("SELECT DutyDate, ShiftId FROM hr.Roster WHERE EmployeeId = @id AND DutyDate BETWEEN @a AND @z", p, tx)).ToDictionary(x => DateOnly.FromDateTime(x.D), x => x.S);
        decimal n = 0;
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            if (hol.Contains(d)) continue;
            var off = ros.TryGetValue(d, out var sid) ? sid is null : s.WeeklyOff != 0 && IsoDow(d) == s.WeeklyOff;
            if (!off) n++;
        }
        return n;
    }

    private const string AppSql = $@"
        SELECT la.LeaveId AS id, la.LeaveNo AS leaveNo, la.EmployeeId AS employeeId, e.EmpCode AS code, {EmpName} AS name, d.Name AS department, dg.Name AS designation,
               lt.Code AS leaveCode, lt.Name AS leaveName, la.FromDate AS [from], la.ToDate AS [to], la.HalfDay AS halfDay, la.Days AS days, la.Reason AS reason, la.Contact AS contact,
               la.Status AS status, la.AppliedAt AS appliedAt, ISNULL(ua.DisplayName, la.AppliedBy) AS appliedBy, la.ApproverEmployeeId AS approverId,
               LTRIM(CONCAT(ap.FirstName, ' ', ap.LastName)) AS approver, la.DecidedAt AS decidedAt, ISNULL(ud.DisplayName, la.DecidedBy) AS decidedBy, la.DecisionNote AS decisionNote,
               la.CancelledAt AS cancelledAt, la.CancelReason AS cancelReason
          FROM hr.LeaveApplication la JOIN hr.Employee e ON e.EmployeeId = la.EmployeeId JOIN hr.LeaveType lt ON lt.LeaveTypeId = la.LeaveTypeId
          LEFT JOIN core.Department d ON d.DepartmentId = e.DepartmentId LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = e.DesignationCode
          LEFT JOIN hr.Employee ap ON ap.EmployeeId = la.ApproverEmployeeId
          LEFT JOIN sec.AppUser ua ON ua.Username = la.AppliedBy LEFT JOIN sec.AppUser ud ON ud.Username = la.DecidedBy";

    /// <summary>My leave: balances for the year, my applications, who approves them.</summary>
    public async Task<object> MyLeaveAsync(HrCaller w, int? year, int? employeeId)
    {
        await using var c = await _db.OpenAsync();
        var y = year ?? TodayIst.Year;
        EmpInfo e;
        if (employeeId is { } eid)
        {
            var me = await MeAsync(c, w);
            if (me?.Id != eid && !ViewAll(w)) throw new Forbidden("You can see your own leave only");
            e = await EmpAsync(c, eid) ?? throw new NotFound("Employee not found");
            if (e.Fac != w.FacilityId) throw new NotFound("Employee not found");
        }
        else
        {
            var me = await MeAsync(c, w) ?? throw new Forbidden("Your login is not linked to an employee. Ask HR to link it.");
            e = (await EmpAsync(c, me.Id))!;
        }
        var approver = e.ReportsTo is { } r ? await c.ExecuteScalarAsync<string?>("SELECT LTRIM(CONCAT(FirstName, ' ', LastName)) FROM hr.Employee WHERE EmployeeId = @r", new { r }) : null;
        var apps = await c.QueryAsync(AppSql + " WHERE la.EmployeeId = @id AND (YEAR(la.FromDate) = @y OR la.Status = 'PENDING') ORDER BY la.FromDate DESC, la.LeaveId DESC", new { id = e.Id, y });
        return new
        {
            employee = new { id = e.Id, name = e.Name, code = e.EmpCode, joined = e.Doj, approver = approver ?? "HR" },
            year = y, balances = (await BalancesAsync(c, e, y)).Select(b => new { b.LeaveTypeId, b.Code, b.Name, b.Paid, b.NeedsBalance, b.HalfDay, b.MaxAtOnce, b.NoticeDays, b.Accrual, b.DaysPerYear, b.Eligible,
                b.Opening, b.Earned, b.Adjust, b.Taken, b.Pending, b.Available, b.Note }),
            applications = apps
        };
    }

    public async Task<object> ApplyLeaveAsync(HrCaller w, LeaveApply b)
    {
        var from = b.From ?? throw Invalid("from", "Pick the first day");
        var to = b.To ?? from;
        if (to < from) throw Invalid("to", "The last day is before the first");
        if (from.Year != to.Year) throw Invalid("to", "Apply separately for each calendar year");
        var reason = Clean(b.Reason, 300) ?? throw Invalid("reason", "Write the reason");
        var half = Clean(b.HalfDay, 6)?.ToUpperInvariant();
        if (half is not null && half is not ("FIRST" or "SECOND")) throw Invalid("halfDay", "Choose first or second half");
        if (half is not null && from != to) throw Invalid("halfDay", "A half day is for one day only");
        var contact = Clean(b.Contact, 15);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var me = await MeAsync(c, w, tx);
        int empId;
        bool onBehalf = false;
        if (b.EmployeeId is { } eid && eid != me?.Id) { NeedManage(w); empId = eid; onBehalf = true; }
        else empId = me?.Id ?? throw new Forbidden("Your login is not linked to an employee. Ask HR to link it.");
        var e = await EmpAsync(c, empId, tx);
        if (e is null || e.Fac != w.FacilityId || !e.Active) throw new NotFound("Employee not found");
        await c.ExecuteAsync("SELECT EmployeeId FROM hr.Employee WITH (UPDLOCK) WHERE EmployeeId = @id", new { id = e.Id }, tx);
        var t = await c.QuerySingleOrDefaultAsync<LeaveTypeRow>(TypeSql + " WHERE LeaveTypeId = @id", new { id = b.LeaveTypeId }, tx);
        if (t is null || t.Fac != w.FacilityId || !t.Active) throw Invalid("leaveTypeId", "Choose the kind of leave");
        if (t.GenderCode is not null && !string.Equals(t.GenderCode, e.Gender, StringComparison.OrdinalIgnoreCase)) throw Invalid("leaveTypeId", $"{t.Name} is not for this employee");
        if (half is not null && !t.HalfDay) throw Invalid("halfDay", $"{t.Name} cannot be taken for half a day");
        if (e.Doj is { } doj && from < DateOnly.FromDateTime(doj)) throw Invalid("from", "That is before the joining date");
        if (!onBehalf && !Manage(w))
        {
            if (from < TodayIst.AddDays(-7)) throw Invalid("from", "Leave more than 7 days back must be entered by HR");
            if (t.NoticeDays is { } nd && nd > 0 && from.DayNumber - TodayIst.DayNumber < nd) throw Invalid("from", $"{t.Name} must be applied {nd} days ahead");
        }
        var days = await LeaveDaysAsync(c, tx, e, t, from, to, half);
        if (days <= 0) throw Invalid("to", "These days are all holidays or weekly offs");
        if (t.MaxAtOnce is { } mx && days > mx) throw Invalid("to", $"{t.Name} is at most {mx:0.#} days at a time");
        var clash = await c.QuerySingleOrDefaultAsync<string?>(@"SELECT TOP 1 LeaveNo FROM hr.LeaveApplication WHERE EmployeeId = @id AND Status IN ('PENDING', 'APPROVED') AND FromDate <= @z AND ToDate >= @a",
            new { id = e.Id, a = from.ToDateTime(TimeOnly.MinValue), z = to.ToDateTime(TimeOnly.MinValue) }, tx);
        if (clash is not null) throw new OpdConflict($"Leave {clash} already covers some of these days");
        if (t.NeedsBalance)
        {
            var bal = (await BalancesAsync(c, e, from.Year, tx)).First(x => x.LeaveTypeId == t.Id);
            if (bal.Available < days) throw Invalid("leaveTypeId", $"Only {bal.Available:0.#} days of {t.Name} are left");
        }
        var no = await NextAsync(c, tx, "HRLEAVE", "LV");
        var id = await c.ExecuteScalarAsync<int>(@"INSERT hr.LeaveApplication (LeaveNo, FacilityId, EmployeeId, LeaveTypeId, FromDate, ToDate, HalfDay, Days, Reason, Contact, ApproverEmployeeId, AppliedBy)
            OUTPUT INSERTED.LeaveId VALUES (@no, @f, @emp, @type, @a, @z, @half, @days, @reason, @contact, @appr, @u)",
            new { no, f = w.FacilityId, emp = e.Id, type = t.Id, a = from.ToDateTime(TimeOnly.MinValue), z = to.ToDateTime(TimeOnly.MinValue), half, days, reason, contact, appr = e.ReportsTo, u = w.Username }, tx);
        await tx.CommitAsync();
        return new { id, leaveNo = no, days };
    }

    /// <summary>Applications: approve = waiting for me (my team; HR also sees those with no reporting officer); all = HR and viewers.</summary>
    public async Task<object> LeaveListAsync(HrCaller w, string? scope, string? status, int? departmentId, DateOnly? from, DateOnly? to)
    {
        await using var c = await _db.OpenAsync();
        var me = await MeAsync(c, w);
        var st = Clean(status, 10)?.ToUpperInvariant();
        if (scope == "all")
        {
            if (!ViewAll(w)) throw new Forbidden("You can see your team's leave only");
            var a = (from ?? TodayIst.AddDays(-30)).ToDateTime(TimeOnly.MinValue); var z = (to ?? TodayIst.AddDays(60)).ToDateTime(TimeOnly.MinValue);
            return await c.QueryAsync(AppSql + @" WHERE la.FacilityId = @f AND (@st IS NULL OR la.Status = @st) AND (@dep IS NULL OR e.DepartmentId = @dep) AND la.FromDate <= @z AND la.ToDate >= @a
                 ORDER BY la.FromDate DESC, la.LeaveId DESC", new { f = w.FacilityId, st, dep = departmentId, a, z });
        }
        return await c.QueryAsync(AppSql + @" WHERE la.FacilityId = @f AND la.Status = ISNULL(@st, 'PENDING')
               AND (la.ApproverEmployeeId = @me OR (@hr = 1 AND la.ApproverEmployeeId IS NULL))
               AND la.EmployeeId <> ISNULL(@me, 0)
             ORDER BY la.FromDate, la.LeaveId", new { f = w.FacilityId, st, me = me?.Id, hr = Manage(w) ? 1 : 0 });
    }

    public async Task<object> DecideLeaveAsync(HrCaller w, int id, LeaveDecide b)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var me = await MeAsync(c, w, tx);
        var la = await c.QuerySingleOrDefaultAsync<LeaveRow>(
            "SELECT LeaveId AS Id, FacilityId AS Fac, EmployeeId AS Emp, LeaveTypeId AS Type, FromDate AS [From], ToDate AS [To], Days, Status, ApproverEmployeeId AS Approver, LeaveNo AS No FROM hr.LeaveApplication WITH (UPDLOCK) WHERE LeaveId = @id", new { id }, tx);
        if (la is null || la.Fac != w.FacilityId) throw new NotFound("Leave application not found");
        if (la.Status != "PENDING") throw new OpdConflict($"Leave {la.No} is already {la.Status.ToLowerInvariant()}");
        if (me?.Id == la.Emp) throw new Forbidden("You cannot decide your own leave");
        if (!(la.Approver is { } ap && me?.Id == ap) && !Manage(w)) throw new Forbidden("This leave goes to the employee's reporting officer");
        var note = Clean(b.Note, 300);
        if (!b.Approve && note is null) throw Invalid("note", "Write why the leave is not approved");
        if (b.Approve)
        {
            var e = (await EmpAsync(c, la.Emp, tx))!;
            var t = (await c.QuerySingleAsync<LeaveTypeRow>(TypeSql + " WHERE LeaveTypeId = @id", new { id = la.Type }, tx));
            if (t.NeedsBalance)
            {
                var bal = (await BalancesAsync(c, e, la.From.Year, tx)).First(x => x.LeaveTypeId == t.Id);
                if (bal.Available < 0) throw new OpdConflict($"Only {bal.Available + la.Days:0.#} days of {t.Name} are left");
            }
        }
        await c.ExecuteAsync("UPDATE hr.LeaveApplication SET Status = @st, DecidedAt = SYSUTCDATETIME(), DecidedBy = @u, DecisionNote = @note WHERE LeaveId = @id",
            new { id, st = b.Approve ? "APPROVED" : "REJECTED", u = w.Username, note }, tx);
        if (b.Approve)
            await c.ExecuteAsync(@"UPDATE hr.Attendance SET Status = 'LEAVE', LeaveId = @id, Remarks = N'Leave approved', ProcessedAt = SYSUTCDATETIME(), UpdatedBy = @u
                 WHERE EmployeeId = @emp AND WorkDate BETWEEN @a AND @z AND IsManual = 0 AND Status IN ('ABSENT', 'MISSING')", new { id, emp = la.Emp, a = la.From, z = la.To, u = w.Username }, tx);
        await tx.CommitAsync();
        return new { id, status = b.Approve ? "APPROVED" : "REJECTED" };
    }

    public async Task CancelLeaveAsync(HrCaller w, int id, LeaveCancel b)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var me = await MeAsync(c, w, tx);
        var la = await c.QuerySingleOrDefaultAsync<(int Id, int Fac, int Emp, DateTime From, string Status, string No)>(
            "SELECT LeaveId, FacilityId, EmployeeId, FromDate, Status, LeaveNo FROM hr.LeaveApplication WITH (UPDLOCK) WHERE LeaveId = @id", new { id }, tx);
        if (la.Id == 0 || la.Fac != w.FacilityId) throw new NotFound("Leave application not found");
        if (la.Status is not ("PENDING" or "APPROVED")) throw new OpdConflict($"Leave {la.No} is {la.Status.ToLowerInvariant()}");
        var why = Clean(b.Reason, 300) ?? throw Invalid("reason", "Write why the leave is cancelled");
        if (!Manage(w))
        {
            if (me?.Id != la.Emp) throw new Forbidden("You can cancel your own leave only");
            if (la.Status == "APPROVED" && DateOnly.FromDateTime(la.From) <= TodayIst) throw new OpdConflict("The leave has started. Ask HR to cancel it.");
        }
        await c.ExecuteAsync("UPDATE hr.LeaveApplication SET Status = 'CANCELLED', CancelledAt = SYSUTCDATETIME(), CancelledBy = @u, CancelReason = @why WHERE LeaveId = @id", new { id, u = w.Username, why }, tx);
        await c.ExecuteAsync(@"UPDATE hr.Attendance SET Status = 'ABSENT', LeaveId = NULL, Remarks = N'Leave cancelled; work out the day again', ProcessedAt = SYSUTCDATETIME(), UpdatedBy = @u
             WHERE LeaveId = @id AND IsManual = 0", new { id, u = w.Username }, tx);
        await tx.CommitAsync();
    }

    /// <summary>HR sets the balance brought forward and any adjustment (comp-off credited, correction) for a year.</summary>
    public async Task SaveOpeningAsync(HrCaller w, LeaveOpeningEdit b)
    {
        NeedManage(w);
        if (b.Year < 2000 || b.Year > TodayIst.Year + 1) throw Invalid("year", "Check the year");
        var op = b.Opening ?? 0; var adj = b.Adjust ?? 0;
        if (op < 0 || op > 999 || adj < -999 || adj > 999 || op * 2 != Math.Floor(op * 2) || adj * 2 != Math.Floor(adj * 2)) throw Invalid("opening", "Use whole or half days");
        var note = Clean(b.Note, 200);
        if (adj != 0 && note is null) throw Invalid("note", "Write why the balance is adjusted");
        await using var c = await _db.OpenAsync();
        var e = await EmpAsync(c, b.EmployeeId);
        if (e is null || e.Fac != w.FacilityId) throw new NotFound("Employee not found");
        var t = await c.QuerySingleOrDefaultAsync<LeaveTypeRow>(TypeSql + " WHERE LeaveTypeId = @id", new { id = b.LeaveTypeId });
        if (t is null || t.Fac != w.FacilityId) throw Invalid("leaveTypeId", "Choose the kind of leave");
        if (t.CarryForwardMax is { } cf && op > cf) throw Invalid("opening", $"At most {cf:0.#} days of {t.Name} can be carried forward");
        await c.ExecuteAsync(@"MERGE hr.LeaveOpening AS x USING (SELECT @e AS EmployeeId, @t AS LeaveTypeId, @y AS LeaveYear) s ON x.EmployeeId = s.EmployeeId AND x.LeaveTypeId = s.LeaveTypeId AND x.LeaveYear = s.LeaveYear
            WHEN MATCHED THEN UPDATE SET Opening = @op, Adjust = @adj, Note = @note, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
            WHEN NOT MATCHED THEN INSERT (EmployeeId, LeaveTypeId, LeaveYear, Opening, Adjust, Note, UpdatedBy) VALUES (@e, @t, @y, @op, @adj, @note, @u);",
            new { e = e.Id, t = t.Id, y = (short)b.Year, op, adj, note, u = w.Username });
    }
}
