/* =====================================================================
   Change 095: pharmacy OP sale and prescription review.
     phm.SaleLine: what was sold on a pharmacy bill (bill.Bill kind PH, PHB/26-27/000001), by item and batch, with the rate,
       discount and GST in the price (MRP includes GST), and how much came back.
     phm.SaleInfo: about an OP sale: the prescription it filled (the OPD consultation), or the outside prescriber for
       Schedule H1 and X medicines (the H1 register).
     phm.SaleReturn (PSR/26-27/000001): medicines brought back to the counter; stock back to the batch, the money back
       through refund approval.
     phm.RxReview: the pharmacist's check of an OPD prescription: reviewed, a query to the doctor and the reply,
       dispensed (and on which bill).
     Permission phm.sale (Pharmacy: OP sale and prescription review) for roles with phm.ipissue.
   Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF SCHEMA_ID('phm') IS NULL EXEC('CREATE SCHEMA phm');
GO
IF OBJECT_ID('phm.SaleInfo') IS NULL
    CREATE TABLE phm.SaleInfo (
        BillId          bigint         NOT NULL CONSTRAINT PK_PhmSaleInfo PRIMARY KEY CONSTRAINT FK_PhmSaleInfo_Bill REFERENCES bill.Bill (BillId),
        StoreId         int            NOT NULL CONSTRAINT FK_PhmSaleInfo_Store REFERENCES scm.Store (StoreId),
        EncounterId     bigint         NULL CONSTRAINT FK_PhmSaleInfo_Encounter REFERENCES emr.Encounter (EncounterId),
        PrescriberName  nvarchar(120)  NULL,
        PrescriberRegNo nvarchar(40)   NULL,
        RxRef           nvarchar(60)   NULL
    );
GO
IF OBJECT_ID('phm.SaleLine') IS NULL
BEGIN
    CREATE TABLE phm.SaleLine (
        SaleLineId      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PhmSaleLine PRIMARY KEY,
        BillId          bigint         NOT NULL CONSTRAINT FK_PhmSaleLine_Bill REFERENCES bill.Bill (BillId),
        [LineNo]        smallint       NOT NULL,
        ItemId          int            NOT NULL CONSTRAINT FK_PhmSaleLine_Item REFERENCES scm.Item (ItemId),
        ItemName        nvarchar(200)  NOT NULL,
        BatchId         bigint         NOT NULL CONSTRAINT FK_PhmSaleLine_Batch REFERENCES scm.StockBatch (BatchId),
        Qty             int            NOT NULL CONSTRAINT CK_PhmSaleLine_Qty CHECK (Qty BETWEEN 1 AND 9999),
        UnitMrp         decimal(14,4)  NOT NULL,
        UnitRate        decimal(12,2)  NOT NULL,
        UnitCost        decimal(14,4)  NOT NULL,
        DiscountPercent decimal(5,2)   NOT NULL,
        GstPercent      decimal(5,2)   NOT NULL,
        Amount          decimal(12,2)  NOT NULL,   -- qty x rate less the discount (GST included)
        ScheduleCode    varchar(20)    NULL,
        ReturnedQty     int            NOT NULL CONSTRAINT DF_PhmSaleLine_Ret DEFAULT (0),
        CONSTRAINT CK_PhmSaleLine_Ret CHECK (ReturnedQty BETWEEN 0 AND Qty)
    );
    CREATE INDEX IX_PhmSaleLine_Bill ON phm.SaleLine (BillId);
END
GO
IF OBJECT_ID('phm.SaleReturn') IS NULL
BEGIN
    CREATE TABLE phm.SaleReturn (
        ReturnId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PhmSaleReturn PRIMARY KEY,
        FacilityId   int            NOT NULL CONSTRAINT FK_PhmSaleReturn_Facility REFERENCES core.Facility (FacilityId),
        ReturnNo     varchar(30)    NOT NULL CONSTRAINT UQ_PhmSaleReturn_No UNIQUE,
        BillId       bigint         NOT NULL CONSTRAINT FK_PhmSaleReturn_Bill REFERENCES bill.Bill (BillId),
        Amount       decimal(12,2)  NOT NULL,
        Reason       nvarchar(200)  NOT NULL,
        RefundId     bigint         NULL CONSTRAINT FK_PhmSaleReturn_Refund REFERENCES bill.Refund (RefundId),
        At           datetime2(3)   NOT NULL CONSTRAINT DF_PhmSaleReturn_At DEFAULT (sysutcdatetime()),
        DoneBy       varchar(50)    NOT NULL
    );
    CREATE TABLE phm.SaleReturnLine (
        ReturnId     bigint         NOT NULL CONSTRAINT FK_PhmSaleReturnLine_Return REFERENCES phm.SaleReturn (ReturnId),
        SaleLineId   bigint         NOT NULL CONSTRAINT FK_PhmSaleReturnLine_Line REFERENCES phm.SaleLine (SaleLineId),
        Qty          int            NOT NULL CONSTRAINT CK_PhmSaleReturnLine_Qty CHECK (Qty > 0),
        Amount       decimal(12,2)  NOT NULL,
        CONSTRAINT PK_PhmSaleReturnLine PRIMARY KEY (ReturnId, SaleLineId)
    );
END
GO
IF OBJECT_ID('phm.RxReview') IS NULL
BEGIN
    CREATE TABLE phm.RxReview (
        EncounterId  bigint         NOT NULL CONSTRAINT PK_PhmRxReview PRIMARY KEY CONSTRAINT FK_PhmRxReview_Encounter REFERENCES emr.Encounter (EncounterId),
        Status       varchar(10)    NOT NULL CONSTRAINT CK_PhmRxReview_Status CHECK (Status IN ('REVIEWED', 'QUERY', 'ANSWERED', 'DISPENSED', 'PARTIAL', 'NOTTAKEN')),
        Note         nvarchar(300)  NULL,
        ReviewedAt   datetime2(3)   NULL,
        ReviewedBy   varchar(50)    NULL,
        QueryText    nvarchar(500)  NULL,
        QueryAt      datetime2(3)   NULL,
        QueryBy      varchar(50)    NULL,
        ReplyText    nvarchar(500)  NULL,
        ReplyAt      datetime2(3)   NULL,
        ReplyBy      varchar(50)    NULL,
        BillId       bigint         NULL CONSTRAINT FK_PhmRxReview_Bill REFERENCES bill.Bill (BillId),
        UpdatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_PhmRxReview_At DEFAULT (sysutcdatetime())
    );
    CREATE INDEX IX_PhmRxReview_Status ON phm.RxReview (Status);
END
GO
MERGE sec.Permission AS t
USING (VALUES ('phm.sale', 'SCM', N'Pharmacy: OP sale, returns at the counter and prescription review')) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN MATCHED THEN UPDATE SET Name = s.Name
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT DISTINCT rp.RoleId, 'phm.sale' FROM sec.RolePermission rp
 WHERE rp.PermissionCode = 'phm.ipissue' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = rp.RoleId AND x.PermissionCode = 'phm.sale');
GO
PRINT 'Change 095 done: pharmacy OP sale and prescription review.';
GO
