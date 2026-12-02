using Hmis.Api.Abdm;
using Hmis.Api.Auth;

namespace Hmis.Api.Endpoints;

/// <summary>
/// ABDM / ABHA for the registration desk (policy abha.use: patient.register or patient.edit).
///   GET  /api/abdm/status                       mode (Simulator / Sandbox / Production), test OTP in the simulator
///   POST /api/abdm/enrol/start   { value: aadhaar, consent }          create ABHA: OTP to the Aadhaar-linked mobile
///   POST /api/abdm/enrol/verify  { sid, otp, mobile }                 Aadhaar OTP + mobile for the ABHA
///   POST /api/abdm/enrol/mobile  { sid, mobile }                      send the mobile OTP again / to another number
///   POST /api/abdm/enrol/mobile-verify { sid, otp }
///   POST /api/abdm/enrol/address { sid, address }                     choose the ABHA address
///   POST /api/abdm/login/start   { method: mobile|abha-number|aadhaar, value, consent }   verify an existing ABHA
///   POST /api/abdm/login/verify  { sid, otp }
///   POST /api/abdm/login/account { sid, abhaNumber }                  when several ABHAs share the mobile
///   GET  /api/abdm/card?sid=                    ABHA card image
///   POST /api/abdm/link          { sid, uhid }                        mark the saved patient's ABHA as verified with ABDM
/// Each step answers { sid, next, message, profile?, suggestions?, accounts?, existingUhid? }.
/// </summary>
public static class AbdmEndpoints
{
    public static void MapAbdmEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/abdm").RequireAuthorization(Permissions.AbhaUse);

        g.MapGet("/status", (AbhaService s) => Results.Ok(s.Status()));
        g.MapPost("/enrol/start", (AbhaStart b, AbhaService s, HttpContext h) => Run(() => s.EnrolStartAsync(b, h.User.Username())));
        g.MapPost("/enrol/verify", (AbhaOtp b, AbhaService s, HttpContext h) => Run(() => s.EnrolVerifyAsync(b, h.User.Username())));
        g.MapPost("/enrol/mobile", (AbhaMobile b, AbhaService s, HttpContext h) => Run(() => s.EnrolMobileAgainAsync(b, h.User.Username())));
        g.MapPost("/enrol/mobile-verify", (AbhaOtp b, AbhaService s, HttpContext h) => Run(() => s.EnrolMobileVerifyAsync(b, h.User.Username())));
        g.MapPost("/enrol/address", (AbhaAddressPick b, AbhaService s, HttpContext h) => Run(() => s.EnrolAddressAsync(b, h.User.Username())));
        g.MapPost("/login/start", (AbhaStart b, AbhaService s, HttpContext h) => Run(() => s.LoginStartAsync(b, h.User.Username())));
        g.MapPost("/login/verify", (AbhaOtp b, AbhaService s, HttpContext h) => Run(() => s.LoginVerifyAsync(b, h.User.Username())));
        g.MapPost("/login/account", (AbhaAccountPick b, AbhaService s, HttpContext h) => Run(() => s.LoginAccountAsync(b, h.User.Username())));
        g.MapPost("/link", (AbhaLink b, AbhaService s, HttpContext h) => Run(() => s.LinkAsync(b, h.User.Username())));
        g.MapGet("/card", async (string sid, AbhaService s, HttpContext h) =>
        {
            try
            {
                var (bytes, type) = await s.CardAsync(sid, h.User.Username());
                return Results.File(bytes, type, type.Contains("svg") ? "abha-card.svg" : type.Contains("pdf") ? "abha-card.pdf" : "abha-card.png");
            }
            catch (AbdmError e) { return Problem(e); }
        });
    }

    private static async Task<IResult> Run<T>(Func<Task<T>> f)
    {
        try { return Results.Ok(await f()); }
        catch (AbdmError e) { return Problem(e); }
    }

    private static IResult Problem(AbdmError e) => e.Field is { } f && e.Status == 400
        ? Results.ValidationProblem(new Dictionary<string, string[]> { [f] = new[] { e.Message } }, title: e.Message)
        : Results.Problem(title: e.Message, statusCode: e.Status);
}
