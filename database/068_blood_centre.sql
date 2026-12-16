/* =====================================================================
   Change 068: Blood Centre.
   - bb.ComponentType  whole blood, PRBC, FFP, platelets, cryo: shelf life, kind (red cells / plasma / platelets),
                       and the bill service charged for a unit (service group BLOOD).
   - bb.Donor          donors (voluntary or replacement), with their deferral.
   - bb.Donation       a donation attempt: screening (weight, Hb, BP, pulse, temperature), accepted or deferred,
                       the bag number, then the TTI tests and grouping:  COLLECTED → TESTED → SEPARATED, or DISCARDED.
   - bb.Unit           the units (components) made from a bag; QUARANTINE until the bag is tested non-reactive,
                       then AVAILABLE → RESERVED (cross-matched) → ISSUED → TRANSFUSED / RETURNED, or DISCARDED.
   - bb.Request        blood asked for a patient: from a BLOOD service on the OP bill or ordered on the ward,
                       or made in the blood centre.  REQUESTED → SAMPLE (grouped) → ISSUED / CLOSED, or CANCELLED.
   - bb.CrossMatch     each unit tested against the patient's sample, its issue, return, transfusion and any reaction.
   Permissions bb.view, bb.donor, bb.lab, bb.issue, bb.masters. Roles BB_TECHNICIAN, BB_OFFICER.
   Run after 067. Safe to run again.
   ===================================================================== */
IF SCHEMA_ID('bb') IS NULL EXEC('CREATE SCHEMA bb');
GO
IF OBJECT_ID('bb.ComponentType') IS NULL
    CREATE TABLE bb.ComponentType (
        Code          varchar(10)    NOT NULL CONSTRAINT PK_BbComponentType PRIMARY KEY,
        Name          nvarchar(100)  NOT NULL,
        Kind          varchar(10)    NOT NULL,          -- RED, PLASMA, PLATELET, WHOLE
        ShelfLifeDays int            NOT NULL,
        Storage       nvarchar(100)  NULL,
        DefaultMl     int            NULL,
        ServiceCode   varchar(30)    NULL,              -- bill.Service.Code charged for one unit
        SortOrder     int            NOT NULL CONSTRAINT DF_BbComponentType_Sort DEFAULT (0),
        IsActive      bit            NOT NULL CONSTRAINT DF_BbComponentType_Active DEFAULT (1),
        UpdatedAt     datetime2(3)   NULL,
        UpdatedBy     varchar(50)    NULL
    );
GO
MERGE bb.ComponentType AS t
USING (VALUES
    ('WB',   N'Whole blood',                     'WHOLE',    35,  N'2–6 °C',            350, 'BBWB',   10),
    ('PRBC', N'Packed red blood cells (PRBC)',   'RED',      42,  N'2–6 °C',            250, 'BBPRBC', 20),
    ('FFP',  N'Fresh frozen plasma (FFP)',       'PLASMA',   365, N'–30 °C or colder',  200, 'BBFFP',  30),
    ('PC',   N'Platelet concentrate (RDP)',      'PLATELET', 5,   N'20–24 °C, agitated', 50, 'BBPC',   40),
    ('CRYO', N'Cryoprecipitate',                 'PLASMA',   365, N'–30 °C or colder',  20,  'BBCRYO', 50)
) AS s (Code, Name, Kind, Days, Storage, Ml, Svc, SortOrder)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, Name, Kind, ShelfLifeDays, Storage, DefaultMl, ServiceCode, SortOrder) VALUES (s.Code, s.Name, s.Kind, s.Days, s.Storage, s.Ml, s.Svc, s.SortOrder);
GO

IF OBJECT_ID('bb.Donor') IS NULL
BEGIN
    CREATE TABLE bb.Donor (
        DonorId        int IDENTITY(1,1) NOT NULL CONSTRAINT PK_BbDonor PRIMARY KEY,
        FacilityId     int            NOT NULL,
        DonorNo        varchar(20)    NOT NULL CONSTRAINT UQ_BbDonor_No UNIQUE,
        Name           nvarchar(150)  NOT NULL,
        GenderCode     varchar(20)    NULL,
        Dob            date           NULL,
        Mobile         varchar(15)    NULL,
        BloodGroup     varchar(5)     NULL,             -- lookup BLOOD: AP, AN, BP, BN, ABP, ABN, OP, ON
        Address        nvarchar(300)  NULL,
        IdProof        nvarchar(60)   NULL,
        DeferredUntil  date           NULL,
        DeferReason    nvarchar(200)  NULL,
        IsActive       bit            NOT NULL CONSTRAINT DF_BbDonor_Active DEFAULT (1),
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_BbDonor_At DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL,
        UpdatedAt      datetime2(3)   NULL,
        UpdatedBy      varchar(50)    NULL
    );
    CREATE INDEX IX_BbDonor_Mobile ON bb.Donor (Mobile);
END
GO

IF OBJECT_ID('bb.Donation') IS NULL
BEGIN
    CREATE TABLE bb.Donation (
        DonationId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BbDonation PRIMARY KEY,
        FacilityId     int            NOT NULL,
        DonorId        int            NOT NULL CONSTRAINT FK_BbDonation_Donor REFERENCES bb.Donor (DonorId),
        BagNo          varchar(20)    NULL,             -- given when the blood is collected
        DonationType   varchar(12)    NOT NULL,         -- VOLUNTARY, REPLACEMENT, CAMP
        ForPatientId   bigint         NULL,             -- replacement donation for this patient
        CampName       nvarchar(150)  NULL,
        WeightKg       decimal(5,1)   NULL,
        HbGdl          decimal(4,1)   NULL,
        BpSys          smallint       NULL,
        BpDia          smallint       NULL,
        Pulse          smallint       NULL,
        TempC          decimal(4,1)   NULL,
        Accepted       bit            NOT NULL,
        DeferReason    nvarchar(200)  NULL,
        BagType        varchar(10)    NULL,             -- SINGLE, DOUBLE, TRIPLE, QUAD
        VolumeMl       smallint       NULL,
        Status         varchar(10)    NOT NULL,         -- DEFERRED, COLLECTED, TESTED, SEPARATED, DISCARDED
        ScreenedAt     datetime2(3)   NOT NULL CONSTRAINT DF_BbDonation_At DEFAULT (sysutcdatetime()),
        ScreenedBy     varchar(50)    NOT NULL,
        BloodGroup     varchar(5)     NULL,
        Hiv            char(2)        NULL,             -- NR non-reactive, R reactive
        Hbsag          char(2)        NULL,
        Hcv            char(2)        NULL,
        Syphilis       char(2)        NULL,
        Malaria        char(2)        NULL,
        AntibodyScreen varchar(3)     NULL,             -- NEG, POS
        TestedAt       datetime2(3)   NULL,
        TestedBy       varchar(50)    NULL,
        SeparatedAt    datetime2(3)   NULL,
        SeparatedBy    varchar(50)    NULL,
        DiscardReason  nvarchar(200)  NULL,
        DiscardedAt    datetime2(3)   NULL,
        DiscardedBy    varchar(50)    NULL
    );
    CREATE UNIQUE INDEX UX_BbDonation_Bag ON bb.Donation (BagNo) WHERE BagNo IS NOT NULL;
    CREATE INDEX IX_BbDonation_Work ON bb.Donation (FacilityId, Status, ScreenedAt);
    CREATE INDEX IX_BbDonation_Donor ON bb.Donation (DonorId, ScreenedAt DESC);
END
GO

IF OBJECT_ID('bb.Request') IS NULL
BEGIN
    CREATE TABLE bb.Request (
        RequestId      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BbRequest PRIMARY KEY,
        FacilityId     int            NOT NULL,
        RequestNo      varchar(20)    NOT NULL CONSTRAINT UQ_BbRequest_No UNIQUE,
        PatientId      bigint         NOT NULL,
        AdmissionId    bigint         NULL,
        BillId         bigint         NULL,
        BillLineNo     smallint       NULL,
        NurOrderId     bigint         NULL,
        ServiceId      int            NULL,
        ComponentCode  varchar(10)    NOT NULL CONSTRAINT FK_BbRequest_Component REFERENCES bb.ComponentType (Code),
        Units          smallint       NOT NULL,
        Priority       varchar(10)    NOT NULL,         -- ROUTINE, URGENT, EMERGENCY
        Indication     nvarchar(300)  NULL,
        DoctorId       int            NULL,
        RequestedAt    datetime2(3)   NOT NULL CONSTRAINT DF_BbRequest_At DEFAULT (sysutcdatetime()),
        RequestedBy    varchar(50)    NOT NULL,
        Status         varchar(10)    NOT NULL,         -- REQUESTED, SAMPLE, ISSUED, CLOSED, CANCELLED
        PatientGroup   varchar(5)     NULL,
        AntibodyScreen varchar(3)     NULL,
        SampleAt       datetime2(3)   NULL,
        SampleBy       varchar(50)    NULL,
        ClosedAt       datetime2(3)   NULL,
        CancelReason   nvarchar(200)  NULL,
        CancelledAt    datetime2(3)   NULL,
        CancelledBy    varchar(50)    NULL
    );
    CREATE INDEX IX_BbRequest_Work ON bb.Request (FacilityId, Status, RequestedAt);
    CREATE INDEX IX_BbRequest_Patient ON bb.Request (PatientId, RequestedAt DESC);
    CREATE UNIQUE INDEX UX_BbRequest_BillLine ON bb.Request (BillId, BillLineNo) WHERE BillId IS NOT NULL;
    CREATE INDEX IX_BbRequest_NurOrder ON bb.Request (NurOrderId) WHERE NurOrderId IS NOT NULL;
END
GO

IF OBJECT_ID('bb.Unit') IS NULL
BEGIN
    CREATE TABLE bb.Unit (
        UnitId         bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BbUnit PRIMARY KEY,
        FacilityId     int            NOT NULL,
        UnitNo         varchar(30)    NOT NULL CONSTRAINT UQ_BbUnit_No UNIQUE,
        DonationId     bigint         NULL CONSTRAINT FK_BbUnit_Donation REFERENCES bb.Donation (DonationId),
        ComponentCode  varchar(10)    NOT NULL CONSTRAINT FK_BbUnit_Component REFERENCES bb.ComponentType (Code),
        BloodGroup     varchar(5)     NOT NULL,
        VolumeMl       smallint       NULL,
        CollectedAt    datetime2(3)   NOT NULL,
        ExpiresAt      datetime2(3)   NOT NULL,
        Source         varchar(10)    NOT NULL CONSTRAINT DF_BbUnit_Source DEFAULT ('OWN'),   -- OWN, OUTSIDE (from another blood centre)
        SourceNote     nvarchar(150)  NULL,
        Status         varchar(10)    NOT NULL,         -- QUARANTINE, AVAILABLE, RESERVED, ISSUED, TRANSFUSED, DISCARDED
        RequestId      bigint         NULL,             -- reserved for / issued to this request
        DiscardReason  nvarchar(200)  NULL,
        DiscardedAt    datetime2(3)   NULL,
        DiscardedBy    varchar(50)    NULL,
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_BbUnit_At DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL
    );
    CREATE INDEX IX_BbUnit_Stock ON bb.Unit (FacilityId, Status, ComponentCode, BloodGroup, ExpiresAt);
END
GO

IF OBJECT_ID('bb.CrossMatch') IS NULL
BEGIN
    CREATE TABLE bb.CrossMatch (
        CrossMatchId   bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BbCrossMatch PRIMARY KEY,
        RequestId      bigint         NOT NULL CONSTRAINT FK_BbCrossMatch_Request REFERENCES bb.Request (RequestId),
        UnitId         bigint         NOT NULL CONSTRAINT FK_BbCrossMatch_Unit REFERENCES bb.Unit (UnitId),
        Result         varchar(12)    NOT NULL,         -- COMPATIBLE, INCOMPATIBLE, EMERGENCY (issued without cross-match)
        Method         varchar(10)    NULL,             -- IS (immediate spin), AHG, GEL
        Note           nvarchar(200)  NULL,
        DoneAt         datetime2(3)   NOT NULL CONSTRAINT DF_BbCrossMatch_At DEFAULT (sysutcdatetime()),
        DoneBy         varchar(50)    NOT NULL,
        Status         varchar(10)    NOT NULL,         -- RESERVED, RELEASED, ISSUED, RETURNED, TRANSFUSED, REJECTED
        IssuedAt       datetime2(3)   NULL,
        IssuedBy       varchar(50)    NULL,
        IssuedTo       nvarchar(100)  NULL,
        ReturnedAt     datetime2(3)   NULL,
        ReturnReason   nvarchar(200)  NULL,
        TransfusedAt   datetime2(3)   NULL,
        TransfusedBy   varchar(50)    NULL,
        ReactionAt     datetime2(3)   NULL,
        ReactionType   varchar(20)    NULL,             -- FEBRILE, ALLERGIC, HAEMOLYTIC, TACO, TRALI, ANAPHYLAXIS, OTHER
        Severity       varchar(10)    NULL,             -- MILD, MODERATE, SEVERE
        ReactionNote   nvarchar(500)  NULL,
        ReactionBy     varchar(50)    NULL
    );
    CREATE INDEX IX_BbCrossMatch_Request ON bb.CrossMatch (RequestId);
    CREATE INDEX IX_BbCrossMatch_Unit ON bb.CrossMatch (UnitId);
END
GO

/* ---------------- billing: the Blood centre service group and a service per component (prices can be changed in Billing masters) */
MERGE core.LookupValue AS t
USING (VALUES ('SERVICE_GROUP', 'BLOOD', N'Blood centre', 45)) AS s (TypeCode, Code, Name, SortOrder)
ON t.TypeCode = s.TypeCode AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, CreatedBy) VALUES (s.TypeCode, s.Code, s.Name, s.SortOrder, 'change-068');
GO
DECLARE @fac int = (SELECT FacilityId FROM core.Facility WHERE Code = 'JMCHRC');
IF @fac IS NOT NULL
    INSERT bill.Service (FacilityId, Code, Name, GroupCode, Price, GstPercent, SacCode, AllowPriceEdit, IsSystem, CreatedBy)
    SELECT @fac, v.Code, v.Name, 'BLOOD', v.Price, 0, '999311', 1, 0, 'change-068'
      FROM (VALUES ('BBWB', N'Whole blood (per unit)', 1450), ('BBPRBC', N'Packed red cells – PRBC (per unit)', 1450),
                   ('BBFFP', N'Fresh frozen plasma – FFP (per unit)', 400), ('BBPC', N'Platelet concentrate (per unit)', 400),
                   ('BBCRYO', N'Cryoprecipitate (per unit)', 250)) v (Code, Name, Price)
     WHERE NOT EXISTS (SELECT 1 FROM bill.Service s WHERE s.FacilityId = @fac AND s.Code = v.Code);
GO

/* ---------------- permissions and roles */
MERGE sec.Permission AS t
USING (VALUES
    ('bb.view',    'BB', N'See the blood centre (donors, stock, requests)', 0),
    ('bb.donor',   'BB', N'Register donors, screen and collect blood', 10),
    ('bb.lab',     'BB', N'Test donated blood (TTI, grouping), make components, cross-match', 20),
    ('bb.issue',   'BB', N'Issue blood, take returns, record transfusion reactions; discard units', 30),
    ('bb.masters', 'BB', N'Set up blood components', 40)
) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);
MERGE sec.Role AS t
USING (VALUES
    ('BB_TECHNICIAN', N'Blood centre technician', N'Donor screening and collection, testing, components, cross-match and issue'),
    ('BB_OFFICER',    N'Blood centre medical officer', N'All blood centre work and its set-up')
) AS s (Code, Name, Description)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, Name, Description, IsSystem, CreatedBy) VALUES (s.Code, s.Name, s.Description, 1, 'change-068');
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode FROM sec.Role r JOIN sec.Permission p ON
       (r.Code = 'ADMIN' AND p.ModuleCode = 'BB')
    OR (r.Code = 'BB_TECHNICIAN' AND p.PermissionCode IN ('patient.view', 'bb.view', 'bb.donor', 'bb.lab', 'bb.issue'))
    OR (r.Code = 'BB_OFFICER' AND (p.ModuleCode = 'BB' OR p.PermissionCode = 'patient.view'))
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO
PRINT 'Change 068 done: blood centre.';
GO
