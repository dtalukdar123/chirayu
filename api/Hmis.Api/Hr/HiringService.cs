using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Hmis.Api.Staff;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Hr;

/// <summary>
/// HRMS part 1 — hiring (change 081).
/// Requisition: raised by a department (hr.hiring.request), checked by HR (hr.hiring.manage), approved by the CEO (hr.hiring.approve).
/// Opening: made by HR, from an approved requisition or directly; shown on the careers page when published.
/// Application: one candidate for one opening. Stages: APPLIED → SHORTLISTED → INTERVIEW (HOD, then HR, then CEO) → SELECTED
/// → OFFERED (letter of intent) → ACCEPTED (by the candidate, on their own page, or recorded by HR) → JOINED (makes the employee).
/// Side stages: ON_HOLD, REJECTED, DECLINED (the candidate said no), WITHDRAWN.
/// </summary>
public sealed partial class HiringService
{
    private readonly Db _db;
    private readonly StaffService _staff;
    public HiringService(Db db, StaffService staff) { _db = db; _staff = staff; }

    public static readonly string[] Rounds = { "HOD", "HR", "CEO" };
    private const int MaxResume = 3 * 1024 * 1024, MaxDoc = 5 * 1024 * 1024;
    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        ["application/pdf"] = ".pdf", ["image/jpeg"] = ".jpg", ["image/png"] = ".png",
        ["application/msword"] = ".doc", ["application/vnd.openxmlformats-officedocument.wordprocessingml.document"] = ".docx"
    };

    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static DateOnly TodayIst => DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330));
    private static ValidationFailed Invalid(string field, string msg) => new(new() { [field] = new[] { msg } });
    private static string Fy(DateOnly d) { var y = d.Month >= 4 ? d.Year : d.Year - 1; return $"{y}-{(y + 1) % 100:D2}"; }
    [GeneratedRegex("^[6-9][0-9]{9}$")] private static partial Regex MobileRx();
    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")] private static partial Regex EmailRx();

    private static async Task<string> NextAsync(SqlConnection c, SqlTransaction tx, string kind, string prefix, bool yearly)
    {
        var period = yearly ? Fy(TodayIst) : "-";
        var dp = new DynamicParameters();
        dp.Add("@Kind", kind); dp.Add("@Period", period); dp.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
        await c.ExecuteAsync("fx.usp_NextNumber", dp, tx, commandType: CommandType.StoredProcedure);
        var n = dp.Get<int>("@Number");
        return yearly ? $"{prefix}/{period}/{n:D4}" : $"{prefix}{n:D5}";
    }
    private static (byte[] Data, string Type) File(string? dataUrl, int max, string field)
    {
        var m = Regex.Match(dataUrl ?? "", @"^data:([\w.+/-]+);base64,(.+)$", RegexOptions.Singleline);
        if (!m.Success) throw Invalid(field, "Attach the file");
        var type = m.Groups[1].Value.ToLowerInvariant();
        if (!Types.ContainsKey(type)) throw Invalid(field, "Attach a PDF, Word file or a photo (JPG or PNG)");
        byte[] data;
        try { data = Convert.FromBase64String(m.Groups[2].Value); } catch { throw Invalid(field, "The file could not be read"); }
        if (data.Length == 0) throw Invalid(field, "The file is empty");
        if (data.Length > max) throw Invalid(field, $"The file is larger than {max / 1024 / 1024} MB");
        // the content must be what it claims to be
        bool ok = type switch
        {
            "application/pdf" => data.Length > 4 && data[0] == 0x25 && data[1] == 0x50 && data[2] == 0x44 && data[3] == 0x46,
            "image/jpeg" => data.Length > 3 && data[0] == 0xFF && data[1] == 0xD8,
            "image/png" => data.Length > 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47,
            "application/msword" => data.Length > 8 && data[0] == 0xD0 && data[1] == 0xCF,
            _ => data.Length > 4 && data[0] == 0x50 && data[1] == 0x4B
        };
        if (!ok) throw Invalid(field, "The file is not what its name says");
        return (data, type);
    }
    private static string SafeName(string? name, string type, string fallback)
    {
        var n = Regex.Replace(Clean(name, 150) ?? fallback, @"[^\w\-. ()]+", "_");
        return Path.GetExtension(n).Length is > 1 and <= 5 ? n : n + Types[type];
    }
    private static async Task LogAsync(SqlConnection c, SqlTransaction? tx, int appId, string by, string action, string? note = null) =>
        await c.ExecuteAsync("INSERT hr.ApplicationLog (ApplicationId, DoneBy, Action, Note) VALUES (@appId, @by, @action, @note)", new { appId, by, action, note = Clean(note, 1000) }, tx);
    private static async Task<string?> LookupAsync(SqlConnection c, SqlTransaction? tx, string type, string? code, string field, bool required = false)
    {
        if (string.IsNullOrWhiteSpace(code)) { if (required) throw Invalid(field, "Choose one"); return null; }
        var ok = await c.ExecuteScalarAsync<string?>("SELECT Code FROM core.LookupValue WHERE TypeCode = @type AND Code = @code AND IsActive = 1", new { type, code = code.Trim() }, tx);
        return ok ?? throw Invalid(field, "Choose one from the list");
    }
    private static async Task DeptAsync(SqlConnection c, SqlTransaction? tx, int? id, string field = "departmentId")
    {
        if (id is null or 0 || await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE DepartmentId = @id AND IsActive = 1", new { id }, tx) == 0)
            throw Invalid(field, "Choose the department");
    }

    // ================================================================== summary (the module's task board)
    public async Task<HiringSummary> SummaryAsync(HrCaller who)
    {
        if (!who.Viewer) throw new Forbidden("You have no access to hiring.");
        await using var c = await _db.OpenAsync();
        var now = DateTime.UtcNow; var dayStart = now.AddMinutes(330).Date.AddMinutes(-330);
        return await c.QuerySingleAsync<HiringSummary>(@"
            SELECT (SELECT COUNT(*) FROM hr.Requisition WHERE FacilityId = @f AND Status = 'SUBMITTED') AS ReqToCheck,
                   (SELECT COUNT(*) FROM hr.Requisition WHERE FacilityId = @f AND Status = 'HR_OK') AS ReqToApprove,
                   (SELECT COUNT(*) FROM hr.Opening WHERE FacilityId = @f AND Status = 'OPEN') AS OpenOpenings,
                   (SELECT COUNT(*) FROM hr.Application WHERE FacilityId = @f AND Stage = 'APPLIED') AS NewApplications,
                   (SELECT COUNT(*) FROM hr.Interview i JOIN hr.Application a ON a.ApplicationId = i.ApplicationId WHERE a.FacilityId = @f AND i.Result = 'PENDING' AND i.ScheduledAt >= @dayStart AND i.ScheduledAt < DATEADD(day, 1, @dayStart)) AS InterviewsToday,
                   (SELECT COUNT(*) FROM hr.Interview i JOIN hr.Application a ON a.ApplicationId = i.ApplicationId WHERE a.FacilityId = @f AND i.Result = 'PENDING' AND i.InterviewerUser = @u) AS MyInterviews,
                   (SELECT COUNT(*) FROM hr.Application WHERE FacilityId = @f AND Stage = 'SELECTED') AS Selected,
                   (SELECT COUNT(*) FROM hr.Application WHERE FacilityId = @f AND Stage = 'OFFERED') AS AwaitingResponse,
                   (SELECT COUNT(*) FROM hr.ApplicationDoc d JOIN hr.Application a ON a.ApplicationId = d.ApplicationId WHERE a.FacilityId = @f AND d.Status = 'RECEIVED' AND a.Stage IN ('OFFERED', 'ACCEPTED')) AS DocsToCheck,
                   (SELECT COUNT(*) FROM hr.Application WHERE FacilityId = @f AND Stage = 'ACCEPTED' AND OfferJoiningDate <= DATEADD(day, 7, CAST(@today AS date))) AS JoiningThisWeek",
            new { f = who.FacilityId, u = who.Username, dayStart, today = TodayIst.ToDateTime(TimeOnly.MinValue) });
    }

    /// <summary>Users who can be named as interviewers (HR picks them).</summary>
    public async Task<IEnumerable<object>> UsersAsync(string? q, HrCaller who)
    {
        if (!who.Hr) throw new Forbidden("Only HR schedules interviews.");
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(@"SELECT TOP 30 u.Username AS username, u.DisplayName AS name FROM sec.AppUser u
             WHERE u.IsActive = 1 AND (@q = '' OR u.Username LIKE @like OR u.DisplayName LIKE @like) ORDER BY u.DisplayName", new { q = (q ?? "").Trim(), like = "%" + (q ?? "").Trim() + "%" });
    }

    // ================================================================== requisitions
    private const string ReqSql = @"
        SELECT r.RequisitionId AS Id, r.ReqNo, r.DepartmentId, d.Name AS Department, r.DesignationCode, dg.Name AS Designation, r.StaffCategoryCode, r.EmploymentTypeCode,
               r.Positions, r.Filled, r.Reason, r.ReplacesName, r.Qualification, r.Experience, r.SalaryFrom, r.SalaryTo, r.NeededBy, r.Justification, r.Status,
               r.RaisedBy, r.RaisedAt, r.HrBy, r.HrAt, r.HrNote, r.ApprovedBy, r.ApprovedAt, r.ApproveNote,
               (SELECT COUNT(*) FROM hr.Opening o WHERE o.RequisitionId = r.RequisitionId) AS Openings
          FROM hr.Requisition r JOIN core.Department d ON d.DepartmentId = r.DepartmentId
          LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = r.DesignationCode";

    public async Task<IEnumerable<RequisitionDto>> RequisitionsAsync(string? status, HrCaller who)
    {
        if (!who.Viewer) throw new Forbidden("You have no access to hiring.");
        await using var c = await _db.OpenAsync();
        var mineOnly = !(who.Hr || who.Approver || who.Can("hr.hiring.view"));
        var sql = ReqSql + " WHERE r.FacilityId = @f" + (string.IsNullOrWhiteSpace(status) ? "" : status == "OPEN" ? " AND r.Status IN ('SUBMITTED', 'HR_OK', 'APPROVED')" : " AND r.Status = @status")
                  + (mineOnly ? " AND r.RaisedBy = @u" : "") + " ORDER BY r.RaisedAt DESC";
        return await c.QueryAsync<RequisitionDto>(sql, new { f = who.FacilityId, status, u = who.Username });
    }
    private async Task<RequisitionDto> RequisitionAsync(SqlConnection c, SqlTransaction? tx, int id, int fac) =>
        await c.QuerySingleOrDefaultAsync<RequisitionDto>(ReqSql + " WHERE r.RequisitionId = @id AND r.FacilityId = @fac", new { id, fac }, tx)
        ?? throw new NotFound("No such requisition");

    public async Task<RequisitionDto> SaveRequisitionAsync(int? id, RequisitionEdit b, HrCaller who)
    {
        if (!who.Requester) throw new Forbidden("Your role cannot raise a manpower requisition.");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await DeptAsync(c, tx, b.DepartmentId);
        var desig = await LookupAsync(c, tx, "DESIGNATION", b.DesignationCode, "designationCode", true);
        var cat = await LookupAsync(c, tx, "STAFF_CAT", b.StaffCategoryCode, "staffCategoryCode");
        var type = await LookupAsync(c, tx, "EMP_TYPE", b.EmploymentTypeCode, "employmentTypeCode");
        var reason = (b.Reason ?? "NEW").Trim().ToUpperInvariant();
        if (reason is not ("NEW" or "REPLACEMENT" or "EXPANSION" or "TEMPORARY")) throw Invalid("reason", "Choose why the post is needed");
        if (b.Positions is null or < 1 or > 500) throw Invalid("positions", "Enter how many people are needed (1 to 500)");
        if (reason == "REPLACEMENT" && Clean(b.ReplacesName, 120) is null) throw Invalid("replacesName", "Name the person who is being replaced");
        if (b.SalaryFrom is < 0 || b.SalaryTo is < 0 || (b.SalaryFrom is { } a && b.SalaryTo is { } z && z < a)) throw Invalid("salaryTo", "The salary range is not right");
        if (Clean(b.Justification, 1000) is null) throw Invalid("justification", "Say why the post is needed");
        var p = new
        {
            dep = b.DepartmentId, desig, cat, type, pos = b.Positions, reason, rep = reason == "REPLACEMENT" ? Clean(b.ReplacesName, 120) : null,
            qual = Clean(b.Qualification, 300), exp = Clean(b.Experience, 120), sf = b.SalaryFrom, st = b.SalaryTo,
            need = b.NeededBy?.ToDateTime(TimeOnly.MinValue), just = Clean(b.Justification, 1000), by = who.Username, f = who.FacilityId
        };
        if (id is null)
        {
            var no = await NextAsync(c, tx, "HRREQ", "MRF", true);
            id = await c.ExecuteScalarAsync<int>(@"INSERT hr.Requisition (FacilityId, ReqNo, DepartmentId, DesignationCode, StaffCategoryCode, EmploymentTypeCode, Positions, Reason, ReplacesName,
                    Qualification, Experience, SalaryFrom, SalaryTo, NeededBy, Justification, Status, RaisedBy)
                OUTPUT INSERTED.RequisitionId
                VALUES (@f, @no, @dep, @desig, @cat, @type, @pos, @reason, @rep, @qual, @exp, @sf, @st, @need, @just, 'SUBMITTED', @by)",
                new { p.f, no, p.dep, p.desig, p.cat, p.type, p.pos, p.reason, p.rep, p.qual, p.exp, p.sf, p.st, p.need, p.just, p.by }, tx);
        }
        else
        {
            var cur = await RequisitionAsync(c, tx, id.Value, who.FacilityId);
            if (cur.Status is not ("SUBMITTED" or "HR_OK")) throw new Forbidden("This requisition is already decided and cannot be changed.");
            if (!(who.Hr || who.Admin) && cur.RaisedBy != who.Username) throw new Forbidden("Only the person who raised it, or HR, can change it.");
            await c.ExecuteAsync(@"UPDATE hr.Requisition SET DepartmentId = @dep, DesignationCode = @desig, StaffCategoryCode = @cat, EmploymentTypeCode = @type, Positions = @pos,
                    Reason = @reason, ReplacesName = @rep, Qualification = @qual, Experience = @exp, SalaryFrom = @sf, SalaryTo = @st, NeededBy = @need, Justification = @just,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE RequisitionId = @id",
                new { p.dep, p.desig, p.cat, p.type, p.pos, p.reason, p.rep, p.qual, p.exp, p.sf, p.st, p.need, p.just, p.by, id }, tx);
        }
        var r = await RequisitionAsync(c, tx, id.Value, who.FacilityId);
        await tx.CommitAsync();
        return r;
    }

    public async Task<RequisitionDto> RequisitionActionAsync(int id, RequisitionAction b, HrCaller who)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var r = await RequisitionAsync(c, tx, id, who.FacilityId);
        var action = (b.Action ?? "").Trim().ToLowerInvariant();
        var note = Clean(b.Note, 500);
        switch (action)
        {
            case "hr-ok":
                if (!who.Hr) throw new Forbidden("Only HR checks requisitions.");
                if (r.Status != "SUBMITTED") throw new Forbidden("HR has already dealt with this requisition.");
                await c.ExecuteAsync("UPDATE hr.Requisition SET Status = 'HR_OK', HrBy = @u, HrAt = SYSUTCDATETIME(), HrNote = @note WHERE RequisitionId = @id", new { u = who.Username, note, id }, tx);
                break;
            case "approve":
                if (!who.Approver) throw new Forbidden("Only the approver (CEO) approves requisitions.");
                if (r.Status is not ("HR_OK" or "SUBMITTED")) throw new Forbidden("This requisition is not waiting for approval.");
                if (r.Status == "SUBMITTED" && !who.Admin) throw new Forbidden("HR checks it first.");
                await c.ExecuteAsync("UPDATE hr.Requisition SET Status = 'APPROVED', ApprovedBy = @u, ApprovedAt = SYSUTCDATETIME(), ApproveNote = @note WHERE RequisitionId = @id", new { u = who.Username, note, id }, tx);
                break;
            case "reject":
                if (!(r.Status == "SUBMITTED" && who.Hr) && !(r.Status is "SUBMITTED" or "HR_OK" && who.Approver)) throw new Forbidden("You cannot turn this requisition down now.");
                if (note is null) throw Invalid("note", "Say why it is turned down");
                await c.ExecuteAsync(r.Status == "SUBMITTED" && who.Hr && !who.Approver
                    ? "UPDATE hr.Requisition SET Status = 'REJECTED', HrBy = @u, HrAt = SYSUTCDATETIME(), HrNote = @note WHERE RequisitionId = @id"
                    : "UPDATE hr.Requisition SET Status = 'REJECTED', ApprovedBy = @u, ApprovedAt = SYSUTCDATETIME(), ApproveNote = @note WHERE RequisitionId = @id", new { u = who.Username, note, id }, tx);
                break;
            case "cancel":
                if (r.Status is "FILLED" or "CANCELLED" or "REJECTED") throw new Forbidden("This requisition is already closed.");
                if (!(who.Hr || r.RaisedBy == who.Username)) throw new Forbidden("Only the person who raised it, or HR, can cancel it.");
                await c.ExecuteAsync("UPDATE hr.Requisition SET Status = 'CANCELLED', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, HrNote = COALESCE(@note, HrNote) WHERE RequisitionId = @id", new { u = who.Username, note, id }, tx);
                break;
            default: throw Invalid("action", "Unknown action");
        }
        var res = await RequisitionAsync(c, tx, id, who.FacilityId);
        await tx.CommitAsync();
        return res;
    }

    // ================================================================== openings
    private const string OpenSql = @"
        SELECT o.OpeningId AS Id, o.Code, o.RequisitionId, r.ReqNo, o.Title, o.DepartmentId, d.Name AS Department, o.DesignationCode, dg.Name AS Designation,
               o.StaffCategoryCode, o.EmploymentTypeCode, o.Positions, o.Location, o.Description, o.Requirements, o.SalaryText, o.ClosesOn,
               o.IsPublished AS Published, o.Status, o.CreatedAt,
               (SELECT COUNT(*) FROM hr.Application a WHERE a.OpeningId = o.OpeningId) AS Applications,
               (SELECT COUNT(*) FROM hr.Application a WHERE a.OpeningId = o.OpeningId AND a.Stage IN ('APPLIED', 'SHORTLISTED', 'INTERVIEW', 'SELECTED', 'OFFERED', 'ACCEPTED', 'ON_HOLD')) AS InProcess,
               (SELECT COUNT(*) FROM hr.Application a WHERE a.OpeningId = o.OpeningId AND a.Stage = 'JOINED') AS Joined
          FROM hr.Opening o JOIN core.Department d ON d.DepartmentId = o.DepartmentId
          LEFT JOIN hr.Requisition r ON r.RequisitionId = o.RequisitionId
          LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = o.DesignationCode";

    public async Task<IEnumerable<OpeningDto>> OpeningsAsync(string? status, HrCaller who)
    {
        if (!who.Viewer) throw new Forbidden("You have no access to hiring.");
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<OpeningDto>(OpenSql + " WHERE o.FacilityId = @f" + (string.IsNullOrWhiteSpace(status) ? "" : " AND o.Status = @status") + " ORDER BY CASE o.Status WHEN 'OPEN' THEN 0 WHEN 'HOLD' THEN 1 ELSE 2 END, o.CreatedAt DESC",
            new { f = who.FacilityId, status });
    }
    private static async Task<OpeningDto> OpeningAsync(SqlConnection c, SqlTransaction? tx, int id, int fac) =>
        await c.QuerySingleOrDefaultAsync<OpeningDto>(OpenSql + " WHERE o.OpeningId = @id AND o.FacilityId = @fac", new { id, fac }, tx) ?? throw new NotFound("No such opening");

    public async Task<OpeningDto> SaveOpeningAsync(int? id, OpeningEdit b, HrCaller who)
    {
        if (!who.Hr) throw new Forbidden("Only HR makes job openings.");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        if (b.RequisitionId is { } rid)
        {
            var r = await RequisitionAsync(c, tx, rid, who.FacilityId);
            if (r.Status != "APPROVED") throw Invalid("requisitionId", "The requisition is not approved yet");
        }
        await DeptAsync(c, tx, b.DepartmentId);
        var desig = await LookupAsync(c, tx, "DESIGNATION", b.DesignationCode, "designationCode", true);
        var cat = await LookupAsync(c, tx, "STAFF_CAT", b.StaffCategoryCode, "staffCategoryCode");
        var type = await LookupAsync(c, tx, "EMP_TYPE", b.EmploymentTypeCode, "employmentTypeCode");
        var title = Clean(b.Title, 150) ?? throw Invalid("title", "Enter the job title");
        if (b.Positions is null or < 1 or > 500) throw Invalid("positions", "Enter how many posts (1 to 500)");
        var status = (b.Status ?? "OPEN").Trim().ToUpperInvariant();
        if (status is not ("OPEN" or "HOLD" or "CLOSED")) throw Invalid("status", "Choose open, on hold or closed");
        var p = new
        {
            rid = b.RequisitionId, title, dep = b.DepartmentId, desig, cat, type, pos = b.Positions, loc = Clean(b.Location, 120), desc = Clean(b.Description, 4000),
            req = Clean(b.Requirements, 2000), sal = Clean(b.SalaryText, 120), closes = b.ClosesOn?.ToDateTime(TimeOnly.MinValue), pub = b.Published ?? false, status,
            by = who.Username, f = who.FacilityId
        };
        if (id is null)
        {
            var code = await NextAsync(c, tx, "HRJOB", "JOB", false);
            id = await c.ExecuteScalarAsync<int>(@"INSERT hr.Opening (FacilityId, Code, RequisitionId, Title, DepartmentId, DesignationCode, StaffCategoryCode, EmploymentTypeCode, Positions,
                    Location, Description, Requirements, SalaryText, ClosesOn, IsPublished, Status, CreatedBy)
                OUTPUT INSERTED.OpeningId
                VALUES (@f, @code, @rid, @title, @dep, @desig, @cat, @type, @pos, @loc, @desc, @req, @sal, @closes, @pub, @status, @by)",
                new { p.f, code, p.rid, p.title, p.dep, p.desig, p.cat, p.type, p.pos, p.loc, p.desc, p.req, p.sal, p.closes, p.pub, p.status, p.by }, tx);
        }
        else
        {
            await OpeningAsync(c, tx, id.Value, who.FacilityId);
            await c.ExecuteAsync(@"UPDATE hr.Opening SET RequisitionId = @rid, Title = @title, DepartmentId = @dep, DesignationCode = @desig, StaffCategoryCode = @cat, EmploymentTypeCode = @type,
                    Positions = @pos, Location = @loc, Description = @desc, Requirements = @req, SalaryText = @sal, ClosesOn = @closes, IsPublished = @pub, Status = @status,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE OpeningId = @id",
                new { p.rid, p.title, p.dep, p.desig, p.cat, p.type, p.pos, p.loc, p.desc, p.req, p.sal, p.closes, p.pub, p.status, p.by, id }, tx);
        }
        var o = await OpeningAsync(c, tx, id.Value, who.FacilityId);
        await tx.CommitAsync();
        return o;
    }

    /// <summary>The careers page: published, open openings that have not closed, in every unit.</summary>
    public async Task<IEnumerable<PublicOpeningDto>> PublicOpeningsAsync()
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<PublicOpeningDto>(@"
            SELECT o.Code, o.Title, d.Name AS Department, dg.Name AS Designation, et.Name AS EmploymentType, o.Positions, o.Location, fa.Name AS Unit,
                   o.Description, o.Requirements, o.SalaryText, o.ClosesOn
              FROM hr.Opening o JOIN core.Department d ON d.DepartmentId = o.DepartmentId JOIN core.Facility fa ON fa.FacilityId = o.FacilityId
              LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = o.DesignationCode
              LEFT JOIN core.LookupValue et ON et.TypeCode = 'EMP_TYPE' AND et.Code = o.EmploymentTypeCode
             WHERE o.Status = 'OPEN' AND o.IsPublished = 1 AND (o.ClosesOn IS NULL OR o.ClosesOn >= @today)
             ORDER BY o.CreatedAt DESC", new { today = TodayIst.ToDateTime(TimeOnly.MinValue) });
    }

    // ================================================================== applications
    private const string AppSql = @"
        SELECT a.ApplicationId AS Id, a.AppNo, a.OpeningId, o.Code AS OpeningCode, o.Title AS OpeningTitle, d.Name AS Department, a.CandidateId,
               c.Name, c.GenderCode AS Gender, c.Mobile, c.Email, c.City, c.Qualification, c.ExperienceYears, c.ExpectedCtc, a.Source, a.Stage, a.StageAt,
               CAST(a.Rating AS int) AS Rating, CAST(CASE WHEN a.ResumeData IS NULL THEN 0 ELSE 1 END AS bit) AS HasResume,
               n.Round AS NextRound, n.ScheduledAt AS NextAt, a.OfferJoiningDate, a.JoinedOn, a.CreatedAt
          FROM hr.Application a JOIN hr.Candidate c ON c.CandidateId = a.CandidateId JOIN hr.Opening o ON o.OpeningId = a.OpeningId
          JOIN core.Department d ON d.DepartmentId = o.DepartmentId
          OUTER APPLY (SELECT TOP 1 i.Round, i.ScheduledAt FROM hr.Interview i WHERE i.ApplicationId = a.ApplicationId AND i.Result = 'PENDING' ORDER BY i.ScheduledAt) n";

    public async Task<IEnumerable<ApplicationRow>> ApplicationsAsync(int? openingId, string? stage, string? q, HrCaller who)
    {
        if (!(who.Hr || who.Approver || who.Can("hr.hiring.view"))) throw new Forbidden("You have no access to candidates.");
        await using var c = await _db.OpenAsync();
        var where = new List<string> { "a.FacilityId = @f" };
        if (openingId is not null) where.Add("a.OpeningId = @openingId");
        if (!string.IsNullOrWhiteSpace(stage)) where.Add(stage == "ACTIVE" ? "a.Stage IN ('APPLIED', 'SHORTLISTED', 'INTERVIEW', 'SELECTED', 'OFFERED', 'ACCEPTED', 'ON_HOLD')" : "a.Stage = @stage");
        if (!string.IsNullOrWhiteSpace(q)) where.Add("(c.Name LIKE @like OR c.Mobile LIKE @like OR a.AppNo LIKE @like OR c.Email LIKE @like)");
        return await c.QueryAsync<ApplicationRow>(AppSql + " WHERE " + string.Join(" AND ", where) + " ORDER BY a.StageAt DESC",
            new { f = who.FacilityId, openingId, stage, like = "%" + (q ?? "").Trim() + "%" });
    }

    public async Task<ApplicationDto> ApplicationAsync(int id, HrCaller who)
    {
        await using var c = await _db.OpenAsync();
        var mine = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Interview WHERE ApplicationId = @id AND InterviewerUser = @u", new { id, u = who.Username });
        if (!(who.Hr || who.Approver || who.Can("hr.hiring.view") || mine > 0)) throw new Forbidden("You have no access to this candidate.");
        return await LoadAsync(c, null, id, who.FacilityId);
    }
    private static async Task<ApplicationDto> LoadAsync(SqlConnection c, SqlTransaction? tx, int id, int fac)
    {
        var row = await c.QuerySingleOrDefaultAsync<ApplicationRow>(AppSql + " WHERE a.ApplicationId = @id AND a.FacilityId = @fac", new { id, fac }, tx) ?? throw new NotFound("No such application");
        var dto = await c.QuerySingleAsync<ApplicationDto>(@"
            SELECT c.DateOfBirth AS Dob, c.CurrentEmployer, c.CurrentCtc, c.NoticeDays, a.ReferredBy, a.ScreenNote, a.ResumeName, a.PortalKey, a.OfferCtc, a.OfferDesignationCode,
                   a.OfferDepartmentId, a.ReportsToEmployeeId AS ReportsToId, LTRIM(CONCAT(e.FirstName, ' ', e.LastName)) AS ReportsToName, a.OfferNote, a.LoiNo, a.LoiAt,
                   a.Response, a.RespondedAt, a.ResponseNote, a.EmployeeId, je.EmpCode AS EmployeeCode, o.DepartmentId AS OpeningDepartmentId, o.DesignationCode AS OpeningDesignationCode,
                   o.StaffCategoryCode AS OpeningStaffCategory, o.EmploymentTypeCode AS OpeningEmploymentType
              FROM hr.Application a JOIN hr.Candidate c ON c.CandidateId = a.CandidateId JOIN hr.Opening o ON o.OpeningId = a.OpeningId
              LEFT JOIN hr.Employee e ON e.EmployeeId = a.ReportsToEmployeeId LEFT JOIN hr.Employee je ON je.EmployeeId = a.EmployeeId
             WHERE a.ApplicationId = @id", new { id }, tx);
        dto.Row = row;
        dto.Interviews = (await c.QueryAsync<InterviewDto>("SELECT InterviewId AS Id, ApplicationId, Round, ScheduledAt, Mode, Place, InterviewerUser, InterviewerName, Result, Scores, Remarks, DoneBy, DoneAt FROM hr.Interview WHERE ApplicationId = @id ORDER BY ScheduledAt", new { id }, tx)).ToList();
        dto.Docs = (await c.QueryAsync<DocDto>("SELECT DocId AS Id, DocTypeCode AS DocType, FileName, ContentType, DATALENGTH(Data) AS Size, UploadedAt, UploadedBy, Status, CheckedBy, Note FROM hr.ApplicationDoc WHERE ApplicationId = @id ORDER BY UploadedAt", new { id }, tx)).ToList();
        dto.Log = (await c.QueryAsync<LogDto>("SELECT At, DoneBy, Action, Note FROM hr.ApplicationLog WHERE ApplicationId = @id ORDER BY At DESC, LogId DESC", new { id }, tx)).ToList();
        return dto;
    }

    /// <summary>A new application: from the careers page (public: true) or entered by HR (walk-in, referral, consultant, campus).</summary>
    public async Task<(string AppNo, int Id)> ApplyAsync(ApplyInput b, bool publicPage, HrCaller? who)
    {
        if (!publicPage && !(who?.Hr ?? false)) throw new Forbidden("Only HR adds candidates.");
        if (publicPage && !string.IsNullOrEmpty(b.Website)) throw Invalid("form", "The form could not be sent");   // a field people never see: filled only by robots
        if (publicPage && b.Consent != true) throw Invalid("consent", "Tick the box to agree that the hospital may keep and use these details for hiring");
        var name = Clean(b.Name, 120) ?? throw Invalid("name", "Enter your full name");
        var mobile = new string((b.Mobile ?? "").Where(char.IsDigit).ToArray());
        if (mobile.Length == 12 && mobile.StartsWith("91")) mobile = mobile[2..];
        if (!MobileRx().IsMatch(mobile)) throw Invalid("mobile", "Enter a 10-digit mobile number");
        var email = Clean(b.Email, 120);
        if (email is not null && !EmailRx().IsMatch(email)) throw Invalid("email", "Enter a correct email address");
        if (publicPage && email is null) throw Invalid("email", "Enter your email address");
        if (b.Dob is { } dob && (dob > TodayIst.AddYears(-16) || dob < TodayIst.AddYears(-75))) throw Invalid("dob", "Check the date of birth");
        if (b.ExperienceYears is < 0 or > 60) throw Invalid("experienceYears", "Check the years of experience");
        if (b.CurrentCtc is < 0 || b.ExpectedCtc is < 0) throw Invalid("expectedCtc", "Check the salary");
        if (b.NoticeDays is < 0 or > 365) throw Invalid("noticeDays", "Check the notice period");
        (byte[] Data, string Type)? resume = null;
        if (!string.IsNullOrWhiteSpace(b.Resume)) resume = File(b.Resume, MaxResume, "resume");
        else if (publicPage) throw Invalid("resume", "Attach your CV (PDF or Word, up to 3 MB)");
        var source = publicPage ? "ONLINE" : (b.Source ?? "WALKIN").Trim().ToUpperInvariant();
        if (source is not ("ONLINE" or "WALKIN" or "REFERRAL" or "CONSULTANT" or "CAMPUS" or "OTHER")) throw Invalid("source", "Choose where the candidate came from");

        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var op = await c.QuerySingleOrDefaultAsync<(int Id, int FacilityId, string Status, bool IsPublished, DateTime? ClosesOn)>(
            "SELECT OpeningId, FacilityId, Status, IsPublished, CAST(ClosesOn AS datetime2) FROM hr.Opening WHERE " + (b.OpeningId is not null ? "OpeningId = @id" : "Code = @code"),
            new { id = b.OpeningId, code = Clean(b.OpeningCode, 20) }, tx);
        if (op.Id == 0) throw Invalid("opening", "Choose the job");
        if (!publicPage && op.FacilityId != who!.FacilityId) throw Invalid("opening", "Choose the job");
        if (publicPage && (op.Status != "OPEN" || !op.IsPublished || (op.ClosesOn is { } cl && DateOnly.FromDateTime(cl) < TodayIst))) throw Invalid("opening", "This job is no longer open for applications");
        if (!publicPage && op.Status == "CLOSED") throw Invalid("opening", "This opening is closed");

        // one candidate record per mobile number; details are brought up to date
        var cand = await c.ExecuteScalarAsync<int?>("SELECT TOP 1 CandidateId FROM hr.Candidate WHERE Mobile = @mobile ORDER BY CandidateId DESC", new { mobile }, tx);
        var cp = new
        {
            name, g = Clean(b.Gender, 20), dob = b.Dob?.ToDateTime(TimeOnly.MinValue), mobile, email, city = Clean(b.City, 80), qual = Clean(b.Qualification, 300),
            exp = b.ExperienceYears, emp = Clean(b.CurrentEmployer, 150), cur = b.CurrentCtc, expc = b.ExpectedCtc, notice = b.NoticeDays
        };
        if (cp.g is not null && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = 'GENDER' AND Code = @g", new { cp.g }, tx) == 0) throw Invalid("gender", "Choose the gender");
        if (cand is null)
            cand = await c.ExecuteScalarAsync<int>(@"INSERT hr.Candidate (Name, GenderCode, DateOfBirth, Mobile, Email, City, Qualification, ExperienceYears, CurrentEmployer, CurrentCtc, ExpectedCtc, NoticeDays)
                OUTPUT INSERTED.CandidateId VALUES (@name, @g, @dob, @mobile, @email, @city, @qual, @exp, @emp, @cur, @expc, @notice)", cp, tx);
        else
            await c.ExecuteAsync(@"UPDATE hr.Candidate SET Name = @name, GenderCode = COALESCE(@g, GenderCode), DateOfBirth = COALESCE(@dob, DateOfBirth), Email = COALESCE(@email, Email),
                    City = COALESCE(@city, City), Qualification = COALESCE(@qual, Qualification), ExperienceYears = COALESCE(@exp, ExperienceYears), CurrentEmployer = COALESCE(@emp, CurrentEmployer),
                    CurrentCtc = COALESCE(@cur, CurrentCtc), ExpectedCtc = COALESCE(@expc, ExpectedCtc), NoticeDays = COALESCE(@notice, NoticeDays), UpdatedAt = SYSUTCDATETIME()
                WHERE CandidateId = @id", new { cp.name, cp.g, cp.dob, cp.email, cp.city, cp.qual, cp.exp, cp.emp, cp.cur, cp.expc, cp.notice, id = cand }, tx);
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Application WHERE OpeningId = @o AND CandidateId = @cand", new { o = op.Id, cand }, tx) > 0)
            throw new OpdConflict(publicPage ? "You have already applied for this job with this mobile number. HR will contact you." : "This candidate has already applied for this opening.");
        var no = await NextAsync(c, tx, "HRAPP", "APP", true);
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var by = publicPage ? "careers-page" : who!.Username;
        var id = await c.ExecuteScalarAsync<int>(@"INSERT hr.Application (FacilityId, AppNo, OpeningId, CandidateId, Source, ReferredBy, Stage, ResumeName, ResumeType, ResumeData, PortalKey, CreatedBy)
            OUTPUT INSERTED.ApplicationId VALUES (@f, @no, @o, @cand, @source, @ref, 'APPLIED', @rn, @rt, @rd, @key, @by)",
            new { f = op.FacilityId, no, o = op.Id, cand, source, @ref = Clean(b.ReferredBy, 120), rn = resume is null ? null : SafeName(b.ResumeName, resume.Value.Type, "CV"),
                  rt = resume?.Type, rd = resume?.Data, key, by }, tx);
        await LogAsync(c, tx, id, by, publicPage ? "Applied on the careers page" : "Added by HR", source == "REFERRAL" ? "Referred by " + Clean(b.ReferredBy, 120) : null);
        await tx.CommitAsync();
        return (no, id);
    }

    public async Task<(byte[] Data, string Type, string Name)> ResumeAsync(int id, HrCaller who)
    {
        await ApplicationAsync(id, who);   // access check
        await using var c = await _db.OpenAsync();
        var r = await c.QuerySingleOrDefaultAsync<(byte[]? Data, string? Type, string? Name)>("SELECT ResumeData, ResumeType, ResumeName FROM hr.Application WHERE ApplicationId = @id", new { id });
        if (r.Data is null) throw new NotFound("No CV was attached");
        return (r.Data, r.Type!, r.Name ?? "CV");
    }

    /// <summary>Shortlist, put on hold, reject, mark withdrawn, or move back to applied; with a rating and a note.</summary>
    public async Task<ApplicationDto> StageAsync(int id, StageInput b, HrCaller who)
    {
        if (!who.Hr) throw new Forbidden("Only HR moves candidates between stages.");
        var to = (b.Stage ?? "").Trim().ToUpperInvariant();
        if (to is not ("APPLIED" or "SHORTLISTED" or "ON_HOLD" or "REJECTED" or "WITHDRAWN" or "SELECTED")) throw Invalid("stage", "Choose a stage");
        if (b.Rating is < 1 or > 5) throw Invalid("rating", "Rate from 1 to 5");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var a = await LoadAsync(c, tx, id, who.FacilityId);
        var from = a.Row.Stage;
        if (from is "JOINED") throw new Forbidden("This candidate has joined.");
        if (to == "SELECTED" && !(who.Approver || who.Admin)) throw new Forbidden("Only the approver (CEO) selects without an interview.");
        if (to is "REJECTED" or "WITHDRAWN" or "ON_HOLD" && Clean(b.Note, 1000) is null) throw Invalid("note", "Write the reason");
        if (from is "OFFERED" or "ACCEPTED" && to is not ("WITHDRAWN" or "REJECTED")) throw new Forbidden("The offer is out: the candidate can only withdraw or be rejected now.");
        await c.ExecuteAsync(@"UPDATE hr.Application SET Stage = @to, StageAt = CASE WHEN Stage = @to THEN StageAt ELSE SYSUTCDATETIME() END, Rating = COALESCE(@rating, Rating),
                ScreenNote = CASE WHEN @to IN ('APPLIED', 'SHORTLISTED') AND @note IS NOT NULL THEN @note ELSE ScreenNote END, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
            WHERE ApplicationId = @id", new { to, rating = b.Rating, note = Clean(b.Note, 1000), u = who.Username, id }, tx);
        // a candidate taken off the process has no interviews waiting
        if (to is "REJECTED" or "WITHDRAWN") await c.ExecuteAsync("UPDATE hr.Interview SET Result = 'NO_SHOW', Remarks = COALESCE(Remarks, N'Cancelled: candidate ' + LOWER(@to)), DoneBy = @u, DoneAt = SYSUTCDATETIME() WHERE ApplicationId = @id AND Result = 'PENDING'", new { id, to, u = who.Username }, tx);
        await LogAsync(c, tx, id, who.Username, from == to ? "Rated / noted" : $"{Stage(from)} → {Stage(to)}", b.Note);
        var res = await LoadAsync(c, tx, id, who.FacilityId);
        await tx.CommitAsync();
        return res;
    }
    private static string Stage(string s) => s switch
    {
        "APPLIED" => "Applied", "SHORTLISTED" => "Shortlisted", "INTERVIEW" => "Interview", "SELECTED" => "Selected", "OFFERED" => "LOI issued", "ACCEPTED" => "Offer accepted",
        "JOINED" => "Joined", "ON_HOLD" => "On hold", "REJECTED" => "Not selected", "DECLINED" => "Offer declined", "WITHDRAWN" => "Withdrawn", _ => s
    };

    // ================================================================== interviews
    public async Task<ApplicationDto> ScheduleAsync(ScheduleInput b, HrCaller who)
    {
        if (!who.Hr) throw new Forbidden("Only HR schedules interviews.");
        var round = (b.Round ?? "").Trim().ToUpperInvariant();
        if (!Rounds.Contains(round)) throw Invalid("round", "Choose the round: HOD, HR or CEO");
        var mode = (b.Mode ?? "IN_PERSON").Trim().ToUpperInvariant();
        if (mode is not ("IN_PERSON" or "VIDEO" or "PHONE")) throw Invalid("mode", "Choose in person, video or phone");
        if (b.At is null) throw Invalid("at", "Choose the date and time");
        var atUtc = DateTime.SpecifyKind(b.At.Value, DateTimeKind.Unspecified).AddMinutes(-330);   // the screen sends Indian time
        if (atUtc < DateTime.UtcNow.AddDays(-30)) throw Invalid("at", "Check the date");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var appId = b.ApplicationId ?? 0;
        var a = await LoadAsync(c, tx, appId, who.FacilityId);
        if (a.Row.Stage is not ("APPLIED" or "SHORTLISTED" or "INTERVIEW" or "ON_HOLD")) throw new Forbidden("Interviews are for candidates still in the process.");
        // HOD → HR → CEO: a round needs the one before it passed
        var idx = Array.IndexOf(Rounds, round);
        if (idx > 0 && !a.Interviews.Any(i => i.Round == Rounds[idx - 1] && i.Result == "PASS")) throw Invalid("round", $"The {Rounds[idx - 1]} round comes first");
        if (a.Interviews.Any(i => i.Round == round && i.Result is "PENDING" or "PASS")) throw Invalid("round", $"The {round} round is already {(a.Interviews.First(i => i.Round == round && i.Result is "PENDING" or "PASS").Result == "PASS" ? "passed" : "scheduled")}");
        string? user = Clean(b.InterviewerUser, 50), name = Clean(b.InterviewerName, 120);
        if (user is not null)
        {
            var u = await c.QuerySingleOrDefaultAsync<(string Username, string Name)>("SELECT Username, DisplayName FROM sec.AppUser WHERE Username = @user AND IsActive = 1", new { user }, tx);
            if (u.Username is null) throw Invalid("interviewerUser", "Choose the interviewer from the users");
            user = u.Username; name ??= u.Name;
        }
        if (name is null) throw Invalid("interviewerUser", "Choose the interviewer");
        await c.ExecuteAsync(@"INSERT hr.Interview (ApplicationId, Round, ScheduledAt, Mode, Place, InterviewerUser, InterviewerName, Result, CreatedBy)
            VALUES (@appId, @round, @atUtc, @mode, @place, @user, @name, 'PENDING', @by)", new { appId, round, atUtc, mode, place = Clean(b.Place, 200), user, name, by = who.Username }, tx);
        await c.ExecuteAsync("UPDATE hr.Application SET Stage = 'INTERVIEW', StageAt = CASE WHEN Stage = 'INTERVIEW' THEN StageAt ELSE SYSUTCDATETIME() END, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE ApplicationId = @appId",
            new { appId, u = who.Username }, tx);
        await LogAsync(c, tx, appId, who.Username, $"{round} interview scheduled", $"{b.At:dd-MM-yyyy HH:mm} with {name}");
        var res = await LoadAsync(c, tx, appId, who.FacilityId);
        await tx.CommitAsync();
        return res;
    }

    public async Task<IEnumerable<InterviewDto>> MyInterviewsAsync(bool all, HrCaller who)
    {
        await using var c = await _db.OpenAsync();
        var mayAll = all && (who.Hr || who.Approver);
        var rows = (await c.QueryAsync<InterviewDto>(@"
            SELECT i.InterviewId AS Id, i.ApplicationId, i.Round, i.ScheduledAt, i.Mode, i.Place, i.InterviewerUser, i.InterviewerName, i.Result, i.Scores, i.Remarks, i.DoneBy, i.DoneAt,
                   a.AppNo, c.Name AS Candidate, o.Title AS OpeningTitle, d.Name AS Department, c.Mobile
              FROM hr.Interview i JOIN hr.Application a ON a.ApplicationId = i.ApplicationId JOIN hr.Candidate c ON c.CandidateId = a.CandidateId
              JOIN hr.Opening o ON o.OpeningId = a.OpeningId JOIN core.Department d ON d.DepartmentId = o.DepartmentId
             WHERE a.FacilityId = @f AND (@mayAll = 1 OR i.InterviewerUser = @u)
               AND (i.Result = 'PENDING' OR i.DoneAt >= DATEADD(day, -30, SYSUTCDATETIME()))
             ORDER BY CASE WHEN i.Result = 'PENDING' THEN 0 ELSE 1 END, i.ScheduledAt", new { f = who.FacilityId, u = who.Username, mayAll = mayAll ? 1 : 0 })).ToList();
        foreach (var r in rows) r.MayRecord = r.Result == "PENDING" && MayRecord(r, who);
        return rows;
    }
    private static bool MayRecord(InterviewDto i, HrCaller who) =>
        who.Hr || (i.InterviewerUser == who.Username && who.Can("hr.hiring.interview")) || (i.Round == "CEO" && who.Approver) || (i.InterviewerUser == who.Username && who.Approver);

    public async Task<ApplicationDto> ResultAsync(int interviewId, ResultInput b, HrCaller who)
    {
        var result = (b.Result ?? "").Trim().ToUpperInvariant();
        if (result is not ("PASS" or "FAIL" or "HOLD" or "NO_SHOW")) throw Invalid("result", "Choose passed, not suitable, on hold or did not come");
        var remarks = Clean(b.Remarks, 1000);
        if (remarks is null && result != "NO_SHOW") throw Invalid("remarks", "Write your remarks");
        string? scores = null;
        if (b.Scores is { Count: > 0 })
        {
            if (b.Scores.Count > 8 || b.Scores.Any(s => s.Key.Length > 30 || s.Value is < 1 or > 5)) throw Invalid("scores", "Score each point from 1 to 5");
            scores = JsonSerializer.Serialize(b.Scores);
        }
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var i = await c.QuerySingleOrDefaultAsync<InterviewDto>("SELECT i.InterviewId AS Id, i.ApplicationId, i.Round, i.InterviewerUser, i.Result FROM hr.Interview i JOIN hr.Application a ON a.ApplicationId = i.ApplicationId WHERE i.InterviewId = @interviewId AND a.FacilityId = @f",
            new { interviewId, f = who.FacilityId }, tx) ?? throw new NotFound("No such interview");
        if (!MayRecord(i, who)) throw new Forbidden("This interview is not given to you.");
        if (i.Result != "PENDING") throw new Forbidden("The result of this interview is already recorded.");
        await c.ExecuteAsync("UPDATE hr.Interview SET Result = @result, Scores = @scores, Remarks = @remarks, DoneBy = @u, DoneAt = SYSUTCDATETIME() WHERE InterviewId = @interviewId",
            new { result, scores, remarks, u = who.Username, interviewId }, tx);
        // the candidate moves on: the CEO's pass selects; a fail ends; a hold waits
        var next = result switch
        {
            "PASS" when i.Round == "CEO" => "SELECTED",
            "FAIL" => "REJECTED",
            "HOLD" => "ON_HOLD",
            _ => "INTERVIEW"
        };
        await c.ExecuteAsync("UPDATE hr.Application SET Stage = @next, StageAt = CASE WHEN Stage = @next THEN StageAt ELSE SYSUTCDATETIME() END, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE ApplicationId = @a",
            new { next, a = i.ApplicationId, u = who.Username }, tx);
        var word = result switch { "PASS" => "passed", "FAIL" => "not suitable", "HOLD" => "on hold", _ => "did not come" };
        await LogAsync(c, tx, i.ApplicationId, who.Username, $"{i.Round} interview: {word}" + (next == "SELECTED" ? " — selected" : ""), remarks);
        var res = await LoadAsync(c, tx, i.ApplicationId, who.FacilityId);
        await tx.CommitAsync();
        return res;
    }

    // ================================================================== offer (letter of intent) and the candidate's answer
    public async Task<ApplicationDto> OfferAsync(int id, OfferInput b, HrCaller who)
    {
        if (!who.Hr) throw new Forbidden("Only HR issues the letter of intent.");
        if (b.Ctc is null or <= 0 or > 100_000_000) throw Invalid("ctc", "Enter the yearly CTC offered");
        if (b.JoiningDate is null || b.JoiningDate < TodayIst) throw Invalid("joiningDate", "Choose the joining date (today or later)");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var a = await LoadAsync(c, tx, id, who.FacilityId);
        if (a.Row.Stage is not ("SELECTED" or "OFFERED")) throw new Forbidden("The letter of intent is for selected candidates.");
        await DeptAsync(c, tx, b.DepartmentId ?? a.OpeningDepartmentId);
        var desig = await LookupAsync(c, tx, "DESIGNATION", b.DesignationCode ?? a.OpeningDesignationCode, "designationCode", true);
        if (b.ReportsToId is { } rt && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Employee WHERE EmployeeId = @rt AND FacilityId = @f AND IsActive = 1", new { rt, f = who.FacilityId }, tx) == 0)
            throw Invalid("reportsToId", "Choose the person they will report to");
        var loi = a.LoiNo ?? await NextAsync(c, tx, "HRLOI", "LOI", true);
        await c.ExecuteAsync(@"UPDATE hr.Application SET Stage = 'OFFERED', StageAt = CASE WHEN Stage = 'OFFERED' THEN StageAt ELSE SYSUTCDATETIME() END, OfferCtc = @ctc, OfferDesignationCode = @desig,
                OfferDepartmentId = @dep, OfferJoiningDate = @join, ReportsToEmployeeId = @rt, OfferNote = @note, LoiNo = @loi, LoiAt = SYSUTCDATETIME(), LoiBy = @u,
                Response = NULL, RespondedAt = NULL, ResponseNote = NULL, ResponseBy = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
            WHERE ApplicationId = @id",
            new { ctc = b.Ctc, desig, dep = b.DepartmentId ?? a.OpeningDepartmentId, join = b.JoiningDate.Value.ToDateTime(TimeOnly.MinValue), rt = b.ReportsToId, note = Clean(b.Note, 2000), loi, u = who.Username, id }, tx);
        await LogAsync(c, tx, id, who.Username, a.LoiNo is null ? $"LOI {loi} issued" : $"LOI {loi} revised", $"CTC {b.Ctc:N0} a year, joining {b.JoiningDate:dd-MM-yyyy}");
        var res = await LoadAsync(c, tx, id, who.FacilityId);
        await tx.CommitAsync();
        return res;
    }

    /// <summary>The candidate's answer to the LOI: on their own page (key) or recorded by HR (who).</summary>
    public async Task RespondAsync(int? id, string? key, ResponseInput b, HrCaller? who)
    {
        if (b.Accept is null) throw Invalid("accept", "Choose accept or decline");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var a = await c.QuerySingleOrDefaultAsync<(int Id, int FacilityId, string Stage, DateTime? Join)>(
            "SELECT ApplicationId, FacilityId, Stage, CAST(OfferJoiningDate AS datetime2) FROM hr.Application WHERE " + (key is not null ? "PortalKey = @key" : "ApplicationId = @id"), new { id, key }, tx);
        if (a.Id == 0 || (who is not null && a.FacilityId != who.FacilityId)) throw new NotFound("No such offer");
        if (who is not null && !who.Hr) throw new Forbidden("Only HR records the candidate's answer.");
        if (a.Stage != "OFFERED") throw new Forbidden(a.Stage is "ACCEPTED" or "JOINED" ? "The offer is already accepted." : a.Stage == "DECLINED" ? "The offer was declined." : "There is no offer waiting for an answer.");
        DateOnly? join = null;
        if (b.Accept == true && b.JoiningDate is { } jd)
        {
            if (jd < TodayIst || jd > TodayIst.AddDays(180)) throw Invalid("joiningDate", "Choose a joining date within the next six months");
            join = jd;
        }
        var note = Clean(b.Note, 500);
        if (b.Accept == false && note is null && key is not null) note = "Declined on the candidate page";
        var by = who?.Username ?? "candidate";
        await c.ExecuteAsync(@"UPDATE hr.Application SET Stage = @stage, StageAt = SYSUTCDATETIME(), Response = @resp, RespondedAt = SYSUTCDATETIME(), ResponseNote = @note, ResponseBy = @by,
                OfferJoiningDate = COALESCE(@join, OfferJoiningDate), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ApplicationId = @id",
            new { stage = b.Accept == true ? "ACCEPTED" : "DECLINED", resp = b.Accept == true ? "ACCEPTED" : "DECLINED", note, by, join = join?.ToDateTime(TimeOnly.MinValue), id = a.Id }, tx);
        await LogAsync(c, tx, a.Id, by, b.Accept == true ? "Offer accepted" + (key is not null ? " by the candidate" : "") : "Offer declined" + (key is not null ? " by the candidate" : ""),
            join is not null && a.Join is { } oj && DateOnly.FromDateTime(oj) != join ? $"Joining date {join:dd-MM-yyyy}" + (note is null ? "" : "; " + note) : note);
        await tx.CommitAsync();
    }

    // ================================================================== pre-joining documents
    public async Task<ApplicationDto> AddDocAsync(int? id, string? key, DocInput b, HrCaller? who)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var a = await c.QuerySingleOrDefaultAsync<(int Id, int FacilityId, string Stage)>(
            "SELECT ApplicationId, FacilityId, Stage FROM hr.Application WHERE " + (key is not null ? "PortalKey = @key" : "ApplicationId = @id"), new { id, key }, tx);
        if (a.Id == 0 || (who is not null && a.FacilityId != who.FacilityId)) throw new NotFound("No such application");
        if (who is not null && !who.Hr) throw new Forbidden("Only HR adds documents.");
        if (a.Stage is not ("OFFERED" or "ACCEPTED" or "SELECTED") && !(who is not null && a.Stage == "JOINED")) throw new Forbidden("Documents are asked for once the letter of intent is issued.");
        var type = await LookupAsync(c, tx, "HR_DOC", b.DocType, "docType", true);
        if (key is not null && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.ApplicationDoc WHERE ApplicationId = @a", new { a = a.Id }, tx) >= 40)
            throw Invalid("file", "Too many files: ask HR");
        var (data, ct) = File(b.File, MaxDoc, "file");
        var by = who?.Username ?? "candidate";
        await c.ExecuteAsync("INSERT hr.ApplicationDoc (ApplicationId, DocTypeCode, FileName, ContentType, Data, UploadedBy, Status) VALUES (@a, @type, @name, @ct, @data, @by, 'RECEIVED')",
            new { a = a.Id, type, name = SafeName(b.FileName, ct, type!), ct, data, by }, tx);
        await LogAsync(c, tx, a.Id, by, "Document received", await c.ExecuteScalarAsync<string>("SELECT Name FROM core.LookupValue WHERE TypeCode = 'HR_DOC' AND Code = @type", new { type }, tx));
        var res = await LoadAsync(c, tx, a.Id, a.FacilityId);
        await tx.CommitAsync();
        return res;
    }
    public async Task<ApplicationDto> CheckDocAsync(int docId, DocCheckInput b, HrCaller who)
    {
        if (!who.Hr) throw new Forbidden("Only HR verifies documents.");
        var status = (b.Status ?? "").Trim().ToUpperInvariant();
        if (status is not ("VERIFIED" or "REJECTED")) throw Invalid("status", "Choose verified or not accepted");
        var note = Clean(b.Note, 300);
        if (status == "REJECTED" && note is null) throw Invalid("note", "Say what is wrong, so the candidate can send it again");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var appId = await c.ExecuteScalarAsync<int?>("SELECT d.ApplicationId FROM hr.ApplicationDoc d JOIN hr.Application a ON a.ApplicationId = d.ApplicationId WHERE d.DocId = @docId AND a.FacilityId = @f", new { docId, f = who.FacilityId }, tx)
                    ?? throw new NotFound("No such document");
        await c.ExecuteAsync("UPDATE hr.ApplicationDoc SET Status = @status, Note = @note, CheckedBy = @u, CheckedAt = SYSUTCDATETIME() WHERE DocId = @docId", new { status, note, u = who.Username, docId }, tx);
        await LogAsync(c, tx, appId, who.Username, status == "VERIFIED" ? "Document verified" : "Document not accepted", note);
        var res = await LoadAsync(c, tx, appId, who.FacilityId);
        await tx.CommitAsync();
        return res;
    }
    public async Task<(byte[] Data, string Type, string Name)> DocFileAsync(int docId, HrCaller who)
    {
        await using var c = await _db.OpenAsync();
        var r = await c.QuerySingleOrDefaultAsync<(int AppId, byte[] Data, string Type, string Name)>(
            "SELECT d.ApplicationId, d.Data, d.ContentType, d.FileName FROM hr.ApplicationDoc d JOIN hr.Application a ON a.ApplicationId = d.ApplicationId WHERE d.DocId = @docId AND a.FacilityId = @f",
            new { docId, f = who.FacilityId });
        if (r.Data is null) throw new NotFound("No such document");
        if (!(who.Hr || who.Approver || who.Can("hr.hiring.view"))) throw new Forbidden("You have no access to this document.");
        return (r.Data, r.Type, r.Name);
    }

    /// <summary>The candidate's own page: the offer, their answer, and the documents asked for.</summary>
    public async Task<CandidatePortalDto> PortalAsync(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length != 32 || !key.All(Uri.IsHexDigit)) throw new NotFound("This link is not valid.");
        await using var c = await _db.OpenAsync();
        var p = await c.QuerySingleOrDefaultAsync<CandidatePortalDto>(@"
            SELECT c.Name, a.AppNo, o.Title AS OpeningTitle, fa.Name AS Unit, a.Stage, a.LoiNo, a.LoiAt, a.OfferCtc, dg.Name AS Designation, d.Name AS Department,
                   a.OfferJoiningDate AS JoiningDate, a.OfferNote, a.Response, a.RespondedAt
              FROM hr.Application a JOIN hr.Candidate c ON c.CandidateId = a.CandidateId JOIN hr.Opening o ON o.OpeningId = a.OpeningId
              JOIN core.Facility fa ON fa.FacilityId = a.FacilityId
              LEFT JOIN core.Department d ON d.DepartmentId = a.OfferDepartmentId
              LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = a.OfferDesignationCode
             WHERE a.PortalKey = @key", new { key = key.ToLowerInvariant() }) ?? throw new NotFound("This link is not valid.");
        if (p.Stage is not ("OFFERED" or "ACCEPTED" or "JOINED" or "DECLINED"))
        {   // before the offer the page says only where the application stands
            return new CandidatePortalDto { Name = p.Name, AppNo = p.AppNo, OpeningTitle = p.OpeningTitle, Unit = p.Unit, Stage = p.Stage is "REJECTED" or "WITHDRAWN" ? "CLOSED" : "IN_PROCESS" };
        }
        p.Docs = (await c.QueryAsync<PortalDocDto>(@"
            SELECT v.Code, v.Name, COUNT(d.DocId) AS Files,
                   CASE WHEN SUM(CASE WHEN d.Status = 'VERIFIED' THEN 1 ELSE 0 END) > 0 THEN 'VERIFIED'
                        WHEN SUM(CASE WHEN d.Status = 'RECEIVED' THEN 1 ELSE 0 END) > 0 THEN 'RECEIVED'
                        WHEN COUNT(d.DocId) > 0 THEN 'REJECTED' END AS Status,
                   MAX(CASE WHEN d.Status = 'REJECTED' THEN d.Note END) AS Note
              FROM core.LookupValue v
              LEFT JOIN hr.ApplicationDoc d ON d.DocTypeCode = v.Code AND d.ApplicationId = (SELECT ApplicationId FROM hr.Application WHERE PortalKey = @key)
             WHERE v.TypeCode = 'HR_DOC' AND v.IsActive = 1
             GROUP BY v.Code, v.Name, v.SortOrder ORDER BY v.SortOrder", new { key = key.ToLowerInvariant() })).ToList();
        return p;
    }

    // ================================================================== joining: the employee record
    public async Task<ApplicationDto> JoinAsync(int id, JoinInput b, HrCaller who)
    {
        if (!who.Hr) throw new Forbidden("Only HR marks a candidate as joined.");
        if (b.JoinedOn is null || b.JoinedOn > TodayIst || b.JoinedOn < TodayIst.AddDays(-60)) throw Invalid("joinedOn", "Choose the day they joined (not in the future)");
        ApplicationDto a;
        (byte[] Data, string Type)? photo;
        await using (var c = await _db.OpenAsync())
        {
            a = await LoadAsync(c, null, id, who.FacilityId);
            if (a.Row.Stage != "ACCEPTED") throw new Forbidden(a.Row.Stage == "JOINED" ? "Already joined." : "The candidate joins once they have accepted the offer.");
            var ph = await c.QuerySingleOrDefaultAsync<(byte[]? Data, string? Type)>("SELECT TOP 1 Data, ContentType FROM hr.ApplicationDoc WHERE ApplicationId = @id AND DocTypeCode = 'PHOTO' AND Status <> 'REJECTED' AND ContentType IN ('image/jpeg', 'image/png') AND DATALENGTH(Data) <= 500000 ORDER BY CASE Status WHEN 'VERIFIED' THEN 0 ELSE 1 END, UploadedAt DESC", new { id });
            photo = ph.Data is null ? null : (ph.Data, ph.Type!);
        }
        // the person's name, split the way the employee record keeps it
        var parts = a.Row.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var first = parts[0]; var last = parts.Length > 1 ? parts[^1] : null; var middle = parts.Length > 2 ? string.Join(' ', parts[1..^1]) : null;
        var emp = await _staff.SaveEmployeeAsync(null, new EmployeeEdit(Clean(b.Title, 20), first, middle, last, a.Row.Gender, a.Dob, a.Row.Mobile, a.Row.Email,
            a.OfferDepartmentId ?? a.OpeningDepartmentId, a.OfferDesignationCode ?? a.OpeningDesignationCode, b.StaffCategoryCode ?? a.OpeningStaffCategory,
            b.EmploymentTypeCode ?? a.OpeningEmploymentType ?? "PROB", b.JoinedOn, null, a.ReportsToId, true,
            photo is null ? null : $"data:{photo.Value.Type};base64,{Convert.ToBase64String(photo.Value.Data)}"), who.FacilityId, who.Username);
        await using var c2 = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c2.BeginTransactionAsync();
        try
        {
        var n = await c2.ExecuteAsync("UPDATE hr.Application SET Stage = 'JOINED', StageAt = SYSUTCDATETIME(), JoinedOn = @on, EmployeeId = @emp, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE ApplicationId = @id AND Stage = 'ACCEPTED'",
            new { on = b.JoinedOn.Value.ToDateTime(TimeOnly.MinValue), emp = emp.Id, u = who.Username, id }, tx);
        if (n == 0) throw new OpdConflict("Someone else changed this candidate just now. Open it again.");
        await LogAsync(c2, tx, id, who.Username, $"Joined: employee {emp.Code}", $"{b.JoinedOn:dd-MM-yyyy}");
        // the requisition and the opening fill up
        await c2.ExecuteAsync(@"
            UPDATE r SET r.Filled = r.Filled + 1, r.Status = CASE WHEN r.Filled + 1 >= r.Positions THEN 'FILLED' ELSE r.Status END
              FROM hr.Requisition r JOIN hr.Opening o ON o.RequisitionId = r.RequisitionId WHERE o.OpeningId = @o;
            UPDATE hr.Opening SET Status = 'CLOSED', IsPublished = 0, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
             WHERE OpeningId = @o AND (SELECT COUNT(*) FROM hr.Application WHERE OpeningId = @o AND Stage = 'JOINED') >= Positions",
            new { o = a.Row.OpeningId, u = who.Username }, tx);
        var res = await LoadAsync(c2, tx, id, who.FacilityId);
        await tx.CommitAsync();
        return res;
        }
        catch
        {
            // the employee record was made first (by the employee screen's own rules): take it away again, so a retry makes only one
            await tx.RollbackAsync();
            await using var c3 = await _db.OpenAsync();
            await c3.ExecuteAsync("DELETE hr.Employee WHERE EmployeeId = @id AND NOT EXISTS (SELECT 1 FROM hr.Application WHERE EmployeeId = @id)", new { id = emp.Id });
            throw;
        }
    }
}
