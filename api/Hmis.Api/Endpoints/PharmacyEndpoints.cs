using Hmis.Api.Auth;
using Hmis.Api.Billing;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Pharmacy: issue to in-patients (change 054). Permission phm.ipissue, for the pharmacies the user is assigned to
/// (all of them for the administrator and SCM masters users).
///   GET  /api/pharmacy/stores
///   GET  /api/pharmacy/indents?storeId=&amp;status=open|issued|cancelled|all&amp;from=&amp;to=&amp;q=
///   GET  /api/pharmacy/indent?id=
///   POST /api/pharmacy/indent/issue?id=  { lines: [{ lineId, qty, closeRest }], payments }   (cash requests are paid now)
///   POST /api/pharmacy/indent/cancel-line?id=  { reason }
///   GET  /api/pharmacy/bill?id=      a pharmacy bill, to print
/// </summary>
public static class PharmacyEndpoints
{
    private static bool AllStores(HttpContext http) => http.User.HasClaim("role", "ADMIN") || http.User.HasClaim("perm", Permissions.ScmMasters);

    private static async Task<IResult> Run(HttpContext http, Func<int, string, Task<IResult>> work)
    {
        var fac = http.User.FacilityId();
        if (fac == 0) return Results.Problem(title: "Your account has no unit. Ask IT to assign one.", statusCode: 403);
        try { return await work(fac, http.User.Username()); }
        catch (ValidationFailed v) { return Results.ValidationProblem(v.Errors, title: v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message); }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (OpdConflict x) { return Results.Problem(title: x.Message, statusCode: 409); }
    }

    public sealed record ReasonBody(string? Reason);

    public static void MapPharmacyEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/pharmacy").RequireAuthorization(Permissions.PhmIpIssue);
        g.MapGet("/stores", (IpBillingService s, HttpContext h) => Run(h, async (fac, by) => Results.Ok(await s.PharmacyStoresAsync(fac, by, AllStores(h)))));
        g.MapGet("/indents", (int storeId, string? status, DateOnly? from, DateOnly? to, string? q, IpBillingService s, HttpContext h) =>
            Run(h, async (fac, by) => Results.Ok(await s.PharmacyIndentsAsync(storeId, status, from, to, q, fac, by, AllStores(h)))));
        g.MapGet("/indent", (long id, IpBillingService s, HttpContext h) => Run(h, async (fac, by) => Results.Ok(await s.PharmacyIndentAsync(id, fac, by, AllStores(h)))));
        g.MapPost("/indent/issue", (long id, IssueRequest body, IpBillingService s, HttpContext h) => Run(h, async (fac, by) => Results.Ok(await s.IssueAsync(id, body, fac, by, AllStores(h)))));
        g.MapGet("/bill", (long id, IpBillingService s, BillingService b, HttpContext h) => Run(h, async (fac, _) =>
            await s.IsPharmacyBillAsync(id, fac) ? Results.Ok(await b.BillAsync(id)) : throw new NotFound("Pharmacy bill not found")));
        g.MapPost("/indent/cancel-line", (long id, ReasonBody body, IpBillingService s, HttpContext h) => Run(h, async (fac, by) => Results.Ok(await s.CancelIndentLineAsync(id, body.Reason, fac, by, AllStores(h)))));
        // medicines back from the wards (change 092)
        g.MapGet("/returns", (int storeId, string? status, IpBillingService s, HttpContext h) => Run(h, async (fac, by) => Results.Ok(await s.PharmacyReturnsAsync(storeId, status, fac, by, AllStores(h)))));
        g.MapGet("/return", (long id, IpBillingService s, HttpContext h) => Run(h, async (fac, by) => Results.Ok(await s.PharmacyReturnAsync(id, fac, by, AllStores(h)))));
        g.MapPost("/return/accept", (long id, ReturnDecisionIn body, IpBillingService s, HttpContext h) => Run(h, async (fac, by) => Results.Ok(await s.DecideReturnAsync(id, body, false, fac, by, AllStores(h)))));
        g.MapPost("/return/reject", (long id, ReturnDecisionIn body, IpBillingService s, HttpContext h) => Run(h, async (fac, by) => Results.Ok(await s.DecideReturnAsync(id, body, true, fac, by, AllStores(h)))));
    }
}
