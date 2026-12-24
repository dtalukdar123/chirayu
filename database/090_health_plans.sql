/* =====================================================================
   Change 090: Health Plans.
     hp.HealthPlan            a membership plan: fee, how long it lasts, how many family members it covers
     hp.PlanBenefit     what members get: DISCOUNT (a % off), FREE (a number of services free in the
                        plan's term) on every service, a service group or one service; WALLET (credit put
                        in the patient's wallet when they join, spent before their own money, not refundable)
     hp.Enrolment       a plan given to a patient (HP/26-27/000001), fee paid (HPF/... receipt), term
     hp.EnrolmentMember the patients it covers (the main member is one of them)
     hp.Usage           the plan ledger: each discount or free service given on an OP bill; reversed when
                        the bill is cancelled
     hp.Wallet          plan wallet credit: LOAD when the patient joins, USE on an OP bill (payment mode WALLET),
                        RETURN when that bill is cancelled, LAPSE when the plan is cancelled or runs out.
                        Not refundable; the patient's own money stays in the advance account (change 087).
     bill.Payment mode WALLET; bill.Refund source PLAN (a plan fee given back).
   Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF SCHEMA_ID('hp') IS NULL EXEC('CREATE SCHEMA hp');
GO
IF OBJECT_ID('hp.HealthPlan') IS NULL
BEGIN
    CREATE TABLE hp.HealthPlan (
        PlanId         int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HpPlan PRIMARY KEY,
        FacilityId     int            NOT NULL CONSTRAINT FK_HpPlan_Facility REFERENCES core.Facility (FacilityId),
        Code           varchar(20)    NOT NULL,
        Name           nvarchar(120)  NOT NULL,
        Fee            decimal(10,2)  NOT NULL CONSTRAINT CK_HpPlan_Fee CHECK (Fee >= 0),
        ValidityMonths tinyint        NOT NULL CONSTRAINT CK_HpPlan_Months CHECK (ValidityMonths BETWEEN 1 AND 60),
        MaxMembers     tinyint        NOT NULL CONSTRAINT DF_HpPlan_Members DEFAULT (1) CONSTRAINT CK_HpPlan_Members CHECK (MaxMembers BETWEEN 1 AND 20),
        Description    nvarchar(500)  NULL,
        Terms          nvarchar(1000) NULL,
        IsActive       bit            NOT NULL CONSTRAINT DF_HpPlan_Active DEFAULT (1),
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_HpPlan_At DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL,
        UpdatedAt      datetime2(3)   NULL,
        UpdatedBy      varchar(50)    NULL,
        CONSTRAINT UQ_HpPlan_Code UNIQUE (FacilityId, Code)
    );
END
GO
IF OBJECT_ID('hp.PlanBenefit') IS NULL
BEGIN
    CREATE TABLE hp.PlanBenefit (
        BenefitId   int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HpPlanBenefit PRIMARY KEY,
        PlanId      int            NOT NULL CONSTRAINT FK_HpPlanBenefit_Plan REFERENCES hp.HealthPlan (PlanId) ON DELETE CASCADE,
        Kind        varchar(8)     NOT NULL CONSTRAINT CK_HpPlanBenefit_Kind CHECK (Kind IN ('DISCOUNT', 'FREE', 'WALLET')),
        GroupCode   varchar(20)    NULL,           -- a service group; NULL with no ServiceId = every service
        ServiceId   int            NULL CONSTRAINT FK_HpPlanBenefit_Service REFERENCES bill.Service (ServiceId),
        Pct         decimal(5,2)   NULL,           -- DISCOUNT
        Quantity    smallint       NULL,           -- FREE: how many in the term, for the whole family
        Amount      decimal(10,2)  NULL,           -- WALLET
        SortOrder   smallint       NOT NULL CONSTRAINT DF_HpPlanBenefit_Sort DEFAULT (0),
        CONSTRAINT CK_HpPlanBenefit_Value CHECK ((Kind = 'DISCOUNT' AND Pct > 0 AND Pct <= 100) OR (Kind = 'FREE' AND Quantity > 0) OR (Kind = 'WALLET' AND Amount > 0))
    );
    CREATE INDEX IX_HpPlanBenefit_Plan ON hp.PlanBenefit (PlanId);
END
GO
IF OBJECT_ID('hp.Enrolment') IS NULL
BEGIN
    CREATE TABLE hp.Enrolment (
        EnrolmentId  bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_HpEnrolment PRIMARY KEY,
        FacilityId   int            NOT NULL CONSTRAINT FK_HpEnrolment_Facility REFERENCES core.Facility (FacilityId),
        EnrolmentNo  varchar(30)    NOT NULL CONSTRAINT UQ_HpEnrolment_No UNIQUE,
        PlanId       int            NOT NULL CONSTRAINT FK_HpEnrolment_Plan REFERENCES hp.HealthPlan (PlanId),
        PatientId    bigint         NOT NULL CONSTRAINT FK_HpEnrolment_Patient REFERENCES pat.Patient (PatientId),   -- the main member
        StartDate    date           NOT NULL,
        EndDate      date           NOT NULL,
        Fee          decimal(10,2)  NOT NULL,
        ReceiptNo    varchar(30)    NULL,
        PayMode      varchar(10)    NULL,
        PayRef       nvarchar(60)   NULL,
        RenewedFrom  bigint         NULL,
        Status       varchar(10)    NOT NULL CONSTRAINT DF_HpEnrolment_Status DEFAULT ('ACTIVE') CONSTRAINT CK_HpEnrolment_Status CHECK (Status IN ('ACTIVE', 'CANCELLED')),
        CancelReason nvarchar(200)  NULL,
        CancelledAt  datetime2(3)   NULL,
        CancelledBy  varchar(50)    NULL,
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_HpEnrolment_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        CONSTRAINT CK_HpEnrolment_Dates CHECK (EndDate >= StartDate)
    );
    CREATE INDEX IX_HpEnrolment_Patient ON hp.Enrolment (PatientId, Status);
    CREATE INDEX IX_HpEnrolment_Dates ON hp.Enrolment (FacilityId, EndDate, Status);
END
GO
IF OBJECT_ID('hp.EnrolmentMember') IS NULL
BEGIN
    CREATE TABLE hp.EnrolmentMember (
        EnrolmentId bigint      NOT NULL CONSTRAINT FK_HpMember_Enrolment REFERENCES hp.Enrolment (EnrolmentId) ON DELETE CASCADE,
        PatientId   bigint      NOT NULL CONSTRAINT FK_HpMember_Patient REFERENCES pat.Patient (PatientId),
        Relation    varchar(15) NULL,
        CONSTRAINT PK_HpEnrolmentMember PRIMARY KEY (EnrolmentId, PatientId)
    );
    CREATE INDEX IX_HpMember_Patient ON hp.EnrolmentMember (PatientId);
END
GO
IF OBJECT_ID('hp.Usage') IS NULL
BEGIN
    CREATE TABLE hp.Usage (
        UsageId      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_HpUsage PRIMARY KEY,
        EnrolmentId  bigint         NOT NULL CONSTRAINT FK_HpUsage_Enrolment REFERENCES hp.Enrolment (EnrolmentId),
        BenefitId    int            NOT NULL CONSTRAINT FK_HpUsage_Benefit REFERENCES hp.PlanBenefit (BenefitId),
        PatientId    bigint         NOT NULL CONSTRAINT FK_HpUsage_Patient REFERENCES pat.Patient (PatientId),
        BillId       bigint         NOT NULL CONSTRAINT FK_HpUsage_Bill REFERENCES bill.Bill (BillId),
        ServiceId    int            NULL,
        ServiceName  nvarchar(150)  NOT NULL,
        Qty          smallint       NOT NULL,   -- FREE: how many given free
        Amount       decimal(12,2)  NOT NULL,   -- the money off
        Status       varchar(10)    NOT NULL CONSTRAINT DF_HpUsage_Status DEFAULT ('OK') CONSTRAINT CK_HpUsage_Status CHECK (Status IN ('OK', 'REVERSED')),
        At           datetime2(3)   NOT NULL CONSTRAINT DF_HpUsage_At DEFAULT (sysutcdatetime()),
        DoneBy       varchar(50)    NOT NULL
    );
    CREATE INDEX IX_HpUsage_Enrolment ON hp.Usage (EnrolmentId, BenefitId, Status);
    CREATE INDEX IX_HpUsage_Bill ON hp.Usage (BillId);
END
GO
IF OBJECT_ID('hp.Wallet') IS NULL
BEGIN
    CREATE TABLE hp.Wallet (
        WalletId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_HpWallet PRIMARY KEY,
        EnrolmentId  bigint         NOT NULL CONSTRAINT FK_HpWallet_Enrolment REFERENCES hp.Enrolment (EnrolmentId),
        Kind         varchar(8)     NOT NULL CONSTRAINT CK_HpWallet_Kind CHECK (Kind IN ('LOAD', 'USE', 'RETURN', 'LAPSE')),
        Amount       decimal(12,2)  NOT NULL,   -- + into the wallet, - out of it
        BillId       bigint         NULL CONSTRAINT FK_HpWallet_Bill REFERENCES bill.Bill (BillId),
        PatientId    bigint         NULL CONSTRAINT FK_HpWallet_Patient REFERENCES pat.Patient (PatientId),   -- the member who used it
        Remarks      nvarchar(200)  NULL,
        At           datetime2(3)   NOT NULL CONSTRAINT DF_HpWallet_At DEFAULT (sysutcdatetime()),
        DoneBy       varchar(50)    NOT NULL
    );
    CREATE INDEX IX_HpWallet_Enrolment ON hp.Wallet (EnrolmentId);
END
GO
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_Payment_Mode' AND definition NOT LIKE '%WALLET%')
BEGIN
    ALTER TABLE bill.Payment DROP CONSTRAINT CK_Payment_Mode;
    ALTER TABLE bill.Payment ADD CONSTRAINT CK_Payment_Mode CHECK (Mode IN ('CASH', 'CARD', 'UPI', 'CHEQUE', 'NEFT', 'ADVANCE', 'WALLET'));
END
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_BillRefund_Source' AND definition NOT LIKE '%PLAN%')
BEGIN
    ALTER TABLE bill.Refund DROP CONSTRAINT CK_BillRefund_Source;
    ALTER TABLE bill.Refund ADD CONSTRAINT CK_BillRefund_Source CHECK (Source IN ('ADVANCE', 'BILL', 'PLAN'));
END
GO
MERGE sec.Permission AS t
USING (VALUES ('plan.manage', 'BILLING', N'Health plans: create and change plans'),
              ('plan.enrol',  'BILLING', N'Health plans: enrol patients and take the fee')) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN MATCHED THEN UPDATE SET Name = s.Name
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT DISTINCT rp.RoleId, v.p FROM sec.RolePermission rp
  JOIN (VALUES ('masters.billing', 'plan.manage'), ('bill.create', 'plan.enrol')) v(src, p) ON v.src = rp.PermissionCode
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = rp.RoleId AND x.PermissionCode = v.p);
GO
PRINT 'Change 090 done: health plans.';
GO
