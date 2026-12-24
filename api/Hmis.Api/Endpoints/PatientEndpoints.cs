using Hmis.Api.Auth;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

public sealed record DataResetInput(string? Confirm);

public static class PatientEndpoints
{
    public static void MapPatientEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/patients");

        // GET /api/patients/search?q=&mobile=&uhid=&name=&dob=&gender=&from=&to=&international=1&payerType=&payerId=&scheme=&limit=&page=&browse=1
        // q accepts a UHID, mobile, ABHA number, passport number or name.
        // payerType CASH / CORP / INS / GOV, payerId (company or insurer), scheme (GOV_SCHEME code): who pays by default.
        // browse=1 lists every patient (newest first) when no filter is given; page is 1-based, limit rows a page.
        g.MapGet("/search", async (string? q, string? mobile, string? uhid, string? name, DateOnly? dob, string? gender,
                DateOnly? from, DateOnly? to, string? international, string? payerType, int? payerId, string? scheme,
                int? limit, int? page, string? browse, PatientService svc) =>
            Results.Ok(await svc.SearchAsync(q, mobile, uhid, name, dob, gender, from, to, international is "1" or "true", limit ?? 20,
                new PayerFilter(payerType, payerId, scheme), page ?? 1, browse is "1" or "true")))
            .RequireAuthorization(Permissions.PatientView);

        g.MapPost("/duplicates", async (DuplicateQuery body, PatientService svc) =>
            Results.Ok(await svc.FindDuplicatesAsync(body)))
            .RequireAuthorization(Permissions.PatientRegister);

        // The UHID goes in the query string (?uhid=JMCHRC:000000001): a colon in the URL path is refused by IIS.
        g.MapGet("/record", async (string uhid, PatientService svc) =>
            await svc.GetAsync(uhid) is { } p ? Results.Ok(p) : Results.Problem(title: $"No patient with UHID {uhid}", statusCode: 404))
            .RequireAuthorization(Permissions.PatientView);

        g.MapPost("", async (PatientDto body, PatientService svc, HttpContext http) =>
        {
            try
            {
                var fac = http.User.FacilityId();
                if (fac == 0) return Results.Problem(title: "Your account has no facility. Ask IT to assign one.", statusCode: 403);
                var (uhid, at) = await svc.RegisterAsync(body, http.User.Username(), fac);
                return Results.Created($"/api/patients/record?uhid={Uri.EscapeDataString(uhid)}", new { uhid, registeredAt = at });
            }
            catch (ValidationFailed v) { return Results.ValidationProblem(v.Errors, title: v.Message); }
        }).RequireAuthorization(Permissions.PatientRegister);

        // change 094: company referral letters, the registration fee rule and a patient's registration status
        g.MapGet("/letters", async (string uhid, PatientService svc) =>
        {
            try { return Results.Ok(await svc.LettersAsync(uhid)); }
            catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        }).RequireAuthorization(Permissions.PatientView);
        g.MapPost("/letters/cancel", async (long id, CancelLetterRequest body, PatientService svc, HttpContext http) =>
        {
            try { await svc.CancelLetterAsync(id, body.Reason, http.User.Username()); return Results.NoContent(); }
            catch (ValidationFailed v) { return Results.ValidationProblem(v.Errors, title: v.Message); }
            catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        }).RequireAuthorization(Permissions.PatientEdit);
        g.MapGet("/registration-rule", async (PatientService svc, HttpContext http) =>
            Results.Ok(await svc.RuleAsync(http.User.FacilityId()))).RequireAuthorization(Permissions.PatientView);
        g.MapPut("/registration-rule", async (RegistrationRule body, PatientService svc, HttpContext http) =>
        {
            try { return Results.Ok(await svc.SaveRuleAsync(http.User.FacilityId(), body, http.User.Username())); }
            catch (ValidationFailed v) { return Results.ValidationProblem(v.Errors, title: v.Message); }
        }).RequireAuthorization(Permissions.MastersBilling);
        g.MapGet("/registration-status", async (string uhid, PatientService svc, HttpContext http) =>
        {
            try { return Results.Ok(await svc.RegistrationStatusAsync(uhid, http.User.FacilityId())); }
            catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        }).RequireAuthorization(Permissions.PatientView);

        // change 079: patient import from a sheet (Studio › Patient import), administrators only
        g.MapGet("/import/columns", () => Results.Ok(PatientImportService.Columns)).RequireAuthorization(p => p.RequireClaim("role", "ADMIN"));
        g.MapPost("/import", async (int? firstRow, Hmis.Api.Billing.ServiceImport body, PatientImportService svc, HttpContext http) =>
        {
            try
            {
                var fac = http.User.FacilityId();
                if (fac == 0) return Results.Problem(title: "Your account has no facility. Ask IT to assign one.", statusCode: 403);
                return Results.Ok(await svc.ImportAsync(body, firstRow ?? 2, http.User.Username(), fac));
            }
            catch (ValidationFailed v) { return Results.ValidationProblem(v.Errors, title: v.Message); }
        }).RequireAuthorization(p => p.RequireClaim("role", "ADMIN"));

        // change 080: clear patient data (Studio › Clear patient data), administrators only
        app.MapGet("/api/admin/data-reset/plan", async (Hmis.Api.Admin.DataResetService svc) =>
        {
            try { return Results.Ok(await svc.PlanAsync()); }
            catch (InvalidOperationException e) { return Results.Problem(title: e.Message, statusCode: 409); }
        }).RequireAuthorization(p => p.RequireClaim("role", "ADMIN"));
        app.MapPost("/api/admin/data-reset", async (DataResetInput body, Hmis.Api.Admin.DataResetService svc, HttpContext http) =>
        {
            try { return Results.Ok(await svc.RunAsync(body.Confirm, http.User.Username())); }
            catch (ValidationFailed v) { return Results.ValidationProblem(v.Errors, title: v.Message); }
            catch (InvalidOperationException e) { return Results.Problem(title: e.Message, statusCode: 409); }
        }).RequireAuthorization(p => p.RequireClaim("role", "ADMIN"));

        g.MapPut("/record", async (string uhid, PatientDto body, PatientService svc, HttpContext http) =>
        {
            try
            {
                await svc.UpdateAsync(uhid, body, http.User.Username());
                return Results.Ok(new { uhid, updatedAt = DateTime.UtcNow });
            }
            catch (ValidationFailed v) { return Results.ValidationProblem(v.Errors, title: v.Message); }
            catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        }).RequireAuthorization(Permissions.PatientEdit);
    }
}
