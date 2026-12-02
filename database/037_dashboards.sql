/* =====================================================================
   Change 037: Studio › Dashboards.
   Run once after 036. Safe to run again.

   - fx.Dashboard   a page of tiles (a number, a bar or line chart, or a small table), each fed by a saved report.
                    Definition JSON: { range, refresh, tiles: [ { title, report, kind, label, values, ... } ] }.
                    Roles: who sees it (comma-separated role codes; empty = everyone). Each tile still checks
                    the report's own roles and data permissions, so a dashboard never shows more than its reports.
   - Permission fx.dashboards.design   "Design dashboards" (ADMIN to start with)
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID('fx.Dashboard') IS NULL
BEGIN
    CREATE TABLE fx.Dashboard (
        DashboardId  int IDENTITY(1,1) NOT NULL CONSTRAINT PK_FxDashboard PRIMARY KEY,
        Code         varchar(20)    NOT NULL CONSTRAINT UQ_FxDashboard_Code UNIQUE,   -- D0001, given by the system
        Name         nvarchar(100)  NOT NULL CONSTRAINT UQ_FxDashboard_Name UNIQUE,
        Description  nvarchar(300)  NULL,
        Roles        varchar(400)   NULL,
        Definition   nvarchar(max)  NOT NULL CONSTRAINT CK_FxDashboard_Def CHECK (ISJSON(Definition) = 1),
        SortOrder    int            NOT NULL CONSTRAINT DF_FxDashboard_Sort DEFAULT (0),
        IsActive     bit            NOT NULL CONSTRAINT DF_FxDashboard_Active DEFAULT (1),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_FxDashboard_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        UpdatedAt    datetime2(3)   NULL,
        UpdatedBy    varchar(50)    NULL
    );
END
GO

MERGE sec.Permission AS t
USING (VALUES ('fx.dashboards.design', 'STUDIO', N'Design dashboards')) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, 'fx.dashboards.design' FROM sec.Role r
 WHERE r.Code = 'ADMIN' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = 'fx.dashboards.design');
GO

PRINT 'Change 037 (dashboards) applied.';
GO
