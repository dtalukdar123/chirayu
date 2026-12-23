using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Hr;

/// <summary>
/// Computer based test (change 084), as in the JMCHRC recruitment portal.
///   Staff:     hr.cbt.manage (exams, question bank, mapping, links, sessions, calls, monitor actions), hr.cbt.view (results),
///              hr.cbt.psych (psychometric review). HR (hr.hiring.manage) and reviewers see a candidate's CBT status.
///   Candidate: exam.html, with a personal link (token) or, on exam day, the application number on an open link (CbtService.Runtime).
///   Interviews: a candidate whose post requires a CBT is interviewed only after clearing it (GateAsync, used by HiringService).
/// </summary>
public sealed partial class CbtService
{
    private readonly Db _db;
    public CbtService(Db db) { _db = db; }

    public const int AbandonGraceMs = 120_000;   // after the time + 2 min an unsent attempt is graded on its saved answers
    public const int SubmitGraceMs = 15_000;     // a manual submit later than the time + 15 s is "not cleared"

    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static ValidationFailed Invalid(string field, string msg) => new(new() { [field] = new[] { msg } });
    private static DateTime NowIst => DateTime.UtcNow.AddMinutes(330);
    private static DateOnly TodayIst => DateOnly.FromDateTime(NowIst);
    public static string Hash(string token) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(36)).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static void Manage(HrCaller who) { if (!who.Can("hr.cbt.manage")) throw new Forbidden("Only CBT managers can do this."); }
    private static void View(HrCaller who) { if (!(who.Can("hr.cbt.manage") || who.Can("hr.cbt.view"))) throw new Forbidden("You have no access to CBT results."); }
    private static bool SeesStatus(HrCaller who) => who.Can("hr.cbt.manage") || who.Can("hr.cbt.view") || who.Viewer || who.Reviewer;

    // ================================================================== the exam definition (what CbtPaper works on)
    private sealed class ExamRow
    {
        public int Id { get; set; }
        public int FacilityId { get; set; }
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
    }
    private const string ExamCols = @"ExamId AS Id, FacilityId, Code, Name, Description, Instructions, DurationMinutes, PassingPct, MaxAttempts, QuestionCount, RandomizeQuestions,
        RandomizeOptions, NegativeMarking, NegativeFactor, Part2Minutes, Blueprint, LinkOpen, IsActive";

    private static async Task<ExamRow?> ExamRowAsync(SqlConnection c, SqlTransaction? tx, int examId) =>
        await c.QuerySingleOrDefaultAsync<ExamRow>("SELECT " + ExamCols + " FROM hr.CbtExam WHERE ExamId = @examId", new { examId }, tx);

    /// <summary>The exam with its questions and the common pool. all = include inactive questions (to grade a paper already served).</summary>
    private static async Task<(ExamRow Row, CbtPaper.ExamDef Def)?> DefAsync(SqlConnection c, SqlTransaction? tx, int examId, bool all = false)
    {
        var e = await ExamRowAsync(c, tx, examId);
        if (e is null) return null;
        var qs = (await c.QueryAsync<CbtPaper.Q>(@"SELECT QuestionId AS Id, CAST(CASE WHEN ExamId IS NULL THEN 1 ELSE 0 END AS bit) AS Common, QType AS Type, Category, Difficulty,
                QuestionText AS Text, OptionA AS A, OptionB AS B, OptionC AS C, OptionD AS D, CorrectOption AS Correct, Marks, ImageUrl, ScaleId, Facet, Domain, ShownCount AS Shown
              FROM hr.CbtQuestion WHERE FacilityId = @f AND (ExamId = @examId OR ExamId IS NULL)" + (all ? "" : " AND IsActive = 1") + " ORDER BY QuestionId",
            new { f = e.FacilityId, examId }, tx)).ToList();
        var def = new CbtPaper.ExamDef
        {
            Id = e.Id, Name = e.Name, QuestionCount = e.QuestionCount, RandomizeQuestions = e.RandomizeQuestions, RandomizeOptions = e.RandomizeOptions,
            NegativeMarking = e.NegativeMarking, NegativeFactor = e.NegativeFactor, Blueprint = CbtPaper.NormBlueprint(e.Blueprint),
            Questions = qs.Where(q => !q.Common).ToList(), CommonPool = qs.Where(q => q.Common).ToList()
        };
        return (e, def);
    }
    private static bool Ready(CbtPaper.ExamDef d) => d.Questions.Count > 0 || (d.Blueprint.Count > 0 && d.CommonPool.Count > 0);

    private static Dictionary<string, int> Have(CbtPaper.ExamDef d)
    {
        var have = new Dictionary<string, int>();
        foreach (var q in d.Questions) { var k = "exam|" + CbtPaper.Norm(q.Category); have[k] = have.GetValueOrDefault(k) + 1; }
        foreach (var q in d.CommonPool) { var k = "common|" + CbtPaper.Norm(q.Category); have[k] = have.GetValueOrDefault(k) + 1; }
        return have;
    }
    /// <summary>How many questions this candidate will get (the instructions screen).</summary>
    private static int PaperSize(CbtPaper.ExamDef d, List<string> keys)
    {
        if (d.Blueprint.Count == 0) return d.QuestionCount > 0 && d.QuestionCount < d.Questions.Count ? d.QuestionCount : d.Questions.Count;
        var have = Have(d);
        return d.Blueprint.Sum(b =>
        {
            if (!b.Subject) { var n = have.GetValueOrDefault(b.Source + "|" + CbtPaper.Norm(b.Category)); return b.All ? n : Math.Min(b.Count, n); }
            var pool = keys.Count > 0 ? CbtPaper.SubjectPool(d, b, keys).Count : b.Subjects.Max(s => have.GetValueOrDefault("exam|" + CbtPaper.Norm(s)));
            return b.All || b.Count == 0 ? pool : Math.Min(b.Count, pool);
        });
    }

    // ================================================================== the candidate (application) and the exam mapped to them
    private sealed class AppCtx
    {
        public int ApplicationId { get; set; }
        public int FacilityId { get; set; }
        public string AppNo { get; set; } = "";
        public string Name { get; set; } = "";
        public string Mobile { get; set; } = "";
        public decimal? ExperienceYears { get; set; }
        public string? StaffCategoryCode { get; set; }
        public string? PositionType { get; set; }
        public int DepartmentId { get; set; }
        public string Department { get; set; } = "";
        public string? SubDepartment { get; set; }
        public string? DesignationCode { get; set; }
        public string Designation { get; set; } = "";
        public string Stage { get; set; } = "";
        public List<string> Keys => new[] { Department, SubDepartment, Designation }.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).ToList();
    }
    private const string AppSql = @"SELECT a.ApplicationId, a.FacilityId, a.AppNo, c.Name, c.Mobile, c.ExperienceYears, o.StaffCategoryCode, sc.Name AS PositionType, o.DepartmentId,
            d.Name AS Department, a.SubDepartment, o.DesignationCode, o.Title AS Designation, a.Stage
          FROM hr.Application a JOIN hr.Candidate c ON c.CandidateId = a.CandidateId JOIN hr.Opening o ON o.OpeningId = a.OpeningId
          JOIN core.Department d ON d.DepartmentId = o.DepartmentId LEFT JOIN core.LookupValue sc ON sc.TypeCode = 'STAFF_CAT' AND sc.Code = o.StaffCategoryCode";
    private static async Task<AppCtx?> AppAsync(SqlConnection c, SqlTransaction? tx, int appId) =>
        await c.QuerySingleOrDefaultAsync<AppCtx>(AppSql + " WHERE a.ApplicationId = @appId", new { appId }, tx);

    /// <summary>The mapping for a candidate: all its conditions fit; a band, a designation, a sub-department, a department and a
    /// position type each make it more specific (in that order); of two bands the narrower wins.</summary>
    private static async Task<CbtMappingDto?> MappingForAsync(SqlConnection c, SqlTransaction? tx, AppCtx a)
    {
        var maps = await c.QueryAsync<CbtMappingDto>(@"SELECT m.MappingId AS Id, m.StaffCategoryCode, m.DepartmentId, m.SubDepartment, m.DesignationCode, m.MinExperience, m.MaxExperience,
                m.ExamId, e.Name AS ExamName, m.CbtRequired, m.IsActive
              FROM hr.CbtMapping m JOIN hr.CbtExam e ON e.ExamId = m.ExamId WHERE m.FacilityId = @f AND m.IsActive = 1 AND e.IsActive = 1", new { f = a.FacilityId }, tx);
        var exp = a.ExperienceYears ?? 0;
        static bool Band(CbtMappingDto m) => m.MinExperience > 0 || m.MaxExperience is not null;
        return maps.Where(m =>
                (m.StaffCategoryCode is null || m.StaffCategoryCode == a.StaffCategoryCode)
                && (m.DepartmentId is null || m.DepartmentId == a.DepartmentId)
                && (m.SubDepartment is null || CbtPaper.Norm(m.SubDepartment) == CbtPaper.Norm(a.SubDepartment))
                && (m.DesignationCode is null || m.DesignationCode == a.DesignationCode)
                && (!(m.MinExperience > 0) || exp > m.MinExperience)
                && (m.MaxExperience is null || exp <= m.MaxExperience))
            .OrderByDescending(m => (Band(m) ? 16 : 0) + (m.DesignationCode is null ? 0 : 8) + (m.SubDepartment is null ? 0 : 4) + (m.DepartmentId is null ? 0 : 2) + (m.StaffCategoryCode is null ? 0 : 1))
            .ThenBy(m => (m.MaxExperience ?? 1_000_000) - (m.MinExperience ?? 0))
            .FirstOrDefault();
    }

    private const string AttemptSql = @"SELECT t.AttemptId AS Id, t.ApplicationId, t.ExamId, e.Name AS ExamName, t.AttemptNo, t.Status, t.Result, t.Percentage, t.Score, t.StartedAt, t.EndedAt, t.Remarks
          FROM hr.CbtAttempt t JOIN hr.CbtExam e ON e.ExamId = t.ExamId";

    /// <summary>Not required | Cleared | In progress | Pending, for one candidate. Abandoned attempts are graded first.</summary>
    private static async Task<CbtStatusDto> StatusAsync(SqlConnection c, SqlTransaction? tx, AppCtx a)
    {
        await FinalizeExpiredAsync(c, tx, a.ApplicationId);
        var m = await MappingForAsync(c, tx, a);
        var s = new CbtStatusDto
        {
            Required = m?.CbtRequired == true, ExamId = m?.ExamId, ExamName = m?.ExamName,
            Attempts = (await c.QueryAsync<CbtAttemptDto>(AttemptSql + " WHERE t.ApplicationId = @id ORDER BY t.StartedAt DESC", new { id = a.ApplicationId }, tx)).ToList()
        };
        if (m is not null) s.PassingPct = await c.ExecuteScalarAsync<decimal?>("SELECT PassingPct FROM hr.CbtExam WHERE ExamId = @e", new { e = m.ExamId }, tx);
        var live = s.Attempts.Where(x => x.Status != "VOIDED").ToList();
        s.Status = !s.Required ? (live.Any(x => x.Result == "CLEARED") ? "Cleared" : "Not required")
                 : live.Any(x => x.Result == "CLEARED") ? "Cleared" : live.Any(x => x.Status is "IN_PROGRESS" or "SUBMITTING") ? "In progress" : "Pending";
        s.CanInterview = !s.Required || s.Status == "Cleared";
        s.Call = await c.QuerySingleOrDefaultAsync(@"SELECT TOP 1 CallId AS id, ExamDate AS examDate, SessionName AS sessionName, ReportingTime AS reportingTime, Venue AS venue, Status AS status
              FROM hr.CbtCall WHERE ApplicationId = @id AND Status <> 'CANCELLED' ORDER BY CalledAt DESC", new { id = a.ApplicationId }, tx);
        return s;
    }

    public async Task<CbtStatusDto> StatusAsync(int applicationId, HrCaller who)
    {
        if (!SeesStatus(who)) throw new Forbidden("You have no access to CBT results.");
        await using var c = await _db.OpenAsync();
        var a = await AppAsync(c, null, applicationId);
        if (a is null || a.FacilityId != who.FacilityId) throw new NotFound("No such application");
        return await StatusAsync(c, null, a);
    }

    /// <summary>The interview gate: a candidate whose post requires a CBT is interviewed only after clearing it.</summary>
    public static async Task GateAsync(SqlConnection c, SqlTransaction tx, int applicationId)
    {
        var a = await AppAsync(c, tx, applicationId);
        if (a is null) return;
        var s = await StatusAsync(c, tx, a);
        if (s.CanInterview) return;
        throw Invalid("round", s.Status == "In progress"
            ? "The interview is locked: the candidate is taking the required CBT right now."
            : $"The interview is locked: this post requires the CBT ({s.ExamName}) and the candidate has not cleared it yet.");
    }

    // ================================================================== finishing attempts
    private sealed class OpenAttempt
    {
        public int Id { get; set; }
        public int ApplicationId { get; set; }
        public int ExamId { get; set; }
        public DateTime StartedAt { get; set; }
        public int DurationMinutes { get; set; }
        public string Served { get; set; } = "[]";
        public string SavedAnswers { get; set; } = "{}";
        public string Status { get; set; } = "";
        public byte CurrentPart { get; set; }
    }
    private static List<CbtPaper.Served> ServedOf(string? json) =>
        string.IsNullOrWhiteSpace(json) ? new() : JsonSerializer.Deserialize<List<CbtPaper.Served>>(json, CbtPaper.Json) ?? new();
    private static Dictionary<string, string> AnswersOf(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(json, CbtPaper.Json) ?? new(); } catch (JsonException) { return new(); }
    }

    /// <summary>Grades an attempt and closes it (manual submit and auto-finalisation alike).</summary>
    private static async Task<CbtPaper.Result> CompleteAsync(SqlConnection c, SqlTransaction? tx, int attemptId, CbtPaper.ExamDef d, decimal passing, List<CbtPaper.Served> served,
        Dictionary<string, string> answers, bool forceNotCleared, string? remarks)
    {
        var sc = CbtPaper.Score(d, served, answers);
        var result = !forceNotCleared && sc.Percentage >= passing ? "CLEARED" : "NOT_CLEARED";
        await c.ExecuteAsync("DELETE hr.CbtAnswer WHERE AttemptId = @attemptId", new { attemptId }, tx);
        foreach (var r in sc.Rows)
            await c.ExecuteAsync("INSERT hr.CbtAnswer (AttemptId, QuestionId, Selected, Correct, IsCorrect, Marks) VALUES (@attemptId, @q, @s, @r, @ok, @m)",
                new { attemptId, q = r.QuestionId, s = r.Selected, r = r.Right, ok = r.Ok, m = r.Awarded }, tx);
        await c.ExecuteAsync(@"UPDATE hr.CbtAttempt SET Status = 'COMPLETED', EndedAt = SYSUTCDATETIME(), Result = @result, Attempted = @at, Correct = @co, Wrong = @wr, Score = @sc,
                MaxScore = @mx, Percentage = @pc, TotalQuestions = @n, Remarks = COALESCE(@remarks, Remarks), Psych = @psych, SavedAnswers = @ans, UpdatedAt = SYSUTCDATETIME()
            WHERE AttemptId = @attemptId",
            new { result, at = sc.Attempted, co = sc.Correct, wr = sc.Wrong, sc = sc.Score, mx = sc.MaxScore, pc = sc.Percentage, n = served.Count, remarks,
                  psych = sc.Psych is null ? null : JsonSerializer.Serialize(sc.Psych, CbtPaper.Json), ans = JsonSerializer.Serialize(answers), attemptId }, tx);
        await c.ExecuteAsync("UPDATE hr.CbtInvitation SET Status = 'COMPLETED', UsedAt = SYSUTCDATETIME() WHERE AttemptId = @attemptId", new { attemptId }, tx);
        return sc;
    }

    /// <summary>Attempts whose time is over and that were never submitted (browser closed, no network) are graded on their saved answers.</summary>
    private static async Task<int> FinalizeExpiredAsync(SqlConnection c, SqlTransaction? tx, int? applicationId, int max = 25)
    {
        var rows = (await c.QueryAsync<OpenAttempt>(@"SELECT TOP (@max) AttemptId AS Id, ApplicationId, ExamId, StartedAt, DurationMinutes, Served, SavedAnswers, Status, CurrentPart
              FROM hr.CbtAttempt WHERE Status IN ('IN_PROGRESS', 'SUBMITTING') AND (@applicationId IS NULL OR ApplicationId = @applicationId)
               AND DATEADD(millisecond, @grace, DATEADD(minute, DurationMinutes, StartedAt)) < SYSUTCDATETIME()", new { applicationId, max, grace = AbandonGraceMs }, tx)).ToList();
        foreach (var a in rows)
        {
            var claimed = await c.ExecuteAsync("UPDATE hr.CbtAttempt SET Status = 'SUBMITTING' WHERE AttemptId = @id AND Status IN ('IN_PROGRESS', 'SUBMITTING')", new { id = a.Id }, tx);
            if (claimed == 0) continue;
            var d = await DefAsync(c, tx, a.ExamId, all: true);
            if (d is null) continue;
            var passing = await c.ExecuteScalarAsync<decimal>("SELECT PassingPct FROM hr.CbtAttempt WHERE AttemptId = @id", new { id = a.Id }, tx);
            await CompleteAsync(c, tx, a.Id, d.Value.Def, passing, ServedOf(a.Served), AnswersOf(a.SavedAnswers), false, "Auto-submitted: time over (saved answers graded)");
        }
        return rows.Count;
    }

    // ================================================================== exams
    public async Task<IEnumerable<CbtExamDto>> ExamsAsync(HrCaller who)
    {
        if (!(who.Can("hr.cbt.manage") || who.Can("hr.cbt.view") || who.Hr)) throw new Forbidden("You have no access to CBT.");
        await using var c = await _db.OpenAsync();
        var list = (await c.QueryAsync<CbtExamDto>(@"SELECT e.ExamId AS Id, e.Code, e.Name, e.Description, e.Instructions, e.DurationMinutes, e.PassingPct, e.MaxAttempts, e.QuestionCount,
                e.RandomizeQuestions, e.RandomizeOptions, e.NegativeMarking, e.NegativeFactor, e.Part2Minutes, e.Blueprint, e.LinkOpen, e.IsActive,
                (SELECT COUNT(*) FROM hr.CbtQuestion q WHERE q.ExamId = e.ExamId AND q.IsActive = 1) AS Questions,
                (SELECT COUNT(*) FROM hr.CbtAttempt t WHERE t.ExamId = e.ExamId AND t.Status <> 'VOIDED') AS Attempts
              FROM hr.CbtExam e WHERE e.FacilityId = @f ORDER BY e.IsActive DESC, e.Name", new { f = who.FacilityId })).ToList();
        foreach (var e in list)
        {
            var d = await DefAsync(c, null, e.Id);
            if (d is not null) e.PaperSize = PaperSize(d.Value.Def, new());
        }
        return list;
    }

    public async Task<object> ExamAsync(int id, HrCaller who)
    {
        Manage(who);
        await using var c = await _db.OpenAsync();
        var d = await DefAsync(c, null, id) ?? throw new NotFound("No such exam");
        if (d.Row.FacilityId != who.FacilityId) throw new NotFound("No such exam");
        static object Cats(IEnumerable<CbtPaper.Q> qs) => qs.GroupBy(q => q.Category).Select(g => new { category = g.Key, count = g.Count(), scale = g.Count(q => q.Type == "SCALE") }).OrderBy(x => x.category);
        return new { exam = d.Row, sections = d.Def.Blueprint, examCategories = Cats(d.Def.Questions), commonCategories = Cats(d.Def.CommonPool), paperSize = PaperSize(d.Def, new()) };
    }

    public async Task<IEnumerable<CbtExamDto>> SaveExamAsync(int? id, CbtExamEdit b, HrCaller who)
    {
        Manage(who);
        var code = Regex.Replace((b.Code ?? "").Trim().ToUpperInvariant(), "[^A-Z0-9_-]", "");
        if (code.Length is < 3 or > 30) throw Invalid("code", "Give a short code of 3 to 30 letters and digits, e.g. NURSING-L1 (it appears in the exam link)");
        var name = Clean(b.Name, 150) ?? throw Invalid("name", "Name the exam");
        if (b.DurationMinutes is null or < 1 or > 600) throw Invalid("durationMinutes", "The duration must be 1 to 600 minutes");
        if (b.PassingPct is null or < 0 or > 100) throw Invalid("passingPct", "The passing percentage must be 0 to 100");
        if (b.MaxAttempts is < 1 or > 10) throw Invalid("maxAttempts", "Allow 1 to 10 attempts");
        if (b.QuestionCount is < 0) throw Invalid("questionCount", "The question count cannot be negative");
        if (b.NegativeFactor is < 0 or > 4) throw Invalid("negativeFactor", "The negative marking factor must be 0 to 4");
        if (b.Part2Minutes is < 0 or > 240) throw Invalid("part2Minutes", "Part 2 time must be 0 to 240 minutes");
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.CbtExam WHERE Code = @code AND ExamId <> ISNULL(@id, 0)", new { code, id }) > 0) throw Invalid("code", "Another exam has this code");
        var p = new
        {
            f = who.FacilityId, code, name, desc = Clean(b.Description, 2000), ins = Clean(b.Instructions, 2000), dur = b.DurationMinutes, pass = b.PassingPct, att = b.MaxAttempts ?? 1,
            qc = b.QuestionCount ?? 0, rq = b.RandomizeQuestions ?? true, ro = b.RandomizeOptions ?? true, neg = b.NegativeMarking ?? true, nf = b.NegativeFactor ?? 1, p2 = b.Part2Minutes ?? 30,
            act = b.IsActive ?? true, u = who.Username, id
        };
        if (id is null)
            await c.ExecuteAsync(@"INSERT hr.CbtExam (FacilityId, Code, Name, Description, Instructions, DurationMinutes, PassingPct, MaxAttempts, QuestionCount, RandomizeQuestions, RandomizeOptions,
                    NegativeMarking, NegativeFactor, Part2Minutes, IsActive, CreatedBy) VALUES (@f, @code, @name, @desc, @ins, @dur, @pass, @att, @qc, @rq, @ro, @neg, @nf, @p2, @act, @u)", p);
        else if (await c.ExecuteAsync(@"UPDATE hr.CbtExam SET Code = @code, Name = @name, Description = @desc, Instructions = @ins, DurationMinutes = @dur, PassingPct = @pass, MaxAttempts = @att,
                    QuestionCount = @qc, RandomizeQuestions = @rq, RandomizeOptions = @ro, NegativeMarking = @neg, NegativeFactor = @nf, Part2Minutes = @p2, IsActive = @act,
                    LinkOpen = CASE WHEN @act = 0 THEN 0 ELSE LinkOpen END, UpdatedBy = @u, UpdatedAt = SYSUTCDATETIME() WHERE ExamId = @id AND FacilityId = @f", p) == 0)
            throw new NotFound("No such exam");
        return await ExamsAsync(who);
    }

    public async Task<object> SaveBlueprintAsync(int id, CbtBlueprintInput b, HrCaller who)
    {
        Manage(who);
        await using var c = await _db.OpenAsync();
        var d = await DefAsync(c, null, id) ?? throw new NotFound("No such exam");
        if (d.Row.FacilityId != who.FacilityId) throw new NotFound("No such exam");
        (List<CbtPaper.Section> Sections, int Total, string Message) r;
        try { r = CbtPaper.CheckBlueprint(b.Sections ?? new(), Have(d.Def)); } catch (ArgumentException ex) { throw Invalid("sections", ex.Message); }
        await c.ExecuteAsync("UPDATE hr.CbtExam SET Blueprint = @bp, UpdatedBy = @u, UpdatedAt = SYSUTCDATETIME() WHERE ExamId = @id",
            new { bp = r.Sections.Count == 0 ? null : JsonSerializer.Serialize(r.Sections, CbtPaper.Json), u = who.Username, id });
        return new { message = r.Message, total = r.Total, sections = r.Sections };
    }

    // ================================================================== question bank
    public async Task<IEnumerable<CbtQuestionDto>> QuestionsAsync(int? examId, bool common, string? q, HrCaller who)
    {
        Manage(who);
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<CbtQuestionDto>(@"SELECT QuestionId AS Id, ExamId, RefCode, Category, Difficulty, QType, QuestionText, OptionA, OptionB, OptionC, OptionD, CorrectOption, Marks,
                ImageUrl, ScaleId, Facet, Domain, ShownCount, IsActive
              FROM hr.CbtQuestion WHERE FacilityId = @f AND " + (common ? "ExamId IS NULL" : "ExamId = @examId") + @"
               AND (@q = '' OR QuestionText LIKE @like OR Category LIKE @like OR RefCode LIKE @like) ORDER BY Category, QuestionId",
            new { f = who.FacilityId, examId, q = (q ?? "").Trim(), like = "%" + (q ?? "").Trim() + "%" });
    }

    private static (string Type, string? Scale) CheckQuestion(string? qtype, string? scale, string? text, string? a, string? b, string? cc, string? d, string? correct, decimal? marks, string? img, List<string> errs)
    {
        var t = (qtype ?? "MCQ").Trim().ToUpperInvariant();
        if (t is "LIKERT" or "PSYCHOMETRIC" or "RATING SCALE" or "RATINGSCALE") t = "SCALE";
        if (t is not ("MCQ" or "SCALE")) errs.Add("Question type must be MCQ or SCALE");
        if (string.IsNullOrWhiteSpace(text)) errs.Add("Question text is required");
        string? sid = null;
        if (t == "SCALE") { sid = (scale ?? "").Trim().ToUpperInvariant(); if (!CbtPaper.Scales.ContainsKey(sid)) errs.Add("Scale ID must be RES5 or PID4"); }
        else
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b) || string.IsNullOrWhiteSpace(cc) || string.IsNullOrWhiteSpace(d)) errs.Add("Options A, B, C and D are required");
            if ((correct ?? "").Trim().ToUpperInvariant() is not ("A" or "B" or "C" or "D")) errs.Add("Correct option must be A, B, C or D");
        }
        if (marks is <= 0 or > 100) errs.Add("Marks must be more than 0");
        if (!string.IsNullOrWhiteSpace(img) && !img.Trim().StartsWith("https://", StringComparison.OrdinalIgnoreCase)) errs.Add("The image must be an https:// address");
        return (t, sid);
    }

    public async Task<CbtQuestionDto> SaveQuestionAsync(int? id, CbtQuestionEdit b, HrCaller who)
    {
        Manage(who);
        var errs = new List<string>();
        var (t, sid) = CheckQuestion(b.QType, b.ScaleId, b.QuestionText, b.OptionA, b.OptionB, b.OptionC, b.OptionD, b.CorrectOption, b.Marks ?? 1, b.ImageUrl, errs);
        if (errs.Count > 0) throw Invalid("question", string.Join("; ", errs));
        await using var c = await _db.OpenAsync();
        if (b.ExamId is { } ex && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.CbtExam WHERE ExamId = @ex AND FacilityId = @f", new { ex, f = who.FacilityId }) == 0) throw Invalid("examId", "No such exam");
        var p = new
        {
            f = who.FacilityId, ex = b.ExamId, cat = Clean(b.Category, 100) ?? "General", dif = Clean(b.Difficulty, 10) ?? "Easy", t, txt = Clean(b.QuestionText, 2000),
            a = t == "MCQ" ? Clean(b.OptionA, 500) : null, bb = t == "MCQ" ? Clean(b.OptionB, 500) : null, cc = t == "MCQ" ? Clean(b.OptionC, 500) : null, d = t == "MCQ" ? Clean(b.OptionD, 500) : null,
            cor = t == "MCQ" ? b.CorrectOption!.Trim().ToUpperInvariant() : null, mk = t == "SCALE" ? 0.01m : (b.Marks ?? 1), img = Clean(b.ImageUrl, 400), sid,
            fac = t == "SCALE" ? Clean(b.Facet, 80) : null, dom = t == "SCALE" ? Clean(b.Domain, 80) : null, act = b.IsActive ?? true, u = who.Username, id
        };
        if (id is null)
            id = await c.ExecuteScalarAsync<int>(@"INSERT hr.CbtQuestion (FacilityId, ExamId, Category, Difficulty, QType, QuestionText, OptionA, OptionB, OptionC, OptionD, CorrectOption, Marks, ImageUrl,
                    ScaleId, Facet, Domain, IsActive, UpdatedBy) OUTPUT INSERTED.QuestionId VALUES (@f, @ex, @cat, @dif, @t, @txt, @a, @bb, @cc, @d, @cor, @mk, @img, @sid, @fac, @dom, @act, @u)", p);
        else if (await c.ExecuteAsync(@"UPDATE hr.CbtQuestion SET ExamId = @ex, Category = @cat, Difficulty = @dif, QType = @t, QuestionText = @txt, OptionA = @a, OptionB = @bb, OptionC = @cc,
                    OptionD = @d, CorrectOption = @cor, Marks = @mk, ImageUrl = @img, ScaleId = @sid, Facet = @fac, Domain = @dom, IsActive = @act, UpdatedBy = @u, UpdatedAt = SYSUTCDATETIME()
                 WHERE QuestionId = @id AND FacilityId = @f", p) == 0) throw new NotFound("No such question");
        return await c.QuerySingleAsync<CbtQuestionDto>(@"SELECT QuestionId AS Id, ExamId, RefCode, Category, Difficulty, QType, QuestionText, OptionA, OptionB, OptionC, OptionD, CorrectOption, Marks,
                ImageUrl, ScaleId, Facet, Domain, ShownCount, IsActive FROM hr.CbtQuestion WHERE QuestionId = @id", new { id });
    }

    public async Task<object> SetActiveAsync(CbtActiveInput b, HrCaller who)
    {
        Manage(who);
        var ids = (b.Ids ?? new()).Distinct().ToList();
        if (ids.Count == 0) throw Invalid("ids", "Select at least one question");
        await using var c = await _db.OpenAsync();
        var n = await c.ExecuteAsync("UPDATE hr.CbtQuestion SET IsActive = @on, UpdatedBy = @u, UpdatedAt = SYSUTCDATETIME() WHERE QuestionId IN @ids AND FacilityId = @f",
            new { on = b.Active ?? true, u = who.Username, ids, f = who.FacilityId });
        return new { updated = n };
    }

    /// <summary>Imports a question file (the recruitment portal's columns). The whole file is checked first: one bad row and nothing is saved.
    /// "Exam ID" is the exam's code here (or COMMON for the common pool); a known "Question ID" updates that question.</summary>
    public async Task<object> ImportAsync(CbtImport b, HrCaller who)
    {
        Manage(who);
        var rows = b.Rows ?? new();
        if (rows.Count == 0) throw Invalid("rows", "The file has no question rows");
        if (rows.Count > 2000) throw Invalid("rows", "Up to 2,000 questions in one file");
        await using var c = await _db.OpenAsync();
        var exams = (await c.QueryAsync<(int Id, string Code, bool IsActive)>("SELECT ExamId, Code, IsActive FROM hr.CbtExam WHERE FacilityId = @f", new { f = who.FacilityId }))
            .ToDictionary(x => x.Code.ToUpperInvariant());
        var known = (await c.QueryAsync<(int Id, string Ref)>("SELECT QuestionId, RefCode FROM hr.CbtQuestion WHERE FacilityId = @f AND RefCode IS NOT NULL", new { f = who.FacilityId }))
            .ToDictionary(x => x.Ref.ToUpperInvariant(), x => x.Id);
        var errors = new List<string>(); var seen = new Dictionary<string, int>();
        var ok = new List<(CbtImportRow R, int? Exam, string Type, string? Scale, decimal Marks, bool Active, int? Existing)>();
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i]; var errs = new List<string>(); var rowNo = i + 2;
            var ex = (r.ExamId ?? "").Trim().ToUpperInvariant();
            int? examId = null;
            if (ex.Length == 0) errs.Add("Exam ID is required (the exam's code, or COMMON)");
            else if (ex != "COMMON") { if (!exams.TryGetValue(ex, out var e)) errs.Add($"No exam with the code {ex}"); else if (!e.IsActive) errs.Add("The exam is not active"); else examId = e.Id; }
            var mk = 1m;
            if (!string.IsNullOrWhiteSpace(r.Marks) && !decimal.TryParse(r.Marks, out mk)) errs.Add("Marks must be a number");
            var act = (r.Active ?? "").Trim().ToLowerInvariant();
            if (act.Length > 0 && act is not ("true" or "false" or "yes" or "no" or "y" or "n" or "1" or "0" or "active" or "inactive")) errs.Add("Active must be Yes or No");
            var (t, sid) = CheckQuestion(r.QuestionType, r.ScaleId, r.QuestionText, r.OptionA, r.OptionB, r.OptionC, r.OptionD, r.CorrectOption, mk, r.QuestionImageUrl, errs);
            var refc = Clean(r.QuestionId, 40)?.ToUpperInvariant();
            if (refc is not null) { if (seen.TryGetValue(refc, out var at)) errs.Add($"Question ID repeated (also row {at})"); else seen[refc] = rowNo; }
            if (errs.Count > 0) errors.Add($"Row {rowNo}: {string.Join("; ", errs)}");
            else ok.Add((r, examId, t, sid, mk, act.Length == 0 || act is "true" or "yes" or "y" or "1" or "active", refc is not null && known.TryGetValue(refc, out var kid) ? kid : null));
        }
        if (errors.Count > 0)
            throw Invalid("rows", "Nothing was saved. Correct these rows and upload again:\n" + string.Join("\n", errors.Take(60)) + (errors.Count > 60 ? $"\n…and {errors.Count - 60} more" : ""));
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        int added = 0, updated = 0;
        foreach (var x in ok)
        {
            var r = x.R; var mcq = x.Type == "MCQ";
            var p = new
            {
                f = who.FacilityId, ex = x.Exam, refc = Clean(r.QuestionId, 40), cat = Clean(r.Category, 100) ?? "General", dif = Clean(r.Difficulty, 10) ?? "Easy", t = x.Type, txt = Clean(r.QuestionText, 2000),
                a = mcq ? Clean(r.OptionA, 500) : null, bb = mcq ? Clean(r.OptionB, 500) : null, cc = mcq ? Clean(r.OptionC, 500) : null, d = mcq ? Clean(r.OptionD, 500) : null,
                cor = mcq ? r.CorrectOption!.Trim().ToUpperInvariant() : null, mk = mcq ? x.Marks : 0.01m, img = Clean(r.QuestionImageUrl, 400), sid = x.Scale,
                fac = mcq ? null : Clean(r.Facet, 80), dom = mcq ? null : Clean(r.Domain, 80), act = x.Active, u = who.Username, id = x.Existing
            };
            if (x.Existing is null)
            {
                await c.ExecuteAsync(@"INSERT hr.CbtQuestion (FacilityId, ExamId, RefCode, Category, Difficulty, QType, QuestionText, OptionA, OptionB, OptionC, OptionD, CorrectOption, Marks, ImageUrl,
                        ScaleId, Facet, Domain, IsActive, UpdatedBy) VALUES (@f, @ex, @refc, @cat, @dif, @t, @txt, @a, @bb, @cc, @d, @cor, @mk, @img, @sid, @fac, @dom, @act, @u)", p, tx);
                added++;
            }
            else
            {
                await c.ExecuteAsync(@"UPDATE hr.CbtQuestion SET ExamId = @ex, Category = @cat, Difficulty = @dif, QType = @t, QuestionText = @txt, OptionA = @a, OptionB = @bb, OptionC = @cc, OptionD = @d,
                        CorrectOption = @cor, Marks = @mk, ImageUrl = @img, ScaleId = @sid, Facet = @fac, Domain = @dom, IsActive = @act, UpdatedBy = @u, UpdatedAt = SYSUTCDATETIME() WHERE QuestionId = @id", p, tx);
                updated++;
            }
        }
        await tx.CommitAsync();
        return new { added, updated, message = $"{added} question(s) added, {updated} updated." };
    }

    /// <summary>A sample paper as a candidate would get it, with the answers (for HR). Exposure counts are not changed.</summary>
    public async Task<object> PreviewAsync(int examId, int? applicationId, HrCaller who)
    {
        Manage(who);
        await using var c = await _db.OpenAsync();
        var d = await DefAsync(c, null, examId) ?? throw new NotFound("No such exam");
        if (d.Row.FacilityId != who.FacilityId) throw new NotFound("No such exam");
        var keys = new List<string>();
        if (applicationId is { } ap && await AppAsync(c, null, ap) is { } a) keys = a.Keys;
        else
        {
            // without a candidate: the first subject set of a subject-specific section
            var sj = d.Def.Blueprint.FirstOrDefault(s => s.Subject);
            if (sj is not null) keys = new() { sj.Subjects[0] };
        }
        List<CbtPaper.Served> served;
        try { served = CbtPaper.Build(d.Def, keys); } catch (InvalidOperationException ex) { throw Invalid("exam", ex.Message); }
        var by = CbtPaper.ById(d.Def);
        return new
        {
            exam = d.Row.Name, total = served.Count,
            questions = served.Select(s => by[s.Id]).Select(q => new { id = q.Id, category = q.Category, type = q.Type, text = q.Text, a = q.A, b = q.B, c = q.C, d = q.D, correct = q.Correct, marks = q.Marks, scale = q.ScaleId, common = q.Common })
        };
    }

    // ================================================================== mapping
    public async Task<IEnumerable<CbtMappingDto>> MappingsAsync(HrCaller who)
    {
        if (!(who.Can("hr.cbt.manage") || who.Can("hr.cbt.view"))) throw new Forbidden("You have no access to CBT.");
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<CbtMappingDto>(@"SELECT m.MappingId AS Id, m.StaffCategoryCode, m.DepartmentId, d.Name AS Department, m.SubDepartment, m.DesignationCode, m.MinExperience, m.MaxExperience,
                m.ExamId, e.Name AS ExamName, m.CbtRequired, m.IsActive
              FROM hr.CbtMapping m JOIN hr.CbtExam e ON e.ExamId = m.ExamId LEFT JOIN core.Department d ON d.DepartmentId = m.DepartmentId
             WHERE m.FacilityId = @f ORDER BY m.IsActive DESC, m.StaffCategoryCode, d.Name, m.DesignationCode, m.MinExperience", new { f = who.FacilityId });
    }

    public async Task<IEnumerable<CbtMappingDto>> SaveMappingAsync(int? id, CbtMappingEdit b, HrCaller who)
    {
        Manage(who);
        if (b.MinExperience is < 0 || b.MaxExperience is < 0 || (b.MinExperience is { } lo && b.MaxExperience is { } hi && hi < lo)) throw Invalid("maxExperience", "The experience band is not right");
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.CbtExam WHERE ExamId = @e AND FacilityId = @f", new { e = b.ExamId, f = who.FacilityId }) == 0) throw Invalid("examId", "Choose the exam");
        if (b.DepartmentId is { } dep && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE DepartmentId = @dep", new { dep }) == 0) throw Invalid("departmentId", "No such department");
        string? Lk(string type, string? code) => string.IsNullOrWhiteSpace(code) ? null : code.Trim().ToUpperInvariant();
        var cat = Lk("STAFF_CAT", b.StaffCategoryCode); var des = Lk("DESIGNATION", b.DesignationCode);
        if (cat is not null && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = 'STAFF_CAT' AND Code = @cat", new { cat }) == 0) throw Invalid("staffCategoryCode", "No such position type");
        if (des is not null && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = 'DESIGNATION' AND Code = @des", new { des }) == 0) throw Invalid("designationCode", "No such designation");
        var p = new { f = who.FacilityId, cat, dep = b.DepartmentId, sub = Clean(b.SubDepartment, 120), des, lo = b.MinExperience, hi = b.MaxExperience, e = b.ExamId, req = b.CbtRequired ?? true, act = b.IsActive ?? true, u = who.Username, id };
        var dup = await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM hr.CbtMapping WHERE FacilityId = @f AND IsActive = 1 AND @act = 1 AND MappingId <> ISNULL(@id, 0)
              AND ISNULL(StaffCategoryCode, '') = ISNULL(@cat, '') AND ISNULL(DepartmentId, 0) = ISNULL(@dep, 0) AND ISNULL(SubDepartment, N'') = ISNULL(@sub, N'')
              AND ISNULL(DesignationCode, '') = ISNULL(@des, '') AND ISNULL(MinExperience, -1) = ISNULL(@lo, -1) AND ISNULL(MaxExperience, -1) = ISNULL(@hi, -1)", p);
        if (dup > 0) throw Invalid("examId", "An active mapping with the same conditions already exists");
        if (id is null)
            await c.ExecuteAsync(@"INSERT hr.CbtMapping (FacilityId, StaffCategoryCode, DepartmentId, SubDepartment, DesignationCode, MinExperience, MaxExperience, ExamId, CbtRequired, IsActive, UpdatedBy)
                VALUES (@f, @cat, @dep, @sub, @des, @lo, @hi, @e, @req, @act, @u)", p);
        else if (await c.ExecuteAsync(@"UPDATE hr.CbtMapping SET StaffCategoryCode = @cat, DepartmentId = @dep, SubDepartment = @sub, DesignationCode = @des, MinExperience = @lo, MaxExperience = @hi,
                    ExamId = @e, CbtRequired = @req, IsActive = @act, UpdatedBy = @u, UpdatedAt = SYSUTCDATETIME() WHERE MappingId = @id AND FacilityId = @f", p) == 0)
            throw new NotFound("No such mapping");
        return await MappingsAsync(who);
    }

    /// <summary>Before exam day: for every job opening with candidates, which exam they get and who has none.</summary>
    public async Task<IEnumerable<object>> CoverageAsync(HrCaller who)
    {
        if (!(who.Can("hr.cbt.manage") || who.Can("hr.cbt.view"))) throw new Forbidden("You have no access to CBT.");
        await using var c = await _db.OpenAsync();
        var apps = (await c.QueryAsync<AppCtx>(AppSql + " WHERE a.FacilityId = @f AND a.Stage NOT IN ('JOINED', 'REJECTED', 'WITHDRAWN', 'DECLINED')", new { f = who.FacilityId })).ToList();
        var outp = new List<object>();
        foreach (var g in apps.GroupBy(a => (a.Designation, a.Department, a.PositionType)))
        {
            var byExam = new Dictionary<string, int>(); int none = 0, notReq = 0;
            foreach (var a in g)
            {
                var m = await MappingForAsync(c, null, a);
                if (m is null) none++;
                else if (!m.CbtRequired) notReq++;
                else byExam[m.ExamName ?? "?"] = byExam.GetValueOrDefault(m.ExamName ?? "?") + 1;
            }
            outp.Add(new { post = g.Key.Designation, department = g.Key.Department, positionType = g.Key.PositionType ?? "Not specified", candidates = g.Count(), noExam = none, notRequired = notReq,
                exams = byExam.Select(x => new { exam = x.Key, count = x.Value }) });
        }
        return outp;
    }

    // ================================================================== personal links (invitations)
    private static async Task<(string Token, DateTime Expires)> IssueAsync(SqlConnection c, SqlTransaction tx, int appId, int examId, int hours, string source, string by)
    {
        await c.ExecuteAsync("UPDATE hr.CbtInvitation SET Status = 'REPLACED', UsedAt = SYSUTCDATETIME() WHERE ApplicationId = @appId AND ExamId = @examId AND Status IN ('ISSUED', 'STARTED')",
            new { appId, examId }, tx);
        var token = NewToken();
        var exp = DateTime.UtcNow.AddHours(Math.Clamp(hours, 1, 168));
        await c.ExecuteAsync(@"INSERT hr.CbtInvitation (ApplicationId, ExamId, TokenHash, ExpiresAt, Status, Source, CreatedBy) VALUES (@appId, @examId, @h, @exp, 'ISSUED', @source, @by)",
            new { appId, examId, h = Hash(token), exp, source, by }, tx);
        return (token, exp);
    }

    /// <summary>HR: a personal exam link for one candidate (the mapped exam unless another is chosen). Older links stop working.</summary>
    public async Task<object> InviteAsync(CbtInviteInput b, HrCaller who)
    {
        Manage(who);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var a = await AppAsync(c, tx, b.ApplicationId ?? 0);
        if (a is null || a.FacilityId != who.FacilityId) throw new NotFound("No such application");
        var examId = b.ExamId ?? (await MappingForAsync(c, tx, a))?.ExamId ?? throw Invalid("examId", "No exam is mapped to this candidate's post: choose the exam");
        var d = await DefAsync(c, tx, examId) ?? throw Invalid("examId", "No such exam");
        if (d.Row.FacilityId != who.FacilityId || !d.Row.IsActive) throw Invalid("examId", "The exam is not active");
        if (!Ready(d.Def)) throw Invalid("examId", "The exam has no active questions yet");
        var (token, exp) = await IssueAsync(c, tx, a.ApplicationId, examId, b.Hours ?? 48, "HR", who.Username);
        await tx.CommitAsync();
        return new { token, link = "exam.html?t=" + token, expiresAt = exp, exam = d.Row.Name, candidate = a.Name, mobile = a.Mobile };
    }

    /// <summary>HR: cancel the latest attempt (kept, marked voided) and issue a new link.</summary>
    public async Task<object> ReattemptAsync(CbtInviteInput b, HrCaller who)
    {
        Manage(who);
        var reason = Clean(b.Reason, 300) ?? throw Invalid("reason", "Write the reason for the re-attempt");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var a = await AppAsync(c, tx, b.ApplicationId ?? 0);
        if (a is null || a.FacilityId != who.FacilityId) throw new NotFound("No such application");
        await FinalizeExpiredAsync(c, tx, a.ApplicationId);
        var examId = b.ExamId ?? (await MappingForAsync(c, tx, a))?.ExamId ?? throw Invalid("examId", "Choose the exam");
        var live = (await c.QueryAsync<CbtAttemptDto>(AttemptSql + " WHERE t.ApplicationId = @app AND t.ExamId = @examId AND t.Status <> 'VOIDED' ORDER BY t.StartedAt DESC",
            new { app = a.ApplicationId, examId }, tx)).ToList();
        if (live.Any(x => x.Result == "CLEARED")) throw Invalid("examId", "The candidate has already cleared this exam: a re-attempt is not needed");
        if (live.FirstOrDefault() is { } last)
            await c.ExecuteAsync("UPDATE hr.CbtAttempt SET Status = 'VOIDED', Remarks = @r, UpdatedAt = SYSUTCDATETIME() WHERE AttemptId = @id",
                new { id = last.Id, r = $"Voided by {who.Username} on {TodayIst:dd-MM-yyyy}: {reason}" }, tx);
        var (token, exp) = await IssueAsync(c, tx, a.ApplicationId, examId, b.Hours ?? 48, "HR", who.Username);
        await tx.CommitAsync();
        return new { token, link = "exam.html?t=" + token, expiresAt = exp, voided = live.FirstOrDefault()?.Id, message = live.Count > 0 ? "The last attempt is cancelled and a new link is ready." : "A new link is ready." };
    }

    // ================================================================== open links and sessions
    public async Task<object> LinksAsync(HrCaller who)
    {
        Manage(who);
        await using var c = await _db.OpenAsync();
        return new
        {
            common = await c.ExecuteScalarAsync<string>("SELECT Value FROM hr.CbtSetting WHERE Name = 'COMMON_LINK'") == "1",
            exams = await c.QueryAsync("SELECT ExamId AS id, Code AS code, Name AS name, LinkOpen AS [on] FROM hr.CbtExam WHERE FacilityId = @f AND IsActive = 1 ORDER BY Name", new { f = who.FacilityId }),
            sessions = await SessionsOfAsync(c, who.FacilityId, TodayIst.AddDays(-1)),
            now = SessionNow(await SessionsOfAsync(c, who.FacilityId, TodayIst))
        };
    }
    public async Task<object> SetCommonLinkAsync(CbtOnInput b, HrCaller who)
    {
        Manage(who);
        await using var c = await _db.OpenAsync();
        await c.ExecuteAsync("UPDATE hr.CbtSetting SET Value = @v, UpdatedBy = @u, UpdatedAt = SYSUTCDATETIME() WHERE Name = 'COMMON_LINK'", new { v = b.On == true ? "1" : "0", u = who.Username });
        return await LinksAsync(who);
    }
    public async Task<object> SetExamLinkAsync(int id, CbtOnInput b, HrCaller who)
    {
        Manage(who);
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteAsync("UPDATE hr.CbtExam SET LinkOpen = @on WHERE ExamId = @id AND FacilityId = @f AND (IsActive = 1 OR @on = 0)", new { on = b.On == true, id, f = who.FacilityId }) == 0)
            throw Invalid("id", "No such active exam");
        return await LinksAsync(who);
    }

    private static async Task<List<CbtSessionDto>> SessionsOfAsync(SqlConnection c, int? fac, DateOnly from) =>
        (await c.QueryAsync<CbtSessionDto>(@"SELECT SessionId AS Id, Name, ExamDate, StartTime, EndTime FROM hr.CbtSession WHERE (@fac IS NULL OR FacilityId = @fac) AND ExamDate >= @from
             ORDER BY ExamDate, StartTime", new { fac, from = from.ToDateTime(TimeOnly.MinValue) })).ToList();

    /// <summary>Today's sessions: enforced when there is at least one; the running one (if any) and the next.</summary>
    private static object SessionNow(List<CbtSessionDto> list)
    {
        var today = list.Where(s => s.ExamDate == TodayIst).ToList();
        var now = NowIst.TimeOfDay;
        var active = today.FirstOrDefault(s => s.StartTime <= now && now < s.EndTime);
        var next = today.FirstOrDefault(s => s.StartTime > now);
        return new { enforced = today.Count > 0, active = active?.Name, activeEnd = active?.EndTime, next = next?.Name, nextStart = next?.StartTime };
    }
    /// <summary>"" when candidates may enter now, else the message for them.</summary>
    private static string SessionBlock(List<CbtSessionDto> list)
    {
        var today = list.Where(s => s.ExamDate == TodayIst).ToList();
        if (today.Count == 0) return "";
        var now = NowIst.TimeOfDay;
        if (today.Any(s => s.StartTime <= now && now < s.EndTime)) return "";
        var next = today.FirstOrDefault(s => s.StartTime > now);
        return next is not null ? $"No exam session is running now. The next session ({next.Name}) starts at {DateTime.Today.Add(next.StartTime):h:mm tt}."
                                : "Today's exam sessions have ended. Please contact the invigilator.";
    }
    /// <summary>Minutes a candidate starting now may use: the exam time, but never past the end of the running session.</summary>
    private static int CapToSession(List<CbtSessionDto> list, int minutes)
    {
        var now = NowIst; var t = now.TimeOfDay; var day = DateOnly.FromDateTime(now);
        var s = list.FirstOrDefault(x => x.ExamDate == day && x.StartTime <= t && t < x.EndTime);
        return s is null ? minutes : Math.Max(1, Math.Min(minutes, (int)Math.Floor((s.EndTime - t).TotalMinutes)));
    }

    public async Task<object> SaveSessionAsync(int? id, CbtSessionEdit b, HrCaller who)
    {
        Manage(who);
        var name = Clean(b.Name, 60) ?? "Session";
        if (b.ExamDate is null) throw Invalid("examDate", "Choose the date");
        if (b.ExamDate < TodayIst) throw Invalid("examDate", "The date is in the past");
        if (!TimeSpan.TryParse(b.StartTime, out var st) || !TimeSpan.TryParse(b.EndTime, out var en)) throw Invalid("startTime", "Enter the start and end times, e.g. 09:30 and 11:00");
        if (en <= st) throw Invalid("endTime", "The end time must be after the start time");
        await using var c = await _db.OpenAsync();
        var clash = await c.ExecuteScalarAsync<string?>(@"SELECT TOP 1 Name FROM hr.CbtSession WHERE FacilityId = @f AND ExamDate = @d AND SessionId <> ISNULL(@id, 0)
              AND StartTime < @en AND EndTime > @st", new { f = who.FacilityId, d = b.ExamDate.Value.ToDateTime(TimeOnly.MinValue), id, st, en });
        if (clash is not null) throw Invalid("startTime", $"It overlaps the session \"{clash}\"");
        var p = new { f = who.FacilityId, name, d = b.ExamDate.Value.ToDateTime(TimeOnly.MinValue), st, en, u = who.Username, id };
        if (id is null) await c.ExecuteAsync("INSERT hr.CbtSession (FacilityId, Name, ExamDate, StartTime, EndTime, CreatedBy) VALUES (@f, @name, @d, @st, @en, @u)", p);
        else await c.ExecuteAsync("UPDATE hr.CbtSession SET Name = @name, ExamDate = @d, StartTime = @st, EndTime = @en WHERE SessionId = @id AND FacilityId = @f", p);
        return await LinksAsync(who);
    }
    public async Task<object> DeleteSessionAsync(int id, HrCaller who)
    {
        Manage(who);
        await using var c = await _db.OpenAsync();
        await c.ExecuteAsync("DELETE hr.CbtSession WHERE SessionId = @id AND FacilityId = @f", new { id, f = who.FacilityId });
        return await LinksAsync(who);
    }
}
