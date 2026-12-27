using System.Data;
using System.Globalization;
using Dapper;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Hr;

public sealed record PayRunCreate(string? Month, bool? UseAttendance);
public sealed record PayRunPaid(DateOnly? PaidOn, string? Reference);
public sealed record PayRunReason(string? Reason);
public sealed record PayAdjustEdit(int EmployeeId, string? Kind, string? Name, decimal? Amount, bool? Taxable);

public sealed partial class PayrollService
{
    private static DateOnly Month(string? s) =>
        DateOnly.TryParseExact((s ?? "").Trim() + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : throw Invalid("month", "Choose the month");

    private sealed class EmpRow
    {
        public int Id { get; set; } public string EmpCode { get; set; } = ""; public string Name { get; set; } = ""; public string? Designation { get; set; } public string? Department { get; set; }
        public DateTime? Doj { get; set; } public DateTime? Dol { get; set; } public int PayId { get; set; } public decimal Gross { get; set; } public DateTime PayFrom { get; set; }
        public bool? PfApplicable { get; set; } public string? Uan { get; set; } public string? EsiNo { get; set; } public string? Pan { get; set; } public string? PayMode { get; set; }
        public string? BankName { get; set; } public string? Ifsc { get; set; } public string? AccountNo { get; set; } public decimal? TdsMonthly { get; set; }
    }
    private sealed class Line { public string Kind = ""; public string Source = ""; public string Code = ""; public string Name = ""; public decimal Rate; public decimal Amount; public int? Ref; }

    /// <summary>Income tax for a year on the new regime (2025-26 slabs), with the standard deduction, the rebate up to ₹12 lakh and 4% cess. An estimate for monthly TDS.</summary>
    internal static decimal AnnualTax(decimal salary)
    {
        var income = salary - 75000;
        if (income <= 1_200_000) return 0;
        decimal tax = 0, lower = 0;
        foreach (var (upto, pct) in new (decimal, decimal)[] { (400000, 0), (800000, 5), (1200000, 10), (1600000, 15), (2000000, 20), (2400000, 25), (decimal.MaxValue, 30) })
        {
            if (income > lower) tax += (Math.Min(income, upto) - lower) * pct / 100;
            lower = upto;
        }
        return R0(tax * 1.04m);
    }

    /// <summary>Works out the slips of a draft run: for everyone, or only the employees given. Adjustments added by HR are kept.</summary>
    private async Task<int> ComputeAsync(SqlConnection c, SqlTransaction tx, int runId, int fac, IReadOnlyCollection<int>? only = null)
    {
        var run = await c.QuerySingleAsync<(DateTime Month, bool UseAtt)>("SELECT PayMonth, UseAttendance FROM hr.PayRun WHERE RunId = @runId", new { runId }, tx);
        var m = DateOnly.FromDateTime(run.Month); var end = m.AddMonths(1).AddDays(-1);
        var s = await SettingAsync(c, fac, tx);
        var cal = end.Day; var dim = s.DaysBasis == "FIXED30" ? 30 : cal;
        var comps = (await CompsAsync(c, fac, tx)).ToDictionary(x => x.Id);
        var p = new { fac, runId, from = m.ToDateTime(TimeOnly.MinValue), to = end.ToDateTime(TimeOnly.MinValue) };
        var onlyJson = only is null ? null : System.Text.Json.JsonSerializer.Serialize(only);
        var emps = (await c.QueryAsync<EmpRow>($@"
            SELECT e.EmployeeId AS Id, e.EmpCode, {EmpName} AS Name, dg.Name AS Designation, d.Name AS Department, e.DateOfJoining AS Doj, e.DateOfLeaving AS Dol,
                   sp.EmpPayId AS PayId, sp.MonthlyGross AS Gross, sp.EffectiveFrom AS PayFrom, pp.PfApplicable, pp.Uan, pp.EsiNo, pp.Pan, pp.PayMode, pp.BankName, pp.Ifsc, pp.AccountNo, pp.TdsMonthly
              FROM hr.Employee e LEFT JOIN core.Department d ON d.DepartmentId = e.DepartmentId
              LEFT JOIN core.LookupValue dg ON dg.TypeCode = 'DESIGNATION' AND dg.Code = e.DesignationCode
              LEFT JOIN hr.EmpPayProfile pp ON pp.EmployeeId = e.EmployeeId
              CROSS APPLY (SELECT TOP 1 x.EmpPayId, x.MonthlyGross, x.EffectiveFrom FROM hr.EmpPay x WHERE x.EmployeeId = e.EmployeeId AND x.EffectiveFrom <= @to ORDER BY x.EffectiveFrom DESC) sp
             WHERE e.FacilityId = @fac AND (e.IsActive = 1 OR e.DateOfLeaving >= @from)
               AND (e.DateOfJoining IS NULL OR e.DateOfJoining <= @to) AND (e.DateOfLeaving IS NULL OR e.DateOfLeaving >= @from)
               AND (@only IS NULL OR e.EmployeeId IN (SELECT value FROM OPENJSON(@only)))", new { p.fac, p.from, p.to, only = onlyJson }, tx)).ToList();
        var ids = emps.Select(x => x.Id).ToArray();
        var idsJson = System.Text.Json.JsonSerializer.Serialize(ids);
        // remove the old slips of these employees (adjustments stay)
        await c.ExecuteAsync(@"DELETE l FROM hr.PaySlipLine l JOIN hr.PaySlip s ON s.SlipId = l.SlipId WHERE s.RunId = @runId AND (@only IS NULL OR s.EmployeeId IN (SELECT value FROM OPENJSON(@only)));
                               DELETE hr.PaySlip WHERE RunId = @runId AND (@only IS NULL OR EmployeeId IN (SELECT value FROM OPENJSON(@only)));", new { runId, only = onlyJson }, tx);
        if (ids.Length == 0) return 0;
        var payLines = (await c.QueryAsync<(int Pay, int Comp, decimal Amount)>("SELECT l.EmpPayId, l.ComponentId, l.Amount FROM hr.EmpPayLine l WHERE l.EmpPayId IN (SELECT value FROM OPENJSON(@j))",
            new { j = System.Text.Json.JsonSerializer.Serialize(emps.Select(x => x.PayId).Distinct()) }, tx)).ToLookup(x => x.Pay);
        var att = run.UseAtt
            ? (await c.QueryAsync<(int Emp, DateTime Day, string Status, bool? Paid, string? Half)>(@"
                SELECT a.EmployeeId, a.WorkDate, a.Status, lt.Paid, la.HalfDay FROM hr.Attendance a
                  LEFT JOIN hr.LeaveApplication la ON la.LeaveId = a.LeaveId LEFT JOIN hr.LeaveType lt ON lt.LeaveTypeId = la.LeaveTypeId
                 WHERE a.EmployeeId IN (SELECT value FROM OPENJSON(@j)) AND a.WorkDate BETWEEN @from AND @to", new { j = idsJson, p.from, p.to }, tx)).ToLookup(x => x.Emp)
            : null;
        var loans = (await c.QueryAsync<(int Id, int Emp, string Kind, string No, decimal Amount, decimal Emi, decimal Recovered)>(@"
            SELECT ln.LoanId, ln.EmployeeId, ln.Kind, ln.LoanNo, ln.Amount, ln.Emi,
                   ISNULL((SELECT SUM(l.Amount) FROM hr.PaySlipLine l JOIN hr.PaySlip s ON s.SlipId = l.SlipId JOIN hr.PayRun r ON r.RunId = s.RunId
                            WHERE l.Source = 'LOAN' AND l.RefId = ln.LoanId AND r.Status <> 'DRAFT' AND r.RunId <> @runId), 0)
              FROM hr.Loan ln WHERE ln.EmployeeId IN (SELECT value FROM OPENJSON(@j)) AND ln.Status = 'ACTIVE' AND ln.StartMonth <= @from", new { j = idsJson, runId, p.from }, tx)).ToLookup(x => x.Emp);
        var claims = (await c.QueryAsync<(int Id, int Emp, string No, string Kind, decimal Amount)>(@"
            SELECT ClaimId, EmployeeId, ClaimNo, Kind, ISNULL(ApprovedAmount, Amount) FROM hr.Reimbursement
             WHERE EmployeeId IN (SELECT value FROM OPENJSON(@j)) AND Status = 'APPROVED' AND PaidRunId IS NULL", new { j = idsJson }, tx)).ToLookup(x => x.Emp);
        var adjusts = (await c.QueryAsync<(int Emp, string Kind, string Name, decimal Amount, int? Comp)>("SELECT EmployeeId, Kind, Name, Amount, ComponentId FROM hr.PayAdjust WHERE RunId = @runId ORDER BY AdjustId", new { runId }, tx)).ToLookup(x => x.Emp);
        // arrears (change 103): earlier paid months from the date of the present salary, paid at a lower rate
        var past = (await c.QueryAsync<(int Slip, int Emp, DateTime Month, decimal Paid, byte Dim)>(@"SELECT s.SlipId, s.EmployeeId, r.PayMonth, s.PaidDays, s.DaysInMonth
              FROM hr.PaySlip s JOIN hr.PayRun r ON r.RunId = s.RunId
             WHERE r.FacilityId = @fac AND r.Status <> 'DRAFT' AND r.RunId <> @runId AND r.PayMonth < @from AND s.EmployeeId IN (SELECT value FROM OPENJSON(@j))",
            new { p.fac, runId, p.from, j = idsJson }, tx)).ToList();
        var payFromOf = emps.ToDictionary(x => x.Id, x => DateOnly.FromDateTime(x.PayFrom));
        past = past.Where(x => DateOnly.FromDateTime(x.Month).AddMonths(1) > payFromOf[x.Emp]).ToList();
        var pastJson = System.Text.Json.JsonSerializer.Serialize(past.Select(x => x.Slip));
        var paidRates = (await c.QueryAsync<(int Slip, string Code, decimal Rate)>(@"
            SELECT l.SlipId, l.Code, SUM(l.Rate) FROM hr.PaySlipLine l WHERE l.SlipId IN (SELECT value FROM OPENJSON(@pj)) AND l.Kind = 'EARN' AND l.Source = 'COMP' GROUP BY l.SlipId, l.Code
            UNION ALL
            SELECT l.RefId, l.Code, SUM(l.Rate) FROM hr.PaySlipLine l JOIN hr.PaySlip s ON s.SlipId = l.SlipId JOIN hr.PayRun r ON r.RunId = s.RunId
             WHERE l.Source = 'ARREAR' AND r.Status <> 'DRAFT' AND r.RunId <> @runId AND l.RefId IN (SELECT value FROM OPENJSON(@pj)) GROUP BY l.RefId, l.Code", new { pj = pastJson, runId }, tx))
            .GroupBy(x => (x.Slip, x.Code)).ToDictionary(g => g.Key, g => g.Sum(x => x.Rate));
        var pastBy = past.ToLookup(x => x.Emp);

        var slips = new DataTable();
        foreach (var (n, t) in new (string, Type)[] { ("RunId", typeof(int)), ("EmployeeId", typeof(int)), ("EmpCode", typeof(string)), ("Name", typeof(string)), ("Designation", typeof(string)), ("Department", typeof(string)),
                 ("JoinedOn", typeof(DateTime)), ("Uan", typeof(string)), ("EsiNo", typeof(string)), ("Pan", typeof(string)), ("PayMode", typeof(string)), ("BankName", typeof(string)), ("Ifsc", typeof(string)), ("AccountNo", typeof(string)),
                 ("MonthlyGross", typeof(decimal)), ("DaysInMonth", typeof(byte)), ("PaidDays", typeof(decimal)), ("LopDays", typeof(decimal)), ("Earnings", typeof(decimal)), ("Deductions", typeof(decimal)), ("NetPay", typeof(decimal)),
                 ("PfWage", typeof(decimal)), ("EsiWage", typeof(decimal)), ("EmployerPf", typeof(decimal)), ("EmployerEsi", typeof(decimal)), ("Remarks", typeof(string)), ("EmpPayId", typeof(int)) })
            slips.Columns.Add(n, t);
        var allLines = new Dictionary<int, List<Line>>();
        object Db(object? v) => v ?? DBNull.Value;
        foreach (var e in emps)
        {
            var first = e.Doj is { } dj && DateOnly.FromDateTime(dj) > m ? DateOnly.FromDateTime(dj) : m;
            var last = e.Dol is { } dl && DateOnly.FromDateTime(dl) < end ? DateOnly.FromDateTime(dl) : end;
            var employed = last.DayNumber - first.DayNumber + 1;
            decimal days = employed == cal ? dim : Math.Min(dim, employed);
            decimal lop = 0; int missing = 0;
            if (att is not null)
                foreach (var a in att[e.Id].Where(a => DateOnly.FromDateTime(a.Day) >= first && DateOnly.FromDateTime(a.Day) <= last))
                {
                    switch (a.Status)
                    {
                        case "ABSENT": lop += 1; break;
                        case "HALF": if (a.Paid != true) lop += 0.5m; break;
                        case "LEAVE": if (a.Paid == false) lop += a.Half is null ? 1 : 0.5m; break;
                        case "MISSING": missing++; break;
                    }
                }
            lop = Math.Min(lop, days);
            var paid = days - lop;
            var factor = dim == 0 ? 0 : paid / dim;
            var lines = new List<Line>();
            decimal pfWage = 0, esiWage = 0, esiFull = 0, taxableFull = 0;
            foreach (var pl in payLines[e.PayId].Where(x => comps.ContainsKey(x.Comp)).OrderBy(x => comps[x.Comp].SortOrder))
            {
                var cp = comps[pl.Comp];
                var amt = cp.Prorate ? R0(pl.Amount * factor) : (paid > 0 ? pl.Amount : 0);
                lines.Add(new Line { Kind = cp.Kind == "EMPR" ? "ER" : cp.Kind, Source = "COMP", Code = cp.Code, Name = cp.Name, Rate = pl.Amount, Amount = amt });
                if (cp.Kind == "EARN")
                {
                    if (cp.PfWage) pfWage += amt;
                    if (cp.EsiWage) { esiWage += amt; esiFull += pl.Amount; }
                    if (cp.Taxable) taxableFull += pl.Amount;
                }
            }
            foreach (var ad in adjusts[e.Id].Where(a => a.Comp is { } ac && comps.ContainsKey(ac)))
            {
                var cp = comps[ad.Comp!.Value];
                lines.Add(new Line { Kind = cp.Kind == "DED" ? "DED" : "EARN", Source = "MONTH", Code = cp.Code, Name = cp.Name, Rate = ad.Amount, Amount = ad.Amount });
                if (cp.Kind == "EARN") { if (cp.PfWage) pfWage += ad.Amount; if (cp.EsiWage) esiWage += ad.Amount; }
            }
            var newRates = payLines[e.PayId].Where(x => comps.TryGetValue(x.Comp, out var cq) && cq.Kind == "EARN").ToDictionary(x => comps[x.Comp].Code, x => (C: comps[x.Comp], Rate: x.Amount));
            var payFrom = DateOnly.FromDateTime(e.PayFrom);
            foreach (var ps in pastBy[e.Id].OrderBy(x => x.Month))
            {
                var pm = DateOnly.FromDateTime(ps.Month); var pend = pm.AddMonths(1).AddDays(-1);
                var part = payFrom > pm ? (decimal)(pend.DayNumber - payFrom.DayNumber + 1) / pend.Day : 1;
                foreach (var (code, nr) in newRates)
                {
                    var diff = nr.Rate - paidRates.GetValueOrDefault((ps.Slip, code));
                    if (diff <= 0 || ps.Paid <= 0) continue;
                    var amt = R0(diff * part * (nr.C.Prorate && ps.Dim > 0 ? ps.Paid / ps.Dim : 1));
                    if (amt <= 0) continue;
                    var nm = $"Arrears: {nr.C.Name} ({pm:MMM yyyy})";
                    lines.Add(new Line { Kind = "EARN", Source = "ARREAR", Code = code, Name = nm.Length > 80 ? nm[..80] : nm, Rate = diff, Amount = amt, Ref = ps.Slip });
                    if (nr.C.PfWage) pfWage += amt;
                    if (nr.C.EsiWage) esiWage += amt;
                }
            }
            var remarks = new List<string>();
            if (lines.Any(l => l.Source == "ARREAR")) remarks.Add("Arrears of the salary revision included");
            decimal erPf = 0, erEsi = 0;
            if (e.PfApplicable ?? true)
            {
                var basePf = s.PfOnCeiling ? Math.Min(pfWage, s.PfCeiling) : pfWage;
                var ee = R0(basePf * s.PfRate / 100);
                var eps = R0(Math.Min(basePf, s.PfCeiling) * s.EpsRate / 100);
                if (ee > 0)
                {
                    lines.Add(new Line { Kind = "DED", Source = "PF", Code = "PF", Name = "Provident fund", Rate = basePf, Amount = ee });
                    lines.Add(new Line { Kind = "ER", Source = "PF", Code = "EPS", Name = "Pension fund (employer)", Rate = basePf, Amount = eps });
                    lines.Add(new Line { Kind = "ER", Source = "PF", Code = "EPF_ER", Name = "Provident fund (employer)", Rate = basePf, Amount = ee - eps });
                    erPf = ee;
                }
                pfWage = basePf;
            }
            else pfWage = 0;
            if (esiFull > 0 && esiFull <= s.EsiLimit && esiWage > 0)
            {
                var ee = Math.Ceiling(esiWage * s.EsiEeRate / 100); erEsi = Math.Ceiling(esiWage * s.EsiErRate / 100);
                lines.Add(new Line { Kind = "DED", Source = "ESI", Code = "ESI", Name = "ESI", Rate = esiWage, Amount = ee });
                lines.Add(new Line { Kind = "ER", Source = "ESI", Code = "ESI_ER", Name = "ESI (employer)", Rate = esiWage, Amount = erEsi });
            }
            else esiWage = 0;
            var tds = paid <= 0 ? 0 : e.TdsMonthly ?? R0(AnnualTax(taxableFull * 12) / 12);
            if (tds > 0) lines.Add(new Line { Kind = "DED", Source = "TDS", Code = "TDS", Name = e.TdsMonthly is null ? "Income tax (TDS, estimated)" : "Income tax (TDS)", Rate = tds, Amount = tds });
            foreach (var cl in claims[e.Id]) lines.Add(new Line { Kind = "EARN", Source = "REIMB", Code = "REIMB", Name = $"Reimbursement {cl.No}", Rate = cl.Amount, Amount = cl.Amount, Ref = cl.Id });
            foreach (var ad in adjusts[e.Id].Where(a => a.Comp is null)) lines.Add(new Line { Kind = ad.Kind, Source = "ADJ", Code = "ADJ", Name = ad.Name, Rate = ad.Amount, Amount = ad.Amount });
            var earn = lines.Where(l => l.Kind == "EARN").Sum(l => l.Amount);
            var room = earn - lines.Where(l => l.Kind == "DED").Sum(l => l.Amount);
            foreach (var ln in loans[e.Id])
            {
                var due = Math.Min(ln.Emi, ln.Amount - ln.Recovered);
                if (due <= 0) continue;
                var take = Math.Min(due, Math.Max(0, room));
                if (take < due) remarks.Add($"{ln.No}: only ₹{take:0} of ₹{due:0} recovered (not enough pay)");
                if (take <= 0) continue;
                lines.Add(new Line { Kind = "DED", Source = "LOAN", Code = ln.Kind == "LOAN" ? "LOAN" : "ADV", Name = $"{(ln.Kind == "LOAN" ? "Loan" : "Salary advance")} {ln.No}", Rate = ln.Emi, Amount = take, Ref = ln.Id });
                room -= take;
            }
            var ded = lines.Where(l => l.Kind == "DED").Sum(l => l.Amount);
            if (missing > 0) remarks.Add($"{missing} day{(missing > 1 ? "s" : "")} with a missing punch (paid)");
            if (att is not null && !att[e.Id].Any()) remarks.Add("No attendance worked out for the month: paid in full");
            if ((e.PayMode ?? "BANK") == "BANK" && (e.AccountNo is null || e.Ifsc is null)) remarks.Add("No bank account");
            if (earn - ded < 0) remarks.Add("Deductions are more than the pay");
            allLines[e.Id] = lines;
            slips.Rows.Add(runId, e.Id, e.EmpCode, e.Name, Db(e.Designation), Db(e.Department), Db(e.Doj), Db(e.Uan), Db(e.EsiNo), Db(e.Pan), e.PayMode ?? "BANK", Db(e.BankName), Db(e.Ifsc), Db(e.AccountNo),
                e.Gross, (byte)dim, paid, lop, earn, ded, earn - ded, pfWage, esiWage, erPf, erEsi, remarks.Count == 0 ? DBNull.Value : string.Join("; ", remarks)[..Math.Min(300, string.Join("; ", remarks).Length)], e.PayId);
        }
        using (var bulk = new SqlBulkCopy(c, SqlBulkCopyOptions.CheckConstraints, tx) { DestinationTableName = "hr.PaySlip", BulkCopyTimeout = 300 })
        {
            foreach (DataColumn col in slips.Columns) bulk.ColumnMappings.Add(col.ColumnName, col.ColumnName);
            await bulk.WriteToServerAsync(slips);
        }
        var slipIds = (await c.QueryAsync<(int Emp, int Slip)>("SELECT EmployeeId, SlipId FROM hr.PaySlip WHERE RunId = @runId AND EmployeeId IN (SELECT value FROM OPENJSON(@j))", new { runId, j = idsJson }, tx)).ToDictionary(x => x.Emp, x => x.Slip);
        var lt = new DataTable();
        foreach (var (n, t) in new (string, Type)[] { ("SlipId", typeof(int)), ("LineNum", typeof(short)), ("Kind", typeof(string)), ("Source", typeof(string)), ("Code", typeof(string)), ("Name", typeof(string)),
                 ("Rate", typeof(decimal)), ("Amount", typeof(decimal)), ("RefId", typeof(int)) })
            lt.Columns.Add(n, t);
        foreach (var (emp, ls) in allLines)
        {
            short i = 0;
            foreach (var l in ls) lt.Rows.Add(slipIds[emp], ++i, l.Kind, l.Source, l.Code, l.Name.Length > 80 ? l.Name[..80] : l.Name, l.Rate, l.Amount, (object?)l.Ref ?? DBNull.Value);
        }
        using (var bulk = new SqlBulkCopy(c, SqlBulkCopyOptions.CheckConstraints, tx) { DestinationTableName = "hr.PaySlipLine", BulkCopyTimeout = 300 })
        {
            foreach (DataColumn col in lt.Columns) bulk.ColumnMappings.Add(col.ColumnName, col.ColumnName);
            await bulk.WriteToServerAsync(lt);
        }
        await c.ExecuteAsync("UPDATE hr.PayRun SET WorkedAt = SYSUTCDATETIME() WHERE RunId = @runId", new { runId }, tx);
        return emps.Count;
    }

    private async Task<(int Id, string Status, DateTime Month)> RunRowAsync(SqlConnection c, SqlTransaction? tx, int runId, int fac)
    {
        var r = await c.QuerySingleOrDefaultAsync<(int Id, int Fac, string Status, DateTime Month)>("SELECT RunId, FacilityId, Status, PayMonth FROM hr.PayRun WITH (UPDLOCK) WHERE RunId = @runId", new { runId }, tx);
        if (r.Id == 0 || r.Fac != fac) throw new NotFound("Payroll not found");
        return (r.Id, r.Status, r.Month);
    }

    public async Task<object> CreateRunAsync(HrCaller w, PayRunCreate b)
    {
        NeedManage(w);
        var m = Month(b.Month);
        var cur = new DateOnly(TodayIst.Year, TodayIst.Month, 1);
        if (m > cur) throw Invalid("month", "That month has not come yet");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.PayRun WITH (UPDLOCK, HOLDLOCK) WHERE FacilityId = @f AND PayMonth = @m", new { f = w.FacilityId, m = m.ToDateTime(TimeOnly.MinValue) }, tx) > 0)
            throw new OpdConflict($"The payroll for {m:MMMM yyyy} is already made");
        var s = await SettingAsync(c, w.FacilityId, tx);
        var id = await c.ExecuteScalarAsync<int>("INSERT hr.PayRun (FacilityId, PayMonth, DaysInMonth, UseAttendance, CreatedBy) OUTPUT INSERTED.RunId VALUES (@f, @m, @dim, @att, @u)",
            new { f = w.FacilityId, m = m.ToDateTime(TimeOnly.MinValue), dim = s.DaysBasis == "FIXED30" ? 30 : m.AddMonths(1).AddDays(-1).Day, att = b.UseAttendance ?? true, u = w.Username }, tx);
        var n = await ComputeAsync(c, tx, id, w.FacilityId);
        await tx.CommitAsync();
        return new { id, employees = n };
    }

    public async Task<object> RecomputeAsync(HrCaller w, int runId)
    {
        NeedManage(w);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var r = await RunRowAsync(c, tx, runId, w.FacilityId);
        if (r.Status != "DRAFT") throw new OpdConflict("The payroll is locked. Unlock it first.");
        var n = await ComputeAsync(c, tx, runId, w.FacilityId);
        await tx.CommitAsync();
        return new { id = runId, employees = n };
    }

    public async Task<object> AddAdjustAsync(HrCaller w, int runId, PayAdjustEdit b)
    {
        NeedManage(w);
        var kind = (Clean(b.Kind, 4) ?? "").ToUpperInvariant();
        if (kind is not ("EARN" or "DED")) throw Invalid("kind", "Earning or deduction?");
        var name = Clean(b.Name, 80) ?? throw Invalid("name", "Name it (for example Arrears for October, Canteen recovery)");
        if (b.Amount is not > 0) throw Invalid("amount", "Enter the amount");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var r = await RunRowAsync(c, tx, runId, w.FacilityId);
        if (r.Status != "DRAFT") throw new OpdConflict("The payroll is locked. Unlock it first.");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.PaySlip WHERE RunId = @runId AND EmployeeId = @e", new { runId, e = b.EmployeeId }, tx) == 0)
            throw Invalid("employeeId", "The employee is not in this payroll");
        await c.ExecuteAsync("INSERT hr.PayAdjust (RunId, EmployeeId, Kind, Name, Amount, Taxable, CreatedBy) VALUES (@runId, @e, @kind, @name, @amt, @tax, @u)",
            new { runId, e = b.EmployeeId, kind, name, amt = b.Amount, tax = b.Taxable ?? true, u = w.Username }, tx);
        await ComputeAsync(c, tx, runId, w.FacilityId, new[] { b.EmployeeId });
        await tx.CommitAsync();
        return new { slipId = await c.ExecuteScalarAsync<int>("SELECT SlipId FROM hr.PaySlip WHERE RunId = @runId AND EmployeeId = @e", new { runId, e = b.EmployeeId }) };
    }

    public async Task<object> RemoveAdjustAsync(HrCaller w, int adjustId)
    {
        NeedManage(w);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var a = await c.QuerySingleOrDefaultAsync<(int Run, int Emp)>("SELECT RunId, EmployeeId FROM hr.PayAdjust WHERE AdjustId = @adjustId", new { adjustId }, tx);
        if (a.Run == 0) throw new NotFound("Adjustment not found");
        var r = await RunRowAsync(c, tx, a.Run, w.FacilityId);
        if (r.Status != "DRAFT") throw new OpdConflict("The payroll is locked. Unlock it first.");
        await c.ExecuteAsync("DELETE hr.PayAdjust WHERE AdjustId = @adjustId", new { adjustId }, tx);
        await ComputeAsync(c, tx, a.Run, w.FacilityId, new[] { a.Emp });
        await tx.CommitAsync();
        return new { slipId = await c.ExecuteScalarAsync<int>("SELECT SlipId FROM hr.PaySlip WHERE RunId = @r AND EmployeeId = @e", new { r = a.Run, e = a.Emp }) };
    }

    /// <summary>Locks the month: claims in it are paid, loans recovered in full are closed. No more changes until unlocked.</summary>
    public async Task LockAsync(HrCaller w, int runId)
    {
        NeedManage(w);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var r = await RunRowAsync(c, tx, runId, w.FacilityId);
        if (r.Status != "DRAFT") throw new OpdConflict("The payroll is already locked");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.PaySlip WHERE RunId = @runId", new { runId }, tx) == 0) throw new OpdConflict("There are no payslips in this payroll");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.PayRun WHERE FacilityId = @f AND PayMonth < @m AND Status = 'DRAFT'", new { f = w.FacilityId, m = r.Month }, tx) > 0)
            throw new OpdConflict("Lock the earlier month's payroll first");
        await c.ExecuteAsync(@"UPDATE hr.PayRun SET Status = 'LOCKED', LockedAt = SYSUTCDATETIME(), LockedBy = @u WHERE RunId = @runId;
            UPDATE cl SET Status = 'PAID', PaidRunId = @runId FROM hr.Reimbursement cl JOIN hr.PaySlipLine l ON l.Source = 'REIMB' AND l.RefId = cl.ClaimId JOIN hr.PaySlip s ON s.SlipId = l.SlipId
             WHERE s.RunId = @runId AND cl.Status = 'APPROVED';
            UPDATE ln SET Status = 'CLOSED', ClosedRunId = @runId, ClosedAt = SYSUTCDATETIME(), ClosedBy = @u, CloseNote = N'Recovered in full by the payroll'
              FROM hr.Loan ln WHERE ln.Status = 'ACTIVE' AND ln.FacilityId = @f
               AND ln.Amount <= (SELECT ISNULL(SUM(l.Amount), 0) FROM hr.PaySlipLine l JOIN hr.PaySlip s ON s.SlipId = l.SlipId JOIN hr.PayRun x ON x.RunId = s.RunId
                                  WHERE l.Source = 'LOAN' AND l.RefId = ln.LoanId AND x.Status <> 'DRAFT');", new { runId, u = w.Username, f = w.FacilityId }, tx);
        await tx.CommitAsync();
    }

    public async Task UnlockAsync(HrCaller w, int runId, PayRunReason b)
    {
        NeedManage(w);
        var why = Clean(b.Reason, 300) ?? throw Invalid("reason", "Write why the payroll is opened again");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var r = await RunRowAsync(c, tx, runId, w.FacilityId);
        if (r.Status == "PAID") throw new OpdConflict("The salary is already paid. Make corrections as arrears or recoveries next month.");
        if (r.Status != "LOCKED") throw new OpdConflict("The payroll is not locked");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.PayRun WHERE FacilityId = @f AND PayMonth > @m AND Status <> 'DRAFT'", new { f = w.FacilityId, m = r.Month }, tx) > 0)
            throw new OpdConflict("A later month is locked. Unlock that first.");
        await c.ExecuteAsync(@"UPDATE hr.PayRun SET Status = 'DRAFT', LockedAt = NULL, LockedBy = NULL, Note = LEFT(CONCAT(Note + N'; ', N'Opened again: ', @why), 300) WHERE RunId = @runId;
            UPDATE hr.Reimbursement SET Status = 'APPROVED', PaidRunId = NULL WHERE PaidRunId = @runId;
            UPDATE hr.Loan SET Status = 'ACTIVE', ClosedRunId = NULL, ClosedAt = NULL, ClosedBy = NULL, CloseNote = NULL WHERE ClosedRunId = @runId;", new { runId, why }, tx);
        await tx.CommitAsync();
    }

    public async Task MarkPaidAsync(HrCaller w, int runId, PayRunPaid b)
    {
        NeedManage(w);
        var on = b.PaidOn ?? TodayIst;
        if (on > TodayIst) throw Invalid("paidOn", "The date is in the future");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var r = await RunRowAsync(c, tx, runId, w.FacilityId);
        if (r.Status != "LOCKED") throw new OpdConflict(r.Status == "PAID" ? "Already marked paid" : "Lock the payroll first");
        await c.ExecuteAsync("UPDATE hr.PayRun SET Status = 'PAID', PaidOn = @on, PaidRef = @ref, PaidBy = @u WHERE RunId = @runId",
            new { runId, on = on.ToDateTime(TimeOnly.MinValue), @ref = Clean(b.Reference, 60), u = w.Username }, tx);
        await tx.CommitAsync();
    }

    // ================================================================== reading

    public async Task<object> RunsAsync(HrCaller w)
    {
        NeedView(w);
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(@"SELECT r.RunId AS id, CONVERT(char(7), r.PayMonth, 23) AS month, r.Status AS status, r.UseAttendance AS useAttendance, r.WorkedAt AS workedAt,
                r.LockedAt AS lockedAt, ISNULL(ul.DisplayName, r.LockedBy) AS lockedBy, r.PaidOn AS paidOn, r.PaidRef AS paidRef,
                (SELECT COUNT(*) FROM hr.PaySlip s WHERE s.RunId = r.RunId) AS slips, (SELECT SUM(NetPay) FROM hr.PaySlip s WHERE s.RunId = r.RunId) AS net
              FROM hr.PayRun r LEFT JOIN sec.AppUser ul ON ul.Username = r.LockedBy WHERE r.FacilityId = @f ORDER BY r.PayMonth DESC", new { f = w.FacilityId });
    }

    private const string SlipSumSql = @"
        SELECT s.SlipId AS id, s.EmployeeId AS employeeId, s.EmpCode AS code, s.Name AS name, s.Designation AS designation, s.Department AS department, s.PayMode AS payMode,
               s.MonthlyGross AS monthlyGross, s.DaysInMonth AS daysInMonth, s.PaidDays AS paidDays, s.LopDays AS lopDays, s.Earnings AS earnings, s.Deductions AS deductions, s.NetPay AS net,
               s.EmployerPf AS employerPf, s.EmployerEsi AS employerEsi, s.Remarks AS remarks,
               ISNULL((SELECT SUM(Amount) FROM hr.PaySlipLine l WHERE l.SlipId = s.SlipId AND l.Kind = 'DED' AND l.Source = 'PF'), 0) AS pf,
               ISNULL((SELECT SUM(Amount) FROM hr.PaySlipLine l WHERE l.SlipId = s.SlipId AND l.Kind = 'DED' AND l.Source = 'ESI'), 0) AS esi,
               ISNULL((SELECT SUM(Amount) FROM hr.PaySlipLine l WHERE l.SlipId = s.SlipId AND l.Source = 'TDS'), 0) AS tds,
               ISNULL((SELECT SUM(Amount) FROM hr.PaySlipLine l WHERE l.SlipId = s.SlipId AND l.Source = 'LOAN'), 0) AS loan,
               ISNULL((SELECT SUM(Amount) FROM hr.PaySlipLine l WHERE l.SlipId = s.SlipId AND l.Source = 'REIMB'), 0) AS reimb
          FROM hr.PaySlip s";

    public async Task<object> RunAsync(HrCaller w, string? month)
    {
        NeedView(w);
        var m = Month(month);
        await using var c = await _db.OpenAsync();
        dynamic? r = await c.QuerySingleOrDefaultAsync(@"SELECT r.RunId AS id, CONVERT(char(7), r.PayMonth, 23) AS month, r.Status AS status, r.DaysInMonth AS daysInMonth, r.UseAttendance AS useAttendance,
                r.WorkedAt AS workedAt, r.CreatedAt AS createdAt, ISNULL(uc.DisplayName, r.CreatedBy) AS createdBy, r.LockedAt AS lockedAt, ISNULL(ul.DisplayName, r.LockedBy) AS lockedBy,
                r.PaidOn AS paidOn, r.PaidRef AS paidRef, r.Note AS note
              FROM hr.PayRun r LEFT JOIN sec.AppUser uc ON uc.Username = r.CreatedBy LEFT JOIN sec.AppUser ul ON ul.Username = r.LockedBy
             WHERE r.FacilityId = @f AND r.PayMonth = @m", new { f = w.FacilityId, m = m.ToDateTime(TimeOnly.MinValue) });
        if (r == null)
        {
            var missing = await c.ExecuteScalarAsync<int>($@"SELECT COUNT(*) FROM hr.Employee e WHERE e.FacilityId = @f AND e.IsActive = 1 AND NOT EXISTS (SELECT 1 FROM hr.EmpPay x WHERE x.EmployeeId = e.EmployeeId)", new { f = w.FacilityId });
            return new { month = m.ToString("yyyy-MM"), run = (object?)null, slips = Array.Empty<object>(), withoutSalary = missing };
        }
        int id = r.id;
        var slips = await c.QueryAsync(SlipSumSql + " WHERE s.RunId = @id ORDER BY s.Department, s.Name", new { id });
        var without = await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM hr.Employee e WHERE e.FacilityId = @f AND e.IsActive = 1 AND NOT EXISTS (SELECT 1 FROM hr.EmpPay x WHERE x.EmployeeId = e.EmployeeId)", new { f = w.FacilityId });
        return new { month = m.ToString("yyyy-MM"), run = r, slips, withoutSalary = without };
    }

    /// <summary>One payslip: HR and viewers any; an employee their own once the month is locked.</summary>
    public async Task<object> SlipAsync(HrCaller w, int slipId)
    {
        await using var c = await _db.OpenAsync();
        var head = await c.QuerySingleOrDefaultAsync<(int Run, int Emp, int Fac, string Status, DateTime Month)>(
            "SELECT s.RunId, s.EmployeeId, r.FacilityId, r.Status, r.PayMonth FROM hr.PaySlip s JOIN hr.PayRun r ON r.RunId = s.RunId WHERE s.SlipId = @slipId", new { slipId });
        if (head.Run == 0 || head.Fac != w.FacilityId) throw new NotFound("Payslip not found");
        if (!View(w))
        {
            var me = await MeAsync(c, w);
            if (me != head.Emp || head.Status == "DRAFT") throw new Forbidden("You can see your own payslips once the month is locked");
        }
        var slip = await c.QuerySingleAsync(@"SELECT s.SlipId AS id, s.RunId AS runId, CONVERT(char(7), r.PayMonth, 23) AS month, r.Status AS runStatus, s.EmployeeId AS employeeId, s.EmpCode AS code, s.Name AS name,
                s.Designation AS designation, s.Department AS department, s.JoinedOn AS joined, s.Uan AS uan, s.EsiNo AS esiNo, s.Pan AS pan, s.PayMode AS payMode, s.BankName AS bankName, s.Ifsc AS ifsc,
                CASE WHEN LEN(s.AccountNo) > 4 THEN REPLICATE('x', LEN(s.AccountNo) - 4) + RIGHT(s.AccountNo, 4) ELSE s.AccountNo END AS account,
                s.MonthlyGross AS monthlyGross, s.DaysInMonth AS daysInMonth, s.PaidDays AS paidDays, s.LopDays AS lopDays, s.Earnings AS earnings, s.Deductions AS deductions, s.NetPay AS net,
                s.PfWage AS pfWage, s.EsiWage AS esiWage, s.EmployerPf AS employerPf, s.EmployerEsi AS employerEsi, s.Remarks AS remarks
              FROM hr.PaySlip s JOIN hr.PayRun r ON r.RunId = s.RunId WHERE s.SlipId = @slipId", new { slipId });
        var lines = await c.QueryAsync("SELECT LineNum AS [lineNo], Kind AS kind, Source AS source, Code AS code, Name AS name, Rate AS rate, Amount AS amount, RefId AS refId FROM hr.PaySlipLine WHERE SlipId = @slipId ORDER BY LineNum", new { slipId });
        var adjusts = View(w) ? await c.QueryAsync("SELECT AdjustId AS id, Kind AS kind, Name AS name, Amount AS amount, CreatedBy AS createdBy FROM hr.PayAdjust WHERE RunId = @r AND EmployeeId = @e AND ComponentId IS NULL ORDER BY AdjustId", new { r = head.Run, e = head.Emp }) : Enumerable.Empty<object>();
        return new { slip, lines, adjustments = adjusts };
    }

    public async Task<object> MySlipsAsync(HrCaller w)
    {
        await using var c = await _db.OpenAsync();
        var me = await MeAsync(c, w) ?? throw new Forbidden("Your login is not linked to an employee. Ask HR to link it.");
        return await c.QueryAsync(@"SELECT s.SlipId AS id, CONVERT(char(7), r.PayMonth, 23) AS month, s.PaidDays AS paidDays, s.Earnings AS earnings, s.Deductions AS deductions, s.NetPay AS net, r.Status AS status, r.PaidOn AS paidOn
              FROM hr.PaySlip s JOIN hr.PayRun r ON r.RunId = s.RunId WHERE s.EmployeeId = @me AND r.Status <> 'DRAFT' ORDER BY r.PayMonth DESC", new { me });
    }

    /// <summary>Statements for a locked month: bank transfer list, salary register, PF (ECR), ESI and TDS.</summary>
    public async Task<object> StatementsAsync(HrCaller w, int runId)
    {
        NeedView(w);
        await using var c = await _db.OpenAsync();
        var r = await RunRowAsync(c, null, runId, w.FacilityId);
        var p = new { runId };
        var bank = await c.QueryAsync("SELECT EmpCode AS code, Name AS name, BankName AS bank, Ifsc AS ifsc, AccountNo AS account, NetPay AS amount FROM hr.PaySlip WHERE RunId = @runId AND PayMode = 'BANK' AND NetPay > 0 ORDER BY Name", p);
        var other = await c.QueryAsync("SELECT EmpCode AS code, Name AS name, PayMode AS payMode, NetPay AS amount FROM hr.PaySlip WHERE RunId = @runId AND PayMode <> 'BANK' AND NetPay > 0 ORDER BY Name", p);
        var pf = await c.QueryAsync(@"SELECT s.EmpCode AS code, s.Uan AS uan, s.Name AS name, s.Earnings AS gross, s.PfWage AS epfWages, CASE WHEN s.PfWage > ps.PfCeiling THEN ps.PfCeiling ELSE s.PfWage END AS epsWages,
                CASE WHEN s.PfWage > ps.PfCeiling THEN ps.PfCeiling ELSE s.PfWage END AS edliWages,
                (SELECT SUM(Amount) FROM hr.PaySlipLine l WHERE l.SlipId = s.SlipId AND l.Code = 'PF') AS eeShare,
                (SELECT SUM(Amount) FROM hr.PaySlipLine l WHERE l.SlipId = s.SlipId AND l.Code = 'EPS') AS epsShare,
                (SELECT SUM(Amount) FROM hr.PaySlipLine l WHERE l.SlipId = s.SlipId AND l.Code = 'EPF_ER') AS erShare,
                CAST(ROUND(s.LopDays, 0) AS int) AS ncpDays
              FROM hr.PaySlip s JOIN hr.PayRun r ON r.RunId = s.RunId LEFT JOIN hr.PaySetting ps ON ps.FacilityId = r.FacilityId
             WHERE s.RunId = @runId AND EXISTS (SELECT 1 FROM hr.PaySlipLine l WHERE l.SlipId = s.SlipId AND l.Code = 'PF') ORDER BY s.Name", p);
        var esi = await c.QueryAsync(@"SELECT s.EmpCode AS code, s.EsiNo AS esiNo, s.Name AS name, s.PaidDays AS days, s.EsiWage AS wages,
                (SELECT SUM(Amount) FROM hr.PaySlipLine l WHERE l.SlipId = s.SlipId AND l.Code = 'ESI') AS eeShare, s.EmployerEsi AS erShare
              FROM hr.PaySlip s WHERE s.RunId = @runId AND s.EsiWage > 0 ORDER BY s.Name", p);
        var tds = await c.QueryAsync(@"SELECT s.EmpCode AS code, s.Pan AS pan, s.Name AS name, s.Earnings AS gross, (SELECT SUM(Amount) FROM hr.PaySlipLine l WHERE l.SlipId = s.SlipId AND l.Source = 'TDS') AS tds
              FROM hr.PaySlip s WHERE s.RunId = @runId AND EXISTS (SELECT 1 FROM hr.PaySlipLine l WHERE l.SlipId = s.SlipId AND l.Source = 'TDS') ORDER BY s.Name", p);
        var register = await c.QueryAsync(@"SELECT s.EmpCode AS code, s.Name AS name, s.Department AS department, s.PaidDays AS paidDays, l.Kind AS kind, l.Name AS head, l.Amount AS amount
              FROM hr.PaySlip s JOIN hr.PaySlipLine l ON l.SlipId = s.SlipId WHERE s.RunId = @runId ORDER BY s.Department, s.Name, l.LineNum", p);
        return new { runId, month = DateOnly.FromDateTime(r.Month).ToString("yyyy-MM"), status = r.Status, bank, other, pf, esi, tds, register };
    }
}
