using Hmis.Api.Auth;
using Hmis.Api.Emr;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Doctor workbench.
///   GET  /api/emr/me                                  the doctor linked to this login
///   GET  /api/emr/worklist?date=&doctorId=            the day's OPD patients and open referrals
///   GET  /api/emr/encounter?visitId=                  the consultation note (empty when not started)
///   PUT  /api/emr/encounter?visitId=                  save as draft
///   POST /api/emr/encounter/finish?visitId=           save and finish (visit completed)
///   POST /api/emr/encounter/amend?visitId=            re-open a finished note (reason)
///   GET  /api/emr/history?uhid=&exceptVisitId=        earlier consultations
///   GET  /api/emr/orders?uhid=                         tests and procedures ordered (Reports tab)
///   GET  /api/emr/icd?q=   /frequencies   /orderables?q=&group=
///   GET  /api/emr/drugs?q=&all=1   POST /api/emr/drugs   PUT /api/emr/drugs?id=
///   GET  /api/emr/allergens                            allergen classes and their medicine patterns (drug allergy check)
///   GET  /api/emr/substitutes                          medicines to consider instead of one stopped by an allergy
///   GET  /api/emr/templates   POST   PUT ?id=   DELETE ?id=
///   GET  /api/emr/certificates?uhid=&visitId=   POST /api/emr/certificates   PUT /api/emr/certificates/cancel?id=
///   GET  /api/emr/doctors?date=                       the doctors this login may choose (change 075)
///   GET  /api/emr/access   PUT /api/emr/access?userId=  whose patients each login may see (admin)
///   GET  /api/emr/scribe/status                        which AI service the scribe uses (change 074)
///   GET  /api/emr/scribe?visitId=                      the visit's recorded conversations and suggestions
///   POST /api/emr/scribe?visitId= { transcript, language, consent, consentNote }   suggestions for the note
/// </summary>
public static class EmrEndpoints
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
    /// <summary>Sees every doctor's patients: administrator or emr.alldoctors (change 075).</summary>
    private static bool AllDocs(HttpContext http) => Can(http, "emr.alldoctors");

    public static void MapEmrEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/emr");

        g.MapGet("/me", (EmrService svc, HttpContext http) => Run(http, async (_, by) => Results.Ok(new { doctor = await svc.MeAsync(by) })))
            .RequireAuthorization(Permissions.EmrAny);
        g.MapGet("/worklist", (DateOnly? date, int? doctorId, EmrService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.WorklistAsync(fac, date, doctorId, by, AllDocs(http)))))
            .RequireAuthorization(Permissions.EmrAny);

        g.MapGet("/scribe/status", (ScribeService s, HttpContext http) => Run(http, (_, _) => Task.FromResult(Results.Ok(s.Status()))))
            .RequireAuthorization(Permissions.EmrAny);
        g.MapGet("/scribe", (long visitId, ScribeService s, EmrService svc, HttpContext http) =>
            Run(http, async (fac, by) => { await svc.EnsureVisitAsync(visitId, fac, by, AllDocs(http)); return Results.Ok(await s.SessionsAsync(visitId, fac)); }))
            .RequireAuthorization(Permissions.EmrAny);
        g.MapPost("/scribe", (long visitId, ScribeRequest body, ScribeService s, EmrService svc, HttpContext http) =>
            Run(http, async (fac, by) => { await svc.EnsureVisitAsync(visitId, fac, by, AllDocs(http)); return Results.Ok(await s.FillAsync(visitId, body, fac, by)); }))
            .RequireAuthorization(Permissions.EmrWrite);

        // change 075: whose patients this login may see
        g.MapGet("/doctors", (DateOnly? date, DoctorAccessService s, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await s.DoctorsAsync(fac, date ?? DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330)), by, AllDocs(http)))))
            .RequireAuthorization(Permissions.EmrAny);
        g.MapGet("/access", (DoctorAccessService s, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await s.UsersAsync(fac))))
            .RequireAuthorization(Permissions.AdminUsers);
        g.MapPut("/access", (int userId, AccessEdit body, DoctorAccessService s, HttpContext http) => Run(http, async (fac, by) => Results.Ok(await s.SaveAsync(userId, body, fac, by))))
            .RequireAuthorization(Permissions.AdminUsers);

        g.MapGet("/encounter", (long visitId, EmrService svc, HttpContext http) =>
            Run(http, async (fac, by) => { await svc.EnsureVisitAsync(visitId, fac, by, AllDocs(http)); return Results.Ok(await svc.EncounterAsync(visitId, fac)); }))
            .RequireAuthorization(Permissions.EmrAny);
        g.MapPut("/encounter", (long visitId, EncounterEdit body, EmrService svc, HttpContext http) =>
            Run(http, async (fac, by) => { await svc.EnsureVisitAsync(visitId, fac, by, AllDocs(http)); return Results.Ok(await svc.SaveEncounterAsync(visitId, body, false, fac, by)); }))
            .RequireAuthorization(Permissions.EmrWrite);
        g.MapPost("/encounter/finish", (long visitId, EncounterEdit body, EmrService svc, HttpContext http) =>
            Run(http, async (fac, by) => { await svc.EnsureVisitAsync(visitId, fac, by, AllDocs(http)); return Results.Ok(await svc.SaveEncounterAsync(visitId, body, true, fac, by)); }))
            .RequireAuthorization(Permissions.EmrWrite);
        g.MapPost("/encounter/amend", (long visitId, AmendRequest body, EmrService svc, HttpContext http) =>
            Run(http, async (fac, by) => { await svc.EnsureVisitAsync(visitId, fac, by, AllDocs(http)); return Results.Ok(await svc.AmendAsync(visitId, body.Reason, fac, by)); }))
            .RequireAuthorization(Permissions.EmrWrite);

        g.MapGet("/history", (string? uhid, long? exceptVisitId, int? limit, EmrService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.HistoryAsync(uhid, exceptVisitId, limit ?? 20))))
            .RequireAuthorization(Permissions.EmrAny);

        g.MapGet("/orders", (string? uhid, int? limit, EmrService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.PatientOrdersAsync(uhid, limit ?? 200))))
            .RequireAuthorization(Permissions.EmrAny);
        g.MapGet("/icd", (string? q, int? limit, EmrService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.IcdAsync(q, limit ?? 30))))
            .RequireAuthorization(Permissions.EmrAny);
        g.MapGet("/frequencies", (EmrService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.FrequenciesAsync())))
            .RequireAuthorization();
        g.MapGet("/orderables", (string? q, string? group, int? limit, EmrService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.OrderablesAsync(fac, q, group, limit ?? 30))))
            .RequireAuthorization(Permissions.EmrAny);

        // Allergen classes and the medicines in each, for the allergy check when prescribing.
        g.MapGet("/allergens", (EmrService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.AllergensAsync())))
            .RequireAuthorization();
        // Medicines to consider instead of one stopped by an allergy.
        g.MapGet("/substitutes", (EmrService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.SubstitutesAsync())))
            .RequireAuthorization();
        // ?items=1: also medicines from the item master (prescribing).
        g.MapGet("/drugs", (string? q, string? all, int? limit, string? items, EmrService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.DrugsAsync(q, all is "1" or "true", limit ?? 30, items is "1" or "true"))))
            .RequireAuthorization();
        // A medicine from the item master picked while prescribing: added to the drug list and the item linked to it.
        g.MapPost("/drugs/from-item", (int itemId, EmrService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.DrugFromItemAsync(itemId, by))))
            .RequireAuthorization(Permissions.EmrWrite);
        g.MapPost("/drugs", (DrugEdit body, EmrService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveDrugAsync(null, body, by))))
            .RequireAuthorization(Permissions.EmrMasters);
        g.MapPut("/drugs", (int id, DrugEdit body, EmrService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveDrugAsync(id, body, by))))
            .RequireAuthorization(Permissions.EmrMasters);

        g.MapGet("/templates", (EmrService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.TemplatesAsync(by))))
            .RequireAuthorization(Permissions.EmrWrite);
        g.MapPost("/templates", (TemplateEdit body, EmrService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveTemplateAsync(null, body, Can(http, Permissions.EmrMasters), by))))
            .RequireAuthorization(Permissions.EmrWrite);
        g.MapPut("/templates", (int id, TemplateEdit body, EmrService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveTemplateAsync(id, body, Can(http, Permissions.EmrMasters), by))))
            .RequireAuthorization(Permissions.EmrWrite);
        g.MapDelete("/templates", (int id, EmrService svc, HttpContext http) =>
            Run(http, async (_, by) => { await svc.DeleteTemplateAsync(id, Can(http, Permissions.EmrMasters), by); return Results.NoContent(); }))
            .RequireAuthorization(Permissions.EmrWrite);

        g.MapGet("/certificates", (string? uhid, long? visitId, EmrService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.CertificatesAsync(fac, uhid, visitId))))
            .RequireAuthorization(Permissions.EmrAny);
        g.MapPost("/certificates", (CertificateEdit body, EmrService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.IssueCertificateAsync(body, fac, by))))
            .RequireAuthorization(Permissions.EmrWrite);
        g.MapPut("/certificates/cancel", (long id, ReasonRequest body, EmrService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CancelCertificateAsync(id, body.Reason, fac, by))))
            .RequireAuthorization(Permissions.EmrWrite);
    }
}
