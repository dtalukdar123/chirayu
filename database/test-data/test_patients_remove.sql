/* =====================================================================
   Removes the test patients made by test_patients.sql (CreatedBy = 'testdata') and the TEST-... organisations.
   Run by hand on the TEST database. It stops without removing anything if a test patient already has
   visits, bills, orders or an admission: those must be removed (or kept) first.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
BEGIN TRY
    BEGIN TRAN;
    DECLARE @ids TABLE (PatientId bigint PRIMARY KEY);
    DECLARE @count int;
    INSERT @ids SELECT PatientId FROM pat.Patient WHERE CreatedBy = 'testdata';
    -- address, ID documents, kin, payer, photo, international details go with the patient (ON DELETE CASCADE)
    DELETE p FROM pat.Patient p JOIN @ids i ON i.PatientId = p.PatientId;
    DELETE core.Payer WHERE Code LIKE 'TEST-%' AND CreatedBy = 'testdata'
       AND NOT EXISTS (SELECT 1 FROM pat.PatientPayer pp WHERE pp.PayerId = core.Payer.PayerId);
    COMMIT;
    SET @count = (SELECT COUNT(*) FROM @ids);
    PRINT CONCAT(@count, ' test patients removed.');
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK;
    PRINT 'Nothing removed: ' + ERROR_MESSAGE();
    PRINT 'Some test patients are already used (visit, bill, order or admission). Remove those records first.';
END CATCH
