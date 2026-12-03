using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Ipd;

/// <summary>
/// In-patient masters: Building › Floor › Ward › Room › Bed, bed types (billing classes) with their charge services,
/// and nursing stations. Everything belongs to the unit (facility) the user is signed in to.
/// Prices are never kept here: a bed type names services, priced by ward class in the service master.
/// </summary>
public sealed partial class IpdService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] Genders = { "ANY", "MALE", "FEMALE" };
    private static readonly string[] AgeGroups = { "ALL", "ADULT", "CHILD", "NEONATE" };
    private static readonly string[] BedStatuses = { "ACTIVE", "MAINTENANCE", "BLOCKED", "INACTIVE" };
    private const string OpenWardNoRooms = "This is an open ward: its beds stand in the ward itself, without rooms. Add beds with + Beds, or choose 'In rooms' under Beds in Edit ward to give it rooms.";
    private const string RoomWardNoOpenBeds = "This ward keeps its beds in rooms: add the bed to a room. For beds standing in the ward itself, choose 'In the ward itself' under Beds in Edit ward.";
    private const int MaxBulkRooms = 200, MaxBedsPerRoom = 60, MaxOpenBeds = 100;
    private readonly Db _db;
    private readonly int _utcOffsetMinutes;

    public IpdService(Db db, IConfiguration cfg)
    {
        _db = db;
        _utcOffsetMinutes = cfg.GetValue("Hospital:UtcOffsetMinutes", 330);
    }

    private DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(_utcOffsetMinutes));

    [GeneratedRegex(@"^[A-Z0-9]{1,6}$")] private static partial Regex WardCodePattern();
    [GeneratedRegex(@"^[A-Z0-9][A-Z0-9/\-]{0,7}$")] private static partial Regex RoomNoPattern();
    [GeneratedRegex(@"^[A-Z0-9]{1,4}$")] private static partial Regex LabelPattern();
    [GeneratedRegex(@"^[A-Z0-9]{0,4}$")] private static partial Regex PrefixPattern();

    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static string? Upper(string? s, int max) => Clean(s, max)?.ToUpperInvariant();
    private static ValidationFailed Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = new[] { message } });

    private static Task Audit(SqlConnection c, IDbTransaction? tx, string entity, string key, string action, object? oldValues, object? newValues, string by) =>
        c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, OldValues, NewValues, ChangedBy)
                         VALUES (@entity, @key, @action, @oldJson, @newJson, @by)",
            new
            {
                entity, key, action, by,
                oldJson = oldValues is null ? null : JsonSerializer.Serialize(oldValues, Json),
                newJson = newValues is null ? null : JsonSerializer.Serialize(newValues, Json)
            }, tx);

    private static Task<bool> LookupOk(SqlConnection c, IDbTransaction? tx, string type, string code) =>
        c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM core.LookupValue WHERE TypeCode = @type AND Code = @code AND IsActive = 1", new { type, code }, tx);

    /// <summary>Codes from a list, upper case, checked against the list; returned comma-separated (or null).</summary>
    private static async Task<string?> CodeList(SqlConnection c, string[]? codes, string type, string field, string what)
    {
        var list = (codes ?? Array.Empty<string>()).Select(x => (x ?? "").Trim().ToUpperInvariant()).Where(x => x.Length > 0).Distinct().ToArray();
        if (list.Length == 0) return null;
        var known = (await c.QueryAsync<string>("SELECT Code FROM core.LookupValue WHERE TypeCode = @type AND IsActive = 1", new { type })).ToHashSet();
        var bad = list.FirstOrDefault(x => !known.Contains(x));
        if (bad is not null) throw Invalid(field, $"{what} '{bad}' is not in the list");
        var csv = string.Join(",", list);
        if (csv.Length > 200) throw Invalid(field, $"Too many {what.ToLowerInvariant()} ticked");
        return csv;
    }

    /// <summary>Next code like NS001 for this unit (rows locked until the transaction ends).</summary>
    private static async Task<string> NextCode(SqlConnection c, IDbTransaction tx, string table, string prefix, int digits, int facilityId)
    {
        var n = await c.ExecuteScalarAsync<int>($@"SELECT ISNULL(MAX(TRY_CAST(SUBSTRING(Code, {prefix.Length + 1}, 12) AS int)), 0)
              FROM {table} WITH (UPDLOCK, HOLDLOCK) WHERE FacilityId = @facilityId AND Code LIKE '{prefix}[0-9]%'", new { facilityId }, tx);
        return prefix + (n + 1).ToString().PadLeft(digits, '0');
    }

    /// <summary>"Ground floor", "1st floor", "Basement 2".</summary>
    public static string FloorName(int level)
    {
        if (level == 0) return "Ground floor";
        if (level < 0) return "Basement " + (-level);
        var t = level % 100;
        var suffix = t is 11 or 12 or 13 ? "th" : (level % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" };
        return $"{level}{suffix} floor";
    }

    /// <summary>Bed labels A, B, C … (LETTER) or 1, 2, 3 … (NUMBER) not yet used in the room.</summary>
    private static List<string> NextLabels(IEnumerable<string> used, int count, string style)
    {
        var taken = used.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var outList = new List<string>();
        for (var i = 1; outList.Count < count && i <= 400; i++)
        {
            string label;
            if (style == "NUMBER") label = i.ToString();
            else if (style == "NUMBER2") label = i.ToString("D2");
            else { var n = i - 1; label = n < 26 ? ((char)('A' + n)).ToString() : ((char)('A' + n / 26 - 1)).ToString() + (char)('A' + n % 26); }
            if (!taken.Contains(label)) outList.Add(label);
        }
        return outList;
    }

    private static string LabelStyleOf(string? s) => (Upper(s, 10) ?? "LETTER") switch { "NUMBER" => "NUMBER", "NUMBER2" => "NUMBER2", _ => "LETTER" };

    /// <summary>Bed code: WARD-ROOM-BED (e.g. DLX-201-A), or WARD-BED for a bed standing in the ward itself (e.g. GW1-01).</summary>
    private static string BedCode(string wardCode, string roomNo, bool openBay, string label) => openBay ? $"{wardCode}-{label}" : $"{wardCode}-{roomNo}-{label}";

    public const int MaxOccupancy = 6;

    /// <summary>
    /// Bed numbers of a room that has an occupancy: the room number itself for a single room (its bed A), else room-letter
    /// (301-A, 301-B). Rooms made before occupancy existed keep WARD-ROOM-BED. Bed numbers are unique in the hospital.
    /// </summary>
    private static async Task RecodeRoom(SqlConnection c, IDbTransaction tx, int roomId, string by)
    {
        try
        {
            await c.ExecuteAsync(@"UPDATE b SET Code = CASE WHEN r.IsOpenBay = 1 THEN w.Code + '-' + b.Label
                                                        WHEN r.Occupancy IS NULL THEN w.Code + '-' + r.RoomNo + '-' + b.Label
                                                        WHEN r.Occupancy = 1 AND b.Label = 'A' THEN r.RoomNo
                                                        ELSE r.RoomNo + '-' + b.Label END,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                FROM ipd.Bed b JOIN ipd.Room r ON r.RoomId = b.RoomId JOIN ipd.Ward w ON w.WardId = r.WardId WHERE r.RoomId = @roomId", new { roomId, by }, tx);
        }
        catch (SqlException ex) when (ex.Number is 2627 or 2601)
        {
            throw new OpdConflict("A bed with this number is already in another ward. Room numbers must be unique in the hospital: use another room number (e.g. with the floor or block, like B301).");
        }
    }

    /// <summary>Room numbers are bed numbers, so a room number may be used once in the hospital (among rooms with an occupancy).</summary>
    private static async Task CheckRoomNoFree(SqlConnection c, IDbTransaction? tx, IReadOnlyCollection<string> numbers, int facilityId, int? exceptRoomId)
    {
        var used = (await c.QueryAsync<(string RoomNo, string Ward)>(@"SELECT r.RoomNo, w.Name AS Ward FROM ipd.Room r JOIN ipd.Ward w ON w.WardId = r.WardId
            WHERE w.FacilityId = @facilityId AND r.IsOpenBay = 0 AND r.Occupancy IS NOT NULL AND r.RoomNo IN @numbers AND (@exceptRoomId IS NULL OR r.RoomId <> @exceptRoomId)",
            new { facilityId, numbers, exceptRoomId }, tx)).ToList();
        if (used.Count > 0)
            throw Invalid(numbers.Count == 1 ? "roomNo" : "from", $"Room {used[0].RoomNo} is already in {used[0].Ward}{(used.Count > 1 ? $" (and {used.Count - 1} more)" : "")}. Room numbers are bed numbers, so each is used once in the hospital.");
    }

    /// <summary>The ward's open area (made the first time a bed is put in the ward without a room).</summary>
    private static async Task<int> OpenBay(SqlConnection c, IDbTransaction tx, int wardId, string by)
    {
        var id = await c.ExecuteScalarAsync<int?>("SELECT RoomId FROM ipd.Room WITH (UPDLOCK, HOLDLOCK) WHERE WardId = @wardId AND IsOpenBay = 1", new { wardId }, tx);
        if (id is { } x) return x;
        return await c.ExecuteScalarAsync<int>(@"INSERT ipd.Room (WardId, RoomNo, IsOpenBay, SortOrder, CreatedBy) OUTPUT INSERTED.RoomId
            VALUES (@wardId, '-', 1, 0, @by)", new { wardId, by }, tx);
    }

    // ================================================================== buildings and floors

    private const string FloorSql = @"SELECT f.FloorId AS Id, f.BuildingId, f.LevelNo, f.Name, f.IsActive AS Active,
            (SELECT COUNT(*) FROM ipd.Ward w WHERE w.FloorId = f.FloorId AND w.IsActive = 1) AS WardCount,
            (SELECT COUNT(*) FROM ipd.Bed b JOIN ipd.Room r ON r.RoomId = b.RoomId JOIN ipd.Ward w ON w.WardId = r.WardId
              WHERE w.FloorId = f.FloorId AND b.Status <> 'INACTIVE') AS BedCount
        FROM ipd.Floor f";

    public async Task<List<BuildingDto>> BuildingsAsync(int facilityId, bool includeInactive)
    {
        await using var c = await _db.OpenAsync();
        var list = (await c.QueryAsync<BuildingDto>(@"SELECT BuildingId AS Id, Code, Name, SortOrder, IsActive AS Active FROM ipd.Building
             WHERE FacilityId = @facilityId AND (@all = 1 OR IsActive = 1) ORDER BY SortOrder, Name", new { facilityId, all = includeInactive })).ToList();
        if (list.Count == 0) return list;
        var floors = (await c.QueryAsync<FloorDto>(FloorSql + " WHERE f.BuildingId IN @ids AND (@all = 1 OR f.IsActive = 1) ORDER BY f.LevelNo",
            new { ids = list.Select(b => b.Id).ToArray(), all = includeInactive })).ToLookup(f => f.BuildingId);
        foreach (var b in list) b.Floors = floors[b.Id].ToList();
        return list;
    }

    public async Task<BuildingDto> SaveBuildingAsync(int? id, BuildingEdit e, int facilityId, string by)
    {
        var name = Clean(e.Name, 80) ?? throw Invalid("name", "Enter the building name");
        var v = new { name, sort = e.SortOrder ?? 100, active = e.Active ?? true, by, id, facilityId };
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM ipd.Building WHERE FacilityId = @facilityId AND Name = @name AND (@id IS NULL OR BuildingId <> @id)", v))
            throw Invalid("name", $"There is already a building called '{name}'");
        await using var tx = await c.BeginTransactionAsync();
        if (id is null)
        {
            var code = await NextCode(c, tx, "ipd.Building", "BLD", 2, facilityId);
            id = await c.ExecuteScalarAsync<int>(@"INSERT ipd.Building (FacilityId, Code, Name, SortOrder, IsActive, CreatedBy) OUTPUT INSERTED.BuildingId
                VALUES (@facilityId, @code, @name, @sort, @active, @by)", new { facilityId, code, v.name, v.sort, v.active, by }, tx);
            // A new building starts with its ground floor.
            await c.ExecuteAsync("INSERT ipd.Floor (BuildingId, LevelNo, Name, CreatedBy) VALUES (@id, 0, N'Ground floor', @by)", new { id, by }, tx);
            await Audit(c, tx, "Building", code, "C", null, v, by);
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<BuildingDto>("SELECT BuildingId AS Id, Code, Name, SortOrder, IsActive AS Active FROM ipd.Building WHERE BuildingId = @id AND FacilityId = @facilityId", v, tx)
                ?? throw new NotFound("Building not found");
            if (!v.active && old.Active && await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM ipd.Floor WHERE BuildingId = @id AND IsActive = 1", v, tx))
                throw new OpdConflict("This building still has active floors. Mark them inactive first.");
            await c.ExecuteAsync("UPDATE ipd.Building SET Name = @name, SortOrder = @sort, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE BuildingId = @id", v, tx);
            await Audit(c, tx, "Building", old.Code, "U", old, v, by);
        }
        await tx.CommitAsync();
        return (await BuildingsAsync(facilityId, true)).First(b => b.Id == id);
    }

    public async Task<FloorDto> SaveFloorAsync(int? id, FloorEdit e, int facilityId, string by)
    {
        var err = new Dictionary<string, string[]>();
        if (e.BuildingId is null) err["buildingId"] = new[] { "Choose the building" };
        if (e.LevelNo is not { } level || level < -3 || level > 150) err["levelNo"] = new[] { "Choose the floor: basement 3 to floor 150" };
        if (err.Count > 0) throw new ValidationFailed(err);
        var lv = e.LevelNo!.Value;
        var v = new { building = e.BuildingId!.Value, level = lv, name = Clean(e.Name, 60) ?? FloorName(lv), active = e.Active ?? true, by, id, facilityId };
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int?>("SELECT FacilityId FROM ipd.Building WHERE BuildingId = @building AND IsActive = 1", v) != facilityId)
            throw Invalid("buildingId", "Choose the building from the list");
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM ipd.Floor WHERE BuildingId = @building AND LevelNo = @level AND (@id IS NULL OR FloorId <> @id)", v))
            throw Invalid("levelNo", $"This building already has the {FloorName(lv).ToLowerInvariant()}");
        await using var tx = await c.BeginTransactionAsync();
        if (id is null)
        {
            id = await c.ExecuteScalarAsync<int>(@"INSERT ipd.Floor (BuildingId, LevelNo, Name, IsActive, CreatedBy) OUTPUT INSERTED.FloorId
                VALUES (@building, @level, @name, @active, @by)", v, tx);
            await Audit(c, tx, "Floor", id.ToString()!, "C", null, v, by);
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<FloorDto>(FloorSql + @" JOIN ipd.Building b ON b.BuildingId = f.BuildingId
                 WHERE f.FloorId = @id AND b.FacilityId = @facilityId", v, tx) ?? throw new NotFound("Floor not found");
            if (old.BuildingId != v.building && await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM ipd.Ward WHERE FloorId = @id", v, tx))
                throw new OpdConflict("This floor has wards, so it stays in its building.");
            if (!v.active && old.Active && await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM ipd.Ward WHERE FloorId = @id AND IsActive = 1", v, tx))
                throw new OpdConflict("This floor still has active wards. Mark them inactive first.");
            await c.ExecuteAsync("UPDATE ipd.Floor SET BuildingId = @building, LevelNo = @level, Name = @name, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE FloorId = @id", v, tx);
            await Audit(c, tx, "Floor", id.ToString()!, "U", old, v, by);
        }
        await tx.CommitAsync();
        return await c.QuerySingleAsync<FloorDto>(FloorSql + " WHERE f.FloorId = @id", new { id });
    }

    // ================================================================== nursing stations

    private const string NsSql = @"SELECT n.NursingStationId AS Id, n.Code, n.Name, n.FloorId, f.Name AS FloorName, b.Name AS BuildingName, n.Phone,
            n.InchargeUserId, u.DisplayName AS InchargeName, n.StoreId, s.Name AS StoreName, n.IsActive AS Active,
            (SELECT COUNT(*) FROM ipd.NursingStationUser x WHERE x.NursingStationId = n.NursingStationId) AS UserCount,
            (SELECT COUNT(*) FROM ipd.Bed bd JOIN ipd.Room r ON r.RoomId = bd.RoomId JOIN ipd.Ward w ON w.WardId = r.WardId
              WHERE w.NursingStationId = n.NursingStationId AND w.IsActive = 1 AND bd.Status <> 'INACTIVE') AS BedCount,
            (SELECT STRING_AGG(w.Name, ', ') WITHIN GROUP (ORDER BY w.SortOrder, w.Name) FROM ipd.Ward w WHERE w.NursingStationId = n.NursingStationId AND w.IsActive = 1) AS WardNames
        FROM ipd.NursingStation n
        LEFT JOIN ipd.Floor f ON f.FloorId = n.FloorId
        LEFT JOIN ipd.Building b ON b.BuildingId = f.BuildingId
        LEFT JOIN sec.AppUser u ON u.UserId = n.InchargeUserId
        LEFT JOIN scm.Store s ON s.StoreId = n.StoreId";

    public async Task<List<NursingStationDto>> NursingStationsAsync(int facilityId, bool includeInactive)
    {
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<NursingStationDto>(NsSql + " WHERE n.FacilityId = @facilityId AND (@all = 1 OR n.IsActive = 1) ORDER BY n.Name",
            new { facilityId, all = includeInactive })).ToList();
    }

    private async Task CheckFloor(SqlConnection c, int? floorId, int facilityId, string field)
    {
        if (floorId is { } f && await c.ExecuteScalarAsync<int?>(@"SELECT b.FacilityId FROM ipd.Floor fl JOIN ipd.Building b ON b.BuildingId = fl.BuildingId
                WHERE fl.FloorId = @f AND fl.IsActive = 1 AND b.IsActive = 1", new { f }) != facilityId)
            throw Invalid(field, "Choose the floor from the list");
    }

    public async Task<NursingStationDto> SaveNursingStationAsync(int? id, NursingStationEdit e, int facilityId, string by)
    {
        var name = Clean(e.Name, 80) ?? throw Invalid("name", "Enter the nursing station name");
        var v = new { name, floor = e.FloorId, phone = Clean(e.Phone, 20), incharge = e.InchargeUserId, store = e.StoreId, active = e.Active ?? true, by, id, facilityId };
        await using var c = await _db.OpenAsync();
        await CheckFloor(c, v.floor, facilityId, "floorId");
        if (v.incharge is { } u && !await c.ExecuteScalarAsync<bool>(@"SELECT CAST(COUNT(*) AS bit) FROM sec.AppUser a WHERE a.UserId = @u AND a.IsActive = 1
                AND EXISTS (SELECT 1 FROM sec.UserFacility uf WHERE uf.UserId = a.UserId AND uf.FacilityId = @facilityId)", new { u, facilityId }))
            throw Invalid("inchargeUserId", "Choose the in-charge from the list of users of this unit");
        if (v.store is { } st && await c.ExecuteScalarAsync<int?>("SELECT FacilityId FROM scm.Store WHERE StoreId = @st AND IsActive = 1", new { st }) != facilityId)
            throw Invalid("storeId", "Choose the ward store from the list");
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM ipd.NursingStation WHERE FacilityId = @facilityId AND Name = @name AND (@id IS NULL OR NursingStationId <> @id)", v))
            throw Invalid("name", $"There is already a nursing station called '{name}'");
        await using var tx = await c.BeginTransactionAsync();
        if (id is null)
        {
            var code = await NextCode(c, tx, "ipd.NursingStation", "NS", 3, facilityId);
            id = await c.ExecuteScalarAsync<int>(@"INSERT ipd.NursingStation (FacilityId, Code, Name, FloorId, Phone, InchargeUserId, StoreId, IsActive, CreatedBy)
                OUTPUT INSERTED.NursingStationId VALUES (@facilityId, @code, @name, @floor, @phone, @incharge, @store, @active, @by)",
                new { facilityId, code, v.name, v.floor, v.phone, v.incharge, v.store, v.active, by }, tx);
            // The in-charge works there.
            if (v.incharge is { } iu) await c.ExecuteAsync("INSERT ipd.NursingStationUser (NursingStationId, UserId) VALUES (@id, @iu)", new { id, iu }, tx);
            await Audit(c, tx, "NursingStation", code, "C", null, v, by);
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<NursingStationDto>(NsSql + " WHERE n.NursingStationId = @id AND n.FacilityId = @facilityId", v, tx)
                ?? throw new NotFound("Nursing station not found");
            if (!v.active && old.Active && await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM ipd.Ward WHERE NursingStationId = @id AND IsActive = 1", v, tx))
                throw new OpdConflict($"Active wards are looked after by this nursing station ({old.WardNames}). Move them to another one first.");
            await c.ExecuteAsync(@"UPDATE ipd.NursingStation SET Name = @name, FloorId = @floor, Phone = @phone, InchargeUserId = @incharge, StoreId = @store,
                IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE NursingStationId = @id", v, tx);
            if (v.incharge is { } iu) await c.ExecuteAsync(@"INSERT ipd.NursingStationUser (NursingStationId, UserId) SELECT @id, @iu
                WHERE NOT EXISTS (SELECT 1 FROM ipd.NursingStationUser WHERE NursingStationId = @id AND UserId = @iu)", new { id, iu }, tx);
            await Audit(c, tx, "NursingStation", old.Code, "U", old, v, by);
        }
        await tx.CommitAsync();
        return await c.QuerySingleAsync<NursingStationDto>(NsSql + " WHERE n.NursingStationId = @id", new { id });
    }

    public async Task<List<NsUserDto>> NursingStationUsersAsync(int nsId, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int?>("SELECT FacilityId FROM ipd.NursingStation WHERE NursingStationId = @nsId", new { nsId }) != facilityId) throw new NotFound("Nursing station not found");
        return (await c.QueryAsync<NsUserDto>(@"SELECT u.UserId, u.Username, u.DisplayName, u.IsActive AS Active,
                CAST(CASE WHEN x.UserId IS NULL THEN 0 ELSE 1 END AS bit) AS Assigned, ISNULL(a.AllStations, CAST(0 AS bit)) AS AllStations
              FROM sec.AppUser u
              LEFT JOIN ipd.NursingStationUser x ON x.UserId = u.UserId AND x.NursingStationId = @nsId
              LEFT JOIN ipd.UserNursingAccess a ON a.UserId = u.UserId
             WHERE EXISTS (SELECT 1 FROM sec.UserFacility uf WHERE uf.UserId = u.UserId AND uf.FacilityId = @facilityId) OR x.UserId IS NOT NULL
             ORDER BY CASE WHEN x.UserId IS NULL THEN 1 ELSE 0 END, u.DisplayName", new { nsId, facilityId })).ToList();
    }

    public async Task<List<NsUserDto>> SaveNursingStationUsersAsync(int nsId, NsUsersEdit e, int facilityId, string by)
    {
        var ids = (e.UserIds ?? Array.Empty<int>()).Distinct().ToArray();
        await using var c = await _db.OpenAsync();
        var ns = await c.QuerySingleOrDefaultAsync<(string Code, int? Incharge)>(
            "SELECT Code, InchargeUserId AS Incharge FROM ipd.NursingStation WHERE NursingStationId = @nsId AND FacilityId = @facilityId", new { nsId, facilityId });
        if (ns.Code is null) throw new NotFound("Nursing station not found");
        if (ns.Incharge is { } inc && !ids.Contains(inc)) throw Invalid("userIds", "The in-charge works here: keep them ticked, or choose another in-charge first");
        if (ids.Length > 0 && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sec.AppUser WHERE UserId IN @ids", new { ids }) != ids.Length)
            throw Invalid("userIds", "One of the users is not in the list any more");
        await using var tx = await c.BeginTransactionAsync();
        var old = (await c.QueryAsync<int>("SELECT UserId FROM ipd.NursingStationUser WHERE NursingStationId = @nsId", new { nsId }, tx)).ToArray();
        await c.ExecuteAsync("DELETE ipd.NursingStationUser WHERE NursingStationId = @nsId", new { nsId }, tx);
        if (ids.Length > 0) await c.ExecuteAsync("INSERT ipd.NursingStationUser (NursingStationId, UserId) VALUES (@nsId, @u)", ids.Select(u => new { nsId, u }), tx);
        await Audit(c, tx, "NursingStationUsers", ns.Code, "U", new { users = old }, new { users = ids }, by);
        await tx.CommitAsync();
        return await NursingStationUsersAsync(nsId, facilityId);
    }

    // ---------------- the nursing stations of one login (Users screen)

    /// <summary>The unit's nursing stations, ticked where the login works; and whether it works in all of them.</summary>
    public async Task<UserStationsDto> UserStationsAsync(int userId, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        if (!await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM sec.AppUser WHERE UserId = @userId", new { userId })) throw new NotFound("User not found");
        var all = await c.ExecuteScalarAsync<bool?>("SELECT AllStations FROM ipd.UserNursingAccess WHERE UserId = @userId", new { userId }) ?? false;
        var stations = (await c.QueryAsync<UserStationDto>(@"SELECT n.NursingStationId AS Id, n.Code, n.Name, n.IsActive AS Active,
                (SELECT STRING_AGG(w.Name, ', ') WITHIN GROUP (ORDER BY w.SortOrder, w.Name) FROM ipd.Ward w WHERE w.NursingStationId = n.NursingStationId AND w.IsActive = 1) AS WardNames,
                CAST(CASE WHEN x.UserId IS NULL THEN 0 ELSE 1 END AS bit) AS Assigned,
                CAST(CASE WHEN n.InchargeUserId = @userId THEN 1 ELSE 0 END AS bit) AS IsIncharge
              FROM ipd.NursingStation n
              LEFT JOIN ipd.NursingStationUser x ON x.NursingStationId = n.NursingStationId AND x.UserId = @userId
             WHERE n.FacilityId = @facilityId AND (n.IsActive = 1 OR x.UserId IS NOT NULL)
             ORDER BY n.Name", new { userId, facilityId })).ToList();
        return new UserStationsDto { AllStations = all, Stations = stations };
    }

    /// <summary>Sets the nursing stations of this unit a login works in (stations of other units are left as they are).</summary>
    public async Task<UserStationsDto> SaveUserStationsAsync(int userId, UserStationsEdit e, int facilityId, string by)
    {
        var ids = (e.NursingStationIds ?? Array.Empty<int>()).Distinct().ToArray();
        var all = e.AllStations ?? false;
        await using var c = await _db.OpenAsync();
        var username = await c.ExecuteScalarAsync<string?>("SELECT Username FROM sec.AppUser WHERE UserId = @userId", new { userId }) ?? throw new NotFound("User not found");
        if (ids.Length > 0 && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ipd.NursingStation WHERE NursingStationId IN @ids AND FacilityId = @facilityId", new { ids, facilityId }) != ids.Length)
            throw Invalid("nursingStationIds", "One of the nursing stations is not in the list any more");
        var inchargeOf = (await c.QueryAsync<string>(@"SELECT Name FROM ipd.NursingStation WHERE FacilityId = @facilityId AND InchargeUserId = @userId
              AND NursingStationId NOT IN @keep", new { facilityId, userId, keep = ids.Length > 0 ? ids : new[] { 0 } })).ToList();
        if (inchargeOf.Count > 0)
            throw Invalid("nursingStationIds", $"This user is the in-charge of {string.Join(", ", inchargeOf)}: keep it ticked, or choose another in-charge there first");
        await using var tx = await c.BeginTransactionAsync();
        var old = (await c.QueryAsync<int>(@"SELECT x.NursingStationId FROM ipd.NursingStationUser x JOIN ipd.NursingStation n ON n.NursingStationId = x.NursingStationId
              WHERE x.UserId = @userId AND n.FacilityId = @facilityId", new { userId, facilityId }, tx)).ToArray();
        var oldAll = await c.ExecuteScalarAsync<bool?>("SELECT AllStations FROM ipd.UserNursingAccess WHERE UserId = @userId", new { userId }, tx) ?? false;
        await c.ExecuteAsync(@"DELETE x FROM ipd.NursingStationUser x JOIN ipd.NursingStation n ON n.NursingStationId = x.NursingStationId
              WHERE x.UserId = @userId AND n.FacilityId = @facilityId", new { userId, facilityId }, tx);
        if (ids.Length > 0) await c.ExecuteAsync("INSERT ipd.NursingStationUser (NursingStationId, UserId) VALUES (@n, @userId)", ids.Select(n => new { n, userId }), tx);
        await c.ExecuteAsync(@"MERGE ipd.UserNursingAccess AS t USING (SELECT @userId AS UserId) AS s ON t.UserId = s.UserId
              WHEN MATCHED THEN UPDATE SET AllStations = @all, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
              WHEN NOT MATCHED THEN INSERT (UserId, AllStations, UpdatedBy) VALUES (@userId, @all, @by);", new { userId, all, by }, tx);
        await Audit(c, tx, "UserNursingStations", username, "U", new { stations = old, allStations = oldAll }, new { stations = ids, allStations = all }, by);
        await tx.CommitAsync();
        return await UserStationsAsync(userId, facilityId);
    }

    /// <summary>Active users of the unit (to choose an in-charge).</summary>
    public async Task<List<PickDto>> UsersAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<PickDto>(@"SELECT u.UserId AS Id, u.DisplayName AS Name, u.Username AS Sub FROM sec.AppUser u
             WHERE u.IsActive = 1 AND EXISTS (SELECT 1 FROM sec.UserFacility uf WHERE uf.UserId = u.UserId AND uf.FacilityId = @facilityId)
             ORDER BY u.DisplayName", new { facilityId })).ToList();
    }

    /// <summary>Active stores of the unit except the main store and pharmacy (to choose a ward store).</summary>
    public async Task<List<PickDto>> StoresAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<PickDto>(@"SELECT StoreId AS Id, Name, Code AS Sub FROM scm.Store
             WHERE FacilityId = @facilityId AND IsActive = 1 ORDER BY CASE StoreType WHEN 'DEPT' THEN 0 WHEN 'SUB' THEN 1 ELSE 2 END, Name", new { facilityId })).ToList();
    }

    // ================================================================== bed types

    private const string BedTypeSql = @"SELECT t.BedTypeId AS Id, t.Code, t.Name, t.WardClassCode, wc.Name AS WardClassName, t.CountsInCensus, t.IsCritical, t.IsTransit,
            t.MinimumAdvance, t.Description, t.SortOrder, t.IsActive AS Active,
            (SELECT COUNT(*) FROM ipd.Bed b WHERE b.BedTypeId = t.BedTypeId AND b.Status <> 'INACTIVE') AS BedCount
        FROM ipd.BedType t
        LEFT JOIN core.LookupValue wc ON wc.TypeCode = 'WARD_CLASS' AND wc.Code = t.WardClassCode";

    // The in-patient price rule (change 025): the tariff's price for the ward class, else the tariff's flat price,
    // else the hospital's ward-class price (or hospital price) less the tariff's % off. With no tariff: the hospital prices.
    private const string ChargeSql = @"SELECT ch.BedTypeId, ch.ServiceId, s.Code AS ServiceCode, s.Name AS ServiceName, ch.ChargeWhen, ch.SortOrder, s.IsActive AS ServiceActive,
            COALESCE(tr.Price, ti.Price, ROUND(COALESCE(r.Price, s.Price) * (100 - ISNULL(tf.DefaultDiscountPercent, 0)) / 100, 2)) AS Price,
            CASE WHEN tr.Price IS NOT NULL THEN 'TARIFF_CLASS' WHEN ti.Price IS NOT NULL THEN 'TARIFF'
                 WHEN r.Price IS NOT NULL THEN 'HOSPITAL_CLASS' ELSE 'HOSPITAL' END AS PriceFrom
        FROM ipd.BedTypeCharge ch
        JOIN ipd.BedType t ON t.BedTypeId = ch.BedTypeId
        JOIN bill.Service s ON s.ServiceId = ch.ServiceId
        LEFT JOIN bill.ServiceRate r ON r.ServiceId = s.ServiceId AND r.WardClassCode = t.WardClassCode
        LEFT JOIN bill.Tariff tf ON tf.TariffId = @tariffId
        LEFT JOIN bill.TariffItem ti ON ti.TariffId = @tariffId AND ti.ServiceId = s.ServiceId
        LEFT JOIN bill.TariffItemRate tr ON tr.TariffId = @tariffId AND tr.ServiceId = s.ServiceId AND tr.WardClassCode = t.WardClassCode";

    /// <summary>Bed types with their charges, priced for a tariff (company / scheme) or, without one, at hospital prices.</summary>
    public async Task<List<BedTypeDto>> BedTypesAsync(int facilityId, bool includeInactive, int? tariffId = null)
    {
        await using var c = await _db.OpenAsync();
        var list = (await c.QueryAsync<BedTypeDto>(BedTypeSql + " WHERE t.FacilityId = @facilityId AND (@all = 1 OR t.IsActive = 1) ORDER BY t.SortOrder, t.Name",
            new { facilityId, all = includeInactive })).ToList();
        if (list.Count == 0) return list;
        if (tariffId is { } tid && await c.ExecuteScalarAsync<int?>("SELECT FacilityId FROM bill.Tariff WHERE TariffId = @tid", new { tid }) != facilityId)
            throw Invalid("tariffId", "Choose the tariff from the list");
        var charges = (await c.QueryAsync<BedTypeChargeDto>(ChargeSql + " WHERE ch.BedTypeId IN @ids ORDER BY ch.SortOrder, s.Name",
            new { ids = list.Select(x => x.Id).ToArray(), tariffId })).ToLookup(x => x.BedTypeId);
        foreach (var t in list) t.Charges = charges[t.Id].ToList();
        return list;
    }

    public async Task<BedTypeDto> SaveBedTypeAsync(int? id, BedTypeEdit e, int facilityId, string by)
    {
        var err = new Dictionary<string, string[]>();
        var name = Clean(e.Name, 80);
        var wc = Upper(e.WardClassCode, 20);
        if (name is null) err["name"] = new[] { "Enter the bed type name" };
        if (wc is null) err["wardClassCode"] = new[] { "Choose the ward class (it decides the rates)" };
        if (e.MinimumAdvance is < 0 or > 10_000_000) err["minimumAdvance"] = new[] { "Check the minimum advance" };
        var charges = (e.Charges ?? new()).Select((x, i) => new { ServiceId = x.ServiceId ?? 0, When = (Clean(x.ChargeWhen, 10) ?? "DAILY").ToUpperInvariant(), Sort = (i + 1) * 10 }).ToList();
        if (charges.Any(x => x.ServiceId <= 0)) err["charges"] = new[] { "Choose a service for every charge row" };
        else if (charges.Any(x => x.When is not ("DAILY" or "ONCE"))) err["charges"] = new[] { "Each charge is daily or once at admission" };
        else if (charges.GroupBy(x => x.ServiceId).Any(g => g.Count() > 1)) err["charges"] = new[] { "A service is listed twice" };
        if (err.Count > 0) throw new ValidationFailed(err);
        var v = new
        {
            name, wc, census = e.CountsInCensus ?? true, critical = e.IsCritical ?? false, transit = e.IsTransit ?? false, advance = e.MinimumAdvance,
            description = Clean(e.Description, 300), sort = e.SortOrder ?? 100, active = e.Active ?? true, by, id, facilityId,
            charges = charges.Select(x => new { x.ServiceId, x.When }).ToArray()
        };
        await using var c = await _db.OpenAsync();
        if (!await LookupOk(c, null, "WARD_CLASS", wc!)) throw Invalid("wardClassCode", "Choose the ward class from the list");
        if (charges.Count > 0)
        {
            var ids = charges.Select(x => x.ServiceId).ToArray();
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bill.Service WHERE ServiceId IN @ids AND FacilityId = @facilityId AND IsActive = 1", new { ids, facilityId }) != ids.Length)
                throw Invalid("charges", "One of the charge services is not in the service list (or is inactive)");
        }
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM ipd.BedType WHERE FacilityId = @facilityId AND Name = @name AND (@id IS NULL OR BedTypeId <> @id)", v))
            throw Invalid("name", $"There is already a bed type called '{name}'");
        await using var tx = await c.BeginTransactionAsync();
        string code;
        if (id is null)
        {
            code = await NextCode(c, tx, "ipd.BedType", "BT", 2, facilityId);
            id = await c.ExecuteScalarAsync<int>(@"INSERT ipd.BedType (FacilityId, Code, Name, WardClassCode, CountsInCensus, IsCritical, IsTransit, MinimumAdvance, Description, SortOrder, IsActive, CreatedBy)
                OUTPUT INSERTED.BedTypeId VALUES (@facilityId, @code, @name, @wc, @census, @critical, @transit, @advance, @description, @sort, @active, @by)",
                new { facilityId, code, v.name, v.wc, v.census, v.critical, v.transit, v.advance, v.description, v.sort, v.active, by }, tx);
            await Audit(c, tx, "BedType", code, "C", null, v, by);
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<BedTypeDto>(BedTypeSql + " WHERE t.BedTypeId = @id AND t.FacilityId = @facilityId", v, tx) ?? throw new NotFound("Bed type not found");
            code = old.Code;
            if (!v.active && old.Active && old.BedCount > 0)
                throw new OpdConflict($"{old.BedCount} bed(s) are of this type. Give them another bed type before marking it inactive.");
            await c.ExecuteAsync(@"UPDATE ipd.BedType SET Name = @name, WardClassCode = @wc, CountsInCensus = @census, IsCritical = @critical, IsTransit = @transit,
                MinimumAdvance = @advance, Description = @description, SortOrder = @sort, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                WHERE BedTypeId = @id", v, tx);
            if (!v.active) await c.ExecuteAsync("UPDATE ipd.Ward SET DefaultBedTypeId = NULL WHERE DefaultBedTypeId = @id", v, tx);
            await Audit(c, tx, "BedType", code, "U", old, v, by);
        }
        await c.ExecuteAsync("DELETE ipd.BedTypeCharge WHERE BedTypeId = @id", new { id }, tx);
        if (charges.Count > 0)
            await c.ExecuteAsync("INSERT ipd.BedTypeCharge (BedTypeId, ServiceId, ChargeWhen, SortOrder) VALUES (@id, @ServiceId, @When, @Sort)",
                charges.Select(x => new { id, x.ServiceId, x.When, x.Sort }), tx);
        await tx.CommitAsync();
        return (await BedTypesAsync(facilityId, true)).First(t => t.Id == id);
    }

    /// <summary>Active services to charge on a bed type: the Bed, room and nursing group, or any matching the search.</summary>
    public async Task<List<ChargeServiceDto>> ChargeServicesAsync(int facilityId, string? q)
    {
        var term = Clean(q, 60);
        await using var c = await _db.OpenAsync();
        var list = (await c.QueryAsync<ChargeServiceDto>(@"SELECT TOP (60) ServiceId AS Id, Code, Name, GroupCode, ChargeUnit, Price FROM bill.Service
             WHERE FacilityId = @facilityId AND IsActive = 1
               AND (CASE WHEN @term IS NULL THEN CASE WHEN GroupCode = 'BED' THEN 1 ELSE 0 END
                         ELSE CASE WHEN Name LIKE '%' + @term + '%' OR Code LIKE @term + '%' THEN 1 ELSE 0 END END) = 1
             ORDER BY CASE WHEN GroupCode = 'BED' THEN 0 ELSE 1 END, Name", new { facilityId, term })).ToList();
        if (list.Count == 0) return list;
        var rates = await c.QueryAsync<(int ServiceId, string WardClassCode, decimal Price)>(
            "SELECT ServiceId, WardClassCode, Price FROM bill.ServiceRate WHERE ServiceId IN @ids AND Price IS NOT NULL", new { ids = list.Select(x => x.Id).ToArray() });
        var byId = list.ToDictionary(x => x.Id);
        foreach (var r in rates) byId[r.ServiceId].Rates[r.WardClassCode] = r.Price;
        return list;
    }

    /// <summary>Active tariffs of the unit (to see bed charges as a company or scheme pays them).</summary>
    public async Task<List<PickDto>> TariffsAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<PickDto>(@"SELECT t.TariffId AS Id, t.Name, COALESCE(p.Name, t.SchemeCode) AS Sub FROM bill.Tariff t
              LEFT JOIN core.Payer p ON p.PayerId = t.PayerId WHERE t.FacilityId = @facilityId AND t.IsActive = 1 ORDER BY t.Name", new { facilityId })).ToList();
    }

    // ================================================================== wards

    private const string WardSql = @"SELECT w.WardId AS Id, w.Code, w.Name, w.FloorId, f.Name AS FloorName, f.LevelNo, b.BuildingId, b.Name AS BuildingName,
            w.CategoryCode, w.GenderPolicy, w.AgeGroup, w.BedLayout, w.NursingStationId, n.Name AS NursingStationName, w.DefaultBedTypeId, t.Name AS DefaultBedTypeName,
            w.Phone, w.Remarks, w.SortOrder, w.IsActive AS Active,
            (SELECT COUNT(*) FROM ipd.Room r WHERE r.WardId = w.WardId AND r.IsActive = 1 AND r.IsOpenBay = 0) AS RoomCount,
            ISNULL(bc.Beds, 0) AS BedCount, ISNULL(bc.Census, 0) AS CensusBeds, ISNULL(bc.Act, 0) AS ActiveBeds, ISNULL(bc.Maint, 0) AS MaintenanceBeds, ISNULL(bc.Blk, 0) AS BlockedBeds
        FROM ipd.Ward w
        JOIN ipd.Floor f ON f.FloorId = w.FloorId
        JOIN ipd.Building b ON b.BuildingId = f.BuildingId
        LEFT JOIN ipd.NursingStation n ON n.NursingStationId = w.NursingStationId
        LEFT JOIN ipd.BedType t ON t.BedTypeId = w.DefaultBedTypeId
        OUTER APPLY (SELECT SUM(CASE WHEN bd.Status <> 'INACTIVE' THEN 1 ELSE 0 END) AS Beds,
                            SUM(CASE WHEN bd.Status <> 'INACTIVE' AND bt.CountsInCensus = 1 THEN 1 ELSE 0 END) AS Census,
                            SUM(CASE WHEN bd.Status = 'ACTIVE' THEN 1 ELSE 0 END) AS Act,
                            SUM(CASE WHEN bd.Status = 'MAINTENANCE' THEN 1 ELSE 0 END) AS Maint,
                            SUM(CASE WHEN bd.Status = 'BLOCKED' THEN 1 ELSE 0 END) AS Blk
                       FROM ipd.Room r JOIN ipd.Bed bd ON bd.RoomId = r.RoomId JOIN ipd.BedType bt ON bt.BedTypeId = bd.BedTypeId
                      WHERE r.WardId = w.WardId AND r.IsActive = 1) bc";

    private const string BedSql = @"SELECT bd.BedId AS Id, bd.RoomId, bd.Label, bd.Code, bd.BedTypeId, bt.Name AS BedTypeName, bt.CountsInCensus, bt.IsCritical,
            bd.Status, bd.StatusReason, bd.StatusTill, bd.ParentBedId, p.Code AS ParentBedCode, bd.Equipment AS EquipmentCsv, bd.DeviceNo, bd.SortOrder
        FROM ipd.Bed bd
        JOIN ipd.BedType bt ON bt.BedTypeId = bd.BedTypeId
        LEFT JOIN ipd.Bed p ON p.BedId = bd.ParentBedId";

    private const string RoomSql = @"SELECT r.RoomId AS Id, r.WardId, r.RoomNo, r.IsOpenBay, r.IsIsolation, r.Occupancy, r.Facilities AS FacilitiesCsv, r.Remarks, r.SortOrder, r.IsActive AS Active FROM ipd.Room r";

    private static async Task LoadDepartments(SqlConnection c, List<WardDto> wards)
    {
        if (wards.Count == 0) return;
        var deps = (await c.QueryAsync<WardDeptDto>(@"SELECT wd.WardId, wd.DepartmentId, d.Name, wd.IsPrimary FROM ipd.WardDepartment wd
              JOIN core.Department d ON d.DepartmentId = wd.DepartmentId WHERE wd.WardId IN @ids ORDER BY wd.IsPrimary DESC, d.Name",
            new { ids = wards.Select(w => w.Id).ToArray() })).ToLookup(x => x.WardId);
        foreach (var w in wards) w.Departments = deps[w.Id].ToList();
    }

    public async Task<List<WardDto>> WardsAsync(int facilityId, bool includeInactive)
    {
        await using var c = await _db.OpenAsync();
        var list = (await c.QueryAsync<WardDto>(WardSql + " WHERE w.FacilityId = @facilityId AND (@all = 1 OR w.IsActive = 1) ORDER BY b.SortOrder, b.Name, f.LevelNo, w.SortOrder, w.Name",
            new { facilityId, all = includeInactive })).ToList();
        await LoadDepartments(c, list);
        return list;
    }

    /// <summary>One ward with its rooms and beds (inactive rooms and beds included, marked as such).</summary>
    public async Task<WardDto> WardAsync(int id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var w = await c.QuerySingleOrDefaultAsync<WardDto>(WardSql + " WHERE w.WardId = @id AND w.FacilityId = @facilityId", new { id, facilityId }) ?? throw new NotFound("Ward not found");
        await LoadDepartments(c, new List<WardDto> { w });
        var rooms = (await c.QueryAsync<RoomDto>(RoomSql + " WHERE r.WardId = @id ORDER BY r.SortOrder, LEN(r.RoomNo), r.RoomNo", new { id })).ToList();
        if (rooms.Count > 0)
        {
            var beds = (await c.QueryAsync<BedDto>(BedSql + " WHERE bd.RoomId IN @ids ORDER BY bd.SortOrder, LEN(bd.Label), bd.Label",
                new { ids = rooms.Select(r => r.Id).ToArray() })).ToLookup(b => b.RoomId);
            foreach (var r in rooms) r.Beds = beds[r.Id].ToList();
        }
        w.Rooms = rooms;
        return w;
    }

    public async Task<WardDto> SaveWardAsync(int? id, WardEdit e, int facilityId, string by)
    {
        var err = new Dictionary<string, string[]>();
        var code = Upper(e.Code, 6);
        var name = Clean(e.Name, 80);
        var cat = Upper(e.CategoryCode, 20);
        var gender = Upper(e.GenderPolicy, 10) ?? "ANY";
        var age = Upper(e.AgeGroup, 10) ?? "ALL";
        var layout = Upper(e.BedLayout, 10);
        if (code is null) err["code"] = new[] { "Enter a short ward code, e.g. MW1 (it starts every bed code)" };
        else if (!WardCodePattern().IsMatch(code)) err["code"] = new[] { "1 to 6 letters or digits, e.g. MW1, ICU2" };
        if (name is null) err["name"] = new[] { "Enter the ward name" };
        if (e.FloorId is null) err["floorId"] = new[] { "Choose the floor" };
        if (cat is null) err["categoryCode"] = new[] { "Choose the kind of ward" };
        if (!Genders.Contains(gender)) err["genderPolicy"] = new[] { "Choose who the ward is for" };
        if (!AgeGroups.Contains(age)) err["ageGroup"] = new[] { "Choose the age group" };
        if (layout is not null and not ("OPEN" or "ROOMS")) err["bedLayout"] = new[] { "Choose where the beds are: in the ward, or in rooms" };
        var deps = (e.DepartmentIds ?? Array.Empty<int>()).Distinct().ToArray();
        if (e.PrimaryDepartmentId is { } pd && !deps.Contains(pd)) err["departmentIds"] = new[] { "The main department must be one of the ticked departments" };
        if (err.Count > 0) throw new ValidationFailed(err);
        var primary = e.PrimaryDepartmentId ?? (deps.Length > 0 ? deps[0] : (int?)null);
        // Not given: a new private / semi-private ward has rooms, any other an open ward; an existing ward keeps its layout.
        layout ??= id is null ? (cat is "PRIVATE" or "SEMI_PVT" ? "ROOMS" : "OPEN") : null;
        var v = new
        {
            layout, code, name, floor = e.FloorId!.Value, cat, gender, age, ns = e.NursingStationId, bt = e.DefaultBedTypeId, phone = Clean(e.Phone, 20),
            remarks = Clean(e.Remarks, 300), sort = e.SortOrder ?? 100, active = e.Active ?? true, by, id, facilityId, departments = deps, primary
        };
        await using var c = await _db.OpenAsync();
        await CheckFloor(c, v.floor, facilityId, "floorId");
        if (!await LookupOk(c, null, "WARD_CATEGORY", cat!)) throw Invalid("categoryCode", "Choose the kind of ward from the list");
        if (v.ns is { } ns && await c.ExecuteScalarAsync<int?>("SELECT FacilityId FROM ipd.NursingStation WHERE NursingStationId = @ns AND IsActive = 1", new { ns }) != facilityId)
            throw Invalid("nursingStationId", "Choose the nursing station from the list");
        if (v.bt is { } bt && await c.ExecuteScalarAsync<int?>("SELECT FacilityId FROM ipd.BedType WHERE BedTypeId = @bt AND IsActive = 1", new { bt }) != facilityId)
            throw Invalid("defaultBedTypeId", "Choose the bed type from the list");
        if (deps.Length > 0 && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE DepartmentId IN @deps AND FacilityId = @facilityId AND IsActive = 1", new { deps, facilityId }) != deps.Length)
            throw Invalid("departmentIds", "One of the departments is not in the list any more");
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM ipd.Ward WHERE FacilityId = @facilityId AND Code = @code AND (@id IS NULL OR WardId <> @id)", v))
            throw Invalid("code", $"Another ward already uses the code {code}");
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM ipd.Ward WHERE FacilityId = @facilityId AND Name = @name AND (@id IS NULL OR WardId <> @id)", v))
            throw Invalid("name", $"There is already a ward called '{name}'");
        await using var tx = await c.BeginTransactionAsync();
        if (id is null)
        {
            id = await c.ExecuteScalarAsync<int>(@"INSERT ipd.Ward (FacilityId, Code, Name, FloorId, CategoryCode, GenderPolicy, AgeGroup, BedLayout, NursingStationId, DefaultBedTypeId, Phone, Remarks, SortOrder, IsActive, CreatedBy)
                OUTPUT INSERTED.WardId VALUES (@facilityId, @code, @name, @floor, @cat, @gender, @age, @layout, @ns, @bt, @phone, @remarks, @sort, @active, @by)", v, tx);
            await Audit(c, tx, "Ward", code!, "C", null, v, by);
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<WardDto>(WardSql + " WHERE w.WardId = @id AND w.FacilityId = @facilityId", v, tx) ?? throw new NotFound("Ward not found");
            if (!v.active && old.Active && old.BedCount > 0)
                throw new OpdConflict($"This ward still has {old.BedCount} bed(s) in use. Mark its beds inactive first.");
            await c.ExecuteAsync(@"UPDATE ipd.Ward SET Code = @code, Name = @name, FloorId = @floor, CategoryCode = @cat, GenderPolicy = @gender, AgeGroup = @age, BedLayout = ISNULL(@layout, BedLayout),
                NursingStationId = @ns, DefaultBedTypeId = @bt, Phone = @phone, Remarks = @remarks, SortOrder = @sort, IsActive = @active,
                UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE WardId = @id", v, tx);
            // A new ward code renames every bed code in the ward.
            if (old.Code != code)
                await c.ExecuteAsync(@"UPDATE bd SET Code = CASE WHEN r.IsOpenBay = 1 THEN @code + '-' + bd.Label WHEN r.Occupancy IS NULL THEN @code + '-' + r.RoomNo + '-' + bd.Label ELSE bd.Code END,
                        UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                    FROM ipd.Bed bd JOIN ipd.Room r ON r.RoomId = bd.RoomId WHERE r.WardId = @id", v, tx);
            await Audit(c, tx, "Ward", code!, "U", old, v, by);
        }
        await c.ExecuteAsync("DELETE ipd.WardDepartment WHERE WardId = @id", new { id }, tx);
        if (deps.Length > 0)
            await c.ExecuteAsync("INSERT ipd.WardDepartment (WardId, DepartmentId, IsPrimary) VALUES (@id, @d, @p)", deps.Select(d => new { id, d, p = d == primary }), tx);
        await tx.CommitAsync();
        return await WardAsync(id!.Value, facilityId);
    }

    // ================================================================== rooms

    private async Task<(string Code, int Facility, bool Active, string Layout)> WardFor(SqlConnection c, IDbTransaction? tx, int wardId, int facilityId)
    {
        var w = await c.QuerySingleOrDefaultAsync<(string Code, int Facility, bool Active, string Layout)>(
            "SELECT Code, FacilityId AS Facility, IsActive AS Active, BedLayout AS Layout FROM ipd.Ward WHERE WardId = @wardId", new { wardId }, tx);
        if (w.Code is null || w.Facility != facilityId) throw Invalid("wardId", "Choose the ward from the list");
        return w;
    }

    private static async Task CheckBedType(SqlConnection c, IDbTransaction? tx, int bedTypeId, int facilityId)
    {
        if (await c.ExecuteScalarAsync<int?>("SELECT FacilityId FROM ipd.BedType WHERE BedTypeId = @bedTypeId AND IsActive = 1", new { bedTypeId }, tx) != facilityId)
            throw Invalid("bedTypeId", "Choose the bed type from the list");
    }

    public async Task<RoomDto> SaveRoomAsync(int? id, RoomEdit e, int facilityId, string by)
    {
        var err = new Dictionary<string, string[]>();
        var no = Upper(e.RoomNo, 8);
        if (e.WardId is null) err["wardId"] = new[] { "Choose the ward" };
        if (no is null) err["roomNo"] = new[] { "Enter the room number as on the door" };
        else if (!RoomNoPattern().IsMatch(no)) err["roomNo"] = new[] { "Up to 8 letters or digits (/ and - allowed), e.g. 101, B12" };
        if (e.Occupancy is { } oc && (oc < 1 || oc > MaxOccupancy)) err["occupancy"] = new[] { "Choose single, twin, triple … sharing" };
        else if (id is null && e.Occupancy is null) err["occupancy"] = new[] { "Choose single, twin, triple … sharing" };
        if (err.Count > 0) throw new ValidationFailed(err);
        await using var c = await _db.OpenAsync();
        var facilities = await CodeList(c, e.Facilities, "ROOM_FACILITY", "facilities", "Facility");
        var v = new { occ = e.Occupancy, ward = e.WardId!.Value, no, iso = e.IsIsolation ?? false, facilities, remarks = Clean(e.Remarks, 200), sort = e.SortOrder ?? 100, active = e.Active ?? true, by, id };
        var ward = await WardFor(c, null, v.ward, facilityId);
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM ipd.Room WHERE WardId = @ward AND RoomNo = @no AND (@id IS NULL OR RoomId <> @id)", v))
            throw Invalid("roomNo", $"Room {no} is already in this ward");
        if (v.occ is not null) await CheckRoomNoFree(c, null, new[] { no! }, facilityId, id);
        await using var tx = await c.BeginTransactionAsync();
        if (id is null)
        {
            if (!ward.Active) throw new OpdConflict("This ward is inactive. Make it active before adding rooms.");
            if (ward.Layout != "ROOMS") throw new OpdConflict(OpenWardNoRooms);
            var bedType = e.BedTypeId ?? await c.ExecuteScalarAsync<int?>("SELECT DefaultBedTypeId FROM ipd.Ward WHERE WardId = @ward", v, tx)
                ?? throw Invalid("bedTypeId", "Choose the bed type of the room's beds");
            await CheckBedType(c, tx, bedType, facilityId);
            id = await c.ExecuteScalarAsync<int>(@"INSERT ipd.Room (WardId, RoomNo, Occupancy, IsIsolation, Facilities, Remarks, SortOrder, IsActive, CreatedBy) OUTPUT INSERTED.RoomId
                VALUES (@ward, @no, @occ, @iso, @facilities, @remarks, @sort, @active, @by)", v, tx);
            // The room's beds: one per patient it is for.
            var labels = NextLabels(Array.Empty<string>(), v.occ!.Value, LabelStyleOf("LETTER"));
            for (var i = 0; i < labels.Count; i++)
                await c.ExecuteAsync(@"INSERT ipd.Bed (FacilityId, RoomId, Label, Code, BedTypeId, SortOrder, CreatedBy) VALUES (@facilityId, @roomId, @l, @code, @bedType, @sort, @by)",
                    new { facilityId, roomId = id, l = labels[i], code = $"{ward.Code}-{no}-{labels[i]}", bedType, sort = (i + 1) * 10, by }, tx);
            await RecodeRoom(c, tx, id.Value, by);
            await Audit(c, tx, "Room", no!, "C", null, v, by);
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<RoomDto>(RoomSql + " JOIN ipd.Ward w ON w.WardId = r.WardId WHERE r.RoomId = @id AND w.FacilityId = @facilityId", new { id, facilityId }, tx)
                ?? throw new NotFound("Room not found");
            if (old.IsOpenBay) throw new OpdConflict("The open ward is not a room: change its beds instead.");
            var inUse = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ipd.Bed WHERE RoomId = @id AND Status <> 'INACTIVE'", new { id }, tx);
            if (!v.active && old.Active && inUse > 0) throw new OpdConflict($"This room still has {inUse} bed(s) in use. Mark them inactive first.");
            if (old.WardId != v.ward && inUse > 0) throw new OpdConflict("A room with beds in use stays in its ward.");
            // A new occupancy: more patients get the missing beds; fewer needs the extra beds marked inactive first.
            if (v.occ is { } occ && occ != old.Occupancy)
            {
                var beds = (await c.QueryAsync<(string Label, string Status, int BedTypeId)>("SELECT Label, Status, BedTypeId FROM ipd.Bed WHERE RoomId = @id ORDER BY SortOrder, LEN(Label), Label", new { id }, tx)).ToList();
                var active = beds.Count(b => b.Status != "INACTIVE");
                if (active > occ) throw new OpdConflict($"Room {old.RoomNo} has {active} beds in use. Mark {active - occ} of them inactive first, then change the sharing.");
                var bedType = beds.Count > 0 ? beds[^1].BedTypeId : e.BedTypeId ?? await c.ExecuteScalarAsync<int?>("SELECT DefaultBedTypeId FROM ipd.Ward WHERE WardId = @ward", v, tx)
                    ?? throw Invalid("bedTypeId", "Choose the bed type of the room's beds");
                var add = NextLabels(beds.Select(b => b.Label).ToList(), occ - active, LabelStyleOf("LETTER"));
                var sort = beds.Count * 10;
                foreach (var l in add)
                {
                    sort += 10;
                    await c.ExecuteAsync(@"INSERT ipd.Bed (FacilityId, RoomId, Label, Code, BedTypeId, SortOrder, CreatedBy) VALUES (@facilityId, @id, @l, @code, @bedType, @sort, @by)",
                        new { facilityId, id, l, code = $"{ward.Code}-{no}-{l}", bedType, sort, by }, tx);
                }
            }
            await c.ExecuteAsync(@"UPDATE ipd.Room SET WardId = @ward, RoomNo = @no, Occupancy = ISNULL(@occ, Occupancy), IsIsolation = @iso, Facilities = @facilities, Remarks = @remarks, SortOrder = @sort,
                IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE RoomId = @id", v, tx);
            if (old.RoomNo != no || old.WardId != v.ward || (v.occ is not null && v.occ != old.Occupancy))
                await RecodeRoom(c, tx, id.Value, by);
            await Audit(c, tx, "Room", $"{ward.Code}-{no}", "U", old, v, by);
        }
        await tx.CommitAsync();
        return await RoomAsync(c, id!.Value);
    }

    /// <summary>
    /// A room whose beds really stand in the ward itself (e.g. a general ward set up as one big "room"): its beds move to the
    /// ward's open area, are named after the open beds already there (01, 02 … by default) and get WARD-BED codes; the room
    /// is then marked inactive. Bed history and admissions stay with the beds.
    /// </summary>
    public async Task<RoomDto> RoomToOpenWardAsync(int id, string? labelStyle, int facilityId, string by)
    {
        var style = LabelStyleOf(labelStyle ?? "NUMBER2");
        await using var c = await _db.OpenAsync();
        var old = await c.QuerySingleOrDefaultAsync<RoomDto>(RoomSql + " JOIN ipd.Ward w ON w.WardId = r.WardId WHERE r.RoomId = @id AND w.FacilityId = @facilityId", new { id, facilityId })
            ?? throw new NotFound("Room not found");
        if (old.IsOpenBay) throw new OpdConflict("These beds already stand in the open ward.");
        var ward = await WardFor(c, null, old.WardId, facilityId);
        if (ward.Layout == "ROOMS") throw new OpdConflict("This ward keeps its beds in rooms. To make it an open ward, choose 'In the ward itself' under Beds in Edit ward first.");
        await using var tx = await c.BeginTransactionAsync();
        var bay = await OpenBay(c, tx, old.WardId, by);
        var used = (await c.QueryAsync<string>("SELECT Label FROM ipd.Bed WITH (UPDLOCK, HOLDLOCK) WHERE RoomId = @bay", new { bay }, tx)).ToList();
        var beds = (await c.QueryAsync<(int BedId, string Label)>(
            "SELECT BedId, Label FROM ipd.Bed WHERE RoomId = @id ORDER BY SortOrder, LEN(Label), Label", new { id }, tx)).ToList();
        if (beds.Count + used.Count > MaxOpenBeds) throw new OpdConflict($"An open ward holds up to {MaxOpenBeds} beds; it has {used.Count} and this room {beds.Count}.");
        var labels = NextLabels(used, beds.Count, style);
        var sort = await c.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(SortOrder), 0) FROM ipd.Bed WHERE RoomId = @bay", new { bay }, tx);
        var moved = new List<object>();
        for (var i = 0; i < beds.Count; i++)
        {
            sort += 10;
            var code = BedCode(ward.Code, "-", true, labels[i]);
            await c.ExecuteAsync(@"UPDATE ipd.Bed SET RoomId = @bay, Label = @label, Code = @code, SortOrder = @sort, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE BedId = @bedId",
                new { bay, label = labels[i], code, sort, by, bedId = beds[i].BedId }, tx);
            moved.Add(new { from = beds[i].Label, to = code });
        }
        await c.ExecuteAsync("UPDATE ipd.Room SET IsActive = 0, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE RoomId = @id", new { id, by }, tx);
        await Audit(c, tx, "Room", $"{ward.Code}-{old.RoomNo}", "U", new { old.RoomNo, beds = beds.Count }, new { toOpenWard = true, moved }, by);
        await tx.CommitAsync();
        return await RoomAsync(c, bay);
    }

    private static async Task<RoomDto> RoomAsync(SqlConnection c, int id)
    {
        var r = await c.QuerySingleAsync<RoomDto>(RoomSql + " WHERE r.RoomId = @id", new { id });
        r.Beds = (await c.QueryAsync<BedDto>(BedSql + " WHERE bd.RoomId = @id ORDER BY bd.SortOrder, LEN(bd.Label), bd.Label", new { id })).ToList();
        return r;
    }

    /// <summary>Rooms From..To (prefix + number) in a ward, each with the same number of beds of one bed type.</summary>
    public async Task<WardDto> AddRoomsAsync(RoomsBulk e, int facilityId, string by)
    {
        var err = new Dictionary<string, string[]>();
        var prefix = Upper(e.Prefix, 4) ?? "";
        var style = LabelStyleOf(e.LabelStyle);
        if (e.WardId is null) err["wardId"] = new[] { "Choose the ward" };
        if (e.From is not { } from || from < 0 || from > 99999) err["from"] = new[] { "Enter the first room number" };
        if (e.To is not { } to || to < 0 || to > 99999) err["to"] = new[] { "Enter the last room number" };
        else if (e.From is { } f2 && (to < f2 || to - f2 + 1 > MaxBulkRooms)) err["to"] = new[] { $"The last number must be after the first, and at most {MaxBulkRooms} rooms at a time" };
        if (!PrefixPattern().IsMatch(prefix)) err["prefix"] = new[] { "Up to 4 letters or digits" };
        if (e.Occupancy is { } occ)
        {
            if (occ < 1 || occ > MaxOccupancy) err["occupancy"] = new[] { "Choose single, twin, triple … sharing" };
            e = e with { BedsPerRoom = occ, LabelStyle = "LETTER" };
            style = LabelStyleOf("LETTER");
        }
        if (e.BedsPerRoom is not { } bpr || bpr < 0 || bpr > MaxBedsPerRoom) err["bedsPerRoom"] = new[] { $"0 to {MaxBedsPerRoom} beds in each room" };
        if (err.Count > 0) throw new ValidationFailed(err);
        var numbers = Enumerable.Range(e.From!.Value, e.To!.Value - e.From!.Value + 1).Select(n => prefix + n).ToList();
        if (numbers.Any(n => n.Length > 8)) throw Invalid("to", "Room numbers can be at most 8 characters with the prefix");
        await using var c = await _db.OpenAsync();
        var facilities = await CodeList(c, e.Facilities, "ROOM_FACILITY", "facilities", "Facility");
        var ward = await WardFor(c, null, e.WardId!.Value, facilityId);
        if (!ward.Active) throw new OpdConflict("This ward is inactive. Make it active before adding rooms.");
        if (ward.Layout != "ROOMS") throw new OpdConflict(OpenWardNoRooms);
        var bedType = e.BedTypeId ?? await c.ExecuteScalarAsync<int?>("SELECT DefaultBedTypeId FROM ipd.Ward WHERE WardId = @w", new { w = e.WardId });
        if (e.BedsPerRoom > 0)
        {
            if (bedType is null) throw Invalid("bedTypeId", "Choose the bed type of the new beds");
            await CheckBedType(c, null, bedType.Value, facilityId);
        }
        var existing = (await c.QueryAsync<string>("SELECT RoomNo FROM ipd.Room WHERE WardId = @w AND RoomNo IN @numbers", new { w = e.WardId, numbers })).ToList();
        if (existing.Count > 0) throw Invalid("from", $"Already in this ward: room {string.Join(", ", existing.Take(10))}{(existing.Count > 10 ? " …" : "")}");
        if (e.Occupancy is not null) await CheckRoomNoFree(c, null, numbers, facilityId, null);
        var labels = NextLabels(Array.Empty<string>(), e.BedsPerRoom!.Value, style);
        await using var tx = await c.BeginTransactionAsync();
        var sort = await c.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(SortOrder), 0) FROM ipd.Room WHERE WardId = @w", new { w = e.WardId }, tx);
        foreach (var no in numbers)
        {
            sort += 10;
            var roomId = await c.ExecuteScalarAsync<int>(@"INSERT ipd.Room (WardId, RoomNo, Occupancy, IsIsolation, Facilities, SortOrder, CreatedBy) OUTPUT INSERTED.RoomId
                VALUES (@w, @no, @occ, @iso, @facilities, @sort, @by)", new { w = e.WardId, no, occ = e.Occupancy, iso = e.IsIsolation ?? false, facilities, sort, by }, tx);
            var bs = 0;
            foreach (var l in labels)
            {
                bs += 10;
                await c.ExecuteAsync(@"INSERT ipd.Bed (FacilityId, RoomId, Label, Code, BedTypeId, SortOrder, CreatedBy)
                    VALUES (@facilityId, @roomId, @l, @code, @bedType, @bs, @by)", new { facilityId, roomId, l, code = $"{ward.Code}-{no}-{l}", bedType, bs, by }, tx);
            }
            if (e.Occupancy is not null) await RecodeRoom(c, tx, roomId, by);
        }
        await Audit(c, tx, "Rooms", ward.Code, "C", null, new { rooms = numbers, bedsEach = e.BedsPerRoom, bedType, labels = style, facilities }, by);
        await tx.CommitAsync();
        return await WardAsync(e.WardId!.Value, facilityId);
    }

    // ================================================================== beds

    public async Task<BedDto> SaveBedAsync(int? id, BedEdit e, int facilityId, string by)
    {
        var err = new Dictionary<string, string[]>();
        var label = Upper(e.Label, 4);
        var status = Upper(e.Status, 12) ?? "ACTIVE";
        var reason = Clean(e.StatusReason, 200);
        if (e.RoomId is null && e.WardId is null) err["roomId"] = new[] { "Choose the room, or the ward for a bed without a room" };
        if (label is null) err["label"] = new[] { "Enter the bed letter or number, e.g. A or 1" };
        else if (!LabelPattern().IsMatch(label)) err["label"] = new[] { "1 to 4 letters or digits" };
        if (e.BedTypeId is null) err["bedTypeId"] = new[] { "Choose the bed type" };
        if (!BedStatuses.Contains(status)) err["status"] = new[] { "Choose the bed status" };
        else if (status is "MAINTENANCE" or "BLOCKED" && reason is null) err["statusReason"] = new[] { "Say why the bed is out of use" };
        if (status is "MAINTENANCE" or "BLOCKED" && e.StatusTill is { } till && till < Today) err["statusTill"] = new[] { "The date cannot be in the past" };
        if (id is not null && e.ParentBedId == id) err["parentBedId"] = new[] { "A bed cannot be its own mother's bed" };
        if (err.Count > 0) throw new ValidationFailed(err);
        await using var c = await _db.OpenAsync();
        var equipment = await CodeList(c, e.Equipment, "BED_EQUIPMENT", "equipment", "Equipment");

        // Where the bed goes: a room, or the ward's open area (made when needed).
        int? roomId = e.RoomId;
        string roomNo, wardCode;
        int wardId;
        bool openBay, placeActive;
        if (roomId is { } rid)
        {
            var room = await c.QuerySingleOrDefaultAsync<(string RoomNo, int WardId, string WardCode, int Facility, bool Active, bool OpenBay)>(
                @"SELECT r.RoomNo, r.WardId, w.Code AS WardCode, w.FacilityId AS Facility, CAST(CASE WHEN r.IsActive = 1 AND w.IsActive = 1 THEN 1 ELSE 0 END AS bit) AS Active, r.IsOpenBay AS OpenBay
                    FROM ipd.Room r JOIN ipd.Ward w ON w.WardId = r.WardId WHERE r.RoomId = @rid", new { rid });
            if (room.RoomNo is null || room.Facility != facilityId) throw Invalid("roomId", "Choose the room from the list");
            (roomNo, wardId, wardCode, placeActive, openBay) = (room.RoomNo, room.WardId, room.WardCode, room.Active, room.OpenBay);
        }
        else
        {
            var w = await WardFor(c, null, e.WardId!.Value, facilityId);
            if (id is null && w.Layout == "ROOMS") throw new OpdConflict(RoomWardNoOpenBeds);
            (roomNo, wardId, wardCode, placeActive, openBay) = ("-", e.WardId!.Value, w.Code, w.Active, true);
            roomId = await c.ExecuteScalarAsync<int?>("SELECT RoomId FROM ipd.Room WHERE WardId = @wardId AND IsOpenBay = 1", new { wardId });
        }
        await CheckBedType(c, null, e.BedTypeId!.Value, facilityId);
        if (e.ParentBedId is { } par)
        {
            var p = await c.QuerySingleOrDefaultAsync<(int WardId, int? Parent)>(
                "SELECT r.WardId, b.ParentBedId AS Parent FROM ipd.Bed b JOIN ipd.Room r ON r.RoomId = b.RoomId WHERE b.BedId = @par AND b.Status <> 'INACTIVE'", new { par });
            if (p.WardId != wardId) throw Invalid("parentBedId", "The mother's bed must be in the same ward");
            if (p.Parent is not null) throw Invalid("parentBedId", "Choose the mother's own bed, not another cradle");
            if (id is not null && await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM ipd.Bed WHERE ParentBedId = @id", new { id }))
                throw Invalid("parentBedId", "Cradles sit next to this bed, so it cannot be a cradle itself");
        }
        if (roomId is not null && await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM ipd.Bed WHERE RoomId = @roomId AND Label = @label AND (@id IS NULL OR BedId <> @id)", new { roomId, label, id }))
            throw Invalid("label", openBay ? $"The ward already has bed {label}" : $"Room {roomNo} already has bed {label}");
        await using var tx = await c.BeginTransactionAsync();
        if (id is null && !placeActive) throw new OpdConflict("This room or its ward is inactive. Make it active before adding beds.");
        roomId ??= await OpenBay(c, tx, wardId, by);
        var v = new
        {
            room = roomId.Value, label, code = BedCode(wardCode, roomNo, openBay, label!), type = e.BedTypeId!.Value, status,
            reason = status is "MAINTENANCE" or "BLOCKED" or "INACTIVE" ? reason : null,
            till = status is "MAINTENANCE" or "BLOCKED" ? e.StatusTill : null,
            parent = e.ParentBedId, equipment, device = Clean(e.DeviceNo, 40), sort = e.SortOrder, by, id, facilityId
        };
        if (id is null)
        {
            var sort = v.sort ?? (await c.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(SortOrder), 0) FROM ipd.Bed WHERE RoomId = @room", v, tx) + 10);
            id = await c.ExecuteScalarAsync<int>(@"INSERT ipd.Bed (FacilityId, RoomId, Label, Code, BedTypeId, Status, StatusReason, StatusTill, ParentBedId, Equipment, DeviceNo, SortOrder, CreatedBy)
                OUTPUT INSERTED.BedId VALUES (@facilityId, @room, @label, @code, @type, @status, @reason, @till, @parent, @equipment, @device, @sort2, @by)",
                new { v.facilityId, v.room, v.label, v.code, v.type, v.status, v.reason, v.till, v.parent, v.equipment, v.device, sort2 = sort, by }, tx);
            await Audit(c, tx, "Bed", v.code, "C", null, v, by);
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<BedDto>(BedSql + " WHERE bd.BedId = @id AND bd.FacilityId = @facilityId", v, tx) ?? throw new NotFound("Bed not found");
            if (status == "INACTIVE" && old.Status != "INACTIVE" && await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM ipd.Bed WHERE ParentBedId = @id AND Status <> 'INACTIVE'", v, tx))
                throw new OpdConflict("A cradle is linked to this bed. Mark the cradle inactive first.");
            await c.ExecuteAsync(@"UPDATE ipd.Bed SET RoomId = @room, Label = @label, Code = @code, BedTypeId = @type, Status = @status, StatusReason = @reason, StatusTill = @till,
                ParentBedId = @parent, Equipment = @equipment, DeviceNo = @device, SortOrder = ISNULL(@sort, SortOrder), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                WHERE BedId = @id", v, tx);
            await Audit(c, tx, "Bed", v.code, "U", old, v, by);
        }
        if (!openBay) await RecodeRoom(c, tx, v.room, by);
        await tx.CommitAsync();
        return await c.QuerySingleAsync<BedDto>(BedSql + " WHERE bd.BedId = @id", new { id });
    }

    /// <summary>More beds in one room, or in the ward itself (open ward), labelled after the ones there.</summary>
    public async Task<RoomDto> AddBedsAsync(BedsBulk e, int facilityId, string by)
    {
        var err = new Dictionary<string, string[]>();
        var max = e.RoomId is null ? MaxOpenBeds : MaxBedsPerRoom;
        if (e.RoomId is null && e.WardId is null) err["roomId"] = new[] { "Choose the room, or the ward for beds without a room" };
        if (e.Count is not { } n || n < 1 || n > max) err["count"] = new[] { $"1 to {max} beds at a time" };
        if (err.Count > 0) throw new ValidationFailed(err);
        var style = LabelStyleOf(e.LabelStyle);
        await using var c = await _db.OpenAsync();
        int wardId;
        string roomNo, wardCode;
        bool active, openBay;
        int? defaultType, roomId = e.RoomId;
        if (roomId is { } rid)
        {
            var room = await c.QuerySingleOrDefaultAsync<(string RoomNo, int WardId, string WardCode, int Facility, bool Active, int? DefaultType, bool OpenBay)>(
                @"SELECT r.RoomNo, r.WardId, w.Code AS WardCode, w.FacilityId AS Facility, CAST(CASE WHEN r.IsActive = 1 AND w.IsActive = 1 THEN 1 ELSE 0 END AS bit) AS Active,
                         w.DefaultBedTypeId AS DefaultType, r.IsOpenBay AS OpenBay
                    FROM ipd.Room r JOIN ipd.Ward w ON w.WardId = r.WardId WHERE r.RoomId = @rid", new { rid });
            if (room.RoomNo is null || room.Facility != facilityId) throw Invalid("roomId", "Choose the room from the list");
            (roomNo, wardId, wardCode, active, defaultType, openBay) = (room.RoomNo, room.WardId, room.WardCode, room.Active, room.DefaultType, room.OpenBay);
        }
        else
        {
            var w = await WardFor(c, null, e.WardId!.Value, facilityId);
            if (w.Layout == "ROOMS") throw new OpdConflict(RoomWardNoOpenBeds);
            (roomNo, wardId, wardCode, active, openBay) = ("-", e.WardId!.Value, w.Code, w.Active, true);
            defaultType = await c.ExecuteScalarAsync<int?>("SELECT DefaultBedTypeId FROM ipd.Ward WHERE WardId = @wardId", new { wardId });
        }
        if (!active) throw new OpdConflict("This room or its ward is inactive. Make it active before adding beds.");
        var bedType = e.BedTypeId ?? defaultType ?? throw Invalid("bedTypeId", "Choose the bed type of the new beds");
        await CheckBedType(c, null, bedType, facilityId);
        await using var tx = await c.BeginTransactionAsync();
        var r = roomId ?? await OpenBay(c, tx, wardId, by);
        var used = (await c.QueryAsync<string>("SELECT Label FROM ipd.Bed WITH (UPDLOCK, HOLDLOCK) WHERE RoomId = @r", new { r }, tx)).ToList();
        var labels = NextLabels(used, e.Count!.Value, style);
        var sort = await c.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(SortOrder), 0) FROM ipd.Bed WHERE RoomId = @r", new { r }, tx);
        foreach (var l in labels)
        {
            sort += 10;
            await c.ExecuteAsync(@"INSERT ipd.Bed (FacilityId, RoomId, Label, Code, BedTypeId, SortOrder, CreatedBy) VALUES (@facilityId, @r, @l, @code, @bedType, @sort, @by)",
                new { facilityId, r, l, code = BedCode(wardCode, roomNo, openBay, l), bedType, sort, by }, tx);
        }
        if (!openBay) await RecodeRoom(c, tx, r, by);
        await Audit(c, tx, "Beds", openBay ? wardCode : $"{wardCode}-{roomNo}", "C", null, new { labels, bedType, openWard = openBay }, by);
        await tx.CommitAsync();
        return await RoomAsync(c, r);
    }

    public async Task<BedSummaryDto> SummaryAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QuerySingleAsync<BedSummaryDto>(@"SELECT
                (SELECT COUNT(*) FROM ipd.Ward WHERE FacilityId = @facilityId AND IsActive = 1) AS Wards,
                (SELECT COUNT(*) FROM ipd.Room r JOIN ipd.Ward w ON w.WardId = r.WardId WHERE w.FacilityId = @facilityId AND w.IsActive = 1 AND r.IsActive = 1 AND r.IsOpenBay = 0) AS Rooms,
                ISNULL(SUM(CASE WHEN b.Status <> 'INACTIVE' THEN 1 ELSE 0 END), 0) AS Beds,
                ISNULL(SUM(CASE WHEN b.Status <> 'INACTIVE' AND t.CountsInCensus = 1 THEN 1 ELSE 0 END), 0) AS CensusBeds,
                ISNULL(SUM(CASE WHEN b.Status <> 'INACTIVE' AND t.IsCritical = 1 THEN 1 ELSE 0 END), 0) AS CriticalBeds,
                ISNULL(SUM(CASE WHEN b.Status = 'MAINTENANCE' THEN 1 ELSE 0 END), 0) AS Maintenance,
                ISNULL(SUM(CASE WHEN b.Status = 'BLOCKED' THEN 1 ELSE 0 END), 0) AS Blocked,
                ISNULL(SUM(CASE WHEN b.Status = 'INACTIVE' THEN 1 ELSE 0 END), 0) AS Inactive
              FROM ipd.Bed b
              JOIN ipd.BedType t ON t.BedTypeId = b.BedTypeId
              JOIN ipd.Room r ON r.RoomId = b.RoomId
              JOIN ipd.Ward w ON w.WardId = r.WardId
             WHERE b.FacilityId = @facilityId AND w.IsActive = 1 AND r.IsActive = 1", new { facilityId });
    }
}
