using Hmis.Api.Auth;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Hmis.Api.Staff;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Employee master and user logins.
///   GET  /api/employees?q=&departmentId=&all=1&limit=     GET /api/employees/one?id=
///   POST /api/employees                                    PUT /api/employees?id=
///   GET  /api/permissions                                 GET /api/roles?all=1   GET /api/roles/one?id=
///   POST /api/roles   PUT /api/roles?id=   DELETE /api/roles?id=   (Roles and permissions screen)
///   GET  /api/users?q=&all=1                               GET /api/users/one?id=
///   POST /api/users  (returns the temporary password once) PUT /api/users?id=
///   POST /api/users/reset-password?id=                     POST /api/users/unlock?id=
/// </summary>
public static class StaffEndpoints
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

    public static void MapStaffEndpoints(this IEndpointRouteBuilder app)
    {
        var emp = app.MapGroup("/api/employees");
        emp.MapGet("", (string? q, int? departmentId, string? all, int? limit, StaffService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.EmployeesAsync(fac, q, departmentId, all is "1" or "true", limit ?? 300))))
            .RequireAuthorization(Permissions.EmployeesRead);
        emp.MapGet("/one", (int id, StaffService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.EmployeeAsync(id, fac))))
            .RequireAuthorization(Permissions.EmployeesRead);
        emp.MapPost("", (EmployeeEdit body, StaffService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveEmployeeAsync(null, body, fac, by))))
            .RequireAuthorization(Permissions.MastersEmployees);
        emp.MapPut("", (int id, EmployeeEdit body, StaffService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveEmployeeAsync(id, body, fac, by))))
            .RequireAuthorization(Permissions.MastersEmployees);

        emp.MapPost("/make-doctor", (int id, StaffService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.MakeDoctorAsync(id, fac, by))))
            .RequireAuthorization(Permissions.OpdMasters);

        app.MapGet("/api/permissions", async (StaffService svc) => Results.Ok(await svc.PermissionsAsync()))
            .RequireAuthorization(Permissions.AdminUsers);
        var roles = app.MapGroup("/api/roles").RequireAuthorization(Permissions.AdminUsers);
        roles.MapGet("", (string? all, StaffService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.RolesAsync(all is "1" or "true"))));
        roles.MapGet("/one", (int id, StaffService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.RoleAsync(id))));
        roles.MapPost("", (RoleEdit body, StaffService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveRoleAsync(null, body, by))));
        roles.MapPut("", (int id, RoleEdit body, StaffService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveRoleAsync(id, body, by))));
        roles.MapGet("/access", (StaffService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.ItemAccessAsync())));
        roles.MapPut("/access", (int roleId, ItemAccessSave body, StaffService svc, HttpContext http) =>
            Run(http, async (_, by) =>
            {
                await svc.SaveItemAccessAsync(roleId, body, by);
                return Results.Ok(await svc.ItemAccessAsync());
            }));
        roles.MapDelete("", (int id, StaffService svc, HttpContext http) =>
            Run(http, async (_, by) => { await svc.DeleteRoleAsync(id, by); return Results.NoContent(); }));

        var users = app.MapGroup("/api/users").RequireAuthorization(Permissions.AdminUsers);
        // change 076: the user log
        users.MapGet("/log/summary", (DateOnly? from, DateOnly? to, string? user, UserLogService s, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await s.SummaryAsync(from, to, user))));
        users.MapGet("/log/events", (DateOnly? from, DateOnly? to, string? user, bool? failed, UserLogService s, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await s.EventsAsync(from, to, user, failed == true))));
        users.MapGet("/log/changes", (DateOnly? from, DateOnly? to, string? user, string? what, UserLogService s, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await s.ChangesAsync(from, to, user, what))));
        users.MapGet("", (string? q, string? all, StaffService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.UsersAsync(q, all is "1" or "true"))));
        users.MapGet("/one", (int id, StaffService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.UserAsync(id))));
        users.MapPost("", (UserEdit body, StaffService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveUserAsync(null, body, fac, by))));
        users.MapPut("", (int id, UserEdit body, StaffService svc, HttpContext http) =>
            Run(http, async (fac, by) =>
            {
                await svc.SaveUserAsync(id, body, fac, by);
                return Results.Ok(await svc.UserAsync(id));
            }));
        users.MapPost("/reset-password", (int id, StaffService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.ResetPasswordAsync(id, by))));
        users.MapPost("/unlock", (int id, StaffService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.UnlockAsync(id, by))));
    }
}
