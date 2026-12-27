using System.Data;
using System.Globalization;
using System.Text.Json;
using Dapper;
using Hmis.Api.Billing;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Lab;

/// <summary>
/// Laboratory: test set-up (parameters, normal ranges), lab requests made from billed lab tests,
/// sample collection with sample numbers, receiving in the lab, result entry with high / low / critical flags,
/// verification, the lab report and results for the doctor.
/// Status of a test: ORDERED (billed) → COLLECTED → RECEIVED → RESULTED → VERIFIED, or CANCELLED.
/// </summary>
public sealed partial class LabService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] ResultTypes = { "NUMERIC", "OPTION", "TEXT", "MEMO" };
    private readonly Db _db;
    private readonly int _utcOffsetMinutes;

    public LabService(Db db, IConfiguration cfg)
    {
        _db = db;
        _utcOffsetMinutes = cfg.GetValue("Hospital:UtcOffsetMinutes", 330);
    }

    private DateTime LocalNow => DateTime.UtcNow.AddMinutes(_utcOffsetMinutes);
    private DateOnly Today => DateOnly.FromDateTime(LocalNow);

    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static ValidationFailed Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = new[] { message } });

    private static Task Audit(SqlConnection c, IDbTransaction? tx, string entity, string key, string action, object? oldValues, object? newValues, string by, string? reason = null) =>
        c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, Reason, OldValues, NewValues, ChangedBy)
                         VALUES (@entity, @key, @action, @reason, @oldJson, @newJson, @by)",
            new
            {
                entity, key, action, reason, by,
                oldJson = oldValues is null ? null : JsonSerializer.Serialize(oldValues, Json),
                newJson = newValues is null ? null : JsonSerializer.Serialize(newValues, Json)
            }, tx);

    // ================================================================== from billing

    /// <summary>Called by the OP bill: each billed lab test becomes a lab request. Line numbers follow the bill lines.</summary>
    internal static async Task CreateOrdersForBill(SqlConnection c, IDbTransaction tx, long billId, int facilityId, long patientId, IList<QuoteLine> lines, int? referringDoctorId)
    {
        var encOrders = lines.Where(l => l.OrderId is not null).Select(l => l.OrderId!.Value).ToArray();
        var fromDoctor = encOrders.Length == 0 ? new Dictionary<long, (string Priority, int DoctorId)>() :
            (await c.QueryAsync<(long OrderId, string Priority, int DoctorId)>(@"SELECT o.OrderId, o.Priority, e.DoctorId
                  FROM emr.EncounterOrder o JOIN emr.Encounter e ON e.EncounterId = o.EncounterId WHERE o.OrderId IN @encOrders", new { encOrders }, tx))
            .ToDictionary(x => x.OrderId, x => (x.Priority, x.DoctorId));
        // A profile gives one lab request per test in it (change 064).
        var labIds = lines.Where(l => l.GroupCode == "LAB").Select(l => l.ServiceId).Distinct().ToArray();
        var members = labIds.Length == 0 ? new Dictionary<int, List<(int Id, string Name)>>() :
            (await c.QueryAsync<(int ProfileId, int Id, string Name)>(@"SELECT pt.ProfileServiceId, s.ServiceId, s.Name FROM lab.ProfileTest pt JOIN bill.Service s ON s.ServiceId = pt.TestServiceId
                  WHERE pt.ProfileServiceId IN @labIds ORDER BY pt.ProfileServiceId, pt.SortOrder", new { labIds }, tx))
            .GroupBy(x => x.ProfileId).ToDictionary(g => g.Key, g => g.Select(x => (x.Id, x.Name)).ToList());
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (l.GroupCode != "LAB") continue;
            var pr = "ROUTINE"; int? doctor = l.DoctorId;
            if (l.OrderId is { } oid && fromDoctor.TryGetValue(oid, out var f)) { pr = f.Priority; doctor ??= f.DoctorId; }
            doctor ??= referringDoctorId;
            var tests = members.TryGetValue(l.ServiceId, out var m) ? m : new() { (l.ServiceId, l.ServiceName) };
            var isProfile = members.ContainsKey(l.ServiceId);
            foreach (var t in tests)
                await c.ExecuteAsync(@"INSERT lab.LabOrder (FacilityId, PatientId, BillId, BillLineNo, ServiceId, ServiceName, EncounterOrderId, DoctorId, Priority, ProfileServiceId, ProfileName)
                    VALUES (@facilityId, @patientId, @billId, @lineNo, @sid, @name, @oid, @doctor, @pr, @profileId, @profileName)",
                    new { facilityId, patientId, billId, lineNo = (short)(i + 1), sid = t.Id, name = t.Name, oid = l.OrderId, doctor, pr,
                          profileId = isProfile ? l.ServiceId : (int?)null, profileName = isProfile ? l.ServiceName : null }, tx);
        }
    }

    /// <summary>
    /// Called when a lab test is ordered on the ward for an in-patient (change 060): it is charged to the IP account, and the
    /// lab gets a request for each unit ordered. STAT and urgent orders are urgent in the lab.
    /// </summary>
    internal static Task CreateOrdersForWard(SqlConnection c, IDbTransaction tx, long nurOrderId) =>
        c.ExecuteAsync(@"INSERT lab.LabOrder (FacilityId, PatientId, AdmissionId, NurOrderId, ServiceId, ServiceName, DoctorId, Priority, OrderedAt, ProfileServiceId, ProfileName)
            SELECT o.FacilityId, o.PatientId, o.AdmissionId, o.OrderId, t.ServiceId, t.Name, o.DoctorId,
                   CASE WHEN o.Priority = 'ROUTINE' THEN 'ROUTINE' ELSE 'URGENT' END, o.OrderedAt, t.ProfileId, t.ProfileName
              FROM nur.[Order] o CROSS APPLY (SELECT TOP (o.Qty) 1 AS n FROM sys.all_objects) x
              CROSS APPLY (   -- a profile gives one request per test in it (change 064)
                    SELECT s.ServiceId, s.Name, o.ServiceId AS ProfileId, o.ServiceName AS ProfileName, pt.SortOrder
                      FROM lab.ProfileTest pt JOIN bill.Service s ON s.ServiceId = pt.TestServiceId WHERE pt.ProfileServiceId = o.ServiceId
                    UNION ALL
                    SELECT o.ServiceId, o.ServiceName, NULL, NULL, 0 WHERE NOT EXISTS (SELECT 1 FROM lab.ProfileTest pt WHERE pt.ProfileServiceId = o.ServiceId)) t
             WHERE o.OrderId = @nurOrderId AND o.GroupCode = 'LAB'", new { nurOrderId }, tx);

    /// <summary>A ward order being cancelled: its lab requests are cancelled too, unless the lab already has the sample.</summary>
    internal static async Task CancelOrdersForWard(SqlConnection c, IDbTransaction tx, long nurOrderId, string by, string? why)
    {
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM lab.LabOrder WHERE NurOrderId = @nurOrderId AND Status NOT IN ('ORDERED', 'CANCELLED')", new { nurOrderId }, tx) > 0)
            throw new Hmis.Api.Opd.OpdConflict("The lab has already collected the sample for this test, so it cannot be cancelled here. Ask the lab.");
        await c.ExecuteAsync(@"UPDATE lab.LabOrder SET Status = 'CANCELLED', CancelReason = @why, CancelledAt = SYSUTCDATETIME(), CancelledBy = @by
             WHERE NurOrderId = @nurOrderId AND Status = 'ORDERED'", new { nurOrderId, by, why = why ?? "Cancelled on the ward" }, tx);
    }

    /// <summary>Called when a bill is cancelled: its lab tests are cancelled unless already verified.</summary>
    internal static Task CancelOrdersForBill(SqlConnection c, IDbTransaction tx, long billId, string by) =>
        c.ExecuteAsync(@"UPDATE lab.LabOrder SET Status = 'CANCELLED', CancelReason = N'Bill cancelled', CancelledAt = SYSUTCDATETIME(), CancelledBy = @by
             WHERE BillId = @billId AND Status NOT IN ('VERIFIED', 'CANCELLED')", new { billId, by }, tx);

    // ================================================================== lists

    private const string OrderSql = @"
        SELECT lo.LabOrderId AS Id, lo.BillId, ISNULL(b.BillNo, ad.IpNo) AS BillNo, lo.AdmissionId, ad.IpNo,
               wb.WardBed, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName,
               p.GenderCode AS Gender, p.DateOfBirth AS Dob, p.Mobile, p.IsVip,
               lo.ServiceId, s.Code AS ServiceCode, lo.ServiceName, s.ServiceTypeId AS SectionId, st.Name AS SectionName, s.SampleTypeCode, s.ContainerCode,
               d.FullName AS DoctorName, lo.EncounterOrderId, lo.Priority, lo.Status, lo.SampleId, sm.SampleNo, sm.Status AS SampleStatus,
               lo.OrderedAt, sm.CollectedAt, sm.CollectedBy, sm.CollectedPoint, dsp.DispatchNo, sm.ReceivedAt, lo.ResultedAt, lo.ResultedBy, lo.VerifiedAt, lo.VerifiedBy, lo.Comment, lo.Interpretation, lo.ProfileServiceId, lo.ProfileName, s.TatReportMin,
               (SELECT COUNT(*) FROM lab.Result r WHERE r.LabOrderId = lo.LabOrderId AND r.Flag IS NOT NULL) AS AbnormalCount,
               (SELECT COUNT(*) FROM lab.Result r WHERE r.LabOrderId = lo.LabOrderId AND r.Flag IN ('LL', 'HH')) AS CriticalCount
          FROM lab.LabOrder lo
          JOIN pat.Patient p ON p.PatientId = lo.PatientId
          LEFT JOIN bill.Bill b ON b.BillId = lo.BillId
          LEFT JOIN ipd.Admission ad ON ad.AdmissionId = lo.AdmissionId
          OUTER APPLY (SELECT TOP (1) CONCAT_WS(' · ', w.Name, bd.Code) AS WardBed FROM ipd.AdmissionBed ab JOIN ipd.Bed bd ON bd.BedId = ab.BedId
                        JOIN ipd.Room rm ON rm.RoomId = bd.RoomId JOIN ipd.Ward w ON w.WardId = rm.WardId
                       WHERE ab.AdmissionId = lo.AdmissionId ORDER BY CASE WHEN ab.ToAt IS NULL THEN 0 ELSE 1 END, ab.FromAt DESC) wb
          JOIN bill.Service s ON s.ServiceId = lo.ServiceId
          LEFT JOIN bill.ServiceType st ON st.ServiceTypeId = s.ServiceTypeId
          LEFT JOIN opd.Doctor d ON d.DoctorId = lo.DoctorId
          LEFT JOIN lab.Sample sm ON sm.SampleId = lo.SampleId
          OUTER APPLY (SELECT d.DispatchNo FROM lab.DispatchSample ds JOIN lab.Dispatch d ON d.DispatchId = ds.DispatchId WHERE ds.SampleId = lo.SampleId) dsp";

    /// <summary>Sample collection: tests waiting for a sample (last 7 days), and everything ordered on the chosen day.</summary>
    public async Task<IEnumerable<LabOrderDto>> CollectionAsync(int facilityId, DateOnly? date, string? q)
    {
        await using var c = await _db.OpenAsync();
        var t = Clean(q, 60);
        return await c.QueryAsync<LabOrderDto>(OrderSql + @"
             WHERE lo.FacilityId = @facilityId AND lo.Status <> 'CANCELLED'
               AND ((lo.Status = 'ORDERED' AND lo.OrderedAt >= DATEADD(DAY, -7, SYSUTCDATETIME()))
                    OR CAST(DATEADD(MINUTE, @off, lo.OrderedAt) AS date) = @day)
               AND (@t IS NULL OR p.Uhid = @t OR p.Mobile = @t OR b.BillNo = @t OR ad.IpNo = @t OR CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) LIKE '%' + @t + '%')
             ORDER BY CASE lo.Status WHEN 'ORDERED' THEN 0 ELSE 1 END, CASE lo.Priority WHEN 'URGENT' THEN 0 ELSE 1 END, lo.OrderedAt",
            new { facilityId, day = date ?? Today, off = _utcOffsetMinutes, t });
    }

    /// <summary>Lab worklist: collected tests still being worked on (last 7 days), and tests verified on the chosen day.</summary>
    public async Task<IEnumerable<LabOrderDto>> WorklistAsync(int facilityId, DateOnly? date, int? sectionId, string? q)
    {
        await using var c = await _db.OpenAsync();
        var t = Clean(q, 60);
        return await c.QueryAsync<LabOrderDto>(OrderSql + @"
             WHERE lo.FacilityId = @facilityId AND lo.SampleId IS NOT NULL
               AND ((lo.Status IN ('COLLECTED', 'RECEIVED', 'RESULTED') AND sm.CollectedAt >= DATEADD(DAY, -7, SYSUTCDATETIME()))
                    OR (lo.Status = 'VERIFIED' AND CAST(DATEADD(MINUTE, @off, lo.VerifiedAt) AS date) = @day))
               AND (@sectionId IS NULL OR s.ServiceTypeId = @sectionId)
               AND (@t IS NULL OR sm.SampleNo = @t OR p.Uhid = @t OR CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) LIKE '%' + @t + '%')
             ORDER BY CASE lo.Priority WHEN 'URGENT' THEN 0 ELSE 1 END, sm.CollectedAt, sm.SampleNo, lo.BillLineNo",
            new { facilityId, day = date ?? Today, off = _utcOffsetMinutes, sectionId, t });
    }

    public async Task<IEnumerable<SectionDto>> SectionsAsync()
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<SectionDto>("SELECT ServiceTypeId AS Id, Name FROM bill.ServiceType WHERE GroupCode = 'LAB' AND IsActive = 1 ORDER BY SortOrder, Name");
    }

    // ================================================================== samples

    private const string SampleSql = @"
        SELECT sm.SampleId AS Id, sm.SampleNo, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName, p.GenderCode AS Gender, p.DateOfBirth AS Dob,
               sm.SampleTypeCode, sm.ContainerCode, sm.Priority, sm.Status, sm.CollectedAt, sm.CollectedBy, sm.ReceivedAt, sm.RejectReason, sm.CollectedPoint
          FROM lab.Sample sm JOIN pat.Patient p ON p.PatientId = sm.PatientId";

    private static async Task<SampleDto> LoadSample(SqlConnection c, IDbTransaction? tx, long id)
    {
        var s = await c.QuerySingleOrDefaultAsync<SampleDto>(SampleSql + " WHERE sm.SampleId = @id", new { id }, tx) ?? throw new NotFound("Sample not found");
        s.Tests = (await c.QueryAsync<string>("SELECT ServiceName FROM lab.LabOrder WHERE SampleId = @id AND Status <> 'CANCELLED' ORDER BY BillLineNo, LabOrderId", new { id }, tx)).ToList();
        return s;
    }

    /// <summary>Collects the chosen tests: one sample (tube) per sample type and container, each with its own number.</summary>
    public async Task<List<SampleDto>> CollectAsync(CollectRequest b, int facilityId, string by)
    {
        var ids = (b.LabOrderIds ?? new()).Distinct().ToArray();
        if (ids.Length == 0) throw Invalid("labOrderIds", "Tick the tests to collect");
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var orders = (await c.QueryAsync<OrderState>(@"SELECT lo.LabOrderId AS Id, lo.PatientId, lo.Status, lo.SampleId, lo.ServiceId, lo.ServiceName, lo.Priority,
                   s.SampleTypeCode, s.ContainerCode, lo.FacilityId
              FROM lab.LabOrder lo WITH (UPDLOCK) JOIN bill.Service s ON s.ServiceId = lo.ServiceId WHERE lo.LabOrderId IN @ids", new { ids }, tx)).ToList();
        if (orders.Count != ids.Length || orders.Any(o => o.FacilityId != facilityId)) throw new NotFound("One of the tests is not in the list any more");
        if (orders.Select(o => o.PatientId).Distinct().Count() > 1) throw Invalid("labOrderIds", "Collect one patient at a time");
        var done = orders.FirstOrDefault(o => o.Status != "ORDERED");
        if (done is not null) throw new OpdConflict($"{done.ServiceName} is already {done.Status.ToLowerInvariant()}. Refresh the list.");
        var point = Clean(b.Point, 40);
        HomeVisitRow? hv = null;
        if (b.HomeVisitId is { } hvId)
        {
            hv = await c.QuerySingleOrDefaultAsync<HomeVisitRow>("SELECT HomeVisitId AS Id, VisitNo, PatientId, FacilityId, ServiceCode, Status, AssignedTo FROM opd.HomeVisit WITH (UPDLOCK) WHERE HomeVisitId = @hvId", new { hvId }, tx);
            if (hv is null || hv.FacilityId != facilityId || hv.ServiceCode != "SAMPLE") throw new NotFound("Home collection visit not found");
            if (hv.PatientId != orders[0].PatientId) throw Invalid("homeVisitId", "These tests are for another patient");
            if (hv.Status is "DONE" or "CANCELLED") throw new OpdConflict($"Home visit {hv.VisitNo} is closed");
            point = Clean("Home " + hv.VisitNo, 40);
        }
        var today = Today;
        var result = new List<SampleDto>();
        foreach (var g in orders.GroupBy(o => (o.SampleTypeCode ?? "", o.ContainerCode ?? "")))
        {
            var p = new DynamicParameters();
            p.Add("@FacilityId", facilityId); p.Add("@CounterDate", today.ToDateTime(TimeOnly.MinValue), DbType.Date);
            p.Add("@Kind", "LABSAMPLE"); p.Add("@ScopeId", 0); p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
            await c.ExecuteAsync("opd.usp_NextDailyNumber", p, tx, commandType: CommandType.StoredProcedure);
            var no = today.ToString("yyMMdd") + p.Get<int>("@Number").ToString("D4");
            var pr = g.Any(o => o.Priority == "URGENT") ? "URGENT" : "ROUTINE";
            var sid = await c.ExecuteScalarAsync<long>(@"INSERT lab.Sample (SampleNo, FacilityId, PatientId, SampleTypeCode, ContainerCode, Priority, CollectedBy, CollectedPoint, HomeVisitId)
                OUTPUT INSERTED.SampleId VALUES (@no, @facilityId, @pid, @st, @ct, @pr, @by, @point, @hvId)",
                new { no, facilityId, pid = orders[0].PatientId, st = Clean(g.Key.Item1, 20), ct = Clean(g.Key.Item2, 20), pr, by, point, hvId = hv?.Id }, tx);
            var gids = g.Select(o => o.Id).ToArray();
            var n = await c.ExecuteAsync("UPDATE lab.LabOrder SET Status = 'COLLECTED', SampleId = @sid WHERE LabOrderId IN @gids AND Status = 'ORDERED'", new { sid, gids }, tx);
            if (n != gids.Length) throw new OpdConflict("Someone else collected one of these tests just now. Refresh the list.");
            await Audit(c, tx, "LabSample", no, "C", null, new { tests = g.Select(o => o.ServiceName).ToArray(), sampleType = g.Key.Item1, container = g.Key.Item2 }, by);
            result.Add(await LoadSample(c, tx, sid));
        }
        // change 089: the patient's sample-collection token closes once nothing is left to collect
        await c.ExecuteAsync(@"UPDATE t SET Status = 'DONE', DoneAt = SYSUTCDATETIME(), DoneBy = @by FROM opd.RegToken t JOIN pat.Patient p ON p.Uhid = t.Uhid
             WHERE p.PatientId = @pid AND t.QueueCode = 'LAB' AND t.Status IN ('WAITING', 'CALLED')
               AND NOT EXISTS (SELECT 1 FROM lab.LabOrder lo WHERE lo.PatientId = @pid AND lo.Status = 'ORDERED')", new { pid = orders[0].PatientId, by }, tx);
        // change 098: a home collection visit is done once nothing is left to collect for the patient
        if (hv is not null)
        {
            var nos = string.Join(", ", result.Select(s => s.SampleNo));
            var name = await c.ExecuteScalarAsync<string?>("SELECT DisplayName FROM sec.AppUser WHERE Username = @by", new { by }, tx);
            await c.ExecuteAsync(@"UPDATE opd.HomeVisit SET AssignedTo = ISNULL(AssignedTo, @by), AssignedName = ISNULL(AssignedName, @name),
                    Status = CASE WHEN EXISTS (SELECT 1 FROM lab.LabOrder lo WHERE lo.PatientId = @pid AND lo.Status = 'ORDERED') THEN CASE WHEN Status = 'BOOKED' THEN 'ASSIGNED' ELSE Status END ELSE 'DONE' END,
                    Outcome = LEFT(CONCAT(Outcome + N'; ', N'Samples collected: ', @nos), 300),
                    DoneAt = CASE WHEN EXISTS (SELECT 1 FROM lab.LabOrder lo WHERE lo.PatientId = @pid AND lo.Status = 'ORDERED') THEN DoneAt ELSE SYSUTCDATETIME() END,
                    DoneBy = CASE WHEN EXISTS (SELECT 1 FROM lab.LabOrder lo WHERE lo.PatientId = @pid AND lo.Status = 'ORDERED') THEN DoneBy ELSE @by END,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                 WHERE HomeVisitId = @id", new { id = hv.Id, pid = orders[0].PatientId, by, name = name ?? by, nos }, tx);
        }
        await tx.CommitAsync();
        return result;
    }

    /// <summary>The lab receives a sample (scanning its number).</summary>
    public async Task<SampleDto> ReceiveAsync(string? sampleNo, int facilityId, string by)
    {
        var no = Clean(sampleNo, 20) ?? throw Invalid("sampleNo", "Scan or type the sample number");
        await using var c = await _db.OpenAsync();
        var x = await c.QuerySingleOrDefaultAsync<SampleStateRow>(
            "SELECT SampleId AS Id, Status, FacilityId FROM lab.Sample WHERE SampleNo = @no", new { no });
        if (x is null || x.FacilityId != facilityId) throw new NotFound($"No sample {no}");
        if (x.Status == "REJECTED") throw new OpdConflict($"Sample {no} was rejected. Collect a new sample.");
        if (x.Status == "COLLECTED")
        {
            await c.ExecuteAsync(@"UPDATE lab.Sample SET Status = 'RECEIVED', ReceivedAt = SYSUTCDATETIME(), ReceivedBy = @by WHERE SampleId = @id AND Status = 'COLLECTED';
                UPDATE lab.LabOrder SET Status = 'RECEIVED' WHERE SampleId = @id AND Status = 'COLLECTED';
                UPDATE lab.DispatchSample SET Status = 'RECEIVED', ReceivedAt = SYSUTCDATETIME(), ReceivedBy = @by WHERE SampleId = @id AND Status IN ('SENT', 'MISSING');", new { id = x.Id, by });
            await DispatchStatus(c, null, x.Id, by);
            await Audit(c, null, "LabSample", no, "U", new { status = "COLLECTED" }, new { status = "RECEIVED" }, by);
        }
        return await LoadSample(c, null, x.Id);
    }

    /// <summary>Rejects a sample (haemolysed, clotted, wrong tube ...). Its tests go back to "to collect".</summary>
    public async Task<SampleDto> RejectAsync(long id, string? reason, int facilityId, string by)
    {
        var why = Clean(reason, 200);
        if (why is null || why.Length < 3) throw Invalid("reason", "Give the reason for rejecting the sample");
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var s = await LoadSample(c, tx, id);
        if (s.Status == "REJECTED") throw new OpdConflict("This sample is already rejected");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM lab.LabOrder WHERE SampleId = @id AND Status IN ('RESULTED', 'VERIFIED')", new { id }, tx) > 0)
            throw new OpdConflict("Results are already entered on this sample. Remove them first.");
        await c.ExecuteAsync(@"UPDATE lab.Sample SET Status = 'REJECTED', RejectReason = @why, RejectedAt = SYSUTCDATETIME(), RejectedBy = @by WHERE SampleId = @id;
            UPDATE lab.LabOrder SET Status = 'ORDERED', SampleId = NULL WHERE SampleId = @id AND Status IN ('COLLECTED', 'RECEIVED');
            UPDATE lab.DispatchSample SET Status = 'REJECTED' WHERE SampleId = @id AND Status IN ('SENT', 'MISSING');", new { id, why, by }, tx);
        await DispatchStatus(c, tx, id, by);
        await Audit(c, tx, "LabSample", s.SampleNo, "U", new { status = s.Status }, new { status = "REJECTED" }, by, why);
        await tx.CommitAsync();
        return await LoadSample(c, null, id);
    }

    public async Task<SampleDto> SampleAsync(long? id, string? no, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var sid = id ?? await c.ExecuteScalarAsync<long?>("SELECT SampleId FROM lab.Sample WHERE SampleNo = @no AND FacilityId = @facilityId", new { no = Clean(no, 20), facilityId })
                  ?? throw new NotFound($"No sample {no}");
        return await LoadSample(c, null, sid);
    }

    // ================================================================== ranges and flags

    /// <summary>The range for this patient: the right sex first, then "all"; the narrowest age band that fits.</summary>
    private static RangeRow? PickRange(IEnumerable<RangeRow> ranges, string? gender, int? ageDays)
    {
        var sex = gender is "M" or "F" ? gender : "A";
        var age = ageDays ?? 365 * 30;
        return ranges.Where(r => (r.Sex == sex || r.Sex == "A") && age >= r.AgeFromDays && age <= r.AgeToDays)
            .OrderBy(r => r.Sex == "A" ? 1 : 0).ThenBy(r => r.AgeToDays - r.AgeFromDays).FirstOrDefault();
    }

    private static string Fmt(decimal v, int dec) => v.ToString("F" + Math.Clamp(dec, 0, 4), CultureInfo.InvariantCulture);

    private static string? RefText(RangeRow? r, int dec, string? normalText, string type)
    {
        if (type is "OPTION" or "TEXT") return normalText;
        if (r is null) return null;
        if (r.RangeText is not null) return r.RangeText;
        if (r.Low is { } lo && r.High is { } hi) return $"{Fmt(lo, dec)} - {Fmt(hi, dec)}";
        if (r.Low is { } l) return $"{Fmt(l, dec)} or more";
        if (r.High is { } h) return $"up to {Fmt(h, dec)}";
        return null;
    }

    /// <summary>Reads a numeric result; "&lt;5" and "&gt;1000" are allowed (the number is used for the flag).</summary>
    /// <summary>
    /// The number in a result as written: a leading &lt; &gt; ≤ ≥ = ~ ≈ is a qualifier ("&lt;0.5", "≥ 1000"), commas and spaces
    /// group digits (1,50,000), and a Unicode minus (−) counts as minus. Anything else (e.g. "Haemolysed", "1:80") is not a number.
    /// </summary>
    internal static bool TryNumber(string? v, out decimal n)
    {
        n = 0;
        if (string.IsNullOrWhiteSpace(v)) return false;
        var s = v.Trim().TrimStart('<', '>', '=', '≤', '≥', '~', '≈', '±', ' ', '\u00A0')
            .Replace("\u2212", "-").Replace("\u2013", "-").Replace(",", "").Replace(" ", "").Replace("\u00A0", "").Replace("\u2009", "");
        return decimal.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out n);
    }

    private static string? Flag(string type, string value, RangeRow? r, string? normalText)
    {
        if (type == "NUMERIC" && TryNumber(value, out var n) && r is not null)
        {
            if (r.CriticalLow is { } cl && n < cl) return "LL";
            if (r.CriticalHigh is { } ch && n > ch) return "HH";
            if (r.Low is { } lo && n < lo) return "L";
            if (r.High is { } hi && n > hi) return "H";
            return null;
        }
        if (type == "OPTION" && normalText is not null && !string.Equals(value.Trim(), normalText.Trim(), StringComparison.OrdinalIgnoreCase)) return "A";
        return null;
    }

    // ================================================================== result sheet

    private async Task<ResultSheet> LoadSheet(SqlConnection c, IDbTransaction? tx, long sampleId, long? onlyOrderId = null)
    {
        var sheet = new ResultSheet { Sample = await LoadSample(c, tx, sampleId) };
        var orders = (await c.QueryAsync<LabOrderDto>(OrderSql + " WHERE lo.SampleId = @sampleId AND lo.Status <> 'CANCELLED' AND (@onlyOrderId IS NULL OR lo.LabOrderId = @onlyOrderId) ORDER BY lo.BillLineNo, lo.LabOrderId",
            new { sampleId, onlyOrderId }, tx)).ToList();
        if (orders.Count == 0) return sheet;
        sheet.DoctorName = orders.Select(o => o.DoctorName).FirstOrDefault(n => n is not null);
        var ids = orders.Select(o => o.Id).ToArray();
        var serviceIds = orders.Select(o => o.ServiceId).Distinct().ToArray();
        var pat = await c.QuerySingleAsync<PatientAgeRow>("SELECT p.GenderCode AS Gender, p.DateOfBirth AS Dob FROM lab.Sample s JOIN pat.Patient p ON p.PatientId = s.PatientId WHERE s.SampleId = @sampleId", new { sampleId }, tx);
        var at = DateOnly.FromDateTime(sheet.Sample.CollectedAt.AddMinutes(_utcOffsetMinutes));
        int? ageDays = pat.Dob is { } dob ? at.DayNumber - dob.DayNumber : null;

        var defs = (await c.QueryAsync<SheetParamRow>(@"SELECT lo.LabOrderId, p.ParameterId, p.Code, p.Name, p.Unit, p.ResultType, p.Decimals, p.Options, p.NormalText, p.Method,
                   tp.Heading, tp.IsMandatory, tp.SortOrder, p.NoteLow, p.NoteHigh, p.NoteCritLow, p.NoteCritHigh, p.NoteAbnormal
              FROM lab.LabOrder lo JOIN lab.TestParameter tp ON tp.ServiceId = lo.ServiceId JOIN lab.Parameter p ON p.ParameterId = tp.ParameterId
             WHERE lo.LabOrderId IN @ids ORDER BY tp.SortOrder", new { ids }, tx)).ToList();
        var stored = (await c.QueryAsync<StoredResultRow>(@"SELECT r.LabOrderId, r.ParameterId, r.SortOrder, r.Heading, r.ValueText, r.Flag, r.Unit, r.RefText, p.Name, p.Code, p.ResultType, r.Note
              FROM lab.Result r JOIN lab.Parameter p ON p.ParameterId = r.ParameterId WHERE r.LabOrderId IN @ids", new { ids }, tx)).ToList();
        var rules = await ActiveRules(c, tx);
        var paramIds = defs.Select(d => d.ParameterId).Concat(stored.Select(s => s.ParameterId)).Distinct().ToArray();
        var ranges = (await c.QueryAsync<RangeRow>("SELECT ParameterId, RangeId, Sex, AgeFromDays, AgeToDays, Low, High, CriticalLow, CriticalHigh, RangeText FROM lab.ParameterRange WHERE ParameterId IN @paramIds",
            new { paramIds }, tx)).GroupBy(r => r.ParameterId).ToDictionary(g => g.Key, g => g.ToList());
        // The last verified value of each parameter for this patient, before this sample.
        var prev = (await c.QueryAsync<PrevRow>(@"SELECT x.ParameterId, x.ValueText, x.VerifiedAt AS [At] FROM (
                SELECT r.ParameterId, r.ValueText, lo.VerifiedAt, ROW_NUMBER() OVER (PARTITION BY r.ParameterId ORDER BY lo.VerifiedAt DESC) AS rn
                  FROM lab.Result r JOIN lab.LabOrder lo ON lo.LabOrderId = r.LabOrderId JOIN lab.Sample s2 ON s2.SampleId = lo.SampleId
                 WHERE lo.PatientId = (SELECT PatientId FROM lab.Sample WHERE SampleId = @sampleId) AND lo.Status = 'VERIFIED'
                   AND s2.CollectedAt < @collected AND r.ParameterId IN @paramIds) x WHERE x.rn = 1",
            new { sampleId, collected = sheet.Sample.CollectedAt, paramIds }, tx)).ToDictionary(x => x.ParameterId);

        foreach (var o in orders)
        {
            var t = new ResultTest { Order = o };
            var mine = defs.Where(d => d.LabOrderId == o.Id).ToList();
            var mineStored = stored.Where(s => s.LabOrderId == o.Id).ToDictionary(s => s.ParameterId);
            foreach (var d in mine)
            {
                var r = PickRange(ranges.GetValueOrDefault(d.ParameterId) ?? new(), pat.Gender, ageDays);
                mineStored.TryGetValue(d.ParameterId, out var sv);
                prev.TryGetValue(d.ParameterId, out var pv);
                t.Lines.Add(new ResultLine
                {
                    ParameterId = d.ParameterId, Code = d.Code, Name = d.Name, Unit = d.Unit, ResultType = d.ResultType, Decimals = d.Decimals, Options = d.Options,
                    NormalText = d.NormalText, Method = d.Method, Heading = d.Heading, IsMandatory = d.IsMandatory, SortOrder = d.SortOrder,
                    Low = r?.Low, High = r?.High, CriticalLow = r?.CriticalLow, CriticalHigh = r?.CriticalHigh,
                    RefText = sv?.RefText ?? RefText(r, d.Decimals, d.NormalText, d.ResultType), Value = sv?.ValueText, Flag = sv?.Flag,
                    PreviousValue = pv?.ValueText, PreviousAt = pv?.At, Note = sv?.Note,
                    NoteLow = d.NoteLow, NoteHigh = d.NoteHigh, NoteCritLow = d.NoteCritLow, NoteCritHigh = d.NoteCritHigh, NoteAbnormal = d.NoteAbnormal
                });
            }
            // Values kept for parameters taken off the test since.
            foreach (var sv in mineStored.Values.Where(s => mine.All(d => d.ParameterId != s.ParameterId)))
                t.Lines.Add(new ResultLine { ParameterId = sv.ParameterId, Code = sv.Code, Name = sv.Name, Unit = sv.Unit, ResultType = sv.ResultType, Heading = sv.Heading,
                    SortOrder = sv.SortOrder, RefText = sv.RefText, Value = sv.ValueText, Flag = sv.Flag, Note = sv.Note });
            t.Lines = t.Lines.OrderBy(l => l.SortOrder).ToList();
            t.Rules = LabInterp.ForTest(rules, t.Lines);
            t.SuggestedInterpretation = LabInterp.Suggest(t.Rules, t.Lines);
            sheet.Tests.Add(t);
        }
        return sheet;
    }

    public async Task<ResultSheet> SheetAsync(long sampleId, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int?>("SELECT FacilityId FROM lab.Sample WHERE SampleId = @sampleId", new { sampleId }) != facilityId) throw new NotFound("Sample not found");
        return await LoadSheet(c, null, sampleId);
    }

    /// <summary>Saves the results of one test. With verify = true (needs lab.verify) the test is verified as well.</summary>
    public async Task<ResultSheet> SaveResultsAsync(long labOrderId, ResultsEdit b, bool mayVerify, int facilityId, string by)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var o = await c.QuerySingleOrDefaultAsync<OrderState>(@"SELECT lo.LabOrderId AS Id, lo.PatientId, lo.Status, lo.SampleId, lo.ServiceId, lo.ServiceName, lo.Priority, lo.FacilityId
              FROM lab.LabOrder lo WITH (UPDLOCK) WHERE lo.LabOrderId = @labOrderId", new { labOrderId }, tx);
        if (o is null || o.FacilityId != facilityId) throw new NotFound("Lab test not found");
        if (o.Status == "VERIFIED") throw new OpdConflict($"{o.ServiceName} is verified. Un-verify it first to change a result.");
        if (o.Status is "ORDERED" or "CANCELLED" || o.SampleId is null) throw new OpdConflict($"{o.ServiceName} has no sample collected");
        var verify = b.Verify == true;
        if (verify && !mayVerify) throw new OpdConflict("Your role cannot verify lab reports");

        var sheet = await LoadSheet(c, tx, o.SampleId.Value, labOrderId);
        var test = sheet.Tests.Single();
        var byParam = test.Lines.ToDictionary(l => l.ParameterId);
        var errors = new Dictionary<string, string[]>();
        var changes = new List<object>();
        foreach (var v in b.Values ?? new())
        {
            if (!byParam.TryGetValue(v.ParameterId, out var line)) throw Invalid("values", "One of the values is not a parameter of this test");
            var value = Clean(v.Value, 1000);
            if (value is null)
            {
                if (line.Value is null) continue;
                await c.ExecuteAsync("DELETE lab.Result WHERE LabOrderId = @labOrderId AND ParameterId = @pid", new { labOrderId, pid = v.ParameterId }, tx);
                changes.Add(new { line.Code, old = line.Value, value = (string?)null });
                line.Value = null; line.Flag = null; line.Note = null;
                continue;
            }
            decimal? num = null;
            // A number result may carry a qualifier or a remark ("<0.5", "≥ 1000", "Haemolysed"): kept as written;
            // the number in it (when there is one) is used for the flag and for trends.
            if (line.ResultType == "NUMERIC" && TryNumber(value, out var n) && Math.Abs(n) < 10_000_000_000m) num = n;
            if (line.ResultType == "OPTION" && line.Options is { } opts && !opts.Split('|').Any(x => string.Equals(x.Trim(), value, StringComparison.OrdinalIgnoreCase)))
            { errors["p" + v.ParameterId] = new[] { $"{line.Name}: choose from the list" }; continue; }
            var range = line.Low is null && line.High is null && line.CriticalLow is null && line.CriticalHigh is null ? null
                : new RangeRow { Low = line.Low, High = line.High, CriticalLow = line.CriticalLow, CriticalHigh = line.CriticalHigh };
            var flag = Flag(line.ResultType, value, range, line.NormalText);
            // the note: what the lab wrote, or the parameter's note for this flag (change 061)
            var note = v.Note is null ? LabInterp.Note(line, flag) : Clean(v.Note, 300);
            if (value == line.Value && note == line.Note) continue;
            await c.ExecuteAsync(@"UPDATE lab.Result SET ValueText = @value, ValueNum = @num, Flag = @flag, Unit = @unit, RefText = @ref, SortOrder = @sort, Heading = @heading, Note = @note
                 WHERE LabOrderId = @labOrderId AND ParameterId = @pid;
                IF @@ROWCOUNT = 0 INSERT lab.Result (LabOrderId, ParameterId, SortOrder, Heading, ValueText, ValueNum, Flag, Unit, RefText, Note)
                    VALUES (@labOrderId, @pid, @sort, @heading, @value, @num, @flag, @unit, @ref, @note)",
                new { value, num, flag, unit = line.Unit, @ref = line.RefText, sort = line.SortOrder, heading = line.Heading, labOrderId, pid = v.ParameterId, note }, tx);
            changes.Add(new { line.Code, old = line.Value, value, flag, note });
            line.Value = value; line.Flag = flag; line.Note = note;
        }
        if (errors.Count > 0) throw new ValidationFailed(errors);

        var comment = Clean(b.Comment, 1000);
        var interp = b.Interpretation is null ? LabInterp.Suggest(test.Rules, test.Lines) : Clean(b.Interpretation, 2000);
        var anyValue = test.Lines.Any(l => l.Value is not null) || comment is not null;
        if (verify)
        {
            var missing = test.Lines.Where(l => l.IsMandatory && l.Value is null).Select(l => l.Name).ToList();
            if (!test.Lines.Any(l => l.Value is not null) && comment is null) throw Invalid("values", "Enter the results before verifying");
            if (missing.Count > 0) throw Invalid("values", "Fill in before verifying: " + string.Join(", ", missing.Take(6)) + (missing.Count > 6 ? " …" : ""));
        }
        await c.ExecuteAsync(@"UPDATE lab.LabOrder SET Comment = @comment, Interpretation = @interp,
                Status = CASE WHEN @verify = 1 THEN 'VERIFIED' WHEN @anyValue = 1 THEN 'RESULTED' WHEN Status = 'RESULTED' THEN 'RECEIVED' ELSE Status END,
                ResultedAt = CASE WHEN @anyValue = 1 THEN SYSUTCDATETIME() ELSE ResultedAt END, ResultedBy = CASE WHEN @anyValue = 1 THEN @by ELSE ResultedBy END,
                VerifiedAt = CASE WHEN @verify = 1 THEN SYSUTCDATETIME() ELSE VerifiedAt END, VerifiedBy = CASE WHEN @verify = 1 THEN @by ELSE VerifiedBy END
             WHERE LabOrderId = @labOrderId;
            UPDATE lab.LabOrder SET Status = 'RECEIVED' WHERE LabOrderId = @labOrderId AND Status = 'COLLECTED';
            UPDATE lab.Sample SET Status = 'RECEIVED', ReceivedAt = COALESCE(ReceivedAt, SYSUTCDATETIME()), ReceivedBy = COALESCE(ReceivedBy, @by)
             WHERE SampleId = @sid AND Status = 'COLLECTED';
            -- a ward order is done once the lab has verified every test made from it (change 060)
            UPDATE n SET Status = 'DONE', DoneAt = SYSUTCDATETIME(), DoneBy = @by, DoneNote = N'Lab report verified'
              FROM nur.[Order] n JOIN lab.LabOrder lo ON lo.NurOrderId = n.OrderId
             WHERE lo.LabOrderId = @labOrderId AND @verify = 1 AND n.Status = 'ORDERED'
               AND NOT EXISTS (SELECT 1 FROM lab.LabOrder x WHERE x.NurOrderId = n.OrderId AND x.Status NOT IN ('VERIFIED', 'CANCELLED'));",
            new { comment, interp, verify, anyValue, by, labOrderId, sid = o.SampleId }, tx);
        await Audit(c, tx, "LabOrder", $"{sheet.Sample!.SampleNo}/{labOrderId}", "U", null, new { test = o.ServiceName, changes, verified = verify }, by, verify ? "Verified" : null);
        await tx.CommitAsync();
        return await LoadSheet(c, null, o.SampleId.Value);
    }

    /// <summary>The report of one test, for the doctor (results entered or verified only).</summary>
    public async Task<ResultSheet> ReportAsync(long labOrderId, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var o = await c.QuerySingleOrDefaultAsync<OrderState>("SELECT LabOrderId AS Id, Status, SampleId, ServiceName, FacilityId FROM lab.LabOrder WHERE LabOrderId = @labOrderId", new { labOrderId });
        if (o is null || o.FacilityId != facilityId || o.SampleId is null) throw new NotFound("Lab report not found");
        if (o.Status != "RESULTED" && o.Status != "VERIFIED") throw new OpdConflict($"The {o.ServiceName} report is not ready yet");
        return await LoadSheet(c, null, o.SampleId.Value, labOrderId);
    }

    public async Task<ResultSheet> UnverifyAsync(long labOrderId, string? reason, int facilityId, string by)
    {
        var why = Clean(reason, 200);
        if (why is null || why.Length < 3) throw Invalid("reason", "Give the reason for changing a verified report");
        await using var c = await _db.OpenAsync();
        var o = await c.QuerySingleOrDefaultAsync<OrderState>("SELECT LabOrderId AS Id, Status, SampleId, ServiceName, FacilityId FROM lab.LabOrder WHERE LabOrderId = @labOrderId", new { labOrderId });
        if (o is null || o.FacilityId != facilityId) throw new NotFound("Lab test not found");
        if (o.Status != "VERIFIED") throw new OpdConflict($"{o.ServiceName} is not verified");
        await c.ExecuteAsync("UPDATE lab.LabOrder SET Status = 'RESULTED', VerifiedAt = NULL, VerifiedBy = NULL WHERE LabOrderId = @labOrderId AND Status = 'VERIFIED'", new { labOrderId });
        await Audit(c, null, "LabOrder", labOrderId.ToString(), "U", new { status = "VERIFIED" }, new { status = "RESULTED" }, by, why);
        return await LoadSheet(c, null, o.SampleId!.Value);
    }

    // ================================================================== for the doctor

    /// <summary>Lab results of a patient (entered or verified), newest first, for the consultation's Reports tab.</summary>
    public async Task<List<PatientLabResult>> PatientResultsAsync(string? uhid, int limit)
    {
        var u = (uhid ?? "").Trim().ToUpperInvariant();
        if (u.Length == 0) throw Invalid("uhid", "Choose the patient");
        await using var c = await _db.OpenAsync();
        var list = (await c.QueryAsync<PatientLabResult>(@"SELECT TOP (@limit) lo.LabOrderId, lo.EncounterOrderId, lo.ServiceName, lo.Status, sm.SampleNo, sm.CollectedAt, lo.VerifiedAt, lo.VerifiedBy, lo.Comment, lo.Interpretation
              FROM lab.LabOrder lo JOIN pat.Patient p ON p.PatientId = lo.PatientId LEFT JOIN lab.Sample sm ON sm.SampleId = lo.SampleId
             WHERE p.Uhid = @u AND lo.Status IN ('RESULTED', 'VERIFIED')
             ORDER BY COALESCE(sm.CollectedAt, lo.OrderedAt) DESC, lo.LabOrderId DESC", new { u, limit = Math.Clamp(limit, 1, 300) })).ToList();
        if (list.Count == 0) return list;
        var ids = list.Select(x => x.LabOrderId).ToArray();
        var rows = (await c.QueryAsync<StoredResultRow>(@"SELECT r.LabOrderId, r.ParameterId, r.SortOrder, r.Heading, r.ValueText, r.Flag, r.Unit, r.RefText, p.Name, p.Code, p.ResultType, r.Note
              FROM lab.Result r JOIN lab.Parameter p ON p.ParameterId = r.ParameterId WHERE r.LabOrderId IN @ids ORDER BY r.SortOrder", new { ids }))
            .GroupBy(r => r.LabOrderId).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var x in list)
            x.Lines = (rows.GetValueOrDefault(x.LabOrderId) ?? new()).Select(r => new ResultLine
            {
                ParameterId = r.ParameterId, Code = r.Code, Name = r.Name, ResultType = r.ResultType, Heading = r.Heading, SortOrder = r.SortOrder,
                Value = r.ValueText, Flag = r.Flag, Unit = r.Unit, RefText = r.RefText, Note = r.Note
            }).ToList();
        return list;
    }

    // ================================================================== masters: parameters

    private const string ParamSql = @"SELECT p.ParameterId AS Id, p.Code, p.Name, p.ShortName, p.Unit, p.ResultType, CAST(p.Decimals AS int) AS Decimals, p.Options, p.NormalText, p.Method,
        p.IsActive AS Active, (SELECT COUNT(*) FROM lab.TestParameter tp WHERE tp.ParameterId = p.ParameterId) AS TestCount,
        p.NoteLow, p.NoteHigh, p.NoteCritLow, p.NoteCritHigh, p.NoteAbnormal FROM lab.Parameter p";

    public async Task<List<ParameterDto>> ParametersAsync(string? q, bool includeInactive)
    {
        var t = Clean(q, 60);
        await using var c = await _db.OpenAsync();
        var list = (await c.QueryAsync<ParameterDto>(ParamSql + @" WHERE (@all = 1 OR p.IsActive = 1) AND (@t IS NULL OR p.Name LIKE '%' + @t + '%' OR p.Code LIKE @t + '%' OR p.ShortName LIKE @t + '%')
             ORDER BY p.SortOrder, p.Name", new { all = includeInactive, t })).ToList();
        var ids = list.Select(p => p.Id).ToArray();
        var ranges = ids.Length == 0 ? new Dictionary<int, List<RangeRow>>() :
            (await c.QueryAsync<RangeRow>("SELECT ParameterId, RangeId, Sex, AgeFromDays, AgeToDays, Low, High, CriticalLow, CriticalHigh, RangeText FROM lab.ParameterRange WHERE ParameterId IN @ids ORDER BY Sex, AgeFromDays",
                new { ids })).GroupBy(r => r.ParameterId).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var p in list)
            p.Ranges = (ranges.GetValueOrDefault(p.Id) ?? new()).Select(r => new RangeDto
            {
                Id = r.RangeId, Sex = r.Sex, AgeFromDays = r.AgeFromDays, AgeToDays = r.AgeToDays, Low = r.Low, High = r.High,
                CriticalLow = r.CriticalLow, CriticalHigh = r.CriticalHigh, RangeText = r.RangeText
            }).ToList();
        return list;
    }

    public async Task<ParameterDto> SaveParameterAsync(int? id, ParameterEdit b, string by)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var (pid, code) = await SaveParameterCore(c, tx, id, b, by, null);
        await tx.CommitAsync();
        return (await ParametersAsync(code, true)).First(p => p.Id == pid);
    }

    /// <summary>Checks and saves one parameter in the caller's transaction (also used by the Excel import). newCode: the code for a new parameter, else PRM0001 …</summary>
    private static async Task<(int Id, string Code)> SaveParameterCore(SqlConnection c, SqlTransaction tx, int? id, ParameterEdit b, string by, string? newCode)
    {
        var name = Clean(b.Name, 120);
        var type = (b.ResultType ?? "NUMERIC").Trim().ToUpperInvariant();
        var err = new Dictionary<string, string[]>();
        if (name is null) err["name"] = new[] { "Enter the parameter name" };
        if (!ResultTypes.Contains(type)) err["resultType"] = new[] { "Choose the kind of result" };
        if (b.Decimals is { } d && (d < 0 || d > 4)) err["decimals"] = new[] { "Decimals 0 to 4" };
        var options = Clean(b.Options, 400);
        if (type == "OPTION" && (options is null || options.Split('|', StringSplitOptions.RemoveEmptyEntries).Length < 2)) err["options"] = new[] { "Give at least two choices, separated by |" };
        var ranges = b.Ranges ?? new();
        if (ranges.Count > 20) err["ranges"] = new[] { "Up to 20 ranges" };
        for (var i = 0; i < ranges.Count; i++)
        {
            var r = ranges[i];
            if (r.Sex is not ("A" or "M" or "F")) err["ranges"] = new[] { $"Range {i + 1}: sex must be all, male or female" };
            if (r.AgeFromDays < 0 || r.AgeToDays < r.AgeFromDays) err["ranges"] = new[] { $"Range {i + 1}: check the ages" };
            if (r.Low is { } lo && r.High is { } hi && hi < lo) err["ranges"] = new[] { $"Range {i + 1}: high is below low" };
            if (r.Low is null && r.High is null && Clean(r.RangeText, 120) is null) err["ranges"] = new[] { $"Range {i + 1}: give low, high or a text" };
        }
        if ((b.Unit ?? "").Trim().Length > 30) err["unit"] = new[] { "Unit: up to 30 characters" };
        if (err.Count > 0) throw new ValidationFailed(err);
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM lab.Parameter WHERE Name = @name AND (@id IS NULL OR ParameterId <> @id)", new { name, id }, tx))
            throw Invalid("name", $"There is already a parameter called '{name}'");
        var v = new { name, shortName = Clean(b.ShortName, 30), unit = Clean(b.Unit, 30), type, dec = (byte)(b.Decimals ?? 0), options = type == "OPTION" ? options : null,
                      normal = Clean(b.NormalText, 100), method = Clean(b.Method, 100), active = b.Active ?? true, by, id,
                      nl = Clean(b.NoteLow, 300), nh = Clean(b.NoteHigh, 300), nll = Clean(b.NoteCritLow, 300), nhh = Clean(b.NoteCritHigh, 300), na = Clean(b.NoteAbnormal, 300) };
        string code;
        var isNew = id is null;
        if (id is null)
        {
            if (newCode is not null)
            {
                if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM lab.Parameter WHERE Code = @newCode", new { newCode }, tx) > 0) throw Invalid("code", $"Code {newCode} is already used");
                code = newCode;
            }
            else
            {
                var n = await c.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(CAST(SUBSTRING(Code, 4, 10) AS int)), 0) FROM lab.Parameter WITH (UPDLOCK, HOLDLOCK) WHERE Code LIKE 'PRM[0-9]%' AND ISNUMERIC(SUBSTRING(Code, 4, 10)) = 1", transaction: tx);
                code = $"PRM{n + 1:D4}";
            }
            id = await c.ExecuteScalarAsync<int>(@"INSERT lab.Parameter (Code, Name, ShortName, Unit, ResultType, Decimals, Options, NormalText, Method, IsActive, CreatedBy)
                OUTPUT INSERTED.ParameterId VALUES (@code, @name, @shortName, @unit, @type, @dec, @options, @normal, @method, @active, @by)",
                new { code, v.name, v.shortName, v.unit, v.type, v.dec, v.options, v.normal, v.method, v.active, by }, tx);
        }
        else
        {
            code = await c.ExecuteScalarAsync<string?>("SELECT Code FROM lab.Parameter WHERE ParameterId = @id", new { id }, tx) ?? throw new NotFound("Parameter not found");
            await c.ExecuteAsync(@"UPDATE lab.Parameter SET Name = @name, ShortName = @shortName, Unit = @unit, ResultType = @type, Decimals = @dec, Options = @options,
                NormalText = @normal, Method = @method, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ParameterId = @id", v, tx);
        }
        await c.ExecuteAsync("UPDATE lab.Parameter SET NoteLow = @nl, NoteHigh = @nh, NoteCritLow = @nll, NoteCritHigh = @nhh, NoteAbnormal = @na WHERE ParameterId = @id",
            new { id, v.nl, v.nh, v.nll, v.nhh, v.na }, tx);
        await c.ExecuteAsync("DELETE lab.ParameterRange WHERE ParameterId = @id", new { id }, tx);
        foreach (var r in ranges)
            await c.ExecuteAsync(@"INSERT lab.ParameterRange (ParameterId, Sex, AgeFromDays, AgeToDays, Low, High, CriticalLow, CriticalHigh, RangeText)
                VALUES (@id, @Sex, @AgeFromDays, @AgeToDays, @Low, @High, @CriticalLow, @CriticalHigh, @text)",
                new { id, r.Sex, r.AgeFromDays, r.AgeToDays, r.Low, r.High, r.CriticalLow, r.CriticalHigh, text = Clean(r.RangeText, 120) }, tx);
        await Audit(c, tx, "LabParameter", code, isNew ? "C" : "U", null, new { v.name, v.unit, v.type, ranges = ranges.Count }, by);
        return (id.Value, code);
    }

    // ================================================================== masters: tests

    private const string TestSql = @"SELECT s.ServiceId, s.Code, s.Name, s.ServiceTypeId AS SectionId, st.Name AS SectionName, s.SampleTypeCode, s.ContainerCode, s.IsActive AS Active,
        (SELECT COUNT(*) FROM lab.TestParameter tp WHERE tp.ServiceId = s.ServiceId) AS ParameterCount,
        (SELECT COUNT(*) FROM lab.ProfileTest pt WHERE pt.ProfileServiceId = s.ServiceId) AS MemberCount, s.Price
        FROM bill.Service s LEFT JOIN bill.ServiceType st ON st.ServiceTypeId = s.ServiceTypeId";

    public async Task<IEnumerable<LabTestDto>> TestsAsync(int facilityId, string? q)
    {
        var t = Clean(q, 60);
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<LabTestDto>(TestSql + @" WHERE s.FacilityId = @facilityId AND s.GroupCode = 'LAB' AND s.IsSystem = 0
             AND (@t IS NULL OR s.Name LIKE '%' + @t + '%' OR s.Code LIKE @t + '%') ORDER BY st.SortOrder, s.Name", new { facilityId, t });
    }

    public async Task<LabTestDto> TestAsync(int serviceId, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var t = await c.QuerySingleOrDefaultAsync<LabTestDto>(TestSql + " WHERE s.ServiceId = @serviceId AND s.FacilityId = @facilityId AND s.GroupCode = 'LAB'", new { serviceId, facilityId })
                ?? throw new NotFound("Lab test not found");
        t.Parameters = (await c.QueryAsync<TestParameterDto>(@"SELECT p.ParameterId, p.Code, p.Name, p.Unit, p.ResultType, tp.SortOrder, tp.Heading, tp.IsMandatory
              FROM lab.TestParameter tp JOIN lab.Parameter p ON p.ParameterId = tp.ParameterId WHERE tp.ServiceId = @serviceId ORDER BY tp.SortOrder", new { serviceId })).ToList();
        t.Members = (await c.QueryAsync<ProfileMemberDto>(@"SELECT s.ServiceId, s.Code, s.Name, s.Price, (SELECT COUNT(*) FROM lab.TestParameter tp WHERE tp.ServiceId = s.ServiceId) AS ParameterCount
              FROM lab.ProfileTest pt JOIN bill.Service s ON s.ServiceId = pt.TestServiceId WHERE pt.ProfileServiceId = @serviceId ORDER BY pt.SortOrder", new { serviceId })).ToList();
        t.InProfiles = (await c.QueryAsync<string>(@"SELECT s.Name FROM lab.ProfileTest pt JOIN bill.Service s ON s.ServiceId = pt.ProfileServiceId
              WHERE pt.TestServiceId = @serviceId ORDER BY s.Name", new { serviceId })).ToList();
        return t;
    }

    public async Task<LabTestDto> SaveTestAsync(int serviceId, TestSetupEdit b, int facilityId, string by)
    {
        var ps = b.Parameters ?? new();
        var members = (b.Members ?? new()).ToList();
        if (ps.Count > 80) throw Invalid("parameters", "Up to 80 parameters on one test");
        if (members.Count > 0 && ps.Count > 0) throw Invalid("members", "A profile is made of tests and has no parameters of its own. Remove the parameters, or the tests.");
        if (members.Count > 60) throw Invalid("members", "Up to 60 tests in a profile");
        if (members.Distinct().Count() != members.Count) throw Invalid("members", "A test is listed twice");
        if (members.Contains(serviceId)) throw Invalid("members", "A profile cannot contain itself");
        if (ps.Select(p => p.ParameterId).Distinct().Count() != ps.Count) throw Invalid("parameters", "A parameter is listed twice");
        await using var c = await _db.OpenAsync();
        var old = await TestAsync(serviceId, facilityId);
        var st = Clean(b.SampleTypeCode, 20)?.ToUpperInvariant(); var ct = Clean(b.ContainerCode, 20)?.ToUpperInvariant();
        foreach (var (type, code) in new[] { ("SAMPLE_TYPE", st), ("CONTAINER", ct) })
            if (code is not null && !await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM core.LookupValue WHERE TypeCode = @type AND Code = @code AND IsActive = 1", new { type, code }))
                throw Invalid(type == "SAMPLE_TYPE" ? "sampleTypeCode" : "containerCode", "Choose from the list");
        var pids = ps.Select(p => p.ParameterId).ToArray();
        if (pids.Length > 0 && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM lab.Parameter WHERE ParameterId IN @pids AND IsActive = 1", new { pids }) != pids.Length)
            throw Invalid("parameters", "One of the parameters is not in the list or is inactive");
        if (members.Count > 0)
        {
            var mids = members.ToArray();
            var ok = await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM bill.Service s WHERE s.ServiceId IN @mids AND s.FacilityId = @facilityId AND s.GroupCode = 'LAB'
                  AND NOT EXISTS (SELECT 1 FROM lab.ProfileTest pt WHERE pt.ProfileServiceId = s.ServiceId)", new { mids, facilityId });
            if (ok != mids.Length) throw Invalid("members", "Choose lab tests that are not profiles themselves");
        }
        if (members.Count > 0 && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM lab.ProfileTest WHERE TestServiceId = @serviceId", new { serviceId }) > 0)
            throw Invalid("members", "This test is part of a profile, so it cannot be a profile itself");
        await using var tx = await c.BeginTransactionAsync();
        await c.ExecuteAsync("UPDATE bill.Service SET SampleTypeCode = @st, ContainerCode = @ct, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ServiceId = @serviceId",
            new { st, ct, by, serviceId }, tx);
        var oldMembers = old.Members!.Select(x => x.Code).ToArray();
        await c.ExecuteAsync("DELETE lab.ProfileTest WHERE ProfileServiceId = @serviceId", new { serviceId }, tx);
        var msort = 0;
        foreach (var m in members)
            await c.ExecuteAsync("INSERT lab.ProfileTest (ProfileServiceId, TestServiceId, SortOrder) VALUES (@serviceId, @m, @sort)", new { serviceId, m, sort = msort += 10 }, tx);
        await c.ExecuteAsync("DELETE lab.TestParameter WHERE ServiceId = @serviceId", new { serviceId }, tx);
        var sort = 0;
        foreach (var p in ps)
            await c.ExecuteAsync("INSERT lab.TestParameter (ServiceId, ParameterId, SortOrder, Heading, IsMandatory) VALUES (@serviceId, @pid, @sort, @heading, @mand)",
                new { serviceId, pid = p.ParameterId, sort = sort += 10, heading = Clean(p.Heading, 80), mand = p.IsMandatory ?? true }, tx);
        await Audit(c, tx, "LabTest", old.Code, "U", new { parameters = old.Parameters!.Select(x => x.Code).ToArray(), old.SampleTypeCode, old.ContainerCode },
            new { parameters = pids, sampleType = st, container = ct, members = members.Count > 0 || oldMembers.Length > 0 ? members : null }, by);
        await tx.CommitAsync();
        return await TestAsync(serviceId, facilityId);
    }

    // ================================================================== masters: interpretation rules (change 061)

    private const string RuleSql = "SELECT RuleId AS Id, Name, Condition, [Text], SortOrder, IsActive AS Active FROM lab.InterpRule";

    private static async Task<List<InterpRuleDto>> ActiveRules(SqlConnection c, IDbTransaction? tx) =>
        (await c.QueryAsync<InterpRuleDto>(RuleSql + " WHERE IsActive = 1 ORDER BY SortOrder, Name", transaction: tx)).ToList();

    public async Task<IEnumerable<InterpRuleDto>> RulesAsync()
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<InterpRuleDto>(RuleSql + " ORDER BY SortOrder, Name");
    }

    public async Task<InterpRuleDto> SaveRuleAsync(int? id, InterpRuleEdit b, string by)
    {
        var name = Clean(b.Name, 100); var text = Clean(b.Text, 600);
        var cond = string.Join(" & ", (b.Condition ?? "").ToUpperInvariant().Split('&', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        var err = new Dictionary<string, string[]>();
        if (name is null) err["name"] = new[] { "Give the rule a name" };
        if (text is null) err["text"] = new[] { "Write the interpretation to print" };
        var clauses = LabInterp.Parse(cond, out var perr);
        if (clauses is null) err["condition"] = new[] { perr! };
        if (cond.Length > 400) err["condition"] = new[] { "The condition is too long" };
        if (err.Count > 0) throw new ValidationFailed(err);
        await using var c = await _db.OpenAsync();
        var codes = clauses!.Select(x => x.Code).Distinct().ToArray();
        var known = (await c.QueryAsync<string>("SELECT Code FROM lab.Parameter WHERE Code IN @codes", new { codes })).Select(x => x.ToUpperInvariant()).ToHashSet();
        var unknown = codes.Where(x => !known.Contains(x)).ToList();
        if (unknown.Count > 0) throw Invalid("condition", "No parameter with the code " + string.Join(", ", unknown));
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM lab.InterpRule WHERE Name = @name AND (@id IS NULL OR RuleId <> @id)", new { name, id }))
            throw Invalid("name", $"There is already a rule called '{name}'");
        await using var tx = await c.BeginTransactionAsync();
        var p = new { id, name, cond, text, sort = b.SortOrder ?? 100, active = b.Active ?? true, by };
        if (id is null)
            id = await c.ExecuteScalarAsync<int>(@"INSERT lab.InterpRule (Name, Condition, [Text], SortOrder, IsActive, CreatedBy) OUTPUT INSERTED.RuleId
                VALUES (@name, @cond, @text, @sort, @active, @by)", p, tx);
        else if (await c.ExecuteAsync(@"UPDATE lab.InterpRule SET Name = @name, Condition = @cond, [Text] = @text, SortOrder = @sort, IsActive = @active,
                UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE RuleId = @id", p, tx) == 0) throw new NotFound("Rule not found");
        await Audit(c, tx, "LabInterpRule", id.ToString()!, "U", null, new { name, cond, text, p.active }, by);
        await tx.CommitAsync();
        return await c.QuerySingleAsync<InterpRuleDto>(RuleSql + " WHERE RuleId = @id", new { id });
    }

    public async Task<List<PanelDto>> PanelsAsync()
    {
        await using var c = await _db.OpenAsync();
        var panels = (await c.QueryAsync<PanelDto>("SELECT Code, Name, SampleTypeCode, ContainerCode FROM lab.StdPanel ORDER BY Name")).ToList();
        var items = (await c.QueryAsync<PanelItemRow>(@"SELECT i.PanelCode, i.SortOrder, p.ParameterId, p.Code, p.Name, p.Unit, p.ResultType, i.Heading
              FROM lab.StdPanelItem i JOIN lab.Parameter p ON p.Code = i.ParamCode ORDER BY i.PanelCode, i.SortOrder")).GroupBy(i => i.PanelCode).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var p in panels)
            p.Items = (items.GetValueOrDefault(p.Code) ?? new()).Select(i => new TestParameterDto
            { ParameterId = i.ParameterId, Code = i.Code, Name = i.Name, Unit = i.Unit, ResultType = i.ResultType, SortOrder = i.SortOrder, Heading = i.Heading, IsMandatory = true }).ToList();
        return panels;
    }
}
