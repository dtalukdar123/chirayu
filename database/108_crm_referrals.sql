/* =====================================================================
   Change 108: CRM part 2 — referrers, referral tracking, field visits (DCR), tasks (MDL), targets, payouts.
     crm.Referrer          a referring doctor, hospital, clinic, agent or corporate (REF00001), its field executive,
                           category (A/B/C), and payout terms: % of OP / IP / pharmacy bills within N days of the referral,
                           TDS %. Payout terms are off (0%) until someone sets them.
     pat.PatientReferral   + ReferrerId (picked from the list at registration), ReferredAt (kept when the patient is edited)
     crm.Lead              + ReferrerId
     crm.FieldVisit        a field executive's visit: planned or done, to a referrer or a new place, with the outcome,
                           where it was logged (optional location) and the next visit
     crm.Task (+Assignee)  MDL: a task for oneself or one or more others, due on a day, done by each
     crm.Target            monthly targets per person: visits, leads, referred patients, revenue
     crm.Payout (+Line)    a payout statement for a referrer and a period (PO/26-27/0001): the bills it pays for
                           (each bill paid once), gross, TDS, net; DRAFT -> APPROVED -> PAID, or CANCELLED
     Permissions crm.field (log own visits, own tasks), crm.payout (approve and pay statements).
   Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF OBJECT_ID('crm.Referrer') IS NULL
BEGIN
    CREATE TABLE crm.Referrer (
        ReferrerId     int IDENTITY(1,1) NOT NULL CONSTRAINT PK_CrmReferrer PRIMARY KEY,
        FacilityId     int            NOT NULL CONSTRAINT FK_CrmReferrer_Facility REFERENCES core.Facility (FacilityId),
        Code           varchar(20)    NOT NULL,
        Kind           varchar(10)    NOT NULL CONSTRAINT CK_CrmReferrer_Kind CHECK (Kind IN ('DOCTOR', 'HOSPITAL', 'CLINIC', 'AGENT', 'CORPORATE', 'OTHER')),
        Name           nvarchar(120)  NOT NULL,
        Speciality     nvarchar(100)  NULL,
        Qualification  nvarchar(100)  NULL,
        RegNo          nvarchar(40)   NULL,            -- medical council registration
        Organisation   nvarchar(150)  NULL,            -- hospital or clinic of a doctor
        Mobile         varchar(15)    NULL,
        Phone          varchar(20)    NULL,
        Email          varchar(120)   NULL,
        Address        nvarchar(250)  NULL,
        City           nvarchar(60)   NULL,
        Area           nvarchar(60)   NULL,            -- territory / route
        Category       char(1)        NOT NULL CONSTRAINT DF_CrmReferrer_Cat DEFAULT ('B') CONSTRAINT CK_CrmReferrer_Cat CHECK (Category IN ('A', 'B', 'C')),
        OwnerUserId    int            NULL CONSTRAINT FK_CrmReferrer_Owner REFERENCES sec.AppUser (UserId),
        VisitEveryDays smallint       NULL CONSTRAINT CK_CrmReferrer_Every CHECK (VisitEveryDays BETWEEN 1 AND 365),
        OpPct          decimal(5,2)   NOT NULL CONSTRAINT DF_CrmReferrer_Op DEFAULT (0) CONSTRAINT CK_CrmReferrer_Op CHECK (OpPct BETWEEN 0 AND 50),
        IpPct          decimal(5,2)   NOT NULL CONSTRAINT DF_CrmReferrer_Ip DEFAULT (0) CONSTRAINT CK_CrmReferrer_Ip CHECK (IpPct BETWEEN 0 AND 50),
        PhPct          decimal(5,2)   NOT NULL CONSTRAINT DF_CrmReferrer_Ph DEFAULT (0) CONSTRAINT CK_CrmReferrer_Ph CHECK (PhPct BETWEEN 0 AND 50),
        PayoutDays     smallint       NOT NULL CONSTRAINT DF_CrmReferrer_Days DEFAULT (90) CONSTRAINT CK_CrmReferrer_Days CHECK (PayoutDays BETWEEN 1 AND 3650),
        TdsPct         decimal(5,2)   NOT NULL CONSTRAINT DF_CrmReferrer_Tds DEFAULT (10) CONSTRAINT CK_CrmReferrer_Tds CHECK (TdsPct BETWEEN 0 AND 40),
        Pan            varchar(10)    NULL,
        Notes          nvarchar(1000) NULL,
        IsActive       bit            NOT NULL CONSTRAINT DF_CrmReferrer_Active DEFAULT (1),
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_CrmReferrer_At DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL,
        UpdatedAt      datetime2(3)   NULL,
        UpdatedBy      varchar(50)    NULL,
        CONSTRAINT UQ_CrmReferrer_Code UNIQUE (FacilityId, Code)
    );
    CREATE INDEX IX_CrmReferrer_Owner ON crm.Referrer (OwnerUserId);
END
GO
IF COL_LENGTH('pat.PatientReferral', 'ReferrerId') IS NULL
    ALTER TABLE pat.PatientReferral ADD ReferrerId int NULL CONSTRAINT FK_PatientReferral_Referrer REFERENCES crm.Referrer (ReferrerId);
IF COL_LENGTH('pat.PatientReferral', 'ReferredAt') IS NULL
    ALTER TABLE pat.PatientReferral ADD ReferredAt datetime2(3) NOT NULL CONSTRAINT DF_PatientReferral_At DEFAULT (sysutcdatetime());
IF COL_LENGTH('crm.Lead', 'ReferrerId') IS NULL
    ALTER TABLE crm.Lead ADD ReferrerId int NULL CONSTRAINT FK_CrmLead_Referrer REFERENCES crm.Referrer (ReferrerId);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PatientReferral_Referrer')
    CREATE INDEX IX_PatientReferral_Referrer ON pat.PatientReferral (ReferrerId) INCLUDE (PatientId, ReferredAt) WHERE ReferrerId IS NOT NULL;
GO
IF OBJECT_ID('crm.FieldVisit') IS NULL
BEGIN
    CREATE TABLE crm.FieldVisit (
        VisitId      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_CrmFieldVisit PRIMARY KEY,
        FacilityId   int            NOT NULL CONSTRAINT FK_CrmFieldVisit_Facility REFERENCES core.Facility (FacilityId),
        UserId       int            NOT NULL CONSTRAINT FK_CrmFieldVisit_User REFERENCES sec.AppUser (UserId),
        VisitDate    date           NOT NULL,
        ReferrerId   int            NULL CONSTRAINT FK_CrmFieldVisit_Referrer REFERENCES crm.Referrer (ReferrerId),
        PlaceName    nvarchar(150)  NULL,            -- a place not yet on the list
        Purpose      varchar(12)    NOT NULL CONSTRAINT CK_CrmFieldVisit_Purpose CHECK (Purpose IN ('INTRO', 'FOLLOWUP', 'RELATION', 'CAMP', 'ISSUE', 'COLLECT', 'OTHER')),
        Status       varchar(8)     NOT NULL CONSTRAINT DF_CrmFieldVisit_Status DEFAULT ('PLANNED') CONSTRAINT CK_CrmFieldVisit_Status CHECK (Status IN ('PLANNED', 'DONE', 'MISSED')),
        MetWith      nvarchar(120)  NULL,
        Outcome      nvarchar(1000) NULL,
        NextVisit    date           NULL,
        DoneAt       datetime2(3)   NULL,
        Lat          decimal(9,6)   NULL,
        Lng          decimal(9,6)   NULL,
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_CrmFieldVisit_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        CONSTRAINT CK_CrmFieldVisit_Where CHECK (ReferrerId IS NOT NULL OR PlaceName IS NOT NULL)
    );
    CREATE INDEX IX_CrmFieldVisit_Day ON crm.FieldVisit (FacilityId, VisitDate, UserId);
    CREATE INDEX IX_CrmFieldVisit_Referrer ON crm.FieldVisit (ReferrerId, VisitDate DESC) WHERE ReferrerId IS NOT NULL;
END
GO
IF OBJECT_ID('crm.Task') IS NULL
BEGIN
    CREATE TABLE crm.Task (
        TaskId       bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_CrmTask PRIMARY KEY,
        FacilityId   int            NOT NULL CONSTRAINT FK_CrmTask_Facility REFERENCES core.Facility (FacilityId),
        Title        nvarchar(150)  NOT NULL,
        Detail       nvarchar(1000) NULL,
        DueDate      date           NOT NULL,
        Priority     varchar(6)     NOT NULL CONSTRAINT DF_CrmTask_Prio DEFAULT ('NORMAL') CONSTRAINT CK_CrmTask_Prio CHECK (Priority IN ('HIGH', 'NORMAL', 'LOW')),
        ReferrerId   int            NULL CONSTRAINT FK_CrmTask_Referrer REFERENCES crm.Referrer (ReferrerId),
        LeadId       bigint         NULL CONSTRAINT FK_CrmTask_Lead REFERENCES crm.Lead (LeadId),
        Status       varchar(10)    NOT NULL CONSTRAINT DF_CrmTask_Status DEFAULT ('OPEN') CONSTRAINT CK_CrmTask_Status CHECK (Status IN ('OPEN', 'DONE', 'CANCELLED')),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_CrmTask_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        ClosedAt     datetime2(3)   NULL,
        ClosedBy     varchar(50)    NULL
    );
    CREATE INDEX IX_CrmTask_Due ON crm.Task (FacilityId, Status, DueDate);
    CREATE TABLE crm.TaskAssignee (
        TaskId       bigint         NOT NULL CONSTRAINT FK_CrmTaskAssignee_Task REFERENCES crm.Task (TaskId) ON DELETE CASCADE,
        UserId       int            NOT NULL CONSTRAINT FK_CrmTaskAssignee_User REFERENCES sec.AppUser (UserId),
        DoneAt       datetime2(3)   NULL,
        Note         nvarchar(300)  NULL,
        CONSTRAINT PK_CrmTaskAssignee PRIMARY KEY (TaskId, UserId)
    );
    CREATE INDEX IX_CrmTaskAssignee_User ON crm.TaskAssignee (UserId, DoneAt);
END
GO
IF OBJECT_ID('crm.Target') IS NULL
BEGIN
    CREATE TABLE crm.Target (
        TargetId     int IDENTITY(1,1) NOT NULL CONSTRAINT PK_CrmTarget PRIMARY KEY,
        FacilityId   int            NOT NULL CONSTRAINT FK_CrmTarget_Facility REFERENCES core.Facility (FacilityId),
        UserId       int            NOT NULL CONSTRAINT FK_CrmTarget_User REFERENCES sec.AppUser (UserId),
        Month        date           NOT NULL,         -- first day of the month
        Visits       int            NULL CONSTRAINT CK_CrmTarget_Visits CHECK (Visits >= 0),
        Leads        int            NULL CONSTRAINT CK_CrmTarget_Leads CHECK (Leads >= 0),
        Referrals    int            NULL CONSTRAINT CK_CrmTarget_Refs CHECK (Referrals >= 0),
        Revenue      decimal(14,2)  NULL CONSTRAINT CK_CrmTarget_Rev CHECK (Revenue >= 0),
        UpdatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_CrmTarget_At DEFAULT (sysutcdatetime()),
        UpdatedBy    varchar(50)    NOT NULL,
        CONSTRAINT UQ_CrmTarget UNIQUE (FacilityId, UserId, Month),
        CONSTRAINT CK_CrmTarget_Month CHECK (DAY(Month) = 1)
    );
END
GO
IF OBJECT_ID('crm.Payout') IS NULL
BEGIN
    CREATE TABLE crm.Payout (
        PayoutId     int IDENTITY(1,1) NOT NULL CONSTRAINT PK_CrmPayout PRIMARY KEY,
        FacilityId   int            NOT NULL CONSTRAINT FK_CrmPayout_Facility REFERENCES core.Facility (FacilityId),
        PayoutNo     varchar(20)    NOT NULL,
        ReferrerId   int            NOT NULL CONSTRAINT FK_CrmPayout_Referrer REFERENCES crm.Referrer (ReferrerId),
        FromDate     date           NOT NULL,
        ToDate       date           NOT NULL,
        Gross        decimal(12,2)  NOT NULL,
        TdsPct       decimal(5,2)   NOT NULL,
        Tds          decimal(12,2)  NOT NULL,
        Net          decimal(12,2)  NOT NULL,
        Status       varchar(10)    NOT NULL CONSTRAINT DF_CrmPayout_Status DEFAULT ('DRAFT') CONSTRAINT CK_CrmPayout_Status CHECK (Status IN ('DRAFT', 'APPROVED', 'PAID', 'CANCELLED')),
        ApprovedAt   datetime2(3)   NULL,
        ApprovedBy   varchar(50)    NULL,
        PaidAt       datetime2(3)   NULL,
        PaidBy       varchar(50)    NULL,
        PayMode      varchar(10)    NULL CONSTRAINT CK_CrmPayout_Mode CHECK (PayMode IN ('NEFT', 'CHEQUE', 'CASH', 'UPI')),
        PayRef       nvarchar(60)   NULL,
        CancelReason nvarchar(200)  NULL,
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_CrmPayout_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        CONSTRAINT UQ_CrmPayout_No UNIQUE (FacilityId, PayoutNo),
        CONSTRAINT CK_CrmPayout_Dates CHECK (ToDate >= FromDate)
    );
    CREATE TABLE crm.PayoutLine (
        PayoutLineId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_CrmPayoutLine PRIMARY KEY,
        PayoutId     int            NOT NULL CONSTRAINT FK_CrmPayoutLine_Payout REFERENCES crm.Payout (PayoutId) ON DELETE CASCADE,
        BillId       bigint         NOT NULL CONSTRAINT FK_CrmPayoutLine_Bill REFERENCES bill.Bill (BillId),
        BillKind     varchar(2)     NOT NULL,
        BillAmount   decimal(12,2)  NOT NULL,
        Pct          decimal(5,2)   NOT NULL,
        Amount       decimal(12,2)  NOT NULL,
        IsLive       bit            NOT NULL CONSTRAINT DF_CrmPayoutLine_Live DEFAULT (1)   -- 0 once the payout is cancelled
    );
    -- a bill is paid for once, on a statement that is not cancelled
    CREATE UNIQUE INDEX UX_CrmPayoutLine_Bill ON crm.PayoutLine (BillId) WHERE IsLive = 1;
END
GO
MERGE sec.Permission AS t
USING (VALUES ('crm.field',  'CRM', N'CRM: field visits (DCR) and tasks of one''s own'),
              ('crm.payout', 'CRM', N'CRM: approve and pay referral payout statements')) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN MATCHED THEN UPDATE SET Name = s.Name
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT DISTINCT rp.RoleId, 'crm.field' FROM sec.RolePermission rp
 WHERE rp.PermissionCode = 'crm.manage' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = rp.RoleId AND x.PermissionCode = 'crm.field');
GO
IF NOT EXISTS (SELECT 1 FROM sec.Role WHERE Code = 'FIELD_EXEC')
    INSERT sec.Role (Code, Name, Description, CreatedBy) VALUES ('FIELD_EXEC', N'Business executive (field)', N'Visits referring doctors and hospitals, logs the day''s visits, works leads and tasks', 'system');
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.p FROM sec.Role r CROSS JOIN (VALUES ('crm.view'), ('crm.leads'), ('crm.field')) p(p)
 WHERE r.Code = 'FIELD_EXEC' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.p);
GO
PRINT 'Change 108 done: CRM referrers, field visits, tasks, targets, payouts.';
GO
