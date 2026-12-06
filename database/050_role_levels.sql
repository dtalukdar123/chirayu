/* =====================================================================
   Change 050: roles are set per screen, with View, Modify and Create levels.

   - sec.Screen: the screens, forms and report-design areas a role can be given.
   - sec.Permission gains ScreenCode and Level. Level is View, Modify, Create or
     Action (an action such as cancel, approve, verify or SQL writing).
   Enforcement is unchanged: a role still holds plain permission codes
   (sec.RolePermission). The Roles screen now shows them as a matrix.
   Permissions with no screen show under "Other permissions".
   ===================================================================== */

IF OBJECT_ID('sec.Screen', 'U') IS NULL
CREATE TABLE sec.Screen (
    ScreenCode varchar(40)   NOT NULL CONSTRAINT PK_Screen PRIMARY KEY,
    ModuleCode varchar(30)   NOT NULL,
    Name       nvarchar(150) NOT NULL,
    SortOrder  int           NOT NULL CONSTRAINT DF_Screen_Sort DEFAULT (100)
);
GO

MERGE sec.Screen AS t
USING (VALUES
    ('PAT_RECORDS',   'FRONT_OFFICE', N'Patient records',                          10),
    ('OPD_VISITS',    'OPD',          N'Appointments and OPD visits',              10),
    ('OPD_MASTERS',   'OPD',          N'OPD masters: departments, doctors, schedules', 20),
    ('EMR_NOTES',     'EMR',          N'Consultation notes and orders',            10),
    ('EMR_MASTERS',   'EMR',          N'Drug list and shared templates',           20),
    ('BILL_OP',       'BILLING',      N'OP bills and payments',                    10),
    ('BILL_IP',       'BILLING',      N'IP bills (in-patient account)',            20),
    ('BILL_MASTERS',  'BILLING',      N'Services, tariffs, companies and insurers', 30),
    ('IPD_ADMIT',     'IPD',          N'Admissions and deposits',                  10),
    ('IPD_MASTERS',   'IPD',          N'Buildings, wards, rooms and beds',         20),
    ('LAB_COLLECT',   'LAB',          N'Sample collection',                        10),
    ('LAB_RESULT',    'LAB',          N'Lab results and verification',             20),
    ('LAB_MASTERS',   'LAB',          N'Lab tests, parameters and ranges',         30),
    ('SCM_STOCK',     'SCM',          N'Stock, batches and stock ledger',          10),
    ('SCM_OPENING',   'SCM',          N'Opening stock',                            20),
    ('SCM_MASTERS',   'SCM',          N'Stores, items, vendors and PO levels',     30),
    ('AST_REGISTER',  'ASSETS',       N'Asset register',                           10),
    ('MNT_JOBS',      'MAINT',        N'Complaints and maintenance jobs',          10),
    ('ER_DESK',       'ER',           N'Emergency registration and board',         10),
    ('ER_CLINICAL',   'ER',           N'Emergency triage and care',                20),
    ('ER_MASTERS',    'ER',           N'Emergency bays set-up',                    30),
    ('NUR_CHART',     'NUR',          N'Nursing chart',                            10),
    ('NUR_MASTERS',   'NUR',          N'Nursing forms set-up',                     20),
    ('ABDM_SETUP',    'ABDM',         N'ABDM set-up',                              10),
    ('ADM_EMP',       'ADMIN',        N'Employees',                                10),
    ('ADM_FAC',       'ADMIN',        N'Organisation, units and departments',      20),
    ('ADM_LISTS',     'ADMIN',        N'Lists and codes',                          30),
    ('ADM_USERS',     'ADMIN',        N'Logins, roles and permissions',            40),
    ('STD_FORMS',     'STUDIO',       N'Forms (design and publish)',               10),
    ('STD_REPORTS',   'STUDIO',       N'Reports (design)',                         20),
    ('STD_DASH',      'STUDIO',       N'Dashboards (design)',                      30),
    ('STD_PRINTS',    'STUDIO',       N'Print templates (design)',                 40),
    ('STD_DATALISTS', 'STUDIO',       N'Data lists (design)',                      50),
    ('STD_MENU',      'STUDIO',       N'Menus and modules',                        60),
    ('STD_MESSAGES',  'STUDIO',       N'Messages and schedules',                   70)
) AS s (ScreenCode, ModuleCode, Name, SortOrder)
ON t.ScreenCode = s.ScreenCode
WHEN MATCHED THEN UPDATE SET ModuleCode = s.ModuleCode, Name = s.Name, SortOrder = s.SortOrder
WHEN NOT MATCHED THEN INSERT (ScreenCode, ModuleCode, Name, SortOrder) VALUES (s.ScreenCode, s.ModuleCode, s.Name, s.SortOrder);
GO

IF COL_LENGTH('sec.Permission', 'ScreenCode') IS NULL
    ALTER TABLE sec.Permission ADD ScreenCode varchar(40) NULL CONSTRAINT FK_Permission_Screen REFERENCES sec.Screen (ScreenCode);
IF COL_LENGTH('sec.Permission', 'Level') IS NULL
    ALTER TABLE sec.Permission ADD Level varchar(10) NULL CONSTRAINT CK_Permission_Level CHECK (Level IN ('View', 'Modify', 'Create', 'Action'));
GO

UPDATE p SET ScreenCode = m.ScreenCode, Level = m.Level
FROM sec.Permission p
JOIN (VALUES
    ('patient.view',          'PAT_RECORDS',   'View'),
    ('patient.register',      'PAT_RECORDS',   'Create'),
    ('patient.edit',          'PAT_RECORDS',   'Modify'),
    ('opd.book',              'OPD_VISITS',    'Create'),
    ('opd.queue',             'OPD_VISITS',    'Modify'),
    ('opd.masters',           'OPD_MASTERS',   'Modify'),
    ('emr.view',              'EMR_NOTES',     'View'),
    ('emr.write',             'EMR_NOTES',     'Create'),
    ('emr.masters',           'EMR_MASTERS',   'Modify'),
    ('bill.create',           'BILL_OP',       'Create'),
    ('bill.cancel',           'BILL_OP',       'Action'),
    ('bill.discount.approve', 'BILL_OP',       'Action'),
    ('ipbill.manage',         'BILL_IP',       'Modify'),
    ('masters.billing',       'BILL_MASTERS',  'Modify'),
    ('ipd.admit',             'IPD_ADMIT',     'Create'),
    ('ipd.masters',           'IPD_MASTERS',   'Modify'),
    ('lab.collect',           'LAB_COLLECT',   'Create'),
    ('lab.result',            'LAB_RESULT',    'Modify'),
    ('lab.verify',            'LAB_RESULT',    'Action'),
    ('lab.masters',           'LAB_MASTERS',   'Modify'),
    ('scm.stock.view',        'SCM_STOCK',     'View'),
    ('scm.opening',           'SCM_OPENING',   'Create'),
    ('scm.masters',           'SCM_MASTERS',   'Modify'),
    ('assets.view',           'AST_REGISTER',  'View'),
    ('assets.manage',         'AST_REGISTER',  'Modify'),
    ('mnt.work',              'MNT_JOBS',      'Modify'),
    ('mnt.manage',            'MNT_JOBS',      'Action'),
    ('er.desk',               'ER_DESK',       'Create'),
    ('er.clinical',           'ER_CLINICAL',   'Modify'),
    ('er.manage',             'ER_MASTERS',    'Modify'),
    ('nur.view',              'NUR_CHART',     'View'),
    ('nur.chart',             'NUR_CHART',     'Create'),
    ('nur.manage',            'NUR_MASTERS',   'Modify'),
    ('abdm.manage',           'ABDM_SETUP',    'Modify'),
    ('masters.employees',     'ADM_EMP',       'Modify'),
    ('masters.facilities',    'ADM_FAC',       'Modify'),
    ('masters.lookups',       'ADM_LISTS',     'Modify'),
    ('admin.users',           'ADM_USERS',     'Modify'),
    ('fx.forms.design',       'STD_FORMS',     'Modify'),
    ('fx.reports.design',     'STD_REPORTS',   'Modify'),
    ('fx.reports.sql',        'STD_REPORTS',   'Action'),
    ('fx.dashboards.design',  'STD_DASH',      'Modify'),
    ('fx.prints.design',      'STD_PRINTS',    'Modify'),
    ('fx.datalists.design',   'STD_DATALISTS', 'Modify'),
    ('fx.menu.design',        'STD_MENU',      'Modify'),
    ('fx.messages.manage',    'STD_MESSAGES',  'Modify')
) AS m (PermissionCode, ScreenCode, Level) ON p.PermissionCode = m.PermissionCode;
GO

-- Anything not listed above shows under "Other permissions" as an action.
UPDATE sec.Permission SET Level = 'Action' WHERE Level IS NULL;
GO
