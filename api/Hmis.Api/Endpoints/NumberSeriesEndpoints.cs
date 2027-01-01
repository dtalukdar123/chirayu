using System.Security.Claims;
using Hmis.Api.Auth;
using Hmis.Api.Hr;
using Hmis.Api.Framework;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Number series (change 117), under /api/number-series: GET (all series of the caller's unit); POST ?key= (save one).
/// </summary>
public static class NumberSeriesEndpoints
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


    private static readonly string[] See = { "masters.view", "masters.facilities" };
    private static readonly string[] Edit = { "masters.facilities" };

    public static void MapNumberSeriesEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/api/number-series").RequireAuthorization();
        g.MapGet("", (NumberSeries s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.ListAsync(w))));
        g.MapPost("", (string key, SeriesInput b, NumberSeries s, ClaimsPrincipal u) => Run(u, Edit, async w => Results.Ok(await s.SaveAsync(w, key, b))));
    }
}
