using System.Security.Claims;
using Hmis.Api.Auth;
using Hmis.Api.Framework;
using Hmis.Api.Nursing;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Nursing (change 043). Any nursing or clinical user (policy nur.any) reads; nur.chart charts (for patients of one's nursing stations);
/// emr.write orders medicines and investigations, stops them and writes progress notes. The service checks who may do what.
///   GET  /api/nursing/setup  /stations  /board?stationId=&amp;mine=1  /patient?admissionId=
///   GET  /api/nursing/vitals?admissionId=&amp;hours=   POST /api/nursing/vitals
///   GET  /api/nursing/med-orders?admissionId=   POST /api/nursing/med-orders   POST /api/nursing/med-orders/stop?id=
///   GET  /api/nursing/mar?admissionId=&amp;date=   POST /api/nursing/mar
///   GET  /api/nursing/orders?admissionId=   POST /api/nursing/orders   POST /api/nursing/orders/done?id=   POST /api/nursing/orders/cancel?id=
///   priced grids (change 054):
///   GET  /api/nursing/balance?admissionId=        advance, charges so far, patient's share, what is left
///   GET  /api/nursing/pharmacy?admissionId=       pharmacies, the ward's pharmacy, how medicines are paid
///   GET  /api/nursing/pharmacy/items?storeId=&amp;q=   items with rate and stock   ·   GET /api/nursing/prices?admissionId=&amp;ids=1,2
///   POST /api/nursing/med-grid  { admissionId, storeId, priority, remarks, lines }   POST /api/nursing/service-grid  { admissionId, lines }
///   GET  /api/nursing/indents?admissionId=        POST /api/nursing/indents/cancel-line?id=  { text }
///   POST /api/nursing/ack?admissionId=
///   GET  /api/nursing/io?admissionId=&amp;date=   POST /api/nursing/io
///   GET  /api/nursing/assessments?admissionId=   POST /api/nursing/assessments
///   GET  /api/nursing/notes?admissionId=&amp;kind=   POST /api/nursing/notes
///   POST /api/nursing/strike?kind=vitals|io|mar|note|form&amp;id=
///   e-forms: GET /api/nursing/forms/defs  /forms/config (PUT: nur.manage)  /forms/status?admissionId=  /forms/entries?admissionId=&amp;code=  /forms/to-sign
///            POST /api/nursing/forms/entries   PUT /api/nursing/forms/entries?id=   POST /api/nursing/forms/countersign?id=
/// </summary>
public static class NursingEndpoints
{
    private static bool Has(ClaimsPrincipal u, params string[] perms) => perms.Any(p => u.HasClaim("perm", p));

    private static async Task<IResult> Run(HttpContext http, Func<NurUser, Task<IResult>> work)
    {
        var u = http.User;
        var fac = u.FacilityId();
        if (fac == 0) return Results.Problem(title: "Your account has no facility. Ask IT to assign one.", statusCode: 403);
        var admin = u.HasClaim("role", "ADMIN");
        var me = new NurUser(fac, u.Username(), admin, admin || Has(u, Permissions.NurChart), admin || Has(u, Permissions.EmrWrite), true, admin || Has(u, Permissions.IpBill));
        try { return await work(me); }
        catch (ValidationFailed v) { return Results.ValidationProblem(v.Errors, title: v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message); }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (Forbidden f) { return Results.Problem(title: f.Message, statusCode: 403); }
        catch (OpdConflict x) { return Results.Problem(title: x.Message, statusCode: 409); }
    }

    public static void MapNursingEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/nursing").RequireAuthorization(Permissions.NurAny);
        g.MapGet("/setup", (NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.SetupAsync(me))));
        g.MapGet("/stations", (NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.StationsAsync(me))));
        g.MapGet("/board", (int? stationId, string? mine, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.BoardAsync(me, stationId, mine is "1" or "true"))));
        g.MapGet("/patient", (long admissionId, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.PatientAsync(me, admissionId))));

        g.MapGet("/vitals", (long admissionId, int? hours, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.VitalsAsync(me, admissionId, hours ?? 72))));
        g.MapPost("/vitals", (NurVitalsInput body, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.AddVitalsAsync(me, body))));

        g.MapGet("/med-orders", (long admissionId, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.MedOrdersAsync(me, admissionId))));
        g.MapPost("/med-orders", (NurMedOrderInput body, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.OrderMedicineAsync(me, body))));
        g.MapPost("/med-orders/stop", (long id, NurTextRequest body, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.StopMedicineAsync(me, id, body.Text))));
        g.MapGet("/mar", (long admissionId, DateOnly? date, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.MarAsync(me, admissionId, date))));
        g.MapPost("/mar", (NurMarInput body, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.RecordDoseAsync(me, body))));

        g.MapGet("/orders", (long admissionId, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.OrdersAsync(me, admissionId))));
        g.MapPost("/orders", (NurOrderInput body, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.OrderTestAsync(me, body))));
        g.MapPost("/orders/done", (long id, NurTextRequest body, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.TestDoneAsync(me, id, body.Text))));
        g.MapPost("/orders/cancel", (long id, NurTextRequest body, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.CancelTestAsync(me, id, body.Text))));
        g.MapGet("/balance", (long admissionId, Hmis.Api.Billing.IpBillingService b, HttpContext h) => Run(h, async me => Results.Ok(await b.WardBalanceAsync(admissionId, me.FacilityId, me.Username))));
        g.MapGet("/pharmacy", (long admissionId, Hmis.Api.Billing.IpBillingService b, HttpContext h) => Run(h, async me => Results.Ok(await b.WardPharmacyAsync(admissionId, me.FacilityId, me.Username, me.CanDiscount))));
        g.MapGet("/pharmacy/items", (int storeId, string? q, Hmis.Api.Billing.IpBillingService b, HttpContext h) => Run(h, async me => Results.Ok(await b.WardItemsAsync(storeId, q, me.FacilityId))));
        g.MapGet("/prices", (long admissionId, string? ids, Hmis.Api.Billing.IpBillingService b, HttpContext h) => Run(h, async me => Results.Ok(await b.WardPricesAsync(admissionId,
            (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => int.TryParse(x, out var n) ? n : 0).ToArray(), me.FacilityId))));
        g.MapPost("/med-grid", (NurGridOrder body, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.OrderGridAsync(me, body))));
        g.MapPost("/service-grid", (NurServiceOrder body, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.OrderServicesAsync(me, body))));

        // blood (change 071): the requisition by the doctor; sample, bedside check, transfusion and reactions by the nurse
        static void Chart(NurUser me) { if (!me.CanChart && !me.IsAdmin) throw new Forbidden("Only nurses on the ward record this (permission nur.chart)."); }
        g.MapGet("/blood/components", (Hmis.Api.BloodBank.BbService s, HttpContext h) => Run(h, async me => Results.Ok((await s.ComponentsAsync(me.FacilityId)).Where(c => c.Active))));
        g.MapGet("/blood", (long admissionId, Hmis.Api.BloodBank.BbService s, HttpContext h) => Run(h, async me => Results.Ok(await s.AdmissionRequestsAsync(me.FacilityId, admissionId))));
        g.MapPost("/blood/requisition", (Hmis.Api.BloodBank.BbRequisition body, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.OrderBloodAsync(me, body))));
        g.MapPost("/blood/sample", (long id, Hmis.Api.BloodBank.BbSampleCollected body, Hmis.Api.BloodBank.BbService s, HttpContext h) => Run(h, async me => { Chart(me); return Results.Ok(await s.CollectSampleAsync(id, body, me.FacilityId, me.Username)); }));
        g.MapPost("/blood/bedside", (long id, Hmis.Api.BloodBank.BbBedside body, Hmis.Api.BloodBank.BbService s, HttpContext h) => Run(h, async me => { Chart(me); return Results.Ok(await s.BedsideAsync(id, body, me.FacilityId, me.Username)); }));
        g.MapPost("/blood/start", (long id, Hmis.Api.BloodBank.BbStart body, Hmis.Api.BloodBank.BbService s, HttpContext h) => Run(h, async me => { Chart(me); return Results.Ok(await s.StartTransfusionAsync(id, body, me.FacilityId, me.Username)); }));
        g.MapPost("/blood/observe", (long id, Hmis.Api.BloodBank.BbObs body, Hmis.Api.BloodBank.BbService s, HttpContext h) => Run(h, async me => { Chart(me); return Results.Ok(await s.ObservationAsync(id, body, me.FacilityId, me.Username)); }));
        g.MapPost("/blood/end", (long id, Hmis.Api.BloodBank.BbEnd body, Hmis.Api.BloodBank.BbService s, HttpContext h) => Run(h, async me => { Chart(me); return Results.Ok(await s.EndTransfusionAsync(id, body, me.FacilityId, me.Username)); }));
        g.MapPost("/blood/reaction", (long id, Hmis.Api.BloodBank.BbWardReaction body, Hmis.Api.BloodBank.BbService s, HttpContext h) => Run(h, async me => { Chart(me); return Results.Ok(await s.WardReactionAsync(id, body, me.FacilityId, me.Username)); }));
        g.MapGet("/indents", (long admissionId, Hmis.Api.Billing.IpBillingService b, HttpContext h) => Run(h, async me => Results.Ok(await b.WardIndentsAsync(admissionId, me.FacilityId))));
        g.MapPost("/indents/cancel-line", (long id, NurTextRequest body, Hmis.Api.Billing.IpBillingService b, HttpContext h) => Run(h, async me =>
        {
            if (!me.CanOrder && !me.CanChart) throw new Forbidden("Only doctors and nurses take lines off a pharmacy request.");
            return Results.Ok(await b.CancelIndentLineAsync(id, body.Text, me.FacilityId, me.Username));
        }));
        g.MapPost("/ack", (long admissionId, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.AcknowledgeAsync(me, admissionId))));
        // ward work (change 092): drug requests and receiving, returns to the pharmacy, diet
        g.MapGet("/requests", (int? stationId, string? status, int? days, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.RequestsAsync(me, stationId, status, days ?? 3))));
        g.MapPost("/requests/receive", (long id, NursingService s, HttpContext h) => Run(h, async me => { await s.ReceiveAsync(me, id); return Results.NoContent(); }));
        g.MapGet("/returnable", (long admissionId, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.ReturnableAsync(me, admissionId))));
        g.MapGet("/returns", (int? stationId, string? status, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.ReturnsAsync(me, stationId, status))));
        g.MapPost("/returns", (Hmis.Api.Billing.ReturnRequestIn body, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.RequestReturnAsync(me, body))));
        g.MapPost("/returns/withdraw", (long id, NursingService s, HttpContext h) => Run(h, async me => { await s.WithdrawReturnAsync(me, id); return Results.NoContent(); }));
        g.MapGet("/diet", (int? stationId, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.DietBoardAsync(me, stationId))));
        g.MapPost("/diet", (DietInput body, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.SetDietAsync(me, body))));
        g.MapGet("/diet/history", (long admissionId, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.DietHistoryAsync(me, admissionId))));

        g.MapGet("/io", (long admissionId, DateOnly? date, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.IoAsync(me, admissionId, date))));
        g.MapPost("/io", (NurIoInput body, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.AddIoAsync(me, body))));

        g.MapGet("/assessments", (long admissionId, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.AssessmentsAsync(me, admissionId))));
        g.MapPost("/assessments", (NurAssessmentInput body, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.AddAssessmentAsync(me, body))));

        g.MapGet("/notes", (long admissionId, string? kind, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.NotesAsync(me, admissionId, kind))));
        g.MapPost("/notes", (NurNoteInput body, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.AddNoteAsync(me, body))));

        // e-forms (change 044)
        g.MapGet("/forms/defs", (NursingFormService f, HttpContext h) => Run(h, async me => Results.Ok(await f.EnabledDefsAsync(me.FacilityId))));
        g.MapGet("/forms/config", (NursingFormService f, HttpContext h) => Run(h, async me => Results.Ok(await f.ConfigAsync(me.FacilityId))));
        app.MapPut("/api/nursing/forms/config", (List<NurFormSettingInput> body, NursingFormService f, HttpContext h) => Run(h, async me => Results.Ok(await f.SaveConfigAsync(me.FacilityId, body, me.Username))))
            .RequireAuthorization(Permissions.NurManage);
        g.MapGet("/forms/status", (long admissionId, NursingFormService f, HttpContext h) => Run(h, async me => Results.Ok(await f.PatientStatusAsync(me.FacilityId, admissionId))));
        g.MapGet("/forms/entries", (long admissionId, string? code, NursingFormService f, HttpContext h) => Run(h, async me => Results.Ok(await f.EntriesAsync(me.FacilityId, admissionId, code))));
        g.MapPost("/forms/entries", (NurFormEntryInput body, NursingFormService f, NursingService s, HttpContext h) =>
            Run(h, async me => Results.Ok(await f.AddAsync(me, body, (c, aid, tx) => s.CheckChartAsync(c, me, aid, tx)))));
        g.MapPut("/forms/entries", (long id, NurFormEntryInput body, NursingFormService f, NursingService s, HttpContext h) =>
            Run(h, async me => Results.Ok(await f.UpdateAsync(me, id, body, (c, aid, tx) => s.CheckChartAsync(c, me, aid, tx)))));
        g.MapPost("/forms/countersign", (long id, NursingFormService f, HttpContext h) => Run(h, async me => Results.Ok(await f.CountersignAsync(me, id, p => h.User.HasClaim("perm", p)))));
        g.MapGet("/forms/to-sign", (NursingFormService f, HttpContext h) => Run(h, async me => Results.Ok(await f.ToSignAsync(me, p => h.User.HasClaim("perm", p)))));

        g.MapPost("/strike", (string kind, long id, NurTextRequest body, NursingService s, HttpContext h) => Run(h, async me => Results.Ok(await s.StrikeAsync(me, kind, id, body.Text))));
    }
}
