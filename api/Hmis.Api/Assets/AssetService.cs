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
        return new { verticals, categories, departments };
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
        SELECT a.AssetId AS Id, a.AssetNo, a.CategoryId, k.Name AS CategoryName, k.VerticalCode, v.Name AS VerticalName, a.Name, a.Make, a.Model, a.SerialNo, a.TagNo,
               a.ItemId, i.Name AS ItemName, a.StockTxnId, x.RefNo AS StockRefNo, a.DepartmentId, d.Name AS DepartmentName, a.Location, a.Custodian, a.Status, a.Criticality,
               a.PurchaseDate, a.InstallDate, a.Cost, a.SupplierId, s.Name AS SupplierName, a.WarrantyTill, a.ContractType, a.ContractVendorId, cv.Name AS ContractVendorName,
               a.ContractNo, a.ContractFrom, a.ContractTill, a.ContractCost, a.PpmMonths, a.LastPpmDate, a.NextPpmDue, a.Remarks,
               (SELECT COUNT(*) FROM mnt.Ticket t WHERE t.AssetId = a.AssetId AND t.Status NOT IN ('RESOLVED', 'CLOSED', 'CANCELLED')) AS OpenTickets,
               ISNULL(a.UpdatedAt, a.CreatedAt) AS UpdatedAt, ISNULL(a.UpdatedBy, a.CreatedBy) AS UpdatedBy
          FROM ast.Asset a JOIN ast.Category k ON k.CategoryId = a.CategoryId JOIN ast.Vertical v ON v.Code = k.VerticalCode
          LEFT JOIN core.Department d ON d.DepartmentId = a.DepartmentId LEFT JOIN scm.Item i ON i.ItemId = a.ItemId
          LEFT JOIN scm.StockTxn x ON x.TxnId = a.StockTxnId LEFT JOIN scm.Vendor s ON s.VendorId = a.SupplierId LEFT JOIN scm.Vendor cv ON cv.VendorId = a.ContractVendorId";

    /// <param name="due">ppm: maintenance due in 30 days; contract: AMC / CMC or warranty ending in 60 days; down: out of order or under repair.</param>
    public async Task<IEnumerable<AssetDto>> ListAsync(int facilityId, string? q, string? vertical, int? categoryId, int? departmentId, string? status, string? due, int limit)
    {
        await using var c = await _db.OpenAsync();
        var today = Today;
        return await c.QueryAsync<AssetDto>($@"SELECT TOP (@limit) * FROM ({AssetSql}
             WHERE a.FacilityId = @facilityId
               AND (@q IS NULL OR a.AssetNo LIKE '%' + @q + '%' OR a.Name LIKE '%' + @q + '%' OR a.SerialNo LIKE '%' + @q + '%' OR a.TagNo LIKE '%' + @q + '%'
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
             AND (a.AssetNo LIKE '%' + @t + '%' OR a.SerialNo LIKE @t + '%' OR a.TagNo LIKE @t + '%' OR a.Name LIKE '%' + @t + '%' OR a.Location LIKE '%' + @t + '%')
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
        return a;
    }

    public async Task<AssetDto> SaveAsync(long? id, AssetDto b, int facilityId, string by)
    {
        var e = new Dictionary<string, string[]>();
        void Bad(string k, string m) => e.TryAdd(k, new[] { m });
        var a = new AssetDto
        {
            CategoryId = b.CategoryId, Name = (b.Name ?? "").Trim(), Make = Clean(b.Make, 100), Model = Clean(b.Model, 100), SerialNo = Clean(b.SerialNo, 80)?.ToUpperInvariant(),
            TagNo = Clean(b.TagNo, 40), ItemId = b.ItemId, StockTxnId = b.StockTxnId, DepartmentId = b.DepartmentId, Location = Clean(b.Location, 150), Custodian = Clean(b.Custodian, 100),
            Status = (b.Status ?? "IN_USE").ToUpperInvariant(), Criticality = (b.Criticality ?? "MEDIUM").ToUpperInvariant(), PurchaseDate = b.PurchaseDate, InstallDate = b.InstallDate,
            Cost = b.Cost, SupplierId = b.SupplierId, WarrantyTill = b.WarrantyTill, ContractType = (b.ContractType ?? "NONE").ToUpperInvariant(), ContractVendorId = b.ContractVendorId,
            ContractNo = Clean(b.ContractNo, 60), ContractFrom = b.ContractFrom, ContractTill = b.ContractTill, ContractCost = b.ContractCost, PpmMonths = b.PpmMonths,
            LastPpmDate = b.LastPpmDate, NextPpmDue = b.NextPpmDue, Remarks = Clean(b.Remarks, 500)
        };
        if (a.Name.Length is < 2 or > 150) Bad("name", "Enter what the asset is");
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
        var cat = await c.QuerySingleOrDefaultAsync<(int Id, int? Ppm, bool Active)>("SELECT CategoryId, PpmMonths, IsActive FROM ast.Category WHERE CategoryId = @CategoryId", new { a.CategoryId }, tx);
        if (cat.Id == 0 || (!cat.Active && id is null)) throw Invalid("categoryId", "Choose what kind of asset it is");
        if (a.DepartmentId is { } dep && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE DepartmentId = @dep AND FacilityId = @facilityId", new { dep, facilityId }, tx) == 0)
            throw Invalid("departmentId", "Choose a department of this unit");
        if (a.SerialNo is not null && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ast.Asset WHERE SerialNo = @SerialNo AND ISNULL(ItemId, -1) = ISNULL(@ItemId, -1) AND ISNULL(Make, '') = ISNULL(@Make, '') AND (@id IS NULL OR AssetId <> @id)",
                new { a.SerialNo, a.ItemId, a.Make, id }, tx) > 0)
            throw Invalid("serialNo", $"Serial number {a.SerialNo} is already in the register");
        // Without a date of its own, maintenance falls due a full interval after the last one, the installation or today.
        a.PpmMonths ??= id is null ? cat.Ppm : null;
        if (a.PpmMonths is { } pm && a.NextPpmDue is null) a.NextPpmDue = (a.LastPpmDate ?? a.InstallDate ?? Today).AddMonths(pm);
        if (a.PpmMonths is null) a.NextPpmDue = null;
        if (a.Status == "CONDEMNED") a.NextPpmDue = null;

        var p = new DynamicParameters(new
        {
            facilityId, a.CategoryId, a.Name, a.Make, a.Model, a.SerialNo, a.TagNo, a.ItemId, a.DepartmentId, a.Location, a.Custodian, a.Status, a.Criticality, a.Cost,
            a.SupplierId, a.ContractType, a.ContractVendorId, a.ContractNo, a.ContractCost, a.PpmMonths, a.Remarks, by,
            purchaseDate = D(a.PurchaseDate), installDate = D(a.InstallDate), warrantyTill = D(a.WarrantyTill), contractFrom = D(a.ContractFrom), contractTill = D(a.ContractTill),
            lastPpm = D(a.LastPpmDate), nextPpm = D(a.NextPpmDue)
        });
        if (id is null)
        {
            if (a.StockTxnId is { } txn)
            {
                // From a stock receipt: the receipt must be of this item and still have units not registered.
                var left = await c.QuerySingleOrDefaultAsync<(int ItemId, decimal QtyIn, int Done)>(@"SELECT x.ItemId, x.QtyIn,
                        (SELECT COUNT(*) FROM ast.Asset WITH (UPDLOCK, HOLDLOCK) WHERE StockTxnId = x.TxnId) FROM scm.StockTxn x WHERE x.TxnId = @txn AND x.FacilityId = @facilityId",
                    new { txn, facilityId }, tx);
                if (left.ItemId == 0) throw Invalid("stockTxnId", "That stock receipt was not found");
                if (left.Done >= left.QtyIn) throw Invalid("stockTxnId", "Every unit of that receipt is already registered");
                a.ItemId = left.ItemId; p.Add("txnItem", left.ItemId);
            }
            if (a.StockTxnId is null) p.Add("txnItem", null, DbType.Int32);
            var no = $"AST/{FinancialYear}/{await NextNumber(c, tx, facilityId, "ASSET", FinancialYear):D6}";
            p.Add("no", no); p.Add("txn", a.StockTxnId);
            id = await c.ExecuteScalarAsync<long>(@"INSERT ast.Asset (AssetNo, FacilityId, CategoryId, Name, Make, Model, SerialNo, TagNo, ItemId, StockTxnId, DepartmentId, Location, Custodian,
                    Status, Criticality, PurchaseDate, InstallDate, Cost, SupplierId, WarrantyTill, ContractType, ContractVendorId, ContractNo, ContractFrom, ContractTill, ContractCost,
                    PpmMonths, LastPpmDate, NextPpmDue, Remarks, CreatedBy)
                OUTPUT INSERTED.AssetId
                VALUES (@no, @facilityId, @CategoryId, @Name, @Make, @Model, @SerialNo, @TagNo, ISNULL(@txnItem, @ItemId), @txn, @DepartmentId, @Location, @Custodian,
                    @Status, @Criticality, @purchaseDate, @installDate, @Cost, @SupplierId, @warrantyTill, @ContractType, @ContractVendorId, @ContractNo, @contractFrom, @contractTill, @ContractCost,
                    @PpmMonths, @lastPpm, @nextPpm, @Remarks, @by)", p, tx);
            await Event(c, tx, id.Value, "CREATED", "Registered" + (a.StockTxnId is null ? "" : " from a Stores receipt"), null, by);
            await Audit(c, tx, "Asset", no, "C", null, new { a.Name, a.CategoryId, a.SerialNo, a.DepartmentId, a.Status }, by);
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<AssetDto>(AssetSql + " WHERE a.AssetId = @id AND a.FacilityId = @facilityId", new { id, facilityId }, tx) ?? throw new NotFound("Asset not found");
            p.Add("rowId", id);
            await c.ExecuteAsync(@"UPDATE ast.Asset SET CategoryId = @CategoryId, Name = @Name, Make = @Make, Model = @Model, SerialNo = @SerialNo, TagNo = @TagNo, ItemId = @ItemId,
                    DepartmentId = @DepartmentId, Location = @Location, Custodian = @Custodian, Status = @Status, Criticality = @Criticality, PurchaseDate = @purchaseDate,
                    InstallDate = @installDate, Cost = @Cost, SupplierId = @SupplierId, WarrantyTill = @warrantyTill, ContractType = @ContractType, ContractVendorId = @ContractVendorId,
                    ContractNo = @ContractNo, ContractFrom = @contractFrom, ContractTill = @contractTill, ContractCost = @ContractCost, PpmMonths = @PpmMonths, LastPpmDate = @lastPpm,
                    NextPpmDue = @nextPpm, Remarks = @Remarks, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                WHERE AssetId = @rowId", p, tx);
            var changes = new List<string>();
            if (old.DepartmentId != a.DepartmentId || old.Location != a.Location) changes.Add($"moved to {a.Location ?? "—"}");
            if (old.Status != a.Status) changes.Add($"status {old.Status} → {a.Status}");
            if (old.Custodian != a.Custodian) changes.Add($"custodian {a.Custodian ?? "—"}");
            if (old.ContractTill != a.ContractTill || old.ContractType != a.ContractType) changes.Add($"contract {a.ContractType} till {a.ContractTill:dd-MM-yyyy}");
            await Event(c, tx, id.Value, changes.Count > 0 && old.Status != a.Status ? "STATUS" : "EDITED", changes.Count > 0 ? string.Join("; ", changes) : "Details changed", null, by);
            await Audit(c, tx, "Asset", old.AssetNo, "U", new { old.Name, old.DepartmentId, old.Location, old.Status, old.ContractTill }, new { a.Name, a.DepartmentId, a.Location, a.Status, a.ContractTill }, by);
        }
        await tx.CommitAsync();
        return await OneAsync(id, null, facilityId);
    }
    private static DateTime? D(DateOnly? d) => d?.ToDateTime(TimeOnly.MinValue);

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
        await c.ExecuteAsync(@"UPDATE ast.Asset SET DepartmentId = @dep, Location = @loc, Custodian = @cus, Status = ISNULL(@status, Status),
                NextPpmDue = CASE WHEN ISNULL(@status, Status) = 'CONDEMNED' THEN NULL ELSE NextPpmDue END, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE AssetId = @id",
            new { id, dep = m.DepartmentId, loc = Clean(m.Location, 150), cus = Clean(m.Custodian, 100), status, by }, tx);
        var dname = m.DepartmentId is null ? null : await c.ExecuteScalarAsync<string>("SELECT Name FROM core.Department WHERE DepartmentId = @d", new { d = m.DepartmentId }, tx);
        var text = $"Moved to {string.Join(", ", new[] { dname, Clean(m.Location, 150) }.Where(x => x is not null))}" + (Clean(m.Custodian, 100) is { } cu ? $" (custodian {cu})" : "")
                   + (status is not null && status != old.Status ? $"; status {old.Status} → {status}" : "") + (Clean(m.Note, 200) is { } n ? ". " + n : "");
        await Event(c, tx, id, status is not null && status != old.Status ? "STATUS" : "MOVED", text, null, by);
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
