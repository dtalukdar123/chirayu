/* Removes a patient record that was made twice at the emergency desk.
   NOT run by Deploy-HMIS.bat. Open it in SQL Server Management Studio on CHIRAYU and run it yourself.

   Before running:
   1. On the Emergency board, open the duplicate (the one you do NOT want to keep) and use "Cancel registration"
      with the reason "registered twice". This also cancels its doctor visit.
   2. Put its UHID below. Run once with @Confirm = 0: it only checks and lists what would be removed.
   3. Run again with @Confirm = 1 to remove it.

   It refuses if the patient has anything else: a bill, a doctor's note, an order, a lab test, an admission, an appointment,
   another visit, or an emergency visit that is not cancelled. The audit log keeps the record of what was done. */
SET NOCOUNT ON;
DECLARE @Uhid    varchar(20) = 'PUT-THE-UHID-HERE';
DECLARE @Confirm bit = 0;

DECLARE @pid bigint = (SELECT PatientId FROM pat.Patient WHERE Uhid = @Uhid);
IF @pid IS NULL BEGIN RAISERROR('No patient with this UHID.', 16, 1); RETURN; END
IF NOT EXISTS (SELECT 1 FROM pat.Patient WHERE PatientId = @pid AND (Remarks LIKE 'Registered in the emergency%' OR Remarks LIKE 'Unknown patient brought to the emergency%'))
BEGIN RAISERROR('This patient was not registered at the emergency desk. Nothing removed.', 16, 1); RETURN; END
IF EXISTS (SELECT 1 FROM er.Visit WHERE PatientId = @pid AND Status <> 'CANCELLED')
BEGIN RAISERROR('Cancel the emergency registration first (Emergency board > the patient > Cancel registration).', 16, 1); RETURN; END
IF EXISTS (SELECT 1 FROM bill.Bill WHERE PatientId = @pid) BEGIN RAISERROR('The patient has a bill. Nothing removed.', 16, 1); RETURN; END
IF EXISTS (SELECT 1 FROM emr.Encounter WHERE PatientId = @pid) OR EXISTS (SELECT 1 FROM emr.EncounterOrder WHERE PatientId = @pid)
BEGIN RAISERROR('A doctor has written a note or orders for this patient. Nothing removed.', 16, 1); RETURN; END
IF EXISTS (SELECT 1 FROM lab.LabOrder WHERE PatientId = @pid) BEGIN RAISERROR('The patient has lab tests. Nothing removed.', 16, 1); RETURN; END
IF EXISTS (SELECT 1 FROM ipd.Admission WHERE PatientId = @pid) OR EXISTS (SELECT 1 FROM emr.AdmissionAdvice WHERE PatientId = @pid)
BEGIN RAISERROR('The patient has an admission or admission advice. Nothing removed.', 16, 1); RETURN; END
IF EXISTS (SELECT 1 FROM opd.Appointment WHERE PatientId = @pid) BEGIN RAISERROR('The patient has an appointment. Nothing removed.', 16, 1); RETURN; END
IF EXISTS (SELECT 1 FROM opd.Visit WHERE PatientId = @pid AND (Status <> 'CANCELLED' OR VisitId NOT IN (SELECT VisitId FROM er.Visit WHERE PatientId = @pid AND VisitId IS NOT NULL)))
BEGIN RAISERROR('The patient has an OPD visit. Nothing removed.', 16, 1); RETURN; END

SELECT p.Uhid, CONCAT_WS(' ', p.FirstName, p.LastName) AS Name, p.Mobile, p.CreatedAt, p.CreatedBy,
       (SELECT STRING_AGG(ErNo, ', ') FROM er.Visit WHERE PatientId = p.PatientId) AS EmergencyVisits,
       (SELECT COUNT(*) FROM opd.Visit WHERE PatientId = p.PatientId) AS CancelledDoctorVisits
  FROM pat.Patient p WHERE p.PatientId = @pid;

IF @Confirm = 0 BEGIN PRINT 'Checked: this patient can be removed. Set @Confirm = 1 and run again to remove it.'; RETURN; END

BEGIN TRY
    BEGIN TRANSACTION;
    DECLARE @er TABLE (ErVisitId bigint, VisitId bigint NULL);
    INSERT @er SELECT ErVisitId, VisitId FROM er.Visit WHERE PatientId = @pid;
    DELETE er.Event WHERE ErVisitId IN (SELECT ErVisitId FROM @er);
    DELETE er.Visit WHERE ErVisitId IN (SELECT ErVisitId FROM @er);
    DELETE opd.Visit WHERE VisitId IN (SELECT VisitId FROM @er WHERE VisitId IS NOT NULL) AND Status = 'CANCELLED';
    DELETE pat.Patient WHERE PatientId = @pid;            -- payer, contacts and the other patient details go with it
    INSERT audit.ChangeLog (EntityName, EntityKey, Action, Reason, ChangedBy)
    VALUES ('Patient', @Uhid, 'D', 'Duplicate emergency registration removed (tools/er_remove_duplicate_patient.sql)', SUSER_SNAME());
    COMMIT;
    PRINT 'Removed ' + @Uhid + '.';
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK;
    PRINT 'Nothing removed: ' + ERROR_MESSAGE();
END CATCH
