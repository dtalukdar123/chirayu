using System.Text;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Scm;

/// <summary>
/// Finds items by name, generic, code, old code or manufacturer, fast on a big item master (lakhs of items).
/// It only looks up item ids, best matches first: exact code or old code, then names that start with the text,
/// (an exact code or old code match is the only result), then generics that start with it, then manufacturers, then names or generics that contain it anywhere.
/// The "contains" step reads scm.Item.SearchKey (upper case, binary collation, own index; change 056),
/// and runs only when the earlier steps found fewer than asked for. Callers then load details for these ids only.
/// </summary>
public static class ItemFinder
{
    /// <param name="where">Extra conditions on alias i (fixed SQL written in code, never user text); null for none.</param>
    /// <param name="groupId">Only this item group and the groups under it.</param>
    public static async Task<List<int>> FindAsync(SqlConnection c, string? term, int limit, string? where = null, object? args = null, int? groupId = null)
    {
        var t = (term ?? "").Trim();
        if (t.Length > 60) t = t[..60];
        limit = Math.Clamp(limit, 1, 5000);
        var p = new DynamicParameters(args);
        p.Add("t", t);
        p.Add("limit", limit);
        p.Add("groupId", groupId);
        var esc = t.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");
        p.Add("start", esc + "%");
        p.Add("any", "%" + esc.ToUpperInvariant() + "%");

        var f = new StringBuilder("1 = 1");
        if (!string.IsNullOrWhiteSpace(where)) f.Append(" AND (").Append(where).Append(')');
        if (groupId is not null) f.Append(" AND i.ItemGroupId IN (SELECT GroupId FROM @grp)");
        var w = f.ToString();

        var sql = new StringBuilder(@"SET NOCOUNT ON;
DECLARE @grp TABLE (GroupId int PRIMARY KEY);
DECLARE @hit TABLE (ItemId int PRIMARY KEY, Rk int NOT NULL, Name nvarchar(200) NOT NULL);
IF @groupId IS NOT NULL
    INSERT @grp SELECT g1.GroupId FROM scm.ItemGroup g1 LEFT JOIN scm.ItemGroup g2 ON g2.GroupId = g1.ParentId
        LEFT JOIN scm.ItemGroup g3 ON g3.GroupId = g2.ParentId LEFT JOIN scm.ItemGroup g4 ON g4.GroupId = g3.ParentId
     WHERE @groupId IN (g1.GroupId, g2.GroupId, g3.GroupId, g4.GroupId);
");
        if (t.Length == 0)
            sql.Append($"INSERT @hit SELECT TOP (@limit) i.ItemId, 0, i.Name FROM scm.Item i WHERE {w} ORDER BY i.Name;\n");
        else
            sql.Append($@"
INSERT @hit SELECT TOP (@limit) i.ItemId, 0, i.Name FROM scm.Item i WHERE (i.Code = @t OR i.ManualCode = @t) AND {w};
IF NOT EXISTS (SELECT 1 FROM @hit WHERE Rk = 0) AND (SELECT COUNT(*) FROM @hit) < @limit
    INSERT @hit SELECT TOP (@limit) i.ItemId, 1, i.Name FROM scm.Item i
     WHERE i.Name LIKE @start AND {w} AND NOT EXISTS (SELECT 1 FROM @hit h WHERE h.ItemId = i.ItemId) ORDER BY i.Name;
IF NOT EXISTS (SELECT 1 FROM @hit WHERE Rk = 0) AND (SELECT COUNT(*) FROM @hit) < @limit
    INSERT @hit SELECT TOP (@limit) i.ItemId, 2, i.Name FROM scm.Item i
     WHERE i.GenericName LIKE @start AND {w} AND NOT EXISTS (SELECT 1 FROM @hit h WHERE h.ItemId = i.ItemId) ORDER BY i.GenericName, i.Name;
IF NOT EXISTS (SELECT 1 FROM @hit WHERE Rk = 0) AND (SELECT COUNT(*) FROM @hit) < @limit
    INSERT @hit SELECT TOP (@limit) i.ItemId, 3, i.Name FROM scm.Item i
     WHERE i.ManufacturerId IN (SELECT m.ManufacturerId FROM scm.Manufacturer m WHERE m.Name LIKE @start) AND {w}
       AND NOT EXISTS (SELECT 1 FROM @hit h WHERE h.ItemId = i.ItemId) ORDER BY i.Name;
IF NOT EXISTS (SELECT 1 FROM @hit WHERE Rk = 0) AND (SELECT COUNT(*) FROM @hit) < @limit
    INSERT @hit SELECT TOP (@limit) i.ItemId, 4, i.Name FROM scm.Item i
     WHERE i.SearchKey LIKE @any AND {w} AND NOT EXISTS (SELECT 1 FROM @hit h WHERE h.ItemId = i.ItemId);
");
        sql.Append("SELECT TOP (@limit) ItemId FROM @hit ORDER BY Rk, Name;");
        return (await c.QueryAsync<int>(sql.ToString(), p)).ToList();
    }
}
