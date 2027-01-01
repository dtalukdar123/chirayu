/* =====================================================================
   Change 119: employee personal details, address and emergency contact (Masters and Access › Employees).
   Bank, PAN, UAN, PF and ESI stay in the payroll profile (HRMS › Salary). Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
GO
IF COL_LENGTH('hr.Employee', 'FatherName') IS NULL
    ALTER TABLE hr.Employee ADD
        FatherName        nvarchar(100) NULL,
        SpouseName        nvarchar(100) NULL,
        MaritalCode       varchar(20)   NULL,
        BloodCode         varchar(20)   NULL,
        Qualification     nvarchar(150) NULL,
        PersonalEmail     varchar(120)  NULL,
        AltMobile         varchar(15)   NULL,
        AddrLine          nvarchar(200) NULL,
        AddrCity          nvarchar(60)  NULL,
        AddrStateCode     varchar(20)   NULL,
        AddrPin           varchar(6)    NULL,
        PermSame          bit           NOT NULL CONSTRAINT DF_Employee_PermSame DEFAULT (1),
        PermLine          nvarchar(200) NULL,
        PermCity          nvarchar(60)  NULL,
        PermStateCode     varchar(20)   NULL,
        PermPin           varchar(6)    NULL,
        EmergName         nvarchar(100) NULL,
        EmergRelationCode varchar(20)   NULL,
        EmergPhone        varchar(15)   NULL;
GO
PRINT 'Change 119 done: employee personal details and address.';
GO
