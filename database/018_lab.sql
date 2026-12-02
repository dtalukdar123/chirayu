/* =====================================================================
   Change 018: Laboratory (OPD).
   Run once against the HMIS database after 017. Safe to run again.

   New schema lab:
   - lab.Parameter / lab.ParameterRange  what is measured, its unit and normal ranges (by sex and age), critical limits
   - lab.TestParameter                   the parameters of each lab test (a lab service in the service master)
   - lab.StdPanel / lab.StdPanelItem     standard parameter sets (CBC, LFT, KFT ...) to load into a test
   - lab.LabOrder                        one lab test for a patient: made when the test is billed
   - lab.Sample                          a tube collected from the patient, with its sample number
   - lab.Result                          the value of each parameter
   bill.Service gets SampleTypeCode / ContainerCode filled for the standard tests found by name.
   Permissions: lab.collect, lab.result, lab.verify, lab.masters.  Roles: LAB_TECH, PATHOLOGIST.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF SCHEMA_ID('lab') IS NULL EXEC('CREATE SCHEMA lab');
GO

/* ---------------- masters */
IF OBJECT_ID('lab.Parameter') IS NULL
    CREATE TABLE lab.Parameter (
        ParameterId  int IDENTITY(1,1) NOT NULL CONSTRAINT PK_LabParameter PRIMARY KEY,
        Code         varchar(20)    NOT NULL CONSTRAINT UQ_LabParameter_Code UNIQUE,
        Name         nvarchar(120)  NOT NULL,
        ShortName    nvarchar(30)   NULL,
        Unit         nvarchar(30)   NULL,
        ResultType   varchar(10)    NOT NULL CONSTRAINT DF_LabParameter_Type DEFAULT ('NUMERIC'),   -- NUMERIC, OPTION, TEXT, MEMO
        Decimals     tinyint        NOT NULL CONSTRAINT DF_LabParameter_Dec DEFAULT (0),
        Options      nvarchar(400)  NULL,     -- OPTION: choices separated by |
        NormalText   nvarchar(100)  NULL,     -- OPTION / TEXT: the normal answer (anything else is flagged)
        Method       nvarchar(100)  NULL,
        SortOrder    int            NOT NULL CONSTRAINT DF_LabParameter_Sort DEFAULT (100),
        IsActive     bit            NOT NULL CONSTRAINT DF_LabParameter_Active DEFAULT (1),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_LabParameter_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        UpdatedAt    datetime2(3)   NULL,
        UpdatedBy    varchar(50)    NULL,
        CONSTRAINT CK_LabParameter_Type CHECK (ResultType IN ('NUMERIC', 'OPTION', 'TEXT', 'MEMO') AND Decimals <= 4)
    );
GO

IF OBJECT_ID('lab.ParameterRange') IS NULL
BEGIN
    CREATE TABLE lab.ParameterRange (
        RangeId       int IDENTITY(1,1) NOT NULL CONSTRAINT PK_LabRange PRIMARY KEY,
        ParameterId   int            NOT NULL CONSTRAINT FK_LabRange_Parameter REFERENCES lab.Parameter (ParameterId) ON DELETE CASCADE,
        Sex           char(1)        NOT NULL CONSTRAINT DF_LabRange_Sex DEFAULT ('A'),    -- A all, M, F
        AgeFromDays   int            NOT NULL CONSTRAINT DF_LabRange_From DEFAULT (0),
        AgeToDays     int            NOT NULL CONSTRAINT DF_LabRange_To DEFAULT (54750),  -- 150 years
        Low           decimal(14,4)  NULL,
        High          decimal(14,4)  NULL,
        CriticalLow   decimal(14,4)  NULL,
        CriticalHigh  decimal(14,4)  NULL,
        RangeText     nvarchar(120)  NULL,   -- printed instead of "low - high" when given
        CONSTRAINT CK_LabRange CHECK (Sex IN ('A', 'M', 'F') AND AgeFromDays >= 0 AND AgeToDays >= AgeFromDays AND (Low IS NULL OR High IS NULL OR High >= Low))
    );
    CREATE INDEX IX_LabRange_Parameter ON lab.ParameterRange (ParameterId);
END
GO

IF OBJECT_ID('lab.TestParameter') IS NULL
    CREATE TABLE lab.TestParameter (
        ServiceId    int            NOT NULL CONSTRAINT FK_LabTestParam_Service REFERENCES bill.Service (ServiceId),
        ParameterId  int            NOT NULL CONSTRAINT FK_LabTestParam_Parameter REFERENCES lab.Parameter (ParameterId),
        SortOrder    int            NOT NULL,
        Heading      nvarchar(80)   NULL,      -- printed above this parameter (e.g. Differential leucocyte count)
        IsMandatory  bit            NOT NULL CONSTRAINT DF_LabTestParam_Mand DEFAULT (1),
        CONSTRAINT PK_LabTestParameter PRIMARY KEY (ServiceId, ParameterId)
    );
GO

IF OBJECT_ID('lab.StdPanel') IS NULL
    CREATE TABLE lab.StdPanel (
        Code           varchar(20)   NOT NULL CONSTRAINT PK_LabStdPanel PRIMARY KEY,
        Name           nvarchar(100) NOT NULL,
        SampleTypeCode varchar(20)   NULL,
        ContainerCode  varchar(20)   NULL
    );
IF OBJECT_ID('lab.StdPanelItem') IS NULL
    CREATE TABLE lab.StdPanelItem (
        PanelCode    varchar(20)   NOT NULL CONSTRAINT FK_LabStdItem_Panel REFERENCES lab.StdPanel (Code),
        SortOrder    int           NOT NULL,
        ParamCode    varchar(20)   NOT NULL,
        Heading      nvarchar(80)  NULL,
        CONSTRAINT PK_LabStdPanelItem PRIMARY KEY (PanelCode, SortOrder)
    );
GO

/* ---------------- work */
IF OBJECT_ID('lab.Sample') IS NULL
BEGIN
    CREATE TABLE lab.Sample (
        SampleId        bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_LabSample PRIMARY KEY,
        SampleNo        varchar(20)    NOT NULL CONSTRAINT UQ_LabSample_No UNIQUE,   -- yyMMdd + 4 digits, on the barcode
        FacilityId      int            NOT NULL CONSTRAINT FK_LabSample_Facility REFERENCES core.Facility (FacilityId),
        PatientId       bigint         NOT NULL CONSTRAINT FK_LabSample_Patient REFERENCES pat.Patient (PatientId),
        SampleTypeCode  varchar(20)    NULL,
        ContainerCode   varchar(20)    NULL,
        Priority        varchar(10)    NOT NULL CONSTRAINT DF_LabSample_Priority DEFAULT ('ROUTINE'),
        Status          varchar(10)    NOT NULL CONSTRAINT DF_LabSample_Status DEFAULT ('COLLECTED'),
        CollectedAt     datetime2(3)   NOT NULL CONSTRAINT DF_LabSample_At DEFAULT (sysutcdatetime()),
        CollectedBy     varchar(50)    NOT NULL,
        ReceivedAt      datetime2(3)   NULL,
        ReceivedBy      varchar(50)    NULL,
        RejectReason    nvarchar(200)  NULL,
        RejectedAt      datetime2(3)   NULL,
        RejectedBy      varchar(50)    NULL,
        CONSTRAINT CK_LabSample_Status CHECK (Status IN ('COLLECTED', 'RECEIVED', 'REJECTED')),
        CONSTRAINT CK_LabSample_Priority CHECK (Priority IN ('ROUTINE', 'URGENT'))
    );
    CREATE INDEX IX_LabSample_Patient ON lab.Sample (PatientId, CollectedAt DESC);
END
GO

IF OBJECT_ID('lab.LabOrder') IS NULL
BEGIN
    CREATE TABLE lab.LabOrder (
        LabOrderId        bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_LabOrder PRIMARY KEY,
        FacilityId        int            NOT NULL CONSTRAINT FK_LabOrder_Facility REFERENCES core.Facility (FacilityId),
        PatientId         bigint         NOT NULL CONSTRAINT FK_LabOrder_Patient REFERENCES pat.Patient (PatientId),
        BillId            bigint         NOT NULL CONSTRAINT FK_LabOrder_Bill REFERENCES bill.Bill (BillId),
        BillLineNo        smallint       NOT NULL,
        ServiceId         int            NOT NULL CONSTRAINT FK_LabOrder_Service REFERENCES bill.Service (ServiceId),
        ServiceName       nvarchar(150)  NOT NULL,
        EncounterOrderId  bigint         NULL CONSTRAINT FK_LabOrder_EncOrder REFERENCES emr.EncounterOrder (OrderId),
        DoctorId          int            NULL CONSTRAINT FK_LabOrder_Doctor REFERENCES opd.Doctor (DoctorId),   -- the doctor who asked for it
        Priority          varchar(10)    NOT NULL CONSTRAINT DF_LabOrder_Priority DEFAULT ('ROUTINE'),
        Status            varchar(10)    NOT NULL CONSTRAINT DF_LabOrder_Status DEFAULT ('ORDERED'),
        SampleId          bigint         NULL CONSTRAINT FK_LabOrder_Sample REFERENCES lab.Sample (SampleId),
        OrderedAt         datetime2(3)   NOT NULL CONSTRAINT DF_LabOrder_At DEFAULT (sysutcdatetime()),
        ResultedAt        datetime2(3)   NULL,
        ResultedBy        varchar(50)    NULL,
        VerifiedAt        datetime2(3)   NULL,
        VerifiedBy        varchar(50)    NULL,
        Comment           nvarchar(1000) NULL,   -- printed under the test
        CancelReason      nvarchar(200)  NULL,
        CancelledAt       datetime2(3)   NULL,
        CancelledBy       varchar(50)    NULL,
        RowVer            rowversion     NOT NULL,
        CONSTRAINT CK_LabOrder_Status CHECK (Status IN ('ORDERED', 'COLLECTED', 'RECEIVED', 'RESULTED', 'VERIFIED', 'CANCELLED')),
        CONSTRAINT CK_LabOrder_Priority CHECK (Priority IN ('ROUTINE', 'URGENT')),
        CONSTRAINT UQ_LabOrder_BillLine UNIQUE (BillId, BillLineNo)
    );
    CREATE INDEX IX_LabOrder_Work ON lab.LabOrder (Status, OrderedAt) INCLUDE (PatientId, SampleId);
    CREATE INDEX IX_LabOrder_Patient ON lab.LabOrder (PatientId, OrderedAt DESC);
END
GO

IF OBJECT_ID('lab.Result') IS NULL
    CREATE TABLE lab.Result (
        LabOrderId   bigint         NOT NULL CONSTRAINT FK_LabResult_Order REFERENCES lab.LabOrder (LabOrderId),
        ParameterId  int            NOT NULL CONSTRAINT FK_LabResult_Parameter REFERENCES lab.Parameter (ParameterId),
        SortOrder    int            NOT NULL,
        Heading      nvarchar(80)   NULL,
        ValueText    nvarchar(1000) NULL,     -- as entered / printed
        ValueNum     decimal(14,4)  NULL,     -- numeric results, for flags and trends
        Flag         varchar(2)     NULL,     -- L, H, LL (critical low), HH (critical high), A (abnormal)
        Unit         nvarchar(30)   NULL,
        RefText      nvarchar(120)  NULL,     -- the normal range used, as printed
        CONSTRAINT PK_LabResult PRIMARY KEY (LabOrderId, ParameterId)
    );
GO

/* ---------------- permissions and roles */
MERGE sec.Permission AS t
USING (VALUES
    ('lab.collect', 'LAB', N'Collect samples and print sample labels', 10),
    ('lab.result',  'LAB', N'Receive samples and enter lab results', 20),
    ('lab.verify',  'LAB', N'Verify (authorise) lab reports', 30),
    ('lab.masters', 'LAB', N'Set up lab tests, parameters and normal ranges', 40)
) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);

MERGE sec.Role AS t
USING (VALUES
    ('LAB_TECH',    N'Lab technician', N'Collects samples, receives them in the lab and enters results'),
    ('PATHOLOGIST', N'Pathologist',    N'Enters and verifies lab results')
) AS s (Code, Name, Description)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, Name, Description, IsSystem, CreatedBy) VALUES (s.Code, s.Name, s.Description, 1, 'change-018');

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode FROM sec.Role r JOIN sec.Permission p ON
       (r.Code = 'ADMIN' AND p.ModuleCode = 'LAB')
    OR (r.Code = 'LAB_TECH' AND p.PermissionCode IN ('patient.view', 'lab.collect', 'lab.result'))
    OR (r.Code = 'PATHOLOGIST' AND p.PermissionCode IN ('patient.view', 'lab.collect', 'lab.result', 'lab.verify'))
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO

/* ---------------- standard parameters, ranges and panels */
MERGE lab.Parameter AS t
USING (VALUES
    (N'HB', N'Haemoglobin', N'Hb', N'g/dL', N'NUMERIC', 1, NULL, NULL, N'Photometry', 10),
    (N'RBC', N'Total RBC count', N'RBC', N'million/cumm', N'NUMERIC', 2, NULL, NULL, N'Impedance', 20),
    (N'PCV', N'Packed cell volume (PCV)', N'PCV', N'%', N'NUMERIC', 1, NULL, NULL, N'Calculated', 30),
    (N'MCV', N'Mean corpuscular volume (MCV)', N'MCV', N'fL', N'NUMERIC', 1, NULL, NULL, N'Calculated', 40),
    (N'MCH', N'Mean corpuscular haemoglobin (MCH)', N'MCH', N'pg', N'NUMERIC', 1, NULL, NULL, N'Calculated', 50),
    (N'MCHC', N'Mean corpuscular Hb concentration (MCHC)', N'MCHC', N'g/dL', N'NUMERIC', 1, NULL, NULL, N'Calculated', 60),
    (N'RDW', N'Red cell distribution width (RDW-CV)', N'RDW', N'%', N'NUMERIC', 1, NULL, NULL, N'Calculated', 70),
    (N'TLC', N'Total leucocyte count (TLC)', N'TLC', N'cells/cumm', N'NUMERIC', 0, NULL, NULL, N'Impedance', 80),
    (N'NEUT', N'Neutrophils', N'Neut', N'%', N'NUMERIC', 0, NULL, NULL, N'Microscopy / flow', 90),
    (N'LYMPH', N'Lymphocytes', N'Lymph', N'%', N'NUMERIC', 0, NULL, NULL, N'Microscopy / flow', 100),
    (N'MONO', N'Monocytes', N'Mono', N'%', N'NUMERIC', 0, NULL, NULL, N'Microscopy / flow', 110),
    (N'EOS', N'Eosinophils', N'Eos', N'%', N'NUMERIC', 0, NULL, NULL, N'Microscopy / flow', 120),
    (N'BASO', N'Basophils', N'Baso', N'%', N'NUMERIC', 0, NULL, NULL, N'Microscopy / flow', 130),
    (N'PLT', N'Platelet count', N'Plt', N'cells/cumm', N'NUMERIC', 0, NULL, NULL, N'Impedance', 140),
    (N'ESR', N'Erythrocyte sedimentation rate (ESR)', N'ESR', N'mm/1st hr', N'NUMERIC', 0, NULL, NULL, N'Westergren', 150),
    (N'GLU_F', N'Glucose, fasting', N'FBS', N'mg/dL', N'NUMERIC', 0, NULL, NULL, N'GOD-POD', 160),
    (N'GLU_PP', N'Glucose, post-prandial (2 hr)', N'PPBS', N'mg/dL', N'NUMERIC', 0, NULL, NULL, N'GOD-POD', 170),
    (N'GLU_R', N'Glucose, random', N'RBS', N'mg/dL', N'NUMERIC', 0, NULL, NULL, N'GOD-POD', 180),
    (N'HBA1C', N'Glycated haemoglobin (HbA1c)', N'HbA1c', N'%', N'NUMERIC', 1, NULL, NULL, N'HPLC', 190),
    (N'CHOL', N'Total cholesterol', N'Chol', N'mg/dL', N'NUMERIC', 0, NULL, NULL, N'CHOD-POD', 200),
    (N'TG', N'Triglycerides', N'TG', N'mg/dL', N'NUMERIC', 0, NULL, NULL, N'GPO-POD', 210),
    (N'HDL', N'HDL cholesterol', N'HDL', N'mg/dL', N'NUMERIC', 0, NULL, NULL, N'Direct', 220),
    (N'LDL', N'LDL cholesterol', N'LDL', N'mg/dL', N'NUMERIC', 0, NULL, NULL, N'Calculated', 230),
    (N'VLDL', N'VLDL cholesterol', N'VLDL', N'mg/dL', N'NUMERIC', 0, NULL, NULL, N'Calculated', 240),
    (N'TBIL', N'Bilirubin, total', N'T.Bil', N'mg/dL', N'NUMERIC', 2, NULL, NULL, N'Diazo', 250),
    (N'DBIL', N'Bilirubin, direct', N'D.Bil', N'mg/dL', N'NUMERIC', 2, NULL, NULL, N'Diazo', 260),
    (N'SGOT', N'SGOT (AST)', N'AST', N'U/L', N'NUMERIC', 0, NULL, NULL, N'IFCC', 270),
    (N'SGPT', N'SGPT (ALT)', N'ALT', N'U/L', N'NUMERIC', 0, NULL, NULL, N'IFCC', 280),
    (N'ALP', N'Alkaline phosphatase', N'ALP', N'U/L', N'NUMERIC', 0, NULL, NULL, N'IFCC', 290),
    (N'TP', N'Total protein', N'TP', N'g/dL', N'NUMERIC', 1, NULL, NULL, N'Biuret', 300),
    (N'ALB', N'Albumin', N'Alb', N'g/dL', N'NUMERIC', 1, NULL, NULL, N'BCG', 310),
    (N'GLOB', N'Globulin', N'Glob', N'g/dL', N'NUMERIC', 1, NULL, NULL, N'Calculated', 320),
    (N'UREA', N'Blood urea', N'Urea', N'mg/dL', N'NUMERIC', 0, NULL, NULL, N'Urease-GLDH', 330),
    (N'CREAT', N'Serum creatinine', N'Creat', N'mg/dL', N'NUMERIC', 2, NULL, NULL, N'Jaffe', 340),
    (N'UA', N'Uric acid', N'UA', N'mg/dL', N'NUMERIC', 1, NULL, NULL, N'Uricase', 350),
    (N'NA', N'Sodium', N'Na', N'mmol/L', N'NUMERIC', 0, NULL, NULL, N'ISE', 360),
    (N'K', N'Potassium', N'K', N'mmol/L', N'NUMERIC', 1, NULL, NULL, N'ISE', 370),
    (N'CL', N'Chloride', N'Cl', N'mmol/L', N'NUMERIC', 0, NULL, NULL, N'ISE', 380),
    (N'T3', N'Total T3', N'T3', N'ng/dL', N'NUMERIC', 0, NULL, NULL, N'CLIA', 390),
    (N'T4', N'Total T4', N'T4', N'µg/dL', N'NUMERIC', 1, NULL, NULL, N'CLIA', 400),
    (N'TSH', N'TSH', N'TSH', N'µIU/mL', N'NUMERIC', 2, NULL, NULL, N'CLIA', 410),
    (N'U_COLOUR', N'Colour', N'Colour', NULL, N'OPTION', 0, N'Pale yellow|Yellow|Dark yellow|Colourless|Red|Brown', N'Pale yellow', NULL, 420),
    (N'U_APPEAR', N'Appearance', N'Appearance', NULL, N'OPTION', 0, N'Clear|Slightly turbid|Turbid', N'Clear', NULL, 430),
    (N'U_PH', N'pH', N'pH', NULL, N'NUMERIC', 1, NULL, NULL, N'Dipstick', 440),
    (N'U_SG', N'Specific gravity', N'SG', NULL, N'NUMERIC', 3, NULL, NULL, N'Dipstick', 450),
    (N'U_PROT', N'Protein', N'Protein', NULL, N'OPTION', 0, N'Nil|Trace|+|++|+++|++++', N'Nil', N'Dipstick', 460),
    (N'U_SUGAR', N'Sugar', N'Sugar', NULL, N'OPTION', 0, N'Nil|Trace|+|++|+++|++++', N'Nil', N'Dipstick', 470),
    (N'U_KET', N'Ketone bodies', N'Ketones', NULL, N'OPTION', 0, N'Negative|Positive', N'Negative', N'Dipstick', 480),
    (N'U_PUS', N'Pus cells', N'Pus cells', N'/hpf', N'TEXT', 0, NULL, N'0-5', N'Microscopy', 490),
    (N'U_RBC', N'Red blood cells', N'RBC', N'/hpf', N'TEXT', 0, NULL, N'Nil', N'Microscopy', 500),
    (N'U_EPI', N'Epithelial cells', N'Epithelial', N'/hpf', N'TEXT', 0, NULL, N'0-5', N'Microscopy', 510),
    (N'U_CAST', N'Casts', N'Casts', NULL, N'TEXT', 0, NULL, N'Nil', N'Microscopy', 520),
    (N'U_CRYST', N'Crystals', N'Crystals', NULL, N'TEXT', 0, NULL, N'Nil', N'Microscopy', 530)
) AS s (Code, Name, ShortName, Unit, ResultType, Decimals, Options, NormalText, Method, SortOrder)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, Name, ShortName, Unit, ResultType, Decimals, Options, NormalText, Method, SortOrder, CreatedBy)
     VALUES (s.Code, s.Name, s.ShortName, s.Unit, s.ResultType, s.Decimals, s.Options, s.NormalText, s.Method, s.SortOrder, 'change-018');

-- Ranges only for parameters that have none yet (so edits made in Lab test set-up are kept).
INSERT lab.ParameterRange (ParameterId, Sex, Low, High, CriticalLow, CriticalHigh, RangeText)
SELECT p.ParameterId, v.Sex, v.Low, v.High, v.CritLow, v.CritHigh, v.RangeText
  FROM (VALUES
    (N'HB', 'M', 13.0, 17.0, 7, 20, NULL),
    (N'HB', 'F', 12.0, 15.0, 7, 20, NULL),
    (N'RBC', 'M', 4.5, 5.5, NULL, NULL, NULL),
    (N'RBC', 'F', 3.8, 4.8, NULL, NULL, NULL),
    (N'PCV', 'M', 40, 50, NULL, NULL, NULL),
    (N'PCV', 'F', 36, 46, NULL, NULL, NULL),
    (N'MCV', 'A', 83, 101, NULL, NULL, NULL),
    (N'MCH', 'A', 27, 32, NULL, NULL, NULL),
    (N'MCHC', 'A', 31.5, 34.5, NULL, NULL, NULL),
    (N'RDW', 'A', 11.6, 14.0, NULL, NULL, NULL),
    (N'TLC', 'A', 4000, 11000, 2000, 30000, NULL),
    (N'NEUT', 'A', 40, 80, NULL, NULL, NULL),
    (N'LYMPH', 'A', 20, 40, NULL, NULL, NULL),
    (N'MONO', 'A', 2, 10, NULL, NULL, NULL),
    (N'EOS', 'A', 1, 6, NULL, NULL, NULL),
    (N'BASO', 'A', 0, 2, NULL, NULL, NULL),
    (N'PLT', 'A', 150000, 410000, 20000, 1000000, NULL),
    (N'ESR', 'M', 0, 15, NULL, NULL, NULL),
    (N'ESR', 'F', 0, 20, NULL, NULL, NULL),
    (N'GLU_F', 'A', 70, 100, 40, 400, NULL),
    (N'GLU_PP', 'A', 70, 140, 40, 400, NULL),
    (N'GLU_R', 'A', 70, 140, 40, 400, NULL),
    (N'HBA1C', 'A', 4.0, 5.6, NULL, NULL, N'4.0 - 5.6 (prediabetes 5.7 - 6.4; diabetes 6.5 or more)'),
    (N'CHOL', 'A', NULL, 199, NULL, NULL, N'Desirable below 200'),
    (N'TG', 'A', NULL, 149, NULL, NULL, N'Normal below 150'),
    (N'HDL', 'M', 40, NULL, NULL, NULL, N'40 or more'),
    (N'HDL', 'F', 50, NULL, NULL, NULL, N'50 or more'),
    (N'LDL', 'A', NULL, 99, NULL, NULL, N'Optimal below 100'),
    (N'VLDL', 'A', 5, 40, NULL, NULL, NULL),
    (N'TBIL', 'A', 0.3, 1.2, NULL, 15, NULL),
    (N'DBIL', 'A', 0.0, 0.3, NULL, NULL, NULL),
    (N'SGOT', 'A', 5, 40, NULL, NULL, NULL),
    (N'SGPT', 'M', 0, 41, NULL, NULL, NULL),
    (N'SGPT', 'F', 0, 33, NULL, NULL, NULL),
    (N'ALP', 'A', 44, 147, NULL, NULL, NULL),
    (N'TP', 'A', 6.4, 8.3, NULL, NULL, NULL),
    (N'ALB', 'A', 3.5, 5.2, NULL, NULL, NULL),
    (N'GLOB', 'A', 2.0, 3.5, NULL, NULL, NULL),
    (N'UREA', 'A', 15, 40, NULL, 200, NULL),
    (N'CREAT', 'M', 0.7, 1.3, NULL, 10, NULL),
    (N'CREAT', 'F', 0.6, 1.1, NULL, 10, NULL),
    (N'UA', 'M', 3.5, 7.2, NULL, NULL, NULL),
    (N'UA', 'F', 2.6, 6.0, NULL, NULL, NULL),
    (N'NA', 'A', 136, 145, 120, 160, NULL),
    (N'K', 'A', 3.5, 5.1, 2.5, 6.5, NULL),
    (N'CL', 'A', 98, 107, NULL, NULL, NULL),
    (N'T3', 'A', 80, 200, NULL, NULL, NULL),
    (N'T4', 'A', 5.1, 14.1, NULL, NULL, NULL),
    (N'TSH', 'A', 0.27, 4.2, NULL, NULL, NULL),
    (N'U_PH', 'A', 4.5, 8.0, NULL, NULL, NULL),
    (N'U_SG', 'A', 1.005, 1.03, NULL, NULL, NULL)
  ) AS v (Code, Sex, Low, High, CritLow, CritHigh, RangeText)
  JOIN lab.Parameter p ON p.Code = v.Code
 WHERE NOT EXISTS (SELECT 1 FROM lab.ParameterRange x WHERE x.ParameterId = p.ParameterId);
GO

MERGE lab.StdPanel AS t
USING (VALUES
    (N'CBC', N'Complete blood count', N'BLOOD', N'EDTA', N'HB,RBC,PCV,MCV,MCH,MCHC,RDW,TLC,#Differential leucocyte count,NEUT,LYMPH,MONO,EOS,BASO,#Platelets,PLT', N'%complete blood count%|%cbc%|%haemogram%|%hemogram%'),
    (N'ESR', N'ESR', N'BLOOD', N'EDTA', N'ESR', N'%esr%|%sedimentation%'),
    (N'FBS', N'Blood sugar, fasting', N'PLASMA', N'FLUORIDE', N'GLU_F', N'%sugar%fasting%|%fasting%sugar%|%fbs%|%glucose%fasting%'),
    (N'PPBS', N'Blood sugar, post-prandial', N'PLASMA', N'FLUORIDE', N'GLU_PP', N'%post%prandial%|%ppbs%'),
    (N'RBS', N'Blood sugar, random', N'PLASMA', N'FLUORIDE', N'GLU_R', N'%random%sugar%|%sugar%random%|%rbs%'),
    (N'HBA1C', N'HbA1c', N'BLOOD', N'EDTA', N'HBA1C', N'%hba1c%|%glycated%'),
    (N'LIPID', N'Lipid profile', N'SERUM', N'SST', N'CHOL,TG,HDL,LDL,VLDL', N'%lipid%'),
    (N'LFT', N'Liver function test', N'SERUM', N'SST', N'TBIL,DBIL,SGOT,SGPT,ALP,TP,ALB,GLOB', N'%liver function%|%lft%'),
    (N'KFT', N'Kidney function test', N'SERUM', N'SST', N'UREA,CREAT,UA,NA,K,CL', N'%kidney function%|%renal function%|%kft%|%rft%'),
    (N'THYROID', N'Thyroid profile', N'SERUM', N'SST', N'T3,T4,TSH', N'%thyroid%'),
    (N'URINE', N'Urine routine and microscopy', N'URINE', N'STERILE', N'#Physical examination,U_COLOUR,U_APPEAR,U_PH,U_SG,#Chemical examination,U_PROT,U_SUGAR,U_KET,#Microscopy,U_PUS,U_RBC,U_EPI,U_CAST,U_CRYST', N'%urine routine%|%urine r/m%|%urine r&m%|%urine examination%')
) AS s (Code, Name, SampleTypeCode, ContainerCode, Params, Patterns)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, Name, SampleTypeCode, ContainerCode) VALUES (s.Code, s.Name, s.SampleTypeCode, s.ContainerCode);

INSERT lab.StdPanelItem (PanelCode, SortOrder, ParamCode, Heading)
SELECT v.PanelCode, v.SortOrder, v.ParamCode, v.Heading
  FROM (VALUES
    (N'CBC', 10, N'HB', NULL),
    (N'CBC', 20, N'RBC', NULL),
    (N'CBC', 30, N'PCV', NULL),
    (N'CBC', 40, N'MCV', NULL),
    (N'CBC', 50, N'MCH', NULL),
    (N'CBC', 60, N'MCHC', NULL),
    (N'CBC', 70, N'RDW', NULL),
    (N'CBC', 80, N'TLC', NULL),
    (N'CBC', 90, N'NEUT', N'Differential leucocyte count'),
    (N'CBC', 100, N'LYMPH', N'Differential leucocyte count'),
    (N'CBC', 110, N'MONO', N'Differential leucocyte count'),
    (N'CBC', 120, N'EOS', N'Differential leucocyte count'),
    (N'CBC', 130, N'BASO', N'Differential leucocyte count'),
    (N'CBC', 140, N'PLT', N'Platelets'),
    (N'ESR', 10, N'ESR', NULL),
    (N'FBS', 10, N'GLU_F', NULL),
    (N'PPBS', 10, N'GLU_PP', NULL),
    (N'RBS', 10, N'GLU_R', NULL),
    (N'HBA1C', 10, N'HBA1C', NULL),
    (N'LIPID', 10, N'CHOL', NULL),
    (N'LIPID', 20, N'TG', NULL),
    (N'LIPID', 30, N'HDL', NULL),
    (N'LIPID', 40, N'LDL', NULL),
    (N'LIPID', 50, N'VLDL', NULL),
    (N'LFT', 10, N'TBIL', NULL),
    (N'LFT', 20, N'DBIL', NULL),
    (N'LFT', 30, N'SGOT', NULL),
    (N'LFT', 40, N'SGPT', NULL),
    (N'LFT', 50, N'ALP', NULL),
    (N'LFT', 60, N'TP', NULL),
    (N'LFT', 70, N'ALB', NULL),
    (N'LFT', 80, N'GLOB', NULL),
    (N'KFT', 10, N'UREA', NULL),
    (N'KFT', 20, N'CREAT', NULL),
    (N'KFT', 30, N'UA', NULL),
    (N'KFT', 40, N'NA', NULL),
    (N'KFT', 50, N'K', NULL),
    (N'KFT', 60, N'CL', NULL),
    (N'THYROID', 10, N'T3', NULL),
    (N'THYROID', 20, N'T4', NULL),
    (N'THYROID', 30, N'TSH', NULL),
    (N'URINE', 10, N'U_COLOUR', N'Physical examination'),
    (N'URINE', 20, N'U_APPEAR', N'Physical examination'),
    (N'URINE', 30, N'U_PH', N'Physical examination'),
    (N'URINE', 40, N'U_SG', N'Physical examination'),
    (N'URINE', 50, N'U_PROT', N'Chemical examination'),
    (N'URINE', 60, N'U_SUGAR', N'Chemical examination'),
    (N'URINE', 70, N'U_KET', N'Chemical examination'),
    (N'URINE', 80, N'U_PUS', N'Microscopy'),
    (N'URINE', 90, N'U_RBC', N'Microscopy'),
    (N'URINE', 100, N'U_EPI', N'Microscopy'),
    (N'URINE', 110, N'U_CAST', N'Microscopy'),
    (N'URINE', 120, N'U_CRYST', N'Microscopy')
  ) AS v (PanelCode, SortOrder, ParamCode, Heading)
 WHERE NOT EXISTS (SELECT 1 FROM lab.StdPanelItem x WHERE x.PanelCode = v.PanelCode AND x.SortOrder = v.SortOrder);
GO

/* ---------------- link the standard panels to lab services found by name (only tests not set up yet) */
DECLARE @pat TABLE (PanelCode varchar(20), Pattern nvarchar(100), Seq int IDENTITY(1,1));
INSERT @pat (PanelCode, Pattern) VALUES
    (N'CBC', N'%complete blood count%'),
    (N'CBC', N'%cbc%'),
    (N'CBC', N'%haemogram%'),
    (N'CBC', N'%hemogram%'),
    (N'ESR', N'%esr%'),
    (N'ESR', N'%sedimentation%'),
    (N'FBS', N'%sugar%fasting%'),
    (N'FBS', N'%fasting%sugar%'),
    (N'FBS', N'%fbs%'),
    (N'FBS', N'%glucose%fasting%'),
    (N'PPBS', N'%post%prandial%'),
    (N'PPBS', N'%ppbs%'),
    (N'RBS', N'%random%sugar%'),
    (N'RBS', N'%sugar%random%'),
    (N'RBS', N'%rbs%'),
    (N'HBA1C', N'%hba1c%'),
    (N'HBA1C', N'%glycated%'),
    (N'LIPID', N'%lipid%'),
    (N'LFT', N'%liver function%'),
    (N'LFT', N'%lft%'),
    (N'KFT', N'%kidney function%'),
    (N'KFT', N'%renal function%'),
    (N'KFT', N'%kft%'),
    (N'KFT', N'%rft%'),
    (N'THYROID', N'%thyroid%'),
    (N'URINE', N'%urine routine%'),
    (N'URINE', N'%urine r/m%'),
    (N'URINE', N'%urine r&m%'),
    (N'URINE', N'%urine examination%');

DECLARE @link TABLE (ServiceId int PRIMARY KEY, PanelCode varchar(20));
INSERT @link (ServiceId, PanelCode)
SELECT s.ServiceId, (SELECT TOP 1 p.PanelCode FROM @pat p WHERE LOWER(s.Name) LIKE p.Pattern OR LOWER(s.Code) LIKE p.Pattern ORDER BY p.Seq)
  FROM bill.Service s
 WHERE s.GroupCode = 'LAB' AND s.IsSystem = 0
   AND NOT EXISTS (SELECT 1 FROM lab.TestParameter tp WHERE tp.ServiceId = s.ServiceId)
   AND EXISTS (SELECT 1 FROM @pat p WHERE LOWER(s.Name) LIKE p.Pattern OR LOWER(s.Code) LIKE p.Pattern);

INSERT lab.TestParameter (ServiceId, ParameterId, SortOrder, Heading)
SELECT l.ServiceId, p.ParameterId, i.SortOrder, i.Heading
  FROM @link l JOIN lab.StdPanelItem i ON i.PanelCode = l.PanelCode JOIN lab.Parameter p ON p.Code = i.ParamCode;

UPDATE s SET SampleTypeCode = COALESCE(s.SampleTypeCode, sp.SampleTypeCode), ContainerCode = COALESCE(s.ContainerCode, sp.ContainerCode)
  FROM bill.Service s JOIN @link l ON l.ServiceId = s.ServiceId JOIN lab.StdPanel sp ON sp.Code = l.PanelCode;

DECLARE @linked int = (SELECT COUNT(*) FROM @link);
PRINT CONCAT('Change 018 (laboratory) applied. Standard parameters linked to ', @linked, ' lab test(s).');
GO
