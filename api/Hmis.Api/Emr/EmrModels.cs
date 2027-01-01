using System.Text.Json;

namespace Hmis.Api.Emr;

// ------------------------------------------------------------------ consultation (encounter)

public sealed record DiagnosisInput(string? IcdCode, string? Description, string? Kind, string? Remarks);

public sealed record MedicineInput(int? DrugId, string? DrugName, string? Generic, string? Dose, string? Frequency, string? Route,
    int? Days, decimal? Qty, string? Instruction, string? Remarks, string? AllergyOverride = null);

/// <summary>OrderId: an order already on this consultation (keep or change it); null for a new one.</summary>
public sealed record OrderInput(long? OrderId, int? ServiceId, int? Qty, string? Priority, string? Remarks);

public sealed record ReferralInput(long? ReferralId, int? ToDepartmentId, int? ToDoctorId, string? ExternalTo, string? Priority, string? Reason);

/// <summary>Version: the version the screen loaded (null for a new note). A save on top of someone else's newer save is refused.</summary>
public sealed record EncounterEdit(
    long? Version,
    string? Complaints, string? History, string? Examination, string? Impression, string? ClinicalNotes, string? Advice,
    decimal? TempF, int? Pulse, int? RespRate, int? BpSystolic, int? BpDiastolic, int? SpO2, decimal? WeightKg, decimal? HeightCm,
    int? FollowUpDays, DateOnly? FollowUpDate, string? FollowUpNote,
    string? Allergies, string? ChronicConditions,
    List<DiagnosisInput>? Diagnoses, List<MedicineInput>? Medicines, List<OrderInput>? Orders, List<ReferralInput>? Referrals,
    List<string>? AllergyCodes = null);

public sealed record AmendRequest(string? Reason);

public sealed class DiagnosisDto
{
    public string? IcdCode { get; set; }
    public string Description { get; set; } = "";
    public string Kind { get; set; } = "PROVISIONAL";
    public string? Remarks { get; set; }
}

public sealed class MedicineDto
{
    public int? DrugId { get; set; }
    public string DrugName { get; set; } = "";
    public string? Generic { get; set; }
    public string? Dose { get; set; }
    public string? Frequency { get; set; }
    public string? FrequencyName { get; set; }
    public string? Pattern { get; set; }
    public string? Route { get; set; }
    public int? Days { get; set; }
    public decimal? Qty { get; set; }
    public string? Instruction { get; set; }
    public string? Remarks { get; set; }
    /// <summary>Why it was prescribed although the patient is allergic to its class.</summary>
    public string? AllergyOverride { get; set; }
}

public sealed class OrderDto
{
    public long OrderId { get; set; }
    public int ServiceId { get; set; }
    public string? ServiceCode { get; set; }
    public string ServiceName { get; set; } = "";
    public string GroupCode { get; set; } = "";
    public int Qty { get; set; }
    public string Priority { get; set; } = "ROUTINE";
    public string? Remarks { get; set; }
    public string Status { get; set; } = "ORDERED";
    public string? BillNo { get; set; }
    public DateTime OrderedAt { get; set; }
    public string OrderedBy { get; set; } = "";
}

/// <summary>A test or procedure ordered for the patient, for the Reports tab.</summary>
public sealed class PatientOrderDto
{
    public long OrderId { get; set; }
    public long VisitId { get; set; }
    public DateOnly VisitDate { get; set; }
    public string DoctorName { get; set; } = "";
    public string ServiceName { get; set; } = "";
    public string GroupCode { get; set; } = "";
    public string? GroupName { get; set; }
    public int Qty { get; set; }
    public string Priority { get; set; } = "";
    public string? Remarks { get; set; }
    public string Status { get; set; } = "";
    public string? BillNo { get; set; }
    public DateTime OrderedAt { get; set; }
}

public sealed class ReferralDto
{
    public long ReferralId { get; set; }
    public long EncounterId { get; set; }
    public int? ToDepartmentId { get; set; }
    public string? ToDepartmentName { get; set; }
    public int? ToDoctorId { get; set; }
    public string? ToDoctorName { get; set; }
    public string? ExternalTo { get; set; }
    public string Priority { get; set; } = "ROUTINE";
    public string Reason { get; set; } = "";
    public string Status { get; set; } = "OPEN";
    public int FromDoctorId { get; set; }
    public string FromDoctorName { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    // For the "referred to me" list
    public string? Uhid { get; set; }
    public string? PatientName { get; set; }
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
    public string? Mobile { get; set; }
}

public sealed class EncounterDto
{
    // visit
    public long VisitId { get; set; }
    public string VisitNo { get; set; } = "";
    public DateOnly VisitDate { get; set; }
    public int TokenNo { get; set; }
    public string VisitType { get; set; } = "";
    public string VisitStatus { get; set; } = "";
    public string BillStatus { get; set; } = "";
    public int DoctorId { get; set; }
    public string DoctorName { get; set; } = "";
    public string? DoctorQualification { get; set; }
    public string? DoctorDesignation { get; set; }
    public string? DoctorRegistrationNo { get; set; }
    public int DepartmentId { get; set; }
    public string DepartmentName { get; set; } = "";
    // patient
    public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = "";
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
    public string? Mobile { get; set; }
    public string? BloodGroup { get; set; }
    public bool IsVip { get; set; }
    public string? PayerName { get; set; }
    public string? Allergies { get; set; }
    /// <summary>Allergen classes ticked for the patient (emr.Allergen codes).</summary>
    public List<string> AllergyCodes { get; set; } = new();
    public string? ChronicConditions { get; set; }
    // note
    public long? EncounterId { get; set; }
    /// <summary>NEW (nothing saved yet), DRAFT or FINAL.</summary>
    public string Status { get; set; } = "NEW";
    public long? Version { get; set; }
    public string? Complaints { get; set; }
    public string? History { get; set; }
    public string? Examination { get; set; }
    public string? Impression { get; set; }
    public string? ClinicalNotes { get; set; }
    public string? Advice { get; set; }
    public decimal? TempF { get; set; }
    public int? Pulse { get; set; }
    public int? RespRate { get; set; }
    public int? BpSystolic { get; set; }
    public int? BpDiastolic { get; set; }
    public int? SpO2 { get; set; }
    public decimal? WeightKg { get; set; }
    public decimal? HeightCm { get; set; }
    public int? FollowUpDays { get; set; }
    public DateOnly? FollowUpDate { get; set; }
    public string? FollowUpNote { get; set; }
    public int AmendCount { get; set; }
    public DateTime? CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public DateTime? FinalisedAt { get; set; }
    public string? FinalisedBy { get; set; }
    public List<DiagnosisDto> Diagnoses { get; set; } = new();
    public List<MedicineDto> Medicines { get; set; } = new();
    public List<OrderDto> Orders { get; set; } = new();
    public List<ReferralDto> Referrals { get; set; } = new();
    /// <summary>Open referrals other doctors made for this patient (to this doctor or department).</summary>
    public List<ReferralDto> ReferredIn { get; set; } = new();
}

internal sealed class EncounterHead
{
    public long VisitId { get; set; }
    public string VisitNo { get; set; } = "";
    public DateOnly VisitDate { get; set; }
    public int TokenNo { get; set; }
    public string VisitType { get; set; } = "";
    public string VisitStatus { get; set; } = "";
    public string BillStatus { get; set; } = "";
    public int FacilityId { get; set; }
    public long PatientId { get; set; }
    public int DoctorId { get; set; }
    public string DoctorName { get; set; } = "";
    public string? DoctorQualification { get; set; }
    public string? DoctorDesignation { get; set; }
    public string? DoctorRegistrationNo { get; set; }
    public int DepartmentId { get; set; }
    public string DepartmentName { get; set; } = "";
    public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = "";
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
    public string? Mobile { get; set; }
    public string? BloodGroup { get; set; }
    public bool IsVip { get; set; }
    public string? PayerName { get; set; }
    public string? Allergies { get; set; }
    public string? AllergyCodes { get; set; }
    public string? ChronicConditions { get; set; }
    public long? EncounterId { get; set; }
    public string? Status { get; set; }
    public long? Version { get; set; }
    public string? Complaints { get; set; }
    public string? History { get; set; }
    public string? Examination { get; set; }
    public string? Impression { get; set; }
    public string? ClinicalNotes { get; set; }
    public string? Advice { get; set; }
    public decimal? TempF { get; set; }
    public short? Pulse { get; set; }
    public short? RespRate { get; set; }
    public short? BpSystolic { get; set; }
    public short? BpDiastolic { get; set; }
    public short? SpO2 { get; set; }
    public decimal? WeightKg { get; set; }
    public decimal? HeightCm { get; set; }
    public short? FollowUpDays { get; set; }
    public DateOnly? FollowUpDate { get; set; }
    public string? FollowUpNote { get; set; }
    public short AmendCount { get; set; }
    public DateTime? CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public DateTime? FinalisedAt { get; set; }
    public string? FinalisedBy { get; set; }
}

internal sealed class OrderRow
{
    public long OrderId { get; set; }
    public int ServiceId { get; set; }
    public string Status { get; set; } = "";
    public string ServiceName { get; set; } = "";
}

internal sealed class ServicePick
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string GroupCode { get; set; } = "";
    public bool IsSystem { get; set; }
    public bool Active { get; set; }
}

// ------------------------------------------------------------------ worklist

public sealed class WorklistVisit
{
    public string VisitCategory { get; set; } = "OPD";
    public long VisitId { get; set; }
    public string VisitNo { get; set; } = "";
    public DateOnly VisitDate { get; set; }
    public int TokenNo { get; set; }
    public int DoctorId { get; set; }
    public string DoctorName { get; set; } = "";
    public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = "";
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
    public string? Mobile { get; set; }
    public bool IsVip { get; set; }
    public string VisitType { get; set; } = "";
    public string Status { get; set; } = "";
    public string BillStatus { get; set; } = "";
    public string? AppointmentTime { get; set; }
    public DateTime ArrivedAt { get; set; }
    public DateTime? CalledAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    /// <summary>null (not started), DRAFT or FINAL.</summary>
    public string? NoteStatus { get; set; }
    public string? Allergies { get; set; }
    public string? Diagnosis { get; set; }
    public bool Referred { get; set; }
}

internal sealed class WorklistRow
{
    public long VisitId { get; set; }
    public string VisitCategory { get; set; } = "OPD";
    public string VisitNo { get; set; } = "";
    public DateOnly VisitDate { get; set; }
    public int TokenNo { get; set; }
    public int DoctorId { get; set; }
    public string DoctorName { get; set; } = "";
    public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = "";
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
    public string? Mobile { get; set; }
    public bool IsVip { get; set; }
    public string VisitType { get; set; } = "";
    public string Status { get; set; } = "";
    public string BillStatus { get; set; } = "";
    public TimeSpan? AppointmentStart { get; set; }
    public DateTime ArrivedAt { get; set; }
    public DateTime? CalledAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? NoteStatus { get; set; }
    public string? Allergies { get; set; }
    public string? Diagnosis { get; set; }
    public bool Referred { get; set; }
}

public sealed class MyDoctor
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int DepartmentId { get; set; }
    public string DepartmentName { get; set; } = "";
}

public sealed class Worklist
{
    public DateOnly Date { get; set; }
    public MyDoctor? Me { get; set; }
    public int? DoctorId { get; set; }
    public List<WorklistVisit> Visits { get; set; } = new();
    public List<ReferralDto> Referrals { get; set; } = new();
}

// ------------------------------------------------------------------ history

public sealed class HistoryItem
{
    public long VisitId { get; set; }
    public DateOnly VisitDate { get; set; }
    public string DoctorName { get; set; } = "";
    public string DepartmentName { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Complaints { get; set; }
    public string? Impression { get; set; }
    public string? Advice { get; set; }
    public DateOnly? FollowUpDate { get; set; }
    public decimal? TempF { get; set; }
    public int? Pulse { get; set; }
    public int? BpSystolic { get; set; }
    public int? BpDiastolic { get; set; }
    public int? SpO2 { get; set; }
    public decimal? WeightKg { get; set; }
    public List<DiagnosisDto> Diagnoses { get; set; } = new();
    public List<MedicineDto> Medicines { get; set; } = new();
    public List<string> Orders { get; set; } = new();
}

internal sealed class HistoryRow
{
    public long EncounterId { get; set; }
    public long VisitId { get; set; }
    public DateOnly VisitDate { get; set; }
    public string DoctorName { get; set; } = "";
    public string DepartmentName { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Complaints { get; set; }
    public string? Impression { get; set; }
    public string? Advice { get; set; }
    public DateOnly? FollowUpDate { get; set; }
    public decimal? TempF { get; set; }
    public short? Pulse { get; set; }
    public short? BpSystolic { get; set; }
    public short? BpDiastolic { get; set; }
    public short? SpO2 { get; set; }
    public decimal? WeightKg { get; set; }
}

internal sealed class DiagRow
{
    public long EncounterId { get; set; }
    public string? IcdCode { get; set; }
    public string Description { get; set; } = "";
    public string Kind { get; set; } = "";
    public string? Remarks { get; set; }
}

internal sealed class MedRow
{
    public long EncounterId { get; set; }
    public int? DrugId { get; set; }
    public string DrugName { get; set; } = "";
    public string? Generic { get; set; }
    public string? Dose { get; set; }
    public string? Frequency { get; set; }
    public string? FrequencyName { get; set; }
    public string? Pattern { get; set; }
    public string? Route { get; set; }
    public short? Days { get; set; }
    public decimal? Qty { get; set; }
    public string? Instruction { get; set; }
    public string? Remarks { get; set; }
    public string? AllergyOverride { get; set; }
}

internal sealed class OrderNameRow
{
    public long EncounterId { get; set; }
    public string ServiceName { get; set; } = "";
}

// ------------------------------------------------------------------ masters

public sealed class DrugDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Generic { get; set; }
    public string? Form { get; set; }
    public string? Strength { get; set; }
    public string? DefaultDose { get; set; }
    public string? DefaultFrequency { get; set; }
    public string? DefaultRoute { get; set; }
    public int? DefaultDays { get; set; }
    public string? DefaultInstruction { get; set; }
    public bool Active { get; set; }
    /// <summary>Set on a pharmacy item (item master) not yet in the drug list: Id is 0 until it is picked
    /// (POST /api/emr/drugs/from-item adds it to the drug list and links the item).</summary>
    public int? ItemId { get; set; }
    public string? ItemCode { get; set; }
    public string? Manufacturer { get; set; }
}

public sealed record DrugEdit(string? Name, string? Generic, string? Form, string? Strength, string? DefaultDose, string? DefaultFrequency,
    string? DefaultRoute, int? DefaultDays, string? DefaultInstruction, bool? Active);

public sealed class FrequencyDto
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Pattern { get; set; }
    public decimal? PerDay { get; set; }
}

public sealed class IcdDto
{
    public string Code { get; set; } = "";
    public string Description { get; set; } = "";
}

public sealed class OrderableService
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string GroupCode { get; set; } = "";
    public string? GroupName { get; set; }
}

public sealed class TemplateDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int? DoctorId { get; set; }
    public bool Shared { get; set; }
    public JsonElement Content { get; set; }
    public string CreatedBy { get; set; } = "";
}

internal sealed class TemplateRow
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int? DoctorId { get; set; }
    public string ContentJson { get; set; } = "{}";
    public string CreatedBy { get; set; } = "";
}

/// <summary>Shared: for every doctor (needs emr.masters); otherwise for the signed-in doctor.</summary>
public sealed record TemplateEdit(string? Name, bool? Shared, JsonElement? Content);

// ------------------------------------------------------------------ certificates

public sealed record CertificateEdit(long? VisitId, string? Uhid, string? Kind, DateOnly? FromDate, DateOnly? ToDate, string? Diagnosis, string? Remarks);

public sealed class CertificateDto
{
    public long Id { get; set; }
    public string CertNo { get; set; } = "";
    public string Kind { get; set; } = "";
    public DateOnly? FromDate { get; set; }
    public DateOnly? ToDate { get; set; }
    public string? Diagnosis { get; set; }
    public string? Remarks { get; set; }
    public string Status { get; set; } = "";
    public string? CancelReason { get; set; }
    public DateTime IssuedAt { get; set; }
    public string IssuedBy { get; set; } = "";
    public long? VisitId { get; set; }
    public DateOnly? VisitDate { get; set; }
    public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = "";
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
    public int DoctorId { get; set; }
    public string DoctorName { get; set; } = "";
    public string? DoctorQualification { get; set; }
    public string? DoctorRegistrationNo { get; set; }
    public string? DepartmentName { get; set; }
}
