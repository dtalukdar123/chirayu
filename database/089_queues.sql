/* =====================================================================
   Change 089: Queue Display - lab and pharmacy queues.
     opd.RegToken now serves three queues (QueueCode):
       REG    registration counters (change 088): R, B, E, A tokens
       LAB    sample collection: L tokens, given to a patient whose tests are billed; called to a
              collection room; closed by itself when all the patient's samples are collected
       PHARM  pharmacy pickup: P tokens, given when a prescription is handed in; "Ready" calls it
              to the counter; closed when the medicines are handed over
     Permission phm.counter: Pharmacy: pickup counter queue.
   Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF COL_LENGTH('opd.RegToken', 'QueueCode') IS NULL
    ALTER TABLE opd.RegToken ADD QueueCode varchar(5) NOT NULL CONSTRAINT DF_RegToken_Queue DEFAULT ('REG');
GO
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_RegToken_Prefix' AND definition NOT LIKE '%''L''%')
BEGIN
    ALTER TABLE opd.RegToken DROP CONSTRAINT CK_RegToken_Prefix;
    ALTER TABLE opd.RegToken ADD CONSTRAINT CK_RegToken_Prefix CHECK (Prefix IN ('R', 'B', 'E', 'A', 'L', 'P'));
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_RegToken_Queue')
    ALTER TABLE opd.RegToken ADD CONSTRAINT CK_RegToken_Queue CHECK (QueueCode IN ('REG', 'LAB', 'PHARM'));
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_RegToken_Queue' AND object_id = OBJECT_ID('opd.RegToken'))
    CREATE INDEX IX_RegToken_Queue ON opd.RegToken (FacilityId, TokenDate, QueueCode, Status) INCLUDE (Uhid);
GO
MERGE sec.Permission AS t
USING (VALUES ('phm.counter', 'SCM', N'Pharmacy: pickup counter queue')) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN MATCHED THEN UPDATE SET Name = s.Name
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT DISTINCT rp.RoleId, 'phm.counter' FROM sec.RolePermission rp
 WHERE rp.PermissionCode = 'phm.ipissue' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = rp.RoleId AND x.PermissionCode = 'phm.counter');
GO
PRINT 'Change 089 done: lab and pharmacy queues.';
GO
