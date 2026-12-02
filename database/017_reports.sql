/* =====================================================================
   Change 017: Reports in the consultation screen.
   Run once against the HMIS database after 016. Safe to run again.

   - Document types for clinical reports the patient brings or that are scanned in
     (lab report, X-ray / scan report, imaging, ECG, discharge summary, old prescription)
   - pat.PatientDocument gains ReportDate: the date on the report, not the upload date
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

MERGE core.LookupValue AS t
USING (VALUES
    ('LABREPORT',  N'Lab report',                          84),
    ('RADREPORT',  N'X-ray / scan report',                 85),
    ('IMAGING',    N'X-ray film / scan images',            86),
    ('ECGREPORT',  N'ECG / echo / cardiac report',         87),
    ('DISCHARGE',  N'Discharge summary',                   88),
    ('OLDRX',      N'Old prescription',                    89)
) AS s (Code, Name, SortOrder)
ON t.TypeCode = 'DOC_TYPE' AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, CreatedBy) VALUES ('DOC_TYPE', s.Code, s.Name, s.SortOrder, 'change-017');
GO

IF COL_LENGTH('pat.PatientDocument', 'ReportDate') IS NULL
    ALTER TABLE pat.PatientDocument ADD ReportDate date NULL;
GO

PRINT 'Change 017 (reports in the consultation) applied.';
