using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Admin;

/// <summary>
/// Clear patient data (change 080, Studio › Clear patient data, administrators only).
/// Removes patients and everything recorded about them — visits, appointments, bills and receipts, admissions, deposits, EMR,
/// lab, radiology, emergency, nursing, IP pharmacy and ABDM records — and starts the UHID, bill, receipt, IP, lab and
/// radiology numbers again. Masters (services, prices, items, doctors, wards, beds, lab tests, users, roles, payers,
/// designs, lists) are kept, and so are stock, the blood centre, assets and the message log.
///
/// The tables to clear are worked out from the database's own foreign keys, so a table that points at a patient record is
/// never left behind: a kept table whose link can be empty has the link emptied; one whose link cannot be empty is cleared
/// with the rest (the plan lists it). Before anything is removed, every table that is cleared or changed is copied into a
/// backup schema (bk_yyyyMMdd_HHmm) in the same database, so it can be put back.
/// </summary>
public sealed class DataResetService
{
    private readonly Db _db;
    public DataResetService(Db db) { _db = db; }
    public const string ConfirmText = "CLEAR PATIENT DATA";

    /// <summary>The patient and transaction tables. Every table that points at one of these (by foreign key) is added.</summary>
    private static readonly string[] Seeds =
    {
        "pat.*", "nur.*",
        "opd.Appointment", "opd.Visit", "opd.RegToken",
        "bill.Bill", "bill.BillLine", "bill.Payment", "bill.DiscountRequest", "bill.IpCharge",
        "emr.Encounter", "emr.EncounterDiagnosis", "emr.EncounterMedicine", "emr.EncounterOrder", "emr.PatientClinical", "emr.Referral",
        "emr.ScribeSession", "emr.Certificate", "emr.AdmissionAdvice",
        "er.Visit", "er.CaseSheet", "er.Event",
        "ipd.Admission", "ipd.AdmissionBed", "ipd.AdmissionPackage", "ipd.Deposit", "ipd.Refund", "ipd.PharmacyIndent", "ipd.PharmacyIndentLine", "ipd.PharmacyIssue",
        "lab.LabOrder", "lab.Sample", "lab.Result", "lab.Dispatch",
        "rad.Study",
        "abdm.CallLog", "abdm.Message", "abdm.ProfileShare"
    };
    /// <summary>Set-up kept even inside the schemas above.</summary>
    private static readonly HashSet<string> KeepAlways = new(StringComparer.OrdinalIgnoreCase)
        { "pat.UhidCounter", "nur.FormSetting", "pat.RegistrationRule" };
    /// <summary>Schemas that hold only masters and access: never cleared. If one would have to be cleared, nothing is done.</summary>
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase) { "core", "sec", "geo", "hr" };
    /// <summary>Numbers that start again (bill.Counter, fx.Counter kinds).</summary>
    private static readonly string[] CounterKinds = { "BILL", "RECEIPT", "DEPOSIT", "IPBILL", "REFUND", "IPNO", "ER", "MLC", "MEDCERT", "PHBILL", "PHIND", "LABSAMPLE", "RADACC", "ADVANCE", "OPREFUND", "ESTIMATE", "CHECKUP", "HOMEVISIT", "PLAN", "PLANFEE", "PHRETURN", "BEDBOOK", "PREAUTH", "PHSRETURN" };
    /// <summary>Columns that hold a patient's number without a foreign key, emptied when they can be.</summary>
    private static readonly (string Table, string Column)[] LooseLinks = { ("fx.MessageOutbox", "PatientId") };

    public sealed record TablePlan(string Table, long Rows, string Why);
    public sealed record LinkPlan(string Table, string Column, long Rows, string To);
    public sealed record Plan(IReadOnlyList<TablePlan> Clear, IReadOnlyList<LinkPlan> Empty, IReadOnlyList<string> Counters, IReadOnlyList<string> Warnings, long TotalRows, string Confirm);
    public sealed record Done(string Backup, long Removed, int Tables, int LinksEmptied, IReadOnlyList<string> Notes);

    private sealed class Fk { public string Parent { get; set; } = ""; public string Referenced { get; set; } = ""; public string Columns { get; set; } = ""; public bool Nullable { get; set; } }

    private static async Task<(List<string> Clear, Dictionary<string, string> Why, List<(string Table, string Column, string To)> Empty, List<string> Warnings)> WorkOutAsync(SqlConnection c, SqlTransaction? tx)
    {
        var tables = (await c.QueryAsync<string>("SELECT s.name + '.' + t.name FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE t.is_ms_shipped = 0 AND s.name NOT LIKE 'bk[_]%'", transaction: tx)).ToList();
        var known = tables.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // foreign keys: the referencing table, the table it points at, its columns, and whether they can all be empty
        var fks = (await c.QueryAsync<Fk>(@"
            SELECT ps.name + '.' + pt.name AS Parent, rs.name + '.' + rt.name AS Referenced,
                   STRING_AGG(pc.name, ',') AS Columns, CAST(MIN(CAST(pc.is_nullable AS int)) AS bit) AS Nullable
              FROM sys.foreign_keys f
              JOIN sys.tables pt ON pt.object_id = f.parent_object_id JOIN sys.schemas ps ON ps.schema_id = pt.schema_id
              JOIN sys.tables rt ON rt.object_id = f.referenced_object_id JOIN sys.schemas rs ON rs.schema_id = rt.schema_id
              JOIN sys.foreign_key_columns fc ON fc.constraint_object_id = f.object_id
              JOIN sys.columns pc ON pc.object_id = fc.parent_object_id AND pc.column_id = fc.parent_column_id
             GROUP BY f.object_id, ps.name, pt.name, rs.name, rt.name", transaction: tx)).ToList();

        var clear = new List<string>();
        var why = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in Seeds)
        {
            var hits = s.EndsWith(".*") ? tables.Where(t => t.StartsWith(s[..^1], StringComparison.OrdinalIgnoreCase)) : tables.Where(t => t.Equals(s, StringComparison.OrdinalIgnoreCase));
            foreach (var t in hits) if (!KeepAlways.Contains(t) && !why.ContainsKey(t)) { clear.Add(t); why[t] = "patient or clinical record"; }
        }
        var inClear = clear.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var empty = new List<(string Table, string Column, string To)>();
        var warnings = new List<string>();
        // tables that point at what is cleared: empty the link when it can be empty, else clear them too (repeat until settled)
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var f in fks.Where(f => inClear.Contains(f.Referenced) && !inClear.Contains(f.Parent)))
            {
                if (f.Nullable)
                {
                    if (!empty.Any(x => x.Table.Equals(f.Parent, StringComparison.OrdinalIgnoreCase) && x.Column == f.Columns)) empty.Add((f.Parent, f.Columns, f.Referenced));
                    continue;
                }
                var schema = f.Parent.Split('.')[0];
                if (Protected.Contains(schema) || KeepAlways.Contains(f.Parent))
                    throw new InvalidOperationException($"{f.Parent} must keep its link to {f.Referenced}; nothing was cleared. Tell IT.");
                inClear.Add(f.Parent); clear.Add(f.Parent); why[f.Parent] = $"points at {f.Referenced}"; changed = true;
            }
        }
        foreach (var (t, col) in LooseLinks)
            if (known.Contains(t) && !inClear.Contains(t)) empty.Add((t, col, "pat.Patient"));
        // kept tables that hold patient numbers without a link
        if (known.Contains("bb.Request") && !inClear.Contains("bb.Request"))
        {
            var n = await c.ExecuteScalarAsync<long>("SELECT COUNT_BIG(*) FROM bb.Request", transaction: tx);
            if (n > 0) warnings.Add($"The blood centre keeps its {n:N0} blood request(s); they name patients that will no longer be in the HMIS.");
        }
        return (clear, why, empty, warnings);
    }

    private static string Q(string table) { var p = table.Split('.'); return $"[{p[0]}].[{p[1]}]"; }

    public async Task<Plan> PlanAsync()
    {
        await using var c = await _db.OpenAsync();
        var (clear, why, empty, warnings) = await WorkOutAsync(c, null);
        var plans = new List<TablePlan>();
        foreach (var t in clear) plans.Add(new TablePlan(t, await c.ExecuteScalarAsync<long>($"SELECT COUNT_BIG(*) FROM {Q(t)}"), why[t]));
        var links = new List<LinkPlan>();
        foreach (var (t, col, to) in empty)
        {
            var where = string.Join(" OR ", col.Split(',').Select(x => $"[{x}] IS NOT NULL"));
            links.Add(new LinkPlan(t, col, await c.ExecuteScalarAsync<long>($"SELECT COUNT_BIG(*) FROM {Q(t)} WHERE {where}"), to));
        }
        return new Plan(plans.OrderByDescending(x => x.Rows).ThenBy(x => x.Table).ToList(), links, CounterKinds.Prepend("UHID").ToList(), warnings, plans.Sum(x => x.Rows), ConfirmText);
    }

    public async Task<Done> RunAsync(string? confirm, string by)
    {
        if (!string.Equals((confirm ?? "").Trim(), ConfirmText, StringComparison.Ordinal))
            throw new ValidationFailed(new() { ["confirm"] = new[] { $"Type {ConfirmText} to confirm" } });
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        const int T = 900;   // seconds for each step
        try
        {
            var (clear, _, empty, warnings) = await WorkOutAsync(c, tx);
            var notes = new List<string>(warnings);
            // 1. backup: a copy of every table that is cleared or changed
            var stamp = DateTime.UtcNow.AddMinutes(330).ToString("yyyyMMdd_HHmm");
            var bk = "bk_" + stamp;
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sys.schemas WHERE name = @bk", new { bk }, tx) > 0) bk += "_" + DateTime.UtcNow.Second.ToString("D2");
            await c.ExecuteAsync($"EXEC('CREATE SCHEMA [{bk}]')", transaction: tx, commandTimeout: T);
            foreach (var t in clear.Concat(empty.Select(x => x.Table)).Distinct(StringComparer.OrdinalIgnoreCase))
                await c.ExecuteAsync($"SELECT * INTO [{bk}].[{t.Replace('.', '_')}] FROM {Q(t)}", transaction: tx, commandTimeout: T);
            foreach (var k in new[] { "pat.UhidCounter", "bill.Counter", "fx.Counter", "opd.DailyCounter" })
                if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name + '.' + t.name = @k", new { k }, tx) > 0)
                    await c.ExecuteAsync($"SELECT * INTO [{bk}].[{k.Replace('.', '_')}] FROM {Q(k)}", transaction: tx, commandTimeout: T);

            // 2. empty the links of the tables that are kept
            var linksEmptied = 0;
            foreach (var (t, col, _) in empty)
                linksEmptied += await c.ExecuteAsync($"UPDATE {Q(t)} SET {string.Join(", ", col.Split(',').Select(x => $"[{x}] = NULL"))} WHERE {string.Join(" OR ", col.Split(',').Select(x => $"[{x}] IS NOT NULL"))}", transaction: tx, commandTimeout: T);

            // 3. clear: switch the checks off on these tables, remove every row, switch them on and check them again
            foreach (var t in clear) await c.ExecuteAsync($"ALTER TABLE {Q(t)} NOCHECK CONSTRAINT ALL", transaction: tx);
            long removed = 0;
            foreach (var t in clear) removed += await c.ExecuteAsync($"DELETE FROM {Q(t)}", transaction: tx, commandTimeout: T);
            foreach (var t in clear) await c.ExecuteAsync($"ALTER TABLE {Q(t)} WITH CHECK CHECK CONSTRAINT ALL", transaction: tx, commandTimeout: T);

            // 4. numbers start again: UHIDs, bills, receipts, deposits, IP numbers, lab samples, radiology accessions, daily tokens
            await c.ExecuteAsync("UPDATE pat.UhidCounter SET LastNumber = 0", transaction: tx);
            await c.ExecuteAsync("DELETE bill.Counter WHERE Kind IN @k", new { k = CounterKinds }, tx);
            await c.ExecuteAsync("DELETE fx.Counter WHERE Kind IN @k", new { k = CounterKinds }, tx);
            await c.ExecuteAsync("DELETE opd.DailyCounter", transaction: tx);

            await c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, Reason, NewValues, ChangedBy)
                VALUES ('DataReset', @bk, 'D', @why, NULL, @by)", new { bk, why = $"Patient data cleared: {removed:N0} rows from {clear.Count} tables; backup in schema {bk}", by }, tx);
            await tx.CommitAsync();
            return new Done(bk, removed, clear.Count, linksEmptied, notes);
        }
        catch
        {
            await tx.RollbackAsync();
            throw;
        }
    }
}
