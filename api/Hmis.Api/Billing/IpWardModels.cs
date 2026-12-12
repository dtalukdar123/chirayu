namespace Hmis.Api.Billing;

/// <summary>
/// What the ward sees of an in-patient's money (change 054): the advance paid, the charges so far (bed, visits,
/// services, medicines on the account), the part the patient pays, and what is left of the advance.
/// </summary>
public sealed class WardBalanceDto
{
    public long AdmissionId { get; set; }
    public string IpNo { get; set; } = "";
    /// <summary>CASH, CREDIT or FREE.</summary>
    public string BillType { get; set; } = "CASH";
    public string? PayerName { get; set; }
    /// <summary>The patient's payer type (Cash, Corporate, Free care…).</summary>
    public string? PayerTypeName { get; set; }
    /// <summary>ACCOUNT: medicines go on the IP account. CASH: paid at the pharmacy counter.</summary>
    public string PharmacyMode { get; set; } = "ACCOUNT";
    /// <summary>Deposits less refunds.</summary>
    public decimal Advance { get; set; }
    /// <summary>All charges so far, with GST, after line discounts (estimated: the final bill may round or discount).</summary>
    public decimal Charges { get; set; }
    public decimal PatientShare { get; set; }
    public decimal PayerShare { get; set; }
    /// <summary>Advance less the patient's share: below zero means more advance is needed.</summary>
    public decimal Balance { get; set; }
    /// <summary>Medicines asked from the pharmacy on cash and not yet paid for.</summary>
    public decimal PendingCash { get; set; }
    public bool FinalBilled { get; set; }
    public string? Note { get; set; }
}

public sealed class WardStoreDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}

public sealed class WardPharmacySetup
{
    public List<WardStoreDto> Stores { get; set; } = new();
    public int? DefaultStoreId { get; set; }
    public string PharmacyMode { get; set; } = "ACCOUNT";
    /// <summary>The signed-in user may change the discount on a line (IP billing), up to this %.</summary>
    public bool MayDiscount { get; set; }
    public decimal DiscountLimitPercent { get; set; }
}

/// <summary>A pharmacy item as the ward grid picks it: its rate and stock in the chosen pharmacy.</summary>
public sealed class WardItemDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Generic { get; set; }
    public string ItemType { get; set; } = "DRUG";
    public string? IssueUom { get; set; }
    public int? DrugId { get; set; }
    public string? DefaultDose { get; set; }
    public string? DefaultRoute { get; set; }
    public string? DefaultFrequency { get; set; }
    public decimal DiscountPercent { get; set; }
    public decimal Stock { get; set; }
    /// <summary>Null when the pharmacy has never stocked it.</summary>
    public decimal? Rate { get; set; }
    public decimal? Mrp { get; set; }
    /// <summary>The batch the pharmacy issues first (first to expire, in stock), its expiry and quantity.</summary>
    public string? BatchNo { get; set; }
    public DateOnly? ExpiryDate { get; set; }
    public decimal BatchQty { get; set; }
    /// <summary>Batches in stock that can be sold.</summary>
    public int Batches { get; set; }
    public string? Form { get; set; }
    public string? Strength { get; set; }
}

public sealed class WardServicePrice
{
    public int ServiceId { get; set; }
    public string Name { get; set; } = "";
    public decimal Rate { get; set; }
    public decimal GstPercent { get; set; }
}

/// <summary>One line the ward asks the pharmacy for. Row: its place in the grid, for error messages.</summary>
public sealed record PharmLine(int Row, int ItemId, int Qty, decimal? DiscountPercent, long? MedOrderId);

public sealed class WardIndentResult
{
    public long IndentId { get; set; }
    public string IndentNo { get; set; } = "";
    public string PayMode { get; set; } = "ACCOUNT";
    public string StoreName { get; set; } = "";
    public int Lines { get; set; }
    public decimal Total { get; set; }
}

// ---------------------------------------------------------------- pharmacy: issue to in-patients

public sealed class IndentListItem
{
    public long Id { get; set; }
    public string IndentNo { get; set; } = "";
    public DateTime OrderedAt { get; set; }
    public string OrderedBy { get; set; } = "";
    public string Priority { get; set; } = "ROUTINE";
    public string Status { get; set; } = "";
    public string PayMode { get; set; } = "";
    public int StoreId { get; set; }
    public string StoreName { get; set; } = "";
    public long AdmissionId { get; set; }
    public string IpNo { get; set; } = "";
    public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = "";
    public string? BedCode { get; set; }
    public string? WardName { get; set; }
    public int LineCount { get; set; }
    public int PendingLines { get; set; }
    public decimal Amount { get; set; }
}

public sealed class IndentBatchDto
{
    public long BatchId { get; set; }
    public string BatchNo { get; set; } = "";
    public DateOnly? ExpiryDate { get; set; }
    public decimal Qty { get; set; }
    public decimal Rate { get; set; }
}

public sealed class IndentIssueDto
{
    public long Id { get; set; }
    public string BatchNo { get; set; } = "";
    public DateOnly? ExpiryDate { get; set; }
    public int Qty { get; set; }
    public decimal UnitRate { get; set; }
    public long? BillId { get; set; }
    public string? BillNo { get; set; }
    public DateTime IssuedAt { get; set; }
    public string IssuedBy { get; set; } = "";
}

public sealed class IndentLineDto
{
    public long Id { get; set; }
    public int ItemId { get; set; }
    public string ItemName { get; set; } = "";
    public string? Generic { get; set; }
    public string? IssueUom { get; set; }
    public long? MedOrderId { get; set; }
    public string? Dose { get; set; }
    public string? FrequencyCode { get; set; }
    public int Qty { get; set; }
    public int IssuedQty { get; set; }
    public decimal UnitRate { get; set; }
    public decimal DiscountPercent { get; set; }
    public decimal Amount { get; set; }
    public string Status { get; set; } = "";
    public string? CancelReason { get; set; }
    public decimal Stock { get; set; }
    public List<IndentBatchDto> Batches { get; set; } = new();
    public List<IndentIssueDto> Issues { get; set; } = new();
}

public sealed class IndentDto
{
    public long Id { get; set; }
    public string IndentNo { get; set; } = "";
    public DateTime OrderedAt { get; set; }
    public string OrderedBy { get; set; } = "";
    public string? DoctorName { get; set; }
    public string Priority { get; set; } = "ROUTINE";
    public string Status { get; set; } = "";
    public string PayMode { get; set; } = "";
    public string? Remarks { get; set; }
    public int StoreId { get; set; }
    public string StoreName { get; set; } = "";
    public long AdmissionId { get; set; }
    public string IpNo { get; set; } = "";
    public string AdmissionStatus { get; set; } = "";
    public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = "";
    public string? GenderCode { get; set; }
    public DateTime? DateOfBirth { get; set; }
    public string? BedCode { get; set; }
    public string? WardName { get; set; }
    public string? PayerTypeName { get; set; }
    public DateTime? IssuedAt { get; set; }
    public string? IssuedBy { get; set; }
    public List<IndentLineDto> Lines { get; set; } = new();
    /// <summary>Pharmacy bills taken on this request (cash requests).</summary>
    public List<IndentBillDto> Bills { get; set; } = new();
}

public sealed class IndentBillDto
{
    public long Id { get; set; }
    public string BillNo { get; set; } = "";
    public DateTime BillDate { get; set; }
    public decimal NetAmount { get; set; }
    public decimal PaidAmount { get; set; }
    public string Status { get; set; } = "";
}

/// <summary>Issue now: Qty of each line (0 = none now). CloseRest: the rest is not available, take it off the request.</summary>
public sealed record IssueLineInput(long LineId, int Qty, bool CloseRest);
public sealed record IssueRequest(List<IssueLineInput>? Lines, List<PaymentInput>? Payments);
public sealed record IndentCancelLine(long LineId, string? Reason);
