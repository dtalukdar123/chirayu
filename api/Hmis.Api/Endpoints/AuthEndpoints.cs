using Hmis.Api.Auth;

namespace Hmis.Api.Endpoints;

public sealed record LogoutRequest(bool? Idle);

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/auth");

        g.MapPost("/login", async (LoginRequest req, AuthService auth, HttpContext http) =>
        {
            var (ok, error, status) = await auth.LoginAsync(req, http.Connection.RemoteIpAddress?.ToString(), http.Request.Headers.UserAgent.ToString());
            return ok is not null ? Results.Ok(ok) : Results.Problem(title: error, statusCode: status);
        }).AllowAnonymous();

        // Allowed with a "must change password" token, which carries no other permissions.
        g.MapPost("/change-password", async (ChangePasswordRequest req, AuthService auth, HttpContext http) =>
        {
            var (ok, error, status) = await auth.ChangePasswordAsync(http.User.Username(), req);
            if (ok is not null) await auth.LogEventAsync(http.User.Username(), "PASSWORD", ok.User.FacilityId, http.Connection.RemoteIpAddress?.ToString(), http.Request.Headers.UserAgent.ToString());
            return ok is not null ? Results.Ok(ok) : Results.Problem(title: error, statusCode: status);
        }).RequireAuthorization();

        // Work in another unit / location: a new token for the same user with that unit, if the user is given it.
        g.MapPost("/switch-unit", async (Hmis.Api.Org.SwitchUnitRequest req, AuthService auth, HttpContext http) =>
        {
            if (http.User.HasClaim("pwchange", "1")) return Results.Problem(title: "Change your password first", statusCode: 403);
            var (ok, error, status) = await auth.SwitchUnitAsync(http.User.Username(), req.FacilityId ?? 0);
            if (ok is not null) await auth.LogEventAsync(http.User.Username(), "UNIT", ok.User.FacilityId, http.Connection.RemoteIpAddress?.ToString(), http.Request.Headers.UserAgent.ToString());
            return ok is not null ? Results.Ok(ok) : Results.Problem(title: error, statusCode: status);
        }).RequireAuthorization();

        // Signing out (change 076): only for the log; the token simply stops being used.
        g.MapPost("/logout", async (LogoutRequest? req, AuthService auth, HttpContext http) =>
        {
            await auth.LogEventAsync(http.User.Username(), req?.Idle == true ? "TIMED_OUT" : "SIGN_OUT", http.User.FacilityId(), http.Connection.RemoteIpAddress?.ToString(), http.Request.Headers.UserAgent.ToString());
            return Results.NoContent();
        }).RequireAuthorization().DisableAntiforgery();
    }
}
