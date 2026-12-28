using System.Security.Claims;
using System.Text;
using Dapper;
using Hmis.Api.Data;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Framework;

/// <summary>
/// Work waiting in each module, for the task boards on the home page and module pages (change 040).
/// Each task is a count. The labels, links and colours are in frontend/assets/modules.js (tasks of each module);
/// here only the count and who may see it. A user sees a task when they have any of its permissions (none listed: everyone).
/// Parameters: @f facility, @u user name, @today local date, @dayStart local midnight in UTC, @now UTC.
/// </summary>
public sealed class TaskBoardService
{
    private sealed record Def(string[] Perms, string Sql);

    private const string OpenTicket = "('OPEN', 'ASSIGNED', 'IN_PROGRESS', 'ON_HOLD')";
    private const string MyStores = @"SELECT s.StoreId FROM scm.Store s WHERE EXISTS (SELECT 1 FROM scm.UserStore us JOIN sec.AppUser u ON u.UserId = us.UserId WHERE us.StoreId = s.StoreId AND u.Username = @u)
        OR EXISTS (SELECT 1 FROM sec.UserRole ur JOIN sec.Role ro ON ro.RoleId = ur.RoleId JOIN sec.AppUser u ON u.UserId = ur.UserId WHERE u.Username = @u AND ro.Code = 'ADMIN')
        OR EXISTS (SELECT 1 FROM sec.UserRole ur JOIN sec.RolePermission rp ON rp.RoleId = ur.RoleId JOIN sec.AppUser u ON u.UserId = ur.UserId WHERE u.Username = @u AND rp.PermissionCode = 'scm.masters')";
    private const string MyDoctor = "SELECT d.DoctorId FROM opd.Doctor d JOIN sec.AppUser u ON u.UserId = d.UserId WHERE u.Username = @u";
    private static string BelowReorder(string storeFilter) => $@"SELECT COUNT(*) FROM scm.ItemStoreLevel l JOIN scm.Store s ON s.StoreId = l.StoreId
        WHERE s.FacilityId = @f AND s.IsActive = 1 AND {storeFilter} AND l.ReorderLevel IS NOT NULL
          AND ISNULL((SELECT SUM(b.Qty) FROM scm.StockBatch b WHERE b.StoreId = l.StoreId AND b.ItemId = l.ItemId AND (b.ExpiryDate IS NULL OR b.ExpiryDate >= @today)), 0) < l.ReorderLevel";
    private static string Expiring(string storeFilter, bool expired) => $@"SELECT COUNT(*) FROM scm.StockBatch b JOIN scm.Store s ON s.StoreId = b.StoreId
        WHERE s.FacilityId = @f AND {storeFilter} AND b.Qty > 0 AND b.ExpiryDate IS NOT NULL AND " +
        (expired ? "b.ExpiryDate < @today" : "b.ExpiryDate >= @today AND b.ExpiryDate <= DATEADD(day, 90, @today)");

    private static readonly string[] Opd = { "opd.book", "opd.queue" }, Bill = { "bill.create" }, Emr = { "emr.write", "emr.view" }, Adt = { "ipd.admit", "ipd.masters" },
        Scm = { "scm.stock.view", "scm.masters" }, Assets = { "assets.view", "assets.manage", "mnt.work", "mnt.manage" }, Mnt = { "mnt.work", "mnt.manage" }, All = Array.Empty<string>(),
        Er = { "er.desk", "er.clinical", "er.manage" };
    private const string ErOpen = "('WAITING', 'TRIAGED', 'IN_TREATMENT', 'OBSERVATION')";
    private static readonly string[] Nur = { "nur.chart", "nur.view" };
    /// <summary>Admitted patients whose bed is in one of the user's nursing stations (or every one: "all nursing stations", or an administrator).</summary>
    private const string MyInpatients = @"SELECT a.AdmissionId FROM ipd.Admission a
        JOIN ipd.AdmissionBed ab ON ab.AdmissionId = a.AdmissionId AND ab.ToAt IS NULL
        JOIN ipd.Bed bd ON bd.BedId = ab.BedId JOIN ipd.Room r ON r.RoomId = bd.RoomId JOIN ipd.Ward w ON w.WardId = r.WardId
        WHERE a.FacilityId = @f AND a.Status = 'ADMITTED' AND (
            EXISTS (SELECT 1 FROM ipd.UserNursingAccess x JOIN sec.AppUser u ON u.UserId = x.UserId WHERE u.Username = @u AND x.AllStations = 1)
         OR EXISTS (SELECT 1 FROM sec.UserRole ur JOIN sec.Role ro ON ro.RoleId = ur.RoleId JOIN sec.AppUser u ON u.UserId = ur.UserId WHERE u.Username = @u AND ro.Code = 'ADMIN')
         OR w.NursingStationId IN (SELECT nsu.NursingStationId FROM ipd.NursingStationUser nsu JOIN sec.AppUser u ON u.UserId = nsu.UserId WHERE u.Username = @u))";
    private const string LastVitals = "OUTER APPLY (SELECT TOP 1 v.TakenAt, v.News2, v.News2Red FROM nur.Vitals v WHERE v.AdmissionId = a.AdmissionId AND v.StruckAt IS NULL ORDER BY v.TakenAt DESC) lv";

    private static readonly Dictionary<string, Def> Defs = new(StringComparer.Ordinal)
    {
        // Front office
        ["fo.abha"] = new(new[] { "patient.register", "patient.edit" }, "SELECT COUNT(*) FROM abdm.ProfileShare WHERE FacilityId = @f AND TokenDate = @today AND Status = 'WAITING'"),
        ["fo.appt"] = new(Opd, "SELECT COUNT(*) FROM opd.Appointment WHERE FacilityId = @f AND ApptDate = @today AND Status = 'BOOKED'"),
        ["fo.queue"] = new(Opd, "SELECT COUNT(*) FROM opd.Visit WHERE FacilityId = @f AND VisitDate = @today AND Status IN ('WAITING', 'CALLED')"),
        ["fo.unbilled"] = new(Bill, "SELECT COUNT(*) FROM opd.Visit WHERE FacilityId = @f AND VisitDate = @today AND BillStatus = 'UNBILLED' AND Status <> 'CANCELLED'"),
        ["fo.orders"] = new(Bill, @"SELECT COUNT(DISTINCT o.PatientId) FROM emr.EncounterOrder o JOIN emr.Encounter e ON e.EncounterId = o.EncounterId
            WHERE e.FacilityId = @f AND o.Status = 'ORDERED' AND o.OrderedAt > DATEADD(day, -30, @now)"),
        ["fo.discount"] = new(new[] { "bill.discount.approve" }, "SELECT COUNT(*) FROM bill.DiscountRequest WHERE FacilityId = @f AND Status = 'PENDING'"),
        ["fo.due"] = new(new[] { "bill.create", "bill.cancel" }, "SELECT COUNT(*) FROM bill.Bill WHERE FacilityId = @f AND Status = 'FINAL' AND DueAmount > 0 AND BillDate > DATEADD(day, -30, @now)"),
        ["fo.registered"] = new(new[] { "patient.register", "patient.view" }, "SELECT COUNT(*) FROM pat.Patient WHERE FacilityId = @f AND CreatedAt >= @dayStart"),
        ["fo.billed"] = new(Bill, "SELECT COUNT(*) FROM bill.Bill WHERE FacilityId = @f AND Status = 'FINAL' AND BillDate >= @dayStart"),
        // Doctor workbench (the signed-in doctor's own patients)
        ["doc.waiting"] = new(Emr, $"SELECT COUNT(*) FROM opd.Visit WHERE FacilityId = @f AND VisitDate = @today AND Status IN ('WAITING', 'CALLED', 'IN_CONSULT') AND DoctorId IN ({MyDoctor})"),
        ["doc.drafts"] = new(Emr, $"SELECT COUNT(*) FROM emr.Encounter WHERE FacilityId = @f AND Status = 'DRAFT' AND DoctorId IN ({MyDoctor})"),
        ["doc.referrals"] = new(Emr, $"SELECT COUNT(*) FROM emr.Referral WHERE Status = 'OPEN' AND ToDoctorId IN ({MyDoctor})"),
        ["doc.seen"] = new(Emr, $"SELECT COUNT(*) FROM opd.Visit WHERE FacilityId = @f AND VisitDate = @today AND Status = 'COMPLETED' AND DoctorId IN ({MyDoctor})"),
        // Admissions and beds
        ["adt.urgent"] = new(Adt, "SELECT COUNT(*) FROM emr.AdmissionAdvice WHERE FacilityId = @f AND Status = 'OPEN' AND Urgency = 'URGENT'"),
        ["adt.advice"] = new(Adt, "SELECT COUNT(*) FROM emr.AdmissionAdvice WHERE FacilityId = @f AND Status = 'OPEN'"),
        ["adt.inpatients"] = new(Adt, "SELECT COUNT(*) FROM ipd.Admission WHERE FacilityId = @f AND Status = 'ADMITTED'"),
        ["adt.today"] = new(Adt, "SELECT COUNT(*) FROM ipd.Admission WHERE FacilityId = @f AND Status <> 'CANCELLED' AND AdmittedAt >= @dayStart"),
        ["adt.free"] = new(Adt, @"SELECT COUNT(*) FROM ipd.Bed b WHERE b.FacilityId = @f AND b.Status = 'ACTIVE' AND NOT EXISTS (
            SELECT 1 FROM ipd.AdmissionBed ab JOIN ipd.Admission a ON a.AdmissionId = ab.AdmissionId WHERE ab.BedId = b.BedId AND ab.ToAt IS NULL AND a.Status = 'ADMITTED')"),
        ["adt.blocked"] = new(Adt, "SELECT COUNT(*) FROM ipd.Bed WHERE FacilityId = @f AND Status IN ('MAINTENANCE', 'BLOCKED')"),
        // Samples and laboratory
        ["smp.pending"] = new(new[] { "lab.collect" }, "SELECT COUNT(*) FROM lab.LabOrder WHERE FacilityId = @f AND Status = 'ORDERED'"),
        ["smp.today"] = new(new[] { "lab.collect" }, "SELECT COUNT(*) FROM lab.Sample WHERE FacilityId = @f AND CollectedAt >= @dayStart"),
        // change 098: collected samples not sent to the lab yet, home collections today, dispatches the lab has not received
        ["smp.tosend"] = new(new[] { "lab.collect" }, "SELECT COUNT(*) FROM lab.Sample sm WHERE sm.FacilityId = @f AND sm.Status = 'COLLECTED' AND sm.CollectedPoint IS NOT NULL AND sm.CollectedAt >= DATEADD(DAY, -7, SYSUTCDATETIME()) AND NOT EXISTS (SELECT 1 FROM lab.DispatchSample ds WHERE ds.SampleId = sm.SampleId)"),
        ["smp.home"] = new(new[] { "lab.collect" }, "SELECT COUNT(*) FROM opd.HomeVisit WHERE FacilityId = @f AND ServiceCode = 'SAMPLE' AND VisitDate <= @today AND Status IN ('BOOKED', 'ASSIGNED', 'ON_THE_WAY')"),
        ["lab.dispatches"] = new(new[] { "lab.result", "lab.verify" }, "SELECT COUNT(*) FROM lab.Dispatch WHERE FacilityId = @f AND Status IN ('SENT', 'PARTIAL')"),
        ["lab.receive"] = new(new[] { "lab.result", "lab.verify", "lab.collect" }, "SELECT COUNT(*) FROM lab.LabOrder WHERE FacilityId = @f AND Status = 'COLLECTED'"),
        ["lab.result"] = new(new[] { "lab.result" }, "SELECT COUNT(*) FROM lab.LabOrder WHERE FacilityId = @f AND Status = 'RECEIVED'"),
        ["lab.verify"] = new(new[] { "lab.verify" }, "SELECT COUNT(*) FROM lab.LabOrder WHERE FacilityId = @f AND Status = 'RESULTED'"),
        ["lab.critical"] = new(new[] { "lab.result", "lab.verify" }, @"SELECT COUNT(DISTINCT o.LabOrderId) FROM lab.LabOrder o JOIN lab.Result r ON r.LabOrderId = o.LabOrderId
            WHERE o.FacilityId = @f AND o.Status <> 'CANCELLED' AND r.Flag IN ('LL', 'HH') AND o.OrderedAt > DATEADD(hour, -48, @now)"),
        ["lab.verified"] = new(new[] { "lab.result", "lab.verify" }, "SELECT COUNT(*) FROM lab.LabOrder WHERE FacilityId = @f AND Status = 'VERIFIED' AND VerifiedAt >= @dayStart"),
        // Radiology (change 067)
        ["rad.todo"] = new(new[] { "rad.work", "rad.report", "rad.view" }, "SELECT COUNT(*) FROM rad.Study WHERE FacilityId = @f AND Status IN ('ORDERED', 'SCHEDULED', 'ARRIVED') AND OrderedAt > DATEADD(day, -30, @now)"),
        ["rad.report"] = new(new[] { "rad.report" }, "SELECT COUNT(*) FROM rad.Study WHERE FacilityId = @f AND Status = 'DONE'"),
        ["rad.verify"] = new(new[] { "rad.report" }, "SELECT COUNT(*) FROM rad.Study WHERE FacilityId = @f AND Status = 'REPORTED'"),
        ["rad.critical"] = new(new[] { "rad.report", "rad.work" }, "SELECT COUNT(*) FROM rad.Study WHERE FacilityId = @f AND IsCritical = 1 AND VerifiedAt > DATEADD(hour, -48, @now)"),
        ["bb.emergency"] = new(new[] { "bb.lab", "bb.issue" }, "SELECT COUNT(*) FROM bb.Request WHERE FacilityId = @f AND Status IN ('REQUESTED', 'SAMPLE') AND Priority = 'EMERGENCY'"),
        ["bb.requests"] = new(new[] { "bb.lab", "bb.issue", "bb.view" }, "SELECT COUNT(*) FROM bb.Request WHERE FacilityId = @f AND Status IN ('REQUESTED', 'SAMPLE')"),
        ["bb.totest"] = new(new[] { "bb.lab" }, "SELECT COUNT(*) FROM bb.Donation WHERE FacilityId = @f AND Status IN ('COLLECTED', 'TESTED', 'SEPARATED') AND (TestedAt IS NULL OR GroupedAt IS NULL)"),
        ["bb.torelease"] = new(new[] { "bb.mo" }, "SELECT COUNT(*) FROM bb.Donation n WHERE n.FacilityId = @f AND n.Status <> 'DISCARDED' AND n.GroupedAt IS NOT NULL AND n.TestedAt IS NOT NULL AND EXISTS (SELECT 1 FROM bb.Unit u WHERE u.DonationId = n.DonationId AND u.Status = 'QUARANTINE')"),
        ["bb.samples"] = new(new[] { "bb.lab" }, "SELECT COUNT(*) FROM bb.Request WHERE FacilityId = @f AND Status = 'REQUESTED' AND SampleStatus = 'COLLECTED'"),
        ["bb.reactions"] = new(new[] { "bb.mo" }, "SELECT COUNT(*) FROM bb.Reaction e JOIN bb.Request r ON r.RequestId = e.RequestId WHERE r.FacilityId = @f AND e.ClosedAt IS NULL"),
        ["bb.toinform"] = new(new[] { "bb.mo" }, "SELECT COUNT(*) FROM bb.Donation WHERE FacilityId = @f AND NotifyStatus = 'PENDING'"),
        ["bb.toseparate"] = new(new[] { "bb.lab" }, "SELECT COUNT(*) FROM bb.Donation WHERE FacilityId = @f AND Status IN ('COLLECTED', 'TESTED')"),
        ["bb.expiring"] = new(new[] { "bb.lab", "bb.issue", "bb.view" }, "SELECT COUNT(*) FROM bb.Unit WHERE FacilityId = @f AND Status IN ('AVAILABLE', 'RESERVED', 'QUARANTINE') AND ExpiresAt < DATEADD(day, 3, @now)"),
        ["bb.donors"] = new(new[] { "bb.donor", "bb.view" }, "SELECT COUNT(*) FROM bb.Donation WHERE FacilityId = @f AND CollectionStart >= @dayStart"),
        ["bb.tomo"] = new(new[] { "bb.mo" }, "SELECT COUNT(*) FROM bb.Donation WHERE FacilityId = @f AND Status = 'SCREENING'"),
        ["bb.tempdue"] = new(new[] { "bb.lab", "bb.issue", "bb.donor", "bb.mo" }, "SELECT COUNT(*) FROM bb.Equipment e WHERE e.FacilityId = @f AND e.Status = 'ACTIVE' AND e.LogHours IS NOT NULL AND NOT EXISTS (SELECT 1 FROM bb.TempLog l WHERE l.EquipmentId = e.EquipmentId AND l.ReadAt >= DATEADD(hour, -e.LogHours, @now))"),
        ["bb.equipment"] = new(new[] { "bb.lab", "bb.masters", "bb.mo" }, "SELECT COUNT(*) FROM bb.Equipment WHERE FacilityId = @f AND (Status = 'DOWN' OR (Status = 'ACTIVE' AND CalibrationDue < CAST(DATEADD(hour, 12, @dayStart) AS date)))"),
        ["bb.lowstock"] = new(new[] { "bb.lab", "bb.issue", "bb.masters" }, "SELECT COUNT(*) FROM bb.Supply s WHERE s.FacilityId = @f AND s.IsActive = 1 AND ISNULL((SELECT SUM(l.Balance) FROM bb.SupplyLot l WHERE l.SupplyId = s.SupplyId AND l.Expiry >= CAST(DATEADD(hour, 12, @dayStart) AS date) AND ISNULL(l.LotQc, '') <> 'FAILED'), 0) <= s.ReorderLevel"),
        ["bb.callbacks"] = new(new[] { "bb.donor" }, "SELECT COUNT(*) FROM bb.Donor d CROSS APPLY (SELECT TOP (1) k.Outcome, k.CallbackOn FROM bb.DonorContact k WHERE k.DonorId = d.DonorId ORDER BY k.At DESC) k WHERE d.FacilityId = @f AND d.MayCall = 1 AND k.Outcome IN ('LATER', 'NOT_NOW') AND k.CallbackOn <= CAST(DATEADD(hour, 12, @dayStart) AS date)"),
        ["rad.verified"] = new(new[] { "rad.report", "rad.work", "rad.view" }, "SELECT COUNT(*) FROM rad.Study WHERE FacilityId = @f AND Status = 'VERIFIED' AND VerifiedAt >= @dayStart"),
        // Pharmacy and stores
        ["ph.low"] = new(Scm, BelowReorder("s.StoreType = 'PHARMACY'")),
        ["ph.expiring"] = new(Scm, Expiring("s.StoreType = 'PHARMACY'", false)),
        ["ph.expired"] = new(Scm, Expiring("s.StoreType = 'PHARMACY'", true)),
        // change 096: indents to issue, stock to receive, counts open — in the stores this user works in (all stores for the administrator and masters)
        // change 097: POs waiting for my level, requests to order, POs to receive
        ["inv.toapprove"] = new(new[] { "scm.po.approve" }, @"SELECT COUNT(*) FROM scm.PurchaseOrder o
              CROSS APPLY (SELECT TOP 1 l.RoleCode FROM scm.PoApprovalLevel l WHERE l.FacilityId = o.FacilityId AND l.IsActive = 1 AND l.FromAmount <= o.NetAmount
                             AND NOT EXISTS (SELECT 1 FROM scm.PoApproval a WHERE a.PoId = o.PoId AND a.LevelNo = l.LevelNo AND a.Decision = 'APPROVED' AND a.Superseded = 0)
                            ORDER BY l.LevelNo) nx
             WHERE o.FacilityId = @f AND o.Status = 'PENDING'
               AND EXISTS (SELECT 1 FROM sec.UserRole ur JOIN sec.Role r ON r.RoleId = ur.RoleId JOIN sec.AppUser u ON u.UserId = ur.UserId WHERE u.Username = @u AND r.Code IN (nx.RoleCode, 'ADMIN'))"),
        ["inv.prs"] = new(new[] { "scm.po" }, "SELECT COUNT(*) FROM scm.PurchaseRequest WHERE FacilityId = @f AND Status IN ('SUBMITTED', 'PARTIAL')"),
        ["inv.toget"] = new(new[] { "scm.grn" }, $"SELECT COUNT(*) FROM scm.PurchaseOrder o WHERE o.FacilityId = @f AND o.Status IN ('APPROVED', 'PARTIAL') AND o.StoreId IN ({MyStores})"),
        ["inv.toissue"] = new(new[] { "scm.issue" }, $"SELECT COUNT(*) FROM scm.Indent d WHERE d.FacilityId = @f AND d.Status IN ('SUBMITTED', 'PARTIAL') AND d.ToStoreId IN ({MyStores})"),
        ["inv.toreceive"] = new(new[] { "scm.issue" }, $"SELECT COUNT(*) FROM scm.Transfer x WHERE x.FacilityId = @f AND x.Status = 'SENT' AND x.ToStoreId IN ({MyStores})"),
        ["inv.counts"] = new(new[] { "scm.count", "scm.adjust" }, $"SELECT COUNT(*) FROM scm.StockCount k WHERE k.FacilityId = @f AND k.Status = 'OPEN' AND k.StoreId IN ({MyStores})"),
        ["inv.low"] = new(Scm, BelowReorder("s.StoreType <> 'PHARMACY'")),
        ["inv.expiring"] = new(Scm, Expiring("s.StoreType <> 'PHARMACY'", false)),
        ["inv.expired"] = new(Scm, Expiring("s.StoreType <> 'PHARMACY'", true)),
        // Assets
        ["ast.down"] = new(Assets, "SELECT COUNT(*) FROM ast.Asset WHERE FacilityId = @f AND Status IN ('OUT_OF_ORDER', 'UNDER_REPAIR')"),
        ["ast.ppm"] = new(Assets, "SELECT COUNT(*) FROM ast.Asset WHERE FacilityId = @f AND Status <> 'CONDEMNED' AND NextPpmDue <= DATEADD(day, 30, @today)"),
        ["ast.contract"] = new(Assets, @"SELECT COUNT(*) FROM ast.Asset WHERE FacilityId = @f AND Status <> 'CONDEMNED'
            AND ((ContractType <> 'NONE' AND ContractTill BETWEEN @today AND DATEADD(day, 60, @today)) OR WarrantyTill BETWEEN @today AND DATEADD(day, 60, @today))"),
        ["ast.intake"] = new(new[] { "assets.manage" }, @"SELECT ISNULL(SUM(CASE WHEN q.Left_ > 0 THEN q.Left_ ELSE 0 END), 0) FROM (
            SELECT CAST(x.QtyIn AS int) - (SELECT COUNT(*) FROM ast.Asset a WHERE a.StockTxnId = x.TxnId) AS Left_
              FROM scm.StockTxn x JOIN ast.AssetItem ai ON ai.ItemId = x.ItemId WHERE x.FacilityId = @f AND x.TxnType IN ('OPENING', 'GRN') AND x.QtyIn > 0) q"),
        ["ast.total"] = new(Assets, "SELECT COUNT(*) FROM ast.Asset WHERE FacilityId = @f AND Status <> 'CONDEMNED'"),
        // Complaints and maintenance
        ["mnt.unassigned"] = new(Mnt, "SELECT COUNT(*) FROM mnt.Ticket WHERE FacilityId = @f AND Status = 'OPEN'"),
        ["mnt.late"] = new(Mnt, $"SELECT COUNT(*) FROM mnt.Ticket WHERE FacilityId = @f AND Status IN {OpenTicket} AND @now > ResolveBy"),
        ["mnt.mine"] = new(Mnt, $"SELECT COUNT(*) FROM mnt.Ticket WHERE FacilityId = @f AND Status IN {OpenTicket} AND AssignedTo = @u"),
        ["mnt.ppm"] = new(Mnt, $"SELECT COUNT(*) FROM mnt.Ticket WHERE FacilityId = @f AND Status IN {OpenTicket} AND Kind = 'PPM'"),
        ["my.complaints"] = new(All, $"SELECT COUNT(*) FROM mnt.Ticket WHERE FacilityId = @f AND Status IN {OpenTicket} AND RaisedBy = @u"),
        ["my.confirm"] = new(All, "SELECT COUNT(*) FROM mnt.Ticket WHERE FacilityId = @f AND Status = 'RESOLVED' AND RaisedBy = @u"),
        // HRMS hiring (change 081)
        // MRF (change 082): approved with no job opening yet (HR) · waiting for my approval · mine returned for correction
        ["hr.reqcheck"] = new(new[] { "hr.hiring.manage" }, "SELECT COUNT(*) FROM hr.Requisition r WHERE r.FacilityId = @f AND r.Status = 'APPROVED' AND NOT EXISTS (SELECT 1 FROM hr.Opening o WHERE o.RequisitionId = r.RequisitionId)"),
        ["hr.reqapprove"] = new(new[] { "hr.hiring.approve", "hr.hiring.request", "hr.hiring.manage" }, @"SELECT COUNT(*) FROM hr.Requisition r WHERE r.FacilityId = @f AND r.Status = 'PENDING' AND EXISTS (
              SELECT 1 FROM hr.MrfApproval a JOIN hr.MrfApprover p ON p.AuthorityCode = a.AuthorityCode AND p.IsActive = 1 AND p.FacilityId = r.FacilityId
                       AND p.Username = @u AND (p.DepartmentId IS NULL OR p.DepartmentId = r.DepartmentId)
               WHERE a.RequisitionId = r.RequisitionId AND a.Cycle = r.Cycle AND a.Status = 'PENDING')"),
        // HRMS part 2 (change 100): induction items overdue, probation ending, leave waiting for me, yesterday's missing punches
        ["hr.induct"] = new(new[] { "hr.time.manage" }, @"SELECT COUNT(*) FROM hr.Employee e WHERE e.FacilityId = @f AND e.IsActive = 1 AND e.DateOfJoining >= DATEADD(DAY, -365, @today)
            AND EXISTS (SELECT 1 FROM hr.InductionItem i WHERE i.FacilityId = e.FacilityId AND i.IsActive = 1 AND (i.StaffCategoryCode IS NULL OR i.StaffCategoryCode = e.StaffCategoryCode)
                AND DATEADD(DAY, i.DueDays, e.DateOfJoining) < @today AND NOT EXISTS (SELECT 1 FROM hr.InductionDone x WHERE x.EmployeeId = e.EmployeeId AND x.ItemId = i.ItemId))"),
        ["hr.probation"] = new(new[] { "hr.time.manage" }, @"SELECT COUNT(*) FROM hr.Employee e WHERE e.FacilityId = @f AND e.IsActive = 1 AND e.DateOfJoining IS NOT NULL
            AND ISNULL(e.ProbationStatus, 'PROBATION') IN ('PROBATION', 'EXTENDED')
            AND COALESCE(e.ProbationEndDate, DATEADD(MONTH, ISNULL((SELECT ProbationMonths FROM hr.TimeSetting s WHERE s.FacilityId = e.FacilityId), 6), e.DateOfJoining)) <= DATEADD(DAY, 30, @today)"),
        ["hr.leaveme"] = new(Array.Empty<string>(), @"SELECT COUNT(*) FROM hr.LeaveApplication la WHERE la.FacilityId = @f AND la.Status = 'PENDING'
            AND (la.ApproverEmployeeId = (SELECT EmployeeId FROM sec.AppUser WHERE Username = @u)
                 OR (la.ApproverEmployeeId IS NULL AND EXISTS (SELECT 1 FROM sec.UserRole ur JOIN sec.RolePermission rp ON rp.RoleId = ur.RoleId JOIN sec.AppUser u ON u.UserId = ur.UserId WHERE u.Username = @u AND rp.PermissionCode = 'hr.time.manage')))
            AND la.EmployeeId <> ISNULL((SELECT EmployeeId FROM sec.AppUser WHERE Username = @u), 0)"),
        ["hr.missing"] = new(new[] { "hr.time.manage" }, "SELECT COUNT(*) FROM hr.Attendance a JOIN hr.Employee e ON e.EmployeeId = a.EmployeeId WHERE e.FacilityId = @f AND a.WorkDate = DATEADD(DAY, -1, @today) AND a.Status = 'MISSING'"),
        // payroll (change 101): claims waiting for me, payroll months not locked
        ["hr.claimme"] = new(Array.Empty<string>(), @"SELECT COUNT(*) FROM hr.Reimbursement cl WHERE cl.FacilityId = @f AND cl.Status = 'PENDING'
            AND (cl.ApproverEmployeeId = (SELECT EmployeeId FROM sec.AppUser WHERE Username = @u)
                 OR (cl.ApproverEmployeeId IS NULL AND EXISTS (SELECT 1 FROM sec.UserRole ur JOIN sec.RolePermission rp ON rp.RoleId = ur.RoleId JOIN sec.AppUser u ON u.UserId = ur.UserId WHERE u.Username = @u AND rp.PermissionCode = 'hr.payroll.manage')))
            AND cl.EmployeeId <> ISNULL((SELECT EmployeeId FROM sec.AppUser WHERE Username = @u), 0)"),
        ["hr.payrun"] = new(new[] { "hr.payroll.manage" }, "SELECT COUNT(*) FROM hr.PayRun WHERE FacilityId = @f AND Status = 'DRAFT'"),
        ["hr.paytopay"] = new(new[] { "hr.payroll.manage" }, "SELECT COUNT(*) FROM hr.PayRun WHERE FacilityId = @f AND Status = 'LOCKED'"),
        // growth and separation (change 102)
        ["hr.apprself"] = new(Array.Empty<string>(), @"SELECT COUNT(*) FROM hr.Appraisal a JOIN hr.AppraisalCycle y ON y.CycleId = a.CycleId WHERE y.FacilityId = @f AND y.Status = 'OPEN' AND a.Status = 'SELF'
            AND a.EmployeeId = (SELECT EmployeeId FROM sec.AppUser WHERE Username = @u)"),
        ["hr.apprteam"] = new(Array.Empty<string>(), @"SELECT COUNT(*) FROM hr.Appraisal a JOIN hr.AppraisalCycle y ON y.CycleId = a.CycleId WHERE y.FacilityId = @f AND y.Status = 'OPEN' AND a.Status = 'MANAGER'
            AND a.ManagerEmployeeId = (SELECT EmployeeId FROM sec.AppUser WHERE Username = @u)"),
        ["hr.apprhr"] = new(new[] { "hr.people.manage" }, "SELECT COUNT(*) FROM hr.Appraisal a JOIN hr.AppraisalCycle y ON y.CycleId = a.CycleId WHERE y.FacilityId = @f AND y.Status = 'OPEN' AND a.Status = 'HR'"),
        ["hr.creds"] = new(new[] { "hr.people.manage" }, @"SELECT COUNT(*) FROM hr.Credential cr JOIN hr.Employee e ON e.EmployeeId = cr.EmployeeId WHERE e.FacilityId = @f AND e.IsActive = 1 AND cr.ExpiresOn <= DATEADD(DAY, 60, @today)
            AND NOT EXISTS (SELECT 1 FROM hr.Credential n WHERE n.EmployeeId = cr.EmployeeId AND n.TypeId = cr.TypeId AND n.IssuedOn > cr.IssuedOn)"),
        ["hr.resign"] = new(new[] { "hr.people.manage" }, "SELECT COUNT(*) FROM hr.Separation WHERE FacilityId = @f AND Status = 'SUBMITTED'"),
        ["hr.nodues"] = new(Array.Empty<string>(), @"SELECT COUNT(DISTINCT s.SeparationId) FROM hr.Separation s JOIN hr.Employee e ON e.EmployeeId = s.EmployeeId JOIN hr.NoDues n ON n.SeparationId = s.SeparationId
             WHERE s.FacilityId = @f AND s.Status = 'ACCEPTED' AND n.Cleared = 0
               AND ((n.Area = 'DEPT' AND e.ReportsToEmployeeId = (SELECT EmployeeId FROM sec.AppUser WHERE Username = @u))
                 OR (n.Area NOT IN ('DEPT', 'HR') AND EXISTS (SELECT 1 FROM sec.UserRole ur JOIN sec.RolePermission rp ON rp.RoleId = ur.RoleId JOIN sec.AppUser u ON u.UserId = ur.UserId WHERE u.Username = @u AND rp.PermissionCode IN ('hr.nodues', 'hr.people.manage')))
                 OR (n.Area = 'HR' AND EXISTS (SELECT 1 FROM sec.UserRole ur JOIN sec.RolePermission rp ON rp.RoleId = ur.RoleId JOIN sec.AppUser u ON u.UserId = ur.UserId WHERE u.Username = @u AND rp.PermissionCode = 'hr.people.manage')))"),
        ["hr.relieve"] = new(new[] { "hr.people.manage" }, "SELECT COUNT(*) FROM hr.Separation WHERE FacilityId = @f AND Status = 'ACCEPTED' AND LastWorkingDay < @today"),
        ["hr.myreq"] = new(new[] { "hr.hiring.request", "hr.hiring.manage" }, "SELECT COUNT(*) FROM hr.Requisition WHERE FacilityId = @f AND RaisedBy = @u AND Status = 'RETURNED'"),
        ["hr.new"] = new(new[] { "hr.hiring.manage", "hr.hiring.reviewall" }, "SELECT COUNT(*) FROM hr.Application WHERE FacilityId = @f AND Stage = 'APPLIED'"),
        // front desk (change 088): registration tokens waiting, today's check-ups not arrived, home visits today not done
        ["fo.regq"] = new(new[] { "opd.book", "patient.register" }, "SELECT COUNT(*) FROM opd.RegToken WHERE FacilityId = @f AND TokenDate = @today AND QueueCode = 'REG' AND Status = 'WAITING'"),
        // change 089: waiting for sample collection, waiting at the pharmacy counter (handed in, not yet ready)
        ["lab.queue"] = new(new[] { "lab.collect" }, "SELECT COUNT(*) FROM opd.RegToken WHERE FacilityId = @f AND TokenDate = @today AND QueueCode = 'LAB' AND Status = 'WAITING'"),
        ["phm.queue"] = new(new[] { "phm.counter", "phm.ipissue" }, "SELECT COUNT(*) FROM opd.RegToken WHERE FacilityId = @f AND TokenDate = @today AND QueueCode = 'PHARM' AND Status = 'WAITING'"),
        ["fo.checkups"] = new(new[] { "opd.book", "patient.register" }, "SELECT COUNT(*) FROM opd.CheckupBooking WHERE FacilityId = @f AND BookDate = @today AND Status IN ('BOOKED', 'ARRIVED')"),
        ["fo.homecare"] = new(new[] { "opd.book", "patient.register", "opd.view" }, "SELECT COUNT(*) FROM opd.HomeVisit WHERE FacilityId = @f AND VisitDate <= @today AND Status IN ('BOOKED', 'ASSIGNED', 'ON_THE_WAY')"),
        // refunds (change 087): waiting for my approval (my role is in the matrix row of the amount, or I am an administrator), approved and to be paid
        ["fo.refunds"] = new(new[] { "bill.view", "bill.create", "bill.discount.approve", "masters.billing" }, @"SELECT COUNT(*) FROM bill.Refund r
             WHERE r.FacilityId = @f AND r.Status = 'PENDING' AND r.RequestedBy <> @u
               AND EXISTS (SELECT 1 FROM sec.AppUser au JOIN sec.UserRole ur ON ur.UserId = au.UserId
                            WHERE au.Username = @u AND (ur.RoleId IN (SELECT rr.RoleId FROM bill.RefundRule rr WHERE rr.FacilityId = r.FacilityId AND ISNULL(rr.UpToAmount, -1) = ISNULL(r.RuleLimit, -1))
                                                        OR ur.RoleId IN (SELECT RoleId FROM sec.Role WHERE Code = 'ADMIN')))"),
        ["fo.refundpay"] = new(new[] { "bill.create" }, "SELECT COUNT(*) FROM bill.Refund WHERE FacilityId = @f AND Status = 'APPROVED'"),
        // health plans (change 090): plans in force ending within 30 days and not renewed; people covered today
        ["hp.expiring"] = new(new[] { "plan.enrol", "plan.manage" }, @"SELECT COUNT(*) FROM hp.Enrolment e WHERE e.FacilityId = @f AND e.Status = 'ACTIVE' AND e.EndDate >= @today
              AND e.EndDate < DATEADD(day, 30, @today) AND NOT EXISTS (SELECT 1 FROM hp.Enrolment r WHERE r.RenewedFrom = e.EnrolmentId AND r.Status = 'ACTIVE')"),
        ["hp.active"] = new(new[] { "plan.enrol", "plan.manage", "bill.create" }, @"SELECT COUNT(*) FROM hp.EnrolmentMember m JOIN hp.Enrolment e ON e.EnrolmentId = m.EnrolmentId
             WHERE e.FacilityId = @f AND e.Status = 'ACTIVE' AND e.StartDate <= @today AND e.EndDate >= @today"),
        // CRM (change 107): lead follow-ups due for me (or nobody), new leads not yet called, patient reminders due, hot leads open
        ["crm.mine"] = new(new[] { "crm.leads", "crm.manage" }, @"SELECT COUNT(*) FROM crm.FollowUp f WHERE f.FacilityId = @f AND f.Status = 'OPEN' AND f.Kind = 'LEAD' AND f.DueDate <= @today
              AND (f.AssignedUserId IS NULL OR f.AssignedUserId = (SELECT UserId FROM sec.AppUser WHERE Username = @u))"),
        ["crm.new"] = new(new[] { "crm.leads", "crm.manage" }, "SELECT COUNT(*) FROM crm.Lead WHERE FacilityId = @f AND Stage = 'NEW'"),
        ["crm.reminders"] = new(new[] { "crm.leads", "crm.manage" }, @"SELECT (SELECT COUNT(*) FROM crm.FollowUp WHERE FacilityId = @f AND Status = 'OPEN' AND Kind <> 'LEAD' AND DueDate <= @today)
              + (SELECT COUNT(*) FROM emr.Encounter e WHERE e.FacilityId = @f AND e.Status = 'FINAL' AND e.FollowUpDate BETWEEN DATEADD(day, -3, @today) AND DATEADD(day, 1, @today)
                   AND NOT EXISTS (SELECT 1 FROM crm.FollowUp x WHERE x.Source = 'OPD' AND x.SourceRef = e.EncounterId))"),
        ["crm.hot"] = new(new[] { "crm.view", "crm.leads", "crm.manage" }, "SELECT COUNT(*) FROM crm.Lead WHERE FacilityId = @f AND Priority = 'HOT' AND Stage NOT IN ('CONVERTED', 'LOST')"),
        // CRM part 2 (change 108): my visits planned today, my tasks (MDL) due, referrers of mine due a visit, payout statements to approve
        ["crm.visits"] = new(new[] { "crm.field", "crm.manage" }, @"SELECT COUNT(*) FROM crm.FieldVisit v JOIN sec.AppUser u ON u.UserId = v.UserId WHERE v.FacilityId = @f AND u.Username = @u
              AND v.Status = 'PLANNED' AND v.VisitDate = @today"),
        ["crm.mdl"] = new(Array.Empty<string>(), @"SELECT COUNT(*) FROM crm.Task t JOIN crm.TaskAssignee a ON a.TaskId = t.TaskId JOIN sec.AppUser u ON u.UserId = a.UserId
              WHERE t.FacilityId = @f AND t.Status = 'OPEN' AND a.DoneAt IS NULL AND u.Username = @u AND t.DueDate <= @today"),
        ["crm.visitdue"] = new(new[] { "crm.field", "crm.manage" }, @"SELECT COUNT(*) FROM crm.Referrer x JOIN sec.AppUser u ON u.UserId = x.OwnerUserId
              WHERE x.FacilityId = @f AND x.IsActive = 1 AND u.Username = @u AND x.VisitEveryDays IS NOT NULL
                AND NOT EXISTS (SELECT 1 FROM crm.FieldVisit v WHERE v.ReferrerId = x.ReferrerId AND ((v.Status = 'DONE' AND DATEADD(day, x.VisitEveryDays, v.VisitDate) > @today) OR (v.Status = 'PLANNED' AND v.VisitDate >= @today)))"),
        ["crm.payapprove"] = new(new[] { "crm.payout" }, "SELECT COUNT(*) FROM crm.Payout WHERE FacilityId = @f AND Status IN ('DRAFT', 'APPROVED')"),
        // critical care (change 115)
        ["icu.patients"] = new(new[] { "icu.view", "icu.chart", "icu.score" }, @"SELECT COUNT(*) FROM ipd.Admission a JOIN ipd.AdmissionBed ab ON ab.AdmissionId = a.AdmissionId AND ab.ToAt IS NULL JOIN ipd.Bed bd ON bd.BedId = ab.BedId
              JOIN ipd.BedType bt ON bt.BedTypeId = bd.BedTypeId WHERE a.FacilityId = @f AND a.Status = 'ADMITTED' AND bt.IsCritical = 1"),
        ["icu.due"] = new(new[] { "icu.chart" }, @"SELECT COUNT(*) FROM ipd.Admission a JOIN ipd.AdmissionBed ab ON ab.AdmissionId = a.AdmissionId AND ab.ToAt IS NULL JOIN ipd.Bed bd ON bd.BedId = ab.BedId
              JOIN ipd.BedType bt ON bt.BedTypeId = bd.BedTypeId WHERE a.FacilityId = @f AND a.Status = 'ADMITTED' AND bt.IsCritical = 1
              AND NOT EXISTS (SELECT 1 FROM icu.Flowsheet x WHERE x.AdmissionId = a.AdmissionId AND x.HourAt >= DATEADD(hour, -2, @now))"),
        ["icu.high"] = new(new[] { "icu.view", "icu.chart", "icu.score" }, @"SELECT COUNT(*) FROM ipd.Admission a JOIN ipd.AdmissionBed ab ON ab.AdmissionId = a.AdmissionId AND ab.ToAt IS NULL JOIN ipd.Bed bd ON bd.BedId = ab.BedId
              JOIN ipd.BedType bt ON bt.BedTypeId = bd.BedTypeId WHERE a.FacilityId = @f AND a.Status = 'ADMITTED' AND bt.IsCritical = 1
              AND (SELECT TOP 1 x.News2 FROM icu.Flowsheet x WHERE x.AdmissionId = a.AdmissionId ORDER BY x.HourAt DESC) >= 7"),
        // operation theatre (change 114)
        ["ot.requests"] = new(new[] { "ot.schedule" }, "SELECT COUNT(*) FROM ot.Surgery WHERE FacilityId = @f AND Status IN ('REQUESTED', 'POSTPONED')"),
        ["ot.today"] = new(new[] { "ot.view", "ot.schedule", "ot.nurse", "ot.request" }, @"SELECT COUNT(*) FROM ot.Surgery WHERE FacilityId = @f AND Status IN ('SCHEDULED', 'IN_OT')
              AND ScheduledStart >= @dayStart AND ScheduledStart < DATEADD(day, 1, @dayStart)"),
        ["ot.checklist"] = new(new[] { "ot.nurse" }, @"SELECT COUNT(*) FROM ot.Surgery s WHERE s.FacilityId = @f
              AND (s.Status = 'IN_OT' OR (s.Status = 'SCHEDULED' AND s.ScheduledStart < DATEADD(day, 1, @dayStart))) AND (SELECT COUNT(*) FROM ot.Checklist c WHERE c.SurgeryId = s.SurgeryId) < 3"),
        ["ot.tobill"] = new(new[] { "ot.bill" }, @"SELECT COUNT(*) FROM ot.Surgery s WHERE s.FacilityId = @f AND s.Status = 'DONE' AND s.AdmissionId IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM bill.IpCharge x WHERE x.AdmissionId = s.AdmissionId AND x.AutoKey LIKE CONCAT('OT:', s.SurgeryId, ':%') AND x.Status = 'ACTIVE')"),
        ["ot.pac"] = new(new[] { "ot.anaes" }, "SELECT COUNT(*) FROM ot.Surgery s WHERE s.FacilityId = @f AND " + Hmis.Api.Ot.OtService.PacDue),
        ["ot.recovery"] = new(new[] { "ot.nurse" }, "SELECT COUNT(*) FROM ot.Surgery s WHERE s.FacilityId = @f AND " + Hmis.Api.Ot.OtService.RecoveryDue),
        // CRM part 3 (change 112): complaints late, complaints given to me, discharged patients with no feedback
        ["crm.grvlate"] = new(new[] { "crm.grievance", "crm.manage" }, "SELECT COUNT(*) FROM crm.Grievance WHERE FacilityId = @f AND Status IN ('OPEN', 'IN_PROGRESS') AND DueAt < @now"),
        ["crm.grvmine"] = new(new[] { "crm.grievance", "crm.manage" }, @"SELECT COUNT(*) FROM crm.Grievance g JOIN sec.AppUser u ON u.UserId = g.OwnerUserId
              WHERE g.FacilityId = @f AND g.Status IN ('OPEN', 'IN_PROGRESS') AND u.Username = @u"),
        ["crm.grvnew"] = new(new[] { "crm.manage" }, "SELECT COUNT(*) FROM crm.Grievance WHERE FacilityId = @f AND Status = 'OPEN' AND OwnerUserId IS NULL"),
        ["crm.fbip"] = new(new[] { "crm.feedback", "crm.manage" }, @"SELECT COUNT(*) FROM ipd.Admission a WHERE a.FacilityId = @f AND a.Status = 'DISCHARGED' AND a.DischargedAt >= DATEADD(day, -7, @now)
              AND NOT EXISTS (SELECT 1 FROM crm.Feedback x WHERE x.AdmissionId = a.AdmissionId)"),
        // patient records (change 086): pairs that look like one person, not yet merged or set aside
        ["fo.dups"] = new(new[] { "patient.merge" }, @"SELECT COUNT(*) FROM pat.Patient a JOIN pat.Patient b ON a.PatientId < b.PatientId AND a.FacilityId = b.FacilityId
              AND a.DateOfBirth = b.DateOfBirth AND (a.Mobile = b.Mobile OR a.SearchName = b.SearchName)
             WHERE a.FacilityId = @f AND a.MergedIntoPatientId IS NULL AND b.MergedIntoPatientId IS NULL
               AND NOT EXISTS (SELECT 1 FROM pat.NotDuplicate n WHERE n.PatientA = a.PatientId AND n.PatientB = b.PatientId)"),
        // CBT (change 084): writing the exam now; psychometric profiles waiting for review
        ["hr.cbtlive"] = new(new[] { "hr.cbt.manage", "hr.cbt.view" }, @"SELECT COUNT(*) FROM hr.CbtAttempt t JOIN hr.Application a ON a.ApplicationId = t.ApplicationId
              WHERE a.FacilityId = @f AND t.Status IN ('IN_PROGRESS', 'SUBMITTING') AND DATEADD(minute, t.DurationMinutes, t.StartedAt) > @now"),
        ["hr.psych"] = new(new[] { "hr.cbt.psych" }, @"SELECT COUNT(*) FROM hr.CbtAttempt t JOIN hr.Application a ON a.ApplicationId = t.ApplicationId
              WHERE a.FacilityId = @f AND t.Status = 'COMPLETED' AND t.Psych IS NOT NULL AND ISNULL(t.PsyStatus, 'REOPENED') <> 'REVIEWED'"),
        // candidate review (change 083): pending review within my assigned scope
        ["hr.review"] = new(new[] { "hr.hiring.review" }, @"SELECT COUNT(*) FROM hr.Application a JOIN hr.Opening o ON o.OpeningId = a.OpeningId WHERE a.FacilityId = @f AND a.Stage = 'APPLIED'
              AND EXISTS (SELECT 1 FROM hr.ReviewScope s WHERE s.FacilityId = a.FacilityId AND s.Username = @u AND s.IsActive = 1
                  AND (s.StaffCategoryCode IS NULL OR s.StaffCategoryCode = o.StaffCategoryCode) AND (s.DepartmentId IS NULL OR s.DepartmentId = o.DepartmentId)
                  AND (s.SubDepartment IS NULL OR s.SubDepartment = a.SubDepartment))"),
        ["hr.myint"] = new(new[] { "hr.hiring.interview", "hr.hiring.approve", "hr.hiring.manage" }, "SELECT COUNT(*) FROM hr.Interview i JOIN hr.Application a ON a.ApplicationId = i.ApplicationId WHERE a.FacilityId = @f AND i.Result = 'PENDING' AND i.InterviewerUser = @u"),
        ["hr.inttoday"] = new(new[] { "hr.hiring.manage" }, "SELECT COUNT(*) FROM hr.Interview i JOIN hr.Application a ON a.ApplicationId = i.ApplicationId WHERE a.FacilityId = @f AND i.Result = 'PENDING' AND i.ScheduledAt >= @dayStart AND i.ScheduledAt < DATEADD(day, 1, @dayStart)"),
        ["hr.selected"] = new(new[] { "hr.hiring.manage" }, "SELECT COUNT(*) FROM hr.Application WHERE FacilityId = @f AND Stage = 'SELECTED'"),
        ["hr.offered"] = new(new[] { "hr.hiring.manage" }, "SELECT COUNT(*) FROM hr.Application WHERE FacilityId = @f AND Stage = 'OFFERED'"),
        ["hr.docs"] = new(new[] { "hr.hiring.manage" }, "SELECT COUNT(*) FROM hr.ApplicationDoc d JOIN hr.Application a ON a.ApplicationId = d.ApplicationId WHERE a.FacilityId = @f AND d.Status = 'RECEIVED' AND a.Stage IN ('OFFERED', 'ACCEPTED')"),
        ["hr.joining"] = new(new[] { "hr.hiring.manage" }, "SELECT COUNT(*) FROM hr.Application WHERE FacilityId = @f AND Stage = 'ACCEPTED' AND OfferJoiningDate <= DATEADD(day, 7, @today)"),
        // Emergency (change 041)
        ["er.untriaged"] = new(Er, "SELECT COUNT(*) FROM er.Visit WHERE FacilityId = @f AND Status = 'WAITING'"),
        ["er.unseen"] = new(Er, "SELECT COUNT(*) FROM er.Visit WHERE FacilityId = @f AND Status = 'TRIAGED'"),
        ["er.red"] = new(Er, $"SELECT COUNT(*) FROM er.Visit WHERE FacilityId = @f AND Status IN {ErOpen} AND TriageLevel = 'RED'"),
        ["er.police"] = new(Er, "SELECT COUNT(*) FROM er.Visit WHERE FacilityId = @f AND IsMlc = 1 AND PoliceInformedAt IS NULL AND Status <> 'CANCELLED' AND ArrivedAt > DATEADD(day, -3, @now)"),
        ["er.observation"] = new(Er, "SELECT COUNT(*) FROM er.Visit WHERE FacilityId = @f AND Status = 'OBSERVATION'"),
        ["er.inside"] = new(Er, $"SELECT COUNT(*) FROM er.Visit WHERE FacilityId = @f AND Status IN {ErOpen}"),
        ["er.today"] = new(Er, "SELECT COUNT(*) FROM er.Visit WHERE FacilityId = @f AND Status <> 'CANCELLED' AND ArrivedAt >= @dayStart"),
        // Nursing (change 043)
        ["nur.neworders"] = new(Nur, $@"SELECT COUNT(*) FROM ipd.Admission a WHERE a.AdmissionId IN ({MyInpatients}) AND (
            EXISTS (SELECT 1 FROM nur.MedOrder m WHERE m.AdmissionId = a.AdmissionId AND m.Status = 'ACTIVE' AND m.AckAt IS NULL)
         OR EXISTS (SELECT 1 FROM nur.[Order] o WHERE o.AdmissionId = a.AdmissionId AND o.Status = 'ORDERED' AND o.AckAt IS NULL))"),
        ["nur.overdue"] = new(Nur, $@"SELECT (SELECT COUNT(*) FROM nur.MedOrder m JOIN nur.MedOrderTime t ON t.MedOrderId = m.MedOrderId
              CROSS APPLY (SELECT DATEADD(minute, DATEDIFF(minute, CAST('00:00' AS time), t.AtTime), @dayStart) AS At) s
             WHERE m.AdmissionId IN ({MyInpatients}) AND m.Status = 'ACTIVE' AND m.IsPrn = 0 AND m.IsStat = 0
               AND s.At >= m.StartAt AND (m.EndAt IS NULL OR s.At < m.EndAt) AND s.At < DATEADD(minute, -60, @now)
               AND DATEDIFF(day, m.StartDate, @today) % m.IntervalDays = 0
               AND NOT EXISTS (SELECT 1 FROM nur.MedAdmin x WHERE x.MedOrderId = m.MedOrderId AND x.ScheduledAt = s.At AND x.StruckAt IS NULL))
          + (SELECT COUNT(*) FROM nur.MedOrder m WHERE m.AdmissionId IN ({MyInpatients}) AND m.Status = 'ACTIVE' AND m.IsStat = 1 AND m.StartAt < DATEADD(minute, -30, @now)
               AND NOT EXISTS (SELECT 1 FROM nur.MedAdmin x WHERE x.MedOrderId = m.MedOrderId AND x.StruckAt IS NULL))"),
        ["nur.vitals"] = new(Nur, $@"SELECT COUNT(*) FROM ipd.Admission a {LastVitals} WHERE a.AdmissionId IN ({MyInpatients}) AND (lv.TakenAt IS NULL
            OR (lv.News2 >= 7 AND lv.TakenAt < DATEADD(minute, -15, @now)) OR ((lv.News2 >= 5 OR lv.News2Red = 1) AND lv.TakenAt < DATEADD(hour, -1, @now))
            OR (lv.News2 = 0 AND lv.News2Red = 0 AND lv.TakenAt < DATEADD(hour, -12, @now)) OR (ISNULL(lv.News2, 1) BETWEEN 1 AND 4 AND lv.News2Red = 0 AND lv.TakenAt < DATEADD(hour, -4, @now)))"),
        ["nur.high"] = new(Nur, $"SELECT COUNT(*) FROM ipd.Admission a {LastVitals} WHERE a.AdmissionId IN ({MyInpatients}) AND (lv.News2 >= 5 OR lv.News2Red = 1)"),
        ["nur.tests"] = new(Nur, $"SELECT COUNT(*) FROM nur.[Order] o WHERE o.AdmissionId IN ({MyInpatients}) AND o.Status = 'ORDERED'"),
        ["nur.patients"] = new(Nur, $"SELECT COUNT(*) FROM ipd.Admission a WHERE a.AdmissionId IN ({MyInpatients})"),
        // change 093: bed bookings due in the next day, bookings overdue, beds kept for patients, pre-authorisations waiting on the payer for 4 hours or with a query
        ["adt.bookings"] = new(new[] { "ipd.admit" }, "SELECT COUNT(*) FROM ipd.BedBooking WHERE FacilityId = @f AND Status = 'BOOKED' AND ExpectedAt >= DATEADD(hour, -6, @now) AND ExpectedAt < DATEADD(hour, 24, @now)"),
        ["adt.overdue"] = new(new[] { "ipd.admit" }, "SELECT COUNT(*) FROM ipd.BedBooking WHERE FacilityId = @f AND Status = 'BOOKED' AND ExpectedAt < DATEADD(hour, -6, @now)"),
        ["adt.retained"] = new(new[] { "ipd.admit" }, "SELECT COUNT(*) FROM ipd.BedRetention r JOIN ipd.Bed b ON b.BedId = r.BedId WHERE b.FacilityId = @f AND r.ReleasedAt IS NULL"),
        ["adt.preauth"] = new(new[] { "ipd.preauth" }, "SELECT COUNT(*) FROM ipd.PreAuth WHERE FacilityId = @f AND (Status = 'QUERY' OR (Status IN ('SENT', 'ENHANCEMENT') AND LastEventAt < DATEADD(hour, -4, @now)))"),
        // change 092: what the pharmacy issued and the ward has not received; patients with no diet set; returns the pharmacy has to check
        ["nur.receive"] = new(Nur, $@"SELECT COUNT(*) FROM ipd.PharmacyIndent i WHERE i.AdmissionId IN ({MyInpatients}) AND EXISTS (SELECT 1 FROM ipd.PharmacyIssue x JOIN ipd.PharmacyIndentLine l ON l.LineId = x.LineId
              WHERE l.IndentId = i.IndentId AND (i.ReceivedAt IS NULL OR x.IssuedAt > i.ReceivedAt))"),
        ["nur.nodiet"] = new(Nur, $"SELECT COUNT(*) FROM ipd.Admission a WHERE a.AdmissionId IN ({MyInpatients}) AND NOT EXISTS (SELECT 1 FROM nur.DietOrder d WHERE d.AdmissionId = a.AdmissionId AND d.EndAt IS NULL)"),
        // change 095: today's OPD prescriptions not yet sold, answered queries, queries waiting for the doctor
        ["phm.rx"] = new(new[] { "phm.sale" }, @"SELECT COUNT(*) FROM emr.Encounter e JOIN opd.Visit v ON v.VisitId = e.VisitId LEFT JOIN phm.RxReview r ON r.EncounterId = e.EncounterId
              WHERE v.FacilityId = @f AND e.Status = 'FINAL' AND v.VisitDate = @today
                AND EXISTS (SELECT 1 FROM emr.EncounterMedicine m WHERE m.EncounterId = e.EncounterId) AND (r.Status IS NULL OR r.Status IN ('REVIEWED', 'ANSWERED'))"),
        ["phm.answered"] = new(new[] { "phm.sale" }, "SELECT COUNT(*) FROM phm.RxReview r JOIN emr.Encounter e ON e.EncounterId = r.EncounterId JOIN opd.Visit v ON v.VisitId = e.VisitId WHERE v.FacilityId = @f AND r.Status = 'ANSWERED'"),
        ["doc.rxquery"] = new(Emr, $"SELECT COUNT(*) FROM phm.RxReview r JOIN emr.Encounter e ON e.EncounterId = r.EncounterId WHERE r.Status = 'QUERY' AND e.DoctorId IN ({MyDoctor})"),
        ["phm.returns"] = new(new[] { "phm.ipissue" }, "SELECT COUNT(*) FROM ipd.PharmacyReturn WHERE FacilityId = @f AND Status = 'REQUESTED'"),
        ["nur.forms"] = new(Nur, $@"SELECT COUNT(*) FROM ipd.Admission a
            JOIN nur.FormSetting s ON s.FacilityId = a.FacilityId AND s.IsEnabled = 1 AND s.Due IN ('admission', 'every') AND s.Hours IS NOT NULL
            OUTER APPLY (SELECT MAX(x.At) AS LastAt FROM (SELECT e.At FROM nur.FormEntry e WHERE e.AdmissionId = a.AdmissionId AND e.FormCode = s.FormCode AND e.StruckAt IS NULL
                         UNION ALL SELECT n.At FROM nur.Assessment n WHERE n.AdmissionId = a.AdmissionId AND n.Kind = s.FormCode) x) l
            WHERE a.AdmissionId IN ({MyInpatients}) AND ((s.Due = 'admission' AND l.LastAt IS NULL AND DATEADD(hour, s.Hours, a.AdmittedAt) < @now)
               OR (s.Due = 'every' AND DATEADD(hour, s.Hours, ISNULL(l.LastAt, a.AdmittedAt)) < @now))"),
        ["nur.sign"] = new(Nur, $@"SELECT COUNT(*) FROM nur.FormEntry e JOIN nur.FormSetting s ON s.FacilityId = e.FacilityId AND s.FormCode = e.FormCode AND s.CountersignPerm = 'nur.chart'
            WHERE e.AdmissionId IN ({MyInpatients}) AND e.CountersignedAt IS NULL AND e.StruckAt IS NULL AND e.By_ <> @u"),
        ["doc.sign"] = new(Emr, $@"SELECT COUNT(*) FROM nur.FormEntry e JOIN nur.FormSetting s ON s.FacilityId = e.FacilityId AND s.FormCode = e.FormCode AND s.CountersignPerm = 'emr.write'
            JOIN ipd.Admission a ON a.AdmissionId = e.AdmissionId AND a.Status = 'ADMITTED' WHERE e.CountersignedAt IS NULL AND e.StruckAt IS NULL AND a.DoctorId IN ({MyDoctor})"),
        // change 091: the doctor's patients in Emergency now; discharged in the last 30 days without a final discharge summary
        ["doc.er"] = new(Emr, $"SELECT COUNT(*) FROM er.Visit WHERE FacilityId = @f AND Status IN ('WAITING', 'TRIAGED', 'IN_TREATMENT', 'OBSERVATION') AND DoctorId IN ({MyDoctor})"),
        ["doc.dsum"] = new(Emr, $@"SELECT COUNT(*) FROM ipd.Admission a WHERE a.FacilityId = @f AND a.Status = 'DISCHARGED' AND a.DischargedAt >= DATEADD(day, -30, @now) AND a.DoctorId IN ({MyDoctor})
              AND NOT EXISTS (SELECT 1 FROM emr.DischargeSummary s WHERE s.AdmissionId = a.AdmissionId AND s.Status = 'FINAL')"),
        ["doc.inpatients"] = new(Emr, $"SELECT COUNT(*) FROM ipd.Admission WHERE FacilityId = @f AND Status = 'ADMITTED' AND DoctorId IN ({MyDoctor})"),
        // Studio
        ["fx.failed"] = new(new[] { "fx.messages.manage" }, "SELECT COUNT(*) FROM fx.MessageOutbox WHERE Status = 'FAILED' AND CreatedAt > DATEADD(day, -7, @now)"),
    };

    private readonly Db _db;
    private readonly int _off;
    private readonly ILogger<TaskBoardService> _log;
    public TaskBoardService(Db db, IConfiguration cfg, ILogger<TaskBoardService> log) { _db = db; _off = cfg.GetValue("Hospital:UtcOffsetMinutes", 330); _log = log; }

    public static bool Allowed(ClaimsPrincipal u, string key) =>
        Defs.TryGetValue(key, out var d) && (d.Perms.Length == 0 || u.HasClaim("role", "ADMIN") || d.Perms.Any(p => u.HasClaim("perm", p)));

    /// <summary>Counts of the asked tasks this user may see, in one round trip. Unknown or forbidden keys are left out.</summary>
    public async Task<Dictionary<string, int>> CountsAsync(IEnumerable<string> keys, ClaimsPrincipal user, int facilityId, string username)
    {
        var ks = keys.Select(k => k.Trim()).Where(k => k.Length > 0).Distinct().Where(k => Allowed(user, k)).Take(80).ToList();
        var result = new Dictionary<string, int>();
        if (ks.Count == 0) return result;
        var local = DateTime.UtcNow.AddMinutes(_off);
        var p = new DynamicParameters(new { f = facilityId, u = username, today = local.Date, dayStart = local.Date.AddMinutes(-_off), now = DateTime.UtcNow });
        await using var c = await _db.OpenAsync();
        var sb = new StringBuilder("SELECT ");
        for (var i = 0; i < ks.Count; i++) sb.Append(i == 0 ? "" : ", ").Append('(').Append(Defs[ks[i]].Sql).Append(") AS c").Append(i);
        try
        {
            var row = (IDictionary<string, object>)await c.QuerySingleAsync(sb.ToString(), p);
            for (var i = 0; i < ks.Count; i++) result[ks[i]] = Convert.ToInt32(row["c" + i] ?? 0);
        }
        catch (SqlException)
        {
            // A module whose tables are not there yet (its change script not run): count the rest one by one.
            foreach (var k in ks)
            {
                try { result[k] = await c.ExecuteScalarAsync<int>(Defs[k].Sql, p); }
                catch (SqlException ex) { _log.LogDebug(ex, "Task count {Key} failed", k); }
            }
        }
        return result;
    }
}
