/* =====================================================================
   Change 029: ABDM / ABHA at registration (milestone M1, first part).
   Run once against the HMIS database after 028. Safe to run again.

   - pat.Patient.AbhaVerifiedAt / AbhaVerifiedBy: the ABHA number was confirmed with ABDM by OTP (create or verify
     on the registration screen), when and by whom. Cleared when the ABHA number is changed by hand.
   - abdm.CallLog: one row per call to ABDM (or the simulator): what, whether it worked, ABDM's message, who.
     No Aadhaar number, OTP or token is ever written here. Needed to trace failures during ABDM testing.

   Settings (server): section "Abdm" in C:\HMIS\config\appsettings.Production.json, Mode Simulator / Sandbox / Production.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF SCHEMA_ID('abdm') IS NULL EXEC ('CREATE SCHEMA abdm');
GO

IF COL_LENGTH('pat.Patient', 'AbhaVerifiedAt') IS NULL
    ALTER TABLE pat.Patient ADD AbhaVerifiedAt datetime2(3) NULL, AbhaVerifiedBy varchar(50) NULL;
GO

IF OBJECT_ID('abdm.CallLog') IS NULL
    CREATE TABLE abdm.CallLog (
        CallLogId  bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_AbdmCallLog PRIMARY KEY,
        At         datetime2(3)  NOT NULL CONSTRAINT DF_AbdmCallLog_At DEFAULT (SYSUTCDATETIME()),
        Action     varchar(40)   NOT NULL,        -- enrol.aadhaar-otp, login.verify.mobile, profile, card, link ...
        Mode       varchar(12)   NOT NULL,        -- Simulator, Sandbox, Production
        Ok         bit           NOT NULL,
        HttpStatus int           NULL,
        Message    nvarchar(400) NULL,            -- ABDM's message when it refused
        Uhid       varchar(20)   NULL,
        ByUser     varchar(50)   NOT NULL
    );
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AbdmCallLog_At')
    CREATE INDEX IX_AbdmCallLog_At ON abdm.CallLog (At DESC) INCLUDE (Action, Ok);
GO

PRINT 'Change 029 done: ABDM / ABHA at registration.';
GO
