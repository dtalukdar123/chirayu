/* =====================================================================
   Change 067: Radiology and imaging.
   A radiology service (group RAD; its service type is the modality: X-ray, USG, CT, MRI …) billed on the OP
   bill or ordered on the ward becomes a study for the radiology department:
       ORDERED → SCHEDULED (optional) → ARRIVED → DONE (performed by the radiographer) → REPORTED (draft) → VERIFIED
   - rad.TestSetup: per service, the preparation told to the patient and the default report template.
   - rad.Template: report templates (technique, findings, impression) per modality.
   - rad.Study: the study, with its accession number, the report and who did what.
   Permissions rad.work (radiographer), rad.report (radiologist: report and verify), rad.masters, rad.view.
   Roles RADIOGRAPHER and RADIOLOGIST.  Run after 066. Safe to run again.
   ===================================================================== */
IF SCHEMA_ID('rad') IS NULL EXEC('CREATE SCHEMA rad');
GO
IF OBJECT_ID('rad.Template') IS NULL
    CREATE TABLE rad.Template (
        TemplateId    int IDENTITY(1,1) NOT NULL CONSTRAINT PK_RadTemplate PRIMARY KEY,
        Name          nvarchar(120)  NOT NULL CONSTRAINT UQ_RadTemplate_Name UNIQUE,
        ModalityCode  varchar(20)    NULL,          -- bill.ServiceType code (RAD01 X-ray …); empty = any
        Technique     nvarchar(2000) NULL,
        Findings      nvarchar(max)  NULL,
        Impression    nvarchar(2000) NULL,
        IsActive      bit            NOT NULL CONSTRAINT DF_RadTemplate_Active DEFAULT (1),
        CreatedAt     datetime2(3)   NOT NULL CONSTRAINT DF_RadTemplate_At DEFAULT (sysutcdatetime()),
        CreatedBy     varchar(50)    NOT NULL,
        UpdatedAt     datetime2(3)   NULL,
        UpdatedBy     varchar(50)    NULL
    );
GO
IF OBJECT_ID('rad.TestSetup') IS NULL
    CREATE TABLE rad.TestSetup (
        ServiceId     int            NOT NULL CONSTRAINT PK_RadTestSetup PRIMARY KEY CONSTRAINT FK_RadTestSetup_Service REFERENCES bill.Service (ServiceId),
        TemplateId    int            NULL CONSTRAINT FK_RadTestSetup_Template REFERENCES rad.Template (TemplateId),
        Preparation   nvarchar(500)  NULL,         -- e.g. "Full bladder; drink 1 litre of water an hour before"
        NeedsContrast bit            NOT NULL CONSTRAINT DF_RadTestSetup_Contrast DEFAULT (0),
        UpdatedAt     datetime2(3)   NOT NULL CONSTRAINT DF_RadTestSetup_At DEFAULT (sysutcdatetime()),
        UpdatedBy     varchar(50)    NOT NULL
    );
GO
IF OBJECT_ID('rad.Study') IS NULL
BEGIN
    CREATE TABLE rad.Study (
        StudyId          bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_RadStudy PRIMARY KEY,
        AccessionNo      varchar(20)    NULL,   -- given when the patient arrives (unique, see UX_RadStudy_Accession)
        FacilityId       int            NOT NULL CONSTRAINT FK_RadStudy_Facility REFERENCES core.Facility (FacilityId),
        PatientId        bigint         NOT NULL CONSTRAINT FK_RadStudy_Patient REFERENCES pat.Patient (PatientId),
        BillId           bigint         NULL CONSTRAINT FK_RadStudy_Bill REFERENCES bill.Bill (BillId),
        BillLineNo       smallint       NULL,
        AdmissionId      bigint         NULL CONSTRAINT FK_RadStudy_Admission REFERENCES ipd.Admission (AdmissionId),
        NurOrderId       bigint         NULL CONSTRAINT FK_RadStudy_NurOrder REFERENCES nur.[Order] (OrderId),
        ServiceId        int            NOT NULL CONSTRAINT FK_RadStudy_Service REFERENCES bill.Service (ServiceId),
        ServiceName      nvarchar(150)  NOT NULL,
        ModalityCode     varchar(20)    NULL,
        DoctorId         int            NULL CONSTRAINT FK_RadStudy_Doctor REFERENCES opd.Doctor (DoctorId),   -- who asked for it
        Priority         varchar(10)    NOT NULL CONSTRAINT DF_RadStudy_Priority DEFAULT ('ROUTINE'),
        Status           varchar(10)    NOT NULL CONSTRAINT DF_RadStudy_Status DEFAULT ('ORDERED'),
        ClinicalNote     nvarchar(500)  NULL,
        OrderedAt        datetime2(3)   NOT NULL CONSTRAINT DF_RadStudy_At DEFAULT (sysutcdatetime()),
        ScheduledFor     datetime2(0)   NULL,
        ArrivedAt        datetime2(3)   NULL,
        ArrivedBy        varchar(50)    NULL,
        DoneAt           datetime2(3)   NULL,
        DoneBy           varchar(50)    NULL,
        ContrastGiven    nvarchar(120)  NULL,
        Films            smallint       NULL,
        TechNote         nvarchar(500)  NULL,
        Technique        nvarchar(2000) NULL,
        Findings         nvarchar(max)  NULL,
        Impression       nvarchar(2000) NULL,
        IsCritical       bit            NOT NULL CONSTRAINT DF_RadStudy_Critical DEFAULT (0),
        ReportedAt       datetime2(3)   NULL,
        ReportedBy       varchar(50)    NULL,
        VerifiedAt       datetime2(3)   NULL,
        VerifiedBy       varchar(50)    NULL,
        Addendum         nvarchar(2000) NULL,
        DispatchedAt     datetime2(3)   NULL,
        DispatchedTo     nvarchar(120)  NULL,
        CancelReason     nvarchar(200)  NULL,
        CancelledAt      datetime2(3)   NULL,
        CancelledBy      varchar(50)    NULL,
        CONSTRAINT CK_RadStudy_Status CHECK (Status IN ('ORDERED', 'SCHEDULED', 'ARRIVED', 'DONE', 'REPORTED', 'VERIFIED', 'CANCELLED')),
        CONSTRAINT CK_RadStudy_Priority CHECK (Priority IN ('ROUTINE', 'URGENT'))
    );
    CREATE INDEX IX_RadStudy_Work ON rad.Study (FacilityId, Status, OrderedAt) INCLUDE (PatientId, ModalityCode);
    CREATE INDEX IX_RadStudy_Patient ON rad.Study (PatientId, OrderedAt DESC);
    CREATE UNIQUE INDEX UX_RadStudy_BillLine ON rad.Study (BillId, BillLineNo) WHERE BillId IS NOT NULL;
    CREATE UNIQUE INDEX UX_RadStudy_Accession ON rad.Study (AccessionNo) WHERE AccessionNo IS NOT NULL;
    CREATE INDEX IX_RadStudy_NurOrder ON rad.Study (NurOrderId) WHERE NurOrderId IS NOT NULL;
END
GO

/* ---------------- permissions and roles */
MERGE sec.Permission AS t
USING (VALUES
    ('rad.view',    'RAD', N'See radiology studies and reports (no changes)', 5),
    ('rad.work',    'RAD', N'Schedule studies, mark patients arrived and studies done (radiographer)', 10),
    ('rad.report',  'RAD', N'Write and verify radiology reports (radiologist)', 20),
    ('rad.masters', 'RAD', N'Set up radiology tests and report templates', 30)
) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);
MERGE sec.Role AS t
USING (VALUES
    ('RADIOGRAPHER', N'Radiographer', N'Schedules studies, receives patients and performs studies'),
    ('RADIOLOGIST',  N'Radiologist',  N'Reports and verifies radiology studies')
) AS s (Code, Name, Description)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, Name, Description, IsSystem, CreatedBy) VALUES (s.Code, s.Name, s.Description, 1, 'change-067');
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode FROM sec.Role r JOIN sec.Permission p ON
       (r.Code = 'ADMIN' AND p.ModuleCode = 'RAD')
    OR (r.Code = 'RADIOGRAPHER' AND p.PermissionCode IN ('patient.view', 'rad.work'))
    OR (r.Code = 'RADIOLOGIST' AND p.PermissionCode IN ('patient.view', 'rad.work', 'rad.report'))
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO

/* ---------------- starting report templates (normal studies), for the radiologist to edit */
INSERT rad.Template (Name, ModalityCode, Technique, Findings, Impression, CreatedBy)
SELECT v.Name, v.Modality, v.Tech, v.Find, v.Imp, 'change-067'
  FROM (VALUES
    (N'Chest X-ray PA view', 'RAD01', N'Chest radiograph, PA view.',
     N'Both lung fields are clear. No focal consolidation, mass or nodule.' + CHAR(10) + N'Both costophrenic angles are clear.' + CHAR(10) + N'Cardiac size and configuration are within normal limits.' + CHAR(10) + N'Both hila and the mediastinum are normal.' + CHAR(10) + N'Bony thorax and soft tissues appear normal.',
     N'No significant abnormality seen.'),
    (N'X-ray, normal study (general)', 'RAD01', N'Radiograph(s) of the part as requested.',
     N'Bones show normal density and alignment. No fracture or dislocation.' + CHAR(10) + N'Joint spaces are maintained.' + CHAR(10) + N'Soft tissues appear normal.',
     N'No significant bony abnormality seen.'),
    (N'USG whole abdomen', 'RAD02', N'Real-time ultrasonography of the abdomen and pelvis.',
     N'Liver: normal in size and echotexture. No focal lesion. Intrahepatic biliary radicles not dilated.' + CHAR(10) + N'Gall bladder: well distended; wall normal; no calculus.' + CHAR(10) + N'CBD and portal vein: normal calibre.' + CHAR(10) + N'Pancreas: normal size and echotexture (visualised parts).' + CHAR(10) + N'Spleen: normal size and echotexture.' + CHAR(10) + N'Kidneys: both normal in size, shape and echotexture; corticomedullary differentiation maintained; no calculus or hydronephrosis.' + CHAR(10) + N'Urinary bladder: well distended; wall normal; no calculus.' + CHAR(10) + N'No free fluid in the abdomen.',
     N'No significant abnormality detected on ultrasound.'),
    (N'USG pelvis (female)', 'RAD02', N'Transabdominal ultrasonography of the pelvis.',
     N'Uterus: anteverted, normal in size and echotexture. Endometrial thickness … mm.' + CHAR(10) + N'Both ovaries: normal in size and echotexture.' + CHAR(10) + N'No adnexal mass. No free fluid in the pouch of Douglas.' + CHAR(10) + N'Urinary bladder: normal.',
     N'Normal pelvic ultrasound.'),
    (N'CT brain (plain)', 'RAD03', N'Non-contrast CT of the brain, axial sections.',
     N'Brain parenchyma shows normal grey-white matter differentiation. No intra- or extra-axial haemorrhage, mass or acute infarct.' + CHAR(10) + N'Ventricles and sulci are normal for age. Midline structures are central.' + CHAR(10) + N'Posterior fossa structures are normal.' + CHAR(10) + N'Calvarium is intact.',
     N'No significant intracranial abnormality.'),
    (N'MRI brain (plain)', 'RAD04', N'MRI of the brain: T1, T2, FLAIR, DWI and GRE sequences.',
     N'Brain parenchyma shows normal signal. No restricted diffusion. No haemorrhage or mass.' + CHAR(10) + N'Ventricles and sulci are normal. Midline structures are central.' + CHAR(10) + N'Posterior fossa and craniovertebral junction are normal.',
     N'Normal MRI of the brain.'),
    (N'Doppler, normal study', 'RAD05', N'Colour and spectral Doppler of the vessels as requested.',
     N'The vessels studied show normal calibre, colour fill and phasic flow. No thrombus or significant stenosis.',
     N'No significant Doppler abnormality.'),
    (N'Mammography (bilateral)', 'RAD06', N'Bilateral mammography, CC and MLO views.',
     N'Breast composition: … (ACR category).' + CHAR(10) + N'No mass, architectural distortion or suspicious calcification in either breast.' + CHAR(10) + N'Skin and nipples are normal. No axillary lymphadenopathy.',
     N'BI-RADS 1: negative.')
  ) AS v (Name, Modality, Tech, Find, Imp)
 WHERE NOT EXISTS (SELECT 1 FROM rad.Template t WHERE t.Name = v.Name);
GO
PRINT 'Change 067 done: radiology.';
GO
