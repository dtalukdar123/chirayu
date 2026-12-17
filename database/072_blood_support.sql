/* =====================================================================
   Change 072: Blood Centre support: equipment and temperature, kits and bags, donor recall.
   - bb.Equipment         refrigerators, freezers, platelet agitators, centrifuges …: range, location, serial no., calibration due.
   - bb.TempLog           temperature readings (at least every 4 hours for storage); a reading out of range needs the action taken.
   - bb.EquipmentEvent    calibration, maintenance, breakdown and repair.
   - bb.Supply / bb.SupplyLot / bb.SupplyMove   blood bags, TTI kits and reagents: lots with expiry, received, used, discarded;
                          a bag lot is used up when a bag of that lot is collected, a kit lot when a TTI run uses it.
   - bb.DonorContact      donor recall: calls and messages to regular donors who can give again, and their answer.
   - Message templates BB_RECALL_SMS and BB_RECALL_WA (Masters › Messaging) for the recall message.
   Registers and the monthly report are read from the existing tables.
   Run after 071. Safe to run again.
   ===================================================================== */
IF OBJECT_ID('bb.Equipment') IS NULL
BEGIN
    CREATE TABLE bb.Equipment (
        EquipmentId    int IDENTITY(1,1) NOT NULL CONSTRAINT PK_BbEquipment PRIMARY KEY,
        FacilityId     int            NOT NULL,
        Code           varchar(20)    NOT NULL,
        Name           nvarchar(100)  NOT NULL,
        Kind           varchar(14)    NOT NULL,   -- REFRIGERATOR, DEEP_FREEZER, PLATELET_AGITATOR, CENTRIFUGE, PLASMA_THAWER, WATER_BATH, INCUBATOR, OTHER
        Location       nvarchar(100)  NULL,
        SerialNo       nvarchar(60)   NULL,
        Make           nvarchar(100)  NULL,
        MinTemp        decimal(5,1)   NULL,
        MaxTemp        decimal(5,1)   NULL,
        LogHours       int            NULL,       -- a reading is due every this many hours (NULL: no temperature log)
        CalibratedOn   date           NULL,
        CalibrationDue date           NULL,
        Status         varchar(8)     NOT NULL CONSTRAINT DF_BbEquipment_Status DEFAULT ('ACTIVE'),   -- ACTIVE, DOWN, RETIRED
        Note           nvarchar(300)  NULL,
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_BbEquipment_At DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL,
        UpdatedAt      datetime2(3)   NULL,
        UpdatedBy      varchar(50)    NULL,
        CONSTRAINT UQ_BbEquipment_Code UNIQUE (FacilityId, Code)
    );
END
GO
IF OBJECT_ID('bb.TempLog') IS NULL
BEGIN
    CREATE TABLE bb.TempLog (
        LogId        bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BbTempLog PRIMARY KEY,
        EquipmentId  int            NOT NULL CONSTRAINT FK_BbTempLog_Equipment REFERENCES bb.Equipment (EquipmentId),
        ReadAt       datetime2(3)   NOT NULL,
        TempC        decimal(5,1)   NOT NULL,
        OutOfRange   bit            NOT NULL,
        Action       nvarchar(300)  NULL,
        ReadBy       varchar(50)    NOT NULL,
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_BbTempLog_At DEFAULT (sysutcdatetime())
    );
    CREATE INDEX IX_BbTempLog_Eq ON bb.TempLog (EquipmentId, ReadAt DESC);
END
GO
IF OBJECT_ID('bb.EquipmentEvent') IS NULL
BEGIN
    CREATE TABLE bb.EquipmentEvent (
        EventId      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BbEquipmentEvent PRIMARY KEY,
        EquipmentId  int            NOT NULL CONSTRAINT FK_BbEquipmentEvent_Equipment REFERENCES bb.Equipment (EquipmentId),
        Kind         varchar(12)    NOT NULL,   -- CALIBRATION, MAINTENANCE, BREAKDOWN, REPAIR
        EventDate    date           NOT NULL,
        Note         nvarchar(500)  NOT NULL,
        DoneBy       nvarchar(100)  NULL,       -- engineer / agency
        NextDue      date           NULL,
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_BbEquipmentEvent_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL
    );
    CREATE INDEX IX_BbEquipmentEvent_Eq ON bb.EquipmentEvent (EquipmentId, EventDate DESC);
END
GO

IF OBJECT_ID('bb.Supply') IS NULL
    CREATE TABLE bb.Supply (
        SupplyId     int IDENTITY(1,1) NOT NULL CONSTRAINT PK_BbSupply PRIMARY KEY,
        FacilityId   int            NOT NULL,
        Kind         varchar(8)     NOT NULL,   -- BAG, KIT, REAGENT, OTHER
        Name         nvarchar(150)  NOT NULL,
        Make         nvarchar(100)  NULL,
        Marker       varchar(10)    NULL,       -- kits: HIV, HBSAG, HCV, SYPHILIS, MALARIA, GROUPING …
        BagType      varchar(10)    NULL,       -- bags: SINGLE, DOUBLE, TRIPLE, QUAD
        UnitText     nvarchar(20)   NOT NULL,   -- bags, tests, vials, mL
        ReorderLevel int            NOT NULL CONSTRAINT DF_BbSupply_Reorder DEFAULT (0),
        IsActive     bit            NOT NULL CONSTRAINT DF_BbSupply_Active DEFAULT (1),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_BbSupply_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL
    );
GO
IF OBJECT_ID('bb.SupplyLot') IS NULL
BEGIN
    CREATE TABLE bb.SupplyLot (
        LotId        bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BbSupplyLot PRIMARY KEY,
        SupplyId     int            NOT NULL CONSTRAINT FK_BbSupplyLot_Supply REFERENCES bb.Supply (SupplyId),
        LotNo        varchar(40)    NOT NULL,
        Expiry       date           NOT NULL,
        Received     int            NOT NULL,
        Balance      int            NOT NULL,
        Supplier     nvarchar(150)  NULL,
        InvoiceNo    nvarchar(40)   NULL,
        LotQc        varchar(8)     NULL,       -- kits / reagents: PASSED, FAILED (new-lot QC)
        ReceivedAt   datetime2(3)   NOT NULL CONSTRAINT DF_BbSupplyLot_At DEFAULT (sysutcdatetime()),
        ReceivedBy   varchar(50)    NOT NULL
    );
    CREATE UNIQUE INDEX UX_BbSupplyLot ON bb.SupplyLot (SupplyId, LotNo);
END
GO
IF OBJECT_ID('bb.SupplyMove') IS NULL
BEGIN
    CREATE TABLE bb.SupplyMove (
        MoveId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BbSupplyMove PRIMARY KEY,
        LotId      bigint         NOT NULL CONSTRAINT FK_BbSupplyMove_Lot REFERENCES bb.SupplyLot (LotId),
        Kind       varchar(8)     NOT NULL,   -- RECEIVE, USE, DISCARD, ADJUST
        Qty        int            NOT NULL,   -- + in, − out
        Ref        nvarchar(60)   NULL,       -- bag no. or donation
        Note       nvarchar(200)  NULL,
        At         datetime2(3)   NOT NULL CONSTRAINT DF_BbSupplyMove_At DEFAULT (sysutcdatetime()),
        By         varchar(50)    NOT NULL
    );
    CREATE INDEX IX_BbSupplyMove_Lot ON bb.SupplyMove (LotId, At DESC);
END
GO

IF OBJECT_ID('bb.DonorContact') IS NULL
BEGIN
    CREATE TABLE bb.DonorContact (
        ContactId   bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BbDonorContact PRIMARY KEY,
        DonorId     int            NOT NULL CONSTRAINT FK_BbDonorContact_Donor REFERENCES bb.Donor (DonorId),
        Method      varchar(10)    NOT NULL,   -- CALL, SMS, WHATSAPP, EMAIL
        Outcome     varchar(14)    NOT NULL,   -- WILL_COME, LATER, NOT_NOW, NO_ANSWER, WRONG_NUMBER, DO_NOT_CALL, SENT
        CallbackOn  date           NULL,
        Note        nvarchar(300)  NULL,
        At          datetime2(3)   NOT NULL CONSTRAINT DF_BbDonorContact_At DEFAULT (sysutcdatetime()),
        By          varchar(50)    NOT NULL
    );
    CREATE INDEX IX_BbDonorContact_Donor ON bb.DonorContact (DonorId, At DESC);
END
GO

/* ---------------- the recall message (edit it in Masters › Messaging; SMS needs the DLT template id) */
IF NOT EXISTS (SELECT 1 FROM fx.MessageTemplate WHERE Code = 'BB_RECALL_SMS')
    INSERT fx.MessageTemplate (Code, Name, Channel, EventCode, Subject, Body, IsActive, CreatedBy)
    VALUES ('BB_RECALL_SMS', N'Blood donor recall (SMS)', 'SMS', NULL, NULL,
            N'Dear {{name}}, thank you for donating blood at {{hospital}}. You can donate again now. {{need}}Please visit our Blood Centre. Every donation saves lives.', 1, 'change-072');
IF NOT EXISTS (SELECT 1 FROM fx.MessageTemplate WHERE Code = 'BB_RECALL_WA')
    INSERT fx.MessageTemplate (Code, Name, Channel, EventCode, Subject, Body, IsActive, CreatedBy)
    VALUES ('BB_RECALL_WA', N'Blood donor recall (WhatsApp)', 'WHATSAPP', NULL, NULL,
            N'Dear {{name}}, thank you for donating blood at {{hospital}}. You can donate again now. {{need}}Please visit our Blood Centre. Every donation saves lives.', 1, 'change-072');
GO
PRINT 'Change 072 done: blood centre support.';
GO
