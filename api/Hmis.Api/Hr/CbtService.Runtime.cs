using System.Text.Json;
using Dapper;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Hr;

/// <summary>
/// CBT, the candidate's side (exam.html, no sign-in). The personal token is the only credential; nothing sent to the
/// browser contains the answers, and the candidate is never told the marks or the result.
///   GET  info      the instructions screen          POST start   the paper (a resumed attempt keeps its paper and time)
///   POST save      autosave every few seconds         POST part2   moves on to Part 2 (+ the Part 2 time, once)
///   POST submit    grades and closes (late → not cleared)
///   Exam day:      GET open (is this link on?) · POST checkin (application number → confirm → a token for this exam)
/// </summary>
public sealed partial class CbtService
{
    public const int MissLimit = 25;          // unknown application numbers from one internet address in 15 minutes pause it
    public const int MissWindowMinutes = 15;
    private static readonly string[] AnswerValues = { "A", "B", "C", "D", "0", "1", "2", "3", "4", "5" };

    private sealed class Inv
    {
        public int Id { get; set; }
        public int ApplicationId { get; set; }
        public int ExamId { get; set; }
        public DateTime ExpiresAt { get; set; }
        public string Status { get; set; } = "";
        public string Source { get; set; } = "";
    }
    private static async Task<Inv> InviteOfAsync(SqlConnection c, SqlTransaction? tx, string? token, bool allowReplaced = false, bool allowExpired = false)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 100) throw Invalid("t", "The exam link is not complete.");
        var inv = await c.QuerySingleOrDefaultAsync<Inv>("SELECT InvitationId AS Id, ApplicationId, ExamId, ExpiresAt, Status, Source FROM hr.CbtInvitation WHERE TokenHash = @h",
            new { h = Hash(token.Trim()) }, tx) ?? throw new NotFound("This exam link is not valid. Please use the latest link sent by HR.");
        if (inv.Status == "REVOKED") throw new Forbidden("This exam link has been withdrawn. Please contact HR.");
        if (inv.Status == "REPLACED" && !allowReplaced) throw new Forbidden("This exam link has been replaced. Please use the latest link sent by HR.");
        if (inv.ExpiresAt < DateTime.UtcNow && !allowExpired) throw new Forbidden("This exam link has expired. Please ask HR for a new one.");
        return inv;
    }

    private static async Task<List<CbtAttemptDto>> LiveAttemptsAsync(SqlConnection c, SqlTransaction? tx, int appId, int examId) =>
        (await c.QueryAsync<CbtAttemptDto>(AttemptSql + " WHERE t.ApplicationId = @appId AND t.ExamId = @examId AND t.Status <> 'VOIDED'", new { appId, examId }, tx)).ToList();

    /// <summary>The instructions screen.</summary>
    public async Task<object> InfoAsync(string? token)
    {
        await using var c = await _db.OpenAsync();
        var inv = await InviteOfAsync(c, null, token);
        await FinalizeExpiredAsync(c, null, inv.ApplicationId);
        var d = await DefAsync(c, null, inv.ExamId);
        if (d is null || !d.Value.Row.IsActive) throw new Forbidden("This examination is not available. Please contact HR.");
        var a = await AppAsync(c, null, inv.ApplicationId) ?? throw new NotFound("The application was not found.");
        var live = await LiveAttemptsAsync(c, null, inv.ApplicationId, inv.ExamId);
        var e = d.Value.Row;
        var status = live.Any(x => x.Status is "IN_PROGRESS" or "SUBMITTING") ? "STARTED"
                   : inv.Status == "COMPLETED" || live.Any(x => x.Result == "CLEARED") || live.Count(x => x.Status == "COMPLETED") >= e.MaxAttempts ? "COMPLETED" : "ISSUED";
        return new
        {
            candidate = a.Name, appNo = a.AppNo, post = a.Designation, department = a.Department, status,
            exam = new { name = e.Name, description = e.Description, instructions = e.Instructions, duration = e.DurationMinutes, passing = e.PassingPct, attempts = e.MaxAttempts,
                negativeMarking = e.NegativeMarking, negativeFactor = e.NegativeFactor, hasPart2 = CbtPaper.HasPart2(d.Value.Def), part2Minutes = e.Part2Minutes,
                questionCount = PaperSize(d.Value.Def, a.Keys) }
        };
    }

    /// <summary>Starts (or resumes) the attempt and returns the paper without the answers.</summary>
    public async Task<object> StartAsync(string? token)
    {
        await using var c = await _db.OpenAsync();
        var inv = await InviteOfAsync(c, null, token);
        await FinalizeExpiredAsync(c, null, inv.ApplicationId);
        var d = await DefAsync(c, null, inv.ExamId);
        if (d is null || !d.Value.Row.IsActive) throw new Forbidden("This examination is not available. Please contact HR.");
        var (e, def) = d.Value;
        if (!Ready(def)) throw new Forbidden("No questions are set for this examination yet. Please contact HR.");
        var a = await AppAsync(c, null, inv.ApplicationId) ?? throw new NotFound("The application was not found.");

        async Task<OpenAttempt?> OpenOne() => await c.QuerySingleOrDefaultAsync<OpenAttempt>(@"SELECT AttemptId AS Id, ApplicationId, ExamId, StartedAt, DurationMinutes, Served, SavedAnswers, Status, CurrentPart
              FROM hr.CbtAttempt WHERE ApplicationId = @app AND ExamId = @ex AND Status IN ('IN_PROGRESS', 'SUBMITTING')", new { app = a.ApplicationId, ex = e.Id });
        var open = await OpenOne();
        if (open is null)
        {
            var live = await LiveAttemptsAsync(c, null, a.ApplicationId, e.Id);
            if (inv.Status == "COMPLETED" || live.Any(x => x.Result == "CLEARED")) throw new Forbidden("This examination is already completed. Please contact HR if you need another attempt.");
            if (live.Count(x => x.Status == "COMPLETED") >= e.MaxAttempts) throw new Forbidden("All the allowed attempts are used. Please contact HR if you need another attempt.");
            List<CbtPaper.Served> served;
            try { served = CbtPaper.Build(def, def.Blueprint.Any(b => b.Subject) ? a.Keys : new()); }
            catch (InvalidOperationException ex) { throw new Forbidden(ex.Message); }
            var minutes = CapToSession(await SessionsOfAsync(c, a.FacilityId, TodayIst), e.DurationMinutes);
            try
            {
                await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
                var no = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.CbtAttempt WHERE ApplicationId = @app AND ExamId = @ex", new { app = a.ApplicationId, ex = e.Id }, tx) + 1;
                var id = await c.ExecuteScalarAsync<int>(@"INSERT hr.CbtAttempt (ApplicationId, ExamId, AttemptNo, StartedAt, DurationMinutes, TotalQuestions, PassingPct, Status, Served)
                    OUTPUT INSERTED.AttemptId VALUES (@app, @ex, @no, SYSUTCDATETIME(), @minutes, @n, @pass, 'IN_PROGRESS', @served)",
                    new { app = a.ApplicationId, ex = e.Id, no, minutes, n = served.Count, pass = e.PassingPct, served = JsonSerializer.Serialize(served, CbtPaper.Json) }, tx);
                // exposure counters: the least-shown questions are served first next time
                var ids = served.Select(s => s.Id).ToList();
                if (ids.Count > 0) await c.ExecuteAsync("UPDATE hr.CbtQuestion SET ShownCount = ShownCount + 1 WHERE QuestionId IN @ids", new { ids }, tx);
                await c.ExecuteAsync("UPDATE hr.CbtInvitation SET Status = 'STARTED', AttemptId = @id WHERE InvitationId = @inv", new { id, inv = inv.Id }, tx);
                await tx.CommitAsync();
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627) { /* another tab started it first: resume that one */ }
            open = await OpenOne() ?? throw new InvalidOperationException("The exam could not be started. Please try again.");
        }
        else await c.ExecuteAsync("UPDATE hr.CbtInvitation SET Status = 'STARTED', AttemptId = @id WHERE InvitationId = @inv AND Status = 'ISSUED'", new { id = open.Id, inv = inv.Id });
        var paper = ServedOf(open.Served);
        var full = await DefAsync(c, null, e.Id, all: true);
        return new
        {
            attemptId = open.Id, startedAt = DateTime.SpecifyKind(open.StartedAt, DateTimeKind.Utc), serverNow = DateTime.UtcNow, duration = open.DurationMinutes, stage = (int)open.CurrentPart,
            candidate = a.Name, appNo = a.AppNo,
            exam = new { name = e.Name, negativeMarking = e.NegativeMarking, hasPart2 = CbtPaper.HasPart2(def), part2Minutes = e.Part2Minutes, questions = CbtPaper.ForBrowser(full!.Value.Def, paper) },
            answers = AnswersOf(open.SavedAnswers)
        };
    }

    private static Dictionary<string, string> CleanAnswers(Dictionary<string, string?>? answers)
    {
        var outp = new Dictionary<string, string>();
        foreach (var (k, v) in (answers ?? new()).Take(2000))
        {
            var val = (v ?? "").Trim().ToUpperInvariant();
            if (k.Length <= 12 && int.TryParse(k, out _) && AnswerValues.Contains(val)) outp[k] = val;
        }
        return outp;
    }
    private static async Task<OpenAttempt> MineAsync(SqlConnection c, SqlTransaction? tx, Inv inv, int? attemptId)
    {
        var a = await c.QuerySingleOrDefaultAsync<OpenAttempt>(@"SELECT AttemptId AS Id, ApplicationId, ExamId, StartedAt, DurationMinutes, Served, SavedAnswers, Status, CurrentPart
              FROM hr.CbtAttempt WHERE AttemptId = @id", new { id = attemptId ?? 0 }, tx) ?? throw new NotFound("The attempt was not found.");
        if (a.ApplicationId != inv.ApplicationId || a.ExamId != inv.ExamId) throw new Forbidden("This attempt is not yours.");
        return a;
    }

    /// <summary>Autosave (every few seconds after an answer changes). A closed attempt is left alone.</summary>
    public async Task<object> SaveAsync(string? token, CbtSaveInput b)
    {
        await using var c = await _db.OpenAsync();
        var inv = await InviteOfAsync(c, null, token, allowReplaced: true, allowExpired: true);
        var a = await MineAsync(c, null, inv, b.AttemptId);
        if (a.Status != "IN_PROGRESS") return new { closed = true };
        var mine = ServedOf(a.Served).Select(s => s.Id.ToString()).ToHashSet();
        var ans = CleanAnswers(b.Answers).Where(x => mine.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Value);
        await c.ExecuteAsync("UPDATE hr.CbtAttempt SET SavedAnswers = @ans, FocusLost = CASE WHEN @focus IS NULL THEN FocusLost ELSE @focus END, UpdatedAt = SYSUTCDATETIME() WHERE AttemptId = @id AND Status = 'IN_PROGRESS'",
            new { ans = JsonSerializer.Serialize(ans), focus = b.FocusLost is >= 0 ? Math.Min(999, b.FocusLost.Value) : (int?)null, id = a.Id });
        return new { savedAt = DateTime.UtcNow, count = ans.Count };
    }

    /// <summary>From Part 1 to Part 2 (no way back); the Part 2 time is added once, never past the running session.</summary>
    public async Task<object> Part2Async(string? token, CbtSaveInput b)
    {
        await SaveAsync(token, b);
        await using var c = await _db.OpenAsync();
        var inv = await InviteOfAsync(c, null, token, allowReplaced: true, allowExpired: true);
        var a = await MineAsync(c, null, inv, b.AttemptId);
        if (a.Status != "IN_PROGRESS" || a.CurrentPart == 2) return new { stage = 2, addedMinutes = 0, duration = a.DurationMinutes };
        var p2 = await c.ExecuteScalarAsync<int>("SELECT Part2Minutes FROM hr.CbtExam WHERE ExamId = @e", new { e = a.ExamId });
        var used = (int)Math.Ceiling((DateTime.UtcNow - a.StartedAt).TotalMinutes);
        var want = a.DurationMinutes + p2;
        var fac = await c.ExecuteScalarAsync<int>("SELECT FacilityId FROM hr.Application WHERE ApplicationId = @id", new { id = a.ApplicationId });
        var capped = Math.Max(a.DurationMinutes, used + CapToSession(await SessionsOfAsync(c, fac, TodayIst), want - used));
        var n = await c.ExecuteAsync("UPDATE hr.CbtAttempt SET CurrentPart = 2, DurationMinutes = @d WHERE AttemptId = @id AND Status = 'IN_PROGRESS' AND CurrentPart <> 2", new { d = capped, id = a.Id });
        return new { stage = 2, addedMinutes = n > 0 ? capped - a.DurationMinutes : 0, duration = n > 0 ? capped : a.DurationMinutes };
    }

    /// <summary>Grades and closes the attempt. The candidate sees only a thank-you, never marks or the result.</summary>
    public async Task<object> SubmitAsync(string? token, CbtSaveInput b)
    {
        await using var c = await _db.OpenAsync();
        var inv = await InviteOfAsync(c, null, token, allowReplaced: true, allowExpired: true);
        var a = await MineAsync(c, null, inv, b.AttemptId);
        // claim the attempt exactly once
        if (await c.ExecuteAsync("UPDATE hr.CbtAttempt SET Status = 'SUBMITTING' WHERE AttemptId = @id AND Status = 'IN_PROGRESS'", new { id = a.Id }) == 0)
        {
            var st = await c.ExecuteScalarAsync<string>("SELECT Status FROM hr.CbtAttempt WHERE AttemptId = @id", new { id = a.Id });
            if (st == "COMPLETED") return new { submitted = true };
            if (st == "VOIDED") throw new Forbidden("This attempt was cancelled by HR.");
            throw new Forbidden("Your answers are already being submitted. Please wait a moment.");
        }
        try
        {
            var d = await DefAsync(c, null, a.ExamId, all: true) ?? throw new InvalidOperationException("The examination is not available.");
            var merged = AnswersOf(a.SavedAnswers);
            foreach (var (k, v) in CleanAnswers(b.Answers)) merged[k] = v;    // the browser's final answers win; the autosave fills gaps
            var late = DateTime.UtcNow > a.StartedAt.AddMinutes(a.DurationMinutes).AddMilliseconds(SubmitGraceMs);
            var passing = await c.ExecuteScalarAsync<decimal>("SELECT PassingPct FROM hr.CbtAttempt WHERE AttemptId = @id", new { id = a.Id });
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
            await CompleteAsync(c, tx, a.Id, d.Def, passing, ServedOf(a.Served), merged, late, late ? "Submitted after the allowed time" : null);
            await c.ExecuteAsync("UPDATE hr.CbtAttempt SET FocusLost = CASE WHEN @focus IS NULL THEN FocusLost ELSE @focus END WHERE AttemptId = @id",
                new { focus = b.FocusLost is >= 0 ? Math.Min(999, b.FocusLost.Value) : (int?)null, id = a.Id }, tx);
            await tx.CommitAsync();
            return new { submitted = true, late };
        }
        catch
        {
            // let the candidate try again instead of leaving the attempt stuck
            await c.ExecuteAsync("UPDATE hr.CbtAttempt SET Status = 'IN_PROGRESS' WHERE AttemptId = @id AND Status = 'SUBMITTING'", new { id = a.Id });
            throw;
        }
    }

    // ================================================================== exam day: the open links
    private sealed class OpenExam { public int Id { get; set; } public int FacilityId { get; set; } public string Name { get; set; } = ""; public bool LinkOpen { get; set; } public bool IsActive { get; set; } }

    /// <summary>Is this link on? (the exam's own link with ?exam=CODE, or the common link without it)</summary>
    public async Task<object> OpenInfoAsync(string? exam)
    {
        await using var c = await _db.OpenAsync();
        if (string.IsNullOrWhiteSpace(exam))
        {
            var on = await c.ExecuteScalarAsync<string>("SELECT Value FROM hr.CbtSetting WHERE Name = 'COMMON_LINK'") == "1";
            var block = on ? SessionBlock(await SessionsOfAsync(c, null, TodayIst)) : "";
            return new { open = on && block == "", examName = "", reason = on ? block : "This exam link is switched off. Please ask the invigilator." };
        }
        var e = await c.QuerySingleOrDefaultAsync<OpenExam>("SELECT ExamId AS Id, FacilityId, Name, LinkOpen, IsActive FROM hr.CbtExam WHERE Code = @code", new { code = exam.Trim().ToUpperInvariant() });
        if (e is null || !e.IsActive) return new { open = false, examName = "", reason = "This exam was not found. Please ask the invigilator." };
        var b2 = e.LinkOpen ? SessionBlock(await SessionsOfAsync(c, e.FacilityId, TodayIst)) : "";
        return new { open = e.LinkOpen && b2 == "", examName = e.Name, reason = e.LinkOpen ? b2 : $"The link for {e.Name} is switched off. Please ask the invigilator." };
    }

    private static string Mask(string m) => m.Length >= 7 ? m[..2] + new string('X', m.Length - 5) + m[^3..] : m;

    /// <summary>The candidate types the application number: first the details to confirm (confirm = false), then a token for the exam.</summary>
    public async Task<object> CheckInAsync(CbtCheckIn b, string ip)
    {
        var typed = (b.AppNo ?? "").Trim().ToUpperInvariant();
        await using var c = await _db.OpenAsync();
        var misses = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.CbtLoginMiss WHERE Ip = @ip AND Cleared = 0 AND At > DATEADD(minute, -@w, SYSUTCDATETIME())", new { ip, w = MissWindowMinutes });
        if (misses >= MissLimit) throw new Forbidden("Too many wrong application numbers from this computer. Please ask the invigilator to unlock it.");
        var code = (b.Exam ?? "").Trim().ToUpperInvariant();
        OpenExam? fixedExam = null;
        if (code.Length > 0)
        {
            fixedExam = await c.QuerySingleOrDefaultAsync<OpenExam>("SELECT ExamId AS Id, FacilityId, Name, LinkOpen, IsActive FROM hr.CbtExam WHERE Code = @code", new { code });
            if (fixedExam is null || !fixedExam.IsActive || !fixedExam.LinkOpen) throw new Forbidden("This examination is not open now. Please ask the invigilator.");
        }
        else if (await c.ExecuteScalarAsync<string>("SELECT Value FROM hr.CbtSetting WHERE Name = 'COMMON_LINK'") != "1") throw new Forbidden("This examination is not open now. Please ask the invigilator.");
        if (typed.Length is 0 or > 60) throw Invalid("appNo", "Enter your application number.");
        // the number as printed (APP/2026-27/0007), or just its last part (7) when it is unique
        var appId = await c.ExecuteScalarAsync<int?>("SELECT ApplicationId FROM hr.Application WHERE AppNo = @typed", new { typed });
        if (appId is null && int.TryParse(typed.Split('/', '-').Last(), out var tail) && tail > 0)
        {
            var hits = (await c.QueryAsync<int>("SELECT ApplicationId FROM hr.Application WHERE AppNo LIKE '%/' + @t", new { t = tail.ToString("D4") })).ToList();
            if (hits.Count == 1) appId = hits[0];
        }
        AppCtx? a = appId is null ? null : await AppAsync(c, null, appId.Value);
        if (a is null || (fixedExam is not null && a.FacilityId != fixedExam.FacilityId))
        {
            await c.ExecuteAsync("INSERT hr.CbtLoginMiss (Ip, TypedNo, ExamCode) VALUES (@ip, @typed, @code)", new { ip, typed, code = code.Length > 0 ? code : null });
            throw new NotFound($"The application number \"{typed}\" was not found. Please check it and try again.");
        }
        var block = SessionBlock(await SessionsOfAsync(c, a.FacilityId, TodayIst));
        if (block.Length > 0) throw new Forbidden(block);
        int examId;
        if (fixedExam is not null) examId = fixedExam.Id;
        else
        {
            var m = await MappingForAsync(c, null, a);
            if (m is null || !m.CbtRequired) throw new Forbidden($"No computer based test is set for your post ({a.Designation}, {a.Department}). Please contact the invigilator.");
            examId = m.ExamId;
        }
        var d = await DefAsync(c, null, examId);
        if (d is null || !Ready(d.Value.Def)) throw new Forbidden("The examination for your post is not ready yet. Please contact the invigilator.");
        foreach (var s in d.Value.Def.Blueprint.Where(x => x.Subject))
            if (CbtPaper.SubjectPool(d.Value.Def, s, a.Keys).Count == 0)
                throw new Forbidden($"No subject-specific questions are set for your department ({a.Department}). Please contact the invigilator.");
        await FinalizeExpiredAsync(c, null, a.ApplicationId);
        var live = await LiveAttemptsAsync(c, null, a.ApplicationId, examId);
        var resume = live.Any(x => x.Status is "IN_PROGRESS" or "SUBMITTING");
        if (!resume)
        {
            if (live.Any(x => x.Result == "CLEARED")) throw new Forbidden("You have already cleared this examination. Please contact the invigilator.");
            if (live.Count(x => x.Status == "COMPLETED") >= d.Value.Row.MaxAttempts) throw new Forbidden("You have already completed this examination. Please contact the invigilator.");
        }
        if (b.Confirm != true)
            return new { preview = true, candidate = a.Name, appNo = a.AppNo, mobile = Mask(a.Mobile), post = a.Designation, department = a.Department, exam = d.Value.Row.Name, resume };
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var (token, _) = await IssueAsync(c, tx, a.ApplicationId, examId, 12, "OPEN_LINK", "exam-desk");
        // the call letter: the candidate has arrived
        await c.ExecuteAsync("UPDATE hr.CbtCall SET Status = 'ARRIVED', ArrivedAt = SYSUTCDATETIME(), MarkedBy = 'exam-desk', MarkedAt = SYSUTCDATETIME() WHERE ApplicationId = @id AND Status = 'CALLED'",
            new { id = a.ApplicationId }, tx);
        await tx.CommitAsync();
        return new { preview = false, token, candidate = a.Name, resume };
    }
}
