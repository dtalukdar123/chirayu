/* Change 102: HRMS part 4 — growth and separation.
   - Appraisals: hr.AppraisalCycle (opened by HR for a period), hr.Appraisal (each employee: self review, reporting officer's review,
     HR's final rating and recommendation).
   - Training and credentialing: hr.CredentialType (licences, registrations and certificates such as BLS, with validity),
     hr.Credential (each employee's, with expiry), hr.TrainingSession (+ Attendee: attending can give the credential).
   - Transfers and promotions: hr.Movement (MV/26-27/0001): department and designation from a date; applied on that date.
   - Discipline and grievances: hr.Case (CS/26-27/0001) + hr.CaseNote.
   - Separation: hr.Separation (SP/26-27/0001): resignation or other exit, notice and last working day, exit interview;
     hr.NoDues (each area clears); hr.Settlement (full and final). Relieving ends the employee (and the login).
   Permissions: hr.people.manage (HR), hr.people.view (see, no changes), hr.nodues (clear no-dues for IT, stores, finance …). */

IF COL_LENGTH('hr.TimeSetting', 'NoticeDays') IS NULL
    ALTER TABLE hr.TimeSetting ADD NoticeDays smallint NOT NULL CONSTRAINT DF_HrTimeSetting_Notice DEFAULT (30);
GO

IF OBJECT_ID('hr.AppraisalCycle') IS NULL
BEGIN
    CREATE TABLE hr.AppraisalCycle (
        CycleId     int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrAppraisalCycle PRIMARY KEY,
        FacilityId  int            NOT NULL CONSTRAINT FK_HrAppraisalCycle_Facility REFERENCES core.Facility (FacilityId),
        Name        nvarchar(80)   NOT NULL,
        PeriodFrom  date           NOT NULL,
        PeriodTo    date           NOT NULL,
        SelfDue     date           NOT NULL,
        Status      varchar(6)     NOT NULL CONSTRAINT DF_HrAppraisalCycle_Status DEFAULT ('OPEN') CONSTRAINT CK_HrAppraisalCycle_Status CHECK (Status IN ('OPEN', 'CLOSED')),
        CreatedAt   datetime2(3)   NOT NULL CONSTRAINT DF_HrAppraisalCycle_At DEFAULT (sysutcdatetime()),
        CreatedBy   varchar(50)    NOT NULL,
        ClosedAt    datetime2(3)   NULL,
        ClosedBy    varchar(50)    NULL,
        CONSTRAINT CK_HrAppraisalCycle_Dates CHECK (PeriodTo > PeriodFrom)
    );
    CREATE TABLE hr.Appraisal (
        AppraisalId        int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrAppraisal PRIMARY KEY,
        CycleId            int            NOT NULL CONSTRAINT FK_HrAppraisal_Cycle REFERENCES hr.AppraisalCycle (CycleId),
        EmployeeId         int            NOT NULL CONSTRAINT FK_HrAppraisal_Employee REFERENCES hr.Employee (EmployeeId),
        ManagerEmployeeId  int            NULL CONSTRAINT FK_HrAppraisal_Manager REFERENCES hr.Employee (EmployeeId),
        Status             varchar(8)     NOT NULL CONSTRAINT DF_HrAppraisal_Status DEFAULT ('SELF') CONSTRAINT CK_HrAppraisal_Status CHECK (Status IN ('SELF', 'MANAGER', 'HR', 'DONE')),
        SelfRatings        varchar(30)    NULL,      -- "4,3,5,4,4": one per area
        SelfComments       nvarchar(1000) NULL,
        SelfAt             datetime2(3)   NULL,
        MgrRatings         varchar(30)    NULL,
        MgrComments        nvarchar(1000) NULL,
        MgrAt              datetime2(3)   NULL,
        MgrBy              varchar(50)    NULL,
        FinalRating        decimal(3,1)   NULL,
        Recommendation     varchar(10)    NULL CONSTRAINT CK_HrAppraisal_Rec CHECK (Recommendation IS NULL OR Recommendation IN ('NONE', 'INCREMENT', 'PROMOTION', 'PIP')),
        IncrementPct       decimal(5,2)   NULL,
        HrComments         nvarchar(1000) NULL,
        DoneAt             datetime2(3)   NULL,
        DoneBy             varchar(50)    NULL,
        CONSTRAINT UQ_HrAppraisal UNIQUE (CycleId, EmployeeId)
    );
END
GO

IF OBJECT_ID('hr.CredentialType') IS NULL
BEGIN
    CREATE TABLE hr.CredentialType (
        TypeId            int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrCredentialType PRIMARY KEY,
        FacilityId        int            NOT NULL CONSTRAINT FK_HrCredentialType_Facility REFERENCES core.Facility (FacilityId),
        Name              nvarchar(100)  NOT NULL,
        ValidityMonths    smallint       NULL,      -- NULL: does not expire
        StaffCategoryCode varchar(20)    NULL,      -- who must hold it (NULL: nobody must)
        Mandatory         bit            NOT NULL CONSTRAINT DF_HrCredentialType_Mand DEFAULT (0),
        IsActive          bit            NOT NULL CONSTRAINT DF_HrCredentialType_Active DEFAULT (1),
        CreatedBy         varchar(50)    NOT NULL
    );
    CREATE TABLE hr.TrainingSession (
        SessionId    int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrTrainingSession PRIMARY KEY,
        FacilityId   int            NOT NULL CONSTRAINT FK_HrTrainingSession_Facility REFERENCES core.Facility (FacilityId),
        Title        nvarchar(150)  NOT NULL,
        TypeId       int            NULL CONSTRAINT FK_HrTrainingSession_Type REFERENCES hr.CredentialType (TypeId),
        SessionDate  date           NOT NULL,
        Hours        decimal(4,1)   NOT NULL,
        Trainer      nvarchar(100)  NULL,
        Venue        nvarchar(100)  NULL,
        Notes        nvarchar(300)  NULL,
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_HrTrainingSession_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL
    );
    CREATE TABLE hr.TrainingAttendee (
        SessionId   int           NOT NULL CONSTRAINT FK_HrTrainingAttendee_Session REFERENCES hr.TrainingSession (SessionId),
        EmployeeId  int           NOT NULL CONSTRAINT FK_HrTrainingAttendee_Employee REFERENCES hr.Employee (EmployeeId),
        Attended    bit           NOT NULL CONSTRAINT DF_HrTrainingAttendee_Att DEFAULT (0),
        Score       decimal(5,1)  NULL,
        CONSTRAINT PK_HrTrainingAttendee PRIMARY KEY (SessionId, EmployeeId)
    );
    CREATE TABLE hr.Credential (
        CredentialId  int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrCredential PRIMARY KEY,
        EmployeeId    int            NOT NULL CONSTRAINT FK_HrCredential_Employee REFERENCES hr.Employee (EmployeeId),
        TypeId        int            NOT NULL CONSTRAINT FK_HrCredential_Type REFERENCES hr.CredentialType (TypeId),
        Number        nvarchar(60)   NULL,
        IssuedBy      nvarchar(100)  NULL,
        IssuedOn      date           NOT NULL,
        ExpiresOn     date           NULL,
        SessionId     int            NULL CONSTRAINT FK_HrCredential_Session REFERENCES hr.TrainingSession (SessionId),
        Note          nvarchar(200)  NULL,
        CreatedAt     datetime2(3)   NOT NULL CONSTRAINT DF_HrCredential_At DEFAULT (sysutcdatetime()),
        CreatedBy     varchar(50)    NOT NULL,
        CONSTRAINT CK_HrCredential_Dates CHECK (ExpiresOn IS NULL OR ExpiresOn > IssuedOn)
    );
    CREATE INDEX IX_HrCredential_Employee ON hr.Credential (EmployeeId, TypeId, ExpiresOn);
END
GO

IF OBJECT_ID('hr.Movement') IS NULL
    CREATE TABLE hr.Movement (
        MovementId        int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrMovement PRIMARY KEY,
        MovementNo        varchar(30)    NOT NULL CONSTRAINT UQ_HrMovement_No UNIQUE,
        FacilityId        int            NOT NULL CONSTRAINT FK_HrMovement_Facility REFERENCES core.Facility (FacilityId),
        EmployeeId        int            NOT NULL CONSTRAINT FK_HrMovement_Employee REFERENCES hr.Employee (EmployeeId),
        Kind              varchar(13)    NOT NULL CONSTRAINT CK_HrMovement_Kind CHECK (Kind IN ('TRANSFER', 'PROMOTION', 'REDESIGNATION')),
        FromDepartmentId  int            NULL,
        ToDepartmentId    int            NULL,
        FromDesignation   varchar(20)    NULL,
        ToDesignation     varchar(20)    NULL,
        ToReportsTo       int            NULL,
        EffectiveOn       date           NOT NULL,
        Reason            nvarchar(300)  NOT NULL,
        Status            varchar(9)     NOT NULL CONSTRAINT DF_HrMovement_Status DEFAULT ('PENDING') CONSTRAINT CK_HrMovement_Status CHECK (Status IN ('PENDING', 'APPLIED', 'CANCELLED')),
        AppliedAt         datetime2(3)   NULL,
        CreatedAt         datetime2(3)   NOT NULL CONSTRAINT DF_HrMovement_At DEFAULT (sysutcdatetime()),
        CreatedBy         varchar(50)    NOT NULL
    );
GO

IF OBJECT_ID('hr.[Case]') IS NULL
BEGIN
    CREATE TABLE hr.[Case] (
        CaseId      int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrCase PRIMARY KEY,
        CaseNo      varchar(30)    NOT NULL CONSTRAINT UQ_HrCase_No UNIQUE,
        FacilityId  int            NOT NULL CONSTRAINT FK_HrCase_Facility REFERENCES core.Facility (FacilityId),
        EmployeeId  int            NOT NULL CONSTRAINT FK_HrCase_Employee REFERENCES hr.Employee (EmployeeId),
        Kind        varchar(10)    NOT NULL CONSTRAINT CK_HrCase_Kind CHECK (Kind IN ('GRIEVANCE', 'DISCIPLINE')),
        Category    varchar(12)    NOT NULL,
        Subject     nvarchar(150)  NOT NULL,
        Details     nvarchar(2000) NOT NULL,
        Status      varchar(6)     NOT NULL CONSTRAINT DF_HrCase_Status DEFAULT ('OPEN') CONSTRAINT CK_HrCase_Status CHECK (Status IN ('OPEN', 'REVIEW', 'CLOSED')),
        Action      varchar(16)    NULL CONSTRAINT CK_HrCase_Action CHECK (Action IS NULL OR Action IN ('NONE', 'RESOLVED', 'COUNSELLED', 'VERBAL_WARNING', 'WRITTEN_WARNING', 'SHOW_CAUSE', 'SUSPENSION', 'TERMINATION')),
        Outcome     nvarchar(1000) NULL,
        RaisedAt    datetime2(3)   NOT NULL CONSTRAINT DF_HrCase_At DEFAULT (sysutcdatetime()),
        RaisedBy    varchar(50)    NOT NULL,
        ClosedAt    datetime2(3)   NULL,
        ClosedBy    varchar(50)    NULL
    );
    CREATE TABLE hr.CaseNote (
        NoteId   int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrCaseNote PRIMARY KEY,
        CaseId   int            NOT NULL CONSTRAINT FK_HrCaseNote_Case REFERENCES hr.[Case] (CaseId),
        Note     nvarchar(1000) NOT NULL,
        At       datetime2(3)   NOT NULL CONSTRAINT DF_HrCaseNote_At DEFAULT (sysutcdatetime()),
        [By]     varchar(50)    NOT NULL
    );
END
GO

IF OBJECT_ID('hr.Separation') IS NULL
BEGIN
    CREATE TABLE hr.Separation (
        SeparationId      int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrSeparation PRIMARY KEY,
        SepNo             varchar(30)    NOT NULL CONSTRAINT UQ_HrSeparation_No UNIQUE,
        FacilityId        int            NOT NULL CONSTRAINT FK_HrSeparation_Facility REFERENCES core.Facility (FacilityId),
        EmployeeId        int            NOT NULL CONSTRAINT FK_HrSeparation_Employee REFERENCES hr.Employee (EmployeeId),
        Kind              varchar(12)    NOT NULL CONSTRAINT CK_HrSeparation_Kind CHECK (Kind IN ('RESIGNATION', 'TERMINATION', 'RETIREMENT', 'CONTRACT_END', 'DEATH', 'ABSCONDING')),
        SubmittedOn       date           NOT NULL,
        Reason            nvarchar(500)  NOT NULL,
        RequestedLastDay  date           NULL,
        NoticeDays        smallint       NOT NULL,
        NoticeWaived      bit            NOT NULL CONSTRAINT DF_HrSeparation_Waived DEFAULT (0),
        LastWorkingDay    date           NULL,
        Status            varchar(9)     NOT NULL CONSTRAINT DF_HrSeparation_Status DEFAULT ('SUBMITTED')
                          CONSTRAINT CK_HrSeparation_Status CHECK (Status IN ('SUBMITTED', 'ACCEPTED', 'RELIEVED', 'WITHDRAWN', 'REJECTED')),
        AcceptedAt        datetime2(3)   NULL,
        AcceptedBy        varchar(50)    NULL,
        AcceptNote        nvarchar(300)  NULL,
        RelievedAt        datetime2(3)   NULL,
        RelievedBy        varchar(50)    NULL,
        ExitReason        varchar(12)    NULL,
        ExitRatings       varchar(20)    NULL,      -- job, manager, pay, environment, growth: 1-5 each
        ExitComments      nvarchar(1000) NULL,
        WouldRejoin       bit            NULL,
        ExitAt            datetime2(3)   NULL,
        ExitBy            varchar(50)    NULL,
        CreatedAt         datetime2(3)   NOT NULL CONSTRAINT DF_HrSeparation_At DEFAULT (sysutcdatetime()),
        CreatedBy         varchar(50)    NOT NULL
    );
    CREATE TABLE hr.NoDues (
        SeparationId  int            NOT NULL CONSTRAINT FK_HrNoDues_Separation REFERENCES hr.Separation (SeparationId),
        Area          varchar(8)     NOT NULL CONSTRAINT CK_HrNoDues_Area CHECK (Area IN ('DEPT', 'IT', 'STORES', 'LIBRARY', 'FINANCE', 'ADMIN', 'HR')),
        Cleared       bit            NOT NULL CONSTRAINT DF_HrNoDues_Cleared DEFAULT (0),
        Recovery      decimal(12,2)  NOT NULL CONSTRAINT DF_HrNoDues_Rec DEFAULT (0),
        Note          nvarchar(300)  NULL,
        ClearedAt     datetime2(3)   NULL,
        ClearedBy     varchar(50)    NULL,
        CONSTRAINT PK_HrNoDues PRIMARY KEY (SeparationId, Area),
        CONSTRAINT CK_HrNoDues_Rec CHECK (Recovery >= 0)
    );
    CREATE TABLE hr.Settlement (
        SeparationId    int            NOT NULL CONSTRAINT PK_HrSettlement PRIMARY KEY CONSTRAINT FK_HrSettlement_Separation REFERENCES hr.Separation (SeparationId),
        Status          varchar(8)     NOT NULL CONSTRAINT DF_HrSettlement_Status DEFAULT ('DRAFT') CONSTRAINT CK_HrSettlement_Status CHECK (Status IN ('DRAFT', 'APPROVED', 'PAID')),
        MonthlyGross    decimal(12,2)  NOT NULL,
        Basic           decimal(12,2)  NOT NULL,
        SalaryDays      decimal(5,1)   NOT NULL,
        SalaryAmount    decimal(12,2)  NOT NULL,
        LeaveDays       decimal(6,1)   NOT NULL,
        LeaveEncash     decimal(12,2)  NOT NULL,
        ServiceYears    decimal(5,2)   NOT NULL,
        Gratuity        decimal(12,2)  NOT NULL,
        NoticeShortDays smallint       NOT NULL,
        NoticeRecovery  decimal(12,2)  NOT NULL,
        LoanRecovery    decimal(12,2)  NOT NULL,
        NoDuesRecovery  decimal(12,2)  NOT NULL,
        OtherEarn       decimal(12,2)  NOT NULL CONSTRAINT DF_HrSettlement_OE DEFAULT (0),
        OtherDed        decimal(12,2)  NOT NULL CONSTRAINT DF_HrSettlement_OD DEFAULT (0),
        OtherNote       nvarchar(300)  NULL,
        NetPayable      decimal(12,2)  NOT NULL,
        Notes           nvarchar(500)  NULL,
        ComputedAt      datetime2(3)   NOT NULL CONSTRAINT DF_HrSettlement_At DEFAULT (sysutcdatetime()),
        ComputedBy      varchar(50)    NOT NULL,
        ApprovedAt      datetime2(3)   NULL,
        ApprovedBy      varchar(50)    NULL,
        PaidOn          date           NULL,
        PaidRef         nvarchar(60)   NULL
    );
END
GO

/* ---- starting credential types for every location */
INSERT hr.CredentialType (FacilityId, Name, ValidityMonths, StaffCategoryCode, Mandatory, CreatedBy)
SELECT f.FacilityId, s.Name, s.Months, s.Cat, s.Mand, 'change-102'
  FROM core.Facility f CROSS JOIN (VALUES
    (N'Medical council registration', 60, 'MEDICAL', 1),
    (N'Nursing council registration', 60, 'NURSING', 1),
    (N'Paramedical council registration', 60, NULL, 0),
    (N'Basic life support (BLS)', 24, 'NURSING', 1),
    (N'Advanced cardiac life support (ACLS)', 24, NULL, 0),
    (N'Fire safety training', 12, NULL, 0),
    (N'Infection control training', 12, NULL, 0),
    (N'NABH standards awareness', 12, NULL, 0),
    (N'Radiation safety (AERB)', 60, NULL, 0)) s (Name, Months, Cat, Mand)
 WHERE NOT EXISTS (SELECT 1 FROM hr.CredentialType x WHERE x.FacilityId = f.FacilityId);
GO

MERGE sec.Permission AS t
USING (VALUES
    ('hr.people.manage', 'HR', N'HR: appraisals, training and credentials, transfers and promotions, discipline and grievances, exits and settlement', 400),
    ('hr.people.view',   'HR', N'See appraisals, credentials, movements, cases and exits of everyone (no changes)',                                 410),
    ('hr.nodues',        'HR', N'Clear no-dues of leaving employees for my area (IT, stores, library, finance, administration)',                   420)
) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);
GO
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode FROM sec.Role r JOIN sec.Permission p ON
       (r.Code = 'ADMIN' AND p.PermissionCode IN ('hr.people.manage', 'hr.people.view', 'hr.nodues'))
    OR (p.PermissionCode IN ('hr.people.manage', 'hr.people.view') AND EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = 'hr.hiring.manage'))
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO

PRINT 'Change 102 done: appraisals, credentials and training, movements, cases, separation, no-dues and settlement.';
