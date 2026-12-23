using Dapper;
using Hmis.Api.Auth;
using Hmis.Api.Data;
using Hmis.Api.Framework;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Studio reports.
///   Any signed-in user (each report checks its roles and the data's permissions):
///     GET  /api/fx/reports/library                 reports this user may run
///     GET  /api/fx/reports/run-info?code=          questions, date field and columns of one report
///     POST /api/fx/reports/run?code=               runs it: { from, to, params: { key: value | [values] }, limit }
///     GET  /api/fx/pick/values?kind=doctor|department|payer   names for report questions
///     GET  /api/fx/reports/values?code=&key=&q=&from=&to=   values for a pick list (text columns, up to 500)
///   fx.reports.design:
///     POST /api/fx/report-sources/values           the same while designing: { source, key, q, from, to }
///     GET  /api/fx/report-sources                  data views to build on
///     GET  /api/fx/reports?all=1   GET /api/fx/reports/one?id=   POST /api/fx/reports   PUT /api/fx/reports?id=
///     POST /api/fx/reports/preview                 runs an unsaved design (200 rows)
///   fx.reports.sql (SQL queries, change 031):
///     GET  /api/fx/report-queries   GET /api/fx/report-queries/one?id=
///     POST /api/fx/report-queries/test             tries a query without saving it (200 rows)
///     POST /api/fx/report-queries   PUT /api/fx/report-queries?id=
/// </summary>
public static class ReportEndpoints
{
    private static async Task<IResult> Run(HttpContext http, Func<ReportService.Caller, Task<IResult>> work)
    {
        var fac = http.User.FacilityId();
        if (fac == 0) return Results.Problem(title: "Your account has no facility. Ask IT to assign one.", statusCode: 403);
        if (http.User.HasClaim("pwchange", "1")) return Results.Problem(title: "Change your password first.", statusCode: 403);
        var who = new ReportService.Caller(fac, http.User.Username(),
            http.User.FindAll("role").Select(c => c.Value).ToArray(), http.User.FindAll("perm").Select(c => c.Value).ToArray());
        try { return await work(who); }
        catch (ValidationFailed v)
        {
            var title = v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message;
            return Results.ValidationProblem(v.Errors, title: title);
        }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (Forbidden f) { return Results.Problem(title: f.Message, statusCode: 403); }
        catch (OpdConflict x) { return Results.Problem(title: x.Message, statusCode: 409); }
    }

    public static void MapReportEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/fx/reports").RequireAuthorization();
        g.MapGet("/library", (ReportService svc, HttpContext http) => Run(http, async who => Results.Ok(await svc.LibraryAsync(who))));
        g.MapGet("/run-info", (string? code, ReportService svc, HttpContext http) => Run(http, async who => Results.Ok(await svc.RunInfoAsync(code, who))));
        g.MapPost("/run", (string? code, ReportRunInput body, ReportService svc, HttpContext http) => Run(http, async who => Results.Ok(await svc.RunAsync(code, body, who))));
        g.MapGet("/values", (string? code, string? key, string? q, DateOnly? from, DateOnly? to, ReportService svc, HttpContext http) =>
            Run(http, async who => Results.Ok(await svc.RunValuesAsync(code, key, q, from, to, who))));

        g.MapGet("", (string? all, ReportService svc, HttpContext http) => Run(http, async _ => Results.Ok(await svc.ReportsAsync(all is "1" or "true"))))
            .RequireAuthorization(Permissions.FxDesignAny);
        g.MapGet("/one", (int id, ReportService svc, HttpContext http) => Run(http, async _ => Results.Ok(await svc.ReportAsync(id))))
            .RequireAuthorization(Permissions.FxReportsDesign);
        g.MapPost("", (ReportSave body, ReportService svc, HttpContext http) => Run(http, async who => Results.Ok(await svc.SaveReportAsync(null, body, who))))
            .RequireAuthorization(Permissions.FxReportsDesign);
        g.MapPut("", (int id, ReportSave body, ReportService svc, HttpContext http) => Run(http, async who => Results.Ok(await svc.SaveReportAsync(id, body, who))))
            .RequireAuthorization(Permissions.FxReportsDesign);
        g.MapPost("/preview", (ReportPreviewInput body, ReportService svc, HttpContext http) => Run(http, async who => Results.Ok(await svc.PreviewAsync(body, who))))
            .RequireAuthorization(Permissions.FxReportsDesign);

        app.MapGet("/api/fx/report-sources", (ReportService svc, HttpContext http) => Run(http, async who => Results.Ok(await svc.SourcesAsync(who))))
            .RequireAuthorization(Permissions.FxReportsDesign);
        app.MapPost("/api/fx/report-sources/values", (ValuesInput body, ReportService svc, HttpContext http) => Run(http, async who => Results.Ok(await svc.DesignValuesAsync(body, who))))
            .RequireAuthorization(Permissions.FxReportsDesign);

        // change 077: report layouts (page designer)
        var l = app.MapGroup("/api/fx/layouts").RequireAuthorization();
        l.MapGet("/library", (LayoutService s, HttpContext http) => Run(http, async who => Results.Ok(await s.LibraryAsync(who))));
        l.MapGet("/prints", (string? doc, LayoutService s, HttpContext http) => Run(http, async who => Results.Ok(await s.PrintsAsync(doc, who))));   // change 078
        l.MapGet("/run-info", (string? code, LayoutService s, HttpContext http) => Run(http, async who => Results.Ok(await s.RunInfoAsync(code, who))));
        l.MapPost("/run", (string? code, ReportRunInput body, LayoutService s, HttpContext http) => Run(http, async who => Results.Ok(await s.RunAsync(code, body, who))));
        l.MapGet("/values", (string? code, string? key, string? q, DateOnly? from, DateOnly? to, LayoutService s, HttpContext http) =>
            Run(http, async who => Results.Ok(await s.RunValuesAsync(code, key, q, from, to, who))));
        l.MapGet("", (string? all, LayoutService s, HttpContext http) => Run(http, async _ => Results.Ok(await s.ListAsync(all is "1" or "true")))).RequireAuthorization(Permissions.FxLayoutsDesign);
        l.MapGet("/one", (int id, LayoutService s, HttpContext http) => Run(http, async _ => Results.Ok(await s.OneAsync(id)))).RequireAuthorization(Permissions.FxLayoutsDesign);
        l.MapPost("", (LayoutSave body, LayoutService s, HttpContext http) => Run(http, async who => Results.Ok(await s.SaveAsync(null, body, who)))).RequireAuthorization(Permissions.FxLayoutsDesign);
        l.MapPut("", (int id, LayoutSave body, LayoutService s, HttpContext http) => Run(http, async who => Results.Ok(await s.SaveAsync(id, body, who)))).RequireAuthorization(Permissions.FxLayoutsDesign);
        l.MapPost("/copy", (int id, LayoutService s, HttpContext http) => Run(http, async who => Results.Ok(await s.CopyAsync(id, who)))).RequireAuthorization(Permissions.FxLayoutsDesign);
        l.MapGet("/versions", (int id, LayoutService s, HttpContext http) => Run(http, async _ => Results.Ok(await s.VersionsAsync(id)))).RequireAuthorization(Permissions.FxLayoutsDesign);
        l.MapGet("/version", (int id, int v, LayoutService s, HttpContext http) => Run(http, async _ => Results.Ok(await s.VersionAsync(id, v)))).RequireAuthorization(Permissions.FxLayoutsDesign);
        l.MapPost("/preview", (LayoutPreviewInput body, LayoutService s, HttpContext http) => Run(http, async who => Results.Ok(await s.PreviewAsync(body, who)))).RequireAuthorization(Permissions.FxLayoutsDesign);
        l.MapGet("/sources", (ReportService svc, HttpContext http) => Run(http, async who => Results.Ok(await svc.SourcesAsync(who)))).RequireAuthorization(Permissions.FxLayoutsDesign);
        l.MapPost("/source-values", (ValuesInput body, ReportService svc, HttpContext http) => Run(http, async who => Results.Ok(await svc.DesignValuesAsync(body, who)))).RequireAuthorization(Permissions.FxLayoutsDesign);

        var q = app.MapGroup("/api/fx/report-queries").RequireAuthorization(Permissions.FxReportsSql);
        q.MapGet("", (ReportService svc, HttpContext http) => Run(http, async _ => Results.Ok(await svc.QueriesAsync())));
        q.MapGet("/one", (int id, ReportService svc, HttpContext http) => Run(http, async _ => Results.Ok(await svc.QueryAsync(id))));
        q.MapPost("/test", (QueryTest body, ReportService svc, HttpContext http) => Run(http, async who => Results.Ok(await svc.TestQueryAsync(body, who))));
        q.MapPost("", (QuerySave body, ReportService svc, HttpContext http) => Run(http, async who => Results.Ok(await svc.SaveQueryAsync(null, body, who))));
        q.MapPut("", (int id, QuerySave body, ReportService svc, HttpContext http) => Run(http, async who => Results.Ok(await svc.SaveQueryAsync(id, body, who))));

        // Names for report questions (the views show names, so the questions pick names too).
        app.MapGet("/api/fx/pick/values", async (string? kind, Db db, HttpContext http) =>
        {
            var fac = http.User.FacilityId();
            await using var c = await db.OpenAsync();
            var sql = kind switch
            {
                "doctor" => "SELECT FullName FROM opd.Doctor WHERE FacilityId = @fac AND IsActive = 1 ORDER BY FullName",
                "department" => "SELECT Name FROM core.Department WHERE FacilityId = @fac AND IsActive = 1 ORDER BY Name",
                "payer" => "SELECT Name FROM core.Payer WHERE IsActive = 1 ORDER BY Name",
                _ => null
            };
            if (sql is null) return Results.Problem(title: "Unknown list", statusCode: 400);
            return Results.Ok(await c.QueryAsync<string>(sql, new { fac }));
        }).RequireAuthorization();
    }
}
