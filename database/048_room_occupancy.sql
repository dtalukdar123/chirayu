/* =====================================================================
   Change 048: room occupancy (single / twin / triple sharing ...).
   A room's beds are numbered after the room: 301 for a single room,
   301-A, 301-B for twin sharing. Room numbers are therefore used once
   in the hospital. Existing rooms of 'rooms' wards get the occupancy of
   their beds in use and the new bed numbers, unless the room number is
   used twice (those keep WARD-ROOM-BED until renamed).
   ===================================================================== */
SET NOCOUNT ON;
GO
IF COL_LENGTH('ipd.Room', 'Occupancy') IS NULL
    ALTER TABLE ipd.Room ADD Occupancy tinyint NULL CONSTRAINT CK_IpdRoom_Occupancy CHECK (Occupancy BETWEEN 1 AND 6);
GO
-- Rooms of 'rooms' wards, with a number used only once in their unit.
SELECT r.RoomId, w.FacilityId, r.RoomNo,
       CASE WHEN x.Beds < 1 THEN 1 WHEN x.Beds > 6 THEN 6 ELSE x.Beds END AS Occ
INTO #r
FROM ipd.Room r
JOIN ipd.Ward w ON w.WardId = r.WardId
CROSS APPLY (SELECT COUNT(*) AS Beds FROM ipd.Bed b WHERE b.RoomId = r.RoomId AND b.Status <> 'INACTIVE') x
WHERE w.BedLayout = 'ROOMS' AND r.IsOpenBay = 0 AND r.Occupancy IS NULL
  AND NOT EXISTS (SELECT 1 FROM ipd.Room r2 JOIN ipd.Ward w2 ON w2.WardId = r2.WardId
                  WHERE w2.FacilityId = w.FacilityId AND r2.IsOpenBay = 0 AND r2.RoomNo = r.RoomNo AND r2.RoomId <> r.RoomId);
-- Their new bed numbers.
SELECT b.BedId, b.FacilityId, b.RoomId,
       CASE WHEN r.Occ = 1 AND b.Label = 'A' THEN r.RoomNo ELSE r.RoomNo + '-' + b.Label END AS NewCode
INTO #b
FROM ipd.Bed b JOIN #r r ON r.RoomId = b.RoomId;
-- Leave out a room if one of its new numbers is already a bed number elsewhere.
DELETE r FROM #r r
WHERE EXISTS (SELECT 1 FROM #b n JOIN ipd.Bed o ON o.FacilityId = n.FacilityId AND o.Code = n.NewCode AND o.BedId <> n.BedId
              WHERE n.RoomId = r.RoomId AND NOT EXISTS (SELECT 1 FROM #b m WHERE m.BedId = o.BedId));
UPDATE ro SET Occupancy = r.Occ FROM ipd.Room ro JOIN #r r ON r.RoomId = ro.RoomId;
UPDATE b SET Code = n.NewCode, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = 'change-048'
FROM ipd.Bed b JOIN #b n ON n.BedId = b.BedId JOIN #r r ON r.RoomId = n.RoomId
WHERE b.Code <> n.NewCode;
DECLARE @rooms int = (SELECT COUNT(*) FROM #r);
PRINT CONCAT('Change 048 (room occupancy) applied. Rooms numbered: ', @rooms, '.');
DROP TABLE #b; DROP TABLE #r;
GO
