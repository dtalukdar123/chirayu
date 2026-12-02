/* =====================================================================
   Change 006: common designations, employee master, users linked to
   employees and doctors.
   Run once against the HMIS database after 005. Safe to run again.

   - Designations become one list for all staff (DESIGNATION). The doctor
     designations from change 005 are moved into it, keeping any edits.
   - New lists: Staff category (STAFF_CAT), Employment type (EMP_TYPE).
   - hr.Employee: the employee master. Codes EMP00001, EMP00002, ... are
     issued by the API.
   - sec.AppUser.EmployeeId: the login of an employee (one login each).
   - opd.Doctor.EmployeeId: a doctor on the payroll is linked to his or her
     employee record; visiting consultants have none.
   - opd.Doctor.UserId: the doctor's login (one login per doctor).
   - Permission masters.employees (Admin).
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;   -- needed for the filtered unique indexes
GO

/* ---------------- designations: one common list ---------------- */
IF NOT EXISTS (SELECT 1 FROM core.LookupType WHERE TypeCode = 'DESIGNATION')
    INSERT core.LookupType (TypeCode, Name, IsSystem) VALUES ('DESIGNATION', N'Designations', 1);

-- Bring over the doctor designations (including any added or renamed in the app).
INSERT core.LookupValue (TypeCode, Code, Name, SortOrder, IsActive, CreatedBy)
SELECT 'DESIGNATION', d.Code, d.Name, d.SortOrder, d.IsActive, 'change-006'
  FROM core.LookupValue d
 WHERE d.TypeCode = 'DOC_DESIG'
   AND NOT EXISTS (SELECT 1 FROM core.LookupValue x WHERE x.TypeCode = 'DESIGNATION' AND x.Code = d.Code);
GO

MERGE core.LookupType AS t
USING (VALUES
    ('DESIGNATION', N'Designations'),
    ('STAFF_CAT', N'Staff category'),
    ('EMP_TYPE', N'Employment type')
) AS s (TypeCode, Name)
ON t.TypeCode = s.TypeCode
WHEN NOT MATCHED THEN INSERT (TypeCode, Name, IsSystem) VALUES (s.TypeCode, s.Name, 1);

MERGE core.LookupValue AS t
USING (VALUES
    ('DESIGNATION', 'PROF_HOD', N'Professor & Head', 10),
    ('DESIGNATION', 'PROF', N'Professor', 20),
    ('DESIGNATION', 'ASSOC_PROF', N'Associate Professor', 30),
    ('DESIGNATION', 'ASST_PROF', N'Assistant Professor', 40),
    ('DESIGNATION', 'SR_CONSULT', N'Senior Consultant', 50),
    ('DESIGNATION', 'CONSULT', N'Consultant', 60),
    ('DESIGNATION', 'VISIT_CONSULT', N'Visiting Consultant', 70),
    ('DESIGNATION', 'SR_RES', N'Senior Resident', 80),
    ('DESIGNATION', 'JR_RES', N'Junior Resident', 90),
    ('DESIGNATION', 'MO', N'Medical Officer', 100),
    ('DESIGNATION', 'DIRECTOR', N'Director', 110),
    ('DESIGNATION', 'MED_SUPDT', N'Medical Superintendent', 120),
    ('DESIGNATION', 'NURS_SUPDT', N'Nursing Superintendent', 130),
    ('DESIGNATION', 'DY_NURS_SUPDT', N'Deputy Nursing Superintendent', 140),
    ('DESIGNATION', 'NURS_SISTER', N'Nursing Sister / Ward In-charge', 150),
    ('DESIGNATION', 'STAFF_NURSE', N'Staff Nurse', 160),
    ('DESIGNATION', 'ANM', N'ANM', 170),
    ('DESIGNATION', 'PHARMACIST', N'Pharmacist', 180),
    ('DESIGNATION', 'LAB_TECH', N'Laboratory Technician', 190),
    ('DESIGNATION', 'RAD_TECH', N'Radiographer', 200),
    ('DESIGNATION', 'OT_TECH', N'OT Technician', 210),
    ('DESIGNATION', 'PHYSIO', N'Physiotherapist', 220),
    ('DESIGNATION', 'DIETITIAN', N'Dietitian', 230),
    ('DESIGNATION', 'FO_EXEC', N'Front Office Executive', 240),
    ('DESIGNATION', 'BILL_EXEC', N'Billing Executive', 250),
    ('DESIGNATION', 'MRD_OFFICER', N'Medical Records Officer', 260),
    ('DESIGNATION', 'IT_EXEC', N'IT Executive', 270),
    ('DESIGNATION', 'HR_EXEC', N'HR Executive', 280),
    ('DESIGNATION', 'ACCOUNTANT', N'Accountant', 290),
    ('DESIGNATION', 'MANAGER', N'Manager', 300),
    ('DESIGNATION', 'ADMINISTRATOR', N'Hospital Administrator', 310),
    ('DESIGNATION', 'STORE_KEEPER', N'Store Keeper', 320),
    ('DESIGNATION', 'BIOMED_ENGG', N'Biomedical Engineer', 330),
    ('DESIGNATION', 'HK_SUPERVISOR', N'Housekeeping Supervisor', 340),
    ('DESIGNATION', 'WARD_ATTENDANT', N'Ward Attendant', 350),
    ('DESIGNATION', 'SECURITY', N'Security Guard', 360),
    ('DESIGNATION', 'DRIVER', N'Ambulance Driver', 370),
    ('STAFF_CAT', 'MEDICAL', N'Medical (doctors)', 10),
    ('STAFF_CAT', 'NURSING', N'Nursing', 20),
    ('STAFF_CAT', 'PARAMED', N'Paramedical and technical', 30),
    ('STAFF_CAT', 'ADMIN', N'Administrative', 40),
    ('STAFF_CAT', 'SUPPORT', N'Support services', 50),
    ('EMP_TYPE', 'PERM', N'Permanent', 10),
    ('EMP_TYPE', 'PROB', N'On probation', 20),
    ('EMP_TYPE', 'CONTRACT', N'Contract', 30),
    ('EMP_TYPE', 'RESIDENT', N'Resident / trainee', 40),
    ('EMP_TYPE', 'VISITING', N'Visiting / part-time', 50),
    ('EMP_TYPE', 'OUTSRC', N'Outsourced', 60)
) AS s (TypeCode, Code, Name, SortOrder)
ON t.TypeCode = s.TypeCode AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, CreatedBy) VALUES (s.TypeCode, s.Code, s.Name, s.SortOrder, 'change-006');
GO

-- The doctor-only list is no longer needed (doctors keep the same codes).
DELETE core.LookupValue WHERE TypeCode = 'DOC_DESIG';
DELETE core.LookupType WHERE TypeCode = 'DOC_DESIG';
GO

/* ---------------- employees ---------------- */
IF SCHEMA_ID('hr') IS NULL EXEC('CREATE SCHEMA hr');
GO

IF OBJECT_ID('hr.Employee') IS NULL
BEGIN
    CREATE TABLE hr.Employee (
        EmployeeId          int IDENTITY(1,1) NOT NULL CONSTRAINT PK_Employee PRIMARY KEY,
        FacilityId          int            NOT NULL CONSTRAINT FK_Employee_Facility REFERENCES core.Facility (FacilityId),
        EmpCode             varchar(20)    NOT NULL,
        TitleCode           varchar(20)    NULL,
        FirstName           nvarchar(60)   NOT NULL,
        MiddleName          nvarchar(60)   NULL,
        LastName            nvarchar(60)   NULL,
        GenderCode          varchar(20)    NULL,
        DateOfBirth         date           NULL,
        Mobile              varchar(15)    NULL,
        Email               varchar(120)   NULL,
        DepartmentId        int            NOT NULL CONSTRAINT FK_Employee_Department REFERENCES core.Department (DepartmentId),
        DesignationCode     varchar(20)    NULL,
        StaffCategoryCode   varchar(20)    NULL,
        EmploymentTypeCode  varchar(20)    NULL,
        DateOfJoining       date           NULL,
        DateOfLeaving       date           NULL,
        ReportsToEmployeeId int            NULL CONSTRAINT FK_Employee_ReportsTo REFERENCES hr.Employee (EmployeeId),
        PhotoContentType    varchar(20)    NULL,
        PhotoData           varbinary(max) NULL,
        IsActive            bit            NOT NULL CONSTRAINT DF_Employee_Active DEFAULT (1),
        RowVer              rowversion     NOT NULL,
        CreatedAt           datetime2(3)   NOT NULL CONSTRAINT DF_Employee_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy           varchar(50)    NOT NULL,
        UpdatedAt           datetime2(3)   NULL,
        UpdatedBy           varchar(50)    NULL,
        CONSTRAINT UQ_Employee_Code UNIQUE (FacilityId, EmpCode),
        CONSTRAINT CK_Employee_Mobile CHECK (Mobile IS NULL OR Mobile NOT LIKE '%[^0-9]%'),
        CONSTRAINT CK_Employee_Dates CHECK (DateOfLeaving IS NULL OR DateOfJoining IS NULL OR DateOfLeaving >= DateOfJoining)
    );
    CREATE INDEX IX_Employee_Department ON hr.Employee (DepartmentId, IsActive);
    CREATE INDEX IX_Employee_Name ON hr.Employee (FirstName, LastName);
    CREATE INDEX IX_Employee_Mobile ON hr.Employee (Mobile);
END
GO

/* ---------------- links: user <-> employee, doctor <-> employee, doctor <-> user ---------------- */
IF COL_LENGTH('sec.AppUser', 'EmployeeId') IS NULL
    ALTER TABLE sec.AppUser ADD EmployeeId int NULL CONSTRAINT FK_AppUser_Employee REFERENCES hr.Employee (EmployeeId);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_AppUser_Employee')
    CREATE UNIQUE INDEX UX_AppUser_Employee ON sec.AppUser (EmployeeId) WHERE EmployeeId IS NOT NULL;

IF COL_LENGTH('opd.Doctor', 'EmployeeId') IS NULL
    ALTER TABLE opd.Doctor ADD EmployeeId int NULL CONSTRAINT FK_Doctor_Employee REFERENCES hr.Employee (EmployeeId);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_Doctor_Employee')
    CREATE UNIQUE INDEX UX_Doctor_Employee ON opd.Doctor (EmployeeId) WHERE EmployeeId IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_Doctor_User')
    CREATE UNIQUE INDEX UX_Doctor_User ON opd.Doctor (UserId) WHERE UserId IS NOT NULL;
GO

/* ---------------- permission ---------------- */
IF NOT EXISTS (SELECT 1 FROM sec.Permission WHERE PermissionCode = 'masters.employees')
    INSERT sec.Permission (PermissionCode, ModuleCode, Name) VALUES ('masters.employees', 'ADMIN', N'Add and edit employees');
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, 'masters.employees' FROM sec.Role r
 WHERE r.Code = 'ADMIN' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = 'masters.employees');
GO

PRINT 'Change 006 applied.';
