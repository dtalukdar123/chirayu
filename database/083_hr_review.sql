/* =====================================================================
   083: HRMS — candidate review (as in the JMCHRC recruitment portal).
   - The application carries the candidate's full file: category, addresses, registration, publications, patents,
     and lists of qualifications, experience, references and publications (+ a photograph as a document).
   - Reviewers see candidates by Position type (the opening's staff category) › Department › Designation (the opening),
     within their assigned scope (hr.ReviewScope); HR and "all scope" reviewers see every candidate.
   - Each review saves the status (Pending review, Shortlisted, To be interviewed, On hold, Databank, Withdrawn, Not suitable),
     the sub-department / speciality and comments; every change adds a row to hr.ApplicationReview (the history).
   - A reviewer may correct the post applied for (move the application to another opening), with a reason.
   ===================================================================== */

-- ---------------------------------------------------------------- two more stages: "To be interviewed" and "Databank"
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_HrApplication_Stage' AND definition NOT LIKE '%DATABANK%')
BEGIN
    ALTER TABLE hr.Application DROP CONSTRAINT CK_HrApplication_Stage;
    ALTER TABLE hr.Application ADD CONSTRAINT CK_HrApplication_Stage CHECK (Stage IN ('APPLIED', 'SHORTLISTED', 'TO_INTERVIEW', 'INTERVIEW', 'SELECTED', 'OFFERED', 'ACCEPTED',
        'JOINED', 'ON_HOLD', 'DATABANK', 'REJECTED', 'DECLINED', 'WITHDRAWN'));
END
GO
IF COL_LENGTH('hr.Application', 'SubDepartment') IS NULL
    ALTER TABLE hr.Application ADD
        SubDepartment   nvarchar(120)  NULL,
        ReviewComments  nvarchar(2000) NULL,
        ReviewedBy      varchar(50)    NULL,
        ReviewedByName  nvarchar(120)  NULL,
        ReviewedAt      datetime2(3)   NULL;
GO

-- ---------------------------------------------------------------- the candidate's file
IF COL_LENGTH('hr.Candidate', 'PermAddress') IS NULL
    ALTER TABLE hr.Candidate ADD
        Category          nvarchar(30)   NULL,
        PermAddress       nvarchar(300)  NULL,
        PermCity          nvarchar(80)   NULL,
        PermDistrict      nvarchar(80)   NULL,
        PermState         nvarchar(60)   NULL,
        PermPincode       varchar(6)     NULL,
        CurAddress        nvarchar(300)  NULL,
        CurDistrict       nvarchar(80)   NULL,
        CurState          nvarchar(60)   NULL,
        CurPincode        varchar(6)     NULL,
        CurrentlyWorking  bit            NULL,
        RegistrationNo    nvarchar(60)   NULL,
        HprId             nvarchar(30)   NULL,
        Association       nvarchar(200)  NULL,
        TotalPublications int            NULL,
        Patents           nvarchar(300)  NULL;
GO
IF OBJECT_ID('hr.AppQualification') IS NULL
BEGIN
    CREATE TABLE hr.AppQualification (
        QualificationId int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrAppQualification PRIMARY KEY,
        ApplicationId   int           NOT NULL CONSTRAINT FK_HrAppQualification_App REFERENCES hr.Application (ApplicationId) ON DELETE CASCADE,
        SortOrder       int           NOT NULL,
        Level           nvarchar(40)  NOT NULL,      -- 10th, 12th, Diploma, Graduation, Post-graduation, Super speciality, Fellowship, Doctorate, Other
        Qualification   nvarchar(150) NOT NULL,
        Specialization  nvarchar(150) NULL,
        Institution     nvarchar(200) NULL,
        PassingYear     varchar(4)    NULL,
        Marks           nvarchar(20)  NULL
    );
    CREATE INDEX IX_HrAppQualification_App ON hr.AppQualification (ApplicationId, SortOrder);
END
GO
IF OBJECT_ID('hr.AppExperience') IS NULL
BEGIN
    CREATE TABLE hr.AppExperience (
        ExperienceId    int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrAppExperience PRIMARY KEY,
        ApplicationId   int           NOT NULL CONSTRAINT FK_HrAppExperience_App REFERENCES hr.Application (ApplicationId) ON DELETE CASCADE,
        SortOrder       int           NOT NULL,
        Employer        nvarchar(200) NOT NULL,
        Designation     nvarchar(150) NULL,
        FromMonth       char(7)       NULL,          -- YYYY-MM
        ToMonth         char(7)       NULL,          -- NULL while working there
        IsCurrent       bit           NOT NULL CONSTRAINT DF_HrAppExperience_Cur DEFAULT (0),
        Duties          nvarchar(500) NULL
    );
    CREATE INDEX IX_HrAppExperience_App ON hr.AppExperience (ApplicationId, SortOrder);
END
GO
IF OBJECT_ID('hr.AppReference') IS NULL
BEGIN
    CREATE TABLE hr.AppReference (
        ReferenceId     int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrAppReference PRIMARY KEY,
        ApplicationId   int           NOT NULL CONSTRAINT FK_HrAppReference_App REFERENCES hr.Application (ApplicationId) ON DELETE CASCADE,
        RefNo           int           NOT NULL,
        Name            nvarchar(120) NOT NULL,
        Designation     nvarchar(150) NULL,
        Organization    nvarchar(200) NULL,
        Contact         varchar(15)   NULL,
        Email           varchar(120)  NULL
    );
    CREATE INDEX IX_HrAppReference_App ON hr.AppReference (ApplicationId);
END
GO
IF OBJECT_ID('hr.AppPublication') IS NULL
BEGIN
    CREATE TABLE hr.AppPublication (
        PublicationId   int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrAppPublication PRIMARY KEY,
        ApplicationId   int           NOT NULL CONSTRAINT FK_HrAppPublication_App REFERENCES hr.Application (ApplicationId) ON DELETE CASCADE,
        SortOrder       int           NOT NULL,
        Title           nvarchar(400) NOT NULL,
        Journal         nvarchar(200) NULL,
        PubYear         varchar(4)    NULL,
        Authorship      nvarchar(40)  NULL,
        IndexedIn       nvarchar(100) NULL,
        Pmid            nvarchar(30)  NULL
    );
    CREATE INDEX IX_HrAppPublication_App ON hr.AppPublication (ApplicationId, SortOrder);
END
GO

-- ---------------------------------------------------------------- review history (append-only) and reviewer scopes
IF OBJECT_ID('hr.ApplicationReview') IS NULL
BEGIN
    CREATE TABLE hr.ApplicationReview (
        ReviewId        int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrApplicationReview PRIMARY KEY,
        ApplicationId   int            NOT NULL CONSTRAINT FK_HrApplicationReview_App REFERENCES hr.Application (ApplicationId) ON DELETE CASCADE,
        Stage           varchar(12)    NOT NULL,
        SubDepartment   nvarchar(120)  NULL,
        Comments        nvarchar(2000) NULL,
        ReviewedBy      varchar(50)    NOT NULL,
        ReviewerName    nvarchar(120)  NULL,
        Action          nvarchar(40)   NOT NULL,     -- Review created / Review updated / Bulk status
        ChangedFields   nvarchar(200)  NULL,
        ReviewedAt      datetime2(3)   NOT NULL CONSTRAINT DF_HrApplicationReview_At DEFAULT (sysutcdatetime())
    );
    CREATE INDEX IX_HrApplicationReview_App ON hr.ApplicationReview (ApplicationId, ReviewedAt DESC);
END
GO
IF OBJECT_ID('hr.ReviewScope') IS NULL
BEGIN
    -- a reviewer sees an application when ANY active scope row fits: a blank field fits everything
    CREATE TABLE hr.ReviewScope (
        ScopeId           int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrReviewScope PRIMARY KEY,
        FacilityId        int           NOT NULL CONSTRAINT FK_HrReviewScope_Facility REFERENCES core.Facility (FacilityId),
        Username          varchar(50)   NOT NULL,
        StaffCategoryCode varchar(20)   NULL,       -- position type
        DepartmentId      int           NULL CONSTRAINT FK_HrReviewScope_Dept REFERENCES core.Department (DepartmentId),
        SubDepartment     nvarchar(120) NULL,
        IsActive          bit           NOT NULL CONSTRAINT DF_HrReviewScope_Active DEFAULT (1),
        CreatedBy         varchar(50)   NOT NULL,
        CreatedAt         datetime2(3)  NOT NULL CONSTRAINT DF_HrReviewScope_At DEFAULT (sysutcdatetime())
    );
    CREATE INDEX IX_HrReviewScope_User ON hr.ReviewScope (Username, FacilityId);
END
GO

-- ---------------------------------------------------------------- permissions
MERGE sec.Permission AS t
USING (VALUES
    ('hr.hiring.review',    'HRMS', N'Hiring: review candidates in my assigned scope'),
    ('hr.hiring.reviewall', 'HRMS', N'Hiring: review every candidate (all scope)')
) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN MATCHED THEN UPDATE SET Name = s.Name
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.Code FROM sec.Role r CROSS JOIN (VALUES ('hr.hiring.review'), ('hr.hiring.reviewall')) p (Code)
 WHERE r.Code = 'HR' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.Code);
GO
PRINT 'Change 083 done: candidate review.';
GO
