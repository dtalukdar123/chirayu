using System.Security.Claims;
using Hmis.Api.Auth;
using Hmis.Api.Hr;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// HRMS part 2 — onboarding and time (change 100). Signed-in users; each action checks hr.time.manage / hr.roster / hr.time.view,
/// and leave also goes by the employee linked to the login and the reporting officer.
///   GET  /api/hr/time/setup?year=                    settings, shifts, holidays, leave types, checklist items, departments, me
///   PUT  /api/hr/time/settings                        weekly off, default shift, probation months, present / half day %
///   POST /api/hr/time/shifts?id=, /leave-types?id=, /induction-items?id=, /holidays; DELETE /holidays?id=
///   GET  /api/hr/time/employees?q=&departmentId=
///   GET  /api/hr/time/induction?show=, /induction/one?employeeId=; POST /induction/tick
///   GET  /api/hr/time/probation?show=; POST /probation/decide
///   GET  /api/hr/time/roster?departmentId=&from=&days=; PUT /roster; POST /roster/copy
///   POST /api/hr/time/punches/import, /punches; GET /punches/imports
///   POST /api/hr/time/attendance/process; GET /attendance?date=&departmentId=, /muster?month=&departmentId=&mine=1; PUT /attendance
///   GET  /api/hr/time/leave/mine?year=&employeeId=, /leave/list?scope=&status=&departmentId=&from=&to=
///   POST /api/hr/time/leave/apply, /leave/decide?id=, /leave/cancel?id=; PUT /leave/opening
/// </summary>
public static class HrTimeEndpoints
{
    private static HrCaller Caller(ClaimsPrincipal u) => new(u.FacilityId(), u.Username(),
        u.FindAll("role").Select(c => c.Value).ToHashSet(StringComparer.Ordinal),
        u.FindAll("perm").Select(c => c.Value).ToHashSet(StringComparer.Ordinal));

    private static async Task<IResult> Run(Func<Task<object?>> work)
    {
        try { var r = await work(); return r is null ? Results.NoContent() : Results.Ok(r); }
        catch (ValidationFailed v)
        {
            var title = v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message;
            return Results.ValidationProblem(v.Errors, title: title);
        }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (Hmis.Api.Hr.Forbidden f) { return Results.Problem(title: f.Message, statusCode: 403); }
        catch (OpdConflict x) { return Results.Problem(title: x.Message, statusCode: 409); }
    }

    public static void MapHrTimeEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/hr/time").RequireAuthorization();
        g.MapGet("/setup", (int? year, HrTimeService s, HttpContext h) => Run(async () => await s.SetupAsync(Caller(h.User), year)));
        g.MapPut("/settings", (TimeSettingEdit b, HrTimeService s, HttpContext h) => Run(async () => { await s.SaveSettingsAsync(Caller(h.User), b); return null; }));
        g.MapPost("/shifts", (int? id, ShiftEdit b, HrTimeService s, HttpContext h) => Run(async () => await s.SaveShiftAsync(Caller(h.User), id, b)));
        g.MapPost("/holidays", (HolidayEdit b, HrTimeService s, HttpContext h) => Run(async () => await s.AddHolidayAsync(Caller(h.User), b)));
        g.MapDelete("/holidays", (int id, HrTimeService s, HttpContext h) => Run(async () => { await s.RemoveHolidayAsync(Caller(h.User), id); return null; }));
        g.MapPost("/leave-types", (int? id, LeaveTypeEdit b, HrTimeService s, HttpContext h) => Run(async () => await s.SaveLeaveTypeAsync(Caller(h.User), id, b)));
        g.MapPost("/induction-items", (int? id, InductionItemEdit b, HrTimeService s, HttpContext h) => Run(async () => await s.SaveInductionItemAsync(Caller(h.User), id, b)));
        g.MapGet("/employees", (string? q, int? departmentId, HrTimeService s, HttpContext h) => Run(async () => await s.EmployeesAsync(Caller(h.User), q, departmentId)));

        g.MapGet("/induction", (string? show, HrTimeService s, HttpContext h) => Run(async () => await s.InductionAsync(Caller(h.User), show)));
        g.MapGet("/induction/one", (int employeeId, HrTimeService s, HttpContext h) => Run(async () => await s.InductionOneAsync(Caller(h.User), employeeId)));
        g.MapPost("/induction/tick", (InductionTick b, HrTimeService s, HttpContext h) => Run(async () => { await s.TickAsync(Caller(h.User), b); return null; }));
        g.MapGet("/probation", (string? show, HrTimeService s, HttpContext h) => Run(async () => await s.ProbationAsync(Caller(h.User), show)));
        g.MapPost("/probation/decide", (ProbationDecision b, HrTimeService s, HttpContext h) => Run(async () => await s.DecideProbationAsync(Caller(h.User), b)));

        g.MapGet("/roster", (int? departmentId, DateOnly? from, int? days, HrTimeService s, HttpContext h) => Run(async () => await s.RosterAsync(Caller(h.User), departmentId, from, days)));
        g.MapPut("/roster", (RosterSave b, HrTimeService s, HttpContext h) => Run(async () => await s.SaveRosterAsync(Caller(h.User), b)));
        g.MapPost("/roster/copy", (RosterCopy b, HrTimeService s, HttpContext h) => Run(async () => await s.CopyRosterAsync(Caller(h.User), b)));

        g.MapPost("/punches/import", (PunchImportBody b, HrTimeService s, HttpContext h) => Run(async () => await s.ImportPunchesAsync(Caller(h.User), b)));
        g.MapPost("/punches", (PunchManual b, HrTimeService s, HttpContext h) => Run(async () => { await s.AddPunchAsync(Caller(h.User), b); return null; }));
        g.MapGet("/punches/imports", (HrTimeService s, HttpContext h) => Run(async () => await s.ImportsAsync(Caller(h.User))));
        g.MapPost("/attendance/process", (AttendanceProcess b, HrTimeService s, HttpContext h) => Run(async () => await s.ProcessAsync(Caller(h.User), b)));
        g.MapGet("/attendance", (DateOnly? date, int? departmentId, HrTimeService s, HttpContext h) => Run(async () => await s.DayAsync(Caller(h.User), date, departmentId)));
        g.MapGet("/muster", (string? month, int? departmentId, string? mine, HrTimeService s, HttpContext h) => Run(async () => await s.MusterAsync(Caller(h.User), month, departmentId, mine == "1")));
        g.MapPut("/attendance", (AttendanceFix b, HrTimeService s, HttpContext h) => Run(async () => { await s.FixDayAsync(Caller(h.User), b); return null; }));

        g.MapGet("/leave/mine", (int? year, int? employeeId, HrTimeService s, HttpContext h) => Run(async () => await s.MyLeaveAsync(Caller(h.User), year, employeeId)));
        g.MapGet("/leave/list", (string? scope, string? status, int? departmentId, DateOnly? from, DateOnly? to, HrTimeService s, HttpContext h) =>
            Run(async () => await s.LeaveListAsync(Caller(h.User), scope, status, departmentId, from, to)));
        g.MapPost("/leave/apply", (LeaveApply b, HrTimeService s, HttpContext h) => Run(async () => await s.ApplyLeaveAsync(Caller(h.User), b)));
        g.MapPost("/leave/decide", (int id, LeaveDecide b, HrTimeService s, HttpContext h) => Run(async () => await s.DecideLeaveAsync(Caller(h.User), id, b)));
        g.MapPost("/leave/cancel", (int id, LeaveCancel b, HrTimeService s, HttpContext h) => Run(async () => { await s.CancelLeaveAsync(Caller(h.User), id, b); return null; }));
        g.MapPut("/leave/opening", (LeaveOpeningEdit b, HrTimeService s, HttpContext h) => Run(async () => { await s.SaveOpeningAsync(Caller(h.User), b); return null; }));
    }
}
