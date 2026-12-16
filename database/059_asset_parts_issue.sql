/* =====================================================================
   Change 059: parts and accessories of an asset, and issuing assets from a store to departments. Run after 058. Safe to run again.
   - ast.Asset.ParentAssetId: a part or accessory (monitor, keyboard, mouse of a desktop; probes of a monitor) is an asset of its
     own (own number = the main asset's number + "-1", "-2"…, serial no., QR tag) that belongs to the main asset and moves with it.
   - ast.Asset.StoreId: the store an asset is kept in while its status is "In store".
   - ast.AssetIssue / ast.AssetIssueLine: issue slips (store to department, with who received it) and returns to a store.
   ===================================================================== */
IF COL_LENGTH('ast.Asset', 'ParentAssetId') IS NULL
    ALTER TABLE ast.Asset ADD ParentAssetId bigint NULL CONSTRAINT FK_AstAsset_Parent REFERENCES ast.Asset (AssetId);
GO
IF COL_LENGTH('ast.Asset', 'StoreId') IS NULL
    ALTER TABLE ast.Asset ADD StoreId int NULL CONSTRAINT FK_AstAsset_Store REFERENCES scm.Store (StoreId);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AstAsset_Parent')
    CREATE INDEX IX_AstAsset_Parent ON ast.Asset (ParentAssetId) WHERE ParentAssetId IS NOT NULL;
GO
-- Assets already received from Stores and still in store: the store of their receipt.
UPDATE a SET StoreId = x.StoreId FROM ast.Asset a JOIN scm.StockTxn x ON x.TxnId = a.StockTxnId
 WHERE a.Status = 'IN_STORE' AND a.StoreId IS NULL;
GO
IF OBJECT_ID('ast.AssetIssue') IS NULL
BEGIN
    CREATE TABLE ast.AssetIssue (
        IssueId      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_AstAssetIssue PRIMARY KEY,
        IssueNo      varchar(30)    NOT NULL CONSTRAINT UQ_AstAssetIssue_No UNIQUE,
        FacilityId   int            NOT NULL CONSTRAINT FK_AstAssetIssue_Facility REFERENCES core.Facility (FacilityId),
        Kind         varchar(6)     NOT NULL CONSTRAINT CK_AstAssetIssue_Kind CHECK (Kind IN ('ISSUE', 'RETURN')),
        StoreId      int            NULL CONSTRAINT FK_AstAssetIssue_Store REFERENCES scm.Store (StoreId),
        DepartmentId int            NULL CONSTRAINT FK_AstAssetIssue_Department REFERENCES core.Department (DepartmentId),
        Location     nvarchar(150)  NULL,
        Custodian    nvarchar(100)  NULL,
        ReceivedBy   nvarchar(100)  NULL,
        IssuedOn     date           NOT NULL,
        Note         nvarchar(300)  NULL,
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_AstAssetIssue_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL
    );
    CREATE INDEX IX_AstAssetIssue_Facility ON ast.AssetIssue (FacilityId, IssuedOn DESC);
END
GO
IF OBJECT_ID('ast.AssetIssueLine') IS NULL
    CREATE TABLE ast.AssetIssueLine (
        IssueId  bigint NOT NULL CONSTRAINT FK_AstAssetIssueLine_Issue REFERENCES ast.AssetIssue (IssueId),
        AssetId  bigint NOT NULL CONSTRAINT FK_AstAssetIssueLine_Asset REFERENCES ast.Asset (AssetId),
        CONSTRAINT PK_AstAssetIssueLine PRIMARY KEY (IssueId, AssetId)
    );
GO
PRINT 'Change 059 done: asset parts and accessories, issue from store.';
GO
