using Hmis.Api.Auth;
using Hmis.Api.Framework;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Studio › Print templates (change 036).
///   Any signed-in user:
///     GET  /api/fx/print-templates/default?doc=OP_BILL        the template prints use (204 when the built-in print is used)
///   fx.prints.design:
///     GET  /api/fx/print-templates                            all templates (without layouts)
///     GET  /api/fx/print-templates/one?id=                    one, with its layout
///     POST /api/fx/print-templates      PUT /api/fx/print-templates?id=
///     POST /api/fx/print-templates/default?id=&amp;on=1          use it for its document (on=0: back to the built-in print)
/// </summary>
public static class PrintEndpoints
{
    private static async Task<IResult> Run(HttpContext http, Func<int, string, Task<IResult>> work)
    {
        var fac = http.User.FacilityId();
        if (fac == 0) return Results.Problem(title: "Your account has no facility. Ask IT to assign one.", statusCode: 403);
        try { return await work(fac, http.User.Username()); }
        catch (ValidationFailed v) { return Results.ValidationProblem(v.Errors, title: v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message); }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (OpdConflict x) { return Results.Problem(title: x.Message, statusCode: 409); }
    }

    public static void MapPrintEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/fx/print-templates");
        g.MapGet("/default", (string? doc, PrintTemplateService svc, HttpContext http) =>
            Run(http, async (fac, _) => await svc.DefaultAsync(doc, fac) is { } t ? Results.Ok(t) : Results.NoContent()))
            .RequireAuthorization();

        var d = g.MapGroup("").RequireAuthorization(Permissions.FxPrintsDesign);
        d.MapGet("", (PrintTemplateService svc, HttpContext http) => Run(http, async (_, _) => Results.Ok(await svc.ListAsync())));
        d.MapGet("/one", (int id, PrintTemplateService svc, HttpContext http) => Run(http, async (_, _) => Results.Ok(await svc.OneAsync(id))));
        d.MapPost("", (PrintTemplateDto body, PrintTemplateService svc, HttpContext http) => Run(http, async (_, by) => Results.Ok(await svc.SaveAsync(null, body, by))));
        d.MapPut("", (int id, PrintTemplateDto body, PrintTemplateService svc, HttpContext http) => Run(http, async (_, by) => Results.Ok(await svc.SaveAsync(id, body, by))));
        d.MapPost("/default", (int id, string? on, PrintTemplateService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SetDefaultAsync(id, on is not ("0" or "false"), by))));
    }
}
