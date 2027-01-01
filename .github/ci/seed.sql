/* CI only: a department and a doctor who sits every day all day, so slots are free at any hour. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @fac int = (SELECT FacilityId FROM core.Facility WHERE Code = 'JMCHRC');
UPDATE sec.AppUser SET MustChangePassword = 0 WHERE Username = 'admin';
IF NOT EXISTS (SELECT 1 FROM core.Department WHERE FacilityId = @fac AND Code = 'CI-MED')
    INSERT core.Department (FacilityId, Code, Name, Kind, CreatedBy) VALUES (@fac, 'CI-MED', N'General Medicine', 'CLINICAL', 'ci');
DECLARE @dep int = (SELECT DepartmentId FROM core.Department WHERE FacilityId = @fac AND Code = 'CI-MED');
IF NOT EXISTS (SELECT 1 FROM opd.Doctor WHERE Code = 'CI-DOC')
    INSERT opd.Doctor (FacilityId, Code, FullName, DepartmentId, CreatedBy) VALUES (@fac, 'CI-DOC', N'Asha Verma', @dep, 'ci');
DECLARE @doc int = (SELECT DoctorId FROM opd.Doctor WHERE Code = 'CI-DOC');
INSERT opd.DoctorSession (DoctorId, DayOfWeek, StartTime, EndTime, SlotMinutes)
SELECT @doc, d, '00:05', '23:55', 5 FROM (VALUES (1), (2), (3), (4), (5), (6), (7)) v(d);
PRINT 'CI seed done';
