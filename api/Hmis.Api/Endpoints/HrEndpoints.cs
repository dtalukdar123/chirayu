using System.Collections.Concurrent;
using System.Security.Claims;
using Hmis.Api.Auth;
using Hmis.Api.Hr;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// HRMS hiring (change 081).
///   /api/hr/hiring/…      signed-in users; each action checks hr.hiring.request / manage / approve / interview / view / setup
///   /api/public/careers   the careers page (no sign-in): open jobs, apply
///   /api/public/candidate the candidate's own page (no sign-in, the private key in the LOI link): the offer, accept or decline, documents
/// </summary>
public static class HrEndpoints
{
    private static HrCaller Caller(ClaimsPrincipal u) => new(u.FacilityId(), u.Username(),
        u.FindAll("role").Select(c => c.Value).ToHashSet(StringComparer.Ordinal),
        u.FindAll("perm").Select(c => c.Value).ToHashSet(StringComparer.Ordinal));

    private static async Task<IResult> Run(Func<Task<IResult>> work)
    {
        try { return await work(); }
        catch (ValidationFailed v)
        {
            var title = v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message;
            return Results.ValidationProblem(v.Errors, title: title);
        }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (Hmis.Api.Hr.Forbidden f) { return Results.Problem(title: f.Message, statusCode: 403); }
        catch (OpdConflict x) { return Results.Problem(title: x.Message, statusCode: 409); }
    }

    // a few applications an hour from one address is plenty for a person; more is a robot
    private static readonly ConcurrentDictionary<string, (DateTime Start, int Count)> Hits = new();
    private static bool TooMany(HttpContext http, int perHour)
    {
        // one count for applications, another for the candidate page
        var ip = (perHour <= 30 ? "apply|" : "page|") + (http.Connection.RemoteIpAddress?.ToString() ?? "?");
        var now = DateTime.UtcNow;
        var v = Hits.AddOrUpdate(ip, _ => (now, 1), (_, o) => now - o.Start > TimeSpan.FromHours(1) ? (now, 1) : (o.Start, o.Count + 1));
        if (Hits.Count > 20000) foreach (var k in Hits.Where(x => now - x.Value.Start > TimeSpan.FromHours(1)).Select(x => x.Key).ToList()) Hits.TryRemove(k, out _);
        return v.Count > perHour;
    }
    private static IResult Busy() => Results.Problem(title: "Too many tries from this connection. Please try again in an hour.", statusCode: 429);
    private static IResult FileOut((byte[] Data, string Type, string Name) f, bool inline) =>
        Results.File(f.Data, f.Type, inline ? null : f.Name, enableRangeProcessing: false);

    public static void MapHrEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/hr/hiring").RequireAuthorization();
        g.MapGet("/users", (string? q, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.UsersAsync(q, Caller(http.User)))));
        g.MapGet("/summary", (HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.SummaryAsync(Caller(http.User)))));

        // manpower requisition (MRF) and its approval matrix (change 082)
        g.MapGet("/requisitions", (string? scope, string? status, int? departmentId, string? q, HiringService s, HttpContext http) =>
            Run(async () => Results.Ok(await s.RequisitionsAsync(scope, status, departmentId, q, Caller(http.User)))));
        g.MapGet("/requisition", (int id, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.RequisitionOneAsync(id, Caller(http.User)))));
        g.MapPost("/requisitions", (int? id, MrfEdit b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.SaveRequisitionAsync(id, b, Caller(http.User)))));
        g.MapPost("/requisitions/submit", (int? id, MrfEdit b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.SubmitRequisitionAsync(id, b, Caller(http.User)))));
        g.MapPost("/requisitions/act", (int id, MrfAct b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.ActOnRequisitionAsync(id, b, Caller(http.User)))));
        g.MapPost("/requisitions/withdraw", (int id, MrfAct b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.WithdrawRequisitionAsync(id, b, Caller(http.User)))));
        g.MapPost("/requisitions/route", (MrfRouteAsk b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.PreviewRouteAsync(b, Caller(http.User)))));
        g.MapGet("/requisitions/employees", (string? q, int? departmentId, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.ExitEmployeesAsync(q, departmentId, Caller(http.User)))));
        // candidate review (change 083)
        g.MapGet("/review/tree", (HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.ReviewTreeAsync(Caller(http.User)))));
        g.MapGet("/review/list", (int? openingId, string? category, int? departmentId, string? stage, string? q, HiringService s, HttpContext http) =>
            Run(async () => Results.Ok(await s.ReviewListAsync(openingId, category, departmentId, stage, q, Caller(http.User)))));
        g.MapGet("/review/file", (int id, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.ReviewFileAsync(id, Caller(http.User)))));
        g.MapPost("/review/save", (int id, ReviewInput b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.SaveReviewAsync(id, b, Caller(http.User)))));
        g.MapPost("/review/bulk", (BulkReviewInput b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.BulkReviewAsync(b, Caller(http.User)))));
        g.MapGet("/review/targets", (HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.MoveTargetsAsync(Caller(http.User)))));
        g.MapPost("/review/move", (int id, MoveInput b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.MoveApplicationAsync(id, b, Caller(http.User)))));
        g.MapGet("/review/subdepartments", (HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.SubDepartmentsAsync(Caller(http.User)))));
        g.MapGet("/review/scopes", (HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.ScopesAsync(Caller(http.User)))));
        g.MapPost("/review/scopes", (int? id, ScopeEdit b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.SaveScopeAsync(id, b, Caller(http.User)))));
        g.MapGet("/mrf-matrix", (HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.MatrixAsync(Caller(http.User)))));
        g.MapPost("/mrf-matrix/authority", (MrfAuthorityEdit b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.SaveAuthorityAsync(b, Caller(http.User)))));
        g.MapPost("/mrf-matrix/approver", (int? id, MrfApproverEdit b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.SaveApproverAsync(id, b, Caller(http.User)))));
        g.MapPost("/mrf-matrix/rule", (int? id, MrfRuleEdit b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.SaveRuleAsync(id, b, Caller(http.User)))));

        g.MapGet("/openings", (string? status, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.OpeningsAsync(status, Caller(http.User)))));
        g.MapPost("/openings", (OpeningEdit b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.SaveOpeningAsync(null, b, Caller(http.User)))));
        g.MapPut("/openings", (int id, OpeningEdit b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.SaveOpeningAsync(id, b, Caller(http.User)))));

        g.MapGet("/applications", (int? openingId, string? stage, string? q, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.ApplicationsAsync(openingId, stage, q, Caller(http.User)))));
        g.MapGet("/application", (int id, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.ApplicationAsync(id, Caller(http.User)))));
        g.MapPost("/applications", (ApplyInput b, HiringService s, HttpContext http) => Run(async () =>
        {
            var who = Caller(http.User);
            var (_, id) = await s.ApplyAsync(b, false, who);
            return Results.Ok(await s.ApplicationAsync(id, who));
        }));
        g.MapGet("/resume", (int id, bool? view, HiringService s, HttpContext http) => Run(async () => FileOut(await s.ResumeAsync(id, Caller(http.User)), view == true)));
        g.MapPost("/stage", (int id, StageInput b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.StageAsync(id, b, Caller(http.User)))));
        g.MapPost("/interviews", (ScheduleInput b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.ScheduleAsync(b, Caller(http.User)))));
        g.MapGet("/interviews/mine", (bool? all, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.MyInterviewsAsync(all == true, Caller(http.User)))));
        g.MapPost("/interviews/result", (int id, ResultInput b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.ResultAsync(id, b, Caller(http.User)))));
        g.MapPost("/offer", (int id, OfferInput b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.OfferAsync(id, b, Caller(http.User)))));
        g.MapPost("/response", (int id, ResponseInput b, HiringService s, HttpContext http) => Run(async () =>
        {
            var who = Caller(http.User);
            await s.RespondAsync(id, null, b, who);
            return Results.Ok(await s.ApplicationAsync(id, who));
        }));
        g.MapPost("/docs", (int id, DocInput b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.AddDocAsync(id, null, b, Caller(http.User)))));
        g.MapPost("/docs/check", (int id, DocCheckInput b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.CheckDocAsync(id, b, Caller(http.User)))));
        g.MapGet("/docs/file", (int id, bool? view, HiringService s, HttpContext http) => Run(async () => FileOut(await s.DocFileAsync(id, Caller(http.User)), view == true)));
        g.MapPost("/join", (int id, JoinInput b, HiringService s, HttpContext http) => Run(async () => Results.Ok(await s.JoinAsync(id, b, Caller(http.User)))));

        // ---- public: the careers page and the candidate's own page
        app.MapGet("/api/public/careers", (HiringService s) => Run(async () => Results.Ok(await s.PublicOpeningsAsync()))).AllowAnonymous();
        app.MapPost("/api/public/careers/apply", (ApplyInput b, HiringService s, HttpContext http) => Run(async () =>
        {
            if (TooMany(http, 30)) return Busy();
            var (no, _) = await s.ApplyAsync(b, true, null);
            return Results.Ok(new { appNo = no });
        })).AllowAnonymous().DisableAntiforgery();
        app.MapGet("/api/public/candidate", (string? k, HiringService s, HttpContext http) => Run(async () =>
        {
            if (TooMany(http, 300)) return Busy();
            return Results.Ok(await s.PortalAsync(k));
        })).AllowAnonymous();
        app.MapPost("/api/public/candidate/respond", (string? k, ResponseInput b, HiringService s, HttpContext http) => Run(async () =>
        {
            if (TooMany(http, 300)) return Busy();
            await s.PortalAsync(k);   // checks the key
            await s.RespondAsync(null, k!.ToLowerInvariant(), b, null);
            return Results.Ok(await s.PortalAsync(k));
        })).AllowAnonymous().DisableAntiforgery();
        app.MapPost("/api/public/candidate/doc", (string? k, DocInput b, HiringService s, HttpContext http) => Run(async () =>
        {
            if (TooMany(http, 300)) return Busy();
            await s.PortalAsync(k);
            await s.AddDocAsync(null, k!.ToLowerInvariant(), b, null);
            return Results.Ok(await s.PortalAsync(k));
        })).AllowAnonymous().DisableAntiforgery();

        // ================================================================== CBT (change 084)
        var cb = app.MapGroup("/api/hr/cbt").RequireAuthorization();
        cb.MapGet("/exams", (CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.ExamsAsync(Caller(http.User)))));
        cb.MapGet("/exam", (int id, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.ExamAsync(id, Caller(http.User)))));
        cb.MapPost("/exams", (int? id, CbtExamEdit b, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.SaveExamAsync(id, b, Caller(http.User)))));
        cb.MapPost("/exam/blueprint", (int id, CbtBlueprintInput b, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.SaveBlueprintAsync(id, b, Caller(http.User)))));
        cb.MapPost("/exam/link", (int id, CbtOnInput b, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.SetExamLinkAsync(id, b, Caller(http.User)))));
        cb.MapGet("/preview", (int examId, int? applicationId, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.PreviewAsync(examId, applicationId, Caller(http.User)))));
        cb.MapGet("/questions", (int? examId, bool? common, string? q, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.QuestionsAsync(examId, common == true, q, Caller(http.User)))));
        cb.MapPost("/questions", (int? id, CbtQuestionEdit b, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.SaveQuestionAsync(id, b, Caller(http.User)))));
        cb.MapPost("/questions/active", (CbtActiveInput b, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.SetActiveAsync(b, Caller(http.User)))));
        cb.MapPost("/questions/import", (CbtImport b, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.ImportAsync(b, Caller(http.User)))));
        cb.MapGet("/mappings", (CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.MappingsAsync(Caller(http.User)))));
        cb.MapPost("/mappings", (int? id, CbtMappingEdit b, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.SaveMappingAsync(id, b, Caller(http.User)))));
        cb.MapGet("/coverage", (CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.CoverageAsync(Caller(http.User)))));
        cb.MapGet("/status", (int applicationId, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.StatusAsync(applicationId, Caller(http.User)))));
        cb.MapPost("/invite", (CbtInviteInput b, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.InviteAsync(b, Caller(http.User)))));
        cb.MapPost("/reattempt", (CbtInviteInput b, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.ReattemptAsync(b, Caller(http.User)))));
        cb.MapGet("/links", (CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.LinksAsync(Caller(http.User)))));
        cb.MapPost("/links/common", (CbtOnInput b, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.SetCommonLinkAsync(b, Caller(http.User)))));
        cb.MapPost("/sessions", (int? id, CbtSessionEdit b, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.SaveSessionAsync(id, b, Caller(http.User)))));
        cb.MapPost("/sessions/delete", (int id, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.DeleteSessionAsync(id, Caller(http.User)))));
        cb.MapGet("/calls", (DateOnly? day, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.CallBoardAsync(day, Caller(http.User)))));
        cb.MapPost("/calls", (CbtCallInput b, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.CallAsync(b, Caller(http.User)))));
        cb.MapPost("/calls/status", (CbtCallStatusInput b, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.CallStatusAsync(b, Caller(http.User)))));
        cb.MapGet("/monitor", (DateOnly? day, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.MonitorAsync(day, Caller(http.User)))));
        cb.MapPost("/attempts/reset", (int id, CbtReasonInput b, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.ResetAttemptAsync(id, b, Caller(http.User)))));
        cb.MapPost("/attempts/reopen", (int id, CbtReasonInput b, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.ReopenPart2Async(id, b, Caller(http.User)))));
        cb.MapGet("/locks", (CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.LocksAsync(Caller(http.User)))));
        cb.MapPost("/locks/unlock", (CbtUnlockInput b, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.UnlockAsync(b, Caller(http.User)))));
        cb.MapGet("/results", (int? examId, DateOnly? from, DateOnly? to, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.ResultsAsync(examId, from, to, Caller(http.User)))));
        cb.MapGet("/sheet", (int attemptId, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.SheetAsync(attemptId, Caller(http.User)))));
        cb.MapGet("/psych", (int? examId, DateOnly? from, DateOnly? to, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.PsychBoardAsync(examId, from, to, Caller(http.User)))));
        cb.MapGet("/psych/one", (int attemptId, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.PsychOneAsync(attemptId, Caller(http.User)))));
        cb.MapPost("/psych/review", (CbtPsychReviewInput b, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.PsychReviewAsync(b, Caller(http.User)))));
        cb.MapPost("/psych/reopen", (int id, CbtReasonInput b, CbtService s, HttpContext http) => Run(async () => Results.Ok(await s.PsychReopenAsync(id, b, Caller(http.User)))));

        // the candidate's exam page (no sign-in): the token, or the application number on an open link
        app.MapGet("/api/public/exam", (string? t, CbtService s) => Run(async () => Results.Ok(await s.InfoAsync(t)))).AllowAnonymous();
        app.MapPost("/api/public/exam/start", (string? t, CbtService s) => Run(async () => Results.Ok(await s.StartAsync(t)))).AllowAnonymous().DisableAntiforgery();
        app.MapPost("/api/public/exam/save", (string? t, CbtSaveInput b, CbtService s) => Run(async () => Results.Ok(await s.SaveAsync(t, b)))).AllowAnonymous().DisableAntiforgery();
        app.MapPost("/api/public/exam/part2", (string? t, CbtSaveInput b, CbtService s) => Run(async () => Results.Ok(await s.Part2Async(t, b)))).AllowAnonymous().DisableAntiforgery();
        app.MapPost("/api/public/exam/submit", (string? t, CbtSaveInput b, CbtService s) => Run(async () => Results.Ok(await s.SubmitAsync(t, b)))).AllowAnonymous().DisableAntiforgery();
        app.MapGet("/api/public/exam/open", (string? exam, CbtService s) => Run(async () => Results.Ok(await s.OpenInfoAsync(exam)))).AllowAnonymous();
        app.MapPost("/api/public/exam/checkin", (CbtCheckIn b, CbtService s, HttpContext http) =>
            Run(async () => Results.Ok(await s.CheckInAsync(b, http.Connection.RemoteIpAddress?.ToString() ?? "?")))).AllowAnonymous().DisableAntiforgery();
    }
}
