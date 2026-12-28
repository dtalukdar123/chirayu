/* Docs only: more rooms and beds (each test admits into its own room), departments and doctors. */
SET NOCOUNT ON;
DECLARE @fac int = (SELECT FacilityId FROM core.Facility WHERE Code = 'JMCHRC');
DECLARE @ward int = (SELECT WardId FROM ipd.Ward WHERE Code = 'CIW');
DECLARE @bt int = (SELECT BedTypeId FROM ipd.BedType WHERE Code = 'BTCI');
DECLARE @r int = 102, @room int;
WHILE @r <= 140
BEGIN
    INSERT ipd.Room (WardId, RoomNo, CreatedBy) VALUES (@ward, CAST(@r AS varchar(10)), 'docs');
    SET @room = SCOPE_IDENTITY();
    INSERT ipd.Bed (FacilityId, RoomId, Label, Code, BedTypeId, CreatedBy)
    VALUES (@fac, @room, 'A', CONCAT('CIW-', @r, '-A'), @bt, 'docs'), (@fac, @room, 'B', CONCAT('CIW-', @r, '-B'), @bt, 'docs'), (@fac, @room, 'C', CONCAT('CIW-', @r, '-C'), @bt, 'docs');
    SET @r += 1;
END
DECLARE @d TABLE (Code varchar(20), Name nvarchar(80), Doc nvarchar(80), DocCode varchar(20));
INSERT @d VALUES ('ORTHO', N'Orthopaedics', N'Dr Rakesh Mathur', 'DR-ORTHO'), ('PAED', N'Paediatrics', N'Dr Neelam Saini', 'DR-PAED'), ('OBG', N'Obstetrics and Gynaecology', N'Dr Kavita Jain', 'DR-OBG'),
                 ('SURG', N'General Surgery', N'Dr Vivek Sharma', 'DR-SURG'), ('CARD', N'Cardiology', N'Dr Anil Choudhary', 'DR-CARD'), ('ENT', N'ENT', N'Dr Pooja Agarwal', 'DR-ENT');
INSERT core.Department (FacilityId, Code, Name, Kind, CreatedBy)
SELECT @fac, d.Code, d.Name, 'CLINICAL', 'docs' FROM @d d WHERE NOT EXISTS (SELECT 1 FROM core.Department x WHERE x.FacilityId = @fac AND x.Code = d.Code);
INSERT opd.Doctor (FacilityId, Code, FullName, DepartmentId, CreatedBy)
SELECT @fac, d.DocCode, d.Doc, x.DepartmentId, 'docs' FROM @d d JOIN core.Department x ON x.FacilityId = @fac AND x.Code = d.Code WHERE NOT EXISTS (SELECT 1 FROM opd.Doctor o WHERE o.Code = d.DocCode);
PRINT 'demo data ready';
