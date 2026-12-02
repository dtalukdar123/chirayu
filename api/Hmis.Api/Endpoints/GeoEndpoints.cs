using Hmis.Api.Auth;
using Hmis.Api.Geo;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Location masters (changes 032, 033).
///   Any signed-in user:
///     GET /api/geo/states                         states and union territories
///     GET /api/geo/districts?state=RJ             districts of a state
///     GET /api/geo/cities?districtId=&q=          cities of a district (verified first)
///     GET /api/geo/pin?pin=302017                 district(s), state, localities and cities for a PIN code
///   masters.lookups (Admin > Locations):
///     GET  /api/geo/districts?state=&all=1        with inactive ones, city and patient counts
///     GET  /api/geo/cities?review=1&state=        cities typed at registration, to review
///     POST /api/geo/cities   PUT /api/geo/cities?id=   POST /api/geo/cities/merge?id=&into=
///     PUT  /api/geo/districts?id=                 name, LGD code, active
///     GET  /api/geo/unlinked                      addresses not linked to a district;  POST /api/geo/link
/// </summary>
public static class GeoEndpoints
{
    public sealed record LinkInput(string? City, string? District, string? State, int DistrictId, string? CityName);

    private static async Task<IResult> Run(HttpContext http, Func<string, Task<IResult>> work)
    {
        try { return await work(http.User.Username()); }
        catch (ValidationFailed v) { return Results.ValidationProblem(v.Errors, title: v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message); }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (OpdConflict x) { return Results.Problem(title: x.Message, statusCode: 409); }
    }

    public static void MapGeoEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/geo").RequireAuthorization();
        const string Edit = Permissions.MastersLookups;
        g.MapGet("/states", (GeoService s, HttpContext h) => Run(h, async _ => Results.Ok(await s.StatesAsync())));
        g.MapGet("/districts", (string? state, string? all, GeoService s, HttpContext h) =>
            Run(h, async _ => Results.Ok(await s.DistrictsAsync(state, all is "1" && (h.User.HasClaim("perm", Edit) || h.User.HasClaim("role", "ADMIN"))))));
        g.MapGet("/cities", (int? districtId, string? state, string? q, string? review, string? all, GeoService s, HttpContext h) =>
        {
            var editor = h.User.HasClaim("perm", Edit) || h.User.HasClaim("role", "ADMIN");
            return Run(h, async _ => Results.Ok(await s.CitiesAsync(districtId, state, q, review is "1" && editor, all is "1" && editor)));
        });
        g.MapGet("/pin", (string? pin, GeoService s, HttpContext h) => Run(h, async _ => Results.Ok(await s.PinAsync(pin))));

        g.MapPost("/cities", (CitySave body, GeoService s, HttpContext h) => Run(h, async by => Results.Ok(await s.SaveCityAsync(null, body, by)))).RequireAuthorization(Edit);
        g.MapPut("/cities", (int id, CitySave body, GeoService s, HttpContext h) => Run(h, async by => Results.Ok(await s.SaveCityAsync(id, body, by)))).RequireAuthorization(Edit);
        g.MapPost("/cities/merge", (int id, int into, GeoService s, HttpContext h) => Run(h, async by => Results.Ok(await s.MergeCityAsync(id, into, by)))).RequireAuthorization(Edit);
        g.MapPut("/districts", (int id, DistrictSave body, GeoService s, HttpContext h) => Run(h, async by => Results.Ok(await s.SaveDistrictAsync(id, body, by)))).RequireAuthorization(Edit);
        g.MapGet("/unlinked", (GeoService s, HttpContext h) => Run(h, async _ => Results.Ok(await s.UnlinkedAsync()))).RequireAuthorization(Edit);
        g.MapPost("/link", (LinkInput body, GeoService s, HttpContext h) =>
            Run(h, async by => Results.Ok(new { linked = await s.LinkAsync(body.City, body.District, body.State, body.DistrictId, body.CityName, by) }))).RequireAuthorization(Edit);
    }
}
