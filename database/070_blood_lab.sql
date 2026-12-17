/* =====================================================================
   Change 070: Blood Centre, lab and release.
   - Grouping of each bag: forward (anti-A, anti-B, anti-AB, anti-D) and reverse (A, B, O cells) reactions (0, w, 1+ … 4+);
     weak D for every D-negative bag; the group is worked out from both and a discrepancy must be resolved by the medical officer.
   - bb.TtiTest: each TTI run (HIV, HBsAg, HCV, syphilis, malaria): method, kit, lot, expiry, OD / cut-off, result.
     An initially reactive (or equivocal) result is repeated in duplicate; reactive on repeat = the bag is discarded.
   - bb.KitInUse: the kit and lot now in use for each marker, to fill the next run.
   - Donor notification of a reactive result: informed, how, referred to (ICTC, physician …).
   - Components: made only after grouping; prepared within the hours allowed (bb.ComponentType.MaxHours: PC 6, FFP and cryo 8);
     each unit's storage place. Every unit stays in QUARANTINE until the medical officer RELEASES the bag
     (grouped, all TTI non-reactive); with a positive antibody screen only red cells are released.
   - bb.QcSpec / bb.Qc: quality control of components (volume, haematocrit, platelet count, pH, factor VIII, fibrinogen, sterility).
   Run after 069. Safe to run again.
   ===================================================================== */
IF COL_LENGTH('bb.Donation', 'AntiA') IS NULL
    ALTER TABLE bb.Donation ADD
        AntiA            varchar(3)    NULL,   -- 0, W, 1+, 2+, 3+, 4+
        AntiB            varchar(3)    NULL,
        AntiAB           varchar(3)    NULL,
        AntiD            varchar(3)    NULL,
        ACells           varchar(3)    NULL,
        BCells           varchar(3)    NULL,
        OCells           varchar(3)    NULL,
        WeakD            varchar(3)    NULL,   -- POS, NEG (for D-negative bags)
        GroupMethod      varchar(10)   NULL,   -- TUBE, GEL, MICROPLATE
        GroupNote        nvarchar(300) NULL,
        GroupedAt        datetime2(3)  NULL,
        GroupedBy        varchar(50)   NULL,
        GroupResolvedBy  varchar(50)   NULL,   -- medical officer who resolved a discrepancy
        NotifyStatus     varchar(12)   NULL,   -- PENDING, INFORMED, UNREACHABLE, REFERRED
        NotifiedAt       datetime2(3)  NULL,
        NotifiedBy       varchar(50)   NULL,
        NotifyMethod     varchar(10)   NULL,   -- CALL, LETTER, VISIT
        ReferredTo       nvarchar(150) NULL,
        NotifyNote       nvarchar(300) NULL,
        ReleasedAt       datetime2(3)  NULL,
        ReleasedBy       varchar(50)   NULL;
GO
IF COL_LENGTH('bb.Unit', 'Location') IS NULL
    ALTER TABLE bb.Unit ADD
        PreparedAt  datetime2(3)  NULL,
        PreparedBy  varchar(50)   NULL,
        Location    nvarchar(100) NULL,   -- refrigerator / freezer / agitator and shelf
        ReleasedAt  datetime2(3)  NULL,
        ReleasedBy  varchar(50)   NULL;
GO
IF COL_LENGTH('bb.ComponentType', 'MaxHours') IS NULL
    ALTER TABLE bb.ComponentType ADD MaxHours int NULL;   -- must be prepared within this many hours of collection
GO
UPDATE bb.ComponentType SET MaxHours = CASE Code WHEN 'PC' THEN 6 WHEN 'FFP' THEN 8 WHEN 'CRYO' THEN 8 END
 WHERE MaxHours IS NULL AND Code IN ('PC', 'FFP', 'CRYO');
GO

IF OBJECT_ID('bb.TtiTest') IS NULL
BEGIN
    CREATE TABLE bb.TtiTest (
        TtiTestId   bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BbTtiTest PRIMARY KEY,
        DonationId  bigint         NOT NULL CONSTRAINT FK_BbTtiTest_Donation REFERENCES bb.Donation (DonationId),
        Marker      varchar(10)    NOT NULL,   -- HIV, HBSAG, HCV, SYPHILIS, MALARIA
        Run         tinyint        NOT NULL,   -- 1 initial, 2 and 3 the repeat in duplicate
        Method      varchar(10)    NOT NULL,   -- ELISA, CLIA, RAPID, NAT, RPR, TPHA
        KitName     nvarchar(100)  NOT NULL,
        KitLot      varchar(40)    NOT NULL,
        KitExpiry   date           NOT NULL,
        OdValue     decimal(9,3)   NULL,
        CutOff      decimal(9,3)   NULL,
        Result      varchar(3)     NOT NULL,   -- NR, R, IND
        DoneAt      datetime2(3)   NOT NULL CONSTRAINT DF_BbTtiTest_At DEFAULT (sysutcdatetime()),
        DoneBy      varchar(50)    NOT NULL
    );
    CREATE UNIQUE INDEX UX_BbTtiTest_Run ON bb.TtiTest (DonationId, Marker, Run);
END
GO
IF OBJECT_ID('bb.KitInUse') IS NULL
    CREATE TABLE bb.KitInUse (
        Marker     varchar(10)   NOT NULL CONSTRAINT PK_BbKitInUse PRIMARY KEY,
        Method     varchar(10)   NOT NULL,
        KitName    nvarchar(100) NOT NULL,
        KitLot     varchar(40)   NOT NULL,
        KitExpiry  date          NOT NULL,
        UpdatedAt  datetime2(3)  NOT NULL,
        UpdatedBy  varchar(50)   NOT NULL
    );
GO

IF OBJECT_ID('bb.QcSpec') IS NULL
    CREATE TABLE bb.QcSpec (
        ComponentCode varchar(10)   NOT NULL,
        Parameter     varchar(12)   NOT NULL,   -- VOLUME, HCT, PLT, PH, FVIII, FIBRINOGEN, STERILE, HB
        Label         nvarchar(100) NOT NULL,
        UnitText      nvarchar(30)  NULL,
        MinValue      decimal(9,2)  NULL,
        MaxValue      decimal(9,2)  NULL,
        SortOrder     int           NOT NULL,
        CONSTRAINT PK_BbQcSpec PRIMARY KEY (ComponentCode, Parameter)
    );
GO
MERGE bb.QcSpec AS t
USING (VALUES
    ('WB',   'VOLUME',     N'Volume',                       N'mL',              315,  495,  10),
    ('WB',   'HB',         N'Haemoglobin',                  N'g/unit',          45,   NULL, 20),
    ('WB',   'STERILE',    N'Sterility (1 = sterile)',      NULL,               1,    1,    90),
    ('PRBC', 'VOLUME',     N'Volume',                       N'mL',              200,  350,  10),
    ('PRBC', 'HCT',        N'Haematocrit (SAGM 50–70, CPDA 55–75)', N'%',       50,   75,   20),
    ('PRBC', 'STERILE',    N'Sterility (1 = sterile)',      NULL,               1,    1,    90),
    ('FFP',  'VOLUME',     N'Volume',                       N'mL',              150,  300,  10),
    ('FFP',  'FVIII',      N'Factor VIII',                  N'IU/mL',           0.7,  NULL, 20),
    ('PC',   'VOLUME',     N'Volume',                       N'mL',              40,   70,   10),
    ('PC',   'PLT',        N'Platelet count',               N'× 10¹⁰ / unit',   4.5,  NULL, 20),
    ('PC',   'PH',         N'pH at end of storage',         NULL,               6.0,  NULL, 30),
    ('PC',   'STERILE',    N'Sterility (1 = sterile)',      NULL,               1,    1,    90),
    ('CRYO', 'VOLUME',     N'Volume',                       N'mL',              10,   40,   10),
    ('CRYO', 'FVIII',      N'Factor VIII',                  N'IU/bag',          80,   NULL, 20),
    ('CRYO', 'FIBRINOGEN', N'Fibrinogen',                   N'mg/bag',          150,  NULL, 30)
) AS s (ComponentCode, Parameter, Label, UnitText, MinValue, MaxValue, SortOrder)
ON t.ComponentCode = s.ComponentCode AND t.Parameter = s.Parameter
WHEN NOT MATCHED THEN INSERT (ComponentCode, Parameter, Label, UnitText, MinValue, MaxValue, SortOrder)
     VALUES (s.ComponentCode, s.Parameter, s.Label, s.UnitText, s.MinValue, s.MaxValue, s.SortOrder);
GO
IF OBJECT_ID('bb.Qc') IS NULL
BEGIN
    CREATE TABLE bb.Qc (
        QcId       bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BbQc PRIMARY KEY,
        UnitId     bigint        NOT NULL CONSTRAINT FK_BbQc_Unit REFERENCES bb.Unit (UnitId),
        Parameter  varchar(12)   NOT NULL,
        Value      decimal(9,2)  NOT NULL,
        Pass       bit           NOT NULL,
        Note       nvarchar(200) NULL,
        DoneAt     datetime2(3)  NOT NULL CONSTRAINT DF_BbQc_At DEFAULT (sysutcdatetime()),
        DoneBy     varchar(50)   NOT NULL
    );
    CREATE INDEX IX_BbQc_Unit ON bb.Qc (UnitId);
    CREATE INDEX IX_BbQc_At ON bb.Qc (DoneAt);
END
GO
PRINT 'Change 070 done: blood centre lab and release.';
GO
