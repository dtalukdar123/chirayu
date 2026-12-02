/* =====================================================================
   Change 007: service master, tariffs and OP billing.
   Run once against the HMIS database after 006. Safe to run again.

   - Service groups list (SERVICE_GROUP) under Lists and codes.
   - bill.Service        chargeable services with the hospital (cash) price, GST %, SAC code
   - bill.Tariff         payer tariffs (a company, insurer or government scheme):
                         a default % off the hospital price, plus fixed prices
   - bill.TariffItem     fixed tariff price for a service
   - bill.Bill / BillLine / Payment   OP bills, lines and receipts
   - bill.DiscountLimit  the largest discount % each role may give without approval
   - bill.DiscountRequest  discounts above the limit wait here for approval
   - bill.Counter        running numbers per financial year (bills, receipts)
   - Permissions: bill.create, bill.cancel, bill.discount.approve, masters.billing
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

MERGE core.LookupType AS t
USING (VALUES
    ('SERVICE_GROUP', N'Service groups')
) AS s (TypeCode, Name)
ON t.TypeCode = s.TypeCode
WHEN NOT MATCHED THEN INSERT (TypeCode, Name, IsSystem) VALUES (s.TypeCode, s.Name, 1);

MERGE core.LookupValue AS t
USING (VALUES
    ('SERVICE_GROUP', 'CONSULT', N'Consultation', 10),
    ('SERVICE_GROUP', 'REG', N'Registration', 20),
    ('SERVICE_GROUP', 'LAB', N'Laboratory', 30),
    ('SERVICE_GROUP', 'RAD', N'Radiology and imaging', 40),
    ('SERVICE_GROUP', 'CARD', N'Cardiology tests (ECG, Echo, TMT)', 50),
    ('SERVICE_GROUP', 'PROC', N'Procedures', 60),
    ('SERVICE_GROUP', 'DRESS', N'Dressing and minor procedures', 70),
    ('SERVICE_GROUP', 'PHYSIO', N'Physiotherapy', 80),
    ('SERVICE_GROUP', 'DENTAL', N'Dental', 90),
    ('SERVICE_GROUP', 'PKG', N'Health check-up packages', 100),
    ('SERVICE_GROUP', 'CERT', N'Certificates and documents', 110),
    ('SERVICE_GROUP', 'MISC', N'Miscellaneous', 120)
) AS s (TypeCode, Code, Name, SortOrder)
ON t.TypeCode = s.TypeCode AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, CreatedBy) VALUES (s.TypeCode, s.Code, s.Name, s.SortOrder, 'change-007');
GO

IF SCHEMA_ID('bill') IS NULL EXEC('CREATE SCHEMA bill');
GO

IF OBJECT_ID('bill.Service') IS NULL
BEGIN
    CREATE TABLE bill.Service (
        ServiceId       int IDENTITY(1,1) NOT NULL CONSTRAINT PK_Service PRIMARY KEY,
        FacilityId      int            NOT NULL CONSTRAINT FK_Service_Facility REFERENCES core.Facility (FacilityId),
        Code            varchar(20)    NOT NULL,
        Name            nvarchar(150)  NOT NULL,
        GroupCode       varchar(20)    NOT NULL,
        DepartmentId    int            NULL CONSTRAINT FK_Service_Department REFERENCES core.Department (DepartmentId),
        Price           decimal(12,2)  NOT NULL CONSTRAINT DF_Service_Price DEFAULT (0),
        GstPercent      decimal(5,2)   NOT NULL CONSTRAINT DF_Service_Gst DEFAULT (0),
        SacCode         varchar(10)    NULL,
        AllowPriceEdit  bit            NOT NULL CONSTRAINT DF_Service_PriceEdit DEFAULT (0),
        IsSystem        bit            NOT NULL CONSTRAINT DF_Service_System DEFAULT (0),
        IsActive        bit            NOT NULL CONSTRAINT DF_Service_Active DEFAULT (1),
        CreatedAt       datetime2(3)   NOT NULL CONSTRAINT DF_Service_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy       varchar(50)    NOT NULL,
        UpdatedAt       datetime2(3)   NULL,
        UpdatedBy       varchar(50)    NULL,
        CONSTRAINT UQ_Service_Code UNIQUE (FacilityId, Code),
        CONSTRAINT UQ_Service_Name UNIQUE (FacilityId, Name),
        CONSTRAINT CK_Service_Price CHECK (Price >= 0 AND GstPercent BETWEEN 0 AND 28)
    );
    CREATE INDEX IX_Service_Group ON bill.Service (GroupCode, IsActive);
END
GO

IF OBJECT_ID('bill.Tariff') IS NULL
BEGIN
    CREATE TABLE bill.Tariff (
        TariffId               int IDENTITY(1,1) NOT NULL CONSTRAINT PK_Tariff PRIMARY KEY,
        FacilityId             int            NOT NULL CONSTRAINT FK_Tariff_Facility REFERENCES core.Facility (FacilityId),
        Code                   varchar(20)    NOT NULL,
        Name                   nvarchar(150)  NOT NULL,
        PayerId                int            NULL CONSTRAINT FK_Tariff_Payer REFERENCES core.Payer (PayerId),
        SchemeCode             varchar(20)    NULL,
        DefaultDiscountPercent decimal(5,2)   NOT NULL CONSTRAINT DF_Tariff_Disc DEFAULT (0),
        ValidFrom              date           NULL,
        ValidTo                date           NULL,
        IsActive               bit            NOT NULL CONSTRAINT DF_Tariff_Active DEFAULT (1),
        CreatedAt              datetime2(3)   NOT NULL CONSTRAINT DF_Tariff_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy              varchar(50)    NOT NULL,
        UpdatedAt              datetime2(3)   NULL,
        UpdatedBy              varchar(50)    NULL,
        CONSTRAINT UQ_Tariff_Code UNIQUE (FacilityId, Code),
        CONSTRAINT CK_Tariff_Disc CHECK (DefaultDiscountPercent BETWEEN 0 AND 100),
        CONSTRAINT CK_Tariff_Dates CHECK (ValidTo IS NULL OR ValidFrom IS NULL OR ValidTo >= ValidFrom)
    );
    CREATE INDEX IX_Tariff_Payer ON bill.Tariff (PayerId, SchemeCode, IsActive);
END
GO

IF OBJECT_ID('bill.TariffItem') IS NULL
    CREATE TABLE bill.TariffItem (
        TariffId   int           NOT NULL CONSTRAINT FK_TariffItem_Tariff REFERENCES bill.Tariff (TariffId) ON DELETE CASCADE,
        ServiceId  int           NOT NULL CONSTRAINT FK_TariffItem_Service REFERENCES bill.Service (ServiceId),
        Price      decimal(12,2) NOT NULL CONSTRAINT CK_TariffItem_Price CHECK (Price >= 0),
        CONSTRAINT PK_TariffItem PRIMARY KEY (TariffId, ServiceId)
    );
GO

IF OBJECT_ID('bill.Counter') IS NULL
    CREATE TABLE bill.Counter (
        FacilityId  int         NOT NULL,
        Kind        varchar(10) NOT NULL,     -- BILL, RECEIPT
        Period      varchar(10) NOT NULL,     -- financial year, e.g. 26-27
        LastNumber  int         NOT NULL,
        CONSTRAINT PK_BillCounter PRIMARY KEY (FacilityId, Kind, Period)
    );
GO

CREATE OR ALTER PROCEDURE bill.usp_NextNumber
    @FacilityId int, @Kind varchar(10), @Period varchar(10), @Number int OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRAN;
        UPDATE bill.Counter WITH (UPDLOCK, HOLDLOCK)
           SET @Number = LastNumber = LastNumber + 1
         WHERE FacilityId = @FacilityId AND Kind = @Kind AND Period = @Period;
        IF @@ROWCOUNT = 0
        BEGIN
            SET @Number = 1;
            INSERT bill.Counter (FacilityId, Kind, Period, LastNumber) VALUES (@FacilityId, @Kind, @Period, 1);
        END
    COMMIT;
END;
GO

IF OBJECT_ID('bill.DiscountRequest') IS NULL
BEGIN
    CREATE TABLE bill.DiscountRequest (
        RequestId        bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_DiscountRequest PRIMARY KEY,
        FacilityId       int            NOT NULL CONSTRAINT FK_DiscountRequest_Facility REFERENCES core.Facility (FacilityId),
        PatientId        bigint         NOT NULL CONSTRAINT FK_DiscountRequest_Patient REFERENCES pat.Patient (PatientId),
        TariffId         int            NULL,
        GrossAmount      decimal(12,2)  NOT NULL,
        DiscountAmount   decimal(12,2)  NOT NULL,
        DiscountPercent  decimal(6,2)   NOT NULL,
        Reason           nvarchar(200)  NOT NULL,
        LinesJson        nvarchar(max)  NOT NULL CONSTRAINT CK_DiscountRequest_Json CHECK (ISJSON(LinesJson) = 1),
        Status           varchar(10)    NOT NULL CONSTRAINT DF_DiscountRequest_Status DEFAULT ('PENDING'),
        ApprovedAmount   decimal(12,2)  NULL,
        RequestedBy      varchar(50)    NOT NULL,
        RequestedAt      datetime2(3)   NOT NULL CONSTRAINT DF_DiscountRequest_At DEFAULT (sysutcdatetime()),
        DecidedBy        varchar(50)    NULL,
        DecidedAt        datetime2(3)   NULL,
        DecisionNote     nvarchar(200)  NULL,
        BillId           bigint         NULL,
        CONSTRAINT CK_DiscountRequest_Status CHECK (Status IN ('PENDING', 'APPROVED', 'REJECTED', 'USED', 'WITHDRAWN'))
    );
    CREATE INDEX IX_DiscountRequest_Status ON bill.DiscountRequest (FacilityId, Status, RequestedAt);
END
GO

IF OBJECT_ID('bill.Bill') IS NULL
BEGIN
    CREATE TABLE bill.Bill (
        BillId             bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_Bill PRIMARY KEY,
        BillNo             varchar(30)    NOT NULL CONSTRAINT UQ_Bill_No UNIQUE,
        FacilityId         int            NOT NULL CONSTRAINT FK_Bill_Facility REFERENCES core.Facility (FacilityId),
        PatientId          bigint         NOT NULL CONSTRAINT FK_Bill_Patient REFERENCES pat.Patient (PatientId),
        TariffId           int            NULL CONSTRAINT FK_Bill_Tariff REFERENCES bill.Tariff (TariffId),
        PayerId            int            NULL CONSTRAINT FK_Bill_Payer REFERENCES core.Payer (PayerId),
        SchemeCode         varchar(20)    NULL,
        BillDate           datetime2(3)   NOT NULL CONSTRAINT DF_Bill_Date DEFAULT (sysutcdatetime()),
        GrossAmount        decimal(12,2)  NOT NULL,
        DiscountAmount     decimal(12,2)  NOT NULL,
        TaxAmount          decimal(12,2)  NOT NULL,
        RoundOff           decimal(6,2)   NOT NULL,
        NetAmount          decimal(12,2)  NOT NULL,
        PaidAmount         decimal(12,2)  NOT NULL,
        CreditAmount       decimal(12,2)  NOT NULL,     -- to be collected from the payer
        DueAmount          decimal(12,2)  NOT NULL,     -- still to be collected from the patient
        DiscountReason     nvarchar(200)  NULL,
        DiscountRequestId  bigint         NULL CONSTRAINT FK_Bill_DiscountRequest REFERENCES bill.DiscountRequest (RequestId),
        Status             varchar(10)    NOT NULL CONSTRAINT DF_Bill_Status DEFAULT ('FINAL'),
        CancelReason       nvarchar(200)  NULL,
        CancelledAt        datetime2(3)   NULL,
        CancelledBy        varchar(50)    NULL,
        Remarks            nvarchar(250)  NULL,
        RowVer             rowversion     NOT NULL,
        CreatedBy          varchar(50)    NOT NULL,
        CONSTRAINT CK_Bill_Status CHECK (Status IN ('FINAL', 'CANCELLED')),
        CONSTRAINT CK_Bill_Amounts CHECK (NetAmount >= 0 AND PaidAmount >= 0 AND CreditAmount >= 0 AND DueAmount >= 0)
    );
    CREATE INDEX IX_Bill_Patient ON bill.Bill (PatientId, BillDate DESC);
    CREATE INDEX IX_Bill_Date ON bill.Bill (FacilityId, BillDate DESC) INCLUDE (Status, NetAmount);
END
GO

IF OBJECT_ID('bill.BillLine') IS NULL
BEGIN
    CREATE TABLE bill.BillLine (
        BillLineId      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BillLine PRIMARY KEY,
        BillId          bigint         NOT NULL CONSTRAINT FK_BillLine_Bill REFERENCES bill.Bill (BillId),
        [LineNo]        smallint       NOT NULL,   -- bracketed: LINENO is a reserved word
        ServiceId       int            NOT NULL CONSTRAINT FK_BillLine_Service REFERENCES bill.Service (ServiceId),
        ServiceCode     varchar(20)    NOT NULL,
        ServiceName     nvarchar(200)  NOT NULL,     -- as printed on the bill
        DoctorId        int            NULL CONSTRAINT FK_BillLine_Doctor REFERENCES opd.Doctor (DoctorId),
        VisitId         bigint         NULL CONSTRAINT FK_BillLine_Visit REFERENCES opd.Visit (VisitId),
        Qty             int            NOT NULL,
        UnitPrice       decimal(12,2)  NOT NULL,
        BasePrice       decimal(12,2)  NOT NULL,     -- hospital price at the time, for reports
        GrossAmount     decimal(12,2)  NOT NULL,
        DiscountAmount  decimal(12,2)  NOT NULL,
        TaxPercent      decimal(5,2)   NOT NULL,
        TaxAmount       decimal(12,2)  NOT NULL,
        NetAmount       decimal(12,2)  NOT NULL,
        CONSTRAINT UQ_BillLine UNIQUE (BillId, [LineNo])
    );
    CREATE INDEX IX_BillLine_Visit ON bill.BillLine (VisitId) WHERE VisitId IS NOT NULL;
    CREATE INDEX IX_BillLine_Service ON bill.BillLine (ServiceId);
END
GO

IF OBJECT_ID('bill.Payment') IS NULL
BEGIN
    CREATE TABLE bill.Payment (
        PaymentId    bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_Payment PRIMARY KEY,
        BillId       bigint         NOT NULL CONSTRAINT FK_Payment_Bill REFERENCES bill.Bill (BillId),
        ReceiptNo    varchar(30)    NOT NULL,
        Mode         varchar(10)    NOT NULL,
        Amount       decimal(12,2)  NOT NULL,
        Reference    nvarchar(60)   NULL,      -- card last 4 digits, UPI or bank reference, cheque number
        ReceivedAt   datetime2(3)   NOT NULL CONSTRAINT DF_Payment_At DEFAULT (sysutcdatetime()),
        ReceivedBy   varchar(50)    NOT NULL,
        Status       varchar(10)    NOT NULL CONSTRAINT DF_Payment_Status DEFAULT ('ACTIVE'),
        CONSTRAINT CK_Payment_Mode CHECK (Mode IN ('CASH', 'CARD', 'UPI', 'CHEQUE', 'NEFT')),
        CONSTRAINT CK_Payment_Amount CHECK (Amount > 0),
        CONSTRAINT CK_Payment_Status CHECK (Status IN ('ACTIVE', 'CANCELLED'))
    );
    CREATE INDEX IX_Payment_Bill ON bill.Payment (BillId);
    CREATE INDEX IX_Payment_Receipt ON bill.Payment (ReceiptNo);
    CREATE INDEX IX_Payment_Day ON bill.Payment (ReceivedAt) INCLUDE (Mode, Amount, Status, ReceivedBy);
END
GO

IF OBJECT_ID('bill.DiscountLimit') IS NULL
    CREATE TABLE bill.DiscountLimit (
        RoleId      int          NOT NULL CONSTRAINT PK_DiscountLimit PRIMARY KEY CONSTRAINT FK_DiscountLimit_Role REFERENCES sec.Role (RoleId) ON DELETE CASCADE,
        MaxPercent  decimal(5,2) NOT NULL CONSTRAINT CK_DiscountLimit CHECK (MaxPercent BETWEEN 0 AND 100)
    );
GO

/* ---------------- seed ---------------- */
-- The consultation service: OP bills use it for the doctor's fee (the fee comes from the doctor master).
DECLARE @fac int = (SELECT FacilityId FROM core.Facility WHERE Code = 'JMCHRC');
IF @fac IS NOT NULL AND NOT EXISTS (SELECT 1 FROM bill.Service WHERE FacilityId = @fac AND Code = 'CONSULT')
    INSERT bill.Service (FacilityId, Code, Name, GroupCode, Price, GstPercent, SacCode, AllowPriceEdit, IsSystem, CreatedBy)
    VALUES (@fac, 'CONSULT', N'OPD consultation', 'CONSULT', 0, 0, '999312', 0, 1, 'change-007');

INSERT bill.DiscountLimit (RoleId, MaxPercent)
SELECT r.RoleId, v.MaxPercent
  FROM (VALUES ('ADMIN', 100), ('BILLING', 10), ('FRONT_OFFICE', 5)) v (Code, MaxPercent)
  JOIN sec.Role r ON r.Code = v.Code
 WHERE NOT EXISTS (SELECT 1 FROM bill.DiscountLimit x WHERE x.RoleId = r.RoleId);

MERGE sec.Permission AS t
USING (VALUES
    ('bill.create',           'BILLING', N'Make OP bills and collect payments'),
    ('bill.cancel',           'BILLING', N'Cancel bills'),
    ('bill.discount.approve', 'BILLING', N'Approve discounts above the role limit'),
    ('masters.billing',       'BILLING', N'Edit services, tariffs, companies and insurers')
) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode
  FROM sec.Role r
  JOIN sec.Permission p ON (r.Code = 'ADMIN') OR (r.Code IN ('BILLING', 'FRONT_OFFICE') AND p.PermissionCode = 'bill.create')
 WHERE p.PermissionCode IN ('bill.create', 'bill.cancel', 'bill.discount.approve', 'masters.billing')
   AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);

-- Billing staff need to find patients.
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, 'patient.view' FROM sec.Role r
 WHERE r.Code = 'BILLING' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = 'patient.view');
GO

PRINT 'Change 007 applied.';
