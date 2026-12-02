/* =====================================================================
   Change 011: Studio part 2 — pilot release for forms, and the report designer.
   Run once against the HMIS database after 010. Safe to run again.

   - fx.Form.PilotRoles / ReleasedVersion
       A form can be published to pilot roles first. Everyone else keeps the released version
       until the designer presses Release. With no pilot roles, publishing releases at once.
   - fx.Report        report designs (data view, columns, filters, questions, sorting), run from
                      the standard report screen
   - fx.MenuItem      may now open a report (TargetType REPORT)
   - Permission fx.reports.design
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF COL_LENGTH('fx.Form', 'PilotRoles') IS NULL
    ALTER TABLE fx.Form ADD PilotRoles varchar(400) NULL;
IF COL_LENGTH('fx.Form', 'ReleasedVersion') IS NULL
BEGIN
    ALTER TABLE fx.Form ADD ReleasedVersion int NOT NULL CONSTRAINT DF_FxForm_Released DEFAULT (0);
    EXEC('UPDATE fx.Form SET ReleasedVersion = PublishedVersion');   -- forms published before this change are released
END
GO

IF OBJECT_ID('fx.Report') IS NULL
BEGIN
    CREATE TABLE fx.Report (
        ReportId     int IDENTITY(1,1) NOT NULL CONSTRAINT PK_FxReport PRIMARY KEY,
        Code         varchar(20)    NOT NULL CONSTRAINT UQ_FxReport_Code UNIQUE,   -- R0001, given by the system
        Name         nvarchar(100)  NOT NULL CONSTRAINT UQ_FxReport_Name UNIQUE,
        Description  nvarchar(300)  NULL,
        Definition   nvarchar(max)  NOT NULL CONSTRAINT CK_FxReport_Json CHECK (ISJSON(Definition) = 1),
        Roles        varchar(400)   NULL,   -- who may run it; empty = anyone who may see the data
        IsActive     bit            NOT NULL CONSTRAINT DF_FxReport_Active DEFAULT (1),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_FxReport_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        UpdatedAt    datetime2(3)   NULL,
        UpdatedBy    varchar(50)    NULL
    );
END
GO

IF COL_LENGTH('fx.MenuItem', 'ReportId') IS NULL
    ALTER TABLE fx.MenuItem ADD ReportId int NULL CONSTRAINT FK_FxMenuItem_Report REFERENCES fx.Report (ReportId);
GO
IF OBJECT_ID('fx.CK_FxMenuItem_Type') IS NOT NULL ALTER TABLE fx.MenuItem DROP CONSTRAINT CK_FxMenuItem_Type;
IF OBJECT_ID('fx.CK_FxMenuItem_Target') IS NOT NULL ALTER TABLE fx.MenuItem DROP CONSTRAINT CK_FxMenuItem_Target;
GO
ALTER TABLE fx.MenuItem ADD CONSTRAINT CK_FxMenuItem_Type CHECK (TargetType IN ('FORM', 'REPORT', 'LINK'));
ALTER TABLE fx.MenuItem ADD CONSTRAINT CK_FxMenuItem_Target CHECK (
       (TargetType = 'FORM' AND FormId IS NOT NULL)
    OR (TargetType = 'REPORT' AND ReportId IS NOT NULL)
    OR (TargetType = 'LINK' AND Url IS NOT NULL));
GO

MERGE sec.Permission AS t
USING (VALUES ('fx.reports.design', 'STUDIO', N'Design reports')) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, 'fx.reports.design' FROM sec.Role r
 WHERE r.Code = 'ADMIN' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = 'fx.reports.design');
GO

PRINT 'Change 011 (pilot release, report designer) applied.';
