/* =====================================================================
   Change 010: full service master.
   Run once against the HMIS database after 009. Safe to run again.

   - Lists: WARD_CLASS (rate categories), SAMPLE_TYPE, CONTAINER, REPORT_FORMAT, BILL_HEAD
   - bill.Service gains: display name, search words, doctor requirement, package flag,
     who it applies to (gender, age), investigation details (sample, container, out-source,
     result entry and approval, confidentiality, patient preparation, consent),
     turnaround targets (routine and urgent, in minutes), billing options
     (charge unit, zero rate, admin charge, auto posting, billing head, doctor and referral share,
     online display)
   - bill.ServiceRate        price and doctor share per ward class (blank = the hospital price)
   - bill.ServiceConsumable  items used up by one unit of the service
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

MERGE core.LookupType AS t
USING (VALUES
    ('WARD_CLASS',    N'Ward classes (rate categories)'),
    ('SAMPLE_TYPE',   N'Sample types'),
    ('CONTAINER',     N'Sample containers'),
    ('REPORT_FORMAT', N'Report formats'),
    ('BILL_HEAD',     N'Billing group heads')
) AS s (TypeCode, Name)
ON t.TypeCode = s.TypeCode
WHEN NOT MATCHED THEN INSERT (TypeCode, Name, IsSystem) VALUES (s.TypeCode, s.Name, 1);

MERGE core.LookupValue AS t
USING (VALUES
    ('WARD_CLASS', 'GENERAL',  N'General ward', 10),
    ('WARD_CLASS', 'SEMI_PVT', N'Semi-private', 20),
    ('WARD_CLASS', 'PRIVATE',  N'Private room', 30),
    ('WARD_CLASS', 'DELUXE',   N'Deluxe room', 40),
    ('WARD_CLASS', 'SUITE',    N'Suite', 50),
    ('WARD_CLASS', 'HDU',      N'High dependency unit', 60),
    ('WARD_CLASS', 'ICU',      N'ICU', 70),
    ('WARD_CLASS', 'NICU',     N'NICU', 80),
    ('WARD_CLASS', 'PICU',     N'PICU', 90),
    ('WARD_CLASS', 'DAYCARE',  N'Day care', 100),
    ('WARD_CLASS', 'ER',       N'Emergency', 110),
    ('SAMPLE_TYPE', 'BLOOD',   N'Whole blood', 10),
    ('SAMPLE_TYPE', 'SERUM',   N'Serum', 20),
    ('SAMPLE_TYPE', 'PLASMA',  N'Plasma', 30),
    ('SAMPLE_TYPE', 'URINE',   N'Urine', 40),
    ('SAMPLE_TYPE', 'URINE24', N'24-hour urine', 50),
    ('SAMPLE_TYPE', 'STOOL',   N'Stool', 60),
    ('SAMPLE_TYPE', 'CSF',     N'CSF', 70),
    ('SAMPLE_TYPE', 'FLUID',   N'Body fluid', 80),
    ('SAMPLE_TYPE', 'SWAB',    N'Swab', 90),
    ('SAMPLE_TYPE', 'SPUTUM',  N'Sputum', 100),
    ('SAMPLE_TYPE', 'TISSUE',  N'Tissue / biopsy', 110),
    ('CONTAINER', 'PLAIN',     N'Plain (red top)', 10),
    ('CONTAINER', 'SST',       N'Gel / SST (yellow top)', 20),
    ('CONTAINER', 'EDTA',      N'EDTA (lavender top)', 30),
    ('CONTAINER', 'CITRATE',   N'Citrate (light blue top)', 40),
    ('CONTAINER', 'FLUORIDE',  N'Fluoride (grey top)', 50),
    ('CONTAINER', 'HEPARIN',   N'Heparin (green top)', 60),
    ('CONTAINER', 'STERILE',   N'Sterile container', 70),
    ('CONTAINER', 'SLIDE',     N'Slide', 80),
    ('REPORT_FORMAT', 'NUMERIC',   N'Values with reference ranges', 10),
    ('REPORT_FORMAT', 'TEXT',      N'Written report (template)', 20),
    ('REPORT_FORMAT', 'CULTURE',   N'Culture and sensitivity', 30),
    ('REPORT_FORMAT', 'IMAGING',   N'Imaging report', 40),
    ('REPORT_FORMAT', 'NONE',      N'No report', 50),
    ('BILL_HEAD', 'CONSULT',  N'Consultation charges', 10),
    ('BILL_HEAD', 'INVEST',   N'Investigation charges', 20),
    ('BILL_HEAD', 'PROC',     N'Procedure charges', 30),
    ('BILL_HEAD', 'ROOM',     N'Room and nursing charges', 40),
    ('BILL_HEAD', 'OT',       N'Operation theatre charges', 50),
    ('BILL_HEAD', 'MISC',     N'Other charges', 60)
) AS s (TypeCode, Code, Name, SortOrder)
ON t.TypeCode = s.TypeCode AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, CreatedBy) VALUES (s.TypeCode, s.Code, s.Name, s.SortOrder, 'change-010');
GO

-- New columns on bill.Service (added one by one so the script can run again).
DECLARE @cols TABLE (Name sysname, Def nvarchar(400));
INSERT @cols VALUES
    ('DisplayName',        'nvarchar(150) NULL'),
    ('SearchWords',        'nvarchar(300) NULL'),
    ('DoctorRequirement',  'varchar(10) NOT NULL CONSTRAINT DF_Service_DocReq DEFAULT (''NONE'')'),
    ('IsPackage',          'bit NOT NULL CONSTRAINT DF_Service_Package DEFAULT (0)'),
    ('IsSurgery',          'bit NOT NULL CONSTRAINT DF_Service_Surgery DEFAULT (0)'),
    ('GenderApplicable',   'char(1) NOT NULL CONSTRAINT DF_Service_Gender DEFAULT (''A'')'),
    ('AgeMinYears',        'tinyint NULL'),
    ('AgeMaxYears',        'tinyint NULL'),
    ('ReportFormatCode',   'varchar(20) NULL'),
    ('SampleTypeCode',     'varchar(20) NULL'),
    ('ContainerCode',      'varchar(20) NULL'),
    ('SampleVolume',       'nvarchar(30) NULL'),
    ('PerformedAt',        'varchar(10) NOT NULL CONSTRAINT DF_Service_PerformedAt DEFAULT (''IN'')'),
    ('OutsourceLab',       'nvarchar(150) NULL'),
    ('DoubleEntry',        'bit NOT NULL CONSTRAINT DF_Service_DoubleEntry DEFAULT (0)'),
    ('ApprovalsRequired',  'tinyint NOT NULL CONSTRAINT DF_Service_Approvals DEFAULT (1)'),
    ('IsConfidential',     'bit NOT NULL CONSTRAINT DF_Service_Confidential DEFAULT (0)'),
    ('ResultValidDays',    'int NULL'),
    ('NeedsConsent',       'bit NOT NULL CONSTRAINT DF_Service_Consent DEFAULT (0)'),
    ('PatientPreparation', 'nvarchar(1000) NULL'),
    ('TatCollectMin',      'int NULL'), ('TatReceiveMin', 'int NULL'), ('TatReportMin', 'int NULL'), ('TatApproveMin', 'int NULL'),
    ('StatCollectMin',     'int NULL'), ('StatReceiveMin', 'int NULL'), ('StatReportMin', 'int NULL'), ('StatApproveMin', 'int NULL'),
    ('ChargeUnit',         'varchar(10) NOT NULL CONSTRAINT DF_Service_ChargeUnit DEFAULT (''EACH'')'),
    ('DurationMinutes',    'int NULL'),
    ('AllowZeroRate',      'bit NOT NULL CONSTRAINT DF_Service_ZeroRate DEFAULT (0)'),
    ('IsAdminCharge',      'bit NOT NULL CONSTRAINT DF_Service_AdminCharge DEFAULT (0)'),
    ('AutoPost',           'bit NOT NULL CONSTRAINT DF_Service_AutoPost DEFAULT (0)'),
    ('BillHeadCode',       'varchar(20) NULL'),
    ('DoctorShareType',    'varchar(10) NOT NULL CONSTRAINT DF_Service_ShareType DEFAULT (''NONE'')'),
    ('DoctorShareValue',   'decimal(12,2) NULL'),
    ('ReferralSharePercent', 'decimal(5,2) NULL'),
    ('ShowOnline',         'bit NOT NULL CONSTRAINT DF_Service_Online DEFAULT (1)'),
    ('Instructions',       'nvarchar(1000) NULL');

DECLARE @n sysname, @d nvarchar(400), @sql nvarchar(800);
DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT Name, Def FROM @cols;
OPEN c;
FETCH NEXT FROM c INTO @n, @d;
WHILE @@FETCH_STATUS = 0
BEGIN
    IF COL_LENGTH('bill.Service', @n) IS NULL
    BEGIN
        SET @sql = N'ALTER TABLE bill.Service ADD ' + QUOTENAME(@n) + N' ' + @d;
        EXEC (@sql);
    END
    FETCH NEXT FROM c INTO @n, @d;
END
CLOSE c; DEALLOCATE c;
GO

IF OBJECT_ID('bill.CK_Service_Options') IS NULL
    ALTER TABLE bill.Service ADD CONSTRAINT CK_Service_Options CHECK (
        DoctorRequirement IN ('NONE', 'OPTIONAL', 'REQUIRED')
        AND GenderApplicable IN ('A', 'M', 'F')
        AND PerformedAt IN ('IN', 'OUT')
        AND ApprovalsRequired BETWEEN 0 AND 3
        AND ChargeUnit IN ('EACH', 'HOUR', 'DAY')
        AND DoctorShareType IN ('NONE', 'PERCENT', 'AMOUNT')
        AND (AgeMinYears IS NULL OR AgeMaxYears IS NULL OR AgeMinYears <= AgeMaxYears)
        AND (ReferralSharePercent IS NULL OR ReferralSharePercent BETWEEN 0 AND 100));
GO

IF OBJECT_ID('bill.ServiceRate') IS NULL
BEGIN
    CREATE TABLE bill.ServiceRate (
        ServiceId         int           NOT NULL CONSTRAINT FK_ServiceRate_Service REFERENCES bill.Service (ServiceId) ON DELETE CASCADE,
        WardClassCode     varchar(20)   NOT NULL,
        Price             decimal(12,2) NULL,        -- NULL = the hospital price
        DoctorShareValue  decimal(12,2) NULL,        -- per the service's share type; NULL = the service's own share
        CONSTRAINT PK_ServiceRate PRIMARY KEY (ServiceId, WardClassCode),
        CONSTRAINT CK_ServiceRate CHECK ((Price IS NULL OR Price >= 0) AND (DoctorShareValue IS NULL OR DoctorShareValue >= 0))
    );
END
GO

IF OBJECT_ID('bill.ServiceConsumable') IS NULL
BEGIN
    CREATE TABLE bill.ServiceConsumable (
        ServiceId   int            NOT NULL CONSTRAINT FK_ServiceConsumable_Service REFERENCES bill.Service (ServiceId) ON DELETE CASCADE,
        [LineNo]    smallint       NOT NULL,
        ItemName    nvarchar(150)  NOT NULL,    -- linked to the item master when stores (phase 5) is built
        Qty         decimal(10,2)  NOT NULL CONSTRAINT CK_ServiceConsumable_Qty CHECK (Qty > 0),
        IsBillable  bit            NOT NULL CONSTRAINT DF_ServiceConsumable_Bill DEFAULT (0),
        CONSTRAINT PK_ServiceConsumable PRIMARY KEY (ServiceId, [LineNo])
    );
END
GO

PRINT 'Change 010 (full service master) applied.';
