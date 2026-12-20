using Dapper;
using Hmis.Api.Data;

namespace Hmis.Api.Auth;

/// <summary>FacilityId: the unit / location chosen on the sign-in page (optional; else the user's last one).</summary>
public sealed record LoginRequest(string? Username, string? Password, int? FacilityId = null);
public sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);
/// <summary>Screens: menu screens ticked on the user's roles ("module/screen name"). MenuByPermissions: one of their roles has not had
/// its screens saved yet, so for that role a screen still shows when they have a permission it needs.</summary>
public sealed record SessionUser(string Username, string DisplayName, string[] Roles, string[] Permissions, int FacilityId, bool MustChangePassword,
    string[]? Screens = null, bool MenuByPermissions = true, Dictionary<string, string>? Levels = null);
public sealed record LoginResponse(string Token, SessionUser User);

public sealed class AuthService
{
    private readonly Db _db;
    private readonly PasswordHasher _hasher;
    private readonly TokenService _tokens;
    private readonly IConfiguration _cfg;

    public AuthService(Db db, PasswordHasher hasher, TokenService tokens, IConfiguration cfg)
    { _db = db; _hasher = hasher; _tokens = tokens; _cfg = cfg; }

    public sealed class UserRow
    {
        public int UserId { get; set; }
        public string Username { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public byte[]? PasswordHash { get; set; }
        public byte[]? PasswordSalt { get; set; }
        public int? PasswordIterations { get; set; }
        public bool MustChangePassword { get; set; }
        public int FailedLoginCount { get; set; }
        public DateTime? LockedUntil { get; set; }
        public int? DefaultFacilityId { get; set; }
        public bool IsActive { get; set; }
    }

    /// <summary>Returns the session on success, or an error message suitable for the user.</summary>
    public async Task<(LoginResponse? Ok, string? Error, int Status)> LoginAsync(LoginRequest req, string? ip, string? agent = null)
    {
        var username = (req.Username ?? "").Trim();
        if (username.Length == 0 || string.IsNullOrEmpty(req.Password)) return (null, "Enter your user name and password", 400);

        await using var c = await _db.OpenAsync();
        var u = await c.QuerySingleOrDefaultAsync<UserRow>(
            "SELECT UserId, Username, DisplayName, PasswordHash, PasswordSalt, PasswordIterations, MustChangePassword, FailedLoginCount, LockedUntil, DefaultFacilityId, IsActive FROM sec.AppUser WHERE Username = @username",
            new { username });

        int? fac = req.FacilityId is > 0 ? req.FacilityId : null;
        async Task Audit(bool ok, string? reason) =>
            await c.ExecuteAsync("INSERT sec.LoginAudit (Username, Succeeded, Reason, ClientIp, Event, FacilityId, UserAgent) VALUES (@username, @ok, @reason, @ip, 'SIGN_IN', @fac, @agent)",
                new { username = username.Length > 50 ? username[..50] : username, ok, reason, ip, fac, agent = Agent(agent) });

        if (u is null || u.PasswordHash is null || u.PasswordSalt is null || u.PasswordIterations is null)
        {
            await Audit(false, u is null ? "unknown user" : !u.IsActive ? "inactive" : "no password");
            return (null, "User name or password is wrong", 401);
        }
        if (u.LockedUntil is { } until && until > DateTime.UtcNow)
        {
            await Audit(false, "locked");
            var mins = Math.Max(1, (int)Math.Ceiling((until - DateTime.UtcNow).TotalMinutes));
            return (null, $"Too many wrong passwords. Try again in {mins} minute{(mins == 1 ? "" : "s")}, or ask IT to unlock the account.", 423);
        }
        if (!_hasher.Verify(req.Password!, u.PasswordHash, u.PasswordSalt, u.PasswordIterations.Value))
        {
            var max = _cfg.GetValue("Security:MaxFailedLogins", 5);
            var lockMins = _cfg.GetValue("Security:LockoutMinutes", 15);
            await c.ExecuteAsync(@"UPDATE sec.AppUser SET FailedLoginCount = FailedLoginCount + 1,
                    LockedUntil = CASE WHEN FailedLoginCount + 1 >= @max THEN DATEADD(MINUTE, @lockMins, SYSUTCDATETIME()) ELSE LockedUntil END
                WHERE UserId = @id", new { id = u.UserId, max, lockMins });
            await Audit(false, u.IsActive ? "wrong password" : "inactive, wrong password");
            return (null, "User name or password is wrong", 401);
        }
        // Only someone who knows the password is told the account is switched off (a stranger cannot learn which user names exist).
        if (!u.IsActive)
        {
            await Audit(false, "inactive");
            return (null, "Your account is switched off. Ask IT (the HMIS administrator) to switch it on.", 403);
        }

        // A location chosen on the sign-in page: only one the user is given (it becomes their default).
        if (req.FacilityId is { } want and > 0)
        {
            var ok = await c.ExecuteScalarAsync<bool>(@"SELECT CAST(COUNT(*) AS bit) FROM sec.UserFacility uf
                    JOIN core.Facility f ON f.FacilityId = uf.FacilityId AND f.IsActive = 1
                   WHERE uf.UserId = @id AND uf.FacilityId = @want", new { id = u.UserId, want });
            if (!ok)
            {
                await Audit(false, "location not given");
                var name = await c.ExecuteScalarAsync<string?>("SELECT Name FROM core.Facility WHERE FacilityId = @want", new { want });
                return (null, $"You are not given {name ?? "this location"}. Choose another location, or ask IT to add it to your account.", 403);
            }
            await c.ExecuteAsync("UPDATE sec.AppUser SET DefaultFacilityId = @want WHERE UserId = @id", new { id = u.UserId, want });
        }
        await c.ExecuteAsync("UPDATE sec.AppUser SET FailedLoginCount = 0, LockedUntil = NULL, LastLoginAt = SYSUTCDATETIME() WHERE UserId = @id", new { id = u.UserId });
        var session = await IssueAsync(c, u.UserId);
        fac = session.User.FacilityId;
        await Audit(true, null);
        return (session, null, 200);
    }

    private async Task<LoginResponse> IssueAsync(System.Data.IDbConnection c, int userId)
    {
        var u = await c.QuerySingleAsync<UserRow>("SELECT UserId, Username, DisplayName, MustChangePassword, DefaultFacilityId, IsActive FROM sec.AppUser WHERE UserId = @userId", new { userId });
        var roles = (await c.QueryAsync<string>(
            "SELECT r.Code FROM sec.UserRole ur JOIN sec.Role r ON r.RoleId = ur.RoleId WHERE ur.UserId = @userId AND r.IsActive = 1", new { userId })).ToArray();
        // An inactive role (Roles and permissions screen) gives nothing.
        var perms = (await c.QueryAsync<string>(@"SELECT DISTINCT rp.PermissionCode FROM sec.UserRole ur
                JOIN sec.Role r ON r.RoleId = ur.RoleId AND r.IsActive = 1
                JOIN sec.RolePermission rp ON rp.RoleId = ur.RoleId WHERE ur.UserId = @userId", new { userId })).ToArray();
        // The user's default unit if it is still given to them and active, else their first active unit.
        var facility = await c.ExecuteScalarAsync<int?>(@"SELECT TOP (1) uf.FacilityId FROM sec.UserFacility uf
                JOIN core.Facility f ON f.FacilityId = uf.FacilityId AND f.IsActive = 1
               WHERE uf.UserId = @userId ORDER BY CASE WHEN uf.FacilityId = @def THEN 0 ELSE 1 END, uf.FacilityId", new { userId, def = u.DefaultFacilityId })
            ?? u.DefaultFacilityId ?? 0;
        // Menu screens (change 053). Before that change is run every role keeps the permission-based menu.
        string[] screens = Array.Empty<string>();
        var byPerms = true;
        var levels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (await Staff.StaffService.HasRoleScreens(c))
        {
            // What the user may do on each screen: every level any of their roles gives (a screen saved before change 057 gives all three).
            var hasLevels = await Staff.StaffService.HasLevels(c, null);
            var rows = await c.QueryAsync<(string Key, string? Levels)>(@"SELECT rs.ScreenKey, " + (hasLevels ? "rs.Levels" : "CAST(NULL AS varchar(3))") + @" FROM sec.UserRole ur
                    JOIN sec.Role r ON r.RoleId = ur.RoleId AND r.IsActive = 1 AND r.ScreensSet = 1
                    JOIN sec.RoleScreen rs ON rs.RoleId = r.RoleId WHERE ur.UserId = @userId", new { userId });
            foreach (var (key, lv) in rows)
                levels[key] = Staff.StaffService.NormLevels((levels.TryGetValue(key, out var had) ? had : "") + (lv ?? "VCM"))!;
            screens = levels.Keys.ToArray();
            byPerms = await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM sec.UserRole ur JOIN sec.Role r ON r.RoleId = ur.RoleId AND r.IsActive = 1
                    WHERE ur.UserId = @userId AND r.ScreensSet = 0", new { userId }) > 0;
        }
        var token = _tokens.Issue(u.Username, u.DisplayName, facility, roles, perms, u.MustChangePassword);
        return new LoginResponse(token, new SessionUser(u.Username, u.DisplayName, roles, u.MustChangePassword ? Array.Empty<string>() : perms, facility, u.MustChangePassword,
            screens, byPerms, levels));
    }

    /// <summary>Re-issues the token for another unit the user is given; it also becomes the unit they land in next time.</summary>
    internal static string? Agent(string? a) => string.IsNullOrWhiteSpace(a) ? null : a.Length > 300 ? a[..300] : a;

    /// <summary>A sign-out, unit switch or password change in the user log (change 076).</summary>
    public async Task LogEventAsync(string username, string ev, int? facilityId, string? ip, string? agent, string? reason = null)
    {
        await using var c = await _db.OpenAsync();
        await c.ExecuteAsync("INSERT sec.LoginAudit (Username, Succeeded, Reason, ClientIp, Event, FacilityId, UserAgent) VALUES (@username, 1, @reason, @ip, @ev, @facilityId, @agent)",
            new { username, reason, ip, ev, facilityId, agent = Agent(agent) });
    }

    public async Task<(LoginResponse? Ok, string? Error, int Status)> SwitchUnitAsync(string username, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var userId = await c.ExecuteScalarAsync<int?>("SELECT UserId FROM sec.AppUser WHERE Username = @username AND IsActive = 1", new { username });
        if (userId is null) return (null, "Your account is not active", 401);
        var allowed = await c.ExecuteScalarAsync<bool>(@"SELECT CAST(COUNT(*) AS bit) FROM sec.UserFacility uf
                JOIN core.Facility f ON f.FacilityId = uf.FacilityId AND f.IsActive = 1
               WHERE uf.UserId = @userId AND uf.FacilityId = @facilityId", new { userId, facilityId });
        if (!allowed) return (null, "You are not given this unit. Ask IT to add it to your account.", 403);
        await c.ExecuteAsync("UPDATE sec.AppUser SET DefaultFacilityId = @facilityId WHERE UserId = @userId", new { facilityId, userId });
        return (await IssueAsync(c, userId.Value), null, 200);
    }

    public async Task<(LoginResponse? Ok, string? Error, int Status)> ChangePasswordAsync(string username, ChangePasswordRequest req)
    {
        if (string.IsNullOrEmpty(req.CurrentPassword) || string.IsNullOrEmpty(req.NewPassword)) return (null, "Enter the current and the new password", 400);
        var weak = PasswordHasher.Weakness(req.NewPassword, username);
        if (weak is not null) return (null, weak, 400);
        if (req.NewPassword == req.CurrentPassword) return (null, "The new password must be different from the current one", 400);

        await using var c = await _db.OpenAsync();
        var u = await c.QuerySingleOrDefaultAsync<UserRow>(
            "SELECT UserId, Username, DisplayName, PasswordHash, PasswordSalt, PasswordIterations, IsActive FROM sec.AppUser WHERE Username = @username", new { username });
        if (u is null || !u.IsActive || u.PasswordHash is null || u.PasswordSalt is null || u.PasswordIterations is null
            || !_hasher.Verify(req.CurrentPassword, u.PasswordHash, u.PasswordSalt, u.PasswordIterations.Value))
            return (null, "The current password is wrong", 400);

        var (hash, salt, iterations) = _hasher.Hash(req.NewPassword);
        await c.ExecuteAsync(@"UPDATE sec.AppUser SET PasswordHash = @hash, PasswordSalt = @salt, PasswordIterations = @iterations,
                MustChangePassword = 0, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @username WHERE UserId = @id",
            new { hash, salt, iterations, username, id = u.UserId });
        return (await IssueAsync(c, u.UserId), null, 200);
    }
}
