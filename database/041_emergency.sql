/* 041 · Emergency (casualty).
   A patient arrives (known, quickly registered, or unknown), is triaged (red / yellow / green / black), put in a bay, seen by the
   emergency doctor and leaves with a disposition: admitted, discharged, referred, LAMA, absconded, died or brought dead.
   - er.Visit         one emergency attendance: ER/26-27/000001; arrival, medico-legal case (MLC/26-27/000001), triage and vitals,
                      bay, doctor, status and disposition.
   - er.Event         its timeline.
   - er.Bay           emergency beds and trolleys, by zone.
   The doctor's note, diagnosis, medicines, orders and admission advice are the doctor workbench note of an OPD visit of type
   EMERGENCY that the emergency visit opens for its doctor (opd.Visit). Its fee and the orders are billed at OP Bill like any visit. */
SET NOCOUNT ON;
IF SCHEMA_ID('er') IS NULL EXEC('CREATE SCHEMA er');
GO

-- An OPD visit can be an emergency attendance.
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_Visit_Type' AND definition NOT LIKE '%EMERGENCY%')
BEGIN
    ALTER TABLE opd.Visit DROP CONSTRAINT CK_Visit_Type;
    ALTER TABLE opd.Visit ADD CONSTRAINT CK_Visit_Type CHECK (VisitType IN ('NEW', 'FOLLOWUP', 'FREE_FOLLOWUP', 'EMERGENCY'));
END
GO

IF OBJECT_ID('er.Bay') IS NULL
    CREATE TABLE er.Bay (
        BayId       int IDENTITY(1,1) NOT NULL CONSTRAINT PK_ErBay PRIMARY KEY,
        FacilityId  int           NOT NULL CONSTRAINT FK_ErBay_Facility REFERENCES core.Facility (FacilityId),
        Code        varchar(10)   NOT NULL,
        Name        nvarchar(60)  NOT NULL,
        Zone        varchar(6)    NOT NULL,                     -- RED, YELLOW, GREEN
        SortOrder   int           NOT NULL CONSTRAINT DF_ErBay_Sort DEFAULT (0),
        IsActive    bit           NOT NULL CONSTRAINT DF_ErBay_Active DEFAULT (1),
        CONSTRAINT UQ_ErBay_Code UNIQUE (FacilityId, Code),
        CONSTRAINT CK_ErBay_Zone CHECK (Zone IN ('RED', 'YELLOW', 'GREEN'))
    );
GO
-- A starting set of bays for each unit; change them in Emergency › Set-up.
INSERT er.Bay (FacilityId, Code, Name, Zone, SortOrder)
SELECT f.FacilityId, b.Code, b.Name, b.Zone, b.SortOrder
  FROM core.Facility f
 CROSS JOIN (VALUES ('R1', N'Resuscitation 1', 'RED', 10), ('R2', N'Resuscitation 2', 'RED', 20), ('R3', N'Resuscitation 3', 'RED', 30),
                    ('Y1', N'Acute 1', 'YELLOW', 110), ('Y2', N'Acute 2', 'YELLOW', 120), ('Y3', N'Acute 3', 'YELLOW', 130), ('Y4', N'Acute 4', 'YELLOW', 140),
                    ('Y5', N'Acute 5', 'YELLOW', 150), ('Y6', N'Acute 6', 'YELLOW', 160),
                    ('G1', N'Minor 1', 'GREEN', 210), ('G2', N'Minor 2', 'GREEN', 220), ('G3', N'Minor 3', 'GREEN', 230), ('G4', N'Minor 4', 'GREEN', 240))
        AS b (Code, Name, Zone, SortOrder)
 WHERE NOT EXISTS (SELECT 1 FROM er.Bay x WHERE x.FacilityId = f.FacilityId);
GO

IF OBJECT_ID('er.Visit') IS NULL
    CREATE TABLE er.Visit (
        ErVisitId        bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_ErVisit PRIMARY KEY,
        ErNo             varchar(20)    NOT NULL CONSTRAINT UQ_ErVisit_No UNIQUE,
        FacilityId       int            NOT NULL CONSTRAINT FK_ErVisit_Facility REFERENCES core.Facility (FacilityId),
        PatientId        bigint         NOT NULL CONSTRAINT FK_ErVisit_Patient REFERENCES pat.Patient (PatientId),
        VisitId          bigint         NULL CONSTRAINT FK_ErVisit_OpdVisit REFERENCES opd.Visit (VisitId),   -- the doctor's note and fee
        DoctorId         int            NULL CONSTRAINT FK_ErVisit_Doctor REFERENCES opd.Doctor (DoctorId),
        ArrivedAt        datetime2(3)   NOT NULL,                    -- UTC
        ArrivalMode      varchar(12)    NOT NULL,                    -- WALK_IN, AMBULANCE, REFERRED, POLICE, OTHER
        ReferredFrom     nvarchar(150)  NULL,
        BroughtBy        nvarchar(100)  NULL,
        BroughtByPhone   varchar(15)    NULL,
        BroughtByRelation nvarchar(50)  NULL,
        IsUnknown        bit            NOT NULL CONSTRAINT DF_ErVisit_Unknown DEFAULT (0),
        IdentifyingMarks nvarchar(300)  NULL,
        ChiefComplaint   nvarchar(300)  NOT NULL,
        -- medico-legal case
        IsMlc            bit            NOT NULL CONSTRAINT DF_ErVisit_Mlc DEFAULT (0),
        MlcNo            varchar(20)    NULL,
        MlcType          varchar(20)    NULL,                        -- RTA, ASSAULT, POISONING, BURNS, FALL, HANGING, DROWNING, ANIMAL_BITE, OTHER
        PoliceStation    nvarchar(100)  NULL,
        PoliceInformedAt datetime2(3)   NULL,
        PoliceOfficer    nvarchar(100)  NULL,
        MlcNotes         nvarchar(500)  NULL,
        -- triage
        TriageLevel      varchar(6)     NULL,                        -- RED, YELLOW, GREEN, BLACK
        TriagedAt        datetime2(3)   NULL,
        TriagedBy        varchar(50)    NULL,
        Pulse            smallint       NULL,
        BpSystolic       smallint       NULL,
        BpDiastolic      smallint       NULL,
        RespRate         smallint       NULL,
        SpO2             smallint       NULL,
        TempF            decimal(4,1)   NULL,
        Gcs              tinyint        NULL,
        PainScore        tinyint        NULL,
        Rbs              smallint       NULL,
        BayId            int            NULL CONSTRAINT FK_ErVisit_Bay REFERENCES er.Bay (BayId),
        Status           varchar(12)    NOT NULL CONSTRAINT DF_ErVisit_Status DEFAULT ('WAITING'),
        SeenAt           datetime2(3)   NULL,
        -- leaving
        Disposition      varchar(14)    NULL,
        DisposedAt       datetime2(3)   NULL,
        DisposedBy       varchar(50)    NULL,
        DispositionNote  nvarchar(500)  NULL,
        ReferredTo       nvarchar(150)  NULL,
        DeathAt          datetime2(3)   NULL,
        CauseOfDeath     nvarchar(300)  NULL,
        AdviceId         bigint         NULL CONSTRAINT FK_ErVisit_Advice REFERENCES emr.AdmissionAdvice (AdviceId),
        CancelReason     nvarchar(200)  NULL,
        RowVer           rowversion     NOT NULL,
        CreatedAt        datetime2(3)   NOT NULL CONSTRAINT DF_ErVisit_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy        varchar(50)    NOT NULL,
        UpdatedAt        datetime2(3)   NULL,
        UpdatedBy        varchar(50)    NULL,
        CONSTRAINT CK_ErVisit_Arrival CHECK (ArrivalMode IN ('WALK_IN', 'AMBULANCE', 'REFERRED', 'POLICE', 'OTHER')),
        CONSTRAINT CK_ErVisit_Triage CHECK (TriageLevel IS NULL OR TriageLevel IN ('RED', 'YELLOW', 'GREEN', 'BLACK')),
        CONSTRAINT CK_ErVisit_Status CHECK (Status IN ('WAITING', 'TRIAGED', 'IN_TREATMENT', 'OBSERVATION', 'DISPOSED', 'CANCELLED')),
        CONSTRAINT CK_ErVisit_Disposition CHECK (Disposition IS NULL OR Disposition IN ('ADMIT', 'DISCHARGE', 'REFER', 'LAMA', 'ABSCONDED', 'DEATH', 'BROUGHT_DEAD')),
        CONSTRAINT CK_ErVisit_Mlc CHECK (IsMlc = 0 OR MlcNo IS NOT NULL),
        CONSTRAINT CK_ErVisit_Vitals CHECK ((Pulse IS NULL OR Pulse BETWEEN 0 AND 300) AND (BpSystolic IS NULL OR BpSystolic BETWEEN 0 AND 300)
            AND (BpDiastolic IS NULL OR BpDiastolic BETWEEN 0 AND 200) AND (RespRate IS NULL OR RespRate BETWEEN 0 AND 90) AND (SpO2 IS NULL OR SpO2 BETWEEN 0 AND 100)
            AND (TempF IS NULL OR TempF BETWEEN 80 AND 115) AND (Gcs IS NULL OR Gcs BETWEEN 3 AND 15) AND (PainScore IS NULL OR PainScore BETWEEN 0 AND 10)
            AND (Rbs IS NULL OR Rbs BETWEEN 10 AND 1500))
    );
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ErVisit_Open')
    CREATE INDEX IX_ErVisit_Open ON er.Visit (FacilityId, Status) INCLUDE (TriageLevel, ArrivedAt, BayId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ErVisit_Patient')
    CREATE INDEX IX_ErVisit_Patient ON er.Visit (PatientId, ArrivedAt DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ErVisit_Mlc')
    CREATE UNIQUE INDEX UX_ErVisit_Mlc ON er.Visit (MlcNo) WHERE MlcNo IS NOT NULL;
-- One patient in one bay at a time.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ErVisit_Bay')
    CREATE UNIQUE INDEX UX_ErVisit_Bay ON er.Visit (BayId) WHERE BayId IS NOT NULL AND Status IN ('WAITING', 'TRIAGED', 'IN_TREATMENT', 'OBSERVATION');
GO

IF OBJECT_ID('er.Event') IS NULL
    CREATE TABLE er.Event (
        EventId    bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_ErEvent PRIMARY KEY,
        ErVisitId  bigint         NOT NULL CONSTRAINT FK_ErEvent_Visit REFERENCES er.Visit (ErVisitId),
        At         datetime2(3)   NOT NULL CONSTRAINT DF_ErEvent_At DEFAULT (sysutcdatetime()),
        Kind       varchar(12)    NOT NULL,       -- ARRIVED, TRIAGE, BAY, DOCTOR, NOTE, MLC, DISPOSED, CANCELLED
        Text       nvarchar(1000) NOT NULL,
        By_        varchar(50)    NOT NULL
    );
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ErEvent_Visit')
    CREATE INDEX IX_ErEvent_Visit ON er.Event (ErVisitId, At);
GO

-- Permissions and roles
MERGE sec.Permission AS t
USING (VALUES
    ('er.desk',     'ER', N'Register emergency patients and see the emergency board', 10),
    ('er.clinical', 'ER', N'Triage, bays, doctor, medico-legal details and disposition of emergency patients', 20),
    ('er.manage',   'ER', N'Set up emergency bays', 30)
) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);

MERGE sec.Role AS t
USING (VALUES
    ('ER_RECEPTION', N'Emergency reception', N'Registers emergency patients, including unknown patients, and medico-legal cases'),
    ('ER_NURSE',     N'Emergency nurse',     N'Triage, vitals, bays and the emergency board'),
    ('ER_DOCTOR',    N'Emergency doctor',    N'Sees emergency patients: note, orders, medicines, admission advice and disposition')
) AS s (Code, Name, Description)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, Name, Description, IsSystem, CreatedBy) VALUES (s.Code, s.Name, s.Description, 1, 'change-041');

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode FROM sec.Role r JOIN sec.Permission p ON
       (r.Code = 'ADMIN' AND p.ModuleCode = 'ER')
    OR (r.Code = 'ER_RECEPTION' AND p.PermissionCode IN ('er.desk', 'patient.view'))
    OR (r.Code = 'ER_NURSE' AND p.PermissionCode IN ('er.desk', 'er.clinical', 'patient.view'))
    OR (r.Code = 'ER_DOCTOR' AND p.PermissionCode IN ('er.desk', 'er.clinical', 'patient.view', 'emr.write', 'emr.view'))
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO

PRINT 'Change 041 (Emergency) applied.';
GO
