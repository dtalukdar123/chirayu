using Dapper;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Hr;

public sealed record LoanCreate(int EmployeeId, string? Kind, decimal? Amount, decimal? Emi, string? StartMonth, DateOnly? GivenOn, string? Reason);
public sealed record LoanClose(string? Note);
public sealed record ClaimCreate(int? EmployeeId, string? Kind, DateOnly? BillDate, string? BillNo, decimal? Amount, string? Description);
public sealed record ClaimDecide(bool Approve, decimal? Amount, string? Note);

public sealed partial class PayrollService
{
    // ================================================================== loans and advances

    private const string LoanSql = $@"
        SELECT ln.LoanId AS id, ln.LoanNo AS loanNo, ln.Kind AS kind, ln.EmployeeId AS employeeId, e.EmpCode AS code, {EmpName} AS name, d.Name AS department,
               ln.Amount AS amount, ln.Emi AS emi, CONVERT(char(7), ln.StartMonth, 23) AS startMonth, ln.GivenOn AS givenOn, ln.Reason AS reason, ln.Status AS status,
               ln.CloseNote AS closeNote, ln.ClosedAt AS closedAt, ln.CreatedAt AS createdAt, ISNULL(u.DisplayName, ln.CreatedBy) AS createdBy,
               ISNULL((SELECT SUM(l.Amount) FROM hr.PaySlipLine l JOIN hr.PaySlip s ON s.SlipId = l.SlipId JOIN hr.PayRun r ON r.RunId = s.RunId
                        WHERE l.Source = 'LOAN' AND l.RefId = ln.LoanId AND r.Status <> 'DRAFT'), 0) AS recovered
          FROM hr.Loan ln JOIN hr.Employee e ON e.EmployeeId = ln.EmployeeId LEFT JOIN core.Department d ON d.DepartmentId = e.DepartmentId
          LEFT JOIN sec.AppUser u ON u.Username = ln.CreatedBy";

    public async Task<object> LoansAsync(HrCaller w, string? status, int? employeeId)
    {
        NeedView(w);
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(LoanSql + " WHERE ln.FacilityId = @f AND (@st IS NULL OR ln.Status = @st) AND (@emp IS NULL OR ln.EmployeeId = @emp) ORDER BY CASE ln.Status WHEN 'ACTIVE' THEN 0 ELSE 1 END, ln.LoanId DESC",
            new { f = w.FacilityId, st = Clean(status, 10)?.ToUpperInvariant(), emp = employeeId });
    }

    public async Task<object> LoanOneAsync(HrCaller w, int id)
    {
        NeedView(w);
        await using var c = await _db.OpenAsync();
        dynamic? ln = await c.QuerySingleOrDefaultAsync(LoanSql + " WHERE ln.LoanId = @id AND ln.FacilityId = @f", new { id, f = w.FacilityId });
        if (ln == null) throw new NotFound("Loan not found");
        var rec = await c.QueryAsync(@"SELECT CONVERT(char(7), r.PayMonth, 23) AS month, r.Status AS status, l.Amount AS amount FROM hr.PaySlipLine l JOIN hr.PaySlip s ON s.SlipId = l.SlipId
              JOIN hr.PayRun r ON r.RunId = s.RunId WHERE l.Source = 'LOAN' AND l.RefId = @id ORDER BY r.PayMonth", new { id });
        return new { loan = ln, recoveries = rec };
    }

    public async Task<object> CreateLoanAsync(HrCaller w, LoanCreate b)
    {
        NeedManage(w);
        var kind = (Clean(b.Kind, 8) ?? "").ToUpperInvariant();
        if (kind is not ("LOAN" or "ADVANCE")) throw Invalid("kind", "Loan or salary advance?");
        if (b.Amount is not > 0 || b.Amount > 5_000_000) throw Invalid("amount", "Enter the amount");
        var emi = b.Emi ?? 0;
        if (emi <= 0 || emi > b.Amount) throw Invalid("emi", "Enter the monthly instalment (not more than the amount)");
        var start = Month(b.StartMonth);
        var reason = Clean(b.Reason, 300) ?? throw Invalid("reason", "Write the reason");
        var given = b.GivenOn ?? TodayIst;
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Employee WHERE EmployeeId = @e AND FacilityId = @f AND IsActive = 1", new { e = b.EmployeeId, f = w.FacilityId }, tx) == 0) throw new NotFound("Employee not found");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.PayRun WHERE FacilityId = @f AND PayMonth = @m AND Status <> 'DRAFT'", new { f = w.FacilityId, m = start.ToDateTime(TimeOnly.MinValue) }, tx) > 0)
            throw Invalid("startMonth", "That month's payroll is locked. Start the recovery from the next month.");
        var no = await NextAsync(c, tx, kind == "LOAN" ? "HRLOAN" : "HRADV", kind == "LOAN" ? "LN" : "ADV");
        var id = await c.ExecuteScalarAsync<int>(@"INSERT hr.Loan (LoanNo, FacilityId, EmployeeId, Kind, Amount, Emi, StartMonth, GivenOn, Reason, CreatedBy)
            OUTPUT INSERTED.LoanId VALUES (@no, @f, @e, @kind, @amt, @emi, @start, @given, @reason, @u)",
            new { no, f = w.FacilityId, e = b.EmployeeId, kind, amt = b.Amount, emi, start = start.ToDateTime(TimeOnly.MinValue), given = given.ToDateTime(TimeOnly.MinValue), reason, u = w.Username }, tx);
        await tx.CommitAsync();
        return new { id, loanNo = no, months = (int)Math.Ceiling(b.Amount.Value / emi) };
    }

    /// <summary>Closes a loan early (paid back in cash, written off) or cancels one nothing was recovered of.</summary>
    public async Task CloseLoanAsync(HrCaller w, int id, LoanClose b)
    {
        NeedManage(w);
        var note = Clean(b.Note, 300) ?? throw Invalid("note", "Write how it was settled");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var ln = await c.QuerySingleOrDefaultAsync<(int Id, int Fac, string Status)>("SELECT LoanId, FacilityId, Status FROM hr.Loan WITH (UPDLOCK) WHERE LoanId = @id", new { id }, tx);
        if (ln.Id == 0 || ln.Fac != w.FacilityId) throw new NotFound("Loan not found");
        if (ln.Status != "ACTIVE") throw new OpdConflict("The loan is already closed");
        var any = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.PaySlipLine WHERE Source = 'LOAN' AND RefId = @id", new { id }, tx);
        await c.ExecuteAsync("UPDATE hr.Loan SET Status = @st, CloseNote = @note, ClosedAt = SYSUTCDATETIME(), ClosedBy = @u WHERE LoanId = @id",
            new { id, st = any == 0 ? "CANCELLED" : "CLOSED", note, u = w.Username }, tx);
        // a draft payroll that was going to recover it is worked out again for that employee
        var drafts = (await c.QueryAsync<(int Run, int Emp)>(@"SELECT s.RunId, s.EmployeeId FROM hr.PaySlipLine l JOIN hr.PaySlip s ON s.SlipId = l.SlipId JOIN hr.PayRun r ON r.RunId = s.RunId
              WHERE l.Source = 'LOAN' AND l.RefId = @id AND r.Status = 'DRAFT'", new { id }, tx)).ToList();
        foreach (var d in drafts) await ComputeAsync(c, tx, d.Run, w.FacilityId, new[] { d.Emp });
        await tx.CommitAsync();
    }

    // ================================================================== reimbursements

    private static readonly string[] ClaimKinds = { "MEDICAL", "TRAVEL", "CONVEYANCE", "PHONE", "TRAINING", "UNIFORM", "OTHER" };
    private const string ClaimSql = $@"
        SELECT cl.ClaimId AS id, cl.ClaimNo AS claimNo, cl.EmployeeId AS employeeId, e.EmpCode AS code, {EmpName} AS name, d.Name AS department,
               cl.Kind AS kind, cl.BillDate AS billDate, cl.BillNo AS billNo, cl.Amount AS amount, cl.ApprovedAmount AS approvedAmount, cl.Description AS description, cl.Status AS status,
               LTRIM(CONCAT(ap.FirstName, ' ', ap.LastName)) AS approver, cl.DecidedAt AS decidedAt, ISNULL(ud.DisplayName, cl.DecidedBy) AS decidedBy, cl.DecisionNote AS decisionNote,
               CONVERT(char(7), pr.PayMonth, 23) AS paidMonth, cl.CreatedAt AS createdAt
          FROM hr.Reimbursement cl JOIN hr.Employee e ON e.EmployeeId = cl.EmployeeId LEFT JOIN core.Department d ON d.DepartmentId = e.DepartmentId
          LEFT JOIN hr.Employee ap ON ap.EmployeeId = cl.ApproverEmployeeId LEFT JOIN sec.AppUser ud ON ud.Username = cl.DecidedBy
          LEFT JOIN hr.PayRun pr ON pr.RunId = cl.PaidRunId";

    public async Task<object> ClaimsAsync(HrCaller w, string? scope, string? status)
    {
        await using var c = await _db.OpenAsync();
        var me = await MeAsync(c, w);
        var st = Clean(status, 9)?.ToUpperInvariant();
        if (scope == "all")
        {
            NeedView(w);
            return await c.QueryAsync(ClaimSql + " WHERE cl.FacilityId = @f AND (@st IS NULL OR cl.Status = @st) AND cl.CreatedAt >= DATEADD(MONTH, -12, SYSUTCDATETIME()) ORDER BY cl.ClaimId DESC", new { f = w.FacilityId, st });
        }
        if (scope == "approve")
            return await c.QueryAsync(ClaimSql + @" WHERE cl.FacilityId = @f AND cl.Status = 'PENDING' AND cl.EmployeeId <> ISNULL(@me, 0)
                 AND (cl.ApproverEmployeeId = @me OR (@pay = 1 AND cl.ApproverEmployeeId IS NULL)) ORDER BY cl.ClaimId", new { f = w.FacilityId, me, pay = Manage(w) ? 1 : 0 });
        if (me is null) throw new Forbidden("Your login is not linked to an employee. Ask HR to link it.");
        return await c.QueryAsync(ClaimSql + " WHERE cl.EmployeeId = @me ORDER BY cl.ClaimId DESC", new { me });
    }

    public async Task<object> ClaimAsync(HrCaller w, ClaimCreate b)
    {
        var kind = (Clean(b.Kind, 10) ?? "").ToUpperInvariant();
        if (!ClaimKinds.Contains(kind)) throw Invalid("kind", "Choose what the claim is for");
        var bill = b.BillDate ?? throw Invalid("billDate", "Enter the bill date");
        if (bill > TodayIst) throw Invalid("billDate", "The bill date is in the future");
        if (bill < TodayIst.AddMonths(-6)) throw Invalid("billDate", "Bills older than six months cannot be claimed");
        if (b.Amount is not > 0 || b.Amount > 500_000) throw Invalid("amount", "Enter the amount");
        var desc = Clean(b.Description, 300) ?? throw Invalid("description", "Write what the bill is for");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var me = await MeAsync(c, w, tx);
        int emp;
        if (b.EmployeeId is { } eid && eid != me) { NeedManage(w); emp = eid; }
        else emp = me ?? throw new Forbidden("Your login is not linked to an employee. Ask HR to link it.");
        var rep = await c.QuerySingleOrDefaultAsync<(int Id, int? Rep)>("SELECT EmployeeId, ReportsToEmployeeId FROM hr.Employee WHERE EmployeeId = @emp AND FacilityId = @f AND IsActive = 1", new { emp, f = w.FacilityId }, tx);
        if (rep.Id == 0) throw new NotFound("Employee not found");
        var billNo = Clean(b.BillNo, 40);
        if (billNo is not null && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM hr.Reimbursement WHERE EmployeeId = @emp AND BillNo = @billNo AND Status NOT IN ('REJECTED', 'CANCELLED')", new { emp, billNo }, tx) > 0)
            throw new OpdConflict($"Bill {billNo} is already claimed");
        var no = await NextAsync(c, tx, "HRCLAIM", "RB");
        var id = await c.ExecuteScalarAsync<int>(@"INSERT hr.Reimbursement (ClaimNo, FacilityId, EmployeeId, Kind, BillDate, BillNo, Amount, Description, ApproverEmployeeId, CreatedBy)
            OUTPUT INSERTED.ClaimId VALUES (@no, @f, @emp, @kind, @bill, @billNo, @amt, @desc, @rep, @u)",
            new { no, f = w.FacilityId, emp, kind, bill = bill.ToDateTime(TimeOnly.MinValue), billNo, amt = b.Amount, desc, rep = rep.Rep, u = w.Username }, tx);
        await tx.CommitAsync();
        return new { id, claimNo = no };
    }

    public async Task<object> DecideClaimAsync(HrCaller w, int id, ClaimDecide b)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var me = await MeAsync(c, w, tx);
        var cl = await c.QuerySingleOrDefaultAsync<(int Id, int Fac, int Emp, string Status, int? Approver, decimal Amount, string No)>(
            "SELECT ClaimId, FacilityId, EmployeeId, Status, ApproverEmployeeId, Amount, ClaimNo FROM hr.Reimbursement WITH (UPDLOCK) WHERE ClaimId = @id", new { id }, tx);
        if (cl.Id == 0 || cl.Fac != w.FacilityId) throw new NotFound("Claim not found");
        if (cl.Status != "PENDING") throw new OpdConflict($"Claim {cl.No} is already {cl.Status.ToLowerInvariant()}");
        if (me == cl.Emp) throw new Forbidden("You cannot decide your own claim");
        if (!(cl.Approver is { } ap && me == ap) && !Manage(w)) throw new Forbidden("This claim goes to the employee's reporting officer");
        var note = Clean(b.Note, 300);
        var amt = b.Approve ? (b.Amount ?? cl.Amount) : (decimal?)null;
        if (b.Approve && (amt <= 0 || amt > cl.Amount)) throw Invalid("amount", "Approve up to the amount claimed");
        if (b.Approve && amt < cl.Amount && note is null) throw Invalid("note", "Write why less is approved");
        if (!b.Approve && note is null) throw Invalid("note", "Write why the claim is not approved");
        await c.ExecuteAsync("UPDATE hr.Reimbursement SET Status = @st, ApprovedAmount = @amt, DecidedAt = SYSUTCDATETIME(), DecidedBy = @u, DecisionNote = @note WHERE ClaimId = @id",
            new { id, st = b.Approve ? "APPROVED" : "REJECTED", amt, u = w.Username, note }, tx);
        await tx.CommitAsync();
        return new { id, status = b.Approve ? "APPROVED" : "REJECTED", approvedAmount = amt };
    }

    public async Task CancelClaimAsync(HrCaller w, int id)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var me = await MeAsync(c, w, tx);
        var cl = await c.QuerySingleOrDefaultAsync<(int Id, int Fac, int Emp, string Status)>("SELECT ClaimId, FacilityId, EmployeeId, Status FROM hr.Reimbursement WITH (UPDLOCK) WHERE ClaimId = @id", new { id }, tx);
        if (cl.Id == 0 || cl.Fac != w.FacilityId) throw new NotFound("Claim not found");
        if (me != cl.Emp && !Manage(w)) throw new Forbidden("You can cancel your own claims only");
        if (cl.Status != "PENDING" && !(Manage(w) && cl.Status == "APPROVED")) throw new OpdConflict("Only a claim waiting for approval can be cancelled");
        await c.ExecuteAsync("UPDATE hr.Reimbursement SET Status = 'CANCELLED' WHERE ClaimId = @id AND PaidRunId IS NULL", new { id }, tx);
        var drafts = (await c.QueryAsync<(int Run, int Emp)>(@"SELECT s.RunId, s.EmployeeId FROM hr.PaySlipLine l JOIN hr.PaySlip s ON s.SlipId = l.SlipId JOIN hr.PayRun r ON r.RunId = s.RunId
              WHERE l.Source = 'REIMB' AND l.RefId = @id AND r.Status = 'DRAFT'", new { id }, tx)).ToList();
        foreach (var d in drafts) await ComputeAsync(c, tx, d.Run, w.FacilityId, new[] { d.Emp });
        await tx.CommitAsync();
    }
}
