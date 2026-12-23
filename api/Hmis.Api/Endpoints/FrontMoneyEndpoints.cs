using System.Security.Claims;
using Hmis.Api.Auth;
using Hmis.Api.Billing;
using Hmis.Api.Hr;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Front Office money (change 087), under /api/fo:
///   advance (account), advance/receive, advance/cancel, advance/apply, advance/transfer, advance/day
///   refunds, refunds/request, refunds/decide, refunds/pay, refunds/withdraw, refunds/rules (GET, POST)
///   prices/setup, prices, prices/stay, prices/for
///   estimates, estimate (GET, POST), estimate/cancel
/// </summary>
public static class FrontMoneyEndpoints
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

    private static readonly string[] BillView = { "bill.view", "bill.create" };
    private static readonly string[] BillMake = { "bill.create" };
    private static readonly string[] BillCancel = { "bill.cancel" };
    private static readonly string[] RefundSee = { "bill.view", "bill.create", "bill.discount.approve", "masters.billing", "bill.refund.approve" };
    private static readonly string[] Masters = { "masters.billing" };
    private static readonly string[] PriceSee = { "bill.view", "bill.create", "patient.view", "opd.view", "patient.register" };
    private static readonly string[] EstMake = { "bill.create", "patient.register" };

    public static void MapFrontMoneyEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/fo").RequireAuthorization();
        g.MapGet("/advance", (string? uhid, FrontMoneyService s, ClaimsPrincipal u) => Run(u, BillView, async w => Results.Ok(await s.AccountAsync(w, uhid))));
        g.MapPost("/advance/receive", (AdvanceReceiptInput b, FrontMoneyService s, ClaimsPrincipal u) => Run(u, BillMake, async w => Results.Ok(await s.ReceiveAsync(w, b))));
        g.MapPost("/advance/cancel", (long id, ReasonInput b, FrontMoneyService s, ClaimsPrincipal u) => Run(u, BillCancel, async w => { await s.CancelReceiptAsync(w, id, b); return Results.NoContent(); }));
        g.MapPost("/advance/apply", (AdvanceApplyInput b, FrontMoneyService s, ClaimsPrincipal u) => Run(u, BillMake, async w => Results.Ok(await s.ApplyAsync(w, b))));
        g.MapPost("/advance/transfer", (AdvanceTransferInput b, FrontMoneyService s, ClaimsPrincipal u) => Run(u, BillMake, async w => Results.Ok(await s.TransferAsync(w, b))));
        g.MapGet("/advance/day", (DateOnly? day, string? q, FrontMoneyService s, ClaimsPrincipal u) => Run(u, BillView, async w => Results.Ok(await s.DayAsync(w, day, q))));

        g.MapGet("/refunds", (string? view, string? status, DateOnly? from, DateOnly? to, FrontMoneyService s, ClaimsPrincipal u) => Run(u, RefundSee, async w => Results.Ok(await s.RefundsAsync(w, view, status, from, to))));
        g.MapPost("/refunds/request", (RefundRequestInput b, FrontMoneyService s, ClaimsPrincipal u) => Run(u, BillMake, async w => Results.Ok(await s.RequestRefundAsync(w, b))));
        g.MapPost("/refunds/decide", (long id, RefundDecision b, FrontMoneyService s, ClaimsPrincipal u) => Run(u, RefundSee, async w => { await s.DecideRefundAsync(w, id, b); return Results.NoContent(); }));
        g.MapPost("/refunds/pay", (long id, RefundPayInput b, FrontMoneyService s, ClaimsPrincipal u) => Run(u, BillMake, async w => Results.Ok(await s.PayRefundAsync(w, id, b))));
        g.MapPost("/refunds/withdraw", (long id, FrontMoneyService s, ClaimsPrincipal u) => Run(u, BillMake, async w => { await s.WithdrawRefundAsync(w, id); return Results.NoContent(); }));
        g.MapGet("/refunds/rules", (FrontMoneyService s, ClaimsPrincipal u) => Run(u, RefundSee, async w => Results.Ok(await s.RulesAsync(w))));
        g.MapPost("/refunds/rules", (RefundRulesInput b, FrontMoneyService s, ClaimsPrincipal u) => Run(u, Masters, async w => { await s.SaveRulesAsync(w, b); return Results.NoContent(); }));

        g.MapGet("/prices/setup", (FrontMoneyService s, ClaimsPrincipal u) => Run(u, PriceSee, async w => Results.Ok(await s.PriceSetupAsync(w))));
        g.MapGet("/prices", (string? q, string? group, int? tariffId, FrontMoneyService s, ClaimsPrincipal u) => Run(u, PriceSee, async w => Results.Ok(await s.PriceListAsync(w, q, group, tariffId))));
        g.MapGet("/prices/stay", (int bedTypeId, int days, int? tariffId, FrontMoneyService s, ClaimsPrincipal u) => Run(u, PriceSee, async w => Results.Ok(await s.StayAsync(w, bedTypeId, days, tariffId))));
        g.MapGet("/prices/for", (int? bedTypeId, int? tariffId, string ids, FrontMoneyService s, ClaimsPrincipal u) =>
            Run(u, PriceSee, async w => Results.Ok(await s.PriceForAsync(w, bedTypeId, tariffId, ids.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => int.TryParse(x, out var i) ? i : 0).Where(i => i > 0).Take(200).ToArray()))));

        g.MapGet("/estimates", (string? q, DateOnly? from, DateOnly? to, string? kind, FrontMoneyService s, ClaimsPrincipal u) => Run(u, PriceSee, async w => Results.Ok(await s.EstimatesAsync(w, q, from, to, kind))));
        g.MapGet("/estimate", (long id, FrontMoneyService s, ClaimsPrincipal u) => Run(u, PriceSee, async w => Results.Ok(await s.EstimateAsync(w, id))));
        g.MapPost("/estimate", (long? id, EstimateInput b, FrontMoneyService s, ClaimsPrincipal u) => Run(u, EstMake, async w => Results.Ok(await s.SaveEstimateAsync(w, id, b))));
        g.MapPost("/estimate/cancel", (long id, ReasonInput b, FrontMoneyService s, ClaimsPrincipal u) => Run(u, EstMake, async w => { await s.CancelEstimateAsync(w, id, b); return Results.NoContent(); }));
    }
}
