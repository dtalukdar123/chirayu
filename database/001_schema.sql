/* =====================================================================
   HMIS database, Phase 0: organisation masters, access control, patients.
   Target: Microsoft SQL Server 2019 or later (uses JSON functions, SEQUENCE,
   filtered indexes, datetime2). Run once on an empty database:

     CREATE DATABASE HMIS;  -- then, connected to HMIS:
     run 001_schema.sql
     run 002_seed.sql

   Conventions
   - One schema per domain: core (masters), sec (access), pat (patients), audit.
   - Every transactional table carries FacilityId so several hospitals or
     blocks can share one database.
   - Audit columns on every table: CreatedAt/By, UpdatedAt/By (UTC times).
   - Codes from lists (gender, state, ...) are stored as short codes that
     reference core.LookupValue, so names can change without touching data.
   - Aadhaar numbers are never stored in full: only the last 4 digits and a
     keyed hash (for duplicate checks). See pat.PatientIdentifier.
   ===================================================================== */

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

CREATE SCHEMA core;
GO
CREATE SCHEMA sec;
GO
CREATE SCHEMA pat;
GO
CREATE SCHEMA audit;
GO

/* ---------------------------------------------------------------------
   core: organisation and lists
   --------------------------------------------------------------------- */
CREATE TABLE core.Facility (
    FacilityId        int IDENTITY(1,1) NOT NULL CONSTRAINT PK_Facility PRIMARY KEY,
    Code              varchar(10)   NOT NULL CONSTRAINT UQ_Facility_Code UNIQUE,
    Name              nvarchar(150) NOT NULL,
    ShortName         nvarchar(40)  NULL,
    AddressLine       nvarchar(250) NULL,
    City              nvarchar(80)  NULL,
    StateCode         varchar(20)   NULL,
    Pin               varchar(10)   NULL,
    Phone             varchar(20)   NULL,
    Email             varchar(120)  NULL,
    LicenceNumber     varchar(60)   NULL,      -- clinical establishment registration
    Gstin             varchar(15)   NULL,
    UhidPrefix        varchar(10)   NOT NULL,  -- prefix used in this facility's UHIDs
    IsActive          bit           NOT NULL CONSTRAINT DF_Facility_IsActive DEFAULT (1),
    CreatedAt         datetime2(3)  NOT NULL CONSTRAINT DF_Facility_CreatedAt DEFAULT (sysutcdatetime()),
    CreatedBy         varchar(50)   NOT NULL,
    UpdatedAt         datetime2(3)  NULL,
    UpdatedBy         varchar(50)   NULL
);

CREATE TABLE core.Department (
    DepartmentId       int IDENTITY(1,1) NOT NULL CONSTRAINT PK_Department PRIMARY KEY,
    FacilityId         int           NOT NULL CONSTRAINT FK_Department_Facility REFERENCES core.Facility (FacilityId),
    Code               varchar(20)   NOT NULL,
    Name               nvarchar(120) NOT NULL,
    Kind               varchar(10)   NOT NULL CONSTRAINT CK_Department_Kind CHECK (Kind IN ('CLINICAL', 'DIAGNOSTIC', 'SUPPORT', 'ADMIN')),
    ParentDepartmentId int           NULL CONSTRAINT FK_Department_Parent REFERENCES core.Department (DepartmentId),
    IsActive           bit           NOT NULL CONSTRAINT DF_Department_IsActive DEFAULT (1),
    CreatedAt          datetime2(3)  NOT NULL CONSTRAINT DF_Department_CreatedAt DEFAULT (sysutcdatetime()),
    CreatedBy          varchar(50)   NOT NULL,
    UpdatedAt          datetime2(3)  NULL,
    UpdatedBy          varchar(50)   NULL,
    CONSTRAINT UQ_Department_Code UNIQUE (FacilityId, Code)
);

CREATE TABLE core.LookupType (
    TypeCode   varchar(20)   NOT NULL CONSTRAINT PK_LookupType PRIMARY KEY,
    Name       nvarchar(100) NOT NULL,
    IsSystem   bit           NOT NULL CONSTRAINT DF_LookupType_IsSystem DEFAULT (1)  -- system lists cannot be removed
);

CREATE TABLE core.LookupValue (
    TypeCode   varchar(20)   NOT NULL CONSTRAINT FK_LookupValue_Type REFERENCES core.LookupType (TypeCode),
    Code       varchar(20)   NOT NULL,
    Name       nvarchar(100) NOT NULL,
    SortOrder  int           NOT NULL CONSTRAINT DF_LookupValue_Sort DEFAULT (0),
    IsActive   bit           NOT NULL CONSTRAINT DF_LookupValue_IsActive DEFAULT (1),
    CreatedAt  datetime2(3)  NOT NULL CONSTRAINT DF_LookupValue_CreatedAt DEFAULT (sysutcdatetime()),
    CreatedBy  varchar(50)   NOT NULL,
    UpdatedAt  datetime2(3)  NULL,
    UpdatedBy  varchar(50)   NULL,
    CONSTRAINT PK_LookupValue PRIMARY KEY (TypeCode, Code),
    CONSTRAINT CK_LookupValue_Code CHECK (Code NOT LIKE '%[^A-Z0-9_]%' COLLATE Latin1_General_BIN)
);

-- Companies and insurers. Phase 1 adds rate contracts, credit rules and TPA links.
CREATE TABLE core.Payer (
    PayerId    int IDENTITY(1,1) NOT NULL CONSTRAINT PK_Payer PRIMARY KEY,
    PayerType  varchar(10)   NOT NULL CONSTRAINT CK_Payer_Type CHECK (PayerType IN ('CORP', 'INS')),
    Code       varchar(20)   NOT NULL CONSTRAINT UQ_Payer_Code UNIQUE,
    Name       nvarchar(200) NOT NULL,
    IsActive   bit           NOT NULL CONSTRAINT DF_Payer_IsActive DEFAULT (1),
    CreatedAt  datetime2(3)  NOT NULL CONSTRAINT DF_Payer_CreatedAt DEFAULT (sysutcdatetime()),
    CreatedBy  varchar(50)   NOT NULL,
    UpdatedAt  datetime2(3)  NULL,
    UpdatedBy  varchar(50)   NULL
);
GO

/* ---------------------------------------------------------------------
   sec: users, roles, permissions
   --------------------------------------------------------------------- */
CREATE TABLE sec.AppUser (
    UserId             int IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppUser PRIMARY KEY,
    Username           varchar(50)    NOT NULL CONSTRAINT UQ_AppUser_Username UNIQUE,  -- compared case-insensitively by the default collation
    DisplayName        nvarchar(100)  NOT NULL,
    Email              varchar(120)   NULL,
    Mobile             varchar(15)    NULL,
    PasswordHash       varbinary(64)  NULL,   -- PBKDF2-SHA256; NULL = no password set yet
    PasswordSalt       varbinary(16)  NULL,
    PasswordIterations int            NULL,
    MustChangePassword bit            NOT NULL CONSTRAINT DF_AppUser_MustChange DEFAULT (1),
    FailedLoginCount   int            NOT NULL CONSTRAINT DF_AppUser_Failed DEFAULT (0),
    LockedUntil        datetime2(3)   NULL,
    LastLoginAt        datetime2(3)   NULL,
    DefaultFacilityId  int            NULL CONSTRAINT FK_AppUser_Facility REFERENCES core.Facility (FacilityId),
    IsActive           bit            NOT NULL CONSTRAINT DF_AppUser_IsActive DEFAULT (1),
    CreatedAt          datetime2(3)   NOT NULL CONSTRAINT DF_AppUser_CreatedAt DEFAULT (sysutcdatetime()),
    CreatedBy          varchar(50)    NOT NULL,
    UpdatedAt          datetime2(3)   NULL,
    UpdatedBy          varchar(50)    NULL
);

CREATE TABLE sec.Role (
    RoleId       int IDENTITY(1,1) NOT NULL CONSTRAINT PK_Role PRIMARY KEY,
    Code         varchar(30)   NOT NULL CONSTRAINT UQ_Role_Code UNIQUE,
    Name         nvarchar(100) NOT NULL,
    Description  nvarchar(300) NULL,
    IsSystem     bit           NOT NULL CONSTRAINT DF_Role_IsSystem DEFAULT (0),
    CreatedAt    datetime2(3)  NOT NULL CONSTRAINT DF_Role_CreatedAt DEFAULT (sysutcdatetime()),
    CreatedBy    varchar(50)   NOT NULL
);

CREATE TABLE sec.Permission (
    PermissionCode varchar(60)   NOT NULL CONSTRAINT PK_Permission PRIMARY KEY,  -- e.g. patient.register
    ModuleCode     varchar(30)   NOT NULL,
    Name           nvarchar(150) NOT NULL
);

CREATE TABLE sec.RolePermission (
    RoleId         int         NOT NULL CONSTRAINT FK_RolePermission_Role REFERENCES sec.Role (RoleId) ON DELETE CASCADE,
    PermissionCode varchar(60) NOT NULL CONSTRAINT FK_RolePermission_Permission REFERENCES sec.Permission (PermissionCode),
    CONSTRAINT PK_RolePermission PRIMARY KEY (RoleId, PermissionCode)
);

CREATE TABLE sec.UserRole (
    UserId int NOT NULL CONSTRAINT FK_UserRole_User REFERENCES sec.AppUser (UserId) ON DELETE CASCADE,
    RoleId int NOT NULL CONSTRAINT FK_UserRole_Role REFERENCES sec.Role (RoleId),
    CONSTRAINT PK_UserRole PRIMARY KEY (UserId, RoleId)
);

CREATE TABLE sec.UserFacility (
    UserId     int NOT NULL CONSTRAINT FK_UserFacility_User REFERENCES sec.AppUser (UserId) ON DELETE CASCADE,
    FacilityId int NOT NULL CONSTRAINT FK_UserFacility_Facility REFERENCES core.Facility (FacilityId),
    CONSTRAINT PK_UserFacility PRIMARY KEY (UserId, FacilityId)
);

CREATE TABLE sec.LoginAudit (
    LoginAuditId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_LoginAudit PRIMARY KEY,
    Username     varchar(50)  NOT NULL,
    Succeeded    bit          NOT NULL,
    Reason       varchar(40)  NULL,
    ClientIp     varchar(45)  NULL,
    At           datetime2(3) NOT NULL CONSTRAINT DF_LoginAudit_At DEFAULT (sysutcdatetime())
);
CREATE INDEX IX_LoginAudit_User ON sec.LoginAudit (Username, At DESC);
GO

/* ---------------------------------------------------------------------
   pat: patients
   --------------------------------------------------------------------- */
-- One running number per facility for its whole life (it never restarts).
CREATE TABLE pat.UhidCounter (
    FacilityId int NOT NULL CONSTRAINT PK_UhidCounter PRIMARY KEY
                            CONSTRAINT FK_UhidCounter_Facility REFERENCES core.Facility (FacilityId),
    LastNumber int NOT NULL
);

CREATE TABLE pat.Patient (
    PatientId             bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_Patient PRIMARY KEY,
    Uhid                  varchar(20)   NOT NULL CONSTRAINT UQ_Patient_Uhid UNIQUE,
    FacilityId            int           NOT NULL CONSTRAINT FK_Patient_Facility REFERENCES core.Facility (FacilityId),
    TitleCode             varchar(20)   NULL,
    FirstName             nvarchar(60)  NOT NULL,
    MiddleName            nvarchar(60)  NULL,
    LastName              nvarchar(60)  NULL,
    SearchName            AS (CONVERT(nvarchar(190), UPPER(CONCAT(FirstName, N' ', MiddleName + N' ', LastName)))) PERSISTED,
    GenderCode            varchar(20)   NOT NULL,
    DateOfBirth           date          NOT NULL,
    IsDobEstimated        bit           NOT NULL CONSTRAINT DF_Patient_DobEst DEFAULT (0),
    MaritalCode           varchar(20)   NULL,
    BloodGroupCode        varchar(20)   NULL,
    NationalityCode       varchar(20)   NOT NULL,
    PreferredLanguageCode varchar(20)   NULL,
    ReligionCode          varchar(20)   NULL,
    OccupationCode        varchar(20)   NULL,
    EducationCode         varchar(20)   NULL,
    MobileCountryCode     varchar(5)    NOT NULL CONSTRAINT DF_Patient_Cc DEFAULT ('+91'),
    Mobile                varchar(15)   NOT NULL,
    AltPhone              varchar(15)   NULL,
    Email                 varchar(120)  NULL,
    CommSms               bit           NOT NULL CONSTRAINT DF_Patient_Sms DEFAULT (1),
    CommWhatsapp          bit           NOT NULL CONSTRAINT DF_Patient_Wa DEFAULT (1),
    CommEmail             bit           NOT NULL CONSTRAINT DF_Patient_Em DEFAULT (0),
    FatherName            nvarchar(100) NULL,
    MotherName            nvarchar(100) NULL,
    SpouseName            nvarchar(100) NULL,
    AbhaNumber            char(14)      NULL,
    AbhaAddress           varchar(40)   NULL,
    ReferralSourceCode    varchar(20)   NULL,
    ReferredBy            nvarchar(120) NULL,
    IsVip                 bit           NOT NULL CONSTRAINT DF_Patient_Vip DEFAULT (0),
    VipNote               nvarchar(200) NULL,
    Remarks               nvarchar(500) NULL,
    IsDeceased            bit           NOT NULL CONSTRAINT DF_Patient_Deceased DEFAULT (0),
    DeceasedAt            datetime2(0)  NULL,
    MergedIntoPatientId   bigint        NULL CONSTRAINT FK_Patient_MergedInto REFERENCES pat.Patient (PatientId),
    RowVer                rowversion    NOT NULL,
    CreatedAt             datetime2(3)  NOT NULL CONSTRAINT DF_Patient_CreatedAt DEFAULT (sysutcdatetime()),
    CreatedBy             varchar(50)   NOT NULL,
    UpdatedAt             datetime2(3)  NULL,
    UpdatedBy             varchar(50)   NULL,
    CONSTRAINT CK_Patient_Mobile CHECK (Mobile NOT LIKE '%[^0-9]%'),
    CONSTRAINT CK_Patient_Abha CHECK (AbhaNumber IS NULL OR AbhaNumber NOT LIKE '%[^0-9]%'),
    CONSTRAINT CK_Patient_Dob CHECK (DateOfBirth >= '1890-01-01')
);
CREATE INDEX IX_Patient_Mobile ON pat.Patient (Mobile) INCLUDE (Uhid, FirstName, LastName, DateOfBirth, GenderCode);
CREATE INDEX IX_Patient_SearchName ON pat.Patient (SearchName) INCLUDE (Uhid, Mobile, DateOfBirth, GenderCode);
CREATE INDEX IX_Patient_FirstLastDob ON pat.Patient (FirstName, LastName, DateOfBirth);
CREATE INDEX IX_Patient_CreatedAt ON pat.Patient (FacilityId, CreatedAt DESC);
CREATE UNIQUE INDEX UX_Patient_Abha ON pat.Patient (AbhaNumber) WHERE AbhaNumber IS NOT NULL AND MergedIntoPatientId IS NULL;

CREATE TABLE pat.PatientAddress (
    PatientAddressId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PatientAddress PRIMARY KEY,
    PatientId        bigint        NOT NULL CONSTRAINT FK_PatientAddress_Patient REFERENCES pat.Patient (PatientId) ON DELETE CASCADE,
    AddressType      varchar(10)   NOT NULL CONSTRAINT CK_PatientAddress_Type CHECK (AddressType IN ('PRESENT', 'PERMANENT')),
    Line1            nvarchar(150) NOT NULL,
    Line2            nvarchar(150) NULL,
    Locality         nvarchar(80)  NULL,
    City             nvarchar(80)  NOT NULL,
    District         nvarchar(80)  NULL,
    StateCode        varchar(20)   NULL,
    Pin              varchar(10)   NULL,
    CountryCode      varchar(20)   NULL,
    CONSTRAINT UQ_PatientAddress UNIQUE (PatientId, AddressType)
);
CREATE INDEX IX_PatientAddress_City ON pat.PatientAddress (City);

/* Identity documents. For Aadhaar (IdTypeCode = 'AADHAAR') the full number is NOT stored:
   IdNumber stays NULL, IdNumberMasked holds 'XXXX XXXX 1234' and IdNumberHash holds an
   HMAC-SHA256 of the number keyed by a secret held by the API (not the database). That
   is enough to detect duplicates without keeping Aadhaar data, in line with UIDAI rules
   that require full numbers to sit in a separate Aadhaar Data Vault. Other documents keep
   the number plus the same hash. */
CREATE TABLE pat.PatientIdentifier (
    PatientIdentifierId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PatientIdentifier PRIMARY KEY,
    PatientId           bigint        NOT NULL CONSTRAINT FK_PatientIdentifier_Patient REFERENCES pat.Patient (PatientId) ON DELETE CASCADE,
    IdTypeCode          varchar(20)   NOT NULL,
    IdNumber            varchar(30)   NULL,
    IdNumberMasked      varchar(30)   NOT NULL,
    IdNumberHash        varbinary(32) NOT NULL,
    IsVerified          bit           NOT NULL CONSTRAINT DF_PatientIdentifier_Verified DEFAULT (0),
    CONSTRAINT UQ_PatientIdentifier_Type UNIQUE (PatientId, IdTypeCode)
);
CREATE INDEX IX_PatientIdentifier_Hash ON pat.PatientIdentifier (IdTypeCode, IdNumberHash);

CREATE TABLE pat.PatientKin (
    PatientKinId       bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PatientKin PRIMARY KEY,
    PatientId          bigint        NOT NULL CONSTRAINT FK_PatientKin_Patient REFERENCES pat.Patient (PatientId) ON DELETE CASCADE,
    Name               nvarchar(100) NOT NULL,
    RelationCode       varchar(20)   NULL,
    Phone              varchar(15)   NULL,
    IsEmergencyContact bit           NOT NULL CONSTRAINT DF_PatientKin_Emergency DEFAULT (0),
    SortOrder          int           NOT NULL CONSTRAINT DF_PatientKin_Sort DEFAULT (0)
);
CREATE INDEX IX_PatientKin_Patient ON pat.PatientKin (PatientId);

CREATE TABLE pat.PatientPayer (
    PatientPayerId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PatientPayer PRIMARY KEY,
    PatientId      bigint       NOT NULL CONSTRAINT FK_PatientPayer_Patient REFERENCES pat.Patient (PatientId) ON DELETE CASCADE,
    PayerType      varchar(10)  NOT NULL CONSTRAINT CK_PatientPayer_Type CHECK (PayerType IN ('CASH', 'CORP', 'INS', 'GOV')),
    PayerId        int          NULL CONSTRAINT FK_PatientPayer_Payer REFERENCES core.Payer (PayerId),
    SchemeCode     varchar(20)  NULL,
    PolicyNumber   varchar(40)  NULL,
    MemberId       varchar(40)  NULL,
    EmployeeCode   varchar(30)  NULL,
    ValidTill      date         NULL,
    IsDefault      bit          NOT NULL CONSTRAINT DF_PatientPayer_Default DEFAULT (1),
    IsActive       bit          NOT NULL CONSTRAINT DF_PatientPayer_Active DEFAULT (1),
    CreatedAt      datetime2(3) NOT NULL CONSTRAINT DF_PatientPayer_CreatedAt DEFAULT (sysutcdatetime()),
    CreatedBy      varchar(50)  NOT NULL,
    CONSTRAINT CK_PatientPayer_Company CHECK (PayerType NOT IN ('CORP', 'INS') OR PayerId IS NOT NULL),
    CONSTRAINT CK_PatientPayer_Scheme CHECK (PayerType <> 'GOV' OR SchemeCode IS NOT NULL)
);
CREATE UNIQUE INDEX UX_PatientPayer_Default ON pat.PatientPayer (PatientId) WHERE IsDefault = 1 AND IsActive = 1;

/* International patients (foreign nationals): passport, visa and arrival details needed for
   the FRRO Form C, home-country contact, who arranges and pays for treatment, and Form C status.
   One row per patient; it exists only for international patients. */
CREATE TABLE pat.PatientInternational (
    PatientId               bigint        NOT NULL CONSTRAINT PK_PatientInternational PRIMARY KEY
                                          CONSTRAINT FK_PatientInternational_Patient REFERENCES pat.Patient (PatientId) ON DELETE CASCADE,
    PassportNumber          varchar(12)   NOT NULL,
    PassportCountryCode     varchar(20)   NOT NULL,
    PassportPlaceOfIssue    nvarchar(60)  NULL,
    PassportIssueDate       date          NULL,
    PassportExpiryDate      date          NOT NULL,
    OciNumber               varchar(20)   NULL,
    VisaTypeCode            varchar(20)   NOT NULL,
    VisaNumber              varchar(20)   NULL,
    VisaEntriesCode         varchar(20)   NULL,
    VisaPlaceOfIssue        nvarchar(60)  NULL,
    VisaIssueDate           date          NULL,
    VisaValidTill           date          NULL,
    ArrivalDate             date          NOT NULL,
    ArrivedFromCode         varchar(20)   NULL,
    PortOfArrival           nvarchar(60)  NULL,
    IntendedStayDays        int           NULL CONSTRAINT CK_PatientInternational_Stay CHECK (IntendedStayDays BETWEEN 1 AND 730),
    LocalStay               nvarchar(150) NULL,
    HomeAddress             nvarchar(200) NULL,
    HomeCity                nvarchar(80)  NULL,
    HomeCountryCode         varchar(20)   NULL,
    HomePhone               varchar(20)   NULL,
    HomeContactName         nvarchar(100) NULL,
    HomeContactRelationCode varchar(20)   NULL,
    HomeContactPhone        varchar(20)   NULL,
    SponsorCode             varchar(20)   NULL,
    SponsorName             nvarchar(120) NULL,
    SponsorLetterNumber     varchar(40)   NULL,
    SponsorLetterDate       date          NULL,
    FacilitatorName         nvarchar(100) NULL,
    FacilitatorPhone        varchar(20)   NULL,
    ReferringHospital       nvarchar(150) NULL,
    InterpreterNeeded       bit           NOT NULL CONSTRAINT DF_PatientInternational_Interp DEFAULT (0),
    InterpreterLanguage     nvarchar(40)  NULL,
    FormCSubmitted          bit           NOT NULL CONSTRAINT DF_PatientInternational_FormC DEFAULT (0),
    FormCNumber             varchar(30)   NULL,
    FormCDate               date          NULL,
    CONSTRAINT CK_PatientInternational_Visa CHECK (VisaTypeCode IN ('OCI', 'NEPBHU') OR (VisaNumber IS NOT NULL AND VisaValidTill IS NOT NULL)),
    CONSTRAINT CK_PatientInternational_PassportDates CHECK (PassportIssueDate IS NULL OR PassportExpiryDate > PassportIssueDate)
);
CREATE INDEX IX_PatientInternational_Passport ON pat.PatientInternational (PassportNumber);
CREATE INDEX IX_PatientInternational_VisaTill ON pat.PatientInternational (VisaValidTill) WHERE VisaValidTill IS NOT NULL;   -- visas about to expire
CREATE INDEX IX_PatientInternational_FormC ON pat.PatientInternational (FormCSubmitted, ArrivalDate);                     -- Form C pending

-- Medical attendants travelling with an international patient
CREATE TABLE pat.PatientAttendant (
    PatientAttendantId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PatientAttendant PRIMARY KEY,
    PatientId          bigint        NOT NULL CONSTRAINT FK_PatientAttendant_Patient REFERENCES pat.Patient (PatientId) ON DELETE CASCADE,
    Name               nvarchar(100) NOT NULL,
    RelationCode       varchar(20)   NULL,
    PassportNumber     varchar(12)   NULL,
    VisaNumber         varchar(20)   NULL,
    SortOrder          int           NOT NULL CONSTRAINT DF_PatientAttendant_Sort DEFAULT (0)
);
CREATE INDEX IX_PatientAttendant_Patient ON pat.PatientAttendant (PatientId);

CREATE TABLE pat.PatientPhoto (
    PatientId   bigint         NOT NULL CONSTRAINT PK_PatientPhoto PRIMARY KEY
                               CONSTRAINT FK_PatientPhoto_Patient REFERENCES pat.Patient (PatientId) ON DELETE CASCADE,
    ContentType varchar(30)    NOT NULL,
    ImageData   varbinary(max) NOT NULL,
    CapturedAt  datetime2(3)   NOT NULL CONSTRAINT DF_PatientPhoto_At DEFAULT (sysutcdatetime()),
    CapturedBy  varchar(50)    NOT NULL
);
GO

/* ---------------------------------------------------------------------
   audit: who changed what, and why
   --------------------------------------------------------------------- */
CREATE TABLE audit.ChangeLog (
    ChangeLogId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_ChangeLog PRIMARY KEY,
    EntityName  varchar(60)    NOT NULL,     -- e.g. 'Patient'
    EntityKey   varchar(50)    NOT NULL,     -- e.g. the UHID
    Action      char(1)        NOT NULL CONSTRAINT CK_ChangeLog_Action CHECK (Action IN ('C', 'U', 'D')),
    Reason      nvarchar(400)  NULL,
    OldValues   nvarchar(max)  NULL CONSTRAINT CK_ChangeLog_OldJson CHECK (OldValues IS NULL OR ISJSON(OldValues) = 1),
    NewValues   nvarchar(max)  NULL CONSTRAINT CK_ChangeLog_NewJson CHECK (NewValues IS NULL OR ISJSON(NewValues) = 1),
    ChangedBy   varchar(50)    NOT NULL,
    ChangedAt   datetime2(3)   NOT NULL CONSTRAINT DF_ChangeLog_At DEFAULT (sysutcdatetime()),
    ClientIp    varchar(45)    NULL,
    FacilityId  int            NULL
);
CREATE INDEX IX_ChangeLog_Entity ON audit.ChangeLog (EntityName, EntityKey, ChangedAt DESC);
GO

/* ---------------------------------------------------------------------
   pat.usp_NextUhid: hands out the next UHID for a facility, safely under load.
   Format: <UhidPrefix><9-digit running number>, e.g. JMCHRC:000000001.
   The running number never restarts, so a UHID stays unique for the life of the hospital
   (room for 999,999,999 patients).
   --------------------------------------------------------------------- */
CREATE OR ALTER PROCEDURE pat.usp_NextUhid
    @FacilityId int,
    @Uhid       varchar(20) OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @prefix varchar(10) = (SELECT UhidPrefix FROM core.Facility WHERE FacilityId = @FacilityId AND IsActive = 1);
    IF @prefix IS NULL THROW 50001, 'Unknown or inactive facility', 1;

    DECLARE @n int;

    BEGIN TRAN;
        UPDATE pat.UhidCounter WITH (UPDLOCK, HOLDLOCK)
           SET @n = LastNumber = LastNumber + 1
         WHERE FacilityId = @FacilityId;

        IF @@ROWCOUNT = 0
        BEGIN
            SET @n = 1;
            INSERT pat.UhidCounter (FacilityId, LastNumber) VALUES (@FacilityId, @n);
        END
    COMMIT;

    IF @n > 999999999 THROW 50002, 'UHID number range is exhausted', 1;
    SET @Uhid = CONCAT(@prefix, RIGHT(CONCAT('000000000', @n), 9));
END;
GO

/* ---------------------------------------------------------------------
   pat.vPatientSummary: one row per active patient for search screens.
   --------------------------------------------------------------------- */
CREATE OR ALTER VIEW pat.vPatientSummary
AS
SELECT p.PatientId, p.Uhid, p.FacilityId, p.TitleCode, p.FirstName, p.MiddleName, p.LastName, p.SearchName,
       p.GenderCode, p.DateOfBirth, p.IsDobEstimated, p.Mobile, p.AbhaNumber, p.IsVip, p.IsDeceased,
       p.NationalityCode, CAST(CASE WHEN i.PatientId IS NULL THEN 0 ELSE 1 END AS bit) AS IsInternational, i.PassportNumber,
       a.City, p.CreatedAt
  FROM pat.Patient p
  LEFT JOIN pat.PatientAddress a ON a.PatientId = p.PatientId AND a.AddressType = 'PRESENT'
  LEFT JOIN pat.PatientInternational i ON i.PatientId = p.PatientId
 WHERE p.MergedIntoPatientId IS NULL;
GO
