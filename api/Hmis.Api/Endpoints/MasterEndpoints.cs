using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Auth;
using Hmis.Api.Data;

namespace Hmis.Api.Endpoints;

public sealed record LookupItem(string Code, string Name);
public sealed record LookupRow(string Code, string Name, int Sort, bool Active);
public sealed record LookupEdit(string? Code, string? Name, int? Sort, bool? Active);

public static partial class MasterEndpoints
{
    [GeneratedRegex("^[A-Z0-9_]{1,20}$")]
    private static partial Regex CodePattern();

    public static void MapMasterEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").RequireAuthorization(Permissions.PatientView);

        // All active lists, keyed by type: { "GENDER": [ {code, name}, ... ], ... }
        api.MapGet("/lookups", async (Db db) =>
        {
            await using var c = await db.OpenAsync();
            var rows = await c.QueryAsync<(string TypeCode, string Code, string Name)>(
                "SELECT TypeCode, Code, Name FROM core.LookupValue WHERE IsActive = 1 ORDER BY TypeCode, SortOrder, Name");
            var result = rows.GroupBy(r => r.TypeCode)
                .ToDictionary(g => g.Key, g => g.Select(r => new LookupItem(r.Code, r.Name)).ToList());
            return Results.Ok(result);
        });

        // Reading a list: anyone who may see masters; changing it: masters.lookups (on each change below).
        var admin = app.MapGroup("/api/lookups").RequireAuthorization(Permissions.MastersRead);

        // One list including inactive choices, for the "Lists and codes" screen.
        admin.MapGet("/{type}", async (string type, Db db) =>
        {
            await using var c = await db.OpenAsync();
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupType WHERE TypeCode = @type", new { type }) == 0)
                return Results.Problem(title: "Unknown list", statusCode: 404);
            var rows = await c.QueryAsync<LookupRow>(
                "SELECT Code, Name, SortOrder AS Sort, IsActive AS Active FROM core.LookupValue WHERE TypeCode = @type ORDER BY SortOrder, Name", new { type });
            return Results.Ok(rows);
        });

        admin.MapPost("/{type}", async (string type, LookupEdit body, Db db, HttpContext http) =>
        {
            if (type == "PAYER_TYPE")
                return Results.Problem(title: "Payer types are set up in Masters > Billing > Payer types", statusCode: 409);
            var code = (body.Code ?? "").Trim().ToUpperInvariant();
            var name = (body.Name ?? "").Trim();
            var errors = new Dictionary<string, string[]>();
            if (code.Length > 0 && !CodePattern().IsMatch(code)) errors["code"] = new[] { "Use 1 to 20 letters, digits or _" };
            if (name.Length is 0 or > 100) errors["name"] = new[] { "Enter a name of up to 100 characters" };
            if (errors.Count > 0) return Results.ValidationProblem(errors);

            await using var c = await db.OpenAsync();
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupType WHERE TypeCode = @type", new { type }) == 0)
                return Results.Problem(title: "Unknown list", statusCode: 404);
            if (code.Length == 0)
            {
                // No code given: make one from the name, e.g. "MS (Plastic Surgery)" -> MS_PLASTIC_SURGERY, numbered if taken.
                var used = (await c.QueryAsync<string>("SELECT Code FROM core.LookupValue WHERE TypeCode = @type", new { type }))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var stem = Regex.Replace(name.ToUpperInvariant(), "[^A-Z0-9]+", "_").Trim('_');
                if (stem.Length > 16) stem = stem[..16].TrimEnd('_');
                if (stem.Length == 0) stem = "ITEM";
                code = stem;
                for (var n = 2; used.Contains(code); n++) code = stem + "_" + n;
            }
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = @type AND Code = @code", new { type, code }) > 0)
                return Results.Problem(title: $"Code {code} is already in this list", statusCode: 409);

            var by = http.User.Username();
            await c.ExecuteAsync(@"INSERT core.LookupValue (TypeCode, Code, Name, SortOrder, IsActive, CreatedBy)
                VALUES (@type, @code, @name, @sort, @active, @by);
                INSERT audit.ChangeLog (EntityName, EntityKey, Action, NewValues, ChangedBy) VALUES ('LookupValue', @key, 'C', @json, @by);",
                new { type, code, name, sort = body.Sort ?? 0, active = body.Active ?? true, by, key = type + "/" + code,
                      json = JsonSerializer.Serialize(new { code, name, sort = body.Sort ?? 0, active = body.Active ?? true }) });
            return Results.Created($"/api/lookups/{type}/{code}", new LookupRow(code, name, body.Sort ?? 0, body.Active ?? true));
        }).RequireAuthorization(Permissions.MastersLookups);

        admin.MapPut("/{type}/{code}", async (string type, string code, LookupEdit body, Db db, HttpContext http) =>
        {
            if (type == "PAYER_TYPE")
                return Results.Problem(title: "Payer types are set up in Masters > Billing > Payer types", statusCode: 409);
            await using var c = await db.OpenAsync();
            var old = await c.QuerySingleOrDefaultAsync<LookupRow>(
                "SELECT Code, Name, SortOrder AS Sort, IsActive AS Active FROM core.LookupValue WHERE TypeCode = @type AND Code = @code", new { type, code });
            if (old is null) return Results.Problem(title: "Not found", statusCode: 404);
            var updated = new LookupRow(code, string.IsNullOrWhiteSpace(body.Name) ? old.Name : body.Name.Trim(), body.Sort ?? old.Sort, body.Active ?? old.Active);
            if (updated.Name.Length > 100) return Results.ValidationProblem(new Dictionary<string, string[]> { ["name"] = new[] { "Up to 100 characters" } });
            var by = http.User.Username();
            await c.ExecuteAsync(@"UPDATE core.LookupValue SET Name = @Name, SortOrder = @Sort, IsActive = @Active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                WHERE TypeCode = @type AND Code = @Code;
                INSERT audit.ChangeLog (EntityName, EntityKey, Action, OldValues, NewValues, ChangedBy) VALUES ('LookupValue', @key, 'U', @oldJson, @newJson, @by);",
                new { updated.Name, updated.Sort, updated.Active, updated.Code, type, by, key = type + "/" + code,
                      oldJson = JsonSerializer.Serialize(old), newJson = JsonSerializer.Serialize(updated) });
            return Results.Ok(updated);
        }).RequireAuthorization(Permissions.MastersLookups);

        api.MapGet("/facilities", async (Db db) =>
        {
            await using var c = await db.OpenAsync();
            return Results.Ok(await c.QueryAsync("SELECT FacilityId AS id, Code AS code, Name AS name FROM core.Facility WHERE IsActive = 1 ORDER BY Name"));
        });

        api.MapGet("/payers", async (string? type, Db db) =>
        {
            await using var c = await db.OpenAsync();
            return Results.Ok(await c.QueryAsync(
                @"SELECT PayerId AS id, ISNULL(PayerTypeCode, PayerType) AS type, PayerType AS kind, Name AS name, BillingType AS billingType
                    FROM core.Payer WHERE IsActive = 1 AND (@type IS NULL OR ISNULL(PayerTypeCode, PayerType) = @type) ORDER BY Name",
                new { type }));
        });
    }
}
