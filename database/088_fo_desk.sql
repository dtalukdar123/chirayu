/* =====================================================================
   Change 088: Front Office appointments and queues.
     - opd.DoctorDuty: duties beside the OPD sessions (on call, emergency, OT, ward round, night),
       shown with the sessions and leave on the doctor roster.
     - Health check-ups: opd.CheckupPackage (details of a service of group PKG: who it suits, fasting,
       a daily limit) and opd.CheckupItem (its tests and stations); opd.CheckupBooking (HC/26-27/000001)
       and opd.CheckupStep (the stations ticked off on the day).
     - Home care: opd.HomeVisit (HV/26-27/000001): sample collection, nursing, physiotherapy, doctor visits
       at home, assigned to a staff member and followed to done.
     - Registration queue: opd.RegToken, tokens by purpose (R new registration, B billing, E enquiry,
       A appointment), called to a counter, shown on a display.
   Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

IF OBJECT_ID('opd.DoctorDuty') IS NULL
BEGIN
    CREATE TABLE opd.DoctorDuty (
        DutyId      int IDENTITY(1,1) NOT NULL CONSTRAINT PK_DoctorDuty PRIMARY KEY,
        DoctorId    int            NOT NULL CONSTRAINT FK_DoctorDuty_Doctor REFERENCES opd.Doctor (DoctorId) ON DELETE CASCADE,
        DutyDate    date           NOT NULL,
        Kind        varchar(12)    NOT NULL CONSTRAINT CK_DoctorDuty_Kind CHECK (Kind IN ('ON_CALL', 'EMERGENCY', 'OT', 'WARD_ROUND', 'NIGHT', 'OTHER')),
        StartTime   time(0)        NULL,
        EndTime     time(0)        NULL,
        Note        nvarchar(150)  NULL,
        CreatedAt   datetime2(3)   NOT NULL CONSTRAINT DF_DoctorDuty_At DEFAULT (sysutcdatetime()),
        CreatedBy   varchar(50)    NOT NULL
    );
    CREATE INDEX IX_DoctorDuty_Date ON opd.DoctorDuty (DutyDate, DoctorId);
END
GO

IF OBJECT_ID('opd.CheckupPackage') IS NULL
BEGIN
    CREATE TABLE opd.CheckupPackage (
        ServiceId    int            NOT NULL CONSTRAINT PK_CheckupPackage PRIMARY KEY CONSTRAINT FK_CheckupPackage_Service REFERENCES bill.Service (ServiceId),
        ForGender    char(1)        NOT NULL CONSTRAINT DF_CheckupPackage_Gender DEFAULT ('A') CONSTRAINT CK_CheckupPackage_Gender CHECK (ForGender IN ('A', 'M', 'F')),
        MinAge       tinyint        NULL,
        MaxAge       tinyint        NULL,
        Fasting      bit            NOT NULL CONSTRAINT DF_CheckupPackage_Fasting DEFAULT (0),
        DailyLimit   smallint       NULL,
        Description  nvarchar(500)  NULL,
        UpdatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_CheckupPackage_At DEFAULT (sysutcdatetime()),
        UpdatedBy    varchar(50)    NOT NULL
    );
END
GO

IF OBJECT_ID('opd.CheckupItem') IS NULL
BEGIN
    CREATE TABLE opd.CheckupItem (
        ItemId       int IDENTITY(1,1) NOT NULL CONSTRAINT PK_CheckupItem PRIMARY KEY,
        PackageId    int            NOT NULL CONSTRAINT FK_CheckupItem_Package REFERENCES opd.CheckupPackage (ServiceId) ON DELETE CASCADE,
        SortOrder    smallint       NOT NULL,
        Name         nvarchar(150)  NOT NULL,
        Station      nvarchar(60)   NULL          -- e.g. Sample collection, X-ray, Cardiology, Physician
    );
    CREATE INDEX IX_CheckupItem_Package ON opd.CheckupItem (PackageId, SortOrder);
END
GO

IF OBJECT_ID('opd.CheckupBooking') IS NULL
BEGIN
    CREATE TABLE opd.CheckupBooking (
        BookingId    bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_CheckupBooking PRIMARY KEY,
        FacilityId   int            NOT NULL CONSTRAINT FK_CheckupBooking_Facility REFERENCES core.Facility (FacilityId),
        BookingNo    varchar(30)    NOT NULL CONSTRAINT UQ_CheckupBooking_No UNIQUE,
        PatientId    bigint         NULL CONSTRAINT FK_CheckupBooking_Patient REFERENCES pat.Patient (PatientId),
        ProvisionalName nvarchar(120) NULL,
        Mobile       varchar(15)    NULL,
        PackageId    int            NOT NULL CONSTRAINT FK_CheckupBooking_Package REFERENCES opd.CheckupPackage (ServiceId),
        BookDate     date           NOT NULL,
        ArriveTime   time(0)        NULL,
        Company      nvarchar(120)  NULL,         -- corporate or camp booking
        Remarks      nvarchar(250)  NULL,
        Status       varchar(10)    NOT NULL CONSTRAINT DF_CheckupBooking_Status DEFAULT ('BOOKED')
                     CONSTRAINT CK_CheckupBooking_Status CHECK (Status IN ('BOOKED', 'ARRIVED', 'COMPLETED', 'CANCELLED', 'NOSHOW')),
        ArrivedAt    datetime2(3)   NULL,
        CompletedAt  datetime2(3)   NULL,
        CancelReason nvarchar(150)  NULL,
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_CheckupBooking_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        UpdatedAt    datetime2(3)   NULL,
        UpdatedBy    varchar(50)    NULL,
        CONSTRAINT CK_CheckupBooking_Who CHECK (PatientId IS NOT NULL OR (ProvisionalName IS NOT NULL AND Mobile IS NOT NULL))
    );
    CREATE INDEX IX_CheckupBooking_Date ON opd.CheckupBooking (FacilityId, BookDate, Status);
END
GO

IF OBJECT_ID('opd.CheckupStep') IS NULL
BEGIN
    CREATE TABLE opd.CheckupStep (
        StepId       bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_CheckupStep PRIMARY KEY,
        BookingId    bigint         NOT NULL CONSTRAINT FK_CheckupStep_Booking REFERENCES opd.CheckupBooking (BookingId) ON DELETE CASCADE,
        SortOrder    smallint       NOT NULL,
        Name         nvarchar(150)  NOT NULL,
        Station      nvarchar(60)   NULL,
        Status       varchar(8)     NOT NULL CONSTRAINT DF_CheckupStep_Status DEFAULT ('PENDING') CONSTRAINT CK_CheckupStep_Status CHECK (Status IN ('PENDING', 'DONE', 'SKIPPED')),
        DoneAt       datetime2(3)   NULL,
        DoneBy       varchar(50)    NULL,
        Note         nvarchar(150)  NULL
    );
    CREATE INDEX IX_CheckupStep_Booking ON opd.CheckupStep (BookingId, SortOrder);
END
GO

IF OBJECT_ID('opd.HomeVisit') IS NULL
BEGIN
    CREATE TABLE opd.HomeVisit (
        HomeVisitId  bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_HomeVisit PRIMARY KEY,
        FacilityId   int            NOT NULL CONSTRAINT FK_HomeVisit_Facility REFERENCES core.Facility (FacilityId),
        VisitNo      varchar(30)    NOT NULL CONSTRAINT UQ_HomeVisit_No UNIQUE,
        PatientId    bigint         NOT NULL CONSTRAINT FK_HomeVisit_Patient REFERENCES pat.Patient (PatientId),
        ServiceCode  varchar(12)    NOT NULL CONSTRAINT CK_HomeVisit_Service CHECK (ServiceCode IN ('SAMPLE', 'NURSING', 'INJECTION', 'DRESSING', 'PHYSIO', 'DOCTOR', 'ELDER', 'OTHER')),
        Details      nvarchar(300)  NULL,         -- what is to be done: tests, injection, ...
        Address      nvarchar(300)  NOT NULL,
        Pin          varchar(6)     NULL,
        Landmark     nvarchar(120)  NULL,
        ContactName  nvarchar(100)  NULL,
        ContactPhone varchar(15)    NOT NULL,
        VisitDate    date           NOT NULL,
        TimeFrom     time(0)        NULL,
        TimeTo       time(0)        NULL,
        Charges      decimal(10,2)  NULL,
        AssignedTo   varchar(50)    NULL,
        AssignedName nvarchar(100)  NULL,
        Status       varchar(10)    NOT NULL CONSTRAINT DF_HomeVisit_Status DEFAULT ('BOOKED')
                     CONSTRAINT CK_HomeVisit_Status CHECK (Status IN ('BOOKED', 'ASSIGNED', 'ON_THE_WAY', 'DONE', 'CANCELLED')),
        Outcome      nvarchar(300)  NULL,
        DoneAt       datetime2(3)   NULL,
        DoneBy       varchar(50)    NULL,
        CancelReason nvarchar(150)  NULL,
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_HomeVisit_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        UpdatedAt    datetime2(3)   NULL,
        UpdatedBy    varchar(50)    NULL,
        CONSTRAINT CK_HomeVisit_Time CHECK (TimeTo IS NULL OR TimeFrom IS NULL OR TimeTo > TimeFrom)
    );
    CREATE INDEX IX_HomeVisit_Date ON opd.HomeVisit (FacilityId, VisitDate, Status);
END
GO

IF OBJECT_ID('opd.RegToken') IS NULL
BEGIN
    CREATE TABLE opd.RegToken (
        TokenId      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_RegToken PRIMARY KEY,
        FacilityId   int            NOT NULL CONSTRAINT FK_RegToken_Facility REFERENCES core.Facility (FacilityId),
        TokenDate    date           NOT NULL,
        Prefix       char(1)        NOT NULL CONSTRAINT CK_RegToken_Prefix CHECK (Prefix IN ('R', 'B', 'E', 'A')),
        TokenNo      smallint       NOT NULL,
        Priority     bit            NOT NULL CONSTRAINT DF_RegToken_Priority DEFAULT (0),   -- senior citizen, disabled, pregnant, emergency
        PriorityNote nvarchar(60)   NULL,
        Name         nvarchar(120)  NULL,
        Mobile       varchar(15)    NULL,
        Status       varchar(10)    NOT NULL CONSTRAINT DF_RegToken_Status DEFAULT ('WAITING')
                     CONSTRAINT CK_RegToken_Status CHECK (Status IN ('WAITING', 'CALLED', 'DONE', 'NOSHOW', 'CANCELLED')),
        Counter      nvarchar(20)   NULL,
        CallCount    tinyint        NOT NULL CONSTRAINT DF_RegToken_Calls DEFAULT (0),
        CalledAt     datetime2(3)   NULL,
        CalledBy     varchar(50)    NULL,
        DoneAt       datetime2(3)   NULL,
        DoneBy       varchar(50)    NULL,
        Uhid         varchar(20)    NULL,          -- the patient registered or found
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_RegToken_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        CONSTRAINT UQ_RegToken UNIQUE (FacilityId, TokenDate, Prefix, TokenNo)
    );
    CREATE INDEX IX_RegToken_Day ON opd.RegToken (FacilityId, TokenDate, Status);
END
GO
PRINT 'Change 088 done: doctor duties, health check-ups, home care, registration queue.';
GO
