/* Change 101: HRMS part 3 — payroll.
   - hr.PaySetting: PF and ESI rates and ceilings, how days are counted in a month.
   - hr.PayComponent: salary heads (earnings and deductions): fixed, % of basic, % of gross or the balance of the gross;
     whether each is taxable, counts for PF and ESI wages, and is cut for unpaid days.
   - hr.EmpPayProfile: an employee's PF / ESI / tax numbers, bank account and pay mode, PF on or off, a fixed monthly TDS.
   - hr.EmpPay (+ Line): the employee's monthly salary from a date (gross and each head's amount); the latest applies.
   - hr.PayRun: one month's payroll (DRAFT → LOCKED → PAID); hr.PaySlip (+ Line): each employee's slip, with the
     employee's details as they were; hr.PayAdjust: an extra earning or deduction for one month (arrears, recovery).
   - hr.Loan: loans and salary advances recovered in instalments by the payroll.
   - hr.Reimbursement (RB/26-27/0001): claims (medical, travel …), approved by the reporting officer, paid in the payroll.
   Permissions: hr.payroll.manage (HR payroll), hr.payroll.view (see salaries and payroll, no changes).
   Every employee whose login is linked sees their own payslips and makes reimbursement claims. */

IF OBJECT_ID('hr.PaySetting') IS NULL
    CREATE TABLE hr.PaySetting (
        FacilityId    int           NOT NULL CONSTRAINT PK_HrPaySetting PRIMARY KEY CONSTRAINT FK_HrPaySetting_Facility REFERENCES core.Facility (FacilityId),
        PfRate        decimal(5,2)  NOT NULL CONSTRAINT DF_HrPaySetting_Pf DEFAULT (12),
        EpsRate       decimal(5,2)  NOT NULL CONSTRAINT DF_HrPaySetting_Eps DEFAULT (8.33),
        PfCeiling     decimal(10,2) NOT NULL CONSTRAINT DF_HrPaySetting_PfCeil DEFAULT (15000),
        PfOnCeiling   bit           NOT NULL CONSTRAINT DF_HrPaySetting_PfOnCeil DEFAULT (1),     -- PF on wages up to the ceiling only
        EsiEeRate     decimal(5,2)  NOT NULL CONSTRAINT DF_HrPaySetting_EsiEe DEFAULT (0.75),
        EsiErRate     decimal(5,2)  NOT NULL CONSTRAINT DF_HrPaySetting_EsiEr DEFAULT (3.25),
        EsiLimit      decimal(10,2) NOT NULL CONSTRAINT DF_HrPaySetting_EsiLimit DEFAULT (21000),
        DaysBasis     varchar(6)    NOT NULL CONSTRAINT DF_HrPaySetting_Days DEFAULT ('ACTUAL') CONSTRAINT CK_HrPaySetting_Days CHECK (DaysBasis IN ('ACTUAL', 'FIXED30')),
        UpdatedAt     datetime2(3)  NULL,
        UpdatedBy     varchar(50)   NULL
    );
GO

IF OBJECT_ID('hr.PayComponent') IS NULL
    CREATE TABLE hr.PayComponent (
        ComponentId   int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrPayComponent PRIMARY KEY,
        FacilityId    int            NOT NULL CONSTRAINT FK_HrPayComponent_Facility REFERENCES core.Facility (FacilityId),
        Code          varchar(10)    NOT NULL,
        Name          nvarchar(60)   NOT NULL,
        Kind          varchar(4)     NOT NULL CONSTRAINT CK_HrPayComponent_Kind CHECK (Kind IN ('EARN', 'DED')),
        CalcType      varchar(10)    NOT NULL CONSTRAINT CK_HrPayComponent_Calc CHECK (CalcType IN ('FIXED', 'PCT_BASIC', 'PCT_GROSS', 'BALANCE')),
        DefaultValue  decimal(12,2)  NOT NULL CONSTRAINT DF_HrPayComponent_Value DEFAULT (0),   -- amount, or the % for PCT_*
        Taxable       bit            NOT NULL CONSTRAINT DF_HrPayComponent_Tax DEFAULT (1),
        PfWage        bit            NOT NULL CONSTRAINT DF_HrPayComponent_Pf DEFAULT (0),
        EsiWage       bit            NOT NULL CONSTRAINT DF_HrPayComponent_Esi DEFAULT (1),
        Prorate       bit            NOT NULL CONSTRAINT DF_HrPayComponent_Prorate DEFAULT (1),
        SortOrder     int            NOT NULL CONSTRAINT DF_HrPayComponent_Sort DEFAULT (0),
        IsActive      bit            NOT NULL CONSTRAINT DF_HrPayComponent_Active DEFAULT (1),
        CreatedBy     varchar(50)    NOT NULL,
        CONSTRAINT UQ_HrPayComponent_Code UNIQUE (FacilityId, Code)
    );
GO

IF OBJECT_ID('hr.EmpPayProfile') IS NULL
    CREATE TABLE hr.EmpPayProfile (
        EmployeeId    int            NOT NULL CONSTRAINT PK_HrEmpPayProfile PRIMARY KEY CONSTRAINT FK_HrEmpPayProfile_Employee REFERENCES hr.Employee (EmployeeId),
        PfApplicable  bit            NOT NULL CONSTRAINT DF_HrEmpPayProfile_Pf DEFAULT (1),
        Uan           varchar(12)    NULL,
        PfNo          varchar(30)    NULL,
        EsiNo         varchar(17)    NULL,
        Pan           varchar(10)    NULL,
        PayMode       varchar(6)     NOT NULL CONSTRAINT DF_HrEmpPayProfile_Mode DEFAULT ('BANK') CONSTRAINT CK_HrEmpPayProfile_Mode CHECK (PayMode IN ('BANK', 'CHEQUE', 'CASH')),
        BankName      nvarchar(60)   NULL,
        Ifsc          varchar(11)    NULL,
        AccountNo     varchar(20)    NULL,
        TdsMonthly    decimal(10,2)  NULL,      -- NULL: worked out from the salary (new regime, an estimate)
        UpdatedAt     datetime2(3)   NOT NULL CONSTRAINT DF_HrEmpPayProfile_At DEFAULT (sysutcdatetime()),
        UpdatedBy     varchar(50)    NOT NULL
    );
GO

IF OBJECT_ID('hr.EmpPay') IS NULL
BEGIN
    CREATE TABLE hr.EmpPay (
        EmpPayId       int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrEmpPay PRIMARY KEY,
        EmployeeId     int            NOT NULL CONSTRAINT FK_HrEmpPay_Employee REFERENCES hr.Employee (EmployeeId),
        EffectiveFrom  date           NOT NULL,
        MonthlyGross   decimal(12,2)  NOT NULL,
        Note           nvarchar(200)  NULL,
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_HrEmpPay_At DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL,
        CONSTRAINT UQ_HrEmpPay UNIQUE (EmployeeId, EffectiveFrom)
    );
    CREATE TABLE hr.EmpPayLine (
        EmpPayId     int            NOT NULL CONSTRAINT FK_HrEmpPayLine_Pay REFERENCES hr.EmpPay (EmpPayId),
        ComponentId  int            NOT NULL CONSTRAINT FK_HrEmpPayLine_Component REFERENCES hr.PayComponent (ComponentId),
        Amount       decimal(12,2)  NOT NULL CONSTRAINT CK_HrEmpPayLine_Amount CHECK (Amount >= 0),
        CONSTRAINT PK_HrEmpPayLine PRIMARY KEY (EmpPayId, ComponentId)
    );
END
GO

IF OBJECT_ID('hr.PayRun') IS NULL
BEGIN
    CREATE TABLE hr.PayRun (
        RunId          int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrPayRun PRIMARY KEY,
        FacilityId     int            NOT NULL CONSTRAINT FK_HrPayRun_Facility REFERENCES core.Facility (FacilityId),
        PayMonth       date           NOT NULL,         -- the first of the month
        Status         varchar(6)     NOT NULL CONSTRAINT DF_HrPayRun_Status DEFAULT ('DRAFT') CONSTRAINT CK_HrPayRun_Status CHECK (Status IN ('DRAFT', 'LOCKED', 'PAID')),
        DaysInMonth    tinyint        NOT NULL,
        UseAttendance  bit            NOT NULL,
        WorkedAt       datetime2(3)   NOT NULL CONSTRAINT DF_HrPayRun_Worked DEFAULT (sysutcdatetime()),
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_HrPayRun_At DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL,
        LockedAt       datetime2(3)   NULL,
        LockedBy       varchar(50)    NULL,
        PaidOn         date           NULL,
        PaidRef        nvarchar(60)   NULL,
        PaidBy         varchar(50)    NULL,
        Note           nvarchar(300)  NULL,
        CONSTRAINT UQ_HrPayRun UNIQUE (FacilityId, PayMonth)
    );
    CREATE TABLE hr.PaySlip (
        SlipId        int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrPaySlip PRIMARY KEY,
        RunId         int            NOT NULL CONSTRAINT FK_HrPaySlip_Run REFERENCES hr.PayRun (RunId),
        EmployeeId    int            NOT NULL CONSTRAINT FK_HrPaySlip_Employee REFERENCES hr.Employee (EmployeeId),
        EmpCode       varchar(20)    NOT NULL,
        Name          nvarchar(200)  NOT NULL,
        Designation   nvarchar(100)  NULL,
        Department    nvarchar(120)  NULL,
        JoinedOn      date           NULL,
        Uan           varchar(12)    NULL,
        EsiNo         varchar(17)    NULL,
        Pan           varchar(10)    NULL,
        PayMode       varchar(6)     NOT NULL,
        BankName      nvarchar(60)   NULL,
        Ifsc          varchar(11)    NULL,
        AccountNo     varchar(20)    NULL,
        MonthlyGross  decimal(12,2)  NOT NULL,
        DaysInMonth   tinyint        NOT NULL,
        PaidDays      decimal(5,1)   NOT NULL,
        LopDays       decimal(5,1)   NOT NULL,
        Earnings      decimal(12,2)  NOT NULL,
        Deductions    decimal(12,2)  NOT NULL,
        NetPay        decimal(12,2)  NOT NULL,
        PfWage        decimal(12,2)  NOT NULL,
        EsiWage       decimal(12,2)  NOT NULL,
        EmployerPf    decimal(12,2)  NOT NULL,
        EmployerEsi   decimal(12,2)  NOT NULL,
        Remarks       nvarchar(300)  NULL,
        CONSTRAINT UQ_HrPaySlip UNIQUE (RunId, EmployeeId)
    );
    CREATE INDEX IX_HrPaySlip_Employee ON hr.PaySlip (EmployeeId);
    CREATE TABLE hr.PaySlipLine (
        SlipId     int            NOT NULL CONSTRAINT FK_HrPaySlipLine_Slip REFERENCES hr.PaySlip (SlipId),
        LineNum    smallint       NOT NULL,
        Kind       varchar(4)     NOT NULL CONSTRAINT CK_HrPaySlipLine_Kind CHECK (Kind IN ('EARN', 'DED', 'ER')),   -- ER: the employer's share, not deducted
        Source     varchar(6)     NOT NULL CONSTRAINT CK_HrPaySlipLine_Source CHECK (Source IN ('COMP', 'PF', 'ESI', 'TDS', 'LOAN', 'REIMB', 'ADJ')),
        Code       varchar(10)    NOT NULL,
        Name       nvarchar(80)   NOT NULL,
        Rate       decimal(12,2)  NOT NULL,      -- the monthly amount before cutting for unpaid days
        Amount     decimal(12,2)  NOT NULL,
        RefId      int            NULL,          -- the loan or the claim
        CONSTRAINT PK_HrPaySlipLine PRIMARY KEY (SlipId, LineNum)
    );
    CREATE TABLE hr.PayAdjust (
        AdjustId    int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrPayAdjust PRIMARY KEY,
        RunId       int            NOT NULL CONSTRAINT FK_HrPayAdjust_Run REFERENCES hr.PayRun (RunId),
        EmployeeId  int            NOT NULL CONSTRAINT FK_HrPayAdjust_Employee REFERENCES hr.Employee (EmployeeId),
        Kind        varchar(4)     NOT NULL CONSTRAINT CK_HrPayAdjust_Kind CHECK (Kind IN ('EARN', 'DED')),
        Name        nvarchar(80)   NOT NULL,
        Amount      decimal(12,2)  NOT NULL CONSTRAINT CK_HrPayAdjust_Amount CHECK (Amount > 0),
        Taxable     bit            NOT NULL CONSTRAINT DF_HrPayAdjust_Tax DEFAULT (1),
        CreatedAt   datetime2(3)   NOT NULL CONSTRAINT DF_HrPayAdjust_At DEFAULT (sysutcdatetime()),
        CreatedBy   varchar(50)    NOT NULL
    );
END
GO

IF OBJECT_ID('hr.Loan') IS NULL
    CREATE TABLE hr.Loan (
        LoanId       int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrLoan PRIMARY KEY,
        LoanNo       varchar(30)    NOT NULL CONSTRAINT UQ_HrLoan_No UNIQUE,
        FacilityId   int            NOT NULL CONSTRAINT FK_HrLoan_Facility REFERENCES core.Facility (FacilityId),
        EmployeeId   int            NOT NULL CONSTRAINT FK_HrLoan_Employee REFERENCES hr.Employee (EmployeeId),
        Kind         varchar(8)     NOT NULL CONSTRAINT CK_HrLoan_Kind CHECK (Kind IN ('LOAN', 'ADVANCE')),
        Amount       decimal(12,2)  NOT NULL CONSTRAINT CK_HrLoan_Amount CHECK (Amount > 0),
        Emi          decimal(12,2)  NOT NULL CONSTRAINT CK_HrLoan_Emi CHECK (Emi > 0),
        StartMonth   date           NOT NULL,
        GivenOn      date           NOT NULL,
        Reason       nvarchar(300)  NOT NULL,
        Status       varchar(10)    NOT NULL CONSTRAINT DF_HrLoan_Status DEFAULT ('ACTIVE') CONSTRAINT CK_HrLoan_Status CHECK (Status IN ('ACTIVE', 'CLOSED', 'CANCELLED')),
        ClosedRunId  int            NULL,
        CloseNote    nvarchar(300)  NULL,
        ClosedAt     datetime2(3)   NULL,
        ClosedBy     varchar(50)    NULL,
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_HrLoan_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL
    );
GO

IF OBJECT_ID('hr.Reimbursement') IS NULL
    CREATE TABLE hr.Reimbursement (
        ClaimId             int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrReimbursement PRIMARY KEY,
        ClaimNo             varchar(30)    NOT NULL CONSTRAINT UQ_HrReimbursement_No UNIQUE,
        FacilityId          int            NOT NULL CONSTRAINT FK_HrReimbursement_Facility REFERENCES core.Facility (FacilityId),
        EmployeeId          int            NOT NULL CONSTRAINT FK_HrReimbursement_Employee REFERENCES hr.Employee (EmployeeId),
        Kind                varchar(10)    NOT NULL CONSTRAINT CK_HrReimbursement_Kind CHECK (Kind IN ('MEDICAL', 'TRAVEL', 'CONVEYANCE', 'PHONE', 'TRAINING', 'UNIFORM', 'OTHER')),
        BillDate            date           NOT NULL,
        BillNo              nvarchar(40)   NULL,
        Amount              decimal(12,2)  NOT NULL CONSTRAINT CK_HrReimbursement_Amount CHECK (Amount > 0),
        Description         nvarchar(300)  NOT NULL,
        Status              varchar(9)     NOT NULL CONSTRAINT DF_HrReimbursement_Status DEFAULT ('PENDING')
                            CONSTRAINT CK_HrReimbursement_Status CHECK (Status IN ('PENDING', 'APPROVED', 'REJECTED', 'PAID', 'CANCELLED')),
        ApproverEmployeeId  int            NULL CONSTRAINT FK_HrReimbursement_Approver REFERENCES hr.Employee (EmployeeId),
        ApprovedAmount      decimal(12,2)  NULL,
        DecidedAt           datetime2(3)   NULL,
        DecidedBy           varchar(50)    NULL,
        DecisionNote        nvarchar(300)  NULL,
        PaidRunId           int            NULL CONSTRAINT FK_HrReimbursement_Run REFERENCES hr.PayRun (RunId),
        CreatedAt           datetime2(3)   NOT NULL CONSTRAINT DF_HrReimbursement_At DEFAULT (sysutcdatetime()),
        CreatedBy           varchar(50)    NOT NULL
    );
GO

/* ---- starting set-up for every location */
INSERT hr.PaySetting (FacilityId) SELECT f.FacilityId FROM core.Facility f WHERE NOT EXISTS (SELECT 1 FROM hr.PaySetting x WHERE x.FacilityId = f.FacilityId);
INSERT hr.PayComponent (FacilityId, Code, Name, Kind, CalcType, DefaultValue, Taxable, PfWage, EsiWage, Prorate, SortOrder, CreatedBy)
SELECT f.FacilityId, s.Code, s.Name, s.Kind, s.Calc, s.Val, s.Tax, s.Pf, s.Esi, s.Pro, s.Sort, 'change-101'
  FROM core.Facility f CROSS JOIN (VALUES
    ('BASIC', N'Basic pay',              'EARN', 'PCT_GROSS', 50,  1, 1, 1, 1, 10),
    ('HRA',   N'House rent allowance',   'EARN', 'PCT_BASIC', 40,  1, 0, 1, 1, 20),
    ('CONV',  N'Conveyance allowance',   'EARN', 'FIXED',     1600, 1, 0, 1, 1, 30),
    ('MED',   N'Medical allowance',      'EARN', 'FIXED',     1250, 1, 0, 1, 1, 40),
    ('SPL',   N'Special allowance',      'EARN', 'BALANCE',   0,   1, 0, 1, 1, 50)) s (Code, Name, Kind, Calc, Val, Tax, Pf, Esi, Pro, Sort)
 WHERE NOT EXISTS (SELECT 1 FROM hr.PayComponent x WHERE x.FacilityId = f.FacilityId);
GO

MERGE sec.Permission AS t
USING (VALUES
    ('hr.payroll.manage', 'HR', N'Payroll: salary structures, monthly payroll, payslips, PF / ESI / TDS, loans and reimbursements', 300),
    ('hr.payroll.view',   'HR', N'See salaries, payroll and payslips of everyone (no changes)',                                    310)
) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);
GO
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode FROM sec.Role r JOIN sec.Permission p ON r.Code = 'ADMIN' AND p.PermissionCode IN ('hr.payroll.manage', 'hr.payroll.view')
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO

PRINT 'Change 101 done: salary structures, payroll, payslips, PF / ESI / TDS, loans and reimbursements.';
