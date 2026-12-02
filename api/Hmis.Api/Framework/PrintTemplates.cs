using System.Text.Json;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Framework;

/// <summary>A print template (change 036). Definition is the layout JSON made by Studio › Print templates.</summary>
public sealed class PrintTemplateDto
{
    public int Id { get; set; }
    public string DocType { get; set; } = "";
    public string Name { get; set; } = "";
    public int? FacilityId { get; set; }
    public string? FacilityName { get; set; }
    public JsonElement? Definition { get; set; }
    public bool IsDefault { get; set; }
    public bool Active { get; set; } = true;
    public int Version { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

/// <summary>Studio › Print templates: list, save, make default; and the default a print uses.</summary>
public sealed class PrintTemplateService
{
    public static readonly string[] DocTypes = { "PATIENT_CARD", "OP_BILL", "ADMISSION_SLIP", "IP_DEPOSIT", "PRESCRIPTION", "LAB_REPORT" };
    private const int MaxDefinition = 400_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Db _db;
    public PrintTemplateService(Db db) => _db = db;

    private sealed class Row
    {
        public int Id { get; set; }
        public string DocType { get; set; } = "";
        public string Name { get; set; } = "";
        public int? FacilityId { get; set; }
        public string? FacilityName { get; set; }
        public string? Definition { get; set; }
        public bool IsDefault { get; set; }
        public bool Active { get; set; }
        public int Version { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }

        public PrintTemplateDto Dto(bool withDefinition) => new()
        {
            Id = Id, DocType = DocType, Name = Name, FacilityId = FacilityId, FacilityName = FacilityName, IsDefault = IsDefault, Active = Active,
            Version = Version, UpdatedAt = UpdatedAt, UpdatedBy = UpdatedBy,
            Definition = withDefinition && Definition is not null ? JsonDocument.Parse(Definition).RootElement.Clone() : null
        };
    }

    private const string Sql = @"
        SELECT t.TemplateId AS Id, t.DocType, t.Name, t.FacilityId, f.Name AS FacilityName, t.Definition, t.IsDefault, t.IsActive AS Active, t.Version,
               ISNULL(t.UpdatedAt, t.CreatedAt) AS UpdatedAt, ISNULL(t.UpdatedBy, t.CreatedBy) AS UpdatedBy
          FROM fx.PrintTemplate t LEFT JOIN core.Facility f ON f.FacilityId = t.FacilityId";

    public async Task<IEnumerable<PrintTemplateDto>> ListAsync()
    {
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<Row>(Sql + " ORDER BY t.DocType, t.IsDefault DESC, t.Name")).Select(r => r.Dto(false));
    }

    public async Task<PrintTemplateDto> OneAsync(int id)
    {
        await using var c = await _db.OpenAsync();
        var r = await c.QuerySingleOrDefaultAsync<Row>(Sql + " WHERE t.TemplateId = @id", new { id }) ?? throw new NotFound("Print template not found");
        return r.Dto(true);
    }

    /// <summary>The template a print uses: this unit's default, else the all-units default; null when there is none (built-in print).</summary>
    public async Task<PrintTemplateDto?> DefaultAsync(string? doc, int facilityId)
    {
        var d = (doc ?? "").Trim().ToUpperInvariant();
        if (!DocTypes.Contains(d)) throw new ValidationFailed(new() { ["doc"] = new[] { "Unknown document type" } });
        await using var c = await _db.OpenAsync();
        var r = await c.QueryFirstOrDefaultAsync<Row>(Sql + @" WHERE t.DocType = @d AND t.IsDefault = 1 AND t.IsActive = 1 AND (t.FacilityId = @facilityId OR t.FacilityId IS NULL)
            ORDER BY CASE WHEN t.FacilityId IS NULL THEN 1 ELSE 0 END", new { d, facilityId });
        return r?.Dto(true);
    }

    public async Task<PrintTemplateDto> SaveAsync(int? id, PrintTemplateDto b, string by)
    {
        var e = new Dictionary<string, string[]>();
        var doc = (b.DocType ?? "").Trim().ToUpperInvariant();
        var name = (b.Name ?? "").Trim();
        if (!DocTypes.Contains(doc)) e["docType"] = new[] { "Choose the document" };
        if (name.Length is < 2 or > 100) e["name"] = new[] { "Enter a name of 2 to 100 characters" };
        string? json = null;
        if (b.Definition is not { ValueKind: JsonValueKind.Object } def) e["definition"] = new[] { "The layout is missing" };
        else
        {
            json = def.GetRawText();
            if (json.Length > MaxDefinition) e["definition"] = new[] { "The layout is too large" };
            else if (!def.TryGetProperty("page", out var page) || page.ValueKind != JsonValueKind.Object) e["definition"] = new[] { "The page set-up is missing" };
            else if (!def.TryGetProperty("blocks", out var blocks) || blocks.ValueKind != JsonValueKind.Array) e["definition"] = new[] { "The layout has no blocks" };
            else if (blocks.GetArrayLength() > 200) e["definition"] = new[] { "Up to 200 blocks" };
        }
        if (e.Count > 0) throw new ValidationFailed(e);

        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM fx.PrintTemplate WHERE DocType = @doc AND Name = @name AND (@id IS NULL OR TemplateId <> @id)",
                new { doc, name, id }, tx) > 0)
            throw new ValidationFailed(new() { ["name"] = new[] { $"There is already a template called {name} for this document" } });
        if (b.FacilityId is { } fid && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Facility WHERE FacilityId = @fid", new { fid }, tx) == 0)
            throw new ValidationFailed(new() { ["facilityId"] = new[] { "Unknown unit" } });

        if (id is null)
        {
            id = await c.ExecuteScalarAsync<int>(@"INSERT fx.PrintTemplate (DocType, Name, FacilityId, Definition, IsActive, CreatedBy)
                OUTPUT INSERTED.TemplateId VALUES (@doc, @name, @fac, @json, @active, @by)", new { doc, name, fac = b.FacilityId, json, active = b.Active, by }, tx);
            await Audit(c, tx, id.Value, "C", null, new { doc, name, facilityId = b.FacilityId, b.Active }, by);
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<Row>(Sql + " WHERE t.TemplateId = @id", new { id }, tx) ?? throw new NotFound("Print template not found");
            if (old.DocType != doc) throw new ValidationFailed(new() { ["docType"] = new[] { "A template cannot move to another document. Copy it instead." } });
            // A default that is switched off stops being the default.
            await c.ExecuteAsync(@"UPDATE fx.PrintTemplate SET Name = @name, FacilityId = @fac, Definition = @json, IsActive = @active,
                    IsDefault = CASE WHEN @active = 1 THEN IsDefault ELSE 0 END, Version = Version + 1, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                WHERE TemplateId = @id", new { id, name, fac = b.FacilityId, json, active = b.Active, by }, tx);
            await Audit(c, tx, id.Value, "U", new { old.Name, old.FacilityId, old.Active, old.Version }, new { name, facilityId = b.FacilityId, b.Active, version = old.Version + 1 }, by);
        }
        await tx.CommitAsync();
        return await OneAsync(id.Value);
    }

    /// <summary>Makes a template the one used for its document (in its unit, or in every unit); on = false goes back to the built-in print.</summary>
    public async Task<PrintTemplateDto> SetDefaultAsync(int id, bool on, string by)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var t = await c.QuerySingleOrDefaultAsync<Row>(Sql + " WHERE t.TemplateId = @id", new { id }, tx) ?? throw new NotFound("Print template not found");
        if (on && !t.Active) throw new ValidationFailed(new() { ["active"] = new[] { "Switch the template on first" } });
        if (on)
            await c.ExecuteAsync(@"UPDATE fx.PrintTemplate SET IsDefault = 0 WHERE DocType = @DocType AND IsDefault = 1
                AND ((FacilityId IS NULL AND @FacilityId IS NULL) OR FacilityId = @FacilityId)", new { t.DocType, t.FacilityId }, tx);
        await c.ExecuteAsync("UPDATE fx.PrintTemplate SET IsDefault = @on, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE TemplateId = @id", new { id, on, by }, tx);
        await Audit(c, tx, id, "U", new { isDefault = t.IsDefault }, new { isDefault = on }, by);
        await tx.CommitAsync();
        return await OneAsync(id);
    }

    private static Task Audit(System.Data.Common.DbConnection c, System.Data.Common.DbTransaction tx, int id, string action, object? oldV, object? newV, string by) =>
        c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, OldValues, NewValues, ChangedBy) VALUES ('PrintTemplate', @key, @action, @oldJson, @newJson, @by)",
            new { key = id.ToString(), action, by,
                  oldJson = oldV is null ? null : JsonSerializer.Serialize(oldV, Json), newJson = newV is null ? null : JsonSerializer.Serialize(newV, Json) }, tx);
}
