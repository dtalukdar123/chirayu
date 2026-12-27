using System.Security.Claims;
using Hmis.Api.Auth;
using Hmis.Api.Hr;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// HRMS part 3 — payroll (change 101). Signed-in users; hr.payroll.manage changes, hr.payroll.view sees;
/// employees see their own payslips and make reimbursement claims, which their reporting officer approves.
///   GET  /api/hr/pay/setup; PUT /settings; POST /components?id=; GET /split?gross=
///   GET  /api/hr/pay/salaries?q=&departmentId=&show=, /salary?employeeId=; PUT /salary/profile?employeeId=; POST /salary?employeeId=
///   GET  /api/hr/pay/runs, /run?month=, /slip?id=, /my-slips, /statements?runId=
///   POST /api/hr/pay/run, /run/recompute?id=, /run/lock?id=, /run/unlock?id=, /run/paid?id=, /run/adjust?id=; DELETE /run/adjust?id=
///   GET  /api/hr/pay/loans?status=&employeeId=, /loan?id=; POST /loans, /loan/close?id=
///   GET  /api/hr/pay/claims?scope=mine|approve|all&status=; POST /claims, /claim/decide?id=, /claim/cancel?id=
/// </summary>
public static class PayrollEndpoints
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

    public static void MapPayrollEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/hr/pay").RequireAuthorization();
        g.MapGet("/setup", (PayrollService s, HttpContext h) => Run(async () => await s.SetupAsync(Caller(h.User))));
        g.MapPut("/settings", (PaySettingEdit b, PayrollService s, HttpContext h) => Run(async () => { await s.SaveSettingsAsync(Caller(h.User), b); return null; }));
        g.MapPost("/components", (int? id, PayComponentEdit b, PayrollService s, HttpContext h) => Run(async () => await s.SaveComponentAsync(Caller(h.User), id, b)));
        g.MapGet("/split", (decimal gross, PayrollService s, HttpContext h) => Run(async () => await s.SplitAsync(Caller(h.User), gross)));
        g.MapGet("/salaries", (string? q, int? departmentId, string? show, PayrollService s, HttpContext h) => Run(async () => await s.SalaryListAsync(Caller(h.User), q, departmentId, show)));
        g.MapGet("/salary", (int employeeId, PayrollService s, HttpContext h) => Run(async () => await s.SalaryOneAsync(Caller(h.User), employeeId)));
        g.MapPut("/salary/profile", (int employeeId, PayProfileEdit b, PayrollService s, HttpContext h) => Run(async () => { await s.SaveProfileAsync(Caller(h.User), employeeId, b); return null; }));
        g.MapPost("/salary", (int employeeId, SalaryEdit b, PayrollService s, HttpContext h) => Run(async () => await s.SaveSalaryAsync(Caller(h.User), employeeId, b)));

        // salary structures (change 103)
        g.MapGet("/structures", (PayrollService s, HttpContext h) => Run(async () => await s.StructuresAsync(Caller(h.User))));
        g.MapPost("/structures", (int? id, StructureEdit b, PayrollService s, HttpContext h) => Run(async () => await s.SaveStructureAsync(Caller(h.User), id, b)));
        g.MapPost("/structures/preview", (StructurePreview b, PayrollService s, HttpContext h) => Run(async () => await s.PreviewAsync(Caller(h.User), b)));
        g.MapGet("/pick", (int? departmentId, string? category, string? designation, string? type, int? structureId, string? q, PayrollService s, HttpContext h) =>
            Run(async () => await s.PickAsync(Caller(h.User), departmentId, category, designation, type, structureId, q)));
        g.MapPost("/assign", (AssignBulk b, PayrollService s, HttpContext h) => Run(async () => await s.AssignAsync(Caller(h.User), b)));
        g.MapPost("/assign/upload", (UploadBulk b, PayrollService s, HttpContext h) => Run(async () => await s.UploadAsync(Caller(h.User), b)));
        g.MapPost("/revise", (RevisionBulk b, PayrollService s, HttpContext h) => Run(async () => await s.ReviseAsync(Caller(h.User), b)));
        g.MapGet("/run/monthly", (int id, PayrollService s, HttpContext h) => Run(async () => await s.MonthlyAsync(Caller(h.User), id)));
        g.MapPut("/run/monthly", (int id, MonthlySave b, PayrollService s, HttpContext h) => Run(async () => await s.SaveMonthlyAsync(Caller(h.User), id, b)));

        g.MapGet("/runs", (PayrollService s, HttpContext h) => Run(async () => await s.RunsAsync(Caller(h.User))));
        g.MapGet("/run", (string? month, PayrollService s, HttpContext h) => Run(async () => await s.RunAsync(Caller(h.User), month)));
        g.MapPost("/run", (PayRunCreate b, PayrollService s, HttpContext h) => Run(async () => await s.CreateRunAsync(Caller(h.User), b)));
        g.MapPost("/run/recompute", (int id, PayrollService s, HttpContext h) => Run(async () => await s.RecomputeAsync(Caller(h.User), id)));
        g.MapPost("/run/lock", (int id, PayrollService s, HttpContext h) => Run(async () => { await s.LockAsync(Caller(h.User), id); return null; }));
        g.MapPost("/run/unlock", (int id, PayRunReason b, PayrollService s, HttpContext h) => Run(async () => { await s.UnlockAsync(Caller(h.User), id, b); return null; }));
        g.MapPost("/run/paid", (int id, PayRunPaid b, PayrollService s, HttpContext h) => Run(async () => { await s.MarkPaidAsync(Caller(h.User), id, b); return null; }));
        g.MapPost("/run/adjust", (int id, PayAdjustEdit b, PayrollService s, HttpContext h) => Run(async () => await s.AddAdjustAsync(Caller(h.User), id, b)));
        g.MapDelete("/run/adjust", (int id, PayrollService s, HttpContext h) => Run(async () => await s.RemoveAdjustAsync(Caller(h.User), id)));
        g.MapGet("/slip", (int id, PayrollService s, HttpContext h) => Run(async () => await s.SlipAsync(Caller(h.User), id)));
        g.MapGet("/my-slips", (PayrollService s, HttpContext h) => Run(async () => await s.MySlipsAsync(Caller(h.User))));
        g.MapGet("/statements", (int runId, PayrollService s, HttpContext h) => Run(async () => await s.StatementsAsync(Caller(h.User), runId)));

        g.MapGet("/loans", (string? status, int? employeeId, PayrollService s, HttpContext h) => Run(async () => await s.LoansAsync(Caller(h.User), status, employeeId)));
        g.MapGet("/loan", (int id, PayrollService s, HttpContext h) => Run(async () => await s.LoanOneAsync(Caller(h.User), id)));
        g.MapPost("/loans", (LoanCreate b, PayrollService s, HttpContext h) => Run(async () => await s.CreateLoanAsync(Caller(h.User), b)));
        g.MapPost("/loan/close", (int id, LoanClose b, PayrollService s, HttpContext h) => Run(async () => { await s.CloseLoanAsync(Caller(h.User), id, b); return null; }));
        g.MapGet("/claims", (string? scope, string? status, PayrollService s, HttpContext h) => Run(async () => await s.ClaimsAsync(Caller(h.User), scope, status)));
        g.MapPost("/claims", (ClaimCreate b, PayrollService s, HttpContext h) => Run(async () => await s.ClaimAsync(Caller(h.User), b)));
        g.MapPost("/claim/decide", (int id, ClaimDecide b, PayrollService s, HttpContext h) => Run(async () => await s.DecideClaimAsync(Caller(h.User), id, b)));
        g.MapPost("/claim/cancel", (int id, PayrollService s, HttpContext h) => Run(async () => { await s.CancelClaimAsync(Caller(h.User), id); return null; }));
    }
}
