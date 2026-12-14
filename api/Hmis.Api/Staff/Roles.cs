using System.Data;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Staff;

/// <summary>
/// Roles and permissions (Masters and Access › Access › Roles and permissions).
/// Permissions are fixed in code (Auth/Security.cs and sec.Permission); roles are made here and get any set of them.
/// The Administrator role always has every permission and cannot be changed or switched off.
/// A change takes effect when the user next signs in.
/// </summary>
public sealed partial class StaffService
{
    private const string RoleSql = @"
        SELECT r.RoleId AS Id, r.Code, r.Name, r.Description, r.IsSystem, r.IsActive AS Active, dl.MaxPercent AS DiscountLimit,
               (SELECT COUNT(*) FROM sec.UserRole ur JOIN sec.AppUser u ON u.UserId = ur.UserId WHERE ur.RoleId = r.RoleId AND u.IsActive = 1) AS UserCount,
               r.CreatedAt, r.CreatedBy, r.UpdatedAt, r.UpdatedBy
          FROM sec.Role r
          LEFT JOIN bill.DiscountLimit dl ON dl.RoleId = r.RoleId";

    [GeneratedRegex("[^A-Z0-9]+")] private static partial Regex NotCodeRx();

    public async Task<IEnumerable<PermissionDto>> PermissionsAsync()
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<PermissionDto>(
            @"SELECT p.PermissionCode AS Code, p.ModuleCode AS Module, p.Name, p.SortOrder, p.ScreenCode, s.Name AS ScreenName,
                     p.Level, ISNULL(s.SortOrder, 999) AS ScreenSort
                FROM sec.Permission p
                LEFT JOIN sec.Screen s ON s.ScreenCode = p.ScreenCode
               ORDER BY p.ModuleCode, ISNULL(s.SortOrder, 999), p.ScreenCode, p.SortOrder, p.PermissionCode");
    }

    /// <summary>All roles with their permissions. Inactive roles only when asked for.</summary>
    public async Task<List<RoleDto>> RolesAsync(bool includeInactive = false)
    {
        await using var c = await _db.OpenAsync();
        var list = (await c.QueryAsync<RoleDto>(RoleSql + (includeInactive ? "" : " WHERE r.IsActive = 1") + " ORDER BY r.Name")).ToList();
        var grants = await c.QueryAsync<RolePermRow>("SELECT RoleId, PermissionCode FROM sec.RolePermission");
        var byRole = grants.GroupBy(g => g.RoleId).ToDictionary(g => g.Key, g => g.Select(x => x.PermissionCode).OrderBy(x => x).ToArray());
        foreach (var r in list) r.Permissions = byRole.TryGetValue(r.Id, out var p) ? p : Array.Empty<string>();
        try
        {
            var set = (await c.QueryAsync<int>("SELECT RoleId FROM sec.Role WHERE ScreensSet = 1")).ToHashSet();
            var rows = (await c.QueryAsync<RoleScreenRow>(await HasLevels(c, null) ? "SELECT RoleId, ScreenKey, Levels FROM sec.RoleScreen" : "SELECT RoleId, ScreenKey FROM sec.RoleScreen")).ToList();
            var scr = rows.GroupBy(g => g.RoleId).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var r in list)
            {
                r.ScreensSet = set.Contains(r.Id);
                var mine = scr.TryGetValue(r.Id, out var x) ? x : new List<RoleScreenRow>();
                r.Screens = mine.Select(s => s.ScreenKey).ToArray();
                r.Access = mine.ToDictionary(s => s.ScreenKey, s => s.Levels);
            }
            if (await HasRolePayerTypes(c, null))
            {
                var pts = (await c.QueryAsync<(int RoleId, string Code)>("SELECT RoleId, PayerTypeCode FROM sec.RolePayerType")).ToLookup(x => x.RoleId, x => x.Code);
                foreach (var r in list) r.PayerTypes = pts[r.Id].OrderBy(x => x).ToArray();
            }
        }
        catch (SqlException) { /* change 053 not run yet: every role keeps the permission-based menu */ }
        return list;
    }

    public async Task<RoleDto> RoleAsync(int id)
    {
        await using var c = await _db.OpenAsync();
        return await LoadRole(c, null, id);
    }

    private static async Task<RoleDto> LoadRole(SqlConnection c, IDbTransaction? tx, int id)
    {
        var r = await c.QuerySingleOrDefaultAsync<RoleDto>(RoleSql + " WHERE r.RoleId = @id", new { id }, tx) ?? throw new NotFound("Role not found");
        r.Permissions = (await c.QueryAsync<string>("SELECT PermissionCode FROM sec.RolePermission WHERE RoleId = @id ORDER BY PermissionCode", new { id }, tx)).ToArray();
        r.Users = (await c.QueryAsync<RoleUserDto>(@"SELECT u.UserId AS Id, u.Username, u.DisplayName, u.IsActive AS Active
              FROM sec.UserRole ur JOIN sec.AppUser u ON u.UserId = ur.UserId WHERE ur.RoleId = @id ORDER BY u.IsActive DESC, u.DisplayName", new { id }, tx)).ToArray();
        if (await HasRoleScreens(c, tx))
        {
            r.ScreensSet = await c.ExecuteScalarAsync<bool>("SELECT ScreensSet FROM sec.Role WHERE RoleId = @id", new { id }, tx);
            var rows = (await c.QueryAsync<RoleScreenRow>((await HasLevels(c, tx) ? "SELECT RoleId, ScreenKey, Levels" : "SELECT RoleId, ScreenKey") +
                " FROM sec.RoleScreen WHERE RoleId = @id ORDER BY ScreenKey", new { id }, tx)).ToList();
            r.Screens = rows.Select(s => s.ScreenKey).ToArray();
            r.Access = rows.ToDictionary(s => s.ScreenKey, s => s.Levels);
            if (await HasRolePayerTypes(c, tx))
                r.PayerTypes = (await c.QueryAsync<string>("SELECT PayerTypeCode FROM sec.RolePayerType WHERE RoleId = @id ORDER BY PayerTypeCode", new { id }, tx)).ToArray();
        }
        return r;
    }

    /// <summary>True once change 058 (sec.RolePayerType) has been run.</summary>
    internal static async Task<bool> HasRolePayerTypes(IDbConnection c, IDbTransaction? tx) =>
        await c.ExecuteScalarAsync<int>("SELECT CASE WHEN OBJECT_ID('sec.RolePayerType') IS NOT NULL THEN 1 ELSE 0 END", transaction: tx) == 1;

    /// <summary>
    /// The payer types this login may choose at registration, or null for every type: the Administrator role,
    /// or any active role with no payer types set, allows all; otherwise the types any of its active roles allows.
    /// </summary>
    public static async Task<HashSet<string>?> AllowedPayerTypesAsync(IDbConnection c, string username)
    {
        if (!await HasRolePayerTypes(c, null)) return null;
        var rows = (await c.QueryAsync<(string Code, string? Pt)>(@"SELECT r.Code, rp.PayerTypeCode FROM sec.AppUser u
                JOIN sec.UserRole ur ON ur.UserId = u.UserId JOIN sec.Role r ON r.RoleId = ur.RoleId AND r.IsActive = 1
                LEFT JOIN sec.RolePayerType rp ON rp.RoleId = r.RoleId WHERE u.Username = @username", new { username })).ToList();
        if (rows.Count == 0) return new HashSet<string>();
        if (rows.Any(x => x.Code == "ADMIN" || x.Pt is null)) return null;
        return rows.Select(x => x.Pt!).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>True once change 057 (sec.RoleScreen.Levels) has been run.</summary>
    internal static async Task<bool> HasLevels(IDbConnection c, IDbTransaction? tx) =>
        await c.ExecuteScalarAsync<int>("SELECT CASE WHEN COL_LENGTH('sec.RoleScreen','Levels') IS NOT NULL THEN 1 ELSE 0 END", transaction: tx) == 1;

    /// <summary>"cmv" -> "VCM": only V, C and M, each once, in that order; null when none.</summary>
    internal static string? NormLevels(string? s)
    {
        var u = (s ?? "").ToUpperInvariant();
        var o = string.Concat("VCM".Where(ch => u.Contains(ch)));
        return o.Length == 0 ? null : o;
    }

    /// <summary>True once change 053 (sec.RoleScreen) has been run.</summary>
    internal static async Task<bool> HasRoleScreens(IDbConnection c, IDbTransaction? tx = null) =>
        await c.ExecuteScalarAsync<int>("SELECT CASE WHEN OBJECT_ID('sec.RoleScreen') IS NOT NULL AND COL_LENGTH('sec.Role','ScreensSet') IS NOT NULL THEN 1 ELSE 0 END", transaction: tx) == 1;

    private static object RoleSnapshot(RoleDto r) => new { r.Name, r.Description, r.Active, r.DiscountLimit, Permissions = string.Join(", ", r.Permissions),
        PayerTypes = r.PayerTypes.Length == 0 ? "all" : string.Join(", ", r.PayerTypes),
        Screens = r.ScreensSet ? string.Join(", ", r.Screens.Select(k => r.Access.TryGetValue(k, out var l) && l is not null ? k + " [" + l + "]" : k)) : null };

    public async Task<RoleDto> SaveRoleAsync(int? id, RoleEdit b, string by)
    {
        var name = Clean(b.Name, 100);
        var description = Clean(b.Description, 300);
        var active = b.Active ?? true;
        var perms = (b.Permissions ?? Array.Empty<string>()).Select(p => (p ?? "").Trim().ToLowerInvariant()).Where(p => p.Length > 0).Distinct().OrderBy(p => p).ToArray();
        var errors = new Dictionary<string, string[]>();
        if (name is null) errors["name"] = new[] { "Enter the role name" };
        if (b.DiscountLimit is { } dl && (dl < 0 || dl > 100)) errors["discountLimit"] = new[] { "The discount limit is a % from 0 to 100" };
        if (errors.Count > 0) throw new ValidationFailed(errors);
        var limit = b.DiscountLimit is { } d ? Math.Round(d, 2) : (decimal?)null;

        await using var c = await _db.OpenAsync();
        var known = (await c.QueryAsync<string>("SELECT PermissionCode FROM sec.Permission")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknown = perms.FirstOrDefault(p => !known.Contains(p));
        if (unknown is not null) throw Invalid("permissions", $"The permission '{unknown}' is not in the list any more. Reload the screen.");

        await using var tx = await c.BeginTransactionAsync();
        RoleDto? old = id is null ? null : await LoadRole(c, tx, id.Value);
        if (old is not null && old.Code == "ADMIN")
            throw new OpdConflict("The Administrator role always has every permission. It cannot be changed or switched off.");

        var clash = await c.ExecuteScalarAsync<string?>("SELECT TOP (1) Code FROM sec.Role WHERE Name = @name AND (@id IS NULL OR RoleId <> @id)", new { name, id }, tx);
        if (clash is not null) throw Invalid("name", $"Another role is already called '{name}'");

        if (old is not null && old.Active && !active && old.UserCount > 0)
            throw new OpdConflict($"{old.UserCount} active login(s) hold this role. Take the role off them in Users first, then switch it off.");

        if (old is null)
        {
            // The code is made from the name: "Lab technician" -> LAB_TECHNICIAN (LAB_TECHNICIAN_2 if taken).
            var stem = NotCodeRx().Replace(name!.ToUpperInvariant(), "_").Trim('_');
            if (stem.Length == 0) stem = "ROLE";
            if (stem.Length > 26) stem = stem[..26].TrimEnd('_');
            var taken = (await c.QueryAsync<string>("SELECT Code FROM sec.Role WHERE Code LIKE @p", new { p = stem + "%" }, tx)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var code = stem;
            for (var n = 2; taken.Contains(code); n++) code = stem + "_" + n;
            id = await c.ExecuteScalarAsync<int>(@"INSERT sec.Role (Code, Name, Description, IsSystem, IsActive, CreatedBy)
                OUTPUT INSERTED.RoleId VALUES (@code, @name, @description, 0, @active, @by)", new { code, name, description, active, by }, tx);
        }
        else
        {
            await c.ExecuteAsync(@"UPDATE sec.Role SET Name = @name, Description = @description, IsActive = @active, UpdatedAt = sysutcdatetime(), UpdatedBy = @by
                WHERE RoleId = @id", new { id, name, description, active, by }, tx);
        }

        await c.ExecuteAsync("DELETE sec.RolePermission WHERE RoleId = @id AND PermissionCode NOT IN @perms", new { id, perms = perms.Length == 0 ? new[] { "" } : perms }, tx);
        foreach (var p in perms)
            await c.ExecuteAsync(@"IF NOT EXISTS (SELECT 1 FROM sec.RolePermission WHERE RoleId = @id AND PermissionCode = @p)
                INSERT sec.RolePermission (RoleId, PermissionCode) VALUES (@id, @p)", new { id, p }, tx);

        if (b.PayerTypes is not null)
        {
            if (!await HasRolePayerTypes(c, tx))
                throw new OpdConflict("The database is missing change 058. Restart the API so it applies database\\058_role_payer_types.sql, then save again.");
            var want = b.PayerTypes.Select(x => (x ?? "").Trim().ToUpperInvariant()).Where(x => x.Length is > 0 and <= 10).Distinct().ToArray();
            var types = (await c.QueryAsync<string>("SELECT Code FROM core.PayerType", transaction: tx)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var bad = want.Where(x => !types.Contains(x)).ToArray();
            if (bad.Length > 0) throw Invalid("payerTypes", "This payer type is not in the list any more: " + string.Join(", ", bad) + ". Reload the screen.");
            await c.ExecuteAsync("DELETE sec.RolePayerType WHERE RoleId = @id", new { id }, tx);
            foreach (var code in want)
                await c.ExecuteAsync("INSERT sec.RolePayerType (RoleId, PayerTypeCode) VALUES (@id, @code)", new { id, code }, tx);
        }
        if (b.Access is not null || b.Screens is not null)
        {
            if (!await HasRoleScreens(c, tx))
                throw new OpdConflict("The database is missing change 053. Run database\\053_role_screens.sql on CHIRAYU (or restart the API so it applies it), then save again.");
            // With levels (change 057): each screen with what the role may do on it; a screen with nothing ticked is left out.
            var access = b.Access is not null
                ? b.Access.Select(a => (Key: (a.Key ?? "").Trim(), Levels: NormLevels(a.Levels))).Where(a => a.Key.Length is > 0 and <= 200 && a.Levels is not null)
                    .GroupBy(a => a.Key, StringComparer.Ordinal).Select(g => (g.Key, Levels: NormLevels(string.Concat(g.Select(x => x.Levels))))).ToList()
                : b.Screens!.Select(x => (x ?? "").Trim()).Where(x => x.Length is > 0 and <= 200).Distinct(StringComparer.Ordinal).Select(k => (Key: k, Levels: (string?)null)).ToList();
            var levels = await HasLevels(c, tx);
            if (b.Access is not null && !levels)
                throw new OpdConflict("The database is missing change 057. Restart the API so it applies database\\057_access_grid.sql, then save again.");
            await c.ExecuteAsync("DELETE sec.RoleScreen WHERE RoleId = @id", new { id }, tx);
            foreach (var a in access)
                await c.ExecuteAsync(levels ? "INSERT sec.RoleScreen (RoleId, ScreenKey, Levels) VALUES (@id, @k, @l)" : "INSERT sec.RoleScreen (RoleId, ScreenKey) VALUES (@id, @k)",
                    new { id, k = a.Key, l = a.Levels }, tx);
            await c.ExecuteAsync("UPDATE sec.Role SET ScreensSet = 1 WHERE RoleId = @id", new { id }, tx);
        }

        if (limit is null) await c.ExecuteAsync("DELETE bill.DiscountLimit WHERE RoleId = @id", new { id }, tx);
        else await c.ExecuteAsync(@"UPDATE bill.DiscountLimit SET MaxPercent = @limit WHERE RoleId = @id;
            IF @@ROWCOUNT = 0 INSERT bill.DiscountLimit (RoleId, MaxPercent) VALUES (@id, @limit)", new { id, limit }, tx);

        var saved = await LoadRole(c, tx, id!.Value);
        await Audit(c, tx, "Role", saved.Code, old is null ? "C" : "U", old is null ? null : RoleSnapshot(old), RoleSnapshot(saved), by);
        await tx.CommitAsync();
        return saved;
    }

    /// <summary>Deletes a role made here. Built-in roles and roles that any login holds (active or not) cannot be deleted.</summary>
    public async Task DeleteRoleAsync(int id, string by)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var r = await LoadRole(c, tx, id);
        if (r.IsSystem) throw new OpdConflict("Built-in roles cannot be deleted. Switch the role off instead.");
        if (r.Users!.Length > 0) throw new OpdConflict($"{r.Users.Length} login(s) hold this role. Take it off them in Users first, or switch the role off.");
        await c.ExecuteAsync("DELETE bill.DiscountLimit WHERE RoleId = @id; DELETE sec.RolePermission WHERE RoleId = @id; IF OBJECT_ID('sec.RoleScreen') IS NOT NULL DELETE sec.RoleScreen WHERE RoleId = @id; DELETE sec.Role WHERE RoleId = @id", new { id }, tx);
        await Audit(c, tx, "Role", r.Code, "D", RoleSnapshot(r), null, by);
        await tx.CommitAsync();
    }
}

internal sealed class RoleScreenRow
{
    public int RoleId { get; set; }
    public string ScreenKey { get; set; } = "";
    public string? Levels { get; set; }
}
