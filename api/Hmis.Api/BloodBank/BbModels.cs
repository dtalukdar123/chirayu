namespace Hmis.Api.BloodBank;

/// <summary>A blood component (change 068): shelf life, kind (for compatibility) and the bill service charged for a unit.</summary>
public sealed class BbComponentDto
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public int ShelfLifeDays { get; set; }
    public string? Storage { get; set; }
    public int? DefaultMl { get; set; }
    public string? ServiceCode { get; set; }
    public string? ServiceName { get; set; }
    public decimal? Price { get; set; }
    public bool Active { get; set; }
}

public sealed record BbComponentEdit(string? Name, int? ShelfLifeDays, string? Storage, int? DefaultMl, string? ServiceCode, bool? Active);

public sealed class BbDonorDto
{
    public int Id { get; set; }
    public string DonorNo { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Gender { get; set; }
    public DateTime? Dob { get; set; }
    public string? Mobile { get; set; }
    public string? BloodGroup { get; set; }
    public string? Address { get; set; }
    public string? IdProof { get; set; }
    public DateTime? DeferredUntil { get; set; }
    public string? DeferReason { get; set; }
    public bool Active { get; set; }
    public int Donations { get; set; }
    public DateTime? LastDonatedAt { get; set; }
}

public sealed record BbDonorEdit(string? Name, string? Gender, DateOnly? Dob, string? Mobile, string? BloodGroup, string? Address, string? IdProof);

public sealed class BbDonationDto
{
    public long Id { get; set; }
    public string? BagNo { get; set; }
    public int DonorId { get; set; }
    public string DonorNo { get; set; } = "";
    public string DonorName { get; set; } = "";
    public string? Gender { get; set; }
    public DateTime? Dob { get; set; }
    public string DonationType { get; set; } = "";
    public string? ForUhid { get; set; }
    public string? ForPatientName { get; set; }
    public string? CampName { get; set; }
    public decimal? WeightKg { get; set; }
    public decimal? HbGdl { get; set; }
    public int? BpSys { get; set; }
    public int? BpDia { get; set; }
    public int? Pulse { get; set; }
    public decimal? TempC { get; set; }
    public bool Accepted { get; set; }
    public string? DeferReason { get; set; }
    public string? BagType { get; set; }
    public int? VolumeMl { get; set; }
    public string Status { get; set; } = "";
    public DateTime ScreenedAt { get; set; }
    public string ScreenedBy { get; set; } = "";
    public string? BloodGroup { get; set; }
    public string? DonorGroup { get; set; }
    public string? Hiv { get; set; }
    public string? Hbsag { get; set; }
    public string? Hcv { get; set; }
    public string? Syphilis { get; set; }
    public string? Malaria { get; set; }
    public string? AntibodyScreen { get; set; }
    public DateTime? TestedAt { get; set; }
    public string? TestedBy { get; set; }
    public DateTime? SeparatedAt { get; set; }
    public string? DiscardReason { get; set; }
    public List<BbUnitDto> Units { get; set; } = new();
}

public sealed record BbDonationInput(int DonorId, string? DonationType, string? ForUhid, string? CampName, decimal? WeightKg, decimal? HbGdl,
    int? BpSys, int? BpDia, int? Pulse, decimal? TempC, bool Accepted, string? DeferReason, int? DeferDays, string? BagType, int? VolumeMl);
public sealed record BbDonationTest(string? BloodGroup, string? Hiv, string? Hbsag, string? Hcv, string? Syphilis, string? Malaria, string? AntibodyScreen);
public sealed record BbPart(string? Code, int? VolumeMl);
public sealed record BbSeparate(List<BbPart>? Parts);

public sealed class BbUnitDto
{
    public long Id { get; set; }
    public string UnitNo { get; set; } = "";
    public long? DonationId { get; set; }
    public string? BagNo { get; set; }
    public string ComponentCode { get; set; } = "";
    public string? ComponentName { get; set; }
    public string? Kind { get; set; }
    public string BloodGroup { get; set; } = "";
    public int? VolumeMl { get; set; }
    public DateTime CollectedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public bool Expired { get; set; }
    public string Source { get; set; } = "OWN";
    public string? SourceNote { get; set; }
    public string Status { get; set; } = "";
    public long? RequestId { get; set; }
    public string? RequestNo { get; set; }
    public string? PatientName { get; set; }
    public string? DiscardReason { get; set; }
    /// <summary>For a request: the unit is the same ABO and Rh group as the patient.</summary>
    public bool Identical { get; set; }
}

public sealed record BbOutsideUnit(string? UnitNo, string? ComponentCode, string? BloodGroup, int? VolumeMl, DateTime? CollectedAt, DateTime? ExpiresAt, string? SourceNote);

public sealed class BbRequestDto
{
    public long Id { get; set; }
    public string RequestNo { get; set; } = "";
    public long PatientId { get; set; }
    public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = "";
    public string? Gender { get; set; }
    public DateTime? Dob { get; set; }
    public string? Mobile { get; set; }
    public string? RegisteredGroup { get; set; }
    public long? AdmissionId { get; set; }
    public string? IpNo { get; set; }
    public string? WardBed { get; set; }
    public long? BillId { get; set; }
    public string? BillNo { get; set; }
    public long? NurOrderId { get; set; }
    public string ComponentCode { get; set; } = "";
    public string? ComponentName { get; set; }
    public string? Kind { get; set; }
    public int Units { get; set; }
    public string Priority { get; set; } = "ROUTINE";
    public string? Indication { get; set; }
    public string? DoctorName { get; set; }
    public DateTime RequestedAt { get; set; }
    public string RequestedBy { get; set; } = "";
    public string Status { get; set; } = "";
    public string? PatientGroup { get; set; }
    public string? AntibodyScreen { get; set; }
    public DateTime? SampleAt { get; set; }
    public string? SampleBy { get; set; }
    public int Reserved { get; set; }
    public int Issued { get; set; }
    public string? CancelReason { get; set; }
    public List<BbCrossMatchDto> CrossMatches { get; set; } = new();
}

public sealed class BbCrossMatchDto
{
    public long Id { get; set; }
    public long RequestId { get; set; }
    public long UnitId { get; set; }
    public string UnitNo { get; set; } = "";
    public string? ComponentName { get; set; }
    public string? BloodGroup { get; set; }
    public int? VolumeMl { get; set; }
    public DateTime ExpiresAt { get; set; }
    public string Result { get; set; } = "";
    public string? Method { get; set; }
    public string? Note { get; set; }
    public DateTime DoneAt { get; set; }
    public string DoneBy { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime? IssuedAt { get; set; }
    public string? IssuedBy { get; set; }
    public string? IssuedTo { get; set; }
    public DateTime? ReturnedAt { get; set; }
    public string? ReturnReason { get; set; }
    public DateTime? TransfusedAt { get; set; }
    public DateTime? ReactionAt { get; set; }
    public string? ReactionType { get; set; }
    public string? Severity { get; set; }
    public string? ReactionNote { get; set; }
}

public sealed record BbRequestInput(string? Uhid, long? AdmissionId, string? ComponentCode, int? Units, string? Priority, string? Indication);
public sealed record BbSample(string? BloodGroup, string? AntibodyScreen, bool? Confirm);
public sealed record BbCrossMatchInput(long UnitId, string? Result, string? Method, string? Note);
public sealed record BbIssue(List<long>? CrossMatchIds, string? IssuedTo);
public sealed record BbReturn(string? Text, bool? ToStock);
public sealed record BbReaction(string? Type, string? Severity, string? Note);
public sealed record BbText(string? Text);
