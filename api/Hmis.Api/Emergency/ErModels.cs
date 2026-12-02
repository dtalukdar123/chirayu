namespace Hmis.Api.Emergency;

public sealed record ErBayDto(int Id, string Code, string Name, string Zone, int SortOrder, bool Active, long? OccupiedBy, string? OccupiedByErNo, string? OccupiedByName);
public sealed record ErBayEdit(string? Code, string? Name, string? Zone, int? SortOrder, bool? Active);
public sealed record ErDoctorDto(int Id, string Name, string? DepartmentName, bool IsEmergency, decimal Fee);
public sealed record ErDeptDto(int Id, string Name);

/// <summary>Registering an emergency patient. Either an existing patient (Uhid), or a new one (name, gender, age, mobile), or an unknown patient.</summary>
public sealed class ErRegister
{
    public string? Uhid { get; set; }
    public bool Unknown { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
    public int? AgeYears { get; set; }
    public string? Mobile { get; set; }
    public string? IdentifyingMarks { get; set; }
    public string? ArrivalMode { get; set; }
    public string? ReferredFrom { get; set; }
    public string? BroughtBy { get; set; }
    public string? BroughtByPhone { get; set; }
    public string? BroughtByRelation { get; set; }
    public string? ChiefComplaint { get; set; }
    public ErMlc? Mlc { get; set; }
    public ErTriage? Triage { get; set; }
    public int? DoctorId { get; set; }
}

public sealed class ErMlc
{
    public bool IsMlc { get; set; }
    public string? MlcType { get; set; }
    public string? PoliceStation { get; set; }
    public DateTime? PoliceInformedAt { get; set; }
    public string? PoliceOfficer { get; set; }
    public string? Notes { get; set; }
}

public sealed class ErTriage
{
    public string? Level { get; set; }
    public short? Pulse { get; set; }
    public short? BpSystolic { get; set; }
    public short? BpDiastolic { get; set; }
    public short? RespRate { get; set; }
    public short? SpO2 { get; set; }
    public decimal? TempF { get; set; }
    public byte? Gcs { get; set; }
    public byte? PainScore { get; set; }
    public short? Rbs { get; set; }
    public int? BayId { get; set; }
}

public sealed record ErIdRequest(int? Id);
public sealed record ErTextRequest(string? Text);

public sealed class ErDispose
{
    public string? Disposition { get; set; }
    public string? Note { get; set; }
    public string? ReferredTo { get; set; }
    public DateTime? DeathAt { get; set; }
    public string? CauseOfDeath { get; set; }
    // admission
    public int? DepartmentId { get; set; }
    public int? AdmitDoctorId { get; set; }
    public string? WardClassCode { get; set; }
    public string? Diagnosis { get; set; }
    public bool Urgent { get; set; } = true;
    // shifted to the operation theatre (OT)
    public string? Procedure { get; set; }
    public int? SurgeonId { get; set; }
}

/// <summary>The emergency case sheet (change 042). Data is the emergency part (JSON); Encounter is the doctor's note of the visit.</summary>
public sealed class ErCaseSheetSave
{
    public long? Version { get; set; }
    public System.Text.Json.JsonElement Data { get; set; }
    public Hmis.Api.Emr.EncounterEdit? Encounter { get; set; }
    public bool Finish { get; set; }
}

public sealed class ErCaseSheetDto
{
    public ErVisitDto Visit { get; set; } = new();
    public System.Text.Json.JsonElement? Data { get; set; }
    public long? Version { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public Hmis.Api.Emr.EncounterDto? Encounter { get; set; }
}

public sealed class ErRow
{
    public long Id { get; set; }
    public string ErNo { get; set; } = "";
    public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = "";
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
    public bool IsUnknown { get; set; }
    public DateTime ArrivedAt { get; set; }
    public string ArrivalMode { get; set; } = "";
    public string ChiefComplaint { get; set; } = "";
    public bool IsMlc { get; set; }
    public string? MlcNo { get; set; }
    public bool PoliceInformed { get; set; }
    public string? TriageLevel { get; set; }
    public DateTime? TriagedAt { get; set; }
    public short? Pulse { get; set; }
    public short? BpSystolic { get; set; }
    public short? BpDiastolic { get; set; }
    public short? RespRate { get; set; }
    public short? SpO2 { get; set; }
    public decimal? TempF { get; set; }
    public byte? Gcs { get; set; }
    public byte? PainScore { get; set; }
    public short? Rbs { get; set; }
    public int? BayId { get; set; }
    public string? BayCode { get; set; }
    public string? BayZone { get; set; }
    public int? DoctorId { get; set; }
    public string? DoctorName { get; set; }
    public long? VisitId { get; set; }
    public string Status { get; set; } = "";
    public DateTime? SeenAt { get; set; }
    public string? NoteStatus { get; set; }        // DRAFT / FINAL of the doctor's note
    public int OrdersPending { get; set; }
    public string? AdviceStatus { get; set; }
    public string? IpNo { get; set; }
    public string? Disposition { get; set; }
    public DateTime? DisposedAt { get; set; }
    public string? Allergies { get; set; }
}

public sealed class ErEventDto
{
    public DateTime At { get; set; }
    public string Kind { get; set; } = "";
    public string Text { get; set; } = "";
    public string By { get; set; } = "";
    public string? ByName { get; set; }
}

public sealed class ErVisitDto
{
    public long Id { get; set; }
    public string ErNo { get; set; } = "";
    public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = "";
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
    public string? Mobile { get; set; }
    public bool IsUnknown { get; set; }
    public string? IdentifyingMarks { get; set; }
    public DateTime ArrivedAt { get; set; }
    public string ArrivalMode { get; set; } = "";
    public string? ReferredFrom { get; set; }
    public string? BroughtBy { get; set; }
    public string? BroughtByPhone { get; set; }
    public string? BroughtByRelation { get; set; }
    public string ChiefComplaint { get; set; } = "";
    public bool IsMlc { get; set; }
    public string? MlcNo { get; set; }
    public string? MlcType { get; set; }
    public string? PoliceStation { get; set; }
    public DateTime? PoliceInformedAt { get; set; }
    public string? PoliceOfficer { get; set; }
    public string? MlcNotes { get; set; }
    public string? TriageLevel { get; set; }
    public DateTime? TriagedAt { get; set; }
    public string? TriagedBy { get; set; }
    public short? Pulse { get; set; }
    public short? BpSystolic { get; set; }
    public short? BpDiastolic { get; set; }
    public short? RespRate { get; set; }
    public short? SpO2 { get; set; }
    public decimal? TempF { get; set; }
    public byte? Gcs { get; set; }
    public byte? PainScore { get; set; }
    public short? Rbs { get; set; }
    public int? BayId { get; set; }
    public string? BayCode { get; set; }
    public string? BayName { get; set; }
    public string? BayZone { get; set; }
    public int? DoctorId { get; set; }
    public string? DoctorName { get; set; }
    public long? VisitId { get; set; }
    public string? VisitNo { get; set; }
    public string? VisitBillStatus { get; set; }
    public string Status { get; set; } = "";
    public DateTime? SeenAt { get; set; }
    public string? Disposition { get; set; }
    public DateTime? DisposedAt { get; set; }
    public string? DisposedBy { get; set; }
    public string? DispositionNote { get; set; }
    public string? ReferredTo { get; set; }
    public DateTime? DeathAt { get; set; }
    public string? CauseOfDeath { get; set; }
    public long? AdviceId { get; set; }
    public string? AdviceStatus { get; set; }
    public string? IpNo { get; set; }
    public string? CancelReason { get; set; }
    public string? OtProcedure { get; set; }
    public string? OtSurgeonName { get; set; }
    public string? NoteStatus { get; set; }
    public string? Impression { get; set; }
    public string? Diagnoses { get; set; }
    public int OrdersPending { get; set; }
    public string? Allergies { get; set; }
    public string Version { get; set; } = "";
    public List<ErEventDto> Events { get; set; } = new();
}
