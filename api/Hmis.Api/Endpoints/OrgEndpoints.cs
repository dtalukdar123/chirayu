using Hmis.Api.Auth;
using Hmis.Api.Opd;
using Hmis.Api.Org;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// The organisation, its logo and its units / locations. Ids go in the query string.
///   GET  /api/org/branding              names and logos for the sign-in page and every screen (no sign-in needed)
///   GET  /api/org/my-units              the units the signed-in user can work in (current one marked), with what prints need
///   GET  /api/org                       PUT /api/org                   PUT /api/org/logo  { kind: LOGO | MARK, data: data URL or null }
///   GET  /api/org/units?all=1           GET /api/org/units/one?id=     POST/PUT /api/org/units(?id=)    PUT /api/org/units/logo?id=  { data }
///   GET  /api/org/user-units?userId=    PUT /api/org/user-units?userId=  { facilityIds, defaultFacilityId }
///   POST /api/auth/switch-unit  { facilityId }   (in AuthEndpoints) a new sign-in token for another unit
/// </summary>
public static class OrgEndpoints
{
    private static async Task<IResult> Run(HttpContext http, Func<int, string, Task<IResult>> work)
    {
        try { return await work(http.User.FacilityId(), http.User.Username()); }
        catch (ValidationFailed v)
        {
            var title = v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message;
            return Results.ValidationProblem(v.Errors, title: title);
        }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (OpdConflict x) { return Results.Problem(title: x.Message, statusCode: 409); }
    }

    public static void MapOrgEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/org");

        g.MapGet("/branding", async (OrgService svc, HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-cache";
            return Results.Ok(await svc.BrandingAsync());
        }).AllowAnonymous();

        g.MapGet("/my-units", (OrgService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.MyUnitsAsync(by, fac)))).RequireAuthorization();

        g.MapGet("", (OrgService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.OrganisationAsync()))).RequireAuthorization(Permissions.MastersFacilities);
        g.MapPut("", (OrganisationEdit body, OrgService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveOrganisationAsync(body, by)))).RequireAuthorization(Permissions.MastersFacilities);
        g.MapPut("/logo", (LogoEdit body, OrgService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveLogoAsync(body, by)))).RequireAuthorization(Permissions.MastersFacilities);

        g.MapGet("/units", (string? all, OrgService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.UnitsAsync(all is "1" or "true")))).RequireAuthorization(Permissions.MastersFacilities);
        g.MapGet("/units/one", (int id, OrgService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.UnitAsync(id)))).RequireAuthorization(Permissions.MastersFacilities);
        g.MapPost("/units", (UnitEdit body, OrgService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveUnitAsync(null, body, fac, by)))).RequireAuthorization(Permissions.MastersFacilities);
        g.MapPut("/units", (int id, UnitEdit body, OrgService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveUnitAsync(id, body, fac, by)))).RequireAuthorization(Permissions.MastersFacilities);
        g.MapPut("/units/logo", (int id, LogoEdit body, OrgService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveUnitLogoAsync(id, body, by)))).RequireAuthorization(Permissions.MastersFacilities);

        g.MapGet("/user-units", (int userId, OrgService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.UserUnitsAsync(userId)))).RequireAuthorization(Permissions.AdminUsers);
        g.MapPut("/user-units", (int userId, UserUnitsEdit body, OrgService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveUserUnitsAsync(userId, body, by)))).RequireAuthorization(Permissions.AdminUsers);
    }
}
