namespace Hmis.Api.Radiology;

/// <summary>A radiology study (change 067), with the patient, where it came from, its progress and its report.</summary>
public sealed class RadStudyDto
{
    public long Id { get; set; }
    public string? AccessionNo { get; set; }
    public long PatientId { get; set; }
    public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = "";
    public string? Gender { get; set; }
    public DateTime? Dob { get; set; }
    public string? Mobile { get; set; }
    public bool IsVip { get; set; }
    public long? BillId { get; set; }
    /// <summary>The OP bill no., or the IP no. for a study ordered on the ward.</summary>
    public string? BillNo { get; set; }
    public long? AdmissionId { get; set; }
    public string? IpNo { get; set; }
    public string? WardBed { get; set; }
    public int ServiceId { get; set; }
    public string? ServiceCode { get; set; }
    public string ServiceName { get; set; } = "";
    public string? ModalityCode { get; set; }
    public string? ModalityName { get; set; }
    public string? DoctorName { get; set; }
    public string Priority { get; set; } = "ROUTINE";
    public string Status { get; set; } = "ORDERED";
    public string? ClinicalNote { get; set; }
    public DateTime OrderedAt { get; set; }
    public DateTime? ScheduledFor { get; set; }
    public DateTime? ArrivedAt { get; set; }
    public string? ArrivedBy { get; set; }
    public DateTime? DoneAt { get; set; }
    public string? DoneBy { get; set; }
    public string? ContrastGiven { get; set; }
    public int? Films { get; set; }
    public string? TechNote { get; set; }
    public string? Technique { get; set; }
    public string? Findings { get; set; }
    public string? Impression { get; set; }
    public bool IsCritical { get; set; }
    public DateTime? ReportedAt { get; set; }
    public string? ReportedBy { get; set; }
    public string? ReportedByName { get; set; }
    public DateTime? VerifiedAt { get; set; }
    public string? VerifiedBy { get; set; }
    public string? VerifiedByName { get; set; }
    public string? Addendum { get; set; }
    public DateTime? DispatchedAt { get; set; }
    public string? DispatchedTo { get; set; }
    public string? Preparation { get; set; }
    public bool NeedsContrast { get; set; }
    public int? TemplateId { get; set; }
    public string? CancelReason { get; set; }
}

public sealed class RadTemplateDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? ModalityCode { get; set; }
    public string? ModalityName { get; set; }
    public string? Technique { get; set; }
    public string? Findings { get; set; }
    public string? Impression { get; set; }
    public bool Active { get; set; }
    public int UsedBy { get; set; }
}

public sealed record RadTemplateEdit(string? Name, string? ModalityCode, string? Technique, string? Findings, string? Impression, bool? Active);

/// <summary>A radiology service and its set-up: modality (its service type), preparation, default template.</summary>
public sealed class RadTestDto
{
    public int ServiceId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? ModalityCode { get; set; }
    public string? ModalityName { get; set; }
    public decimal Price { get; set; }
    public bool Active { get; set; }
    public int? TemplateId { get; set; }
    public string? TemplateName { get; set; }
    public string? Preparation { get; set; }
    public bool NeedsContrast { get; set; }
}

public sealed record RadTestEdit(int? TemplateId, string? Preparation, bool? NeedsContrast);
public sealed record RadSchedule(DateTime? ScheduledFor);
public sealed record RadDone(string? ContrastGiven, int? Films, string? TechNote);
public sealed record RadReport(string? Technique, string? Findings, string? Impression, bool? IsCritical, bool? Verify);
public sealed record RadText(string? Text);
