/* =====================================================================
   Change 046: every unit has a kind.
   Units with no kind (UnitType empty) get HOSPITAL for a main unit and
   COLLECTION for one that sits under another, as the unit screen suggests.
   ===================================================================== */
SET NOCOUNT ON;
GO
UPDATE core.Facility SET UnitType = CASE WHEN ParentFacilityId IS NULL THEN 'HOSPITAL' ELSE 'COLLECTION' END
WHERE UnitType IS NULL OR LTRIM(RTRIM(UnitType)) = '';
PRINT CONCAT('Change 046 (unit kinds) applied. Units updated: ', @@ROWCOUNT, '.');
GO
