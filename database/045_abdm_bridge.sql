/* =====================================================================
   Change 045: ABDM bridge (callbacks from the ABDM gateway) and Scan and Share at registration counters (M1).
   Run once against the HMIS database after 044. Safe to run again.
   - abdm.Counter: the registration counters. Each has a code that goes into the counter's ABDM QR
     (the "context" ABDM sends back when a patient scans it).
   - abdm.ProfileShare: one row per patient profile shared by scanning a counter QR, with the token number given.
     The desk registers the patient from it (or opens the patient when the ABHA is already registered).
   - abdm.Message: every message to and from the ABDM gateway (HIE-CM), for audit and for the certification tests.
     Aadhaar numbers are never in them; mobile numbers are masked.
   - Permission abdm.manage: ABDM set-up (keys check, bridge URL, counters, message log).
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
IF SCHEMA_ID('abdm') IS NULL EXEC ('CREATE SCHEMA abdm');
GO

IF OBJECT_ID('abdm.Counter') IS NULL
BEGIN
    CREATE TABLE abdm.Counter (
        CounterId   int IDENTITY(1,1) NOT NULL CONSTRAINT PK_AbdmCounter PRIMARY KEY,
        FacilityId  int           NOT NULL CONSTRAINT FK_AbdmCounter_Facility REFERENCES core.Facility (FacilityId),
        Code        varchar(20)   NOT NULL,          -- goes into the counter's QR; letters, digits, - and _
        Name        nvarchar(80)  NOT NULL,          -- e.g. OPD registration counter 1
        IsActive    bit           NOT NULL CONSTRAINT DF_AbdmCounter_Active DEFAULT (1),
        CreatedAt   datetime2(3)  NOT NULL CONSTRAINT DF_AbdmCounter_At DEFAULT (sysutcdatetime()),
        CreatedBy   varchar(50)   NOT NULL,
        CONSTRAINT UQ_AbdmCounter_Code UNIQUE (FacilityId, Code)
    );
END
GO

IF OBJECT_ID('abdm.ProfileShare') IS NULL
BEGIN
    CREATE TABLE abdm.ProfileShare (
        ShareId       bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_AbdmProfileShare PRIMARY KEY,
        FacilityId    int            NOT NULL CONSTRAINT FK_AbdmProfileShare_Facility REFERENCES core.Facility (FacilityId),
        RequestId     varchar(64)    NOT NULL,       -- REQUEST-ID of ABDM's message
        HipId         varchar(50)    NULL,
        CounterCode   varchar(50)    NULL,
        TokenDate     date           NOT NULL,       -- local date the token belongs to
        TokenNo       int            NOT NULL,
        AbhaNumber    varchar(14)    NULL,
        AbhaAddress   varchar(100)   NULL,
        Name          nvarchar(150)  NULL,
        Gender        char(1)        NULL,
        DateOfBirth   date           NULL,
        YearOfBirth   smallint       NULL,
        Mobile        varchar(15)    NULL,
        Address       nvarchar(400)  NULL,
        District      nvarchar(80)   NULL,
        State         nvarchar(80)   NULL,
        Pin           varchar(6)     NULL,
        PatientId     bigint         NULL CONSTRAINT FK_AbdmProfileShare_Patient REFERENCES pat.Patient (PatientId),
        Status        varchar(10)    NOT NULL CONSTRAINT DF_AbdmProfileShare_Status DEFAULT ('WAITING'),   -- WAITING, REGISTERED, DONE, DISMISSED
        ReceivedAt    datetime2(3)   NOT NULL CONSTRAINT DF_AbdmProfileShare_At DEFAULT (sysutcdatetime()),
        AckStatus     varchar(10)    NULL,           -- SENT, FAILED, SIMULATED
        AckError      nvarchar(400)  NULL,
        HandledAt     datetime2(3)   NULL,
        HandledBy     varchar(50)    NULL,
        CONSTRAINT CK_AbdmProfileShare_Status CHECK (Status IN ('WAITING', 'REGISTERED', 'DONE', 'DISMISSED'))
    );
    CREATE INDEX IX_AbdmProfileShare_Day ON abdm.ProfileShare (FacilityId, TokenDate, TokenNo);
    CREATE INDEX IX_AbdmProfileShare_Abha ON abdm.ProfileShare (AbhaAddress, ReceivedAt DESC);
END
GO

IF OBJECT_ID('abdm.Message') IS NULL
BEGIN
    CREATE TABLE abdm.Message (
        MessageId      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_AbdmMessage PRIMARY KEY,
        At             datetime2(3)   NOT NULL CONSTRAINT DF_AbdmMessage_At DEFAULT (sysutcdatetime()),
        Direction      char(3)        NOT NULL,      -- IN (from ABDM to our bridge) or OUT (from us to ABDM)
        Mode           varchar(12)    NOT NULL,      -- Simulator, Sandbox, Production
        Method         varchar(8)     NOT NULL,
        Path           varchar(300)   NOT NULL,
        RequestId      varchar(64)    NULL,
        ResponseTo     varchar(64)    NULL,          -- for a callback: the REQUEST-ID it answers
        HttpStatus     int            NULL,
        Ok             bit            NOT NULL,
        Verified       bit            NULL,          -- IN: the gateway's signature was checked and good
        Body           nvarchar(max)  NULL,          -- masked
        Error          nvarchar(400)  NULL,
        CONSTRAINT CK_AbdmMessage_Dir CHECK (Direction IN ('IN', 'OUT'))
    );
    CREATE INDEX IX_AbdmMessage_At ON abdm.Message (At DESC);
    CREATE INDEX IX_AbdmMessage_Req ON abdm.Message (RequestId);
END
GO

MERGE sec.Permission AS t
USING (VALUES ('abdm.manage', 'ABDM', N'ABDM set-up: check the keys, register the bridge URL, registration counters and their QR codes, message log', 10)) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, 'abdm.manage' FROM sec.Role r
 WHERE r.Code = 'ADMIN' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = 'abdm.manage');
GO

PRINT 'Change 045 (ABDM bridge, Scan and Share) applied.';
GO
