/* =====================================================================
   081: HRMS part 1 — hiring, from the department's request to the day the person joins.
   Requisition (HOD) → HR check → approval (CEO) → job opening (published on the careers page or not)
   → applications (online, walk-in, referral, consultant, campus) → screening → interviews HOD → HR → CEO
   → selection → offer and letter of intent (LOI), which the candidate accepts or declines online
   → pre-joining documents (uploaded by the candidate or HR, verified by HR) → joining, which makes the employee record.
   ===================================================================== */
IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = 'hr') EXEC('CREATE SCHEMA hr');
GO

IF OBJECT_ID('hr.Requisition') IS NULL
BEGIN
    CREATE TABLE hr.Requisition (
        RequisitionId      int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrRequisition PRIMARY KEY,
        FacilityId         int            NOT NULL CONSTRAINT FK_HrRequisition_Facility REFERENCES core.Facility (FacilityId),
        ReqNo              varchar(20)    NOT NULL CONSTRAINT UQ_HrRequisition_No UNIQUE,
        DepartmentId       int            NOT NULL CONSTRAINT FK_HrRequisition_Dept REFERENCES core.Department (DepartmentId),
        DesignationCode    varchar(20)    NOT NULL,
        StaffCategoryCode  varchar(20)    NULL,
        EmploymentTypeCode varchar(20)    NULL,
        Positions          int            NOT NULL CONSTRAINT CK_HrRequisition_Positions CHECK (Positions BETWEEN 1 AND 500),
        Filled             int            NOT NULL CONSTRAINT DF_HrRequisition_Filled DEFAULT (0),
        Reason             varchar(12)    NOT NULL CONSTRAINT CK_HrRequisition_Reason CHECK (Reason IN ('NEW', 'REPLACEMENT', 'EXPANSION', 'TEMPORARY')),
        ReplacesName       nvarchar(120)  NULL,
        Qualification      nvarchar(300)  NULL,
        Experience         nvarchar(120)  NULL,
        SalaryFrom         decimal(12,2)  NULL,
        SalaryTo           decimal(12,2)  NULL,
        NeededBy           date           NULL,
        Justification      nvarchar(1000) NULL,
        Status             varchar(12)    NOT NULL CONSTRAINT CK_HrRequisition_Status CHECK (Status IN ('SUBMITTED', 'HR_OK', 'APPROVED', 'REJECTED', 'FILLED', 'CANCELLED')),
        RaisedBy           varchar(50)    NOT NULL,
        RaisedAt           datetime2(3)   NOT NULL CONSTRAINT DF_HrRequisition_RaisedAt DEFAULT (sysutcdatetime()),
        HrBy               varchar(50)    NULL,
        HrAt               datetime2(3)   NULL,
        HrNote             nvarchar(500)  NULL,
        ApprovedBy         varchar(50)    NULL,
        ApprovedAt         datetime2(3)   NULL,
        ApproveNote        nvarchar(500)  NULL,
        UpdatedAt          datetime2(3)   NULL,
        UpdatedBy          varchar(50)    NULL,
        CONSTRAINT CK_HrRequisition_Salary CHECK (SalaryFrom IS NULL OR SalaryTo IS NULL OR SalaryTo >= SalaryFrom)
    );
    CREATE INDEX IX_HrRequisition_Status ON hr.Requisition (FacilityId, Status);
END
GO

IF OBJECT_ID('hr.Opening') IS NULL
BEGIN
    CREATE TABLE hr.Opening (
        OpeningId          int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrOpening PRIMARY KEY,
        FacilityId         int            NOT NULL CONSTRAINT FK_HrOpening_Facility REFERENCES core.Facility (FacilityId),
        Code               varchar(20)    NOT NULL CONSTRAINT UQ_HrOpening_Code UNIQUE,
        RequisitionId      int            NULL CONSTRAINT FK_HrOpening_Req REFERENCES hr.Requisition (RequisitionId),
        Title              nvarchar(150)  NOT NULL,
        DepartmentId       int            NOT NULL CONSTRAINT FK_HrOpening_Dept REFERENCES core.Department (DepartmentId),
        DesignationCode    varchar(20)    NOT NULL,
        StaffCategoryCode  varchar(20)    NULL,
        EmploymentTypeCode varchar(20)    NULL,
        Positions          int            NOT NULL CONSTRAINT CK_HrOpening_Positions CHECK (Positions BETWEEN 1 AND 500),
        Location           nvarchar(120)  NULL,
        Description        nvarchar(4000) NULL,
        Requirements       nvarchar(2000) NULL,
        SalaryText         nvarchar(120)  NULL,
        ClosesOn           date           NULL,
        IsPublished        bit            NOT NULL CONSTRAINT DF_HrOpening_Published DEFAULT (0),
        Status             varchar(8)     NOT NULL CONSTRAINT CK_HrOpening_Status CHECK (Status IN ('OPEN', 'HOLD', 'CLOSED')),
        CreatedAt          datetime2(3)   NOT NULL CONSTRAINT DF_HrOpening_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy          varchar(50)    NOT NULL,
        UpdatedAt          datetime2(3)   NULL,
        UpdatedBy          varchar(50)    NULL
    );
    CREATE INDEX IX_HrOpening_Status ON hr.Opening (Status, IsPublished);
END
GO

IF OBJECT_ID('hr.Candidate') IS NULL
BEGIN
    CREATE TABLE hr.Candidate (
        CandidateId        int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrCandidate PRIMARY KEY,
        Name               nvarchar(120)  NOT NULL,
        GenderCode         varchar(20)    NULL,
        DateOfBirth        date           NULL,
        Mobile             varchar(15)    NOT NULL,
        Email              varchar(120)   NULL,
        City               nvarchar(80)   NULL,
        Qualification      nvarchar(300)  NULL,
        ExperienceYears    decimal(4,1)   NULL,
        CurrentEmployer    nvarchar(150)  NULL,
        CurrentCtc         decimal(12,2)  NULL,
        ExpectedCtc        decimal(12,2)  NULL,
        NoticeDays         int            NULL,
        CreatedAt          datetime2(3)   NOT NULL CONSTRAINT DF_HrCandidate_CreatedAt DEFAULT (sysutcdatetime()),
        UpdatedAt          datetime2(3)   NULL,
        CONSTRAINT CK_HrCandidate_Mobile CHECK (Mobile NOT LIKE '%[^0-9]%')
    );
    CREATE INDEX IX_HrCandidate_Mobile ON hr.Candidate (Mobile);
END
GO

IF OBJECT_ID('hr.Application') IS NULL
BEGIN
    CREATE TABLE hr.Application (
        ApplicationId      int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrApplication PRIMARY KEY,
        FacilityId         int            NOT NULL CONSTRAINT FK_HrApplication_Facility REFERENCES core.Facility (FacilityId),
        AppNo              varchar(20)    NOT NULL CONSTRAINT UQ_HrApplication_No UNIQUE,
        OpeningId          int            NOT NULL CONSTRAINT FK_HrApplication_Opening REFERENCES hr.Opening (OpeningId),
        CandidateId        int            NOT NULL CONSTRAINT FK_HrApplication_Candidate REFERENCES hr.Candidate (CandidateId),
        Source             varchar(12)    NOT NULL CONSTRAINT CK_HrApplication_Source CHECK (Source IN ('ONLINE', 'WALKIN', 'REFERRAL', 'CONSULTANT', 'CAMPUS', 'OTHER')),
        ReferredBy         nvarchar(120)  NULL,
        Stage              varchar(12)    NOT NULL CONSTRAINT CK_HrApplication_Stage CHECK (Stage IN ('APPLIED', 'SHORTLISTED', 'INTERVIEW', 'SELECTED', 'OFFERED', 'ACCEPTED', 'JOINED', 'ON_HOLD', 'REJECTED', 'DECLINED', 'WITHDRAWN')),
        StageAt            datetime2(3)   NOT NULL CONSTRAINT DF_HrApplication_StageAt DEFAULT (sysutcdatetime()),
        Rating             tinyint        NULL CONSTRAINT CK_HrApplication_Rating CHECK (Rating BETWEEN 1 AND 5),
        ScreenNote         nvarchar(1000) NULL,
        ResumeName         nvarchar(200)  NULL,
        ResumeType         varchar(100)   NULL,
        ResumeData         varbinary(max) NULL,
        PortalKey          char(32)       NOT NULL CONSTRAINT UQ_HrApplication_Key UNIQUE,
        OfferCtc           decimal(12,2)  NULL,
        OfferDesignationCode varchar(20)  NULL,
        OfferDepartmentId  int            NULL CONSTRAINT FK_HrApplication_OfferDept REFERENCES core.Department (DepartmentId),
        OfferJoiningDate   date           NULL,
        ReportsToEmployeeId int           NULL CONSTRAINT FK_HrApplication_ReportsTo REFERENCES hr.Employee (EmployeeId),
        OfferNote          nvarchar(2000) NULL,
        LoiNo              varchar(24)    NULL,
        LoiAt              datetime2(3)   NULL,
        LoiBy              varchar(50)    NULL,
        Response           varchar(10)    NULL CONSTRAINT CK_HrApplication_Response CHECK (Response IN ('ACCEPTED', 'DECLINED')),
        RespondedAt        datetime2(3)   NULL,
        ResponseNote       nvarchar(500)  NULL,
        ResponseBy         varchar(50)    NULL,
        JoinedOn           date           NULL,
        EmployeeId         int            NULL CONSTRAINT FK_HrApplication_Employee REFERENCES hr.Employee (EmployeeId),
        CreatedAt          datetime2(3)   NOT NULL CONSTRAINT DF_HrApplication_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy          varchar(50)    NOT NULL,
        UpdatedAt          datetime2(3)   NULL,
        UpdatedBy          varchar(50)    NULL
    );
    CREATE INDEX IX_HrApplication_Opening ON hr.Application (OpeningId, Stage);
    CREATE INDEX IX_HrApplication_Stage ON hr.Application (FacilityId, Stage);
    CREATE UNIQUE INDEX UX_HrApplication_Candidate ON hr.Application (OpeningId, CandidateId);
END
GO

IF OBJECT_ID('hr.Interview') IS NULL
BEGIN
    CREATE TABLE hr.Interview (
        InterviewId        int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrInterview PRIMARY KEY,
        ApplicationId      int            NOT NULL CONSTRAINT FK_HrInterview_App REFERENCES hr.Application (ApplicationId),
        Round              varchar(4)     NOT NULL CONSTRAINT CK_HrInterview_Round CHECK (Round IN ('HOD', 'HR', 'CEO')),
        ScheduledAt        datetime2(0)   NOT NULL,
        Mode               varchar(10)    NOT NULL CONSTRAINT CK_HrInterview_Mode CHECK (Mode IN ('IN_PERSON', 'VIDEO', 'PHONE')),
        Place              nvarchar(200)  NULL,
        InterviewerUser    varchar(50)    NULL,
        InterviewerName    nvarchar(120)  NULL,
        Result             varchar(8)     NOT NULL CONSTRAINT CK_HrInterview_Result CHECK (Result IN ('PENDING', 'PASS', 'FAIL', 'HOLD', 'NO_SHOW')),
        Scores             nvarchar(400)  NULL CONSTRAINT CK_HrInterview_Scores CHECK (Scores IS NULL OR ISJSON(Scores) = 1),
        Remarks            nvarchar(1000) NULL,
        DoneBy             varchar(50)    NULL,
        DoneAt             datetime2(3)   NULL,
        CreatedBy          varchar(50)    NOT NULL,
        CreatedAt          datetime2(3)   NOT NULL CONSTRAINT DF_HrInterview_CreatedAt DEFAULT (sysutcdatetime())
    );
    CREATE INDEX IX_HrInterview_App ON hr.Interview (ApplicationId);
    CREATE INDEX IX_HrInterview_User ON hr.Interview (InterviewerUser, Result);
END
GO

IF OBJECT_ID('hr.ApplicationDoc') IS NULL
BEGIN
    CREATE TABLE hr.ApplicationDoc (
        DocId              int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrApplicationDoc PRIMARY KEY,
        ApplicationId      int            NOT NULL CONSTRAINT FK_HrApplicationDoc_App REFERENCES hr.Application (ApplicationId),
        DocTypeCode        varchar(20)    NOT NULL,
        FileName           nvarchar(200)  NOT NULL,
        ContentType        varchar(100)   NOT NULL,
        Data               varbinary(max) NOT NULL,
        UploadedAt         datetime2(3)   NOT NULL CONSTRAINT DF_HrApplicationDoc_At DEFAULT (sysutcdatetime()),
        UploadedBy         varchar(50)    NOT NULL,
        Status             varchar(10)    NOT NULL CONSTRAINT CK_HrApplicationDoc_Status CHECK (Status IN ('RECEIVED', 'VERIFIED', 'REJECTED')),
        CheckedBy          varchar(50)    NULL,
        CheckedAt          datetime2(3)   NULL,
        Note               nvarchar(300)  NULL
    );
    CREATE INDEX IX_HrApplicationDoc_App ON hr.ApplicationDoc (ApplicationId, DocTypeCode);
END
GO

IF OBJECT_ID('hr.ApplicationLog') IS NULL
BEGIN
    CREATE TABLE hr.ApplicationLog (
        LogId              bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrApplicationLog PRIMARY KEY,
        ApplicationId      int            NOT NULL CONSTRAINT FK_HrApplicationLog_App REFERENCES hr.Application (ApplicationId),
        At                 datetime2(3)   NOT NULL CONSTRAINT DF_HrApplicationLog_At DEFAULT (sysutcdatetime()),
        DoneBy             varchar(50)    NOT NULL,
        Action             nvarchar(80)   NOT NULL,
        Note               nvarchar(1000) NULL
    );
    CREATE INDEX IX_HrApplicationLog_App ON hr.ApplicationLog (ApplicationId, At);
END
GO

-- Pre-joining documents (HR_DOC; Required = asked from everyone) and where applications come from
MERGE core.LookupType AS t
USING (VALUES ('HR_DOC', N'Pre-joining documents')) AS s (TypeCode, Name)
ON t.TypeCode = s.TypeCode
WHEN NOT MATCHED THEN INSERT (TypeCode, Name) VALUES (s.TypeCode, s.Name);
MERGE core.LookupValue AS t
USING (VALUES
    ('HR_DOC', 'PHOTO',    N'Passport-size photo', 1),
    ('HR_DOC', 'ID',       N'Identity proof (Aadhaar, PAN, passport)', 2),
    ('HR_DOC', 'PAN',      N'PAN card', 3),
    ('HR_DOC', 'ADDRESS',  N'Address proof', 4),
    ('HR_DOC', 'EDU',      N'Educational certificates and mark sheets', 5),
    ('HR_DOC', 'REG',      N'Professional registration (NMC / state council / nursing council)', 6),
    ('HR_DOC', 'EXP',      N'Experience letters', 7),
    ('HR_DOC', 'RELIEVE',  N'Relieving letter from the last employer', 8),
    ('HR_DOC', 'PAYSLIP',  N'Last three salary slips', 9),
    ('HR_DOC', 'BANK',     N'Bank account details (cancelled cheque)', 10),
    ('HR_DOC', 'MEDICAL',  N'Medical fitness certificate', 11),
    ('HR_DOC', 'POLICE',   N'Police verification', 12)
) AS s (TypeCode, Code, Name, SortOrder)
ON t.TypeCode = s.TypeCode AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, CreatedBy) VALUES (s.TypeCode, s.Code, s.Name, s.SortOrder, 'system');
GO

-- Permissions and the HR role
MERGE sec.Permission AS t
USING (VALUES
    ('hr.hiring.request', 'HRMS', N'Hiring: raise manpower requisitions (HODs)'),
    ('hr.hiring.manage',  'HRMS', N'Hiring: HR desk — check requisitions, openings, candidates, interviews, offers, documents, joining'),
    ('hr.hiring.approve', 'HRMS', N'Hiring: approve requisitions and take the final (CEO) interview'),
    ('hr.hiring.interview','HRMS', N'Hiring: record the interviews given to me'),
    ('hr.hiring.view',    'HRMS', N'Hiring: see requisitions, openings and candidates')
) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);
IF NOT EXISTS (SELECT 1 FROM sec.Role WHERE Code = 'HR')
    INSERT sec.Role (Code, Name, Description, CreatedBy) VALUES ('HR', N'HR department', N'Hiring and employee records', 'system');
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.Code FROM sec.Role r CROSS JOIN (VALUES ('hr.hiring.manage'), ('hr.hiring.view'), ('hr.hiring.interview'), ('masters.employees')) p (Code)
 WHERE r.Code = 'HR' AND EXISTS (SELECT 1 FROM sec.Permission x WHERE x.PermissionCode = p.Code)
   AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.Code);
GO
PRINT 'Change 081 done: HRMS hiring.';
GO
