/* =====================================================================
   HMIS reset: removes every HMIS table, view and procedure from THIS
   database so 001_schema.sql and 002_seed.sql can be run fresh.

   Use only on a test database. It refuses to run if any patient has
   been registered, unless you change @allowPatientData to 1 below.
   Other objects in the database are not touched.
   ===================================================================== */
SET NOCOUNT ON;

DECLARE @allowPatientData bit = 0;

IF OBJECT_ID('pat.Patient') IS NOT NULL AND @allowPatientData = 0
   AND EXISTS (SELECT 1 FROM pat.Patient)
BEGIN
    RAISERROR('pat.Patient contains patients. Nothing was removed. Set @allowPatientData = 1 only if this is a test database.', 16, 1);
    RETURN;
END

PRINT 'Removing HMIS objects from database ' + DB_NAME() + ' ...';

-- CRM (changes 107, 108): leads point at appointments, patients and users; referrers are named on patient referrals
IF OBJECT_ID('FK_PatientReferral_Referrer') IS NOT NULL ALTER TABLE pat.PatientReferral DROP CONSTRAINT FK_PatientReferral_Referrer;
DROP TABLE IF EXISTS icu.Score;   -- change 115
DROP TABLE IF EXISTS icu.Flowsheet;
DROP TABLE IF EXISTS ot.RecoveryObs;   -- change 116
DROP TABLE IF EXISTS ot.Recovery;
DROP TABLE IF EXISTS ot.AnaesRecord;
DROP TABLE IF EXISTS ot.Pac;
DROP TABLE IF EXISTS ot.SurgeryIndent;   -- change 114
DROP TABLE IF EXISTS ot.Checklist;
DROP TABLE IF EXISTS ot.SurgeryStaff;
DROP TABLE IF EXISTS ot.Surgery;
DROP TABLE IF EXISTS ot.Setting;
DROP TABLE IF EXISTS ot.Theatre;
DROP TABLE IF EXISTS crm.GrievanceNote;   -- change 112
DROP TABLE IF EXISTS crm.Grievance;
DROP TABLE IF EXISTS crm.FeedbackInvite;
DROP TABLE IF EXISTS crm.FeedbackAnswer;
DROP TABLE IF EXISTS crm.Feedback;
DROP TABLE IF EXISTS crm.FeedbackQuestion;
DROP TABLE IF EXISTS crm.PayoutLine;
DROP TABLE IF EXISTS crm.Payout;
DROP TABLE IF EXISTS crm.Target;
DROP TABLE IF EXISTS crm.TaskAssignee;
DROP TABLE IF EXISTS crm.Task;
DROP TABLE IF EXISTS crm.FieldVisit;
DROP TABLE IF EXISTS crm.FollowUp;
DROP TABLE IF EXISTS crm.LeadActivity;
DROP TABLE IF EXISTS crm.Lead;
DROP TABLE IF EXISTS crm.Referrer;
DROP TABLE IF EXISTS crm.Campaign;
-- Company letters and registration rules (change 094): the bill's link to a letter goes first
IF OBJECT_ID('FK_Bill_Letter') IS NOT NULL ALTER TABLE bill.Bill DROP CONSTRAINT FK_Bill_Letter;
DROP TABLE IF EXISTS pat.PatientLetter;
DROP TABLE IF EXISTS pat.PatientReferral;
DROP TABLE IF EXISTS pat.RegistrationRule;
-- Ward pharmacy requests (change 054); refer to med orders, charges, bills and stock batches
-- Pharmacy OP sale (change 095): before billing
DROP TABLE IF EXISTS phm.RxReview;
DROP TABLE IF EXISTS phm.SaleReturnLine;
DROP TABLE IF EXISTS phm.SaleReturn;
DROP TABLE IF EXISTS phm.SaleLine;
DROP TABLE IF EXISTS phm.SaleInfo;
-- Bed booking, retained beds, pre-authorisation (change 093): before admissions
DROP TABLE IF EXISTS ipd.PreAuthEvent;
DROP TABLE IF EXISTS ipd.PreAuth;
DROP TABLE IF EXISTS ipd.BedRetention;
DROP TABLE IF EXISTS ipd.BedBooking;
-- Discharge summary (change 091): before admissions
DROP TABLE IF EXISTS emr.DischargeSummaryVersion;
DROP TABLE IF EXISTS emr.DischargeMedicine;
DROP TABLE IF EXISTS emr.DischargeDiagnosis;
DROP TABLE IF EXISTS emr.DischargeSummary;

DROP TABLE IF EXISTS bb.DonorContact;
DROP TABLE IF EXISTS bb.SupplyMove;
DROP TABLE IF EXISTS bb.SupplyLot;
DROP TABLE IF EXISTS bb.Supply;
DROP TABLE IF EXISTS bb.TempLog;
DROP TABLE IF EXISTS bb.EquipmentEvent;
DROP TABLE IF EXISTS bb.Equipment;
DROP TABLE IF EXISTS bb.Qc;
DROP TABLE IF EXISTS bb.QcSpec;
DROP TABLE IF EXISTS bb.TtiTest;
DROP TABLE IF EXISTS bb.KitInUse;
DROP TABLE IF EXISTS bb.Reaction;
DROP TABLE IF EXISTS bb.CrossMatch;
DROP TABLE IF EXISTS bb.Unit;
DROP TABLE IF EXISTS bb.Request;
DROP TABLE IF EXISTS bb.Donation;
DROP TABLE IF EXISTS bb.Camp;
DROP TABLE IF EXISTS bb.Question;
DROP TABLE IF EXISTS bb.Donor;
DROP TABLE IF EXISTS bb.ComponentType;
DROP TABLE IF EXISTS rad.Study;
DROP TABLE IF EXISTS rad.TestSetup;
DROP TABLE IF EXISTS rad.Template;
DROP TABLE IF EXISTS ipd.PharmacyReturnLine;
DROP TABLE IF EXISTS ipd.PharmacyReturn;
DROP TABLE IF EXISTS ipd.PharmacyIssue;
DROP TABLE IF EXISTS ipd.PharmacyIndentLine;
DROP TABLE IF EXISTS ipd.PharmacyIndent;
-- Nursing (changes 043, 044); refers to admissions, drugs, services and doctors
DROP TABLE IF EXISTS nur.FormEntryHistory;
DROP TABLE IF EXISTS nur.FormEntry;
DROP TABLE IF EXISTS nur.FormSetting;
DROP TABLE IF EXISTS nur.Note;
DROP TABLE IF EXISTS nur.Assessment;
DROP TABLE IF EXISTS nur.IntakeOutput;
DROP TABLE IF EXISTS nur.DietOrder;
DROP TABLE IF EXISTS nur.Vitals;
DROP TABLE IF EXISTS nur.[Order];
DROP TABLE IF EXISTS nur.MedAdmin;
DROP TABLE IF EXISTS nur.MedOrderTime;
DROP TABLE IF EXISTS nur.MedOrder;
-- Asset Management, Complaints & Maintenance (change 039); refer to stores, items, vendors, units and users
DROP TABLE IF EXISTS er.CaseSheet;
DROP TABLE IF EXISTS er.Event;
DROP TABLE IF EXISTS er.Visit;
DROP TABLE IF EXISTS er.Bay;
DROP TABLE IF EXISTS mnt.TicketPart;
DROP TABLE IF EXISTS mnt.TicketEvent;
DROP TABLE IF EXISTS mnt.Ticket;
DROP TABLE IF EXISTS mnt.Sla;
DROP TABLE IF EXISTS mnt.TeamMember;
DROP TABLE IF EXISTS ast.AssetIssueLine;
DROP TABLE IF EXISTS ast.AssetIssue;
DROP TABLE IF EXISTS ast.AssetEvent;
DROP TABLE IF EXISTS ast.AssetItem;
DROP TABLE IF EXISTS ast.CategoryCounter;
DROP TABLE IF EXISTS ast.AssetName;
DROP TABLE IF EXISTS ast.Asset;
DROP TABLE IF EXISTS ast.Category;
DROP TABLE IF EXISTS ast.Vertical;

-- In-patient masters (change 023); refer to units, users, stores and services
DROP TABLE IF EXISTS ipd.Refund;              -- change 049
DROP TABLE IF EXISTS ipd.AdmissionPackage;
DROP TABLE IF EXISTS bill.IpCharge;
DROP TABLE IF EXISTS bill.PackageRule;
DROP TABLE IF EXISTS bill.Package;
IF OBJECT_ID('ipd.FK_IpdAdmission_Tariff') IS NOT NULL ALTER TABLE ipd.Admission DROP CONSTRAINT FK_IpdAdmission_Tariff;
DROP TABLE IF EXISTS ipd.Deposit;             -- change 030
DROP TABLE IF EXISTS ipd.AdmissionBed;
DROP TABLE IF EXISTS hr.Settlement;   -- change 102
DROP TABLE IF EXISTS hr.NoDues;
DROP TABLE IF EXISTS hr.Separation;
DROP TABLE IF EXISTS hr.CaseNote;
DROP TABLE IF EXISTS hr.[Case];
DROP TABLE IF EXISTS hr.Movement;
DROP TABLE IF EXISTS hr.Credential;
DROP TABLE IF EXISTS hr.TrainingAttendee;
DROP TABLE IF EXISTS hr.TrainingSession;
DROP TABLE IF EXISTS hr.CredentialType;
DROP TABLE IF EXISTS hr.Appraisal;
DROP TABLE IF EXISTS hr.AppraisalCycle;
DROP TABLE IF EXISTS hr.Reimbursement;   -- change 101
DROP TABLE IF EXISTS hr.Loan;
DROP TABLE IF EXISTS hr.PayAdjust;
DROP TABLE IF EXISTS hr.PaySlipLine;
DROP TABLE IF EXISTS hr.PaySlip;
DROP TABLE IF EXISTS hr.PayRun;
DROP TABLE IF EXISTS hr.EmpPayLine;
DROP TABLE IF EXISTS hr.EmpPay;
DROP TABLE IF EXISTS hr.PayStructureLine;   -- change 103
DROP TABLE IF EXISTS hr.PayStructure;
DROP TABLE IF EXISTS hr.EmpPayProfile;
DROP TABLE IF EXISTS hr.PayComponent;
DROP TABLE IF EXISTS hr.PaySetting;
DROP TABLE IF EXISTS hr.Attendance;   -- change 100
DROP TABLE IF EXISTS hr.LeaveApplication;
DROP TABLE IF EXISTS hr.LeaveOpening;
DROP TABLE IF EXISTS hr.LeaveType;
DROP TABLE IF EXISTS hr.Holiday;
DROP TABLE IF EXISTS hr.Punch;
DROP TABLE IF EXISTS hr.PunchImport;
DROP TABLE IF EXISTS hr.Roster;
DROP TABLE IF EXISTS hr.Shift;
DROP TABLE IF EXISTS hr.ProbationReview;
DROP TABLE IF EXISTS hr.InductionDone;
DROP TABLE IF EXISTS hr.InductionItem;
DROP TABLE IF EXISTS hr.TimeSetting;
DROP TABLE IF EXISTS hr.CbtPsychLog;   -- change 084
DROP TABLE IF EXISTS hr.CbtSetting;
DROP TABLE IF EXISTS hr.CbtLoginMiss;
DROP TABLE IF EXISTS hr.CbtCall;
DROP TABLE IF EXISTS hr.CbtSession;
DROP TABLE IF EXISTS hr.CbtInvitation;
DROP TABLE IF EXISTS hr.CbtAnswer;
DROP TABLE IF EXISTS hr.CbtAttempt;
DROP TABLE IF EXISTS hr.CbtMapping;
DROP TABLE IF EXISTS hr.CbtQuestion;
DROP TABLE IF EXISTS hr.CbtExam;
DROP TABLE IF EXISTS hr.ReviewScope;   -- change 083
DROP TABLE IF EXISTS hr.ApplicationReview;
DROP TABLE IF EXISTS hr.AppPublication;
DROP TABLE IF EXISTS hr.AppReference;
DROP TABLE IF EXISTS hr.AppExperience;
DROP TABLE IF EXISTS hr.AppQualification;
DROP TABLE IF EXISTS hr.MrfApproval;   -- change 082
DROP TABLE IF EXISTS hr.MrfRule;
DROP TABLE IF EXISTS hr.MrfApprover;
DROP TABLE IF EXISTS hr.MrfAuthority;
DROP TABLE IF EXISTS hr.ApplicationLog; -- change 081
DROP TABLE IF EXISTS hr.ApplicationDoc;
DROP TABLE IF EXISTS hr.Interview;
DROP TABLE IF EXISTS hr.Application;
DROP TABLE IF EXISTS hr.Candidate;
DROP TABLE IF EXISTS hr.Opening;
DROP TABLE IF EXISTS hr.Requisition;
DROP TABLE IF EXISTS fx.ReportLayoutVersion; -- change 077
DROP TABLE IF EXISTS fx.ReportLayout;
DROP TABLE IF EXISTS emr.ScribeSession;   -- change 074
DROP TABLE IF EXISTS emr.DoctorAccessItem; -- change 075
DROP TABLE IF EXISTS emr.DoctorAccess;
DROP TABLE IF EXISTS emr.AdmissionAdvice;
IF OBJECT_ID('bill.FK_BillBill_Admission') IS NOT NULL ALTER TABLE bill.Bill DROP CONSTRAINT FK_BillBill_Admission;   -- change 040
IF OBJECT_ID('bill.FK_Bill_MovedToAdmission') IS NOT NULL ALTER TABLE bill.Bill DROP CONSTRAINT FK_Bill_MovedToAdmission;   -- change 052
IF OBJECT_ID('bill.FK_DiscountRequest_Admission') IS NOT NULL ALTER TABLE bill.DiscountRequest DROP CONSTRAINT FK_DiscountRequest_Admission;   -- change 052
DROP TABLE IF EXISTS ipd.Admission;
DROP TABLE IF EXISTS ipd.UserNursingAccess;   -- change 024
DROP TABLE IF EXISTS ipd.Bed;
DROP TABLE IF EXISTS ipd.Room;
DROP TABLE IF EXISTS ipd.WardDepartment;
DROP TABLE IF EXISTS ipd.Ward;
DROP TABLE IF EXISTS ipd.BedTypeCharge;
DROP TABLE IF EXISTS ipd.BedType;
DROP TABLE IF EXISTS ipd.NursingStationUser;
DROP TABLE IF EXISTS ipd.NursingStation;
DROP TABLE IF EXISTS ipd.Floor;
DROP TABLE IF EXISTS ipd.Building;
-- Laboratory (change 018); refers to bills, doctor's orders and patients
-- Purchase (change 097)
DROP TABLE IF EXISTS scm.PurchaseReturnLine;
DROP TABLE IF EXISTS scm.PurchaseReturn;
DROP TABLE IF EXISTS scm.GrnLine;
DROP TABLE IF EXISTS scm.Grn;
DROP TABLE IF EXISTS scm.PoApproval;
DROP TABLE IF EXISTS scm.PurchaseOrderLine;
DROP TABLE IF EXISTS scm.PurchaseOrder;
DROP TABLE IF EXISTS scm.PurchaseRequestLine;
DROP TABLE IF EXISTS scm.PurchaseRequest;
-- Store movements (change 096)
DROP TABLE IF EXISTS scm.StockCountLine;
DROP TABLE IF EXISTS scm.StockCount;
DROP TABLE IF EXISTS scm.TransferLine;
DROP TABLE IF EXISTS scm.Transfer;
DROP TABLE IF EXISTS scm.IndentLine;
DROP TABLE IF EXISTS scm.Indent;
DROP TABLE IF EXISTS scm.StockEntryLine;
DROP TABLE IF EXISTS scm.StockEntry;
DROP TABLE IF EXISTS scm.StockTxn;
DROP TABLE IF EXISTS scm.StockBatch;
DROP TABLE IF EXISTS scm.PoApprovalLevel;
DROP TABLE IF EXISTS scm.Vendor;
DROP TABLE IF EXISTS scm.ItemStoreLevel;
DROP TABLE IF EXISTS scm.Item;
DROP TABLE IF EXISTS scm.Generic;
DROP TABLE IF EXISTS scm.ItemGroup;
DROP FUNCTION IF EXISTS scm.fnItemGroupPath;
DROP TABLE IF EXISTS scm.Manufacturer;
DROP TABLE IF EXISTS scm.ItemCategory;
DROP TABLE IF EXISTS scm.UserStore;
DROP TABLE IF EXISTS scm.Store;
DROP TABLE IF EXISTS lab.DispatchSample;
DROP TABLE IF EXISTS lab.Dispatch;
DROP TABLE IF EXISTS lab.Result;
DROP TABLE IF EXISTS lab.InterpRule;
DROP TABLE IF EXISTS lab.ProfileTest;
DROP TABLE IF EXISTS lab.LabOrder;
DROP TABLE IF EXISTS lab.Sample;
DROP TABLE IF EXISTS lab.StdPanelItem;
DROP TABLE IF EXISTS lab.StdPanel;
DROP TABLE IF EXISTS lab.TestParameter;
DROP TABLE IF EXISTS lab.ParameterRange;
DROP TABLE IF EXISTS lab.Parameter;

-- Doctor workbench (change 016); bill lines refer to its orders, its orders refer to bills
IF OBJECT_ID('bill.BillLine') IS NOT NULL AND EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_BillLine_Order')
    ALTER TABLE bill.BillLine DROP CONSTRAINT FK_BillLine_Order;
DROP TABLE IF EXISTS abdm.Message;        -- change 045
DROP TABLE IF EXISTS abdm.ProfileShare;   -- change 045
DROP TABLE IF EXISTS abdm.Counter;        -- change 045
DROP TABLE IF EXISTS abdm.CallLog;        -- change 029
DROP TABLE IF EXISTS emr.DrugSubstitute; -- change 028
DROP TABLE IF EXISTS emr.AllergenRule;   -- change 027
DROP TABLE IF EXISTS emr.Allergen;
DROP TABLE IF EXISTS emr.Template;
DROP TABLE IF EXISTS emr.Certificate;
DROP TABLE IF EXISTS emr.Referral;
DROP TABLE IF EXISTS emr.EncounterOrder;
DROP TABLE IF EXISTS emr.EncounterMedicine;
DROP TABLE IF EXISTS emr.EncounterDiagnosis;
DROP TABLE IF EXISTS emr.Encounter;
DROP TABLE IF EXISTS emr.PatientClinical;
DROP TABLE IF EXISTS emr.IcdCode;
DROP TABLE IF EXISTS emr.Drug;
DROP TABLE IF EXISTS emr.Frequency;

-- Organisation details (change 013); they refer to core.Payer and opd.Doctor
DROP TABLE IF EXISTS core.PayerDoctorFee;
DROP TABLE IF EXISTS core.PayerDocument;
DROP TABLE IF EXISTS core.PayerContact;

-- Studio framework (change 009)
DROP PROCEDURE IF EXISTS fx.usp_NextNumber;
DROP TABLE IF EXISTS fx.MenuHidden;
DROP TABLE IF EXISTS fx.MenuItem;
DROP TABLE IF EXISTS fx.DataList;       -- change 012
DROP TABLE IF EXISTS fx.MessageOutbox;          -- change 038
DROP TABLE IF EXISTS fx.MessageRule;
DROP TABLE IF EXISTS fx.MessageTemplate;
DROP TABLE IF EXISTS fx.Dashboard;              -- change 037
DROP TABLE IF EXISTS fx.PrintTemplate;          -- change 036
DROP TABLE IF EXISTS fx.ReportQuery;    -- change 031, and its functions in schema rpt
DECLARE @rptSql nvarchar(max) = N'';
SELECT @rptSql += N'DROP FUNCTION rpt.' + QUOTENAME(o.name) + N'; ' FROM sys.objects o WHERE o.schema_id = SCHEMA_ID('rpt') AND o.type IN ('IF', 'FN', 'TF');
IF LEN(@rptSql) > 0 EXEC sp_executesql @rptSql;
DROP TABLE IF EXISTS fx.Report;         -- change 011
DROP TABLE IF EXISTS fx.FormRecord;
DROP TABLE IF EXISTS fx.FormVersion;
DROP TABLE IF EXISTS fx.Form;
DROP TABLE IF EXISTS fx.Module;
DROP TABLE IF EXISTS fx.SeriesCounter;   -- change 117
DROP TABLE IF EXISTS fx.NumberSeries;
DROP TABLE IF EXISTS fx.Counter;

-- Health plans (change 090)
DROP TABLE IF EXISTS hp.Wallet;
DROP TABLE IF EXISTS hp.Usage;
DROP TABLE IF EXISTS hp.EnrolmentMember;
DROP TABLE IF EXISTS hp.Enrolment;
DROP TABLE IF EXISTS hp.PlanBenefit;
DROP TABLE IF EXISTS hp.HealthPlan;

-- Billing (change 007)
DROP PROCEDURE IF EXISTS bill.usp_NextNumber;
DROP TABLE IF EXISTS bill.EstimateLine;
DROP TABLE IF EXISTS bill.Estimate;
DROP TABLE IF EXISTS bill.Refund;
DROP TABLE IF EXISTS bill.RefundRule;
DROP TABLE IF EXISTS bill.Advance;
DROP TABLE IF EXISTS bill.Payment;
DROP TABLE IF EXISTS bill.BillLine;
DROP TABLE IF EXISTS bill.Bill;
DROP TABLE IF EXISTS bill.DiscountRequest;
DROP TABLE IF EXISTS bill.DiscountLimit;
DROP TABLE IF EXISTS bill.Counter;
DROP TABLE IF EXISTS bill.ServiceRate;        -- change 010
DROP TABLE IF EXISTS bill.ServiceConsumable;  -- change 010
DROP TABLE IF EXISTS bill.TariffItemRate;    -- change 025
DROP TABLE IF EXISTS bill.TariffItem;
DROP TABLE IF EXISTS bill.Tariff;
DROP TABLE IF EXISTS bill.Service;
DROP TABLE IF EXISTS bill.ServiceType;   -- change 008

-- OPD (change 004)
IF OBJECT_ID('opd.Appointment') IS NOT NULL AND EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_Appointment_Visit')
    ALTER TABLE opd.Appointment DROP CONSTRAINT FK_Appointment_Visit;
DROP PROCEDURE IF EXISTS opd.usp_NextDailyNumber;
DROP TABLE IF EXISTS opd.Visit;
DROP TABLE IF EXISTS opd.RegToken;
DROP TABLE IF EXISTS opd.HomeVisit;
DROP TABLE IF EXISTS opd.CheckupStep;
DROP TABLE IF EXISTS opd.CheckupBooking;
DROP TABLE IF EXISTS opd.CheckupItem;
DROP TABLE IF EXISTS opd.CheckupPackage;
DROP TABLE IF EXISTS opd.DoctorDuty;
DROP TABLE IF EXISTS opd.Appointment;
DROP TABLE IF EXISTS opd.DailyCounter;
DROP TABLE IF EXISTS opd.DoctorLeave;
DROP TABLE IF EXISTS opd.DoctorSession;
DROP TABLE IF EXISTS opd.Doctor;

DROP VIEW IF EXISTS pat.vPatientSummary;
DROP PROCEDURE IF EXISTS pat.usp_NextUhid;

DROP TABLE IF EXISTS audit.ChangeLog;

DROP TABLE IF EXISTS pat.PatientMergeRow;
DROP TABLE IF EXISTS pat.PatientMerge;
DROP TABLE IF EXISTS pat.NotDuplicate;
DROP TABLE IF EXISTS pat.PatientDeath;
DROP TABLE IF EXISTS pat.FamilyLink;
DROP TABLE IF EXISTS pat.PatientDocument;
DROP TABLE IF EXISTS pat.PatientPhoto;
DROP TABLE IF EXISTS pat.PatientPassport;        -- from the first version
DROP TABLE IF EXISTS pat.PatientAttendant;
DROP TABLE IF EXISTS pat.PatientInternational;
DROP TABLE IF EXISTS pat.PatientPayer;
DROP TABLE IF EXISTS pat.PatientKin;
DROP TABLE IF EXISTS pat.PatientIdentifier;
DROP TABLE IF EXISTS pat.PatientAddress;
DROP TABLE IF EXISTS geo.PinLocality;     -- changes 032, 033 (after the addresses that point to them)
DROP TABLE IF EXISTS geo.PinCode;
DROP TABLE IF EXISTS geo.City;
DROP TABLE IF EXISTS geo.District;
DROP TABLE IF EXISTS geo.State;
DROP TABLE IF EXISTS pat.Patient;
DROP TABLE IF EXISTS pat.UhidCounter;

DROP TABLE IF EXISTS sec.LoginAudit;
DROP TABLE IF EXISTS sec.UserFacility;
DROP TABLE IF EXISTS sec.UserRole;
DROP TABLE IF EXISTS sec.RolePayerType;
DROP TABLE IF EXISTS sec.RoleScreen;
DROP TABLE IF EXISTS sec.RolePermission;
DROP TABLE IF EXISTS sec.Permission;
DROP TABLE IF EXISTS sec.Screen;
DROP TABLE IF EXISTS sec.Role;
DROP TABLE IF EXISTS sec.AppUser;

DROP TABLE IF EXISTS hr.Employee;   -- change 006

DROP TABLE IF EXISTS core.Payer;
DROP TABLE IF EXISTS core.PayerType;          -- change 034
DROP TABLE IF EXISTS core.LookupValue;
DROP TABLE IF EXISTS core.LookupType;
DROP TABLE IF EXISTS core.Department;
DROP TABLE IF EXISTS core.Facility;
DROP TABLE IF EXISTS core.Organisation;   -- change 022

-- Schemas go last, and only if nothing else lives in them.
IF SCHEMA_ID('icu')   IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('icu'))   EXEC('DROP SCHEMA icu');
IF SCHEMA_ID('ot')    IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('ot'))    EXEC('DROP SCHEMA ot');
IF SCHEMA_ID('crm')   IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('crm'))   EXEC('DROP SCHEMA crm');
IF SCHEMA_ID('phm')   IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('phm'))   EXEC('DROP SCHEMA phm');
IF SCHEMA_ID('hp')    IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('hp'))    EXEC('DROP SCHEMA hp');
IF SCHEMA_ID('rad')   IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('rad'))   EXEC('DROP SCHEMA rad');
IF SCHEMA_ID('bb')    IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('bb'))    EXEC('DROP SCHEMA bb');
IF SCHEMA_ID('geo')   IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('geo'))   EXEC('DROP SCHEMA geo');
IF SCHEMA_ID('rpt')   IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('rpt'))   EXEC('DROP SCHEMA rpt');
IF SCHEMA_ID('ast')   IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('ast'))   EXEC('DROP SCHEMA ast');
IF SCHEMA_ID('nur')   IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('nur'))   EXEC('DROP SCHEMA nur');
IF SCHEMA_ID('er')    IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('er'))    EXEC('DROP SCHEMA er');
IF SCHEMA_ID('mnt')   IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('mnt'))   EXEC('DROP SCHEMA mnt');
IF SCHEMA_ID('abdm')  IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('abdm'))  EXEC('DROP SCHEMA abdm');
IF SCHEMA_ID('ipd')   IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('ipd'))   EXEC('DROP SCHEMA ipd');
IF SCHEMA_ID('scm')   IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('scm'))   EXEC('DROP SCHEMA scm');
IF SCHEMA_ID('lab')   IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('lab'))   EXEC('DROP SCHEMA lab');
IF SCHEMA_ID('emr')   IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('emr'))   EXEC('DROP SCHEMA emr');
IF SCHEMA_ID('fx')    IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('fx'))    EXEC('DROP SCHEMA fx');
IF SCHEMA_ID('bill')  IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('bill'))  EXEC('DROP SCHEMA bill');
IF SCHEMA_ID('hr')    IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('hr'))    EXEC('DROP SCHEMA hr');
IF SCHEMA_ID('opd')   IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('opd'))   EXEC('DROP SCHEMA opd');
IF SCHEMA_ID('audit') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('audit')) EXEC('DROP SCHEMA audit');
IF SCHEMA_ID('pat')   IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('pat'))   EXEC('DROP SCHEMA pat');
IF SCHEMA_ID('sec')   IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('sec'))   EXEC('DROP SCHEMA sec');
IF SCHEMA_ID('core')  IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID('core'))  EXEC('DROP SCHEMA core');

PRINT 'Done. Now run 001_schema.sql, 002_seed.sql, then the numbered change scripts (003_...) in order.';
