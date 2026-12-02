using System.Data;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Framework;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Nursing;

// ====================================================================== definitions (frontend/assets/nursing-forms.json, embedded)

public sealed class NurFormField
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string Type { get; set; } = "text";
    public bool Required { get; set; }
    public decimal? Min { get; set; }
    public decimal? Max { get; set; }
    public JsonElement? Options { get; set; }
    public List<NurFormField>? Columns { get; set; }
    public NurShowIf? ShowIf { get; set; }

    public IEnumerable<string> ChoiceOptions() => Options is { ValueKind: JsonValueKind.Array } o
        ? o.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Array ? x[1].GetString() ?? "" : x.GetString() ?? "") : Enumerable.Empty<string>();
    public IEnumerable<(int Points, string Label)> ScoreOptions() => Options is { ValueKind: JsonValueKind.Array } o
        ? o.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Array).Select(x => (x[0].GetInt32(), x[1].GetString() ?? "")) : Enumerable.Empty<(int, string)>();
}
public sealed class NurShowIf { public string Field { get; set; } = ""; public string? Eq { get; set; } public List<string>? In { get; set; } public bool? Truthy { get; set; } }
public sealed class NurFormSection { public string Title { get; set; } = ""; public List<NurFormField> Fields { get; set; } = new(); }
public sealed class NurCountersign { public string Perm { get; set; } = ""; public int? WithinHours { get; set; } public bool NotSameUser { get; set; } public string Label { get; set; } = ""; }
public sealed class NurFormScore { public List<JsonElement> Bands { get; set; } = new(); }
public sealed class NurFormDef
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Group { get; set; } = "";
    public string Nabh { get; set; } = "";
    public string Due { get; set; } = "event";
    public int? Hours { get; set; }
    public string Mode { get; set; } = "single";
    public bool Default { get; set; } = true;
    public string? Tab { get; set; }
    public NurCountersign? Countersign { get; set; }
    public NurFormScore? Score { get; set; }
    public List<NurFormSection> Sections { get; set; } = new();
    public bool Builtin => Tab is not null;
}
public sealed class NurFormCatalog { public List<NurFormDef> Builtins { get; set; } = new(); public List<NurFormDef> Forms { get; set; } = new(); }

public sealed class NurFormSettingDto
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Group { get; set; } = "";
    public string Nabh { get; set; } = "";
    public string Due { get; set; } = "";
    public int? Hours { get; set; }
    public int? DefaultHours { get; set; }
    public bool Enabled { get; set; }
    public bool Builtin { get; set; }
    public string? Countersign { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}
public sealed class NurFormSettingInput { public string Code { get; set; } = ""; public bool Enabled { get; set; } public int? Hours { get; set; } }

public sealed class NurFormEntryDto
{
    public long Id { get; set; }
    public long AdmissionId { get; set; }
    public string FormCode { get; set; } = "";
    public string Data { get; set; } = "{}";
    public int? Score { get; set; }
    public string? Risk { get; set; }
    public string Status { get; set; } = "";
    public DateTime At { get; set; }
    public string By { get; set; } = "";
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public DateTime? ClosedAt { get; set; }
    public DateTime? CountersignedAt { get; set; }
    public string? CountersignedBy { get; set; }
    public DateTime? StruckAt { get; set; }
    public string? StruckBy { get; set; }
    public string? StruckReason { get; set; }
}
public sealed class NurFormEntryInput { public long AdmissionId { get; set; } public string? Code { get; set; } public JsonElement Data { get; set; } public bool Close { get; set; } }

/// <summary>Where a patient stands on one form: due, overdue, done, or waiting for a countersign.</summary>
public sealed class NurFormStatus
{
    public string Code { get; set; } = "";
    public string State { get; set; } = "";        // DONE, DUE, OVERDUE, OPEN (an episode running), NONE (as needed, nothing yet), SEEN (as needed, has entries)
    public DateTime? DueAt { get; set; }
    public DateTime? LastAt { get; set; }
    public int Entries { get; set; }
    public int? LastScore { get; set; }
    public string? LastRisk { get; set; }
    public int CountersignPending { get; set; }
    public bool CountersignOverdue { get; set; }
}

/// <summary>
/// Nursing e-forms (change 044). Definitions come from nursing-forms.json (embedded); each unit switches forms on or off and sets time limits
/// (nur.FormSetting). Entries are checked field by field and scored here, never trusted from the screen.
/// </summary>
public sealed class NursingFormService
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly Lazy<NurFormCatalog> Catalog = new(() =>
    {
        var asm = Assembly.GetExecutingAssembly();
        using var s = asm.GetManifestResourceStream("nursing-forms.json") ?? throw new InvalidOperationException("nursing-forms.json is not embedded in the API.");
        var c = JsonSerializer.Deserialize<NurFormCatalog>(s, Json)!;
        foreach (var b in c.Builtins) { b.Due = string.IsNullOrEmpty(b.Due) || b.Due == "event" ? "event" : b.Due; b.Tab ??= "x"; }
        return c;
    });
    public static NurFormCatalog Defs => Catalog.Value;
    public static IEnumerable<NurFormDef> All => Defs.Builtins.Concat(Defs.Forms);
    public static NurFormDef? Def(string code) => All.FirstOrDefault(d => string.Equals(d.Code, code, StringComparison.OrdinalIgnoreCase));

    private readonly Db _db;
    public NursingFormService(Db db) { _db = db; }
    private static ValidationFailed Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = new[] { message } });
    private static DateTime Utc(DateTime d) => d.Kind == DateTimeKind.Utc ? d : DateTime.SpecifyKind(d, DateTimeKind.Utc);

    // ================================================================ settings

    /// <summary>Adds the missing setting rows of a unit from the definitions (on by default unless the form says otherwise) and refreshes the copied rule columns.</summary>
    public static async Task SyncAsync(SqlConnection c, int facilityId, string by)
    {
        foreach (var d in All)
        {
            var due = d.Due is "admission" or "every" ? d.Due : "event";
            await c.ExecuteAsync(@"
                IF EXISTS (SELECT 1 FROM nur.FormSetting WHERE FacilityId = @facilityId AND FormCode = @code)
                    UPDATE nur.FormSetting SET Due = @due, CountersignPerm = @cp, CountersignHours = @ch WHERE FacilityId = @facilityId AND FormCode = @code
                       AND (Due <> @due OR ISNULL(CountersignPerm, '') <> ISNULL(@cp, '') OR ISNULL(CountersignHours, -1) <> ISNULL(@ch, -1))
                ELSE INSERT nur.FormSetting (FacilityId, FormCode, IsEnabled, Due, Hours, CountersignPerm, CountersignHours, UpdatedBy)
                     VALUES (@facilityId, @code, @on, @due, @hours, @cp, @ch, @by)",
                new { facilityId, code = d.Code, due, on = d.Default, hours = due == "event" ? null : d.Hours, cp = d.Countersign?.Perm, ch = d.Countersign?.WithinHours, by });
        }
    }

    private sealed class SettingRow { public string FormCode { get; set; } = ""; public bool IsEnabled { get; set; } public int? Hours { get; set; } public DateTime UpdatedAt { get; set; } public string UpdatedBy { get; set; } = ""; }

    private static async Task<Dictionary<string, SettingRow>> SettingsAsync(SqlConnection c, int facilityId)
    {
        var rows = (await c.QueryAsync<SettingRow>("SELECT FormCode, IsEnabled, CAST(Hours AS int) AS Hours, UpdatedAt, UpdatedBy FROM nur.FormSetting WHERE FacilityId = @facilityId", new { facilityId })).ToList();
        if (rows.Count < All.Count())
        {
            await SyncAsync(c, facilityId, "system");
            rows = (await c.QueryAsync<SettingRow>("SELECT FormCode, IsEnabled, CAST(Hours AS int) AS Hours, UpdatedAt, UpdatedBy FROM nur.FormSetting WHERE FacilityId = @facilityId", new { facilityId })).ToList();
        }
        return rows.ToDictionary(r => r.FormCode, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<IEnumerable<NurFormSettingDto>> ConfigAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var s = await SettingsAsync(c, facilityId);
        return All.Select(d =>
        {
            s.TryGetValue(d.Code, out var r);
            return new NurFormSettingDto
            {
                Code = d.Code, Name = d.Name, Group = d.Group, Nabh = d.Nabh, Due = d.Due, DefaultHours = d.Hours, Hours = r?.Hours ?? d.Hours,
                Enabled = r?.IsEnabled ?? d.Default, Builtin = d.Builtin, Countersign = d.Countersign?.Label, UpdatedAt = r?.UpdatedAt, UpdatedBy = r?.UpdatedBy,
            };
        });
    }

    public async Task<IEnumerable<NurFormSettingDto>> SaveConfigAsync(int facilityId, List<NurFormSettingInput> items, string by)
    {
        await using var c = await _db.OpenAsync();
        await SettingsAsync(c, facilityId);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        foreach (var i in items)
        {
            var d = Def(i.Code) ?? throw Invalid("code", $"Unknown form {i.Code}");
            int? hours = d.Due is "admission" or "every" ? i.Hours ?? d.Hours : null;
            if (hours is not null and (< 1 or > 720)) throw Invalid("hours", $"{d.Name}: hours must be 1 to 720");
            var n = await c.ExecuteAsync(@"UPDATE nur.FormSetting SET IsEnabled = @on, Hours = @hours, UpdatedAt = sysutcdatetime(), UpdatedBy = @by
                 WHERE FacilityId = @facilityId AND FormCode = @code AND (IsEnabled <> @on OR ISNULL(Hours, -1) <> ISNULL(@hours, -1))",
                new { facilityId, code = d.Code, on = i.Enabled, hours, by }, tx);
            if (n > 0)
                await c.ExecuteAsync("INSERT audit.ChangeLog (EntityName, EntityKey, Action, NewValues, ChangedBy) VALUES ('NurFormSetting', @code, 'U', @v, @by)",
                    new { code = d.Code, v = JsonSerializer.Serialize(new { enabled = i.Enabled, hours }), by }, tx);
        }
        await tx.CommitAsync();
        return await ConfigAsync(facilityId);
    }

    /// <summary>The definitions of the forms switched on (with this unit's hours), for the screens.</summary>
    public async Task<object> EnabledDefsAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var s = await SettingsAsync(c, facilityId);
        bool On(NurFormDef d) => s.TryGetValue(d.Code, out var r) ? r.IsEnabled : d.Default;
        int? Hrs(NurFormDef d) => s.TryGetValue(d.Code, out var r) && d.Due != "event" ? r.Hours : d.Hours;
        return new
        {
            builtins = Defs.Builtins.Select(d => new { d.Code, d.Name, d.Tab, enabled = On(d), hours = Hrs(d), d.Due }),
            forms = Defs.Forms.Where(On).Select(d => new { d.Code, d.Name, d.Group, d.Nabh, d.Due, hours = Hrs(d), d.Mode, d.Countersign, d.Score, d.Sections }),
        };
    }

    // ================================================================ status of each form for patients

    private sealed class EntryLite { public long AdmissionId { get; set; } public string FormCode { get; set; } = ""; public DateTime At { get; set; } public string Status { get; set; } = ""; public int? Score { get; set; } public string? Risk { get; set; } public DateTime? CountersignedAt { get; set; } }
    public sealed class AdmTime { public long AdmissionId { get; set; } public DateTime AdmittedAt { get; set; } }

    /// <summary>Status of every form switched on, for each admission. Morse and Braden come from the assessments of change 043.</summary>
    public async Task<Dictionary<long, List<NurFormStatus>>> StatusAsync(SqlConnection c, int facilityId, IReadOnlyCollection<AdmTime> adms)
    {
        var result = adms.ToDictionary(a => a.AdmissionId, _ => new List<NurFormStatus>());
        if (adms.Count == 0) return result;
        var s = await SettingsAsync(c, facilityId);
        var ids = adms.Select(a => a.AdmissionId).ToArray();
        var entries = (await c.QueryAsync<EntryLite>(@"SELECT AdmissionId, FormCode, At, Status, CAST(Score AS int) AS Score, Risk, CountersignedAt FROM nur.FormEntry WHERE AdmissionId IN @ids AND StruckAt IS NULL
            UNION ALL SELECT AdmissionId, Kind, At, 'FINAL', CAST(Score AS int), Risk, At FROM nur.Assessment WHERE AdmissionId IN @ids", new { ids })).ToList();
        var now = DateTime.UtcNow;
        foreach (var d in All)
        {
            if (!(s.TryGetValue(d.Code, out var r) ? r.IsEnabled : d.Default)) continue;
            if (d.Builtin && d.Due == "event") continue;
            var hours = (d.Due != "event" ? r?.Hours : null) ?? d.Hours;
            foreach (var a in adms)
            {
                var mine = entries.Where(e => e.AdmissionId == a.AdmissionId && string.Equals(e.FormCode, d.Code, StringComparison.OrdinalIgnoreCase)).OrderByDescending(e => e.At).ToList();
                var last = mine.FirstOrDefault();
                var st = new NurFormStatus { Code = d.Code, Entries = mine.Count, LastAt = last is null ? null : Utc(last.At), LastScore = last?.Score, LastRisk = last?.Risk };
                if (d.Due == "admission" && hours is { } h)
                {
                    st.DueAt = Utc(a.AdmittedAt).AddHours(h);
                    st.State = last is not null ? (last.Status == "OPEN" ? "OPEN" : "DONE") : now > st.DueAt ? "OVERDUE" : "DUE";
                }
                else if (d.Due == "every" && hours is { } e)
                {
                    st.DueAt = (last is null ? Utc(a.AdmittedAt) : Utc(last.At)).AddHours(e);
                    st.State = now > st.DueAt ? "OVERDUE" : now > st.DueAt.Value.AddHours(-Math.Min(2, e / 4.0)) ? "DUE" : "DONE";
                }
                else st.State = mine.Any(x => x.Status == "OPEN") ? "OPEN" : mine.Count > 0 ? "SEEN" : "NONE";
                if (d.Countersign is { } cs && !d.Builtin)
                {
                    var pending = mine.Where(x => x.CountersignedAt is null).ToList();
                    st.CountersignPending = pending.Count;
                    st.CountersignOverdue = cs.WithinHours is { } w && pending.Any(x => Utc(x.At).AddHours(w) < now);
                }
                result[a.AdmissionId].Add(st);
            }
        }
        return result;
    }

    public async Task<IEnumerable<NurFormStatus>> PatientStatusAsync(int facilityId, long admissionId)
    {
        await using var c = await _db.OpenAsync();
        var a = await c.QuerySingleOrDefaultAsync<AdmTime>("SELECT AdmissionId, AdmittedAt FROM ipd.Admission WHERE AdmissionId = @admissionId AND FacilityId = @facilityId", new { admissionId, facilityId })
            ?? throw new NotFound("Admission not found");
        return (await StatusAsync(c, facilityId, new[] { a }))[admissionId];
    }

    // ================================================================ entries

    private const string EntrySql = @"SELECT EntryId AS Id, AdmissionId, FormCode, Data, CAST(Score AS int) AS Score, Risk, Status, At, By_ AS [By], UpdatedAt, UpdatedBy, ClosedAt,
        CountersignedAt, CountersignedBy, StruckAt, StruckBy, StruckReason FROM nur.FormEntry";

    public async Task<IEnumerable<NurFormEntryDto>> EntriesAsync(int facilityId, long admissionId, string? code)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<NurFormEntryDto>(EntrySql + " WHERE FacilityId = @facilityId AND AdmissionId = @admissionId AND (@code IS NULL OR FormCode = @code) ORDER BY At DESC",
            new { facilityId, admissionId, code = string.IsNullOrWhiteSpace(code) ? null : code.Trim().ToUpperInvariant() });
    }

    private static bool Visible(NurFormField f, JsonObject data)
    {
        if (f.ShowIf is not { } si) return true;
        var v = data[si.Field];
        IEnumerable<string> vals = v switch
        {
            JsonArray arr => arr.Select(x => x?.ToString() ?? ""),
            null => Array.Empty<string>(),
            _ => new[] { v.ToString() },
        };
        var list = vals.ToList();
        if (si.Eq is not null) return list.Contains(si.Eq);
        if (si.In is not null) return list.Any(si.In.Contains);
        if (si.Truthy == true) return list.Any(x => x.Length > 0 && x != "false");
        return true;
    }

    private static bool Empty(JsonNode? v) => v is null || (v is JsonValue jv && jv.TryGetValue<string>(out var s) && string.IsNullOrWhiteSpace(s)) || (v is JsonArray a && a.Count == 0);

    /// <summary>Checks the answers against the definition and returns only known fields, cleaned; the score from score and multiscore fields.</summary>
    public static (JsonObject Clean, int? Score, string? Risk) Check(NurFormDef d, JsonElement input, bool requireAll)
    {
        var data = input.ValueKind == JsonValueKind.Object ? JsonNode.Parse(input.GetRawText())!.AsObject() : new JsonObject();
        var outp = new JsonObject();
        var errors = new Dictionary<string, string[]>();
        int score = 0; var scored = false;
        foreach (var f in d.Sections.SelectMany(s => s.Fields))
        {
            if (f.Type == "info" || !Visible(f, data)) continue;
            var v = data[f.Key];
            if (Empty(v))
            {
                if (f.Required && (requireAll || f.Type != "grid")) errors[f.Key] = new[] { $"{f.Label}: required" };
                continue;
            }
            try
            {
                var clean = Field(f, v!, out var pts);
                outp[f.Key] = clean;
                if (pts is { } p) { score += p; scored = true; }
            }
            catch (FormatException ex) { errors[f.Key] = new[] { $"{f.Label}: {ex.Message}" }; }
        }
        if (errors.Count > 0) throw new ValidationFailed(errors);
        if (d.Score is null) return (outp, null, null);
        var anyScoreField = d.Sections.SelectMany(s => s.Fields).Any(f => f.Type is "score" or "multiscore" && Visible(f, data));
        if (!scored && !anyScoreField) return (outp, null, null);
        string? risk = null;
        foreach (var b in d.Score.Bands) if (score >= b[0].GetInt32()) risk = b[1].GetString();
        return (outp, score, risk);
    }

    private static JsonNode Field(NurFormField f, JsonNode v, out int? points)
    {
        points = null;
        string Str(int max) { var s = (v is JsonValue x && x.TryGetValue<string>(out var t) ? t : v.ToString()).Trim(); if (s.Length > max) throw new FormatException($"at most {max} characters"); return s; }
        switch (f.Type)
        {
            case "text": return JsonValue.Create(Str(500))!;
            case "textarea": return JsonValue.Create(Str(4000))!;
            case "number":
            {
                if (!decimal.TryParse(v.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var n)) throw new FormatException("enter a number");
                if (f.Min is { } lo && n < lo || f.Max is { } hi && n > hi) throw new FormatException($"{f.Min} to {f.Max}");
                return JsonValue.Create(n)!;
            }
            case "yesno":
                if (v is JsonValue b && b.TryGetValue<bool>(out var yes)) return JsonValue.Create(yes)!;
                throw new FormatException("yes or no");
            case "choice":
            {
                var s = Str(200);
                if (!f.ChoiceOptions().Contains(s)) throw new FormatException("choose from the list");
                return JsonValue.Create(s)!;
            }
            case "multi":
            {
                if (v is not JsonArray a) throw new FormatException("tick from the list");
                var opts = f.ChoiceOptions().ToHashSet();
                var picked = a.Select(x => x?.ToString() ?? "").Distinct().ToList();
                if (picked.Any(p => !opts.Contains(p))) throw new FormatException("tick from the list");
                return new JsonArray(picked.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray());
            }
            case "score":
            {
                if (!int.TryParse(v.ToString(), out var p) || !f.ScoreOptions().Any(o => o.Points == p)) throw new FormatException("choose from the list");
                points = p; return JsonValue.Create(p)!;
            }
            case "multiscore":
            {
                if (v is not JsonArray a) throw new FormatException("tick from the list");
                var opts = f.ScoreOptions().ToList();
                var picked = a.Select(x => x?.ToString() ?? "").Distinct().ToList();
                if (picked.Any(p => opts.All(o => o.Label != p))) throw new FormatException("tick from the list");
                points = opts.Where(o => picked.Contains(o.Label)).Sum(o => o.Points);
                return new JsonArray(picked.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray());
            }
            case "datetime":
                if (!DateTime.TryParse(v.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)) throw new FormatException("enter a date and time");
                return JsonValue.Create(DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ"))!;
            case "time":
                if (!TimeOnly.TryParseExact(Str(5), new[] { "HH:mm", "H:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var tm)) throw new FormatException("enter a time like 08:30");
                return JsonValue.Create(tm.ToString("HH:mm"))!;
            case "grid":
            {
                if (v is not JsonArray rows) throw new FormatException("rows expected");
                if (rows.Count > 300) throw new FormatException("at most 300 rows");
                var outRows = new JsonArray();
                foreach (var row in rows.OfType<JsonObject>())
                {
                    var o = new JsonObject();
                    foreach (var col in f.Columns ?? new())
                        if (!Empty(row[col.Key])) o[col.Key] = Field(col, row[col.Key]!, out _);
                    if (o.Count > 0) outRows.Add(o);
                }
                return outRows;
            }
            default: throw new FormatException("unknown field");
        }
    }

    public async Task<NurFormEntryDto> AddAsync(NurUser me, NurFormEntryInput r, Func<SqlConnection, long, IDbTransaction, Task> mayChart)
    {
        var d = Def(r.Code ?? "") is { Builtin: false } x ? x : throw Invalid("code", "Choose the form");
        await using var c = await _db.OpenAsync();
        var s = await SettingsAsync(c, me.FacilityId);
        if (s.TryGetValue(d.Code, out var set) && !set.IsEnabled) throw new OpdConflict($"{d.Name} is switched off for this unit (Nursing > NABH forms set-up).");
        var close = d.Mode != "episode" || r.Close;
        var (clean, score, risk) = Check(d, r.Data, close);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await mayChart(c, r.AdmissionId, tx);
        var id = await c.ExecuteScalarAsync<long>(@"INSERT nur.FormEntry (FacilityId, AdmissionId, FormCode, Data, Score, Risk, Status, By_, ClosedAt, ClosedBy)
            OUTPUT INSERTED.EntryId VALUES (@f, @aid, @code, @data, @score, @risk, @st, @by, @closedAt, @closedBy)",
            new { f = me.FacilityId, aid = r.AdmissionId, code = d.Code, data = clean.ToJsonString(), score, risk, st = close ? "FINAL" : "OPEN", by = me.Username,
                  closedAt = close ? DateTime.UtcNow : (DateTime?)null, closedBy = close ? me.Username : null }, tx);
        await tx.CommitAsync();
        return await c.QuerySingleAsync<NurFormEntryDto>(EntrySql + " WHERE EntryId = @id", new { id });
    }

    /// <summary>Adds to a form that is still open (an episode: rows added, then closed). The earlier version is kept.</summary>
    public async Task<NurFormEntryDto> UpdateAsync(NurUser me, long id, NurFormEntryInput r, Func<SqlConnection, long, IDbTransaction, Task> mayChart)
    {
        await using var c = await _db.OpenAsync();
        var e = await c.QuerySingleOrDefaultAsync<NurFormEntryDto>(EntrySql + " WHERE EntryId = @id AND FacilityId = @f", new { id, f = me.FacilityId }) ?? throw new NotFound("Form not found");
        var d = Def(e.FormCode) ?? throw new NotFound("Form not found");
        if (e.Status != "OPEN" || e.StruckAt is not null) throw new OpdConflict("This form is closed. Fill a new one.");
        var (clean, score, risk) = Check(d, r.Data, r.Close);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await mayChart(c, e.AdmissionId, tx);
        await c.ExecuteAsync("INSERT nur.FormEntryHistory (EntryId, Data, Score, Risk, ChangedBy) SELECT EntryId, Data, Score, Risk, @by FROM nur.FormEntry WHERE EntryId = @id", new { id, by = me.Username }, tx);
        await c.ExecuteAsync(@"UPDATE nur.FormEntry SET Data = @data, Score = @score, Risk = @risk, UpdatedAt = sysutcdatetime(), UpdatedBy = @by,
                Status = CASE WHEN @close = 1 THEN 'FINAL' ELSE Status END, ClosedAt = CASE WHEN @close = 1 THEN sysutcdatetime() END, ClosedBy = CASE WHEN @close = 1 THEN @by END
             WHERE EntryId = @id", new { id, data = clean.ToJsonString(), score, risk, by = me.Username, close = r.Close }, tx);
        await tx.CommitAsync();
        return await c.QuerySingleAsync<NurFormEntryDto>(EntrySql + " WHERE EntryId = @id", new { id });
    }

    public async Task<NurFormEntryDto> CountersignAsync(NurUser me, long id, Func<string, bool> hasPerm)
    {
        await using var c = await _db.OpenAsync();
        var e = await c.QuerySingleOrDefaultAsync<NurFormEntryDto>(EntrySql + " WHERE EntryId = @id AND FacilityId = @f", new { id, f = me.FacilityId }) ?? throw new NotFound("Form not found");
        var d = Def(e.FormCode);
        if (d?.Countersign is not { } cs) throw new OpdConflict("This form is not countersigned.");
        if (e.StruckAt is not null) throw new OpdConflict("This form is struck off.");
        if (e.CountersignedAt is not null) throw new OpdConflict($"Already signed by {e.CountersignedBy}.");
        if (!me.IsAdmin && !hasPerm(cs.Perm)) throw new Forbidden(cs.Perm == "emr.write" ? "Only a doctor can sign this." : "Only a nurse can sign this.");
        if (cs.NotSameUser && string.Equals(e.By, me.Username, StringComparison.OrdinalIgnoreCase)) throw new Forbidden("A second person must sign: not the one who filled it.");
        await c.ExecuteAsync("UPDATE nur.FormEntry SET CountersignedAt = sysutcdatetime(), CountersignedBy = @by WHERE EntryId = @id AND CountersignedAt IS NULL", new { id, by = me.Username });
        await c.ExecuteAsync("INSERT audit.ChangeLog (EntityName, EntityKey, Action, NewValues, ChangedBy) VALUES ('NurFormEntry', @id, 'U', '{\"countersigned\":true}', @by)", new { id = id.ToString(), by = me.Username });
        return await c.QuerySingleAsync<NurFormEntryDto>(EntrySql + " WHERE EntryId = @id", new { id });
    }

    /// <summary>Entries waiting for this user's countersign: doctors (emr.write) and nurses (nur.chart, a second person).</summary>
    public async Task<IEnumerable<object>> ToSignAsync(NurUser me, Func<string, bool> hasPerm)
    {
        var codes = Defs.Forms.Where(d => d.Countersign is { } cs && (me.IsAdmin || hasPerm(cs.Perm))).Select(d => d.Code).ToArray();
        if (codes.Length == 0) return Array.Empty<object>();
        await using var c = await _db.OpenAsync();
        var rows = await c.QueryAsync<NurFormEntryDto>(EntrySql + " WHERE FacilityId = @f AND FormCode IN @codes AND CountersignedAt IS NULL AND StruckAt IS NULL AND At > DATEADD(day, -14, sysutcdatetime()) AND By_ <> @u ORDER BY At",
            new { f = me.FacilityId, codes, u = me.Username });
        return rows.Select(r => (object)new { r.Id, r.AdmissionId, r.FormCode, r.At, r.By });
    }
}

/// <summary>Fills the form settings of every unit when the API starts (new forms appear switched to their default).</summary>
public sealed class NursingFormSync : BackgroundService
{
    private readonly Db _db; private readonly ILogger<NursingFormSync> _log;
    public NursingFormSync(Db db, ILogger<NursingFormSync> log) { _db = db; _log = log; }
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            _ = NursingFormService.Defs;
            await using var c = await _db.OpenAsync(stop);
            if (await c.ExecuteScalarAsync<int?>("SELECT OBJECT_ID('nur.FormSetting')") is null) return;
            foreach (var f in await c.QueryAsync<int>("SELECT FacilityId FROM core.Facility WHERE IsActive = 1")) await NursingFormService.SyncAsync(c, f, "system");
        }
        catch (Exception ex) { _log.LogWarning(ex, "Nursing form settings were not synced at start-up"); }
    }
}
