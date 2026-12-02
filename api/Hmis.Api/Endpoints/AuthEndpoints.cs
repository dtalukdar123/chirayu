using Hmis.Api.Auth;

namespace Hmis.Api.Endpoints;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/auth");

        g.MapPost("/login", async (LoginRequest req, AuthService auth, HttpContext http) =>
        {
            var (ok, error, status) = await auth.LoginAsync(req, http.Connection.RemoteIpAddress?.ToString());
            return ok is not null ? Results.Ok(ok) : Results.Problem(title: error, statusCode: status);
        }).AllowAnonymous();

        // Allowed with a "must change password" token, which carries no other permissions.
        g.MapPost("/change-password", async (ChangePasswordRequest req, AuthService auth, HttpContext http) =>
        {
            var (ok, error, status) = await auth.ChangePasswordAsync(http.User.Username(), req);
            return ok is not null ? Results.Ok(ok) : Results.Problem(title: error, statusCode: status);
        }).RequireAuthorization();

        // Work in another unit / location: a new token for the same user with that unit, if the user is given it.
        g.MapPost("/switch-unit", async (Hmis.Api.Org.SwitchUnitRequest req, AuthService auth, HttpContext http) =>
        {
            if (http.User.HasClaim("pwchange", "1")) return Results.Problem(title: "Change your password first", statusCode: 403);
            var (ok, error, status) = await auth.SwitchUnitAsync(http.User.Username(), req.FacilityId ?? 0);
            return ok is not null ? Results.Ok(ok) : Results.Problem(title: error, statusCode: status);
        }).RequireAuthorization();
    }
}
