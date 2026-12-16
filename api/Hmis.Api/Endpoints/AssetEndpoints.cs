using Hmis.Api.Assets;
using Hmis.Api.Auth;
using Hmis.Api.Framework;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using System.Security.Claims;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Asset Management and Complaints &amp; Maintenance (change 039).
///   Any signed-in user:  GET /api/assets/setup   GET /api/assets/lookup?q=
///                        POST /api/mnt/tickets   GET /api/mnt/tickets?scope=mine|assigned|team|all&amp;status=&amp;vertical=&amp;kind=&amp;q=&amp;days=
///                        GET /api/mnt/tickets/one?id=   POST /api/mnt/tickets/act?id=  (what each person may do is decided per ticket)
///   assets.view:         GET /api/assets?q=&amp;vertical=&amp;categoryId=&amp;departmentId=&amp;status=&amp;due=ppm|contract|down   GET /api/assets/one?id=|no=
///   assets.manage:       POST/PUT /api/assets(?id=)   POST /api/assets/move?id=   POST/PUT /api/assets/verticals(?code=)   POST/PUT /api/assets/categories(?id=)
///                        GET /api/assets/items?q=   POST /api/assets/items   GET /api/assets/intake   GET /api/assets/vendors?q=
///   mnt.work:            POST /api/mnt/tickets/parts?id=   GET /api/mnt/summary   GET /api/mnt/people?vertical=   GET /api/mnt/stores   GET /api/mnt/stock?storeId=&amp;q=
///   mnt.manage:          GET/PUT /api/mnt/teams   PUT /api/mnt/sla   POST /api/mnt/ppm/generate?days=
/// </summary>
public static class AssetEndpoints
{
    private static bool Has(ClaimsPrincipal u, params string[] perms) => u.HasClaim("role", "ADMIN") || perms.Any(p => u.HasClaim("perm", p));

    private static async Task<IResult> Run(HttpContext http, Func<MaintUser, Task<IResult>> work)
    {
        var fac = http.User.FacilityId();
        if (fac == 0) return Results.Problem(title: "Your account has no facility. Ask IT to assign one.", statusCode: 403);
        var u = http.User;
        var me = new MaintUser(fac, u.Username(), Has(u, Permissions.MntWork, Permissions.MntManage), Has(u, Permissions.MntManage), Has(u, Permissions.ScmMasters));
        try { return await work(me); }
        catch (ValidationFailed v) { return Results.ValidationProblem(v.Errors, title: v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message); }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (Forbidden f) { return Results.Problem(title: f.Message, statusCode: 403); }
        catch (OpdConflict x) { return Results.Problem(title: x.Message, statusCode: 409); }
    }

    public static void MapAssetEndpoints(this IEndpointRouteBuilder app)
    {
        var a = app.MapGroup("/api/assets").RequireAuthorization();
        a.MapGet("/setup", (AssetService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.SetupAsync(me.FacilityId))));
        a.MapGet("/lookup", (string? q, AssetService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.LookupAsync(me.FacilityId, q))));
        a.MapGet("", (string? q, string? vertical, int? categoryId, int? departmentId, string? status, string? due, int? limit, AssetService svc, HttpContext http) =>
            Run(http, async me => Results.Ok(await svc.ListAsync(me.FacilityId, q, vertical, categoryId, departmentId, status, due, limit ?? 500)))).RequireAuthorization(Permissions.AssetsRead);
        a.MapGet("/one", (long? id, string? no, AssetService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.OneAsync(id, no, me.FacilityId)))).RequireAuthorization(Permissions.AssetsRead);
        a.MapPost("", (AssetDto body, AssetService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.SaveAsync(null, body, me.FacilityId, me.Username)))).RequireAuthorization(Permissions.AssetsManage);
        a.MapPut("", (long id, AssetDto body, AssetService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.SaveAsync(id, body, me.FacilityId, me.Username)))).RequireAuthorization(Permissions.AssetsManage);
        a.MapPost("/move", (long id, AssetMove body, AssetService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.MoveAsync(id, body, me.FacilityId, me.Username)))).RequireAuthorization(Permissions.AssetsManage);
        // Issue from a store to a department, return to a store (change 059): slips with the assets and their parts.
        a.MapPost("/issue", (AssetIssueNew body, AssetService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.IssueAsync("ISSUE", body, me.FacilityId, me.Username)))).RequireAuthorization(Permissions.AssetsManage);
        a.MapPost("/return", (AssetIssueNew body, AssetService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.IssueAsync("RETURN", body, me.FacilityId, me.Username)))).RequireAuthorization(Permissions.AssetsManage);
        a.MapGet("/issues", (int? days, AssetService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.IssuesAsync(me.FacilityId, days ?? 90)))).RequireAuthorization(Permissions.AssetsRead);
        a.MapGet("/issues/one", (long id, AssetService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.IssueOneAsync(id, me.FacilityId)))).RequireAuthorization(Permissions.AssetsRead);
        a.MapPost("/verticals", (VerticalDto body, AssetService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.SaveVerticalAsync(null, body, me.Username)))).RequireAuthorization(Permissions.AssetsManage);
        a.MapPut("/verticals", (string code, VerticalDto body, AssetService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.SaveVerticalAsync(code, body, me.Username)))).RequireAuthorization(Permissions.AssetsManage);
        a.MapPost("/categories", (AssetCategoryDto body, AssetService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.SaveCategoryAsync(null, body, me.Username)))).RequireAuthorization(Permissions.AssetsManage);
        a.MapPut("/categories", (int id, AssetCategoryDto body, AssetService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.SaveCategoryAsync(id, body, me.Username)))).RequireAuthorization(Permissions.AssetsManage);
        a.MapPost("/names", (AssetNameEdit body, AssetService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.SaveNameAsync(null, body, me.FacilityId, me.Username)))).RequireAuthorization(Permissions.AssetsManage);
        a.MapPut("/names", (int id, AssetNameEdit body, AssetService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.SaveNameAsync(id, body, me.FacilityId, me.Username)))).RequireAuthorization(Permissions.AssetsManage);
        a.MapGet("/items", (string? q, AssetService svc, HttpContext http) => Run(http, async _ => Results.Ok(await svc.AssetItemsAsync(q)))).RequireAuthorization(Permissions.AssetsRead);
        a.MapPost("/items", (AssetItemEdit body, AssetService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.SetAssetItemAsync(body, me.Username)))).RequireAuthorization(Permissions.AssetsManage);
        a.MapGet("/intake", (AssetService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.IntakeAsync(me.FacilityId)))).RequireAuthorization(Permissions.AssetsRead);
        a.MapGet("/vendors", (string? q, MaintService svc, HttpContext http) => Run(http, async _ => Results.Ok(await svc.VendorsAsync(q)))).RequireAuthorization(Permissions.AssetsManage);

        var m = app.MapGroup("/api/mnt").RequireAuthorization();
        m.MapPost("/tickets", (TicketNew body, MaintService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.RaiseAsync(body, me))));
        m.MapGet("/tickets", (string? scope, string? status, string? vertical, string? kind, string? q, int? days, MaintService svc, HttpContext http) =>
            Run(http, async me => Results.Ok(await svc.ListAsync(me, scope, status, vertical, kind, q, days ?? 90))));
        m.MapGet("/tickets/one", (long id, MaintService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.OneAsync(id, me))));
        m.MapPost("/tickets/act", (long id, TicketAction body, MaintService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.ActAsync(id, body, me))));
        m.MapPost("/tickets/parts", (long id, PartIssue body, MaintService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.IssuePartAsync(id, body, me)))).RequireAuthorization(Permissions.MntWork);
        m.MapGet("/summary", (MaintService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.SummaryAsync(me)))).RequireAuthorization(Permissions.AssetsRead);
        m.MapGet("/people", (string vertical, MaintService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.PeopleAsync(vertical, me.FacilityId)))).RequireAuthorization(Permissions.AssetsRead);
        m.MapGet("/stores", (MaintService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.StoresAsync(me)))).RequireAuthorization(Permissions.MntWork);
        m.MapGet("/stock", (int storeId, string? q, MaintService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.StockAsync(storeId, q, me)))).RequireAuthorization(Permissions.MntWork);
        m.MapGet("/teams", (MaintService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.TeamsAsync(me.FacilityId)))).RequireAuthorization(Permissions.AssetsRead);
        m.MapPut("/teams", (TeamEdit body, MaintService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.SaveTeamAsync(body, me.Username)))).RequireAuthorization(Permissions.MntManage);
        m.MapPut("/sla", (List<SlaRow> body, MaintService svc, HttpContext http) => Run(http, async me => Results.Ok(await svc.SaveSlaAsync(body, me.Username)))).RequireAuthorization(Permissions.MntManage);
        m.MapPost("/ppm/generate", (int? days, MaintService svc, HttpContext http) =>
            Run(http, async me => Results.Ok(new { made = await svc.GeneratePpmAsync(me.FacilityId, days ?? 30, me.Username) }))).RequireAuthorization(Permissions.MntManage);
    }
}
