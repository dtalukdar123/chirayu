using Hmis.Api.Auth;
using Hmis.Api.Framework;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Studio (forms and menus).
///   Any signed-in user:
///     GET  /api/fx/menu                          menu changes for the side menu and home page
///     GET  /api/fx/lookups                       active list choices, for drop-downs on designed forms
///     GET  /api/fx/pick/doctors                  active doctors, for Doctor fields
///     GET  /api/fx/forms/run?code=               a published form (if the user's role may use it)
///     GET  /api/fx/records?form=&q=&uhid=&cancelled=1&limit=     GET /api/fx/records/one?id=
///     POST /api/fx/records?form=                 PUT /api/fx/records?id=       POST /api/fx/records/cancel?id=
///   Form or menu designers:
///     GET  /api/fx/lists   GET /api/fx/roles     GET /api/fx/forms?all=1
///   fx.forms.design:
///     GET  /api/fx/forms/one?id=   POST /api/fx/forms   PUT /api/fx/forms?id=
///     POST /api/fx/forms/publish?id=               POST /api/fx/forms/copy?id=
///   Form or menu designers (read only):
///     GET  /api/fx/menu?all=1
///   fx.menu.design:
///     POST /api/fx/modules   PUT /api/fx/modules?id=
///     POST /api/fx/menu-items   PUT /api/fx/menu-items?id=   DELETE /api/fx/menu-items?id=
///     PUT  /api/fx/menu-hidden
///   Data lists (choices pulled from the database by an approved query):
///     GET  /api/fx/datalists/items?code=&q=&parent=&codes=&limit=     any signed-in user (role rules of the list apply)
///     GET  /api/fx/datalists?all=1                                    form or menu designers
///     GET  /api/fx/datalists/one?id=   POST /api/fx/datalists   PUT /api/fx/datalists?id=   POST /api/fx/datalists/test   fx.datalists.design
/// </summary>
public static class FxEndpoints
{
    private static async Task<IResult> Run(HttpContext http, Func<int, string, string[], Task<IResult>> work)
    {
        var fac = http.User.FacilityId();
        if (fac == 0) return Results.Problem(title: "Your account has no facility. Ask IT to assign one.", statusCode: 403);
        // Record access goes by role, not permission, so a user who must change their password is stopped here.
        if (http.User.HasClaim("pwchange", "1")) return Results.Problem(title: "Change your password first.", statusCode: 403);
        var roles = http.User.FindAll("role").Select(c => c.Value).ToArray();
        try { return await work(fac, http.User.Username(), roles); }
        catch (ValidationFailed v)
        {
            var title = v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message;
            return Results.ValidationProblem(v.Errors, title: title);
        }
        catch (DesignInvalid d)
        {
            return Results.Problem(title: d.Message, statusCode: 400,
                extensions: new Dictionary<string, object?> { ["problems"] = d.Problems.Select(p => new { fieldId = p.FieldId, message = p.Message }).ToArray() });
        }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (Forbidden f) { return Results.Problem(title: f.Message, statusCode: 403); }
        catch (OpdConflict x) { return Results.Problem(title: x.Message, statusCode: 409); }
    }

    public static void MapFxEndpoints(this IEndpointRouteBuilder app)
    {
        var fx = app.MapGroup("/api/fx").RequireAuthorization();

        // ---- any signed-in user
        fx.MapGet("/menu", (string? all, FxService svc, HttpContext http) =>
        {
            if (all is "1" or "true")
            {
                // Menu builder opens read-only for form designers too (it hides its buttons without fx.menu.design).
                var ok = http.User.HasClaim("role", "ADMIN") || http.User.HasClaim("perm", Permissions.FxMenuDesign) || http.User.HasClaim("perm", Permissions.FxFormsDesign);
                if (!ok) return Task.FromResult(Results.Problem(title: "Your role cannot open the menu builder.", statusCode: 403));
                return Run(http, async (_, _, _) => Results.Ok(await svc.MenuAdminAsync()));
            }
            return Run(http, async (_, _, _) => Results.Ok(await svc.MenuAsync()));
        });
        fx.MapGet("/lookups", (FxService svc, HttpContext http) => Run(http, async (_, _, _) => Results.Ok(await svc.LookupsAsync())));
        fx.MapGet("/pick/doctors", (FxService svc, HttpContext http) => Run(http, async (fac, _, _) => Results.Ok(await svc.DoctorsAsync(fac))));
        fx.MapGet("/forms/run", (string? code, FxService svc, HttpContext http) => Run(http, async (_, _, roles) => Results.Ok(await svc.RunAsync(code, roles))));

        var rec = fx.MapGroup("/records");
        rec.MapGet("", (string? form, string? q, string? uhid, string? cancelled, string? data, int? limit, FxService svc, HttpContext http) =>
            Run(http, async (fac, _, roles) => Results.Ok(await svc.RecordsAsync(form, fac, roles, q, uhid, cancelled is "1" or "true", limit ?? 100, data is "1" or "true"))));
        rec.MapGet("/one", (long id, FxService svc, HttpContext http) =>
            Run(http, async (fac, _, roles) => Results.Ok(await svc.RecordAsync(id, fac, roles))));
        rec.MapPost("", (string? form, RecordSave body, FxService svc, HttpContext http) =>
            Run(http, async (fac, by, roles) => Results.Ok(await svc.CreateRecordAsync(form, body, fac, roles, by))));
        rec.MapPut("", (long id, RecordSave body, FxService svc, HttpContext http) =>
            Run(http, async (fac, by, roles) => Results.Ok(await svc.UpdateRecordAsync(id, body, fac, roles, by))));
        rec.MapGet("/history", (long id, FxService svc, HttpContext http) =>
            Run(http, async (fac, _, roles) => Results.Ok(await svc.RecordHistoryAsync(id, fac, roles))));
        rec.MapPost("/cancel", (long id, RecordCancel body, FxService svc, HttpContext http) =>
            Run(http, async (fac, by, roles) => Results.Ok(await svc.CancelRecordAsync(id, body, fac, roles, by))));

        // ---- designers
        fx.MapGet("/lists", (FxService svc, HttpContext http) => Run(http, async (_, _, _) => Results.Ok(await svc.ListsAsync())))
            .RequireAuthorization(Permissions.FxDesignAny);
        fx.MapGet("/roles", (FxService svc, HttpContext http) => Run(http, async (_, _, _) => Results.Ok(await svc.RolesAsync())))
            .RequireAuthorization(Permissions.FxDesignAny);
        fx.MapGet("/forms", (string? all, FxService svc, HttpContext http) => Run(http, async (_, _, _) => Results.Ok(await svc.FormsAsync(all is "1" or "true"))))
            .RequireAuthorization(Permissions.FxDesignAny);

        var forms = fx.MapGroup("/forms").RequireAuthorization(Permissions.FxFormsDesign);
        forms.MapGet("/one", (int id, FxService svc, HttpContext http) => Run(http, async (_, _, _) => Results.Ok(await svc.FormAsync(id))));
        forms.MapPost("", (FormSave body, FxService svc, HttpContext http) => Run(http, async (_, by, _) => Results.Ok(await svc.CreateFormAsync(body, by))));
        forms.MapPut("", (int id, FormSave body, FxService svc, HttpContext http) => Run(http, async (_, by, _) => Results.Ok(await svc.SaveFormAsync(id, body, by))));
        forms.MapPost("/publish", (int id, FxService svc, HttpContext http) => Run(http, async (_, by, _) => Results.Ok(await svc.PublishAsync(id, by))));
        forms.MapGet("/versions", (int id, FxService svc, HttpContext http) => Run(http, async (_, _, _) => Results.Ok(await svc.FormVersionsAsync(id))));
        forms.MapGet("/version", (int id, int v, FxService svc, HttpContext http) => Run(http, async (_, _, _) => Results.Ok(await svc.FormVersionAsync(id, v))));
        forms.MapPost("/release", (int id, FxService svc, HttpContext http) => Run(http, async (_, by, _) => Results.Ok(await svc.ReleaseAsync(id, by))));
        forms.MapPost("/copy", (int id, FxService svc, HttpContext http) => Run(http, async (_, by, _) => Results.Ok(await svc.CopyFormAsync(id, by))));

        var menu = app.MapGroup("/api/fx").RequireAuthorization(Permissions.FxMenuDesign);
        menu.MapPost("/modules", (ModuleSave body, FxService svc, HttpContext http) => Run(http, async (_, by, _) => Results.Ok(await svc.SaveModuleAsync(null, body, by))));
        menu.MapPut("/modules", (int id, ModuleSave body, FxService svc, HttpContext http) => Run(http, async (_, by, _) => Results.Ok(await svc.SaveModuleAsync(id, body, by))));
        menu.MapPost("/menu-items", (MenuItemSave body, FxService svc, HttpContext http) =>
            Run(http, async (_, by, _) => Results.Ok(new { id = await svc.SaveMenuItemAsync(null, body, by) })));
        menu.MapPut("/menu-items", (int id, MenuItemSave body, FxService svc, HttpContext http) =>
            Run(http, async (_, by, _) => Results.Ok(new { id = await svc.SaveMenuItemAsync(id, body, by) })));
        menu.MapDelete("/menu-items", (int id, FxService svc, HttpContext http) =>
            Run(http, async (_, by, _) => { await svc.DeleteMenuItemAsync(id, by); return Results.NoContent(); }));
        menu.MapPut("/menu-hidden", (HiddenSave body, FxService svc, HttpContext http) =>
            Run(http, async (_, by, _) => Results.Ok(await svc.SaveHiddenAsync(body, by))));

        // ---- data lists
        fx.MapGet("/datalists/items", (string? code, string? q, string? parent, string? codes, int? limit, DataListService svc, HttpContext http) =>
            Run(http, async (fac, _, roles) => Results.Ok(await svc.ItemsAsync(code, fac, roles, q, parent, codes, limit ?? 50))));
        fx.MapGet("/datalists", (string? all, DataListService svc, HttpContext http) =>
            Run(http, async (_, _, _) => Results.Ok(await svc.ListAsync(all is "1" or "true"))))
            .RequireAuthorization(Permissions.FxDesignAny);
        var lists = app.MapGroup("/api/fx/datalists").RequireAuthorization(Permissions.FxDataListsDesign);
        lists.MapGet("/one", (int id, DataListService svc, HttpContext http) => Run(http, async (_, _, _) => Results.Ok(await svc.OneAsync(id))));
        lists.MapPost("", (DataListSave body, DataListService svc, HttpContext http) => Run(http, async (_, by, _) => Results.Ok(await svc.SaveAsync(null, body, by))));
        lists.MapPut("", (int id, DataListSave body, DataListService svc, HttpContext http) => Run(http, async (_, by, _) => Results.Ok(await svc.SaveAsync(id, body, by))));
        lists.MapPost("/test", (DataListTest body, DataListService svc, HttpContext http) => Run(http, async (fac, _, _) => Results.Ok(await svc.TestAsync(body, fac))));
    }
}
