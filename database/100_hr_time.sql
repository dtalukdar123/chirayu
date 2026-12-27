/* Change 100: HRMS part 2 — onboarding and time.
   - Induction checklist: hr.InductionItem (what every new joiner must get or do, by whom, within how many days),
     hr.InductionDone (ticked for an employee).
   - Probation: hr.Employee.ProbationEndDate / ProbationStatus (PROBATION, EXTENDED, CONFIRMED, ENDED) / ConfirmedOn,
     hr.ProbationReview (each decision: confirm, extend by months, end). Employees who joined more than six months ago
     are marked confirmed by this script.
   - Shifts and duty roster: hr.Shift, hr.Roster (an employee's shift or weekly off on a day).
     A day with no roster takes the default shift, and the weekly off day, from hr.TimeSetting.
   - Attendance: hr.Punch (biometric punches, imported from the machine's file or added by HR), hr.PunchImport,
     hr.Attendance (each employee's day, worked out from roster, punches, holidays and leave; HR can correct a day).
   - Holidays and leave: hr.Holiday, hr.LeaveType (days a year, how they are credited, carry forward, limits),
     hr.LeaveOpening (balance brought forward and adjustments, by year), hr.LeaveApplication (LV/26-27/0001).
   Permissions: hr.time.manage (HR), hr.roster (duty roster of one's own department), hr.time.view (see everyone's time). */

IF OBJECT_ID('hr.TimeSetting') IS NULL
    CREATE TABLE hr.TimeSetting (
        FacilityId       int        NOT NULL CONSTRAINT PK_HrTimeSetting PRIMARY KEY CONSTRAINT FK_HrTimeSetting_Facility REFERENCES core.Facility (FacilityId),
        WeeklyOff        tinyint    NOT NULL CONSTRAINT DF_HrTimeSetting_Off DEFAULT (7),     -- 1 Monday … 7 Sunday, 0 none
        DefaultShiftId   int        NULL,
        ProbationMonths  tinyint    NOT NULL CONSTRAINT DF_HrTimeSetting_Prob DEFAULT (6),
        PresentPct       tinyint    NOT NULL CONSTRAINT DF_HrTimeSetting_Present DEFAULT (75), -- of the shift's hours: present
        HalfPct          tinyint    NOT NULL CONSTRAINT DF_HrTimeSetting_Half DEFAULT (40),    -- half day
        UpdatedAt        datetime2(3) NULL,
        UpdatedBy        varchar(50) NULL,
        CONSTRAINT CK_HrTimeSetting CHECK (WeeklyOff <= 7 AND HalfPct < PresentPct AND PresentPct <= 100 AND ProbationMonths BETWEEN 1 AND 24)
    );
GO

IF OBJECT_ID('hr.InductionItem') IS NULL
BEGIN
    CREATE TABLE hr.InductionItem (
        ItemId            int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrInductionItem PRIMARY KEY,
        FacilityId        int            NOT NULL CONSTRAINT FK_HrInductionItem_Facility REFERENCES core.Facility (FacilityId),
        Name              nvarchar(150)  NOT NULL,
        Owner             varchar(10)    NOT NULL CONSTRAINT CK_HrInductionItem_Owner CHECK (Owner IN ('HR', 'IT', 'DEPT', 'ADMIN', 'QUALITY', 'OTHER')),
        DueDays           smallint       NOT NULL CONSTRAINT DF_HrInductionItem_Due DEFAULT (7),
        StaffCategoryCode varchar(20)    NULL,      -- NULL = every new joiner
        SortOrder         int            NOT NULL CONSTRAINT DF_HrInductionItem_Sort DEFAULT (0),
        IsActive          bit            NOT NULL CONSTRAINT DF_HrInductionItem_Active DEFAULT (1),
        CreatedBy         varchar(50)    NOT NULL,
        CONSTRAINT CK_HrInductionItem_Due CHECK (DueDays BETWEEN 0 AND 365)
    );
    CREATE TABLE hr.InductionDone (
        EmployeeId  int            NOT NULL CONSTRAINT FK_HrInductionDone_Employee REFERENCES hr.Employee (EmployeeId),
        ItemId      int            NOT NULL CONSTRAINT FK_HrInductionDone_Item REFERENCES hr.InductionItem (ItemId),
        DoneAt      datetime2(3)   NOT NULL CONSTRAINT DF_HrInductionDone_At DEFAULT (sysutcdatetime()),
        DoneBy      varchar(50)    NOT NULL,
        Note        nvarchar(200)  NULL,
        CONSTRAINT PK_HrInductionDone PRIMARY KEY (EmployeeId, ItemId)
    );
END
GO

IF COL_LENGTH('hr.Employee', 'ProbationStatus') IS NULL
    ALTER TABLE hr.Employee ADD ProbationEndDate date NULL, ProbationStatus varchar(10) NULL, ConfirmedOn date NULL;
GO
IF OBJECT_ID('hr.CK_Employee_Probation') IS NULL
    ALTER TABLE hr.Employee ADD CONSTRAINT CK_Employee_Probation CHECK (ProbationStatus IS NULL OR ProbationStatus IN ('PROBATION', 'EXTENDED', 'CONFIRMED', 'ENDED'));
GO
-- employees already past six months are taken as confirmed; the rest are on probation from their joining date
UPDATE hr.Employee SET ProbationStatus = 'CONFIRMED'
 WHERE ProbationStatus IS NULL AND (DateOfJoining IS NULL OR DateOfJoining < DATEADD(MONTH, -6, CAST(SYSUTCDATETIME() AS date)));
GO

IF OBJECT_ID('hr.ProbationReview') IS NULL
    CREATE TABLE hr.ProbationReview (
        ReviewId      int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrProbationReview PRIMARY KEY,
        EmployeeId    int            NOT NULL CONSTRAINT FK_HrProbationReview_Employee REFERENCES hr.Employee (EmployeeId),
        Decision      varchar(8)     NOT NULL CONSTRAINT CK_HrProbationReview_Decision CHECK (Decision IN ('CONFIRM', 'EXTEND', 'END')),
        ExtendMonths  tinyint        NULL,
        EndDateBefore date           NULL,
        EndDateAfter  date           NULL,
        Rating        tinyint        NULL CONSTRAINT CK_HrProbationReview_Rating CHECK (Rating BETWEEN 1 AND 5),
        Remarks       nvarchar(500)  NOT NULL,
        EffectiveOn   date           NOT NULL,
        DecidedAt     datetime2(3)   NOT NULL CONSTRAINT DF_HrProbationReview_At DEFAULT (sysutcdatetime()),
        DecidedBy     varchar(50)    NOT NULL
    );
GO

IF OBJECT_ID('hr.Shift') IS NULL
BEGIN
    CREATE TABLE hr.Shift (
        ShiftId       int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrShift PRIMARY KEY,
        FacilityId    int            NOT NULL CONSTRAINT FK_HrShift_Facility REFERENCES core.Facility (FacilityId),
        Code          varchar(6)     NOT NULL,
        Name          nvarchar(60)   NOT NULL,
        StartTime     time(0)        NOT NULL,
        EndTime       time(0)        NOT NULL,     -- earlier than the start = ends the next day
        BreakMinutes  smallint       NOT NULL CONSTRAINT DF_HrShift_Break DEFAULT (0),
        GraceMinutes  smallint       NOT NULL CONSTRAINT DF_HrShift_Grace DEFAULT (10),
        Color         varchar(7)     NULL,
        IsActive      bit            NOT NULL CONSTRAINT DF_HrShift_Active DEFAULT (1),
        CreatedBy     varchar(50)    NOT NULL,
        CONSTRAINT UQ_HrShift_Code UNIQUE (FacilityId, Code),
        CONSTRAINT CK_HrShift CHECK (StartTime <> EndTime AND BreakMinutes BETWEEN 0 AND 240 AND GraceMinutes BETWEEN 0 AND 120)
    );
    CREATE TABLE hr.Roster (
        EmployeeId  int            NOT NULL CONSTRAINT FK_HrRoster_Employee REFERENCES hr.Employee (EmployeeId),
        DutyDate    date           NOT NULL,
        ShiftId     int            NULL CONSTRAINT FK_HrRoster_Shift REFERENCES hr.Shift (ShiftId),   -- NULL = weekly off
        UpdatedAt   datetime2(3)   NOT NULL CONSTRAINT DF_HrRoster_At DEFAULT (sysutcdatetime()),
        UpdatedBy   varchar(50)    NOT NULL,
        CONSTRAINT PK_HrRoster PRIMARY KEY (EmployeeId, DutyDate)
    );
END
GO

IF OBJECT_ID('hr.Punch') IS NULL
BEGIN
    CREATE TABLE hr.PunchImport (
        ImportId       int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrPunchImport PRIMARY KEY,
        FacilityId     int            NOT NULL CONSTRAINT FK_HrPunchImport_Facility REFERENCES core.Facility (FacilityId),
        FileName       nvarchar(200)  NULL,
        TotalRows      int            NOT NULL,
        Added          int            NOT NULL,
        Duplicates     int            NOT NULL,
        Unmatched      int            NOT NULL,
        Unreadable     int            NOT NULL,
        UnmatchedCodes nvarchar(500)  NULL,
        FirstAt        datetime2(0)   NULL,
        LastAt         datetime2(0)   NULL,
        ImportedAt     datetime2(3)   NOT NULL CONSTRAINT DF_HrPunchImport_At DEFAULT (sysutcdatetime()),
        ImportedBy     varchar(50)    NOT NULL
    );
    CREATE TABLE hr.Punch (
        PunchId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrPunch PRIMARY KEY,
        FacilityId  int            NOT NULL CONSTRAINT FK_HrPunch_Facility REFERENCES core.Facility (FacilityId),
        EmployeeId  int            NOT NULL CONSTRAINT FK_HrPunch_Employee REFERENCES hr.Employee (EmployeeId),
        PunchAt     datetime2(0)   NOT NULL,      -- the machine's local time
        Device      nvarchar(40)   NULL,
        Source      varchar(6)     NOT NULL CONSTRAINT CK_HrPunch_Source CHECK (Source IN ('IMPORT', 'MANUAL')),
        ImportId    int            NULL CONSTRAINT FK_HrPunch_Import REFERENCES hr.PunchImport (ImportId),
        CreatedBy   varchar(50)    NOT NULL,
        CONSTRAINT UQ_HrPunch UNIQUE (EmployeeId, PunchAt)
    );
END
GO

IF OBJECT_ID('hr.Holiday') IS NULL
    CREATE TABLE hr.Holiday (
        HolidayId    int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrHoliday PRIMARY KEY,
        FacilityId   int            NOT NULL CONSTRAINT FK_HrHoliday_Facility REFERENCES core.Facility (FacilityId),
        HolidayDate  date           NOT NULL,
        Name         nvarchar(80)   NOT NULL,
        Kind         varchar(10)    NOT NULL CONSTRAINT CK_HrHoliday_Kind CHECK (Kind IN ('NATIONAL', 'FESTIVAL', 'OPTIONAL')),
        CreatedBy    varchar(50)    NOT NULL,
        CONSTRAINT UQ_HrHoliday UNIQUE (FacilityId, HolidayDate)
    );
GO

IF OBJECT_ID('hr.LeaveType') IS NULL
BEGIN
    CREATE TABLE hr.LeaveType (
        LeaveTypeId      int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrLeaveType PRIMARY KEY,
        FacilityId       int            NOT NULL CONSTRAINT FK_HrLeaveType_Facility REFERENCES core.Facility (FacilityId),
        Code             varchar(6)     NOT NULL,
        Name             nvarchar(60)   NOT NULL,
        DaysPerYear      decimal(5,1)   NOT NULL CONSTRAINT DF_HrLeaveType_Days DEFAULT (0),
        Accrual          varchar(8)     NOT NULL CONSTRAINT CK_HrLeaveType_Accrual CHECK (Accrual IN ('YEARLY', 'MONTHLY', 'FIXED', 'NONE')),
        CarryForwardMax  decimal(5,1)   NULL,
        MaxAtOnce        decimal(5,1)   NULL,
        NoticeDays       tinyint        NULL,
        HalfDay          bit            NOT NULL CONSTRAINT DF_HrLeaveType_Half DEFAULT (1),
        Paid             bit            NOT NULL CONSTRAINT DF_HrLeaveType_Paid DEFAULT (1),
        NeedsBalance     bit            NOT NULL CONSTRAINT DF_HrLeaveType_Balance DEFAULT (1),
        CountsOffDays    bit            NOT NULL CONSTRAINT DF_HrLeaveType_OffDays DEFAULT (0),   -- holidays and weekly offs inside the leave count as leave
        GenderCode       varchar(20)    NULL,
        SortOrder        int            NOT NULL CONSTRAINT DF_HrLeaveType_Sort DEFAULT (0),
        IsActive         bit            NOT NULL CONSTRAINT DF_HrLeaveType_Active DEFAULT (1),
        CreatedBy        varchar(50)    NOT NULL,
        CONSTRAINT UQ_HrLeaveType_Code UNIQUE (FacilityId, Code),
        CONSTRAINT CK_HrLeaveType_Days CHECK (DaysPerYear >= 0 AND DaysPerYear <= 366)
    );
    CREATE TABLE hr.LeaveOpening (
        EmployeeId   int            NOT NULL CONSTRAINT FK_HrLeaveOpening_Employee REFERENCES hr.Employee (EmployeeId),
        LeaveTypeId  int            NOT NULL CONSTRAINT FK_HrLeaveOpening_Type REFERENCES hr.LeaveType (LeaveTypeId),
        LeaveYear    smallint       NOT NULL,
        Opening      decimal(6,1)   NOT NULL CONSTRAINT DF_HrLeaveOpening_Opening DEFAULT (0),
        Adjust       decimal(6,1)   NOT NULL CONSTRAINT DF_HrLeaveOpening_Adjust DEFAULT (0),
        Note         nvarchar(200)  NULL,
        UpdatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_HrLeaveOpening_At DEFAULT (sysutcdatetime()),
        UpdatedBy    varchar(50)    NOT NULL,
        CONSTRAINT PK_HrLeaveOpening PRIMARY KEY (EmployeeId, LeaveTypeId, LeaveYear)
    );
    CREATE TABLE hr.LeaveApplication (
        LeaveId             int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrLeaveApplication PRIMARY KEY,
        LeaveNo             varchar(30)    NOT NULL CONSTRAINT UQ_HrLeaveApplication_No UNIQUE,
        FacilityId          int            NOT NULL CONSTRAINT FK_HrLeaveApplication_Facility REFERENCES core.Facility (FacilityId),
        EmployeeId          int            NOT NULL CONSTRAINT FK_HrLeaveApplication_Employee REFERENCES hr.Employee (EmployeeId),
        LeaveTypeId         int            NOT NULL CONSTRAINT FK_HrLeaveApplication_Type REFERENCES hr.LeaveType (LeaveTypeId),
        FromDate            date           NOT NULL,
        ToDate              date           NOT NULL,
        HalfDay             varchar(6)     NULL CONSTRAINT CK_HrLeaveApplication_Half CHECK (HalfDay IS NULL OR HalfDay IN ('FIRST', 'SECOND')),
        Days                decimal(5,1)   NOT NULL,
        Reason              nvarchar(300)  NOT NULL,
        Contact             varchar(15)    NULL,
        Status              varchar(10)    NOT NULL CONSTRAINT DF_HrLeaveApplication_Status DEFAULT ('PENDING')
                            CONSTRAINT CK_HrLeaveApplication_Status CHECK (Status IN ('PENDING', 'APPROVED', 'REJECTED', 'CANCELLED')),
        ApproverEmployeeId  int            NULL CONSTRAINT FK_HrLeaveApplication_Approver REFERENCES hr.Employee (EmployeeId),
        AppliedAt           datetime2(3)   NOT NULL CONSTRAINT DF_HrLeaveApplication_At DEFAULT (sysutcdatetime()),
        AppliedBy           varchar(50)    NOT NULL,
        DecidedAt           datetime2(3)   NULL,
        DecidedBy           varchar(50)    NULL,
        DecisionNote        nvarchar(300)  NULL,
        CancelledAt         datetime2(3)   NULL,
        CancelledBy         varchar(50)    NULL,
        CancelReason        nvarchar(300)  NULL,
        CONSTRAINT CK_HrLeaveApplication_Dates CHECK (ToDate >= FromDate AND Days > 0)
    );
    CREATE INDEX IX_HrLeaveApplication_Employee ON hr.LeaveApplication (EmployeeId, FromDate) INCLUDE (Status, LeaveTypeId, Days, ToDate);
    CREATE INDEX IX_HrLeaveApplication_Approver ON hr.LeaveApplication (ApproverEmployeeId, Status);
END
GO

IF OBJECT_ID('hr.Attendance') IS NULL
    CREATE TABLE hr.Attendance (
        EmployeeId     int            NOT NULL CONSTRAINT FK_HrAttendance_Employee REFERENCES hr.Employee (EmployeeId),
        WorkDate       date           NOT NULL,
        ShiftId        int            NULL CONSTRAINT FK_HrAttendance_Shift REFERENCES hr.Shift (ShiftId),
        InAt           datetime2(0)   NULL,
        OutAt          datetime2(0)   NULL,
        WorkedMinutes  smallint       NOT NULL CONSTRAINT DF_HrAttendance_Worked DEFAULT (0),
        LateMinutes    smallint       NOT NULL CONSTRAINT DF_HrAttendance_Late DEFAULT (0),
        EarlyMinutes   smallint       NOT NULL CONSTRAINT DF_HrAttendance_Early DEFAULT (0),
        Status         varchar(8)     NOT NULL CONSTRAINT CK_HrAttendance_Status CHECK (Status IN ('PRESENT', 'HALF', 'ABSENT', 'OFF', 'HOLIDAY', 'LEAVE', 'MISSING')),
        LeaveId        int            NULL CONSTRAINT FK_HrAttendance_Leave REFERENCES hr.LeaveApplication (LeaveId),
        IsManual       bit            NOT NULL CONSTRAINT DF_HrAttendance_Manual DEFAULT (0),
        Remarks        nvarchar(200)  NULL,
        ProcessedAt    datetime2(3)   NOT NULL CONSTRAINT DF_HrAttendance_At DEFAULT (sysutcdatetime()),
        UpdatedBy      varchar(50)    NOT NULL,
        CONSTRAINT PK_HrAttendance PRIMARY KEY (EmployeeId, WorkDate)
    );
GO

/* ---- starting set-up for every location: shifts, leave types, induction checklist */
INSERT hr.Shift (FacilityId, Code, Name, StartTime, EndTime, BreakMinutes, GraceMinutes, Color, CreatedBy)
SELECT f.FacilityId, s.Code, s.Name, s.St, s.En, s.Br, 10, s.Col, 'change-100'
  FROM core.Facility f CROSS JOIN (VALUES
    ('SH001', N'General',  '09:00', '17:00', 30, '#2a78d6'),
    ('SH002', N'Morning',  '08:00', '14:00', 0,  '#1baf7a'),
    ('SH003', N'Evening',  '14:00', '20:00', 0,  '#eda100'),
    ('SH004', N'Night',    '20:00', '08:00', 30, '#6250d6')) s (Code, Name, St, En, Br, Col)
 WHERE NOT EXISTS (SELECT 1 FROM hr.Shift x WHERE x.FacilityId = f.FacilityId);
INSERT hr.TimeSetting (FacilityId, DefaultShiftId)
SELECT f.FacilityId, (SELECT ShiftId FROM hr.Shift s WHERE s.FacilityId = f.FacilityId AND s.Code = 'SH001') FROM core.Facility f
 WHERE NOT EXISTS (SELECT 1 FROM hr.TimeSetting x WHERE x.FacilityId = f.FacilityId);
INSERT hr.LeaveType (FacilityId, Code, Name, DaysPerYear, Accrual, CarryForwardMax, MaxAtOnce, NoticeDays, HalfDay, Paid, NeedsBalance, CountsOffDays, GenderCode, SortOrder, CreatedBy)
SELECT f.FacilityId, s.Code, s.Name, s.Days, s.Acc, s.Carry, s.MaxOnce, s.Notice, s.Half, s.Paid, s.Bal, s.OffDays, s.Gen, s.Sort, 'change-100'
  FROM core.Facility f CROSS JOIN (VALUES
    ('CL',  N'Casual leave',       12,  'YEARLY',  NULL, 3,    NULL, 1, 1, 1, 0, NULL, 10),
    ('SL',  N'Sick leave',         12,  'YEARLY',  36,   NULL, NULL, 1, 1, 1, 0, NULL, 20),
    ('EL',  N'Earned leave',       18,  'MONTHLY', 45,   NULL, 7,    0, 1, 1, 0, NULL, 30),
    ('ML',  N'Maternity leave',    182, 'FIXED',   NULL, NULL, NULL, 0, 1, 1, 1, 'F',  40),
    ('CO',  N'Compensatory off',   0,   'NONE',    NULL, 2,    NULL, 1, 1, 1, 0, NULL, 50),
    ('LWP', N'Leave without pay',  0,   'NONE',    NULL, NULL, NULL, 1, 0, 0, 0, NULL, 60)) s (Code, Name, Days, Acc, Carry, MaxOnce, Notice, Half, Paid, Bal, OffDays, Gen, Sort)
 WHERE NOT EXISTS (SELECT 1 FROM hr.LeaveType x WHERE x.FacilityId = f.FacilityId);
INSERT hr.InductionItem (FacilityId, Name, Owner, DueDays, StaffCategoryCode, SortOrder, CreatedBy)
SELECT f.FacilityId, s.Name, s.Owner, s.Due, s.Cat, s.Sort, 'change-100'
  FROM core.Facility f CROSS JOIN (VALUES
    (N'Joining documents and bank details for salary', 'HR', 1, NULL, 10),
    (N'Photo identity card issued', 'ADMIN', 3, NULL, 20),
    (N'Uniform and locker', 'ADMIN', 3, NULL, 30),
    (N'HMIS login and e-mail', 'IT', 1, NULL, 40),
    (N'Biometric attendance enrolment', 'IT', 1, NULL, 50),
    (N'PF and ESI nomination forms', 'HR', 15, NULL, 60),
    (N'Hospital orientation (mission, policies, departments)', 'HR', 7, NULL, 70),
    (N'Fire safety and emergency codes training', 'QUALITY', 15, NULL, 80),
    (N'Infection control and hand hygiene training', 'QUALITY', 15, NULL, 90),
    (N'Basic life support (BLS) training', 'QUALITY', 30, 'NURSING', 100),
    (N'Department induction by the head of department', 'DEPT', 7, NULL, 110),
    (N'Code of conduct and HR policy handbook signed', 'HR', 7, NULL, 120)) s (Name, Owner, Due, Cat, Sort)
 WHERE NOT EXISTS (SELECT 1 FROM hr.InductionItem x WHERE x.FacilityId = f.FacilityId);
GO

MERGE sec.Permission AS t
USING (VALUES
    ('hr.time.manage', 'HR', N'HR time office: induction, probation, shifts, rosters, attendance, holidays and leave for everyone', 200),
    ('hr.roster',      'HR', N'Make the duty roster of my own department',                                                      210),
    ('hr.time.view',   'HR', N'See everyone''s attendance, rosters and leave (no changes)',                                    220)
) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);
GO
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode FROM sec.Role r JOIN sec.Permission p ON
       (r.Code = 'ADMIN' AND p.PermissionCode IN ('hr.time.manage', 'hr.roster', 'hr.time.view'))
    OR (p.PermissionCode IN ('hr.time.manage', 'hr.time.view') AND EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = 'hr.hiring.manage'))
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO

PRINT 'Change 100 done: induction, probation, shifts and rosters, attendance, holidays and leave.';
