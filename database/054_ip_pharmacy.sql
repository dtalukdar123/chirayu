/* =====================================================================
   Change 054: medicines and services ordered on the ward as a priced grid, charged to the
   in-patient account; the pharmacy issues them (IP issue). Run after 053. Safe to run again.

   - core.PayerType.PharmacyMode: how an in-patient of this payer type pays for medicines.
       ACCOUNT  on the IP account (set off against the advance at the final bill)
       CASH     paid at the pharmacy counter on a separate pharmacy bill, whoever pays the IP bill
                (e.g. a free-care patient whose medicines are not free)
     New column: free-care types start as CASH, all others as ACCOUNT.
   - ipd.PharmacyIndent / ipd.PharmacyIndentLine: what the ward asks the pharmacy for (IND/26-27/000001).
     Each line keeps the rate when ordered (batch MRP, or cost plus margin, of the pharmacy store), the
     discount and the amount. ACCOUNT lines are charged to the IP account at once (bill.IpCharge, source PHARM);
     stock leaves the pharmacy when it issues them (ipd.PharmacyIssue, stock ledger SALE / IPISSUE).
     A CASH indent is paid when issued: a pharmacy bill (bill.Bill, kind PH, PHB/26-27/000001).
   - bill.IpCharge gains ItemId, DiscountPercent and DiscountAmount. GrossAmount stays the amount charged
     (after this line discount), so the account and the final bill add up as before.
   - nur.MedOrder gains ItemId (the pharmacy item ordered); nur.[Order] gains DiscountPercent.
   - Service PHARMACY (group PHARM) carries pharmacy charges and pharmacy bill lines.
   - Permission phm.ipissue (Pharmacy: issue to in-patients, pharmacy bills) for PHARMACIST and ADMIN.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

/* ---------------- payer type: how medicines are paid */
IF COL_LENGTH('core.PayerType', 'PharmacyMode') IS NULL
BEGIN
    ALTER TABLE core.PayerType ADD PharmacyMode varchar(10) NOT NULL CONSTRAINT DF_PayerType_PharmacyMode DEFAULT ('ACCOUNT');
    EXEC (N'UPDATE core.PayerType SET PharmacyMode = ''CASH'' WHERE Kind = ''FREE''');
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_PayerType_PharmacyMode')
    ALTER TABLE core.PayerType ADD CONSTRAINT CK_PayerType_PharmacyMode CHECK (PharmacyMode IN ('ACCOUNT', 'CASH'));
GO

/* ---------------- charges: item and line discount */
IF COL_LENGTH('bill.IpCharge', 'ItemId') IS NULL
    ALTER TABLE bill.IpCharge ADD ItemId int NULL CONSTRAINT FK_BillIpCharge_Item REFERENCES scm.Item (ItemId);
IF COL_LENGTH('bill.IpCharge', 'DiscountPercent') IS NULL
    ALTER TABLE bill.IpCharge ADD DiscountPercent decimal(5,2) NOT NULL CONSTRAINT DF_BillIpCharge_DiscPct DEFAULT (0);
IF COL_LENGTH('bill.IpCharge', 'DiscountAmount') IS NULL
    ALTER TABLE bill.IpCharge ADD DiscountAmount decimal(12,2) NOT NULL CONSTRAINT DF_BillIpCharge_DiscAmt DEFAULT (0);
GO
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_BillIpCharge_Source' AND definition NOT LIKE '%PHARM%')
    ALTER TABLE bill.IpCharge DROP CONSTRAINT CK_BillIpCharge_Source;
GO
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_BillIpCharge_Source')
    ALTER TABLE bill.IpCharge ADD CONSTRAINT CK_BillIpCharge_Source CHECK (Source IN ('BED', 'VISIT', 'ORDER', 'MANUAL', 'PACKAGE', 'OPBILL', 'PHARM'));
GO
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_BillIpCharge_Disc')
    ALTER TABLE bill.IpCharge ADD CONSTRAINT CK_BillIpCharge_Disc CHECK (DiscountPercent BETWEEN 0 AND 100 AND DiscountAmount >= 0);
GO

/* ---------------- ward orders: the item, and the discount on services */
IF COL_LENGTH('nur.MedOrder', 'ItemId') IS NULL
    ALTER TABLE nur.MedOrder ADD ItemId int NULL CONSTRAINT FK_NurMedOrder_Item REFERENCES scm.Item (ItemId);
IF COL_LENGTH('nur.[Order]', 'DiscountPercent') IS NULL
    ALTER TABLE nur.[Order] ADD DiscountPercent decimal(5,2) NOT NULL CONSTRAINT DF_NurOrder_DiscPct DEFAULT (0);
GO

/* ---------------- bills: kind PH (pharmacy bill) */
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_BillBill_Kind' AND definition NOT LIKE '%PH%')
    ALTER TABLE bill.Bill DROP CONSTRAINT CK_BillBill_Kind;
GO
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_BillBill_Kind')
    ALTER TABLE bill.Bill ADD CONSTRAINT CK_BillBill_Kind CHECK (BillKind IN ('OP', 'IP', 'PH'));
GO

/* ---------------- what the ward asks the pharmacy for */
IF OBJECT_ID('ipd.PharmacyIndent') IS NULL
BEGIN
    CREATE TABLE ipd.PharmacyIndent (
        IndentId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PharmacyIndent PRIMARY KEY,
        FacilityId   int            NOT NULL CONSTRAINT FK_PharmacyIndent_Facility REFERENCES core.Facility (FacilityId),
        IndentNo     varchar(30)    NOT NULL CONSTRAINT UQ_PharmacyIndent_No UNIQUE,
        AdmissionId  bigint         NOT NULL CONSTRAINT FK_PharmacyIndent_Admission REFERENCES ipd.Admission (AdmissionId),
        PatientId    bigint         NOT NULL CONSTRAINT FK_PharmacyIndent_Patient REFERENCES pat.Patient (PatientId),
        StoreId      int            NOT NULL CONSTRAINT FK_PharmacyIndent_Store REFERENCES scm.Store (StoreId),
        PayMode      varchar(10)    NOT NULL,          -- ACCOUNT or CASH, from the payer type when ordered
        Priority     varchar(10)    NOT NULL CONSTRAINT DF_PharmacyIndent_Priority DEFAULT ('ROUTINE'),
        Status       varchar(10)    NOT NULL CONSTRAINT DF_PharmacyIndent_Status DEFAULT ('PENDING'),   -- PENDING, PARTIAL, ISSUED, CANCELLED
        Remarks      nvarchar(200)  NULL,
        DoctorId     int            NULL CONSTRAINT FK_PharmacyIndent_Doctor REFERENCES opd.Doctor (DoctorId),
        OrderedAt    datetime2(3)   NOT NULL CONSTRAINT DF_PharmacyIndent_At DEFAULT (sysutcdatetime()),
        OrderedBy    varchar(50)    NOT NULL,
        IssuedAt     datetime2(3)   NULL,
        IssuedBy     varchar(50)    NULL,
        CONSTRAINT CK_PharmacyIndent_Mode CHECK (PayMode IN ('ACCOUNT', 'CASH')),
        CONSTRAINT CK_PharmacyIndent_Priority CHECK (Priority IN ('ROUTINE', 'URGENT', 'STAT')),
        CONSTRAINT CK_PharmacyIndent_Status CHECK (Status IN ('PENDING', 'PARTIAL', 'ISSUED', 'CANCELLED'))
    );
    CREATE INDEX IX_PharmacyIndent_Store ON ipd.PharmacyIndent (StoreId, Status, OrderedAt);
    CREATE INDEX IX_PharmacyIndent_Admission ON ipd.PharmacyIndent (AdmissionId);
END
GO

IF OBJECT_ID('ipd.PharmacyIndentLine') IS NULL
BEGIN
    CREATE TABLE ipd.PharmacyIndentLine (
        LineId          bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PharmacyIndentLine PRIMARY KEY,
        IndentId        bigint         NOT NULL CONSTRAINT FK_PharmacyIndentLine_Indent REFERENCES ipd.PharmacyIndent (IndentId),
        ItemId          int            NOT NULL CONSTRAINT FK_PharmacyIndentLine_Item REFERENCES scm.Item (ItemId),
        ItemName        nvarchar(200)  NOT NULL,
        MedOrderId      bigint         NULL CONSTRAINT FK_PharmacyIndentLine_MedOrder REFERENCES nur.MedOrder (MedOrderId),
        Qty             int            NOT NULL,      -- in the item's issue unit
        IssuedQty       int            NOT NULL CONSTRAINT DF_PharmacyIndentLine_Issued DEFAULT (0),
        UnitRate        decimal(12,2)  NOT NULL,      -- rate when ordered
        DiscountPercent decimal(5,2)   NOT NULL CONSTRAINT DF_PharmacyIndentLine_Disc DEFAULT (0),
        Amount          decimal(12,2)  NOT NULL,      -- Qty x rate less the discount
        IpChargeId      bigint         NULL CONSTRAINT FK_PharmacyIndentLine_Charge REFERENCES bill.IpCharge (IpChargeId),
        Status          varchar(10)    NOT NULL CONSTRAINT DF_PharmacyIndentLine_Status DEFAULT ('PENDING'),   -- PENDING, ISSUED, CANCELLED
        CancelReason    nvarchar(200)  NULL,
        CancelledAt     datetime2(3)   NULL,
        CancelledBy     varchar(50)    NULL,
        CONSTRAINT CK_PharmacyIndentLine_Qty CHECK (Qty BETWEEN 1 AND 999 AND IssuedQty BETWEEN 0 AND Qty),
        CONSTRAINT CK_PharmacyIndentLine_Amounts CHECK (UnitRate >= 0 AND Amount >= 0 AND DiscountPercent BETWEEN 0 AND 100),
        CONSTRAINT CK_PharmacyIndentLine_Status CHECK (Status IN ('PENDING', 'ISSUED', 'CANCELLED'))
    );
    CREATE INDEX IX_PharmacyIndentLine_Indent ON ipd.PharmacyIndentLine (IndentId);
END
GO

IF OBJECT_ID('ipd.PharmacyIssue') IS NULL
BEGIN
    CREATE TABLE ipd.PharmacyIssue (
        IssueId    bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PharmacyIssue PRIMARY KEY,
        LineId     bigint         NOT NULL CONSTRAINT FK_PharmacyIssue_Line REFERENCES ipd.PharmacyIndentLine (LineId),
        BatchId    bigint         NOT NULL CONSTRAINT FK_PharmacyIssue_Batch REFERENCES scm.StockBatch (BatchId),
        Qty        int            NOT NULL CONSTRAINT CK_PharmacyIssue_Qty CHECK (Qty > 0),
        UnitMrp    decimal(14,4)  NOT NULL,
        UnitCost   decimal(14,4)  NOT NULL,
        UnitRate   decimal(12,2)  NOT NULL,          -- sale rate of the batch (MRP, or cost plus margin)
        BillId     bigint         NULL CONSTRAINT FK_PharmacyIssue_Bill REFERENCES bill.Bill (BillId),   -- pharmacy bill (cash indents)
        IssuedAt   datetime2(3)   NOT NULL CONSTRAINT DF_PharmacyIssue_At DEFAULT (sysutcdatetime()),
        IssuedBy   varchar(50)    NOT NULL
    );
    CREATE INDEX IX_PharmacyIssue_Line ON ipd.PharmacyIssue (LineId);
END
GO

/* ---------------- the pharmacy service and its group */
MERGE core.LookupValue AS t
USING (VALUES ('SERVICE_GROUP', 'PHARM', N'Pharmacy (medicines and consumables)', 130)) AS s (TypeCode, Code, Name, SortOrder)
ON t.TypeCode = s.TypeCode AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, CreatedBy) VALUES (s.TypeCode, s.Code, s.Name, s.SortOrder, 'change-054');
GO
INSERT bill.Service (FacilityId, Code, Name, GroupCode, Price, GstPercent, IsSystem, CreatedBy)
SELECT f.FacilityId, 'PHARMACY', N'Pharmacy issue (medicines and consumables)', 'PHARM', 0, 0, 1, 'change-054'
  FROM core.Facility f
 WHERE NOT EXISTS (SELECT 1 FROM bill.Service s WHERE s.FacilityId = f.FacilityId AND (s.Code = 'PHARMACY' OR s.Name = N'Pharmacy issue (medicines and consumables)'));
GO

/* ---------------- permission */
IF NOT EXISTS (SELECT 1 FROM sec.Screen WHERE ScreenCode = 'PHM_IPISSUE')
    INSERT sec.Screen (ScreenCode, ModuleCode, Name, SortOrder) VALUES ('PHM_IPISSUE', 'SCM', N'Pharmacy: issue to in-patients and pharmacy bills', 40);
GO
IF NOT EXISTS (SELECT 1 FROM sec.Permission WHERE PermissionCode = 'phm.ipissue')
    INSERT sec.Permission (PermissionCode, ModuleCode, Name, SortOrder, ScreenCode, Level)
    VALUES ('phm.ipissue', 'SCM', N'Pharmacy: issue ward requests to in-patients and take payment on pharmacy bills', 60, 'PHM_IPISSUE', 'Modify');
GO
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, 'phm.ipissue' FROM sec.Role r
 WHERE r.Code IN ('ADMIN', 'PHARMACIST')
   AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = 'phm.ipissue');
GO

PRINT 'Change 054 done: priced ward orders, pharmacy indents and IP issue, pharmacy mode by payer type.';
GO
