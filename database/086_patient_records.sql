/* =====================================================================
   Change 086: Front Office patient records.
     - Merge duplicate records: the duplicate stays as an alias of the kept
       record (its UHID still finds it); every row that points at the
       duplicate moves to the kept record and is logged, so an administrator
       can undo the merge. Pairs marked "not the same person" stop showing
       as possible duplicates.
     - Mark a patient deceased (with the details of the death) and reverse it.
     - Family linking between registered patients.
     - Patient documents: a reason when a document is removed.
   Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

IF OBJECT_ID('pat.PatientMerge') IS NULL
BEGIN
    CREATE TABLE pat.PatientMerge (
        MergeId       int IDENTITY(1,1) NOT NULL CONSTRAINT PK_PatientMerge PRIMARY KEY,
        FacilityId    int            NOT NULL,
        KeptId        bigint         NOT NULL CONSTRAINT FK_PatientMerge_Kept REFERENCES pat.Patient (PatientId),
        DupId         bigint         NOT NULL CONSTRAINT FK_PatientMerge_Dup REFERENCES pat.Patient (PatientId),
        KeptUhid      varchar(20)    NOT NULL,
        DupUhid       varchar(20)    NOT NULL,
        DupName       nvarchar(190)  NOT NULL,
        Reason        nvarchar(500)  NOT NULL,
        AbhaMoved     bit            NOT NULL CONSTRAINT DF_PatientMerge_Abha DEFAULT (0),
        MovedRows     int            NOT NULL CONSTRAINT DF_PatientMerge_Moved DEFAULT (0),
        LeftRows      int            NOT NULL CONSTRAINT DF_PatientMerge_Left DEFAULT (0),
        Summary       nvarchar(max)  NULL,     -- JSON: [{area, moved, left}]
        Status        varchar(10)    NOT NULL CONSTRAINT DF_PatientMerge_Status DEFAULT ('MERGED') CONSTRAINT CK_PatientMerge_Status CHECK (Status IN ('MERGED', 'UNDONE')),
        MergedAt      datetime2(3)   NOT NULL CONSTRAINT DF_PatientMerge_At DEFAULT (sysutcdatetime()),
        MergedBy      varchar(50)    NOT NULL,
        UndoneAt      datetime2(3)   NULL,
        UndoneBy      varchar(50)    NULL,
        UndoReason    nvarchar(500)  NULL
    );
    CREATE INDEX IX_PatientMerge_Dup ON pat.PatientMerge (DupId, Status);
    CREATE INDEX IX_PatientMerge_Kept ON pat.PatientMerge (KeptId, Status);
    PRINT 'Created pat.PatientMerge';
END
GO

/* One row per table and column moved; Keys = the primary keys of the rows moved (JSON array of objects), as they are after the move. */
IF OBJECT_ID('pat.PatientMergeRow') IS NULL
BEGIN
    CREATE TABLE pat.PatientMergeRow (
        MergeRowId    int IDENTITY(1,1) NOT NULL CONSTRAINT PK_PatientMergeRow PRIMARY KEY,
        MergeId       int            NOT NULL CONSTRAINT FK_PatientMergeRow_Merge REFERENCES pat.PatientMerge (MergeId) ON DELETE CASCADE,
        SchemaName    sysname        NOT NULL,
        TableName     sysname        NOT NULL,
        ColumnName    sysname        NOT NULL,
        Moved         int            NOT NULL,
        LeftBehind    int            NOT NULL,
        Keys          nvarchar(max)  NULL
    );
    CREATE INDEX IX_PatientMergeRow_Merge ON pat.PatientMergeRow (MergeId);
END
GO

IF OBJECT_ID('pat.NotDuplicate') IS NULL
BEGIN
    CREATE TABLE pat.NotDuplicate (
        PatientA      bigint         NOT NULL,
        PatientB      bigint         NOT NULL,
        MarkedAt      datetime2(3)   NOT NULL CONSTRAINT DF_NotDuplicate_At DEFAULT (sysutcdatetime()),
        MarkedBy      varchar(50)    NOT NULL,
        CONSTRAINT PK_NotDuplicate PRIMARY KEY (PatientA, PatientB),
        CONSTRAINT CK_NotDuplicate_Order CHECK (PatientA < PatientB)
    );
END
GO

/* Deaths: the current one has ReversedAt NULL; pat.Patient.IsDeceased / DeceasedAt mirror it. */
IF OBJECT_ID('pat.PatientDeath') IS NULL
BEGIN
    CREATE TABLE pat.PatientDeath (
        DeathId          int IDENTITY(1,1) NOT NULL CONSTRAINT PK_PatientDeath PRIMARY KEY,
        PatientId        bigint         NOT NULL CONSTRAINT FK_PatientDeath_Patient REFERENCES pat.Patient (PatientId),
        FacilityId       int            NOT NULL,
        DiedAt           datetime2(0)   NOT NULL,      -- local (IST) date and time of death
        PlaceCode        varchar(12)    NOT NULL CONSTRAINT CK_PatientDeath_Place CHECK (PlaceCode IN ('IN_HOSPITAL', 'BROUGHT_DEAD', 'OUTSIDE')),
        AdmissionId      bigint         NULL,
        ErVisitId        bigint         NULL,
        Cause            nvarchar(300)  NULL,
        CertifiedBy      nvarchar(120)  NULL,
        CertificateNo    nvarchar(40)   NULL,
        InformantName    nvarchar(120)  NULL,
        InformantRelation varchar(20)   NULL,
        InformantPhone   varchar(15)    NULL,
        Remarks          nvarchar(500)  NULL,
        CancelledAppts   int            NOT NULL CONSTRAINT DF_PatientDeath_Appts DEFAULT (0),
        RecordedAt       datetime2(3)   NOT NULL CONSTRAINT DF_PatientDeath_At DEFAULT (sysutcdatetime()),
        RecordedBy       varchar(50)    NOT NULL,
        ReversedAt       datetime2(3)   NULL,
        ReversedBy       varchar(50)    NULL,
        ReverseReason    nvarchar(500)  NULL
    );
    CREATE UNIQUE INDEX UX_PatientDeath_Current ON pat.PatientDeath (PatientId) WHERE ReversedAt IS NULL;
    CREATE INDEX IX_PatientDeath_Died ON pat.PatientDeath (FacilityId, DiedAt);
END
GO

/* Family links, one row each way: RelatedId is <Relation> of PatientId ("B is A's father"). */
IF OBJECT_ID('pat.FamilyLink') IS NULL
BEGIN
    CREATE TABLE pat.FamilyLink (
        FamilyLinkId  bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_FamilyLink PRIMARY KEY,
        PatientId     bigint         NOT NULL CONSTRAINT FK_FamilyLink_Patient REFERENCES pat.Patient (PatientId),
        RelatedId     bigint         NOT NULL CONSTRAINT FK_FamilyLink_Related REFERENCES pat.Patient (PatientId),
        Relation      varchar(15)    NOT NULL,
        PairKey       uniqueidentifier NOT NULL,
        CreatedAt     datetime2(3)   NOT NULL CONSTRAINT DF_FamilyLink_At DEFAULT (sysutcdatetime()),
        CreatedBy     varchar(50)    NOT NULL,
        CONSTRAINT CK_FamilyLink_Self CHECK (PatientId <> RelatedId)
    );
    CREATE INDEX IX_FamilyLink_Patient ON pat.FamilyLink (PatientId) INCLUDE (RelatedId, Relation);
    CREATE INDEX IX_FamilyLink_Pair ON pat.FamilyLink (PairKey);
END
GO

IF COL_LENGTH('pat.PatientDocument', 'DeleteReason') IS NULL
    ALTER TABLE pat.PatientDocument ADD DeleteReason nvarchar(300) NULL;
GO

MERGE sec.Permission AS t
USING (VALUES
    ('patient.merge',    'FRONT_OFFICE', N'Patients: merge duplicate records'),
    ('patient.deceased', 'FRONT_OFFICE', N'Patients: record a death')
) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN MATCHED THEN UPDATE SET Name = s.Name
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);
/* Roles that edit patients may record a death; merging is left to the administrator to give out. */
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT DISTINCT rp.RoleId, 'patient.deceased' FROM sec.RolePermission rp
 WHERE rp.PermissionCode = 'patient.edit'
   AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = rp.RoleId AND x.PermissionCode = 'patient.deceased');
GO
PRINT 'Change 086 done: patient records (merge, deceased, family, documents).';
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Patient_MergedInto' AND object_id = OBJECT_ID('pat.Patient'))
    CREATE INDEX IX_Patient_MergedInto ON pat.Patient (MergedIntoPatientId) INCLUDE (Uhid) WHERE MergedIntoPatientId IS NOT NULL;
GO
