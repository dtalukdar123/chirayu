using System.Data;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;
using static Hmis.Api.Framework.ReportSources;

namespace Hmis.Api.Framework;

/// <summary>
/// SQL queries for reports (change 031). IT writes one SELECT (CTEs allowed) that may use @FromDate, @ToDate, @FacilityId
/// and its own @parameters. It is stored in the database as an inline table function rpt.[Q0001](...), so SQL Server itself
/// guarantees it can only read: a function body cannot insert, update, delete or run procedures. On top of that the text is
/// checked here (one statement, no data-changing or server words, no access to the user and password tables).
/// A query becomes a data source ("sql:Q0001") for the report designer: columns, filters, groups, pivot all work on it.
/// Writing queries needs fx.reports.sql; people run the reports built on them by each report's roles.
/// </summary>
public sealed partial class ReportService
{
    private const int MaxQueryParams = 10;
    private static readonly string[] BuiltInParams = { "FacilityId", "FromDate", "ToDate" };
    private static readonly string[] QueryTypes = { "text", "number", "date" };

    [GeneratedRegex(@"\b(INSERT|UPDATE|DELETE|MERGE|DROP|ALTER|CREATE|TRUNCATE|EXEC|EXECUTE|GRANT|REVOKE|DENY|BACKUP|RESTORE|SHUTDOWN|KILL|DBCC|OPENROWSET|OPENQUERY|OPENDATASOURCE|OPENXML|BULK|WAITFOR|RECONFIGURE|INTO|GO|DECLARE|SET|USE|PRINT|RAISERROR|THROW|BEGIN|COMMIT|ROLLBACK|SAVE|TRAN|TRANSACTION)\b", RegexOptions.IgnoreCase)]
    private static partial Regex BlockedWordRx();
    [GeneratedRegex(@"\b(XP_|SP_)\w*", RegexOptions.IgnoreCase)] private static partial Regex ProcRx();
    [GeneratedRegex(@"\b(SEC|SYS|MASTER|MSDB|TEMPDB|MODEL)\s*\.", RegexOptions.IgnoreCase)] private static partial Regex BlockedSchemaRx();
    [GeneratedRegex(@"(?<![@\w])@([A-Za-z_][A-Za-z0-9_]{0,39})\b")] private static partial Regex ParamRx();
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_ ]{0,59}$")] private static partial Regex QueryColRx();
    [GeneratedRegex(@"^[A-Z_]{1,30}$")] private static partial Regex LookupRx();

    /// <summary>
    /// The SQL with comments removed, string literals and [bracketed] names blanked, for checking.
    /// Returns the text to scan (strings and brackets blanked) and the text to look for schema names in (only brackets removed).
    /// </summary>
    private static (string Scan, string Names) Strip(string sql)
    {
        var scan = new StringBuilder(sql.Length); var names = new StringBuilder(sql.Length);
        for (var i = 0; i < sql.Length; i++)
        {
            var ch = sql[i];
            if (ch == '-' && i + 1 < sql.Length && sql[i + 1] == '-') { while (i < sql.Length && sql[i] != '\n') i++; scan.Append('\n'); names.Append('\n'); continue; }
            if (ch == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                var depth = 1; i += 2;
                while (i < sql.Length && depth > 0)
                {
                    if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*') { depth++; i += 2; }
                    else if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/') { depth--; i += 2; }
                    else i++;
                }
                if (depth > 0) throw Invalid("sql", "A /* comment */ is not closed");
                i--; scan.Append(' '); names.Append(' '); continue;
            }
            if (ch == '\'')
            {
                i++;
                while (i < sql.Length && !(sql[i] == '\'' && !(i + 1 < sql.Length && sql[i + 1] == '\''))) i += sql[i] == '\'' ? 2 : 1;
                if (i >= sql.Length) throw Invalid("sql", "A 'text' value is not closed");
                scan.Append("''"); names.Append("''"); continue;
            }
            if (ch is '[' or '"')
            {
                var close = ch == '[' ? ']' : '"'; var j = i + 1; var inner = new StringBuilder();
                while (j < sql.Length && sql[j] != close) inner.Append(sql[j++]);
                if (j >= sql.Length) throw Invalid("sql", $"A {ch}name{close} is not closed");
                scan.Append('x'); names.Append(inner.ToString().Replace(" ", "_")); i = j; continue;
            }
            scan.Append(ch); names.Append(ch);
        }
        return (scan.ToString(), names.ToString());
    }

    /// <summary>Checks the text and returns the body to store, plus the @parameters it uses and whether it takes the date range.</summary>
    private static (string Body, List<string> Params, bool UsesDates) CheckSql(string? sql)
    {
        var body = (sql ?? "").Replace("\r\n", "\n").Trim();
        while (body.EndsWith(';')) body = body[..^1].TrimEnd();
        if (body.Length == 0) throw Invalid("sql", "Write the query");
        if (body.Length > 50_000) throw Invalid("sql", "The query is too long (50,000 characters at most)");
        var (scan, names) = Strip(body);
        var t = scan.TrimStart().TrimStart('(').TrimStart();
        if (!Regex.IsMatch(t, @"^(SELECT|WITH)\b", RegexOptions.IgnoreCase)) throw Invalid("sql", "The query must start with SELECT (or WITH for a common table expression)");
        if (scan.Contains(';')) throw Invalid("sql", "One query only: remove the semicolon (;) inside it");
        var bad = BlockedWordRx().Match(scan);
        if (bad.Success) throw Invalid("sql", $"Only reading data is allowed: remove “{bad.Value.ToUpperInvariant()}”");
        var proc = ProcRx().Match(scan);
        if (proc.Success) throw Invalid("sql", $"System procedures are not allowed: remove “{proc.Value}”");
        var schema = BlockedSchemaRx().Match(names);
        if (schema.Success) throw Invalid("sql", $"The {schema.Groups[1].Value.ToLowerInvariant()} schema cannot be read from a report (users, passwords and server settings live there)");
        var used = ParamRx().Matches(scan).Select(m => m.Groups[1].Value).ToList();
        var own = used.Where(n => !BuiltInParams.Contains(n, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (own.Count > MaxQueryParams) throw Invalid("sql", $"At most {MaxQueryParams} @parameters of your own (besides @FromDate, @ToDate and @FacilityId)");
        var dates = used.Any(n => n.Equals("FromDate", StringComparison.OrdinalIgnoreCase) || n.Equals("ToDate", StringComparison.OrdinalIgnoreCase));
        return (body, own, dates);
    }

    private static string SqlType(string type) => type switch { "number" => "decimal(18,4)", "date" => "date", _ => "nvarchar(200)" };

    private static string FunctionDdl(string name, string body, IReadOnlyList<QueryParamDef> ps) =>
        // The header is one line, so SQL Server's line numbers are the query's line numbers + 1.
        $"CREATE OR ALTER FUNCTION rpt.[{name}] (@FacilityId int, @FromDate date, @ToDate date{string.Concat(ps.Select(p => $", @{p.Name} {SqlType(p.Type)}"))}) RETURNS TABLE AS RETURN\n{body}";

    private static string Call(string name, IReadOnlyList<QueryParamDef> ps) =>
        $"SELECT * FROM rpt.[{name}](@fac, @dfrom, @dto{string.Concat(ps.Select(p => ", @qp_" + p.Name))})";

    /// <summary>Makes the parameter list from the names found in the SQL and what the designer said about each.</summary>
    private static List<QueryParamDef> MergeParams(IEnumerable<string> found, List<QueryParamDef>? given)
    {
        var e = new Dictionary<string, string[]>();
        var list = found.Select(n =>
        {
            var g = given?.FirstOrDefault(x => string.Equals(x.Name.TrimStart('@'), n, StringComparison.OrdinalIgnoreCase));
            var type = g?.Type is { } t && QueryTypes.Contains(t) ? t : "text";
            var pick = Clean(g?.Pick, 40);
            if (pick is not null && pick is not ("doctor" or "department" or "payer") && !(pick.StartsWith("lookup:") && LookupRx().IsMatch(pick[7..]))) pick = null;
            return new QueryParamDef { Name = n, Label = Clean(g?.Label, 60) ?? Humanise(n), Type = type, Pick = type == "text" ? pick : null, Required = g?.Required == true ? true : null };
        }).ToList();
        return list;
    }

    private static string Humanise(string key)
    {
        var s = Regex.Replace(key.Replace('_', ' ').Trim(), "(?<=[a-z0-9])(?=[A-Z])", " ");
        s = Regex.Replace(s, @"\s+", " ");
        return s.Length == 0 ? key : char.ToUpperInvariant(s[0]) + s[1..].ToLowerInvariant();
    }

    private static string ColType(string sqlType) => sqlType switch
    {
        "date" => "date",
        "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset" => "datetime",
        "money" or "smallmoney" => "money",
        "int" or "bigint" or "smallint" or "tinyint" or "decimal" or "numeric" or "float" or "real" => "number",
        _ => "text"
    };

    /// <summary>The function's columns, with the designer's labels, types and pick lists.</summary>
    private static async Task<List<QueryColDef>> ReadColumns(SqlConnection c, IDbTransaction tx, string name, List<QueryColDef>? given)
    {
        var rows = await c.QueryAsync<(string Name, string Type)>(@"
            SELECT c.name, t.name FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
             WHERE c.object_id = OBJECT_ID(@obj) ORDER BY c.column_id", new { obj = $"rpt.[{name}]" }, tx);
        var cols = new List<QueryColDef>();
        foreach (var (n, t) in rows)
        {
            if (!QueryColRx().IsMatch(n)) throw Invalid("sql", $"Rename the column “{n}” (AS name): letters, digits, spaces and _ only, starting with a letter");
            var natural = ColType(t);
            var g = given?.FirstOrDefault(x => x.Key == n);
            var type = g?.Type switch
            {
                "money" or "number" when natural is "number" or "money" => g.Type,
                "date" when natural is "datetime" => "date",
                _ => natural
            };
            var pick = Clean(g?.Pick, 40);
            if (pick is not null && pick is not ("doctor" or "department" or "payer") && !(pick.StartsWith("lookup:") && LookupRx().IsMatch(pick[7..]))) pick = null;
            cols.Add(new QueryColDef { Key = n, Label = Clean(g?.Label, 80) ?? Humanise(n), Type = type, Pick = type == "text" ? pick : null });
        }
        if (cols.Count == 0) throw Invalid("sql", "The query returns no columns");
        if (cols.Count > 100) throw Invalid("sql", "The query returns more than 100 columns");
        return cols;
    }

    private static ValidationFailed SqlError(SqlException ex) =>
        Invalid("sql", $"SQL Server: {ex.Message.Split('\n')[0]}{(ex.LineNumber > 1 ? $" (line {ex.LineNumber - 1})" : "")}");

    private static Source MakeSource(string code, string name, string? desc, List<QueryParamDef> ps, List<QueryColDef> cols, bool usesDates) =>
        new("sql:" + code, "SQL: " + name, desc ?? $"SQL query {code}.", Array.Empty<string>(),
            usesDates ? "$dates" : cols.FirstOrDefault(x => x.Type is "date" or "datetime")?.Key ?? "",
            Call(code, ps), cols.Select(x => new Col(x.Key, x.Label ?? x.Key, x.Type ?? "text", x.Pick)).ToList(),
            Facility: false, QueryParams: ps, UsesDates: usesDates, IsQuery: true);

    // ------------------------------------------------------------------ stored queries

    private sealed class QueryRow
    {
        public int Id { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string SqlText { get; set; } = "";
        public string ParamsJson { get; set; } = "[]";
        public string ColumnsJson { get; set; } = "[]";
        public bool UsesDates { get; set; }
        public bool Active { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }

    private const string QuerySql = @"SELECT QueryId AS Id, Code, Name, Description, SqlText, ParamsJson, ColumnsJson, UsesDates, IsActive AS Active,
        ISNULL(UpdatedAt, CreatedAt) AS UpdatedAt, ISNULL(UpdatedBy, CreatedBy) AS UpdatedBy FROM fx.ReportQuery";

    private static QueryDto ToDto(QueryRow r, int reports = 0) => new()
    {
        Id = r.Id, Code = r.Code, Name = r.Name, Description = r.Description, Sql = r.SqlText, UsesDates = r.UsesDates, Active = r.Active,
        UpdatedAt = r.UpdatedAt, UpdatedBy = r.UpdatedBy, Reports = reports,
        Params = JsonSerializer.Deserialize<List<QueryParamDef>>(r.ParamsJson, Json) ?? new(),
        Columns = JsonSerializer.Deserialize<List<QueryColDef>>(r.ColumnsJson, Json) ?? new()
    };

    /// <summary>A stored query as a data view. An inactive query is not a source any more.</summary>
    private async Task<Source> QuerySourceAsync(SqlConnection c, string code)
    {
        var r = await c.QuerySingleOrDefaultAsync<QueryRow>(QuerySql + " WHERE Code = @code", new { code });
        if (r is null || !r.Active) throw Invalid("source", $"SQL query {code} is not available");
        var q = ToDto(r);
        return MakeSource(q.Code, q.Name, q.Description, q.Params, q.Columns, q.UsesDates);
    }

    public async Task<IEnumerable<QueryDto>> QueriesAsync()
    {
        await using var c = await _db.OpenAsync();
        var rows = await c.QueryAsync<QueryRow>(QuerySql + " ORDER BY Name");
        var uses = (await c.QueryAsync<(string Src, int N)>(@"SELECT JSON_VALUE(Definition, '$.source') AS Src, COUNT(*) AS N FROM fx.Report
                     WHERE JSON_VALUE(Definition, '$.source') LIKE 'sql:%' GROUP BY JSON_VALUE(Definition, '$.source')")).ToDictionary(x => x.Src, x => x.N);
        return rows.Select(r => ToDto(r, uses.TryGetValue("sql:" + r.Code, out var n) ? n : 0));
    }

    public async Task<QueryDto> QueryAsync(int id)
    {
        await using var c = await _db.OpenAsync();
        var r = await c.QuerySingleOrDefaultAsync<QueryRow>(QuerySql + " WHERE QueryId = @id", new { id }) ?? throw new NotFound("Query not found");
        var n = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM fx.Report WHERE JSON_VALUE(Definition, '$.source') = @src", new { src = "sql:" + r.Code });
        return ToDto(r, n);
    }

    /// <summary>Tries a query without saving it: the function is made inside a transaction that is always rolled back.</summary>
    public async Task<QueryTestResult> TestQueryAsync(QueryTest input, Caller who)
    {
        var sw = Stopwatch.StartNew();
        var (body, found, usesDates) = CheckSql(input.Sql);
        var ps = MergeParams(found, input.Params);
        var name = "T" + Guid.NewGuid().ToString("N")[..12];
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        try
        {
            try { await c.ExecuteAsync(FunctionDdl(name, body, ps), transaction: tx, commandTimeout: 30); }
            catch (SqlException ex) { throw SqlError(ex); }
            var cols = await ReadColumns(c, tx, name, input.Columns);
            var src = MakeSource(name, "Test", null, ps, cols, usesDates);
            var p = new DynamicParameters();
            p.Add("@fac", who.FacilityId);
            var f = input.From ?? input.To ?? Today; var t = input.To ?? input.From ?? Today;
            p.Add("@dfrom", f.ToDateTime(TimeOnly.MinValue), DbType.Date); p.Add("@dto", t.ToDateTime(TimeOnly.MinValue), DbType.Date);
            foreach (var qp in ps)
            {
                var v = input.Values is not null && input.Values.TryGetValue(qp.Name, out var a) ? Strings(a).FirstOrDefault(x => x.Trim().Length > 0) : null;
                p.Add("@qp_" + qp.Name, v is null ? null : TypedValue(qp.Type, v, qp.Label ?? qp.Name), DbType_(qp.Type));
            }
            List<object?[]> rows;
            try
            {
                rows = (await c.QueryAsync($"SELECT TOP 201 * FROM ({src.Sql}) src", p, tx, commandTimeout: 60))
                    .Select(r => { var d = (IDictionary<string, object?>)r; return cols.Select(x => Normalise(d[x.Key])).ToArray(); }).ToList();
            }
            catch (SqlException ex) when (ex.Number == -2) { throw new OpdConflict("The query took more than a minute. Narrow it (dates, WHERE) before saving."); }
            catch (SqlException ex) { throw SqlError(ex); }
            var truncated = rows.Count > 200;
            if (truncated) rows.RemoveAt(200);
            var result = new ReportResult(cols.Select(x => new ResultCol(x.Key, x.Label ?? x.Key, x.Type ?? "text", null)).ToList(), rows, null, truncated, rows.Count, sw.ElapsedMilliseconds);
            return new QueryTestResult(ps, cols, usesDates, result);
        }
        finally { await tx.RollbackAsync(); }
    }

    public async Task<QueryDto> SaveQueryAsync(int? id, QuerySave body, Caller who)
    {
        var name = Clean(body.Name, 100);
        if (name is null || name.Length < 3) throw Invalid("name", "Enter the query name (3 characters or more)");
        var (sqlBody, found, usesDates) = CheckSql(body.Sql);
        var ps = MergeParams(found, body.Params);
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM fx.ReportQuery WHERE Name = @name AND QueryId <> @id", new { name, id = id ?? 0 }) > 0)
            throw new OpdConflict("A query with this name already exists");
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        try
        {
            string code;
            if (id is null)
            {
                var p = new DynamicParameters();
                p.Add("@Kind", "QUERY"); p.Add("@Period", "-"); p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
                await c.ExecuteAsync("fx.usp_NextNumber", p, tx, commandType: CommandType.StoredProcedure);
                code = "Q" + p.Get<int>("@Number").ToString("D4");
            }
            else code = await c.ExecuteScalarAsync<string?>("SELECT Code FROM fx.ReportQuery WITH (UPDLOCK) WHERE QueryId = @id", new { id }, tx) ?? throw new NotFound("Query not found");

            try { await c.ExecuteAsync(FunctionDdl(code, sqlBody, ps), transaction: tx, commandTimeout: 30); }
            catch (SqlException ex) { throw SqlError(ex); }
            var cols = await ReadColumns(c, tx, code, body.Columns);

            // Reports already built on this query must still find their columns.
            if (id is not null)
            {
                var keys = cols.Select(x => x.Key).ToHashSet();
                var reports = await c.QueryAsync<(string Code, string Name, string Definition)>(
                    "SELECT Code, Name, Definition FROM fx.Report WHERE JSON_VALUE(Definition, '$.source') = @src", new { src = "sql:" + code }, tx);
                foreach (var r in reports)
                {
                    var d = ParseDef(r.Definition);
                    var used = d.Columns.Select(x => x.Key).Concat(d.Filters.Select(x => x.Key)).Concat(d.Params.Select(x => x.Key)).Concat((d.Groups ?? new()).Select(x => x.Key))
                        .Concat(d.Pivot is null ? Array.Empty<string>() : d.Pivot.Rows.Select(x => x.Key).Append(d.Pivot.Column.Key).Concat(d.Pivot.Values.Select(x => x.Key).Where(k => k != "*")));
                    var missing = used.Where(k => !keys.Contains(k)).Distinct().ToList();
                    if (missing.Count > 0) throw Invalid("sql", $"Report {r.Code} ({r.Name}) uses the column {string.Join(", ", missing)}, which the query no longer returns. Keep the column or change that report first.");
                }
            }

            var args = new
            {
                id, code, name, desc = Clean(body.Description, 300), sqlBody, pj = JsonSerializer.Serialize(ps, Json), cj = JsonSerializer.Serialize(cols, Json),
                usesDates, active = body.Active ?? true, by = who.Username
            };
            if (id is null)
                id = await c.ExecuteScalarAsync<int>(@"INSERT fx.ReportQuery (Code, Name, Description, SqlText, ParamsJson, ColumnsJson, UsesDates, IsActive, CreatedBy)
                    OUTPUT INSERTED.QueryId VALUES (@code, @name, @desc, @sqlBody, @pj, @cj, @usesDates, @active, @by)", args, tx);
            else
                await c.ExecuteAsync(@"UPDATE fx.ReportQuery SET Name = @name, Description = @desc, SqlText = @sqlBody, ParamsJson = @pj, ColumnsJson = @cj,
                    UsesDates = @usesDates, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE QueryId = @id", args, tx);
            await c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, NewValues, ChangedBy) VALUES ('FxReportQuery', @code, @action, @json, @by)",
                new { code, action = body is not null && args.id is null ? "C" : "U", json = JsonSerializer.Serialize(new { name, sql = sqlBody, @params = ps, columns = cols }, Json), by = who.Username }, tx);
            await tx.CommitAsync();
        }
        catch { await tx.RollbackAsync(); throw; }
        return await QueryAsync(id!.Value);
    }
}
