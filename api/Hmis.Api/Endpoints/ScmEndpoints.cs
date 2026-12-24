using Hmis.Api.Auth;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Hmis.Api.Scm;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Stores and purchase (SCM), stage 1. Ids go in the query string.
///   GET  /api/scm/stores?all=1        GET /api/scm/stores/mine        POST/PUT /api/scm/stores(?id=)
///   GET  /api/scm/stores/users?storeId=                 PUT /api/scm/stores/users?storeId=   { userIds }
///   GET  /api/scm/categories?all=1    POST/PUT /api/scm/categories(?id=)
///   GET  /api/scm/manufacturers?q=    POST/PUT /api/scm/manufacturers(?id=)
///   GET  /api/scm/generics?q=&all=1  POST/PUT /api/scm/generics(?id=)
///   GET  /api/scm/item-groups?all=1  POST/PUT /api/scm/item-groups(?id=)   (up to four levels)
///   GET  /api/scm/items?q=&categoryId=&groupId=&all=1&limit=      GET /api/scm/items/one?id=     POST/PUT /api/scm/items(?id=)
///   GET  /api/scm/items/sheet?after=&limit=   items for the Excel sheet     POST /api/scm/items/import  { dryRun, firstRow, rows }
///   GET  /api/scm/vendors?q=&all=1    GET /api/scm/vendors/one?id=   POST/PUT /api/scm/vendors(?id=)
///   GET  /api/scm/po-levels           PUT /api/scm/po-levels  { levels }      GET /api/scm/roles (to choose approvers)
///   GET  /api/scm/stock?storeId=&q=&categoryId=&show=all|zero|low|near|expired
///   GET  /api/scm/stock/batches?storeId=&itemId=        GET /api/scm/stock/ledger?storeId=&itemId=&from=&to=
///   GET  /api/scm/opening?storeId=&from=&to=            GET /api/scm/opening/one?id=   POST /api/scm/opening
/// </summary>
public static class ScmEndpoints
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

    /// <summary>The administrator and SCM masters users see every store; others only the stores they are assigned to.</summary>
    private static bool AllStores(HttpContext http) => http.User.HasClaim("role", "ADMIN") || http.User.HasClaim("perm", Permissions.ScmMasters);
    private static bool Flag(string? v) => v is "1" or "true";

    public static void MapScmEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/scm");

        // ---------------- stores
        g.MapGet("/stores", (string? all, ScmService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.StoresAsync(fac, Flag(all))))).RequireAuthorization(Permissions.ScmAny);
        g.MapGet("/stores/mine", (ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.MyStoresAsync(fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmAny);
        g.MapPost("/stores", (StoreEdit body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveStoreAsync(null, body, fac, by)))).RequireAuthorization(Permissions.ScmMasters);
        g.MapPut("/stores", (int id, StoreEdit body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveStoreAsync(id, body, fac, by)))).RequireAuthorization(Permissions.ScmMasters);
        g.MapGet("/stores/users", (int storeId, ScmService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.StoreUsersAsync(storeId, fac)))).RequireAuthorization(Permissions.ScmMasters);
        g.MapPut("/stores/users", (int storeId, StoreUsersEdit body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveStoreUsersAsync(storeId, body, fac, by)))).RequireAuthorization(Permissions.ScmMasters);

        // ---------------- categories and manufacturers
        g.MapGet("/categories", (string? all, ScmService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.CategoriesAsync(Flag(all))))).RequireAuthorization(Permissions.ScmAny);
        g.MapPost("/categories", (CategoryEdit body, ScmService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveCategoryAsync(null, body, by)))).RequireAuthorization(Permissions.ScmMasters);
        g.MapPut("/categories", (int id, CategoryEdit body, ScmService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveCategoryAsync(id, body, by)))).RequireAuthorization(Permissions.ScmMasters);
        g.MapGet("/manufacturers", (string? q, string? all, ScmService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.ManufacturersAsync(q, Flag(all))))).RequireAuthorization(Permissions.ScmAny);
        g.MapPost("/manufacturers", (ManufacturerEdit body, ScmService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveManufacturerAsync(null, body, by)))).RequireAuthorization(Permissions.ScmMasters);
        g.MapPut("/manufacturers", (int id, ManufacturerEdit body, ScmService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveManufacturerAsync(id, body, by)))).RequireAuthorization(Permissions.ScmMasters);

        // ---------------- item groups
        g.MapGet("/item-groups", (string? all, ScmService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.ItemGroupsAsync(Flag(all))))).RequireAuthorization(Permissions.ScmAny);
        g.MapPost("/item-groups", (ItemGroupEdit body, ScmService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveItemGroupAsync(null, body, by)))).RequireAuthorization(Permissions.ScmMasters);
        g.MapPut("/item-groups", (int id, ItemGroupEdit body, ScmService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveItemGroupAsync(id, body, by)))).RequireAuthorization(Permissions.ScmMasters);

        // ---------------- generics (compositions)
        g.MapGet("/generics", (string? q, string? all, int? limit, ScmService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.GenericsAsync(q, Flag(all), limit ?? 200)))).RequireAuthorization(Permissions.ScmAny);
        g.MapPost("/generics", (GenericEdit body, ScmService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveGenericAsync(null, body, by)))).RequireAuthorization(Permissions.ScmMasters);
        g.MapPut("/generics", (int id, GenericEdit body, ScmService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveGenericAsync(id, body, by)))).RequireAuthorization(Permissions.ScmMasters);

        // ---------------- items
        g.MapGet("/items", (string? q, int? categoryId, int? groupId, string? all, int? limit, ScmService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.ItemsAsync(q, categoryId, Flag(all), limit ?? 200, groupId)))).RequireAuthorization(Permissions.ScmAny);
        g.MapGet("/items/one", (int id, ScmService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.ItemAsync(id, fac)))).RequireAuthorization(Permissions.ScmAny);
        g.MapPost("/items", (ItemEdit body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveItemAsync(null, body, fac, by)))).RequireAuthorization(Permissions.ScmMasters);
        g.MapPut("/items", (int id, ItemEdit body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveItemAsync(id, body, fac, by)))).RequireAuthorization(Permissions.ScmMasters);
        // the item sheet for Excel: with the items (a page at a time), and the import (up to 2000 rows a call)
        g.MapGet("/items/sheet", (int? after, int? limit, ScmService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.ItemSheetAsync(after ?? 0, limit ?? 5000)))).RequireAuthorization(Permissions.ScmAny);
        g.MapPost("/items/import", (ItemImport body, ScmService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.ImportItemsAsync(body, by)))).RequireAuthorization(Permissions.ScmMasters);

        // ---------------- vendors
        g.MapGet("/vendors", (string? q, string? all, ScmService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.VendorsAsync(q, Flag(all))))).RequireAuthorization(Permissions.ScmAny);
        g.MapGet("/vendors/one", (int id, ScmService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.VendorAsync(id)))).RequireAuthorization(Permissions.ScmAny);
        g.MapPost("/vendors", (VendorEdit body, ScmService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveVendorAsync(null, body, by)))).RequireAuthorization(Permissions.ScmMasters);
        g.MapPut("/vendors", (int id, VendorEdit body, ScmService svc, HttpContext http) =>
            Run(http, async (_, by) => Results.Ok(await svc.SaveVendorAsync(id, body, by)))).RequireAuthorization(Permissions.ScmMasters);

        // ---------------- PO approval levels
        g.MapGet("/po-levels", (ScmService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.PoLevelsAsync(fac)))).RequireAuthorization(Permissions.ScmAny);
        g.MapGet("/roles", (ScmService svc, HttpContext http) =>
            Run(http, async (_, _) => Results.Ok(await svc.RolesAsync()))).RequireAuthorization(Permissions.ScmMasters);
        g.MapPut("/po-levels", (PoLevelsEdit body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SavePoLevelsAsync(body, fac, by)))).RequireAuthorization(Permissions.ScmMasters);

        // ---------------- stock
        g.MapGet("/stock", (int? storeId, string? q, int? categoryId, string? show, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.StockAsync(storeId, q, categoryId, show, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmStockView);
        g.MapGet("/stock/batches", (int? storeId, int itemId, string? empty, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.BatchesAsync(storeId, itemId, Flag(empty), fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmAny);
        g.MapGet("/stock/ledger", (int storeId, int itemId, DateOnly? from, DateOnly? to, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.LedgerAsync(storeId, itemId, from, to, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmStockView);

        // ---------------- opening stock
        g.MapGet("/opening", (int? storeId, DateOnly? from, DateOnly? to, ScmService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.EntriesAsync(storeId, from, to, fac)))).RequireAuthorization(Permissions.ScmAny);
        g.MapGet("/opening/one", (long id, ScmService svc, HttpContext http) =>
            Run(http, async (fac, _) => Results.Ok(await svc.EntryAsync(id, fac)))).RequireAuthorization(Permissions.ScmAny);
        g.MapPost("/opening", (OpeningRequest body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveOpeningAsync(body, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmOpening);

        // ---------------- change 096: indents, issues, receipts, department returns, physical stock verification
        g.MapGet("/indent-items", (int fromStoreId, int toStoreId, string? q, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.IndentItemsAsync(fromStoreId, toStoreId, q, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmAny);
        g.MapGet("/store-batches", (int storeId, string? q, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.StoreBatchesAsync(storeId, q, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmAny);
        g.MapGet("/indents", (int storeId, string? side, string? status, DateOnly? from, DateOnly? to, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.IndentsAsync(storeId, side, status, from, to, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmAny);
        g.MapGet("/indent", (long id, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.IndentAsync(id, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmAny);
        g.MapPost("/indents", (ScmService.IndentIn body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CreateIndentAsync(body, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmIndent);
        g.MapPost("/indent/cancel", (long id, ScmService.ReasonIn body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => { await svc.CancelIndentAsync(id, body.Reason, fac, by, AllStores(http)); return Results.NoContent(); })).RequireAuthorization(Permissions.ScmIndent);
        g.MapPost("/indent/close", (long id, ScmService.ReasonIn body, ScmService svc, HttpContext http) =>
            !Has(http, Permissions.ScmIndent, Permissions.ScmIssue) ? Task.FromResult(Results.Forbid())
            : Run(http, async (fac, by) => { await svc.CloseIndentAsync(id, body.Reason, fac, by, AllStores(http)); return Results.NoContent(); })).RequireAuthorization(Permissions.ScmAny);
        g.MapPost("/indent/issue", (long id, ScmService.IssueIn body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.IssueAsync(id, body, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmIssue);
        g.MapPost("/returns", (ScmService.ReturnIn body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CreateReturnAsync(body, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmIndent);
        g.MapGet("/transfers", (int storeId, string? dir, string? status, string? kind, DateOnly? from, DateOnly? to, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.TransfersAsync(storeId, dir, status, kind, from, to, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmAny);
        g.MapGet("/transfer", (long id, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.TransferAsync(id, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmAny);
        g.MapPost("/transfer/receive", (long id, ScmService.ReceiveIn body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.ReceiveAsync(id, body, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmIssue);
        g.MapGet("/counts", (int storeId, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CountsAsync(storeId, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmAny);
        g.MapGet("/count", (long id, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CountAsync(id, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmAny);
        g.MapPost("/counts", (ScmService.CountIn body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.StartCountAsync(body, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmCount);
        g.MapPut("/count/lines", (long id, ScmService.CountLinesIn body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SaveCountLinesAsync(id, body, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmCount);
        g.MapPost("/count/post", (long id, ScmService.ReasonIn body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.PostCountAsync(id, body.Reason, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmAdjust);
        g.MapPost("/count/cancel", (long id, ScmService.ReasonIn body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => { await svc.CancelCountAsync(id, body.Reason, fac, by, AllStores(http)); return Results.NoContent(); })).RequireAuthorization(Permissions.ScmCount);
    }

    /// <summary>Change 097: purchase requests, purchase orders and approval, goods receipt, purchase returns.</summary>
    public static void MapPurchaseEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/scm").RequireAuthorization(Permissions.ScmAny);
        g.MapGet("/purchase-setup", (ScmService svc, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await svc.PurchaseSetupAsync(fac))));
        g.MapGet("/purchase-items", (int storeId, string? q, ScmService svc, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await svc.PurchaseItemsAsync(storeId, q, fac))));
        g.MapGet("/purchase-requests", (int? storeId, string? status, ScmService svc, HttpContext http) => Run(http, async (fac, by) =>
        {
            if (!Has(http, Permissions.ScmPo, Permissions.ScmPoApprove))
            {
                if (storeId is not { } sid) return Results.Problem(title: "Choose the store", statusCode: 400);
                await svc.CheckAccessAsync(sid, fac, by, AllStores(http));
            }
            return Results.Ok(await svc.PrsAsync(storeId, status, fac));
        }));
        g.MapGet("/purchase-request", (long id, ScmService svc, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await svc.PrAsync(id, fac))));
        g.MapPost("/purchase-requests", (ScmService.PrIn body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CreatePrAsync(body, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmPr);
        g.MapPost("/purchase-request/cancel", (long id, ScmService.ReasonIn body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => { await svc.EndPrAsync(id, true, body.Reason, fac, by, AllStores(http), Has(http, Permissions.ScmPo)); return Results.NoContent(); })).RequireAuthorization(Permissions.ScmPr);
        g.MapPost("/purchase-request/close", (long id, ScmService.ReasonIn body, ScmService svc, HttpContext http) =>
            !Has(http, Permissions.ScmPr, Permissions.ScmPo) ? Task.FromResult(Results.Forbid())
            : Run(http, async (fac, by) => { await svc.EndPrAsync(id, false, body.Reason, fac, by, AllStores(http), Has(http, Permissions.ScmPo)); return Results.NoContent(); }));

        g.MapGet("/purchase-orders", (string? status, int? storeId, string? q, ScmService svc, HttpContext http) => Run(http, async (fac, by) => Results.Ok(await svc.PosAsync(status, storeId, q, fac, by))));
        g.MapGet("/purchase-order", (long id, ScmService svc, HttpContext http) => Run(http, async (fac, by) => Results.Ok(await svc.PoAsync(id, fac, by))));
        g.MapPost("/purchase-orders", (ScmService.PoIn body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SavePoAsync(body, fac, by)))).RequireAuthorization(Permissions.ScmPo);
        g.MapPost("/purchase-order/submit", (long id, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.SubmitPoAsync(id, fac, by)))).RequireAuthorization(Permissions.ScmPo);
        g.MapPost("/purchase-order/decide", (long id, ScmService.DecisionIn body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.DecidePoAsync(id, body, fac, by)))).RequireAuthorization(Permissions.ScmPoApprove);
        g.MapPost("/purchase-order/cancel", (long id, ScmService.ReasonIn body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => { await svc.EndPoAsync(id, true, body.Reason, fac, by); return Results.NoContent(); })).RequireAuthorization(Permissions.ScmPo);
        g.MapPost("/purchase-order/close", (long id, ScmService.ReasonIn body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => { await svc.EndPoAsync(id, false, body.Reason, fac, by); return Results.NoContent(); })).RequireAuthorization(Permissions.ScmPo);

        g.MapGet("/grns", (int? storeId, DateOnly? from, DateOnly? to, string? q, ScmService svc, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await svc.GrnsAsync(storeId, from, to, q, fac))));
        g.MapGet("/grn", (long id, ScmService svc, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await svc.GrnOneAsync(id, fac))));
        g.MapPost("/grns", (ScmService.GrnIn body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CreateGrnAsync(body, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmGrn);
        g.MapGet("/purchase-returns", (int? storeId, ScmService svc, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await svc.PurchaseReturnsAsync(storeId, fac))));
        g.MapGet("/purchase-return", (long id, ScmService svc, HttpContext http) => Run(http, async (fac, _) => Results.Ok(await svc.PurchaseReturnAsync(id, fac))));
        g.MapPost("/purchase-returns", (ScmService.PurchaseReturnIn body, ScmService svc, HttpContext http) =>
            Run(http, async (fac, by) => Results.Ok(await svc.CreatePurchaseReturnAsync(body, fac, by, AllStores(http))))).RequireAuthorization(Permissions.ScmGrn);
    }

    private static bool Has(HttpContext http, params string[] perms) => http.User.HasClaim("role", "ADMIN") || perms.Any(p => http.User.HasClaim("perm", p));
}
