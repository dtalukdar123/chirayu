using System.Text.Json;

namespace Hmis.Api.Framework;

// ---------------------------------------------------------------- form design (stored as JSON)

/// <summary>A form design: sections of fields. Same shape as assets/fx.js.</summary>
public sealed class FormDef
{
    public List<SectionDef> Sections { get; set; } = new();
}

public sealed class SectionDef
{
    public string? Id { get; set; }
    public string? Title { get; set; }
    public List<FieldDef> Fields { get; set; } = new();
}

public sealed class OptionDef
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed class ShowIfDef
{
    public string? Key { get; set; }
    public string? Value { get; set; }
}

public sealed class FieldDef
{
    public string? Id { get; set; }
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string Type { get; set; } = "text";
    public int? W { get; set; }
    public bool? Required { get; set; }
    public string? Help { get; set; }
    public string? Placeholder { get; set; }
    public int? MaxLength { get; set; }
    public decimal? Min { get; set; }
    public decimal? Max { get; set; }
    public int? Decimals { get; set; }
    public string? Unit { get; set; }
    public string? List { get; set; }
    /// <summary>Code of a Studio data list (fx.DataList) the choices come from, instead of List or Options.</summary>
    public string? DataList { get; set; }
    /// <summary>Data name of another field whose value is passed to the data list as @parent (e.g. Department → Doctor).</summary>
    public string? ParentKey { get; set; }
    /// <summary>"Type and search" fields: more than one choice may be picked.</summary>
    public bool? Multiple { get; set; }
    /// <summary>"Type and search" fields: letters to type before searching (1 to 3).</summary>
    public int? MinChars { get; set; }
    public List<OptionDef>? Options { get; set; }
    public string? Formula { get; set; }
    public bool? NoFuture { get; set; }
    public bool? NoPast { get; set; }
    public bool? DefaultToday { get; set; }
    public ShowIfDef? ShowIf { get; set; }
    public bool? InList { get; set; }
    public bool? Searchable { get; set; }
    public string? Text { get; set; }
    public List<FieldDef>? Columns { get; set; }
}

/// <summary>A problem that stops a design from being published.</summary>
public sealed record DesignProblem(string? FieldId, string Message);

/// <summary>Thrown when a design cannot be published; the endpoint returns the list.</summary>
public sealed class DesignInvalid : Exception
{
    public IReadOnlyList<DesignProblem> Problems { get; }
    public DesignInvalid(IReadOnlyList<DesignProblem> problems) : base(problems[0].Message) => Problems = problems;
}

// ---------------------------------------------------------------- forms

/// <summary>ViewRoles and ModifyRoles: null = same as EntryRoles (who can add records); an empty list = every signed-in user.</summary>
public sealed record FormSave(string? Name, string? Description, string[]? EntryRoles, bool? Active, FormDef? Definition, string[]? PilotRoles = null,
    string[]? ViewRoles = null, string[]? ModifyRoles = null);

public sealed class FormListDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public int PublishedVersion { get; set; }
    public bool HasDraftChanges { get; set; }
    public string[] EntryRoles { get; set; } = Array.Empty<string>();
    /// <summary>null = same as EntryRoles.</summary>
    public string[]? ViewRoles { get; set; }
    /// <summary>null = same as EntryRoles.</summary>
    public string[]? ModifyRoles { get; set; }
    public string[] PilotRoles { get; set; } = Array.Empty<string>();
    public int ReleasedVersion { get; set; }
    public bool Active { get; set; }
    public int RecordCount { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

public sealed class FormDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public int PublishedVersion { get; set; }
    public bool HasDraftChanges { get; set; }
    public string[] EntryRoles { get; set; } = Array.Empty<string>();
    /// <summary>null = same as EntryRoles.</summary>
    public string[]? ViewRoles { get; set; }
    /// <summary>null = same as EntryRoles.</summary>
    public string[]? ModifyRoles { get; set; }
    public string[] PilotRoles { get; set; } = Array.Empty<string>();
    public int ReleasedVersion { get; set; }
    public bool Active { get; set; }
    public int RecordCount { get; set; }
    public FormDef Definition { get; set; } = new();
    public FormDef? PublishedDefinition { get; set; }
}

/// <summary>A published form, as the form screen needs it.</summary>
public sealed record FormRunDto(int Id, string Code, string Name, string? Description, int Version, FormDef Definition);

// ---------------------------------------------------------------- records

public sealed record RecordSave(int? RowVer, Dictionary<string, JsonElement>? Data);
public sealed record RecordCancel(string? Reason);

public sealed class RecordDto
{
    public long Id { get; set; }
    public string FormCode { get; set; } = "";
    public string RecordNo { get; set; } = "";
    public int FormVersion { get; set; }
    public string? Uhid { get; set; }
    public string? PatientName { get; set; }
    public string? Summary { get; set; }
    public string Status { get; set; } = "";
    public string? CancelReason { get; set; }
    public int RowVer { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public JsonElement? Data { get; set; }
}

// ---------------------------------------------------------------- menu

public sealed record ModuleSave(string? Name, string? Domain, string? Icon, string? Summary, int? Sort, bool? Active);
public sealed record MenuItemSave(string? Module, string? Group, string? Name, string? TargetType, int? FormId, string? Url, string[]? Roles, int? Sort, bool? Active, int? ReportId = null);
public sealed record HiddenEntry(string? Module, string? Screen);
public sealed record HiddenSave(HiddenEntry[]? Hidden);

public sealed class ModuleDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Domain { get; set; } = "";
    public string Icon { get; set; } = "";
    public string? Summary { get; set; }
    public int Sort { get; set; }
    public bool Active { get; set; }
    public int ItemCount { get; set; }
}

public sealed class MenuItemDto
{
    public int Id { get; set; }
    public string Module { get; set; } = "";
    public string Group { get; set; } = "";
    public string Name { get; set; } = "";
    public string TargetType { get; set; } = "";
    public int? FormId { get; set; }
    public string? FormCode { get; set; }
    public string? FormName { get; set; }
    public int? ReportId { get; set; }
    public string? ReportCode { get; set; }
    public string? ReportName { get; set; }
    public string? Url { get; set; }
    public string[] Roles { get; set; } = Array.Empty<string>();
    public int Sort { get; set; }
    public bool Active { get; set; }
}

/// <summary>What every signed-in user's menu needs (see menuOverlay in assets/hmis.js).</summary>
public sealed record MenuOverlay(IEnumerable<object> Modules, IEnumerable<object> Items, IEnumerable<HiddenEntry> Hidden);

public sealed record MenuAdmin(IEnumerable<ModuleDto> Modules, IEnumerable<MenuItemDto> Items, IEnumerable<HiddenEntry> Hidden, string[] Domains, string[] Icons);

public sealed record CodeName(string Code, string Name);
public sealed record ListType(string Type, string Name);
public sealed record DoctorPick(int Id, string Name, string? DepartmentName);

// ---------------------------------------------------------------- tracking and versions

public sealed record HistoryItem(DateTime At, string By, string Action, string? Reason, JsonElement? OldValues, JsonElement? NewValues);
public sealed record RecordHistoryDto(RecordDto Current, IReadOnlyList<HistoryItem> Entries);
public sealed class FormVersionDto
{
    public int Version { get; set; }
    public DateTime PublishedAt { get; set; }
    public string PublishedBy { get; set; } = "";
}
