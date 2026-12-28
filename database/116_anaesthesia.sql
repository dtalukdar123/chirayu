/* =====================================================================
   Change 116: Anaesthesia, for the operation theatre (change 114).
     ot.Pac           pre-anaesthesia check-up (PAC/26-27/000001) for a patient, made for a surgery or on its own:
                      history (illnesses, medicines, allergies, past anaesthesia), examination, airway, investigations,
                      ASA grade, anaesthesia plan, fitness (fit, fit with risk, deferred, unfit), fasting and premedication
                      orders, and how long it stays valid. A PAC is not changed once saved: a new one takes its place.
                      A patient goes into the theatre only with a valid PAC that says fit (an emergency is let through).
     ot.AnaesRecord   the anaesthesia record of a surgery: technique, airway, drugs and vitals in the theatre (JSON lists),
                      fluids, blood, urine, events, reversal and extubation, condition on transfer
     ot.Recovery      the recovery room (PACU): in, out and where to (ward, ICU, home)
     ot.RecoveryObs   observations in recovery with the Aldrete score. Out to the ward or home needs a last score of 9 or more.
   Permission ot.anaes (PAC and anaesthesia record), given to doctors who write notes. Recovery is done with ot.nurse.
   Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF OBJECT_ID('ot.Pac') IS NULL
BEGIN
    CREATE TABLE ot.Pac (
        PacId          bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_OtPac PRIMARY KEY,
        FacilityId     int            NOT NULL CONSTRAINT FK_OtPac_Facility REFERENCES core.Facility (FacilityId),
        PacNo          varchar(30)    NOT NULL,
        PatientId      bigint         NOT NULL CONSTRAINT FK_OtPac_Patient REFERENCES pat.Patient (PatientId),
        SurgeryId      bigint         NULL CONSTRAINT FK_OtPac_Surgery REFERENCES ot.Surgery (SurgeryId),
        AnaesthetistId int            NOT NULL CONSTRAINT FK_OtPac_Doctor REFERENCES opd.Doctor (DoctorId),
        Comorbidities  varchar(300)   NULL,
        Medications    nvarchar(1000) NULL,
        Allergies      nvarchar(500)  NULL,
        PastAnaesthesia nvarchar(500) NULL,
        Habits         nvarchar(300)  NULL,
        OtherHistory   nvarchar(1000) NULL,
        WeightKg       decimal(5,1)   NULL,
        HeightCm       smallint       NULL,
        Pulse          smallint       NULL,
        Sbp            smallint       NULL,
        Dbp            smallint       NULL,
        Spo2           tinyint        NULL,
        Rr             tinyint        NULL,
        Cvs            nvarchar(300)  NULL,
        Rs             nvarchar(300)  NULL,
        Mallampati     tinyint        NOT NULL CONSTRAINT CK_OtPac_Mp CHECK (Mallampati BETWEEN 1 AND 4),
        MouthOpening   varchar(10)    NULL,
        Thyromental    varchar(10)    NULL,
        NeckMovement   varchar(10)    NULL,
        Dentition      varchar(10)    NULL,
        DifficultAirway bit           NOT NULL CONSTRAINT DF_OtPac_Da DEFAULT (0),
        Investigations nvarchar(2000) NULL,
        Asa            tinyint        NOT NULL CONSTRAINT CK_OtPac_Asa CHECK (Asa BETWEEN 1 AND 6),
        AsaE           bit            NOT NULL CONSTRAINT DF_OtPac_AsaE DEFAULT (0),
        PlanType       varchar(10)    NOT NULL,
        PlanNotes      nvarchar(1000) NULL,
        Fitness        varchar(10)    NOT NULL CONSTRAINT CK_OtPac_Fit CHECK (Fitness IN ('FIT', 'FIT_RISK', 'DEFER', 'UNFIT')),
        RiskNotes      nvarchar(1000) NULL,
        NpoSolidsHours tinyint        NULL,
        NpoClearHours  tinyint        NULL,
        Premedication  nvarchar(1000) NULL,
        Instructions   nvarchar(1000) NULL,
        BloodUnits     tinyint        NULL,
        ConsentTaken   bit            NOT NULL CONSTRAINT DF_OtPac_Consent DEFAULT (0),
        ValidUntil     date           NULL,
        DoneAt         datetime2(3)   NOT NULL CONSTRAINT DF_OtPac_At DEFAULT (sysutcdatetime()),
        DoneBy         varchar(50)    NOT NULL,
        CONSTRAINT UQ_OtPac_No UNIQUE (FacilityId, PacNo)
    );
    CREATE INDEX IX_OtPac_Patient ON ot.Pac (PatientId, DoneAt DESC);
END
GO
IF OBJECT_ID('ot.AnaesRecord') IS NULL
BEGIN
    CREATE TABLE ot.AnaesRecord (
        SurgeryId      bigint         NOT NULL CONSTRAINT PK_OtAnaesRecord PRIMARY KEY CONSTRAINT FK_OtAnaesRecord_Surgery REFERENCES ot.Surgery (SurgeryId),
        Technique      varchar(10)    NOT NULL,
        AirwayDevice   varchar(10)    NULL,
        TubeSize       varchar(20)    NULL,
        Position       varchar(20)    NULL,
        Monitoring     varchar(200)   NULL,
        RegionalDetails nvarchar(500) NULL,
        Induction      nvarchar(1000) NULL,
        Drugs          nvarchar(max)  NULL,
        Vitals         nvarchar(max)  NULL,
        CrystalloidMl  int            NULL,
        ColloidMl      int            NULL,
        BloodMl        int            NULL,
        UrineMl        int            NULL,
        BloodLossMl    int            NULL,
        Events         nvarchar(2000) NULL,
        Reversal       nvarchar(500)  NULL,
        ExtubatedAt    datetime2(3)   NULL,
        Condition      varchar(10)    NULL,
        SavedAt        datetime2(3)   NOT NULL CONSTRAINT DF_OtAnaesRecord_At DEFAULT (sysutcdatetime()),
        SavedBy        varchar(50)    NOT NULL
    );
END
GO
IF OBJECT_ID('ot.Recovery') IS NULL
BEGIN
    CREATE TABLE ot.Recovery (
        SurgeryId      bigint         NOT NULL CONSTRAINT PK_OtRecovery PRIMARY KEY CONSTRAINT FK_OtRecovery_Surgery REFERENCES ot.Surgery (SurgeryId),
        InAt           datetime2(3)   NOT NULL,
        InBy           varchar(50)    NOT NULL,
        OutAt          datetime2(3)   NULL,
        OutBy          varchar(50)    NULL,
        DischargeTo    varchar(10)    NULL CONSTRAINT CK_OtRecovery_To CHECK (DischargeTo IN ('WARD', 'ICU', 'HOME')),
        Notes          nvarchar(1000) NULL
    );
END
GO
IF OBJECT_ID('ot.RecoveryObs') IS NULL
BEGIN
    CREATE TABLE ot.RecoveryObs (
        ObsId          bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_OtRecoveryObs PRIMARY KEY,
        SurgeryId      bigint         NOT NULL CONSTRAINT FK_OtRecoveryObs_Recovery REFERENCES ot.Recovery (SurgeryId),
        ObsAt          datetime2(3)   NOT NULL,
        Hr             smallint       NULL,
        Sbp            smallint       NULL,
        Dbp            smallint       NULL,
        Spo2           tinyint        NULL,
        Rr             tinyint        NULL,
        Pain           tinyint        NULL,
        Activity       tinyint        NOT NULL,
        Respiration    tinyint        NOT NULL,
        Circulation    tinyint        NOT NULL,
        Consciousness  tinyint        NOT NULL,
        Saturation     tinyint        NOT NULL,
        Aldrete        tinyint        NOT NULL,
        Notes          nvarchar(500)  NULL,
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_OtRecoveryObs_At DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL
    );
    CREATE INDEX IX_OtRecoveryObs_Surgery ON ot.RecoveryObs (SurgeryId, ObsAt);
END
GO
MERGE sec.Permission AS t
USING (VALUES ('ot.anaes', 'OT', N'Operation theatre: pre-anaesthesia check-up (PAC) and the anaesthesia record')) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN MATCHED THEN UPDATE SET Name = s.Name
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);
GO
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT DISTINCT rp.RoleId, 'ot.anaes' FROM sec.RolePermission rp
 WHERE rp.PermissionCode = 'emr.write'
   AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = rp.RoleId AND x.PermissionCode = 'ot.anaes');
GO
PRINT 'Change 116 done: anaesthesia (PAC, anaesthesia record, recovery room).';
GO
