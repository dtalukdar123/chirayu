using System.Security.Claims;
using Hmis.Api.Auth;
using Hmis.Api.Hr;
using Hmis.Api.Opd;
using Hmis.Api.Ot;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Operation theatre (change 114), under /api/ot:
///   setup; theatres (POST ?id=); settings (POST); list?view=; schedule?date=;
///   surgery (GET ?id=, POST ?id=); surgery/schedule; surgery/act?act=postpone|cancel|reopen; surgery/time?what=in|anaes|incision|closure|out;
///   surgery/checklist?phase=; surgery/notes; surgery/pharmacy; surgery/items?storeId=&q=; surgery/consumables; surgery/bill (GET preview, POST post);
///   change 116: pac (GET ?surgeryId= or ?uhid=, POST), pac/one?id=; surgery/anaes (GET, POST); surgery/recovery (GET), surgery/recovery/in|obs|out
/// </summary>
public static class OtEndpoints
{
    private static HrCaller Caller(ClaimsPrincipal u) => new(u.FacilityId(), u.Username(),
        u.FindAll("role").Select(c => c.Value).ToHashSet(StringComparer.Ordinal),
        u.FindAll("perm").Select(c => c.Value).ToHashSet(StringComparer.Ordinal));

    private static async Task<IResult> Run(ClaimsPrincipal u, string[] need, Func<HrCaller, Task<IResult>> work)
    {
        var who = Caller(u);
        if (who.FacilityId == 0) return Results.Problem(title: "Your account has no unit. Ask IT to assign one.", statusCode: 403);
        if (need.Length > 0 && !need.Any(who.Can)) return Results.Problem(title: "You do not have permission for this.", statusCode: 403);
        try { return await work(who); }
        catch (ValidationFailed v)
        {
            var title = v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message;
            return Results.ValidationProblem(v.Errors, title: title);
        }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (Hmis.Api.Hr.Forbidden f) { return Results.Problem(title: f.Message, statusCode: 403); }
        catch (OpdConflict c) { return Results.Problem(title: c.Message, statusCode: 409); }
    }

    private static readonly string[] See = { "ot.view", "ot.request", "ot.schedule", "ot.nurse", "ot.bill", "ot.anaes" };
    private static readonly string[] Anaes = { "ot.anaes" };
    private static readonly string[] Req = { "ot.request", "ot.schedule" };
    private static readonly string[] Sch = { "ot.schedule" };
    private static readonly string[] Nurse = { "ot.nurse" };
    private static readonly string[] Notes = { "ot.nurse", "ot.request" };
    private static readonly string[] Bill = { "ot.bill" };

    public static void MapOtEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/ot").RequireAuthorization();
        g.MapGet("/setup", (OtService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.SetupAsync(w))));
        g.MapPost("/theatres", (int? id, TheatreInput b, OtService s, ClaimsPrincipal u) => Run(u, Sch, async w => Results.Ok(await s.SaveTheatreAsync(w, id, b))));
        g.MapPost("/settings", (OtSettingInput b, OtService s, ClaimsPrincipal u) => Run(u, Sch, async w => { await s.SaveSettingsAsync(w, b); return Results.NoContent(); }));
        g.MapGet("/list", (string? view, string? q, DateOnly? from, DateOnly? to, OtService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.ListAsync(w, view, q, from, to))));
        g.MapGet("/schedule", (DateOnly? date, OtService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.ScheduleAsync(w, date))));
        g.MapGet("/surgery", (long id, OtService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.GetAsync(w, id))));
        g.MapPost("/surgery", (long? id, SurgeryInput b, OtService s, ClaimsPrincipal u) => Run(u, Req, async w => Results.Ok(await s.SaveAsync(w, id, b))));
        g.MapPost("/surgery/schedule", (long id, OtScheduleInput b, OtService s, ClaimsPrincipal u) => Run(u, Sch, async w => { await s.ScheduleSurgeryAsync(w, id, b); return Results.NoContent(); }));
        g.MapPost("/surgery/act", (long id, string act, OtReasonInput b, OtService s, ClaimsPrincipal u) => Run(u, Sch, async w => { await s.ActAsync(w, id, act, b); return Results.NoContent(); }));
        g.MapPost("/surgery/time", (long id, string what, OtTimeInput b, OtService s, ClaimsPrincipal u) => Run(u, Nurse, async w => { await s.TimeAsync(w, id, what, b); return Results.NoContent(); }));
        g.MapPost("/surgery/checklist", (long id, string phase, OtChecklistInput b, OtService s, ClaimsPrincipal u) => Run(u, Nurse, async w => { await s.SaveChecklistAsync(w, id, phase, b); return Results.NoContent(); }));
        g.MapPost("/surgery/notes", (long id, SurgeryNotesInput b, OtService s, ClaimsPrincipal u) => Run(u, Notes, async w => { await s.SaveNotesAsync(w, id, b); return Results.NoContent(); }));
        // change 116: anaesthesia
        g.MapGet("/pac", (long? surgeryId, string? uhid, OtService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.PacContextAsync(w, surgeryId, uhid))));
        g.MapGet("/pac/one", (long id, OtService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.PacGetAsync(w, id))));
        g.MapPost("/pac", (PacInput b, OtService s, ClaimsPrincipal u) => Run(u, Anaes, async w => Results.Ok(await s.SavePacAsync(w, b))));
        g.MapGet("/surgery/anaes", (long id, OtService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.AnaesGetAsync(w, id))));
        g.MapPost("/surgery/anaes", (long id, AnaesInput b, OtService s, ClaimsPrincipal u) => Run(u, Anaes, async w => { await s.SaveAnaesAsync(w, id, b); return Results.NoContent(); }));
        g.MapGet("/surgery/recovery", (long id, OtService s, ClaimsPrincipal u) => Run(u, See, async w => Results.Ok(await s.RecoveryGetAsync(w, id))));
        g.MapPost("/surgery/recovery/in", (long id, RecoveryInInput b, OtService s, ClaimsPrincipal u) => Run(u, Nurse, async w => { await s.RecoveryInAsync(w, id, b); return Results.NoContent(); }));
        g.MapPost("/surgery/recovery/obs", (long id, RecoveryObsInput b, OtService s, ClaimsPrincipal u) => Run(u, Nurse, async w => Results.Ok(await s.RecoveryObsAsync(w, id, b))));
        g.MapPost("/surgery/recovery/out", (long id, RecoveryOutInput b, OtService s, ClaimsPrincipal u) => Run(u, Nurse, async w => { await s.RecoveryOutAsync(w, id, b); return Results.NoContent(); }));
        g.MapGet("/surgery/pharmacy", (long id, OtService s, ClaimsPrincipal u) => Run(u, Nurse, async w => Results.Ok(await s.PharmacyAsync(w, id))));
        g.MapGet("/surgery/items", (int storeId, string? q, OtService s, ClaimsPrincipal u) => Run(u, Nurse, async w => Results.Ok(await s.ItemsAsync(w, storeId, q))));
        g.MapPost("/surgery/consumables", (long id, OtConsumablesInput b, OtService s, ClaimsPrincipal u) => Run(u, Nurse, async w => Results.Ok(await s.ConsumablesAsync(w, id, b))));
        g.MapGet("/surgery/bill", (long id, OtService s, ClaimsPrincipal u) => Run(u, Bill, async w => Results.Ok(await s.BillPreviewAsync(w, id))));
        g.MapPost("/surgery/bill", (long id, OtBillInput b, OtService s, ClaimsPrincipal u) => Run(u, Bill, async w => Results.Ok(await s.PostBillAsync(w, id, b))));
    }
}
