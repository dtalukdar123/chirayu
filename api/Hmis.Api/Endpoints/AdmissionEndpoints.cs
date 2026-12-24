using Hmis.Api.Auth;
using Hmis.Api.Ipd;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Admission desk and admission advice (change 030), for the unit the user is signed in to.
///   GET  /api/ipd/free-beds?gender=M&wardId=&wardClass=     beds a patient can be put in now
///   GET  /api/ipd/admit-patient?uhid=                        patient, who pays, next of kin, open admission, open advice
///   GET  /api/ipd/admissions?status=&from=&to=&q=            current admissions (default), or by date
///   GET  /api/ipd/admissions/one?id=  or ?ipNo=              one admission with its deposits
///   POST /api/ipd/admissions                                 admit (optionally with the first deposit)
///   POST /api/ipd/admissions/cancel?id=  { reason }          admission made in error (within 24 hours, no deposits left)
///   POST /api/ipd/admissions/transfer?id=  { bedId, reason, upgradeConsent }   move to another bed
///   POST /api/ipd/deposits?admissionId=  { mode, amount, reference }
///   POST /api/ipd/deposits/cancel?id=  { reason }            same day only
///   GET  /api/ipd/occupancy                                  who is in which bed (bed board)
///   GET  /api/ipd/advice?status=OPEN&days=30&visitId=        admission advice
///   POST /api/ipd/advice                                     doctor advises admission (emr.write)
///   POST /api/ipd/advice/cancel?id=  { reason }
/// </summary>
public static class AdmissionEndpoints
{
    private static async Task<IResult> Run(HttpContext http, Func<int, string, Task<IResult>> work)
    {
        var fac = http.User.FacilityId();
        if (fac == 0) return Results.Problem(title: "Your account has no unit. Ask IT to assign one.", statusCode: 403);
        try { return await work(fac, http.User.Username()); }
        catch (ValidationFailed v)
        {
            var title = v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message;
            return Results.ValidationProblem(v.Errors, title: title);
        }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (OpdConflict x) { return Results.Problem(title: x.Message, statusCode: 409); }
    }

    public static void MapAdmissionEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/ipd");
        const string Read = Permissions.IpdAny, Admit = Permissions.IpdAdmit, Advise = Permissions.AdmissionAdvise;

        g.MapGet("/free-beds", (string? gender, int? wardId, string? wardClass, long? bookingId, IpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.FreeBedsAsync(fac, gender, wardId, wardClass, bookingId)))).RequireAuthorization(Read);

        // change 093: bed booking, retained beds, pre-authorisation
        g.MapGet("/bookings", (string? state, string? q, IpdService svc, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await svc.BookingsAsync(fac, state, q)))).RequireAuthorization(Read);
        g.MapGet("/bookings/one", (long id, IpdService svc, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await svc.BookingAsync(fac, id)))).RequireAuthorization(Read);
        g.MapPost("/bookings", (BookingInput body, IpdService svc, HttpContext http) => Run(http, async (fac, by) => Results.Ok(await svc.SaveBookingAsync(fac, null, body, by)))).RequireAuthorization(Admit);
        g.MapPut("/bookings", (long id, BookingInput body, IpdService svc, HttpContext http) => Run(http, async (fac, by) => Results.Ok(await svc.SaveBookingAsync(fac, id, body, by)))).RequireAuthorization(Admit);
        g.MapPost("/bookings/close", (long id, BookingClose body, IpdService svc, HttpContext http) => Run(http, async (fac, by) => { await svc.CloseBookingAsync(fac, id, body, by); return Results.NoContent(); })).RequireAuthorization(Admit);
        g.MapGet("/availability", (DateOnly? date, IpdService svc, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await svc.AvailabilityAsync(fac, date)))).RequireAuthorization(Read);
        g.MapGet("/holds", (IpdService svc, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await svc.HoldsAsync(fac)))).RequireAuthorization(Read);
        g.MapGet("/retained", (bool? open, IpdService svc, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await svc.RetainedAsync(fac, open ?? true)))).RequireAuthorization(Read);
        g.MapPost("/retained/release", (long id, ReleaseInput body, IpdService svc, HttpContext http) => Run(http, async (fac, by) => { await svc.ReleaseAsync(fac, id, body.Reason, by); return Results.NoContent(); })).RequireAuthorization(Admit);
        g.MapGet("/preauth", (string? state, string? q, IpdService svc, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await svc.PreAuthsAsync(fac, state, q)))).RequireAuthorization(Read);
        g.MapGet("/preauth/one", (long id, IpdService svc, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await svc.PreAuthAsync(fac, id)))).RequireAuthorization(Read);
        g.MapGet("/preauth/for-admission", (long admissionId, IpdService svc, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await svc.PreAuthForAdmissionAsync(fac, admissionId)))).RequireAuthorization();
        g.MapPost("/preauth", (PreAuthInput body, IpdService svc, HttpContext http) => Run(http, async (fac, by) => Results.Ok(await svc.CreatePreAuthAsync(fac, body, by)))).RequireAuthorization(Permissions.IpdPreAuth);
        g.MapPost("/preauth/event", (long id, PreAuthEventInput body, IpdService svc, HttpContext http) => Run(http, async (fac, by) => Results.Ok(await svc.PreAuthEventAsync(fac, id, body, by)))).RequireAuthorization(Permissions.IpdPreAuth);
        g.MapGet("/admit-patient", (string? uhid, IpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.AdmitPatientAsync(fac, uhid)))).RequireAuthorization(Admit);

        g.MapGet("/admissions", (string? status, DateOnly? from, DateOnly? to, string? q, IpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.AdmissionsAsync(fac, status, from, to, q)))).RequireAuthorization(Read);
        g.MapGet("/admissions/one", (long? id, string? ipNo, IpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.AdmissionAsync(fac, id, ipNo)))).RequireAuthorization(Read);
        g.MapPost("/admissions", (AdmitRequest body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.AdmitAsync(body, fac, by)))).RequireAuthorization(Admit);
        g.MapPost("/admissions/cancel", (long id, CancelRequest body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CancelAdmissionAsync(id, body.Reason, fac, by)))).RequireAuthorization(Admit);

        g.MapPost("/admissions/transfer", (long id, TransferRequest body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.TransferAsync(id, body, fac, by)))).RequireAuthorization(Admit);

        g.MapPost("/deposits", (long admissionId, DepositInput body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.AddDepositAsync(admissionId, body, fac, by)))).RequireAuthorization(Admit);
        g.MapPost("/deposits/cancel", (long id, CancelRequest body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CancelDepositAsync(id, body.Reason, fac, by)))).RequireAuthorization(Admit);

        g.MapGet("/occupancy", (IpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.OccupancyAsync(fac)))).RequireAuthorization(Read);

        g.MapGet("/advice", (string? status, int? days, long? visitId, IpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.AdvicesAsync(fac, status, days, visitId)))).RequireAuthorization(Permissions.AdviceRead);
        g.MapPost("/advice", (AdviceCreate body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.AdviseAsync(body, fac, by)))).RequireAuthorization(Permissions.EmrWrite);
        g.MapPost("/advice/cancel", (long id, CancelRequest body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CancelAdviceAsync(id, body.Reason, fac, by)))).RequireAuthorization(Advise);
    }
}
