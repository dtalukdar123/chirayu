/* =====================================================================
   Change 038: Studio › Messages (mail, SMS, WhatsApp).
   Run once after 037. Safe to run again.

   - fx.MessageTemplate  the text of a message for one channel (EMAIL, SMS, WHATSAPP) with {{fields}};
                         SMS keeps its DLT template ID, WhatsApp its approved template name and language.
   - fx.MessageRule      when to send:
                           EVENT     on something that happens (patient registered, appointment booked,
                                     appointment reminder N minutes before, OP bill, lab report ready, admission)
                           SCHEDULE  a saved report, daily / weekly / monthly at a time, e-mailed to people
                         Patients get messages only on the channels they ticked at registration.
   - fx.MessageOutbox    every message made: queued, sent, failed (retried), simulated, cancelled or skipped.
                         The API sends from here in the background. Without provider settings in
                         C:\HMIS\config\appsettings.Production.json (section Messaging) a channel is SIMULATED:
                         the message is kept here but nothing leaves the hospital.
   - Permission fx.messages.manage   "Manage messages and schedules" (ADMIN to start with)
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID('fx.MessageTemplate') IS NULL
BEGIN
    CREATE TABLE fx.MessageTemplate (
        TemplateId     int IDENTITY(1,1) NOT NULL CONSTRAINT PK_FxMessageTemplate PRIMARY KEY,
        Code           varchar(20)    NOT NULL CONSTRAINT UQ_FxMessageTemplate_Code UNIQUE,   -- M0001
        Name           nvarchar(100)  NOT NULL CONSTRAINT UQ_FxMessageTemplate_Name UNIQUE,
        Channel        varchar(10)    NOT NULL CONSTRAINT CK_FxMessageTemplate_Channel CHECK (Channel IN ('EMAIL', 'SMS', 'WHATSAPP')),
        EventCode      varchar(30)    NULL,             -- the event whose fields it uses (NULL: scheduled report)
        Subject        nvarchar(200)  NULL,             -- e-mail
        Body           nvarchar(2000) NOT NULL,
        DltTemplateId  varchar(40)    NULL,             -- SMS (TRAI DLT)
        WaTemplate     varchar(100)   NULL,             -- WhatsApp approved template name
        WaLanguage     varchar(10)    NULL,             -- e.g. en, hi
        IsActive       bit            NOT NULL CONSTRAINT DF_FxMessageTemplate_Active DEFAULT (1),
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_FxMessageTemplate_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL,
        UpdatedAt      datetime2(3)   NULL,
        UpdatedBy      varchar(50)    NULL
    );
END
GO

IF OBJECT_ID('fx.MessageRule') IS NULL
BEGIN
    CREATE TABLE fx.MessageRule (
        RuleId         int IDENTITY(1,1) NOT NULL CONSTRAINT PK_FxMessageRule PRIMARY KEY,
        Name           nvarchar(100)  NOT NULL CONSTRAINT UQ_FxMessageRule_Name UNIQUE,
        Kind           varchar(10)    NOT NULL CONSTRAINT CK_FxMessageRule_Kind CHECK (Kind IN ('EVENT', 'SCHEDULE')),
        EventCode      varchar(30)    NULL,
        LeadMinutes    int            NULL,             -- reminders: how long before
        TemplateId     int            NOT NULL CONSTRAINT FK_FxMessageRule_Template REFERENCES fx.MessageTemplate (TemplateId),
        Recipient      varchar(10)    NOT NULL CONSTRAINT DF_FxMessageRule_Recipient DEFAULT ('PATIENT')
                           CONSTRAINT CK_FxMessageRule_Recipient CHECK (Recipient IN ('PATIENT', 'FIXED')),
        FixedTo        varchar(1000)  NULL,             -- e-mail addresses or mobile numbers, comma-separated
        ReportCode     varchar(20)    NULL,             -- SCHEDULE
        RangeKey       varchar(20)    NULL,             -- SCHEDULE: yesterday, last7, mtd, lastMonth ...
        Frequency      varchar(10)    NULL CONSTRAINT CK_FxMessageRule_Freq CHECK (Frequency IN ('DAILY', 'WEEKLY', 'MONTHLY')),
        AtTime         time(0)        NULL,             -- hospital time
        WeekDay        tinyint        NULL,             -- 1 = Monday
        MonthDay       tinyint        NULL,             -- 1 to 28
        FacilityId     int            NULL,             -- NULL: every unit
        Owner          varchar(50)    NOT NULL,         -- scheduled reports run with this user's roles
        IsActive       bit            NOT NULL CONSTRAINT DF_FxMessageRule_Active DEFAULT (1),
        LastId         bigint         NULL,             -- events: the last record looked at
        LastAt         datetime2(3)   NULL,
        NextRunAt      datetime2(3)   NULL,             -- schedules: UTC
        LastRunAt      datetime2(3)   NULL,
        LastResult     nvarchar(300)  NULL,
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_FxMessageRule_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL,
        UpdatedAt      datetime2(3)   NULL,
        UpdatedBy      varchar(50)    NULL
    );
END
GO

IF OBJECT_ID('fx.MessageOutbox') IS NULL
BEGIN
    CREATE TABLE fx.MessageOutbox (
        MessageId      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_FxMessageOutbox PRIMARY KEY,
        RuleId         int            NULL,
        TemplateId     int            NULL,
        Channel        varchar(10)    NOT NULL,
        ToAddress      varchar(200)   NOT NULL,
        PatientId      bigint         NULL,
        Subject        nvarchar(300)  NULL,
        Body           nvarchar(max)  NOT NULL,
        HtmlBody       nvarchar(max)  NULL,
        Params         nvarchar(max)  NULL,             -- WhatsApp template parameters (JSON array)
        Attachment     varbinary(max) NULL,
        AttachmentName nvarchar(200)  NULL,
        DedupeKey      varchar(100)   NULL,
        Status         varchar(10)    NOT NULL CONSTRAINT DF_FxMessageOutbox_Status DEFAULT ('QUEUED')
                           CONSTRAINT CK_FxMessageOutbox_Status CHECK (Status IN ('QUEUED', 'SENDING', 'SENT', 'FAILED', 'SIMULATED', 'CANCELLED', 'SKIPPED')),
        Attempts       int            NOT NULL CONSTRAINT DF_FxMessageOutbox_Attempts DEFAULT (0),
        NextTryAt      datetime2(3)   NOT NULL CONSTRAINT DF_FxMessageOutbox_Next DEFAULT (sysutcdatetime()),
        LastError      nvarchar(1000) NULL,
        ProviderRef    varchar(200)   NULL,
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_FxMessageOutbox_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL,
        SentAt         datetime2(3)   NULL
    );
    CREATE INDEX IX_FxMessageOutbox_Queue ON fx.MessageOutbox (Status, NextTryAt);
    CREATE INDEX IX_FxMessageOutbox_Created ON fx.MessageOutbox (CreatedAt DESC);
    -- one message per rule, record and recipient
    CREATE UNIQUE INDEX UX_FxMessageOutbox_Dedupe ON fx.MessageOutbox (RuleId, DedupeKey) WHERE DedupeKey IS NOT NULL;
END
GO

MERGE sec.Permission AS t
USING (VALUES ('fx.messages.manage', 'STUDIO', N'Manage messages and schedules')) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, 'fx.messages.manage' FROM sec.Role r
 WHERE r.Code = 'ADMIN' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = 'fx.messages.manage');
GO

PRINT 'Change 038 (messages: templates, rules, outbox) applied.';
GO
