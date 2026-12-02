using System.Data;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Geo;

public sealed record StateDto(string Code, string Name, int? LgdCode, bool IsUnionTerritory, int Districts);
public sealed record DistrictDto(int Id, string StateCode, string Name, int? LgdCode, bool Active, int Cities, int Patients);
public sealed record CityDto(int Id, int DistrictId, string Name, bool Verified, bool Active, int Patients, string? District = null, string? StateCode = null);
public sealed record PinDistrictDto(int Id, string Name, string StateCode, string StateName);
public sealed record PinDto(string Pin, IReadOnlyList<PinDistrictDto> Districts, IReadOnlyList<string> Localities, IReadOnlyList<string> Cities);
public sealed record CitySave(int? DistrictId, string? Name, bool? Verified, bool? Active);
public sealed record DistrictSave(string? Name, int? LgdCode, bool? Active);
public sealed record UnlinkedDto(string? City, string? District, string? StateCode, string? StateName, int Patients);

/// <summary>
/// Location masters (changes 032, 033): states, districts, cities, PIN codes and their post-office localities.
/// Registration fills district and state from the PIN and offers the cities of the district. A city typed that is not
/// in the list is added as "to review"; the Locations screen verifies, renames or merges it.
/// </summary>
public sealed class GeoService
{
    private readonly Db _db;
    public GeoService(Db db) => _db = db;
    private static string? Clean(string? s, int max) { var t = System.Text.RegularExpressions.Regex.Replace((s ?? "").Trim(), @"\s+", " "); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static ValidationFailed Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = new[] { message } });

    public async Task<IEnumerable<StateDto>> StatesAsync()
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<StateDto>(@"SELECT s.StateCode AS Code, s.Name, s.LgdCode, s.IsUnionTerritory,
            (SELECT COUNT(*) FROM geo.District d WHERE d.StateCode = s.StateCode AND d.IsActive = 1) AS Districts
            FROM geo.State s WHERE s.IsActive = 1 ORDER BY s.Name");
    }

    public async Task<IEnumerable<DistrictDto>> DistrictsAsync(string? state, bool all)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<DistrictDto>(@"SELECT d.DistrictId AS Id, d.StateCode, d.Name, d.LgdCode, d.IsActive AS Active,
            (SELECT COUNT(*) FROM geo.City x WHERE x.DistrictId = d.DistrictId AND x.MergedIntoCityId IS NULL AND x.IsActive = 1) AS Cities,
            (SELECT COUNT(*) FROM pat.PatientAddress a WHERE a.DistrictId = d.DistrictId) AS Patients
            FROM geo.District d WHERE (@state IS NULL OR d.StateCode = @state) AND (@all = 1 OR d.IsActive = 1) ORDER BY d.Name",
            new { state = Clean(state, 20)?.ToUpperInvariant(), all });
    }

    /// <summary>Cities of a district (or search across a state), verified first.</summary>
    public async Task<IEnumerable<CityDto>> CitiesAsync(int? districtId, string? state, string? q, bool review, bool all)
    {
        if (districtId is null && state is null && !review) throw Invalid("districtId", "Choose the district");
        await using var c = await _db.OpenAsync();
        var t = Clean(q, 60);
        return await c.QueryAsync<CityDto>(@"SELECT TOP 500 x.CityId AS Id, x.DistrictId, x.Name, x.IsVerified AS Verified, x.IsActive AS Active,
            (SELECT COUNT(*) FROM pat.PatientAddress a WHERE a.CityId = x.CityId) AS Patients, d.Name AS District, d.StateCode
            FROM geo.City x JOIN geo.District d ON d.DistrictId = x.DistrictId
            WHERE x.MergedIntoCityId IS NULL AND (@all = 1 OR x.IsActive = 1)
              AND (@districtId IS NULL OR x.DistrictId = @districtId) AND (@state IS NULL OR d.StateCode = @state)
              AND (@review = 0 OR x.IsVerified = 0) AND (@t IS NULL OR x.Name LIKE '%' + @t + '%')
            ORDER BY x.IsVerified DESC, x.Name",
            new { districtId, state = Clean(state, 20)?.ToUpperInvariant(), t, review, all });
    }

    /// <summary>What a PIN code tells: its district(s) and state, its post-office localities, and the cities of that district.</summary>
    public async Task<PinDto> PinAsync(string? pin)
    {
        var p = (pin ?? "").Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(p, "^[1-9][0-9]{5}$")) throw Invalid("pin", "PIN code has 6 digits");
        await using var c = await _db.OpenAsync();
        var ds = (await c.QueryAsync<PinDistrictDto>(@"SELECT d.DistrictId AS Id, d.Name, d.StateCode, s.Name AS StateName
            FROM geo.PinCode x JOIN geo.District d ON d.DistrictId = x.DistrictId JOIN geo.State s ON s.StateCode = d.StateCode
            WHERE x.Pin = @p ORDER BY d.Name", new { p })).ToList();
        if (ds.Count == 0) throw new NotFound($"PIN code {p} is not in the list");
        var locs = (await c.QueryAsync<string>("SELECT Name FROM geo.PinLocality WHERE Pin = @p ORDER BY Name", new { p })).ToList();
        var cities = (await c.QueryAsync<string>(@"SELECT Name FROM geo.City WHERE DistrictId IN @ids AND MergedIntoCityId IS NULL AND IsActive = 1
            ORDER BY IsVerified DESC, Name", new { ids = ds.Select(d => d.Id).ToArray() })).ToList();
        return new PinDto(p, ds, locs, cities);
    }

    // ------------------------------------------------------------------ editing (masters.lookups)

    public async Task<CityDto> SaveCityAsync(int? id, CitySave body, string by)
    {
        var name = Clean(body.Name, 80) ?? throw Invalid("name", "Enter the city name");
        await using var c = await _db.OpenAsync();
        int districtId;
        if (id is null)
        {
            districtId = body.DistrictId ?? throw Invalid("districtId", "Choose the district");
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM geo.District WHERE DistrictId = @districtId", new { districtId }) == 0) throw Invalid("districtId", "Choose the district");
        }
        else districtId = await c.ExecuteScalarAsync<int?>("SELECT DistrictId FROM geo.City WHERE CityId = @id AND MergedIntoCityId IS NULL", new { id }) ?? throw new NotFound("City not found");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM geo.City WHERE DistrictId = @districtId AND Name = @name AND CityId <> @id AND MergedIntoCityId IS NULL", new { districtId, name, id = id ?? 0 }) > 0)
            throw new OpdConflict($"{name} is already in this district. Merge into it instead.");
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var isNew = id is null;
        if (id is null)
            id = await c.ExecuteScalarAsync<int>(@"INSERT geo.City (DistrictId, Name, IsVerified, IsActive, CreatedBy) OUTPUT INSERTED.CityId
                VALUES (@districtId, @name, @verified, 1, @by)", new { districtId, name, verified = body.Verified ?? true, by }, tx);
        else
        {
            await c.ExecuteAsync(@"UPDATE geo.City SET Name = @name, IsVerified = ISNULL(@verified, IsVerified), IsActive = ISNULL(@active, IsActive),
                UpdatedAt = sysutcdatetime(), UpdatedBy = @by WHERE CityId = @id", new { id, name, verified = body.Verified, active = body.Active, by }, tx);
            await c.ExecuteAsync("UPDATE pat.PatientAddress SET City = @name WHERE CityId = @id", new { id, name }, tx);   // addresses show the corrected name
        }
        await c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, NewValues, ChangedBy) VALUES ('GeoCity', @key, @action, @json, @by)",
            new { key = id.ToString(), action = isNew ? "C" : "U", json = System.Text.Json.JsonSerializer.Serialize(new { name, districtId, body.Verified, body.Active }), by }, tx);
        await tx.CommitAsync();
        return (await CityOne(c, id!.Value))!;
    }

    private static Task<CityDto?> CityOne(SqlConnection c, int id) => c.QuerySingleOrDefaultAsync<CityDto>(@"SELECT x.CityId AS Id, x.DistrictId, x.Name, x.IsVerified AS Verified, x.IsActive AS Active,
        (SELECT COUNT(*) FROM pat.PatientAddress a WHERE a.CityId = x.CityId) AS Patients, d.Name AS District, d.StateCode
        FROM geo.City x JOIN geo.District d ON d.DistrictId = x.DistrictId WHERE x.CityId = @id", new { id });

    /// <summary>Merges a city typed differently (e.g. "JPR", "jaipur city") into the right one: its addresses move over.</summary>
    public async Task<CityDto> MergeCityAsync(int id, int into, string by)
    {
        if (id == into) throw Invalid("into", "Choose another city");
        await using var c = await _db.OpenAsync();
        var from = await CityOne(c, id) ?? throw new NotFound("City not found");
        var to = await CityOne(c, into) ?? throw Invalid("into", "Choose the city to merge into");
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var moved = await c.ExecuteAsync("UPDATE pat.PatientAddress SET CityId = @into, City = @name, DistrictId = @did, District = (SELECT Name FROM geo.District WHERE DistrictId = @did) WHERE CityId = @id",
            new { id, into, name = to.Name, did = to.DistrictId }, tx);
        await c.ExecuteAsync("UPDATE geo.City SET MergedIntoCityId = @into, IsActive = 0, UpdatedAt = sysutcdatetime(), UpdatedBy = @by WHERE CityId = @id", new { id, into, by }, tx);
        await c.ExecuteAsync("UPDATE geo.City SET MergedIntoCityId = @into WHERE MergedIntoCityId = @id", new { id, into }, tx);
        await c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, OldValues, NewValues, ChangedBy) VALUES ('GeoCity', @key, 'U', @old, @new, @by)",
            new { key = id.ToString(), old = System.Text.Json.JsonSerializer.Serialize(new { from.Name, from.DistrictId }), @new = System.Text.Json.JsonSerializer.Serialize(new { mergedInto = into, to.Name, addresses = moved }), by }, tx);
        await tx.CommitAsync();
        return (await CityOne(c, into))!;
    }

    public async Task<DistrictDto> SaveDistrictAsync(int id, DistrictSave body, string by)
    {
        var name = Clean(body.Name, 100) ?? throw Invalid("name", "Enter the district name");
        if (body.LgdCode is < 1 or > 99999) throw Invalid("lgdCode", "LGD code: 1 to 99999");
        await using var c = await _db.OpenAsync();
        var state = await c.ExecuteScalarAsync<string?>("SELECT StateCode FROM geo.District WHERE DistrictId = @id", new { id }) ?? throw new NotFound("District not found");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM geo.District WHERE StateCode = @state AND Name = @name AND DistrictId <> @id", new { state, name, id }) > 0)
            throw new OpdConflict($"{name} is already a district of this state");
        if (body.LgdCode is { } lgd && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM geo.District WHERE LgdCode = @lgd AND DistrictId <> @id", new { lgd, id }) > 0)
            throw new OpdConflict($"LGD code {lgd} belongs to another district");
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await c.ExecuteAsync(@"UPDATE geo.District SET Name = @name, LgdCode = @lgd, IsActive = ISNULL(@active, IsActive), UpdatedAt = sysutcdatetime(), UpdatedBy = @by WHERE DistrictId = @id",
            new { id, name, lgd = body.LgdCode, active = body.Active, by }, tx);
        await c.ExecuteAsync("UPDATE pat.PatientAddress SET District = @name WHERE DistrictId = @id", new { id, name }, tx);
        await c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, NewValues, ChangedBy) VALUES ('GeoDistrict', @key, 'U', @json, @by)",
            new { key = id.ToString(), json = System.Text.Json.JsonSerializer.Serialize(new { name, body.LgdCode, body.Active }), by }, tx);
        await tx.CommitAsync();
        return (await c.QuerySingleAsync<DistrictDto>(@"SELECT d.DistrictId AS Id, d.StateCode, d.Name, d.LgdCode, d.IsActive AS Active,
            (SELECT COUNT(*) FROM geo.City x WHERE x.DistrictId = d.DistrictId AND x.MergedIntoCityId IS NULL AND x.IsActive = 1) AS Cities,
            (SELECT COUNT(*) FROM pat.PatientAddress a WHERE a.DistrictId = d.DistrictId) AS Patients FROM geo.District d WHERE d.DistrictId = @id", new { id }));
    }

    /// <summary>Addresses whose district could not be matched (typed before the masters, or a misspelt district), grouped.</summary>
    public async Task<IEnumerable<UnlinkedDto>> UnlinkedAsync()
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<UnlinkedDto>(@"SELECT TOP 500 a.City, a.District, a.StateCode, s.Name AS StateName, COUNT(*) AS Patients
            FROM pat.PatientAddress a LEFT JOIN geo.State s ON s.StateCode = a.StateCode
            WHERE a.DistrictId IS NULL GROUP BY a.City, a.District, a.StateCode, s.Name ORDER BY COUNT(*) DESC");
    }

    /// <summary>Links the addresses typed as (city, district, state) to a district and city; the city is made if missing.</summary>
    public async Task<int> LinkAsync(string? city, string? district, string? state, int districtId, string? cityName, string by)
    {
        var target = Clean(cityName, 80) ?? throw Invalid("cityName", "Enter the city");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var (cityId, dname) = await ResolveCity(c, tx, districtId, target, by, verified: true);
        var n = await c.ExecuteAsync(@"UPDATE pat.PatientAddress SET DistrictId = @districtId, District = @dname, CityId = @cityId, City = (SELECT Name FROM geo.City WHERE CityId = @cityId),
              StateCode = (SELECT StateCode FROM geo.District WHERE DistrictId = @districtId)
            WHERE DistrictId IS NULL AND ISNULL(City, '') = ISNULL(@city, '') AND ISNULL(District, '') = ISNULL(@district, '') AND ISNULL(StateCode, '') = ISNULL(@state, '')",
            new { districtId, dname, cityId, city, district, state }, tx);
        await tx.CommitAsync();
        return n;
    }

    private sealed class CityRow { public int CityId { get; set; } public int? MergedIntoCityId { get; set; } }

    /// <summary>The city of a district by name (case ignored); made "to review" when it is not there. Follows merges.</summary>
    internal static async Task<(int CityId, string District)> ResolveCity(SqlConnection c, IDbTransaction tx, int districtId, string name, string by, bool verified = false)
    {
        var dname = await c.ExecuteScalarAsync<string?>("SELECT Name FROM geo.District WHERE DistrictId = @districtId", new { districtId }, tx) ?? throw Invalid("districtId", "Choose the district");
        var row = await c.QuerySingleOrDefaultAsync<CityRow>("SELECT CityId, MergedIntoCityId FROM geo.City WHERE DistrictId = @districtId AND Name = @name", new { districtId, name }, tx);
        if (row is not null) return (row.MergedIntoCityId ?? row.CityId, dname);
        var id = await c.ExecuteScalarAsync<int>(@"INSERT geo.City (DistrictId, Name, IsVerified, CreatedBy) OUTPUT INSERTED.CityId VALUES (@districtId, @name, @verified, @by)",
            new { districtId, name, verified, by }, tx);
        return (id, dname);
    }

    /// <summary>Links a patient's address to the masters when it is saved: district by name in the state, city by name in the district.</summary>
    internal static async Task<(int? DistrictId, int? CityId, string? District, string? City)> LinkAddress(SqlConnection c, IDbTransaction tx, string? city, string? district, string? state, string by)
    {
        if (string.IsNullOrWhiteSpace(state)) return (null, null, district, city);
        var cityT = Clean(city, 80); var distT = Clean(district, 100);
        var did = await c.ExecuteScalarAsync<int?>("SELECT DistrictId FROM geo.District WHERE StateCode = @state AND Name = @n",
            new { state, n = distT ?? cityT }, tx);
        if (did is null) return (null, null, district, city);
        if (cityT is null) return (did, null, await c.ExecuteScalarAsync<string>("SELECT Name FROM geo.District WHERE DistrictId = @did", new { did }, tx), city);
        var (cid, dname) = await ResolveCity(c, tx, did.Value, cityT, by);
        var cname = await c.ExecuteScalarAsync<string>("SELECT Name FROM geo.City WHERE CityId = @cid", new { cid }, tx);
        return (did, cid, dname, cname);
    }
}
