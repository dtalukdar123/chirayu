/* =====================================================================
   Change 076: User log.
   - sec.LoginAudit now records the kind of event (sign-in, sign-out, password change, unit switch),
     the unit / location and the browser and device used.
   - Masters › User log shows, for any dates and any user: sign-ins (including failed ones and why),
     sign-outs, password changes and unit switches, and the changes each user made (from audit.ChangeLog).
   Run after 075. Safe to run again.
   ===================================================================== */
IF COL_LENGTH('sec.LoginAudit', 'Event') IS NULL
    ALTER TABLE sec.LoginAudit ADD
        Event       varchar(12)    NULL,   -- SIGN_IN, SIGN_OUT, TIMED_OUT, PASSWORD, UNIT (NULL: sign-in before change 076)
        FacilityId  int            NULL,
        UserAgent   nvarchar(300)  NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_LoginAudit_At')
    CREATE INDEX IX_LoginAudit_At ON sec.LoginAudit (At DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ChangeLog_By')
    CREATE INDEX IX_ChangeLog_By ON audit.ChangeLog (ChangedBy, ChangedAt DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ChangeLog_At')
    CREATE INDEX IX_ChangeLog_At ON audit.ChangeLog (ChangedAt DESC);
GO
PRINT 'Change 076 done: user log.';
GO
