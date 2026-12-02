/* =====================================================================
   Change 013: full organisation (company / insurer) master, and Cash / Credit / Free bills.
   Run once against the HMIS database after 012. Safe to run again.

   - Lists: ORG_CLASS (classification: Corporate, PSU, Panel, Insurance, TPA, PPN ...)
            ORG_CATEGORY (None, Free care, Staff, Staff dependent, Students, Camp)
   - core.Payer gains: classification and category, billing type (CREDIT or FREE), where credit
     applies (OPD and IPD / OPD only / IPD only), cash bill overrides for OPD, IPD and pharmacy,
     co-payment %, credit days and limit, MOU dates, contact and address, GST and PAN, policies
     (approval, deposit, estimate, KYC, CCN, case number ...), follow-up validity, pharmacy sale basis,
     and finance GL codes
   - core.PayerContact     other contact people and e-mail IDs
   - core.PayerDocument    documents a patient of this organisation must show
   - core.PayerDoctorFee   consultation fees fixed by the organisation (all doctors or one doctor)
   - bill.Bill gains BillType (CASH, CREDIT, FREE) and FreeAmount
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

MERGE core.LookupType AS t
USING (VALUES
    ('ORG_CLASS',    N'Organisation classification'),
    ('ORG_CATEGORY', N'Organisation category')
) AS s (TypeCode, Name)
ON t.TypeCode = s.TypeCode
WHEN NOT MATCHED THEN INSERT (TypeCode, Name, IsSystem) VALUES (s.TypeCode, s.Name, 1);

MERGE core.LookupValue AS t
USING (VALUES
    ('ORG_CLASS', 'CORPORATE', N'Corporate / organisation', 10),
    ('ORG_CLASS', 'PSU',       N'PSU / Government undertaking', 20),
    ('ORG_CLASS', 'PANEL',     N'Panel', 30),
    ('ORG_CLASS', 'INSURANCE', N'Insurance company', 40),
    ('ORG_CLASS', 'TPA',       N'TPA', 50),
    ('ORG_CLASS', 'PPN',       N'PPN (preferred provider network)', 60),
    ('ORG_CLASS', 'GOVT',      N'Government department', 70),
    ('ORG_CLASS', 'TRUST',     N'Trust / NGO', 80),
    ('ORG_CATEGORY', 'NONE',      N'None', 10),
    ('ORG_CATEGORY', 'FREE_CARE', N'Free care', 20),
    ('ORG_CATEGORY', 'STAFF',     N'Staff', 30),
    ('ORG_CATEGORY', 'STAFF_DEP', N'Staff dependent', 40),
    ('ORG_CATEGORY', 'STUDENT',   N'Students', 50),
    ('ORG_CATEGORY', 'CAMP',      N'Camp', 60)
) AS s (TypeCode, Code, Name, SortOrder)
ON t.TypeCode = s.TypeCode AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, IsActive, CreatedBy) VALUES (s.TypeCode, s.Code, s.Name, s.SortOrder, 1, 'setup');
GO

/* ---------------------------------------------------------------- core.Payer columns */
DECLARE @cols TABLE (Name sysname, Def nvarchar(400));
INSERT @cols VALUES
    -- what it is
    ('Classification',     'varchar(20) NULL'),
    ('Category',           'varchar(20) NOT NULL CONSTRAINT DF_Payer_Category DEFAULT (''NONE'')'),
    ('ShortName',          'nvarchar(40) NULL'),
    ('IsInternational',    'bit NOT NULL CONSTRAINT DF_Payer_Intl DEFAULT (0)'),
    -- how its patients are billed
    ('BillingType',        'varchar(10) NOT NULL CONSTRAINT DF_Payer_BillingType DEFAULT (''CREDIT'')'),
    ('CreditScope',        'varchar(10) NOT NULL CONSTRAINT DF_Payer_CreditScope DEFAULT (''BOTH'')'),
    ('CashBillOpd',        'bit NOT NULL CONSTRAINT DF_Payer_CashOpd DEFAULT (0)'),
    ('CashBillIpd',        'bit NOT NULL CONSTRAINT DF_Payer_CashIpd DEFAULT (0)'),
    ('CashBillPharmacy',   'bit NOT NULL CONSTRAINT DF_Payer_CashPh DEFAULT (0)'),
    ('CopayPercent',       'decimal(5,2) NOT NULL CONSTRAINT DF_Payer_Copay DEFAULT (0)'),
    ('CreditDays',         'int NULL'),
    ('CreditLimit',        'decimal(14,2) NULL'),
    ('DispatchBillDays',   'int NULL'),
    ('SecurityDepositPercent', 'decimal(5,2) NULL'),
    ('MouNumber',          'varchar(50) NULL'),
    ('MouStart',           'date NULL'),
    ('MouEnd',             'date NULL'),
    -- contact
    ('ContactPerson',      'nvarchar(100) NULL'),
    ('Designation',        'nvarchar(80) NULL'),
    ('Phone1',             'varchar(20) NULL'),
    ('Phone2',             'varchar(20) NULL'),
    ('MobileCode',         'varchar(6) NULL'),
    ('Mobile',             'varchar(15) NULL'),
    ('Email',              'varchar(120) NULL'),
    ('Fax',                'varchar(20) NULL'),
    ('Website',            'varchar(150) NULL'),
    ('GstNo',              'varchar(15) NULL'),
    ('PanNo',              'varchar(10) NULL'),
    -- address
    ('AddressLine',        'nvarchar(300) NULL'),
    ('City',               'nvarchar(60) NULL'),
    ('District',           'nvarchar(60) NULL'),
    ('StateCode',          'varchar(20) NULL'),
    ('CountryCode',        'varchar(20) NULL'),
    ('PinCode',            'varchar(10) NULL'),
    -- policies
    ('ConsultFeeFromOrg',  'bit NOT NULL CONSTRAINT DF_Payer_ConsFee DEFAULT (0)'),
    ('RegistrationFeeWaived', 'bit NOT NULL CONSTRAINT DF_Payer_RegFee DEFAULT (0)'),
    ('ApprovalRequired',   'bit NOT NULL CONSTRAINT DF_Payer_Approval DEFAULT (0)'),
    ('EmployeeDetailsOptional', 'bit NOT NULL CONSTRAINT DF_Payer_EmpOpt DEFAULT (0)'),
    ('DepositNotRequired', 'bit NOT NULL CONSTRAINT DF_Payer_NoDeposit DEFAULT (0)'),
    ('EstimateNotRequired','bit NOT NULL CONSTRAINT DF_Payer_NoEstimate DEFAULT (0)'),
    ('KycRequired',        'bit NOT NULL CONSTRAINT DF_Payer_Kyc DEFAULT (0)'),
    ('KycLimit',           'decimal(14,2) NULL'),
    ('CcnRequired',        'bit NOT NULL CONSTRAINT DF_Payer_Ccn DEFAULT (0)'),
    ('CaseNoRequired',     'bit NOT NULL CONSTRAINT DF_Payer_CaseNo DEFAULT (0)'),
    ('SendLabReports',     'bit NOT NULL CONSTRAINT DF_Payer_LabRep DEFAULT (0)'),
    ('HideBillsFromPatient','bit NOT NULL CONSTRAINT DF_Payer_HideBills DEFAULT (0)'),
    ('NoDischargeIndent',  'bit NOT NULL CONSTRAINT DF_Payer_NoDisIndent DEFAULT (0)'),
    ('LowCostBrand',       'bit NOT NULL CONSTRAINT DF_Payer_LowCost DEFAULT (0)'),
    ('ValidityApplies',    'bit NOT NULL CONSTRAINT DF_Payer_Validity DEFAULT (0)'),
    ('FreeFollowUpDays',   'int NULL'),
    ('FreeFollowUpVisits', 'int NULL'),
    ('PharmacySaleBasis',  'varchar(10) NOT NULL CONSTRAINT DF_Payer_SaleBasis DEFAULT (''MRP'')'),
    ('PurchaseAddOnPercent','decimal(5,2) NULL'),
    ('ClaimSubmission',    'varchar(10) NULL'),          -- PORTAL or MAIL
    ('CoverLetterHeader',  'nvarchar(2000) NULL'),
    ('Remarks',            'nvarchar(500) NULL'),
    -- finance (GL codes and ledgers, used by the accounts interface later)
    ('GlOpd',              'varchar(50) NULL'),
    ('GlIpd',              'varchar(50) NULL'),
    ('GlPharmacy',         'varchar(50) NULL'),
    ('GlTdsReceivable',    'varchar(50) NULL'),
    ('GlDisallowed',       'varchar(50) NULL'),
    ('GlMou',              'varchar(50) NULL'),
    ('GlMouDiscount',      'varchar(50) NULL'),
    ('GlCashDiscount',     'varchar(50) NULL'),
    ('GlPortalFees',       'varchar(50) NULL'),
    ('TallyLedger',        'nvarchar(100) NULL'),
    ('CostCenter',         'nvarchar(100) NULL');

DECLARE @n sysname, @d nvarchar(400), @sql nvarchar(800);
DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT Name, Def FROM @cols;
OPEN c;
FETCH NEXT FROM c INTO @n, @d;
WHILE @@FETCH_STATUS = 0
BEGIN
    IF COL_LENGTH('core.Payer', @n) IS NULL
    BEGIN
        SET @sql = N'ALTER TABLE core.Payer ADD ' + QUOTENAME(@n) + N' ' + @d;
        EXEC (@sql);
    END
    FETCH NEXT FROM c INTO @n, @d;
END
CLOSE c; DEALLOCATE c;
GO

IF OBJECT_ID('core.CK_Payer_Options') IS NULL
    ALTER TABLE core.Payer ADD CONSTRAINT CK_Payer_Options CHECK (
        BillingType IN ('CREDIT', 'FREE')
        AND CreditScope IN ('BOTH', 'OPD', 'IPD')
        AND PharmacySaleBasis IN ('MRP', 'PURCHASE')
        AND CopayPercent BETWEEN 0 AND 100
        AND (MouStart IS NULL OR MouEnd IS NULL OR MouEnd >= MouStart));
GO

/* ---------------------------------------------------------------- child tables */
IF OBJECT_ID('core.PayerContact') IS NULL
BEGIN
    CREATE TABLE core.PayerContact (
        PayerContactId int IDENTITY(1,1) NOT NULL CONSTRAINT PK_PayerContact PRIMARY KEY,
        PayerId        int            NOT NULL CONSTRAINT FK_PayerContact_Payer REFERENCES core.Payer (PayerId),
        SortOrder      int            NOT NULL,
        Name           nvarchar(100)  NOT NULL,
        Role           nvarchar(80)   NULL,       -- e.g. Claims, Approvals, Accounts
        Mobile         varchar(15)    NULL,
        Phone          varchar(20)    NULL,
        Email          varchar(120)   NULL
    );
    CREATE INDEX IX_PayerContact_Payer ON core.PayerContact (PayerId, SortOrder);
END
GO

IF OBJECT_ID('core.PayerDocument') IS NULL
BEGIN
    CREATE TABLE core.PayerDocument (
        PayerId      int          NOT NULL CONSTRAINT FK_PayerDocument_Payer REFERENCES core.Payer (PayerId),
        DocTypeCode  varchar(20)  NOT NULL,       -- ID_TYPE list (Aadhaar, PAN, employee ID card ...)
        IsMandatory  bit          NOT NULL CONSTRAINT DF_PayerDocument_Mand DEFAULT (1),
        CONSTRAINT PK_PayerDocument PRIMARY KEY (PayerId, DocTypeCode)
    );
END
GO

IF OBJECT_ID('core.PayerDoctorFee') IS NULL
BEGIN
    CREATE TABLE core.PayerDoctorFee (
        PayerDoctorFeeId int IDENTITY(1,1) NOT NULL CONSTRAINT PK_PayerDoctorFee PRIMARY KEY,
        PayerId      int            NOT NULL CONSTRAINT FK_PayerDoctorFee_Payer REFERENCES core.Payer (PayerId),
        DoctorId     int            NULL CONSTRAINT FK_PayerDoctorFee_Doctor REFERENCES opd.Doctor (DoctorId),   -- NULL = every doctor
        NewVisitFee  decimal(10,2)  NOT NULL,
        FollowUpFee  decimal(10,2)  NOT NULL,
        CONSTRAINT CK_PayerDoctorFee CHECK (NewVisitFee >= 0 AND FollowUpFee >= 0)
    );
    CREATE UNIQUE INDEX UX_PayerDoctorFee ON core.PayerDoctorFee (PayerId, DoctorId);
END
GO

/* ---------------------------------------------------------------- bills: Cash, Credit or Free */
IF COL_LENGTH('bill.Bill', 'BillType') IS NULL
    ALTER TABLE bill.Bill ADD BillType varchar(10) NOT NULL CONSTRAINT DF_Bill_BillType DEFAULT ('CASH');
IF COL_LENGTH('bill.Bill', 'FreeAmount') IS NULL
    ALTER TABLE bill.Bill ADD FreeAmount decimal(12,2) NOT NULL CONSTRAINT DF_Bill_FreeAmount DEFAULT (0);
GO
UPDATE bill.Bill SET BillType = 'CREDIT' WHERE BillType = 'CASH' AND CreditAmount > 0;
IF OBJECT_ID('bill.CK_Bill_Type') IS NULL
    ALTER TABLE bill.Bill ADD CONSTRAINT CK_Bill_Type CHECK (BillType IN ('CASH', 'CREDIT', 'FREE') AND FreeAmount >= 0
        AND (BillType = 'FREE' OR FreeAmount = 0) AND (BillType <> 'CASH' OR CreditAmount = 0));
GO

PRINT 'Change 013 (organisation master, Cash / Credit / Free bills) applied.';
