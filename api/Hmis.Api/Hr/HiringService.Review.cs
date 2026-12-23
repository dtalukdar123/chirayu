using Dapper;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Hr;

/// <summary>
/// Candidate review (change 083), as in the JMCHRC recruitment portal.
///   Scope    HR (hr.hiring.manage) and hr.hiring.reviewall see every application; hr.hiring.review sees those fitting ANY of
///            their active hr.ReviewScope rows (position type = the opening's staff category, department, sub-department;
///            a blank field fits everything).
///   Review   status (a stage of the screening part of the pipeline), sub-department / speciality and comments; a save that
///            changes nothing adds nothing; every change adds a row to hr.ApplicationReview.
///   Move     the post applied for can be corrected (the application moves to another opening), with a reason in the log.
/// </summary>
public sealed partial class HiringService
{
    /// <summary>Statuses a reviewer may set, and the stages from which they may set them (later stages belong to interviews and offers).</summary>
    private static readonly string[] ReviewStages = { "APPLIED", "SHORTLISTED", "TO_INTERVIEW", "ON_HOLD", "DATABANK", "WITHDRAWN", "REJECTED" };

    // the scope test, for a query with aliases a (hr.Application) and o (hr.Opening)
    private const string ScopeSql = @"EXISTS (SELECT 1 FROM hr.ReviewScope s WHERE s.FacilityId = a.FacilityId AND s.Username = @u AND s.IsActive = 1
            AND (s.StaffCategoryCode IS NULL OR s.StaffCategoryCode = o.StaffCategoryCode)
            AND (s.DepartmentId IS NULL OR s.DepartmentId = o.DepartmentId)
            AND (s.SubDepartment IS NULL OR s.SubDepartment = a.SubDepartment))";
    private static string Scope(HrCaller who) => who.ReviewAll ? "1 = 1" : ScopeSql;

    private static async Task<bool> InReviewScopeAsync(SqlConnection c, SqlTransaction? tx, int appId, HrCaller who)
    {
        if (!who.Reviewer) return false;
        return await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Application a JOIN hr.Opening o ON o.OpeningId = a.OpeningId WHERE a.ApplicationId = @appId AND a.FacilityId = @f AND " + Scope(who),
            new { appId, f = who.FacilityId, u = who.Username }, tx) > 0;
    }
    private static void MustReview(HrCaller who) { if (!who.Reviewer) throw new Forbidden("You are not a candidate reviewer."); }

    // ------------------------------------------------------------------ the candidate's file (from the careers page or HR)
    private sealed record FileClean(ApplyInput B, string? Pin1, string? Pin2, List<QualIn> Q, List<ExpIn> E, List<RefIn> R, List<PubIn> P);

    private static FileClean CleanFile(ApplyInput b)
    {
        static string? Pin(string? p, string field)
        {
            var x = (p ?? "").Trim();
            if (x.Length == 0) return null;
            if (x.Length != 6 || !x.All(char.IsDigit)) throw Invalid(field, "Enter a 6-digit PIN code");
            return x;
        }
        static bool Month(string? m) => m is null || System.Text.RegularExpressions.Regex.IsMatch(m, @"^(19|20)\d\d-(0[1-9]|1[0-2])$");
        static bool Year(string? y) => y is null || System.Text.RegularExpressions.Regex.IsMatch(y, @"^(19|20)\d\d$");
        var q = (b.Qualifications ?? new()).Where(x => !string.IsNullOrWhiteSpace(x.Qualification) || !string.IsNullOrWhiteSpace(x.Level)).ToList();
        var e = (b.Experience ?? new()).Where(x => !string.IsNullOrWhiteSpace(x.Employer)).ToList();
        var r = (b.References ?? new()).Where(x => !string.IsNullOrWhiteSpace(x.Name)).ToList();
        var p = (b.Publications ?? new()).Where(x => !string.IsNullOrWhiteSpace(x.Title)).ToList();
        if (q.Count > 12) throw Invalid("qualifications", "Up to 12 qualifications");
        if (e.Count > 15) throw Invalid("experience", "Up to 15 jobs");
        if (r.Count > 3) throw Invalid("references", "Up to 3 references");
        if (p.Count > 50) throw Invalid("publications", "Up to 50 publications");
        foreach (var x in q)
        {
            if (string.IsNullOrWhiteSpace(x.Qualification)) throw Invalid("qualifications", "Enter the name of each qualification");
            if (!Year(Clean(x.PassingYear, 4))) throw Invalid("qualifications", "The passing year must be like 2019");
        }
        foreach (var x in e)
        {
            if (!Month(Clean(x.FromMonth, 7)) || !Month(Clean(x.ToMonth, 7))) throw Invalid("experience", "Experience dates must be month and year");
            if (Clean(x.FromMonth, 7) is { } f && Clean(x.ToMonth, 7) is { } t && string.CompareOrdinal(t, f) < 0) throw Invalid("experience", $"Check the dates at {x.Employer}");
        }
        foreach (var x in r)
        {
            var m = new string((x.Contact ?? "").Where(char.IsDigit).ToArray());
            if (m.Length > 0 && !MobileRx().IsMatch(m.Length == 12 && m.StartsWith("91") ? m[2..] : m)) throw Invalid("references", $"Check the mobile number of {x.Name}");
            if (Clean(x.Email, 120) is { } em && !EmailRx().IsMatch(em)) throw Invalid("references", $"Check the email of {x.Name}");
        }
        foreach (var x in p) if (!Year(Clean(x.Year, 4))) throw Invalid("publications", "The publication year must be like 2021");
        if (b.TotalPublications is < 0 or > 5000) throw Invalid("totalPublications", "Check the number of publications");
        return new FileClean(b, Pin(b.PermPincode, "permPincode"), Pin(b.CurPincode, "curPincode"), q, e, r, p);
    }

    private static async Task SaveFileAsync(SqlConnection c, SqlTransaction tx, int candidateId, int appId, FileClean f)
    {
        var b = f.B;
        await c.ExecuteAsync(@"UPDATE hr.Candidate SET Category = COALESCE(@cat, Category), PermAddress = COALESCE(@pa, PermAddress), PermCity = COALESCE(@pc, PermCity),
                PermDistrict = COALESCE(@pd, PermDistrict), PermState = COALESCE(@ps, PermState), PermPincode = COALESCE(@pp, PermPincode), CurAddress = COALESCE(@ca, CurAddress),
                CurDistrict = COALESCE(@cd, CurDistrict), CurState = COALESCE(@cs, CurState), CurPincode = COALESCE(@cp, CurPincode), CurrentlyWorking = COALESCE(@cw, CurrentlyWorking),
                RegistrationNo = COALESCE(@reg, RegistrationNo), HprId = COALESCE(@hpr, HprId), Association = COALESCE(@asn, Association),
                TotalPublications = COALESCE(@tp, TotalPublications), Patents = COALESCE(@pat, Patents)
            WHERE CandidateId = @candidateId",
            new
            {
                cat = Clean(b.Category, 30), pa = Clean(b.PermAddress, 300), pc = Clean(b.PermCity, 80), pd = Clean(b.PermDistrict, 80), ps = Clean(b.PermState, 60), pp = f.Pin1,
                ca = Clean(b.CurAddress, 300), cd = Clean(b.CurDistrict, 80), cs = Clean(b.CurState, 60), cp = f.Pin2, cw = b.CurrentlyWorking, reg = Clean(b.RegistrationNo, 60),
                hpr = Clean(b.HprId, 30), asn = Clean(b.Association, 200), tp = b.TotalPublications, pat = Clean(b.Patents, 300), candidateId
            }, tx);
        var i = 0;
        foreach (var x in f.Q)
            await c.ExecuteAsync(@"INSERT hr.AppQualification (ApplicationId, SortOrder, Level, Qualification, Specialization, Institution, PassingYear, Marks)
                VALUES (@appId, @n, @lv, @q, @sp, @ins, @yr, @mk)", new { appId, n = ++i, lv = Clean(x.Level, 40) ?? "Other", q = Clean(x.Qualification, 150), sp = Clean(x.Specialization, 150),
                ins = Clean(x.Institution, 200), yr = Clean(x.PassingYear, 4), mk = Clean(x.Marks, 20) }, tx);
        i = 0;
        foreach (var x in f.E)
            await c.ExecuteAsync(@"INSERT hr.AppExperience (ApplicationId, SortOrder, Employer, Designation, FromMonth, ToMonth, IsCurrent, Duties)
                VALUES (@appId, @n, @em, @de, @fm, @tm, @cur, @du)", new { appId, n = ++i, em = Clean(x.Employer, 200), de = Clean(x.Designation, 150), fm = Clean(x.FromMonth, 7),
                tm = x.IsCurrent == true ? null : Clean(x.ToMonth, 7), cur = x.IsCurrent == true, du = Clean(x.Duties, 500) }, tx);
        i = 0;
        foreach (var x in f.R)
            await c.ExecuteAsync(@"INSERT hr.AppReference (ApplicationId, RefNo, Name, Designation, Organization, Contact, Email) VALUES (@appId, @n, @nm, @de, @org, @ct, @em)",
                new { appId, n = ++i, nm = Clean(x.Name, 120), de = Clean(x.Designation, 150), org = Clean(x.Organization, 200),
                      ct = Clean(new string((x.Contact ?? "").Where(char.IsDigit).ToArray()), 15), em = Clean(x.Email, 120) }, tx);
        i = 0;
        foreach (var x in f.P)
            await c.ExecuteAsync(@"INSERT hr.AppPublication (ApplicationId, SortOrder, Title, Journal, PubYear, Authorship, IndexedIn, Pmid) VALUES (@appId, @n, @t, @j, @y, @au, @ix, @pm)",
                new { appId, n = ++i, t = Clean(x.Title, 400), j = Clean(x.Journal, 200), y = Clean(x.Year, 4), au = Clean(x.Authorship, 40), ix = Clean(x.IndexedIn, 100), pm = Clean(x.Pmid, 30) }, tx);
    }

    // ------------------------------------------------------------------ the review tree and lists
    /// <summary>Counts by Position type › Department › Designation (opening): total and pending review. Assigned empty pairs are listed too.</summary>
    public async Task<object> ReviewTreeAsync(HrCaller who)
    {
        MustReview(who);
        await using var c = await _db.OpenAsync();
        var rows = await c.QueryAsync<ReviewCountRow>(@"
            SELECT o.StaffCategoryCode, COALESCE(sc.Name, N'Not specified') AS PositionType, o.DepartmentId, d.Name AS Department, o.OpeningId, o.Title AS Designation, o.Code AS OpeningCode,
                   COUNT(*) AS Total, SUM(CASE WHEN a.Stage = 'APPLIED' THEN 1 ELSE 0 END) AS Pending
              FROM hr.Application a JOIN hr.Opening o ON o.OpeningId = a.OpeningId JOIN core.Department d ON d.DepartmentId = o.DepartmentId
              LEFT JOIN core.LookupValue sc ON sc.TypeCode = 'STAFF_CAT' AND sc.Code = o.StaffCategoryCode
             WHERE a.FacilityId = @f AND " + Scope(who) + @"
             GROUP BY o.StaffCategoryCode, sc.Name, o.DepartmentId, d.Name, o.OpeningId, o.Title, o.Code", new { f = who.FacilityId, u = who.Username });
        var scopes = who.ReviewAll ? Enumerable.Empty<ReviewScopeDto>() : await MyScopesAsync(c, who);
        return new { allScope = who.ReviewAll, rows, scopes };
    }

    private static async Task<IEnumerable<ReviewScopeDto>> MyScopesAsync(SqlConnection c, HrCaller who) =>
        await c.QueryAsync<ReviewScopeDto>(@"SELECT s.ScopeId AS Id, s.Username, s.StaffCategoryCode, s.DepartmentId, d.Name AS Department, s.SubDepartment, s.IsActive
              FROM hr.ReviewScope s LEFT JOIN core.Department d ON d.DepartmentId = s.DepartmentId WHERE s.FacilityId = @f AND s.Username = @u AND s.IsActive = 1",
            new { f = who.FacilityId, u = who.Username });

    /// <summary>Candidates in scope: of one opening, or of a position type / department, or a search across the scope.</summary>
    public async Task<IEnumerable<ApplicationRow>> ReviewListAsync(int? openingId, string? category, int? departmentId, string? stage, string? q, HrCaller who)
    {
        MustReview(who);
        var where = new List<string> { "a.FacilityId = @f", Scope(who) };
        if (openingId is not null) where.Add("a.OpeningId = @openingId");
        if (departmentId is not null) where.Add("o.DepartmentId = @departmentId");
        if (category is not null) where.Add(category == "-" ? "o.StaffCategoryCode IS NULL" : "o.StaffCategoryCode = @category");
        if (!string.IsNullOrWhiteSpace(stage)) where.Add("a.Stage = @stage");
        if (!string.IsNullOrWhiteSpace(q)) where.Add("(c.Name LIKE @like OR c.Mobile LIKE @like OR a.AppNo LIKE @like OR c.Email LIKE @like OR c.Qualification LIKE @like)");
        if (openingId is null && departmentId is null && category is null && string.IsNullOrWhiteSpace(q) && string.IsNullOrWhiteSpace(stage)) where.Add("a.Stage = 'APPLIED'");
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<ApplicationRow>(AppSql + " WHERE " + string.Join(" AND ", where) + " ORDER BY a.CreatedAt DESC",
            new { f = who.FacilityId, u = who.Username, openingId, departmentId, category, stage = (stage ?? "").Trim().ToUpperInvariant(), like = "%" + (q ?? "").Trim() + "%" });
    }

    /// <summary>The review page: the application, the whole file and the history.</summary>
    public async Task<ReviewFileDto> ReviewFileAsync(int id, HrCaller who)
    {
        MustReview(who);
        await using var c = await _db.OpenAsync();
        return await FileAsync(c, null, id, who);
    }

    private async Task<ReviewFileDto> FileAsync(SqlConnection c, SqlTransaction? tx, int id, HrCaller who)
    {
        if (!await InReviewScopeAsync(c, tx, id, who)) throw new Forbidden("This application is outside your assigned review scope.");
        var app = await LoadAsync(c, tx, id, who.FacilityId);
        var f = new ReviewFileDto
        {
            App = app,
            File = await c.QuerySingleAsync<CandidateFileDto>(@"SELECT c.Category, c.PermAddress, c.PermCity, c.PermDistrict, c.PermState, c.PermPincode, c.CurAddress, c.City AS CurCity,
                    c.CurDistrict, c.CurState, c.CurPincode, c.CurrentlyWorking, c.RegistrationNo, c.HprId, c.Association, c.TotalPublications, c.Patents
                  FROM hr.Candidate c WHERE c.CandidateId = @cid", new { cid = app.Row.CandidateId }, tx),
            ReviewComments = await c.ExecuteScalarAsync<string?>("SELECT ReviewComments FROM hr.Application WHERE ApplicationId = @id", new { id }, tx),
            Qualifications = (await c.QueryAsync<QualDto>("SELECT Level, Qualification, Specialization, Institution, PassingYear, Marks FROM hr.AppQualification WHERE ApplicationId = @id ORDER BY SortOrder", new { id }, tx)).ToList(),
            Experience = (await c.QueryAsync<ExpDto>("SELECT Employer, Designation, FromMonth, ToMonth, IsCurrent, Duties FROM hr.AppExperience WHERE ApplicationId = @id ORDER BY SortOrder", new { id }, tx)).ToList(),
            References = (await c.QueryAsync<RefDto>("SELECT RefNo, Name, Designation, Organization, Contact, Email FROM hr.AppReference WHERE ApplicationId = @id ORDER BY RefNo", new { id }, tx)).ToList(),
            Publications = (await c.QueryAsync<PubDto>("SELECT Title, Journal, PubYear, Authorship, IndexedIn, Pmid FROM hr.AppPublication WHERE ApplicationId = @id ORDER BY SortOrder", new { id }, tx)).ToList(),
            Reviews = (await c.QueryAsync<ReviewDto>(@"SELECT ReviewId AS Id, Stage, SubDepartment, Comments, ReviewedBy, ReviewerName, Action, ChangedFields, ReviewedAt
                  FROM hr.ApplicationReview WHERE ApplicationId = @id ORDER BY ReviewedAt DESC, ReviewId DESC", new { id }, tx)).ToList(),
            Corrections = (await c.QueryAsync<LogDto>("SELECT At, DoneBy, Action, Note FROM hr.ApplicationLog WHERE ApplicationId = @id AND Action LIKE N'Post corrected%' ORDER BY At DESC", new { id }, tx)).ToList()
        };
        f.CanSetStatus = ReviewStages.Contains(app.Row.Stage);
        f.CanMove = app.Row.Stage is "APPLIED" or "SHORTLISTED" or "TO_INTERVIEW" or "ON_HOLD" or "DATABANK";
        return f;
    }

    private static string Norm2(string? s) => (s ?? "").Trim();

    /// <summary>Save a review: status, sub-department / speciality, comments. Nothing changed → nothing added.</summary>
    public async Task<object> SaveReviewAsync(int id, ReviewInput b, HrCaller who)
    {
        MustReview(who);
        var to = (b.Stage ?? "").Trim().ToUpperInvariant();
        if (!ReviewStages.Contains(to)) throw Invalid("stage", "Choose the review status");
        var sub = Clean(b.SubDepartment, 120);
        var cmt = Clean(b.Comments, 2000);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await c.ExecuteAsync("SELECT 1 FROM hr.Application WITH (UPDLOCK, HOLDLOCK) WHERE ApplicationId = @id", new { id }, tx);
        if (!await InReviewScopeAsync(c, tx, id, who)) throw new Forbidden("This application is outside your assigned review scope.");
        var cur = await c.QuerySingleOrDefaultAsync<(string Stage, string? Sub, string? Cmt)>("SELECT Stage, SubDepartment, ReviewComments FROM hr.Application WHERE ApplicationId = @id", new { id }, tx);
        var changed = new List<string>();
        if (cur.Stage != to)
        {
            if (!ReviewStages.Contains(cur.Stage)) throw new Forbidden("This candidate is past screening (interviews or offer): the status is changed there, not in review.");
            changed.Add("Review status");
        }
        if (Norm2(cur.Sub) != Norm2(sub)) changed.Add("Sub-department / speciality");
        if (Norm2(cur.Cmt) != Norm2(cmt)) changed.Add("Reviewer comments");
        if (changed.Count == 0) return new { changed = false, message = "No changes: nothing was added to the review history.", file = await FileAsync(c, tx, id, who) };
        var name = await c.ExecuteScalarAsync<string?>("SELECT DisplayName FROM sec.AppUser WHERE Username = @u", new { u = who.Username }, tx) ?? who.Username;
        var first = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.ApplicationReview WHERE ApplicationId = @id", new { id }, tx) == 0;
        await c.ExecuteAsync(@"UPDATE hr.Application SET Stage = @to, StageAt = CASE WHEN Stage = @to THEN StageAt ELSE SYSUTCDATETIME() END, SubDepartment = @sub, ReviewComments = @cmt,
                ReviewedBy = @u, ReviewedByName = @name, ReviewedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE ApplicationId = @id",
            new { to, sub, cmt, u = who.Username, name, id }, tx);
        await c.ExecuteAsync(@"INSERT hr.ApplicationReview (ApplicationId, Stage, SubDepartment, Comments, ReviewedBy, ReviewerName, Action, ChangedFields)
            VALUES (@id, @to, @sub, @cmt, @u, @name, @act, @chg)", new { id, to, sub, cmt, u = who.Username, name, act = first ? "Review created" : "Review updated", chg = string.Join(", ", changed) }, tx);
        if (cur.Stage != to) await LogAsync(c, tx, id, who.Username, $"Review: {Stage(cur.Stage)} → {Stage(to)}", cmt);
        var file = await FileAsync(c, tx, id, who);
        await tx.CommitAsync();
        return new { changed = true, message = "Review saved.", file };
    }

    /// <summary>The same status for many candidates: all in scope and still in screening, or nothing changes.</summary>
    public async Task<object> BulkReviewAsync(BulkReviewInput b, HrCaller who)
    {
        MustReview(who);
        var to = (b.Stage ?? "").Trim().ToUpperInvariant();
        if (!ReviewStages.Contains(to)) throw Invalid("stage", "Choose the review status");
        var ids = (b.Ids ?? new()).Distinct().ToList();
        if (ids.Count == 0) throw Invalid("ids", "Select at least one candidate");
        if (ids.Count > 500) throw Invalid("ids", "Up to 500 candidates at a time");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var rows = (await c.QueryAsync<(int Id, string Stage)>("SELECT a.ApplicationId, a.Stage FROM hr.Application a WITH (UPDLOCK) JOIN hr.Opening o ON o.OpeningId = a.OpeningId WHERE a.ApplicationId IN @ids AND a.FacilityId = @f AND " + Scope(who),
            new { ids, f = who.FacilityId, u = who.Username }, tx)).ToList();
        if (rows.Count != ids.Count) throw new Forbidden("One or more selected candidates are outside your review scope. Refresh the page and try again.");
        var past = rows.Where(r => !ReviewStages.Contains(r.Stage)).ToList();
        if (past.Count > 0) throw Invalid("ids", $"{past.Count} of the selected candidates are past screening (interviews or offer); leave them out.");
        var name = await c.ExecuteScalarAsync<string?>("SELECT DisplayName FROM sec.AppUser WHERE Username = @u", new { u = who.Username }, tx) ?? who.Username;
        var done = 0;
        foreach (var r in rows.Where(r => r.Stage != to))
        {
            await c.ExecuteAsync(@"UPDATE hr.Application SET Stage = @to, StageAt = SYSUTCDATETIME(), ReviewedBy = @u, ReviewedByName = @name, ReviewedAt = SYSUTCDATETIME(),
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE ApplicationId = @id", new { to, u = who.Username, name, id = r.Id }, tx);
            await c.ExecuteAsync(@"INSERT hr.ApplicationReview (ApplicationId, Stage, SubDepartment, Comments, ReviewedBy, ReviewerName, Action, ChangedFields)
                SELECT ApplicationId, Stage, SubDepartment, ReviewComments, @u, @name, N'Bulk status', N'Review status' FROM hr.Application WHERE ApplicationId = @id", new { u = who.Username, name, id = r.Id }, tx);
            await LogAsync(c, tx, r.Id, who.Username, $"Review: {Stage(r.Stage)} → {Stage(to)}", "Bulk status change");
            done++;
        }
        await tx.CommitAsync();
        return new { updated = done, skipped = rows.Count - done, message = done == 0 ? "No status changes were needed." : $"{done} candidate(s) updated." };
    }

    /// <summary>Openings a post can be corrected to (not closed), within the caller's scope by department and position type.</summary>
    public async Task<IEnumerable<object>> MoveTargetsAsync(HrCaller who)
    {
        MustReview(who);
        await using var c = await _db.OpenAsync();
        var scoped = who.ReviewAll ? "" : @" AND EXISTS (SELECT 1 FROM hr.ReviewScope s WHERE s.FacilityId = o.FacilityId AND s.Username = @u AND s.IsActive = 1
                AND (s.StaffCategoryCode IS NULL OR s.StaffCategoryCode = o.StaffCategoryCode) AND (s.DepartmentId IS NULL OR s.DepartmentId = o.DepartmentId))";
        return await c.QueryAsync(@"SELECT o.OpeningId AS id, o.Code AS code, o.Title AS title, d.Name AS department, COALESCE(sc.Name, N'Not specified') AS positionType, o.Status AS status
              FROM hr.Opening o JOIN core.Department d ON d.DepartmentId = o.DepartmentId LEFT JOIN core.LookupValue sc ON sc.TypeCode = 'STAFF_CAT' AND sc.Code = o.StaffCategoryCode
             WHERE o.FacilityId = @f AND o.Status <> 'CLOSED'" + scoped + " ORDER BY sc.Name, d.Name, o.Title", new { f = who.FacilityId, u = who.Username });
    }

    /// <summary>Correct the post applied for: the application moves to another opening (reason kept in the log).</summary>
    public async Task<ReviewFileDto> MoveApplicationAsync(int id, MoveInput b, HrCaller who)
    {
        MustReview(who);
        var reason = Clean(b.Reason, 500) ?? throw Invalid("reason", "Say why the post is corrected (e.g. the applicant chose the wrong department)");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        if (!await InReviewScopeAsync(c, tx, id, who)) throw new Forbidden("This application is outside your assigned review scope.");
        var a = await c.QuerySingleAsync<(int OpeningId, int CandidateId, string Stage, string Title)>(
            "SELECT a.OpeningId, a.CandidateId, a.Stage, o.Title FROM hr.Application a JOIN hr.Opening o ON o.OpeningId = a.OpeningId WHERE a.ApplicationId = @id", new { id }, tx);
        if (a.Stage is not ("APPLIED" or "SHORTLISTED" or "TO_INTERVIEW" or "ON_HOLD" or "DATABANK")) throw new Forbidden("Only a candidate still in screening can be moved to another post.");
        var targets = await MoveTargetsAsync(who);
        var to = await c.QuerySingleOrDefaultAsync<(int Id, string Title, string Status)>("SELECT OpeningId, Title, Status FROM hr.Opening WHERE OpeningId = @o AND FacilityId = @f",
            new { o = b.OpeningId, f = who.FacilityId }, tx);
        if (to.Id == 0 || to.Status == "CLOSED" || !targets.Any(t => (int)((dynamic)t).id == to.Id)) throw Invalid("openingId", "Choose an open job within your scope");
        if (to.Id == a.OpeningId) throw Invalid("openingId", "That is the post already applied for");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Application WHERE OpeningId = @o AND CandidateId = @cand", new { o = to.Id, cand = a.CandidateId }, tx) > 0)
            throw new OpdConflict("The candidate has already applied for that post.");
        await c.ExecuteAsync("UPDATE hr.Application SET OpeningId = @o, SubDepartment = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE ApplicationId = @id", new { o = to.Id, u = who.Username, id }, tx);
        await LogAsync(c, tx, id, who.Username, $"Post corrected: {a.Title} → {to.Title}", reason);
        // the new post may be outside the reviewer's sub-department scope: the file is read with HR-wide rights only if still in scope
        var res = await InReviewScopeAsync(c, tx, id, who) ? await FileAsync(c, tx, id, who) : new ReviewFileDto { App = await LoadAsync(c, tx, id, who.FacilityId) };
        await tx.CommitAsync();
        return res;
    }

    // ------------------------------------------------------------------ reviewer scopes (hr.hiring.setup)
    public async Task<IEnumerable<ReviewScopeDto>> ScopesAsync(HrCaller who)
    {
        if (!(who.Can("hr.hiring.setup") || who.Hr)) throw new Forbidden("Only HR sees the reviewer scopes.");
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<ReviewScopeDto>(@"SELECT s.ScopeId AS Id, s.Username, u.DisplayName AS Name, s.StaffCategoryCode, s.DepartmentId, d.Name AS Department, s.SubDepartment, s.IsActive
              FROM hr.ReviewScope s LEFT JOIN sec.AppUser u ON u.Username = s.Username LEFT JOIN core.Department d ON d.DepartmentId = s.DepartmentId
             WHERE s.FacilityId = @f ORDER BY u.DisplayName, s.Username, d.Name", new { f = who.FacilityId });
    }

    public async Task<IEnumerable<ReviewScopeDto>> SaveScopeAsync(int? id, ScopeEdit b, HrCaller who)
    {
        if (!who.Can("hr.hiring.setup")) throw new Forbidden("Only HR (approval matrix and scopes) can change reviewer scopes.");
        var user = (b.Username ?? "").Trim();
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sec.AppUser WHERE Username = @user", new { user }) == 0) throw Invalid("username", "Choose a user");
        string? cat;
        await using (var tx = (SqlTransaction)await c.BeginTransactionAsync())
        {
            cat = await LookupAsync(c, tx, "STAFF_CAT", b.StaffCategoryCode, "staffCategoryCode");
            if (b.DepartmentId is not null) await DeptAsync(c, tx, b.DepartmentId);
            await tx.CommitAsync();
        }
        var p = new { f = who.FacilityId, user, cat, dep = b.DepartmentId, sub = Clean(b.SubDepartment, 120), on = b.IsActive ?? true, by = who.Username, id };
        if (id is null)
            await c.ExecuteAsync("INSERT hr.ReviewScope (FacilityId, Username, StaffCategoryCode, DepartmentId, SubDepartment, IsActive, CreatedBy) VALUES (@f, @user, @cat, @dep, @sub, @on, @by)", p);
        else if (await c.ExecuteAsync("UPDATE hr.ReviewScope SET Username = @user, StaffCategoryCode = @cat, DepartmentId = @dep, SubDepartment = @sub, IsActive = @on WHERE ScopeId = @id AND FacilityId = @f", p) == 0)
            throw new NotFound("No such scope");
        return await ScopesAsync(who);
    }

    /// <summary>Sub-departments used so far (to pick from while reviewing).</summary>
    public async Task<IEnumerable<string>> SubDepartmentsAsync(HrCaller who)
    {
        MustReview(who);
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<string>(@"SELECT DISTINCT x FROM (SELECT SubDepartment AS x FROM hr.Application WHERE FacilityId = @f
              UNION SELECT SubDepartment FROM hr.ReviewScope WHERE FacilityId = @f) t WHERE x IS NOT NULL ORDER BY x", new { f = who.FacilityId });
    }
}
