/* =====================================================================
   Change 034: Payer types master ("Who pays" buttons at registration).
   Run once against the HMIS database after 033. Safe to run again.

   - core.PayerType     the buttons under "Who pays": name, button text, order, active, and how each one works:
                          SELF    the patient pays (cash bill)
                          ORG     an organisation pays: pick it from Companies and insurers (credit or free,
                                  as that organisation is set up). Only organisations shown under this type are listed.
                          SCHEME  a government scheme pays: pick the scheme, enter the beneficiary ID
                          FREE    the hospital bears the cost (free bill); a reason can be made compulsory
                        Options per type: ask policy / member ID and valid till, ask employee code,
                        ask beneficiary ID, reason compulsory, a note shown to the registration desk.
                        The four built-in types (CASH, CORP, INS, GOV) can be renamed, reordered or hidden,
                        but not deleted or changed to work another way.
   - core.LookupValue   PAYER_TYPE is kept in step with core.PayerType (names in reports and lists).
   - pat.PatientPayer   + PayerTypeCode (the button chosen), + Reason (why free care); PayerType may now be FREE
   - core.Payer         + PayerTypeCode (which button the organisation is listed under)
   - bill.Bill          + PayerTypeCode (so bills can be counted by payer type, e.g. free care given)
   - ipd.Admission      + PayerTypeCode; PayerType may now be FREE
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID('core.PayerType') IS NULL
BEGIN
    CREATE TABLE core.PayerType (
        Code            varchar(10)    NOT NULL CONSTRAINT PK_PayerType PRIMARY KEY,
        Name            nvarchar(60)   NOT NULL CONSTRAINT UQ_PayerType_Name UNIQUE,
        ButtonLabel     nvarchar(20)   NULL,               -- short text on the button; Name when empty
        Kind            varchar(10)    NULL CONSTRAINT CK_PayerType_Kind CHECK (Kind IN ('SELF', 'ORG', 'SCHEME', 'FREE')),  -- NULL = not set up yet (hidden)
        OrgLabel        nvarchar(40)   NULL,               -- ORG: label of the organisation box, e.g. "Insurer or TPA"
        AskPolicy       bit            NOT NULL CONSTRAINT DF_PayerType_AskPolicy DEFAULT (0),
        AskEmployeeCode bit            NOT NULL CONSTRAINT DF_PayerType_AskEmp DEFAULT (0),
        AskMemberId     bit            NOT NULL CONSTRAINT DF_PayerType_AskMember DEFAULT (0),
        ReasonRequired  bit            NOT NULL CONSTRAINT DF_PayerType_Reason DEFAULT (0),
        Note            nvarchar(200)  NULL,               -- shown at registration, e.g. "Collect the referral letter"
        SortOrder       int            NOT NULL CONSTRAINT DF_PayerType_Sort DEFAULT (0),
        IsActive        bit            NOT NULL CONSTRAINT DF_PayerType_Active DEFAULT (1),
        IsSystem        bit            NOT NULL CONSTRAINT DF_PayerType_System DEFAULT (0),
        CreatedAt       datetime2(3)   NOT NULL CONSTRAINT DF_PayerType_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy       varchar(50)    NOT NULL,
        UpdatedAt       datetime2(3)   NULL,
        UpdatedBy       varchar(50)    NULL,
        CONSTRAINT CK_PayerType_Code CHECK (Code NOT LIKE '%[^A-Z0-9_]%' COLLATE Latin1_General_BIN AND LEN(Code) >= 2)
    );
END
GO

/* Built-in types: keep any name or order already set in Lists and codes. */
DECLARE @sys TABLE (Code varchar(10), Name nvarchar(60), Btn nvarchar(20), Kind varchar(10), OrgLabel nvarchar(40),
                    AskPolicy bit, AskEmp bit, AskMember bit, Sort int);
INSERT @sys VALUES
    ('CASH', N'Self pay',          N'Self pay',    'SELF',   NULL,                 0, 0, 0, 10),
    ('CORP', N'Corporate',         N'Corporate',   'ORG',    N'Company',           1, 1, 0, 20),
    ('INS',  N'Insurance / TPA',   N'Insurance',   'ORG',    N'Insurer or TPA',    1, 0, 0, 30),
    ('GOV',  N'Government scheme', N'Govt scheme', 'SCHEME', NULL,                 0, 0, 1, 40);

INSERT core.PayerType (Code, Name, ButtonLabel, Kind, OrgLabel, AskPolicy, AskEmployeeCode, AskMemberId, SortOrder, IsActive, IsSystem, CreatedBy)
SELECT s.Code, ISNULL(v.Name, s.Name), s.Btn, s.Kind, s.OrgLabel, s.AskPolicy, s.AskEmp, s.AskMember,
       ISNULL(v.SortOrder, s.Sort), ISNULL(v.IsActive, 1), 1, 'system'
  FROM @sys s
  LEFT JOIN core.LookupValue v ON v.TypeCode = 'PAYER_TYPE' AND v.Code = s.Code
 WHERE NOT EXISTS (SELECT 1 FROM core.PayerType t WHERE t.Code = s.Code);

/* Types added earlier in Lists and codes (e.g. FREE) become payer types. "FREE" is set up as free care with a
   compulsory reason; any other is left "not set up" (hidden at registration) until Payer types says how it works. */
INSERT core.PayerType (Code, Name, ButtonLabel, Kind, ReasonRequired, SortOrder, IsActive, IsSystem, CreatedBy)
SELECT v.Code, LEFT(v.Name, 60), LEFT(v.Name, 20),
       CASE WHEN v.Code = 'FREE' THEN 'FREE' END, CASE WHEN v.Code = 'FREE' THEN 1 ELSE 0 END,
       v.SortOrder, v.IsActive, 0, 'system'
  FROM core.LookupValue v
 WHERE v.TypeCode = 'PAYER_TYPE' AND LEN(v.Code) BETWEEN 2 AND 10
   AND NOT EXISTS (SELECT 1 FROM core.PayerType t WHERE t.Code = v.Code)
   AND NOT EXISTS (SELECT 1 FROM core.PayerType t WHERE t.Name = LEFT(v.Name, 60));

/* Lists and codes shows the same names. */
INSERT core.LookupValue (TypeCode, Code, Name, SortOrder, IsActive, CreatedBy)
SELECT 'PAYER_TYPE', t.Code, t.Name, t.SortOrder, t.IsActive, 'system'
  FROM core.PayerType t
 WHERE NOT EXISTS (SELECT 1 FROM core.LookupValue v WHERE v.TypeCode = 'PAYER_TYPE' AND v.Code = t.Code);
GO

/* ---------------------------------------------------------------- pat.PatientPayer */
IF COL_LENGTH('pat.PatientPayer', 'PayerTypeCode') IS NULL
    ALTER TABLE pat.PatientPayer ADD PayerTypeCode varchar(10) NULL CONSTRAINT FK_PatientPayer_PayerType REFERENCES core.PayerType (Code);
IF COL_LENGTH('pat.PatientPayer', 'Reason') IS NULL
    ALTER TABLE pat.PatientPayer ADD Reason nvarchar(200) NULL;
GO
UPDATE pat.PatientPayer SET PayerTypeCode = PayerType WHERE PayerTypeCode IS NULL;

/* PayerType says how the bill is settled: CASH, CORP, INS, GOV, and now FREE. */
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_PatientPayer_Type'
           AND definition NOT LIKE '%FREE%')
    ALTER TABLE pat.PatientPayer DROP CONSTRAINT CK_PatientPayer_Type;
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_PatientPayer_Type')
    ALTER TABLE pat.PatientPayer ADD CONSTRAINT CK_PatientPayer_Type CHECK (PayerType IN ('CASH', 'CORP', 'INS', 'GOV', 'FREE'));
GO

/* ---------------------------------------------------------------- core.Payer: which button lists it */
IF COL_LENGTH('core.Payer', 'PayerTypeCode') IS NULL
    ALTER TABLE core.Payer ADD PayerTypeCode varchar(10) NULL CONSTRAINT FK_Payer_PayerType REFERENCES core.PayerType (Code);
GO
UPDATE core.Payer SET PayerTypeCode = PayerType WHERE PayerTypeCode IS NULL;
GO

/* ---------------------------------------------------------------- bill.Bill */
IF COL_LENGTH('bill.Bill', 'PayerTypeCode') IS NULL
    ALTER TABLE bill.Bill ADD PayerTypeCode varchar(10) NULL;
GO

/* ---------------------------------------------------------------- ipd.Admission */
IF COL_LENGTH('ipd.Admission', 'PayerTypeCode') IS NULL
    ALTER TABLE ipd.Admission ADD PayerTypeCode varchar(10) NULL;
GO
UPDATE ipd.Admission SET PayerTypeCode = PayerType WHERE PayerTypeCode IS NULL;
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_IpdAdmission_Payer' AND definition NOT LIKE '%FREE%')
    ALTER TABLE ipd.Admission DROP CONSTRAINT CK_IpdAdmission_Payer;
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_IpdAdmission_Payer')
    ALTER TABLE ipd.Admission ADD CONSTRAINT CK_IpdAdmission_Payer CHECK (PayerType IN ('CASH', 'CORP', 'INS', 'GOV', 'FREE'));
GO

DECLARE @types int, @hidden int;
SELECT @types = COUNT(*), @hidden = SUM(CASE WHEN Kind IS NULL THEN 1 ELSE 0 END) FROM core.PayerType;
PRINT CONCAT('Change 034 (payer types) applied: ', @types, ' payer types, ', @hidden, ' waiting to be set up in Masters > Billing > Payer types.');
GO
