using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Scm;

/// <summary>
/// Stores and purchase (SCM), stage 1: stores, item categories, manufacturers, the item master, vendors,
/// PO approval levels, opening stock and stock enquiry (by store, batch and expiry, with the stock ledger).
/// Stock is kept in the item's issue unit; rates on screens are per purchase pack and stored per issue unit.
/// </summary>
public sealed partial class ScmService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] StoreTypes = { "MAIN", "PHARMACY", "SUB", "DEPT" };
    private static readonly string[] ItemTypes = { "DRUG", "CONSUMABLE", "IMPLANT", "REAGENT", "GENERAL" };
    private readonly Db _db;
    private readonly int _utcOffsetMinutes;

    public ScmService(Db db, IConfiguration cfg)
    {
        _db = db;
        _utcOffsetMinutes = cfg.GetValue("Hospital:UtcOffsetMinutes", 330);
    }

    private DateTime LocalNow => DateTime.UtcNow.AddMinutes(_utcOffsetMinutes);
    private DateOnly Today => DateOnly.FromDateTime(LocalNow);
    private string FinancialYear { get { var n = LocalNow; var s = n.Month >= 4 ? n.Year : n.Year - 1; return $"{s % 100:D2}-{(s + 1) % 100:D2}"; } }

    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static ValidationFailed Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = new[] { message } });

    private static Task Audit(SqlConnection c, IDbTransaction? tx, string entity, string key, string action, object? oldValues, object? newValues, string by, string? reason = null) =>
        c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, Reason, OldValues, NewValues, ChangedBy)
                         VALUES (@entity, @key, @action, @reason, @oldJson, @newJson, @by)",
            new
            {
                entity, key, action, reason, by,
                oldJson = oldValues is null ? null : JsonSerializer.Serialize(oldValues, Json),
                newJson = newValues is null ? null : JsonSerializer.Serialize(newValues, Json)
            }, tx);

    private static async Task<int> NextNumber(SqlConnection c, IDbTransaction tx, int facilityId, string kind, string period)
    {
        var p = new DynamicParameters();
        p.Add("@FacilityId", facilityId);
        p.Add("@Kind", kind);
        p.Add("@Period", period);
        p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
        await c.ExecuteAsync("bill.usp_NextNumber", p, tx, commandType: CommandType.StoredProcedure);
        return p.Get<int>("@Number");
    }

    /// <summary>Next code like ITM000001 from the highest one in the table (rows locked until the transaction ends).</summary>
    private static async Task<string> NextCode(SqlConnection c, IDbTransaction tx, string table, string prefix, int digits)
    {
        var n = await c.ExecuteScalarAsync<int>($"SELECT ISNULL(MAX(CAST(SUBSTRING(Code, {prefix.Length + 1}, 12) AS int)), 0) FROM {table} WITH (UPDLOCK, HOLDLOCK) WHERE Code LIKE '{prefix}[0-9]%'", transaction: tx);
        return prefix + (n + 1).ToString().PadLeft(digits, '0');
    }

    private static Task<bool> LookupOk(SqlConnection c, IDbTransaction? tx, string type, string code) =>
        c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM core.LookupValue WHERE TypeCode = @type AND Code = @code AND IsActive = 1", new { type, code }, tx);

    // ================================================================== store access

    /// <summary>The stores this user may work in: all of them for the administrator and SCM masters users, otherwise the ones assigned in the store master.</summary>
    public async Task<List<StoreDto>> MyStoresAsync(int facilityId, string username, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<StoreDto>(StoreSql + @" WHERE s.FacilityId = @facilityId AND s.IsActive = 1
               AND (@allStores = 1 OR EXISTS (SELECT 1 FROM scm.UserStore us JOIN sec.AppUser u ON u.UserId = us.UserId WHERE us.StoreId = s.StoreId AND u.Username = @username))
             ORDER BY CASE s.StoreType WHEN 'MAIN' THEN 0 WHEN 'PHARMACY' THEN 1 WHEN 'SUB' THEN 2 ELSE 3 END, s.Name", new { facilityId, username, allStores })).ToList();
    }

    private static async Task CheckStoreAccess(SqlConnection c, IDbTransaction? tx, int storeId, int facilityId, string username, bool allStores)
    {
        var fac = await c.ExecuteScalarAsync<int?>("SELECT FacilityId FROM scm.Store WHERE StoreId = @storeId AND IsActive = 1", new { storeId }, tx);
        if (fac is null || fac != facilityId) throw new NotFound("Store not found");
        if (allStores) return;
        if (!await c.ExecuteScalarAsync<bool>(@"SELECT CAST(COUNT(*) AS bit) FROM scm.UserStore us JOIN sec.AppUser u ON u.UserId = us.UserId
                WHERE us.StoreId = @storeId AND u.Username = @username", new { storeId, username }, tx))
            throw new OpdConflict("You are not assigned to this store. Ask the administrator to add you in the store master.");
    }

    // ================================================================== stores

    private const string StoreSql = @"SELECT s.StoreId AS Id, s.Code, s.Name, s.StoreType, s.DepartmentId, d.Name AS DepartmentName, s.IndentToStoreId, t.Name AS IndentToStoreName,
        s.CanReceivePurchase, s.IsSaleCounter, s.Location, s.IsActive AS Active, (SELECT COUNT(*) FROM scm.UserStore us WHERE us.StoreId = s.StoreId) AS UserCount
        FROM scm.Store s LEFT JOIN core.Department d ON d.DepartmentId = s.DepartmentId LEFT JOIN scm.Store t ON t.StoreId = s.IndentToStoreId";

    public async Task<List<StoreDto>> StoresAsync(int facilityId, bool includeInactive)
    {
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<StoreDto>(StoreSql + @" WHERE s.FacilityId = @facilityId AND (@all = 1 OR s.IsActive = 1)
             ORDER BY CASE s.StoreType WHEN 'MAIN' THEN 0 WHEN 'PHARMACY' THEN 1 WHEN 'SUB' THEN 2 ELSE 3 END, s.Name", new { facilityId, all = includeInactive })).ToList();
    }

    public async Task<StoreDto> SaveStoreAsync(int? id, StoreEdit b, int facilityId, string by)
    {
        var name = Clean(b.Name, 100);
        var type = (Clean(b.StoreType, 10) ?? "").ToUpperInvariant();
        var err = new Dictionary<string, string[]>();
        if (name is null) err["name"] = new[] { "Enter the store name" };
        if (!StoreTypes.Contains(type)) err["storeType"] = new[] { "Choose the kind of store" };
        if (type == "DEPT" && b.DepartmentId is null) err["departmentId"] = new[] { "Choose the department this store belongs to" };
        if (id is not null && b.IndentToStoreId == id) err["indentToStoreId"] = new[] { "A store cannot indent from itself" };
        if (err.Count > 0) throw new ValidationFailed(err);
        await using var c = await _db.OpenAsync();
        if (b.DepartmentId is { } dep && await c.ExecuteScalarAsync<int?>("SELECT FacilityId FROM core.Department WHERE DepartmentId = @dep AND IsActive = 1", new { dep }) != facilityId)
            throw Invalid("departmentId", "Choose the department from the list");
        if (b.IndentToStoreId is { } to && await c.ExecuteScalarAsync<int?>("SELECT FacilityId FROM scm.Store WHERE StoreId = @to AND IsActive = 1", new { to }) != facilityId)
            throw Invalid("indentToStoreId", "Choose the supplying store from the list");
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM scm.Store WHERE FacilityId = @facilityId AND Name = @name AND (@id IS NULL OR StoreId <> @id)", new { facilityId, name, id }))
            throw Invalid("name", $"There is already a store called '{name}'");
        var v = new
        {
            name, type, dep = b.DepartmentId, to = b.IndentToStoreId, grn = b.CanReceivePurchase ?? type == "MAIN", sale = b.IsSaleCounter ?? type == "PHARMACY",
            loc = Clean(b.Location, 100), active = b.Active ?? true, by, id, facilityId
        };
        await using var tx = await c.BeginTransactionAsync();
        if (id is null)
        {
            var code = await NextCode(c, tx, "scm.Store", "ST", 3);
            id = await c.ExecuteScalarAsync<int>(@"INSERT scm.Store (FacilityId, Code, Name, StoreType, DepartmentId, IndentToStoreId, CanReceivePurchase, IsSaleCounter, Location, IsActive, CreatedBy)
                OUTPUT INSERTED.StoreId VALUES (@facilityId, @code, @name, @type, @dep, @to, @grn, @sale, @loc, @active, @by)",
                new { v.facilityId, code, v.name, v.type, v.dep, v.to, v.grn, v.sale, v.loc, v.active, by }, tx);
            await Audit(c, tx, "Store", code, "C", null, v, by);
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<StoreDto>(StoreSql + " WHERE s.StoreId = @id AND s.FacilityId = @facilityId", new { id, facilityId }, tx) ?? throw new NotFound("Store not found");
            if (!v.active && await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM scm.StockBatch WHERE StoreId = @id AND Qty > 0", new { id }, tx))
                throw new OpdConflict("This store still has stock. Move or adjust the stock before marking it inactive.");
            await c.ExecuteAsync(@"UPDATE scm.Store SET Name = @name, StoreType = @type, DepartmentId = @dep, IndentToStoreId = @to, CanReceivePurchase = @grn,
                IsSaleCounter = @sale, Location = @loc, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE StoreId = @id", v, tx);
            await Audit(c, tx, "Store", old.Code, "U", old, v, by);
        }
        await tx.CommitAsync();
        return await c.QuerySingleAsync<StoreDto>(StoreSql + " WHERE s.StoreId = @id", new { id });
    }

    public async Task<List<StoreUserDto>> StoreUsersAsync(int storeId, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int?>("SELECT FacilityId FROM scm.Store WHERE StoreId = @storeId", new { storeId }) != facilityId) throw new NotFound("Store not found");
        return (await c.QueryAsync<StoreUserDto>(@"SELECT u.UserId, u.Username, u.DisplayName, u.IsActive AS Active,
                CAST(CASE WHEN us.UserId IS NULL THEN 0 ELSE 1 END AS bit) AS Assigned
              FROM sec.AppUser u
              LEFT JOIN scm.UserStore us ON us.UserId = u.UserId AND us.StoreId = @storeId
             WHERE EXISTS (SELECT 1 FROM sec.UserFacility uf WHERE uf.UserId = u.UserId AND uf.FacilityId = @facilityId) OR us.UserId IS NOT NULL
             ORDER BY CASE WHEN us.UserId IS NULL THEN 1 ELSE 0 END, u.DisplayName", new { storeId, facilityId })).ToList();
    }

    public async Task<List<StoreUserDto>> SaveStoreUsersAsync(int storeId, StoreUsersEdit b, int facilityId, string by)
    {
        var ids = (b.UserIds ?? new()).Distinct().ToArray();
        await using var c = await _db.OpenAsync();
        var code = await c.ExecuteScalarAsync<string?>("SELECT Code FROM scm.Store WHERE StoreId = @storeId AND FacilityId = @facilityId", new { storeId, facilityId }) ?? throw new NotFound("Store not found");
        await using var tx = await c.BeginTransactionAsync();
        var old = (await c.QueryAsync<int>("SELECT UserId FROM scm.UserStore WHERE StoreId = @storeId", new { storeId }, tx)).ToArray();
        if (ids.Length > 0 && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sec.AppUser WHERE UserId IN @ids", new { ids }, tx) != ids.Length)
            throw Invalid("userIds", "One of the users is not in the list any more");
        await c.ExecuteAsync("DELETE scm.UserStore WHERE StoreId = @storeId", new { storeId }, tx);
        if (ids.Length > 0) await c.ExecuteAsync("INSERT scm.UserStore (UserId, StoreId) VALUES (@u, @storeId)", ids.Select(u => new { u, storeId }), tx);
        await Audit(c, tx, "StoreUsers", code, "U", new { users = old }, new { users = ids }, by);
        await tx.CommitAsync();
        return await StoreUsersAsync(storeId, facilityId);
    }

    // ================================================================== categories

    private const string CategorySql = @"SELECT k.CategoryId AS Id, k.Code, k.Name, k.ItemType, k.BatchControl, k.ExpiryControl, k.GstPercent, k.IsActive AS Active,
        (SELECT COUNT(*) FROM scm.Item i WHERE i.CategoryId = k.CategoryId) AS ItemCount FROM scm.ItemCategory k";

    public async Task<List<CategoryDto>> CategoriesAsync(bool includeInactive)
    {
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<CategoryDto>(CategorySql + " WHERE (@all = 1 OR k.IsActive = 1) ORDER BY k.Name", new { all = includeInactive })).ToList();
    }

    public async Task<CategoryDto> SaveCategoryAsync(int? id, CategoryEdit b, string by)
    {
        var name = Clean(b.Name, 100);
        var type = (Clean(b.ItemType, 12) ?? "").ToUpperInvariant();
        var err = new Dictionary<string, string[]>();
        if (name is null) err["name"] = new[] { "Enter the category name" };
        if (!ItemTypes.Contains(type)) err["itemType"] = new[] { "Choose the kind of items" };
        if (b.GstPercent is { } g && (g < 0 || g > 40)) err["gstPercent"] = new[] { "GST must be 0 to 40%" };
        if (err.Count > 0) throw new ValidationFailed(err);
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM scm.ItemCategory WHERE Name = @name AND (@id IS NULL OR CategoryId <> @id)", new { name, id }))
            throw Invalid("name", $"There is already a category called '{name}'");
        var v = new { name, type, batch = b.BatchControl ?? true, expiry = b.ExpiryControl ?? true, gst = b.GstPercent, active = b.Active ?? true, by, id };
        await using var tx = await c.BeginTransactionAsync();
        if (id is null)
        {
            var code = await NextCode(c, tx, "scm.ItemCategory", "CAT", 2);
            id = await c.ExecuteScalarAsync<int>(@"INSERT scm.ItemCategory (Code, Name, ItemType, BatchControl, ExpiryControl, GstPercent, IsActive, CreatedBy)
                OUTPUT INSERTED.CategoryId VALUES (@code, @name, @type, @batch, @expiry, @gst, @active, @by)", new { code, v.name, v.type, v.batch, v.expiry, v.gst, v.active, by }, tx);
            await Audit(c, tx, "ItemCategory", code, "C", null, v, by);
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<CategoryDto>(CategorySql + " WHERE k.CategoryId = @id", new { id }, tx) ?? throw new NotFound("Category not found");
            await c.ExecuteAsync(@"UPDATE scm.ItemCategory SET Name = @name, ItemType = @type, BatchControl = @batch, ExpiryControl = @expiry, GstPercent = @gst, IsActive = @active,
                UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE CategoryId = @id", v, tx);
            await Audit(c, tx, "ItemCategory", old.Code, "U", old, v, by);
        }
        await tx.CommitAsync();
        return await c.QuerySingleAsync<CategoryDto>(CategorySql + " WHERE k.CategoryId = @id", new { id });
    }

    // ================================================================== manufacturers

    private const string MfrSql = @"SELECT m.ManufacturerId AS Id, m.Code, m.Name, m.IsActive AS Active,
        (SELECT COUNT(*) FROM scm.Item i WHERE i.ManufacturerId = m.ManufacturerId) AS ItemCount FROM scm.Manufacturer m";

    public async Task<List<ManufacturerDto>> ManufacturersAsync(string? q, bool includeInactive)
    {
        var t = Clean(q, 60) ?? "";
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<ManufacturerDto>(MfrSql.Replace("SELECT ", "SELECT TOP 500 ") + @" WHERE (@all = 1 OR m.IsActive = 1) AND (@t = '' OR m.Name LIKE @any)
             ORDER BY CASE WHEN m.Name LIKE @start THEN 0 ELSE 1 END, m.Name", new { all = includeInactive, t, any = "%" + t + "%", start = t + "%" })).ToList();
    }

    public async Task<ManufacturerDto> SaveManufacturerAsync(int? id, ManufacturerEdit b, string by)
    {
        var name = Clean(b.Name, 150) ?? throw Invalid("name", "Enter the manufacturer name");
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var mid = await SaveManufacturer(c, tx, id, name, b.Active ?? true, by);
        await tx.CommitAsync();
        return await c.QuerySingleAsync<ManufacturerDto>(MfrSql + " WHERE m.ManufacturerId = @mid", new { mid });
    }

    private static async Task<int> SaveManufacturer(SqlConnection c, IDbTransaction tx, int? id, string name, bool active, string by)
    {
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM scm.Manufacturer WHERE Name = @name AND (@id IS NULL OR ManufacturerId <> @id)", new { name, id }, tx))
            throw Invalid("name", $"There is already a manufacturer called '{name}'");
        if (id is null)
        {
            var code = await NextCode(c, tx, "scm.Manufacturer", "MFR", 4);
            var nid = await c.ExecuteScalarAsync<int>("INSERT scm.Manufacturer (Code, Name, IsActive, CreatedBy) OUTPUT INSERTED.ManufacturerId VALUES (@code, @name, @active, @by)", new { code, name, active, by }, tx);
            await Audit(c, tx, "Manufacturer", code, "C", null, new { name, active }, by);
            return nid;
        }
        var old = await c.QuerySingleOrDefaultAsync<ManufacturerDto>(MfrSql + " WHERE m.ManufacturerId = @id", new { id }, tx) ?? throw new NotFound("Manufacturer not found");
        await c.ExecuteAsync("UPDATE scm.Manufacturer SET Name = @name, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ManufacturerId = @id", new { name, active, by, id }, tx);
        await Audit(c, tx, "Manufacturer", old.Code, "U", old, new { name, active }, by);
        return id.Value;
    }

    // ================================================================== items

    /// <summary>The yes / no properties of an item, kept in scm.Item.Flags (comma separated).</summary>
    public static readonly string[] Flags =
    {
        "LOOSE_SALE", "DECIMAL_QTY", "CONSIGNMENT", "INFUSION", "RATE_CONTRACT", "RESTRICTED_ABX", "LASA", "HIGH_ALERT", "FORMULARY",
        "EMERGENCY", "ASSET", "DIET", "BLOOD_BANK", "CSSD", "REUSABLE", "DISPOSABLE", "AUTO_CONSUME"
    };
    private static readonly string[] ItemStatuses = { "ACTIVE", "NO_PURCHASE", "QUARANTINE", "INACTIVE" };

    private const string ItemSql = @"SELECT i.ItemId AS Id, i.Code, i.Name, i.GenericName, i.CategoryId, k.Name AS CategoryName, k.ItemType, i.ManufacturerId, m.Name AS ManufacturerName,
        i.DrugId, d.Name AS DrugName, i.HsnCode, i.GstPercent, i.PurchaseUom, i.PackSize, i.IssueUom, i.BatchControl, i.ExpiryControl, i.ScheduleCode, i.IsColdChain, i.IsSaleable,
        i.ReorderLevel, i.MinLevel, i.MaxLevel, i.Remarks, i.IsActive AS Active,
        ISNULL((SELECT SUM(b.Qty) FROM scm.StockBatch b WHERE b.ItemId = i.ItemId), 0) AS StockQty,
        i.GenericId, i.FormCode, i.ManualCode, i.Strength, i.RouteCode, i.ItemStatus, i.BrandType, i.SalePriceBasis, i.MarginPercent, i.OpDiscountPercent, i.IpDiscountPercent,
        i.StorageType, i.OrderMultiple, CAST(i.MinShelfLifeDays AS int) AS MinShelfLifeDays, CAST(i.SaleBlockDays AS int) AS SaleBlockDays, i.IsReturnable, i.BillHeadCode, i.GlCode,
        i.IsDpco, i.DpcoCeilingPrice, i.DpcoNotificationNo, i.DpcoNotificationDate, i.AbcClass, i.VedClass, i.RiskLevel, i.AwareCategory, i.Flags,
        i.ItemGroupId, scm.fnItemGroupPath(i.ItemGroupId) AS ItemGroupPath
        FROM scm.Item i JOIN scm.ItemCategory k ON k.CategoryId = i.CategoryId
        LEFT JOIN scm.Manufacturer m ON m.ManufacturerId = i.ManufacturerId LEFT JOIN emr.Drug d ON d.DrugId = i.DrugId";

    public async Task<List<ItemDto>> ItemsAsync(string? q, int? categoryId, bool includeInactive, int limit, int? groupId = null)
    {
        await using var c = await _db.OpenAsync();
        var ids = await ItemFinder.FindAsync(c, Clean(q, 60), limit,
            "(@all = 1 OR i.IsActive = 1) AND (@categoryId IS NULL OR i.CategoryId = @categoryId)", new { all = includeInactive, categoryId }, groupId);
        return await ItemsByIdsAsync(c, ids);
    }

    /// <summary>Full item rows for these ids, in the same order.</summary>
    private static async Task<List<ItemDto>> ItemsByIdsAsync(SqlConnection c, List<int> ids)
    {
        if (ids.Count == 0) return new();
        return (await c.QueryAsync<ItemDto>(ItemSql.Replace("FROM scm.Item i ", "FROM OPENJSON(@ids) j JOIN scm.Item i ON i.ItemId = CAST(j.[value] AS int) ") +
            " ORDER BY CAST(j.[key] AS int)", new { ids = JsonSerializer.Serialize(ids) })).ToList();
    }

    public async Task<ItemDto> ItemAsync(int id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await LoadItem(c, null, id, facilityId);
    }

    private static async Task<ItemDto> LoadItem(SqlConnection c, IDbTransaction? tx, int id, int facilityId)
    {
        var it = await c.QuerySingleOrDefaultAsync<ItemDto>(ItemSql + " WHERE i.ItemId = @id", new { id }, tx) ?? throw new NotFound("Item not found");
        it.StoreLevels = (await c.QueryAsync<ItemStoreLevelDto>(@"SELECT s.StoreId, s.Name AS StoreName, l.ReorderLevel, l.MinLevel, l.MaxLevel, l.RackNo, l.SafetyStock,
                ISNULL((SELECT SUM(b.Qty) FROM scm.StockBatch b WHERE b.StoreId = s.StoreId AND b.ItemId = @id), 0) AS StockQty
              FROM scm.Store s LEFT JOIN scm.ItemStoreLevel l ON l.StoreId = s.StoreId AND l.ItemId = @id
             WHERE s.FacilityId = @facilityId AND (s.IsActive = 1 OR l.StoreId IS NOT NULL)
             ORDER BY CASE s.StoreType WHEN 'MAIN' THEN 0 WHEN 'PHARMACY' THEN 1 WHEN 'SUB' THEN 2 ELSE 3 END, s.Name", new { id, facilityId }, tx)).ToList();
        return it;
    }

    private static string? OneOf(string? v, string[] allowed, Dictionary<string, string[]> err, string field, string message)
    {
        var x = Clean(v, 20)?.ToUpperInvariant();
        if (x is not null && !allowed.Contains(x)) err[field] = new[] { message };
        return x;
    }

    public async Task<ItemDto> SaveItemAsync(int? id, ItemEdit b, int facilityId, string by)
    {
        var name = Clean(b.Name, 200);
        var pu = Clean(b.PurchaseUom, 20)?.ToUpperInvariant();
        var iu = Clean(b.IssueUom, 20)?.ToUpperInvariant();
        var sch = Clean(b.ScheduleCode, 20)?.ToUpperInvariant();
        var hsn = Clean(b.HsnCode, 10);
        var pack = b.PackSize ?? 1;
        var err = new Dictionary<string, string[]>();
        if (name is null) err["name"] = new[] { "Enter the item name" };
        if (b.CategoryId is null) err["categoryId"] = new[] { "Choose the category" };
        if (b.ItemGroupId is null) err["itemGroupId"] = new[] { "Choose the item group" };
        if (pu is null) err["purchaseUom"] = new[] { "Choose how it is bought" };
        if (iu is null) err["issueUom"] = new[] { "Choose how it is issued" };
        if (pack < 1 || pack > 100000) err["packSize"] = new[] { "Pack size must be 1 to 100000" };
        if (pu is not null && iu is not null && pu == iu && pack != 1) err["packSize"] = new[] { "When it is bought and issued in the same unit, the pack size is 1" };
        if (hsn is not null && !Regex.IsMatch(hsn, @"^\d{4}(\d{2}){0,2}$")) err["hsnCode"] = new[] { "HSN code is 4, 6 or 8 digits" };
        if (b.GstPercent is not { } g || g < 0 || g > 40) err["gstPercent"] = new[] { "Choose the GST rate" };
        foreach (var (lv, f) in new[] { (b.ReorderLevel, "reorderLevel"), (b.MinLevel, "minLevel"), (b.MaxLevel, "maxLevel") })
            if (lv is < 0) err[f] = new[] { "Cannot be below 0" };
        if (b.MinLevel is { } mn && b.MaxLevel is { } mx && mx < mn) err["maxLevel"] = new[] { "Maximum is below the minimum" };
        var status = OneOf(b.ItemStatus, ItemStatuses, err, "itemStatus", "Choose the status") ?? (b.Active == false ? "INACTIVE" : "ACTIVE");
        var brand = OneOf(b.BrandType, new[] { "BRAND", "GENERIC", "MONOPOLY" }, err, "brandType", "Choose brand, generic or monopoly");
        var basis = OneOf(b.SalePriceBasis, new[] { "MRP", "MARGIN" }, err, "salePriceBasis", "Choose how the sale price is worked out") ?? "MRP";
        var storage = OneOf(b.StorageType, new[] { "NORMAL", "COLD", "WARM" }, err, "storageType", "Choose the storage") ?? (b.IsColdChain == true ? "COLD" : "NORMAL");
        var abc = OneOf(b.AbcClass, new[] { "A", "B", "C" }, err, "abcClass", "ABC class is A, B or C");
        var ved = OneOf(b.VedClass, new[] { "V", "E", "D" }, err, "vedClass", "VED class is vital, essential or desirable");
        var risk = OneOf(b.RiskLevel, new[] { "HIGH", "MEDIUM", "LOW" }, err, "riskLevel", "Choose the risk");
        var aware = OneOf(b.AwareCategory, new[] { "ACCESS", "WATCH", "RESERVE" }, err, "awareCategory", "Choose the AWaRe group");
        if (basis == "MARGIN" && b.MarginPercent is null) err["marginPercent"] = new[] { "Enter the margin on cost for the sale price" };
        if (b.MarginPercent is < 0 or > 1000) err["marginPercent"] = new[] { "Margin must be 0 to 1000%" };
        if (b.OpDiscountPercent is < 0 or > 100) err["opDiscountPercent"] = new[] { "Discount must be 0 to 100%" };
        if (b.IpDiscountPercent is < 0 or > 100) err["ipDiscountPercent"] = new[] { "Discount must be 0 to 100%" };
        if (b.OrderMultiple is < 1 or > 100000) err["orderMultiple"] = new[] { "Order multiple must be 1 or more packs" };
        if (b.MinShelfLifeDays is < 0 or > 3650) err["minShelfLifeDays"] = new[] { "Days must be 0 to 3650" };
        if (b.SaleBlockDays is < 0 or > 3650) err["saleBlockDays"] = new[] { "Days must be 0 to 3650" };
        if (b.DpcoCeilingPrice is < 0) err["dpcoCeilingPrice"] = new[] { "Cannot be below 0" };
        if (b.IsDpco == true && b.DpcoCeilingPrice is null) err["dpcoCeilingPrice"] = new[] { "Enter the DPCO ceiling price" };
        var flags = (b.Flags ?? new()).Select(x => (x ?? "").Trim().ToUpperInvariant()).Where(x => x.Length > 0).Distinct().ToList();
        if (flags.Any(x => !Flags.Contains(x))) err["flags"] = new[] { "One of the ticks is not known" };
        if (err.Count > 0) throw new ValidationFailed(err);
        var active = status != "INACTIVE";

        await using var c = await _db.OpenAsync();
        if (!await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM scm.ItemCategory WHERE CategoryId = @cat AND IsActive = 1", new { cat = b.CategoryId }))
            throw Invalid("categoryId", "Choose the category from the list");
        if (!await LookupOk(c, null, "ITEM_UOM", pu!)) throw Invalid("purchaseUom", "Choose the purchase unit from the list");
        if (!await LookupOk(c, null, "ITEM_UOM", iu!)) throw Invalid("issueUom", "Choose the issue unit from the list");
        if (sch is not null && !await LookupOk(c, null, "DRUG_SCHEDULE", sch)) throw Invalid("scheduleCode", "Choose the schedule from the list");
        if (!await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM scm.ItemGroup WHERE GroupId = @gid AND IsActive = 1", new { gid = b.ItemGroupId }))
            throw Invalid("itemGroupId", "Choose the item group from the list");
        var form = Clean(b.FormCode, 20)?.ToUpperInvariant();
        if (form is not null && !await LookupOk(c, null, "ITEM_FORM", form)) throw Invalid("formCode", "Choose the form from the list");
        var route = Clean(b.RouteCode, 20)?.ToUpperInvariant();
        if (route is not null && !await LookupOk(c, null, "MED_ROUTE", route)) throw Invalid("routeCode", "Choose the route from the list");
        var head = Clean(b.BillHeadCode, 20)?.ToUpperInvariant();
        if (head is not null && !await LookupOk(c, null, "BILL_HEAD", head)) throw Invalid("billHeadCode", "Choose the billing head from the list");
        if (b.DrugId is { } did && !await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM emr.Drug WHERE DrugId = @did", new { did }))
            throw Invalid("drugId", "Choose the prescription drug from the list");
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM scm.Item WHERE Name = @name AND (@id IS NULL OR ItemId <> @id)", new { name, id }))
            throw Invalid("name", $"'{name}' is already in the item master");
        var manual = Clean(b.ManualCode, 30);
        if (manual is not null && await c.ExecuteScalarAsync<string?>("SELECT TOP 1 Name FROM scm.Item WHERE ManualCode = @manual AND (@id IS NULL OR ItemId <> @id)", new { manual, id }) is { } other)
            throw Invalid("manualCode", $"Old code {manual} is already used by {other}");
        var levels = (b.StoreLevels ?? new()).Where(x => x.ReorderLevel is not null || x.MinLevel is not null || x.MaxLevel is not null || x.SafetyStock is not null || Clean(x.RackNo, 30) is not null).ToList();
        if (levels.Select(x => x.StoreId).Distinct().Count() != levels.Count) throw Invalid("storeLevels", "A store is listed twice");
        if (levels.Any(x => x.ReorderLevel < 0 || x.MinLevel < 0 || x.MaxLevel < 0 || x.SafetyStock < 0 || (x.MinLevel is { } a && x.MaxLevel is { } z && z < a)))
            throw Invalid("storeLevels", "Check the store levels: none below 0 and the maximum not below the minimum");
        if (levels.Count > 0)
        {
            var sids = levels.Select(x => x.StoreId).ToArray();
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM scm.Store WHERE StoreId IN @sids AND FacilityId = @facilityId", new { sids, facilityId }) != sids.Length)
                throw Invalid("storeLevels", "One of the stores is not in the list any more");
        }

        await using var tx = await c.BeginTransactionAsync();
        int? mfr = b.ManufacturerId;
        var mname = Clean(b.ManufacturerName, 150);
        if (mfr is null && mname is not null)
            mfr = await c.ExecuteScalarAsync<int?>("SELECT ManufacturerId FROM scm.Manufacturer WHERE Name = @mname", new { mname }, tx) ?? await SaveManufacturer(c, tx, null, mname, true, by);
        else if (mfr is { } m && !await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM scm.Manufacturer WHERE ManufacturerId = @m", new { m }, tx))
            throw Invalid("manufacturerId", "Choose the manufacturer from the list");

        // Generic: picked from the generic master, or a new name typed (added to the master with this item's HSN and GST).
        int? genId = b.GenericId;
        var gname = Clean(b.GenericName, 250);
        if (genId is { } gid)
            gname = await c.ExecuteScalarAsync<string?>("SELECT Name FROM scm.Generic WHERE GenericId = @gid", new { gid }, tx) ?? throw Invalid("genericName", "Choose the generic from the list");
        else if (gname is not null)
            genId = await c.ExecuteScalarAsync<int?>("SELECT GenericId FROM scm.Generic WHERE Name = @gname", new { gname }, tx)
                ?? await SaveGeneric(c, tx, null, new GenericEdit(gname, null, hsn, b.GstPercent, sch, flags.Contains("RESTRICTED_ABX"), aware, true), by);

        var v = new
        {
            name, generic = gname, cat = b.CategoryId, mfr, drug = b.DrugId, hsn, gst = b.GstPercent, pu, pack, iu,
            batch = b.BatchControl ?? true, expiry = b.ExpiryControl ?? true, sch, cold = storage == "COLD", sale = b.IsSaleable ?? true,
            rol = b.ReorderLevel, min = b.MinLevel, max = b.MaxLevel, remarks = Clean(b.Remarks, 300), active, by, id,
            genId, form, manual, strength = Clean(b.Strength, 60), route, status, brand, basis, margin = b.MarginPercent, opDisc = b.OpDiscountPercent, ipDisc = b.IpDiscountPercent,
            storage, multiple = b.OrderMultiple, shelf = b.MinShelfLifeDays, block = b.SaleBlockDays, returnable = b.IsReturnable ?? true, head, gl = Clean(b.GlCode, 30),
            dpco = b.IsDpco ?? false, dpcoPrice = b.DpcoCeilingPrice, dpcoNo = Clean(b.DpcoNotificationNo, 60), dpcoDate = b.DpcoNotificationDate,
            abc, ved, risk, aware, flags = flags.Count > 0 ? string.Join(",", flags.OrderBy(x => Array.IndexOf(Flags, x))) : null
        };
        string code;
        if (id is null)
        {
            code = await NextCode(c, tx, "scm.Item", "ITM", 6);
            id = await c.ExecuteScalarAsync<int>(@"INSERT scm.Item (Code, Name, GenericName, CategoryId, ManufacturerId, DrugId, HsnCode, GstPercent, PurchaseUom, PackSize, IssueUom,
                    BatchControl, ExpiryControl, ScheduleCode, IsColdChain, IsSaleable, ReorderLevel, MinLevel, MaxLevel, Remarks, IsActive, CreatedBy)
                OUTPUT INSERTED.ItemId VALUES (@code, @name, @generic, @cat, @mfr, @drug, @hsn, @gst, @pu, @pack, @iu, @batch, @expiry, @sch, @cold, @sale, @rol, @min, @max, @remarks, @active, @by)",
                new { code, v.name, v.generic, v.cat, v.mfr, v.drug, v.hsn, v.gst, v.pu, v.pack, v.iu, v.batch, v.expiry, v.sch, v.cold, v.sale, v.rol, v.min, v.max, v.remarks, v.active, by }, tx);
            await Audit(c, tx, "Item", code, "C", null, v, by);
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<ItemDto>(ItemSql + " WHERE i.ItemId = @id", new { id }, tx) ?? throw new NotFound("Item not found");
            code = old.Code;
            var used = await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM scm.StockTxn WHERE ItemId = @id", new { id }, tx);
            if (used && (old.PackSize != pack || old.IssueUom != iu))
                throw Invalid("packSize", "Stock has already moved for this item, so its issue unit and pack size cannot change. Make a new item instead.");
            if (used && old.BatchControl && !v.batch)
                throw Invalid("batchControl", "Stock has already been kept by batch for this item; batch control cannot be switched off.");
            if (!v.active && old.Active && old.StockQty > 0)
                throw new OpdConflict($"{old.Name} still has {old.StockQty:0.###} {old.IssueUom.ToLowerInvariant()} in stock. Issue or adjust it before marking the item inactive.");
            await c.ExecuteAsync(@"UPDATE scm.Item SET Name = @name, GenericName = @generic, CategoryId = @cat, ManufacturerId = @mfr, DrugId = @drug, HsnCode = @hsn, GstPercent = @gst,
                PurchaseUom = @pu, PackSize = @pack, IssueUom = @iu, BatchControl = @batch, ExpiryControl = @expiry, ScheduleCode = @sch, IsColdChain = @cold, IsSaleable = @sale,
                ReorderLevel = @rol, MinLevel = @min, MaxLevel = @max, Remarks = @remarks, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ItemId = @id", v, tx);
            await Audit(c, tx, "Item", old.Code, "U", old, v, by);
        }
        await c.ExecuteAsync(@"UPDATE scm.Item SET GenericId = @genId, FormCode = @form, ManualCode = @manual, Strength = @strength, RouteCode = @route, ItemStatus = @status,
                BrandType = @brand, SalePriceBasis = @basis, MarginPercent = @margin, OpDiscountPercent = @opDisc, IpDiscountPercent = @ipDisc, StorageType = @storage,
                OrderMultiple = @multiple, MinShelfLifeDays = @shelf, SaleBlockDays = @block, IsReturnable = @returnable, BillHeadCode = @head, GlCode = @gl,
                IsDpco = @dpco, DpcoCeilingPrice = @dpcoPrice, DpcoNotificationNo = @dpcoNo, DpcoNotificationDate = @dpcoDate,
                AbcClass = @abc, VedClass = @ved, RiskLevel = @risk, AwareCategory = @aware, Flags = @flags, ItemGroupId = @grp
             WHERE ItemId = @iid",
            new { v.genId, v.form, v.manual, v.strength, v.route, v.status, v.brand, v.basis, v.margin, v.opDisc, v.ipDisc, v.storage, v.multiple, v.shelf, v.block, v.returnable,
                  v.head, v.gl, v.dpco, v.dpcoPrice, v.dpcoNo, v.dpcoDate, v.abc, v.ved, v.risk, v.aware, v.flags, grp = b.ItemGroupId, iid = id }, tx);
        if (b.StoreLevels is not null)
        {
            await c.ExecuteAsync("DELETE l FROM scm.ItemStoreLevel l JOIN scm.Store s ON s.StoreId = l.StoreId WHERE l.ItemId = @id AND s.FacilityId = @facilityId", new { id, facilityId }, tx);
            if (levels.Count > 0)
                await c.ExecuteAsync("INSERT scm.ItemStoreLevel (StoreId, ItemId, ReorderLevel, MinLevel, MaxLevel, RackNo, SafetyStock) VALUES (@StoreId, @id, @ReorderLevel, @MinLevel, @MaxLevel, @rack, @SafetyStock)",
                    levels.Select(x => new { x.StoreId, id, x.ReorderLevel, x.MinLevel, x.MaxLevel, rack = Clean(x.RackNo, 30), x.SafetyStock }), tx);
        }
        await tx.CommitAsync();
        return await LoadItem(c, null, id.Value, facilityId);
    }

    // ================================================================== item groups (up to four levels)

    public const int MaxGroupLevel = 4;

    private const string GroupSql = @"SELECT g.GroupId AS Id, g.ParentId, CAST(g.GroupLevel AS int) AS Level, g.Code, g.Name, scm.fnItemGroupPath(g.GroupId) AS Path,
        g.SortOrder, g.IsActive AS Active,
        (SELECT COUNT(*) FROM scm.ItemGroup x WHERE x.ParentId = g.GroupId) AS ChildCount,
        (SELECT COUNT(*) FROM scm.Item i WHERE i.ItemGroupId = g.GroupId) AS ItemCount
        FROM scm.ItemGroup g";

    public async Task<List<ItemGroupDto>> ItemGroupsAsync(bool includeInactive)
    {
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<ItemGroupDto>(GroupSql + " WHERE (@all = 1 OR g.IsActive = 1) ORDER BY g.GroupLevel, g.SortOrder, g.Name", new { all = includeInactive })).ToList();
    }

    public async Task<ItemGroupDto> SaveItemGroupAsync(int? id, ItemGroupEdit b, string by)
    {
        var name = Clean(b.Name, 100) ?? throw Invalid("name", "Enter the group name");
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var old = id is null ? null : await c.QuerySingleOrDefaultAsync<ItemGroupDto>(GroupSql + " WHERE g.GroupId = @id", new { id }, tx) ?? throw new NotFound("Item group not found");
        // A group keeps its parent once made; to move a branch, make the new groups and move the items.
        var parentId = old is null ? b.ParentId : old.ParentId;
        var level = 1;
        if (parentId is { } pid)
        {
            var p = await c.QuerySingleOrDefaultAsync<ItemGroupDto>(GroupSql + " WHERE g.GroupId = @pid", new { pid }, tx) ?? throw Invalid("parentId", "The group above is not in the list any more");
            if (old is null && !p.Active) throw Invalid("parentId", $"{p.Name} is inactive");
            level = p.Level + 1;
            if (level > MaxGroupLevel) throw Invalid("parentId", $"Groups go {MaxGroupLevel} levels deep: {p.Path} is already at level {p.Level}");
        }
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM scm.ItemGroup WHERE Name = @name AND (ParentId = @parentId OR (ParentId IS NULL AND @parentId IS NULL)) AND (@id IS NULL OR GroupId <> @id)",
                new { name, parentId, id }, tx))
            throw Invalid("name", $"There is already a group called '{name}' here");
        var active = b.Active ?? true;
        if (old is not null && old.Active && !active)
        {
            if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM scm.ItemGroup WHERE ParentId = @id AND IsActive = 1", new { id }, tx))
                throw new OpdConflict("Make the groups under it inactive first");
            if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM scm.Item WHERE ItemGroupId = @id AND IsActive = 1", new { id }, tx))
                throw new OpdConflict("Active items are in this group. Move them to another group first.");
        }
        var v = new { parentId, level, name, sort = b.SortOrder ?? 100, active, by, id };
        if (id is null)
        {
            var code = await NextCode(c, tx, "scm.ItemGroup", "IG", 4);
            id = await c.ExecuteScalarAsync<int>(@"INSERT scm.ItemGroup (ParentId, GroupLevel, Code, Name, SortOrder, IsActive, CreatedBy)
                OUTPUT INSERTED.GroupId VALUES (@parentId, @level, @code, @name, @sort, @active, @by)", new { v.parentId, v.level, code, v.name, v.sort, v.active, by }, tx);
            await Audit(c, tx, "ItemGroup", code, "C", null, v, by);
        }
        else
        {
            await c.ExecuteAsync("UPDATE scm.ItemGroup SET Name = @name, SortOrder = @sort, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE GroupId = @id", v, tx);
            await Audit(c, tx, "ItemGroup", old!.Code, "U", old, v, by);
        }
        await tx.CommitAsync();
        return await c.QuerySingleAsync<ItemGroupDto>(GroupSql + " WHERE g.GroupId = @id", new { id });
    }

    // ================================================================== generics (compositions)

    private const string GenericSql = @"SELECT g.GenericId AS Id, g.Code, g.Name, g.TherapeuticClass, g.HsnCode, g.GstPercent, g.ScheduleCode, g.IsRestrictedAntibiotic, g.AwareCategory,
        g.IsActive AS Active, (SELECT COUNT(*) FROM scm.Item i WHERE i.GenericId = g.GenericId) AS ItemCount FROM scm.Generic g";

    public async Task<List<GenericDto>> GenericsAsync(string? q, bool includeInactive, int limit)
    {
        var t = Clean(q, 60) ?? "";
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<GenericDto>(GenericSql.Replace("SELECT g.GenericId", "SELECT TOP (@limit) g.GenericId") + @"
             WHERE (@all = 1 OR g.IsActive = 1) AND (@t = '' OR g.Name LIKE @any OR g.Code = @t OR g.TherapeuticClass LIKE @start)
             ORDER BY CASE WHEN g.Name LIKE @start THEN 0 ELSE 1 END, g.Name", new { t, any = "%" + t + "%", start = t + "%", all = includeInactive, limit = Math.Clamp(limit, 1, 5000) })).ToList();
    }

    public async Task<GenericDto> SaveGenericAsync(int? id, GenericEdit b, string by)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var gid = await SaveGeneric(c, tx, id, b, by);
        await tx.CommitAsync();
        return await c.QuerySingleAsync<GenericDto>(GenericSql + " WHERE g.GenericId = @gid", new { gid });
    }

    private static async Task<int> SaveGeneric(SqlConnection c, IDbTransaction tx, int? id, GenericEdit b, string by)
    {
        var name = Clean(b.Name, 250) ?? throw Invalid("name", "Enter the generic name");
        var hsn = Clean(b.HsnCode, 10);
        if (hsn is not null && !Regex.IsMatch(hsn, @"^\d{4}(\d{2}){0,2}$")) throw Invalid("hsnCode", "HSN code is 4, 6 or 8 digits");
        if (b.GstPercent is < 0 or > 40) throw Invalid("gstPercent", "GST must be 0 to 40%");
        var sch = Clean(b.ScheduleCode, 20)?.ToUpperInvariant();
        if (sch is not null && !await LookupOk(c, tx, "DRUG_SCHEDULE", sch)) throw Invalid("scheduleCode", "Choose the schedule from the list");
        var aware = Clean(b.AwareCategory, 10)?.ToUpperInvariant();
        if (aware is not null && aware is not ("ACCESS" or "WATCH" or "RESERVE")) throw Invalid("awareCategory", "Choose the AWaRe group");
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM scm.Generic WHERE Name = @name AND (@id IS NULL OR GenericId <> @id)", new { name, id }, tx))
            throw Invalid("name", $"There is already a generic called '{name}'");
        var v = new { name, cls = Clean(b.TherapeuticClass, 100), hsn, gst = b.GstPercent, sch, restr = b.IsRestrictedAntibiotic ?? false, aware, active = b.Active ?? true, by, id };
        if (id is null)
        {
            var code = await NextCode(c, tx, "scm.Generic", "GEN", 4);
            var nid = await c.ExecuteScalarAsync<int>(@"INSERT scm.Generic (Code, Name, TherapeuticClass, HsnCode, GstPercent, ScheduleCode, IsRestrictedAntibiotic, AwareCategory, IsActive, CreatedBy)
                OUTPUT INSERTED.GenericId VALUES (@code, @name, @cls, @hsn, @gst, @sch, @restr, @aware, @active, @by)", new { code, v.name, v.cls, v.hsn, v.gst, v.sch, v.restr, v.aware, v.active, by }, tx);
            await Audit(c, tx, "Generic", code, "C", null, v, by);
            return nid;
        }
        var old = await c.QuerySingleOrDefaultAsync<GenericDto>(GenericSql + " WHERE g.GenericId = @id", new { id }, tx) ?? throw new NotFound("Generic not found");
        await c.ExecuteAsync(@"UPDATE scm.Generic SET Name = @name, TherapeuticClass = @cls, HsnCode = @hsn, GstPercent = @gst, ScheduleCode = @sch, IsRestrictedAntibiotic = @restr,
            AwareCategory = @aware, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE GenericId = @id", v, tx);
        // Items keep the generic's name for searching.
        if (old.Name != name) await c.ExecuteAsync("UPDATE scm.Item SET GenericName = @name WHERE GenericId = @id", new { name, id }, tx);
        await Audit(c, tx, "Generic", old.Code, "U", old, v, by);
        return id.Value;
    }

    // ================================================================== vendors

    private const string VendorSql = @"SELECT VendorId AS Id, Code, Name, VendorType, Gstin, Pan, AddressLine, City, StateCode, Pin, ContactPerson, Mobile, Phone, Email,
        DrugLicenceNo, DrugLicenceValidTill, CAST(CreditDays AS int) AS CreditDays, PaymentTerms, BankName, BankAccountNo, BankIfsc, Remarks, IsActive AS Active FROM scm.Vendor";

    public async Task<List<VendorDto>> VendorsAsync(string? q, bool includeInactive)
    {
        var t = Clean(q, 60) ?? "";
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<VendorDto>(VendorSql + @" WHERE (@all = 1 OR IsActive = 1) AND (@t = '' OR Name LIKE @any OR Code = @t OR Gstin = @t OR City LIKE @start OR Mobile = @t)
             ORDER BY CASE WHEN Name LIKE @start THEN 0 ELSE 1 END, Name", new { t, any = "%" + t + "%", start = t + "%", all = includeInactive })).ToList();
    }

    public async Task<VendorDto> VendorAsync(int id)
    {
        await using var c = await _db.OpenAsync();
        return await c.QuerySingleOrDefaultAsync<VendorDto>(VendorSql + " WHERE VendorId = @id", new { id }) ?? throw new NotFound("Vendor not found");
    }

    public async Task<VendorDto> SaveVendorAsync(int? id, VendorEdit b, string by)
    {
        var name = Clean(b.Name, 150);
        var gstin = Clean(b.Gstin, 15)?.ToUpperInvariant();
        var pan = Clean(b.Pan, 10)?.ToUpperInvariant();
        var ifsc = Clean(b.BankIfsc, 11)?.ToUpperInvariant();
        var mobile = Clean(b.Mobile, 15);
        var email = Clean(b.Email, 120);
        var pin = Clean(b.Pin, 10);
        var acct = Clean(b.BankAccountNo, 30);
        var err = new Dictionary<string, string[]>();
        if (name is null) err["name"] = new[] { "Enter the vendor name" };
        if (gstin is not null && !Regex.IsMatch(gstin, @"^\d{2}[A-Z]{5}\d{4}[A-Z][1-9A-Z]Z[0-9A-Z]$")) err["gstin"] = new[] { "GSTIN is 15 characters, e.g. 08ABCDE1234F1Z5" };
        if (pan is not null && !Regex.IsMatch(pan, @"^[A-Z]{5}\d{4}[A-Z]$")) err["pan"] = new[] { "PAN is 10 characters, e.g. ABCDE1234F" };
        if (gstin is not null && pan is not null && !err.ContainsKey("gstin") && !err.ContainsKey("pan") && gstin.Substring(2, 10) != pan) err["pan"] = new[] { "The PAN does not match the GSTIN" };
        if (gstin is not null && pan is null && !err.ContainsKey("gstin")) pan = gstin.Substring(2, 10);
        if (mobile is not null && !Regex.IsMatch(mobile, @"^[6-9]\d{9}$")) err["mobile"] = new[] { "Mobile number is 10 digits starting with 6 to 9" };
        if (email is not null && !Regex.IsMatch(email, @"^[^@\s]+@[^@\s]+\.[^@\s]+$")) err["email"] = new[] { "Check the email address" };
        if (pin is not null && !Regex.IsMatch(pin, @"^[1-9]\d{5}$")) err["pin"] = new[] { "PIN code is 6 digits" };
        if (ifsc is not null && !Regex.IsMatch(ifsc, @"^[A-Z]{4}0[A-Z0-9]{6}$")) err["bankIfsc"] = new[] { "IFSC is 11 characters, e.g. SBIN0001234" };
        if (acct is not null && !Regex.IsMatch(acct, @"^\d{6,20}$")) err["bankAccountNo"] = new[] { "Account number is 6 to 20 digits" };
        if (b.CreditDays is < 0 or > 365) err["creditDays"] = new[] { "Credit days must be 0 to 365" };
        if (err.Count > 0) throw new ValidationFailed(err);
        await using var c = await _db.OpenAsync();
        var vt = Clean(b.VendorType, 20)?.ToUpperInvariant();
        var st = Clean(b.StateCode, 20)?.ToUpperInvariant();
        if (vt is not null && !await LookupOk(c, null, "VENDOR_TYPE", vt)) throw Invalid("vendorType", "Choose the vendor type from the list");
        if (st is not null && !await LookupOk(c, null, "STATE", st)) throw Invalid("stateCode", "Choose the state from the list");
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM scm.Vendor WHERE Name = @name AND (@id IS NULL OR VendorId <> @id)", new { name, id }))
            throw Invalid("name", $"There is already a vendor called '{name}'");
        if (gstin is not null && await c.ExecuteScalarAsync<string?>("SELECT TOP 1 Name FROM scm.Vendor WHERE Gstin = @gstin AND (@id IS NULL OR VendorId <> @id)", new { gstin, id }) is { } dup)
            throw Invalid("gstin", $"This GSTIN is already used by {dup}");
        var v = new
        {
            name, vt, gstin, pan, addr = Clean(b.AddressLine, 250), city = Clean(b.City, 80), st, pin, contact = Clean(b.ContactPerson, 100), mobile, phone = Clean(b.Phone, 20),
            email, dl = Clean(b.DrugLicenceNo, 100), dlTill = b.DrugLicenceValidTill, credit = b.CreditDays, terms = Clean(b.PaymentTerms, 200), bank = Clean(b.BankName, 100),
            acct, ifsc, remarks = Clean(b.Remarks, 300), active = b.Active ?? true, by, id
        };
        await using var tx = await c.BeginTransactionAsync();
        if (id is null)
        {
            var code = await NextCode(c, tx, "scm.Vendor", "VEN", 4);
            id = await c.ExecuteScalarAsync<int>(@"INSERT scm.Vendor (Code, Name, VendorType, Gstin, Pan, AddressLine, City, StateCode, Pin, ContactPerson, Mobile, Phone, Email,
                    DrugLicenceNo, DrugLicenceValidTill, CreditDays, PaymentTerms, BankName, BankAccountNo, BankIfsc, Remarks, IsActive, CreatedBy)
                OUTPUT INSERTED.VendorId VALUES (@code, @name, @vt, @gstin, @pan, @addr, @city, @st, @pin, @contact, @mobile, @phone, @email, @dl, @dlTill, @credit, @terms, @bank, @acct, @ifsc, @remarks, @active, @by)",
                new { code, v.name, v.vt, v.gstin, v.pan, v.addr, v.city, v.st, v.pin, v.contact, v.mobile, v.phone, v.email, v.dl, v.dlTill, v.credit, v.terms, v.bank, v.acct, v.ifsc, v.remarks, v.active, by }, tx);
            await Audit(c, tx, "Vendor", code, "C", null, v, by);
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<VendorDto>(VendorSql + " WHERE VendorId = @id", new { id }, tx) ?? throw new NotFound("Vendor not found");
            await c.ExecuteAsync(@"UPDATE scm.Vendor SET Name = @name, VendorType = @vt, Gstin = @gstin, Pan = @pan, AddressLine = @addr, City = @city, StateCode = @st, Pin = @pin,
                ContactPerson = @contact, Mobile = @mobile, Phone = @phone, Email = @email, DrugLicenceNo = @dl, DrugLicenceValidTill = @dlTill, CreditDays = @credit,
                PaymentTerms = @terms, BankName = @bank, BankAccountNo = @acct, BankIfsc = @ifsc, Remarks = @remarks, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                WHERE VendorId = @id", v, tx);
            await Audit(c, tx, "Vendor", old.Code, "U", old, v, by);
        }
        await tx.CommitAsync();
        return await c.QuerySingleAsync<VendorDto>(VendorSql + " WHERE VendorId = @id", new { id });
    }

    // ================================================================== PO approval levels

    /// <summary>Active roles, to choose who approves each PO level.</summary>
    public async Task<List<RoleOption>> RolesAsync()
    {
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<RoleOption>("SELECT Code, Name FROM sec.Role WHERE IsActive = 1 ORDER BY Name")).ToList();
    }

    public async Task<List<PoLevelDto>> PoLevelsAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<PoLevelDto>(@"SELECT l.LevelId AS Id, CAST(l.LevelNo AS int) AS LevelNo, l.Name, l.RoleCode, r.Name AS RoleName, l.FromAmount, l.IsActive AS Active
              FROM scm.PoApprovalLevel l LEFT JOIN sec.Role r ON r.Code = l.RoleCode WHERE l.FacilityId = @facilityId ORDER BY l.LevelNo", new { facilityId })).ToList();
    }

    public async Task<List<PoLevelDto>> SavePoLevelsAsync(PoLevelsEdit b, int facilityId, string by)
    {
        var list = (b.Levels ?? new()).ToList();
        if (list.Count > 6) throw Invalid("levels", "Up to 6 approval levels");
        for (var i = 0; i < list.Count; i++)
        {
            var x = list[i];
            if (Clean(x.Name, 60) is null) throw Invalid("levels", $"Level {i + 1}: enter the name");
            if (Clean(x.RoleCode, 30) is null) throw Invalid("levels", $"Level {i + 1}: choose the role that approves");
            if (x.FromAmount is not { } a || a < 0) throw Invalid("levels", $"Level {i + 1}: enter the PO value from which it applies");
            if (i > 0 && x.FromAmount < list[i - 1].FromAmount) throw Invalid("levels", $"Level {i + 1} starts below level {i}: list the levels from the smallest value up");
        }
        await using var c = await _db.OpenAsync();
        var roles = list.Select(x => x.RoleCode!.Trim().ToUpperInvariant()).Distinct().ToArray();
        if (roles.Length > 0 && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sec.Role WHERE Code IN @roles", new { roles }) != roles.Length)
            throw Invalid("levels", "One of the roles is not in the list any more");
        await using var tx = await c.BeginTransactionAsync();
        var old = await c.QueryAsync("SELECT LevelNo, Name, RoleCode, FromAmount, IsActive FROM scm.PoApprovalLevel WHERE FacilityId = @facilityId ORDER BY LevelNo", new { facilityId }, tx);
        await c.ExecuteAsync("DELETE scm.PoApprovalLevel WHERE FacilityId = @facilityId", new { facilityId }, tx);
        await c.ExecuteAsync(@"INSERT scm.PoApprovalLevel (FacilityId, LevelNo, Name, RoleCode, FromAmount, IsActive, UpdatedAt, UpdatedBy)
            VALUES (@facilityId, @no, @name, @role, @from, @active, SYSUTCDATETIME(), @by)",
            list.Select((x, i) => new { facilityId, no = i + 1, name = Clean(x.Name, 60), role = x.RoleCode!.Trim().ToUpperInvariant(), from = x.FromAmount, active = x.Active ?? true, by }), tx);
        await Audit(c, tx, "PoApprovalLevels", facilityId.ToString(), "U", old, list, by);
        await tx.CommitAsync();
        return await PoLevelsAsync(facilityId);
    }

    // ================================================================== stock posting (used by every stock movement)

    /// <summary>Adds stock to a batch (made if new; the cost is averaged within the batch) and writes the ledger line.</summary>
    internal static async Task<long> StockIn(SqlConnection c, IDbTransaction tx, int facilityId, int storeId, int itemId, string batchNo, DateOnly? expiry,
        decimal unitMrp, decimal unitCost, decimal qty, string txnType, string refType, long refId, string refNo, string by)
    {
        if (qty <= 0) throw new ArgumentOutOfRangeException(nameof(qty));
        var b = await c.QuerySingleOrDefaultAsync<BatchRow>(@"SELECT BatchId, Qty, UnitCost FROM scm.StockBatch WITH (UPDLOCK, HOLDLOCK)
             WHERE StoreId = @storeId AND ItemId = @itemId AND BatchNo = @batchNo AND (ExpiryDate = @expiry OR (ExpiryDate IS NULL AND @expiry IS NULL)) AND UnitMrp = @unitMrp",
            new { storeId, itemId, batchNo, expiry, unitMrp }, tx);
        long batchId; decimal balance;
        if (b is null)
        {
            batchId = await c.ExecuteScalarAsync<long>(@"INSERT scm.StockBatch (StoreId, ItemId, BatchNo, ExpiryDate, UnitMrp, UnitCost, Qty)
                OUTPUT INSERTED.BatchId VALUES (@storeId, @itemId, @batchNo, @expiry, @unitMrp, @unitCost, @qty)", new { storeId, itemId, batchNo, expiry, unitMrp, unitCost, qty }, tx);
            balance = qty;
        }
        else
        {
            batchId = b.BatchId; balance = b.Qty + qty;
            var avg = Math.Round((b.Qty * b.UnitCost + qty * unitCost) / balance, 4);
            await c.ExecuteAsync("UPDATE scm.StockBatch SET Qty = @balance, UnitCost = @avg, UpdatedAt = SYSUTCDATETIME() WHERE BatchId = @batchId", new { balance, avg, batchId }, tx);
        }
        await c.ExecuteAsync(@"INSERT scm.StockTxn (FacilityId, StoreId, ItemId, BatchId, TxnType, RefType, RefId, RefNo, QtyIn, UnitCost, BalanceAfter, CreatedBy)
            VALUES (@facilityId, @storeId, @itemId, @batchId, @txnType, @refType, @refId, @refNo, @qty, @unitCost, @balance, @by)",
            new { facilityId, storeId, itemId, batchId, txnType, refType, refId, refNo, qty, unitCost, balance, by }, tx);
        return batchId;
    }

    /// <summary>Takes stock out of one batch; refuses if the batch does not have enough. Returns the batch cost per unit.</summary>
    internal static async Task<decimal> StockOut(SqlConnection c, IDbTransaction tx, int facilityId, long batchId, decimal qty, string txnType, string refType, long refId, string refNo, string by)
    {
        if (qty <= 0) throw new ArgumentOutOfRangeException(nameof(qty));
        var b = await c.QuerySingleOrDefaultAsync<BatchStock>(@"SELECT b.BatchId, b.StoreId, b.ItemId, b.Qty, b.UnitCost, b.BatchNo, i.Name AS ItemName
              FROM scm.StockBatch b WITH (UPDLOCK, HOLDLOCK) JOIN scm.Item i ON i.ItemId = b.ItemId WHERE b.BatchId = @batchId", new { batchId }, tx)
            ?? throw new NotFound("Stock batch not found");
        if (b.Qty < qty) throw new OpdConflict($"{b.ItemName}{(b.BatchNo.Length > 0 ? " batch " + b.BatchNo : "")}: only {b.Qty:0.###} in stock");
        var balance = b.Qty - qty;
        await c.ExecuteAsync("UPDATE scm.StockBatch SET Qty = @balance, UpdatedAt = SYSUTCDATETIME() WHERE BatchId = @batchId", new { balance, batchId }, tx);
        await c.ExecuteAsync(@"INSERT scm.StockTxn (FacilityId, StoreId, ItemId, BatchId, TxnType, RefType, RefId, RefNo, QtyOut, UnitCost, BalanceAfter, CreatedBy)
            VALUES (@facilityId, @StoreId, @ItemId, @batchId, @txnType, @refType, @refId, @refNo, @qty, @UnitCost, @balance, @by)",
            new { facilityId, b.StoreId, b.ItemId, batchId, txnType, refType, refId, refNo, qty, b.UnitCost, balance, by }, tx);
        return b.UnitCost;
    }

    /// <summary>Stock coming back into the batch it left from (change 092: medicines returned by the ward).</summary>
    internal static async Task StockBack(SqlConnection c, IDbTransaction tx, int facilityId, long batchId, decimal qty, string txnType, string refType, long refId, string refNo, string by)
    {
        if (qty <= 0) throw new ArgumentOutOfRangeException(nameof(qty));
        var b = await c.QuerySingleOrDefaultAsync<BatchStock>(@"SELECT b.BatchId, b.StoreId, b.ItemId, b.Qty, b.UnitCost, b.BatchNo, i.Name AS ItemName
              FROM scm.StockBatch b WITH (UPDLOCK, HOLDLOCK) JOIN scm.Item i ON i.ItemId = b.ItemId WHERE b.BatchId = @batchId", new { batchId }, tx)
            ?? throw new NotFound("Stock batch not found");
        var balance = b.Qty + qty;
        await c.ExecuteAsync("UPDATE scm.StockBatch SET Qty = @balance, UpdatedAt = SYSUTCDATETIME() WHERE BatchId = @batchId", new { balance, batchId }, tx);
        await c.ExecuteAsync(@"INSERT scm.StockTxn (FacilityId, StoreId, ItemId, BatchId, TxnType, RefType, RefId, RefNo, QtyIn, UnitCost, BalanceAfter, CreatedBy)
            VALUES (@facilityId, @StoreId, @ItemId, @batchId, @txnType, @refType, @refId, @refNo, @qty, @UnitCost, @balance, @by)",
            new { facilityId, b.StoreId, b.ItemId, batchId, txnType, refType, refId, refNo, qty, b.UnitCost, balance, by }, tx);
    }

    private sealed class BatchStock
    {
        public long BatchId { get; set; }
        public int StoreId { get; set; }
        public int ItemId { get; set; }
        public decimal Qty { get; set; }
        public decimal UnitCost { get; set; }
        public string BatchNo { get; set; } = "";
        public string ItemName { get; set; } = "";
    }

    // ================================================================== stock enquiry

    /// <summary>Stock by item in one store (or all the user's stores when storeId is null).
    /// show: all (in stock), zero (also items with no stock), low (at or below reorder level), near (expiring within 90 days), expired.</summary>
    public async Task<List<StockRow>> StockAsync(int? storeId, string? q, int? categoryId, string? show, int facilityId, string username, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        if (storeId is { } sid) await CheckStoreAccess(c, null, sid, facilityId, username, allStores);
        var t = Clean(q, 60) ?? "";
        var mode = (show ?? "all").ToLowerInvariant();
        var today = Today;
        var rows = await c.QueryAsync<StockRow>(@"
            WITH st AS (
                SELECT s.StoreId FROM scm.Store s
                 WHERE s.FacilityId = @facilityId AND (@storeId IS NULL OR s.StoreId = @storeId)
                   AND (@allStores = 1 OR EXISTS (SELECT 1 FROM scm.UserStore us JOIN sec.AppUser u ON u.UserId = us.UserId WHERE us.StoreId = s.StoreId AND u.Username = @username))),
            b AS (
                SELECT b.ItemId, SUM(b.Qty) AS Qty, SUM(b.Qty * b.UnitCost) AS CostValue, SUM(b.Qty * b.UnitMrp) AS MrpValue,
                       SUM(CASE WHEN b.Qty > 0 THEN 1 ELSE 0 END) AS Batches, MIN(CASE WHEN b.Qty > 0 THEN b.ExpiryDate END) AS NearestExpiry
                  FROM scm.StockBatch b JOIN st ON st.StoreId = b.StoreId GROUP BY b.ItemId)
            SELECT TOP 3000 i.ItemId, i.Code, i.Name, i.GenericName, k.Name AS CategoryName, i.IssueUom, i.PurchaseUom, i.PackSize,
                   ISNULL(b.Qty, 0) AS Qty, ISNULL(b.CostValue, 0) AS CostValue, ISNULL(b.MrpValue, 0) AS MrpValue, ISNULL(b.Batches, 0) AS Batches, b.NearestExpiry,
                   COALESCE(l.ReorderLevel, i.ReorderLevel) AS ReorderLevel, COALESCE(l.MinLevel, i.MinLevel) AS MinLevel, COALESCE(l.MaxLevel, i.MaxLevel) AS MaxLevel, l.RackNo
              FROM scm.Item i JOIN scm.ItemCategory k ON k.CategoryId = i.CategoryId
              LEFT JOIN b ON b.ItemId = i.ItemId
              LEFT JOIN scm.ItemStoreLevel l ON l.ItemId = i.ItemId AND l.StoreId = @storeId
             WHERE (i.IsActive = 1 OR b.Qty > 0) AND (@categoryId IS NULL OR i.CategoryId = @categoryId)
               AND (@t = '' OR i.Name LIKE @any OR i.GenericName LIKE @any OR i.Code = @t)
               AND (@mode = 'zero' OR @mode = 'low' OR b.Qty > 0)
               AND (@mode <> 'low' OR ISNULL(b.Qty, 0) <= COALESCE(l.ReorderLevel, i.ReorderLevel))
               AND (@mode <> 'near' OR b.NearestExpiry <= DATEADD(day, 90, @today))
               AND (@mode <> 'expired' OR b.NearestExpiry < @today)
             ORDER BY CASE WHEN @mode IN ('near', 'expired') THEN b.NearestExpiry END, i.Name",
            new { facilityId, storeId, allStores, username, categoryId, t, any = "%" + t + "%", mode, today = today.ToDateTime(TimeOnly.MinValue) });
        return rows.ToList();
    }

    public async Task<List<BatchDto>> BatchesAsync(int? storeId, int itemId, bool includeEmpty, int facilityId, string username, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        if (storeId is { } sid) await CheckStoreAccess(c, null, sid, facilityId, username, allStores);
        return (await c.QueryAsync<BatchDto>(@"SELECT b.BatchId, b.StoreId, s.Name AS StoreName, b.ItemId, b.BatchNo, b.ExpiryDate, b.UnitMrp, b.UnitCost, b.Qty
              FROM scm.StockBatch b JOIN scm.Store s ON s.StoreId = b.StoreId
             WHERE b.ItemId = @itemId AND s.FacilityId = @facilityId AND (@storeId IS NULL OR b.StoreId = @storeId) AND (@empty = 1 OR b.Qty > 0)
               AND (@allStores = 1 OR EXISTS (SELECT 1 FROM scm.UserStore us JOIN sec.AppUser u ON u.UserId = us.UserId WHERE us.StoreId = s.StoreId AND u.Username = @username))
             ORDER BY s.Name, CASE WHEN b.ExpiryDate IS NULL THEN 1 ELSE 0 END, b.ExpiryDate, b.BatchId",
            new { itemId, storeId, facilityId, empty = includeEmpty, allStores, username })).ToList();
    }

    public async Task<List<LedgerRow>> LedgerAsync(int storeId, int itemId, DateOnly? from, DateOnly? to, int facilityId, string username, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        await CheckStoreAccess(c, null, storeId, facilityId, username, allStores);
        var t = to ?? Today; var f = from ?? t.AddDays(-90);
        var fromUtc = f.ToDateTime(TimeOnly.MinValue).AddMinutes(-_utcOffsetMinutes);
        var toUtc = t.AddDays(1).ToDateTime(TimeOnly.MinValue).AddMinutes(-_utcOffsetMinutes);
        return (await c.QueryAsync<LedgerRow>(@"SELECT TOP 2000 x.TxnId, x.TxnAt, x.TxnType, x.RefType, x.RefId, x.RefNo, b.BatchNo, b.ExpiryDate, x.QtyIn, x.QtyOut, x.UnitCost, x.BalanceAfter, x.CreatedBy
              FROM scm.StockTxn x JOIN scm.StockBatch b ON b.BatchId = x.BatchId
             WHERE x.StoreId = @storeId AND x.ItemId = @itemId AND x.TxnAt >= @fromUtc AND x.TxnAt < @toUtc ORDER BY x.TxnAt DESC, x.TxnId DESC",
            new { storeId, itemId, fromUtc, toUtc })).ToList();
    }

    // ================================================================== opening stock

    public async Task<StockEntryDto> SaveOpeningAsync(OpeningRequest b, int facilityId, string by, bool allStores)
    {
        if (b.StoreId is not { } storeId) throw Invalid("storeId", "Choose the store");
        var lines = (b.Lines ?? new()).Where(x => x.ItemId is not null).ToList();
        if (lines.Count == 0) throw Invalid("lines", "Add the items and quantities");
        if (lines.Count > 500) throw Invalid("lines", "Up to 500 lines in one entry");
        var date = b.EntryDate ?? Today;
        if (date > Today) throw Invalid("entryDate", "The date cannot be in the future");
        await using var c = await _db.OpenAsync();
        await CheckStoreAccess(c, null, storeId, facilityId, by, allStores);
        var ids = lines.Select(x => x.ItemId!.Value).Distinct().ToArray();
        var items = (await c.QueryAsync<ItemRuleRow>("SELECT ItemId, Code, Name, PackSize, BatchControl, ExpiryControl, IsActive AS Active FROM scm.Item WHERE ItemId IN @ids", new { ids }))
            .ToDictionary(x => x.ItemId);
        var errs = new List<string>();
        var clean = new List<(ItemRuleRow It, string Batch, DateOnly? Exp, decimal Qty, decimal UnitCost, decimal UnitMrp)>();
        for (var i = 0; i < lines.Count; i++)
        {
            var x = lines[i]; var n = i + 1;
            if (!items.TryGetValue(x.ItemId!.Value, out var it) || !it.Active) { errs.Add($"Line {n}: the item is not in the item master"); continue; }
            var batch = Clean(x.BatchNo, 40)?.ToUpperInvariant() ?? "";
            if (it.BatchControl && batch.Length == 0) errs.Add($"Line {n} ({it.Name}): enter the batch number");
            if (it.ExpiryControl && x.ExpiryDate is null) errs.Add($"Line {n} ({it.Name}): enter the expiry date");
            if (x.Qty is not { } q || q <= 0) { errs.Add($"Line {n} ({it.Name}): enter the quantity"); continue; }
            if (q != Math.Round(q, 3)) errs.Add($"Line {n} ({it.Name}): quantity has too many decimals");
            if (x.PackCost is not { } pc || pc < 0) { errs.Add($"Line {n} ({it.Name}): enter the cost per pack"); continue; }
            if (x.PackMrp is not { } pm || pm < 0) { errs.Add($"Line {n} ({it.Name}): enter the MRP per pack"); continue; }
            if (pm > 0 && pc > pm) errs.Add($"Line {n} ({it.Name}): the cost is more than the MRP");
            clean.Add((it, batch, x.ExpiryDate, q, Math.Round(pc / it.PackSize, 4), Math.Round(pm / it.PackSize, 4)));
        }
        if (errs.Count > 0) throw new ValidationFailed(new Dictionary<string, string[]> { ["lines"] = errs.Take(10).ToArray() });
        var dupe = clean.GroupBy(x => (x.It.ItemId, x.Batch, x.Exp, x.UnitMrp)).FirstOrDefault(g => g.Count() > 1);
        if (dupe is not null) throw Invalid("lines", $"{dupe.First().It.Name} batch {dupe.Key.Batch} is listed twice. Add the quantities on one line.");

        await using var tx = await c.BeginTransactionAsync();
        var fy = FinancialYear;
        var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "OPSTOCK");
        var total = Math.Round(clean.Sum(x => x.Qty * x.UnitCost), 2);
        var entryId = await c.ExecuteScalarAsync<long>(@"INSERT scm.StockEntry (EntryNo, FacilityId, StoreId, EntryType, EntryDate, Remarks, TotalValue, CreatedBy)
            OUTPUT INSERTED.EntryId VALUES (@no, @facilityId, @storeId, 'OPENING', @date, @remarks, @total, @by)",
            new { no, facilityId, storeId, date = date.ToDateTime(TimeOnly.MinValue), remarks = Clean(b.Remarks, 500), total, by }, tx);
        short ln = 0;
        foreach (var x in clean)
        {
            ln++;
            var batchId = await StockIn(c, tx, facilityId, storeId, x.It.ItemId, x.Batch, x.Exp, x.UnitMrp, x.UnitCost, x.Qty, "OPENING", "OPENING", entryId, no, by);
            await c.ExecuteAsync(@"INSERT scm.StockEntryLine (EntryId, LineNum, ItemId, BatchId, BatchNo, ExpiryDate, Qty, UnitCost, UnitMrp)
                VALUES (@entryId, @ln, @ItemId, @batchId, @Batch, @Exp, @Qty, @UnitCost, @UnitMrp)",
                new { entryId, ln, x.It.ItemId, batchId, x.Batch, Exp = x.Exp?.ToDateTime(TimeOnly.MinValue), x.Qty, x.UnitCost, x.UnitMrp }, tx);
        }
        await Audit(c, tx, "StockEntry", no, "C", null, new { storeId, date, lines = clean.Count, total }, by);
        await tx.CommitAsync();
        return await LoadEntry(c, entryId, facilityId) ?? throw new NotFound("Entry not found");
    }

    private const string EntrySql = @"SELECT e.EntryId AS Id, e.EntryNo, e.StoreId, s.Name AS StoreName, e.EntryType, e.EntryDate, e.Remarks, e.TotalValue,
        (SELECT COUNT(*) FROM scm.StockEntryLine l WHERE l.EntryId = e.EntryId) AS LineCount, e.CreatedAt, e.CreatedBy
        FROM scm.StockEntry e JOIN scm.Store s ON s.StoreId = e.StoreId";

    public async Task<List<StockEntryDto>> EntriesAsync(int? storeId, DateOnly? from, DateOnly? to, int facilityId)
    {
        var t = to ?? Today; var f = from ?? t.AddDays(-90);
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<StockEntryDto>(EntrySql + @" WHERE e.FacilityId = @facilityId AND (@storeId IS NULL OR e.StoreId = @storeId) AND e.EntryDate BETWEEN @f AND @t
             ORDER BY e.EntryId DESC", new { facilityId, storeId, f = f.ToDateTime(TimeOnly.MinValue), t = t.ToDateTime(TimeOnly.MinValue) })).ToList();
    }

    public async Task<StockEntryDto> EntryAsync(long id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await LoadEntry(c, id, facilityId) ?? throw new NotFound("Entry not found");
    }

    private static async Task<StockEntryDto?> LoadEntry(SqlConnection c, long id, int facilityId)
    {
        var e = await c.QuerySingleOrDefaultAsync<StockEntryDto>(EntrySql + " WHERE e.EntryId = @id AND e.FacilityId = @facilityId", new { id, facilityId });
        if (e is null) return null;
        e.Lines = (await c.QueryAsync<StockEntryLineDto>(@"SELECT CAST(l.LineNum AS int) AS [LineNo], l.ItemId, i.Code AS ItemCode, i.Name AS ItemName, i.IssueUom, i.PackSize,
                l.BatchNo, l.ExpiryDate, l.Qty, l.UnitCost, l.UnitMrp
              FROM scm.StockEntryLine l JOIN scm.Item i ON i.ItemId = l.ItemId WHERE l.EntryId = @id ORDER BY l.LineNum", new { id })).ToList();
        return e;
    }
}
