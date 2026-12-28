using System.Security.Claims;
using Hmis.Api.Auth;
using Hmis.Api.Hr;
using Hmis.Api.Icu;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Critical care (change 115), under /api/icu: board; flowsheet (GET ?admissionId=&date=, POST ?admissionId=); scores (GET ?admissionId=, POST ?admissionId=).
/// </summary>
public static class IcuEndpoints
{
    private static HrCaller Caller(ClaimsPrincipal u) => new(u.FacilityId(), u.Username(),
        u.FindAll("role").Select(c => c.Value).ToHashSet(StringComparer.Ordinal),
        u.FindAll("perm").Select(c => c.Value).ToHashSet(StringComparer.Ordinal));

    private static async Task<IResult> Run(ClaimsPrincipal u, string[] need, Func<HrCaller, Task<IResult>> work)
    {
        var who = Caller(u);
        if (who.FacilityId == 0) return Results.Problem(title: "Your account has no unit. Ask IT to assign one.", statusCode: 403);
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

    private static readonly string[] See = { "icu.view", "icu.chart", "icu.score" };
    private static readonly string[] Chart = { "icu.chart" };
    private static readonly string[] Score = { "icu.score" };

    public static void MapIcuEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/icu").RequireAuthorization();
        g.MapGet("/board", (IcuService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.BoardAsync(w))));
        g.MapGet("/flowsheet", (long admissionId, DateOnly? date, IcuService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.FlowsheetAsync(w, admissionId, date))));
        g.MapPost("/flowsheet", (long admissionId, FlowInput b, IcuService s, ClaimsPrincipal u) => Run(u, Chart, async w => Results.Ok(await s.SaveFlowAsync(w, admissionId, b))));
        g.MapGet("/scores", (long admissionId, IcuService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.ScoresAsync(w, admissionId))));
        g.MapPost("/scores", (long admissionId, ScoreInput b, IcuService s, ClaimsPrincipal u) => Run(u, Score, async w => Results.Ok(await s.SaveScoreAsync(w, admissionId, b))));
    }
}
