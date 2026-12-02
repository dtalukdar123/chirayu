/* =====================================================================
   Change 019: Stores and purchase (SCM), stage 1: masters and stock.
   Run once against the HMIS database after 018. Safe to run again.

   New schema scm:
   - scm.Store            stores: main store, pharmacy, sub-stores, department / ward stores
   - scm.UserStore        which stores each user works in
   - scm.ItemCategory     item categories (medicines, surgical consumables, implants, reagents, general ...)
   - scm.Manufacturer     manufacturers / marketers
   - scm.Item             the item master: one list for drugs, consumables and general items
   - scm.ItemStoreLevel   reorder / min / max level and rack of an item in a store
   - scm.Vendor           suppliers
   - scm.PoApprovalLevel  purchase order approval by amount (used from stage 2)
   - scm.StockBatch       stock on hand: one row per store, item, batch, expiry and MRP
   - scm.StockTxn         every stock movement (the stock ledger)
   - scm.StockEntry(+Line) opening stock entries
   Quantities are kept in the item's issue unit (e.g. tablets); a pack (e.g. a strip of 10) is PackSize issue units.
   Lists: ITEM_UOM, DRUG_SCHEDULE, VENDOR_TYPE.
   Permissions: scm.masters, scm.stock.view, scm.opening.
   Roles: STORE_KEEPER, PHARMACIST, PURCHASE_OFFICER, PURCHASE_HEAD.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF SCHEMA_ID('scm') IS NULL EXEC('CREATE SCHEMA scm');
GO

/* ---------------- lists */
MERGE core.LookupType AS t
USING (VALUES ('ITEM_UOM', N'Item units and packs'), ('DRUG_SCHEDULE', N'Drug schedules'), ('VENDOR_TYPE', N'Vendor types')) AS s (TypeCode, Name)
ON t.TypeCode = s.TypeCode
WHEN NOT MATCHED THEN INSERT (TypeCode, Name, IsSystem) VALUES (s.TypeCode, s.Name, 1);

MERGE core.LookupValue AS t
USING (VALUES
    ('ITEM_UOM', 'NOS', N'Nos', 10), ('ITEM_UOM', 'TAB', N'Tablet', 20), ('ITEM_UOM', 'CAP', N'Capsule', 30), ('ITEM_UOM', 'STRIP', N'Strip', 40),
    ('ITEM_UOM', 'BOX', N'Box', 50), ('ITEM_UOM', 'BOTTLE', N'Bottle', 60), ('ITEM_UOM', 'VIAL', N'Vial', 70), ('ITEM_UOM', 'AMP', N'Ampoule', 80),
    ('ITEM_UOM', 'TUBE', N'Tube', 90), ('ITEM_UOM', 'SACHET', N'Sachet', 100), ('ITEM_UOM', 'ML', N'ml', 110), ('ITEM_UOM', 'LTR', N'Litre', 120),
    ('ITEM_UOM', 'GM', N'Gram', 130), ('ITEM_UOM', 'KG', N'Kg', 140), ('ITEM_UOM', 'PKT', N'Packet', 150), ('ITEM_UOM', 'PAIR', N'Pair', 160),
    ('ITEM_UOM', 'SET', N'Set', 170), ('ITEM_UOM', 'ROLL', N'Roll', 180), ('ITEM_UOM', 'MTR', N'Metre', 190), ('ITEM_UOM', 'BAG', N'Bag', 200),
    ('ITEM_UOM', 'CAN', N'Can', 210), ('ITEM_UOM', 'REAM', N'Ream', 220),
    ('DRUG_SCHEDULE', 'OTC', N'Over the counter', 10), ('DRUG_SCHEDULE', 'G', N'Schedule G', 20), ('DRUG_SCHEDULE', 'H', N'Schedule H', 30),
    ('DRUG_SCHEDULE', 'H1', N'Schedule H1', 40), ('DRUG_SCHEDULE', 'X', N'Schedule X', 50), ('DRUG_SCHEDULE', 'NDPS', N'Narcotic (NDPS)', 60),
    ('VENDOR_TYPE', 'DIST', N'Distributor', 10), ('VENDOR_TYPE', 'MFR', N'Manufacturer', 20), ('VENDOR_TYPE', 'STOCKIST', N'Stockist', 30),
    ('VENDOR_TYPE', 'LOCAL', N'Local supplier', 40), ('VENDOR_TYPE', 'SERVICE', N'Service provider', 50)
) AS s (TypeCode, Code, Name, SortOrder)
ON t.TypeCode = s.TypeCode AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, CreatedBy) VALUES (s.TypeCode, s.Code, s.Name, s.SortOrder, 'change-019');
GO

/* ---------------- stores */
IF OBJECT_ID('scm.Store') IS NULL
    CREATE TABLE scm.Store (
        StoreId             int IDENTITY(1,1) NOT NULL CONSTRAINT PK_ScmStore PRIMARY KEY,
        FacilityId          int            NOT NULL CONSTRAINT FK_ScmStore_Facility REFERENCES core.Facility (FacilityId),
        Code                varchar(10)    NOT NULL CONSTRAINT UQ_ScmStore_Code UNIQUE,     -- ST001, made by the system
        Name                nvarchar(100)  NOT NULL,
        StoreType           varchar(10)    NOT NULL,      -- MAIN, PHARMACY, SUB, DEPT
        DepartmentId        int            NULL CONSTRAINT FK_ScmStore_Department REFERENCES core.Department (DepartmentId),
        IndentToStoreId     int            NULL CONSTRAINT FK_ScmStore_IndentTo REFERENCES scm.Store (StoreId),   -- the store it usually indents from
        CanReceivePurchase  bit            NOT NULL CONSTRAINT DF_ScmStore_Purchase DEFAULT (0),   -- goods from vendors (GRN) can be received here
        IsSaleCounter       bit            NOT NULL CONSTRAINT DF_ScmStore_Sale DEFAULT (0),       -- sells to patients (pharmacy)
        Location            nvarchar(100)  NULL,
        IsActive            bit            NOT NULL CONSTRAINT DF_ScmStore_Active DEFAULT (1),
        CreatedAt           datetime2(3)   NOT NULL CONSTRAINT DF_ScmStore_At DEFAULT (sysutcdatetime()),
        CreatedBy           varchar(50)    NOT NULL,
        UpdatedAt           datetime2(3)   NULL,
        UpdatedBy           varchar(50)    NULL,
        CONSTRAINT UQ_ScmStore_Name UNIQUE (FacilityId, Name),
        CONSTRAINT CK_ScmStore_Type CHECK (StoreType IN ('MAIN', 'PHARMACY', 'SUB', 'DEPT'))
    );
GO
IF OBJECT_ID('scm.UserStore') IS NULL
    CREATE TABLE scm.UserStore (
        UserId   int NOT NULL CONSTRAINT FK_ScmUserStore_User REFERENCES sec.AppUser (UserId) ON DELETE CASCADE,
        StoreId  int NOT NULL CONSTRAINT FK_ScmUserStore_Store REFERENCES scm.Store (StoreId) ON DELETE CASCADE,
        CONSTRAINT PK_ScmUserStore PRIMARY KEY (UserId, StoreId)
    );
GO

/* ---------------- item masters */
IF OBJECT_ID('scm.ItemCategory') IS NULL
    CREATE TABLE scm.ItemCategory (
        CategoryId     int IDENTITY(1,1) NOT NULL CONSTRAINT PK_ScmItemCategory PRIMARY KEY,
        Code           varchar(10)    NOT NULL CONSTRAINT UQ_ScmItemCategory_Code UNIQUE,   -- CAT01, made by the system
        Name           nvarchar(100)  NOT NULL CONSTRAINT UQ_ScmItemCategory_Name UNIQUE,
        ItemType       varchar(12)    NOT NULL,      -- DRUG, CONSUMABLE, IMPLANT, REAGENT, GENERAL
        BatchControl   bit            NOT NULL CONSTRAINT DF_ScmItemCategory_Batch DEFAULT (1),   -- defaults for new items
        ExpiryControl  bit            NOT NULL CONSTRAINT DF_ScmItemCategory_Expiry DEFAULT (1),
        GstPercent     decimal(5,2)   NULL,
        IsActive       bit            NOT NULL CONSTRAINT DF_ScmItemCategory_Active DEFAULT (1),
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_ScmItemCategory_At DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL,
        UpdatedAt      datetime2(3)   NULL,
        UpdatedBy      varchar(50)    NULL,
        CONSTRAINT CK_ScmItemCategory_Type CHECK (ItemType IN ('DRUG', 'CONSUMABLE', 'IMPLANT', 'REAGENT', 'GENERAL'))
    );
GO
IF OBJECT_ID('scm.Manufacturer') IS NULL
    CREATE TABLE scm.Manufacturer (
        ManufacturerId int IDENTITY(1,1) NOT NULL CONSTRAINT PK_ScmManufacturer PRIMARY KEY,
        Code           varchar(10)    NOT NULL CONSTRAINT UQ_ScmManufacturer_Code UNIQUE,   -- MFR0001
        Name           nvarchar(150)  NOT NULL CONSTRAINT UQ_ScmManufacturer_Name UNIQUE,
        IsActive       bit            NOT NULL CONSTRAINT DF_ScmManufacturer_Active DEFAULT (1),
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_ScmManufacturer_At DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL,
        UpdatedAt      datetime2(3)   NULL,
        UpdatedBy      varchar(50)    NULL
    );
GO
IF OBJECT_ID('scm.Item') IS NULL
    CREATE TABLE scm.Item (
        ItemId          int IDENTITY(1,1) NOT NULL CONSTRAINT PK_ScmItem PRIMARY KEY,
        Code            varchar(12)    NOT NULL CONSTRAINT UQ_ScmItem_Code UNIQUE,   -- ITM000001
        Name            nvarchar(200)  NOT NULL CONSTRAINT UQ_ScmItem_Name UNIQUE,   -- brand / trade name with strength and form
        GenericName     nvarchar(250)  NULL,
        CategoryId      int            NOT NULL CONSTRAINT FK_ScmItem_Category REFERENCES scm.ItemCategory (CategoryId),
        ManufacturerId  int            NULL CONSTRAINT FK_ScmItem_Manufacturer REFERENCES scm.Manufacturer (ManufacturerId),
        DrugId          int            NULL CONSTRAINT FK_ScmItem_Drug REFERENCES emr.Drug (DrugId),   -- the prescription drug this item dispenses
        HsnCode         varchar(10)    NULL,
        GstPercent      decimal(5,2)   NOT NULL CONSTRAINT DF_ScmItem_Gst DEFAULT (0),
        PurchaseUom     varchar(20)    NOT NULL,     -- ITEM_UOM: how it is bought (strip, box, bottle)
        PackSize        int            NOT NULL CONSTRAINT DF_ScmItem_Pack DEFAULT (1),   -- issue units in one purchase pack
        IssueUom        varchar(20)    NOT NULL,     -- ITEM_UOM: how it is issued and counted (tablet, nos, ml)
        BatchControl    bit            NOT NULL CONSTRAINT DF_ScmItem_Batch DEFAULT (1),
        ExpiryControl   bit            NOT NULL CONSTRAINT DF_ScmItem_Expiry DEFAULT (1),
        ScheduleCode    varchar(20)    NULL,         -- DRUG_SCHEDULE
        IsColdChain     bit            NOT NULL CONSTRAINT DF_ScmItem_Cold DEFAULT (0),
        IsSaleable      bit            NOT NULL CONSTRAINT DF_ScmItem_Sale DEFAULT (1),   -- can be sold or charged to patients
        ReorderLevel    decimal(14,3)  NULL,         -- hospital-wide defaults; a store can have its own
        MinLevel        decimal(14,3)  NULL,
        MaxLevel        decimal(14,3)  NULL,
        Remarks         nvarchar(300)  NULL,
        IsActive        bit            NOT NULL CONSTRAINT DF_ScmItem_Active DEFAULT (1),
        CreatedAt       datetime2(3)   NOT NULL CONSTRAINT DF_ScmItem_At DEFAULT (sysutcdatetime()),
        CreatedBy       varchar(50)    NOT NULL,
        UpdatedAt       datetime2(3)   NULL,
        UpdatedBy       varchar(50)    NULL,
        CONSTRAINT CK_ScmItem_Pack CHECK (PackSize BETWEEN 1 AND 100000),
        CONSTRAINT CK_ScmItem_Gst CHECK (GstPercent BETWEEN 0 AND 40)
    );
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ScmItem_Generic')
    CREATE INDEX IX_ScmItem_Generic ON scm.Item (GenericName);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ScmItem_Drug')
    CREATE INDEX IX_ScmItem_Drug ON scm.Item (DrugId) WHERE DrugId IS NOT NULL;
GO
IF OBJECT_ID('scm.ItemStoreLevel') IS NULL
    CREATE TABLE scm.ItemStoreLevel (
        StoreId       int            NOT NULL CONSTRAINT FK_ScmLevel_Store REFERENCES scm.Store (StoreId),
        ItemId        int            NOT NULL CONSTRAINT FK_ScmLevel_Item REFERENCES scm.Item (ItemId),
        ReorderLevel  decimal(14,3)  NULL,
        MinLevel      decimal(14,3)  NULL,
        MaxLevel      decimal(14,3)  NULL,
        RackNo        nvarchar(30)   NULL,
        CONSTRAINT PK_ScmItemStoreLevel PRIMARY KEY (StoreId, ItemId)
    );
GO

/* ---------------- vendors */
IF OBJECT_ID('scm.Vendor') IS NULL
    CREATE TABLE scm.Vendor (
        VendorId           int IDENTITY(1,1) NOT NULL CONSTRAINT PK_ScmVendor PRIMARY KEY,
        Code               varchar(10)    NOT NULL CONSTRAINT UQ_ScmVendor_Code UNIQUE,   -- VEN0001
        Name               nvarchar(150)  NOT NULL CONSTRAINT UQ_ScmVendor_Name UNIQUE,
        VendorType         varchar(20)    NULL,      -- VENDOR_TYPE
        Gstin              varchar(15)    NULL,
        Pan                varchar(10)    NULL,
        AddressLine        nvarchar(250)  NULL,
        City               nvarchar(80)   NULL,
        StateCode          varchar(20)    NULL,      -- STATE (decides CGST + SGST or IGST)
        Pin                varchar(10)    NULL,
        ContactPerson      nvarchar(100)  NULL,
        Mobile             varchar(15)    NULL,
        Phone              varchar(20)    NULL,
        Email              varchar(120)   NULL,
        DrugLicenceNo      nvarchar(100)  NULL,
        DrugLicenceValidTill date         NULL,
        CreditDays         smallint       NULL,
        PaymentTerms       nvarchar(200)  NULL,
        BankName           nvarchar(100)  NULL,
        BankAccountNo      varchar(30)    NULL,
        BankIfsc           varchar(11)    NULL,
        Remarks            nvarchar(300)  NULL,
        IsActive           bit            NOT NULL CONSTRAINT DF_ScmVendor_Active DEFAULT (1),
        CreatedAt          datetime2(3)   NOT NULL CONSTRAINT DF_ScmVendor_At DEFAULT (sysutcdatetime()),
        CreatedBy          varchar(50)    NOT NULL,
        UpdatedAt          datetime2(3)   NULL,
        UpdatedBy          varchar(50)    NULL,
        CONSTRAINT CK_ScmVendor_Credit CHECK (CreditDays IS NULL OR CreditDays BETWEEN 0 AND 365)
    );
GO

/* ---------------- PO approval by amount (used by purchase orders, stage 2) */
IF OBJECT_ID('scm.PoApprovalLevel') IS NULL
    CREATE TABLE scm.PoApprovalLevel (
        LevelId     int IDENTITY(1,1) NOT NULL CONSTRAINT PK_ScmPoApprovalLevel PRIMARY KEY,
        FacilityId  int            NOT NULL CONSTRAINT FK_ScmPoLevel_Facility REFERENCES core.Facility (FacilityId),
        LevelNo     tinyint        NOT NULL,
        Name        nvarchar(60)   NOT NULL,            -- e.g. Purchase head
        RoleCode    varchar(30)    NOT NULL CONSTRAINT FK_ScmPoLevel_Role REFERENCES sec.Role (Code),
        FromAmount  decimal(14,2)  NOT NULL,            -- a PO of this value or more needs this level ...
        IsActive    bit            NOT NULL CONSTRAINT DF_ScmPoLevel_Active DEFAULT (1),
        UpdatedAt   datetime2(3)   NULL,
        UpdatedBy   varchar(50)    NULL,
        CONSTRAINT UQ_ScmPoLevel UNIQUE (FacilityId, LevelNo)
    );
GO

/* ---------------- stock */
IF OBJECT_ID('scm.StockBatch') IS NULL
    CREATE TABLE scm.StockBatch (
        BatchId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_ScmStockBatch PRIMARY KEY,
        StoreId     int            NOT NULL CONSTRAINT FK_ScmBatch_Store REFERENCES scm.Store (StoreId),
        ItemId      int            NOT NULL CONSTRAINT FK_ScmBatch_Item REFERENCES scm.Item (ItemId),
        BatchNo     nvarchar(40)   NOT NULL,           -- '' for items without batch control
        ExpiryDate  date           NULL,
        UnitMrp     decimal(14,4)  NOT NULL,           -- per issue unit
        UnitCost    decimal(14,4)  NOT NULL,           -- landed cost per issue unit (weighted average within the batch)
        Qty         decimal(14,3)  NOT NULL,           -- in issue units
        UpdatedAt   datetime2(3)   NOT NULL CONSTRAINT DF_ScmBatch_At DEFAULT (sysutcdatetime()),
        RowVer      rowversion,
        CONSTRAINT UQ_ScmStockBatch UNIQUE (StoreId, ItemId, BatchNo, ExpiryDate, UnitMrp),
        CONSTRAINT CK_ScmBatch_Qty CHECK (Qty >= 0)
    );
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ScmBatch_Item')
    CREATE INDEX IX_ScmBatch_Item ON scm.StockBatch (ItemId, StoreId) INCLUDE (Qty, ExpiryDate);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ScmBatch_Expiry')
    CREATE INDEX IX_ScmBatch_Expiry ON scm.StockBatch (ExpiryDate) INCLUDE (StoreId, ItemId, Qty) WHERE Qty > 0;
GO
IF OBJECT_ID('scm.StockTxn') IS NULL
    CREATE TABLE scm.StockTxn (
        TxnId       bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_ScmStockTxn PRIMARY KEY,
        FacilityId  int            NOT NULL,
        StoreId     int            NOT NULL CONSTRAINT FK_ScmTxn_Store REFERENCES scm.Store (StoreId),
        ItemId      int            NOT NULL CONSTRAINT FK_ScmTxn_Item REFERENCES scm.Item (ItemId),
        BatchId     bigint         NOT NULL CONSTRAINT FK_ScmTxn_Batch REFERENCES scm.StockBatch (BatchId),
        TxnAt       datetime2(3)   NOT NULL CONSTRAINT DF_ScmTxn_At DEFAULT (sysutcdatetime()),
        TxnType     varchar(12)    NOT NULL,   -- OPENING, GRN, PUR_RETURN, ISSUE_OUT, ISSUE_IN, RET_OUT, RET_IN, ADJ_PLUS, ADJ_MINUS, SALE, SALE_RETURN, CONSUME
        RefType     varchar(12)    NOT NULL,   -- the document: OPENING, GRN, ISSUE ...
        RefId       bigint         NOT NULL,
        RefNo       varchar(30)    NOT NULL,
        QtyIn       decimal(14,3)  NOT NULL CONSTRAINT DF_ScmTxn_In DEFAULT (0),
        QtyOut      decimal(14,3)  NOT NULL CONSTRAINT DF_ScmTxn_Out DEFAULT (0),
        UnitCost    decimal(14,4)  NOT NULL,
        BalanceAfter decimal(14,3) NOT NULL,   -- batch balance after this movement
        CreatedBy   varchar(50)    NOT NULL
    );
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ScmTxn_Item')
    CREATE INDEX IX_ScmTxn_Item ON scm.StockTxn (ItemId, StoreId, TxnAt);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ScmTxn_Ref')
    CREATE INDEX IX_ScmTxn_Ref ON scm.StockTxn (RefType, RefId);
GO

IF OBJECT_ID('scm.StockEntry') IS NULL
    CREATE TABLE scm.StockEntry (
        EntryId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_ScmStockEntry PRIMARY KEY,
        EntryNo     varchar(30)    NOT NULL CONSTRAINT UQ_ScmStockEntry_No UNIQUE,   -- OS/26-27/000001
        FacilityId  int            NOT NULL CONSTRAINT FK_ScmEntry_Facility REFERENCES core.Facility (FacilityId),
        StoreId     int            NOT NULL CONSTRAINT FK_ScmEntry_Store REFERENCES scm.Store (StoreId),
        EntryType   varchar(10)    NOT NULL CONSTRAINT DF_ScmEntry_Type DEFAULT ('OPENING'),
        EntryDate   date           NOT NULL,
        Remarks     nvarchar(500)  NULL,
        TotalValue  decimal(16,2)  NOT NULL,
        CreatedAt   datetime2(3)   NOT NULL CONSTRAINT DF_ScmEntry_At DEFAULT (sysutcdatetime()),
        CreatedBy   varchar(50)    NOT NULL,
        CONSTRAINT CK_ScmEntry_Type CHECK (EntryType IN ('OPENING'))
    );
GO
IF OBJECT_ID('scm.StockEntryLine') IS NULL
    CREATE TABLE scm.StockEntryLine (
        EntryId     bigint         NOT NULL CONSTRAINT FK_ScmEntryLine_Entry REFERENCES scm.StockEntry (EntryId),
        LineNum     smallint       NOT NULL,
        ItemId      int            NOT NULL CONSTRAINT FK_ScmEntryLine_Item REFERENCES scm.Item (ItemId),
        BatchId     bigint         NOT NULL CONSTRAINT FK_ScmEntryLine_Batch REFERENCES scm.StockBatch (BatchId),
        BatchNo     nvarchar(40)   NOT NULL,
        ExpiryDate  date           NULL,
        Qty         decimal(14,3)  NOT NULL,     -- issue units
        UnitCost    decimal(14,4)  NOT NULL,
        UnitMrp     decimal(14,4)  NOT NULL,
        CONSTRAINT PK_ScmStockEntryLine PRIMARY KEY (EntryId, LineNum)
    );
GO

/* ---------------- permissions and roles */
MERGE sec.Permission AS t
USING (VALUES
    ('scm.masters',    'SCM', N'Set up stores, items, vendors and PO approval levels', 10),
    ('scm.stock.view', 'SCM', N'See stock, batches, expiry and the stock ledger', 20),
    ('scm.opening',    'SCM', N'Enter opening stock', 30)
) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);

MERGE sec.Role AS t
USING (VALUES
    ('STORE_KEEPER',     N'Store keeper',     N'Runs a store: opening stock, indents, issues, receipts and stock checks'),
    ('PHARMACIST',       N'Pharmacist',       N'Runs the pharmacy store and sells to patients'),
    ('PURCHASE_OFFICER', N'Purchase officer', N'Maintains items and vendors, raises purchase orders and receives goods'),
    ('PURCHASE_HEAD',    N'Purchase head',    N'Approves purchase orders')
) AS s (Code, Name, Description)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, Name, Description, IsSystem, CreatedBy) VALUES (s.Code, s.Name, s.Description, 1, 'change-019');

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode FROM sec.Role r JOIN sec.Permission p ON
       (r.Code = 'ADMIN' AND p.ModuleCode = 'SCM')
    OR (r.Code IN ('STORE_KEEPER', 'PHARMACIST') AND p.PermissionCode IN ('scm.stock.view', 'scm.opening'))
    OR (r.Code IN ('PURCHASE_OFFICER', 'PURCHASE_HEAD') AND p.PermissionCode IN ('scm.masters', 'scm.stock.view'))
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO

/* ---------------- starting data (only when the tables are empty) */
DECLARE @fac int = (SELECT TOP 1 FacilityId FROM core.Facility ORDER BY FacilityId);

IF NOT EXISTS (SELECT 1 FROM scm.Store) AND @fac IS NOT NULL
BEGIN
    INSERT scm.Store (FacilityId, Code, Name, StoreType, CanReceivePurchase, IsSaleCounter, CreatedBy)
    VALUES (@fac, 'ST001', N'Main Store', 'MAIN', 1, 0, 'change-019');
    INSERT scm.Store (FacilityId, Code, Name, StoreType, IndentToStoreId, CanReceivePurchase, IsSaleCounter, CreatedBy)
    VALUES (@fac, 'ST002', N'Central Pharmacy', 'PHARMACY', SCOPE_IDENTITY(), 0, 1, 'change-019');
END;

IF NOT EXISTS (SELECT 1 FROM scm.ItemCategory)
    INSERT scm.ItemCategory (Code, Name, ItemType, BatchControl, ExpiryControl, GstPercent, CreatedBy) VALUES
    ('CAT01', N'Medicines', 'DRUG', 1, 1, 5, 'change-019'),
    ('CAT02', N'IV fluids', 'DRUG', 1, 1, 5, 'change-019'),
    ('CAT03', N'Surgical consumables', 'CONSUMABLE', 1, 1, 5, 'change-019'),
    ('CAT04', N'Sutures', 'CONSUMABLE', 1, 1, 5, 'change-019'),
    ('CAT05', N'Implants', 'IMPLANT', 1, 1, 5, 'change-019'),
    ('CAT06', N'Lab reagents', 'REAGENT', 1, 1, 12, 'change-019'),
    ('CAT07', N'Housekeeping', 'GENERAL', 0, 0, 18, 'change-019'),
    ('CAT08', N'Stationery and printing', 'GENERAL', 0, 0, 12, 'change-019'),
    ('CAT09', N'Linen', 'GENERAL', 0, 0, 5, 'change-019'),
    ('CAT10', N'General items', 'GENERAL', 0, 0, 18, 'change-019');

IF NOT EXISTS (SELECT 1 FROM scm.PoApprovalLevel) AND @fac IS NOT NULL
    INSERT scm.PoApprovalLevel (FacilityId, LevelNo, Name, RoleCode, FromAmount) VALUES
    (@fac, 1, N'Purchase head', 'PURCHASE_HEAD', 0),
    (@fac, 2, N'Administrator (change to MS / CEO)', 'ADMIN', 50000);

/* Items for the medicines in the prescription drug list, so stock can be entered for them.
   Pack size and GST are a starting guess (tablets and capsules in strips of 10): check them in the item master. */
IF NOT EXISTS (SELECT 1 FROM scm.Item)
BEGIN
    DECLARE @cat int = (SELECT CategoryId FROM scm.ItemCategory WHERE Code = 'CAT01');
    INSERT scm.Item (Code, Name, GenericName, CategoryId, DrugId, HsnCode, GstPercent, PurchaseUom, PackSize, IssueUom, BatchControl, ExpiryControl, ScheduleCode, CreatedBy)
    SELECT CONCAT('ITM', RIGHT(CONCAT('000000', ROW_NUMBER() OVER (ORDER BY d.DrugId)), 6)), d.Name, d.Generic, @cat, d.DrugId, '3004', 5,
           CASE d.FormCode WHEN 'TAB' THEN 'STRIP' WHEN 'CAP' THEN 'STRIP' WHEN 'SYP' THEN 'BOTTLE' WHEN 'SUSP' THEN 'BOTTLE' WHEN 'DROP' THEN 'BOTTLE'
                WHEN 'INJ' THEN 'VIAL' WHEN 'INH' THEN 'NOS' WHEN 'OINT' THEN 'TUBE' WHEN 'CREAM' THEN 'TUBE' WHEN 'GEL' THEN 'TUBE' WHEN 'SACHET' THEN 'SACHET' ELSE 'NOS' END,
           CASE WHEN d.FormCode IN ('TAB', 'CAP') THEN 10 ELSE 1 END,
           CASE d.FormCode WHEN 'TAB' THEN 'TAB' WHEN 'CAP' THEN 'CAP' WHEN 'SYP' THEN 'BOTTLE' WHEN 'SUSP' THEN 'BOTTLE' WHEN 'DROP' THEN 'BOTTLE'
                WHEN 'INJ' THEN 'VIAL' WHEN 'OINT' THEN 'TUBE' WHEN 'CREAM' THEN 'TUBE' WHEN 'GEL' THEN 'TUBE' WHEN 'SACHET' THEN 'SACHET' ELSE 'NOS' END,
           1, 1, 'H', 'change-019'
      FROM emr.Drug d
     WHERE d.IsActive = 1 AND NOT EXISTS (SELECT 1 FROM scm.Item i WHERE i.Name = d.Name);
END;

DECLARE @n int = (SELECT COUNT(*) FROM scm.Item);
PRINT CONCAT('Change 019 (stores and purchase, stage 1) applied. Items: ', @n, '.');
GO
