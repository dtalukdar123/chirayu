using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Patients;

/// <summary>
/// Change 094: registration details beyond the basics: permanent address, referrals, where reports go,
/// disability, a newborn's mother, medico-legal case, the company's referral letter (LOA),
/// and the registration fee rule (fee, renewal, validity).
/// </summary>
public sealed partial class PatientService
{
    internal const string LetterSql = @"SELECT TOP 1 l.LetterId AS Id, l.PayerId, py.Name AS PayerName, l.LetterNo, l.IssueDate, l.ValidTill, l.SumInsured, l.CreditLimit, l.OrgPercent,
               l.CoversConsult, l.CoversServices, l.CoversPharmacy, l.CoversIp, l.EmployeeName, l.EmployeeCode, l.RelationCode AS Relation, l.Grade, l.Designation,
               l.PolicyHolder, l.Remarks, l.Status,
               ISNULL((SELECT SUM(b.CreditAmount) FROM bill.Bill b WHERE b.LetterId = l.LetterId AND b.Status = 'FINAL'), 0) AS CreditUsed, l.CreatedAt, l.CreatedBy
          FROM pat.PatientLetter l JOIN core.Payer py ON py.PayerId = l.PayerId";

    private static void NormaliseDetails(PatientDto p)
    {
        static string? T(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        static string? Cut(string? s, int n) => T(s) is { } v ? (v.Length > n ? v[..n] : v) : null;
        if (p.PermanentAddress is { } a)
        {
            a.Line1 = T(a.Line1); a.Line2 = T(a.Line2); a.Locality = T(a.Locality); a.City = T(a.City); a.District = T(a.District);
            a.StateCode = T(a.StateCode); a.Pin = T(a.Pin); a.CountryCode = T(a.CountryCode);
            if (a.Line1 is null && a.City is null && a.Locality is null && a.Pin is null) p.PermanentAddress = null;
        }
        foreach (var r in p.Referrals)
        {
            r.Type = T(r.Type)?.ToUpperInvariant(); r.Name = Cut(r.Name, 120); r.Place = Cut(r.Place, 150); r.Note = Cut(r.Note, 200);
            r.Phone = T(r.Phone) is { } ph ? new string(ph.Where(char.IsDigit).ToArray()) : null;
            if (r.Type != "DOCTOR_IN") r.DoctorId = null;
        }
        p.Referrals = p.Referrals.Where(r => r.Type is not null || r.Name is not null || r.DoctorId is not null).ToList();
        p.ReportTo = T(p.ReportTo)?.ToUpperInvariant();
        p.DisabilityCode = T(p.DisabilityCode)?.ToUpperInvariant();
        if (p.DisabilityCode is null) p.DisabilityPercent = null;
        p.MotherUhid = T(p.MotherUhid)?.ToUpperInvariant();
        p.MlcNumber = Cut(p.MlcNumber, 30); p.MlcPoliceStation = Cut(p.MlcPoliceStation, 100); p.MlcNote = Cut(p.MlcNote, 200);
        if (p.Letter is { } l)
        {
            l.LetterNo = Cut(l.LetterNo, 40)?.ToUpperInvariant(); l.EmployeeName = Cut(l.EmployeeName, 120); l.EmployeeCode = Cut(l.EmployeeCode, 30);
            l.Relation = T(l.Relation); l.Grade = Cut(l.Grade, 40); l.Designation = Cut(l.Designation, 80); l.PolicyHolder = Cut(l.PolicyHolder, 120); l.Remarks = Cut(l.Remarks, 300);
            if (l.LetterNo is null && l.IssueDate is null && l.ValidTill is null) p.Letter = null;
        }
    }

    private static void ValidateDetails(PatientDto p, Dictionary<string, string[]> e, DateOnly today)
    {
        void Err(string field, string msg) => e.TryAdd(field, new[] { msg });
        if (p.PermanentAddress is { } a)
        {
            if (a.Line1 is null) Err("permanentAddress.line1", "Enter the house or street");
            if (a.City is null) Err("permanentAddress.city", "Enter the city, town or village");
            if (a.Pin is { } pin && (a.CountryCode ?? "IN") == "IN" && !PinPattern().IsMatch(pin)) Err("permanentAddress.pin", "PIN code has 6 digits and does not start with 0");
        }
        if (p.Referrals.Count > 4) Err("referrals", "Up to four referrals");
        foreach (var r in p.Referrals)
        {
            if (r.Type is null) { Err("referrals", "Choose how the patient was referred"); break; }
            if (r.Type == "DOCTOR_IN" && r.DoctorId is null) { Err("referrals", "Choose the doctor"); break; }
            if (r.Type != "DOCTOR_IN" && r.Name is null) { Err("referrals", "Enter who referred the patient"); break; }
            if (r.Phone is { Length: < 6 or > 15 }) { Err("referrals", "Enter a valid phone number for the referral"); break; }
        }
        if (p.DisabilityPercent is < 0 or > 100) Err("disabilityPercent", "Enter 0 to 100");
        if (p.MotherUhid is not null && p.Dob is { } dob && dob < today.AddYears(-1)) Err("motherUhid", "Link the mother only for a baby under one year");
        if (p.IsMlc && p.MlcNumber is null && p.MlcPoliceStation is null) Err("mlcNumber", "Enter the MLC number or the police station");
        if (p.Letter is { } l)
        {
            var org = p.Payer?.Type is not null && p.Payer.PayerId is not null;
            if (!org) Err("letter.letterNo", "A referral letter is for a company or insurer patient");
            if (l.LetterNo is null) Err("letter.letterNo", "Enter the letter number");
            if (l.IssueDate is null) Err("letter.issueDate", "Enter the letter date");
            else if (l.IssueDate > today) Err("letter.issueDate", "Letter date cannot be in the future");
            if (l.ValidTill is null) Err("letter.validTill", "Enter the date the letter is valid till");
            else if (l.IssueDate is not null && l.ValidTill < l.IssueDate) Err("letter.validTill", "Valid till must be on or after the letter date");
            if (l.SumInsured is < 0) Err("letter.sumInsured", "Enter an amount");
            if (l.CreditLimit is < 0) Err("letter.creditLimit", "Enter an amount");
            if (l.OrgPercent is < 0 or > 100) Err("letter.orgPercent", "Enter 0 to 100");
            if (!l.CoversConsult && !l.CoversServices && !l.CoversPharmacy && !l.CoversIp) Err("letter.coversConsult", "Tick what the letter covers");
        }
    }

    /// <summary>Codes, the mother's UHID and doctors. Also sets the free-text "Referred by" from the first referral.</summary>
    private static async Task ValidateDetailsAsync(SqlConnection c, PatientDto p, Dictionary<string, string[]> e, string? uhid, List<(string Field, string Type, string? Code)> pairs)
    {
        pairs.AddRange(p.Referrals.Select(r => ("referrals", "REF_TYPE", r.Type)));
        pairs.Add(("reportTo", "REPORT_TO", p.ReportTo));
        pairs.Add(("disabilityCode", "DISABILITY", p.DisabilityCode));
        pairs.Add(("permanentAddress.stateCode", "STATE", p.PermanentAddress?.StateCode));
        pairs.Add(("permanentAddress.countryCode", "COUNTRY", p.PermanentAddress?.CountryCode));
        pairs.Add(("letter.relation", "RELATION", p.Letter?.Relation));

        var docIds = p.Referrals.Where(r => r.DoctorId is not null).Select(r => r.DoctorId!.Value).Distinct().ToArray();
        if (docIds.Length > 0)
        {
            var names = (await c.QueryAsync<(int Id, string Name)>("SELECT DoctorId, FullName FROM opd.Doctor WHERE DoctorId IN @docIds", new { docIds })).ToDictionary(x => x.Id, x => x.Name);
            foreach (var r in p.Referrals.Where(r => r.DoctorId is not null))
                if (names.TryGetValue(r.DoctorId!.Value, out var n)) r.Name = n; else e.TryAdd("referrals", new[] { "That doctor is not in the list" });
        }
        var first = p.Referrals.FirstOrDefault();
        if (first is not null) p.ReferredBy = first.Type == "DOCTOR_IN" ? "Dr " + first.Name : first.Name;
        else if (p.Referrals.Count == 0 && p.ReferredBy is not null) p.Referrals.Add(new ReferralDto { Type = "OTHER", Name = p.ReferredBy.Length > 120 ? p.ReferredBy[..120] : p.ReferredBy });

        p.MotherPatientId = null;
        if (p.MotherUhid is { } mu)
        {
            var m = await c.QuerySingleOrDefaultAsync<(long Id, string? Gender, string Uhid)>(
                "SELECT ISNULL(MergedIntoPatientId, PatientId), GenderCode, Uhid FROM pat.Patient WHERE Uhid = @mu", new { mu });
            if (m.Id == 0) e.TryAdd("motherUhid", new[] { "No patient with this UHID" });
            else if (uhid is not null && string.Equals(m.Uhid, uhid, StringComparison.OrdinalIgnoreCase)) e.TryAdd("motherUhid", new[] { "A patient cannot be their own mother" });
            else if (m.Gender is not null and not "F") e.TryAdd("motherUhid", new[] { "The mother's record is not female" });
            else p.MotherPatientId = m.Id;
        }
        if (p.Letter is { } l && p.Payer?.PayerId is { } pid) l.PayerId = pid;
    }

    private static async Task SaveLetterAsync(SqlConnection c, SqlTransaction tx, long patientId, int payerId, LetterDto l, string by)
    {
        static DateTime? D(DateOnly? d) => d?.ToDateTime(TimeOnly.MinValue);
        var args = new
        {
            patientId, payerId, l.LetterNo, IssueDate = D(l.IssueDate), ValidTill = D(l.ValidTill), l.SumInsured, l.CreditLimit, l.OrgPercent,
            l.CoversConsult, l.CoversServices, l.CoversPharmacy, l.CoversIp, l.EmployeeName, l.EmployeeCode, l.Relation, l.Grade, l.Designation,
            l.PolicyHolder, l.Remarks, by
        };
        var n = await c.ExecuteAsync(@"UPDATE pat.PatientLetter SET IssueDate = @IssueDate, ValidTill = @ValidTill, SumInsured = @SumInsured, CreditLimit = @CreditLimit,
                OrgPercent = @OrgPercent, CoversConsult = @CoversConsult, CoversServices = @CoversServices, CoversPharmacy = @CoversPharmacy, CoversIp = @CoversIp,
                EmployeeName = @EmployeeName, EmployeeCode = @EmployeeCode, RelationCode = @Relation, Grade = @Grade, Designation = @Designation,
                PolicyHolder = @PolicyHolder, Remarks = @Remarks, Status = 'ACTIVE', CancelReason = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
             WHERE PatientId = @patientId AND PayerId = @payerId AND LetterNo = @LetterNo", args, tx);
        if (n == 0)
            await c.ExecuteAsync(@"INSERT pat.PatientLetter (PatientId, PayerId, LetterNo, IssueDate, ValidTill, SumInsured, CreditLimit, OrgPercent,
                    CoversConsult, CoversServices, CoversPharmacy, CoversIp, EmployeeName, EmployeeCode, RelationCode, Grade, Designation, PolicyHolder, Remarks, CreatedBy)
                VALUES (@patientId, @payerId, @LetterNo, @IssueDate, @ValidTill, @SumInsured, @CreditLimit, @OrgPercent,
                    @CoversConsult, @CoversServices, @CoversPharmacy, @CoversIp, @EmployeeName, @EmployeeCode, @Relation, @Grade, @Designation, @PolicyHolder, @Remarks, @by)", args, tx);
    }

    // ------------------------------------------------------------------ letters
    public async Task<List<LetterDto>> LettersAsync(string uhid)
    {
        await using var c = await _db.OpenAsync();
        var id = await PatientIdAsync(c, uhid);
        return (await c.QueryAsync<LetterDto>(LetterSql.Replace("SELECT TOP 1", "SELECT") + " WHERE l.PatientId = @id ORDER BY l.IssueDate DESC, l.LetterId DESC", new { id })).ToList();
    }

    public async Task CancelLetterAsync(long letterId, string? reason, string by)
    {
        reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (reason is null) throw new ValidationFailed(new() { ["reason"] = new[] { "Give the reason" } });
        await using var c = await _db.OpenAsync();
        var n = await c.ExecuteAsync(@"UPDATE pat.PatientLetter SET Status = 'CANCELLED', CancelReason = @reason, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
            WHERE LetterId = @letterId AND Status = 'ACTIVE'", new { letterId, reason = reason.Length > 200 ? reason[..200] : reason, by });
        if (n == 0) throw new NotFound("No active letter with this id");
    }

    private static async Task<long> PatientIdAsync(SqlConnection c, string uhid) =>
        await c.QuerySingleOrDefaultAsync<long?>("SELECT ISNULL(MergedIntoPatientId, PatientId) FROM pat.Patient WHERE Uhid = @uhid", new { uhid })
        ?? throw new NotFound($"No patient with UHID {uhid}");

    // ------------------------------------------------------------------ registration fee rule
    public async Task<RegistrationRule> RuleAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await RuleAsync(c, null, facilityId) ?? new RegistrationRule();
    }

    internal static Task<RegistrationRule?> RuleAsync(SqlConnection c, IDbTransaction? tx, int facilityId) =>
        c.QuerySingleOrDefaultAsync<RegistrationRule>(@"SELECT r.FeeServiceId, f.Name AS FeeServiceName, r.RenewalServiceId, n.Name AS RenewalServiceName,
                   r.ValidityMonths, r.EffectiveFrom, r.UpdatedAt, r.UpdatedBy
              FROM pat.RegistrationRule r LEFT JOIN bill.Service f ON f.ServiceId = r.FeeServiceId LEFT JOIN bill.Service n ON n.ServiceId = r.RenewalServiceId
             WHERE r.FacilityId = @facilityId", new { facilityId }, tx);

    public async Task<RegistrationRule> SaveRuleAsync(int facilityId, RegistrationRule b, string by)
    {
        var e = new Dictionary<string, string[]>();
        if (b.ValidityMonths is < 0 or > 120) e["validityMonths"] = new[] { "Enter 0 to 120 months" };
        if (b.RenewalServiceId is not null && b.FeeServiceId is null) e["feeServiceId"] = new[] { "Choose the registration fee first" };
        await using var c = await _db.OpenAsync();
        var ids = new[] { b.FeeServiceId, b.RenewalServiceId }.Where(x => x is not null).Select(x => x!.Value).ToArray();
        if (ids.Length > 0)
        {
            var ok = (await c.QueryAsync<int>("SELECT ServiceId FROM bill.Service WHERE ServiceId IN @ids AND IsActive = 1", new { ids })).ToHashSet();
            if (b.FeeServiceId is { } f && !ok.Contains(f)) e["feeServiceId"] = new[] { "Choose an active service" };
            if (b.RenewalServiceId is { } r && !ok.Contains(r)) e["renewalServiceId"] = new[] { "Choose an active service" };
        }
        if (e.Count > 0) throw new ValidationFailed(e);
        var from = b.EffectiveFrom ?? DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330));
        await c.ExecuteAsync(@"MERGE pat.RegistrationRule AS t USING (SELECT @facilityId AS FacilityId) AS s ON t.FacilityId = s.FacilityId
            WHEN MATCHED THEN UPDATE SET FeeServiceId = @fee, RenewalServiceId = @renew, ValidityMonths = @months, EffectiveFrom = @from, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
            WHEN NOT MATCHED THEN INSERT (FacilityId, FeeServiceId, RenewalServiceId, ValidityMonths, EffectiveFrom, UpdatedBy) VALUES (@facilityId, @fee, @renew, @months, @from, @by);",
            new { facilityId, fee = b.FeeServiceId, renew = b.RenewalServiceId, months = b.ValidityMonths is 0 ? null : b.ValidityMonths, from = from.ToDateTime(TimeOnly.MinValue), by });
        return await RuleAsync(c, null, facilityId) ?? new RegistrationRule();
    }

    public async Task<RegistrationStatus> RegistrationStatusAsync(string uhid, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var id = await PatientIdAsync(c, uhid);
        return await RegistrationStatusAsync(c, null, id, facilityId);
    }

    /// <summary>
    /// Whether a registration fee is due on the next OP bill: NEW (never paid, registered since the rule started) or
    /// RENEW (the registration has run out). A company that waives registration charges makes it Waived.
    /// </summary>
    internal static async Task<RegistrationStatus> RegistrationStatusAsync(SqlConnection c, IDbTransaction? tx, long patientId, int facilityId)
    {
        var s = new RegistrationStatus();
        var rule = await RuleAsync(c, tx, facilityId);
        if (rule?.FeeServiceId is not { } fee) return s;
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330));
        var row = await c.QuerySingleAsync<(DateTime RegisteredAt, DateTime? LastPaid, bool Waived)>(@"
            SELECT p.CreatedAt,
                   (SELECT MAX(b.BillDate) FROM bill.Bill b JOIN bill.BillLine bl ON bl.BillId = b.BillId
                     WHERE b.PatientId = p.PatientId AND b.Status = 'FINAL' AND bl.ServiceId IN (@fee, ISNULL(@renew, @fee))),
                   CAST(ISNULL((SELECT TOP 1 py.RegistrationFeeWaived FROM pat.PatientPayer pp JOIN core.Payer py ON py.PayerId = pp.PayerId
                                 WHERE pp.PatientId = p.PatientId AND pp.IsDefault = 1 AND pp.IsActive = 1), 0) AS bit)
              FROM pat.Patient p WHERE p.PatientId = @patientId", new { patientId, fee, renew = rule.RenewalServiceId }, tx);
        static DateOnly Ist(DateTime utc) => DateOnly.FromDateTime(utc.AddMinutes(330));
        var registered = Ist(row.RegisteredAt);
        DateOnly? start = row.LastPaid is { } lp ? Ist(lp) : null;
        s.LastPaid = start;
        var months = rule.ValidityMonths ?? 0;
        if (start is null)
        {
            if (registered >= rule.EffectiveFrom) { s.Due = "NEW"; s.ServiceId = fee; s.ServiceName = rule.FeeServiceName; }
            else if (months > 0) { s.ValidTill = registered.AddMonths(months).AddDays(-1); }
        }
        else if (months > 0) s.ValidTill = start.Value.AddMonths(months).AddDays(-1);
        if (s.Due is null && s.ValidTill is { } vt && vt < today)
        {
            s.Due = "RENEW"; s.ServiceId = rule.RenewalServiceId ?? fee; s.ServiceName = rule.RenewalServiceId is null ? rule.FeeServiceName : rule.RenewalServiceName;
        }
        s.Waived = s.Due is not null && row.Waived;
        return s;
    }
}

public sealed class RegistrationRule
{
    public int? FeeServiceId { get; set; }
    public string? FeeServiceName { get; set; }
    public int? RenewalServiceId { get; set; }
    public string? RenewalServiceName { get; set; }
    public int? ValidityMonths { get; set; }
    public DateOnly? EffectiveFrom { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

public sealed class RegistrationStatus
{
    /// <summary>NEW or RENEW when a fee is due on the next bill; empty otherwise.</summary>
    public string? Due { get; set; }
    public int? ServiceId { get; set; }
    public string? ServiceName { get; set; }
    public DateOnly? LastPaid { get; set; }
    public DateOnly? ValidTill { get; set; }
    /// <summary>The patient's company waives registration charges.</summary>
    public bool Waived { get; set; }
}

public sealed record CancelLetterRequest(string? Reason);
