using System.Data;
using System.Text.Json;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Framework;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Nursing;

/// <summary>
/// Nursing (change 043): the nursing station board, the in-patient chart (vitals with NEWS2, medicine chart, intake and output,
/// Morse and Braden assessments, notes and SBAR handover) and the doctors' in-patient orders (medicines, investigations).
/// A nurse (nur.chart) charts only for patients whose bed is in one of her nursing stations (ipd.NursingStationUser), unless she works
/// in all of them (ipd.UserNursingAccess.AllStations). Doctors (emr.write) order and write progress notes for any in-patient.
/// Nothing is deleted: a wrong entry is struck off with a reason by the person who made it, within 24 hours.
/// </summary>
public sealed partial class NursingService
{
    public static readonly string[] IoIn = { "ORAL", "IV", "RT_FEED", "BLOOD", "OTHER_IN" };
    public static readonly string[] IoOut = { "URINE", "DRAIN", "VOMIT", "STOOL", "RT_ASPIRATE", "OTHER_OUT" };
    public static readonly string[] AdminStatuses = { "GIVEN", "HELD", "REFUSED", "MISSED", "NOT_AVAILABLE" };
    /// <summary>Clock times of the doses of each frequency, unless the doctor sets others.</summary>
    public static readonly Dictionary<string, string[]> DefaultTimes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["OD"] = new[] { "08:00" }, ["BD"] = new[] { "08:00", "20:00" }, ["TDS"] = new[] { "08:00", "14:00", "20:00" },
        ["QID"] = new[] { "06:00", "12:00", "18:00", "22:00" }, ["HS"] = new[] { "21:00" },
        ["Q4H"] = new[] { "02:00", "06:00", "10:00", "14:00", "18:00", "22:00" }, ["Q6H"] = new[] { "00:00", "06:00", "12:00", "18:00" },
        ["Q8H"] = new[] { "06:00", "14:00", "22:00" }, ["ALT"] = new[] { "08:00" }, ["WEEKLY"] = new[] { "08:00" },
        ["SOS"] = Array.Empty<string>(), ["STAT"] = Array.Empty<string>(),
    };
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly Db _db;
    private readonly int _off;
    private readonly Hmis.Api.Emr.EmrService _emr;
    private readonly NursingFormService _forms;
    private readonly Hmis.Api.Billing.IpBillingService _ipbill;
    public NursingService(Db db, IConfiguration cfg, Hmis.Api.Emr.EmrService emr, NursingFormService forms, Hmis.Api.Billing.IpBillingService ipbill)
    { _db = db; _off = cfg.GetValue("Hospital:UtcOffsetMinutes", 330); _emr = emr; _forms = forms; _ipbill = ipbill; }

    /// <summary>For the e-forms: the admission is open and in one of this nurse's stations.</summary>
    public Task CheckChartAsync(SqlConnection c, NurUser me, long admissionId, IDbTransaction tx) => ForChartAsync(c, me, admissionId, tx);

    private DateTime LocalNow => DateTime.UtcNow.AddMinutes(_off);
    private static ValidationFailed Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = new[] { message } });
    private static string? Clean(string? v, int max) { var t = (v ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static DateTime Utc(DateTime d) => d.Kind == DateTimeKind.Utc ? d : d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : DateTime.SpecifyKind(d, DateTimeKind.Utc);
    private static Task Audit(SqlConnection c, IDbTransaction? tx, string entity, string key, string action, object? newV, string by, string? reason = null) =>
        c.ExecuteAsync("INSERT audit.ChangeLog (EntityName, EntityKey, Action, Reason, NewValues, ChangedBy) VALUES (@entity, @key, @action, @reason, @n, @by)",
            new { entity, key, action, reason, by, n = newV is null ? null : JsonSerializer.Serialize(newV, Json) }, tx);

    /// <summary>A time entered for a chart entry: now when empty; not in the future and not older than 3 days.</summary>
    private static DateTime ChartTime(DateTime? at, string field)
    {
        var now = DateTime.UtcNow;
        if (at is null) return now;
        var t = Utc(at.Value);
        if (t > now.AddMinutes(5)) throw Invalid(field, "The time cannot be in the future");
        if (t < now.AddDays(-3)) throw Invalid(field, "Entries older than 3 days cannot be added");
        return t;
    }

    // ================================================================ who may chart where

    private const string MyStationsSql = @"
        SELECT nsu.NursingStationId FROM ipd.NursingStationUser nsu JOIN sec.AppUser u ON u.UserId = nsu.UserId WHERE u.Username = @u";
    private const string AllStationsSql = @"
        SELECT COUNT(*) FROM ipd.UserNursingAccess x JOIN sec.AppUser u ON u.UserId = x.UserId WHERE u.Username = @u AND x.AllStations = 1";

    /// <summary>The nursing stations this user charts in; null = every one (administrator, or "all nursing stations").</summary>
    private async Task<HashSet<int>?> ChartStationsAsync(SqlConnection c, NurUser me, IDbTransaction? tx = null)
    {
        if (me.IsAdmin || await c.ExecuteScalarAsync<int>(AllStationsSql, new { u = me.Username }, tx) > 0) return null;
        return (await c.QueryAsync<int>(MyStationsSql, new { u = me.Username }, tx)).ToHashSet();
    }

    public sealed class CodeName { public string Code { get; set; } = ""; public string Name { get; set; } = ""; public decimal? PerDay { get; set; } }
    private sealed class NameRow { public string Name { get; set; } = ""; public string? Generic { get; set; } }
    private sealed class OrdRow { public long AdmissionId { get; set; } public string Status { get; set; } = ""; public bool IsPrn { get; set; } public string Dose { get; set; } = ""; }
    private sealed class StrikeRow { public long AdmissionId { get; set; } public string By { get; set; } = ""; public DateTime When { get; set; } public DateTime? StruckAt { get; set; } }
    private sealed class AdmRow { public long Id { get; set; } public long PatientId { get; set; } public string Status { get; set; } = ""; public int? NursingStationId { get; set; } public string? Allergies { get; set; } public string? StationName { get; set; } }

    private static Task<AdmRow?> AdmissionAsync(SqlConnection c, int facilityId, long id, IDbTransaction? tx = null) =>
        c.QuerySingleOrDefaultAsync<AdmRow>(@"SELECT a.AdmissionId AS Id, a.PatientId, a.Status, w.NursingStationId, pc.Allergies, ns.Name AS StationName
              FROM ipd.Admission a
              LEFT JOIN emr.PatientClinical pc ON pc.PatientId = a.PatientId
              OUTER APPLY (SELECT TOP 1 x.BedId FROM ipd.AdmissionBed x WHERE x.AdmissionId = a.AdmissionId ORDER BY CASE WHEN x.ToAt IS NULL THEN 0 ELSE 1 END, x.FromAt DESC) b
              LEFT JOIN ipd.Bed bd ON bd.BedId = b.BedId
              LEFT JOIN ipd.Room r ON r.RoomId = bd.RoomId
              LEFT JOIN ipd.Ward w ON w.WardId = r.WardId
              LEFT JOIN ipd.NursingStation ns ON ns.NursingStationId = w.NursingStationId
             WHERE a.AdmissionId = @id AND a.FacilityId = @facilityId", new { id, facilityId }, tx);

    private async Task<bool> MayChartAsync(SqlConnection c, NurUser me, AdmRow a, IDbTransaction? tx = null)
    {
        if (me.IsAdmin) return true;
        if (!me.CanChart) return false;
        var mine = await ChartStationsAsync(c, me, tx);
        return mine is null || (a.NursingStationId is { } s && mine.Contains(s));
    }

    /// <summary>The admission, checked: admitted now, and (for nursing entries) in one of this nurse's stations.</summary>
    private async Task<AdmRow> ForChartAsync(SqlConnection c, NurUser me, long admissionId, IDbTransaction? tx = null)
    {
        var a = await AdmissionAsync(c, me.FacilityId, admissionId, tx) ?? throw new NotFound("Admission not found");
        if (a.Status != "ADMITTED") throw new OpdConflict("This patient is not admitted any more, so the chart is closed.");
        if (!await MayChartAsync(c, me, a, tx))
            throw new Forbidden(me.CanChart
                ? $"This patient is in {(a.StationName ?? "a ward without a nursing station")}, which is not one of your nursing stations."
                : "Only nurses chart (permission nur.chart).");
        return a;
    }

    private async Task<AdmRow> ForOrderAsync(SqlConnection c, NurUser me, long admissionId, IDbTransaction? tx = null)
    {
        if (!me.CanOrder && !me.IsAdmin) throw new Forbidden("Only doctors order for in-patients (permission emr.write).");
        var a = await AdmissionAsync(c, me.FacilityId, admissionId, tx) ?? throw new NotFound("Admission not found");
        if (a.Status != "ADMITTED") throw new OpdConflict("This patient is not admitted any more.");
        return a;
    }

    // ================================================================ set-up

    public async Task<object> SetupAsync(NurUser me)
    {
        await using var c = await _db.OpenAsync();
        var frequencies = await c.QueryAsync<CodeName>("SELECT Code, Name, PerDay FROM emr.Frequency WHERE IsActive = 1 ORDER BY SortOrder");
        var routes = await c.QueryAsync<CodeName>("SELECT Code, Name, NULL AS PerDay FROM core.LookupValue WHERE TypeCode = 'MED_ROUTE' AND IsActive = 1 ORDER BY SortOrder");
        var doctor = await _emr.MeAsync(me.Username);
        var stations = await ChartStationsAsync(c, me);
        return new
        {
            frequencies, routes, defaultTimes = DefaultTimes, ioIn = IoIn, ioOut = IoOut, adminStatuses = AdminStatuses,
            me = new { me.CanChart, me.CanOrder, me.IsAdmin, allStations = stations is null, stations = stations?.ToArray(), doctor },
        };
    }

    // ================================================================ stations and the board

    public async Task<IEnumerable<NurStationDto>> StationsAsync(NurUser me)
    {
        await using var c = await _db.OpenAsync();
        var mine = (await c.QueryAsync<int>(MyStationsSql, new { u = me.Username })).ToHashSet();
        var all = me.IsAdmin || !me.CanChart || await c.ExecuteScalarAsync<int>(AllStationsSql, new { u = me.Username }) > 0;
        var rows = (await c.QueryAsync<NurStationDto>(@"
            SELECT ns.NursingStationId AS Id, ns.Code, ns.Name, ns.Phone,
                   (SELECT COUNT(*) FROM ipd.AdmissionBed ab JOIN ipd.Admission a ON a.AdmissionId = ab.AdmissionId AND a.Status = 'ADMITTED'
                      JOIN ipd.Bed bd ON bd.BedId = ab.BedId JOIN ipd.Room r ON r.RoomId = bd.RoomId JOIN ipd.Ward w ON w.WardId = r.WardId
                     WHERE ab.ToAt IS NULL AND w.NursingStationId = ns.NursingStationId) AS Patients
              FROM ipd.NursingStation ns WHERE ns.FacilityId = @f AND ns.IsActive = 1 ORDER BY ns.Name", new { f = me.FacilityId })).ToList();
        foreach (var r in rows) r.Mine = mine.Contains(r.Id);
        return (all ? rows : rows.Where(r => r.Mine)).OrderBy(r => r.Mine ? 0 : 1).ThenBy(r => r.Name);
    }

    private const string TileSql = @"
        SELECT a.AdmissionId, a.IpNo, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS Name, p.GenderCode, p.DateOfBirth, a.AdmittedAt, a.Diagnosis,
               doc.FullName AS DoctorName, dp.Name AS DepartmentName, bd.BedId, bd.Code AS BedCode, w.Name AS WardName, w.NursingStationId, pc.Allergies, a.IsMlc, p.IsVip,
               v.TakenAt AS VitalsAt, CAST(v.News2 AS int) AS News2, ISNULL(v.News2Red, 0) AS News2Red, CAST(v.Pulse AS int) AS Pulse, CAST(v.BpSystolic AS int) AS BpSystolic,
               CAST(v.BpDiastolic AS int) AS BpDiastolic, CAST(v.SpO2 AS int) AS SpO2, v.TempF,
               (SELECT TOP 1 x.Risk FROM nur.Assessment x WHERE x.AdmissionId = a.AdmissionId AND x.Kind = 'MORSE' ORDER BY x.At DESC) AS FallRisk,
               (SELECT TOP 1 x.Risk FROM nur.Assessment x WHERE x.AdmissionId = a.AdmissionId AND x.Kind = 'BRADEN' ORDER BY x.At DESC) AS SkinRisk,
               (SELECT COUNT(*) FROM nur.MedOrder m WHERE m.AdmissionId = a.AdmissionId AND m.Status = 'ACTIVE' AND m.AckAt IS NULL)
                 + (SELECT COUNT(*) FROM nur.[Order] o WHERE o.AdmissionId = a.AdmissionId AND o.Status = 'ORDERED' AND o.AckAt IS NULL) AS NewOrders,
               (SELECT COUNT(*) FROM nur.[Order] o WHERE o.AdmissionId = a.AdmissionId AND o.Status = 'ORDERED') AS PendingTests
          FROM ipd.Admission a
          JOIN pat.Patient p ON p.PatientId = a.PatientId
          LEFT JOIN emr.PatientClinical pc ON pc.PatientId = a.PatientId
          LEFT JOIN opd.Doctor doc ON doc.DoctorId = a.DoctorId
          LEFT JOIN core.Department dp ON dp.DepartmentId = a.DepartmentId
          OUTER APPLY (SELECT TOP 1 x.BedId FROM ipd.AdmissionBed x WHERE x.AdmissionId = a.AdmissionId ORDER BY CASE WHEN x.ToAt IS NULL THEN 0 ELSE 1 END, x.FromAt DESC) b
          LEFT JOIN ipd.Bed bd ON bd.BedId = b.BedId
          LEFT JOIN ipd.Room r ON r.RoomId = bd.RoomId
          LEFT JOIN ipd.Ward w ON w.WardId = r.WardId
          OUTER APPLY (SELECT TOP 1 x.* FROM nur.Vitals x WHERE x.AdmissionId = a.AdmissionId AND x.StruckAt IS NULL ORDER BY x.TakenAt DESC) v
         WHERE a.FacilityId = @f";

    /// <summary>
    /// Patients of a nursing station (stationId), of all the stations this user may see (none given), or the signed-in doctor's own in-patients (mine).
    /// Each with the last vitals and NEWS2, when the next vitals are due, medicines due and overdue, new orders, and fall and pressure-sore risk.
    /// </summary>
    public async Task<IEnumerable<NurPatientTile>> BoardAsync(NurUser me, int? stationId, bool mine)
    {
        await using var c = await _db.OpenAsync();
        var sql = TileSql + " AND a.Status = 'ADMITTED'";
        var p = new DynamicParameters(new { f = me.FacilityId });
        if (mine)
        {
            var doc = await _emr.MeAsync(me.Username) ?? throw Invalid("mine", "Your login is not linked to a doctor.");
            sql += " AND a.DoctorId = @doc"; p.Add("doc", doc.Id);
        }
        else if (stationId is { } s) { sql += " AND w.NursingStationId = @s"; p.Add("s", s); }
        else if (me.CanChart && !me.IsAdmin)
        {
            var mineSt = await ChartStationsAsync(c, me);
            if (mineSt is not null) { sql += " AND w.NursingStationId IN @ids"; p.Add("ids", mineSt.DefaultIfEmpty(-1).ToArray()); }
        }
        var tiles = (await c.QueryAsync<NurPatientTile>(sql + " ORDER BY w.Name, bd.Code", p)).ToList();
        await FillDueAsync(c, tiles, me.FacilityId);
        return tiles;
    }

    private async Task FillDueAsync(SqlConnection c, List<NurPatientTile> tiles, int facilityId)
    {
        if (tiles.Count > 0)
            try
            {
                var st = await _forms.StatusAsync(c, facilityId, tiles.Select(t => new NursingFormService.AdmTime { AdmissionId = t.AdmissionId, AdmittedAt = t.AdmittedAt }).ToList());
                foreach (var t in tiles)
                {
                    var l = st[t.AdmissionId];
                    t.FormsDue = l.Count(x => x.State == "DUE"); t.FormsOverdue = l.Count(x => x.State == "OVERDUE");
                    t.SignPending = l.Sum(x => x.CountersignPending);
                }
            }
            catch (SqlException) { /* change 044 not run yet */ }
        var now = DateTime.UtcNow;
        foreach (var t in tiles)
        {
            t.VitalsDueAt = VitalsDue(t.VitalsAt ?? t.AdmittedAt, t.VitalsAt is null ? (int?)null : t.News2 ?? -1, t.News2Red);
            t.VitalsOverdue = t.VitalsDueAt < now;
        }
        if (tiles.Count == 0) return;
        var ids = tiles.Select(t => t.AdmissionId).ToArray();
        var from = now.AddHours(-24); var to = now.AddHours(24);
        var orders = await LoadSchedAsync(c, ids, from);
        var given = (await c.QueryAsync<(long MedOrderId, DateTime ScheduledAt)>(
            "SELECT x.MedOrderId, x.ScheduledAt FROM nur.MedAdmin x JOIN nur.MedOrder m ON m.MedOrderId = x.MedOrderId WHERE m.AdmissionId IN @ids AND x.ScheduledAt >= @from AND x.StruckAt IS NULL",
            new { ids, from })).Select(x => (x.MedOrderId, Utc(x.ScheduledAt).Ticks)).ToHashSet();
        foreach (var t in tiles)
            foreach (var o in orders.Where(o => o.AdmissionId == t.AdmissionId))
                foreach (var at in DoseTimes(o, from, to, _off))
                {
                    if (given.Contains((o.Id, at.Ticks))) continue;
                    var st = StateOf(at, now, o.IsStat);
                    if (st == "DUE") t.MedsDue++;
                    else if (st == "OVERDUE") t.MedsOverdue++;
                    else if (t.NextDoseAt is null || at < t.NextDoseAt) t.NextDoseAt = at;
                }
    }

    /// <summary>When the next set of vitals is due, from the last NEWS2 (Royal College of Physicians): 0 → 12 h, 1–4 → 4 h, 5–6 or one sign at 3 → 1 h, 7+ → 15 min.
    /// No vitals yet: due at admission. A partial set (no score, -1): 4 h.</summary>
    public static DateTime VitalsDue(DateTime last, int? news2, bool red) => news2 switch
    {
        null => last,
        >= 7 => last.AddMinutes(15),
        >= 5 => last.AddHours(1),
        _ when red => last.AddHours(1),
        0 => last.AddHours(12),
        _ => last.AddHours(4),
    };

    // ================================================================ the patient's chart: header

    public async Task<object> PatientAsync(NurUser me, long admissionId)
    {
        await using var c = await _db.OpenAsync();
        var tiles = (await c.QueryAsync<NurPatientTile>(TileSql + " AND a.AdmissionId = @id", new { f = me.FacilityId, id = admissionId })).ToList();
        if (tiles.Count == 0) throw new NotFound("Admission not found");
        await FillDueAsync(c, tiles, me.FacilityId);
        var a = await AdmissionAsync(c, me.FacilityId, admissionId);
        var mayChart = a!.Status == "ADMITTED" && await MayChartAsync(c, me, a);
        var chronic = await c.ExecuteScalarAsync<string?>("SELECT ChronicConditions FROM emr.PatientClinical WHERE PatientId = @p", new { p = a.PatientId });
        return new { patient = tiles[0], status = a.Status, chronic, stationName = a.StationName, mayChart, mayOrder = (me.CanOrder || me.IsAdmin) && a.Status == "ADMITTED" };
    }

    // ================================================================ vitals and NEWS2

    /// <summary>NEWS2 (Royal College of Physicians, 2017; SpO₂ scale 1). Null unless all six signs are there. Red: one sign scored 3.</summary>
    public static (int? Score, bool Red) News2(int? rr, int? spo2, bool onO2, int? sys, int? pulse, string? avpu, decimal? tempF)
    {
        if (rr is null || spo2 is null || sys is null || pulse is null || avpu is null || tempF is null) return (null, false);
        var c = (double)((tempF.Value - 32m) * 5m / 9m);
        var parts = new[]
        {
            rr <= 8 ? 3 : rr <= 11 ? 1 : rr <= 20 ? 0 : rr <= 24 ? 2 : 3,
            spo2 <= 91 ? 3 : spo2 <= 93 ? 2 : spo2 <= 95 ? 1 : 0,
            onO2 ? 2 : 0,
            sys <= 90 ? 3 : sys <= 100 ? 2 : sys <= 110 ? 1 : sys <= 219 ? 0 : 3,
            pulse <= 40 ? 3 : pulse <= 50 ? 1 : pulse <= 90 ? 0 : pulse <= 110 ? 1 : pulse <= 130 ? 2 : 3,
            avpu == "A" ? 0 : 3,
            c <= 35.0 ? 3 : c <= 36.0 ? 1 : c <= 38.0 ? 0 : c <= 39.0 ? 1 : 2,
        };
        return (parts.Sum(), parts.Any(x => x == 3));
    }

    private const string VitalsSql = @"SELECT VitalsId AS Id, TakenAt, CAST(Pulse AS int) AS Pulse, CAST(BpSystolic AS int) AS BpSystolic, CAST(BpDiastolic AS int) AS BpDiastolic,
        CAST(RespRate AS int) AS RespRate, CAST(SpO2 AS int) AS SpO2, OnOxygen, OxygenLpm, TempF, Consciousness, CAST(PainScore AS int) AS PainScore, CAST(Rbs AS int) AS Rbs, WeightKg,
        CAST(News2 AS int) AS News2, News2Red, Note, By_ AS [By], StruckAt, StruckBy, StruckReason FROM nur.Vitals";

    public async Task<IEnumerable<NurVitalsDto>> VitalsAsync(NurUser me, long admissionId, int hours)
    {
        await using var c = await _db.OpenAsync();
        _ = await AdmissionAsync(c, me.FacilityId, admissionId) ?? throw new NotFound("Admission not found");
        return await c.QueryAsync<NurVitalsDto>(VitalsSql + " WHERE AdmissionId = @admissionId AND TakenAt >= @from ORDER BY TakenAt DESC",
            new { admissionId, from = DateTime.UtcNow.AddHours(-Math.Clamp(hours, 1, 24 * 60)) });
    }

    private static void Range(Dictionary<string, string[]> e, string f, decimal? v, decimal lo, decimal hi, string what)
    {
        if (v is { } x && (x < lo || x > hi)) e[f] = new[] { $"{what}: {lo} to {hi}" };
    }

    public async Task<NurVitalsDto> AddVitalsAsync(NurUser me, NurVitalsInput v)
    {
        var e = new Dictionary<string, string[]>();
        Range(e, "pulse", v.Pulse, 20, 250, "Pulse"); Range(e, "bpSystolic", v.BpSystolic, 40, 300, "Systolic BP"); Range(e, "bpDiastolic", v.BpDiastolic, 20, 200, "Diastolic BP");
        Range(e, "respRate", v.RespRate, 4, 80, "Respiratory rate"); Range(e, "spO2", v.SpO2, 50, 100, "SpO₂"); Range(e, "tempF", v.TempF, 90, 110, "Temperature °F");
        Range(e, "painScore", v.PainScore, 0, 10, "Pain score"); Range(e, "rbs", v.Rbs, 10, 999, "RBS mg/dL"); Range(e, "weightKg", v.WeightKg, 0.3m, 300, "Weight kg");
        Range(e, "oxygenLpm", v.OxygenLpm, 0, 60, "Oxygen L/min");
        if ((v.BpSystolic is null) != (v.BpDiastolic is null)) e["bpDiastolic"] = new[] { "Enter both numbers of the BP" };
        else if (v.BpSystolic <= v.BpDiastolic) e["bpDiastolic"] = new[] { "The lower BP number must be below the upper one" };
        var avpu = Clean(v.Consciousness, 1)?.ToUpperInvariant();
        if (avpu is not null and not ("A" or "C" or "V" or "P" or "U")) e["consciousness"] = new[] { "Choose A, C, V, P or U" };
        if (e.Count > 0) throw new ValidationFailed(e);
        if (v.Pulse is null && v.BpSystolic is null && v.RespRate is null && v.SpO2 is null && v.TempF is null && avpu is null && v.PainScore is null && v.Rbs is null && v.WeightKg is null)
            throw Invalid("pulse", "Enter at least one reading");
        var at = ChartTime(v.TakenAt, "takenAt");
        var onO2 = v.OnOxygen == true;
        var (score, red) = News2(v.RespRate, v.SpO2, onO2, v.BpSystolic, v.Pulse, avpu, v.TempF);
        await using var c = await _db.OpenAsync();
        await ForChartAsync(c, me, v.AdmissionId);
        var id = await c.ExecuteScalarAsync<long>(@"INSERT nur.Vitals (AdmissionId, TakenAt, Pulse, BpSystolic, BpDiastolic, RespRate, SpO2, OnOxygen, OxygenLpm, TempF, Consciousness, PainScore, Rbs, WeightKg, News2, News2Red, Note, By_)
            OUTPUT INSERTED.VitalsId VALUES (@AdmissionId, @at, @Pulse, @BpSystolic, @BpDiastolic, @RespRate, @SpO2, @onO2, @lpm, @TempF, @avpu, @PainScore, @Rbs, @WeightKg, @score, @red, @note, @by)",
            new { v.AdmissionId, at, v.Pulse, v.BpSystolic, v.BpDiastolic, v.RespRate, v.SpO2, onO2, lpm = onO2 ? v.OxygenLpm : null, v.TempF, avpu, v.PainScore, v.Rbs, v.WeightKg, score, red, note = Clean(v.Note, 200), by = me.Username });
        return await c.QuerySingleAsync<NurVitalsDto>(VitalsSql + " WHERE VitalsId = @id", new { id });
    }

    // ================================================================ doctors' medicine orders and the medicine chart

    public sealed class Sched
    {
        public long Id { get; set; }
        public long AdmissionId { get; set; }
        public DateTime StartAt { get; set; }
        public DateOnly StartDate { get; set; }
        public DateTime? EndAt { get; set; }
        public DateTime? StoppedAt { get; set; }
        public bool IsPrn { get; set; }
        public bool IsStat { get; set; }
        public int IntervalDays { get; set; }
        public List<TimeOnly> Times { get; set; } = new();
    }

    /// <summary>Scheduled doses of an order between two UTC times. STAT: one dose at the start. SOS: none (given when needed).</summary>
    public static IEnumerable<DateTime> DoseTimes(Sched o, DateTime fromUtc, DateTime toUtc, int offMinutes)
    {
        if (o.IsPrn) yield break;
        var start = Utc(o.StartAt);
        var end = new[] { o.EndAt, o.StoppedAt }.Where(x => x is not null).Select(x => Utc(x!.Value)).DefaultIfEmpty(DateTime.MaxValue).Min();
        if (o.IsStat) { if (start >= fromUtc && start < toUtc) yield return start; yield break; }
        var interval = Math.Max(1, o.IntervalDays);
        var day = DateOnly.FromDateTime(fromUtc.AddMinutes(offMinutes)).AddDays(-1);
        var last = DateOnly.FromDateTime(toUtc.AddMinutes(offMinutes));
        for (; day <= last; day = day.AddDays(1))
        {
            var n = day.DayNumber - o.StartDate.DayNumber;
            if (n < 0 || n % interval != 0) continue;
            foreach (var t in o.Times.OrderBy(t => t))
            {
                var at = DateTime.SpecifyKind(day.ToDateTime(t).AddMinutes(-offMinutes), DateTimeKind.Utc);
                if (at >= start && at < end && at >= fromUtc && at < toUtc) yield return at;
            }
        }
    }

    /// <summary>A dose not recorded yet: due from an hour before to an hour after its time (STAT: 30 minutes from the order), then overdue.</summary>
    public static string StateOf(DateTime at, DateTime now, bool stat) =>
        now > at.AddMinutes(stat ? 30 : 60) ? "OVERDUE" : now >= at.AddMinutes(-60) ? "DUE" : "UPCOMING";

    private static async Task<List<Sched>> LoadSchedAsync(SqlConnection c, long[] admissionIds, DateTime stoppedAfter, IDbTransaction? tx = null)
    {
        var list = (await c.QueryAsync<Sched>(@"SELECT MedOrderId AS Id, AdmissionId, StartAt, StartDate, EndAt, StoppedAt, IsPrn, IsStat, CAST(IntervalDays AS int) AS IntervalDays
              FROM nur.MedOrder WHERE AdmissionId IN @admissionIds AND (Status = 'ACTIVE' OR StoppedAt >= @stoppedAfter)", new { admissionIds, stoppedAfter }, tx)).ToList();
        if (list.Count == 0) return list;
        var times = await c.QueryAsync<(long MedOrderId, TimeSpan AtTime)>("SELECT MedOrderId, AtTime FROM nur.MedOrderTime WHERE MedOrderId IN @ids", new { ids = list.Select(x => x.Id).ToArray() }, tx);
        var byId = list.ToDictionary(x => x.Id);
        foreach (var t in times) byId[t.MedOrderId].Times.Add(TimeOnly.FromTimeSpan(t.AtTime));
        return list;
    }

    private const string MedOrderSql = @"SELECT m.MedOrderId AS Id, m.AdmissionId, m.DrugId, m.DrugName, m.Generic, m.Dose, m.RouteCode, m.FrequencyCode, f.Name AS FrequencyName,
            CAST(m.IntervalDays AS int) AS IntervalDays, m.IsPrn, m.PrnReason, m.IsStat, m.StartAt, m.StartDate, m.EndAt, m.Instructions, m.AllergyOverride, d.FullName AS DoctorName,
            m.Status, m.OrderedAt, m.OrderedBy, m.AckAt, m.AckBy, m.StoppedAt, m.StoppedBy, m.StopReason,
            ISNULL(STUFF((SELECT ',' + CONVERT(varchar(5), t.AtTime, 108) FROM nur.MedOrderTime t WHERE t.MedOrderId = m.MedOrderId ORDER BY t.AtTime FOR XML PATH('')), 1, 1, ''), '') AS TimesText
          FROM nur.MedOrder m LEFT JOIN emr.Frequency f ON f.Code = m.FrequencyCode LEFT JOIN opd.Doctor d ON d.DoctorId = m.DoctorId";

    public async Task<IEnumerable<NurMedOrderDto>> MedOrdersAsync(NurUser me, long admissionId)
    {
        await using var c = await _db.OpenAsync();
        _ = await AdmissionAsync(c, me.FacilityId, admissionId) ?? throw new NotFound("Admission not found");
        var list = (await c.QueryAsync<NurMedOrderDto>(MedOrderSql + " WHERE m.AdmissionId = @admissionId ORDER BY CASE m.Status WHEN 'ACTIVE' THEN 0 ELSE 1 END, m.OrderedAt DESC", new { admissionId })).ToList();
        foreach (var o in list) o.Times = o.TimesText.Length == 0 ? new() : o.TimesText.Split(',').ToList();
        return list;
    }

    /// <summary>The medicine chart of one local day: each order with its doses of that day and what was done; SOS doses given that day.</summary>
    public async Task<object> MarAsync(NurUser me, long admissionId, DateOnly? date)
    {
        var day = date ?? DateOnly.FromDateTime(LocalNow);
        var from = DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue).AddMinutes(-_off), DateTimeKind.Utc);
        var to = from.AddDays(1);
        await using var c = await _db.OpenAsync();
        _ = await AdmissionAsync(c, me.FacilityId, admissionId) ?? throw new NotFound("Admission not found");
        var orders = (await c.QueryAsync<NurMedOrderDto>(MedOrderSql + @" WHERE m.AdmissionId = @admissionId AND m.StartAt < @to AND (m.Status = 'ACTIVE' OR m.StoppedAt >= @from)
             ORDER BY m.IsStat DESC, m.IsPrn, m.OrderedAt", new { admissionId, from, to })).ToList();
        var sched = (await LoadSchedAsync(c, new[] { admissionId }, from)).ToDictionary(x => x.Id);
        var admins = (await c.QueryAsync<NurAdminRow>(@"SELECT x.MedAdminId AS Id, x.MedOrderId, x.ScheduledAt, x.Status, x.GivenAt, x.Dose, x.Note, x.By_ AS [By], x.StruckAt
              FROM nur.MedAdmin x JOIN nur.MedOrder m ON m.MedOrderId = x.MedOrderId
             WHERE m.AdmissionId = @admissionId AND ((x.ScheduledAt >= @from AND x.ScheduledAt < @to) OR (x.ScheduledAt IS NULL AND x.GivenAt >= @from AND x.GivenAt < @to))
             ORDER BY x.GivenAt", new { admissionId, from, to })).ToList();
        var now = DateTime.UtcNow;
        static NurDoseDto Dose(NurAdminRow a) => new() { At = a.ScheduledAt is { } s ? Utc(s) : null, State = a.Status, AdminId = a.Id, GivenAt = Utc(a.GivenAt), Dose = a.Dose, Note = a.Note, By = a.By };
        foreach (var o in orders)
        {
            o.Times = o.TimesText.Length == 0 ? new() : o.TimesText.Split(',').ToList();
            var mine = admins.Where(a => a.MedOrderId == o.Id).ToList();
            if (sched.TryGetValue(o.Id, out var s))
                foreach (var at in DoseTimes(s, from, to, _off))
                {
                    var live = mine.FirstOrDefault(a => a.ScheduledAt is { } x && Utc(x).Ticks == at.Ticks && a.StruckAt is null);
                    var d = live is null ? new NurDoseDto { At = at, State = StateOf(at, now, o.IsStat) } : Dose(live);
                    var struck = mine.Where(a => a.ScheduledAt is { } x && Utc(x).Ticks == at.Ticks && a.StruckAt is not null).Select(Dose).ToList();
                    if (struck.Count > 0) d.Struck = struck;
                    o.Doses.Add(d);
                }
            o.PrnGiven = mine.Where(a => a.ScheduledAt is null && a.StruckAt is null).Select(Dose).ToList();
        }
        return new { date = day.ToString("yyyy-MM-dd"), orders };
    }

    private static readonly string[] NoAllergy = { "NKDA", "NIL", "NONE", "NO", "NA", "N/A", "NOT KNOWN", "NO KNOWN DRUG ALLERGY", "NO KNOWN ALLERGY" };

    /// <summary>The recorded allergies that match the medicine's name or generic, word by word (4 letters or more).</summary>
    public static string? AllergyMatch(string? allergies, string drug, string? generic)
    {
        var a = (allergies ?? "").Trim();
        if (a.Length == 0 || NoAllergy.Contains(a.ToUpperInvariant())) return null;
        var hay = (drug + " " + generic).ToLowerInvariant();
        var hits = a.Split(new[] { ',', ';', '/', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => x.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(w => w.Length >= 4 && hay.Contains(w.ToLowerInvariant())) ||
                        hay.Split(new[] { ' ', '+', '(', ')', ',' }, StringSplitOptions.RemoveEmptyEntries).Any(w => w.Length >= 4 && x.ToLowerInvariant().Contains(w)))
            .ToList();
        return hits.Count == 0 ? null : string.Join(", ", hits);
    }

    public async Task<NurMedOrderDto> OrderMedicineAsync(NurUser me, NurMedOrderInput r)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var a = await ForOrderAsync(c, me, r.AdmissionId, tx);
        var id = await InsertMedOrderAsync(c, tx, me, a, r, null);
        await tx.CommitAsync();
        var o = await c.QuerySingleAsync<NurMedOrderDto>(MedOrderSql + " WHERE m.MedOrderId = @id", new { id });
        o.Times = o.TimesText.Length == 0 ? new() : o.TimesText.Split(',').ToList();
        return o;
    }

    /// <summary>Checks a medicine order and writes it (with its dose times) in the caller's transaction. Returns its id.</summary>
    private async Task<long> InsertMedOrderAsync(SqlConnection c, SqlTransaction tx, NurUser me, AdmRow a, NurMedOrderInput r, int? itemId)
    {
        var e = new Dictionary<string, string[]>();
        var name = Clean(r.DrugName, 150); var dose = Clean(r.Dose, 40);
        var route = Clean(r.RouteCode, 20)?.ToUpperInvariant(); var freq = Clean(r.FrequencyCode, 20)?.ToUpperInvariant();
        if (name is null && r.DrugId is null) e["drugName"] = new[] { "Choose the medicine" };
        if (dose is null) e["dose"] = new[] { "Enter the dose, e.g. 500 mg or 1 tab" };
        if (route is null) e["routeCode"] = new[] { "Choose the route" };
        if (freq is null) e["frequencyCode"] = new[] { "Choose how often" };
        if (r.Days is { } dd && (dd < 1 || dd > 90)) e["days"] = new[] { "Days: 1 to 90, or empty until stopped" };
        if (e.Count > 0) throw new ValidationFailed(e);
        var stat = freq == "STAT"; var prn = freq == "SOS";
        var times = new List<TimeOnly>();
        if (!stat && !prn)
        {
            var given = (r.Times ?? Array.Empty<string>()).Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).ToList();
            if (given.Count == 0) given = (DefaultTimes.TryGetValue(freq!, out var dt) ? dt : Array.Empty<string>()).ToList();
            foreach (var g in given)
            {
                if (!TimeOnly.TryParseExact(g, new[] { "HH:mm", "H:mm" }, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t))
                    throw Invalid("times", $"'{g}' is not a time like 08:00");
                if (!times.Contains(t)) times.Add(t);
            }
            if (times.Count == 0) throw Invalid("times", "Enter the times of the doses, e.g. 08:00, 20:00");
            if (times.Count > 24) throw Invalid("times", "At most 24 doses a day");
        }
        var start = r.StartAt is { } sa ? Utc(sa) : DateTime.UtcNow;
        if (start < DateTime.UtcNow.AddHours(-24)) throw Invalid("startAt", "The start cannot be more than a day back");
        if (start > DateTime.UtcNow.AddDays(30)) throw Invalid("startAt", "The start is too far ahead");
        if (stat) start = DateTime.UtcNow;

        var drug = r.DrugId is { } did ? await c.QuerySingleOrDefaultAsync<NameRow>("SELECT Name, Generic FROM emr.Drug WHERE DrugId = @did", new { did }, tx) : null;
        if (r.DrugId is not null && drug is null) throw Invalid("drugId", "This medicine is not in the drug list any more");
        name = drug?.Name ?? name!; var generic = drug?.Generic ?? Clean(r.Generic, 250);
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM emr.Frequency WHERE Code = @freq AND IsActive = 1", new { freq }, tx) == 0) throw Invalid("frequencyCode", "Choose how often");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = 'MED_ROUTE' AND Code = @route AND IsActive = 1", new { route }, tx) == 0) throw Invalid("routeCode", "Choose the route");
        var intervalDays = freq == "ALT" ? 2 : freq == "WEEKLY" ? 7 : 1;
        var allergy = AllergyMatch(a.Allergies, name, generic);
        var overrideWhy = Clean(r.AllergyOverride, 200);
        if (allergy is not null && overrideWhy is null)
            throw Invalid("allergyOverride", $"Allergy recorded: {allergy}. Give the reason to order {name} anyway, or choose another medicine.");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM nur.MedOrder WHERE AdmissionId = @aid AND Status = 'ACTIVE' AND IsStat = 0 AND DrugName = @name AND RouteCode = @route",
                new { aid = a.Id, name, route }, tx) > 0 && !stat)
            throw new OpdConflict($"{name} ({route}) is already ordered for this patient. Stop that order first to change it.");
        var doc = await _emr.MeAsync(me.Username);
        var startDate = DateOnly.FromDateTime(start.AddMinutes(_off));
        DateTime? endAt = r.Days is { } days && !stat ? DateTime.SpecifyKind(startDate.AddDays(days).ToDateTime(TimeOnly.MinValue).AddMinutes(-_off), DateTimeKind.Utc) : null;
        var id = await c.ExecuteScalarAsync<long>(@"INSERT nur.MedOrder (FacilityId, AdmissionId, PatientId, DrugId, DrugName, Generic, Dose, RouteCode, FrequencyCode, IntervalDays, IsPrn, PrnReason, IsStat,
                StartAt, StartDate, EndAt, Instructions, AllergyOverride, DoctorId, OrderedBy, ItemId)
            OUTPUT INSERTED.MedOrderId
            VALUES (@f, @aid, @pid, @drugId, @name, @generic, @dose, @route, @freq, @intervalDays, @prn, @prnReason, @stat, @start, @startDate, @endAt, @instr, @ovr, @doc, @by, @itemId)",
            new { f = me.FacilityId, aid = a.Id, pid = a.PatientId, drugId = r.DrugId, name, generic, dose, route, freq, intervalDays, prn, prnReason = prn ? Clean(r.PrnReason, 100) : null, stat,
                  start, startDate, endAt, instr = Clean(r.Instructions, 200), ovr = allergy is null ? null : overrideWhy, doc = doc?.Id, by = me.Username, itemId }, tx);
        foreach (var t in times) await c.ExecuteAsync("INSERT nur.MedOrderTime (MedOrderId, AtTime) VALUES (@id, @t)", new { id, t = t.ToTimeSpan() }, tx);
        await Audit(c, tx, "NurMedOrder", id.ToString(), "C", new { a.Id, name, dose, route, freq, times = times.Select(t => t.ToString("HH:mm")), r.Days, allergyOverride = overrideWhy, itemId }, me.Username, allergy is null ? null : "Allergy override: " + overrideWhy);
        return id;
    }

    // ================================================================ priced grid: medicines and items from the pharmacy (change 054)

    /// <summary>
    /// The ward's medicine grid. A line with dose, route and frequency is also a medicine order on the chart (doctors only);
    /// a line without them only asks the pharmacy for the item (a refill, or a consumable), which a nurse may also do.
    /// Everything is one request to the pharmacy, priced at its rates; how it is paid follows the patient's payer type.
    /// </summary>
    public async Task<object> OrderGridAsync(NurUser me, NurGridOrder r)
    {
        var lines = r.Lines ?? new();
        if (lines.Count == 0) throw Invalid("lines", "Add at least one medicine or item");
        if (lines.Count > 40) throw Invalid("lines", "At most 40 lines in one request");
        var pri = (Clean(r.Priority, 10) ?? "ROUTINE").ToUpperInvariant();
        if (pri is not ("ROUTINE" or "URGENT" or "STAT")) throw Invalid("priority", "Routine, urgent or STAT");
        static bool Has(string? v) => !string.IsNullOrWhiteSpace(v);
        var anyChart = lines.Any(l => Has(l.Dose) || Has(l.RouteCode) || Has(l.FrequencyCode));
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        AdmRow a;
        if (anyChart || me.CanOrder) a = await ForOrderAsync(c, me, r.AdmissionId, tx);
        else a = await ForChartAsync(c, me, r.AdmissionId, tx);
        var pl = new List<Hmis.Api.Billing.PharmLine>();
        var chart = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            var f = $"lines.{i}.";
            if (l.ItemId is not { } itemId) throw Invalid(f + "itemId", $"Row {i + 1}: choose the medicine or item from the list");
            var qty = l.Qty ?? 0;
            if (qty is < 1 or > 999) throw Invalid(f + "qty", $"Row {i + 1}: quantity 1 to 999");
            long? medId = null;
            if (Has(l.Dose) || Has(l.RouteCode) || Has(l.FrequencyCode))
            {
                var it = await c.QuerySingleOrDefaultAsync<(string Name, string? GenericName, int? DrugId)>(
                    "SELECT Name, GenericName, DrugId FROM scm.Item WHERE ItemId = @itemId", new { itemId }, tx);
                if (it.Name is null) throw Invalid(f + "itemId", $"Row {i + 1}: choose the medicine or item from the list");
                try
                {
                    medId = await InsertMedOrderAsync(c, tx, me, a, new NurMedOrderInput
                    {
                        AdmissionId = a.Id, DrugId = it.DrugId, DrugName = it.Name, Generic = it.GenericName, Dose = l.Dose, RouteCode = l.RouteCode, FrequencyCode = l.FrequencyCode,
                        Times = l.Times, StartAt = l.StartAt, Days = l.Days, PrnReason = l.PrnReason, Instructions = l.Instructions, AllergyOverride = l.AllergyOverride
                    }, itemId);
                    chart++;
                }
                catch (ValidationFailed v)
                {
                    throw new ValidationFailed(v.Errors.ToDictionary(x => f + x.Key, x => x.Value.Select(m => $"Row {i + 1}: {m}").ToArray()));
                }
                catch (OpdConflict x) { throw new OpdConflict($"Row {i + 1}: {x.Message} To only ask the pharmacy for more, leave dose, route and how often empty."); }
            }
            pl.Add(new Hmis.Api.Billing.PharmLine(i, itemId, qty, l.DiscountPercent, medId));
        }
        var doc = await _emr.MeAsync(me.Username);
        var res = await _ipbill.CreateIndentAsync(c, tx, a.Id, me.FacilityId, r.StoreId, pri, Clean(r.Remarks, 200), doc?.Id, pl, me.CanDiscount || me.IsAdmin, me.Username);
        await tx.CommitAsync();
        return new { res.IndentId, res.IndentNo, res.PayMode, res.StoreName, res.Lines, res.Total, chartOrders = chart };
    }

    /// <summary>The ward's service grid: investigations and procedures, priced for the patient's bed class and tariff, charged to the account at once.</summary>
    public async Task<object> OrderServicesAsync(NurUser me, NurServiceOrder r)
    {
        var lines = r.Lines ?? new();
        if (lines.Count == 0) throw Invalid("lines", "Add at least one investigation or procedure");
        if (lines.Count > 40) throw Invalid("lines", "At most 40 lines at a time");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var a = await ForOrderAsync(c, me, r.AdmissionId, tx);
        var doc = await _emr.MeAsync(me.Username);
        var ids = new List<long>();
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            var f = $"lines.{i}.";
            var pri = (Clean(l.Priority, 10) ?? "ROUTINE").ToUpperInvariant();
            if (pri is not ("ROUTINE" or "URGENT" or "STAT")) throw Invalid(f + "priority", $"Row {i + 1}: routine, urgent or STAT");
            var qty = l.Qty ?? 1;
            if (qty is < 1 or > 99) throw Invalid(f + "qty", $"Row {i + 1}: quantity 1 to 99");
            var svc = await c.QuerySingleOrDefaultAsync<NameRow>(
                "SELECT Name, GroupCode AS Generic FROM bill.Service WHERE ServiceId = @id AND FacilityId = @f AND IsActive = 1", new { id = l.ServiceId, f = me.FacilityId }, tx)
                ?? throw Invalid(f + "serviceId", $"Row {i + 1}: choose the investigation or procedure from the list");
            if (lines.Take(i).Any(x => x.ServiceId == l.ServiceId)) throw Invalid(f + "serviceId", $"Row {i + 1}: {svc.Name} is already in the list");
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM nur.[Order] WHERE AdmissionId = @aid AND ServiceId = @sid AND Status = 'ORDERED'", new { aid = a.Id, sid = l.ServiceId }, tx) > 0)
                throw new OpdConflict($"Row {i + 1}: {svc.Name} is already ordered and not done yet.");
            var pct = Math.Round(l.DiscountPercent ?? 0, 2);
            await _ipbill.CheckLineDiscount(c, tx, f + "discountPercent", pct, 0, me.CanDiscount || me.IsAdmin, me.Username);
            var id = await c.ExecuteScalarAsync<long>(@"INSERT nur.[Order] (FacilityId, AdmissionId, PatientId, ServiceId, ServiceName, GroupCode, Qty, Priority, Remarks, DoctorId, OrderedBy, DiscountPercent)
                OUTPUT INSERTED.OrderId VALUES (@f, @aid, @pid, @sid, @name, @grp, @qty, @pri, @rem, @doc, @by, @pct)",
                new { f = me.FacilityId, aid = a.Id, pid = a.PatientId, sid = l.ServiceId, name = svc.Name, grp = svc.Generic, qty, pri, rem = Clean(l.Remarks, 200), doc = doc?.Id, by = me.Username, pct }, tx);
            await Audit(c, tx, "NurOrder", id.ToString(), "C", new { a.Id, svc.Name, qty, pri, discountPercent = pct }, me.Username);
            await Hmis.Api.Lab.LabService.CreateOrdersForWard(c, tx, id);   // lab tests reach Sample collection
            await Hmis.Api.Radiology.RadService.CreateForWard(c, tx, id);   // imaging reaches the radiology worklist
            await Hmis.Api.BloodBank.BbService.CreateForWard(c, tx, id, _off);   // blood reaches the blood centre
            ids.Add(id);
        }
        await tx.CommitAsync();
        // put them on the account now, so the balance shows them
        try { await _ipbill.AccountAsync(a.Id, me.FacilityId, me.Username); } catch (OpdConflict) { /* account closed or busy: the hourly run posts them */ }
        return new { ordered = ids.Count };
    }

    /// <summary>
    /// Blood requisition for an in-patient (change 071), by the doctor: each component becomes a ward order (charged to the
    /// account like any order) and a request in the blood centre carrying the requisition details. The patient's sample is
    /// then collected at the bedside and sent.
    /// </summary>
    public async Task<object> OrderBloodAsync(NurUser me, Hmis.Api.BloodBank.BbRequisition r)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var a = await ForOrderAsync(c, me, r.AdmissionId, tx);
        var gender = await c.ExecuteScalarAsync<string?>("SELECT GenderCode FROM pat.Patient WHERE PatientId = @pid", new { pid = a.PatientId }, tx);
        var lines = await Hmis.Api.BloodBank.BbService.CheckRequisition(c, tx, r, me.FacilityId, gender);
        var doc = await _emr.MeAsync(me.Username);
        var pri = (Clean(r.Priority, 10) ?? "ROUTINE").ToUpperInvariant() switch { "EMERGENCY" => "STAT", "URGENT" => "URGENT", _ => "ROUTINE" };
        var ids = new List<long>();
        foreach (var l in lines)
        {
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM nur.[Order] WHERE AdmissionId = @aid AND ServiceId = @sid AND Status = 'ORDERED'", new { aid = a.Id, sid = l.ServiceId }, tx) > 0)
                throw new OpdConflict($"{l.Code} is already requested for this patient and not issued yet. Ask the blood centre, or cancel that request first.");
            var name = await c.ExecuteScalarAsync<string>("SELECT Name FROM bill.Service WHERE ServiceId = @sid", new { sid = l.ServiceId }, tx);
            var id = await c.ExecuteScalarAsync<long>(@"INSERT nur.[Order] (FacilityId, AdmissionId, PatientId, ServiceId, ServiceName, GroupCode, Qty, Priority, Remarks, DoctorId, OrderedBy, DiscountPercent)
                OUTPUT INSERTED.OrderId VALUES (@f, @aid, @pid, @sid, @name, 'BLOOD', @qty, @pri, @rem, @doc, @by, 0)",
                new { f = me.FacilityId, aid = a.Id, pid = a.PatientId, sid = l.ServiceId, name, qty = l.Units, pri, rem = Clean(r.Diagnosis, 200), doc = doc?.Id, by = me.Username }, tx);
            await Audit(c, tx, "NurOrder", id.ToString(), "C", new { a.Id, name, qty = l.Units, pri, blood = true }, me.Username);
            await Hmis.Api.BloodBank.BbService.CreateForWard(c, tx, id, _off);
            ids.Add(id);
        }
        var no = await Hmis.Api.BloodBank.BbService.ApplyRequisition(c, tx, me.FacilityId, ids, r, me.Username, _off);
        await tx.CommitAsync();
        try { await _ipbill.AccountAsync(a.Id, me.FacilityId, me.Username); } catch (OpdConflict) { /* the hourly run posts them */ }
        return new { requisitionNo = no, components = lines.Count };
    }

    public async Task<object> StopMedicineAsync(NurUser me, long id, string? reason)
    {
        var why = Clean(reason, 200) ?? throw Invalid("text", "Give the reason for stopping");
        await using var c = await _db.OpenAsync();
        var aid = await c.ExecuteScalarAsync<long?>("SELECT AdmissionId FROM nur.MedOrder WHERE MedOrderId = @id AND FacilityId = @f", new { id, f = me.FacilityId }) ?? throw new NotFound("Order not found");
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await ForOrderAsync(c, me, aid, tx);
        var n = await c.ExecuteAsync("UPDATE nur.MedOrder SET Status = 'STOPPED', StoppedAt = sysutcdatetime(), StoppedBy = @by, StopReason = @why WHERE MedOrderId = @id AND Status = 'ACTIVE'",
            new { id, by = me.Username, why }, tx);
        if (n == 0) throw new OpdConflict("This order is already stopped.");
        await Audit(c, tx, "NurMedOrder", id.ToString(), "U", new { status = "STOPPED" }, me.Username, why);
        await tx.CommitAsync();
        return new { ok = true };
    }

    /// <summary>Record a dose: given, held, refused, missed or not available (the last four with a reason). An SOS dose has no scheduled time.</summary>
    public async Task<object> RecordDoseAsync(NurUser me, NurMarInput r)
    {
        var status = Clean(r.Status, 15)?.ToUpperInvariant();
        if (status is null || !AdminStatuses.Contains(status)) throw Invalid("status", "Choose given, held, refused, missed or not available");
        var note = Clean(r.Note, 300);
        if (status != "GIVEN" && note is null) throw Invalid("note", "Give the reason");
        var givenAt = ChartTime(r.GivenAt, "givenAt");
        await using var c = await _db.OpenAsync();
        var o = await c.QuerySingleOrDefaultAsync<OrdRow>(
            "SELECT AdmissionId, Status, IsPrn, Dose FROM nur.MedOrder WHERE MedOrderId = @id AND FacilityId = @f", new { id = r.MedOrderId, f = me.FacilityId })
            ?? throw new NotFound("Order not found");
        await ForChartAsync(c, me, o.AdmissionId);
        DateTime? sched = r.ScheduledAt is { } s ? Utc(s) : null;
        if (sched is null)
        {
            if (!o.IsPrn) throw Invalid("scheduledAt", "Choose the dose");
            if (status != "GIVEN") throw Invalid("status", "An SOS dose is recorded only when given");
            if (o.Status != "ACTIVE") throw new OpdConflict("This order is stopped.");
        }
        else
        {
            var all = await LoadSchedAsync(c, new[] { o.AdmissionId }, DateTime.UtcNow.AddDays(-4));
            var so = all.FirstOrDefault(x => x.Id == r.MedOrderId) ?? throw new OpdConflict("This order is stopped.");
            if (!DoseTimes(so, sched.Value.AddMinutes(-1), sched.Value.AddMinutes(1), _off).Any(x => x.Ticks == sched.Value.Ticks))
                throw Invalid("scheduledAt", "There is no dose of this medicine at that time");
            if (status == "GIVEN" && sched > DateTime.UtcNow.AddMinutes(60)) throw Invalid("scheduledAt", "This dose is not due yet: it can be given from an hour before its time");
            if (status == "MISSED" && sched > DateTime.UtcNow) throw Invalid("status", "A dose can be marked missed only after its time");
        }
        try
        {
            var id = await c.ExecuteScalarAsync<long>(@"INSERT nur.MedAdmin (MedOrderId, ScheduledAt, Status, GivenAt, Dose, Note, By_) OUTPUT INSERTED.MedAdminId
                VALUES (@MedOrderId, @sched, @status, @givenAt, @dose, @note, @by)",
                new { r.MedOrderId, sched, status, givenAt, dose = Clean(r.Dose, 40) ?? o.Dose, note, by = me.Username });
            return new { id };
        }
        catch (SqlException x) when (x.Number is 2601 or 2627) { throw new OpdConflict("This dose is already recorded. Refresh the chart."); }
    }

    // ================================================================ investigations and procedures

    private const string OrderSql = @"SELECT o.OrderId AS Id, o.AdmissionId, o.ServiceId, o.ServiceName, o.GroupCode, g.Name AS GroupName, CAST(o.Qty AS int) AS Qty, o.Priority, o.Remarks,
            d.FullName AS DoctorName, o.Status, o.OrderedAt, o.OrderedBy, o.AckAt, o.AckBy, o.DoneAt, o.DoneBy, o.DoneNote, o.CancelledAt, o.CancelledBy, o.CancelReason
          FROM nur.[Order] o LEFT JOIN core.LookupValue g ON g.TypeCode = 'SERVICE_GROUP' AND g.Code = o.GroupCode LEFT JOIN opd.Doctor d ON d.DoctorId = o.DoctorId";

    public async Task<IEnumerable<NurOrderDto>> OrdersAsync(NurUser me, long admissionId)
    {
        await using var c = await _db.OpenAsync();
        _ = await AdmissionAsync(c, me.FacilityId, admissionId) ?? throw new NotFound("Admission not found");
        return await c.QueryAsync<NurOrderDto>(OrderSql + " WHERE o.AdmissionId = @admissionId ORDER BY CASE o.Status WHEN 'ORDERED' THEN 0 ELSE 1 END, o.OrderedAt DESC", new { admissionId });
    }

    public async Task<NurOrderDto> OrderTestAsync(NurUser me, NurOrderInput r)
    {
        var pri = (Clean(r.Priority, 10) ?? "ROUTINE").ToUpperInvariant();
        if (pri is not ("ROUTINE" or "URGENT" or "STAT")) throw Invalid("priority", "Routine, urgent or STAT");
        var qty = r.Qty ?? 1;
        if (qty is < 1 or > 99) throw Invalid("qty", "Quantity: 1 to 99");
        await using var c = await _db.OpenAsync();
        var svc = await c.QuerySingleOrDefaultAsync<NameRow>(
            "SELECT Name, GroupCode AS Generic FROM bill.Service WHERE ServiceId = @id AND FacilityId = @f AND IsActive = 1", new { id = r.ServiceId, f = me.FacilityId })
            ?? throw Invalid("serviceId", "Choose the investigation or procedure");
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var a = await ForOrderAsync(c, me, r.AdmissionId, tx);
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM nur.[Order] WHERE AdmissionId = @aid AND ServiceId = @sid AND Status = 'ORDERED'", new { aid = a.Id, sid = r.ServiceId }, tx) > 0)
            throw new OpdConflict($"{svc.Name} is already ordered and not done yet.");
        var doc = await _emr.MeAsync(me.Username);
        var id = await c.ExecuteScalarAsync<long>(@"INSERT nur.[Order] (FacilityId, AdmissionId, PatientId, ServiceId, ServiceName, GroupCode, Qty, Priority, Remarks, DoctorId, OrderedBy)
            OUTPUT INSERTED.OrderId VALUES (@f, @aid, @pid, @sid, @name, @grp, @qty, @pri, @rem, @doc, @by)",
            new { f = me.FacilityId, aid = a.Id, pid = a.PatientId, sid = r.ServiceId, name = svc.Name, grp = svc.Generic, qty, pri, rem = Clean(r.Remarks, 200), doc = doc?.Id, by = me.Username }, tx);
        await Audit(c, tx, "NurOrder", id.ToString(), "C", new { a.Id, svc.Name, qty, pri }, me.Username);
        await Hmis.Api.Lab.LabService.CreateOrdersForWard(c, tx, id);   // lab tests reach Sample collection
        await Hmis.Api.Radiology.RadService.CreateForWard(c, tx, id);
        await Hmis.Api.BloodBank.BbService.CreateForWard(c, tx, id, _off);
        await tx.CommitAsync();
        return await c.QuerySingleAsync<NurOrderDto>(OrderSql + " WHERE o.OrderId = @id", new { id });
    }

    public async Task<object> TestDoneAsync(NurUser me, long id, string? note)
    {
        await using var c = await _db.OpenAsync();
        var aid = await c.ExecuteScalarAsync<long?>("SELECT AdmissionId FROM nur.[Order] WHERE OrderId = @id AND FacilityId = @f", new { id, f = me.FacilityId }) ?? throw new NotFound("Order not found");
        await ForChartAsync(c, me, aid);
        var n = await c.ExecuteAsync(@"UPDATE nur.[Order] SET Status = 'DONE', DoneAt = sysutcdatetime(), DoneBy = @by, DoneNote = @note, AckAt = ISNULL(AckAt, sysutcdatetime()), AckBy = ISNULL(AckBy, @by)
             WHERE OrderId = @id AND Status = 'ORDERED'", new { id, by = me.Username, note = Clean(note, 200) });
        if (n == 0) throw new OpdConflict("This order is already done or cancelled.");
        return new { ok = true };
    }

    public async Task<object> CancelTestAsync(NurUser me, long id, string? reason)
    {
        var why = Clean(reason, 200) ?? throw Invalid("text", "Give the reason for cancelling");
        await using var c = await _db.OpenAsync();
        var aid = await c.ExecuteScalarAsync<long?>("SELECT AdmissionId FROM nur.[Order] WHERE OrderId = @id AND FacilityId = @f", new { id, f = me.FacilityId }) ?? throw new NotFound("Order not found");
        await ForOrderAsync(c, me, aid);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var n = await c.ExecuteAsync("UPDATE nur.[Order] SET Status = 'CANCELLED', CancelledAt = sysutcdatetime(), CancelledBy = @by, CancelReason = @why WHERE OrderId = @id AND Status = 'ORDERED'",
            new { id, by = me.Username, why }, tx);
        if (n == 0) throw new OpdConflict("This order is already done or cancelled.");
        await Hmis.Api.Lab.LabService.CancelOrdersForWard(c, tx, id, me.Username, why);
        await Hmis.Api.Radiology.RadService.CancelForWard(c, tx, id, me.Username, why);
        await Hmis.Api.BloodBank.BbService.CancelForWard(c, tx, id, me.Username, why);
        await Audit(c, tx, "NurOrder", id.ToString(), "U", new { status = "CANCELLED" }, me.Username, why);
        await tx.CommitAsync();
        return new { ok = true };
    }

    /// <summary>The nurse has read the new orders of the patient (medicines and investigations).</summary>
    public async Task<object> AcknowledgeAsync(NurUser me, long admissionId)
    {
        await using var c = await _db.OpenAsync();
        await ForChartAsync(c, me, admissionId);
        var n = await c.ExecuteAsync("UPDATE nur.MedOrder SET AckAt = sysutcdatetime(), AckBy = @by WHERE AdmissionId = @admissionId AND AckAt IS NULL AND Status = 'ACTIVE'", new { admissionId, by = me.Username });
        n += await c.ExecuteAsync("UPDATE nur.[Order] SET AckAt = sysutcdatetime(), AckBy = @by WHERE AdmissionId = @admissionId AND AckAt IS NULL AND Status = 'ORDERED'", new { admissionId, by = me.Username });
        return new { acknowledged = n };
    }

    // ================================================================ intake and output

    /// <summary>The intake and output of one nursing day (08:00 to 08:00 next morning), by shift: morning 08–14, evening 14–20, night 20–08.</summary>
    public async Task<object> IoAsync(NurUser me, long admissionId, DateOnly? date)
    {
        var local = LocalNow;
        var day = date ?? DateOnly.FromDateTime(local.Hour < 8 ? local.AddDays(-1) : local);
        var from = DateTime.SpecifyKind(day.ToDateTime(new TimeOnly(8, 0)).AddMinutes(-_off), DateTimeKind.Utc);
        var to = from.AddDays(1);
        await using var c = await _db.OpenAsync();
        _ = await AdmissionAsync(c, me.FacilityId, admissionId) ?? throw new NotFound("Admission not found");
        var rows = (await c.QueryAsync<NurIoDto>(@"SELECT IoId AS Id, At, RTRIM(Direction) AS Direction, Category, VolumeMl, Note, By_ AS [By], StruckAt, StruckBy, StruckReason
              FROM nur.IntakeOutput WHERE AdmissionId = @admissionId AND At >= @from AND At < @to ORDER BY At", new { admissionId, from, to })).ToList();
        var live = rows.Where(r => r.StruckAt is null).ToList();
        string Shift(DateTime at) { var h = Utc(at).AddMinutes(_off).Hour; return h is >= 8 and < 14 ? "MORNING" : h is >= 14 and < 20 ? "EVENING" : "NIGHT"; }
        var shifts = new[] { "MORNING", "EVENING", "NIGHT" }.Select(s => new
        {
            shift = s,
            intake = live.Where(r => r.Direction == "IN" && Shift(r.At) == s).Sum(r => r.VolumeMl),
            output = live.Where(r => r.Direction == "OUT" && Shift(r.At) == s).Sum(r => r.VolumeMl),
        }).ToList();
        var byCategory = live.GroupBy(r => r.Category).Select(g => new { category = g.Key, direction = g.First().Direction, ml = g.Sum(r => r.VolumeMl) }).ToList();
        int tin = live.Where(r => r.Direction == "IN").Sum(r => r.VolumeMl), tout = live.Where(r => r.Direction == "OUT").Sum(r => r.VolumeMl);
        return new { date = day.ToString("yyyy-MM-dd"), from, to, rows, shifts, byCategory, intake = tin, output = tout, balance = tin - tout };
    }

    public async Task<NurIoDto> AddIoAsync(NurUser me, NurIoInput r)
    {
        var cat = Clean(r.Category, 15)?.ToUpperInvariant();
        var dir = cat is not null && IoIn.Contains(cat) ? "IN" : cat is not null && IoOut.Contains(cat) ? "OUT" : throw Invalid("category", "Choose what was taken in or put out");
        if (r.VolumeMl is not { } ml || ml < 1 || ml > 10000) throw Invalid("volumeMl", "Volume: 1 to 10000 ml");
        var at = ChartTime(r.At, "at");
        await using var c = await _db.OpenAsync();
        await ForChartAsync(c, me, r.AdmissionId);
        var id = await c.ExecuteScalarAsync<long>(@"INSERT nur.IntakeOutput (AdmissionId, At, Direction, Category, VolumeMl, Note, By_) OUTPUT INSERTED.IoId
            VALUES (@aid, @at, @dir, @cat, @ml, @note, @by)", new { aid = r.AdmissionId, at, dir, cat, ml, note = Clean(r.Note, 200), by = me.Username });
        return await c.QuerySingleAsync<NurIoDto>(@"SELECT IoId AS Id, At, RTRIM(Direction) AS Direction, Category, VolumeMl, Note, By_ AS [By], StruckAt, StruckBy, StruckReason
              FROM nur.IntakeOutput WHERE IoId = @id", new { id });
    }

    // ================================================================ assessments

    private static readonly Dictionary<string, int[]> MorseItems = new()
    {
        ["history"] = new[] { 0, 25 }, ["secondary"] = new[] { 0, 15 }, ["aid"] = new[] { 0, 15, 30 }, ["iv"] = new[] { 0, 20 }, ["gait"] = new[] { 0, 10, 20 }, ["mental"] = new[] { 0, 15 },
    };
    private static readonly Dictionary<string, int[]> BradenItems = new()
    {
        ["sensory"] = new[] { 1, 2, 3, 4 }, ["moisture"] = new[] { 1, 2, 3, 4 }, ["activity"] = new[] { 1, 2, 3, 4 }, ["mobility"] = new[] { 1, 2, 3, 4 },
        ["nutrition"] = new[] { 1, 2, 3, 4 }, ["friction"] = new[] { 1, 2, 3 },
    };

    /// <summary>Score and risk: Morse fall scale (0–24 low, 25–44 moderate, 45+ high); Braden scale (19+ none, 15–18 low, 13–14 moderate, 10–12 high, 9 or less very high).</summary>
    public static (int Score, string Risk) Score(string kind, IDictionary<string, int> items)
    {
        var def = kind == "MORSE" ? MorseItems : BradenItems;
        foreach (var (k, allowed) in def)
            if (!items.TryGetValue(k, out var v) || !allowed.Contains(v)) throw Invalid(k, "Answer every question");
        var s = def.Keys.Sum(k => items[k]);
        var risk = kind == "MORSE" ? (s >= 45 ? "HIGH" : s >= 25 ? "MODERATE" : "LOW")
            : (s <= 9 ? "VERY_HIGH" : s <= 12 ? "HIGH" : s <= 14 ? "MODERATE" : s <= 18 ? "LOW" : "NONE");
        return (s, risk);
    }

    public async Task<IEnumerable<NurAssessmentDto>> AssessmentsAsync(NurUser me, long admissionId)
    {
        await using var c = await _db.OpenAsync();
        _ = await AdmissionAsync(c, me.FacilityId, admissionId) ?? throw new NotFound("Admission not found");
        return await c.QueryAsync<NurAssessmentDto>("SELECT AssessmentId AS Id, Kind, Data, CAST(Score AS int) AS Score, Risk, At, By_ AS [By] FROM nur.Assessment WHERE AdmissionId = @admissionId ORDER BY At DESC", new { admissionId });
    }

    public async Task<NurAssessmentDto> AddAssessmentAsync(NurUser me, NurAssessmentInput r)
    {
        var kind = Clean(r.Kind, 10)?.ToUpperInvariant();
        if (kind is not ("MORSE" or "BRADEN")) throw Invalid("kind", "Choose the assessment");
        var items = (r.Items ?? new()).ToDictionary(x => x.Key.ToLowerInvariant(), x => x.Value);
        var def = kind == "MORSE" ? MorseItems : BradenItems;
        var (score, risk) = Score(kind, items);
        var data = JsonSerializer.Serialize(def.Keys.ToDictionary(k => k, k => items[k]));
        await using var c = await _db.OpenAsync();
        await ForChartAsync(c, me, r.AdmissionId);
        var id = await c.ExecuteScalarAsync<long>("INSERT nur.Assessment (AdmissionId, Kind, Data, Score, Risk, By_) OUTPUT INSERTED.AssessmentId VALUES (@aid, @kind, @data, @score, @risk, @by)",
            new { aid = r.AdmissionId, kind, data, score, risk, by = me.Username });
        return await c.QuerySingleAsync<NurAssessmentDto>("SELECT AssessmentId AS Id, Kind, Data, CAST(Score AS int) AS Score, Risk, At, By_ AS [By] FROM nur.Assessment WHERE AssessmentId = @id", new { id });
    }

    // ================================================================ notes and handover

    private const string NoteSql = "SELECT NoteId AS Id, Kind, Text, Data, At, By_ AS [By], StruckAt, StruckBy, StruckReason FROM nur.Note";

    public async Task<IEnumerable<NurNoteDto>> NotesAsync(NurUser me, long admissionId, string? kind)
    {
        await using var c = await _db.OpenAsync();
        _ = await AdmissionAsync(c, me.FacilityId, admissionId) ?? throw new NotFound("Admission not found");
        return await c.QueryAsync<NurNoteDto>(NoteSql + " WHERE AdmissionId = @admissionId AND (@kind IS NULL OR Kind = @kind) ORDER BY At DESC",
            new { admissionId, kind = Clean(kind, 10)?.ToUpperInvariant() });
    }

    public async Task<NurNoteDto> AddNoteAsync(NurUser me, NurNoteInput r)
    {
        var kind = (Clean(r.Kind, 10) ?? "NURSING").ToUpperInvariant();
        if (kind is not ("NURSING" or "HANDOVER" or "PROGRESS")) throw Invalid("kind", "Nursing note, handover or progress note");
        string text; string? data = null;
        if (kind == "HANDOVER")
        {
            var s = Clean(r.Situation, 1000); var b = Clean(r.Background, 1000); var a = Clean(r.Assessment, 1000); var rec = Clean(r.Recommendation, 1000);
            if (s is null && a is null && rec is null) throw Invalid("situation", "Write the situation, your assessment and what the next shift should do");
            data = JsonSerializer.Serialize(new { situation = s, background = b, assessment = a, recommendation = rec }, Json);
            text = string.Join("\n", new[] { ("S", s), ("B", b), ("A", a), ("R", rec) }.Where(x => x.Item2 is not null).Select(x => $"{x.Item1}: {x.Item2}"));
        }
        else text = Clean(r.Text, 4000) ?? throw Invalid("text", "Write the note");
        await using var c = await _db.OpenAsync();
        if (kind == "PROGRESS") await ForOrderAsync(c, me, r.AdmissionId);
        else await ForChartAsync(c, me, r.AdmissionId);
        var id = await c.ExecuteScalarAsync<long>("INSERT nur.Note (AdmissionId, Kind, Text, Data, By_) OUTPUT INSERTED.NoteId VALUES (@aid, @kind, @text, @data, @by)",
            new { aid = r.AdmissionId, kind, text = text.Length > 4000 ? text[..4000] : text, data, by = me.Username });
        return await c.QuerySingleAsync<NurNoteDto>(NoteSql + " WHERE NoteId = @id", new { id });
    }

    // ================================================================ striking off a wrong entry

    private static readonly Dictionary<string, (string Table, string Key, string When)> Strikable = new()
    {
        ["vitals"] = ("nur.Vitals", "VitalsId", "RecordedAt"),
        ["io"] = ("nur.IntakeOutput", "IoId", "RecordedAt"),
        ["mar"] = ("nur.MedAdmin", "MedAdminId", "RecordedAt"),
        ["note"] = ("nur.Note", "NoteId", "At"),
        ["form"] = ("nur.FormEntry", "EntryId", "At"),
    };

    public async Task<object> StrikeAsync(NurUser me, string kind, long id, string? reason)
    {
        if (!Strikable.TryGetValue((kind ?? "").ToLowerInvariant(), out var t)) throw Invalid("kind", "Unknown entry");
        var why = Clean(reason, 200) ?? throw Invalid("text", "Give the reason, e.g. entered for the wrong patient");
        await using var c = await _db.OpenAsync();
        var adm = t.Table == "nur.MedAdmin" ? "(SELECT m.AdmissionId FROM nur.MedOrder m WHERE m.MedOrderId = x.MedOrderId)" : "x.AdmissionId";
        var row = await c.QuerySingleOrDefaultAsync<StrikeRow>(
            $"SELECT {adm} AS AdmissionId, x.By_ AS [By], x.{t.When} AS [When], x.StruckAt FROM {t.Table} x WHERE x.{t.Key} = @id", new { id })
            ?? throw new NotFound("Entry not found");
        var a = await AdmissionAsync(c, me.FacilityId, row.AdmissionId) ?? throw new NotFound("Entry not found");
        if (row.StruckAt is not null) throw new OpdConflict("This entry is already struck off.");
        if (!me.IsAdmin)
        {
            if (!string.Equals(row.By, me.Username, StringComparison.OrdinalIgnoreCase)) throw new Forbidden("Only the person who made the entry can strike it off.");
            if (Utc(row.When) < DateTime.UtcNow.AddHours(-24)) throw new Forbidden("Entries older than 24 hours cannot be struck off. Write a note instead.");
        }
        _ = a;
        await c.ExecuteAsync($"UPDATE {t.Table} SET StruckAt = sysutcdatetime(), StruckBy = @by, StruckReason = @why WHERE {t.Key} = @id AND StruckAt IS NULL", new { id, by = me.Username, why });
        await Audit(c, null, "Nur." + kind, id.ToString(), "U", new { struck = true }, me.Username, why);
        return new { ok = true };
    }
}
