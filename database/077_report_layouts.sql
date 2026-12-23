/* =====================================================================
   Change 077: Report layouts (Crystal / Jasper style), part 1.
   - fx.ReportLayout: a report designed on a page with bands (report header, page header, group headers and footers,
     detail, report footer, page footer), with text, fields, formulas, images, lines, boxes, barcodes, QR codes and
     page numbers placed anywhere. Its data comes from a Studio data view or SQL query, with filters, questions and sorting
     (the same as Studio reports), so it obeys the same permissions.
   - fx.ReportLayoutVersion keeps every saved version, to compare or go back.
   - Permission fx.layouts.design ("Design report layouts"); running follows the report's roles and the data's permissions.
   Run after 076. Safe to run again.
   ===================================================================== */
IF OBJECT_ID('fx.ReportLayout') IS NULL
    CREATE TABLE fx.ReportLayout (
        LayoutId     int IDENTITY(1,1) NOT NULL CONSTRAINT PK_FxReportLayout PRIMARY KEY,
        Code         varchar(20)    NOT NULL CONSTRAINT UQ_FxReportLayout_Code UNIQUE,   -- L0001, given by the system
        Name         nvarchar(100)  NOT NULL CONSTRAINT UQ_FxReportLayout_Name UNIQUE,
        Description  nvarchar(300)  NULL,
        Category     varchar(10)    NOT NULL CONSTRAINT DF_FxReportLayout_Cat DEFAULT ('MIS'),   -- PATIENT, MIS, LABEL, LETTER
        Definition   nvarchar(max)  NOT NULL CONSTRAINT CK_FxReportLayout_Json CHECK (ISJSON(Definition) = 1),
        Roles        varchar(400)   NULL,      -- who may run it; empty = anyone who may see the data
        Version      int            NOT NULL CONSTRAINT DF_FxReportLayout_Ver DEFAULT (1),
        IsActive     bit            NOT NULL CONSTRAINT DF_FxReportLayout_Active DEFAULT (1),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_FxReportLayout_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        UpdatedAt    datetime2(3)   NULL,
        UpdatedBy    varchar(50)    NULL
    );
GO
IF OBJECT_ID('fx.ReportLayoutVersion') IS NULL
    CREATE TABLE fx.ReportLayoutVersion (
        LayoutId     int            NOT NULL CONSTRAINT FK_FxReportLayoutVersion REFERENCES fx.ReportLayout (LayoutId),
        Version      int            NOT NULL,
        Name         nvarchar(100)  NOT NULL,
        Definition   nvarchar(max)  NOT NULL,
        Note         nvarchar(200)  NULL,
        SavedAt      datetime2(3)   NOT NULL CONSTRAINT DF_FxReportLayoutVersion_At DEFAULT (sysutcdatetime()),
        SavedBy      varchar(50)    NOT NULL,
        CONSTRAINT PK_FxReportLayoutVersion PRIMARY KEY (LayoutId, Version)
    );
GO
MERGE sec.Permission AS t
USING (VALUES ('fx.layouts.design', 'STUDIO', N'Design report layouts (page designer)')) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, 'fx.layouts.design' FROM sec.Role r
 WHERE r.Code = 'ADMIN' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = 'fx.layouts.design');
GO
PRINT 'Change 077 done: report layouts.';
GO
