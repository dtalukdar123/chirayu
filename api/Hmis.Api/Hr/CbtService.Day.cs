using System.Text.Json;
using Dapper;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Hr;

/// <summary>
/// CBT exam day (staff): call letters and attendance, the live monitor (reset an attempt, re-open Part 2) and login locks.
///   Calls:   CALLED → ARRIVED | ABSENT | CANCELLED; ABSENT → ARRIVED (came late); undo → CALLED. One pending call per candidate:
///            calling again moves it. The candidate's hiring stage is not changed by a call.
/// </summary>
public sealed partial class CbtService
{
    /// <summary>Candidates to call (screening stages, CBT required and not cleared) and the calls of a day.</summary>
    public async Task<object> CallBoardAsync(DateOnly? day, HrCaller who)
    {
        Manage(who);
        await using var c = await _db.OpenAsync();
        var apps = (await c.QueryAsync<AppCtx>(AppSql + " WHERE a.FacilityId = @f AND a.Stage IN ('APPLIED', 'SHORTLISTED', 'TO_INTERVIEW', 'ON_HOLD')", new { f = who.FacilityId })).ToList();
        var toCall = new List<object>();
        foreach (var a in apps)
        {
            var s = await StatusAsync(c, null, a);
            if (!s.Required || s.Status == "Cleared") continue;
            toCall.Add(new { id = a.ApplicationId, appNo = a.AppNo, name = a.Name, mobile = a.Mobile, post = a.Designation, department = a.Department, stage = a.Stage,
                exam = s.ExamName, examId = s.ExamId, cbt = s.Status, call = s.Call, attempts = s.Attempts.Count(x => x.Status != "VOIDED") });
        }
        var d = (day ?? TodayIst).ToDateTime(TimeOnly.MinValue);
        var calls = await c.QueryAsync(@"SELECT k.CallId AS id, k.ApplicationId AS applicationId, a.AppNo AS appNo, cd.Name AS name, cd.Mobile AS mobile, o.Title AS post, e.Name AS exam, e.Code AS examCode,
                k.ExamDate AS examDate, k.SessionName AS sessionName, k.ReportingTime AS reportingTime, k.Venue AS venue, k.Remarks AS remarks, k.Status AS status, k.ArrivedAt AS arrivedAt,
                (SELECT TOP 1 t.Status FROM hr.CbtAttempt t WHERE t.ApplicationId = k.ApplicationId AND t.ExamId = k.ExamId AND t.Status <> 'VOIDED' ORDER BY t.StartedAt DESC) AS attempt
              FROM hr.CbtCall k JOIN hr.Application a ON a.ApplicationId = k.ApplicationId JOIN hr.Candidate cd ON cd.CandidateId = a.CandidateId
              JOIN hr.Opening o ON o.OpeningId = a.OpeningId JOIN hr.CbtExam e ON e.ExamId = k.ExamId
             WHERE a.FacilityId = @f AND k.ExamDate = @d ORDER BY k.ReportingTime, cd.Name", new { f = who.FacilityId, d });
        return new { day = DateOnly.FromDateTime(d), toCall, calls };
    }

    public async Task<object> CallAsync(CbtCallInput b, HrCaller who)
    {
        Manage(who);
        var ids = (b.ApplicationIds ?? new()).Distinct().ToList();
        if (ids.Count == 0) throw Invalid("applicationIds", "Select at least one candidate");
        if (b.ExamDate is null) throw Invalid("examDate", "Choose the exam date");
        if (b.ExamDate < TodayIst) throw Invalid("examDate", "The exam date is in the past");
        var tm = Clean(b.ReportingTime, 5);
        if (tm is not null && !TimeSpan.TryParse(tm, out _)) throw Invalid("reportingTime", "The reporting time must look like 09:00");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        int called = 0, moved = 0;
        foreach (var id in ids)
        {
            var a = await AppAsync(c, tx, id);
            if (a is null || a.FacilityId != who.FacilityId) throw Invalid("applicationIds", "A selected candidate was not found");
            var examId = b.ExamId ?? (await MappingForAsync(c, tx, a))?.ExamId ?? throw Invalid("examId", $"No exam is mapped for {a.Name}: choose the exam");
            var p = new { id, examId, d = b.ExamDate.Value.ToDateTime(TimeOnly.MinValue), sn = Clean(b.SessionName, 60), tm = tm?.PadLeft(5, '0'), v = Clean(b.Venue, 200), r = Clean(b.Remarks, 500), u = who.Username };
            if (await c.ExecuteAsync(@"UPDATE hr.CbtCall SET ExamId = @examId, ExamDate = @d, SessionName = @sn, ReportingTime = @tm, Venue = @v, Remarks = @r, CalledBy = @u, CalledAt = SYSUTCDATETIME()
                    WHERE ApplicationId = @id AND Status = 'CALLED'", p, tx) > 0) moved++;
            else
            {
                await c.ExecuteAsync(@"INSERT hr.CbtCall (ApplicationId, ExamId, ExamDate, SessionName, ReportingTime, Venue, Remarks, Status, CalledBy) VALUES (@id, @examId, @d, @sn, @tm, @v, @r, 'CALLED', @u)", p, tx);
                called++;
            }
            await c.ExecuteAsync("INSERT hr.ApplicationLog (ApplicationId, DoneBy, Action, Note) VALUES (@id, @u, N'Called for the CBT', @n)",
                new { id, u = who.Username, n = $"{b.ExamDate:dd-MM-yyyy} {tm} {Clean(b.Venue, 200)}".Trim() }, tx);
        }
        await tx.CommitAsync();
        return new { called, moved, message = $"{called} candidate(s) called" + (moved > 0 ? $", {moved} call(s) moved to the new date" : "") + "." };
    }

    public async Task<object> CallStatusAsync(CbtCallStatusInput b, HrCaller who)
    {
        Manage(who);
        var to = (b.Status ?? "").Trim().ToUpperInvariant();
        if (to is not ("CALLED" or "ARRIVED" or "ABSENT" or "CANCELLED")) throw Invalid("status", "Choose arrived, absent, cancelled or undo");
        var ids = (b.Ids ?? new()).Distinct().ToList();
        if (ids.Count == 0) throw Invalid("ids", "Select at least one call");
        await using var c = await _db.OpenAsync();
        var from = to switch { "ARRIVED" => "'CALLED', 'ABSENT'", "ABSENT" => "'CALLED'", "CANCELLED" => "'CALLED', 'ABSENT'", _ => "'ARRIVED', 'ABSENT'" };
        var n = await c.ExecuteAsync($@"UPDATE k SET Status = @to, ArrivedAt = CASE WHEN @to = 'ARRIVED' THEN SYSUTCDATETIME() WHEN @to = 'CALLED' THEN NULL ELSE ArrivedAt END,
                MarkedBy = @u, MarkedAt = SYSUTCDATETIME()
              FROM hr.CbtCall k JOIN hr.Application a ON a.ApplicationId = k.ApplicationId
             WHERE k.CallId IN @ids AND a.FacilityId = @f AND k.Status IN ({from})
               AND (@to <> 'CALLED' OR NOT EXISTS (SELECT 1 FROM hr.CbtCall x WHERE x.ApplicationId = k.ApplicationId AND x.Status = 'CALLED'))", new { to, u = who.Username, ids, f = who.FacilityId });
        return new { updated = n, skipped = ids.Count - n };
    }

    /// <summary>Every attempt that started on the day (India time), the calls for the day, and counts. Abandoned attempts are graded first.</summary>
    public async Task<object> MonitorAsync(DateOnly? day, HrCaller who)
    {
        View(who);
        var d = day ?? TodayIst;
        var fromUtc = d.ToDateTime(TimeOnly.MinValue).AddMinutes(-330);
        await using var c = await _db.OpenAsync();
        await FinalizeExpiredAsync(c, null, null);
        var rows = (await c.QueryAsync<MonRow>(@"SELECT t.AttemptId, t.ApplicationId, a.AppNo, cd.Name, o.Title AS Post, e.Name AS ExamName, t.ExamId, t.StartedAt, t.EndedAt, t.DurationMinutes, t.Status, t.Result,
                t.Percentage, t.Attempted, t.TotalQuestions, t.FocusLost, t.CurrentPart, t.SavedAnswers, t.Served, t.Remarks
              FROM hr.CbtAttempt t JOIN hr.Application a ON a.ApplicationId = t.ApplicationId JOIN hr.Candidate cd ON cd.CandidateId = a.CandidateId
              JOIN hr.Opening o ON o.OpeningId = a.OpeningId JOIN hr.CbtExam e ON e.ExamId = t.ExamId
             WHERE a.FacilityId = @f AND t.StartedAt >= @fromUtc AND t.StartedAt < DATEADD(day, 1, @fromUtc) AND t.Status <> 'VOIDED' ORDER BY t.StartedAt DESC",
            new { f = who.FacilityId, fromUtc })).ToList();
        var p2 = new Dictionary<int, HashSet<int>>();
        foreach (var exId in rows.Select(r => r.ExamId).Distinct())
        {
            var def = await DefAsync(c, null, exId, all: true);
            if (def is null) continue;
            var cats = def.Value.Def.Blueprint.Where(b => b.Part == 2 && !b.Subject).Select(b => CbtPaper.Norm(b.Category)).ToHashSet();
            p2[exId] = CbtPaper.ById(def.Value.Def).Values.Where(q => cats.Contains(CbtPaper.Norm(q.Category))).Select(q => q.Id).ToHashSet();
        }
        var outRows = rows.Select(r =>
        {
            var served = ServedOf(r.Served); var ans = AnswersOf(r.SavedAnswers);
            var set = p2.GetValueOrDefault(r.ExamId) ?? new HashSet<int>();
            var done = r.Status == "COMPLETED";
            return new
            {
                attemptId = r.AttemptId, applicationId = r.ApplicationId, appNo = r.AppNo, name = r.Name, post = r.Post, exam = r.ExamName, startedAt = DateTime.SpecifyKind(r.StartedAt, DateTimeKind.Utc),
                endsAt = done ? (DateTime?)null : DateTime.SpecifyKind(r.StartedAt.AddMinutes(r.DurationMinutes), DateTimeKind.Utc),
                endedAt = r.EndedAt is { } e ? DateTime.SpecifyKind(e, DateTimeKind.Utc) : (DateTime?)null, status = r.Status, result = r.Result,
                percentage = done ? r.Percentage : (decimal?)null, answered = done ? r.Attempted : ans.Count, total = r.TotalQuestions, focusLost = r.FocusLost, part = (int)r.CurrentPart,
                p2Total = served.Count(s => set.Contains(s.Id)), p2Answered = served.Count(s => set.Contains(s.Id) && ans.ContainsKey(s.Id.ToString())), remarks = r.Remarks
            };
        }).ToList();
        var calls = await c.QueryAsync(@"SELECT k.CallId AS id, a.AppNo AS appNo, cd.Name AS name, e.Name AS exam, k.SessionName AS sessionName, k.ReportingTime AS reportingTime, k.Status AS status, k.ArrivedAt AS arrivedAt,
                CAST(CASE WHEN EXISTS (SELECT 1 FROM hr.CbtAttempt t WHERE t.ApplicationId = k.ApplicationId AND t.ExamId = k.ExamId AND t.Status <> 'VOIDED' AND t.StartedAt >= @fromUtc) THEN 1 ELSE 0 END AS bit) AS started
              FROM hr.CbtCall k JOIN hr.Application a ON a.ApplicationId = k.ApplicationId JOIN hr.Candidate cd ON cd.CandidateId = a.CandidateId JOIN hr.CbtExam e ON e.ExamId = k.ExamId
             WHERE a.FacilityId = @f AND k.ExamDate = @d AND k.Status <> 'CANCELLED' ORDER BY k.ReportingTime, cd.Name", new { f = who.FacilityId, d = d.ToDateTime(TimeOnly.MinValue), fromUtc });
        return new
        {
            serverNow = DateTime.UtcNow, day = d, rows = outRows, calls,
            counts = new
            {
                total = outRows.Count, inProgress = outRows.Count(x => x.status is "IN_PROGRESS" or "SUBMITTING"), completed = outRows.Count(x => x.status == "COMPLETED"),
                cleared = outRows.Count(x => x.result == "CLEARED"), notCleared = outRows.Count(x => x.result == "NOT_CLEARED")
            }
        };
    }
    private sealed class MonRow
    {
        public int AttemptId { get; set; }
        public int ApplicationId { get; set; }
        public string AppNo { get; set; } = "";
        public string Name { get; set; } = "";
        public string Post { get; set; } = "";
        public string ExamName { get; set; } = "";
        public int ExamId { get; set; }
        public DateTime StartedAt { get; set; }
        public DateTime? EndedAt { get; set; }
        public int DurationMinutes { get; set; }
        public string Status { get; set; } = "";
        public string? Result { get; set; }
        public decimal Percentage { get; set; }
        public int Attempted { get; set; }
        public int TotalQuestions { get; set; }
        public int FocusLost { get; set; }
        public byte CurrentPart { get; set; }
        public string? SavedAnswers { get; set; }
        public string? Served { get; set; }
        public string? Remarks { get; set; }
    }

    private async Task<(SqlConnection C, int AppId, string Status, int ExamId, DateTime Start)> AttemptForStaffAsync(int attemptId, HrCaller who)
    {
        var c = await _db.OpenAsync();
        var r = await c.QuerySingleOrDefaultAsync<(int AppId, string Status, int ExamId, DateTime Start, int Fac)>(
            "SELECT t.ApplicationId, t.Status, t.ExamId, t.StartedAt, a.FacilityId FROM hr.CbtAttempt t JOIN hr.Application a ON a.ApplicationId = t.ApplicationId WHERE t.AttemptId = @attemptId", new { attemptId });
        if (r.AppId == 0 || r.Fac != who.FacilityId) { await c.DisposeAsync(); throw new NotFound("No such attempt"); }
        return (c, r.AppId, r.Status, r.ExamId, r.Start);
    }

    /// <summary>Marks the attempt voided (kept for the record, ignored elsewhere) so the candidate can start a fresh paper.</summary>
    public async Task<object> ResetAttemptAsync(int attemptId, CbtReasonInput b, HrCaller who)
    {
        Manage(who);
        var reason = Clean(b.Reason, 300) ?? throw Invalid("reason", "Write the reason");
        var (c, appId, status, _, _) = await AttemptForStaffAsync(attemptId, who);
        await using (c)
        {
            if (status == "VOIDED") return new { message = "Already reset." };
            await c.ExecuteAsync("UPDATE hr.CbtAttempt SET Status = 'VOIDED', Remarks = @r, UpdatedAt = SYSUTCDATETIME() WHERE AttemptId = @attemptId",
                new { attemptId, r = $"Reset by {who.Username} on {TodayIst:dd-MM-yyyy}: {reason}" });
            await c.ExecuteAsync("INSERT hr.ApplicationLog (ApplicationId, DoneBy, Action, Note) VALUES (@appId, @u, N'CBT attempt reset', @reason)", new { appId, u = who.Username, reason });
            return new { message = "Reset. The candidate can enter the application number again for a fresh paper." };
        }
    }

    /// <summary>Re-opens a submitted attempt so the candidate can finish Part 2 without redoing Part 1 (a fresh Part 2 allowance from now).</summary>
    public async Task<object> ReopenPart2Async(int attemptId, CbtReasonInput b, HrCaller who)
    {
        Manage(who);
        var reason = Clean(b.Reason, 300) ?? "Part 2 not attempted";
        var (c, appId, status, examId, start) = await AttemptForStaffAsync(attemptId, who);
        await using (c)
        {
            if (status is "IN_PROGRESS" or "SUBMITTING") return new { message = "This attempt is already open: the candidate can enter the application number to continue." };
            if (status != "COMPLETED") throw Invalid("id", "Only a submitted attempt can be re-opened");
            var d = await DefAsync(c, null, examId, all: true) ?? throw new NotFound("No such exam");
            if (!CbtPaper.HasPart2(d.Def)) throw Invalid("id", "This examination has no Part 2");
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.CbtAttempt WHERE ApplicationId = @appId AND ExamId = @examId AND Status IN ('IN_PROGRESS', 'SUBMITTING')", new { appId, examId }) > 0)
                throw Invalid("id", "The candidate has another open attempt for this examination");
            var minutes = (int)Math.Ceiling((DateTime.UtcNow - start).TotalMinutes) + d.Row.Part2Minutes;
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
            await c.ExecuteAsync("DELETE hr.CbtAnswer WHERE AttemptId = @attemptId", new { attemptId }, tx);
            await c.ExecuteAsync(@"UPDATE hr.CbtAttempt SET Status = 'IN_PROGRESS', Result = NULL, EndedAt = NULL, CurrentPart = 2, DurationMinutes = @minutes, Psych = NULL,
                    Remarks = @r, UpdatedAt = SYSUTCDATETIME() WHERE AttemptId = @attemptId AND Status = 'COMPLETED'",
                new { attemptId, minutes, r = $"Re-opened for Part 2 by {who.Username} on {TodayIst:dd-MM-yyyy}: {reason}" }, tx);
            await tx.CommitAsync();
            return new { message = $"Re-opened. The candidate enters the application number again and continues in Part 2 ({d.Row.Part2Minutes} minutes)." };
        }
    }

    // ------------------------------------------------------------------ login locks
    public async Task<object> LocksAsync(HrCaller who)
    {
        Manage(who);
        await using var c = await _db.OpenAsync();
        var locations = await c.QueryAsync(@"SELECT Ip AS ip, COUNT(*) AS misses, MAX(At) AS lastAt, CAST(CASE WHEN COUNT(*) >= @limit THEN 1 ELSE 0 END AS bit) AS locked
              FROM hr.CbtLoginMiss WHERE Cleared = 0 AND At > DATEADD(minute, -@w, SYSUTCDATETIME()) GROUP BY Ip ORDER BY COUNT(*) DESC", new { limit = MissLimit, w = MissWindowMinutes });
        var log = await c.QueryAsync(@"SELECT TOP 500 m.MissId AS id, m.At AS at, m.Ip AS ip, m.TypedNo AS typedNo, COALESCE(e.Name, N'Common link') AS exam, m.Cleared AS cleared
              FROM hr.CbtLoginMiss m LEFT JOIN hr.CbtExam e ON e.Code = m.ExamCode WHERE m.At > DATEADD(hour, -24, SYSUTCDATETIME()) ORDER BY m.At DESC");
        return new { limit = MissLimit, windowMinutes = MissWindowMinutes, locations, log };
    }
    public async Task<object> UnlockAsync(CbtUnlockInput b, HrCaller who)
    {
        Manage(who);
        await using var c = await _db.OpenAsync();
        var ips = (b.Ips ?? new()).Select(x => x.Trim()).Where(x => x.Length > 0).Distinct().ToList();
        if (b.All != true && ips.Count == 0) throw Invalid("ips", "Select at least one location");
        await c.ExecuteAsync("UPDATE hr.CbtLoginMiss SET Cleared = 1 WHERE Cleared = 0 AND (@all = 1 OR Ip IN @ips)", new { all = b.All == true, ips = ips.Count == 0 ? new List<string> { "-" } : ips });
        return await LocksAsync(who);
    }
}
