using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Emr;

/// <summary>Whose patients a login may see in the Doctor Workbench (change 075).</summary>
public sealed class DoctorScope
{
    public bool All { get; set; }
    public MyDoctor? Me { get; set; }
    public HashSet<int> Doctors { get; set; } = new();
    public bool Allows(int doctorId) => All || Doctors.Contains(doctorId);
}

public sealed class WorkbenchDoctor
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int DepartmentId { get; set; }
    public string DepartmentName { get; set; } = "";
    public int Total { get; set; }
    public int Waiting { get; set; }
    public int Done { get; set; }
}

public sealed class AccessUserDto
{
    public int UserId { get; set; }
    public string Username { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? Roles { get; set; }
    public int? DoctorId { get; set; }
    public string? DoctorName { get; set; }
    public string? DoctorDepartment { get; set; }
    public bool Configured { get; set; }
    public bool AllDoctors { get; set; }
    public bool OwnDepartment { get; set; }
    public bool AllByRole { get; set; }
    public List<int> DepartmentIds { get; set; } = new();
    public List<int> DoctorIds { get; set; } = new();
}

public sealed record AccessEdit(bool? UseDefault, bool? AllDoctors, bool? OwnDepartment, List<int>? DepartmentIds, List<int>? DoctorIds);

public sealed class DoctorAccessService
{
    private readonly Db _db;
    public DoctorAccessService(Db db) { _db = db; }

    private static Task<MyDoctor?> Me(SqlConnection c, string username) =>
        c.QuerySingleOrDefaultAsync<MyDoctor>(@"SELECT TOP 1 d.DoctorId AS Id, d.FullName AS Name, d.DepartmentId, dep.Name AS DepartmentName
              FROM opd.Doctor d JOIN sec.AppUser u ON u.UserId = d.UserId JOIN core.Department dep ON dep.DepartmentId = d.DepartmentId
             WHERE u.Username = @username AND d.IsActive = 1", new { username });

    /// <summary>
    /// all: the login is an administrator or has emr.alldoctors. Otherwise: no setting → own patients for a doctor, everyone for a non-doctor;
    /// a setting → own patients + own department (head) + chosen departments + chosen doctors, or all.
    /// </summary>
    internal static async Task<DoctorScope> ScopeAsync(SqlConnection c, string username, bool all)
    {
        var s = new DoctorScope { Me = await Me(c, username) };
        if (all) { s.All = true; return s; }
        var row = await c.QuerySingleOrDefaultAsync<AccessRow>(@"SELECT a.UserId, a.AllDoctors, a.OwnDepartment
              FROM emr.DoctorAccess a JOIN sec.AppUser u ON u.UserId = a.UserId WHERE u.Username = @username", new { username });
        if (row is null) { if (s.Me is null) s.All = true; else s.Doctors.Add(s.Me.Id); return s; }
        if (row.AllDoctors) { s.All = true; return s; }
        if (s.Me is not null) s.Doctors.Add(s.Me.Id);
        var ids = await c.QueryAsync<int>(@"SELECT d.DoctorId FROM opd.Doctor d
              WHERE (@ownDept = 1 AND d.DepartmentId = @myDept)
                 OR d.DepartmentId IN (SELECT i.DepartmentId FROM emr.DoctorAccessItem i WHERE i.UserId = @uid AND i.DepartmentId IS NOT NULL)
                 OR d.DoctorId IN (SELECT i.DoctorId FROM emr.DoctorAccessItem i WHERE i.UserId = @uid AND i.DoctorId IS NOT NULL)",
            new { ownDept = row.OwnDepartment && s.Me is not null, myDept = s.Me?.DepartmentId ?? 0, uid = row.UserId });
        foreach (var i in ids) s.Doctors.Add(i);
        return s;
    }

    /// <summary>A visit may be opened when its doctor is allowed, or the patient has an open referral to this doctor or their department.</summary>
    internal static async Task EnsureVisitAsync(SqlConnection c, long visitId, int facilityId, string username, bool all)
    {
        if (all) return;
        var v = await c.QuerySingleOrDefaultAsync<VisitRow>(@"SELECT v.DoctorId, v.PatientId, d.FullName AS DoctorName
              FROM opd.Visit v JOIN opd.Doctor d ON d.DoctorId = v.DoctorId WHERE v.VisitId = @visitId AND v.FacilityId = @facilityId", new { visitId, facilityId });
        if (v is null) return;   // not found is reported by the caller
        var s = await ScopeAsync(c, username, false);
        if (s.Allows(v.DoctorId)) return;
        if (s.Me is not null && await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM emr.Referral r WHERE r.PatientId = @pid AND r.Status <> 'CANCELLED'
                AND (r.ToDoctorId = @me OR (r.ToDoctorId IS NULL AND r.ToDepartmentId = @dept))", new { pid = v.PatientId, me = s.Me.Id, dept = s.Me.DepartmentId }) > 0) return;
        throw new OpdConflict($"You may not open Dr {v.DoctorName}'s patients. Ask the administrator to give you access (Masters › Doctor workbench access).");
    }

    private sealed class AccessRow { public int UserId { get; set; } public bool AllDoctors { get; set; } public bool OwnDepartment { get; set; } }
    private sealed class VisitRow { public int DoctorId { get; set; } public long PatientId { get; set; } public string DoctorName { get; set; } = ""; }

    /// <summary>The doctors this login may choose in the workbench, with the day's numbers.</summary>
    public async Task<object> DoctorsAsync(int facilityId, DateOnly date, string username, bool all)
    {
        await using var c = await _db.OpenAsync();
        var s = await ScopeAsync(c, username, all);
        var list = (await c.QueryAsync<WorkbenchDoctor>(@"SELECT d.DoctorId AS Id, d.FullName AS Name, d.DepartmentId, dep.Name AS DepartmentName,
                   (SELECT COUNT(*) FROM opd.Visit v WHERE v.DoctorId = d.DoctorId AND v.VisitDate = @date AND v.Status <> 'CANCELLED') AS Total,
                   (SELECT COUNT(*) FROM opd.Visit v WHERE v.DoctorId = d.DoctorId AND v.VisitDate = @date AND v.Status IN ('WAITING', 'CALLED', 'IN_CONSULT')) AS Waiting,
                   (SELECT COUNT(*) FROM opd.Visit v WHERE v.DoctorId = d.DoctorId AND v.VisitDate = @date AND v.Status = 'COMPLETED') AS Done
              FROM opd.Doctor d JOIN core.Department dep ON dep.DepartmentId = d.DepartmentId
             WHERE d.FacilityId = @facilityId AND d.IsActive = 1 ORDER BY dep.Name, d.FullName", new { facilityId, date = date.ToDateTime(TimeOnly.MinValue) }))
            .Where(d => s.Allows(d.Id)).ToList();
        return new { all = s.All, me = s.Me, doctors = list };
    }

    // ------------------------------------------------------------------ the administrator's settings
    public async Task<object> UsersAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var users = (await c.QueryAsync<AccessUserDto>(@"SELECT u.UserId, u.Username, u.DisplayName,
                   (SELECT STRING_AGG(r.Name, ', ') FROM sec.UserRole ur JOIN sec.Role r ON r.RoleId = ur.RoleId WHERE ur.UserId = u.UserId) AS Roles,
                   d.DoctorId, d.FullName AS DoctorName, dep.Name AS DoctorDepartment,
                   CAST(CASE WHEN a.UserId IS NULL THEN 0 ELSE 1 END AS bit) AS Configured, ISNULL(a.AllDoctors, 0) AS AllDoctors, ISNULL(a.OwnDepartment, 0) AS OwnDepartment,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM sec.UserRole ur JOIN sec.Role r ON r.RoleId = ur.RoleId LEFT JOIN sec.RolePermission rp ON rp.RoleId = r.RoleId
                        WHERE ur.UserId = u.UserId AND (r.Code = 'ADMIN' OR rp.PermissionCode = 'emr.alldoctors')) THEN 1 ELSE 0 END AS bit) AS AllByRole
              FROM sec.AppUser u
              OUTER APPLY (SELECT TOP 1 x.DoctorId, x.FullName, x.DepartmentId FROM opd.Doctor x WHERE x.UserId = u.UserId AND x.IsActive = 1 AND x.FacilityId = @facilityId) d
              LEFT JOIN core.Department dep ON dep.DepartmentId = d.DepartmentId
              LEFT JOIN emr.DoctorAccess a ON a.UserId = u.UserId
             WHERE u.IsActive = 1 AND (d.DoctorId IS NOT NULL OR EXISTS (SELECT 1 FROM sec.UserRole ur JOIN sec.Role r ON r.RoleId = ur.RoleId JOIN sec.RolePermission rp ON rp.RoleId = r.RoleId
                        WHERE ur.UserId = u.UserId AND rp.PermissionCode LIKE 'emr.%'))
             ORDER BY CASE WHEN d.DoctorId IS NULL THEN 1 ELSE 0 END, dep.Name, u.DisplayName", new { facilityId })).ToList();
        var items = (await c.QueryAsync<(int UserId, int? DepartmentId, int? DoctorId)>("SELECT UserId, DepartmentId, DoctorId FROM emr.DoctorAccessItem")).ToLookup(x => x.UserId);
        foreach (var u in users)
        {
            u.DepartmentIds = items[u.UserId].Where(x => x.DepartmentId is not null).Select(x => x.DepartmentId!.Value).ToList();
            u.DoctorIds = items[u.UserId].Where(x => x.DoctorId is not null).Select(x => x.DoctorId!.Value).ToList();
        }
        var departments = await c.QueryAsync<(int Id, string Name)>(@"SELECT DISTINCT dep.DepartmentId, dep.Name FROM core.Department dep JOIN opd.Doctor d ON d.DepartmentId = dep.DepartmentId
              WHERE d.FacilityId = @facilityId AND d.IsActive = 1 ORDER BY dep.Name", new { facilityId });
        var doctors = await c.QueryAsync<(int Id, string Name, int DepartmentId)>("SELECT DoctorId, FullName, DepartmentId FROM opd.Doctor WHERE FacilityId = @facilityId AND IsActive = 1 ORDER BY FullName", new { facilityId });
        return new
        {
            users,
            departments = departments.Select(x => new { id = x.Id, name = x.Name }),
            doctors = doctors.Select(x => new { id = x.Id, name = x.Name, departmentId = x.DepartmentId }),
        };
    }

    public async Task<object> SaveAsync(int userId, AccessEdit b, int facilityId, string by)
    {
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sec.AppUser WHERE UserId = @userId", new { userId }) == 0) throw new NotFound("User not found");
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await c.ExecuteAsync("DELETE FROM emr.DoctorAccessItem WHERE UserId = @userId; DELETE FROM emr.DoctorAccess WHERE UserId = @userId;", new { userId }, tx);
        if (b.UseDefault != true)
        {
            var deps = (b.DepartmentIds ?? new()).Distinct().ToList();
            var docs = (b.DoctorIds ?? new()).Distinct().ToList();
            if (deps.Count > 0 && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE DepartmentId IN @deps AND FacilityId = @facilityId", new { deps, facilityId }, tx) != deps.Count)
                throw new ValidationFailed(new Dictionary<string, string[]> { ["departmentIds"] = new[] { "Choose from the list" } });
            if (docs.Count > 0 && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opd.Doctor WHERE DoctorId IN @docs AND FacilityId = @facilityId", new { docs, facilityId }, tx) != docs.Count)
                throw new ValidationFailed(new Dictionary<string, string[]> { ["doctorIds"] = new[] { "Choose from the list" } });
            var allD = b.AllDoctors == true;
            await c.ExecuteAsync("INSERT emr.DoctorAccess (UserId, AllDoctors, OwnDepartment, UpdatedBy) VALUES (@userId, @allD, @own, @by)", new { userId, allD, own = !allD && b.OwnDepartment == true, by }, tx);
            if (!allD)
            {
                foreach (var d in deps) await c.ExecuteAsync("INSERT emr.DoctorAccessItem (UserId, DepartmentId) VALUES (@userId, @d)", new { userId, d }, tx);
                foreach (var d in docs) await c.ExecuteAsync("INSERT emr.DoctorAccessItem (UserId, DoctorId) VALUES (@userId, @d)", new { userId, d }, tx);
            }
        }
        await c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, Reason, OldValues, NewValues, ChangedBy) VALUES ('EmrDoctorAccess', @key, 'U', NULL, NULL, @json, @by)",
            new { key = userId.ToString(), json = System.Text.Json.JsonSerializer.Serialize(b), by }, tx);
        await tx.CommitAsync();
        return await UsersAsync(facilityId);
    }
}
