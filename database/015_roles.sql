/* =====================================================================
   Change 015: Roles and permissions screen.
   Run once against the HMIS database after 014. Safe to run again.

   - sec.Role gains IsActive, UpdatedAt and UpdatedBy
     (an inactive role gives no permissions at sign-in and cannot be given to a login)
   - sec.Permission gains SortOrder, so the screen lists permissions in a sensible order
   - Clearer names for the existing permissions
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF COL_LENGTH('sec.Role', 'IsActive') IS NULL
    ALTER TABLE sec.Role ADD IsActive bit NOT NULL CONSTRAINT DF_Role_IsActive DEFAULT (1);
IF COL_LENGTH('sec.Role', 'UpdatedAt') IS NULL
    ALTER TABLE sec.Role ADD UpdatedAt datetime2(3) NULL;
IF COL_LENGTH('sec.Role', 'UpdatedBy') IS NULL
    ALTER TABLE sec.Role ADD UpdatedBy varchar(50) NULL;
IF COL_LENGTH('sec.Permission', 'SortOrder') IS NULL
    ALTER TABLE sec.Permission ADD SortOrder int NOT NULL CONSTRAINT DF_Permission_Sort DEFAULT (100);
GO

-- The Administrator role is always active.
UPDATE sec.Role SET IsActive = 1 WHERE Code = 'ADMIN' AND IsActive = 0;

MERGE sec.Permission AS t
USING (VALUES
    ('patient.view',          'FRONT_OFFICE', N'View patient records and search patients', 10),
    ('patient.register',      'FRONT_OFFICE', N'Register new patients', 20),
    ('patient.edit',          'FRONT_OFFICE', N'Change patient details and documents', 30),
    ('opd.book',              'OPD',          N'Book appointments and register OPD visits', 10),
    ('opd.queue',             'OPD',          N'Call, start, complete or cancel OPD visits', 20),
    ('opd.masters',           'OPD',          N'Edit departments, doctors and OPD schedules', 30),
    ('bill.create',           'BILLING',      N'Make OP bills and collect payments', 10),
    ('bill.cancel',           'BILLING',      N'Cancel bills', 20),
    ('bill.discount.approve', 'BILLING',      N'Approve discounts above the role limit', 30),
    ('masters.billing',       'BILLING',      N'Edit services, tariffs, companies and insurers', 40),
    ('masters.lookups',       'ADMIN',        N'Edit lists and codes', 10),
    ('masters.facilities',    'ADMIN',        N'Edit facilities and departments', 20),
    ('masters.employees',     'ADMIN',        N'Add and edit employees', 30),
    ('admin.users',           'ADMIN',        N'Manage logins, roles and permissions', 40),
    ('fx.forms.design',       'STUDIO',       N'Design forms and publish them', 10),
    ('fx.datalists.design',   'STUDIO',       N'Write data lists (queries that fill drop-downs and search fields)', 20),
    ('fx.reports.design',     'STUDIO',       N'Design reports', 30),
    ('fx.menu.design',        'STUDIO',       N'Add modules and menu entries, hide built-in screens', 40)
) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN MATCHED THEN UPDATE SET Name = s.Name, SortOrder = s.SortOrder
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);

-- The Administrator role always has every permission.
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode FROM sec.Role r CROSS JOIN sec.Permission p
 WHERE r.Code = 'ADMIN' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO

PRINT 'Change 015 (roles and permissions) applied.';
