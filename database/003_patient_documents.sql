/* =====================================================================
   Change 003: patient documents (scanned ID proof, insurance letter,
   BPL card, ...). Run once against the HMIS database after 001 and 002.
   Safe to run again: it skips what already exists.

   Files are stored in the database (varbinary). A removed document is
   only marked deleted, so the audit history keeps it. Limit: 10 MB per
   file; PDF, JPG and PNG only (checked by the API).
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF OBJECT_ID('pat.PatientDocument') IS NULL
BEGIN
    CREATE TABLE pat.PatientDocument (
        DocumentId    bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PatientDocument PRIMARY KEY,
        PatientId     bigint         NOT NULL CONSTRAINT FK_PatientDocument_Patient REFERENCES pat.Patient (PatientId) ON DELETE CASCADE,
        DocTypeCode   varchar(20)    NOT NULL,
        DocumentName  nvarchar(150)  NOT NULL,
        FileName      nvarchar(255)  NOT NULL,
        ContentType   varchar(100)   NOT NULL,
        SizeBytes     int            NOT NULL CONSTRAINT CK_PatientDocument_Size CHECK (SizeBytes > 0 AND SizeBytes <= 10485760),
        Content       varbinary(max) NOT NULL,
        Sha256        binary(32)     NOT NULL,
        UploadedAt    datetime2(3)   NOT NULL CONSTRAINT DF_PatientDocument_At DEFAULT (sysutcdatetime()),
        UploadedBy    varchar(50)    NOT NULL,
        IsDeleted     bit            NOT NULL CONSTRAINT DF_PatientDocument_Deleted DEFAULT (0),
        DeletedAt     datetime2(3)   NULL,
        DeletedBy     varchar(50)    NULL
    );
    CREATE INDEX IX_PatientDocument_Patient ON pat.PatientDocument (PatientId, IsDeleted) INCLUDE (DocTypeCode, DocumentName, UploadedAt);
    PRINT 'Created pat.PatientDocument';
END

/* Document types for the "Document type" drop-down (editable later in Masters > Lists and codes) */
IF NOT EXISTS (SELECT 1 FROM core.LookupType WHERE TypeCode = 'DOC_TYPE')
    INSERT core.LookupType (TypeCode, Name, IsSystem) VALUES ('DOC_TYPE', N'Patient document types', 1);

MERGE core.LookupValue AS t
USING (VALUES
    ('IDPROOF',    N'ID proof (Aadhaar, PAN, voter ID)',            10),
    ('ADDRPROOF',  N'Address proof',                                20),
    ('INSCARD',    N'Insurance card / policy copy',                 30),
    ('INSLETTER',  N'Insurance letter / pre-authorisation',         40),
    ('CORPLETTER', N'Corporate / employer letter',                  50),
    ('BPL',        N'BPL card',                                     60),
    ('SCHEMECARD', N'Government scheme card (PM-JAY, CGHS, ...)',   70),
    ('REFERRAL',   N'Referral letter',                              80),
    ('PREVREC',    N'Previous medical records',                     90),
    ('PASSVISA',   N'Passport / visa copy',                         100),
    ('CONSENT',    N'Signed consent',                               110),
    ('OTHER',      N'Other',                                        120)
) AS s (Code, Name, SortOrder)
ON t.TypeCode = 'DOC_TYPE' AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, CreatedBy) VALUES ('DOC_TYPE', s.Code, s.Name, s.SortOrder, 'change-003');

PRINT 'Change 003 applied.';
