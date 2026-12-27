using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace Hmis.Api.Auth;

/// <summary>Permission codes, matching sec.Permission. Add new ones here and in the seed.</summary>
public static class Permissions
{
    public const string PatientView = "patient.view";
    public const string PatientRegister = "patient.register";
    public const string PatientEdit = "patient.edit";
    public const string MastersLookups = "masters.lookups";
    public const string MastersFacilities = "masters.facilities";
    public const string AdminUsers = "admin.users";
    public const string OpdBook = "opd.book";
    public const string OpdQueue = "opd.queue";
    public const string OpdMasters = "opd.masters";
    public const string MastersEmployees = "masters.employees";
    public const string BillCreate = "bill.create";
    public const string BillCancel = "bill.cancel";
    public const string BillDiscountApprove = "bill.discount.approve";
    public const string MastersBilling = "masters.billing";
    public const string FxFormsDesign = "fx.forms.design";
    public const string FxMenuDesign = "fx.menu.design";
    public const string FxReportsDesign = "fx.reports.design";
    public const string FxReportsSql = "fx.reports.sql";
    public const string FxPrintsDesign = "fx.prints.design";
    public const string FxLayoutsDesign = "fx.layouts.design";
    public const string FxDashboardsDesign = "fx.dashboards.design";
    public const string FxMessagesManage = "fx.messages.manage";
    public const string FxDataListsDesign = "fx.datalists.design";
    public const string EmrView = "emr.view";
    public const string EmrWrite = "emr.write";
    public const string EmrAllDoctors = "emr.alldoctors";
    public const string EmrMasters = "emr.masters";
    public const string LabCollect = "lab.collect";
    public const string LabResult = "lab.result";
    public const string LabVerify = "lab.verify";
    public const string LabMasters = "lab.masters";
    public const string ScmMasters = "scm.masters";
    public const string ScmStockView = "scm.stock.view";
    public const string ScmOpening = "scm.opening";
    public const string ScmIndent = "scm.indent";   // change 096
    public const string ScmIssue = "scm.issue";
    public const string ScmCount = "scm.count";
    public const string ScmAdjust = "scm.adjust";
    public const string ScmPr = "scm.pr";   // change 097
    public const string ScmPo = "scm.po";
    public const string ScmPoApprove = "scm.po.approve";
    public const string ScmGrn = "scm.grn";
    public const string IpdMasters = "ipd.masters";
    public const string IpdAdmit = "ipd.admit";
    public const string IpdPreAuth = "ipd.preauth";   // change 093
    public const string AssetsView = "assets.view";
    public const string AssetsManage = "assets.manage";
    public const string MntWork = "mnt.work";
    public const string MntManage = "mnt.manage";
    public const string ErDesk = "er.desk";
    public const string ErClinical = "er.clinical";
    public const string ErManage = "er.manage";
    public const string NurChart = "nur.chart";
    public const string NurView = "nur.view";
    public const string NurManage = "nur.manage";
    public const string AbdmManage = "abdm.manage";
    public const string IpBill = "ipbill.manage";
    public const string PhmIpIssue = "phm.ipissue";
    public const string PhmSale = "phm.sale";   // change 095
    // Look-only permissions (change 057): reading lists and records of an area, no saving.
    public const string OpdView = "opd.view";
    public const string BillView = "bill.view";
    public const string IpBillView = "ipbill.view";
    public const string IpdView = "ipd.view";
    public const string LabView = "lab.view";
    public const string ErView = "er.view";
    public const string MntView = "mnt.view";
    public const string MastersView = "masters.view";
    // Radiology (change 067)
    public const string RadView = "rad.view";
    public const string RadWork = "rad.work";
    public const string RadReport = "rad.report";
    public const string RadMasters = "rad.masters";
    // Blood centre (change 068)
    public const string BbView = "bb.view";
    public const string BbDonor = "bb.donor";
    public const string BbMo = "bb.mo";
    public const string BbLab = "bb.lab";
    public const string BbIssue = "bb.issue";
    public const string BbMasters = "bb.masters";
    /// <summary>Change 099: census and revenue dashboards.</summary>
    public const string RptCensus = "rpt.census";
    public const string RptRevenue = "rpt.revenue";

    public static readonly string[] All =
        { PatientView, PatientRegister, PatientEdit, MastersLookups, MastersFacilities, AdminUsers, OpdBook, OpdQueue, OpdMasters, MastersEmployees,
          BillCreate, BillCancel, BillDiscountApprove, MastersBilling, FxFormsDesign, FxMenuDesign, FxReportsDesign, FxReportsSql, FxDataListsDesign, FxPrintsDesign, FxDashboardsDesign, FxMessagesManage,
          EmrView, EmrWrite, EmrMasters, LabCollect, LabResult, LabVerify, LabMasters, ScmMasters, ScmStockView, ScmOpening, ScmIndent, ScmIssue, ScmCount, ScmAdjust, ScmPr, ScmPo, ScmPoApprove, ScmGrn, IpdMasters, IpdAdmit, IpdPreAuth,
          AssetsView, AssetsManage, MntWork, MntManage, ErDesk, ErClinical, ErManage, NurChart, NurView, NurManage, AbdmManage, IpBill, PhmIpIssue, PhmSale,
          OpdView, BillView, IpBillView, IpdView, LabView, ErView, MntView, MastersView, RadView, RadWork, RadReport, RadMasters, BbView, BbDonor, BbMo, BbLab, BbIssue, BbMasters, EmrAllDoctors, FxLayoutsDesign, RptCensus, RptRevenue };

    /// <summary>Policy: any radiology permission.</summary>
    public const string RadAny = "rad.any";

    /// <summary>Policy: any blood centre permission.</summary>
    public const string BbAny = "bb.any";

    /// <summary>Policy (not a stored permission): any of the OPD permissions. Used for OPD screens that only read.</summary>
    public const string OpdAny = "opd.any";

    /// <summary>Policy: may create or verify an ABHA with ABDM (patient.register or patient.edit).</summary>
    public const string AbhaUse = "abha.use";

    /// <summary>Policy: may look up employees (employee master, users screen, doctors master).</summary>
    public const string EmployeesRead = "employees.read";

    /// <summary>Policy: any billing permission (looking up services, tariffs and bills).</summary>
    public const string BillingAny = "billing.any";

    /// <summary>Policy: may see patient documents (patient.view, or a clinical permission).</summary>
    public const string PatientsRead = "patients.read";

    /// <summary>Policy: may attach patient documents (front desk, or a doctor writing the note).</summary>
    public const string DocumentsUpload = "documents.upload";

    /// <summary>Policy: may see the doctor list (OPD, billing and clinical users).</summary>
    public const string DoctorsRead = "doctors.read";

    /// <summary>Policy: any laboratory permission.</summary>
    public const string LabAny = "lab.any";

    /// <summary>Policy: any in-patient (IPD) permission; reads wards, beds and bed types.</summary>
    public const string IpdAny = "ipd.any";

    /// <summary>Policy: sees or cancels admission advice (admission desk ipd.admit, or a doctor with emr.write).</summary>
    public const string AdmissionAdvise = "admission.advise";

    /// <summary>Policy: any stores and purchase (SCM) permission.</summary>
    public const string ScmAny = "scm.any";

    /// <summary>Policy: reads clinical notes (emr.view or emr.write).</summary>
    public const string EmrAny = "emr.any";

    /// <summary>Policy: designs forms or menus in Studio.</summary>
    public const string FxDesignAny = "fx.design.any";

    /// <summary>Policy: reads the asset register (assets.view or assets.manage, or a maintenance permission).</summary>
    public const string AssetsRead = "assets.read";

    /// <summary>Policy: any emergency permission (the board and the patient's emergency record).</summary>
    public const string ErAny = "er.any";

    /// <summary>Policy: reads the nursing chart and station board (any nursing permission, or a clinical one: emr.*, er.clinical).</summary>
    public const string NurAny = "nur.any";

    /// <summary>Policy: sees an in-patient's account and discharges after the final bill (IP billing, or the admission desk).</summary>
    public const string IpAccountAny = "ipaccount.any";

    /// <summary>Policy: reads masters (organisation, units, lists and codes): any masters permission, masters.view or admin.users.</summary>
    public const string MastersRead = "masters.read";

    /// <summary>Policy: reads admission advice (admission desk, a doctor, or ipd.view).</summary>
    public const string AdviceRead = "admission.advice.read";

    /// <summary>Policy: lab work (any lab permission except the look-only lab.view).</summary>
    public const string LabWork = "lab.work";

    /// <summary>Policy: emergency work (any emergency permission except the look-only er.view).</summary>
    public const string ErWork = "er.work";

    /// <summary>Policy: reads in-patient accounts and bills (IP account permissions, or ipbill.view).</summary>
    public const string IpAccountRead = "ipaccount.read";
}

/// <summary>PBKDF2-SHA256 password hashing with a per-user salt.</summary>
public sealed class PasswordHasher
{
    public const int Iterations = 210_000;

    public (byte[] Hash, byte[] Salt, int Iterations) Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return (hash, salt, Iterations);
    }

    public bool Verify(string password, byte[] hash, byte[] salt, int iterations)
    {
        var test = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, hash.Length);
        return CryptographicOperations.FixedTimeEquals(test, hash);
    }

    /// <summary>Minimum rules for staff passwords.</summary>
    public static string? Weakness(string password, string username)
    {
        if (password.Length < 10) return "Use at least 10 characters";
        if (!password.Any(char.IsLetter) || !password.Any(char.IsDigit)) return "Use both letters and numbers";
        if (password.Contains(username, StringComparison.OrdinalIgnoreCase)) return "Do not include your user name";
        return null;
    }
}

/// <summary>Keyed hash for identity numbers (Aadhaar, PAN, ...), so duplicates can be found without storing Aadhaar.</summary>
public sealed class IdHasher
{
    private readonly byte[] _key;
    public IdHasher(IConfiguration cfg) => _key = Encoding.UTF8.GetBytes(cfg["Security:IdHashKey"]!);

    public byte[] Hash(string idType, string number)
    {
        var normalised = idType.ToUpperInvariant() + ":" + new string(number.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        return HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(normalised));
    }
}

/// <summary>Issues signed JWTs carrying the user's roles and permissions.</summary>
public sealed class TokenService
{
    private readonly IConfiguration _cfg;
    public TokenService(IConfiguration cfg) => _cfg = cfg;

    public string Issue(string username, string displayName, int facilityId, IEnumerable<string> roles, IEnumerable<string> perms, bool mustChangePassword)
    {
        var claims = new List<Claim>
        {
            new("sub", username),
            new("name", displayName),
            new("fac", facilityId.ToString()),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
        };
        claims.AddRange(roles.Select(r => new Claim("role", r)));
        // A user who must change their password gets no permissions until they do.
        if (!mustChangePassword) claims.AddRange(perms.Select(p => new Claim("perm", p)));
        else claims.Add(new Claim("pwchange", "1"));

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_cfg["Jwt:Key"]!));
        var token = new JwtSecurityToken(
            issuer: _cfg["Jwt:Issuer"],
            audience: _cfg["Jwt:Audience"],
            claims: claims,
            notBefore: DateTime.UtcNow,
            expires: DateTime.UtcNow.AddMinutes(_cfg.GetValue("Jwt:ExpiryMinutes", 600)),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}

public static class ClaimsExtensions
{
    public static string Username(this ClaimsPrincipal u) => u.FindFirstValue("sub") ?? "unknown";
    public static int FacilityId(this ClaimsPrincipal u) => int.TryParse(u.FindFirstValue("fac"), out var f) ? f : 0;
}
