namespace Hmis.Api.Lab;

// ------------------------------------------------------------------ masters

public sealed class RangeDto
{
    public int? Id { get; set; }
    public string Sex { get; set; } = "A";
    public int AgeFromDays { get; set; }
    public int AgeToDays { get; set; } = 54750;
    public decimal? Low { get; set; }
    public decimal? High { get; set; }
    public decimal? CriticalLow { get; set; }
    public decimal? CriticalHigh { get; set; }
    public string? RangeText { get; set; }
}

public sealed class ParameterDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? ShortName { get; set; }
    public string? Unit { get; set; }
    public string ResultType { get; set; } = "NUMERIC";
    public int Decimals { get; set; }
    public string? Options { get; set; }
    public string? NormalText { get; set; }
    public string? Method { get; set; }
    public bool Active { get; set; }
    public int TestCount { get; set; }
    public List<RangeDto> Ranges { get; set; } = new();
}

public sealed record ParameterEdit(string? Name, string? ShortName, string? Unit, string? ResultType, int? Decimals, string? Options,
    string? NormalText, string? Method, bool? Active, List<RangeDto>? Ranges);

public sealed class LabTestDto
{
    public int ServiceId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public int? SectionId { get; set; }
    public string? SectionName { get; set; }
    public string? SampleTypeCode { get; set; }
    public string? ContainerCode { get; set; }
    public bool Active { get; set; }
    public int ParameterCount { get; set; }
    public List<TestParameterDto>? Parameters { get; set; }
}

public sealed class TestParameterDto
{
    public int ParameterId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Unit { get; set; }
    public string ResultType { get; set; } = "";
    public int SortOrder { get; set; }
    public string? Heading { get; set; }
    public bool IsMandatory { get; set; }
}

public sealed record TestParameterInput(int ParameterId, string? Heading, bool? IsMandatory);

public sealed record TestSetupEdit(string? SampleTypeCode, string? ContainerCode, List<TestParameterInput>? Parameters);

public sealed class PanelDto
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? SampleTypeCode { get; set; }
    public string? ContainerCode { get; set; }
    public List<TestParameterDto> Items { get; set; } = new();
}

internal sealed class PanelItemRow
{
    public string PanelCode { get; set; } = "";
    public int SortOrder { get; set; }
    public int ParameterId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Unit { get; set; }
    public string ResultType { get; set; } = "";
    public string? Heading { get; set; }
}

// ------------------------------------------------------------------ work

/// <summary>One lab test for a patient, as listed in collection, worklist and the doctor's Reports tab.</summary>
public sealed class LabOrderDto
{
    public long Id { get; set; }
    public long? BillId { get; set; }
    /// <summary>The OP bill no., or the IP no. for a test ordered on the ward (change 060).</summary>
    public string BillNo { get; set; } = "";
    public long? AdmissionId { get; set; }
    public string? IpNo { get; set; }
    public string? WardBed { get; set; }
    public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = "";
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
    public string? Mobile { get; set; }
    public bool IsVip { get; set; }
    public int ServiceId { get; set; }
    public string ServiceCode { get; set; } = "";
    public string ServiceName { get; set; } = "";
    public int? SectionId { get; set; }
    public string? SectionName { get; set; }
    public string? SampleTypeCode { get; set; }
    public string? ContainerCode { get; set; }
    public string? DoctorName { get; set; }
    public long? EncounterOrderId { get; set; }
    public string Priority { get; set; } = "ROUTINE";
    public string Status { get; set; } = "";
    public long? SampleId { get; set; }
    public string? SampleNo { get; set; }
    public string? SampleStatus { get; set; }
    public DateTime OrderedAt { get; set; }
    public DateTime? CollectedAt { get; set; }
    public string? CollectedBy { get; set; }
    public DateTime? ReceivedAt { get; set; }
    public DateTime? ResultedAt { get; set; }
    public string? ResultedBy { get; set; }
    public DateTime? VerifiedAt { get; set; }
    public string? VerifiedBy { get; set; }
    public string? Comment { get; set; }
    public int? TatReportMin { get; set; }
    public int AbnormalCount { get; set; }
    public int CriticalCount { get; set; }
}

public sealed record CollectRequest(List<long>? LabOrderIds);
public sealed record SampleReasonRequest(string? Reason);

public sealed class SampleDto
{
    public long Id { get; set; }
    public string SampleNo { get; set; } = "";
    public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = "";
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
    public string? SampleTypeCode { get; set; }
    public string? ContainerCode { get; set; }
    public string Priority { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime CollectedAt { get; set; }
    public string CollectedBy { get; set; } = "";
    public DateTime? ReceivedAt { get; set; }
    public string? RejectReason { get; set; }
    public List<string> Tests { get; set; } = new();
}

/// <summary>One parameter on the result sheet: the range that applies to this patient, the value, and the last value before.</summary>
public sealed class ResultLine
{
    public int ParameterId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Unit { get; set; }
    public string ResultType { get; set; } = "";
    public int Decimals { get; set; }
    public string? Options { get; set; }
    public string? NormalText { get; set; }
    public string? Method { get; set; }
    public string? Heading { get; set; }
    public bool IsMandatory { get; set; }
    public int SortOrder { get; set; }
    public decimal? Low { get; set; }
    public decimal? High { get; set; }
    public decimal? CriticalLow { get; set; }
    public decimal? CriticalHigh { get; set; }
    public string? RefText { get; set; }
    public string? Value { get; set; }
    public string? Flag { get; set; }
    public string? PreviousValue { get; set; }
    public DateTime? PreviousAt { get; set; }
}

public sealed class ResultTest
{
    public LabOrderDto Order { get; set; } = new();
    public List<ResultLine> Lines { get; set; } = new();
}

public sealed class ResultSheet
{
    public SampleDto? Sample { get; set; }
    public string? DoctorName { get; set; }
    public List<ResultTest> Tests { get; set; } = new();
}

public sealed record ResultValue(int ParameterId, string? Value);
public sealed record ResultsEdit(List<ResultValue>? Values, string? Comment, bool? Verify);

/// <summary>A verified (or entered) lab test with its values, for the consultation's Reports tab and trends.</summary>
public sealed class PatientLabResult
{
    public long LabOrderId { get; set; }
    public long? EncounterOrderId { get; set; }
    public string ServiceName { get; set; } = "";
    public string Status { get; set; } = "";
    public string? SampleNo { get; set; }
    public DateTime? CollectedAt { get; set; }
    public DateTime? VerifiedAt { get; set; }
    public string? VerifiedBy { get; set; }
    public string? Comment { get; set; }
    public List<ResultLine> Lines { get; set; } = new();
}

// ------------------------------------------------------------------ rows

internal sealed class RangeRow
{
    public int ParameterId { get; set; }
    public int RangeId { get; set; }
    public string Sex { get; set; } = "A";
    public int AgeFromDays { get; set; }
    public int AgeToDays { get; set; }
    public decimal? Low { get; set; }
    public decimal? High { get; set; }
    public decimal? CriticalLow { get; set; }
    public decimal? CriticalHigh { get; set; }
    public string? RangeText { get; set; }
}

internal sealed class SheetParamRow
{
    public long LabOrderId { get; set; }
    public int ParameterId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Unit { get; set; }
    public string ResultType { get; set; } = "";
    public byte Decimals { get; set; }
    public string? Options { get; set; }
    public string? NormalText { get; set; }
    public string? Method { get; set; }
    public string? Heading { get; set; }
    public bool IsMandatory { get; set; }
    public int SortOrder { get; set; }
}

internal sealed class StoredResultRow
{
    public long LabOrderId { get; set; }
    public int ParameterId { get; set; }
    public int SortOrder { get; set; }
    public string? Heading { get; set; }
    public string? ValueText { get; set; }
    public string? Flag { get; set; }
    public string? Unit { get; set; }
    public string? RefText { get; set; }
    public string Name { get; set; } = "";
    public string Code { get; set; } = "";
    public string ResultType { get; set; } = "";
}

internal sealed class PrevRow
{
    public int ParameterId { get; set; }
    public string? ValueText { get; set; }
    public DateTime At { get; set; }
}

internal sealed class OrderState
{
    public long Id { get; set; }
    public long PatientId { get; set; }
    public string Status { get; set; } = "";
    public long? SampleId { get; set; }
    public int ServiceId { get; set; }
    public string ServiceName { get; set; } = "";
    public string Priority { get; set; } = "";
    public string? SampleTypeCode { get; set; }
    public string? ContainerCode { get; set; }
    public int FacilityId { get; set; }
}

internal sealed class PatientAgeRow
{
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
}

public sealed class SectionDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}

internal sealed class SampleStateRow
{
    public long Id { get; set; }
    public string Status { get; set; } = "";
    public int FacilityId { get; set; }
}
