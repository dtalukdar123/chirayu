namespace Hmis.Api.Billing;

// ------------------------------------------------------------------ services

// ServiceEdit and ServiceDto: see ServiceMasterModels.cs

// ------------------------------------------------------------------ service types (under a group)

public sealed record ServiceTypeEdit(string? GroupCode, string? Name, int? SortOrder, bool? Active);

public sealed class ServiceTypeDto
{
    public int Id { get; set; }
    public string GroupCode { get; set; } = "";
    public string? GroupName { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public int SortOrder { get; set; }
    public bool Active { get; set; }
    public int ServiceCount { get; set; }
}

// ------------------------------------------------------------------ payers (companies and insurers)

// Organisation, OrgContact, OrgDocument, OrgDoctorFee: see Organisations.cs

// ------------------------------------------------------------------ tariffs

/// <summary>A tariff belongs to a company/insurer (PayerId) or a government scheme (SchemeCode), or neither (e.g. staff rates).</summary>
public sealed record TariffEdit(string? Name, int? PayerId, string? SchemeCode, decimal? DefaultDiscountPercent,
    DateOnly? ValidFrom, DateOnly? ValidTo, bool? Active);

/// <summary>A fixed tariff price; Rates optionally give a price per ward class (in-patients), keyed by WARD_CLASS code.</summary>
public sealed record TariffItemEdit(int ServiceId, decimal Price, Dictionary<string, decimal?>? Rates = null);

public sealed class TariffDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public int? PayerId { get; set; }
    public string? PayerName { get; set; }
    public string? SchemeCode { get; set; }
    public decimal DefaultDiscountPercent { get; set; }
    public DateOnly? ValidFrom { get; set; }
    public DateOnly? ValidTo { get; set; }
    public bool Active { get; set; }
    public int ItemCount { get; set; }
    public List<TariffItemDto>? Items { get; set; }
}

public sealed class TariffItemDto
{
    public int ServiceId { get; set; }
    public string ServiceCode { get; set; } = "";
    public string ServiceName { get; set; } = "";
    public string GroupCode { get; set; } = "";
    public decimal BasePrice { get; set; }
    public decimal Price { get; set; }
    /// <summary>Price per ward class for in-patients (classes not listed use Price).</summary>
    public Dictionary<string, decimal> Rates { get; set; } = new();
}

// ------------------------------------------------------------------ pricing and bills

/// <summary>A line asked for: a service (with quantity, and a rate only for open-priced services) or a consultation (VisitId).</summary>
/// <summary>One line asked for on a bill. DoctorId: who does it (for services that need a doctor). DiscountAmount: a discount on this
/// line in rupees (when any line carries one, the bill-level discount is not spread). Remarks: shown on the bill.</summary>
/// <summary>OrderId: the doctor's order this line bills (Doctor workbench); the service comes from the order.
/// ConsultDoctorId: a consultation billed without a token first; saving the bill issues the OPD visit and token.</summary>
/// <summary>PackageDoctors: for an OP package with consultations, the doctor chosen in each department (change 066).</summary>
public sealed record LineInput(int? ServiceId, long? VisitId, int? Qty, decimal? Rate, int? DoctorId = null, decimal? DiscountAmount = null, string? Remarks = null, long? OrderId = null, int? ConsultDoctorId = null,
    List<PackageDoctor>? PackageDoctors = null, string? ConsultCategory = null);

public sealed record PackageDoctor(int DepartmentId, int? DoctorId);

public sealed record QuoteRequest(string? Uhid, int? TariffId, List<LineInput>? Lines, decimal? DiscountAmount, long? PlanEnrolmentId = null);

public sealed class QuoteLine
{
    public int ServiceId { get; set; }
    public string ServiceCode { get; set; } = "";
    public string ServiceName { get; set; } = "";
    public string GroupCode { get; set; } = "";
    public int? DoctorId { get; set; }
    public string? DoctorName { get; set; }
    public string DoctorRequirement { get; set; } = "NONE";   // NONE, OPTIONAL, REQUIRED
    public string? Remarks { get; set; }
    public long? VisitId { get; set; }
    public long? OrderId { get; set; }
    /// <summary>A new consultation: the visit and token are made when the bill is saved.</summary>
    public int? ConsultDoctorId { get; set; }
    /// <summary>Change 120: OPD, ER or DAYCARE for a new consultation.</summary>
    public string? ConsultCategory { get; set; }
    public string? VisitType { get; set; }
    public int Qty { get; set; }
    public decimal BasePrice { get; set; }
    public decimal UnitPrice { get; set; }
    public bool PriceEditable { get; set; }
    public decimal GrossAmount { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal TaxPercent { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal NetAmount { get; set; }
    /// <summary>An OP package (change 065): the services in it, billed with it at ₹0.</summary>
    public List<PackageItem>? Included { get; set; }
    /// <summary>On a saved bill: the package line this item belongs to, and its share of the package (change 066).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int? PackageLineNo { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public decimal? PackageShare { get; set; }
}

public sealed class PackageItem
{
    public int ServiceId { get; set; }
    public string ServiceCode { get; set; } = "";
    public string ServiceName { get; set; } = "";
    public string GroupCode { get; set; } = "";
    public int Qty { get; set; }
    /// <summary>The hospital price of the service, to show what the package is worth.</summary>
    public decimal Price { get; set; }
    /// <summary>The item's share of the package price (change 066).</summary>
    public decimal? Share { get; set; }
    /// <summary>A consultation in a department: the doctor chosen on the bill (needed to save it).</summary>
    public bool IsConsult { get; set; }
    public int? DepartmentId { get; set; }
    public string? DepartmentName { get; set; }
    public int? DoctorId { get; set; }
    public string? DoctorName { get; set; }
}

public sealed class Quote
{
    public int? TariffId { get; set; }
    public string TariffName { get; set; } = "Hospital price";
    public int? PayerId { get; set; }
    public string? SchemeCode { get; set; }
    public List<QuoteLine> Lines { get; set; } = new();
    public decimal GrossAmount { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal DiscountPercent { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal RoundOff { get; set; }
    public decimal NetAmount { get; set; }
    // How the bill is settled (from the patient's payer): CASH, CREDIT or FREE
    public string BillType { get; set; } = "CASH";
    public string? BillTypeNote { get; set; }
    public string? PayerName { get; set; }
    public decimal CopayPercent { get; set; }
    public decimal PatientAmount { get; set; }   // what the patient pays
    public decimal CreditAmount { get; set; }    // what the organisation or scheme pays
    public decimal FreeAmount { get; set; }      // waived (free bill)
    public decimal TariffSaving { get; set; }    // hospital price minus the tariff (MOU) price, over all lines
    /// <summary>A health plan's benefits on this bill (change 090): the plan, the money off, and its wallet balance.</summary>
    public long? PlanEnrolmentId { get; set; }
    public string? PlanNo { get; set; }
    public string? PlanName { get; set; }
    public decimal PlanDiscount { get; set; }
    public decimal PlanWallet { get; set; }
    public List<decimal>? PlanLineAmounts { get; set; }
    /// <summary>The company's referral letter used on this credit bill (change 094) and the credit left on it before this bill.</summary>
    public long? LetterId { get; set; }
    public string? LetterNo { get; set; }
    public decimal? LetterCreditLeft { get; set; }
}

public sealed record PaymentInput(string? Mode, decimal Amount, string? Reference, string? CardType = null, string? BankName = null, string? TerminalId = null);

public sealed record BillRequest(string? Uhid, int? TariffId, List<LineInput>? Lines, decimal? DiscountAmount, string? DiscountReason,
    long? DiscountRequestId, List<PaymentInput>? Payments, decimal? CreditAmount, bool? AllowDue, string? Remarks,
    string? DiscountReasonCode = null, string? ReferralType = null, int? ReferringDoctorId = null, string? ReferredBy = null,
    string? EmployeeNo = null, string? ClaimNo = null, string? PolicyNo = null, string? InpatientReason = null,
    long? PlanEnrolmentId = null, decimal? PlanWalletAmount = null);

/// <summary>The patient is admitted now (change 040): OP Bill warns and asks for a reason.</summary>
public sealed class CurrentAdmission
{
    public long AdmissionId { get; set; }
    public string IpNo { get; set; } = "";
    public DateTime AdmittedAt { get; set; }
    public string? WardName { get; set; }
    public string? BedCode { get; set; }
    public string? DoctorName { get; set; }
}

public sealed record CollectRequest(List<PaymentInput>? Payments);

public sealed class BillDto
{
    public long Id { get; set; }
    public string BillNo { get; set; } = "";
    public DateTime BillDate { get; set; }
    public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = "";
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
    public string? Mobile { get; set; }
    public int? TariffId { get; set; }
    public string? TariffName { get; set; }
    public string? PayerName { get; set; }
    public string? SchemeCode { get; set; }
    public string? ReferralType { get; set; }
    public int? ReferringDoctorId { get; set; }
    public string? ReferringDoctorName { get; set; }
    public string? ReferredBy { get; set; }
    public string? EmployeeNo { get; set; }
    public string? ClaimNo { get; set; }
    public string? PolicyNo { get; set; }
    public string? DiscountReasonCode { get; set; }
    public decimal GrossAmount { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal RoundOff { get; set; }
    public decimal NetAmount { get; set; }
    public string BillType { get; set; } = "CASH";
    public decimal PaidAmount { get; set; }
    public decimal CreditAmount { get; set; }
    public decimal FreeAmount { get; set; }
    public decimal DueAmount { get; set; }
    public string? DiscountReason { get; set; }
    public string Status { get; set; } = "";
    public string? CancelReason { get; set; }
    public DateTime? CancelledAt { get; set; }
    public string? CancelledBy { get; set; }
    public string? Remarks { get; set; }
    public string CreatedBy { get; set; } = "";
    public string? DoctorNames { get; set; }
    public List<BillLineDto>? Lines { get; set; }
    public List<PaymentDto>? Payments { get; set; }
}

public sealed class BillLineDto
{
    public int LineNo { get; set; }
    public string ServiceCode { get; set; } = "";
    public string ServiceName { get; set; } = "";
    public int? DoctorId { get; set; }
    public string? DoctorName { get; set; }
    public string? Remarks { get; set; }
    public long? VisitId { get; set; }
    public int? TokenNo { get; set; }
    public int Qty { get; set; }
    public decimal BasePrice { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal GrossAmount { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal TaxPercent { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal NetAmount { get; set; }
}

public sealed class PaymentDto
{
    public long Id { get; set; }
    public string ReceiptNo { get; set; } = "";
    public string Mode { get; set; } = "";
    public decimal Amount { get; set; }
    public string? Reference { get; set; }
    public string? CardType { get; set; }     // change 094: DEBIT, CREDIT, INTL, PREPAID
    public string? BankName { get; set; }
    public string? TerminalId { get; set; }
    public DateTime ReceivedAt { get; set; }
    public string ReceivedBy { get; set; } = "";
    public string Status { get; set; } = "";
}

/// <summary>What the billing screen needs once a patient is chosen.</summary>
public sealed class PatientBillingContext
{
    public CurrentAdmission? Admission { get; set; }
    public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = "";
    public string? PayerType { get; set; }        // how bills settle: CASH, CORP, INS, GOV or FREE
    public string? PayerTypeCode { get; set; }    // the "Who pays" button chosen at registration
    public string? PayerTypeName { get; set; }
    public int? PayerId { get; set; }
    public string? PayerName { get; set; }
    public string? SchemeCode { get; set; }
    public string BillType { get; set; } = "CASH";   // CASH, CREDIT or FREE for an OPD bill today
    public string? BillTypeNote { get; set; }
    public decimal CopayPercent { get; set; }
    public int? SuggestedTariffId { get; set; }
    // from the patient's payer record, to prefill the bill
    public string? EmployeeNo { get; set; }
    public string? PolicyNo { get; set; }
    public string? MemberId { get; set; }
    public DateOnly? PayerValidTill { get; set; }
    public DateOnly? MouEnd { get; set; }
    // last consultation
    public string? LastDoctorName { get; set; }
    public DateOnly? LastVisitDate { get; set; }
    public decimal? LastVisitFee { get; set; }
    public int VisitCount { get; set; }
    public decimal TotalDue { get; set; }
    public List<UnbilledVisit> UnbilledVisits { get; set; } = new();
    /// <summary>Tests and services the doctor ordered that are not billed yet.</summary>
    public List<PendingOrder> PendingOrders { get; set; } = new();
    public List<BillDto> DueBills { get; set; } = new();
    /// <summary>Change 094: a registration fee due on this bill (NEW or RENEW), and the company letter in use.</summary>
    public Hmis.Api.Patients.RegistrationStatus? Registration { get; set; }
    public string? LetterNo { get; set; }
    public DateOnly? LetterValidTill { get; set; }
    public decimal? LetterCreditLeft { get; set; }
    public bool? LetterCoversConsult { get; set; }
    public bool? LetterCoversServices { get; set; }
}

public sealed class PendingOrder
{
    public long OrderId { get; set; }
    public int ServiceId { get; set; }
    public string ServiceCode { get; set; } = "";
    public string ServiceName { get; set; } = "";
    public string GroupCode { get; set; } = "";
    public int Qty { get; set; }
    public string Priority { get; set; } = "";
    public string? Remarks { get; set; }
    public DateTime OrderedAt { get; set; }
    public int DoctorId { get; set; }
    public string DoctorName { get; set; } = "";
    public string VisitNo { get; set; } = "";
}

/// <summary>A doctor's order not billed yet, for the "Orders to bill" worklist.</summary>
public sealed class OrderToBill
{
    public long OrderId { get; set; }
    public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = "";
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
    public string? Mobile { get; set; }
    public bool IsVip { get; set; }
    public string ServiceName { get; set; } = "";
    public string GroupCode { get; set; } = "";
    public int Qty { get; set; }
    public string Priority { get; set; } = "";
    public string? Remarks { get; set; }
    public DateTime OrderedAt { get; set; }
    public string DoctorName { get; set; } = "";
    public string? DepartmentName { get; set; }
    public string VisitNo { get; set; } = "";
    public DateOnly VisitDate { get; set; }
    public int? TokenNo { get; set; }
}

internal sealed class OrderBillRow
{
    public long OrderId { get; set; }
    public long PatientId { get; set; }
    public int ServiceId { get; set; }
    public int Qty { get; set; }
    public string Status { get; set; } = "";
    public string ServiceName { get; set; } = "";
    public string DoctorName { get; set; } = "";
}

public sealed class UnbilledVisit
{
    public long VisitId { get; set; }
    public string VisitNo { get; set; } = "";
    public DateOnly VisitDate { get; set; }
    public int TokenNo { get; set; }
    public int DoctorId { get; set; }
    public string DoctorName { get; set; } = "";
    public string? DepartmentName { get; set; }
    public string VisitType { get; set; } = "";
    public decimal Fee { get; set; }
}

// ------------------------------------------------------------------ discount approval

public sealed record DiscountRequestInput(string? Uhid, int? TariffId, List<LineInput>? Lines, decimal? DiscountAmount, string? Reason);
public sealed record DiscountDecision(bool Approve, decimal? ApprovedAmount, string? Note);

public sealed class DiscountRequestDto
{
    public long Id { get; set; }
    public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = "";
    public int? TariffId { get; set; }
    public decimal GrossAmount { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal DiscountPercent { get; set; }
    public string Reason { get; set; } = "";
    public string Status { get; set; } = "";
    public decimal? ApprovedAmount { get; set; }
    public string RequestedBy { get; set; } = "";
    public DateTime RequestedAt { get; set; }
    public string? DecidedBy { get; set; }
    public DateTime? DecidedAt { get; set; }
    public string? DecisionNote { get; set; }
    public long? BillId { get; set; }
    public string LinesJson { get; set; } = "[]";
    /// <summary>Set for a request for an IP final bill (change 052).</summary>
    public long? AdmissionId { get; set; }
    public string? IpNo { get; set; }
}

// ------------------------------------------------------------------ internal rows

internal sealed class ServiceRow
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string GroupCode { get; set; } = "";
    public decimal Price { get; set; }
    public decimal GstPercent { get; set; }
    public bool AllowPriceEdit { get; set; }
    public bool IsSystem { get; set; }
    public bool Active { get; set; }
    public string DoctorRequirement { get; set; } = "NONE";
}

internal sealed class TariffRow
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int? PayerId { get; set; }
    public string? SchemeCode { get; set; }
    public decimal DefaultDiscountPercent { get; set; }
    public DateOnly? ValidFrom { get; set; }
    public DateOnly? ValidTo { get; set; }
    public bool Active { get; set; }
}

internal sealed class PriceRow
{
    public int ServiceId { get; set; }
    public decimal Price { get; set; }
}

internal sealed class VisitBillRow
{
    public long VisitId { get; set; }
    public long PatientId { get; set; }
    public int DoctorId { get; set; }
    public string DoctorName { get; set; } = "";
    public string VisitType { get; set; } = "";
    public decimal Fee { get; set; }
    public string Status { get; set; } = "";
    public string BillStatus { get; set; } = "";
    public DateOnly VisitDate { get; set; }
}

internal sealed class PatientPayerRow
{
    public long PatientId { get; set; }
    public string Uhid { get; set; } = "";
    public string Name { get; set; } = "";
    public string? PayerType { get; set; }
    public string? PayerTypeCode { get; set; }     // the "Who pays" button (core.PayerType)
    public string? PayerTypeName { get; set; }
    public string? FreeReason { get; set; }
    public int? PayerId { get; set; }
    public string? PayerName { get; set; }
    public string? SchemeCode { get; set; }
    public string? PolicyNumber { get; set; }
    public string? MemberId { get; set; }
    public string? EmployeeCode { get; set; }
    public DateOnly? ValidTill { get; set; }
}

internal sealed class BillStateRow
{
    public long Id { get; set; }
    public string BillNo { get; set; } = "";
    public string Status { get; set; } = "";
    public decimal DueAmount { get; set; }
    public decimal PaidAmount { get; set; }
    public decimal NetAmount { get; set; }
}

internal sealed class LastVisitRow
{
    public string? DoctorName { get; set; }
    public DateOnly? VisitDate { get; set; }
    public decimal? Fee { get; set; }
    public int VisitCount { get; set; }
}

internal sealed class PackageItemRow
{
    public int PackageServiceId { get; set; }
    public int ServiceId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string GroupCode { get; set; } = "";
    public short Qty { get; set; }
    public decimal Price { get; set; }
    public decimal? Share { get; set; }
    public int? DepartmentId { get; set; }
    public string? DepartmentName { get; set; }
}
