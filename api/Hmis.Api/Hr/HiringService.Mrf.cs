using Dapper;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Hr;

/// <summary>
/// The Manpower Requisition Form (MRF) and its approval matrix (change 082).
///   SAVED     stored and printable (for signatures on paper); the requester or HR may change it, send it for online approval or withdraw it
///   PENDING   on its route: the rows of the current step are PENDING, later ones WAITING; every row of a step must approve
///   RETURNED  an approver sent it back with remarks: the requester corrects it and resubmits (a new round, Cycle + 1)
///   APPROVED  every step approved → HR makes the job opening; FILLED when every post is filled (joining)
///   REJECTED / WITHDRAWN  closed
/// The route comes from the first active rule (SortOrder) whose conditions fit; an approver acts for an authority in one
/// department or in all. ADMIN may act for any authority.
/// </summary>
public sealed partial class HiringService
{
    private const string ReqSql = @"
        SELECT r.RequisitionId AS Id, r.ReqNo, r.Reason, r.DepartmentId, d.Name AS Department, r.DesignationCode, dg.Name AS Designation, r.PositionTitle, r.Location,
               r.StaffCategoryCode, r.EmploymentTypeCode, r.Positions, r.Filled, r.RequisitionDate, r.NeededBy, r.AgeGroup, r.Experience, r.ExperienceType, r.Qualification,
               r.PositionLevel, r.IsMedical, r.SalaryFrom, r.SalaryTo, r.ExitEmployeeId, r.ReplacesName, r.ExitDesignation, r.ExitEmpCode, r.ExitReason, r.ExitLastDay, r.ExitCtc,
               r.OrgStructure, r.JobDescription, r.Justification, r.Status, r.CurrentStep, r.Cycle, r.RuleName, r.RaisedBy, r.RaisedByName, r.RaisedAt, r.DecidedAt, r.HrNote,
               (SELECT STRING_AGG(au.Name, ' + ') FROM hr.MrfApproval a JOIN hr.MrfAuthority au ON au.Code = a.AuthorityCode
                 WHERE a.RequisitionId = r.RequisitionId AND a.Cycle = r.Cycle AND a.Status = 'PENDING') AS WaitingFor,
               (SELECT COUNT(*) FROM hr.Opening o WHERE o.RequisitionId = r.RequisitionId) AS Openings
          FROM hr.Requisition r JOIN core.Department d ON d.DepartmentId = r.DepartmentId
          LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = r.DesignationCode";

    // the current step's rows that this user may act on
    private const string MineOpen = @"
        EXISTS (SELECT 1 FROM hr.MrfApproval a JOIN hr.MrfApprover p ON p.AuthorityCode = a.AuthorityCode AND p.IsActive = 1 AND p.FacilityId = r.FacilityId
                         AND p.Username = @u AND (p.DepartmentId IS NULL OR p.DepartmentId = r.DepartmentId)
                 WHERE a.RequisitionId = r.RequisitionId AND a.Cycle = r.Cycle AND a.Status = 'PENDING')";

    private bool SeesAll(HrCaller who) => who.Hr || who.Can("hr.hiring.view") || who.Can("hr.hiring.setup");

    /// <summary>scope: mine (raised by me) · approvals (waiting for me) · acted (I acted on) · all (the register: HR and viewers).</summary>
    public async Task<IEnumerable<RequisitionDto>> RequisitionsAsync(string? scope, string? status, int? departmentId, string? q, HrCaller who)
    {
        if (!who.Viewer && !who.Approver) throw new Forbidden("You have no access to manpower requisitions.");
        scope = (scope ?? "mine").Trim().ToLowerInvariant();
        var where = scope switch
        {
            "mine" => " AND r.RaisedBy = @u",
            "approvals" => " AND r.Status = 'PENDING' AND " + (who.Admin ? "1 = 1" : MineOpen),
            "acted" => " AND EXISTS (SELECT 1 FROM hr.MrfApproval a WHERE a.RequisitionId = r.RequisitionId AND a.ActedBy = @u)",
            "all" => SeesAll(who) ? "" : throw new Forbidden("Only HR sees the register of all requisitions."),
            _ => throw Invalid("scope", "Unknown list")
        };
        status = (status ?? "").Trim().ToUpperInvariant();
        if (status == "OPEN") where += " AND r.Status IN ('SAVED', 'PENDING', 'RETURNED', 'APPROVED')";
        else if (status.Length > 0) where += " AND r.Status = @status";
        if (departmentId is not null) where += " AND r.DepartmentId = @departmentId";
        var like = string.IsNullOrWhiteSpace(q) ? null : "%" + q.Trim() + "%";
        if (like is not null) where += " AND (r.ReqNo LIKE @like OR r.PositionTitle LIKE @like OR dg.Name LIKE @like OR r.RaisedByName LIKE @like OR r.ReplacesName LIKE @like)";
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<RequisitionDto>(ReqSql + " WHERE r.FacilityId = @f" + where + " ORDER BY r.RaisedAt DESC",
            new { f = who.FacilityId, u = who.Username, status, departmentId, like });
    }

    private async Task<RequisitionDto> RequisitionAsync(SqlConnection c, SqlTransaction? tx, int id, int fac) =>
        await c.QuerySingleOrDefaultAsync<RequisitionDto>(ReqSql + " WHERE r.RequisitionId = @id AND r.FacilityId = @fac", new { id, fac }, tx)
        ?? throw new NotFound("No such requisition");

    /// <summary>One requisition with its approval route (this round), earlier rounds, and what the caller may do.</summary>
    public async Task<RequisitionDto> RequisitionOneAsync(int id, HrCaller who)
    {
        await using var c = await _db.OpenAsync();
        return await FullAsync(c, null, id, who);
    }

    private async Task<RequisitionDto> FullAsync(SqlConnection c, SqlTransaction? tx, int id, HrCaller who)
    {
        var r = await RequisitionAsync(c, tx, id, who.FacilityId);
        var rows = (await c.QueryAsync<MrfStepDto>(@"
            SELECT a.ApprovalId AS Id, a.Cycle, a.Step, a.AuthorityCode AS Code, COALESCE(au.Name, a.AuthorityCode) AS Name, a.Status, a.ActedBy, a.ActedByName, a.ActedAt, a.Remarks,
                   (SELECT STRING_AGG(COALESCE(u.DisplayName, p.Username), ', ') FROM hr.MrfApprover p LEFT JOIN sec.AppUser u ON u.Username = p.Username
                     WHERE p.AuthorityCode = a.AuthorityCode AND p.IsActive = 1 AND p.FacilityId = @f AND (p.DepartmentId IS NULL OR p.DepartmentId = @dep)) AS Approvers
              FROM hr.MrfApproval a LEFT JOIN hr.MrfAuthority au ON au.Code = a.AuthorityCode
             WHERE a.RequisitionId = @id ORDER BY a.Cycle, a.Step, a.ApprovalId", new { id, f = who.FacilityId, dep = r.DepartmentId }, tx)).ToList();
        var mine = await MyAuthoritiesAsync(c, tx, who, r.DepartmentId);
        var owner = r.RaisedBy == who.Username;
        var inRoute = rows.Any(x => mine.Contains(x.Code));
        if (!(owner || SeesAll(who) || inRoute || who.Admin)) throw new Forbidden("This requisition is not yours to see.");
        r.Chain = rows.Where(x => x.Cycle == r.Cycle).ToList();
        r.History = rows.Where(x => x.Cycle < r.Cycle).ToList();
        r.CanEdit = r.Status is "SAVED" or "RETURNED" && (owner || who.Hr);
        r.CanSend = r.Status == "SAVED" && (owner || who.Hr);
        r.CanWithdraw = r.Status is "SAVED" or "PENDING" or "RETURNED" && (owner || who.Hr);
        r.CanAct = r.Status == "PENDING" && r.Chain.Any(x => x.Status == "PENDING" && (who.Admin || mine.Contains(x.Code)));
        return r;
    }

    private static async Task<HashSet<string>> MyAuthoritiesAsync(SqlConnection c, SqlTransaction? tx, HrCaller who, int departmentId) =>
        (await c.QueryAsync<string>(@"SELECT AuthorityCode FROM hr.MrfApprover WHERE FacilityId = @f AND Username = @u AND IsActive = 1
              AND (DepartmentId IS NULL OR DepartmentId = @dep)", new { f = who.FacilityId, u = who.Username, dep = departmentId }, tx)).ToHashSet(StringComparer.Ordinal);

    // ------------------------------------------------------------------ the form
    private sealed record MrfClean(string Type, int Dep, string Desig, string? Title, string Location, int Positions, DateTime ReqDate, DateTime NeededBy,
        string? Age, string? Exp, string? ExpType, string? Qual, string Level, bool Medical, string? Cat, string? EmpType, decimal? Sf, decimal? St,
        int? ExitEmp, string? ExitName, string? ExitDesig, string? ExitCode, string? ExitReason, DateTime? ExitLast, string? ExitCtc,
        string? Org, string? Jd, string? Just);

    private async Task<MrfClean> CleanMrfAsync(SqlConnection c, SqlTransaction tx, MrfEdit b, HrCaller who)
    {
        var type = (b.RequestType ?? "").Trim().ToUpperInvariant();
        if (type is not ("REPLACEMENT" or "NEW" or "ADDITIONAL")) throw Invalid("requestType", "Choose the type of requisition: replacement, new or additional");
        await DeptAsync(c, tx, b.DepartmentId);
        var desig = (await LookupAsync(c, tx, "DESIGNATION", b.DesignationCode, "designationCode", true))!;
        var cat = await LookupAsync(c, tx, "STAFF_CAT", b.StaffCategoryCode, "staffCategoryCode");
        var empType = await LookupAsync(c, tx, "EMP_TYPE", b.EmploymentTypeCode, "employmentTypeCode");
        var location = Clean(b.Location, 120) ?? throw Invalid("location", "Enter the location of the position");
        if (b.Positions is null or < 1 or > 500) throw Invalid("positions", "Enter the number of vacancies (1 to 500)");
        if (b.NeededBy is null) throw Invalid("neededBy", "Enter the expected date of deployment");
        var level = (b.PositionLevel ?? "").Trim().ToUpperInvariant();
        if (level is not ("SENIOR" or "JUNIOR")) throw Invalid("positionLevel", "Choose the position level: Assistant Manager and above, or below");
        if (b.IsMedical is null) throw Invalid("isMedical", "Say whether this is a medical position");
        if (b.SalaryFrom is < 0 || b.SalaryTo is < 0 || (b.SalaryFrom is { } lo && b.SalaryTo is { } hi && hi < lo)) throw Invalid("salaryTo", "The budgeted CTC range is not right");
        var reqDate = (b.RequisitionDate ?? TodayIst).ToDateTime(TimeOnly.MinValue);
        string? exitName = null, exitDesig = null, exitCode = null, exitReason = null, exitCtc = null; DateTime? exitLast = null; int? exitEmp = null;
        string? org = null, jd = null, just = Clean(b.Justification, 4000);
        if (type == "REPLACEMENT")
        {
            if (b.ExitEmployeeId is { } eid)
            {
                var e = await c.QuerySingleOrDefaultAsync(@"SELECT e.EmployeeId, e.EmpCode, CONCAT_WS(' ', e.FirstName, e.MiddleName, e.LastName) AS Name,
                        CONCAT_WS(', ', dg.Name, d.Name) AS Desig
                      FROM hr.Employee e LEFT JOIN core.Department d ON d.DepartmentId = e.DepartmentId
                      LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = e.DesignationCode
                     WHERE e.EmployeeId = @eid AND e.FacilityId = @f", new { eid, f = who.FacilityId }, tx) ?? throw Invalid("exitEmployeeId", "No such employee");
                exitEmp = eid; exitName = Clean(b.ExitName, 120) ?? (string)e.Name; exitCode = Clean(b.ExitEmpCode, 30) ?? (string)e.EmpCode;
                exitDesig = Clean(b.ExitDesignation, 150) ?? (string?)e.Desig;
            }
            else { exitName = Clean(b.ExitName, 120); exitCode = Clean(b.ExitEmpCode, 30); exitDesig = Clean(b.ExitDesignation, 150); }
            exitReason = Clean(b.ExitReason, 500); exitCtc = Clean(b.ExitCtc, 60); exitLast = b.ExitLastDay?.ToDateTime(TimeOnly.MinValue);
            if (exitName is null) throw Invalid("exitName", "Enter the name of the employee who is leaving");
            if (exitCode is null) throw Invalid("exitEmpCode", "Enter the employee ID of the employee who is leaving");
            if (exitReason is null) throw Invalid("exitReason", "Enter the reason for leaving");
            if (exitLast is null) throw Invalid("exitLastDay", "Enter the last working day");
        }
        else
        {
            org = Clean(b.OrgStructure, 4000) ?? throw Invalid("orgStructure", "Describe the organisation / reporting structure");
            jd = Clean(b.JobDescription, 8000) ?? throw Invalid("jobDescription", "Enter the detailed job description");
            if (just is null) throw Invalid("justification", "Enter the justification for the new / additional position");
        }
        return new MrfClean(type, b.DepartmentId!.Value, desig, Clean(b.PositionTitle, 150), location, b.Positions.Value, reqDate, b.NeededBy.Value.ToDateTime(TimeOnly.MinValue),
            Clean(b.AgeGroup, 40), Clean(b.Experience, 120), Clean(b.ExperienceType, 200), Clean(b.Qualification, 500), level, b.IsMedical.Value, cat, empType, b.SalaryFrom, b.SalaryTo,
            exitEmp, exitName, exitDesig, exitCode, exitReason, exitLast, exitCtc, org, jd, just);
    }

    private async Task<int> WriteMrfAsync(SqlConnection c, SqlTransaction tx, int? id, MrfClean m, string status, HrCaller who)
    {
        var p = new DynamicParameters(new
        {
            m.Type, m.Dep, m.Desig, m.Title, m.Location, m.Positions, m.ReqDate, m.NeededBy, m.Age, m.Exp, m.ExpType, m.Qual, m.Level, m.Medical, m.Cat, m.EmpType, m.Sf, m.St,
            m.ExitEmp, m.ExitName, m.ExitDesig, m.ExitCode, m.ExitReason, m.ExitLast, m.ExitCtc, m.Org, m.Jd, m.Just, status, by = who.Username, f = who.FacilityId
        });
        const string Cols = @"Reason = @Type, DepartmentId = @Dep, DesignationCode = @Desig, PositionTitle = @Title, Location = @Location, Positions = @Positions,
                RequisitionDate = @ReqDate, NeededBy = @NeededBy, AgeGroup = @Age, Experience = @Exp, ExperienceType = @ExpType, Qualification = @Qual, PositionLevel = @Level,
                IsMedical = @Medical, StaffCategoryCode = @Cat, EmploymentTypeCode = @EmpType, SalaryFrom = @Sf, SalaryTo = @St, ExitEmployeeId = @ExitEmp, ReplacesName = @ExitName,
                ExitDesignation = @ExitDesig, ExitEmpCode = @ExitCode, ExitReason = @ExitReason, ExitLastDay = @ExitLast, ExitCtc = @ExitCtc, OrgStructure = @Org,
                JobDescription = @Jd, Justification = @Just, Status = @status";
        if (id is { } existing)
        {
            p.Add("id", existing);
            await c.ExecuteAsync("UPDATE hr.Requisition SET " + Cols + ", UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE RequisitionId = @id", p, tx);
            return existing;
        }
        p.Add("no", await NextAsync(c, tx, "HRREQ", "MRF", true));
        p.Add("byName", await c.ExecuteScalarAsync<string?>("SELECT DisplayName FROM sec.AppUser WHERE Username = @u", new { u = who.Username }, tx) ?? who.Username);
        var newId = await c.ExecuteScalarAsync<int>(@"INSERT hr.Requisition (FacilityId, ReqNo, DepartmentId, DesignationCode, Positions, Reason, Status, RaisedBy, RaisedByName)
              OUTPUT INSERTED.RequisitionId VALUES (@f, @no, @Dep, @Desig, @Positions, @Type, @status, @by, @byName)", p, tx);
        p.Add("id", newId);
        await c.ExecuteAsync("UPDATE hr.Requisition SET " + Cols + " WHERE RequisitionId = @id", p, tx);
        return newId;
    }

    /// <summary>Save (no approval). New, or a change to a SAVED requisition by the requester or HR.</summary>
    public async Task<RequisitionDto> SaveRequisitionAsync(int? id, MrfEdit b, HrCaller who)
    {
        if (!who.Requester) throw new Forbidden("Your role cannot raise a manpower requisition.");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        if (id is { } x)
        {
            var cur = await RequisitionAsync(c, tx, x, who.FacilityId);
            if (!(who.Hr || cur.RaisedBy == who.Username)) throw new Forbidden("Only the person who raised it, or HR, can change it.");
            if (cur.Status == "RETURNED") throw new Forbidden("It was returned by an approver: correct it and resubmit it for approval.");
            if (cur.Status != "SAVED") throw new Forbidden("It is already sent for approval or decided, and cannot be changed.");
        }
        var m = await CleanMrfAsync(c, tx, b, who);
        var newId = await WriteMrfAsync(c, tx, id, m, "SAVED", who);
        var r = await FullAsync(c, tx, newId, who);
        await tx.CommitAsync();
        return r;
    }

    /// <summary>Send for online approval: a new requisition, a SAVED one, or a RETURNED one after correction (a new round).</summary>
    public async Task<RequisitionDto> SubmitRequisitionAsync(int? id, MrfEdit b, HrCaller who)
    {
        if (!who.Requester) throw new Forbidden("Your role cannot raise a manpower requisition.");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var cycle = 1;
        if (id is { } x)
        {
            var cur = await RequisitionAsync(c, tx, x, who.FacilityId);
            if (!(who.Hr || cur.RaisedBy == who.Username)) throw new Forbidden("Only the person who raised it, or HR, can send it.");
            if (cur.Status is not ("SAVED" or "RETURNED")) throw new Forbidden("It is already sent for approval or decided.");
            var rounds = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.MrfApproval WHERE RequisitionId = @x AND Cycle = @cy", new { x, cy = cur.Cycle }, tx);
            cycle = rounds > 0 ? cur.Cycle + 1 : cur.Cycle;
        }
        var m = await CleanMrfAsync(c, tx, b, who);
        var route = await RouteAsync(c, tx, who.FacilityId, new MrfRouteAsk(m.Type, m.Medical, m.Level, m.Dep, m.Cat, m.Sf, m.St), true);
        var newId = await WriteMrfAsync(c, tx, id, m, "PENDING", who);
        await c.ExecuteAsync("UPDATE hr.Requisition SET Cycle = @cycle, CurrentStep = 1, RuleId = @rid, RuleName = @rule, DecidedAt = NULL WHERE RequisitionId = @newId",
            new { cycle, rid = route.RuleId, rule = route.Rule, newId }, tx);
        foreach (var s in route.Items)
            await c.ExecuteAsync("INSERT hr.MrfApproval (RequisitionId, Cycle, Step, AuthorityCode, Status) VALUES (@newId, @cycle, @step, @code, @st)",
                new { newId, cycle, step = s.Step, code = s.Code, st = s.Step == 1 ? "PENDING" : "WAITING" }, tx);
        var r = await FullAsync(c, tx, newId, who);
        await tx.CommitAsync();
        return r;
    }

    /// <summary>approve · reject · return (for correction): on the rows of the current step that the caller may act on.</summary>
    public async Task<RequisitionDto> ActOnRequisitionAsync(int id, MrfAct b, HrCaller who)
    {
        var action = (b.Action ?? "").Trim().ToLowerInvariant();
        if (action is not ("approve" or "reject" or "return")) throw Invalid("action", "Approve, reject or return");
        var remarks = Clean(b.Remarks, 1000);
        if (action != "approve" && remarks is null) throw Invalid("remarks", action == "reject" ? "Say why it is rejected" : "Say what should be corrected");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await c.ExecuteAsync("SELECT 1 FROM hr.Requisition WITH (UPDLOCK, HOLDLOCK) WHERE RequisitionId = @id", new { id }, tx);
        var r = await RequisitionAsync(c, tx, id, who.FacilityId);
        if (r.Status != "PENDING") throw new Forbidden("This requisition is not waiting for approval.");
        var mine = await MyAuthoritiesAsync(c, tx, who, r.DepartmentId);
        var open = (await c.QueryAsync<MrfStepDto>("SELECT ApprovalId AS Id, Step, AuthorityCode AS Code, Status FROM hr.MrfApproval WHERE RequisitionId = @id AND Cycle = @cy AND Status = 'PENDING'",
            new { id, cy = r.Cycle }, tx)).ToList();
        var mineOpen = open.Where(x => mine.Contains(x.Code)).ToList();
        if (mineOpen.Count == 0 && who.Admin) mineOpen = open;
        if (mineOpen.Count == 0) throw new Forbidden("You are not an approver for the step this requisition is waiting at.");
        var name = await c.ExecuteScalarAsync<string?>("SELECT DisplayName FROM sec.AppUser WHERE Username = @u", new { u = who.Username }, tx) ?? who.Username;
        var stamp = action switch { "approve" => "APPROVED", "reject" => "REJECTED", _ => "RETURNED" };
        await c.ExecuteAsync("UPDATE hr.MrfApproval SET Status = @stamp, ActedBy = @u, ActedByName = @name, ActedAt = SYSUTCDATETIME(), Remarks = @remarks WHERE ApprovalId IN @ids",
            new { stamp, u = who.Username, name, remarks, ids = mineOpen.Select(x => x.Id) }, tx);
        if (action == "approve")
        {
            var left = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.MrfApproval WHERE RequisitionId = @id AND Cycle = @cy AND Status = 'PENDING'", new { id, cy = r.Cycle }, tx);
            if (left == 0)
            {
                var next = await c.ExecuteScalarAsync<int?>("SELECT MIN(Step) FROM hr.MrfApproval WHERE RequisitionId = @id AND Cycle = @cy AND Status = 'WAITING'", new { id, cy = r.Cycle }, tx);
                if (next is { } n)
                {
                    await c.ExecuteAsync("UPDATE hr.MrfApproval SET Status = 'PENDING' WHERE RequisitionId = @id AND Cycle = @cy AND Step = @n AND Status = 'WAITING'", new { id, cy = r.Cycle, n }, tx);
                    await c.ExecuteAsync("UPDATE hr.Requisition SET CurrentStep = @n WHERE RequisitionId = @id", new { id, n }, tx);
                }
                else
                    await c.ExecuteAsync(@"UPDATE hr.Requisition SET Status = 'APPROVED', CurrentStep = NULL, DecidedAt = SYSUTCDATETIME(), ApprovedBy = @u, ApprovedAt = SYSUTCDATETIME(),
                            ApproveNote = @remarks WHERE RequisitionId = @id", new { id, u = who.Username, remarks }, tx);
            }
        }
        else
        {
            await c.ExecuteAsync("UPDATE hr.MrfApproval SET Status = 'CANCELLED' WHERE RequisitionId = @id AND Cycle = @cy AND Status IN ('PENDING', 'WAITING')", new { id, cy = r.Cycle }, tx);
            await c.ExecuteAsync(@"UPDATE hr.Requisition SET Status = @st, CurrentStep = NULL, DecidedAt = CASE WHEN @st = 'REJECTED' THEN SYSUTCDATETIME() END,
                    ApprovedBy = CASE WHEN @st = 'REJECTED' THEN @u ELSE ApprovedBy END, ApproveNote = @remarks WHERE RequisitionId = @id",
                new { id, st = stamp, u = who.Username, remarks }, tx);
        }
        var res = await FullAsync(c, tx, id, who);
        await tx.CommitAsync();
        return res;
    }

    public async Task<RequisitionDto> WithdrawRequisitionAsync(int id, MrfAct b, HrCaller who)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var r = await RequisitionAsync(c, tx, id, who.FacilityId);
        if (!(who.Hr || r.RaisedBy == who.Username)) throw new Forbidden("Only the person who raised it, or HR, can withdraw it.");
        if (r.Status is not ("SAVED" or "PENDING" or "RETURNED")) throw new Forbidden("It is already decided and cannot be withdrawn.");
        await c.ExecuteAsync("UPDATE hr.MrfApproval SET Status = 'CANCELLED' WHERE RequisitionId = @id AND Status IN ('PENDING', 'WAITING')", new { id }, tx);
        await c.ExecuteAsync(@"UPDATE hr.Requisition SET Status = 'WITHDRAWN', CurrentStep = NULL, DecidedAt = SYSUTCDATETIME(), HrNote = COALESCE(@note, HrNote),
                UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE RequisitionId = @id", new { id, u = who.Username, note = Clean(b.Remarks, 500) }, tx);
        var res = await FullAsync(c, tx, id, who);
        await tx.CommitAsync();
        return res;
    }

    /// <summary>Employees to pick as "the employee on exit" (replacements).</summary>
    public async Task<IEnumerable<object>> ExitEmployeesAsync(string? q, int? departmentId, HrCaller who)
    {
        if (!who.Requester) throw new Forbidden("Your role cannot raise a manpower requisition.");
        await using var c = await _db.OpenAsync();
        var like = "%" + (q ?? "").Trim() + "%";
        return await c.QueryAsync(@"SELECT TOP 40 e.EmployeeId AS id, e.EmpCode AS code, CONCAT_WS(' ', e.FirstName, e.MiddleName, e.LastName) AS name,
                   dg.Name AS designation, d.Name AS department, e.IsActive AS active
              FROM hr.Employee e LEFT JOIN core.Department d ON d.DepartmentId = e.DepartmentId
              LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = e.DesignationCode
             WHERE e.FacilityId = @f AND (@dep IS NULL OR e.DepartmentId = @dep)
               AND (@q = '' OR e.EmpCode LIKE @like OR e.FirstName LIKE @like OR e.LastName LIKE @like)
             ORDER BY e.IsActive DESC, e.FirstName", new { f = who.FacilityId, dep = departmentId, q = (q ?? "").Trim(), like });
    }

    // ------------------------------------------------------------------ the route
    private static string Norm(string? s) => (s ?? "").Trim().ToUpperInvariant();

    /// <summary>"HOD, HEADHR+ROMCOM, CEO" → [[HOD], [HEADHR, ROMCOM], [CEO]]</summary>
    private static List<List<string>> ParseSteps(string? steps) =>
        System.Text.RegularExpressions.Regex.Split(steps ?? "", @"[,>;\n→]+")
            .Select(g => g.Split('+').Select(x => System.Text.RegularExpressions.Regex.Replace(x.ToUpperInvariant(), "[^A-Z0-9_]", "")).Where(x => x.Length > 0).Distinct().ToList())
            .Where(g => g.Count > 0).ToList();

    private static bool Fits(MrfRuleDto rule, MrfRouteAsk q)
    {
        var type = Norm(q.RequestType);
        var rt = Norm(rule.RequestType);
        if (rt != "ANY" && !(rt == type || (rt == "NEW_ADD" && type is "NEW" or "ADDITIONAL"))) return false;
        var med = Norm(rule.Medical);
        if (med != "ANY" && (med == "YES") != (q.IsMedical == true)) return false;
        var lvl = Norm(rule.PositionLevel);
        if (lvl != "ANY" && lvl != Norm(q.PositionLevel)) return false;
        if (rule.DepartmentId is { } d && d != q.DepartmentId) return false;
        if (!string.IsNullOrEmpty(rule.StaffCategoryCode) && rule.StaffCategoryCode != q.StaffCategoryCode) return false;
        if (rule.CtcFrom is not null || rule.CtcTo is not null)
        {
            var ctc = q.SalaryTo ?? q.SalaryFrom;
            if (ctc is null) return false;
            if (rule.CtcFrom is { } lo && ctc < lo) return false;
            if (rule.CtcTo is { } hi && ctc > hi) return false;
        }
        return true;
    }

    private const string RuleSql = @"SELECT r.RuleId AS Id, r.Name, r.RequestType, r.Medical, r.PositionLevel, r.DepartmentId, d.Name AS Department, r.StaffCategoryCode,
               r.CtcFrom, r.CtcTo, r.Steps, r.SortOrder, r.IsActive
          FROM hr.MrfRule r LEFT JOIN core.Department d ON d.DepartmentId = r.DepartmentId WHERE r.FacilityId = @f";

    private async Task<MrfRoute> RouteAsync(SqlConnection c, SqlTransaction? tx, int fac, MrfRouteAsk q, bool strict)
    {
        var rules = await c.QueryAsync<MrfRuleDto>(RuleSql + " AND r.IsActive = 1 ORDER BY r.SortOrder, r.RuleId", new { f = fac }, tx);
        var rule = rules.FirstOrDefault(x => Fits(x, q));
        if (rule is null)
        {
            if (strict) throw Invalid("route", "No approval rule fits this requisition. Ask HR to add one in HRMS › MRF approval matrix.");
            return new MrfRoute { Note = "No approval rule fits this requisition yet." };
        }
        var names = (await c.QueryAsync<MrfAuthorityDto>("SELECT Code, Name, SortOrder, IsActive FROM hr.MrfAuthority", transaction: tx)).ToDictionary(x => x.Code, x => x.Name);
        var approvers = (await c.QueryAsync<MrfApproverDto>(@"SELECT p.AuthorityCode, p.Username, COALESCE(u.DisplayName, p.Username) AS Name FROM hr.MrfApprover p
              JOIN sec.AppUser u ON u.Username = p.Username AND u.IsActive = 1
             WHERE p.FacilityId = @f AND p.IsActive = 1 AND (p.DepartmentId IS NULL OR p.DepartmentId = @dep)", new { f = fac, dep = q.DepartmentId }, tx)).ToList();
        var route = new MrfRoute { RuleId = rule.Id, Rule = rule.Name };
        var steps = ParseSteps(rule.Steps);
        for (var i = 0; i < steps.Count; i++)
            foreach (var code in steps[i])
            {
                var who = approvers.Where(a => a.AuthorityCode == code).Select(a => a.Name ?? a.Username).Distinct().ToList();
                var label = names.TryGetValue(code, out var n) ? n : code;
                if (strict && who.Count == 0)
                    throw Invalid("route", $"No approver is set for {label} in this department. Ask HR to add one in HRMS › MRF approval matrix.");
                route.Items.Add(new MrfRouteStep { Step = i + 1, Code = code, Name = label, Approvers = who });
            }
        if (strict && route.Items.Count == 0) throw Invalid("route", $"The approval rule \"{rule.Name}\" has no steps.");
        return route;
    }

    public async Task<MrfRoute> PreviewRouteAsync(MrfRouteAsk q, HrCaller who)
    {
        if (!who.Requester && !who.Can("hr.hiring.setup")) throw new Forbidden("Your role cannot raise a manpower requisition.");
        await using var c = await _db.OpenAsync();
        return await RouteAsync(c, null, who.FacilityId, q, false);
    }

    // ------------------------------------------------------------------ the matrix (hr.hiring.setup)
    public async Task<MrfMatrix> MatrixAsync(HrCaller who)
    {
        if (!(who.Viewer || who.Approver)) throw new Forbidden("You have no access to hiring.");
        await using var c = await _db.OpenAsync();
        return new MrfMatrix
        {
            Authorities = await c.QueryAsync<MrfAuthorityDto>("SELECT Code, Name, SortOrder, IsActive FROM hr.MrfAuthority ORDER BY SortOrder, Code"),
            Approvers = await c.QueryAsync<MrfApproverDto>(@"SELECT p.ApproverId AS Id, p.AuthorityCode, p.Username, u.DisplayName AS Name, p.DepartmentId, d.Name AS Department, p.IsActive
                  FROM hr.MrfApprover p LEFT JOIN sec.AppUser u ON u.Username = p.Username LEFT JOIN core.Department d ON d.DepartmentId = p.DepartmentId
                 WHERE p.FacilityId = @f ORDER BY p.AuthorityCode, d.Name, u.DisplayName", new { f = who.FacilityId }),
            Rules = await c.QueryAsync<MrfRuleDto>(RuleSql + " ORDER BY r.SortOrder, r.RuleId", new { f = who.FacilityId })
        };
    }

    private static void Setup(HrCaller who) { if (!who.Can("hr.hiring.setup")) throw new Forbidden("Only HR (MRF approval matrix) can change this."); }

    public async Task<MrfMatrix> SaveAuthorityAsync(MrfAuthorityEdit b, HrCaller who)
    {
        Setup(who);
        var code = System.Text.RegularExpressions.Regex.Replace((b.Code ?? "").ToUpperInvariant(), "[^A-Z0-9_]", "");
        if (code.Length is < 2 or > 20) throw Invalid("code", "Give a short code of 2 to 20 letters, e.g. MEDADMIN");
        var name = Clean(b.Name, 120) ?? throw Invalid("name", "Enter the name of the authority");
        await using var c = await _db.OpenAsync();
        await c.ExecuteAsync(@"MERGE hr.MrfAuthority AS t USING (SELECT @code AS Code) s ON t.Code = s.Code
            WHEN MATCHED THEN UPDATE SET Name = @name, SortOrder = @sort, IsActive = @active
            WHEN NOT MATCHED THEN INSERT (Code, Name, SortOrder, IsActive) VALUES (@code, @name, @sort, @active);",
            new { code, name, sort = b.SortOrder ?? 100, active = b.IsActive ?? true });
        return await MatrixAsync(who);
    }

    public async Task<MrfMatrix> SaveApproverAsync(int? id, MrfApproverEdit b, HrCaller who)
    {
        Setup(who);
        await using var c = await _db.OpenAsync();
        var code = Norm(b.AuthorityCode);
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.MrfAuthority WHERE Code = @code", new { code }) == 0) throw Invalid("authorityCode", "Choose the authority");
        var user = (b.Username ?? "").Trim();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sec.AppUser WHERE Username = @user", new { user }) == 0) throw Invalid("username", "Choose a user");
        if (b.DepartmentId is { } dep && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE DepartmentId = @dep", new { dep }) == 0)
            throw Invalid("departmentId", "No such department");
        var dup = await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM hr.MrfApprover WHERE FacilityId = @f AND AuthorityCode = @code AND Username = @user
              AND ((DepartmentId IS NULL AND @dep IS NULL) OR DepartmentId = @dep) AND ApproverId <> ISNULL(@id, 0)", new { f = who.FacilityId, code, user, dep = b.DepartmentId, id });
        if (dup > 0) throw Invalid("username", "This person is already an approver for that authority and department");
        if (id is null)
            await c.ExecuteAsync(@"INSERT hr.MrfApprover (FacilityId, AuthorityCode, Username, DepartmentId, IsActive, CreatedBy) VALUES (@f, @code, @user, @dep, @active, @by)",
                new { f = who.FacilityId, code, user, dep = b.DepartmentId, active = b.IsActive ?? true, by = who.Username });
        else if (await c.ExecuteAsync(@"UPDATE hr.MrfApprover SET AuthorityCode = @code, Username = @user, DepartmentId = @dep, IsActive = @active WHERE ApproverId = @id AND FacilityId = @f",
                     new { f = who.FacilityId, code, user, dep = b.DepartmentId, active = b.IsActive ?? true, id }) == 0) throw new NotFound("No such approver");
        return await MatrixAsync(who);
    }

    public async Task<MrfMatrix> SaveRuleAsync(int? id, MrfRuleEdit b, HrCaller who)
    {
        Setup(who);
        var name = Clean(b.Name, 150) ?? throw Invalid("name", "Name the rule");
        var type = Norm(b.RequestType); if (type == "") type = "ANY";
        if (type is not ("ANY" or "REPLACEMENT" or "NEW_ADD" or "NEW" or "ADDITIONAL")) throw Invalid("requestType", "Choose the request type");
        var med = Norm(b.Medical); if (med == "") med = "ANY";
        if (med is not ("ANY" or "YES" or "NO")) throw Invalid("medical", "Choose any, yes or no");
        var lvl = Norm(b.PositionLevel); if (lvl == "") lvl = "ANY";
        if (lvl is not ("ANY" or "SENIOR" or "JUNIOR")) throw Invalid("positionLevel", "Choose the position level");
        if (b.CtcFrom is < 0 || b.CtcTo is < 0 || (b.CtcFrom is { } lo && b.CtcTo is { } hi && hi < lo)) throw Invalid("ctcTo", "The CTC band is not right");
        await using var c = await _db.OpenAsync();
        var steps = ParseSteps(b.Steps);
        if (steps.Count == 0) throw Invalid("steps", "Enter the steps, e.g. HOD, HEADHR+ROMCOM, CEO");
        var known = (await c.QueryAsync<string>("SELECT Code FROM hr.MrfAuthority WHERE IsActive = 1")).ToHashSet();
        var unknown = steps.SelectMany(x => x).Where(x => !known.Contains(x)).Distinct().ToList();
        if (unknown.Count > 0) throw Invalid("steps", "Unknown authority: " + string.Join(", ", unknown) + ". Add it under Authorities first.");
        var stepText = string.Join(", ", steps.Select(g => string.Join("+", g)));
        string? cat = null;
        await using (var tx = (SqlTransaction)await c.BeginTransactionAsync())
        {
            if (b.DepartmentId is not null) await DeptAsync(c, tx, b.DepartmentId);
            cat = await LookupAsync(c, tx, "STAFF_CAT", b.StaffCategoryCode, "staffCategoryCode");
            var p = new { f = who.FacilityId, name, type, med, lvl, dep = b.DepartmentId, cat, lo = b.CtcFrom, hi = b.CtcTo, steps = stepText, sort = b.SortOrder ?? 100, active = b.IsActive ?? true, by = who.Username, id };
            if (id is null)
                await c.ExecuteAsync(@"INSERT hr.MrfRule (FacilityId, Name, RequestType, Medical, PositionLevel, DepartmentId, StaffCategoryCode, CtcFrom, CtcTo, Steps, SortOrder, IsActive, UpdatedBy)
                    VALUES (@f, @name, @type, @med, @lvl, @dep, @cat, @lo, @hi, @steps, @sort, @active, @by)", p, tx);
            else if (await c.ExecuteAsync(@"UPDATE hr.MrfRule SET Name = @name, RequestType = @type, Medical = @med, PositionLevel = @lvl, DepartmentId = @dep, StaffCategoryCode = @cat,
                        CtcFrom = @lo, CtcTo = @hi, Steps = @steps, SortOrder = @sort, IsActive = @active, UpdatedBy = @by, UpdatedAt = SYSUTCDATETIME() WHERE RuleId = @id AND FacilityId = @f", p, tx) == 0)
                throw new NotFound("No such rule");
            await tx.CommitAsync();
        }
        return await MatrixAsync(who);
    }
}
