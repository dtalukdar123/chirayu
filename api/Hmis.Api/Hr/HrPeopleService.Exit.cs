using Dapper;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Hr;

public sealed record SeparationCreate(int? EmployeeId, string? Kind, DateOnly? SubmittedOn, string? Reason, DateOnly? RequestedLastDay);
public sealed record SeparationAccept(DateOnly? LastWorkingDay, bool? NoticeWaived, string? Note);
public sealed record SeparationNote(string? Note);
public sealed record ExitInterview(string? Reason, List<int>? Ratings, string? Comments, bool? WouldRejoin);
public sealed record NoDuesClear(bool Cleared, decimal? Recovery, string? Note);
public sealed record SettlementOther(decimal? OtherEarn, decimal? OtherDed, string? OtherNote);
public sealed record SettlementPaid(DateOnly? PaidOn, string? Reference);

public sealed partial class HrPeopleService
{
    public static readonly string[] NoDuesAreas = { "DEPT", "IT", "STORES", "LIBRARY", "FINANCE", "ADMIN", "HR" };
    private static readonly string[] SepKinds = { "RESIGNATION", "TERMINATION", "RETIREMENT", "CONTRACT_END", "DEATH", "ABSCONDING" };
    private static readonly string[] ExitReasons = { "BETTER_PAY", "HIGHER_STUDY", "RELOCATION", "FAMILY", "HEALTH", "WORKLOAD", "MANAGER", "GROWTH", "RETIREMENT", "OTHER" };
    private static decimal R0(decimal x) => Math.Round(x, 0, MidpointRounding.AwayFromZero);

    private const string SepSql = $@"
        SELECT s.SeparationId AS id, s.SepNo AS sepNo, s.Kind AS kind, s.EmployeeId AS employeeId, e.EmpCode AS code, {EmpName} AS name, d.Name AS department, dg.Name AS designation,
               e.DateOfJoining AS joined, e.ReportsToEmployeeId AS reportsToId, LTRIM(CONCAT(m.FirstName, ' ', m.LastName)) AS reportsTo, s.SubmittedOn AS submittedOn, s.Reason AS reason,
               s.RequestedLastDay AS requestedLastDay, s.NoticeDays AS noticeDays, s.NoticeWaived AS noticeWaived, s.LastWorkingDay AS lastWorkingDay, s.Status AS status,
               s.AcceptedAt AS acceptedAt, ISNULL(ua.DisplayName, s.AcceptedBy) AS acceptedBy, s.AcceptNote AS acceptNote, s.RelievedAt AS relievedAt, ISNULL(ur.DisplayName, s.RelievedBy) AS relievedBy,
               s.ExitReason AS exitReason, s.ExitRatings AS exitRatings, s.ExitComments AS exitComments, s.WouldRejoin AS wouldRejoin, s.ExitAt AS exitAt,
               (SELECT COUNT(*) FROM hr.NoDues n WHERE n.SeparationId = s.SeparationId) AS noDuesTotal,
               (SELECT COUNT(*) FROM hr.NoDues n WHERE n.SeparationId = s.SeparationId AND n.Cleared = 1) AS noDuesCleared,
               st.Status AS settlementStatus, st.NetPayable AS netPayable, s.CreatedAt AS createdAt
          FROM hr.Separation s JOIN hr.Employee e ON e.EmployeeId = s.EmployeeId {EmpJoin}
          LEFT JOIN hr.Employee m ON m.EmployeeId = e.ReportsToEmployeeId LEFT JOIN hr.Settlement st ON st.SeparationId = s.SeparationId
          LEFT JOIN sec.AppUser ua ON ua.Username = s.AcceptedBy LEFT JOIN sec.AppUser ur ON ur.Username = s.RelievedBy";

    /// <summary>all: HR; mine: my own; nodues: exits with no-dues waiting for my area (or my team's department clearance).</summary>
    public async Task<object> SeparationsAsync(HrCaller w, string? scope, string? status)
    {
        await using var c = await _db.OpenAsync();
        var me = await MeAsync(c, w);
        if (scope == "all")
        {
            NeedView(w);
            return await c.QueryAsync(SepSql + " WHERE s.FacilityId = @f AND (@st IS NULL OR s.Status = @st) ORDER BY CASE s.Status WHEN 'SUBMITTED' THEN 0 WHEN 'ACCEPTED' THEN 1 ELSE 2 END, s.SeparationId DESC",
                new { f = w.FacilityId, st = Clean(status, 9)?.ToUpperInvariant() });
        }
        if (scope == "nodues")
        {
            var areas = Manage(w) ? NoDuesAreas : w.Can("hr.nodues") ? NoDuesAreas.Where(a => a is not ("DEPT" or "HR")).ToArray() : Array.Empty<string>();
            return await c.QueryAsync(SepSql + @" WHERE s.FacilityId = @f AND s.Status = 'ACCEPTED' AND EXISTS (SELECT 1 FROM hr.NoDues n WHERE n.SeparationId = s.SeparationId AND n.Cleared = 0
                   AND (n.Area IN @areas OR (n.Area = 'DEPT' AND e.ReportsToEmployeeId = @me))) ORDER BY s.LastWorkingDay", new { f = w.FacilityId, areas, me });
        }
        if (me is null) throw new Forbidden("Your login is not linked to an employee. Ask HR to link it.");
        return await c.QueryAsync(SepSql + " WHERE s.EmployeeId = @me ORDER BY s.SeparationId DESC", new { me });
    }

    private async Task<dynamic> SepOneAsync(SqlConnection c, SqlTransaction? tx, int id, HrCaller w)
    {
        dynamic? s = await c.QuerySingleOrDefaultAsync(SepSql + " WHERE s.SeparationId = @id AND s.FacilityId = @f", new { id, f = w.FacilityId }, tx);
        if (s == null) throw new NotFound("Exit not found");
        return s;
    }

    public async Task<object> SeparationAsync(HrCaller w, int id)
    {
        await using var c = await _db.OpenAsync();
        var s = await SepOneAsync(c, null, id, w);
        var me = await MeAsync(c, w);
        int emp = s.employeeId; int? rep = s.reportsToId;
        var nodues = w.Can("hr.nodues");
        if (!View(w) && me != emp && me != rep && !nodues) throw new Forbidden("You cannot see this exit");
        var dues = await c.QueryAsync(@"SELECT n.Area AS area, n.Cleared AS cleared, n.Recovery AS recovery, n.Note AS note, n.ClearedAt AS clearedAt, ISNULL(u.DisplayName, n.ClearedBy) AS clearedBy
              FROM hr.NoDues n LEFT JOIN sec.AppUser u ON u.Username = n.ClearedBy WHERE n.SeparationId = @id", new { id });
        var settle = View(w) || me == emp ? await c.QuerySingleOrDefaultAsync(@"SELECT Status AS status, MonthlyGross AS monthlyGross, Basic AS basic, SalaryDays AS salaryDays, SalaryAmount AS salaryAmount,
                LeaveDays AS leaveDays, LeaveEncash AS leaveEncash, ServiceYears AS serviceYears, Gratuity AS gratuity, NoticeShortDays AS noticeShortDays, NoticeRecovery AS noticeRecovery,
                LoanRecovery AS loanRecovery, NoDuesRecovery AS noDuesRecovery, OtherEarn AS otherEarn, OtherDed AS otherDed, OtherNote AS otherNote, NetPayable AS netPayable, Notes AS notes,
                ComputedAt AS computedAt, ApprovedAt AS approvedAt, ApprovedBy AS approvedBy, PaidOn AS paidOn, PaidRef AS paidRef FROM hr.Settlement WHERE SeparationId = @id", new { id }) : null;
        var loans = View(w) ? await c.ExecuteScalarAsync<decimal>(@"SELECT ISNULL(SUM(ln.Amount - ISNULL((SELECT SUM(l.Amount) FROM hr.PaySlipLine l JOIN hr.PaySlip p ON p.SlipId = l.SlipId JOIN hr.PayRun r ON r.RunId = p.RunId
                  WHERE l.Source = 'LOAN' AND l.RefId = ln.LoanId AND r.Status <> 'DRAFT'), 0)), 0) FROM hr.Loan ln WHERE ln.EmployeeId = @emp AND ln.Status = 'ACTIVE'", new { emp }) : 0m;
        return new
        {
            separation = s, noDues = dues, settlement = settle, loanBalance = loans,
            can = new { manage = Manage(w), own = me == emp, clearDept = Manage(w) || (rep is not null && me == rep), clearOther = Manage(w) || nodues }
        };
    }

    public async Task<object> SubmitAsync(HrCaller w, SeparationCreate b)
    {
        var kind = (Clean(b.Kind, 12) ?? "RESIGNATION").ToUpperInvariant();
        if (!SepKinds.Contains(kind)) throw Invalid("kind", "Choose the kind of exit");
        var reason = Clean(b.Reason, 500) ?? throw Invalid("reason", "Write the reason");
        var sub = b.SubmittedOn ?? TodayIst;
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var me = await MeAsync(c, w, tx);
        int emp;
        if (b.EmployeeId is { } eid && eid != me) { NeedManage(w); emp = eid; }
        else
        {
            emp = me ?? throw new Forbidden("Your login is not linked to an employee. Ask HR to link it.");
            if (kind != "RESIGNATION") NeedManage(w);
            sub = TodayIst;
        }
        await EmpAsync(c, tx, emp, w.FacilityId);
        if (sub > TodayIst) throw Invalid("submittedOn", "The date is in the future");
        if (b.RequestedLastDay is { } rl && rl < sub) throw Invalid("requestedLastDay", "The last day is before the date of resignation");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Separation WHERE EmployeeId = @emp AND Status IN ('SUBMITTED', 'ACCEPTED')", new { emp }, tx) > 0)
            throw new OpdConflict("An exit for this employee is already in progress");
        var notice = kind == "RESIGNATION" ? await c.ExecuteScalarAsync<int?>("SELECT NoticeDays FROM hr.TimeSetting WHERE FacilityId = @f", new { f = w.FacilityId }, tx) ?? 30 : 0;
        var no = await NextAsync(c, tx, "HRSEP", "SP");
        var id = await c.ExecuteScalarAsync<int>(@"INSERT hr.Separation (SepNo, FacilityId, EmployeeId, Kind, SubmittedOn, Reason, RequestedLastDay, NoticeDays, CreatedBy) OUTPUT INSERTED.SeparationId
            VALUES (@no, @f, @emp, @kind, @sub, @reason, @rl, @notice, @u)", new { no, f = w.FacilityId, emp, kind, sub = Dt(sub), reason, rl = b.RequestedLastDay is { } x ? Dt(x) : (DateTime?)null, notice, u = w.Username }, tx);
        await tx.CommitAsync();
        return new { id, sepNo = no, noticeDays = notice, noticeEnds = sub.AddDays(notice) };
    }

    private async Task<(int Id, int Emp, string Status, string Kind, DateTime Sub, DateTime? Lwd, int Notice, bool Waived)> SepRowAsync(SqlConnection c, SqlTransaction tx, int id, int fac)
    {
        var s = await c.QuerySingleOrDefaultAsync<SepRow>(@"SELECT SeparationId AS Id, FacilityId AS Fac, EmployeeId AS Emp, Status, Kind, SubmittedOn AS Sub, LastWorkingDay AS Lwd, NoticeDays AS Notice, NoticeWaived AS Waived
              FROM hr.Separation WITH (UPDLOCK) WHERE SeparationId = @id", new { id }, tx);
        if (s is null || s.Fac != fac) throw new NotFound("Exit not found");
        return (s.Id, s.Emp, s.Status, s.Kind, s.Sub, s.Lwd, s.Notice, s.Waived);
    }
    private sealed class SepRow { public int Id { get; set; } public int Fac { get; set; } public int Emp { get; set; } public string Status { get; set; } = ""; public string Kind { get; set; } = ""; public DateTime Sub { get; set; } public DateTime? Lwd { get; set; } public int Notice { get; set; } public bool Waived { get; set; } }

    public async Task AcceptAsync(HrCaller w, int id, SeparationAccept b)
    {
        NeedManage(w);
        var lwd = b.LastWorkingDay ?? throw Invalid("lastWorkingDay", "Give the last working day");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var s = await SepRowAsync(c, tx, id, w.FacilityId);
        if (s.Status != "SUBMITTED") throw new OpdConflict("This exit is not waiting for acceptance");
        if (lwd < DateOnly.FromDateTime(s.Sub)) throw Invalid("lastWorkingDay", "The last working day is before the resignation");
        var waived = b.NoticeWaived ?? false;
        var short_ = s.Notice - (lwd.DayNumber - DateOnly.FromDateTime(s.Sub).DayNumber);
        var note = Clean(b.Note, 300);
        if (short_ > 0 && waived && note is null) throw Invalid("note", "Write why the notice is waived");
        await c.ExecuteAsync("UPDATE hr.Separation SET Status = 'ACCEPTED', LastWorkingDay = @lwd, NoticeWaived = @waived, AcceptedAt = SYSUTCDATETIME(), AcceptedBy = @u, AcceptNote = @note WHERE SeparationId = @id",
            new { id, lwd = Dt(lwd), waived, note, u = w.Username }, tx);
        await c.ExecuteAsync("INSERT hr.NoDues (SeparationId, Area) VALUES (@id, @a)", NoDuesAreas.Select(a => new { id, a }), tx);
        await tx.CommitAsync();
    }

    /// <summary>The employee withdraws (before the last day), or HR does not accept / withdraws it on their behalf.</summary>
    public async Task WithdrawAsync(HrCaller w, int id, SeparationNote b, bool reject)
    {
        var note = Clean(b.Note, 300) ?? throw Invalid("note", reject ? "Write why it is not accepted" : "Write why it is withdrawn");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var s = await SepRowAsync(c, tx, id, w.FacilityId);
        if (reject) { NeedManage(w); if (s.Status != "SUBMITTED") throw new OpdConflict("Only an exit waiting for acceptance can be refused"); }
        else
        {
            if (!Manage(w) && await MeAsync(c, w, tx) != s.Emp) throw new Forbidden("You can withdraw your own resignation only");
            if (s.Status is not ("SUBMITTED" or "ACCEPTED")) throw new OpdConflict("This exit is closed");
            if (s.Status == "ACCEPTED" && !Manage(w) && s.Lwd is { } l && DateOnly.FromDateTime(l) < TodayIst) throw new OpdConflict("Your last working day is past. Ask HR.");
            if (await c.ExecuteScalarAsync<string?>("SELECT Status FROM hr.Settlement WHERE SeparationId = @id", new { id }, tx) is "APPROVED" or "PAID") throw new OpdConflict("The full and final settlement is approved");
        }
        await c.ExecuteAsync(@"DELETE hr.Settlement WHERE SeparationId = @id; DELETE hr.NoDues WHERE SeparationId = @id;
            UPDATE hr.Separation SET Status = @st, AcceptNote = LEFT(CONCAT(AcceptNote + N'; ', @note), 300) WHERE SeparationId = @id;", new { id, st = reject ? "REJECTED" : "WITHDRAWN", note }, tx);
        await tx.CommitAsync();
    }

    public async Task ExitInterviewAsync(HrCaller w, int id, ExitInterview b)
    {
        var reason = (Clean(b.Reason, 12) ?? "").ToUpperInvariant();
        if (!ExitReasons.Contains(reason)) throw Invalid("reason", "Choose the main reason for leaving");
        if (b.Ratings is not { Count: 5 } r || r.Any(x => x is < 1 or > 5)) throw Invalid("ratings", "Rate all five, 1 to 5");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var s = await SepRowAsync(c, tx, id, w.FacilityId);
        if (!Manage(w) && await MeAsync(c, w, tx) != s.Emp) throw new Forbidden("Only HR or the employee fills the exit interview");
        if (s.Status is not ("ACCEPTED" or "RELIEVED")) throw new OpdConflict("The exit is not accepted");
        await c.ExecuteAsync("UPDATE hr.Separation SET ExitReason = @reason, ExitRatings = @r, ExitComments = @com, WouldRejoin = @rejoin, ExitAt = SYSUTCDATETIME(), ExitBy = @u WHERE SeparationId = @id",
            new { id, reason, r = string.Join(",", r), com = Clean(b.Comments, 1000), rejoin = b.WouldRejoin, u = w.Username }, tx);
        await tx.CommitAsync();
    }

    public async Task ClearAsync(HrCaller w, int id, string area, NoDuesClear b)
    {
        area = (area ?? "").ToUpperInvariant();
        if (!NoDuesAreas.Contains(area)) throw Invalid("area", "Unknown area");
        if (b.Recovery is < 0 or > 10_000_000) throw Invalid("recovery", "Check the amount to recover");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var s = await SepRowAsync(c, tx, id, w.FacilityId);
        if (s.Status != "ACCEPTED") throw new OpdConflict("No-dues are cleared while the exit is accepted and not yet relieved");
        var me = await MeAsync(c, w, tx);
        var rep = await c.ExecuteScalarAsync<int?>("SELECT ReportsToEmployeeId FROM hr.Employee WHERE EmployeeId = @e", new { e = s.Emp }, tx);
        var ok = Manage(w) || (area == "DEPT" ? rep is not null && me == rep : area != "HR" && w.Can("hr.nodues"));
        if (!ok) throw new Forbidden(area == "DEPT" ? "The reporting officer clears the department" : "You cannot clear this area");
        var rec = b.Recovery ?? 0;
        if (rec > 0 && Clean(b.Note, 300) is null) throw Invalid("note", "Write what is to be recovered");
        if (await c.ExecuteScalarAsync<string?>("SELECT Status FROM hr.Settlement WHERE SeparationId = @id", new { id }, tx) is "APPROVED" or "PAID") throw new OpdConflict("The settlement is approved");
        await c.ExecuteAsync("UPDATE hr.NoDues SET Cleared = @cl, Recovery = @rec, Note = @note, ClearedAt = CASE WHEN @cl = 1 THEN SYSUTCDATETIME() END, ClearedBy = CASE WHEN @cl = 1 THEN @u END WHERE SeparationId = @id AND Area = @area",
            new { id, area, cl = b.Cleared, rec, note = Clean(b.Note, 300), u = w.Username }, tx);
        await tx.CommitAsync();
    }

    /// <summary>Works out the full and final: salary for the last month's days (unless that month's payroll is locked), earned leave encashed on basic/30,
    /// gratuity (15/26 of basic for each year, after five years, or on death), notice not served, loans and no-dues to recover. HR's other lines are kept.</summary>
    public async Task<object> ComputeSettlementAsync(HrCaller w, int id)
    {
        NeedManage(w);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var s = await SepRowAsync(c, tx, id, w.FacilityId);
        if (s.Status != "ACCEPTED" || s.Lwd is null) throw new OpdConflict("Accept the exit with a last working day first");
        var old = await c.QuerySingleOrDefaultAsync<(string Status, decimal OE, decimal OD, string? ON)>("SELECT Status, OtherEarn, OtherDed, OtherNote FROM hr.Settlement WHERE SeparationId = @id", new { id }, tx);
        if (old.Status is "APPROVED" or "PAID") throw new OpdConflict("The settlement is already approved");
        var lwd = DateOnly.FromDateTime(s.Lwd.Value);
        var empInfo = await HrTimeService.EmpAsync(c, s.Emp, tx) ?? throw new NotFound("Employee not found");
        var doj = empInfo.Doj is { } dj ? DateOnly.FromDateTime(dj) : lwd;
        var pay = await c.QuerySingleOrDefaultAsync<(int Id, decimal Gross)>("SELECT TOP 1 EmpPayId, MonthlyGross FROM hr.EmpPay WHERE EmployeeId = @e AND EffectiveFrom <= @l ORDER BY EffectiveFrom DESC", new { e = s.Emp, l = Dt(lwd) }, tx);
        var notes = new List<string>();
        if (pay.Id == 0) notes.Add("No salary set: salary, leave and gratuity are nil");
        var basic = pay.Id == 0 ? 0 : await c.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(l.Amount), 0) FROM hr.EmpPayLine l JOIN hr.PayComponent p ON p.ComponentId = l.ComponentId WHERE l.EmpPayId = @id AND p.Code = 'BASIC'", new { id = pay.Id }, tx);
        var gross = pay.Gross;
        // salary for the last month
        var m = new DateOnly(lwd.Year, lwd.Month, 1);
        var basis = await c.ExecuteScalarAsync<string?>("SELECT DaysBasis FROM hr.PaySetting WHERE FacilityId = @f", new { f = w.FacilityId }, tx) ?? "ACTUAL";
        var dim = basis == "FIXED30" ? 30 : m.AddMonths(1).AddDays(-1).Day;
        decimal salDays = 0;
        var paidMonth = await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM hr.PaySlip p JOIN hr.PayRun r ON r.RunId = p.RunId WHERE p.EmployeeId = @e AND r.PayMonth = @m AND r.Status <> 'DRAFT'", new { e = s.Emp, m = Dt(m) }, tx);
        if (paidMonth > 0) notes.Add($"{m:MMMM yyyy} is paid in the payroll");
        else
        {
            var first = doj > m ? doj : m;
            salDays = Math.Min(dim, lwd.DayNumber - first.DayNumber + 1);
            var lop = await c.ExecuteScalarAsync<decimal>(@"SELECT ISNULL(SUM(CASE WHEN a.Status = 'ABSENT' THEN 1 WHEN a.Status = 'HALF' AND ISNULL(lt.Paid, 0) = 0 THEN 0.5
                    WHEN a.Status = 'LEAVE' AND lt.Paid = 0 THEN CASE WHEN la.HalfDay IS NULL THEN 1 ELSE 0.5 END ELSE 0 END), 0)
                  FROM hr.Attendance a LEFT JOIN hr.LeaveApplication la ON la.LeaveId = a.LeaveId LEFT JOIN hr.LeaveType lt ON lt.LeaveTypeId = la.LeaveTypeId
                 WHERE a.EmployeeId = @e AND a.WorkDate BETWEEN @a AND @z", new { e = s.Emp, a = Dt(first), z = Dt(lwd) }, tx);
            salDays = Math.Max(0, salDays - lop);
            var before = m.AddMonths(-1);
            if (doj < m && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.PaySlip p JOIN hr.PayRun r ON r.RunId = p.RunId WHERE p.EmployeeId = @e AND r.PayMonth = @m AND r.Status <> 'DRAFT'", new { e = s.Emp, m = Dt(before) }, tx) == 0)
                notes.Add($"{before:MMMM yyyy} is not in a locked payroll: pay it there or add it below");
        }
        var salary = R0(gross * salDays / dim);
        // earned leave
        var bal = (await HrTimeService.BalancesAsync(c, empInfo, lwd.Year, tx)).FirstOrDefault(x => x.Code == "EL");
        var leaveDays = bal is null ? 0 : Math.Max(0, bal.Available);
        var encash = R0(basic / 30 * leaveDays);
        // gratuity
        var totalDays = lwd.DayNumber - doj.DayNumber + 1;
        var years = Math.Round(totalDays / 365.25m, 2);
        var whole = (int)Math.Floor(totalDays / 365.25m);
        var part = totalDays / 365.25m - whole;
        var gYears = whole + (part >= 0.5m ? 1 : 0);
        var eligible = totalDays >= 4 * 365 + 240 || s.Kind == "DEATH";
        var gratuity = eligible ? Math.Min(2_000_000, R0(basic * 15 / 26 * gYears)) : 0;
        if (!eligible) notes.Add("Less than five years of service: no gratuity");
        // notice
        var served = lwd.DayNumber - DateOnly.FromDateTime(s.Sub).DayNumber;
        var shortDays = s.Kind == "RESIGNATION" && !s.Waived ? Math.Max(0, s.Notice - served) : 0;
        var notice = R0(gross / 30 * shortDays);
        var loans = await c.ExecuteScalarAsync<decimal>(@"SELECT ISNULL(SUM(ln.Amount - ISNULL((SELECT SUM(l.Amount) FROM hr.PaySlipLine l JOIN hr.PaySlip p ON p.SlipId = l.SlipId JOIN hr.PayRun r ON r.RunId = p.RunId
              WHERE l.Source = 'LOAN' AND l.RefId = ln.LoanId AND r.Status <> 'DRAFT'), 0)), 0) FROM hr.Loan ln WHERE ln.EmployeeId = @e AND ln.Status = 'ACTIVE'", new { e = s.Emp }, tx);
        var dues = await c.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(Recovery), 0) FROM hr.NoDues WHERE SeparationId = @id", new { id }, tx);
        var oe = old.Status is null ? 0 : old.OE; var od = old.Status is null ? 0 : old.OD;
        var net = salary + encash + gratuity + oe - notice - loans - dues - od;
        var p = new { id, gross, basic, salDays, salary, leaveDays, encash, years, gratuity, shortDays, notice, loans, dues, oe, od, on = old.ON, net, notes = notes.Count == 0 ? null : string.Join("; ", notes), u = w.Username };
        await c.ExecuteAsync(@"DELETE hr.Settlement WHERE SeparationId = @id;
            INSERT hr.Settlement (SeparationId, MonthlyGross, Basic, SalaryDays, SalaryAmount, LeaveDays, LeaveEncash, ServiceYears, Gratuity, NoticeShortDays, NoticeRecovery, LoanRecovery, NoDuesRecovery,
                OtherEarn, OtherDed, OtherNote, NetPayable, Notes, ComputedBy)
            VALUES (@id, @gross, @basic, @salDays, @salary, @leaveDays, @encash, @years, @gratuity, @shortDays, @notice, @loans, @dues, @oe, @od, @on, @net, @notes, @u);", p, tx);
        await tx.CommitAsync();
        return new { net };
    }

    public async Task<object> SettlementOtherAsync(HrCaller w, int id, SettlementOther b)
    {
        NeedManage(w);
        var oe = b.OtherEarn ?? 0; var od = b.OtherDed ?? 0;
        if (oe < 0 || od < 0) throw Invalid("otherEarn", "Enter amounts, not below zero");
        var note = Clean(b.OtherNote, 300);
        if ((oe > 0 || od > 0) && note is null) throw Invalid("otherNote", "Write what they are for (bonus, arrears, notice pay given …)");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await SepRowAsync(c, tx, id, w.FacilityId);
        var st = await c.ExecuteScalarAsync<string?>("SELECT Status FROM hr.Settlement WITH (UPDLOCK) WHERE SeparationId = @id", new { id }, tx) ?? throw new OpdConflict("Work out the settlement first");
        if (st != "DRAFT") throw new OpdConflict("The settlement is already approved");
        await c.ExecuteAsync(@"UPDATE hr.Settlement SET OtherEarn = @oe, OtherDed = @od, OtherNote = @note,
                NetPayable = SalaryAmount + LeaveEncash + Gratuity + @oe - NoticeRecovery - LoanRecovery - NoDuesRecovery - @od WHERE SeparationId = @id", new { id, oe, od, note }, tx);
        var net = await c.ExecuteScalarAsync<decimal>("SELECT NetPayable FROM hr.Settlement WHERE SeparationId = @id", new { id }, tx);
        await tx.CommitAsync();
        return new { net };
    }

    public async Task ApproveSettlementAsync(HrCaller w, int id)
    {
        NeedManage(w);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await SepRowAsync(c, tx, id, w.FacilityId);
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.NoDues WHERE SeparationId = @id AND Cleared = 0", new { id }, tx) > 0) throw new OpdConflict("Every area must clear the no-dues first");
        if (await c.ExecuteAsync("UPDATE hr.Settlement SET Status = 'APPROVED', ApprovedAt = SYSUTCDATETIME(), ApprovedBy = @u WHERE SeparationId = @id AND Status = 'DRAFT'", new { id, u = w.Username }, tx) == 0)
            throw new OpdConflict("Work out the settlement first");
        await tx.CommitAsync();
    }

    /// <summary>Settlement paid: loans still open are closed as recovered in the settlement.</summary>
    public async Task SettlementPaidAsync(HrCaller w, int id, SettlementPaid b)
    {
        NeedManage(w);
        var on = b.PaidOn ?? TodayIst;
        if (on > TodayIst) throw Invalid("paidOn", "The date is in the future");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var s = await SepRowAsync(c, tx, id, w.FacilityId);
        if (await c.ExecuteAsync("UPDATE hr.Settlement SET Status = 'PAID', PaidOn = @on, PaidRef = @ref WHERE SeparationId = @id AND Status = 'APPROVED'", new { id, on = Dt(on), @ref = Clean(b.Reference, 60) }, tx) == 0)
            throw new OpdConflict("Approve the settlement first");
        await c.ExecuteAsync("UPDATE hr.Loan SET Status = 'CLOSED', CloseNote = N'Recovered in the full and final settlement', ClosedAt = SYSUTCDATETIME(), ClosedBy = @u WHERE EmployeeId = @e AND Status = 'ACTIVE'",
            new { e = s.Emp, u = w.Username }, tx);
        await tx.CommitAsync();
    }

    /// <summary>Relieves the employee: the last working day has come, no-dues are cleared and the settlement approved. The employee record and the login are closed.</summary>
    public async Task RelieveAsync(HrCaller w, int id)
    {
        NeedManage(w);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var s = await SepRowAsync(c, tx, id, w.FacilityId);
        if (s.Status != "ACCEPTED" || s.Lwd is null) throw new OpdConflict("The exit is not accepted");
        var lwd = DateOnly.FromDateTime(s.Lwd.Value);
        if (lwd > TodayIst) throw new OpdConflict($"The last working day is {lwd:dd MMM yyyy}. Relieve on or after it.");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.NoDues WHERE SeparationId = @id AND Cleared = 0", new { id }, tx) > 0) throw new OpdConflict("Every area must clear the no-dues first");
        if (await c.ExecuteScalarAsync<string?>("SELECT Status FROM hr.Settlement WHERE SeparationId = @id", new { id }, tx) is not ("APPROVED" or "PAID")) throw new OpdConflict("Approve the full and final settlement first");
        await c.ExecuteAsync(@"UPDATE hr.Separation SET Status = 'RELIEVED', RelievedAt = SYSUTCDATETIME(), RelievedBy = @u WHERE SeparationId = @id;
            UPDATE hr.Employee SET DateOfLeaving = @lwd, IsActive = 0, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE EmployeeId = @e;
            UPDATE sec.AppUser SET IsActive = 0 WHERE EmployeeId = @e;
            UPDATE hr.LeaveApplication SET Status = 'CANCELLED', CancelledAt = SYSUTCDATETIME(), CancelledBy = @u, CancelReason = N'Employee relieved' WHERE EmployeeId = @e AND Status IN ('PENDING', 'APPROVED') AND FromDate > @lwd;
            UPDATE hr.Reimbursement SET Status = 'CANCELLED' WHERE EmployeeId = @e AND Status = 'PENDING';
            UPDATE hr.Movement SET Status = 'CANCELLED' WHERE EmployeeId = @e AND Status = 'PENDING';", new { id, e = s.Emp, lwd = Dt(lwd), u = w.Username }, tx);
        await tx.CommitAsync();
    }

    // ================================================================== HR dashboard

    public async Task<object> DashboardAsync(HrCaller w, DateOnly? from, DateOnly? to)
    {
        if (!View(w) && !w.Can("hr.hiring.manage") && !w.Can("hr.time.view") && !w.Can("hr.time.manage")) throw new Forbidden("Only HR can see the HR dashboard");
        var t = to ?? TodayIst; var f = from ?? new DateOnly(t.Year, t.Month, 1).AddMonths(-11);
        if (f > t) throw Invalid("from", "The start is after the end");
        await using var c = await _db.OpenAsync();
        var p = new { fac = w.FacilityId, a = Dt(f), z = Dt(t), today = Dt(TodayIst) };
        const string InAt = "e.FacilityId = @fac AND (e.DateOfJoining IS NULL OR e.DateOfJoining <= {0}) AND (e.DateOfLeaving IS NULL OR e.DateOfLeaving >= {0}) AND (e.IsActive = 1 OR e.DateOfLeaving IS NOT NULL)";
        var headStart = await c.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM hr.Employee e WHERE {string.Format(InAt, "@a")}", p);
        var headEnd = await c.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM hr.Employee e WHERE {string.Format(InAt, "@z")}", p);
        var now = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Employee WHERE FacilityId = @fac AND IsActive = 1", p);
        var joiners = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Employee WHERE FacilityId = @fac AND DateOfJoining BETWEEN @a AND @z", p);
        var leavers = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Employee WHERE FacilityId = @fac AND DateOfLeaving BETWEEN @a AND @z", p);
        var avg = (headStart + headEnd) / 2m;
        string By(string col, string join = "") => $@"SELECT {col} AS name, COUNT(*) AS count FROM hr.Employee e {join} WHERE e.FacilityId = @fac AND e.IsActive = 1 GROUP BY {col} ORDER BY COUNT(*) DESC";
        return new
        {
            from = f, to = t,
            summary = new
            {
                headcount = now, headStart, headEnd, joiners, leavers,
                attrition = avg == 0 ? (decimal?)null : Math.Round(100m * leavers / avg, 1),
                inNotice = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Separation WHERE FacilityId = @fac AND Status IN ('SUBMITTED', 'ACCEPTED')", p),
                onProbation = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Employee WHERE FacilityId = @fac AND IsActive = 1 AND ISNULL(ProbationStatus, 'PROBATION') IN ('PROBATION', 'EXTENDED') AND DateOfJoining IS NOT NULL", p),
                onLeaveToday = await c.ExecuteScalarAsync<int>("SELECT COUNT(DISTINCT EmployeeId) FROM hr.LeaveApplication WHERE FacilityId = @fac AND Status = 'APPROVED' AND @today BETWEEN FromDate AND ToDate", p),
                openPositions = await c.ExecuteScalarAsync<int>("SELECT ISNULL(SUM(Positions), 0) FROM hr.Opening WHERE FacilityId = @fac AND Status = 'OPEN'", p),
                credentialsExpiring = await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM hr.Credential cr JOIN hr.Employee e ON e.EmployeeId = cr.EmployeeId WHERE e.FacilityId = @fac AND e.IsActive = 1 AND cr.ExpiresOn <= DATEADD(DAY, 60, @today)
                    AND NOT EXISTS (SELECT 1 FROM hr.Credential n WHERE n.EmployeeId = cr.EmployeeId AND n.TypeId = cr.TypeId AND n.IssuedOn > cr.IssuedOn)", p),
                openCases = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.[Case] WHERE FacilityId = @fac AND Status <> 'CLOSED'", p)
            },
            byDepartment = await c.QueryAsync(By("ISNULL(d.Name, N'No department')", "LEFT JOIN core.Department d ON d.DepartmentId = e.DepartmentId"), p),
            byCategory = await c.QueryAsync(By("ISNULL(lv.Name, N'Not set')", "LEFT JOIN core.LookupValue lv ON lv.TypeCode = 'STAFF_CAT' AND lv.Code = e.StaffCategoryCode"), p),
            byGender = await c.QueryAsync(By("ISNULL(lv.Name, N'Not set')", "LEFT JOIN core.LookupValue lv ON lv.TypeCode = 'GENDER' AND lv.Code = e.GenderCode"), p),
            byType = await c.QueryAsync(By("ISNULL(lv.Name, N'Not set')", "LEFT JOIN core.LookupValue lv ON lv.TypeCode = 'EMP_TYPE' AND lv.Code = e.EmploymentTypeCode"), p),
            exitKinds = await c.QueryAsync("SELECT s.Kind AS name, COUNT(*) AS count FROM hr.Separation s WHERE s.FacilityId = @fac AND s.Status = 'RELIEVED' AND s.LastWorkingDay BETWEEN @a AND @z GROUP BY s.Kind ORDER BY COUNT(*) DESC", p),
            exitReasons = await c.QueryAsync("SELECT s.ExitReason AS name, COUNT(*) AS count FROM hr.Separation s WHERE s.FacilityId = @fac AND s.ExitReason IS NOT NULL AND s.LastWorkingDay BETWEEN @a AND @z GROUP BY s.ExitReason ORDER BY COUNT(*) DESC", p),
            trend = await c.QueryAsync(@"WITH n AS (SELECT TOP (DATEDIFF(MONTH, @a, @z) + 1) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS i FROM sys.all_objects),
                     m AS (SELECT DATEADD(MONTH, i, DATEFROMPARTS(YEAR(@a), MONTH(@a), 1)) AS s FROM n)
                SELECT CONVERT(char(7), m.s, 23) AS month,
                       (SELECT COUNT(*) FROM hr.Employee e WHERE e.FacilityId = @fac AND e.DateOfJoining >= m.s AND e.DateOfJoining < DATEADD(MONTH, 1, m.s)) AS joiners,
                       (SELECT COUNT(*) FROM hr.Employee e WHERE e.FacilityId = @fac AND e.DateOfLeaving >= m.s AND e.DateOfLeaving < DATEADD(MONTH, 1, m.s)) AS leavers,
                       (SELECT COUNT(*) FROM hr.Employee e WHERE e.FacilityId = @fac AND (e.DateOfJoining IS NULL OR e.DateOfJoining < DATEADD(MONTH, 1, m.s)) AND (e.DateOfLeaving IS NULL OR e.DateOfLeaving >= DATEADD(MONTH, 1, m.s))
                          AND (e.IsActive = 1 OR e.DateOfLeaving IS NOT NULL)) AS headcount
                  FROM m ORDER BY m.s", p)
        };
    }
}
