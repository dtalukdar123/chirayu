/* =====================================================================
   Change 005: doctor designation and qualifications come from masters.
   Run once against the HMIS database after 004. Safe to run again.

   Adds
   - two lists under Lists and codes: Doctor designations (DOC_DESIG) and
     Doctor qualifications (DOC_QUAL). More can be added on that screen.
   - opd.Doctor.DesignationCode and opd.Doctor.QualificationCodes
     (comma-separated codes, in the order chosen). The existing Designation
     and Qualification columns keep the display text, filled by the API.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;   -- needed for the filtered unique indexes
GO

IF COL_LENGTH('opd.Doctor', 'DesignationCode') IS NULL
    ALTER TABLE opd.Doctor ADD DesignationCode varchar(20) NULL;
IF COL_LENGTH('opd.Doctor', 'QualificationCodes') IS NULL
    ALTER TABLE opd.Doctor ADD QualificationCodes varchar(200) NULL;
GO

MERGE core.LookupType AS t
USING (VALUES
    ('DOC_DESIG', N'Doctor designations'),
    ('DOC_QUAL', N'Doctor qualifications')
) AS s (TypeCode, Name)
ON t.TypeCode = s.TypeCode
WHEN NOT MATCHED THEN INSERT (TypeCode, Name, IsSystem) VALUES (s.TypeCode, s.Name, 1);

MERGE core.LookupValue AS t
USING (VALUES
    ('DOC_DESIG', 'PROF_HOD', N'Professor & Head', 10),
    ('DOC_DESIG', 'PROF', N'Professor', 20),
    ('DOC_DESIG', 'ASSOC_PROF', N'Associate Professor', 30),
    ('DOC_DESIG', 'ASST_PROF', N'Assistant Professor', 40),
    ('DOC_DESIG', 'SR_CONSULT', N'Senior Consultant', 50),
    ('DOC_DESIG', 'CONSULT', N'Consultant', 60),
    ('DOC_DESIG', 'VISIT_CONSULT', N'Visiting Consultant', 70),
    ('DOC_DESIG', 'SR_RES', N'Senior Resident', 80),
    ('DOC_DESIG', 'JR_RES', N'Junior Resident', 90),
    ('DOC_DESIG', 'MO', N'Medical Officer', 100),
    ('DOC_DESIG', 'DIRECTOR', N'Director', 110),
    ('DOC_DESIG', 'MED_SUPDT', N'Medical Superintendent', 120),
    ('DOC_QUAL', 'MBBS', N'MBBS', 10),
    ('DOC_QUAL', 'BDS', N'BDS', 20),
    ('DOC_QUAL', 'MDS', N'MDS', 30),
    ('DOC_QUAL', 'BAMS', N'BAMS', 40),
    ('DOC_QUAL', 'BHMS', N'BHMS', 50),
    ('DOC_QUAL', 'BPT', N'BPT', 60),
    ('DOC_QUAL', 'MPT', N'MPT', 70),
    ('DOC_QUAL', 'MD_MED', N'MD (General Medicine)', 80),
    ('DOC_QUAL', 'MD_PAED', N'MD (Paediatrics)', 90),
    ('DOC_QUAL', 'MD_DERM', N'MD (Dermatology)', 100),
    ('DOC_QUAL', 'MD_PSY', N'MD (Psychiatry)', 110),
    ('DOC_QUAL', 'MD_PULM', N'MD (Respiratory Medicine)', 120),
    ('DOC_QUAL', 'MD_ANAES', N'MD (Anaesthesiology)', 130),
    ('DOC_QUAL', 'MD_RADIO', N'MD (Radiodiagnosis)', 140),
    ('DOC_QUAL', 'MD_PATH', N'MD (Pathology)', 150),
    ('DOC_QUAL', 'MD_PMR', N'MD (Physical Medicine and Rehabilitation)', 160),
    ('DOC_QUAL', 'MD_OBG', N'MD (Obstetrics and Gynaecology)', 170),
    ('DOC_QUAL', 'MS_SURG', N'MS (General Surgery)', 180),
    ('DOC_QUAL', 'MS_ORTHO', N'MS (Orthopaedics)', 190),
    ('DOC_QUAL', 'MS_OBG', N'MS (Obstetrics and Gynaecology)', 200),
    ('DOC_QUAL', 'MS_ENT', N'MS (ENT)', 210),
    ('DOC_QUAL', 'MS_OPHTH', N'MS (Ophthalmology)', 220),
    ('DOC_QUAL', 'DM_CARD', N'DM (Cardiology)', 230),
    ('DOC_QUAL', 'DM_NEURO', N'DM (Neurology)', 240),
    ('DOC_QUAL', 'DM_NEPH', N'DM (Nephrology)', 250),
    ('DOC_QUAL', 'DM_GASTRO', N'DM (Gastroenterology)', 260),
    ('DOC_QUAL', 'DM_ENDO', N'DM (Endocrinology)', 270),
    ('DOC_QUAL', 'DM_ONCO', N'DM (Medical Oncology)', 280),
    ('DOC_QUAL', 'MCH_URO', N'MCh (Urology)', 290),
    ('DOC_QUAL', 'MCH_NEURO', N'MCh (Neurosurgery)', 300),
    ('DOC_QUAL', 'MCH_CTVS', N'MCh (Cardiothoracic and Vascular Surgery)', 310),
    ('DOC_QUAL', 'MCH_SONCO', N'MCh (Surgical Oncology)', 320),
    ('DOC_QUAL', 'MCH_PLASTIC', N'MCh (Plastic Surgery)', 330),
    ('DOC_QUAL', 'DNB', N'DNB', 340),
    ('DOC_QUAL', 'DGO', N'DGO', 350),
    ('DOC_QUAL', 'DCH', N'DCH', 360),
    ('DOC_QUAL', 'D_ORTHO', N'D.Ortho', 370),
    ('DOC_QUAL', 'DLO', N'DLO', 380),
    ('DOC_QUAL', 'DOMS', N'DOMS', 390),
    ('DOC_QUAL', 'DPM', N'DPM', 400),
    ('DOC_QUAL', 'FRCS', N'FRCS', 410),
    ('DOC_QUAL', 'MRCP', N'MRCP', 420),
    ('DOC_QUAL', 'FELLOW', N'Fellowship', 430)
) AS s (TypeCode, Code, Name, SortOrder)
ON t.TypeCode = s.TypeCode AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, CreatedBy) VALUES (s.TypeCode, s.Code, s.Name, s.SortOrder, 'change-005');
GO

PRINT 'Change 005 applied.';
