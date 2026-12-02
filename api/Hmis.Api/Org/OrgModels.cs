namespace Hmis.Api.Org;

/// <summary>The organisation (one row): names, tax numbers, address and whether a logo is set.</summary>
public sealed class OrganisationDto
{
    public string LegalName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string ShortName { get; set; } = "";
    public string? Tagline { get; set; }
    public string? EntityType { get; set; }
    public string? Cin { get; set; }
    public string? Pan { get; set; }
    public string? Tan { get; set; }
    public string? Gstin { get; set; }
    public string? AddressLine { get; set; }
    public string? City { get; set; }
    public string? StateCode { get; set; }
    public string? Pin { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? Website { get; set; }
    public string? PrintFooter { get; set; }
    public bool HasLogo { get; set; }
    public bool HasMark { get; set; }
    public int LogoVersion { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

public sealed record OrganisationEdit(
    string? LegalName, string? DisplayName, string? ShortName, string? Tagline, string? EntityType,
    string? Cin, string? Pan, string? Tan, string? Gstin,
    string? AddressLine, string? City, string? StateCode, string? Pin, string? Phone, string? Email, string? Website, string? PrintFooter);

/// <summary>A picture as a data URL ("data:image/png;base64,..."); null or empty removes it. Kind: LOGO (full logo) or MARK (square mark).</summary>
public sealed record LogoEdit(string? Kind, string? Data);

/// <summary>What every screen (and the sign-in page) needs to show the organisation: names and logos as data URLs.</summary>
public sealed class BrandingDto
{
    public string DisplayName { get; set; } = "";
    public string ShortName { get; set; } = "";
    public string LegalName { get; set; } = "";
    public string? Tagline { get; set; }
    public string? PrintFooter { get; set; }
    public int LogoVersion { get; set; }
    public string? Logo { get; set; }
    public string? Mark { get; set; }
    /// <summary>The active units / locations, for the location picker on the sign-in page.</summary>
    public List<LoginUnitDto> Units { get; set; } = new();
    /// <summary>A notice every screen shows (setting Demo:Notice), e.g. that this is a demo server; null when not set.</summary>
    public string? Notice { get; set; }
}

/// <summary>A location as the sign-in page shows it (no sign-in needed: names only).</summary>
public sealed class LoginUnitDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? ShortName { get; set; }
    public string? City { get; set; }
    public string? UnitType { get; set; }
}

/// <summary>A unit / location of the organisation (stored in core.Facility).</summary>
public sealed class UnitDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? ShortName { get; set; }
    public string? UnitType { get; set; }
    public int? ParentId { get; set; }
    public string? ParentName { get; set; }
    public string? AddressLine { get; set; }
    public string? City { get; set; }
    public string? StateCode { get; set; }
    public string? Pin { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? Website { get; set; }
    public string? Gstin { get; set; }
    public string? LicenceNumber { get; set; }
    public string? NabhNo { get; set; }
    public string? NablNo { get; set; }
    public string? DrugLicenceNo { get; set; }
    public string? RohiniId { get; set; }
    public int? BedCount { get; set; }
    public string UhidPrefix { get; set; } = "";
    public string? PrintLine { get; set; }
    public int SortOrder { get; set; }
    public bool Active { get; set; }
    public bool HasLogo { get; set; }
    public int LogoVersion { get; set; }
    public int UserCount { get; set; }
    public int PatientCount { get; set; }
}

public sealed record UnitEdit(
    string? Name, string? ShortName, string? UnitType, int? ParentId, string? UhidPrefix,
    string? AddressLine, string? City, string? StateCode, string? Pin, string? Phone, string? Email, string? Website,
    string? Gstin, string? LicenceNumber, string? NabhNo, string? NablNo, string? DrugLicenceNo, string? RohiniId,
    int? BedCount, string? PrintLine, int? SortOrder, bool? Active);

/// <summary>A unit the signed-in user can work in, with what prints need (address, licences, its own logo if it has one).</summary>
public sealed class MyUnitDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? ShortName { get; set; }
    public string? UnitType { get; set; }
    public string? AddressLine { get; set; }
    public string? City { get; set; }
    public string? StateCode { get; set; }
    public string? Pin { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? Website { get; set; }
    public string? Gstin { get; set; }
    public string? LicenceNumber { get; set; }
    public string? NabhNo { get; set; }
    public string? NablNo { get; set; }
    public string? DrugLicenceNo { get; set; }
    public string? PrintLine { get; set; }
    public bool Current { get; set; }
    public int LogoVersion { get; set; }
    public string? Logo { get; set; }
}

public sealed class UserUnitDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? ParentName { get; set; }
    public bool Active { get; set; }
    public bool Assigned { get; set; }
    public bool IsDefault { get; set; }
}

public sealed record UserUnitsEdit(int[]? FacilityIds, int? DefaultFacilityId);
public sealed record SwitchUnitRequest(int? FacilityId);
