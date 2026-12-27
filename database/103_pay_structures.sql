/* Change 103 — salary structures.
   - hr.PayComponent (salary heads): Kind EARN / DED / EMPR (employer contribution, part of the CTC, not paid);
     CalcType FIXED / PCT (of BaseCode: a head code, GROSS or CTC) / FORMULA / BALANCE (of the gross) / MONTHLY (entered each payroll month);
     InCtc: an employer head counts in the CTC. Old PCT_BASIC / PCT_GROSS become PCT of BASIC / GROSS.
   - hr.PayStructure + hr.PayStructureLine: named structures, each with its heads and rules; Basis GROSS or CTC.
   - hr.EmpPay: StructureId, Basis and the amount entered (gross or CTC), MonthlyCtc worked out. No structure: amounts entered by hand.
   - hr.PayAdjust.ComponentId: an amount for a monthly head; hr.PaySlip.EmpPayId: the salary a slip was worked on;
     slip lines with Source ARREAR (RefId: the earlier slip the arrears are for). */

IF COL_LENGTH('hr.PayComponent', 'BaseCode') IS NULL
    ALTER TABLE hr.PayComponent ADD BaseCode varchar(10) NULL, Formula nvarchar(300) NULL, InCtc bit NOT NULL CONSTRAINT DF_HrPayComponent_Ctc DEFAULT (1);
GO
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_HrPayComponent_Kind' AND definition NOT LIKE '%EMPR%')
    ALTER TABLE hr.PayComponent DROP CONSTRAINT CK_HrPayComponent_Kind;
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_HrPayComponent_Calc' AND definition NOT LIKE '%FORMULA%')
    ALTER TABLE hr.PayComponent DROP CONSTRAINT CK_HrPayComponent_Calc;
GO
UPDATE hr.PayComponent SET CalcType = 'PCT', BaseCode = 'BASIC' WHERE CalcType = 'PCT_BASIC';
UPDATE hr.PayComponent SET CalcType = 'PCT', BaseCode = 'GROSS' WHERE CalcType = 'PCT_GROSS';
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_HrPayComponent_Kind')
    ALTER TABLE hr.PayComponent ADD CONSTRAINT CK_HrPayComponent_Kind CHECK (Kind IN ('EARN', 'DED', 'EMPR'));
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_HrPayComponent_Calc')
    ALTER TABLE hr.PayComponent ADD CONSTRAINT CK_HrPayComponent_Calc CHECK (CalcType IN ('FIXED', 'PCT', 'FORMULA', 'BALANCE', 'MONTHLY'));
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_HrPayComponent_CodeChars')
    ALTER TABLE hr.PayComponent ADD CONSTRAINT CK_HrPayComponent_CodeChars CHECK (Code NOT LIKE '%[^A-Z0-9_]%' COLLATE Latin1_General_BIN);
GO

IF OBJECT_ID('hr.PayStructure') IS NULL
BEGIN
    CREATE TABLE hr.PayStructure (
        StructureId  int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrPayStructure PRIMARY KEY,
        FacilityId   int            NOT NULL CONSTRAINT FK_HrPayStructure_Facility REFERENCES core.Facility (FacilityId),
        Code         varchar(12)    NOT NULL,
        Name         nvarchar(80)   NOT NULL,
        Basis        varchar(5)     NOT NULL CONSTRAINT DF_HrPayStructure_Basis DEFAULT ('GROSS') CONSTRAINT CK_HrPayStructure_Basis CHECK (Basis IN ('GROSS', 'CTC')),
        Description  nvarchar(300)  NULL,
        IsActive     bit            NOT NULL CONSTRAINT DF_HrPayStructure_Active DEFAULT (1),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_HrPayStructure_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        UpdatedAt    datetime2(3)   NULL,
        UpdatedBy    varchar(50)    NULL,
        CONSTRAINT UQ_HrPayStructure_Code UNIQUE (FacilityId, Code)
    );
    CREATE TABLE hr.PayStructureLine (
        StructureId  int            NOT NULL CONSTRAINT FK_HrPayStructureLine_Structure REFERENCES hr.PayStructure (StructureId),
        ComponentId  int            NOT NULL CONSTRAINT FK_HrPayStructureLine_Component REFERENCES hr.PayComponent (ComponentId),
        CalcType     varchar(8)     NOT NULL CONSTRAINT CK_HrPayStructureLine_Calc CHECK (CalcType IN ('FIXED', 'PCT', 'FORMULA', 'BALANCE')),
        Value        decimal(12,2)  NOT NULL CONSTRAINT DF_HrPayStructureLine_Value DEFAULT (0),
        BaseCode     varchar(10)    NULL,
        Formula      nvarchar(300)  NULL,
        SortOrder    int            NOT NULL CONSTRAINT DF_HrPayStructureLine_Sort DEFAULT (0),
        CONSTRAINT PK_HrPayStructureLine PRIMARY KEY (StructureId, ComponentId)
    );
END
GO

IF COL_LENGTH('hr.EmpPay', 'StructureId') IS NULL
    ALTER TABLE hr.EmpPay ADD StructureId int NULL CONSTRAINT FK_HrEmpPay_Structure REFERENCES hr.PayStructure (StructureId),
        Basis varchar(5) NULL, BasisAmount decimal(12,2) NULL, MonthlyCtc decimal(12,2) NULL;
IF COL_LENGTH('hr.PayAdjust', 'ComponentId') IS NULL
    ALTER TABLE hr.PayAdjust ADD ComponentId int NULL CONSTRAINT FK_HrPayAdjust_Component REFERENCES hr.PayComponent (ComponentId);
IF COL_LENGTH('hr.PaySlip', 'EmpPayId') IS NULL
    ALTER TABLE hr.PaySlip ADD EmpPayId int NULL;
GO
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_HrPaySlipLine_Source' AND definition NOT LIKE '%ARREAR%')
BEGIN
    ALTER TABLE hr.PaySlipLine DROP CONSTRAINT CK_HrPaySlipLine_Source;
    ALTER TABLE hr.PaySlipLine ADD CONSTRAINT CK_HrPaySlipLine_Source CHECK (Source IN ('COMP', 'PF', 'ESI', 'TDS', 'LOAN', 'REIMB', 'ADJ', 'ARREAR', 'MONTH'));
END
GO

/* ---- starting heads for every location: employer contributions and a monthly deduction */
INSERT hr.PayComponent (FacilityId, Code, Name, Kind, CalcType, DefaultValue, BaseCode, Taxable, PfWage, EsiWage, Prorate, SortOrder, InCtc, CreatedBy)
SELECT f.FacilityId, s.Code, s.Name, s.Kind, s.Calc, s.Val, s.Base, s.Tax, 0, 0, s.Pro, s.Sort, 1, 'change-103'
  FROM core.Facility f CROSS JOIN (VALUES
    ('GRAT', N'Gratuity (employer)', 'EMPR', 'PCT', 4.81, 'BASIC', 0, 0, 500),
    ('BONUS', N'Statutory bonus (employer)', 'EMPR', 'PCT', 8.33, 'BASIC', 0, 0, 510),
    ('PTAX', N'Professional tax', 'DED', 'FIXED', 0, NULL, 0, 0, 400),
    ('CANTEEN', N'Canteen and mess', 'DED', 'MONTHLY', 0, NULL, 0, 0, 410)) s (Code, Name, Kind, Calc, Val, Base, Tax, Pro, Sort)
 WHERE EXISTS (SELECT 1 FROM hr.PayComponent x WHERE x.FacilityId = f.FacilityId)
   AND NOT EXISTS (SELECT 1 FROM hr.PayComponent x WHERE x.FacilityId = f.FacilityId AND x.Code = s.Code);
GO

/* ---- the "Standard" structure from the earning heads in use */
INSERT hr.PayStructure (FacilityId, Code, Name, Basis, Description, CreatedBy)
SELECT f.FacilityId, 'STD', N'Standard', 'GROSS', N'The salary heads as set up before structures (change 103)', 'change-103'
  FROM core.Facility f
 WHERE EXISTS (SELECT 1 FROM hr.PayComponent x WHERE x.FacilityId = f.FacilityId AND x.Kind = 'EARN')
   AND NOT EXISTS (SELECT 1 FROM hr.PayStructure s WHERE s.FacilityId = f.FacilityId);
INSERT hr.PayStructureLine (StructureId, ComponentId, CalcType, Value, BaseCode, SortOrder)
SELECT s.StructureId, c.ComponentId, c.CalcType, c.DefaultValue, c.BaseCode, c.SortOrder
  FROM hr.PayStructure s JOIN hr.PayComponent c ON c.FacilityId = s.FacilityId AND c.Kind = 'EARN' AND c.IsActive = 1 AND c.CalcType IN ('FIXED', 'PCT', 'BALANCE')
 WHERE s.Code = 'STD' AND NOT EXISTS (SELECT 1 FROM hr.PayStructureLine l WHERE l.StructureId = s.StructureId);
GO
