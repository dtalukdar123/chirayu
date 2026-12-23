using Dapper;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Hr;

/// <summary>
/// CBT results (hr.cbt.view): ranks, section scores, a plain-language interview brief, answer sheets and question analysis;
/// the psychometric review (hr.cbt.psych). Candidates never see any of this. The psychometric profile is a descriptive
/// screening aid, never a diagnosis and not a selection decision on its own.
/// </summary>
public sealed partial class CbtService
{
    public const decimal WeakPct = 40, StrongPct = 70;
    public static readonly string[] PsyOutcomes = { "No concerns", "Discuss in interview", "Further assessment advised" };

    private sealed class ResRow
    {
        public int AttemptId { get; set; }
        public int ApplicationId { get; set; }
        public string AppNo { get; set; } = "";
        public string Name { get; set; } = "";
        public string Mobile { get; set; } = "";
        public string Post { get; set; } = "";
        public string Department { get; set; } = "";
        public string? PositionType { get; set; }
        public decimal? ExperienceYears { get; set; }
        public string Stage { get; set; } = "";
        public int ExamId { get; set; }
        public string ExamName { get; set; } = "";
        public DateTime StartedAt { get; set; }
        public DateTime? EndedAt { get; set; }
        public int DurationMinutes { get; set; }
        public int TotalQuestions { get; set; }
        public int Attempted { get; set; }
        public int Correct { get; set; }
        public int Wrong { get; set; }
        public decimal Score { get; set; }
        public decimal MaxScore { get; set; }
        public decimal Percentage { get; set; }
        public decimal PassingPct { get; set; }
        public string? Result { get; set; }
        public int FocusLost { get; set; }
        public string? Served { get; set; }
        public string? Psych { get; set; }
        public string? Remarks { get; set; }
        public int Attempts { get; set; }
        public string? PsyStatus { get; set; }
        public string? PsyOutcome { get; set; }
        public string? PsyRemarks { get; set; }
        public string? PsyByName { get; set; }
        public DateTime? PsyAt { get; set; }
    }
    private const string ResSql = @"SELECT t.AttemptId, t.ApplicationId, a.AppNo, cd.Name, cd.Mobile, o.Title AS Post, d.Name AS Department, sc.Name AS PositionType, cd.ExperienceYears, a.Stage,
            t.ExamId, e.Name AS ExamName, t.StartedAt, t.EndedAt, t.DurationMinutes, t.TotalQuestions, t.Attempted, t.Correct, t.Wrong, t.Score, t.MaxScore, t.Percentage, t.PassingPct,
            t.Result, t.FocusLost, t.Served, t.Psych, t.Remarks, t.PsyStatus, t.PsyOutcome, t.PsyRemarks, t.PsyByName, t.PsyAt,
            (SELECT COUNT(*) FROM hr.CbtAttempt x WHERE x.ApplicationId = t.ApplicationId AND x.ExamId = t.ExamId AND x.Status <> 'VOIDED') AS Attempts
          FROM hr.CbtAttempt t JOIN hr.Application a ON a.ApplicationId = t.ApplicationId JOIN hr.Candidate cd ON cd.CandidateId = a.CandidateId
          JOIN hr.Opening o ON o.OpeningId = a.OpeningId JOIN core.Department d ON d.DepartmentId = o.DepartmentId JOIN hr.CbtExam e ON e.ExamId = t.ExamId
          LEFT JOIN core.LookupValue sc ON sc.TypeCode = 'STAFF_CAT' AND sc.Code = o.StaffCategoryCode";

    /// <summary>The latest completed attempt of each candidate and exam, within the dates (India time) of the attempt's end.</summary>
    private static async Task<List<ResRow>> LatestAsync(SqlConnection c, int fac, int? examId, DateOnly? from, DateOnly? to, bool psychOnly = false)
    {
        var rows = (await c.QueryAsync<ResRow>(ResSql + @" WHERE a.FacilityId = @fac AND t.Status = 'COMPLETED' AND (@examId IS NULL OR t.ExamId = @examId)
               AND (@from IS NULL OR t.EndedAt >= @from) AND (@to IS NULL OR t.EndedAt < @to)" + (psychOnly ? " AND t.Psych IS NOT NULL" : ""),
            new { fac, examId, from = from?.ToDateTime(TimeOnly.MinValue).AddMinutes(-330), to = to?.ToDateTime(TimeOnly.MinValue).AddDays(1).AddMinutes(-330) })).ToList();
        return rows.GroupBy(r => (r.ApplicationId, r.ExamId)).Select(g => g.OrderByDescending(r => r.EndedAt).First()).ToList();
    }

    public async Task<object> ResultsAsync(int? examId, DateOnly? from, DateOnly? to, HrCaller who)
    {
        View(who);
        await using var c = await _db.OpenAsync();
        await FinalizeExpiredAsync(c, null, null);
        var latest = await LatestAsync(c, who.FacilityId, examId, from, to);
        var defs = new Dictionary<int, CbtPaper.ExamDef>();
        foreach (var id in latest.Select(r => r.ExamId).Distinct()) if (await DefAsync(c, null, id, all: true) is { } d) defs[id] = d.Def;
        var ids = latest.Select(r => r.AttemptId).ToList();
        var answers = ids.Count == 0 ? new List<AnsRow>()
            : (await c.QueryAsync<AnsRow>("SELECT AttemptId, QuestionId, Selected, IsCorrect, Marks FROM hr.CbtAnswer WHERE AttemptId IN @ids", new { ids })).ToList();
        var ansBy = answers.GroupBy(x => x.AttemptId).ToDictionary(g => g.Key, g => g.ToDictionary(x => x.QuestionId));
        var qstat = new Dictionary<int, QStat>(); var secAgg = new Dictionary<string, (decimal Sum, int N)>();
        var cands = new List<Dictionary<string, object?>>();
        foreach (var r in latest)
        {
            var def = defs.GetValueOrDefault(r.ExamId);
            var by = def is null ? new Dictionary<int, CbtPaper.Q>() : CbtPaper.ById(def);
            var unscored = new HashSet<string>();
            foreach (var b in def?.Blueprint.Where(b => !b.Scored) ?? Enumerable.Empty<CbtPaper.Section>())
                foreach (var cat in b.Subject ? b.Subjects : new List<string> { b.Category }) unscored.Add(b.Source + "|" + CbtPaper.Norm(cat));
            var mine = ansBy.GetValueOrDefault(r.AttemptId) ?? new();
            var secs = new List<Sec>();
            foreach (var s in ServedOf(r.Served))
            {
                if (!by.TryGetValue(s.Id, out var q) || q.Type == "SCALE") continue;
                var scored = !unscored.Contains((q.Common ? "common" : "exam") + "|" + CbtPaper.Norm(q.Category));
                var cat = string.IsNullOrWhiteSpace(q.Category) ? "General" : q.Category;
                var sec = secs.FirstOrDefault(x => x.Category == cat);
                if (sec is null) secs.Add(sec = new Sec { Category = cat, Scored = scored });
                var mk = q.Marks > 0 ? q.Marks : 1;
                sec.Total++;
                var has = mine.TryGetValue(q.Id, out var an) && !string.IsNullOrEmpty(an!.Selected);
                if (!scored) { if (!has) sec.Skipped++; continue; }
                sec.Max += mk;
                if (!has) sec.Skipped++;
                else if (an!.IsCorrect == true) { sec.Correct++; sec.Marks += an.Marks; }
                else { sec.Wrong++; sec.Marks += an!.Marks; }
                if (!qstat.TryGetValue(q.Id, out var qs)) qstat[q.Id] = qs = new QStat { Id = q.Id, Exam = r.ExamName, Category = cat, Text = q.Text.Length > 160 ? q.Text[..160] + "…" : q.Text, Correct = q.Correct, Designated = q.Difficulty };
                qs.Served++;
                if (has) { qs.Answered++; if (an!.IsCorrect == true) qs.Right++; if (qs.Picks.ContainsKey(an.Selected)) qs.Picks[an.Selected]++; }
            }
            foreach (var s in secs)
            {
                s.Pct = s.Max > 0 ? Math.Round(Math.Max(0, s.Marks / s.Max * 100), 1) : null;
                if (s.Scored && s.Pct is { } p) { var k = r.ExamId + "|" + s.Category; var g = secAgg.GetValueOrDefault(k); secAgg[k] = (g.Sum + p, g.N + 1); }
            }
            var prof = CbtPaper.ProfileOf(r.Psych);
            var mins = r.EndedAt is { } en ? Math.Round((decimal)(en - r.StartedAt).TotalMinutes, 1) : (decimal?)null;
            cands.Add(new()
            {
                ["attemptId"] = r.AttemptId, ["applicationId"] = r.ApplicationId, ["appNo"] = r.AppNo, ["name"] = r.Name, ["mobile"] = r.Mobile, ["post"] = r.Post, ["department"] = r.Department,
                ["positionType"] = r.PositionType, ["experience"] = r.ExperienceYears, ["stage"] = r.Stage, ["examId"] = r.ExamId, ["exam"] = r.ExamName,
                ["percentage"] = r.Percentage, ["score"] = r.Score, ["maxScore"] = r.MaxScore, ["attempted"] = r.Attempted, ["correct"] = r.Correct, ["wrong"] = r.Wrong, ["total"] = r.TotalQuestions,
                ["result"] = r.Result, ["passing"] = r.PassingPct, ["minutes"] = mins, ["duration"] = r.DurationMinutes, ["focusLost"] = r.FocusLost, ["attempts"] = r.Attempts,
                ["date"] = DateOnly.FromDateTime(r.StartedAt.AddMinutes(330)), ["remarks"] = r.Remarks, ["sections"] = secs,
                ["psych"] = prof is null ? null : new { band = prof.Band, index = prof.Index, resilience = prof.Resilience, concern = prof.Concern, flagged = prof.Flagged }
            });
        }
        // ranks within each exam, and the brief
        foreach (var g in cands.GroupBy(x => (int)x["examId"]!))
        {
            var list = g.OrderByDescending(x => (decimal)x["percentage"]!).ThenByDescending(x => (decimal)x["score"]!).ThenBy(x => (decimal?)x["minutes"] ?? 1_000_000).ToList();
            int rank = 0; decimal? prev = null;
            for (var i = 0; i < list.Count; i++)
            {
                var pc = (decimal)list[i]["percentage"]!;
                if (prev != pc) rank = i + 1;
                prev = pc; list[i]["rank"] = rank; list[i]["of"] = list.Count;
                list[i]["brief"] = Brief(list[i], secAgg);
            }
        }
        var questions = qstat.Values.Select(q =>
        {
            decimal? pc = q.Answered > 0 ? Math.Round((decimal)q.Right / q.Answered * 100, 1) : null;
            var (topWrong, topN) = q.Picks.Where(p => p.Key != q.Correct).OrderByDescending(p => p.Value).Select(p => (p.Key, p.Value)).FirstOrDefault();
            var flags = new List<string>();
            if (q.Answered >= 10 && pc < 20) flags.Add("Very hard");
            if (q.Answered >= 10 && pc >= 95) flags.Add("Very easy");
            if (q.Answered >= 10 && topN > q.Right && (decimal)topN / q.Answered > 0.5m) flags.Add($"Check the answer key ({topWrong} chosen more than {q.Correct})");
            if (q.Served >= 10 && (decimal)(q.Served - q.Answered) / q.Served > 0.4m) flags.Add("Often skipped");
            return new { id = q.Id, exam = q.Exam, category = q.Category, text = q.Text, correct = q.Correct, served = q.Served, answered = q.Answered, skipped = q.Served - q.Answered,
                pctCorrect = pc, picks = q.Picks, level = pc is null ? "" : pc >= 80 ? "Easy" : pc >= 40 ? "Medium" : "Hard", designated = q.Designated, flags };
        }).OrderBy(q => q.pctCorrect ?? 101).ToList();
        var exams = cands.GroupBy(x => (int)x["examId"]!).Select(g => new
        {
            id = g.Key, name = (string)g.First()["exam"]!, candidates = g.Count(), cleared = g.Count(x => (string?)x["result"] == "CLEARED"),
            average = Math.Round(g.Average(x => (decimal)x["percentage"]!), 1), passing = (decimal)g.First()["passing"]!
        });
        return new
        {
            exams, candidates = cands.OrderBy(x => (string)x["exam"]!).ThenBy(x => (int)x["rank"]!), questions,
            sections = secAgg.Select(x => new { examId = int.Parse(x.Key.Split('|')[0]), category = x.Key[(x.Key.IndexOf('|') + 1)..], average = Math.Round(x.Value.Sum / x.Value.N, 1), n = x.Value.N })
        };
    }
    private sealed class AnsRow { public int AttemptId { get; set; } public int QuestionId { get; set; } public string Selected { get; set; } = ""; public bool? IsCorrect { get; set; } public decimal Marks { get; set; } }
    public sealed class Sec
    {
        public string Category { get; set; } = "";
        public bool Scored { get; set; }
        public int Total { get; set; }
        public int Correct { get; set; }
        public int Wrong { get; set; }
        public int Skipped { get; set; }
        public decimal Marks { get; set; }
        public decimal Max { get; set; }
        public decimal? Pct { get; set; }
    }
    private sealed class QStat
    {
        public int Id { get; set; }
        public string Exam { get; set; } = "";
        public string Category { get; set; } = "";
        public string Text { get; set; } = "";
        public string? Correct { get; set; }
        public string Designated { get; set; } = "";
        public int Served { get; set; }
        public int Answered { get; set; }
        public int Right { get; set; }
        public Dictionary<string, int> Picks { get; set; } = new() { ["A"] = 0, ["B"] = 0, ["C"] = 0, ["D"] = 0 };
    }

    /// <summary>A plain-language brief for the interview panel: descriptive notes, never a selection decision.</summary>
    private static List<string> Brief(Dictionary<string, object?> x, Dictionary<string, (decimal Sum, int N)> agg)
    {
        var notes = new List<string>();
        var secs = ((List<Sec>)x["sections"]!).Where(s => s.Scored && s.Pct is not null && s.Total >= 3).ToList();
        var strong = secs.Where(s => s.Pct >= StrongPct).Select(s => s.Category).ToList();
        var weak = secs.Where(s => s.Pct <= WeakPct).Select(s => s.Category).ToList();
        if (strong.Count > 0) notes.Add("Strong in " + string.Join(", ", strong) + ".");
        if (weak.Count > 0) notes.Add("Weak in " + string.Join(", ", weak) + ": worth probing in the interview.");
        foreach (var s in secs)
            if (agg.TryGetValue(x["examId"] + "|" + s.Category, out var g) && g.N >= 3 && s.Pct < g.Sum / g.N - 20)
                notes.Add($"{s.Category}: well below the average of the candidates ({Math.Round(g.Sum / g.N, 0)}%).");
        var wrong = (int)x["wrong"]!; var att = (int)x["attempted"]!;
        if (att > 0 && (decimal)wrong / att > 0.5m) notes.Add("More than half of the answered questions were wrong: guessing is likely.");
        var total = (int)x["total"]!;
        if (total > 0 && att < total * 0.7) notes.Add($"Answered only {att} of {total} questions.");
        if (x["minutes"] is decimal m && (int)x["duration"]! > 0 && m < (int)x["duration"]! * 0.3m) notes.Add(m < 1 ? $"Finished in under a minute of {x["duration"]}." : $"Finished in {Math.Round(m)} of {x["duration"]} minutes.");
        if ((int)x["focusLost"]! >= 3) notes.Add($"Left the exam window {x["focusLost"]} times.");
        if ((int)x["attempts"]! > 1) notes.Add($"Attempt {x["attempts"]} (earlier attempts were not cleared or were reset).");
        return notes;
    }

    /// <summary>One answer sheet: every question served, the answer given and the right one.</summary>
    public async Task<object> SheetAsync(int attemptId, HrCaller who)
    {
        View(who);
        await using var c = await _db.OpenAsync();
        var r = await c.QuerySingleOrDefaultAsync<ResRow>(ResSql + " WHERE t.AttemptId = @attemptId AND a.FacilityId = @f", new { attemptId, f = who.FacilityId }) ?? throw new NotFound("No such attempt");
        var d = await DefAsync(c, null, r.ExamId, all: true) ?? throw new NotFound("No such exam");
        var by = CbtPaper.ById(d.Def);
        var ans = (await c.QueryAsync<AnsRow>("SELECT AttemptId, QuestionId, Selected, IsCorrect, Marks FROM hr.CbtAnswer WHERE AttemptId = @attemptId", new { attemptId }))
            .ToDictionary(x => x.QuestionId);
        var saved = r.Result is null ? AnswersOf(await c.ExecuteScalarAsync<string?>("SELECT SavedAnswers FROM hr.CbtAttempt WHERE AttemptId = @attemptId", new { attemptId })) : new();
        var n = 0;
        return new
        {
            attempt = new { r.AttemptId, r.AppNo, r.Name, r.Post, r.ExamName, r.StartedAt, r.EndedAt, r.Percentage, r.Score, r.MaxScore, r.Result, r.Correct, r.Wrong, r.Attempted, r.TotalQuestions, r.FocusLost, r.Remarks },
            questions = ServedOf(r.Served).Where(s => by.ContainsKey(s.Id)).Select(s =>
            {
                var q = by[s.Id]; var has = ans.TryGetValue(q.Id, out var an);
                var sel = has ? an!.Selected : saved.GetValueOrDefault(q.Id.ToString());
                return new { no = ++n, id = q.Id, category = q.Category, type = q.Type, text = q.Text, a = q.A, b = q.B, c = q.C, d = q.D, correct = q.Correct, selected = sel,
                    isCorrect = has ? an!.IsCorrect : null, marks = has ? an!.Marks : (decimal?)null, scale = q.ScaleId };
            })
        };
    }

    // ================================================================== psychometric review (hr.cbt.psych)
    private static void Psy(HrCaller who) { if (!who.Can("hr.cbt.psych")) throw new Forbidden("Only psychometric reviewers can see this."); }

    public async Task<object> PsychBoardAsync(int? examId, DateOnly? from, DateOnly? to, HrCaller who)
    {
        Psy(who);
        await using var c = await _db.OpenAsync();
        var rows = await LatestAsync(c, who.FacilityId, examId, from, to, psychOnly: true);
        var list = rows.Select(r =>
        {
            var p = CbtPaper.ProfileOf(r.Psych)!;
            return new
            {
                attemptId = r.AttemptId, applicationId = r.ApplicationId, appNo = r.AppNo, name = r.Name, post = r.Post, department = r.Department, exam = r.ExamName,
                date = DateOnly.FromDateTime(r.StartedAt.AddMinutes(330)), percentage = r.Percentage, result = r.Result,
                band = p.Band, index = p.Index, resilience = p.Resilience, concern = p.Concern, elevated = p.Elevated, flagged = p.Flagged,
                answered = p.Scales.Count, status = r.PsyStatus == "REVIEWED" ? "Reviewed" : "Pending", outcome = r.PsyOutcome, remarks = r.PsyRemarks, reviewedBy = r.PsyByName, reviewedAt = r.PsyAt
            };
        }).OrderBy(x => x.status == "Reviewed").ThenByDescending(x => x.flagged).ThenBy(x => x.index ?? 101).ToList();
        return new
        {
            rows = list, thresholds = new { favourable = CbtPaper.PsyFavourable, attention = CbtPaper.PsyAttention, high = CbtPaper.PsyHigh }, outcomes = PsyOutcomes,
            insights = new
            {
                total = list.Count, pending = list.Count(x => x.status == "Pending"), flagged = list.Count(x => x.flagged),
                bands = list.GroupBy(x => x.band ?? "—").Select(g => new { band = g.Key, count = g.Count() }),
                elevated = list.SelectMany(x => x.elevated).GroupBy(x => x).Select(g => new { name = g.Key, count = g.Count() }).OrderByDescending(x => x.count).Take(10)
            }
        };
    }

    public async Task<object> PsychOneAsync(int attemptId, HrCaller who)
    {
        Psy(who);
        await using var c = await _db.OpenAsync();
        var r = await c.QuerySingleOrDefaultAsync<ResRow>(ResSql + " WHERE t.AttemptId = @attemptId AND a.FacilityId = @f", new { attemptId, f = who.FacilityId }) ?? throw new NotFound("No such attempt");
        var d = await DefAsync(c, null, r.ExamId, all: true) ?? throw new NotFound("No such exam");
        var by = CbtPaper.ById(d.Def);
        var ans = (await c.QueryAsync<(int QuestionId, string Selected)>("SELECT QuestionId, Selected FROM hr.CbtAnswer WHERE AttemptId = @attemptId", new { attemptId })).ToDictionary(x => x.QuestionId, x => x.Selected);
        var items = ServedOf(r.Served).Where(s => by.TryGetValue(s.Id, out var q) && q.Type == "SCALE").Select(s =>
        {
            var q = by[s.Id]; var pts = CbtPaper.Scales[q.ScaleId!].Points;
            var v = ans.GetValueOrDefault(q.Id);
            return new { id = q.Id, section = q.Category, scale = q.ScaleId, facet = q.Facet, domain = q.Domain, text = q.Text, value = v,
                label = v is null ? null : pts.FirstOrDefault(p => p.V.ToString() == v).Label, min = pts[0].V, max = pts[^1].V };
        });
        return new
        {
            attempt = new { r.AttemptId, r.ApplicationId, r.AppNo, r.Name, r.Post, r.Department, r.ExamName, r.StartedAt, r.EndedAt, r.Percentage, r.Result, r.PsyStatus, r.PsyOutcome, r.PsyRemarks, r.PsyByName, r.PsyAt },
            profile = CbtPaper.ProfileOf(r.Psych), items,
            history = await c.QueryAsync("SELECT Action AS action, Outcome AS outcome, Remarks AS remarks, DoneByName AS name, DoneBy AS doneBy, At AS at FROM hr.CbtPsychLog WHERE AttemptId = @attemptId ORDER BY At DESC", new { attemptId })
        };
    }

    public async Task<object> PsychReviewAsync(CbtPsychReviewInput b, HrCaller who)
    {
        Psy(who);
        var outcome = PsyOutcomes.FirstOrDefault(x => string.Equals(x, (b.Outcome ?? "").Trim(), StringComparison.OrdinalIgnoreCase)) ?? throw Invalid("outcome", "Choose the outcome");
        var remarks = Clean(b.Remarks, 1000);
        if (outcome != PsyOutcomes[0] && remarks is null) throw Invalid("remarks", "Write what should be discussed or assessed");
        var ids = (b.AttemptIds ?? new()).Distinct().ToList();
        if (ids.Count == 0) throw Invalid("attemptIds", "Select at least one candidate");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var mine = (await c.QueryAsync<int>(@"SELECT t.AttemptId FROM hr.CbtAttempt t JOIN hr.Application a ON a.ApplicationId = t.ApplicationId
              WHERE t.AttemptId IN @ids AND a.FacilityId = @f AND t.Status = 'COMPLETED' AND t.Psych IS NOT NULL", new { ids, f = who.FacilityId }, tx)).ToList();
        if (mine.Count != ids.Count) throw Invalid("attemptIds", "Some selected attempts have no psychometric profile");
        var name = await c.ExecuteScalarAsync<string?>("SELECT DisplayName FROM sec.AppUser WHERE Username = @u", new { u = who.Username }, tx) ?? who.Username;
        await c.ExecuteAsync("UPDATE hr.CbtAttempt SET PsyStatus = 'REVIEWED', PsyOutcome = @outcome, PsyRemarks = @remarks, PsyBy = @u, PsyByName = @name, PsyAt = SYSUTCDATETIME() WHERE AttemptId IN @ids",
            new { outcome, remarks, u = who.Username, name, ids }, tx);
        foreach (var id in ids)
            await c.ExecuteAsync("INSERT hr.CbtPsychLog (AttemptId, Action, Outcome, Remarks, DoneBy, DoneByName) VALUES (@id, N'Reviewed', @outcome, @remarks, @u, @name)", new { id, outcome, remarks, u = who.Username, name }, tx);
        await tx.CommitAsync();
        return new { reviewed = ids.Count };
    }

    public async Task<object> PsychReopenAsync(int attemptId, CbtReasonInput b, HrCaller who)
    {
        Psy(who);
        var reason = Clean(b.Reason, 500) ?? throw Invalid("reason", "Write why the review is re-opened");
        await using var c = await _db.OpenAsync();
        var name = await c.ExecuteScalarAsync<string?>("SELECT DisplayName FROM sec.AppUser WHERE Username = @u", new { u = who.Username }) ?? who.Username;
        var n = await c.ExecuteAsync(@"UPDATE t SET PsyStatus = 'REOPENED' FROM hr.CbtAttempt t JOIN hr.Application a ON a.ApplicationId = t.ApplicationId
              WHERE t.AttemptId = @attemptId AND a.FacilityId = @f AND t.PsyStatus = 'REVIEWED'", new { attemptId, f = who.FacilityId });
        if (n == 0) throw Invalid("id", "Only a reviewed profile can be re-opened");
        await c.ExecuteAsync("INSERT hr.CbtPsychLog (AttemptId, Action, Remarks, DoneBy, DoneByName) VALUES (@attemptId, N'Reopened', @reason, @u, @name)", new { attemptId, reason, u = who.Username, name });
        return await PsychOneAsync(attemptId, who);
    }
}
