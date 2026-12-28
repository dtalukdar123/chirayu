/* =====================================================================
   Change 112: CRM part 3 — patient feedback, NPS, complaints and grievances.
     crm.FeedbackQuestion  the questions asked: OP or IP, rating 1-5, yes / no or text, the area it is about
                           (front office, doctor, nursing, billing, ...). Editable; defaults seeded.
     crm.Feedback (+Answer) one patient's feedback for an OPD visit or an admission (FB/26-27/000001): how likely they are to
                           recommend the hospital (0-10, the NPS question), answers, comments; taken at the desk, on the phone,
                           on a tablet, or by the patient through a link.
     crm.FeedbackInvite    a link sent to a patient (a random token, used once, ends after 14 days)
     crm.Grievance (+Note) a complaint (GRV/26-27/0001): from a feedback with a low score, or raised at the desk, by phone,
                           e-mail, letter, online or social media; category, department, severity with a time to resolve
                           (critical 24 h, high 48 h, medium 72 h, low 7 days), owner, escalation when late, root cause,
                           action taken, resolution, closure with the complainant's satisfaction.
     Lookup CRM_GRV_CAT (complaint categories). Permissions crm.feedback (take feedback, send links),
     crm.grievance (raise and work complaints).
   Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF OBJECT_ID('crm.FeedbackQuestion') IS NULL
BEGIN
    CREATE TABLE crm.FeedbackQuestion (
        QuestionId  int IDENTITY(1,1) NOT NULL CONSTRAINT PK_CrmFeedbackQuestion PRIMARY KEY,
        FacilityId  int            NOT NULL CONSTRAINT FK_CrmFeedbackQuestion_Facility REFERENCES core.Facility (FacilityId),
        Kind        varchar(2)     NOT NULL CONSTRAINT CK_CrmFeedbackQuestion_Kind CHECK (Kind IN ('OP', 'IP')),
        Area        varchar(12)    NOT NULL CONSTRAINT CK_CrmFeedbackQuestion_Area CHECK (Area IN ('FRONT', 'DOCTOR', 'NURSING', 'BILLING', 'LAB', 'PHARMACY', 'WAIT', 'CLEAN', 'FOOD', 'DISCHARGE', 'OTHER')),
        Text        nvarchar(200)  NOT NULL,
        AnswerType  varchar(6)     NOT NULL CONSTRAINT DF_CrmFeedbackQuestion_Type DEFAULT ('RATING') CONSTRAINT CK_CrmFeedbackQuestion_Type CHECK (AnswerType IN ('RATING', 'YESNO', 'TEXT')),
        SortOrder   smallint       NOT NULL CONSTRAINT DF_CrmFeedbackQuestion_Sort DEFAULT (0),
        IsActive    bit            NOT NULL CONSTRAINT DF_CrmFeedbackQuestion_Active DEFAULT (1),
        CreatedAt   datetime2(3)   NOT NULL CONSTRAINT DF_CrmFeedbackQuestion_At DEFAULT (sysutcdatetime()),
        CreatedBy   varchar(50)    NOT NULL
    );
END
GO
IF OBJECT_ID('crm.Feedback') IS NULL
BEGIN
    CREATE TABLE crm.Feedback (
        FeedbackId   bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_CrmFeedback PRIMARY KEY,
        FacilityId   int            NOT NULL CONSTRAINT FK_CrmFeedback_Facility REFERENCES core.Facility (FacilityId),
        FeedbackNo   varchar(20)    NOT NULL,
        Kind         varchar(2)     NOT NULL CONSTRAINT CK_CrmFeedback_Kind CHECK (Kind IN ('OP', 'IP')),
        PatientId    bigint         NOT NULL CONSTRAINT FK_CrmFeedback_Patient REFERENCES pat.Patient (PatientId),
        VisitId      bigint         NULL CONSTRAINT FK_CrmFeedback_Visit REFERENCES opd.Visit (VisitId),
        AdmissionId  bigint         NULL CONSTRAINT FK_CrmFeedback_Admission REFERENCES ipd.Admission (AdmissionId),
        DoctorId     int            NULL CONSTRAINT FK_CrmFeedback_Doctor REFERENCES opd.Doctor (DoctorId),
        DepartmentId int            NULL CONSTRAINT FK_CrmFeedback_Department REFERENCES core.Department (DepartmentId),
        Channel      varchar(6)     NOT NULL CONSTRAINT CK_CrmFeedback_Channel CHECK (Channel IN ('DESK', 'PHONE', 'TABLET', 'LINK')),
        Nps          tinyint        NOT NULL CONSTRAINT CK_CrmFeedback_Nps CHECK (Nps BETWEEN 0 AND 10),
        AvgRating    decimal(3,2)   NULL,
        Comments     nvarchar(2000) NULL,
        GivenBy      nvarchar(120)  NULL,           -- the patient, or the attendant who answered
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_CrmFeedback_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,        -- the staff member, or 'patient-link'
        CONSTRAINT UQ_CrmFeedback_No UNIQUE (FacilityId, FeedbackNo),
        CONSTRAINT CK_CrmFeedback_For CHECK ((Kind = 'OP' AND VisitId IS NOT NULL AND AdmissionId IS NULL) OR (Kind = 'IP' AND AdmissionId IS NOT NULL AND VisitId IS NULL))
    );
    CREATE UNIQUE INDEX UX_CrmFeedback_Visit ON crm.Feedback (VisitId) WHERE VisitId IS NOT NULL;
    CREATE UNIQUE INDEX UX_CrmFeedback_Admission ON crm.Feedback (AdmissionId) WHERE AdmissionId IS NOT NULL;
    CREATE INDEX IX_CrmFeedback_At ON crm.Feedback (FacilityId, CreatedAt);
    CREATE TABLE crm.FeedbackAnswer (
        FeedbackId  bigint         NOT NULL CONSTRAINT FK_CrmFeedbackAnswer_Feedback REFERENCES crm.Feedback (FeedbackId) ON DELETE CASCADE,
        QuestionId  int            NOT NULL CONSTRAINT FK_CrmFeedbackAnswer_Question REFERENCES crm.FeedbackQuestion (QuestionId),
        Rating      tinyint        NULL CONSTRAINT CK_CrmFeedbackAnswer_Rating CHECK (Rating BETWEEN 1 AND 5),
        YesNo       bit            NULL,
        Text        nvarchar(500)  NULL,
        CONSTRAINT PK_CrmFeedbackAnswer PRIMARY KEY (FeedbackId, QuestionId)
    );
END
GO
IF OBJECT_ID('crm.FeedbackInvite') IS NULL
BEGIN
    CREATE TABLE crm.FeedbackInvite (
        InviteId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_CrmFeedbackInvite PRIMARY KEY,
        FacilityId   int            NOT NULL CONSTRAINT FK_CrmFeedbackInvite_Facility REFERENCES core.Facility (FacilityId),
        Token        varchar(43)    NOT NULL CONSTRAINT UQ_CrmFeedbackInvite_Token UNIQUE,
        Kind         varchar(2)     NOT NULL,
        PatientId    bigint         NOT NULL CONSTRAINT FK_CrmFeedbackInvite_Patient REFERENCES pat.Patient (PatientId),
        VisitId      bigint         NULL CONSTRAINT FK_CrmFeedbackInvite_Visit REFERENCES opd.Visit (VisitId),
        AdmissionId  bigint         NULL CONSTRAINT FK_CrmFeedbackInvite_Admission REFERENCES ipd.Admission (AdmissionId),
        ExpiresAt    datetime2(3)   NOT NULL,
        UsedAt       datetime2(3)   NULL,
        FeedbackId   bigint         NULL CONSTRAINT FK_CrmFeedbackInvite_Feedback REFERENCES crm.Feedback (FeedbackId),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_CrmFeedbackInvite_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL
    );
END
GO
IF OBJECT_ID('crm.Grievance') IS NULL
BEGIN
    CREATE TABLE crm.Grievance (
        GrievanceId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_CrmGrievance PRIMARY KEY,
        FacilityId      int            NOT NULL CONSTRAINT FK_CrmGrievance_Facility REFERENCES core.Facility (FacilityId),
        GrievanceNo     varchar(20)    NOT NULL,
        Source          varchar(8)     NOT NULL CONSTRAINT CK_CrmGrievance_Source CHECK (Source IN ('FEEDBACK', 'WALK_IN', 'PHONE', 'EMAIL', 'LETTER', 'ONLINE', 'SOCIAL', 'OTHER')),
        FeedbackId      bigint         NULL CONSTRAINT FK_CrmGrievance_Feedback REFERENCES crm.Feedback (FeedbackId),
        PatientId       bigint         NULL CONSTRAINT FK_CrmGrievance_Patient REFERENCES pat.Patient (PatientId),
        ComplainantName nvarchar(120)  NOT NULL,
        Mobile          varchar(15)    NULL,
        Relation        nvarchar(40)   NULL,       -- self, son, wife, ...
        CategoryCode    varchar(20)    NOT NULL,   -- core.LookupValue CRM_GRV_CAT
        DepartmentId    int            NULL CONSTRAINT FK_CrmGrievance_Department REFERENCES core.Department (DepartmentId),
        Severity        varchar(8)     NOT NULL CONSTRAINT DF_CrmGrievance_Sev DEFAULT ('MEDIUM') CONSTRAINT CK_CrmGrievance_Sev CHECK (Severity IN ('LOW', 'MEDIUM', 'HIGH', 'CRITICAL')),
        Subject         nvarchar(150)  NOT NULL,
        Description     nvarchar(2000) NULL,
        OwnerUserId     int            NULL CONSTRAINT FK_CrmGrievance_Owner REFERENCES sec.AppUser (UserId),
        Status          varchar(10)    NOT NULL CONSTRAINT DF_CrmGrievance_Status DEFAULT ('OPEN')
                        CONSTRAINT CK_CrmGrievance_Status CHECK (Status IN ('OPEN', 'IN_PROGRESS', 'RESOLVED', 'CLOSED', 'REJECTED')),
        DueAt           datetime2(3)   NOT NULL,   -- UTC, from the severity
        EscalationLevel tinyint        NOT NULL CONSTRAINT DF_CrmGrievance_Esc DEFAULT (0),
        EscalatedAt     datetime2(3)   NULL,
        RootCause       nvarchar(1000) NULL,
        ActionTaken     nvarchar(1000) NULL,
        Resolution      nvarchar(1000) NULL,
        ResolvedAt      datetime2(3)   NULL,
        ResolvedBy      varchar(50)    NULL,
        Satisfied       bit            NULL,       -- what the complainant said when it was closed
        ClosedAt        datetime2(3)   NULL,
        ClosedBy        varchar(50)    NULL,
        CreatedAt       datetime2(3)   NOT NULL CONSTRAINT DF_CrmGrievance_At DEFAULT (sysutcdatetime()),
        CreatedBy       varchar(50)    NOT NULL,
        UpdatedAt       datetime2(3)   NULL,
        UpdatedBy       varchar(50)    NULL,
        CONSTRAINT UQ_CrmGrievance_No UNIQUE (FacilityId, GrievanceNo)
    );
    CREATE INDEX IX_CrmGrievance_Status ON crm.Grievance (FacilityId, Status, DueAt);
    CREATE UNIQUE INDEX UX_CrmGrievance_Feedback ON crm.Grievance (FeedbackId) WHERE FeedbackId IS NOT NULL;
    CREATE TABLE crm.GrievanceNote (
        NoteId       bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_CrmGrievanceNote PRIMARY KEY,
        GrievanceId  bigint         NOT NULL CONSTRAINT FK_CrmGrievanceNote_Grievance REFERENCES crm.Grievance (GrievanceId) ON DELETE CASCADE,
        Kind         varchar(10)    NOT NULL CONSTRAINT CK_CrmGrievanceNote_Kind CHECK (Kind IN ('NOTE', 'CALL', 'STATUS', 'ASSIGN', 'ESCALATE', 'CREATE')),
        Text         nvarchar(1000) NULL,
        At           datetime2(3)   NOT NULL CONSTRAINT DF_CrmGrievanceNote_At DEFAULT (sysutcdatetime()),
        ByUser       varchar(50)    NOT NULL
    );
    CREATE INDEX IX_CrmGrievanceNote_G ON crm.GrievanceNote (GrievanceId, At);
END
GO
IF NOT EXISTS (SELECT 1 FROM core.LookupType WHERE TypeCode = 'CRM_GRV_CAT')
    INSERT core.LookupType (TypeCode, Name, IsSystem) VALUES ('CRM_GRV_CAT', N'CRM: complaint categories', 1);
GO
INSERT core.LookupValue (TypeCode, Code, Name, SortOrder, CreatedBy)
SELECT 'CRM_GRV_CAT', v.c, v.n, v.s, 'system' FROM (VALUES
    ('TREATMENT', N'Doctor or treatment', 1), ('NURSING', N'Nursing care', 2), ('BILLING', N'Billing and charges', 3), ('WAITING', N'Waiting time', 4),
    ('BEHAVIOUR', N'Staff behaviour', 5), ('CLEAN', N'Cleanliness and hygiene', 6), ('FOOD', N'Food', 7), ('FACILITY', N'Rooms, equipment, parking', 8),
    ('REPORTS', N'Reports and records', 9), ('INSURANCE', N'Insurance and TPA', 10), ('SAFETY', N'Patient safety', 11), ('OTHER', N'Other', 99)) v (c, n, s)
WHERE NOT EXISTS (SELECT 1 FROM core.LookupValue x WHERE x.TypeCode = 'CRM_GRV_CAT' AND x.Code = v.c);
GO
/* default questions for each location */
INSERT crm.FeedbackQuestion (FacilityId, Kind, Area, Text, AnswerType, SortOrder, CreatedBy)
SELECT f.FacilityId, q.k, q.a, q.t, q.y, q.s, 'system' FROM core.Facility f CROSS JOIN (VALUES
    ('OP', 'FRONT', N'Registration and billing at the front office', 'RATING', 1),
    ('OP', 'WAIT', N'Waiting time to see the doctor', 'RATING', 2),
    ('OP', 'DOCTOR', N'The doctor listened and explained your treatment', 'RATING', 3),
    ('OP', 'LAB', N'Sample collection and tests', 'RATING', 4),
    ('OP', 'PHARMACY', N'Pharmacy', 'RATING', 5),
    ('OP', 'CLEAN', N'Cleanliness of the hospital', 'RATING', 6),
    ('IP', 'FRONT', N'Admission process', 'RATING', 1),
    ('IP', 'DOCTOR', N'Doctors'' care and explanation of the treatment', 'RATING', 2),
    ('IP', 'NURSING', N'Nursing care', 'RATING', 3),
    ('IP', 'CLEAN', N'Cleanliness of the room and toilet', 'RATING', 4),
    ('IP', 'FOOD', N'Food', 'RATING', 5),
    ('IP', 'BILLING', N'Billing and the estimate you were given', 'RATING', 6),
    ('IP', 'DISCHARGE', N'Discharge process and the advice given', 'RATING', 7),
    ('IP', 'OTHER', N'Was your privacy and dignity respected?', 'YESNO', 8)) q (k, a, t, y, s)
WHERE NOT EXISTS (SELECT 1 FROM crm.FeedbackQuestion x WHERE x.FacilityId = f.FacilityId);
GO
MERGE sec.Permission AS t
USING (VALUES ('crm.feedback',  'CRM', N'CRM: take patient feedback and send feedback links'),
              ('crm.grievance', 'CRM', N'CRM: raise and work complaints and grievances')) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN MATCHED THEN UPDATE SET Name = s.Name
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);
-- the front office takes feedback and raises complaints; CRM managers work them
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT DISTINCT rp.RoleId, v.p FROM sec.RolePermission rp
  JOIN (VALUES ('opd.book', 'crm.feedback'), ('opd.book', 'crm.grievance'), ('crm.manage', 'crm.feedback'), ('crm.manage', 'crm.grievance')) v(src, p) ON v.src = rp.PermissionCode
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = rp.RoleId AND x.PermissionCode = v.p);
GO
PRINT 'Change 112 done: CRM feedback, NPS and grievances.';
GO
