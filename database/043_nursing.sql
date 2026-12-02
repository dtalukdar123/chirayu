/* =====================================================================
   Change 043: Nursing. Ward charting, doctors' in-patient orders and the medicine chart (MAR).
   Run once against the HMIS database after 042. Safe to run again.
   - nur.MedOrder / nur.MedOrderTime: medicines a doctor orders for an admitted patient, with the clock
     times of each dose (08:00, 20:00 ...). STAT is one dose now; SOS (PRN) has no times, given when needed.
   - nur.MedAdmin: the medicine chart. One row per dose given, held, refused, missed or not available.
   - nur.Order: investigations and procedures a doctor orders for an admitted patient. They are charged
     on the in-patient bill when it comes; the nurse marks them done (sample sent, procedure done).
   - nur.Vitals (with the NEWS2 early warning score), nur.IntakeOutput, nur.Assessment (Morse fall
     scale, Braden pressure-sore scale) and nur.Note (nursing notes, shift handover in SBAR, doctor's
     progress notes).
   - Nothing is deleted: a wrong entry is struck off with a reason, and stays on the chart struck through.
   - Permissions nur.chart (chart for patients of one's nursing stations) and nur.view (read the chart).
     Doctors order with emr.write. Role NURSE.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
IF SCHEMA_ID('nur') IS NULL EXEC('CREATE SCHEMA nur');
GO

/* ---------------- doctors' medicine orders */
IF OBJECT_ID('nur.MedOrder') IS NULL
BEGIN
    CREATE TABLE nur.MedOrder (
        MedOrderId      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_NurMedOrder PRIMARY KEY,
        FacilityId      int            NOT NULL CONSTRAINT FK_NurMedOrder_Facility REFERENCES core.Facility (FacilityId),
        AdmissionId     bigint         NOT NULL CONSTRAINT FK_NurMedOrder_Admission REFERENCES ipd.Admission (AdmissionId),
        PatientId       bigint         NOT NULL CONSTRAINT FK_NurMedOrder_Patient REFERENCES pat.Patient (PatientId),
        DrugId          int            NULL CONSTRAINT FK_NurMedOrder_Drug REFERENCES emr.Drug (DrugId),
        DrugName        nvarchar(150)  NOT NULL,
        Generic         nvarchar(250)  NULL,
        Dose            nvarchar(40)   NOT NULL,
        RouteCode       varchar(20)    NOT NULL,                       -- MED_ROUTE
        FrequencyCode   varchar(20)    NOT NULL CONSTRAINT FK_NurMedOrder_Frequency REFERENCES emr.Frequency (Code),
        IntervalDays    tinyint        NOT NULL CONSTRAINT DF_NurMedOrder_Interval DEFAULT (1),   -- 2 = alternate days, 7 = weekly
        IsPrn           bit            NOT NULL CONSTRAINT DF_NurMedOrder_Prn DEFAULT (0),       -- SOS: when needed
        PrnReason       nvarchar(100)  NULL,                           -- e.g. fever above 100 °F
        IsStat          bit            NOT NULL CONSTRAINT DF_NurMedOrder_Stat DEFAULT (0),      -- one dose, now
        StartAt         datetime2(3)   NOT NULL,
        StartDate       date           NOT NULL,                       -- local date of StartAt (for alternate-day and weekly doses)
        EndAt           datetime2(3)   NULL,                           -- from the number of days; NULL = until stopped
        Instructions    nvarchar(200)  NULL,
        AllergyOverride nvarchar(200)  NULL,                           -- why it is given although it matches a recorded allergy
        DoctorId        int            NULL CONSTRAINT FK_NurMedOrder_Doctor REFERENCES opd.Doctor (DoctorId),
        Status          varchar(10)    NOT NULL CONSTRAINT DF_NurMedOrder_Status DEFAULT ('ACTIVE'),
        OrderedAt       datetime2(3)   NOT NULL CONSTRAINT DF_NurMedOrder_At DEFAULT (sysutcdatetime()),
        OrderedBy       varchar(50)    NOT NULL,
        AckAt           datetime2(3)   NULL,                           -- the nurse has read the order
        AckBy           varchar(50)    NULL,
        StoppedAt       datetime2(3)   NULL,
        StoppedBy       varchar(50)    NULL,
        StopReason      nvarchar(200)  NULL,
        RowVer          rowversion     NOT NULL,
        CONSTRAINT CK_NurMedOrder_Status CHECK (Status IN ('ACTIVE', 'STOPPED')),
        CONSTRAINT CK_NurMedOrder_Interval CHECK (IntervalDays BETWEEN 1 AND 30)
    );
    CREATE INDEX IX_NurMedOrder_Adm ON nur.MedOrder (AdmissionId, Status);
    CREATE INDEX IX_NurMedOrder_Ack ON nur.MedOrder (FacilityId, AckAt) INCLUDE (AdmissionId);
END
GO
IF OBJECT_ID('nur.MedOrderTime') IS NULL
    CREATE TABLE nur.MedOrderTime (
        MedOrderId  bigint  NOT NULL CONSTRAINT FK_NurMedOrderTime_Order REFERENCES nur.MedOrder (MedOrderId),
        AtTime      time(0) NOT NULL,                                   -- local clock time of the dose
        CONSTRAINT PK_NurMedOrderTime PRIMARY KEY (MedOrderId, AtTime)
    );
GO

/* ---------------- the medicine chart (MAR) */
IF OBJECT_ID('nur.MedAdmin') IS NULL
BEGIN
    CREATE TABLE nur.MedAdmin (
        MedAdminId    bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_NurMedAdmin PRIMARY KEY,
        MedOrderId    bigint         NOT NULL CONSTRAINT FK_NurMedAdmin_Order REFERENCES nur.MedOrder (MedOrderId),
        ScheduledAt   datetime2(3)   NULL,                              -- the dose this is for; NULL = an SOS dose
        Status        varchar(15)    NOT NULL,
        GivenAt       datetime2(3)   NOT NULL,                          -- when it was given (or held, refused ...)
        Dose          nvarchar(40)   NULL,
        Note          nvarchar(300)  NULL,                              -- why held or refused; site; witness
        By_           varchar(50)    NOT NULL,
        RecordedAt    datetime2(3)   NOT NULL CONSTRAINT DF_NurMedAdmin_At DEFAULT (sysutcdatetime()),
        StruckAt      datetime2(3)   NULL,
        StruckBy      varchar(50)    NULL,
        StruckReason  nvarchar(200)  NULL,
        CONSTRAINT CK_NurMedAdmin_Status CHECK (Status IN ('GIVEN', 'HELD', 'REFUSED', 'MISSED', 'NOT_AVAILABLE'))
    );
    CREATE UNIQUE INDEX UX_NurMedAdmin_Dose ON nur.MedAdmin (MedOrderId, ScheduledAt) WHERE ScheduledAt IS NOT NULL AND StruckAt IS NULL;
    CREATE INDEX IX_NurMedAdmin_Order ON nur.MedAdmin (MedOrderId, GivenAt);
END
GO

/* ---------------- investigations and procedures */
IF OBJECT_ID('nur.[Order]') IS NULL
BEGIN
    CREATE TABLE nur.[Order] (
        OrderId       bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_NurOrder PRIMARY KEY,
        FacilityId    int            NOT NULL CONSTRAINT FK_NurOrder_Facility REFERENCES core.Facility (FacilityId),
        AdmissionId   bigint         NOT NULL CONSTRAINT FK_NurOrder_Admission REFERENCES ipd.Admission (AdmissionId),
        PatientId     bigint         NOT NULL CONSTRAINT FK_NurOrder_Patient REFERENCES pat.Patient (PatientId),
        ServiceId     int            NOT NULL CONSTRAINT FK_NurOrder_Service REFERENCES bill.Service (ServiceId),
        ServiceName   nvarchar(150)  NOT NULL,
        GroupCode     varchar(20)    NOT NULL,
        Qty           smallint       NOT NULL CONSTRAINT DF_NurOrder_Qty DEFAULT (1),
        Priority      varchar(10)    NOT NULL CONSTRAINT DF_NurOrder_Priority DEFAULT ('ROUTINE'),
        Remarks       nvarchar(200)  NULL,
        DoctorId      int            NULL CONSTRAINT FK_NurOrder_Doctor REFERENCES opd.Doctor (DoctorId),
        Status        varchar(10)    NOT NULL CONSTRAINT DF_NurOrder_Status DEFAULT ('ORDERED'),
        OrderedAt     datetime2(3)   NOT NULL CONSTRAINT DF_NurOrder_At DEFAULT (sysutcdatetime()),
        OrderedBy     varchar(50)    NOT NULL,
        AckAt         datetime2(3)   NULL,
        AckBy         varchar(50)    NULL,
        DoneAt        datetime2(3)   NULL,
        DoneBy        varchar(50)    NULL,
        DoneNote      nvarchar(200)  NULL,
        CancelledAt   datetime2(3)   NULL,
        CancelledBy   varchar(50)    NULL,
        CancelReason  nvarchar(200)  NULL,
        CONSTRAINT CK_NurOrder_Status CHECK (Status IN ('ORDERED', 'DONE', 'CANCELLED')),
        CONSTRAINT CK_NurOrder_Priority CHECK (Priority IN ('ROUTINE', 'URGENT', 'STAT')),
        CONSTRAINT CK_NurOrder_Qty CHECK (Qty BETWEEN 1 AND 99)
    );
    CREATE INDEX IX_NurOrder_Adm ON nur.[Order] (AdmissionId, Status);
END
GO

/* ---------------- vitals, with the NEWS2 score worked out by the server */
IF OBJECT_ID('nur.Vitals') IS NULL
BEGIN
    CREATE TABLE nur.Vitals (
        VitalsId       bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_NurVitals PRIMARY KEY,
        AdmissionId    bigint         NOT NULL CONSTRAINT FK_NurVitals_Admission REFERENCES ipd.Admission (AdmissionId),
        TakenAt        datetime2(3)   NOT NULL,
        Pulse          smallint       NULL,
        BpSystolic     smallint       NULL,
        BpDiastolic    smallint       NULL,
        RespRate       smallint       NULL,
        SpO2           smallint       NULL,
        OnOxygen       bit            NOT NULL CONSTRAINT DF_NurVitals_O2 DEFAULT (0),
        OxygenLpm      decimal(4,1)   NULL,
        TempF          decimal(4,1)   NULL,
        Consciousness  char(1)        NULL,                             -- A alert, C new confusion, V voice, P pain, U unresponsive
        PainScore      tinyint        NULL,
        Rbs            smallint       NULL,                             -- random blood sugar, mg/dL
        WeightKg       decimal(5,1)   NULL,
        News2          tinyint        NULL,                             -- NULL when not all six signs were taken
        News2Red       bit            NOT NULL CONSTRAINT DF_NurVitals_Red DEFAULT (0),   -- a single sign scored 3
        Note           nvarchar(200)  NULL,
        By_            varchar(50)    NOT NULL,
        RecordedAt     datetime2(3)   NOT NULL CONSTRAINT DF_NurVitals_At DEFAULT (sysutcdatetime()),
        StruckAt       datetime2(3)   NULL,
        StruckBy       varchar(50)    NULL,
        StruckReason   nvarchar(200)  NULL,
        CONSTRAINT CK_NurVitals_Avpu CHECK (Consciousness IS NULL OR Consciousness IN ('A', 'C', 'V', 'P', 'U')),
        CONSTRAINT CK_NurVitals_Pain CHECK (PainScore IS NULL OR PainScore <= 10)
    );
    CREATE INDEX IX_NurVitals_Adm ON nur.Vitals (AdmissionId, TakenAt DESC);
END
GO

/* ---------------- intake and output */
IF OBJECT_ID('nur.IntakeOutput') IS NULL
BEGIN
    CREATE TABLE nur.IntakeOutput (
        IoId          bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_NurIo PRIMARY KEY,
        AdmissionId   bigint         NOT NULL CONSTRAINT FK_NurIo_Admission REFERENCES ipd.Admission (AdmissionId),
        At            datetime2(3)   NOT NULL,
        Direction     char(3)        NOT NULL,                          -- IN / OUT
        Category      varchar(15)    NOT NULL,
        VolumeMl      int            NOT NULL,
        Note          nvarchar(200)  NULL,
        By_           varchar(50)    NOT NULL,
        RecordedAt    datetime2(3)   NOT NULL CONSTRAINT DF_NurIo_At DEFAULT (sysutcdatetime()),
        StruckAt      datetime2(3)   NULL,
        StruckBy      varchar(50)    NULL,
        StruckReason  nvarchar(200)  NULL,
        CONSTRAINT CK_NurIo_Dir CHECK (Direction IN ('IN', 'OUT')),
        CONSTRAINT CK_NurIo_Cat CHECK (Category IN ('ORAL', 'IV', 'RT_FEED', 'BLOOD', 'OTHER_IN', 'URINE', 'DRAIN', 'VOMIT', 'STOOL', 'RT_ASPIRATE', 'OTHER_OUT')),
        CONSTRAINT CK_NurIo_Vol CHECK (VolumeMl BETWEEN 0 AND 10000)
    );
    CREATE INDEX IX_NurIo_Adm ON nur.IntakeOutput (AdmissionId, At);
END
GO

/* ---------------- risk assessments */
IF OBJECT_ID('nur.Assessment') IS NULL
BEGIN
    CREATE TABLE nur.Assessment (
        AssessmentId  bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_NurAssessment PRIMARY KEY,
        AdmissionId   bigint         NOT NULL CONSTRAINT FK_NurAssessment_Admission REFERENCES ipd.Admission (AdmissionId),
        Kind          varchar(10)    NOT NULL,                          -- MORSE fall risk, BRADEN pressure sore risk
        Data          nvarchar(1000) NOT NULL,                          -- JSON: the answer to each item
        Score         smallint       NOT NULL,
        Risk          varchar(10)    NOT NULL,                          -- NONE, LOW, MODERATE, HIGH, VERY_HIGH
        At            datetime2(3)   NOT NULL CONSTRAINT DF_NurAssessment_At DEFAULT (sysutcdatetime()),
        By_           varchar(50)    NOT NULL,
        CONSTRAINT CK_NurAssessment_Kind CHECK (Kind IN ('MORSE', 'BRADEN')),
        CONSTRAINT CK_NurAssessment_Data CHECK (ISJSON(Data) = 1)
    );
    CREATE INDEX IX_NurAssessment_Adm ON nur.Assessment (AdmissionId, Kind, At DESC);
END
GO

/* ---------------- notes: nursing, shift handover (SBAR), doctor's progress */
IF OBJECT_ID('nur.Note') IS NULL
BEGIN
    CREATE TABLE nur.Note (
        NoteId        bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_NurNote PRIMARY KEY,
        AdmissionId   bigint          NOT NULL CONSTRAINT FK_NurNote_Admission REFERENCES ipd.Admission (AdmissionId),
        Kind          varchar(10)     NOT NULL,
        Text          nvarchar(4000)  NOT NULL,
        Data          nvarchar(4000)  NULL,                            -- JSON: the SBAR parts of a handover
        At            datetime2(3)    NOT NULL CONSTRAINT DF_NurNote_At DEFAULT (sysutcdatetime()),
        By_           varchar(50)     NOT NULL,
        StruckAt      datetime2(3)    NULL,
        StruckBy      varchar(50)     NULL,
        StruckReason  nvarchar(200)   NULL,
        CONSTRAINT CK_NurNote_Kind CHECK (Kind IN ('NURSING', 'HANDOVER', 'PROGRESS')),
        CONSTRAINT CK_NurNote_Data CHECK (Data IS NULL OR ISJSON(Data) = 1)
    );
    CREATE INDEX IX_NurNote_Adm ON nur.Note (AdmissionId, At DESC);
END
GO

/* ---------------- permissions and roles */
MERGE sec.Permission AS t
USING (VALUES
    ('nur.chart', 'NUR', N'Chart for in-patients of one''s nursing stations: vitals, medicines given, intake and output, assessments, notes and handover', 10),
    ('nur.view',  'NUR', N'Read the nursing chart of in-patients', 20)
) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);

MERGE sec.Role AS t
USING (VALUES
    ('NURSE',           N'Ward nurse',          N'Charts for the patients of her nursing stations: vitals, medicine chart, intake and output, assessments, notes and handover'),
    ('NURSE_INCHARGE',  N'Nursing in-charge',   N'Ward nurse, and reads every nursing station''s chart')
) AS s (Code, Name, Description)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, Name, Description, IsSystem, CreatedBy) VALUES (s.Code, s.Name, s.Description, 1, 'change-043');

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode FROM sec.Role r JOIN sec.Permission p ON
       (r.Code = 'ADMIN' AND p.ModuleCode = 'NUR')
    OR (r.Code = 'NURSE' AND p.PermissionCode IN ('nur.chart', 'nur.view', 'patient.view'))
    OR (r.Code = 'NURSE_INCHARGE' AND p.PermissionCode IN ('nur.chart', 'nur.view', 'patient.view'))
    OR (r.Code IN ('ER_DOCTOR') AND p.PermissionCode = 'nur.view')
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO

PRINT 'Change 043 (Nursing) applied.';
GO
