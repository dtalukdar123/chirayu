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
    }
}
