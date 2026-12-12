/* CI only: a ward with beds, a doctor, pharmacy items with stock, priced services. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @fac int = (SELECT FacilityId FROM core.Facility WHERE Code = 'JMCHRC');
UPDATE sec.AppUser SET MustChangePassword = 0 WHERE Username = 'admin';

IF NOT EXISTS (SELECT 1 FROM core.Department WHERE FacilityId = @fac AND Code = 'CI-MED')
    INSERT core.Department (FacilityId, Code, Name, Kind, CreatedBy) VALUES (@fac, 'CI-MED', N'General Medicine (CI)', 'CLINICAL', 'ci');
DECLARE @dep int = (SELECT DepartmentId FROM core.Department WHERE FacilityId = @fac AND Code = 'CI-MED');
IF NOT EXISTS (SELECT 1 FROM opd.Doctor WHERE Code = 'CI-DOC')
    INSERT opd.Doctor (FacilityId, Code, FullName, DepartmentId, CreatedBy) VALUES (@fac, 'CI-DOC', N'Asha Verma', @dep, 'ci');

INSERT ipd.Building (FacilityId, Code, Name, CreatedBy) VALUES (@fac, 'BLD01', N'Main block', 'ci');
INSERT ipd.Floor (BuildingId, LevelNo, Name, CreatedBy) VALUES (SCOPE_IDENTITY(), 1, N'1st floor', 'ci');
DECLARE @floor int = SCOPE_IDENTITY();
DECLARE @ph int = (SELECT TOP 1 StoreId FROM scm.Store WHERE IsSaleCounter = 1);
INSERT scm.Store (FacilityId, Code, Name, StoreType, IndentToStoreId, CreatedBy) VALUES (@fac, 'ST900', N'Ward 1 store', 'SUB', @ph, 'ci');
DECLARE @ws int = SCOPE_IDENTITY();
INSERT ipd.NursingStation (FacilityId, Code, Name, FloorId, StoreId, CreatedBy) VALUES (@fac, 'NS001', N'Station 1', @floor, @ws, 'ci');
DECLARE @ns int = SCOPE_IDENTITY();
INSERT ipd.BedType (FacilityId, Code, Name, WardClassCode, CreatedBy) VALUES (@fac, 'BT01', N'General bed', 'GENERAL', 'ci');
DECLARE @bt int = SCOPE_IDENTITY();
INSERT ipd.Ward (FacilityId, Code, Name, FloorId, CategoryCode, NursingStationId, DefaultBedTypeId, CreatedBy) VALUES (@fac, 'MW1', N'Medical ward 1', @floor, 'GENERAL', @ns, @bt, 'ci');
INSERT ipd.Room (WardId, RoomNo, CreatedBy) VALUES (SCOPE_IDENTITY(), '101', 'ci');
DECLARE @room int = SCOPE_IDENTITY();
INSERT ipd.Bed (FacilityId, RoomId, Label, Code, BedTypeId, CreatedBy) VALUES (@fac, @room, 'A', 'MW1-101-A', @bt, 'ci'), (@fac, @room, 'B', 'MW1-101-B', @bt, 'ci'), (@fac, @room, 'C', 'MW1-101-C', @bt, 'ci');

-- the bed's daily charge, priced
DECLARE @bedSvc int = (SELECT TOP 1 ServiceId FROM bill.Service WHERE FacilityId = @fac AND IsActive = 1 AND ChargeUnit = 'DAY' AND Code <> 'IPVISIT');
IF @bedSvc IS NULL
BEGIN
    INSERT bill.Service (FacilityId, Code, Name, GroupCode, Price, ChargeUnit, CreatedBy) VALUES (@fac, 'CIBED', N'Bed charges (CI)', 'MISC', 1200, 'DAY', 'ci');
    SET @bedSvc = SCOPE_IDENTITY();
END
UPDATE bill.Service SET Price = 1200 WHERE ServiceId = @bedSvc;
INSERT ipd.BedTypeCharge (BedTypeId, ServiceId, ChargeWhen) VALUES (@bt, @bedSvc, 'DAILY');
INSERT bill.Service (FacilityId, Code, Name, GroupCode, Price, CreatedBy) VALUES (@fac, 'CICBC', N'Complete blood count (CI)', 'LAB', 350, 'ci');

-- pharmacy items with stock in the selling pharmacy: two batches of the tablet (different expiry and MRP)
DECLARE @catDrug int = (SELECT TOP 1 CategoryId FROM scm.ItemCategory WHERE ItemType = 'DRUG');
DECLARE @catCons int = (SELECT TOP 1 CategoryId FROM scm.ItemCategory WHERE ItemType = 'CONSUMABLE');
INSERT scm.Item (Code, Name, GenericName, CategoryId, PurchaseUom, PackSize, IssueUom, CreatedBy, IpDiscountPercent) VALUES ('ITMCI0001', N'Pantocid 40 mg tablet', N'Pantoprazole 40 mg', @catDrug, 'STRIP', 10, 'TAB', 'ci', 10);
DECLARE @tab int = SCOPE_IDENTITY();
INSERT scm.Item (Code, Name, GenericName, CategoryId, PurchaseUom, PackSize, IssueUom, CreatedBy) VALUES ('ITMCI0002', N'IV cannula 20G', NULL, @catCons, 'BOX', 100, 'NOS', 'ci');
DECLARE @can int = SCOPE_IDENTITY();
INSERT scm.StockBatch (StoreId, ItemId, BatchNo, ExpiryDate, UnitMrp, UnitCost, Qty) VALUES
    (@ph, @tab, 'B-EARLY', DATEADD(month, 6, CAST(GETDATE() AS date)), 10.00, 6.00, 4),
    (@ph, @tab, 'B-LATE', DATEADD(month, 18, CAST(GETDATE() AS date)), 12.00, 7.00, 100),
    (@ph, @can, '', NULL, 45.00, 20.00, 50);
PRINT 'CI seed done';
