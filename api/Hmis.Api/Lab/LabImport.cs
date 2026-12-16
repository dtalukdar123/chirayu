using System.Globalization;
using Dapper;
using Hmis.Api.Billing;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Lab;

/// <summary>
/// Excel (CSV) imports for the lab set-up (change 064): parameters with normal ranges, the parameters of each test,
/// and the tests of each profile. Each import runs in one transaction; "Check sheet" (dry run) rolls it back,
/// so the check goes through exactly the same rules as the real import. Lab tests themselves are services and
/// come in through the service import.
/// </summary>
public sealed partial class LabService
{
    private const int MaxImportRows = 5000;

    private static Dictionary<string, string?> Row(Dictionary<string, string?>? r) => new(r ?? new(), StringComparer.OrdinalIgnoreCase);
    private static string? Cell(Dictionary<string, string?> r, string k) => r.TryGetValue(k, out var x) && !string.IsNullOrWhiteSpace(x) ? x.Trim() : null;
    private static string Why(Exception ex) => ex is ValidationFailed v ? string.Join("; ", v.Errors.Values.SelectMany(x => x)) : ex.Message;

    private static decimal? Dec(Dictionary<string, string?> r, string k)
    {
        var x = Cell(r, k);
        if (x is null) return null;
        return TryNumber(x, out var d) ? d : throw Invalid(k, $"{k}: '{x}' is not a number");
    }

    private static bool? YesNo(Dictionary<string, string?> r, string k)
    {
        var x = Cell(r, k)?.ToUpperInvariant();
        return x is null ? null : x is "Y" or "YES" or "TRUE" or "1" ? true : x is "N" or "NO" or "FALSE" or "0" ? false : throw Invalid(k, $"{k} must be Y or N");
    }

    private static string? ResultTypeOf(string? x) => x?.Trim().ToUpperInvariant() switch
    {
        null or "" => null,
        "NUMERIC" or "NUMBER" or "NUM" => "NUMERIC",
        "OPTION" or "LIST" or "PICK" or "PICK FROM A LIST" => "OPTION",
        "TEXT" or "SHORT TEXT" => "TEXT",
        "MEMO" or "LONG TEXT" => "MEMO",
        var other => throw Invalid("resultType", $"resultType '{other}': use NUMERIC, OPTION, TEXT or MEMO")
    };

    private static ImportResult Done(List<ImportRow> rows) =>
        new(rows.Count(x => x.Result is "added" or "will add"), rows.Count(x => x.Result is "updated" or "will update"), rows.Count(x => x.Result == "refused"), rows);

    // ------------------------------------------------------------------ parameters and normal ranges

    /// <summary>
    /// One row per normal range; the rows of one parameter (same code, or same name when the code is empty) go together.
    /// A code that exists updates that parameter (empty columns keep what it had); a new code or an empty code adds one.
    /// When any row of a parameter has range columns, its ranges are replaced by the sheet's.
    /// </summary>
    public async Task<ImportResult> ImportParametersAsync(ServiceImport body, string by)
    {
        var rows = (body.Rows ?? new()).Select(Row).ToList();
        if (rows.Count == 0) throw Invalid("rows", "The sheet has no rows");
        if (rows.Count > MaxImportRows) throw Invalid("rows", $"Import at most {MaxImportRows:N0} rows at a time");
        var dry = body.DryRun ?? true;
        var groups = rows.Select((r, i) => (r, i)).GroupBy(x => Cell(x.r, "code")?.ToUpperInvariant() is { } code ? "C:" + code : "N:" + (Cell(x.r, "name") ?? "").ToLowerInvariant()).ToList();
        var results = new List<ImportRow>();
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        foreach (var g in groups)
        {
            var list = g.ToList();
            var first = list[0];
            var code = Cell(first.r, "code")?.ToUpperInvariant();
            var name = list.Select(x => Cell(x.r, "name")).FirstOrDefault(x => x is not null);
            await c.ExecuteAsync("SAVE TRANSACTION p", transaction: tx);
            try
            {
                if (code is not null && (code.Length > 20 || code.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-'))))
                    throw Invalid("code", "code: up to 20 letters, digits, _ or -");
                if (code is null && name is null) throw Invalid("name", "Give the code or the name of the parameter");
                var old = await c.QuerySingleOrDefaultAsync<ParameterDto>(
                    "SELECT p.ParameterId AS Id, p.Code, p.Name, p.ShortName, p.Unit, p.ResultType, CAST(p.Decimals AS int) AS Decimals, p.Options, p.NormalText, p.Method, p.IsActive AS Active, " +
                    "p.NoteLow, p.NoteHigh, p.NoteCritLow, p.NoteCritHigh, p.NoteAbnormal FROM lab.Parameter p WHERE " + (code is not null ? "p.Code = @code" : "p.Name = @name"),
                    new { code, name }, tx);
                string? Pick(string k) => list.Select(x => Cell(x.r, k)).FirstOrDefault(x => x is not null);
                var type = ResultTypeOf(Pick("resultType")) ?? old?.ResultType ?? "NUMERIC";
                int? decimals = Pick("decimals") is { } ds ? (int.TryParse(ds, out var dn) ? dn : throw Invalid("decimals", "decimals must be a whole number 0 to 4")) : old?.Decimals;
                var rangeRows = list.Where(x => new[] { "sex", "ageFromYears", "ageToYears", "low", "high", "criticalLow", "criticalHigh", "rangeText" }.Any(k => Cell(x.r, k) is not null)).ToList();
                List<RangeDto>? ranges = null;
                if (rangeRows.Count > 0)
                    ranges = rangeRows.Select(x =>
                    {
                        var sex = (Cell(x.r, "sex") ?? "A").ToUpperInvariant() switch { "A" or "ALL" or "BOTH" => "A", "M" or "MALE" => "M", "F" or "FEMALE" => "F", var s => throw Invalid("sex", $"sex '{s}': use A, M or F") };
                        var from = Dec(x.r, "ageFromYears") ?? 0; var to = Dec(x.r, "ageToYears") ?? 150;
                        return new RangeDto { Sex = sex, AgeFromDays = (int)Math.Round(from * 365.25m), AgeToDays = (int)Math.Round(to * 365.25m), Low = Dec(x.r, "low"), High = Dec(x.r, "high"),
                            CriticalLow = Dec(x.r, "criticalLow"), CriticalHigh = Dec(x.r, "criticalHigh"), RangeText = Cell(x.r, "rangeText") };
                    }).ToList();
                else if (old is not null)
                    ranges = (await c.QueryAsync<RangeDto>("SELECT RangeId AS Id, Sex, AgeFromDays, AgeToDays, Low, High, CriticalLow, CriticalHigh, RangeText FROM lab.ParameterRange WHERE ParameterId = @Id",
                        new { old.Id }, tx)).ToList();
                var edit = new ParameterEdit(name ?? old?.Name, Pick("shortName") ?? old?.ShortName, Pick("unit") ?? old?.Unit, type, decimals, Pick("options") ?? old?.Options,
                    Pick("normalText") ?? old?.NormalText, Pick("method") ?? old?.Method, YesNo(first.r, "active") ?? old?.Active ?? true, ranges ?? new(),
                    Pick("noteLow") ?? old?.NoteLow, Pick("noteHigh") ?? old?.NoteHigh, Pick("noteCritLow") ?? old?.NoteCritLow, Pick("noteCritHigh") ?? old?.NoteCritHigh, Pick("noteAbnormal") ?? old?.NoteAbnormal);
                var (_, saved) = await SaveParameterCore(c, tx, old?.Id, edit, by, old is null ? code : null);
                var res = old is null ? (dry ? "will add" : "added") : (dry ? "will update" : "updated");
                results.Add(new ImportRow(first.i + 2, saved, edit.Name, res, ranges is null ? null : $"{ranges.Count} range(s)"));
            }
            catch (Exception ex) when (ex is ValidationFailed or NotFound or OpdConflict or InvalidOperationException)
            {
                await c.ExecuteAsync("ROLLBACK TRANSACTION p", transaction: tx);
                foreach (var x in list) results.Add(new ImportRow(x.i + 2, code, name, "refused", Why(ex)));
            }
        }
        if (dry) await tx.RollbackAsync(); else await tx.CommitAsync();
        return Done(results.OrderBy(x => x.Row).ToList());
    }

    // ------------------------------------------------------------------ parameters of each test

    /// <summary>Every test's parameters as sheet rows (the template with data).</summary>
    public async Task<IEnumerable<object>> MappingRowsAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(@"SELECT s.Code AS testCode, s.Name AS testName, p.Code AS parameterCode, p.Name AS parameterName, tp.SortOrder AS [order], tp.Heading AS heading,
                CASE WHEN tp.IsMandatory = 1 THEN 'Y' ELSE 'N' END AS required
              FROM lab.TestParameter tp JOIN bill.Service s ON s.ServiceId = tp.ServiceId JOIN lab.Parameter p ON p.ParameterId = tp.ParameterId
             WHERE s.FacilityId = @facilityId ORDER BY s.Name, tp.SortOrder", new { facilityId });
    }

    /// <summary>
    /// testCode, parameterCode (or parameterName), order, heading, required. Each test in the sheet gets exactly the parameters
    /// listed for it, in order (by the order column, then the row); tests not in the sheet are left alone.
    /// </summary>
    public async Task<ImportResult> ImportMappingAsync(ServiceImport body, int facilityId, string by)
    {
        var rows = (body.Rows ?? new()).Select(Row).ToList();
        if (rows.Count == 0) throw Invalid("rows", "The sheet has no rows");
        if (rows.Count > MaxImportRows) throw Invalid("rows", $"Import at most {MaxImportRows:N0} rows at a time");
        var dry = body.DryRun ?? true;
        var results = new List<ImportRow>();
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        foreach (var g in rows.Select((r, i) => (r, i)).GroupBy(x => (Cell(x.r, "testCode") ?? "").ToUpperInvariant()))
        {
            var list = g.ToList();
            var testCode = g.Key;
            await c.ExecuteAsync("SAVE TRANSACTION m", transaction: tx);
            try
            {
                if (testCode.Length == 0) throw Invalid("testCode", "Give the testCode (the lab test's service code)");
                var test = await c.QuerySingleOrDefaultAsync<(int Id, string Name, string GroupCode)>(
                    "SELECT ServiceId, Name, GroupCode FROM bill.Service WHERE FacilityId = @facilityId AND Code = @testCode", new { facilityId, testCode }, tx);
                if (test.Id == 0) throw Invalid("testCode", $"No service with code {testCode}. Add the lab test first (Lab tests import, or Services and prices).");
                if (test.GroupCode != "LAB") throw Invalid("testCode", $"{testCode} is not a lab test");
                if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM lab.ProfileTest WHERE ProfileServiceId = @Id", new { test.Id }, tx) > 0)
                    throw Invalid("testCode", $"{test.Name} is a profile: its parameters come from its tests");
                var lines = new List<(int Pid, string? Heading, bool Required, decimal Order, int Row)>();
                foreach (var (r, i) in list)
                {
                    var pc = Cell(r, "parameterCode")?.ToUpperInvariant(); var pn = Cell(r, "parameterName");
                    if (pc is null && pn is null) throw Invalid("parameterCode", $"Row {i + 2}: give the parameterCode");
                    var pid = await c.ExecuteScalarAsync<int?>("SELECT ParameterId FROM lab.Parameter WHERE " + (pc is not null ? "Code = @pc" : "Name = @pn") + " AND IsActive = 1", new { pc, pn }, tx)
                              ?? throw Invalid("parameterCode", $"Row {i + 2}: no active parameter {pc ?? pn}");
                    if (lines.Any(x => x.Pid == pid)) throw Invalid("parameterCode", $"Row {i + 2}: {pc ?? pn} is listed twice for {testCode}");
                    var heading = Cell(r, "heading");
                    if (heading is { Length: > 80 }) throw Invalid("heading", $"Row {i + 2}: heading up to 80 characters");
                    lines.Add((pid, heading, YesNo(r, "required") ?? true, Dec(r, "order") ?? 1_000_000 + i, i));
                }
                if (lines.Count > 80) throw Invalid("parameterCode", "Up to 80 parameters on one test");
                var had = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM lab.TestParameter WHERE ServiceId = @Id", new { test.Id }, tx);
                await c.ExecuteAsync("DELETE lab.TestParameter WHERE ServiceId = @Id", new { test.Id }, tx);
                var sort = 0;
                foreach (var l in lines.OrderBy(x => x.Order).ThenBy(x => x.Row))
                    await c.ExecuteAsync("INSERT lab.TestParameter (ServiceId, ParameterId, SortOrder, Heading, IsMandatory) VALUES (@Id, @pid, @sort, @heading, @req)",
                        new { test.Id, pid = l.Pid, sort = sort += 10, heading = l.Heading, req = l.Required }, tx);
                await Audit(c, tx, "LabTest", testCode, "U", new { parameters = had }, new { parameters = lines.Count, by = "import" }, by);
                var res = had == 0 ? (dry ? "will add" : "added") : (dry ? "will update" : "updated");
                results.Add(new ImportRow(list[0].i + 2, testCode, test.Name, res, $"{lines.Count} parameter(s)"));
            }
            catch (Exception ex) when (ex is ValidationFailed or NotFound or OpdConflict)
            {
                await c.ExecuteAsync("ROLLBACK TRANSACTION m", transaction: tx);
                foreach (var x in list) results.Add(new ImportRow(x.i + 2, testCode, Cell(x.r, "parameterCode"), "refused", Why(ex)));
            }
        }
        if (dry) await tx.RollbackAsync(); else await tx.CommitAsync();
        return Done(results.OrderBy(x => x.Row).ToList());
    }

    // ------------------------------------------------------------------ tests of each profile

    public async Task<IEnumerable<object>> ProfileRowsAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(@"SELECT p.Code AS profileCode, p.Name AS profileName, t.Code AS testCode, t.Name AS testName, pt.SortOrder AS [order]
              FROM lab.ProfileTest pt JOIN bill.Service p ON p.ServiceId = pt.ProfileServiceId JOIN bill.Service t ON t.ServiceId = pt.TestServiceId
             WHERE p.FacilityId = @facilityId ORDER BY p.Name, pt.SortOrder", new { facilityId });
    }

    /// <summary>profileCode, testCode, order. Each profile in the sheet gets exactly the tests listed for it; a profile has no parameters of its own.</summary>
    public async Task<ImportResult> ImportProfilesAsync(ServiceImport body, int facilityId, string by)
    {
        var rows = (body.Rows ?? new()).Select(Row).ToList();
        if (rows.Count == 0) throw Invalid("rows", "The sheet has no rows");
        if (rows.Count > MaxImportRows) throw Invalid("rows", $"Import at most {MaxImportRows:N0} rows at a time");
        var dry = body.DryRun ?? true;
        var results = new List<ImportRow>();
        var profileCodes = rows.Select(r => Cell(r, "profileCode")?.ToUpperInvariant()).Where(x => x is not null).Distinct().ToList();
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        foreach (var g in rows.Select((r, i) => (r, i)).GroupBy(x => (Cell(x.r, "profileCode") ?? "").ToUpperInvariant()))
        {
            var list = g.ToList();
            var pcode = g.Key;
            await c.ExecuteAsync("SAVE TRANSACTION f", transaction: tx);
            try
            {
                if (pcode.Length == 0) throw Invalid("profileCode", "Give the profileCode (the profile's service code)");
                var prof = await c.QuerySingleOrDefaultAsync<(int Id, string Name, string GroupCode)>(
                    "SELECT ServiceId, Name, GroupCode FROM bill.Service WHERE FacilityId = @facilityId AND Code = @pcode", new { facilityId, pcode }, tx);
                if (prof.Id == 0) throw Invalid("profileCode", $"No service with code {pcode}. Add the profile first (Lab tests import, with its price).");
                if (prof.GroupCode != "LAB") throw Invalid("profileCode", $"{pcode} is not a lab service");
                if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM lab.TestParameter WHERE ServiceId = @Id", new { prof.Id }, tx) > 0)
                    throw Invalid("profileCode", $"{prof.Name} has parameters of its own; take them off first (Test parameters) to make it a profile");
                if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM lab.ProfileTest WHERE TestServiceId = @Id", new { prof.Id }, tx) > 0)
                    throw Invalid("profileCode", $"{prof.Name} is a test inside another profile");
                var tests = new List<(int Id, decimal Order, int Row)>();
                foreach (var (r, i) in list)
                {
                    var tc = Cell(r, "testCode")?.ToUpperInvariant() ?? throw Invalid("testCode", $"Row {i + 2}: give the testCode");
                    if (profileCodes.Contains(tc)) throw Invalid("testCode", $"Row {i + 2}: {tc} is a profile in this sheet; a profile cannot hold another profile");
                    var t = await c.QuerySingleOrDefaultAsync<(int Id, string GroupCode)>("SELECT ServiceId, GroupCode FROM bill.Service WHERE FacilityId = @facilityId AND Code = @tc", new { facilityId, tc }, tx);
                    if (t.Id == 0 || t.GroupCode != "LAB") throw Invalid("testCode", $"Row {i + 2}: no lab test with code {tc}");
                    if (t.Id == prof.Id) throw Invalid("testCode", $"Row {i + 2}: a profile cannot contain itself");
                    if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM lab.ProfileTest WHERE ProfileServiceId = @Id", new { t.Id }, tx) > 0)
                        throw Invalid("testCode", $"Row {i + 2}: {tc} is a profile itself");
                    if (tests.Any(x => x.Id == t.Id)) throw Invalid("testCode", $"Row {i + 2}: {tc} is listed twice");
                    tests.Add((t.Id, Dec(r, "order") ?? 1_000_000 + i, i));
                }
                if (tests.Count > 60) throw Invalid("testCode", "Up to 60 tests in a profile");
                var had = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM lab.ProfileTest WHERE ProfileServiceId = @Id", new { prof.Id }, tx);
                await c.ExecuteAsync("DELETE lab.ProfileTest WHERE ProfileServiceId = @Id", new { prof.Id }, tx);
                var sort = 0;
                foreach (var t in tests.OrderBy(x => x.Order).ThenBy(x => x.Row))
                    await c.ExecuteAsync("INSERT lab.ProfileTest (ProfileServiceId, TestServiceId, SortOrder) VALUES (@pid, @tid, @sort)", new { pid = prof.Id, tid = t.Id, sort = sort += 10 }, tx);
                await Audit(c, tx, "LabTest", pcode, "U", new { tests = had }, new { tests = tests.Count, by = "import" }, by);
                var res = had == 0 ? (dry ? "will add" : "added") : (dry ? "will update" : "updated");
                results.Add(new ImportRow(list[0].i + 2, pcode, prof.Name, res, $"{tests.Count} test(s)"));
            }
            catch (Exception ex) when (ex is ValidationFailed or NotFound or OpdConflict)
            {
                await c.ExecuteAsync("ROLLBACK TRANSACTION f", transaction: tx);
                foreach (var x in list) results.Add(new ImportRow(x.i + 2, pcode, Cell(x.r, "testCode"), "refused", Why(ex)));
            }
        }
        if (dry) await tx.RollbackAsync(); else await tx.CommitAsync();
        return Done(results.OrderBy(x => x.Row).ToList());
    }
}
