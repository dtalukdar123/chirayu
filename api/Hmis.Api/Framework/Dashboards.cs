using System.Text.Json;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Framework;

/// <summary>A dashboard (change 037): tiles fed by saved reports. Definition is the layout JSON made in Studio › Dashboards.</summary>
public sealed class DashboardDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string[] Roles { get; set; } = Array.Empty<string>();
    /// <summary>The menu module that lists it (modules.js id); null = only under Dashboards.</summary>
    public string? Module { get; set; }
    public JsonElement? Definition { get; set; }
    public int Sort { get; set; }
    public bool Active { get; set; } = true;
    public int Tiles { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

/// <summary>A tile fed straight from data (dashboards v2): a view, form or SQL query, with the fields placed like a chart's field wells.</summary>
public sealed class TileField
{
    public string Key { get; set; } = "";
    public string? Bucket { get; set; }          // dates: day, month, year, fy, weekday, hour
    public string? Agg { get; set; }             // values: sum, count, avg, min, max
    public string? Label { get; set; }
}
public sealed class TileData
{
    public string? Source { get; set; }          // e.g. op_bills, form:F0003, sql:Q0001
    public TileField? Axis { get; set; }         // categories along the axis (none: one number)
    public TileField? Legend { get; set; }       // splits the values into series
    public List<TileField> Values { get; set; } = new();
    public List<ReportFilterDef> Filters { get; set; } = new();
    public string? CountKey { get; set; }        // a field to count when "number of rows" has no axis to count
}
public sealed record TileRunInput(DateOnly? From, DateOnly? To, Dictionary<string, JsonElement>? Params);
public sealed record TilePreviewInput(JsonElement? Tile, DateOnly? From, DateOnly? To, Dictionary<string, JsonElement>? Params);

public sealed class DashboardService
{
    private const int MaxDefinition = 300_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Db _db;
    public DashboardService(Db db) => _db = db;

    private sealed class Row
    {
        public int Id { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string? Roles { get; set; }
        public string? Module { get; set; }
        public string Definition { get; set; } = "{}";
        public int Sort { get; set; }
        public bool Active { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }

        public string[] RoleList => (Roles ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        public DashboardDto Dto(bool withDefinition)
        {
            var def = JsonDocument.Parse(Definition).RootElement.Clone();
            return new DashboardDto
            {
                Id = Id, Code = Code, Name = Name, Description = Description, Roles = RoleList, Module = Module, Sort = Sort, Active = Active, UpdatedAt = UpdatedAt, UpdatedBy = UpdatedBy,
                Definition = withDefinition ? def : null,
                Tiles = def.TryGetProperty("tiles", out var t) && t.ValueKind == JsonValueKind.Array ? t.GetArrayLength() : 0
            };
        }
    }

    private const string Sql = @"SELECT DashboardId AS Id, Code, Name, Description, Roles, ModuleCode AS Module, Definition, SortOrder AS Sort, IsActive AS Active,
               ISNULL(UpdatedAt, CreatedAt) AS UpdatedAt, ISNULL(UpdatedBy, CreatedBy) AS UpdatedBy FROM fx.Dashboard";

    /// <summary>Who may open it: everyone when it has no roles; ADMIN and dashboard designers always.</summary>
    private static bool CanSee(Row r, string[] roles, bool designer) =>
        designer || roles.Contains("ADMIN") || r.RoleList.Length == 0 || r.RoleList.Any(roles.Contains);

    public async Task<IEnumerable<DashboardDto>> ListAsync(bool all, string[] roles, bool designer)
    {
        await using var c = await _db.OpenAsync();
        var rows = await c.QueryAsync<Row>(Sql + " ORDER BY SortOrder, Name");
        return rows.Where(r => (all && designer) || (r.Active && CanSee(r, roles, false))).Select(r => r.Dto(false));
    }

    public async Task<DashboardDto> OneAsync(int? id, string? code, string[] roles, bool designer)
    {
        await using var c = await _db.OpenAsync();
        var r = await c.QuerySingleOrDefaultAsync<Row>(Sql + " WHERE DashboardId = @id OR Code = @code", new { id = id ?? -1, code = (code ?? "").Trim().ToUpperInvariant() })
                ?? throw new NotFound("Dashboard not found");
        if (!(designer || (r.Active && CanSee(r, roles, false)))) throw new NotFound("Dashboard not found");
        return r.Dto(true);
    }

    public async Task<DashboardDto> SaveAsync(int? id, DashboardDto b, string by)
    {
        var e = new Dictionary<string, string[]>();
        var name = (b.Name ?? "").Trim();
        var desc = string.IsNullOrWhiteSpace(b.Description) ? null : b.Description.Trim();
        var roles = string.Join(",", (b.Roles ?? Array.Empty<string>()).Select(x => x.Trim().ToUpperInvariant()).Where(x => x.Length > 0).Distinct());
        if (name.Length is < 2 or > 100) e["name"] = new[] { "Enter a name of 2 to 100 characters" };
        if (desc is { Length: > 300 }) e["description"] = new[] { "Up to 300 characters" };
        if (roles.Length > 400) e["roles"] = new[] { "Too many roles" };
        string? json = null;
        if (b.Definition is not { ValueKind: JsonValueKind.Object } def) e["definition"] = new[] { "The layout is missing" };
        else
        {
            json = def.GetRawText();
            if (json.Length > MaxDefinition) e["definition"] = new[] { "The layout is too large" };
            else if (!def.TryGetProperty("tiles", out var tiles) || tiles.ValueKind != JsonValueKind.Array) e["definition"] = new[] { "The dashboard has no tiles" };
            else if (tiles.GetArrayLength() > 40) e["definition"] = new[] { "Up to 40 tiles" };
        }
        if (e.Count > 0) throw new ValidationFailed(e);

        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM fx.Dashboard WHERE Name = @name AND (@id IS NULL OR DashboardId <> @id)", new { name, id }, tx) > 0)
            throw new ValidationFailed(new() { ["name"] = new[] { $"There is already a dashboard called {name}" } });
        string code;
        if (id is null)
        {
            var last = await c.ExecuteScalarAsync<int?>("SELECT MAX(TRY_CAST(SUBSTRING(Code, 2, 10) AS int)) FROM fx.Dashboard WITH (UPDLOCK, HOLDLOCK) WHERE Code LIKE 'D%'", transaction: tx);
            code = "D" + ((last ?? 0) + 1).ToString("D4");
            id = await c.ExecuteScalarAsync<int>(@"INSERT fx.Dashboard (Code, Name, Description, Roles, ModuleCode, Definition, SortOrder, IsActive, CreatedBy)
                OUTPUT INSERTED.DashboardId VALUES (@code, @name, @desc, @roles, @module, @json, @sort, @active, @by)",
                new { code, name, desc, roles = roles.Length == 0 ? null : roles, module = ReportService.ModuleId(b.Module), json, sort = b.Sort, active = b.Active, by }, tx);
            await Audit(c, tx, code, "C", null, new { name, roles, b.Active }, by);
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<Row>(Sql + " WHERE DashboardId = @id", new { id }, tx) ?? throw new NotFound("Dashboard not found");
            code = old.Code;
            await c.ExecuteAsync(@"UPDATE fx.Dashboard SET Name = @name, Description = @desc, Roles = @roles, ModuleCode = @module, Definition = @json, SortOrder = @sort, IsActive = @active,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE DashboardId = @id",
                new { id, name, desc, roles = roles.Length == 0 ? null : roles, module = ReportService.ModuleId(b.Module), json, sort = b.Sort, active = b.Active, by }, tx);
            await Audit(c, tx, code, "U", new { old.Name, old.Roles, old.Active }, new { name, roles, b.Active }, by);
        }
        await tx.CommitAsync();
        return await OneAsync(id, null, Array.Empty<string>(), true);
    }

    /// <summary>Runs one data tile of a saved dashboard for a viewer who may open the dashboard.</summary>
    public async Task<ReportResult> RunTileAsync(string? code, string? tileId, TileRunInput input, string[] roles, bool designer, ReportService reports, ReportService.Caller who)
    {
        var d = await OneAsync(null, code, roles, designer);
        var tile = d.Definition is { } def && def.TryGetProperty("tiles", out var ts) && ts.ValueKind == JsonValueKind.Array
            ? ts.EnumerateArray().FirstOrDefault(t => t.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == tileId)
            : default;
        if (tile.ValueKind != JsonValueKind.Object) throw new NotFound("Tile not found");
        return await reports.RunDefinitionAsync(ToReport(tile), input.From, input.To, input.Params, 5000, who, design: false);
    }

    /// <summary>Runs a tile that is being designed (not saved yet).</summary>
    public Task<ReportResult> PreviewTileAsync(TilePreviewInput input, ReportService reports, ReportService.Caller who)
    {
        if (input.Tile is not { ValueKind: JsonValueKind.Object } t) throw new ValidationFailed(new() { ["tile"] = new[] { "The tile is missing" } });
        return reports.RunDefinitionAsync(ToReport(t), input.From, input.To, input.Params, 5000, who, design: true);
    }

    /// <summary>The tile's field wells as a report design: a summary grouped on the axis, or a pivot when a legend splits the values.</summary>
    private static ReportDef ToReport(JsonElement tile)
    {
        static ValidationFailed Bad(string m) => new(new() { ["tile"] = new[] { m } });
        if (!tile.TryGetProperty("data", out var de) || de.ValueKind != JsonValueKind.Object) throw Bad("This tile has no data set up");
        var td = de.Deserialize<TileData>(Json) ?? throw Bad("This tile has no data set up");
        if (string.IsNullOrWhiteSpace(td.Source)) throw Bad("Choose the data for this tile");
        var values = td.Values.Where(v => v.Key.Length > 0).Take(8).ToList();
        if (values.Count == 0) throw Bad("Add a value to show");
        var def = new ReportDef { Source = td.Source.Trim(), Filters = td.Filters ?? new(), Totals = false };
        if (td.Axis is { Key.Length: > 0 } ax && td.Legend is { Key.Length: > 0 } lg)
        {
            var v = values[0];
            def.Pivot = new ReportPivotDef
            {
                Rows = { new ReportGroupDef { Key = ax.Key, Bucket = ax.Bucket } },
                Column = new ReportGroupDef { Key = lg.Key, Bucket = lg.Bucket },
                Values = { new ReportPivotValue { Key = v.Key, Agg = v.Key == "*" ? "count" : v.Agg ?? "sum", Label = v.Label } },
                Totals = false
            };
            return def;
        }
        if (td.Axis is { Key.Length: > 0 } a) def.Columns.Add(new ReportColDef { Key = a.Key, Bucket = a.Bucket, Label = a.Label });
        foreach (var v in values)
        {
            var key = v.Key == "*" ? td.Axis?.Key ?? td.CountKey ?? "*" : v.Key;   // "*" is turned into the view's first field when it runs
            def.Columns.Add(new ReportColDef { Key = key, Agg = v.Key == "*" ? "count" : v.Agg ?? "sum", Label = v.Label ?? (v.Key == "*" ? "Number of rows" : null), Total = "none" });
        }
        return def;
    }

    private static Task Audit(System.Data.Common.DbConnection c, System.Data.Common.DbTransaction tx, string key, string action, object? oldV, object? newV, string by) =>
        c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, OldValues, NewValues, ChangedBy) VALUES ('Dashboard', @key, @action, @oldJson, @newJson, @by)",
            new { key, action, by, oldJson = oldV is null ? null : JsonSerializer.Serialize(oldV, Json), newJson = newV is null ? null : JsonSerializer.Serialize(newV, Json) }, tx);
}
