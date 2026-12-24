using System.Security.Claims;
using Hmis.Api.Auth;
using Hmis.Api.Hr;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Front Office appointments and queues (change 088), under /api/fo:
///   roster, roster/duty (POST), roster/duty/remove
///   checkup/packages (GET, POST), checkups, checkup (GET), checkup/book, checkup/arrive, checkup/step, checkup/complete, checkup/cancel, checkup/noshow
///   home, home/book, home/update
///   tokens (GET), token (POST), token/call, token/done, tokens/display
/// </summary>
public static class FrontDeskEndpoints
{
    private static HrCaller Caller(ClaimsPrincipal u) => new(u.FacilityId(), u.Username(),
        u.FindAll("role").Select(c => c.Value).ToHashSet(StringComparer.Ordinal),
        u.FindAll("perm").Select(c => c.Value).ToHashSet(StringComparer.Ordinal));

    private static async Task<IResult> Run(ClaimsPrincipal u, string[] need, Func<HrCaller, Task<IResult>> work)
    {
        var who = Caller(u);
        if (need.Length > 0 && !need.Any(who.Can)) return Results.Problem(title: "You do not have permission for this.", statusCode: 403);
        try { return await work(who); }
        catch (ValidationFailed v)
        {
            var title = v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message;
            return Results.ValidationProblem(v.Errors, title: title);
        }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (Hmis.Api.Hr.Forbidden f) { return Results.Problem(title: f.Message, statusCode: 403); }
    }

    private static readonly string[] See = { "opd.view", "opd.book", "opd.queue", "opd.masters", "patient.view", "patient.register", "bill.view" };
    private static readonly string[] Desk = { "opd.book", "patient.register" };
    private static readonly string[] RosterEdit = { "opd.masters" };
    private static readonly string[] PkgEdit = { "masters.billing" };
    private static readonly string[] None = Array.Empty<string>();
    private static readonly string[] QueueSee = { "opd.view", "opd.book", "opd.queue", "opd.masters", "patient.view", "patient.register", "bill.view", "lab.view", "lab.collect", "phm.counter", "phm.ipissue" };

    public static void MapFrontDeskEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/fo").RequireAuthorization();
        g.MapGet("/roster", (DateOnly? from, int? days, int? departmentId, string? q, FrontDeskService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.RosterAsync(w, from, days ?? 7, departmentId, q))));
        g.MapPost("/roster/duty", (DutyInput b, FrontDeskService s, ClaimsPrincipal u) => Run(u, RosterEdit, async w => Results.Ok(await s.AddDutyAsync(w, b))));
        g.MapPost("/roster/duty/remove", (int id, FrontDeskService s, ClaimsPrincipal u) => Run(u, RosterEdit, async w => { await s.RemoveDutyAsync(w, id); return Results.NoContent(); }));

        g.MapGet("/checkup/packages", (string? all, FrontDeskService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.PackagesAsync(w, all is "1"))));
        g.MapPost("/checkup/packages", (CheckupPackageInput b, FrontDeskService s, ClaimsPrincipal u) => Run(u, PkgEdit, async w => Results.Ok(await s.SavePackageAsync(w, b))));
        g.MapGet("/checkups", (DateOnly? date, string? q, FrontDeskService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.BookingsAsync(w, date, q))));
        g.MapGet("/checkup", (long id, FrontDeskService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.BookingAsync(w, id))));
        g.MapPost("/checkup/book", (CheckupBookInput b, FrontDeskService s, ClaimsPrincipal u) => Run(u, Desk, async w => Results.Ok(await s.BookAsync(w, b))));
        g.MapPost("/checkup/arrive", (long id, CheckupArriveInput b, FrontDeskService s, ClaimsPrincipal u) => Run(u, Desk, async w => { await s.ArriveAsync(w, id, b); return Results.NoContent(); }));
        g.MapPost("/checkup/step", (long id, StepInput b, FrontDeskService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.StepAsync(w, id, b))));
        g.MapPost("/checkup/complete", (long id, FrontDeskService s, ClaimsPrincipal u) => Run(u, Desk, async w => { await s.CheckupStatusAsync(w, id, "COMPLETED", new DeskReason(null)); return Results.NoContent(); }));
        g.MapPost("/checkup/cancel", (long id, DeskReason b, FrontDeskService s, ClaimsPrincipal u) => Run(u, Desk, async w => { await s.CheckupStatusAsync(w, id, "CANCELLED", b); return Results.NoContent(); }));
        g.MapPost("/checkup/noshow", (long id, FrontDeskService s, ClaimsPrincipal u) => Run(u, Desk, async w => { await s.CheckupStatusAsync(w, id, "NOSHOW", new DeskReason(null)); return Results.NoContent(); }));

        g.MapGet("/home", (DateOnly? date, string? status, string? q, string? mine, FrontDeskService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.HomeVisitsAsync(w, date, status, q, mine is "1"))));
        g.MapPost("/home/book", (HomeVisitInput b, FrontDeskService s, ClaimsPrincipal u) => Run(u, Desk, async w => Results.Ok(await s.HomeBookAsync(w, b))));
        g.MapPost("/home/update", (long id, HomeVisitUpdate b, FrontDeskService s, ClaimsPrincipal u) => Run(u, See, async w => { await s.HomeUpdateAsync(w, id, b); return Results.NoContent(); }));

        // queue = REG (default), LAB or PHARM (change 089); the service checks who may work each desk
        g.MapGet("/tokens", (DateOnly? date, string? queue, FrontDeskService s, ClaimsPrincipal u) => Run(u, QueueSee, async w => Results.Ok(await s.QueueAsync(w, date, queue))));
        g.MapPost("/token", (TokenInput b, FrontDeskService s, ClaimsPrincipal u) => Run(u, QueueSee, async w => Results.Ok(await s.TokenAsync(w, b))));
        g.MapPost("/token/call", (TokenCallInput b, FrontDeskService s, ClaimsPrincipal u) => Run(u, None, async w => Results.Ok(await s.CallAsync(w, b))));
        g.MapPost("/token/done", (long id, TokenDoneInput b, FrontDeskService s, ClaimsPrincipal u) => Run(u, None, async w => { await s.DoneAsync(w, id, b); return Results.NoContent(); }));
        g.MapGet("/tokens/display", (string? queue, FrontDeskService s, ClaimsPrincipal u) => Run(u, None, async w => Results.Ok(await s.DisplayAsync(w, queue))));
    }
}
