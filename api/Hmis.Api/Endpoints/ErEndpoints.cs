using Hmis.Api.Auth;
using Hmis.Api.Emergency;
using Hmis.Api.Framework;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Emergency (change 041).
///   er.desk or er.clinical: GET /api/er/setup  /board  /summary  /register?from=&amp;to=&amp;q=&amp;mlc=&amp;disposition=  /one?id=
///   er.desk:                POST /api/er/visits (register a patient)   POST /api/er/note?id=   POST /api/er/cancel?id=
///   er.clinical:            POST /api/er/triage?id=  /bay?id=  /doctor?id=  /mlc?id=  /observe?id=&amp;on=  /dispose?id=
///   er.manage:              POST /api/er/bays   PUT /api/er/bays?id=
/// </summary>
public static class ErEndpoints
{
    private static async Task<IResult> Run(HttpContext http, Func<int, string, Task<IResult>> work)
    {
        var fac = http.User.FacilityId();
        if (fac == 0) return Results.Problem(title: "Your account has no facility. Ask IT to assign one.", statusCode: 403);
        try { return await work(fac, http.User.Username()); }
        catch (ValidationFailed v) { return Results.ValidationProblem(v.Errors, title: v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message); }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (Forbidden f) { return Results.Problem(title: f.Message, statusCode: 403); }
        catch (OpdConflict x) { return Results.Problem(title: x.Message, statusCode: 409); }
    }

    public static void MapErEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/er").RequireAuthorization(Permissions.ErAny);
        g.MapGet("/setup", (ErService s, HttpContext h) => Run(h, async (f, _) => Results.Ok(await s.SetupAsync(f))));
        g.MapGet("/board", (ErService s, HttpContext h) => Run(h, async (f, _) => Results.Ok(await s.BoardAsync(f))));
        g.MapGet("/summary", (ErService s, HttpContext h) => Run(h, async (f, _) => Results.Ok(await s.SummaryAsync(f))));
        g.MapGet("/register", (DateOnly? from, DateOnly? to, string? q, string? mlc, string? disposition, ErService s, HttpContext h) =>
            Run(h, async (f, _) => Results.Ok(await s.RegisterAsync(f, from, to, q, mlc is "1" or "true", disposition))));
        g.MapGet("/one", (long id, ErService s, HttpContext h) => Run(h, async (f, _) => Results.Ok(await s.OneAsync(id, f))));
        g.MapPost("/visits", (ErRegister body, ErService s, HttpContext h) => Run(h, async (f, by) => Results.Ok(await s.RegisterPatientAsync(body, f, by)))).RequireAuthorization(Permissions.ErDesk);
        g.MapPost("/note", (long id, ErTextRequest body, ErService s, HttpContext h) => Run(h, async (f, by) => Results.Ok(await s.NoteAsync(id, body.Text, f, by)))).RequireAuthorization(Permissions.ErWork);
        g.MapPost("/cancel", (long id, ErTextRequest body, ErService s, HttpContext h) => Run(h, async (f, by) => Results.Ok(await s.CancelAsync(id, body.Text, f, by)))).RequireAuthorization(Permissions.ErDesk);
        g.MapPost("/triage", (long id, ErTriage body, ErService s, HttpContext h) => Run(h, async (f, by) => Results.Ok(await s.TriageAsync(id, body, f, by)))).RequireAuthorization(Permissions.ErClinical);
        g.MapPost("/bay", (long id, ErIdRequest body, ErService s, HttpContext h) => Run(h, async (f, by) => Results.Ok(await s.BayAsync(id, body.Id, f, by)))).RequireAuthorization(Permissions.ErClinical);
        g.MapPost("/doctor", (long id, ErIdRequest body, ErService s, HttpContext h) =>
            Run(h, async (f, by) => body.Id is { } d ? Results.Ok(await s.DoctorAsync(id, d, f, by)) : Results.ValidationProblem(new Dictionary<string, string[]> { ["id"] = new[] { "Choose the doctor" } }, title: "Choose the doctor")))
            .RequireAuthorization(Permissions.ErClinical);
        g.MapPost("/mlc", (long id, ErMlc body, ErService s, HttpContext h) => Run(h, async (f, by) => Results.Ok(await s.MlcAsync(id, body, f, by)))).RequireAuthorization(Permissions.ErClinical);
        g.MapPost("/observe", (long id, string? on, ErService s, HttpContext h) => Run(h, async (f, by) => Results.Ok(await s.ObserveAsync(id, on is not ("0" or "false"), f, by)))).RequireAuthorization(Permissions.ErClinical);
        g.MapPost("/dispose", (long id, ErDispose body, ErService s, HttpContext h) => Run(h, async (f, by) => Results.Ok(await s.DisposeAsync(id, body, f, by)))).RequireAuthorization(Permissions.ErClinical);
        // The case sheet is the doctors' (any doctor who can read notes, also from outside the emergency, e.g. the surgeon).
        // The doctor's Emergency list (change 091): doctors need no emergency-desk permission to see it and take a patient.
        app.MapGet("/api/er/doctor-board", (ErService s, HttpContext h) => Run(h, async (f, _) => Results.Ok(await s.BoardAsync(f)))).RequireAuthorization(Permissions.EmrAny);
        app.MapPost("/api/er/take", (long id, ErService s, HttpContext h) => Run(h, async (f, by) => Results.Ok(await s.TakeAsync(id, f, by)))).RequireAuthorization(Permissions.EmrWrite);
        app.MapGet("/api/er/casesheet", (long id, ErService s, HttpContext h) => Run(h, async (f, _) => Results.Ok(await s.CaseSheetAsync(id, f)))).RequireAuthorization(Permissions.EmrAny);
        app.MapPut("/api/er/casesheet", (long id, ErCaseSheetSave body, ErService s, HttpContext h) => Run(h, async (f, by) => Results.Ok(await s.SaveCaseSheetAsync(id, body, f, by)))).RequireAuthorization(Permissions.EmrWrite);
        app.MapPost("/api/er/casesheet/amend", (long id, ErTextRequest body, ErService s, HttpContext h) => Run(h, async (f, by) => Results.Ok(await s.AmendCaseSheetAsync(id, body.Text, f, by)))).RequireAuthorization(Permissions.EmrWrite);
        // The doctor workbench sends an emergency visit's note here; any signed-in user who can open the note may ask.
        app.MapGet("/api/er/by-visit", (long visitId, ErService s, HttpContext h) => Run(h, async (f, _) => Results.Ok(new { id = await s.ByVisitAsync(visitId, f) }))).RequireAuthorization();
        g.MapPost("/bays", (ErBayEdit body, ErService s, HttpContext h) => Run(h, async (f, by) => Results.Ok(await s.SaveBayAsync(null, body, f, by)))).RequireAuthorization(Permissions.ErManage);
        g.MapPut("/bays", (int id, ErBayEdit body, ErService s, HttpContext h) => Run(h, async (f, by) => Results.Ok(await s.SaveBayAsync(id, body, f, by)))).RequireAuthorization(Permissions.ErManage);
    }
}
