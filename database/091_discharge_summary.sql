/* =====================================================================
   Change 091: Discharge summary, and the doctor's Emergency list.
     emr.DischargeSummary         one per admission: how the patient left, history, course in hospital, investigations,
                                  condition and advice at discharge, follow-up; DRAFT until the doctor finalises it.
                                  A change after that needs a reason and makes a new version.
     emr.DischargeDiagnosis       final diagnoses (ICD-10)
     emr.DischargeMedicine        medicines to take home
     emr.DischargeSummaryVersion  each finalised version as it was (JSON), with the reason for a change
   Writing needs emr.write; reading, any EMR permission.
   Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF OBJECT_ID('emr.DischargeSummary') IS NULL
BEGIN
    CREATE TABLE emr.DischargeSummary (
        SummaryId          bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_DischargeSummary PRIMARY KEY,
        AdmissionId        bigint         NOT NULL CONSTRAINT UQ_DischargeSummary_Admission UNIQUE CONSTRAINT FK_DischargeSummary_Admission REFERENCES ipd.Admission (AdmissionId),
        FacilityId         int            NOT NULL CONSTRAINT FK_DischargeSummary_Facility REFERENCES core.Facility (FacilityId),
        PatientId          bigint         NOT NULL CONSTRAINT FK_DischargeSummary_Patient REFERENCES pat.Patient (PatientId),
        DoctorId           int            NOT NULL CONSTRAINT FK_DischargeSummary_Doctor REFERENCES opd.Doctor (DoctorId),   -- the consultant who signs
        DischargeType      varchar(12)    NOT NULL CONSTRAINT DF_DischargeSummary_Type DEFAULT ('NORMAL')
                           CONSTRAINT CK_DischargeSummary_Type CHECK (DischargeType IN ('NORMAL', 'LAMA', 'DAMA', 'REFERRED', 'DEATH', 'ABSCONDED')),
        ChiefComplaints    nvarchar(1000) NULL,
        History            nvarchar(4000) NULL,
        Examination        nvarchar(2000) NULL,
        CourseInHospital   nvarchar(max)  NULL,
        Procedures         nvarchar(2000) NULL,
        Investigations     nvarchar(max)  NULL,
        ConditionAtDischarge nvarchar(500) NULL,
        VitalsAtDischarge  nvarchar(300)  NULL,
        Advice             nvarchar(2000) NULL,   -- diet, activity, wound care
        WhenToReturn       nvarchar(1000) NULL,   -- signs to come back at once
        FollowUpDate       date           NULL,
        FollowUpDoctorId   int            NULL CONSTRAINT FK_DischargeSummary_FollowDoctor REFERENCES opd.Doctor (DoctorId),
        FollowUpNotes      nvarchar(300)  NULL,
        ReferredTo         nvarchar(200)  NULL,   -- REFERRED
        CauseOfDeath       nvarchar(500)  NULL,   -- DEATH
        DeathAt            datetime2(3)   NULL,   -- DEATH, UTC
        Status             varchar(8)     NOT NULL CONSTRAINT DF_DischargeSummary_Status DEFAULT ('DRAFT') CONSTRAINT CK_DischargeSummary_Status CHECK (Status IN ('DRAFT', 'FINAL')),
        Version            int            NOT NULL CONSTRAINT DF_DischargeSummary_Version DEFAULT (0),
        FinalisedAt        datetime2(3)   NULL,
        FinalisedBy        varchar(50)    NULL,
        CreatedAt          datetime2(3)   NOT NULL CONSTRAINT DF_DischargeSummary_At DEFAULT (sysutcdatetime()),
        CreatedBy          varchar(50)    NOT NULL,
        UpdatedAt          datetime2(3)   NULL,
        UpdatedBy          varchar(50)    NULL
    );
    CREATE INDEX IX_DischargeSummary_Status ON emr.DischargeSummary (FacilityId, Status);
END
GO
IF OBJECT_ID('emr.DischargeDiagnosis') IS NULL
    CREATE TABLE emr.DischargeDiagnosis (
        SummaryId    bigint        NOT NULL CONSTRAINT FK_DischargeDiag_Summary REFERENCES emr.DischargeSummary (SummaryId) ON DELETE CASCADE,
        [LineNo]     smallint      NOT NULL,
        IcdCode      varchar(10)   NULL,
        Description  nvarchar(250) NOT NULL,
        Kind         varchar(10)   NOT NULL CONSTRAINT DF_DischargeDiag_Kind DEFAULT ('PRIMARY') CONSTRAINT CK_DischargeDiag_Kind CHECK (Kind IN ('PRIMARY', 'SECONDARY', 'COMORBID')),
        CONSTRAINT PK_DischargeDiagnosis PRIMARY KEY (SummaryId, [LineNo])
    );
GO
IF OBJECT_ID('emr.DischargeMedicine') IS NULL
    CREATE TABLE emr.DischargeMedicine (
        SummaryId       bigint        NOT NULL CONSTRAINT FK_DischargeMed_Summary REFERENCES emr.DischargeSummary (SummaryId) ON DELETE CASCADE,
        [LineNo]        smallint      NOT NULL,
        DrugId          int           NULL CONSTRAINT FK_DischargeMed_Drug REFERENCES emr.Drug (DrugId),
        DrugName        nvarchar(150) NOT NULL,
        Generic         nvarchar(250) NULL,
        Dose            nvarchar(40)  NULL,
        FrequencyCode   varchar(20)   NULL CONSTRAINT FK_DischargeMed_Frequency REFERENCES emr.Frequency (Code),
        RouteCode       varchar(20)   NULL,
        Days            smallint      NULL CONSTRAINT CK_DischargeMed_Days CHECK (Days IS NULL OR Days BETWEEN 1 AND 365),
        Remarks         nvarchar(200) NULL,
        CONSTRAINT PK_DischargeMedicine PRIMARY KEY (SummaryId, [LineNo])
    );
GO
IF OBJECT_ID('emr.DischargeSummaryVersion') IS NULL
    CREATE TABLE emr.DischargeSummaryVersion (
        SummaryId  bigint         NOT NULL CONSTRAINT FK_DischargeVer_Summary REFERENCES emr.DischargeSummary (SummaryId) ON DELETE CASCADE,
        Version    int            NOT NULL,
        Snapshot   nvarchar(max)  NOT NULL,
        Reason     nvarchar(300)  NULL,
        At         datetime2(3)   NOT NULL CONSTRAINT DF_DischargeVer_At DEFAULT (sysutcdatetime()),
        DoneBy     varchar(50)    NOT NULL,
        CONSTRAINT PK_DischargeSummaryVersion PRIMARY KEY (SummaryId, Version)
    );
GO
PRINT 'Change 091 done: discharge summary.';
GO
