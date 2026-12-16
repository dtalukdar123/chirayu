/* =====================================================================
   Change 066: OP packages with department consultations and a price for each item.
   - bill.PackageRule.Price: the item's share of the package price (shares add up to the package price),
     so package revenue can be counted by service and department.
   - bill.PackageRule.DepartmentId: a consultation in a department (e.g. Gynaecology); the doctor is
     chosen at the OP bill and the token is issued with the bill.
   - bill.BillLine.PackageLineNo / PackageShare: on a bill, the package line an item belongs to and the
     item's share of what was actually charged for the package (after discount).
   Run after 065. Safe to run again.
   ===================================================================== */
IF COL_LENGTH('bill.PackageRule', 'Price') IS NULL
    ALTER TABLE bill.PackageRule ADD Price decimal(12,2) NULL CONSTRAINT CK_BillPackageRule_Price CHECK (Price >= 0),
        DepartmentId int NULL CONSTRAINT FK_BillPackageRule_Department REFERENCES core.Department (DepartmentId);
GO
IF COL_LENGTH('bill.BillLine', 'PackageLineNo') IS NULL
    ALTER TABLE bill.BillLine ADD PackageLineNo smallint NULL, PackageShare decimal(12,2) NULL;
GO
PRINT 'Change 066 done: OP package shares and consultations.';
GO
