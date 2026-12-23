using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Framework;

/* ======================================================================== report layouts (change 077) */

/// <summary>A designed report: its data (a Studio report definition: source, filters, questions, sorting) and its page layout.
/// The layout (page, bands, groups, items) is drawn by the browser; the server keeps it and checks its size.</summary>
public sealed class LayoutDef
{
    public ReportDef Dataset { get; set; } = new();
    public JsonObject? Layout { get; set; }
}

public sealed class LayoutListDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string Category { get; set; } = "MIS";
    public string? Source { get; set; }
    public string? SourceName { get; set; }
    public string[] Roles { get; set; } = Array.Empty<string>();
    public int Version { get; set; }
    public bool Active { get; set; }
    public string? PrintDoc { get; set; }
    public string? PrintUse { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

public sealed class LayoutDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string Category { get; set; } = "MIS";
    public string[] Roles { get; set; } = Array.Empty<string>();
    public int Version { get; set; }
    public bool Active { get; set; }
    public string? PrintDoc { get; set; }
    public string? PrintUse { get; set; }
    public LayoutDef Definition { get; set; } = new();
}

public sealed record LayoutSave(string? Name, string? Description, string? Category, string[]? Roles, bool? Active, LayoutDef? Definition, string? Note, string? PrintUse = null);
/// <summary>A design on a print button (change 078): the browser prints it with the screen's own data.</summary>
public sealed record LayoutPrintDto(string Code, string Name, string PrintUse, JsonObject? Layout);
public sealed record LayoutPreviewInput(LayoutDef? Definition, DateOnly? From, DateOnly? To, Dictionary<string, JsonElement>? Params);
public sealed record LayoutVersionDto(int Version, string Name, string? Note, DateTime SavedAt, string SavedBy);
public sealed record LayoutRunInfo(string Code, string Name, string? Description, string Category, string? DateKey, string? DefaultRange,
    IReadOnlyList<RunParamDto> Params, IReadOnlyList<SourceColDto> Columns, JsonObject? Layout);
public sealed record LayoutRunResult(string Code, string Name, JsonObject? Layout, ReportResult Data);

public sealed partial class ReportService
{
    /// <summary>The data part of a layout: a plain list (no totals or groups: the layout makes those), checked against its source.</summary>
    internal async Task<(ReportDef Def, SourceDto Src)> DatasetAsync(ReportDef def, Caller who, bool design)
    {
        await using var c = await _db.OpenAsync();
        var src = await ResolveAsync(c, def.Source ?? "");
        if (!CanRead(src.Source, src.FormRoles, who, design))
            throw new Forbidden(src.Source.IsQuery && design ? "Building on SQL queries needs the permission “Write SQL queries for reports”." : "Your role cannot read the data this report uses.");
        def.Groups = new(); def.Pivot = null; def.Drill = null; def.Totals = false; def.GroupDetail = null;
        foreach (var col in def.Columns) { col.Agg = null; col.Bucket = null; col.Total = null; }
        if (def.Columns.Count == 0) def.Columns = src.Source.Columns.Select(x => new ReportColDef { Key = x.Key }).ToList();
        return (Check(def, src.Source, 400), ToDto(src.Source));   // a layout gets every column of its data
    }

    /// <summary>Pick-list values for a question of a layout being run (the layout's data was checked by the caller).</summary>
    internal async Task<IEnumerable<string>> DatasetValuesAsync(ReportDef d, string? key, string? q, DateOnly? from, DateOnly? to, Caller who)
    {
        await using var c = await _db.OpenAsync();
        var src = await ResolveAsync(c, d.Source ?? "");
        if (!CanRead(src.Source, src.FormRoles, who)) throw new Forbidden("Your role cannot read this data.");
        if (!d.Params.Any(x => x.Key == key)) throw Invalid("key", "This report does not ask about that column");
        return await DistinctAsync(c, src.Source, key, q, from, to, d.DateKey == "$dates" ? null : d.DateKey, who.FacilityId, _off);
    }

    internal static IReadOnlyList<RunParamDto> ParamsOf(ReportDef d, SourceDto s) =>
        (s.QueryParams ?? Array.Empty<QueryParamDef>()).Select(q => new RunParamDto("$" + q.Name, q.Label ?? q.Name, "value", q.Required == true, q.Type, q.Pick, null))
        .Concat(d.Params.Select(p => { var sc = s.Columns.First(x => x.Key == p.Key); return new RunParamDto(p.Key, p.Label ?? sc.Label, p.Op, p.Required == true, sc.Type, sc.Pick, sc.Options, p.List); }))
        .ToList();
}

public sealed class LayoutService
{
    private readonly Db _db;
    private readonly ReportService _rep;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly string[] Categories = { "PATIENT", "MIS", "LABEL", "LETTER" };
    public const int MaxRows = 10000;

    public LayoutService(Db db, ReportService rep) { _db = db; _rep = rep; }

    private sealed class Row
    {
        public int Id { get; set; } public string Code { get; set; } = ""; public string Name { get; set; } = ""; public string? Description { get; set; }
        public string Category { get; set; } = "MIS"; public string Definition { get; set; } = "{}"; public string? Roles { get; set; } public int Version { get; set; }
        public bool Active { get; set; } public DateTime? UpdatedAt { get; set; } public string? UpdatedBy { get; set; }
        public string? PrintDoc { get; set; } public string? PrintUse { get; set; }
    }
    private const string Sql = "SELECT LayoutId AS Id, Code, Name, Description, Category, Definition, Roles, Version, IsActive AS Active, ISNULL(UpdatedAt, CreatedAt) AS UpdatedAt, ISNULL(UpdatedBy, CreatedBy) AS UpdatedBy, PrintDoc, PrintUse FROM fx.ReportLayout";
    /// <summary>The print buttons a design can be used on (the documents of assets/fx-print.js).</summary>
    public static readonly HashSet<string> PrintDocs = new(StringComparer.Ordinal)
        { "PATIENT_CARD", "PATIENT_STICKER", "OP_BILL", "ADMISSION_SLIP", "WRISTBAND", "IP_DEPOSIT", "PRESCRIPTION", "LAB_REPORT", "RADREPORT", "HR_LOI", "HR_MRF" };
    private static string? DocOf(ReportDef d) => (d.Source ?? "").StartsWith("doc:", StringComparison.Ordinal) ? d.Source![4..] : null;
    private static ValidationFailed ForButton() => Invalid("source", "This design prints from a screen's print button. Use Preview in the designer to see it.");
    private static string[] SplitRoles(string? s) => (s ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static bool MayUse(string? allowed, IReadOnlyCollection<string> mine) { var r = SplitRoles(allowed); return r.Length == 0 || mine.Contains("ADMIN") || r.Any(mine.Contains); }
    private static LayoutDef Parse(string json) => JsonSerializer.Deserialize<LayoutDef>(json, Json) ?? new LayoutDef();
    private static ValidationFailed Invalid(string f, string m) => new(new Dictionary<string, string[]> { [f] = new[] { m } });
    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }

    public async Task<IEnumerable<LayoutListDto>> ListAsync(bool all)
    {
        await using var c = await _db.OpenAsync();
        var rows = await c.QueryAsync<Row>(Sql + (all ? "" : " WHERE IsActive = 1") + " ORDER BY Category, Name");
        return rows.Select(r => { var d = Parse(r.Definition); return new LayoutListDto { Id = r.Id, Code = r.Code, Name = r.Name, Description = r.Description, Category = r.Category,
            Source = d.Dataset.Source, SourceName = ReportSources.Find(d.Dataset.Source ?? "")?.Name ?? (d.Dataset.Source ?? "").Replace("form:", "Form ").Replace("sql:", "SQL query "), Roles = SplitRoles(r.Roles), Version = r.Version, Active = r.Active, PrintDoc = r.PrintDoc, PrintUse = r.PrintUse, UpdatedAt = r.UpdatedAt, UpdatedBy = r.UpdatedBy }; });
    }

    public async Task<LayoutDto> OneAsync(int id)
    {
        await using var c = await _db.OpenAsync();
        var r = await c.QuerySingleOrDefaultAsync<Row>(Sql + " WHERE LayoutId = @id", new { id }) ?? throw new NotFound("Report not found");
        return new LayoutDto { Id = r.Id, Code = r.Code, Name = r.Name, Description = r.Description, Category = r.Category, Roles = SplitRoles(r.Roles), Version = r.Version, Active = r.Active, PrintDoc = r.PrintDoc, PrintUse = r.PrintUse, Definition = Parse(r.Definition) };
    }

    public async Task<LayoutDto> SaveAsync(int? id, LayoutSave b, ReportService.Caller who)
    {
        var name = Clean(b.Name, 100);
        if (name is null || name.Length < 3) throw Invalid("name", "Enter the report name (3 characters or more)");
        if (b.Definition is null) throw Invalid("definition", "The design is missing");
        var cat = (Clean(b.Category, 10) ?? "MIS").ToUpperInvariant();
        if (!Categories.Contains(cat)) throw Invalid("category", "Choose the kind of report");
        if (string.IsNullOrWhiteSpace(b.Definition.Dataset.Source)) throw Invalid("source", "Choose the data the report shows");
        var printDoc = DocOf(b.Definition.Dataset);
        ReportDef ds;
        if (printDoc is not null)
        {
            if (!PrintDocs.Contains(printDoc)) throw Invalid("source", "Choose the print button this design is for");
            ds = new ReportDef { Source = "doc:" + printDoc };   // the screen gives the data
        }
        else (ds, _) = await _rep.DatasetAsync(b.Definition.Dataset, who, true);
        var printUse = printDoc is null ? null : (Clean(b.PrintUse, 10) ?? "").ToUpperInvariant() switch { "DEFAULT" => "DEFAULT", "CHOICE" => "CHOICE", "" or "NONE" => null, _ => throw Invalid("printUse", "Choose how the print button uses it") };
        var def = new LayoutDef { Dataset = ds, Layout = b.Definition.Layout ?? new JsonObject() };
        var json = JsonSerializer.Serialize(def, Json);
        if (json.Length > 3_000_000) throw Invalid("definition", "The design is too large (pictures make it large: use smaller images)");
        await using var c = await _db.OpenAsync();
        var wanted = (b.Roles ?? Array.Empty<string>()).Select(r => (r ?? "").Trim().ToUpperInvariant()).Where(r => r.Length > 0).Distinct().ToArray();
        if (wanted.Length > 0)
        {
            var known = (await c.QueryAsync<string>("SELECT Code FROM sec.Role WHERE Code IN @wanted", new { wanted })).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (wanted.Any(r => !known.Contains(r))) throw Invalid("roles", "Choose roles from the list");
        }
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM fx.ReportLayout WHERE Name = @name AND LayoutId <> @id", new { name, id = id ?? 0 }) > 0)
            throw new OpdConflict("A report with this name already exists");
        await using var tx = await c.BeginTransactionAsync();
        var p = new { id, name, desc = Clean(b.Description, 300), cat, json, roles = wanted.Length == 0 ? null : string.Join(",", wanted), active = b.Active ?? true, by = who.Username, printDoc, printUse };
        string code; int ver;
        if (id is null)
        {
            var dp = new DynamicParameters();
            dp.Add("@Kind", "LAYOUT"); dp.Add("@Period", "-"); dp.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
            await c.ExecuteAsync("fx.usp_NextNumber", dp, tx, commandType: CommandType.StoredProcedure);
            code = "L" + dp.Get<int>("@Number").ToString("D4"); ver = 1;
            id = await c.ExecuteScalarAsync<int>(@"INSERT fx.ReportLayout (Code, Name, Description, Category, Definition, Roles, IsActive, CreatedBy, PrintDoc, PrintUse) OUTPUT INSERTED.LayoutId
                VALUES (@code, @name, @desc, @cat, @json, @roles, @active, @by, @printDoc, @printUse)", new { code, p.name, p.desc, p.cat, p.json, p.roles, p.active, p.by, printDoc, printUse }, tx);
        }
        else
        {
            var cur = await c.QuerySingleOrDefaultAsync<Row>(Sql + " WITH (UPDLOCK) WHERE LayoutId = @id", new { id }, tx) ?? throw new NotFound("Report not found");
            code = cur.Code; ver = cur.Version + 1;
            await c.ExecuteAsync(@"UPDATE fx.ReportLayout SET Name = @name, Description = @desc, Category = @cat, Definition = @json, Roles = @roles, IsActive = @active,
                PrintDoc = @printDoc, PrintUse = @printUse, Version = Version + 1, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE LayoutId = @id", p, tx);
        }
        // one design is printed instead of the standard print; an older default becomes a choice
        if (printUse == "DEFAULT" && (b.Active ?? true))
            await c.ExecuteAsync("UPDATE fx.ReportLayout SET PrintUse = 'CHOICE' WHERE PrintDoc = @printDoc AND PrintUse = 'DEFAULT' AND LayoutId <> @id", new { printDoc, id }, tx);
        await c.ExecuteAsync("INSERT fx.ReportLayoutVersion (LayoutId, Version, Name, Definition, Note, SavedBy) VALUES (@id, @ver, @name, @json, @note, @by)",
            new { id, ver, name, json, note = Clean(b.Note, 200), by = who.Username }, tx);
        await c.ExecuteAsync("INSERT audit.ChangeLog (EntityName, EntityKey, Action, Reason, NewValues, ChangedBy) VALUES ('FxReportLayout', @code, @act, @note, NULL, @by)",
            new { code, act = ver == 1 ? "C" : "U", note = $"Version {ver}" + (Clean(b.Note, 150) is { } n ? ": " + n : ""), by = who.Username }, tx);
        await tx.CommitAsync();
        return await OneAsync(id!.Value);
    }

    public async Task<IEnumerable<LayoutVersionDto>> VersionsAsync(int id)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<LayoutVersionDto>("SELECT Version, Name, Note, SavedAt, SavedBy FROM fx.ReportLayoutVersion WHERE LayoutId = @id ORDER BY Version DESC", new { id });
    }

    public async Task<LayoutDef> VersionAsync(int id, int v)
    {
        await using var c = await _db.OpenAsync();
        var json = await c.ExecuteScalarAsync<string?>("SELECT Definition FROM fx.ReportLayoutVersion WHERE LayoutId = @id AND Version = @v", new { id, v }) ?? throw new NotFound("Version not found");
        return Parse(json);
    }

    public async Task<LayoutDto> CopyAsync(int id, ReportService.Caller who)
    {
        var src = await OneAsync(id);
        await using var c = await _db.OpenAsync();
        var name = src.Name.Length > 90 ? src.Name[..90] : src.Name;
        for (var i = 1; ; i++)
        {
            var n = i == 1 ? name + " (copy)" : $"{name} (copy {i})";
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM fx.ReportLayout WHERE Name = @n", new { n }) == 0) { name = n; break; }
        }
        return await SaveAsync(null, new LayoutSave(name, src.Description, src.Category, src.Roles, false, src.Definition, "Copied from " + src.Code, src.PrintDoc is null ? null : "CHOICE"), who);
    }

    /// <summary>The designer's preview: an unsaved design, up to 1000 rows.</summary>
    public async Task<LayoutRunResult> PreviewAsync(LayoutPreviewInput b, ReportService.Caller who)
    {
        if (b.Definition is null) throw Invalid("definition", "The design is missing");
        if (DocOf(b.Definition.Dataset) is not null) throw ForButton();
        var (ds, _) = await _rep.DatasetAsync(b.Definition.Dataset, who, true);
        var data = await _rep.RunDefinitionAsync(ds, b.From, b.To, b.Params, 1000, who, true, 400);
        return new LayoutRunResult("", "Preview", b.Definition.Layout, data);
    }

    // ---------------------------------------------------------------- running
    private async Task<(Row R, LayoutDef D)> RunnableAsync(string? code, ReportService.Caller who)
    {
        await using var c = await _db.OpenAsync();
        var r = await c.QuerySingleOrDefaultAsync<Row>(Sql + " WHERE Code = @code", new { code = (code ?? "").Trim().ToUpperInvariant() });
        if (r is null || !r.Active) throw new NotFound("This report is not available");
        if (!MayUse(r.Roles, who.Roles)) throw new Forbidden("Your role cannot run this report. Ask IT to add your role to it.");
        if (r.PrintDoc is not null) throw ForButton();
        return (r, Parse(r.Definition));
    }

    public async Task<IEnumerable<LayoutListDto>> LibraryAsync(ReportService.Caller who)
    {
        await using var c = await _db.OpenAsync();
        var rows = await c.QueryAsync<Row>(Sql + " WHERE IsActive = 1 AND PrintDoc IS NULL ORDER BY Category, Name");
        return rows.Where(r => MayUse(r.Roles, who.Roles)).Select(r => new LayoutListDto { Id = r.Id, Code = r.Code, Name = r.Name, Description = r.Description, Category = r.Category,
            Roles = SplitRoles(r.Roles), Version = r.Version, Active = true }).ToList();
    }

    /// <summary>The designs on a print button that this user may use: the default first.</summary>
    public async Task<IEnumerable<LayoutPrintDto>> PrintsAsync(string? doc, ReportService.Caller who)
    {
        var d = (doc ?? "").Trim().ToUpperInvariant();
        if (!PrintDocs.Contains(d)) throw Invalid("doc", "Unknown print");
        await using var c = await _db.OpenAsync();
        var rows = await c.QueryAsync<Row>(Sql + " WHERE IsActive = 1 AND PrintDoc = @d AND PrintUse IS NOT NULL ORDER BY CASE PrintUse WHEN 'DEFAULT' THEN 0 ELSE 1 END, Name", new { d });
        return rows.Where(r => MayUse(r.Roles, who.Roles)).Select(r => new LayoutPrintDto(r.Code, r.Name, r.PrintUse!, Parse(r.Definition).Layout)).ToList();
    }

    public async Task<LayoutRunInfo> RunInfoAsync(string? code, ReportService.Caller who)
    {
        var (r, d) = await RunnableAsync(code, who);
        var (ds, src) = await _rep.DatasetAsync(d.Dataset, who, false);
        return new LayoutRunInfo(r.Code, r.Name, r.Description, r.Category, ds.DateKey, ds.DefaultRange, ReportService.ParamsOf(ds, src), src.Columns, d.Layout);
    }

    public async Task<IEnumerable<string>> RunValuesAsync(string? code, string? key, string? q, DateOnly? from, DateOnly? to, ReportService.Caller who)
    {
        var (_, d) = await RunnableAsync(code, who);
        return await _rep.DatasetValuesAsync(d.Dataset, key, q, from, to, who);
    }

    public async Task<LayoutRunResult> RunAsync(string? code, ReportRunInput b, ReportService.Caller who)
    {
        var (r, d) = await RunnableAsync(code, who);
        var (ds, _) = await _rep.DatasetAsync(d.Dataset, who, false);
        var data = await _rep.RunDefinitionAsync(ds, b.From, b.To, b.Params, Math.Clamp(b.Limit ?? MaxRows, 1, MaxRows), who, false, 400);
        return new LayoutRunResult(r.Code, r.Name, d.Layout, data);
    }
}
