using System.Text.Json;
using Dapper;
using Hmis.Api.Auth;
using Hmis.Api.Data;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Change history ("Tracking") for master records.
///   GET /api/audit/history?entity=Service&key=LAB0001
/// Each entity needs the permission that edits it; ADMIN sees all. Newest first, at most 200 entries.
/// </summary>
public static class AuditEndpoints
{
    private static readonly Dictionary<string, string> EntityPermission = new(StringComparer.Ordinal)
    {
        ["Service"] = Permissions.MastersBilling,
        ["ServiceType"] = Permissions.MastersBilling,
        ["Tariff"] = Permissions.MastersBilling,
        ["Payer"] = Permissions.MastersBilling,
        ["Department"] = Permissions.MastersFacilities,
        ["Employee"] = Permissions.MastersEmployees,
        ["Doctor"] = Permissions.OpdMasters,
        ["AppUser"] = Permissions.AdminUsers,
        ["FxForm"] = Permissions.FxFormsDesign,
        ["FxReport"] = Permissions.FxReportsDesign
    };

    public sealed record HistoryEntry(DateTime At, string By, string Action, string? Reason, JsonElement? OldValues, JsonElement? NewValues);

    private sealed class Row
    {
        public DateTime ChangedAt { get; set; }
        public string ChangedBy { get; set; } = "";
        public string Action { get; set; } = "";
        public string? Reason { get; set; }
        public string? OldValues { get; set; }
        public string? NewValues { get; set; }
    }

    private static JsonElement? Parse(string? json) => json is null ? null : JsonSerializer.Deserialize<JsonElement>(json);

    public static void MapAuditEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/audit/history", async (string? entity, string? key, Db db, HttpContext http) =>
        {
            if (entity is null || !EntityPermission.TryGetValue(entity, out var perm))
                return Results.Problem(title: "History is not kept for this kind of record.", statusCode: 400);
            if (!http.User.HasClaim("role", "ADMIN") && !http.User.HasClaim("perm", perm))
                return Results.Problem(title: "Your role does not allow this. Ask IT to add the permission to your role.", statusCode: 403);
            var k = (key ?? "").Trim();
            if (k.Length is 0 or > 50) return Results.Problem(title: "Say which record.", statusCode: 400);
            await using var c = await db.OpenAsync();
            var rows = await c.QueryAsync<Row>(@"
                SELECT TOP (200) ChangedAt, ChangedBy, Action, Reason, OldValues, NewValues
                  FROM audit.ChangeLog WHERE EntityName = @entity AND EntityKey = @k
                 ORDER BY ChangedAt DESC, ChangeLogId DESC", new { entity, k });
            return Results.Ok(rows.Select(r => new HistoryEntry(
                DateTime.SpecifyKind(r.ChangedAt, DateTimeKind.Utc), r.ChangedBy, r.Action, r.Reason, Parse(r.OldValues), Parse(r.NewValues))));
        }).RequireAuthorization();
    }
}
