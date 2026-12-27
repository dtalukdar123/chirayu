using Hmis.Api.Auth;
using ServiceImport = Hmis.Api.Billing.ServiceImport;
using Hmis.Api.Lab;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Laboratory.
///   GET  /api/lab/collection?date=&q=              tests to collect, and the day's collections
///   POST /api/lab/collect                          { labOrderIds } → samples with numbers (labels)
///   POST /api/lab/samples/receive?no=              receive a sample in the lab
///   PUT  /api/lab/samples/reject?id=               reject a sample (its tests go back to "to collect")
///   GET  /api/lab/dispatch/to-send?point=, POST /api/lab/dispatch, GET /api/lab/dispatches?date=, /dispatch/one?id=|no=
///   POST /api/lab/dispatch/receive?id=             { sampleIds, close } (change 098)
///   GET  /api/lab/home?date=&mine=1, /home/one?id=, POST /home/status?id=   home sample collection (change 098)
///   GET  /api/lab/samples/one?id=|no=
///   GET  /api/lab/worklist?date=&sectionId=&q=     tests being worked on, and the day's verified tests
///   GET  /api/lab/sheet?sampleId=                  result sheet (ranges for this patient, previous values)
///   PUT  /api/lab/results?labOrderId=              save results { values, comment, verify }
///   POST /api/lab/results/unverify?labOrderId=     re-open a verified test (reason)
///   GET  /api/lab/patient-results?uhid=            results for the doctor
///   GET  /api/lab/report?labOrderId=               one test's report (the print format) for the doctor
///   GET  /api/lab/sections, /parameters, /tests, /tests/one?serviceId=, /panels, /rules
///   POST/PUT /api/lab/rules                        interpretation rules over several values (change 061)
///   POST/PUT /api/lab/parameters, PUT /api/lab/tests?serviceId=
/// </summary>
public static class LabEndpoints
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

    private static bool Can(HttpContext http, string perm) => http.User.HasClaim("role", "ADMIN") || http.User.HasClaim("perm", perm);

    public static void MapLabEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/lab");

        g.MapGet("/collection", (DateOnly? date, string? q, LabService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.CollectionAsync(fac, date, q)))).RequireAuthorization(Permissions.LabAny);
        g.MapPost("/collect", (CollectRequest body, LabService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CollectAsync(body, fac, by)))).RequireAuthorization(Permissions.LabCollect);
        g.MapPost("/samples/receive", (string? no, LabService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.ReceiveAsync(no, fac, by)))).RequireAuthorization(Permissions.LabResult);
        g.MapPut("/samples/reject", (long id, SampleReasonRequest body, LabService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.RejectAsync(id, body.Reason, fac, by)))).RequireAuthorization(Permissions.LabWork);
        g.MapGet("/samples/one", (long? id, string? no, LabService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.SampleAsync(id, no, fac)))).RequireAuthorization(Permissions.LabAny);

        // change 098: dispatch to the lab, home collection
        g.MapGet("/dispatch/to-send", (string? point, LabService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.ToSendAsync(fac, point)))).RequireAuthorization(Permissions.LabAny);
        g.MapPost("/dispatch", (DispatchCreate body, LabService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CreateDispatchAsync(body, fac, by)))).RequireAuthorization(Permissions.LabCollect);
        g.MapGet("/dispatches", (DateOnly? date, LabService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.DispatchesAsync(fac, date)))).RequireAuthorization(Permissions.LabAny);
        g.MapGet("/dispatch/one", (long? id, string? no, LabService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.DispatchAsync(id, no, fac)))).RequireAuthorization(Permissions.LabAny);
        g.MapPost("/dispatch/receive", (long id, DispatchReceive body, LabService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.ReceiveDispatchAsync(id, body, fac, by)))).RequireAuthorization(Permissions.LabResult);
        g.MapGet("/home", (DateOnly? date, string? mine, LabService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.HomeCollectionsAsync(fac, date, mine == "1", by)))).RequireAuthorization(Permissions.LabAny);
        g.MapGet("/home/one", (long id, LabService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.HomeCollectionAsync(id, fac)))).RequireAuthorization(Permissions.LabAny);
        g.MapPost("/home/status", (long id, HomeCollectStatus body, LabService svc, HttpContext http) =>
            Run(http, async (fac, by) => { await svc.HomeCollectionStatusAsync(id, body, fac, by); return Results.NoContent(); })).RequireAuthorization(Permissions.LabCollect);

        g.MapGet("/worklist", (DateOnly? date, int? sectionId, string? q, LabService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.WorklistAsync(fac, date, sectionId, q)))).RequireAuthorization(Permissions.LabAny);
        g.MapGet("/sheet", (long sampleId, LabService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.SheetAsync(sampleId, fac)))).RequireAuthorization(Permissions.LabAny);
        g.MapPut("/results", (long labOrderId, ResultsEdit body, LabService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveResultsAsync(labOrderId, body, Can(http, Permissions.LabVerify), fac, by)))).RequireAuthorization(Permissions.LabResult);
        g.MapPost("/results/unverify", (long labOrderId, SampleReasonRequest body, LabService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.UnverifyAsync(labOrderId, body.Reason, fac, by)))).RequireAuthorization(Permissions.LabVerify);

        g.MapGet("/report", (long labOrderId, LabService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.ReportAsync(labOrderId, fac)))).RequireAuthorization(Permissions.PatientsRead);
        g.MapGet("/patient-results", (string? uhid, int? limit, LabService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.PatientResultsAsync(uhid, limit ?? 100)))).RequireAuthorization(Permissions.PatientsRead);

        g.MapGet("/sections", (LabService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.SectionsAsync()))).RequireAuthorization(Permissions.LabAny);
        g.MapGet("/parameters", (string? q, string? all, LabService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.ParametersAsync(q, all is "1" or "true")))).RequireAuthorization(Permissions.LabAny);
        g.MapPost("/parameters", (ParameterEdit body, LabService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveParameterAsync(null, body, by)))).RequireAuthorization(Permissions.LabMasters);
        g.MapPut("/parameters", (int id, ParameterEdit body, LabService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveParameterAsync(id, body, by)))).RequireAuthorization(Permissions.LabMasters);
        g.MapGet("/tests", (string? q, LabService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.TestsAsync(fac, q)))).RequireAuthorization(Permissions.LabAny);
        g.MapGet("/tests/one", (int serviceId, LabService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.TestAsync(serviceId, fac)))).RequireAuthorization(Permissions.LabAny);
        g.MapPut("/tests", (int serviceId, TestSetupEdit body, LabService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveTestAsync(serviceId, body, fac, by)))).RequireAuthorization(Permissions.LabMasters);
        // Excel (CSV) imports of the lab set-up (change 064); dryRun checks the sheet without saving.
        g.MapPost("/parameters/import", (ServiceImport body, LabService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.ImportParametersAsync(body, by)))).RequireAuthorization(Permissions.LabMasters);
        g.MapGet("/mapping", (LabService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.MappingRowsAsync(fac)))).RequireAuthorization(Permissions.LabAny);
        g.MapPost("/mapping/import", (ServiceImport body, LabService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.ImportMappingAsync(body, fac, by)))).RequireAuthorization(Permissions.LabMasters);
        g.MapGet("/profile-tests", (LabService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.ProfileRowsAsync(fac)))).RequireAuthorization(Permissions.LabAny);
        g.MapPost("/profile-tests/import", (ServiceImport body, LabService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.ImportProfilesAsync(body, fac, by)))).RequireAuthorization(Permissions.LabMasters);
        g.MapGet("/rules", (LabService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.RulesAsync()))).RequireAuthorization(Permissions.LabAny);
        g.MapPost("/rules", (InterpRuleEdit body, LabService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveRuleAsync(null, body, by)))).RequireAuthorization(Permissions.LabMasters);
        g.MapPut("/rules", (int id, InterpRuleEdit body, LabService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveRuleAsync(id, body, by)))).RequireAuthorization(Permissions.LabMasters);
        g.MapGet("/panels", (LabService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.PanelsAsync()))).RequireAuthorization(Permissions.LabAny);
    }
}
