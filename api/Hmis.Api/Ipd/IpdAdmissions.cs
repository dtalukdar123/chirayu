using System.Data;
using Dapper;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Ipd;

/// <summary>
/// Admission desk (change 030): admit a patient to a bed, advance deposits, cancel an admission made in error,
/// admission advice from the OPD doctor, and who is in which bed for the bed board.
///   IP number IP000001, continuous for the unit (never restarts). Deposit receipt DEP/26-27/000001.
///   Who pays is copied from the patient's payer at the moment of admission.
///   A scheme or company covers a ward class (EntitledClassCode); a bed of a higher room class is an upgrade and needs
///   the patient's written consent (the difference is the patient's to pay in the IP bill).
///   Clinical classes (HDU, ICU, NICU …) are never upgrades: the doctor decides those.
/// </summary>
public sealed partial class IpdService
{
    private static readonly string[] DepositModes = { "CASH", "CARD", "UPI", "CHEQUE", "NEFT" };
    private static readonly string[] PayerTypes = { "CASH", "CORP", "INS", "GOV", "FREE" };
    /// <summary>WARD_CLASS sort orders up to here are room classes (general … suite); above are clinical units.</summary>
    private const int RoomClassMaxRank = 50;

    private DateTime LocalNow => DateTime.UtcNow.AddMinutes(_utcOffsetMinutes);
    private string FinancialYear { get { var n = LocalNow; var s = n.Month >= 4 ? n.Year : n.Year - 1; return $"{s % 100:D2}-{(s + 1) % 100:D2}"; } }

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

    // ================================================================== beds free to admit into

    private const string FreeBedSql = @"
        SELECT bd.BedId, bd.Code, bd.Label, w.WardId, w.Code AS WardCode, w.Name AS WardName, f.Name AS FloorName,
               CASE WHEN r.IsOpenBay = 1 THEN NULL ELSE r.RoomNo END AS RoomNo, r.IsOpenBay, r.IsIsolation,
               w.GenderPolicy, w.AgeGroup, bt.BedTypeId, bt.Name AS BedTypeName, bt.WardClassCode, wc.Name AS WardClassName,
               ISNULL(wc.SortOrder, 0) AS ClassRank, bt.MinimumAdvance, bt.IsCritical, bt.IsTransit
          FROM ipd.Bed bd
          JOIN ipd.Room r ON r.RoomId = bd.RoomId AND r.IsActive = 1
          JOIN ipd.Ward w ON w.WardId = r.WardId AND w.IsActive = 1
          LEFT JOIN ipd.Floor f ON f.FloorId = w.FloorId
          JOIN ipd.BedType bt ON bt.BedTypeId = bd.BedTypeId
          LEFT JOIN core.LookupValue wc ON wc.TypeCode = 'WARD_CLASS' AND wc.Code = bt.WardClassCode
         WHERE bd.FacilityId = @facilityId AND bd.Status = 'ACTIVE'
           AND NOT EXISTS (SELECT 1 FROM ipd.AdmissionBed ab WHERE ab.BedId = bd.BedId AND ab.ToAt IS NULL)
           AND NOT EXISTS (SELECT 1 FROM ipd.BedRetention rt WHERE rt.BedId = bd.BedId AND rt.ReleasedAt IS NULL)
           AND NOT EXISTS (SELECT 1 FROM ipd.BedBooking bb WHERE bb.BedId = bd.BedId AND bb.Status = 'BOOKED'
                            AND SYSUTCDATETIME() >= DATEADD(hour, -4, bb.ExpectedAt) AND SYSUTCDATETIME() < DATEADD(hour, 6, bb.ExpectedAt))";   // change 093: held beds

    /// <summary>Free beds, optionally only those a patient of this gender may go to, or of one ward or class.</summary>
    public async Task<IEnumerable<FreeBedDto>> FreeBedsAsync(int facilityId, string? gender, int? wardId, string? wardClass, long? bookingId = null)
    {
        await using var c = await _db.OpenAsync();
        var g = Upper(gender, 1);
        var sql = bookingId is null ? FreeBedSql : FreeBedSql.Replace("bb.Status = 'BOOKED'", "bb.Status = 'BOOKED' AND bb.BookingId <> @bookingId");   // the bed held for this booking counts as free for it
        return await c.QueryAsync<FreeBedDto>(sql + @"
           AND (@wardId IS NULL OR w.WardId = @wardId) AND (@wardClass IS NULL OR bt.WardClassCode = @wardClass)
           AND (@g IS NULL OR w.GenderPolicy = 'ANY' OR (w.GenderPolicy = 'MALE' AND @g = 'M') OR (w.GenderPolicy = 'FEMALE' AND @g = 'F'))
         ORDER BY w.SortOrder, w.Name, r.SortOrder, bd.SortOrder, bd.Code",
            new { facilityId, wardId, wardClass = Upper(wardClass, 20), g, bookingId });
    }

    // ================================================================== the patient, as the desk sees them before admitting

    internal sealed class AdmitPatientRow
    {
        public long PatientId { get; set; }
        public string Uhid { get; set; } = "";
        public string Name { get; set; } = "";
        public string? GenderCode { get; set; }
        public DateOnly? DateOfBirth { get; set; }
        public bool IsDobEstimated { get; set; }
        public string? Mobile { get; set; }
        public bool IsVip { get; set; }
        public bool IsDeceased { get; set; }
        public string? Allergies { get; set; }
        public string PayerType { get; set; } = "CASH";
        public string? PayerTypeCode { get; set; }
        public int? PayerId { get; set; }
        public string? PayerName { get; set; }
        public string? SchemeCode { get; set; }
        public string? SchemeName { get; set; }
        public string? PolicyNumber { get; set; }
        public string? MemberId { get; set; }
        public DateOnly? ValidTill { get; set; }
        public string? KinName { get; set; }
        public string? KinRelation { get; set; }
        public string? KinPhone { get; set; }
        public long? OpenAdmissionId { get; set; }
        public string? OpenIpNo { get; set; }
    }

    private static Task<AdmitPatientRow?> FindAdmitPatient(SqlConnection c, IDbTransaction? tx, string uhid) =>
        c.QuerySingleOrDefaultAsync<AdmitPatientRow>(@"
            SELECT p.PatientId, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS Name, p.GenderCode, p.DateOfBirth, p.IsDobEstimated,
                   p.Mobile, p.IsVip, p.IsDeceased, pc.Allergies,
                   ISNULL(pp.PayerType, 'CASH') AS PayerType, ISNULL(pp.PayerTypeCode, ISNULL(pp.PayerType, 'CASH')) AS PayerTypeCode, pp.PayerId, py.Name AS PayerName, pp.SchemeCode, sc.Name AS SchemeName,
                   pp.PolicyNumber, pp.MemberId, pp.ValidTill,
                   k.Name AS KinName, k.RelationCode AS KinRelation, k.Phone AS KinPhone,
                   oa.AdmissionId AS OpenAdmissionId, oa.IpNo AS OpenIpNo
              FROM pat.Patient p
              LEFT JOIN emr.PatientClinical pc ON pc.PatientId = p.PatientId
              OUTER APPLY (SELECT TOP 1 x.PayerType, x.PayerTypeCode, x.PayerId, x.SchemeCode, x.PolicyNumber, x.MemberId, x.ValidTill FROM pat.PatientPayer x
                            WHERE x.PatientId = p.PatientId AND x.IsActive = 1 ORDER BY x.IsDefault DESC, x.PatientPayerId DESC) pp
              LEFT JOIN core.Payer py ON py.PayerId = pp.PayerId
              LEFT JOIN core.LookupValue sc ON sc.TypeCode = 'GOV_SCHEME' AND sc.Code = pp.SchemeCode
              OUTER APPLY (SELECT TOP 1 x.Name, x.RelationCode, x.Phone FROM pat.PatientKin x WHERE x.PatientId = p.PatientId
                            ORDER BY x.IsEmergencyContact DESC, x.SortOrder, x.PatientKinId) k
              OUTER APPLY (SELECT TOP 1 a.AdmissionId, a.IpNo FROM ipd.Admission a WHERE a.PatientId = p.PatientId AND a.Status = 'ADMITTED') oa
             WHERE p.Uhid = @uhid AND p.MergedIntoPatientId IS NULL", new { uhid }, tx);

    /// <summary>The patient with who pays, next of kin (as the default attendant), any open admission and open advice.</summary>
    public async Task<object> AdmitPatientAsync(int facilityId, string? uhid)
    {
        var u = Upper(uhid, 20) ?? throw Invalid("uhid", "Enter the UHID");
        await using var c = await _db.OpenAsync();
        var p = await FindAdmitPatient(c, null, u) ?? throw new NotFound($"No patient with UHID {u}");
        var advice = await c.QueryAsync<AdviceDto>(AdviceSql + " WHERE a.FacilityId = @facilityId AND a.PatientId = @pid AND a.Status = 'OPEN' ORDER BY a.CreatedAt DESC",
            new { facilityId, pid = p.PatientId });
        return new { patient = p, advice };
    }

    // ================================================================== admit

    private sealed class DoctorRow { public int DepartmentId { get; set; } public bool IsActive { get; set; } }
    private sealed class AdviceRow { public long PatientId { get; set; } public string Status { get; set; } = ""; public long? VisitId { get; set; } }
    private sealed class AdmissionRow { public string IpNo { get; set; } = ""; public string Status { get; set; } = ""; public DateTime AdmittedAt { get; set; } public long? AdviceId { get; set; } }

    public async Task<AdmissionDto> AdmitAsync(AdmitRequest r, int facilityId, string by)
    {
        var uhid = Upper(r.Uhid, 20) ?? throw Invalid("uhid", "Choose the patient");
        if (r.BedId is not { } bedId) throw Invalid("bedId", "Choose a bed");
        if (r.DoctorId is not { } doctorId) throw Invalid("doctorId", "Choose the admitting consultant");
        var type = Upper(r.AdmissionTypeCode, 20) ?? "PLANNED";
        var source = Upper(r.SourceCode, 20) ?? (r.AdviceId is null ? "DIRECT" : "OPD");
        var diagnosis = Clean(r.Diagnosis, 300);
        var mlcNo = Clean(r.MlcNo, 40);
        var isMlc = r.IsMlc == true;
        var attendant = Clean(r.AttendantName, 100);
        var attMobile = Clean(r.AttendantMobile, 15);
        if (attMobile is not null && !System.Text.RegularExpressions.Regex.IsMatch(attMobile, @"^[6-9]\d{9}$")) throw Invalid("attendantMobile", "Attendant's mobile: 10 digits");
        if (r.ExpectedDays is < 0 or > 365) throw Invalid("expectedDays", "Expected stay: 0 to 365 days");
        if (isMlc && mlcNo is null) throw Invalid("mlcNo", "Enter the MLC number (or untick medico-legal case)");
        var dep = CheckDeposit(r.Deposit, optional: true);

        await using var c = await _db.OpenAsync();
        if (!await LookupOk(c, null, "ADMISSION_TYPE", type)) throw Invalid("admissionTypeCode", "Choose the admission type");
        if (!await LookupOk(c, null, "ADMISSION_SOURCE", source)) throw Invalid("sourceCode", "Choose where the admission comes from");
        var relation = Upper(r.AttendantRelation, 20);
        if (relation is not null && !await LookupOk(c, null, "RELATION", relation)) throw Invalid("attendantRelation", "Choose the attendant's relation");

        long newId;
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        try
        {
            var p = await FindAdmitPatient(c, tx, uhid) ?? throw Invalid("uhid", $"No patient with UHID {uhid}");
            if (p.IsDeceased) throw Invalid("uhid", "This patient is recorded as deceased");
            if (p.OpenIpNo is not null) throw new OpdConflict($"{p.Name} is already admitted ({p.OpenIpNo}). Transfer the bed instead.");

            var doc = await c.QuerySingleOrDefaultAsync<DoctorRow>(
                "SELECT DepartmentId, IsActive FROM opd.Doctor WHERE DoctorId = @doctorId AND FacilityId = @facilityId", new { doctorId, facilityId }, tx);
            if (doc is null || !doc.IsActive) throw Invalid("doctorId", "Choose an active consultant of this unit");
            var deptId = r.DepartmentId ?? doc.DepartmentId;
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE DepartmentId = @deptId AND FacilityId = @facilityId AND IsActive = 1", new { deptId, facilityId }, tx) == 0)
                throw Invalid("departmentId", "Choose an active department of this unit");

            // advice from OPD, if the admission answers one
            long? visitId = r.VisitId;
            if (r.AdviceId is { } adviceId)
            {
                var adv = await c.QuerySingleOrDefaultAsync<AdviceRow>(
                    "SELECT PatientId, Status, VisitId FROM emr.AdmissionAdvice WITH (UPDLOCK) WHERE AdviceId = @adviceId AND FacilityId = @facilityId", new { adviceId, facilityId }, tx);
                if (adv is null || adv.PatientId != p.PatientId) throw Invalid("adviceId", "That admission advice is not for this patient");
                if (adv.Status != "OPEN") throw new OpdConflict("That admission advice has already been dealt with");
                visitId ??= adv.VisitId;
            }

            // a bed booking the admission answers (change 093): closed here, so the bed it held is free for this patient
            if (r.BookingId is { } bookingId)
            {
                var bk = await c.QuerySingleOrDefaultAsync<(long PatientId, string Status)>(
                    "SELECT PatientId, Status FROM ipd.BedBooking WITH (UPDLOCK) WHERE BookingId = @bookingId AND FacilityId = @facilityId", new { bookingId, facilityId }, tx);
                if (bk.Status is null || bk.PatientId != p.PatientId) throw Invalid("bookingId", "That bed booking is not for this patient");
                if (bk.Status != "BOOKED") throw new OpdConflict("That bed booking is already closed");
                await c.ExecuteAsync("UPDATE ipd.BedBooking SET Status = 'ADMITTED', ClosedAt = SYSUTCDATETIME(), ClosedBy = @by WHERE BookingId = @bookingId", new { bookingId, by }, tx);
            }

            // the bed: locked so that two desks cannot take it at once
            var bed = await c.QuerySingleOrDefaultAsync<FreeBedDto>(FreeBedSql.Replace("FROM ipd.Bed bd", "FROM ipd.Bed bd WITH (UPDLOCK, HOLDLOCK)") + " AND bd.BedId = @bedId",
                new { facilityId, bedId }, tx);
            if (bed is null) throw new OpdConflict("That bed is no longer free. Choose another.");
            if ((bed.GenderPolicy == "MALE" && p.GenderCode == "F") || (bed.GenderPolicy == "FEMALE" && p.GenderCode == "M"))
                throw Invalid("bedId", $"{bed.WardName} is a {bed.GenderPolicy.ToLowerInvariant()} ward");

            // who pays, and the class they cover
            string? entitled = null;
            var upgrade = false;
            if (p.PayerType != "CASH")
            {
                entitled = Upper(r.EntitledClassCode, 20);
                if (entitled is null && p.PayerType == "GOV") throw Invalid("entitledClassCode", $"Choose the ward class {p.SchemeName ?? p.SchemeCode} covers");
                if (entitled is not null)
                {
                    var rank = await c.ExecuteScalarAsync<int?>("SELECT SortOrder FROM core.LookupValue WHERE TypeCode = 'WARD_CLASS' AND Code = @entitled AND IsActive = 1", new { entitled }, tx)
                               ?? throw Invalid("entitledClassCode", "Choose a ward class");
                    upgrade = bed.ClassRank <= RoomClassMaxRank && rank <= RoomClassMaxRank && bed.ClassRank > rank;
                    if (upgrade && r.UpgradeConsent != true)
                        throw Invalid("upgradeConsent", $"The bed is {bed.WardClassName}, above the covered class. Take the patient's written consent to pay the difference, then tick it.");
                }
            }
            if (p.PayerType is "CORP" or "INS" && p.PayerId is null) throw Invalid("uhid", "The patient's company or insurer is missing: correct the registration");

            var ipNo = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "IPNO");
            var now = DateTime.UtcNow;
            var id = await c.ExecuteScalarAsync<long>(@"
                INSERT ipd.Admission (IpNo, FacilityId, PatientId, AdmittedAt, AdmissionTypeCode, SourceCode, VisitId, AdviceId, DepartmentId, DoctorId, Diagnosis,
                                      PayerType, PayerTypeCode, PayerId, SchemeCode, PolicyNumber, MemberId, EntitledClassCode, UpgradeConsent, IsMlc, MlcNo,
                                      AttendantName, AttendantRelation, AttendantMobile, ExpectedDays, Remarks, CreatedBy)
                OUTPUT INSERTED.AdmissionId
                VALUES (@ipNo, @facilityId, @pid, @now, @type, @source, @visitId, @adviceId, @deptId, @doctorId, @diagnosis,
                        @payerType, @payerTypeCode, @payerId, @scheme, @policy, @member, @entitled, @upgrade, @isMlc, @mlcNo,
                        @attendant, @relation, @attMobile, @days, @remarks, @by)",
                new
                {
                    ipNo, facilityId, pid = p.PatientId, now, type, source, visitId, adviceId = r.AdviceId, deptId, doctorId, diagnosis,
                    payerType = PayerTypes.Contains(p.PayerType) ? p.PayerType : "CASH", payerTypeCode = p.PayerTypeCode, payerId = p.PayerId, scheme = p.SchemeCode, policy = p.PolicyNumber, member = p.MemberId,
                    entitled, upgrade = upgrade && r.UpgradeConsent == true, isMlc, mlcNo = isMlc ? mlcNo : null,
                    attendant, relation, attMobile, days = r.ExpectedDays, remarks = Clean(r.Remarks, 300), by
                }, tx);
            await c.ExecuteAsync("INSERT ipd.AdmissionBed (AdmissionId, BedId, FromAt, Reason, CreatedBy) VALUES (@id, @bedId, @now, 'ADMIT', @by)", new { id, bedId, now, by }, tx);
            if (r.BookingId is { } bkId)
            {
                await c.ExecuteAsync("UPDATE ipd.BedBooking SET AdmissionId = @id WHERE BookingId = @bkId", new { id, bkId }, tx);
                await c.ExecuteAsync("UPDATE ipd.PreAuth SET AdmissionId = @id WHERE BookingId = @bkId AND AdmissionId IS NULL", new { id, bkId }, tx);
            }
            if (r.AdviceId is { } aid)
                await c.ExecuteAsync("UPDATE emr.AdmissionAdvice SET Status = 'ADMITTED', AdmissionId = @id WHERE AdviceId = @aid", new { id, aid }, tx);
            if (dep is { } d) await InsertDeposit(c, tx, facilityId, id, d, by);
            await Audit(c, tx, "ipd.Admission", ipNo, "C", null, new { what = "admitted", uhid, bed = bed.Code, type, source, doctorId, p.PayerType, entitled, upgrade, deposit = dep?.Amount }, by);
            await tx.CommitAsync();
            newId = id;
        }
        catch (SqlException e) when (e.Number is 2601 or 2627)
        {
            await tx.RollbackAsync();
            throw new OpdConflict(e.Message.Contains("OpenBed") ? "Someone has just put a patient in that bed. Choose another." : "This patient has just been admitted from another desk.");
        }
        catch { await tx.RollbackAsync(); throw; }

        return await LoadAdmission(c, facilityId, newId) ?? throw new NotFound("Admission not found");
    }

    // ================================================================== deposits

    private static (string Mode, decimal Amount, string? Reference)? CheckDeposit(DepositInput? d, bool optional)
    {
        if (d is null || (d.Amount is null or 0 && optional)) return optional ? null : throw Invalid("amount", "Enter the deposit amount");
        var mode = (d.Mode ?? "CASH").Trim().ToUpperInvariant();
        if (!DepositModes.Contains(mode)) throw Invalid("mode", "Choose how the deposit is paid");
        if (d.Amount is not { } amt || amt <= 0 || amt > 99_99_999) throw Invalid("amount", "Deposit: more than 0 and up to 99,99,999");
        if (decimal.Round(amt, 2) != amt) throw Invalid("amount", "Deposit: rupees and paise only");
        var refNo = (d.Reference ?? "").Trim();
        if (mode != "CASH" && refNo.Length == 0) throw Invalid("reference", $"Enter the {mode switch { "CARD" => "card slip", "UPI" => "UPI transaction", "CHEQUE" => "cheque", _ => "NEFT/UTR" }} number");
        return (mode, amt, refNo.Length == 0 ? null : refNo.Length > 60 ? refNo[..60] : refNo);
    }

    private async Task<string> InsertDeposit(SqlConnection c, IDbTransaction tx, int facilityId, long admissionId, (string Mode, decimal Amount, string? Reference) d, string by)
    {
        var fy = FinancialYear;
        var receiptNo = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "DEPOSIT");
        await c.ExecuteAsync("INSERT ipd.Deposit (AdmissionId, ReceiptNo, Mode, Amount, Reference, ReceivedBy) VALUES (@admissionId, @receiptNo, @mode, @amount, @reference, @by)",
            new { admissionId, receiptNo, mode = d.Mode, amount = d.Amount, reference = d.Reference, by }, tx);
        await Audit(c, tx, "ipd.Deposit", receiptNo, "C", null, new { what = "deposit received", admissionId, d.Mode, d.Amount, d.Reference }, by);
        return receiptNo;
    }

    public async Task<DepositDto> AddDepositAsync(long admissionId, DepositInput body, int facilityId, string by)
    {
        var d = CheckDeposit(body, optional: false)!.Value;
        await using var c = await _db.OpenAsync();
        string no;
        await using (var tx = (SqlTransaction)await c.BeginTransactionAsync())
        {
            try
            {
                var st = await c.ExecuteScalarAsync<string?>("SELECT Status FROM ipd.Admission WITH (UPDLOCK) WHERE AdmissionId = @admissionId AND FacilityId = @facilityId", new { admissionId, facilityId }, tx)
                         ?? throw new NotFound("Admission not found");
                if (st != "ADMITTED") throw new OpdConflict("Deposits are taken only while the patient is admitted");
                no = await InsertDeposit(c, tx, facilityId, admissionId, d, by);
                await tx.CommitAsync();
            }
            catch { await tx.RollbackAsync(); throw; }
        }
        return await c.QuerySingleAsync<DepositDto>(DepositSql + " WHERE d.ReceiptNo = @no", new { no });
    }

    /// <summary>Cancel a deposit received in error (money handed back). Same day only; later, refund it in the final bill.</summary>
    public async Task<DepositDto> CancelDepositAsync(long depositId, string? reason, int facilityId, string by)
    {
        var why = Clean(reason, 200) ?? throw Invalid("reason", "Say why the deposit is cancelled");
        await using var c = await _db.OpenAsync();
        var row = await c.QuerySingleOrDefaultAsync<DepositDto>(DepositSql + " JOIN ipd.Admission a ON a.AdmissionId = d.AdmissionId WHERE d.DepositId = @depositId AND a.FacilityId = @facilityId",
            new { depositId, facilityId }) ?? throw new NotFound("Deposit not found");
        if (row.Status != "OK") throw new OpdConflict("This deposit is already cancelled");
        if (DateOnly.FromDateTime(row.ReceivedAt.AddMinutes(_utcOffsetMinutes)) != Today)
            throw new OpdConflict("Only a deposit taken today can be cancelled. Refund it in the final bill.");
        await c.ExecuteAsync("UPDATE ipd.Deposit SET Status = 'CANCELLED', CancelReason = @why WHERE DepositId = @depositId AND Status = 'OK'", new { depositId, why });
        await Audit(c, null, "ipd.Deposit", row.ReceiptNo, "U", new { row.Amount, row.Mode, status = "OK" }, new { what = "deposit cancelled", status = "CANCELLED", why }, by);
        row.Status = "CANCELLED"; row.CancelReason = why;
        return row;
    }

    // ================================================================== cancel an admission made in error

    public async Task<AdmissionDto> CancelAdmissionAsync(long id, string? reason, int facilityId, string by)
    {
        var why = Clean(reason, 200) ?? throw Invalid("reason", "Say why the admission is cancelled");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        try
        {
            var a = await c.QuerySingleOrDefaultAsync<AdmissionRow>(
                "SELECT IpNo, Status, AdmittedAt, AdviceId FROM ipd.Admission WITH (UPDLOCK) WHERE AdmissionId = @id AND FacilityId = @facilityId", new { id, facilityId }, tx)
                ?? throw new NotFound("Admission not found");
            if (a.Status != "ADMITTED") throw new OpdConflict("Only a current admission can be cancelled");
            if (DateTime.UtcNow - a.AdmittedAt > TimeSpan.FromHours(24)) throw new OpdConflict("An admission can be cancelled only within 24 hours. After that, discharge the patient.");
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ipd.Deposit WHERE AdmissionId = @id AND Status = 'OK'", new { id }, tx) > 0)
                throw new OpdConflict("Cancel (hand back) the deposits first");
            await c.ExecuteAsync("UPDATE ipd.Admission SET Status = 'CANCELLED', CancelReason = @why, UpdatedAt = sysutcdatetime(), UpdatedBy = @by WHERE AdmissionId = @id", new { id, why, by }, tx);
            await c.ExecuteAsync("UPDATE ipd.AdmissionBed SET ToAt = sysutcdatetime() WHERE AdmissionId = @id AND ToAt IS NULL", new { id }, tx);
            await c.ExecuteAsync(@"UPDATE ipd.BedRetention SET ReleasedAt = sysutcdatetime(), ReleasedBy = @by, ReleaseReason = N'Admission cancelled' WHERE AdmissionId = @id AND ReleasedAt IS NULL",
                new { id, by }, tx);   // change 093
            if (a.AdviceId is { } aid) await c.ExecuteAsync("UPDATE emr.AdmissionAdvice SET Status = 'OPEN', AdmissionId = NULL WHERE AdviceId = @aid", new { aid }, tx);
            await Audit(c, tx, "ipd.Admission", a.IpNo, "U", new { a.Status }, new { what = "admission cancelled", status = "CANCELLED", why }, by);
            await tx.CommitAsync();
        }
        catch { await tx.RollbackAsync(); throw; }
        return await LoadAdmission(c, facilityId, id) ?? throw new NotFound("Admission not found");
    }

    // ================================================================== reading admissions

    private const string DepositSql = @"SELECT d.DepositId AS Id, d.AdmissionId, d.ReceiptNo, d.Mode, d.Amount, d.Reference, d.ReceivedAt, d.ReceivedBy, d.Status, d.CancelReason FROM ipd.Deposit d";

    private const string AdmissionSql = @"
        SELECT a.AdmissionId AS Id, a.IpNo, a.PatientId, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS Name, p.GenderCode, p.DateOfBirth, p.IsDobEstimated,
               p.Mobile, p.BloodGroupCode, CONCAT_WS(', ', ad.Line1, ad.Line2, ad.Locality, ad.City) AS Address, pc.Allergies, p.IsVip,
               a.AdmittedAt, a.AdmissionTypeCode, lt.Name AS AdmissionTypeName, a.SourceCode, ls.Name AS SourceName, a.VisitId, a.AdviceId,
               a.DepartmentId, dp.Name AS DepartmentName, a.DoctorId, doc.FullName AS DoctorName, a.Diagnosis,
               a.PayerType, a.PayerId, py.Name AS PayerName, a.SchemeCode, sc.Name AS SchemeName, a.PolicyNumber, a.MemberId,
               a.EntitledClassCode, ec.Name AS EntitledClassName, a.UpgradeConsent, a.IsMlc, a.MlcNo,
               a.AttendantName, a.AttendantRelation, a.AttendantMobile, a.ExpectedDays, a.Remarks, a.Status, a.CancelReason, a.DischargedAt, a.CreatedBy,
               b.BedId, bd.Code AS BedCode, w.Name AS WardName, CASE WHEN r.IsOpenBay = 1 THEN NULL ELSE r.RoomNo END AS RoomNo,
               bt.Name AS BedTypeName, bt.WardClassCode AS BedClassCode, bc.Name AS BedClassName, ISNULL(bt.MinimumAdvance, 0) AS MinimumAdvance,
               ISNULL((SELECT SUM(x.Amount) FROM ipd.Deposit x WHERE x.AdmissionId = a.AdmissionId AND x.Status = 'OK'), 0) AS DepositTotal
          FROM ipd.Admission a
          JOIN pat.Patient p ON p.PatientId = a.PatientId
          LEFT JOIN pat.PatientAddress ad ON ad.PatientId = p.PatientId AND ad.AddressType = 'PRESENT'
          LEFT JOIN emr.PatientClinical pc ON pc.PatientId = p.PatientId
          LEFT JOIN core.LookupValue lt ON lt.TypeCode = 'ADMISSION_TYPE' AND lt.Code = a.AdmissionTypeCode
          LEFT JOIN core.LookupValue ls ON ls.TypeCode = 'ADMISSION_SOURCE' AND ls.Code = a.SourceCode
          LEFT JOIN core.Department dp ON dp.DepartmentId = a.DepartmentId
          LEFT JOIN opd.Doctor doc ON doc.DoctorId = a.DoctorId
          LEFT JOIN core.Payer py ON py.PayerId = a.PayerId
          LEFT JOIN core.LookupValue sc ON sc.TypeCode = 'GOV_SCHEME' AND sc.Code = a.SchemeCode
          LEFT JOIN core.LookupValue ec ON ec.TypeCode = 'WARD_CLASS' AND ec.Code = a.EntitledClassCode
          OUTER APPLY (SELECT TOP 1 x.BedId FROM ipd.AdmissionBed x WHERE x.AdmissionId = a.AdmissionId ORDER BY CASE WHEN x.ToAt IS NULL THEN 0 ELSE 1 END, x.FromAt DESC) b
          LEFT JOIN ipd.Bed bd ON bd.BedId = b.BedId
          LEFT JOIN ipd.Room r ON r.RoomId = bd.RoomId
          LEFT JOIN ipd.Ward w ON w.WardId = r.WardId
          LEFT JOIN ipd.BedType bt ON bt.BedTypeId = bd.BedTypeId
          LEFT JOIN core.LookupValue bc ON bc.TypeCode = 'WARD_CLASS' AND bc.Code = bt.WardClassCode";

    private static async Task<AdmissionDto?> LoadAdmission(SqlConnection c, int facilityId, long id)
    {
        var a = await c.QuerySingleOrDefaultAsync<AdmissionDto>(AdmissionSql + " WHERE a.AdmissionId = @id AND a.FacilityId = @facilityId", new { id, facilityId });
        if (a is not null) a.Deposits = (await c.QueryAsync<DepositDto>(DepositSql + " WHERE d.AdmissionId = @id ORDER BY d.DepositId", new { id })).ToList();
        return a;
    }

    public async Task<AdmissionDto> AdmissionAsync(int facilityId, long? id, string? ipNo)
    {
        await using var c = await _db.OpenAsync();
        var key = id ?? await c.ExecuteScalarAsync<long?>("SELECT AdmissionId FROM ipd.Admission WHERE FacilityId = @facilityId AND IpNo = @ip", new { facilityId, ip = Upper(ipNo, 20) });
        return (key is { } k ? await LoadAdmission(c, facilityId, k) : null) ?? throw new NotFound("Admission not found");
    }

    /// <summary>Admissions of the unit: current ones (status ADMITTED) by default, or all admitted between two dates.</summary>
    public async Task<IEnumerable<AdmissionListItem>> AdmissionsAsync(int facilityId, string? status, DateOnly? from, DateOnly? to, string? q)
    {
        var st = Upper(status, 12);
        if (st is not null and not ("ADMITTED" or "DISCHARGED" or "CANCELLED" or "ALL")) throw Invalid("status", "Status: ADMITTED, DISCHARGED, CANCELLED or ALL");
        var term = Clean(q, 60);
        await using var c = await _db.OpenAsync();
        var off = _utcOffsetMinutes;
        return await c.QueryAsync<AdmissionListItem>(@"
            SELECT TOP 500 a.AdmissionId AS Id, a.IpNo, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS Name, p.GenderCode, p.DateOfBirth,
                   a.AdmittedAt, a.AdmissionTypeCode, doc.FullName AS DoctorName, dp.Name AS DepartmentName, a.PayerType, py.Name AS PayerName, a.SchemeCode,
                   bd.Code AS BedCode, w.Name AS WardName, a.Status, a.IsMlc,
                   ISNULL((SELECT SUM(x.Amount) FROM ipd.Deposit x WHERE x.AdmissionId = a.AdmissionId AND x.Status = 'OK'), 0) AS DepositTotal
              FROM ipd.Admission a
              JOIN pat.Patient p ON p.PatientId = a.PatientId
              LEFT JOIN opd.Doctor doc ON doc.DoctorId = a.DoctorId
              LEFT JOIN core.Department dp ON dp.DepartmentId = a.DepartmentId
              LEFT JOIN core.Payer py ON py.PayerId = a.PayerId
              OUTER APPLY (SELECT TOP 1 x.BedId FROM ipd.AdmissionBed x WHERE x.AdmissionId = a.AdmissionId ORDER BY CASE WHEN x.ToAt IS NULL THEN 0 ELSE 1 END, x.FromAt DESC) b
              LEFT JOIN ipd.Bed bd ON bd.BedId = b.BedId
              LEFT JOIN ipd.Room r ON r.RoomId = bd.RoomId
              LEFT JOIN ipd.Ward w ON w.WardId = r.WardId
             WHERE a.FacilityId = @facilityId
               AND (@st = 'ALL' OR a.Status = ISNULL(@st, 'ADMITTED'))
               AND (@from IS NULL OR a.AdmittedAt >= DATEADD(minute, -@off, CAST(@from AS datetime2)))
               AND (@to IS NULL OR a.AdmittedAt < DATEADD(minute, -@off, DATEADD(day, 1, CAST(@to AS datetime2))))
               AND (@term IS NULL OR a.IpNo LIKE @term + '%' OR p.Uhid LIKE @term + '%' OR p.Mobile LIKE @term + '%' OR p.SearchName LIKE '%' + @term + '%')
             ORDER BY a.AdmittedAt DESC",
            new { facilityId, st = st ?? (from is null && to is null ? "ADMITTED" : "ALL"), from = from?.ToDateTime(TimeOnly.MinValue), to = to?.ToDateTime(TimeOnly.MinValue), off, term = term?.ToUpperInvariant() });
    }

    /// <summary>Who is in each bed now (bed board).</summary>
    public async Task<IEnumerable<OccupancyDto>> OccupancyAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<OccupancyDto>(@"
            SELECT ab.BedId, a.AdmissionId, a.IpNo, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS Name, p.GenderCode, p.DateOfBirth,
                   a.AdmittedAt, doc.FullName AS DoctorName, dp.Name AS DepartmentName, a.Diagnosis, a.PayerType, py.Name AS PayerName, a.SchemeCode,
                   a.IsMlc, p.IsVip, pc.Allergies, ISNULL(bt.MinimumAdvance, 0) AS MinimumAdvance, a.ExpectedDays,
                   ISNULL((SELECT SUM(x.Amount) FROM ipd.Deposit x WHERE x.AdmissionId = a.AdmissionId AND x.Status = 'OK'), 0) AS DepositTotal
              FROM ipd.AdmissionBed ab
              JOIN ipd.Admission a ON a.AdmissionId = ab.AdmissionId AND a.Status = 'ADMITTED'
              JOIN pat.Patient p ON p.PatientId = a.PatientId
              JOIN ipd.Bed bd ON bd.BedId = ab.BedId
              LEFT JOIN ipd.BedType bt ON bt.BedTypeId = bd.BedTypeId
              LEFT JOIN emr.PatientClinical pc ON pc.PatientId = p.PatientId
              LEFT JOIN opd.Doctor doc ON doc.DoctorId = a.DoctorId
              LEFT JOIN core.Department dp ON dp.DepartmentId = a.DepartmentId
              LEFT JOIN core.Payer py ON py.PayerId = a.PayerId
             WHERE ab.ToAt IS NULL AND a.FacilityId = @facilityId", new { facilityId });
    }

    // ================================================================== admission advice (OPD doctor)

    private const string AdviceSql = @"
        SELECT a.AdviceId AS Id, a.PatientId, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS Name, p.GenderCode, p.DateOfBirth, p.Mobile,
               a.VisitId, a.DoctorId, doc.FullName AS DoctorName, a.DepartmentId, dp.Name AS DepartmentName, a.Urgency, a.WardClassCode, wc.Name AS WardClassName,
               a.Diagnosis, a.ExpectedDays, a.Notes, a.Status, a.AdmissionId, adm.IpNo, a.CreatedAt, a.CreatedBy
          FROM emr.AdmissionAdvice a
          JOIN pat.Patient p ON p.PatientId = a.PatientId
          LEFT JOIN opd.Doctor doc ON doc.DoctorId = a.DoctorId
          LEFT JOIN core.Department dp ON dp.DepartmentId = a.DepartmentId
          LEFT JOIN core.LookupValue wc ON wc.TypeCode = 'WARD_CLASS' AND wc.Code = a.WardClassCode
          LEFT JOIN ipd.Admission adm ON adm.AdmissionId = a.AdmissionId";

    /// <summary>Open advice (default), or all of the last <paramref name="days"/> days.</summary>
    public async Task<IEnumerable<AdviceDto>> AdvicesAsync(int facilityId, string? status, int? days, long? visitId)
    {
        var st = Upper(status, 10) ?? "OPEN";
        if (st is not ("OPEN" or "ADMITTED" or "CANCELLED" or "ALL")) throw Invalid("status", "Status: OPEN, ADMITTED, CANCELLED or ALL");
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<AdviceDto>(AdviceSql + @"
             WHERE a.FacilityId = @facilityId AND (@st = 'ALL' OR a.Status = @st) AND (@visitId IS NULL OR a.VisitId = @visitId)
               AND a.CreatedAt >= DATEADD(day, -@days, sysutcdatetime())
             ORDER BY CASE a.Urgency WHEN 'URGENT' THEN 0 ELSE 1 END, a.CreatedAt DESC",
            new { facilityId, st, visitId, days = Math.Clamp(days ?? 30, 1, 365) });
    }

    public async Task<AdviceDto> AdviseAsync(AdviceCreate r, int facilityId, string by)
    {
        var uhid = Upper(r.Uhid, 20) ?? throw Invalid("uhid", "Choose the patient");
        if (r.DoctorId is not { } doctorId) throw Invalid("doctorId", "Choose the consultant");
        var urgency = Upper(r.Urgency, 10) ?? "ROUTINE";
        if (urgency is not ("ROUTINE" or "URGENT")) throw Invalid("urgency", "Urgency: routine or urgent");
        if (r.ExpectedDays is < 0 or > 365) throw Invalid("expectedDays", "Expected stay: 0 to 365 days");
        var cls = Upper(r.WardClassCode, 20);
        await using var c = await _db.OpenAsync();
        if (cls is not null && !await LookupOk(c, null, "WARD_CLASS", cls)) throw Invalid("wardClassCode", "Choose a ward class");
        var pid = await c.ExecuteScalarAsync<long?>("SELECT PatientId FROM pat.Patient WHERE Uhid = @uhid AND MergedIntoPatientId IS NULL", new { uhid })
                  ?? throw Invalid("uhid", $"No patient with UHID {uhid}");
        var dept = await c.ExecuteScalarAsync<int?>("SELECT DepartmentId FROM opd.Doctor WHERE DoctorId = @doctorId AND FacilityId = @facilityId", new { doctorId, facilityId })
                   ?? throw Invalid("doctorId", "Choose a consultant of this unit");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM emr.AdmissionAdvice WHERE PatientId = @pid AND FacilityId = @facilityId AND Status = 'OPEN'", new { pid, facilityId }) > 0)
            throw new OpdConflict("Admission is already advised for this patient. The admission desk has it.");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ipd.Admission WHERE PatientId = @pid AND Status = 'ADMITTED'", new { pid }) > 0)
            throw new OpdConflict("This patient is already admitted");
        var id = await c.ExecuteScalarAsync<long>(@"
            INSERT emr.AdmissionAdvice (FacilityId, PatientId, VisitId, DoctorId, DepartmentId, Urgency, WardClassCode, Diagnosis, ExpectedDays, Notes, CreatedBy)
            OUTPUT INSERTED.AdviceId
            VALUES (@facilityId, @pid, @visitId, @doctorId, @dept, @urgency, @cls, @dx, @days, @notes, @by)",
            new { facilityId, pid, visitId = r.VisitId, doctorId, dept = r.DepartmentId ?? dept, urgency, cls, dx = Clean(r.Diagnosis, 300), days = r.ExpectedDays, notes = Clean(r.Notes, 300), by });
        await Audit(c, null, "emr.AdmissionAdvice", id.ToString(), "C", null, new { what = "admission advised", uhid, doctorId, urgency, cls }, by);
        return await c.QuerySingleAsync<AdviceDto>(AdviceSql + " WHERE a.AdviceId = @id", new { id });
    }

    public async Task<AdviceDto> CancelAdviceAsync(long id, string? reason, int facilityId, string by)
    {
        var why = Clean(reason, 200) ?? throw Invalid("reason", "Say why the advice is cancelled (patient declined, referred …)");
        await using var c = await _db.OpenAsync();
        var n = await c.ExecuteAsync("UPDATE emr.AdmissionAdvice SET Status = 'CANCELLED', CancelReason = @why WHERE AdviceId = @id AND FacilityId = @facilityId AND Status = 'OPEN'", new { id, facilityId, why });
        if (n == 0) throw new OpdConflict("Only open advice can be cancelled");
        await Audit(c, null, "emr.AdmissionAdvice", id.ToString(), "U", null, new { what = "advice cancelled", status = "CANCELLED", why }, by);
        return await c.QuerySingleAsync<AdviceDto>(AdviceSql + " WHERE a.AdviceId = @id", new { id });
    }
}
