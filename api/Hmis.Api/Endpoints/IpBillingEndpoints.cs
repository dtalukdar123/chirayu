using Hmis.Api.Auth;
using Hmis.Api.Billing;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// IP billing (change 049), for the unit the user is signed in to.
///   GET  /api/ipbill/accounts?status=ADMITTED|DISCHARGED&from=&to=&q=   accounts of in-patients
///   GET  /api/ipbill/account?admissionId=                 the running account (automatic charges brought up to date first)
///   POST /api/ipbill/charges?admissionId=  { serviceId, qty, chargeDate, doctorId, rate, remarks }
///   POST /api/ipbill/charges/cancel?id=  { reason }
///   POST /api/ipbill/settings?admissionId=  { tariffId, chooseTariff, autoVisit }
///   POST /api/ipbill/packages?admissionId=  { packageId, fromDate }
///   POST /api/ipbill/packages/cancel?id=  { reason }
///   POST /api/ipbill/final?admissionId=  { discountAmount, discountReason, payerAmount, payments, refundMode, refundReference, allowDue, remarks, claimNo }
///   POST /api/ipbill/discount-request?admissionId=  { discountAmount, reason }   ·  /discount-request/withdraw?admissionId=
///   POST /api/ipbill/op-bills/move?admissionId=&billId=   an OP bill made during the stay goes onto the IP account
///   POST /api/ipbill/bills/cancel?id=  { reason }           before discharge only
///   POST /api/ipbill/discharge?admissionId=                 after the final bill
///   GET  /api/ipbill/package-master?all=  ·  POST /api/ipbill/package-master?id=   (masters.billing)
/// </summary>
public static class IpBillingEndpoints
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

    public static void MapIpBillingEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/ipbill");
        const string Write = Permissions.IpBill, Read = Permissions.IpAccountRead;

        g.MapGet("/accounts", (string? status, DateOnly? from, DateOnly? to, string? q, IpBillingService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.AccountsAsync(fac, status, from, to, q)))).RequireAuthorization(Read);
        g.MapGet("/account", (long admissionId, IpBillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.AccountAsync(admissionId, fac, by)))).RequireAuthorization(Read);
        g.MapPost("/charges", (long admissionId, IpChargeInput body, IpBillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.AddChargeAsync(admissionId, body, fac, by)))).RequireAuthorization(Write);
        g.MapPost("/charges/cancel", (long id, IpReason body, IpBillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CancelChargeAsync(id, body.Reason, fac, by)))).RequireAuthorization(Write);
        g.MapPost("/settings", (long admissionId, IpAccountSettings body, IpBillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SettingsAsync(admissionId, body, fac, by)))).RequireAuthorization(Write);
        g.MapPost("/packages", (long admissionId, IpPackageApply body, IpBillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.ApplyPackageAsync(admissionId, body, fac, by)))).RequireAuthorization(Write);
        g.MapPost("/packages/cancel", (long id, IpReason body, IpBillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CancelPackageAsync(id, body.Reason, fac, by)))).RequireAuthorization(Write);
        g.MapPost("/final", (long admissionId, IpFinalRequest body, IpBillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.FinalBillAsync(admissionId, body, fac, by)))).RequireAuthorization(Write);
        g.MapPost("/discount-request", (long admissionId, IpDiscountAsk body, IpBillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.RequestDiscountAsync(admissionId, body, fac, by)))).RequireAuthorization(Write);
        g.MapPost("/discount-request/withdraw", (long admissionId, IpBillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.WithdrawDiscountAsync(admissionId, fac, by)))).RequireAuthorization(Write);
        g.MapPost("/op-bills/move", (long admissionId, long billId, IpBillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.MoveOpBillAsync(admissionId, billId, fac, by)))).RequireAuthorization(Write);
        g.MapPost("/bills/cancel", (long id, IpReason body, IpBillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CancelBillAsync(id, body.Reason, fac, by)))).RequireAuthorization(Write);
        g.MapPost("/discharge", (long admissionId, IpBillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.DischargeAsync(admissionId, fac, by)))).RequireAuthorization(Permissions.IpAccountAny);

        g.MapGet("/package-master", (bool? all, string? type, IpBillingService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.PackageListAsync(fac, all == true, type)))).RequireAuthorization(Permissions.BillingAny);
        g.MapPost("/package-master", (int? id, PackageEdit body, IpBillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SavePackageAsync(id, body, fac, by)))).RequireAuthorization(Permissions.MastersBilling);
    }
}
