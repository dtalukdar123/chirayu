/* =====================================================================
   Change 107: CRM part 1 — leads, enquiries, campaigns and follow-up reminders.
     crm.Campaign      a campaign, health camp, package or advert that brings in leads (CMP/26-27/0001)
     crm.Lead          an enquiry from a caller, walk-in, website, camp or referral (LD/26-27/000001):
                       NEW -> CONTACTED -> INTERESTED -> BOOKED -> CONVERTED, or LOST with a reason.
                       Linked to the patient (UHID) once known and to the OPD appointment booked for them.
     crm.LeadActivity  every call, visit, message, note, stage change and booking on a lead
     crm.FollowUp      a follow-up due on a day: for a lead (LEAD), or a patient reminder (REVISIT, CHECKUP,
                       VACCINATION, OTHER). Reminders are also made from the follow-up date the doctor gives
                       in an OPD consultation (Source OPD) and in a final discharge summary (Source DISCHARGE).
     Lookups CRM_SOURCE (where leads come from) and CRM_LOST (why a lead is lost): editable lists.
     Permissions crm.view, crm.leads, crm.manage.
   Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF SCHEMA_ID('crm') IS NULL EXEC('CREATE SCHEMA crm');
GO
IF OBJECT_ID('crm.Campaign') IS NULL
BEGIN
    CREATE TABLE crm.Campaign (
        CampaignId   int IDENTITY(1,1) NOT NULL CONSTRAINT PK_CrmCampaign PRIMARY KEY,
        FacilityId   int            NOT NULL CONSTRAINT FK_CrmCampaign_Facility REFERENCES core.Facility (FacilityId),
        CampaignNo   varchar(20)    NOT NULL,
        Name         nvarchar(120)  NOT NULL,
        Kind         varchar(10)    NOT NULL CONSTRAINT CK_CrmCampaign_Kind CHECK (Kind IN ('CAMP', 'PACKAGE', 'DIGITAL', 'PRINT', 'EVENT', 'OTHER')),
        StartDate    date           NOT NULL,
        EndDate      date           NULL,
        Budget       decimal(12,2)  NULL CONSTRAINT CK_CrmCampaign_Budget CHECK (Budget >= 0),
        TargetLeads  int            NULL CONSTRAINT CK_CrmCampaign_Target CHECK (TargetLeads > 0),
        Place        nvarchar(150)  NULL,
        Description  nvarchar(1000) NULL,
        IsActive     bit            NOT NULL CONSTRAINT DF_CrmCampaign_Active DEFAULT (1),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_CrmCampaign_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        UpdatedAt    datetime2(3)   NULL,
        UpdatedBy    varchar(50)    NULL,
        CONSTRAINT UQ_CrmCampaign_No UNIQUE (FacilityId, CampaignNo),
        CONSTRAINT CK_CrmCampaign_Dates CHECK (EndDate IS NULL OR EndDate >= StartDate)
    );
END
GO
IF OBJECT_ID('crm.Lead') IS NULL
BEGIN
    CREATE TABLE crm.Lead (
        LeadId         bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_CrmLead PRIMARY KEY,
        FacilityId     int            NOT NULL CONSTRAINT FK_CrmLead_Facility REFERENCES core.Facility (FacilityId),
        LeadNo         varchar(20)    NOT NULL,
        Name           nvarchar(120)  NOT NULL,
        Mobile         varchar(15)    NOT NULL,
        Email          varchar(120)   NULL,
        GenderCode     varchar(20)    NULL,
        AgeYears       tinyint        NULL CONSTRAINT CK_CrmLead_Age CHECK (AgeYears <= 120),
        City           nvarchar(60)   NULL,
        SourceCode     varchar(20)    NOT NULL,          -- core.LookupValue CRM_SOURCE
        CampaignId     int            NULL CONSTRAINT FK_CrmLead_Campaign REFERENCES crm.Campaign (CampaignId),
        DepartmentId   int            NULL CONSTRAINT FK_CrmLead_Department REFERENCES core.Department (DepartmentId),
        Interest       nvarchar(200)  NULL,              -- what they asked about
        Priority       varchar(4)     NOT NULL CONSTRAINT DF_CrmLead_Priority DEFAULT ('WARM') CONSTRAINT CK_CrmLead_Priority CHECK (Priority IN ('HOT', 'WARM', 'COLD')),
        Stage          varchar(10)    NOT NULL CONSTRAINT DF_CrmLead_Stage DEFAULT ('NEW')
                       CONSTRAINT CK_CrmLead_Stage CHECK (Stage IN ('NEW', 'CONTACTED', 'INTERESTED', 'BOOKED', 'CONVERTED', 'LOST')),
        LostCode       varchar(20)    NULL,              -- core.LookupValue CRM_LOST
        LostNote       nvarchar(200)  NULL,
        OwnerUserId    int            NULL CONSTRAINT FK_CrmLead_Owner REFERENCES sec.AppUser (UserId),
        PatientId      bigint         NULL CONSTRAINT FK_CrmLead_Patient REFERENCES pat.Patient (PatientId),
        AppointmentId  bigint         NULL CONSTRAINT FK_CrmLead_Appointment REFERENCES opd.Appointment (AppointmentId),
        NextFollowUp   date           NULL,              -- the earliest open follow-up (kept by the API)
        Notes          nvarchar(1000) NULL,
        ConvertedAt    datetime2(3)   NULL,
        ClosedAt       datetime2(3)   NULL,              -- CONVERTED or LOST
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_CrmLead_At DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL,
        UpdatedAt      datetime2(3)   NULL,
        UpdatedBy      varchar(50)    NULL,
        CONSTRAINT UQ_CrmLead_No UNIQUE (FacilityId, LeadNo),
        CONSTRAINT CK_CrmLead_Lost CHECK (Stage <> 'LOST' OR LostCode IS NOT NULL)
    );
    CREATE INDEX IX_CrmLead_Stage ON crm.Lead (FacilityId, Stage, NextFollowUp);
    CREATE INDEX IX_CrmLead_Mobile ON crm.Lead (Mobile);
    CREATE INDEX IX_CrmLead_Campaign ON crm.Lead (CampaignId) WHERE CampaignId IS NOT NULL;
END
GO
IF OBJECT_ID('crm.LeadActivity') IS NULL
BEGIN
    CREATE TABLE crm.LeadActivity (
        ActivityId  bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_CrmLeadActivity PRIMARY KEY,
        LeadId      bigint         NOT NULL CONSTRAINT FK_CrmLeadActivity_Lead REFERENCES crm.Lead (LeadId),
        Kind        varchar(10)    NOT NULL CONSTRAINT CK_CrmLeadActivity_Kind CHECK (Kind IN ('CALL', 'VISIT', 'WHATSAPP', 'SMS', 'EMAIL', 'NOTE', 'STAGE', 'ASSIGN', 'BOOK', 'CREATE')),
        Outcome     nvarchar(500)  NULL,
        StageFrom   varchar(10)    NULL,
        StageTo     varchar(10)    NULL,
        At          datetime2(3)   NOT NULL CONSTRAINT DF_CrmLeadActivity_At DEFAULT (sysutcdatetime()),
        ByUser      varchar(50)    NOT NULL
    );
    CREATE INDEX IX_CrmLeadActivity_Lead ON crm.LeadActivity (LeadId, At DESC);
END
GO
IF OBJECT_ID('crm.FollowUp') IS NULL
BEGIN
    CREATE TABLE crm.FollowUp (
        FollowUpId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_CrmFollowUp PRIMARY KEY,
        FacilityId     int            NOT NULL CONSTRAINT FK_CrmFollowUp_Facility REFERENCES core.Facility (FacilityId),
        LeadId         bigint         NULL CONSTRAINT FK_CrmFollowUp_Lead REFERENCES crm.Lead (LeadId),
        PatientId      bigint         NULL CONSTRAINT FK_CrmFollowUp_Patient REFERENCES pat.Patient (PatientId),
        Kind           varchar(12)    NOT NULL CONSTRAINT CK_CrmFollowUp_Kind CHECK (Kind IN ('LEAD', 'REVISIT', 'CHECKUP', 'VACCINATION', 'OTHER')),
        DueDate        date           NOT NULL,
        AssignedUserId int            NULL CONSTRAINT FK_CrmFollowUp_User REFERENCES sec.AppUser (UserId),
        DoctorId       int            NULL CONSTRAINT FK_CrmFollowUp_Doctor REFERENCES opd.Doctor (DoctorId),
        Note           nvarchar(300)  NULL,
        Source         varchar(10)    NOT NULL CONSTRAINT DF_CrmFollowUp_Source DEFAULT ('MANUAL') CONSTRAINT CK_CrmFollowUp_Source CHECK (Source IN ('MANUAL', 'OPD', 'DISCHARGE')),
        SourceRef      bigint         NULL,              -- emr.Encounter / emr.DischargeSummary
        FromDate       date           NULL,              -- OPD / DISCHARGE: the visit or discharge day it came from
        TargetDate     date           NULL,              -- OPD / DISCHARGE: the follow-up day the doctor gave
        Status         varchar(10)    NOT NULL CONSTRAINT DF_CrmFollowUp_Status DEFAULT ('OPEN') CONSTRAINT CK_CrmFollowUp_Status CHECK (Status IN ('OPEN', 'DONE', 'CANCELLED')),
        Outcome        nvarchar(300)  NULL,
        DoneAt         datetime2(3)   NULL,
        DoneBy         varchar(50)    NULL,
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_CrmFollowUp_At DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL,
        CONSTRAINT CK_CrmFollowUp_Who CHECK (LeadId IS NOT NULL OR PatientId IS NOT NULL),
        CONSTRAINT CK_CrmFollowUp_LeadKind CHECK ((Kind = 'LEAD' AND LeadId IS NOT NULL) OR (Kind <> 'LEAD' AND LeadId IS NULL))
    );
    CREATE INDEX IX_CrmFollowUp_Due ON crm.FollowUp (FacilityId, Status, DueDate);
    CREATE INDEX IX_CrmFollowUp_Lead ON crm.FollowUp (LeadId) WHERE LeadId IS NOT NULL;
    CREATE UNIQUE INDEX UX_CrmFollowUp_Source ON crm.FollowUp (Source, SourceRef) WHERE SourceRef IS NOT NULL;
END
GO
/* ---------------- lists */
IF NOT EXISTS (SELECT 1 FROM core.LookupType WHERE TypeCode = 'CRM_SOURCE')
    INSERT core.LookupType (TypeCode, Name, IsSystem) VALUES ('CRM_SOURCE', N'CRM: where leads come from', 1);
IF NOT EXISTS (SELECT 1 FROM core.LookupType WHERE TypeCode = 'CRM_LOST')
    INSERT core.LookupType (TypeCode, Name, IsSystem) VALUES ('CRM_LOST', N'CRM: why a lead is lost', 1);
GO
INSERT core.LookupValue (TypeCode, Code, Name, SortOrder, CreatedBy)
SELECT v.t, v.c, v.n, v.s, 'system' FROM (VALUES
    ('CRM_SOURCE', 'CALL', N'Phone call', 1), ('CRM_SOURCE', 'WALK_IN', N'Walk-in enquiry', 2), ('CRM_SOURCE', 'WEBSITE', N'Website form', 3),
    ('CRM_SOURCE', 'WHATSAPP', N'WhatsApp', 4), ('CRM_SOURCE', 'SOCIAL', N'Social media', 5), ('CRM_SOURCE', 'CAMP', N'Health camp', 6),
    ('CRM_SOURCE', 'REFERRAL', N'Referred by a doctor or patient', 7), ('CRM_SOURCE', 'CORPORATE', N'Corporate tie-up', 8), ('CRM_SOURCE', 'OTHER', N'Other', 99),
    ('CRM_LOST', 'PRICE', N'Price too high', 1), ('CRM_LOST', 'DISTANCE', N'Too far away', 2), ('CRM_LOST', 'OTHER_HOSP', N'Chose another hospital', 3),
    ('CRM_LOST', 'NO_REPLY', N'Could not be reached', 4), ('CRM_LOST', 'NOT_NEEDED', N'Not needed now', 5), ('CRM_LOST', 'WRONG', N'Wrong number or not genuine', 6),
    ('CRM_LOST', 'OTHER', N'Other', 99)) v (t, c, n, s)
WHERE NOT EXISTS (SELECT 1 FROM core.LookupValue x WHERE x.TypeCode = v.t AND x.Code = v.c);
GO
/* ---------------- permissions: CRM staff are given leads; whoever books OPD appointments can work leads too */
MERGE sec.Permission AS t
USING (VALUES ('crm.view',   'CRM', N'CRM: see leads, campaigns and follow-ups'),
              ('crm.leads',  'CRM', N'CRM: add and work leads, follow-ups and patient reminders'),
              ('crm.manage', 'CRM', N'CRM: campaigns, give leads to others, the CRM lists')) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN MATCHED THEN UPDATE SET Name = s.Name
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT DISTINCT rp.RoleId, v.p FROM sec.RolePermission rp
  JOIN (VALUES ('opd.book', 'crm.view'), ('opd.book', 'crm.leads')) v(src, p) ON v.src = rp.PermissionCode
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = rp.RoleId AND x.PermissionCode = v.p);
GO
PRINT 'Change 107 done: CRM leads, campaigns and follow-ups.';
GO
