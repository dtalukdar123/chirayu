/* =====================================================================
   Change 023: in-patient masters. Where every bed is, what kind it is, and who looks after it.
   Run once against the HMIS database after 022. Safe to run again.

   Building › Floor › Ward › Room › Bed, per unit (core.Facility):
   - ipd.Building, ipd.Floor        floors are chosen from a list (level -3 to 150), never typed
   - ipd.NursingStation             the wards it covers, its staff (ipd.NursingStationUser), phone, ward store (scm.Store)
   - ipd.BedType                    the billing class of a bed: ward class (rate category of the service master),
                                    whether it counts in the census, critical care, "only at admission" (transit),
                                    minimum advance; ipd.BedTypeCharge = the services charged daily / once
   - ipd.Ward                       floor, category, gender and age policy, nursing station, default bed type;
                                    ipd.WardDepartment = the departments that admit there (one primary)
   - ipd.Room                       room number in the ward, isolation, facilities
   - ipd.Bed                        code made from ward + room + bed (e.g. MW1-101-A), bed type, status
                                    (active, under maintenance, blocked, inactive), equipment, cradle of a mother's bed
   Prices are never stored on a bed or bed type: they come from the charge services (ward-class rates and tariffs).
   Lists: WARD_CATEGORY, ROOM_FACILITY, BED_EQUIPMENT; SERVICE_GROUP gains BED.
   Starting data: bed charge services, eleven bed types, and a "Main block" with its ground floor, for each unit.
   Permission ipd.masters (Administrator).
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF SCHEMA_ID('ipd') IS NULL EXEC ('CREATE SCHEMA ipd');
GO

/* ---------------- buildings and floors */
IF OBJECT_ID('ipd.Building') IS NULL
    CREATE TABLE ipd.Building (
        BuildingId   int IDENTITY(1,1) NOT NULL CONSTRAINT PK_IpdBuilding PRIMARY KEY,
        FacilityId   int            NOT NULL CONSTRAINT FK_IpdBuilding_Facility REFERENCES core.Facility (FacilityId),
        Code         varchar(10)    NOT NULL,                  -- BLD01, made by the system
        Name         nvarchar(80)   NOT NULL,                  -- e.g. Main block, Mother and child block
        SortOrder    int            NOT NULL CONSTRAINT DF_IpdBuilding_Sort DEFAULT (100),
        IsActive     bit            NOT NULL CONSTRAINT DF_IpdBuilding_Active DEFAULT (1),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_IpdBuilding_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        UpdatedAt    datetime2(3)   NULL,
        UpdatedBy    varchar(50)    NULL,
        CONSTRAINT UQ_IpdBuilding_Code UNIQUE (FacilityId, Code),
        CONSTRAINT UQ_IpdBuilding_Name UNIQUE (FacilityId, Name)
    );
GO
IF OBJECT_ID('ipd.Floor') IS NULL
    CREATE TABLE ipd.Floor (
        FloorId      int IDENTITY(1,1) NOT NULL CONSTRAINT PK_IpdFloor PRIMARY KEY,
        BuildingId   int            NOT NULL CONSTRAINT FK_IpdFloor_Building REFERENCES ipd.Building (BuildingId),
        LevelNo      smallint       NOT NULL CONSTRAINT CK_IpdFloor_Level CHECK (LevelNo BETWEEN -3 AND 150),   -- 0 = ground, -1 = basement 1
        Name         nvarchar(60)   NOT NULL,                  -- "Ground floor", "1st floor" (made from the level; can be changed)
        IsActive     bit            NOT NULL CONSTRAINT DF_IpdFloor_Active DEFAULT (1),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_IpdFloor_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        UpdatedAt    datetime2(3)   NULL,
        UpdatedBy    varchar(50)    NULL,
        CONSTRAINT UQ_IpdFloor_Level UNIQUE (BuildingId, LevelNo)
    );
GO

/* ---------------- nursing stations */
IF OBJECT_ID('ipd.NursingStation') IS NULL
    CREATE TABLE ipd.NursingStation (
        NursingStationId int IDENTITY(1,1) NOT NULL CONSTRAINT PK_IpdNursingStation PRIMARY KEY,
        FacilityId       int            NOT NULL CONSTRAINT FK_IpdNs_Facility REFERENCES core.Facility (FacilityId),
        Code             varchar(10)    NOT NULL,              -- NS001, made by the system
        Name             nvarchar(80)   NOT NULL,
        FloorId          int            NULL CONSTRAINT FK_IpdNs_Floor REFERENCES ipd.Floor (FloorId),
        Phone            varchar(20)    NULL,                  -- extension or mobile
        InchargeUserId   int            NULL CONSTRAINT FK_IpdNs_Incharge REFERENCES sec.AppUser (UserId),
        StoreId          int            NULL CONSTRAINT FK_IpdNs_Store REFERENCES scm.Store (StoreId),   -- the ward store it indents for
        IsActive         bit            NOT NULL CONSTRAINT DF_IpdNs_Active DEFAULT (1),
        CreatedAt        datetime2(3)   NOT NULL CONSTRAINT DF_IpdNs_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy        varchar(50)    NOT NULL,
        UpdatedAt        datetime2(3)   NULL,
        UpdatedBy        varchar(50)    NULL,
        CONSTRAINT UQ_IpdNs_Code UNIQUE (FacilityId, Code),
        CONSTRAINT UQ_IpdNs_Name UNIQUE (FacilityId, Name)
    );
GO
IF OBJECT_ID('ipd.NursingStationUser') IS NULL
    CREATE TABLE ipd.NursingStationUser (
        NursingStationId int NOT NULL CONSTRAINT FK_IpdNsUser_Ns REFERENCES ipd.NursingStation (NursingStationId) ON DELETE CASCADE,
        UserId           int NOT NULL CONSTRAINT FK_IpdNsUser_User REFERENCES sec.AppUser (UserId),
        CONSTRAINT PK_IpdNsUser PRIMARY KEY (NursingStationId, UserId)
    );
GO

/* ---------------- bed types (billing classes) and their charges */
IF OBJECT_ID('ipd.BedType') IS NULL
    CREATE TABLE ipd.BedType (
        BedTypeId       int IDENTITY(1,1) NOT NULL CONSTRAINT PK_IpdBedType PRIMARY KEY,
        FacilityId      int            NOT NULL CONSTRAINT FK_IpdBedType_Facility REFERENCES core.Facility (FacilityId),
        Code            varchar(10)    NOT NULL,               -- BT01, made by the system
        Name            nvarchar(80)   NOT NULL,               -- e.g. General ward bed, Private room, ICU bed
        WardClassCode   varchar(20)    NOT NULL,               -- WARD_CLASS: picks the ward-class rate of every service for the patient
        CountsInCensus  bit            NOT NULL CONSTRAINT DF_IpdBedType_Census DEFAULT (1),     -- in-patient bed (occupancy); off for day care, dialysis chairs, trolleys
        IsCritical      bit            NOT NULL CONSTRAINT DF_IpdBedType_Critical DEFAULT (0),   -- ICU / HDU / NICU / PICU
        IsTransit       bit            NOT NULL CONSTRAINT DF_IpdBedType_Transit DEFAULT (0),    -- only given at admission (e.g. ER observation), never a transfer target
        MinimumAdvance  decimal(12,2)  NULL,                   -- deposit asked for at admission
        Description     nvarchar(300)  NULL,
        SortOrder       int            NOT NULL CONSTRAINT DF_IpdBedType_Sort DEFAULT (100),
        IsActive        bit            NOT NULL CONSTRAINT DF_IpdBedType_Active DEFAULT (1),
        CreatedAt       datetime2(3)   NOT NULL CONSTRAINT DF_IpdBedType_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy       varchar(50)    NOT NULL,
        UpdatedAt       datetime2(3)   NULL,
        UpdatedBy       varchar(50)    NULL,
        CONSTRAINT UQ_IpdBedType_Code UNIQUE (FacilityId, Code),
        CONSTRAINT UQ_IpdBedType_Name UNIQUE (FacilityId, Name),
        CONSTRAINT CK_IpdBedType_Advance CHECK (MinimumAdvance IS NULL OR MinimumAdvance >= 0)
    );
GO
IF OBJECT_ID('ipd.BedTypeCharge') IS NULL
    CREATE TABLE ipd.BedTypeCharge (
        BedTypeId   int          NOT NULL CONSTRAINT FK_IpdBtc_BedType REFERENCES ipd.BedType (BedTypeId) ON DELETE CASCADE,
        ServiceId   int          NOT NULL CONSTRAINT FK_IpdBtc_Service REFERENCES bill.Service (ServiceId),
        ChargeWhen  varchar(10)  NOT NULL CONSTRAINT CK_IpdBtc_When CHECK (ChargeWhen IN ('DAILY', 'ONCE')),   -- every bed-day, or once at admission
        SortOrder   int          NOT NULL CONSTRAINT DF_IpdBtc_Sort DEFAULT (100),
        CONSTRAINT PK_IpdBedTypeCharge PRIMARY KEY (BedTypeId, ServiceId)
    );
GO

/* ---------------- wards */
IF OBJECT_ID('ipd.Ward') IS NULL
    CREATE TABLE ipd.Ward (
        WardId            int IDENTITY(1,1) NOT NULL CONSTRAINT PK_IpdWard PRIMARY KEY,
        FacilityId        int            NOT NULL CONSTRAINT FK_IpdWard_Facility REFERENCES core.Facility (FacilityId),
        Code              varchar(6)     NOT NULL,             -- short code typed once, e.g. MW1, ICU2; starts every bed code
        Name              nvarchar(80)   NOT NULL,
        FloorId           int            NOT NULL CONSTRAINT FK_IpdWard_Floor REFERENCES ipd.Floor (FloorId),
        CategoryCode      varchar(20)    NOT NULL,             -- WARD_CATEGORY
        GenderPolicy      varchar(10)    NOT NULL CONSTRAINT DF_IpdWard_Gender DEFAULT ('ANY'),   -- ANY, MALE, FEMALE
        AgeGroup          varchar(10)    NOT NULL CONSTRAINT DF_IpdWard_Age DEFAULT ('ALL'),      -- ALL, ADULT, CHILD, NEONATE
        NursingStationId  int            NULL CONSTRAINT FK_IpdWard_Ns REFERENCES ipd.NursingStation (NursingStationId),
        DefaultBedTypeId  int            NULL CONSTRAINT FK_IpdWard_BedType REFERENCES ipd.BedType (BedTypeId),
        Phone             varchar(20)    NULL,
        Remarks           nvarchar(300)  NULL,
        SortOrder         int            NOT NULL CONSTRAINT DF_IpdWard_Sort DEFAULT (100),
        IsActive          bit            NOT NULL CONSTRAINT DF_IpdWard_Active DEFAULT (1),
        CreatedAt         datetime2(3)   NOT NULL CONSTRAINT DF_IpdWard_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy         varchar(50)    NOT NULL,
        UpdatedAt         datetime2(3)   NULL,
        UpdatedBy         varchar(50)    NULL,
        CONSTRAINT UQ_IpdWard_Code UNIQUE (FacilityId, Code),
        CONSTRAINT UQ_IpdWard_Name UNIQUE (FacilityId, Name),
        CONSTRAINT CK_IpdWard_Policy CHECK (GenderPolicy IN ('ANY', 'MALE', 'FEMALE') AND AgeGroup IN ('ALL', 'ADULT', 'CHILD', 'NEONATE'))
    );
GO
IF OBJECT_ID('ipd.WardDepartment') IS NULL
    CREATE TABLE ipd.WardDepartment (
        WardId        int NOT NULL CONSTRAINT FK_IpdWardDept_Ward REFERENCES ipd.Ward (WardId) ON DELETE CASCADE,
        DepartmentId  int NOT NULL CONSTRAINT FK_IpdWardDept_Dept REFERENCES core.Department (DepartmentId),
        IsPrimary     bit NOT NULL CONSTRAINT DF_IpdWardDept_Primary DEFAULT (0),
        CONSTRAINT PK_IpdWardDepartment PRIMARY KEY (WardId, DepartmentId)
    );
GO

/* ---------------- rooms and beds */
IF OBJECT_ID('ipd.Room') IS NULL
    CREATE TABLE ipd.Room (
        RoomId       int IDENTITY(1,1) NOT NULL CONSTRAINT PK_IpdRoom PRIMARY KEY,
        WardId       int            NOT NULL CONSTRAINT FK_IpdRoom_Ward REFERENCES ipd.Ward (WardId),
        RoomNo       varchar(8)     NOT NULL,                  -- as painted on the door, e.g. 101, B12
        IsIsolation  bit            NOT NULL CONSTRAINT DF_IpdRoom_Isolation DEFAULT (0),
        Facilities   varchar(300)   NULL,                      -- ROOM_FACILITY codes, comma-separated
        Remarks      nvarchar(200)  NULL,
        SortOrder    int            NOT NULL CONSTRAINT DF_IpdRoom_Sort DEFAULT (100),
        IsActive     bit            NOT NULL CONSTRAINT DF_IpdRoom_Active DEFAULT (1),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_IpdRoom_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        UpdatedAt    datetime2(3)   NULL,
        UpdatedBy    varchar(50)    NULL,
        CONSTRAINT UQ_IpdRoom_No UNIQUE (WardId, RoomNo)
    );
GO
IF OBJECT_ID('ipd.Bed') IS NULL
    CREATE TABLE ipd.Bed (
        BedId         int IDENTITY(1,1) NOT NULL CONSTRAINT PK_IpdBed PRIMARY KEY,
        FacilityId    int            NOT NULL CONSTRAINT FK_IpdBed_Facility REFERENCES core.Facility (FacilityId),
        RoomId        int            NOT NULL CONSTRAINT FK_IpdBed_Room REFERENCES ipd.Room (RoomId),
        Label         varchar(4)     NOT NULL,                 -- bed in the room: A, B, C … or 1, 2, 3
        Code          varchar(20)    NOT NULL,                 -- ward code - room - label, e.g. MW1-101-A (made by the system)
        BedTypeId     int            NOT NULL CONSTRAINT FK_IpdBed_BedType REFERENCES ipd.BedType (BedTypeId),
        Status        varchar(12)    NOT NULL CONSTRAINT DF_IpdBed_Status DEFAULT ('ACTIVE'),   -- ACTIVE, MAINTENANCE, BLOCKED, INACTIVE (occupancy comes from admissions)
        StatusReason  nvarchar(200)  NULL,
        StatusTill    date           NULL,
        ParentBedId   int            NULL CONSTRAINT FK_IpdBed_Parent REFERENCES ipd.Bed (BedId),   -- a cradle next to the mother's bed
        Equipment     varchar(200)   NULL,                     -- BED_EQUIPMENT codes, comma-separated
        DeviceNo      varchar(40)    NULL,                     -- bedside monitor / contact-free sensor id
        SortOrder     int            NOT NULL CONSTRAINT DF_IpdBed_Sort DEFAULT (100),
        CreatedAt     datetime2(3)   NOT NULL CONSTRAINT DF_IpdBed_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy     varchar(50)    NOT NULL,
        UpdatedAt     datetime2(3)   NULL,
        UpdatedBy     varchar(50)    NULL,
        CONSTRAINT UQ_IpdBed_Code UNIQUE (FacilityId, Code),
        CONSTRAINT UQ_IpdBed_Label UNIQUE (RoomId, Label),
        CONSTRAINT CK_IpdBed_Status CHECK (Status IN ('ACTIVE', 'MAINTENANCE', 'BLOCKED', 'INACTIVE'))
    );
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_IpdBed_Room') CREATE INDEX IX_IpdBed_Room ON ipd.Bed (RoomId, SortOrder);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_IpdWard_Floor') CREATE INDEX IX_IpdWard_Floor ON ipd.Ward (FloorId);
GO

/* ---------------- lists */
MERGE core.LookupType AS t
USING (VALUES ('WARD_CATEGORY', N'Ward categories'), ('ROOM_FACILITY', N'Room facilities'), ('BED_EQUIPMENT', N'Bedside equipment')) AS s (TypeCode, Name)
ON t.TypeCode = s.TypeCode
WHEN NOT MATCHED THEN INSERT (TypeCode, Name, IsSystem) VALUES (s.TypeCode, s.Name, 1);

MERGE core.LookupValue AS t
USING (VALUES
    ('WARD_CATEGORY', 'GENERAL', N'General ward', 10), ('WARD_CATEGORY', 'SEMI_PVT', N'Semi-private ward', 20), ('WARD_CATEGORY', 'PRIVATE', N'Private rooms', 30),
    ('WARD_CATEGORY', 'ICU', N'ICU', 40), ('WARD_CATEGORY', 'HDU', N'HDU / step-down', 50), ('WARD_CATEGORY', 'CCU', N'Cardiac care unit (CCU)', 60),
    ('WARD_CATEGORY', 'NICU', N'NICU', 70), ('WARD_CATEGORY', 'PICU', N'PICU', 80), ('WARD_CATEGORY', 'LABOUR', N'Labour and delivery', 90),
    ('WARD_CATEGORY', 'POSTOP', N'Post-operative / recovery', 100), ('WARD_CATEGORY', 'DAYCARE', N'Day care', 110), ('WARD_CATEGORY', 'DIALYSIS', N'Dialysis', 120),
    ('WARD_CATEGORY', 'ER', N'Emergency / casualty', 130), ('WARD_CATEGORY', 'ISOLATION', N'Isolation', 140), ('WARD_CATEGORY', 'BURNS', N'Burns unit', 150),
    ('ROOM_FACILITY', 'AC', N'Air conditioning', 10), ('ROOM_FACILITY', 'TOILET', N'Attached toilet', 20), ('ROOM_FACILITY', 'TV', N'Television', 30),
    ('ROOM_FACILITY', 'FRIDGE', N'Refrigerator', 40), ('ROOM_FACILITY', 'ATTENDANT', N'Attendant bed / sofa', 50), ('ROOM_FACILITY', 'WIFI', N'Wi-Fi', 60),
    ('ROOM_FACILITY', 'PHONE', N'Telephone', 70), ('ROOM_FACILITY', 'CALLBELL', N'Nurse call bell', 80), ('ROOM_FACILITY', 'OXYGEN', N'Piped oxygen', 90),
    ('ROOM_FACILITY', 'SUCTION', N'Piped suction', 100), ('ROOM_FACILITY', 'NEGPRES', N'Negative pressure (isolation)', 110),
    ('BED_EQUIPMENT', 'OXYGEN', N'Oxygen point', 10), ('BED_EQUIPMENT', 'SUCTION', N'Suction point', 20), ('BED_EQUIPMENT', 'MONITOR', N'Multi-parameter monitor', 30),
    ('BED_EQUIPMENT', 'VENTILATOR', N'Ventilator', 40), ('BED_EQUIPMENT', 'INFUSION', N'Infusion / syringe pump', 50), ('BED_EQUIPMENT', 'MOTORISED', N'Motorised (Fowler) bed', 60),
    ('BED_EQUIPMENT', 'WARMER', N'Radiant warmer', 70), ('BED_EQUIPMENT', 'INCUBATOR', N'Incubator', 80), ('BED_EQUIPMENT', 'PHOTOTHERAPY', N'Phototherapy unit', 90),
    ('SERVICE_GROUP', 'BED', N'Bed, room and nursing charges', 130)
) AS s (TypeCode, Code, Name, SortOrder)
ON t.TypeCode = s.TypeCode AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, CreatedBy) VALUES (s.TypeCode, s.Code, s.Name, s.SortOrder, 'change-023');
GO

/* ---------------- permission */
MERGE sec.Permission AS t
USING (VALUES ('ipd.masters', 'IPD', N'Set up buildings, wards, rooms, beds, bed types and nursing stations', 10)) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode FROM sec.Role r JOIN sec.Permission p ON r.Code = 'ADMIN' AND p.ModuleCode = 'IPD'
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO

/* ---------------- starting data, for every unit that has none yet */
DECLARE @fac int;
DECLARE units CURSOR LOCAL FAST_FORWARD FOR SELECT FacilityId FROM core.Facility ORDER BY FacilityId;
OPEN units;
FETCH NEXT FROM units INTO @fac;
WHILE @@FETCH_STATUS = 0
BEGIN
    -- Charge services, priced later by ward class in the service master (Bed, room and nursing charges).
    DECLARE @svc TABLE (Seq int, Name nvarchar(150), Unit varchar(10), AutoPost bit);
    DELETE @svc;
    INSERT @svc VALUES (1, N'Bed charges', 'DAY', 1), (2, N'Nursing charges', 'DAY', 1), (3, N'Resident doctor (RMO) charges', 'DAY', 1), (4, N'Admission charges', 'EACH', 0);
    INSERT bill.Service (FacilityId, Code, Name, GroupCode, Price, GstPercent, ChargeUnit, AutoPost, AllowZeroRate, BillHeadCode, CreatedBy)
    SELECT @fac, 'BED' + RIGHT('000' + CAST(s.Seq + ISNULL((SELECT MAX(TRY_CAST(SUBSTRING(Code, 4, 12) AS int)) FROM bill.Service WHERE FacilityId = @fac AND LEFT(Code, 3) = 'BED'), 0) AS varchar(10)), 4),
           s.Name, 'BED', 0, 0, s.Unit, s.AutoPost, 1, 'ROOM', 'change-023'
      FROM @svc s
     WHERE NOT EXISTS (SELECT 1 FROM bill.Service x WHERE x.FacilityId = @fac AND x.Name = s.Name);

    IF NOT EXISTS (SELECT 1 FROM ipd.BedType WHERE FacilityId = @fac)
    BEGIN
        DECLARE @bt TABLE (Seq int, Name nvarchar(80), WardClass varchar(20), Census bit, Critical bit, Transit bit, Advance decimal(12,2));
        DELETE @bt;
        INSERT @bt VALUES
            (1, N'General ward bed', 'GENERAL', 1, 0, 0, 5000), (2, N'Semi-private bed', 'SEMI_PVT', 1, 0, 0, 15000), (3, N'Private room', 'PRIVATE', 1, 0, 0, 25000),
            (4, N'Deluxe room', 'DELUXE', 1, 0, 0, 40000), (5, N'Suite', 'SUITE', 1, 0, 0, 60000), (6, N'HDU bed', 'HDU', 1, 1, 0, 40000),
            (7, N'ICU bed', 'ICU', 1, 1, 0, 50000), (8, N'NICU bed / incubator', 'NICU', 1, 1, 0, 30000), (9, N'PICU bed', 'PICU', 1, 1, 0, 40000),
            (10, N'Day-care bed', 'DAYCARE', 0, 0, 0, NULL), (11, N'Emergency observation bed', 'ER', 0, 0, 1, NULL);
        INSERT ipd.BedType (FacilityId, Code, Name, WardClassCode, CountsInCensus, IsCritical, IsTransit, MinimumAdvance, SortOrder, CreatedBy)
        SELECT @fac, 'BT' + RIGHT('0' + CAST(Seq AS varchar(3)), 2), Name, WardClass, Census, Critical, Transit, Advance, Seq * 10, 'change-023' FROM @bt;
        -- Daily: bed, nursing, RMO (not for day care / ER observation: bed only). Once: admission charges (in-patient beds).
        INSERT ipd.BedTypeCharge (BedTypeId, ServiceId, ChargeWhen, SortOrder)
        SELECT b.BedTypeId, s.ServiceId, CASE s.ChargeUnit WHEN 'DAY' THEN 'DAILY' ELSE 'ONCE' END,
               CASE s.Name WHEN N'Bed charges' THEN 10 WHEN N'Nursing charges' THEN 20 WHEN N'Resident doctor (RMO) charges' THEN 30 ELSE 40 END
          FROM ipd.BedType b
          JOIN bill.Service s ON s.FacilityId = @fac AND s.GroupCode = 'BED'
           AND (s.Name = N'Bed charges' OR (b.CountsInCensus = 1 AND s.Name IN (N'Nursing charges', N'Resident doctor (RMO) charges', N'Admission charges')))
         WHERE b.FacilityId = @fac;
    END

    IF NOT EXISTS (SELECT 1 FROM ipd.Building WHERE FacilityId = @fac)
    BEGIN
        INSERT ipd.Building (FacilityId, Code, Name, SortOrder, CreatedBy) VALUES (@fac, 'BLD01', N'Main block', 10, 'change-023');
        INSERT ipd.Floor (BuildingId, LevelNo, Name, CreatedBy) VALUES (SCOPE_IDENTITY(), 0, N'Ground floor', 'change-023');
    END
    FETCH NEXT FROM units INTO @fac;
END
CLOSE units; DEALLOCATE units;
GO

PRINT 'Change 023 done: buildings, floors, nursing stations, bed types, wards, rooms and beds.';
GO
