using System.Data;
using System.Text.Json;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Hr;
using Hmis.Api.Nursing;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Icu;

/* ---------------------------------------------------------------- inputs (change 115) */
public sealed record FlowInput(DateTime? Hour, int? Pulse, int? BpSystolic, int? BpDiastolic, int? RespRate, int? SpO2, decimal? TempF, string? Avpu,
    int? GcsE, int? GcsV, int? GcsM, int? Rass, int? PainScore, int? Cvp, string? O2Mode, int? FiO2, decimal? O2Lpm, decimal? Peep, int? TidalVolume,
    int? IntakeIv, int? IntakeOral, int? IntakeBlood, int? OutputUrine, int? OutputDrain, int? OutputOther, int? Rbs, string? Infusions, string? Notes);
public sealed record ScoreInput(string? Kind, DateTime? At, Dictionary<string, JsonElement>? Inputs, string? Notes);

/// <summary>
/// Critical care (change 115): the ICU board (patients in critical beds, their last hour and scores, alerts), the hourly
/// flowsheet with the day's fluid balance, and severity scores (GCS, NEWS2, qSOFA, SOFA) worked out here from their parts.
/// </summary>
public sealed class IcuService
{
    private readonly Db _db;
    private readonly int _off;
    public IcuService(Db db, IConfiguration cfg) { _db = db; _off = cfg.GetValue("Hospital:UtcOffsetMinutes", 330); }

    private DateTime NowLocal => DateTime.UtcNow.AddMinutes(_off);
    private DateOnly Today => DateOnly.FromDateTime(NowLocal);
    private DateTime UtcStart(DateOnly d) => d.ToDateTime(TimeOnly.MinValue).AddMinutes(-_off);
    private DateTime ToUtc(DateTime local) => DateTime.SpecifyKind(local, DateTimeKind.Unspecified).AddMinutes(-_off);
    private static string? Clean(string? s, int max) { s = s?.Trim(); return string.IsNullOrEmpty(s) ? null : s.Length > max ? s[..max] : s; }
    private static ValidationFailed Invalid(string f, string m) => new(new() { [f] = new[] { m } });

    public static readonly Dictionary<string, string> O2Modes = new()
    {
        ["AIR"] = "Room air", ["NC"] = "Nasal cannula", ["MASK"] = "Face mask", ["NRBM"] = "Non-rebreather mask", ["HFNC"] = "High-flow nasal",
        ["NIV"] = "NIV (BiPAP)", ["CPAP"] = "CPAP", ["SIMV"] = "Ventilator SIMV", ["AC"] = "Ventilator A/C", ["PSV"] = "Ventilator PSV", ["PRVC"] = "Ventilator PRVC"
    };
    private static readonly HashSet<string> Invasive = new() { "SIMV", "AC", "PSV", "PRVC" };

    /* ================================================================ who is in the ICU */

    private const string InIcu = @"FROM ipd.Admission a
        JOIN ipd.AdmissionBed ab ON ab.AdmissionId = a.AdmissionId AND ab.ToAt IS NULL
        JOIN ipd.Bed bd ON bd.BedId = ab.BedId JOIN ipd.BedType bt ON bt.BedTypeId = bd.BedTypeId
        JOIN ipd.Room rm ON rm.RoomId = bd.RoomId JOIN ipd.Ward w ON w.WardId = rm.WardId
        JOIN pat.Patient p ON p.PatientId = a.PatientId LEFT JOIN opd.Doctor d ON d.DoctorId = a.DoctorId";
    private const string InIcuWhere = " WHERE a.FacilityId = @f AND a.Status = 'ADMITTED' AND bt.IsCritical = 1";

    public async Task<object> BoardAsync(HrCaller who)
    {
        await using var c = await _db.OpenAsync();
        var rows = (await c.QueryAsync(@"SELECT a.AdmissionId AS admissionId, a.IpNo AS ipNo, p.Uhid AS uhid, CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName) AS name,
                p.GenderCode AS gender, p.DateOfBirth AS dob, bd.Code AS bed, w.Name AS ward, bt.Name AS bedType, ab.FromAt AS bedSince, a.AdmittedAt AS admittedAt,
                CONCAT('Dr ', d.FullName) AS doctorName,
                f.HourAt AS lastHour, f.Pulse AS pulse, f.BpSystolic AS bpSystolic, f.BpDiastolic AS bpDiastolic, f.Map AS map, f.RespRate AS respRate, f.SpO2 AS spO2,
                f.TempF AS tempF, f.O2Mode AS o2Mode, f.FiO2 AS fiO2, f.News2 AS news2, f.News2Red AS news2Red, f.Rass AS rass,
                f.GcsE + f.GcsV + f.GcsM AS gcs,
                (SELECT TOP 1 CONCAT(s.Total, '|', s.Band) FROM icu.Score s WHERE s.AdmissionId = a.AdmissionId AND s.Kind = 'SOFA' ORDER BY s.ScoredAt DESC, s.ScoreId DESC) AS sofa,
                bal.inMl, bal.outMl
              " + InIcu + @"
              OUTER APPLY (SELECT TOP 1 * FROM icu.Flowsheet x WHERE x.AdmissionId = a.AdmissionId ORDER BY x.HourAt DESC) f
              OUTER APPLY (SELECT SUM(ISNULL(IntakeIv, 0) + ISNULL(IntakeOral, 0) + ISNULL(IntakeBlood, 0)) AS inMl,
                                  SUM(ISNULL(OutputUrine, 0) + ISNULL(OutputDrain, 0) + ISNULL(OutputOther, 0)) AS outMl
                             FROM icu.Flowsheet x WHERE x.AdmissionId = a.AdmissionId AND x.HourAt >= DATEADD(hour, -24, SYSUTCDATETIME())) bal
             " + InIcuWhere + @"
             ORDER BY w.SortOrder, w.Name, bd.Code", new { f = who.FacilityId })).ToList();
        var beds = await c.QuerySingleAsync(@"SELECT COUNT(*) AS total, COUNT(ab.AdmissionBedId) AS occupied
              FROM ipd.Bed b JOIN ipd.BedType bt ON bt.BedTypeId = b.BedTypeId JOIN ipd.Room r ON r.RoomId = b.RoomId JOIN ipd.Ward w ON w.WardId = r.WardId
              LEFT JOIN ipd.AdmissionBed ab ON ab.BedId = b.BedId AND ab.ToAt IS NULL
             WHERE w.FacilityId = @f AND bt.IsCritical = 1 AND b.Status <> 'INACTIVE'", new { f = who.FacilityId });
        return new { rows, beds, now = DateTime.UtcNow, o2Modes = O2Modes.Select(o => new { code = o.Key, name = o.Value, invasive = Invasive.Contains(o.Key) }) };
    }

    private sealed class Adm { public long Id { get; set; } public int FacilityId { get; set; } public string Status { get; set; } = ""; public DateTime AdmittedAt { get; set; } public DateTime? DischargedAt { get; set; } }

    private static async Task<Adm> AdmAsync(SqlConnection c, IDbTransaction? tx, long id, int f) =>
        await c.QuerySingleOrDefaultAsync<Adm>("SELECT AdmissionId AS Id, FacilityId, Status, AdmittedAt, DischargedAt FROM ipd.Admission WHERE AdmissionId = @id AND FacilityId = @f", new { id, f }, tx)
        ?? throw new NotFound("Admission not found");

    private static Task<object?> HeaderAsync(SqlConnection c, long id) => c.QuerySingleOrDefaultAsync<object?>(@"SELECT a.AdmissionId AS admissionId, a.IpNo AS ipNo, a.Status AS status, a.AdmittedAt AS admittedAt,
            p.Uhid AS uhid, CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName) AS name, p.GenderCode AS gender, p.DateOfBirth AS dob, CONCAT('Dr ', d.FullName) AS doctorName,
            cb.bed, cb.ward, cb.critical
          FROM ipd.Admission a JOIN pat.Patient p ON p.PatientId = a.PatientId LEFT JOIN opd.Doctor d ON d.DoctorId = a.DoctorId
          OUTER APPLY (SELECT TOP 1 bd.Code AS bed, w.Name AS ward, bt.IsCritical AS critical FROM ipd.AdmissionBed ab JOIN ipd.Bed bd ON bd.BedId = ab.BedId
                         JOIN ipd.BedType bt ON bt.BedTypeId = bd.BedTypeId JOIN ipd.Room rm ON rm.RoomId = bd.RoomId JOIN ipd.Ward w ON w.WardId = rm.WardId
                        WHERE ab.AdmissionId = a.AdmissionId ORDER BY CASE WHEN ab.ToAt IS NULL THEN 0 ELSE 1 END, ab.FromAt DESC) cb
         WHERE a.AdmissionId = @id", new { id });

    /* ================================================================ flowsheet */

    public async Task<object> FlowsheetAsync(HrCaller who, long admissionId, DateOnly? day)
    {
        var d = day ?? Today;
        await using var c = await _db.OpenAsync();
        _ = await AdmAsync(c, null, admissionId, who.FacilityId);
        var rows = await c.QueryAsync(@"SELECT FlowId AS id, HourAt AS hourAt, Pulse AS pulse, BpSystolic AS bpSystolic, BpDiastolic AS bpDiastolic, Map AS map, RespRate AS respRate,
                SpO2 AS spO2, TempF AS tempF, Avpu AS avpu, GcsE AS gcsE, GcsV AS gcsV, GcsM AS gcsM, Rass AS rass, PainScore AS painScore, Cvp AS cvp, O2Mode AS o2Mode,
                FiO2 AS fiO2, O2Lpm AS o2Lpm, Peep AS peep, TidalVolume AS tidalVolume, IntakeIv AS intakeIv, IntakeOral AS intakeOral, IntakeBlood AS intakeBlood,
                OutputUrine AS outputUrine, OutputDrain AS outputDrain, OutputOther AS outputOther, Rbs AS rbs, Infusions AS infusions, Notes AS notes,
                News2 AS news2, News2Red AS news2Red, ISNULL(UpdatedBy, RecordedBy) AS byUser
              FROM icu.Flowsheet WHERE AdmissionId = @admissionId AND HourAt >= @a AND HourAt < @b ORDER BY HourAt",
            new { admissionId, a = UtcStart(d), b = UtcStart(d.AddDays(1)) });
        return new { day = d, header = await HeaderAsync(c, admissionId), rows, offsetMinutes = _off, o2Modes = O2Modes.Select(o => new { code = o.Key, name = o.Value }) };
    }

    private static void Range(Dictionary<string, string[]> e, string f, decimal? v, decimal lo, decimal hi, string what)
    {
        if (v is { } x && (x < lo || x > hi)) e[f] = new[] { $"{what}: {lo} to {hi}" };
    }

    public async Task<object> SaveFlowAsync(HrCaller who, long admissionId, FlowInput b)
    {
        if (b.Hour is not { } hl) throw Invalid("hour", "Choose the hour");
        var hourLocal = new DateTime(hl.Year, hl.Month, hl.Day, hl.Hour, 0, 0);
        var hour = ToUtc(hourLocal);
        if (hour > DateTime.UtcNow) throw Invalid("hour", "The hour has not come yet");
        var e = new Dictionary<string, string[]>();
        Range(e, "pulse", b.Pulse, 20, 250, "Pulse"); Range(e, "bpSystolic", b.BpSystolic, 30, 300, "Systolic BP"); Range(e, "bpDiastolic", b.BpDiastolic, 10, 200, "Diastolic BP");
        Range(e, "respRate", b.RespRate, 2, 80, "Respiratory rate"); Range(e, "spO2", b.SpO2, 40, 100, "SpO₂"); Range(e, "tempF", b.TempF, 88, 110, "Temperature °F");
        Range(e, "gcsE", b.GcsE, 1, 4, "Eyes"); Range(e, "gcsV", b.GcsV, 1, 5, "Verbal"); Range(e, "gcsM", b.GcsM, 1, 6, "Motor");
        Range(e, "rass", b.Rass, -5, 4, "RASS"); Range(e, "painScore", b.PainScore, 0, 10, "Pain"); Range(e, "cvp", b.Cvp, -5, 40, "CVP");
        Range(e, "fiO2", b.FiO2, 21, 100, "FiO₂ %"); Range(e, "o2Lpm", b.O2Lpm, 0, 60, "Oxygen L/min"); Range(e, "peep", b.Peep, 0, 30, "PEEP"); Range(e, "tidalVolume", b.TidalVolume, 20, 1500, "Tidal volume");
        foreach (var (k, v) in new[] { ("intakeIv", b.IntakeIv), ("intakeOral", b.IntakeOral), ("intakeBlood", b.IntakeBlood), ("outputUrine", b.OutputUrine), ("outputDrain", b.OutputDrain), ("outputOther", b.OutputOther) })
            Range(e, k, v, 0, 10000, "ml in the hour");
        Range(e, "rbs", b.Rbs, 10, 999, "Blood sugar mg/dL");
        if (b.BpSystolic is { } sy && b.BpDiastolic is { } di && di >= sy) e["bpDiastolic"] = new[] { "Diastolic must be below systolic" };
        var avpu = Clean(b.Avpu, 1)?.ToUpperInvariant();
        if (avpu is not null && !"ACVPU".Contains(avpu)) e["avpu"] = new[] { "A, C, V, P or U" };
        var mode = Clean(b.O2Mode, 10)?.ToUpperInvariant();
        if (mode is not null && !O2Modes.ContainsKey(mode)) e["o2Mode"] = new[] { "Choose the oxygen or ventilator mode" };
        if (e.Count > 0) throw new ValidationFailed(e);
        int? map = b.BpSystolic is { } s2 && b.BpDiastolic is { } d2 ? (int)Math.Round((s2 + 2.0 * d2) / 3) : null;
        if (avpu is null && b.GcsE is { } ge && b.GcsV is { } gv && b.GcsM is { } gm) avpu = ge + gv + gm >= 15 ? "A" : ge + gv + gm >= 13 ? "C" : ge >= 3 ? "V" : ge == 2 ? "P" : "U";
        var onO2 = mode is not null && mode != "AIR";
        var (news, red) = NursingService.News2(b.RespRate, b.SpO2, onO2, b.BpSystolic, b.Pulse, avpu, b.TempF);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var a = await AdmAsync(c, tx, admissionId, who.FacilityId);
        if (a.Status != "ADMITTED") throw new OpdConflict("The patient is not admitted.");
        if (hour < a.AdmittedAt.AddHours(-1)) throw Invalid("hour", "The hour is before the admission");
        var p = new
        {
            admissionId, hour, b.Pulse, b.BpSystolic, b.BpDiastolic, map, b.RespRate, b.SpO2, b.TempF, avpu, b.GcsE, b.GcsV, b.GcsM, b.Rass, b.PainScore, b.Cvp, mode, b.FiO2, b.O2Lpm, b.Peep,
            b.TidalVolume, b.IntakeIv, b.IntakeOral, b.IntakeBlood, b.OutputUrine, b.OutputDrain, b.OutputOther, b.Rbs, inf = Clean(b.Infusions, 300), notes = Clean(b.Notes, 500),
            news, red, by = who.Username
        };
        var id = await c.ExecuteScalarAsync<long?>("SELECT FlowId FROM icu.Flowsheet WITH (UPDLOCK, HOLDLOCK) WHERE AdmissionId = @admissionId AND HourAt = @hour", new { admissionId, hour }, tx);
        if (id is null)
            id = await c.ExecuteScalarAsync<long>(@"INSERT icu.Flowsheet (AdmissionId, HourAt, Pulse, BpSystolic, BpDiastolic, Map, RespRate, SpO2, TempF, Avpu, GcsE, GcsV, GcsM, Rass, PainScore, Cvp,
                    O2Mode, FiO2, O2Lpm, Peep, TidalVolume, IntakeIv, IntakeOral, IntakeBlood, OutputUrine, OutputDrain, OutputOther, Rbs, Infusions, Notes, News2, News2Red, RecordedBy)
                OUTPUT INSERTED.FlowId VALUES (@admissionId, @hour, @Pulse, @BpSystolic, @BpDiastolic, @map, @RespRate, @SpO2, @TempF, @avpu, @GcsE, @GcsV, @GcsM, @Rass, @PainScore, @Cvp,
                    @mode, @FiO2, @O2Lpm, @Peep, @TidalVolume, @IntakeIv, @IntakeOral, @IntakeBlood, @OutputUrine, @OutputDrain, @OutputOther, @Rbs, @inf, @notes, @news, @red, @by)", p, tx);
        else
            await c.ExecuteAsync(@"UPDATE icu.Flowsheet SET Pulse = @Pulse, BpSystolic = @BpSystolic, BpDiastolic = @BpDiastolic, Map = @map, RespRate = @RespRate, SpO2 = @SpO2, TempF = @TempF,
                    Avpu = @avpu, GcsE = @GcsE, GcsV = @GcsV, GcsM = @GcsM, Rass = @Rass, PainScore = @PainScore, Cvp = @Cvp, O2Mode = @mode, FiO2 = @FiO2, O2Lpm = @O2Lpm, Peep = @Peep,
                    TidalVolume = @TidalVolume, IntakeIv = @IntakeIv, IntakeOral = @IntakeOral, IntakeBlood = @IntakeBlood, OutputUrine = @OutputUrine, OutputDrain = @OutputDrain,
                    OutputOther = @OutputOther, Rbs = @Rbs, Infusions = @inf, Notes = @notes, News2 = @news, News2Red = @red, UpdatedBy = @by, UpdatedAt = SYSUTCDATETIME()
                 WHERE AdmissionId = @admissionId AND HourAt = @hour", p, tx);
        await c.ExecuteAsync("INSERT audit.ChangeLog (EntityName, EntityKey, Action, NewValues, ChangedBy) VALUES ('icu.Flowsheet', @k, 'U', @j, @by)",
            new { k = $"{admissionId}:{hourLocal:yyyy-MM-dd HH}", j = JsonSerializer.Serialize(b), by = who.Username }, tx);
        await tx.CommitAsync();
        return new { id, map, news2 = news, news2Red = red, avpu };
    }

    /* ================================================================ scores */

    private static int? I(Dictionary<string, JsonElement> d, string k) =>
        d.TryGetValue(k, out var v) && v.ValueKind switch { JsonValueKind.Number => true, JsonValueKind.String => int.TryParse(v.GetString(), out _), _ => false }
            ? (v.ValueKind == JsonValueKind.Number ? (int)Math.Round(v.GetDouble()) : int.Parse(v.GetString()!)) : null;
    private static decimal? Dc(Dictionary<string, JsonElement> d, string k) =>
        d.TryGetValue(k, out var v) && v.ValueKind switch { JsonValueKind.Number => true, JsonValueKind.String => decimal.TryParse(v.GetString(), out _), _ => false }
            ? (v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : decimal.Parse(v.GetString()!)) : null;
    private static bool B(Dictionary<string, JsonElement> d, string k) => d.TryGetValue(k, out var v) && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && v.GetString() == "true"));
    private static string? Sx(Dictionary<string, JsonElement> d, string k) => d.TryGetValue(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Works a score out from its parts: (total, band, points of each part, the parts kept).</summary>
    public static (int Total, string Band, Dictionary<string, int> Parts, Dictionary<string, object?> Kept) Compute(string kind, Dictionary<string, JsonElement> d)
    {
        var e = new Dictionary<string, string[]>();
        int Need(string k, int lo, int hi, string what) { var v = I(d, k); if (v is null || v < lo || v > hi) { e[k] = new[] { $"{what}: {lo} to {hi}" }; return 0; } return v.Value; }
        decimal NeedD(string k, decimal lo, decimal hi, string what) { var v = Dc(d, k); if (v is null || v < lo || v > hi) { e[k] = new[] { $"{what}: {lo} to {hi}" }; return 0; } return v.Value; }
        var parts = new Dictionary<string, int>(); var kept = new Dictionary<string, object?>();
        switch (kind)
        {
            case "GCS":
            {
                int eye = Need("e", 1, 4, "Eyes"), ver = Need("v", 1, 5, "Verbal"), mot = Need("m", 1, 6, "Motor");
                if (e.Count > 0) throw new ValidationFailed(e);
                parts["E"] = eye; parts["V"] = ver; parts["M"] = mot; kept["e"] = eye; kept["v"] = ver; kept["m"] = mot; kept["intubated"] = B(d, "intubated");
                var t = eye + ver + mot;
                return (t, t <= 8 ? "Severe (8 or less)" : t <= 12 ? "Moderate (9-12)" : "Mild (13-15)", parts, kept);
            }
            case "NEWS2":
            {
                int rr = Need("respRate", 2, 80, "Respiratory rate"), sp = Need("spO2", 40, 100, "SpO₂"), sy = Need("bpSystolic", 30, 300, "Systolic BP"), pu = Need("pulse", 20, 250, "Pulse");
                var t = NeedD("tempF", 88, 110, "Temperature °F");
                var av = Sx(d, "avpu")?.ToUpperInvariant();
                if (av is null || !"ACVPU".Contains(av) || av.Length != 1) e["avpu"] = new[] { "Consciousness: A, C, V, P or U" };
                if (e.Count > 0) throw new ValidationFailed(e);
                var o2 = B(d, "onOxygen");
                var (score, red) = NursingService.News2(rr, sp, o2, sy, pu, av, t);
                kept["respRate"] = rr; kept["spO2"] = sp; kept["onOxygen"] = o2; kept["bpSystolic"] = sy; kept["pulse"] = pu; kept["avpu"] = av; kept["tempF"] = t;
                var s = score ?? 0;
                parts["total"] = s;
                return (s, s >= 7 ? "High: emergency response" : s >= 5 ? "Medium: urgent review" : red ? "Low-medium: a single parameter scored 3" : "Low", parts, kept);
            }
            case "QSOFA":
            {
                int rr = Need("respRate", 2, 80, "Respiratory rate"), sy = Need("bpSystolic", 30, 300, "Systolic BP");
                if (e.Count > 0) throw new ValidationFailed(e);
                var alt = B(d, "alteredMentation");
                parts["respRate≥22"] = rr >= 22 ? 1 : 0; parts["SBP≤100"] = sy <= 100 ? 1 : 0; parts["altered mentation"] = alt ? 1 : 0;
                kept["respRate"] = rr; kept["bpSystolic"] = sy; kept["alteredMentation"] = alt;
                var t = parts.Values.Sum();
                return (t, t >= 2 ? "2 or more: high risk of poor outcome with suspected infection" : "Below 2", parts, kept);
            }
            case "SOFA":
            {
                var pao2 = NeedD("pao2", 20, 700, "PaO₂ mmHg");
                var fio2 = Need("fio2", 21, 100, "FiO₂ %");
                var support = B(d, "respSupport");
                var plt = NeedD("platelets", 0, 2000, "Platelets ×10³/µL");
                var bili = NeedD("bilirubin", 0, 60, "Bilirubin mg/dL");
                var map = Need("map", 10, 200, "MAP mmHg");
                var vaso = Need("vasopressor", 0, 3, "Vasopressor level");
                var gcs = Need("gcs", 3, 15, "GCS");
                var cr = NeedD("creatinine", 0, 30, "Creatinine mg/dL");
                var urine = I(d, "urine24");
                if (urine is { } u && (u < 0 || u > 20000)) e["urine24"] = new[] { "Urine in 24 hours: 0 to 20000 ml" };
                if (e.Count > 0) throw new ValidationFailed(e);
                var pf = pao2 * 100 / fio2;
                var resp = pf >= 400 ? 0 : pf >= 300 ? 1 : pf >= 200 || !support ? 2 : pf >= 100 ? 3 : 4;
                var coag = plt >= 150 ? 0 : plt >= 100 ? 1 : plt >= 50 ? 2 : plt >= 20 ? 3 : 4;
                var liver = bili < 1.2m ? 0 : bili < 2.0m ? 1 : bili < 6.0m ? 2 : bili < 12.0m ? 3 : 4;
                var cv = vaso switch { 1 => 2, 2 => 3, 3 => 4, _ => map >= 70 ? 0 : 1 };
                var cns = gcs == 15 ? 0 : gcs >= 13 ? 1 : gcs >= 10 ? 2 : gcs >= 6 ? 3 : 4;
                var renal = cr < 1.2m ? 0 : cr < 2.0m ? 1 : cr < 3.5m ? 2 : cr < 5.0m ? 3 : 4;
                if (urine is { } u2) renal = Math.Max(renal, u2 < 200 ? 4 : u2 < 500 ? 3 : 0);
                parts["respiration"] = resp; parts["coagulation"] = coag; parts["liver"] = liver; parts["cardiovascular"] = cv; parts["CNS"] = cns; parts["renal"] = renal;
                kept["pao2"] = pao2; kept["fio2"] = fio2; kept["pfRatio"] = Math.Round(pf); kept["respSupport"] = support; kept["platelets"] = plt; kept["bilirubin"] = bili;
                kept["map"] = map; kept["vasopressor"] = vaso; kept["gcs"] = gcs; kept["creatinine"] = cr; kept["urine24"] = urine;
                var t = parts.Values.Sum();
                return (t, t >= 15 ? "Very high (15 or more)" : t >= 10 ? "High (10-14)" : t >= 6 ? "Moderate (6-9)" : "Low (0-5)", parts, kept);
            }
            default: throw Invalid("kind", "GCS, NEWS2, qSOFA or SOFA");
        }
    }

    public async Task<object> ScoresAsync(HrCaller who, long admissionId)
    {
        await using var c = await _db.OpenAsync();
        _ = await AdmAsync(c, null, admissionId, who.FacilityId);
        var rows = (await c.QueryAsync<(long Id, string Kind, DateTime ScoredAt, string Inputs, string? Parts, short Total, string Band, string? Notes, string ScoredBy)>(
                "SELECT ScoreId, Kind, ScoredAt, Inputs, Parts, Total, Band, Notes, ScoredBy FROM icu.Score WHERE AdmissionId = @admissionId ORDER BY ScoredAt DESC, ScoreId DESC", new { admissionId }))
            .Select(r => new { id = r.Id, kind = r.Kind, scoredAt = r.ScoredAt, inputs = JsonSerializer.Deserialize<JsonElement>(r.Inputs), parts = r.Parts is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(r.Parts),
                               total = r.Total, band = r.Band, notes = r.Notes, scoredBy = r.ScoredBy });
        var last = await c.QueryFirstOrDefaultAsync(@"SELECT TOP 1 Pulse AS pulse, BpSystolic AS bpSystolic, Map AS map, RespRate AS respRate, SpO2 AS spO2, TempF AS tempF, Avpu AS avpu,
                GcsE AS gcsE, GcsV AS gcsV, GcsM AS gcsM, FiO2 AS fiO2, O2Mode AS o2Mode, HourAt AS hourAt
              FROM icu.Flowsheet WHERE AdmissionId = @admissionId ORDER BY HourAt DESC", new { admissionId });
        var urine = await c.ExecuteScalarAsync<int?>("SELECT SUM(OutputUrine) FROM icu.Flowsheet WHERE AdmissionId = @admissionId AND HourAt >= DATEADD(hour, -24, SYSUTCDATETIME())", new { admissionId });
        return new { header = await HeaderAsync(c, admissionId), rows, last, urine24 = urine };
    }

    public async Task<object> SaveScoreAsync(HrCaller who, long admissionId, ScoreInput b)
    {
        var kind = (Clean(b.Kind, 10) ?? "").ToUpperInvariant();
        var (total, band, parts, kept) = Compute(kind, b.Inputs ?? new());
        var at = b.At is { } l ? ToUtc(l) : DateTime.UtcNow;
        if (at > DateTime.UtcNow.AddMinutes(5)) throw Invalid("at", "The time is in the future");
        await using var c = await _db.OpenAsync();
        var a = await AdmAsync(c, null, admissionId, who.FacilityId);
        if (a.Status != "ADMITTED") throw new OpdConflict("The patient is not admitted.");
        var id = await c.ExecuteScalarAsync<long>(@"INSERT icu.Score (AdmissionId, Kind, ScoredAt, Inputs, Parts, Total, Band, Notes, ScoredBy) OUTPUT INSERTED.ScoreId
            VALUES (@admissionId, @kind, @at, @inputs, @parts, @total, @band, @notes, @by)",
            new { admissionId, kind, at, inputs = JsonSerializer.Serialize(kept), parts = JsonSerializer.Serialize(parts), total, band, notes = Clean(b.Notes, 500), by = who.Username });
        return new { id, total, band, parts };
    }
}
