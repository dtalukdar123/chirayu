using System.Data;
using Dapper;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Ipd;

/* ---------------------------------------------------------------- change 093 */
public sealed record BookingInput(string? Uhid, long? AdviceId, DateTime? ExpectedAt, int? ExpectedDays, string? WardClassCode, int? BedTypeId, int? BedId,
    int? DoctorId, int? DepartmentId, string? Purpose, string? Notes);
public sealed record BookingClose(string? Status, string? Reason);
public sealed record ReleaseInput(string? Reason);
public sealed record PreAuthInput(string? Uhid, long? AdmissionId, long? BookingId, string? Diagnosis, string? Treatment, int? ExpectedDays, decimal? RequestedAmount, string? PayerRef);
public sealed record PreAuthEventInput(string? Kind, decimal? Amount, string? RefNo, string? Note, DateOnly? ValidTill);

/// <summary>
/// Bed booking, retained beds and pre-authorisation (change 093).
/// A booked bed and a retained bed are left out of the free beds (see FreeBedSql) so nobody else is put in them.
/// </summary>
public sealed partial class IpdService
{
    /// <summary>The hold on a booked bed: from this many hours before the expected time to this many after.</summary>
    internal const int HoldBeforeHours = 4, HoldAfterHours = 6;

    /* ================================================================ bed booking */

    private const string BookingSql = @"SELECT b.BookingId AS Id, b.BookingNo, b.PatientId, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS Name, p.GenderCode, p.DateOfBirth, p.Mobile,
            b.AdviceId, b.ExpectedAt, b.ExpectedDays, b.WardClassCode, wc.Name AS WardClassName, b.BedTypeId, bt.Name AS BedTypeName, b.BedId, bd.Code AS BedCode, w.Name AS WardName,
            b.DoctorId, d.FullName AS DoctorName, b.DepartmentId, dp.Name AS DepartmentName, b.Purpose, b.Notes, b.Status,
            CASE WHEN b.Status = 'BOOKED' AND b.ExpectedAt < DATEADD(hour, -6, SYSUTCDATETIME()) THEN 'OVERDUE' ELSE b.Status END AS State,
            b.AdmissionId, a.IpNo, b.CloseReason, b.ClosedAt, b.ClosedBy, b.CreatedAt, b.CreatedBy,
            pp.PayerType, py.Name AS PayerName,
            (SELECT TOP 1 x.PreAuthNo + '|' + x.Status FROM ipd.PreAuth x WHERE x.BookingId = b.BookingId AND x.Status <> 'CANCELLED' ORDER BY x.PreAuthId DESC) AS PreAuth
          FROM ipd.BedBooking b JOIN pat.Patient p ON p.PatientId = b.PatientId
          LEFT JOIN core.LookupValue wc ON wc.TypeCode = 'WARD_CLASS' AND wc.Code = b.WardClassCode
          LEFT JOIN ipd.BedType bt ON bt.BedTypeId = b.BedTypeId
          LEFT JOIN ipd.Bed bd ON bd.BedId = b.BedId LEFT JOIN ipd.Room rm ON rm.RoomId = bd.RoomId LEFT JOIN ipd.Ward w ON w.WardId = rm.WardId
          LEFT JOIN opd.Doctor d ON d.DoctorId = b.DoctorId LEFT JOIN core.Department dp ON dp.DepartmentId = b.DepartmentId
          LEFT JOIN ipd.Admission a ON a.AdmissionId = b.AdmissionId
          OUTER APPLY (SELECT TOP 1 x.PayerType, x.PayerId FROM pat.PatientPayer x WHERE x.PatientId = p.PatientId AND x.IsActive = 1 ORDER BY x.IsDefault DESC, x.PatientPayerId DESC) pp
          LEFT JOIN core.Payer py ON py.PayerId = pp.PayerId";

    /// <summary>Rows with camelCase names, as the screens read them.</summary>
    private static Dictionary<string, object?> Camel(object row) =>
        ((IDictionary<string, object?>)row).ToDictionary(k => char.ToLowerInvariant(k.Key[0]) + k.Key[1..], k => k.Value);

    public async Task<object> BookingsAsync(int facilityId, string? state, string? q)
    {
        await using var c = await _db.OpenAsync();
        var st = (state ?? "open").ToLowerInvariant();
        var term = Clean(q, 60);
        var off = _utcOffsetMinutes;
        var todayUtc = LocalNow.Date.AddMinutes(-off);
        var rows = (await c.QueryAsync(BookingSql + @"
             WHERE b.FacilityId = @facilityId
               AND (   (@st = 'open' AND b.Status = 'BOOKED')
                    OR (@st = 'today' AND b.Status = 'BOOKED' AND b.ExpectedAt >= @todayUtc AND b.ExpectedAt < DATEADD(day, 1, @todayUtc))
                    OR (@st = 'overdue' AND b.Status = 'BOOKED' AND b.ExpectedAt < DATEADD(hour, -6, SYSUTCDATETIME()))
                    OR (@st = 'closed' AND b.Status <> 'BOOKED' AND b.CreatedAt >= DATEADD(day, -60, SYSUTCDATETIME()))
                    OR (@st = 'all' AND b.CreatedAt >= DATEADD(day, -60, SYSUTCDATETIME())))
               AND (@term IS NULL OR b.BookingNo LIKE '%' + @term + '%' OR p.Uhid = @term OR p.Mobile = @term OR CONCAT_WS(' ', p.FirstName, p.LastName) LIKE '%' + @term + '%')
             ORDER BY CASE WHEN b.Status = 'BOOKED' THEN 0 ELSE 1 END, b.ExpectedAt", new { facilityId, st, term, todayUtc })).ToList();
        var counts = await c.QuerySingleAsync(@"SELECT
                SUM(CASE WHEN Status = 'BOOKED' THEN 1 ELSE 0 END) AS [open],
                SUM(CASE WHEN Status = 'BOOKED' AND ExpectedAt >= @todayUtc AND ExpectedAt < DATEADD(day, 1, @todayUtc) THEN 1 ELSE 0 END) AS today,
                SUM(CASE WHEN Status = 'BOOKED' AND ExpectedAt >= DATEADD(day, 1, @todayUtc) AND ExpectedAt < DATEADD(day, 2, @todayUtc) THEN 1 ELSE 0 END) AS tomorrow,
                SUM(CASE WHEN Status = 'BOOKED' AND ExpectedAt < DATEADD(hour, -6, SYSUTCDATETIME()) THEN 1 ELSE 0 END) AS overdue
              FROM ipd.BedBooking WHERE FacilityId = @facilityId", new { facilityId, todayUtc });
        return new { items = rows.Select(r => Camel(r)), counts };
    }

    public async Task<object> BookingAsync(int facilityId, long id)
    {
        await using var c = await _db.OpenAsync();
        object row = await c.QuerySingleOrDefaultAsync(BookingSql + " WHERE b.BookingId = @id AND b.FacilityId = @facilityId", new { id, facilityId }) ?? throw new NotFound("Booking not found");
        return Camel(row);
    }

    /// <summary>Beds by type: how many, in use now, held (booked or retained), free now, and booked for the day asked.</summary>
    public async Task<object> AvailabilityAsync(int facilityId, DateOnly? date)
    {
        var day = date ?? DateOnly.FromDateTime(LocalNow);
        var fromUtc = day.ToDateTime(TimeOnly.MinValue).AddMinutes(-_utcOffsetMinutes);
        await using var c = await _db.OpenAsync();
        var rows = await c.QueryAsync(@"SELECT q.bedTypeId, q.bedTypeName, q.wardClassCode, q.wardClassName, COUNT(*) AS beds, SUM(q.Occ) AS occupied, SUM(q.Ret) AS retained,
                (SELECT COUNT(*) FROM ipd.BedBooking b LEFT JOIN ipd.Bed x ON x.BedId = b.BedId
                  WHERE b.FacilityId = @facilityId AND b.Status = 'BOOKED' AND b.ExpectedAt >= @fromUtc AND b.ExpectedAt < DATEADD(day, 1, @fromUtc)
                    AND (x.BedTypeId = q.bedTypeId OR (b.BedId IS NULL AND (b.BedTypeId = q.bedTypeId OR (b.BedTypeId IS NULL AND b.WardClassCode = q.wardClassCode))))) AS bookedThatDay
              FROM (SELECT bt.BedTypeId AS bedTypeId, bt.Name AS bedTypeName, bt.WardClassCode AS wardClassCode, wc.Name AS wardClassName, ISNULL(wc.SortOrder, 0) AS rank,
                       CASE WHEN EXISTS (SELECT 1 FROM ipd.AdmissionBed ab WHERE ab.BedId = bd.BedId AND ab.ToAt IS NULL) THEN 1 ELSE 0 END AS Occ,
                       CASE WHEN EXISTS (SELECT 1 FROM ipd.BedRetention rt WHERE rt.BedId = bd.BedId AND rt.ReleasedAt IS NULL) THEN 1 ELSE 0 END AS Ret
                      FROM ipd.Bed bd JOIN ipd.Room r ON r.RoomId = bd.RoomId AND r.IsActive = 1 JOIN ipd.Ward w ON w.WardId = r.WardId AND w.IsActive = 1
                      JOIN ipd.BedType bt ON bt.BedTypeId = bd.BedTypeId LEFT JOIN core.LookupValue wc ON wc.TypeCode = 'WARD_CLASS' AND wc.Code = bt.WardClassCode
                     WHERE bd.FacilityId = @facilityId AND bd.Status = 'ACTIVE' AND bt.IsTransit = 0) q
             GROUP BY q.bedTypeId, q.bedTypeName, q.wardClassCode, q.wardClassName, q.rank ORDER BY q.rank, q.bedTypeName", new { facilityId, fromUtc });
        var free = (await c.QueryAsync<FreeBedDto>(FreeBedSql, new { facilityId })).GroupBy(b => b.BedTypeId).ToDictionary(g => g.Key, g => g.Count());
        return new { date = day, rows = rows.Select(r => new { r.bedTypeId, r.bedTypeName, r.wardClassCode, r.wardClassName, r.beds, r.occupied, r.retained, r.bookedThatDay, freeNow = free.GetValueOrDefault((int)r.bedTypeId) }) };
    }

    public async Task<object> SaveBookingAsync(int facilityId, long? id, BookingInput b, string by)
    {
        if (b.ExpectedAt is not { } at) throw Invalid("expectedAt", "Give the date and time the patient is expected");
        var atUtc = at.Kind == DateTimeKind.Utc ? at : at.ToUniversalTime();
        if (atUtc < DateTime.UtcNow.AddHours(-12) || atUtc > DateTime.UtcNow.AddDays(90)) throw Invalid("expectedAt", "The expected time is within the next 90 days");
        if (b.ExpectedDays is < 1 or > 120) throw Invalid("expectedDays", "Expected stay: 1 to 120 days");
        if (b.BedId is null && b.BedTypeId is null && Upper(b.WardClassCode, 20) is null) throw Invalid("bedTypeId", "Choose the kind of bed (or one bed)");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var uhid = Upper(b.Uhid, 30) ?? throw Invalid("uhid", "Pick the patient");
        var p = await FindAdmitPatient(c, tx, uhid) ?? throw Invalid("uhid", $"No patient with UHID {uhid}");
        if (p.IsDeceased) throw Invalid("uhid", "This patient is recorded as deceased");
        if (p.OpenIpNo is not null) throw new OpdConflict($"{p.Name} is already admitted ({p.OpenIpNo}).");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ipd.BedBooking WHERE PatientId = @pid AND Status = 'BOOKED' AND BookingId <> ISNULL(@id, 0)", new { pid = p.PatientId, id }, tx) > 0)
            throw new OpdConflict($"{p.Name} already has a bed booked. Change that booking instead.");
        var wardClass = Upper(b.WardClassCode, 20);
        int? bedTypeId = b.BedTypeId;
        if (b.BedId is { } bedId)
        {
            var bed = await c.QuerySingleOrDefaultAsync<(int BedTypeId, string Status, string Code, string GenderPolicy, string? WardClass)>(@"SELECT bd.BedTypeId, bd.Status, bd.Code, w.GenderPolicy, bt.WardClassCode
                  FROM ipd.Bed bd WITH (UPDLOCK) JOIN ipd.Room r ON r.RoomId = bd.RoomId JOIN ipd.Ward w ON w.WardId = r.WardId JOIN ipd.BedType bt ON bt.BedTypeId = bd.BedTypeId
                 WHERE bd.BedId = @bedId AND bd.FacilityId = @facilityId", new { bedId, facilityId }, tx);
            if (bed.Code is null) throw Invalid("bedId", "Choose the bed from the list");
            if (bed.Status != "ACTIVE") throw Invalid("bedId", $"Bed {bed.Code} is not in use ({bed.Status.ToLowerInvariant()})");
            if ((bed.GenderPolicy == "MALE" && p.GenderCode == "F") || (bed.GenderPolicy == "FEMALE" && p.GenderCode == "M"))
                throw Invalid("bedId", $"Bed {bed.Code} is in a {bed.GenderPolicy.ToLowerInvariant()} ward");
            var clash = await c.ExecuteScalarAsync<string?>(@"SELECT TOP 1 BookingNo FROM ipd.BedBooking WHERE BedId = @bedId AND Status = 'BOOKED' AND BookingId <> ISNULL(@id, 0)
                  AND ExpectedAt > DATEADD(hour, -(@h), @atUtc) AND ExpectedAt < DATEADD(hour, @h, @atUtc)", new { bedId, id, atUtc, h = HoldBeforeHours + HoldAfterHours }, tx);
            if (clash is not null) throw new OpdConflict($"Bed {bed.Code} is booked near that time ({clash}). Choose another bed or time.");
            if (atUtc < DateTime.UtcNow.AddHours(HoldBeforeHours)
                && await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM ipd.AdmissionBed WHERE BedId = @bedId AND ToAt IS NULL", new { bedId }, tx)
                 + await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM ipd.BedRetention WHERE BedId = @bedId AND ReleasedAt IS NULL", new { bedId }, tx) > 0)
                throw new OpdConflict($"Bed {bed.Code} is in use now. Choose a free bed, or book the kind of bed.");
            bedTypeId = bed.BedTypeId; wardClass ??= bed.WardClass;
        }
        else if (bedTypeId is { } bt && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ipd.BedType WHERE BedTypeId = @bt AND FacilityId = @facilityId", new { bt, facilityId }, tx) == 0)
            throw Invalid("bedTypeId", "Choose the bed type from the list");
        if (wardClass is not null && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = 'WARD_CLASS' AND Code = @wardClass", new { wardClass }, tx) == 0)
            throw Invalid("wardClassCode", "Choose the ward class from the list");
        int? deptId = b.DepartmentId;
        if (b.DoctorId is { } did)
        {
            var dd = await c.ExecuteScalarAsync<int?>("SELECT DepartmentId FROM opd.Doctor WHERE DoctorId = @did AND FacilityId = @facilityId AND IsActive = 1", new { did, facilityId }, tx)
                     ?? throw Invalid("doctorId", "Choose an active consultant");
            deptId ??= dd;
        }
        if (b.AdviceId is { } adv && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM emr.AdmissionAdvice WHERE AdviceId = @adv AND PatientId = @pid AND Status = 'OPEN'", new { adv, pid = p.PatientId }, tx) == 0)
            throw Invalid("adviceId", "That admission advice is not open for this patient");
        var args = new
        {
            facilityId, id, pid = p.PatientId, adv = b.AdviceId, atUtc, days = (short?)b.ExpectedDays, wardClass, bedTypeId, bedId = b.BedId, did = b.DoctorId, deptId,
            purpose = Clean(b.Purpose, 200), notes = Clean(b.Notes, 300), by
        };
        string no;
        var isNew = id is null;
        if (id is { } bid)
        {
            no = await c.ExecuteScalarAsync<string?>("SELECT BookingNo FROM ipd.BedBooking WITH (UPDLOCK) WHERE BookingId = @bid AND FacilityId = @facilityId AND Status = 'BOOKED'", new { bid, facilityId }, tx)
                 ?? throw new OpdConflict("Only an open booking can be changed.");
            await c.ExecuteAsync(@"UPDATE ipd.BedBooking SET PatientId = @pid, AdviceId = @adv, ExpectedAt = @atUtc, ExpectedDays = @days, WardClassCode = @wardClass, BedTypeId = @bedTypeId, BedId = @bedId,
                    DoctorId = @did, DepartmentId = @deptId, Purpose = @purpose, Notes = @notes, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE BookingId = @id", args, tx);
        }
        else
        {
            no = $"BKG/{FinancialYear}/{await NextNumber(c, tx, facilityId, "BEDBOOK", FinancialYear):D6}";
            id = await c.ExecuteScalarAsync<long>(@"INSERT ipd.BedBooking (FacilityId, BookingNo, PatientId, AdviceId, ExpectedAt, ExpectedDays, WardClassCode, BedTypeId, BedId, DoctorId, DepartmentId, Purpose, Notes, CreatedBy)
                OUTPUT INSERTED.BookingId VALUES (@facilityId, @no, @pid, @adv, @atUtc, @days, @wardClass, @bedTypeId, @bedId, @did, @deptId, @purpose, @notes, @by)", new
                { facilityId, no, args.pid, args.adv, atUtc, args.days, wardClass, bedTypeId, args.bedId, args.did, deptId, args.purpose, args.notes, by }, tx);
        }
        await Audit(c, tx, "ipd.BedBooking", no, isNew ? "C" : "U", null, new { uhid, at = atUtc, bedTypeId, bedId = b.BedId, wardClass }, by);
        await tx.CommitAsync();
        return new { id, bookingNo = no };
    }

    public async Task CloseBookingAsync(int facilityId, long id, BookingClose b, string by)
    {
        var st = (b.Status ?? "").ToUpperInvariant();
        if (st is not ("CANCELLED" or "NOSHOW")) throw Invalid("status", "Cancel the booking or mark the patient as not come");
        var why = Clean(b.Reason, 200) ?? (st == "NOSHOW" ? "Patient did not come" : throw Invalid("reason", "Say why the booking is cancelled"));
        await using var c = await _db.OpenAsync();
        var n = await c.ExecuteAsync(@"UPDATE ipd.BedBooking SET Status = @st, CloseReason = @why, ClosedAt = SYSUTCDATETIME(), ClosedBy = @by
              WHERE BookingId = @id AND FacilityId = @facilityId AND Status = 'BOOKED'", new { st, why, by, id, facilityId });
        if (n == 0) throw new OpdConflict("Only an open booking can be closed.");
    }

    /* ================================================================ retained beds */

    public async Task<object> RetainedAsync(int facilityId, bool open)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(@"SELECT TOP 200 r.RetentionId AS id, r.BedId AS bedId, bd.Code AS bedCode, w.Name AS wardName, r.AdmissionId AS admissionId, a.IpNo AS ipNo,
                p.Uhid AS uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS name, p.GenderCode AS genderCode, a.Status AS admissionStatus,
                (SELECT TOP 1 b2.Code FROM ipd.AdmissionBed ab JOIN ipd.Bed b2 ON b2.BedId = ab.BedId WHERE ab.AdmissionId = a.AdmissionId AND ab.ToAt IS NULL) AS nowBedCode,
                (SELECT TOP 1 w2.Name FROM ipd.AdmissionBed ab JOIN ipd.Bed b2 ON b2.BedId = ab.BedId JOIN ipd.Room r2 ON r2.RoomId = b2.RoomId JOIN ipd.Ward w2 ON w2.WardId = r2.WardId
                  WHERE ab.AdmissionId = a.AdmissionId AND ab.ToAt IS NULL) AS nowWardName,
                r.Reason AS reason, r.FromAt AS fromAt, r.RetainedBy AS retainedBy, r.ReleasedAt AS releasedAt, r.ReleasedBy AS releasedBy, r.ReleaseReason AS releaseReason
              FROM ipd.BedRetention r JOIN ipd.Bed bd ON bd.BedId = r.BedId JOIN ipd.Room rm ON rm.RoomId = bd.RoomId JOIN ipd.Ward w ON w.WardId = rm.WardId
              JOIN ipd.Admission a ON a.AdmissionId = r.AdmissionId JOIN pat.Patient p ON p.PatientId = a.PatientId
             WHERE bd.FacilityId = @facilityId AND (@open = 0 OR r.ReleasedAt IS NULL) AND (@open = 1 OR r.ReleasedAt >= DATEADD(day, -30, SYSUTCDATETIME()) OR r.ReleasedAt IS NULL)
             ORDER BY CASE WHEN r.ReleasedAt IS NULL THEN 0 ELSE 1 END, r.FromAt DESC", new { facilityId, open });
    }

    public async Task ReleaseAsync(int facilityId, long id, string? reason, string by)
    {
        var why = Clean(reason, 200) ?? throw Invalid("reason", "Say why the bed is released (patient stays in ICU, discharged from there …)");
        await using var c = await _db.OpenAsync();
        var n = await c.ExecuteAsync(@"UPDATE r SET ReleasedAt = SYSUTCDATETIME(), ReleasedBy = @by, ReleaseReason = @why
              FROM ipd.BedRetention r JOIN ipd.Bed bd ON bd.BedId = r.BedId WHERE r.RetentionId = @id AND bd.FacilityId = @facilityId AND r.ReleasedAt IS NULL", new { id, facilityId, by, why });
        if (n == 0) throw new OpdConflict("That bed is already released.");
    }

    /// <summary>Holds on beds for the bed board: booked (within the hold) and retained.</summary>
    public async Task<object> HoldsAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var booked = await c.QueryAsync(@"SELECT b.BedId AS bedId, 'BOOKED' AS kind, b.BookingId AS id, b.BookingNo AS refNo, CONCAT_WS(' ', p.FirstName, p.LastName) AS name, p.GenderCode AS genderCode, p.DateOfBirth AS dateOfBirth,
                b.ExpectedAt AS at, ISNULL(b.Purpose, d.FullName) AS note
              FROM ipd.BedBooking b JOIN pat.Patient p ON p.PatientId = b.PatientId LEFT JOIN opd.Doctor d ON d.DoctorId = b.DoctorId
             WHERE b.FacilityId = @facilityId AND b.Status = 'BOOKED' AND b.BedId IS NOT NULL
               AND SYSUTCDATETIME() >= DATEADD(hour, -@hb, b.ExpectedAt) AND SYSUTCDATETIME() < DATEADD(hour, @ha, b.ExpectedAt)", new { facilityId, hb = HoldBeforeHours, ha = HoldAfterHours });
        var retained = await c.QueryAsync(@"SELECT r.BedId AS bedId, 'RETAINED' AS kind, r.RetentionId AS id, a.IpNo AS refNo, CONCAT_WS(' ', p.FirstName, p.LastName) AS name, p.GenderCode AS genderCode, p.DateOfBirth AS dateOfBirth,
                r.FromAt AS at, r.Reason AS note
              FROM ipd.BedRetention r JOIN ipd.Admission a ON a.AdmissionId = r.AdmissionId JOIN pat.Patient p ON p.PatientId = a.PatientId JOIN ipd.Bed bd ON bd.BedId = r.BedId
             WHERE bd.FacilityId = @facilityId AND r.ReleasedAt IS NULL", new { facilityId });
        return booked.Concat(retained);
    }

    /* ================================================================ pre-authorisation */

    private const string PreAuthSql = @"SELECT x.PreAuthId AS id, x.PreAuthNo AS preAuthNo, x.PatientId AS patientId, p.Uhid AS uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS name,
            p.GenderCode AS genderCode, p.DateOfBirth AS dateOfBirth, x.AdmissionId AS admissionId, a.IpNo AS ipNo, a.Status AS admissionStatus, x.BookingId AS bookingId, bk.BookingNo AS bookingNo,
            x.PayerType AS payerType, x.PayerId AS payerId, py.Name AS payerName, x.SchemeCode AS schemeCode, sc.Name AS schemeName, x.PolicyNumber AS policyNumber, x.MemberId AS memberId,
            x.PayerRef AS payerRef, x.Diagnosis AS diagnosis, x.Treatment AS treatment, x.ExpectedDays AS expectedDays, x.RequestedAmount AS requestedAmount, x.ApprovedAmount AS approvedAmount,
            x.Status AS status, x.ValidTill AS validTill, x.LastEventAt AS lastEventAt, x.CreatedAt AS createdAt, x.CreatedBy AS createdBy
          FROM ipd.PreAuth x JOIN pat.Patient p ON p.PatientId = x.PatientId LEFT JOIN ipd.Admission a ON a.AdmissionId = x.AdmissionId
          LEFT JOIN ipd.BedBooking bk ON bk.BookingId = x.BookingId LEFT JOIN core.Payer py ON py.PayerId = x.PayerId
          LEFT JOIN core.LookupValue sc ON sc.TypeCode = 'GOV_SCHEME' AND sc.Code = x.SchemeCode";

    public async Task<object> PreAuthsAsync(int facilityId, string? state, string? q)
    {
        await using var c = await _db.OpenAsync();
        var st = (state ?? "open").ToLowerInvariant();
        var term = Clean(q, 60);
        var rows = await c.QueryAsync(PreAuthSql + @"
             WHERE x.FacilityId = @facilityId
               AND (   (@st = 'open' AND x.Status IN ('DRAFT', 'SENT', 'QUERY', 'APPROVED', 'ENHANCEMENT'))
                    OR (@st = 'waiting' AND x.Status IN ('SENT', 'ENHANCEMENT'))
                    OR (@st = 'query' AND x.Status = 'QUERY')
                    OR (@st = 'done' AND x.Status IN ('FINAL', 'REJECTED', 'CANCELLED') AND x.CreatedAt >= DATEADD(day, -90, SYSUTCDATETIME()))
                    OR (@st = 'all' AND x.CreatedAt >= DATEADD(day, -90, SYSUTCDATETIME())))
               AND (@term IS NULL OR x.PreAuthNo LIKE '%' + @term + '%' OR x.PayerRef LIKE '%' + @term + '%' OR p.Uhid = @term OR a.IpNo = @term
                    OR CONCAT_WS(' ', p.FirstName, p.LastName) LIKE '%' + @term + '%')
             ORDER BY CASE x.Status WHEN 'QUERY' THEN 0 WHEN 'SENT' THEN 1 WHEN 'ENHANCEMENT' THEN 1 WHEN 'DRAFT' THEN 2 ELSE 3 END, ISNULL(x.LastEventAt, x.CreatedAt)", new { facilityId, st, term });
        var counts = await c.QuerySingleAsync(@"SELECT SUM(CASE WHEN Status = 'DRAFT' THEN 1 ELSE 0 END) AS draft,
                SUM(CASE WHEN Status IN ('SENT', 'ENHANCEMENT') THEN 1 ELSE 0 END) AS waiting, SUM(CASE WHEN Status = 'QUERY' THEN 1 ELSE 0 END) AS query,
                SUM(CASE WHEN Status = 'APPROVED' THEN 1 ELSE 0 END) AS approved,
                SUM(CASE WHEN Status IN ('SENT', 'ENHANCEMENT') AND LastEventAt < DATEADD(hour, -4, SYSUTCDATETIME()) THEN 1 ELSE 0 END) AS late
              FROM ipd.PreAuth WHERE FacilityId = @facilityId", new { facilityId });
        return new { items = rows, counts };
    }

    public async Task<object> PreAuthAsync(int facilityId, long id)
    {
        await using var c = await _db.OpenAsync();
        var x = await c.QuerySingleOrDefaultAsync(PreAuthSql + " WHERE x.PreAuthId = @id AND x.FacilityId = @facilityId", new { id, facilityId }) ?? throw new NotFound("Pre-authorisation not found");
        var events = await c.QueryAsync("SELECT EventId AS id, Kind AS kind, Amount AS amount, RefNo AS refNo, Note AS note, At AS at, DoneBy AS [by] FROM ipd.PreAuthEvent WHERE PreAuthId = @id ORDER BY At, EventId", new { id });
        return new { preAuth = x, events };
    }

    /// <summary>For the IP bill: the approval in force for an admission, if any.</summary>
    public async Task<object> PreAuthForAdmissionAsync(int facilityId, long admissionId)
    {
        await using var c = await _db.OpenAsync();
        return new { preAuth = await c.QueryFirstOrDefaultAsync(PreAuthSql + " WHERE x.FacilityId = @facilityId AND x.AdmissionId = @admissionId AND x.Status NOT IN ('CANCELLED', 'REJECTED') ORDER BY x.PreAuthId DESC",
            new { facilityId, admissionId }) };
    }

    public async Task<object> CreatePreAuthAsync(int facilityId, PreAuthInput b, string by)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        long patientId; string payerType; int? payerId; string? scheme, policy, member, diagnosis = Clean(b.Diagnosis, 300);
        int? days = b.ExpectedDays;
        if (b.AdmissionId is { } aid)
        {
            var a = await c.QuerySingleOrDefaultAsync<(long PatientId, string Status, string PayerType, int? PayerId, string? SchemeCode, string? PolicyNumber, string? MemberId, string? Diagnosis, short? ExpectedDays)>(
                "SELECT PatientId, Status, PayerType, PayerId, SchemeCode, PolicyNumber, MemberId, Diagnosis, ExpectedDays FROM ipd.Admission WHERE AdmissionId = @aid AND FacilityId = @facilityId", new { aid, facilityId }, tx);
            if (a.Status is null) throw Invalid("admissionId", "Admission not found");
            if (a.Status == "CANCELLED") throw Invalid("admissionId", "This admission was cancelled");
            (patientId, payerType, payerId, scheme, policy, member) = (a.PatientId, a.PayerType, a.PayerId, a.SchemeCode, a.PolicyNumber, a.MemberId);
            diagnosis ??= a.Diagnosis; days ??= a.ExpectedDays;
        }
        else
        {
            var uhid = Upper(b.Uhid, 30);
            if (b.BookingId is { } bk)
                uhid ??= await c.ExecuteScalarAsync<string?>("SELECT p.Uhid FROM ipd.BedBooking x JOIN pat.Patient p ON p.PatientId = x.PatientId WHERE x.BookingId = @bk AND x.FacilityId = @facilityId", new { bk, facilityId }, tx);
            if (uhid is null) throw Invalid("uhid", "Pick the patient, the admission or the bed booking");
            var p = await FindAdmitPatient(c, tx, uhid) ?? throw Invalid("uhid", $"No patient with UHID {uhid}");
            (patientId, payerType, payerId, scheme, policy, member) = (p.PatientId, p.PayerType, p.PayerId, p.SchemeCode, p.PolicyNumber, p.MemberId);
            if (b.BookingId is { } bk2 && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ipd.BedBooking WHERE BookingId = @bk2 AND PatientId = @pid", new { bk2, pid = p.PatientId }, tx) == 0)
                throw Invalid("bookingId", "That booking is not this patient's");
        }
        if (payerType is not ("INS" or "CORP" or "GOV")) throw Invalid("uhid", "Pre-authorisation is for patients paid by an insurer, a company or a government scheme. Correct the patient's payer first.");
        var req = Math.Round(b.RequestedAmount ?? 0, 2);
        if (req < 0) throw Invalid("requestedAmount", "Enter the amount asked for");
        var no = $"PA/{FinancialYear}/{await NextNumber(c, tx, facilityId, "PREAUTH", FinancialYear):D6}";
        var id = await c.ExecuteScalarAsync<long>(@"INSERT ipd.PreAuth (FacilityId, PreAuthNo, PatientId, AdmissionId, BookingId, PayerType, PayerId, SchemeCode, PolicyNumber, MemberId, PayerRef,
                Diagnosis, Treatment, ExpectedDays, RequestedAmount, LastEventAt, CreatedBy)
            OUTPUT INSERTED.PreAuthId VALUES (@facilityId, @no, @patientId, @aid, @bk, @payerType, @payerId, @scheme, @policy, @member, @ref, @diagnosis, @treat, @days, @req, SYSUTCDATETIME(), @by)",
            new { facilityId, no, patientId, aid = b.AdmissionId, bk = b.AdmissionId is null ? b.BookingId : null, payerType, payerId, scheme, policy, member, @ref = Clean(b.PayerRef, 60),
                  diagnosis, treat = Clean(b.Treatment, 300), days = (short?)days, req, by }, tx);
        await c.ExecuteAsync("INSERT ipd.PreAuthEvent (PreAuthId, Kind, Amount, DoneBy) VALUES (@id, 'CREATED', @req, @by)", new { id, req, by }, tx);
        await Audit(c, tx, "ipd.PreAuth", no, "C", null, new { patientId, b.AdmissionId, b.BookingId, payerType, payerId, req }, by);
        await tx.CommitAsync();
        return new { id, preAuthNo = no };
    }

    /// <summary>A step in the approval: what happened, the amount, the payer's reference, a note. Moves the status on.</summary>
    public async Task<object> PreAuthEventAsync(int facilityId, long id, PreAuthEventInput b, string by)
    {
        var kind = (b.Kind ?? "").ToUpperInvariant();
        var note = Clean(b.Note, 500); var refNo = Clean(b.RefNo, 60);
        var amt = b.Amount is { } a0 ? Math.Round(a0, 2) : (decimal?)null;
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var x = await c.QuerySingleOrDefaultAsync<(string No, string Status, decimal Requested, decimal Approved)>(
            "SELECT PreAuthNo, Status, RequestedAmount, ApprovedAmount FROM ipd.PreAuth WITH (UPDLOCK) WHERE PreAuthId = @id AND FacilityId = @facilityId", new { id, facilityId }, tx);
        if (x.No is null) throw new NotFound("Pre-authorisation not found");
        string? status = null; decimal? requested = null, approved = null;
        bool Is(params string[] s) => s.Contains(x.Status);
        void Need(bool ok, string msg) { if (!ok) throw new OpdConflict(msg); }
        switch (kind)
        {
            case "SENT":
                Need(Is("DRAFT"), "Only a draft is sent; use the other steps after that.");
                if (amt is { } ra) { if (ra <= 0) throw Invalid("amount", "Enter the amount asked for"); requested = ra; }
                else if (x.Requested <= 0) throw Invalid("amount", "Enter the amount asked for");
                status = "SENT"; break;
            case "QUERY":
                Need(Is("SENT", "ENHANCEMENT"), "A query comes on a request that was sent.");
                if (note is null) throw Invalid("note", "Write what the payer asked"); status = "QUERY"; break;
            case "REPLY":
                Need(Is("QUERY"), "Reply to an open query.");
                if (note is null) throw Invalid("note", "Write what was sent back");
                status = x.Approved > 0 ? "ENHANCEMENT" : "SENT"; break;
            case "APPROVED":
                Need(Is("SENT", "QUERY") && x.Approved == 0, "The first approval comes on a request that was sent. For more money use the enhancement steps.");
                if (amt is not { } ap || ap <= 0) throw Invalid("amount", "Enter the amount approved");
                approved = ap; status = "APPROVED"; break;
            case "ENHANCE_ASKED":
                Need(Is("APPROVED"), "Ask for more only once the first approval has come.");
                if (amt is not { } ea || ea <= 0) throw Invalid("amount", "Enter how much more is asked for");
                requested = x.Requested + ea; status = "ENHANCEMENT"; break;
            case "ENHANCED":
                Need(Is("ENHANCEMENT", "QUERY") && x.Approved > 0, "An enhancement is approved after it is asked for.");
                if (amt is not { } en || en <= x.Approved) throw Invalid("amount", $"Enter the new total approved (more than ₹{x.Approved:0.00})");
                approved = en; status = "APPROVED"; break;
            case "FINAL_ASKED":
                Need(Is("APPROVED"), "Ask for the final approval on an approved request.");
                if (amt is { } fa && fa > 0) requested = fa;
                status = "ENHANCEMENT"; break;
            case "FINAL":
                Need(Is("APPROVED", "ENHANCEMENT", "QUERY") && x.Approved > 0, "The final approval comes after the first approval.");
                if (amt is not { } fn || fn <= 0) throw Invalid("amount", "Enter the final amount approved");
                approved = fn; status = "FINAL"; break;
            case "REJECTED":
                Need(Is("SENT", "QUERY", "ENHANCEMENT"), "Only a request waiting for the payer can be rejected.");
                if (note is null) throw Invalid("note", "Write the payer's reason");
                status = x.Approved > 0 ? "APPROVED" : "REJECTED"; break;   // an enhancement refused leaves the earlier approval
            case "CANCELLED":
                Need(!Is("FINAL", "REJECTED", "CANCELLED"), "This request is already closed.");
                if (note is null) throw Invalid("note", "Say why it is cancelled"); status = "CANCELLED"; break;
            case "NOTE":
                if (note is null) throw Invalid("note", "Write the note"); break;
            default: throw Invalid("kind", "Choose what happened");
        }
        await c.ExecuteAsync("INSERT ipd.PreAuthEvent (PreAuthId, Kind, Amount, RefNo, Note, DoneBy) VALUES (@id, @kind, @amt, @refNo, @note, @by)", new { id, kind, amt, refNo, note, by }, tx);
        await c.ExecuteAsync(@"UPDATE ipd.PreAuth SET Status = ISNULL(@status, Status), RequestedAmount = ISNULL(@requested, RequestedAmount), ApprovedAmount = ISNULL(@approved, ApprovedAmount),
                PayerRef = ISNULL(@refNo, PayerRef), ValidTill = ISNULL(@vt, ValidTill), LastEventAt = SYSUTCDATETIME() WHERE PreAuthId = @id",
            new { status, requested, approved, refNo, vt = b.ValidTill?.ToDateTime(TimeOnly.MinValue), id }, tx);
        await Audit(c, tx, "ipd.PreAuth", x.No, "U", new { x.Status, x.Approved }, new { kind, status, amt, refNo }, by);
        await tx.CommitAsync();
        return await PreAuthAsync(facilityId, id);
    }
}
