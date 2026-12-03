using System.Text.Json.Serialization;

namespace Hmis.Api.Ipd;

internal static class Csv
{
    public static string[] Split(string? v) => string.IsNullOrWhiteSpace(v) ? Array.Empty<string>() : v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

// ---------------------------------------------------------------- buildings and floors

public sealed class BuildingDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public int SortOrder { get; set; }
    public bool Active { get; set; }
    public List<FloorDto> Floors { get; set; } = new();
}

public sealed class FloorDto
{
    public int Id { get; set; }
    public int BuildingId { get; set; }
    public int LevelNo { get; set; }
    public string Name { get; set; } = "";
    public bool Active { get; set; }
    public int WardCount { get; set; }
    public int BedCount { get; set; }
}

public sealed record BuildingEdit(string? Name, int? SortOrder, bool? Active);
public sealed record FloorEdit(int? BuildingId, int? LevelNo, string? Name, bool? Active);

// ---------------------------------------------------------------- nursing stations

public sealed class NursingStationDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public int? FloorId { get; set; }
    public string? FloorName { get; set; }
    public string? BuildingName { get; set; }
    public string? Phone { get; set; }
    public int? InchargeUserId { get; set; }
    public string? InchargeName { get; set; }
    public int? StoreId { get; set; }
    public string? StoreName { get; set; }
    public bool Active { get; set; }
    public int UserCount { get; set; }
    public int BedCount { get; set; }
    public string? WardNames { get; set; }
}

public sealed record NursingStationEdit(string? Name, int? FloorId, string? Phone, int? InchargeUserId, int? StoreId, bool? Active);

public sealed class NsUserDto
{
    public int UserId { get; set; }
    public string Username { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool Active { get; set; }
    public bool Assigned { get; set; }
    /// <summary>Works in every nursing station (set on the Users screen).</summary>
    public bool AllStations { get; set; }
}

public sealed record NsUsersEdit(int[]? UserIds);

/// <summary>The nursing stations one login works in (Users screen).</summary>
public sealed class UserStationsDto
{
    public bool AllStations { get; set; }
    public List<UserStationDto> Stations { get; set; } = new();
}

public sealed class UserStationDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? WardNames { get; set; }
    public bool Active { get; set; }
    public bool Assigned { get; set; }
    public bool IsIncharge { get; set; }
}

public sealed record UserStationsEdit(bool? AllStations, int[]? NursingStationIds);

/// <summary>A user or store to choose from (in-charge, ward store).</summary>
public sealed class PickDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Sub { get; set; }
}

// ---------------------------------------------------------------- bed types

public sealed class BedTypeDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string WardClassCode { get; set; } = "";
    public string? WardClassName { get; set; }
    public bool CountsInCensus { get; set; }
    public bool IsCritical { get; set; }
    public bool IsTransit { get; set; }
    public decimal? MinimumAdvance { get; set; }
    public string? Description { get; set; }
    public int SortOrder { get; set; }
    public bool Active { get; set; }
    public int BedCount { get; set; }
    public List<BedTypeChargeDto> Charges { get; set; } = new();
}

public sealed class BedTypeChargeDto
{
    public int BedTypeId { get; set; }
    public int ServiceId { get; set; }
    public string ServiceCode { get; set; } = "";
    public string ServiceName { get; set; } = "";
    public string ChargeWhen { get; set; } = "DAILY";
    public int SortOrder { get; set; }
    /// <summary>The price for this bed type's ward class, under the tariff asked for (else the hospital price).</summary>
    public decimal Price { get; set; }
    /// <summary>Where the price comes from: TARIFF_CLASS, TARIFF, HOSPITAL_CLASS or HOSPITAL.</summary>
    public string PriceFrom { get; set; } = "HOSPITAL";
    public bool ServiceActive { get; set; }
}

/// <summary>A service a bed type can charge, with its hospital price for each ward class.</summary>
public sealed class ChargeServiceDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string GroupCode { get; set; } = "";
    public string ChargeUnit { get; set; } = "EACH";
    public decimal Price { get; set; }
    public Dictionary<string, decimal> Rates { get; set; } = new();
}

public sealed record BedTypeChargeEdit(int? ServiceId, string? ChargeWhen);
public sealed record BedTypeEdit(string? Name, string? WardClassCode, bool? CountsInCensus, bool? IsCritical, bool? IsTransit, decimal? MinimumAdvance,
    string? Description, int? SortOrder, bool? Active, List<BedTypeChargeEdit>? Charges);

// ---------------------------------------------------------------- wards, rooms and beds

public sealed class WardDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public int FloorId { get; set; }
    public string FloorName { get; set; } = "";
    public int LevelNo { get; set; }
    public int BuildingId { get; set; }
    public string BuildingName { get; set; } = "";
    public string CategoryCode { get; set; } = "";
    public string GenderPolicy { get; set; } = "ANY";
    public string AgeGroup { get; set; } = "ALL";
    /// <summary>OPEN: beds stand in the ward itself (Ward > Bed). ROOMS: beds are in rooms (Ward > Room > Bed).</summary>
    public string BedLayout { get; set; } = "OPEN";
    public int? NursingStationId { get; set; }
    public string? NursingStationName { get; set; }
    public int? DefaultBedTypeId { get; set; }
    public string? DefaultBedTypeName { get; set; }
    public string? Phone { get; set; }
    public string? Remarks { get; set; }
    public int SortOrder { get; set; }
    public bool Active { get; set; }
    public int RoomCount { get; set; }
    public int BedCount { get; set; }
    public int CensusBeds { get; set; }
    public int ActiveBeds { get; set; }
    public int MaintenanceBeds { get; set; }
    public int BlockedBeds { get; set; }
    public List<WardDeptDto> Departments { get; set; } = new();
    public List<RoomDto>? Rooms { get; set; }
}

public sealed class WardDeptDto
{
    public int WardId { get; set; }
    public int DepartmentId { get; set; }
    public string Name { get; set; } = "";
    public bool IsPrimary { get; set; }
}

public sealed record WardEdit(string? Code, string? Name, int? FloorId, string? CategoryCode, string? GenderPolicy, string? AgeGroup, int? NursingStationId,
    int? DefaultBedTypeId, string? Phone, string? Remarks, int? SortOrder, bool? Active, int[]? DepartmentIds, int? PrimaryDepartmentId, string? BedLayout = null);

public sealed class RoomDto
{
    public int Id { get; set; }
    public int WardId { get; set; }
    public string RoomNo { get; set; } = "";
    /// <summary>The ward's open area (beds standing in the ward itself, no room). Not shown as a room.</summary>
    public bool IsOpenBay { get; set; }
    public bool IsIsolation { get; set; }
    /// <summary>Patients the room is for: 1 single, 2 twin sharing, 3 triple … Its beds are numbered after the room: 301 (single), 301-A, 301-B (sharing).
    /// Null for rooms made before (their beds keep WARD-ROOM-BED codes).</summary>
    public int? Occupancy { get; set; }
    public string[] Facilities { get; set; } = Array.Empty<string>();
    /// <summary>Filled by Dapper from the comma-separated column.</summary>
    [JsonIgnore] public string? FacilitiesCsv { set => Facilities = Csv.Split(value); }
    public string? Remarks { get; set; }
    public int SortOrder { get; set; }
    public bool Active { get; set; }
    public List<BedDto> Beds { get; set; } = new();
}

public sealed record RoomEdit(int? WardId, string? RoomNo, bool? IsIsolation, string[]? Facilities, string? Remarks, int? SortOrder, bool? Active,
    int? Occupancy = null, int? BedTypeId = null);

/// <summary>Many rooms at once: numbers From..To (with an optional prefix), each with the same number of beds.</summary>
public sealed record RoomsBulk(int? WardId, int? From, int? To, string? Prefix, int? BedsPerRoom, int? BedTypeId, string? LabelStyle,
    string[]? Facilities, bool? IsIsolation, int? Occupancy = null);

public sealed class BedDto
{
    public int Id { get; set; }
    public int RoomId { get; set; }
    public string Label { get; set; } = "";
    public string Code { get; set; } = "";
    public int BedTypeId { get; set; }
    public string BedTypeName { get; set; } = "";
    public bool CountsInCensus { get; set; }
    public bool IsCritical { get; set; }
    public string Status { get; set; } = "ACTIVE";
    public string? StatusReason { get; set; }
    public DateOnly? StatusTill { get; set; }
    public int? ParentBedId { get; set; }
    public string? ParentBedCode { get; set; }
    public string[] Equipment { get; set; } = Array.Empty<string>();
    [JsonIgnore] public string? EquipmentCsv { set => Equipment = Csv.Split(value); }
    public string? DeviceNo { get; set; }
    public int SortOrder { get; set; }
}

/// <summary>A bed in a room (RoomId), or standing in the ward itself with no room (RoomId empty, WardId given).</summary>
public sealed record BedEdit(int? RoomId, string? Label, int? BedTypeId, string? Status, string? StatusReason, DateOnly? StatusTill, int? ParentBedId,
    string[]? Equipment, string? DeviceNo, int? SortOrder, int? WardId = null);

/// <summary>More beds in one room, or in the ward itself (RoomId empty, WardId given); labels continue after the ones there
/// (LabelStyle LETTER: A, B, C … · NUMBER: 1, 2, 3 … · NUMBER2: 01, 02, 03 …).</summary>
public sealed record BedsBulk(int? RoomId, int? Count, int? BedTypeId, string? LabelStyle, int? WardId = null);

/// <summary>Bed counts for the whole unit (top of the wards screen).</summary>
public sealed class BedSummaryDto
{
    public int Wards { get; set; }
    public int Rooms { get; set; }
    public int Beds { get; set; }
    public int CensusBeds { get; set; }
    public int CriticalBeds { get; set; }
    public int Maintenance { get; set; }
    public int Blocked { get; set; }
    public int Inactive { get; set; }
}
