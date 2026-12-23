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
    /// <summary>Candidate review (change 083): every candidate, or those in the reviewer's assigned scope.</summary>
    public bool ReviewAll => Hr || Can("hr.hiring.reviewall");
    public bool Reviewer => ReviewAll || Can("hr.hiring.review");
}

public sealed class Forbidden : Exception { public Forbidden(string m) : base(m) { } }

// ---------------------------------------------------------------- manpower requisition (MRF, change 082)
/// <summary>The form. RequestType REPLACEMENT / NEW / ADDITIONAL; PositionLevel SENIOR (Assistant Manager and above) / JUNIOR.</summary>
public sealed record MrfEdit(string? RequestType, int? DepartmentId, string? DesignationCode, string? PositionTitle, string? Location, int? Positions,
    DateOnly? RequisitionDate, DateOnly? NeededBy, string? AgeGroup, string? Experience, string? ExperienceType, string? Qualification,
    string? PositionLevel, bool? IsMedical, string? StaffCategoryCode, string? EmploymentTypeCode, decimal? SalaryFrom, decimal? SalaryTo,
    int? ExitEmployeeId, string? ExitName, string? ExitDesignation, string? ExitEmpCode, string? ExitReason, DateOnly? ExitLastDay, string? ExitCtc,
    string? OrgStructure, string? JobDescription, string? Justification);
public sealed record MrfAct(string? Action, string? Remarks);
public sealed record MrfRouteAsk(string? RequestType, bool? IsMedical, string? PositionLevel, int? DepartmentId, string? StaffCategoryCode, decimal? SalaryFrom, decimal? SalaryTo);
public sealed class MrfRouteStep { public int Step { get; set; } public string Code { get; set; } = ""; public string Name { get; set; } = ""; public List<string> Approvers { get; set; } = new(); }
public sealed class MrfRoute { public int? RuleId { get; set; } public string? Rule { get; set; } public string? Note { get; set; } public List<MrfRouteStep> Items { get; set; } = new(); }
public sealed class MrfStepDto
{
    public int Id { get; set; }
    public int Cycle { get; set; }
    public int Step { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Status { get; set; } = "";
    public string? ActedBy { get; set; }
    public string? ActedByName { get; set; }
    public DateTime? ActedAt { get; set; }
    public string? Remarks { get; set; }
    public string? Approvers { get; set; }
}
public sealed class RequisitionDto
{
    public int Id { get; set; }
    public string ReqNo { get; set; } = "";
    public string Reason { get; set; } = "";
    public int DepartmentId { get; set; }
    public string Department { get; set; } = "";
    public string DesignationCode { get; set; } = "";
    public string? Designation { get; set; }
    public string? PositionTitle { get; set; }
    public string? Location { get; set; }
    public string? StaffCategoryCode { get; set; }
    public string? EmploymentTypeCode { get; set; }
    public int Positions { get; set; }
    public int Filled { get; set; }
    public DateOnly? RequisitionDate { get; set; }
    public DateOnly? NeededBy { get; set; }
    public string? AgeGroup { get; set; }
    public string? Experience { get; set; }
    public string? ExperienceType { get; set; }
    public string? Qualification { get; set; }
    public string? PositionLevel { get; set; }
    public bool? IsMedical { get; set; }
    public decimal? SalaryFrom { get; set; }
    public decimal? SalaryTo { get; set; }
    public int? ExitEmployeeId { get; set; }
    public string? ReplacesName { get; set; }
    public string? ExitDesignation { get; set; }
    public string? ExitEmpCode { get; set; }
    public string? ExitReason { get; set; }
    public DateOnly? ExitLastDay { get; set; }
    public string? ExitCtc { get; set; }
    public string? OrgStructure { get; set; }
    public string? JobDescription { get; set; }
    public string? Justification { get; set; }
    public string Status { get; set; } = "";
    public int? CurrentStep { get; set; }
    public int Cycle { get; set; }
    public string? RuleName { get; set; }
    public string? WaitingFor { get; set; }
    public string RaisedBy { get; set; } = "";
    public string? RaisedByName { get; set; }
    public DateTime RaisedAt { get; set; }
    public DateTime? DecidedAt { get; set; }
    public string? HrNote { get; set; }
    public int Openings { get; set; }
    public List<MrfStepDto>? Chain { get; set; }
    public List<MrfStepDto>? History { get; set; }
    public bool CanEdit { get; set; }
    public bool CanSend { get; set; }
    public bool CanWithdraw { get; set; }
    public bool CanAct { get; set; }
}
public sealed record MrfAuthorityEdit(string? Code, string? Name, int? SortOrder, bool? IsActive);
public sealed record MrfApproverEdit(string? AuthorityCode, string? Username, int? DepartmentId, bool? IsActive);
public sealed record MrfRuleEdit(string? Name, string? RequestType, string? Medical, string? PositionLevel, int? DepartmentId, string? StaffCategoryCode,
    decimal? CtcFrom, decimal? CtcTo, string? Steps, int? SortOrder, bool? IsActive);
public sealed class MrfAuthorityDto { public string Code { get; set; } = ""; public string Name { get; set; } = ""; public int SortOrder { get; set; } public bool IsActive { get; set; } }
public sealed class MrfApproverDto
{
    public int Id { get; set; }
    public string AuthorityCode { get; set; } = "";
    public string Username { get; set; } = "";
    public string? Name { get; set; }
    public int? DepartmentId { get; set; }
    public string? Department { get; set; }
    public bool IsActive { get; set; }
}
public sealed class MrfRuleDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string RequestType { get; set; } = "";
    public string Medical { get; set; } = "";
    public string PositionLevel { get; set; } = "";
    public int? DepartmentId { get; set; }
    public string? Department { get; set; }
    public string? StaffCategoryCode { get; set; }
    public decimal? CtcFrom { get; set; }
    public decimal? CtcTo { get; set; }
    public string Steps { get; set; } = "";
    public int SortOrder { get; set; }
    public bool IsActive { get; set; }
}
public sealed class MrfMatrix
{
    public IEnumerable<MrfAuthorityDto> Authorities { get; set; } = Array.Empty<MrfAuthorityDto>();
    public IEnumerable<MrfApproverDto> Approvers { get; set; } = Array.Empty<MrfApproverDto>();
    public IEnumerable<MrfRuleDto> Rules { get; set; } = Array.Empty<MrfRuleDto>();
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
    string? Source, string? ReferredBy, string? ResumeName, string? Resume, bool? Consent, string? Website,
    // the candidate's file (change 083)
    string? Category = null, string? PermAddress = null, string? PermCity = null, string? PermDistrict = null, string? PermState = null, string? PermPincode = null,
    string? CurAddress = null, string? CurDistrict = null, string? CurState = null, string? CurPincode = null, bool? CurrentlyWorking = null,
    string? RegistrationNo = null, string? HprId = null, string? Association = null, int? TotalPublications = null, string? Patents = null,
    List<QualIn>? Qualifications = null, List<ExpIn>? Experience = null, List<RefIn>? References = null, List<PubIn>? Publications = null,
    string? PhotoName = null, string? Photo = null);
public sealed record QualIn(string? Level, string? Qualification, string? Specialization, string? Institution, string? PassingYear, string? Marks);
public sealed record ExpIn(string? Employer, string? Designation, string? FromMonth, string? ToMonth, bool? IsCurrent, string? Duties);
public sealed record RefIn(string? Name, string? Designation, string? Organization, string? Contact, string? Email);
public sealed record PubIn(string? Title, string? Journal, string? Year, string? Authorship, string? IndexedIn, string? Pmid);
public sealed record ReviewInput(string? Stage, string? SubDepartment, string? Comments);
public sealed record BulkReviewInput(List<int>? Ids, string? Stage);
public sealed record MoveInput(int? OpeningId, string? Reason);
public sealed record ScopeEdit(string? Username, string? StaffCategoryCode, int? DepartmentId, string? SubDepartment, bool? IsActive);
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
    public int DepartmentId { get; set; }
    public string? StaffCategoryCode { get; set; }
    public string? PositionType { get; set; }
    public string? SubDepartment { get; set; }
    public string? District { get; set; }
    public bool? CurrentlyWorking { get; set; }
    public string? ReviewedByName { get; set; }
    public DateTime? ReviewedAt { get; set; }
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

// ---------------------------------------------------------------- candidate review (change 083)
public sealed class CandidateFileDto
{
    public string? Category { get; set; }
    public string? PermAddress { get; set; }
    public string? PermCity { get; set; }
    public string? PermDistrict { get; set; }
    public string? PermState { get; set; }
    public string? PermPincode { get; set; }
    public string? CurAddress { get; set; }
    public string? CurCity { get; set; }
    public string? CurDistrict { get; set; }
    public string? CurState { get; set; }
    public string? CurPincode { get; set; }
    public bool? CurrentlyWorking { get; set; }
    public string? RegistrationNo { get; set; }
    public string? HprId { get; set; }
    public string? Association { get; set; }
    public int? TotalPublications { get; set; }
    public string? Patents { get; set; }
}
public sealed class QualDto { public string Level { get; set; } = ""; public string Qualification { get; set; } = ""; public string? Specialization { get; set; } public string? Institution { get; set; } public string? PassingYear { get; set; } public string? Marks { get; set; } }
public sealed class ExpDto { public string Employer { get; set; } = ""; public string? Designation { get; set; } public string? FromMonth { get; set; } public string? ToMonth { get; set; } public bool IsCurrent { get; set; } public string? Duties { get; set; } }
public sealed class RefDto { public int RefNo { get; set; } public string Name { get; set; } = ""; public string? Designation { get; set; } public string? Organization { get; set; } public string? Contact { get; set; } public string? Email { get; set; } }
public sealed class PubDto { public string Title { get; set; } = ""; public string? Journal { get; set; } public string? PubYear { get; set; } public string? Authorship { get; set; } public string? IndexedIn { get; set; } public string? Pmid { get; set; } }
public sealed class ReviewDto
{
    public int Id { get; set; }
    public string Stage { get; set; } = "";
    public string? SubDepartment { get; set; }
    public string? Comments { get; set; }
    public string ReviewedBy { get; set; } = "";
    public string? ReviewerName { get; set; }
    public string Action { get; set; } = "";
    public string? ChangedFields { get; set; }
    public DateTime ReviewedAt { get; set; }
}
/// <summary>The review page: the application, the candidate's whole file and the review history.</summary>
public sealed class ReviewFileDto
{
    public ApplicationDto App { get; set; } = new();
    public CandidateFileDto File { get; set; } = new();
    public string? ReviewComments { get; set; }
    public List<QualDto> Qualifications { get; set; } = new();
    public List<ExpDto> Experience { get; set; } = new();
    public List<RefDto> References { get; set; } = new();
    public List<PubDto> Publications { get; set; } = new();
    public List<ReviewDto> Reviews { get; set; } = new();
    public List<LogDto> Corrections { get; set; } = new();
    public bool CanSetStatus { get; set; }
    public bool CanMove { get; set; }
}
public sealed class ReviewCountRow
{
    public string? StaffCategoryCode { get; set; }
    public string PositionType { get; set; } = "";
    public int DepartmentId { get; set; }
    public string Department { get; set; } = "";
    public int OpeningId { get; set; }
    public string Designation { get; set; } = "";
    public string OpeningCode { get; set; } = "";
    public int Total { get; set; }
    public int Pending { get; set; }
}
public sealed class ReviewScopeDto
{
    public int Id { get; set; }
    public string Username { get; set; } = "";
    public string? Name { get; set; }
    public string? StaffCategoryCode { get; set; }
    public int? DepartmentId { get; set; }
    public string? Department { get; set; }
    public string? SubDepartment { get; set; }
    public bool IsActive { get; set; }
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
    public int ReqToCheck { get; set; }      // approved requisitions with no job opening yet
    public int ReqToApprove { get; set; }    // requisitions waiting for my approval
    public int OpenOpenings { get; set; }
    public int NewApplications { get; set; }
    public int InterviewsToday { get; set; }
    public int MyInterviews { get; set; }
    public int Selected { get; set; }
    public int AwaitingResponse { get; set; }
    public int DocsToCheck { get; set; }
    public int JoiningThisWeek { get; set; }
}
