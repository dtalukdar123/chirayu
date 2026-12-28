/* =====================================================================
   Change 115: Critical Care (ICU).
     The ICU's patients are those in a bed whose bed type is critical (ICU, HDU, NICU, PICU), as set in Bed types and charges.
     icu.Flowsheet  one row per patient per hour: pulse, BP (MAP worked out), respiration, SpO2, temperature, AVPU, GCS (E V M),
                    sedation (RASS), pain, CVP, oxygen and ventilator (mode, FiO2, PEEP, tidal volume), intake (IV, oral, blood)
                    and output (urine, drains, other), blood sugar, infusions running, notes; NEWS2 worked out from the vitals.
     icu.Score      severity scores worked out on the server from their parts: GCS, NEWS2, qSOFA, SOFA.
   Permissions icu.view, icu.chart (fill the flowsheet), icu.score (record scores). Nurses who chart get all three; doctors who
   write notes get view and scores.
   Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF SCHEMA_ID('icu') IS NULL EXEC('CREATE SCHEMA icu');
GO
IF OBJECT_ID('icu.Flowsheet') IS NULL
BEGIN
    CREATE TABLE icu.Flowsheet (
        FlowId        bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_IcuFlowsheet PRIMARY KEY,
        AdmissionId   bigint         NOT NULL CONSTRAINT FK_IcuFlowsheet_Admission REFERENCES ipd.Admission (AdmissionId),
        HourAt        datetime2(0)   NOT NULL,   -- UTC, the start of the hour (local)
        Pulse         smallint       NULL,
        BpSystolic    smallint       NULL,
        BpDiastolic   smallint       NULL,
        Map           smallint       NULL,
        RespRate      smallint       NULL,
        SpO2          smallint       NULL,
        TempF         decimal(4,1)   NULL,
        Avpu          char(1)        NULL CONSTRAINT CK_IcuFlow_Avpu CHECK (Avpu IN ('A', 'C', 'V', 'P', 'U')),
        GcsE          tinyint        NULL CONSTRAINT CK_IcuFlow_GcsE CHECK (GcsE BETWEEN 1 AND 4),
        GcsV          tinyint        NULL CONSTRAINT CK_IcuFlow_GcsV CHECK (GcsV BETWEEN 1 AND 5),   -- 1 also for intubated (VT)
        GcsM          tinyint        NULL CONSTRAINT CK_IcuFlow_GcsM CHECK (GcsM BETWEEN 1 AND 6),
        Rass          smallint       NULL CONSTRAINT CK_IcuFlow_Rass CHECK (Rass BETWEEN -5 AND 4),
        PainScore     tinyint        NULL CONSTRAINT CK_IcuFlow_Pain CHECK (PainScore <= 10),
        Cvp           smallint       NULL,
        O2Mode        varchar(10)    NULL CONSTRAINT CK_IcuFlow_O2 CHECK (O2Mode IN ('AIR', 'NC', 'MASK', 'NRBM', 'HFNC', 'NIV', 'CPAP', 'SIMV', 'AC', 'PSV', 'PRVC')),
        FiO2          smallint       NULL CONSTRAINT CK_IcuFlow_FiO2 CHECK (FiO2 BETWEEN 21 AND 100),
        O2Lpm         decimal(4,1)   NULL,
        Peep          decimal(4,1)   NULL,
        TidalVolume   smallint       NULL,
        IntakeIv      int            NULL,
        IntakeOral    int            NULL,
        IntakeBlood   int            NULL,
        OutputUrine   int            NULL,
        OutputDrain   int            NULL,
        OutputOther   int            NULL,
        Rbs           smallint       NULL,
        Infusions     nvarchar(300)  NULL,
        Notes         nvarchar(500)  NULL,
        News2         tinyint        NULL,
        News2Red      bit            NOT NULL CONSTRAINT DF_IcuFlow_Red DEFAULT (0),
        RecordedBy    varchar(50)    NOT NULL,
        RecordedAt    datetime2(3)   NOT NULL CONSTRAINT DF_IcuFlow_At DEFAULT (sysutcdatetime()),
        UpdatedBy     varchar(50)    NULL,
        UpdatedAt     datetime2(3)   NULL,
        CONSTRAINT UQ_IcuFlowsheet_Hour UNIQUE (AdmissionId, HourAt),
        CONSTRAINT CK_IcuFlow_Amounts CHECK (ISNULL(IntakeIv, 0) BETWEEN 0 AND 10000 AND ISNULL(IntakeOral, 0) BETWEEN 0 AND 10000 AND ISNULL(IntakeBlood, 0) BETWEEN 0 AND 10000
            AND ISNULL(OutputUrine, 0) BETWEEN 0 AND 10000 AND ISNULL(OutputDrain, 0) BETWEEN 0 AND 10000 AND ISNULL(OutputOther, 0) BETWEEN 0 AND 10000)
    );
END
GO
IF OBJECT_ID('icu.Score') IS NULL
BEGIN
    CREATE TABLE icu.Score (
        ScoreId       bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_IcuScore PRIMARY KEY,
        AdmissionId   bigint         NOT NULL CONSTRAINT FK_IcuScore_Admission REFERENCES ipd.Admission (AdmissionId),
        Kind          varchar(10)    NOT NULL CONSTRAINT CK_IcuScore_Kind CHECK (Kind IN ('GCS', 'NEWS2', 'QSOFA', 'SOFA')),
        ScoredAt      datetime2(3)   NOT NULL,
        Inputs        nvarchar(2000) NOT NULL,   -- the parts, as JSON
        Parts         nvarchar(1000) NULL,       -- the points of each part, as JSON
        Total         smallint       NOT NULL,
        Band          nvarchar(80)   NOT NULL,
        Notes         nvarchar(500)  NULL,
        ScoredBy      varchar(50)    NOT NULL,
        CreatedAt     datetime2(3)   NOT NULL CONSTRAINT DF_IcuScore_At DEFAULT (sysutcdatetime())
    );
    CREATE INDEX IX_IcuScore_Adm ON icu.Score (AdmissionId, Kind, ScoredAt DESC);
END
GO
MERGE sec.Permission AS t
USING (VALUES ('icu.view',  'ICU', N'Critical care: see the ICU board, flowsheets and scores'),
              ('icu.chart', 'ICU', N'Critical care: fill the hourly flowsheet'),
              ('icu.score', 'ICU', N'Critical care: record severity scores')) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN MATCHED THEN UPDATE SET Name = s.Name
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);
GO
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT DISTINCT rp.RoleId, v.p FROM sec.RolePermission rp
  JOIN (VALUES ('nur.chart', 'icu.view'), ('nur.chart', 'icu.chart'), ('nur.chart', 'icu.score'), ('nur.view', 'icu.view'),
               ('emr.write', 'icu.view'), ('emr.write', 'icu.score')) v (src, p) ON v.src = rp.PermissionCode
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = rp.RoleId AND x.PermissionCode = v.p);
GO
PRINT 'Change 115 done: critical care.';
GO
