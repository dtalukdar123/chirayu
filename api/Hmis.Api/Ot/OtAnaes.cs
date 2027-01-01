using System.Data;
using System.Text.Json;
using Dapper;
using Hmis.Api.Hr;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Ot;

/* ---------------------------------------------------------------- inputs (change 116) */
public sealed record PacInput(long? SurgeryId, string? Uhid, int? AnaesthetistId, List<string>? Comorbidities, string? Medications, string? Allergies, string? PastAnaesthesia,
    string? Habits, string? OtherHistory, decimal? WeightKg, int? HeightCm, int? Pulse, int? Sbp, int? Dbp, int? Spo2, int? Rr, string? Cvs, string? Rs,
    int? Mallampati, string? MouthOpening, string? Thyromental, string? NeckMovement, string? Dentition, bool? DifficultAirway, string? Investigations,
    int? Asa, bool? AsaE, string? PlanType, string? PlanNotes, string? Fitness, string? RiskNotes, int? NpoSolidsHours, int? NpoClearHours,
    string? Premedication, string? Instructions, int? BloodUnits, bool? ConsentTaken, DateOnly? ValidUntil);
public sealed record AnaesDrugInput(DateTime? At, string? Drug, string? Dose, string? Route);
public sealed record AnaesVitalInput(DateTime? At, int? Hr, int? Sbp, int? Dbp, int? Spo2, int? Etco2, decimal? Temp);
public sealed record AnaesInput(string? Technique, string? AirwayDevice, string? TubeSize, string? Position, string? Monitoring, string? RegionalDetails, string? Induction,
    List<AnaesDrugInput>? Drugs, List<AnaesVitalInput>? Vitals, int? CrystalloidMl, int? ColloidMl, int? BloodMl, int? UrineMl, int? BloodLossMl,
    string? Events, string? Reversal, DateTime? ExtubatedAt, string? Condition);
public sealed record RecoveryInInput(DateTime? At);
public sealed record RecoveryObsInput(DateTime? At, int? Hr, int? Sbp, int? Dbp, int? Spo2, int? Rr, int? Pain, int? Activity, int? Respiration, int? Circulation,
    int? Consciousness, int? Saturation, string? Notes);
public sealed record RecoveryOutInput(DateTime? At, string? To, string? Notes);

/// <summary>
/// Anaesthesia (change 116): the pre-anaesthesia check-up (PAC), the anaesthesia record in the theatre and the recovery room.
/// A patient goes into the theatre only with a valid PAC that says fit or fit with risk (an emergency is let through), and
/// leaves recovery for the ward or home only with an Aldrete score of 9 or more.
/// </summary>
public sealed partial class OtService
{
    public static readonly Dictionary<string, string> Comorbid = new()
    {
        ["HTN"] = "Hypertension", ["DM"] = "Diabetes", ["IHD"] = "Heart disease (IHD)", ["VALVE"] = "Valve disease", ["ARRHYTHMIA"] = "Arrhythmia",
        ["ASTHMA"] = "Asthma / COPD", ["OSA"] = "Sleep apnoea", ["CKD"] = "Kidney disease", ["LIVER"] = "Liver disease", ["THYROID"] = "Thyroid disease",
        ["STROKE"] = "Stroke", ["EPILEPSY"] = "Epilepsy", ["BLEEDING"] = "Bleeding disorder / on blood thinners", ["OBESITY"] = "Obesity", ["PREGNANT"] = "Pregnant", ["TB"] = "Tuberculosis"
    };
    public static readonly Dictionary<string, string> Fitnesses = new() { ["FIT"] = "Fit", ["FIT_RISK"] = "Fit, with risk", ["DEFER"] = "Deferred: needs more work-up", ["UNFIT"] = "Unfit" };
    private static readonly string[] MouthOpenings = { "ADEQUATE", "LIMITED" };
    private static readonly string[] Thyromentals = { "OVER6", "UNDER6" };
    private static readonly string[] NeckMovements = { "FULL", "LIMITED" };
    private static readonly string[] Dentitions = { "NORMAL", "LOOSE", "DENTURES", "MISSING", "EDENTULOUS" };
    private static readonly string[] AirwayDevices = { "NONE", "MASK", "LMA", "ETT", "TRACHE" };
    private static readonly string[] Conditions = { "STABLE", "GUARDED", "CRITICAL" };
    private static readonly string[] Destinations = { "WARD", "ICU", "HOME" };
    public const int PacValidDays = 30;

    private static string? Pick(string? v, string[] allowed, string field, string msg)
    {
        v = Clean(v, 20)?.ToUpperInvariant();
        if (v is null) return null;
        return allowed.Contains(v) ? v : throw Invalid(field, msg);
    }
    private static void Range(Dictionary<string, string[]> e, string field, decimal? v, decimal lo, decimal hi, string label)
    { if (v is { } x && (x < lo || x > hi)) e[field] = new[] { $"{label}: {lo} to {hi}" }; }

    /// <summary>The latest PAC that counts for this surgery: the patient's own, made for this surgery or on its own.</summary>
    private const string LatestPac = @"SELECT TOP 1 pc.PacId AS id, pc.PacNo AS no, pc.Fitness AS fitness, pc.ValidUntil AS validUntil, pc.Asa AS asa, pc.AsaE AS asaE,
            pc.PlanType AS planType, pc.DifficultAirway AS difficultAirway, pc.DoneAt AS doneAt, CONCAT('Dr ', d.FullName) AS anaesthetistName,
            CAST(CASE WHEN pc.Fitness IN ('FIT', 'FIT_RISK') AND pc.ValidUntil >= @today THEN 1 ELSE 0 END AS bit) AS valid
          FROM ot.Pac pc JOIN opd.Doctor d ON d.DoctorId = pc.AnaesthetistId
         WHERE pc.PatientId = @pid AND (pc.SurgeryId IS NULL OR pc.SurgeryId = @sid) ORDER BY pc.DoneAt DESC, pc.PacId DESC";

    private sealed class PacState { public long Id { get; set; } public string No { get; set; } = ""; public string Fitness { get; set; } = ""; public DateTime? ValidUntil { get; set; } public bool Valid { get; set; } }

    /// <summary>Why the patient may not go in yet, or null. An emergency needs no PAC.</summary>
    private async Task<string?> PacBlock(SqlConnection c, IDbTransaction? tx, SRow s)
    {
        if (s.Urgency == "EMERGENCY") return null;
        var p = await c.QuerySingleOrDefaultAsync<PacState>(LatestPac, new { pid = s.PatientId, sid = s.Id, today = Today.ToDateTime(TimeOnly.MinValue) }, tx);
        if (p is null) return "There is no pre-anaesthesia check-up (PAC) for this patient. The anaesthetist must see the patient and record the PAC first.";
        if (p.Fitness is "DEFER" or "UNFIT") return $"The last PAC ({p.No}) says {Fitnesses[p.Fitness].ToLowerInvariant()}. A new PAC that says fit is needed.";
        if (!p.Valid) return $"The PAC ({p.No}) ran out on {p.ValidUntil:dd MMM yyyy}. The anaesthetist must review the patient and record a new PAC.";
        return null;
    }

    /* ================================================================ PAC */

    /// <summary>The patient, the surgery (if any), the latest PAC to start from, and the patient's PACs.</summary>
    public async Task<object> PacContextAsync(HrCaller who, long? surgeryId, string? uhid)
    {
        await using var c = await _db.OpenAsync();
        long pid; object? surgery = null;
        if (surgeryId is { } sid)
        {
            surgery = await c.QuerySingleOrDefaultAsync($"SELECT {ListCols}, s.PatientId AS patientId, s.AnaesthetistId AS anaesthetistId, s.Diagnosis AS diagnosis {ListFrom} WHERE s.SurgeryId = @sid AND s.FacilityId = @f",
                new { sid, f = who.FacilityId }) ?? throw new NotFound("No such surgery");
            pid = (long)((dynamic)surgery).patientId;
        }
        else
        {
            var u = Clean(uhid, 30)?.ToUpperInvariant() ?? throw Invalid("uhid", "Enter the patient's UHID");
            pid = await c.ExecuteScalarAsync<long?>("SELECT ISNULL(MergedIntoPatientId, PatientId) FROM pat.Patient WHERE Uhid = @u", new { u }) ?? throw Invalid("uhid", $"No patient has UHID {u}");
        }
        var patient = await c.QuerySingleAsync(@"SELECT PatientId AS id, Uhid AS uhid, CONCAT(FirstName, ' ' + MiddleName, ' ' + LastName) AS name, GenderCode AS gender, DateOfBirth AS dob, Mobile AS mobile
              FROM pat.Patient WHERE PatientId = @pid", new { pid });
        var list = await c.QueryAsync(@"SELECT pc.PacId AS id, pc.PacNo AS no, pc.Fitness AS fitness, pc.ValidUntil AS validUntil, pc.Asa AS asa, pc.AsaE AS asaE, pc.PlanType AS planType,
                pc.DoneAt AS doneAt, pc.DoneBy AS doneBy, CONCAT('Dr ', d.FullName) AS anaesthetistName, s.SurgeryNo AS surgeryNo, s.ProcedureName AS procedureName
              FROM ot.Pac pc JOIN opd.Doctor d ON d.DoctorId = pc.AnaesthetistId LEFT JOIN ot.Surgery s ON s.SurgeryId = pc.SurgeryId
             WHERE pc.PatientId = @pid AND pc.FacilityId = @f ORDER BY pc.DoneAt DESC, pc.PacId DESC", new { pid, f = who.FacilityId });
        var lastId = list.Select(x => (long)x.id).FirstOrDefault();
        return new
        {
            patient, surgery, pacs = list, last = lastId == 0 ? null : await PacOne(c, who.FacilityId, lastId),
            comorbidities = Comorbid.Select(k => new { code = k.Key, name = k.Value }), fitness = Fitnesses.Select(k => new { code = k.Key, name = k.Value }), validDays = PacValidDays
        };
    }

    private static Task<dynamic?> PacOne(SqlConnection c, int f, long id) => c.QuerySingleOrDefaultAsync(@"SELECT pc.PacId AS id, pc.PacNo AS no, pc.SurgeryId AS surgeryId, pc.AnaesthetistId AS anaesthetistId,
            CONCAT('Dr ', d.FullName) AS anaesthetistName, pc.Comorbidities AS comorbidities, pc.Medications AS medications, pc.Allergies AS allergies, pc.PastAnaesthesia AS pastAnaesthesia,
            pc.Habits AS habits, pc.OtherHistory AS otherHistory, pc.WeightKg AS weightKg, pc.HeightCm AS heightCm, pc.Pulse AS pulse, pc.Sbp AS sbp, pc.Dbp AS dbp, pc.Spo2 AS spo2, pc.Rr AS rr,
            pc.Cvs AS cvs, pc.Rs AS rs, pc.Mallampati AS mallampati, pc.MouthOpening AS mouthOpening, pc.Thyromental AS thyromental, pc.NeckMovement AS neckMovement, pc.Dentition AS dentition,
            pc.DifficultAirway AS difficultAirway, pc.Investigations AS investigations, pc.Asa AS asa, pc.AsaE AS asaE, pc.PlanType AS planType, pc.PlanNotes AS planNotes, pc.Fitness AS fitness,
            pc.RiskNotes AS riskNotes, pc.NpoSolidsHours AS npoSolidsHours, pc.NpoClearHours AS npoClearHours, pc.Premedication AS premedication, pc.Instructions AS instructions,
            pc.BloodUnits AS bloodUnits, pc.ConsentTaken AS consentTaken, pc.ValidUntil AS validUntil, pc.DoneAt AS doneAt, pc.DoneBy AS doneBy,
            p.Uhid AS uhid, CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName) AS patientName, s.SurgeryNo AS surgeryNo, s.ProcedureName AS procedureName
          FROM ot.Pac pc JOIN opd.Doctor d ON d.DoctorId = pc.AnaesthetistId JOIN pat.Patient p ON p.PatientId = pc.PatientId LEFT JOIN ot.Surgery s ON s.SurgeryId = pc.SurgeryId
         WHERE pc.PacId = @id AND pc.FacilityId = @f", new { id, f });

    public async Task<object> PacGetAsync(HrCaller who, long id)
    {
        await using var c = await _db.OpenAsync();
        return await PacOne(c, who.FacilityId, id) ?? throw new NotFound("No such PAC");
    }

    public async Task<object> SavePacAsync(HrCaller who, PacInput b)
    {
        var e = new Dictionary<string, string[]>();
        if (b.AnaesthetistId is null) e["anaesthetistId"] = new[] { "Choose the anaesthetist" };
        var co = (b.Comorbidities ?? new()).Select(x => (x ?? "").Trim().ToUpperInvariant()).Where(x => x != "").Distinct().ToList();
        if (co.Any(x => !Comorbid.ContainsKey(x))) e["comorbidities"] = new[] { "Choose the illnesses from the list" };
        Range(e, "weightKg", b.WeightKg, 0.5m, 300, "Weight (kg)");
        Range(e, "heightCm", b.HeightCm, 30, 250, "Height (cm)");
        Range(e, "pulse", b.Pulse, 20, 250, "Pulse");
        Range(e, "sbp", b.Sbp, 50, 280, "Systolic BP");
        Range(e, "dbp", b.Dbp, 20, 180, "Diastolic BP");
        if (b.Sbp is { } sb && b.Dbp is { } db && db >= sb) e["dbp"] = new[] { "The diastolic BP must be below the systolic" };
        Range(e, "spo2", b.Spo2, 50, 100, "SpO2 (%)");
        Range(e, "rr", b.Rr, 4, 60, "Respiratory rate");
        if (b.Mallampati is not (>= 1 and <= 4)) e["mallampati"] = new[] { "Choose the Mallampati class" };
        if (b.Asa is not (>= 1 and <= 6)) e["asa"] = new[] { "Choose the ASA grade" };
        var plan = Clean(b.PlanType, 10)?.ToUpperInvariant();
        if (plan is null || !AnaesTypes.ContainsKey(plan)) e["planType"] = new[] { "Choose the anaesthesia planned" };
        var fit = Clean(b.Fitness, 10)?.ToUpperInvariant();
        if (fit is null || !Fitnesses.ContainsKey(fit)) e["fitness"] = new[] { "Choose the fitness for anaesthesia" };
        var risk = Clean(b.RiskNotes, 1000);
        if (fit is "FIT_RISK" or "DEFER" or "UNFIT" && risk is null) e["riskNotes"] = new[] { fit == "FIT_RISK" ? "Write down the risk explained to the patient" : "Write down why, and what is needed" };
        Range(e, "npoSolidsHours", b.NpoSolidsHours, 0, 24, "Nothing to eat (hours)");
        Range(e, "npoClearHours", b.NpoClearHours, 0, 24, "Clear fluids stop (hours)");
        Range(e, "bloodUnits", b.BloodUnits, 0, 20, "Blood to reserve (units)");
        DateOnly? valid = null;
        if (fit is "FIT" or "FIT_RISK")
        {
            valid = b.ValidUntil ?? Today.AddDays(PacValidDays);
            if (valid < Today || valid > Today.AddDays(90)) e["validUntil"] = new[] { "Valid until: today to 90 days ahead" };
        }
        string? mo = null, tm = null, nm = null, dn = null;
        try
        {
            mo = Pick(b.MouthOpening, MouthOpenings, "mouthOpening", "Choose the mouth opening");
            tm = Pick(b.Thyromental, Thyromentals, "thyromental", "Choose the thyromental distance");
            nm = Pick(b.NeckMovement, NeckMovements, "neckMovement", "Choose the neck movement");
            dn = Pick(b.Dentition, Dentitions, "dentition", "Choose the teeth");
        }
        catch (ValidationFailed v) { foreach (var kv in v.Errors) e[kv.Key] = kv.Value; }
        if (e.Count > 0) throw new ValidationFailed(e);

        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await CheckDoctor(c, tx, who.FacilityId, b.AnaesthetistId, "anaesthetistId");
        long pid; SRow? s = null;
        if (b.SurgeryId is { } sid)
        {
            s = await LoadAsync(c, tx, sid, who.FacilityId, true);
            if (s.Status is "DONE" or "CANCELLED") throw new OpdConflict("This surgery is closed. Record the PAC on its own, for the patient.");
            pid = s.PatientId;
        }
        else
        {
            var u = Clean(b.Uhid, 30)?.ToUpperInvariant() ?? throw Invalid("uhid", "Enter the patient's UHID");
            var p = await c.QuerySingleOrDefaultAsync<(long Id, int FacilityId)>(@"SELECT k.PatientId, k.FacilityId FROM pat.Patient p JOIN pat.Patient k ON k.PatientId = ISNULL(p.MergedIntoPatientId, p.PatientId)
                  WHERE p.Uhid = @u", new { u }, tx);
            if (p.Id == 0) throw Invalid("uhid", $"No patient has UHID {u}");
            if (p.FacilityId != who.FacilityId && !who.Admin) throw new Hmis.Api.Hr.Forbidden("This patient is registered at another hospital.");
            pid = p.Id;
        }
        var no = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, who.FacilityId, "OTPAC");
        var id = await c.ExecuteScalarAsync<long>(@"INSERT ot.Pac (FacilityId, PacNo, PatientId, SurgeryId, AnaesthetistId, Comorbidities, Medications, Allergies, PastAnaesthesia, Habits, OtherHistory,
                WeightKg, HeightCm, Pulse, Sbp, Dbp, Spo2, Rr, Cvs, Rs, Mallampati, MouthOpening, Thyromental, NeckMovement, Dentition, DifficultAirway, Investigations,
                Asa, AsaE, PlanType, PlanNotes, Fitness, RiskNotes, NpoSolidsHours, NpoClearHours, Premedication, Instructions, BloodUnits, ConsentTaken, ValidUntil, DoneBy)
            OUTPUT INSERTED.PacId VALUES (@f, @no, @pid, @sid, @an, @co, @med, @all, @past, @hab, @oth, @wt, @ht, @pulse, @sbp, @dbp, @spo2, @rr, @cvs, @rs, @mp, @mo, @tm, @nm, @dn, @da, @inv,
                @asa, @asaE, @plan, @planNotes, @fit, @risk, @npoS, @npoC, @pre, @ins, @blood, @consent, @valid, @by)",
            new
            {
                f = who.FacilityId, no, pid, sid = b.SurgeryId, an = b.AnaesthetistId, co = co.Count == 0 ? null : string.Join(",", co),
                med = Clean(b.Medications, 1000), all = Clean(b.Allergies, 500), past = Clean(b.PastAnaesthesia, 500), hab = Clean(b.Habits, 300), oth = Clean(b.OtherHistory, 1000),
                wt = b.WeightKg, ht = b.HeightCm, pulse = b.Pulse, sbp = b.Sbp, dbp = b.Dbp, spo2 = b.Spo2, rr = b.Rr, cvs = Clean(b.Cvs, 300), rs = Clean(b.Rs, 300),
                mp = b.Mallampati, mo, tm, nm, dn, da = b.DifficultAirway ?? false, inv = Clean(b.Investigations, 2000),
                asa = b.Asa, asaE = b.AsaE ?? false, plan, planNotes = Clean(b.PlanNotes, 1000), fit, risk,
                npoS = b.NpoSolidsHours, npoC = b.NpoClearHours, pre = Clean(b.Premedication, 1000), ins = Clean(b.Instructions, 1000), blood = b.BloodUnits,
                consent = b.ConsentTaken ?? false, valid = valid?.ToDateTime(TimeOnly.MinValue), by = who.Username
            }, tx);
        if (s is not null)
        {
            // the anaesthetist who saw the patient and the plan go on the surgery when it has none yet
            await c.ExecuteAsync(@"UPDATE ot.Surgery SET AnaesthetistId = ISNULL(AnaesthetistId, @an), AnaesthesiaType = ISNULL(AnaesthesiaType, @plan), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                WHERE SurgeryId = @sid", new { an = b.AnaesthetistId, plan, by = who.Username, sid = s.Id }, tx);
            await Audit(c, tx, s.No, "U", new { what = "PAC", no, fit }, who.Username);
        }
        await tx.CommitAsync();
        return new { id, no, fitness = fit, validUntil = valid };
    }

    /* ================================================================ anaesthesia record */

    public async Task<object> AnaesGetAsync(HrCaller who, long id)
    {
        await using var c = await _db.OpenAsync();
        var s = await LoadAsync(c, null, id, who.FacilityId);
        var pac = await c.QuerySingleOrDefaultAsync(LatestPac, new { pid = s.PatientId, sid = s.Id, today = Today.ToDateTime(TimeOnly.MinValue) });
        var r = await c.QuerySingleOrDefaultAsync(@"SELECT Technique AS technique, AirwayDevice AS airwayDevice, TubeSize AS tubeSize, Position AS position, Monitoring AS monitoring,
                RegionalDetails AS regionalDetails, Induction AS induction, Drugs AS drugs, Vitals AS vitals, CrystalloidMl AS crystalloidMl, ColloidMl AS colloidMl, BloodMl AS bloodMl,
                UrineMl AS urineMl, BloodLossMl AS bloodLossMl, Events AS events, Reversal AS reversal, ExtubatedAt AS extubatedAt, Condition AS condition, SavedAt AS savedAt, SavedBy AS savedBy
              FROM ot.AnaesRecord WHERE SurgeryId = @id", new { id });
        var locked = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ot.Recovery WHERE SurgeryId = @id AND OutAt IS NOT NULL", new { id }) > 0;
        return new { pac, record = r, status = s.Status, urgency = s.Urgency, locked, pacBlock = s.Status is "REQUESTED" or "POSTPONED" or "SCHEDULED" ? await PacBlock(c, null, s) : null };
    }

    public async Task SaveAnaesAsync(HrCaller who, long id, AnaesInput b)
    {
        var e = new Dictionary<string, string[]>();
        var tech = Clean(b.Technique, 10)?.ToUpperInvariant();
        if (tech is null || !AnaesTypes.ContainsKey(tech)) e["technique"] = new[] { "Choose the anaesthesia given" };
        string? dev = null, cond = null;
        try { dev = Pick(b.AirwayDevice, AirwayDevices, "airwayDevice", "Choose the airway"); cond = Pick(b.Condition, Conditions, "condition", "Choose the condition"); }
        catch (ValidationFailed v) { foreach (var kv in v.Errors) e[kv.Key] = kv.Value; }
        if (tech == "GA" && dev is null or "NONE") e["airwayDevice"] = new[] { "Under general anaesthesia, choose the airway used" };
        foreach (var (k, v) in new[] { ("crystalloidMl", b.CrystalloidMl), ("colloidMl", b.ColloidMl), ("bloodMl", b.BloodMl), ("urineMl", b.UrineMl), ("bloodLossMl", b.BloodLossMl) })
            Range(e, k, v, 0, 30000, "Millilitres");
        var nowL = NowLocal.AddMinutes(5);
        var drugs = new List<object>();
        foreach (var (d, i) in (b.Drugs ?? new()).Select((d, i) => (d, i)))
        {
            var name = Clean(d.Drug, 100); var dose = Clean(d.Dose, 40);
            if (name is null && dose is null && d.At is null) continue;
            if (name is null || dose is null) { e[$"drugs.{i}"] = new[] { $"Drug line {i + 1}: give the drug and the dose" }; continue; }
            if (d.At is { } at && at > nowL) { e[$"drugs.{i}"] = new[] { $"Drug line {i + 1}: the time is in the future" }; continue; }
            drugs.Add(new { at = d.At is { } a ? ToUtc(a) : (DateTime?)null, drug = name, dose, route = Clean(d.Route, 20) });
        }
        var vitals = new List<object>();
        foreach (var (v, i) in (b.Vitals ?? new()).Select((v, i) => (v, i)))
        {
            if (v.Hr is null && v.Sbp is null && v.Dbp is null && v.Spo2 is null && v.Etco2 is null && v.Temp is null) continue;
            if (v.At is not { } at) { e[$"vitals.{i}"] = new[] { $"Vitals line {i + 1}: give the time" }; continue; }
            if (at > nowL) { e[$"vitals.{i}"] = new[] { $"Vitals line {i + 1}: the time is in the future" }; continue; }
            var bad = (v.Hr is { } hr && hr is < 20 or > 250) || (v.Sbp is { } sb && sb is < 30 or > 280) || (v.Dbp is { } db && db is < 10 or > 180)
                || (v.Spo2 is { } sp && sp is < 40 or > 100) || (v.Etco2 is { } et && et is < 0 or > 120) || (v.Temp is { } t && t is < 30 or > 43);
            if (bad) { e[$"vitals.{i}"] = new[] { $"Vitals line {i + 1}: a value is out of range" }; continue; }
            vitals.Add(new { at = ToUtc(at), hr = v.Hr, sbp = v.Sbp, dbp = v.Dbp, spo2 = v.Spo2, etco2 = v.Etco2, temp = v.Temp });
        }
        DateTime? ext = null;
        if (b.ExtubatedAt is { } x) { if (x > nowL) e["extubatedAt"] = new[] { "The time is in the future" }; else ext = ToUtc(x); }
        if (e.Count > 0) throw new ValidationFailed(e);

        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var s = await LoadAsync(c, tx, id, who.FacilityId, true);
        if (s.Status is not ("IN_OT" or "DONE")) throw new OpdConflict("The anaesthesia record starts when the patient is in the theatre.");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ot.Recovery WHERE SurgeryId = @id AND OutAt IS NOT NULL", new { id }, tx) > 0)
            throw new OpdConflict("The patient has left recovery, so the anaesthesia record is closed.");
        var p = new
        {
            id, tech, dev, tube = Clean(b.TubeSize, 20), pos = Clean(b.Position, 20), mon = Clean(b.Monitoring, 200), reg = Clean(b.RegionalDetails, 500), ind = Clean(b.Induction, 1000),
            drugs = JsonSerializer.Serialize(drugs), vitals = JsonSerializer.Serialize(vitals), cry = b.CrystalloidMl, col = b.ColloidMl, blood = b.BloodMl, urine = b.UrineMl, loss = b.BloodLossMl,
            ev = Clean(b.Events, 2000), rev = Clean(b.Reversal, 500), ext, cond, by = who.Username
        };
        await c.ExecuteAsync(@"MERGE ot.AnaesRecord AS t USING (SELECT @id AS SurgeryId) s ON t.SurgeryId = s.SurgeryId
            WHEN MATCHED THEN UPDATE SET Technique = @tech, AirwayDevice = @dev, TubeSize = @tube, Position = @pos, Monitoring = @mon, RegionalDetails = @reg, Induction = @ind,
                Drugs = @drugs, Vitals = @vitals, CrystalloidMl = @cry, ColloidMl = @col, BloodMl = @blood, UrineMl = @urine, BloodLossMl = @loss, Events = @ev, Reversal = @rev,
                ExtubatedAt = @ext, Condition = @cond, SavedAt = SYSUTCDATETIME(), SavedBy = @by
            WHEN NOT MATCHED THEN INSERT (SurgeryId, Technique, AirwayDevice, TubeSize, Position, Monitoring, RegionalDetails, Induction, Drugs, Vitals, CrystalloidMl, ColloidMl, BloodMl,
                UrineMl, BloodLossMl, Events, Reversal, ExtubatedAt, Condition, SavedBy)
              VALUES (@id, @tech, @dev, @tube, @pos, @mon, @reg, @ind, @drugs, @vitals, @cry, @col, @blood, @urine, @loss, @ev, @rev, @ext, @cond, @by);", p, tx);
        await c.ExecuteAsync("UPDATE ot.Surgery SET AnaesthesiaType = @tech, BloodLossMl = ISNULL(@loss, BloodLossMl), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE SurgeryId = @id",
            new { tech, loss = b.BloodLossMl, by = who.Username, id }, tx);
        await Audit(c, tx, s.No, "U", new { what = "Anaesthesia record", tech }, who.Username);
        await tx.CommitAsync();
    }

    /* ================================================================ recovery room */

    private sealed class RecState { public DateTime InAt { get; set; } public DateTime? OutAt { get; set; } }

    public static int Aldrete(int act, int resp, int circ, int cons, int sat) => act + resp + circ + cons + sat;

    public async Task<object> RecoveryGetAsync(HrCaller who, long id)
    {
        await using var c = await _db.OpenAsync();
        var s = await LoadAsync(c, null, id, who.FacilityId);
        var r = await c.QuerySingleOrDefaultAsync(@"SELECT InAt AS inAt, InBy AS inBy, OutAt AS outAt, OutBy AS outBy, DischargeTo AS dischargeTo, Notes AS notes FROM ot.Recovery WHERE SurgeryId = @id", new { id });
        var obs = await c.QueryAsync(@"SELECT ObsId AS id, ObsAt AS at, Hr AS hr, Sbp AS sbp, Dbp AS dbp, Spo2 AS spo2, Rr AS rr, Pain AS pain, Activity AS activity, Respiration AS respiration,
                Circulation AS circulation, Consciousness AS consciousness, Saturation AS saturation, Aldrete AS aldrete, Notes AS notes, CreatedBy AS createdBy
              FROM ot.RecoveryObs WHERE SurgeryId = @id ORDER BY ObsAt, ObsId", new { id });
        var baseline = await c.QuerySingleOrDefaultAsync<int?>(@"SELECT TOP 1 pc.Sbp FROM ot.Pac pc WHERE pc.PatientId = @pid AND (pc.SurgeryId IS NULL OR pc.SurgeryId = @id) ORDER BY pc.DoneAt DESC, pc.PacId DESC",
            new { pid = s.PatientId, id });
        return new { status = s.Status, outOfTheatreAt = s.OutAt, recovery = r, obs, baselineSbp = baseline };
    }

    public async Task RecoveryInAsync(HrCaller who, long id, RecoveryInInput b)
    {
        var at = b.At is { } l ? ToUtc(l) : DateTime.UtcNow;
        if (at > DateTime.UtcNow.AddMinutes(5)) throw Invalid("at", "The time is in the future");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var s = await LoadAsync(c, tx, id, who.FacilityId, true);
        if (s.Status != "DONE") throw new OpdConflict("The patient comes to recovery after leaving the theatre. Record the time out of the theatre first.");
        if (s.OutAt is { } o && at < o.AddMinutes(-1)) throw Invalid("at", "The time in recovery is before the patient left the theatre");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ot.Recovery WHERE SurgeryId = @id", new { id }, tx) > 0) throw new OpdConflict("The patient is already in recovery.");
        await c.ExecuteAsync("INSERT ot.Recovery (SurgeryId, InAt, InBy) VALUES (@id, @at, @by)", new { id, at, by = who.Username }, tx);
        await Audit(c, tx, s.No, "U", new { what = "Into recovery", at }, who.Username);
        await tx.CommitAsync();
    }

    public async Task<object> RecoveryObsAsync(HrCaller who, long id, RecoveryObsInput b)
    {
        var e = new Dictionary<string, string[]>();
        foreach (var (k, v, lab) in new[] { ("activity", b.Activity, "Activity"), ("respiration", b.Respiration, "Breathing"), ("circulation", b.Circulation, "Circulation"),
                     ("consciousness", b.Consciousness, "Consciousness"), ("saturation", b.Saturation, "Oxygen saturation") })
            if (v is not (>= 0 and <= 2)) e[k] = new[] { $"{lab}: choose 0, 1 or 2" };
        Range(e, "hr", b.Hr, 20, 250, "Pulse");
        Range(e, "sbp", b.Sbp, 30, 280, "Systolic BP");
        Range(e, "dbp", b.Dbp, 10, 180, "Diastolic BP");
        Range(e, "spo2", b.Spo2, 40, 100, "SpO2 (%)");
        Range(e, "rr", b.Rr, 2, 60, "Respiratory rate");
        Range(e, "pain", b.Pain, 0, 10, "Pain score");
        var at = b.At is { } l ? ToUtc(l) : DateTime.UtcNow;
        if (at > DateTime.UtcNow.AddMinutes(5)) e["at"] = new[] { "The time is in the future" };
        if (e.Count > 0) throw new ValidationFailed(e);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await LoadAsync(c, tx, id, who.FacilityId, true);
        var r = await c.QuerySingleOrDefaultAsync<RecState>("SELECT InAt, OutAt FROM ot.Recovery WITH (UPDLOCK) WHERE SurgeryId = @id", new { id }, tx)
            ?? throw new OpdConflict("The patient is not in recovery yet.");
        if (r.OutAt is not null) throw new OpdConflict("The patient has left recovery.");
        if (at < r.InAt.AddMinutes(-1)) throw Invalid("at", "The time is before the patient came to recovery");
        var score = Aldrete(b.Activity!.Value, b.Respiration!.Value, b.Circulation!.Value, b.Consciousness!.Value, b.Saturation!.Value);
        await c.ExecuteAsync(@"INSERT ot.RecoveryObs (SurgeryId, ObsAt, Hr, Sbp, Dbp, Spo2, Rr, Pain, Activity, Respiration, Circulation, Consciousness, Saturation, Aldrete, Notes, CreatedBy)
            VALUES (@id, @at, @hr, @sbp, @dbp, @spo2, @rr, @pain, @act, @resp, @circ, @cons, @sat, @score, @notes, @by)",
            new { id, at, hr = b.Hr, sbp = b.Sbp, dbp = b.Dbp, spo2 = b.Spo2, rr = b.Rr, pain = b.Pain, act = b.Activity, resp = b.Respiration, circ = b.Circulation,
                  cons = b.Consciousness, sat = b.Saturation, score, notes = Clean(b.Notes, 500), by = who.Username }, tx);
        await tx.CommitAsync();
        return new { aldrete = score };
    }

    public async Task RecoveryOutAsync(HrCaller who, long id, RecoveryOutInput b)
    {
        var to = Clean(b.To, 10)?.ToUpperInvariant();
        if (to is null || !Destinations.Contains(to)) throw Invalid("to", "Choose where the patient goes: ward, ICU or home");
        var at = b.At is { } l ? ToUtc(l) : DateTime.UtcNow;
        if (at > DateTime.UtcNow.AddMinutes(5)) throw Invalid("at", "The time is in the future");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var s = await LoadAsync(c, tx, id, who.FacilityId, true);
        var r = await c.QuerySingleOrDefaultAsync<RecState>("SELECT InAt, OutAt FROM ot.Recovery WITH (UPDLOCK) WHERE SurgeryId = @id", new { id }, tx)
            ?? throw new OpdConflict("The patient is not in recovery.");
        if (r.OutAt is not null) throw new OpdConflict("The patient has already left recovery.");
        if (at < r.InAt) throw Invalid("at", "The time out is before the time in");
        var last = await c.QuerySingleOrDefaultAsync<int?>("SELECT TOP 1 Aldrete FROM ot.RecoveryObs WHERE SurgeryId = @id ORDER BY ObsAt DESC, ObsId DESC", new { id }, tx);
        if (to != "ICU")
        {
            if (last is null) throw new OpdConflict("Record at least one set of observations with the Aldrete score before the patient leaves recovery.");
            if (last < 9) throw new OpdConflict($"The last Aldrete score is {last}. The patient leaves recovery for the {(to == "HOME" ? "home" : "ward")} only at 9 or more. Keep observing, or send the patient to the ICU.");
        }
        var notes = Clean(b.Notes, 1000);
        if (to == "ICU" && notes is null) throw Invalid("notes", "Write down why the patient goes to the ICU");
        await c.ExecuteAsync("UPDATE ot.Recovery SET OutAt = @at, OutBy = @by, DischargeTo = @to, Notes = @notes WHERE SurgeryId = @id", new { at, by = who.Username, to, notes, id }, tx);
        await Audit(c, tx, s.No, "U", new { what = "Out of recovery", to, aldrete = last }, who.Username);
        await tx.CommitAsync();
    }
}
