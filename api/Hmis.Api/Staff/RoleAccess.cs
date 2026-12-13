using System.Data;
using Dapper;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Staff;

/// <summary>
/// Access to forms, reports, dashboards and data lists, shown on each role (Roles and permissions).
/// The lists live on the items themselves, so the item designers and this screen always agree:
///   form:      EntryRoles = Create (add records), ViewRoles = View, ModifyRoles = Modify (change or cancel).
///              A View or Modify list that is not set (NULL) is the same as the Create list.
///   report, dashboard, data list: Roles = View.
/// Create and Modify also grant View. An empty list means every signed-in user, so a list that is open to everyone
/// cannot be limited here; set its roles in its designer first, and a list cannot be emptied here either.
/// </summary>
public sealed partial class StaffService
{
    private static readonly string[] ItemKinds = { "form", "report", "dashboard", "datalist" };
    private static readonly string[] LevelNames = { "View", "Modify", "Create" };

    private sealed class AccessItemRow
    {
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public bool Active { get; set; }
        public string? Roles { get; set; }
        public string? ViewRoles { get; set; }
        public string? ModifyRoles { get; set; }
        public string? Module { get; set; }
    }

    private sealed class AccessRoleRow
    {
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public bool Active { get; set; }
    }

    public sealed class ItemAccessDto
    {
        public string Kind { get; set; } = "";
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public bool Active { get; set; }
        /// <summary>Which levels this kind has: forms View, Modify and Create; the others View only.</summary>
        public string[] Levels { get; set; } = Array.Empty<string>();
        /// <summary>The menu module it belongs to: a report's or dashboard's module, or the module whose menu opens the form; null = none.</summary>
        public string? Module { get; set; }
        public string[] View { get; set; } = Array.Empty<string>();
        public string[] Modify { get; set; } = Array.Empty<string>();
        public string[] Create { get; set; } = Array.Empty<string>();
    }

    private static string KindLabel(string kind) => kind switch
    {
        "form" => "form", "report" => "report", "dashboard" => "dashboard", _ => "data list",
    };

    private static string AuditEntity(string kind) => kind switch
    {
        "form" => "FxForm", "report" => "FxReport", "dashboard" => "FxDashboard", _ => "FxDataList",
    };

    /// <summary>The SELECT for one kind of item. The same columns for every kind, so one row type reads them all.</summary>
    private static string ItemSelect(string kind, string where, bool locked = false)
    {
        var table = kind switch { "form" => "fx.Form", "report" => "fx.Report", "dashboard" => "fx.Dashboard", _ => "fx.DataList" };
        var cols = kind == "form"
            ? "Code, Name, IsActive AS Active, EntryRoles AS Roles, ViewRoles, ModifyRoles"
            : "Code, Name, IsActive AS Active, Roles, CAST(NULL AS varchar(400)) AS ViewRoles, CAST(NULL AS varchar(400)) AS ModifyRoles";
        if (!locked)
            cols += kind switch
            {
                "form" => ", (SELECT TOP (1) mi.ModuleCode FROM fx.MenuItem mi WHERE mi.FormId = fx.Form.FormId AND mi.IsActive = 1 ORDER BY mi.SortOrder) AS Module",
                "report" or "dashboard" => ", ModuleCode AS Module",
                _ => ", CAST(NULL AS varchar(30)) AS Module",
            };
        return $"SELECT {cols} FROM {table}{(locked ? " WITH (UPDLOCK)" : "")}{where}";
    }

    private static List<string> SplitCodes(string? s) =>
        (s ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToUpperInvariant()).Distinct().ToList();

    private static string JoinCodes(IEnumerable<string> codes) => string.Join(",", codes.Distinct());

    /// <summary>The lists an item holds now. For a form that has no View or Modify list yet, that level is its Create list.</summary>
    private static (List<string> View, List<string> Modify, List<string> Create) Lists(string kind, AccessItemRow r) =>
        kind == "form"
            ? (SplitCodes(r.ViewRoles ?? r.Roles), SplitCodes(r.ModifyRoles ?? r.Roles), SplitCodes(r.Roles))
            : (SplitCodes(r.Roles), new List<string>(), new List<string>());

    public async Task<List<ItemAccessDto>> ItemAccessAsync()
    {
        await using var c = await _db.OpenAsync();
        var result = new List<ItemAccessDto>();
        foreach (var kind in ItemKinds)
        {
            var rows = await c.QueryAsync<AccessItemRow>(ItemSelect(kind, " ORDER BY Name"));
            foreach (var r in rows)
            {
                var (view, modify, create) = Lists(kind, r);
                result.Add(new ItemAccessDto
                {
                    Kind = kind, Code = r.Code, Name = r.Name, Active = r.Active, Module = r.Module,
                    Levels = kind == "form" ? LevelNames : new[] { "View" },
                    View = view.ToArray(), Modify = modify.ToArray(), Create = create.ToArray(),
                });
            }
        }
        return result;
    }

    public async Task SaveItemAccessAsync(int roleId, ItemAccessSave body, string by)
    {
        var changes = body.Changes ?? Array.Empty<ItemAccessChange>();
        if (changes.Length == 0) return;
        foreach (var ch in changes)
        {
            var kind = (ch.Kind ?? "").Trim().ToLowerInvariant();
            var level = (ch.Level ?? "").Trim();
            if (!ItemKinds.Contains(kind)) throw Invalid("kind", $"Unknown kind '{ch.Kind}'");
            if (string.IsNullOrWhiteSpace(ch.Code)) throw Invalid("code", "Name the form, report, dashboard or data list");
            if (!LevelNames.Contains(level, StringComparer.OrdinalIgnoreCase)) throw Invalid("level", $"Unknown level '{ch.Level}'");
            if (kind != "form" && !level.Equals("View", StringComparison.OrdinalIgnoreCase))
                throw Invalid("level", "Reports, dashboards and data lists only have View");
        }

        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var role = await c.QuerySingleOrDefaultAsync<AccessRoleRow>(
            "SELECT Code, Name, IsActive AS Active FROM sec.Role WHERE RoleId = @roleId", new { roleId }, tx) ?? throw new NotFound("Role not found");
        if (role.Code == "ADMIN")
            throw new OpdConflict("The Administrator role always has access to every form, report and dashboard. It cannot be changed here.");
        if (!role.Active && changes.Any(x => x.Granted))
            throw Invalid("roles", $"The role '{role.Name}' is inactive. Make it active first.");

        var rc = role.Code.ToUpperInvariant();
        foreach (var g in changes.GroupBy(x => (Kind: x.Kind!.Trim().ToLowerInvariant(), Code: x.Code!.Trim().ToUpperInvariant())))
        {
            var (kind, code) = g.Key;
            var row = await c.QuerySingleOrDefaultAsync<AccessItemRow>(ItemSelect(kind, " WHERE Code = @code", locked: true), new { code }, tx)
                ?? throw Invalid("code", $"The {KindLabel(kind)} '{code}' does not exist");
            var (view, modify, create) = Lists(kind, row);
            var before = (View: JoinCodes(view), Modify: JoinCodes(modify), Create: JoinCodes(create));

            foreach (var ch in g)
            {
                var level = ch.Level!.Trim().ToLowerInvariant();
                if (ch.Granted)
                {
                    // Create and Modify both imply View.
                    AddCode(view, rc);
                    if (level == "create") AddCode(create, rc);
                    if (level == "modify") AddCode(modify, rc);
                }
                else if (level == "view")
                {
                    view.Remove(rc); create.Remove(rc); modify.Remove(rc);
                }
                else if (level == "create") create.Remove(rc);
                else modify.Remove(rc);
            }

            // A list that is open to everyone may not be limited here, and a list may not be emptied here (empty = open).
            CheckLevel(row.Name, "View", before.View, view);
            CheckLevel(row.Name, "Modify", before.Modify, modify);
            CheckLevel(row.Name, "Create", before.Create, create);

            var after = (View: JoinCodes(view), Modify: JoinCodes(modify), Create: JoinCodes(create));
            if (kind == "form")
                await c.ExecuteAsync(@"UPDATE fx.Form SET EntryRoles = @create, ViewRoles = @view, ModifyRoles = @modify,
                    UpdatedAt = sysutcdatetime(), UpdatedBy = @by WHERE Code = @code",
                    new { code, create = after.Create, view = after.View, modify = after.Modify, by }, tx);
            else
                await c.ExecuteAsync($"UPDATE {(kind == "report" ? "fx.Report" : kind == "dashboard" ? "fx.Dashboard" : "fx.DataList")} SET Roles = @view WHERE Code = @code",
                    new { code, view = after.View }, tx);

            await Audit(c, tx, AuditEntity(kind), code, "U",
                new { view = before.View, modify = before.Modify, create = before.Create },
                new { view = after.View, modify = after.Modify, create = after.Create, changedBy = "role access", roleCode = rc, by }, by);
        }
        await tx.CommitAsync();
    }

    private static void AddCode(List<string> list, string code)
    {
        if (!list.Contains(code)) list.Add(code);
    }

    private static void CheckLevel(string itemName, string level, string before, List<string> after)
    {
        var afterText = JoinCodes(after);
        if (afterText == before) return;
        if (before.Length == 0)
            throw Invalid("access", $"'{itemName}' is open to every signed-in user at {level}. Limiting it here would cut off everyone else. Set its roles in its designer first.");
        if (after.Count == 0)
            throw Invalid("access", $"'{itemName}' would be open to every signed-in user at {level} if this role is taken off. Keep another role on it.");
    }
}

/// <summary>One tick changed on a role: which item, which level, and on or off.</summary>
public sealed record ItemAccessChange(string? Kind, string? Code, string? Level, bool Granted);

/// <summary>The ticks changed on a role, sent with the role save.</summary>
public sealed record ItemAccessSave(ItemAccessChange[]? Changes);
