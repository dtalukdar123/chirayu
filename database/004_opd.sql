/* =====================================================================
   Change 004: OPD set-up and appointments (Phase 1, part 1).
   Run once against the HMIS database after 003. Safe to run again.

   Adds
   - opd.Doctor           doctors with department, room, fees and follow-up rules
   - opd.DoctorSession    weekly OPD timings (several sessions a day allowed)
   - opd.DoctorLeave      days a doctor is away (no booking)
   - opd.Appointment      booked slots, including callers not yet registered
   - opd.Visit            each OPD visit (encounter): visit number, token, status
   - opd.DailyCounter     running numbers per day (visit numbers, tokens per doctor)
   - clinical departments for the hospital, and the OPD permissions

   Visit types:  NEW, FOLLOWUP (paid), FREE_FOLLOWUP.
   A visit is a follow-up when the patient's last NEW visit with the same
   doctor is within the doctor's follow-up days; the first N follow-ups in
   that period are free (N = FreeFollowUps).
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;   -- needed for the filtered unique indexes
GO

IF SCHEMA_ID('opd') IS NULL EXEC('CREATE SCHEMA opd');
GO

IF OBJECT_ID('opd.Doctor') IS NULL
BEGIN
    CREATE TABLE opd.Doctor (
        DoctorId        int IDENTITY(1,1) NOT NULL CONSTRAINT PK_Doctor PRIMARY KEY,
        FacilityId      int            NOT NULL CONSTRAINT FK_Doctor_Facility REFERENCES core.Facility (FacilityId),
        Code            varchar(20)    NOT NULL,
        FullName        nvarchar(120)  NOT NULL,          -- without the "Dr" prefix
        GenderCode      varchar(20)    NULL,
        Qualification   nvarchar(150)  NULL,              -- e.g. MBBS, MD (Medicine)
        RegistrationNo  varchar(40)    NULL,              -- medical council registration
        DepartmentId    int            NOT NULL CONSTRAINT FK_Doctor_Department REFERENCES core.Department (DepartmentId),
        Designation     nvarchar(80)   NULL,              -- e.g. Professor and Head
        RoomNo          nvarchar(20)   NULL,              -- default OPD room
        Mobile          varchar(15)    NULL,
        Email           varchar(120)   NULL,
        NewVisitFee     decimal(10,2)  NOT NULL CONSTRAINT DF_Doctor_NewFee DEFAULT (0),
        FollowUpFee     decimal(10,2)  NOT NULL CONSTRAINT DF_Doctor_FuFee DEFAULT (0),
        FollowUpDays    smallint       NOT NULL CONSTRAINT DF_Doctor_FuDays DEFAULT (7),
        FreeFollowUps   tinyint        NOT NULL CONSTRAINT DF_Doctor_FreeFu DEFAULT (1),
        UserId          int            NULL CONSTRAINT FK_Doctor_User REFERENCES sec.AppUser (UserId),   -- login, linked in a later change
        IsActive        bit            NOT NULL CONSTRAINT DF_Doctor_Active DEFAULT (1),
        CreatedAt       datetime2(3)   NOT NULL CONSTRAINT DF_Doctor_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy       varchar(50)    NOT NULL,
        UpdatedAt       datetime2(3)   NULL,
        UpdatedBy       varchar(50)    NULL,
        CONSTRAINT UQ_Doctor_Code UNIQUE (FacilityId, Code),
        CONSTRAINT CK_Doctor_Fees CHECK (NewVisitFee >= 0 AND FollowUpFee >= 0),
        CONSTRAINT CK_Doctor_FollowUp CHECK (FollowUpDays BETWEEN 0 AND 365 AND FreeFollowUps <= 10)
    );
    CREATE INDEX IX_Doctor_Department ON opd.Doctor (DepartmentId, IsActive);
END
GO

IF OBJECT_ID('opd.DoctorSession') IS NULL
BEGIN
    CREATE TABLE opd.DoctorSession (
        SessionId    int IDENTITY(1,1) NOT NULL CONSTRAINT PK_DoctorSession PRIMARY KEY,
        DoctorId     int          NOT NULL CONSTRAINT FK_DoctorSession_Doctor REFERENCES opd.Doctor (DoctorId) ON DELETE CASCADE,
        DayOfWeek    tinyint      NOT NULL,               -- 1 = Monday ... 7 = Sunday
        StartTime    time(0)      NOT NULL,
        EndTime      time(0)      NOT NULL,
        SlotMinutes  smallint     NOT NULL,
        RoomNo       nvarchar(20) NULL,                   -- if different from the doctor's room
        CONSTRAINT CK_DoctorSession_Day CHECK (DayOfWeek BETWEEN 1 AND 7),
        CONSTRAINT CK_DoctorSession_Time CHECK (EndTime > StartTime),
        CONSTRAINT CK_DoctorSession_Slot CHECK (SlotMinutes BETWEEN 5 AND 120)
    );
    CREATE INDEX IX_DoctorSession_Doctor ON opd.DoctorSession (DoctorId, DayOfWeek);
END
GO

IF OBJECT_ID('opd.DoctorLeave') IS NULL
BEGIN
    CREATE TABLE opd.DoctorLeave (
        LeaveId    int IDENTITY(1,1) NOT NULL CONSTRAINT PK_DoctorLeave PRIMARY KEY,
        DoctorId   int           NOT NULL CONSTRAINT FK_DoctorLeave_Doctor REFERENCES opd.Doctor (DoctorId) ON DELETE CASCADE,
        FromDate   date          NOT NULL,
        ToDate     date          NOT NULL,
        Reason     nvarchar(150) NULL,
        CreatedAt  datetime2(3)  NOT NULL CONSTRAINT DF_DoctorLeave_At DEFAULT (sysutcdatetime()),
        CreatedBy  varchar(50)   NOT NULL,
        CONSTRAINT CK_DoctorLeave_Dates CHECK (ToDate >= FromDate)
    );
    CREATE INDEX IX_DoctorLeave_Doctor ON opd.DoctorLeave (DoctorId, FromDate, ToDate);
END
GO

IF OBJECT_ID('opd.Appointment') IS NULL
BEGIN
    CREATE TABLE opd.Appointment (
        AppointmentId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_Appointment PRIMARY KEY,
        FacilityId        int           NOT NULL CONSTRAINT FK_Appointment_Facility REFERENCES core.Facility (FacilityId),
        DoctorId          int           NOT NULL CONSTRAINT FK_Appointment_Doctor REFERENCES opd.Doctor (DoctorId),
        PatientId         bigint        NULL CONSTRAINT FK_Appointment_Patient REFERENCES pat.Patient (PatientId),
        ProvisionalName   nvarchar(120) NULL,             -- caller not yet registered
        ProvisionalMobile varchar(15)   NULL,
        ApptDate          date          NOT NULL,
        StartTime         time(0)       NOT NULL,
        EndTime           time(0)       NOT NULL,
        VisitType         varchar(15)   NOT NULL,
        Source            varchar(10)   NOT NULL,
        Status            varchar(10)   NOT NULL CONSTRAINT DF_Appointment_Status DEFAULT ('BOOKED'),
        Remarks           nvarchar(250) NULL,
        VisitId           bigint        NULL,             -- set on arrival
        CancelReason      nvarchar(150) NULL,
        CancelledAt       datetime2(3)  NULL,
        CancelledBy       varchar(50)   NULL,
        RowVer            rowversion    NOT NULL,
        CreatedAt         datetime2(3)  NOT NULL CONSTRAINT DF_Appointment_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy         varchar(50)   NOT NULL,
        UpdatedAt         datetime2(3)  NULL,
        UpdatedBy         varchar(50)   NULL,
        CONSTRAINT CK_Appointment_Who CHECK (PatientId IS NOT NULL OR (ProvisionalName IS NOT NULL AND ProvisionalMobile IS NOT NULL)),
        CONSTRAINT CK_Appointment_Type CHECK (VisitType IN ('NEW', 'FOLLOWUP', 'FREE_FOLLOWUP')),
        CONSTRAINT CK_Appointment_Source CHECK (Source IN ('DESK', 'PHONE', 'ONLINE', 'REFERRAL')),
        CONSTRAINT CK_Appointment_Status CHECK (Status IN ('BOOKED', 'ARRIVED', 'CANCELLED', 'NOSHOW')),
        CONSTRAINT CK_Appointment_Time CHECK (EndTime > StartTime)
    );
    -- One live booking per slot; cancelled bookings free the slot.
    CREATE UNIQUE INDEX UX_Appointment_Slot ON opd.Appointment (DoctorId, ApptDate, StartTime) WHERE Status IN ('BOOKED', 'ARRIVED', 'NOSHOW');
    CREATE INDEX IX_Appointment_Date ON opd.Appointment (ApptDate, DoctorId) INCLUDE (Status, PatientId);
    CREATE INDEX IX_Appointment_Patient ON opd.Appointment (PatientId, ApptDate);
END
GO

IF OBJECT_ID('opd.Visit') IS NULL
BEGIN
    CREATE TABLE opd.Visit (
        VisitId       bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_Visit PRIMARY KEY,
        VisitNo       varchar(20)   NOT NULL CONSTRAINT UQ_Visit_No UNIQUE,   -- OP + yyMMdd + 5 digits
        FacilityId    int           NOT NULL CONSTRAINT FK_Visit_Facility REFERENCES core.Facility (FacilityId),
        PatientId     bigint        NOT NULL CONSTRAINT FK_Visit_Patient REFERENCES pat.Patient (PatientId),
        DoctorId      int           NOT NULL CONSTRAINT FK_Visit_Doctor REFERENCES opd.Doctor (DoctorId),
        DepartmentId  int           NOT NULL CONSTRAINT FK_Visit_Department REFERENCES core.Department (DepartmentId),
        VisitDate     date          NOT NULL,
        TokenNo       int           NOT NULL,
        VisitType     varchar(15)   NOT NULL,
        Fee           decimal(10,2) NOT NULL,
        AppointmentId bigint        NULL CONSTRAINT FK_Visit_Appointment REFERENCES opd.Appointment (AppointmentId),
        Status        varchar(12)   NOT NULL CONSTRAINT DF_Visit_Status DEFAULT ('WAITING'),
        BillStatus    varchar(10)   NOT NULL CONSTRAINT DF_Visit_BillStatus DEFAULT ('UNBILLED'),
        ArrivedAt     datetime2(3)  NOT NULL CONSTRAINT DF_Visit_ArrivedAt DEFAULT (sysutcdatetime()),
        CalledAt      datetime2(3)  NULL,
        StartedAt     datetime2(3)  NULL,
        CompletedAt   datetime2(3)  NULL,
        CancelReason  nvarchar(150) NULL,
        CreatedBy     varchar(50)   NOT NULL,
        UpdatedAt     datetime2(3)  NULL,
        UpdatedBy     varchar(50)   NULL,
        CONSTRAINT CK_Visit_Type CHECK (VisitType IN ('NEW', 'FOLLOWUP', 'FREE_FOLLOWUP')),
        CONSTRAINT CK_Visit_Status CHECK (Status IN ('WAITING', 'CALLED', 'IN_CONSULT', 'COMPLETED', 'CANCELLED')),
        CONSTRAINT CK_Visit_BillStatus CHECK (BillStatus IN ('UNBILLED', 'BILLED', 'FREE')),
        CONSTRAINT UQ_Visit_Token UNIQUE (DoctorId, VisitDate, TokenNo)
    );
    -- A patient cannot be in the same doctor's queue twice on one day.
    CREATE UNIQUE INDEX UX_Visit_PatientDoctorDay ON opd.Visit (PatientId, DoctorId, VisitDate) WHERE Status <> 'CANCELLED';
    CREATE INDEX IX_Visit_Queue ON opd.Visit (VisitDate, DoctorId, Status) INCLUDE (TokenNo, PatientId);
    CREATE INDEX IX_Visit_PatientHistory ON opd.Visit (PatientId, DoctorId, VisitDate DESC) INCLUDE (VisitType, Status);
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_Appointment_Visit')
    ALTER TABLE opd.Appointment ADD CONSTRAINT FK_Appointment_Visit FOREIGN KEY (VisitId) REFERENCES opd.Visit (VisitId);
GO

IF OBJECT_ID('opd.DailyCounter') IS NULL
    CREATE TABLE opd.DailyCounter (
        FacilityId   int         NOT NULL,
        CounterDate  date        NOT NULL,
        Kind         varchar(10) NOT NULL,     -- VISIT, TOKEN
        ScopeId      int         NOT NULL,     -- doctor for TOKEN, 0 for VISIT
        LastNumber   int         NOT NULL,
        CONSTRAINT PK_DailyCounter PRIMARY KEY (FacilityId, CounterDate, Kind, ScopeId)
    );
GO

/* Next running number for a day, safe when many counters work at once. */
CREATE OR ALTER PROCEDURE opd.usp_NextDailyNumber
    @FacilityId int,
    @CounterDate date,
    @Kind varchar(10),
    @ScopeId int,
    @Number int OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRAN;
        UPDATE opd.DailyCounter WITH (UPDLOCK, HOLDLOCK)
           SET @Number = LastNumber = LastNumber + 1
         WHERE FacilityId = @FacilityId AND CounterDate = @CounterDate AND Kind = @Kind AND ScopeId = @ScopeId;
        IF @@ROWCOUNT = 0
        BEGIN
            SET @Number = 1;
            INSERT opd.DailyCounter (FacilityId, CounterDate, Kind, ScopeId, LastNumber) VALUES (@FacilityId, @CounterDate, @Kind, @ScopeId, 1);
        END
    COMMIT;
END;
GO

/* ---------------- clinical departments for the hospital ---------------- */
DECLARE @fac int = (SELECT FacilityId FROM core.Facility WHERE Code = 'JMCHRC');
IF @fac IS NOT NULL
    MERGE core.Department AS t
    USING (VALUES
        ('GENMED', N'General Medicine'), ('GENSURG', N'General Surgery'), ('ORTHO', N'Orthopaedics'),
        ('OBG', N'Obstetrics and Gynaecology'), ('PAED', N'Paediatrics'), ('CARDIO', N'Cardiology'),
        ('NEURO', N'Neurology'), ('NEPHRO', N'Nephrology'), ('GASTRO', N'Gastroenterology'),
        ('PULMO', N'Respiratory Medicine'), ('ENT', N'ENT'), ('OPHTH', N'Ophthalmology'),
        ('DERMA', N'Dermatology'), ('PSYCH', N'Psychiatry'), ('URO', N'Urology'), ('ONCO', N'Oncology'),
        ('ENDO', N'Endocrinology'), ('DENTAL', N'Dentistry'), ('PMR', N'Physical Medicine and Rehabilitation')
    ) AS s (Code, Name)
    ON t.FacilityId = @fac AND t.Code = s.Code
    WHEN NOT MATCHED THEN INSERT (FacilityId, Code, Name, Kind, CreatedBy) VALUES (@fac, s.Code, s.Name, 'CLINICAL', 'change-004');
GO

/* ---------------- permissions ---------------- */
MERGE sec.Permission AS t
USING (VALUES
    ('opd.book',    'OPD', N'Book appointments and register OPD visits'),
    ('opd.queue',   'OPD', N'Call, start, complete or cancel OPD visits'),
    ('opd.masters', 'OPD', N'Edit departments, doctors and OPD schedules')
) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode
  FROM sec.Role r
  JOIN sec.Permission p ON
       (r.Code = 'ADMIN')
    OR (r.Code = 'FRONT_OFFICE' AND p.PermissionCode IN ('opd.book', 'opd.queue'))
    OR (r.Code IN ('DOCTOR', 'NURSE') AND p.PermissionCode = 'opd.queue')
 WHERE p.PermissionCode LIKE 'opd.%'
   AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO

PRINT 'Change 004 applied.';
