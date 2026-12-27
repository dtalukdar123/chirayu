using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Patients;

namespace Hmis.Api.Reports;

/// <summary>
/// Change 099: the census and revenue dashboards (Reports module).
/// Days are the hospital's local days (Hospital:UtcOffsetMinutes); times in the tables are UTC.
///
/// Census: beds that count in the census (bed type), patients in them at the start and end of each day (midnight census),
/// admissions, transfers between wards, discharges and deaths, occupancy, average length of stay; OPD visits (new, follow-up)
/// by department and doctor; emergency arrivals by triage and disposition.
///
/// Revenue: bills made (OP, IP, pharmacy) with discounts, company credit and dues; billed amount by service group,
/// department, doctor and payer type; money received (bill payments, IP deposits, OP advances, health plan fees) by mode
/// and by cashier, less refunds paid; each day's billing and collection; the period before for comparison.
/// Money moved from an advance or a wallet onto a bill is not counted again as money received.
/// </summary>
public sealed class MisService
{
    private readonly Db _db;
    private readonly int _off;
    public MisService(Db db, IConfiguration cfg) { _db = db; _off = cfg.GetValue("Hospital:UtcOffsetMinutes", 330); }

    private DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(_off));
    private DateTime Utc(DateOnly d) => d.ToDateTime(TimeOnly.MinValue).AddMinutes(-_off);

    private (DateOnly From, DateOnly To) Range(DateOnly? from, DateOnly? to)
    {
        var t = to ?? Today; var f = from ?? t;
        if (f > t) throw new ValidationFailed(new Dictionary<string, string[]> { ["from"] = new[] { "The start date is after the end date" } });
        if (t.DayNumber - f.DayNumber > 365) throw new ValidationFailed(new Dictionary<string, string[]> { ["from"] = new[] { "Choose at most one year" } });
        return (f, t);
    }

    // ================================================================== census

    public async Task<object> CensusAsync(int facilityId, DateOnly? from, DateOnly? to)
    {
        var (f, t) = Range(from, to);
        var days = t.DayNumber - f.DayNumber + 1;
        var s = Utc(f); var e = Utc(t.AddDays(1));
        var ds = Utc(t); // the last day, for the ward table
        await using var c = await _db.OpenAsync();
        var p = new { fac = facilityId, s, e, ds, off = _off, from = f.ToDateTime(TimeOnly.MinValue), days };

        // census beds in service now, by ward
        const string StaySql = @"
            SELECT ab.AdmissionBedId, ab.AdmissionId, ab.FromAt, ab.ToAt, ab.Reason, rm.WardId, t.CountsInCensus, a.DischargedAt, a.Status,
                   LAG(rm.WardId) OVER (PARTITION BY ab.AdmissionId ORDER BY ab.FromAt, ab.AdmissionBedId) AS PrevWard,
                   LEAD(rm.WardId) OVER (PARTITION BY ab.AdmissionId ORDER BY ab.FromAt, ab.AdmissionBedId) AS NextWard
              FROM ipd.AdmissionBed ab
              JOIN ipd.Admission a ON a.AdmissionId = ab.AdmissionId AND a.Status <> 'CANCELLED' AND a.FacilityId = @fac
              JOIN ipd.Bed b ON b.BedId = ab.BedId JOIN ipd.Room rm ON rm.RoomId = b.RoomId JOIN ipd.BedType t ON t.BedTypeId = b.BedTypeId";

        var wards = (await c.QueryAsync(@"
            WITH st AS (" + StaySql + @" WHERE ab.FromAt < @e AND (ab.ToAt IS NULL OR ab.ToAt >= @ds))
            SELECT w.WardId AS wardId, w.Name AS ward, w.SortOrder,
                   (SELECT COUNT(*) FROM ipd.Bed b JOIN ipd.Room rm ON rm.RoomId = b.RoomId JOIN ipd.BedType t ON t.BedTypeId = b.BedTypeId
                     WHERE rm.WardId = w.WardId AND b.Status = 'ACTIVE' AND t.CountsInCensus = 1) AS beds,
                   (SELECT COUNT(*) FROM ipd.Bed b JOIN ipd.Room rm ON rm.RoomId = b.RoomId JOIN ipd.BedType t ON t.BedTypeId = b.BedTypeId
                     WHERE rm.WardId = w.WardId AND b.Status IN ('MAINTENANCE', 'BLOCKED') AND t.CountsInCensus = 1) AS outOfService,
                   (SELECT COUNT(*) FROM st WHERE st.WardId = w.WardId AND st.CountsInCensus = 1 AND st.FromAt < @ds AND (st.ToAt IS NULL OR st.ToAt > @ds)) AS opening,
                   (SELECT COUNT(*) FROM st WHERE st.WardId = w.WardId AND st.Reason = 'ADMIT' AND st.FromAt >= @ds) AS admitted,
                   (SELECT COUNT(*) FROM st WHERE st.WardId = w.WardId AND st.Reason <> 'ADMIT' AND st.FromAt >= @ds AND (st.PrevWard IS NULL OR st.PrevWard <> st.WardId)) AS transferIn,
                   (SELECT COUNT(*) FROM st WHERE st.WardId = w.WardId AND st.ToAt >= @ds AND st.ToAt < @e AND st.NextWard IS NOT NULL AND st.NextWard <> st.WardId) AS transferOut,
                   (SELECT COUNT(*) FROM st WHERE st.WardId = w.WardId AND st.NextWard IS NULL AND st.Status = 'DISCHARGED' AND st.DischargedAt >= @ds AND st.DischargedAt < @e) AS discharged,
                   (SELECT COUNT(*) FROM st WHERE st.WardId = w.WardId AND st.CountsInCensus = 1 AND st.FromAt < @e AND (st.ToAt IS NULL OR st.ToAt > @e)) AS closing
              FROM ipd.Ward w
             WHERE w.FacilityId = @fac AND w.IsActive = 1
             ORDER BY w.SortOrder, w.Name", p)).ToList();

        // each day: midnight census (end of day), admissions, discharges, deaths
        var trend = (await c.QueryAsync(@"
            WITH n AS (SELECT TOP (@days) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b),
                 d AS (SELECT DATEADD(DAY, i, @from) AS day, DATEADD(MINUTE, -@off, CAST(DATEADD(DAY, i, @from) AS datetime2(3))) AS ds,
                              DATEADD(MINUTE, -@off, CAST(DATEADD(DAY, i + 1, @from) AS datetime2(3))) AS de FROM n)
            SELECT CONVERT(char(10), d.day, 23) AS day,
                   (SELECT COUNT(*) FROM ipd.AdmissionBed ab JOIN ipd.Admission a ON a.AdmissionId = ab.AdmissionId AND a.Status <> 'CANCELLED' AND a.FacilityId = @fac
                      JOIN ipd.Bed b ON b.BedId = ab.BedId JOIN ipd.BedType t ON t.BedTypeId = b.BedTypeId AND t.CountsInCensus = 1
                     WHERE ab.FromAt < d.de AND (ab.ToAt IS NULL OR ab.ToAt > d.de)) AS census,
                   (SELECT COUNT(*) FROM ipd.Admission a WHERE a.FacilityId = @fac AND a.Status <> 'CANCELLED' AND a.AdmittedAt >= d.ds AND a.AdmittedAt < d.de) AS admissions,
                   (SELECT COUNT(*) FROM ipd.Admission a WHERE a.FacilityId = @fac AND a.Status = 'DISCHARGED' AND a.DischargedAt >= d.ds AND a.DischargedAt < d.de) AS discharges,
                   (SELECT COUNT(*) FROM ipd.Admission a JOIN emr.DischargeSummary x ON x.AdmissionId = a.AdmissionId AND x.DischargeType = 'DEATH'
                     WHERE a.FacilityId = @fac AND a.Status = 'DISCHARGED' AND a.DischargedAt >= d.ds AND a.DischargedAt < d.de) AS deaths,
                   (SELECT COUNT(*) FROM opd.Visit v WHERE v.FacilityId = @fac AND v.Status <> 'CANCELLED' AND v.VisitDate = CAST(d.day AS date)) AS opd,
                   (SELECT COUNT(*) FROM er.Visit x WHERE x.FacilityId = @fac AND x.ArrivedAt >= d.ds AND x.ArrivedAt < d.de) AS er
              FROM d ORDER BY d.day", p)).ToList();

        var beds = wards.Sum(w => (int)w.beds);
        var dis = await c.QuerySingleAsync(@"
            SELECT COUNT(*) AS discharges,
                   SUM(CASE WHEN x.DischargeType = 'DEATH' THEN 1 ELSE 0 END) AS deaths,
                   SUM(CASE WHEN x.DischargeType IN ('LAMA', 'DAMA') THEN 1 ELSE 0 END) AS lama,
                   SUM(CASE WHEN x.DischargeType = 'REFERRED' THEN 1 ELSE 0 END) AS referred,
                   SUM(CASE WHEN x.DischargeType = 'ABSCONDED' THEN 1 ELSE 0 END) AS absconded,
                   CAST(AVG(DATEDIFF(MINUTE, a.AdmittedAt, a.DischargedAt) / 1440.0) AS decimal(9,1)) AS alos
              FROM ipd.Admission a LEFT JOIN emr.DischargeSummary x ON x.AdmissionId = a.AdmissionId
             WHERE a.FacilityId = @fac AND a.Status = 'DISCHARGED' AND a.DischargedAt >= @s AND a.DischargedAt < @e", p);
        var now = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ipd.Admission WHERE FacilityId = @fac AND Status = 'ADMITTED'", p);

        var departments = await c.QueryAsync(@"
            SELECT dp.Name AS department,
                   SUM(CASE WHEN a.AdmittedAt >= @s AND a.AdmittedAt < @e THEN 1 ELSE 0 END) AS admissions,
                   SUM(CASE WHEN a.Status = 'DISCHARGED' AND a.DischargedAt >= @s AND a.DischargedAt < @e THEN 1 ELSE 0 END) AS discharges,
                   SUM(CASE WHEN a.Status = 'ADMITTED' THEN 1 ELSE 0 END) AS inNow
              FROM ipd.Admission a JOIN core.Department dp ON dp.DepartmentId = a.DepartmentId
             WHERE a.FacilityId = @fac AND a.Status <> 'CANCELLED' AND (a.Status = 'ADMITTED' OR (a.AdmittedAt >= @s AND a.AdmittedAt < @e) OR (a.DischargedAt >= @s AND a.DischargedAt < @e))
             GROUP BY dp.Name ORDER BY SUM(CASE WHEN a.AdmittedAt >= @s AND a.AdmittedAt < @e THEN 1 ELSE 0 END) DESC, dp.Name", p);
        var payers = await c.QueryAsync(@"
            SELECT ISNULL(a.PayerTypeCode, a.PayerType) AS payer, COUNT(*) AS admissions
              FROM ipd.Admission a WHERE a.FacilityId = @fac AND a.Status <> 'CANCELLED' AND a.AdmittedAt >= @s AND a.AdmittedAt < @e
             GROUP BY ISNULL(a.PayerTypeCode, a.PayerType) ORDER BY COUNT(*) DESC", p);

        var opdDepts = await c.QueryAsync(@"
            SELECT dp.Name AS department, COUNT(*) AS visits, SUM(CASE WHEN v.VisitType = 'NEW' THEN 1 ELSE 0 END) AS newVisits,
                   SUM(CASE WHEN v.VisitType = 'FOLLOWUP' THEN 1 ELSE 0 END) AS followUp, SUM(CASE WHEN v.VisitType = 'FREE_FOLLOWUP' THEN 1 ELSE 0 END) AS freeFollowUp,
                   SUM(CASE WHEN v.Status = 'COMPLETED' THEN 1 ELSE 0 END) AS seen
              FROM opd.Visit v JOIN core.Department dp ON dp.DepartmentId = v.DepartmentId
             WHERE v.FacilityId = @fac AND v.Status <> 'CANCELLED' AND v.VisitDate >= @from AND v.VisitDate <= DATEADD(DAY, @days - 1, @from)
             GROUP BY dp.Name ORDER BY COUNT(*) DESC, dp.Name", p);
        var opdDoctors = await c.QueryAsync(@"
            SELECT TOP (15) d.FullName AS doctor, dp.Name AS department, COUNT(*) AS visits, SUM(CASE WHEN v.VisitType = 'NEW' THEN 1 ELSE 0 END) AS newVisits
              FROM opd.Visit v JOIN opd.Doctor d ON d.DoctorId = v.DoctorId JOIN core.Department dp ON dp.DepartmentId = v.DepartmentId
             WHERE v.FacilityId = @fac AND v.Status <> 'CANCELLED' AND v.VisitDate >= @from AND v.VisitDate <= DATEADD(DAY, @days - 1, @from)
             GROUP BY d.FullName, dp.Name ORDER BY COUNT(*) DESC, d.FullName", p);
        var erTriage = await c.QueryAsync(@"
            SELECT ISNULL(x.TriageLevel, 'NONE') AS triage, COUNT(*) AS arrivals FROM er.Visit x
             WHERE x.FacilityId = @fac AND x.ArrivedAt >= @s AND x.ArrivedAt < @e GROUP BY ISNULL(x.TriageLevel, 'NONE') ORDER BY ISNULL(x.TriageLevel, 'NONE')", p);
        var erDisposition = await c.QueryAsync(@"
            SELECT ISNULL(x.Disposition, 'IN_ER') AS disposition, COUNT(*) AS arrivals FROM er.Visit x
             WHERE x.FacilityId = @fac AND x.ArrivedAt >= @s AND x.ArrivedAt < @e GROUP BY ISNULL(x.Disposition, 'IN_ER') ORDER BY COUNT(*) DESC", p);

        var bedDays = trend.Sum(x => (int)x.census);
        return new
        {
            from = f, to = t, days, beds,
            summary = new
            {
                beds, outOfService = wards.Sum(w => (int)w.outOfService), inNow = now,
                midnight = trend.Count > 0 ? (int)trend[^1].census : 0,
                admissions = trend.Sum(x => (int)x.admissions), discharges = (int)dis.discharges,
                deaths = (int?)dis.deaths ?? 0, lama = (int?)dis.lama ?? 0, referred = (int?)dis.referred ?? 0, absconded = (int?)dis.absconded ?? 0,
                alos = (decimal?)dis.alos, bedDays,
                occupancy = beds == 0 ? (decimal?)null : Math.Round(100m * bedDays / (beds * (decimal)days), 1),
                turnover = beds == 0 ? (decimal?)null : Math.Round((decimal)(int)dis.discharges / beds, 2),
                opd = trend.Sum(x => (int)x.opd), er = trend.Sum(x => (int)x.er)
            },
            wards = wards.Select(w => (object)new
            {
                wardId = (int)w.wardId, ward = (string)w.ward, beds = (int)w.beds, outOfService = (int)w.outOfService, opening = (int)w.opening, admitted = (int)w.admitted,
                transferIn = (int)w.transferIn, transferOut = (int)w.transferOut, discharged = (int)w.discharged, closing = (int)w.closing,
                occupancy = (int)w.beds == 0 ? (decimal?)null : Math.Round(100m * (int)w.closing / (int)w.beds, 1)
            }),
            trend, departments, payers, opdDepartments = opdDepts, opdDoctors, erTriage, erDisposition
        };
    }

    // ================================================================== revenue

    private const string MoneyInSql = @"
        SELECT 'BILL' AS src, b.BillKind AS kind, py.Mode AS mode, py.Amount AS amount, py.ReceivedAt AS at, py.ReceivedBy AS byUser
          FROM bill.Payment py JOIN bill.Bill b ON b.BillId = py.BillId
         WHERE b.FacilityId = @fac AND py.Status = 'ACTIVE' AND py.Mode NOT IN ('ADVANCE', 'WALLET') AND py.ReceivedAt >= @s AND py.ReceivedAt < @e
        UNION ALL
        SELECT 'DEPOSIT', 'IP', dp.Mode, dp.Amount, dp.ReceivedAt, dp.ReceivedBy
          FROM ipd.Deposit dp JOIN ipd.Admission a ON a.AdmissionId = dp.AdmissionId
         WHERE a.FacilityId = @fac AND dp.Status = 'OK' AND dp.Mode NOT IN ('ADVANCE', 'WALLET') AND dp.ReceivedAt >= @s AND dp.ReceivedAt < @e
        UNION ALL
        SELECT 'ADVANCE', 'OP', ISNULL(ad.Mode, 'CASH'), ad.Amount, ad.At, ad.DoneBy
          FROM bill.Advance ad WHERE ad.FacilityId = @fac AND ad.Kind = 'RECEIPT' AND ad.Status = 'OK' AND ad.At >= @s AND ad.At < @e
        UNION ALL
        SELECT 'PLAN', 'OP', ISNULL(en.PayMode, 'CASH'), en.Fee, en.CreatedAt, en.CreatedBy
          FROM hp.Enrolment en WHERE en.FacilityId = @fac AND en.Status = 'ACTIVE' AND en.Fee > 0 AND en.ReceiptNo IS NOT NULL AND en.CreatedAt >= @s AND en.CreatedAt < @e";

    private const string MoneyOutSql = @"
        SELECT 'REFUND' AS src, ISNULL(rf.PaidMode, 'CASH') AS mode, rf.Amount AS amount, rf.PaidAt AS at, rf.PaidBy AS byUser
          FROM bill.Refund rf WHERE rf.FacilityId = @fac AND rf.Status = 'PAID' AND rf.PaidAt >= @s AND rf.PaidAt < @e
        UNION ALL
        SELECT 'IPREFUND', ir.Mode, ir.Amount, ir.PaidAt, ir.PaidBy
          FROM ipd.Refund ir JOIN ipd.Admission a ON a.AdmissionId = ir.AdmissionId
         WHERE a.FacilityId = @fac AND ir.Status = 'OK' AND ir.PaidAt >= @s AND ir.PaidAt < @e";

    private async Task<(decimal Billed, decimal Collected, decimal Refunded, int Bills)> TotalsAsync(Microsoft.Data.SqlClient.SqlConnection c, int fac, DateTime s, DateTime e)
    {
        var p = new { fac, s, e };
        var b = await c.QuerySingleAsync<(decimal Net, int Bills)>("SELECT ISNULL(SUM(NetAmount), 0), COUNT(*) FROM bill.Bill WHERE FacilityId = @fac AND Status = 'FINAL' AND BillDate >= @s AND BillDate < @e", p);
        var inn = await c.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(amount), 0) FROM (" + MoneyInSql + ") m", p);
        var outt = await c.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(amount), 0) FROM (" + MoneyOutSql + ") m", p);
        return (b.Net, inn, outt, b.Bills);
    }

    public async Task<object> RevenueAsync(int facilityId, DateOnly? from, DateOnly? to)
    {
        var (f, t) = Range(from, to);
        var days = t.DayNumber - f.DayNumber + 1;
        var s = Utc(f); var e = Utc(t.AddDays(1));
        await using var c = await _db.OpenAsync();
        var p = new { fac = facilityId, s, e, off = _off, from = f.ToDateTime(TimeOnly.MinValue), days };

        var kinds = await c.QueryAsync(@"
            SELECT b.BillKind AS kind, COUNT(*) AS bills, SUM(b.GrossAmount) AS gross, SUM(b.DiscountAmount) AS discount, SUM(b.NetAmount) AS net,
                   SUM(b.CreditAmount) AS credit, SUM(b.DueAmount) AS due
              FROM bill.Bill b WHERE b.FacilityId = @fac AND b.Status = 'FINAL' AND b.BillDate >= @s AND b.BillDate < @e
             GROUP BY b.BillKind ORDER BY CASE b.BillKind WHEN 'OP' THEN 0 WHEN 'IP' THEN 1 ELSE 2 END", p);
        var cancelled = await c.QuerySingleAsync(@"SELECT COUNT(*) AS bills, ISNULL(SUM(NetAmount), 0) AS net FROM bill.Bill
             WHERE FacilityId = @fac AND Status = 'CANCELLED' AND BillDate >= @s AND BillDate < @e", p);

        const string LineSql = @"FROM bill.BillLine bl JOIN bill.Bill b ON b.BillId = bl.BillId
              WHERE b.FacilityId = @fac AND b.Status = 'FINAL' AND b.BillDate >= @s AND b.BillDate < @e";
        var groups = await c.QueryAsync(@"
            SELECT sv.GroupCode AS code, ISNULL(lv.Name, sv.GroupCode) AS name, COUNT(*) AS lines, SUM(bl.Qty) AS qty, SUM(bl.NetAmount) AS net
              " + LineSql.Replace("WHERE", @"JOIN bill.Service sv ON sv.ServiceId = bl.ServiceId
              LEFT JOIN core.LookupValue lv ON lv.TypeCode = 'SERVICE_GROUP' AND lv.Code = sv.GroupCode
              WHERE") + @"
             GROUP BY sv.GroupCode, lv.Name ORDER BY SUM(bl.NetAmount) DESC", p);
        var departments = await c.QueryAsync(@"
            SELECT ISNULL(dp.Name, N'Not linked to a doctor') AS department, SUM(bl.NetAmount) AS net, COUNT(DISTINCT b.BillId) AS bills
              " + LineSql.Replace("WHERE", @"LEFT JOIN opd.Doctor d ON d.DoctorId = bl.DoctorId
              LEFT JOIN ipd.Admission a ON a.AdmissionId = b.AdmissionId
              LEFT JOIN core.Department dp ON dp.DepartmentId = COALESCE(d.DepartmentId, a.DepartmentId)
              WHERE") + @"
             GROUP BY dp.Name ORDER BY SUM(bl.NetAmount) DESC", p);
        var doctors = await c.QueryAsync(@"
            SELECT TOP (15) d.FullName AS doctor, dp.Name AS department, SUM(bl.NetAmount) AS net, COUNT(*) AS lines
              " + LineSql.Replace("WHERE", @"JOIN opd.Doctor d ON d.DoctorId = bl.DoctorId JOIN core.Department dp ON dp.DepartmentId = d.DepartmentId
              WHERE") + @"
             GROUP BY d.FullName, dp.Name ORDER BY SUM(bl.NetAmount) DESC, d.FullName", p);
        var payers = await c.QueryAsync(@"
            SELECT COALESCE(b.PayerTypeCode, CASE b.BillType WHEN 'CREDIT' THEN 'CORP' WHEN 'FREE' THEN 'FREE' ELSE 'CASH' END) AS payer,
                   COUNT(*) AS bills, SUM(b.NetAmount) AS net, SUM(b.CreditAmount) AS credit, SUM(b.DiscountAmount) AS discount
              FROM bill.Bill b WHERE b.FacilityId = @fac AND b.Status = 'FINAL' AND b.BillDate >= @s AND b.BillDate < @e
             GROUP BY COALESCE(b.PayerTypeCode, CASE b.BillType WHEN 'CREDIT' THEN 'CORP' WHEN 'FREE' THEN 'FREE' ELSE 'CASH' END) ORDER BY SUM(b.NetAmount) DESC", p);
        var modes = await c.QueryAsync(@"
            SELECT m.mode, SUM(m.amount) AS received, COUNT(*) AS receipts FROM (" + MoneyInSql + @") m GROUP BY m.mode ORDER BY SUM(m.amount) DESC", p);
        var sources = await c.QueryAsync(@"
            SELECT m.src AS source, SUM(m.amount) AS received, COUNT(*) AS receipts FROM (" + MoneyInSql + @") m GROUP BY m.src ORDER BY SUM(m.amount) DESC", p);
        var refunds = await c.QueryAsync(@"
            SELECT m.src AS source, m.mode, SUM(m.amount) AS paid, COUNT(*) AS refunds FROM (" + MoneyOutSql + @") m GROUP BY m.src, m.mode ORDER BY SUM(m.amount) DESC", p);
        var cashiers = await c.QueryAsync(@"
            WITH x AS (SELECT byUser, amount, 0 AS outAmount FROM (" + MoneyInSql + @") i UNION ALL SELECT byUser, 0, amount FROM (" + MoneyOutSql + @") o)
            SELECT x.byUser AS username, ISNULL(u.DisplayName, x.byUser) AS name, SUM(x.amount) AS received, SUM(x.outAmount) AS refunded, SUM(x.amount) - SUM(x.outAmount) AS net,
                   SUM(CASE WHEN x.amount > 0 THEN 1 ELSE 0 END) AS receipts
              FROM x LEFT JOIN sec.AppUser u ON u.Username = x.byUser
             GROUP BY x.byUser, u.DisplayName ORDER BY SUM(x.amount) - SUM(x.outAmount) DESC", p);
        var trend = await c.QueryAsync(@"
            WITH n AS (SELECT TOP (@days) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b),
                 d AS (SELECT DATEADD(DAY, i, @from) AS day FROM n),
                 bl AS (SELECT CAST(DATEADD(MINUTE, @off, b.BillDate) AS date) AS day, b.BillKind, b.NetAmount FROM bill.Bill b
                         WHERE b.FacilityId = @fac AND b.Status = 'FINAL' AND b.BillDate >= @s AND b.BillDate < @e),
                 mi AS (SELECT CAST(DATEADD(MINUTE, @off, m.at) AS date) AS day, m.amount FROM (" + MoneyInSql + @") m),
                 mo AS (SELECT CAST(DATEADD(MINUTE, @off, m.at) AS date) AS day, m.amount FROM (" + MoneyOutSql + @") m)
            SELECT CONVERT(char(10), d.day, 23) AS day,
                   ISNULL((SELECT SUM(NetAmount) FROM bl WHERE bl.day = CAST(d.day AS date) AND bl.BillKind = 'OP'), 0) AS op,
                   ISNULL((SELECT SUM(NetAmount) FROM bl WHERE bl.day = CAST(d.day AS date) AND bl.BillKind = 'IP'), 0) AS ip,
                   ISNULL((SELECT SUM(NetAmount) FROM bl WHERE bl.day = CAST(d.day AS date) AND bl.BillKind = 'PH'), 0) AS ph,
                   ISNULL((SELECT SUM(amount) FROM mi WHERE mi.day = CAST(d.day AS date)), 0) AS received,
                   ISNULL((SELECT SUM(amount) FROM mo WHERE mo.day = CAST(d.day AS date)), 0) AS refunded
              FROM d ORDER BY d.day", p);

        var now = await TotalsAsync(c, facilityId, s, e);
        var before = await TotalsAsync(c, facilityId, s.AddDays(-days), s);
        var discount = kinds.Sum(k => (decimal)k.discount);
        return new
        {
            from = f, to = t, days,
            summary = new
            {
                billed = now.Billed, bills = now.Bills, received = now.Collected, refunded = now.Refunded, net = now.Collected - now.Refunded,
                discount, credit = kinds.Sum(k => (decimal)k.credit), due = kinds.Sum(k => (decimal)k.due),
                cancelledBills = (int)cancelled.bills, cancelledAmount = (decimal)cancelled.net,
                before = new { from = f.AddDays(-days), to = f.AddDays(-1), billed = before.Billed, bills = before.Bills, received = before.Collected, refunded = before.Refunded, net = before.Collected - before.Refunded }
            },
            kinds, groups, departments, doctors, payers, modes, sources, refunds, cashiers, trend
        };
    }
}
