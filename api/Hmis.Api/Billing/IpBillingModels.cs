namespace Hmis.Api.Billing;

// ------------------------------------------------------------------ IP billing (change 049)

public sealed record IpChargeInput(int? ServiceId, int? Qty, DateOnly? ChargeDate, int? DoctorId, decimal? Rate, string? Remarks);
public sealed record IpAccountSettings(int? TariffId, bool? ChooseTariff, bool? AutoVisit);
public sealed record IpPackageApply(int? PackageId, DateOnly? FromDate);
public sealed record IpReason(string? Reason);
public sealed record IpFinalRequest(decimal? DiscountAmount, string? DiscountReason, decimal? PayerAmount, List<PaymentInput>? Payments,
    string? RefundMode, string? RefundReference, bool? AllowDue, string? Remarks, string? ClaimNo, long? DiscountRequestId = null);

/// <summary>A discount above the biller's limit, sent for approval (change 052).</summary>
public sealed record IpDiscountAsk(decimal? DiscountAmount, string? Reason);

/// <summary>The latest discount request for the admission's final bill.</summary>
public sealed class IpDiscountRequestDto
{
    public long Id { get; set; }
    public string Status { get; set; } = "";
    public decimal GrossAmount { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal DiscountPercent { get; set; }
    public decimal? ApprovedAmount { get; set; }
    public string Reason { get; set; } = "";
    public string RequestedBy { get; set; } = "";
    public DateTime RequestedAt { get; set; }
    public string? DecidedBy { get; set; }
    public DateTime? DecidedAt { get; set; }
    public string? DecisionNote { get; set; }
}

/// <summary>An OP bill made for the patient during the stay. Moved = taken onto this IP account.</summary>
public sealed class IpOpBillDto
{
    public long Id { get; set; }
    public string BillNo { get; set; } = "";
    public DateTime BillDate { get; set; }
    public string Status { get; set; } = "";
    public decimal NetAmount { get; set; }
    public decimal PaidAmount { get; set; }
    public decimal CreditAmount { get; set; }
    public decimal DueAmount { get; set; }
    public string? CancelReason { get; set; }
    public bool Moved { get; set; }
    public int LineCount { get; set; }
    public string? Services { get; set; }
}
/// <summary>Qty, Price (share of the package price) and DepartmentId (a consultation in that department) are for OP packages (changes 065, 066).</summary>
public sealed record PackageRuleEdit(int? ServiceId, string? GroupCode, int? Qty = null, decimal? Price = null, int? DepartmentId = null);
public sealed record PackageEdit(string? Name, decimal? Price, int? Days, string? Notes, bool? Active, List<PackageRuleEdit>? Rules, string? Type = null);

public sealed class IpChargeDto
{
    public long Id { get; set; }
    public DateOnly ChargeDate { get; set; }
    public int ServiceId { get; set; }
    public string ServiceCode { get; set; } = "";
    public string ServiceName { get; set; } = "";
    public string GroupCode { get; set; } = "";
    public string? GroupName { get; set; }
    public int? DoctorId { get; set; }
    public string? DoctorName { get; set; }
    public int? BedId { get; set; }
    public string? BedCode { get; set; }
    public string? WardClassCode { get; set; }
    public int Qty { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal BasePrice { get; set; }
    public decimal GrossAmount { get; set; }
    public decimal TaxPercent { get; set; }
    public string Source { get; set; } = "";
    public string? AutoKey { get; set; }
    public string? Remarks { get; set; }
    public string Status { get; set; } = "ACTIVE";
    public string? CancelReason { get; set; }
    public string? CancelledBy { get; set; }
    public DateTime? CancelledAt { get; set; }
    public long? BillId { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    /// <summary>Covered by this package of the admission (no charge to anyone).</summary>
    public long? CoveredBy { get; set; }
    public string? CoveredByName { get; set; }
    /// <summary>For a charge above the covered ward class: what it would cost at the covered class (change 052).</summary>
    public decimal? EntitledGross { get; set; }
    /// <summary>Pharmacy charges: the item (change 054).</summary>
    public int? ItemId { get; set; }
    /// <summary>Line discount given when ordered (change 054); GrossAmount is after it.</summary>
    public decimal DiscountPercent { get; set; }
    public decimal DiscountAmount { get; set; }
}

public sealed class IpPackageDto
{
    public long Id { get; set; }
    public int PackageId { get; set; }
    public string Name { get; set; } = "";
    public string Code { get; set; } = "";
    public DateOnly FromDate { get; set; }
    public DateOnly ToDate { get; set; }
    public int Days { get; set; }
    public long? IpChargeId { get; set; }
    public decimal Amount { get; set; }
    public string Status { get; set; } = "ACTIVE";
    public string? CancelReason { get; set; }
    public string? Notes { get; set; }
    public string CreatedBy { get; set; } = "";
    public List<PackageRuleDto> Rules { get; set; } = new();
}

public sealed class IpStayDto
{
    public int BedId { get; set; }
    public string BedCode { get; set; } = "";
    public string? WardName { get; set; }
    public int BedTypeId { get; set; }
    public string? BedTypeName { get; set; }
    public string? WardClassCode { get; set; }
    public string? WardClassName { get; set; }
    public DateTime FromAt { get; set; }
    public DateTime? ToAt { get; set; }
    public string Reason { get; set; } = "";
}

public sealed class IpRefundDto
{
    public long Id { get; set; }
    public long BillId { get; set; }
    public string ReceiptNo { get; set; } = "";
    public string Mode { get; set; } = "";
    public decimal Amount { get; set; }
    public string? Reference { get; set; }
    public DateTime PaidAt { get; set; }
    public string PaidBy { get; set; } = "";
}

public sealed class IpBillSummary
{
    public long Id { get; set; }
    public string BillNo { get; set; } = "";
    public DateTime BillDate { get; set; }
    public string Status { get; set; } = "";
    public string BillType { get; set; } = "";
    public decimal GrossAmount { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal RoundOff { get; set; }
    public decimal NetAmount { get; set; }
    public decimal CreditAmount { get; set; }
    public decimal FreeAmount { get; set; }
    public decimal DepositAdjusted { get; set; }
    public decimal PaidAmount { get; set; }
    public decimal RefundAmount { get; set; }
    public decimal DueAmount { get; set; }
    public string? DiscountReason { get; set; }
    public string? Remarks { get; set; }
    public string? ClaimNo { get; set; }
    public string CreatedBy { get; set; } = "";
    public string? CancelReason { get; set; }
    /// <summary>Patient's part for the bed being above the covered ward class (change 052).</summary>
    public decimal UpgradeAmount { get; set; }
}

/// <summary>An in-patient's running account: what is posted, what a package covers, deposits, and the final bill if made.</summary>
public sealed class IpAccountDto
{
    public long AdmissionId { get; set; }
    public string IpNo { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime AdmittedAt { get; set; }
    public DateTime? DischargedAt { get; set; }
    public int? TariffId { get; set; }
    public string? TariffName { get; set; }
    public bool TariffChosen { get; set; }
    public bool AutoVisit { get; set; }
    public int DoctorId { get; set; }
    public string? DoctorName { get; set; }
    /// <summary>CASH, CREDIT or FREE, from the admission's payer.</summary>
    public string BillType { get; set; } = "CASH";
    public string? PayerName { get; set; }
    public decimal CopayPercent { get; set; }
    public string? BillTypeNote { get; set; }
    /// <summary>Days charged so far by midnight census (today counted while the patient is in).</summary>
    public int BedDays { get; set; }
    public List<IpStayDto> Stays { get; set; } = new();
    public List<IpChargeDto> Charges { get; set; } = new();
    public List<IpPackageDto> Packages { get; set; } = new();
    public decimal GrossAmount { get; set; }
    public decimal CoveredAmount { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal EstimatedNet { get; set; }
    public decimal Deposits { get; set; }
    public decimal Refunded { get; set; }
    public decimal DepositBalance { get; set; }
    public int ZeroPriced { get; set; }
    public decimal DiscountLimitPercent { get; set; }
    public IpBillSummary? Bill { get; set; }
    public List<IpBillSummary> CancelledBills { get; set; } = new();
    public List<IpRefundDto> Refunds { get; set; } = new();
    /// <summary>Ward class the payer covers; charges taken at a higher room class are an upgrade.</summary>
    public string? EntitledClassCode { get; set; }
    public string? EntitledClassName { get; set; }
    /// <summary>Upgrade difference on the unbilled charges, before discount: the patient's to pay on company, insurance and scheme bills.</summary>
    public decimal UpgradeGross { get; set; }
    /// <summary>The same with GST.</summary>
    public decimal UpgradeAmount { get; set; }
    public IpDiscountRequestDto? DiscountRequest { get; set; }
    public List<IpOpBillDto> OpBills { get; set; } = new();
}

public sealed class IpAccountListItem
{
    public long Id { get; set; }
    public string IpNo { get; set; } = "";
    public string Uhid { get; set; } = "";
    public string Name { get; set; } = "";
    public string? GenderCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public DateTime AdmittedAt { get; set; }
    public DateTime? DischargedAt { get; set; }
    public string Status { get; set; } = "";
    public string? DoctorName { get; set; }
    public string PayerType { get; set; } = "";
    public string? PayerName { get; set; }
    public string? SchemeCode { get; set; }
    public string? BedCode { get; set; }
    public string? WardName { get; set; }
    public decimal Charges { get; set; }
    public decimal Deposits { get; set; }
    public string? BillNo { get; set; }
    public long? BillId { get; set; }
    public decimal? BillNet { get; set; }
    public decimal? BillDue { get; set; }
}

public sealed class PackageRuleDto
{
    public int? ServiceId { get; set; }
    public string? ServiceName { get; set; }
    public string? GroupCode { get; set; }
    public string? GroupName { get; set; }
    public int Qty { get; set; } = 1;
    public decimal? ServicePrice { get; set; }
    /// <summary>Share of the package price (OP packages).</summary>
    public decimal? Price { get; set; }
    /// <summary>A consultation in this department (OP packages); the doctor is chosen on the bill.</summary>
    public int? DepartmentId { get; set; }
    public string? DepartmentName { get; set; }
    /// <summary>The department of the service (for revenue by department).</summary>
    public string? ServiceDepartment { get; set; }
}

public sealed class PackageDto
{
    public int Id { get; set; }
    public int ServiceId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public decimal Price { get; set; }
    public int Days { get; set; }
    public string? Notes { get; set; }
    public bool Active { get; set; }
    /// <summary>IP: in-patient package (covers services for some days); OP: services billed together on the OP bill (change 065).</summary>
    public string Type { get; set; } = "IP";
    public List<PackageRuleDto> Rules { get; set; } = new();
}

internal sealed class PackageRuleRow
{
    public int PackageId { get; set; }
    public int? ServiceId { get; set; }
    public string? ServiceName { get; set; }
    public string? GroupCode { get; set; }
    public string? GroupName { get; set; }
    public short Qty { get; set; }
    public decimal? ServicePrice { get; set; }
    public decimal? Price { get; set; }
    public int? DepartmentId { get; set; }
    public string? DepartmentName { get; set; }
    public string? ServiceDepartment { get; set; }
}
