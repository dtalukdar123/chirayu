/* =====================================================================
   Change 057: Roles and permissions as one grid. Run after 056. Safe to run again.

   - sec.RoleScreen.Levels: what a role may do on each menu screen: V (view), C (create), M (modify),
     e.g. 'VCM' or 'V'. NULL = saved before this change (the screen is shown; what it may do follows the
     role's permissions, as before). A role's permissions are worked out from its ticks when it is saved.
   - View permissions, so a role can be given a screen to look at only (reading lists and records, no saving):
       opd.view, bill.view, ipd.view, ipbill.view, lab.view, er.view, mnt.view, masters.view
     Every role that already holds a permission of the same area gets the view permission too, so nobody loses
     anything they see today.
   - fx.Report and fx.Dashboard get ModuleCode: the module whose menu shows them under
     "Reports" (and whose row in Roles and permissions lists them). NULL = only in the Report library.
   ===================================================================== */

IF COL_LENGTH('sec.RoleScreen', 'Levels') IS NULL
    ALTER TABLE sec.RoleScreen ADD Levels varchar(3) NULL;
GO

MERGE sec.Permission AS t
USING (VALUES
    ('opd.view',     'OPD',      N'See appointments, OPD queue and doctors (no changes)',          5,  'OPD_VISITS',  'View'),
    ('bill.view',    'BILLING',  N'See OP bills, receipts, services and prices (no changes)',      5,  'BILL_OP',     'View'),
    ('ipbill.view',  'BILLING',  N'See in-patient accounts and IP bills (no changes)',             15, 'BILL_IP',     'View'),
    ('ipd.view',     'IPD',      N'See admissions, beds and ward set-up (no changes)',             5,  'IPD_ADMIT',   'View'),
    ('lab.view',     'LAB',      N'See lab worklists, samples and tests (no changes)',             5,  'LAB_RESULT',  'View'),
    ('er.view',      'ER',       N'See the emergency board and registers (no changes)',            5,  'ER_DESK',     'View'),
    ('mnt.view',     'MAINT',    N'See the maintenance work queue and PPM (no changes)',           5,  'MNT_JOBS',    'View'),
    ('masters.view', 'ADMIN',    N'See organisation, employees, lists and codes (no changes)',     5,  'ADM_LISTS',   'View')
) AS s (PermissionCode, ModuleCode, Name, SortOrder, ScreenCode, Level)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder, ScreenCode, Level)
    VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder, s.ScreenCode, s.Level);
GO

-- Roles keep what they see: a role with any permission of an area also gets that area's view permission.
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT DISTINCT rp.RoleId, v.Code
  FROM sec.RolePermission rp
  JOIN (VALUES ('opd.view', 'opd.%'), ('bill.view', 'bill.%'), ('bill.view', 'masters.billing'), ('ipbill.view', 'ipbill.%'),
               ('ipd.view', 'ipd.%'), ('lab.view', 'lab.%'), ('er.view', 'er.%'), ('mnt.view', 'mnt.%'),
               ('masters.view', 'masters.%'), ('masters.view', 'admin.users')) AS v (Code, Pattern)
    ON rp.PermissionCode LIKE v.Pattern AND rp.PermissionCode <> v.Code
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = rp.RoleId AND x.PermissionCode = v.Code);
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode FROM sec.Role r CROSS JOIN sec.Permission p
 WHERE r.Code = 'ADMIN' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO

IF COL_LENGTH('fx.Report', 'ModuleCode') IS NULL ALTER TABLE fx.Report ADD ModuleCode varchar(30) NULL;
IF COL_LENGTH('fx.Dashboard', 'ModuleCode') IS NULL ALTER TABLE fx.Dashboard ADD ModuleCode varchar(30) NULL;
GO

PRINT 'Change 057 done: roles grid (view, create, modify per screen), view permissions, reports by module.';
GO
