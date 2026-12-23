namespace Hmis.Api.Hr;

/// <summary>Who is asking: unit, user name, roles and permissions (ADMIN may do everything).</summary>
public sealed record HrCaller(int FacilityId, string Username, IReadOnlySet<string> Roles, IReadOnlySet<string> Perms)
{
    public bool Admin => Roles.Contains("ADMIN");
    public bool Can(string perm) => Admin || Perms.Contains(perm);
    public bool Hr => Can("hr.hiring.manage");
    public bool Approver => Can("hr.hiring.approve");
    public bool Requester => Can("hr.hiring.request") || Hr || Approver;
    public bool Viewer => Hr || Approver || Can("hr.hiring.view") || Can("hr.hiring.request") || Can("hr.hiring.interview");
}

public sealed class Forbidden : Exception { public Forbidden(string m) : base(m) { } }

// ---------------------------------------------------------------- requisitions
public sealed record RequisitionEdit(int? DepartmentId, string? DesignationCode, string? StaffCategoryCode, string? EmploymentTypeCode, int? Positions,
    string? Reason, string? ReplacesName, string? Qualification, string? Experience, decimal? SalaryFrom, decimal? SalaryTo, DateOnly? NeededBy, string? Justification);
public sealed record RequisitionAction(string? Action, string? Note);
public sealed class RequisitionDto
{
    public int Id { get; set; }
    public string ReqNo { get; set; } = "";
    public int DepartmentId { get; set; }
    public string Department { get; set; } = "";
    public string DesignationCode { get; set; } = "";
    public string? Designation { get; set; }
    public string? StaffCategoryCode { get; set; }
    public string? EmploymentTypeCode { get; set; }
    public int Positions { get; set; }
    public int Filled { get; set; }
    public string Reason { get; set; } = "";
    public string? ReplacesName { get; set; }
    public string? Qualification { get; set; }
    public string? Experience { get; set; }
    public decimal? SalaryFrom { get; set; }
    public decimal? SalaryTo { get; set; }
    public DateOnly? NeededBy { get; set; }
    public string? Justification { get; set; }
    public string Status { get; set; } = "";
    public string RaisedBy { get; set; } = "";
    public DateTime RaisedAt { get; set; }
    public string? HrBy { get; set; }
    public DateTime? HrAt { get; set; }
    public string? HrNote { get; set; }
    public string? ApprovedBy { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public string? ApproveNote { get; set; }
    public int Openings { get; set; }
}

// ---------------------------------------------------------------- openings
public sealed record OpeningEdit(int? RequisitionId, string? Title, int? DepartmentId, string? DesignationCode, string? StaffCategoryCode, string? EmploymentTypeCode,
    int? Positions, string? Location, string? Description, string? Requirements, string? SalaryText, DateOnly? ClosesOn, bool? Published, string? Status);
public sealed class OpeningDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public int? RequisitionId { get; set; }
    public string? ReqNo { get; set; }
    public string Title { get; set; } = "";
    public int DepartmentId { get; set; }
    public string Department { get; set; } = "";
    public string DesignationCode { get; set; } = "";
    public string? Designation { get; set; }
    public string? StaffCategoryCode { get; set; }
    public string? EmploymentTypeCode { get; set; }
    public int Positions { get; set; }
    public string? Location { get; set; }
    public string? Description { get; set; }
    public string? Requirements { get; set; }
    public string? SalaryText { get; set; }
    public DateOnly? ClosesOn { get; set; }
    public bool Published { get; set; }
    public string Status { get; set; } = "";
    public int Applications { get; set; }
    public int InProcess { get; set; }
    public int Joined { get; set; }
    public DateTime CreatedAt { get; set; }
}
public sealed class PublicOpeningDto
{
    public string Code { get; set; } = "";
    public string Title { get; set; } = "";
    public string Department { get; set; } = "";
    public string? Designation { get; set; }
    public string? EmploymentType { get; set; }
    public int Positions { get; set; }
    public string? Location { get; set; }
    public string Unit { get; set; } = "";
    public string? Description { get; set; }
    public string? Requirements { get; set; }
    public string? SalaryText { get; set; }
    public DateOnly? ClosesOn { get; set; }
}

// ---------------------------------------------------------------- candidates and applications
public sealed record ApplyInput(string? OpeningCode, int? OpeningId, string? Name, string? Gender, DateOnly? Dob, string? Mobile, string? Email, string? City,
    string? Qualification, decimal? ExperienceYears, string? CurrentEmployer, decimal? CurrentCtc, decimal? ExpectedCtc, int? NoticeDays,
    string? Source, string? ReferredBy, string? ResumeName, string? Resume, bool? Consent, string? Website);
public sealed record StageInput(string? Stage, string? Note, int? Rating);
public sealed record ScheduleInput(int? ApplicationId, string? Round, DateTime? At, string? Mode, string? Place, string? InterviewerUser, string? InterviewerName);
public sealed record ResultInput(string? Result, Dictionary<string, int>? Scores, string? Remarks);
public sealed record OfferInput(decimal? Ctc, string? DesignationCode, int? DepartmentId, DateOnly? JoiningDate, int? ReportsToId, string? Note);
public sealed record ResponseInput(bool? Accept, string? Note, DateOnly? JoiningDate);
public sealed record DocInput(string? DocType, string? FileName, string? File);
public sealed record DocCheckInput(string? Status, string? Note);
public sealed record JoinInput(DateOnly? JoinedOn, string? StaffCategoryCode, string? EmploymentTypeCode, string? Title);

public sealed class ApplicationRow
{
    public int Id { get; set; }
    public string AppNo { get; set; } = "";
    public int OpeningId { get; set; }
    public string OpeningCode { get; set; } = "";
    public string OpeningTitle { get; set; } = "";
    public string Department { get; set; } = "";
    public int CandidateId { get; set; }
    public string Name { get; set; } = "";
    public string? Gender { get; set; }
    public string Mobile { get; set; } = "";
    public string? Email { get; set; }
    public string? City { get; set; }
    public string? Qualification { get; set; }
    public decimal? ExperienceYears { get; set; }
    public decimal? ExpectedCtc { get; set; }
    public string Source { get; set; } = "";
    public string Stage { get; set; } = "";
    public DateTime StageAt { get; set; }
    public int? Rating { get; set; }
    public bool HasResume { get; set; }
    public string? NextRound { get; set; }
    public DateTime? NextAt { get; set; }
    public DateOnly? OfferJoiningDate { get; set; }
    public DateOnly? JoinedOn { get; set; }
    public DateTime CreatedAt { get; set; }
}
public sealed class InterviewDto
{
    public int Id { get; set; }
    public int ApplicationId { get; set; }
    public string Round { get; set; } = "";
    public DateTime ScheduledAt { get; set; }
    public string Mode { get; set; } = "";
    public string? Place { get; set; }
    public string? InterviewerUser { get; set; }
    public string? InterviewerName { get; set; }
    public string Result { get; set; } = "";
    public string? Scores { get; set; }
    public string? Remarks { get; set; }
    public string? DoneBy { get; set; }
    public DateTime? DoneAt { get; set; }
    // for "my interviews"
    public string? AppNo { get; set; }
    public string? Candidate { get; set; }
    public string? OpeningTitle { get; set; }
    public string? Department { get; set; }
    public string? Mobile { get; set; }
    public bool MayRecord { get; set; }
}
public sealed class DocDto
{
    public int Id { get; set; }
    public string DocType { get; set; } = "";
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public int Size { get; set; }
    public DateTime UploadedAt { get; set; }
    public string UploadedBy { get; set; } = "";
    public string Status { get; set; } = "";
    public string? CheckedBy { get; set; }
    public string? Note { get; set; }
}
public sealed class LogDto { public DateTime At { get; set; } public string DoneBy { get; set; } = ""; public string Action { get; set; } = ""; public string? Note { get; set; } }
public sealed class ApplicationDto
{
    public ApplicationRow Row { get; set; } = new();
    public DateOnly? Dob { get; set; }
    public string? CurrentEmployer { get; set; }
    public decimal? CurrentCtc { get; set; }
    public int? NoticeDays { get; set; }
    public string? ReferredBy { get; set; }
    public string? ScreenNote { get; set; }
    public string? ResumeName { get; set; }
    public string PortalKey { get; set; } = "";
    public decimal? OfferCtc { get; set; }
    public string? OfferDesignationCode { get; set; }
    public int? OfferDepartmentId { get; set; }
    public int? ReportsToId { get; set; }
    public string? ReportsToName { get; set; }
    public string? OfferNote { get; set; }
    public string? LoiNo { get; set; }
    public DateTime? LoiAt { get; set; }
    public string? Response { get; set; }
    public DateTime? RespondedAt { get; set; }
    public string? ResponseNote { get; set; }
    public int? EmployeeId { get; set; }
    public string? EmployeeCode { get; set; }
    public int OpeningDepartmentId { get; set; }
    public string OpeningDesignationCode { get; set; } = "";
    public string? OpeningStaffCategory { get; set; }
    public string? OpeningEmploymentType { get; set; }
    public List<InterviewDto> Interviews { get; set; } = new();
    public List<DocDto> Docs { get; set; } = new();
    public List<LogDto> Log { get; set; } = new();
}

/// <summary>What the candidate sees on their own page (the link in the letter of intent).</summary>
public sealed class CandidatePortalDto
{
    public string Name { get; set; } = "";
    public string AppNo { get; set; } = "";
    public string OpeningTitle { get; set; } = "";
    public string Unit { get; set; } = "";
    public string Stage { get; set; } = "";
    public string? LoiNo { get; set; }
    public DateTime? LoiAt { get; set; }
    public decimal? OfferCtc { get; set; }
    public string? Designation { get; set; }
    public string? Department { get; set; }
    public DateOnly? JoiningDate { get; set; }
    public string? OfferNote { get; set; }
    public string? Response { get; set; }
    public DateTime? RespondedAt { get; set; }
    public List<PortalDocDto> Docs { get; set; } = new();
}
public sealed record PortalDocDto(string Code, string Name, int Files, string? Status, string? Note);

public sealed class HiringSummary
{
    public int ReqToCheck { get; set; }
    public int ReqToApprove { get; set; }
    public int OpenOpenings { get; set; }
    public int NewApplications { get; set; }
    public int InterviewsToday { get; set; }
    public int MyInterviews { get; set; }
    public int Selected { get; set; }
    public int AwaitingResponse { get; set; }
    public int DocsToCheck { get; set; }
    public int JoiningThisWeek { get; set; }
}
