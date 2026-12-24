/* =====================================================================
   Change 097: purchase.
     scm.PurchaseRequest / Line   a store asks Purchase to buy items (PRQ)
     scm.PurchaseOrder / Line     an order to a vendor (PO); quantities in purchase packs, rates per pack before GST
     scm.PoApproval               each approval or rejection, level by level (levels in scm.PoApprovalLevel, by PO value)
     scm.Grn / GrnLine            goods received from a vendor against a PO (GRN): batch, expiry, MRP; stock goes in
     scm.PurchaseReturn / Line    stock sent back to a vendor (PRT, a debit note)
     Permissions scm.pr, scm.po, scm.po.approve, scm.grn.
   Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF OBJECT_ID('scm.PurchaseRequest') IS NULL
CREATE TABLE scm.PurchaseRequest (
    PrId         bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_ScmPr PRIMARY KEY,
    PrNo         varchar(30)   NOT NULL CONSTRAINT UQ_ScmPr_No UNIQUE,
    FacilityId   int           NOT NULL CONSTRAINT FK_ScmPr_Facility REFERENCES core.Facility (FacilityId),
    StoreId      int           NOT NULL CONSTRAINT FK_ScmPr_Store REFERENCES scm.Store (StoreId),
    Priority     varchar(10)   NOT NULL CONSTRAINT DF_ScmPr_Priority DEFAULT ('NORMAL'),
    NeededBy     date          NULL,
    Status       varchar(10)   NOT NULL CONSTRAINT DF_ScmPr_Status DEFAULT ('SUBMITTED'),
    Remarks      nvarchar(300) NULL,
    CreatedAt    datetime2(3)  NOT NULL CONSTRAINT DF_ScmPr_At DEFAULT (sysutcdatetime()),
    CreatedBy    varchar(50)   NOT NULL,
    ClosedAt     datetime2(3)  NULL,
    ClosedBy     varchar(50)   NULL,
    CloseReason  nvarchar(200) NULL,
    CONSTRAINT CK_ScmPr_Status CHECK (Status IN ('SUBMITTED', 'PARTIAL', 'ORDERED', 'CLOSED', 'CANCELLED')),
    CONSTRAINT CK_ScmPr_Priority CHECK (Priority IN ('NORMAL', 'URGENT'))
);
GO
IF OBJECT_ID('scm.PurchaseRequestLine') IS NULL
CREATE TABLE scm.PurchaseRequestLine (
    PrId        bigint        NOT NULL CONSTRAINT FK_ScmPrLine_Pr REFERENCES scm.PurchaseRequest (PrId),
    LineNum     smallint      NOT NULL,
    ItemId      int           NOT NULL CONSTRAINT FK_ScmPrLine_Item REFERENCES scm.Item (ItemId),
    Qty         decimal(14,3) NOT NULL,                  -- purchase packs
    OrderedQty  decimal(14,3) NOT NULL CONSTRAINT DF_ScmPrLine_Ordered DEFAULT (0),
    Remarks     nvarchar(200) NULL,
    CONSTRAINT PK_ScmPrLine PRIMARY KEY (PrId, LineNum),
    CONSTRAINT CK_ScmPrLine_Qty CHECK (Qty > 0 AND OrderedQty >= 0)
);
GO
IF OBJECT_ID('scm.PurchaseOrder') IS NULL
CREATE TABLE scm.PurchaseOrder (
    PoId          bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_ScmPo PRIMARY KEY,
    PoNo          varchar(30)   NOT NULL CONSTRAINT UQ_ScmPo_No UNIQUE,
    FacilityId    int           NOT NULL CONSTRAINT FK_ScmPo_Facility REFERENCES core.Facility (FacilityId),
    VendorId      int           NOT NULL CONSTRAINT FK_ScmPo_Vendor REFERENCES scm.Vendor (VendorId),
    StoreId       int           NOT NULL CONSTRAINT FK_ScmPo_Store REFERENCES scm.Store (StoreId),   -- deliver to
    Status        varchar(10)   NOT NULL CONSTRAINT DF_ScmPo_Status DEFAULT ('DRAFT'),
    DeliveryBy    date          NULL,
    PaymentTerms  nvarchar(200) NULL,
    Remarks       nvarchar(500) NULL,
    InterState    bit           NOT NULL CONSTRAINT DF_ScmPo_Igst DEFAULT (0),   -- IGST instead of CGST + SGST
    GrossAmount   decimal(16,2) NOT NULL CONSTRAINT DF_ScmPo_Gross DEFAULT (0),
    DiscountAmount decimal(16,2) NOT NULL CONSTRAINT DF_ScmPo_Disc DEFAULT (0),
    TaxableAmount decimal(16,2) NOT NULL CONSTRAINT DF_ScmPo_Taxable DEFAULT (0),
    GstAmount     decimal(16,2) NOT NULL CONSTRAINT DF_ScmPo_Gst DEFAULT (0),
    RoundOff      decimal(8,2)  NOT NULL CONSTRAINT DF_ScmPo_Round DEFAULT (0),
    NetAmount     decimal(16,2) NOT NULL CONSTRAINT DF_ScmPo_Net DEFAULT (0),
    LevelsNeeded  tinyint       NOT NULL CONSTRAINT DF_ScmPo_Levels DEFAULT (0),
    RejectNote    nvarchar(300) NULL,
    CreatedAt     datetime2(3)  NOT NULL CONSTRAINT DF_ScmPo_At DEFAULT (sysutcdatetime()),
    CreatedBy     varchar(50)   NOT NULL,
    UpdatedAt     datetime2(3)  NULL,
    UpdatedBy     varchar(50)   NULL,
    SubmittedAt   datetime2(3)  NULL,
    ApprovedAt    datetime2(3)  NULL,
    ClosedAt      datetime2(3)  NULL,
    ClosedBy      varchar(50)   NULL,
    CloseReason   nvarchar(200) NULL,
    CONSTRAINT CK_ScmPo_Status CHECK (Status IN ('DRAFT', 'PENDING', 'APPROVED', 'PARTIAL', 'RECEIVED', 'CLOSED', 'CANCELLED'))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ScmPo_Status')
    CREATE INDEX IX_ScmPo_Status ON scm.PurchaseOrder (FacilityId, Status) INCLUDE (VendorId, StoreId, NetAmount);
GO
IF OBJECT_ID('scm.PurchaseOrderLine') IS NULL
CREATE TABLE scm.PurchaseOrderLine (
    PoId          bigint        NOT NULL CONSTRAINT FK_ScmPoLine_Po REFERENCES scm.PurchaseOrder (PoId),
    LineNum       smallint      NOT NULL,
    ItemId        int           NOT NULL CONSTRAINT FK_ScmPoLine_Item REFERENCES scm.Item (ItemId),
    PrId          bigint        NULL,
    PrLineNum     smallint      NULL,
    Qty           decimal(14,3) NOT NULL,                -- purchase packs
    FreeQty       decimal(14,3) NOT NULL CONSTRAINT DF_ScmPoLine_Free DEFAULT (0),
    Rate          decimal(14,4) NOT NULL,                -- per pack, before GST
    DiscountPercent decimal(5,2) NOT NULL CONSTRAINT DF_ScmPoLine_Disc DEFAULT (0),
    GstPercent    decimal(5,2)  NOT NULL,
    TaxableAmount decimal(16,2) NOT NULL,
    GstAmount     decimal(16,2) NOT NULL,
    Amount        decimal(16,2) NOT NULL,
    ReceivedQty   decimal(14,3) NOT NULL CONSTRAINT DF_ScmPoLine_Recd DEFAULT (0),
    ReceivedFree  decimal(14,3) NOT NULL CONSTRAINT DF_ScmPoLine_RecdFree DEFAULT (0),
    Remarks       nvarchar(200) NULL,
    CONSTRAINT PK_ScmPoLine PRIMARY KEY (PoId, LineNum),
    CONSTRAINT CK_ScmPoLine_Qty CHECK (Qty > 0 AND FreeQty >= 0 AND Rate >= 0)
);
GO
IF OBJECT_ID('scm.PoApproval') IS NULL
CREATE TABLE scm.PoApproval (
    PoApprovalId  bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_ScmPoApproval PRIMARY KEY,
    PoId          bigint        NOT NULL CONSTRAINT FK_ScmPoApproval_Po REFERENCES scm.PurchaseOrder (PoId),
    LevelNo       tinyint       NOT NULL,
    LevelName     nvarchar(60)  NOT NULL,
    Decision      varchar(10)   NOT NULL CONSTRAINT CK_ScmPoApproval_Decision CHECK (Decision IN ('APPROVED', 'REJECTED')),
    Note          nvarchar(300) NULL,
    Amount        decimal(16,2) NOT NULL,
    DecidedAt     datetime2(3)  NOT NULL CONSTRAINT DF_ScmPoApproval_At DEFAULT (sysutcdatetime()),
    DecidedBy     varchar(50)   NOT NULL,
    Superseded    bit           NOT NULL CONSTRAINT DF_ScmPoApproval_Old DEFAULT (0)   -- the PO was changed and sent again
);
GO
IF OBJECT_ID('scm.Grn') IS NULL
CREATE TABLE scm.Grn (
    GrnId          bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_ScmGrn PRIMARY KEY,
    GrnNo          varchar(30)   NOT NULL CONSTRAINT UQ_ScmGrn_No UNIQUE,
    FacilityId     int           NOT NULL CONSTRAINT FK_ScmGrn_Facility REFERENCES core.Facility (FacilityId),
    PoId           bigint        NOT NULL CONSTRAINT FK_ScmGrn_Po REFERENCES scm.PurchaseOrder (PoId),
    VendorId       int           NOT NULL CONSTRAINT FK_ScmGrn_Vendor REFERENCES scm.Vendor (VendorId),
    StoreId        int           NOT NULL CONSTRAINT FK_ScmGrn_Store REFERENCES scm.Store (StoreId),
    InvoiceNo      nvarchar(40)  NOT NULL,
    InvoiceDate    date          NOT NULL,
    InvoiceAmount  decimal(16,2) NOT NULL,
    TaxableAmount  decimal(16,2) NOT NULL,
    GstAmount      decimal(16,2) NOT NULL,
    RoundOff       decimal(8,2)  NOT NULL,
    NetAmount      decimal(16,2) NOT NULL,
    Remarks        nvarchar(300) NULL,
    ReceivedAt     datetime2(3)  NOT NULL CONSTRAINT DF_ScmGrn_At DEFAULT (sysutcdatetime()),
    ReceivedBy     varchar(50)   NOT NULL
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_ScmGrn_Invoice')
    CREATE UNIQUE INDEX UQ_ScmGrn_Invoice ON scm.Grn (VendorId, InvoiceNo);
GO
IF OBJECT_ID('scm.GrnLine') IS NULL
CREATE TABLE scm.GrnLine (
    GrnId          bigint        NOT NULL CONSTRAINT FK_ScmGrnLine_Grn REFERENCES scm.Grn (GrnId),
    LineNum        smallint      NOT NULL,
    PoLineNum      smallint      NOT NULL,
    ItemId         int           NOT NULL CONSTRAINT FK_ScmGrnLine_Item REFERENCES scm.Item (ItemId),
    BatchNo        nvarchar(40)  NOT NULL,
    ExpiryDate     date          NULL,
    Qty            decimal(14,3) NOT NULL,              -- purchase packs
    FreeQty        decimal(14,3) NOT NULL,
    Rate           decimal(14,4) NOT NULL,              -- per pack, before GST
    DiscountPercent decimal(5,2) NOT NULL,
    GstPercent     decimal(5,2)  NOT NULL,
    MrpPerPack     decimal(14,4) NOT NULL,
    TaxableAmount  decimal(16,2) NOT NULL,
    GstAmount      decimal(16,2) NOT NULL,
    Amount         decimal(16,2) NOT NULL,
    UnitCost       decimal(14,4) NOT NULL,              -- per issue unit, GST included, free goods spread in
    BatchId        bigint        NOT NULL CONSTRAINT FK_ScmGrnLine_Batch REFERENCES scm.StockBatch (BatchId),
    CONSTRAINT PK_ScmGrnLine PRIMARY KEY (GrnId, LineNum),
    CONSTRAINT CK_ScmGrnLine_Qty CHECK (Qty >= 0 AND FreeQty >= 0 AND Qty + FreeQty > 0)
);
GO
IF OBJECT_ID('scm.PurchaseReturn') IS NULL
CREATE TABLE scm.PurchaseReturn (
    ReturnId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_ScmPurchaseReturn PRIMARY KEY,
    ReturnNo     varchar(30)   NOT NULL CONSTRAINT UQ_ScmPurchaseReturn_No UNIQUE,
    FacilityId   int           NOT NULL CONSTRAINT FK_ScmPurchaseReturn_Facility REFERENCES core.Facility (FacilityId),
    VendorId     int           NOT NULL CONSTRAINT FK_ScmPurchaseReturn_Vendor REFERENCES scm.Vendor (VendorId),
    StoreId      int           NOT NULL CONSTRAINT FK_ScmPurchaseReturn_Store REFERENCES scm.Store (StoreId),
    Reason       nvarchar(300) NOT NULL,
    Amount       decimal(16,2) NOT NULL,
    CreatedAt    datetime2(3)  NOT NULL CONSTRAINT DF_ScmPurchaseReturn_At DEFAULT (sysutcdatetime()),
    CreatedBy    varchar(50)   NOT NULL
);
GO
IF OBJECT_ID('scm.PurchaseReturnLine') IS NULL
CREATE TABLE scm.PurchaseReturnLine (
    ReturnId    bigint        NOT NULL CONSTRAINT FK_ScmPurchaseReturnLine_Return REFERENCES scm.PurchaseReturn (ReturnId),
    LineNum     smallint      NOT NULL,
    BatchId     bigint        NOT NULL CONSTRAINT FK_ScmPurchaseReturnLine_Batch REFERENCES scm.StockBatch (BatchId),
    ItemId      int           NOT NULL CONSTRAINT FK_ScmPurchaseReturnLine_Item REFERENCES scm.Item (ItemId),
    GrnId       bigint        NULL CONSTRAINT FK_ScmPurchaseReturnLine_Grn REFERENCES scm.Grn (GrnId),
    Qty         decimal(14,3) NOT NULL,                -- issue units
    UnitCost    decimal(14,4) NOT NULL,
    Amount      decimal(16,2) NOT NULL,
    ReasonCode  varchar(20)   NOT NULL,                -- SCM_RETURN_REASON
    CONSTRAINT PK_ScmPurchaseReturnLine PRIMARY KEY (ReturnId, LineNum),
    CONSTRAINT CK_ScmPurchaseReturnLine_Qty CHECK (Qty > 0)
);
GO
MERGE sec.Permission AS t
USING (VALUES
    ('scm.pr',         'SCM', N'Raise purchase requests for my store',                   80),
    ('scm.po',         'SCM', N'Make purchase orders',                                   90),
    ('scm.po.approve', 'SCM', N'Approve purchase orders (at the levels of my role)',     100),
    ('scm.grn',        'SCM', N'Receive goods from vendors (GRN) and return them',       110)
) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode FROM sec.Role r JOIN sec.Permission p ON
       (r.Code = 'ADMIN' AND p.PermissionCode IN ('scm.pr', 'scm.po', 'scm.po.approve', 'scm.grn'))
    OR (r.Code IN ('STORE_KEEPER', 'PHARMACIST') AND p.PermissionCode IN ('scm.pr', 'scm.grn'))
    OR (r.Code = 'PURCHASE_OFFICER' AND p.PermissionCode IN ('scm.pr', 'scm.po', 'scm.grn'))
    OR (r.Code = 'PURCHASE_HEAD' AND p.PermissionCode IN ('scm.pr', 'scm.po', 'scm.po.approve'))
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO
PRINT 'Change 097 done: purchase requests, purchase orders and approval, goods receipt, purchase returns.';
