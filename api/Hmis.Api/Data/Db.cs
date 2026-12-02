using Dapper;
using Hmis.Api.Auth;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Data;

/// <summary>Opens SQL Server connections and holds one-off start-up tasks.</summary>
public sealed class Db
{
    private readonly string _cs;
    private readonly string _csReadOnly;

    public Db(IConfiguration cfg)
    {
        _cs = cfg.GetConnectionString("Hmis")!;
        // Optional read-only login for Studio data lists (see database/012_data_lists.sql). Falls back to the main login.
        var ro = cfg.GetConnectionString("HmisReadOnly");
        _csReadOnly = string.IsNullOrWhiteSpace(ro) ? _cs : ro;
    }

    public async Task<SqlConnection> OpenAsync(CancellationToken ct = default)
    {
        var c = new SqlConnection(_cs);
        await c.OpenAsync(ct);
        return c;
    }

    /// <summary>Connection for queries written in Studio (data lists): the read-only login when configured.</summary>
    public async Task<SqlConnection> OpenReadOnlyAsync(CancellationToken ct = default)
    {
        var c = new SqlConnection(_csReadOnly);
        await c.OpenAsync(ct);
        return c;
    }

    /// <summary>
    /// Sets the seeded 'admin' user's password from configuration when it has none yet.
    /// Does nothing once a password exists, so the setting can be removed after first start.
    /// </summary>
    public async Task EnsureAdminPasswordAsync(string? password, PasswordHasher hasher, ILogger log)
    {
        try
        {
            await using var c = await OpenAsync();
            var hasPassword = await c.ExecuteScalarAsync<int?>(
                "SELECT CASE WHEN PasswordHash IS NULL THEN 0 ELSE 1 END FROM sec.AppUser WHERE Username = 'admin'");
            if (hasPassword is null || hasPassword == 1) return;
            if (string.IsNullOrWhiteSpace(password))
            {
                log.LogWarning("The 'admin' user has no password. Set Bootstrap:AdminPassword (env Bootstrap__AdminPassword) and restart.");
                return;
            }
            var (hash, salt, iterations) = hasher.Hash(password);
            await c.ExecuteAsync(@"UPDATE sec.AppUser
                SET PasswordHash = @hash, PasswordSalt = @salt, PasswordIterations = @iterations,
                    MustChangePassword = 1, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = 'bootstrap'
                WHERE Username = 'admin' AND PasswordHash IS NULL", new { hash, salt, iterations });
            log.LogInformation("Initial password set for 'admin'. It must be changed at first sign-in.");
        }
        catch (SqlException ex)
        {
            log.LogError(ex, "Could not reach the HMIS database at start-up. Check ConnectionStrings:Hmis.");
        }
    }
}
