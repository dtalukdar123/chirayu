using System.Data;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Billing;

/// <summary>
/// One "Who pays" button at registration (change 034). Kind says how it works:
///   SELF   the patient pays (cash bill)
///   ORG    an organisation from Companies and insurers pays or gives free care (as that organisation is set up)
///   SCHEME a government scheme pays
///   FREE   the hospital bears the cost (free bill)
/// Kind is null for a type added in Lists and codes that has not been set up yet: it is not shown at registration.
/// </summary>
public sealed class PayerTypeDto
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? ButtonLabel { get; set; }
    public string? Kind { get; set; }
    public string? OrgLabel { get; set; }
    public bool AskPolicy { get; set; }
    public bool AskEmployeeCode { get; set; }
    public bool AskMemberId { get; set; }
    public bool ReasonRequired { get; set; }
    public string? DefaultReason { get; set; }   // FREE: filled in at registration, staff can change it
    public string? Note { get; set; }
    /// <summary>In-patients' medicines: ACCOUNT (on the IP account, against the advance) or CASH (paid at the pharmacy). Change 054.</summary>
    public string? PharmacyMode { get; set; }
    public int Sort { get; set; }
    public bool Active { get; set; } = true;
    public bool System { get; set; }
    public int OrgCount { get; set; }        // active organisations listed under it
    public int PatientCount { get; set; }    // patients whose current payer is this type
}

public sealed partial class BillingService
{
    public static readonly string[] PayerKinds = { "SELF", "ORG", "SCHEME", "FREE" };

    /// <summary>How each kind is stored in pat.PatientPayer.PayerType (ORG takes the organisation's own CORP / INS).</summary>
    public static string SettleOf(string kind, string? orgType) => kind switch
    {
        "SELF" => "CASH",
        "SCHEME" => "GOV",
        "FREE" => "FREE",
        _ => orgType ?? "CORP"
    };

    [GeneratedRegex("^[A-Z][A-Z0-9_]{1,9}$")] private static partial Regex PayerTypeCodeRx();

    private const string PayerTypeSql = @"
        SELECT t.Code, t.Name, t.ButtonLabel, t.Kind, t.OrgLabel, t.AskPolicy, t.AskEmployeeCode, t.AskMemberId, t.ReasonRequired, t.DefaultReason, t.Note, t.PharmacyMode,
               t.SortOrder AS Sort, t.IsActive AS Active, t.IsSystem AS System,
               (SELECT COUNT(*) FROM core.Payer p WHERE p.IsActive = 1 AND ISNULL(p.PayerTypeCode, p.PayerType) = t.Code) AS OrgCount,
               (SELECT COUNT(*) FROM pat.PatientPayer pp WHERE pp.IsDefault = 1 AND pp.IsActive = 1 AND ISNULL(pp.PayerTypeCode, pp.PayerType) = t.Code) AS PatientCount
          FROM core.PayerType t";

    /// <summary>Registration gets the active, set-up types; the master screen gets all of them.</summary>
    /// <param name="mineFor">Only the types this login's roles may choose at registration (change 058).</param>
    public async Task<IEnumerable<PayerTypeDto>> PayerTypesAsync(bool all, string? mineFor = null)
    {
        await using var c = await _db.OpenAsync();
        var list = await c.QueryAsync<PayerTypeDto>(PayerTypeSql + (all ? "" : " WHERE t.IsActive = 1 AND t.Kind IS NOT NULL") + " ORDER BY t.SortOrder, t.Name");
        if (mineFor is null) return list;
        var allowed = await Hmis.Api.Staff.StaffService.AllowedPayerTypesAsync(c, mineFor);
        return allowed is null ? list : list.Where(t => allowed.Contains(t.Code)).ToList();
    }

    public async Task<PayerTypeDto> SavePayerTypeAsync(string? code, PayerTypeDto b, string by)
    {
        var e = new Dictionary<string, string[]>();
        void Bad(string f, string m) { if (!e.ContainsKey(f)) e[f] = new[] { m }; }

        var t = new PayerTypeDto
        {
            Code = (code ?? b.Code ?? "").Trim().ToUpperInvariant(),
            Name = Clean(b.Name, 60) ?? "",
            ButtonLabel = Clean(b.ButtonLabel, 20),
            Kind = Clean(b.Kind, 10)?.ToUpperInvariant(),
            OrgLabel = Clean(b.OrgLabel, 40),
            Note = Clean(b.Note, 200),
            DefaultReason = Clean(b.DefaultReason, 200),
            PharmacyMode = Clean(b.PharmacyMode, 10)?.ToUpperInvariant(),
            Sort = b.Sort,
            Active = b.Active
        };
        if (!PayerTypeCodeRx().IsMatch(t.Code)) Bad("code", "Use 2 to 10 capital letters, digits or _, starting with a letter");
        if (t.Name.Length < 2) Bad("name", "Enter the name");
        if (t.Kind is null || !PayerKinds.Contains(t.Kind)) Bad("kind", "Choose how this type works");
        if (t.PharmacyMode is not (null or "ACCOUNT" or "CASH")) Bad("pharmacyMode", "Choose how in-patients pay for medicines");
        // Only the options that make sense for the kind are kept.
        t.AskPolicy = t.Kind == "ORG" && b.AskPolicy;
        t.AskEmployeeCode = t.Kind == "ORG" && b.AskEmployeeCode;
        t.AskMemberId = t.Kind == "SCHEME" && b.AskMemberId;
        t.ReasonRequired = t.Kind == "FREE" && b.ReasonRequired;
        if (t.Kind != "ORG") t.OrgLabel = null;
        if (t.Kind != "FREE") t.DefaultReason = null;

        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var old = code is null ? null
            : await c.QuerySingleOrDefaultAsync<PayerTypeDto>(PayerTypeSql + " WITH (UPDLOCK) WHERE t.Code = @code", new { code = t.Code }, tx)
              ?? throw new NotFound("Payer type not found");
        if (code is null && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.PayerType WHERE Code = @Code", new { t.Code }, tx) > 0)
            Bad("code", $"Code {t.Code} is already used");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.PayerType WHERE Name = @Name AND Code <> @Code", new { t.Name, t.Code }, tx) > 0)
            Bad("name", $"{t.Name} is already in the list");
        if (old is not null)
        {
            if (old.System && old.Kind != t.Kind) Bad("kind", "This is a built-in type: its way of working cannot change");
            else if (old.Kind is not null && old.Kind != t.Kind && old.PatientCount > 0)
                Bad("kind", $"{old.PatientCount} patients are registered under it, so its way of working cannot change. Add a new type instead.");
            if (old.Kind == "ORG" && t.Kind != "ORG" && old.OrgCount > 0)
                Bad("kind", $"{old.OrgCount} organisations are listed under it. Move them first (Companies and insurers).");
            if (t.Code == "CASH" && !t.Active) Bad("active", "Self pay is always available");
        }
        if (e.Count > 0) throw new ValidationFailed(e);
        // not sent (an older screen): keep what it was; a new type starts as the migration set the old ones
        t.PharmacyMode ??= old?.PharmacyMode ?? (t.Kind == "FREE" ? "CASH" : "ACCOUNT");

        var args = new { t.Code, t.Name, t.ButtonLabel, t.Kind, t.OrgLabel, t.AskPolicy, t.AskEmployeeCode, t.AskMemberId, t.ReasonRequired, t.DefaultReason, t.Note, t.PharmacyMode, t.Sort, t.Active, by };
        if (old is null)
            await c.ExecuteAsync(@"INSERT core.PayerType (Code, Name, ButtonLabel, Kind, OrgLabel, AskPolicy, AskEmployeeCode, AskMemberId, ReasonRequired, DefaultReason, Note, PharmacyMode, SortOrder, IsActive, CreatedBy)
                VALUES (@Code, @Name, @ButtonLabel, @Kind, @OrgLabel, @AskPolicy, @AskEmployeeCode, @AskMemberId, @ReasonRequired, @DefaultReason, @Note, @PharmacyMode, @Sort, @Active, @by)", args, tx);
        else
            await c.ExecuteAsync(@"UPDATE core.PayerType SET Name = @Name, ButtonLabel = @ButtonLabel, Kind = @Kind, OrgLabel = @OrgLabel, AskPolicy = @AskPolicy,
                    AskEmployeeCode = @AskEmployeeCode, AskMemberId = @AskMemberId, ReasonRequired = @ReasonRequired, DefaultReason = @DefaultReason, Note = @Note, PharmacyMode = @PharmacyMode, SortOrder = @Sort,
                    IsActive = @Active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                WHERE Code = @Code", args, tx);

        // Keep Lists and codes (PAYER_TYPE) in step: reports and pick lists show these names.
        var n = await c.ExecuteAsync(@"UPDATE core.LookupValue SET Name = @Name, SortOrder = @Sort, IsActive = @Active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
            WHERE TypeCode = 'PAYER_TYPE' AND Code = @Code", args, tx);
        if (n == 0)
            await c.ExecuteAsync(@"INSERT core.LookupValue (TypeCode, Code, Name, SortOrder, IsActive, CreatedBy) VALUES ('PAYER_TYPE', @Code, @Name, @Sort, @Active, @by)", args, tx);

        await Audit(c, tx, "PayerType", t.Code, old is null ? "C" : "U",
            old is null ? null : Snap(old), Snap(t), by);
        await tx.CommitAsync();
        return (await c.QuerySingleAsync<PayerTypeDto>(PayerTypeSql + " WHERE t.Code = @Code", new { t.Code }));
    }

    private static object Snap(PayerTypeDto t) => new
    {
        t.Name, t.ButtonLabel, t.Kind, t.OrgLabel, t.AskPolicy, t.AskEmployeeCode, t.AskMemberId, t.ReasonRequired, t.DefaultReason, t.Note, t.PharmacyMode, t.Sort, t.Active
    };

    /// <summary>A type as registration needs it (null when the code is unknown). Used by PatientService.</summary>
    public static Task<PayerTypeDto?> PayerTypeAsync(SqlConnection c, IDbTransaction? tx, string code) =>
        c.QuerySingleOrDefaultAsync<PayerTypeDto>(@"SELECT Code, Name, ButtonLabel, Kind, OrgLabel, AskPolicy, AskEmployeeCode, AskMemberId, ReasonRequired, DefaultReason, Note,
               SortOrder AS Sort, IsActive AS Active, IsSystem AS System FROM core.PayerType WHERE Code = @code", new { code }, tx);
}
