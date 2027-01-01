using Hmis.Api.Auth;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// OPD: departments, doctors and schedules, appointments, visits (tokens), queue and the waiting-hall display.
/// Ids travel in the query string (?id=), like the patient endpoints.
/// </summary>
public static class OpdEndpoints
{
    /// <summary>Turns the service's exceptions into the usual problem replies.</summary>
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

    public static void MapOpdEndpoints(this IEndpointRouteBuilder app)
    {
        // ---------------- departments
        var dep = app.MapGroup("/api/departments");
        dep.MapGet("", (string? kind, string? all, OpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.DepartmentsAsync(fac, kind, all is "1" or "true"))))
            .RequireAuthorization();   // any signed-in user: departments appear in many screens
        dep.MapPost("", (DepartmentEdit body, OpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveDepartmentAsync(null, body, fac, by))))
            .RequireAuthorization(Permissions.MastersFacilities);
        dep.MapPut("", (int id, DepartmentEdit body, OpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveDepartmentAsync(id, body, fac, by))))
            .RequireAuthorization(Permissions.MastersFacilities);

        // ---------------- doctors, weekly sessions, leave
        var doc = app.MapGroup("/api/opd/doctors");
        doc.MapGet("", (int? departmentId, string? all, OpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.DoctorsAsync(fac, departmentId, all is "1" or "true"))))
            .RequireAuthorization(Permissions.DoctorsRead);   // OPD, billing (consultations, line doctors) and clinical screens
        doc.MapGet("/one", (int id, OpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.DoctorAsync(id, fac))))
            .RequireAuthorization(Permissions.OpdAny);
        doc.MapPost("", (DoctorEdit body, OpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveDoctorAsync(null, body, fac, by))))
            .RequireAuthorization(Permissions.OpdMasters);
        doc.MapPut("", (int id, DoctorEdit body, OpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveDoctorAsync(id, body, fac, by))))
            .RequireAuthorization(Permissions.OpdMasters);
        doc.MapPut("/sessions", (int id, List<SessionDto>? body, OpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveSessionsAsync(id, body, fac, by))))
            .RequireAuthorization(Permissions.OpdMasters);
        doc.MapPost("/leave", (int id, LeaveEdit body, OpdService svc, HttpContext http) =>
            Run(http, async (fac, by) =>
            {
                var (leave, affected) = await svc.AddLeaveAsync(id, body, fac, by);
                return Results.Ok(new { leave, affected });
            }))
            .RequireAuthorization(Permissions.OpdMasters);
        doc.MapDelete("/leave", (int leaveId, OpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => { await svc.RemoveLeaveAsync(leaveId, fac, by); return Results.NoContent(); }))
            .RequireAuthorization(Permissions.OpdMasters);

        // ---------------- slots and appointments
        var opd = app.MapGroup("/api/opd");
        opd.MapGet("/slots", (int doctorId, DateOnly date, OpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.SlotsAsync(doctorId, date, fac))))
            .RequireAuthorization(Permissions.OpdAny);
        opd.MapGet("/visit-type", (string? uhid, int? doctorId, DateOnly? date, string? category, OpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.VisitTypeAsync(uhid, doctorId, date, fac, category))))
            .RequireAuthorization(Permissions.OpdAny);

        var appt = app.MapGroup("/api/opd/appointments");
        appt.MapGet("", (DateOnly? from, DateOnly? to, int? doctorId, string? status, string? uhid, OpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.AppointmentsAsync(fac, from, to, doctorId, status, uhid))))
            .RequireAuthorization(Permissions.OpdAny);
        appt.MapPost("", (BookRequest body, OpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.BookAsync(body, fac, by))))
            .RequireAuthorization(Permissions.OpdBook);
        appt.MapPut("/reschedule", (long id, RescheduleRequest body, OpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.RescheduleAsync(id, body, fac, by))))
            .RequireAuthorization(Permissions.OpdBook);
        appt.MapPut("/cancel", (long id, ReasonRequest body, OpdService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.CancelAppointmentAsync(id, body.Reason, by))))
            .RequireAuthorization(Permissions.OpdBook);
        appt.MapPut("/noshow", (long id, OpdService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.NoShowAsync(id, by))))
            .RequireAuthorization(Permissions.OpdBook);

        // ---------------- visits and the queue
        var visits = app.MapGroup("/api/opd/visits");
        visits.MapPost("", (VisitRequest body, OpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CreateVisitAsync(body, fac, by))))
            .RequireAuthorization(Permissions.OpdBook);
        visits.MapGet("", (DateOnly? date, int? doctorId, int? departmentId, string? status, string? uhid, string? category, OpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.VisitsAsync(fac, date, doctorId, departmentId, status, uhid, category))))
            .RequireAuthorization(Permissions.OpdAny);
        visits.MapGet("/one", (long id, OpdService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.VisitAsync(id))))
            .RequireAuthorization(Permissions.OpdAny);
        visits.MapPut("/status", (long id, VisitStatusRequest body, OpdService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SetVisitStatusAsync(id, body, by))))
            .RequireAuthorization(Permissions.OpdQueue);

        // ---------------- waiting-hall display: token numbers only, no patient details, no sign-in
        opd.MapGet("/display", async (int? departmentId, string? doctors, OpdService svc) =>
        {
            var ids = (doctors ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(x => int.TryParse(x, out var v) ? v : 0).Where(v => v > 0).Take(50).ToArray();
            return Results.Ok(new { today = svc.Today, doctors = await svc.DisplayAsync(departmentId, ids) });
        }).AllowAnonymous();
        opd.MapGet("/display/departments", async (OpdService svc) =>
            Results.Ok((await svc.DisplayDepartmentsAsync()).Select(x => new { x.Id, x.Code, x.Name })))
            .AllowAnonymous();
    }
}
