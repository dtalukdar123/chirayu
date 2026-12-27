using Dapper;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Hr;

public sealed record StructureLineEdit(int ComponentId, string? CalcType, decimal? Value, string? BaseCode, string? Formula);
public sealed record StructureEdit(string? Code, string? Name, string? Basis, string? Description, bool? Active, List<StructureLineEdit>? Lines);
public sealed record StructurePreview(int? StructureId, StructureEdit? Draft, decimal? Amount, bool? PfApplicable);
public sealed record AssignRow(int EmployeeId, decimal? Amount, int? StructureId = null, DateOnly? EffectiveFrom = null);
public sealed record AssignBulk(int? StructureId, DateOnly? EffectiveFrom, string? AmountMode, decimal? Amount, List<AssignRow>? Rows, string? Note, bool? Save);
public sealed record UploadRow(string? EmpCode, string? Structure, decimal? Amount, DateOnly? EffectiveFrom);
public sealed record UploadBulk(List<UploadRow>? Rows, string? Note, bool? Save);
public sealed record RevisionBulk(List<int>? EmployeeIds, decimal? Pct, int? CycleId, DateOnly? EffectiveFrom, string? Note, bool? Save);
public sealed record MonthlyEntry(int EmployeeId, int ComponentId, decimal? Amount);
public sealed record MonthlySave(List<MonthlyEntry>? Entries);

/// <summary>
/// Salary structures (change 103): named sets of salary heads with their rules, worked from a monthly gross or a CTC; bulk assignment,
/// Excel upload, bulk revision (with arrears in the next payroll) and the heads entered each payroll month.
/// </summary>
public sealed partial class PayrollService
{
    internal sealed class SLine
    {
        public int ComponentId { get; set; } public string CalcType { get; set; } = ""; public decimal Value { get; set; } public string? BaseCode { get; set; } public string? Formula { get; set; } public int SortOrder { get; set; }
    }
    internal sealed class Struct { public int Id { get; set; } public string Code { get; set; } = ""; public string Name { get; set; } = ""; public string Basis { get; set; } = "GROSS"; public List<SLine> Lines { get; set; } = new(); }

    internal sealed class Calc
    {
        public decimal Gross, Ctc, EmployerPf, EmployerEsi, EmployerHeads, Deductions, EmployeePf, EmployeeEsi;
        public List<(Comp C, decimal Amount)> Lines = new();
        public decimal Net => Gross - EmployeePf - EmployeeEsi - Deductions;
    }

    private static readonly string[] LineCalcs = { "FIXED", "PCT", "FORMULA", "BALANCE" };

    /// <summary>Works a structure out for one gross. Throws ValidationFailed when the rules do not add up.</summary>
    private static Calc Evaluate(Struct st, Dictionary<int, Comp> comps, decimal gross, decimal? ctc, PaySet s, bool pf)
    {
        var lines = st.Lines.Where(l => comps.ContainsKey(l.ComponentId)).ToList();
        var byCode = lines.ToDictionary(l => comps[l.ComponentId].Code, StringComparer.Ordinal);
        var val = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var busy = new HashSet<string>(StringComparer.Ordinal);
        var bal = lines.FirstOrDefault(l => l.CalcType == "BALANCE");
        decimal Get(string code)
        {
            if (code == "GROSS") return gross;
            if (code == "CTC") return ctc ?? throw Invalid("lines", "CTC can be used only in a structure worked from the CTC");
            if (val.TryGetValue(code, out var v)) return v;
            if (!byCode.TryGetValue(code, out var l)) throw Invalid("lines", $"{code} is not a head of this structure");
            if (!busy.Add(code)) throw Invalid("lines", $"{code} depends on itself");
            var cp = comps[l.ComponentId];
            decimal r = l.CalcType switch
            {
                "FIXED" => l.Value,
                "PCT" => Get(l.BaseCode ?? "GROSS") * l.Value / 100,
                "FORMULA" => Formula(l.Formula, cp).Eval(Get),
                _ => gross - lines.Where(x => x != l && comps[x.ComponentId].Kind == "EARN").Sum(x => Get(comps[x.ComponentId].Code))
            };
            r = R0(r);
            if (r < 0)
            {
                if (l.CalcType == "BALANCE") throw Invalid("lines", $"The other earnings add up to more than the gross ₹{gross:0}");
                r = 0;
            }
            busy.Remove(code);
            val[code] = r;
            return r;
        }
        var res = new Calc();
        foreach (var l in lines.OrderBy(l => l.SortOrder).ThenBy(l => comps[l.ComponentId].SortOrder))
            res.Lines.Add((comps[l.ComponentId], Get(comps[l.ComponentId].Code)));
        var earn = res.Lines.Where(x => x.C.Kind == "EARN").ToList();
        res.Gross = earn.Sum(x => x.Amount);
        if (bal is null && gross > 0 && Math.Abs(res.Gross - gross) > 1 && st.Basis == "GROSS")
            throw Invalid("lines", $"The heads add up to ₹{res.Gross:0}, not the gross ₹{gross:0}. Give one earning the balance of the gross.");
        var pfWage = earn.Where(x => x.C.PfWage).Sum(x => x.Amount);
        var esiWage = earn.Where(x => x.C.EsiWage).Sum(x => x.Amount);
        if (pf)
        {
            var basePf = s.PfOnCeiling ? Math.Min(pfWage, s.PfCeiling) : pfWage;
            res.EmployeePf = R0(basePf * s.PfRate / 100); res.EmployerPf = res.EmployeePf;
        }
        if (esiWage > 0 && esiWage <= s.EsiLimit)
        {
            res.EmployeeEsi = Math.Ceiling(esiWage * s.EsiEeRate / 100); res.EmployerEsi = Math.Ceiling(esiWage * s.EsiErRate / 100);
        }
        res.EmployerHeads = res.Lines.Where(x => x.C.Kind == "EMPR" && x.C.InCtc).Sum(x => x.Amount);
        res.Deductions = res.Lines.Where(x => x.C.Kind == "DED").Sum(x => x.Amount);
        res.Ctc = res.Gross + res.EmployerPf + res.EmployerEsi + res.EmployerHeads;
        return res;
    }

    private static PayFormula Formula(string? f, Comp cp)
    {
        try { return PayFormula.Parse(f); }
        catch (PayFormula.Error e) { throw Invalid("lines", $"{cp.Name}: {e.Message}"); }
    }

    /// <summary>A structure for a monthly gross, or for a monthly CTC: the gross is found so that the gross with the employer's PF, ESI and heads comes to the CTC.</summary>
    internal static Calc Work(Struct st, Dictionary<int, Comp> comps, decimal amount, PaySet s, bool pf)
    {
        if (amount <= 0 || amount > 10_000_000) throw Invalid("amount", "Enter the monthly " + (st.Basis == "CTC" ? "CTC" : "gross"));
        if (st.Basis == "GROSS") return Evaluate(st, comps, amount, null, s, pf);
        if (!st.Lines.Any(l => l.CalcType == "BALANCE")) throw Invalid("lines", "A structure worked from the CTC needs one earning that takes the balance of the gross");
        Evaluate(st, comps, amount, amount, s, pf);   // a mistake in the rules shows here
        decimal lo = 0, hi = amount;
        Calc? best = null;
        while (hi - lo > 1)
        {
            var mid = Math.Floor((lo + hi) / 2);
            Calc r;
            try { r = Evaluate(st, comps, mid, amount, s, pf); } catch (ValidationFailed) { lo = mid; continue; }
            if (r.Ctc <= amount) { lo = mid; best = r; } else hi = mid;
        }
        try { var r = Evaluate(st, comps, hi, amount, s, pf); if (r.Ctc <= amount) best = r; } catch (ValidationFailed) { }
        if (best is null) throw Invalid("amount", "The CTC is too small for this structure's fixed heads");
        var gap = amount - best.Ctc;
        if (gap > 0)
        {   // the last rupees go to the balance head so that the CTC matches exactly
            var bi = best.Lines.FindIndex(x => st.Lines.Any(l => l.ComponentId == x.C.Id && l.CalcType == "BALANCE"));
            if (bi >= 0) { best.Lines[bi] = (best.Lines[bi].C, best.Lines[bi].Amount + gap); best.Gross += gap; best.Ctc += gap; }
        }
        return best;
    }

    private static async Task<Struct?> StructAsync(SqlConnection c, int fac, int id, System.Data.IDbTransaction? tx = null)
    {
        var st = await c.QuerySingleOrDefaultAsync<Struct>("SELECT StructureId AS Id, Code, Name, Basis FROM hr.PayStructure WHERE StructureId = @id AND FacilityId = @fac", new { id, fac }, tx);
        if (st is null) return null;
        st.Lines = (await c.QueryAsync<SLine>("SELECT ComponentId, CalcType, Value, BaseCode, Formula, SortOrder FROM hr.PayStructureLine WHERE StructureId = @id ORDER BY SortOrder", new { id }, tx)).ToList();
        return st;
    }

    private static Struct FromEdit(StructureEdit b, Dictionary<int, Comp> comps)
    {
        var basis = (Clean(b.Basis, 5) ?? "GROSS").ToUpperInvariant();
        if (basis is not ("GROSS" or "CTC")) throw Invalid("basis", "Worked from the gross or the CTC?");
        var st = new Struct { Basis = basis, Name = Clean(b.Name, 80) ?? "", Code = (Clean(b.Code, 12) ?? "").ToUpperInvariant() };
        var lines = b.Lines ?? new();
        if (lines.Count == 0) throw Invalid("lines", "Add the salary heads of the structure");
        if (lines.Select(l => l.ComponentId).Distinct().Count() != lines.Count) throw Invalid("lines", "A head is added twice");
        var i = 0;
        foreach (var l in lines)
        {
            if (!comps.TryGetValue(l.ComponentId, out var cp) || !cp.Active) throw Invalid("lines", "One of the heads is not in use");
            if (cp.CalcType == "MONTHLY") throw Invalid("lines", $"{cp.Name} is entered each month; it is not part of a structure");
            var calc = (Clean(l.CalcType, 8) ?? cp.CalcType).ToUpperInvariant();
            if (!LineCalcs.Contains(calc)) throw Invalid("lines", $"{cp.Name}: choose how it is worked out");
            if (calc == "BALANCE" && cp.Kind != "EARN") throw Invalid("lines", $"{cp.Name}: only an earning can take the balance");
            var v = l.Value ?? 0;
            if (v < 0 || (calc == "PCT" && v > 100)) throw Invalid("lines", $"{cp.Name}: check the amount or %");
            var bc = calc == "PCT" ? (Clean(l.BaseCode, 10) ?? "GROSS").ToUpperInvariant() : null;
            if (bc is not null && bc != "GROSS" && bc != "CTC" && !lines.Any(x => comps.TryGetValue(x.ComponentId, out var y) && y.Code == bc)) throw Invalid("lines", $"{cp.Name}: {bc} is not a head of this structure");
            var f = calc == "FORMULA" ? Clean(l.Formula, 300) : null;
            if (calc == "FORMULA") Formula(f, cp);
            st.Lines.Add(new SLine { ComponentId = l.ComponentId, CalcType = calc, Value = calc is "FIXED" or "PCT" ? v : 0, BaseCode = bc, Formula = f, SortOrder = ++i * 10 });
        }
        if (st.Lines.Count(l => l.CalcType == "BALANCE") > 1) throw Invalid("lines", "Only one head can take the balance of the gross");
        if (!st.Lines.Any(l => comps[l.ComponentId].Kind == "EARN")) throw Invalid("lines", "Add at least one earning");
        return st;
    }

    // ================================================================== structures

    public async Task<object> StructuresAsync(HrCaller w)
    {
        NeedView(w);
        await using var c = await _db.OpenAsync();
        var list = await c.QueryAsync(@"SELECT s.StructureId AS id, s.Code AS code, s.Name AS name, s.Basis AS basis, s.Description AS description, s.IsActive AS active,
                (SELECT COUNT(*) FROM hr.EmpPay p JOIN hr.Employee e ON e.EmployeeId = p.EmployeeId
                  WHERE e.IsActive = 1 AND p.StructureId = s.StructureId AND p.EffectiveFrom = (SELECT MAX(x.EffectiveFrom) FROM hr.EmpPay x WHERE x.EmployeeId = p.EmployeeId)) AS employees
              FROM hr.PayStructure s WHERE s.FacilityId = @f ORDER BY s.IsActive DESC, s.Name", new { f = w.FacilityId });
        var lines = (await c.QueryAsync(@"SELECT l.StructureId AS structureId, l.ComponentId AS componentId, l.CalcType AS calcType, l.Value AS value, l.BaseCode AS baseCode, l.Formula AS formula
              FROM hr.PayStructureLine l JOIN hr.PayStructure s ON s.StructureId = l.StructureId WHERE s.FacilityId = @f ORDER BY l.SortOrder", new { f = w.FacilityId })).ToList();
        return list.Select(s => new { s.id, s.code, s.name, s.basis, s.description, s.active, s.employees, lines = lines.Where(l => (int)l.structureId == (int)s.id) });
    }

    public async Task<object> SaveStructureAsync(HrCaller w, int? id, StructureEdit b)
    {
        NeedManage(w);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var comps = (await CompsAsync(c, w.FacilityId, tx)).ToDictionary(x => x.Id);
        var st = FromEdit(b, comps);
        if (st.Name.Length == 0) throw Invalid("name", "Name the structure");
        if (st.Code.Length == 0 || st.Code.Any(ch => !(char.IsAsciiLetterUpper(ch) || char.IsAsciiDigit(ch) || ch == '_'))) throw Invalid("code", "Give a short code: letters, digits and _ (for example NURSE)");
        var s = await SettingAsync(c, w.FacilityId, tx);
        Work(st, comps, st.Basis == "CTC" ? 50000 : 40000, s, true);   // the rules must work out for an ordinary amount
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.PayStructure WHERE FacilityId = @f AND Code = @code AND StructureId <> ISNULL(@id, 0)", new { f = w.FacilityId, code = st.Code, id }, tx) > 0)
            throw Invalid("code", "Another structure has this code");
        var p = new { f = w.FacilityId, id, st.Code, st.Name, st.Basis, d = Clean(b.Description, 300), act = b.Active ?? true, u = w.Username };
        if (id is not null)
        {
            if (await c.ExecuteAsync("UPDATE hr.PayStructure SET Code = @Code, Name = @Name, Basis = @Basis, Description = @d, IsActive = @act, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE StructureId = @id AND FacilityId = @f", p, tx) == 0)
                throw new NotFound("Structure not found");
            await c.ExecuteAsync("DELETE hr.PayStructureLine WHERE StructureId = @id", new { id }, tx);
        }
        else id = await c.ExecuteScalarAsync<int>("INSERT hr.PayStructure (FacilityId, Code, Name, Basis, Description, IsActive, CreatedBy) OUTPUT INSERTED.StructureId VALUES (@f, @Code, @Name, @Basis, @d, @act, @u)", p, tx);
        await c.ExecuteAsync("INSERT hr.PayStructureLine (StructureId, ComponentId, CalcType, Value, BaseCode, Formula, SortOrder) VALUES (@id, @ComponentId, @CalcType, @Value, @BaseCode, @Formula, @SortOrder)",
            st.Lines.Select(l => new { id, l.ComponentId, l.CalcType, l.Value, l.BaseCode, l.Formula, l.SortOrder }), tx);
        await tx.CommitAsync();
        return new { id };
    }

    private static object Show(Calc r) => new
    {
        gross = r.Gross, ctc = r.Ctc, employerPf = r.EmployerPf, employerEsi = r.EmployerEsi, employerHeads = r.EmployerHeads, employeePf = r.EmployeePf, employeeEsi = r.EmployeeEsi,
        deductions = r.Deductions, net = r.Net,
        lines = r.Lines.Select(x => new { componentId = x.C.Id, code = x.C.Code, name = x.C.Name, kind = x.C.Kind, amount = x.Amount })
    };

    public async Task<object> PreviewAsync(HrCaller w, StructurePreview b)
    {
        NeedView(w);
        await using var c = await _db.OpenAsync();
        var comps = (await CompsAsync(c, w.FacilityId)).ToDictionary(x => x.Id);
        var st = b.Draft is not null ? FromEdit(b.Draft, comps) : b.StructureId is { } sid ? await StructAsync(c, w.FacilityId, sid) ?? throw new NotFound("Structure not found") : throw Invalid("structureId", "Choose the structure");
        return Show(Work(st, comps, b.Amount ?? 0, await SettingAsync(c, w.FacilityId), b.PfApplicable ?? true));
    }

    // ================================================================== assigning

    public async Task<object> PickAsync(HrCaller w, int? departmentId, string? category, string? designation, string? type, int? structureId, string? q)
    {
        NeedView(w);
        await using var c = await _db.OpenAsync();
        var t = Clean(q, 60);
        return await c.QueryAsync($@"
            SELECT e.EmployeeId AS id, e.EmpCode AS code, {EmpName} AS name, d.Name AS department, dg.Name AS designation, e.StaffCategoryCode AS category, e.EmploymentTypeCode AS type,
                   sp.EffectiveFrom AS effectiveFrom, sp.MonthlyGross AS gross, sp.MonthlyCtc AS ctc, sp.Basis AS basis, sp.BasisAmount AS basisAmount, sp.StructureId AS structureId, ps.Name AS structure
              FROM hr.Employee e LEFT JOIN core.Department d ON d.DepartmentId = e.DepartmentId
              LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = e.DesignationCode
              OUTER APPLY (SELECT TOP 1 x.EffectiveFrom, x.MonthlyGross, x.MonthlyCtc, x.Basis, x.BasisAmount, x.StructureId FROM hr.EmpPay x WHERE x.EmployeeId = e.EmployeeId ORDER BY x.EffectiveFrom DESC) sp
              LEFT JOIN hr.PayStructure ps ON ps.StructureId = sp.StructureId
             WHERE e.FacilityId = @f AND e.IsActive = 1 AND (@dep IS NULL OR e.DepartmentId = @dep) AND (@cat IS NULL OR e.StaffCategoryCode = @cat)
               AND (@des IS NULL OR e.DesignationCode = @des) AND (@typ IS NULL OR e.EmploymentTypeCode = @typ)
               AND (@sid IS NULL OR (@sid = 0 AND sp.StructureId IS NULL) OR sp.StructureId = @sid)
               AND (@t IS NULL OR e.EmpCode LIKE @t + '%' OR {EmpName} LIKE '%' + @t + '%')
             ORDER BY d.Name, {EmpName}", new { f = w.FacilityId, dep = departmentId, cat = Clean(category, 20), des = Clean(designation, 20), typ = Clean(type, 20), sid = structureId, t });
    }

    private sealed class Cur { public int Id { get; set; } public string Code { get; set; } = ""; public string Name { get; set; } = ""; public DateTime? Doj { get; set; } public int? PayId { get; set; } public decimal? Gross { get; set; } public decimal? BasisAmount { get; set; } public int? StructureId { get; set; } public bool? Pf { get; set; } }

    private static async Task<Dictionary<int, Cur>> CurrentAsync(SqlConnection c, System.Data.IDbTransaction tx, int fac, IEnumerable<int> ids) =>
        (await c.QueryAsync<Cur>(@"SELECT e.EmployeeId AS Id, e.EmpCode AS Code, CONCAT_WS(' ', e.FirstName, e.MiddleName, e.LastName) AS Name, e.DateOfJoining AS Doj,
                sp.EmpPayId AS PayId, sp.MonthlyGross AS Gross, sp.BasisAmount, sp.StructureId, pp.PfApplicable AS Pf
              FROM hr.Employee e LEFT JOIN hr.EmpPayProfile pp ON pp.EmployeeId = e.EmployeeId
              OUTER APPLY (SELECT TOP 1 x.EmpPayId, x.MonthlyGross, x.BasisAmount, x.StructureId FROM hr.EmpPay x WHERE x.EmployeeId = e.EmployeeId ORDER BY x.EffectiveFrom DESC) sp
             WHERE e.FacilityId = @fac AND e.IsActive = 1 AND e.EmployeeId IN (SELECT value FROM OPENJSON(@j))", new { fac, j = System.Text.Json.JsonSerializer.Serialize(ids.Distinct()) }, tx)).ToDictionary(x => x.Id);

    private sealed record Plan(int EmployeeId, string Code, string Name, DateOnly From, Struct? St, decimal? Amount, decimal? OldGross, Calc? R, string? Error, List<(int Comp, decimal Amount)>? Manual = null);

    /// <summary>Saves the salaries planned. Returns the rows with what was saved or why not.</summary>
    private async Task<object> ApplyAsync(SqlConnection c, SqlTransaction tx, HrCaller w, List<Plan> plans, string? note, bool save)
    {
        var ok = plans.Where(p => p.Error is null).ToList();
        if (save && ok.Count > 0)
        {
            foreach (var p in ok)
            {
                var d = p.From.ToDateTime(TimeOnly.MinValue);
                var old = await c.ExecuteScalarAsync<int?>("SELECT EmpPayId FROM hr.EmpPay WHERE EmployeeId = @e AND EffectiveFrom = @d", new { e = p.EmployeeId, d }, tx);
                if (old is { } oid) await c.ExecuteAsync("DELETE hr.EmpPayLine WHERE EmpPayId = @oid; DELETE hr.EmpPay WHERE EmpPayId = @oid;", new { oid }, tx);
                var lines = p.R is not null ? p.R.Lines.Where(x => x.Amount > 0).Select(x => (x.C.Id, x.Amount)).ToList() : p.Manual!;
                var id = await c.ExecuteScalarAsync<int>(@"INSERT hr.EmpPay (EmployeeId, EffectiveFrom, MonthlyGross, Note, StructureId, Basis, BasisAmount, MonthlyCtc, CreatedBy)
                    OUTPUT INSERTED.EmpPayId VALUES (@e, @d, @g, @note, @sid, @basis, @amt, @ctc, @u)",
                    new { e = p.EmployeeId, d, g = p.R?.Gross ?? p.Amount, note = Clean(note, 200), sid = p.St?.Id, basis = p.St?.Basis, amt = p.St is null ? null : p.Amount, ctc = p.R?.Ctc, u = w.Username }, tx);
                await c.ExecuteAsync("INSERT hr.EmpPayLine (EmpPayId, ComponentId, Amount) VALUES (@id, @c, @a)", lines.Select(l => new { id, c = l.Item1, a = l.Item2 }), tx);
                await c.ExecuteAsync("IF NOT EXISTS (SELECT 1 FROM hr.EmpPayProfile WHERE EmployeeId = @e) INSERT hr.EmpPayProfile (EmployeeId, PayMode, UpdatedBy) VALUES (@e, 'BANK', @u)", new { e = p.EmployeeId, u = w.Username }, tx);
            }
            await tx.CommitAsync();
        }
        return new
        {
            saved = save ? ok.Count : 0, ready = ok.Count, errors = plans.Count - ok.Count,
            rows = plans.Select(p => new
            {
                employeeId = p.EmployeeId, code = p.Code, name = p.Name, effectiveFrom = p.From, structure = p.St?.Name, amount = p.Amount, oldGross = p.OldGross,
                gross = p.R?.Gross ?? (p.Manual is null ? null : p.Amount), ctc = p.R?.Ctc, net = p.R?.Net, error = p.Error
            })
        };
    }

    private static string? DateError(DateOnly from, Cur e)
    {
        if (e.Doj is { } dj && from < DateOnly.FromDateTime(dj)) return "Before the date of joining";
        if (from > TodayIst.AddMonths(6)) return "More than six months ahead";
        if (from < TodayIst.AddMonths(-24)) return "More than two years back";
        return null;
    }

    public async Task<object> AssignAsync(HrCaller w, AssignBulk b)
    {
        NeedManage(w);
        var rows = b.Rows ?? new();
        if (rows.Count == 0) throw Invalid("rows", "Choose the employees");
        if (rows.Count > 2000) throw Invalid("rows", "At most 2,000 employees at a time");
        var mode = (Clean(b.AmountMode, 6) ?? "KEEP").ToUpperInvariant();
        if (mode is not ("KEEP" or "SAME" or "EACH")) throw Invalid("amountMode", "Choose the amount");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var comps = (await CompsAsync(c, w.FacilityId, tx)).ToDictionary(x => x.Id);
        var s = await SettingAsync(c, w.FacilityId, tx);
        var cur = await CurrentAsync(c, tx, w.FacilityId, rows.Select(r => r.EmployeeId));
        var cache = new Dictionary<int, Struct?>();
        async Task<Struct?> St(int id) { if (!cache.TryGetValue(id, out var x)) cache[id] = x = await StructAsync(c, w.FacilityId, id, tx); return x; }
        var plans = new List<Plan>();
        foreach (var r in rows)
        {
            if (!cur.TryGetValue(r.EmployeeId, out var e)) { plans.Add(new Plan(r.EmployeeId, "", "", TodayIst, null, null, null, null, "Employee not found")); continue; }
            var from = r.EffectiveFrom ?? b.EffectiveFrom ?? throw Invalid("effectiveFrom", "From which date?");
            var sid = r.StructureId ?? b.StructureId;
            var st = sid is { } x ? await St(x) : null;
            string? err = st is null ? "Choose the structure" : DateError(from, e);
            decimal? amt = mode == "SAME" ? b.Amount : mode == "EACH" ? r.Amount : (st is not null && e.StructureId is { } os && (await St(os))?.Basis == st.Basis ? e.BasisAmount : null) ?? (st?.Basis == "GROSS" ? e.Gross : null);
            if (err is null && amt is null) err = mode == "KEEP" ? (st!.Basis == "CTC" ? "No CTC yet: enter it" : "No salary yet: enter the gross") : "Enter the amount";
            Calc? res = null;
            if (err is null)
                try { res = Work(st!, comps, amt!.Value, s, e.Pf ?? true); }
                catch (ValidationFailed v) { err = v.Errors.Values.First().First(); }
            plans.Add(new Plan(e.Id, e.Code, e.Name, from, st, amt, e.Gross, res, err));
        }
        return await ApplyAsync(c, tx, w, plans, b.Note, b.Save ?? false);
    }

    /// <summary>Rows from an Excel sheet: employee code, structure (code or name), the monthly gross or CTC, from date.</summary>
    public async Task<object> UploadAsync(HrCaller w, UploadBulk b)
    {
        NeedManage(w);
        var rows = b.Rows ?? new();
        if (rows.Count == 0) throw Invalid("rows", "The sheet has no rows");
        if (rows.Count > 2000) throw Invalid("rows", "At most 2,000 rows at a time");
        await using var c = await _db.OpenAsync();
        var ids = (await c.QueryAsync<(string Code, int Id)>("SELECT EmpCode, EmployeeId FROM hr.Employee WHERE FacilityId = @f AND IsActive = 1", new { f = w.FacilityId })).ToDictionary(x => x.Code.ToUpperInvariant(), x => x.Id);
        var sts = (await c.QueryAsync<(int Id, string Code, string Name)>("SELECT StructureId, Code, Name FROM hr.PayStructure WHERE FacilityId = @f AND IsActive = 1", new { f = w.FacilityId })).ToList();
        var assign = new List<AssignRow>(); var bad = new List<object>();
        foreach (var r in rows)
        {
            var code = (r.EmpCode ?? "").Trim().ToUpperInvariant();
            var sn = (r.Structure ?? "").Trim();
            var st = sts.FirstOrDefault(x => x.Code.Equals(sn, StringComparison.OrdinalIgnoreCase) || x.Name.Equals(sn, StringComparison.OrdinalIgnoreCase));
            string? err = !ids.ContainsKey(code) ? "No active employee with this code" : st.Id == 0 ? "No structure with this code or name" : r.Amount is not > 0 ? "No amount" : r.EffectiveFrom is null ? "No date" : null;
            if (err is not null) bad.Add(new { code = r.EmpCode, structure = r.Structure, amount = r.Amount, effectiveFrom = r.EffectiveFrom, error = err });
            else assign.Add(new AssignRow(ids[code], r.Amount, st.Id, r.EffectiveFrom));
        }
        if (assign.Count == 0) return new { saved = 0, ready = 0, errors = bad.Count, rows = Array.Empty<object>(), bad };
        dynamic res = await AssignAsync(w, new AssignBulk(null, null, "EACH", null, assign, b.Note, (b.Save ?? false) && bad.Count == 0));
        return new { saved = (int)res.saved, ready = (int)res.ready, errors = (int)res.errors + bad.Count, rows = res.rows, bad };
    }

    /// <summary>Raises salaries by a %, or by the increment % given in a finished appraisal. A date in a month already paid gives arrears in the next payroll.</summary>
    public async Task<object> ReviseAsync(HrCaller w, RevisionBulk b)
    {
        NeedManage(w);
        var from = b.EffectiveFrom ?? throw Invalid("effectiveFrom", "From which date?");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        Dictionary<int, decimal> pct;
        if (b.CycleId is { } cy)
        {
            pct = (await c.QueryAsync<(int Emp, decimal Pct)>(@"SELECT a.EmployeeId, a.IncrementPct FROM hr.Appraisal a JOIN hr.AppraisalCycle y ON y.CycleId = a.CycleId
                  WHERE a.CycleId = @cy AND y.FacilityId = @f AND a.Status = 'DONE' AND a.Recommendation = 'INCREMENT' AND a.IncrementPct > 0", new { cy, f = w.FacilityId }, tx)).ToDictionary(x => x.Emp, x => x.Pct);
            if (b.EmployeeIds is { Count: > 0 } only) pct = pct.Where(x => only.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Value);
            if (pct.Count == 0) throw Invalid("cycleId", "No finished appraisal with an increment in this appraisal");
        }
        else
        {
            if (b.Pct is not (> 0 and <= 200)) throw Invalid("pct", "Enter the increase in %");
            if (b.EmployeeIds is not { Count: > 0 } ids) throw Invalid("employeeIds", "Choose the employees");
            pct = ids.Distinct().ToDictionary(x => x, _ => b.Pct!.Value);
        }
        var comps = (await CompsAsync(c, w.FacilityId, tx)).ToDictionary(x => x.Id);
        var s = await SettingAsync(c, w.FacilityId, tx);
        var cur = await CurrentAsync(c, tx, w.FacilityId, pct.Keys);
        var plans = new List<Plan>();
        foreach (var (emp, p) in pct)
        {
            if (!cur.TryGetValue(emp, out var e)) continue;
            var err = DateError(from, e);
            if (e.PayId is null) { plans.Add(new Plan(e.Id, e.Code, e.Name, from, null, null, null, null, "No salary yet")); continue; }
            var st = e.StructureId is { } sid ? await StructAsync(c, w.FacilityId, sid, tx) : null;
            if (st is not null && e.BasisAmount is { } ba)
            {
                var amt = R0(ba * (1 + p / 100));
                Calc? r = null;
                if (err is null) try { r = Work(st, comps, amt, s, e.Pf ?? true); } catch (ValidationFailed v) { err = v.Errors.Values.First().First(); }
                plans.Add(new Plan(e.Id, e.Code, e.Name, from, st, amt, e.Gross, r, err));
            }
            else
            {   // salary entered by hand: every head goes up by the same %
                var lines = (await c.QueryAsync<(int Comp, decimal Amount)>("SELECT ComponentId, Amount FROM hr.EmpPayLine WHERE EmpPayId = @id", new { id = e.PayId }, tx))
                    .Select(l => (l.Comp, R0(l.Amount * (1 + p / 100)))).ToList();
                var g = lines.Where(l => comps.TryGetValue(l.Comp, out var cp) && cp.Kind == "EARN").Sum(l => l.Item2);
                plans.Add(new Plan(e.Id, e.Code, e.Name, from, null, g, e.Gross, null, err, lines));
            }
        }
        return await ApplyAsync(c, tx, w, plans, b.Note ?? (b.CycleId is null ? $"Increase {b.Pct:0.##}%" : "Increment from the appraisal"), b.Save ?? false);
    }

    // ================================================================== heads entered each month

    public async Task<object> MonthlyAsync(HrCaller w, int runId)
    {
        NeedView(w);
        await using var c = await _db.OpenAsync();
        var r = await RunRowAsync(c, null, runId, w.FacilityId);
        var heads = (await CompsAsync(c, w.FacilityId)).Where(x => x.CalcType == "MONTHLY" && x.Active).Select(x => new { id = x.Id, code = x.Code, name = x.Name, kind = x.Kind });
        var entries = await c.QueryAsync("SELECT EmployeeId AS employeeId, ComponentId AS componentId, Amount AS amount FROM hr.PayAdjust WHERE RunId = @runId AND ComponentId IS NOT NULL", new { runId });
        var emps = await c.QueryAsync("SELECT EmployeeId AS id, EmpCode AS code, Name AS name, Department AS department FROM hr.PaySlip WHERE RunId = @runId ORDER BY Department, Name", new { runId });
        return new { status = r.Status, month = DateOnly.FromDateTime(r.Month), heads, entries, employees = emps };
    }

    /// <summary>Replaces the amounts of the monthly heads given (an empty amount removes it) and works those slips out again.</summary>
    public async Task<object> SaveMonthlyAsync(HrCaller w, int runId, MonthlySave b)
    {
        NeedManage(w);
        var list = b.Entries ?? new();
        if (list.Count == 0) throw Invalid("entries", "Nothing to save");
        if (list.Any(x => x.Amount is < 0 or > 10_000_000)) throw Invalid("entries", "Check the amounts");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var r = await RunRowAsync(c, tx, runId, w.FacilityId);
        if (r.Status != "DRAFT") throw new OpdConflict("The payroll is locked. Unlock it first.");
        var comps = (await CompsAsync(c, w.FacilityId, tx)).Where(x => x.CalcType == "MONTHLY").ToDictionary(x => x.Id);
        if (list.Any(x => !comps.ContainsKey(x.ComponentId))) throw Invalid("entries", "One of the heads is not entered monthly");
        var inRun = (await c.QueryAsync<int>("SELECT EmployeeId FROM hr.PaySlip WHERE RunId = @runId", new { runId }, tx)).ToHashSet();
        if (list.Any(x => !inRun.Contains(x.EmployeeId))) throw Invalid("entries", "One of the employees is not in this payroll");
        foreach (var x in list)
        {
            var cp = comps[x.ComponentId];
            await c.ExecuteAsync("DELETE hr.PayAdjust WHERE RunId = @runId AND EmployeeId = @e AND ComponentId = @cid", new { runId, e = x.EmployeeId, cid = x.ComponentId }, tx);
            if (x.Amount is > 0)
                await c.ExecuteAsync("INSERT hr.PayAdjust (RunId, EmployeeId, Kind, Name, Amount, Taxable, ComponentId, CreatedBy) VALUES (@runId, @e, @k, @n, @a, @t, @cid, @u)",
                    new { runId, e = x.EmployeeId, k = cp.Kind == "DED" ? "DED" : "EARN", n = cp.Name, a = x.Amount, t = cp.Taxable, cid = x.ComponentId, u = w.Username }, tx);
        }
        var n = await ComputeAsync(c, tx, runId, w.FacilityId, list.Select(x => x.EmployeeId).Distinct().ToList());
        await tx.CommitAsync();
        return new { employees = n };
    }
}
