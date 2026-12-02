using Hmis.Api.Auth;
using Hmis.Api.Framework;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Studio › Dashboards (change 037). The tiles run through POST /api/fx/reports/run, so each report's roles and data permissions apply.
///   Any signed-in user:
///     GET  /api/fx/dashboards                  dashboards this user may open
///     GET  /api/fx/dashboards/one?code=D0001   one, with its tiles
///   fx.dashboards.design:
///     GET  /api/fx/dashboards?all=1   POST /api/fx/dashboards   PUT /api/fx/dashboards?id=
/// </summary>
public static class DashboardEndpoints
{
    private static async Task<IResult> Run(HttpContext http, Func<string, string[], bool, Task<IResult>> work)
    {
        if (http.User.FacilityId() == 0) return Results.Problem(title: "Your account has no facility. Ask IT to assign one.", statusCode: 403);
        if (http.User.HasClaim("pwchange", "1")) return Results.Problem(title: "Change your password first.", statusCode: 403);
        var roles = http.User.FindAll("role").Select(c => c.Value).ToArray();
        var designer = roles.Contains("ADMIN") || http.User.HasClaim("perm", Permissions.FxDashboardsDesign);
        try { return await work(http.User.Username(), roles, designer); }
        catch (ValidationFailed v) { return Results.ValidationProblem(v.Errors, title: v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message); }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (Forbidden f) { return Results.Problem(title: f.Message, statusCode: 403); }
        catch (OpdConflict x) { return Results.Problem(title: x.Message, statusCode: 409); }
    }

    private static ReportService.Caller Who(HttpContext http) => new(http.User.FacilityId(), http.User.Username(),
        http.User.FindAll("role").Select(c => c.Value).ToArray(), http.User.FindAll("perm").Select(c => c.Value).ToArray());

    public static void MapDashboardEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/fx/dashboards").RequireAuthorization();
        g.MapGet("", (string? all, DashboardService svc, HttpContext http) =>
            Run(http, async (_, roles, designer) => Results.Ok(await svc.ListAsync(all is "1" or "true", roles, designer))));
        g.MapGet("/one", (int? id, string? code, DashboardService svc, HttpContext http) =>
            Run(http, async (_, roles, designer) => Results.Ok(await svc.OneAsync(id, code, roles, designer))));
        // Data tiles (dashboards v2): the tile is read from the saved dashboard, so a viewer can only run what the designer saved.
        g.MapPost("/tile", (string? code, string? tile, TileRunInput body, DashboardService svc, ReportService rep, HttpContext http) =>
            Run(http, async (_, roles, designer) => Results.Ok(await svc.RunTileAsync(code, tile, body, roles, designer, rep, Who(http)))));
        g.MapPost("/tile-preview", (TilePreviewInput body, DashboardService svc, ReportService rep, HttpContext http) =>
            Run(http, async (_, _, _) => Results.Ok(await svc.PreviewTileAsync(body, rep, Who(http))))).RequireAuthorization(Permissions.FxDashboardsDesign);
        g.MapPost("", (DashboardDto body, DashboardService svc, HttpContext http) =>
            Run(http, async (by, _, _) => Results.Ok(await svc.SaveAsync(null, body, by)))).RequireAuthorization(Permissions.FxDashboardsDesign);
        g.MapPut("", (int id, DashboardDto body, DashboardService svc, HttpContext http) =>
            Run(http, async (by, _, _) => Results.Ok(await svc.SaveAsync(id, body, by)))).RequireAuthorization(Permissions.FxDashboardsDesign);
    }
}
