namespace Hmis.Api.Nursing;

/// <summary>Who is asking: nurses chart for their nursing stations; doctors (emr.write) order; viewers read.</summary>
/// <summary>CanDiscount: IP billing (ipbill.manage) may change the discount on a priced ward line (change 054).</summary>
public sealed record NurUser(int FacilityId, string Username, bool IsAdmin, bool CanChart, bool CanOrder, bool CanView, bool CanDiscount = false);

/// <summary>One line of the ward's medicine grid. Dose, route and how often make it a chart order too; without them it only asks the pharmacy.</summary>
public sealed class NurGridLine
{
    public int? ItemId { get; set; }
    public int? Qty { get; set; }
    public decimal? DiscountPercent { get; set; }
    public string? Dose { get; set; }
    public string? RouteCode { get; set; }
    public string? FrequencyCode { get; set; }
    public string[]? Times { get; set; }
    public int? Days { get; set; }
    public DateTime? StartAt { get; set; }
    public string? PrnReason { get; set; }
    public string? Instructions { get; set; }
    public string? AllergyOverride { get; set; }
}

public sealed class NurGridOrder
{
    public long AdmissionId { get; set; }
    public int? StoreId { get; set; }
    public string? Priority { get; set; }
    public string? Remarks { get; set; }
    public List<NurGridLine>? Lines { get; set; }
}

public sealed class NurServiceLine
{
    public int ServiceId { get; set; }
    public int? Qty { get; set; }
    public string? Priority { get; set; }
    public string? Remarks { get; set; }
    public decimal? DiscountPercent { get; set; }
}

public sealed class NurServiceOrder
{
    public long AdmissionId { get; set; }
    public List<NurServiceLine>? Lines { get; set; }
}

public sealed class NurStationDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Phone { get; set; }
    public int Patients { get; set; }
    public bool Mine { get; set; }
}

public sealed class NurPatientTile
{
    public long AdmissionId { get; set; }
    public string IpNo { get; set; } = "";
    public string Uhid { get; set; } = "";
    public string Name { get; set; } = "";
    public string? GenderCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public DateTime AdmittedAt { get; set; }
    public string? Diagnosis { get; set; }
    public string? DoctorName { get; set; }
    public string? DepartmentName { get; set; }
    public int? BedId { get; set; }
    public string? BedCode { get; set; }
    public string? WardName { get; set; }
    public int? NursingStationId { get; set; }
    public string? Allergies { get; set; }
    public bool IsMlc { get; set; }
    public bool IsVip { get; set; }
    public DateTime? VitalsAt { get; set; }
    public int? News2 { get; set; }
    public bool News2Red { get; set; }
    public int? Pulse { get; set; }
    public int? BpSystolic { get; set; }
    public int? BpDiastolic { get; set; }
    public int? SpO2 { get; set; }
    public decimal? TempF { get; set; }
    public string? FallRisk { get; set; }
    public string? SkinRisk { get; set; }
    public int NewOrders { get; set; }
    public int PendingTests { get; set; }
    // worked out in code
    public int MedsDue { get; set; }
    public int MedsOverdue { get; set; }
    public DateTime? NextDoseAt { get; set; }
    public DateTime? VitalsDueAt { get; set; }
    public bool VitalsOverdue { get; set; }
    public int FormsDue { get; set; }
    public int FormsOverdue { get; set; }
    public int SignPending { get; set; }
}

public sealed class NurVitalsInput
{
    public long AdmissionId { get; set; }
    public DateTime? TakenAt { get; set; }
    public int? Pulse { get; set; }
    public int? BpSystolic { get; set; }
    public int? BpDiastolic { get; set; }
    public int? RespRate { get; set; }
    public int? SpO2 { get; set; }
    public bool? OnOxygen { get; set; }
    public decimal? OxygenLpm { get; set; }
    public decimal? TempF { get; set; }
    public string? Consciousness { get; set; }
    public int? PainScore { get; set; }
    public int? Rbs { get; set; }
    public decimal? WeightKg { get; set; }
    public string? Note { get; set; }
}

public sealed class NurVitalsDto
{
    public long Id { get; set; }
    public DateTime TakenAt { get; set; }
    public int? Pulse { get; set; }
    public int? BpSystolic { get; set; }
    public int? BpDiastolic { get; set; }
    public int? RespRate { get; set; }
    public int? SpO2 { get; set; }
    public bool OnOxygen { get; set; }
    public decimal? OxygenLpm { get; set; }
    public decimal? TempF { get; set; }
    public string? Consciousness { get; set; }
    public int? PainScore { get; set; }
    public int? Rbs { get; set; }
    public decimal? WeightKg { get; set; }
    public int? News2 { get; set; }
    public bool News2Red { get; set; }
    public string? Note { get; set; }
    public string By { get; set; } = "";
    public DateTime? StruckAt { get; set; }
    public string? StruckBy { get; set; }
    public string? StruckReason { get; set; }
}

public sealed class NurMedOrderInput
{
    public long AdmissionId { get; set; }
    public int? DrugId { get; set; }
    public string? DrugName { get; set; }
    public string? Generic { get; set; }
    public string? Dose { get; set; }
    public string? RouteCode { get; set; }
    public string? FrequencyCode { get; set; }
    public string[]? Times { get; set; }
    public DateTime? StartAt { get; set; }
    public int? Days { get; set; }
    public string? PrnReason { get; set; }
    public string? Instructions { get; set; }
    public string? AllergyOverride { get; set; }
}

public sealed class NurMedOrderDto
{
    public long Id { get; set; }
    public long AdmissionId { get; set; }
    public int? DrugId { get; set; }
    public string DrugName { get; set; } = "";
    public string? Generic { get; set; }
    public string Dose { get; set; } = "";
    public string RouteCode { get; set; } = "";
    public string FrequencyCode { get; set; } = "";
    public string? FrequencyName { get; set; }
    public int IntervalDays { get; set; }
    public bool IsPrn { get; set; }
    public string? PrnReason { get; set; }
    public bool IsStat { get; set; }
    public DateTime StartAt { get; set; }
    public DateOnly StartDate { get; set; }
    public DateTime? EndAt { get; set; }
    public string? Instructions { get; set; }
    public string? AllergyOverride { get; set; }
    public string? DoctorName { get; set; }
    public string Status { get; set; } = "";
    public DateTime OrderedAt { get; set; }
    public string OrderedBy { get; set; } = "";
    public DateTime? AckAt { get; set; }
    public string? AckBy { get; set; }
    public DateTime? StoppedAt { get; set; }
    public string? StoppedBy { get; set; }
    public string? StopReason { get; set; }
    public string TimesText { get; set; } = "";
    public List<string> Times { get; set; } = new();
    public List<NurDoseDto> Doses { get; set; } = new();
    public List<NurDoseDto> PrnGiven { get; set; } = new();
}

public sealed class NurDoseDto
{
    public DateTime? At { get; set; }            // the scheduled time (NULL for an SOS dose)
    public string State { get; set; } = "";      // UPCOMING, DUE, OVERDUE, or the recorded status
    public long? AdminId { get; set; }
    public DateTime? GivenAt { get; set; }
    public string? Dose { get; set; }
    public string? Note { get; set; }
    public string? By { get; set; }
    public List<NurDoseDto>? Struck { get; set; }
}

public sealed class NurAdminRow
{
    public long Id { get; set; }
    public long MedOrderId { get; set; }
    public DateTime? ScheduledAt { get; set; }
    public string Status { get; set; } = "";
    public DateTime GivenAt { get; set; }
    public string? Dose { get; set; }
    public string? Note { get; set; }
    public string By { get; set; } = "";
    public DateTime? StruckAt { get; set; }
}

public sealed class NurMarInput
{
    public long MedOrderId { get; set; }
    public DateTime? ScheduledAt { get; set; }
    public string? Status { get; set; }
    public DateTime? GivenAt { get; set; }
    public string? Dose { get; set; }
    public string? Note { get; set; }
}

public sealed class NurOrderInput
{
    public long AdmissionId { get; set; }
    public int ServiceId { get; set; }
    public int? Qty { get; set; }
    public string? Priority { get; set; }
    public string? Remarks { get; set; }
}

public sealed class NurOrderDto
{
    public long Id { get; set; }
    public long AdmissionId { get; set; }
    public int ServiceId { get; set; }
    public string ServiceName { get; set; } = "";
    public string GroupCode { get; set; } = "";
    public string? GroupName { get; set; }
    public int Qty { get; set; }
    public string Priority { get; set; } = "";
    public string? Remarks { get; set; }
    public string? DoctorName { get; set; }
    public string Status { get; set; } = "";
    public DateTime OrderedAt { get; set; }
    public string OrderedBy { get; set; } = "";
    public DateTime? AckAt { get; set; }
    public string? AckBy { get; set; }
    public DateTime? DoneAt { get; set; }
    public string? DoneBy { get; set; }
    public string? DoneNote { get; set; }
    public DateTime? CancelledAt { get; set; }
    public string? CancelledBy { get; set; }
    public string? CancelReason { get; set; }
}

public sealed class NurIoInput
{
    public long AdmissionId { get; set; }
    public DateTime? At { get; set; }
    public string? Category { get; set; }
    public int? VolumeMl { get; set; }
    public string? Note { get; set; }
}

public sealed class NurIoDto
{
    public long Id { get; set; }
    public DateTime At { get; set; }
    public string Direction { get; set; } = "";
    public string Category { get; set; } = "";
    public int VolumeMl { get; set; }
    public string? Note { get; set; }
    public string By { get; set; } = "";
    public DateTime? StruckAt { get; set; }
    public string? StruckBy { get; set; }
    public string? StruckReason { get; set; }
}

public sealed class NurAssessmentInput
{
    public long AdmissionId { get; set; }
    public string? Kind { get; set; }
    public Dictionary<string, int>? Items { get; set; }
}

public sealed class NurAssessmentDto
{
    public long Id { get; set; }
    public string Kind { get; set; } = "";
    public string Data { get; set; } = "{}";
    public int Score { get; set; }
    public string Risk { get; set; } = "";
    public DateTime At { get; set; }
    public string By { get; set; } = "";
}

public sealed class NurNoteInput
{
    public long AdmissionId { get; set; }
    public string? Kind { get; set; }
    public string? Text { get; set; }
    public string? Situation { get; set; }
    public string? Background { get; set; }
    public string? Assessment { get; set; }
    public string? Recommendation { get; set; }
}

public sealed class NurNoteDto
{
    public long Id { get; set; }
    public string Kind { get; set; } = "";
    public string Text { get; set; } = "";
    public string? Data { get; set; }
    public DateTime At { get; set; }
    public string By { get; set; } = "";
    public DateTime? StruckAt { get; set; }
    public string? StruckBy { get; set; }
    public string? StruckReason { get; set; }
}

public sealed class NurTextRequest { public string? Text { get; set; } }
