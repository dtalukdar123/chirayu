using System.Data;
using System.Security.Cryptography;
using Dapper;
using Hmis.Api.Hr;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Crm;

/* ---------------------------------------------------------------- inputs (change 112) */
public sealed record FeedbackQuestionInput(string? Kind, string? Area, string? Text, string? AnswerType, int? SortOrder, bool? Active);
public sealed record FeedbackAnswerInput(int QuestionId, int? Rating, bool? YesNo, string? Text);
public sealed record FeedbackInput(string? Kind, long? VisitId, long? AdmissionId, string? Channel, int? Nps, List<FeedbackAnswerInput>? Answers, string? Comments, string? GivenBy);
public sealed record FeedbackInviteInput(string? Kind, long? VisitId, long? AdmissionId);
public sealed record GrievanceInput(string? Source, string? Uhid, string? ComplainantName, string? Mobile, string? Relation, string? CategoryCode, int? DepartmentId,
    string? Severity, string? Subject, string? Description, int? OwnerUserId);
public sealed record GrievanceActInput(string? Text, int? OwnerUserId, string? RootCause, string? ActionTaken, string? Resolution, bool? Satisfied);

/// <summary>
/// CRM part 3 (change 112): patient feedback for an OPD visit or an admission (at the desk, by phone, on a tablet, or by the
/// patient through a one-time link), the NPS question, complaints and grievances with a time to resolve by severity, escalation
/// when late, root cause and action, closure; and the feedback dashboard.
/// A feedback with NPS 0-6 or any rating of 1-2 opens a grievance by itself, so someone calls the patient back.
/// </summary>
public sealed partial class CrmService
{
    private static readonly Dictionary<string, string> Areas = new()
    {
        ["FRONT"] = "Front office", ["DOCTOR"] = "Doctor", ["NURSING"] = "Nursing", ["BILLING"] = "Billing", ["LAB"] = "Laboratory", ["PHARMACY"] = "Pharmacy",
        ["WAIT"] = "Waiting time", ["CLEAN"] = "Cleanliness", ["FOOD"] = "Food", ["DISCHARGE"] = "Discharge", ["OTHER"] = "Other"
    };
    /// <summary>Complaint category for the area that scored lowest on a feedback.</summary>
    private static readonly Dictionary<string, string> AreaCategory = new()
    {
        ["FRONT"] = "BEHAVIOUR", ["DOCTOR"] = "TREATMENT", ["NURSING"] = "NURSING", ["BILLING"] = "BILLING", ["LAB"] = "REPORTS", ["PHARMACY"] = "OTHER",
        ["WAIT"] = "WAITING", ["CLEAN"] = "CLEAN", ["FOOD"] = "FOOD", ["DISCHARGE"] = "TREATMENT", ["OTHER"] = "OTHER"
    };
    private static readonly Dictionary<string, string> GrvSources = new()
    { ["FEEDBACK"] = "Low feedback score", ["WALK_IN"] = "In person", ["PHONE"] = "Phone call", ["EMAIL"] = "E-mail", ["LETTER"] = "Letter", ["ONLINE"] = "Website", ["SOCIAL"] = "Social media", ["OTHER"] = "Other" };
    private static readonly Dictionary<string, int> SlaHours = new() { ["CRITICAL"] = 24, ["HIGH"] = 48, ["MEDIUM"] = 72, ["LOW"] = 168 };

    private static Task GNote(SqlConnection c, IDbTransaction? tx, long id, string kind, string? text, string by) =>
        c.ExecuteAsync("INSERT crm.GrievanceNote (GrievanceId, Kind, Text, ByUser) VALUES (@id, @kind, @text, @by)", new { id, kind, text, by }, tx);

    /// <summary>Late grievances go up one level when their time is past, and a second when twice their time is past.</summary>
    private static async Task GrievanceSyncAsync(SqlConnection c, int f)
    {
        var late = (await c.QueryAsync<(long Id, int Level, string Severity, DateTime DueAt)>(@"SELECT GrievanceId, EscalationLevel, Severity, DueAt FROM crm.Grievance
              WHERE FacilityId = @f AND Status IN ('OPEN', 'IN_PROGRESS') AND DueAt < SYSUTCDATETIME() AND EscalationLevel < 2", new { f })).ToList();
        foreach (var g in late)
        {
            var level = DateTime.UtcNow > g.DueAt.AddHours(SlaHours[g.Severity]) ? 2 : 1;
            if (level <= g.Level) continue;
            await c.ExecuteAsync("UPDATE crm.Grievance SET EscalationLevel = @level, EscalatedAt = SYSUTCDATETIME() WHERE GrievanceId = @id AND EscalationLevel < @level", new { level, id = g.Id });
            await GNote(c, null, g.Id, "ESCALATE", level == 1 ? "Not resolved in time: escalated to the CRM manager" : "Still not resolved at twice its time: escalated to the hospital administrator", "system");
        }
    }

    /* ================================================================ questions */

    public async Task<object> QuestionsAsync(HrCaller who, string? kind, bool all)
    {
        await using var c = await _db.OpenAsync();
        kind = Clean(kind, 2)?.ToUpperInvariant();
        var rows = await c.QueryAsync(@"SELECT QuestionId AS id, Kind AS kind, Area AS area, Text AS text, AnswerType AS answerType, SortOrder AS sortOrder, IsActive AS active
              FROM crm.FeedbackQuestion WHERE FacilityId = @f AND (@kind IS NULL OR Kind = @kind) AND (@all = 1 OR IsActive = 1) ORDER BY Kind, SortOrder, QuestionId", new { f = who.FacilityId, kind, all });
        return new { rows, areas = Areas.Select(a => new { code = a.Key, name = a.Value }) };
    }

    public async Task<object> SaveQuestionAsync(HrCaller who, int? id, FeedbackQuestionInput b)
    {
        var kind = (Clean(b.Kind, 2) ?? "").ToUpperInvariant();
        if (kind is not ("OP" or "IP")) throw Invalid("kind", "OPD or in-patient");
        var area = (Clean(b.Area, 12) ?? "OTHER").ToUpperInvariant();
        if (!Areas.ContainsKey(area)) throw Invalid("area", "Choose what the question is about");
        var text = Clean(b.Text, 200) ?? throw Invalid("text", "Write the question");
        var type = (Clean(b.AnswerType, 6) ?? "RATING").ToUpperInvariant();
        if (type is not ("RATING" or "YESNO" or "TEXT")) throw Invalid("answerType", "Rating, yes / no or text");
        await using var c = await _db.OpenAsync();
        int qid;
        if (id is null)
            qid = await c.ExecuteScalarAsync<int>(@"INSERT crm.FeedbackQuestion (FacilityId, Kind, Area, Text, AnswerType, SortOrder, IsActive, CreatedBy) OUTPUT INSERTED.QuestionId
                VALUES (@f, @kind, @area, @text, @type, @sort, @active, @by)", new { f = who.FacilityId, kind, area, text, type, sort = b.SortOrder ?? 50, active = b.Active ?? true, by = who.Username });
        else
        {
            qid = id.Value;
            // answers already given keep their meaning: the kind and answer type of a question in use do not change
            var used = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM crm.FeedbackAnswer WHERE QuestionId = @qid", new { qid });
            var cur = await c.QuerySingleOrDefaultAsync<(string Kind, string AnswerType)>("SELECT Kind, AnswerType FROM crm.FeedbackQuestion WHERE QuestionId = @qid AND FacilityId = @f", new { qid, f = who.FacilityId });
            if (cur.Kind is null) throw new NotFound("No such question");
            if (used > 0 && (cur.Kind != kind || cur.AnswerType != type)) throw new OpdConflict("This question has answers: make a new one instead of changing its kind or answer type, and switch this one off.");
            await c.ExecuteAsync("UPDATE crm.FeedbackQuestion SET Kind = @kind, Area = @area, Text = @text, AnswerType = @type, SortOrder = @sort, IsActive = @active WHERE QuestionId = @qid",
                new { kind, area, text, type, sort = b.SortOrder ?? 50, active = b.Active ?? true, qid });
        }
        return new { id = qid };
    }

    /* ================================================================ taking feedback */

    /// <summary>OPD visits finished in the last 3 days and patients discharged in the last 7, with no feedback yet.</summary>
    public async Task<object> ToCollectAsync(HrCaller who, string? kind)
    {
        await using var c = await _db.OpenAsync();
        var op = kind == "IP" ? Enumerable.Empty<object>() : await c.QueryAsync(@"SELECT TOP 300 v.VisitId AS visitId, v.VisitDate AS day, v.TokenNo AS token, p.Uhid AS uhid,
                CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName) AS name, p.Mobile AS mobile, CONCAT('Dr ', d.FullName) AS doctorName, dp.Name AS departmentName,
                (SELECT MAX(i.CreatedAt) FROM crm.FeedbackInvite i WHERE i.VisitId = v.VisitId) AS linkSentAt
              FROM opd.Visit v JOIN pat.Patient p ON p.PatientId = v.PatientId JOIN opd.Doctor d ON d.DoctorId = v.DoctorId JOIN core.Department dp ON dp.DepartmentId = v.DepartmentId
             WHERE v.FacilityId = @f AND v.Status = 'COMPLETED' AND v.VisitDate >= DATEADD(day, -3, @today) AND NOT EXISTS (SELECT 1 FROM crm.Feedback x WHERE x.VisitId = v.VisitId)
             ORDER BY v.VisitDate DESC, v.CompletedAt DESC", new { f = who.FacilityId, today = D(TodayIst) });
        var ip = kind == "OP" ? Enumerable.Empty<object>() : await c.QueryAsync(@"SELECT TOP 300 a.AdmissionId AS admissionId, a.IpNo AS ipNo, a.DischargedAt AS day, p.Uhid AS uhid,
                CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName) AS name, p.Mobile AS mobile, CONCAT('Dr ', d.FullName) AS doctorName, dp.Name AS departmentName,
                (SELECT MAX(i.CreatedAt) FROM crm.FeedbackInvite i WHERE i.AdmissionId = a.AdmissionId) AS linkSentAt
              FROM ipd.Admission a JOIN pat.Patient p ON p.PatientId = a.PatientId JOIN opd.Doctor d ON d.DoctorId = a.DoctorId JOIN core.Department dp ON dp.DepartmentId = a.DepartmentId
             WHERE a.FacilityId = @f AND a.Status = 'DISCHARGED' AND a.DischargedAt >= DATEADD(day, -7, SYSUTCDATETIME()) AND NOT EXISTS (SELECT 1 FROM crm.Feedback x WHERE x.AdmissionId = a.AdmissionId)
             ORDER BY a.DischargedAt DESC", new { f = who.FacilityId });
        return new { op, ip };
    }

    private sealed class Stay { public long PatientId { get; set; } public int DoctorId { get; set; } public int DepartmentId { get; set; } public string Uhid { get; set; } = ""; public string Name { get; set; } = ""; public string? Mobile { get; set; } public int FacilityId { get; set; } }

    private static async Task<Stay> StayAsync(SqlConnection c, IDbTransaction? tx, int f, string kind, long? visitId, long? admissionId)
    {
        Stay? s = kind == "OP"
            ? (visitId is { } v ? await c.QuerySingleOrDefaultAsync<Stay>(@"SELECT v.PatientId, v.DoctorId, v.DepartmentId, p.Uhid, CONCAT(p.FirstName, ' ' + p.LastName) AS Name, p.Mobile, v.FacilityId
                    FROM opd.Visit v JOIN pat.Patient p ON p.PatientId = v.PatientId WHERE v.VisitId = @v AND v.Status <> 'CANCELLED'", new { v }, tx) : null)
            : (admissionId is { } a ? await c.QuerySingleOrDefaultAsync<Stay>(@"SELECT a.PatientId, a.DoctorId, a.DepartmentId, p.Uhid, CONCAT(p.FirstName, ' ' + p.LastName) AS Name, p.Mobile, a.FacilityId
                    FROM ipd.Admission a JOIN pat.Patient p ON p.PatientId = a.PatientId WHERE a.AdmissionId = @a AND a.Status <> 'CANCELLED'", new { a }, tx) : null);
        if (s is null || s.FacilityId != f) throw new NotFound(kind == "OP" ? "No such OPD visit" : "No such admission");
        return s;
    }

    public async Task<object> FeedbackFormAsync(HrCaller who, string? kind, long? visitId, long? admissionId)
    {
        kind = (kind ?? "").ToUpperInvariant();
        if (kind is not ("OP" or "IP")) throw Invalid("kind", "OPD or in-patient");
        await using var c = await _db.OpenAsync();
        var s = await StayAsync(c, null, who.FacilityId, kind, visitId, admissionId);
        var qs = await c.QueryAsync("SELECT QuestionId AS id, Area AS area, Text AS text, AnswerType AS answerType FROM crm.FeedbackQuestion WHERE FacilityId = @f AND Kind = @kind AND IsActive = 1 ORDER BY SortOrder, QuestionId",
            new { f = who.FacilityId, kind });
        return new { kind, patient = new { s.Uhid, s.Name, s.Mobile }, questions = qs };
    }

    /// <summary>Saves a feedback (staff, or the patient's link); a low score opens a grievance.</summary>
    private static async Task<(long Id, string No, string? GrievanceNo)> SaveFeedbackCore(SqlConnection c, SqlTransaction tx, int f, string by, FeedbackInput b, string channel)
    {
        var kind = (Clean(b.Kind, 2) ?? "").ToUpperInvariant();
        if (kind is not ("OP" or "IP")) throw Invalid("kind", "OPD or in-patient");
        if (b.Nps is not { } nps || nps is < 0 or > 10) throw Invalid("nps", "Choose how likely you are to recommend us, 0 to 10");
        var s = await StayAsync(c, tx, f, kind, kind == "OP" ? b.VisitId : null, kind == "IP" ? b.AdmissionId : null);
        if (await c.ExecuteScalarAsync<int>(kind == "OP" ? "SELECT COUNT(*) FROM crm.Feedback WHERE VisitId = @v" : "SELECT COUNT(*) FROM crm.Feedback WHERE AdmissionId = @a",
                new { v = b.VisitId, a = b.AdmissionId }, tx) > 0)
            throw new OpdConflict(kind == "OP" ? "Feedback for this visit is already taken." : "Feedback for this stay is already taken.");
        var qs = (await c.QueryAsync<(int Id, string Area, string Type)>("SELECT QuestionId, Area, AnswerType FROM crm.FeedbackQuestion WHERE FacilityId = @f AND Kind = @kind", new { f, kind }, tx))
            .ToDictionary(q => q.Id);
        var answers = new List<(int Q, int? R, bool? Y, string? T)>();
        foreach (var a in b.Answers ?? new())
        {
            if (!qs.TryGetValue(a.QuestionId, out var q)) throw Invalid("answers", "An answer is for a question that is not on the form");
            if (q.Type == "RATING" && a.Rating is { } r) { if (r is < 1 or > 5) throw Invalid("answers", "Ratings are 1 to 5"); answers.Add((q.Id, r, null, null)); }
            else if (q.Type == "YESNO" && a.YesNo is { } y) answers.Add((q.Id, null, y, null));
            else if (q.Type == "TEXT" && Clean(a.Text, 500) is { } t) answers.Add((q.Id, null, null, t));
        }
        var ratings = answers.Where(a => a.R is not null).Select(a => a.R!.Value).ToList();
        decimal? avg = ratings.Count > 0 ? Math.Round((decimal)ratings.Average(), 2) : null;
        var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, f, "CRMFB");
        var comments = Clean(b.Comments, 2000);
        var fid = await c.ExecuteScalarAsync<long>(@"INSERT crm.Feedback (FacilityId, FeedbackNo, Kind, PatientId, VisitId, AdmissionId, DoctorId, DepartmentId, Channel, Nps, AvgRating, Comments, GivenBy, CreatedBy)
            OUTPUT INSERTED.FeedbackId VALUES (@f, @no, @kind, @pid, @v, @a, @doc, @dep, @channel, @nps, @avg, @comments, @given, @by)",
            new { f, no, kind, pid = s.PatientId, v = kind == "OP" ? b.VisitId : null, a = kind == "IP" ? b.AdmissionId : null, doc = s.DoctorId, dep = s.DepartmentId, channel, nps, avg, comments,
                  given = Clean(b.GivenBy, 120), by }, tx);
        foreach (var a in answers)
            await c.ExecuteAsync("INSERT crm.FeedbackAnswer (FeedbackId, QuestionId, Rating, YesNo, Text) VALUES (@fid, @q, @r, @y, @t)", new { fid, q = a.Q, r = a.R, y = a.Y, t = a.T }, tx);
        string? gno = null;
        var low = answers.Where(a => a.R is <= 2).OrderBy(a => a.R).ToList();
        if (nps <= 6 || low.Count > 0)
        {
            var area = low.Count > 0 ? qs[low[0].Q].Area : "OTHER";
            var sev = nps <= 3 || low.Any(a => a.R == 1) ? "HIGH" : "MEDIUM";
            gno = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, f, "CRMGRV");
            var weak = string.Join(", ", low.Select(a => Areas[qs[a.Q].Area]).Distinct());
            var gid = await c.ExecuteScalarAsync<long>(@"INSERT crm.Grievance (FacilityId, GrievanceNo, Source, FeedbackId, PatientId, ComplainantName, Mobile, CategoryCode, DepartmentId, Severity, Subject,
                    Description, DueAt, CreatedBy) OUTPUT INSERTED.GrievanceId
                VALUES (@f, @gno, 'FEEDBACK', @fid, @pid, @name, @mobile, @cat, @dep, @sev, @subject, @comments, DATEADD(hour, @h, SYSUTCDATETIME()), @by)",
                new { f, gno, fid, pid = s.PatientId, name = Clean(b.GivenBy, 120) ?? s.Name, mobile = s.Mobile, cat = AreaCategory[area], dep = s.DepartmentId, sev,
                      subject = $"Low feedback score ({no}): would recommend {nps}/10" + (weak.Length > 0 ? "; poor: " + weak : ""), comments, h = SlaHours[sev], by }, tx);
            await GNote(c, tx, gid, "CREATE", "Opened by itself from a low feedback score: call the patient back", by);
        }
        return (fid, no, gno);
    }

    public async Task<object> SaveFeedbackAsync(HrCaller who, FeedbackInput b)
    {
        var channel = (Clean(b.Channel, 6) ?? "DESK").ToUpperInvariant();
        if (channel is not ("DESK" or "PHONE" or "TABLET")) throw Invalid("channel", "At the desk, by phone or on a tablet");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var r = await SaveFeedbackCore(c, tx, who.FacilityId, who.Username, b, channel);
        await tx.CommitAsync();
        return new { id = r.Id, no = r.No, grievanceNo = r.GrievanceNo };
    }

    /// <summary>A one-time link for the patient (14 days). Returns the token and the patient's mobile for sending it.</summary>
    public async Task<object> InviteAsync(HrCaller who, FeedbackInviteInput b)
    {
        var kind = (Clean(b.Kind, 2) ?? "").ToUpperInvariant();
        if (kind is not ("OP" or "IP")) throw Invalid("kind", "OPD or in-patient");
        await using var c = await _db.OpenAsync();
        var s = await StayAsync(c, null, who.FacilityId, kind, b.VisitId, b.AdmissionId);
        if (await c.ExecuteScalarAsync<int>(kind == "OP" ? "SELECT COUNT(*) FROM crm.Feedback WHERE VisitId = @v" : "SELECT COUNT(*) FROM crm.Feedback WHERE AdmissionId = @a",
                new { v = b.VisitId, a = b.AdmissionId }) > 0) throw new OpdConflict("Feedback is already taken.");
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        await c.ExecuteAsync(@"INSERT crm.FeedbackInvite (FacilityId, Token, Kind, PatientId, VisitId, AdmissionId, ExpiresAt, CreatedBy)
            VALUES (@f, @token, @kind, @pid, @v, @a, DATEADD(day, 14, SYSUTCDATETIME()), @by)",
            new { f = who.FacilityId, token, kind, pid = s.PatientId, v = kind == "OP" ? b.VisitId : null, a = kind == "IP" ? b.AdmissionId : null, by = who.Username });
        return new { token, path = "feedback.html?t=" + token, mobile = s.Mobile, name = s.Name };
    }

    private sealed class InviteRow { public long InviteId { get; set; } public int FacilityId { get; set; } public string Kind { get; set; } = ""; public long? VisitId { get; set; } public long? AdmissionId { get; set; } public DateTime ExpiresAt { get; set; } public DateTime? UsedAt { get; set; } public string FirstName { get; set; } = ""; }

    private static async Task<InviteRow> InviteRowAsync(SqlConnection c, IDbTransaction? tx, string? t)
    {
        t = (t ?? "").Trim();
        if (t.Length != 43) throw new NotFound("This feedback link is not valid.");
        var r = await c.QuerySingleOrDefaultAsync<InviteRow>(@"SELECT i.InviteId, i.FacilityId, i.Kind, i.VisitId, i.AdmissionId, i.ExpiresAt, i.UsedAt, p.FirstName
              FROM crm.FeedbackInvite i JOIN pat.Patient p ON p.PatientId = i.PatientId WHERE i.Token = @t", new { t }, tx) ?? throw new NotFound("This feedback link is not valid.");
        if (r.UsedAt is not null) throw new OpdConflict("Your feedback has already been received.");
        if (r.ExpiresAt < DateTime.UtcNow) throw new OpdConflict("This feedback link has expired.");
        return r;
    }

    /// <summary>The patient's form behind a link (no sign-in): first name only, and the questions.</summary>
    public async Task<object> PublicFormAsync(string? t)
    {
        await using var c = await _db.OpenAsync();
        var r = await InviteRowAsync(c, null, t);
        var qs = await c.QueryAsync("SELECT QuestionId AS id, Text AS text, AnswerType AS answerType FROM crm.FeedbackQuestion WHERE FacilityId = @f AND Kind = @k AND IsActive = 1 ORDER BY SortOrder, QuestionId",
            new { f = r.FacilityId, k = r.Kind });
        var unit = await c.ExecuteScalarAsync<string?>("SELECT Name FROM core.Facility WHERE FacilityId = @f", new { f = r.FacilityId });
        return new { kind = r.Kind, firstName = r.FirstName, unit, questions = qs };
    }

    public async Task<object> PublicSubmitAsync(string? t, FeedbackInput b)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable);
        var r = await InviteRowAsync(c, tx, t);
        var res = await SaveFeedbackCore(c, tx, r.FacilityId, "patient-link", new FeedbackInput(r.Kind, r.VisitId, r.AdmissionId, "LINK", b.Nps, b.Answers, b.Comments, b.GivenBy), "LINK");
        await c.ExecuteAsync("UPDATE crm.FeedbackInvite SET UsedAt = SYSUTCDATETIME(), FeedbackId = @fid WHERE InviteId = @id", new { id = r.InviteId, fid = res.Id }, tx);
        await tx.CommitAsync();
        return new { ok = true };
    }

    public async Task<object> FeedbackListAsync(HrCaller who, DateOnly? from, DateOnly? to, string? kind, string? band, string? q)
    {
        var f0 = from ?? TodayIst.AddDays(-29); var t0 = to ?? TodayIst;
        await using var c = await _db.OpenAsync();
        kind = Clean(kind, 2)?.ToUpperInvariant(); q = Clean(q, 60);
        var bandSql = band switch { "promoter" => " AND x.Nps >= 9", "passive" => " AND x.Nps BETWEEN 7 AND 8", "detractor" => " AND x.Nps <= 6", _ => "" };
        return await c.QueryAsync(@"SELECT TOP 500 x.FeedbackId AS id, x.FeedbackNo AS no, x.Kind AS kind, x.Channel AS channel, x.Nps AS nps, x.AvgRating AS avgRating, x.Comments AS comments,
                x.GivenBy AS givenBy, x.CreatedAt AS createdAt, x.CreatedBy AS createdBy, p.Uhid AS uhid, CONCAT(p.FirstName, ' ' + p.LastName) AS name, CONCAT('Dr ', d.FullName) AS doctorName,
                dp.Name AS departmentName, g.GrievanceId AS grievanceId, g.GrievanceNo AS grievanceNo, g.Status AS grievanceStatus
              FROM crm.Feedback x JOIN pat.Patient p ON p.PatientId = x.PatientId LEFT JOIN opd.Doctor d ON d.DoctorId = x.DoctorId LEFT JOIN core.Department dp ON dp.DepartmentId = x.DepartmentId
              LEFT JOIN crm.Grievance g ON g.FeedbackId = x.FeedbackId
             WHERE x.FacilityId = @f AND x.CreatedAt >= @a AND x.CreatedAt < @b AND (@kind IS NULL OR x.Kind = @kind)
               AND (@q IS NULL OR p.Uhid LIKE @like OR p.FirstName LIKE @like OR p.LastName LIKE @like OR x.FeedbackNo LIKE @like OR x.Comments LIKE @like)" + bandSql + " ORDER BY x.CreatedAt DESC",
            new { f = who.FacilityId, a = D(f0).AddMinutes(-330), b = D(t0.AddDays(1)).AddMinutes(-330), kind, q, like = "%" + q + "%" });
    }

    public async Task<object> FeedbackOneAsync(HrCaller who, long id)
    {
        await using var c = await _db.OpenAsync();
        var x = await c.QuerySingleOrDefaultAsync(@"SELECT x.FeedbackId AS id, x.FeedbackNo AS no, x.Kind AS kind, x.Channel AS channel, x.Nps AS nps, x.AvgRating AS avgRating, x.Comments AS comments,
                x.GivenBy AS givenBy, x.CreatedAt AS createdAt, x.CreatedBy AS createdBy, p.Uhid AS uhid, CONCAT(p.FirstName, ' ' + p.LastName) AS name, CONCAT('Dr ', d.FullName) AS doctorName,
                dp.Name AS departmentName, v.VisitDate AS visitDate, a.IpNo AS ipNo, g.GrievanceId AS grievanceId, g.GrievanceNo AS grievanceNo
              FROM crm.Feedback x JOIN pat.Patient p ON p.PatientId = x.PatientId LEFT JOIN opd.Doctor d ON d.DoctorId = x.DoctorId LEFT JOIN core.Department dp ON dp.DepartmentId = x.DepartmentId
              LEFT JOIN opd.Visit v ON v.VisitId = x.VisitId LEFT JOIN ipd.Admission a ON a.AdmissionId = x.AdmissionId LEFT JOIN crm.Grievance g ON g.FeedbackId = x.FeedbackId
             WHERE x.FeedbackId = @id AND x.FacilityId = @f", new { id, f = who.FacilityId }) ?? throw new NotFound("No such feedback");
        var answers = await c.QueryAsync(@"SELECT q.Text AS text, q.Area AS area, q.AnswerType AS answerType, a.Rating AS rating, a.YesNo AS yesNo, a.Text AS answer
              FROM crm.FeedbackAnswer a JOIN crm.FeedbackQuestion q ON q.QuestionId = a.QuestionId WHERE a.FeedbackId = @id ORDER BY q.SortOrder", new { id });
        return new { feedback = x, answers };
    }

    /* ================================================================ grievances */

    public async Task<object> GrievancesAsync(HrCaller who, string? view, string? q, string? category)
    {
        await using var c = await _db.OpenAsync();
        await GrievanceSyncAsync(c, who.FacilityId);
        var me = await MyUserId(c, null, who.Username);
        var where = view switch
        {
            "mine" => "g.Status IN ('OPEN', 'IN_PROGRESS') AND g.OwnerUserId = @me",
            "late" => "g.Status IN ('OPEN', 'IN_PROGRESS') AND g.DueAt < SYSUTCDATETIME()",
            "resolved" => "g.Status = 'RESOLVED'",
            "closed" => "g.Status IN ('CLOSED', 'REJECTED') AND g.ClosedAt >= DATEADD(day, -90, SYSUTCDATETIME())",
            "all" => "1 = 1",
            _ => "g.Status IN ('OPEN', 'IN_PROGRESS')"
        };
        q = Clean(q, 60); category = Clean(category, 20)?.ToUpperInvariant();
        var rows = await c.QueryAsync(@"SELECT TOP 500 g.GrievanceId AS id, g.GrievanceNo AS no, g.Source AS source, g.ComplainantName AS complainant, g.Mobile AS mobile, p.Uhid AS uhid,
                g.CategoryCode AS categoryCode, cv.Name AS categoryName, dp.Name AS departmentName, g.Severity AS severity, g.Subject AS subject, g.Status AS status, g.DueAt AS dueAt,
                g.EscalationLevel AS escalationLevel, g.OwnerUserId AS ownerUserId, u.DisplayName AS ownerName, g.CreatedAt AS createdAt, g.ResolvedAt AS resolvedAt, g.ClosedAt AS closedAt,
                g.Satisfied AS satisfied, CAST(CASE WHEN g.Status IN ('OPEN', 'IN_PROGRESS') AND g.DueAt < SYSUTCDATETIME() THEN 1 ELSE 0 END AS bit) AS late
              FROM crm.Grievance g LEFT JOIN pat.Patient p ON p.PatientId = g.PatientId LEFT JOIN core.Department dp ON dp.DepartmentId = g.DepartmentId
              LEFT JOIN sec.AppUser u ON u.UserId = g.OwnerUserId LEFT JOIN core.LookupValue cv ON cv.TypeCode = 'CRM_GRV_CAT' AND cv.Code = g.CategoryCode
             WHERE g.FacilityId = @f AND " + where + @" AND (@category IS NULL OR g.CategoryCode = @category)
               AND (@q IS NULL OR g.GrievanceNo LIKE @like OR g.ComplainantName LIKE @like OR g.Mobile LIKE @like OR p.Uhid LIKE @like OR g.Subject LIKE @like)
             ORDER BY CASE WHEN g.Status IN ('OPEN', 'IN_PROGRESS') THEN 0 ELSE 1 END, CASE g.Severity WHEN 'CRITICAL' THEN 0 WHEN 'HIGH' THEN 1 WHEN 'MEDIUM' THEN 2 ELSE 3 END, g.DueAt",
            new { f = who.FacilityId, me, q, like = "%" + q + "%", category });
        var counts = await c.QuerySingleAsync(@"SELECT SUM(CASE WHEN Status IN ('OPEN', 'IN_PROGRESS') THEN 1 ELSE 0 END) AS [open],
                SUM(CASE WHEN Status IN ('OPEN', 'IN_PROGRESS') AND DueAt < SYSUTCDATETIME() THEN 1 ELSE 0 END) AS late,
                SUM(CASE WHEN Status IN ('OPEN', 'IN_PROGRESS') AND OwnerUserId = @me THEN 1 ELSE 0 END) AS mine,
                SUM(CASE WHEN Status = 'RESOLVED' THEN 1 ELSE 0 END) AS resolved FROM crm.Grievance WHERE FacilityId = @f", new { f = who.FacilityId, me });
        var cats = await c.QueryAsync("SELECT Code AS code, Name AS name FROM core.LookupValue WHERE TypeCode = 'CRM_GRV_CAT' AND IsActive = 1 ORDER BY SortOrder, Name");
        var deps = await c.QueryAsync("SELECT DepartmentId AS id, Name AS name FROM core.Department WHERE FacilityId = @f AND IsActive = 1 ORDER BY Name", new { f = who.FacilityId });
        return new { rows, counts, me, categories = cats, departments = deps, sources = GrvSources.Select(s => new { code = s.Key, name = s.Value }) };
    }

    public async Task<object> GrievanceAsync(HrCaller who, long id)
    {
        await using var c = await _db.OpenAsync();
        await GrievanceSyncAsync(c, who.FacilityId);
        var g = await c.QuerySingleOrDefaultAsync(@"SELECT g.GrievanceId AS id, g.GrievanceNo AS no, g.Source AS source, g.FeedbackId AS feedbackId, fb.FeedbackNo AS feedbackNo, g.ComplainantName AS complainant,
                g.Mobile AS mobile, g.Relation AS relation, p.Uhid AS uhid, CONCAT(p.FirstName, ' ' + p.LastName) AS patientName, g.CategoryCode AS categoryCode, cv.Name AS categoryName,
                g.DepartmentId AS departmentId, dp.Name AS departmentName, g.Severity AS severity, g.Subject AS subject, g.Description AS description, g.OwnerUserId AS ownerUserId,
                u.DisplayName AS ownerName, g.Status AS status, g.DueAt AS dueAt, g.EscalationLevel AS escalationLevel, g.RootCause AS rootCause, g.ActionTaken AS actionTaken,
                g.Resolution AS resolution, g.ResolvedAt AS resolvedAt, g.ResolvedBy AS resolvedBy, g.Satisfied AS satisfied, g.ClosedAt AS closedAt, g.ClosedBy AS closedBy,
                g.CreatedAt AS createdAt, g.CreatedBy AS createdBy
              FROM crm.Grievance g LEFT JOIN pat.Patient p ON p.PatientId = g.PatientId LEFT JOIN core.Department dp ON dp.DepartmentId = g.DepartmentId
              LEFT JOIN sec.AppUser u ON u.UserId = g.OwnerUserId LEFT JOIN core.LookupValue cv ON cv.TypeCode = 'CRM_GRV_CAT' AND cv.Code = g.CategoryCode
              LEFT JOIN crm.Feedback fb ON fb.FeedbackId = g.FeedbackId WHERE g.GrievanceId = @id AND g.FacilityId = @f", new { id, f = who.FacilityId })
            ?? throw new NotFound("No such complaint");
        var notes = await c.QueryAsync(@"SELECT n.Kind AS kind, n.Text AS text, n.At AS at, n.ByUser AS byUser, u.DisplayName AS byName FROM crm.GrievanceNote n LEFT JOIN sec.AppUser u ON u.Username = n.ByUser
              WHERE n.GrievanceId = @id ORDER BY n.At, n.NoteId", new { id });
        return new { grievance = g, notes };
    }

    public async Task<object> SaveGrievanceAsync(HrCaller who, long? id, GrievanceInput b)
    {
        var errors = new Dictionary<string, string[]>();
        var source = (Clean(b.Source, 8) ?? "WALK_IN").ToUpperInvariant();
        if (!GrvSources.ContainsKey(source) || (source == "FEEDBACK" && id is null)) errors["source"] = new[] { "Choose how the complaint came in" };
        var name = Clean(b.ComplainantName, 120);
        var sev = (Clean(b.Severity, 8) ?? "MEDIUM").ToUpperInvariant();
        if (!SlaHours.ContainsKey(sev)) errors["severity"] = new[] { "Choose low, medium, high or critical" };
        var subject = Clean(b.Subject, 150);
        if (subject is null) errors["subject"] = new[] { "Write what the complaint is about, in a line" };
        var cat = Clean(b.CategoryCode, 20)?.ToUpperInvariant();
        if (cat is null) errors["categoryCode"] = new[] { "Choose the category" };
        var mobile = Clean(b.Mobile, 15);
        if (mobile is not null && !MobileRx().IsMatch(mobile)) errors["mobile"] = new[] { "Enter a 10-digit mobile number" };
        if (errors.Count > 0) throw new ValidationFailed(errors);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = 'CRM_GRV_CAT' AND Code = @cat", new { cat }, tx) == 0) throw Invalid("categoryCode", "Choose the category");
        if (b.DepartmentId is { } did && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE DepartmentId = @did AND FacilityId = @f", new { did, f = who.FacilityId }, tx) == 0)
            throw Invalid("departmentId", "Choose the department from the list");
        await CheckUser(c, tx, b.OwnerUserId, "ownerUserId");
        long? pid = null; string? pname = null; string? pmob = null;
        if (!string.IsNullOrWhiteSpace(b.Uhid)) { var p = await PatientAsync(c, tx, b.Uhid, who); pid = p.Id; pname = p.Name; pmob = p.Mobile; }
        name ??= pname;
        if (name is null) throw Invalid("complainantName", "Enter who is complaining, or the patient's UHID");
        mobile ??= pmob;
        long gid;
        if (id is null)
        {
            var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, who.FacilityId, "CRMGRV");
            gid = await c.ExecuteScalarAsync<long>(@"INSERT crm.Grievance (FacilityId, GrievanceNo, Source, PatientId, ComplainantName, Mobile, Relation, CategoryCode, DepartmentId, Severity, Subject,
                    Description, OwnerUserId, DueAt, CreatedBy) OUTPUT INSERTED.GrievanceId
                VALUES (@f, @no, @source, @pid, @name, @mobile, @rel, @cat, @dep, @sev, @subject, @desc, @owner, DATEADD(hour, @h, SYSUTCDATETIME()), @by)",
                new { f = who.FacilityId, no, source, pid, name, mobile, rel = Clean(b.Relation, 40), cat, dep = b.DepartmentId, sev, subject, desc = Clean(b.Description, 2000),
                      owner = b.OwnerUserId, h = SlaHours[sev], by = who.Username }, tx);
            await GNote(c, tx, gid, "CREATE", $"Raised ({GrvSources[source].ToLowerInvariant()}), severity {sev.ToLowerInvariant()}", who.Username);
        }
        else
        {
            gid = id.Value;
            var cur = await c.QuerySingleOrDefaultAsync<(string Status, string Severity, DateTime CreatedAt)>("SELECT Status, Severity, CreatedAt FROM crm.Grievance WITH (UPDLOCK) WHERE GrievanceId = @gid AND FacilityId = @f",
                new { gid, f = who.FacilityId }, tx);
            if (cur.Status is null) throw new NotFound("No such complaint");
            if (cur.Status is "CLOSED" or "REJECTED") throw new OpdConflict("This complaint is closed.");
            await c.ExecuteAsync(@"UPDATE crm.Grievance SET PatientId = ISNULL(@pid, PatientId), ComplainantName = @name, Mobile = @mobile, Relation = @rel, CategoryCode = @cat, DepartmentId = @dep,
                    Severity = @sev, Subject = @subject, Description = @desc, DueAt = CASE WHEN @sev <> Severity THEN DATEADD(hour, @h, CreatedAt) ELSE DueAt END,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE GrievanceId = @gid",
                new { pid, name, mobile, rel = Clean(b.Relation, 40), cat, dep = b.DepartmentId, sev, subject, desc = Clean(b.Description, 2000), h = SlaHours[sev], by = who.Username, gid }, tx);
            if (cur.Severity != sev) await GNote(c, tx, gid, "NOTE", $"Severity changed from {cur.Severity.ToLowerInvariant()} to {sev.ToLowerInvariant()}", who.Username);
        }
        await tx.CommitAsync();
        return new { id = gid };
    }

    /// <summary>note, call, assign, start, resolve, close, reopen, reject.</summary>
    public async Task GrievanceActAsync(HrCaller who, long id, string act, GrievanceActInput b)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var g = await c.QuerySingleOrDefaultAsync<(string Status, int? Owner, string Severity)>("SELECT Status, OwnerUserId, Severity FROM crm.Grievance WITH (UPDLOCK) WHERE GrievanceId = @id AND FacilityId = @f",
            new { id, f = who.FacilityId }, tx);
        if (g.Status is null) throw new NotFound("No such complaint");
        var me = await MyUserId(c, tx, who.Username);
        var text = Clean(b.Text, 1000);
        var open = g.Status is "OPEN" or "IN_PROGRESS";
        switch (act)
        {
            case "note":
            case "call":
                if (text is null) throw Invalid("text", act == "call" ? "Write what was said on the call" : "Write the note");
                await GNote(c, tx, id, act.ToUpperInvariant(), text, who.Username);
                if (act == "call" && g.Status == "OPEN")
                {
                    await c.ExecuteAsync("UPDATE crm.Grievance SET Status = 'IN_PROGRESS' WHERE GrievanceId = @id", new { id }, tx);
                    await GNote(c, tx, id, "STATUS", "In progress", who.Username);
                }
                break;
            case "assign":
                if (!open) throw new OpdConflict("This complaint is not open.");
                if (!who.Can("crm.manage") && !(b.OwnerUserId == me && g.Owner is null)) throw new Forbidden("Only a CRM manager gives complaints to people; you can take one nobody has.");
                await CheckUser(c, tx, b.OwnerUserId, "ownerUserId");
                var on = b.OwnerUserId is { } u ? await c.ExecuteScalarAsync<string>("SELECT DisplayName FROM sec.AppUser WHERE UserId = @u", new { u }, tx) : null;
                await c.ExecuteAsync("UPDATE crm.Grievance SET OwnerUserId = @o, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE GrievanceId = @id", new { o = b.OwnerUserId, by = who.Username, id }, tx);
                await GNote(c, tx, id, "ASSIGN", on is null ? "Not given to anyone" : "Given to " + on, who.Username);
                break;
            case "start":
                if (g.Status != "OPEN") throw new OpdConflict("Only an open complaint can be started.");
                await c.ExecuteAsync("UPDATE crm.Grievance SET Status = 'IN_PROGRESS', OwnerUserId = ISNULL(OwnerUserId, @me) WHERE GrievanceId = @id", new { id, me }, tx);
                await GNote(c, tx, id, "STATUS", "In progress", who.Username);
                break;
            case "resolve":
                if (!open) throw new OpdConflict("Only an open complaint can be resolved.");
                var res = Clean(b.Resolution, 1000) ?? throw Invalid("resolution", "Write how it was resolved");
                if (g.Severity is "HIGH" or "CRITICAL" && Clean(b.RootCause, 1000) is null) throw Invalid("rootCause", "A high or critical complaint needs its root cause");
                await c.ExecuteAsync(@"UPDATE crm.Grievance SET Status = 'RESOLVED', Resolution = @res, RootCause = ISNULL(@rc, RootCause), ActionTaken = ISNULL(@act, ActionTaken),
                        ResolvedAt = SYSUTCDATETIME(), ResolvedBy = @by WHERE GrievanceId = @id", new { res, rc = Clean(b.RootCause, 1000), act = Clean(b.ActionTaken, 1000), by = who.Username, id }, tx);
                await GNote(c, tx, id, "STATUS", "Resolved: " + res, who.Username);
                break;
            case "close":
                if (g.Status != "RESOLVED") throw new OpdConflict("A complaint is closed after it is resolved and the complainant has been told.");
                if (b.Satisfied is null) throw Invalid("satisfied", "Say whether the complainant is satisfied");
                await c.ExecuteAsync("UPDATE crm.Grievance SET Status = 'CLOSED', Satisfied = @s, ClosedAt = SYSUTCDATETIME(), ClosedBy = @by WHERE GrievanceId = @id", new { s = b.Satisfied, by = who.Username, id }, tx);
                await GNote(c, tx, id, "STATUS", "Closed: complainant " + (b.Satisfied == true ? "satisfied" : "not satisfied") + (text is null ? "" : " — " + text), who.Username);
                break;
            case "reopen":
                if (g.Status is not ("RESOLVED" or "CLOSED")) throw new OpdConflict("Only a resolved or closed complaint can be reopened.");
                if (text is null) throw Invalid("text", "Say why it is reopened");
                await c.ExecuteAsync(@"UPDATE crm.Grievance SET Status = 'IN_PROGRESS', ClosedAt = NULL, ClosedBy = NULL, Satisfied = NULL, ResolvedAt = NULL, ResolvedBy = NULL,
                        DueAt = CASE WHEN DueAt < DATEADD(hour, 24, SYSUTCDATETIME()) THEN DATEADD(hour, 24, SYSUTCDATETIME()) ELSE DueAt END WHERE GrievanceId = @id", new { id }, tx);
                await GNote(c, tx, id, "STATUS", "Reopened: " + text, who.Username);
                break;
            case "reject":
                if (!open) throw new OpdConflict("Only an open complaint can be rejected.");
                if (!who.Can("crm.manage")) throw new Forbidden("Only a CRM manager rejects a complaint.");
                if (text is null) throw Invalid("text", "Say why it is not a complaint to act on");
                await c.ExecuteAsync("UPDATE crm.Grievance SET Status = 'REJECTED', ClosedAt = SYSUTCDATETIME(), ClosedBy = @by WHERE GrievanceId = @id", new { by = who.Username, id }, tx);
                await GNote(c, tx, id, "STATUS", "Rejected: " + text, who.Username);
                break;
            default: throw Invalid("act", "Unknown action");
        }
        await c.ExecuteAsync("UPDATE crm.Grievance SET UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE GrievanceId = @id", new { by = who.Username, id }, tx);
        await tx.CommitAsync();
    }

    /* ================================================================ dashboard */

    public async Task<object> FeedbackDashboardAsync(HrCaller who, DateOnly? from, DateOnly? to)
    {
        var f0 = from ?? TodayIst.AddDays(-29); var t0 = to ?? TodayIst;
        if (t0 < f0) throw Invalid("to", "The end date is before the start");
        await using var c = await _db.OpenAsync();
        await GrievanceSyncAsync(c, who.FacilityId);
        var p = new { f = who.FacilityId, a = D(f0).AddMinutes(-330), b = D(t0.AddDays(1)).AddMinutes(-330) };
        const string Nps = "CAST(ROUND(100.0 * (SUM(CASE WHEN x.Nps >= 9 THEN 1 ELSE 0 END) - SUM(CASE WHEN x.Nps <= 6 THEN 1 ELSE 0 END)) / NULLIF(COUNT(*), 0), 1) AS decimal(5,1))";
        const string In = "x.FacilityId = @f AND x.CreatedAt >= @a AND x.CreatedAt < @b";
        var totals = await c.QuerySingleAsync($@"SELECT COUNT(*) AS n, {Nps} AS nps, SUM(CASE WHEN x.Nps >= 9 THEN 1 ELSE 0 END) AS promoters, SUM(CASE WHEN x.Nps BETWEEN 7 AND 8 THEN 1 ELSE 0 END) AS passives,
                SUM(CASE WHEN x.Nps <= 6 THEN 1 ELSE 0 END) AS detractors, CAST(AVG(x.AvgRating) AS decimal(3,2)) AS avgRating,
                SUM(CASE WHEN x.Kind = 'OP' THEN 1 ELSE 0 END) AS op, SUM(CASE WHEN x.Kind = 'IP' THEN 1 ELSE 0 END) AS ip, SUM(CASE WHEN x.Channel = 'LINK' THEN 1 ELSE 0 END) AS byLink
              FROM crm.Feedback x WHERE {In}", p);
        var byKind = await c.QueryAsync($"SELECT x.Kind AS kind, COUNT(*) AS n, {Nps} AS nps FROM crm.Feedback x WHERE {In} GROUP BY x.Kind", p);
        var byDept = await c.QueryAsync($@"SELECT ISNULL(dp.Name, N'Not known') AS name, COUNT(*) AS n, {Nps} AS nps, CAST(AVG(x.AvgRating) AS decimal(3,2)) AS avgRating
              FROM crm.Feedback x LEFT JOIN core.Department dp ON dp.DepartmentId = x.DepartmentId WHERE {In} GROUP BY dp.Name ORDER BY COUNT(*) DESC", p);
        var byDoctor = await c.QueryAsync($@"SELECT TOP 20 CONCAT('Dr ', d.FullName) AS name, COUNT(*) AS n, {Nps} AS nps, CAST(AVG(x.AvgRating) AS decimal(3,2)) AS avgRating
              FROM crm.Feedback x JOIN opd.Doctor d ON d.DoctorId = x.DoctorId WHERE {In} GROUP BY d.FullName HAVING COUNT(*) >= 1 ORDER BY COUNT(*) DESC", p);
        var byArea = await c.QueryAsync($@"SELECT q.Area AS area, x.Kind AS kind, COUNT(*) AS n, CAST(AVG(CAST(a.Rating AS decimal(4,2))) AS decimal(3,2)) AS avgRating,
                SUM(CASE WHEN a.Rating <= 2 THEN 1 ELSE 0 END) AS poor
              FROM crm.FeedbackAnswer a JOIN crm.FeedbackQuestion q ON q.QuestionId = a.QuestionId JOIN crm.Feedback x ON x.FeedbackId = a.FeedbackId
             WHERE {In} AND a.Rating IS NOT NULL GROUP BY q.Area, x.Kind ORDER BY AVG(CAST(a.Rating AS decimal(4,2)))", p);
        var byMonth = await c.QueryAsync($@"SELECT FORMAT(DATEADD(minute, 330, x.CreatedAt), 'yyyy-MM') AS month, COUNT(*) AS n, {Nps} AS nps
              FROM crm.Feedback x WHERE x.FacilityId = @f AND x.CreatedAt >= DATEADD(month, -11, @a) AND x.CreatedAt < @b GROUP BY FORMAT(DATEADD(minute, 330, x.CreatedAt), 'yyyy-MM') ORDER BY month", p);
        var comments = await c.QueryAsync($@"SELECT TOP 30 x.FeedbackId AS id, x.FeedbackNo AS no, x.Nps AS nps, x.Kind AS kind, x.Comments AS comments, x.CreatedAt AS createdAt
              FROM crm.Feedback x WHERE {In} AND x.Comments IS NOT NULL ORDER BY x.CreatedAt DESC", p);
        var grv = await c.QuerySingleAsync(@"SELECT COUNT(*) AS raised, SUM(CASE WHEN g.Status IN ('OPEN', 'IN_PROGRESS') THEN 1 ELSE 0 END) AS [open],
                SUM(CASE WHEN g.Status IN ('OPEN', 'IN_PROGRESS') AND g.DueAt < SYSUTCDATETIME() THEN 1 ELSE 0 END) AS late,
                SUM(CASE WHEN g.ResolvedAt IS NOT NULL THEN 1 ELSE 0 END) AS resolved,
                SUM(CASE WHEN g.ResolvedAt IS NOT NULL AND g.ResolvedAt <= g.DueAt THEN 1 ELSE 0 END) AS inTime,
                AVG(CASE WHEN g.ResolvedAt IS NOT NULL THEN DATEDIFF(minute, g.CreatedAt, g.ResolvedAt) / 60.0 END) AS hoursToResolve,
                SUM(CASE WHEN g.Satisfied = 1 THEN 1 ELSE 0 END) AS satisfied, SUM(CASE WHEN g.Satisfied IS NOT NULL THEN 1 ELSE 0 END) AS asked,
                SUM(CASE WHEN g.Source = 'FEEDBACK' THEN 1 ELSE 0 END) AS fromFeedback
              FROM crm.Grievance g WHERE g.FacilityId = @f AND g.CreatedAt >= @a AND g.CreatedAt < @b", p);
        var grvByCat = await c.QueryAsync(@"SELECT ISNULL(cv.Name, g.CategoryCode) AS name, COUNT(*) AS n, SUM(CASE WHEN g.Status IN ('OPEN', 'IN_PROGRESS') THEN 1 ELSE 0 END) AS [open]
              FROM crm.Grievance g LEFT JOIN core.LookupValue cv ON cv.TypeCode = 'CRM_GRV_CAT' AND cv.Code = g.CategoryCode
             WHERE g.FacilityId = @f AND g.CreatedAt >= @a AND g.CreatedAt < @b GROUP BY cv.Name, g.CategoryCode ORDER BY COUNT(*) DESC", p);
        var grvByDept = await c.QueryAsync(@"SELECT ISNULL(dp.Name, N'Not given') AS name, COUNT(*) AS n FROM crm.Grievance g LEFT JOIN core.Department dp ON dp.DepartmentId = g.DepartmentId
             WHERE g.FacilityId = @f AND g.CreatedAt >= @a AND g.CreatedAt < @b GROUP BY dp.Name ORDER BY COUNT(*) DESC", p);
        return new { from = f0, to = t0, totals, byKind, byDept, byDoctor, byArea = byArea.Select(r => new { r.area, areaName = Areas.GetValueOrDefault((string)r.area, (string)r.area), r.kind, r.n, r.avgRating, r.poor }),
                     byMonth, comments, grievances = grv, grvByCat, grvByDept };
    }
}
