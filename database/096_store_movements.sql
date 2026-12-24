/* =====================================================================
   Change 096: stock moving between stores.
     scm.Indent / IndentLine        a store asks its supplying store for items (IND)
     scm.Transfer / TransferLine    stock sent from one store to another, batch by batch:
                                    ISSUE (against an indent, ISS) or RETURN (a department sends stock back, SRT);
                                    the receiving store confirms what arrived; anything short goes back to the sender
     scm.StockCount / StockCountLine physical stock verification (PSV): the system quantity is frozen, the store counts,
                                    the differences are posted as stock adjustments
     Permissions scm.indent, scm.issue, scm.count, scm.adjust; lookup SCM_RETURN_REASON.
   Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF OBJECT_ID('scm.Indent') IS NULL
CREATE TABLE scm.Indent (
    IndentId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_ScmIndent PRIMARY KEY,
    IndentNo     varchar(30)   NOT NULL CONSTRAINT UQ_ScmIndent_No UNIQUE,
    FacilityId   int           NOT NULL CONSTRAINT FK_ScmIndent_Facility REFERENCES core.Facility (FacilityId),
    FromStoreId  int           NOT NULL CONSTRAINT FK_ScmIndent_From REFERENCES scm.Store (StoreId),   -- the store asking
    ToStoreId    int           NOT NULL CONSTRAINT FK_ScmIndent_To REFERENCES scm.Store (StoreId),     -- the store that issues
    Priority     varchar(10)   NOT NULL CONSTRAINT DF_ScmIndent_Priority DEFAULT ('NORMAL'),
    NeededBy     date          NULL,
    Status       varchar(10)   NOT NULL CONSTRAINT DF_ScmIndent_Status DEFAULT ('SUBMITTED'),
    Remarks      nvarchar(300) NULL,
    CreatedAt    datetime2(3)  NOT NULL CONSTRAINT DF_ScmIndent_At DEFAULT (sysutcdatetime()),
    CreatedBy    varchar(50)   NOT NULL,
    ClosedAt     datetime2(3)  NULL,
    ClosedBy     varchar(50)   NULL,
    CloseReason  nvarchar(200) NULL,
    CONSTRAINT CK_ScmIndent_Status CHECK (Status IN ('SUBMITTED', 'PARTIAL', 'ISSUED', 'CLOSED', 'CANCELLED')),
    CONSTRAINT CK_ScmIndent_Priority CHECK (Priority IN ('NORMAL', 'URGENT')),
    CONSTRAINT CK_ScmIndent_Stores CHECK (FromStoreId <> ToStoreId)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ScmIndent_To')
    CREATE INDEX IX_ScmIndent_To ON scm.Indent (ToStoreId, Status) INCLUDE (FromStoreId, CreatedAt);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ScmIndent_From')
    CREATE INDEX IX_ScmIndent_From ON scm.Indent (FromStoreId, Status) INCLUDE (ToStoreId, CreatedAt);
GO
IF OBJECT_ID('scm.IndentLine') IS NULL
CREATE TABLE scm.IndentLine (
    IndentId   bigint         NOT NULL CONSTRAINT FK_ScmIndentLine_Indent REFERENCES scm.Indent (IndentId),
    LineNum    smallint       NOT NULL,
    ItemId     int            NOT NULL CONSTRAINT FK_ScmIndentLine_Item REFERENCES scm.Item (ItemId),
    Qty        decimal(14,3)  NOT NULL,                    -- issue units asked for
    IssuedQty  decimal(14,3)  NOT NULL CONSTRAINT DF_ScmIndentLine_Issued DEFAULT (0),   -- sent and not sent back short
    Remarks    nvarchar(200)  NULL,
    CONSTRAINT PK_ScmIndentLine PRIMARY KEY (IndentId, LineNum),
    CONSTRAINT CK_ScmIndentLine_Qty CHECK (Qty > 0 AND IssuedQty >= 0)
);
GO
IF OBJECT_ID('scm.Transfer') IS NULL
CREATE TABLE scm.Transfer (
    TransferId   bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_ScmTransfer PRIMARY KEY,
    TransferNo   varchar(30)   NOT NULL CONSTRAINT UQ_ScmTransfer_No UNIQUE,
    Kind         varchar(10)   NOT NULL,
    FacilityId   int           NOT NULL CONSTRAINT FK_ScmTransfer_Facility REFERENCES core.Facility (FacilityId),
    IndentId     bigint        NULL CONSTRAINT FK_ScmTransfer_Indent REFERENCES scm.Indent (IndentId),
    FromStoreId  int           NOT NULL CONSTRAINT FK_ScmTransfer_From REFERENCES scm.Store (StoreId),
    ToStoreId    int           NOT NULL CONSTRAINT FK_ScmTransfer_To REFERENCES scm.Store (StoreId),
    Status       varchar(10)   NOT NULL CONSTRAINT DF_ScmTransfer_Status DEFAULT ('SENT'),
    Remarks      nvarchar(300) NULL,
    TotalValue   decimal(16,2) NOT NULL,
    SentAt       datetime2(3)  NOT NULL CONSTRAINT DF_ScmTransfer_At DEFAULT (sysutcdatetime()),
    SentBy       varchar(50)   NOT NULL,
    ReceivedAt   datetime2(3)  NULL,
    ReceivedBy   varchar(50)   NULL,
    ReceiveNote  nvarchar(300) NULL,
    CONSTRAINT CK_ScmTransfer_Kind CHECK (Kind IN ('ISSUE', 'RETURN')),
    CONSTRAINT CK_ScmTransfer_Status CHECK (Status IN ('SENT', 'RECEIVED', 'SHORT')),
    CONSTRAINT CK_ScmTransfer_Stores CHECK (FromStoreId <> ToStoreId)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ScmTransfer_To')
    CREATE INDEX IX_ScmTransfer_To ON scm.Transfer (ToStoreId, Status) INCLUDE (Kind, SentAt);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ScmTransfer_From')
    CREATE INDEX IX_ScmTransfer_From ON scm.Transfer (FromStoreId, SentAt) INCLUDE (Kind, Status);
GO
IF OBJECT_ID('scm.TransferLine') IS NULL
CREATE TABLE scm.TransferLine (
    TransferId    bigint         NOT NULL CONSTRAINT FK_ScmTransferLine_Transfer REFERENCES scm.Transfer (TransferId),
    LineNum       smallint       NOT NULL,
    ItemId        int            NOT NULL CONSTRAINT FK_ScmTransferLine_Item REFERENCES scm.Item (ItemId),
    IndentLineNum smallint       NULL,
    FromBatchId   bigint         NOT NULL CONSTRAINT FK_ScmTransferLine_From REFERENCES scm.StockBatch (BatchId),
    BatchNo       nvarchar(40)   NOT NULL,
    ExpiryDate    date           NULL,
    UnitMrp       decimal(14,4)  NOT NULL,
    UnitCost      decimal(14,4)  NOT NULL,
    Qty           decimal(14,3)  NOT NULL,
    ReceivedQty   decimal(14,3)  NULL,
    ToBatchId     bigint         NULL CONSTRAINT FK_ScmTransferLine_To REFERENCES scm.StockBatch (BatchId),
    ReasonCode    varchar(20)    NULL,                  -- returns: SCM_RETURN_REASON
    Note          nvarchar(200)  NULL,                  -- why less arrived, or about the return
    CONSTRAINT PK_ScmTransferLine PRIMARY KEY (TransferId, LineNum),
    CONSTRAINT CK_ScmTransferLine_Qty CHECK (Qty > 0 AND (ReceivedQty IS NULL OR ReceivedQty BETWEEN 0 AND Qty))
);
GO
IF OBJECT_ID('scm.StockCount') IS NULL
CREATE TABLE scm.StockCount (
    CountId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_ScmStockCount PRIMARY KEY,
    CountNo     varchar(30)   NOT NULL CONSTRAINT UQ_ScmStockCount_No UNIQUE,
    FacilityId  int           NOT NULL CONSTRAINT FK_ScmStockCount_Facility REFERENCES core.Facility (FacilityId),
    StoreId     int           NOT NULL CONSTRAINT FK_ScmStockCount_Store REFERENCES scm.Store (StoreId),
    Scope       nvarchar(200) NOT NULL,                -- what was counted, e.g. "All items" or "Item group: Antibiotics"
    Status      varchar(10)   NOT NULL CONSTRAINT DF_ScmStockCount_Status DEFAULT ('OPEN'),
    Remarks     nvarchar(300) NULL,
    CreatedAt   datetime2(3)  NOT NULL CONSTRAINT DF_ScmStockCount_At DEFAULT (sysutcdatetime()),
    CreatedBy   varchar(50)   NOT NULL,
    PostedAt    datetime2(3)  NULL,
    PostedBy    varchar(50)   NULL,
    PostNote    nvarchar(300) NULL,
    ValuePlus   decimal(16,2) NULL,
    ValueMinus  decimal(16,2) NULL,
    CONSTRAINT CK_ScmStockCount_Status CHECK (Status IN ('OPEN', 'POSTED', 'CANCELLED'))
);
GO
IF OBJECT_ID('scm.StockCountLine') IS NULL
CREATE TABLE scm.StockCountLine (
    CountId     bigint         NOT NULL CONSTRAINT FK_ScmStockCountLine_Count REFERENCES scm.StockCount (CountId),
    LineNum     int            NOT NULL,
    BatchId     bigint         NOT NULL CONSTRAINT FK_ScmStockCountLine_Batch REFERENCES scm.StockBatch (BatchId),
    ItemId      int            NOT NULL CONSTRAINT FK_ScmStockCountLine_Item REFERENCES scm.Item (ItemId),
    SystemQty   decimal(14,3)  NOT NULL,              -- in the system when the count started
    CountedQty  decimal(14,3)  NULL,
    UnitCost    decimal(14,4)  NOT NULL,
    Note        nvarchar(200)  NULL,
    CountedAt   datetime2(3)   NULL,
    CountedBy   varchar(50)    NULL,
    CONSTRAINT PK_ScmStockCountLine PRIMARY KEY (CountId, LineNum),
    CONSTRAINT CK_ScmStockCountLine_Qty CHECK (CountedQty IS NULL OR CountedQty >= 0)
);
GO
IF NOT EXISTS (SELECT 1 FROM core.LookupType WHERE TypeCode = 'SCM_RETURN_REASON')
    INSERT core.LookupType (TypeCode, Name, IsSystem) VALUES ('SCM_RETURN_REASON', N'Why stock is returned to the store', 1);
MERGE core.LookupValue AS t
USING (VALUES
    ('SCM_RETURN_REASON', 'EXCESS',      N'Excess / not needed',   10),
    ('SCM_RETURN_REASON', 'NEAR_EXPIRY', N'Near expiry',           20),
    ('SCM_RETURN_REASON', 'EXPIRED',     N'Expired',               30),
    ('SCM_RETURN_REASON', 'DAMAGED',     N'Damaged',               40),
    ('SCM_RETURN_REASON', 'RECALL',      N'Recalled by the maker', 50),
    ('SCM_RETURN_REASON', 'OTHER',       N'Other',                 90)) AS s (TypeCode, Code, Name, SortOrder)
ON t.TypeCode = s.TypeCode AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, CreatedBy) VALUES (s.TypeCode, s.Code, s.Name, s.SortOrder, 'change-096');
GO
MERGE sec.Permission AS t
USING (VALUES
    ('scm.indent', 'SCM', N'Raise indents for my store and send stock back (department return)', 40),
    ('scm.issue',  'SCM', N'Issue stock against indents and receive stock sent to my store',      50),
    ('scm.count',  'SCM', N'Count stock for physical verification',                               60),
    ('scm.adjust', 'SCM', N'Post physical verification differences to stock',                     70)
) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode FROM sec.Role r JOIN sec.Permission p ON
       (r.Code = 'ADMIN' AND p.PermissionCode IN ('scm.indent', 'scm.issue', 'scm.count', 'scm.adjust'))
    OR (r.Code IN ('STORE_KEEPER', 'PHARMACIST') AND p.PermissionCode IN ('scm.indent', 'scm.issue', 'scm.count'))
    OR (r.Code IN ('PURCHASE_HEAD') AND p.PermissionCode IN ('scm.adjust'))
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO
PRINT 'Change 096 done: indents, issues, receipts, department returns, physical stock verification.';
