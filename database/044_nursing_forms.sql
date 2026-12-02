/* =====================================================================
   Change 044: Nursing e-forms for NABH (6th edition), switched on or off per unit.
   Run once against the HMIS database after 043. Safe to run again.
   - The forms themselves (fields, scores, risk bands, due rules) are defined in frontend/assets/nursing-forms.json,
     which the API embeds: the server checks and scores every entry from it, the screens draw the forms from it.
   - nur.FormSetting: one row per unit and form: on or off, and the time limit in hours (due after admission, or
     every N hours). The API fills missing rows from the defaults when it starts. Change it on Nursing > NABH forms set-up.
   - nur.FormEntry: one filled form (JSON answers, score, risk). A form that runs over time (restraint, transfusion,
     post-op, care plan) stays OPEN while rows are added, then is closed. nur.FormEntryHistory keeps every earlier version.
   - Permission nur.manage: switch forms on or off and set time limits.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID('nur.FormSetting') IS NULL
    CREATE TABLE nur.FormSetting (
        FacilityId        int           NOT NULL CONSTRAINT FK_NurFormSetting_Facility REFERENCES core.Facility (FacilityId),
        FormCode          varchar(20)   NOT NULL,
        IsEnabled         bit           NOT NULL,
        Due               varchar(10)   NOT NULL,        -- admission, every, event (copied from the definition)
        Hours             smallint      NULL,            -- due within N hours of admission, or every N hours
        CountersignPerm   varchar(30)   NULL,            -- copied from the definition, for the task boards
        CountersignHours  smallint      NULL,
        UpdatedAt         datetime2(3)  NOT NULL CONSTRAINT DF_NurFormSetting_At DEFAULT (sysutcdatetime()),
        UpdatedBy         varchar(50)   NOT NULL,
        CONSTRAINT PK_NurFormSetting PRIMARY KEY (FacilityId, FormCode),
        CONSTRAINT CK_NurFormSetting_Due CHECK (Due IN ('admission', 'every', 'event')),
        CONSTRAINT CK_NurFormSetting_Hours CHECK (Hours IS NULL OR Hours BETWEEN 1 AND 720)
    );
GO

IF OBJECT_ID('nur.FormEntry') IS NULL
BEGIN
    CREATE TABLE nur.FormEntry (
        EntryId           bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_NurFormEntry PRIMARY KEY,
        FacilityId        int            NOT NULL CONSTRAINT FK_NurFormEntry_Facility REFERENCES core.Facility (FacilityId),
        AdmissionId       bigint         NOT NULL CONSTRAINT FK_NurFormEntry_Admission REFERENCES ipd.Admission (AdmissionId),
        FormCode          varchar(20)    NOT NULL,
        Data              nvarchar(max)  NOT NULL,
        Score             smallint       NULL,
        Risk              varchar(10)    NULL,
        Status            varchar(6)     NOT NULL,       -- OPEN (rows still being added) or FINAL
        At                datetime2(3)   NOT NULL CONSTRAINT DF_NurFormEntry_At DEFAULT (sysutcdatetime()),
        By_               varchar(50)    NOT NULL,
        UpdatedAt         datetime2(3)   NULL,
        UpdatedBy         varchar(50)    NULL,
        ClosedAt          datetime2(3)   NULL,
        ClosedBy          varchar(50)    NULL,
        CountersignedAt   datetime2(3)   NULL,
        CountersignedBy   varchar(50)    NULL,
        StruckAt          datetime2(3)   NULL,
        StruckBy          varchar(50)    NULL,
        StruckReason      nvarchar(200)  NULL,
        RowVer            rowversion     NOT NULL,
        CONSTRAINT CK_NurFormEntry_Status CHECK (Status IN ('OPEN', 'FINAL')),
        CONSTRAINT CK_NurFormEntry_Data CHECK (ISJSON(Data) = 1)
    );
    CREATE INDEX IX_NurFormEntry_Adm ON nur.FormEntry (AdmissionId, FormCode, At DESC);
    CREATE INDEX IX_NurFormEntry_Sign ON nur.FormEntry (FacilityId, CountersignedAt) INCLUDE (FormCode, At);
END
GO

IF OBJECT_ID('nur.FormEntryHistory') IS NULL
    CREATE TABLE nur.FormEntryHistory (
        HistoryId   bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_NurFormEntryHistory PRIMARY KEY,
        EntryId     bigint         NOT NULL CONSTRAINT FK_NurFormEntryHistory_Entry REFERENCES nur.FormEntry (EntryId),
        Data        nvarchar(max)  NOT NULL,
        Score       smallint       NULL,
        Risk        varchar(10)    NULL,
        ChangedAt   datetime2(3)   NOT NULL CONSTRAINT DF_NurFormEntryHistory_At DEFAULT (sysutcdatetime()),
        ChangedBy   varchar(50)    NOT NULL
    );
GO

MERGE sec.Permission AS t
USING (VALUES ('nur.manage', 'NUR', N'Switch nursing forms on or off for NABH and set their time limits', 30)) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, 'nur.manage' FROM sec.Role r
 WHERE r.Code IN ('ADMIN', 'NURSE_INCHARGE')
   AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = 'nur.manage');
GO

PRINT 'Change 044 (Nursing e-forms for NABH) applied.';
GO
