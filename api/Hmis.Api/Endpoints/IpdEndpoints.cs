using Hmis.Api.Auth;
using Hmis.Api.Ipd;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// In-patient masters, for the unit the user is signed in to. Ids go in the query string.
///   GET  /api/ipd/summary                         bed counts for the unit
///   GET  /api/ipd/buildings?all=1                 buildings with their floors        POST/PUT /api/ipd/buildings(?id=)    POST/PUT /api/ipd/floors(?id=)
///   GET  /api/ipd/nursing-stations?all=1          POST/PUT /api/ipd/nursing-stations(?id=)
///   GET  /api/ipd/nursing-stations/users?id=      PUT /api/ipd/nursing-stations/users?id=  { userIds }
///   GET  /api/ipd/user-stations?userId=          PUT /api/ipd/user-stations?userId=  { allStations, nursingStationIds }   (Users screen)
///   GET  /api/ipd/users                           GET /api/ipd/stores        (to choose an in-charge and a ward store)
///   GET  /api/ipd/bed-types?all=1&tariffId=      POST/PUT /api/ipd/bed-types(?id=)   (with their charge services)
///   GET  /api/ipd/charge-services?q=              services a bed type can charge, with ward-class prices
///   GET  /api/ipd/tariffs                         active tariffs (to see bed charges as a company or scheme pays them)
///   GET  /api/ipd/wards?all=1                     GET /api/ipd/wards/one?id=  (rooms and beds)   POST/PUT /api/ipd/wards(?id=)
///   POST /api/ipd/rooms/to-open?id=&labelStyle=   (a room's beds become open-ward beds; the room goes inactive)
///   POST/PUT /api/ipd/rooms(?id=)                 POST /api/ipd/rooms/bulk  { wardId, from, to, prefix, bedsPerRoom, bedTypeId, labelStyle }
///   POST/PUT /api/ipd/beds(?id=)                  POST /api/ipd/beds/bulk   { roomId, count, bedTypeId, labelStyle }
/// </summary>
public static class IpdEndpoints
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

    private static bool Flag(string? v) => v is "1" or "true";

    public static void MapIpdEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/ipd");
        const string Read = Permissions.IpdAny, Write = Permissions.IpdMasters;

        g.MapGet("/summary", (IpdService svc, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await svc.SummaryAsync(fac)))).RequireAuthorization(Read);

        // ---------------- buildings and floors
        g.MapGet("/buildings", (string? all, IpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.BuildingsAsync(fac, Flag(all))))).RequireAuthorization(Read);
        g.MapPost("/buildings", (BuildingEdit body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveBuildingAsync(null, body, fac, by)))).RequireAuthorization(Write);
        g.MapPut("/buildings", (int id, BuildingEdit body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveBuildingAsync(id, body, fac, by)))).RequireAuthorization(Write);
        g.MapPost("/floors", (FloorEdit body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveFloorAsync(null, body, fac, by)))).RequireAuthorization(Write);
        g.MapPut("/floors", (int id, FloorEdit body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveFloorAsync(id, body, fac, by)))).RequireAuthorization(Write);

        // ---------------- nursing stations
        g.MapGet("/nursing-stations", (string? all, IpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.NursingStationsAsync(fac, Flag(all))))).RequireAuthorization(Read);
        g.MapPost("/nursing-stations", (NursingStationEdit body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveNursingStationAsync(null, body, fac, by)))).RequireAuthorization(Write);
        g.MapPut("/nursing-stations", (int id, NursingStationEdit body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveNursingStationAsync(id, body, fac, by)))).RequireAuthorization(Write);
        g.MapGet("/nursing-stations/users", (int id, IpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.NursingStationUsersAsync(id, fac)))).RequireAuthorization(Write);
        g.MapPut("/nursing-stations/users", (int id, NsUsersEdit body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveNursingStationUsersAsync(id, body, fac, by)))).RequireAuthorization(Write);
        g.MapGet("/user-stations", (int userId, IpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.UserStationsAsync(userId, fac)))).RequireAuthorization(Permissions.AdminUsers);
        g.MapPut("/user-stations", (int userId, UserStationsEdit body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveUserStationsAsync(userId, body, fac, by)))).RequireAuthorization(Permissions.AdminUsers);
        g.MapGet("/users", (IpdService svc, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await svc.UsersAsync(fac)))).RequireAuthorization(Permissions.IpdAny);
        g.MapGet("/stores", (IpdService svc, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await svc.StoresAsync(fac)))).RequireAuthorization(Permissions.IpdAny);

        // ---------------- bed types
        g.MapGet("/bed-types", (string? all, int? tariffId, IpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.BedTypesAsync(fac, Flag(all), tariffId)))).RequireAuthorization(Read);
        g.MapGet("/tariffs", (IpdService svc, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await svc.TariffsAsync(fac)))).RequireAuthorization(Read);
        g.MapGet("/charge-services", (string? q, IpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.ChargeServicesAsync(fac, q)))).RequireAuthorization(Write);
        g.MapPost("/bed-types", (BedTypeEdit body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveBedTypeAsync(null, body, fac, by)))).RequireAuthorization(Write);
        g.MapPut("/bed-types", (int id, BedTypeEdit body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveBedTypeAsync(id, body, fac, by)))).RequireAuthorization(Write);

        // ---------------- wards, rooms and beds
        g.MapGet("/wards", (string? all, IpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.WardsAsync(fac, Flag(all))))).RequireAuthorization(Read);
        g.MapGet("/wards/one", (int id, IpdService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.WardAsync(id, fac)))).RequireAuthorization(Read);
        g.MapPost("/wards", (WardEdit body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveWardAsync(null, body, fac, by)))).RequireAuthorization(Write);
        g.MapPut("/wards", (int id, WardEdit body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveWardAsync(id, body, fac, by)))).RequireAuthorization(Write);
        g.MapPost("/rooms", (RoomEdit body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveRoomAsync(null, body, fac, by)))).RequireAuthorization(Write);
        g.MapPut("/rooms", (int id, RoomEdit body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveRoomAsync(id, body, fac, by)))).RequireAuthorization(Write);
        g.MapPost("/rooms/to-open", (int id, string? labelStyle, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.RoomToOpenWardAsync(id, labelStyle, fac, by)))).RequireAuthorization(Write);
        g.MapPost("/rooms/bulk", (RoomsBulk body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.AddRoomsAsync(body, fac, by)))).RequireAuthorization(Write);
        g.MapPost("/beds", (BedEdit body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveBedAsync(null, body, fac, by)))).RequireAuthorization(Write);
        g.MapPut("/beds", (int id, BedEdit body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveBedAsync(id, body, fac, by)))).RequireAuthorization(Write);
        g.MapPost("/beds/bulk", (BedsBulk body, IpdService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.AddBedsAsync(body, fac, by)))).RequireAuthorization(Write);
    }
}
