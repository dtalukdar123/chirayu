using Hmis.Api.Auth;
using Hmis.Api.Emr;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Discharge summary (change 091), under /api/discharge:
///   GET  list?state=&q=&days=      patients in hospital and recently discharged, with the summary's status
///   GET  ?admissionId=             the summary (or nothing yet) and what is offered to start it
///   PUT  ?admissionId=             save (a change to a final summary needs a reason and makes a new version)
///   POST finalise?admissionId=     save and finalise
///   GET  version?admissionId=&v=   a final version as it was
///   GET  status?admissionId=       draft / final / none, for the IP bill and the nursing station
/// </summary>
public static class DischargeEndpoints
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
    private static bool AllDocs(HttpContext http) => http.User.HasClaim("role", "ADMIN") || http.User.HasClaim("perm", "emr.alldoctors");

    public static void MapDischargeEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/discharge");
        g.MapGet("/list", (string? state, string? q, int? days, DischargeService s, HttpContext h) =>
            Run(h, async (f, by) => Results.Ok(await s.ListAsync(f, by, AllDocs(h), state, q, days ?? 30)))).RequireAuthorization(Permissions.EmrAny);
        g.MapGet("", (long admissionId, DischargeService s, HttpContext h) =>
            Run(h, async (f, by) => Results.Ok(await s.GetAsync(admissionId, f, by, AllDocs(h))))).RequireAuthorization(Permissions.EmrAny);
        g.MapPut("", (long admissionId, DischargeSave body, DischargeService s, HttpContext h) =>
            Run(h, async (f, by) => Results.Ok(await s.SaveAsync(admissionId, body, false, f, by, AllDocs(h))))).RequireAuthorization(Permissions.EmrWrite);
        g.MapPost("/finalise", (long admissionId, DischargeSave body, DischargeService s, HttpContext h) =>
            Run(h, async (f, by) => Results.Ok(await s.SaveAsync(admissionId, body, true, f, by, AllDocs(h))))).RequireAuthorization(Permissions.EmrWrite);
        g.MapGet("/version", (long admissionId, int v, DischargeService s, HttpContext h) =>
            Run(h, async (f, by) => Results.Ok(await s.VersionAsync(admissionId, v, f, by, AllDocs(h))))).RequireAuthorization(Permissions.EmrAny);
        g.MapGet("/status", (long admissionId, DischargeService s, HttpContext h) =>
            Run(h, async (f, _) => Results.Ok(await s.StatusAsync(admissionId, f)))).RequireAuthorization();
    }
}
