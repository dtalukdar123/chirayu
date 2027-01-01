using System.Data;
using System.Text.Json;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Hr;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Opd;

/* ---------------------------------------------------------------- inputs (change 088) */
public sealed record DutyInput(int DoctorId, DateOnly? Date, string? Kind, TimeOnly? Start, TimeOnly? End, string? Note, int? RepeatDays);
public sealed record CheckupPackageInput(int? ServiceId, string? Name, decimal? Price, string? ForGender, int? MinAge, int? MaxAge, bool Fasting, int? DailyLimit,
    string? Description, List<CheckupItemInput>? Items);
public sealed record CheckupItemInput(string? Name, string? Station);
public sealed record CheckupBookInput(string? Uhid, string? Name, string? Mobile, int PackageId, DateOnly? Date, TimeOnly? ArriveTime, string? Company, string? Remarks);
public sealed record CheckupArriveInput(string? Uhid);
public sealed record StepInput(long StepId, string? Status, string? Note);
public sealed record DeskReason(string? Reason);
public sealed record HomeVisitInput(string? Uhid, string? Service, string? Details, string? Address, string? Pin, string? Landmark, string? ContactName, string? ContactPhone,
    DateOnly? Date, TimeOnly? From, TimeOnly? To, decimal? Charges);
public sealed record HomeVisitUpdate(string? Status, string? AssignedTo, string? Outcome, string? Reason);
public sealed record TokenInput(string? Purpose, string? Name, string? Mobile, bool Priority, string? PriorityNote, string? Uhid = null);
public sealed record TokenCallInput(string? Counter, long? TokenId, string? Purpose, string? Queue = null);
public sealed record TokenDoneInput(string? Status, string? Uhid);

internal sealed class DeskPatient { public long Id { get; set; } public string Uhid { get; set; } = ""; public string Name { get; set; } = ""; public string? Mobile { get; set; } public string Gender { get; set; } = ""; public DateTime? Dob { get; set; } public int FacilityId { get; set; } public bool IsDeceased { get; set; } public string? Address { get; set; } public string? Pin { get; set; } }

/// <summary>
/// Front Office appointments and queues (change 088): the doctor roster (sessions, leave, duties), health check-up packages and bookings,
/// home care visits and the registration counter queue.
/// </summary>
public sealed class FrontDeskService
{
    private readonly Db _db;
    public FrontDeskService(Db db) => _db = db;

    private static DateTime NowIst => DateTime.UtcNow.AddMinutes(330);
    private static DateOnly TodayIst => DateOnly.FromDateTime(NowIst);
    private static string Fy { get { var n = NowIst; var s = n.Month >= 4 ? n.Year : n.Year - 1; return $"{s % 100:D2}-{(s + 1) % 100:D2}"; } }
    private static string? Clean(string? s, int max) { s = s?.Trim(); return string.IsNullOrEmpty(s) ? null : s.Length > max ? s[..max] : s; }
    private static ValidationFailed Invalid(string f, string m) => new(new() { [f] = new[] { m } });
    private static bool Mobile10(string? m) => m is { Length: 10 } && m.All(char.IsDigit) && m[0] is >= '6' and <= '9';

    private static async Task<int> NextNumber(SqlConnection c, IDbTransaction tx, int facilityId, string kind)
    {
        var p = new DynamicParameters();
        p.Add("@FacilityId", facilityId); p.Add("@Kind", kind); p.Add("@Period", Fy);
        p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
        await c.ExecuteAsync("bill.usp_NextNumber", p, tx, commandType: CommandType.StoredProcedure);
        return p.Get<int>("@Number");
    }

    private static async Task<DeskPatient> PatientAsync(SqlConnection c, IDbTransaction? tx, string? uhid, HrCaller who, bool alive = true)
    {
        uhid = uhid?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(uhid)) throw Invalid("uhid", "Pick the patient");
        var p = await c.QuerySingleOrDefaultAsync<DeskPatient>(@"SELECT k.PatientId AS Id, k.Uhid, CONCAT(k.FirstName, ' ' + k.MiddleName, ' ' + k.LastName) AS Name, k.Mobile,
                k.GenderCode AS Gender, CAST(k.DateOfBirth AS datetime2) AS Dob, k.FacilityId, k.IsDeceased,
                CONCAT_WS(', ', a.Line1, a.Line2, a.Locality, a.City) AS Address, a.Pin
              FROM pat.Patient p JOIN pat.Patient k ON k.PatientId = ISNULL(p.MergedIntoPatientId, p.PatientId)
              LEFT JOIN pat.PatientAddress a ON a.PatientId = k.PatientId AND a.AddressType = 'PRESENT' WHERE p.Uhid = @uhid", new { uhid }, tx)
            ?? throw new NotFound($"No patient has UHID {uhid}");
        if (!who.Admin && p.FacilityId != who.FacilityId) throw new Forbidden("This patient is registered at another hospital.");
        if (alive && p.IsDeceased) throw Invalid("uhid", "This patient is recorded as deceased");
        return p;
    }

    /* ================================================================ doctor roster */
    private static readonly string[] DutyKinds = { "ON_CALL", "EMERGENCY", "OT", "WARD_ROUND", "NIGHT", "OTHER" };

    /// <summary>A week (or up to 31 days) of doctors: OPD sessions by weekday, leave and duties.</summary>
    public async Task<object> RosterAsync(HrCaller who, DateOnly? from, int days, int? departmentId, string? q)
    {
        days = Math.Clamp(days, 1, 31);
        var f = from ?? TodayIst; var t = f.AddDays(days - 1);
        await using var c = await _db.OpenAsync();
        q = Clean(q, 60);
        var doctors = (await c.QueryAsync<(int Id, string Name, int DepartmentId, string Department, string? RoomNo)>(@"SELECT d.DoctorId, d.FullName, d.DepartmentId, dep.Name, d.RoomNo
              FROM opd.Doctor d JOIN core.Department dep ON dep.DepartmentId = d.DepartmentId
             WHERE d.FacilityId = @fac AND d.IsActive = 1 AND (@dep IS NULL OR d.DepartmentId = @dep) AND (@q IS NULL OR d.FullName LIKE '%' + @q + '%' OR dep.Name LIKE '%' + @q + '%')
             ORDER BY dep.Name, d.FullName", new { fac = who.FacilityId, dep = departmentId, q })).ToList();
        var ids = doctors.Select(d => d.Id).ToArray();
        if (ids.Length == 0) return new { from = f, days, doctors = Array.Empty<object>(), departments = await DepartmentsAsync(c, who) };
        var sessions = (await c.QueryAsync<(int DoctorId, byte Dow, TimeSpan Start, TimeSpan End, string? Room)>(
            "SELECT DoctorId, DayOfWeek, StartTime, EndTime, RoomNo FROM opd.DoctorSession WHERE DoctorId IN @ids ORDER BY StartTime", new { ids })).ToList();
        var leaves = (await c.QueryAsync<(int DoctorId, DateTime From, DateTime To, string? Reason)>(
            "SELECT DoctorId, FromDate, ToDate, Reason FROM opd.DoctorLeave WHERE DoctorId IN @ids AND FromDate <= @t AND ToDate >= @f",
            new { ids, f = f.ToDateTime(TimeOnly.MinValue), t = t.ToDateTime(TimeOnly.MinValue) })).ToList();
        var duties = (await c.QueryAsync<(int Id, int DoctorId, DateTime Date, string Kind, TimeSpan? Start, TimeSpan? End, string? Note, string By)>(
            "SELECT DutyId, DoctorId, DutyDate, Kind, StartTime, EndTime, Note, CreatedBy FROM opd.DoctorDuty WHERE DoctorId IN @ids AND DutyDate BETWEEN @f AND @t ORDER BY StartTime",
            new { ids, f = f.ToDateTime(TimeOnly.MinValue), t = t.ToDateTime(TimeOnly.MinValue) })).ToList();
        static string Hm(TimeSpan x) => x.ToString(@"hh\:mm");
        var rows = doctors.Select(d => new
        {
            id = d.Id, name = d.Name, department = d.Department, departmentId = d.DepartmentId, room = d.RoomNo,
            days = Enumerable.Range(0, days).Select(i =>
            {
                var day = f.AddDays(i); var dt = day.ToDateTime(TimeOnly.MinValue);
                var dow = (byte)(((int)day.DayOfWeek + 6) % 7 + 1);
                var leave = leaves.FirstOrDefault(l => l.DoctorId == d.Id && l.From <= dt && l.To >= dt);
                return new
                {
                    date = day,
                    leave = leave.DoctorId == 0 ? null : (leave.Reason ?? "On leave"),
                    sessions = sessions.Where(s => s.DoctorId == d.Id && s.Dow == dow).Select(s => new { start = Hm(s.Start), end = Hm(s.End), room = s.Room ?? d.RoomNo }),
                    duties = duties.Where(u => u.DoctorId == d.Id && u.Date == dt).Select(u => new { id = u.Id, kind = u.Kind, start = u.Start is { } a ? Hm(a) : null, end = u.End is { } b ? Hm(b) : null, note = u.Note, by = u.By })
                };
            })
        });
        return new { from = f, days, doctors = rows, departments = await DepartmentsAsync(c, who) };
    }

    private static Task<IEnumerable<dynamic>> DepartmentsAsync(SqlConnection c, HrCaller who) =>
        c.QueryAsync(@"SELECT DISTINCT dep.DepartmentId AS id, dep.Name AS name FROM core.Department dep JOIN opd.Doctor d ON d.DepartmentId = dep.DepartmentId
              WHERE d.FacilityId = @f AND d.IsActive = 1 ORDER BY name", new { f = who.FacilityId });

    public async Task<object> AddDutyAsync(HrCaller who, DutyInput b)
    {
        var kind = (b.Kind ?? "").ToUpperInvariant();
        if (!DutyKinds.Contains(kind)) throw Invalid("kind", "Choose the duty");
        if (b.Date is not { } date) throw Invalid("date", "Pick the date");
        if (b.Start is { } s && b.End is { } e && e <= s && kind != "NIGHT" && kind != "ON_CALL") throw Invalid("end", "The end is before the start");
        var repeat = Math.Clamp(b.RepeatDays ?? 1, 1, 31);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opd.Doctor WHERE DoctorId = @id AND (@all = 1 OR FacilityId = @f)", new { id = b.DoctorId, f = who.FacilityId, all = who.Admin ? 1 : 0 }, tx) == 0)
            throw new NotFound("Doctor not found");
        var made = 0;
        for (var i = 0; i < repeat; i++)
        {
            var d = date.AddDays(i).ToDateTime(TimeOnly.MinValue);
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opd.DoctorDuty WHERE DoctorId = @doc AND DutyDate = @d AND Kind = @kind", new { doc = b.DoctorId, d, kind }, tx) > 0) continue;
            await c.ExecuteAsync("INSERT opd.DoctorDuty (DoctorId, DutyDate, Kind, StartTime, EndTime, Note, CreatedBy) VALUES (@doc, @d, @kind, @s, @e, @note, @u)",
                new { doc = b.DoctorId, d, kind, s = b.Start?.ToTimeSpan(), e = b.End?.ToTimeSpan(), note = Clean(b.Note, 150), u = who.Username }, tx);
            made++;
        }
        await tx.CommitAsync();
        return new { made };
    }

    public async Task RemoveDutyAsync(HrCaller who, int id)
    {
        await using var c = await _db.OpenAsync();
        var n = await c.ExecuteAsync("DELETE x FROM opd.DoctorDuty x JOIN opd.Doctor d ON d.DoctorId = x.DoctorId WHERE x.DutyId = @id AND (@all = 1 OR d.FacilityId = @f)",
            new { id, f = who.FacilityId, all = who.Admin ? 1 : 0 });
        if (n == 0) throw new NotFound("Duty not found");
    }

    /* ================================================================ health check-ups */
    public async Task<object> PackagesAsync(HrCaller who, bool all)
    {
        await using var c = await _db.OpenAsync();
        var rows = (await c.QueryAsync<PackageRow>(@"SELECT s.ServiceId AS Id, s.Code, s.Name, s.Price, s.IsActive AS Active, cp.ServiceId AS SetUp, ISNULL(cp.ForGender, 'A') AS ForGender, cp.MinAge, cp.MaxAge,
                ISNULL(cp.Fasting, 0) AS Fasting, cp.DailyLimit, cp.Description
              FROM bill.Service s LEFT JOIN opd.CheckupPackage cp ON cp.ServiceId = s.ServiceId
             WHERE s.FacilityId = @f AND s.GroupCode = 'PKG' AND (@all = 1 OR (s.IsActive = 1 AND cp.ServiceId IS NOT NULL)) ORDER BY s.Name", new { f = who.FacilityId, all = all ? 1 : 0 })).ToList();
        var items = (await c.QueryAsync<(int PackageId, string Name, string? Station)>("SELECT PackageId, Name, Station FROM opd.CheckupItem ORDER BY PackageId, SortOrder")).ToLookup(x => x.PackageId);
        foreach (var r in rows) r.Items = items[r.Id].Select(i => new CheckupItemInput(i.Name, i.Station)).ToList();
        return rows;
    }
    public sealed class PackageRow
    {
        public int Id { get; set; } public string Code { get; set; } = ""; public string Name { get; set; } = ""; public decimal Price { get; set; } public bool Active { get; set; }
        public int? SetUp { get; set; } public string ForGender { get; set; } = "A"; public byte? MinAge { get; set; } public byte? MaxAge { get; set; } public bool Fasting { get; set; }
        public short? DailyLimit { get; set; } public string? Description { get; set; } public List<CheckupItemInput> Items { get; set; } = new();
    }

    public async Task<object> SavePackageAsync(HrCaller who, CheckupPackageInput b)
    {
        var items = (b.Items ?? new()).Where(i => !string.IsNullOrWhiteSpace(i.Name)).ToList();
        if (items.Count == 0) throw Invalid("items", "List the tests and checks in the package");
        var g = (b.ForGender ?? "A").ToUpperInvariant();
        if (g is not ("A" or "M" or "F")) throw Invalid("forGender", "Choose who the package is for");
        if (b.MinAge is < 0 or > 120 || b.MaxAge is < 0 or > 120 || (b.MinAge is { } lo && b.MaxAge is { } hi && hi < lo)) throw Invalid("maxAge", "Check the ages");
        if (b.DailyLimit is < 1 or > 500) throw Invalid("dailyLimit", "Check the daily limit");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        int id;
        if (b.ServiceId is { } sid)
        {
            id = await c.ExecuteScalarAsync<int?>("SELECT ServiceId FROM bill.Service WHERE ServiceId = @sid AND FacilityId = @f AND GroupCode = 'PKG'", new { sid, f = who.FacilityId }, tx)
                ?? throw new NotFound("Package not found");
            if (Clean(b.Name, 150) is { } nm) await c.ExecuteAsync("UPDATE bill.Service SET Name = @nm, Price = ISNULL(@p, Price), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE ServiceId = @id",
                new { nm, p = b.Price, u = who.Username, id }, tx);
        }
        else
        {
            var name = Clean(b.Name, 150) ?? throw Invalid("name", "Name the package");
            if (b.Price is not > 0) throw Invalid("price", "Enter the price");
            var n = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) + 1 FROM bill.Service WHERE FacilityId = @f AND Code LIKE 'HC[0-9][0-9][0-9][0-9]'", new { f = who.FacilityId }, tx);
            string code; do { code = $"HC{n++:D4}"; } while (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bill.Service WHERE FacilityId = @f AND Code = @code", new { f = who.FacilityId, code }, tx) > 0);
            id = await c.ExecuteScalarAsync<int>("INSERT bill.Service (FacilityId, Code, Name, GroupCode, Price, CreatedBy) OUTPUT INSERTED.ServiceId VALUES (@f, @code, @name, 'PKG', @p, @u)",
                new { f = who.FacilityId, code, name, p = b.Price, u = who.Username }, tx);
        }
        await c.ExecuteAsync(@"MERGE opd.CheckupPackage AS t USING (SELECT @id AS ServiceId) s ON t.ServiceId = s.ServiceId
            WHEN MATCHED THEN UPDATE SET ForGender = @g, MinAge = @lo, MaxAge = @hi, Fasting = @fast, DailyLimit = @lim, Description = @d, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
            WHEN NOT MATCHED THEN INSERT (ServiceId, ForGender, MinAge, MaxAge, Fasting, DailyLimit, Description, UpdatedBy) VALUES (@id, @g, @lo, @hi, @fast, @lim, @d, @u);
            DELETE opd.CheckupItem WHERE PackageId = @id;",
            new { id, g, lo = b.MinAge, hi = b.MaxAge, fast = b.Fasting, lim = b.DailyLimit, d = Clean(b.Description, 500), u = who.Username }, tx);
        short o = 0;
        foreach (var i in items)
            await c.ExecuteAsync("INSERT opd.CheckupItem (PackageId, SortOrder, Name, Station) VALUES (@id, @o, @n, @s)", new { id, o = ++o, n = Clean(i.Name, 150), s = Clean(i.Station, 60) }, tx);
        await tx.CommitAsync();
        return new { id };
    }

    private const string BookingSql = @"SELECT b.BookingId AS id, b.BookingNo AS bookingNo, b.BookDate AS bookDate, b.ArriveTime AS arriveTime, b.Status AS status, b.Company AS company,
            b.Remarks AS remarks, b.ArrivedAt AS arrivedAt, b.CompletedAt AS completedAt, b.CancelReason AS cancelReason, b.CreatedBy AS createdBy, b.CreatedAt AS createdAt,
            p.Uhid AS uhid, ISNULL(CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName), b.ProvisionalName) AS name, ISNULL(p.Mobile, b.Mobile) AS mobile,
            p.GenderCode AS gender, CAST(p.DateOfBirth AS datetime2) AS dob, s.ServiceId AS packageId, s.Name AS package, cp.Fasting AS fasting,
            (SELECT COUNT(*) FROM opd.CheckupStep x WHERE x.BookingId = b.BookingId) AS steps,
            (SELECT COUNT(*) FROM opd.CheckupStep x WHERE x.BookingId = b.BookingId AND x.Status <> 'PENDING') AS stepsDone
          FROM opd.CheckupBooking b JOIN bill.Service s ON s.ServiceId = b.PackageId JOIN opd.CheckupPackage cp ON cp.ServiceId = b.PackageId
          LEFT JOIN pat.Patient p ON p.PatientId = b.PatientId";

    public async Task<object> BookingsAsync(HrCaller who, DateOnly? date, string? q)
    {
        await using var c = await _db.OpenAsync();
        var d = (date ?? TodayIst).ToDateTime(TimeOnly.MinValue);
        q = Clean(q, 60);
        var rows = await c.QueryAsync(BookingSql + @" WHERE (@all = 1 OR b.FacilityId = @f) AND (@q IS NOT NULL OR b.BookDate = @d)
              AND (@q IS NULL OR b.BookingNo LIKE '%' + @q + '%' OR p.Uhid LIKE '%' + @q + '%' OR p.SearchName LIKE '%' + UPPER(@q) + '%' OR b.ProvisionalName LIKE '%' + @q + '%' OR b.Mobile LIKE @q + '%')
             ORDER BY b.BookDate DESC, CASE b.Status WHEN 'ARRIVED' THEN 0 WHEN 'BOOKED' THEN 1 ELSE 2 END, b.ArriveTime, b.BookingId", new { f = who.FacilityId, all = who.Admin ? 1 : 0, d, q });
        var counts = await c.QueryAsync("SELECT b.PackageId AS packageId, COUNT(*) AS booked FROM opd.CheckupBooking b WHERE (@all = 1 OR b.FacilityId = @f) AND b.BookDate = @d AND b.Status <> 'CANCELLED' GROUP BY b.PackageId",
            new { f = who.FacilityId, all = who.Admin ? 1 : 0, d });
        return new { rows, counts };
    }

    public async Task<object> BookingAsync(HrCaller who, long id)
    {
        await using var c = await _db.OpenAsync();
        var b = await c.QuerySingleOrDefaultAsync(BookingSql + " WHERE b.BookingId = @id AND (@all = 1 OR b.FacilityId = @f)", new { id, f = who.FacilityId, all = who.Admin ? 1 : 0 })
            ?? throw new NotFound("Booking not found");
        var steps = await c.QueryAsync("SELECT StepId AS id, Name AS name, Station AS station, Status AS status, DoneAt AS doneAt, DoneBy AS doneBy, Note AS note FROM opd.CheckupStep WHERE BookingId = @id ORDER BY SortOrder", new { id });
        var items = await c.QueryAsync("SELECT Name AS name, Station AS station FROM opd.CheckupItem WHERE PackageId = @p ORDER BY SortOrder", new { p = (int)b.packageId });
        return new { booking = b, steps, items };
    }

    public async Task<object> BookAsync(HrCaller who, CheckupBookInput b)
    {
        if (b.Date is not { } date) throw Invalid("date", "Pick the date");
        if (date < TodayIst) throw Invalid("date", "The date has passed");
        if (date > TodayIst.AddDays(90)) throw Invalid("date", "Book within 90 days");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var pk = await c.QuerySingleOrDefaultAsync<(int Id, string Name, string G, byte? Lo, byte? Hi, short? Limit, bool Active)>(@"SELECT s.ServiceId, s.Name, cp.ForGender, cp.MinAge, cp.MaxAge, cp.DailyLimit, s.IsActive
              FROM opd.CheckupPackage cp JOIN bill.Service s ON s.ServiceId = cp.ServiceId WHERE cp.ServiceId = @id AND s.FacilityId = @f", new { id = b.PackageId, f = who.FacilityId }, tx);
        if (pk.Id == 0 || !pk.Active) throw Invalid("packageId", "Choose a package");
        DeskPatient? p = null;
        string? name = null, mobile = null;
        if (!string.IsNullOrWhiteSpace(b.Uhid))
        {
            p = await PatientAsync(c, tx, b.Uhid, who);
            if (pk.G != "A" && p.Gender != pk.G) throw Invalid("packageId", $"{pk.Name} is for {(pk.G == "M" ? "men" : "women")}");
            if (p.Dob is { } dob)
            {
                var age = (int)((DateTime.Today - dob).TotalDays / 365.25);
                if (pk.Lo is { } lo && age < lo || pk.Hi is { } hi && age > hi) throw Invalid("packageId", $"{pk.Name} is for ages {pk.Lo?.ToString() ?? "0"} to {pk.Hi?.ToString() ?? "any"}");
            }
        }
        else
        {
            name = Clean(b.Name, 120) ?? throw Invalid("name", "Pick the patient or type the name");
            mobile = Clean(b.Mobile, 15);
            if (!Mobile10(mobile)) throw Invalid("mobile", "Enter a 10-digit mobile number");
        }
        var d = date.ToDateTime(TimeOnly.MinValue);
        if (pk.Limit is { } lim && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opd.CheckupBooking WITH (UPDLOCK, HOLDLOCK) WHERE PackageId = @id AND BookDate = @d AND Status <> 'CANCELLED'", new { id = pk.Id, d }, tx) >= lim)
            throw Invalid("date", $"{pk.Name} is full on that day ({lim} a day)");
        if (p is not null && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opd.CheckupBooking WHERE PatientId = @pid AND BookDate = @d AND Status IN ('BOOKED', 'ARRIVED')", new { pid = p.Id, d }, tx) > 0)
            throw Invalid("date", "The patient already has a check-up booked that day");
        var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, who.FacilityId, "CHECKUP");
        var id = await c.ExecuteScalarAsync<long>(@"INSERT opd.CheckupBooking (FacilityId, BookingNo, PatientId, ProvisionalName, Mobile, PackageId, BookDate, ArriveTime, Company, Remarks, CreatedBy)
            OUTPUT INSERTED.BookingId VALUES (@f, @no, @pid, @name, @mobile, @pk, @d, @t, @co, @rem, @u)",
            new { f = who.FacilityId, no, pid = p?.Id, name, mobile, pk = pk.Id, d, t = b.ArriveTime?.ToTimeSpan(), co = Clean(b.Company, 120), rem = Clean(b.Remarks, 250), u = who.Username }, tx);
        await tx.CommitAsync();
        return new { id, bookingNo = no };
    }

    /// <summary>The patient has come: the package's checks become the day's steps. A booking made before registration needs the UHID now.</summary>
    public async Task ArriveAsync(HrCaller who, long id, CheckupArriveInput b)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var bk = await c.QuerySingleOrDefaultAsync<(long Id, long? PatientId, int PackageId, string Status, DateTime Date, int Fac)>(
            "SELECT BookingId, PatientId, PackageId, Status, BookDate, FacilityId FROM opd.CheckupBooking WITH (UPDLOCK) WHERE BookingId = @id", new { id }, tx);
        if (bk.Id == 0 || (!who.Admin && bk.Fac != who.FacilityId)) throw new NotFound("Booking not found");
        if (bk.Status != "BOOKED") throw Invalid("id", "Only a booked check-up can be marked arrived");
        if (DateOnly.FromDateTime(bk.Date) != TodayIst) throw Invalid("id", "The booking is for another day");
        long pid;
        if (bk.PatientId is { } x) pid = x;
        else
        {
            if (string.IsNullOrWhiteSpace(b.Uhid)) throw Invalid("uhid", "Register the patient first, then give the UHID");
            pid = (await PatientAsync(c, tx, b.Uhid, who)).Id;
        }
        await c.ExecuteAsync(@"UPDATE opd.CheckupBooking SET Status = 'ARRIVED', PatientId = @pid, ArrivedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE BookingId = @id;
            INSERT opd.CheckupStep (BookingId, SortOrder, Name, Station) SELECT @id, SortOrder, Name, Station FROM opd.CheckupItem WHERE PackageId = @pk ORDER BY SortOrder;",
            new { id, pid, u = who.Username, pk = bk.PackageId }, tx);
        await tx.CommitAsync();
    }

    public async Task<object> StepAsync(HrCaller who, long id, StepInput b)
    {
        var st = (b.Status ?? "").ToUpperInvariant();
        if (st is not ("PENDING" or "DONE" or "SKIPPED")) throw Invalid("status", "Done, skipped or pending");
        if (st == "SKIPPED" && Clean(b.Note, 150) is null) throw Invalid("note", "Say why it was skipped");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var bk = await c.QuerySingleOrDefaultAsync<(long Id, string Status, int Fac)>("SELECT BookingId, Status, FacilityId FROM opd.CheckupBooking WITH (UPDLOCK) WHERE BookingId = @id", new { id }, tx);
        if (bk.Id == 0 || (!who.Admin && bk.Fac != who.FacilityId)) throw new NotFound("Booking not found");
        if (bk.Status != "ARRIVED") throw Invalid("id", "The patient is not in the check-up now");
        var n = await c.ExecuteAsync(@"UPDATE opd.CheckupStep SET Status = @st, DoneAt = CASE WHEN @st = 'PENDING' THEN NULL ELSE SYSUTCDATETIME() END,
                DoneBy = CASE WHEN @st = 'PENDING' THEN NULL ELSE @u END, Note = @note WHERE StepId = @sid AND BookingId = @id",
            new { st, u = who.Username, note = Clean(b.Note, 150), sid = b.StepId, id }, tx);
        if (n == 0) throw new NotFound("Step not found");
        var left = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opd.CheckupStep WHERE BookingId = @id AND Status = 'PENDING'", new { id }, tx);
        await tx.CommitAsync();
        return new { left };
    }

    public async Task CheckupStatusAsync(HrCaller who, long id, string status, DeskReason b)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var bk = await c.QuerySingleOrDefaultAsync<(long Id, string Status, int Fac, DateTime Date)>("SELECT BookingId, Status, FacilityId, BookDate FROM opd.CheckupBooking WITH (UPDLOCK) WHERE BookingId = @id", new { id }, tx);
        if (bk.Id == 0 || (!who.Admin && bk.Fac != who.FacilityId)) throw new NotFound("Booking not found");
        switch (status)
        {
            case "COMPLETED":
                if (bk.Status != "ARRIVED") throw Invalid("id", "Only a check-up in progress can be completed");
                if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opd.CheckupStep WHERE BookingId = @id AND Status = 'PENDING'", new { id }, tx) > 0)
                    throw Invalid("id", "Some checks are still pending: mark them done or skipped");
                await c.ExecuteAsync("UPDATE opd.CheckupBooking SET Status = 'COMPLETED', CompletedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE BookingId = @id", new { id, u = who.Username }, tx);
                break;
            case "CANCELLED":
                if (bk.Status != "BOOKED") throw Invalid("id", "Only a booking not yet started can be cancelled");
                var why = Clean(b.Reason, 150) ?? throw Invalid("reason", "Say why the booking is cancelled");
                await c.ExecuteAsync("UPDATE opd.CheckupBooking SET Status = 'CANCELLED', CancelReason = @why, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE BookingId = @id", new { id, why, u = who.Username }, tx);
                break;
            case "NOSHOW":
                if (bk.Status != "BOOKED") throw Invalid("id", "Only a booking not yet started can be marked not come");
                if (DateOnly.FromDateTime(bk.Date) > TodayIst) throw Invalid("id", "The day has not come yet");
                await c.ExecuteAsync("UPDATE opd.CheckupBooking SET Status = 'NOSHOW', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE BookingId = @id", new { id, u = who.Username }, tx);
                break;
            default: throw Invalid("status", "Unknown status");
        }
        await tx.CommitAsync();
    }

    /* ================================================================ home care */
    public static readonly Dictionary<string, string> HomeServices = new()
    {
        ["SAMPLE"] = "Sample collection", ["NURSING"] = "Nursing visit", ["INJECTION"] = "Injection / IV", ["DRESSING"] = "Dressing",
        ["PHYSIO"] = "Physiotherapy", ["DOCTOR"] = "Doctor's visit", ["ELDER"] = "Elder care", ["OTHER"] = "Other"
    };
    private static readonly string[] HvStatuses = { "BOOKED", "ASSIGNED", "ON_THE_WAY", "DONE", "CANCELLED" };

    private const string HvSql = @"SELECT h.HomeVisitId AS id, h.VisitNo AS visitNo, h.ServiceCode AS service, h.Details AS details, h.Address AS address, h.Pin AS pin, h.Landmark AS landmark,
            h.ContactName AS contactName, h.ContactPhone AS contactPhone, h.VisitDate AS visitDate, h.TimeFrom AS timeFrom, h.TimeTo AS timeTo, h.Charges AS charges,
            h.AssignedTo AS assignedTo, h.AssignedName AS assignedName, h.Status AS status, h.Outcome AS outcome, h.DoneAt AS doneAt, h.DoneBy AS doneBy, h.CancelReason AS cancelReason,
            h.CreatedAt AS createdAt, h.CreatedBy AS createdBy, p.Uhid AS uhid, CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName) AS name, p.GenderCode AS gender,
            CAST(p.DateOfBirth AS datetime2) AS dob, p.Mobile AS mobile
          FROM opd.HomeVisit h JOIN pat.Patient p ON p.PatientId = h.PatientId";

    public async Task<object> HomeVisitsAsync(HrCaller who, DateOnly? date, string? status, string? q, bool mine)
    {
        await using var c = await _db.OpenAsync();
        q = Clean(q, 60);
        var rows = await c.QueryAsync(HvSql + @" WHERE (@all = 1 OR h.FacilityId = @f) AND (@q IS NOT NULL OR h.VisitDate = @d) AND (@st IS NULL OR h.Status = @st) AND (@mine = 0 OR h.AssignedTo = @u)
              AND (@q IS NULL OR h.VisitNo LIKE '%' + @q + '%' OR p.Uhid LIKE '%' + @q + '%' OR p.SearchName LIKE '%' + UPPER(@q) + '%' OR h.ContactPhone LIKE @q + '%' OR h.Pin = @q)
             ORDER BY h.VisitDate DESC, CASE h.Status WHEN 'ON_THE_WAY' THEN 0 WHEN 'ASSIGNED' THEN 1 WHEN 'BOOKED' THEN 2 ELSE 3 END, h.TimeFrom, h.HomeVisitId",
            new { f = who.FacilityId, all = who.Admin ? 1 : 0, d = (date ?? TodayIst).ToDateTime(TimeOnly.MinValue), st = Clean(status, 10)?.ToUpperInvariant(), q, mine = mine ? 1 : 0, u = who.Username });
        var staff = await c.QueryAsync("SELECT Username AS username, DisplayName AS name FROM sec.AppUser WHERE IsActive = 1 ORDER BY DisplayName");
        return new { rows, staff, services = HomeServices.Select(s => new { code = s.Key, name = s.Value }) };
    }

    public async Task<object> HomeBookAsync(HrCaller who, HomeVisitInput b)
    {
        var errors = new Dictionary<string, string[]>();
        void E(string f, string m) => errors[f] = new[] { m };
        var svc = (b.Service ?? "").ToUpperInvariant();
        if (!HomeServices.ContainsKey(svc)) E("service", "Choose the service");
        if (b.Date is not { } date) E("date", "Pick the date");
        else if (date < TodayIst) E("date", "The date has passed");
        if (b.From is { } f && b.To is { } t && t <= f) E("to", "The window ends before it starts");
        var pin = Clean(b.Pin, 6);
        if (pin is not null && (pin.Length != 6 || pin.Any(ch => !char.IsDigit(ch)))) E("pin", "Enter the 6-digit PIN");
        if (b.Charges is < 0) E("charges", "Check the charges");
        if (errors.Count > 0) throw new ValidationFailed(errors);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var p = await PatientAsync(c, tx, b.Uhid, who);
        var address = Clean(b.Address, 300) ?? Clean(p.Address, 300) ?? throw Invalid("address", "Enter the address");
        var phone = Clean(b.ContactPhone, 15) ?? p.Mobile;
        if (!Mobile10(phone)) throw Invalid("contactPhone", "Enter a 10-digit phone number");
        var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, who.FacilityId, "HOMEVISIT");
        var id = await c.ExecuteScalarAsync<long>(@"INSERT opd.HomeVisit (FacilityId, VisitNo, PatientId, ServiceCode, Details, Address, Pin, Landmark, ContactName, ContactPhone, VisitDate, TimeFrom, TimeTo, Charges, CreatedBy)
            OUTPUT INSERTED.HomeVisitId VALUES (@fac, @no, @pid, @svc, @det, @addr, @pin, @lm, @cn, @ph, @d, @f, @t, @ch, @u)",
            new { fac = who.FacilityId, no, pid = p.Id, svc, det = Clean(b.Details, 300), addr = address, pin = pin ?? p.Pin, lm = Clean(b.Landmark, 120), cn = Clean(b.ContactName, 100), ph = phone,
                  d = b.Date!.Value.ToDateTime(TimeOnly.MinValue), f = b.From?.ToTimeSpan(), t = b.To?.ToTimeSpan(), ch = b.Charges, u = who.Username }, tx);
        await tx.CommitAsync();
        return new { id, visitNo = no };
    }

    public async Task HomeUpdateAsync(HrCaller who, long id, HomeVisitUpdate b)
    {
        var st = (b.Status ?? "").ToUpperInvariant();
        if (!HvStatuses.Contains(st)) throw Invalid("status", "Unknown status");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var h = await c.QuerySingleOrDefaultAsync<(long Id, string Status, int Fac, string? AssignedTo)>("SELECT HomeVisitId, Status, FacilityId, AssignedTo FROM opd.HomeVisit WITH (UPDLOCK) WHERE HomeVisitId = @id", new { id }, tx);
        if (h.Id == 0 || (!who.Admin && h.Fac != who.FacilityId)) throw new NotFound("Home visit not found");
        if (h.Status is "DONE" or "CANCELLED") throw Invalid("status", "This visit is closed");
        switch (st)
        {
            case "ASSIGNED":
                var user = Clean(b.AssignedTo, 50) ?? throw Invalid("assignedTo", "Choose who goes");
                var name = await c.ExecuteScalarAsync<string?>("SELECT DisplayName FROM sec.AppUser WHERE Username = @user AND IsActive = 1", new { user }, tx) ?? throw Invalid("assignedTo", "Choose a staff member");
                await c.ExecuteAsync("UPDATE opd.HomeVisit SET Status = 'ASSIGNED', AssignedTo = @user, AssignedName = @name, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE HomeVisitId = @id", new { id, user, name, u = who.Username }, tx);
                break;
            case "ON_THE_WAY":
                if (h.AssignedTo is null) throw Invalid("status", "Assign the visit first");
                await c.ExecuteAsync("UPDATE opd.HomeVisit SET Status = 'ON_THE_WAY', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE HomeVisitId = @id", new { id, u = who.Username }, tx);
                break;
            case "DONE":
                if (h.AssignedTo is null) throw Invalid("status", "Assign the visit first");
                var outcome = Clean(b.Outcome, 300) ?? throw Invalid("outcome", "Write what was done");
                await c.ExecuteAsync("UPDATE opd.HomeVisit SET Status = 'DONE', Outcome = @outcome, DoneAt = SYSUTCDATETIME(), DoneBy = @u, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE HomeVisitId = @id", new { id, outcome, u = who.Username }, tx);
                break;
            case "CANCELLED":
                var why = Clean(b.Reason, 150) ?? throw Invalid("reason", "Say why the visit is cancelled");
                await c.ExecuteAsync("UPDATE opd.HomeVisit SET Status = 'CANCELLED', CancelReason = @why, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE HomeVisitId = @id", new { id, why, u = who.Username }, tx);
                break;
            default: throw Invalid("status", "That change is not allowed");
        }
        await tx.CommitAsync();
    }

    /* ================================================================ registration queue */
    /// <summary>Token purposes and their queue (change 089): REG counters, LAB sample collection, PHARM pharmacy pickup.</summary>
    public static readonly Dictionary<string, (char Prefix, string Name, string Queue)> Purposes = new()
    {
        ["NEW"] = ('R', "New registration", "REG"), ["BILLING"] = ('B', "Billing and payment", "REG"), ["ENQUIRY"] = ('E', "Enquiry", "REG"),
        ["APPOINTMENT"] = ('A', "Appointment / OPD visit", "REG"), ["LAB"] = ('L', "Sample collection", "LAB"), ["PHARM"] = ('P', "Medicines", "PHARM")
    };
    public static readonly string[] Queues = { "REG", "LAB", "PHARM" };
    private static string Label(char prefix, int no) => $"{prefix}{no:D3}";
    private static string PurposeOf(string prefix) => Purposes.First(p => p.Value.Prefix.ToString() == prefix).Key;
    private static string QueueOf(string? q) { var x = (q ?? "REG").ToUpperInvariant(); if (!Queues.Contains(x)) throw Invalid("queue", "Unknown queue"); return x; }

    /// <summary>Who may work a queue's desk: registration staff, sample collectors, pharmacy counter staff.</summary>
    public static bool CanDesk(HrCaller who, string queue) => queue switch
    {
        "LAB" => who.Can("lab.collect"),
        "PHARM" => who.Can("phm.counter") || who.Can("phm.ipissue"),
        _ => who.Can("patient.register") || who.Can("opd.book")
    };

    public async Task<object> TokenAsync(HrCaller who, TokenInput b)
    {
        var purpose = (b.Purpose ?? "NEW").ToUpperInvariant();
        if (!Purposes.TryGetValue(purpose, out var pp)) throw Invalid("purpose", "Choose what the patient has come for");
        if (pp.Queue != "REG" && !CanDesk(who, pp.Queue)) throw new Forbidden("You do not work this counter.");
        var mobile = Clean(b.Mobile, 15);
        if (mobile is not null && !Mobile10(mobile)) throw Invalid("mobile", "Enter a 10-digit mobile number");
        await using var c = await _db.OpenAsync();
        string? uhid = null, name = Clean(b.Name, 120);
        if (!string.IsNullOrWhiteSpace(b.Uhid)) { var pt = await PatientAsync(c, null, b.Uhid, who, alive: false); uhid = pt.Uhid; name ??= pt.Name; mobile ??= pt.Mobile; }
        if (pp.Queue == "LAB" && uhid is null) throw Invalid("uhid", "Pick the patient whose samples are to be collected");
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable);
        var d = TodayIst.ToDateTime(TimeOnly.MinValue);
        if (uhid is not null && pp.Queue != "REG")
        {
            var open = await c.ExecuteScalarAsync<string?>(@"SELECT TOP 1 CONCAT(Prefix, RIGHT('00' + CAST(TokenNo AS varchar(5)), 3)) FROM opd.RegToken
                  WHERE FacilityId = @f AND TokenDate = @d AND QueueCode = @q AND Uhid = @uhid AND Status IN ('WAITING', 'CALLED')", new { f = who.FacilityId, d, q = pp.Queue, uhid }, tx);
            if (open is not null) throw Invalid("uhid", $"The patient already holds token {open}");
        }
        var no = await c.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(TokenNo), 0) + 1 FROM opd.RegToken WITH (UPDLOCK, HOLDLOCK) WHERE FacilityId = @f AND TokenDate = @d AND Prefix = @p",
            new { f = who.FacilityId, d, p = pp.Prefix.ToString() }, tx);
        var id = await c.ExecuteScalarAsync<long>(@"INSERT opd.RegToken (FacilityId, TokenDate, Prefix, TokenNo, Priority, PriorityNote, Name, Mobile, Uhid, QueueCode, CreatedBy)
            OUTPUT INSERTED.TokenId VALUES (@f, @d, @p, @no, @pri, @pn, @name, @mobile, @uhid, @q, @u)",
            new { f = who.FacilityId, d, p = pp.Prefix.ToString(), no, pri = b.Priority, pn = b.Priority ? Clean(b.PriorityNote, 60) : null, name, mobile, uhid, q = pp.Queue, u = who.Username }, tx);
        var ahead = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opd.RegToken WHERE FacilityId = @f AND TokenDate = @d AND Prefix = @p AND Status = 'WAITING' AND TokenId < @id",
            new { f = who.FacilityId, d, p = pp.Prefix.ToString(), id }, tx);
        await tx.CommitAsync();
        return new { id, token = Label(pp.Prefix, no), purpose = pp.Name, queue = pp.Queue, ahead, at = DateTime.UtcNow };
    }

    public async Task<object> QueueAsync(HrCaller who, DateOnly? date, string? queue = null)
    {
        var q = QueueOf(queue);
        await using var c = await _db.OpenAsync();
        var d = (date ?? TodayIst).ToDateTime(TimeOnly.MinValue);
        var rows = (await c.QueryAsync<TokenRow>(@"SELECT TokenId AS Id, Prefix, TokenNo, Priority, PriorityNote, Name, Mobile, Status, Counter, CallCount, CalledAt, CalledBy, DoneAt, DoneBy, Uhid, CreatedAt
              FROM opd.RegToken WHERE FacilityId = @f AND TokenDate = @d AND QueueCode = @q ORDER BY TokenId", new { f = who.FacilityId, d, q })).ToList();
        foreach (var r in rows) { r.Token = Label(r.Prefix[0], r.TokenNo); r.Purpose = PurposeOf(r.Prefix); }
        var waits = rows.Where(r => r.CalledAt is not null).Select(r => (r.CalledAt!.Value - r.CreatedAt).TotalMinutes).ToList();
        return new
        {
            rows, queue = q, canDesk = CanDesk(who, q), purposes = Purposes.Where(p => p.Value.Queue == q).Select(p => new { code = p.Key, prefix = p.Value.Prefix.ToString(), name = p.Value.Name }),
            stats = new { waiting = rows.Count(r => r.Status == "WAITING"), served = rows.Count(r => r.Status == "DONE"), avgWait = waits.Count == 0 ? 0 : Math.Round(waits.Average()) }
        };
    }
    public sealed class TokenRow
    {
        public long Id { get; set; } public string Prefix { get; set; } = ""; public short TokenNo { get; set; } public string Token { get; set; } = ""; public string Purpose { get; set; } = "";
        public bool Priority { get; set; } public string? PriorityNote { get; set; } public string? Name { get; set; } public string? Mobile { get; set; } public string Status { get; set; } = "";
        public string? Counter { get; set; } public byte CallCount { get; set; } public DateTime? CalledAt { get; set; } public string? CalledBy { get; set; } public DateTime? DoneAt { get; set; }
        public string? DoneBy { get; set; } public string? Uhid { get; set; } public DateTime CreatedAt { get; set; }
    }

    /// <summary>Calls a token to a counter: the one given, or the next waiting (priority first, then the oldest), of a purpose if given. Calling a called token again calls it again.</summary>
    public async Task<object> CallAsync(HrCaller who, TokenCallInput b)
    {
        var counter = Clean(b.Counter, 20) ?? throw Invalid("counter", "Say which counter you are at");
        var q = QueueOf(b.Queue);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var d = TodayIst.ToDateTime(TimeOnly.MinValue);
        string? prefix = null;
        if (Clean(b.Purpose, 15) is { } pu) { if (!Purposes.TryGetValue(pu.ToUpperInvariant(), out var pp)) throw Invalid("purpose", "Unknown purpose"); prefix = pp.Prefix.ToString(); q = pp.Queue; }
        if (b.TokenId is { } tid) q = await c.ExecuteScalarAsync<string?>("SELECT QueueCode FROM opd.RegToken WHERE TokenId = @tid AND FacilityId = @f", new { tid, f = who.FacilityId }, tx) ?? throw new NotFound("Token not found");
        if (!CanDesk(who, q)) throw new Forbidden("You do not work this counter.");
        var id = b.TokenId ?? await c.ExecuteScalarAsync<long?>(@"SELECT TOP 1 TokenId FROM opd.RegToken WITH (UPDLOCK, READPAST)
              WHERE FacilityId = @f AND TokenDate = @d AND QueueCode = @q AND Status = 'WAITING' AND (@prefix IS NULL OR Prefix = @prefix) ORDER BY Priority DESC, TokenId",
            new { f = who.FacilityId, d, prefix, q }, tx);
        if (id is null) throw Invalid("counter", "No one is waiting");
        var n = await c.ExecuteAsync(@"UPDATE opd.RegToken SET Status = 'CALLED', Counter = @counter, CallCount = CallCount + 1, CalledAt = SYSUTCDATETIME(), CalledBy = @u
             WHERE TokenId = @id AND FacilityId = @f AND TokenDate = @d AND Status IN ('WAITING', 'CALLED', 'NOSHOW')", new { id, counter, u = who.Username, f = who.FacilityId, d }, tx);
        if (n == 0) throw Invalid("tokenId", "That token cannot be called");
        var t = await c.QuerySingleAsync<(string Prefix, short No)>("SELECT Prefix, TokenNo FROM opd.RegToken WHERE TokenId = @id", new { id }, tx);
        await tx.CommitAsync();
        return new { id, token = Label(t.Prefix[0], t.No), counter };
    }

    public async Task DoneAsync(HrCaller who, long id, TokenDoneInput b)
    {
        var st = (b.Status ?? "DONE").ToUpperInvariant();
        if (st is not ("DONE" or "NOSHOW" or "CANCELLED" or "WAITING")) throw Invalid("status", "Unknown status");
        await using var c = await _db.OpenAsync();
        var q = await c.ExecuteScalarAsync<string?>("SELECT QueueCode FROM opd.RegToken WHERE TokenId = @id AND FacilityId = @f", new { id, f = who.FacilityId }) ?? throw new NotFound("Token not found");
        if (!CanDesk(who, q)) throw new Forbidden("You do not work this counter.");
        string? uhid = null;
        if (!string.IsNullOrWhiteSpace(b.Uhid)) uhid = (await PatientAsync(c, null, b.Uhid, who, alive: false)).Uhid;
        var n = await c.ExecuteAsync(@"UPDATE opd.RegToken SET Status = @st, Uhid = ISNULL(@uhid, Uhid), DoneAt = CASE WHEN @st = 'WAITING' THEN NULL ELSE SYSUTCDATETIME() END,
                DoneBy = CASE WHEN @st = 'WAITING' THEN NULL ELSE @u END, Counter = CASE WHEN @st = 'WAITING' THEN NULL ELSE Counter END
             WHERE TokenId = @id AND FacilityId = @f AND Status IN ('WAITING', 'CALLED', 'NOSHOW')", new { st, uhid, u = who.Username, id, f = who.FacilityId });
        if (n == 0) throw new NotFound("No open token with that number");
    }

    /// <summary>For the display: the tokens called in the last few minutes, by counter, and how many are waiting.</summary>
    public async Task<object> DisplayAsync(HrCaller who, string? queue = null)
    {
        var q = QueueOf(queue);
        await using var c = await _db.OpenAsync();
        var d = TodayIst.ToDateTime(TimeOnly.MinValue);
        var called = (await c.QueryAsync<(string Prefix, short No, string Counter, DateTime At, byte Calls)>(@"SELECT TOP 12 Prefix, TokenNo, Counter, CalledAt, CallCount FROM opd.RegToken
              WHERE FacilityId = @f AND TokenDate = @d AND QueueCode = @q AND Status = 'CALLED' ORDER BY CalledAt DESC", new { f = who.FacilityId, d, q })).ToList();
        var waiting = await c.QueryAsync<(string Prefix, int N)>("SELECT Prefix, COUNT(*) FROM opd.RegToken WHERE FacilityId = @f AND TokenDate = @d AND QueueCode = @q AND Status = 'WAITING' GROUP BY Prefix", new { f = who.FacilityId, d, q });
        return new
        {
            called = called.Select(x => new { token = Label(x.Prefix[0], x.No), counter = x.Counter, at = x.At, calls = x.Calls }),
            waiting = waiting.Select(w => new { purpose = Purposes[PurposeOf(w.Prefix)].Name, prefix = w.Prefix, count = w.N })
        };
    }
}
