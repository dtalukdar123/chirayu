using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Billing;
using Hmis.Api.Opd;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Scm;

/// <summary>A batch of rows from the item sheet. FirstRow: the sheet row number of the first one (for messages when a big file is sent in parts).</summary>
public sealed record ItemImport(bool? DryRun, int? FirstRow, List<Dictionary<string, string?>>? Rows);

/// <summary>One item as the import sheet has it (also the "with data" template).</summary>
public sealed class ItemSheetRow
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? GenericName { get; set; }
    public string? Category { get; set; }
    public string? ItemGroup { get; set; }
    public string? Manufacturer { get; set; }
    public string? PurchaseUom { get; set; }
    public int PackSize { get; set; }
    public string? IssueUom { get; set; }
    public decimal GstPercent { get; set; }
    public string? HsnCode { get; set; }
    public string? ScheduleCode { get; set; }
    public string? FormCode { get; set; }
    public string? Strength { get; set; }
    public string? RouteCode { get; set; }
    public string? BrandType { get; set; }
    public string? ItemStatus { get; set; }
    public string? SalePriceBasis { get; set; }
    public decimal? MarginPercent { get; set; }
    public decimal? OpDiscountPercent { get; set; }
    public decimal? IpDiscountPercent { get; set; }
    public string? StorageType { get; set; }
    public string? BatchControl { get; set; }
    public string? ExpiryControl { get; set; }
    public string? IsSaleable { get; set; }
    public string? IsReturnable { get; set; }
    public decimal? ReorderLevel { get; set; }
    public decimal? MinLevel { get; set; }
    public decimal? MaxLevel { get; set; }
    public int? MinShelfLifeDays { get; set; }
    public int? SaleBlockDays { get; set; }
    public string? BillHeadCode { get; set; }
    public string? ManualCode { get; set; }
    public string? Remarks { get; set; }
}

/// <summary>
/// Item master from Excel (CSV): many rows at a time, as fast as one save.
///   - A row with a code updates that item; a row with no code but an old code (manualCode) that an item already has updates that item;
///     any other row adds an item. On an update only the columns with a value change.
///   - category: name or code (CAT01). itemGroup: the path, e.g. Pharmacy > Medicines > Tablets (missing groups are made, up to 4 levels).
///   - manufacturer and genericName: picked by name, or added to their masters.
///   - Units, form, route, schedule and billing head are codes from their lists; yes/no columns take Y or N.
/// A check (dryRun) tells what would happen without saving. Up to 2000 rows per call; the screen sends a big file in parts.
/// </summary>
public sealed partial class ScmService
{
    public const int ImportBatch = 2000;

    public static readonly string[] ItemSheetColumns =
    {
        "code", "name", "genericName", "category", "itemGroup", "manufacturer", "purchaseUom", "packSize", "issueUom", "gstPercent", "hsnCode", "scheduleCode",
        "formCode", "strength", "routeCode", "brandType", "itemStatus", "salePriceBasis", "marginPercent", "opDiscountPercent", "ipDiscountPercent", "storageType",
        "batchControl", "expiryControl", "isSaleable", "isReturnable", "reorderLevel", "minLevel", "maxLevel", "minShelfLifeDays", "saleBlockDays", "billHeadCode",
        "manualCode", "remarks"
    };

    /// <summary>Items for the import sheet, in code order, a page at a time (after = the last id of the page before).</summary>
    public async Task<List<ItemSheetRow>> ItemSheetAsync(int after, int limit)
    {
        await using var c = await _db.OpenAsync();
        var groups = await GroupPaths(c, null);
        var rows = (await c.QueryAsync<ItemSheetRow>(@"
            SELECT TOP (@limit) i.ItemId AS Id, i.Code, i.Name, i.GenericName, k.Name AS Category, CAST(i.ItemGroupId AS varchar(12)) AS ItemGroup, m.Name AS Manufacturer,
                   i.PurchaseUom, i.PackSize, i.IssueUom, i.GstPercent, i.HsnCode, i.ScheduleCode, i.FormCode, i.Strength, i.RouteCode, i.BrandType, i.ItemStatus,
                   i.SalePriceBasis, i.MarginPercent, i.OpDiscountPercent, i.IpDiscountPercent, i.StorageType,
                   CASE WHEN i.BatchControl = 1 THEN 'Y' ELSE 'N' END AS BatchControl, CASE WHEN i.ExpiryControl = 1 THEN 'Y' ELSE 'N' END AS ExpiryControl,
                   CASE WHEN i.IsSaleable = 1 THEN 'Y' ELSE 'N' END AS IsSaleable, CASE WHEN i.IsReturnable = 1 THEN 'Y' ELSE 'N' END AS IsReturnable,
                   i.ReorderLevel, i.MinLevel, i.MaxLevel, CAST(i.MinShelfLifeDays AS int) AS MinShelfLifeDays, CAST(i.SaleBlockDays AS int) AS SaleBlockDays,
                   i.BillHeadCode, i.ManualCode, i.Remarks
              FROM scm.Item i JOIN scm.ItemCategory k ON k.CategoryId = i.CategoryId LEFT JOIN scm.Manufacturer m ON m.ManufacturerId = i.ManufacturerId
             WHERE i.ItemId > @after ORDER BY i.ItemId", new { after, limit = Math.Clamp(limit, 1, 10000) })).ToList();
        var byId = groups.ToDictionary(x => x.Value, x => x.Key);
        foreach (var r in rows)
            r.ItemGroup = int.TryParse(r.ItemGroup, out var gid) && byId.TryGetValue(gid, out var path) ? path : null;
        return rows;
    }

    private sealed class GroupRow
    {
        public int GroupId { get; set; }
        public int? ParentId { get; set; }
        public string Name { get; set; } = "";
        public int GroupLevel { get; set; }
        public bool IsActive { get; set; }
    }

    /// <summary>Every group by its full path ("Pharmacy > Medicines > Tablets", compared without case).</summary>
    private static async Task<Dictionary<string, int>> GroupPaths(SqlConnection c, IDbTransaction? tx)
    {
        var all = (await c.QueryAsync<GroupRow>("SELECT GroupId, ParentId, Name, CAST(GroupLevel AS int) AS GroupLevel, IsActive FROM scm.ItemGroup", transaction: tx)).ToDictionary(x => x.GroupId);
        string Path(GroupRow g) => g.ParentId is { } p && all.TryGetValue(p, out var pg) ? Path(pg) + " > " + g.Name : g.Name;
        var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in all.Values) d[Path(g)] = g.GroupId;
        return d;
    }

    private static string NormPath(string s) =>
        string.Join(" > ", Regex.Split(s, @"\s*(?:>|›|»|/|\\)\s*").Select(x => Regex.Replace(x.Trim(), @"\s+", " ")).Where(x => x.Length > 0));

    private sealed class ExistingItem
    {
        public int ItemId { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string? ManualCode { get; set; }
        public int PackSize { get; set; }
        public string IssueUom { get; set; } = "";
        public bool Moved { get; set; }
    }

    /// <summary>What one sheet row becomes. Null fields on an update are left as they are.</summary>
    private sealed class ItemPlan
    {
        public int Row;
        public ExistingItem? Old;
        public string? Name, Generic, GroupPath, Manufacturer, Pu, Iu, Hsn, Sch, Form, Strength, Route, Brand, Status, Basis, Storage, Head, Manual, Remarks;
        public int? CategoryId, GroupId, Pack, Shelf, Block;
        public decimal? Gst, Margin, OpDisc, IpDisc, Rol, Min, Max;
        public bool? Batch, Expiry, Sale, Returnable;
    }

    public async Task<ImportResult> ImportItemsAsync(ItemImport b, string by)
    {
        var dry = b.DryRun ?? true;
        var rows = b.Rows ?? new();
        if (rows.Count == 0) throw Invalid("rows", "The sheet has no rows");
        if (rows.Count > ImportBatch) throw Invalid("rows", $"Send at most {ImportBatch} rows at a time");
        var first = b.FirstRow ?? 2;

        await using var c = await _db.OpenAsync();
        // lists the rows are checked against
        var cats = (await c.QueryAsync<(int Id, string Code, string Name, bool BatchControl, bool ExpiryControl, decimal? Gst)>(
            "SELECT CategoryId, Code, Name, BatchControl, ExpiryControl, GstPercent FROM scm.ItemCategory WHERE IsActive = 1")).ToList();
        var catBy = new Dictionary<string, (int Id, bool Batch, bool Expiry, decimal? Gst)>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in cats) { catBy[k.Code] = (k.Id, k.BatchControl, k.ExpiryControl, k.Gst); catBy[k.Name] = (k.Id, k.BatchControl, k.ExpiryControl, k.Gst); }
        var lookups = (await c.QueryAsync<(string TypeCode, string Code)>(
            "SELECT TypeCode, Code FROM core.LookupValue WHERE IsActive = 1 AND TypeCode IN ('ITEM_UOM', 'ITEM_FORM', 'MED_ROUTE', 'DRUG_SCHEDULE', 'BILL_HEAD')"))
            .GroupBy(x => x.TypeCode).ToDictionary(g => g.Key, g => g.Select(x => x.Code).ToHashSet(StringComparer.OrdinalIgnoreCase));
        bool InList(string type, string code) => lookups.TryGetValue(type, out var s) && s.Contains(code);
        var groups = await GroupPaths(c, null);

        string? S(Dictionary<string, string?> r, string k)
        {
            foreach (var kv in r) if (string.Equals(kv.Key?.Trim(), k, StringComparison.OrdinalIgnoreCase)) return Clean(kv.Value, 400);
            return null;
        }
        var codes = rows.Select(r => S(r, "code")?.ToUpperInvariant()).Where(x => x is not null).Distinct().ToList();
        var manuals = rows.Select(r => S(r, "manualCode")).Where(x => x is not null).Distinct().ToList();
        var names = rows.Select(r => S(r, "name")).Where(x => x is not null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        const string ItemCols = @"i.ItemId, i.Code, i.Name, i.ManualCode, i.PackSize, i.IssueUom,
            CAST(CASE WHEN EXISTS (SELECT 1 FROM scm.StockTxn t WHERE t.ItemId = i.ItemId) THEN 1 ELSE 0 END AS bit) AS Moved";
        var byCode = (await c.QueryAsync<ExistingItem>($"SELECT {ItemCols} FROM scm.Item i WHERE i.Code IN (SELECT value FROM OPENJSON(@j))", new { j = JsonSerializer.Serialize(codes) }))
            .ToDictionary(x => x.Code, StringComparer.OrdinalIgnoreCase);
        var byManual = (await c.QueryAsync<ExistingItem>($"SELECT {ItemCols} FROM scm.Item i WHERE i.ManualCode IN (SELECT value FROM OPENJSON(@j))", new { j = JsonSerializer.Serialize(manuals) }))
            .GroupBy(x => x.ManualCode!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var byName = (await c.QueryAsync<ExistingItem>($"SELECT {ItemCols} FROM scm.Item i WHERE i.Name IN (SELECT value FROM OPENJSON(@j))", new { j = JsonSerializer.Serialize(names) }))
            .ToDictionary(x => x.Name, StringComparer.OrdinalIgnoreCase);

        var results = new List<ImportRow>();
        var plans = new List<ItemPlan>();
        var namesInSheet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var touched = new HashSet<int>();
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            var rowNo = first + i;
            var err = new List<string>();
            var code = S(r, "code")?.ToUpperInvariant();
            var manual = Clean(S(r, "manualCode"), 30);
            ExistingItem? old = null;
            if (code is not null && !byCode.TryGetValue(code, out old)) { results.Add(new ImportRow(rowNo, code, S(r, "name"), "refused", $"No item has the code {code}. Leave the code empty to add a new item.")); continue; }
            if (old is null && manual is not null) byManual.TryGetValue(manual, out old);
            var p = new ItemPlan { Row = rowNo, Old = old, Manual = manual };
            if (old is not null && !touched.Add(old.ItemId)) { results.Add(new ImportRow(rowNo, old.Code, old.Name, "refused", "The same item is on an earlier row of the sheet")); continue; }

            p.Name = Clean(S(r, "name"), 200);
            if (p.Name is not null)
            {
                if (byName.TryGetValue(p.Name, out var same) && same.ItemId != old?.ItemId) err.Add($"'{p.Name}' is already in the item master ({same.Code})");
                else if (!namesInSheet.Add(p.Name)) err.Add($"'{p.Name}' is on an earlier row of the sheet");
            }
            else if (old is null) err.Add("Enter the item name");

            var cat = S(r, "category");
            if (cat is not null) { if (catBy.TryGetValue(cat, out var k)) p.CategoryId = k.Id; else err.Add($"Category '{cat}' is not in the list"); }
            else if (old is null) err.Add("Enter the category");
            var grp = S(r, "itemGroup");
            if (grp is not null)
            {
                p.GroupPath = NormPath(grp);
                if (groups.TryGetValue(p.GroupPath, out var gid)) p.GroupId = gid;
                else if (p.GroupPath.Split(" > ").Length > MaxGroupLevel) err.Add($"Item group '{p.GroupPath}' is more than {MaxGroupLevel} levels deep");
                else if (p.GroupPath.Split(" > ").Any(x => x.Length > 100)) err.Add("An item group name is longer than 100 letters");
            }
            else if (old is null) err.Add("Enter the item group, e.g. Pharmacy > Medicines");

            p.Pu = S(r, "purchaseUom")?.ToUpperInvariant();
            p.Iu = S(r, "issueUom")?.ToUpperInvariant();
            if (p.Pu is not null && !InList("ITEM_UOM", p.Pu)) err.Add($"Purchase unit '{p.Pu}' is not in the list");
            if (p.Iu is not null && !InList("ITEM_UOM", p.Iu)) err.Add($"Issue unit '{p.Iu}' is not in the list");
            if (old is null && p.Pu is null) err.Add("Enter the purchase unit");
            if (old is null && p.Iu is null) err.Add("Enter the issue unit");
            p.Pack = Int(S(r, "packSize"), "packSize", err);
            if (p.Pack is < 1 or > 100000) err.Add("Pack size must be 1 to 100000");
            if (old is null) p.Pack ??= 1;
            var pu = p.Pu ?? old?.IssueUom; var iu = p.Iu ?? old?.IssueUom; var pk = p.Pack ?? old?.PackSize;
            if (p.Pu is not null && iu is not null && p.Pu == iu && pk is not null and not 1) err.Add("When it is bought and issued in the same unit, the pack size is 1");
            if (old is { Moved: true } && ((p.Pack is not null && p.Pack != old.PackSize) || (p.Iu is not null && p.Iu != old.IssueUom)))
                err.Add("Stock has moved for this item, so its issue unit and pack size cannot change");

            p.Gst = Dec(S(r, "gstPercent"), err, "GST");
            if (p.Gst is < 0 or > 40) err.Add("GST must be 0 to 40%");
            if (old is null && p.Gst is null && p.CategoryId is { } cid) p.Gst = cats.First(x => x.Id == cid).Gst;
            if (old is null && p.Gst is null) err.Add("Enter the GST %");
            p.Hsn = S(r, "hsnCode");
            if (p.Hsn is not null && !Regex.IsMatch(p.Hsn, @"^\d{4}(\d{2}){0,2}$")) err.Add("HSN code is 4, 6 or 8 digits");
            p.Sch = S(r, "scheduleCode")?.ToUpperInvariant();
            if (p.Sch is not null && !InList("DRUG_SCHEDULE", p.Sch)) err.Add($"Schedule '{p.Sch}' is not in the list");
            p.Form = S(r, "formCode")?.ToUpperInvariant();
            if (p.Form is not null && !InList("ITEM_FORM", p.Form)) err.Add($"Form '{p.Form}' is not in the list");
            p.Route = S(r, "routeCode")?.ToUpperInvariant();
            if (p.Route is not null && !InList("MED_ROUTE", p.Route)) err.Add($"Route '{p.Route}' is not in the list");
            p.Head = S(r, "billHeadCode")?.ToUpperInvariant();
            if (p.Head is not null && !InList("BILL_HEAD", p.Head)) err.Add($"Billing head '{p.Head}' is not in the list");
            p.Brand = One(S(r, "brandType"), new[] { "BRAND", "GENERIC", "MONOPOLY" }, "Brand type: BRAND, GENERIC or MONOPOLY", err);
            p.Status = One(S(r, "itemStatus"), ItemStatuses, "Status: ACTIVE, NO_PURCHASE, QUARANTINE or INACTIVE", err);
            p.Basis = One(S(r, "salePriceBasis"), new[] { "MRP", "MARGIN" }, "Sale price basis: MRP or MARGIN", err);
            p.Storage = One(S(r, "storageType"), new[] { "NORMAL", "COLD", "WARM" }, "Storage: NORMAL, COLD or WARM", err);
            p.Margin = Dec(S(r, "marginPercent"), err, "Margin"); if (p.Margin is < 0 or > 1000) err.Add("Margin must be 0 to 1000%");
            if (p.Basis == "MARGIN" && p.Margin is null) err.Add("Enter the margin % for a MARGIN sale price");
            p.OpDisc = Dec(S(r, "opDiscountPercent"), err, "OP discount"); if (p.OpDisc is < 0 or > 100) err.Add("OP discount must be 0 to 100%");
            p.IpDisc = Dec(S(r, "ipDiscountPercent"), err, "IP discount"); if (p.IpDisc is < 0 or > 100) err.Add("IP discount must be 0 to 100%");
            p.Rol = Dec(S(r, "reorderLevel"), err, "Reorder level"); p.Min = Dec(S(r, "minLevel"), err, "Minimum"); p.Max = Dec(S(r, "maxLevel"), err, "Maximum");
            if (p.Rol < 0 || p.Min < 0 || p.Max < 0) err.Add("Levels cannot be below 0");
            if (p.Min is { } mn && p.Max is { } mx && mx < mn) err.Add("Maximum is below the minimum");
            p.Shelf = Int(S(r, "minShelfLifeDays"), "minShelfLifeDays", err); if (p.Shelf is < 0 or > 3650) err.Add("Shelf life days: 0 to 3650");
            p.Block = Int(S(r, "saleBlockDays"), "saleBlockDays", err); if (p.Block is < 0 or > 3650) err.Add("Sale block days: 0 to 3650");
            p.Batch = Yn(S(r, "batchControl"), "batchControl", err); p.Expiry = Yn(S(r, "expiryControl"), "expiryControl", err);
            p.Sale = Yn(S(r, "isSaleable"), "isSaleable", err); p.Returnable = Yn(S(r, "isReturnable"), "isReturnable", err);
            if (old is null && p.CategoryId is { } c2) { var k = cats.First(x => x.Id == c2); p.Batch ??= k.BatchControl; p.Expiry ??= k.ExpiryControl; }
            p.Generic = Clean(S(r, "genericName"), 250);
            p.Manufacturer = Clean(S(r, "manufacturer"), 150);
            p.Strength = Clean(S(r, "strength"), 60);
            p.Remarks = Clean(S(r, "remarks"), 300);

            if (err.Count > 0) { results.Add(new ImportRow(rowNo, old?.Code ?? code, p.Name ?? old?.Name, "refused", string.Join("; ", err))); continue; }
            plans.Add(p);
            results.Add(new ImportRow(rowNo, old?.Code, p.Name ?? old?.Name, old is null ? (dry ? "will add" : "added") : (dry ? "will update" : "updated"), null));
        }
        var added = plans.Count(x => x.Old is null);
        var updated = plans.Count - added;
        if (dry || plans.Count == 0) return new ImportResult(added, updated, results.Count(x => x.Result == "refused"), results);

        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await c.ExecuteAsync("EXEC sp_getapplock @Resource = 'scm.ItemImport', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 60000", transaction: tx);

        // item groups that are not there yet
        groups = await GroupPaths(c, tx);
        foreach (var path in plans.Where(x => x.GroupId is null && x.GroupPath is not null).Select(x => x.GroupPath!).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            int? parent = null; var sofar = "";
            var parts = path.Split(" > ");
            for (var l = 0; l < parts.Length; l++)
            {
                sofar = l == 0 ? parts[0] : sofar + " > " + parts[l];
                if (groups.TryGetValue(sofar, out var gid)) { parent = gid; continue; }
                var gcode = await NextCode(c, tx, "scm.ItemGroup", "IG", 4);
                parent = await c.ExecuteScalarAsync<int>(@"INSERT scm.ItemGroup (ParentId, GroupLevel, Code, Name, SortOrder, IsActive, CreatedBy)
                    OUTPUT INSERTED.GroupId VALUES (@parent, @level, @gcode, @name, 100, 1, @by)", new { parent, level = l + 1, gcode, name = parts[l], by }, tx);
                groups[sofar] = parent.Value;
                await Audit(c, tx, "ItemGroup", gcode, "C", null, new { name = parts[l], parent, source = "item import" }, by);
            }
        }
        foreach (var p in plans.Where(x => x.GroupId is null && x.GroupPath is not null)) p.GroupId = groups[p.GroupPath!];

        // manufacturers and generics that are not there yet
        var mfrs = await EnsureNames(c, tx, "scm.Manufacturer", "ManufacturerId", "MFR", 4, plans.Select(x => x.Manufacturer), by, null);
        var gens = await EnsureNames(c, tx, "scm.Generic", "GenericId", "GEN", 4, plans.Select(x => x.Generic), by,
            plans.Where(x => x.Generic is not null).GroupBy(x => x.Generic!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => (g.First().Hsn, g.First().Gst), StringComparer.OrdinalIgnoreCase));

        // new items, in one go
        var adds = plans.Where(x => x.Old is null).ToList();
        if (adds.Count > 0)
        {
            var n = await c.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(TRY_CAST(SUBSTRING(Code, 4, 12) AS int)), 0) FROM scm.Item WITH (UPDLOCK, HOLDLOCK) WHERE Code LIKE 'ITM[0-9]%'", transaction: tx);
            var t = new DataTable();
            foreach (var (col, type) in new (string, Type)[] {
                ("Code", typeof(string)), ("Name", typeof(string)), ("GenericName", typeof(string)), ("CategoryId", typeof(int)), ("ManufacturerId", typeof(int)), ("HsnCode", typeof(string)),
                ("GstPercent", typeof(decimal)), ("PurchaseUom", typeof(string)), ("PackSize", typeof(int)), ("IssueUom", typeof(string)), ("BatchControl", typeof(bool)), ("ExpiryControl", typeof(bool)),
                ("ScheduleCode", typeof(string)), ("IsColdChain", typeof(bool)), ("IsSaleable", typeof(bool)), ("ReorderLevel", typeof(decimal)), ("MinLevel", typeof(decimal)), ("MaxLevel", typeof(decimal)),
                ("Remarks", typeof(string)), ("IsActive", typeof(bool)), ("CreatedBy", typeof(string)), ("GenericId", typeof(int)), ("FormCode", typeof(string)), ("ManualCode", typeof(string)),
                ("Strength", typeof(string)), ("RouteCode", typeof(string)), ("ItemStatus", typeof(string)), ("BrandType", typeof(string)), ("SalePriceBasis", typeof(string)),
                ("MarginPercent", typeof(decimal)), ("OpDiscountPercent", typeof(decimal)), ("IpDiscountPercent", typeof(decimal)), ("StorageType", typeof(string)),
                ("MinShelfLifeDays", typeof(short)), ("SaleBlockDays", typeof(short)), ("IsReturnable", typeof(bool)), ("BillHeadCode", typeof(string)), ("ItemGroupId", typeof(int)) })
                t.Columns.Add(col, type);
            object V(object? x) => x ?? DBNull.Value;
            foreach (var p in adds)
            {
                var status = p.Status ?? "ACTIVE";
                var storage = p.Storage ?? "NORMAL";
                t.Rows.Add($"ITM{++n:D6}", p.Name, V(p.Generic), p.CategoryId, V(p.Manufacturer is null ? null : mfrs[p.Manufacturer]), V(p.Hsn), p.Gst, p.Pu, p.Pack ?? 1, p.Iu,
                    p.Batch ?? true, p.Expiry ?? true, V(p.Sch), storage == "COLD", p.Sale ?? true, V(p.Rol), V(p.Min), V(p.Max), V(p.Remarks), status != "INACTIVE", by,
                    V(p.Generic is null ? null : gens[p.Generic]), V(p.Form), V(p.Manual), V(p.Strength), V(p.Route), status, V(p.Brand), p.Basis ?? "MRP",
                    V(p.Margin), V(p.OpDisc), V(p.IpDisc), storage, V(p.Shelf is null ? null : (short?)p.Shelf), V(p.Block is null ? null : (short?)p.Block), p.Returnable ?? true, V(p.Head), p.GroupId);
            }
            using var bulk = new SqlBulkCopy(c, SqlBulkCopyOptions.CheckConstraints | SqlBulkCopyOptions.FireTriggers, tx) { DestinationTableName = "scm.Item", BatchSize = 2000, BulkCopyTimeout = 300 };
            foreach (DataColumn col in t.Columns) bulk.ColumnMappings.Add(col.ColumnName, col.ColumnName);
            await bulk.WriteToServerAsync(t);
        }

        // changes to items that are there, only the columns given
        foreach (var p in plans.Where(x => x.Old is not null))
        {
            var set = new List<string>();
            var a = new DynamicParameters();
            void Put(string col, object? v) { if (v is null) return; set.Add($"{col} = @{col}"); a.Add(col, v); }
            Put("Name", p.Name); Put("GenericName", p.Generic); Put("CategoryId", p.CategoryId); Put("ItemGroupId", p.GroupId);
            Put("ManufacturerId", p.Manufacturer is null ? null : mfrs[p.Manufacturer]); Put("GenericId", p.Generic is null ? null : gens[p.Generic]);
            Put("PurchaseUom", p.Pu); Put("PackSize", p.Pack); Put("IssueUom", p.Iu); Put("GstPercent", p.Gst); Put("HsnCode", p.Hsn); Put("ScheduleCode", p.Sch);
            Put("FormCode", p.Form); Put("Strength", p.Strength); Put("RouteCode", p.Route); Put("BrandType", p.Brand); Put("SalePriceBasis", p.Basis);
            Put("MarginPercent", p.Margin); Put("OpDiscountPercent", p.OpDisc); Put("IpDiscountPercent", p.IpDisc); Put("StorageType", p.Storage);
            if (p.Storage is not null) Put("IsColdChain", p.Storage == "COLD");
            Put("BatchControl", p.Batch); Put("ExpiryControl", p.Expiry); Put("IsSaleable", p.Sale); Put("IsReturnable", p.Returnable);
            Put("ReorderLevel", p.Rol); Put("MinLevel", p.Min); Put("MaxLevel", p.Max); Put("MinShelfLifeDays", p.Shelf); Put("SaleBlockDays", p.Block);
            Put("BillHeadCode", p.Head); Put("ManualCode", p.Manual); Put("Remarks", p.Remarks);
            if (p.Status is not null) { Put("ItemStatus", p.Status); Put("IsActive", p.Status != "INACTIVE"); }
            if (set.Count == 0) continue;
            a.Add("id", p.Old!.ItemId); a.Add("by", by);
            await c.ExecuteAsync($"UPDATE scm.Item SET {string.Join(", ", set)}, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ItemId = @id", a, tx);
            await Audit(c, tx, "Item", p.Old.Code, "U", null, new { source = "item import", row = p.Row, columns = set.Select(x => x.Split(' ')[0]) }, by);
        }
        if (adds.Count > 0)
            await Audit(c, tx, "ItemImport", DateTime.UtcNow.ToString("yyyyMMddHHmmssfff"), "C", null, new { added = adds.Count, rows = $"{first}-{first + rows.Count - 1}" }, by);
        await tx.CommitAsync();

        // the codes given to the new items, for the result
        if (adds.Count > 0)
        {
            var newCodes = (await c.QueryAsync<(string Name, string Code)>("SELECT Name, Code FROM scm.Item WHERE Name IN (SELECT value FROM OPENJSON(@j))",
                new { j = JsonSerializer.Serialize(adds.Select(x => x.Name)) })).ToDictionary(x => x.Name, x => x.Code, StringComparer.OrdinalIgnoreCase);
            results = results.Select(x => x.Result == "added" && x.Name is not null && newCodes.TryGetValue(x.Name, out var nc) ? x with { Code = nc } : x).ToList();
        }
        return new ImportResult(added, updated, results.Count(x => x.Result == "refused"), results);
    }

    /// <summary>Ids of the names in a master (manufacturers, generics), adding the ones that are missing. extra: HSN and GST for new generics.</summary>
    private static async Task<Dictionary<string, int>> EnsureNames(SqlConnection c, SqlTransaction tx, string table, string idCol, string prefix, int digits,
        IEnumerable<string?> names, string by, Dictionary<string, (string? Hsn, decimal? Gst)>? extra)
    {
        var want = names.Where(x => x is not null).Select(x => x!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var have = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (want.Count == 0) return have;
        foreach (var x in await c.QueryAsync<(string Name, int Id)>($"SELECT Name, {idCol} FROM {table} WHERE Name IN (SELECT value FROM OPENJSON(@j))", new { j = JsonSerializer.Serialize(want) }, tx))
            have[x.Name] = x.Id;
        var missing = want.Where(x => !have.ContainsKey(x)).ToList();
        if (missing.Count == 0) return have;
        var n = await c.ExecuteScalarAsync<int>($"SELECT ISNULL(MAX(TRY_CAST(SUBSTRING(Code, {prefix.Length + 1}, 12) AS int)), 0) FROM {table} WITH (UPDLOCK, HOLDLOCK) WHERE Code LIKE '{prefix}[0-9]%'", transaction: tx);
        var t = new DataTable();
        t.Columns.Add("Code", typeof(string)); t.Columns.Add("Name", typeof(string)); t.Columns.Add("IsActive", typeof(bool)); t.Columns.Add("CreatedBy", typeof(string));
        if (extra is not null) { t.Columns.Add("HsnCode", typeof(string)); t.Columns.Add("GstPercent", typeof(decimal)); }
        foreach (var m in missing)
        {
            var code = prefix + (++n).ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');
            if (extra is null) t.Rows.Add(code, m, true, by);
            else { extra.TryGetValue(m, out var e); t.Rows.Add(code, m, true, by, (object?)e.Hsn ?? DBNull.Value, (object?)e.Gst ?? DBNull.Value); }
        }
        using (var bulk = new SqlBulkCopy(c, SqlBulkCopyOptions.CheckConstraints, tx) { DestinationTableName = table, BulkCopyTimeout = 300 })
        {
            foreach (DataColumn col in t.Columns) bulk.ColumnMappings.Add(col.ColumnName, col.ColumnName);
            await bulk.WriteToServerAsync(t);
        }
        foreach (var x in await c.QueryAsync<(string Name, int Id)>($"SELECT Name, {idCol} FROM {table} WHERE Name IN (SELECT value FROM OPENJSON(@j))", new { j = JsonSerializer.Serialize(missing) }, tx))
            have[x.Name] = x.Id;
        return have;
    }

    private static int? Int(string? s, string field, List<string> err)
    {
        if (s is null) return null;
        if (int.TryParse(s.Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) return v;
        if (decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d == Math.Floor(d)) return (int)d;
        err.Add($"{field}: '{s}' is not a whole number"); return null;
    }
    private static decimal? Dec(string? s, List<string> err, string label)
    {
        if (s is null) return null;
        if (decimal.TryParse(s.Replace(",", "").Replace("%", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out var v)) return v;
        err.Add($"{label}: '{s}' is not a number"); return null;
    }
    private static bool? Yn(string? s, string field, List<string> err) => s?.Trim().ToUpperInvariant() switch
    {
        null => null,
        "Y" or "YES" or "TRUE" or "1" => true,
        "N" or "NO" or "FALSE" or "0" => false,
        _ => Fail(err, $"{field}: use Y or N")
    };
    private static bool? Fail(List<string> err, string m) { err.Add(m); return null; }
    private static string? One(string? s, string[] allowed, string message, List<string> err)
    {
        if (s is null) return null;
        var u = s.Trim().ToUpperInvariant().Replace(' ', '_');
        if (allowed.Contains(u)) return u;
        err.Add(message); return null;
    }
}
