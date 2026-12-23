/* =====================================================================
   084: HRMS — computer based test (CBT), as in the JMCHRC recruitment portal.
   - Exams with a question bank (MCQ and psychometric scale items), an optional blueprint (sections drawn from the exam's
     bank or the common pool, a subject-specific section matched to the candidate's department, Part 1 / Part 2), negative
     marking, attempts, passing percentage and the least-shown questions served first.
   - Exam mapping: which exam a candidate takes (position type, department, sub-department, designation, experience band).
   - Candidates take the exam on exam.html: by a personal link from HR, or on exam day at the lab by typing their
     application number on an exam's own link (or the common link) while it is switched on and a session is running.
   - Exam-day desk: call letters, attendance, live monitor (reset an attempt, re-open Part 2), login locks.
   - Results and analysis (ranks, sections, answer sheets, question analysis) and the psychometric review.
   ===================================================================== */

IF OBJECT_ID('hr.CbtExam') IS NULL
BEGIN
    CREATE TABLE hr.CbtExam (
        ExamId             int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrCbtExam PRIMARY KEY,
        FacilityId         int            NOT NULL CONSTRAINT FK_HrCbtExam_Facility REFERENCES core.Facility (FacilityId),
        Code               varchar(30)    NOT NULL CONSTRAINT UQ_HrCbtExam_Code UNIQUE,     -- in the exam's own link
        Name               nvarchar(150)  NOT NULL,
        Description        nvarchar(2000) NULL,
        DurationMinutes    int            NOT NULL,
        PassingPct         decimal(5,2)   NOT NULL,
        MaxAttempts        int            NOT NULL CONSTRAINT DF_HrCbtExam_Att DEFAULT (1),
        QuestionCount      int            NOT NULL CONSTRAINT DF_HrCbtExam_Qc DEFAULT (0),   -- without a blueprint: 0 = all questions
        RandomizeQuestions bit            NOT NULL CONSTRAINT DF_HrCbtExam_Rq DEFAULT (1),
        RandomizeOptions   bit            NOT NULL CONSTRAINT DF_HrCbtExam_Ro DEFAULT (1),
        NegativeMarking    bit            NOT NULL CONSTRAINT DF_HrCbtExam_Neg DEFAULT (1),
        NegativeFactor     decimal(4,2)   NOT NULL CONSTRAINT DF_HrCbtExam_NegF DEFAULT (1),  -- a wrong answer loses factor × the question's marks
        Part2Minutes       int            NOT NULL CONSTRAINT DF_HrCbtExam_P2 DEFAULT (30),
        Blueprint          nvarchar(max)  NULL,                                               -- JSON sections
        Instructions       nvarchar(2000) NULL,
        LinkOpen           bit            NOT NULL CONSTRAINT DF_HrCbtExam_Link DEFAULT (0),
        IsActive           bit            NOT NULL CONSTRAINT DF_HrCbtExam_Active DEFAULT (1),
        CreatedBy          varchar(50)    NOT NULL,
        CreatedAt          datetime2(3)   NOT NULL CONSTRAINT DF_HrCbtExam_At DEFAULT (sysutcdatetime()),
        UpdatedBy          varchar(50)    NULL,
        UpdatedAt          datetime2(3)   NULL,
        CONSTRAINT CK_HrCbtExam_Nums CHECK (DurationMinutes BETWEEN 1 AND 600 AND PassingPct BETWEEN 0 AND 100 AND MaxAttempts BETWEEN 1 AND 10 AND QuestionCount >= 0)
    );
END
GO
IF OBJECT_ID('hr.CbtQuestion') IS NULL
BEGIN
    CREATE TABLE hr.CbtQuestion (
        QuestionId     int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrCbtQuestion PRIMARY KEY,
        FacilityId     int            NOT NULL CONSTRAINT FK_HrCbtQuestion_Facility REFERENCES core.Facility (FacilityId),
        ExamId         int            NULL CONSTRAINT FK_HrCbtQuestion_Exam REFERENCES hr.CbtExam (ExamId),   -- NULL = the common pool
        RefCode        varchar(40)    NULL,           -- the Question ID of an imported file (to update it by a later import)
        Category       nvarchar(100)  NOT NULL CONSTRAINT DF_HrCbtQuestion_Cat DEFAULT (N'General'),
        Difficulty     varchar(10)    NOT NULL CONSTRAINT DF_HrCbtQuestion_Diff DEFAULT ('Easy'),
        QType          varchar(5)     NOT NULL CONSTRAINT DF_HrCbtQuestion_Type DEFAULT ('MCQ') CONSTRAINT CK_HrCbtQuestion_Type CHECK (QType IN ('MCQ', 'SCALE')),
        QuestionText   nvarchar(2000) NOT NULL,
        OptionA        nvarchar(500)  NULL,
        OptionB        nvarchar(500)  NULL,
        OptionC        nvarchar(500)  NULL,
        OptionD        nvarchar(500)  NULL,
        CorrectOption  char(1)        NULL CONSTRAINT CK_HrCbtQuestion_Correct CHECK (CorrectOption IN ('A', 'B', 'C', 'D')),
        Marks          decimal(5,2)   NOT NULL CONSTRAINT DF_HrCbtQuestion_Marks DEFAULT (1),
        ImageUrl       nvarchar(400)  NULL,
        ScaleId        varchar(10)    NULL,           -- RES5 / PID4 for psychometric items
        Facet          nvarchar(80)   NULL,
        Domain         nvarchar(80)   NULL,
        ShownCount     int            NOT NULL CONSTRAINT DF_HrCbtQuestion_Shown DEFAULT (0),   -- the least-shown are served first
        IsActive       bit            NOT NULL CONSTRAINT DF_HrCbtQuestion_Active DEFAULT (1),
        UpdatedBy      varchar(50)    NOT NULL,
        UpdatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_HrCbtQuestion_At DEFAULT (sysutcdatetime()),
        CONSTRAINT CK_HrCbtQuestion_Mcq CHECK (QType = 'SCALE' OR (CorrectOption IS NOT NULL AND OptionA IS NOT NULL AND OptionB IS NOT NULL AND OptionC IS NOT NULL AND OptionD IS NOT NULL)),
        CONSTRAINT CK_HrCbtQuestion_Scale CHECK (QType = 'MCQ' OR ScaleId IN ('RES5', 'PID4'))
    );
    CREATE INDEX IX_HrCbtQuestion_Exam ON hr.CbtQuestion (FacilityId, ExamId, IsActive);
END
GO
IF OBJECT_ID('hr.CbtMapping') IS NULL
BEGIN
    -- which exam a candidate takes; blank conditions fit everything; the most specific fitting mapping wins
    CREATE TABLE hr.CbtMapping (
        MappingId         int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrCbtMapping PRIMARY KEY,
        FacilityId        int           NOT NULL CONSTRAINT FK_HrCbtMapping_Facility REFERENCES core.Facility (FacilityId),
        StaffCategoryCode varchar(20)   NULL,
        DepartmentId      int           NULL CONSTRAINT FK_HrCbtMapping_Dept REFERENCES core.Department (DepartmentId),
        SubDepartment     nvarchar(120) NULL,
        DesignationCode   varchar(20)   NULL,
        MinExperience     decimal(4,1)  NULL,     -- "more than"
        MaxExperience     decimal(4,1)  NULL,     -- "up to and including"
        ExamId            int           NOT NULL CONSTRAINT FK_HrCbtMapping_Exam REFERENCES hr.CbtExam (ExamId),
        CbtRequired       bit           NOT NULL CONSTRAINT DF_HrCbtMapping_Req DEFAULT (1),
        IsActive          bit           NOT NULL CONSTRAINT DF_HrCbtMapping_Active DEFAULT (1),
        UpdatedBy         varchar(50)   NOT NULL,
        UpdatedAt         datetime2(3)  NOT NULL CONSTRAINT DF_HrCbtMapping_At DEFAULT (sysutcdatetime())
    );
END
GO
IF OBJECT_ID('hr.CbtAttempt') IS NULL
BEGIN
    CREATE TABLE hr.CbtAttempt (
        AttemptId        int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrCbtAttempt PRIMARY KEY,
        ApplicationId    int            NOT NULL CONSTRAINT FK_HrCbtAttempt_App REFERENCES hr.Application (ApplicationId),
        ExamId           int            NOT NULL CONSTRAINT FK_HrCbtAttempt_Exam REFERENCES hr.CbtExam (ExamId),
        AttemptNo        int            NOT NULL,
        StartedAt        datetime2(3)   NOT NULL,
        EndedAt          datetime2(3)   NULL,
        DurationMinutes  int            NOT NULL,
        TotalQuestions   int            NOT NULL,
        Attempted        int            NOT NULL CONSTRAINT DF_HrCbtAttempt_Att DEFAULT (0),
        Correct          int            NOT NULL CONSTRAINT DF_HrCbtAttempt_Cor DEFAULT (0),
        Wrong            int            NOT NULL CONSTRAINT DF_HrCbtAttempt_Wr DEFAULT (0),
        Score            decimal(9,2)   NOT NULL CONSTRAINT DF_HrCbtAttempt_Sc DEFAULT (0),
        MaxScore         decimal(9,2)   NOT NULL CONSTRAINT DF_HrCbtAttempt_Max DEFAULT (0),
        Percentage       decimal(5,2)   NOT NULL CONSTRAINT DF_HrCbtAttempt_Pct DEFAULT (0),
        PassingPct       decimal(5,2)   NOT NULL,
        Result           varchar(12)    NULL CONSTRAINT CK_HrCbtAttempt_Result CHECK (Result IN ('CLEARED', 'NOT_CLEARED')),
        Status           varchar(12)    NOT NULL CONSTRAINT CK_HrCbtAttempt_Status CHECK (Status IN ('IN_PROGRESS', 'SUBMITTING', 'COMPLETED', 'VOIDED')),
        Served           nvarchar(max)  NOT NULL,       -- JSON [{id, o}] fixed when the attempt starts
        SavedAnswers     nvarchar(max)  NOT NULL CONSTRAINT DF_HrCbtAttempt_Ans DEFAULT (N'{}'),
        CurrentPart      tinyint        NOT NULL CONSTRAINT DF_HrCbtAttempt_Part DEFAULT (1),
        FocusLost        int            NOT NULL CONSTRAINT DF_HrCbtAttempt_Focus DEFAULT (0),
        Psych            nvarchar(max)  NULL,           -- JSON psychometric scores
        Remarks          nvarchar(500)  NULL,
        PsyStatus        varchar(10)    NULL CONSTRAINT CK_HrCbtAttempt_Psy CHECK (PsyStatus IN ('REVIEWED', 'REOPENED')),
        PsyOutcome       nvarchar(40)   NULL,
        PsyRemarks       nvarchar(1000) NULL,
        PsyBy            varchar(50)    NULL,
        PsyByName        nvarchar(120)  NULL,
        PsyAt            datetime2(3)   NULL,
        UpdatedAt        datetime2(3)   NULL
    );
    CREATE INDEX IX_HrCbtAttempt_App ON hr.CbtAttempt (ApplicationId, ExamId);
    CREATE INDEX IX_HrCbtAttempt_Start ON hr.CbtAttempt (StartedAt);
    -- one open attempt per candidate and exam: a second tab or a double click resumes the same paper
    CREATE UNIQUE INDEX UX_HrCbtAttempt_Open ON hr.CbtAttempt (ApplicationId, ExamId) WHERE Status IN ('IN_PROGRESS', 'SUBMITTING');
END
GO
IF OBJECT_ID('hr.CbtAnswer') IS NULL
BEGIN
    CREATE TABLE hr.CbtAnswer (
        AnswerId    int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrCbtAnswer PRIMARY KEY,
        AttemptId   int           NOT NULL CONSTRAINT FK_HrCbtAnswer_Att REFERENCES hr.CbtAttempt (AttemptId) ON DELETE CASCADE,
        QuestionId  int           NOT NULL CONSTRAINT FK_HrCbtAnswer_Q REFERENCES hr.CbtQuestion (QuestionId),
        Selected    varchar(2)    NOT NULL,
        Correct     char(1)       NULL,
        IsCorrect   bit           NULL,
        Marks       decimal(6,2)  NOT NULL
    );
    CREATE INDEX IX_HrCbtAnswer_Att ON hr.CbtAnswer (AttemptId);
    CREATE INDEX IX_HrCbtAnswer_Q ON hr.CbtAnswer (QuestionId);
END
GO
IF OBJECT_ID('hr.CbtInvitation') IS NULL
BEGIN
    CREATE TABLE hr.CbtInvitation (
        InvitationId  int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrCbtInvitation PRIMARY KEY,
        ApplicationId int           NOT NULL CONSTRAINT FK_HrCbtInvitation_App REFERENCES hr.Application (ApplicationId),
        ExamId        int           NOT NULL CONSTRAINT FK_HrCbtInvitation_Exam REFERENCES hr.CbtExam (ExamId),
        TokenHash     char(43)      NOT NULL CONSTRAINT UQ_HrCbtInvitation_Token UNIQUE,     -- only the hash is kept
        ExpiresAt     datetime2(3)  NOT NULL,
        Status        varchar(10)   NOT NULL CONSTRAINT CK_HrCbtInvitation_Status CHECK (Status IN ('ISSUED', 'STARTED', 'COMPLETED', 'REPLACED', 'REVOKED')),
        Source        varchar(10)   NOT NULL CONSTRAINT CK_HrCbtInvitation_Source CHECK (Source IN ('HR', 'OPEN_LINK')),
        AttemptId     int           NULL,
        CreatedBy     varchar(50)   NOT NULL,
        CreatedAt     datetime2(3)  NOT NULL CONSTRAINT DF_HrCbtInvitation_At DEFAULT (sysutcdatetime()),
        UsedAt        datetime2(3)  NULL
    );
    CREATE INDEX IX_HrCbtInvitation_App ON hr.CbtInvitation (ApplicationId, ExamId, Status);
END
GO
IF OBJECT_ID('hr.CbtSession') IS NULL
BEGIN
    -- on a day with sessions, the open links work only while a session runs, and time is capped at the session's end
    CREATE TABLE hr.CbtSession (
        SessionId   int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrCbtSession PRIMARY KEY,
        FacilityId  int           NOT NULL CONSTRAINT FK_HrCbtSession_Facility REFERENCES core.Facility (FacilityId),
        Name        nvarchar(60)  NOT NULL,
        ExamDate    date          NOT NULL,
        StartTime   time(0)       NOT NULL,     -- India time
        EndTime     time(0)       NOT NULL,
        CreatedBy   varchar(50)   NOT NULL,
        CONSTRAINT CK_HrCbtSession_Times CHECK (EndTime > StartTime)
    );
    CREATE INDEX IX_HrCbtSession_Date ON hr.CbtSession (ExamDate);
END
GO
IF OBJECT_ID('hr.CbtCall') IS NULL
BEGIN
    -- the call letter for a CBT, and attendance on the day:  CALLED → ARRIVED | ABSENT | CANCELLED (undo: back to CALLED)
    CREATE TABLE hr.CbtCall (
        CallId         int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrCbtCall PRIMARY KEY,
        ApplicationId  int            NOT NULL CONSTRAINT FK_HrCbtCall_App REFERENCES hr.Application (ApplicationId),
        ExamId         int            NOT NULL CONSTRAINT FK_HrCbtCall_Exam REFERENCES hr.CbtExam (ExamId),
        ExamDate       date           NOT NULL,
        SessionName    nvarchar(60)   NULL,
        ReportingTime  char(5)        NULL,
        Venue          nvarchar(200)  NULL,
        Remarks        nvarchar(500)  NULL,
        Status         varchar(10)    NOT NULL CONSTRAINT CK_HrCbtCall_Status CHECK (Status IN ('CALLED', 'ARRIVED', 'ABSENT', 'CANCELLED')),
        CalledBy       varchar(50)    NOT NULL,
        CalledAt       datetime2(3)   NOT NULL CONSTRAINT DF_HrCbtCall_At DEFAULT (sysutcdatetime()),
        ArrivedAt      datetime2(3)   NULL,
        MarkedBy       varchar(50)    NULL,
        MarkedAt       datetime2(3)   NULL
    );
    CREATE UNIQUE INDEX UX_HrCbtCall_Pending ON hr.CbtCall (ApplicationId) WHERE Status = 'CALLED';
    CREATE INDEX IX_HrCbtCall_Date ON hr.CbtCall (ExamDate, Status);
END
GO
IF OBJECT_ID('hr.CbtLoginMiss') IS NULL
BEGIN
    -- an application number not found on the open exam link; 25 in 15 minutes pause that internet address
    CREATE TABLE hr.CbtLoginMiss (
        MissId    int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrCbtLoginMiss PRIMARY KEY,
        Ip        varchar(64)   NOT NULL,
        TypedNo   nvarchar(60)  NOT NULL,
        ExamCode  varchar(30)   NULL,
        At        datetime2(3)  NOT NULL CONSTRAINT DF_HrCbtLoginMiss_At DEFAULT (sysutcdatetime()),
        Cleared   bit           NOT NULL CONSTRAINT DF_HrCbtLoginMiss_Clr DEFAULT (0)
    );
    CREATE INDEX IX_HrCbtLoginMiss_Ip ON hr.CbtLoginMiss (Ip, At) INCLUDE (Cleared);
END
GO
IF OBJECT_ID('hr.CbtSetting') IS NULL
BEGIN
    CREATE TABLE hr.CbtSetting (
        Name       varchar(40)   NOT NULL CONSTRAINT PK_HrCbtSetting PRIMARY KEY,
        Value      nvarchar(400) NOT NULL,
        UpdatedBy  varchar(50)   NULL,
        UpdatedAt  datetime2(3)  NULL
    );
    INSERT hr.CbtSetting (Name, Value) VALUES ('COMMON_LINK', '0');
END
GO
IF OBJECT_ID('hr.CbtPsychLog') IS NULL
BEGIN
    CREATE TABLE hr.CbtPsychLog (
        LogId      int IDENTITY(1,1) NOT NULL CONSTRAINT PK_HrCbtPsychLog PRIMARY KEY,
        AttemptId  int            NOT NULL CONSTRAINT FK_HrCbtPsychLog_Att REFERENCES hr.CbtAttempt (AttemptId) ON DELETE CASCADE,
        Action     nvarchar(20)   NOT NULL,     -- Reviewed / Reopened
        Outcome    nvarchar(40)   NULL,
        Remarks    nvarchar(1000) NULL,
        DoneBy     varchar(50)    NOT NULL,
        DoneByName nvarchar(120)  NULL,
        At         datetime2(3)   NOT NULL CONSTRAINT DF_HrCbtPsychLog_At DEFAULT (sysutcdatetime())
    );
END
GO

-- ---------------------------------------------------------------- permissions
MERGE sec.Permission AS t
USING (VALUES
    ('hr.cbt.manage', 'HRMS', N'CBT: exams, question bank, mapping, links, sessions, calls and the exam-day monitor'),
    ('hr.cbt.view',   'HRMS', N'CBT: results and analysis'),
    ('hr.cbt.psych',  'HRMS', N'CBT: psychometric review (sensitive: give only to trained reviewers)')
) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN MATCHED THEN UPDATE SET Name = s.Name
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.Code FROM sec.Role r CROSS JOIN (VALUES ('hr.cbt.manage'), ('hr.cbt.view')) p (Code)
 WHERE r.Code = 'HR' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.Code);
GO
PRINT 'Change 084 done: CBT.';
GO
