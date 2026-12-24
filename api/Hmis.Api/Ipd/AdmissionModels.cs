namespace Hmis.Api.Ipd;

// ------------------------------------------------------------------ admitting a patient (change 030)

public sealed record DepositInput(string? Mode, decimal? Amount, string? Reference);

public sealed record AdmitRequest(
    string? Uhid, long? AdviceId, long? VisitId, string? AdmissionTypeCode, string? SourceCode,
    int? DepartmentId, int? DoctorId, string? Diagnosis, int? BedId,
    string? EntitledClassCode, bool? UpgradeConsent, bool? IsMlc, string? MlcNo,
    string? AttendantName, string? AttendantRelation, string? AttendantMobile,
    int? ExpectedDays, string? Remarks, DepositInput? Deposit, long? BookingId = null);

public sealed record CancelRequest(string? Reason);

public sealed record AdviceCreate(string? Uhid, long? VisitId, int? DoctorId, int? DepartmentId, string? Urgency, string? WardClassCode,
    string? Diagnosis, int? ExpectedDays, string? Notes);

/// <summary>A bed the desk can put a patient in now: active, in an active ward and room, and nobody in it.</summary>
public sealed class FreeBedDto
{
    public int BedId { get; set; }
    public string Code { get; set; } = "";
    public string Label { get; set; } = "";
    public int WardId { get; set; }
    public string WardCode { get; set; } = "";
    public string WardName { get; set; } = "";
    public string? FloorName { get; set; }
    public string? RoomNo { get; set; }
    public bool IsOpenBay { get; set; }
    public bool IsIsolation { get; set; }
    public string GenderPolicy { get; set; } = "ANY";
    public string AgeGroup { get; set; } = "ALL";
    public int BedTypeId { get; set; }
    public string BedTypeName { get; set; } = "";
    public string? WardClassCode { get; set; }
    public string? WardClassName { get; set; }
    /// <summary>WARD_CLASS sort order: 10 general … 50 suite are room classes (an upgrade is a higher one); 60 and up are clinical (HDU, ICU …).</summary>
    public int ClassRank { get; set; }
    public decimal MinimumAdvance { get; set; }
    public bool IsCritical { get; set; }
    public bool IsTransit { get; set; }
}

public sealed class DepositDto
{
    public long Id { get; set; }
    public long AdmissionId { get; set; }
    public string ReceiptNo { get; set; } = "";
    public string Mode { get; set; } = "";
    public decimal Amount { get; set; }
    public string? Reference { get; set; }
    public DateTime ReceivedAt { get; set; }
    public string ReceivedBy { get; set; } = "";
    public string Status { get; set; } = "OK";
    public string? CancelReason { get; set; }
}

public sealed class AdmissionDto
{
    public long Id { get; set; }
    public string IpNo { get; set; } = "";
    public long PatientId { get; set; }
    public string Uhid { get; set; } = "";
    public string Name { get; set; } = "";
    public string? GenderCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public bool IsDobEstimated { get; set; }
    public string? Mobile { get; set; }
    public string? BloodGroupCode { get; set; }
    public string? Address { get; set; }
    public string? Allergies { get; set; }
    public bool IsVip { get; set; }
    public DateTime AdmittedAt { get; set; }
    public string AdmissionTypeCode { get; set; } = "";
    public string? AdmissionTypeName { get; set; }
    public string SourceCode { get; set; } = "";
    public string? SourceName { get; set; }
    public long? VisitId { get; set; }
    public long? AdviceId { get; set; }
    public int DepartmentId { get; set; }
    public string? DepartmentName { get; set; }
    public int DoctorId { get; set; }
    public string? DoctorName { get; set; }
    public string? Diagnosis { get; set; }
    public string PayerType { get; set; } = "CASH";
    public int? PayerId { get; set; }
    public string? PayerName { get; set; }
    public string? SchemeCode { get; set; }
    public string? SchemeName { get; set; }
    public string? PolicyNumber { get; set; }
    public string? MemberId { get; set; }
    public string? EntitledClassCode { get; set; }
    public string? EntitledClassName { get; set; }
    public bool UpgradeConsent { get; set; }
    public bool IsMlc { get; set; }
    public string? MlcNo { get; set; }
    public string? AttendantName { get; set; }
    public string? AttendantRelation { get; set; }
    public string? AttendantMobile { get; set; }
    public int? ExpectedDays { get; set; }
    public string? Remarks { get; set; }
    public string Status { get; set; } = "";
    public string? CancelReason { get; set; }
    public DateTime? DischargedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    // the bed now (or the last one)
    public int? BedId { get; set; }
    public string? BedCode { get; set; }
    public string? WardName { get; set; }
    public string? RoomNo { get; set; }
    public string? BedTypeName { get; set; }
    public string? BedClassCode { get; set; }
    public string? BedClassName { get; set; }
    public decimal MinimumAdvance { get; set; }
    public decimal DepositTotal { get; set; }
    public List<DepositDto> Deposits { get; set; } = new();
}

public sealed class AdmissionListItem
{
    public long Id { get; set; }
    public string IpNo { get; set; } = "";
    public string Uhid { get; set; } = "";
    public string Name { get; set; } = "";
    public string? GenderCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public DateTime AdmittedAt { get; set; }
    public string AdmissionTypeCode { get; set; } = "";
    public string? DoctorName { get; set; }
    public string? DepartmentName { get; set; }
    public string PayerType { get; set; } = "";
    public string? PayerName { get; set; }
    public string? SchemeCode { get; set; }
    public string? BedCode { get; set; }
    public string? WardName { get; set; }
    public decimal DepositTotal { get; set; }
    public string Status { get; set; } = "";
    public bool IsMlc { get; set; }
}

/// <summary>Who is in each bed, for the bed board.</summary>
public sealed class OccupancyDto
{
    public int BedId { get; set; }
    public long AdmissionId { get; set; }
    public string IpNo { get; set; } = "";
    public string Uhid { get; set; } = "";
    public string Name { get; set; } = "";
    public string? GenderCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public DateTime AdmittedAt { get; set; }
    public string? DoctorName { get; set; }
    public string? DepartmentName { get; set; }
    public string? Diagnosis { get; set; }
    public string PayerType { get; set; } = "";
    public string? PayerName { get; set; }
    public string? SchemeCode { get; set; }
    public bool IsMlc { get; set; }
    public bool IsVip { get; set; }
    public string? Allergies { get; set; }
    public decimal DepositTotal { get; set; }
    public decimal MinimumAdvance { get; set; }
    public int? ExpectedDays { get; set; }
}

public sealed class AdviceDto
{
    public long Id { get; set; }
    public long PatientId { get; set; }
    public string Uhid { get; set; } = "";
    public string Name { get; set; } = "";
    public string? GenderCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? Mobile { get; set; }
    public long? VisitId { get; set; }
    public int DoctorId { get; set; }
    public string? DoctorName { get; set; }
    public int DepartmentId { get; set; }
    public string? DepartmentName { get; set; }
    public string Urgency { get; set; } = "ROUTINE";
    public string? WardClassCode { get; set; }
    public string? WardClassName { get; set; }
    public string? Diagnosis { get; set; }
    public int? ExpectedDays { get; set; }
    public string? Notes { get; set; }
    public string Status { get; set; } = "OPEN";
    public long? AdmissionId { get; set; }
    public string? IpNo { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
}
