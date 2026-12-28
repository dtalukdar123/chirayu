using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Auth;
using Hmis.Api.Data;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Patients;

/// <summary>Thrown for input the user can fix. Keys match the front-end field names.</summary>
public sealed class ValidationFailed : Exception
{
    public Dictionary<string, string[]> Errors { get; }
    public ValidationFailed(Dictionary<string, string[]> errors) : base("Some fields need attention") => Errors = errors;
}

public sealed class NotFound : Exception { public NotFound(string m) : base(m) { } }

internal sealed class PhotoRow
{
    public string ContentType { get; set; } = "";
    public byte[] ImageData { get; set; } = Array.Empty<byte>();
}

public sealed partial class PatientService
{
    private readonly Db _db;
    private readonly IdHasher _ids;

    public PatientService(Db db, IdHasher ids) { _db = db; _ids = ids; }

    private static readonly JsonSerializerOptions AuditJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    // ------------------------------------------------------------------ register
    /// <param name="registeredAtUtc">Only for the administrator's patient import (change 080): the registration time to record instead of now.</param>
    public async Task<(string Uhid, DateTime RegisteredAt)> RegisterAsync(PatientDto p, string by, int facilityId, DateTime? registeredAtUtc = null)
    {
        Normalise(p);
        var errors = Validate(p, isUpdate: false);
        await using var c = await _db.OpenAsync();
        await ValidateCodesAsync(c, p, errors, null, by);
        if (errors.Count > 0) throw new ValidationFailed(errors);

        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        try
        {
            var args = new DynamicParameters();
            args.Add("@FacilityId", facilityId);
            args.Add("@Uhid", dbType: DbType.AnsiString, size: 20, direction: ParameterDirection.Output);
            await c.ExecuteAsync("pat.usp_NextUhid", args, tx, commandType: CommandType.StoredProcedure);
            var uhid = args.Get<string>("@Uhid");

            var row = await c.QuerySingleAsync<(long PatientId, DateTime CreatedAt)>(InsertPatientSql, Columns(p, uhid, facilityId, by), tx);
            if (registeredAtUtc is { } at)
            {
                await c.ExecuteAsync("UPDATE pat.Patient SET CreatedAt = @at WHERE PatientId = @id", new { at, id = row.PatientId }, tx);
                row.CreatedAt = at;
            }
            await SaveChildrenAsync(c, tx, row.PatientId, p, by, keepIdentifiers: Array.Empty<string>());
            await AuditAsync(c, tx, uhid, 'C', null, null, ForAudit(p), by, facilityId);
            await tx.CommitAsync();
            return (uhid, row.CreatedAt);
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627 && ex.Message.Contains("UX_Patient_Abha"))
        {
            await tx.RollbackAsync();
            throw new ValidationFailed(new() { ["abhaNumber"] = new[] { "Another patient already has this ABHA number" } });
        }
        catch
        {
            await tx.RollbackAsync();
            throw;
        }
    }

    /// <summary>The checks registration makes, without saving (the patient import's "Check sheet", change 079).</summary>
    public async Task<Dictionary<string, string[]>> CheckAsync(PatientDto p, string by)
    {
        Normalise(p);
        var errors = Validate(p, isUpdate: false);
        await using var c = await _db.OpenAsync();
        await ValidateCodesAsync(c, p, errors, null, by);
        return errors;
    }

    // ------------------------------------------------------------------ update
    public async Task UpdateAsync(string uhid, PatientDto p, string by)
    {
        Normalise(p);
        var errors = Validate(p, isUpdate: true);
        await using var c = await _db.OpenAsync();
        await ValidateCodesAsync(c, p, errors, uhid, by);
        if (errors.Count > 0) throw new ValidationFailed(errors);

        var before = await GetAsync(uhid, c) ?? throw new NotFound($"No patient with UHID {uhid}");
        var ids = await c.QuerySingleAsync<(long PatientId, int FacilityId)>("SELECT PatientId, FacilityId FROM pat.Patient WHERE Uhid = @uhid", new { uhid });

        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        try
        {
            var cols = Columns(p, uhid, ids.FacilityId, by);
            cols.Add("@PatientId", ids.PatientId);
            await c.ExecuteAsync(UpdatePatientSql, cols, tx);
            var keep = p.Identifiers.Where(i => i.Keep && !string.IsNullOrEmpty(i.Type)).Select(i => i.Type!).ToArray();
            await SaveChildrenAsync(c, tx, ids.PatientId, p, by, keep);
            await AuditAsync(c, tx, uhid, 'U', p.ModificationReason, ForAudit(before), ForAudit(p), by, ids.FacilityId);
            await tx.CommitAsync();
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627 && ex.Message.Contains("UX_Patient_Abha"))
        {
            await tx.RollbackAsync();
            throw new ValidationFailed(new() { ["abhaNumber"] = new[] { "Another patient already has this ABHA number" } });
        }
        catch
        {
            await tx.RollbackAsync();
            throw;
        }
    }

    // ------------------------------------------------------------------ read
    public async Task<PatientDto?> GetAsync(string uhid, SqlConnection? existing = null)
    {
        var c = existing ?? await _db.OpenAsync();
        try
        {
            using var multi = await c.QueryMultipleAsync(@"
                DECLARE @id bigint = (SELECT ISNULL(MergedIntoPatientId, PatientId) FROM pat.Patient WHERE Uhid = @uhid);   -- a merged UHID finds the kept record (change 086)
                SELECT p.Uhid, p.TitleCode AS Title, p.FirstName, p.MiddleName, p.LastName, p.GenderCode AS Gender,
                       p.DateOfBirth AS Dob, p.IsDobEstimated AS DobEstimated, p.MaritalCode AS MaritalStatus, p.BloodGroupCode AS BloodGroup,
                       p.NationalityCode AS Nationality, p.PreferredLanguageCode AS PreferredLanguage, p.ReligionCode AS Religion,
                       p.OccupationCode AS Occupation, p.EducationCode AS Education, p.MobileCountryCode, p.Mobile, p.AltPhone, p.Email,
                       p.CommSms, p.CommWhatsapp, p.CommEmail, p.FatherName, p.MotherName, p.SpouseName, p.AbhaNumber, p.AbhaAddress,
                       p.AbhaVerifiedAt, p.AbhaVerifiedBy,
                       p.ReferralSourceCode AS ReferralSource, p.ReferredBy, p.IsVip, p.VipNote, p.Remarks, p.FacilityId,
                       p.CreatedAt AS RegisteredAt, p.CreatedBy AS RegisteredBy, p.UpdatedAt, p.UpdatedBy, p.IsDeceased, p.DeceasedAt,
                       p.ReportTo, p.DisabilityCode, CAST(p.DisabilityPercent AS int) AS DisabilityPercent, m.Uhid AS MotherUhid,
                       TRIM(CONCAT(m.FirstName, ' ' + m.MiddleName, ' ' + m.LastName)) AS MotherPatientName,
                       p.IsMlc, p.MlcNumber, p.MlcPoliceStation, p.MlcNote
                  FROM pat.Patient p LEFT JOIN pat.Patient m ON m.PatientId = p.MotherPatientId WHERE p.PatientId = @id;
                SELECT Line1, Line2, Locality, City, District, StateCode, Pin, CountryCode FROM pat.PatientAddress WHERE PatientId = @id AND AddressType = 'PRESENT';
                SELECT IdTypeCode AS Type, COALESCE(IdNumber, IdNumberMasked) AS Number, CAST(CASE WHEN IdNumber IS NULL THEN 1 ELSE 0 END AS bit) AS Masked
                  FROM pat.PatientIdentifier WHERE PatientId = @id ORDER BY PatientIdentifierId;
                SELECT Name, RelationCode AS Relation, Phone, IsEmergencyContact AS IsEmergency FROM pat.PatientKin WHERE PatientId = @id ORDER BY SortOrder, PatientKinId;
                SELECT ISNULL(pp.PayerTypeCode, pp.PayerType) AS Type, pp.PayerType AS Settle, pp.PayerId, py.Name AS PayerName, pp.PolicyNumber, pp.MemberId,
                       pp.EmployeeCode, pp.SchemeCode, pp.ValidTill, pp.Reason
                  FROM pat.PatientPayer pp LEFT JOIN core.Payer py ON py.PayerId = pp.PayerId
                 WHERE pp.PatientId = @id AND pp.IsDefault = 1 AND pp.IsActive = 1;
                SELECT PassportNumber, PassportCountryCode AS PassportCountry, PassportPlaceOfIssue AS PassportPlace, PassportIssueDate, PassportExpiryDate,
                       OciNumber, VisaTypeCode AS VisaType, VisaNumber, VisaEntriesCode AS VisaEntries, VisaPlaceOfIssue AS VisaPlace, VisaIssueDate, VisaValidTill,
                       ArrivalDate, ArrivedFromCode AS ArrivedFrom, PortOfArrival, IntendedStayDays, LocalStay,
                       HomeAddress, HomeCity, HomeCountryCode AS HomeCountry, HomePhone, HomeContactName, HomeContactRelationCode AS HomeContactRelation, HomeContactPhone,
                       SponsorCode AS Sponsor, SponsorName, SponsorLetterNumber, SponsorLetterDate, FacilitatorName, FacilitatorPhone, ReferringHospital,
                       InterpreterNeeded, InterpreterLanguage, FormCSubmitted, FormCNumber, FormCDate
                  FROM pat.PatientInternational WHERE PatientId = @id;
                SELECT Name, RelationCode AS Relation, PassportNumber, VisaNumber FROM pat.PatientAttendant WHERE PatientId = @id ORDER BY SortOrder, PatientAttendantId;
                SELECT ContentType, ImageData FROM pat.PatientPhoto WHERE PatientId = @id;
                SELECT Uhid FROM pat.Patient WHERE MergedIntoPatientId = @id ORDER BY Uhid;
                SELECT Line1, Line2, Locality, City, District, StateCode, Pin, CountryCode FROM pat.PatientAddress WHERE PatientId = @id AND AddressType = 'PERMANENT';
                SELECT r.TypeCode AS Type, r.DoctorId, r.ReferrerId, COALESCE(d.FullName, r.Name) AS Name, r.Place, r.Phone, r.Note
                  FROM pat.PatientReferral r LEFT JOIN opd.Doctor d ON d.DoctorId = r.DoctorId WHERE r.PatientId = @id ORDER BY r.SortOrder;
                " + LetterSql + @" WHERE l.PatientId = @id AND l.Status = 'ACTIVE'
                   AND l.PayerId = (SELECT TOP 1 pp.PayerId FROM pat.PatientPayer pp WHERE pp.PatientId = @id AND pp.IsDefault = 1 AND pp.IsActive = 1)
                 ORDER BY l.IssueDate DESC, l.LetterId DESC;", new { uhid });

            var p = await multi.ReadSingleOrDefaultAsync<PatientDto>();
            if (p is null) return null;
            p.Address = await multi.ReadSingleOrDefaultAsync<AddressDto>();
            p.Identifiers = (await multi.ReadAsync<IdentifierDto>()).ToList();
            p.Kin = (await multi.ReadAsync<KinDto>()).ToList();
            p.Payer = await multi.ReadSingleOrDefaultAsync<PayerDto>() ?? new PayerDto { Type = "CASH", Settle = "CASH" };
            p.International = await multi.ReadSingleOrDefaultAsync<InternationalDto>();
            var attendants = (await multi.ReadAsync<AttendantDto>()).ToList();
            if (p.International is not null) p.International.Attendants = attendants;
            var photo = await multi.ReadSingleOrDefaultAsync<PhotoRow>();
            if (photo is not null) p.Photo = $"data:{photo.ContentType};base64,{Convert.ToBase64String(photo.ImageData)}";
            p.MergedFrom = (await multi.ReadAsync<string>()).ToList();
            p.PermanentAddress = await multi.ReadSingleOrDefaultAsync<AddressDto>();
            p.Referrals = (await multi.ReadAsync<ReferralDto>()).ToList();
            p.Letter = (await multi.ReadAsync<LetterDto>()).FirstOrDefault();
            return p;
        }
        finally
        {
            if (existing is null) await c.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------ search
    public async Task<SearchResult> SearchAsync(string? q, string? mobile, string? uhid, string? name, DateOnly? dob, string? gender,
        DateOnly? from, DateOnly? to, bool internationalOnly, int limit, PayerFilter? payer = null, int page = 1, bool browse = false)
    {
        limit = Math.Clamp(limit, 1, 200);
        page = Math.Max(1, page);
        var where = new List<string>();
        var args = new DynamicParameters();
        args.Add("@limit", limit);

        void AddName(string text, string prefix)
        {
            var tokens = Regex.Split(text.ToUpperInvariant(), "[^\\p{L}\\p{N}]+").Where(t => t.Length > 0).Take(4).ToArray();
            for (var i = 0; i < tokens.Length; i++)
            {
                where.Add($"s.SearchName LIKE @{prefix}{i} ESCAPE '\\'");
                args.Add($"@{prefix}{i}", "%" + EscapeLike(tokens[i]) + "%");
            }
        }

        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            var digits = new string(term.Where(char.IsDigit).ToArray());
            if (UhidLike().IsMatch(term))
            {
                where.Add("(s.Uhid LIKE @uhidQ ESCAPE '\\' OR EXISTS (SELECT 1 FROM pat.Patient al WHERE al.MergedIntoPatientId = s.PatientId AND al.Uhid LIKE @uhidQ ESCAPE '\\'))");
                args.Add("@uhidQ", EscapeLike(term.ToUpperInvariant()) + "%");
            }
            else if (digits.Length >= 4 && digits.Length == term.Replace("-", "").Replace(" ", "").Length)
            {
                // All digits: a mobile number (start or end of it), an ABHA number, or the running part of a UHID.
                where.Add("(s.Mobile LIKE @digitsStart OR s.Mobile LIKE @digitsEnd OR s.AbhaNumber = @digits OR s.Uhid LIKE @digitsAny OR EXISTS (SELECT 1 FROM pat.Patient al WHERE al.MergedIntoPatientId = s.PatientId AND al.Uhid LIKE @digitsAny))");
                args.Add("@digits", digits);
                args.Add("@digitsStart", digits + "%");
                args.Add("@digitsEnd", "%" + digits);
                args.Add("@digitsAny", "%" + digits + "%");
            }
            else if (PassportLike().IsMatch(term.ToUpperInvariant().Replace(" ", "")))
            {
                // Letters and digits together: a passport number (international patients), else part of a name.
                where.Add("(s.PassportNumber = @passport OR EXISTS (SELECT 1 FROM pat.PatientAttendant pa WHERE pa.PatientId = s.PatientId AND pa.PassportNumber = @passport))");
                args.Add("@passport", term.ToUpperInvariant().Replace(" ", ""));
            }
            else AddName(term, "q");
        }
        if (internationalOnly) where.Add("s.IsInternational = 1");
        if (!string.IsNullOrWhiteSpace(mobile)) { where.Add("s.Mobile LIKE @mobile"); args.Add("@mobile", new string(mobile.Where(char.IsDigit).ToArray()) + "%"); }
        if (!string.IsNullOrWhiteSpace(uhid)) { where.Add("(s.Uhid LIKE @uhidF ESCAPE '\\' OR EXISTS (SELECT 1 FROM pat.Patient al WHERE al.MergedIntoPatientId = s.PatientId AND al.Uhid LIKE @uhidF ESCAPE '\\'))"); args.Add("@uhidF", EscapeLike(uhid.Trim().ToUpperInvariant()) + "%"); }
        if (!string.IsNullOrWhiteSpace(name)) AddName(name, "n");
        if (dob is not null) { where.Add("s.DateOfBirth = @dob"); args.Add("@dob", dob.Value.ToDateTime(TimeOnly.MinValue), DbType.Date); }
        if (!string.IsNullOrWhiteSpace(gender)) { where.Add("s.GenderCode = @gender"); args.Add("@gender", gender); }
        // Registration dates are entered in IST; CreatedAt is UTC.
        if (from is not null) { where.Add("s.CreatedAt >= DATEADD(MINUTE, -330, @from)"); args.Add("@from", from.Value.ToDateTime(TimeOnly.MinValue)); }
        if (to is not null) { where.Add("s.CreatedAt < DATEADD(MINUTE, -330, DATEADD(DAY, 1, @to))"); args.Add("@to", to.Value.ToDateTime(TimeOnly.MinValue)); }
        // Who pays: patients registered before payers were recorded count as cash.
        var pt = payer?.Type?.Trim().ToUpperInvariant();
        if (pt is "CASH") where.Add("(ISNULL(pp.PayerTypeCode, pp.PayerType) = 'CASH' OR pp.PayerType IS NULL)");
        else if (pt is { Length: >= 2 and <= 10 }) { where.Add("ISNULL(pp.PayerTypeCode, pp.PayerType) = @payerType"); args.Add("@payerType", pt); }
        if (payer?.PayerId is { } pid) { where.Add("pp.PayerId = @payerId"); args.Add("@payerId", pid); }
        if (!string.IsNullOrWhiteSpace(payer?.Scheme)) { where.Add("pp.SchemeCode = @scheme"); args.Add("@scheme", payer!.Scheme!.Trim().ToUpperInvariant()); }

        if (where.Count == 0 && !browse) return new SearchResult(0, Array.Empty<PatientSummary>(), page, limit);
        var filter = where.Count == 0 ? "1 = 1" : string.Join(" AND ", where);
        args.Add("@skip", (page - 1) * limit);
        const string from_ = @"FROM pat.vPatientSummary s
              OUTER APPLY (SELECT TOP 1 x.PayerType, x.PayerTypeCode, x.PayerId, x.SchemeCode, x.MemberId, py.Name AS PayerName
                             FROM pat.PatientPayer x LEFT JOIN core.Payer py ON py.PayerId = x.PayerId
                            WHERE x.PatientId = s.PatientId AND x.IsDefault = 1 AND x.IsActive = 1) pp";
        var sql = $@"
            SELECT COUNT(*) {from_} WHERE {filter};
            SELECT s.Uhid, s.TitleCode AS Title, s.FirstName, s.MiddleName, s.LastName, s.GenderCode AS Gender,
                   s.DateOfBirth AS Dob, s.Mobile, s.City, s.IsVip, s.AbhaNumber, s.NationalityCode AS Nationality, s.IsInternational, s.CreatedAt AS RegisteredAt, s.IsDeceased,
                   (SELECT STRING_AGG(al.Uhid, ', ') FROM pat.Patient al WHERE al.MergedIntoPatientId = s.PatientId) AS Aliases,
                   ISNULL(pp.PayerTypeCode, ISNULL(pp.PayerType, 'CASH')) AS PayerType, pp.PayerName, pp.SchemeCode, pp.MemberId
              {from_} WHERE {filter}
             ORDER BY s.CreatedAt DESC, s.PatientId DESC
            OFFSET @skip ROWS FETCH NEXT @limit ROWS ONLY;";

        await using var c = await _db.OpenAsync();
        using var multi = await c.QueryMultipleAsync(sql, args);
        var total = await multi.ReadSingleAsync<int>();
        var items = (await multi.ReadAsync<PatientSummary>()).ToList();
        return new SearchResult(total, items, page, limit);
    }

    // ------------------------------------------------------------------ duplicates
    public async Task<IReadOnlyList<PatientSummary>> FindDuplicatesAsync(DuplicateQuery d)
    {
        var first = (d.FirstName ?? "").Trim();
        var last = (d.LastName ?? "").Trim();
        var mobile = new string((d.Mobile ?? "").Where(char.IsDigit).ToArray());
        var abha = new string((d.AbhaNumber ?? "").Where(char.IsDigit).ToArray());
        var hashes = d.Identifiers
            .Where(i => !i.Keep && !i.Masked && !string.IsNullOrWhiteSpace(i.Type) && !string.IsNullOrWhiteSpace(i.Number))
            .Select(i => new { type = i.Type!.ToUpperInvariant(), hash = _ids.Hash(i.Type!, i.Number!) })
            .ToList();

        var conditions = new List<string>();
        var args = new DynamicParameters();
        args.Add("@exclude", string.IsNullOrWhiteSpace(d.ExcludeUhid) ? null : d.ExcludeUhid);
        if (abha.Length == 14) { conditions.Add("s.AbhaNumber = @abha"); args.Add("@abha", abha); }
        var passport = new string((d.PassportNumber ?? "").Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        if (passport.Length >= 6) { conditions.Add("s.PassportNumber = @passport"); args.Add("@passport", passport); }
        for (var i = 0; i < hashes.Count; i++)
        {
            conditions.Add($"EXISTS (SELECT 1 FROM pat.PatientIdentifier pi WHERE pi.PatientId = s.PatientId AND pi.IdTypeCode = @t{i} AND pi.IdNumberHash = @h{i})");
            args.Add($"@t{i}", hashes[i].type);
            args.Add($"@h{i}", hashes[i].hash, DbType.Binary, size: 32);
        }
        if (first.Length > 0)
        {
            args.Add("@first", first);
            var sameName = last.Length > 0 ? "(s.FirstName = @first AND s.LastName = @last)" : "s.FirstName = @first";
            if (last.Length > 0) args.Add("@last", last);
            if (d.Dob is not null) { conditions.Add($"({sameName} AND s.DateOfBirth = @dob)"); }
            if (mobile.Length > 0) { conditions.Add($"({sameName} AND s.Mobile = @mobile)"); }
        }
        if (mobile.Length > 0 && d.Dob is not null) conditions.Add("(s.Mobile = @mobile AND s.DateOfBirth = @dob)");
        if (mobile.Length > 0) args.Add("@mobile", mobile);
        if (d.Dob is not null) args.Add("@dob", d.Dob.Value.ToDateTime(TimeOnly.MinValue), DbType.Date);
        if (conditions.Count == 0) return Array.Empty<PatientSummary>();

        var sql = $@"SELECT TOP (20) s.Uhid, s.TitleCode AS Title, s.FirstName, s.MiddleName, s.LastName, s.GenderCode AS Gender,
                            s.DateOfBirth AS Dob, s.Mobile, s.City, s.IsVip, s.AbhaNumber, s.NationalityCode AS Nationality, s.IsInternational, s.CreatedAt AS RegisteredAt
                       FROM pat.vPatientSummary s
                      WHERE (@exclude IS NULL OR s.Uhid <> @exclude) AND ({string.Join(" OR ", conditions)})
                      ORDER BY s.CreatedAt DESC";
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<PatientSummary>(sql, args)).ToList();
    }

    // ------------------------------------------------------------------ helpers: SQL
    private const string InsertPatientSql = @"
        INSERT pat.Patient (Uhid, FacilityId, TitleCode, FirstName, MiddleName, LastName, GenderCode, DateOfBirth, IsDobEstimated,
            MaritalCode, BloodGroupCode, NationalityCode, PreferredLanguageCode, ReligionCode, OccupationCode, EducationCode,
            MobileCountryCode, Mobile, AltPhone, Email, CommSms, CommWhatsapp, CommEmail, FatherName, MotherName, SpouseName,
            AbhaNumber, AbhaAddress, ReferralSourceCode, ReferredBy, IsVip, VipNote, Remarks, CreatedBy,
            ReportTo, DisabilityCode, DisabilityPercent, MotherPatientId, IsMlc, MlcNumber, MlcPoliceStation, MlcNote)
        OUTPUT INSERTED.PatientId, INSERTED.CreatedAt
        VALUES (@Uhid, @FacilityId, @Title, @FirstName, @MiddleName, @LastName, @Gender, @Dob, @DobEstimated,
            @MaritalStatus, @BloodGroup, @Nationality, @PreferredLanguage, @Religion, @Occupation, @Education,
            @MobileCountryCode, @Mobile, @AltPhone, @Email, @CommSms, @CommWhatsapp, @CommEmail, @FatherName, @MotherName, @SpouseName,
            @AbhaNumber, @AbhaAddress, @ReferralSource, @ReferredBy, @IsVip, @VipNote, @Remarks, @By,
            @ReportTo, @DisabilityCode, @DisabilityPercent, @MotherPatientId, @IsMlc, @MlcNumber, @MlcPoliceStation, @MlcNote);";

    private const string UpdatePatientSql = @"
        UPDATE pat.Patient SET TitleCode = @Title, FirstName = @FirstName, MiddleName = @MiddleName, LastName = @LastName,
            GenderCode = @Gender, DateOfBirth = @Dob, IsDobEstimated = @DobEstimated, MaritalCode = @MaritalStatus,
            BloodGroupCode = @BloodGroup, NationalityCode = @Nationality, PreferredLanguageCode = @PreferredLanguage,
            ReligionCode = @Religion, OccupationCode = @Occupation, EducationCode = @Education,
            MobileCountryCode = @MobileCountryCode, Mobile = @Mobile, AltPhone = @AltPhone, Email = @Email,
            CommSms = @CommSms, CommWhatsapp = @CommWhatsapp, CommEmail = @CommEmail,
            FatherName = @FatherName, MotherName = @MotherName, SpouseName = @SpouseName,
            AbhaNumber = @AbhaNumber, AbhaAddress = @AbhaAddress, ReferralSourceCode = @ReferralSource, ReferredBy = @ReferredBy,
            -- a changed ABHA number is no longer the one verified with ABDM (change 029)
            AbhaVerifiedAt = CASE WHEN AbhaNumber = @AbhaNumber THEN AbhaVerifiedAt END,
            AbhaVerifiedBy = CASE WHEN AbhaNumber = @AbhaNumber THEN AbhaVerifiedBy END,
            IsVip = @IsVip, VipNote = @VipNote, Remarks = @Remarks, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @By,
            ReportTo = @ReportTo, DisabilityCode = @DisabilityCode, DisabilityPercent = @DisabilityPercent, MotherPatientId = @MotherPatientId,
            IsMlc = @IsMlc, MlcNumber = @MlcNumber, MlcPoliceStation = @MlcPoliceStation, MlcNote = @MlcNote
        WHERE PatientId = @PatientId;";

    private static DynamicParameters Columns(PatientDto p, string uhid, int facilityId, string by)
    {
        var a = new DynamicParameters();
        a.Add("@Uhid", uhid, DbType.AnsiString);
        a.Add("@FacilityId", facilityId);
        a.Add("@Title", p.Title);
        a.Add("@FirstName", p.FirstName);
        a.Add("@MiddleName", p.MiddleName);
        a.Add("@LastName", p.LastName);
        a.Add("@Gender", p.Gender);
        a.Add("@Dob", p.Dob!.Value.ToDateTime(TimeOnly.MinValue), DbType.Date);
        a.Add("@DobEstimated", p.DobEstimated);
        a.Add("@MaritalStatus", p.MaritalStatus);
        a.Add("@BloodGroup", p.BloodGroup);
        a.Add("@Nationality", p.Nationality);
        a.Add("@PreferredLanguage", p.PreferredLanguage);
        a.Add("@Religion", p.Religion);
        a.Add("@Occupation", p.Occupation);
        a.Add("@Education", p.Education);
        a.Add("@MobileCountryCode", p.MobileCountryCode ?? "+91");
        a.Add("@Mobile", p.Mobile);
        a.Add("@AltPhone", p.AltPhone);
        a.Add("@Email", p.Email);
        a.Add("@CommSms", p.CommSms);
        a.Add("@CommWhatsapp", p.CommWhatsapp);
        a.Add("@CommEmail", p.CommEmail);
        a.Add("@FatherName", p.FatherName);
        a.Add("@MotherName", p.MotherName);
        a.Add("@SpouseName", p.SpouseName);
        a.Add("@AbhaNumber", p.AbhaNumber, DbType.AnsiStringFixedLength, size: 14);
        a.Add("@AbhaAddress", p.AbhaAddress);
        a.Add("@ReferralSource", p.ReferralSource);
        a.Add("@ReferredBy", p.ReferredBy);
        a.Add("@IsVip", p.IsVip);
        a.Add("@VipNote", p.IsVip ? p.VipNote : null);
        a.Add("@Remarks", p.Remarks);
        a.Add("@By", by);
        a.Add("@ReportTo", p.ReportTo);
        a.Add("@DisabilityCode", p.DisabilityCode);
        a.Add("@DisabilityPercent", p.DisabilityCode is null ? null : (byte?)p.DisabilityPercent);
        a.Add("@MotherPatientId", p.MotherPatientId);
        a.Add("@IsMlc", p.IsMlc);
        a.Add("@MlcNumber", p.IsMlc ? p.MlcNumber : null);
        a.Add("@MlcPoliceStation", p.IsMlc ? p.MlcPoliceStation : null);
        a.Add("@MlcNote", p.IsMlc ? p.MlcNote : null);
        return a;
    }

    private async Task SaveChildrenAsync(SqlConnection c, SqlTransaction tx, long id, PatientDto p, string by, string[] keepIdentifiers)
    {
        // Address (present address only in Phase 0)
        await c.ExecuteAsync("DELETE pat.PatientAddress WHERE PatientId = @id", new { id }, tx);
        if (p.Address is { } a)
        {
            // Link to the location masters (change 032): district by name in the state, city by name in the district
            // (a city not in the list is added "to review"). The names are stored as the masters spell them.
            var (districtId, cityId, district, city) = await Hmis.Api.Geo.GeoService.LinkAddress(c, tx, a.City, a.District, a.StateCode, by);
            await c.ExecuteAsync(@"INSERT pat.PatientAddress (PatientId, AddressType, Line1, Line2, Locality, City, District, StateCode, Pin, CountryCode, DistrictId, CityId)
                VALUES (@id, 'PRESENT', @Line1, @Line2, @Locality, @city, @district, @StateCode, @Pin, @CountryCode, @districtId, @cityId)",
                new { id, a.Line1, a.Line2, a.Locality, city, district, a.StateCode, a.Pin, a.CountryCode, districtId, cityId }, tx);
        }

        if (p.PermanentAddress is { } pa)
        {
            var (pDistrictId, pCityId, pDistrict, pCity) = await Hmis.Api.Geo.GeoService.LinkAddress(c, tx, pa.City, pa.District, pa.StateCode, by);
            await c.ExecuteAsync(@"INSERT pat.PatientAddress (PatientId, AddressType, Line1, Line2, Locality, City, District, StateCode, Pin, CountryCode, DistrictId, CityId)
                VALUES (@id, 'PERMANENT', @Line1, @Line2, @Locality, @city, @district, @StateCode, @Pin, @CountryCode, @districtId, @cityId)",
                new { id, pa.Line1, pa.Line2, pa.Locality, city = pCity, district = pDistrict, pa.StateCode, pa.Pin, pa.CountryCode, districtId = pDistrictId, cityId = pCityId }, tx);
        }

        // Referrals (change 094)
        // change 108: a referral keeps the day it was first noted (payouts count from it), and may name a referrer on the CRM list
        var before = (await c.QueryAsync<(string TypeCode, int? DoctorId, int? ReferrerId, string? Name, DateTime ReferredAt)>(
            "SELECT TypeCode, DoctorId, ReferrerId, Name, ReferredAt FROM pat.PatientReferral WHERE PatientId = @id", new { id }, tx)).ToList();
        await c.ExecuteAsync("DELETE pat.PatientReferral WHERE PatientId = @id", new { id }, tx);
        byte rn = 0;
        foreach (var r in p.Referrals)
        {
            if (r.ReferrerId is { } rid && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM crm.Referrer WHERE ReferrerId = @rid", new { rid }, tx) == 0) r.ReferrerId = null;
            var was = before.FirstOrDefault(x => x.TypeCode == r.Type && (r.ReferrerId is not null ? x.ReferrerId == r.ReferrerId
                : r.DoctorId is not null ? x.DoctorId == r.DoctorId : string.Equals(x.Name, r.Name, StringComparison.OrdinalIgnoreCase)));
            var rp = new DynamicParameters(new { id, rn = ++rn, r.Type, r.DoctorId, r.ReferrerId, r.Name, r.Place, r.Phone, r.Note });
            rp.Add("at", was.TypeCode is null ? (DateTime?)null : was.ReferredAt, DbType.DateTime2);   // datetime2, so the time is kept to the millisecond
            await c.ExecuteAsync(@"INSERT pat.PatientReferral (PatientId, SortOrder, TypeCode, DoctorId, ReferrerId, Name, Place, Phone, Note, ReferredAt)
                VALUES (@id, @rn, @Type, @DoctorId, @ReferrerId, @Name, @Place, @Phone, @Note, ISNULL(@at, SYSUTCDATETIME()))", rp, tx);
        }

        // Identity documents: rows the user left untouched (masked Aadhaar) are kept as they are.
        await c.ExecuteAsync("DELETE pat.PatientIdentifier WHERE PatientId = @id AND IdTypeCode NOT IN @keep",
            new { id, keep = keepIdentifiers.Length == 0 ? new[] { "\u0000" } : keepIdentifiers }, tx);
        foreach (var i in p.Identifiers.Where(i => !i.Keep))
        {
            var type = i.Type!.ToUpperInvariant();
            var number = Clean(i.Number!);
            var isAadhaar = type == "AADHAAR";
            await c.ExecuteAsync(@"INSERT pat.PatientIdentifier (PatientId, IdTypeCode, IdNumber, IdNumberMasked, IdNumberHash)
                VALUES (@id, @type, @number, @masked, @hash)",
                new
                {
                    id, type,
                    number = isAadhaar ? null : number,
                    masked = isAadhaar ? "XXXX XXXX " + number[^4..] : Mask(number),
                    hash = _ids.Hash(type, number)
                }, tx);
        }

        await c.ExecuteAsync("DELETE pat.PatientKin WHERE PatientId = @id", new { id }, tx);
        var order = 0;
        foreach (var k in p.Kin.Where(k => !string.IsNullOrWhiteSpace(k.Name)))
            await c.ExecuteAsync(@"INSERT pat.PatientKin (PatientId, Name, RelationCode, Phone, IsEmergencyContact, SortOrder)
                VALUES (@id, @Name, @Relation, @Phone, @IsEmergency, @order)",
                new { id, k.Name, k.Relation, k.Phone, k.IsEmergency, order = order++ }, tx);

        // Payer: keep history; the new default replaces the old one.
        var payer = p.Payer ?? new PayerDto { Type = "CASH", Settle = "CASH" };
        payer.Settle ??= "CASH";
        var current = await c.QuerySingleOrDefaultAsync<PayerDto>(@"SELECT ISNULL(PayerTypeCode, PayerType) AS Type, PayerType AS Settle, PayerId, PolicyNumber, MemberId,
                   EmployeeCode, SchemeCode, ValidTill, Reason
            FROM pat.PatientPayer WHERE PatientId = @id AND IsDefault = 1 AND IsActive = 1", new { id }, tx);
        var same = current is not null && current.Type == payer.Type && current.PayerId == payer.PayerId && current.PolicyNumber == payer.PolicyNumber
                   && current.MemberId == payer.MemberId && current.EmployeeCode == payer.EmployeeCode && current.SchemeCode == payer.SchemeCode
                   && current.ValidTill == payer.ValidTill && current.Settle == payer.Settle && current.Reason == payer.Reason;
        if (!same)
        {
            await c.ExecuteAsync("UPDATE pat.PatientPayer SET IsDefault = 0, IsActive = 0 WHERE PatientId = @id AND IsDefault = 1", new { id }, tx);
            await c.ExecuteAsync(@"INSERT pat.PatientPayer (PatientId, PayerType, PayerTypeCode, PayerId, SchemeCode, PolicyNumber, MemberId, EmployeeCode, ValidTill, Reason, CreatedBy)
                VALUES (@id, @Settle, @Type, @PayerId, @SchemeCode, @PolicyNumber, @MemberId, @EmployeeCode, @ValidTill, @Reason, @by)",
                new
                {
                    id, payer.Settle, payer.Type, payer.Reason, payer.PayerId, payer.SchemeCode, payer.PolicyNumber, payer.MemberId, payer.EmployeeCode,
                    ValidTill = payer.ValidTill?.ToDateTime(TimeOnly.MinValue), by
                }, tx);
        }

        // The company's referral letter (change 094): a new letter number adds a letter; the same number updates it.
        if (p.Letter is { LetterNo: not null } lt && payer.PayerId is { } lPayer && payer.Settle is "CORP" or "INS")
            await SaveLetterAsync(c, tx, id, lPayer, lt, by);

        // International details: replaced as a whole; removed if the patient is no longer marked international.
        await c.ExecuteAsync("DELETE pat.PatientAttendant WHERE PatientId = @id; DELETE pat.PatientInternational WHERE PatientId = @id;", new { id }, tx);
        if (p.International is { } intl)
        {
            static DateTime? D(DateOnly? d) => d?.ToDateTime(TimeOnly.MinValue);
            await c.ExecuteAsync(@"INSERT pat.PatientInternational (PatientId, PassportNumber, PassportCountryCode, PassportPlaceOfIssue, PassportIssueDate, PassportExpiryDate,
                    OciNumber, VisaTypeCode, VisaNumber, VisaEntriesCode, VisaPlaceOfIssue, VisaIssueDate, VisaValidTill,
                    ArrivalDate, ArrivedFromCode, PortOfArrival, IntendedStayDays, LocalStay,
                    HomeAddress, HomeCity, HomeCountryCode, HomePhone, HomeContactName, HomeContactRelationCode, HomeContactPhone,
                    SponsorCode, SponsorName, SponsorLetterNumber, SponsorLetterDate, FacilitatorName, FacilitatorPhone, ReferringHospital,
                    InterpreterNeeded, InterpreterLanguage, FormCSubmitted, FormCNumber, FormCDate)
                VALUES (@id, @PassportNumber, @PassportCountry, @PassportPlace, @PassportIssueDate, @PassportExpiryDate,
                    @OciNumber, @VisaType, @VisaNumber, @VisaEntries, @VisaPlace, @VisaIssueDate, @VisaValidTill,
                    @ArrivalDate, @ArrivedFrom, @PortOfArrival, @IntendedStayDays, @LocalStay,
                    @HomeAddress, @HomeCity, @HomeCountry, @HomePhone, @HomeContactName, @HomeContactRelation, @HomeContactPhone,
                    @Sponsor, @SponsorName, @SponsorLetterNumber, @SponsorLetterDate, @FacilitatorName, @FacilitatorPhone, @ReferringHospital,
                    @InterpreterNeeded, @InterpreterLanguage, @FormCSubmitted, @FormCNumber, @FormCDate)",
                new
                {
                    id, intl.PassportNumber, intl.PassportCountry, intl.PassportPlace, PassportIssueDate = D(intl.PassportIssueDate), PassportExpiryDate = D(intl.PassportExpiryDate),
                    intl.OciNumber, intl.VisaType, intl.VisaNumber, intl.VisaEntries, intl.VisaPlace, VisaIssueDate = D(intl.VisaIssueDate), VisaValidTill = D(intl.VisaValidTill),
                    ArrivalDate = D(intl.ArrivalDate), intl.ArrivedFrom, intl.PortOfArrival, intl.IntendedStayDays, intl.LocalStay,
                    intl.HomeAddress, intl.HomeCity, intl.HomeCountry, intl.HomePhone, intl.HomeContactName, intl.HomeContactRelation, intl.HomeContactPhone,
                    intl.Sponsor, intl.SponsorName, intl.SponsorLetterNumber, SponsorLetterDate = D(intl.SponsorLetterDate), intl.FacilitatorName, intl.FacilitatorPhone, intl.ReferringHospital,
                    intl.InterpreterNeeded, intl.InterpreterLanguage, intl.FormCSubmitted, intl.FormCNumber, FormCDate = D(intl.FormCDate)
                }, tx);
            var n = 0;
            foreach (var att in intl.Attendants)
                await c.ExecuteAsync(@"INSERT pat.PatientAttendant (PatientId, Name, RelationCode, PassportNumber, VisaNumber, SortOrder)
                    VALUES (@id, @Name, @Relation, @PassportNumber, @VisaNumber, @order)",
                    new { id, att.Name, att.Relation, att.PassportNumber, att.VisaNumber, order = n++ }, tx);
        }

        await c.ExecuteAsync("DELETE pat.PatientPhoto WHERE PatientId = @id", new { id }, tx);
        if (TryDecodePhoto(p.Photo, out var contentType, out var bytes))
            await c.ExecuteAsync("INSERT pat.PatientPhoto (PatientId, ContentType, ImageData, CapturedBy) VALUES (@id, @contentType, @bytes, @by)",
                new { id, contentType, bytes, by }, tx);
    }

    private static async Task AuditAsync(SqlConnection c, SqlTransaction tx, string uhid, char action, string? reason, object? oldValues, object? newValues, string by, int facilityId)
    {
        await c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, Reason, OldValues, NewValues, ChangedBy, FacilityId)
            VALUES ('Patient', @uhid, @action, @reason, @old, @new, @by, @facilityId)",
            new
            {
                uhid, action = action.ToString(), reason,
                old = oldValues is null ? null : JsonSerializer.Serialize(oldValues, AuditJson),
                @new = newValues is null ? null : JsonSerializer.Serialize(newValues, AuditJson),
                by, facilityId
            }, tx);
    }

    /// <summary>Copy for the audit log: no photo, identity numbers masked.</summary>
    private static PatientDto ForAudit(PatientDto p)
    {
        var copy = JsonSerializer.Deserialize<PatientDto>(JsonSerializer.Serialize(p))!;
        copy.Photo = p.Photo is null ? null : "(photo)";
        copy.ModificationReason = null;
        copy.Identifiers = p.Identifiers.Select(i => new IdentifierDto
        {
            Type = i.Type,
            Number = i.Keep || i.Masked || i.Number is null ? i.Number : Mask(Clean(i.Number)),
            Keep = i.Keep
        }).ToList();
        return copy;
    }

    // ------------------------------------------------------------------ helpers: validation
    private static void Normalise(PatientDto p)
    {
        static string? T(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        p.Title = T(p.Title); p.FirstName = T(p.FirstName); p.MiddleName = T(p.MiddleName); p.LastName = T(p.LastName);
        p.Gender = T(p.Gender); p.MaritalStatus = T(p.MaritalStatus); p.BloodGroup = T(p.BloodGroup); p.Nationality = T(p.Nationality);
        p.PreferredLanguage = T(p.PreferredLanguage); p.Religion = T(p.Religion); p.Occupation = T(p.Occupation); p.Education = T(p.Education);
        p.MobileCountryCode = T(p.MobileCountryCode) ?? "+91";
        p.Mobile = T(p.Mobile) is { } m ? new string(m.Where(char.IsDigit).ToArray()) : null;
        p.AltPhone = T(p.AltPhone) is { } ap ? new string(ap.Where(char.IsDigit).ToArray()) : null;
        p.Email = T(p.Email)?.ToLowerInvariant();
        p.FatherName = T(p.FatherName); p.MotherName = T(p.MotherName); p.SpouseName = T(p.SpouseName);
        p.AbhaNumber = T(p.AbhaNumber) is { } ab ? new string(ab.Where(char.IsDigit).ToArray()) : null;
        p.AbhaAddress = T(p.AbhaAddress)?.ToLowerInvariant();
        p.ReferralSource = T(p.ReferralSource); p.ReferredBy = T(p.ReferredBy); p.VipNote = T(p.VipNote); p.Remarks = T(p.Remarks);
        p.ModificationReason = T(p.ModificationReason);
        if (p.Address is { } a)
        {
            a.Line1 = T(a.Line1); a.Line2 = T(a.Line2); a.Locality = T(a.Locality); a.City = T(a.City); a.District = T(a.District);
            a.StateCode = T(a.StateCode); a.Pin = T(a.Pin); a.CountryCode = T(a.CountryCode);
        }
        p.Identifiers = p.Identifiers.Where(i => i.Keep || !string.IsNullOrWhiteSpace(i.Number)).ToList();
        p.Kin = p.Kin.Where(k => !string.IsNullOrWhiteSpace(k.Name) || !string.IsNullOrWhiteSpace(k.Phone)).ToList();
        foreach (var k in p.Kin) { k.Name = T(k.Name); k.Relation = T(k.Relation); k.Phone = T(k.Phone) is { } ph ? new string(ph.Where(char.IsDigit).ToArray()) : null; }
        if (p.Payer is { } py) { py.Type = T(py.Type)?.ToUpperInvariant() ?? "CASH"; py.PolicyNumber = T(py.PolicyNumber); py.MemberId = T(py.MemberId); py.EmployeeCode = T(py.EmployeeCode); py.SchemeCode = T(py.SchemeCode); py.Reason = T(py.Reason) is { } r && r.Length > 200 ? r[..200] : T(py.Reason); py.Settle = null; }
        if (p.International is { } intl)
        {
            static string? U(string? s) => string.IsNullOrWhiteSpace(s) ? null : new string(s.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
            intl.PassportNumber = U(intl.PassportNumber); intl.OciNumber = U(intl.OciNumber); intl.VisaNumber = U(intl.VisaNumber); intl.FormCNumber = T(intl.FormCNumber)?.ToUpperInvariant();
            intl.PassportCountry = T(intl.PassportCountry); intl.PassportPlace = T(intl.PassportPlace); intl.VisaType = T(intl.VisaType); intl.VisaEntries = T(intl.VisaEntries);
            intl.VisaPlace = T(intl.VisaPlace); intl.ArrivedFrom = T(intl.ArrivedFrom); intl.PortOfArrival = T(intl.PortOfArrival); intl.LocalStay = T(intl.LocalStay);
            intl.HomeAddress = T(intl.HomeAddress); intl.HomeCity = T(intl.HomeCity); intl.HomeCountry = T(intl.HomeCountry); intl.HomePhone = T(intl.HomePhone);
            intl.HomeContactName = T(intl.HomeContactName); intl.HomeContactRelation = T(intl.HomeContactRelation); intl.HomeContactPhone = T(intl.HomeContactPhone);
            intl.Sponsor = T(intl.Sponsor); intl.SponsorName = T(intl.SponsorName); intl.SponsorLetterNumber = T(intl.SponsorLetterNumber);
            intl.FacilitatorName = T(intl.FacilitatorName); intl.FacilitatorPhone = T(intl.FacilitatorPhone); intl.ReferringHospital = T(intl.ReferringHospital);
            intl.InterpreterLanguage = intl.InterpreterNeeded ? T(intl.InterpreterLanguage) : null;
            if (InternationalDto.NoVisaTypes.Contains(intl.VisaType)) { intl.VisaNumber = null; intl.VisaEntries = null; intl.VisaPlace = null; intl.VisaIssueDate = null; intl.VisaValidTill = null; }
            if (intl.Sponsor is null or "SELF") { intl.SponsorName = null; intl.SponsorLetterNumber = null; intl.SponsorLetterDate = null; }
            if (!intl.FormCSubmitted) { intl.FormCNumber = null; intl.FormCDate = null; }
            intl.Attendants = intl.Attendants.Where(x => !string.IsNullOrWhiteSpace(x.Name) || !string.IsNullOrWhiteSpace(x.PassportNumber)).ToList();
            foreach (var att in intl.Attendants) { att.Name = T(att.Name); att.Relation = T(att.Relation); att.PassportNumber = U(att.PassportNumber); att.VisaNumber = U(att.VisaNumber); }
        }
        NormaliseDetails(p);
    }

    private static Dictionary<string, string[]> Validate(PatientDto p, bool isUpdate)
    {
        var e = new Dictionary<string, string[]>();
        void Err(string field, string msg) => e[field] = new[] { msg };
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330));

        if (p.FirstName is null) Err("firstName", "Enter the first name");
        else if (p.FirstName.Length > 60) Err("firstName", "Up to 60 characters");
        if (p.MiddleName?.Length > 60) Err("middleName", "Up to 60 characters");
        if (p.LastName?.Length > 60) Err("lastName", "Up to 60 characters");
        if (p.Gender is null) Err("gender", "Choose the gender");
        if (p.Dob is null) Err("dob", "Enter the date of birth or the age");
        else if (p.Dob > today || p.Dob < today.AddYears(-130)) Err("dob", "Date of birth cannot be in the future or over 130 years ago");
        if (p.Nationality is null) Err("nationality", "Choose the nationality");

        if (p.Mobile is null) Err("mobile", "Enter the mobile number");
        else if (p.MobileCountryCode == "+91" ? !IndianMobile().IsMatch(p.Mobile) : p.Mobile.Length is < 6 or > 15)
            Err("mobile", p.MobileCountryCode == "+91" ? "Enter a 10-digit mobile number starting with 6 to 9" : "Enter the mobile number in digits");
        if (p.AltPhone is { Length: < 6 or > 15 }) Err("altPhone", "Enter digits only");
        if (p.Email is not null && !EmailPattern().IsMatch(p.Email)) Err("email", "Check the email address");

        if (p.Address?.Line1 is null) Err("address.line1", "Enter the house or street");
        if (p.Address?.City is null) Err("address.city", "Enter the city, town or village");
        if (p.Address?.Pin is { } pin && (p.Address.CountryCode ?? "IN") == "IN" && !PinPattern().IsMatch(pin))
            Err("address.pin", "PIN code has 6 digits and does not start with 0");

        if (p.AbhaNumber is { } abha && abha.Length != 14) Err("abhaNumber", "ABHA number has 14 digits");
        if (p.AbhaAddress is { } aa && !AbhaAddressPattern().IsMatch(aa)) Err("abhaAddress", "Looks like name@abdm");

        var seen = new HashSet<string>();
        foreach (var i in p.Identifiers)
        {
            var type = (i.Type ?? "").ToUpperInvariant();
            if (type.Length == 0) { Err("identifiers", "Choose the document type"); continue; }
            if (!seen.Add(type)) { Err("identifiers", "Each document type can be added once"); continue; }
            if (i.Keep) { if (!isUpdate) Err("identifiers", "Enter the document number"); continue; }
            var n = Clean(i.Number ?? "");
            var msg = type switch
            {
                "AADHAAR" => Aadhaar.IsValid(n) ? null : "Aadhaar number must be 12 digits and pass the check digit",
                "PAN" => PanPattern().IsMatch(n) ? null : "PAN must look like ABCDE1234F",
                "PASSPORT" => PassportPattern().IsMatch(n) ? null : "Passport number must be 6 to 12 letters or digits",
                _ => n.Length is >= 3 and <= 30 ? null : "Enter the document number"
            };
            if (msg is not null) Err("identifiers", msg);
        }
        if (p.International is { } intl)
        {
            bool PhoneOk(string? v) => v is null || IntlPhone().IsMatch(v);
            if (intl.PassportNumber is null) Err("international.passportNumber", "Enter the passport number");
            else if (!PassportPattern().IsMatch(intl.PassportNumber)) Err("international.passportNumber", "Passport number must be 6 to 12 letters or digits");
            if (intl.PassportCountry is null) Err("international.passportCountry", "Choose the issuing country");
            if (intl.PassportIssueDate > today) Err("international.passportIssueDate", "Issue date cannot be in the future");
            if (intl.PassportExpiryDate is null) Err("international.passportExpiryDate", "Enter the expiry date");
            else if (intl.PassportIssueDate is not null && intl.PassportExpiryDate <= intl.PassportIssueDate) Err("international.passportExpiryDate", "Expiry must be after the issue date");
            if (intl.VisaType is null) Err("international.visaType", "Choose the visa type");
            else if (!InternationalDto.NoVisaTypes.Contains(intl.VisaType))
            {
                if (intl.VisaNumber is null) Err("international.visaNumber", "Enter the visa number");
                if (intl.VisaValidTill is null) Err("international.visaValidTill", "Enter the visa validity");
            }
            if (intl.ArrivalDate is null) Err("international.arrivalDate", "Enter the date of arrival");
            else if (intl.ArrivalDate > today) Err("international.arrivalDate", "Arrival date cannot be in the future");
            if (intl.IntendedStayDays is < 1 or > 730) Err("international.intendedStayDays", "Enter 1 to 730 days");
            if (!PhoneOk(intl.HomePhone)) Err("international.homePhone", "Use digits, spaces and +");
            if (!PhoneOk(intl.HomeContactPhone)) Err("international.homeContactPhone", "Use digits, spaces and +");
            if (!PhoneOk(intl.FacilitatorPhone)) Err("international.facilitatorPhone", "Use digits, spaces and +");
            foreach (var a in intl.Attendants)
            {
                if (a.Name is null) { Err("international.attendants", "Enter each attendant’s name"); break; }
                if (a.PassportNumber is not null && !PassportPattern().IsMatch(a.PassportNumber)) { Err("international.attendants", "Attendant passport number must be 6 to 12 letters or digits"); break; }
            }
        }

        foreach (var k in p.Kin)
        {
            if (k.Name is null) { Err("kin", "Enter the contact person’s name"); break; }
            if (k.Relation is null) { Err("kin", "Choose the relationship"); break; }
            if (k.Phone is { Length: < 6 or > 15 }) { Err("kin", "Enter a valid phone number"); break; }
        }

        // Who pays is checked against the payer type master in ValidateCodesAsync.

        ValidateDetails(p, e, today);
        if (isUpdate && p.ModificationReason is null) Err("modificationReason", "Give a reason for the change");
        if (p.Photo is { Length: > 2_000_000 }) Err("photo", "Photo is too large");
        return e;
    }

    /// <summary>Checks that every code refers to an active entry in Lists and codes, and that payers exist.</summary>
    private static async Task ValidateCodesAsync(SqlConnection c, PatientDto p, Dictionary<string, string[]> e, string? uhid, string by)
    {
        await ValidatePayerAsync(c, p, e, uhid, by);
        var pairs = new List<(string Field, string Type, string? Code)>
        {
            ("title", "TITLE", p.Title), ("gender", "GENDER", p.Gender), ("maritalStatus", "MARITAL", p.MaritalStatus),
            ("bloodGroup", "BLOOD", p.BloodGroup), ("nationality", "NATIONALITY", p.Nationality), ("preferredLanguage", "LANGUAGE", p.PreferredLanguage),
            ("religion", "RELIGION", p.Religion), ("occupation", "OCCUPATION", p.Occupation), ("education", "EDUCATION", p.Education),
            ("referralSource", "REF_SOURCE", p.ReferralSource), ("address.stateCode", "STATE", p.Address?.StateCode),
            ("address.countryCode", "COUNTRY", p.Address?.CountryCode), ("payer.schemeCode", "GOV_SCHEME", p.Payer?.Settle == "GOV" ? p.Payer.SchemeCode : null)
        };
        pairs.AddRange(p.Kin.Select(k => ("kin", "RELATION", k.Relation)));
        if (p.International is { } intl)
        {
            pairs.Add(("international.passportCountry", "COUNTRY", intl.PassportCountry));
            pairs.Add(("international.visaType", "VISA_TYPE", intl.VisaType));
            pairs.Add(("international.visaEntries", "VISA_ENTRY", intl.VisaEntries));
            pairs.Add(("international.arrivedFrom", "COUNTRY", intl.ArrivedFrom));
            pairs.Add(("international.homeCountry", "COUNTRY", intl.HomeCountry));
            pairs.Add(("international.homeContactRelation", "RELATION", intl.HomeContactRelation));
            pairs.Add(("international.sponsor", "SPONSOR", intl.Sponsor));
            pairs.AddRange(intl.Attendants.Select(a => ("international.attendants", "RELATION", a.Relation)));
        }
        pairs.AddRange(p.Identifiers.Select(i => ("identifiers", "ID_TYPE", i.Type?.ToUpperInvariant())));
        await ValidateDetailsAsync(c, p, e, uhid, pairs);
        var wanted = pairs.Where(x => x.Code is not null).ToList();
        if (wanted.Count > 0)
        {
            var known = (await c.QueryAsync<(string TypeCode, string Code)>(
                    "SELECT TypeCode, Code FROM core.LookupValue WHERE IsActive = 1 AND TypeCode IN @types",
                    new { types = wanted.Select(w => w.Type).Distinct().ToArray() }))
                .ToHashSet();
            foreach (var w in wanted.Where(w => !known.Contains((w.Type, w.Code!))))
                e.TryAdd(w.Field, new[] { "This choice is not in the list any more; pick another" });
        }
    }

    /// <summary>
    /// Who pays, checked against the payer type master (change 034). Sets Payer.Settle (CASH, CORP, INS, GOV or FREE)
    /// and clears the boxes the type does not use. A type switched off later stays valid for patients who already have it.
    /// </summary>
    private static async Task ValidatePayerAsync(SqlConnection c, PatientDto p, Dictionary<string, string[]> e, string? uhid, string by)
    {
        var py = p.Payer ??= new PayerDto { Type = "CASH" };
        py.Type ??= "CASH";
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330));
        var t = await Hmis.Api.Billing.BillingService.PayerTypeAsync(c, null, py.Type);
        if (t is not null && !t.Active && uhid is not null)
        {
            var kept = await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM pat.PatientPayer pp JOIN pat.Patient x ON x.PatientId = pp.PatientId
                WHERE x.Uhid = @uhid AND pp.IsDefault = 1 AND pp.IsActive = 1 AND ISNULL(pp.PayerTypeCode, pp.PayerType) = @code", new { uhid, code = t.Code });
            if (kept == 0) t = null;
        }
        if (t is null || t.Kind is null || (!t.Active && uhid is null))
        {
            e.TryAdd("payer.type", new[] { "Choose who pays" });
            py.Settle = "CASH";
            return;
        }
        // Payer types the login's roles may choose (Roles and permissions, change 058). A patient keeps the type they already have.
        var allowed = await Hmis.Api.Staff.StaffService.AllowedPayerTypesAsync(c, by);
        if (allowed is not null && !allowed.Contains(t.Code))
        {
            var had = uhid is not null && await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM pat.PatientPayer pp JOIN pat.Patient x ON x.PatientId = pp.PatientId
                WHERE x.Uhid = @uhid AND pp.IsDefault = 1 AND pp.IsActive = 1 AND ISNULL(pp.PayerTypeCode, pp.PayerType) = @code", new { uhid, code = t.Code }) > 0;
            if (!had)
            {
                e.TryAdd("payer.type", new[] { $"Your role cannot register patients as '{t.Name}'. Ask the administrator to allow it in Roles and permissions." });
                return;
            }
        }
        if (t.Kind != "ORG") { py.PayerId = null; py.PolicyNumber = null; py.ValidTill = null; py.EmployeeCode = null; }
        else
        {
            if (!t.AskPolicy) { py.PolicyNumber = null; py.ValidTill = null; }
            if (!t.AskEmployeeCode) py.EmployeeCode = null;
        }
        if (t.Kind != "SCHEME") { py.SchemeCode = null; if (t.Kind != "ORG" || !t.AskPolicy) py.MemberId = null; }
        else if (!t.AskMemberId) py.MemberId = null;
        if (t.Kind != "FREE") py.Reason = null;

        switch (t.Kind)
        {
            case "ORG":
            {
                var label = (t.OrgLabel ?? "organisation").ToLowerInvariant();
                if (py.PayerId is not { } pid) { e.TryAdd("payer.payerId", new[] { $"Choose the {label}" }); py.Settle = "CORP"; break; }
                var org = await c.QuerySingleOrDefaultAsync<string>(
                    "SELECT PayerType FROM core.Payer WHERE PayerId = @pid AND IsActive = 1 AND ISNULL(PayerTypeCode, PayerType) = @code", new { pid, code = t.Code });
                if (org is null) e.TryAdd("payer.payerId", new[] { $"This {label} is not available under {t.Name}; pick another" });
                py.Settle = Hmis.Api.Billing.BillingService.SettleOf("ORG", org);
                if (py.ValidTill is { } vt && vt < today) e.TryAdd("payer.validTill", new[] { "The cover has expired" });
                break;
            }
            case "SCHEME":
                py.Settle = "GOV";
                if (py.SchemeCode is null) e.TryAdd("payer.schemeCode", new[] { "Choose the scheme" });
                break;
            case "FREE":
                py.Settle = "FREE";
                py.Reason ??= t.DefaultReason;   // left blank: the type's default reason
                if (t.ReasonRequired && (py.Reason is null || py.Reason.Length < 3)) e.TryAdd("payer.reason", new[] { "Give the reason for free care" });
                break;
            default:
                py.Settle = "CASH";
                break;
        }
    }

    private static string Clean(string s) => new string(s.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
    private static string Mask(string s) => s.Length <= 4 ? s : new string('X', s.Length - 4) + s[^4..];
    private static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[");

    private static bool TryDecodePhoto(string? dataUrl, out string contentType, out byte[] bytes)
    {
        contentType = ""; bytes = Array.Empty<byte>();
        if (string.IsNullOrEmpty(dataUrl)) return false;
        var m = DataUrl().Match(dataUrl);
        if (!m.Success) return false;
        try { bytes = Convert.FromBase64String(m.Groups[2].Value); } catch (FormatException) { return false; }
        contentType = m.Groups[1].Value;
        return bytes.Length > 0;
    }

    [GeneratedRegex("^[6-9][0-9]{9}$")] private static partial Regex IndianMobile();
    [GeneratedRegex("^[1-9][0-9]{5}$")] private static partial Regex PinPattern();
    [GeneratedRegex("^[^\\s@]+@[^\\s@]+\\.[^\\s@]{2,}$")] private static partial Regex EmailPattern();
    [GeneratedRegex("^[a-z0-9._]{4,32}@(abdm|sbx)$")] private static partial Regex AbhaAddressPattern();
    [GeneratedRegex("^[A-Z]{5}[0-9]{4}[A-Z]$")] private static partial Regex PanPattern();
    [GeneratedRegex("^[A-Z0-9]{6,12}$")] private static partial Regex PassportPattern();
    [GeneratedRegex("^[A-Za-z]{2,10}[-:][0-9]*$")] private static partial Regex UhidLike();
    [GeneratedRegex("^\\+?[0-9][0-9 -]{5,19}$")] private static partial Regex IntlPhone();
    [GeneratedRegex("^(?=.*[0-9])(?=.*[A-Z])[A-Z0-9]{6,12}$")] private static partial Regex PassportLike();
    [GeneratedRegex("^data:(image/(?:jpeg|png|webp));base64,(.+)$")] private static partial Regex DataUrl();
}

/// <summary>Aadhaar format and Verhoeff check digit.</summary>
public static class Aadhaar
{
    private static readonly int[,] D =
    {
        {0,1,2,3,4,5,6,7,8,9},{1,2,3,4,0,6,7,8,9,5},{2,3,4,0,1,7,8,9,5,6},{3,4,0,1,2,8,9,5,6,7},{4,0,1,2,3,9,5,6,7,8},
        {5,9,8,7,6,0,4,3,2,1},{6,5,9,8,7,1,0,4,3,2},{7,6,5,9,8,2,1,0,4,3},{8,7,6,5,9,3,2,1,0,4},{9,8,7,6,5,4,3,2,1,0}
    };
    private static readonly int[,] P =
    {
        {0,1,2,3,4,5,6,7,8,9},{1,5,7,6,2,8,3,0,9,4},{5,8,0,3,7,9,6,1,4,2},{8,9,1,6,0,4,3,5,2,7},
        {9,4,5,3,1,2,6,8,7,0},{4,2,8,6,5,7,3,9,0,1},{2,7,9,3,8,0,6,4,1,5},{7,0,4,6,9,1,3,2,5,8}
    };

    public static bool IsValid(string n)
    {
        if (n.Length != 12 || n[0] < '2' || !n.All(char.IsDigit)) return false;
        var c = 0;
        for (var i = 0; i < n.Length; i++) c = D[c, P[i % 8, n[n.Length - 1 - i] - '0']];
        return c == 0;
    }
}
