using Hmis.Api.Auth;
using Hmis.Api.Framework;

namespace Hmis.Api.Endpoints;

/// <summary>GET /api/tasks?keys=fo.appt,fo.queue → { "fo.appt": 12, … }: work waiting, for the task boards (change 040). Any signed-in user; each count checks its own permissions.</summary>
public static class TaskEndpoints
{
    public static void MapTaskEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/tasks", async (string? keys, TaskBoardService svc, HttpContext http) =>
        {
            var fac = http.User.FacilityId();
            if (fac == 0) return Results.Ok(new Dictionary<string, int>());
            return Results.Ok(await svc.CountsAsync((keys ?? "").Split(','), http.User, fac, http.User.Username()));
        }).RequireAuthorization();
    }
}
