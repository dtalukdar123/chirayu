/* =====================================================================
   Change 026: beds directly in a ward, without rooms (open wards, e.g. a 30-bed general ward).
   Run once against the HMIS database after 025. Safe to run again.

   - ipd.Room.IsOpenBay: each ward can have one "open ward" area that holds the beds standing in the ward itself.
     It is made by the system when the first such bed is added, never shown as a room, and its beds are coded
     WARD-BED (e.g. GW1-01) instead of WARD-ROOM-BED (e.g. DLX-201-A). A ward can have open beds and rooms together.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF COL_LENGTH('ipd.Room', 'IsOpenBay') IS NULL
    ALTER TABLE ipd.Room ADD IsOpenBay bit NOT NULL CONSTRAINT DF_IpdRoom_OpenBay DEFAULT (0);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_IpdRoom_OpenBay')
    CREATE UNIQUE INDEX UX_IpdRoom_OpenBay ON ipd.Room (WardId) WHERE IsOpenBay = 1;   -- one open area per ward
GO

PRINT 'Change 026 done: beds directly in a ward (open wards).';
GO
