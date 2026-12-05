/* =====================================================================
   Change 049: IP billing. The running account of an admitted patient, charges posted by themselves,
   bed transfer, packages, the final bill, refunds and discharge.
   Run once against the HMIS database after 048. Safe to run again.

   - bill.IpCharge: every charge on an in-patient's account, one row per service per day.
       Posted by themselves (Source):
         BED    the bed type's charges (bed, nursing, RMO ...) by MIDNIGHT CENSUS: one day for each midnight
                in hospital, and a same-day discharge is one day. The bed held at midnight decides the rate.
                A bed type's 'once' charges (admission charges) are posted once.
         VISIT  the treating consultant's visit, once a day (service IPVISIT), unless switched off for the admission.
         ORDER  investigations and procedures the doctor orders on the ward (nur.Order).
       Added by hand: MANUAL. A package: PACKAGE.
       AutoKey keeps a charge from being posted twice. A charge a user cancels is not posted again.
   - Price: the in-patient price rule of change 025 (tariff by ward class, tariff, hospital by ward class,
     hospital), for the ward class of the bed on that day. The admission's tariff is chosen from the payer.
   - bill.Package / bill.PackageRule: a fixed-price package (itself a service of group IPPKG, so its price can
     differ by ward class and tariff) that covers what its rules list (services or whole groups) for a number of days.
     ipd.AdmissionPackage: a package given to an admission. Covered charges stay on the account at no cost.
   - bill.Bill gains BillKind (OP / IP), DepositAdjusted and RefundAmount. IP bill numbers: IPB/26-27/000001.
   - ipd.Refund: deposit money handed back at the final bill. REF/26-27/000001.
   - Permission ipbill.manage (role BILLING and ADMIN).
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

/* ---------------- admission: tariff and the daily visit */
IF COL_LENGTH('ipd.Admission', 'TariffId') IS NULL
    ALTER TABLE ipd.Admission ADD TariffId int NULL CONSTRAINT FK_IpdAdmission_Tariff REFERENCES bill.Tariff (TariffId);
IF COL_LENGTH('ipd.Admission', 'AutoVisit') IS NULL
    ALTER TABLE ipd.Admission ADD AutoVisit bit NOT NULL CONSTRAINT DF_IpdAdmission_AutoVisit DEFAULT (1);
IF COL_LENGTH('ipd.Admission', 'TariffChosen') IS NULL
    ALTER TABLE ipd.Admission ADD TariffChosen bit NOT NULL CONSTRAINT DF_IpdAdmission_TariffChosen DEFAULT (0);   -- 1 = picked by the biller, not from the payer
IF COL_LENGTH('ipd.Admission', 'DischargedBy') IS NULL
    ALTER TABLE ipd.Admission ADD DischargedBy varchar(50) NULL;
GO

/* ---------------- bills: IP or OP, deposits set off, refund */
IF COL_LENGTH('bill.Bill', 'BillKind') IS NULL
    ALTER TABLE bill.Bill ADD BillKind varchar(2) NOT NULL CONSTRAINT DF_BillBill_Kind DEFAULT ('OP');
IF COL_LENGTH('bill.Bill', 'DepositAdjusted') IS NULL
    ALTER TABLE bill.Bill ADD DepositAdjusted decimal(12,2) NOT NULL CONSTRAINT DF_BillBill_DepAdj DEFAULT (0);
IF COL_LENGTH('bill.Bill', 'RefundAmount') IS NULL
    ALTER TABLE bill.Bill ADD RefundAmount decimal(12,2) NOT NULL CONSTRAINT DF_BillBill_Refund DEFAULT (0);
IF COL_LENGTH('bill.BillLine', 'ServiceDate') IS NULL
    ALTER TABLE bill.BillLine ADD ServiceDate date NULL;            -- IP bills: the day of the charge
GO
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_BillBill_Kind')
    ALTER TABLE bill.Bill ADD CONSTRAINT CK_BillBill_Kind CHECK (BillKind IN ('OP', 'IP'));
GO

/* ---------------- packages */
IF OBJECT_ID('bill.Package') IS NULL
BEGIN
    CREATE TABLE bill.Package (
        PackageId   int IDENTITY(1,1) NOT NULL CONSTRAINT PK_BillPackage PRIMARY KEY,
        FacilityId  int            NOT NULL CONSTRAINT FK_BillPackage_Facility REFERENCES core.Facility (FacilityId),
        ServiceId   int            NOT NULL CONSTRAINT FK_BillPackage_Service REFERENCES bill.Service (ServiceId),   -- name, code and price (by ward class, by tariff)
        Days        int            NOT NULL,                  -- stay the package covers; charges after it are billed
        Notes       nvarchar(500)  NULL,                      -- what is included and excluded, as told to the patient
        CreatedAt   datetime2(3)   NOT NULL CONSTRAINT DF_BillPackage_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy   varchar(50)    NOT NULL,
        UpdatedAt   datetime2(3)   NULL,
        UpdatedBy   varchar(50)    NULL,
        CONSTRAINT UQ_BillPackage_Service UNIQUE (ServiceId),
        CONSTRAINT CK_BillPackage_Days CHECK (Days BETWEEN 1 AND 90)
    );
END
GO
IF OBJECT_ID('bill.PackageRule') IS NULL
BEGIN
    CREATE TABLE bill.PackageRule (
        PackageRuleId  int IDENTITY(1,1) NOT NULL CONSTRAINT PK_BillPackageRule PRIMARY KEY,
        PackageId      int           NOT NULL CONSTRAINT FK_BillPackageRule_Package REFERENCES bill.Package (PackageId) ON DELETE CASCADE,
        ServiceId      int           NULL CONSTRAINT FK_BillPackageRule_Service REFERENCES bill.Service (ServiceId),
        GroupCode      varchar(20)   NULL,                    -- SERVICE_GROUP: every service of the group
        CONSTRAINT CK_BillPackageRule CHECK ((ServiceId IS NULL AND GroupCode IS NOT NULL) OR (ServiceId IS NOT NULL AND GroupCode IS NULL))
    );
    CREATE INDEX IX_BillPackageRule_Package ON bill.PackageRule (PackageId);
END
GO

/* ---------------- the running account */
IF OBJECT_ID('bill.IpCharge') IS NULL
BEGIN
    CREATE TABLE bill.IpCharge (
        IpChargeId    bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BillIpCharge PRIMARY KEY,
        AdmissionId   bigint         NOT NULL CONSTRAINT FK_BillIpCharge_Admission REFERENCES ipd.Admission (AdmissionId),
        ChargeDate    date           NOT NULL,               -- the day of service (hospital's local date)
        ServiceId     int            NOT NULL CONSTRAINT FK_BillIpCharge_Service REFERENCES bill.Service (ServiceId),
        ServiceCode   varchar(20)    NOT NULL,
        ServiceName   nvarchar(200)  NOT NULL,
        GroupCode     varchar(20)    NOT NULL,
        DoctorId      int            NULL CONSTRAINT FK_BillIpCharge_Doctor REFERENCES opd.Doctor (DoctorId),
        BedId         int            NULL CONSTRAINT FK_BillIpCharge_Bed REFERENCES ipd.Bed (BedId),
        WardClassCode varchar(20)    NULL,                   -- class the price was taken for
        Qty           int            NOT NULL,
        UnitPrice     decimal(12,2)  NOT NULL,
        BasePrice     decimal(12,2)  NOT NULL,               -- hospital price at the time
        GrossAmount   decimal(12,2)  NOT NULL,
        TaxPercent    decimal(5,2)   NOT NULL,
        Source        varchar(10)    NOT NULL,
        AutoKey       varchar(80)    NULL,
        Remarks       nvarchar(200)  NULL,
        Status        varchar(10)    NOT NULL CONSTRAINT DF_BillIpCharge_Status DEFAULT ('ACTIVE'),
        CancelReason  nvarchar(200)  NULL,
        CancelledAt   datetime2(3)   NULL,
        CancelledBy   varchar(50)    NULL,
        BillId        bigint         NULL CONSTRAINT FK_BillIpCharge_Bill REFERENCES bill.Bill (BillId),
        CreatedAt     datetime2(3)   NOT NULL CONSTRAINT DF_BillIpCharge_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy     varchar(50)    NOT NULL,
        CONSTRAINT CK_BillIpCharge_Source CHECK (Source IN ('BED', 'VISIT', 'ORDER', 'MANUAL', 'PACKAGE')),
        CONSTRAINT CK_BillIpCharge_Status CHECK (Status IN ('ACTIVE', 'CANCELLED')),
        CONSTRAINT CK_BillIpCharge_Amounts CHECK (Qty BETWEEN 1 AND 999 AND UnitPrice >= 0 AND BasePrice >= 0 AND GrossAmount >= 0)
    );
    CREATE INDEX IX_BillIpCharge_Admission ON bill.IpCharge (AdmissionId, Status, ChargeDate);
    CREATE UNIQUE INDEX UX_BillIpCharge_Auto ON bill.IpCharge (AdmissionId, AutoKey) WHERE AutoKey IS NOT NULL AND Status = 'ACTIVE';
    CREATE INDEX IX_BillIpCharge_Bill ON bill.IpCharge (BillId) WHERE BillId IS NOT NULL;
END
GO

IF OBJECT_ID('ipd.AdmissionPackage') IS NULL
BEGIN
    CREATE TABLE ipd.AdmissionPackage (
        AdmissionPackageId  bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_IpdAdmissionPackage PRIMARY KEY,
        AdmissionId         bigint         NOT NULL CONSTRAINT FK_IpdAdmPkg_Admission REFERENCES ipd.Admission (AdmissionId),
        PackageId           int            NOT NULL CONSTRAINT FK_IpdAdmPkg_Package REFERENCES bill.Package (PackageId),
        IpChargeId          bigint         NULL CONSTRAINT FK_IpdAdmPkg_Charge REFERENCES bill.IpCharge (IpChargeId),
        FromDate            date           NOT NULL,
        ToDate              date           NOT NULL,
        Status              varchar(10)    NOT NULL CONSTRAINT DF_IpdAdmPkg_Status DEFAULT ('ACTIVE'),
        CancelReason        nvarchar(200)  NULL,
        CreatedAt           datetime2(3)   NOT NULL CONSTRAINT DF_IpdAdmPkg_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy           varchar(50)    NOT NULL,
        CONSTRAINT CK_IpdAdmPkg CHECK (Status IN ('ACTIVE', 'CANCELLED') AND ToDate >= FromDate)
    );
    CREATE INDEX IX_IpdAdmPkg_Admission ON ipd.AdmissionPackage (AdmissionId, Status);
END
GO

IF OBJECT_ID('ipd.Refund') IS NULL
BEGIN
    CREATE TABLE ipd.Refund (
        RefundId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_IpdRefund PRIMARY KEY,
        AdmissionId  bigint         NOT NULL CONSTRAINT FK_IpdRefund_Admission REFERENCES ipd.Admission (AdmissionId),
        BillId       bigint         NOT NULL CONSTRAINT FK_IpdRefund_Bill REFERENCES bill.Bill (BillId),
        ReceiptNo    varchar(30)    NOT NULL CONSTRAINT UQ_IpdRefund_No UNIQUE,
        Mode         varchar(10)    NOT NULL,
        Amount       decimal(12,2)  NOT NULL CONSTRAINT CK_IpdRefund_Amount CHECK (Amount > 0),
        Reference    varchar(60)    NULL,
        PaidAt       datetime2(3)   NOT NULL CONSTRAINT DF_IpdRefund_At DEFAULT (sysutcdatetime()),
        PaidBy       varchar(50)    NOT NULL,
        Status       varchar(10)    NOT NULL CONSTRAINT DF_IpdRefund_Status DEFAULT ('OK'),
        CONSTRAINT CK_IpdRefund CHECK (Mode IN ('CASH', 'CARD', 'UPI', 'CHEQUE', 'NEFT') AND Status IN ('OK', 'CANCELLED'))
    );
    CREATE INDEX IX_IpdRefund_Admission ON ipd.Refund (AdmissionId);
END
GO

/* ---------------- lists and services */
MERGE core.LookupValue AS t
USING (VALUES ('SERVICE_GROUP', 'IPPKG', N'In-patient packages', 140)) AS s (TypeCode, Code, Name, SortOrder)
ON t.TypeCode = s.TypeCode AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, CreatedBy) VALUES (s.TypeCode, s.Code, s.Name, s.SortOrder, 'change-049');
GO

-- The consultant's daily visit. Priced by ward class (and by tariff) in the service master.
INSERT bill.Service (FacilityId, Code, Name, GroupCode, Price, GstPercent, ChargeUnit, AutoPost, AllowZeroRate, DoctorRequirement, CreatedBy)
SELECT f.FacilityId, 'IPVISIT', N'Consultant visit (in-patient)', 'CONSULT', 0, 0, 'DAY', 1, 1, 'OPTIONAL', 'change-049'
  FROM core.Facility f
 WHERE NOT EXISTS (SELECT 1 FROM bill.Service s WHERE s.FacilityId = f.FacilityId AND (s.Code = 'IPVISIT' OR s.Name = N'Consultant visit (in-patient)'));
GO

/* ---------------- permission */
MERGE sec.Permission AS t
USING (VALUES ('ipbill.manage', 'BILLING', N'IP billing: post and cancel charges, packages, final bill, refunds and discharge', 50)) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, 'ipbill.manage' FROM sec.Role r
 WHERE r.Code IN ('ADMIN', 'BILLING')
   AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = 'ipbill.manage');
GO

PRINT 'Change 049 done: IP billing, packages, refunds and discharge.';
GO
