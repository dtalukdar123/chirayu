namespace Hmis.Api.Opd;

/// <summary>Thrown when the request clashes with what is already there (HTTP 409).</summary>
public sealed class OpdConflict : Exception { public OpdConflict(string m) : base(m) { } }

// ------------------------------------------------------------------ departments

public sealed record DepartmentEdit(string? Code, string? Name, string? Kind, bool? Active);

public sealed class DepartmentRow
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public bool Active { get; set; }
    public int DoctorCount { get; set; }
}

// ------------------------------------------------------------------ doctors

public sealed record DoctorEdit(
    string? Code, string? Name, string? Gender, string? Qualification, string? RegistrationNo,
    int? DepartmentId, string? Designation, string? RoomNo, string? Mobile, string? Email,
    decimal? NewVisitFee, decimal? FollowUpFee, int? FollowUpDays, int? FreeFollowUps, bool? Active,
    string? DesignationCode, string[]? QualificationCodes, int? EmployeeId,
    decimal? EmergencyFee = null, decimal? DaycareFee = null);   // change 120: blank = the new-visit fee

internal sealed class EmployeeLinkRow
{
    public int EmployeeId { get; set; }
    public string EmpCode { get; set; } = "";
    public bool IsActive { get; set; }
    public int? UserId { get; set; }
    public int? OtherDoctorId { get; set; }
    public string? OtherDoctorName { get; set; }
}

internal sealed class CodeName
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed class DoctorDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Gender { get; set; }
    public string? Qualification { get; set; }
    public string? RegistrationNo { get; set; }
    public int DepartmentId { get; set; }
    public string DepartmentName { get; set; } = "";
    public string? Designation { get; set; }
    public string? DesignationCode { get; set; }
    /// <summary>Comma-separated DOC_QUAL codes in the order chosen; Qualification holds the display text.</summary>
    public string? QualificationCodes { get; set; }
    public string? RoomNo { get; set; }
    public string? Mobile { get; set; }
    public string? Email { get; set; }
    public decimal NewVisitFee { get; set; }
    public decimal? EmergencyFee { get; set; }
    public decimal? DaycareFee { get; set; }
    public decimal FollowUpFee { get; set; }
    public int FollowUpDays { get; set; }
    public int FreeFollowUps { get; set; }
    public bool Active { get; set; }
    public int? EmployeeId { get; set; }
    public string? EmployeeCode { get; set; }
    public int? UserId { get; set; }
    public string? Username { get; set; }
    public List<SessionDto> Sessions { get; set; } = new();
    public List<LeaveDto>? Leaves { get; set; }
}

/// <summary>A weekly OPD session. DayOfWeek: 1 = Monday ... 7 = Sunday. Times are "HH:mm".</summary>
public sealed class SessionDto
{
    public int DayOfWeek { get; set; }
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
    public int SlotMinutes { get; set; }
    public string? RoomNo { get; set; }
}

internal sealed class SessionRow
{
    public int DoctorId { get; set; }
    public int DayOfWeek { get; set; }
    public TimeSpan StartTime { get; set; }
    public TimeSpan EndTime { get; set; }
    public int SlotMinutes { get; set; }
    public string? RoomNo { get; set; }
}

public sealed class LeaveDto
{
    public int Id { get; set; }
    public DateOnly FromDate { get; set; }
    public DateOnly ToDate { get; set; }
    public string? Reason { get; set; }
}

public sealed record LeaveEdit(DateOnly? FromDate, DateOnly? ToDate, string? Reason);

// ------------------------------------------------------------------ slots and appointments

public sealed class SlotDay
{
    public int DoctorId { get; set; }
    public DateOnly Date { get; set; }
    public bool OnLeave { get; set; }
    public string? LeaveReason { get; set; }
    public List<SessionDto> Sessions { get; set; } = new();
    public List<SlotDto> Slots { get; set; } = new();
}

/// <summary>Status: free, booked, arrived, noshow, past, leave.</summary>
public sealed class SlotDto
{
    public string Time { get; set; } = "";
    public string End { get; set; } = "";
    public string Status { get; set; } = "free";
    public string? RoomNo { get; set; }
    public bool OffSchedule { get; set; }
    public AppointmentDto? Appointment { get; set; }
}

public sealed record BookRequest(
    int? DoctorId, DateOnly? Date, string? StartTime, string? Uhid,
    string? ProvisionalName, string? ProvisionalMobile, string? Source, string? Remarks);

public sealed record RescheduleRequest(int? DoctorId, DateOnly? Date, string? StartTime);
public sealed record ReasonRequest(string? Reason);

public sealed class AppointmentDto
{
    public long Id { get; set; }
    public int DoctorId { get; set; }
    public string DoctorName { get; set; } = "";
    public string? DepartmentName { get; set; }
    public DateOnly Date { get; set; }
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
    public string? Uhid { get; set; }
    public string PatientName { get; set; } = "";
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
    public string? Mobile { get; set; }
    public bool Provisional { get; set; }
    public string VisitType { get; set; } = "";
    public string Source { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Remarks { get; set; }
    public long? VisitId { get; set; }
    public int? TokenNo { get; set; }
    public string? CancelReason { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
}

internal sealed class AppointmentRow
{
    public long Id { get; set; }
    public int DoctorId { get; set; }
    public string DoctorName { get; set; } = "";
    public string? DepartmentName { get; set; }
    public DateOnly Date { get; set; }
    public TimeSpan StartTime { get; set; }
    public TimeSpan EndTime { get; set; }
    public long? PatientId { get; set; }
    public string? Uhid { get; set; }
    public string? PatientName { get; set; }
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
    public string? Mobile { get; set; }
    public string? ProvisionalName { get; set; }
    public string? ProvisionalMobile { get; set; }
    public string VisitType { get; set; } = "";
    public string Source { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Remarks { get; set; }
    public long? VisitId { get; set; }
    public int? TokenNo { get; set; }
    public string? CancelReason { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
}

/// <summary>What the next visit with a doctor counts as, and its fee.</summary>
public sealed class VisitTypeInfo
{
    public string VisitType { get; set; } = "NEW";
    public decimal Fee { get; set; }
    public DateOnly? LastNewVisit { get; set; }
    public DateOnly? FollowUpTill { get; set; }
    public int FreeFollowUpsLeft { get; set; }
}

// ------------------------------------------------------------------ visits and queue

/// <summary>Category (change 120): OPD (default), ER (emergency) or DAYCARE.</summary>
public sealed record VisitRequest(string? Uhid, int? DoctorId, long? AppointmentId, string? VisitType, string? Category = null);
public sealed record VisitStatusRequest(string? Status, string? Reason);

public sealed class VisitDto
{
    public long Id { get; set; }
    public string VisitCategory { get; set; } = "OPD";
    public string VisitNo { get; set; } = "";
    public DateOnly VisitDate { get; set; }
    public int TokenNo { get; set; }
    public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = "";
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
    public string? Mobile { get; set; }
    public bool IsVip { get; set; }
    public int DoctorId { get; set; }
    public string DoctorName { get; set; } = "";
    public string? DepartmentName { get; set; }
    public string? RoomNo { get; set; }
    public string VisitType { get; set; } = "";
    public decimal Fee { get; set; }
    public string Status { get; set; } = "";
    public string BillStatus { get; set; } = "";
    public long? AppointmentId { get; set; }
    public string? AppointmentTime { get; set; }
    public DateTime ArrivedAt { get; set; }
    public DateTime? CalledAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? CancelReason { get; set; }
    public string CreatedBy { get; set; } = "";
    public int? WaitingAhead { get; set; }
}

internal sealed class VisitRow
{
    public long Id { get; set; }
    public string VisitCategory { get; set; } = "OPD";
    public string VisitNo { get; set; } = "";
    public DateOnly VisitDate { get; set; }
    public int TokenNo { get; set; }
    public string Uhid { get; set; } = "";
    public string PatientName { get; set; } = "";
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
    public string? Mobile { get; set; }
    public bool IsVip { get; set; }
    public int DoctorId { get; set; }
    public string DoctorName { get; set; } = "";
    public string? DepartmentName { get; set; }
    public string? RoomNo { get; set; }
    public string VisitType { get; set; } = "";
    public decimal Fee { get; set; }
    public string Status { get; set; } = "";
    public string BillStatus { get; set; } = "";
    public long? AppointmentId { get; set; }
    public TimeSpan? AppointmentStart { get; set; }
    public DateTime ArrivedAt { get; set; }
    public DateTime? CalledAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? CancelReason { get; set; }
    public string CreatedBy { get; set; } = "";
}

/// <summary>One doctor's tile on the waiting-hall display. Token numbers only, no patient names.</summary>
public sealed class DisplayDoctor
{
    public int DoctorId { get; set; }
    public string DoctorName { get; set; } = "";
    public string? DepartmentName { get; set; }
    public string? RoomNo { get; set; }
    public int? NowServing { get; set; }
    public List<int> Calling { get; set; } = new();
    public List<int> Next { get; set; } = new();
    public int Waiting { get; set; }
    public DateTime? LastCalledAt { get; set; }
}

internal sealed class DisplayRow
{
    public int DoctorId { get; set; }
    public string DoctorName { get; set; } = "";
    public string? DepartmentName { get; set; }
    public string? RoomNo { get; set; }
    public int TokenNo { get; set; }
    public string Status { get; set; } = "";
    public DateTime? CalledAt { get; set; }
    public DateTime? StartedAt { get; set; }
}
