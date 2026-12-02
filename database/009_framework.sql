/* =====================================================================
   Change 009: Studio framework, part 1 (forms and menus).
   Run once against the HMIS database after 008. Safe to run again.

   - fx.Module        modules you add to the menu (the built-in ones live in the code)
   - fx.MenuItem      menu entries under any module, opening a designed form or a screen
   - fx.MenuHidden    built-in modules or screens hidden from the menu
   - fx.Form          form designs: the working draft and the published version number
   - fx.FormVersion   every published version of a form (records keep the version they used)
   - fx.FormRecord    records saved through designed forms (values held as JSON)
   - fx.Counter       running numbers for codes and record numbers
   - Permissions: fx.forms.design, fx.menu.design
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF SCHEMA_ID('fx') IS NULL EXEC('CREATE SCHEMA fx');
GO

IF OBJECT_ID('fx.Counter') IS NULL
BEGIN
    CREATE TABLE fx.Counter (
        Kind       varchar(30)  NOT NULL,   -- FORM, MODULE, REC:<FormCode>
        Period     varchar(10)  NOT NULL,   -- financial year (26-27) or '-' when not yearly
        LastNumber int          NOT NULL,
        CONSTRAINT PK_FxCounter PRIMARY KEY (Kind, Period)
    );
END
GO

CREATE OR ALTER PROCEDURE fx.usp_NextNumber
    @Kind varchar(30), @Period varchar(10), @Number int OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRAN;
        UPDATE fx.Counter WITH (UPDLOCK, HOLDLOCK)
           SET @Number = LastNumber = LastNumber + 1
         WHERE Kind = @Kind AND Period = @Period;
        IF @@ROWCOUNT = 0
        BEGIN
            SET @Number = 1;
            INSERT fx.Counter (Kind, Period, LastNumber) VALUES (@Kind, @Period, 1);
        END
    COMMIT;
END;
GO

IF OBJECT_ID('fx.Module') IS NULL
BEGIN
    CREATE TABLE fx.Module (
        ModuleId    int IDENTITY(1,1) NOT NULL CONSTRAINT PK_FxModule PRIMARY KEY,
        Code        varchar(20)    NOT NULL CONSTRAINT UQ_FxModule_Code UNIQUE,     -- MOD001, given by the system
        Name        nvarchar(60)   NOT NULL,
        DomainCode  varchar(20)    NOT NULL,                                       -- one of the menu's domains (access, clinical, ...)
        Icon        varchar(20)    NOT NULL CONSTRAINT DF_FxModule_Icon DEFAULT ('folder'),
        Summary     nvarchar(150)  NULL,
        SortOrder   int            NOT NULL CONSTRAINT DF_FxModule_Sort DEFAULT (100),
        IsActive    bit            NOT NULL CONSTRAINT DF_FxModule_Active DEFAULT (1),
        CreatedAt   datetime2(3)   NOT NULL CONSTRAINT DF_FxModule_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy   varchar(50)    NOT NULL,
        UpdatedAt   datetime2(3)   NULL,
        UpdatedBy   varchar(50)    NULL
    );
END
GO

IF OBJECT_ID('fx.Form') IS NULL
BEGIN
    CREATE TABLE fx.Form (
        FormId            int IDENTITY(1,1) NOT NULL CONSTRAINT PK_FxForm PRIMARY KEY,
        Code              varchar(20)    NOT NULL CONSTRAINT UQ_FxForm_Code UNIQUE,   -- F0001, given by the system
        Name              nvarchar(100)  NOT NULL,
        Description       nvarchar(300)  NULL,
        DraftDefinition   nvarchar(max)  NOT NULL CONSTRAINT CK_FxForm_DraftJson CHECK (ISJSON(DraftDefinition) = 1),
        PublishedVersion  int            NOT NULL CONSTRAINT DF_FxForm_Pub DEFAULT (0),   -- 0 = never published
        HasDraftChanges   bit            NOT NULL CONSTRAINT DF_FxForm_Dirty DEFAULT (1),
        EntryRoles        varchar(400)   NULL,   -- role codes, comma separated; empty = every signed-in user
        IsActive          bit            NOT NULL CONSTRAINT DF_FxForm_Active DEFAULT (1),
        CreatedAt         datetime2(3)   NOT NULL CONSTRAINT DF_FxForm_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy         varchar(50)    NOT NULL,
        UpdatedAt         datetime2(3)   NULL,
        UpdatedBy         varchar(50)    NULL
    );
END
GO

IF OBJECT_ID('fx.FormVersion') IS NULL
BEGIN
    CREATE TABLE fx.FormVersion (
        FormId       int            NOT NULL CONSTRAINT FK_FxFormVersion_Form REFERENCES fx.Form (FormId),
        Version      int            NOT NULL,
        Definition   nvarchar(max)  NOT NULL CONSTRAINT CK_FxFormVersion_Json CHECK (ISJSON(Definition) = 1),
        PublishedAt  datetime2(3)   NOT NULL CONSTRAINT DF_FxFormVersion_At DEFAULT (sysutcdatetime()),
        PublishedBy  varchar(50)    NOT NULL,
        CONSTRAINT PK_FxFormVersion PRIMARY KEY (FormId, Version)
    );
END
GO

IF OBJECT_ID('fx.FormRecord') IS NULL
BEGIN
    CREATE TABLE fx.FormRecord (
        RecordId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_FxFormRecord PRIMARY KEY,
        FormId       int            NOT NULL CONSTRAINT FK_FxFormRecord_Form REFERENCES fx.Form (FormId),
        FormVersion  int            NOT NULL,
        FacilityId   int            NOT NULL CONSTRAINT FK_FxFormRecord_Facility REFERENCES core.Facility (FacilityId),
        RecordNo     varchar(30)    NOT NULL CONSTRAINT UQ_FxFormRecord_No UNIQUE,   -- F0001/26-27/000001
        PatientId    bigint         NULL CONSTRAINT FK_FxFormRecord_Patient REFERENCES pat.Patient (PatientId),
        Data         nvarchar(max)  NOT NULL CONSTRAINT CK_FxFormRecord_Json CHECK (ISJSON(Data) = 1),
        Summary      nvarchar(400)  NULL,    -- values of the fields marked "show in list"
        SearchText   nvarchar(400)  NULL,    -- values of the fields marked "searchable", upper case
        Status       varchar(10)    NOT NULL CONSTRAINT DF_FxFormRecord_Status DEFAULT ('ACTIVE')
                                    CONSTRAINT CK_FxFormRecord_Status CHECK (Status IN ('ACTIVE', 'CANCELLED')),
        CancelReason nvarchar(300)  NULL,
        RowVer       int            NOT NULL CONSTRAINT DF_FxFormRecord_RowVer DEFAULT (1),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_FxFormRecord_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        UpdatedAt    datetime2(3)   NULL,
        UpdatedBy    varchar(50)    NULL,
        CONSTRAINT FK_FxFormRecord_Version FOREIGN KEY (FormId, FormVersion) REFERENCES fx.FormVersion (FormId, Version)
    );
    CREATE INDEX IX_FxFormRecord_Form ON fx.FormRecord (FormId, FacilityId, CreatedAt DESC);
    CREATE INDEX IX_FxFormRecord_Patient ON fx.FormRecord (PatientId) WHERE PatientId IS NOT NULL;
END
GO

IF OBJECT_ID('fx.MenuItem') IS NULL
BEGIN
    CREATE TABLE fx.MenuItem (
        MenuItemId  int IDENTITY(1,1) NOT NULL CONSTRAINT PK_FxMenuItem PRIMARY KEY,
        ModuleCode  varchar(30)    NOT NULL,   -- a built-in module id (front-office, admin, ...) or an fx.Module code
        GroupName   nvarchar(60)   NOT NULL,   -- heading inside the module
        Name        nvarchar(80)   NOT NULL,
        TargetType  varchar(10)    NOT NULL CONSTRAINT CK_FxMenuItem_Type CHECK (TargetType IN ('FORM', 'LINK')),
        FormId      int            NULL CONSTRAINT FK_FxMenuItem_Form REFERENCES fx.Form (FormId),
        Url         nvarchar(300)  NULL,       -- for LINK: an HMIS screen path or an https address
        Roles       varchar(400)   NULL,       -- role codes, comma separated; empty = every signed-in user
        SortOrder   int            NOT NULL CONSTRAINT DF_FxMenuItem_Sort DEFAULT (100),
        IsActive    bit            NOT NULL CONSTRAINT DF_FxMenuItem_Active DEFAULT (1),
        CreatedAt   datetime2(3)   NOT NULL CONSTRAINT DF_FxMenuItem_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy   varchar(50)    NOT NULL,
        UpdatedAt   datetime2(3)   NULL,
        UpdatedBy   varchar(50)    NULL,
        CONSTRAINT CK_FxMenuItem_Target CHECK ((TargetType = 'FORM' AND FormId IS NOT NULL) OR (TargetType = 'LINK' AND Url IS NOT NULL))
    );
END
GO

IF OBJECT_ID('fx.MenuHidden') IS NULL
BEGIN
    CREATE TABLE fx.MenuHidden (
        ModuleCode  varchar(30)    NOT NULL,
        ScreenName  nvarchar(80)   NOT NULL,   -- '' = the whole module
        HiddenAt    datetime2(3)   NOT NULL CONSTRAINT DF_FxMenuHidden_At DEFAULT (sysutcdatetime()),
        HiddenBy    varchar(50)    NOT NULL,
        CONSTRAINT PK_FxMenuHidden PRIMARY KEY (ModuleCode, ScreenName)
    );
END
GO

-- Permissions, given to ADMIN
MERGE sec.Permission AS t
USING (VALUES
    ('fx.forms.design', 'STUDIO', N'Design forms and publish them'),
    ('fx.menu.design',  'STUDIO', N'Add modules and menu entries, hide built-in screens')
) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode
  FROM sec.Role r CROSS JOIN (VALUES ('fx.forms.design'), ('fx.menu.design')) AS p (PermissionCode)
 WHERE r.Code = 'ADMIN'
   AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO

PRINT 'Change 009 (Studio: forms and menus) applied.';
