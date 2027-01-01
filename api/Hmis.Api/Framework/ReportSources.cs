using Hmis.Api.Auth;

namespace Hmis.Api.Framework;

/// <summary>
/// The data views reports can be built on. Each view is fixed SQL written here (never typed by users),
/// with the columns a report may show, filter, group and total. Every view carries FacilityId so a report
/// only sees its own hospital's rows. Dates are in hospital time (@off = minutes ahead of UTC).
/// Column values are shown as text people read (names, not codes), and filters compare against those.
/// Same views in assets/report-offline.js for offline test mode.
/// </summary>
public static class ReportSources
{
    public sealed record Col(string Key, string Label, string Type, string? Pick = null, string[]? Options = null);

    /// <param name="Perms">Any one of these permissions (or ADMIN) may read the view. Empty = any signed-in user.</param>
    /// <param name="Facility">The view has a FacilityId column (built-in views and forms). A SQL query gets @FacilityId instead.</param>
    /// <param name="QueryParams">A SQL query's own @parameters, asked when a report on it runs.</param>
    /// <param name="UsesDates">A SQL query that takes @FromDate and @ToDate: the date range goes to the query.</param>
    public sealed record Source(string Key, string Name, string Description, string[] Perms, string DateKey, string Sql, IReadOnlyList<Col> Columns,
        bool Facility = true, IReadOnlyList<QueryParamDef>? QueryParams = null, bool UsesDates = false, bool IsQuery = false);

    private static Col T(string k, string l, string? pick = null, params string[] opts) => new(k, l, "text", pick, opts.Length > 0 ? opts : null);
    private static Col N(string k, string l) => new(k, l, "number");
    private static Col M(string k, string l) => new(k, l, "money");
    private static Col D(string k, string l) => new(k, l, "date");
    private static Col DT(string k, string l) => new(k, l, "datetime");

    private const string Look = "(SELECT TOP 1 lv.Name FROM core.LookupValue lv WHERE lv.TypeCode = '{0}' AND lv.Code = {1})";
    private static string L(string type, string expr) => string.Format(Look, type, expr);

    public static readonly IReadOnlyList<Source> All = new List<Source>
    {
        new("patients", "Patients registered", "Every registered patient: identity, contact, address (with district and PIN), family, who pays and registration details.",
            new[] { Permissions.PatientView }, "registeredOn", $@"
            SELECT p.FacilityId, p.Uhid AS uhid, {L("TITLE", "p.TitleCode")} AS title, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS patientName,
                   p.FirstName AS firstName, p.LastName AS lastName,
                   {L("GENDER", "p.GenderCode")} AS gender, p.DateOfBirth AS dob, CASE WHEN p.IsDobEstimated = 1 THEN 'Yes' ELSE 'No' END AS dobEstimated,
                   DATEDIFF(year, p.DateOfBirth, CAST(DATEADD(minute, @off, SYSUTCDATETIME()) AS date))
                     - CASE WHEN DATEADD(year, DATEDIFF(year, p.DateOfBirth, CAST(DATEADD(minute, @off, SYSUTCDATETIME()) AS date)), p.DateOfBirth) > CAST(DATEADD(minute, @off, SYSUTCDATETIME()) AS date) THEN 1 ELSE 0 END AS ageYears,
                   CASE WHEN p.DateOfBirth IS NULL THEN NULL
                        WHEN DATEDIFF(year, p.DateOfBirth, SYSUTCDATETIME()) < 1 THEN 'Under 1' WHEN DATEDIFF(year, p.DateOfBirth, SYSUTCDATETIME()) < 13 THEN '1-12'
                        WHEN DATEDIFF(year, p.DateOfBirth, SYSUTCDATETIME()) < 19 THEN '13-18' WHEN DATEDIFF(year, p.DateOfBirth, SYSUTCDATETIME()) < 41 THEN '19-40'
                        WHEN DATEDIFF(year, p.DateOfBirth, SYSUTCDATETIME()) < 61 THEN '41-60' ELSE '61 and above' END AS ageGroup,
                   {L("MARITAL", "p.MaritalCode")} AS maritalStatus, {L("BLOOD", "p.BloodGroupCode")} AS bloodGroup,
                   {L("RELIGION", "p.ReligionCode")} AS religion, {L("OCCUPATION", "p.OccupationCode")} AS occupation, {L("EDUCATION", "p.EducationCode")} AS education,
                   {L("LANGUAGE", "p.PreferredLanguageCode")} AS language, {L("NATIONALITY", "p.NationalityCode")} AS nationality,
                   p.Mobile AS mobile, p.AltPhone AS altPhone, p.Email AS email,
                   CONCAT_WS(', ', a.Line1, a.Line2) AS address, a.Locality AS locality, a.City AS city, a.District AS district,
                   {L("STATE", "a.StateCode")} AS state, a.Pin AS pin, {L("COUNTRY", "a.CountryCode")} AS country,
                   p.FatherName AS fatherName, p.MotherName AS motherName, p.SpouseName AS spouseName,
                   k.Name AS contactPerson, {L("RELATION", "k.RelationCode")} AS contactRelation, k.Phone AS contactPhone,
                   {L("PAYER_TYPE", "ISNULL(pp.PayerTypeCode, pp.PayerType)")} AS payerType, pp.Reason AS freeReason, py.Name AS payerName, {L("GOV_SCHEME", "pp.SchemeCode")} AS scheme,
                   pp.PolicyNumber AS policyNumber, pp.MemberId AS memberId, pp.EmployeeCode AS employeeCode, pp.ValidTill AS payerValidTill,
                   CASE WHEN p.AbhaNumber IS NULL THEN 'No' ELSE 'Yes' END AS hasAbha, p.AbhaAddress AS abhaAddress,
                   {L("REF_SOURCE", "p.ReferralSourceCode")} AS referralSource, p.ReferredBy AS referredBy,
                   CASE WHEN p.IsVip = 1 THEN 'Yes' ELSE 'No' END AS vip, CASE WHEN p.IsDeceased = 1 THEN 'Yes' ELSE 'No' END AS deceased,
                   p.Remarks AS remarks,
                   CAST(DATEADD(minute, @off, p.CreatedAt) AS date) AS registeredOn, DATEADD(minute, @off, p.CreatedAt) AS registeredAt, p.CreatedBy AS registeredBy,
                   DATEADD(minute, @off, p.UpdatedAt) AS updatedAt, p.UpdatedBy AS updatedBy
              FROM pat.Patient p
              LEFT JOIN pat.PatientAddress a ON a.PatientId = p.PatientId AND a.AddressType = 'PRESENT'
              OUTER APPLY (SELECT TOP 1 x.Name, x.RelationCode, x.Phone FROM pat.PatientKin x WHERE x.PatientId = p.PatientId ORDER BY x.IsEmergencyContact DESC, x.SortOrder, x.PatientKinId) k
              OUTER APPLY (SELECT TOP 1 x.PayerType, x.PayerTypeCode, x.Reason, x.PayerId, x.SchemeCode, x.PolicyNumber, x.MemberId, x.EmployeeCode, x.ValidTill FROM pat.PatientPayer x
                            WHERE x.PatientId = p.PatientId AND x.IsActive = 1 ORDER BY x.IsDefault DESC, x.PatientPayerId DESC) pp
              LEFT JOIN core.Payer py ON py.PayerId = pp.PayerId
             WHERE p.MergedIntoPatientId IS NULL",
            new[] { T("uhid", "UHID"), T("title", "Title", "lookup:TITLE"), T("patientName", "Patient"), T("firstName", "First name"), T("lastName", "Last name"),
                    T("gender", "Gender", "lookup:GENDER"), D("dob", "Date of birth"), T("dobEstimated", "Date of birth estimated", null, "Yes", "No"), N("ageYears", "Age (years)"),
                    T("ageGroup", "Age group", null, "Under 1", "1-12", "13-18", "19-40", "41-60", "61 and above"),
                    T("maritalStatus", "Marital status", "lookup:MARITAL"), T("bloodGroup", "Blood group", "lookup:BLOOD"), T("religion", "Religion", "lookup:RELIGION"),
                    T("occupation", "Occupation", "lookup:OCCUPATION"), T("education", "Education", "lookup:EDUCATION"), T("language", "Preferred language", "lookup:LANGUAGE"),
                    T("nationality", "Nationality", "lookup:NATIONALITY"),
                    T("mobile", "Mobile"), T("altPhone", "Other phone"), T("email", "Email"),
                    T("address", "Address (house, street)"), T("locality", "Locality"), T("city", "City"), T("district", "District"), T("state", "State", "lookup:STATE"),
                    T("pin", "PIN code"), T("country", "Country", "lookup:COUNTRY"),
                    T("fatherName", "Father's name"), T("motherName", "Mother's name"), T("spouseName", "Spouse's name"),
                    T("contactPerson", "Contact person"), T("contactRelation", "Contact's relation", "lookup:RELATION"), T("contactPhone", "Contact's phone"),
                    T("payerType", "Who pays", "lookup:PAYER_TYPE"), T("payerName", "Company / insurer", "payer"), T("scheme", "Government scheme", "lookup:GOV_SCHEME"),
                    T("policyNumber", "Policy / card no."), T("memberId", "Member ID"), T("employeeCode", "Employee code"), D("payerValidTill", "Cover valid till"),
                    T("freeReason", "Free care reason"),
                    T("hasAbha", "Has ABHA", null, "Yes", "No"), T("abhaAddress", "ABHA address"),
                    T("referralSource", "How they heard of us", "lookup:REF_SOURCE"), T("referredBy", "Referred by"),
                    T("vip", "VIP", null, "Yes", "No"), T("deceased", "Deceased", null, "Yes", "No"), T("remarks", "Remarks"),
                    D("registeredOn", "Registered on"), DT("registeredAt", "Registered at"), T("registeredBy", "Registered by"),
                    DT("updatedAt", "Last changed at"), T("updatedBy", "Last changed by") }),

        new("opd_visits", "OPD visits", "Each out-patient visit: token, doctor, visit type, status and billing.",
            new[] { Permissions.OpdBook, Permissions.OpdQueue, Permissions.OpdMasters }, "visitDate", $@"
            SELECT v.FacilityId, v.VisitNo AS visitNo, v.VisitDate AS visitDate, v.TokenNo AS tokenNo, p.Uhid AS uhid,
                   CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS patientName, {L("GENDER", "p.GenderCode")} AS gender,
                   d.FullName AS doctor, dep.Name AS department,
                   CASE v.VisitCategory WHEN 'ER' THEN 'Emergency' WHEN 'DAYCARE' THEN 'Day care' ELSE 'OPD' END AS visitCategory,
                   CASE v.VisitType WHEN 'NEW' THEN 'New' WHEN 'FOLLOWUP' THEN 'Follow-up' WHEN 'EMERGENCY' THEN 'Emergency' ELSE 'Free follow-up' END AS visitType,
                   CASE v.Status WHEN 'WAITING' THEN 'Waiting' WHEN 'CALLED' THEN 'Called' WHEN 'IN_CONSULT' THEN 'In consultation'
                        WHEN 'COMPLETED' THEN 'Completed' ELSE 'Cancelled' END AS status,
                   CASE v.BillStatus WHEN 'UNBILLED' THEN 'Not billed' WHEN 'BILLED' THEN 'Billed' ELSE 'Free' END AS billStatus,
                   v.Fee AS fee, DATEADD(minute, @off, v.ArrivedAt) AS arrivedAt,
                   CASE WHEN v.StartedAt IS NULL THEN NULL ELSE DATEDIFF(minute, v.ArrivedAt, v.StartedAt) END AS waitMinutes,
                   CASE WHEN v.AppointmentId IS NULL THEN 'Walk-in' ELSE 'Appointment' END AS arrival, v.CreatedBy AS createdBy
              FROM opd.Visit v JOIN pat.Patient p ON p.PatientId = v.PatientId
              JOIN opd.Doctor d ON d.DoctorId = v.DoctorId JOIN core.Department dep ON dep.DepartmentId = v.DepartmentId",
            new[] { T("visitNo", "Visit no."), D("visitDate", "Visit date"), N("tokenNo", "Token"), T("uhid", "UHID"), T("patientName", "Patient"),
                    T("gender", "Gender", "lookup:GENDER"), T("doctor", "Doctor", "doctor"), T("department", "Department", "department"),
                    T("visitCategory", "Visit category", null, "OPD", "Emergency", "Day care"),
                    T("visitType", "Visit type", null, "New", "Follow-up", "Free follow-up", "Emergency"),
                    T("status", "Status", null, "Waiting", "Called", "In consultation", "Completed", "Cancelled"),
                    T("billStatus", "Billing", null, "Not billed", "Billed", "Free"), M("fee", "Fee"), DT("arrivedAt", "Arrived at"),
                    N("waitMinutes", "Wait (minutes)"), T("arrival", "Came by", null, "Walk-in", "Appointment"), T("createdBy", "Token issued by") }),

        new("appointments", "Appointments", "Appointments booked, with the doctor, source and outcome.",
            new[] { Permissions.OpdBook, Permissions.OpdQueue, Permissions.OpdMasters }, "apptDate", $@"
            SELECT a.FacilityId, a.ApptDate AS apptDate, CONVERT(varchar(5), a.StartTime, 108) AS apptTime, d.FullName AS doctor, dep.Name AS department,
                   COALESCE(p.Uhid, '') AS uhid, CASE WHEN p.PatientId IS NULL THEN a.ProvisionalName ELSE CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) END AS patientName,
                   COALESCE(p.Mobile, a.ProvisionalMobile) AS mobile,
                   CASE a.Source WHEN 'DESK' THEN 'Front desk' WHEN 'PHONE' THEN 'Phone' WHEN 'ONLINE' THEN 'Online' ELSE 'Referral' END AS source,
                   CASE a.Status WHEN 'BOOKED' THEN 'Booked' WHEN 'ARRIVED' THEN 'Arrived' WHEN 'CANCELLED' THEN 'Cancelled' ELSE 'No-show' END AS status,
                   a.CreatedBy AS bookedBy
              FROM opd.Appointment a JOIN opd.Doctor d ON d.DoctorId = a.DoctorId JOIN core.Department dep ON dep.DepartmentId = d.DepartmentId
              LEFT JOIN pat.Patient p ON p.PatientId = a.PatientId",
            new[] { D("apptDate", "Date"), T("apptTime", "Time"), T("doctor", "Doctor", "doctor"), T("department", "Department", "department"),
                    T("uhid", "UHID"), T("patientName", "Patient"), T("mobile", "Mobile"),
                    T("source", "Booked through", null, "Front desk", "Phone", "Online", "Referral"),
                    T("status", "Status", null, "Booked", "Arrived", "Cancelled", "No-show"), T("bookedBy", "Booked by") }),

        new("op_bills", "OP bills", "OP bills with amounts, payer, collection and dues.",
            new[] { Permissions.BillCreate, Permissions.BillCancel, Permissions.BillDiscountApprove, Permissions.MastersBilling }, "billDate", $@"
            SELECT b.FacilityId, b.BillNo AS billNo, CAST(DATEADD(minute, @off, b.BillDate) AS date) AS billDate, DATEADD(minute, @off, b.BillDate) AS billedAt,
                   p.Uhid AS uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS patientName,
                   COALESCE(py.Name, {L("GOV_SCHEME", "b.SchemeCode")}, 'Self-paying') AS payer, COALESCE(t.Name, 'Hospital price') AS tariff,
                   {L("PAYER_TYPE", "b.PayerTypeCode")} AS payerType, CASE b.BillType WHEN 'CREDIT' THEN 'Credit' WHEN 'FREE' THEN 'Free' ELSE 'Cash' END AS billType,
                   b.FreeAmount AS free,
                   b.GrossAmount AS gross, b.DiscountAmount AS discount, b.TaxAmount AS tax, b.NetAmount AS net, b.PaidAmount AS paid,
                   b.CreditAmount AS credit, b.DueAmount AS due, b.DiscountReason AS discountReason,
                   CASE b.Status WHEN 'FINAL' THEN 'Final' ELSE 'Cancelled' END AS status, b.CreatedBy AS billedBy
              FROM bill.Bill b JOIN pat.Patient p ON p.PatientId = b.PatientId
              LEFT JOIN core.Payer py ON py.PayerId = b.PayerId LEFT JOIN bill.Tariff t ON t.TariffId = b.TariffId",
            new[] { T("billNo", "Bill no."), D("billDate", "Bill date"), DT("billedAt", "Billed at"), T("uhid", "UHID"), T("patientName", "Patient"),
                    T("payer", "Payer", "payer"), T("payerType", "Who pays", "lookup:PAYER_TYPE"), T("billType", "Bill type", null, "Cash", "Credit", "Free"),
                    T("tariff", "Tariff"), M("gross", "Gross"), M("discount", "Discount"), M("tax", "GST"), M("net", "Net"),
                    M("paid", "Paid"), M("credit", "Credit to payer"), M("free", "Free (hospital bears)"), M("due", "Due from patient"), T("discountReason", "Discount reason"),
                    T("status", "Status", null, "Final", "Cancelled"), T("billedBy", "Billed by") }),

        new("op_bill_lines", "Billed services", "Each service on OP bills: group, doctor, department, quantity and amounts. Revenue shares an OP package out over its services by their price in the package.",
            new[] { Permissions.BillCreate, Permissions.BillCancel, Permissions.BillDiscountApprove, Permissions.MastersBilling }, "billDate", $@"
            SELECT b.FacilityId, b.BillNo AS billNo, CAST(DATEADD(minute, @off, b.BillDate) AS date) AS billDate,
                   p.Uhid AS uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS patientName,
                   l.ServiceCode AS serviceCode, l.ServiceName AS serviceName, {L("SERVICE_GROUP", "s.GroupCode")} AS serviceGroup, st.Name AS serviceType,
                   d.FullName AS doctor, dep.Name AS department, l.Qty AS qty, l.UnitPrice AS unitPrice, l.GrossAmount AS gross,
                   l.DiscountAmount AS discount, l.TaxAmount AS tax, l.NetAmount AS net,
                   pl.ServiceName AS package,
                   CASE WHEN l.PackageLineNo IS NOT NULL THEN l.PackageShare WHEN s.GroupCode = 'OPPKG' THEN 0 ELSE l.NetAmount END AS revenue,
                   COALESCE(py.Name, {L("GOV_SCHEME", "b.SchemeCode")}, 'Self-paying') AS payer,
                   CASE b.Status WHEN 'FINAL' THEN 'Final' ELSE 'Cancelled' END AS status, b.CreatedBy AS billedBy
              FROM bill.BillLine l JOIN bill.Bill b ON b.BillId = l.BillId JOIN pat.Patient p ON p.PatientId = b.PatientId
              LEFT JOIN bill.BillLine pl ON pl.BillId = l.BillId AND pl.[LineNo] = l.PackageLineNo
              JOIN bill.Service s ON s.ServiceId = l.ServiceId LEFT JOIN bill.ServiceType st ON st.ServiceTypeId = s.ServiceTypeId
              LEFT JOIN opd.Doctor d ON d.DoctorId = l.DoctorId LEFT JOIN core.Department dep ON dep.DepartmentId = COALESCE(d.DepartmentId, s.DepartmentId)
              LEFT JOIN core.Payer py ON py.PayerId = b.PayerId",
            new[] { T("billNo", "Bill no."), D("billDate", "Bill date"), T("uhid", "UHID"), T("patientName", "Patient"), T("serviceCode", "Service code"),
                    T("serviceName", "Service"), T("serviceGroup", "Service group", "lookup:SERVICE_GROUP"), T("serviceType", "Service type"),
                    T("doctor", "Doctor", "doctor"), T("department", "Department", "department"), N("qty", "Qty"), M("unitPrice", "Rate"), M("gross", "Gross"),
                    M("discount", "Discount"), M("tax", "GST"), M("net", "Net"), T("package", "In OP package"),
                    M("revenue", "Revenue (packages shared out)"), T("payer", "Payer", "payer"),
                    T("status", "Status", null, "Final", "Cancelled"), T("billedBy", "Billed by") }),

        new("receipts", "Receipts (collections)", "Money received against OP bills, by mode and collector.",
            new[] { Permissions.BillCreate, Permissions.BillCancel, Permissions.BillDiscountApprove, Permissions.MastersBilling }, "receivedOn", $@"
            SELECT b.FacilityId, r.ReceiptNo AS receiptNo, CAST(DATEADD(minute, @off, r.ReceivedAt) AS date) AS receivedOn, DATEADD(minute, @off, r.ReceivedAt) AS receivedAt,
                   b.BillNo AS billNo, p.Uhid AS uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS patientName,
                   CASE r.Mode WHEN 'CASH' THEN 'Cash' WHEN 'CARD' THEN 'Card' WHEN 'UPI' THEN 'UPI' WHEN 'CHEQUE' THEN 'Cheque' ELSE 'Bank transfer' END AS mode,
                   r.Amount AS amount, r.Reference AS reference, r.ReceivedBy AS receivedBy,
                   CASE r.Status WHEN 'ACTIVE' THEN 'Active' ELSE 'Cancelled' END AS status
              FROM bill.Payment r JOIN bill.Bill b ON b.BillId = r.BillId JOIN pat.Patient p ON p.PatientId = b.PatientId",
            new[] { T("receiptNo", "Receipt no."), D("receivedOn", "Date"), DT("receivedAt", "Received at"), T("billNo", "Bill no."), T("uhid", "UHID"),
                    T("patientName", "Patient"), T("mode", "Mode", null, "Cash", "Card", "UPI", "Cheque", "Bank transfer"), M("amount", "Amount"),
                    T("reference", "Reference"), T("receivedBy", "Received by"), T("status", "Status", null, "Active", "Cancelled") }),

        new("services", "Service master", "Services with prices, GST, groups and investigation set-up.",
            new[] { Permissions.BillCreate, Permissions.MastersBilling, Permissions.BillCancel, Permissions.BillDiscountApprove }, "", $@"
            SELECT s.FacilityId, s.Code AS code, s.Name AS name, {L("SERVICE_GROUP", "s.GroupCode")} AS serviceGroup, st.Name AS serviceType, dep.Name AS department,
                   s.Price AS price, s.GstPercent AS gstPercent, s.SacCode AS sacCode,
                   CASE s.PerformedAt WHEN 'OUT' THEN 'Sent out' ELSE 'In-house' END AS performedAt, s.OutsourceLab AS outsourceLab,
                   {L("SAMPLE_TYPE", "s.SampleTypeCode")} AS sampleType,
                   COALESCE(s.TatCollectMin, 0) + COALESCE(s.TatReceiveMin, 0) + COALESCE(s.TatReportMin, 0) + COALESCE(s.TatApproveMin, 0) AS tatMinutes,
                   CASE WHEN s.IsActive = 1 THEN 'Active' ELSE 'Inactive' END AS status
              FROM bill.Service s LEFT JOIN bill.ServiceType st ON st.ServiceTypeId = s.ServiceTypeId LEFT JOIN core.Department dep ON dep.DepartmentId = s.DepartmentId",
            new[] { T("code", "Code"), T("name", "Service"), T("serviceGroup", "Group", "lookup:SERVICE_GROUP"), T("serviceType", "Type"), T("department", "Department", "department"),
                    M("price", "Hospital price"), N("gstPercent", "GST %"), T("sacCode", "SAC"), T("performedAt", "Performed", null, "In-house", "Sent out"),
                    T("outsourceLab", "Out-source lab"), T("sampleType", "Sample", "lookup:SAMPLE_TYPE"), N("tatMinutes", "Turnaround (min)"),
                    T("status", "Status", null, "Active", "Inactive") }),

        new("assets", "Asset register", "Every asset of every team (biomedical, IT, engineering, housekeeping, transport): where it is, its state, warranty, AMC / CMC and maintenance.",
            new[] { Permissions.AssetsView, Permissions.AssetsManage, Permissions.MntWork, Permissions.MntManage }, "registeredOn", @"
            SELECT a.FacilityId, a.AssetNo AS assetNo, a.Name AS name, v.Name AS team, k.Name AS category, a.Make AS make, a.Model AS model, a.SerialNo AS serialNo, a.TagNo AS tagNo,
                   d.Name AS department, a.Location AS location, a.Custodian AS custodian,
                   CASE a.Status WHEN 'IN_USE' THEN 'In use' WHEN 'IN_STORE' THEN 'In store' WHEN 'UNDER_REPAIR' THEN 'Under repair' WHEN 'OUT_OF_ORDER' THEN 'Out of order' ELSE 'Condemned' END AS status,
                   CASE a.Criticality WHEN 'HIGH' THEN 'High' WHEN 'LOW' THEN 'Low' ELSE 'Medium' END AS criticality,
                   a.PurchaseDate AS purchaseDate, a.InstallDate AS installDate, a.Cost AS cost, sv.Name AS supplier, a.WarrantyTill AS warrantyTill,
                   CASE a.ContractType WHEN 'AMC' THEN 'AMC' WHEN 'CMC' THEN 'CMC' ELSE 'None' END AS contract, cv.Name AS contractVendor, a.ContractTill AS contractTill, a.ContractCost AS contractCost,
                   a.PpmMonths AS ppmMonths, a.LastPpmDate AS lastPpm, a.NextPpmDue AS nextPpm,
                   CASE WHEN a.StockTxnId IS NULL THEN 'No' ELSE 'Yes' END AS fromStores,
                   (SELECT COUNT(*) FROM mnt.Ticket t WHERE t.AssetId = a.AssetId AND t.Kind <> 'PPM') AS complaints,
                   (SELECT ISNULL(SUM(p.Value), 0) FROM mnt.TicketPart p JOIN mnt.Ticket t ON t.TicketId = p.TicketId WHERE t.AssetId = a.AssetId) AS sparesValue,
                   CAST(DATEADD(minute, @off, a.CreatedAt) AS date) AS registeredOn
              FROM ast.Asset a JOIN ast.Category k ON k.CategoryId = a.CategoryId JOIN ast.Vertical v ON v.Code = k.VerticalCode
              LEFT JOIN core.Department d ON d.DepartmentId = a.DepartmentId LEFT JOIN scm.Vendor sv ON sv.VendorId = a.SupplierId LEFT JOIN scm.Vendor cv ON cv.VendorId = a.ContractVendorId",
            new[] { T("assetNo", "Asset no."), T("name", "Asset"), T("team", "Team"), T("category", "Category"), T("make", "Make"), T("model", "Model"), T("serialNo", "Serial no."),
                    T("tagNo", "Tag no."), T("department", "Department", "department"), T("location", "Location"), T("custodian", "Custodian"),
                    T("status", "Status", null, "In use", "In store", "Under repair", "Out of order", "Condemned"), T("criticality", "Criticality", null, "High", "Medium", "Low"),
                    D("purchaseDate", "Purchased"), D("installDate", "Installed"), M("cost", "Cost"), T("supplier", "Supplier"), D("warrantyTill", "Warranty till"),
                    T("contract", "Contract", null, "None", "AMC", "CMC"), T("contractVendor", "Contract vendor"), D("contractTill", "Contract till"), M("contractCost", "Contract cost"),
                    N("ppmMonths", "PPM every (months)"), D("lastPpm", "Last PPM"), D("nextPpm", "Next PPM due"), T("fromStores", "Received through Stores", null, "Yes", "No"),
                    N("complaints", "Complaints"), M("sparesValue", "Spares used"), D("registeredOn", "Registered on") }),

        new("maint_jobs", "Complaints and maintenance jobs", "Every complaint, service request and preventive maintenance job: team, asset, priority, who did it, response and resolution times, spares.",
            new[] { Permissions.AssetsView, Permissions.AssetsManage, Permissions.MntWork, Permissions.MntManage }, "raisedOn", @"
            SELECT t.FacilityId, t.TicketNo AS ticketNo, CASE t.Kind WHEN 'BREAKDOWN' THEN 'Breakdown' WHEN 'SERVICE' THEN 'Service request' ELSE 'Preventive maintenance' END AS kind,
                   v.Name AS team, a.AssetNo AS assetNo, a.Name AS assetName, k.Name AS category, d.Name AS department, t.Location AS location, t.Title AS title, t.Priority AS priority,
                   CASE t.Status WHEN 'OPEN' THEN 'Open' WHEN 'ASSIGNED' THEN 'Assigned' WHEN 'IN_PROGRESS' THEN 'In progress' WHEN 'ON_HOLD' THEN 'On hold'
                        WHEN 'RESOLVED' THEN 'Resolved' WHEN 'CLOSED' THEN 'Closed' ELSE 'Cancelled' END AS status,
                   CASE WHEN t.AssetDown = 1 THEN 'Yes' ELSE 'No' END AS assetDown,
                   CAST(DATEADD(minute, @off, t.RaisedAt) AS date) AS raisedOn, DATEADD(minute, @off, t.RaisedAt) AS raisedAt, ISNULL(ru.DisplayName, t.RaisedBy) AS raisedBy,
                   ISNULL(au.DisplayName, t.AssignedTo) AS assignedTo, DATEADD(minute, @off, t.ResolvedAt) AS resolvedAt,
                   DATEDIFF(minute, t.RaisedAt, t.RespondedAt) AS responseMinutes, DATEDIFF(minute, t.RaisedAt, t.ResolvedAt) AS resolutionMinutes,
                   CASE WHEN t.Status = 'CANCELLED' THEN NULL WHEN ISNULL(t.ResolvedAt, SYSUTCDATETIME()) > t.ResolveBy THEN 'Yes' ELSE 'No' END AS late,
                   CASE WHEN t.ByVendor = 1 THEN 'Yes' ELSE 'No' END AS byVendor, t.Cause AS cause, t.Resolution AS resolution,
                   (SELECT ISNULL(SUM(p.Value), 0) FROM mnt.TicketPart p WHERE p.TicketId = t.TicketId) AS sparesValue, t.LabourCost AS labourCost, CAST(t.Rating AS int) AS rating
              FROM mnt.Ticket t JOIN ast.Vertical v ON v.Code = t.VerticalCode LEFT JOIN ast.Asset a ON a.AssetId = t.AssetId LEFT JOIN ast.Category k ON k.CategoryId = a.CategoryId
              LEFT JOIN core.Department d ON d.DepartmentId = t.DepartmentId LEFT JOIN sec.AppUser ru ON ru.Username = t.RaisedBy LEFT JOIN sec.AppUser au ON au.Username = t.AssignedTo",
            new[] { T("ticketNo", "Job no."), T("kind", "Kind", null, "Breakdown", "Service request", "Preventive maintenance"), T("team", "Team"), T("assetNo", "Asset no."),
                    T("assetName", "Asset"), T("category", "Category"), T("department", "Department", "department"), T("location", "Location"), T("title", "Complaint"),
                    T("priority", "Priority", null, "P1", "P2", "P3", "P4"),
                    T("status", "Status", null, "Open", "Assigned", "In progress", "On hold", "Resolved", "Closed", "Cancelled"), T("assetDown", "Asset down", null, "Yes", "No"),
                    D("raisedOn", "Raised on"), DT("raisedAt", "Raised at"), T("raisedBy", "Raised by"), T("assignedTo", "Done by"), DT("resolvedAt", "Resolved at"),
                    N("responseMinutes", "Response (min)"), N("resolutionMinutes", "Resolution (min)"), T("late", "Past its time", null, "Yes", "No"),
                    T("byVendor", "By vendor", null, "Yes", "No"), T("cause", "Cause"), T("resolution", "What was done"), M("sparesValue", "Spares"), M("labourCost", "Labour / vendor cost"),
                    N("rating", "Rating") }),

        new("er_visits", "Emergency attendances", "Every patient who came to the emergency: arrival, triage, medico-legal cases, doctor, time to doctor and how they left.",
            new[] { Permissions.ErDesk, Permissions.ErClinical, Permissions.ErManage }, "arrivedOn", @"
            SELECT v.FacilityId, v.ErNo AS erNo, p.Uhid AS uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS patientName, p.GenderCode AS gender,
                   DATEDIFF(year, p.DateOfBirth, CAST(v.ArrivedAt AS date)) AS ageYears, CASE WHEN v.IsUnknown = 1 THEN 'Yes' ELSE 'No' END AS unknownPatient,
                   CAST(DATEADD(minute, @off, v.ArrivedAt) AS date) AS arrivedOn, DATEADD(minute, @off, v.ArrivedAt) AS arrivedAt, DATEPART(hour, DATEADD(minute, @off, v.ArrivedAt)) AS arrivalHour,
                   CASE v.ArrivalMode WHEN 'WALK_IN' THEN 'Walked in' WHEN 'AMBULANCE' THEN 'Ambulance' WHEN 'REFERRED' THEN 'Referred' WHEN 'POLICE' THEN 'Police' ELSE 'Other' END AS arrival,
                   v.ChiefComplaint AS complaint,
                   CASE v.TriageLevel WHEN 'RED' THEN 'Red' WHEN 'YELLOW' THEN 'Yellow' WHEN 'GREEN' THEN 'Green' WHEN 'BLACK' THEN 'Black' ELSE 'Not triaged' END AS triage,
                   CASE WHEN v.IsMlc = 1 THEN 'Yes' ELSE 'No' END AS mlc, v.MlcNo AS mlcNo, v.MlcType AS mlcType, v.PoliceStation AS policeStation,
                   d.FullName AS doctor, DATEDIFF(minute, v.ArrivedAt, v.SeenAt) AS minutesToDoctor, DATEDIFF(minute, v.ArrivedAt, v.DisposedAt) AS minutesInEmergency,
                   CASE v.Disposition WHEN 'ADMIT' THEN 'Admitted' WHEN 'DISCHARGE' THEN 'Discharged' WHEN 'REFER' THEN 'Referred out' WHEN 'LAMA' THEN 'LAMA'
                        WHEN 'ABSCONDED' THEN 'Absconded' WHEN 'DEATH' THEN 'Died' WHEN 'BROUGHT_DEAD' THEN 'Brought dead' ELSE NULL END AS disposition,
                   CASE v.Status WHEN 'DISPOSED' THEN 'Left' WHEN 'CANCELLED' THEN 'Cancelled' ELSE 'In the emergency' END AS status, v.ReferredTo AS referredTo
              FROM er.Visit v JOIN pat.Patient p ON p.PatientId = v.PatientId LEFT JOIN opd.Doctor d ON d.DoctorId = v.DoctorId",
            new[] { T("erNo", "Emergency no."), T("uhid", "UHID"), T("patientName", "Patient"), T("gender", "Gender"), N("ageYears", "Age"), T("unknownPatient", "Unknown patient", null, "Yes", "No"),
                    D("arrivedOn", "Arrived on"), DT("arrivedAt", "Arrived at"), N("arrivalHour", "Hour of arrival"), T("arrival", "Came by", null, "Walked in", "Ambulance", "Referred", "Police", "Other"),
                    T("complaint", "Complaint"), T("triage", "Triage", null, "Red", "Yellow", "Green", "Black", "Not triaged"), T("mlc", "Medico-legal", null, "Yes", "No"),
                    T("mlcNo", "MLC no."), T("mlcType", "MLC kind"), T("policeStation", "Police station"), T("doctor", "Doctor"), N("minutesToDoctor", "Minutes to doctor"),
                    N("minutesInEmergency", "Minutes in the emergency"), T("disposition", "Left as", null, "Admitted", "Discharged", "Referred out", "LAMA", "Absconded", "Died", "Brought dead"),
                    T("status", "Status", null, "In the emergency", "Left", "Cancelled"), T("referredTo", "Referred to") })
    };

    public static Source? Find(string key) => All.FirstOrDefault(s => s.Key == key);
}
