using System.Text.Json;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Hr;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Patients;

/* ---------------------------------------------------------------- inputs and rows (change 086) */
public sealed record MergeInput(string? KeptUhid, string? DupUhid, string? Reason);
public sealed record UndoInput(string? Reason);
public sealed record PairInput(string? A, string? B);
public sealed record DeathInput(string? Uhid, DateTime? DiedAt, string? Place, long? AdmissionId, long? ErVisitId, string? Cause, string? CertifiedBy,
    string? CertificateNo, string? InformantName, string? InformantRelation, string? InformantPhone, string? Remarks, bool? CancelAppointments);
public sealed record FamilyInput(string? Uhid, string? RelatedUhid, string? Relation);

public sealed class PatientBrief
{
    public long Id { get; set; }
    public string Uhid { get; set; } = "";
    public string Name { get; set; } = "";
    public string Gender { get; set; } = "";
    public DateTime? Dob { get; set; }
    public string? Mobile { get; set; }
    public string? City { get; set; }
    public string? AbhaNumber { get; set; }
    public bool IsDeceased { get; set; }
    public long? MergedIntoId { get; set; }
    public string? MergedIntoUhid { get; set; }
    public DateTime RegisteredAt { get; set; }
    public string? FatherName { get; set; }
    public string? Address { get; set; }
    public int FacilityId { get; set; }
}

internal sealed class PatCol { public string Sch { get; set; } = ""; public string Tbl { get; set; } = ""; public string Col { get; set; } = ""; }

/// <summary>
/// Front Office patient records (change 086): merging duplicate records (the duplicate stays as an alias and can be undone),
/// recording a death, family links and the document register.
/// </summary>
public sealed class PatientRecordsService
{
    private readonly Db _db;
    public PatientRecordsService(Db db) => _db = db;

    private static DateTime NowIst => DateTime.UtcNow.AddMinutes(330);
    private static ValidationFailed Invalid(string f, string m) => new(new() { [f] = new[] { m } });
    private static string? Clean(string? s, int max) { s = s?.Trim(); return string.IsNullOrEmpty(s) ? null : s.Length > max ? s[..max] : s; }

    private const string BriefSql = @"SELECT p.PatientId AS Id, p.Uhid, CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName) AS Name, p.GenderCode AS Gender,
            CAST(p.DateOfBirth AS datetime2) AS Dob, p.Mobile, a.City, p.AbhaNumber, p.IsDeceased, p.MergedIntoPatientId AS MergedIntoId, m.Uhid AS MergedIntoUhid,
            p.CreatedAt AS RegisteredAt, p.FatherName, CONCAT_WS(', ', a.Line1, a.Locality, a.City, a.Pin) AS Address, p.FacilityId
          FROM pat.Patient p LEFT JOIN pat.PatientAddress a ON a.PatientId = p.PatientId AND a.AddressType = 'PRESENT'
          LEFT JOIN pat.Patient m ON m.PatientId = p.MergedIntoPatientId";

    private static async Task<PatientBrief> BriefAsync(SqlConnection c, SqlTransaction? tx, string? uhid, string field, bool resolve = false)
    {
        uhid = uhid?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(uhid)) throw Invalid(field, "Enter the UHID");
        var p = await c.QuerySingleOrDefaultAsync<PatientBrief>(BriefSql + " WHERE p.Uhid = @uhid", new { uhid }, tx) ?? throw new NotFound($"No patient has UHID {uhid}");
        if (resolve && p.MergedIntoId is { } k)
            p = await c.QuerySingleAsync<PatientBrief>(BriefSql + " WHERE p.PatientId = @k", new { k }, tx);
        return p;
    }

    /* ================================================================ duplicates and merge */

    /// <summary>Pairs of active records that look like one person: same date of birth with the same mobile or name, same name and mobile, or the same ID document.</summary>
    public async Task<object> DuplicatesAsync(HrCaller who, int limit)
    {
        await using var c = await _db.OpenAsync();
        var pairs = (await c.QueryAsync<(long A, long B, string Why)>(@"
            WITH s AS (SELECT PatientId, SearchName, Mobile, DateOfBirth, FacilityId FROM pat.vPatientSummary WHERE FacilityId = @f),
            p AS (
              SELECT a.PatientId AS A, b.PatientId AS B,
                     CASE WHEN a.DateOfBirth = b.DateOfBirth AND a.Mobile = b.Mobile AND a.SearchName = b.SearchName THEN 'Same name, mobile and date of birth'
                          WHEN a.DateOfBirth = b.DateOfBirth AND a.Mobile = b.Mobile THEN 'Same mobile and date of birth'
                          WHEN a.DateOfBirth = b.DateOfBirth THEN 'Same name and date of birth'
                          ELSE 'Same name and mobile' END AS Why
                FROM s a JOIN s b ON a.PatientId < b.PatientId
                 AND ((a.DateOfBirth = b.DateOfBirth AND (a.Mobile = b.Mobile OR a.SearchName = b.SearchName)) OR (a.Mobile = b.Mobile AND a.SearchName = b.SearchName))
              UNION
              SELECT DISTINCT CASE WHEN x.PatientId < y.PatientId THEN x.PatientId ELSE y.PatientId END, CASE WHEN x.PatientId < y.PatientId THEN y.PatientId ELSE x.PatientId END,
                     'Same ID document'
                FROM pat.PatientIdentifier x JOIN pat.PatientIdentifier y ON y.IdTypeCode = x.IdTypeCode AND y.IdNumberHash = x.IdNumberHash AND y.PatientId <> x.PatientId
                JOIN s sx ON sx.PatientId = x.PatientId JOIN s sy ON sy.PatientId = y.PatientId
               WHERE x.IdNumberHash IS NOT NULL)
            SELECT TOP (@limit) A, B, MIN(Why) AS Why FROM p
             WHERE NOT EXISTS (SELECT 1 FROM pat.NotDuplicate n WHERE n.PatientA = p.A AND n.PatientB = p.B)
             GROUP BY A, B ORDER BY B DESC", new { f = who.FacilityId, limit = Math.Clamp(limit, 1, 500) })).ToList();
        var ids = pairs.SelectMany(p => new[] { p.A, p.B }).Distinct().ToArray();
        var people = ids.Length == 0 ? new Dictionary<long, PatientBrief>()
            : (await c.QueryAsync<PatientBrief>(BriefSql + " WHERE p.PatientId IN @ids", new { ids })).ToDictionary(x => x.Id);
        var dismissed = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM pat.NotDuplicate n JOIN pat.Patient p ON p.PatientId = n.PatientA WHERE p.FacilityId = @f", new { f = who.FacilityId });
        return new { pairs = pairs.Where(p => people.ContainsKey(p.A) && people.ContainsKey(p.B)).Select(p => new { a = people[p.A], b = people[p.B], why = p.Why }), dismissed };
    }

    public async Task NotDuplicateAsync(HrCaller who, PairInput b)
    {
        await using var c = await _db.OpenAsync();
        var x = await BriefAsync(c, null, b.A, "a"); var y = await BriefAsync(c, null, b.B, "b");
        if (x.Id == y.Id) throw Invalid("b", "Pick two different patients");
        await c.ExecuteAsync(@"IF NOT EXISTS (SELECT 1 FROM pat.NotDuplicate WHERE PatientA = @a AND PatientB = @b)
            INSERT pat.NotDuplicate (PatientA, PatientB, MarkedBy) VALUES (@a, @b, @u)", new { a = Math.Min(x.Id, y.Id), b = Math.Max(x.Id, y.Id), u = who.Username });
    }

    /// <summary>Tables that hold a patient's own details: they stay with the duplicate (the kept record's details win).</summary>
    private static readonly HashSet<string> KeepWithAlias = new(StringComparer.OrdinalIgnoreCase)
    {
        "pat.PatientAddress", "pat.PatientIdentifier", "pat.PatientKin", "pat.PatientPayer", "pat.PatientInternational", "pat.PatientAttendant", "pat.PatientPhoto", "pat.PatientReferral",
        "pat.Patient", "pat.PatientMerge", "pat.PatientMergeRow", "pat.NotDuplicate", "pat.PatientDeath", "pat.FamilyLink"
    };

    private static readonly Dictionary<string, string> AreaNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["opd.Visit"] = "OPD visits", ["opd.Appointment"] = "Appointments", ["bill.Bill"] = "Bills", ["bill.DiscountRequest"] = "Discount requests",
        ["lab.LabOrder"] = "Lab orders", ["lab.Sample"] = "Lab samples", ["rad.Study"] = "Radiology studies", ["ipd.Admission"] = "Admissions",
        ["er.Visit"] = "Emergency visits", ["emr.Encounter"] = "Consultation notes", ["emr.EncounterOrder"] = "Doctor's orders", ["emr.Referral"] = "Referrals",
        ["emr.Certificate"] = "Certificates", ["emr.AdmissionAdvice"] = "Admission advice", ["emr.PatientClinical"] = "Allergies and clinical summary",
        ["pat.PatientDocument"] = "Documents", ["nur.MedOrder"] = "Medication orders", ["nur.MedAdmin"] = "Medicines given", ["ipd.PharmacyIndent"] = "Pharmacy indents",
        ["fx.FormRecord"] = "Forms", ["abdm.ProfileShare"] = "ABHA profile shares", ["pat.PatientLetter"] = "Company referral letters"
    };
    private static string AreaOf(string sch, string tbl) => AreaNames.TryGetValue(sch + "." + tbl, out var n) ? n : sch + "." + tbl;

    /// <summary>Every column that points at a patient (PatientId or ForPatientId, bigint), apart from the patient's own details.</summary>
    private static async Task<List<PatCol>> PatientColumnsAsync(SqlConnection c, SqlTransaction? tx) =>
        (await c.QueryAsync<PatCol>(@"SELECT s.name AS Sch, t.name AS Tbl, c.name AS Col
              FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id JOIN sys.schemas s ON s.schema_id = t.schema_id
             WHERE c.name IN ('PatientId', 'ForPatientId') AND c.system_type_id = TYPE_ID('bigint') AND t.is_ms_shipped = 0
               AND t.name NOT LIKE '%Audit%' AND s.name NOT IN ('audit')
             ORDER BY s.name, t.name", transaction: tx)).Where(x => !KeepWithAlias.Contains(x.Sch + "." + x.Tbl)).ToList();

    private static string Q(string n) => "[" + n.Replace("]", "]]") + "]";

    private static async Task<List<string>> PkOfAsync(SqlConnection c, SqlTransaction? tx, string sch, string tbl) =>
        (await c.QueryAsync<string>(@"SELECT col.name FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
              JOIN sys.columns col ON col.object_id = ic.object_id AND col.column_id = ic.column_id
             WHERE i.is_primary_key = 1 AND i.object_id = OBJECT_ID(@t) ORDER BY ic.key_ordinal", new { t = Q(sch) + "." + Q(tbl) }, tx)).ToList();

    private static async Task<int> CountAsync(SqlConnection c, SqlTransaction? tx, PatCol x, long id) =>
        await c.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {Q(x.Sch)}.{Q(x.Tbl)} WHERE {Q(x.Col)} = @id", new { id }, tx);

    /// <summary>Both records side by side, with what would move from the duplicate and anything that stops the merge.</summary>
    public async Task<object> ComparePairAsync(HrCaller who, string? keptUhid, string? dupUhid)
    {
        await using var c = await _db.OpenAsync();
        var (kept, dup, blockers, warnings) = await CheckPairAsync(c, null, who, keptUhid, dupUhid);
        var areas = new List<(string Area, int Kept, int Dup)>();
        foreach (var x in await PatientColumnsAsync(c, null))
        {
            var nd = await CountAsync(c, null, x, dup.Id); var nk = await CountAsync(c, null, x, kept.Id);
            if (nd + nk > 0) areas.Add((AreaOf(x.Sch, x.Tbl), nk, nd));
        }
        var stays = new List<string>();
        foreach (var t in new[] { ("pat.PatientPhoto", "Photo"), ("pat.PatientIdentifier", "ID documents"), ("pat.PatientKin", "Next of kin"), ("pat.PatientPayer", "Payer details") })
            if (await c.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {t.Item1} WHERE PatientId = @id", new { id = dup.Id }) > 0) stays.Add(t.Item2);
        return new { kept, dup, areas = MergeAreas(areas), stays, blockers, warnings, abhaMoves = kept.AbhaNumber is null && dup.AbhaNumber is not null };
    }

    private static IEnumerable<object> MergeAreas(List<(string Area, int Kept, int Dup)> rows) => rows
        .GroupBy(r => r.Area).Select(g => new { area = g.Key, kept = g.Sum(r => r.Kept), dup = g.Sum(r => r.Dup) })
        .OrderByDescending(x => x.dup);

    private async Task<(PatientBrief Kept, PatientBrief Dup, List<string> Blockers, List<string> Warnings)> CheckPairAsync(SqlConnection c, SqlTransaction? tx, HrCaller who, string? keptUhid, string? dupUhid)
    {
        var kept = await BriefAsync(c, tx, keptUhid, "keptUhid"); var dup = await BriefAsync(c, tx, dupUhid, "dupUhid");
        var blockers = new List<string>(); var warnings = new List<string>();
        if (kept.Id == dup.Id) throw Invalid("dupUhid", "Pick two different patients");
        if (!who.Admin && (kept.FacilityId != who.FacilityId || dup.FacilityId != who.FacilityId)) throw new Forbidden("Both patients must be registered at your hospital.");
        if (kept.MergedIntoUhid is { } k1) blockers.Add($"{kept.Uhid} was already merged into {k1}. Use {k1} instead.");
        if (dup.MergedIntoUhid is { } k2) blockers.Add($"{dup.Uhid} was already merged into {k2}.");
        if (dup.IsDeceased && !kept.IsDeceased) blockers.Add($"{dup.Uhid} is recorded as deceased. Keep that record instead, or reverse the death first.");
        var admitted = await c.ExecuteScalarAsync<int>("SELECT COUNT(DISTINCT PatientId) FROM ipd.Admission WHERE PatientId IN (@a, @b) AND Status = 'ADMITTED'", new { a = kept.Id, b = dup.Id }, tx);
        if (admitted == 2) blockers.Add("Both records have an open admission. Discharge or cancel one of them first.");
        if (kept.Gender != dup.Gender) warnings.Add("The genders are different.");
        if (kept.Dob != dup.Dob) warnings.Add("The dates of birth are different.");
        if (kept.Mobile != dup.Mobile) warnings.Add("The mobile numbers are different.");
        if (kept.AbhaNumber is not null && dup.AbhaNumber is not null && kept.AbhaNumber != dup.AbhaNumber) warnings.Add("Both records have an ABHA number and they are different; the kept record's stays.");
        return (kept, dup, blockers, warnings);
    }

    public async Task<object> MergeAsync(HrCaller who, MergeInput b)
    {
        var reason = Clean(b.Reason, 500) ?? throw Invalid("reason", "Say why these are the same patient");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var (kept, dup, blockers, _) = await CheckPairAsync(c, tx, who, b.KeptUhid, b.DupUhid);
        if (blockers.Count > 0) throw Invalid("dupUhid", blockers[0]);
        // lock both rows so two clerks cannot merge the same records at once
        await c.ExecuteAsync("SELECT PatientId FROM pat.Patient WITH (UPDLOCK, HOLDLOCK) WHERE PatientId IN (@a, @b)", new { a = kept.Id, b = dup.Id }, tx);
        var mergeId = await c.ExecuteScalarAsync<int>(@"INSERT pat.PatientMerge (FacilityId, KeptId, DupId, KeptUhid, DupUhid, DupName, Reason, MergedBy)
            OUTPUT INSERTED.MergeId VALUES (@f, @k, @d, @ku, @du, @dn, @r, @u)",
            new { f = kept.FacilityId, k = kept.Id, d = dup.Id, ku = kept.Uhid, du = dup.Uhid, dn = dup.Name, r = reason, u = who.Username }, tx);
        int moved = 0, left = 0; var summary = new List<(string Area, int Moved, int Left)>();
        foreach (var x in await PatientColumnsAsync(c, tx))
        {
            var (m, l) = await MoveAsync(c, tx, mergeId, x, dup.Id, kept.Id);
            moved += m; left += l;
            if (m + l > 0) summary.Add((AreaOf(x.Sch, x.Tbl), m, l));
        }
        // earlier aliases of the duplicate now point at the kept record
        var (am, _) = await MoveAsync(c, tx, mergeId, new PatCol { Sch = "pat", Tbl = "Patient", Col = "MergedIntoPatientId" }, dup.Id, kept.Id);
        await c.ExecuteAsync("UPDATE pat.Patient SET MergedIntoPatientId = @k, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE PatientId = @d", new { k = kept.Id, d = dup.Id, u = who.Username }, tx);
        var abha = kept.AbhaNumber is null && dup.AbhaNumber is not null;
        if (abha)
            await c.ExecuteAsync(@"UPDATE k SET AbhaNumber = d.AbhaNumber, AbhaAddress = ISNULL(k.AbhaAddress, d.AbhaAddress), AbhaVerifiedAt = d.AbhaVerifiedAt, AbhaVerifiedBy = d.AbhaVerifiedBy
                  FROM pat.Patient k CROSS JOIN pat.Patient d WHERE k.PatientId = @k AND d.PatientId = @d", new { k = kept.Id, d = dup.Id }, tx);
        var sum = summary.GroupBy(s => s.Area).Select(g => new { area = g.Key, moved = g.Sum(s => s.Moved), left = g.Sum(s => s.Left) }).OrderByDescending(s => s.moved).ToList();
        if (am > 0) sum.Add(new { area = "Earlier merged records", moved = am, left = 0 });
        await c.ExecuteAsync("UPDATE pat.PatientMerge SET MovedRows = @m, LeftRows = @l, Summary = @s, AbhaMoved = @abha WHERE MergeId = @id",
            new { m = moved, l = left, s = JsonSerializer.Serialize(sum), abha, id = mergeId }, tx);
        await c.ExecuteAsync("INSERT audit.ChangeLog (EntityName, EntityKey, Action, NewValues, ChangedBy) VALUES ('PatientMerge', @k, 'U', @j, @u)",
            new { k = kept.Uhid, j = JsonSerializer.Serialize(new { mergeId, kept = kept.Uhid, dup = dup.Uhid, reason, moved, left }), u = who.Username }, tx);
        await tx.CommitAsync();
        return new { mergeId, kept = kept.Uhid, dup = dup.Uhid, moved, left, summary = sum, abhaMoved = abha };
    }

    private static bool IsClash(SqlException e) => e.Number is 2601 or 2627 or 547;

    /// <summary>Moves the rows of one column from one patient to another and logs their keys; rows that would clash with the other patient's rows stay.</summary>
    private static async Task<(int Moved, int Left)> MoveAsync(SqlConnection c, SqlTransaction tx, int mergeId, PatCol x, long from, long to)
    {
        var pk = await PkOfAsync(c, tx, x.Sch, x.Tbl);
        var total = await CountAsync(c, tx, x, from);
        if (total == 0) return (0, 0);
        if (pk.Count == 0) { await LogAsync(c, tx, mergeId, x, 0, total, null); return (0, total); }
        var t = $"{Q(x.Sch)}.{Q(x.Tbl)}";
        var keysJson = await c.ExecuteScalarAsync<string>($"SELECT {string.Join(", ", pk.Select(Q))} FROM {t} WHERE {Q(x.Col)} = @from FOR JSON PATH, INCLUDE_NULL_VALUES", new { from }, tx) ?? "[]";
        var keys = JsonSerializer.Deserialize<List<Dictionary<string, JsonElement>>>(keysJson) ?? new();
        var movedKeys = new List<Dictionary<string, object?>>();
        try
        {
            await c.ExecuteAsync($"UPDATE {t} SET {Q(x.Col)} = @to WHERE {Q(x.Col)} = @from", new { from, to }, tx, commandTimeout: 300);
            movedKeys.AddRange(keys.Select(k => After(k, x.Col, to)));
        }
        catch (SqlException e) when (IsClash(e))
        {
            foreach (var k in keys)
            {
                var (where, args) = KeyWhere(k, pk);
                args.Add("@from__", from); args.Add("@to__", to);
                try
                {
                    var n = await c.ExecuteAsync($"UPDATE {t} SET {Q(x.Col)} = @to__ WHERE {Q(x.Col)} = @from__ AND {where}", args, tx);
                    if (n > 0) movedKeys.Add(After(k, x.Col, to));
                }
                catch (SqlException e2) when (IsClash(e2)) { }
            }
        }
        await LogAsync(c, tx, mergeId, x, movedKeys.Count, total - movedKeys.Count, movedKeys.Count == 0 ? null : JsonSerializer.Serialize(movedKeys));
        return (movedKeys.Count, total - movedKeys.Count);
    }

    private static Dictionary<string, object?> After(Dictionary<string, JsonElement> k, string col, long to) =>
        k.ToDictionary(e => e.Key, e => string.Equals(e.Key, col, StringComparison.OrdinalIgnoreCase) ? to : Val(e.Value));

    private static object? Val(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number => v.TryGetInt64(out var l) ? l : v.GetDecimal(),
        JsonValueKind.String => v.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };

    private static (string Where, DynamicParameters Args) KeyWhere(IReadOnlyDictionary<string, JsonElement> k, List<string> pk)
    {
        var args = new DynamicParameters(); var parts = new List<string>();
        for (var i = 0; i < pk.Count; i++)
        {
            var v = k.TryGetValue(pk[i], out var j) ? Val(j) : null;
            if (v is null) parts.Add($"{Q(pk[i])} IS NULL");
            else { parts.Add($"{Q(pk[i])} = @k{i}"); args.Add("@k" + i, v); }
        }
        return (string.Join(" AND ", parts), args);
    }

    private static Task LogAsync(SqlConnection c, SqlTransaction tx, int mergeId, PatCol x, int moved, int left, string? keys) =>
        c.ExecuteAsync("INSERT pat.PatientMergeRow (MergeId, SchemaName, TableName, ColumnName, Moved, LeftBehind, Keys) VALUES (@m, @s, @t, @c, @mv, @l, @k)",
            new { m = mergeId, s = x.Sch, t = x.Tbl, c = x.Col, mv = moved, l = left, k = keys }, tx);

    public async Task<object> MergesAsync(HrCaller who, string? q)
    {
        await using var c = await _db.OpenAsync();
        q = Clean(q, 40)?.ToUpperInvariant();
        var rows = (await c.QueryAsync(@"SELECT TOP 300 m.MergeId AS id, m.KeptUhid AS keptUhid, CONCAT(k.FirstName, ' ' + k.LastName) AS keptName, m.DupUhid AS dupUhid, m.DupName AS dupName,
                m.Reason AS reason, m.MovedRows AS moved, m.LeftRows AS [left], m.Summary AS summary, m.AbhaMoved AS abhaMoved, m.Status AS status, m.MergedAt AS mergedAt, m.MergedBy AS mergedBy,
                m.UndoneAt AS undoneAt, m.UndoneBy AS undoneBy, m.UndoReason AS undoReason
              FROM pat.PatientMerge m JOIN pat.Patient k ON k.PatientId = m.KeptId
             WHERE (@all = 1 OR m.FacilityId = @f) AND (@q IS NULL OR m.KeptUhid LIKE @q + '%' OR m.DupUhid LIKE @q + '%' OR m.DupName LIKE '%' + @q + '%')
             ORDER BY m.MergeId DESC", new { f = who.FacilityId, all = who.Admin ? 1 : 0, q })).ToList();
        return rows;
    }

    /// <summary>Undo (administrator): the logged rows go back to the duplicate, which becomes a record of its own again.</summary>
    public async Task<object> UndoAsync(HrCaller who, int id, UndoInput b)
    {
        if (!who.Admin) throw new Forbidden("Only an administrator can undo a merge.");
        var reason = Clean(b.Reason, 500) ?? throw Invalid("reason", "Say why the merge is undone");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var m = await c.QuerySingleOrDefaultAsync<(int Id, long KeptId, long DupId, string Status, bool AbhaMoved, string KeptUhid, string DupUhid)>(
            "SELECT MergeId, KeptId, DupId, Status, AbhaMoved, KeptUhid, DupUhid FROM pat.PatientMerge WITH (UPDLOCK) WHERE MergeId = @id", new { id }, tx);
        if (m.Id == 0) throw new NotFound("Merge not found");
        if (m.Status != "MERGED") throw Invalid("id", "This merge was already undone");
        var keptMerged = await c.ExecuteScalarAsync<string?>("SELECT TOP 1 KeptUhid FROM pat.PatientMerge WHERE DupId = @k AND Status = 'MERGED'", new { k = m.KeptId }, tx);
        if (keptMerged is not null) throw Invalid("id", $"{m.KeptUhid} was itself merged into {keptMerged} later. Undo that merge first.");
        if (await c.ExecuteScalarAsync<long?>("SELECT MergedIntoPatientId FROM pat.Patient WHERE PatientId = @d", new { d = m.DupId }, tx) != m.KeptId)
            throw Invalid("id", "The duplicate is no longer an alias of the kept record");
        if (m.AbhaMoved)
            await c.ExecuteAsync(@"UPDATE k SET AbhaNumber = NULL, AbhaAddress = CASE WHEN k.AbhaAddress = d.AbhaAddress THEN NULL ELSE k.AbhaAddress END, AbhaVerifiedAt = NULL, AbhaVerifiedBy = NULL
                  FROM pat.Patient k CROSS JOIN pat.Patient d WHERE k.PatientId = @k AND d.PatientId = @d AND k.AbhaNumber = d.AbhaNumber", new { k = m.KeptId, d = m.DupId }, tx);
        await c.ExecuteAsync("UPDATE pat.Patient SET MergedIntoPatientId = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE PatientId = @d", new { d = m.DupId, u = who.Username }, tx);
        int back = 0, stuck = 0;
        foreach (var r in await c.QueryAsync<(string Sch, string Tbl, string Col, string? Keys)>(
            "SELECT SchemaName, TableName, ColumnName, Keys FROM pat.PatientMergeRow WHERE MergeId = @id AND Keys IS NOT NULL", new { id }, tx))
        {
            var pk = await PkOfAsync(c, tx, r.Sch, r.Tbl);
            var keys = JsonSerializer.Deserialize<List<Dictionary<string, JsonElement>>>(r.Keys!) ?? new();
            foreach (var k in keys)
            {
                var (where, args) = KeyWhere(k, pk);
                args.Add("@from__", m.KeptId); args.Add("@to__", m.DupId);
                try
                {
                    var n = await c.ExecuteAsync($"UPDATE {Q(r.Sch)}.{Q(r.Tbl)} SET {Q(r.Col)} = @to__ WHERE {Q(r.Col)} = @from__ AND {where}", args, tx);
                    if (n > 0) back++; else stuck++;
                }
                catch (SqlException e) when (IsClash(e)) { stuck++; }
            }
        }
        await c.ExecuteAsync("UPDATE pat.PatientMerge SET Status = 'UNDONE', UndoneAt = SYSUTCDATETIME(), UndoneBy = @u, UndoReason = @r WHERE MergeId = @id", new { id, u = who.Username, r = reason }, tx);
        await c.ExecuteAsync("INSERT audit.ChangeLog (EntityName, EntityKey, Action, NewValues, ChangedBy) VALUES ('PatientMerge', @k, 'U', @j, @u)",
            new { k = m.KeptUhid, j = JsonSerializer.Serialize(new { undo = id, dup = m.DupUhid, reason, back, stuck }), u = who.Username }, tx);
        await tx.CommitAsync();
        return new { back, stuck };
    }

    /* ================================================================ deaths */
    private static readonly string[] Places = { "IN_HOSPITAL", "BROUGHT_DEAD", "OUTSIDE" };

    public async Task<object> DeathInfoAsync(HrCaller who, string? uhid)
    {
        await using var c = await _db.OpenAsync();
        var p = await BriefAsync(c, null, uhid, "uhid", resolve: true);
        var today = DateOnly.FromDateTime(NowIst).ToDateTime(TimeOnly.MinValue);
        var admissions = await c.QueryAsync(@"SELECT TOP 5 a.AdmissionId AS id, a.IpNo AS ipNo, a.Status AS status, a.AdmittedAt AS admittedAt, d.FullName AS doctor
              FROM ipd.Admission a LEFT JOIN opd.Doctor d ON d.DoctorId = a.DoctorId WHERE a.PatientId = @id ORDER BY a.AdmittedAt DESC", new { id = p.Id });
        var er = await c.QueryAsync("SELECT TOP 5 ErVisitId AS id, ErNo AS erNo, ArrivedAt AS arrivedAt FROM er.Visit WHERE PatientId = @id ORDER BY ArrivedAt DESC", new { id = p.Id });
        var appts = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opd.Appointment WHERE PatientId = @id AND Status = 'BOOKED' AND ApptDate >= @today", new { id = p.Id, today });
        var history = await c.QueryAsync(@"SELECT DeathId AS id, DiedAt AS diedAt, PlaceCode AS place, Cause AS cause, CertifiedBy AS certifiedBy, CertificateNo AS certificateNo,
                InformantName AS informantName, InformantRelation AS informantRelation, InformantPhone AS informantPhone, Remarks AS remarks, CancelledAppts AS cancelledAppts,
                RecordedAt AS recordedAt, RecordedBy AS recordedBy, ReversedAt AS reversedAt, ReversedBy AS reversedBy, ReverseReason AS reverseReason,
                (SELECT IpNo FROM ipd.Admission WHERE AdmissionId = x.AdmissionId) AS ipNo, (SELECT ErNo FROM er.Visit WHERE ErVisitId = x.ErVisitId) AS erNo
              FROM pat.PatientDeath x WHERE PatientId = @id ORDER BY DeathId DESC", new { id = p.Id });
        return new { patient = p, admissions, er, futureAppointments = appts, history };
    }

    public async Task<object> RecordDeathAsync(HrCaller who, DeathInput b)
    {
        var errors = new Dictionary<string, string[]>();
        void E(string f, string m) => errors[f] = new[] { m };
        var place = b.Place?.Trim().ToUpperInvariant();
        if (place is null || !Places.Contains(place)) E("place", "Choose where the death happened");
        if (b.DiedAt is not { } died) E("diedAt", "Enter the date and time of death");
        else if (died > NowIst.AddMinutes(5)) E("diedAt", "The time of death cannot be in the future");
        var phone = Clean(b.InformantPhone, 15);
        if (phone is not null && (phone.Any(ch => !char.IsDigit(ch)) || phone.Length < 10)) E("informantPhone", "Enter a 10-digit phone number");
        if (errors.Count > 0) throw new ValidationFailed(errors);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var p = await BriefAsync(c, tx, b.Uhid, "uhid", resolve: true);
        if (!who.Admin && p.FacilityId != who.FacilityId) throw new Forbidden("This patient is registered at another hospital.");
        if (p.IsDeceased) throw Invalid("uhid", "This patient is already recorded as deceased");
        if (p.Dob is { } dob && b.DiedAt!.Value.Date < dob) throw Invalid("diedAt", "The date of death is before the date of birth");
        if (b.AdmissionId is { } aid && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ipd.Admission WHERE AdmissionId = @aid AND PatientId = @p", new { aid, p = p.Id }, tx) == 0)
            throw Invalid("admissionId", "That admission is not this patient's");
        if (b.ErVisitId is { } eid && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM er.Visit WHERE ErVisitId = @eid AND PatientId = @p", new { eid, p = p.Id }, tx) == 0)
            throw Invalid("erVisitId", "That emergency visit is not this patient's");
        var cancelled = 0;
        if (b.CancelAppointments ?? true)
            cancelled = await c.ExecuteAsync(@"UPDATE opd.Appointment SET Status = 'CANCELLED', CancelReason = N'Patient deceased', CancelledAt = SYSUTCDATETIME(), CancelledBy = @u
                WHERE PatientId = @p AND Status = 'BOOKED' AND ApptDate >= @today", new { p = p.Id, u = who.Username, today = NowIst.Date }, tx);
        var id = await c.ExecuteScalarAsync<int>(@"INSERT pat.PatientDeath (PatientId, FacilityId, DiedAt, PlaceCode, AdmissionId, ErVisitId, Cause, CertifiedBy, CertificateNo,
                InformantName, InformantRelation, InformantPhone, Remarks, CancelledAppts, RecordedBy)
            OUTPUT INSERTED.DeathId VALUES (@p, @f, @at, @place, @aid, @eid, @cause, @cert, @no, @iname, @irel, @iphone, @rem, @n, @u)",
            new { p = p.Id, f = p.FacilityId, at = b.DiedAt, place, aid = b.AdmissionId, eid = b.ErVisitId, cause = Clean(b.Cause, 300), cert = Clean(b.CertifiedBy, 120),
                  no = Clean(b.CertificateNo, 40), iname = Clean(b.InformantName, 120), irel = Clean(b.InformantRelation, 20), iphone = phone, rem = Clean(b.Remarks, 500), n = cancelled, u = who.Username }, tx);
        await c.ExecuteAsync("UPDATE pat.Patient SET IsDeceased = 1, DeceasedAt = @at, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE PatientId = @p",
            new { at = b.DiedAt, u = who.Username, p = p.Id }, tx);
        await c.ExecuteAsync("INSERT audit.ChangeLog (EntityName, EntityKey, Action, NewValues, ChangedBy) VALUES ('PatientDeath', @k, 'C', @j, @u)",
            new { k = p.Uhid, j = JsonSerializer.Serialize(new { id, diedAt = b.DiedAt, place, cancelled }), u = who.Username }, tx);
        var open = await c.ExecuteScalarAsync<string?>("SELECT TOP 1 IpNo FROM ipd.Admission WHERE PatientId = @p AND Status = 'ADMITTED'", new { p = p.Id }, tx);
        await tx.CommitAsync();
        return new { id, cancelledAppointments = cancelled, openAdmission = open };
    }

    public async Task ReverseDeathAsync(HrCaller who, int id, UndoInput b)
    {
        if (!who.Admin) throw new Forbidden("Only an administrator can reverse a recorded death.");
        var reason = Clean(b.Reason, 500) ?? throw Invalid("reason", "Say why the death record is wrong");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var d = await c.QuerySingleOrDefaultAsync<(int Id, long PatientId)>("SELECT DeathId, PatientId FROM pat.PatientDeath WHERE DeathId = @id AND ReversedAt IS NULL", new { id }, tx);
        if (d.Id == 0) throw new NotFound("No current death record with that number");
        await c.ExecuteAsync(@"UPDATE pat.PatientDeath SET ReversedAt = SYSUTCDATETIME(), ReversedBy = @u, ReverseReason = @r WHERE DeathId = @id;
            UPDATE pat.Patient SET IsDeceased = 0, DeceasedAt = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE PatientId = @p;
            INSERT audit.ChangeLog (EntityName, EntityKey, Action, NewValues, ChangedBy) SELECT 'PatientDeath', Uhid, 'U', @j, @u FROM pat.Patient WHERE PatientId = @p;",
            new { id, p = d.PatientId, u = who.Username, r = reason, j = JsonSerializer.Serialize(new { reversed = id, reason }) }, tx);
        await tx.CommitAsync();
    }

    public async Task<object> DeathRegisterAsync(HrCaller who, DateOnly? from, DateOnly? to, string? place, bool reversed)
    {
        await using var c = await _db.OpenAsync();
        var f = (from ?? DateOnly.FromDateTime(NowIst).AddDays(-30)).ToDateTime(TimeOnly.MinValue);
        var t = (to ?? DateOnly.FromDateTime(NowIst)).ToDateTime(TimeOnly.MinValue).AddDays(1);
        return await c.QueryAsync(@"SELECT x.DeathId AS id, p.Uhid AS uhid, CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName) AS name, p.GenderCode AS gender,
                CAST(p.DateOfBirth AS datetime2) AS dob, x.DiedAt AS diedAt, x.PlaceCode AS place, x.Cause AS cause, x.CertifiedBy AS certifiedBy, x.CertificateNo AS certificateNo,
                x.InformantName AS informantName, x.RecordedAt AS recordedAt, x.RecordedBy AS recordedBy, x.ReversedAt AS reversedAt, x.ReverseReason AS reverseReason,
                (SELECT IpNo FROM ipd.Admission WHERE AdmissionId = x.AdmissionId) AS ipNo, (SELECT ErNo FROM er.Visit WHERE ErVisitId = x.ErVisitId) AS erNo
              FROM pat.PatientDeath x JOIN pat.Patient p ON p.PatientId = x.PatientId
             WHERE (@all = 1 OR x.FacilityId = @fac) AND x.DiedAt >= @f AND x.DiedAt < @t AND (@place IS NULL OR x.PlaceCode = @place)
               AND (@rev = 1 OR x.ReversedAt IS NULL)
             ORDER BY x.DiedAt DESC", new { fac = who.FacilityId, all = who.Admin ? 1 : 0, f, t, place = Clean(place, 12), rev = reversed ? 1 : 0 });
    }

    /* ================================================================ family */
    /// <summary>Relations: "B is A's …". The reverse depends on A's gender.</summary>
    public static readonly Dictionary<string, string> Relations = new()
    {
        ["SPOUSE"] = "Spouse", ["FATHER"] = "Father", ["MOTHER"] = "Mother", ["PARENT"] = "Parent", ["SON"] = "Son", ["DAUGHTER"] = "Daughter", ["CHILD"] = "Child",
        ["BROTHER"] = "Brother", ["SISTER"] = "Sister", ["SIBLING"] = "Sibling", ["GRANDFATHER"] = "Grandfather", ["GRANDMOTHER"] = "Grandmother",
        ["GRANDPARENT"] = "Grandparent", ["GRANDSON"] = "Grandson", ["GRANDDAUGHTER"] = "Granddaughter", ["GRANDCHILD"] = "Grandchild",
        ["GUARDIAN"] = "Guardian", ["WARD"] = "Ward", ["RELATIVE"] = "Other relative"
    };
    private static string ByGender(string g, string m, string f, string n) => g == "M" ? m : g == "F" ? f : n;
    public static string Reverse(string rel, string genderOfA) => rel switch
    {
        "SPOUSE" => "SPOUSE",
        "FATHER" or "MOTHER" or "PARENT" => ByGender(genderOfA, "SON", "DAUGHTER", "CHILD"),
        "SON" or "DAUGHTER" or "CHILD" => ByGender(genderOfA, "FATHER", "MOTHER", "PARENT"),
        "BROTHER" or "SISTER" or "SIBLING" => ByGender(genderOfA, "BROTHER", "SISTER", "SIBLING"),
        "GRANDFATHER" or "GRANDMOTHER" or "GRANDPARENT" => ByGender(genderOfA, "GRANDSON", "GRANDDAUGHTER", "GRANDCHILD"),
        "GRANDSON" or "GRANDDAUGHTER" or "GRANDCHILD" => ByGender(genderOfA, "GRANDFATHER", "GRANDMOTHER", "GRANDPARENT"),
        "GUARDIAN" => "WARD",
        "WARD" => "GUARDIAN",
        _ => "RELATIVE"
    };
    private static readonly HashSet<string> Older = new() { "FATHER", "MOTHER", "PARENT", "GRANDFATHER", "GRANDMOTHER", "GRANDPARENT" };
    private static readonly HashSet<string> Younger = new() { "SON", "DAUGHTER", "CHILD", "GRANDSON", "GRANDDAUGHTER", "GRANDCHILD" };

    public async Task<object> FamilyAsync(HrCaller who, string? uhid)
    {
        await using var c = await _db.OpenAsync();
        var p = await BriefAsync(c, null, uhid, "uhid", resolve: true);
        var aliases = (await c.QueryAsync<string>("SELECT Uhid FROM pat.Patient WHERE MergedIntoPatientId = @id ORDER BY Uhid", new { id = p.Id })).ToList();
        var links = await c.QueryAsync<(long Id, string Relation, Guid PairKey, DateTime CreatedAt, string CreatedBy, long RelatedId)>(@"
            SELECT l.FamilyLinkId, l.Relation, l.PairKey, l.CreatedAt, l.CreatedBy, ISNULL(r.MergedIntoPatientId, r.PatientId)
              FROM pat.FamilyLink l JOIN pat.Patient r ON r.PatientId = l.RelatedId
             WHERE l.PatientId = @id OR l.PatientId IN (SELECT PatientId FROM pat.Patient WHERE MergedIntoPatientId = @id)", new { id = p.Id });
        var ids = links.Select(l => l.RelatedId).Distinct().ToArray();
        var people = ids.Length == 0 ? new Dictionary<long, PatientBrief>() : (await c.QueryAsync<PatientBrief>(BriefSql + " WHERE p.PatientId IN @ids", new { ids })).ToDictionary(x => x.Id);
        var members = links.Where(l => people.ContainsKey(l.RelatedId) && l.RelatedId != p.Id).GroupBy(l => l.RelatedId).Select(g => g.First())
            .Select(l => new { pairKey = l.PairKey, relation = l.Relation, relationName = Relations.GetValueOrDefault(l.Relation, l.Relation), member = people[l.RelatedId], linkedAt = l.CreatedAt, linkedBy = l.CreatedBy })
            .OrderBy(m => Array.IndexOf(Relations.Keys.ToArray(), m.relation)).ToList();
        return new { patient = p, aliases, members, relations = Relations.Select(r => new { code = r.Key, name = r.Value }) };
    }

    public async Task<object> LinkAsync(HrCaller who, FamilyInput b)
    {
        var rel = b.Relation?.Trim().ToUpperInvariant();
        if (rel is null || !Relations.ContainsKey(rel)) throw Invalid("relation", "Choose the relationship");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var a = await BriefAsync(c, tx, b.Uhid, "uhid", resolve: true);
        var r = await BriefAsync(c, tx, b.RelatedUhid, "relatedUhid", resolve: true);
        if (a.Id == r.Id) throw Invalid("relatedUhid", "A patient cannot be linked to their own record");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM pat.FamilyLink WHERE PatientId = @a AND RelatedId = @r", new { a = a.Id, r = r.Id }, tx) > 0)
            throw Invalid("relatedUhid", $"{r.Name} is already linked to this patient");
        if (a.Dob is { } da && r.Dob is { } dr)
        {
            if (Older.Contains(rel) && dr >= da) throw Invalid("relation", $"A {Relations[rel].ToLowerInvariant()} must be older than the patient");
            if (Younger.Contains(rel) && dr <= da) throw Invalid("relation", $"A {Relations[rel].ToLowerInvariant()} must be younger than the patient");
        }
        if (rel is "FATHER" or "SON" or "BROTHER" or "GRANDFATHER" or "GRANDSON" && r.Gender == "F") throw Invalid("relation", $"{r.Name} is recorded as female");
        if (rel is "MOTHER" or "DAUGHTER" or "SISTER" or "GRANDMOTHER" or "GRANDDAUGHTER" && r.Gender == "M") throw Invalid("relation", $"{r.Name} is recorded as male");
        var key = Guid.NewGuid();
        await c.ExecuteAsync(@"INSERT pat.FamilyLink (PatientId, RelatedId, Relation, PairKey, CreatedBy) VALUES (@a, @r, @rel, @key, @u), (@r, @a, @back, @key, @u)",
            new { a = a.Id, r = r.Id, rel, back = Reverse(rel, a.Gender), key, u = who.Username }, tx);
        await tx.CommitAsync();
        return new { pairKey = key, reverse = Relations[Reverse(rel, a.Gender)] };
    }

    public async Task UnlinkAsync(HrCaller who, Guid pairKey)
    {
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteAsync("DELETE pat.FamilyLink WHERE PairKey = @pairKey", new { pairKey }) == 0) throw new NotFound("Link not found");
        await c.ExecuteAsync("INSERT audit.ChangeLog (EntityName, EntityKey, Action, OldValues, ChangedBy) VALUES ('FamilyLink', @k, 'D', NULL, @u)", new { k = pairKey.ToString(), u = who.Username });
    }

    /* ================================================================ documents */
    public async Task<object> DocumentsAsync(HrCaller who, string? uhid)
    {
        await using var c = await _db.OpenAsync();
        var p = await BriefAsync(c, null, uhid, "uhid", resolve: true);
        var rows = await c.QueryAsync(@"SELECT d.DocumentId AS id, d.DocTypeCode AS docType, d.DocumentName AS documentName, d.FileName AS fileName, d.ContentType AS contentType,
                d.SizeBytes AS sizeBytes, d.ReportDate AS reportDate, d.UploadedAt AS uploadedAt, d.UploadedBy AS uploadedBy, d.IsDeleted AS isDeleted, d.DeletedAt AS deletedAt,
                d.DeletedBy AS deletedBy, d.DeleteReason AS deleteReason, CASE WHEN d.PatientId <> @id THEN o.Uhid END AS fromUhid
              FROM pat.PatientDocument d JOIN pat.Patient o ON o.PatientId = d.PatientId
             WHERE d.PatientId = @id OR o.MergedIntoPatientId = @id
             ORDER BY d.IsDeleted, d.UploadedAt DESC, d.DocumentId DESC", new { id = p.Id });
        return new { patient = p, documents = rows };
    }

    public async Task<object> DocumentRegisterAsync(HrCaller who, DateOnly? from, DateOnly? to, string? type, string? by, bool removed)
    {
        await using var c = await _db.OpenAsync();
        var f = (from ?? DateOnly.FromDateTime(NowIst).AddDays(-7)).ToDateTime(TimeOnly.MinValue).AddMinutes(-330);
        var t = (to ?? DateOnly.FromDateTime(NowIst)).ToDateTime(TimeOnly.MinValue).AddDays(1).AddMinutes(-330);
        var rows = (await c.QueryAsync(@"SELECT TOP 1000 d.DocumentId AS id, p.Uhid AS uhid, CONCAT(p.FirstName, ' ' + p.LastName) AS name, d.DocTypeCode AS docType,
                d.DocumentName AS documentName, d.FileName AS fileName, d.SizeBytes AS sizeBytes, d.UploadedAt AS uploadedAt, d.UploadedBy AS uploadedBy,
                d.IsDeleted AS isDeleted, d.DeletedAt AS deletedAt, d.DeletedBy AS deletedBy, d.DeleteReason AS deleteReason
              FROM pat.PatientDocument d JOIN pat.Patient p ON p.PatientId = d.PatientId
             WHERE (@all = 1 OR p.FacilityId = @fac) AND d.UploadedAt >= @f AND d.UploadedAt < @t
               AND (@type IS NULL OR d.DocTypeCode = @type) AND (@by IS NULL OR d.UploadedBy = @by) AND (@removed = 1 OR d.IsDeleted = 0)
             ORDER BY d.UploadedAt DESC", new { fac = who.FacilityId, all = who.Admin ? 1 : 0, f, t, type = Clean(type, 20), by = Clean(by, 50), removed = removed ? 1 : 0 })).ToList();
        return rows;
    }
}
