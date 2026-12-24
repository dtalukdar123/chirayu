/* =====================================================================
   Change 094: registration details, company letters and register-and-bill.
     pat.Patient: report delivery, disability (Divyang), newborn's mother, medico-legal case at registration.
     pat.PatientReferral: up to four referrals (who referred the patient, from where).
     pat.PatientLetter: the company's referral letter (LOA) for a patient: number, dates, sum insured,
       credit on the letter, company share, what it covers, the employee's details.
     core.Payer.LetterRequired: credit only with a valid letter.
     bill.Bill.LetterId: the letter a credit bill used (credit left on a letter).
     bill.Payment: card type, bank and terminal for card payments.
     pat.RegistrationRule: registration fee service, renewal fee service and how long a registration is valid.
     Lookups REF_TYPE, DISABILITY, REPORT_TO; identity document UDID.
   Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF COL_LENGTH('pat.Patient', 'ReportTo') IS NULL
    ALTER TABLE pat.Patient ADD ReportTo varchar(10) NULL;              -- PATIENT, DOCTOR, COMPANY, COLLECT
IF COL_LENGTH('pat.Patient', 'DisabilityCode') IS NULL
    ALTER TABLE pat.Patient ADD DisabilityCode varchar(20) NULL, DisabilityPercent tinyint NULL;
IF COL_LENGTH('pat.Patient', 'MotherPatientId') IS NULL
    ALTER TABLE pat.Patient ADD MotherPatientId bigint NULL CONSTRAINT FK_Patient_Mother REFERENCES pat.Patient (PatientId);
IF COL_LENGTH('pat.Patient', 'IsMlc') IS NULL
    ALTER TABLE pat.Patient ADD IsMlc bit NOT NULL CONSTRAINT DF_Patient_Mlc DEFAULT (0), MlcNumber nvarchar(30) NULL,
        MlcPoliceStation nvarchar(100) NULL, MlcNote nvarchar(200) NULL;
GO
IF OBJECT_ID('pat.PatientReferral') IS NULL
CREATE TABLE pat.PatientReferral (
    PatientReferralId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PatientReferral PRIMARY KEY,
    PatientId    bigint        NOT NULL CONSTRAINT FK_PatientReferral_Patient REFERENCES pat.Patient (PatientId) ON DELETE CASCADE,
    SortOrder    tinyint       NOT NULL,
    TypeCode     varchar(20)   NOT NULL,          -- REF_TYPE list
    DoctorId     int           NULL,              -- a doctor of this hospital
    Name         nvarchar(120) NULL,
    Place        nvarchar(150) NULL,              -- hospital, clinic or address
    Phone        varchar(15)   NULL,
    Note         nvarchar(200) NULL
);
GO
IF OBJECT_ID('pat.PatientLetter') IS NULL
CREATE TABLE pat.PatientLetter (
    LetterId         bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PatientLetter PRIMARY KEY,
    PatientId        bigint        NOT NULL CONSTRAINT FK_PatientLetter_Patient REFERENCES pat.Patient (PatientId),
    PayerId          int           NOT NULL CONSTRAINT FK_PatientLetter_Payer REFERENCES core.Payer (PayerId),
    LetterNo         nvarchar(40)  NOT NULL,
    IssueDate        date          NOT NULL,
    ValidTill        date          NOT NULL,
    SumInsured       decimal(14,2) NULL,
    CreditLimit      decimal(14,2) NULL,          -- credit on this letter; empty = no limit
    OrgPercent       decimal(5,2)  NULL,          -- company's share; empty = the company's usual terms
    CoversConsult    bit           NOT NULL CONSTRAINT DF_PatientLetter_Consult DEFAULT (1),
    CoversServices   bit           NOT NULL CONSTRAINT DF_PatientLetter_Services DEFAULT (1),   -- investigations and other OP services
    CoversPharmacy   bit           NOT NULL CONSTRAINT DF_PatientLetter_Pharmacy DEFAULT (0),
    CoversIp         bit           NOT NULL CONSTRAINT DF_PatientLetter_Ip DEFAULT (0),
    EmployeeName     nvarchar(120) NULL,
    EmployeeCode     nvarchar(30)  NULL,
    RelationCode     varchar(20)   NULL,          -- patient's relation to the employee (SELF for the employee)
    Grade            nvarchar(40)  NULL,
    Designation      nvarchar(80)  NULL,
    PolicyHolder     nvarchar(120) NULL,
    Remarks          nvarchar(300) NULL,
    Status           varchar(10)   NOT NULL CONSTRAINT DF_PatientLetter_Status DEFAULT ('ACTIVE')
                     CONSTRAINT CK_PatientLetter_Status CHECK (Status IN ('ACTIVE', 'CANCELLED')),
    CancelReason     nvarchar(200) NULL,
    CreatedAt        datetime2(0)  NOT NULL CONSTRAINT DF_PatientLetter_At DEFAULT (SYSUTCDATETIME()),
    CreatedBy        nvarchar(100) NOT NULL,
    UpdatedAt        datetime2(0)  NULL,
    UpdatedBy        nvarchar(100) NULL
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PatientLetter_Patient')
    CREATE INDEX IX_PatientLetter_Patient ON pat.PatientLetter (PatientId, PayerId, Status);
IF COL_LENGTH('core.Payer', 'LetterRequired') IS NULL
    ALTER TABLE core.Payer ADD LetterRequired bit NOT NULL CONSTRAINT DF_Payer_Letter DEFAULT (0);
IF COL_LENGTH('bill.Bill', 'LetterId') IS NULL
    ALTER TABLE bill.Bill ADD LetterId bigint NULL CONSTRAINT FK_Bill_Letter REFERENCES pat.PatientLetter (LetterId);
IF COL_LENGTH('bill.Payment', 'CardType') IS NULL
    ALTER TABLE bill.Payment ADD CardType varchar(10) NULL, BankName nvarchar(60) NULL, TerminalId varchar(20) NULL;
GO
IF OBJECT_ID('pat.RegistrationRule') IS NULL
CREATE TABLE pat.RegistrationRule (
    FacilityId        int          NOT NULL CONSTRAINT PK_RegistrationRule PRIMARY KEY CONSTRAINT FK_RegistrationRule_Facility REFERENCES core.Facility (FacilityId),
    FeeServiceId      int          NULL,         -- charged once at registration
    RenewalServiceId  int          NULL,         -- charged when the registration has run out (empty = the registration fee again)
    ValidityMonths    int          NULL,         -- empty or 0 = never runs out
    EffectiveFrom     date         NOT NULL,     -- patients registered before this are not asked for the fee
    UpdatedAt         datetime2(0) NOT NULL CONSTRAINT DF_RegistrationRule_At DEFAULT (SYSUTCDATETIME()),
    UpdatedBy         nvarchar(100) NOT NULL
);
GO
IF NOT EXISTS (SELECT 1 FROM core.LookupType WHERE TypeCode = 'REF_TYPE')
    INSERT core.LookupType (TypeCode, Name, IsSystem) VALUES ('REF_TYPE', N'Referral types', 1);
IF NOT EXISTS (SELECT 1 FROM core.LookupType WHERE TypeCode = 'DISABILITY')
    INSERT core.LookupType (TypeCode, Name, IsSystem) VALUES ('DISABILITY', N'Disability (Divyang) types', 1);
IF NOT EXISTS (SELECT 1 FROM core.LookupType WHERE TypeCode = 'REPORT_TO')
    INSERT core.LookupType (TypeCode, Name, IsSystem) VALUES ('REPORT_TO', N'Reports go to', 1);
MERGE core.LookupValue AS t
USING (VALUES
    ('REF_TYPE', 'DOCTOR_IN',  N'Doctor of this hospital', 10),
    ('REF_TYPE', 'DOCTOR_OUT', N'Outside doctor',          20),
    ('REF_TYPE', 'HOSPITAL',   N'Hospital or clinic',      30),
    ('REF_TYPE', 'CAMP',       N'Health camp',             40),
    ('REF_TYPE', 'AGENT',      N'Agent or facilitator',    50),
    ('REF_TYPE', 'PATIENT',    N'Another patient',         60),
    ('REF_TYPE', 'OTHER',      N'Other',                   90),
    ('DISABILITY', 'LOCO',     N'Locomotor disability',    10),
    ('DISABILITY', 'VISUAL',   N'Blindness or low vision', 20),
    ('DISABILITY', 'HEARING',  N'Deaf or hard of hearing', 30),
    ('DISABILITY', 'SPEECH',   N'Speech and language',     40),
    ('DISABILITY', 'INTELL',   N'Intellectual disability', 50),
    ('DISABILITY', 'MENTAL',   N'Mental illness',          60),
    ('DISABILITY', 'AUTISM',   N'Autism spectrum',         70),
    ('DISABILITY', 'CP',       N'Cerebral palsy',          80),
    ('DISABILITY', 'MULTI',    N'Multiple disabilities',   90),
    ('DISABILITY', 'OTHER',    N'Other',                   99),
    ('REPORT_TO', 'PATIENT',   N'Patient',                 10),
    ('REPORT_TO', 'DOCTOR',    N'Referring doctor',        20),
    ('REPORT_TO', 'COMPANY',   N'Company or insurer',      30),
    ('REPORT_TO', 'COLLECT',   N'Collect in person',       40),
    ('ID_TYPE',   'UDID',      N'UDID (disability card)',  75)) AS s (TypeCode, Code, Name, SortOrder)
ON t.TypeCode = s.TypeCode AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, CreatedBy) VALUES (s.TypeCode, s.Code, s.Name, s.SortOrder, 'system');
GO
PRINT 'Change 094 done: registration details, company letters, register and bill.';
