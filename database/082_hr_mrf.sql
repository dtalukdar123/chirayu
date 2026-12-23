/* =====================================================================
   082: HRMS — the Manpower Requisition Form (MRF) as JMCHRC uses it, with an approval matrix.
   The form: Replacement / New / Additional; position, department, location, vacancies, dates, age group, experience,
   qualifications, position level (Assistant Manager and above, or below), medical post; the employee on exit (replacement);
   reporting structure, job description and justification (new / additional); budgeted CTC.
   It can be saved (and printed for signatures), or sent for online approval along the route of the first matching rule:
   rules match on request type, medical post, position level, department, staff category and CTC band; their steps run in
   order ("HOD, HEADHR+ROMCOM, CEO": + = all of them in that step). Each approver approves, rejects or returns it for correction.
   Statuses: SAVED → PENDING → APPROVED (→ FILLED) | REJECTED | RETURNED (edit and resubmit: a new round) | WITHDRAWN.
   ===================================================================== */

-- ---------------------------------------------------------------- the form's fields on hr.Requisition
IF COL_LENGTH('hr.Requisition', 'PositionLevel') IS NULL
BEGIN
    ALTER TABLE hr.Requisition ADD
        PositionTitle   nvarchar(150)  NULL,
        Location        nvarchar(120)  NULL,
        RequisitionDate date           NULL,
        AgeGroup        nvarchar(40)   NULL,
        ExperienceType  nvarchar(200)  NULL,
        PositionLevel   varchar(6)     NULL CONSTRAINT CK_HrRequisition_Level CHECK (PositionLevel IN ('SENIOR', 'JUNIOR')),
        IsMedical       bit            NULL,
        ExitEmployeeId  int            NULL CONSTRAINT FK_HrRequisition_ExitEmp REFERENCES hr.Employee (EmployeeId),
        ExitDesignation nvarchar(150)  NULL,
        ExitEmpCode     varchar(30)    NULL,
        ExitReason      nvarchar(500)  NULL,
        ExitLastDay     date           NULL,
        ExitCtc         nvarchar(60)   NULL,
        OrgStructure    nvarchar(4000) NULL,
        JobDescription  nvarchar(max)  NULL,
        RaisedByName    nvarchar(120)  NULL,
        CurrentStep     int            NULL,
        Cycle           int            NOT NULL CONSTRAINT DF_HrRequisition_Cycle DEFAULT (1),
        RuleId          int            NULL,
        RuleName        nvarchar(150)  NULL,
        DecidedAt       datetime2(3)   NULL;
END
GO
ALTER TABLE hr.Requisition ALTER COLUMN Justification nvarchar(4000) NULL;
ALTER TABLE hr.Requisition ALTER COLUMN Qualification nvarchar(500) NULL;
GO
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_HrRequisition_Reason' AND definition LIKE '%EXPANSION%')
BEGIN
    ALTER TABLE hr.Requisition DROP CONSTRAINT CK_HrRequisition_Reason;
    EXEC('UPDATE hr.Requisition SET Reason = ''ADDITIONAL'' WHERE Reason IN (''EXPANSION'', ''TEMPORARY'')');
    ALTER TABLE hr.Requisition ADD CONSTRAINT CK_HrRequisition_Reason CHECK (Reason IN ('REPLACEMENT', 'NEW', 'ADDITIONAL'));
END
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_HrRequisition_Status' AND definition LIKE '%HR_OK%')
BEGIN
    ALTER TABLE hr.Requisition DROP CONSTRAINT CK_HrRequisition_Status;
    -- requisitions of the earlier two-step flow that were not decided go back to "saved"; they can be sent along the new route
    EXEC('UPDATE hr.Requisition SET Status = ''SAVED'' WHERE Status IN (''SUBMITTED'', ''HR_OK'');
          UPDATE hr.Requisition SET Status = ''WITHDRAWN'' WHERE Status = ''CANCELLED'';
          UPDATE hr.Requisition SET RequisitionDate = CAST(DATEADD(minute, 330, RaisedAt) AS date) WHERE RequisitionDate IS NULL;
          UPDATE hr.Requisition SET DecidedAt = ApprovedAt WHERE Status IN (''APPROVED'', ''FILLED'', ''REJECTED'') AND DecidedAt IS NULL;');
    ALTER TABLE hr.Requisition ADD CONSTRAINT CK_HrRequisition_Status CHECK (Status IN ('SAVED', 'PENDING', 'APPROVED', 'REJECTED', 'RETURNED', 'WITHDRAWN', 'FILLED'));
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_HrRequisition_RaisedBy')
    CREATE INDEX IX_HrRequisition_RaisedBy ON hr.Requisition (RaisedBy, Status);
GO

-- ---------------------------------------------------------------- the approval matrix
IF OBJECT_ID('hr.MrfAuthority') IS NULL
BEGIN
    CREATE TABLE hr.MrfAuthority (
        Code      varchar(20)   NOT NULL CONSTRAINT PK_HrMrfAuthority PRIMARY KEY,
        Name      nvarchar(120) NOT NULL,
        SortOrder int           NOT NULL CONSTRAINT DF_HrMrfAuthority_Sort DEFAULT (100),
        IsActive  bit           NOT NULL CONSTRAINT DF_HrMrfAuthority_Active DEFAULT (1)
    );
    INSERT hr.MrfAuthority (Code, Name, SortOrder) VALUES
        ('HOD', N'HOD (as per the department)', 10),
        ('MEDADMIN', N'Sr. Advisor – Med. Admin / Medical Superintendent', 20),
        ('HEADHR', N'HEAD-HR', 30),
        ('CEO', N'CEO', 40),
        ('ROMCOM', N'Member ROMCOM', 50);
END
GO
IF OBJECT_ID('hr.MrfApprover') IS NULL
BEGIN
    -- who may act for an authority: one row per person, for one department or (DepartmentId NULL) every department
    CREATE TABLE hr.MrfApprover (
        ApproverId    int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrMrfApprover PRIMARY KEY,
        FacilityId    int          NOT NULL CONSTRAINT FK_HrMrfApprover_Facility REFERENCES core.Facility (FacilityId),
        AuthorityCode varchar(20)  NOT NULL CONSTRAINT FK_HrMrfApprover_Auth REFERENCES hr.MrfAuthority (Code),
        Username      varchar(50)  NOT NULL,
        DepartmentId  int          NULL CONSTRAINT FK_HrMrfApprover_Dept REFERENCES core.Department (DepartmentId),
        IsActive      bit          NOT NULL CONSTRAINT DF_HrMrfApprover_Active DEFAULT (1),
        CreatedBy     varchar(50)  NOT NULL,
        CreatedAt     datetime2(3) NOT NULL CONSTRAINT DF_HrMrfApprover_At DEFAULT (sysutcdatetime())
    );
    CREATE INDEX IX_HrMrfApprover_User ON hr.MrfApprover (Username, AuthorityCode);
    CREATE UNIQUE INDEX UQ_HrMrfApprover ON hr.MrfApprover (FacilityId, AuthorityCode, Username, DepartmentId);
END
GO
IF OBJECT_ID('hr.MrfRule') IS NULL
BEGIN
    -- the first active rule (by SortOrder) whose conditions all fit gives the route; a blank condition fits everything
    CREATE TABLE hr.MrfRule (
        RuleId            int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrMrfRule PRIMARY KEY,
        FacilityId        int            NOT NULL CONSTRAINT FK_HrMrfRule_Facility REFERENCES core.Facility (FacilityId),
        Name              nvarchar(150)  NOT NULL,
        RequestType       varchar(12)    NOT NULL CONSTRAINT DF_HrMrfRule_Type DEFAULT ('ANY')
                          CONSTRAINT CK_HrMrfRule_Type CHECK (RequestType IN ('ANY', 'REPLACEMENT', 'NEW_ADD', 'NEW', 'ADDITIONAL')),
        Medical           varchar(3)     NOT NULL CONSTRAINT DF_HrMrfRule_Med DEFAULT ('ANY') CONSTRAINT CK_HrMrfRule_Med CHECK (Medical IN ('ANY', 'YES', 'NO')),
        PositionLevel     varchar(6)     NOT NULL CONSTRAINT DF_HrMrfRule_Level DEFAULT ('ANY') CONSTRAINT CK_HrMrfRule_Level CHECK (PositionLevel IN ('ANY', 'SENIOR', 'JUNIOR')),
        DepartmentId      int            NULL CONSTRAINT FK_HrMrfRule_Dept REFERENCES core.Department (DepartmentId),
        StaffCategoryCode varchar(20)    NULL,
        CtcFrom           decimal(12,2)  NULL,
        CtcTo             decimal(12,2)  NULL,
        Steps             nvarchar(300)  NOT NULL,
        SortOrder         int            NOT NULL CONSTRAINT DF_HrMrfRule_Sort DEFAULT (100),
        IsActive          bit            NOT NULL CONSTRAINT DF_HrMrfRule_Active DEFAULT (1),
        UpdatedBy         varchar(50)    NOT NULL,
        UpdatedAt         datetime2(3)   NOT NULL CONSTRAINT DF_HrMrfRule_At DEFAULT (sysutcdatetime()),
        CONSTRAINT CK_HrMrfRule_Ctc CHECK (CtcFrom IS NULL OR CtcTo IS NULL OR CtcTo >= CtcFrom)
    );
END
GO
-- the five rules printed on the paper form, for every unit that has none yet
INSERT hr.MrfRule (FacilityId, Name, RequestType, Medical, PositionLevel, Steps, SortOrder, UpdatedBy)
SELECT f.FacilityId, s.Name, s.RequestType, s.Medical, s.PositionLevel, s.Steps, s.SortOrder, 'system'
  FROM core.Facility f
 CROSS JOIN (VALUES
    (N'Replacement – medical position', 'REPLACEMENT', 'YES', 'ANY', N'HOD, MEDADMIN, HEADHR, CEO', 10),
    (N'Replacement', 'REPLACEMENT', 'ANY', 'ANY', N'HOD, HEADHR, CEO', 20),
    (N'New / additional – Assistant Manager & above, medical', 'NEW_ADD', 'YES', 'SENIOR', N'HOD, MEDADMIN, HEADHR, CEO, ROMCOM', 30),
    (N'New / additional – Assistant Manager & above', 'NEW_ADD', 'ANY', 'SENIOR', N'HOD, HEADHR, CEO, ROMCOM', 40),
    (N'New / additional – below Assistant Manager', 'NEW_ADD', 'ANY', 'ANY', N'HOD, HEADHR, CEO', 50)
 ) AS s (Name, RequestType, Medical, PositionLevel, Steps, SortOrder)
 WHERE NOT EXISTS (SELECT 1 FROM hr.MrfRule r WHERE r.FacilityId = f.FacilityId);
GO
IF OBJECT_ID('hr.MrfApproval') IS NULL
BEGIN
    -- one row per authority per step per round: the audit trail of who acted, when and why
    CREATE TABLE hr.MrfApproval (
        ApprovalId    int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrMrfApproval PRIMARY KEY,
        RequisitionId int            NOT NULL CONSTRAINT FK_HrMrfApproval_Req REFERENCES hr.Requisition (RequisitionId),
        Cycle         int            NOT NULL,
        Step          int            NOT NULL,
        AuthorityCode varchar(20)    NOT NULL,
        Status        varchar(10)    NOT NULL CONSTRAINT CK_HrMrfApproval_Status CHECK (Status IN ('WAITING', 'PENDING', 'APPROVED', 'REJECTED', 'RETURNED', 'CANCELLED')),
        ActedBy       varchar(50)    NULL,
        ActedByName   nvarchar(120)  NULL,
        ActedAt       datetime2(3)   NULL,
        Remarks       nvarchar(1000) NULL,
        CreatedAt     datetime2(3)   NOT NULL CONSTRAINT DF_HrMrfApproval_At DEFAULT (sysutcdatetime())
    );
    CREATE INDEX IX_HrMrfApproval_Req ON hr.MrfApproval (RequisitionId, Cycle, Step);
    CREATE INDEX IX_HrMrfApproval_Open ON hr.MrfApproval (Status, AuthorityCode) INCLUDE (RequisitionId, Cycle);
END
GO

-- ---------------------------------------------------------------- permissions
MERGE sec.Permission AS t
USING (VALUES
    ('hr.hiring.request', 'HRMS', N'Hiring: raise manpower requisitions (MRF)'),
    ('hr.hiring.approve', 'HRMS', N'Hiring: MRF approvals (for those named in the approval matrix) and the CEO interview round'),
    ('hr.hiring.setup',   'HRMS', N'Hiring: the MRF approval matrix — authorities, approvers and rules')
) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN MATCHED THEN UPDATE SET Name = s.Name
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.Code FROM sec.Role r CROSS JOIN (VALUES ('hr.hiring.setup'), ('hr.hiring.request')) p (Code)
 WHERE r.Code = 'HR' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.Code);
GO
PRINT 'Change 082 done: MRF form and approval matrix.';
GO
