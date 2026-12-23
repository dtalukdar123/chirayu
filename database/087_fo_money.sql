/* =====================================================================
   Change 087: Front Office money.
     - bill.Advance: a patient's advance (OP deposit) account, one row per movement:
         RECEIPT  + money taken (ADV/26-27/000001)
         RETURN   + money from a cancelled bill that was paid from the advance
         APPLY    - used on an OP bill (a payment of mode ADVANCE on the bill)
         TRANSFER - moved to the patient's admission as an IP deposit (DEP/...)
         REFUND   - paid back to the patient (refund RFN/...)
       The balance is the sum of the rows that are not cancelled.
     - bill.Refund: money to give back (from the advance, or a cancelled OP bill that was paid),
       approved by the refund approval matrix (bill.RefundRule: by amount, approver roles), then paid.
     - bill.Estimate / bill.EstimateLine: surgery and medical estimates (EST/26-27/000001).
     - bill.Payment mode ADVANCE.
   Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

IF OBJECT_ID('bill.Advance') IS NULL
BEGIN
    CREATE TABLE bill.Advance (
        AdvanceId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BillAdvance PRIMARY KEY,
        FacilityId    int            NOT NULL CONSTRAINT FK_BillAdvance_Facility REFERENCES core.Facility (FacilityId),
        PatientId     bigint         NOT NULL CONSTRAINT FK_BillAdvance_Patient REFERENCES pat.Patient (PatientId),
        Kind          varchar(10)    NOT NULL CONSTRAINT CK_BillAdvance_Kind CHECK (Kind IN ('RECEIPT', 'RETURN', 'APPLY', 'TRANSFER', 'REFUND')),
        Amount        decimal(12,2)  NOT NULL CONSTRAINT CK_BillAdvance_Amount CHECK (Amount <> 0),   -- + in, - out
        DocNo         varchar(30)    NOT NULL,          -- ADV receipt, bill, DEP receipt or refund number
        Mode          varchar(10)    NULL,              -- receipts: CASH, CARD, UPI, CHEQUE, NEFT
        Reference     nvarchar(60)   NULL,
        Purpose       varchar(15)    NULL,              -- receipts: GENERAL, PRE_ADMISSION, PROCEDURE, PACKAGE
        BillId        bigint         NULL,
        AdmissionId   bigint         NULL,
        RefundId      bigint         NULL,
        Remarks       nvarchar(250)  NULL,
        At            datetime2(3)   NOT NULL CONSTRAINT DF_BillAdvance_At DEFAULT (sysutcdatetime()),
        DoneBy        varchar(50)    NOT NULL,
        Status        varchar(10)    NOT NULL CONSTRAINT DF_BillAdvance_Status DEFAULT ('OK') CONSTRAINT CK_BillAdvance_Status CHECK (Status IN ('OK', 'CANCELLED')),
        CancelReason  nvarchar(200)  NULL,
        CancelledAt   datetime2(3)   NULL,
        CancelledBy   varchar(50)    NULL
    );
    CREATE INDEX IX_BillAdvance_Patient ON bill.Advance (PatientId, Status) INCLUDE (Amount, Kind);
    CREATE INDEX IX_BillAdvance_Day ON bill.Advance (FacilityId, At) INCLUDE (Kind, Amount, Mode, Status, DoneBy);
END
GO

IF OBJECT_ID('bill.RefundRule') IS NULL
BEGIN
    CREATE TABLE bill.RefundRule (
        RefundRuleId  int IDENTITY(1,1) NOT NULL CONSTRAINT PK_BillRefundRule PRIMARY KEY,
        FacilityId    int            NOT NULL,
        UpToAmount    decimal(12,2)  NULL,             -- NULL = any amount above the other rows
        RoleId        int            NOT NULL CONSTRAINT FK_BillRefundRule_Role REFERENCES sec.Role (RoleId) ON DELETE CASCADE,
        UpdatedAt     datetime2(3)   NOT NULL CONSTRAINT DF_BillRefundRule_At DEFAULT (sysutcdatetime()),
        UpdatedBy     varchar(50)    NOT NULL
    );
    CREATE UNIQUE INDEX UX_BillRefundRule ON bill.RefundRule (FacilityId, UpToAmount, RoleId);
END
GO

IF OBJECT_ID('bill.Refund') IS NULL
BEGIN
    CREATE TABLE bill.Refund (
        RefundId      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BillRefund PRIMARY KEY,
        FacilityId    int            NOT NULL CONSTRAINT FK_BillRefund_Facility REFERENCES core.Facility (FacilityId),
        PatientId     bigint         NOT NULL CONSTRAINT FK_BillRefund_Patient REFERENCES pat.Patient (PatientId),
        Source        varchar(10)    NOT NULL CONSTRAINT CK_BillRefund_Source CHECK (Source IN ('ADVANCE', 'BILL')),
        BillId        bigint         NULL CONSTRAINT FK_BillRefund_Bill REFERENCES bill.Bill (BillId),
        Amount        decimal(12,2)  NOT NULL CONSTRAINT CK_BillRefund_Amount CHECK (Amount > 0),
        Reason        nvarchar(300)  NOT NULL,
        Status        varchar(10)    NOT NULL CONSTRAINT DF_BillRefund_Status DEFAULT ('PENDING')
                      CONSTRAINT CK_BillRefund_Status CHECK (Status IN ('PENDING', 'APPROVED', 'REJECTED', 'PAID', 'ADVANCE', 'WITHDRAWN')),
        RuleLimit     decimal(12,2)  NULL,             -- the matrix row it fell in (NULL = the top row)
        RequestedAt   datetime2(3)   NOT NULL CONSTRAINT DF_BillRefund_At DEFAULT (sysutcdatetime()),
        RequestedBy   varchar(50)    NOT NULL,
        DecidedAt     datetime2(3)   NULL,
        DecidedBy     varchar(50)    NULL,
        DecisionNote  nvarchar(300)  NULL,
        RefundNo      varchar(30)    NULL,             -- RFN/26-27/000001 when paid
        PaidMode      varchar(10)    NULL,
        PaidRef       nvarchar(60)   NULL,
        PaidAt        datetime2(3)   NULL,
        PaidBy        varchar(50)    NULL
    );
    CREATE INDEX IX_BillRefund_Status ON bill.Refund (FacilityId, Status, RequestedAt);
    CREATE INDEX IX_BillRefund_Patient ON bill.Refund (PatientId);
END
GO

IF OBJECT_ID('bill.Estimate') IS NULL
BEGIN
    CREATE TABLE bill.Estimate (
        EstimateId    bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BillEstimate PRIMARY KEY,
        FacilityId    int            NOT NULL CONSTRAINT FK_BillEstimate_Facility REFERENCES core.Facility (FacilityId),
        EstimateNo    varchar(30)    NOT NULL CONSTRAINT UQ_BillEstimate_No UNIQUE,
        Kind          varchar(10)    NOT NULL CONSTRAINT CK_BillEstimate_Kind CHECK (Kind IN ('SURGERY', 'MEDICAL')),
        PatientId     bigint         NULL CONSTRAINT FK_BillEstimate_Patient REFERENCES pat.Patient (PatientId),
        PatientName   nvarchar(150)  NULL,             -- not registered yet
        Mobile        varchar(15)    NULL,
        Title         nvarchar(200)  NOT NULL,         -- the surgery or the illness
        DoctorId      int            NULL CONSTRAINT FK_BillEstimate_Doctor REFERENCES opd.Doctor (DoctorId),
        BedTypeId     int            NULL,
        WardDays      int            NOT NULL CONSTRAINT DF_BillEstimate_WardDays DEFAULT (0),
        IcuBedTypeId  int            NULL,
        IcuDays       int            NOT NULL CONSTRAINT DF_BillEstimate_IcuDays DEFAULT (0),
        TariffId      int            NULL CONSTRAINT FK_BillEstimate_Tariff REFERENCES bill.Tariff (TariffId),
        ContingencyPercent decimal(5,2) NOT NULL CONSTRAINT DF_BillEstimate_Cont DEFAULT (0),
        SubTotal      decimal(12,2)  NOT NULL,
        Contingency   decimal(12,2)  NOT NULL,
        Total         decimal(12,2)  NOT NULL,
        Notes         nvarchar(1000) NULL,
        ValidTill     date           NULL,
        Status        varchar(10)    NOT NULL CONSTRAINT DF_BillEstimate_Status DEFAULT ('ACTIVE') CONSTRAINT CK_BillEstimate_Status CHECK (Status IN ('ACTIVE', 'CANCELLED')),
        CreatedAt     datetime2(3)   NOT NULL CONSTRAINT DF_BillEstimate_At DEFAULT (sysutcdatetime()),
        CreatedBy     varchar(50)    NOT NULL,
        UpdatedAt     datetime2(3)   NULL,
        UpdatedBy     varchar(50)    NULL
    );
    CREATE INDEX IX_BillEstimate_Date ON bill.Estimate (FacilityId, CreatedAt DESC);
    CREATE INDEX IX_BillEstimate_Patient ON bill.Estimate (PatientId);
END
GO

IF OBJECT_ID('bill.EstimateLine') IS NULL
BEGIN
    CREATE TABLE bill.EstimateLine (
        EstimateLineId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BillEstimateLine PRIMARY KEY,
        EstimateId    bigint         NOT NULL CONSTRAINT FK_BillEstimateLine_Estimate REFERENCES bill.Estimate (EstimateId) ON DELETE CASCADE,
        [LineNo]      smallint       NOT NULL,
        Section       varchar(12)    NOT NULL,         -- STAY, PROCEDURE, DOCTOR, INVESTIGATION, MEDICINE, OTHER
        ServiceId     int            NULL CONSTRAINT FK_BillEstimateLine_Service REFERENCES bill.Service (ServiceId),
        Name          nvarchar(200)  NOT NULL,
        Qty           decimal(9,2)   NOT NULL CONSTRAINT CK_BillEstimateLine_Qty CHECK (Qty > 0),
        Rate          decimal(12,2)  NOT NULL CONSTRAINT CK_BillEstimateLine_Rate CHECK (Rate >= 0),
        Amount        decimal(12,2)  NOT NULL
    );
    CREATE INDEX IX_BillEstimateLine_Estimate ON bill.EstimateLine (EstimateId);
END
GO

/* payments of an OP bill can come from the advance */
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_Payment_Mode' AND definition NOT LIKE '%ADVANCE%')
BEGIN
    ALTER TABLE bill.Payment DROP CONSTRAINT CK_Payment_Mode;
    ALTER TABLE bill.Payment ADD CONSTRAINT CK_Payment_Mode CHECK (Mode IN ('CASH', 'CARD', 'UPI', 'CHEQUE', 'NEFT', 'ADVANCE'));
END
GO

/* the refund matrix to start with: up to Rs 5,000 the roles that may approve discounts; above that, the administrator */
DECLARE @fac int = (SELECT TOP 1 FacilityId FROM core.Facility ORDER BY FacilityId);
IF @fac IS NOT NULL AND NOT EXISTS (SELECT 1 FROM bill.RefundRule)
    INSERT bill.RefundRule (FacilityId, UpToAmount, RoleId, UpdatedBy)
    SELECT DISTINCT @fac, 5000, rp.RoleId, 'change-087' FROM sec.RolePermission rp JOIN sec.Role r ON r.RoleId = rp.RoleId
     WHERE rp.PermissionCode = 'bill.discount.approve' AND r.Code <> 'ADMIN';
GO
PRINT 'Change 087 done: advance deposits, refunds and their approval matrix, estimates.';
GO
