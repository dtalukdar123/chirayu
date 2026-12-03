/* =====================================================================
   Change 047: how a ward holds its beds.
     OPEN  - open ward: Building > Floor > Ward > Beds (no rooms shown)
     ROOMS - rooms:     Building > Floor > Ward > Room > Beds (private, semi-private)
   Existing wards: ROOMS where beds are in use in a room, else OPEN.
   ===================================================================== */
SET NOCOUNT ON;
GO
IF COL_LENGTH('ipd.Ward', 'BedLayout') IS NULL
    ALTER TABLE ipd.Ward ADD BedLayout varchar(10) NOT NULL CONSTRAINT DF_IpdWard_BedLayout DEFAULT ('OPEN')
        CONSTRAINT CK_IpdWard_BedLayout CHECK (BedLayout IN ('OPEN', 'ROOMS'));
GO
UPDATE w SET BedLayout = 'ROOMS'
FROM ipd.Ward w
WHERE w.BedLayout = 'OPEN'
  AND EXISTS (SELECT 1 FROM ipd.Room r JOIN ipd.Bed b ON b.RoomId = r.RoomId
              WHERE r.WardId = w.WardId AND r.IsOpenBay = 0 AND r.IsActive = 1 AND b.Status <> 'INACTIVE');
PRINT CONCAT('Change 047 (ward bed layout) applied. Wards with rooms: ', @@ROWCOUNT, '.');
GO
