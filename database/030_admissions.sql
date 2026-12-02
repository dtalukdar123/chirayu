/* =====================================================================
   Change 030: admitting patients (IPD admission desk), advance deposits, admission advice from OPD.
   Run once against the HMIS database after 029. Safe to run again.

   - ipd.Admission       one stay in hospital. IP number IP000001, continuous (never restarts), per unit.
                         Who pays is copied from the patient's payer at admission (company / insurer / scheme).
                         EntitledClassCode: the ward class a scheme or company pays for (CGHS, ECHS, RGHS, PM-JAY ...);
                         a bed of a higher class is an upgrade: needs the patient's written consent, and the difference
                         is the patient's to pay (IP billing). One open admission per patient.
   - ipd.AdmissionBed    which bed, from when to when (admit, later transfers). A bed holds one admission at a time
                         (unique index on the open row), so two desks can never put two patients in one bed.
   - ipd.Deposit         advance deposits, receipt DEP/26-27/000001, taken at admission and during the stay;
                         adjusted in the final IP bill.
   - emr.AdmissionAdvice the doctor advises admission from the OPD consultation; the admission desk sees the list.
   - Lookups ADMISSION_TYPE (planned, emergency, day care, transfer from another hospital) and ADMISSION_SOURCE.
   - Permission ipd.admit (admit, deposits, cancel an admission made in error).
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID('ipd.Admission') IS NULL
    CREATE TABLE ipd.Admission (
        AdmissionId        bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_IpdAdmission PRIMARY KEY,
        IpNo               varchar(20)    NOT NULL,                 -- IP000001
        FacilityId         int            NOT NULL CONSTRAINT FK_IpdAdmission_Facility REFERENCES core.Facility (FacilityId),
        PatientId          bigint         NOT NULL CONSTRAINT FK_IpdAdmission_Patient REFERENCES pat.Patient (PatientId),
        AdmittedAt         datetime2(3)   NOT NULL,                 -- UTC
        AdmissionTypeCode  varchar(20)    NOT NULL,                 -- ADMISSION_TYPE
        SourceCode         varchar(20)    NOT NULL,                 -- ADMISSION_SOURCE
        VisitId            bigint         NULL,                     -- OPD visit it came from
        AdviceId           bigint         NULL,                     -- emr.AdmissionAdvice it answers
        DepartmentId       int            NOT NULL CONSTRAINT FK_IpdAdmission_Department REFERENCES core.Department (DepartmentId),
        DoctorId           int            NOT NULL CONSTRAINT FK_IpdAdmission_Doctor REFERENCES opd.Doctor (DoctorId),   -- admitting consultant
        Diagnosis          nvarchar(300)  NULL,                     -- provisional
        -- who pays (copied from the patient's payer at admission)
        PayerType          varchar(10)    NOT NULL,                 -- CASH, CORP, INS, GOV
        PayerId            int            NULL CONSTRAINT FK_IpdAdmission_Payer REFERENCES core.Payer (PayerId),
        SchemeCode         varchar(20)    NULL,
        PolicyNumber       varchar(40)    NULL,
        MemberId           varchar(40)    NULL,
        EntitledClassCode  varchar(20)    NULL,                     -- WARD_CLASS the payer covers
        UpgradeConsent     bit            NOT NULL CONSTRAINT DF_IpdAdmission_Upgrade DEFAULT (0),
        IsMlc              bit            NOT NULL CONSTRAINT DF_IpdAdmission_Mlc DEFAULT (0),
        MlcNo              varchar(40)    NULL,
        AttendantName      nvarchar(100)  NULL,
        AttendantRelation  varchar(20)    NULL,                     -- RELATION
        AttendantMobile    varchar(15)    NULL,
        ExpectedDays       int            NULL,
        Remarks            nvarchar(300)  NULL,
        Status             varchar(12)    NOT NULL CONSTRAINT DF_IpdAdmission_Status DEFAULT ('ADMITTED'),   -- ADMITTED, DISCHARGED, CANCELLED
        CancelReason       nvarchar(200)  NULL,
        DischargedAt       datetime2(3)   NULL,
        CreatedAt          datetime2(3)   NOT NULL CONSTRAINT DF_IpdAdmission_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy          varchar(50)    NOT NULL,
        UpdatedAt          datetime2(3)   NULL,
        UpdatedBy          varchar(50)    NULL,
        CONSTRAINT UQ_IpdAdmission_IpNo UNIQUE (FacilityId, IpNo),
        CONSTRAINT CK_IpdAdmission_Status CHECK (Status IN ('ADMITTED', 'DISCHARGED', 'CANCELLED')),
        CONSTRAINT CK_IpdAdmission_Payer CHECK (PayerType IN ('CASH', 'CORP', 'INS', 'GOV'))
    );
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_IpdAdmission_OpenPatient')
    CREATE UNIQUE INDEX UX_IpdAdmission_OpenPatient ON ipd.Admission (PatientId) WHERE Status = 'ADMITTED';   -- one open admission per patient
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_IpdAdmission_Status')
    CREATE INDEX IX_IpdAdmission_Status ON ipd.Admission (FacilityId, Status, AdmittedAt DESC);
GO

IF OBJECT_ID('ipd.AdmissionBed') IS NULL
    CREATE TABLE ipd.AdmissionBed (
        AdmissionBedId  bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_IpdAdmissionBed PRIMARY KEY,
        AdmissionId     bigint         NOT NULL CONSTRAINT FK_IpdAdmissionBed_Admission REFERENCES ipd.Admission (AdmissionId),
        BedId           int            NOT NULL CONSTRAINT FK_IpdAdmissionBed_Bed REFERENCES ipd.Bed (BedId),
        FromAt          datetime2(3)   NOT NULL,
        ToAt            datetime2(3)   NULL,                       -- open = the bed the patient is in now
        Reason          varchar(20)    NOT NULL,                   -- ADMIT, TRANSFER
        CreatedBy       varchar(50)    NOT NULL
    );
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_IpdAdmissionBed_OpenBed')
    CREATE UNIQUE INDEX UX_IpdAdmissionBed_OpenBed ON ipd.AdmissionBed (BedId) WHERE ToAt IS NULL;            -- one patient per bed
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_IpdAdmissionBed_OpenAdmission')
    CREATE UNIQUE INDEX UX_IpdAdmissionBed_OpenAdmission ON ipd.AdmissionBed (AdmissionId) WHERE ToAt IS NULL; -- one bed per patient
GO

IF OBJECT_ID('ipd.Deposit') IS NULL
    CREATE TABLE ipd.Deposit (
        DepositId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_IpdDeposit PRIMARY KEY,
        AdmissionId   bigint         NOT NULL CONSTRAINT FK_IpdDeposit_Admission REFERENCES ipd.Admission (AdmissionId),
        ReceiptNo     varchar(30)    NOT NULL,                     -- DEP/26-27/000001
        Mode          varchar(10)    NOT NULL,                     -- CASH, CARD, UPI, CHEQUE, NEFT
        Amount        decimal(12,2)  NOT NULL CONSTRAINT CK_IpdDeposit_Amount CHECK (Amount > 0),
        Reference     varchar(60)    NULL,                         -- card / UPI / cheque reference
        ReceivedAt    datetime2(3)   NOT NULL CONSTRAINT DF_IpdDeposit_At DEFAULT (sysutcdatetime()),
        ReceivedBy    varchar(50)    NOT NULL,
        Status        varchar(10)    NOT NULL CONSTRAINT DF_IpdDeposit_Status DEFAULT ('OK'),   -- OK, CANCELLED
        CancelReason  nvarchar(200)  NULL,
        CONSTRAINT UQ_IpdDeposit_Receipt UNIQUE (ReceiptNo)
    );
GO

IF OBJECT_ID('emr.AdmissionAdvice') IS NULL
    CREATE TABLE emr.AdmissionAdvice (
        AdviceId       bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_EmrAdmissionAdvice PRIMARY KEY,
        FacilityId     int            NOT NULL CONSTRAINT FK_EmrAdmissionAdvice_Facility REFERENCES core.Facility (FacilityId),
        PatientId      bigint         NOT NULL CONSTRAINT FK_EmrAdmissionAdvice_Patient REFERENCES pat.Patient (PatientId),
        VisitId        bigint         NULL,
        DoctorId       int            NOT NULL CONSTRAINT FK_EmrAdmissionAdvice_Doctor REFERENCES opd.Doctor (DoctorId),
        DepartmentId   int            NOT NULL CONSTRAINT FK_EmrAdmissionAdvice_Department REFERENCES core.Department (DepartmentId),
        Urgency        varchar(10)    NOT NULL CONSTRAINT DF_EmrAdmissionAdvice_Urgency DEFAULT ('ROUTINE'),   -- ROUTINE, URGENT
        WardClassCode  varchar(20)    NULL,                        -- e.g. ICU when the doctor wants critical care
        Diagnosis      nvarchar(300)  NULL,
        ExpectedDays   int            NULL,
        Notes          nvarchar(300)  NULL,
        Status         varchar(10)    NOT NULL CONSTRAINT DF_EmrAdmissionAdvice_Status DEFAULT ('OPEN'),     -- OPEN, ADMITTED, CANCELLED
        AdmissionId    bigint         NULL,
        CancelReason   nvarchar(200)  NULL,
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_EmrAdmissionAdvice_At DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL,
        CONSTRAINT CK_EmrAdmissionAdvice CHECK (Urgency IN ('ROUTINE', 'URGENT') AND Status IN ('OPEN', 'ADMITTED', 'CANCELLED'))
    );
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_EmrAdmissionAdvice_Open')
    CREATE INDEX IX_EmrAdmissionAdvice_Open ON emr.AdmissionAdvice (FacilityId, Status, CreatedAt DESC);
GO

/* ---------------- lists */
MERGE core.LookupType AS t
USING (VALUES ('ADMISSION_TYPE', N'Admission types'), ('ADMISSION_SOURCE', N'Where admissions come from')) AS s (TypeCode, Name)
ON t.TypeCode = s.TypeCode
WHEN NOT MATCHED THEN INSERT (TypeCode, Name) VALUES (s.TypeCode, s.Name);

MERGE core.LookupValue AS t
USING (VALUES
    ('ADMISSION_TYPE', 'PLANNED', N'Planned', 10),
    ('ADMISSION_TYPE', 'EMERGENCY', N'Emergency', 20),
    ('ADMISSION_TYPE', 'DAYCARE', N'Day care', 30),
    ('ADMISSION_TYPE', 'TRANSFER_IN', N'Transfer from another hospital', 40),
    ('ADMISSION_SOURCE', 'OPD', N'OPD', 10),
    ('ADMISSION_SOURCE', 'EMERGENCY', N'Emergency department', 20),
    ('ADMISSION_SOURCE', 'DIRECT', N'Direct (consultant''s instruction)', 30),
    ('ADMISSION_SOURCE', 'REFERRAL', N'Referred by another hospital or doctor', 40)
) AS s (TypeCode, Code, Name, SortOrder)
ON t.TypeCode = s.TypeCode AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, CreatedBy) VALUES (s.TypeCode, s.Code, s.Name, s.SortOrder, 'change-030');
GO

/* ---------------- permission */
MERGE sec.Permission AS t
USING (VALUES ('ipd.admit', 'IPD', N'Admit patients, take deposits, cancel an admission made in error', 20)) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode FROM sec.Role r JOIN sec.Permission p ON r.Code = 'ADMIN' AND p.PermissionCode = 'ipd.admit'
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO

PRINT 'Change 030 done: admissions, deposits and admission advice.';
GO
