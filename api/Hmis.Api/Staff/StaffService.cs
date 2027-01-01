using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Auth;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Staff;

/// <summary>Employee master and user logins (with their links to employees and doctors).</summary>
public sealed partial class StaffService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private const string EmployeeSql = @"
        SELECT e.EmployeeId AS Id, e.EmpCode AS Code, e.TitleCode AS Title, e.FirstName, e.MiddleName, e.LastName,
               CONCAT_WS(' ', e.FirstName, e.MiddleName, e.LastName) AS Name, e.GenderCode AS Gender, e.DateOfBirth AS Dob,
               e.Mobile, e.Email, e.DepartmentId, dep.Name AS DepartmentName, e.DesignationCode, des.Name AS Designation,
               e.StaffCategoryCode, e.EmploymentTypeCode, e.DateOfJoining, e.DateOfLeaving, e.ReportsToEmployeeId AS ReportsToId,
               CONCAT_WS(' ', rt.FirstName, rt.MiddleName, rt.LastName) AS ReportsToName,
               CAST(CASE WHEN e.PhotoData IS NULL THEN 0 ELSE 1 END AS bit) AS HasPhoto, e.IsActive AS Active,
               au.UserId, au.Username, doc.DoctorId, doc.Code AS DoctorCode,
               e.FatherName, e.SpouseName, e.MaritalCode, e.BloodCode, e.Qualification, e.PersonalEmail, e.AltMobile,
               e.AddrLine, e.AddrCity, e.AddrStateCode, e.AddrPin, e.PermSame, e.PermLine, e.PermCity, e.PermStateCode, e.PermPin,
               e.EmergName, e.EmergRelationCode, e.EmergPhone
          FROM hr.Employee e
          JOIN core.Department dep ON dep.DepartmentId = e.DepartmentId
          LEFT JOIN core.LookupValue des ON des.TypeCode = 'DESIGNATION' AND des.Code = e.DesignationCode
          LEFT JOIN hr.Employee rt ON rt.EmployeeId = e.ReportsToEmployeeId
          LEFT JOIN sec.AppUser au ON au.EmployeeId = e.EmployeeId
          LEFT JOIN opd.Doctor doc ON doc.EmployeeId = e.EmployeeId";

    private const string UserSql = @"
        SELECT u.UserId AS Id, u.Username, u.DisplayName, u.Email, u.Mobile, u.IsActive AS Active,
               CAST(CASE WHEN u.LockedUntil > SYSUTCDATETIME() THEN 1 ELSE 0 END AS bit) AS Locked,
               u.MustChangePassword, CAST(CASE WHEN u.PasswordHash IS NULL THEN 0 ELSE 1 END AS bit) AS HasPassword,
               u.LastLoginAt, u.CreatedAt, u.CreatedBy,
               u.EmployeeId, e.EmpCode AS EmployeeCode, CONCAT_WS(' ', e.FirstName, e.MiddleName, e.LastName) AS EmployeeName,
               doc.DoctorId, doc.Code AS DoctorCode, doc.FullName AS DoctorName
          FROM sec.AppUser u
          LEFT JOIN hr.Employee e ON e.EmployeeId = u.EmployeeId
          LEFT JOIN opd.Doctor doc ON doc.UserId = u.UserId";

    [GeneratedRegex("^[6-9][0-9]{9}$")] private static partial Regex MobileRx();
    [GeneratedRegex("^[1-9][0-9]{5}$")] private static partial Regex PinRx();
    [GeneratedRegex(@"^[^\s@]+@[^\s@]+\.[^\s@]{2,}$")] private static partial Regex EmailRx();
    [GeneratedRegex("^[a-z0-9._-]{3,50}$")] private static partial Regex UsernameRx();
    [GeneratedRegex(@"^data:(image/(?:jpeg|png));base64,([A-Za-z0-9+/=]+)$")] private static partial Regex DataUrlRx();

    private const int MaxPhotoBytes = 500 * 1024;
    private readonly Db _db;
    private readonly PasswordHasher _hasher;

    public StaffService(Db db, PasswordHasher hasher) { _db = db; _hasher = hasher; }

    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static ValidationFailed Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = new[] { message } });
    private static DateOnly TodayIst => DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330));

    private static Task Audit(SqlConnection c, IDbTransaction? tx, string entity, string key, string action, object? oldValues, object? newValues, string by, string? reason = null) =>
        c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, Reason, OldValues, NewValues, ChangedBy)
                         VALUES (@entity, @key, @action, @reason, @oldJson, @newJson, @by)",
            new
            {
                entity, key, action, reason, by,
                oldJson = oldValues is null ? null : JsonSerializer.Serialize(oldValues, Json),
                newJson = newValues is null ? null : JsonSerializer.Serialize(newValues, Json)
            }, tx);

    private static async Task CheckLookup(SqlConnection c, string type, string? code, string field, string label)
    {
        if (code is null) return;
        var ok = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = @type AND Code = @code AND IsActive = 1", new { type, code });
        if (ok == 0) throw Invalid(field, $"Choose {label} from the list");
    }

    // ================================================================== employees

    public async Task<IEnumerable<EmployeeDto>> EmployeesAsync(int facilityId, string? q, int? departmentId, bool includeInactive, int limit)
    {
        var term = Clean(q, 60);
        var like = term is null ? null : "%" + term.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%";
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<EmployeeDto>($@"SELECT TOP ({Math.Clamp(limit, 1, 500)}) * FROM ({EmployeeSql}
             WHERE e.FacilityId = @facilityId AND (@departmentId IS NULL OR e.DepartmentId = @departmentId) AND (@all = 1 OR e.IsActive = 1)
               AND (@like IS NULL OR e.EmpCode LIKE @like OR e.Mobile LIKE @like OR CONCAT_WS(' ', e.FirstName, e.MiddleName, e.LastName) LIKE @like)
             ) x ORDER BY x.Name",
            new { facilityId, departmentId, all = includeInactive ? 1 : 0, like });
    }

    public async Task<EmployeeDto> EmployeeAsync(int id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var e = await c.QuerySingleOrDefaultAsync<EmployeeDto>(EmployeeSql + " WHERE e.EmployeeId = @id AND e.FacilityId = @facilityId", new { id, facilityId })
                ?? throw new NotFound("Employee not found");
        if (e.HasPhoto)
        {
            var ph = await c.QuerySingleAsync<EmployeePhotoRow>("SELECT PhotoContentType, PhotoData FROM hr.Employee WHERE EmployeeId = @id", new { id });
            if (ph.PhotoData is not null) e.Photo = $"data:{ph.PhotoContentType};base64,{Convert.ToBase64String(ph.PhotoData)}";
        }
        return e;
    }

    /// <summary>Change 119: a doctor profile (OPD) made from an employee, so the name is not typed twice. Fees and sessions are then set in Doctors.</summary>
    public async Task<object> MakeDoctorAsync(int id, int facilityId, string by)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var e = await c.QuerySingleOrDefaultAsync<EmployeeDto>(EmployeeSql + " WHERE e.EmployeeId = @id AND e.FacilityId = @facilityId", new { id, facilityId }, tx)
                ?? throw new NotFound("Employee not found");
        if (e.DoctorId is not null) throw new OpdConflict($"{e.Name} already has a doctor profile ({e.DoctorCode})");
        if (!e.Active) throw new OpdConflict($"{e.Name} is not active");
        var last = await c.ExecuteScalarAsync<int?>(@"SELECT MAX(TRY_CAST(SUBSTRING(Code, 3, 18) AS int))
              FROM opd.Doctor WITH (UPDLOCK, HOLDLOCK) WHERE FacilityId = @facilityId AND Code LIKE 'DR[0-9]%'", new { facilityId }, tx);
        var code = "DR" + ((last ?? 0) + 1).ToString("D4");
        var newId = await c.ExecuteScalarAsync<int>(@"
            INSERT opd.Doctor (FacilityId, Code, FullName, GenderCode, DepartmentId, Designation, DesignationCode, Mobile, Email,
                               NewVisitFee, FollowUpFee, FollowUpDays, FreeFollowUps, IsActive, EmployeeId, UserId, CreatedBy)
            OUTPUT INSERTED.DoctorId
            VALUES (@facilityId, @code, @name, @gender, @dep, @desig, @desigCode, @mobile, @email, 0, 0, 7, 1, 1, @id, @userId, @by)",
            new { facilityId, code, name = e.Name, gender = e.Gender, dep = e.DepartmentId, desig = e.Designation, desigCode = e.Designation is null ? null : e.DesignationCode,
                  mobile = e.Mobile, email = e.Email, id, userId = e.UserId, by }, tx);
        await Audit(c, tx, "Doctor", code, "C", null, new { fromEmployee = e.Code, name = e.Name }, by);
        await tx.CommitAsync();
        return new { doctorId = newId, code };
    }

    public async Task<EmployeeDto> SaveEmployeeAsync(int? id, EmployeeEdit b, int facilityId, string by)
    {
        var errors = new Dictionary<string, string[]>();
        var first = Clean(b.FirstName, 60);
        var mobile = Clean(b.Mobile, 15);
        var email = Clean(b.Email, 120);
        if (first is null) errors["firstName"] = new[] { "Enter the first name" };
        if (b.DepartmentId is null or 0) errors["departmentId"] = new[] { "Choose the department" };
        if (mobile is not null && !MobileRx().IsMatch(mobile)) errors["mobile"] = new[] { "Enter a 10-digit mobile number" };
        if (email is not null && !EmailRx().IsMatch(email)) errors["email"] = new[] { "Enter a valid email address" };
        var today = TodayIst;
        if (b.Dob is { } dob && (dob > today.AddYears(-14) || dob < new DateOnly(1930, 1, 1))) errors["dob"] = new[] { "Check the date of birth" };
        if (b.DateOfJoining is { } doj && b.DateOfLeaving is { } dol && dol < doj) errors["dateOfLeaving"] = new[] { "Leaving date cannot be before the joining date" };
        if (id is not null && b.ReportsToId == id) errors["reportsToId"] = new[] { "An employee cannot report to himself or herself" };
        if (b.Details)
        {
            if (Clean(b.AltMobile, 15) is { } am && !MobileRx().IsMatch(am)) errors["altMobile"] = new[] { "Enter a 10-digit mobile number" };
            if (Clean(b.EmergPhone, 15) is { } ep && !MobileRx().IsMatch(ep)) errors["emergPhone"] = new[] { "Enter a 10-digit mobile number" };
            if (Clean(b.PersonalEmail, 120) is { } pe && !EmailRx().IsMatch(pe)) errors["personalEmail"] = new[] { "Enter a valid email address" };
            if (Clean(b.AddrPin, 6) is { } ap && !PinRx().IsMatch(ap)) errors["addrPin"] = new[] { "Enter the 6-digit PIN code" };
            if (!b.PermSame && Clean(b.PermPin, 6) is { } pp && !PinRx().IsMatch(pp)) errors["permPin"] = new[] { "Enter the 6-digit PIN code" };
        }

        string? photoType = null;
        byte[]? photoBytes = null;
        if (!string.IsNullOrEmpty(b.Photo))
        {
            var m = DataUrlRx().Match(b.Photo);
            if (!m.Success) errors["photo"] = new[] { "The photo must be a JPG or PNG image" };
            else
            {
                photoType = m.Groups[1].Value;
                try { photoBytes = Convert.FromBase64String(m.Groups[2].Value); }
                catch (FormatException) { errors["photo"] = new[] { "The photo could not be read" }; }
                if (photoBytes is { Length: > MaxPhotoBytes }) errors["photo"] = new[] { "The photo is larger than 500 KB" };
            }
        }
        if (errors.Count > 0) throw new ValidationFailed(errors);

        var desig = Clean(b.DesignationCode, 20)?.ToUpperInvariant();
        var cat = Clean(b.StaffCategoryCode, 20)?.ToUpperInvariant();
        var empType = Clean(b.EmploymentTypeCode, 20)?.ToUpperInvariant();

        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE DepartmentId = @d AND FacilityId = @facilityId AND IsActive = 1",
                new { d = b.DepartmentId, facilityId }) == 0)
            throw Invalid("departmentId", "Choose an active department");
        await CheckLookup(c, "DESIGNATION", desig, "designationCode", "a designation");
        await CheckLookup(c, "STAFF_CAT", cat, "staffCategoryCode", "a staff category");
        await CheckLookup(c, "EMP_TYPE", empType, "employmentTypeCode", "an employment type");
        if (b.Details)
        {
            await CheckLookup(c, "MARITAL", Clean(b.MaritalCode, 20), "maritalCode", "a marital status");
            await CheckLookup(c, "BLOOD", Clean(b.BloodCode, 20), "bloodCode", "a blood group");
            await CheckLookup(c, "STATE", Clean(b.AddrStateCode, 20), "addrStateCode", "a state");
            if (!b.PermSame) await CheckLookup(c, "STATE", Clean(b.PermStateCode, 20), "permStateCode", "a state");
            await CheckLookup(c, "RELATION", Clean(b.EmergRelationCode, 20), "emergRelationCode", "a relation");
        }
        if (b.ReportsToId is { } rtId &&
            await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Employee WHERE EmployeeId = @rtId AND FacilityId = @facilityId", new { rtId, facilityId }) == 0)
            throw Invalid("reportsToId", "Choose the reporting officer from the list");

        // Someone who has left is not active, and neither is their login.
        var active = (b.Active ?? true) && !(b.DateOfLeaving is { } left && left <= today);
        var values = new
        {
            title = Clean(b.Title, 20), first, middle = Clean(b.MiddleName, 60), last = Clean(b.LastName, 60), gender = Clean(b.Gender, 20),
            dob = b.Dob, mobile, email, dep = b.DepartmentId, desig, cat, empType, doj = b.DateOfJoining, dol = b.DateOfLeaving,
            reportsTo = b.ReportsToId, active
        };

        await using var tx = await c.BeginTransactionAsync();
        string code;
        if (id is null)
        {
            var last = await c.ExecuteScalarAsync<int?>(@"SELECT MAX(TRY_CAST(SUBSTRING(EmpCode, 4, 17) AS int))
                  FROM hr.Employee WITH (UPDLOCK, HOLDLOCK) WHERE FacilityId = @facilityId AND EmpCode LIKE 'EMP[0-9]%'", new { facilityId }, tx);
            code = "EMP" + ((last ?? 0) + 1).ToString("D5");
            id = await c.ExecuteScalarAsync<int>(@"
                INSERT hr.Employee (FacilityId, EmpCode, TitleCode, FirstName, MiddleName, LastName, GenderCode, DateOfBirth, Mobile, Email,
                                    DepartmentId, DesignationCode, StaffCategoryCode, EmploymentTypeCode, DateOfJoining, DateOfLeaving,
                                    ReportsToEmployeeId, PhotoContentType, PhotoData, IsActive, CreatedBy)
                OUTPUT INSERTED.EmployeeId
                VALUES (@facilityId, @code, @title, @first, @middle, @last, @gender, @dob, @mobile, @email,
                        @dep, @desig, @cat, @empType, @doj, @dol, @reportsTo, @photoType, @photoBytes, @active, @by)",
                new
                {
                    facilityId, code, values.title, values.first, values.middle, values.last, values.gender, values.dob, values.mobile, values.email,
                    values.dep, values.desig, values.cat, values.empType, values.doj, values.dol, values.reportsTo, photoType, photoBytes, values.active, by
                }, tx);
            await Audit(c, tx, "Employee", code, "C", null, values, by);
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<EmployeeDto>(EmployeeSql + " WHERE e.EmployeeId = @id AND e.FacilityId = @facilityId", new { id, facilityId }, tx)
                      ?? throw new NotFound("Employee not found");
            code = old.Code;
            await c.ExecuteAsync(@"
                UPDATE hr.Employee SET TitleCode = @title, FirstName = @first, MiddleName = @middle, LastName = @last, GenderCode = @gender,
                       DateOfBirth = @dob, Mobile = @mobile, Email = @email, DepartmentId = @dep, DesignationCode = @desig,
                       StaffCategoryCode = @cat, EmploymentTypeCode = @empType, DateOfJoining = @doj, DateOfLeaving = @dol,
                       ReportsToEmployeeId = @reportsTo, IsActive = @active,
                       PhotoContentType = CASE WHEN @photoMode = 1 THEN @photoType WHEN @photoMode = 2 THEN NULL ELSE PhotoContentType END,
                       PhotoData = CASE WHEN @photoMode = 1 THEN @photoBytes WHEN @photoMode = 2 THEN NULL ELSE PhotoData END,
                       UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                 WHERE EmployeeId = @id",
                new
                {
                    id, values.title, values.first, values.middle, values.last, values.gender, values.dob, values.mobile, values.email,
                    values.dep, values.desig, values.cat, values.empType, values.doj, values.dol, values.reportsTo, values.active,
                    photoMode = b.Photo is null ? 0 : b.Photo.Length == 0 ? 2 : 1, photoType, photoBytes, by
                }, tx);
            await Audit(c, tx, "Employee", code, "U", old, values, by);
            if (!active && old.Active && old.UserId is { } uid)
            {
                await c.ExecuteAsync("UPDATE sec.AppUser SET IsActive = 0, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE UserId = @uid", new { uid, by }, tx);
                await Audit(c, tx, "AppUser", old.Username ?? uid.ToString(), "U", new { active = true }, new { active = false }, by, "Employee " + code + " is no longer active");
            }
        }
        if (b.Details)
        {
            var perm = !b.PermSame;
            await c.ExecuteAsync(@"UPDATE hr.Employee SET FatherName = @fa, SpouseName = @sp, MaritalCode = @ma, BloodCode = @bl, Qualification = @qu,
                    PersonalEmail = @pe, AltMobile = @am, AddrLine = @al, AddrCity = @ac, AddrStateCode = @ast, AddrPin = @ap, PermSame = @ps,
                    PermLine = @pl, PermCity = @pc, PermStateCode = @pst, PermPin = @ppn, EmergName = @en, EmergRelationCode = @er, EmergPhone = @eph
                 WHERE EmployeeId = @id",
                new
                {
                    id, fa = Clean(b.FatherName, 100), sp = Clean(b.SpouseName, 100), ma = Clean(b.MaritalCode, 20)?.ToUpperInvariant(), bl = Clean(b.BloodCode, 20)?.ToUpperInvariant(),
                    qu = Clean(b.Qualification, 150), pe = Clean(b.PersonalEmail, 120), am = Clean(b.AltMobile, 15), al = Clean(b.AddrLine, 200), ac = Clean(b.AddrCity, 60),
                    ast = Clean(b.AddrStateCode, 20)?.ToUpperInvariant(), ap = Clean(b.AddrPin, 6), ps = b.PermSame,
                    pl = perm ? Clean(b.PermLine, 200) : null, pc = perm ? Clean(b.PermCity, 60) : null, pst = perm ? Clean(b.PermStateCode, 20)?.ToUpperInvariant() : null,
                    ppn = perm ? Clean(b.PermPin, 6) : null, en = Clean(b.EmergName, 100), er = Clean(b.EmergRelationCode, 20)?.ToUpperInvariant(), eph = Clean(b.EmergPhone, 15)
                }, tx);
        }
        // A linked doctor profile follows the employee's name, gender and contact; it is switched off when the employee leaves.
        await c.ExecuteAsync(@"UPDATE opd.Doctor SET FullName = CONCAT_WS(' ', @first, @middle, @last), GenderCode = @gender, Mobile = @mobile, Email = @email,
                IsActive = CASE WHEN @active = 0 THEN 0 ELSE IsActive END, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
             WHERE EmployeeId = @id AND FacilityId = @facilityId",
            new { id, facilityId, values.first, values.middle, values.last, values.gender, values.mobile, values.email, values.active, by }, tx);
        await tx.CommitAsync();
        return await EmployeeAsync(id.Value, facilityId);
    }

    // ================================================================== users

    // Roles: see Roles.cs

    private static async Task AttachRoles(SqlConnection c, List<UserDto> users)
    {
        var ids = users.Select(x => x.Id).ToArray();
        if (ids.Length == 0) return;
        var rows = await c.QueryAsync<UserRoleRow>(
            "SELECT ur.UserId, r.Code FROM sec.UserRole ur JOIN sec.Role r ON r.RoleId = ur.RoleId WHERE ur.UserId IN @ids ORDER BY r.Code", new { ids });
        var byUser = rows.GroupBy(r => r.UserId).ToDictionary(g => g.Key, g => g.Select(r => r.Code).ToArray());
        foreach (var usr in users) usr.Roles = byUser.TryGetValue(usr.Id, out var rr) ? rr : Array.Empty<string>();
    }

    public async Task<List<UserDto>> UsersAsync(string? q, bool includeInactive)
    {
        var term = Clean(q, 60);
        var like = term is null ? null : "%" + term.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%";
        await using var c = await _db.OpenAsync();
        var list = (await c.QueryAsync<UserDto>(UserSql + @"
             WHERE (@all = 1 OR u.IsActive = 1)
               AND (@like IS NULL OR u.Username LIKE @like OR u.DisplayName LIKE @like OR e.EmpCode LIKE @like OR doc.Code LIKE @like)
             ORDER BY u.DisplayName", new { all = includeInactive ? 1 : 0, like })).ToList();
        await AttachRoles(c, list);
        return list;
    }

    public async Task<UserDto> UserAsync(int id)
    {
        await using var c = await _db.OpenAsync();
        return await LoadUser(c, null, id);
    }

    private static async Task<UserDto> LoadUser(SqlConnection c, IDbTransaction? tx, int id)
    {
        var u = await c.QuerySingleOrDefaultAsync<UserDto>(UserSql + " WHERE u.UserId = @id", new { id }, tx) ?? throw new NotFound("User not found");
        var roles = await c.QueryAsync<string>("SELECT r.Code FROM sec.UserRole ur JOIN sec.Role r ON r.RoleId = ur.RoleId WHERE ur.UserId = @id ORDER BY r.Code", new { id }, tx);
        u.Roles = roles.ToArray();
        return u;
    }

    /// <summary>A temporary password: 10 characters, letters and digits, no look-alike characters (0/O, 1/l/I).</summary>
    private static string TempPassword()
    {
        const string chars = "ABCDEFGHJKMNPQRSTUVWXYZabcdefghjkmnpqrstuvwxyz23456789";
        while (true)
        {
            var p = new string(Enumerable.Range(0, 10).Select(_ => chars[RandomNumberGenerator.GetInt32(chars.Length)]).ToArray());
            if (p.Any(char.IsDigit) && p.Any(char.IsLetter)) return p;
        }
    }

    /// <summary>Creates a login (with a temporary password) or updates one. Keeps the links to employee and doctor consistent.</summary>
    public async Task<UserWithPassword?> SaveUserAsync(int? id, UserEdit b, int facilityId, string by)
    {
        var errors = new Dictionary<string, string[]>();
        var username = (b.Username ?? "").Trim().ToLowerInvariant();
        var display = Clean(b.DisplayName, 100);
        var email = Clean(b.Email, 120);
        var mobile = Clean(b.Mobile, 15);
        var link = (b.LinkType ?? "NONE").Trim().ToUpperInvariant();
        var roleCodes = (b.Roles ?? Array.Empty<string>()).Select(r => (r ?? "").Trim().ToUpperInvariant()).Where(r => r.Length > 0).Distinct().ToArray();
        if (id is null && !UsernameRx().IsMatch(username)) errors["username"] = new[] { "Use 3 to 50 small letters, digits, dot, - or _ (no spaces)" };
        if (display is null) errors["displayName"] = new[] { "Enter the name shown on screen" };
        if (email is not null && !EmailRx().IsMatch(email)) errors["email"] = new[] { "Enter a valid email address" };
        if (mobile is not null && !MobileRx().IsMatch(mobile)) errors["mobile"] = new[] { "Enter a 10-digit mobile number" };
        if (link is not ("EMPLOYEE" or "DOCTOR" or "NONE")) errors["linkType"] = new[] { "Choose employee, doctor or not linked" };
        if (link == "EMPLOYEE" && b.EmployeeId is null or 0) errors["employeeId"] = new[] { "Choose the employee" };
        if (link == "DOCTOR" && b.DoctorId is null or 0) errors["doctorId"] = new[] { "Choose the doctor" };
        if (roleCodes.Length == 0) errors["roles"] = new[] { "Give the login at least one role" };
        if (errors.Count > 0) throw new ValidationFailed(errors);

        await using var c = await _db.OpenAsync();
        var roleIds = (await c.QueryAsync<RoleDto>(@"SELECT r.RoleId AS Id, r.Code, r.Name, r.IsActive AS Active FROM sec.Role r WHERE r.Code IN @roleCodes", new { roleCodes })).ToList();
        if (roleIds.Count != roleCodes.Length) throw Invalid("roles", "One of the roles is not in the list any more");
        // An inactive role cannot be given to a login; a login that already holds it may keep it.
        var held = id is null ? new List<int>() : (await c.QueryAsync<int>("SELECT RoleId FROM sec.UserRole WHERE UserId = @id", new { id })).ToList();
        var off = roleIds.FirstOrDefault(r => !r.Active && !held.Contains(r.Id));
        if (off is not null) throw Invalid("roles", $"The role '{off.Name}' is inactive. Make it active in Roles and permissions first.");

        // Resolve the employee and doctor this login belongs to.
        int? employeeId = null, doctorId = null;
        if (link == "EMPLOYEE")
        {
            var emp = await c.QuerySingleOrDefaultAsync<LinkCheckRow>(@"
                SELECT e.EmployeeId AS Id, e.EmpCode AS Code, CONCAT_WS(' ', e.FirstName, e.LastName) AS Name, e.IsActive AS Active,
                       u.UserId, u.Username AS OtherUsername
                  FROM hr.Employee e LEFT JOIN sec.AppUser u ON u.EmployeeId = e.EmployeeId
                 WHERE e.EmployeeId = @eid AND e.FacilityId = @facilityId", new { eid = b.EmployeeId, facilityId })
                ?? throw Invalid("employeeId", "Choose the employee from the list");
            if (!emp.Active) throw Invalid("employeeId", $"{emp.Name} ({emp.Code}) is not an active employee");
            if (emp.UserId is { } other && other != id) throw new OpdConflict($"{emp.Name} ({emp.Code}) already has the login '{emp.OtherUsername}'");
            employeeId = emp.Id;
            // A doctor on the payroll uses the same login.
            doctorId = await c.ExecuteScalarAsync<int?>("SELECT DoctorId FROM opd.Doctor WHERE EmployeeId = @employeeId", new { employeeId });
        }
        else if (link == "DOCTOR")
        {
            var docRow = await c.QuerySingleOrDefaultAsync<LinkCheckRow>(@"
                SELECT d.DoctorId AS Id, d.Code, d.FullName AS Name, d.IsActive AS Active, d.EmployeeId, d.UserId, u.Username AS OtherUsername
                  FROM opd.Doctor d LEFT JOIN sec.AppUser u ON u.UserId = d.UserId
                 WHERE d.DoctorId = @did AND d.FacilityId = @facilityId", new { did = b.DoctorId, facilityId })
                ?? throw Invalid("doctorId", "Choose the doctor from the list");
            if (!docRow.Active) throw Invalid("doctorId", $"Dr {docRow.Name} is marked inactive");
            if (docRow.UserId is { } other && other != id) throw new OpdConflict($"Dr {docRow.Name} already has the login '{docRow.OtherUsername}'");
            if (docRow.EmployeeId is not null)
                throw Invalid("doctorId", $"Dr {docRow.Name} is on the payroll. Link this login to the employee record instead; the doctor will use it too.");
            doctorId = docRow.Id;
        }

        string? tempPassword = null;
        await using var tx = await c.BeginTransactionAsync();
        UserDto? old = null;
        if (id is null)
        {
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sec.AppUser WHERE Username = @username", new { username }, tx) > 0)
                throw new OpdConflict($"The user name '{username}' is already taken");
            tempPassword = TempPassword();
            var (hash, salt, iterations) = _hasher.Hash(tempPassword);
            id = await c.ExecuteScalarAsync<int>(@"
                INSERT sec.AppUser (Username, DisplayName, Email, Mobile, PasswordHash, PasswordSalt, PasswordIterations, MustChangePassword,
                                    DefaultFacilityId, EmployeeId, IsActive, CreatedBy)
                OUTPUT INSERTED.UserId
                VALUES (@username, @display, @email, @mobile, @hash, @salt, @iterations, 1, @facilityId, @employeeId, @active, @by)",
                new { username, display, email, mobile, hash, salt, iterations, facilityId, employeeId, active = b.Active ?? true, by }, tx);
            await c.ExecuteAsync("INSERT sec.UserFacility (UserId, FacilityId) VALUES (@id, @facilityId)", new { id, facilityId }, tx);
        }
        else
        {
            old = await LoadUser(c, tx, id.Value);
            var active = b.Active ?? old.Active;
            if (string.Equals(old.Username, by, StringComparison.OrdinalIgnoreCase))
            {
                if (!active) throw new OpdConflict("You cannot make your own login inactive");
                if (old.Roles.Contains("ADMIN") && !roleCodes.Contains("ADMIN")) throw new OpdConflict("You cannot remove the Administrator role from your own login");
            }
            if (old.Roles.Contains("ADMIN") && (!roleCodes.Contains("ADMIN") || !active))
            {
                var otherAdmins = await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM sec.AppUser u JOIN sec.UserRole ur ON ur.UserId = u.UserId
                    JOIN sec.Role r ON r.RoleId = ur.RoleId WHERE r.Code = 'ADMIN' AND u.IsActive = 1 AND u.UserId <> @id", new { id }, tx);
                if (otherAdmins == 0) throw new OpdConflict("This is the last active administrator. Give another login the Administrator role first.");
            }
            await c.ExecuteAsync(@"UPDATE sec.AppUser SET DisplayName = @display, Email = @email, Mobile = @mobile, EmployeeId = @employeeId,
                    IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE UserId = @id",
                new { display, email, mobile, employeeId, active, by, id }, tx);
            await c.ExecuteAsync("DELETE sec.UserRole WHERE UserId = @id", new { id }, tx);
        }
        foreach (var r in roleIds)
            await c.ExecuteAsync("INSERT sec.UserRole (UserId, RoleId) VALUES (@id, @roleId)", new { id, roleId = r.Id }, tx);

        // Doctor link: this login belongs to at most one doctor.
        await c.ExecuteAsync("UPDATE opd.Doctor SET UserId = NULL WHERE UserId = @id AND (@doctorId IS NULL OR DoctorId <> @doctorId)", new { id, doctorId }, tx);
        if (doctorId is not null)
            await c.ExecuteAsync("UPDATE opd.Doctor SET UserId = @id, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE DoctorId = @doctorId", new { id, doctorId, by }, tx);

        var saved = await LoadUser(c, tx, id.Value);
        await Audit(c, tx, "AppUser", saved.Username, old is null ? "C" : "U", old, saved, by);
        await tx.CommitAsync();
        return tempPassword is null ? null : new UserWithPassword(saved, tempPassword);
    }

    public async Task<UserWithPassword> ResetPasswordAsync(int id, string by)
    {
        await using var c = await _db.OpenAsync();
        var u = await LoadUser(c, null, id);
        var temp = TempPassword();
        var (hash, salt, iterations) = _hasher.Hash(temp);
        await c.ExecuteAsync(@"UPDATE sec.AppUser SET PasswordHash = @hash, PasswordSalt = @salt, PasswordIterations = @iterations,
                MustChangePassword = 1, FailedLoginCount = 0, LockedUntil = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE UserId = @id",
            new { hash, salt, iterations, by, id });
        await Audit(c, null, "AppUser", u.Username, "U", null, new { passwordReset = true }, by, "Password reset");
        return new UserWithPassword(await LoadUser(c, null, id), temp);
    }

    public async Task<UserDto> UnlockAsync(int id, string by)
    {
        await using var c = await _db.OpenAsync();
        var u = await LoadUser(c, null, id);
        await c.ExecuteAsync("UPDATE sec.AppUser SET FailedLoginCount = 0, LockedUntil = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE UserId = @id", new { by, id });
        await Audit(c, null, "AppUser", u.Username, "U", null, new { unlocked = true }, by, "Unlocked");
        return await LoadUser(c, null, id);
    }
}
