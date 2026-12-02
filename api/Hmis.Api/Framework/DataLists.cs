using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Framework;

// ---------------------------------------------------------------- models

public sealed record DataListSave(string? Name, string? Description, string? Query, string? ParentLabel, string[]? Roles, bool? Active);
public sealed record DataListTest(string? Query, string? Parent);

public sealed class DataListDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string? Query { get; set; }          // only for designers of data lists
    public string? ParentLabel { get; set; }
    public bool HasInfo { get; set; }
    public bool HasSort { get; set; }
    public string[] Roles { get; set; } = Array.Empty<string>();
    public bool Active { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

/// <summary>One choice from a data list.</summary>
public sealed class DataListItem
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Info { get; set; }
}

public sealed record DataListTestResult(string[] Columns, IReadOnlyList<Dictionary<string, string?>> Rows, string[] Notes);

// ---------------------------------------------------------------- query guard

/// <summary>
/// Checks a data list query before it is saved or run. Only a single SELECT that reads data is allowed:
/// no statements that change data or settings, no comments, no other databases, no logins or audit tables,
/// and only the parameters @facilityId, @parent and @today. Queries also run inside a transaction that is
/// always rolled back, with a time limit, and can use a read-only login (ConnectionStrings:HmisReadOnly).
/// </summary>
public static partial class SqlGuard
{
    public const int MaxLength = 8000;
    public static readonly string[] Parameters = { "facilityId", "parent", "today" };

    private static readonly string[] Forbidden =
    {
        "INSERT", "UPDATE", "DELETE", "MERGE", "DROP", "ALTER", "CREATE", "TRUNCATE", "EXEC", "EXECUTE", "GRANT", "REVOKE", "DENY",
        "INTO", "OPENROWSET", "OPENQUERY", "OPENDATASOURCE", "OPENXML", "BACKUP", "RESTORE", "DBCC", "WAITFOR", "SHUTDOWN", "KILL",
        "RECONFIGURE", "DECLARE", "SET", "USE", "GO", "BULK", "RAISERROR", "THROW", "BEGIN", "COMMIT", "ROLLBACK", "TRANSACTION",
        "CURSOR", "DEALLOCATE", "PRINT", "RETURN", "REVERT", "SETUSER"
    };

    [GeneratedRegex(@"^\s*SELECT\b", RegexOptions.IgnoreCase)] private static partial Regex StartsWithSelectRx();
    [GeneratedRegex(@"\b(xp|sp)_\w+", RegexOptions.IgnoreCase)] private static partial Regex ProcRx();
    [GeneratedRegex(@"@(@?)(\w*)")] private static partial Regex VariableRx();
    [GeneratedRegex(@"\b(sec|audit|sys|INFORMATION_SCHEMA)\s*\.", RegexOptions.IgnoreCase)] private static partial Regex SchemaRx();
    [GeneratedRegex(@"\w\s*\.\s*(\w+\s*)?\.")] private static partial Regex ThreePartRx();
    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]*")] private static partial Regex WordRx();

    /// <summary>The first problem with the query, or null when it may be used.</summary>
    public static string? Problem(string? query)
    {
        var sql = (query ?? "").Trim();
        if (sql.Length == 0) return "Enter the query";
        if (sql.Length > MaxLength) return $"The query is longer than {MaxLength} characters";
        if (sql.Contains("--") || sql.Contains("/*")) return "Remove the comments (-- and /* */). Use the description box for notes.";

        // Blank out string literals and turn quoted names into plain words, so the checks below only see SQL.
        var sb = new System.Text.StringBuilder(sql.Length);
        for (var i = 0; i < sql.Length; i++)
        {
            var ch = sql[i];
            if (ch == '\'')
            {
                var end = i + 1;
                for (; end < sql.Length; end++)
                {
                    if (sql[end] != '\'') continue;
                    if (end + 1 < sql.Length && sql[end + 1] == '\'') { end++; continue; }
                    break;
                }
                if (end >= sql.Length) return "A text value in quotes is not closed";
                sb.Append("''");
                i = end;
            }
            else if (ch == '[' || ch == '"')
            {
                var close = ch == '[' ? ']' : '"';
                var end = sql.IndexOf(close, i + 1);
                if (end < 0) return ch == '[' ? "A [name] is not closed" : "A \"name\" is not closed";
                var inner = sql.Substring(i + 1, end - i - 1);
                sb.Append(Regex.Replace(inner, @"[^\w]", "_"));
                i = end;
            }
            else sb.Append(ch);
        }
        var text = sb.ToString().Trim();
        if (text.EndsWith(';')) text = text[..^1].TrimEnd();

        if (!StartsWithSelectRx().IsMatch(text)) return "The query must start with SELECT";
        if (text.Contains(';')) return "Use one SELECT statement only (no ;)";
        foreach (Match w in WordRx().Matches(text))
        {
            var word = w.Value.ToUpperInvariant();
            if (Array.IndexOf(Forbidden, word) >= 0) return $"{word} is not allowed in a data list. The query may only read data with SELECT.";
        }
        if (ProcRx().IsMatch(text)) return "System procedures (sp_..., xp_...) cannot be used";
        if (SchemaRx().IsMatch(text)) return "Logins, passwords, the audit trail and system views cannot be read by a data list";
        if (ThreePartRx().IsMatch(text)) return "Read only from this database: use schema.table names, not database.schema.table";
        foreach (Match v in VariableRx().Matches(text))
        {
            if (v.Groups[1].Value.Length > 0) return "System values such as @@... cannot be used";
            var name = v.Groups[2].Value;
            if (!Parameters.Any(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase)))
                return $"@{name} is not available. Use @facilityId, @parent or @today.";
        }
        return null;
    }
}

// ---------------------------------------------------------------- service

/// <summary>
/// Studio data lists: named queries that fill drop-downs, buttons, tick lists and "Type and search" fields
/// on designed forms. Forms only name the list by code; the query itself never leaves the server.
/// </summary>
public sealed partial class DataListService
{
    public const int MaxItems = 1000;
    private const int TimeoutSeconds = 5;

    private readonly Db _db;
    private readonly int _utcOffsetMinutes;

    public DataListService(Db db, IConfiguration cfg)
    {
        _db = db;
        _utcOffsetMinutes = cfg.GetValue("Hospital:UtcOffsetMinutes", 330);
    }

    private DateTime Today => DateTime.UtcNow.AddMinutes(_utcOffsetMinutes).Date;

    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static ValidationFailed Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = new[] { message } });
    private static string[] SplitRoles(string? s) => (s ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static bool MayUse(string? allowed, IReadOnlyCollection<string> mine)
    {
        var r = SplitRoles(allowed);
        return r.Length == 0 || mine.Contains("ADMIN") || r.Any(mine.Contains);
    }
    private static string Like(string s) => "%" + s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[") + "%";

    private sealed class Row
    {
        public int Id { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string QueryText { get; set; } = "";
        public string? ParentLabel { get; set; }
        public bool HasInfo { get; set; }
        public bool HasSort { get; set; }
        public string? Roles { get; set; }
        public bool Active { get; set; }
        public DateTime CreatedAt { get; set; }
        public string CreatedBy { get; set; } = "";
        public DateTime? UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }

    private const string RowSql = @"SELECT DataListId AS Id, Code, Name, Description, QueryText, ParentLabel, HasInfo, HasSort, Roles, IsActive AS Active,
                                           CreatedAt, CreatedBy, UpdatedAt, UpdatedBy FROM fx.DataList";

    private static DataListDto ToDto(Row r, bool withQuery) => new()
    {
        Id = r.Id, Code = r.Code, Name = r.Name, Description = r.Description, Query = withQuery ? r.QueryText : null, ParentLabel = r.ParentLabel,
        HasInfo = r.HasInfo, HasSort = r.HasSort, Roles = SplitRoles(r.Roles), Active = r.Active,
        CreatedAt = r.CreatedAt, CreatedBy = r.CreatedBy, UpdatedAt = r.UpdatedAt, UpdatedBy = r.UpdatedBy
    };

    // ================================================================== designers

    public async Task<IEnumerable<DataListDto>> ListAsync(bool includeInactive)
    {
        await using var c = await _db.OpenAsync();
        var rows = await c.QueryAsync<Row>(RowSql + " WHERE @all = 1 OR IsActive = 1 ORDER BY Name", new { all = includeInactive });
        return rows.Select(r => ToDto(r, false));
    }

    public async Task<DataListDto> OneAsync(int id)
    {
        await using var c = await _db.OpenAsync();
        var r = await c.QuerySingleOrDefaultAsync<Row>(RowSql + " WHERE DataListId = @id", new { id }) ?? throw new NotFound("Data list not found");
        return ToDto(r, true);
    }

    /// <summary>Codes of the active data lists (used when a form is published).</summary>
    public async Task<HashSet<string>> ActiveCodesAsync(SqlConnection c, IDbTransaction? tx)
    {
        var codes = await c.QueryAsync<string>("SELECT Code FROM fx.DataList WHERE IsActive = 1", transaction: tx);
        return codes.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<DataListDto> SaveAsync(int? id, DataListSave body, string by)
    {
        var name = Clean(body.Name, 100);
        if (name is null || name.Length < 3) throw Invalid("name", "Enter the name (3 characters or more)");
        var description = Clean(body.Description, 300);
        var parentLabel = Clean(body.ParentLabel, 60);
        var query = (body.Query ?? "").Trim();
        if (query.EndsWith(';')) query = query[..^1].TrimEnd();
        var problem = SqlGuard.Problem(query);
        if (problem is not null) throw Invalid("query", problem);

        // Run it once to check the columns it returns.
        var shape = await ShapeAsync(query);
        var active = body.Active != false;

        await using var c = await _db.OpenAsync();
        var roles = await RolesText(c, body.Roles);
        await using var tx = await c.BeginTransactionAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM fx.DataList WHERE Name = @name AND (@id IS NULL OR DataListId <> @id)", new { name, id }, tx) > 0)
            throw new OpdConflict("A data list with this name already exists");
        if (id is null)
        {
            var p = new DynamicParameters();
            p.Add("@Kind", "DATALIST"); p.Add("@Period", "-");
            p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
            await c.ExecuteAsync("fx.usp_NextNumber", p, tx, commandType: CommandType.StoredProcedure);
            var code = "DL" + p.Get<int>("@Number").ToString("D4", CultureInfo.InvariantCulture);
            id = await c.ExecuteScalarAsync<int>(@"
                INSERT fx.DataList (Code, Name, Description, QueryText, ParentLabel, HasInfo, HasSort, Roles, IsActive, CreatedBy)
                OUTPUT INSERTED.DataListId VALUES (@code, @name, @description, @query, @parentLabel, @hasInfo, @hasSort, @roles, @active, @by)",
                new { code, name, description, query, parentLabel, hasInfo = shape.HasInfo, hasSort = shape.HasSort, roles, active, by }, tx);
            await Audit(c, tx, code, "C", new { name, parentLabel, roles, active, query }, by);
        }
        else
        {
            var code = await c.ExecuteScalarAsync<string?>("SELECT Code FROM fx.DataList WITH (UPDLOCK) WHERE DataListId = @id", new { id }, tx)
                       ?? throw new NotFound("Data list not found");
            await c.ExecuteAsync(@"
                UPDATE fx.DataList SET Name = @name, Description = @description, QueryText = @query, ParentLabel = @parentLabel,
                       HasInfo = @hasInfo, HasSort = @hasSort, Roles = @roles, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                 WHERE DataListId = @id",
                new { id, name, description, query, parentLabel, hasInfo = shape.HasInfo, hasSort = shape.HasSort, roles, active, by }, tx);
            await Audit(c, tx, code, "U", new { name, parentLabel, roles, active, query }, by);
        }
        await tx.CommitAsync();
        return await OneAsync(id.Value);
    }

    private static Task Audit(SqlConnection c, IDbTransaction tx, string code, string action, object values, string by) =>
        c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, NewValues, ChangedBy)
                         VALUES ('FxDataList', @code, @action, @json, @by)",
            new { code, action, by, json = JsonSerializer.Serialize(values) }, tx);

    private static async Task<string?> RolesText(SqlConnection c, string[]? roles)
    {
        var wanted = (roles ?? Array.Empty<string>()).Select(r => (r ?? "").Trim().ToUpperInvariant()).Where(r => r.Length > 0).Distinct().ToArray();
        if (wanted.Length == 0) return null;
        var known = (await c.QueryAsync<string>("SELECT Code FROM sec.Role WHERE Code IN @wanted", new { wanted })).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var bad = wanted.FirstOrDefault(r => !known.Contains(r));
        if (bad is not null) throw Invalid("roles", $"Role {bad} does not exist");
        var text = string.Join(",", wanted);
        if (text.Length > 400) throw Invalid("roles", "Too many roles");
        return text;
    }

    /// <summary>Runs a query the designer typed (not yet saved) and returns its columns and first rows.</summary>
    public async Task<DataListTestResult> TestAsync(DataListTest body, int facilityId)
    {
        var query = (body.Query ?? "").Trim();
        if (query.EndsWith(';')) query = query[..^1].TrimEnd();
        var problem = SqlGuard.Problem(query);
        if (problem is not null) throw Invalid("query", problem);
        var parent = Clean(body.Parent, 100);
        var columns = new List<string>();
        var rows = new List<Dictionary<string, string?>>();
        await RunReaderAsync($"SELECT TOP (20) * FROM (\n{query}\n) AS q", facilityId, parent, async reader =>
        {
            for (var i = 0; i < reader.FieldCount; i++) columns.Add(reader.GetName(i));
            while (await reader.ReadAsync())
            {
                var row = new Dictionary<string, string?>();
                for (var i = 0; i < reader.FieldCount; i++)
                    row[columns[i]] = reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture);
                rows.Add(row);
            }
        });
        var notes = new List<string>();
        if (!columns.Any(x => x.Equals("code", StringComparison.OrdinalIgnoreCase))) notes.Add("Add a column named code (for example: d.DoctorId AS code). It is what the form saves.");
        if (!columns.Any(x => x.Equals("name", StringComparison.OrdinalIgnoreCase))) notes.Add("Add a column named name (for example: d.FullName AS name). It is what users see.");
        if (rows.Count == 0) notes.Add(parent is null ? "The query ran but returned no rows." : "The query ran but returned no rows for this filter value.");
        return new DataListTestResult(columns.ToArray(), rows, notes.ToArray());
    }

    private sealed record Shape(bool HasInfo, bool HasSort);

    private async Task<Shape> ShapeAsync(string query)
    {
        var columns = new List<string>();
        await RunReaderAsync($"SELECT TOP (0) * FROM (\n{query}\n) AS q", 0, null, reader =>
        {
            for (var i = 0; i < reader.FieldCount; i++) columns.Add(reader.GetName(i));
            return Task.CompletedTask;
        });
        bool Has(string n) => columns.Any(x => x.Equals(n, StringComparison.OrdinalIgnoreCase));
        if (!Has("code")) throw Invalid("query", "The query must return a column named code (for example: d.DoctorId AS code)");
        if (!Has("name")) throw Invalid("query", "The query must return a column named name (for example: d.FullName AS name)");
        if (columns.Count(x => x.Equals("code", StringComparison.OrdinalIgnoreCase)) > 1 || columns.Count(x => x.Equals("name", StringComparison.OrdinalIgnoreCase)) > 1)
            throw Invalid("query", "The query returns code or name twice");
        return new Shape(Has("info"), Has("sort"));
    }

    /// <summary>Runs designer SQL in a transaction that is always rolled back, with a time limit. SQL errors come back as a message on the query box.</summary>
    private async Task RunReaderAsync(string sql, int facilityId, string? parent, Func<DbDataReader, Task> read)
    {
        try
        {
            await using var c = await _db.OpenReadOnlyAsync();
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            try
            {
                await using var cmd = new SqlCommand(sql, c, tx) { CommandTimeout = TimeoutSeconds };
                cmd.Parameters.Add(new SqlParameter("@facilityId", SqlDbType.Int) { Value = facilityId });
                cmd.Parameters.Add(new SqlParameter("@parent", SqlDbType.NVarChar, 100) { Value = (object?)parent ?? DBNull.Value });
                cmd.Parameters.Add(new SqlParameter("@today", SqlDbType.Date) { Value = Today });
                await using var reader = await cmd.ExecuteReaderAsync();
                await read(reader);
            }
            finally
            {
                try { await tx.RollbackAsync(); } catch (InvalidOperationException) { /* already ended by the server */ } catch (SqlException) { }
            }
        }
        catch (SqlException ex)
        {
            throw Invalid("query", Friendly(ex));
        }
    }

    private static string Friendly(SqlException ex)
    {
        var m = ex.Message;
        if (ex.Number == -2 || m.Contains("timeout", StringComparison.OrdinalIgnoreCase)) return $"The query took longer than {TimeoutSeconds} seconds. Narrow it down or ask IT to add an index.";
        if (m.Contains("ORDER BY clause is invalid", StringComparison.OrdinalIgnoreCase)) return "Remove ORDER BY. Choices are sorted by name, or by a column named sort if the query returns one.";
        if (m.Contains("No column name was specified", StringComparison.OrdinalIgnoreCase)) return "Every column needs a name: add AS code, AS name, AS info ... after each expression.";
        if (m.Contains("permission was denied", StringComparison.OrdinalIgnoreCase)) return "The read-only login may not read this table.";
        return "The query could not run: " + m;
    }

    // ================================================================== using a data list

    private async Task<Row> ActiveRowAsync(SqlConnection c, string? code, IReadOnlyCollection<string>? roles)
    {
        var row = await c.QuerySingleOrDefaultAsync<Row>(RowSql + " WHERE Code = @code", new { code = (code ?? "").Trim().ToUpperInvariant() });
        if (row is null || !row.Active) throw new NotFound($"The data list {code} is not available");
        if (roles is not null && !MayUse(row.Roles, roles)) throw new Forbidden("Your role cannot use this list.");
        return row;
    }

    private async Task<List<DataListItem>> RunAsync(Row row, int facilityId, string? parent, string? term, IReadOnlyCollection<string>? codes, int top)
    {
        var info = row.HasInfo ? "CAST(q.info AS nvarchar(300))" : "CAST(NULL AS nvarchar(300))";
        var sort = row.HasSort ? "q.sort, " : "";
        var sql = $@"SELECT TOP (@top) CAST(q.code AS nvarchar(100)) AS Code, CAST(q.name AS nvarchar(300)) AS Name, {info} AS Info
  FROM (
{row.QueryText}
  ) AS q
 WHERE (@like IS NULL OR CAST(q.name AS nvarchar(300)) LIKE @like ESCAPE '\' OR CAST(q.code AS nvarchar(100)) LIKE @like ESCAPE '\')
   AND (@codes IS NULL OR CAST(q.code AS nvarchar(100)) IN (SELECT [value] FROM OPENJSON(@codes)))
 ORDER BY {sort}CAST(q.name AS nvarchar(300))";
        try
        {
            await using var c = await _db.OpenReadOnlyAsync();
            await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            try
            {
                var rows = await c.QueryAsync<DataListItem>(new CommandDefinition(sql, new
                {
                    top, facilityId,
                    parent = new DbString { Value = parent, IsAnsi = false, Length = 100 },
                    today = Today,
                    like = term is null ? null : Like(term),
                    codes = codes is null ? null : JsonSerializer.Serialize(codes)
                }, tx, TimeoutSeconds));
                return rows.ToList();
            }
            finally
            {
                try { await tx.RollbackAsync(); } catch (InvalidOperationException) { } catch (SqlException) { }
            }
        }
        catch (SqlException)
        {
            throw new OpdConflict($"The list “{row.Name}” could not be loaded. Ask IT to check the data list {row.Code}.");
        }
    }

    /// <summary>
    /// Choices for a form field. q = what the user typed (search fields); codes = JSON array of codes to look up
    /// (to show the names of saved values); parent = the value of the field this one is filtered by.
    /// </summary>
    public async Task<IReadOnlyList<DataListItem>> ItemsAsync(string? code, int facilityId, IReadOnlyCollection<string> roles, string? q, string? parent, string? codes, int limit)
    {
        await using var c = await _db.OpenAsync();
        var row = await ActiveRowAsync(c, code, roles);
        string[]? wanted = null;
        if (!string.IsNullOrWhiteSpace(codes))
        {
            try { wanted = JsonSerializer.Deserialize<string[]>(codes); }
            catch (JsonException) { throw Invalid("codes", "codes must be a JSON list"); }
            wanted = (wanted ?? Array.Empty<string>()).Where(x => !string.IsNullOrEmpty(x)).Select(x => x.Length > 100 ? x[..100] : x).Distinct().Take(MaxItems).ToArray();
            if (wanted.Length == 0) return Array.Empty<DataListItem>();
        }
        var term = wanted is null ? Clean(q, 60) : null;
        return await RunAsync(row, facilityId, Clean(parent, 100), term, wanted, Math.Clamp(limit, 1, MaxItems));
    }

    /// <summary>Names for the codes saved in a record, checked against the list (with the parent filter when given).</summary>
    public async Task<Dictionary<string, string>> LookupAsync(SqlConnection c, string code, int facilityId, string? parent, IReadOnlyCollection<string> codes)
    {
        if (codes.Count == 0) return new Dictionary<string, string>();
        var row = await ActiveRowAsync(c, code, null);
        var items = await RunAsync(row, facilityId, parent, null, codes.Distinct().ToArray(), MaxItems);
        var d = new Dictionary<string, string>();
        foreach (var i in items) d.TryAdd(i.Code, i.Name);
        return d;
    }
}
