using Hmis.Api.Abdm;
using Hmis.Api.Auth;

namespace Hmis.Api.Endpoints;

/// <summary>
/// ABDM bridge and Scan and Share (change 045).
///   POST /abdm-bridge/{**path}            callbacks from the ABDM gateway (no login: the gateway's signed token is checked instead)
/// Registration desk (abha.use):
///   GET  /api/abdm/shares?date=           profiles shared today by Scan and Share, newest token first
///   GET  /api/abdm/shares/one?id=
///   POST /api/abdm/shares/link?id=  { uhid }      the patient registered or found for it
///   POST /api/abdm/shares/status?id= { status }   DONE, DISMISSED, WAITING
///   POST /api/abdm/shares/send-details?id=        the details link to the patient's mobile again
/// Patient's phone (no sign-in; the link's key is the permission), change 073:
///   GET  /api/abdm/details?k=    POST /api/abdm/details?k=   the patient's own details after Scan and Share
/// Set-up (abdm.manage):
///   GET  /api/abdm/admin/setup   POST /api/abdm/admin/test-session   POST /api/abdm/admin/register-bridge   POST /api/abdm/admin/register-hip
///   GET  /api/abdm/admin/counters   POST /api/abdm/admin/counters   GET /api/abdm/admin/messages?dir=&amp;q=&amp;take=
///   POST /api/abdm/admin/simulate-share   (not in production)
/// </summary>
public static class AbdmBridgeEndpoints
{
    public sealed record ShareLink(string? Uhid);
    public sealed record ShareStatus(string? Status);

    public static void MapAbdmBridgeEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/abdm-bridge/{**path}", (string? path, HttpContext h, AbdmBridge b) => b.HandleAsync(h, path ?? ""))
            .AllowAnonymous().DisableAntiforgery();

        // Phone test page (Simulator mode only): no sign-in, as a patient's phone has none.
        app.MapGet("/api/abdm/test-share", (AbdmShareService s) => Run(() => s.TestShareInfoAsync())).AllowAnonymous();
        app.MapPost("/api/abdm/test-share", (AbdmTestShare b, AbdmShareService s) => Run(() => s.TestShareAsync(b))).AllowAnonymous().DisableAntiforgery();
        app.MapGet("/api/abdm/details", (string? k, AbdmShareService s) => Run(() => s.DetailsFormAsync(k))).AllowAnonymous();
        app.MapPost("/api/abdm/details", (string? k, AbdmPatientDetails b, AbdmShareService s) => Run(() => s.SaveDetailsAsync(k, b))).AllowAnonymous().DisableAntiforgery();

        var g = app.MapGroup("/api/abdm/shares").RequireAuthorization(Permissions.AbhaUse);
        g.MapGet("", (DateOnly? date, AbdmShareService s, HttpContext h) => Run(() => s.SharesAsync(h.User.FacilityId(), date)));
        g.MapGet("/one", (long id, AbdmShareService s, HttpContext h) => Run(() => s.ShareAsync(h.User.FacilityId(), id)));
        g.MapPost("/link", (long id, ShareLink b, AbdmShareService s, HttpContext h) => Run(() => s.LinkAsync(h.User.FacilityId(), id, b.Uhid, h.User.Username())));
        g.MapPost("/status", (long id, ShareStatus b, AbdmShareService s, HttpContext h) => Run(() => s.SetStatusAsync(h.User.FacilityId(), id, (b.Status ?? "").ToUpperInvariant(), h.User.Username())));
        g.MapPost("/send-details", (long id, AbdmShareService s, HttpContext h) =>
            Run(() => s.SendDetailsAsync(h.User.FacilityId(), id, $"{h.Request.Scheme}://{h.Request.Host}", h.User.Username())));

        var a = app.MapGroup("/api/abdm/admin").RequireAuthorization(Permissions.AbdmManage);
        a.MapGet("/setup", (AbdmShareService s) => Run(() => s.SetupAsync()));
        a.MapPost("/test-session", (AbdmShareService s) => Run(() => s.TestSessionAsync()));
        a.MapPost("/register-bridge", (AbdmShareService s) => Run(() => s.RegisterBridgeAsync()));
        a.MapPost("/register-hip", (AbdmShareService s) => Run(() => s.RegisterHipAsync()));
        a.MapGet("/counters", (AbdmShareService s, HttpContext h) => Run(() => s.CountersAsync(h.User.FacilityId())));
        a.MapPost("/counters", (AbdmCounterInput b, AbdmShareService s, HttpContext h) => Run(() => s.SaveCounterAsync(h.User.FacilityId(), b, h.User.Username())));
        a.MapGet("/messages", (string? dir, string? q, int? take, AbdmShareService s) => Run(() => s.MessagesAsync(dir, q, take ?? 100)));
        a.MapPost("/simulate-share", (AbdmSimShare b, AbdmShareService s, HttpContext h) => Run(() => s.SimulateShareAsync(h.User.FacilityId(), b)));
    }

    private static async Task<IResult> Run<T>(Func<Task<T>> f)
    {
        try { return Results.Ok(await f()); }
        catch (AbdmError e)
        {
            return e.Field is { } fl && e.Status == 400
                ? Results.ValidationProblem(new Dictionary<string, string[]> { [fl] = new[] { e.Message } }, title: e.Message)
                : Results.Problem(title: e.Message, statusCode: e.Status);
        }
    }
}
