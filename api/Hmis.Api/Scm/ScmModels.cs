namespace Hmis.Api.Scm;

// ------------------------------------------------------------------ stores

public sealed class StoreDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string StoreType { get; set; } = "";
    public int? DepartmentId { get; set; }
    public string? DepartmentName { get; set; }
    public int? IndentToStoreId { get; set; }
    public string? IndentToStoreName { get; set; }
    public bool CanReceivePurchase { get; set; }
    public bool IsSaleCounter { get; set; }
    public string? Location { get; set; }
    public bool Active { get; set; }
    public int UserCount { get; set; }
}

public sealed record StoreEdit(string? Name, string? StoreType, int? DepartmentId, int? IndentToStoreId, bool? CanReceivePurchase,
    bool? IsSaleCounter, string? Location, bool? Active);

public sealed class StoreUserDto
{
    public int UserId { get; set; }
    public string Username { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool Assigned { get; set; }
    public bool Active { get; set; }
}

public sealed record StoreUsersEdit(List<int>? UserIds);

// ------------------------------------------------------------------ categories, manufacturers

public sealed class CategoryDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string ItemType { get; set; } = "";
    public bool BatchControl { get; set; }
    public bool ExpiryControl { get; set; }
    public decimal? GstPercent { get; set; }
    public bool Active { get; set; }
    public int ItemCount { get; set; }
}

public sealed record CategoryEdit(string? Name, string? ItemType, bool? BatchControl, bool? ExpiryControl, decimal? GstPercent, bool? Active);

public sealed class ManufacturerDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Active { get; set; }
    public int ItemCount { get; set; }
}

public sealed record ManufacturerEdit(string? Name, bool? Active);

// ------------------------------------------------------------------ items

public sealed class ItemDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? GenericName { get; set; }
    public int CategoryId { get; set; }
    public string CategoryName { get; set; } = "";
    public string ItemType { get; set; } = "";
    public int? ManufacturerId { get; set; }
    public string? ManufacturerName { get; set; }
    public int? DrugId { get; set; }
    public string? DrugName { get; set; }
    public string? HsnCode { get; set; }
    public decimal GstPercent { get; set; }
    public string PurchaseUom { get; set; } = "";
    public int PackSize { get; set; }
    public string IssueUom { get; set; } = "";
    public bool BatchControl { get; set; }
    public bool ExpiryControl { get; set; }
    public string? ScheduleCode { get; set; }
    public bool IsColdChain { get; set; }
    public bool IsSaleable { get; set; }
    public decimal? ReorderLevel { get; set; }
    public decimal? MinLevel { get; set; }
    public decimal? MaxLevel { get; set; }
    public string? Remarks { get; set; }
    public bool Active { get; set; }
    public decimal StockQty { get; set; }      // all stores, issue units
    // change 020
    public int? GenericId { get; set; }
    public string? FormCode { get; set; }
    public string? ManualCode { get; set; }
    public string? Strength { get; set; }
    public string? RouteCode { get; set; }
    public string ItemStatus { get; set; } = "ACTIVE";
    public string? BrandType { get; set; }
    public string SalePriceBasis { get; set; } = "MRP";
    public decimal? MarginPercent { get; set; }
    public decimal? OpDiscountPercent { get; set; }
    public decimal? IpDiscountPercent { get; set; }
    public string StorageType { get; set; } = "NORMAL";
    public int? OrderMultiple { get; set; }
    public int? MinShelfLifeDays { get; set; }
    public int? SaleBlockDays { get; set; }
    public bool IsReturnable { get; set; }
    public string? BillHeadCode { get; set; }
    public string? GlCode { get; set; }
    public bool IsDpco { get; set; }
    public decimal? DpcoCeilingPrice { get; set; }
    public string? DpcoNotificationNo { get; set; }
    public DateOnly? DpcoNotificationDate { get; set; }
    public string? AbcClass { get; set; }
    public string? VedClass { get; set; }
    public string? RiskLevel { get; set; }
    public string? AwareCategory { get; set; }
    /// <summary>Yes / no properties, comma separated: see ScmService.Flags.</summary>
    public string? Flags { get; set; }
    // change 021
    public int? ItemGroupId { get; set; }
    public string? ItemGroupPath { get; set; }
    public List<ItemStoreLevelDto>? StoreLevels { get; set; }
}

public sealed class ItemStoreLevelDto
{
    public int StoreId { get; set; }
    public string StoreName { get; set; } = "";
    public decimal? ReorderLevel { get; set; }
    public decimal? MinLevel { get; set; }
    public decimal? MaxLevel { get; set; }
    public string? RackNo { get; set; }
    public decimal? SafetyStock { get; set; }
    public decimal StockQty { get; set; }
}

public sealed record ItemStoreLevelInput(int StoreId, decimal? ReorderLevel, decimal? MinLevel, decimal? MaxLevel, string? RackNo, decimal? SafetyStock);

public sealed record ItemEdit(string? Name, string? GenericName, int? CategoryId, int? ManufacturerId, string? ManufacturerName, int? DrugId,
    string? HsnCode, decimal? GstPercent, string? PurchaseUom, int? PackSize, string? IssueUom, bool? BatchControl, bool? ExpiryControl,
    string? ScheduleCode, bool? IsColdChain, bool? IsSaleable, decimal? ReorderLevel, decimal? MinLevel, decimal? MaxLevel, string? Remarks,
    bool? Active, List<ItemStoreLevelInput>? StoreLevels,
    int? GenericId, string? FormCode, string? ManualCode, string? Strength, string? RouteCode, string? ItemStatus, string? BrandType,
    string? SalePriceBasis, decimal? MarginPercent, decimal? OpDiscountPercent, decimal? IpDiscountPercent, string? StorageType, int? OrderMultiple,
    int? MinShelfLifeDays, int? SaleBlockDays, bool? IsReturnable, string? BillHeadCode, string? GlCode, bool? IsDpco, decimal? DpcoCeilingPrice,
    string? DpcoNotificationNo, DateOnly? DpcoNotificationDate, string? AbcClass, string? VedClass, string? RiskLevel, string? AwareCategory, List<string>? Flags,
    int? ItemGroupId);

// ------------------------------------------------------------------ item groups (up to four levels)

public sealed class ItemGroupDto
{
    public int Id { get; set; }
    public int? ParentId { get; set; }
    public int Level { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";       // Pharmacy › Medicines › Antibiotics
    public int SortOrder { get; set; }
    public bool Active { get; set; }
    public int ChildCount { get; set; }
    public int ItemCount { get; set; }
}

public sealed record ItemGroupEdit(int? ParentId, string? Name, int? SortOrder, bool? Active);

// ------------------------------------------------------------------ generics (compositions)

public sealed class GenericDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? TherapeuticClass { get; set; }
    public string? HsnCode { get; set; }
    public decimal? GstPercent { get; set; }
    public string? ScheduleCode { get; set; }
    public bool IsRestrictedAntibiotic { get; set; }
    public string? AwareCategory { get; set; }
    public bool Active { get; set; }
    public int ItemCount { get; set; }
}

public sealed record GenericEdit(string? Name, string? TherapeuticClass, string? HsnCode, decimal? GstPercent, string? ScheduleCode,
    bool? IsRestrictedAntibiotic, string? AwareCategory, bool? Active);

// ------------------------------------------------------------------ vendors

public sealed class VendorDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? VendorType { get; set; }
    public string? Gstin { get; set; }
    public string? Pan { get; set; }
    public string? AddressLine { get; set; }
    public string? City { get; set; }
    public string? StateCode { get; set; }
    public string? Pin { get; set; }
    public string? ContactPerson { get; set; }
    public string? Mobile { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? DrugLicenceNo { get; set; }
    public DateOnly? DrugLicenceValidTill { get; set; }
    public int? CreditDays { get; set; }
    public string? PaymentTerms { get; set; }
    public string? BankName { get; set; }
    public string? BankAccountNo { get; set; }
    public string? BankIfsc { get; set; }
    public string? Remarks { get; set; }
    public bool Active { get; set; }
}

public sealed record VendorEdit(string? Name, string? VendorType, string? Gstin, string? Pan, string? AddressLine, string? City, string? StateCode,
    string? Pin, string? ContactPerson, string? Mobile, string? Phone, string? Email, string? DrugLicenceNo, DateOnly? DrugLicenceValidTill,
    int? CreditDays, string? PaymentTerms, string? BankName, string? BankAccountNo, string? BankIfsc, string? Remarks, bool? Active);

// ------------------------------------------------------------------ PO approval levels

public sealed class PoLevelDto
{
    public int Id { get; set; }
    public int LevelNo { get; set; }
    public string Name { get; set; } = "";
    public string RoleCode { get; set; } = "";
    public string? RoleName { get; set; }
    public decimal FromAmount { get; set; }
    public bool Active { get; set; }
}

public sealed class RoleOption
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed record PoLevelInput(string? Name, string? RoleCode, decimal? FromAmount, bool? Active);
public sealed record PoLevelsEdit(List<PoLevelInput>? Levels);

// ------------------------------------------------------------------ stock

public sealed class StockRow
{
    public int ItemId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? GenericName { get; set; }
    public string CategoryName { get; set; } = "";
    public string IssueUom { get; set; } = "";
    public string PurchaseUom { get; set; } = "";
    public int PackSize { get; set; }
    public decimal Qty { get; set; }
    public decimal CostValue { get; set; }
    public decimal MrpValue { get; set; }
    public int Batches { get; set; }
    public DateOnly? NearestExpiry { get; set; }
    public decimal? ReorderLevel { get; set; }
    public decimal? MinLevel { get; set; }
    public decimal? MaxLevel { get; set; }
    public string? RackNo { get; set; }
}

public sealed class BatchDto
{
    public long BatchId { get; set; }
    public int StoreId { get; set; }
    public string StoreName { get; set; } = "";
    public int ItemId { get; set; }
    public string BatchNo { get; set; } = "";
    public DateOnly? ExpiryDate { get; set; }
    public decimal UnitMrp { get; set; }
    public decimal UnitCost { get; set; }
    public decimal Qty { get; set; }
}

public sealed class LedgerRow
{
    public long TxnId { get; set; }
    public DateTime TxnAt { get; set; }
    public string TxnType { get; set; } = "";
    public string RefType { get; set; } = "";
    public long RefId { get; set; }
    public string RefNo { get; set; } = "";
    public string BatchNo { get; set; } = "";
    public DateOnly? ExpiryDate { get; set; }
    public decimal QtyIn { get; set; }
    public decimal QtyOut { get; set; }
    public decimal UnitCost { get; set; }
    public decimal BalanceAfter { get; set; }
    public string CreatedBy { get; set; } = "";
}

// ------------------------------------------------------------------ opening stock

/// <summary>Qty in issue units; rates per purchase pack, as printed on the pack.</summary>
public sealed record OpeningLineInput(int? ItemId, string? BatchNo, DateOnly? ExpiryDate, decimal? Qty, decimal? PackCost, decimal? PackMrp);
public sealed record OpeningRequest(int? StoreId, DateOnly? EntryDate, string? Remarks, List<OpeningLineInput>? Lines);

public sealed class StockEntryDto
{
    public long Id { get; set; }
    public string EntryNo { get; set; } = "";
    public int StoreId { get; set; }
    public string StoreName { get; set; } = "";
    public string EntryType { get; set; } = "";
    public DateOnly EntryDate { get; set; }
    public string? Remarks { get; set; }
    public decimal TotalValue { get; set; }
    public int LineCount { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public List<StockEntryLineDto>? Lines { get; set; }
}

public sealed class StockEntryLineDto
{
    public int LineNo { get; set; }
    public int ItemId { get; set; }
    public string ItemCode { get; set; } = "";
    public string ItemName { get; set; } = "";
    public string IssueUom { get; set; } = "";
    public int PackSize { get; set; }
    public string BatchNo { get; set; } = "";
    public DateOnly? ExpiryDate { get; set; }
    public decimal Qty { get; set; }
    public decimal UnitCost { get; set; }
    public decimal UnitMrp { get; set; }
}

// ------------------------------------------------------------------ rows

internal sealed class ItemRuleRow
{
    public int ItemId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public int PackSize { get; set; }
    public bool BatchControl { get; set; }
    public bool ExpiryControl { get; set; }
    public bool Active { get; set; }
}

internal sealed class BatchRow
{
    public long BatchId { get; set; }
    public decimal Qty { get; set; }
    public decimal UnitCost { get; set; }
}
