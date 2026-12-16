namespace Hmis.Api.Assets;

// ================================================================ Asset Management (change 039)

public sealed class VerticalDto
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public int Sort { get; set; }
    public bool Active { get; set; } = true;
    public int Assets { get; set; }
    public int OpenTickets { get; set; }
}

public sealed class AssetCategoryDto
{
    public int Id { get; set; }
    public string VerticalCode { get; set; } = "";
    public string? VerticalName { get; set; }
    public string Name { get; set; } = "";
    public int? PpmMonths { get; set; }
    public int? LifeYears { get; set; }
    public string Criticality { get; set; } = "MEDIUM";
    public bool Active { get; set; } = true;
    public int Assets { get; set; }
}

/// <summary>A name an asset of a category can have (change 062), e.g. Patient monitor → Multipara patient monitor.</summary>
public sealed class AssetNameDto
{
    public int Id { get; set; }
    public int CategoryId { get; set; }
    public string Name { get; set; } = "";
    public bool Active { get; set; } = true;
    public int Assets { get; set; }
}

public sealed record AssetNameEdit(int? CategoryId, string? Name, bool? Active);

public sealed class AssetDto
{
    public long Id { get; set; }
    public string AssetNo { get; set; } = "";
    public int CategoryId { get; set; }
    public string? CategoryName { get; set; }
    public string? VerticalCode { get; set; }
    public string? VerticalName { get; set; }
    public string Name { get; set; } = "";
    /// <summary>What the equipment is, e.g. Multipara patient monitor (change 063); the name is made from the category and a number.</summary>
    public string? TypeName { get; set; }
    public string? Make { get; set; }
    public string? Model { get; set; }
    public string? SerialNo { get; set; }
    public string? TagNo { get; set; }
    public int? ItemId { get; set; }
    public string? ItemName { get; set; }
    public long? StockTxnId { get; set; }
    public string? StockRefNo { get; set; }
    public int? DepartmentId { get; set; }
    public string? DepartmentName { get; set; }
    public string? Location { get; set; }
    public string? Custodian { get; set; }
    public string Status { get; set; } = "IN_USE";
    public string Criticality { get; set; } = "MEDIUM";
    public DateOnly? PurchaseDate { get; set; }
    public DateOnly? InstallDate { get; set; }
    public decimal? Cost { get; set; }
    public int? SupplierId { get; set; }
    public string? SupplierName { get; set; }
    public DateOnly? WarrantyTill { get; set; }
    public string ContractType { get; set; } = "NONE";
    public int? ContractVendorId { get; set; }
    public string? ContractVendorName { get; set; }
    public string? ContractNo { get; set; }
    public DateOnly? ContractFrom { get; set; }
    public DateOnly? ContractTill { get; set; }
    public decimal? ContractCost { get; set; }
    public int? PpmMonths { get; set; }
    public DateOnly? LastPpmDate { get; set; }
    public DateOnly? NextPpmDue { get; set; }
    public string? Remarks { get; set; }
    public int OpenTickets { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public List<AssetEventDto>? Events { get; set; }
    public List<TicketListRow>? Tickets { get; set; }
    public decimal? SparesValue { get; set; }
    /// <summary>A part or accessory: the main asset it belongs to (change 059).</summary>
    public long? ParentAssetId { get; set; }
    public string? ParentAssetNo { get; set; }
    public string? ParentName { get; set; }
    /// <summary>The store it is kept in while "In store".</summary>
    public int? StoreId { get; set; }
    public string? StoreName { get; set; }
    public int PartCount { get; set; }
    /// <summary>On load: its parts and accessories. On save: the full list wanted (null = leave the parts as they are).</summary>
    public List<AssetPart>? Parts { get; set; }
}

public sealed record AssetEventDto(DateTime At, string Kind, string Text, long? TicketId, string By);
public sealed record AssetMove(int? DepartmentId, string? Location, string? Custodian, string? Status, string? Note, int? StoreId = null);

/// <summary>A part or accessory of an asset. Id null = a new one; Qty makes that many (new ones only).</summary>
public sealed class AssetPart
{
    public long? Id { get; set; }
    public string? AssetNo { get; set; }
    public string? Name { get; set; }
    public string? Make { get; set; }
    public string? Model { get; set; }
    public string? SerialNo { get; set; }
    public string? Status { get; set; }
    public int? Qty { get; set; }
}

/// <summary>Issue assets from a store to a department (Kind ISSUE), or take them back into a store (RETURN).</summary>
public sealed record AssetIssueNew(long[]? AssetIds, int? DepartmentId, string? Location, string? Custodian, string? ReceivedBy, DateOnly? IssuedOn, string? Note, int? StoreId);
public sealed class AssetIssueDto
{
    public long Id { get; set; }
    public string IssueNo { get; set; } = "";
    public string Kind { get; set; } = "";
    public int? StoreId { get; set; }
    public string? StoreName { get; set; }
    public int? DepartmentId { get; set; }
    public string? DepartmentName { get; set; }
    public string? Location { get; set; }
    public string? Custodian { get; set; }
    public string? ReceivedBy { get; set; }
    public DateOnly IssuedOn { get; set; }
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public int Assets { get; set; }
    public List<AssetIssueLineDto>? Lines { get; set; }
}
public sealed record AssetIssueLineDto(long AssetId, string AssetNo, string Name, string? Make, string? Model, string? SerialNo, string? ParentAssetNo, string? CategoryName);
public sealed record AssetLookupRow(long Id, string AssetNo, string Name, string? SerialNo, string? CategoryName, string VerticalCode, string? DepartmentName, string? Location, string Status, int? DepartmentId);

/// <summary>A unit received into Stores of an item marked as an asset, still to be put in the register.</summary>
public sealed record IntakeRow(long TxnId, DateTime TxnAt, string RefNo, string StoreName, int ItemId, string ItemName, string? ManufacturerName, int CategoryId, string CategoryName,
    decimal Received, int Registered, decimal UnitCost, string? BatchNo);
public sealed record AssetItemRow(int ItemId, string ItemCode, string ItemName, int? CategoryId, string? CategoryName, int Registered);
public sealed record AssetItemEdit(int ItemId, int? CategoryId);

// ================================================================ Complaints & Maintenance

public sealed class TicketNew
{
    public string? Kind { get; set; }             // BREAKDOWN or SERVICE (PPM jobs are made by the system)
    public string? VerticalCode { get; set; }
    public long? AssetId { get; set; }
    public int? DepartmentId { get; set; }
    public string? Location { get; set; }
    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? Priority { get; set; }
    public string? ContactPhone { get; set; }
    public bool AssetDown { get; set; }
}

public sealed class TicketAction
{
    public string Action { get; set; } = "";     // take, assign, start, hold, note, resolve, close, reopen, cancel, priority
    public string? To { get; set; }
    public string? Text { get; set; }
    public string? Cause { get; set; }
    public bool? ByVendor { get; set; }
    public string? VendorCallNo { get; set; }
    public decimal? LabourCost { get; set; }
    public int? Rating { get; set; }
    public string? Priority { get; set; }
}

public sealed record PartIssue(int? StoreId, int? ItemId, decimal? Qty);

public sealed class TicketListRow
{
    public long Id { get; set; }
    public string TicketNo { get; set; } = "";
    public string Kind { get; set; } = "";
    public string VerticalCode { get; set; } = "";
    public string? VerticalName { get; set; }
    public long? AssetId { get; set; }
    public string? AssetNo { get; set; }
    public string? AssetName { get; set; }
    public string? DepartmentName { get; set; }
    public string? Location { get; set; }
    public string Title { get; set; } = "";
    public string Priority { get; set; } = "P3";
    public string Status { get; set; } = "";
    public bool AssetDown { get; set; }
    public string RaisedBy { get; set; } = "";
    public string? RaisedByName { get; set; }
    public DateTime RaisedAt { get; set; }
    public string? AssignedTo { get; set; }
    public string? AssignedName { get; set; }
    public DateTime RespondBy { get; set; }
    public DateTime ResolveBy { get; set; }
    public DateTime? RespondedAt { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public bool Late { get; set; }                // past its resolution time (or resolved after it)
    public DateOnly? PpmDue { get; set; }
}

public sealed class TicketDto
{
    public long Id { get; set; }
    public string TicketNo { get; set; } = "";
    public string Kind { get; set; } = "";
    public string VerticalCode { get; set; } = "";
    public string? VerticalName { get; set; }
    public long? AssetId { get; set; }
    public string? AssetNo { get; set; }
    public string? AssetName { get; set; }
    public string? AssetStatus { get; set; }
    public string? ContractType { get; set; }
    public string? ContractVendorName { get; set; }
    public DateOnly? ContractTill { get; set; }
    public DateOnly? WarrantyTill { get; set; }
    public int? DepartmentId { get; set; }
    public string? DepartmentName { get; set; }
    public string? Location { get; set; }
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public string Priority { get; set; } = "P3";
    public string Status { get; set; } = "";
    public string? HoldReason { get; set; }
    public bool AssetDown { get; set; }
    public string RaisedBy { get; set; } = "";
    public string? RaisedByName { get; set; }
    public DateTime RaisedAt { get; set; }
    public string? ContactPhone { get; set; }
    public string? AssignedTo { get; set; }
    public string? AssignedName { get; set; }
    public DateTime? AssignedAt { get; set; }
    public DateTime? RespondedAt { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public string? ResolvedBy { get; set; }
    public string? Resolution { get; set; }
    public string? Cause { get; set; }
    public bool ByVendor { get; set; }
    public string? VendorCallNo { get; set; }
    public decimal? LabourCost { get; set; }
    public DateTime? ClosedAt { get; set; }
    public string? ClosedBy { get; set; }
    public int? Rating { get; set; }
    public string? Feedback { get; set; }
    public DateTime RespondBy { get; set; }
    public DateTime ResolveBy { get; set; }
    public DateOnly? PpmDue { get; set; }
    public List<TicketEventDto> Events { get; set; } = new();
    public List<TicketPartDto> Parts { get; set; } = new();
    public string[] Can { get; set; } = Array.Empty<string>();   // what this user may do now
}

public sealed record TicketEventDto(DateTime At, string Kind, string Text, string By, string? ByName);
public sealed record TicketPartDto(long Id, string StoreName, string ItemName, decimal Qty, string? Uom, decimal Value, DateTime IssuedAt, string IssuedBy);
public sealed record SlaRow(string VerticalCode, string Priority, int RespondMinutes, int ResolveMinutes);
public sealed record TeamRow(string VerticalCode, int UserId, string Username, string DisplayName, bool IsLead);
public sealed record TeamEdit(string VerticalCode, List<TeamMemberEdit> Members);
public sealed record TeamMemberEdit(int UserId, bool IsLead);
public sealed record PersonRow(int UserId, string Username, string DisplayName, int Open);
