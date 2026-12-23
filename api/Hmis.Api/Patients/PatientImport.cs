using System.Globalization;
using Dapper;
using Hmis.Api.Billing;
using Hmis.Api.Data;

namespace Hmis.Api.Patients;

/// <summary>
/// Patient import (change 079, Studio › Patient import, administrators only): one sheet row = one patient, registered through
/// the same checks and UHID numbering as the registration screen. Lists (title, gender, religion, …) take the code or the name
/// shown on the screen. A row whose first name, last name, date of birth and mobile match a patient already registered
/// (or an earlier row) is skipped, so the same sheet can be uploaded twice without making duplicates.
/// </summary>
public sealed class PatientImportService
{
    private readonly Db _db;
    private readonly PatientService _svc;
    public const int MaxRows = 500;   // per call; the screen sends the sheet in parts
    public PatientImportService(Db db, PatientService svc) { _db = db; _svc = svc; }

    /// <summary>The sheet's columns, in order (the template).</summary>
    public static readonly string[] Columns =
    {
        "title", "firstName", "middleName", "lastName", "gender", "dob", "ageYears", "maritalStatus", "bloodGroup", "nationality", "preferredLanguage",
        "religion", "occupation", "education", "mobile", "altPhone", "email", "commSms", "commWhatsapp", "fatherName", "motherName", "spouseName",
        "addressLine1", "addressLine2", "locality", "city", "district", "stateCode", "pin", "countryCode",
        "kinName", "kinRelation", "kinPhone", "payerType", "schemeCode", "memberId", "freeReason", "referralSource", "referredBy", "isVip", "remarks",
        "registeredAt"   // change 080: when the patient was registered (IST), e.g. 2026-12-01 09:15; empty = now
    };

    private static readonly (string Col, string Type)[] Lists =
    {
        ("title", "TITLE"), ("gender", "GENDER"), ("maritalStatus", "MARITAL"), ("bloodGroup", "BLOOD"), ("nationality", "NATIONALITY"),
        ("preferredLanguage", "LANGUAGE"), ("religion", "RELIGION"), ("occupation", "OCCUPATION"), ("education", "EDUCATION"),
        ("stateCode", "STATE"), ("countryCode", "COUNTRY"), ("kinRelation", "RELATION"), ("schemeCode", "GOV_SCHEME"), ("referralSource", "REF_SOURCE")
    };

    public async Task<ImportResult> ImportAsync(ServiceImport body, int firstRow, string by, int facilityId)
    {
        var rows = body.Rows ?? new();
        if (rows.Count == 0) throw new ValidationFailed(new() { ["rows"] = new[] { "The sheet has no rows" } });
        if (rows.Count > MaxRows) throw new ValidationFailed(new() { ["rows"] = new[] { $"Send at most {MaxRows} rows at a time" } });
        var dry = body.DryRun ?? true;
        if (firstRow < 2) firstRow = 2;

        // the lists' codes and names, and the payer types
        await using var c = await _db.OpenAsync();
        var lv = (await c.QueryAsync<(string TypeCode, string Code, string Name)>(
            "SELECT TypeCode, Code, Name FROM core.LookupValue WHERE IsActive = 1 AND TypeCode IN @types", new { types = Lists.Select(l => l.Type).Distinct().ToArray() })).ToList();
        var codeOf = new Dictionary<(string, string), string>();
        foreach (var x in lv) { codeOf.TryAdd((x.TypeCode, x.Code.ToUpperInvariant()), x.Code); codeOf.TryAdd((x.TypeCode, x.Name.Trim().ToUpperInvariant()), x.Code); }
        var payerTypes = (await c.QueryAsync<(string Code, string Name)>("SELECT Code, Name FROM core.PayerType")).ToList();
        var payerOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in payerTypes) { payerOf.TryAdd(t.Code, t.Code); payerOf.TryAdd(t.Name.Trim(), t.Code); }

        var results = new List<ImportRow>();
        var parsed = new List<(int Row, PatientDto P, List<string> Err, DateTime? At)>();
        var nowIst = DateTime.UtcNow.AddMinutes(330);
        for (var i = 0; i < rows.Count; i++)
        {
            var r = new Dictionary<string, string?>(rows[i], StringComparer.OrdinalIgnoreCase);
            var err = new List<string>();
            string? S(string k) => r.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
            string? L(string col)
            {
                var v = S(col); if (v is null) return null;
                var type = Lists.First(l => l.Col == col).Type;
                if (codeOf.TryGetValue((type, v.ToUpperInvariant()), out var code)) return code;
                err.Add($"{col}: “{v}” is not in the list");
                return null;
            }
            bool YN(string k, bool dflt) => S(k)?.ToUpperInvariant() switch { "Y" or "YES" or "1" or "TRUE" => true, "N" or "NO" or "0" or "FALSE" => false, null => dflt, _ => dflt };

            var p = new PatientDto
            {
                Title = L("title"), FirstName = S("firstName"), MiddleName = S("middleName"), LastName = S("lastName"), Gender = L("gender"),
                MaritalStatus = L("maritalStatus"), BloodGroup = L("bloodGroup"), Nationality = L("nationality") ?? "IN", PreferredLanguage = L("preferredLanguage"),
                Religion = L("religion"), Occupation = L("occupation"), Education = L("education"),
                MobileCountryCode = "+91", Mobile = S("mobile"), AltPhone = S("altPhone"), Email = S("email"),
                CommSms = YN("commSms", true), CommWhatsapp = YN("commWhatsapp", true),
                FatherName = S("fatherName"), MotherName = S("motherName"), SpouseName = S("spouseName"),
                ReferralSource = L("referralSource"), ReferredBy = S("referredBy"), IsVip = YN("isVip", false), Remarks = S("remarks"),
                Address = new AddressDto { Line1 = S("addressLine1"), Line2 = S("addressLine2"), Locality = S("locality"), City = S("city"), District = S("district"),
                    StateCode = L("stateCode"), Pin = S("pin"), CountryCode = L("countryCode") ?? "IN" }
            };
            // date of birth, or age in years (then marked as estimated)
            var dob = S("dob");
            if (dob is not null)
            {
                if (DateOnly.TryParseExact(dob, new[] { "yyyy-MM-dd", "dd-MM-yyyy", "dd/MM/yyyy", "d/M/yyyy", "d-M-yyyy", "dd.MM.yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) p.Dob = d;
                else err.Add($"dob: “{dob}” is not a date (use 1985-04-23 or 23-04-1985)");
            }
            else if (S("ageYears") is { } age)
            {
                if (int.TryParse(age, out var y) && y is >= 0 and <= 120)
                {
                    var today = DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330));
                    p.Dob = new DateOnly(today.Year - y, 1, 1); p.DobEstimated = true;
                }
                else err.Add($"ageYears: “{age}” is not an age in years");
            }
            if (S("kinName") is { } kn) p.Kin.Add(new KinDto { Name = kn, Relation = L("kinRelation"), Phone = S("kinPhone"), IsEmergency = true });
            var pt = S("payerType") ?? "CASH";
            if (!payerOf.TryGetValue(pt, out var ptc)) { err.Add($"payerType: “{pt}” is not a payer type"); ptc = "CASH"; }
            p.Payer = new PayerDto { Type = ptc, SchemeCode = L("schemeCode"), MemberId = S("memberId"), Reason = S("freeReason") };
            // registration time (IST) for patients registered earlier; stored in UTC like every registration
            DateTime? atUtc = null;
            if (S("registeredAt") is { } ra)
            {
                if (DateTime.TryParseExact(ra, new[] { "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "dd-MM-yyyy HH:mm", "dd/MM/yyyy HH:mm", "yyyy-MM-dd", "dd-MM-yyyy", "dd/MM/yyyy" },
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var ist))
                {
                    if (ist.TimeOfDay == TimeSpan.Zero && ra.Length <= 10) ist = ist.AddHours(10);   // a date alone: 10 in the morning
                    if (ist > nowIst) err.Add("registeredAt: cannot be in the future");
                    else if (ist.Year < 2000) err.Add("registeredAt: before the year 2000");
                    else if (p.Dob is { } bd && DateOnly.FromDateTime(ist) < bd) err.Add("registeredAt: before the date of birth");
                    else atUtc = DateTime.SpecifyKind(ist.AddMinutes(-330), DateTimeKind.Utc);
                }
                else err.Add($"registeredAt: “{ra}” is not a date and time (use 2026-12-01 09:15)");
            }
            parsed.Add((firstRow + i, p, err, atUtc));
        }

        // already registered (same first name, last name, date of birth and mobile) or repeated in the sheet
        var mobiles = parsed.Select(x => new string((x.P.Mobile ?? "").Where(char.IsDigit).ToArray())).Where(m => m.Length > 0).Distinct().ToArray();
        var existing = new Dictionary<string, string>();
        foreach (var part in mobiles.Chunk(1000))
            foreach (var x in await c.QueryAsync<(string Uhid, string FirstName, string? LastName, DateTime? Dob, string Mobile)>(
                "SELECT Uhid, FirstName, LastName, CAST(DateOfBirth AS datetime2) AS Dob, Mobile FROM pat.Patient WHERE Mobile IN @part", new { part }))
                existing.TryAdd(Key(x.FirstName, x.LastName, x.Dob is { } d ? DateOnly.FromDateTime(d) : null, x.Mobile), x.Uhid);
        var seen = new HashSet<string>();

        foreach (var (row, p, err, at) in parsed)
        {
            var name = string.Join(' ', new[] { p.FirstName, p.MiddleName, p.LastName }.Where(s => !string.IsNullOrWhiteSpace(s)));
            var key = Key(p.FirstName, p.LastName, p.Dob, new string((p.Mobile ?? "").Where(char.IsDigit).ToArray()));
            if (existing.TryGetValue(key, out var have)) { results.Add(new ImportRow(row, have, name, "skipped", "Already registered with this name, date of birth and mobile")); continue; }
            if (!seen.Add(key)) { results.Add(new ImportRow(row, null, name, "skipped", "The same patient is on an earlier row")); continue; }
            if (err.Count > 0) { results.Add(new ImportRow(row, null, name, "refused", string.Join("; ", err))); continue; }
            try
            {
                if (dry)
                {
                    var e = await _svc.CheckAsync(p, by);
                    results.Add(e.Count == 0 ? new ImportRow(row, null, name, "will add", null) : new ImportRow(row, null, name, "refused", Msg(e)));
                }
                else
                {
                    var (uhid, _) = await _svc.RegisterAsync(p, by, facilityId, at);
                    results.Add(new ImportRow(row, uhid, name, "added", null));
                }
            }
            catch (ValidationFailed v) { results.Add(new ImportRow(row, null, name, "refused", Msg(v.Errors))); }
        }
        return new ImportResult(results.Count(x => x.Result is "added" or "will add"), 0, results.Count(x => x.Result == "refused"), results);
    }

    private static string Key(string? f, string? l, DateOnly? dob, string? mobile) =>
        $"{(f ?? "").Trim().ToUpperInvariant()}|{(l ?? "").Trim().ToUpperInvariant()}|{dob:yyyy-MM-dd}|{mobile}";
    private static string Msg(IDictionary<string, string[]> e) => string.Join("; ", e.Select(x => $"{x.Key}: {string.Join(", ", x.Value)}"));
}
