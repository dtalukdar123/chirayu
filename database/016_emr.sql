/* =====================================================================
   Change 016: Doctor workbench (OPD consultation, prescription, orders,
   referrals, medical certificates).
   Run once against the HMIS database after 015. Safe to run again.

   New schema emr:
   - emr.Frequency         dosing frequencies (OD, BD, TDS ...) with doses per day, for the quantity
   - emr.Drug              drug list (formulary) the prescription picks from
   - emr.IcdCode           ICD-10 codes for diagnoses (a starter list; more can be added)
   - emr.PatientClinical   allergies and long-term conditions, kept with the patient
   - emr.Encounter         one consultation note per OPD visit (draft, then final)
   - emr.EncounterDiagnosis / EncounterMedicine / EncounterOrder / Referral
   - emr.Certificate       medical certificates (sick leave, fitness, attendance)
   - emr.Template          a doctor's saved notes, medicines and orders, reused with one click
   bill.BillLine gains OrderId: an order the doctor placed is billed at the OP bill counter.
   Lists: MED_FORM, MED_ROUTE, MED_INSTR.
   Permissions: emr.view, emr.write, emr.masters.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF SCHEMA_ID('emr') IS NULL EXEC('CREATE SCHEMA emr');
GO

/* ---------------- lists */
MERGE core.LookupType AS t
USING (VALUES ('MED_FORM', N'Medicine forms'), ('MED_ROUTE', N'Medicine routes'), ('MED_INSTR', N'Medicine instructions')) AS s (TypeCode, Name)
ON t.TypeCode = s.TypeCode
WHEN NOT MATCHED THEN INSERT (TypeCode, Name, IsSystem) VALUES (s.TypeCode, s.Name, 1);

MERGE core.LookupValue AS t
USING (VALUES
    ('MED_FORM', 'TAB', N'Tablet', 10), ('MED_FORM', 'CAP', N'Capsule', 20), ('MED_FORM', 'SYP', N'Syrup', 30),
    ('MED_FORM', 'SUSP', N'Suspension', 40), ('MED_FORM', 'DROP', N'Drops', 50), ('MED_FORM', 'INJ', N'Injection', 60),
    ('MED_FORM', 'INH', N'Inhaler', 70), ('MED_FORM', 'OINT', N'Ointment', 80), ('MED_FORM', 'CREAM', N'Cream', 90),
    ('MED_FORM', 'GEL', N'Gel', 100), ('MED_FORM', 'LOTION', N'Lotion', 110), ('MED_FORM', 'SPRAY', N'Spray', 120),
    ('MED_FORM', 'SACHET', N'Sachet', 130), ('MED_FORM', 'SOLN', N'Solution', 140), ('MED_FORM', 'OTHER', N'Other', 190),
    ('MED_ROUTE', 'ORAL', N'Oral', 10), ('MED_ROUTE', 'SL', N'Under the tongue', 20), ('MED_ROUTE', 'IV', N'Intravenous', 30),
    ('MED_ROUTE', 'IM', N'Intramuscular', 40), ('MED_ROUTE', 'SC', N'Subcutaneous', 50), ('MED_ROUTE', 'TOPICAL', N'On the skin', 60),
    ('MED_ROUTE', 'INHAL', N'Inhalation', 70), ('MED_ROUTE', 'NASAL', N'Nasal', 80), ('MED_ROUTE', 'EYE', N'Eye', 90),
    ('MED_ROUTE', 'EAR', N'Ear', 100), ('MED_ROUTE', 'PR', N'Rectal', 110), ('MED_ROUTE', 'PV', N'Vaginal', 120),
    ('MED_INSTR', 'AF', N'After food', 10), ('MED_INSTR', 'BF', N'Before food', 20), ('MED_INSTR', 'ES', N'Empty stomach', 30),
    ('MED_INSTR', 'BB', N'Before breakfast', 40), ('MED_INSTR', 'WM', N'With meals', 50), ('MED_INSTR', 'HS', N'At bedtime', 60),
    ('MED_INSTR', 'APPLY', N'Apply a thin layer', 70), ('MED_INSTR', 'GARGLE', N'Gargle and spit', 80), ('MED_INSTR', 'SHAKE', N'Shake well before use', 90),
    ('MED_INSTR', 'AS_DIR', N'As directed', 100)
) AS s (TypeCode, Code, Name, SortOrder)
ON t.TypeCode = s.TypeCode AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, IsActive, CreatedBy) VALUES (s.TypeCode, s.Code, s.Name, s.SortOrder, 1, 'change-016');
GO

/* ---------------- masters */
IF OBJECT_ID('emr.Frequency') IS NULL
    CREATE TABLE emr.Frequency (
        Code       varchar(20)   NOT NULL CONSTRAINT PK_Frequency PRIMARY KEY,
        Name       nvarchar(60)  NOT NULL,          -- shown on the prescription
        Pattern    varchar(20)   NULL,              -- morning-noon-night, e.g. 1-0-1
        PerDay     decimal(6,3)  NULL,              -- doses per day; NULL = when needed (SOS) or once (STAT)
        SortOrder  int           NOT NULL CONSTRAINT DF_Frequency_Sort DEFAULT (100),
        IsActive   bit           NOT NULL CONSTRAINT DF_Frequency_Active DEFAULT (1)
    );
GO
MERGE emr.Frequency AS t
USING (VALUES
    ('OD',     N'Once a day',            '1-0-0',   1.000, 10),
    ('BD',     N'Twice a day',           '1-0-1',   2.000, 20),
    ('TDS',    N'Three times a day',     '1-1-1',   3.000, 30),
    ('QID',    N'Four times a day',      '1-1-1-1', 4.000, 40),
    ('HS',     N'At bedtime',            '0-0-1',   1.000, 50),
    ('Q4H',    N'Every 4 hours',         NULL,      6.000, 60),
    ('Q6H',    N'Every 6 hours',         NULL,      4.000, 70),
    ('Q8H',    N'Every 8 hours',         NULL,      3.000, 80),
    ('ALT',    N'Alternate days',        NULL,      0.500, 90),
    ('WEEKLY', N'Once a week',           NULL,      0.143, 100),
    ('SOS',    N'When needed (SOS)',     NULL,      NULL,  110),
    ('STAT',   N'Once, immediately',     NULL,      NULL,  120)
) AS s (Code, Name, Pattern, PerDay, SortOrder)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, Name, Pattern, PerDay, SortOrder) VALUES (s.Code, s.Name, s.Pattern, s.PerDay, s.SortOrder);
GO

IF OBJECT_ID('emr.Drug') IS NULL
BEGIN
    CREATE TABLE emr.Drug (
        DrugId             int IDENTITY(1,1) NOT NULL CONSTRAINT PK_Drug PRIMARY KEY,
        Code               varchar(20)   NOT NULL CONSTRAINT UQ_Drug_Code UNIQUE,       -- DRG00001, made by the system
        Name               nvarchar(150) NOT NULL CONSTRAINT UQ_Drug_Name UNIQUE,       -- as written on the prescription
        Generic            nvarchar(250) NULL,
        FormCode           varchar(20)   NULL,      -- MED_FORM
        Strength           nvarchar(60)  NULL,
        DefaultDose        nvarchar(40)  NULL,      -- e.g. 1 tab, 5 ml
        DefaultFrequency   varchar(20)   NULL CONSTRAINT FK_Drug_Frequency REFERENCES emr.Frequency (Code),
        DefaultRoute       varchar(20)   NULL,      -- MED_ROUTE
        DefaultDays        smallint      NULL,
        DefaultInstruction varchar(20)   NULL,      -- MED_INSTR
        IsActive           bit           NOT NULL CONSTRAINT DF_Drug_Active DEFAULT (1),
        CreatedAt          datetime2(3)  NOT NULL CONSTRAINT DF_Drug_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy          varchar(50)   NOT NULL,
        UpdatedAt          datetime2(3)  NULL,
        UpdatedBy          varchar(50)   NULL,
        CONSTRAINT CK_Drug_Days CHECK (DefaultDays IS NULL OR DefaultDays BETWEEN 1 AND 365)
    );
END
GO

IF OBJECT_ID('emr.IcdCode') IS NULL
    CREATE TABLE emr.IcdCode (
        Code         varchar(10)   NOT NULL CONSTRAINT PK_IcdCode PRIMARY KEY,
        Description  nvarchar(250) NOT NULL,
        IsActive     bit           NOT NULL CONSTRAINT DF_IcdCode_Active DEFAULT (1)
    );
GO

IF OBJECT_ID('emr.PatientClinical') IS NULL
    CREATE TABLE emr.PatientClinical (
        PatientId          bigint         NOT NULL CONSTRAINT PK_PatientClinical PRIMARY KEY CONSTRAINT FK_PatientClinical_Patient REFERENCES pat.Patient (PatientId),
        Allergies          nvarchar(500)  NULL,   -- "NKDA" = no known drug allergy
        ChronicConditions  nvarchar(500)  NULL,
        UpdatedAt          datetime2(3)   NOT NULL CONSTRAINT DF_PatientClinical_At DEFAULT (sysutcdatetime()),
        UpdatedBy          varchar(50)    NOT NULL
    );
GO

/* ---------------- consultation */
IF OBJECT_ID('emr.Encounter') IS NULL
BEGIN
    CREATE TABLE emr.Encounter (
        EncounterId      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_Encounter PRIMARY KEY,
        VisitId          bigint         NOT NULL CONSTRAINT UQ_Encounter_Visit UNIQUE CONSTRAINT FK_Encounter_Visit REFERENCES opd.Visit (VisitId),
        PatientId        bigint         NOT NULL CONSTRAINT FK_Encounter_Patient REFERENCES pat.Patient (PatientId),
        DoctorId         int            NOT NULL CONSTRAINT FK_Encounter_Doctor REFERENCES opd.Doctor (DoctorId),
        FacilityId       int            NOT NULL CONSTRAINT FK_Encounter_Facility REFERENCES core.Facility (FacilityId),
        Status           varchar(10)    NOT NULL CONSTRAINT DF_Encounter_Status DEFAULT ('DRAFT'),
        Complaints       nvarchar(2000) NULL,
        History          nvarchar(4000) NULL,
        Examination      nvarchar(4000) NULL,
        Impression       nvarchar(2000) NULL,
        ClinicalNotes    nvarchar(4000) NULL,
        Advice           nvarchar(2000) NULL,     -- printed for the patient
        TempF            decimal(4,1)   NULL,
        Pulse            smallint       NULL,
        RespRate         smallint       NULL,
        BpSystolic       smallint       NULL,
        BpDiastolic      smallint       NULL,
        SpO2             smallint       NULL,
        WeightKg         decimal(5,1)   NULL,
        HeightCm         decimal(5,1)   NULL,
        FollowUpDays     smallint       NULL,
        FollowUpDate     date           NULL,
        FollowUpNote     nvarchar(200)  NULL,
        AmendCount       smallint       NOT NULL CONSTRAINT DF_Encounter_Amend DEFAULT (0),
        RowVer           rowversion     NOT NULL,
        CreatedAt        datetime2(3)   NOT NULL CONSTRAINT DF_Encounter_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy        varchar(50)    NOT NULL,
        UpdatedAt        datetime2(3)   NULL,
        UpdatedBy        varchar(50)    NULL,
        FinalisedAt      datetime2(3)   NULL,
        FinalisedBy      varchar(50)    NULL,
        CONSTRAINT CK_Encounter_Status CHECK (Status IN ('DRAFT', 'FINAL')),
        CONSTRAINT CK_Encounter_Vitals CHECK ((TempF IS NULL OR TempF BETWEEN 90 AND 110) AND (Pulse IS NULL OR Pulse BETWEEN 20 AND 250)
            AND (RespRate IS NULL OR RespRate BETWEEN 4 AND 80) AND (BpSystolic IS NULL OR BpSystolic BETWEEN 50 AND 260)
            AND (BpDiastolic IS NULL OR BpDiastolic BETWEEN 30 AND 160) AND (SpO2 IS NULL OR SpO2 BETWEEN 50 AND 100)
            AND (WeightKg IS NULL OR WeightKg BETWEEN 0.3 AND 350) AND (HeightCm IS NULL OR HeightCm BETWEEN 25 AND 250)),
        CONSTRAINT CK_Encounter_FollowUp CHECK (FollowUpDays IS NULL OR FollowUpDays BETWEEN 1 AND 365)
    );
    CREATE INDEX IX_Encounter_Patient ON emr.Encounter (PatientId, CreatedAt DESC);
END
GO

IF OBJECT_ID('emr.EncounterDiagnosis') IS NULL
    CREATE TABLE emr.EncounterDiagnosis (
        EncounterId  bigint        NOT NULL CONSTRAINT FK_EncDiag_Encounter REFERENCES emr.Encounter (EncounterId),
        [LineNo]     smallint      NOT NULL,
        IcdCode      varchar(10)   NULL,
        Description  nvarchar(250) NOT NULL,
        Kind         varchar(12)   NOT NULL CONSTRAINT DF_EncDiag_Kind DEFAULT ('PROVISIONAL'),
        Remarks      nvarchar(200) NULL,
        CONSTRAINT PK_EncounterDiagnosis PRIMARY KEY (EncounterId, [LineNo]),
        CONSTRAINT CK_EncDiag_Kind CHECK (Kind IN ('PROVISIONAL', 'FINAL'))
    );
GO

IF OBJECT_ID('emr.EncounterMedicine') IS NULL
    CREATE TABLE emr.EncounterMedicine (
        EncounterId     bigint        NOT NULL CONSTRAINT FK_EncMed_Encounter REFERENCES emr.Encounter (EncounterId),
        [LineNo]        smallint      NOT NULL,
        DrugId          int           NULL CONSTRAINT FK_EncMed_Drug REFERENCES emr.Drug (DrugId),
        DrugName        nvarchar(150) NOT NULL,
        Generic         nvarchar(250) NULL,
        Dose            nvarchar(40)  NULL,
        FrequencyCode   varchar(20)   NULL CONSTRAINT FK_EncMed_Frequency REFERENCES emr.Frequency (Code),
        RouteCode       varchar(20)   NULL,
        Days            smallint      NULL,
        Qty             decimal(8,2)  NULL,
        InstructionCode varchar(20)   NULL,
        Remarks         nvarchar(200) NULL,
        CONSTRAINT PK_EncounterMedicine PRIMARY KEY (EncounterId, [LineNo]),
        CONSTRAINT CK_EncMed_Days CHECK (Days IS NULL OR Days BETWEEN 1 AND 365),
        CONSTRAINT CK_EncMed_Qty CHECK (Qty IS NULL OR Qty BETWEEN 0 AND 9999)
    );
GO

IF OBJECT_ID('emr.EncounterOrder') IS NULL
BEGIN
    CREATE TABLE emr.EncounterOrder (
        OrderId      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_EncounterOrder PRIMARY KEY,
        EncounterId  bigint        NOT NULL CONSTRAINT FK_EncOrder_Encounter REFERENCES emr.Encounter (EncounterId),
        PatientId    bigint        NOT NULL CONSTRAINT FK_EncOrder_Patient REFERENCES pat.Patient (PatientId),
        ServiceId    int           NOT NULL CONSTRAINT FK_EncOrder_Service REFERENCES bill.Service (ServiceId),
        ServiceName  nvarchar(150) NOT NULL,
        GroupCode    varchar(20)   NOT NULL,
        Qty          smallint      NOT NULL CONSTRAINT DF_EncOrder_Qty DEFAULT (1),
        Priority     varchar(10)   NOT NULL CONSTRAINT DF_EncOrder_Priority DEFAULT ('ROUTINE'),
        Remarks      nvarchar(200) NULL,
        Status       varchar(10)   NOT NULL CONSTRAINT DF_EncOrder_Status DEFAULT ('ORDERED'),
        BillId       bigint        NULL CONSTRAINT FK_EncOrder_Bill REFERENCES bill.Bill (BillId),
        OrderedAt    datetime2(3)  NOT NULL CONSTRAINT DF_EncOrder_At DEFAULT (sysutcdatetime()),
        OrderedBy    varchar(50)   NOT NULL,
        CancelledAt  datetime2(3)  NULL,
        CancelledBy  varchar(50)   NULL,
        CONSTRAINT CK_EncOrder_Status CHECK (Status IN ('ORDERED', 'BILLED', 'CANCELLED')),
        CONSTRAINT CK_EncOrder_Priority CHECK (Priority IN ('ROUTINE', 'URGENT')),
        CONSTRAINT CK_EncOrder_Qty CHECK (Qty BETWEEN 1 AND 99)
    );
    CREATE INDEX IX_EncOrder_Pending ON emr.EncounterOrder (PatientId, Status) INCLUDE (ServiceId, OrderedAt);
END
GO

IF OBJECT_ID('emr.Referral') IS NULL
BEGIN
    CREATE TABLE emr.Referral (
        ReferralId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_Referral PRIMARY KEY,
        EncounterId    bigint        NOT NULL CONSTRAINT FK_Referral_Encounter REFERENCES emr.Encounter (EncounterId),
        PatientId      bigint        NOT NULL CONSTRAINT FK_Referral_Patient REFERENCES pat.Patient (PatientId),
        FromDoctorId   int           NOT NULL CONSTRAINT FK_Referral_From REFERENCES opd.Doctor (DoctorId),
        ToDepartmentId int           NULL CONSTRAINT FK_Referral_Department REFERENCES core.Department (DepartmentId),
        ToDoctorId     int           NULL CONSTRAINT FK_Referral_To REFERENCES opd.Doctor (DoctorId),
        ExternalTo     nvarchar(150) NULL,          -- another hospital or doctor outside
        Priority       varchar(10)   NOT NULL CONSTRAINT DF_Referral_Priority DEFAULT ('ROUTINE'),
        Reason         nvarchar(500) NOT NULL,
        Status         varchar(10)   NOT NULL CONSTRAINT DF_Referral_Status DEFAULT ('OPEN'),
        SeenVisitId    bigint        NULL CONSTRAINT FK_Referral_SeenVisit REFERENCES opd.Visit (VisitId),
        CreatedAt      datetime2(3)  NOT NULL CONSTRAINT DF_Referral_At DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)   NOT NULL,
        CONSTRAINT CK_Referral_Status CHECK (Status IN ('OPEN', 'SEEN', 'CANCELLED')),
        CONSTRAINT CK_Referral_Priority CHECK (Priority IN ('ROUTINE', 'URGENT')),
        CONSTRAINT CK_Referral_Target CHECK (ToDepartmentId IS NOT NULL OR ToDoctorId IS NOT NULL OR ExternalTo IS NOT NULL)
    );
    CREATE INDEX IX_Referral_Open ON emr.Referral (Status, ToDoctorId, ToDepartmentId);
END
GO

IF OBJECT_ID('emr.Certificate') IS NULL
    CREATE TABLE emr.Certificate (
        CertificateId  bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_Certificate PRIMARY KEY,
        CertNo         varchar(30)    NOT NULL CONSTRAINT UQ_Certificate_No UNIQUE,   -- MC/25-26/000001
        FacilityId     int            NOT NULL CONSTRAINT FK_Certificate_Facility REFERENCES core.Facility (FacilityId),
        PatientId      bigint         NOT NULL CONSTRAINT FK_Certificate_Patient REFERENCES pat.Patient (PatientId),
        EncounterId    bigint         NULL CONSTRAINT FK_Certificate_Encounter REFERENCES emr.Encounter (EncounterId),
        DoctorId       int            NOT NULL CONSTRAINT FK_Certificate_Doctor REFERENCES opd.Doctor (DoctorId),
        Kind           varchar(10)    NOT NULL,
        FromDate       date           NULL,
        ToDate         date           NULL,
        Diagnosis      nvarchar(300)  NULL,
        Remarks        nvarchar(1000) NULL,
        Status         varchar(10)    NOT NULL CONSTRAINT DF_Certificate_Status DEFAULT ('ISSUED'),
        CancelReason   nvarchar(200)  NULL,
        IssuedAt       datetime2(3)   NOT NULL CONSTRAINT DF_Certificate_At DEFAULT (sysutcdatetime()),
        IssuedBy       varchar(50)    NOT NULL,
        CONSTRAINT CK_Certificate_Kind CHECK (Kind IN ('SICK', 'FITNESS', 'ATTEND', 'GENERAL')),
        CONSTRAINT CK_Certificate_Status CHECK (Status IN ('ISSUED', 'CANCELLED')),
        CONSTRAINT CK_Certificate_Dates CHECK (ToDate IS NULL OR FromDate IS NULL OR ToDate >= FromDate)
    );
GO

IF OBJECT_ID('emr.Template') IS NULL
    CREATE TABLE emr.Template (
        TemplateId   int IDENTITY(1,1) NOT NULL CONSTRAINT PK_Template PRIMARY KEY,
        DoctorId     int            NULL CONSTRAINT FK_Template_Doctor REFERENCES opd.Doctor (DoctorId),   -- NULL = shared with every doctor
        Name         nvarchar(80)   NOT NULL,
        ContentJson  nvarchar(max)  NOT NULL CONSTRAINT CK_Template_Json CHECK (ISJSON(ContentJson) = 1),
        IsActive     bit            NOT NULL CONSTRAINT DF_Template_Active DEFAULT (1),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_Template_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        UpdatedAt    datetime2(3)   NULL,
        UpdatedBy    varchar(50)    NULL
    );
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_Template_Name')
    CREATE UNIQUE INDEX UX_Template_Name ON emr.Template (DoctorId, Name) WHERE IsActive = 1;
GO

/* ---------------- billing link */
IF COL_LENGTH('bill.BillLine', 'OrderId') IS NULL
    ALTER TABLE bill.BillLine ADD OrderId bigint NULL CONSTRAINT FK_BillLine_Order REFERENCES emr.EncounterOrder (OrderId);
GO

/* ---------------- permissions */
MERGE sec.Permission AS t
USING (VALUES
    ('emr.view',    'EMR', N'See consultation notes and the patient''s clinical history', 10),
    ('emr.write',   'EMR', N'Write consultation notes, prescriptions, orders, referrals and certificates', 20),
    ('emr.masters', 'EMR', N'Edit the drug list and shared templates', 30)
) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode FROM sec.Role r JOIN sec.Permission p ON p.ModuleCode = 'EMR'
 WHERE (r.Code = 'ADMIN'
    OR (r.Code = 'DOCTOR' AND p.PermissionCode IN ('emr.view', 'emr.write'))
    OR (r.Code = 'NURSE' AND p.PermissionCode = 'emr.view'))
   AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO

/* ---------------- starter ICD-10 list (common OPD diagnoses) */
MERGE emr.IcdCode AS t
USING (VALUES
    ('A01.0', N'Typhoid fever'), ('A09', N'Infectious gastroenteritis and colitis, unspecified'), ('A15.0', N'Tuberculosis of lung'),
    ('A90', N'Dengue fever [classical dengue]'), ('B01.9', N'Varicella without complication'), ('B34.9', N'Viral infection, unspecified'),
    ('B35.4', N'Tinea corporis'), ('B37.0', N'Candidal stomatitis'), ('B54', N'Unspecified malaria'), ('B82.9', N'Intestinal parasitism, unspecified'),
    ('B86', N'Scabies'), ('D50.9', N'Iron deficiency anaemia, unspecified'), ('D64.9', N'Anaemia, unspecified'),
    ('E03.9', N'Hypothyroidism, unspecified'), ('E05.9', N'Thyrotoxicosis, unspecified'), ('E10.9', N'Type 1 diabetes mellitus without complications'),
    ('E11.9', N'Type 2 diabetes mellitus without complications'), ('E28.2', N'Polycystic ovarian syndrome'), ('E55.9', N'Vitamin D deficiency, unspecified'),
    ('E66.9', N'Obesity, unspecified'), ('E78.5', N'Hyperlipidaemia, unspecified'), ('E86', N'Volume depletion (dehydration)'),
    ('F32.9', N'Depressive episode, unspecified'), ('F41.1', N'Generalized anxiety disorder'), ('F41.9', N'Anxiety disorder, unspecified'),
    ('G40.9', N'Epilepsy, unspecified'), ('G43.9', N'Migraine, unspecified'), ('G44.2', N'Tension-type headache'),
    ('G47.0', N'Insomnia (disorders of initiating and maintaining sleep)'), ('G56.0', N'Carpal tunnel syndrome'),
    ('H10.9', N'Conjunctivitis, unspecified'), ('H25.9', N'Senile cataract, unspecified'), ('H52.1', N'Myopia'), ('H60.9', N'Otitis externa, unspecified'),
    ('H61.2', N'Impacted cerumen'), ('H66.9', N'Otitis media, unspecified'), ('I10', N'Essential (primary) hypertension'),
    ('I20.9', N'Angina pectoris, unspecified'), ('I21.9', N'Acute myocardial infarction, unspecified'), ('I25.1', N'Atherosclerotic heart disease'),
    ('I48', N'Atrial fibrillation and flutter'), ('I50.9', N'Heart failure, unspecified'), ('I63.9', N'Cerebral infarction, unspecified'),
    ('I83.9', N'Varicose veins of lower extremities without ulcer or inflammation'), ('J00', N'Acute nasopharyngitis [common cold]'),
    ('J01.9', N'Acute sinusitis, unspecified'), ('J02.9', N'Acute pharyngitis, unspecified'), ('J03.9', N'Acute tonsillitis, unspecified'),
    ('J06.9', N'Acute upper respiratory infection, unspecified'), ('J18.9', N'Pneumonia, unspecified'), ('J20.9', N'Acute bronchitis, unspecified'),
    ('J30.4', N'Allergic rhinitis, unspecified'), ('J44.9', N'Chronic obstructive pulmonary disease, unspecified'), ('J45.9', N'Asthma, unspecified'),
    ('K02.9', N'Dental caries, unspecified'), ('K05.1', N'Chronic gingivitis'), ('K21.9', N'Gastro-oesophageal reflux disease without oesophagitis'),
    ('K29.7', N'Gastritis, unspecified'), ('K30', N'Dyspepsia'), ('K37', N'Unspecified appendicitis'),
    ('K40.9', N'Inguinal hernia, without obstruction or gangrene'), ('K52.9', N'Noninfective gastroenteritis and colitis, unspecified'),
    ('K58.9', N'Irritable bowel syndrome without diarrhoea'), ('K59.0', N'Constipation'), ('K64.9', N'Haemorrhoids, unspecified'),
    ('K80.2', N'Calculus of gallbladder without cholecystitis'), ('L02.9', N'Cutaneous abscess, furuncle and carbuncle, unspecified'),
    ('L03.9', N'Cellulitis, unspecified'), ('L20.9', N'Atopic dermatitis, unspecified'), ('L23.9', N'Allergic contact dermatitis, unspecified cause'),
    ('L30.9', N'Dermatitis, unspecified'), ('L40.9', N'Psoriasis, unspecified'), ('L50.9', N'Urticaria, unspecified'), ('L70.0', N'Acne vulgaris'),
    ('M06.9', N'Rheumatoid arthritis, unspecified'), ('M10.9', N'Gout, unspecified'), ('M17.9', N'Gonarthrosis (knee osteoarthritis), unspecified'),
    ('M54.2', N'Cervicalgia (neck pain)'), ('M54.5', N'Low back pain'), ('M75.0', N'Adhesive capsulitis of shoulder'), ('M79.1', N'Myalgia'),
    ('M81.9', N'Osteoporosis, unspecified'), ('N18.9', N'Chronic kidney disease, unspecified'), ('N20.0', N'Calculus of kidney'),
    ('N39.0', N'Urinary tract infection, site not specified'), ('N40', N'Hyperplasia of prostate'), ('N76.0', N'Acute vaginitis'),
    ('N92.0', N'Excessive and frequent menstruation with regular cycle'), ('N94.6', N'Dysmenorrhoea, unspecified'), ('N97.9', N'Female infertility, unspecified'),
    ('O21.0', N'Mild hyperemesis gravidarum'), ('R05', N'Cough'), ('R06.0', N'Dyspnoea'), ('R07.4', N'Chest pain, unspecified'),
    ('R10.4', N'Other and unspecified abdominal pain'), ('R11', N'Nausea and vomiting'), ('R19.7', N'Diarrhoea, unspecified'), ('R42', N'Dizziness and giddiness'),
    ('R50.9', N'Fever, unspecified'), ('R51', N'Headache'), ('R53', N'Malaise and fatigue'), ('R63.4', N'Abnormal weight loss'),
    ('S06.0', N'Concussion'), ('S52.5', N'Fracture of lower end of radius'), ('S61.9', N'Open wound of wrist and hand, part unspecified'),
    ('S93.4', N'Sprain and strain of ankle'), ('T14.9', N'Injury, unspecified'), ('T63.0', N'Toxic effect of snake venom'), ('T78.4', N'Allergy, unspecified'),
    ('U07.1', N'COVID-19, virus identified'), ('Z00.0', N'General medical examination'), ('Z02.7', N'Issue of medical certificate'),
    ('Z09.9', N'Follow-up examination after unspecified treatment'), ('Z20.3', N'Contact with and exposure to rabies'),
    ('Z23.5', N'Need for immunization against tetanus alone'), ('Z30.0', N'General counselling and advice on contraception'),
    ('Z34.9', N'Supervision of normal pregnancy, unspecified'), ('Z71.3', N'Dietary counselling and surveillance'), ('Z76.0', N'Issue of repeat prescription')
) AS s (Code, Description)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, Description) VALUES (s.Code, s.Description);
GO

/* ---------------- starter drug list (edit it in Masters and Access › Clinical › Drug list) */
DECLARE @d TABLE (Name nvarchar(150), Generic nvarchar(250), Form varchar(20), Strength nvarchar(60), Dose nvarchar(40), Freq varchar(20), Route varchar(20), Days smallint, Instr varchar(20), Sort int IDENTITY(1,1));
INSERT @d (Name, Generic, Form, Strength, Dose, Freq, Route, Days, Instr) VALUES
 (N'Paracetamol 500 mg', N'Paracetamol', 'TAB', N'500 mg', N'1 tab', 'TDS', 'ORAL', 3, 'AF'),
 (N'Paracetamol 650 mg', N'Paracetamol', 'TAB', N'650 mg', N'1 tab', 'TDS', 'ORAL', 3, 'AF'),
 (N'Paracetamol syrup 120 mg/5 ml', N'Paracetamol', 'SYP', N'120 mg/5 ml', N'5 ml', 'TDS', 'ORAL', 3, 'AF'),
 (N'Ibuprofen 400 mg', N'Ibuprofen', 'TAB', N'400 mg', N'1 tab', 'TDS', 'ORAL', 3, 'AF'),
 (N'Diclofenac 50 mg', N'Diclofenac sodium', 'TAB', N'50 mg', N'1 tab', 'BD', 'ORAL', 3, 'AF'),
 (N'Aceclofenac 100 mg + Paracetamol 325 mg', N'Aceclofenac + Paracetamol', 'TAB', N'100/325 mg', N'1 tab', 'BD', 'ORAL', 5, 'AF'),
 (N'Mefenamic acid 500 mg', N'Mefenamic acid', 'TAB', N'500 mg', N'1 tab', 'TDS', 'ORAL', 3, 'AF'),
 (N'Diclofenac gel 1%', N'Diclofenac diethylamine', 'GEL', N'1%', N'Apply', 'TDS', 'TOPICAL', 7, 'APPLY'),
 (N'Cetirizine 10 mg', N'Cetirizine', 'TAB', N'10 mg', N'1 tab', 'HS', 'ORAL', 5, 'HS'),
 (N'Levocetirizine 5 mg', N'Levocetirizine', 'TAB', N'5 mg', N'1 tab', 'HS', 'ORAL', 5, 'HS'),
 (N'Montelukast 10 mg + Levocetirizine 5 mg', N'Montelukast + Levocetirizine', 'TAB', N'10/5 mg', N'1 tab', 'HS', 'ORAL', 10, 'HS'),
 (N'Fexofenadine 120 mg', N'Fexofenadine', 'TAB', N'120 mg', N'1 tab', 'OD', 'ORAL', 5, NULL),
 (N'Amoxicillin 500 mg', N'Amoxicillin', 'CAP', N'500 mg', N'1 cap', 'TDS', 'ORAL', 5, 'AF'),
 (N'Amoxicillin + Clavulanic acid 625 mg', N'Amoxicillin + Clavulanic acid', 'TAB', N'500/125 mg', N'1 tab', 'BD', 'ORAL', 5, 'AF'),
 (N'Azithromycin 500 mg', N'Azithromycin', 'TAB', N'500 mg', N'1 tab', 'OD', 'ORAL', 3, NULL),
 (N'Cefixime 200 mg', N'Cefixime', 'TAB', N'200 mg', N'1 tab', 'BD', 'ORAL', 5, 'AF'),
 (N'Cefuroxime 500 mg', N'Cefuroxime axetil', 'TAB', N'500 mg', N'1 tab', 'BD', 'ORAL', 5, 'AF'),
 (N'Ciprofloxacin 500 mg', N'Ciprofloxacin', 'TAB', N'500 mg', N'1 tab', 'BD', 'ORAL', 5, 'AF'),
 (N'Ofloxacin 200 mg + Ornidazole 500 mg', N'Ofloxacin + Ornidazole', 'TAB', N'200/500 mg', N'1 tab', 'BD', 'ORAL', 5, 'AF'),
 (N'Doxycycline 100 mg', N'Doxycycline', 'CAP', N'100 mg', N'1 cap', 'BD', 'ORAL', 7, 'AF'),
 (N'Metronidazole 400 mg', N'Metronidazole', 'TAB', N'400 mg', N'1 tab', 'TDS', 'ORAL', 5, 'AF'),
 (N'Nitrofurantoin 100 mg', N'Nitrofurantoin', 'CAP', N'100 mg', N'1 cap', 'BD', 'ORAL', 5, 'AF'),
 (N'Fluconazole 150 mg', N'Fluconazole', 'TAB', N'150 mg', N'1 tab', 'WEEKLY', 'ORAL', 14, NULL),
 (N'Albendazole 400 mg', N'Albendazole', 'TAB', N'400 mg', N'1 tab', 'STAT', 'ORAL', 1, 'HS'),
 (N'Pantoprazole 40 mg', N'Pantoprazole', 'TAB', N'40 mg', N'1 tab', 'OD', 'ORAL', 14, 'BB'),
 (N'Omeprazole 20 mg', N'Omeprazole', 'CAP', N'20 mg', N'1 cap', 'OD', 'ORAL', 14, 'BB'),
 (N'Rabeprazole 20 mg + Domperidone 30 mg SR', N'Rabeprazole + Domperidone', 'CAP', N'20/30 mg', N'1 cap', 'OD', 'ORAL', 14, 'BB'),
 (N'Domperidone 10 mg', N'Domperidone', 'TAB', N'10 mg', N'1 tab', 'TDS', 'ORAL', 5, 'BF'),
 (N'Ondansetron 4 mg', N'Ondansetron', 'TAB', N'4 mg', N'1 tab', 'SOS', 'ORAL', 3, NULL),
 (N'Drotaverine 80 mg', N'Drotaverine', 'TAB', N'80 mg', N'1 tab', 'SOS', 'ORAL', 3, NULL),
 (N'Dicyclomine 20 mg', N'Dicyclomine', 'TAB', N'20 mg', N'1 tab', 'SOS', 'ORAL', 3, NULL),
 (N'Oral rehydration salts', N'ORS (WHO formula)', 'SACHET', N'21.8 g', N'1 sachet in 1 litre water', 'SOS', 'ORAL', 3, 'AS_DIR'),
 (N'Racecadotril 100 mg', N'Racecadotril', 'CAP', N'100 mg', N'1 cap', 'TDS', 'ORAL', 3, NULL),
 (N'Lactulose solution', N'Lactulose', 'SOLN', N'10 g/15 ml', N'15 ml', 'HS', 'ORAL', 7, 'HS'),
 (N'Metformin 500 mg', N'Metformin', 'TAB', N'500 mg', N'1 tab', 'BD', 'ORAL', 30, 'AF'),
 (N'Metformin SR 1000 mg', N'Metformin (sustained release)', 'TAB', N'1000 mg', N'1 tab', 'OD', 'ORAL', 30, 'AF'),
 (N'Glimepiride 1 mg', N'Glimepiride', 'TAB', N'1 mg', N'1 tab', 'OD', 'ORAL', 30, 'BB'),
 (N'Sitagliptin 100 mg', N'Sitagliptin', 'TAB', N'100 mg', N'1 tab', 'OD', 'ORAL', 30, NULL),
 (N'Amlodipine 5 mg', N'Amlodipine', 'TAB', N'5 mg', N'1 tab', 'OD', 'ORAL', 30, NULL),
 (N'Telmisartan 40 mg', N'Telmisartan', 'TAB', N'40 mg', N'1 tab', 'OD', 'ORAL', 30, NULL),
 (N'Losartan 50 mg', N'Losartan', 'TAB', N'50 mg', N'1 tab', 'OD', 'ORAL', 30, NULL),
 (N'Atenolol 50 mg', N'Atenolol', 'TAB', N'50 mg', N'1 tab', 'OD', 'ORAL', 30, NULL),
 (N'Metoprolol succinate 25 mg', N'Metoprolol succinate (extended release)', 'TAB', N'25 mg', N'1 tab', 'OD', 'ORAL', 30, NULL),
 (N'Atorvastatin 10 mg', N'Atorvastatin', 'TAB', N'10 mg', N'1 tab', 'HS', 'ORAL', 30, 'HS'),
 (N'Rosuvastatin 10 mg', N'Rosuvastatin', 'TAB', N'10 mg', N'1 tab', 'HS', 'ORAL', 30, 'HS'),
 (N'Aspirin 75 mg', N'Acetylsalicylic acid', 'TAB', N'75 mg', N'1 tab', 'OD', 'ORAL', 30, 'AF'),
 (N'Clopidogrel 75 mg', N'Clopidogrel', 'TAB', N'75 mg', N'1 tab', 'OD', 'ORAL', 30, 'AF'),
 (N'Levothyroxine 50 mcg', N'Levothyroxine sodium', 'TAB', N'50 mcg', N'1 tab', 'OD', 'ORAL', 30, 'ES'),
 (N'Prednisolone 10 mg', N'Prednisolone', 'TAB', N'10 mg', N'1 tab', 'OD', 'ORAL', 5, 'AF'),
 (N'Salbutamol inhaler 100 mcg', N'Salbutamol', 'INH', N'100 mcg/puff', N'2 puffs', 'SOS', 'INHAL', 30, NULL),
 (N'Budesonide + Formoterol inhaler 200/6', N'Budesonide + Formoterol', 'INH', N'200/6 mcg', N'1 puff', 'BD', 'INHAL', 30, NULL),
 (N'Dextromethorphan + Chlorpheniramine syrup', N'Dextromethorphan + Chlorpheniramine', 'SYP', N'10/2 mg per 5 ml', N'10 ml', 'TDS', 'ORAL', 5, NULL),
 (N'Ambroxol syrup 30 mg/5 ml', N'Ambroxol', 'SYP', N'30 mg/5 ml', N'5 ml', 'TDS', 'ORAL', 5, 'AF'),
 (N'Vitamin D3 60000 IU', N'Cholecalciferol', 'CAP', N'60000 IU', N'1 cap', 'WEEKLY', 'ORAL', 56, 'AF'),
 (N'Calcium carbonate 500 mg + Vitamin D3', N'Calcium carbonate + Cholecalciferol', 'TAB', N'500 mg/250 IU', N'1 tab', 'OD', 'ORAL', 30, 'AF'),
 (N'Ferrous ascorbate + Folic acid', N'Ferrous ascorbate + Folic acid', 'TAB', N'100 mg/1.5 mg', N'1 tab', 'OD', 'ORAL', 30, 'AF'),
 (N'Folic acid 5 mg', N'Folic acid', 'TAB', N'5 mg', N'1 tab', 'OD', 'ORAL', 30, NULL),
 (N'Methylcobalamin 1500 mcg', N'Methylcobalamin', 'TAB', N'1500 mcg', N'1 tab', 'OD', 'ORAL', 30, 'AF'),
 (N'Vitamin B complex', N'Vitamin B complex', 'CAP', NULL, N'1 cap', 'OD', 'ORAL', 15, 'AF'),
 (N'Escitalopram 10 mg', N'Escitalopram', 'TAB', N'10 mg', N'1 tab', 'OD', 'ORAL', 30, NULL),
 (N'Amitriptyline 10 mg', N'Amitriptyline', 'TAB', N'10 mg', N'1 tab', 'HS', 'ORAL', 30, 'HS'),
 (N'Pregabalin 75 mg', N'Pregabalin', 'CAP', N'75 mg', N'1 cap', 'HS', 'ORAL', 14, 'HS'),
 (N'Tranexamic acid 500 mg', N'Tranexamic acid', 'TAB', N'500 mg', N'1 tab', 'TDS', 'ORAL', 5, 'AF'),
 (N'Norethisterone 5 mg', N'Norethisterone', 'TAB', N'5 mg', N'1 tab', 'TDS', 'ORAL', 10, NULL),
 (N'Mupirocin ointment 2%', N'Mupirocin', 'OINT', N'2%', N'Apply', 'BD', 'TOPICAL', 7, 'APPLY'),
 (N'Clotrimazole cream 1%', N'Clotrimazole', 'CREAM', N'1%', N'Apply', 'BD', 'TOPICAL', 14, 'APPLY'),
 (N'Betamethasone valerate cream 0.1%', N'Betamethasone valerate', 'CREAM', N'0.1%', N'Apply', 'BD', 'TOPICAL', 7, 'APPLY'),
 (N'Permethrin cream 5%', N'Permethrin', 'CREAM', N'5%', N'Apply neck down', 'STAT', 'TOPICAL', 1, 'AS_DIR'),
 (N'Povidone iodine ointment 5%', N'Povidone iodine', 'OINT', N'5%', N'Apply', 'BD', 'TOPICAL', 7, 'APPLY'),
 (N'Silver sulfadiazine cream 1%', N'Silver sulfadiazine', 'CREAM', N'1%', N'Apply', 'BD', 'TOPICAL', 7, 'APPLY'),
 (N'Ciprofloxacin eye drops 0.3%', N'Ciprofloxacin', 'DROP', N'0.3%', N'1 drop', 'QID', 'EYE', 5, NULL),
 (N'Moxifloxacin eye drops 0.5%', N'Moxifloxacin', 'DROP', N'0.5%', N'1 drop', 'QID', 'EYE', 5, NULL),
 (N'Carboxymethylcellulose eye drops 0.5%', N'Carboxymethylcellulose', 'DROP', N'0.5%', N'1 drop', 'TDS', 'EYE', 30, NULL),
 (N'Saline nasal drops 0.65%', N'Sodium chloride', 'DROP', N'0.65%', N'2 drops', 'TDS', 'NASAL', 5, NULL),
 (N'Xylometazoline nasal spray 0.1%', N'Xylometazoline', 'SPRAY', N'0.1%', N'1 spray', 'BD', 'NASAL', 5, NULL),
 (N'Chlorhexidine mouthwash 0.2%', N'Chlorhexidine gluconate', 'SOLN', N'0.2%', N'10 ml', 'BD', 'ORAL', 7, 'GARGLE'),
 (N'Tetanus toxoid injection', N'Tetanus toxoid', 'INJ', N'0.5 ml', N'0.5 ml', 'STAT', 'IM', 1, NULL);
INSERT emr.Drug (Code, Name, Generic, FormCode, Strength, DefaultDose, DefaultFrequency, DefaultRoute, DefaultDays, DefaultInstruction, CreatedBy)
SELECT 'DRG' + RIGHT('00000' + CAST((SELECT COUNT(*) FROM emr.Drug) + ROW_NUMBER() OVER (ORDER BY d.Sort) AS varchar(10)), 5),
       d.Name, d.Generic, d.Form, d.Strength, d.Dose, d.Freq, d.Route, d.Days, d.Instr, 'change-016'
  FROM @d d WHERE NOT EXISTS (SELECT 1 FROM emr.Drug x WHERE x.Name = d.Name);
GO

PRINT 'Change 016 (doctor workbench) applied.';
