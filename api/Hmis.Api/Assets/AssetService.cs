using System.Data;
using System.Text.Json;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Assets;

/// <summary>Asset Management (change 039): teams, categories, the register, and assets received through Stores.</summary>
public sealed class AssetService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static readonly string[] Statuses = { "IN_USE", "IN_STORE", "UNDER_REPAIR", "OUT_OF_ORDER", "CONDEMNED" };
    private static readonly string[] Crit = { "HIGH", "MEDIUM", "LOW" };
    private readonly Db _db;
    private readonly int _off;
    public AssetService(Db db, IConfiguration cfg) { _db = db; _off = cfg.GetValue("Hospital:UtcOffsetMinutes", 330); }
    internal DateTime LocalNow => DateTime.UtcNow.AddMinutes(_off);
    internal DateOnly Today => DateOnly.FromDateTime(LocalNow);
    internal string FinancialYear { get { var n = LocalNow; var s = n.Month >= 4 ? n.Year : n.Year - 1; return $"{s % 100:D2}-{(s + 1) % 100:D2}"; } }

    internal static ValidationFailed Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = new[] { message } });
    internal static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }

    internal static async Task<int> NextNumber(SqlConnection c, IDbTransaction tx, int facilityId, string kind, string period)
    {
        var p = new DynamicParameters();
        p.Add("@FacilityId", facilityId); p.Add("@Kind", kind); p.Add("@Period", period);
        p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
        await c.ExecuteAsync("bill.usp_NextNumber", p, tx, commandType: CommandType.StoredProcedure);
        return p.Get<int>("@Number");
    }
    internal static Task Audit(SqlConnection c, IDbTransaction tx, string entity, string key, string action, object? oldV, object? newV, string by) =>
        c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, OldValues, NewValues, ChangedBy) VALUES (@entity, @key, @action, @o, @n, @by)",
            new { entity, key, action, by, o = oldV is null ? null : JsonSerializer.Serialize(oldV, Json), n = newV is null ? null : JsonSerializer.Serialize(newV, Json) }, tx);
    internal static Task Event(SqlConnection c, IDbTransaction tx, long assetId, string kind, string text, long? ticketId, string by) =>
        c.ExecuteAsync("INSERT ast.AssetEvent (AssetId, Kind, Text, TicketId, By_) VALUES (@assetId, @kind, @text, @ticketId, @by)",
            new { assetId, kind, text = text.Length > 500 ? text[..500] : text, ticketId, by }, tx);

    // ================================================================ teams and categories

    public async Task<object> SetupAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var verticals = await c.QueryAsync<VerticalDto>(@"SELECT v.Code, v.Name, v.Description, v.SortOrder AS Sort, v.IsActive AS Active,
                (SELECT COUNT(*) FROM ast.Asset a JOIN ast.Category k ON k.CategoryId = a.CategoryId WHERE k.VerticalCode = v.Code AND a.FacilityId = @facilityId AND a.Status <> 'CONDEMNED') AS Assets,
                (SELECT COUNT(*) FROM mnt.Ticket t WHERE t.VerticalCode = v.Code AND t.FacilityId = @facilityId AND t.Status NOT IN ('RESOLVED', 'CLOSED', 'CANCELLED')) AS OpenTickets
            FROM ast.Vertical v ORDER BY v.SortOrder, v.Name", new { facilityId });
        var categories = await c.QueryAsync<AssetCategoryDto>(@"SELECT k.CategoryId AS Id, k.VerticalCode, v.Name AS VerticalName, k.Name, k.PpmMonths, k.LifeYears, k.Criticality, k.IsActive AS Active,
                (SELECT COUNT(*) FROM ast.Asset a WHERE a.CategoryId = k.CategoryId AND a.FacilityId = @facilityId) AS Assets
            FROM ast.Category k JOIN ast.Vertical v ON v.Code = k.VerticalCode ORDER BY v.SortOrder, k.Name", new { facilityId });
        var departments = await c.QueryAsync("SELECT DepartmentId AS id, Name AS name FROM core.Department WHERE FacilityId = @facilityId AND IsActive = 1 ORDER BY Name", new { facilityId });
        var stores = await c.QueryAsync("SELECT StoreId AS id, Name AS name FROM scm.Store WHERE FacilityId = @facilityId AND IsActive = 1 ORDER BY Name", new { facilityId });
        var names = await NamesQuery(c, facilityId, null);
        return new { verticals, categories, departments, stores, names };
    }

    // ================================================================ asset names (change 062)

    private static Task<IEnumerable<AssetNameDto>> NamesQuery(SqlConnection c, int facilityId, int? id, IDbTransaction? tx = null) =>
        c.QueryAsync<AssetNameDto>(@"SELECT n.AssetNameId AS Id, n.CategoryId, n.Name, n.IsActive AS Active,
                (SELECT COUNT(*) FROM ast.Asset a WHERE a.CategoryId = n.CategoryId AND a.TypeName = n.Name AND a.FacilityId = @facilityId AND a.ParentAssetId IS NULL) AS Assets
            FROM ast.AssetName n WHERE (@id IS NULL OR n.AssetNameId = @id) ORDER BY n.CategoryId, n.Name", new { facilityId, id }, tx);

    /// <summary>The next running number of a category in the unit (change 063).</summary>
    private static Task<int> NextInCategory(SqlConnection c, IDbTransaction tx, int facilityId, int categoryId) =>
        c.ExecuteScalarAsync<int>(@"IF NOT EXISTS (SELECT 1 FROM ast.CategoryCounter WITH (UPDLOCK, HOLDLOCK) WHERE FacilityId = @facilityId AND CategoryId = @categoryId)
                INSERT ast.CategoryCounter (FacilityId, CategoryId, LastNo) VALUES (@facilityId, @categoryId, 0);
            UPDATE ast.CategoryCounter SET LastNo = LastNo + 1 OUTPUT INSERTED.LastNo WHERE FacilityId = @facilityId AND CategoryId = @categoryId;",
            new { facilityId, categoryId }, tx);

    /// <summary>Adds or changes a name. Renaming also renames the assets that carry the old name in that category.</summary>
    public async Task<AssetNameDto> SaveNameAsync(int? id, AssetNameEdit b, int facilityId, string by)
    {
        var name = Clean(b.Name, 150);
        if (name is null || name.Length < 2) throw Invalid("name", "Enter the asset type");
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        (int CategoryId, string? Name) old = default;
        if (id is not null) old = await c.QuerySingleOrDefaultAsync<(int CategoryId, string? Name)>("SELECT CategoryId, Name FROM ast.AssetName WITH (UPDLOCK) WHERE AssetNameId = @id", new { id }, tx);
        if (id is not null && old.Name is null) throw new NotFound("Asset name not found");
        var cat = id is null ? b.CategoryId ?? 0 : old.CategoryId;
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ast.Category WHERE CategoryId = @cat", new { cat }, tx) == 0) throw Invalid("categoryId", "Choose the category");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ast.AssetName WHERE CategoryId = @cat AND Name = @name AND (@id IS NULL OR AssetNameId <> @id)", new { cat, name, id }, tx) > 0)
            throw Invalid("name", $"'{name}' is already in this category");
        var renamed = 0;
        if (id is null)
            id = await c.ExecuteScalarAsync<int>("INSERT ast.AssetName (CategoryId, Name, IsActive, CreatedBy) OUTPUT INSERTED.AssetNameId VALUES (@cat, @name, @active, @by)",
                new { cat, name, active = b.Active ?? true, by }, tx);
        else
        {
            await c.ExecuteAsync("UPDATE ast.AssetName SET Name = @name, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE AssetNameId = @id",
                new { id, name, active = b.Active ?? true, by }, tx);
            if (!string.Equals(old.Name, name, StringComparison.Ordinal))
                renamed = await c.ExecuteAsync("UPDATE ast.Asset SET TypeName = @name, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE CategoryId = @cat AND TypeName = @oldName AND ParentAssetId IS NULL",
                    new { name, by, cat, oldName = old.Name }, tx);
        }
        await Audit(c, tx, "AssetName", id.Value.ToString(), old.Name is null ? "C" : "U", old.Name is null ? null : new { name = old.Name }, new { name, b.Active, renamedAssets = renamed }, by);
        await tx.CommitAsync();
        return (await NamesQuery(c, facilityId, id)).Single();
    }

    public async Task<VerticalDto> SaveVerticalAsync(string? code, VerticalDto b, string by)
    {
        var v = new VerticalDto { Code = (code ?? b.Code ?? "").Trim().ToUpperInvariant(), Name = (b.Name ?? "").Trim(), Description = Clean(b.Description, 200), Sort = b.Sort, Active = b.Active };
        if (!System.Text.RegularExpressions.Regex.IsMatch(v.Code, "^[A-Z][A-Z0-9_]{1,9}$")) throw Invalid("code", "Use 2 to 10 capital letters or digits");
        if (v.Name.Length is < 2 or > 80) throw Invalid("name", "Enter the name");
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var exists = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ast.Vertical WHERE Code = @Code", new { v.Code }, tx) > 0;
        if (code is null && exists) throw Invalid("code", $"{v.Code} is already used");
        if (code is not null && !exists) throw new NotFound("Team not found");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ast.Vertical WHERE Name = @Name AND Code <> @Code", new { v.Name, v.Code }, tx) > 0) throw Invalid("name", "That name is already used");
        if (code is null)
        {
            await c.ExecuteAsync("INSERT ast.Vertical (Code, Name, Description, SortOrder, IsActive, CreatedBy) VALUES (@Code, @Name, @Description, @Sort, @Active, @by)", new { v.Code, v.Name, v.Description, v.Sort, v.Active, by }, tx);
            // every team gets the standard response times; change them in the set-up
            await c.ExecuteAsync(@"INSERT mnt.Sla (VerticalCode, Priority, RespondMinutes, ResolveMinutes)
                SELECT @Code, p, r, f FROM (VALUES ('P1', 15, 240), ('P2', 60, 480), ('P3', 240, 1440), ('P4', 1440, 4320)) x (p, r, f)", new { v.Code }, tx);
        }
        else await c.ExecuteAsync("UPDATE ast.Vertical SET Name = @Name, Description = @Description, SortOrder = @Sort, IsActive = @Active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE Code = @Code",
            new { v.Code, v.Name, v.Description, v.Sort, v.Active, by }, tx);
        await Audit(c, tx, "AssetTeam", v.Code, code is null ? "C" : "U", null, new { v.Name, v.Active }, by);
        await tx.CommitAsync();
        return v;
    }

    public async Task<AssetCategoryDto> SaveCategoryAsync(int? id, AssetCategoryDto b, string by)
    {
        var k = new AssetCategoryDto { VerticalCode = (b.VerticalCode ?? "").Trim().ToUpperInvariant(), Name = (b.Name ?? "").Trim(), PpmMonths = b.PpmMonths, LifeYears = b.LifeYears,
            Criticality = (b.Criticality ?? "MEDIUM").ToUpperInvariant(), Active = b.Active };
        if (k.Name.Length is < 2 or > 100) throw Invalid("name", "Enter the name");
        if (k.PpmMonths is not null and not (>= 1 and <= 60)) throw Invalid("ppmMonths", "Every 1 to 60 months, or empty for none");
        if (k.LifeYears is not null and not (>= 1 and <= 50)) throw Invalid("lifeYears", "1 to 50 years");
        if (!Crit.Contains(k.Criticality)) throw Invalid("criticality", "Choose high, medium or low");
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ast.Vertical WHERE Code = @VerticalCode", new { k.VerticalCode }, tx) == 0) throw Invalid("verticalCode", "Choose the team");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ast.Category WHERE Name = @Name AND (@id IS NULL OR CategoryId <> @id)", new { k.Name, id }, tx) > 0) throw Invalid("name", "That name is already used");
        var args = new { id, k.VerticalCode, k.Name, k.PpmMonths, k.LifeYears, k.Criticality, k.Active, by };
        // Renamed: its assets' names ("<category> <number>", change 063) follow.
        var oldName = id is null ? null : await c.ExecuteScalarAsync<string?>("SELECT Name FROM ast.Category WHERE CategoryId = @id", new { id }, tx);
        if (oldName is not null && oldName != k.Name)
            await c.ExecuteAsync(@"UPDATE ast.Asset SET Name = @Name + SUBSTRING(Name, LEN(@oldName) + 1, 20), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                 WHERE CategoryId = @id AND ParentAssetId IS NULL AND LEFT(Name, LEN(@oldName) + 1) = @oldName + N' '
                   AND ISNUMERIC(SUBSTRING(Name, LEN(@oldName) + 2, 20)) = 1", new { k.Name, oldName, id, by }, tx);
        if (id is null)
            id = await c.ExecuteScalarAsync<int>(@"INSERT ast.Category (VerticalCode, Name, PpmMonths, LifeYears, Criticality, IsActive, CreatedBy) OUTPUT INSERTED.CategoryId
                VALUES (@VerticalCode, @Name, @PpmMonths, @LifeYears, @Criticality, @Active, @by)", args, tx);
        else if (await c.ExecuteAsync(@"UPDATE ast.Category SET VerticalCode = @VerticalCode, Name = @Name, PpmMonths = @PpmMonths, LifeYears = @LifeYears, Criticality = @Criticality,
                IsActive = @Active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE CategoryId = @id", args, tx) == 0) throw new NotFound("Category not found");
        await Audit(c, tx, "AssetCategory", id.Value.ToString(), b.Id == 0 ? "C" : "U", null, new { k.Name, k.VerticalCode, k.PpmMonths, k.Active }, by);
        await tx.CommitAsync();
        k.Id = id.Value;
        return k;
    }

    // ================================================================ the register

    internal const string AssetSql = @"
        SELECT a.AssetId AS Id, a.AssetNo, a.CategoryId, k.Name AS CategoryName, k.VerticalCode, v.Name AS VerticalName, a.Name, a.TypeName, a.Make, a.Model, a.SerialNo, a.TagNo,
               a.ItemId, i.Name AS ItemName, a.StockTxnId, x.RefNo AS StockRefNo, a.DepartmentId, d.Name AS DepartmentName, a.Location, a.Custodian, a.Status, a.Criticality,
               a.PurchaseDate, a.InstallDate, a.Cost, a.SupplierId, s.Name AS SupplierName, a.WarrantyTill, a.ContractType, a.ContractVendorId, cv.Name AS ContractVendorName,
               a.ContractNo, a.ContractFrom, a.ContractTill, a.ContractCost, a.PpmMonths, a.LastPpmDate, a.NextPpmDue, a.Remarks,
               (SELECT COUNT(*) FROM mnt.Ticket t WHERE t.AssetId = a.AssetId AND t.Status NOT IN ('RESOLVED', 'CLOSED', 'CANCELLED')) AS OpenTickets,
               ISNULL(a.UpdatedAt, a.CreatedAt) AS UpdatedAt, ISNULL(a.UpdatedBy, a.CreatedBy) AS UpdatedBy,
               a.ParentAssetId, pa.AssetNo AS ParentAssetNo, pa.Name AS ParentName, a.StoreId, st.Name AS StoreName,
               (SELECT COUNT(*) FROM ast.Asset ch WHERE ch.ParentAssetId = a.AssetId) AS PartCount
          FROM ast.Asset a JOIN ast.Category k ON k.CategoryId = a.CategoryId JOIN ast.Vertical v ON v.Code = k.VerticalCode
          LEFT JOIN ast.Asset pa ON pa.AssetId = a.ParentAssetId LEFT JOIN scm.Store st ON st.StoreId = a.StoreId
          LEFT JOIN core.Department d ON d.DepartmentId = a.DepartmentId LEFT JOIN scm.Item i ON i.ItemId = a.ItemId
          LEFT JOIN scm.StockTxn x ON x.TxnId = a.StockTxnId LEFT JOIN scm.Vendor s ON s.VendorId = a.SupplierId LEFT JOIN scm.Vendor cv ON cv.VendorId = a.ContractVendorId";

    /// <param name="due">ppm: maintenance due in 30 days; contract: AMC / CMC or warranty ending in 60 days; down: out of order or under repair.</param>
    public async Task<IEnumerable<AssetDto>> ListAsync(int facilityId, string? q, string? vertical, int? categoryId, int? departmentId, string? status, string? due, int limit)
    {
        await using var c = await _db.OpenAsync();
        var today = Today;
        return await c.QueryAsync<AssetDto>($@"SELECT TOP (@limit) * FROM ({AssetSql}
             WHERE a.FacilityId = @facilityId
               AND (@q IS NULL OR a.AssetNo LIKE '%' + @q + '%' OR a.Name LIKE '%' + @q + '%' OR a.TypeName LIKE '%' + @q + '%' OR a.SerialNo LIKE '%' + @q + '%' OR a.TagNo LIKE '%' + @q + '%'
                    OR a.Model LIKE '%' + @q + '%' OR a.Make LIKE '%' + @q + '%' OR a.Location LIKE '%' + @q + '%' OR a.Custodian LIKE '%' + @q + '%')
               AND (@vertical IS NULL OR k.VerticalCode = @vertical) AND (@categoryId IS NULL OR a.CategoryId = @categoryId)
               AND (@departmentId IS NULL OR a.DepartmentId = @departmentId)
               AND (@status IS NULL OR a.Status = @status) AND (@status IS NOT NULL OR a.Status <> 'CONDEMNED')
               AND (@due IS NULL
                    OR (@due = 'ppm' AND a.NextPpmDue <= DATEADD(day, 30, @today))
                    OR (@due = 'contract' AND ((a.ContractTill BETWEEN @today AND DATEADD(day, 60, @today)) OR (a.WarrantyTill BETWEEN @today AND DATEADD(day, 60, @today))))
                    OR (@due = 'down' AND a.Status IN ('OUT_OF_ORDER', 'UNDER_REPAIR')))) z
             ORDER BY z.AssetNo DESC",
            new { facilityId, q = Clean(q, 60), vertical = Clean(vertical, 10)?.ToUpperInvariant(), categoryId, departmentId, status = Clean(status, 12)?.ToUpperInvariant(),
                  due = Clean(due, 10), today = today.ToDateTime(TimeOnly.MinValue), limit = Math.Clamp(limit, 1, 2000) });
    }

    /// <summary>For raising a complaint: any signed-in user can find an asset of the unit by number, serial, name or place.</summary>
    public async Task<IEnumerable<AssetLookupRow>> LookupAsync(int facilityId, string? q)
    {
        var t = Clean(q, 60);
        if (t is null || t.Length < 2) return Array.Empty<AssetLookupRow>();
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<AssetLookupRow>(@"SELECT TOP (20) a.AssetId AS Id, a.AssetNo, a.Name, a.SerialNo, k.Name AS CategoryName, k.VerticalCode, d.Name AS DepartmentName, a.Location, a.Status, a.DepartmentId
            FROM ast.Asset a JOIN ast.Category k ON k.CategoryId = a.CategoryId LEFT JOIN core.Department d ON d.DepartmentId = a.DepartmentId
           WHERE a.FacilityId = @facilityId AND a.Status <> 'CONDEMNED'
             AND (a.AssetNo LIKE '%' + @t + '%' OR a.SerialNo LIKE @t + '%' OR a.TagNo LIKE @t + '%' OR a.Name LIKE '%' + @t + '%' OR a.TypeName LIKE '%' + @t + '%' OR a.Location LIKE '%' + @t + '%')
           ORDER BY CASE WHEN a.AssetNo = @t OR a.TagNo = @t OR a.SerialNo = @t THEN 0 ELSE 1 END, a.AssetNo DESC", new { facilityId, t });
    }

    public async Task<AssetDto> OneAsync(long? id, string? no, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var a = await c.QuerySingleOrDefaultAsync<AssetDto>(AssetSql + " WHERE a.FacilityId = @facilityId AND (a.AssetId = @id OR a.AssetNo = @no)",
            new { facilityId, id = id ?? -1, no = (no ?? "").Trim().ToUpperInvariant() }) ?? throw new NotFound("Asset not found");
        a.Events = (await c.QueryAsync<AssetEventDto>("SELECT TOP (100) At, Kind, Text, TicketId, By_ AS [By] FROM ast.AssetEvent WHERE AssetId = @Id ORDER BY At DESC", new { a.Id })).ToList();
        a.Tickets = (await c.QueryAsync<TicketListRow>(MaintService.ListSql + " WHERE t.AssetId = @Id ORDER BY t.RaisedAt DESC", new { a.Id })).ToList();
        a.SparesValue = await c.ExecuteScalarAsync<decimal?>("SELECT SUM(p.Value) FROM mnt.TicketPart p JOIN mnt.Ticket t ON t.TicketId = p.TicketId WHERE t.AssetId = @Id", new { a.Id });
        a.Parts = (await c.QueryAsync<AssetPart>("SELECT AssetId AS Id, AssetNo, Name, Make, Model, SerialNo, Status FROM ast.Asset WHERE ParentAssetId = @Id ORDER BY AssetId", new { a.Id })).ToList();
        return a;
    }

    public async Task<AssetDto> SaveAsync(long? id, AssetDto b, int facilityId, string by)
    {
        var e = new Dictionary<string, string[]>();
        void Bad(string k, string m) => e.TryAdd(k, new[] { m });
        var a = new AssetDto
        {
            CategoryId = b.CategoryId, Name = (b.Name ?? "").Trim(), TypeName = Clean(b.TypeName, 150), Make = Clean(b.Make, 100), Model = Clean(b.Model, 100), SerialNo = Clean(b.SerialNo, 80)?.ToUpperInvariant(),
            TagNo = Clean(b.TagNo, 40), ItemId = b.ItemId, StockTxnId = b.StockTxnId, DepartmentId = b.DepartmentId, Location = Clean(b.Location, 150), Custodian = Clean(b.Custodian, 100),
            Status = (b.Status ?? "IN_USE").ToUpperInvariant(), Criticality = (b.Criticality ?? "MEDIUM").ToUpperInvariant(), PurchaseDate = b.PurchaseDate, InstallDate = b.InstallDate,
            Cost = b.Cost, SupplierId = b.SupplierId, WarrantyTill = b.WarrantyTill, ContractType = (b.ContractType ?? "NONE").ToUpperInvariant(), ContractVendorId = b.ContractVendorId,
            ContractNo = Clean(b.ContractNo, 60), ContractFrom = b.ContractFrom, ContractTill = b.ContractTill, ContractCost = b.ContractCost, PpmMonths = b.PpmMonths,
            LastPpmDate = b.LastPpmDate, NextPpmDue = b.NextPpmDue, Remarks = Clean(b.Remarks, 500), StoreId = b.StoreId
        };
        if (a.Status != "IN_STORE") a.StoreId = null;
        var parts = b.Parts;
        if (parts is not null)
        {
            if (parts.Count > 50) Bad("parts", "At most 50 parts and accessories");
            foreach (var (pt, i) in parts.Select((x, i) => (x, i)))
            {
                pt.Name = Clean(pt.Name, 150); pt.Make = Clean(pt.Make, 100); pt.Model = Clean(pt.Model, 100); pt.SerialNo = Clean(pt.SerialNo, 80)?.ToUpperInvariant();
                if (pt.Name is null || pt.Name.Length < 2) Bad("parts", $"Part {i + 1}: enter what it is (e.g. Monitor)");
                if (pt.Id is null && pt.Qty is not null and not (>= 1 and <= 20)) Bad("parts", $"Part {i + 1}: quantity 1 to 20");
                if (pt.Id is null && pt.Qty > 1 && pt.SerialNo is not null) Bad("parts", $"Part {i + 1}: a serial no. is for one piece; enter the pieces one by one");
            }
            var dupe = parts.Where(x => x.SerialNo is not null).GroupBy(x => x.SerialNo).FirstOrDefault(g => g.Count() > 1);
            if (dupe is not null) Bad("parts", $"Serial no. {dupe.Key} is entered twice");
        }
        if (a.Name.Length > 150) Bad("name", "The name is too long");
        if (!Statuses.Contains(a.Status)) Bad("status", "Choose the status");
        if (!Crit.Contains(a.Criticality)) Bad("criticality", "Choose high, medium or low");
        if (a.ContractType is not ("NONE" or "AMC" or "CMC")) Bad("contractType", "Choose none, AMC or CMC");
        if (a.ContractType == "NONE") { a.ContractVendorId = null; a.ContractNo = null; a.ContractFrom = null; a.ContractTill = null; a.ContractCost = null; }
        else
        {
            if (a.ContractVendorId is null) Bad("contractVendorId", "Choose the contract vendor");
            if (a.ContractTill is null) Bad("contractTill", "Enter when the contract ends");
            if (a.ContractFrom is { } f && a.ContractTill is { } t && t < f) Bad("contractTill", "The contract ends before it starts");
        }
        if (a.Cost is < 0) Bad("cost", "The cost cannot be negative");
        if (a.PurchaseDate > Today) Bad("purchaseDate", "The date cannot be in the future");
        if (a.PpmMonths is not null and not (>= 1 and <= 60)) Bad("ppmMonths", "Every 1 to 60 months, or empty for none");
        if (e.Count > 0) throw new ValidationFailed(e);

        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var cat = await c.QuerySingleOrDefaultAsync<(int Id, int? Ppm, bool Active, string Name)>("SELECT CategoryId, PpmMonths, IsActive, Name FROM ast.Category WHERE CategoryId = @CategoryId", new { a.CategoryId }, tx);
        if (cat.Id == 0 || (!cat.Active && id is null)) throw Invalid("categoryId", "Choose what kind of asset it is");
        // The name (change 063): a part keeps the name it is given; a main asset is called "<category> <number>",
        // numbered per category in the unit, and gets a new number when it moves to another category.
        (int CategoryId, string? Name, long? ParentAssetId) was = default;
        if (id is not null) was = await c.QuerySingleOrDefaultAsync<(int CategoryId, string? Name, long? ParentAssetId)>(
            "SELECT CategoryId, Name, ParentAssetId FROM ast.Asset WHERE AssetId = @id AND FacilityId = @facilityId", new { id, facilityId }, tx);
        if (was.ParentAssetId is not null)
        {
            if (a.Name.Length < 2) throw Invalid("name", "Enter what the part is");
            a.TypeName = null;
        }
        else if (id is not null && was.CategoryId == a.CategoryId && !string.IsNullOrEmpty(was.Name)) a.Name = was.Name;
        else a.Name = $"{cat.Name} {await NextInCategory(c, tx, facilityId, a.CategoryId):D3}";
        if (a.DepartmentId is { } dep && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE DepartmentId = @dep AND FacilityId = @facilityId", new { dep, facilityId }, tx) == 0)
            throw Invalid("departmentId", "Choose a department of this unit");
        if (a.StoreId is { } sid && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM scm.Store WHERE StoreId = @sid AND FacilityId = @facilityId", new { sid, facilityId }, tx) == 0)
            throw Invalid("storeId", "Choose a store of this unit");
        if (id is not null && parts is { Count: > 0 } && await c.ExecuteScalarAsync<long?>("SELECT ParentAssetId FROM ast.Asset WHERE AssetId = @id", new { id }, tx) is not null)
            throw Invalid("parts", "This is itself a part of another asset, so it cannot have parts of its own");
        if (a.SerialNo is not null && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ast.Asset WHERE SerialNo = @SerialNo AND ISNULL(ItemId, -1) = ISNULL(@ItemId, -1) AND ISNULL(Make, '') = ISNULL(@Make, '') AND (@id IS NULL OR AssetId <> @id)",
                new { a.SerialNo, a.ItemId, a.Make, id }, tx) > 0)
            throw Invalid("serialNo", $"Serial number {a.SerialNo} is already in the register");
        // A new asset type joins its category's list (changes 062, 063).
        if (a.TypeName is not null)
            await c.ExecuteAsync(@"IF NOT EXISTS (SELECT 1 FROM ast.AssetName WHERE CategoryId = @CategoryId AND Name = @TypeName)
                INSERT ast.AssetName (CategoryId, Name, CreatedBy) VALUES (@CategoryId, @TypeName, @by)", new { a.CategoryId, a.TypeName, by }, tx);
        // Without a date of its own, maintenance falls due a full interval after the last one, the installation or today.
        a.PpmMonths ??= id is null ? cat.Ppm : null;
        if (a.PpmMonths is { } pm && a.NextPpmDue is null) a.NextPpmDue = (a.LastPpmDate ?? a.InstallDate ?? Today).AddMonths(pm);
        if (a.PpmMonths is null) a.NextPpmDue = null;
        if (a.Status == "CONDEMNED") a.NextPpmDue = null;

        var p = new DynamicParameters(new
        {
            facilityId, a.CategoryId, a.Name, a.TypeName, a.Make, a.Model, a.SerialNo, a.TagNo, a.ItemId, a.DepartmentId, a.Location, a.Custodian, a.Status, a.Criticality, a.Cost,
            a.SupplierId, a.ContractType, a.ContractVendorId, a.ContractNo, a.ContractCost, a.PpmMonths, a.Remarks, by, a.StoreId,
            purchaseDate = D(a.PurchaseDate), installDate = D(a.InstallDate), warrantyTill = D(a.WarrantyTill), contractFrom = D(a.ContractFrom), contractTill = D(a.ContractTill),
            lastPpm = D(a.LastPpmDate), nextPpm = D(a.NextPpmDue)
        });
        if (id is null)
        {
            if (a.StockTxnId is { } txn)
            {
                // From a stock receipt: the receipt must be of this item and still have units not registered.
                var left = await c.QuerySingleOrDefaultAsync<(int ItemId, decimal QtyIn, int Done, int StoreId)>(@"SELECT x.ItemId, x.QtyIn,
                        (SELECT COUNT(*) FROM ast.Asset WITH (UPDLOCK, HOLDLOCK) WHERE StockTxnId = x.TxnId), x.StoreId FROM scm.StockTxn x WHERE x.TxnId = @txn AND x.FacilityId = @facilityId",
                    new { txn, facilityId }, tx);
                if (left.ItemId == 0) throw Invalid("stockTxnId", "That stock receipt was not found");
                if (left.Done >= left.QtyIn) throw Invalid("stockTxnId", "Every unit of that receipt is already registered");
                a.ItemId = left.ItemId; p.Add("txnItem", left.ItemId);
                if (a.Status == "IN_STORE" && a.StoreId is null) { a.StoreId = left.StoreId; p.Add("StoreId", left.StoreId); }   // kept where it was received
            }
            if (a.StockTxnId is null) p.Add("txnItem", null, DbType.Int32);
            var no = $"AST/{FinancialYear}/{await NextNumber(c, tx, facilityId, "ASSET", FinancialYear):D6}";
            p.Add("no", no); p.Add("txn", a.StockTxnId);
            id = await c.ExecuteScalarAsync<long>(@"INSERT ast.Asset (AssetNo, FacilityId, CategoryId, Name, TypeName, Make, Model, SerialNo, TagNo, ItemId, StockTxnId, DepartmentId, Location, Custodian,
                    Status, Criticality, PurchaseDate, InstallDate, Cost, SupplierId, WarrantyTill, ContractType, ContractVendorId, ContractNo, ContractFrom, ContractTill, ContractCost,
                    PpmMonths, LastPpmDate, NextPpmDue, Remarks, StoreId, CreatedBy)
                OUTPUT INSERTED.AssetId
                VALUES (@no, @facilityId, @CategoryId, @Name, @TypeName, @Make, @Model, @SerialNo, @TagNo, ISNULL(@txnItem, @ItemId), @txn, @DepartmentId, @Location, @Custodian,
                    @Status, @Criticality, @purchaseDate, @installDate, @Cost, @SupplierId, @warrantyTill, @ContractType, @ContractVendorId, @ContractNo, @contractFrom, @contractTill, @ContractCost,
                    @PpmMonths, @lastPpm, @nextPpm, @Remarks, @StoreId, @by)", p, tx);
            await Event(c, tx, id.Value, "CREATED", "Registered" + (a.StockTxnId is null ? "" : " from a Stores receipt"), null, by);
            await Audit(c, tx, "Asset", no, "C", null, new { a.Name, a.CategoryId, a.SerialNo, a.DepartmentId, a.Status }, by);
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<AssetDto>(AssetSql + " WHERE a.AssetId = @id AND a.FacilityId = @facilityId", new { id, facilityId }, tx) ?? throw new NotFound("Asset not found");
            p.Add("rowId", id);
            await c.ExecuteAsync(@"UPDATE ast.Asset SET CategoryId = @CategoryId, Name = @Name, TypeName = @TypeName, Make = @Make, Model = @Model, SerialNo = @SerialNo, TagNo = @TagNo, ItemId = @ItemId,
                    DepartmentId = @DepartmentId, Location = @Location, Custodian = @Custodian, Status = @Status, Criticality = @Criticality, PurchaseDate = @purchaseDate,
                    InstallDate = @installDate, Cost = @Cost, SupplierId = @SupplierId, WarrantyTill = @warrantyTill, ContractType = @ContractType, ContractVendorId = @ContractVendorId,
                    ContractNo = @ContractNo, ContractFrom = @contractFrom, ContractTill = @contractTill, ContractCost = @ContractCost, PpmMonths = @PpmMonths, LastPpmDate = @lastPpm,
                    NextPpmDue = @nextPpm, Remarks = @Remarks, StoreId = @StoreId, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                WHERE AssetId = @rowId", p, tx);
            // Its parts go where it goes.
            if (old.DepartmentId != a.DepartmentId || old.Location != a.Location || old.Custodian != a.Custodian || old.Status != a.Status || old.StoreId != a.StoreId)
                await FollowParent(c, tx, id.Value, $"With {old.AssetNo}: " + string.Join(", ", new[] { a.Location, a.Custodian }.Where(x => x is not null)) + (old.Status != a.Status ? $" ({a.Status})" : ""), by);
            var changes = new List<string>();
            if (old.DepartmentId != a.DepartmentId || old.Location != a.Location) changes.Add($"moved to {a.Location ?? "—"}");
            if (old.Status != a.Status) changes.Add($"status {old.Status} → {a.Status}");
            if (old.Custodian != a.Custodian) changes.Add($"custodian {a.Custodian ?? "—"}");
            if (old.ContractTill != a.ContractTill || old.ContractType != a.ContractType) changes.Add($"contract {a.ContractType} till {a.ContractTill:dd-MM-yyyy}");
            await Event(c, tx, id.Value, changes.Count > 0 && old.Status != a.Status ? "STATUS" : "EDITED", changes.Count > 0 ? string.Join("; ", changes) : "Details changed", null, by);
            if (old.Name != a.Name) changes.Add($"renamed {old.Name} → {a.Name}");
            await Audit(c, tx, "Asset", old.AssetNo, "U", new { old.Name, old.DepartmentId, old.Location, old.Status, old.ContractTill }, new { a.Name, a.DepartmentId, a.Location, a.Status, a.ContractTill }, by);
        }
        if (parts is not null) await SyncParts(c, tx, id.Value, parts, by);
        await tx.CommitAsync();
        return await OneAsync(id, null, facilityId);
    }
    private static DateTime? D(DateOnly? d) => d?.ToDateTime(TimeOnly.MinValue);

    // ================================================================ parts and accessories (change 059)

    /// <summary>Parts not yet condemned get the main asset's department, place, custodian, status and store, with a note in their history.</summary>
    private static async Task FollowParent(SqlConnection c, IDbTransaction tx, long parentId, string text, string by)
    {
        var kids = (await c.QueryAsync<long>("SELECT AssetId FROM ast.Asset WHERE ParentAssetId = @parentId AND Status <> 'CONDEMNED'", new { parentId }, tx)).ToList();
        if (kids.Count == 0) return;
        await c.ExecuteAsync(@"UPDATE ch SET DepartmentId = pa.DepartmentId, Location = pa.Location, Custodian = pa.Custodian, Status = pa.Status, StoreId = pa.StoreId,
                UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
              FROM ast.Asset ch JOIN ast.Asset pa ON pa.AssetId = ch.ParentAssetId WHERE ch.ParentAssetId = @parentId AND ch.Status <> 'CONDEMNED'", new { parentId, by }, tx);
        foreach (var k in kids) await Event(c, tx, k, "MOVED", text.Length > 500 ? text[..500] : text, null, by);
    }

    /// <summary>
    /// Makes the parts of an asset the list given: new ones are added (each its own asset, numbered after the main one, with its
    /// place, status and purchase details), listed ones are updated, and ones left out come off it and go to the store.
    /// </summary>
    private async Task SyncParts(SqlConnection c, IDbTransaction tx, long parentId, List<AssetPart> parts, string by)
    {
        var pa = await c.QuerySingleAsync<(string AssetNo, int FacilityId, int CategoryId, string Criticality, string Status)>(
            "SELECT AssetNo, FacilityId, CategoryId, Criticality, Status FROM ast.Asset WHERE AssetId = @parentId", new { parentId }, tx);
        var have = (await c.QueryAsync<(long Id, string AssetNo)>("SELECT AssetId, AssetNo FROM ast.Asset WITH (UPDLOCK) WHERE ParentAssetId = @parentId", new { parentId }, tx)).ToList();
        foreach (var pt in parts.Where(x => x.Id is not null))
            if (!have.Any(h => h.Id == pt.Id)) throw Invalid("parts", "A part in the list is not a part of this asset any more. Reload and try again.");
        async Task SerialFree(string? serial, long? self)
        {
            if (serial is not null && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ast.Asset WHERE SerialNo = @serial AND (@self IS NULL OR AssetId <> @self)", new { serial, self }, tx) > 0)
                throw Invalid("parts", $"Serial no. {serial} is already in the register");
        }
        foreach (var h in have.Where(h => !parts.Any(x => x.Id == h.Id)))
        {
            await c.ExecuteAsync(@"UPDATE ast.Asset SET ParentAssetId = NULL, Status = CASE WHEN Status = 'CONDEMNED' THEN Status ELSE 'IN_STORE' END,
                    DepartmentId = NULL, Location = NULL, Custodian = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE AssetId = @Id", new { h.Id, by }, tx);
            await Event(c, tx, h.Id, "MOVED", $"Taken off {pa.AssetNo}; now in store on its own", null, by);
            await Event(c, tx, parentId, "EDITED", $"Part {h.AssetNo} taken off", null, by);
        }
        foreach (var pt in parts.Where(x => x.Id is not null))
        {
            await SerialFree(pt.SerialNo, pt.Id);
            await c.ExecuteAsync("UPDATE ast.Asset SET Name = @Name, Make = @Make, Model = @Model, SerialNo = @SerialNo, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE AssetId = @Id AND " +
                "(Name <> @Name OR ISNULL(Make, '') <> ISNULL(@Make, '') OR ISNULL(Model, '') <> ISNULL(@Model, '') OR ISNULL(SerialNo, '') <> ISNULL(@SerialNo, ''))",
                new { pt.Id, pt.Name, pt.Make, pt.Model, pt.SerialNo, by }, tx);
        }
        var next = await c.ExecuteScalarAsync<int>(@"SELECT ISNULL(MAX(TRY_CAST(SUBSTRING(AssetNo, LEN(@no) + 2, 10) AS int)), 0) FROM ast.Asset WHERE AssetNo LIKE @like",
            new { no = pa.AssetNo, like = pa.AssetNo.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "-%" }, tx);
        foreach (var pt in parts.Where(x => x.Id is null))
            for (var k = 0; k < (pt.Qty ?? 1); k++)
            {
                await SerialFree(pt.SerialNo, null);
                var no = $"{pa.AssetNo}-{++next}";
                var kid = await c.ExecuteScalarAsync<long>(@"INSERT ast.Asset (AssetNo, FacilityId, CategoryId, Name, Make, Model, SerialNo, DepartmentId, Location, Custodian, Status, Criticality,
                        PurchaseDate, InstallDate, SupplierId, WarrantyTill, StoreId, ParentAssetId, CreatedBy)
                    OUTPUT INSERTED.AssetId
                    SELECT @no, FacilityId, CategoryId, @Name, @Make, @Model, @SerialNo, DepartmentId, Location, Custodian, Status, Criticality,
                           PurchaseDate, InstallDate, SupplierId, WarrantyTill, StoreId, AssetId, @by FROM ast.Asset WHERE AssetId = @parentId",
                    new { no, pt.Name, pt.Make, pt.Model, pt.SerialNo, parentId, by }, tx);
                await Event(c, tx, kid, "CREATED", $"Registered as a part of {pa.AssetNo}", null, by);
                await Event(c, tx, parentId, "EDITED", $"Part {no} added: {pt.Name}", null, by);
            }
    }

    // ================================================================ issue from a store, return to a store (change 059)

    private const string IssueSql = @"SELECT i.IssueId AS Id, i.IssueNo, i.Kind, i.StoreId, s.Name AS StoreName, i.DepartmentId, d.Name AS DepartmentName, i.Location, i.Custodian,
               i.ReceivedBy, i.IssuedOn, i.Note, i.CreatedAt, i.CreatedBy, (SELECT COUNT(*) FROM ast.AssetIssueLine l WHERE l.IssueId = i.IssueId) AS Assets
          FROM ast.AssetIssue i LEFT JOIN scm.Store s ON s.StoreId = i.StoreId LEFT JOIN core.Department d ON d.DepartmentId = i.DepartmentId";

    /// <summary>
    /// Issue (kind ISSUE): assets in a store go to a department and place, in use, with who received them.
    /// Return (RETURN): assets come back into a store. Parts go with their main asset and are listed on the slip.
    /// </summary>
    public async Task<AssetIssueDto> IssueAsync(string kind, AssetIssueNew b, int facilityId, string by)
    {
        var ids = (b.AssetIds ?? Array.Empty<long>()).Distinct().ToArray();
        if (ids.Length == 0) throw Invalid("assetIds", "Choose the assets");
        if (ids.Length > 200) throw Invalid("assetIds", "At most 200 assets on one slip");
        var issue = kind == "ISSUE";
        var on = b.IssuedOn ?? Today;
        if (on > Today) throw Invalid("issuedOn", "The date cannot be in the future");
        var loc = Clean(b.Location, 150); var cus = Clean(b.Custodian, 100); var rec = Clean(b.ReceivedBy, 100); var note = Clean(b.Note, 300);
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        string? dname = null, sname = null;
        if (issue)
        {
            if (b.DepartmentId is null) throw Invalid("departmentId", "Choose the department it goes to");
            dname = await c.ExecuteScalarAsync<string?>("SELECT Name FROM core.Department WHERE DepartmentId = @d AND FacilityId = @facilityId", new { d = b.DepartmentId, facilityId }, tx)
                ?? throw Invalid("departmentId", "Choose a department of this unit");
            if (rec is null) throw Invalid("receivedBy", "Enter who received it");
        }
        else
        {
            if (b.StoreId is null) throw Invalid("storeId", "Choose the store it comes back to");
            sname = await c.ExecuteScalarAsync<string?>("SELECT Name FROM scm.Store WHERE StoreId = @s AND FacilityId = @facilityId", new { s = b.StoreId, facilityId }, tx)
                ?? throw Invalid("storeId", "Choose a store of this unit");
        }
        var rows = (await c.QueryAsync<(long Id, string AssetNo, string Status, long? Parent, int? StoreId)>(
            "SELECT AssetId, AssetNo, Status, ParentAssetId, StoreId FROM ast.Asset WITH (UPDLOCK) WHERE FacilityId = @facilityId AND AssetId IN (SELECT value FROM OPENJSON(@ids))",
            new { facilityId, ids = JsonSerializer.Serialize(ids) }, tx)).ToList();
        if (rows.Count != ids.Length) throw new NotFound("An asset was not found in this unit");
        foreach (var r in rows)
        {
            if (r.Parent is not null) throw Invalid("assetIds", $"{r.AssetNo} is a part of another asset: it goes with that one");
            if (r.Status == "CONDEMNED") throw Invalid("assetIds", $"{r.AssetNo} is condemned");
            if (issue && r.Status != "IN_STORE") throw Invalid("assetIds", $"{r.AssetNo} is not in a store. Only assets in a store are issued; use Move for one already in use.");
            if (!issue && r.Status == "IN_STORE") throw Invalid("assetIds", $"{r.AssetNo} is already in a store");
        }
        var fromStore = issue ? rows.Select(r => r.StoreId).Distinct().ToList() : new List<int?>();
        var prefix = issue ? "AIS" : "ART";
        var no = $"{prefix}/{FinancialYear}/{await NextNumber(c, tx, facilityId, issue ? "ASSETISSUE" : "ASSETRETURN", FinancialYear):D6}";
        var issueId = await c.ExecuteScalarAsync<long>(@"INSERT ast.AssetIssue (IssueNo, FacilityId, Kind, StoreId, DepartmentId, Location, Custodian, ReceivedBy, IssuedOn, Note, CreatedBy)
            OUTPUT INSERTED.IssueId VALUES (@no, @facilityId, @kind, @store, @dep, @loc, @cus, @rec, @on, @note, @by)",
            new { no, facilityId, kind, store = issue ? (fromStore.Count == 1 ? fromStore[0] : null) : b.StoreId, dep = issue ? b.DepartmentId : null, loc = issue ? loc : null,
                  cus = issue ? cus : null, rec, on = on.ToDateTime(TimeOnly.MinValue), note, by }, tx);
        foreach (var r in rows)
        {
            if (issue)
                await c.ExecuteAsync(@"UPDATE ast.Asset SET Status = 'IN_USE', DepartmentId = @dep, Location = @loc, Custodian = @cus, StoreId = NULL,
                        InstallDate = ISNULL(InstallDate, @on), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE AssetId = @Id",
                    new { r.Id, dep = b.DepartmentId, loc, cus, on = on.ToDateTime(TimeOnly.MinValue), by }, tx);
            else
                await c.ExecuteAsync(@"UPDATE ast.Asset SET Status = 'IN_STORE', StoreId = @store, DepartmentId = NULL, Location = NULL, Custodian = NULL,
                        UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE AssetId = @Id", new { r.Id, store = b.StoreId, by }, tx);
            var text = issue
                ? $"Issued on {no} to {dname}{(loc is null ? "" : ", " + loc)}{(cus is null ? "" : $" (custodian {cus})")}; received by {rec}" + (note is null ? "" : ". " + note)
                : $"Returned on {no} to {sname}" + (rec is null ? "" : $"; handed over by {rec}") + (note is null ? "" : ". " + note);
            await Event(c, tx, r.Id, "MOVED", text.Length > 500 ? text[..500] : text, null, by);
            await c.ExecuteAsync("INSERT ast.AssetIssueLine (IssueId, AssetId) VALUES (@issueId, @Id)", new { issueId, r.Id }, tx);
            await FollowParent(c, tx, r.Id, $"With {r.AssetNo}: " + (issue ? $"issued on {no} to {dname}" : $"returned on {no} to {sname}"), by);
            await c.ExecuteAsync("INSERT ast.AssetIssueLine (IssueId, AssetId) SELECT @issueId, AssetId FROM ast.Asset WHERE ParentAssetId = @Id AND Status <> 'CONDEMNED'", new { issueId, r.Id }, tx);
        }
        await Audit(c, tx, "AssetIssue", no, "C", null, new { kind, ids, b.DepartmentId, loc, cus, rec, b.StoreId }, by);
        await tx.CommitAsync();
        return await IssueOneAsync(issueId, facilityId);
    }

    public async Task<IEnumerable<AssetIssueDto>> IssuesAsync(int facilityId, int days)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<AssetIssueDto>("SELECT TOP (500) * FROM (" + IssueSql + " WHERE i.FacilityId = @facilityId AND i.IssuedOn >= @from) z ORDER BY z.Id DESC",
            new { facilityId, from = Today.AddDays(-Math.Clamp(days, 1, 3650)).ToDateTime(TimeOnly.MinValue) });
    }

    public async Task<AssetIssueDto> IssueOneAsync(long id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var i = await c.QuerySingleOrDefaultAsync<AssetIssueDto>(IssueSql + " WHERE i.IssueId = @id AND i.FacilityId = @facilityId", new { id, facilityId }) ?? throw new NotFound("Slip not found");
        i.Lines = (await c.QueryAsync<AssetIssueLineDto>(@"SELECT a.AssetId, a.AssetNo, a.Name, a.Make, a.Model, a.SerialNo, pa.AssetNo AS ParentAssetNo, k.Name AS CategoryName
              FROM ast.AssetIssueLine l JOIN ast.Asset a ON a.AssetId = l.AssetId JOIN ast.Category k ON k.CategoryId = a.CategoryId
              LEFT JOIN ast.Asset pa ON pa.AssetId = a.ParentAssetId WHERE l.IssueId = @id ORDER BY a.AssetNo", new { id })).ToList();
        return i;
    }

    /// <summary>Moves an asset (department, place, custodian) or changes its status, with a note in its history.</summary>
    public async Task<AssetDto> MoveAsync(long id, AssetMove m, int facilityId, string by)
    {
        var status = Clean(m.Status, 12)?.ToUpperInvariant();
        if (status is not null && !Statuses.Contains(status)) throw Invalid("status", "Choose the status");
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var old = await c.QuerySingleOrDefaultAsync<AssetDto>(AssetSql + " WHERE a.AssetId = @id AND a.FacilityId = @facilityId", new { id, facilityId }, tx) ?? throw new NotFound("Asset not found");
        if (m.DepartmentId is { } dep && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE DepartmentId = @dep AND FacilityId = @facilityId", new { dep, facilityId }, tx) == 0)
            throw Invalid("departmentId", "Choose a department of this unit");
        if (m.StoreId is { } sid && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM scm.Store WHERE StoreId = @sid AND FacilityId = @facilityId", new { sid, facilityId }, tx) == 0)
            throw Invalid("storeId", "Choose a store of this unit");
        await c.ExecuteAsync(@"UPDATE ast.Asset SET DepartmentId = @dep, Location = @loc, Custodian = @cus, Status = ISNULL(@status, Status),
                StoreId = CASE WHEN ISNULL(@status, Status) = 'IN_STORE' THEN ISNULL(@store, StoreId) ELSE NULL END,
                NextPpmDue = CASE WHEN ISNULL(@status, Status) = 'CONDEMNED' THEN NULL ELSE NextPpmDue END, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE AssetId = @id",
            new { id, dep = m.DepartmentId, loc = Clean(m.Location, 150), cus = Clean(m.Custodian, 100), status, store = m.StoreId, by }, tx);
        var dname = m.DepartmentId is null ? null : await c.ExecuteScalarAsync<string>("SELECT Name FROM core.Department WHERE DepartmentId = @d", new { d = m.DepartmentId }, tx);
        var text = $"Moved to {string.Join(", ", new[] { dname, Clean(m.Location, 150) }.Where(x => x is not null))}" + (Clean(m.Custodian, 100) is { } cu ? $" (custodian {cu})" : "")
                   + (status is not null && status != old.Status ? $"; status {old.Status} → {status}" : "") + (Clean(m.Note, 200) is { } n ? ". " + n : "");
        await Event(c, tx, id, status is not null && status != old.Status ? "STATUS" : "MOVED", text, null, by);
        await FollowParent(c, tx, id, $"With {old.AssetNo}: {text}", by);
        await Audit(c, tx, "Asset", old.AssetNo, "U", new { old.DepartmentId, old.Location, old.Custodian, old.Status }, new { m.DepartmentId, m.Location, m.Custodian, status }, by);
        await tx.CommitAsync();
        return await OneAsync(id, null, facilityId);
    }

    // ================================================================ Stores link

    public async Task<IEnumerable<AssetItemRow>> AssetItemsAsync(string? q)
    {
        await using var c = await _db.OpenAsync();
        var t = Clean(q, 60);
        return await c.QueryAsync<AssetItemRow>(@"SELECT TOP (200) i.ItemId, i.Code AS ItemCode, i.Name AS ItemName, ai.CategoryId, k.Name AS CategoryName,
                (SELECT COUNT(*) FROM ast.Asset a WHERE a.ItemId = i.ItemId) AS Registered
            FROM scm.Item i LEFT JOIN ast.AssetItem ai ON ai.ItemId = i.ItemId LEFT JOIN ast.Category k ON k.CategoryId = ai.CategoryId
           WHERE (@t IS NULL AND ai.ItemId IS NOT NULL) OR (@t IS NOT NULL AND i.IsActive = 1 AND (i.Name LIKE '%' + @t + '%' OR i.Code = @t))
           ORDER BY CASE WHEN ai.ItemId IS NULL THEN 1 ELSE 0 END, i.Name", new { t });
    }

    /// <summary>Marks a Stores item as an asset of a category (each unit received is then registered), or clears it (categoryId null).</summary>
    public async Task<object> SetAssetItemAsync(AssetItemEdit b, string by)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM scm.Item WHERE ItemId = @ItemId", new { b.ItemId }, tx) == 0) throw new NotFound("Item not found");
        if (b.CategoryId is { } cat)
        {
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ast.Category WHERE CategoryId = @cat AND IsActive = 1", new { cat }, tx) == 0) throw Invalid("categoryId", "Choose the asset category");
            if (await c.ExecuteAsync("UPDATE ast.AssetItem SET CategoryId = @cat WHERE ItemId = @ItemId", new { cat, b.ItemId }, tx) == 0)
                await c.ExecuteAsync("INSERT ast.AssetItem (ItemId, CategoryId, CreatedBy) VALUES (@ItemId, @cat, @by)", new { b.ItemId, cat, by }, tx);
        }
        else await c.ExecuteAsync("DELETE ast.AssetItem WHERE ItemId = @ItemId", new { b.ItemId }, tx);
        await Audit(c, tx, "AssetItem", b.ItemId.ToString(), "U", null, new { b.CategoryId }, by);
        await tx.CommitAsync();
        return new { ok = true };
    }

    /// <summary>Units of asset items received into Stores (opening stock now, goods receipts later) that are not in the register yet.</summary>
    public async Task<IEnumerable<IntakeRow>> IntakeAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<IntakeRow>(@"SELECT TOP (300) x.TxnId, x.TxnAt, x.RefNo, s.Name AS StoreName, i.ItemId, i.Name AS ItemName, m.Name AS ManufacturerName,
                ai.CategoryId, k.Name AS CategoryName, x.QtyIn AS Received, (SELECT COUNT(*) FROM ast.Asset a WHERE a.StockTxnId = x.TxnId) AS Registered, x.UnitCost, b.BatchNo
            FROM scm.StockTxn x JOIN ast.AssetItem ai ON ai.ItemId = x.ItemId JOIN ast.Category k ON k.CategoryId = ai.CategoryId
            JOIN scm.Item i ON i.ItemId = x.ItemId LEFT JOIN scm.Manufacturer m ON m.ManufacturerId = i.ManufacturerId
            JOIN scm.Store s ON s.StoreId = x.StoreId JOIN scm.StockBatch b ON b.BatchId = x.BatchId
           WHERE x.FacilityId = @facilityId AND x.QtyIn > 0 AND x.TxnType IN ('OPENING', 'GRN')
             AND (SELECT COUNT(*) FROM ast.Asset a WHERE a.StockTxnId = x.TxnId) < x.QtyIn
           ORDER BY x.TxnAt DESC", new { facilityId });
    }
}
