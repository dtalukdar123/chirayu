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

    private static readonly string[] See = { "crm.view", "crm.leads", "crm.manage", "crm.field", "crm.payout", "crm.feedback", "crm.grievance" };
    private static readonly string[] Field = { "crm.field", "crm.manage" };
    private static readonly string[] RefEdit = { "crm.field", "crm.leads", "crm.manage" };
    private static readonly string[] Pick = { "crm.view", "crm.leads", "crm.manage", "crm.field", "patient.register", "patient.edit" };
    private static readonly string[] Pay = { "crm.manage", "crm.payout" };
    private static readonly string[] Fb = { "crm.feedback", "crm.manage" };
    private static readonly string[] Grv = { "crm.grievance", "crm.manage" };
    private static readonly string[] FbSee = { "crm.view", "crm.leads", "crm.manage", "crm.feedback", "crm.grievance" };
    private static readonly string[] Work = { "crm.leads", "crm.manage" };
    private static readonly string[] Manage = { "crm.manage" };

    private static async Task<IResult> Public(Func<Task<IResult>> work)
    {
        try { return await work(); }
        catch (ValidationFailed v) { return Results.ValidationProblem(v.Errors, title: v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message); }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (OpdConflict c) { return Results.Problem(title: c.Message, statusCode: 409); }
    }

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

        // change 108: referrers, referral tracking, field visits, tasks (MDL), targets, payouts
        g.MapGet("/referrers", (string? q, string? kind, string? owner, bool? all, CrmService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.ReferrersAsync(w, q, kind, owner, all ?? false))));
        g.MapGet("/referrers/pick", (string? q, CrmService s, ClaimsPrincipal u) => Run(u, Pick, async w => Results.Ok(await s.PickReferrersAsync(w, q))));
        g.MapGet("/referrers/one", (int id, CrmService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.ReferrerAsync(w, id))));
        g.MapPost("/referrers", (int? id, ReferrerInput b, CrmService s, ClaimsPrincipal u) => Run(u, RefEdit, async w => Results.Ok(await s.SaveReferrerAsync(w, id, b))));
        g.MapGet("/referrals", (DateOnly? from, DateOnly? to, string? owner, CrmService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.ReferralSummaryAsync(w, from, to, owner))));
        g.MapGet("/referrals/unlisted", (CrmService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.UnlistedAsync(w))));
        g.MapPost("/referrals/link", (long id, int referrerId, CrmService s, ClaimsPrincipal u) => Run(u, RefEdit, async w => { await s.LinkReferralAsync(w, id, referrerId); return Results.NoContent(); }));
        g.MapGet("/visits", (DateOnly? from, DateOnly? to, string? user, CrmService s, ClaimsPrincipal u) => Run(u, Field, async w => Results.Ok(await s.VisitsAsync(w, from, to, user))));
        g.MapPost("/visits", (long? id, FieldVisitInput b, CrmService s, ClaimsPrincipal u) => Run(u, Field, async w => Results.Ok(await s.SaveVisitAsync(w, id, b))));
        g.MapGet("/tasks", (string? scope, string? status, CrmService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.TasksAsync(w, scope, status))));
        g.MapPost("/tasks", (long? id, CrmTaskInput b, CrmService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.SaveTaskAsync(w, id, b))));
        g.MapPost("/tasks/done", (long id, CrmTaskDoneInput b, CrmService s, ClaimsPrincipal u) => Run(u, See, async w => { await s.TaskDoneAsync(w, id, b, "done"); return Results.NoContent(); }));
        g.MapPost("/tasks/close", (long id, CrmTaskDoneInput b, CrmService s, ClaimsPrincipal u) => Run(u, See, async w => { await s.TaskDoneAsync(w, id, b, "close"); return Results.NoContent(); }));
        g.MapPost("/tasks/cancel", (long id, CrmTaskDoneInput b, CrmService s, ClaimsPrincipal u) => Run(u, See, async w => { await s.TaskDoneAsync(w, id, b, "cancel"); return Results.NoContent(); }));
        g.MapGet("/targets", (DateOnly? month, CrmService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.TargetsAsync(w, month))));
        g.MapPost("/targets", (TargetsInput b, CrmService s, ClaimsPrincipal u) => Run(u, Manage, async w => { await s.SaveTargetsAsync(w, b); return Results.NoContent(); }));
        g.MapPost("/payouts/preview", (PayoutInput b, CrmService s, ClaimsPrincipal u) => Run(u, Pay, async w => Results.Ok(await s.PayoutPreviewAsync(w, b))));
        g.MapPost("/payouts", (PayoutInput b, CrmService s, ClaimsPrincipal u) => Run(u, Manage, async w => Results.Ok(await s.CreatePayoutAsync(w, b))));
        g.MapGet("/payouts", (string? status, int? referrerId, CrmService s, ClaimsPrincipal u) => Run(u, Pay, async w => Results.Ok(await s.PayoutsAsync(w, status, referrerId))));
        g.MapGet("/payouts/one", (int id, CrmService s, ClaimsPrincipal u) => Run(u, Pay, async w => Results.Ok(await s.PayoutAsync(w, id))));
        g.MapPost("/payouts/approve", (int id, CrmService s, ClaimsPrincipal u) => Run(u, Pay, async w => { await s.PayoutStepAsync(w, id, "approve", null, null); return Results.NoContent(); }));
        g.MapPost("/payouts/pay", (int id, PayoutPayInput b, CrmService s, ClaimsPrincipal u) => Run(u, Pay, async w => { await s.PayoutStepAsync(w, id, "pay", b, null); return Results.NoContent(); }));
        g.MapPost("/payouts/cancel", (int id, PayoutCancelInput b, CrmService s, ClaimsPrincipal u) => Run(u, Pay, async w => { await s.PayoutStepAsync(w, id, "cancel", null, b); return Results.NoContent(); }));

        // change 112: patient feedback, NPS, complaints and grievances
        g.MapGet("/feedback/questions", (string? kind, bool? all, CrmService s, ClaimsPrincipal u) => Run(u, FbSee, async w => Results.Ok(await s.QuestionsAsync(w, kind, all ?? false))));
        g.MapPost("/feedback/questions", (int? id, FeedbackQuestionInput b, CrmService s, ClaimsPrincipal u) => Run(u, Manage, async w => Results.Ok(await s.SaveQuestionAsync(w, id, b))));
        g.MapGet("/feedback/to-collect", (string? kind, CrmService s, ClaimsPrincipal u) => Run(u, Fb, async w => Results.Ok(await s.ToCollectAsync(w, kind))));
        g.MapGet("/feedback/form", (string? kind, long? visitId, long? admissionId, CrmService s, ClaimsPrincipal u) => Run(u, Fb, async w => Results.Ok(await s.FeedbackFormAsync(w, kind, visitId, admissionId))));
        g.MapPost("/feedback", (FeedbackInput b, CrmService s, ClaimsPrincipal u) => Run(u, Fb, async w => Results.Ok(await s.SaveFeedbackAsync(w, b))));
        g.MapPost("/feedback/invite", (FeedbackInviteInput b, CrmService s, ClaimsPrincipal u) => Run(u, Fb, async w => Results.Ok(await s.InviteAsync(w, b))));
        g.MapGet("/feedback", (DateOnly? from, DateOnly? to, string? kind, string? band, string? q, CrmService s, ClaimsPrincipal u) => Run(u, FbSee, async w => Results.Ok(await s.FeedbackListAsync(w, from, to, kind, band, q))));
        g.MapGet("/feedback/one", (long id, CrmService s, ClaimsPrincipal u) => Run(u, FbSee, async w => Results.Ok(await s.FeedbackOneAsync(w, id))));
        g.MapGet("/feedback/dashboard", (DateOnly? from, DateOnly? to, CrmService s, ClaimsPrincipal u) => Run(u, FbSee, async w => Results.Ok(await s.FeedbackDashboardAsync(w, from, to))));
        g.MapGet("/grievances", (string? view, string? q, string? category, CrmService s, ClaimsPrincipal u) => Run(u, Grv, async w => Results.Ok(await s.GrievancesAsync(w, view, q, category))));
        g.MapGet("/grievances/one", (long id, CrmService s, ClaimsPrincipal u) => Run(u, Grv, async w => Results.Ok(await s.GrievanceAsync(w, id))));
        g.MapPost("/grievances", (long? id, GrievanceInput b, CrmService s, ClaimsPrincipal u) => Run(u, Grv, async w => Results.Ok(await s.SaveGrievanceAsync(w, id, b))));
        g.MapPost("/grievances/act", (long id, string act, GrievanceActInput b, CrmService s, ClaimsPrincipal u) => Run(u, Grv, async w => { await s.GrievanceActAsync(w, id, act, b); return Results.NoContent(); }));

        g.MapGet("/dashboard", (DateOnly? from, DateOnly? to, CrmService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.DashboardAsync(w, from, to))));

        // the patient's feedback form behind a one-time link (no sign-in)
        app.MapGet("/api/public/feedback", (string? t, CrmService s) => Public(async () => Results.Ok(await s.PublicFormAsync(t)))).AllowAnonymous();
        app.MapPost("/api/public/feedback", (string? t, FeedbackInput b, CrmService s) => Public(async () => Results.Ok(await s.PublicSubmitAsync(t, b)))).AllowAnonymous().DisableAntiforgery();
    }
}
