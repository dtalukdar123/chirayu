using System.Data;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Hr;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Framework;

public sealed record SeriesInput(string? Prefix, string? PeriodPart, string? Separator, int? Digits, string? ResetEvery, int? NextNumber);

/// <summary>
/// Number series (change 117): how each document number is made, per unit, set in Masters and Access › Number series.
///   number = prefix + period (none, financial year 26-27, year 2027, month 2701, date 270101) + separator + running number
///   the running number starts again at 1 every day, month, year, financial year, or never.
/// A series not yet set up keeps the format the HMIS always used (OPB/26-27/000001 and so on).
/// </summary>
public sealed partial class NumberSeries
{
    public sealed record Def(string Key, string Module, string Name, string Prefix, string Period, string Sep, int Digits, string Reset, string? Legacy);

    /// <summary>Every series, with the format it had before it could be set up. Legacy: where its count was kept until change 117.</summary>
    public static readonly Def[] Catalog =
    {
        new("UHID", "Patients", "UHID (patient registration)", "", "NONE", "", 9, "NEVER", "UHID"),
        new("VISIT", "Patients", "OPD visit number", "OP", "DATE", "", 5, "DAY", "VISIT"),
        new("ERVISIT", "Patients", "Emergency visit number", "EV", "DATE", "", 5, "DAY", null),
        new("DCVISIT", "Patients", "Day care visit number", "DC", "DATE", "", 5, "DAY", null),
        new("BILL", "OPD billing", "OPD bill", "OPB/", "FY", "/", 6, "FY", "BILL"),
        new("RECEIPT", "OPD billing", "Receipt (all counters)", "RCT/", "FY", "/", 6, "FY", "RECEIPT"),
        new("ADVANCE", "OPD billing", "OPD advance", "ADV/", "FY", "/", 6, "FY", "ADVANCE"),
        new("OPREFUND", "OPD billing", "OPD refund", "RFN/", "FY", "/", 6, "FY", "OPREFUND"),
        new("ESTIMATE", "OPD billing", "Estimate", "EST/", "FY", "/", 6, "FY", "ESTIMATE"),
        new("CHECKUP", "OPD billing", "Health check-up booking", "HC/", "FY", "/", 6, "FY", "CHECKUP"),
        new("HOMEVISIT", "OPD billing", "Home visit", "HV/", "FY", "/", 6, "FY", "HOMEVISIT"),
        new("PLAN", "OPD billing", "Health plan enrolment", "HP/", "FY", "/", 6, "FY", "PLAN"),
        new("PLANFEE", "OPD billing", "Health plan fee receipt", "HPF/", "FY", "/", 6, "FY", "PLANFEE"),
        new("IPNO", "Inpatient", "IP (admission) number", "IP", "NONE", "", 6, "NEVER", "IPNO"),
        new("IPBILL", "Inpatient", "IP bill", "IPB/", "FY", "/", 6, "FY", "IPBILL"),
        new("DEPOSIT", "Inpatient", "Deposit receipt", "DEP/", "FY", "/", 6, "FY", "DEPOSIT"),
        new("REFUND", "Inpatient", "IP refund", "REF/", "FY", "/", 6, "FY", "REFUND"),
        new("BEDBOOK", "Inpatient", "Bed booking", "BKG/", "FY", "/", 6, "FY", "BEDBOOK"),
        new("PREAUTH", "Inpatient", "Insurance pre-authorisation", "PA/", "FY", "/", 6, "FY", "PREAUTH"),
        new("PHBILL", "Pharmacy", "Pharmacy bill", "PHB/", "FY", "/", 6, "FY", "PHBILL"),
        new("PHSRETURN", "Pharmacy", "Pharmacy sale return", "PSR/", "FY", "/", 6, "FY", "PHSRETURN"),
        new("PHIND", "Pharmacy", "Ward indent to pharmacy", "IND/", "FY", "/", 6, "FY", "PHIND"),
        new("PHRETURN", "Pharmacy", "Ward return to pharmacy", "RTN/", "FY", "/", 6, "FY", "PHRETURN"),
        new("SPR", "Stores and purchase", "Purchase request", "PRQ/", "FY", "/", 6, "FY", "SPR"),
        new("SPO", "Stores and purchase", "Purchase order", "PO/", "FY", "/", 6, "FY", "SPO"),
        new("SGRN", "Stores and purchase", "Goods receipt (GRN)", "GRN/", "FY", "/", 6, "FY", "SGRN"),
        new("SPRT", "Stores and purchase", "Purchase return", "PRT/", "FY", "/", 6, "FY", "SPRT"),
        new("SINDENT", "Stores and purchase", "Store indent", "SIN/", "FY", "/", 6, "FY", "SINDENT"),
        new("SISSUE", "Stores and purchase", "Store issue", "ISS/", "FY", "/", 6, "FY", "SISSUE"),
        new("SRETURN", "Stores and purchase", "Return to store", "SRT/", "FY", "/", 6, "FY", "SRETURN"),
        new("SCOUNT", "Stores and purchase", "Stock count (physical verification)", "PSV/", "FY", "/", 6, "FY", "SCOUNT"),
        new("OPSTOCK", "Stores and purchase", "Opening stock entry", "OS/", "FY", "/", 6, "FY", "OPSTOCK"),
        new("ER", "Clinical", "Emergency (ER) number", "ER/", "FY", "/", 6, "FY", "ER"),
        new("MLC", "Clinical", "Medico-legal case (MLC)", "MLC/", "FY", "/", 6, "FY", "MLC"),
        new("MEDCERT", "Clinical", "Medical certificate", "MC/", "FY", "/", 6, "FY", "MEDCERT"),
        new("OTSRG", "Clinical", "Surgery", "SRG/", "FY", "/", 6, "FY", "OTSRG"),
        new("OTPAC", "Clinical", "Pre-anaesthesia check-up (PAC)", "PAC/", "FY", "/", 6, "FY", "OTPAC"),
        new("CRMLEAD", "CRM", "Lead", "LD/", "FY", "/", 6, "FY", "CRMLEAD"),
        new("CRMCMP", "CRM", "Campaign", "CMP/", "FY", "/", 4, "FY", "CRMCMP"),
        new("CRMPAY", "CRM", "Referral payout", "PO/", "FY", "/", 4, "FY", "CRMPAY"),
        new("CRMFB", "CRM", "Feedback", "FB/", "FY", "/", 6, "FY", "CRMFB"),
        new("CRMGRV", "CRM", "Grievance", "GRV/", "FY", "/", 4, "FY", "CRMGRV"),
        new("ASSET", "Assets", "Asset", "AST/", "FY", "/", 6, "FY", "ASSET"),
        new("TICKET", "Assets", "Complaint ticket", "CMP/", "FY", "/", 6, "FY", "TICKET"),
    };
    private static readonly Dictionary<string, Def> ByKey = Catalog.ToDictionary(d => d.Key, StringComparer.OrdinalIgnoreCase);

    public static readonly Dictionary<string, string> Periods = new()
    {
        ["NONE"] = "None", ["FY"] = "Financial year (26-27)", ["YEAR"] = "Year (2027)", ["MONTH"] = "Year and month (2701)", ["DATE"] = "Date (270101)"
    };
    public static readonly Dictionary<string, string> Resets = new()
    {
        ["NEVER"] = "Never (keeps counting)", ["FY"] = "Every financial year (1 April)", ["YEAR"] = "Every calendar year (1 January)", ["MONTH"] = "Every month", ["DAY"] = "Every day"
    };
    private static readonly string[] Seps = { "", "/", "-", ".", ":" };
    /// <summary>The period each reset needs in the number, so numbers never repeat.</summary>
    private static readonly Dictionary<string, string[]> NeedsPeriod = new()
    {
        ["NEVER"] = new[] { "NONE", "FY", "YEAR", "MONTH", "DATE" }, ["FY"] = new[] { "FY" }, ["YEAR"] = new[] { "YEAR", "MONTH", "DATE" },
        ["MONTH"] = new[] { "MONTH", "DATE" }, ["DAY"] = new[] { "DATE" }
    };

    /// <summary>Hours and minutes ahead of UTC (Hospital:UtcOffsetMinutes), set at start-up.</summary>
    public static int UtcOffsetMinutes { get; set; } = 330;
    private static DateTime NowLocal => DateTime.UtcNow.AddMinutes(UtcOffsetMinutes);
    private static string Fy(DateTime d) { var s = d.Month >= 4 ? d.Year : d.Year - 1; return $"{s % 100:D2}-{(s + 1) % 100:D2}"; }
    private static string PeriodText(string part, DateTime d) => part switch
    {
        "FY" => Fy(d), "YEAR" => d.ToString("yyyy"), "MONTH" => d.ToString("yyMM"), "DATE" => d.ToString("yyMMdd"), _ => ""
    };
    private static string PeriodKey(string reset, DateTime d) => reset switch
    {
        "FY" => Fy(d), "YEAR" => d.ToString("yyyy"), "MONTH" => d.ToString("yyyy-MM"), "DAY" => d.ToString("yyyy-MM-dd"), _ => "-"
    };

    private sealed class Cfg { public string Prefix { get; set; } = ""; public string PeriodPart { get; set; } = ""; public string Separator { get; set; } = ""; public int Digits { get; set; } public string ResetEvery { get; set; } = ""; }

    private static async Task<Cfg> ConfigAsync(SqlConnection c, IDbTransaction? tx, int f, Def d)
    {
        var x = await c.QuerySingleOrDefaultAsync<Cfg>("SELECT Prefix, PeriodPart, Separator, Digits, ResetEvery FROM fx.NumberSeries WHERE FacilityId = @f AND DocKey = @k",
            new { f, k = d.Key }, tx) ?? new Cfg { Prefix = d.Prefix, PeriodPart = d.Period, Separator = d.Sep, Digits = d.Digits, ResetEvery = d.Reset };
        if (d.Key == "UHID") x.Prefix = await c.ExecuteScalarAsync<string?>("SELECT UhidPrefix FROM core.Facility WHERE FacilityId = @f", new { f }, tx) ?? "";
        return x;
    }

    private static string Render(Cfg x, DateTime d, long n)
    {
        var p = PeriodText(x.PeriodPart, d);
        return x.Prefix + p + (p.Length > 0 ? x.Separator : "") + n.ToString("D" + x.Digits);
    }

    /// <summary>The count kept before change 117, so a series carries on from it (only while its reset is still the old one).</summary>
    private static async Task<int> LegacyAsync(SqlConnection c, IDbTransaction? tx, int f, Def d, Cfg x, DateTime now)
    {
        if (d.Legacy is null || x.ResetEvery != d.Reset) return 0;
        return d.Key switch
        {
            "UHID" => await c.ExecuteScalarAsync<int?>("SELECT LastNumber FROM pat.UhidCounter WHERE FacilityId = @f", new { f }, tx) ?? 0,
            "VISIT" => await c.ExecuteScalarAsync<int?>("SELECT LastNumber FROM opd.DailyCounter WHERE FacilityId = @f AND CounterDate = @d AND Kind = 'VISIT' AND ScopeId = 0",
                new { f, d = now.Date }, tx) ?? 0,
            _ => await c.ExecuteScalarAsync<int?>("SELECT LastNumber FROM bill.Counter WHERE FacilityId = @f AND Kind = @k AND Period = @p",
                new { f, k = d.Legacy, p = d.Key == "IPNO" ? "ALL" : Fy(now) }, tx) ?? 0,
        };
    }

    /// <summary>The next number of a series, inside the caller's transaction.</summary>
    public static async Task<string> NextAsync(SqlConnection c, IDbTransaction? tx, int facilityId, string key)
    {
        var d = ByKey.TryGetValue(key, out var def) ? def : throw new InvalidOperationException($"Unknown number series {key}");
        var now = NowLocal;
        var x = await ConfigAsync(c, tx, facilityId, d);
        var pk = PeriodKey(x.ResetEvery, now);
        var n = await c.ExecuteScalarAsync<int?>(@"UPDATE fx.SeriesCounter WITH (UPDLOCK, HOLDLOCK) SET LastNumber = LastNumber + 1
              OUTPUT INSERTED.LastNumber WHERE FacilityId = @f AND DocKey = @k AND PeriodKey = @pk", new { f = facilityId, k = d.Key, pk }, tx);
        if (n is null)
        {
            var seed = await LegacyAsync(c, tx, facilityId, d, x, now);
            n = seed + 1;
            await c.ExecuteAsync("INSERT fx.SeriesCounter (FacilityId, DocKey, PeriodKey, LastNumber) VALUES (@f, @k, @pk, @n)", new { f = facilityId, k = d.Key, pk, n }, tx);
        }
        if (d.Key == "UHID" && x.Prefix.Length == 0) throw new InvalidOperationException("The unit has no UHID prefix");
        return Render(x, now, n.Value);
    }

    /* ================================================================ set-up screen */
    private readonly Db _db;
    public NumberSeries(Db db) => _db = db;

    private static async Task<int> LastIssuedAsync(SqlConnection c, IDbTransaction? tx, int f, Def d, Cfg x, DateTime now) =>
        await c.ExecuteScalarAsync<int?>("SELECT LastNumber FROM fx.SeriesCounter WHERE FacilityId = @f AND DocKey = @k AND PeriodKey = @pk",
            new { f, k = d.Key, pk = PeriodKey(x.ResetEvery, now) }, tx) ?? await LegacyAsync(c, tx, f, d, x, now);

    public async Task<object> ListAsync(HrCaller who)
    {
        await using var c = await _db.OpenAsync();
        var now = NowLocal;
        var set = (await c.QueryAsync<(string K, DateTime At, string By)>("SELECT DocKey, UpdatedAt, UpdatedBy FROM fx.NumberSeries WHERE FacilityId = @f", new { f = who.FacilityId }))
            .ToDictionary(r => r.K, r => r);
        var rows = new List<object>();
        foreach (var d in Catalog)
        {
            var x = await ConfigAsync(c, null, who.FacilityId, d);
            var last = await LastIssuedAsync(c, null, who.FacilityId, d, x, now);
            rows.Add(new
            {
                key = d.Key, module = d.Module, name = d.Name, prefix = x.Prefix, periodPart = x.PeriodPart, separator = x.Separator, digits = x.Digits, resetEvery = x.ResetEvery,
                lastIssued = last, next = Render(x, now, last + 1), custom = set.ContainsKey(d.Key), updatedAt = set.TryGetValue(d.Key, out var s) ? s.At : (DateTime?)null,
                updatedBy = set.TryGetValue(d.Key, out var s2) ? s2.By : null,
                defaults = new { prefix = d.Key == "UHID" ? null : d.Prefix, periodPart = d.Period, separator = d.Sep, digits = d.Digits, resetEvery = d.Reset }
            });
        }
        var patients = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM pat.Patient WHERE FacilityId = @f", new { f = who.FacilityId });
        return new { rows, periods = Periods.Select(p => new { code = p.Key, name = p.Value }), resets = Resets.Select(p => new { code = p.Key, name = p.Value }),
                     rules = NeedsPeriod, uhidLocked = patients > 0, patients, today = now.ToString("yyyy-MM-dd"), canEdit = who.Can("masters.facilities") };
    }

    [GeneratedRegex(@"^[A-Za-z0-9/\-:_.]*$")] private static partial Regex PrefixChars();

    public async Task<object> SaveAsync(HrCaller who, string key, SeriesInput b)
    {
        var d = ByKey.TryGetValue(key ?? "", out var def) ? def : throw new NotFound("No such number series");
        var e = new Dictionary<string, string[]>();
        var prefix = (b.Prefix ?? "").Trim();
        var uhid = d.Key == "UHID";
        if (uhid) prefix = prefix.ToUpperInvariant();
        if (prefix.Length > (uhid ? 10 : 12)) e["prefix"] = new[] { $"The prefix can be at most {(uhid ? 10 : 12)} characters" };
        else if (!PrefixChars().IsMatch(prefix)) e["prefix"] = new[] { "Use letters, digits and / - : _ . only" };
        else if (uhid && prefix.Length < 2) e["prefix"] = new[] { "The UHID prefix needs at least 2 characters" };
        var period = (b.PeriodPart ?? "").Trim().ToUpperInvariant();
        var reset = (b.ResetEvery ?? "").Trim().ToUpperInvariant();
        if (!Periods.ContainsKey(period)) e["periodPart"] = new[] { "Choose the period part" };
        if (!Resets.ContainsKey(reset)) e["resetEvery"] = new[] { "Choose how often the number starts again" };
        if (uhid && period != "NONE") e["periodPart"] = new[] { "A UHID stays with the patient for life: it has no period" };
        if (uhid && reset != "NEVER") e["resetEvery"] = new[] { "UHIDs never start again" };
        if (Resets.ContainsKey(reset) && Periods.ContainsKey(period) && !NeedsPeriod[reset].Contains(period))
            e["periodPart"] = new[] { $"Starting again {Resets[reset].ToLowerInvariant()} needs {string.Join(" or ", NeedsPeriod[reset].Select(p => Periods[p].Split(" (")[0].ToLowerInvariant()))} in the number, or numbers would repeat" };
        var sep = b.Separator ?? "";
        if (!Seps.Contains(sep)) e["separator"] = new[] { "Choose a separator" };
        var digits = b.Digits ?? 0;
        if (digits < (uhid ? 6 : 3) || digits > 10) e["digits"] = new[] { $"Digits: {(uhid ? 6 : 3)} to 10" };
        if (b.NextNumber is { } nx && (nx < 1 || nx > 999_999_999)) e["nextNumber"] = new[] { "Next number: 1 to 999999999" };
        if (e.Count > 0) throw new ValidationFailed(e);

        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable);
        var now = NowLocal;
        var old = await ConfigAsync(c, tx, who.FacilityId, d);
        var neu = new Cfg { Prefix = prefix, PeriodPart = period, Separator = period == "NONE" ? "" : sep, Digits = digits, ResetEvery = reset };
        if (uhid && !string.Equals(old.Prefix, prefix, StringComparison.Ordinal))
        {
            var n = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM pat.Patient WHERE FacilityId = @f", new { f = who.FacilityId }, tx);
            if (n > 0) throw new ValidationFailed(new() { ["prefix"] = new[] { $"{n} patients already have UHIDs with '{old.Prefix}'. The prefix cannot change now." } });
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Facility WHERE UhidPrefix = @prefix AND FacilityId <> @f", new { prefix, f = who.FacilityId }, tx) > 0)
                throw new ValidationFailed(new() { ["prefix"] = new[] { "Another unit uses this UHID prefix" } });
            await c.ExecuteAsync("UPDATE core.Facility SET UhidPrefix = @prefix WHERE FacilityId = @f", new { prefix, f = who.FacilityId }, tx);
        }
        var oldLast = await LastIssuedAsync(c, tx, who.FacilityId, d, old, now);
        var oldKey = PeriodKey(old.ResetEvery, now); var newKey = PeriodKey(reset, now);
        await c.ExecuteAsync(@"MERGE fx.NumberSeries AS t USING (SELECT @f AS FacilityId, @k AS DocKey) s ON t.FacilityId = s.FacilityId AND t.DocKey = s.DocKey
            WHEN MATCHED THEN UPDATE SET Prefix = @p, PeriodPart = @pp, Separator = @sep, Digits = @dg, ResetEvery = @rs, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
            WHEN NOT MATCHED THEN INSERT (FacilityId, DocKey, Prefix, PeriodPart, Separator, Digits, ResetEvery, UpdatedBy) VALUES (@f, @k, @p, @pp, @sep, @dg, @rs, @by);",
            new { f = who.FacilityId, k = d.Key, p = uhid ? "" : prefix, pp = period, sep = neu.Separator, dg = digits, rs = reset, by = who.Username }, tx);
        // The count that carries on in this period: the one already issued when the numbers would look the same, so none repeats.
        var carry = await c.ExecuteScalarAsync<int?>("SELECT LastNumber FROM fx.SeriesCounter WHERE FacilityId = @f AND DocKey = @k AND PeriodKey = @pk",
            new { f = who.FacilityId, k = d.Key, pk = newKey }, tx);
        var floor = carry ?? (Render(old, now, 1) == Render(neu, now, 1) || (oldKey == newKey && old.ResetEvery == reset) ? oldLast : await LegacyAsync(c, tx, who.FacilityId, d, neu, now));
        var last = floor;
        if (b.NextNumber is { } next)
        {
            if (next - 1 < floor) throw new ValidationFailed(new() { ["nextNumber"] = new[] { $"Numbers up to {floor} are already issued in this period: the next number can be {floor + 1} or more" } });
            last = next - 1;
        }
        await c.ExecuteAsync(@"MERGE fx.SeriesCounter AS t USING (SELECT @f AS FacilityId, @k AS DocKey, @pk AS PeriodKey) s
              ON t.FacilityId = s.FacilityId AND t.DocKey = s.DocKey AND t.PeriodKey = s.PeriodKey
            WHEN MATCHED THEN UPDATE SET LastNumber = @last
            WHEN NOT MATCHED THEN INSERT (FacilityId, DocKey, PeriodKey, LastNumber) VALUES (@f, @k, @pk, @last);",
            new { f = who.FacilityId, k = d.Key, pk = newKey, last }, tx);
        await tx.CommitAsync();
        return new { next = Render(neu, now, last + 1) };
    }
}
