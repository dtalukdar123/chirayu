using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;
using static Hmis.Api.Framework.ReportSources;

namespace Hmis.Api.Framework;

/// <summary>
/// Report designer and runner. A report picks a data view (ReportSources, or a designed form's records),
/// its columns, fixed filters, questions asked when it runs, sorting and totals. The SQL is built only from
/// the view's own column names, and every value goes in as a parameter.
/// </summary>
public sealed partial class ReportService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly string[] Aggs = { "sum", "count", "avg", "min", "max" };
    private static readonly string[] FilterOps = { "eq", "ne", "in", "notIn", "contains", "startsWith", "gt", "ge", "lt", "le", "between", "empty", "notEmpty" };
    private static readonly string[] Ranges = { "today", "yesterday", "last7", "mtd", "lastMonth", "last3m", "last6m", "ytd", "lastYear" };
    public const int MaxRows = 10000;

    [GeneratedRegex("^form:F[0-9]{4,8}$")] private static partial Regex FormSourceRx();
    [GeneratedRegex("^[A-Z0-9_]{1,30}$")] private static partial Regex ListTypeRx();

    private readonly Db _db;
    private readonly int _off;

    public ReportService(Db db, IConfiguration cfg)
    {
        _db = db;
        _off = cfg.GetValue("Hospital:UtcOffsetMinutes", 330);
    }

    private DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(_off));
    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static ValidationFailed Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = new[] { message } });
    private static string[] SplitRoles(string? s) => (s ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static bool MayUse(string? allowed, IReadOnlyCollection<string> mine) { var r = SplitRoles(allowed); return r.Length == 0 || mine.Contains("ADMIN") || r.Any(mine.Contains); }

    /// <summary>Who is asking: roles and permissions from the sign-in token.</summary>
    public sealed record Caller(int FacilityId, string Username, IReadOnlyCollection<string> Roles, IReadOnlyCollection<string> Perms)
    {
        public bool IsAdmin => Roles.Contains("ADMIN");
    }

    // ================================================================== data views

    private sealed record ResolvedSource(Source Source, string? FormRoles);

    /// <summary>A built-in view, or the records of a published designed form ("form:F0001").</summary>
    private async Task<ResolvedSource> ResolveAsync(SqlConnection c, string key)
    {
        var builtIn = Find(key);
        if (builtIn is not null) return new ResolvedSource(builtIn, null);
        if (key.StartsWith("sql:", StringComparison.Ordinal)) return new ResolvedSource(await QuerySourceAsync(c, key[4..]), null);
        if (!FormSourceRx().IsMatch(key)) throw Invalid("source", "Choose the data the report reads");
        var code = key[5..];
        var f = await c.QuerySingleOrDefaultAsync<(int FormId, string Name, string? Roles, string? Def)>(@"
            SELECT f.FormId, f.Name, f.EntryRoles AS Roles, v.Definition AS Def
              FROM fx.Form f JOIN fx.FormVersion v ON v.FormId = f.FormId AND v.Version = f.PublishedVersion
             WHERE f.Code = @code", new { code });
        if (f.Def is null) throw Invalid("source", $"Form {code} is not published");
        return new ResolvedSource(FormSource(key, f.FormId, f.Name, JsonSerializer.Deserialize<FormDef>(f.Def, Json) ?? new FormDef()), f.Roles);
    }

    private static string Q(string s) => "N'" + s.Replace("'", "''") + "'";

    /// <summary>Builds a view over a designed form's records. Field keys are checked names, so they are safe inside the JSON path.</summary>
    private static Source FormSource(string key, int formId, string name, FormDef def)
    {
        var fixedCols = new List<Col>
        {
            new("recordNo", "Record no.", "text"), new("recordDate", "Date", "date"), new("createdAt", "Entered at", "datetime"),
            new("createdBy", "Entered by", "text"), new("status", "Status", "text", null, new[] { "Active", "Cancelled" }),
            new("uhid", "UHID", "text"), new("patientName", "Patient", "text")
        };
        var sel = new StringBuilder(@"SELECT r.FacilityId, r.RecordNo AS recordNo, CAST(DATEADD(minute, @off, r.CreatedAt) AS date) AS recordDate,
               DATEADD(minute, @off, r.CreatedAt) AS createdAt, r.CreatedBy AS createdBy, CASE r.Status WHEN 'ACTIVE' THEN 'Active' ELSE 'Cancelled' END AS status,
               p.Uhid AS uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS patientName");
        var cols = new List<Col>(fixedCols);
        foreach (var f in FormRules.AllFields(def))
        {
            // SQL column names ignore case, so "status" and "Status" (or "facilityid") would clash.
            if (!FormRules.KeyRx().IsMatch(f.Key) || f.Key == "facilityid" || cols.Any(x => string.Equals(x.Key, f.Key, StringComparison.OrdinalIgnoreCase))) continue;
            var path = $"'$.\"{f.Key}\"'";
            string? expr = null; string type = "text"; string? pick = null; string[]? opts = null;
            switch (f.Type)
            {
                case "text": case "textarea": case "mobile": case "email": case "time":
                    expr = $"JSON_VALUE(r.Data, {path})"; break;
                case "number": case "calc":
                    expr = $"TRY_CAST(JSON_VALUE(r.Data, {path}) AS decimal(18,4))"; type = "number"; break;
                case "date":
                    expr = $"TRY_CAST(JSON_VALUE(r.Data, {path}) AS date)"; type = "date"; break;
                case "datetime":
                    expr = $"TRY_CAST(REPLACE(JSON_VALUE(r.Data, {path}), 'T', ' ') AS datetime2(0))"; type = "datetime"; break;
                case "yesno":
                    expr = $"CASE WHEN JSON_VALUE(r.Data, {path}) = 'true' THEN 'Yes' ELSE 'No' END"; opts = new[] { "Yes", "No" }; break;
                case "select": case "radio":
                    if (!string.IsNullOrEmpty(f.List))
                    {
                        if (!ListTypeRx().IsMatch(f.List)) continue;
                        expr = $"(SELECT TOP 1 lv.Name FROM core.LookupValue lv WHERE lv.TypeCode = '{f.List}' AND lv.Code = JSON_VALUE(r.Data, {path}))";
                        pick = "lookup:" + f.List;
                    }
                    else
                    {
                        var o = (f.Options ?? new()).Where(x => x.Code.Length > 0).ToList();
                        expr = o.Count == 0 ? $"JSON_VALUE(r.Data, {path})"
                            : "CASE JSON_VALUE(r.Data, " + path + ") " + string.Join(" ", o.Select(x => $"WHEN {Q(x.Code)} THEN {Q(x.Name)}")) + $" ELSE JSON_VALUE(r.Data, {path}) END";
                        opts = o.Select(x => x.Name).ToArray();
                    }
                    break;
                case "patient": case "doctor": case "department": case "employee":
                    expr = $"JSON_VALUE(r.Data, '$.\"{f.Key}\".name')";
                    pick = f.Type is "doctor" or "department" ? f.Type : null; break;
            }
            if (expr is null) continue;
            sel.Append($", {expr} AS [{f.Key}]");
            cols.Add(new Col(f.Key, f.Label.Length > 80 ? f.Label[..80] : f.Label, type, pick, opts));
        }
        sel.Append($" FROM fx.FormRecord r LEFT JOIN pat.Patient p ON p.PatientId = r.PatientId WHERE r.FormId = {formId}");
        return new Source(key, "Form: " + name, $"Records entered on the form {name}.", Array.Empty<string>(), "recordDate", sel.ToString(), cols);
    }

    /// <summary>
    /// May this user read the view? SQL queries: designing on one needs fx.reports.sql; a report built on one is run by the report's roles.
    /// </summary>
    private static bool CanRead(Source s, string? formRoles, Caller who, bool design = false) =>
        who.IsAdmin || (s.IsQuery ? !design || who.Perms.Contains(Hmis.Api.Auth.Permissions.FxReportsSql)
            : s.Key.StartsWith("form:", StringComparison.Ordinal)
            ? MayUse(formRoles, who.Roles)
            : s.Perms.Length == 0 || s.Perms.Any(who.Perms.Contains));

    private static SourceDto ToDto(Source s) =>
        new(s.Key, s.Name, s.Description, s.DateKey, s.Columns.Select(c => new SourceColDto(c.Key, c.Label, c.Type, c.Pick, c.Options)).ToList(), s.UsesDates, s.IsQuery, s.QueryParams);

    /// <summary>The views this designer may build on: the built-in ones they can read, and every published form.</summary>
    public async Task<IEnumerable<SourceDto>> SourcesAsync(Caller who)
    {
        await using var c = await _db.OpenAsync();
        var list = All.Where(s => CanRead(s, null, who, true)).Select(ToDto).ToList();
        var forms = await c.QueryAsync<string>("SELECT Code FROM fx.Form WHERE IsActive = 1 AND PublishedVersion > 0 ORDER BY Name");
        foreach (var code in forms)
        {
            var r = await ResolveAsync(c, "form:" + code);
            if (CanRead(r.Source, r.FormRoles, who, true)) list.Add(ToDto(r.Source));
        }
        if (who.IsAdmin || who.Perms.Contains(Hmis.Api.Auth.Permissions.FxReportsSql))
            foreach (var code in await c.QueryAsync<string>("SELECT Code FROM fx.ReportQuery WHERE IsActive = 1 ORDER BY Name"))
            {
                try { list.Add(ToDto(await QuerySourceAsync(c, code))); } catch (ValidationFailed) { }
            }
        return list;
    }

    // ================================================================== checking a design

    private static readonly string[] Buckets = { "day", "month", "year", "fy", "weekday", "hour" };
    private static readonly string[] TotalModes = { "none", "sum", "avg", "count", "min", "max" };
    private static readonly string[] NumericTypes = { "number", "money" };
    private static bool IsDateType(string t) => t is "date" or "datetime";

    /// <summary>The type a column shows as once a date bucket is applied.</summary>
    private static string BucketType(string type, string? bucket) => bucket switch
    {
        "day" => "date", "month" => "month", "year" => "year", "fy" => "text", "weekday" => "weekday", "hour" => "hour", _ => type
    };
    private static string BucketLabel(string label, string? bucket) => bucket switch
    {
        "day" => label + " (day)", "month" => label + " (month)", "year" => label + " (year)", "fy" => label + " (financial year)",
        "weekday" => label + " (weekday)", "hour" => label + " (hour)", _ => label
    };
    private static string AggLabel(string? agg, string label0)
    {
        var label = label0 == label0.ToUpperInvariant() ? label0 : label0.ToLowerInvariant();   // "UHID" stays as it is
        return agg switch
    {
        "count" => "Count of " + label, "sum" => "Total " + label, "avg" => "Average " + label,
        "min" => "Lowest " + label, "max" => "Highest " + label, _ => label0
    };
    }

    /// <summary>SQL for a view column, with an optional date bucket. Keys are checked against the view, so they are safe in brackets.</summary>
    private static string Expr(string key, string? bucket)
    {
        var x = $"src.[{key}]";
        return bucket switch
        {
            "day" => $"CAST({x} AS date)",
            "month" => $"DATEFROMPARTS(YEAR({x}), MONTH({x}), 1)",
            "year" => $"YEAR({x})",
            "fy" => $"CASE WHEN {x} IS NULL THEN NULL WHEN MONTH({x}) >= 4 THEN CONCAT(RIGHT(YEAR({x}), 2), '-', RIGHT(YEAR({x}) + 1, 2)) ELSE CONCAT(RIGHT(YEAR({x}) - 1, 2), '-', RIGHT(YEAR({x}), 2)) END",
            "weekday" => $"((DATEPART(weekday, {x}) + @@DATEFIRST - 2) % 7 + 1)",   // Monday = 1 whatever the server's first day
            "hour" => $"DATEPART(hour, {x})",
            _ => x
        };
    }
    private static string AggExpr(string? agg, string e) => agg switch
    {
        null => e, "count" => $"COUNT({e})", "sum" => $"SUM({e})", "avg" => $"AVG(CAST({e} AS decimal(18,4)))", "min" => $"MIN({e})", _ => $"MAX({e})"
    };

    private static ReportDef Check(ReportDef d, Source s)
    {
        var e = new Dictionary<string, string[]>();
        void Err(string k, string m) { if (!e.ContainsKey(k)) e[k] = new[] { m }; }
        Col? ColOf(string? k) => k is null ? null : s.Columns.FirstOrDefault(c => c.Key == k);
        string? CheckBucket(string field, Col sc, string? b)
        {
            b = string.IsNullOrWhiteSpace(b) ? null : b.Trim().ToLowerInvariant();
            if (b is null) return null;
            if (!Buckets.Contains(b) || !IsDateType(sc.Type)) { Err(field, $"{sc.Label}: group by day, month or year works on dates only"); return null; }
            if (b == "hour" && sc.Type != "datetime") { Err(field, $"{sc.Label}: has no time, so it cannot be grouped by hour"); return null; }
            return b;
        }

        d.Columns ??= new(); d.Filters ??= new(); d.Params ??= new(); d.Sort ??= new(); d.Groups ??= new();
        if (d.Pivot is not null && (d.Pivot.Rows is null || d.Pivot.Rows.Count == 0) && (d.Pivot.Values is null || d.Pivot.Values.Count == 0) && string.IsNullOrEmpty(d.Pivot.Column?.Key))
            d.Pivot = null;   // an empty pivot section means "no pivot"
        var pivot = d.Pivot is not null;
        if (d.Columns.Count == 0 && !pivot) Err("columns", "Choose at least one column");
        if (d.Columns.Count > 40) Err("columns", "A report can show at most 40 columns");
        var seen = new HashSet<string>();
        foreach (var col in d.Columns)
        {
            var sc = ColOf(col.Key);
            if (sc is null) { Err("columns", $"Column {col.Key} is not in {s.Name}"); continue; }
            col.Agg = string.IsNullOrWhiteSpace(col.Agg) ? null : col.Agg.Trim().ToLowerInvariant();
            if (col.Agg is not null && !Aggs.Contains(col.Agg)) Err("columns", $"{sc.Label}: unknown total");
            if (col.Agg is "sum" or "avg" && !NumericTypes.Contains(sc.Type)) Err("columns", $"{sc.Label}: only numbers can be added up or averaged");
            col.Bucket = CheckBucket("columns", sc, col.Bucket);
            col.Total = string.IsNullOrWhiteSpace(col.Total) || col.Total == "auto" ? null : col.Total.Trim().ToLowerInvariant();
            var shownType = col.Agg == "count" ? "number" : BucketType(sc.Type, col.Bucket);
            if (col.Total is not null && !TotalModes.Contains(col.Total)) Err("columns", $"{sc.Label}: unknown subtotal");
            if (col.Total is "sum" or "avg" && !NumericTypes.Contains(shownType)) Err("columns", $"{sc.Label}: only numbers can be added up or averaged in the subtotal");
            if (!seen.Add(col.Key + "|" + col.Agg + "|" + col.Bucket)) Err("columns", $"{sc.Label} is listed twice");
            col.Label = Clean(col.Label, 60);
        }
        foreach (var f in d.Filters)
        {
            var sc = ColOf(f.Key);
            if (sc is null) { Err("filters", $"Filter column {f.Key} is not in {s.Name}"); continue; }
            f.Op = (f.Op ?? "eq").Trim();
            f.Values = f.Values?.Select(v => (v ?? "").Trim()).ToList();
            if (f.Op is not "between") f.Values = f.Values?.Where(v => v.Length > 0).ToList();
            if (!FilterOps.Contains(f.Op)) Err("filters", $"{sc.Label}: unknown condition");
            if (f.Op is "contains" or "startsWith" && sc.Type != "text") Err("filters", $"{sc.Label}: “{(f.Op == "contains" ? "contains" : "starts with")}” works on text only");
            if (f.Op is "between" && sc.Type == "text") Err("filters", $"{sc.Label}: “between” works on numbers and dates");
            if (f.Op is "in" or "notIn" && (f.Values is null || f.Values.Count == 0)) Err("filters", $"{sc.Label}: pick at least one value");
            if (f.Op is "between" && (f.Values is null || f.Values.Take(2).All(v => v.Length == 0))) Err("filters", $"{sc.Label}: enter the from or the to value");
            if (f.Op is not ("in" or "notIn" or "between" or "empty" or "notEmpty") && string.IsNullOrWhiteSpace(f.Value)) Err("filters", $"{sc.Label}: enter the value");
            if (f.Values is { Count: > 200 }) Err("filters", $"{sc.Label}: at most 200 values");
        }
        if (d.Filters.Count > 20) Err("filters", "At most 20 filters");
        foreach (var p in d.Params)
        {
            var sc = ColOf(p.Key);
            if (sc is null) { Err("params", $"Question column {p.Key} is not in {s.Name}"); continue; }
            p.Op = p.Op switch { "contains" => "contains", "between" => "between", _ => "in" };
            p.List = string.IsNullOrWhiteSpace(p.List) || p.Op != "in" ? null : p.List.Trim().ToUpperInvariant();
            if (p.List is not null && !Regex.IsMatch(p.List, "^DL[0-9]{4,8}$")) Err("params", $"{sc.Label}: choose a data list");
            if (p.Op == "contains" && sc.Type != "text") Err("params", $"{sc.Label}: “contains” works on text only");
            if (p.Op == "between" && sc.Type == "text") Err("params", $"{sc.Label}: “from – to” works on numbers and dates");
            p.Label = Clean(p.Label, 60);
        }
        if (d.Params.Count > 10) Err("params", "At most 10 questions");
        if (d.Params.GroupBy(p => p.Key).Any(g => g.Count() > 1)) Err("params", "A column is asked twice");
        foreach (var o in d.Sort)
            if (!d.Columns.Any(x => x.Key == o.Key)) Err("sort", "Sort only by columns the report shows");

        // Grouping (lists only; a pivot has its own row headings).
        if (pivot) d.Groups = new();
        if (d.Groups.Count > 3) Err("groups", "Group by at most 3 levels");
        foreach (var g in d.Groups)
        {
            var sc = ColOf(g.Key);
            if (sc is null) { Err("groups", $"Group column {g.Key} is not in {s.Name}"); continue; }
            g.Bucket = CheckBucket("groups", sc, g.Bucket);
            g.Label = Clean(g.Label, 60);
        }
        if (d.Groups.GroupBy(g => g.Key + "|" + g.Bucket).Any(x => x.Count() > 1)) Err("groups", "A column is grouped twice");
        if (d.Groups.Count == 0) d.GroupDetail = null;

        // Pivot.
        if (d.Pivot is { } pv)
        {
            pv.Rows ??= new(); pv.Values ??= new(); pv.Column ??= new();
            if (pv.Rows.Count is 0 or > 3) Err("pivot", "A pivot has 1 to 3 row headings");
            foreach (var r in pv.Rows)
            {
                var sc = ColOf(r.Key);
                if (sc is null) { Err("pivot", $"Row heading {r.Key} is not in {s.Name}"); continue; }
                r.Bucket = CheckBucket("pivot", sc, r.Bucket); r.Label = Clean(r.Label, 60);
            }
            var cc = ColOf(pv.Column.Key);
            if (cc is null) Err("pivot", "Choose the column heading of the pivot");
            else { pv.Column.Bucket = CheckBucket("pivot", cc, pv.Column.Bucket); pv.Column.Label = Clean(pv.Column.Label, 60); }
            if (pv.Values.Count is 0 or > 4) Err("pivot", "A pivot shows 1 to 4 values in each cell");
            foreach (var v in pv.Values)
            {
                v.Agg = (v.Agg ?? "count").Trim().ToLowerInvariant();
                v.Label = Clean(v.Label, 60);
                if (!Aggs.Contains(v.Agg)) { Err("pivot", "Unknown value"); continue; }
                if (v.Key == "*") { v.Agg = "count"; continue; }
                var sc = ColOf(v.Key);
                if (sc is null) { Err("pivot", $"Value column {v.Key} is not in {s.Name}"); continue; }
                if (v.Agg is "sum" or "avg" && !NumericTypes.Contains(sc.Type)) Err("pivot", $"{sc.Label}: only numbers can be added up or averaged");
            }
        }

        if (d.Drill is not null)
        {
            var code = (d.Drill.Report ?? "").Trim().ToUpperInvariant();
            d.Drill = Regex.IsMatch(code, "^R[0-9]{4,8}$") ? new ReportDrillDef { Report = code } : null;
        }
        if (s.UsesDates) d.DateKey = "$dates";
        else
        {
            if (string.IsNullOrEmpty(d.DateKey) || d.DateKey == "$dates") d.DateKey = null;
            if (d.DateKey is not null && ColOf(d.DateKey) is not { Type: "date" or "datetime" }) Err("dateKey", "Choose a date column for the date range");
        }
        if (d.DefaultRange is not null && !Ranges.Contains(d.DefaultRange)) d.DefaultRange = "today";
        if (d.About is not null) { d.About.What = Clean(d.About.What, 1000); d.About.Verify = Clean(d.About.Verify, 1000); }
        if (e.Count > 0) throw new ValidationFailed(e);
        return d;
    }

    // ================================================================== saving designs

    private sealed class ReportRow
    {
        public int Id { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string Definition { get; set; } = "{}";
        public string? Roles { get; set; }
        public bool Active { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }

    private const string ReportSql = "SELECT ReportId AS Id, Code, Name, Description, Definition, Roles, IsActive AS Active, UpdatedAt, UpdatedBy FROM fx.Report";
    private static ReportDef ParseDef(string json) => JsonSerializer.Deserialize<ReportDef>(json, Json) ?? new ReportDef();

    public async Task<IEnumerable<ReportListDto>> ReportsAsync(bool includeInactive)
    {
        await using var c = await _db.OpenAsync();
        var rows = await c.QueryAsync<ReportRow>(ReportSql + (includeInactive ? "" : " WHERE IsActive = 1") + " ORDER BY Name");
        return rows.Select(r =>
        {
            var d = ParseDef(r.Definition);
            return new ReportListDto
            {
                Id = r.Id, Code = r.Code, Name = r.Name, Description = r.Description, Source = d.Source, SourceName = Find(d.Source)?.Name ?? (d.Source.StartsWith("sql:") ? "SQL query " + d.Source[4..] : d.Source),
                Roles = SplitRoles(r.Roles), Active = r.Active, UpdatedAt = r.UpdatedAt, UpdatedBy = r.UpdatedBy
            };
        });
    }

    public async Task<ReportDto> ReportAsync(int id)
    {
        await using var c = await _db.OpenAsync();
        var r = await c.QuerySingleOrDefaultAsync<ReportRow>(ReportSql + " WHERE ReportId = @id", new { id }) ?? throw new NotFound("Report not found");
        return new ReportDto { Id = r.Id, Code = r.Code, Name = r.Name, Description = r.Description, Roles = SplitRoles(r.Roles), Active = r.Active, Definition = ParseDef(r.Definition) };
    }

    public async Task<ReportDto> SaveReportAsync(int? id, ReportSave body, Caller who)
    {
        var name = Clean(body.Name, 100);
        if (name is null || name.Length < 3) throw Invalid("name", "Enter the report name (3 characters or more)");
        if (body.Definition is null) throw Invalid("definition", "The design is missing");
        await using var c = await _db.OpenAsync();
        var src = await ResolveAsync(c, body.Definition.Source ?? "");
        if (!CanRead(src.Source, src.FormRoles, who, true)) throw new Forbidden(src.Source.IsQuery ? "Building reports on SQL queries needs the permission “Write SQL queries for reports”." : "Your role cannot read this data, so it cannot build a report on it.");
        var def = Check(body.Definition, src.Source);
        var json = JsonSerializer.Serialize(def, Json);
        if (json.Length > 100_000) throw Invalid("definition", "The design is too large");
        var wanted = (body.Roles ?? Array.Empty<string>()).Select(r => (r ?? "").Trim().ToUpperInvariant()).Where(r => r.Length > 0).Distinct().ToArray();
        if (wanted.Length > 0)
        {
            var known = (await c.QueryAsync<string>("SELECT Code FROM sec.Role WHERE Code IN @wanted", new { wanted })).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (wanted.Any(r => !known.Contains(r))) throw Invalid("roles", "Choose roles from the list");
        }
        var roles = wanted.Length == 0 ? null : string.Join(",", wanted);
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM fx.Report WHERE Name = @name AND ReportId <> @id", new { name, id = id ?? 0 }) > 0)
            throw new OpdConflict("A report with this name already exists");
        await using var tx = await c.BeginTransactionAsync();
        var isNew = id is null;
        var args = new { id, name, desc = Clean(body.Description, 300), json, roles, active = body.Active ?? true, by = who.Username };
        string code;
        if (id is null)
        {
            var p = new DynamicParameters();
            p.Add("@Kind", "REPORT"); p.Add("@Period", "-"); p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
            await c.ExecuteAsync("fx.usp_NextNumber", p, tx, commandType: CommandType.StoredProcedure);
            code = "R" + p.Get<int>("@Number").ToString("D4");
            id = await c.ExecuteScalarAsync<int>(@"INSERT fx.Report (Code, Name, Description, Definition, Roles, IsActive, CreatedBy) OUTPUT INSERTED.ReportId
                VALUES (@code, @name, @desc, @json, @roles, @active, @by)", new { code, args.name, args.desc, args.json, args.roles, args.active, args.by }, tx);
        }
        else
        {
            code = await c.ExecuteScalarAsync<string?>("SELECT Code FROM fx.Report WITH (UPDLOCK) WHERE ReportId = @id", new { id }, tx) ?? throw new NotFound("Report not found");
            await c.ExecuteAsync(@"UPDATE fx.Report SET Name = @name, Description = @desc, Definition = @json, Roles = @roles, IsActive = @active,
                UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ReportId = @id", args, tx);
        }
        await c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, NewValues, ChangedBy) VALUES ('FxReport', @code, @action, @json, @by)",
            new { code, action = isNew ? "C" : "U", json, by = who.Username }, tx);
        await tx.CommitAsync();
        return await ReportAsync(id!.Value);
    }

    // ================================================================== running

    private async Task<(ReportRow Row, ReportDef Def, ResolvedSource Src)> RunnableAsync(SqlConnection c, string? code, Caller who)
    {
        var r = await c.QuerySingleOrDefaultAsync<ReportRow>(ReportSql + " WHERE Code = @code", new { code = (code ?? "").Trim().ToUpperInvariant() });
        if (r is null || !r.Active) throw new NotFound("This report is not available");
        if (!MayUse(r.Roles, who.Roles)) throw new Forbidden("Your role cannot run this report. Ask IT to add your role to it.");
        var def = ParseDef(r.Definition);
        var src = await ResolveAsync(c, def.Source);
        if (!CanRead(src.Source, src.FormRoles, who)) throw new Forbidden("Your role cannot see the data this report reads.");
        return (r, Check(def, src.Source), src);
    }

    /// <summary>Reports this user may run, for the report library.</summary>
    public async Task<IEnumerable<ReportListDto>> LibraryAsync(Caller who)
    {
        await using var c = await _db.OpenAsync();
        var rows = await c.QueryAsync<ReportRow>(ReportSql + " WHERE IsActive = 1 ORDER BY Name");
        var out_ = new List<ReportListDto>();
        foreach (var r in rows)
        {
            if (!MayUse(r.Roles, who.Roles)) continue;
            var d = ParseDef(r.Definition);
            ResolvedSource src;
            try { src = await ResolveAsync(c, d.Source); } catch (ValidationFailed) { continue; }
            if (!CanRead(src.Source, src.FormRoles, who)) continue;
            out_.Add(new ReportListDto { Id = r.Id, Code = r.Code, Name = r.Name, Description = r.Description, Source = d.Source, SourceName = src.Source.Name, Active = true });
        }
        return out_;
    }

    public async Task<ReportRunInfo> RunInfoAsync(string? code, Caller who)
    {
        await using var c = await _db.OpenAsync();
        var (r, d, src) = await RunnableAsync(c, code, who);
        var cols = src.Source.Columns;
        var qps = (src.Source.QueryParams ?? Array.Empty<QueryParamDef>())
            .Select(q => new RunParamDto("$" + q.Name, q.Label ?? q.Name, "value", q.Required == true, q.Type, q.Pick, null));
        var own = d.Params.Select(p => { var sc = cols.First(x => x.Key == p.Key); return new RunParamDto(p.Key, p.Label ?? sc.Label, p.Op, p.Required == true, sc.Type, sc.Pick, sc.Options, p.List); });
        return new ReportRunInfo(r.Code, r.Name, r.Description, d.About, d.DateKey, d.DefaultRange, qps.Concat(own).ToList(),
            cols.Select(x => new SourceColDto(x.Key, x.Label, x.Type, x.Pick, x.Options)).ToList(), d.Drill?.Report);
    }

    public async Task<ReportResult> RunAsync(string? code, ReportRunInput input, Caller who)
    {
        await using var c = await _db.OpenAsync();
        var (_, d, src) = await RunnableAsync(c, code, who);
        return await ExecuteAsync(c, d, src.Source, input.From, input.To, input.Params, Math.Clamp(input.Limit ?? MaxRows, 1, MaxRows), who.FacilityId);
    }

    /// <summary>Runs a design that is not saved yet (designer preview), at most 200 rows.</summary>
    public async Task<ReportResult> PreviewAsync(ReportPreviewInput input, Caller who)
    {
        if (input.Definition is null) throw Invalid("definition", "The design is missing");
        await using var c = await _db.OpenAsync();
        var src = await ResolveAsync(c, input.Definition.Source ?? "");
        if (!CanRead(src.Source, src.FormRoles, who, true)) throw new Forbidden("Your role cannot read this data.");
        var d = Check(input.Definition, src.Source);
        return await ExecuteAsync(c, d, src.Source, input.From, input.To, input.Params, 200, who.FacilityId, preview: true);
    }

    /// <summary>
    /// Runs a design held elsewhere (a dashboard tile, dashboards v2). design = true: the designer's own check (SQL queries need fx.reports.sql);
    /// false: a viewer, whose access was already checked on the dashboard; built-in views and forms still check their own permissions.
    /// </summary>
    public async Task<ReportResult> RunDefinitionAsync(ReportDef def, DateOnly? from, DateOnly? to, Dictionary<string, JsonElement>? pars, int limit, Caller who, bool design)
    {
        await using var c = await _db.OpenAsync();
        var src = await ResolveAsync(c, def.Source ?? "");
        if (!CanRead(src.Source, src.FormRoles, who, design)) throw new Forbidden("Your role cannot read this data.");
        foreach (var col in def.Columns.Where(x => x.Key == "*" && x.Agg == "count")) col.Key = src.Source.Columns[0].Key;   // counting rows
        var d = Check(def, src.Source);
        return await ExecuteAsync(c, d, src.Source, from, to, pars, Math.Clamp(limit, 1, MaxRows), who.FacilityId);
    }

    private static IEnumerable<string> Strings(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Array => e.EnumerateArray().Where(x => x.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null)
            .Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : x.ValueKind == JsonValueKind.Null ? "" : x.GetRawText()),
        JsonValueKind.String => new[] { e.GetString()! },
        JsonValueKind.Number => new[] { e.GetRawText() },
        _ => Array.Empty<string>()
    };

    private static readonly string[] DateFormats = { "yyyy-MM-dd", "dd-MM-yyyy", "dd/MM/yyyy", "d-M-yyyy", "d/M/yyyy", "dd-MMM-yyyy", "d MMM yyyy" };

    /// <summary>A typed value for a filter or question. Date-and-time columns are compared by their date, so they take a date.</summary>
    private static object TypedValue(string type, string v, string what, string field = "params")
    {
        v = v.Trim();
        switch (type)
        {
            case "number":
            case "money":
                return decimal.TryParse(v.Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? n : throw Invalid(field, $"{what}: enter a number");
            case "date":
            case "datetime":
                return DateTime.TryParseExact(v.Length > 10 && v[10] == 'T' ? v[..10] : v, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
                    ? dt.Date : throw Invalid(field, $"{what}: enter a date");
            default:
                return v.Length > 200 ? v[..200] : v;
        }
    }

    private static string Like(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[");

    /// <summary>A WHERE condition for one filter or question. Every value goes in as a parameter.</summary>
    private static string Cond(Col col, string op, string? value, IReadOnlyList<string>? values, string label, Func<object, string> par, string field)
    {
        var x = $"src.[{col.Key}]";
        var xd = col.Type == "datetime" ? $"CAST({x} AS date)" : x;   // compare a date-and-time by its date
        object V(string v) => TypedValue(col.Type, v, label, field);
        switch (op)
        {
            case "eq": return $"{xd} = {par(V(value!))}";
            case "ne": return $"({xd} <> {par(V(value!))} OR {x} IS NULL)";
            case "gt": return $"{xd} > {par(V(value!))}";
            case "ge": return $"{xd} >= {par(V(value!))}";
            case "lt": return $"{xd} < {par(V(value!))}";
            case "le": return $"{xd} <= {par(V(value!))}";
            case "contains": return $"{x} LIKE {par("%" + Like(value!.Trim()) + "%")} ESCAPE '\\'";
            case "startsWith": return $"{x} LIKE {par(Like(value!.Trim()) + "%")} ESCAPE '\\'";
            case "in": return $"{xd} IN {par(values!.Select(V).ToArray())}";
            case "notIn": return $"({xd} NOT IN {par(values!.Select(V).ToArray())} OR {x} IS NULL)";
            case "between":
            {
                var lo = values!.Count > 0 ? values[0] : ""; var hi = values.Count > 1 ? values[1] : "";
                var parts = new List<string>();
                if (lo.Trim().Length > 0) parts.Add($"{xd} >= {par(V(lo))}");
                if (hi.Trim().Length > 0) parts.Add($"{xd} <= {par(V(hi))}");
                return parts.Count == 0 ? "1 = 1" : string.Join(" AND ", parts);
            }
            case "empty": return col.Type == "text" ? $"({x} IS NULL OR {x} = '')" : $"{x} IS NULL";
            default: return col.Type == "text" ? $"({x} IS NOT NULL AND {x} <> '')" : $"{x} IS NOT NULL";
        }
    }

    private static DbType DbType_(string type) => type switch { "number" => DbType.Decimal, "date" => DbType.Date, _ => DbType.String };

    /// <summary>Everything before SELECT: the date range, facility, fixed filters, questions, and a SQL query's own parameters.</summary>
    private (DynamicParameters P, List<string> Where, Func<object, string> Par) Conditions(ReportDef d, Source s, DateOnly? from, DateOnly? to,
        Dictionary<string, JsonElement>? answers, int facilityId, bool preview)
    {
        var p = new DynamicParameters();
        p.Add("@off", _off); p.Add("@fac", facilityId);
        var where = new List<string>();
        if (s.Facility) where.Add("src.FacilityId = @fac");
        var n = 0;
        string Par(object v) { var name = "@p" + n++; p.Add(name, v); return name; }
        Col ColOf(string k) => s.Columns.First(x => x.Key == k);
        List<string> Answer(string key) => answers is not null && answers.TryGetValue(key, out var a)
            ? Strings(a).Take(200).ToList() : new List<string>();

        // Date range: on a date column, or handed to the SQL query as @FromDate / @ToDate.
        if (from is not null || to is not null)
        {
            var f = from ?? to!.Value; var t = to ?? from!.Value;
            if (t < f) throw Invalid("to", "The end date is before the start date");
            if (t.DayNumber - f.DayNumber > 3660) throw Invalid("to", "Choose at most 10 years");
            if (s.IsQuery) { p.Add("@dfrom", f.ToDateTime(TimeOnly.MinValue), DbType.Date); p.Add("@dto", t.ToDateTime(TimeOnly.MinValue), DbType.Date); }
            else if (d.DateKey is not null)
                where.Add($"CAST(src.[{d.DateKey}] AS date) BETWEEN {Par(f.ToDateTime(TimeOnly.MinValue))} AND {Par(t.ToDateTime(TimeOnly.MinValue))}");
        }
        else
        {
            if (d.DateKey is not null && !preview) throw Invalid("from", "Choose the dates");
            if (s.IsQuery) { var today = Today.ToDateTime(TimeOnly.MinValue); p.Add("@dfrom", today, DbType.Date); p.Add("@dto", today, DbType.Date); }
        }

        // A SQL query's own @parameters (empty answer = NULL; the query decides what NULL means).
        foreach (var qp in s.QueryParams ?? Array.Empty<QueryParamDef>())
        {
            var v = Answer("$" + qp.Name).FirstOrDefault(x => x.Trim().Length > 0);
            var label = qp.Label ?? qp.Name;
            if (v is null && qp.Required == true && !preview) throw Invalid("params", $"Answer “{label}”");
            p.Add("@qp_" + qp.Name, v is null ? null : TypedValue(qp.Type, v, label), DbType_(qp.Type));
        }

        foreach (var fl in d.Filters)
        {
            var col = ColOf(fl.Key);
            where.Add(Cond(col, fl.Op, fl.Value, fl.Values, col.Label, Par, "filters"));
        }
        foreach (var q in d.Params)
        {
            var col = ColOf(q.Key);
            var label = q.Label ?? col.Label;
            var values = Answer(q.Key);
            if (q.Op != "between") values = values.Where(v => v.Trim().Length > 0).ToList();
            if (values.All(v => v.Trim().Length == 0))
            {
                if (q.Required == true && !preview) throw Invalid("params", $"Answer “{label}”");
                continue;
            }
            where.Add(q.Op switch
            {
                "contains" => Cond(col, "contains", values[0], null, label, Par, "params"),
                "between" => Cond(col, "between", null, values, label, Par, "params"),
                _ => Cond(col, "in", null, values, label, Par, "params")
            });
        }
        return (p, where, Par);
    }

    private async Task<ReportResult> ExecuteAsync(SqlConnection c, ReportDef d, Source s, DateOnly? from, DateOnly? to,
        Dictionary<string, JsonElement>? answers, int limit, int facilityId, bool preview = false)
    {
        var sw = Stopwatch.StartNew();
        var (p, where, _) = Conditions(d, s, from, to, answers, facilityId, preview);
        if (where.Count == 0) where.Add("1 = 1");
        var result = d.Pivot is not null
            ? await PivotAsync(c, d, s, p, where, limit)
            : await TableAsync(c, d, s, p, where, limit);
        return result with { Ms = sw.ElapsedMilliseconds, Drill = d.Drill?.Report, UsesDates = s.UsesDates };
    }

    private static async Task<List<IDictionary<string, object?>>> QueryRows(SqlConnection c, string sql, DynamicParameters p)
    {
        try { return (await c.QueryAsync(sql, p, commandTimeout: 60)).Select(r => (IDictionary<string, object?>)r).ToList(); }
        catch (SqlException ex) when (ex.Number == -2) { throw new OpdConflict("The report took too long. Choose a shorter date range or add filters."); }
        catch (SqlException ex) when (ex.Number is 8115 or 8114 or 245 or 241 or 242)
        { throw new OpdConflict("The data could not be read as asked (" + ex.Message.Split('\n')[0] + "). Check the filters and the SQL query."); }
    }

    // ------------------------------------------------------------------ a list, with optional groups and a summary

    private static async Task<ReportResult> TableAsync(SqlConnection c, ReportDef d, Source s, DynamicParameters p, List<string> where, int limit)
    {
        Col ColOf(string k) => s.Columns.First(x => x.Key == k);
        p.Add("@lim", limit + 1);
        var summary = d.Columns.Any(x => x.Agg is not null);
        var gx = d.Groups.Select(g => Expr(g.Key, g.Bucket)).ToList();
        var cx = d.Columns.Select(x => Expr(x.Key, x.Bucket)).ToList();
        var select = gx.Select((e, i) => $"{e} AS [g{i}]").Concat(d.Columns.Select((x, i) => $"{AggExpr(x.Agg, cx[i])} AS [c{i}]"));
        var groupBy = summary ? gx.Concat(d.Columns.Select((x, i) => x.Agg is null ? cx[i] : null).OfType<string>()).Distinct().ToList() : new List<string>();
        var order = d.Groups.Select((g, i) => $"[g{i}]" + (g.Desc == true ? " DESC" : "")).ToList();
        order.AddRange(d.Sort.Select(o => $"[c{d.Columns.FindIndex(x => x.Key == o.Key)}]" + (o.Desc == true ? " DESC" : "")));
        if (d.Sort.Count == 0 && d.Columns.Count > 0)
        {
            var first = d.Columns.FindIndex(x => x.Agg is null);   // a summary sorts by what it is grouped on (e.g. the month), not the count
            order.Add($"[c{(first < 0 ? 0 : first)}]");
        }

        var sql = $@"SELECT TOP (@lim) {string.Join(", ", select)}
                       FROM ({s.Sql}) src
                      WHERE {string.Join(" AND ", where)}
                      {(groupBy.Count > 0 ? "GROUP BY " + string.Join(", ", groupBy) : "")}
                      ORDER BY {string.Join(", ", order)}";
        var raw = await QueryRows(c, sql, p);
        var rows = raw.Select(r => d.Groups.Select((_, i) => Normalise(r[$"g{i}"])).Concat(d.Columns.Select((_, i) => Normalise(r[$"c{i}"]))).ToArray()).ToList();
        var truncated = rows.Count > limit;
        if (truncated) rows.RemoveAt(rows.Count - 1);

        var cols = d.Groups.Select(g =>
        {
            var sc = ColOf(g.Key);
            return new ResultCol(g.Key, g.Label ?? BucketLabel(sc.Label, g.Bucket), BucketType(sc.Type, g.Bucket), null, null, "group", g.Bucket);
        }).Concat(d.Columns.Select(x =>
        {
            var sc = ColOf(x.Key);
            var type = x.Agg == "count" ? "number" : BucketType(sc.Type, x.Bucket);
            var label = x.Label ?? AggLabel(x.Agg, BucketLabel(sc.Label, x.Bucket));
            var auto = summary ? (x.Agg is "sum" or "count" ? "sum" : null) : (type == "money" || IsAmount(x.Key) ? "sum" : null);
            var total = x.Total == "none" ? null : x.Total ?? auto;
            return new ResultCol(x.Key, label, type, x.Agg, total, null, x.Bucket);
        })).ToList();

        object?[]? totals = null;
        if (d.Totals != false && rows.Count > 0)
        {
            totals = cols.Select((col, i) => col.Role == "group" ? null : Aggregate(col.Total, rows.Select(r => r[i]))).ToArray();
            if (totals.All(t => t is null)) totals = null;
        }
        return new ReportResult(cols, rows, totals, truncated, rows.Count, 0, "table", d.Groups.Count, d.GroupDetail != false);
    }

    /// <summary>A subtotal or total over some values: sum, avg, count, min or max.</summary>
    private static object? Aggregate(string? mode, IEnumerable<object?> values)
    {
        if (mode is null) return null;
        var list = values.Where(v => v is not null && !(v is string t && t.Length == 0)).ToList();
        decimal Num(object? v) => v switch { decimal m => m, int k => k, long l => l, short h => h, byte b => b, double f => (decimal)f, _ => 0m };
        switch (mode)
        {
            case "count": return list.Count;
            case "sum": return list.Count == 0 ? 0m : list.Sum(Num);
            case "avg": return list.Count == 0 ? null : Math.Round(list.Average(Num), 4);
            case "min": return list.Count == 0 ? null : list.OrderBy(v => v, ValueOrder.Instance).First();
            case "max": return list.Count == 0 ? null : list.OrderBy(v => v, ValueOrder.Instance).Last();
            default: return null;
        }
    }

    /// <summary>Orders mixed report values: numbers as numbers, everything else as text; empty last.</summary>
    private sealed class ValueOrder : IComparer<object?>
    {
        public static readonly ValueOrder Instance = new();
        public int Compare(object? a, object? b)
        {
            if (a is null) return b is null ? 0 : 1;
            if (b is null) return -1;
            if (a is IConvertible && b is IConvertible && a is not string && b is not string && a is not bool && b is not bool)
                return Convert.ToDecimal(a, CultureInfo.InvariantCulture).CompareTo(Convert.ToDecimal(b, CultureInfo.InvariantCulture));
            return string.Compare(Convert.ToString(a, CultureInfo.InvariantCulture), Convert.ToString(b, CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
        }
    }

    // ------------------------------------------------------------------ pivot (cross-tab)

    public const int MaxPivotColumns = 60;

    private static async Task<ReportResult> PivotAsync(SqlConnection c, ReportDef d, Source s, DynamicParameters p, List<string> where, int limit)
    {
        var pv = d.Pivot!;
        Col ColOf(string k) => s.Columns.First(x => x.Key == k);
        var totals = pv.Totals != false;
        var rx = pv.Rows.Select(r => Expr(r.Key, r.Bucket)).ToList();
        var kx = Expr(pv.Column.Key, pv.Column.Bucket);
        var vx = pv.Values.Select(v => v.Key == "*" ? "COUNT(*)" : AggExpr(v.Agg, Expr(v.Key, null))).ToList();
        var rowList = string.Join(", ", rx);
        var sets = totals ? $"GROUPING SETS (({rowList}, {kx}), ({rowList}), ({kx}), ())" : $"{rowList}, {kx}";
        var sql = $@"SELECT TOP (200001) {string.Join(", ", rx.Select((e, i) => $"{e} AS [r{i}]"))}, {kx} AS [k], {string.Join(", ", vx.Select((e, i) => $"{e} AS [v{i}]"))},
                            {(totals ? $"GROUPING({kx}) AS [gk], GROUPING({rx[0]}) AS [gr]" : "0 AS [gk], 0 AS [gr]")}
                       FROM ({s.Sql}) src
                      WHERE {string.Join(" AND ", where)}
                      GROUP BY {sets}";
        var raw = await QueryRows(c, sql, p);
        if (raw.Count > 200000) throw new OpdConflict("The pivot has too many rows. Choose a shorter date range, add filters or group by month.");

        static string Key(IEnumerable<object?> vals) => string.Join("\u0001", vals.Select(v => v is null ? "\u0000" : Convert.ToString(v, CultureInfo.InvariantCulture)));
        var nr = pv.Rows.Count; var nv = pv.Values.Count;
        bool G(IDictionary<string, object?> r, string k) => Convert.ToInt32(r[k], CultureInfo.InvariantCulture) == 1;
        var cells = raw.Where(r => !G(r, "gk") && !G(r, "gr")).ToList();
        var colVals = cells.Select(r => Normalise(r["k"])).Distinct().OrderBy(v => v, ValueOrder.Instance).ToList();
        var colLabel = pv.Column.Label ?? BucketLabel(ColOf(pv.Column.Key).Label, pv.Column.Bucket);
        if (colVals.Count > MaxPivotColumns)
            throw Invalid("pivot", $"{colLabel} has {colVals.Count} different values; a pivot can show {MaxPivotColumns} columns. Group it by month or year, or add a filter.");
        var colIndex = colVals.Select((v, i) => (v, i)).ToDictionary(x => Key(new[] { x.v }), x => x.i);

        // One output row per row-heading combination.
        var rowMap = new Dictionary<string, object?[]>();
        var order = new List<string>();
        var width = nr + colVals.Count * nv + (totals ? nv : 0);
        object?[] RowFor(IDictionary<string, object?> r)
        {
            var keys = Enumerable.Range(0, nr).Select(i => Normalise(r[$"r{i}"])).ToArray();
            var k = Key(keys);
            if (!rowMap.TryGetValue(k, out var row)) { row = new object?[width]; Array.Copy(keys, row, nr); rowMap[k] = row; order.Add(k); }
            return row;
        }
        foreach (var r in cells)
        {
            var row = RowFor(r);
            var ci = colIndex[Key(new[] { Normalise(r["k"]) })];
            for (var j = 0; j < nv; j++) row[nr + ci * nv + j] = Normalise(r[$"v{j}"]);
        }
        object?[]? totalRow = null;
        if (totals)
        {
            foreach (var r in raw.Where(r => G(r, "gk") && !G(r, "gr")))                 // row totals
            {
                var row = RowFor(r);
                for (var j = 0; j < nv; j++) row[nr + colVals.Count * nv + j] = Normalise(r[$"v{j}"]);
            }
            totalRow = new object?[width];
            foreach (var r in raw.Where(r => G(r, "gr")))
            {
                if (G(r, "gk")) { for (var j = 0; j < nv; j++) totalRow[nr + colVals.Count * nv + j] = Normalise(r[$"v{j}"]); }   // grand total
                else
                {
                    var ci = colIndex.TryGetValue(Key(new[] { Normalise(r["k"]) }), out var x) ? x : -1;
                    if (ci >= 0) for (var j = 0; j < nv; j++) totalRow[nr + ci * nv + j] = Normalise(r[$"v{j}"]);
                }
            }
        }

        var rows = order.Select(k => rowMap[k]).ToList();
        if (pv.SortByTotal == true)
        {
            var at = totals ? nr + colVals.Count * nv : -1;
            decimal Score(object?[] r) => at >= 0 ? (r[at] is null ? decimal.MinValue : Convert.ToDecimal(r[at], CultureInfo.InvariantCulture))
                : Enumerable.Range(0, colVals.Count).Sum(i => r[nr + i * nv] is null ? 0m : Convert.ToDecimal(r[nr + i * nv], CultureInfo.InvariantCulture));
            rows = rows.OrderByDescending(Score).ToList();
        }
        else
        {
            var cmp = Comparer<object?[]>.Create((a, b) => { for (var i = 0; i < nr; i++) { var r = ValueOrder.Instance.Compare(a[i], b[i]); if (r != 0) return pv.Rows[i].Desc == true ? -r : r; } return 0; });
            rows.Sort(cmp);
        }
        var truncated = rows.Count > Math.Min(limit, 5000);
        if (truncated) rows = rows.Take(Math.Min(limit, 5000)).ToList();

        string VLabel(ReportPivotValue v) => v.Label ?? (v.Key == "*" ? "Number of rows" : AggLabel(v.Agg, ColOf(v.Key).Label));
        string VType(ReportPivotValue v) => v.Key == "*" || v.Agg == "count" ? "number" : v.Agg == "avg" ? "number" : ColOf(v.Key).Type;
        var cols = pv.Rows.Select(r => { var sc = ColOf(r.Key); return new ResultCol(r.Key, r.Label ?? BucketLabel(sc.Label, r.Bucket), BucketType(sc.Type, r.Bucket), null, null, "row", r.Bucket); }).ToList();
        foreach (var cv in colVals)
            cols.AddRange(pv.Values.Select((v, j) => new ResultCol($"v{j}", VLabel(v), VType(v), v.Agg, null, "value", null, cv)));
        if (totals) cols.AddRange(pv.Values.Select((v, j) => new ResultCol($"t{j}", nv > 1 ? "Total · " + VLabel(v) : "Total", VType(v), v.Agg, null, "total")));
        var cc = ColOf(pv.Column.Key);
        var pivotCol = new ResultCol(pv.Column.Key, colLabel, BucketType(cc.Type, pv.Column.Bucket), null, null, "pivot", pv.Column.Bucket);
        return new ReportResult(cols, rows, totalRow, truncated, rows.Count, 0, "pivot", 0, true, null, pivotCol);
    }

    private static bool IsAmount(string key) => key is "qty" or "amount" or "fee";

    private static object? Normalise(object? v) => v switch
    {
        DateTime dt when dt.TimeOfDay == TimeSpan.Zero => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime dt => dt.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture),
        DateTimeOffset o => o.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        TimeSpan t => t.ToString(@"hh\:mm", CultureInfo.InvariantCulture),
        decimal m => Math.Round(m, 4),
        double f => Math.Round((decimal)f, 4),
        float f => Math.Round((decimal)f, 4),
        bool b => b ? "Yes" : "No",
        Guid g => g.ToString(),
        byte[] => "(binary)",
        _ => v
    };

    // ------------------------------------------------------------------ values for pick lists

    /// <summary>The different values of a text column (up to 500), for pick lists in questions and filters.</summary>
    private static async Task<IEnumerable<string>> DistinctAsync(SqlConnection c, Source s, string? key, string? q, DateOnly? from, DateOnly? to, string? dateKey, int facilityId, int off)
    {
        var col = s.Columns.FirstOrDefault(x => x.Key == key) ?? throw Invalid("key", "Unknown column");
        if (col.Type != "text") return Array.Empty<string>();
        var p = new DynamicParameters();
        p.Add("@fac", facilityId); p.Add("@off", off);
        var where = new List<string> { $"src.[{col.Key}] IS NOT NULL", $"src.[{col.Key}] <> ''" };
        if (s.Facility) where.Add("src.FacilityId = @fac");
        var t = Clean(q, 60);
        if (t is not null) { p.Add("@q", "%" + Like(t) + "%"); where.Add($"src.[{col.Key}] LIKE @q ESCAPE '\\'"); }
        var f = from ?? to; var u = to ?? from;
        if (s.IsQuery)
        {
            var today = DateTime.UtcNow.AddMinutes(off).Date;
            p.Add("@dfrom", f?.ToDateTime(TimeOnly.MinValue) ?? today, DbType.Date); p.Add("@dto", u?.ToDateTime(TimeOnly.MinValue) ?? today, DbType.Date);
            foreach (var qp in s.QueryParams ?? Array.Empty<QueryParamDef>()) p.Add("@qp_" + qp.Name, null, DbType_(qp.Type));
        }
        else if (dateKey is not null && f is not null && u is not null)
        {
            p.Add("@df", f.Value.ToDateTime(TimeOnly.MinValue)); p.Add("@dt", u.Value.ToDateTime(TimeOnly.MinValue));
            where.Add($"CAST(src.[{dateKey}] AS date) BETWEEN @df AND @dt");
        }
        var sql = $"SELECT DISTINCT TOP 500 CAST(src.[{col.Key}] AS nvarchar(200)) AS v FROM ({s.Sql}) src WHERE {string.Join(" AND ", where)} ORDER BY v";
        try { return await c.QueryAsync<string>(sql, p, commandTimeout: 30); }
        catch (SqlException ex) when (ex.Number == -2) { return Array.Empty<string>(); }
    }

    /// <summary>Pick-list values for a question of a report being run.</summary>
    public async Task<IEnumerable<string>> RunValuesAsync(string? code, string? key, string? q, DateOnly? from, DateOnly? to, Caller who)
    {
        await using var c = await _db.OpenAsync();
        var (_, d, src) = await RunnableAsync(c, code, who);
        if (!d.Params.Any(x => x.Key == key)) throw Invalid("key", "This report does not ask about that column");
        return await DistinctAsync(c, src.Source, key, q, from, to, d.DateKey == "$dates" ? null : d.DateKey, who.FacilityId, _off);
    }

    /// <summary>Pick-list values while designing (filters and preview).</summary>
    public async Task<IEnumerable<string>> DesignValuesAsync(ValuesInput input, Caller who)
    {
        await using var c = await _db.OpenAsync();
        var src = await ResolveAsync(c, input.Source ?? "");
        if (!CanRead(src.Source, src.FormRoles, who, design: true)) throw new Forbidden("Your role cannot read this data.");
        return await DistinctAsync(c, src.Source, input.Key, input.Q, input.From, input.To, null, who.FacilityId, _off);
    }
}
