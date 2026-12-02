/* =====================================================================
   Change 012: Studio data lists - choices pulled from the database.
   Run once against the HMIS database after 011. Safe to run again.

   - fx.DataList      a named, approved query that returns choices (code, name, optional info and sort).
                      Designed forms use it for drop-downs, buttons, tick lists and the new
                      "Type and search" field. Forms never carry SQL; they name the data list by its code.
   - Permission fx.datalists.design (ADMIN only by default: writing queries can expose any data).
   - Four sample data lists to start from.

   The query contract (checked by the API before saving):
     - one SELECT statement (no ; no ORDER BY, no INSERT/UPDATE/DELETE/EXEC/INTO ...)
     - returns a column named code and a column named name; may also return info (shown under the name)
       and sort (used for ordering, otherwise by name)
     - may use @facilityId (the user's hospital), @parent (the value of the "filter by" field) and @today
     - cannot read the sec (logins, passwords) or audit schemas, or system views
   Queries run inside a transaction that is always rolled back, with a 5-second limit. For extra safety,
   point ConnectionStrings:HmisReadOnly at the read-only login created at the end of this script.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID('fx.DataList') IS NULL
BEGIN
    CREATE TABLE fx.DataList (
        DataListId   int IDENTITY(1,1) NOT NULL CONSTRAINT PK_FxDataList PRIMARY KEY,
        Code         varchar(20)    NOT NULL CONSTRAINT UQ_FxDataList_Code UNIQUE,   -- DL0001, given by the system
        Name         nvarchar(100)  NOT NULL CONSTRAINT UQ_FxDataList_Name UNIQUE,
        Description  nvarchar(300)  NULL,
        QueryText    nvarchar(max)  NOT NULL,
        ParentLabel  nvarchar(60)   NULL,      -- what @parent stands for, e.g. "Department"; NULL = the query does not use it
        HasInfo      bit            NOT NULL CONSTRAINT DF_FxDataList_Info DEFAULT (0),   -- query returns an info column
        HasSort      bit            NOT NULL CONSTRAINT DF_FxDataList_Sort DEFAULT (0),   -- query returns a sort column
        Roles        varchar(400)   NULL,      -- role codes, comma separated; empty = every signed-in user
        IsActive     bit            NOT NULL CONSTRAINT DF_FxDataList_Active DEFAULT (1),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_FxDataList_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        UpdatedAt    datetime2(3)   NULL,
        UpdatedBy    varchar(50)    NULL
    );
END
GO

-- Permission, given to ADMIN
MERGE sec.Permission AS t
USING (VALUES ('fx.datalists.design', 'STUDIO', N'Write data lists (queries that fill drop-downs and search fields)')) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, 'fx.datalists.design' FROM sec.Role r
 WHERE r.Code = 'ADMIN' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = 'fx.datalists.design');
GO

-- Sample data lists (added only when missing)
MERGE fx.DataList AS t
USING (VALUES
    ('DL0001', N'Clinical departments', N'Active clinical departments of the hospital.', NULL, 0,
     N'SELECT d.DepartmentId AS code, d.Name AS name
  FROM core.Department d
 WHERE d.FacilityId = @facilityId AND d.IsActive = 1 AND d.Kind = ''CLINICAL'''),
    ('DL0002', N'Doctors (by department)', N'Active doctors. Set "Filter by" to a Department field to show only that department''s doctors.', N'Department', 1,
     N'SELECT d.DoctorId AS code, d.FullName AS name, CONCAT_WS('' - '', d.Designation, dep.Name) AS info
  FROM opd.Doctor d
  JOIN core.Department dep ON dep.DepartmentId = d.DepartmentId
 WHERE d.FacilityId = @facilityId AND d.IsActive = 1
   AND (@parent IS NULL OR d.DepartmentId = TRY_CAST(@parent AS int))'),
    ('DL0003', N'Services', N'Active billable services with their hospital price.', NULL, 1,
     N'SELECT s.Code AS code, s.Name AS name, CONCAT(s.Code, '' - Rs '', CAST(s.Price AS varchar(20))) AS info
  FROM bill.Service s
 WHERE s.FacilityId = @facilityId AND s.IsActive = 1'),
    ('DL0004', N'Employees', N'Active employees with their code and department.', NULL, 1,
     N'SELECT e.EmployeeId AS code, CONCAT_WS('' '', e.FirstName, e.MiddleName, e.LastName) AS name,
       CONCAT_WS('' - '', e.EmpCode, dep.Name) AS info
  FROM hr.Employee e
  JOIN core.Department dep ON dep.DepartmentId = e.DepartmentId
 WHERE e.FacilityId = @facilityId AND e.IsActive = 1')
) AS s (Code, Name, Description, ParentLabel, HasInfo, QueryText)
ON t.Code = s.Code OR t.Name = s.Name
WHEN NOT MATCHED THEN INSERT (Code, Name, Description, QueryText, ParentLabel, HasInfo, HasSort, CreatedBy)
     VALUES (s.Code, s.Name, s.Description, s.QueryText, s.ParentLabel, s.HasInfo, 0, 'setup');
GO

-- Keep the running number ahead of the sample codes, so new data lists continue from DL0005.
DECLARE @maxNo int = (SELECT MAX(TRY_CAST(SUBSTRING(Code, 3, 10) AS int)) FROM fx.DataList WHERE Code LIKE 'DL[0-9]%');
IF @maxNo IS NOT NULL
BEGIN
    IF EXISTS (SELECT 1 FROM fx.Counter WHERE Kind = 'DATALIST' AND Period = '-')
        UPDATE fx.Counter SET LastNumber = @maxNo WHERE Kind = 'DATALIST' AND Period = '-' AND LastNumber < @maxNo;
    ELSE
        INSERT fx.Counter (Kind, Period, LastNumber) VALUES ('DATALIST', '-', @maxNo);
END
GO

/* ---------------------------------------------------------------------
   Optional, recommended on the live server: a read-only login for data lists.
   Run as a DBA (change the password), then set the connection string
   ConnectionStrings:HmisReadOnly (env ConnectionStrings__HmisReadOnly) to use it.

   CREATE LOGIN hmis_lists WITH PASSWORD = '<a long random password>';
   CREATE USER  hmis_lists FOR LOGIN hmis_lists;
   ALTER ROLE db_datareader ADD MEMBER hmis_lists;
   DENY SELECT ON SCHEMA::sec   TO hmis_lists;
   DENY SELECT ON SCHEMA::audit TO hmis_lists;
   --------------------------------------------------------------------- */

PRINT 'Change 012 (Studio data lists) applied.';
