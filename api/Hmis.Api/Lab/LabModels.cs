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
    // change 061: notes printed beside a flagged value
    public string? NoteLow { get; set; }
    public string? NoteHigh { get; set; }
    public string? NoteCritLow { get; set; }
    public string? NoteCritHigh { get; set; }
    public string? NoteAbnormal { get; set; }
}

public sealed record ParameterEdit(string? Name, string? ShortName, string? Unit, string? ResultType, int? Decimals, string? Options,
    string? NormalText, string? Method, bool? Active, List<RangeDto>? Ranges,
    string? NoteLow = null, string? NoteHigh = null, string? NoteCritLow = null, string? NoteCritHigh = null, string? NoteAbnormal = null);

/// <summary>A rule over several values of a test (change 061), e.g. HB:L &amp; MCV:L &amp; MCH:L → microcytic hypochromic anaemia.</summary>
public sealed class InterpRuleDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Condition { get; set; } = "";
    public string Text { get; set; } = "";
    public int SortOrder { get; set; }
    public bool Active { get; set; } = true;
}

public sealed record InterpRuleEdit(string? Name, string? Condition, string? Text, int? SortOrder, bool? Active);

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
    /// <summary>A profile (change 064) is made of other lab tests; it has no parameters of its own.</summary>
    public int MemberCount { get; set; }
    public decimal? Price { get; set; }
    public List<ProfileMemberDto>? Members { get; set; }
    /// <summary>Profiles this test is part of.</summary>
    public List<string>? InProfiles { get; set; }
}

public sealed class ProfileMemberDto
{
    public int ServiceId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public int ParameterCount { get; set; }
    public decimal? Price { get; set; }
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

/// <summary>Members: the tests of a profile, in order (change 064); a profile has no parameters of its own.</summary>
public sealed record TestSetupEdit(string? SampleTypeCode, string? ContainerCode, List<TestParameterInput>? Parameters, List<int>? Members = null);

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
    public string? CollectedPoint { get; set; }
    public string? DispatchNo { get; set; }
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
    public string? Interpretation { get; set; }
    public int? ProfileServiceId { get; set; }
    public string? ProfileName { get; set; }
    public int? TatReportMin { get; set; }
    public int AbnormalCount { get; set; }
    public int CriticalCount { get; set; }
}

/// <summary>Point: the collection room or ward (change 098). HomeVisitId: collected on a home visit.</summary>
public sealed record CollectRequest(List<long>? LabOrderIds, string? Point = null, long? HomeVisitId = null);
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
    public string? CollectedPoint { get; set; }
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
    /// <summary>The note printed with this value (change 061).</summary>
    public string? Note { get; set; }
    public string? NoteLow { get; set; }
    public string? NoteHigh { get; set; }
    public string? NoteCritLow { get; set; }
    public string? NoteCritHigh { get; set; }
    public string? NoteAbnormal { get; set; }
}

public sealed class ResultTest
{
    public LabOrderDto Order { get; set; } = new();
    public List<ResultLine> Lines { get; set; } = new();
    /// <summary>The interpretation rules that apply to this test, and what they suggest for the values now (change 061).</summary>
    public List<InterpRuleDto> Rules { get; set; } = new();
    public string? SuggestedInterpretation { get; set; }
}

public sealed class ResultSheet
{
    public SampleDto? Sample { get; set; }
    public string? DoctorName { get; set; }
    public List<ResultTest> Tests { get; set; } = new();
}

/// <summary>Note: null keeps the automatic note for the flag; text (or "" for none) is what the lab wants printed.</summary>
public sealed record ResultValue(int ParameterId, string? Value, string? Note = null);
/// <summary>Interpretation: null uses the suggestion from the rules; text (or "" for none) is what the lab wants printed.</summary>
public sealed record ResultsEdit(List<ResultValue>? Values, string? Comment, bool? Verify, string? Interpretation = null);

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
    public string? Interpretation { get; set; }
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
    public string? NoteLow { get; set; }
    public string? NoteHigh { get; set; }
    public string? NoteCritLow { get; set; }
    public string? NoteCritHigh { get; set; }
    public string? NoteAbnormal { get; set; }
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
    public string? Note { get; set; }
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
