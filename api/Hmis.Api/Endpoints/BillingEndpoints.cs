using Hmis.Api.Auth;
using Hmis.Api.Billing;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Service master, companies and insurers, tariffs, OP billing and discount approval. Ids go in the query string.
/// </summary>
public static class BillingEndpoints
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

    public static void MapBillingEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/billing");

        // ---------------- services
        g.MapGet("/services", (string? q, string? group, int? typeId, string? all, string? rates, int? limit, BillingService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.ServicesAsync(fac, q, group, typeId, all is "1" or "true", limit ?? 2000, rates is "1" or "true"))))
            .RequireAuthorization(Permissions.BillingAny);
        g.MapPost("/services/import", (ServiceImport body, BillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.ImportServicesAsync(body, fac, by))))
            .RequireAuthorization(Permissions.MastersBilling);

        // ---------------- service types (under a service group)
        g.MapGet("/service-types", (string? group, string? all, BillingService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.ServiceTypesAsync(group, all is "1" or "true"))))
            .RequireAuthorization(Permissions.BillingAny);
        g.MapPost("/service-types", (ServiceTypeEdit body, BillingService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveServiceTypeAsync(null, body, by))))
            .RequireAuthorization(Permissions.MastersBilling);
        g.MapPut("/service-types", (int id, ServiceTypeEdit body, BillingService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveServiceTypeAsync(id, body, by))))
            .RequireAuthorization(Permissions.MastersBilling);
        g.MapGet("/services/one", (int id, BillingService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.ServiceAsync(id, fac))))
            .RequireAuthorization(Permissions.BillingAny);
        g.MapPost("/services", (ServiceEdit body, BillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveServiceAsync(null, body, fac, by))))
            .RequireAuthorization(Permissions.MastersBilling);
        g.MapPut("/services", (int id, ServiceEdit body, BillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveServiceAsync(id, body, fac, by))))
            .RequireAuthorization(Permissions.MastersBilling);

        // ---------------- payer types ("Who pays" buttons at registration, change 034)
        g.MapGet("/payer-types", (string? all, BillingService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.PayerTypesAsync(all is "1" or "true"))))
            .RequireAuthorization(Permissions.PatientView);
        g.MapPost("/payer-types", (PayerTypeDto body, BillingService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SavePayerTypeAsync(null, body, by))))
            .RequireAuthorization(Permissions.MastersBilling);
        g.MapPut("/payer-types", (string code, PayerTypeDto body, BillingService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SavePayerTypeAsync(code, body, by))))
            .RequireAuthorization(Permissions.MastersBilling);

        // ---------------- companies and insurers
        g.MapGet("/payers", (string? all, BillingService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.PayersAsync(all is "1" or "true"))))
            .RequireAuthorization(Permissions.BillingAny);
        g.MapGet("/payers/one", (int id, BillingService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.PayerAsync(id))))
            .RequireAuthorization(Permissions.BillingAny);
        g.MapPost("/payers", (Organisation body, BillingService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SavePayerAsync(null, body, by))))
            .RequireAuthorization(Permissions.MastersBilling);
        g.MapPut("/payers", (int id, Organisation body, BillingService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SavePayerAsync(id, body, by))))
            .RequireAuthorization(Permissions.MastersBilling);

        // ---------------- tariffs
        g.MapGet("/tariffs", (string? all, BillingService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.TariffsAsync(fac, all is "1" or "true"))))
            .RequireAuthorization(Permissions.BillingAny);
        g.MapGet("/tariffs/one", (int id, BillingService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.TariffAsync(id, fac))))
            .RequireAuthorization(Permissions.BillingAny);
        g.MapPost("/tariffs", (TariffEdit body, BillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveTariffAsync(null, body, fac, by))))
            .RequireAuthorization(Permissions.MastersBilling);
        g.MapPut("/tariffs", (int id, TariffEdit body, BillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveTariffAsync(id, body, fac, by))))
            .RequireAuthorization(Permissions.MastersBilling);
        g.MapPut("/tariffs/items", (int id, List<TariffItemEdit>? body, BillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveTariffItemsAsync(id, body, fac, by))))
            .RequireAuthorization(Permissions.MastersBilling);

        // ---------------- billing
        g.MapGet("/orders-to-bill", (DateOnly? from, DateOnly? to, string? q, BillingService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.OrdersToBillAsync(fac, from, to, q))))
            .RequireAuthorization(Permissions.BillCreate);
        g.MapGet("/context", (string uhid, BillingService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.ContextAsync(uhid, fac))))
            .RequireAuthorization(Permissions.BillCreate);
        g.MapPost("/quote", (QuoteRequest body, BillingService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.QuoteAsync(body, fac))))
            .RequireAuthorization(Permissions.BillCreate);
        g.MapGet("/my-discount-limit", (BillingService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(new { maxPercent = http.User.HasClaim("role", "ADMIN") ? 100m : await svc.DiscountLimitAsync(by) })))
            .RequireAuthorization(Permissions.BillCreate);
        g.MapPost("/bills", (BillRequest body, BillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CreateBillAsync(body, fac, by))))
            .RequireAuthorization(Permissions.BillCreate);
        g.MapGet("/bills", (DateOnly? from, DateOnly? to, string? q, string? status, string? due, BillingService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.BillsAsync(fac, from, to, q, status, due is "1" or "true"))))
            .RequireAuthorization(Permissions.BillingAny);
        g.MapGet("/bills/one", (long id, BillingService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.BillAsync(id))))
            .RequireAuthorization(Permissions.BillingAny);
        g.MapPost("/bills/collect", (long id, CollectRequest body, BillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CollectAsync(id, body, fac, by))))
            .RequireAuthorization(Permissions.BillCreate);
        g.MapPut("/bills/cancel", (long id, ReasonRequest body, BillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CancelBillAsync(id, body.Reason, fac, by))))
            .RequireAuthorization(Permissions.BillCancel);
        g.MapGet("/collections", (DateOnly? from, DateOnly? to, BillingService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.CollectionsAsync(fac, from, to))))
            .RequireAuthorization(Permissions.BillingAny);

        // ---------------- discount approval
        g.MapPost("/discount-requests", (DiscountRequestInput body, BillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.RequestDiscountAsync(body, fac, by))))
            .RequireAuthorization(Permissions.BillCreate);
        g.MapGet("/discount-requests", (string? status, string? mine, BillingService svc, HttpContext http) =>
            Run(http, async (fac, by) =>
            {
                var approver = http.User.HasClaim("role", "ADMIN") || http.User.HasClaim("perm", Permissions.BillDiscountApprove);
                // Billing staff see only their own requests; approvers see everyone's.
                var who = mine is "1" or "true" || !approver ? by : null;
                return Results.Ok(await svc.DiscountRequestsAsync(fac, status, who));
            }))
            .RequireAuthorization(Permissions.BillingAny);
        g.MapGet("/discount-requests/one", (long id, BillingService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.DiscountRequestAsync(id, fac))))
            .RequireAuthorization(Permissions.BillingAny);
        g.MapPut("/discount-requests/decide", (long id, DiscountDecision body, BillingService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.DecideAsync(id, body, fac, by))))
            .RequireAuthorization(Permissions.BillDiscountApprove);
        g.MapPut("/discount-requests/withdraw", (long id, BillingService svc, HttpContext http) =>
            Run(http, async (_, by) => { await svc.WithdrawAsync(id, by); return Results.NoContent(); }))
            .RequireAuthorization(Permissions.BillCreate);
    }
}
