using System.Data;
using System.Text.Json;
using Dapper;
using Hmis.Api.Billing;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Radiology;

/// <summary>
/// Radiology and imaging (change 067). A radiology service billed on the OP bill, or ordered on the ward, becomes a study:
/// ORDERED → (SCHEDULED) → ARRIVED (accession no.) → DONE (radiographer) → REPORTED (draft) → VERIFIED (radiologist).
/// After verification the report can only get an addendum. Cancelling the bill or the ward order cancels the study
/// while the patient has not been seen.
/// </summary>
public sealed class RadService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Db _db;
    private readonly int _off;

    public RadService(Db db, IConfiguration cfg)
    {
        _db = db;
        _off = cfg.GetValue("Hospital:UtcOffsetMinutes", 330);
    }

    private DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(_off));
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

    // ================================================================== studies from bills and ward orders

    /// <summary>Called when an OP bill is saved: one study per radiology line (and per unit of its quantity).</summary>
    internal static async Task CreateForBill(SqlConnection c, IDbTransaction tx, long billId, int facilityId, long patientId, IReadOnlyList<QuoteLine> lines, int? referringDoctorId)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (l.GroupCode != "RAD") continue;
            await c.ExecuteAsync(@"INSERT rad.Study (FacilityId, PatientId, BillId, BillLineNo, ServiceId, ServiceName, ModalityCode, DoctorId)
                SELECT @facilityId, @patientId, @billId, @lineNo, s.ServiceId, @name, st.Code, @doctor
                  FROM bill.Service s LEFT JOIN bill.ServiceType st ON st.ServiceTypeId = s.ServiceTypeId WHERE s.ServiceId = @sid",
                new { facilityId, patientId, billId, lineNo = (short)(i + 1), sid = l.ServiceId, name = l.ServiceName, doctor = l.DoctorId ?? referringDoctorId }, tx);
        }
    }

    internal static Task CancelForBill(SqlConnection c, IDbTransaction tx, long billId, string by) =>
        c.ExecuteAsync(@"UPDATE rad.Study SET Status = 'CANCELLED', CancelReason = N'Bill cancelled', CancelledAt = SYSUTCDATETIME(), CancelledBy = @by
             WHERE BillId = @billId AND Status IN ('ORDERED', 'SCHEDULED')", new { billId, by }, tx);

    /// <summary>A radiology service ordered on the ward for an in-patient: one study per unit (STAT and urgent are urgent).</summary>
    internal static Task CreateForWard(SqlConnection c, IDbTransaction tx, long nurOrderId) =>
        c.ExecuteAsync(@"INSERT rad.Study (FacilityId, PatientId, AdmissionId, NurOrderId, ServiceId, ServiceName, ModalityCode, DoctorId, Priority, OrderedAt, ClinicalNote)
            SELECT o.FacilityId, o.PatientId, o.AdmissionId, o.OrderId, o.ServiceId, o.ServiceName, st.Code, o.DoctorId,
                   CASE WHEN o.Priority = 'ROUTINE' THEN 'ROUTINE' ELSE 'URGENT' END, o.OrderedAt, o.Remarks
              FROM nur.[Order] o CROSS APPLY (SELECT TOP (o.Qty) 1 AS n FROM sys.all_objects) x
              JOIN bill.Service s ON s.ServiceId = o.ServiceId LEFT JOIN bill.ServiceType st ON st.ServiceTypeId = s.ServiceTypeId
             WHERE o.OrderId = @nurOrderId AND o.GroupCode = 'RAD'", new { nurOrderId }, tx);

    internal static async Task CancelForWard(SqlConnection c, IDbTransaction tx, long nurOrderId, string by, string? why)
    {
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM rad.Study WHERE NurOrderId = @nurOrderId AND Status NOT IN ('ORDERED', 'SCHEDULED', 'CANCELLED')", new { nurOrderId }, tx) > 0)
            throw new OpdConflict("Radiology has already seen the patient for this study, so it cannot be cancelled here. Ask radiology.");
        await c.ExecuteAsync(@"UPDATE rad.Study SET Status = 'CANCELLED', CancelReason = @why, CancelledAt = SYSUTCDATETIME(), CancelledBy = @by
             WHERE NurOrderId = @nurOrderId AND Status IN ('ORDERED', 'SCHEDULED')", new { nurOrderId, by, why = why ?? "Cancelled on the ward" }, tx);
    }

    // ================================================================== lists

    private const string StudySql = @"
        SELECT r.StudyId AS Id, r.AccessionNo, r.PatientId, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName,
               p.GenderCode AS Gender, p.DateOfBirth AS Dob, p.Mobile, p.IsVip,
               r.BillId, ISNULL(b.BillNo, ad.IpNo) AS BillNo, r.AdmissionId, ad.IpNo, wb.WardBed,
               r.ServiceId, s.Code AS ServiceCode, r.ServiceName, r.ModalityCode, st.Name AS ModalityName, d.FullName AS DoctorName,
               r.Priority, r.Status, r.ClinicalNote, r.OrderedAt, r.ScheduledFor, r.ArrivedAt, r.ArrivedBy, r.DoneAt, r.DoneBy, r.ContrastGiven, CAST(r.Films AS int) AS Films, r.TechNote,
               r.Technique, r.Findings, r.Impression, r.IsCritical, r.ReportedAt, r.ReportedBy, ru.DisplayName AS ReportedByName,
               r.VerifiedAt, r.VerifiedBy, vu.DisplayName AS VerifiedByName, r.Addendum, r.DispatchedAt, r.DispatchedTo, r.CancelReason,
               ts.Preparation, ISNULL(ts.NeedsContrast, 0) AS NeedsContrast, ts.TemplateId
          FROM rad.Study r
          JOIN pat.Patient p ON p.PatientId = r.PatientId
          JOIN bill.Service s ON s.ServiceId = r.ServiceId
          LEFT JOIN bill.ServiceType st ON st.Code = r.ModalityCode
          LEFT JOIN rad.TestSetup ts ON ts.ServiceId = r.ServiceId
          LEFT JOIN bill.Bill b ON b.BillId = r.BillId
          LEFT JOIN ipd.Admission ad ON ad.AdmissionId = r.AdmissionId
          OUTER APPLY (SELECT TOP (1) CONCAT_WS(' · ', w.Name, bd.Code) AS WardBed FROM ipd.AdmissionBed ab JOIN ipd.Bed bd ON bd.BedId = ab.BedId
                        JOIN ipd.Room rm ON rm.RoomId = bd.RoomId JOIN ipd.Ward w ON w.WardId = rm.WardId
                       WHERE ab.AdmissionId = r.AdmissionId ORDER BY CASE WHEN ab.ToAt IS NULL THEN 0 ELSE 1 END, ab.FromAt DESC) wb
          LEFT JOIN opd.Doctor d ON d.DoctorId = r.DoctorId
          LEFT JOIN sec.AppUser ru ON ru.Username = r.ReportedBy
          LEFT JOIN sec.AppUser vu ON vu.Username = r.VerifiedBy";

    /// <summary>
    /// The worklist: studies still open (ordered in the last 30 days), and studies verified or cancelled on the chosen day.
    /// status: ORDERED (to see), DONE (to report), REPORTED (to verify) …; modality: the service type code.
    /// </summary>
    public async Task<IEnumerable<RadStudyDto>> WorklistAsync(int facilityId, DateOnly? date, string? status, string? modality, string? q)
    {
        await using var c = await _db.OpenAsync();
        var t = Clean(q, 60);
        return await c.QueryAsync<RadStudyDto>(StudySql + @"
             WHERE r.FacilityId = @facilityId
               AND ((r.Status NOT IN ('VERIFIED', 'CANCELLED') AND r.OrderedAt >= DATEADD(DAY, -30, SYSUTCDATETIME()))
                    OR (r.Status = 'VERIFIED' AND CAST(DATEADD(MINUTE, @off, r.VerifiedAt) AS date) = @day))
               AND (@status IS NULL OR r.Status = @status OR (@status = 'ORDERED' AND r.Status = 'SCHEDULED'))
               AND (@modality IS NULL OR r.ModalityCode = @modality)
               AND (@t IS NULL OR r.AccessionNo = @t OR p.Uhid = @t OR p.Mobile = @t OR b.BillNo = @t OR ad.IpNo = @t
                    OR CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) LIKE '%' + @t + '%')
             ORDER BY CASE r.Status WHEN 'ARRIVED' THEN 0 WHEN 'DONE' THEN 1 WHEN 'REPORTED' THEN 2 WHEN 'SCHEDULED' THEN 3 WHEN 'ORDERED' THEN 4 ELSE 5 END,
                      CASE r.Priority WHEN 'URGENT' THEN 0 ELSE 1 END, ISNULL(r.ScheduledFor, r.OrderedAt)",
            new { facilityId, day = date ?? Today, off = _off, status = Clean(status, 10)?.ToUpperInvariant(), modality = Clean(modality, 20), t });
    }

    /// <summary>Counts for the module's task tiles.</summary>
    public async Task<object> CountsAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QuerySingleAsync(@"SELECT
              SUM(CASE WHEN Status IN ('ORDERED', 'SCHEDULED', 'ARRIVED') THEN 1 ELSE 0 END) AS toDo,
              SUM(CASE WHEN Status = 'DONE' THEN 1 ELSE 0 END) AS toReport,
              SUM(CASE WHEN Status = 'REPORTED' THEN 1 ELSE 0 END) AS toVerify,
              SUM(CASE WHEN IsCritical = 1 AND VerifiedAt >= DATEADD(HOUR, -48, SYSUTCDATETIME()) THEN 1 ELSE 0 END) AS critical
            FROM rad.Study WHERE FacilityId = @facilityId AND Status <> 'CANCELLED' AND OrderedAt >= DATEADD(DAY, -30, SYSUTCDATETIME())", new { facilityId });
    }

    public async Task<RadStudyDto> OneAsync(long id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await One(c, null, id, facilityId);
    }

    private static async Task<RadStudyDto> One(SqlConnection c, IDbTransaction? tx, long id, int facilityId) =>
        await c.QuerySingleOrDefaultAsync<RadStudyDto>(StudySql + " WHERE r.StudyId = @id AND r.FacilityId = @facilityId", new { id, facilityId }, tx)
        ?? throw new NotFound("Study not found");

    /// <summary>Verified reports of a patient, for the doctor.</summary>
    public async Task<IEnumerable<RadStudyDto>> PatientStudiesAsync(int facilityId, string uhid)
    {
        await using var c = await _db.OpenAsync();
        var list = (await c.QueryAsync<RadStudyDto>(StudySql + " WHERE r.FacilityId = @facilityId AND p.Uhid = @uhid AND r.Status <> 'CANCELLED' ORDER BY r.OrderedAt DESC",
            new { facilityId, uhid = Clean(uhid, 30) })).ToList();
        // Only a verified report is released to the doctor; a draft stays with the radiologist.
        foreach (var s in list.Where(s => s.Status != "VERIFIED")) { s.Technique = null; s.Findings = null; s.Impression = null; s.Addendum = null; s.IsCritical = false; }
        return list;
    }

    // ================================================================== steps

    private async Task<RadStudyDto> Step(long id, int facilityId, string by, string[] from, Func<SqlConnection, SqlTransaction, RadStudyDto, Task<object>> work, string action)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable);
        var s = await c.QuerySingleOrDefaultAsync<(string Status, string ServiceName)>("SELECT Status, ServiceName FROM rad.Study WITH (UPDLOCK) WHERE StudyId = @id AND FacilityId = @facilityId",
            new { id, facilityId }, tx);
        if (s.Status is null) throw new NotFound("Study not found");
        if (!from.Contains(s.Status)) throw new OpdConflict($"{s.ServiceName} is {s.Status.ToLowerInvariant()} now. Refresh the list.");
        var cur = await One(c, tx, id, facilityId);
        var changes = await work(c, tx, cur);
        await Audit(c, tx, "RadStudy", id.ToString(), "U", new { cur.Status }, changes, by, action);
        await tx.CommitAsync();
        return await One(c, null, id, facilityId);
    }

    public Task<RadStudyDto> ScheduleAsync(long id, RadSchedule b, int facilityId, string by) =>
        Step(id, facilityId, by, new[] { "ORDERED", "SCHEDULED" }, async (c, tx, _) =>
        {
            if (b.ScheduledFor is { } when && when < DateTime.UtcNow.AddMinutes(_off).AddDays(-1)) throw Invalid("scheduledFor", "Choose a time from today on");
            await c.ExecuteAsync("UPDATE rad.Study SET ScheduledFor = @when, Status = CASE WHEN @when IS NULL THEN 'ORDERED' ELSE 'SCHEDULED' END WHERE StudyId = @id",
                new { id, when = b.ScheduledFor }, tx);
            return new { b.ScheduledFor };
        }, "Scheduled");

    /// <summary>The patient has come: the study gets its accession number (R + date + running number).</summary>
    public Task<RadStudyDto> ArriveAsync(long id, int facilityId, string by) =>
        Step(id, facilityId, by, new[] { "ORDERED", "SCHEDULED" }, async (c, tx, _) =>
        {
            var p = new DynamicParameters();
            p.Add("@FacilityId", facilityId); p.Add("@CounterDate", Today.ToDateTime(TimeOnly.MinValue), DbType.Date);
            p.Add("@Kind", "RADACC"); p.Add("@ScopeId", 0); p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
            await c.ExecuteAsync("opd.usp_NextDailyNumber", p, tx, commandType: CommandType.StoredProcedure);
            var acc = "R" + Today.ToString("yyMMdd") + p.Get<int>("@Number").ToString("D4");
            await c.ExecuteAsync("UPDATE rad.Study SET Status = 'ARRIVED', AccessionNo = @acc, ArrivedAt = SYSUTCDATETIME(), ArrivedBy = @by WHERE StudyId = @id", new { id, acc, by }, tx);
            return new { accessionNo = acc };
        }, "Patient arrived");

    public Task<RadStudyDto> DoneAsync(long id, RadDone b, int facilityId, string by) =>
        Step(id, facilityId, by, new[] { "ARRIVED", "DONE" }, async (c, tx, cur) =>
        {
            if (b.Films is < 0 or > 50) throw Invalid("films", "Films: 0 to 50");
            if (cur.NeedsContrast && Clean(b.ContrastGiven, 120) is null) throw Invalid("contrastGiven", "This study is set up with contrast: write the contrast given (or 'none')");
            await c.ExecuteAsync(@"UPDATE rad.Study SET Status = 'DONE', DoneAt = ISNULL(DoneAt, SYSUTCDATETIME()), DoneBy = ISNULL(DoneBy, @by),
                    ContrastGiven = @contrast, Films = @films, TechNote = @note WHERE StudyId = @id",
                new { id, by, contrast = Clean(b.ContrastGiven, 120), films = (short?)b.Films, note = Clean(b.TechNote, 500) }, tx);
            return new { b.ContrastGiven, b.Films };
        }, "Study done");

    /// <summary>The report: saved as a draft (REPORTED), or verified. The impression is needed to verify.</summary>
    public Task<RadStudyDto> ReportAsync(long id, RadReport b, int facilityId, string by, bool mayVerify) =>
        Step(id, facilityId, by, new[] { "DONE", "REPORTED" }, async (c, tx, cur) =>
        {
            var verify = b.Verify == true;
            if (verify && !mayVerify) throw new OpdConflict("You may write the report but not verify it.");
            var findings = Clean(b.Findings, 20000); var impression = Clean(b.Impression, 2000);
            if (findings is null && impression is null) throw Invalid("findings", "Write the findings or the impression");
            if (verify && impression is null) throw Invalid("impression", "Write the impression before verifying");
            await c.ExecuteAsync(@"UPDATE rad.Study SET Technique = @tech, Findings = @findings, Impression = @impression, IsCritical = @crit,
                    ReportedAt = SYSUTCDATETIME(), ReportedBy = @by, Status = @status,
                    VerifiedAt = CASE WHEN @verify = 1 THEN SYSUTCDATETIME() END, VerifiedBy = CASE WHEN @verify = 1 THEN @by END
                 WHERE StudyId = @id",
                new { id, tech = Clean(b.Technique, 2000), findings, impression, crit = b.IsCritical == true, by, verify, status = verify ? "VERIFIED" : "REPORTED" }, tx);
            // A ward order is done once its study is verified.
            if (verify)
                await c.ExecuteAsync(@"UPDATE n SET Status = 'DONE', DoneAt = SYSUTCDATETIME(), DoneBy = @by, DoneNote = N'Radiology report verified'
                      FROM nur.[Order] n JOIN rad.Study r ON r.NurOrderId = n.OrderId
                     WHERE r.StudyId = @id AND n.Status = 'ORDERED'
                       AND NOT EXISTS (SELECT 1 FROM rad.Study x WHERE x.NurOrderId = n.OrderId AND x.Status NOT IN ('VERIFIED', 'CANCELLED'))", new { id, by }, tx);
            return new { verify, critical = b.IsCritical == true };
        }, b.Verify == true ? "Report verified" : "Report saved");

    /// <summary>Re-opens a verified report (a radiologist, with a reason) — or adds an addendum, which keeps it verified.</summary>
    public Task<RadStudyDto> AddendumAsync(long id, RadText b, int facilityId, string by) =>
        Step(id, facilityId, by, new[] { "VERIFIED" }, async (c, tx, cur) =>
        {
            var text = Clean(b.Text, 2000) ?? throw Invalid("text", "Write the addendum");
            var stamp = DateTime.UtcNow.AddMinutes(_off).ToString("dd-MM-yyyy HH:mm");
            var all = (cur.Addendum is null ? "" : cur.Addendum + "\n") + $"[{stamp}, {by}] {text}";
            if (all.Length > 2000) throw Invalid("text", "The addenda are too long; re-open the report instead");
            await c.ExecuteAsync("UPDATE rad.Study SET Addendum = @all WHERE StudyId = @id", new { id, all }, tx);
            return new { addendum = text };
        }, "Addendum");

    public Task<RadStudyDto> ReopenAsync(long id, RadText b, int facilityId, string by) =>
        Step(id, facilityId, by, new[] { "VERIFIED" }, async (c, tx, _) =>
        {
            var why = Clean(b.Text, 200) ?? throw Invalid("text", "Give the reason for re-opening the report");
            await c.ExecuteAsync("UPDATE rad.Study SET Status = 'REPORTED', VerifiedAt = NULL, VerifiedBy = NULL WHERE StudyId = @id", new { id }, tx);
            return new { reopened = why };
        }, "Report re-opened");

    public Task<RadStudyDto> DispatchAsync(long id, RadText b, int facilityId, string by) =>
        Step(id, facilityId, by, new[] { "VERIFIED" }, async (c, tx, _) =>
        {
            var to = Clean(b.Text, 120) ?? "Patient";
            await c.ExecuteAsync("UPDATE rad.Study SET DispatchedAt = SYSUTCDATETIME(), DispatchedTo = @to WHERE StudyId = @id", new { id, to }, tx);
            return new { dispatchedTo = to };
        }, "Report handed over");

    // ================================================================== masters

    private const string TemplateSql = @"SELECT t.TemplateId AS Id, t.Name, t.ModalityCode, st.Name AS ModalityName, t.Technique, t.Findings, t.Impression, t.IsActive AS Active,
            (SELECT COUNT(*) FROM rad.TestSetup x WHERE x.TemplateId = t.TemplateId) AS UsedBy
          FROM rad.Template t OUTER APPLY (SELECT TOP (1) Name FROM bill.ServiceType s WHERE s.Code = t.ModalityCode) st";

    public async Task<IEnumerable<RadTemplateDto>> TemplatesAsync(bool all)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<RadTemplateDto>(TemplateSql + " WHERE (@all = 1 OR t.IsActive = 1) ORDER BY t.Name", new { all });
    }

    public async Task<RadTemplateDto> SaveTemplateAsync(int? id, RadTemplateEdit b, string by)
    {
        var name = Clean(b.Name, 120) ?? throw Invalid("name", "Give the template a name");
        var mod = Clean(b.ModalityCode, 20);
        var findings = Clean(b.Findings, 20000); var impression = Clean(b.Impression, 2000);
        if (findings is null && impression is null) throw Invalid("findings", "Write the findings or the impression");
        await using var c = await _db.OpenAsync();
        if (mod is not null && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bill.ServiceType WHERE Code = @mod AND GroupCode = 'RAD'", new { mod }) == 0)
            throw Invalid("modalityCode", "Choose the modality from the list");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM rad.Template WHERE Name = @name AND (@id IS NULL OR TemplateId <> @id)", new { name, id }) > 0)
            throw Invalid("name", $"There is already a template called '{name}'");
        var p = new { id, name, mod, tech = Clean(b.Technique, 2000), findings, impression, active = b.Active ?? true, by };
        if (id is null)
            id = await c.ExecuteScalarAsync<int>(@"INSERT rad.Template (Name, ModalityCode, Technique, Findings, Impression, IsActive, CreatedBy) OUTPUT INSERTED.TemplateId
                VALUES (@name, @mod, @tech, @findings, @impression, @active, @by)", p);
        else if (await c.ExecuteAsync(@"UPDATE rad.Template SET Name = @name, ModalityCode = @mod, Technique = @tech, Findings = @findings, Impression = @impression,
                IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE TemplateId = @id", p) == 0) throw new NotFound("Template not found");
        await Audit(c, null, "RadTemplate", id.ToString()!, "U", null, new { name, mod, p.active }, by);
        return await c.QuerySingleAsync<RadTemplateDto>(TemplateSql + " WHERE t.TemplateId = @id", new { id });
    }

    public async Task<IEnumerable<RadTestDto>> TestsAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<RadTestDto>(@"SELECT s.ServiceId, s.Code, s.Name, st.Code AS ModalityCode, st.Name AS ModalityName, s.Price, s.IsActive AS Active,
                ts.TemplateId, t.Name AS TemplateName, ts.Preparation, ISNULL(ts.NeedsContrast, 0) AS NeedsContrast
              FROM bill.Service s LEFT JOIN bill.ServiceType st ON st.ServiceTypeId = s.ServiceTypeId
              LEFT JOIN rad.TestSetup ts ON ts.ServiceId = s.ServiceId LEFT JOIN rad.Template t ON t.TemplateId = ts.TemplateId
             WHERE s.FacilityId = @facilityId AND s.GroupCode = 'RAD' ORDER BY st.SortOrder, s.Name", new { facilityId });
    }

    public async Task<RadTestDto> SaveTestAsync(int serviceId, RadTestEdit b, int facilityId, string by)
    {
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bill.Service WHERE ServiceId = @serviceId AND FacilityId = @facilityId AND GroupCode = 'RAD'", new { serviceId, facilityId }) == 0)
            throw new NotFound("Radiology service not found");
        if (b.TemplateId is { } tid && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM rad.Template WHERE TemplateId = @tid", new { tid }) == 0)
            throw Invalid("templateId", "Choose the template from the list");
        await c.ExecuteAsync(@"MERGE rad.TestSetup AS t USING (SELECT @serviceId AS ServiceId) s ON t.ServiceId = s.ServiceId
            WHEN MATCHED THEN UPDATE SET TemplateId = @tid, Preparation = @prep, NeedsContrast = @contrast, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
            WHEN NOT MATCHED THEN INSERT (ServiceId, TemplateId, Preparation, NeedsContrast, UpdatedBy) VALUES (@serviceId, @tid, @prep, @contrast, @by);",
            new { serviceId, tid = b.TemplateId, prep = Clean(b.Preparation, 500), contrast = b.NeedsContrast == true, by });
        await Audit(c, null, "RadTest", serviceId.ToString(), "U", null, new { b.TemplateId, b.NeedsContrast }, by);
        return (await TestsAsync(facilityId)).First(x => x.ServiceId == serviceId);
    }
}
