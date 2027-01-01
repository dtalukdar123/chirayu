/* =====================================================================
   Go-live reset for Sanjeevani HMIS: clears the test entries, keeps the masters.
   NOT a database script that runs with every install (it lives in deploy\, not database\).
   Run it with GoLive-Reset.bat, which backs up the database first.

   KEPT (masters and set-up):
     organisation, units, departments, lookups, payers (companies, insurers), geography;
     services, tariffs, packages, discount and refund rules, bed types and bed charges;
     item masters, generics, manufacturers, stores, suppliers (vendors), reorder levels, PO approval levels;
     lab tests, parameters and ranges, radiology set-up and templates, drugs, frequencies, ICD codes,
     allergens, EMR templates, health-check packages, health plans, theatres and OT settings, ER bays,
     blood-bank component types, questions and equipment, asset categories and names,
     HR set-up (leave types, shifts, holidays, pay components and structures, MRF rules, CBT question bank),
     forms, reports, print and message templates, menus, roles and permissions, ABDM counters, number-series set-up;
     administrator logins (users with the ADMIN role).
   CLEARED: everything else - patients, visits, bills, receipts, admissions, lab and radiology orders,
     pharmacy sales, stock (quantities go to zero), purchase documents, doctors, employees and all HR records,
     wards, rooms and beds, other users, CRM, blood-bank donors and units, assets, tickets, audit trail, ABDM messages.
   Numbering: every transaction series starts again at 1 (UHID, OPD visit and token, bills, receipts, IP number ...).
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF OBJECT_ID('tempdb..#keep') IS NOT NULL DROP TABLE #keep;
CREATE TABLE #keep (name sysname PRIMARY KEY);
INSERT #keep (name) VALUES
 ('abdm.Counter'),
 ('ast.Category'),('ast.Vertical'),('ast.AssetName'),('ast.AssetItem'),
 ('bb.ComponentType'),('bb.Question'),('bb.QcSpec'),('bb.Equipment'),
 ('bill.Service'),('bill.ServiceConsumable'),('bill.ServiceRate'),('bill.ServiceType'),('bill.Tariff'),('bill.TariffItem'),('bill.TariffItemRate'),
 ('bill.Package'),('bill.PackageRule'),('bill.DiscountLimit'),('bill.RefundRule'),('bill.Counter'),
 ('core.Department'),('core.Facility'),('core.LookupType'),('core.LookupValue'),('core.Organisation'),('core.Payer'),('core.PayerContact'),
 ('core.PayerDocument'),('core.PayerType'),
 ('crm.FeedbackQuestion'),
 ('emr.Allergen'),('emr.AllergenRule'),('emr.Drug'),('emr.DrugSubstitute'),('emr.Frequency'),('emr.IcdCode'),('emr.Template'),
 ('er.Bay'),
 ('fx.Counter'),('fx.Dashboard'),('fx.DataList'),('fx.Form'),('fx.FormVersion'),('fx.MenuHidden'),('fx.MenuItem'),('fx.MessageRule'),('fx.MessageTemplate'),
 ('fx.Module'),('fx.PrintTemplate'),('fx.Report'),('fx.ReportLayout'),('fx.ReportLayoutVersion'),('fx.ReportQuery'),('fx.NumberSeries'),
 ('geo.City'),('geo.District'),('geo.PinCode'),('geo.PinLocality'),('geo.State'),
 ('hp.HealthPlan'),('hp.PlanBenefit'),
 ('hr.CbtExam'),('hr.CbtQuestion'),('hr.CbtSetting'),('hr.CbtMapping'),('hr.CredentialType'),('hr.Holiday'),('hr.InductionItem'),('hr.LeaveType'),
 ('hr.MrfApprover'),('hr.MrfAuthority'),('hr.MrfRule'),('hr.PayComponent'),('hr.PaySetting'),('hr.PayStructure'),('hr.PayStructureLine'),
 ('hr.ReviewScope'),('hr.Shift'),('hr.TimeSetting'),
 ('ipd.BedType'),('ipd.BedTypeCharge'),
 ('lab.InterpRule'),('lab.Parameter'),('lab.ParameterRange'),('lab.ProfileTest'),('lab.StdPanel'),('lab.StdPanelItem'),('lab.TestParameter'),
 ('mnt.Sla'),
 ('nur.FormSetting'),
 ('opd.CheckupPackage'),('opd.CheckupItem'),
 ('ot.Setting'),('ot.Theatre'),
 ('pat.RegistrationRule'),
 ('rad.Template'),('rad.TestSetup'),
 ('scm.Generic'),('scm.Item'),('scm.ItemCategory'),('scm.ItemGroup'),('scm.ItemStoreLevel'),('scm.Manufacturer'),('scm.PoApprovalLevel'),
 ('scm.Store'),('scm.Vendor'),('scm.UserStore'),
 ('sec.AppUser'),('sec.Permission'),('sec.Role'),('sec.RolePermission'),('sec.RoleScreen'),('sec.Screen'),('sec.RolePayerType'),
 ('sec.UserFacility'),('sec.UserRole');

-- the tables to clear: every user table not kept
IF OBJECT_ID('tempdb..#clear') IS NOT NULL DROP TABLE #clear;
SELECT t.object_id AS id, QUOTENAME(s.name) + '.' + QUOTENAME(t.name) AS qn, s.name + '.' + t.name AS name
  INTO #clear
  FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
 WHERE t.is_ms_shipped = 0 AND s.name NOT IN ('dbo', 'sys') AND s.name + '.' + t.name NOT IN (SELECT name FROM #keep);

DECLARE @sql nvarchar(max), @n int, @msg nvarchar(400);
BEGIN TRAN;

-- 1. Other users go; administrators stay.
IF OBJECT_ID('tempdb..#goneUser') IS NOT NULL DROP TABLE #goneUser;
SELECT u.UserId INTO #goneUser FROM sec.AppUser u
 WHERE NOT EXISTS (SELECT 1 FROM sec.UserRole ur JOIN sec.Role r ON r.RoleId = ur.RoleId WHERE ur.UserId = u.UserId AND r.Code = 'ADMIN');
IF NOT EXISTS (SELECT 1 FROM sec.AppUser WHERE UserId NOT IN (SELECT UserId FROM #goneUser))
    THROW 50001, 'No user has the Administrator role: nothing was changed.', 1;

-- A doctor's own EMR templates go with the doctors (hospital-wide templates stay).
DELETE FROM emr.Template WHERE DoctorId IS NOT NULL;
IF @@ROWCOUNT > 0 PRINT 'Removed the doctors'' own EMR templates (hospital-wide templates kept).';

-- 2. Kept rows that point at rows being cleared: an optional link is emptied; a required one means the row goes
--    (mappings such as a user's stores, or a doctor's template).
DECLARE @child nvarchar(300), @col nvarchar(300), @nullable bit, @parent sysname, @pcol sysname, @isUser bit;
DECLARE fk CURSOR LOCAL FAST_FORWARD FOR
    SELECT QUOTENAME(cs.name) + '.' + QUOTENAME(ct.name), QUOTENAME(cc.name), cc.is_nullable,
           ps.name + '.' + pt.name, pc.name
      FROM sys.foreign_key_columns k
      JOIN sys.tables ct ON ct.object_id = k.parent_object_id JOIN sys.schemas cs ON cs.schema_id = ct.schema_id
      JOIN sys.columns cc ON cc.object_id = k.parent_object_id AND cc.column_id = k.parent_column_id
      JOIN sys.tables pt ON pt.object_id = k.referenced_object_id JOIN sys.schemas ps ON ps.schema_id = pt.schema_id
      JOIN sys.columns pc ON pc.object_id = k.referenced_object_id AND pc.column_id = k.referenced_column_id
     WHERE k.parent_object_id NOT IN (SELECT id FROM #clear)
       AND (k.referenced_object_id IN (SELECT id FROM #clear) OR (ps.name = 'sec' AND pt.name = 'AppUser'))
       AND k.parent_object_id <> k.referenced_object_id;
OPEN fk;
FETCH NEXT FROM fk INTO @child, @col, @nullable, @parent, @pcol;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @isUser = CASE WHEN @parent = 'sec.AppUser' THEN 1 ELSE 0 END;
    DECLARE @where nvarchar(400) = CASE WHEN @isUser = 1 THEN @col + N' IN (SELECT UserId FROM #goneUser)' ELSE @col + N' IS NOT NULL' END;
    SET @sql = CASE WHEN @nullable = 1 THEN N'UPDATE ' + @child + N' SET ' + @col + N' = NULL WHERE ' + @where
                    ELSE N'DELETE FROM ' + @child + N' WHERE ' + @where END;
    EXEC sp_executesql @sql;
    SET @n = @@ROWCOUNT;
    IF @n > 0 PRINT CONCAT(CASE WHEN @nullable = 1 THEN 'Emptied ' ELSE 'Removed ' END, @n, ' link(s) in ', @child, '.', @col, ' (pointed at ', @parent, ')');
    FETCH NEXT FROM fk INTO @child, @col, @nullable, @parent, @pcol;
END
CLOSE fk; DEALLOCATE fk;
DELETE FROM sec.UserRole WHERE UserId IN (SELECT UserId FROM #goneUser);
DELETE FROM sec.UserFacility WHERE UserId IN (SELECT UserId FROM #goneUser);

-- 3. Clear the tables: constraints and triggers off while deleting, back on (and checked) afterwards.
SELECT @sql = STRING_AGG(CAST(N'ALTER TABLE ' + qn + N' NOCHECK CONSTRAINT ALL; ALTER TABLE ' + qn + N' DISABLE TRIGGER ALL;' AS nvarchar(max)), NCHAR(10)) FROM #clear;
EXEC sp_executesql @sql;
DECLARE @qn nvarchar(300), @name sysname;
DECLARE t CURSOR LOCAL FAST_FORWARD FOR SELECT qn, name FROM #clear ORDER BY name;
OPEN t; FETCH NEXT FROM t INTO @qn, @name;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @sql = N'DELETE FROM ' + @qn; EXEC sp_executesql @sql; SET @n = @@ROWCOUNT;
    IF @n > 0 PRINT CONCAT('Cleared ', @name, ': ', @n, ' row(s)');
    FETCH NEXT FROM t INTO @qn, @name;
END
CLOSE t; DEALLOCATE t;
DELETE FROM sec.AppUser WHERE UserId IN (SELECT UserId FROM #goneUser);
PRINT CONCAT('Removed ', @@ROWCOUNT, ' user(s); administrators kept.');

-- 4. Numbering starts again (the set-up of each series is kept).
DELETE FROM bill.Counter WHERE Kind IN ('BILL','RECEIPT','IPBILL','REFUND','DEPOSIT','PHBILL','PHIND','PHRETURN','PHSRETURN','IPNO','ADVANCE',
    'OPREFUND','ESTIMATE','PLAN','PLANFEE','CRMLEAD','CRMCMP','CRMPAY','CRMFB','CRMGRV','CHECKUP','HOMEVISIT','ER','MLC','SPR','SPO','SGRN',
    'SPRT','SINDENT','SISSUE','SRETURN','SCOUNT','OPSTOCK','OTPAC','OTSRG','MEDCERT','BEDBOOK','PREAUTH','TICKET','ASSET','ASSETISSUE','ASSETRETURN');
DELETE FROM fx.Counter WHERE Kind LIKE 'HR%' OR Kind LIKE 'REC:%';

SELECT @sql = STRING_AGG(CAST(N'ALTER TABLE ' + qn + N' WITH CHECK CHECK CONSTRAINT ALL; ALTER TABLE ' + qn + N' ENABLE TRIGGER ALL;' AS nvarchar(max)), NCHAR(10)) FROM #clear;
EXEC sp_executesql @sql;

-- 5. Row numbers (identity) of the cleared tables start again at 1.
SELECT @sql = STRING_AGG(CAST(N'DBCC CHECKIDENT (''' + c.qn + N''', RESEED, 0) WITH NO_INFOMSGS;' AS nvarchar(max)), NCHAR(10))
  FROM #clear c JOIN sys.identity_columns ic ON ic.object_id = c.id WHERE ic.last_value IS NOT NULL;
IF @sql IS NOT NULL EXEC sp_executesql @sql;

COMMIT;
PRINT 'Go-live reset done: test entries cleared, masters kept, numbering restarts at 1.';
