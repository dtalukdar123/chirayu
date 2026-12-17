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
    public int? MaxHours { get; set; }
}

public sealed record BbComponentEdit(string? Name, int? ShelfLifeDays, string? Storage, int? DefaultMl, string? ServiceCode, bool? Active, int? MaxHours);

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
    public string? RelationType { get; set; }
    public string? RelationName { get; set; }
    public string? MaritalStatus { get; set; }
    public string? Occupation { get; set; }
    public string? Email { get; set; }
    public string? City { get; set; }
    public string? District { get; set; }
    public string? StateCode { get; set; }
    public string? Pincode { get; set; }
    public string? IdType { get; set; }
    public string? IdLast4 { get; set; }
    public string? DonorType { get; set; }
    public bool MayCall { get; set; }
    public string? PreferredContact { get; set; }
    public string? Organisation { get; set; }
    public string? Notes { get; set; }
    /// <summary>When the donor may give whole blood again (90 days after the last donation, 120 for women), or after a deferral.</summary>
    public DateTime? NextEligible { get; set; }
}

public sealed record BbDonorEdit(string? Name, string? Gender, DateOnly? Dob, string? Mobile, string? BloodGroup, string? Address, string? IdProof,
    string? RelationType, string? RelationName, string? MaritalStatus, string? Occupation, string? Email, string? City, string? District, string? StateCode,
    string? Pincode, string? IdType, string? IdNumber, string? DonorType, bool? MayCall, string? PreferredContact, string? Organisation, string? Notes);

public sealed class BbQuestionDto
{
    public string Code { get; set; } = "";
    public string Category { get; set; } = "";
    public string Text { get; set; } = "";
    public string? TextHi { get; set; }
    public string AppliesTo { get; set; } = "A";
    public string DeferType { get; set; } = "";
    public int DeferDays { get; set; }
    public bool AskWhen { get; set; }
    public int SortOrder { get; set; }
    public bool Active { get; set; }
}
public sealed record BbQuestionEdit(string? Category, string? Text, string? TextHi, string? AppliesTo, string? DeferType, int? DeferDays, bool? AskWhen, int? SortOrder, bool? Active);

public sealed class BbCampDto
{
    public int Id { get; set; }
    public string CampNo { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Organiser { get; set; }
    public string? OrganiserContact { get; set; }
    public string Venue { get; set; } = "";
    public string? City { get; set; }
    public DateTime CampDate { get; set; }
    public TimeSpan? StartTime { get; set; }
    public TimeSpan? EndTime { get; set; }
    public int? TargetUnits { get; set; }
    public string? MedicalOfficer { get; set; }
    public string? Team { get; set; }
    public string Status { get; set; } = "";
    public string? Note { get; set; }
    public int Registered { get; set; }
    public int Deferred { get; set; }
    public int Collected { get; set; }
}
public sealed record BbCampEdit(string? Name, string? Organiser, string? OrganiserContact, string? Venue, string? City, DateOnly? CampDate, string? StartTime, string? EndTime,
    int? TargetUnits, string? MedicalOfficer, string? Team, string? Status, string? Note);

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
    public int? CampId { get; set; }
    public string? CampNo { get; set; }
    public string? Answers { get; set; }
    public string? MedicineNote { get; set; }
    public DateTime? ConsentAt { get; set; }
    public string? ConsentLanguage { get; set; }
    public string? ConsentWitness { get; set; }
    public bool Signed { get; set; }
    public string? HbMethod { get; set; }
    public int? HeightCm { get; set; }
    public bool? GeneralOk { get; set; }
    public bool? ArmOk { get; set; }
    public string? ExamNote { get; set; }
    public DateTime? ExaminedAt { get; set; }
    public string? ExaminedBy { get; set; }
    public string? DeferType { get; set; }
    public DateTime? DeferUntil { get; set; }
    public bool NoPlatelets { get; set; }
    public string? BagMake { get; set; }
    public string? BagLot { get; set; }
    public DateTime? BagExpiry { get; set; }
    public string? Anticoagulant { get; set; }
    public string? SegmentNo { get; set; }
    public string? Arm { get; set; }
    public DateTime? CollectionStart { get; set; }
    public DateTime? CollectionEnd { get; set; }
    public int? CollectedMl { get; set; }
    public string? CollectionResult { get; set; }
    public string? Phlebotomist { get; set; }
    public string? CollectionNote { get; set; }
    public string? ReactionType { get; set; }
    public string? ReactionSeverity { get; set; }
    public string? ReactionAt { get; set; }
    public string? ReactionCare { get; set; }
    public int? ObservedMinutes { get; set; }
    public bool? Refreshment { get; set; }
    public bool? CertificateGiven { get; set; }
    public DateTime? AftercareAt { get; set; }
    public string? AntiA { get; set; }
    public string? AntiB { get; set; }
    public string? AntiAB { get; set; }
    public string? AntiD { get; set; }
    public string? ACells { get; set; }
    public string? BCells { get; set; }
    public string? OCells { get; set; }
    public string? WeakD { get; set; }
    public string? GroupMethod { get; set; }
    public string? GroupNote { get; set; }
    public DateTime? GroupedAt { get; set; }
    public string? GroupedBy { get; set; }
    public string? GroupResolvedBy { get; set; }
    public string? NotifyStatus { get; set; }
    public DateTime? NotifiedAt { get; set; }
    public string? NotifiedBy { get; set; }
    public string? NotifyMethod { get; set; }
    public string? ReferredTo { get; set; }
    public string? NotifyNote { get; set; }
    public DateTime? ReleasedAt { get; set; }
    public string? ReleasedBy { get; set; }
    public List<BbTtiDto> Tti { get; set; } = new();
    public List<BbUnitDto> Units { get; set; } = new();
}

public sealed class BbTtiDto
{
    public long Id { get; set; }
    public string Marker { get; set; } = "";
    public int Run { get; set; }
    public string Method { get; set; } = "";
    public string KitName { get; set; } = "";
    public string KitLot { get; set; } = "";
    public DateTime KitExpiry { get; set; }
    public decimal? OdValue { get; set; }
    public decimal? CutOff { get; set; }
    public string Result { get; set; } = "";
    public DateTime DoneAt { get; set; }
    public string DoneBy { get; set; } = "";
}
public sealed class BbKitDto
{
    public string Marker { get; set; } = "";
    public string Method { get; set; } = "";
    public string KitName { get; set; } = "";
    public string KitLot { get; set; } = "";
    public DateTime KitExpiry { get; set; }
}
public sealed record BbGrouping(string? AntiA, string? AntiB, string? AntiAB, string? AntiD, string? ACells, string? BCells, string? OCells, string? WeakD,
    string? Method, string? AntibodyScreen, string? Note, string? ResolveGroup);
public sealed record BbTtiRun(string? Marker, string? Method, string? KitName, string? KitLot, DateOnly? KitExpiry, string? Result, decimal? OdValue, decimal? CutOff);
public sealed record BbTti(List<BbTtiRun>? Tests);
public sealed record BbNotify(string? Status, string? Method, string? ReferredTo, string? Note);

public sealed class BbQcSpecDto
{
    public string ComponentCode { get; set; } = "";
    public string Parameter { get; set; } = "";
    public string Label { get; set; } = "";
    public string? UnitText { get; set; }
    public decimal? MinValue { get; set; }
    public decimal? MaxValue { get; set; }
}
public sealed class BbQcDto
{
    public long Id { get; set; }
    public long UnitId { get; set; }
    public string UnitNo { get; set; } = "";
    public string ComponentCode { get; set; } = "";
    public string Parameter { get; set; } = "";
    public decimal Value { get; set; }
    public bool Pass { get; set; }
    public string? Note { get; set; }
    public DateTime DoneAt { get; set; }
    public string DoneBy { get; set; } = "";
}
public sealed record BbQcValue(string? Parameter, decimal? Value);
public sealed record BbQcInput(List<BbQcValue>? Values, bool? UsedUp, string? Note);

public sealed record BbAnswer(string? Code, bool Yes, DateOnly? When);
/// <summary>Step 1: the donor answers the questionnaire and signs the consent.</summary>
public sealed record BbVisitStart(int DonorId, string? DonationType, string? ForUhid, int? CampId, List<BbAnswer>? Answers, string? MedicineNote,
    bool? ConsentRead, bool? ConsentTests, bool? ConsentResults, bool? ConsentTruthful, string? ConsentLanguage, string? Signature, string? ConsentWitness);
/// <summary>Step 2: the medical officer examines the donor; FIT (with the bag) or DEFER.</summary>
public sealed record BbExam(decimal? WeightKg, int? HeightCm, decimal? HbGdl, string? HbMethod, int? BpSys, int? BpDia, int? Pulse, decimal? TempC,
    bool? GeneralOk, bool? ArmOk, string? Note, string? Decision, string? DeferReason, int? DeferDays, bool? Permanent, string? BagType, int? VolumeMl);
/// <summary>Step 3: phlebotomy.</summary>
public sealed record BbCollect(string? BagMake, string? BagLot, DateOnly? BagExpiry, string? Anticoagulant, string? SegmentNo, string? Arm,
    DateTime? Start, DateTime? End, int? CollectedMl, string? Result, string? Note);
/// <summary>Step 4: after the donation.</summary>
public sealed record BbAftercare(int? ObservedMinutes, bool? Refreshment, bool? CertificateGiven, string? ReactionType, string? ReactionSeverity, string? ReactionAt, string? ReactionCare);
public sealed record BbPart(string? Code, int? VolumeMl, string? Location);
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
    public DateTime? PreparedAt { get; set; }
    public string? Location { get; set; }
    public DateTime? ReleasedAt { get; set; }
    public int QcCount { get; set; }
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
    public string? RequisitionNo { get; set; }
    public string? Diagnosis { get; set; }
    public string? IndicationCode { get; set; }
    public decimal? HbGdl { get; set; }
    public int? Platelets { get; set; }
    public decimal? Inr { get; set; }
    public DateTime? RequiredBy { get; set; }
    public bool? PrevTransfusion { get; set; }
    public string? PrevTransfusionNote { get; set; }
    public bool? PrevReaction { get; set; }
    public string? PrevReactionNote { get; set; }
    public int? Pregnancies { get; set; }
    public string? Special { get; set; }
    public bool? ConsentTaken { get; set; }
    public string? ConsentBy { get; set; }
    public string? SampleStatus { get; set; }
    public DateTime? SampleCollectedAt { get; set; }
    public string? SampleCollectedBy { get; set; }
    public DateTime? SampleReceivedAt { get; set; }
    public string? SampleReceivedBy { get; set; }
    public string? SampleRejectReason { get; set; }
    public string? AntiA { get; set; }
    public string? AntiB { get; set; }
    public string? AntiD { get; set; }
    public string? ACells { get; set; }
    public string? BCells { get; set; }
    public string? GroupNote { get; set; }
    public string? GroupResolvedBy { get; set; }
    public string? Dat { get; set; }
    public string? AntibodyNote { get; set; }
    /// <summary>Earlier groups of this patient found by the blood centre (history check).</summary>
    public string? PreviousGroup { get; set; }
    public List<BbCrossMatchDto> CrossMatches { get; set; } = new();
    public List<BbReactionDto> Reactions { get; set; } = new();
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
    public string? IsResult { get; set; }
    public string? AhgResult { get; set; }
    public bool? ChkVisual { get; set; }
    public bool? ChkLabel { get; set; }
    public bool? ChkExpiry { get; set; }
    public bool? ChkPatient { get; set; }
    public bool? ChkCold { get; set; }
    public string? IssuedToRole { get; set; }
    public DateTime? BedsideAt { get; set; }
    public string? BedsideBy { get; set; }
    public string? BedsideBy2 { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public int? VolumeGivenMl { get; set; }
    public string? Vitals { get; set; }
    public string? TransfusionNote { get; set; }
    public bool StoppedEarly { get; set; }
}

public sealed class BbReactionDto
{
    public long Id { get; set; }
    public long CrossMatchId { get; set; }
    public long RequestId { get; set; }
    public string? UnitNo { get; set; }
    public string? RequestNo { get; set; }
    public string? Uhid { get; set; }
    public string? PatientName { get; set; }
    public string? ComponentName { get; set; }
    public string? UnitGroup { get; set; }
    public string? PatientGroup { get; set; }
    public DateTime ReportedAt { get; set; }
    public string ReportedBy { get; set; } = "";
    public string Symptoms { get; set; } = "";
    public int? OnsetMinutes { get; set; }
    public decimal? TempC { get; set; }
    public int? Pulse { get; set; }
    public int? BpSys { get; set; }
    public int? BpDia { get; set; }
    public int? Rr { get; set; }
    public int? Spo2 { get; set; }
    public bool TransfusionStopped { get; set; }
    public int? VolumeGivenMl { get; set; }
    public string ActionTaken { get; set; } = "";
    public string? PostGroup { get; set; }
    public string? PostDat { get; set; }
    public string? RepeatXm { get; set; }
    public string? BagCulture { get; set; }
    public string? PlasmaHb { get; set; }
    public string? UrineHb { get; set; }
    public string? InvestigationNote { get; set; }
    public string? ReactionType { get; set; }
    public string? Severity { get; set; }
    public string? Imputability { get; set; }
    public string? Outcome { get; set; }
    public bool? HvpiReported { get; set; }
    public string? HvpiRef { get; set; }
    public DateTime? HvpiDate { get; set; }
    public DateTime? ClosedAt { get; set; }
    public string? ClosedBy { get; set; }
}

public sealed record BbRequestInput(string? Uhid, long? AdmissionId, string? ComponentCode, int? Units, string? Priority, string? Indication);
/// <summary>The in-patient requisition, made by the doctor on the ward; one request per component.</summary>
public sealed record BbReqLine(string? ComponentCode, int? Units);
public sealed record BbRequisition(long AdmissionId, string? Diagnosis, string? IndicationCode, decimal? HbGdl, int? Platelets, decimal? Inr, DateTime? RequiredBy,
    string? Priority, bool? PrevTransfusion, string? PrevTransfusionNote, bool? PrevReaction, string? PrevReactionNote, int? Pregnancies, string? Special,
    bool? ConsentTaken, string? Indication, List<BbReqLine>? Lines);
public sealed record BbSampleCollected(DateTime? CollectedAt, bool? TwoIdentifiers);
public sealed record BbReceive(bool Accept, bool? Labelled, bool? MatchesForm, bool? NotHaemolysed, bool? Within72h, string? Reason);
public sealed record BbPatientGroup(string? AntiA, string? AntiB, string? AntiD, string? ACells, string? BCells, string? AntibodyScreen, string? Dat,
    string? Note, string? AntibodyNote, string? ResolveGroup, bool? Confirm);
public sealed record BbCrossMatchInput(long UnitId, string? Method, string? IsResult, string? AhgResult, bool? Emergency, string? Note);
public sealed record BbIssue(List<long>? CrossMatchIds, string? IssuedTo, string? IssuedToRole, bool? ChkVisual, bool? ChkLabel, bool? ChkExpiry, bool? ChkPatient, bool? ChkCold);
public sealed record BbReturn(string? Text, bool? ToStock);
public sealed record BbVitals(decimal? TempC, int? Pulse, int? BpSys, int? BpDia, int? Rr, int? Spo2);
public sealed record BbBedside(string? SecondCheckBy, bool? PatientId, bool? UnitMatches, bool? GroupMatches, bool? Expiry, bool? BagIntact);
public sealed record BbStart(DateTime? At, BbVitals? Vitals);
public sealed record BbObs(string? Phase, BbVitals? Vitals);
public sealed record BbEnd(DateTime? At, int? VolumeGivenMl, string? Note, BbVitals? Vitals);
public sealed record BbWardReaction(List<string>? Symptoms, int? OnsetMinutes, BbVitals? Vitals, bool? Stopped, int? VolumeGivenMl, string? ActionTaken);
public sealed record BbInvestigation(string? PostGroup, string? PostDat, string? RepeatXm, string? BagCulture, string? PlasmaHb, string? UrineHb, string? Note,
    string? ReactionType, string? Severity, string? Imputability, string? Outcome, bool? HvpiReported, string? HvpiRef, DateOnly? HvpiDate, bool? Close);
public sealed record BbText(string? Text);
