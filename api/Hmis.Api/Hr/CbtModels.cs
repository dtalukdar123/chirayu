namespace Hmis.Api.Hr;

// CBT (change 084): inputs and outputs. The exam engine is CbtPaper; the service CbtService.

public sealed record CbtExamEdit(string? Code, string? Name, string? Description, string? Instructions, int? DurationMinutes, decimal? PassingPct, int? MaxAttempts,
    int? QuestionCount, bool? RandomizeQuestions, bool? RandomizeOptions, bool? NegativeMarking, decimal? NegativeFactor, int? Part2Minutes, bool? IsActive);
public sealed record CbtQuestionEdit(int? ExamId, string? Category, string? Difficulty, string? QType, string? QuestionText, string? OptionA, string? OptionB, string? OptionC,
    string? OptionD, string? CorrectOption, decimal? Marks, string? ImageUrl, string? ScaleId, string? Facet, string? Domain, bool? IsActive);
/// <summary>One row of an imported question file, with the same columns as the recruitment portal's question bank sheet.</summary>
public sealed record CbtImportRow(string? QuestionId, string? ExamId, string? Category, string? Difficulty, string? QuestionType, string? QuestionText, string? OptionA,
    string? OptionB, string? OptionC, string? OptionD, string? CorrectOption, string? Marks, string? QuestionImageUrl, string? ScaleId, string? Facet, string? Domain, string? Active);
public sealed record CbtImport(List<CbtImportRow>? Rows);
public sealed record CbtActiveInput(List<int>? Ids, bool? Active);
public sealed record CbtBlueprintInput(List<CbtPaper.Section>? Sections);
public sealed record CbtOnInput(bool? On);
public sealed record CbtMappingEdit(string? StaffCategoryCode, int? DepartmentId, string? SubDepartment, string? DesignationCode, decimal? MinExperience, decimal? MaxExperience,
    int? ExamId, bool? CbtRequired, bool? IsActive);
public sealed record CbtInviteInput(int? ApplicationId, int? ExamId, int? Hours, string? Reason);
public sealed record CbtSessionEdit(string? Name, DateOnly? ExamDate, string? StartTime, string? EndTime);
public sealed record CbtCallInput(List<int>? ApplicationIds, int? ExamId, DateOnly? ExamDate, string? SessionName, string? ReportingTime, string? Venue, string? Remarks);
public sealed record CbtCallStatusInput(List<int>? Ids, string? Status);
public sealed record CbtReasonInput(string? Reason);
public sealed record CbtUnlockInput(List<string>? Ips, bool? All);
public sealed record CbtPsychReviewInput(List<int>? AttemptIds, string? Outcome, string? Remarks);

// candidate side (public exam page)
public sealed record CbtCheckIn(string? Exam, string? AppNo, bool? Confirm);
public sealed record CbtSaveInput(int? AttemptId, Dictionary<string, string?>? Answers, int? FocusLost);

public sealed class CbtExamDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string? Instructions { get; set; }
    public int DurationMinutes { get; set; }
    public decimal PassingPct { get; set; }
    public int MaxAttempts { get; set; }
    public int QuestionCount { get; set; }
    public bool RandomizeQuestions { get; set; }
    public bool RandomizeOptions { get; set; }
    public bool NegativeMarking { get; set; }
    public decimal NegativeFactor { get; set; }
    public int Part2Minutes { get; set; }
    public string? Blueprint { get; set; }
    public bool LinkOpen { get; set; }
    public bool IsActive { get; set; }
    public int Questions { get; set; }
    public int Attempts { get; set; }
    public int PaperSize { get; set; }
}
public sealed class CbtQuestionDto
{
    public int Id { get; set; }
    public int? ExamId { get; set; }
    public string? RefCode { get; set; }
    public string Category { get; set; } = "";
    public string Difficulty { get; set; } = "";
    public string QType { get; set; } = "";
    public string QuestionText { get; set; } = "";
    public string? OptionA { get; set; }
    public string? OptionB { get; set; }
    public string? OptionC { get; set; }
    public string? OptionD { get; set; }
    public string? CorrectOption { get; set; }
    public decimal Marks { get; set; }
    public string? ImageUrl { get; set; }
    public string? ScaleId { get; set; }
    public string? Facet { get; set; }
    public string? Domain { get; set; }
    public int ShownCount { get; set; }
    public bool IsActive { get; set; }
}
public sealed class CbtMappingDto
{
    public int Id { get; set; }
    public string? StaffCategoryCode { get; set; }
    public int? DepartmentId { get; set; }
    public string? Department { get; set; }
    public string? SubDepartment { get; set; }
    public string? DesignationCode { get; set; }
    public decimal? MinExperience { get; set; }
    public decimal? MaxExperience { get; set; }
    public int ExamId { get; set; }
    public string? ExamName { get; set; }
    public bool CbtRequired { get; set; }
    public bool IsActive { get; set; }
}
public sealed class CbtAttemptDto
{
    public int Id { get; set; }
    public int ApplicationId { get; set; }
    public int ExamId { get; set; }
    public string ExamName { get; set; } = "";
    public int AttemptNo { get; set; }
    public string Status { get; set; } = "";
    public string? Result { get; set; }
    public decimal Percentage { get; set; }
    public decimal Score { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public string? Remarks { get; set; }
}
public sealed class CbtStatusDto
{
    public bool Required { get; set; }
    public string Status { get; set; } = "Not required";      // Not required | Cleared | In progress | Pending
    public int? ExamId { get; set; }
    public string? ExamName { get; set; }
    public decimal? PassingPct { get; set; }
    public bool CanInterview { get; set; }
    public List<CbtAttemptDto> Attempts { get; set; } = new();
    public object? Call { get; set; }
}
public sealed class CbtSessionDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public DateOnly ExamDate { get; set; }
    public TimeSpan StartTime { get; set; }
    public TimeSpan EndTime { get; set; }
}
