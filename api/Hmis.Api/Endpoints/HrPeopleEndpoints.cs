using System.Security.Claims;
using Hmis.Api.Auth;
using Hmis.Api.Hr;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// HRMS part 4 — growth and separation (change 102). Signed-in users; each action checks hr.people.manage / hr.people.view / hr.nodues,
/// the employee linked to the login and the reporting officer.
///   GET  /api/hr/people/setup
///   Appraisals: GET /cycles, /appraisals?scope=mine|team|all&cycleId=&status=; POST /cycles, /cycles/close?id=, /appraisals/self?id=, /appraisals/manager?id=, /appraisals/final?id=
///   Credentials: POST /credential-types?id=, /credentials; GET /credentials?show=expiring|missing|all|employee|mine&employeeId=
///   Training: GET /sessions, /sessions/one?id=; POST /sessions, /sessions/mark?id=
///   Movements: GET /movements?employeeId=; POST /movements, /movements/cancel?id=
///   Cases: GET /cases?scope=&kind=&status=, /cases/one?id=; POST /cases, /cases/update?id=
///   Exits: GET /separations?scope=all|mine|nodues&status=, /separations/one?id=; POST /separations, /separations/accept?id=, /reject?id=, /withdraw?id=,
///          /exit-interview?id=, /nodues?id=&area=, /settlement?id=, /settlement/other?id=, /settlement/approve?id=, /settlement/paid?id=, /relieve?id=
///   GET  /api/hr/people/dashboard?from=&to=
/// </summary>
public static class HrPeopleEndpoints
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

    public static void MapHrPeopleEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/hr/people").RequireAuthorization();
        g.MapGet("/setup", (HrPeopleService s, HttpContext h) => Run(async () => await s.SetupAsync(Caller(h.User))));

        g.MapGet("/employees", (string? q, HrPeopleService s, HttpContext h) => Run(async () => await s.EmployeesAsync(Caller(h.User), q)));
        g.MapGet("/cycles", (HrPeopleService s, HttpContext h) => Run(async () => await s.CyclesAsync(Caller(h.User))));
        g.MapPost("/cycles", (CycleCreate b, HrPeopleService s, HttpContext h) => Run(async () => await s.CreateCycleAsync(Caller(h.User), b)));
        g.MapPost("/cycles/close", (int id, HrPeopleService s, HttpContext h) => Run(async () => { await s.CloseCycleAsync(Caller(h.User), id); return null; }));
        g.MapGet("/appraisals", (string? scope, int? cycleId, string? status, HrPeopleService s, HttpContext h) => Run(async () => await s.AppraisalsAsync(Caller(h.User), scope, cycleId, status)));
        g.MapPost("/appraisals/self", (int id, AppraisalReview b, HrPeopleService s, HttpContext h) => Run(async () => { await s.SelfReviewAsync(Caller(h.User), id, b); return null; }));
        g.MapPost("/appraisals/manager", (int id, AppraisalReview b, HrPeopleService s, HttpContext h) => Run(async () => { await s.ManagerReviewAsync(Caller(h.User), id, b); return null; }));
        g.MapPost("/appraisals/final", (int id, AppraisalFinal b, HrPeopleService s, HttpContext h) => Run(async () => { await s.FinalAsync(Caller(h.User), id, b); return null; }));

        g.MapPost("/credential-types", (int? id, CredTypeEdit b, HrPeopleService s, HttpContext h) => Run(async () => await s.SaveCredTypeAsync(Caller(h.User), id, b)));
        g.MapGet("/credentials", (string? show, int? employeeId, HrPeopleService s, HttpContext h) => Run(async () => await s.CredentialsAsync(Caller(h.User), show, employeeId)));
        g.MapPost("/credentials", (CredentialEdit b, HrPeopleService s, HttpContext h) => Run(async () => await s.AddCredentialAsync(Caller(h.User), b)));
        g.MapGet("/sessions", (HrPeopleService s, HttpContext h) => Run(async () => await s.SessionsAsync(Caller(h.User))));
        g.MapGet("/sessions/one", (int id, HrPeopleService s, HttpContext h) => Run(async () => await s.SessionAsync(Caller(h.User), id)));
        g.MapPost("/sessions", (SessionCreate b, HrPeopleService s, HttpContext h) => Run(async () => await s.CreateSessionAsync(Caller(h.User), b)));
        g.MapPost("/sessions/mark", (int id, SessionMark b, HrPeopleService s, HttpContext h) => Run(async () => await s.MarkSessionAsync(Caller(h.User), id, b)));

        g.MapGet("/movements", (int? employeeId, HrPeopleService s, HttpContext h) => Run(async () => await s.MovementsAsync(Caller(h.User), employeeId)));
        g.MapPost("/movements", (MovementCreate b, HrPeopleService s, HttpContext h) => Run(async () => await s.CreateMovementAsync(Caller(h.User), b)));
        g.MapPost("/movements/cancel", (int id, HrPeopleService s, HttpContext h) => Run(async () => { await s.CancelMovementAsync(Caller(h.User), id); return null; }));

        g.MapGet("/cases", (string? scope, string? kind, string? status, HrPeopleService s, HttpContext h) => Run(async () => await s.CasesAsync(Caller(h.User), scope, kind, status)));
        g.MapGet("/cases/one", (int id, HrPeopleService s, HttpContext h) => Run(async () => await s.CaseOneAsync(Caller(h.User), id)));
        g.MapPost("/cases", (CaseCreate b, HrPeopleService s, HttpContext h) => Run(async () => await s.RaiseCaseAsync(Caller(h.User), b)));
        g.MapPost("/cases/update", (int id, CaseUpdate b, HrPeopleService s, HttpContext h) => Run(async () => { await s.UpdateCaseAsync(Caller(h.User), id, b); return null; }));

        g.MapGet("/separations", (string? scope, string? status, HrPeopleService s, HttpContext h) => Run(async () => await s.SeparationsAsync(Caller(h.User), scope, status)));
        g.MapGet("/separations/one", (int id, HrPeopleService s, HttpContext h) => Run(async () => await s.SeparationAsync(Caller(h.User), id)));
        g.MapPost("/separations", (SeparationCreate b, HrPeopleService s, HttpContext h) => Run(async () => await s.SubmitAsync(Caller(h.User), b)));
        g.MapPost("/separations/accept", (int id, SeparationAccept b, HrPeopleService s, HttpContext h) => Run(async () => { await s.AcceptAsync(Caller(h.User), id, b); return null; }));
        g.MapPost("/separations/reject", (int id, SeparationNote b, HrPeopleService s, HttpContext h) => Run(async () => { await s.WithdrawAsync(Caller(h.User), id, b, true); return null; }));
        g.MapPost("/separations/withdraw", (int id, SeparationNote b, HrPeopleService s, HttpContext h) => Run(async () => { await s.WithdrawAsync(Caller(h.User), id, b, false); return null; }));
        g.MapPost("/separations/exit-interview", (int id, ExitInterview b, HrPeopleService s, HttpContext h) => Run(async () => { await s.ExitInterviewAsync(Caller(h.User), id, b); return null; }));
        g.MapPost("/separations/nodues", (int id, string area, NoDuesClear b, HrPeopleService s, HttpContext h) => Run(async () => { await s.ClearAsync(Caller(h.User), id, area, b); return null; }));
        g.MapPost("/separations/settlement", (int id, HrPeopleService s, HttpContext h) => Run(async () => await s.ComputeSettlementAsync(Caller(h.User), id)));
        g.MapPost("/separations/settlement/other", (int id, SettlementOther b, HrPeopleService s, HttpContext h) => Run(async () => await s.SettlementOtherAsync(Caller(h.User), id, b)));
        g.MapPost("/separations/settlement/approve", (int id, HrPeopleService s, HttpContext h) => Run(async () => { await s.ApproveSettlementAsync(Caller(h.User), id); return null; }));
        g.MapPost("/separations/settlement/paid", (int id, SettlementPaid b, HrPeopleService s, HttpContext h) => Run(async () => { await s.SettlementPaidAsync(Caller(h.User), id, b); return null; }));
        g.MapPost("/separations/relieve", (int id, HrPeopleService s, HttpContext h) => Run(async () => { await s.RelieveAsync(Caller(h.User), id); return null; }));

        g.MapGet("/dashboard", (DateOnly? from, DateOnly? to, HrPeopleService s, HttpContext h) => Run(async () => await s.DashboardAsync(Caller(h.User), from, to)));
    }
}
