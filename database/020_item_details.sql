/* =====================================================================
   Change 020: a fuller item master (modelled on the Shivam item master) and a generic (composition) master.
   Run once against the HMIS database after 019. Safe to run again.

   - scm.Generic           generics / compositions: HSN, GST and antibiotic class that new items take from them
   - scm.Item gains        generic link, form, manual (old) code, strength, route, status (active / no purchase / quarantine / inactive),
                           sale policy (MRP or margin, OP and IP discount), brand type, storage type, order multiple,
                           minimum shelf life on purchase, sale-block days before expiry, returnable, billing head, GL code,
                           DPCO details, ABC / VED / risk, LASA, formulary, emergency, restricted antibiotic (AWaRe),
                           loose sale, decimal quantity, consignment, infusion, rate contract, asset, diet, blood bank, CSSD,
                           reusable, disposable and auto-consumption flags
   - scm.ItemStoreLevel gains SafetyStock
   Lists: ITEM_FORM; DRUG_SCHEDULE gains C, C1 and food supplement; BILL_HEAD gains pharmacy, consumable and implant charges.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

MERGE core.LookupType AS t
USING (VALUES ('ITEM_FORM', N'Item forms (dosage form or kind)')) AS s (TypeCode, Name)
ON t.TypeCode = s.TypeCode
WHEN NOT MATCHED THEN INSERT (TypeCode, Name, IsSystem) VALUES (s.TypeCode, s.Name, 1);

MERGE core.LookupValue AS t
USING (VALUES
    ('ITEM_FORM', 'TAB', N'Tablet', 10), ('ITEM_FORM', 'CAP', N'Capsule', 20), ('ITEM_FORM', 'SYP', N'Syrup', 30), ('ITEM_FORM', 'SUSP', N'Suspension', 40),
    ('ITEM_FORM', 'INJ', N'Injection', 50), ('ITEM_FORM', 'INF', N'Infusion / IV fluid', 60), ('ITEM_FORM', 'DROP', N'Drops', 70), ('ITEM_FORM', 'OINT', N'Ointment', 80),
    ('ITEM_FORM', 'CREAM', N'Cream', 90), ('ITEM_FORM', 'GEL', N'Gel', 100), ('ITEM_FORM', 'LOTION', N'Lotion', 110), ('ITEM_FORM', 'INH', N'Inhaler / rotacap', 120),
    ('ITEM_FORM', 'NEB', N'Respule / nebuliser', 130), ('ITEM_FORM', 'POWDER', N'Powder', 140), ('ITEM_FORM', 'SACHET', N'Sachet', 150), ('ITEM_FORM', 'SPRAY', N'Spray', 160),
    ('ITEM_FORM', 'SUPP', N'Suppository', 170), ('ITEM_FORM', 'SOLN', N'Solution', 180), ('ITEM_FORM', 'VACCINE', N'Vaccine', 190),
    ('ITEM_FORM', 'SURGICAL', N'Surgical item', 300), ('ITEM_FORM', 'SUTURE', N'Suture', 310), ('ITEM_FORM', 'IMPLANT', N'Implant', 320), ('ITEM_FORM', 'REAGENT', N'Reagent / kit', 330),
    ('ITEM_FORM', 'GENERAL', N'General item', 400),
    ('BILL_HEAD', 'PHARM', N'Pharmacy charges', 70), ('BILL_HEAD', 'CONSUM', N'Consumable charges', 80), ('BILL_HEAD', 'IMPLANT', N'Implant charges', 90),
    ('DRUG_SCHEDULE', 'C', N'Schedule C', 70), ('DRUG_SCHEDULE', 'C1', N'Schedule C1', 80), ('DRUG_SCHEDULE', 'FOOD', N'Food supplement', 90)
) AS s (TypeCode, Code, Name, SortOrder)
ON t.TypeCode = s.TypeCode AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, CreatedBy) VALUES (s.TypeCode, s.Code, s.Name, s.SortOrder, 'change-020');
GO

IF OBJECT_ID('scm.Generic') IS NULL
    CREATE TABLE scm.Generic (
        GenericId              int IDENTITY(1,1) NOT NULL CONSTRAINT PK_ScmGeneric PRIMARY KEY,
        Code                   varchar(10)    NOT NULL CONSTRAINT UQ_ScmGeneric_Code UNIQUE,   -- GEN0001
        Name                   nvarchar(250)  NOT NULL CONSTRAINT UQ_ScmGeneric_Name UNIQUE,   -- e.g. Paracetamol 650 mg
        TherapeuticClass       nvarchar(100)  NULL,         -- e.g. Analgesic, Antibiotic
        HsnCode                varchar(10)    NULL,
        GstPercent             decimal(5,2)   NULL,
        ScheduleCode           varchar(20)    NULL,         -- DRUG_SCHEDULE
        IsRestrictedAntibiotic bit            NOT NULL CONSTRAINT DF_ScmGeneric_Restr DEFAULT (0),
        AwareCategory          varchar(10)    NULL,         -- WHO AWaRe: ACCESS, WATCH, RESERVE
        IsActive               bit            NOT NULL CONSTRAINT DF_ScmGeneric_Active DEFAULT (1),
        CreatedAt              datetime2(3)   NOT NULL CONSTRAINT DF_ScmGeneric_At DEFAULT (sysutcdatetime()),
        CreatedBy              varchar(50)    NOT NULL,
        UpdatedAt              datetime2(3)   NULL,
        UpdatedBy              varchar(50)    NULL,
        CONSTRAINT CK_ScmGeneric_Aware CHECK (AwareCategory IS NULL OR AwareCategory IN ('ACCESS', 'WATCH', 'RESERVE'))
    );
GO

/* ---------------- new item columns */
IF COL_LENGTH('scm.Item', 'GenericId') IS NULL ALTER TABLE scm.Item ADD GenericId int NULL CONSTRAINT FK_ScmItem_Generic REFERENCES scm.Generic (GenericId);
IF COL_LENGTH('scm.Item', 'FormCode') IS NULL ALTER TABLE scm.Item ADD FormCode varchar(20) NULL;
IF COL_LENGTH('scm.Item', 'ManualCode') IS NULL ALTER TABLE scm.Item ADD ManualCode varchar(30) NULL;
IF COL_LENGTH('scm.Item', 'Strength') IS NULL ALTER TABLE scm.Item ADD Strength nvarchar(60) NULL;
IF COL_LENGTH('scm.Item', 'RouteCode') IS NULL ALTER TABLE scm.Item ADD RouteCode varchar(20) NULL;
IF COL_LENGTH('scm.Item', 'ItemStatus') IS NULL ALTER TABLE scm.Item ADD ItemStatus varchar(12) NOT NULL CONSTRAINT DF_ScmItem_Status DEFAULT ('ACTIVE');
IF COL_LENGTH('scm.Item', 'BrandType') IS NULL ALTER TABLE scm.Item ADD BrandType varchar(10) NULL;
IF COL_LENGTH('scm.Item', 'SalePriceBasis') IS NULL ALTER TABLE scm.Item ADD SalePriceBasis varchar(10) NOT NULL CONSTRAINT DF_ScmItem_SaleBasis DEFAULT ('MRP');
IF COL_LENGTH('scm.Item', 'MarginPercent') IS NULL ALTER TABLE scm.Item ADD MarginPercent decimal(6,2) NULL;
IF COL_LENGTH('scm.Item', 'OpDiscountPercent') IS NULL ALTER TABLE scm.Item ADD OpDiscountPercent decimal(5,2) NULL;
IF COL_LENGTH('scm.Item', 'IpDiscountPercent') IS NULL ALTER TABLE scm.Item ADD IpDiscountPercent decimal(5,2) NULL;
IF COL_LENGTH('scm.Item', 'StorageType') IS NULL ALTER TABLE scm.Item ADD StorageType varchar(10) NOT NULL CONSTRAINT DF_ScmItem_Storage DEFAULT ('NORMAL');
IF COL_LENGTH('scm.Item', 'OrderMultiple') IS NULL ALTER TABLE scm.Item ADD OrderMultiple int NULL;
IF COL_LENGTH('scm.Item', 'MinShelfLifeDays') IS NULL ALTER TABLE scm.Item ADD MinShelfLifeDays smallint NULL;
IF COL_LENGTH('scm.Item', 'SaleBlockDays') IS NULL ALTER TABLE scm.Item ADD SaleBlockDays smallint NULL;
IF COL_LENGTH('scm.Item', 'IsReturnable') IS NULL ALTER TABLE scm.Item ADD IsReturnable bit NOT NULL CONSTRAINT DF_ScmItem_Returnable DEFAULT (1);
IF COL_LENGTH('scm.Item', 'BillHeadCode') IS NULL ALTER TABLE scm.Item ADD BillHeadCode varchar(20) NULL;
IF COL_LENGTH('scm.Item', 'GlCode') IS NULL ALTER TABLE scm.Item ADD GlCode varchar(30) NULL;
IF COL_LENGTH('scm.Item', 'IsDpco') IS NULL ALTER TABLE scm.Item ADD IsDpco bit NOT NULL CONSTRAINT DF_ScmItem_Dpco DEFAULT (0);
IF COL_LENGTH('scm.Item', 'DpcoCeilingPrice') IS NULL ALTER TABLE scm.Item ADD DpcoCeilingPrice decimal(14,2) NULL;
IF COL_LENGTH('scm.Item', 'DpcoNotificationNo') IS NULL ALTER TABLE scm.Item ADD DpcoNotificationNo nvarchar(60) NULL;
IF COL_LENGTH('scm.Item', 'DpcoNotificationDate') IS NULL ALTER TABLE scm.Item ADD DpcoNotificationDate date NULL;
IF COL_LENGTH('scm.Item', 'AbcClass') IS NULL ALTER TABLE scm.Item ADD AbcClass char(1) NULL;
IF COL_LENGTH('scm.Item', 'VedClass') IS NULL ALTER TABLE scm.Item ADD VedClass char(1) NULL;
IF COL_LENGTH('scm.Item', 'RiskLevel') IS NULL ALTER TABLE scm.Item ADD RiskLevel varchar(6) NULL;
IF COL_LENGTH('scm.Item', 'AwareCategory') IS NULL ALTER TABLE scm.Item ADD AwareCategory varchar(10) NULL;
IF COL_LENGTH('scm.Item', 'Flags') IS NULL ALTER TABLE scm.Item ADD Flags varchar(400) NULL;   -- the yes / no properties, comma separated (see FLAGS in Scm/ScmService.cs)
IF COL_LENGTH('scm.ItemStoreLevel', 'SafetyStock') IS NULL ALTER TABLE scm.ItemStoreLevel ADD SafetyStock decimal(14,3) NULL;
GO

IF OBJECT_ID('CK_ScmItem_Status') IS NULL
    ALTER TABLE scm.Item ADD CONSTRAINT CK_ScmItem_Status CHECK (ItemStatus IN ('ACTIVE', 'NO_PURCHASE', 'QUARANTINE', 'INACTIVE'));
IF OBJECT_ID('CK_ScmItem_SaleBasis') IS NULL
    ALTER TABLE scm.Item ADD CONSTRAINT CK_ScmItem_SaleBasis CHECK (SalePriceBasis IN ('MRP', 'MARGIN'));
IF OBJECT_ID('CK_ScmItem_StorageType') IS NULL
    ALTER TABLE scm.Item ADD CONSTRAINT CK_ScmItem_StorageType CHECK (StorageType IN ('NORMAL', 'COLD', 'WARM'));
IF OBJECT_ID('CK_ScmItem_Classes') IS NULL
    ALTER TABLE scm.Item ADD CONSTRAINT CK_ScmItem_Classes CHECK ((AbcClass IS NULL OR AbcClass IN ('A', 'B', 'C')) AND (VedClass IS NULL OR VedClass IN ('V', 'E', 'D'))
        AND (RiskLevel IS NULL OR RiskLevel IN ('HIGH', 'MEDIUM', 'LOW')) AND (AwareCategory IS NULL OR AwareCategory IN ('ACCESS', 'WATCH', 'RESERVE'))
        AND (BrandType IS NULL OR BrandType IN ('BRAND', 'GENERIC', 'MONOPOLY')));
GO

/* ---------------- fill the new columns for the items made by change 019 */
UPDATE scm.Item SET ItemStatus = CASE WHEN IsActive = 1 THEN 'ACTIVE' ELSE 'INACTIVE' END WHERE ItemStatus = 'ACTIVE' AND IsActive = 0;
UPDATE scm.Item SET StorageType = 'COLD' WHERE IsColdChain = 1 AND StorageType = 'NORMAL';
UPDATE i SET FormCode = d.FormCode, Strength = COALESCE(i.Strength, d.Strength), RouteCode = COALESCE(i.RouteCode, d.DefaultRoute)
  FROM scm.Item i JOIN emr.Drug d ON d.DrugId = i.DrugId
 WHERE i.FormCode IS NULL AND d.FormCode IN (SELECT Code FROM core.LookupValue WHERE TypeCode = 'ITEM_FORM');

/* One generic for each different generic name already on items or in the prescription drug list. */
;WITH names AS (
    SELECT DISTINCT LTRIM(RTRIM(n)) AS Name FROM (
        SELECT GenericName AS n FROM scm.Item WHERE GenericName IS NOT NULL
        UNION SELECT Generic FROM emr.Drug WHERE Generic IS NOT NULL) x
     WHERE LTRIM(RTRIM(n)) <> '')
INSERT scm.Generic (Code, Name, HsnCode, GstPercent, ScheduleCode, CreatedBy)
SELECT CONCAT('GEN', RIGHT(CONCAT('0000', ROW_NUMBER() OVER (ORDER BY n.Name) + ISNULL((SELECT MAX(CAST(SUBSTRING(Code, 4, 10) AS int)) FROM scm.Generic), 0)), 4)),
       n.Name, '3004', 5, 'H', 'change-020'
  FROM names n WHERE NOT EXISTS (SELECT 1 FROM scm.Generic g WHERE g.Name = n.Name);

UPDATE i SET GenericId = g.GenericId FROM scm.Item i JOIN scm.Generic g ON g.Name = LTRIM(RTRIM(i.GenericName)) WHERE i.GenericId IS NULL;

/* Common antibiotics by WHO AWaRe group, so restricted-antibiotic checks can start working. Check and extend in Generics. */
UPDATE scm.Generic SET IsRestrictedAntibiotic = 1, AwareCategory = 'RESERVE' WHERE AwareCategory IS NULL AND (Name LIKE N'%colistin%' OR Name LIKE N'%linezolid%' OR Name LIKE N'%tigecycline%' OR Name LIKE N'%polymyxin%');
UPDATE scm.Generic SET IsRestrictedAntibiotic = 1, AwareCategory = 'WATCH' WHERE AwareCategory IS NULL AND (Name LIKE N'%meropenem%' OR Name LIKE N'%imipenem%' OR Name LIKE N'%vancomycin%'
    OR Name LIKE N'%piperacillin%' OR Name LIKE N'%ceftriaxone%' OR Name LIKE N'%cefixime%' OR Name LIKE N'%azithromycin%' OR Name LIKE N'%ciprofloxacin%' OR Name LIKE N'%levofloxacin%' OR Name LIKE N'%cefuroxime%');
UPDATE scm.Generic SET AwareCategory = 'ACCESS' WHERE AwareCategory IS NULL AND (Name LIKE N'%amoxicillin%' OR Name LIKE N'%doxycycline%' OR Name LIKE N'%metronidazole%'
    OR Name LIKE N'%nitrofurantoin%' OR Name LIKE N'%cefalexin%' OR Name LIKE N'%cephalexin%' OR Name LIKE N'%cotrimoxazole%' OR Name LIKE N'%gentamicin%');
UPDATE scm.Item SET Flags = 'LOOSE_SALE' WHERE Flags IS NULL AND PackSize > 1;
UPDATE i SET AwareCategory = g.AwareCategory, Flags = CASE WHEN g.IsRestrictedAntibiotic = 1 THEN CONCAT_WS(',', i.Flags, 'RESTRICTED_ABX') ELSE i.Flags END
  FROM scm.Item i JOIN scm.Generic g ON g.GenericId = i.GenericId WHERE i.AwareCategory IS NULL AND g.AwareCategory IS NOT NULL;

DECLARE @g int = (SELECT COUNT(*) FROM scm.Generic);
PRINT CONCAT('Change 020 (item master details) applied. Generics: ', @g, '.');
GO
