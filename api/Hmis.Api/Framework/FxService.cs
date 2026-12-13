using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Framework;

/// <summary>Studio: form designs, records entered through them, and menu changes.</summary>
public sealed partial class FxService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    public static readonly string[] Domains = { "access", "clinical", "inpatient", "diagnostics", "revenue", "supply", "governance" };
    public static readonly string[] Icons = { "folder", "clip", "layers", "users", "star", "steth", "nurse", "lab", "bill", "chart", "shield", "box", "bed", "desk" };
    private const int MaxDesignChars = 200_000;

    [GeneratedRegex("^[a-z][a-z0-9-]{1,29}$")] private static partial Regex BuiltInModuleRx();
    [GeneratedRegex("^MOD[0-9]{3,6}$")] private static partial Regex CustomModuleRx();
    [GeneratedRegex(@"^https://[^\s""'<>]+$", RegexOptions.IgnoreCase)] private static partial Regex HttpsRx();
    [GeneratedRegex(@"^[a-z0-9][a-z0-9/_.-]*\.html(\?[a-z0-9=&_.%-]*)?(#[a-z0-9_-]*)?$", RegexOptions.IgnoreCase)] private static partial Regex ScreenRx();

    private readonly Db _db;
    private readonly DataListService _lists;
    private readonly int _utcOffsetMinutes;

    public FxService(Db db, IConfiguration cfg, DataListService lists)
    {
        _db = db;
        _lists = lists;
        _utcOffsetMinutes = cfg.GetValue("Hospital:UtcOffsetMinutes", 330);
    }

    private DateTime LocalNow => DateTime.UtcNow.AddMinutes(_utcOffsetMinutes);
    private DateOnly Today => DateOnly.FromDateTime(LocalNow);
    private string FinancialYear
    {
        get
        {
            var n = LocalNow;
            var start = n.Month >= 4 ? n.Year : n.Year - 1;
            return $"{start % 100:D2}-{(start + 1) % 100:D2}";
        }
    }

    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static ValidationFailed Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = new[] { message } });
    private static string[] SplitRoles(string? s) => (s ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static bool MayUse(string? allowed, IReadOnlyCollection<string> mine)
    {
        var r = SplitRoles(allowed);
        return r.Length == 0 || mine.Contains("ADMIN") || r.Any(mine.Contains);
    }

    private static async Task<int> NextNumber(SqlConnection c, IDbTransaction? tx, string kind, string period)
    {
        var p = new DynamicParameters();
        p.Add("@Kind", kind);
        p.Add("@Period", period);
        p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
        await c.ExecuteAsync("fx.usp_NextNumber", p, tx, commandType: CommandType.StoredProcedure);
        return p.Get<int>("@Number");
    }

    private static Task Audit(SqlConnection c, IDbTransaction? tx, string entity, string key, string action, object? newValues, string by, string? reason = null, int? facilityId = null) =>
        c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, Reason, NewValues, ChangedBy, FacilityId)
                         VALUES (@entity, @key, @action, @reason, @json, @by, @facilityId)",
            new { entity, key, action, reason, by, facilityId, json = newValues is null ? null : JsonSerializer.Serialize(newValues, Json) }, tx);

    /// <summary>Role codes that exist, from a list the client sent. Unknown codes are an error.</summary>
    private static async Task<string?> RolesText(SqlConnection c, string[]? roles, string field)
    {
        var wanted = (roles ?? Array.Empty<string>()).Select(r => (r ?? "").Trim().ToUpperInvariant()).Where(r => r.Length > 0).Distinct().ToArray();
        if (wanted.Length == 0) return null;
        var known = (await c.QueryAsync<string>("SELECT Code FROM sec.Role WHERE Code IN @wanted", new { wanted })).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var bad = wanted.FirstOrDefault(r => !known.Contains(r));
        if (bad is not null) throw Invalid(field, $"Role {bad} does not exist");
        var text = string.Join(",", wanted);
        if (text.Length > 400) throw Invalid(field, "Too many roles");
        return text;
    }

    // ================================================================== small lists

    public async Task<Dictionary<string, List<CodeName>>> LookupsAsync()
    {
        await using var c = await _db.OpenAsync();
        var rows = await c.QueryAsync<(string TypeCode, string Code, string Name)>(
            "SELECT TypeCode, Code, Name FROM core.LookupValue WHERE IsActive = 1 ORDER BY TypeCode, SortOrder, Name");
        return rows.GroupBy(r => r.TypeCode).ToDictionary(g => g.Key, g => g.Select(r => new CodeName(r.Code, r.Name)).ToList());
    }

    public async Task<IEnumerable<ListType>> ListsAsync()
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<ListType>("SELECT TypeCode AS Type, Name FROM core.LookupType ORDER BY Name");
    }

    public async Task<IEnumerable<CodeName>> RolesAsync()
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<CodeName>("SELECT Code, Name FROM sec.Role ORDER BY Name");
    }

    public async Task<IEnumerable<DoctorPick>> DoctorsAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<DoctorPick>(@"
            SELECT d.DoctorId AS Id, d.FullName AS Name, dep.Name AS DepartmentName
              FROM opd.Doctor d JOIN core.Department dep ON dep.DepartmentId = d.DepartmentId
             WHERE d.FacilityId = @facilityId AND d.IsActive = 1
             ORDER BY d.FullName", new { facilityId });
    }

    // ================================================================== form designs

    private sealed class FormRow
    {
        public int Id { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string DraftDefinition { get; set; } = "{}";
        public int PublishedVersion { get; set; }
        public bool HasDraftChanges { get; set; }
        public string? EntryRoles { get; set; }
        public string? ViewRoles { get; set; }
        public string? ModifyRoles { get; set; }
        public string? PilotRoles { get; set; }
        public int ReleasedVersion { get; set; }
        public bool Active { get; set; }
        public int RecordCount { get; set; }
        public DateTime CreatedAt { get; set; }
        public string CreatedBy { get; set; } = "";
        public DateTime? UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }

    private const string FormSql = @"
        SELECT f.FormId AS Id, f.Code, f.Name, f.Description, f.DraftDefinition, f.PublishedVersion, f.HasDraftChanges, f.EntryRoles, f.ViewRoles, f.ModifyRoles, f.PilotRoles, f.ReleasedVersion,
               f.IsActive AS Active, (SELECT COUNT(*) FROM fx.FormRecord r WHERE r.FormId = f.FormId) AS RecordCount,
               f.CreatedAt, f.CreatedBy, f.UpdatedAt, f.UpdatedBy
          FROM fx.Form f";

    private static FormDef ParseDef(string json) => JsonSerializer.Deserialize<FormDef>(json, Json) ?? new FormDef();

    public async Task<IEnumerable<FormListDto>> FormsAsync(bool includeInactive)
    {
        await using var c = await _db.OpenAsync();
        var rows = await c.QueryAsync<FormRow>(FormSql + (includeInactive ? "" : " WHERE f.IsActive = 1") + " ORDER BY f.Name");
        return rows.Select(r => new FormListDto
        {
            Id = r.Id, Code = r.Code, Name = r.Name, Description = r.Description, PublishedVersion = r.PublishedVersion, HasDraftChanges = r.HasDraftChanges,
            EntryRoles = SplitRoles(r.EntryRoles), ViewRoles = r.ViewRoles is null ? null : SplitRoles(r.ViewRoles), ModifyRoles = r.ModifyRoles is null ? null : SplitRoles(r.ModifyRoles), PilotRoles = SplitRoles(r.PilotRoles), ReleasedVersion = r.ReleasedVersion, Active = r.Active, RecordCount = r.RecordCount,
            CreatedAt = r.CreatedAt, CreatedBy = r.CreatedBy, UpdatedAt = r.UpdatedAt, UpdatedBy = r.UpdatedBy
        });
    }

    public async Task<FormDto> FormAsync(int id)
    {
        await using var c = await _db.OpenAsync();
        return await FormAsync(c, null, id);
    }

    private static async Task<FormDto> FormAsync(SqlConnection c, IDbTransaction? tx, int id)
    {
        var r = await c.QuerySingleOrDefaultAsync<FormRow>(FormSql + " WHERE f.FormId = @id", new { id }, tx) ?? throw new NotFound("Form not found");
        var pub = r.PublishedVersion > 0
            ? await c.ExecuteScalarAsync<string?>("SELECT Definition FROM fx.FormVersion WHERE FormId = @id AND Version = @v", new { id, v = r.PublishedVersion }, tx)
            : null;
        return new FormDto
        {
            Id = r.Id, Code = r.Code, Name = r.Name, Description = r.Description, PublishedVersion = r.PublishedVersion, HasDraftChanges = r.HasDraftChanges,
            EntryRoles = SplitRoles(r.EntryRoles), ViewRoles = r.ViewRoles is null ? null : SplitRoles(r.ViewRoles), ModifyRoles = r.ModifyRoles is null ? null : SplitRoles(r.ModifyRoles), PilotRoles = SplitRoles(r.PilotRoles), ReleasedVersion = r.ReleasedVersion, Active = r.Active, RecordCount = r.RecordCount,
            Definition = ParseDef(r.DraftDefinition), PublishedDefinition = pub is null ? null : ParseDef(pub)
        };
    }

    private sealed record DraftIn(string Name, string? Description, string? Roles, string? Pilot, bool Active, string DefinitionJson, string? ViewRoles, string? ModifyRoles);

    /// <summary>A View or Modify list: null stays null (same as the add list); an empty list is stored as '' (everyone).</summary>
    private static async Task<string?> LevelRolesText(SqlConnection c, string[]? roles, string field) =>
        roles is null ? null : (await RolesText(c, roles, field) ?? "");

    private static async Task<DraftIn> ReadDraft(SqlConnection c, FormSave body, int? exceptId)
    {
        var name = Clean(body.Name, 100);
        if (name is null || name.Length < 3) throw Invalid("name", "Enter the form name (3 characters or more)");
        if (body.Definition is null) throw Invalid("definition", "The design is missing");
        FormRules.Tidy(body.Definition);
        if (body.Definition.Sections.Count > 30) throw Invalid("definition", "A form can have at most 30 sections");
        if (FormRules.AllFields(body.Definition).Count() > FormRules.MaxFields) throw Invalid("definition", $"A form can have at most {FormRules.MaxFields} fields");
        var json = JsonSerializer.Serialize(body.Definition, Json);
        if (json.Length > MaxDesignChars) throw Invalid("definition", "The design is too large");
        var clash = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM fx.Form WHERE Name = @name AND FormId <> @id", new { name, id = exceptId ?? 0 });
        if (clash > 0) throw new OpdConflict("A form with this name already exists");
        return new DraftIn(name, Clean(body.Description, 300), await RolesText(c, body.EntryRoles, "entryRoles"), await RolesText(c, body.PilotRoles, "pilotRoles"), body.Active ?? true, json,
            await LevelRolesText(c, body.ViewRoles, "viewRoles"), await LevelRolesText(c, body.ModifyRoles, "modifyRoles"));
    }

    public async Task<FormDto> CreateFormAsync(FormSave body, string by)
    {
        await using var c = await _db.OpenAsync();
        var d = await ReadDraft(c, body, null);
        await using var tx = await c.BeginTransactionAsync();
        var code = "F" + (await NextNumber(c, tx, "FORM", "-")).ToString("D4");
        var id = await c.ExecuteScalarAsync<int>(@"
            INSERT fx.Form (Code, Name, Description, DraftDefinition, EntryRoles, ViewRoles, ModifyRoles, PilotRoles, IsActive, CreatedBy)
            OUTPUT INSERTED.FormId VALUES (@code, @Name, @Description, @DefinitionJson, @Roles, @ViewRoles, @ModifyRoles, @Pilot, @Active, @by)",
            new { code, d.Name, d.Description, d.DefinitionJson, d.Roles, d.ViewRoles, d.ModifyRoles, d.Pilot, d.Active, by }, tx);
        await Audit(c, tx, "FxForm", code, "C", new { d.Name, d.Roles, d.Active }, by);
        await tx.CommitAsync();
        return await FormAsync(c, null, id);
    }

    public async Task<FormDto> SaveFormAsync(int id, FormSave body, string by)
    {
        await using var c = await _db.OpenAsync();
        var d = await ReadDraft(c, body, id);
        await using var tx = await c.BeginTransactionAsync();
        var old = await c.QuerySingleOrDefaultAsync<(string Code, string Draft, string Name, string? Roles, bool Active, string? ViewRoles, string? ModifyRoles)>(
            "SELECT Code, DraftDefinition AS Draft, Name, EntryRoles AS Roles, IsActive AS Active, ViewRoles, ModifyRoles FROM fx.Form WITH (UPDLOCK) WHERE FormId = @id", new { id }, tx);
        if (old.Code is null) throw new NotFound("Form not found");
        var changed = old.Draft != d.DefinitionJson;
        await c.ExecuteAsync(@"
            UPDATE fx.Form SET Name = @Name, Description = @Description, DraftDefinition = @DefinitionJson, EntryRoles = @Roles, ViewRoles = @ViewRoles, ModifyRoles = @ModifyRoles, PilotRoles = @Pilot, IsActive = @Active,
                   HasDraftChanges = CASE WHEN @changed = 1 THEN 1 ELSE HasDraftChanges END, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
             WHERE FormId = @id", new { id, d.Name, d.Description, d.DefinitionJson, d.Roles, d.ViewRoles, d.ModifyRoles, d.Pilot, d.Active, changed, by }, tx);
        await c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, OldValues, NewValues, ChangedBy)
                               VALUES ('FxForm', @Code, 'U', @oldJson, @newJson, @by)",
            new
            {
                old.Code, by,
                oldJson = JsonSerializer.Serialize(new { name = old.Name, roles = old.Roles, viewRoles = old.ViewRoles, modifyRoles = old.ModifyRoles, active = old.Active, design = "" }, Json),
                newJson = JsonSerializer.Serialize(new { name = d.Name, roles = d.Roles, viewRoles = d.ViewRoles, modifyRoles = d.ModifyRoles, active = d.Active, design = changed ? "changed" : "" }, Json)
            }, tx);
        await tx.CommitAsync();
        return await FormAsync(c, null, id);
    }

    public async Task<FormDto> PublishAsync(int id, string by)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var row = await c.QuerySingleOrDefaultAsync<(string Code, string Draft, int Version)>(
            "SELECT Code, DraftDefinition AS Draft, PublishedVersion AS Version FROM fx.Form WITH (UPDLOCK) WHERE FormId = @id", new { id }, tx);
        if (row.Code is null) throw new NotFound("Form not found");
        var def = ParseDef(row.Draft);
        FormDef? previous = null;
        if (row.Version > 0)
            previous = ParseDef(await c.ExecuteScalarAsync<string>("SELECT Definition FROM fx.FormVersion WHERE FormId = @id AND Version = @v", new { id, v = row.Version }, tx) ?? "{}");
        var lists = (await c.QueryAsync<string>("SELECT TypeCode FROM core.LookupType", transaction: tx)).ToHashSet();
        var dataLists = await _lists.ActiveCodesAsync(c, tx);
        var problems = FormRules.Check(def, lists, previous, dataLists);
        if (problems.Count > 0) throw new DesignInvalid(problems);
        var version = row.Version + 1;
        await c.ExecuteAsync("INSERT fx.FormVersion (FormId, Version, Definition, PublishedBy) VALUES (@id, @version, @Draft, @by)",
            new { id, version, row.Draft, by }, tx);
        // With pilot roles the new version goes to them first; everyone else keeps the released version until Release.
        await c.ExecuteAsync(@"UPDATE fx.Form SET PublishedVersion = @version, HasDraftChanges = 0,
                   ReleasedVersion = CASE WHEN PilotRoles IS NULL THEN @version ELSE ReleasedVersion END,
                   UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE FormId = @id",
            new { id, version, by }, tx);
        await Audit(c, tx, "FxForm", row.Code, "U", new { published = version }, by, "Published");
        await tx.CommitAsync();
        return await FormAsync(c, null, id);
    }

    /// <summary>Gives the newest published version to everyone (ends the pilot).</summary>
    public async Task<FormDto> ReleaseAsync(int id, string by)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var row = await c.QuerySingleOrDefaultAsync<(string Code, int Published, int Released)>(
            "SELECT Code, PublishedVersion AS Published, ReleasedVersion AS Released FROM fx.Form WITH (UPDLOCK) WHERE FormId = @id", new { id }, tx);
        if (row.Code is null) throw new NotFound("Form not found");
        if (row.Published == 0) throw new OpdConflict("Publish the form first");
        if (row.Released == row.Published) throw new OpdConflict($"Version {row.Published} is already released to everyone");
        await c.ExecuteAsync("UPDATE fx.Form SET ReleasedVersion = PublishedVersion, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE FormId = @id", new { id, by }, tx);
        await Audit(c, tx, "FxForm", row.Code, "U", new { released = row.Published }, by, "Released to everyone");
        await tx.CommitAsync();
        return await FormAsync(c, null, id);
    }

    public async Task<FormDto> CopyFormAsync(int id, string by)
    {
        await using var c = await _db.OpenAsync();
        var src = await FormAsync(c, null, id);
        var name = "Copy of " + src.Name;
        for (var i = 2; await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM fx.Form WHERE Name = @n", new { n = name.Length > 100 ? name[..100] : name }) > 0; i++)
            name = $"Copy {i} of {src.Name}";
        return await CreateFormAsync(new FormSave(name.Length > 100 ? name[..100] : name, src.Description, src.EntryRoles, true, src.Definition, src.PilotRoles, src.ViewRoles, src.ModifyRoles), by);
    }

    // ================================================================== using a published form

    /// <summary>What a person is doing with a form: read records, add a record, or change or cancel one.</summary>
    private enum Need { Read, Create, Modify }

    private sealed class PublishedRow
    {
        public int FormId { get; set; }
        public string Code { get; set; } = "";
        public string? ViewRoles { get; set; }
        public string? ModifyRoles { get; set; }
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public int Version { get; set; }
        public bool Active { get; set; }
        public string? Roles { get; set; }
        public string? Def { get; set; }
        public int ReleasedVersion { get; set; }
        public string? PilotRoles { get; set; }
    }

    private sealed record Published(int FormId, string Code, string Name, string? Description, int Version, FormDef Def);

    private static async Task<Published> PublishedAsync(SqlConnection c, IDbTransaction? tx, string? code, IReadOnlyCollection<string> roles, Need need = Need.Read)
    {
        var row = await c.QuerySingleOrDefaultAsync<PublishedRow>(@"
            SELECT f.FormId, f.Code, f.Name, f.Description, f.PublishedVersion AS Version, f.ReleasedVersion, f.PilotRoles, f.IsActive AS Active, f.EntryRoles AS Roles,
                   f.ViewRoles, f.ModifyRoles
              FROM fx.Form f WHERE f.Code = @code", new { code = (code ?? "").Trim().ToUpperInvariant() }, tx);
        if (row is null || !row.Active || row.Version == 0) throw new NotFound("This form is not published yet");
        // Pilot users (and administrators) get the newest published version; everyone else the released one.
        var pilot = SplitRoles(row.PilotRoles);
        var inPilot = pilot.Length > 0 && (roles.Contains("ADMIN") || pilot.Any(roles.Contains));
        var version = inPilot ? row.Version : row.ReleasedVersion;
        if (version == 0) throw new NotFound("This form is still being tried out by the pilot users");
        // Reading needs View (or Create or Modify). Adding a record needs Create (EntryRoles). Changing or cancelling needs Modify.
        // A View or Modify list that is not set falls back to the Create list.
        var allowed = need switch
        {
            Need.Create => MayUse(row.Roles, roles),
            Need.Modify => MayUse(row.ModifyRoles ?? row.Roles, roles),
            _ => MayUse(row.ViewRoles ?? row.Roles, roles) || MayUse(row.Roles, roles) || MayUse(row.ModifyRoles ?? row.Roles, roles),
        };
        if (!allowed)
            throw new Forbidden(need switch
            {
                Need.Create => "Your role cannot add records to this form. Ask IT to give your role Create on it.",
                Need.Modify => "Your role cannot change records on this form. Ask IT to give your role Modify on it.",
                _ => "Your role cannot use this form. Ask IT to give your role View on it.",
            });
        row.Version = version;
        row.Def = await c.ExecuteScalarAsync<string?>("SELECT Definition FROM fx.FormVersion WHERE FormId = @FormId AND Version = @version", new { row.FormId, version }, tx);
        if (row.Def is null) throw new NotFound("This form is not published yet");
        return new Published(row.FormId, row.Code, row.Name, row.Description, row.Version, ParseDef(row.Def));
    }

    public async Task<FormRunDto> RunAsync(string? code, IReadOnlyCollection<string> roles)
    {
        await using var c = await _db.OpenAsync();
        var p = await PublishedAsync(c, null, code, roles);
        return new FormRunDto(p.FormId, p.Code, p.Name, p.Description, p.Version, p.Def);
    }

    // ================================================================== records

    private const string RecordSql = @"
        SELECT r.RecordId AS Id, f.Code AS FormCode, r.RecordNo, r.FormVersion, p.Uhid,
               CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName, r.Summary, r.Status, r.CancelReason, r.RowVer,
               r.CreatedAt, r.CreatedBy, r.UpdatedAt, r.UpdatedBy";

    private sealed class RecordRow
    {
        public long Id { get; set; }
        public string FormCode { get; set; } = "";
        public string RecordNo { get; set; } = "";
        public int FormVersion { get; set; }
        public string? Uhid { get; set; }
        public string? PatientName { get; set; }
        public string? Summary { get; set; }
        public string Status { get; set; } = "";
        public string? CancelReason { get; set; }
        public int RowVer { get; set; }
        public DateTime CreatedAt { get; set; }
        public string CreatedBy { get; set; } = "";
        public DateTime? UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
        public string? Data { get; set; }
        public int FormId { get; set; }
        public int FacilityId { get; set; }
    }

    private static RecordDto ToDto(RecordRow r, bool withData) => new()
    {
        Id = r.Id, FormCode = r.FormCode, RecordNo = r.RecordNo, FormVersion = r.FormVersion, Uhid = r.Uhid,
        PatientName = string.IsNullOrWhiteSpace(r.PatientName) ? null : r.PatientName, Summary = r.Summary, Status = r.Status,
        CancelReason = r.CancelReason, RowVer = r.RowVer, CreatedAt = r.CreatedAt, CreatedBy = r.CreatedBy, UpdatedAt = r.UpdatedAt, UpdatedBy = r.UpdatedBy,
        Data = withData && r.Data is not null ? JsonSerializer.Deserialize<JsonElement>(r.Data) : null
    };

    private static string Like(string s) => "%" + s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[") + "%";

    public async Task<IEnumerable<RecordDto>> RecordsAsync(string? form, int facilityId, IReadOnlyCollection<string> roles, string? q, string? uhid, bool cancelled, int limit, bool withData = false)
    {
        await using var c = await _db.OpenAsync();
        var p = await PublishedAsync(c, null, form, roles);
        var term = Clean(q, 60)?.ToUpperInvariant();
        var rows = await c.QueryAsync<RecordRow>(RecordSql + (withData ? ", r.Data" : "") + @"
              FROM fx.FormRecord r JOIN fx.Form f ON f.FormId = r.FormId LEFT JOIN pat.Patient p ON p.PatientId = r.PatientId
             WHERE r.FormId = @formId AND r.FacilityId = @facilityId
               AND (@cancelled = 1 OR r.Status = 'ACTIVE')
               AND (@uhid IS NULL OR p.Uhid = @uhid)
               AND (@term IS NULL OR r.RecordNo LIKE @like ESCAPE '\' OR r.SearchText LIKE @like ESCAPE '\' OR p.Uhid LIKE @like ESCAPE '\' OR p.SearchName LIKE @like ESCAPE '\')
             ORDER BY r.RecordId DESC
             OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY",
            new { formId = p.FormId, facilityId, cancelled, uhid = Clean(uhid, 20), term, like = term is null ? null : Like(term), limit = Math.Clamp(limit, 1, withData ? 5000 : 500) });
        return rows.Select(r => ToDto(r, withData));
    }

    private static async Task<RecordRow> RecordRowAsync(SqlConnection c, IDbTransaction? tx, long id, int facilityId, bool forUpdate)
    {
        var row = await c.QuerySingleOrDefaultAsync<RecordRow>(RecordSql + @", r.Data, r.FormId, r.FacilityId
              FROM fx.FormRecord r " + (forUpdate ? "WITH (UPDLOCK) " : "") + @"JOIN fx.Form f ON f.FormId = r.FormId LEFT JOIN pat.Patient p ON p.PatientId = r.PatientId
             WHERE r.RecordId = @id", new { id }, tx);
        if (row is null || row.FacilityId != facilityId) throw new NotFound("Record not found");
        return row;
    }

    public async Task<RecordDto> RecordAsync(long id, int facilityId, IReadOnlyCollection<string> roles)
    {
        await using var c = await _db.OpenAsync();
        var row = await RecordRowAsync(c, null, id, facilityId, false);
        await PublishedAsync(c, null, row.FormCode, roles);
        return ToDto(row, true);
    }

    public async Task<RecordDto> CreateRecordAsync(string? form, RecordSave body, int facilityId, IReadOnlyCollection<string> roles, string by)
    {
        await using var c = await _db.OpenAsync();
        var p = await PublishedAsync(c, null, form, roles, Need.Create);
        var v = await CleanValues(c, p.Def, body.Data, null, facilityId);
        await using var tx = await c.BeginTransactionAsync();
        var fy = FinancialYear;
        var n = await NextNumber(c, tx, "REC:" + p.Code, fy);
        var recordNo = $"{p.Code}/{fy}/{n:D6}";
        var id = await c.ExecuteScalarAsync<long>(@"
            INSERT fx.FormRecord (FormId, FormVersion, FacilityId, RecordNo, PatientId, Data, Summary, SearchText, CreatedBy)
            OUTPUT INSERTED.RecordId VALUES (@FormId, @Version, @facilityId, @recordNo, @PatientId, @Json, @Summary, @Search, @by)",
            new { p.FormId, p.Version, facilityId, recordNo, v.PatientId, v.Json, v.Summary, v.Search, by }, tx);
        await c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, NewValues, ChangedBy, FacilityId)
                               VALUES ('FxRecord', @recordNo, 'C', @Json, @by, @facilityId)", new { recordNo, v.Json, by, facilityId }, tx);
        await tx.CommitAsync();
        return ToDto(await RecordRowAsync(c, null, id, facilityId, false), true);
    }

    public async Task<RecordDto> UpdateRecordAsync(long id, RecordSave body, int facilityId, IReadOnlyCollection<string> roles, string by)
    {
        await using var c = await _db.OpenAsync();
        var current = await RecordRowAsync(c, null, id, facilityId, false);
        var p = await PublishedAsync(c, null, current.FormCode, roles, Need.Modify);
        if (current.Status != "ACTIVE") throw new OpdConflict("This record is cancelled and cannot be changed");
        var v = await CleanValues(c, p.Def, body.Data, current.Data, facilityId);
        await using var tx = await c.BeginTransactionAsync();
        var row = await RecordRowAsync(c, tx, id, facilityId, true);
        if (row.Status != "ACTIVE") throw new OpdConflict("This record is cancelled and cannot be changed");
        if (body.RowVer != row.RowVer) throw new OpdConflict("Someone else changed this record after you opened it. Open it again to see their changes.");
        await c.ExecuteAsync(@"
            UPDATE fx.FormRecord SET Data = @Json, Summary = @Summary, SearchText = @Search, PatientId = @PatientId, FormVersion = @Version,
                   RowVer = RowVer + 1, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
             WHERE RecordId = @id",
            new { id, v.Json, v.Summary, v.Search, v.PatientId, p.Version, by }, tx);
        // The values before the change, so the history can be read back.
        await c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, OldValues, NewValues, ChangedBy, FacilityId)
                               VALUES ('FxRecord', @RecordNo, 'U', @Data, @Json, @by, @facilityId)", new { row.RecordNo, row.Data, v.Json, by, facilityId }, tx);
        await tx.CommitAsync();
        return ToDto(await RecordRowAsync(c, null, id, facilityId, false), true);
    }

    public async Task<RecordDto> CancelRecordAsync(long id, RecordCancel body, int facilityId, IReadOnlyCollection<string> roles, string by)
    {
        var reason = Clean(body.Reason, 300);
        if (reason is null || reason.Length < 5) throw Invalid("reason", "Give the reason for cancelling (5 characters or more)");
        await using var c = await _db.OpenAsync();
        var current = await RecordRowAsync(c, null, id, facilityId, false);
        await PublishedAsync(c, null, current.FormCode, roles, Need.Modify);
        await using var tx = await c.BeginTransactionAsync();
        var n = await c.ExecuteAsync(@"
            UPDATE fx.FormRecord SET Status = 'CANCELLED', CancelReason = @reason, RowVer = RowVer + 1, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
             WHERE RecordId = @id AND Status = 'ACTIVE'", new { id, reason, by }, tx);
        if (n == 0) throw new OpdConflict("This record is already cancelled");
        await Audit(c, tx, "FxRecord", current.RecordNo, "U", new { status = "CANCELLED" }, by, reason, facilityId);
        await tx.CommitAsync();
        return ToDto(await RecordRowAsync(c, null, id, facilityId, false), true);
    }

    /// <summary>The record now, and every earlier state from the audit log (newest first), for Tracking.</summary>
    public async Task<RecordHistoryDto> RecordHistoryAsync(long id, int facilityId, IReadOnlyCollection<string> roles)
    {
        await using var c = await _db.OpenAsync();
        var row = await RecordRowAsync(c, null, id, facilityId, false);
        await PublishedAsync(c, null, row.FormCode, roles);
        var entries = await c.QueryAsync<HistoryRow>(@"
            SELECT TOP (200) ChangedAt AS At, ChangedBy AS [By], Action, Reason, OldValues, NewValues
              FROM audit.ChangeLog WHERE EntityName = 'FxRecord' AND EntityKey = @RecordNo
             ORDER BY ChangedAt DESC, ChangeLogId DESC", new { row.RecordNo });
        return new RecordHistoryDto(ToDto(row, true), entries.Select(e => new HistoryItem(
            DateTime.SpecifyKind(e.At, DateTimeKind.Utc), e.By, e.Action, e.Reason,
            e.OldValues is null ? null : JsonSerializer.Deserialize<JsonElement>(e.OldValues),
            e.NewValues is null ? null : JsonSerializer.Deserialize<JsonElement>(e.NewValues))).ToList());
    }

    private sealed class HistoryRow
    {
        public DateTime At { get; set; }
        public string By { get; set; } = "";
        public string Action { get; set; } = "";
        public string? Reason { get; set; }
        public string? OldValues { get; set; }
        public string? NewValues { get; set; }
    }

    /// <summary>Published versions of a form, newest first.</summary>
    public async Task<IEnumerable<FormVersionDto>> FormVersionsAsync(int id)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<FormVersionDto>(@"SELECT Version, PublishedAt, PublishedBy FROM fx.FormVersion WHERE FormId = @id ORDER BY Version DESC", new { id });
    }

    public async Task<FormDef> FormVersionAsync(int id, int version)
    {
        await using var c = await _db.OpenAsync();
        var json = await c.ExecuteScalarAsync<string?>("SELECT Definition FROM fx.FormVersion WHERE FormId = @id AND Version = @version", new { id, version })
                   ?? throw new NotFound("That version does not exist");
        return ParseDef(json);
    }

    // ================================================================== checking entered values

    private sealed record CleanResult(string Json, string? Summary, string? Search, long? PatientId);

    private async Task<CleanResult> CleanValues(SqlConnection c, FormDef def, Dictionary<string, JsonElement>? input, string? oldJson, int facilityId)
    {
        input ??= new();
        var fields = FormRules.AllFields(def).Where(FormRules.HasValue).ToList();
        var src = new FormRules.Sources();
        var listTypes = fields.Select(f => f.List).Concat(fields.SelectMany(f => f.Columns ?? new()).Select(x => x.List))
            .Where(x => !string.IsNullOrEmpty(x)).Distinct().ToArray();
        if (listTypes.Length > 0)
        {
            var rows = await c.QueryAsync<(string TypeCode, string Code, string Name)>(
                "SELECT TypeCode, Code, Name FROM core.LookupValue WHERE IsActive = 1 AND TypeCode IN @listTypes", new { listTypes });
            foreach (var g in rows.GroupBy(r => r.TypeCode)) src.Lists[g.Key] = g.ToDictionary(r => r.Code, r => r.Name);
        }

        var vals = new Dictionary<string, object?>();
        var errors = new Dictionary<string, string[]>();
        var pendingSearch = new Dictionary<string, List<(string Code, string? Name)>>();
        long? patientId = null;
        string? PickId(JsonElement? e, string prop)
        {
            if (e is not { ValueKind: JsonValueKind.Object } o || !o.TryGetProperty(prop, out var x)) return null;
            return x.ValueKind switch { JsonValueKind.String => x.GetString(), JsonValueKind.Number => x.GetRawText(), _ => null };
        }

        foreach (var f in fields)
        {
            JsonElement? e = input.TryGetValue(f.Key, out var je) ? je : null;
            switch (f.Type)
            {
                case "calc": vals[f.Key] = null; break;
                case "patient":
                {
                    var uhid = Clean(PickId(e, "uhid"), 20);
                    if (uhid is null) { vals[f.Key] = null; break; }
                    var pr = await c.QuerySingleOrDefaultAsync<(long PatientId, string Uhid, string Name)>(
                        "SELECT PatientId, Uhid, CONCAT_WS(' ', FirstName, MiddleName, LastName) AS Name FROM pat.Patient WHERE Uhid = @uhid", new { uhid });
                    if (pr.Uhid is null) { errors[f.Key] = new[] { "Choose a registered patient" }; vals[f.Key] = null; break; }
                    patientId = pr.PatientId;
                    vals[f.Key] = new Dictionary<string, object?> { ["uhid"] = pr.Uhid, ["name"] = pr.Name };
                    break;
                }
                case "doctor":
                case "department":
                case "employee":
                {
                    if (!int.TryParse(PickId(e, "id"), out var pid)) { vals[f.Key] = null; break; }
                    var sql = f.Type switch
                    {
                        "doctor" => "SELECT FullName FROM opd.Doctor WHERE DoctorId = @pid AND FacilityId = @facilityId",
                        "department" => "SELECT Name FROM core.Department WHERE DepartmentId = @pid AND FacilityId = @facilityId",
                        _ => "SELECT CONCAT_WS(' ', FirstName, MiddleName, LastName) FROM hr.Employee WHERE EmployeeId = @pid AND FacilityId = @facilityId"
                    };
                    var name = await c.ExecuteScalarAsync<string?>(sql, new { pid, facilityId });
                    if (name is null) { errors[f.Key] = new[] { "Choose from the list" }; vals[f.Key] = null; break; }
                    vals[f.Key] = new Dictionary<string, object?> { ["id"] = pid, ["name"] = name };
                    break;
                }
                case "search":
                {
                    // { code, name } or a list of them; the names are taken from the list, not from the browser.
                    var picked = new List<(string Code, string? Name)>();
                    void AddPick(JsonElement x)
                    {
                        if (x.ValueKind != JsonValueKind.Object) return;
                        var pc = PickId(x, "code");
                        if (string.IsNullOrEmpty(pc)) return;
                        var pn = x.TryGetProperty("name", out var nx) && nx.ValueKind == JsonValueKind.String ? nx.GetString() : null;
                        picked.Add((pc.Length > 100 ? pc[..100] : pc, pn));
                    }
                    if (e is { ValueKind: JsonValueKind.Array } many) { foreach (var x in many.EnumerateArray().Take(100)) AddPick(x); }
                    else if (e is { } single) AddPick(single);
                    pendingSearch[f.Key] = picked;
                    vals[f.Key] = null;
                    break;
                }
                case "grid":
                {
                    var rows = new List<Dictionary<string, object?>>();
                    if (e is { ValueKind: JsonValueKind.Array } arr)
                        foreach (var r in arr.EnumerateArray().Take(FormRules.MaxGridRows + 1))
                        {
                            var o = new Dictionary<string, object?>();
                            foreach (var col in f.Columns ?? new())
                            {
                                JsonElement? ce = r.ValueKind == JsonValueKind.Object && r.TryGetProperty(col.Key, out var x) ? x : null;
                                o[col.Key] = FormRules.ReadPlain(col, ce, out var colErr);
                                if (colErr is not null && !errors.ContainsKey(f.Key)) errors[f.Key] = new[] { $"Row {rows.Count + 1}, {col.Label}: {colErr.ToLowerInvariant()}" };
                            }
                            if (o.Values.Any(v => !FormRules.IsEmpty(v))) rows.Add(o);
                        }
                    vals[f.Key] = rows;
                    break;
                }
                default:
                {
                    vals[f.Key] = FormRules.ReadPlain(f, e, out var err);
                    if (err is not null) errors[f.Key] = new[] { err };
                    break;
                }
            }
        }

        // Choices from data lists and "Type and search" fields: check the codes against the list,
        // filtered by the "filter by" field's value. A field waits until its filter field is resolved.
        string? ParentOf(FieldDef f)
        {
            if (string.IsNullOrEmpty(f.ParentKey) || !vals.TryGetValue(f.ParentKey, out var pv) || pv is null) return null;
            return pv switch
            {
                string ps => ps.Length == 0 ? null : ps,
                decimal pd => pd.ToString(CultureInfo.InvariantCulture),
                bool pb => pb ? "true" : "false",
                Dictionary<string, object?> po => Convert.ToString(po.GetValueOrDefault("code") ?? po.GetValueOrDefault("id") ?? po.GetValueOrDefault("uhid"), CultureInfo.InvariantCulture),
                _ => null
            };
        }
        async Task ResolveAsync(FieldDef f)
        {
            var parent = ParentOf(f);
            if (f.Type == "search")
            {
                var picked = pendingSearch.TryGetValue(f.Key, out var pk) ? pk : new List<(string Code, string? Name)>();
                if (f.Multiple != true && picked.Count > 1) picked = picked.Take(1).ToList();
                if (picked.Count == 0) { vals[f.Key] = f.Multiple == true ? new List<Dictionary<string, object?>>() : null; return; }
                var names = !string.IsNullOrEmpty(f.DataList)
                    ? await _lists.LookupAsync(c, f.DataList, facilityId, parent, picked.Select(x => x.Code).ToArray())
                    : FormRules.OptionsOf(f, src).GroupBy(o => o.Code).ToDictionary(g => g.Key, g => g.First().Name);
                if (picked.Any(x => !names.ContainsKey(x.Code))) { errors[f.Key] = new[] { "Choose from the list" }; vals[f.Key] = null; return; }
                var chosen = picked.Select(x => new Dictionary<string, object?> { ["code"] = x.Code, ["name"] = names[x.Code] }).ToList();
                vals[f.Key] = f.Multiple == true ? chosen : chosen[0];
                return;
            }
            var codes = vals.GetValueOrDefault(f.Key) switch
            {
                string cs when cs.Length > 0 => new List<string> { cs },
                List<string> cl => cl,
                _ => new List<string>()
            };
            src.DataLists[f.Key] = codes.Count == 0 ? new Dictionary<string, string>() : await _lists.LookupAsync(c, f.DataList!, facilityId, parent, codes);
        }
        var pending = fields.Where(f => f.Type == "search" || (!string.IsNullOrEmpty(f.DataList) && f.Type is "select" or "radio" or "multi")).ToList();
        for (var round = 0; pending.Count > 0 && round < 10; round++)
            foreach (var f in pending.ToList())
            {
                if (!string.IsNullOrEmpty(f.ParentKey) && pending.Any(x => x.Key == f.ParentKey && !ReferenceEquals(x, f))) continue;
                await ResolveAsync(f);
                pending.Remove(f);
            }
        foreach (var f in pending) await ResolveAsync(f);   // fields that filter each other (refused at publish)

        // Calculated fields, from the number fields.
        var numbers = fields.Where(f => f.Type == "number").ToDictionary(f => f.Key, f => vals[f.Key] as decimal?);
        foreach (var f in fields.Where(f => f.Type == "calc"))
        {
            double? r = null;
            try { r = FormRules.Evaluate(f.Formula, numbers); } catch (FormatException) { }
            vals[f.Key] = r is null || Math.Abs(r.Value) > 1e15 ? null : Math.Round((decimal)r.Value, Math.Clamp(f.Decimals ?? 2, 0, 4), MidpointRounding.AwayFromZero);
        }

        // Keep only the fields that are shown, and check them.
        var data = new Dictionary<string, object?>();
        foreach (var f in fields)
        {
            if (!FormRules.Visible(f, vals)) { if (f.Type == "patient") patientId = null; continue; }
            if (!errors.ContainsKey(f.Key))
            {
                var m = FormRules.CheckValue(f, vals[f.Key], src, Today);
                if (m is not null) errors[f.Key] = new[] { m };
            }
            data[f.Key] = vals[f.Key];
        }
        if (errors.Count > 0) throw new ValidationFailed(errors);

        // Values of fields no longer on the form are kept as they were.
        if (oldJson is not null)
        {
            var old = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(oldJson, Json) ?? new();
            foreach (var (k, v) in old) if (!fields.Any(f => f.Key == k)) data[k] = v;
        }

        string? Join(IEnumerable<string> parts, string sep, int max) { var s = string.Join(sep, parts.Where(x => x.Length > 0)); return s.Length == 0 ? null : s.Length > max ? s[..max] : s; }
        // Empty values (including an unticked box) are left out, as in the browser.
        var shown = fields.Where(f => data.TryGetValue(f.Key, out var x) && !FormRules.IsEmpty(x)).ToList();
        var summary = Join(shown.Where(f => f.InList == true).Select(f => FormRules.Display(f, data[f.Key], src)), " · ", 400);
        var search = Join(shown.Where(f => f.Searchable == true).Select(f => FormRules.Display(f, data[f.Key], src)), " ", 400)?.ToUpperInvariant();
        return new CleanResult(JsonSerializer.Serialize(data, Json), summary, search, patientId);
    }

    // ================================================================== menu

    public async Task<MenuOverlay> MenuAsync()
    {
        await using var c = await _db.OpenAsync();
        var mods = await c.QueryAsync<ModuleDto>(
            "SELECT Code, Name, DomainCode AS Domain, Icon, Summary, SortOrder AS Sort FROM fx.Module WHERE IsActive = 1");
        var items = await c.QueryAsync<MenuItemRow>(@"
            SELECT i.ModuleCode AS Module, i.GroupName AS [Group], i.Name, i.TargetType, f.Code AS FormCode, rp.Code AS ReportCode, i.Url, i.Roles AS RolesText, i.SortOrder AS Sort
              FROM fx.MenuItem i LEFT JOIN fx.Form f ON f.FormId = i.FormId LEFT JOIN fx.Report rp ON rp.ReportId = i.ReportId
             WHERE i.IsActive = 1 AND (i.TargetType = 'LINK' OR (f.IsActive = 1 AND f.PublishedVersion > 0) OR rp.IsActive = 1)");
        var hidden = await c.QueryAsync<HiddenEntry>("SELECT ModuleCode AS Module, ScreenName AS Screen FROM fx.MenuHidden");
        // Reports and dashboards given a module (change 057) show in that module's menu under Reports, for the roles that may run them.
        var own = await c.QueryAsync<(string Module, string Kind, string Code, string Name, string? Roles)>(@"
            SELECT ModuleCode, 'R', Code, Name, Roles FROM fx.Report WHERE IsActive = 1 AND ModuleCode IS NOT NULL
            UNION ALL SELECT ModuleCode, 'D', Code, Name, Roles FROM fx.Dashboard WHERE IsActive = 1 AND ModuleCode IS NOT NULL
            ORDER BY 2 DESC, 4");
        return new MenuOverlay(
            mods.Select(m => (object)new { code = m.Code, name = m.Name, domain = m.Domain, icon = m.Icon, summary = m.Summary, sort = m.Sort }),
            items.Select(i => (object)new
            {
                module = i.Module, group = i.Group, name = i.Name,
                href = i.TargetType switch { "FORM" => "framework/form.html?f=" + i.FormCode, "REPORT" => "framework/report.html?r=" + i.ReportCode, _ => i.Url },
                roles = SplitRoles(i.RolesText), sort = i.Sort
            }).Concat(own.Select((o, n) => (object)new
            {
                module = o.Module, group = "Reports", name = o.Name,
                href = (o.Kind == "R" ? "framework/report.html?r=" : "framework/dashboard.html?d=") + o.Code + "&m=" + o.Module,
                roles = SplitRoles(o.Roles), sort = 10000 + n
            })),
            hidden);
    }

    public async Task<MenuAdmin> MenuAdminAsync()
    {
        await using var c = await _db.OpenAsync();
        var mods = await c.QueryAsync<ModuleDto>(@"
            SELECT m.ModuleId AS Id, m.Code, m.Name, m.DomainCode AS Domain, m.Icon, m.Summary, m.SortOrder AS Sort, m.IsActive AS Active,
                   (SELECT COUNT(*) FROM fx.MenuItem i WHERE i.ModuleCode = m.Code) AS ItemCount
              FROM fx.Module m ORDER BY m.SortOrder, m.Name");
        var items = await c.QueryAsync<MenuItemRow>(@"
            SELECT i.MenuItemId AS Id, i.ModuleCode AS Module, i.GroupName AS [Group], i.Name, i.TargetType, i.FormId, f.Code AS FormCode, f.Name AS FormName,
                   i.ReportId, rp.Code AS ReportCode, rp.Name AS ReportName, i.Url, i.Roles AS RolesText, i.SortOrder AS Sort, i.IsActive AS Active
              FROM fx.MenuItem i LEFT JOIN fx.Form f ON f.FormId = i.FormId LEFT JOIN fx.Report rp ON rp.ReportId = i.ReportId
             ORDER BY i.ModuleCode, i.SortOrder, i.Name");
        var hidden = await c.QueryAsync<HiddenEntry>("SELECT ModuleCode AS Module, ScreenName AS Screen FROM fx.MenuHidden");
        return new MenuAdmin(mods, items.Select(i => new MenuItemDto
        {
            Id = i.Id, Module = i.Module, Group = i.Group, Name = i.Name, TargetType = i.TargetType, FormId = i.FormId, FormCode = i.FormCode,
            FormName = i.FormName, ReportId = i.ReportId, ReportCode = i.ReportCode, ReportName = i.ReportName,
            Url = i.Url, Roles = SplitRoles(i.RolesText), Sort = i.Sort, Active = i.Active
        }), hidden, Domains, Icons);
    }

    private sealed class MenuItemRow
    {
        public int Id { get; set; }
        public string Module { get; set; } = "";
        public string Group { get; set; } = "";
        public string Name { get; set; } = "";
        public string TargetType { get; set; } = "";
        public int? FormId { get; set; }
        public string? FormCode { get; set; }
        public string? FormName { get; set; }
        public int? ReportId { get; set; }
        public string? ReportCode { get; set; }
        public string? ReportName { get; set; }
        public string? Url { get; set; }
        public string? RolesText { get; set; }
        public int Sort { get; set; }
        public bool Active { get; set; }
    }

    public async Task<ModuleDto> SaveModuleAsync(int? id, ModuleSave body, string by)
    {
        var name = Clean(body.Name, 60);
        if (name is null || name.Length < 3) throw Invalid("name", "Enter the module name");
        if (!Domains.Contains(body.Domain)) throw Invalid("domain", "Pick where the module sits on the home page");
        var icon = Icons.Contains(body.Icon) ? body.Icon! : "folder";
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM fx.Module WHERE Name = @name AND ModuleId <> @id", new { name, id = id ?? 0 }) > 0)
            throw new OpdConflict("A module with this name already exists");
        await using var tx = await c.BeginTransactionAsync();
        var isNew = id is null;
        var args = new { name, domain = body.Domain, icon, summary = Clean(body.Summary, 150), sort = body.Sort ?? 100, active = body.Active ?? true, by, id };
        string code;
        if (id is null)
        {
            code = "MOD" + (await NextNumber(c, tx, "MODULE", "-")).ToString("D3");
            id = await c.ExecuteScalarAsync<int>(@"INSERT fx.Module (Code, Name, DomainCode, Icon, Summary, SortOrder, IsActive, CreatedBy)
                OUTPUT INSERTED.ModuleId VALUES (@code, @name, @domain, @icon, @summary, @sort, @active, @by)",
                new { code, args.name, args.domain, args.icon, args.summary, args.sort, args.active, by }, tx);
        }
        else
        {
            code = await c.ExecuteScalarAsync<string?>("SELECT Code FROM fx.Module WHERE ModuleId = @id", new { id }, tx) ?? throw new NotFound("Module not found");
            await c.ExecuteAsync(@"UPDATE fx.Module SET Name = @name, DomainCode = @domain, Icon = @icon, Summary = @summary, SortOrder = @sort, IsActive = @active,
                UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ModuleId = @id", args, tx);
        }
        await Audit(c, tx, "FxModule", code, isNew ? "C" : "U", new { name, body.Domain, icon }, by);
        await tx.CommitAsync();
        return (await c.QuerySingleAsync<ModuleDto>(@"SELECT ModuleId AS Id, Code, Name, DomainCode AS Domain, Icon, Summary, SortOrder AS Sort, IsActive AS Active
            FROM fx.Module WHERE ModuleId = @id", new { id }));
    }

    public async Task<int> SaveMenuItemAsync(int? id, MenuItemSave body, string by)
    {
        var name = Clean(body.Name, 80) ?? throw Invalid("name", "Enter the menu name");
        var group = Clean(body.Group, 60) ?? throw Invalid("group", "Enter or pick the group heading");
        var module = (body.Module ?? "").Trim();
        await using var c = await _db.OpenAsync();
        var isCustom = CustomModuleRx().IsMatch(module);
        if (isCustom ? await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM fx.Module WHERE Code = @module", new { module }) == 0 : !BuiltInModuleRx().IsMatch(module))
            throw Invalid("module", "Pick the module");
        var type = body.TargetType is "LINK" or "REPORT" ? body.TargetType : "FORM";
        int? formId = null, reportId = null; string? url = null;
        if (type == "REPORT")
        {
            reportId = body.ReportId;
            if (reportId is null || await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM fx.Report WHERE ReportId = @reportId", new { reportId }) == 0)
                throw Invalid("reportId", "Pick the report this entry opens");
        }
        else if (type == "FORM")
        {
            formId = body.FormId;
            if (formId is null || await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM fx.Form WHERE FormId = @formId", new { formId }) == 0)
                throw Invalid("formId", "Pick the form this entry opens");
        }
        else
        {
            url = Clean(body.Url, 300);
            if (url is null || url.Contains("..") || !(HttpsRx().IsMatch(url) || ScreenRx().IsMatch(url)))
                throw Invalid("url", "Enter an HMIS screen (e.g. admin/doctors.html) or an https:// address");
        }
        var roles = await RolesText(c, body.Roles, "roles");
        var args = new { id, module, group, name, type, formId, reportId, url, roles, sort = body.Sort ?? 100, active = body.Active ?? true, by };
        var isNew = id is null;
        await using var tx = await c.BeginTransactionAsync();
        if (id is null)
            id = await c.ExecuteScalarAsync<int>(@"INSERT fx.MenuItem (ModuleCode, GroupName, Name, TargetType, FormId, ReportId, Url, Roles, SortOrder, IsActive, CreatedBy)
                OUTPUT INSERTED.MenuItemId VALUES (@module, @group, @name, @type, @formId, @reportId, @url, @roles, @sort, @active, @by)", args, tx);
        else if (await c.ExecuteAsync(@"UPDATE fx.MenuItem SET ModuleCode = @module, GroupName = @group, Name = @name, TargetType = @type, FormId = @formId, ReportId = @reportId, Url = @url,
                Roles = @roles, SortOrder = @sort, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE MenuItemId = @id", args, tx) == 0)
            throw new NotFound("Menu entry not found");
        await Audit(c, tx, "FxMenuItem", id.Value.ToString(), isNew ? "C" : "U", new { module, group, name, type, formId, reportId, url, roles }, by);
        await tx.CommitAsync();
        return id.Value;
    }

    public async Task DeleteMenuItemAsync(int id, string by)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        if (await c.ExecuteAsync("DELETE fx.MenuItem WHERE MenuItemId = @id", new { id }, tx) == 0) throw new NotFound("Menu entry not found");
        await Audit(c, tx, "FxMenuItem", id.ToString(), "D", null, by);
        await tx.CommitAsync();
    }

    public async Task<IEnumerable<HiddenEntry>> SaveHiddenAsync(HiddenSave body, string by)
    {
        var list = (body.Hidden ?? Array.Empty<HiddenEntry>())
            .Select(h => new HiddenEntry((h.Module ?? "").Trim(), (h.Screen ?? "").Trim()))
            .Where(h => BuiltInModuleRx().IsMatch(h.Module!) && h.Screen!.Length <= 80)
            .DistinctBy(h => (h.Module, h.Screen)).Take(500).ToList();
        if (list.Any(h => (h.Module is "studio" or "admin") && h.Screen!.Length == 0))
            throw Invalid("hidden", "Studio and Masters and Access cannot be hidden whole");
        if (list.Any(h => h.Module == "studio" && h.Screen == "Menu builder"))
            throw Invalid("hidden", "Menu builder cannot be hidden, or there would be no way to show it again");
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        await c.ExecuteAsync("DELETE fx.MenuHidden", transaction: tx);
        foreach (var h in list)
            await c.ExecuteAsync("INSERT fx.MenuHidden (ModuleCode, ScreenName, HiddenBy) VALUES (@Module, @Screen, @by)", new { h.Module, h.Screen, by }, tx);
        await Audit(c, tx, "FxMenuHidden", "all", "U", list, by);
        await tx.CommitAsync();
        return list;
    }
}

/// <summary>The user is signed in but their role may not do this (returned as 403).</summary>
public sealed class Forbidden : Exception { public Forbidden(string m) : base(m) { } }
