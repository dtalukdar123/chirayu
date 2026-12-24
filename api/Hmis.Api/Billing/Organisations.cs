using System.Data;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Billing;

// ------------------------------------------------------------------ organisation (company / insurer) master

/// <summary>A company, insurer or TPA the hospital bills (table core.Payer). Used both to read and to save.</summary>
public sealed class Organisation
{
    public int Id { get; set; }
    public string Type { get; set; } = "";              // CORP (company) or INS (insurer / TPA): matches the patient's payer type
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Active { get; set; } = true;
    public string? PayerTypeCode { get; set; }          // the "Who pays" button it is listed under (core.PayerType, kind ORG)

    // what it is
    public string? Classification { get; set; }          // ORG_CLASS list
    public string Category { get; set; } = "NONE";       // ORG_CATEGORY list
    public string? ShortName { get; set; }
    public bool IsInternational { get; set; }

    // how its patients are billed
    public string BillingType { get; set; } = "CREDIT";  // CREDIT: the organisation pays; FREE: nobody pays
    public string CreditScope { get; set; } = "BOTH";    // BOTH, OPD, IPD: where credit or free applies; elsewhere the bill is cash
    public bool CashBillOpd { get; set; }
    public bool CashBillIpd { get; set; }
    public bool CashBillPharmacy { get; set; }
    public decimal CopayPercent { get; set; }
    public int? CreditDays { get; set; }
    public decimal? CreditLimit { get; set; }
    public int? DispatchBillDays { get; set; }
    public decimal? SecurityDepositPercent { get; set; }
    public string? MouNumber { get; set; }
    public DateOnly? MouStart { get; set; }
    public DateOnly? MouEnd { get; set; }

    // contact and address
    public string? ContactPerson { get; set; }
    public string? Designation { get; set; }
    public string? Phone1 { get; set; }
    public string? Phone2 { get; set; }
    public string? MobileCode { get; set; }
    public string? Mobile { get; set; }
    public string? Email { get; set; }
    public string? Fax { get; set; }
    public string? Website { get; set; }
    public string? GstNo { get; set; }
    public string? PanNo { get; set; }
    public string? AddressLine { get; set; }
    public string? City { get; set; }
    public string? District { get; set; }
    public string? StateCode { get; set; }
    public string? CountryCode { get; set; }
    public string? PinCode { get; set; }

    // policies
    public bool ConsultFeeFromOrg { get; set; }
    public bool RegistrationFeeWaived { get; set; }
    /// <summary>Change 094: OPD credit only with a valid referral letter (LOA) entered for the patient.</summary>
    public bool LetterRequired { get; set; }
    public bool ApprovalRequired { get; set; }
    public bool EmployeeDetailsOptional { get; set; }
    public bool DepositNotRequired { get; set; }
    public bool EstimateNotRequired { get; set; }
    public bool KycRequired { get; set; }
    public decimal? KycLimit { get; set; }
    public bool CcnRequired { get; set; }
    public bool CaseNoRequired { get; set; }
    public bool SendLabReports { get; set; }
    public bool HideBillsFromPatient { get; set; }
    public bool NoDischargeIndent { get; set; }
    public bool LowCostBrand { get; set; }
    public bool ValidityApplies { get; set; }
    public int? FreeFollowUpDays { get; set; }
    public int? FreeFollowUpVisits { get; set; }
    public string PharmacySaleBasis { get; set; } = "MRP";
    public decimal? PurchaseAddOnPercent { get; set; }
    public string? ClaimSubmission { get; set; }        // PORTAL or MAIL
    public string? CoverLetterHeader { get; set; }
    public string? Remarks { get; set; }

    // finance
    public string? GlOpd { get; set; }
    public string? GlIpd { get; set; }
    public string? GlPharmacy { get; set; }
    public string? GlTdsReceivable { get; set; }
    public string? GlDisallowed { get; set; }
    public string? GlMou { get; set; }
    public string? GlMouDiscount { get; set; }
    public string? GlCashDiscount { get; set; }
    public string? GlPortalFees { get; set; }
    public string? TallyLedger { get; set; }
    public string? CostCenter { get; set; }

    // read only
    public int TariffCount { get; set; }
    public DateTime? CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }

    public List<OrgContact>? Contacts { get; set; }
    public List<OrgDocument>? Documents { get; set; }
    public List<OrgDoctorFee>? DoctorFees { get; set; }
}

public sealed class OrgContact
{
    public string? Name { get; set; }
    public string? Role { get; set; }
    public string? Mobile { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
}

public sealed class OrgDocument
{
    public string? DocTypeCode { get; set; }
    public bool Mandatory { get; set; } = true;
}

public sealed class OrgDoctorFee
{
    public int? DoctorId { get; set; }                   // null = every doctor
    public string? DoctorName { get; set; }
    public decimal NewVisitFee { get; set; }
    public decimal FollowUpFee { get; set; }
}

/// <summary>The few organisation settings billing needs.</summary>
internal sealed class OrgRules
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public bool Active { get; set; }
    public string BillingType { get; set; } = "CREDIT";
    public string CreditScope { get; set; } = "BOTH";
    public bool CashBillOpd { get; set; }
    public decimal CopayPercent { get; set; }
    public DateOnly? MouEnd { get; set; }
    public bool ConsultFeeFromOrg { get; set; }
    public bool LetterRequired { get; set; }
}

/// <summary>The referral letter a credit bill uses (change 094).</summary>
internal sealed class LetterTerms
{
    public long Id { get; set; }
    public string LetterNo { get; set; } = "";
    public DateOnly ValidTill { get; set; }
    public decimal? OrgPercent { get; set; }
    public bool CoversConsult { get; set; }
    public bool CoversServices { get; set; }
    public decimal? CreditLimit { get; set; }
    public decimal CreditUsed { get; set; }
    public decimal? CreditLeft => CreditLimit is { } l ? Math.Max(0, l - CreditUsed) : null;
}

public sealed partial class BillingService
{
    /// <summary>Columns of core.Payer that are saved as they are (same name as the property).</summary>
    private static readonly string[] OrgColumns =
    {
        "PayerTypeCode", "Classification", "Category", "ShortName", "IsInternational", "BillingType", "CreditScope", "CashBillOpd", "CashBillIpd", "CashBillPharmacy",
        "CopayPercent", "CreditDays", "CreditLimit", "DispatchBillDays", "SecurityDepositPercent", "MouNumber", "MouStart", "MouEnd",
        "ContactPerson", "Designation", "Phone1", "Phone2", "MobileCode", "Mobile", "Email", "Fax", "Website", "GstNo", "PanNo",
        "AddressLine", "City", "District", "StateCode", "CountryCode", "PinCode",
        "ConsultFeeFromOrg", "RegistrationFeeWaived", "LetterRequired", "ApprovalRequired", "EmployeeDetailsOptional", "DepositNotRequired", "EstimateNotRequired",
        "KycRequired", "KycLimit", "CcnRequired", "CaseNoRequired", "SendLabReports", "HideBillsFromPatient", "NoDischargeIndent", "LowCostBrand",
        "ValidityApplies", "FreeFollowUpDays", "FreeFollowUpVisits", "PharmacySaleBasis", "PurchaseAddOnPercent", "ClaimSubmission",
        "CoverLetterHeader", "Remarks",
        "GlOpd", "GlIpd", "GlPharmacy", "GlTdsReceivable", "GlDisallowed", "GlMou", "GlMouDiscount", "GlCashDiscount", "GlPortalFees", "TallyLedger", "CostCenter"
    };

    private static readonly string OrgSql = $@"
        SELECT p.PayerId AS Id, p.PayerType AS Type, p.Code, p.Name, p.IsActive AS Active, {string.Join(", ", OrgColumns.Select(x => "p." + x))},
               p.CreatedAt, p.CreatedBy, p.UpdatedAt, p.UpdatedBy,
               (SELECT COUNT(*) FROM bill.Tariff t WHERE t.PayerId = p.PayerId) AS TariffCount
          FROM core.Payer p";

    [GeneratedRegex(@"^[0-9]{2}[A-Z]{5}[0-9]{4}[A-Z][1-9A-Z]Z[0-9A-Z]$")] private static partial Regex GstRx();
    [GeneratedRegex(@"^[A-Z]{5}[0-9]{4}[A-Z]$")] private static partial Regex PanRx();
    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")] private static partial Regex EmailRx();
    [GeneratedRegex(@"^[0-9+\-() ]{5,20}$")] private static partial Regex PhoneRx();
    [GeneratedRegex(@"^\+[0-9]{1,4}$")] private static partial Regex DialRx();

    /// <summary>The list (for screens and the registration drop-down). Detail lists are left out.</summary>
    public async Task<IEnumerable<Organisation>> PayersAsync(bool includeInactive)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<Organisation>(OrgSql + " WHERE (@all = 1 OR p.IsActive = 1) ORDER BY p.Name", new { all = includeInactive ? 1 : 0 });
    }

    public async Task<Organisation> PayerAsync(int id)
    {
        await using var c = await _db.OpenAsync();
        return await LoadOrg(c, null, id);
    }

    private static async Task<Organisation> LoadOrg(SqlConnection c, IDbTransaction? tx, int id)
    {
        var o = await c.QuerySingleOrDefaultAsync<Organisation>(OrgSql + " WHERE p.PayerId = @id", new { id }, tx) ?? throw new NotFound("Company or insurer not found");
        o.Contacts = (await c.QueryAsync<OrgContact>("SELECT Name, Role, Mobile, Phone, Email FROM core.PayerContact WHERE PayerId = @id ORDER BY SortOrder", new { id }, tx)).ToList();
        o.Documents = (await c.QueryAsync<OrgDocument>("SELECT DocTypeCode, IsMandatory AS Mandatory FROM core.PayerDocument WHERE PayerId = @id ORDER BY DocTypeCode", new { id }, tx)).ToList();
        o.DoctorFees = (await c.QueryAsync<OrgDoctorFee>(@"SELECT f.DoctorId, d.FullName AS DoctorName, f.NewVisitFee, f.FollowUpFee
              FROM core.PayerDoctorFee f LEFT JOIN opd.Doctor d ON d.DoctorId = f.DoctorId WHERE f.PayerId = @id ORDER BY CASE WHEN f.DoctorId IS NULL THEN 0 ELSE 1 END, d.FullName", new { id }, tx)).ToList();
        return o;
    }

    /// <summary>Cleans and checks what the screen sent. Returns the cleaned organisation or throws with every problem found.</summary>
    private static async Task<Organisation> CheckOrg(SqlConnection c, Organisation b)
    {
        var e = new Dictionary<string, string[]>();
        void Bad(string f, string m) { if (!e.ContainsKey(f)) e[f] = new[] { m }; }
        string? Up(string? s, int max) => Clean(s, max)?.ToUpperInvariant();
        bool Pct(decimal? v) => v is null || (v >= 0 && v <= 100);

        var o = new Organisation
        {
            Name = Clean(b.Name, 200) ?? "", Type = (b.Type ?? "").Trim().ToUpperInvariant(), Active = b.Active,
            PayerTypeCode = Up(b.PayerTypeCode, 10),
            Classification = Up(b.Classification, 20), Category = Up(b.Category, 20) ?? "NONE", ShortName = Clean(b.ShortName, 40), IsInternational = b.IsInternational,
            BillingType = Up(b.BillingType, 10) ?? "CREDIT", CreditScope = Up(b.CreditScope, 10) ?? "BOTH",
            CashBillOpd = b.CashBillOpd, CashBillIpd = b.CashBillIpd, CashBillPharmacy = b.CashBillPharmacy,
            CopayPercent = R2(b.CopayPercent), CreditDays = b.CreditDays, CreditLimit = b.CreditLimit is { } cl ? R2(cl) : null,
            DispatchBillDays = b.DispatchBillDays, SecurityDepositPercent = b.SecurityDepositPercent, MouNumber = Clean(b.MouNumber, 50),
            MouStart = b.MouStart, MouEnd = b.MouEnd,
            ContactPerson = Clean(b.ContactPerson, 100), Designation = Clean(b.Designation, 80), Phone1 = Clean(b.Phone1, 20), Phone2 = Clean(b.Phone2, 20),
            MobileCode = Clean(b.MobileCode, 6), Mobile = Clean(b.Mobile, 15), Email = Clean(b.Email, 120)?.ToLowerInvariant(), Fax = Clean(b.Fax, 20),
            Website = Clean(b.Website, 150), GstNo = Up(b.GstNo, 15), PanNo = Up(b.PanNo, 10),
            AddressLine = Clean(b.AddressLine, 300), City = Clean(b.City, 60), District = Clean(b.District, 60), StateCode = Up(b.StateCode, 20),
            CountryCode = Up(b.CountryCode, 20), PinCode = Clean(b.PinCode, 10),
            ConsultFeeFromOrg = b.ConsultFeeFromOrg, RegistrationFeeWaived = b.RegistrationFeeWaived, LetterRequired = b.LetterRequired, ApprovalRequired = b.ApprovalRequired,
            EmployeeDetailsOptional = b.EmployeeDetailsOptional, DepositNotRequired = b.DepositNotRequired, EstimateNotRequired = b.EstimateNotRequired,
            KycRequired = b.KycRequired, KycLimit = b.KycRequired && b.KycLimit is { } kl ? R2(kl) : null, CcnRequired = b.CcnRequired, CaseNoRequired = b.CaseNoRequired,
            SendLabReports = b.SendLabReports, HideBillsFromPatient = b.HideBillsFromPatient, NoDischargeIndent = b.NoDischargeIndent, LowCostBrand = b.LowCostBrand,
            ValidityApplies = b.ValidityApplies, FreeFollowUpDays = b.ValidityApplies ? b.FreeFollowUpDays : null, FreeFollowUpVisits = b.ValidityApplies ? b.FreeFollowUpVisits : null,
            PharmacySaleBasis = Up(b.PharmacySaleBasis, 10) ?? "MRP", PurchaseAddOnPercent = b.PurchaseAddOnPercent, ClaimSubmission = Up(b.ClaimSubmission, 10),
            CoverLetterHeader = Clean(b.CoverLetterHeader, 2000), Remarks = Clean(b.Remarks, 500),
            GlOpd = Up(b.GlOpd, 50), GlIpd = Up(b.GlIpd, 50), GlPharmacy = Up(b.GlPharmacy, 50), GlTdsReceivable = Up(b.GlTdsReceivable, 50),
            GlDisallowed = Up(b.GlDisallowed, 50), GlMou = Up(b.GlMou, 50), GlMouDiscount = Up(b.GlMouDiscount, 50), GlCashDiscount = Up(b.GlCashDiscount, 50),
            GlPortalFees = Up(b.GlPortalFees, 50), TallyLedger = Clean(b.TallyLedger, 100), CostCenter = Clean(b.CostCenter, 100)
        };

        if (o.Name.Length < 2) Bad("name", "Enter the organisation name");
        if (o.Type is not ("CORP" or "INS")) Bad("type", "Choose company or insurer / TPA");
        if (o.BillingType is not ("CREDIT" or "FREE")) Bad("billingType", "Choose Credit or Free");
        if (o.CreditScope is not ("BOTH" or "OPD" or "IPD")) Bad("creditScope", "Choose where credit applies");
        if (o.PharmacySaleBasis is not ("MRP" or "PURCHASE")) Bad("pharmacySaleBasis", "Choose MRP or purchase price");
        if (o.ClaimSubmission is not (null or "PORTAL" or "MAIL")) Bad("claimSubmission", "Choose portal or mail");
        if (!Pct(o.CopayPercent)) Bad("copayPercent", "Co-payment must be 0 to 100 %");
        if (o.BillingType == "FREE" && o.CopayPercent > 0) Bad("copayPercent", "A free organisation has no co-payment");
        if (!Pct(o.SecurityDepositPercent)) Bad("securityDepositPercent", "Must be 0 to 100 %");
        if (!Pct(o.PurchaseAddOnPercent)) Bad("purchaseAddOnPercent", "Must be 0 to 100 %");
        if (o.CreditDays is < 0 or > 365) Bad("creditDays", "Credit days must be 0 to 365");
        if (o.DispatchBillDays is < 0 or > 365) Bad("dispatchBillDays", "Must be 0 to 365 days");
        if (o.CreditLimit is < 0) Bad("creditLimit", "The credit limit cannot be negative");
        if (o.KycLimit is < 0) Bad("kycLimit", "The KYC limit cannot be negative");
        if (o.FreeFollowUpDays is < 0 or > 365) Bad("freeFollowUpDays", "Must be 0 to 365 days");
        if (o.FreeFollowUpVisits is < 0 or > 50) Bad("freeFollowUpVisits", "Must be 0 to 50 visits");
        if (o.MouStart is { } ms && o.MouEnd is { } me && me < ms) Bad("mouEnd", "The MOU ends before it starts");
        if (o.Email is not null && !EmailRx().IsMatch(o.Email)) Bad("email", "Enter a valid e-mail address");
        if (o.Phone1 is not null && !PhoneRx().IsMatch(o.Phone1)) Bad("phone1", "Enter a valid phone number");
        if (o.Phone2 is not null && !PhoneRx().IsMatch(o.Phone2)) Bad("phone2", "Enter a valid phone number");
        if (o.Fax is not null && !PhoneRx().IsMatch(o.Fax)) Bad("fax", "Enter a valid fax number");
        if (o.MobileCode is not null && !DialRx().IsMatch(o.MobileCode)) Bad("mobile", "Pick the country code");
        if (o.Mobile is not null)
        {
            var digits = new string(o.Mobile.Where(char.IsDigit).ToArray());
            if ((o.MobileCode ?? "+91") == "+91" ? !Regex.IsMatch(digits, "^[6-9][0-9]{9}$") : digits.Length is < 6 or > 15) Bad("mobile", "Enter a valid mobile number");
            o.Mobile = digits;
        }
        if (o.GstNo is not null && !GstRx().IsMatch(o.GstNo)) Bad("gstNo", "Enter the 15-character GSTIN, e.g. 08AABCU9603R1ZM");
        if (o.PanNo is not null && !PanRx().IsMatch(o.PanNo)) Bad("panNo", "Enter the 10-character PAN, e.g. AABCU9603R");
        if (o.GstNo is not null && o.PanNo is not null && o.GstNo.Substring(2, 10) != o.PanNo) Bad("panNo", "The PAN does not match the GSTIN");
        if (o.PinCode is not null && (o.CountryCode is null or "IN") && !Regex.IsMatch(o.PinCode, "^[1-9][0-9]{5}$")) Bad("pinCode", "Enter the 6-digit PIN code");

        // list values must exist
        async Task<bool> InList(string type, string? code) => code is null ||
            await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = @type AND Code = @code", new { type, code }) > 0;
        if (!await InList("ORG_CLASS", o.Classification)) Bad("classification", "Choose the classification from the list");
        if (!await InList("ORG_CATEGORY", o.Category)) Bad("category", "Choose the category from the list");
        if (!await InList("STATE", o.StateCode)) Bad("stateCode", "Choose the state from the list");
        if (!await InList("COUNTRY", o.CountryCode)) Bad("countryCode", "Choose the country from the list");

        // contacts
        o.Contacts = new();
        foreach (var x in (b.Contacts ?? new()).Take(21))
        {
            var ct = new OrgContact { Name = Clean(x.Name, 100), Role = Clean(x.Role, 80), Mobile = Clean(x.Mobile, 15), Phone = Clean(x.Phone, 20), Email = Clean(x.Email, 120)?.ToLowerInvariant() };
            if (ct.Name is null && ct.Role is null && ct.Mobile is null && ct.Phone is null && ct.Email is null) continue;
            if (ct.Name is null) Bad("contacts", "Each contact needs a name");
            if (ct.Email is not null && !EmailRx().IsMatch(ct.Email)) Bad("contacts", $"Check the e-mail of {ct.Name ?? "a contact"}");
            if (ct.Mobile is not null && !PhoneRx().IsMatch(ct.Mobile)) Bad("contacts", $"Check the mobile of {ct.Name ?? "a contact"}");
            if (ct.Phone is not null && !PhoneRx().IsMatch(ct.Phone)) Bad("contacts", $"Check the phone of {ct.Name ?? "a contact"}");
            o.Contacts.Add(ct);
        }
        if (o.Contacts.Count > 20) Bad("contacts", "Up to 20 contacts");

        // documents the patient must show
        o.Documents = new();
        var docTypes = (await c.QueryAsync<string>("SELECT Code FROM core.LookupValue WHERE TypeCode = 'ID_TYPE'")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var x in b.Documents ?? new())
        {
            var code = Up(x.DocTypeCode, 20);
            if (code is null) continue;
            if (!docTypes.Contains(code)) { Bad("documents", "Choose the document from the list"); continue; }
            if (o.Documents.Any(d => d.DocTypeCode == code)) { Bad("documents", "A document is listed twice"); continue; }
            o.Documents.Add(new OrgDocument { DocTypeCode = code, Mandatory = x.Mandatory });
        }
        if (o.Documents.Count > 20) Bad("documents", "Up to 20 documents");

        // consultation fees fixed by the organisation
        o.DoctorFees = new();
        foreach (var x in b.DoctorFees ?? new())
        {
            if (x.NewVisitFee is < 0 or > 1000000 || x.FollowUpFee is < 0 or > 1000000) { Bad("doctorFees", "Check the consultation fees"); continue; }
            if (o.DoctorFees.Any(f => f.DoctorId == x.DoctorId)) { Bad("doctorFees", x.DoctorId is null ? "\"All doctors\" is listed twice" : "A doctor is listed twice"); continue; }
            o.DoctorFees.Add(new OrgDoctorFee { DoctorId = x.DoctorId, NewVisitFee = R2(x.NewVisitFee), FollowUpFee = R2(x.FollowUpFee) });
        }
        if (o.DoctorFees.Count > 500) Bad("doctorFees", "Up to 500 doctor fees");
        var docIds = o.DoctorFees.Where(f => f.DoctorId is not null).Select(f => f.DoctorId!.Value).ToArray();
        if (docIds.Length > 0 && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opd.Doctor WHERE DoctorId IN @docIds", new { docIds }) != docIds.Length)
            Bad("doctorFees", "One of the doctors is not in the doctor master");
        // Which "Who pays" button lists it (change 034): a payer type that works through an organisation. Defaults to Corporate / Insurance.
        o.PayerTypeCode ??= o.Type;
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.PayerType WHERE Code = @code AND Kind = 'ORG'", new { code = o.PayerTypeCode }) == 0)
            Bad("payerTypeCode", "Choose a payer type that works through an organisation (Masters > Billing > Payer types)");
        if (o.ConsultFeeFromOrg && o.DoctorFees.Count == 0) Bad("doctorFees", "Add the consultation fees, or untick \"OPD consultation fee from organisation\"");

        if (e.Count > 0) throw new ValidationFailed(e);
        return o;
    }

    public async Task<Organisation> SavePayerAsync(int? id, Organisation b, string by)
    {
        await using var c = await _db.OpenAsync();
        var o = await CheckOrg(c, b);
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Payer WHERE Name = @Name AND (@id IS NULL OR PayerId <> @id)", new { o.Name, id }) > 0)
            throw Invalid("name", $"{o.Name} is already in the list");

        await using var tx = await c.BeginTransactionAsync();
        if (id is null)
        {
            var prefix = o.Type == "CORP" ? "CO" : "IN";
            var last = await c.ExecuteScalarAsync<int?>(@"SELECT MAX(TRY_CAST(SUBSTRING(Code, 3, 10) AS int)) FROM core.Payer WITH (UPDLOCK, HOLDLOCK)
                  WHERE LEFT(Code, 2) = @prefix", new { prefix }, tx);
            o.Code = prefix + ((last ?? 0) + 1).ToString("D4");
            var p = new DynamicParameters(o);
            p.Add("by", by);
            id = await c.ExecuteScalarAsync<int>($@"INSERT core.Payer (PayerType, Code, Name, IsActive, CreatedBy, {string.Join(", ", OrgColumns)})
                OUTPUT INSERTED.PayerId VALUES (@Type, @Code, @Name, @Active, @by, {string.Join(", ", OrgColumns.Select(x => "@" + x))})", p, tx);
            await Audit(c, tx, "Payer", o.Code, "C", null, Snapshot(o), by);
        }
        else
        {
            var old = await LoadOrg(c, tx, id.Value);
            if (old.Type != o.Type && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM pat.PatientPayer WHERE PayerId = @id", new { id }, tx) > 0)
                throw Invalid("type", "Patients are already linked to it, so company / insurer cannot be changed");
            if ((old.PayerTypeCode ?? old.Type) != o.PayerTypeCode && await c.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM pat.PatientPayer WHERE PayerId = @id AND IsActive = 1 AND IsDefault = 1", new { id }, tx) > 0)
                throw Invalid("payerTypeCode", "Patients are registered under it, so it cannot move to another payer type");
            var p = new DynamicParameters(o);
            p.Add("by", by);
            p.Add("id", id);
            await c.ExecuteAsync($@"UPDATE core.Payer SET PayerType = @Type, Name = @Name, IsActive = @Active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by,
                {string.Join(", ", OrgColumns.Select(x => $"{x} = @{x}"))} WHERE PayerId = @id", p, tx);
            o.Code = old.Code;
            await Audit(c, tx, "Payer", old.Code, "U", Snapshot(old), Snapshot(o), by);
        }
        await c.ExecuteAsync("DELETE core.PayerContact WHERE PayerId = @id; DELETE core.PayerDocument WHERE PayerId = @id; DELETE core.PayerDoctorFee WHERE PayerId = @id;", new { id }, tx);
        var n = 0;
        foreach (var x in o.Contacts!)
            await c.ExecuteAsync("INSERT core.PayerContact (PayerId, SortOrder, Name, Role, Mobile, Phone, Email) VALUES (@id, @n, @Name, @Role, @Mobile, @Phone, @Email)",
                new { id, n = ++n, x.Name, x.Role, x.Mobile, x.Phone, x.Email }, tx);
        foreach (var x in o.Documents!)
            await c.ExecuteAsync("INSERT core.PayerDocument (PayerId, DocTypeCode, IsMandatory) VALUES (@id, @DocTypeCode, @Mandatory)", new { id, x.DocTypeCode, x.Mandatory }, tx);
        foreach (var x in o.DoctorFees!)
            await c.ExecuteAsync("INSERT core.PayerDoctorFee (PayerId, DoctorId, NewVisitFee, FollowUpFee) VALUES (@id, @DoctorId, @NewVisitFee, @FollowUpFee)",
                new { id, x.DoctorId, x.NewVisitFee, x.FollowUpFee }, tx);
        await tx.CommitAsync();
        return await LoadOrg(c, null, id.Value);
    }

    /// <summary>What the audit trail keeps: every setting, and the detail lists as short text.</summary>
    private static Dictionary<string, object?> Snapshot(Organisation o)
    {
        var d = new Dictionary<string, object?> { ["type"] = o.Type, ["name"] = o.Name, ["active"] = o.Active };
        foreach (var col in OrgColumns) d[char.ToLowerInvariant(col[0]) + col[1..]] = typeof(Organisation).GetProperty(col)!.GetValue(o);
        d["contacts"] = string.Join("; ", (o.Contacts ?? new()).Select(x => string.Join(" ", new[] { x.Name, x.Role, x.Mobile, x.Email }.Where(s => s is not null))));
        d["documents"] = string.Join(", ", (o.Documents ?? new()).Select(x => x.DocTypeCode + (x.Mandatory ? "" : " (optional)")));
        d["doctorFees"] = string.Join("; ", (o.DoctorFees ?? new()).Select(x => $"{x.DoctorId?.ToString() ?? "all"}: {x.NewVisitFee:0.##}/{x.FollowUpFee:0.##}"));
        return d;
    }

    // ================================================================== Cash, Credit or Free

    private static Task<OrgRules?> OrgRulesAsync(SqlConnection c, IDbTransaction? tx, int payerId) =>
        c.QuerySingleOrDefaultAsync<OrgRules>(@"SELECT PayerId AS Id, Name, IsActive AS Active, BillingType, CreditScope, CashBillOpd, CopayPercent, MouEnd, ConsultFeeFromOrg, LetterRequired
              FROM core.Payer WHERE PayerId = @payerId", new { payerId }, tx);

    /// <summary>The patient's latest active letter from this payer, with the credit already used on it.</summary>
    private static Task<LetterTerms?> LetterTermsAsync(SqlConnection c, IDbTransaction? tx, long patientId, int payerId) =>
        c.QuerySingleOrDefaultAsync<LetterTerms>($@"SELECT TOP 1 l.LetterId AS Id, l.LetterNo, l.ValidTill, l.OrgPercent, l.CoversConsult, l.CoversServices, l.CreditLimit,
                   ISNULL((SELECT SUM(b.CreditAmount) FROM bill.Bill b WHERE b.LetterId = l.LetterId AND b.Status = 'FINAL'), 0) AS CreditUsed
              FROM pat.PatientLetter l {(tx is null ? "" : "WITH (UPDLOCK)")}
             WHERE l.PatientId = @patientId AND l.PayerId = @payerId AND l.Status = 'ACTIVE'
             ORDER BY l.IssueDate DESC, l.LetterId DESC", new { patientId, payerId }, tx);

    /// <summary>
    /// How an OPD bill for this patient is settled:
    /// Self pay → CASH. Company / insurer → the organisation's billing type (CREDIT or FREE), unless it is inactive,
    /// its MOU has ended, it bills OPD as cash, or its credit is for IPD only (then CASH). Government scheme → CREDIT.
    /// Free care given by the hospital (a FREE payer type) → FREE.
    /// </summary>
    private async Task<BillTerms> OpdTermsAsync(SqlConnection c, IDbTransaction? tx, PatientPayerRow p)
    {
        var t = new BillTerms { BillType = "CASH", PayerType = p.PayerType ?? "CASH" };
        switch (p.PayerType)
        {
            case "FREE":
                t.BillType = "FREE"; t.PayerName = p.PayerTypeName ?? "Free care";
                t.Note = p.FreeReason is null ? null : "Reason: " + p.FreeReason;
                return t;
            case "GOV" when p.SchemeCode is not null:
                t.BillType = "CREDIT"; t.SchemeCode = p.SchemeCode; t.PayerName = p.SchemeCode;
                return t;
            case "CORP" or "INS" when p.PayerId is { } pid:
            {
                var r = await OrgRulesAsync(c, tx, pid);
                if (r is null) { t.Note = "The patient's company or insurer no longer exists, so this is a cash bill."; return t; }
                t.PayerId = r.Id; t.PayerName = r.Name; t.Rules = r;
                if (!r.Active) t.Note = $"{r.Name} is inactive, so this is a cash bill.";
                else if (r.MouEnd is { } end && end < Today) t.Note = $"The MOU with {r.Name} ended on {end:dd-MM-yyyy}, so this is a cash bill.";
                else if (r.CashBillOpd) t.Note = $"{r.Name} patients pay for OPD themselves (cash bill for OPD).";
                else if (r.CreditScope == "IPD") t.Note = $"{r.Name} gives credit for IPD only, so OPD is a cash bill.";
                else
                {
                    // The referral letter (change 094): needed when the organisation says so; when there is one, its share and cover apply.
                    var letter = await LetterTermsAsync(c, tx, p.PatientId, pid);
                    if (letter is not null && letter.ValidTill < Today)
                    {
                        if (r.LetterRequired) { t.Note = $"Letter {letter.LetterNo} from {r.Name} ran out on {letter.ValidTill:dd-MM-yyyy}, so this is a cash bill. Enter the new letter in the patient's details."; return t; }
                        letter = null;
                    }
                    if (letter is null && r.LetterRequired) { t.Note = $"{r.Name} gives credit only with a referral letter. Enter the letter in the patient's details, or bill as cash."; return t; }
                    if (letter is { CoversConsult: false, CoversServices: false }) { t.Note = $"Letter {letter.LetterNo} does not cover OPD, so this is a cash bill."; return t; }
                    t.BillType = r.BillingType == "FREE" ? "FREE" : "CREDIT";
                    t.CopayPercent = r.BillingType == "FREE" ? 0 : letter?.OrgPercent is { } op ? 100 - op : r.CopayPercent;
                    t.Letter = letter;
                }
                return t;
            }
            default:
                return t;
        }
    }

    /// <summary>Consultation fees the organisation fixed (key 0 = every doctor), when "OPD consultation fee from organisation" is ticked.</summary>
    private static async Task<Dictionary<int, (decimal New, decimal FollowUp)>?> OrgFeesAsync(SqlConnection c, IDbTransaction? tx, BillTerms t)
    {
        if (t.Rules is not { ConsultFeeFromOrg: true, Active: true }) return null;
        var rows = await c.QueryAsync<(int? DoctorId, decimal NewVisitFee, decimal FollowUpFee)>(
            "SELECT DoctorId, NewVisitFee, FollowUpFee FROM core.PayerDoctorFee WHERE PayerId = @id", new { id = t.Rules.Id }, tx);
        return rows.ToDictionary(r => r.DoctorId ?? 0, r => (r.NewVisitFee, r.FollowUpFee));
    }

    /// <summary>Checks the tariff fits the patient, and splits the net amount between patient, organisation and free.</summary>
    private static void ApplyTerms(Quote q, BillTerms t)
    {
        // A company, insurer or scheme tariff is only for that payer's patients.
        if ((q.PayerId is not null && q.PayerId != t.PayerId) || (q.SchemeCode is not null && q.SchemeCode != t.SchemeCode))
            throw Invalid("tariffId", t.PayerName is null
                ? $"'{q.TariffName}' is a company / insurer / scheme tariff. A self-pay patient is billed at the hospital price or a general tariff."
                : $"'{q.TariffName}' belongs to another payer. Choose {t.PayerName}'s tariff or the hospital price.");
        q.PayerId = t.PayerId;
        q.SchemeCode = t.SchemeCode;
        q.PayerName = t.PayerName;
        q.BillType = t.BillType;
        q.BillTypeNote = t.Note;
        q.CopayPercent = t.CopayPercent;
        switch (t.BillType)
        {
            case "FREE":
                q.FreeAmount = q.NetAmount; q.CreditAmount = 0; q.PatientAmount = 0;
                break;
            case "CREDIT":
            {
                // With a referral letter (change 094) only what it covers is credit, up to the credit left on it.
                var covered = q.NetAmount;
                var notes = new List<string>();
                if (t.Letter is { } L)
                {
                    q.LetterId = L.Id; q.LetterNo = L.LetterNo; q.LetterCreditLeft = L.CreditLeft;
                    static bool IsConsult(QuoteLine l) => l.VisitId is not null || l.ConsultDoctorId is not null;
                    var uncovered = q.Lines.Where(l => IsConsult(l) ? !L.CoversConsult : !L.CoversServices).Sum(l => l.NetAmount);
                    if (uncovered > 0)
                    {
                        covered = Math.Max(0, q.NetAmount - uncovered);
                        notes.Add($"Letter {L.LetterNo} does not cover {(L.CoversConsult ? "these services" : "consultations")}; the patient pays for them.");
                    }
                }
                var org = covered - Math.Round(covered * t.CopayPercent / 100, 0, MidpointRounding.AwayFromZero);
                if (t.Letter?.CreditLeft is { } left && org > left)
                {
                    notes.Add($"Only ₹{left:0.00} of credit is left on letter {t.Letter.LetterNo}; the patient pays the rest.");
                    org = left;
                }
                q.CreditAmount = org; q.PatientAmount = q.NetAmount - org; q.FreeAmount = 0;
                if (notes.Count > 0) q.BillTypeNote = string.Join(" ", new[] { q.BillTypeNote }.Concat(notes).Where(x => x is not null));
                break;
            }
            default:
                q.PatientAmount = q.NetAmount; q.CreditAmount = 0; q.FreeAmount = 0;
                break;
        }
    }
}

/// <summary>How one bill is settled.</summary>
internal sealed class BillTerms
{
    public string BillType { get; set; } = "CASH";      // CASH, CREDIT, FREE
    public string PayerType { get; set; } = "CASH";
    public int? PayerId { get; set; }
    public string? SchemeCode { get; set; }
    public string? PayerName { get; set; }
    public decimal CopayPercent { get; set; }
    public string? Note { get; set; }
    public OrgRules? Rules { get; set; }
    public LetterTerms? Letter { get; set; }
}
