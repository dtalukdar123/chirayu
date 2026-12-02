using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Framework;

/// <summary>
/// Runs the numbered database scripts (database\NNN_*.sql) from the app itself, for hosts where install.ps1 and
/// sqlcmd cannot reach the database (e.g. MonsterASP.NET, where the database only accepts the website's own connection).
/// Switched on by the setting Database:ApplyScripts. Uses the same list as install.ps1 (dbo.HmisSchemaVersion), so the
/// two never run a script twice. Runs in the background after start-up, because the first set-up takes a few minutes and
/// the web server would stop an app that is slow to start; GET /api/health shows the progress.
/// A script stopped half-way (the app restarted) carries on from the part after the last one that finished.
/// </summary>
public sealed partial class DbScripts
{
    private readonly string _cs;
    private readonly string _folder;
    private readonly ILogger _log;

    public DbScripts(string connectionString, string folder, ILogger log)
    {
        _cs = connectionString; _folder = folder; _log = log;
    }

    /// <summary>What GET /api/health shows: waiting, running ..., up to date, or FAILED: ...</summary>
    public string Status { get; private set; } = "waiting to start";
    public bool Failed { get; private set; }

    [GeneratedRegex(@"^\d{3}_.+\.sql$", RegexOptions.IgnoreCase)]
    private static partial Regex Numbered();

    // A line holding only GO (sqlcmd's batch separator), optionally followed by a -- comment.
    [GeneratedRegex(@"^[ \t]*GO[ \t]*(?:--[^\r\n]*)?\r?$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex GoLine();

    /// <summary>The parts of a script between GO lines, without empty ones.</summary>
    public static List<string> Batches(string script) =>
        GoLine().Split(script).Where(b => !string.IsNullOrWhiteSpace(b)).ToList();

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            if (!Directory.Exists(_folder))
            {
                Status = $"no scripts folder ({_folder})";
                _log.LogWarning("Database:ApplyScripts is on but the folder {Folder} does not exist", _folder);
                return;
            }
            await using var c = new SqlConnection(_cs);
            await c.OpenAsync(ct);
            // One runner at a time (a second app process waits here). Released when the connection closes.
            await c.ExecuteAsync("EXEC sp_getapplock @Resource = N'HmisDbScripts', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = -1;",
                commandTimeout: 0);
            await c.ExecuteAsync(@"
IF OBJECT_ID('dbo.HmisSchemaVersion') IS NULL
    CREATE TABLE dbo.HmisSchemaVersion (ScriptName nvarchar(200) NOT NULL PRIMARY KEY, AppliedAt datetime2(0) NOT NULL DEFAULT (sysdatetime()), AppliedBy nvarchar(100) NOT NULL DEFAULT (suser_sname()));
IF OBJECT_ID('dbo.HmisScriptProgress') IS NULL
    CREATE TABLE dbo.HmisScriptProgress (ScriptName nvarchar(200) NOT NULL PRIMARY KEY, PartsDone int NOT NULL, UpdatedAt datetime2(0) NOT NULL DEFAULT (sysdatetime()));");

            var applied = (await c.QueryAsync<string>("SELECT ScriptName FROM dbo.HmisSchemaVersion")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var hasSchema = await c.ExecuteScalarAsync<int>("SELECT CASE WHEN OBJECT_ID('core.Facility') IS NULL THEN 0 ELSE 1 END") == 1;
            var todo = Directory.GetFiles(_folder, "*.sql")
                .Select(p => Path.GetFileName(p))
                .Where(n => Numbered().IsMatch(n) && !n.StartsWith("000_", StringComparison.Ordinal) && !applied.Contains(n))
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();

            for (var i = 0; i < todo.Count; i++)
            {
                var name = todo[i];
                var partsDone = await c.ExecuteScalarAsync<int?>("SELECT PartsDone FROM dbo.HmisScriptProgress WHERE ScriptName = @name", new { name });
                // 001/002 build the database from empty: on a database that already has it, they are only recorded (as install.ps1 does).
                if (hasSchema && partsDone is null && int.Parse(name[..3]) <= 2)
                {
                    await c.ExecuteAsync("INSERT dbo.HmisSchemaVersion (ScriptName) VALUES (@name)", new { name });
                    _log.LogInformation("Database script {Script}: marked as already applied", name);
                    continue;
                }
                var parts = Batches(await File.ReadAllTextAsync(Path.Combine(_folder, name), ct));
                for (var b = partsDone ?? 0; b < parts.Count; b++)
                {
                    Status = $"running {name} (script {i + 1} of {todo.Count}, part {b + 1} of {parts.Count})";
                    try
                    {
                        await using var cmd = new SqlCommand(parts[b], c) { CommandTimeout = 900 };
                        await cmd.ExecuteNonQueryAsync(ct);
                    }
                    catch (SqlException ex)
                    {
                        throw new InvalidOperationException($"Database script {name}, part {b + 1} of {parts.Count} failed: {ex.Message}", ex);
                    }
                    await c.ExecuteAsync(@"
UPDATE dbo.HmisScriptProgress SET PartsDone = @done, UpdatedAt = sysdatetime() WHERE ScriptName = @name;
IF @@ROWCOUNT = 0 INSERT dbo.HmisScriptProgress (ScriptName, PartsDone) VALUES (@name, @done);", new { name, done = b + 1 });
                }
                await c.ExecuteAsync(@"INSERT dbo.HmisSchemaVersion (ScriptName) VALUES (@name);
DELETE dbo.HmisScriptProgress WHERE ScriptName = @name;", new { name });
                _log.LogInformation("Database script {Script} applied", name);
                hasSchema = true;
            }
            Status = todo.Count == 0 ? "up to date" : $"up to date ({todo.Count} new scripts applied)";
        }
        catch (OperationCanceledException)
        {
            Status = "stopped (the app is shutting down); carries on at the next start";
        }
        catch (Exception ex)
        {
            Failed = true;
            Status = "FAILED: " + ex.Message;
            _log.LogError(ex, "Applying the database scripts failed");
        }
    }
}
