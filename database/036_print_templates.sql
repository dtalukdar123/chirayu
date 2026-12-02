/* =====================================================================
   Change 036: Studio › Print templates.
   Run once after 035. Safe to run again.

   - fx.PrintTemplate   the layout of a printed document: page size and margins, and the blocks on the page
                        (letterhead, title, fields, text, tables, totals, barcode / QR, signatures), as JSON.
                        Document types: PATIENT_CARD, OP_BILL, ADMISSION_SLIP, IP_DEPOSIT, PRESCRIPTION, LAB_REPORT.
                        One template per document type can be the default; FacilityId NULL = every unit,
                        a unit's own default wins over the all-units one. With no default, the built-in print is used.
   - Permission fx.prints.design   "Design print templates" (ADMIN to start with)
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID('fx.PrintTemplate') IS NULL
BEGIN
    CREATE TABLE fx.PrintTemplate (
        TemplateId   int IDENTITY(1,1) NOT NULL CONSTRAINT PK_FxPrintTemplate PRIMARY KEY,
        DocType      varchar(20)    NOT NULL CONSTRAINT CK_FxPrintTemplate_Doc
                         CHECK (DocType IN ('PATIENT_CARD', 'OP_BILL', 'ADMISSION_SLIP', 'IP_DEPOSIT', 'PRESCRIPTION', 'LAB_REPORT')),
        Name         nvarchar(100)  NOT NULL,
        FacilityId   int            NULL,             -- NULL: every unit
        Definition   nvarchar(max)  NOT NULL CONSTRAINT CK_FxPrintTemplate_Def CHECK (ISJSON(Definition) = 1),
        IsDefault    bit            NOT NULL CONSTRAINT DF_FxPrintTemplate_Default DEFAULT (0),
        IsActive     bit            NOT NULL CONSTRAINT DF_FxPrintTemplate_Active DEFAULT (1),
        Version      int            NOT NULL CONSTRAINT DF_FxPrintTemplate_Version DEFAULT (1),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_FxPrintTemplate_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        UpdatedAt    datetime2(3)   NULL,
        UpdatedBy    varchar(50)    NULL,
        CONSTRAINT UQ_FxPrintTemplate_Name UNIQUE (DocType, Name)
    );
    -- at most one default per document type and unit
    CREATE UNIQUE INDEX UX_FxPrintTemplate_Default ON fx.PrintTemplate (DocType, FacilityId) WHERE IsDefault = 1;
END
GO

MERGE sec.Permission AS t
USING (VALUES ('fx.prints.design', 'STUDIO', N'Design print templates')) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, 'fx.prints.design' FROM sec.Role r
 WHERE r.Code = 'ADMIN' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = 'fx.prints.design');
GO

PRINT 'Change 036 (print templates) applied.';
GO
