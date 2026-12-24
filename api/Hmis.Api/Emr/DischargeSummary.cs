using System.Data;
using System.Text.Json;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Emr;

/* ---------------------------------------------------------------- change 091 */
public sealed record DischargeDxIn(string? IcdCode, string? Description, string? Kind);
public sealed record DischargeMedIn(int? DrugId, string? DrugName, string? Generic, string? Dose, string? FrequencyCode, string? RouteCode, int? Days, string? Remarks);
public sealed record DischargeSave(int? DoctorId, string? DischargeType, string? ChiefComplaints, string? History, string? Examination, string? CourseInHospital,
    string? Procedures, string? Investigations, string? ConditionAtDischarge, string? VitalsAtDischarge, string? Advice, string? WhenToReturn,
    DateOnly? FollowUpDate, int? FollowUpDoctorId, string? FollowUpNotes, string? ReferredTo, string? CauseOfDeath, DateTime? DeathAt,
    List<DischargeDxIn>? Diagnoses, List<DischargeMedIn>? Medicines, string? Reason);

public sealed class DischargeSummaryRow
{
    public long Id { get; set; } public long AdmissionId { get; set; } public int DoctorId { get; set; } public string? DoctorName { get; set; } public string? DoctorRegNo { get; set; }
    public string DischargeType { get; set; } = "NORMAL";
    public string? ChiefComplaints { get; set; } public string? History { get; set; } public string? Examination { get; set; } public string? CourseInHospital { get; set; }
    public string? Procedures { get; set; } public string? Investigations { get; set; } public string? ConditionAtDischarge { get; set; } public string? VitalsAtDischarge { get; set; }
    public string? Advice { get; set; } public string? WhenToReturn { get; set; } public DateTime? FollowUpDate { get; set; } public int? FollowUpDoctorId { get; set; } public string? FollowUpDoctorName { get; set; }
    public string? FollowUpNotes { get; set; } public string? ReferredTo { get; set; } public string? CauseOfDeath { get; set; } public DateTime? DeathAt { get; set; }
    public string Status { get; set; } = "DRAFT"; public int Version { get; set; } public DateTime? FinalisedAt { get; set; } public string? FinalisedBy { get; set; }
    public DateTime CreatedAt { get; set; } public string CreatedBy { get; set; } = ""; public DateTime? UpdatedAt { get; set; } public string? UpdatedBy { get; set; }
    public List<DischargeDxIn> Diagnoses { get; set; } = new();
    public List<DischargeMedIn> Medicines { get; set; } = new();
}

/// <summary>
/// The discharge summary (change 091): one per admission, written by the doctor, filled in from what the hospital already
/// knows (the admitting note, results during the stay, medicines on the chart, the last vitals), finalised and printed.
/// A change after it is final needs a reason; each final version is kept.
/// </summary>
public sealed class DischargeService
{
    private readonly Db _db;
    private readonly int _off;
    public DischargeService(Db db, IConfiguration cfg) { _db = db; _off = cfg.GetValue("Hospital:UtcOffsetMinutes", 330); }

    private static ValidationFailed Invalid(string f, string m) => new(new() { [f] = new[] { m } });
    private static string? Clean(string? s, int max) { s = s?.Trim(); return string.IsNullOrEmpty(s) ? null : s.Length > max ? s[..max] : s; }
    public static readonly string[] Types = { "NORMAL", "LAMA", "DAMA", "REFERRED", "DEATH", "ABSCONDED" };

    private sealed class Adm
    {
        public long Id { get; set; } public string IpNo { get; set; } = ""; public int FacilityId { get; set; } public long PatientId { get; set; } public int DoctorId { get; set; }
        public string Status { get; set; } = ""; public DateTime AdmittedAt { get; set; } public DateTime? DischargedAt { get; set; } public long? VisitId { get; set; } public string? Diagnosis { get; set; }
    }

    private static async Task<Adm> AdmissionAsync(SqlConnection c, IDbTransaction? tx, long admissionId, int facilityId, string username, bool all)
    {
        var a = await c.QuerySingleOrDefaultAsync<Adm>(@"SELECT AdmissionId AS Id, IpNo, FacilityId, PatientId, DoctorId, Status, AdmittedAt, DischargedAt, VisitId, Diagnosis
              FROM ipd.Admission WHERE AdmissionId = @admissionId AND FacilityId = @facilityId", new { admissionId, facilityId }, tx)
            ?? throw new NotFound("Admission not found");
        if (a.Status == "CANCELLED") throw Invalid("admissionId", "This admission was cancelled");
        if (!all)
        {
            var s = await DoctorAccessService.ScopeAsync(c, username, false);
            var signer = await c.ExecuteScalarAsync<int?>("SELECT DoctorId FROM emr.DischargeSummary WHERE AdmissionId = @admissionId", new { admissionId }, tx);
            if (!s.Allows(a.DoctorId) && !(signer is { } d && s.Allows(d))) throw new OpdConflict("This patient is under a doctor whose patients you do not see.");
        }
        return a;
    }

    /* ================================================================ the list */

    /// <summary>Patients in hospital, and those discharged in the last <paramref name="days"/> days, with where their summary stands.</summary>
    public async Task<object> ListAsync(int facilityId, string username, bool all, string? state, string? q, int days)
    {
        days = Math.Clamp(days, 1, 90);
        await using var c = await _db.OpenAsync();
        var s = await DoctorAccessService.ScopeAsync(c, username, all);
        q = Clean(q, 60);
        var rows = (await c.QueryAsync<ListRow>(@"SELECT TOP 500 a.AdmissionId AS Id, a.IpNo, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName, p.GenderCode AS Gender, p.DateOfBirth AS Dob,
                a.AdmittedAt, a.DischargedAt, a.Status, a.DoctorId, d.FullName AS DoctorName, dep.Name AS DepartmentName, a.Diagnosis,
                (SELECT TOP 1 b.Code FROM ipd.AdmissionBed ab JOIN ipd.Bed b ON b.BedId = ab.BedId WHERE ab.AdmissionId = a.AdmissionId ORDER BY CASE WHEN ab.ToAt IS NULL THEN 0 ELSE 1 END, ab.FromAt DESC) AS BedCode,
                ds.Status AS SummaryStatus, ds.Version, ds.DoctorId AS SignerId, ISNULL(ds.UpdatedAt, ds.CreatedAt) AS SummaryAt, ds.DischargeType
              FROM ipd.Admission a JOIN pat.Patient p ON p.PatientId = a.PatientId JOIN opd.Doctor d ON d.DoctorId = a.DoctorId
              JOIN core.Department dep ON dep.DepartmentId = a.DepartmentId LEFT JOIN emr.DischargeSummary ds ON ds.AdmissionId = a.AdmissionId
             WHERE a.FacilityId = @facilityId AND (a.Status = 'ADMITTED' OR (a.Status = 'DISCHARGED' AND a.DischargedAt >= DATEADD(day, -@days, SYSUTCDATETIME())))
               AND (@q IS NULL OR a.IpNo LIKE '%' + @q + '%' OR p.Uhid = @q OR p.Mobile = @q OR CONCAT_WS(' ', p.FirstName, p.LastName) LIKE '%' + @q + '%')
             ORDER BY CASE WHEN a.Status = 'DISCHARGED' AND ISNULL(ds.Status, '') <> 'FINAL' THEN 0 ELSE 1 END, a.DischargedAt DESC, a.AdmittedAt DESC",
            new { facilityId, days, q })).Where(r => s.Allows(r.DoctorId) || (r.SignerId is { } x && s.Allows(x))).ToList();
        var counts = new
        {
            notStarted = rows.Count(r => r.SummaryStatus is null),
            draft = rows.Count(r => r.SummaryStatus == "DRAFT"),
            final = rows.Count(r => r.SummaryStatus == "FINAL"),
            dischargedWithout = rows.Count(r => r.Status == "DISCHARGED" && r.SummaryStatus != "FINAL")
        };
        var st = state?.ToUpperInvariant();
        var items = rows.Where(r => st switch
        {
            "NONE" => r.SummaryStatus is null, "DRAFT" => r.SummaryStatus == "DRAFT", "FINAL" => r.SummaryStatus == "FINAL",
            "PENDING" => r.SummaryStatus != "FINAL", "DISCHARGED" => r.Status == "DISCHARGED" && r.SummaryStatus != "FINAL", _ => true
        }).ToList();
        return new { items, counts, me = s.Me };
    }

    public sealed class ListRow
    {
        public long Id { get; set; } public string IpNo { get; set; } = ""; public string Uhid { get; set; } = ""; public string PatientName { get; set; } = ""; public string? Gender { get; set; } public DateTime? Dob { get; set; }
        public DateTime AdmittedAt { get; set; } public DateTime? DischargedAt { get; set; } public string Status { get; set; } = ""; public int DoctorId { get; set; } public string DoctorName { get; set; } = "";
        public string DepartmentName { get; set; } = ""; public string? Diagnosis { get; set; } public string? BedCode { get; set; }
        public string? SummaryStatus { get; set; } public int? Version { get; set; } public int? SignerId { get; set; } public DateTime? SummaryAt { get; set; } public string? DischargeType { get; set; }
    }

    /* ================================================================ one summary */

    public async Task<object> GetAsync(long admissionId, int facilityId, string username, bool all)
    {
        await using var c = await _db.OpenAsync();
        var a = await AdmissionAsync(c, null, admissionId, facilityId, username, all);
        var head = await c.QuerySingleAsync(@"SELECT a.AdmissionId AS id, a.IpNo AS ipNo, a.Status AS status, a.AdmittedAt AS admittedAt, a.DischargedAt AS dischargedAt, a.Diagnosis AS diagnosis,
                a.IsMlc AS isMlc, a.MlcNo AS mlcNo, a.DoctorId AS doctorId, d.FullName AS doctorName, dep.Name AS departmentName, a.AdmissionTypeCode AS admissionType,
                p.Uhid AS uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS patientName, p.GenderCode AS gender, p.DateOfBirth AS dob, p.Mobile AS mobile,
                (SELECT TOP 1 CONCAT_WS(', ', ad.Line1, ad.Line2, ad.Locality, ad.City, ad.Pin) FROM pat.PatientAddress ad WHERE ad.PatientId = p.PatientId ORDER BY CASE ad.AddressType WHEN 'PRESENT' THEN 0 ELSE 1 END) AS address, pc.Allergies AS allergies, pc.ChronicConditions AS chronicConditions,
                (SELECT TOP 1 b.Code FROM ipd.AdmissionBed ab JOIN ipd.Bed b ON b.BedId = ab.BedId WHERE ab.AdmissionId = a.AdmissionId ORDER BY CASE WHEN ab.ToAt IS NULL THEN 0 ELSE 1 END, ab.FromAt DESC) AS bedCode,
                CAST(CASE WHEN EXISTS (SELECT 1 FROM pat.PatientDeath x WHERE x.PatientId = a.PatientId AND x.ReversedAt IS NULL) THEN 1 ELSE 0 END AS bit) AS deathRecorded
              FROM ipd.Admission a JOIN pat.Patient p ON p.PatientId = a.PatientId JOIN opd.Doctor d ON d.DoctorId = a.DoctorId JOIN core.Department dep ON dep.DepartmentId = a.DepartmentId
              LEFT JOIN emr.PatientClinical pc ON pc.PatientId = a.PatientId WHERE a.AdmissionId = @admissionId", new { admissionId });
        var summary = await LoadAsync(c, null, admissionId);
        var versions = summary is null ? Enumerable.Empty<object>() : await c.QueryAsync(
            "SELECT Version AS version, Reason AS reason, At AS at, DoneBy AS [by] FROM emr.DischargeSummaryVersion WHERE SummaryId = @id ORDER BY Version DESC", new { id = summary.Id });
        var doctors = await c.QueryAsync(@"SELECT d.DoctorId AS id, d.FullName AS name, dep.Name AS departmentName FROM opd.Doctor d JOIN core.Department dep ON dep.DepartmentId = d.DepartmentId
              WHERE d.FacilityId = @facilityId AND d.IsActive = 1 ORDER BY d.FullName", new { facilityId });
        return new { admission = head, summary, suggested = await SuggestAsync(c, a), versions, doctors, types = Types };
    }

    private static async Task<DischargeSummaryRow?> LoadAsync(SqlConnection c, IDbTransaction? tx, long admissionId)
    {
        var s = await c.QuerySingleOrDefaultAsync<DischargeSummaryRow>(@"SELECT s.SummaryId AS Id, s.AdmissionId, s.DoctorId, d.FullName AS DoctorName, d.RegistrationNo AS DoctorRegNo, s.DischargeType,
                s.ChiefComplaints, s.History, s.Examination, s.CourseInHospital, s.Procedures, s.Investigations, s.ConditionAtDischarge, s.VitalsAtDischarge, s.Advice, s.WhenToReturn,
                s.FollowUpDate, s.FollowUpDoctorId, fd.FullName AS FollowUpDoctorName, s.FollowUpNotes, s.ReferredTo, s.CauseOfDeath, s.DeathAt, s.Status, s.Version, s.FinalisedAt, s.FinalisedBy,
                s.CreatedAt, s.CreatedBy, s.UpdatedAt, s.UpdatedBy
              FROM emr.DischargeSummary s JOIN opd.Doctor d ON d.DoctorId = s.DoctorId LEFT JOIN opd.Doctor fd ON fd.DoctorId = s.FollowUpDoctorId
             WHERE s.AdmissionId = @admissionId", new { admissionId }, tx);
        if (s is null) return null;
        s.Diagnoses = (await c.QueryAsync<DischargeDxIn>("SELECT IcdCode, Description, Kind FROM emr.DischargeDiagnosis WHERE SummaryId = @id ORDER BY [LineNo]", new { id = s.Id }, tx)).ToList();
        s.Medicines = (await c.QueryAsync<DischargeMedIn>("SELECT DrugId, DrugName, Generic, Dose, FrequencyCode, RouteCode, CAST(Days AS int) AS Days, Remarks FROM emr.DischargeMedicine WHERE SummaryId = @id ORDER BY [LineNo]",
            new { id = s.Id }, tx)).ToList();
        return s;
    }

    /// <summary>What the hospital already knows, offered to start the summary: the admitting note, results, the medicine chart, the last vitals.</summary>
    private async Task<object> SuggestAsync(SqlConnection c, Adm a)
    {
        var to = a.DischargedAt ?? DateTime.UtcNow;
        var enc = a.VisitId is { } vid ? await c.QuerySingleOrDefaultAsync<(long Id, string? Complaints, string? History, string? Examination, string? Impression)>(
            "SELECT EncounterId, Complaints, History, Examination, Impression FROM emr.Encounter WHERE VisitId = @vid", new { vid }) : default;
        var dx = new List<DischargeDxIn>();
        if (enc.Id != 0)
            dx = (await c.QueryAsync<DischargeDxIn>("SELECT IcdCode, Description, CASE WHEN [LineNo] = 1 THEN 'PRIMARY' ELSE 'SECONDARY' END AS Kind FROM emr.EncounterDiagnosis WHERE EncounterId = @id ORDER BY [LineNo]",
                new { id = enc.Id })).ToList();
        if (dx.Count == 0 && !string.IsNullOrWhiteSpace(a.Diagnosis)) dx.Add(new DischargeDxIn(null, a.Diagnosis!, "PRIMARY"));

        // Results during the stay: abnormal lab values (latest of each), and imaging impressions.
        var lab = (await c.QueryAsync<(string Test, string Param, string? Value, string? Unit, string? Flag, DateTime At)>(@"SELECT o.ServiceName, pr.Name, r.ValueText, pr.Unit, r.Flag, ISNULL(o.VerifiedAt, o.ResultedAt)
              FROM lab.LabOrder o JOIN lab.Result r ON r.LabOrderId = o.LabOrderId JOIN lab.Parameter pr ON pr.ParameterId = r.ParameterId
             WHERE o.PatientId = @pid AND o.OrderedAt >= DATEADD(hour, -24, @from) AND o.OrderedAt <= @to AND o.ResultedAt IS NOT NULL AND r.ValueText IS NOT NULL
             ORDER BY ISNULL(o.VerifiedAt, o.ResultedAt)", new { pid = a.PatientId, from = a.AdmittedAt, to })).ToList();
        var labText = string.Join("\n", lab.GroupBy(x => x.Test).Select(g =>
        {
            var latest = g.GroupBy(x => x.Param).Select(p => p.Last()).ToList();
            var abnormal = latest.Where(x => !string.IsNullOrEmpty(x.Flag)).ToList();
            var at = Local(g.Max(x => x.At)).ToString("dd MMM");
            return abnormal.Count == 0 ? $"{g.Key} ({at}): within normal limits"
                : $"{g.Key} ({at}): " + string.Join(", ", abnormal.Select(x => $"{x.Param} {x.Value}{(string.IsNullOrEmpty(x.Unit) ? "" : " " + x.Unit)} ({x.Flag})"));
        }));
        var rad = (await c.QueryAsync<(string Name, string? Impression, DateTime? At)>(@"SELECT ServiceName, Impression, ReportedAt FROM rad.Study
              WHERE PatientId = @pid AND (AdmissionId = @aid OR (OrderedAt >= DATEADD(hour, -24, @from) AND OrderedAt <= @to)) AND Impression IS NOT NULL ORDER BY ReportedAt",
            new { pid = a.PatientId, aid = a.Id, from = a.AdmittedAt, to })).ToList();
        var radText = string.Join("\n", rad.Select(x => $"{x.Name}{(x.At is { } t ? " (" + Local(t).ToString("dd MMM") + ")" : "")}: {x.Impression}"));

        var meds = (await c.QueryAsync<DischargeMedIn>(@"SELECT DrugId, DrugName, Generic, Dose, FrequencyCode, RouteCode, CAST(NULL AS int) AS Days, Instructions AS Remarks
              FROM nur.MedOrder WHERE AdmissionId = @aid AND Status = 'ACTIVE' AND IsStat = 0 AND IsPrn = 0 ORDER BY OrderedAt", new { aid = a.Id })).ToList();
        var v = await c.QuerySingleOrDefaultAsync<(short? Pulse, short? Sys, short? Dia, short? Rr, short? SpO2, decimal? Temp, DateTime At)>(@"SELECT TOP 1 Pulse, BpSystolic, BpDiastolic, RespRate, SpO2, TempF, TakenAt
              FROM nur.Vitals WHERE AdmissionId = @aid ORDER BY TakenAt DESC", new { aid = a.Id });
        string? vitals = null;
        if (v.At != default)
            vitals = string.Join(", ", new[] {
                v.Temp is { } t ? $"Temp {t:0.0} °F" : null, v.Pulse is { } p ? $"Pulse {p}/min" : null, v.Sys is { } s && v.Dia is { } d ? $"BP {s}/{d} mmHg" : null,
                v.Rr is { } r ? $"RR {r}/min" : null, v.SpO2 is { } o ? $"SpO₂ {o}%" : null }.Where(x => x is not null)) + $" ({Local(v.At):dd MMM HH:mm})";
        var investigations = string.Join("\n\n", new[] { labText, radText }.Where(x => !string.IsNullOrWhiteSpace(x)));
        return new
        {
            chiefComplaints = enc.Complaints, history = enc.History, examination = enc.Examination,
            investigations = string.IsNullOrWhiteSpace(investigations) ? null : investigations, vitalsAtDischarge = vitals,
            diagnoses = dx, medicines = meds
        };
    }

    private DateTime Local(DateTime utc) => utc.AddMinutes(_off);

    /* ================================================================ save, finalise, change */

    public async Task<object> SaveAsync(long admissionId, DischargeSave b, bool finalise, int facilityId, string username, bool all)
    {
        await using var c = await _db.OpenAsync();
        var a = await AdmissionAsync(c, null, admissionId, facilityId, username, all);   // the access check reads outside the transaction
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var cur = await c.QuerySingleOrDefaultAsync<(long Id, string Status, int Version)>(
            "SELECT SummaryId, Status, Version FROM emr.DischargeSummary WITH (UPDLOCK) WHERE AdmissionId = @admissionId", new { admissionId }, tx);
        var reason = Clean(b.Reason, 300);
        if (cur.Status == "FINAL" && (reason is null || reason.Length < 5)) throw Invalid("reason", "The summary is final. Say what is changed and why (at least 5 letters).");

        var type = (b.DischargeType ?? "NORMAL").ToUpperInvariant();
        if (!Types.Contains(type)) throw Invalid("dischargeType", "Choose how the patient left");
        var doctorId = b.DoctorId ?? a.DoctorId;
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opd.Doctor WHERE DoctorId = @doctorId AND FacilityId = @facilityId", new { doctorId, facilityId }, tx) == 0)
            throw Invalid("doctorId", "Choose the consultant");
        if (b.FollowUpDoctorId is { } fdid && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opd.Doctor WHERE DoctorId = @fdid AND FacilityId = @facilityId", new { fdid, facilityId }, tx) == 0)
            throw Invalid("followUpDoctorId", "Choose the follow-up doctor");
        var admittedLocal = DateOnly.FromDateTime(Local(a.AdmittedAt));
        if (b.FollowUpDate is { } fu && (fu < admittedLocal || fu > admittedLocal.AddYears(2))) throw Invalid("followUpDate", "The follow-up date is after the admission, within two years");
        if (b.DeathAt is { } dt && (dt < a.AdmittedAt.AddDays(-1) || dt > DateTime.UtcNow.AddMinutes(10))) throw Invalid("deathAt", "The time of death is during the stay");

        var dx = new List<DischargeDxIn>();
        foreach (var x in b.Diagnoses ?? new())
        {
            var desc = Clean(x.Description, 250);
            if (desc is null) continue;
            var kind = (x.Kind ?? "PRIMARY").ToUpperInvariant();
            if (kind is not ("PRIMARY" or "SECONDARY" or "COMORBID")) kind = "SECONDARY";
            var code = Clean(x.IcdCode, 10)?.ToUpperInvariant();
            if (code is not null && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM emr.IcdCode WHERE Code = @code", new { code }, tx) == 0) code = null;
            dx.Add(new DischargeDxIn(code, desc, kind));
        }
        if (dx.Count > 30) throw Invalid("diagnoses", "Up to 30 diagnoses");
        var freqs = (await c.QueryAsync<string>("SELECT Code FROM emr.Frequency", transaction: tx)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var meds = new List<DischargeMedIn>();
        foreach (var m in b.Medicines ?? new())
        {
            var name = Clean(m.DrugName, 150);
            if (name is null) continue;
            if (m.Days is { } d && (d < 1 || d > 365)) throw Invalid("medicines", $"{name}: days are 1 to 365");
            var f = Clean(m.FrequencyCode, 20)?.ToUpperInvariant();
            if (f is not null && !freqs.Contains(f)) throw Invalid("medicines", $"{name}: choose how often from the list");
            int? drug = m.DrugId is { } did && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM emr.Drug WHERE DrugId = @did", new { did }, tx) > 0 ? did : null;
            meds.Add(new DischargeMedIn(drug, name, Clean(m.Generic, 250), Clean(m.Dose, 40), f, Clean(m.RouteCode, 20)?.ToUpperInvariant(), m.Days, Clean(m.Remarks, 200)));
        }
        if (meds.Count > 50) throw Invalid("medicines", "Up to 50 medicines");

        var p = new
        {
            admissionId, facilityId, pid = a.PatientId, doctorId, type,
            cc = Clean(b.ChiefComplaints, 1000), hist = Clean(b.History, 4000), exam = Clean(b.Examination, 2000), course = Clean(b.CourseInHospital, 20000),
            proc = Clean(b.Procedures, 2000), inv = Clean(b.Investigations, 20000), cond = Clean(b.ConditionAtDischarge, 500), vit = Clean(b.VitalsAtDischarge, 300),
            adv = Clean(b.Advice, 2000), ret = Clean(b.WhenToReturn, 1000), fud = b.FollowUpDate?.ToDateTime(TimeOnly.MinValue), fdoc = b.FollowUpDoctorId, fnote = Clean(b.FollowUpNotes, 300),
            refTo = type == "REFERRED" ? Clean(b.ReferredTo, 200) : null, cause = type == "DEATH" ? Clean(b.CauseOfDeath, 500) : null, deathAt = type == "DEATH" ? b.DeathAt : null, by = username
        };
        if (finalise || cur.Status == "FINAL")
        {
            if (dx.Count == 0) throw Invalid("diagnoses", "Give the final diagnosis");
            if (p.course is null) throw Invalid("courseInHospital", "Write the course in hospital");
            if (type == "DEATH") { if (p.cause is null) throw Invalid("causeOfDeath", "Give the cause of death"); if (p.deathAt is null) throw Invalid("deathAt", "Give the time of death"); }
            else if (p.cond is null) throw Invalid("conditionAtDischarge", "Give the condition at discharge");
            if (type == "REFERRED" && p.refTo is null) throw Invalid("referredTo", "Say where the patient is referred");
        }

        long id;
        if (cur.Id == 0)
            id = await c.ExecuteScalarAsync<long>(@"INSERT emr.DischargeSummary (AdmissionId, FacilityId, PatientId, DoctorId, DischargeType, ChiefComplaints, History, Examination, CourseInHospital, Procedures,
                    Investigations, ConditionAtDischarge, VitalsAtDischarge, Advice, WhenToReturn, FollowUpDate, FollowUpDoctorId, FollowUpNotes, ReferredTo, CauseOfDeath, DeathAt, CreatedBy)
                OUTPUT INSERTED.SummaryId VALUES (@admissionId, @facilityId, @pid, @doctorId, @type, @cc, @hist, @exam, @course, @proc, @inv, @cond, @vit, @adv, @ret, @fud, @fdoc, @fnote, @refTo, @cause, @deathAt, @by)", p, tx);
        else
        {
            id = cur.Id;
            await c.ExecuteAsync(@"UPDATE emr.DischargeSummary SET DoctorId = @doctorId, DischargeType = @type, ChiefComplaints = @cc, History = @hist, Examination = @exam, CourseInHospital = @course,
                    Procedures = @proc, Investigations = @inv, ConditionAtDischarge = @cond, VitalsAtDischarge = @vit, Advice = @adv, WhenToReturn = @ret, FollowUpDate = @fud, FollowUpDoctorId = @fdoc,
                    FollowUpNotes = @fnote, ReferredTo = @refTo, CauseOfDeath = @cause, DeathAt = @deathAt, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE AdmissionId = @admissionId", p, tx);
            await c.ExecuteAsync("DELETE emr.DischargeDiagnosis WHERE SummaryId = @id; DELETE emr.DischargeMedicine WHERE SummaryId = @id;", new { id }, tx);
        }
        short n = 0;
        foreach (var x in dx)
            await c.ExecuteAsync("INSERT emr.DischargeDiagnosis (SummaryId, [LineNo], IcdCode, Description, Kind) VALUES (@id, @n, @IcdCode, @Description, @Kind)", new { id, n = ++n, x.IcdCode, x.Description, x.Kind }, tx);
        n = 0;
        foreach (var m in meds)
            await c.ExecuteAsync(@"INSERT emr.DischargeMedicine (SummaryId, [LineNo], DrugId, DrugName, Generic, Dose, FrequencyCode, RouteCode, Days, Remarks)
                VALUES (@id, @n, @DrugId, @DrugName, @Generic, @Dose, @FrequencyCode, @RouteCode, @Days, @Remarks)", new { id, n = ++n, m.DrugId, m.DrugName, m.Generic, m.Dose, m.FrequencyCode, m.RouteCode, Days = (short?)m.Days, m.Remarks }, tx);

        if (finalise || cur.Status == "FINAL")
        {
            await c.ExecuteAsync("UPDATE emr.DischargeSummary SET Status = 'FINAL', Version = Version + 1, FinalisedAt = SYSUTCDATETIME(), FinalisedBy = @by WHERE SummaryId = @id", new { id, by = username }, tx);
            var snap = await LoadAsync(c, tx, admissionId);
            await c.ExecuteAsync("INSERT emr.DischargeSummaryVersion (SummaryId, Version, Snapshot, Reason, DoneBy) VALUES (@id, @v, @json, @reason, @by)",
                new { id, v = snap!.Version, json = JsonSerializer.Serialize(snap), reason = cur.Status == "FINAL" ? reason : null, by = username }, tx);
            await c.ExecuteAsync("INSERT audit.ChangeLog (EntityName, EntityKey, Action, Reason, NewValues, ChangedBy) VALUES ('DischargeSummary', @key, @act, @reason, @json, @by)",
                new { key = a.IpNo, act = cur.Status == "FINAL" ? "U" : "C", reason, json = JsonSerializer.Serialize(new { version = snap.Version, type }), by = username }, tx);
        }
        await tx.CommitAsync();
        await using var c2 = await _db.OpenAsync();
        return (await LoadAsync(c2, null, admissionId))!;
    }

    /// <summary>A finalised version as it was printed.</summary>
    public async Task<object> VersionAsync(long admissionId, int version, int facilityId, string username, bool all)
    {
        await using var c = await _db.OpenAsync();
        await AdmissionAsync(c, null, admissionId, facilityId, username, all);
        var json = await c.ExecuteScalarAsync<string?>(@"SELECT v.Snapshot FROM emr.DischargeSummaryVersion v JOIN emr.DischargeSummary s ON s.SummaryId = v.SummaryId
              WHERE s.AdmissionId = @admissionId AND v.Version = @version", new { admissionId, version }) ?? throw new NotFound("That version is not there");
        return JsonSerializer.Deserialize<DischargeSummaryRow>(json)!;
    }

    /// <summary>Where the summary stands, for the IP bill and the nursing station (no clinical text).</summary>
    public async Task<object> StatusAsync(long admissionId, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var r = await c.QuerySingleOrDefaultAsync(@"SELECT s.Status AS status, s.Version AS version, s.FinalisedAt AS finalisedAt, s.DischargeType AS dischargeType
              FROM emr.DischargeSummary s WHERE s.AdmissionId = @admissionId AND s.FacilityId = @facilityId", new { admissionId, facilityId });
        return r ?? new { status = "NONE" };
    }
}
