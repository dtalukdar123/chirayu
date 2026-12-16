using Hmis.Api.Auth;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Hmis.Api.Radiology;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Radiology and imaging (change 067).
///   GET  /api/rad/worklist?date=&status=&modality=&q=    studies to do, report and verify; the day's verified ones
///   GET  /api/rad/counts                                 numbers for the module tiles
///   GET  /api/rad/one?id=
///   POST /api/rad/schedule?id=   { scheduledFor }        (rad.work)
///   POST /api/rad/arrive?id=                             patient has come: accession number (rad.work)
///   POST /api/rad/done?id=       { contrastGiven, films, techNote }   (rad.work)
///   PUT  /api/rad/report?id=     { technique, findings, impression, isCritical, verify }  (rad.report)
///   POST /api/rad/addendum?id=, /reopen?id=  { text }    after verification (rad.report)
///   POST /api/rad/dispatch?id=   { text }                report handed over (rad.work)
///   GET  /api/rad/patient?uhid=                          a patient's studies, for the doctor
///   GET  /api/rad/templates?all=, POST/PUT /api/rad/templates[?id=]   (rad.masters)
///   GET  /api/rad/tests, PUT /api/rad/tests?serviceId=   radiology services: preparation, contrast, template
/// </summary>
public static class RadEndpoints
{
    private static async Task<IResult> Run(HttpContext http, Func<int, string, Task<IResult>> work)
    {
        var fac = http.User.FacilityId();
        if (fac == 0) return Results.Problem(title: "Your account has no facility. Ask IT to assign one.", statusCode: 403);
        try { return await work(fac, http.User.Username()); }
        catch (ValidationFailed v)
        {
            var title = v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message;
            return Results.ValidationProblem(v.Errors, title: title);
        }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (OpdConflict x) { return Results.Problem(title: x.Message, statusCode: 409); }
    }

    public static void MapRadEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/api/rad");
        g.MapGet("/worklist", (DateOnly? date, string? status, string? modality, string? q, RadService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.WorklistAsync(fac, date, status, modality, q)))).RequireAuthorization(Permissions.RadAny);
        g.MapGet("/counts", (RadService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.CountsAsync(fac)))).RequireAuthorization(Permissions.RadAny);
        g.MapGet("/one", (long id, RadService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.OneAsync(id, fac)))).RequireAuthorization(Permissions.RadAny);
        g.MapPost("/schedule", (long id, RadSchedule body, RadService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.ScheduleAsync(id, body, fac, by)))).RequireAuthorization(Permissions.RadWork);
        g.MapPost("/arrive", (long id, RadService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.ArriveAsync(id, fac, by)))).RequireAuthorization(Permissions.RadWork);
        g.MapPost("/done", (long id, RadDone body, RadService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.DoneAsync(id, body, fac, by)))).RequireAuthorization(Permissions.RadWork);
        g.MapPut("/report", (long id, RadReport body, RadService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.ReportAsync(id, body, fac, by, true)))).RequireAuthorization(Permissions.RadReport);
        g.MapPost("/addendum", (long id, RadText body, RadService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.AddendumAsync(id, body, fac, by)))).RequireAuthorization(Permissions.RadReport);
        g.MapPost("/reopen", (long id, RadText body, RadService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.ReopenAsync(id, body, fac, by)))).RequireAuthorization(Permissions.RadReport);
        g.MapPost("/dispatch", (long id, RadText body, RadService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.DispatchAsync(id, body, fac, by)))).RequireAuthorization(Permissions.RadWork);
        g.MapGet("/patient", (string uhid, RadService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.PatientStudiesAsync(fac, uhid)))).RequireAuthorization(Permissions.PatientsRead);
        g.MapGet("/templates", (bool? all, RadService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.TemplatesAsync(all == true)))).RequireAuthorization(Permissions.RadAny);
        g.MapPost("/templates", (RadTemplateEdit body, RadService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveTemplateAsync(null, body, by)))).RequireAuthorization(Permissions.RadMasters);
        g.MapPut("/templates", (int id, RadTemplateEdit body, RadService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveTemplateAsync(id, body, by)))).RequireAuthorization(Permissions.RadMasters);
        g.MapGet("/tests", (RadService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.TestsAsync(fac)))).RequireAuthorization(Permissions.RadAny);
        g.MapPut("/tests", (int serviceId, RadTestEdit body, RadService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveTestAsync(serviceId, body, fac, by)))).RequireAuthorization(Permissions.RadMasters);
    }
}
