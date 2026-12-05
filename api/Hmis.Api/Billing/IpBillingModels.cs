namespace Hmis.Api.Billing;

// ------------------------------------------------------------------ IP billing (change 049)

public sealed record IpChargeInput(int? ServiceId, int? Qty, DateOnly? ChargeDate, int? DoctorId, decimal? Rate, string? Remarks);
public sealed record IpAccountSettings(int? TariffId, bool? ChooseTariff, bool? AutoVisit);
public sealed record IpPackageApply(int? PackageId, DateOnly? FromDate);
public sealed record IpReason(string? Reason);
public sealed record IpFinalRequest(decimal? DiscountAmount, string? DiscountReason, decimal? PayerAmount, List<PaymentInput>? Payments,
    string? RefundMode, string? RefundReference, bool? AllowDue, string? Remarks, string? ClaimNo);
public sealed record PackageRuleEdit(int? ServiceId, string? GroupCode);
public sealed record PackageEdit(string? Name, decimal? Price, int? Days, string? Notes, bool? Active, List<PackageRuleEdit>? Rules);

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
    public List<PackageRuleDto> Rules { get; set; } = new();
}
