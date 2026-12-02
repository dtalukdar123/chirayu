namespace Hmis.Api.Billing;

/// <summary>Price and doctor share for one ward class. Blank price = the hospital price.</summary>
public sealed class ServiceRateDto
{
    public string WardClassCode { get; set; } = "";
    public decimal? Price { get; set; }
    public decimal? DoctorShareValue { get; set; }
}

/// <summary>An item used up by one unit of the service.</summary>
public sealed class ServiceConsumableDto
{
    public string ItemName { get; set; } = "";
    public decimal Qty { get; set; }
    public bool IsBillable { get; set; }
}

/// <summary>Everything the service master holds. Same fields in, out and in the Excel sheet.</summary>
public class ServiceFields
{
    // Details
    public string? Name { get; set; }
    public string? DisplayName { get; set; }
    public string? SearchWords { get; set; }
    public string? GroupCode { get; set; }
    public int? ServiceTypeId { get; set; }
    public int? DepartmentId { get; set; }
    public string? DoctorRequirement { get; set; }      // NONE, OPTIONAL, REQUIRED
    public bool? IsPackage { get; set; }
    public bool? IsSurgery { get; set; }
    public string? GenderApplicable { get; set; }       // A, M, F
    public int? AgeMinYears { get; set; }
    public int? AgeMaxYears { get; set; }
    public string? Instructions { get; set; }
    public bool? Active { get; set; }

    // Investigation
    public string? ReportFormatCode { get; set; }
    public string? SampleTypeCode { get; set; }
    public string? ContainerCode { get; set; }
    public string? SampleVolume { get; set; }
    public string? PerformedAt { get; set; }            // IN, OUT
    public string? OutsourceLab { get; set; }
    public bool? DoubleEntry { get; set; }
    public int? ApprovalsRequired { get; set; }
    public bool? IsConfidential { get; set; }
    public int? ResultValidDays { get; set; }
    public bool? NeedsConsent { get; set; }
    public string? PatientPreparation { get; set; }

    // Turnaround targets, minutes
    public int? TatCollectMin { get; set; }
    public int? TatReceiveMin { get; set; }
    public int? TatReportMin { get; set; }
    public int? TatApproveMin { get; set; }
    public int? StatCollectMin { get; set; }
    public int? StatReceiveMin { get; set; }
    public int? StatReportMin { get; set; }
    public int? StatApproveMin { get; set; }

    // Billing
    public decimal? Price { get; set; }
    public decimal? GstPercent { get; set; }
    public string? SacCode { get; set; }
    public bool? AllowPriceEdit { get; set; }
    public bool? AllowZeroRate { get; set; }
    public bool? IsAdminCharge { get; set; }
    public string? ChargeUnit { get; set; }             // EACH, HOUR, DAY
    public int? DurationMinutes { get; set; }
    public bool? AutoPost { get; set; }
    public string? BillHeadCode { get; set; }
    public string? DoctorShareType { get; set; }        // NONE, PERCENT, AMOUNT
    public decimal? DoctorShareValue { get; set; }
    public decimal? ReferralSharePercent { get; set; }
    public bool? ShowOnline { get; set; }
}

public sealed class ServiceEdit : ServiceFields
{
    public List<ServiceRateDto>? Rates { get; set; }
    public List<ServiceConsumableDto>? Consumables { get; set; }
}

public sealed class ServiceDto : ServiceFields
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string? GroupName { get; set; }
    public string? ServiceTypeName { get; set; }
    public string? DepartmentName { get; set; }
    public bool IsSystem { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public List<ServiceRateDto>? Rates { get; set; }
    public List<ServiceConsumableDto>? Consumables { get; set; }
}

/// <summary>Result of an Excel (CSV) import: what was added, changed, and the rows that were refused.</summary>
public sealed record ImportRow(int Row, string? Code, string? Name, string Result, string? Message);
public sealed record ImportResult(int Added, int Updated, int Failed, IReadOnlyList<ImportRow> Rows);
public sealed record ServiceImport(bool? DryRun, List<Dictionary<string, string?>>? Rows);
