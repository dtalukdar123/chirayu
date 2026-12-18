/* =====================================================================
   Change 075: Whose patients a user may see in the Doctor Workbench.
   - A login linked to a doctor sees that doctor's own patients (and patients referred to them or their department),
     plus what is given here: the whole of their own department (a head of department), other departments, chosen doctors,
     or all doctors.
   - A login not linked to a doctor (a nurse, the medical records desk, a manager) sees all doctors unless limited here.
   - Admin, and the new permission emr.alldoctors (e.g. the medical superintendent), always see all doctors.
   - Set in Masters › Doctor workbench access.
   Run after 074. Safe to run again.
   ===================================================================== */
IF OBJECT_ID('emr.DoctorAccess') IS NULL
    CREATE TABLE emr.DoctorAccess (
        UserId         int           NOT NULL CONSTRAINT PK_EmrDoctorAccess PRIMARY KEY CONSTRAINT FK_EmrDoctorAccess_User REFERENCES sec.AppUser (UserId) ON DELETE CASCADE,
        AllDoctors     bit           NOT NULL CONSTRAINT DF_EmrDoctorAccess_All DEFAULT (0),
        OwnDepartment  bit           NOT NULL CONSTRAINT DF_EmrDoctorAccess_Dept DEFAULT (0),   -- head of department: every doctor of their own department
        UpdatedAt      datetime2(3)  NOT NULL CONSTRAINT DF_EmrDoctorAccess_At DEFAULT (sysutcdatetime()),
        UpdatedBy      varchar(50)   NOT NULL
    );
GO
IF OBJECT_ID('emr.DoctorAccessItem') IS NULL
BEGIN
    CREATE TABLE emr.DoctorAccessItem (
        ItemId        int IDENTITY(1,1) NOT NULL CONSTRAINT PK_EmrDoctorAccessItem PRIMARY KEY,
        UserId        int           NOT NULL CONSTRAINT FK_EmrDoctorAccessItem_Access REFERENCES emr.DoctorAccess (UserId) ON DELETE CASCADE,
        DepartmentId  int           NULL CONSTRAINT FK_EmrDoctorAccessItem_Dept REFERENCES core.Department (DepartmentId),
        DoctorId      int           NULL CONSTRAINT FK_EmrDoctorAccessItem_Doctor REFERENCES opd.Doctor (DoctorId),
        CONSTRAINT CK_EmrDoctorAccessItem CHECK ((DepartmentId IS NULL AND DoctorId IS NOT NULL) OR (DepartmentId IS NOT NULL AND DoctorId IS NULL))
    );
    CREATE INDEX IX_EmrDoctorAccessItem_User ON emr.DoctorAccessItem (UserId);
END
GO

MERGE sec.Permission AS t
USING (VALUES ('emr.alldoctors', 'EMR', N'Doctor workbench: see every doctor''s patients', 40)) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, 'emr.alldoctors' FROM sec.Role r
 WHERE r.Code = 'ADMIN' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = 'emr.alldoctors');
GO
PRINT 'Change 075 done: doctor workbench access.';
GO
