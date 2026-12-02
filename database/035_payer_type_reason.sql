/* =====================================================================
   Change 035: default reason for free-care payer types.
   Run once after 034. Safe to run again.

   - core.PayerType + DefaultReason   filled in at registration when a free-care type is chosen;
                                      staff can change it for the patient.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

IF COL_LENGTH('core.PayerType', 'DefaultReason') IS NULL
    ALTER TABLE core.PayerType ADD DefaultReason nvarchar(200) NULL;
GO

PRINT 'Change 035 (default reason for payer types) applied.';
GO
