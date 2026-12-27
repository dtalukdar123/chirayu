using System.Data;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Hr;

public sealed record PaySettingEdit(decimal? PfRate, decimal? EpsRate, decimal? PfCeiling, bool? PfOnCeiling, decimal? EsiEeRate, decimal? EsiErRate, decimal? EsiLimit, string? DaysBasis);
public sealed record PayComponentEdit(string? Name, string? Kind, string? CalcType, decimal? DefaultValue, bool? Taxable, bool? PfWage, bool? EsiWage, bool? Prorate, int? SortOrder, bool? Active,
    string? Code = null, string? BaseCode = null, string? Formula = null, bool? InCtc = null);
public sealed record PayProfileEdit(bool? PfApplicable, string? Uan, string? PfNo, string? EsiNo, string? Pan, string? PayMode, string? BankName, string? Ifsc, string? AccountNo, decimal? TdsMonthly);
public sealed record SalaryLineEdit(int ComponentId, decimal Amount);
public sealed record SalaryEdit(DateOnly? EffectiveFrom, decimal? MonthlyGross, List<SalaryLineEdit>? Lines, string? Note, int? StructureId = null, decimal? Amount = null);

/// <summary>
/// HRMS part 3 — payroll (change 101). Salary heads and each employee's salary (this file); the monthly payroll run, payslips
/// and the PF / ESI / TDS statements (PayrollService.Run.cs); loans, advances and reimbursement claims (PayrollService.Money.cs).
/// hr.payroll.manage changes; hr.payroll.view sees. Employees see their own payslips and claim reimbursements.
/// </summary>
public sealed partial class PayrollService
{
    private readonly Db _db;
    public PayrollService(Db db) { _db = db; }

    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static DateOnly TodayIst => DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330));
    private static ValidationFailed Invalid(string field, string msg) => new(new() { [field] = new[] { msg } });
    private static string Fy(DateOnly d) { var y = d.Month >= 4 ? d.Year : d.Year - 1; return $"{y}-{(y + 1) % 100:D2}"; }
    private static bool Manage(HrCaller w) => w.Can("hr.payroll.manage");
    private static bool View(HrCaller w) => Manage(w) || w.Can("hr.payroll.view");
    private static void NeedManage(HrCaller w) { if (!Manage(w)) throw new Forbidden("Only payroll can do this"); }
    private static void NeedView(HrCaller w) { if (!View(w)) throw new Forbidden("Only payroll can see salaries"); }
    private static decimal R0(decimal x) => Math.Round(x, 0, MidpointRounding.AwayFromZero);
    private const string EmpName = "CONCAT_WS(' ', e.FirstName, e.MiddleName, e.LastName)";

    private static async Task<string> NextAsync(SqlConnection c, SqlTransaction tx, string kind, string prefix)
    {
        var period = Fy(TodayIst);
        var dp = new DynamicParameters();
        dp.Add("@Kind", kind); dp.Add("@Period", period); dp.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
        await c.ExecuteAsync("fx.usp_NextNumber", dp, tx, commandType: CommandType.StoredProcedure);
        return $"{prefix}/{period}/{dp.Get<int>("@Number"):D4}";
    }
    private static Task<int?> MeAsync(SqlConnection c, HrCaller w, IDbTransaction? tx = null) =>
        c.ExecuteScalarAsync<int?>("SELECT u.EmployeeId FROM sec.AppUser u JOIN hr.Employee e ON e.EmployeeId = u.EmployeeId WHERE u.Username = @u AND e.FacilityId = @f", new { u = w.Username, f = w.FacilityId }, tx);

    internal sealed class PaySet
    {
        public decimal PfRate { get; set; } = 12; public decimal EpsRate { get; set; } = 8.33m; public decimal PfCeiling { get; set; } = 15000; public bool PfOnCeiling { get; set; } = true;
        public decimal EsiEeRate { get; set; } = 0.75m; public decimal EsiErRate { get; set; } = 3.25m; public decimal EsiLimit { get; set; } = 21000; public string DaysBasis { get; set; } = "ACTUAL";
    }
    private static async Task<PaySet> SettingAsync(SqlConnection c, int fac, IDbTransaction? tx = null) =>
        await c.QuerySingleOrDefaultAsync<PaySet>("SELECT PfRate, EpsRate, PfCeiling, PfOnCeiling, EsiEeRate, EsiErRate, EsiLimit, DaysBasis FROM hr.PaySetting WHERE FacilityId = @fac", new { fac }, tx) ?? new PaySet();

    internal sealed class Comp
    {
        public int Id { get; set; } public string Code { get; set; } = ""; public string Name { get; set; } = ""; public string Kind { get; set; } = ""; public string CalcType { get; set; } = "";
        public decimal DefaultValue { get; set; } public bool Taxable { get; set; } public bool PfWage { get; set; } public bool EsiWage { get; set; } public bool Prorate { get; set; } public int SortOrder { get; set; } public bool Active { get; set; }
        public string? BaseCode { get; set; } public string? Formula { get; set; } public bool InCtc { get; set; } = true;
    }
    private const string CompSql = @"SELECT ComponentId AS Id, Code, Name, Kind, CalcType, DefaultValue, Taxable, PfWage, EsiWage, Prorate, SortOrder, IsActive AS Active, BaseCode, Formula, InCtc FROM hr.PayComponent";
    private static async Task<List<Comp>> CompsAsync(SqlConnection c, int fac, IDbTransaction? tx = null) =>
        (await c.QueryAsync<Comp>(CompSql + " WHERE FacilityId = @fac ORDER BY SortOrder, ComponentId", new { fac }, tx)).ToList();

    // ================================================================== set-up

    public async Task<object> SetupAsync(HrCaller w)
    {
        await using var c = await _db.OpenAsync();
        var me = await MeAsync(c, w);
        return new
        {
            can = new { manage = Manage(w), view = View(w) }, me,
            settings = View(w) ? await SettingAsync(c, w.FacilityId) : null,
            components = View(w) ? await CompsAsync(c, w.FacilityId) : new List<Comp>(),
            structures = View(w) ? await c.QueryAsync("SELECT StructureId AS id, Code AS code, Name AS name, Basis AS basis, IsActive AS active FROM hr.PayStructure WHERE FacilityId = @f ORDER BY Name", new { f = w.FacilityId }) : Enumerable.Empty<object>(),
            cycles = Manage(w) ? await c.QueryAsync(@"SELECT y.CycleId AS id, y.Name AS name, (SELECT COUNT(*) FROM hr.Appraisal a WHERE a.CycleId = y.CycleId AND a.Status = 'DONE' AND a.Recommendation = 'INCREMENT' AND a.IncrementPct > 0) AS increments
                FROM hr.AppraisalCycle y WHERE y.FacilityId = @f ORDER BY y.PeriodTo DESC", new { f = w.FacilityId }) : Enumerable.Empty<object>(),
            designations = View(w) ? await c.QueryAsync("SELECT Code AS code, Name AS name FROM core.LookupValue WHERE TypeCode = 'DESIGNATION' AND IsActive = 1 ORDER BY SortOrder, Name") : Enumerable.Empty<object>(),
            departments = await c.QueryAsync("SELECT DepartmentId AS id, Name AS name FROM core.Department WHERE FacilityId = @f AND IsActive = 1 ORDER BY Name", new { f = w.FacilityId }),
            today = TodayIst
        };
    }

    public async Task SaveSettingsAsync(HrCaller w, PaySettingEdit b)
    {
        NeedManage(w);
        var s = new PaySet
        {
            PfRate = b.PfRate ?? 12, EpsRate = b.EpsRate ?? 8.33m, PfCeiling = b.PfCeiling ?? 15000, PfOnCeiling = b.PfOnCeiling ?? true,
            EsiEeRate = b.EsiEeRate ?? 0.75m, EsiErRate = b.EsiErRate ?? 3.25m, EsiLimit = b.EsiLimit ?? 21000, DaysBasis = (Clean(b.DaysBasis, 7) ?? "ACTUAL").ToUpperInvariant()
        };
        if (s.PfRate is < 0 or > 20 || s.EpsRate < 0 || s.EpsRate > s.PfRate || s.EsiEeRate is < 0 or > 5 || s.EsiErRate is < 0 or > 10) throw Invalid("pfRate", "Check the rates");
        if (s.PfCeiling <= 0 || s.EsiLimit <= 0) throw Invalid("pfCeiling", "Check the wage limits");
        if (s.DaysBasis is not ("ACTUAL" or "FIXED30")) throw Invalid("daysBasis", "Choose how days are counted");
        await using var c = await _db.OpenAsync();
        await c.ExecuteAsync(@"MERGE hr.PaySetting AS t USING (SELECT @f AS FacilityId) x ON t.FacilityId = x.FacilityId
            WHEN MATCHED THEN UPDATE SET PfRate = @PfRate, EpsRate = @EpsRate, PfCeiling = @PfCeiling, PfOnCeiling = @PfOnCeiling, EsiEeRate = @EsiEeRate, EsiErRate = @EsiErRate, EsiLimit = @EsiLimit,
                 DaysBasis = @DaysBasis, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
            WHEN NOT MATCHED THEN INSERT (FacilityId, PfRate, EpsRate, PfCeiling, PfOnCeiling, EsiEeRate, EsiErRate, EsiLimit, DaysBasis, UpdatedAt, UpdatedBy)
                 VALUES (@f, @PfRate, @EpsRate, @PfCeiling, @PfOnCeiling, @EsiEeRate, @EsiErRate, @EsiLimit, @DaysBasis, SYSUTCDATETIME(), @u);",
            new { f = w.FacilityId, s.PfRate, s.EpsRate, s.PfCeiling, s.PfOnCeiling, s.EsiEeRate, s.EsiErRate, s.EsiLimit, s.DaysBasis, u = w.Username });
    }

    private static readonly string[] CalcTypes = { "FIXED", "PCT", "FORMULA", "BALANCE", "MONTHLY" };
    public async Task<object> SaveComponentAsync(HrCaller w, int? id, PayComponentEdit b)
    {
        NeedManage(w);
        var name = Clean(b.Name, 60) ?? throw Invalid("name", "Name the salary head");
        var kind = (Clean(b.Kind, 4) ?? "EARN").ToUpperInvariant();
        if (kind is not ("EARN" or "DED" or "EMPR")) throw Invalid("kind", "Earning, deduction or employer contribution?");
        var calc = (Clean(b.CalcType, 10) ?? "FIXED").ToUpperInvariant();
        if (calc is "PCT_BASIC" or "PCT_GROSS") calc = "PCT";
        if (!CalcTypes.Contains(calc)) throw Invalid("calcType", "Choose how it is worked out");
        if (kind != "EARN" && calc is "BALANCE") throw Invalid("calcType", "Only an earning can take the balance of the gross");
        if (kind == "EMPR" && calc is "MONTHLY") throw Invalid("calcType", "An employer contribution is worked out, not entered each month");
        var val = b.DefaultValue ?? 0;
        if (val < 0 || (calc == "PCT" && val > 100)) throw Invalid("defaultValue", "Check the amount or %");
        var baseCode = calc == "PCT" ? (Clean(b.BaseCode, 10) ?? (b.CalcType?.ToUpperInvariant() == "PCT_BASIC" ? "BASIC" : "GROSS")).ToUpperInvariant() : null;
        var formula = calc == "FORMULA" ? Clean(b.Formula, 300) : null;
        if (calc == "FORMULA") { try { PayFormula.Parse(formula); } catch (PayFormula.Error x) { throw Invalid("formula", x.Message); } }
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var p = new { f = w.FacilityId, id, name, kind, calc, val, baseCode, formula, tax = b.Taxable ?? kind == "EARN", pf = kind == "EARN" && (b.PfWage ?? false), esi = kind == "EARN" && (b.EsiWage ?? true),
            pro = b.Prorate ?? true, sort = b.SortOrder ?? 100, act = b.Active ?? true, ctc = b.InCtc ?? true, u = w.Username };
        if (id is not null)
        {
            if (await c.ExecuteAsync(@"UPDATE hr.PayComponent SET Name = @name, Kind = @kind, CalcType = @calc, DefaultValue = @val, BaseCode = @baseCode, Formula = @formula, Taxable = @tax, PfWage = @pf, EsiWage = @esi,
                    Prorate = @pro, SortOrder = @sort, IsActive = @act, InCtc = @ctc WHERE ComponentId = @id AND FacilityId = @f", p, tx) == 0) throw new NotFound("Salary head not found");
        }
        else
        {
            var code = Clean(b.Code, 10)?.ToUpperInvariant();
            if (code is not null)
            {
                if (!char.IsAsciiLetterUpper(code[0]) || code.Any(ch => !(char.IsAsciiLetterUpper(ch) || char.IsAsciiDigit(ch) || ch == '_'))) throw Invalid("code", "The code has letters, digits and _, and starts with a letter (for example DA, NIGHT_ALW)");
                if (PayFormula.IsReserved(code)) throw Invalid("code", $"{code} cannot be a code");
                if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.PayComponent WHERE FacilityId = @f AND Code = @code", new { f = w.FacilityId, code }, tx) > 0) throw Invalid("code", "Another head has this code");
            }
            else
            {
                var n = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) + 1 FROM hr.PayComponent WITH (UPDLOCK, HOLDLOCK) WHERE FacilityId = @f", new { f = w.FacilityId }, tx);
                do { code = "PC" + n.ToString("D3"); n++; } while (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.PayComponent WHERE FacilityId = @f AND Code = @code", new { f = w.FacilityId, code }, tx) > 0);
            }
            id = await c.ExecuteScalarAsync<int>(@"INSERT hr.PayComponent (FacilityId, Code, Name, Kind, CalcType, DefaultValue, BaseCode, Formula, Taxable, PfWage, EsiWage, Prorate, SortOrder, IsActive, InCtc, CreatedBy)
                OUTPUT INSERTED.ComponentId VALUES (@f, @code, @name, @kind, @calc, @val, @baseCode, @formula, @tax, @pf, @esi, @pro, @sort, @act, @ctc, @u)",
                new { p.f, code, name, kind, calc, val, baseCode, formula, p.tax, p.pf, p.esi, p.pro, p.sort, p.act, p.ctc, u = w.Username }, tx);
        }
        await tx.CommitAsync();
        return new { id };
    }

    /// <summary>Splits a monthly gross into the active earning heads by their own rules (as one structure).</summary>
    private static List<(Comp C, decimal Amount)> Split(List<Comp> comps, decimal gross, PaySet? s = null)
    {
        var earn = comps.Where(x => x.Active && x.Kind == "EARN" && x.CalcType != "MONTHLY").ToList();
        var st = new Struct { Basis = "GROSS", Lines = earn.Select(x => new SLine { ComponentId = x.Id, CalcType = x.CalcType, Value = x.DefaultValue, BaseCode = x.BaseCode, Formula = x.Formula, SortOrder = x.SortOrder }).ToList() };
        var r = Evaluate(st, comps.ToDictionary(x => x.Id), gross, null, s ?? new PaySet(), false);
        return r.Lines;
    }

    public async Task<object> SplitAsync(HrCaller w, decimal gross)
    {
        NeedView(w);
        if (gross <= 0 || gross > 10_000_000) throw Invalid("gross", "Enter the monthly gross");
        await using var c = await _db.OpenAsync();
        return Split(await CompsAsync(c, w.FacilityId), gross).Select(x => new { componentId = x.C.Id, code = x.C.Code, name = x.C.Name, amount = x.Amount });
    }

    // ================================================================== employee salary

    public async Task<object> SalaryListAsync(HrCaller w, string? q, int? departmentId, string? show)
    {
        NeedView(w);
        await using var c = await _db.OpenAsync();
        var t = Clean(q, 60);
        return await c.QueryAsync($@"
            SELECT e.EmployeeId AS id, e.EmpCode AS code, {EmpName} AS name, d.Name AS department, dg.Name AS designation, e.DateOfJoining AS joined,
                   sp.EffectiveFrom AS effectiveFrom, sp.MonthlyGross AS gross, pp.PfApplicable AS pf, pp.PayMode AS payMode,
                   CASE WHEN pp.AccountNo IS NULL THEN 0 ELSE 1 END AS hasBank, pp.Uan AS uan, pp.Pan AS pan
              FROM hr.Employee e LEFT JOIN core.Department d ON d.DepartmentId = e.DepartmentId
              LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = e.DesignationCode
              LEFT JOIN hr.EmpPayProfile pp ON pp.EmployeeId = e.EmployeeId
              OUTER APPLY (SELECT TOP 1 x.EffectiveFrom, x.MonthlyGross FROM hr.EmpPay x WHERE x.EmployeeId = e.EmployeeId ORDER BY x.EffectiveFrom DESC) sp
             WHERE e.FacilityId = @f AND e.IsActive = 1 AND (@dep IS NULL OR e.DepartmentId = @dep)
               AND (@t IS NULL OR e.EmpCode LIKE @t + '%' OR {EmpName} LIKE '%' + @t + '%')
               AND (@show IS NULL OR (@show = 'NONE' AND sp.MonthlyGross IS NULL) OR (@show = 'NOBANK' AND ISNULL(pp.PayMode, 'BANK') = 'BANK' AND pp.AccountNo IS NULL))
             ORDER BY d.Name, {EmpName}", new { f = w.FacilityId, dep = departmentId, t, show = Clean(show, 6) });
    }

    public async Task<object> SalaryOneAsync(HrCaller w, int employeeId)
    {
        NeedView(w);
        await using var c = await _db.OpenAsync();
        dynamic? e = await c.QuerySingleOrDefaultAsync($@"SELECT e.EmployeeId AS id, e.EmpCode AS code, {EmpName} AS name, d.Name AS department, dg.Name AS designation, e.DateOfJoining AS joined, e.GenderCode AS gender
              FROM hr.Employee e LEFT JOIN core.Department d ON d.DepartmentId = e.DepartmentId LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = e.DesignationCode
             WHERE e.EmployeeId = @employeeId AND e.FacilityId = @f", new { employeeId, f = w.FacilityId });
        if (e == null) throw new NotFound("Employee not found");
        var profile = await c.QuerySingleOrDefaultAsync(@"SELECT PfApplicable AS pfApplicable, Uan AS uan, PfNo AS pfNo, EsiNo AS esiNo, Pan AS pan, PayMode AS payMode, BankName AS bankName, Ifsc AS ifsc,
                AccountNo AS accountNo, TdsMonthly AS tdsMonthly, UpdatedAt AS updatedAt, UpdatedBy AS updatedBy FROM hr.EmpPayProfile WHERE EmployeeId = @employeeId", new { employeeId });
        var pays = (await c.QueryAsync<(int Id, DateTime From, decimal Gross, string? Note, DateTime At, string By)>(
            "SELECT EmpPayId, EffectiveFrom, MonthlyGross, Note, CreatedAt, CreatedBy FROM hr.EmpPay WHERE EmployeeId = @employeeId ORDER BY EffectiveFrom DESC", new { employeeId })).ToList();
        var lines = (await c.QueryAsync<(int Pay, int Comp, decimal Amount)>("SELECT l.EmpPayId, l.ComponentId, l.Amount FROM hr.EmpPayLine l JOIN hr.EmpPay p ON p.EmpPayId = l.EmpPayId WHERE p.EmployeeId = @employeeId", new { employeeId })).ToLookup(x => x.Pay);
        var sinfo = (await c.QueryAsync<(int Pay, int? Sid, string? Sname, string? Basis, decimal? Amount, decimal? Ctc)>(@"SELECT p.EmpPayId, p.StructureId, s.Name, p.Basis, p.BasisAmount, p.MonthlyCtc
              FROM hr.EmpPay p LEFT JOIN hr.PayStructure s ON s.StructureId = p.StructureId WHERE p.EmployeeId = @employeeId", new { employeeId })).ToDictionary(x => x.Pay);
        return new
        {
            employee = e, profile,
            history = pays.Select(p => new { id = p.Id, effectiveFrom = DateOnly.FromDateTime(p.From), gross = p.Gross, note = p.Note, at = p.At, by = p.By, lines = lines[p.Id].Select(l => new { componentId = l.Comp, amount = l.Amount }),
                structureId = sinfo[p.Id].Sid, structure = sinfo[p.Id].Sname, basis = sinfo[p.Id].Basis, basisAmount = sinfo[p.Id].Amount, ctc = sinfo[p.Id].Ctc })
        };
    }

    public async Task SaveProfileAsync(HrCaller w, int employeeId, PayProfileEdit b)
    {
        NeedManage(w);
        var mode = (Clean(b.PayMode, 6) ?? "BANK").ToUpperInvariant();
        if (mode is not ("BANK" or "CHEQUE" or "CASH")) throw Invalid("payMode", "Choose how the salary is paid");
        string? Digits(string? s, int max, string f, string what) { var t = Clean(s, max + 4)?.Replace(" ", ""); if (t is null) return null; if (t.Length > max || !t.All(char.IsDigit)) throw Invalid(f, $"Check the {what}"); return t; }
        var uan = Digits(b.Uan, 12, "uan", "UAN (12 digits)"); if (uan is not null && uan.Length != 12) throw Invalid("uan", "The UAN has 12 digits");
        var esi = Digits(b.EsiNo, 17, "esiNo", "ESI number (10 or 17 digits)");
        var pan = Clean(b.Pan, 10)?.ToUpperInvariant();
        if (pan is not null && !System.Text.RegularExpressions.Regex.IsMatch(pan, "^[A-Z]{5}[0-9]{4}[A-Z]$")) throw Invalid("pan", "Check the PAN (for example ABCDE1234F)");
        var ifsc = Clean(b.Ifsc, 11)?.ToUpperInvariant();
        if (ifsc is not null && !System.Text.RegularExpressions.Regex.IsMatch(ifsc, "^[A-Z]{4}0[A-Z0-9]{6}$")) throw Invalid("ifsc", "Check the IFSC (11 characters, for example SBIN0001234)");
        var acc = Digits(b.AccountNo, 18, "accountNo", "account number");
        if (acc is not null && acc.Length < 6) throw Invalid("accountNo", "Check the account number");
        if (mode == "BANK" && (acc is null || ifsc is null)) throw Invalid("accountNo", "Enter the account number and IFSC for bank transfer");
        if (b.TdsMonthly is < 0 or > 1_000_000) throw Invalid("tdsMonthly", "Check the TDS");
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Employee WHERE EmployeeId = @employeeId AND FacilityId = @f", new { employeeId, f = w.FacilityId }) == 0) throw new NotFound("Employee not found");
        await c.ExecuteAsync(@"MERGE hr.EmpPayProfile AS t USING (SELECT @employeeId AS EmployeeId) s ON t.EmployeeId = s.EmployeeId
            WHEN MATCHED THEN UPDATE SET PfApplicable = @pf, Uan = @uan, PfNo = @pfNo, EsiNo = @esi, Pan = @pan, PayMode = @mode, BankName = @bank, Ifsc = @ifsc, AccountNo = @acc, TdsMonthly = @tds, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u
            WHEN NOT MATCHED THEN INSERT (EmployeeId, PfApplicable, Uan, PfNo, EsiNo, Pan, PayMode, BankName, Ifsc, AccountNo, TdsMonthly, UpdatedBy) VALUES (@employeeId, @pf, @uan, @pfNo, @esi, @pan, @mode, @bank, @ifsc, @acc, @tds, @u);",
            new { employeeId, pf = b.PfApplicable ?? true, uan, pfNo = Clean(b.PfNo, 30), esi, pan, mode, bank = Clean(b.BankName, 60), ifsc, acc, tds = b.TdsMonthly, u = w.Username });
    }

    public async Task<object> SaveSalaryAsync(HrCaller w, int employeeId, SalaryEdit b)
    {
        NeedManage(w);
        var from = b.EffectiveFrom ?? throw Invalid("effectiveFrom", "From which date?");
        if (b.StructureId is { } sid)
        {
            var res = await AssignAsync(w, new AssignBulk(sid, from, "EACH", null, new() { new AssignRow(employeeId, b.Amount ?? b.MonthlyGross) }, b.Note, true));
            dynamic d = res;
            if ((int)d.saved == 0) { foreach (var r in d.rows) throw Invalid("amount", (string)r.error); }
            return new { saved = true };
        }
        var gross = b.MonthlyGross ?? 0;
        if (gross <= 0 || gross > 10_000_000) throw Invalid("monthlyGross", "Enter the monthly gross");
        var lines = (b.Lines ?? new()).Where(l => l.Amount > 0).ToList();
        if (lines.Any(l => l.Amount < 0) || lines.Select(l => l.ComponentId).Distinct().Count() != lines.Count) throw Invalid("lines", "Check the salary heads");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var emp = await c.QuerySingleOrDefaultAsync<(int Id, DateTime? Doj)>("SELECT EmployeeId, DateOfJoining FROM hr.Employee WHERE EmployeeId = @employeeId AND FacilityId = @f", new { employeeId, f = w.FacilityId }, tx);
        if (emp.Id == 0) throw new NotFound("Employee not found");
        var comps = (await CompsAsync(c, w.FacilityId, tx)).ToDictionary(x => x.Id);
        if (lines.Count == 0) lines = Split(comps.Values.ToList(), gross).Where(x => x.Amount > 0).Select(x => new SalaryLineEdit(x.C.Id, x.Amount)).ToList();
        if (lines.Any(l => !comps.ContainsKey(l.ComponentId))) throw Invalid("lines", "One of the salary heads is not set up");
        var earn = lines.Where(l => comps[l.ComponentId].Kind == "EARN").Sum(l => l.Amount);
        if (Math.Abs(earn - gross) > 1) throw Invalid("lines", $"The earnings add up to ₹{earn:0.##}, not the gross ₹{gross:0.##}");
        if (emp.Doj is { } dj && from < DateOnly.FromDateTime(dj)) throw Invalid("effectiveFrom", "The date is before the date of joining");
        var old = await c.ExecuteScalarAsync<int?>("SELECT EmpPayId FROM hr.EmpPay WHERE EmployeeId = @employeeId AND EffectiveFrom = @d", new { employeeId, d = from.ToDateTime(TimeOnly.MinValue) }, tx);
        if (old is { } oid) { await c.ExecuteAsync("DELETE hr.EmpPayLine WHERE EmpPayId = @oid; DELETE hr.EmpPay WHERE EmpPayId = @oid;", new { oid }, tx); }
        var id = await c.ExecuteScalarAsync<int>("INSERT hr.EmpPay (EmployeeId, EffectiveFrom, MonthlyGross, Note, CreatedBy) OUTPUT INSERTED.EmpPayId VALUES (@employeeId, @d, @gross, @note, @u)",
            new { employeeId, d = from.ToDateTime(TimeOnly.MinValue), gross, note = Clean(b.Note, 200), u = w.Username }, tx);
        await c.ExecuteAsync("INSERT hr.EmpPayLine (EmpPayId, ComponentId, Amount) VALUES (@id, @ComponentId, @Amount)", lines.Select(l => new { id, l.ComponentId, l.Amount }), tx);
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.EmpPayProfile WHERE EmployeeId = @employeeId", new { employeeId }, tx) == 0)
            await c.ExecuteAsync("INSERT hr.EmpPayProfile (EmployeeId, PayMode, UpdatedBy) VALUES (@employeeId, 'BANK', @u)", new { employeeId, u = w.Username }, tx);
        await tx.CommitAsync();
        return new { id };
    }
}
