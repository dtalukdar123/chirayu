using System.Security.Claims;
using Hmis.Api.Auth;
using Hmis.Api.Billing;
using Hmis.Api.Hr;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Health plans (change 090), under /api/plans:
///   (GET list, POST save), setup, enrol, cancel, enrolments, enrolment, summary, for-patient, wallet, wallet/pay
/// </summary>
public static class HealthPlanEndpoints
{
    private static HrCaller Caller(ClaimsPrincipal u) => new(u.FacilityId(), u.Username(),
        u.FindAll("role").Select(c => c.Value).ToHashSet(StringComparer.Ordinal),
        u.FindAll("perm").Select(c => c.Value).ToHashSet(StringComparer.Ordinal));

    private static async Task<IResult> Run(ClaimsPrincipal u, string[] need, Func<HrCaller, Task<IResult>> work)
    {
        var who = Caller(u);
        if (need.Length > 0 && !need.Any(who.Can)) return Results.Problem(title: "You do not have permission for this.", statusCode: 403);
        try { return await work(who); }
        catch (ValidationFailed v)
        {
            var title = v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message;
            return Results.ValidationProblem(v.Errors, title: title);
        }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (Hmis.Api.Hr.Forbidden f) { return Results.Problem(title: f.Message, statusCode: 403); }
    }

    private static readonly string[] See = { "plan.manage", "plan.enrol", "bill.view", "bill.create", "masters.billing" };
    private static readonly string[] Manage = { "plan.manage" };
    private static readonly string[] Enrol = { "plan.enrol" };
    private static readonly string[] BillMake = { "bill.create" };

    public static void MapHealthPlanEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/plans").RequireAuthorization();
        g.MapGet("", (bool? all, HealthPlanService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.PlansAsync(w, all ?? false))));
        g.MapGet("/setup", (HealthPlanService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.SetupAsync(w))));
        g.MapPost("", (int? id, PlanInput b, HealthPlanService s, ClaimsPrincipal u) => Run(u, Manage, async w => Results.Ok(await s.SavePlanAsync(w, id, b))));
        g.MapPost("/enrol", (EnrolInput b, HealthPlanService s, ClaimsPrincipal u) => Run(u, Enrol, async w => Results.Ok(await s.EnrolAsync(w, b))));
        g.MapPost("/cancel", (long id, EnrolCancelInput b, HealthPlanService s, ClaimsPrincipal u) => Run(u, Enrol, async w => { await s.CancelAsync(w, id, b); return Results.NoContent(); }));
        g.MapGet("/enrolments", (string? q, int? planId, string? state, HealthPlanService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.EnrolmentsAsync(w, q, planId, state))));
        g.MapGet("/enrolment", (long id, HealthPlanService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.EnrolmentAsync(w, id))));
        g.MapGet("/summary", (DateOnly? from, DateOnly? to, HealthPlanService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.SummaryAsync(w, from, to))));
        g.MapGet("/for-patient", (string? uhid, HealthPlanService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.ForPatientAsync(w, uhid))));
        g.MapGet("/wallet", (string? uhid, HealthPlanService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.WalletAsync(w, uhid))));
        g.MapPost("/wallet/pay", (WalletPayInput b, HealthPlanService s, ClaimsPrincipal u) => Run(u, BillMake, async w => Results.Ok(await s.PayFromWalletAsync(w, b))));
    }
}
