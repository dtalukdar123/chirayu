namespace Hmis.Api.Staff;

// ------------------------------------------------------------------ employees

/// <summary>Photo: a data URL ("data:image/jpeg;base64,...") to set it, "" to remove it, null to keep it.</summary>
public sealed record EmployeeEdit(
    string? Title, string? FirstName, string? MiddleName, string? LastName, string? Gender, DateOnly? Dob,
    string? Mobile, string? Email, int? DepartmentId, string? DesignationCode, string? StaffCategoryCode,
    string? EmploymentTypeCode, DateOnly? DateOfJoining, DateOnly? DateOfLeaving, int? ReportsToId, bool? Active, string? Photo,
    // change 119: personal details, address, emergency contact (null = keep what is saved, when Details is false)
    bool Details = false, string? FatherName = null, string? SpouseName = null, string? MaritalCode = null, string? BloodCode = null, string? Qualification = null,
    string? PersonalEmail = null, string? AltMobile = null, string? AddrLine = null, string? AddrCity = null, string? AddrStateCode = null, string? AddrPin = null,
    bool PermSame = true, string? PermLine = null, string? PermCity = null, string? PermStateCode = null, string? PermPin = null,
    string? EmergName = null, string? EmergRelationCode = null, string? EmergPhone = null);

public sealed class EmployeeDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string? Title { get; set; }
    public string FirstName { get; set; } = "";
    public string? MiddleName { get; set; }
    public string? LastName { get; set; }
    public string Name { get; set; } = "";
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
    public string? Mobile { get; set; }
    public string? Email { get; set; }
    public int DepartmentId { get; set; }
    public string DepartmentName { get; set; } = "";
    public string? DesignationCode { get; set; }
    public string? Designation { get; set; }
    public string? StaffCategoryCode { get; set; }
    public string? EmploymentTypeCode { get; set; }
    public DateOnly? DateOfJoining { get; set; }
    public DateOnly? DateOfLeaving { get; set; }
    public int? ReportsToId { get; set; }
    public string? ReportsToName { get; set; }
    public bool HasPhoto { get; set; }
    public bool Active { get; set; }
    public int? UserId { get; set; }
    public string? Username { get; set; }
    public int? DoctorId { get; set; }
    public string? DoctorCode { get; set; }
    // change 119
    public string? FatherName { get; set; }
    public string? SpouseName { get; set; }
    public string? MaritalCode { get; set; }
    public string? BloodCode { get; set; }
    public string? Qualification { get; set; }
    public string? PersonalEmail { get; set; }
    public string? AltMobile { get; set; }
    public string? AddrLine { get; set; }
    public string? AddrCity { get; set; }
    public string? AddrStateCode { get; set; }
    public string? AddrPin { get; set; }
    public bool PermSame { get; set; } = true;
    public string? PermLine { get; set; }
    public string? PermCity { get; set; }
    public string? PermStateCode { get; set; }
    public string? PermPin { get; set; }
    public string? EmergName { get; set; }
    public string? EmergRelationCode { get; set; }
    public string? EmergPhone { get; set; }
    /// <summary>Only on a single record: the photo as a data URL.</summary>
    public string? Photo { get; set; }
}

internal sealed class EmployeePhotoRow
{
    public string? PhotoContentType { get; set; }
    public byte[]? PhotoData { get; set; }
}

// ------------------------------------------------------------------ users

/// <summary>LinkType: EMPLOYEE, DOCTOR or NONE.</summary>
public sealed record UserEdit(
    string? Username, string? DisplayName, string? Email, string? Mobile,
    string? LinkType, int? EmployeeId, int? DoctorId, string[]? Roles, bool? Active);

public sealed class UserDto
{
    public int Id { get; set; }
    public string Username { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? Email { get; set; }
    public string? Mobile { get; set; }
    public bool Active { get; set; }
    public bool Locked { get; set; }
    public bool MustChangePassword { get; set; }
    public bool HasPassword { get; set; }
    public DateTime? LastLoginAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public int? EmployeeId { get; set; }
    public string? EmployeeCode { get; set; }
    public string? EmployeeName { get; set; }
    public int? DoctorId { get; set; }
    public string? DoctorCode { get; set; }
    public string? DoctorName { get; set; }
    public string[] Roles { get; set; } = Array.Empty<string>();
}

internal sealed class UserRoleRow
{
    public int UserId { get; set; }
    public string Code { get; set; } = "";
}

public sealed class RoleDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool IsSystem { get; set; }
    public bool Active { get; set; }
    /// <summary>Largest discount % this role may give without approval (bill.DiscountLimit); null = none set.</summary>
    public decimal? DiscountLimit { get; set; }
    /// <summary>Payer types the role may choose at registration (change 058); empty = all of them.</summary>
    public string[] PayerTypes { get; set; } = Array.Empty<string>();
    public int UserCount { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public string[] Permissions { get; set; } = Array.Empty<string>();
    /// <summary>Menu screens ticked for the role ("module/screen name"). Used only when ScreensSet.</summary>
    public string[] Screens { get; set; } = Array.Empty<string>();
    /// <summary>False until the role's screens are saved once; until then the menu follows its permissions.</summary>
    public bool ScreensSet { get; set; }
    /// <summary>What the role may do on each ticked screen: "V", "C", "M" letters (change 057); null = saved before that change.</summary>
    public Dictionary<string, string?> Access { get; set; } = new();
    /// <summary>Only on a single role: the logins that hold it.</summary>
    public RoleUserDto[]? Users { get; set; }
}

public sealed class RoleUserDto
{
    public int Id { get; set; }
    public string Username { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool Active { get; set; }
}

public sealed class PermissionDto
{
    public string Code { get; set; } = "";
    public string Module { get; set; } = "";
    public string Name { get; set; } = "";
    public int SortOrder { get; set; }
    /// <summary>Screen the task belongs to (sec.Screen), or null for "Other permissions".</summary>
    public string? ScreenCode { get; set; }
    public string? ScreenName { get; set; }
    /// <summary>View, Modify, Create or Action.</summary>
    public string? Level { get; set; }
    public int ScreenSort { get; set; }
}

/// <summary>Role save. The code is made from the name when the role is created and never changes.</summary>
/// <summary>Screens: the menu screens ticked; null leaves them as they are.</summary>
/// <summary>PayerTypes: payer types it may choose at registration; empty = all; null = unchanged.</summary>
/// <summary>Access: the screens ticked with what the role may do on each (V view, C create, M modify). When given it replaces Screens.</summary>
public sealed record RoleEdit(string? Name, string? Description, bool? Active, decimal? DiscountLimit, string[]? Permissions, string[]? Screens = null,
    RoleScreenAccess[]? Access = null, string[]? PayerTypes = null);
public sealed record RoleScreenAccess(string? Key, string? Levels);

internal sealed class RolePermRow
{
    public int RoleId { get; set; }
    public string PermissionCode { get; set; } = "";
}

/// <summary>Returned when a login is created or its password reset. The temporary password is shown once and never stored in clear.</summary>
public sealed record UserWithPassword(UserDto User, string TemporaryPassword);

internal sealed class LinkCheckRow
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Active { get; set; }
    public int? EmployeeId { get; set; }
    public int? UserId { get; set; }
    public string? OtherUsername { get; set; }
}
