using System.Data;
using System.Text.Json;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Emr;

/// <summary>
/// Doctor workbench: the OPD worklist, the consultation note (complaints, history, examination, vitals, diagnosis),
/// the prescription, orders (billed at the OP bill counter), referrals, follow-up, medical certificates and templates.
/// One note per OPD visit. It is saved as a draft while the doctor works and becomes final when the consultation is finished.
/// </summary>
public sealed class EmrService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] CertKinds = { "SICK", "FITNESS", "ATTEND", "GENERAL" };
    private readonly Db _db;
    private readonly int _utcOffsetMinutes;

    public EmrService(Db db, IConfiguration cfg)
    {
        _db = db;
        _utcOffsetMinutes = cfg.GetValue("Hospital:UtcOffsetMinutes", 330);
    }

    private DateTime LocalNow => DateTime.UtcNow.AddMinutes(_utcOffsetMinutes);
    private DateOnly Today => DateOnly.FromDateTime(LocalNow);
    private string FinancialYear { get { var n = LocalNow; var s = n.Month >= 4 ? n.Year : n.Year - 1; return $"{s % 100:D2}-{(s + 1) % 100:D2}"; } }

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

    private static async Task<int> NextNumber(SqlConnection c, IDbTransaction tx, int facilityId, string kind, string period)
    {
        var p = new DynamicParameters();
        p.Add("@FacilityId", facilityId);
        p.Add("@Kind", kind);
        p.Add("@Period", period);
        p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
        await c.ExecuteAsync("bill.usp_NextNumber", p, tx, commandType: CommandType.StoredProcedure);
        return p.Get<int>("@Number");
    }

    /// <summary>The doctor record linked to this login (Doctors master › login), if any.</summary>
    private static Task<MyDoctor?> MeAsync(SqlConnection c, IDbTransaction? tx, string username) =>
        c.QuerySingleOrDefaultAsync<MyDoctor>(@"SELECT TOP 1 d.DoctorId AS Id, d.FullName AS Name, d.DepartmentId, dep.Name AS DepartmentName
              FROM opd.Doctor d JOIN sec.AppUser u ON u.UserId = d.UserId JOIN core.Department dep ON dep.DepartmentId = d.DepartmentId
             WHERE u.Username = @username AND d.IsActive = 1", new { username }, tx);

    public async Task<MyDoctor?> MeAsync(string username)
    {
        await using var c = await _db.OpenAsync();
        return await MeAsync(c, null, username);
    }

    // ================================================================== worklist

    private const string ReferralSql = @"
        SELECT r.ReferralId, r.EncounterId, r.ToDepartmentId, dep.Name AS ToDepartmentName, r.ToDoctorId, td.FullName AS ToDoctorName, r.ExternalTo,
               r.Priority, r.Reason, r.Status, r.FromDoctorId, fd.FullName AS FromDoctorName, r.CreatedAt,
               p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName, p.GenderCode AS Gender, p.DateOfBirth AS Dob, p.Mobile
          FROM emr.Referral r
          JOIN opd.Doctor fd ON fd.DoctorId = r.FromDoctorId
          JOIN pat.Patient p ON p.PatientId = r.PatientId
          LEFT JOIN core.Department dep ON dep.DepartmentId = r.ToDepartmentId
          LEFT JOIN opd.Doctor td ON td.DoctorId = r.ToDoctorId";

    /// <summary>The day's OPD visits for a doctor (the signed-in doctor unless another is chosen), and open referrals to that doctor.</summary>
    public async Task<Worklist> WorklistAsync(int facilityId, DateOnly? date, int? doctorId, string username, bool allDoctors = true)
    {
        await using var c = await _db.OpenAsync();
        var me = await MeAsync(c, null, username);
        var day = date ?? Today;
        var docId = doctorId ?? me?.Id;
        if (docId is { } want && !allDoctors && !(await DoctorAccessService.ScopeAsync(c, username, false)).Allows(want))
            throw new OpdConflict("You may not see this doctor's patients. Ask the administrator to give you access (Masters › Doctor workbench access).");
        var w = new Worklist { Date = day, Me = me, DoctorId = docId };
        if (docId is null) return w;
        var rows = await c.QueryAsync<WorklistRow>(@"
            SELECT v.VisitId, v.VisitNo, v.VisitDate, v.TokenNo, v.DoctorId, d.FullName AS DoctorName, p.Uhid,
                   CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName, p.GenderCode AS Gender, p.DateOfBirth AS Dob, p.Mobile, p.IsVip,
                   v.VisitType, v.VisitCategory, v.Status, v.BillStatus, a.StartTime AS AppointmentStart, v.ArrivedAt, v.CalledAt, v.StartedAt, v.CompletedAt,
                   e.Status AS NoteStatus, pc.Allergies,
                   (SELECT TOP 1 x.Description FROM emr.EncounterDiagnosis x WHERE x.EncounterId = e.EncounterId ORDER BY x.[LineNo]) AS Diagnosis,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM emr.Referral r WHERE r.PatientId = v.PatientId AND r.Status = 'OPEN'
                        AND (r.ToDoctorId = v.DoctorId OR (r.ToDoctorId IS NULL AND r.ToDepartmentId = v.DepartmentId))) THEN 1 ELSE 0 END AS bit) AS Referred
              FROM opd.Visit v
              JOIN pat.Patient p ON p.PatientId = v.PatientId
              JOIN opd.Doctor d ON d.DoctorId = v.DoctorId
              LEFT JOIN opd.Appointment a ON a.AppointmentId = v.AppointmentId
              LEFT JOIN emr.Encounter e ON e.VisitId = v.VisitId
              LEFT JOIN emr.PatientClinical pc ON pc.PatientId = v.PatientId
             WHERE v.FacilityId = @facilityId AND v.VisitDate = @day AND v.DoctorId = @docId AND v.Status <> 'CANCELLED'
             ORDER BY v.TokenNo", new { facilityId, day, docId });
        w.Visits = rows.Select(r => new WorklistVisit
        {
            VisitId = r.VisitId, VisitNo = r.VisitNo, VisitDate = r.VisitDate, TokenNo = r.TokenNo, DoctorId = r.DoctorId, DoctorName = r.DoctorName,
            Uhid = r.Uhid, PatientName = r.PatientName, Gender = r.Gender, Dob = r.Dob, Mobile = r.Mobile, IsVip = r.IsVip,
            VisitType = r.VisitType, VisitCategory = r.VisitCategory, Status = r.Status, BillStatus = r.BillStatus, AppointmentTime = r.AppointmentStart?.ToString(@"hh\:mm"),
            ArrivedAt = r.ArrivedAt, CalledAt = r.CalledAt, StartedAt = r.StartedAt, CompletedAt = r.CompletedAt,
            NoteStatus = r.NoteStatus, Allergies = r.Allergies, Diagnosis = r.Diagnosis, Referred = r.Referred
        }).ToList();
        var deptId = await c.ExecuteScalarAsync<int>("SELECT DepartmentId FROM opd.Doctor WHERE DoctorId = @docId", new { docId });
        w.Referrals = (await c.QueryAsync<ReferralDto>(ReferralSql + @"
             WHERE r.Status = 'OPEN' AND (r.ToDoctorId = @docId OR (r.ToDoctorId IS NULL AND r.ToDepartmentId = @deptId))
             ORDER BY CASE r.Priority WHEN 'URGENT' THEN 0 ELSE 1 END, r.CreatedAt", new { docId, deptId })).ToList();
        return w;
    }

    // ================================================================== consultation

    private const string HeadSql = @"
        SELECT v.VisitId, v.VisitNo, v.VisitDate, v.TokenNo, v.VisitType, v.Status AS VisitStatus, v.BillStatus, v.FacilityId, v.PatientId,
               v.DoctorId, d.FullName AS DoctorName, d.Qualification AS DoctorQualification, d.Designation AS DoctorDesignation, d.RegistrationNo AS DoctorRegistrationNo,
               v.DepartmentId, dep.Name AS DepartmentName,
               p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName, p.GenderCode AS Gender, p.DateOfBirth AS Dob, p.Mobile,
               p.BloodGroupCode AS BloodGroup, p.IsVip, py.Name AS PayerName, pc.Allergies, pc.AllergyCodes, pc.ChronicConditions,
               e.EncounterId, e.Status, CAST(e.RowVer AS bigint) AS Version, e.Complaints, e.History, e.Examination, e.Impression, e.ClinicalNotes, e.Advice,
               e.TempF, e.Pulse, e.RespRate, e.BpSystolic, e.BpDiastolic, e.SpO2, e.WeightKg, e.HeightCm, e.FollowUpDays, e.FollowUpDate, e.FollowUpNote,
               e.AmendCount, e.CreatedAt, e.CreatedBy, e.UpdatedAt, e.UpdatedBy, e.FinalisedAt, e.FinalisedBy
          FROM opd.Visit v
          JOIN opd.Doctor d ON d.DoctorId = v.DoctorId
          JOIN core.Department dep ON dep.DepartmentId = v.DepartmentId
          JOIN pat.Patient p ON p.PatientId = v.PatientId
          LEFT JOIN emr.PatientClinical pc ON pc.PatientId = v.PatientId
          LEFT JOIN emr.Encounter e ON e.VisitId = v.VisitId
          OUTER APPLY (SELECT TOP 1 x.PayerId FROM pat.PatientPayer x WHERE x.PatientId = p.PatientId AND x.IsActive = 1 ORDER BY x.IsDefault DESC, x.PatientPayerId DESC) pp
          LEFT JOIN core.Payer py ON py.PayerId = pp.PayerId
         WHERE v.VisitId = @visitId";

    private const string MedSql = @"
        SELECT m.EncounterId, m.DrugId, m.DrugName, m.Generic, m.Dose, m.FrequencyCode AS Frequency, f.Name AS FrequencyName, f.Pattern, m.RouteCode AS Route,
               m.Days, m.Qty, m.InstructionCode AS Instruction, m.Remarks, m.AllergyOverride
          FROM emr.EncounterMedicine m LEFT JOIN emr.Frequency f ON f.Code = m.FrequencyCode";

    private static MedicineDto ToDto(MedRow m) => new()
    {
        DrugId = m.DrugId, DrugName = m.DrugName, Generic = m.Generic, Dose = m.Dose, Frequency = m.Frequency, FrequencyName = m.FrequencyName,
        Pattern = m.Pattern, Route = m.Route, Days = m.Days, Qty = m.Qty, Instruction = m.Instruction, Remarks = m.Remarks, AllergyOverride = m.AllergyOverride
    };
    private static DiagnosisDto ToDto(DiagRow d) => new() { IcdCode = d.IcdCode, Description = d.Description, Kind = d.Kind, Remarks = d.Remarks };

    private static async Task<EncounterHead> LoadHead(SqlConnection c, IDbTransaction? tx, long visitId, int facilityId)
    {
        var h = await c.QuerySingleOrDefaultAsync<EncounterHead>(HeadSql, new { visitId }, tx) ?? throw new NotFound("Visit not found");
        if (h.FacilityId != facilityId) throw new NotFound("Visit not found");
        return h;
    }

    private static async Task<EncounterDto> LoadEncounter(SqlConnection c, IDbTransaction? tx, long visitId, int facilityId)
    {
        var h = await LoadHead(c, tx, visitId, facilityId);
        var e = new EncounterDto
        {
            VisitId = h.VisitId, VisitNo = h.VisitNo, VisitDate = h.VisitDate, TokenNo = h.TokenNo, VisitType = h.VisitType, VisitStatus = h.VisitStatus,
            BillStatus = h.BillStatus, DoctorId = h.DoctorId, DoctorName = h.DoctorName, DoctorQualification = h.DoctorQualification,
            DoctorDesignation = h.DoctorDesignation, DoctorRegistrationNo = h.DoctorRegistrationNo, DepartmentId = h.DepartmentId, DepartmentName = h.DepartmentName,
            Uhid = h.Uhid, PatientName = h.PatientName, Gender = h.Gender, Dob = h.Dob, Mobile = h.Mobile, BloodGroup = h.BloodGroup, IsVip = h.IsVip,
            PayerName = h.PayerName, Allergies = h.Allergies, AllergyCodes = Allergy.Codes(h.AllergyCodes), ChronicConditions = h.ChronicConditions,
            EncounterId = h.EncounterId, Status = h.Status ?? "NEW", Version = h.Version,
            Complaints = h.Complaints, History = h.History, Examination = h.Examination, Impression = h.Impression, ClinicalNotes = h.ClinicalNotes, Advice = h.Advice,
            TempF = h.TempF, Pulse = h.Pulse, RespRate = h.RespRate, BpSystolic = h.BpSystolic, BpDiastolic = h.BpDiastolic, SpO2 = h.SpO2,
            WeightKg = h.WeightKg, HeightCm = h.HeightCm, FollowUpDays = h.FollowUpDays, FollowUpDate = h.FollowUpDate, FollowUpNote = h.FollowUpNote,
            AmendCount = h.AmendCount, CreatedAt = h.CreatedAt, CreatedBy = h.CreatedBy, UpdatedAt = h.UpdatedAt, UpdatedBy = h.UpdatedBy,
            FinalisedAt = h.FinalisedAt, FinalisedBy = h.FinalisedBy
        };
        if (h.EncounterId is { } eid)
        {
            e.Diagnoses = (await c.QueryAsync<DiagRow>("SELECT EncounterId, IcdCode, Description, Kind, Remarks FROM emr.EncounterDiagnosis WHERE EncounterId = @eid ORDER BY [LineNo]",
                new { eid }, tx)).Select(ToDto).ToList();
            e.Medicines = (await c.QueryAsync<MedRow>(MedSql + " WHERE m.EncounterId = @eid ORDER BY m.[LineNo]", new { eid }, tx)).Select(ToDto).ToList();
            e.Orders = (await c.QueryAsync<OrderDto>(@"SELECT o.OrderId, o.ServiceId, s.Code AS ServiceCode, o.ServiceName, o.GroupCode, CAST(o.Qty AS int) AS Qty, o.Priority, o.Remarks,
                       o.Status, b.BillNo, o.OrderedAt, o.OrderedBy
                  FROM emr.EncounterOrder o JOIN bill.Service s ON s.ServiceId = o.ServiceId LEFT JOIN bill.Bill b ON b.BillId = o.BillId
                 WHERE o.EncounterId = @eid AND o.Status <> 'CANCELLED' ORDER BY o.OrderId", new { eid }, tx)).ToList();
            e.Referrals = (await c.QueryAsync<ReferralDto>(ReferralSql + " WHERE r.EncounterId = @eid AND r.Status <> 'CANCELLED' ORDER BY r.ReferralId", new { eid }, tx)).ToList();
        }
        e.ReferredIn = (await c.QueryAsync<ReferralDto>(ReferralSql + @"
             WHERE r.PatientId = @pid AND (r.Status = 'OPEN' OR r.SeenVisitId = @visitId) AND (@eid IS NULL OR r.EncounterId <> @eid)
               AND (r.ToDoctorId = @doc OR (r.ToDoctorId IS NULL AND r.ToDepartmentId = @dep))
             ORDER BY r.CreatedAt DESC", new { pid = h.PatientId, visitId, eid = h.EncounterId, doc = h.DoctorId, dep = h.DepartmentId }, tx)).ToList();
        return e;
    }

    /// <summary>Refuses a visit of a doctor whose patients this login may not see (change 075).</summary>
    public async Task EnsureVisitAsync(long visitId, int facilityId, string username, bool allDoctors)
    {
        if (allDoctors) return;
        await using var c = await _db.OpenAsync();
        await DoctorAccessService.EnsureVisitAsync(c, visitId, facilityId, username, false);
    }

    public async Task<EncounterDto> EncounterAsync(long visitId, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await LoadEncounter(c, null, visitId, facilityId);
    }

    private static void Range(Dictionary<string, string[]> err, string field, decimal? v, decimal min, decimal max, string label)
    {
        if (v is { } x && (x < min || x > max)) err[field] = new[] { $"{label} should be between {min} and {max}" };
    }

    /// <summary>Saves the note as a draft (finish = false) or finishes the consultation (finish = true).</summary>
    public async Task<EncounterDto> SaveEncounterAsync(long visitId, EncounterEdit b, bool finish, int facilityId, string by)
    {
        // ---------- checks that need no database
        var err = new Dictionary<string, string[]>();
        Range(err, "tempF", b.TempF, 90, 110, "Temperature (°F)");
        Range(err, "pulse", b.Pulse, 20, 250, "Pulse");
        Range(err, "respRate", b.RespRate, 4, 80, "Respiratory rate");
        Range(err, "bpSystolic", b.BpSystolic, 50, 260, "Systolic BP");
        Range(err, "bpDiastolic", b.BpDiastolic, 30, 160, "Diastolic BP");
        Range(err, "spO2", b.SpO2, 50, 100, "SpO2");
        Range(err, "weightKg", b.WeightKg, 0.3m, 350, "Weight (kg)");
        Range(err, "heightCm", b.HeightCm, 25, 250, "Height (cm)");
        if ((b.BpSystolic is null) != (b.BpDiastolic is null)) err["bpSystolic"] = new[] { "Enter both BP numbers (systolic / diastolic)" };
        else if (b.BpSystolic is { } sy && b.BpDiastolic is { } di && di >= sy) err["bpDiastolic"] = new[] { "Diastolic BP must be lower than systolic" };
        if (b.FollowUpDays is { } fd && (fd < 1 || fd > 365)) err["followUpDays"] = new[] { "Follow-up is 1 to 365 days" };
        var diags = b.Diagnoses ?? new(); var meds = b.Medicines ?? new(); var orders = b.Orders ?? new(); var refs = b.Referrals ?? new();
        if (diags.Count > 20) err["diagnoses"] = new[] { "Up to 20 diagnoses" };
        if (meds.Count > 40) err["medicines"] = new[] { "Up to 40 medicines on one prescription" };
        if (orders.Count > 60) err["orders"] = new[] { "Up to 60 orders" };
        if (refs.Count > 5) err["referrals"] = new[] { "Up to 5 referrals" };
        for (var i = 0; i < diags.Count; i++)
        {
            if (Clean(diags[i].Description, 250) is null && Clean(diags[i].IcdCode, 10) is null) err["diagnoses"] = new[] { $"Diagnosis {i + 1}: write the diagnosis or pick an ICD code" };
            var k = (diags[i].Kind ?? "PROVISIONAL").Trim().ToUpperInvariant();
            if (k is not ("PROVISIONAL" or "FINAL")) err["diagnoses"] = new[] { $"Diagnosis {i + 1}: provisional or final" };
        }
        for (var i = 0; i < meds.Count; i++)
        {
            var m = meds[i];
            if (Clean(m.DrugName, 150) is null && m.DrugId is null) err["medicines"] = new[] { $"Medicine {i + 1}: choose or write the medicine" };
            if (m.Days is { } d && (d < 1 || d > 365)) err["medicines"] = new[] { $"Medicine {i + 1}: days must be 1 to 365" };
            if (m.Qty is { } q && (q < 0 || q > 9999)) err["medicines"] = new[] { $"Medicine {i + 1}: check the quantity" };
        }
        for (var i = 0; i < orders.Count; i++)
        {
            if (orders[i].OrderId is null && orders[i].ServiceId is null) err["orders"] = new[] { $"Order {i + 1}: choose the test or service" };
            if (orders[i].Qty is { } q && (q < 1 || q > 99)) err["orders"] = new[] { $"Order {i + 1}: quantity 1 to 99" };
            var pr = (orders[i].Priority ?? "ROUTINE").Trim().ToUpperInvariant();
            if (pr is not ("ROUTINE" or "URGENT")) err["orders"] = new[] { $"Order {i + 1}: routine or urgent" };
        }
        for (var i = 0; i < refs.Count; i++)
        {
            var r = refs[i];
            if (r.ReferralId is not null) continue;
            if (r.ToDepartmentId is null && r.ToDoctorId is null && Clean(r.ExternalTo, 150) is null) err["referrals"] = new[] { $"Referral {i + 1}: choose the department or doctor, or write where to" };
            if ((Clean(r.Reason, 500) ?? "").Length < 3) err["referrals"] = new[] { $"Referral {i + 1}: write the reason" };
        }
        if (err.Count > 0) throw new ValidationFailed(err);

        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var h = await LoadHead(c, tx, visitId, facilityId);
        if (h.VisitStatus == "CANCELLED") throw new OpdConflict("This visit was cancelled");
        if (h.Status == "FINAL") throw new OpdConflict("This consultation is finished. Use Amend to change it.");
        if (h.EncounterId is not null && b.Version != h.Version)
            throw new OpdConflict($"{h.UpdatedBy ?? h.CreatedBy} saved this note just now. Reload the note, then make your change again.");

        // ---------- checks against the masters
        var icds = diags.Select(d => Clean(d.IcdCode, 10)?.ToUpperInvariant()).Where(x => x is not null).Distinct().ToArray();
        var icdNames = icds.Length == 0 ? new Dictionary<string, string>() :
            (await c.QueryAsync<IcdDto>("SELECT Code, Description FROM emr.IcdCode WHERE Code IN @icds", new { icds }, tx)).ToDictionary(x => x.Code, x => x.Description, StringComparer.OrdinalIgnoreCase);
        var badIcd = icds.FirstOrDefault(x => !icdNames.ContainsKey(x!));
        if (badIcd is not null) throw Invalid("diagnoses", $"ICD code {badIcd} is not in the list. Pick it from the search, or write the diagnosis without a code.");

        var freqs = (await c.QueryAsync<string>("SELECT Code FROM emr.Frequency WHERE IsActive = 1", transaction: tx)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lookups = (await c.QueryAsync<(string Type, string Code)>("SELECT TypeCode, Code FROM core.LookupValue WHERE TypeCode IN ('MED_ROUTE', 'MED_INSTR') AND IsActive = 1", transaction: tx))
            .Select(x => x.Type + "|" + x.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var drugIds = meds.Where(m => m.DrugId is not null).Select(m => m.DrugId!.Value).Distinct().ToArray();
        var drugs = drugIds.Length == 0 ? new Dictionary<int, DrugDto>() :
            (await c.QueryAsync<DrugDto>("SELECT DrugId AS Id, Code, Name, Generic, IsActive AS Active FROM emr.Drug WHERE DrugId IN @drugIds", new { drugIds }, tx)).ToDictionary(x => x.Id);
        for (var i = 0; i < meds.Count; i++)
        {
            var m = meds[i];
            if (m.DrugId is { } did && !drugs.ContainsKey(did)) throw Invalid("medicines", $"Medicine {i + 1} is not in the drug list any more");
            var f = Clean(m.Frequency, 20);
            if (f is not null && !freqs.Contains(f)) throw Invalid("medicines", $"Medicine {i + 1}: choose how often from the list");
            var ro = Clean(m.Route, 20);
            if (ro is not null && !lookups.Contains("MED_ROUTE|" + ro)) throw Invalid("medicines", $"Medicine {i + 1}: choose the route from the list");
            var ins = Clean(m.Instruction, 20);
            if (ins is not null && !lookups.Contains("MED_INSTR|" + ins)) throw Invalid("medicines", $"Medicine {i + 1}: choose the instruction from the list");
        }

        // ---------- drug allergy: a medicine of a class the patient is allergic to needs the doctor's reason
        var allergens = await Allergy.LoadAsync(c, tx);
        var known = allergens.Select(a => a.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allergyText = Clean(b.Allergies, 500);
        var allergyCodes = System.Text.RegularExpressions.Regex.IsMatch(allergyText ?? "", @"^\s*NKDA\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? new List<string>()
            : (b.AllergyCodes ?? Allergy.Codes(h.AllergyCodes)).Select(x => x.Trim().ToUpperInvariant()).Where(known.Contains).Distinct().OrderBy(x => x).ToList();
        var checkCodes = allergyCodes.Concat(Allergy.FromNote(allergyText, allergens)).Distinct().ToList();
        for (var i = 0; i < meds.Count; i++)
        {
            var m = meds[i];
            var name = Clean(m.DrugName, 150) ?? (m.DrugId is { } did ? drugs[did].Name : "");
            var generic = Clean(m.Generic, 250) ?? (m.DrugId is { } did2 ? drugs[did2].Generic : null);
            var hit = Allergy.Check(name, generic, checkCodes, allergens).FirstOrDefault(x => x.Level == "ALLERGY");
            if (hit is not null && (Clean(m.AllergyOverride, 200) ?? "").Length < 3)
                throw Invalid("medicines", $"{name}: the patient is allergic to {hit.Name}. Remove it, or give the reason for prescribing it anyway.");
        }
        var svcIds = orders.Where(o => o.OrderId is null).Select(o => o.ServiceId!.Value).Distinct().ToArray();
        var svcs = svcIds.Length == 0 ? new Dictionary<int, ServicePick>() :
            (await c.QueryAsync<ServicePick>("SELECT ServiceId AS Id, Code, Name, GroupCode, IsSystem, IsActive AS Active FROM bill.Service WHERE ServiceId IN @svcIds AND FacilityId = @facilityId",
                new { svcIds, facilityId }, tx)).ToDictionary(x => x.Id);
        foreach (var o in orders.Where(o => o.OrderId is null))
        {
            if (!svcs.TryGetValue(o.ServiceId!.Value, out var s)) throw Invalid("orders", "One of the orders is not in the service master");
            if (!s.Active) throw Invalid("orders", $"{s.Name} is no longer offered");
            if (s.IsSystem) throw Invalid("orders", $"{s.Name} cannot be ordered");
        }
        foreach (var r in refs.Where(r => r.ReferralId is null))
        {
            if (r.ToDoctorId is { } td && !await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM opd.Doctor WHERE DoctorId = @td AND IsActive = 1 AND FacilityId = @facilityId", new { td, facilityId }, tx))
                throw Invalid("referrals", "Choose the doctor to refer to from the list");
            if (r.ToDepartmentId is { } tdep && !await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM core.Department WHERE DepartmentId = @tdep AND IsActive = 1", new { tdep }, tx))
                throw Invalid("referrals", "Choose the department to refer to from the list");
            if (r.ToDoctorId == h.DoctorId) throw Invalid("referrals", "A patient cannot be referred to the same doctor");
        }

        var followDate = b.FollowUpDate ?? (b.FollowUpDays is { } days ? h.VisitDate.AddDays(days) : (DateOnly?)null);
        if (followDate is { } fdt && fdt <= h.VisitDate) throw Invalid("followUpDate", "The follow-up date must be after the visit date");
        var followDays = b.FollowUpDays ?? (followDate is { } f2 ? f2.DayNumber - h.VisitDate.DayNumber : (int?)null);
        if (followDays is > 365) throw Invalid("followUpDate", "Follow-up is within a year");

        var note = new
        {
            complaints = Clean(b.Complaints, 2000), history = Clean(b.History, 4000), examination = Clean(b.Examination, 4000),
            impression = Clean(b.Impression, 2000), clinicalNotes = Clean(b.ClinicalNotes, 4000), advice = Clean(b.Advice, 2000),
            b.TempF, b.Pulse, b.RespRate, b.BpSystolic, b.BpDiastolic, b.SpO2, b.WeightKg, b.HeightCm,
            followDays, followDate, followNote = Clean(b.FollowUpNote, 200)
        };
        if (finish && note.complaints is null && note.impression is null && diags.Count == 0)
            throw Invalid("complaints", "Write the complaints, the impression or a diagnosis before finishing");

        // ---------- the note
        long eid;
        if (h.EncounterId is { } existing)
        {
            eid = existing;
            await c.ExecuteAsync(@"UPDATE emr.Encounter SET Complaints = @complaints, History = @history, Examination = @examination, Impression = @impression,
                    ClinicalNotes = @clinicalNotes, Advice = @advice, TempF = @TempF, Pulse = @Pulse, RespRate = @RespRate, BpSystolic = @BpSystolic,
                    BpDiastolic = @BpDiastolic, SpO2 = @SpO2, WeightKg = @WeightKg, HeightCm = @HeightCm, FollowUpDays = @followDays, FollowUpDate = @followDate,
                    FollowUpNote = @followNote, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE EncounterId = @eid",
                new { note.complaints, note.history, note.examination, note.impression, note.clinicalNotes, note.advice, b.TempF, b.Pulse, b.RespRate, b.BpSystolic,
                      b.BpDiastolic, b.SpO2, b.WeightKg, b.HeightCm, followDays, followDate, note.followNote, by, eid }, tx);
        }
        else
        {
            eid = await c.ExecuteScalarAsync<long>(@"INSERT emr.Encounter (VisitId, PatientId, DoctorId, FacilityId, Complaints, History, Examination, Impression, ClinicalNotes, Advice,
                    TempF, Pulse, RespRate, BpSystolic, BpDiastolic, SpO2, WeightKg, HeightCm, FollowUpDays, FollowUpDate, FollowUpNote, CreatedBy)
                OUTPUT INSERTED.EncounterId
                VALUES (@visitId, @pid, @doc, @facilityId, @complaints, @history, @examination, @impression, @clinicalNotes, @advice,
                    @TempF, @Pulse, @RespRate, @BpSystolic, @BpDiastolic, @SpO2, @WeightKg, @HeightCm, @followDays, @followDate, @followNote, @by)",
                new { visitId, pid = h.PatientId, doc = h.DoctorId, facilityId, note.complaints, note.history, note.examination, note.impression, note.clinicalNotes, note.advice,
                      b.TempF, b.Pulse, b.RespRate, b.BpSystolic, b.BpDiastolic, b.SpO2, b.WeightKg, b.HeightCm, followDays, followDate, note.followNote, by }, tx);
        }

        // ---------- diagnoses and medicines: replaced as a whole
        await c.ExecuteAsync("DELETE emr.EncounterDiagnosis WHERE EncounterId = @eid; DELETE emr.EncounterMedicine WHERE EncounterId = @eid;", new { eid }, tx);
        short ln = 0;
        foreach (var d in diags)
        {
            var code = Clean(d.IcdCode, 10)?.ToUpperInvariant();
            var desc = Clean(d.Description, 250) ?? (code is not null ? icdNames[code] : "");
            await c.ExecuteAsync(@"INSERT emr.EncounterDiagnosis (EncounterId, [LineNo], IcdCode, Description, Kind, Remarks) VALUES (@eid, @ln, @code, @desc, @kind, @remarks)",
                new { eid, ln = ++ln, code, desc, kind = (d.Kind ?? "PROVISIONAL").Trim().ToUpperInvariant(), remarks = Clean(d.Remarks, 200) }, tx);
        }
        ln = 0;
        foreach (var m in meds)
        {
            var name = Clean(m.DrugName, 150) ?? (m.DrugId is { } did ? drugs[did].Name : "");
            var generic = Clean(m.Generic, 250) ?? (m.DrugId is { } did2 ? drugs[did2].Generic : null);
            var hits = Allergy.Check(name, generic, checkCodes, allergens);
            var overrideWhy = hits.Count > 0 ? Clean(m.AllergyOverride, 200) : null;
            await c.ExecuteAsync(@"INSERT emr.EncounterMedicine (EncounterId, [LineNo], DrugId, DrugName, Generic, Dose, FrequencyCode, RouteCode, Days, Qty, InstructionCode, Remarks, AllergyOverride)
                VALUES (@eid, @ln, @DrugId, @name, @generic, @dose, @freq, @route, @Days, @Qty, @instr, @remarks, @overrideWhy)",
                new { eid, ln = ++ln, m.DrugId, name, generic, dose = Clean(m.Dose, 40), freq = Clean(m.Frequency, 20)?.ToUpperInvariant(), route = Clean(m.Route, 20)?.ToUpperInvariant(),
                      m.Days, Qty = m.Qty is { } q ? Math.Round(q, 2) : (decimal?)null, instr = Clean(m.Instruction, 20)?.ToUpperInvariant(), remarks = Clean(m.Remarks, 200), overrideWhy }, tx);
        }

        // ---------- orders: kept, changed, added or withdrawn; a billed order stays
        var current = (await c.QueryAsync<OrderRow>("SELECT OrderId, ServiceId, Status, ServiceName FROM emr.EncounterOrder WHERE EncounterId = @eid AND Status <> 'CANCELLED'", new { eid }, tx)).ToList();
        var keep = orders.Where(o => o.OrderId is not null).Select(o => o.OrderId!.Value).ToHashSet();
        foreach (var o in current.Where(o => !keep.Contains(o.OrderId)))
        {
            if (o.Status == "BILLED") throw new OpdConflict($"{o.ServiceName} has been billed. It cannot be taken off; ask the billing counter to cancel the bill first.");
            await c.ExecuteAsync("UPDATE emr.EncounterOrder SET Status = 'CANCELLED', CancelledAt = SYSUTCDATETIME(), CancelledBy = @by WHERE OrderId = @id AND Status = 'ORDERED'",
                new { id = o.OrderId, by }, tx);
        }
        foreach (var o in orders)
        {
            var pr = (o.Priority ?? "ROUTINE").Trim().ToUpperInvariant();
            if (o.OrderId is { } oid)
            {
                var cur = current.FirstOrDefault(x => x.OrderId == oid) ?? throw Invalid("orders", "One of the orders is not on this consultation any more. Reload the note.");
                // A billed order keeps its quantity (the bill has it); only the remark and priority change.
                await c.ExecuteAsync(@"UPDATE emr.EncounterOrder SET Priority = @pr, Remarks = @remarks, Qty = CASE WHEN Status = 'ORDERED' THEN @qty ELSE Qty END WHERE OrderId = @oid",
                    new { pr, remarks = Clean(o.Remarks, 200), qty = o.Qty ?? 1, oid }, tx);
            }
            else
            {
                var s = svcs[o.ServiceId!.Value];
                await c.ExecuteAsync(@"INSERT emr.EncounterOrder (EncounterId, PatientId, ServiceId, ServiceName, GroupCode, Qty, Priority, Remarks, OrderedBy)
                    VALUES (@eid, @pid, @sid, @name, @grp, @qty, @pr, @remarks, @by)",
                    new { eid, pid = h.PatientId, sid = s.Id, name = s.Name, grp = s.GroupCode, qty = o.Qty ?? 1, pr, remarks = Clean(o.Remarks, 200), by }, tx);
            }
        }

        // ---------- referrals: open ones not in the list are withdrawn
        var keepRef = refs.Where(r => r.ReferralId is not null).Select(r => r.ReferralId!.Value).ToArray();
        await c.ExecuteAsync("UPDATE emr.Referral SET Status = 'CANCELLED' WHERE EncounterId = @eid AND Status = 'OPEN' AND ReferralId NOT IN @keepRef",
            new { eid, keepRef = keepRef.Length == 0 ? new long[] { 0 } : keepRef }, tx);
        foreach (var r in refs.Where(r => r.ReferralId is null))
            await c.ExecuteAsync(@"INSERT emr.Referral (EncounterId, PatientId, FromDoctorId, ToDepartmentId, ToDoctorId, ExternalTo, Priority, Reason, CreatedBy)
                VALUES (@eid, @pid, @from, @dep, @doc, @ext, @pr, @reason, @by)",
                new
                {
                    eid, pid = h.PatientId, from = h.DoctorId,
                    dep = r.ToDepartmentId ?? (r.ToDoctorId is { } tdoc ? await c.ExecuteScalarAsync<int?>("SELECT DepartmentId FROM opd.Doctor WHERE DoctorId = @tdoc", new { tdoc }, tx) : null),
                    doc = r.ToDoctorId, ext = Clean(r.ExternalTo, 150), pr = (r.Priority ?? "ROUTINE").Trim().ToUpperInvariant() == "URGENT" ? "URGENT" : "ROUTINE",
                    reason = Clean(r.Reason, 500), by
                }, tx);

        // ---------- allergies and long-term conditions stay with the patient
        var allergies = allergyText; var chronic = Clean(b.ChronicConditions, 500);
        var codesCsv = allergyCodes.Count > 0 ? string.Join(",", allergyCodes) : null;
        if (allergies != h.Allergies || chronic != h.ChronicConditions || codesCsv != (string.IsNullOrWhiteSpace(h.AllergyCodes) ? null : h.AllergyCodes))
        {
            await c.ExecuteAsync(@"UPDATE emr.PatientClinical SET Allergies = @allergies, AllergyCodes = @codesCsv, ChronicConditions = @chronic, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE PatientId = @pid;
                IF @@ROWCOUNT = 0 INSERT emr.PatientClinical (PatientId, Allergies, AllergyCodes, ChronicConditions, UpdatedBy) VALUES (@pid, @allergies, @codesCsv, @chronic, @by)",
                new { allergies, codesCsv, chronic, by, pid = h.PatientId }, tx);
            await Audit(c, tx, "PatientClinical", h.Uhid, "U", new { h.Allergies, h.AllergyCodes, h.ChronicConditions }, new { allergies, allergyCodes = codesCsv, chronicConditions = chronic }, by);
        }

        // ---------- the visit: the doctor has started; finishing completes it and closes referrals to this doctor
        if (h.VisitStatus is "WAITING" or "CALLED")
            await c.ExecuteAsync("UPDATE opd.Visit SET Status = 'IN_CONSULT', StartedAt = COALESCE(StartedAt, SYSUTCDATETIME()), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE VisitId = @visitId",
                new { visitId, by }, tx);
        if (finish)
        {
            await c.ExecuteAsync("UPDATE emr.Encounter SET Status = 'FINAL', FinalisedAt = SYSUTCDATETIME(), FinalisedBy = @by WHERE EncounterId = @eid", new { eid, by }, tx);
            await c.ExecuteAsync("UPDATE opd.Visit SET Status = 'COMPLETED', CompletedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE VisitId = @visitId AND Status IN ('WAITING', 'CALLED', 'IN_CONSULT')",
                new { visitId, by }, tx);
            await c.ExecuteAsync(@"UPDATE emr.Referral SET Status = 'SEEN', SeenVisitId = @visitId
                 WHERE PatientId = @pid AND Status = 'OPEN' AND EncounterId <> @eid AND (ToDoctorId = @doc OR (ToDoctorId IS NULL AND ToDepartmentId = @dep))",
                new { visitId, pid = h.PatientId, eid, doc = h.DoctorId, dep = h.DepartmentId }, tx);
        }
        await Audit(c, tx, "Encounter", h.VisitNo, h.EncounterId is null ? "C" : "U", null,
            new { status = finish ? "FINAL" : "DRAFT", diagnoses = diags.Count, medicines = meds.Count, orders = orders.Count, referrals = refs.Count }, by,
            finish ? "Consultation finished" : null);
        await tx.CommitAsync();
        return await LoadEncounter(c, null, visitId, facilityId);
    }

    /// <summary>Re-opens a finished note for a correction. The reason is kept in the audit log.</summary>
    public async Task<EncounterDto> AmendAsync(long visitId, string? reason, int facilityId, string by)
    {
        var why = Clean(reason, 200);
        if (why is null || why.Length < 3) throw Invalid("reason", "Give the reason for the change");
        await using var c = await _db.OpenAsync();
        var h = await LoadHead(c, null, visitId, facilityId);
        if (h.Status != "FINAL") throw new OpdConflict("This note is not finished; change it and save");
        await c.ExecuteAsync("UPDATE emr.Encounter SET Status = 'DRAFT', AmendCount = AmendCount + 1, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE EncounterId = @eid AND Status = 'FINAL'",
            new { eid = h.EncounterId, by });
        await Audit(c, null, "Encounter", h.VisitNo, "U", new { status = "FINAL" }, new { status = "DRAFT" }, by, why);
        return await LoadEncounter(c, null, visitId, facilityId);
    }

    // ================================================================== history

    /// <summary>The patient's earlier consultations, newest first (for the history panel and "repeat prescription").</summary>
    public async Task<List<HistoryItem>> HistoryAsync(string? uhid, long? exceptVisitId, int limit)
    {
        var u = (uhid ?? "").Trim().ToUpperInvariant();
        if (u.Length == 0) throw Invalid("uhid", "Choose the patient");
        await using var c = await _db.OpenAsync();
        var rows = (await c.QueryAsync<HistoryRow>(@"
            SELECT TOP (@limit) e.EncounterId, v.VisitId, v.VisitDate, d.FullName AS DoctorName, dep.Name AS DepartmentName, e.Status, e.Complaints, e.Impression, e.Advice,
                   e.FollowUpDate, e.TempF, e.Pulse, e.BpSystolic, e.BpDiastolic, e.SpO2, e.WeightKg
              FROM emr.Encounter e
              JOIN opd.Visit v ON v.VisitId = e.VisitId
              JOIN opd.Doctor d ON d.DoctorId = e.DoctorId
              JOIN core.Department dep ON dep.DepartmentId = v.DepartmentId
              JOIN pat.Patient p ON p.PatientId = e.PatientId
             WHERE p.Uhid = @u AND (@exceptVisitId IS NULL OR v.VisitId <> @exceptVisitId)
             ORDER BY v.VisitDate DESC, v.VisitId DESC", new { u, exceptVisitId, limit = Math.Clamp(limit, 1, 50) })).ToList();
        if (rows.Count == 0) return new();
        var ids = rows.Select(r => r.EncounterId).ToArray();
        var dx = (await c.QueryAsync<DiagRow>("SELECT EncounterId, IcdCode, Description, Kind, Remarks FROM emr.EncounterDiagnosis WHERE EncounterId IN @ids ORDER BY [LineNo]", new { ids }))
            .GroupBy(x => x.EncounterId).ToDictionary(g => g.Key, g => g.Select(ToDto).ToList());
        var rx = (await c.QueryAsync<MedRow>(MedSql + " WHERE m.EncounterId IN @ids ORDER BY m.[LineNo]", new { ids }))
            .GroupBy(x => x.EncounterId).ToDictionary(g => g.Key, g => g.Select(ToDto).ToList());
        var ox = (await c.QueryAsync<OrderNameRow>("SELECT EncounterId, ServiceName FROM emr.EncounterOrder WHERE EncounterId IN @ids AND Status <> 'CANCELLED' ORDER BY OrderId", new { ids }))
            .GroupBy(x => x.EncounterId).ToDictionary(g => g.Key, g => g.Select(x => x.ServiceName).ToList());
        return rows.Select(r => new HistoryItem
        {
            VisitId = r.VisitId, VisitDate = r.VisitDate, DoctorName = r.DoctorName, DepartmentName = r.DepartmentName, Status = r.Status,
            Complaints = r.Complaints, Impression = r.Impression, Advice = r.Advice, FollowUpDate = r.FollowUpDate,
            TempF = r.TempF, Pulse = r.Pulse, BpSystolic = r.BpSystolic, BpDiastolic = r.BpDiastolic, SpO2 = r.SpO2, WeightKg = r.WeightKg,
            Diagnoses = dx.GetValueOrDefault(r.EncounterId) ?? new(), Medicines = rx.GetValueOrDefault(r.EncounterId) ?? new(), Orders = ox.GetValueOrDefault(r.EncounterId) ?? new()
        }).ToList();
    }

    /// <summary>Every test and procedure ordered for the patient (not withdrawn), newest first.</summary>
    public async Task<IEnumerable<PatientOrderDto>> PatientOrdersAsync(string? uhid, int limit)
    {
        var u = (uhid ?? "").Trim().ToUpperInvariant();
        if (u.Length == 0) throw Invalid("uhid", "Choose the patient");
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<PatientOrderDto>(@"
            SELECT TOP (@limit) o.OrderId, v.VisitId, v.VisitDate, d.FullName AS DoctorName, o.ServiceName, o.GroupCode, g.Name AS GroupName,
                   CAST(o.Qty AS int) AS Qty, o.Priority, o.Remarks, o.Status, b.BillNo, o.OrderedAt
              FROM emr.EncounterOrder o
              JOIN emr.Encounter e ON e.EncounterId = o.EncounterId
              JOIN opd.Visit v ON v.VisitId = e.VisitId
              JOIN opd.Doctor d ON d.DoctorId = e.DoctorId
              JOIN pat.Patient p ON p.PatientId = o.PatientId
              LEFT JOIN bill.Bill b ON b.BillId = o.BillId
              LEFT JOIN core.LookupValue g ON g.TypeCode = 'SERVICE_GROUP' AND g.Code = o.GroupCode
             WHERE p.Uhid = @u AND o.Status <> 'CANCELLED'
             ORDER BY o.OrderedAt DESC, o.OrderId DESC", new { u, limit = Math.Clamp(limit, 1, 500) });
    }

    // ================================================================== look-ups for the note

    public async Task<IEnumerable<IcdDto>> IcdAsync(string? q, int limit)
    {
        var t = (q ?? "").Trim();
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<IcdDto>(@"SELECT TOP (@limit) Code, Description FROM emr.IcdCode
             WHERE IsActive = 1 AND (@t = '' OR Code LIKE @start OR Description LIKE @any)
             ORDER BY CASE WHEN Code LIKE @start THEN 0 WHEN Description LIKE @start THEN 1 ELSE 2 END, Code",
            new { t, start = t + "%", any = "%" + t + "%", limit = Math.Clamp(limit, 1, 100) });
    }

    public async Task<IEnumerable<FrequencyDto>> FrequenciesAsync()
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<FrequencyDto>("SELECT Code, Name, Pattern, PerDay FROM emr.Frequency WHERE IsActive = 1 ORDER BY SortOrder, Code");
    }

    /// <summary>Tests and services a doctor may order (the service master without the consultation fee).</summary>
    public async Task<IEnumerable<OrderableService>> OrderablesAsync(int facilityId, string? q, string? group, int limit)
    {
        var t = (q ?? "").Trim();
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<OrderableService>(@"SELECT TOP (@limit) s.ServiceId AS Id, s.Code, s.Name, s.GroupCode, g.Name AS GroupName
              FROM bill.Service s LEFT JOIN core.LookupValue g ON g.TypeCode = 'SERVICE_GROUP' AND g.Code = s.GroupCode
             WHERE s.FacilityId = @facilityId AND s.IsActive = 1 AND s.IsSystem = 0 AND s.GroupCode NOT IN ('CONSULT', 'REG')
               AND (@group IS NULL OR s.GroupCode = @group)
               AND (@t = '' OR s.Name LIKE @any OR s.Code LIKE @start OR s.SearchWords LIKE @any)
             ORDER BY CASE WHEN s.Name LIKE @start THEN 0 ELSE 1 END, s.Name",
            new { facilityId, group = Clean(group, 20), t, start = t + "%", any = "%" + t + "%", limit = Math.Clamp(limit, 1, 100) });
    }

    // ================================================================== drug list

    private const string DrugSql = @"SELECT DrugId AS Id, Code, Name, Generic, FormCode AS Form, Strength, DefaultDose, DefaultFrequency, DefaultRoute,
        CAST(DefaultDays AS int) AS DefaultDays, DefaultInstruction, IsActive AS Active FROM emr.Drug";

    /// <param name="items">Also pharmacy items from the item master (medicines) that match: the drug list first, then items.
    /// An item linked to a drug shows as that drug; an item not yet linked comes with ItemId and Id 0.</param>
    public async Task<IEnumerable<DrugDto>> DrugsAsync(string? q, bool includeInactive, int limit, bool items = false)
    {
        var t = (q ?? "").Trim();
        limit = Math.Clamp(limit, 1, 2000);
        await using var c = await _db.OpenAsync();
        var list = (await c.QueryAsync<DrugDto>(DrugSql.Replace("SELECT ", "SELECT TOP (@limit) ") + @"
             WHERE (@all = 1 OR IsActive = 1) AND (@t = '' OR Name LIKE @any OR Generic LIKE @any OR Code LIKE @start)
             ORDER BY CASE WHEN Name LIKE @start THEN 0 WHEN Generic LIKE @start THEN 1 ELSE 2 END, Name",
            new { t, start = t + "%", any = "%" + t + "%", all = includeInactive, limit })).ToList();
        if (!items || t.Length < 2 || list.Count >= limit) return list;

        var ids = await Hmis.Api.Scm.ItemFinder.FindAsync(c, t, limit - list.Count + 10,
            "i.IsActive = 1 AND i.ItemStatus IN ('ACTIVE', 'NO_PURCHASE') AND i.CategoryId IN (SELECT CategoryId FROM scm.ItemCategory WHERE ItemType = 'DRUG')");
        if (ids.Count == 0) return list;
        var rows = (await c.QueryAsync<DrugDto>(@"SELECT ISNULL(i.DrugId, 0) AS Id, ISNULL(d.Code, '') AS Code, ISNULL(d.Name, i.Name) AS Name,
                ISNULL(d.Generic, i.GenericName) AS Generic, ISNULL(d.FormCode, i.FormCode) AS Form, ISNULL(d.Strength, i.Strength) AS Strength,
                d.DefaultDose, d.DefaultFrequency, ISNULL(d.DefaultRoute, i.RouteCode) AS DefaultRoute, CAST(d.DefaultDays AS int) AS DefaultDays,
                d.DefaultInstruction, CAST(1 AS bit) AS Active, CASE WHEN i.DrugId IS NULL THEN i.ItemId END AS ItemId,
                CASE WHEN i.DrugId IS NULL THEN i.Code END AS ItemCode, m.Name AS Manufacturer
              FROM OPENJSON(@ids) j JOIN scm.Item i ON i.ItemId = CAST(j.[value] AS int)
              LEFT JOIN emr.Drug d ON d.DrugId = i.DrugId AND d.IsActive = 1
              LEFT JOIN scm.Manufacturer m ON m.ManufacturerId = i.ManufacturerId
             WHERE i.DrugId IS NULL OR d.DrugId IS NOT NULL
             ORDER BY CAST(j.[key] AS int)", new { ids = System.Text.Json.JsonSerializer.Serialize(ids) })).ToList();
        foreach (var r in rows)
        {
            if (list.Count >= limit) break;
            if (r.Id != 0 ? list.Any(x => x.Id == r.Id) : list.Any(x => string.Equals(x.Name, r.Name, StringComparison.OrdinalIgnoreCase))) continue;
            list.Add(r);
        }
        return list;
    }

    /// <summary>
    /// A pharmacy item picked while prescribing: its drug-list entry, made from the item when it has none
    /// (name, generic, form, strength and route), and the item linked to it so the pharmacy dispenses it.
    /// </summary>
    public async Task<DrugDto> DrugFromItemAsync(int itemId, string by)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var it = await c.QuerySingleOrDefaultAsync<(int ItemId, string Name, string? Generic, string? Form, string? Strength, string? Route, int? DrugId, bool Active)>(
            "SELECT ItemId, Name, GenericName, FormCode, Strength, RouteCode, DrugId, IsActive FROM scm.Item WITH (UPDLOCK) WHERE ItemId = @itemId", new { itemId }, tx);
        if (it.ItemId == 0 || !it.Active) throw new NotFound("This item is not in the item master any more");
        int drugId;
        if (it.DrugId is { } had) drugId = had;
        else
        {
            var name = it.Name.Length > 150 ? it.Name[..150] : it.Name;
            drugId = await c.ExecuteScalarAsync<int?>("SELECT DrugId FROM emr.Drug WHERE Name = @name", new { name }, tx) ?? 0;
            if (drugId == 0)
            {
                async Task<string?> Known(string type, string? code) => code is not null && await c.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = @type AND Code = @code AND IsActive = 1", new { type, code }, tx) > 0 ? code : null;
                var form = await Known("MED_FORM", it.Form);
                var route = await Known("MED_ROUTE", it.Route);
                var next = await c.ExecuteScalarAsync<int>(
                    "SELECT ISNULL(MAX(TRY_CAST(SUBSTRING(Code, 4, 20) AS int)), 0) + 1 FROM emr.Drug WITH (UPDLOCK, HOLDLOCK) WHERE Code LIKE 'DRG%'", transaction: tx);
                drugId = await c.ExecuteScalarAsync<int>(@"INSERT emr.Drug (Code, Name, Generic, FormCode, Strength, DefaultRoute, CreatedBy)
                    OUTPUT INSERTED.DrugId VALUES (@code, @name, @generic, @form, @strength, @route, @by)",
                    new { code = "DRG" + next.ToString("00000"), name, generic = it.Generic is { Length: > 250 } g ? g[..250] : it.Generic, form,
                          strength = it.Strength is { Length: > 60 } s ? s[..60] : it.Strength, route, by }, tx);
            }
            await c.ExecuteAsync("UPDATE scm.Item SET DrugId = @drugId, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ItemId = @itemId", new { drugId, itemId, by }, tx);
        }
        await tx.CommitAsync();
        return await c.QuerySingleAsync<DrugDto>(DrugSql + " WHERE DrugId = @drugId", new { drugId });
    }

    public async Task<List<AllergenDto>> AllergensAsync()
    {
        await using var c = await _db.OpenAsync();
        return await Allergy.LoadAsync(c);
    }

    public async Task<List<SubstituteDto>> SubstitutesAsync()
    {
        await using var c = await _db.OpenAsync();
        return await Allergy.SubstitutesAsync(c);
    }

    public async Task<DrugDto> SaveDrugAsync(int? id, DrugEdit b, string by)
    {
        var name = Clean(b.Name, 150);
        var err = new Dictionary<string, string[]>();
        if (name is null) err["name"] = new[] { "Enter the medicine name as it should print" };
        if (b.DefaultDays is { } d && (d < 1 || d > 365)) err["defaultDays"] = new[] { "Days must be 1 to 365" };
        if (err.Count > 0) throw new ValidationFailed(err);
        await using var c = await _db.OpenAsync();
        var form = Clean(b.Form, 20)?.ToUpperInvariant(); var route = Clean(b.DefaultRoute, 20)?.ToUpperInvariant();
        var instr = Clean(b.DefaultInstruction, 20)?.ToUpperInvariant(); var freq = Clean(b.DefaultFrequency, 20)?.ToUpperInvariant();
        async Task Check(string type, string? code, string field, string label)
        {
            if (code is not null && !await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM core.LookupValue WHERE TypeCode = @type AND Code = @code AND IsActive = 1", new { type, code }))
                throw Invalid(field, $"Choose the {label} from the list");
        }
        await Check("MED_FORM", form, "form", "form");
        await Check("MED_ROUTE", route, "defaultRoute", "route");
        await Check("MED_INSTR", instr, "defaultInstruction", "instruction");
        if (freq is not null && !await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM emr.Frequency WHERE Code = @freq", new { freq }))
            throw Invalid("defaultFrequency", "Choose how often from the list");
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM emr.Drug WHERE Name = @name AND (@id IS NULL OR DrugId <> @id)", new { name, id }))
            throw Invalid("name", $"'{name}' is already in the drug list");
        var v = new { name, generic = Clean(b.Generic, 250), form, strength = Clean(b.Strength, 60), dose = Clean(b.DefaultDose, 40), freq, route, days = b.DefaultDays, instr, active = b.Active ?? true, by, id };
        await using var tx = await c.BeginTransactionAsync();
        if (id is null)
        {
            var n = await c.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(CAST(SUBSTRING(Code, 4, 10) AS int)), 0) FROM emr.Drug WITH (UPDLOCK, HOLDLOCK) WHERE Code LIKE 'DRG[0-9]%'", transaction: tx);
            var code = $"DRG{n + 1:D5}";
            id = await c.ExecuteScalarAsync<int>(@"INSERT emr.Drug (Code, Name, Generic, FormCode, Strength, DefaultDose, DefaultFrequency, DefaultRoute, DefaultDays, DefaultInstruction, IsActive, CreatedBy)
                OUTPUT INSERTED.DrugId VALUES (@code, @name, @generic, @form, @strength, @dose, @freq, @route, @days, @instr, @active, @by)",
                new { code, v.name, v.generic, v.form, v.strength, v.dose, v.freq, v.route, v.days, v.instr, v.active, by }, tx);
            await Audit(c, tx, "Drug", code, "C", null, v, by);
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<DrugDto>(DrugSql + " WHERE DrugId = @id", new { id }, tx) ?? throw new NotFound("Medicine not found");
            await c.ExecuteAsync(@"UPDATE emr.Drug SET Name = @name, Generic = @generic, FormCode = @form, Strength = @strength, DefaultDose = @dose, DefaultFrequency = @freq,
                DefaultRoute = @route, DefaultDays = @days, DefaultInstruction = @instr, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE DrugId = @id", v, tx);
            await Audit(c, tx, "Drug", old.Code, "U", old, v, by);
        }
        await tx.CommitAsync();
        return await c.QuerySingleAsync<DrugDto>(DrugSql + " WHERE DrugId = @id", new { id });
    }

    // ================================================================== templates

    public async Task<IEnumerable<TemplateDto>> TemplatesAsync(string username)
    {
        await using var c = await _db.OpenAsync();
        var me = await MeAsync(c, null, username);
        var rows = await c.QueryAsync<TemplateRow>(@"SELECT TemplateId AS Id, Name, DoctorId, ContentJson, CreatedBy FROM emr.Template
             WHERE IsActive = 1 AND (DoctorId IS NULL OR DoctorId = @me OR (@me IS NULL AND CreatedBy = @username)) ORDER BY CASE WHEN DoctorId IS NULL THEN 1 ELSE 0 END, Name",
            new { me = me?.Id, username });
        return rows.Select(ToDto);
    }

    private static TemplateDto ToDto(TemplateRow r) => new()
    {
        Id = r.Id, Name = r.Name, DoctorId = r.DoctorId, Shared = r.DoctorId is null, CreatedBy = r.CreatedBy,
        Content = JsonDocument.Parse(r.ContentJson).RootElement.Clone()
    };

    public async Task<TemplateDto> SaveTemplateAsync(int? id, TemplateEdit b, bool mayShare, string by)
    {
        var name = Clean(b.Name, 80);
        if (name is null) throw Invalid("name", "Give the template a name");
        if (b.Content is not { ValueKind: JsonValueKind.Object } content) throw Invalid("content", "The template is empty");
        var json = content.GetRawText();
        if (json.Length > 60000) throw Invalid("content", "The template is too large");
        var shared = b.Shared == true;
        if (shared && !mayShare) throw new OpdConflict("Only a user with 'Edit the drug list and shared templates' can save a template for every doctor");
        await using var c = await _db.OpenAsync();
        var me = await MeAsync(c, null, by);
        if (!shared && me is null) throw new OpdConflict("Your login is not linked to a doctor, so a personal template has no owner. Link it in Doctors and OPD schedules, or save the template for every doctor.");
        int? doc = shared ? null : me!.Id;
        if (id is { } tid)
        {
            var old = await c.QuerySingleOrDefaultAsync<TemplateRow>("SELECT TemplateId AS Id, Name, DoctorId, ContentJson, CreatedBy FROM emr.Template WHERE TemplateId = @tid AND IsActive = 1", new { tid })
                      ?? throw new NotFound("Template not found");
            if (old.DoctorId is null ? !mayShare : old.DoctorId != me?.Id) throw new OpdConflict("This template belongs to another doctor");
        }
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM emr.Template WHERE IsActive = 1 AND Name = @name AND ((@doc IS NULL AND DoctorId IS NULL) OR DoctorId = @doc) AND (@id IS NULL OR TemplateId <> @id)",
                new { name, doc, id }))
            throw Invalid("name", $"There is already a template called '{name}'");
        if (id is null)
            id = await c.ExecuteScalarAsync<int>("INSERT emr.Template (DoctorId, Name, ContentJson, CreatedBy) OUTPUT INSERTED.TemplateId VALUES (@doc, @name, @json, @by)", new { doc, name, json, by });
        else
            await c.ExecuteAsync("UPDATE emr.Template SET DoctorId = @doc, Name = @name, ContentJson = @json, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE TemplateId = @id", new { doc, name, json, by, id });
        return ToDto(await c.QuerySingleAsync<TemplateRow>("SELECT TemplateId AS Id, Name, DoctorId, ContentJson, CreatedBy FROM emr.Template WHERE TemplateId = @id", new { id }));
    }

    public async Task DeleteTemplateAsync(int id, bool mayShare, string by)
    {
        await using var c = await _db.OpenAsync();
        var me = await MeAsync(c, null, by);
        var t = await c.QuerySingleOrDefaultAsync<TemplateRow>("SELECT TemplateId AS Id, Name, DoctorId, ContentJson, CreatedBy FROM emr.Template WHERE TemplateId = @id AND IsActive = 1", new { id })
                ?? throw new NotFound("Template not found");
        if (t.DoctorId is null ? !mayShare : t.DoctorId != me?.Id) throw new OpdConflict("This template belongs to another doctor");
        await c.ExecuteAsync("UPDATE emr.Template SET IsActive = 0, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE TemplateId = @id", new { id, by });
    }

    // ================================================================== medical certificates

    private const string CertSql = @"
        SELECT c.CertificateId AS Id, c.CertNo, c.Kind, c.FromDate, c.ToDate, c.Diagnosis, c.Remarks, c.Status, c.CancelReason, c.IssuedAt, c.IssuedBy,
               e.VisitId, v.VisitDate, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName, p.GenderCode AS Gender, p.DateOfBirth AS Dob,
               c.DoctorId, d.FullName AS DoctorName, d.Qualification AS DoctorQualification, d.RegistrationNo AS DoctorRegistrationNo, dep.Name AS DepartmentName
          FROM emr.Certificate c
          JOIN pat.Patient p ON p.PatientId = c.PatientId
          JOIN opd.Doctor d ON d.DoctorId = c.DoctorId
          JOIN core.Department dep ON dep.DepartmentId = d.DepartmentId
          LEFT JOIN emr.Encounter e ON e.EncounterId = c.EncounterId
          LEFT JOIN opd.Visit v ON v.VisitId = e.VisitId";

    public async Task<IEnumerable<CertificateDto>> CertificatesAsync(int facilityId, string? uhid, long? visitId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<CertificateDto>(CertSql + @" WHERE c.FacilityId = @facilityId AND (@uhid IS NULL OR p.Uhid = @uhid) AND (@visitId IS NULL OR e.VisitId = @visitId)
             ORDER BY c.IssuedAt DESC", new { facilityId, uhid = Clean(uhid, 20)?.ToUpperInvariant(), visitId });
    }

    /// <summary>Issues a certificate from a consultation. The doctor is the visit's doctor.</summary>
    public async Task<CertificateDto> IssueCertificateAsync(CertificateEdit b, int facilityId, string by)
    {
        var kind = (b.Kind ?? "").Trim().ToUpperInvariant();
        if (!CertKinds.Contains(kind)) throw Invalid("kind", "Choose the kind of certificate");
        if (b.VisitId is null) throw Invalid("visitId", "Open the patient's consultation first");
        if (kind is "SICK" && (b.FromDate is null || b.ToDate is null)) throw Invalid("fromDate", "Enter the rest period, from and to");
        if (kind is "FITNESS" && b.FromDate is null) throw Invalid("fromDate", "Enter the date from which the patient is fit");
        if (b.FromDate is { } f && b.ToDate is { } t)
        {
            if (t < f) throw Invalid("toDate", "The 'to' date cannot be before the 'from' date");
            if (t.DayNumber - f.DayNumber > 365) throw Invalid("toDate", "A certificate covers up to a year");
        }
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var h = await LoadHead(c, tx, b.VisitId.Value, facilityId);
        if (h.VisitStatus == "CANCELLED") throw new OpdConflict("This visit was cancelled");
        if (h.EncounterId is null) throw new OpdConflict("Save the consultation note first, then issue the certificate");
        if (b.FromDate is { } ff && ff < h.VisitDate.AddDays(-30)) throw Invalid("fromDate", "The rest period cannot start more than 30 days before the visit");
        var fy = FinancialYear;
        var certNo = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "MEDCERT");
        var id = await c.ExecuteScalarAsync<long>(@"INSERT emr.Certificate (CertNo, FacilityId, PatientId, EncounterId, DoctorId, Kind, FromDate, ToDate, Diagnosis, Remarks, IssuedBy)
            OUTPUT INSERTED.CertificateId VALUES (@certNo, @facilityId, @pid, @eid, @doc, @kind, @FromDate, @ToDate, @dx, @remarks, @by)",
            new { certNo, facilityId, pid = h.PatientId, eid = h.EncounterId, doc = h.DoctorId, kind, b.FromDate, b.ToDate, dx = Clean(b.Diagnosis, 300), remarks = Clean(b.Remarks, 1000), by }, tx);
        await Audit(c, tx, "Certificate", certNo, "C", null, new { kind, uhid = h.Uhid, b.FromDate, b.ToDate }, by);
        await tx.CommitAsync();
        return await c.QuerySingleAsync<CertificateDto>(CertSql + " WHERE c.CertificateId = @id", new { id });
    }

    public async Task<CertificateDto> CancelCertificateAsync(long id, string? reason, int facilityId, string by)
    {
        var why = Clean(reason, 200);
        if (why is null || why.Length < 3) throw Invalid("reason", "Give the reason for cancelling");
        await using var c = await _db.OpenAsync();
        var cert = await c.QuerySingleOrDefaultAsync<CertificateDto>(CertSql + " WHERE c.CertificateId = @id AND c.FacilityId = @facilityId", new { id, facilityId })
                   ?? throw new NotFound("Certificate not found");
        if (cert.Status != "ISSUED") throw new OpdConflict("This certificate is already cancelled");
        await c.ExecuteAsync("UPDATE emr.Certificate SET Status = 'CANCELLED', CancelReason = @why WHERE CertificateId = @id", new { why, id });
        await Audit(c, null, "Certificate", cert.CertNo, "U", new { status = "ISSUED" }, new { status = "CANCELLED" }, by, why);
        return await c.QuerySingleAsync<CertificateDto>(CertSql + " WHERE c.CertificateId = @id", new { id });
    }
}
