/* =====================================================================
   Change 065: OP packages (e.g. Master health check-up = CBC + Lipid profile + ECG + Chest X-ray).
   An OP package is a service of group OPPKG billed on the OP bill at its own price; the services in it
   go on the same bill at ₹0 ("in package …"), so the lab gets its tests and every service is on record.
   - bill.Package.PackageType: IP (in-patient package, change 049) or OP.
   - bill.PackageRule.Qty: how many of a service an OP package holds.
   Run after 064. Safe to run again.
   ===================================================================== */
IF COL_LENGTH('bill.Package', 'PackageType') IS NULL
    ALTER TABLE bill.Package ADD PackageType varchar(2) NOT NULL CONSTRAINT DF_BillPackage_Type DEFAULT ('IP')
        CONSTRAINT CK_BillPackage_Type CHECK (PackageType IN ('IP', 'OP'));
GO
IF COL_LENGTH('bill.PackageRule', 'Qty') IS NULL
    ALTER TABLE bill.PackageRule ADD Qty smallint NOT NULL CONSTRAINT DF_BillPackageRule_Qty DEFAULT (1)
        CONSTRAINT CK_BillPackageRule_Qty CHECK (Qty BETWEEN 1 AND 99);
GO
MERGE core.LookupValue AS t
USING (VALUES ('SERVICE_GROUP', 'OPPKG', N'OP packages', 141)) AS s (TypeCode, Code, Name, SortOrder)
ON t.TypeCode = s.TypeCode AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, CreatedBy) VALUES (s.TypeCode, s.Code, s.Name, s.SortOrder, 'change-065');
GO
PRINT 'Change 065 done: OP packages.';
GO
