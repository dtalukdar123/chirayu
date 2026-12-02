/* =====================================================================
   Change 031: Report designer, part 2 — SQL queries for reports.
   Run once against the HMIS database after 030. Safe to run again.

   - Schema rpt         holds one inline table function per SQL query, rpt.[Q0001](@FacilityId, @FromDate, @ToDate, ...).
                        An inline function can only SELECT, so a query cannot change data.
   - fx.ReportQuery     the queries IT writes: SQL text, @parameters, column labels and types
   - Permission fx.reports.sql   "Write SQL queries for reports" (ADMIN only to start with)

   Grouping, subtotals, pivot, date buckets and drill-down need no table changes: they are part of each
   report's design (fx.Report.Definition JSON).
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF SCHEMA_ID('rpt') IS NULL EXEC('CREATE SCHEMA rpt');
GO

IF OBJECT_ID('fx.ReportQuery') IS NULL
BEGIN
    CREATE TABLE fx.ReportQuery (
        QueryId      int IDENTITY(1,1) NOT NULL CONSTRAINT PK_FxReportQuery PRIMARY KEY,
        Code         varchar(20)    NOT NULL CONSTRAINT UQ_FxReportQuery_Code UNIQUE,   -- Q0001, given by the system; also the function name
        Name         nvarchar(100)  NOT NULL CONSTRAINT UQ_FxReportQuery_Name UNIQUE,
        Description  nvarchar(300)  NULL,
        SqlText      nvarchar(max)  NOT NULL,
        ParamsJson   nvarchar(max)  NOT NULL CONSTRAINT DF_FxReportQuery_Params DEFAULT ('[]') CONSTRAINT CK_FxReportQuery_Params CHECK (ISJSON(ParamsJson) = 1),
        ColumnsJson  nvarchar(max)  NOT NULL CONSTRAINT DF_FxReportQuery_Cols DEFAULT ('[]') CONSTRAINT CK_FxReportQuery_Cols CHECK (ISJSON(ColumnsJson) = 1),
        UsesDates    bit            NOT NULL CONSTRAINT DF_FxReportQuery_Dates DEFAULT (0),   -- takes @FromDate / @ToDate
        IsActive     bit            NOT NULL CONSTRAINT DF_FxReportQuery_Active DEFAULT (1),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_FxReportQuery_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        UpdatedAt    datetime2(3)   NULL,
        UpdatedBy    varchar(50)    NULL
    );
END
GO

MERGE sec.Permission AS t
USING (VALUES ('fx.reports.sql', 'STUDIO', N'Write SQL queries for reports')) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, 'fx.reports.sql' FROM sec.Role r
 WHERE r.Code = 'ADMIN' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = 'fx.reports.sql');
GO

PRINT 'Change 031 (SQL queries for reports) applied.';
