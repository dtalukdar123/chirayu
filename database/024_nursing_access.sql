/* =====================================================================
   Change 024: which nursing stations a login works in, set from the user's side.
   Run once against the HMIS database after 023. Safe to run again.

   - A login can work in several nursing stations (ipd.NursingStationUser, from change 023):
     set them on Masters and Access > Users, or staff by staff on each nursing station.
   - ipd.UserNursingAccess.AllStations: float nurses, supervisors and the nursing superintendent
     work in every nursing station of the units they are given, including ones added later.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID('ipd.UserNursingAccess') IS NULL
    CREATE TABLE ipd.UserNursingAccess (
        UserId       int           NOT NULL CONSTRAINT PK_IpdUserNursingAccess PRIMARY KEY
                                   CONSTRAINT FK_IpdUserNursingAccess_User REFERENCES sec.AppUser (UserId),
        AllStations  bit           NOT NULL CONSTRAINT DF_IpdUserNursingAccess_All DEFAULT (0),
        UpdatedAt    datetime2(3)  NOT NULL CONSTRAINT DF_IpdUserNursingAccess_At DEFAULT (sysutcdatetime()),
        UpdatedBy    varchar(50)   NOT NULL
    );
GO

PRINT 'Change 024 done: nursing stations of each login (and "all nursing stations").';
GO
