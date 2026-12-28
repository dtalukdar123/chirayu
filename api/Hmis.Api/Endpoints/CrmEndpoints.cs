using System.Security.Claims;
using Hmis.Api.Auth;
using Hmis.Api.Crm;
using Hmis.Api.Hr;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// CRM part 1 (change 107), under /api/crm:
///   setup; leads (GET list, POST save), leads/one, leads/activity, leads/assign, leads/book, leads/convert, leads/reopen;
///   followups (GET, POST), followups/done, followups/cancel; campaigns (GET, POST); dashboard
/// </summary>
public static class CrmEndpoints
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
        catch (OpdConflict c) { return Results.Problem(title: c.Message, statusCode: 409); }
    }

    private static readonly string[] See = { "crm.view", "crm.leads", "crm.manage" };
    private static readonly string[] Work = { "crm.leads", "crm.manage" };
    private static readonly string[] Manage = { "crm.manage" };

    public static void MapCrmEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/crm").RequireAuthorization();
        g.MapGet("/setup", (CrmService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.SetupAsync(w))));

        g.MapGet("/leads", (string? q, string? stage, string? source, int? campaignId, string? owner, string? due, DateOnly? from, DateOnly? to, bool? open, CrmService s, ClaimsPrincipal u) =>
            Run(u, See, async w => Results.Ok(await s.LeadsAsync(w, q, stage, source, campaignId, owner, due, from, to, open ?? false))));
        g.MapGet("/leads/one", (long id, CrmService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.LeadAsync(w, id))));
        g.MapPost("/leads", (long? id, LeadInput b, CrmService s, ClaimsPrincipal u) => Run(u, Work, async w => Results.Ok(await s.SaveLeadAsync(w, id, b))));
        g.MapPost("/leads/activity", (long id, LeadActivityInput b, CrmService s, ClaimsPrincipal u) => Run(u, Work, async w => Results.Ok(await s.ActivityAsync(w, id, b))));
        g.MapPost("/leads/assign", (long id, LeadAssignInput b, CrmService s, ClaimsPrincipal u) => Run(u, Work, async w => { await s.AssignAsync(w, id, b); return Results.NoContent(); }));
        g.MapGet("/slots", (int doctorId, DateOnly date, CrmService s, ClaimsPrincipal u) => Run(u, Work, async w => Results.Ok(await s.SlotsAsync(w, doctorId, date))));
        g.MapPost("/leads/book", (long id, LeadBookInput b, CrmService s, ClaimsPrincipal u) => Run(u, Work, async w => Results.Ok(await s.BookAsync(w, id, b))));
        g.MapPost("/leads/convert", (long id, LeadConvertInput b, CrmService s, ClaimsPrincipal u) => Run(u, Work, async w => { await s.ConvertAsync(w, id, b); return Results.NoContent(); }));
        g.MapPost("/leads/reopen", (long id, CrmService s, ClaimsPrincipal u) => Run(u, Work, async w => { await s.ReopenAsync(w, id); return Results.NoContent(); }));

        g.MapGet("/followups", (string? kind, string? scope, string? when, string? status, string? q, CrmService s, ClaimsPrincipal u) =>
            Run(u, See, async w => Results.Ok(await s.FollowUpsAsync(w, kind, scope, when, status, q))));
        g.MapPost("/followups", (FollowUpInput b, CrmService s, ClaimsPrincipal u) => Run(u, Work, async w => Results.Ok(await s.AddFollowUpAsync(w, b))));
        g.MapPost("/followups/done", (long id, FollowUpDoneInput b, CrmService s, ClaimsPrincipal u) => Run(u, Work, async w => { await s.DoneAsync(w, id, b, false); return Results.NoContent(); }));
        g.MapPost("/followups/cancel", (long id, FollowUpDoneInput b, CrmService s, ClaimsPrincipal u) => Run(u, Work, async w => { await s.DoneAsync(w, id, b, true); return Results.NoContent(); }));

        g.MapGet("/campaigns", (bool? all, CrmService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.CampaignsAsync(w, all ?? false))));
        g.MapPost("/campaigns", (int? id, CampaignInput b, CrmService s, ClaimsPrincipal u) => Run(u, Manage, async w => Results.Ok(await s.SaveCampaignAsync(w, id, b))));

        g.MapGet("/dashboard", (DateOnly? from, DateOnly? to, CrmService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.DashboardAsync(w, from, to))));
    }
}
