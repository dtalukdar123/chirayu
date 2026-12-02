/* =====================================================================
   Change 039: Asset Management, and Complaints & Maintenance (two modules, one set of data).
   Run once after 038. Safe to run again.

   Asset Management (schema ast)
   - ast.Vertical       the teams that own and look after assets and answer complaints:
                        Biomedical engineering, IT, Engineering & maintenance, Housekeeping & furniture, Transport
   - ast.Category       kinds of asset in each team (ventilator, desktop, DG set, bed, ambulance ...),
                        with the default preventive maintenance interval and useful life
   - ast.Asset          the asset register: one row per physical unit, its place, custodian, status,
                        warranty, AMC / CMC and the next preventive maintenance date. AST/26-27/000001.
                        An asset can come from a stock receipt in Stores (StockTxnId).
   - ast.AssetItem      Stores items that are assets: every unit received of these is registered one by one
   - ast.AssetEvent     what happened to an asset: registered, moved, status, edited, maintenance done

   Complaints & Maintenance (schema mnt)
   - mnt.Ticket         a complaint or service request (any staff raises it), or a preventive maintenance job.
                        CMP/26-27/000001. It is the work order too: assigned, worked on, resolved, closed.
   - mnt.TicketEvent    the ticket's timeline: raised, assigned, notes, status changes
   - mnt.TicketPart     spares used on the job, issued from a store (writes the Stores ledger, type MAINT_ISSUE)
   - mnt.Sla            response and resolution time per team and priority
   - mnt.TeamMember     which users work in which team (their queue), and the team leads

   Permissions: assets.view, assets.manage, mnt.work, mnt.manage. Raising a complaint needs only a sign-in.
   Roles: MAINT_TECH (technician / engineer), MAINT_SUP (supervisor / head of the team).
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF SCHEMA_ID('ast') IS NULL EXEC('CREATE SCHEMA ast');
IF SCHEMA_ID('mnt') IS NULL EXEC('CREATE SCHEMA mnt');
GO

/* ================================================================ Asset Management */
IF OBJECT_ID('ast.Vertical') IS NULL
    CREATE TABLE ast.Vertical (
        Code         varchar(10)    NOT NULL CONSTRAINT PK_AstVertical PRIMARY KEY,
        Name         nvarchar(80)   NOT NULL CONSTRAINT UQ_AstVertical_Name UNIQUE,
        Description  nvarchar(200)  NULL,
        SortOrder    int            NOT NULL CONSTRAINT DF_AstVertical_Sort DEFAULT (0),
        IsActive     bit            NOT NULL CONSTRAINT DF_AstVertical_Active DEFAULT (1),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_AstVertical_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        UpdatedAt    datetime2(3)   NULL,
        UpdatedBy    varchar(50)    NULL,
        CONSTRAINT CK_AstVertical_Code CHECK (Code NOT LIKE '%[^A-Z0-9_]%' COLLATE Latin1_General_BIN)
    );
GO
IF OBJECT_ID('ast.Category') IS NULL
    CREATE TABLE ast.Category (
        CategoryId   int IDENTITY(1,1) NOT NULL CONSTRAINT PK_AstCategory PRIMARY KEY,
        VerticalCode varchar(10)    NOT NULL CONSTRAINT FK_AstCategory_Vertical REFERENCES ast.Vertical (Code),
        Name         nvarchar(100)  NOT NULL CONSTRAINT UQ_AstCategory_Name UNIQUE,
        PpmMonths    int            NULL,             -- preventive maintenance every N months (NULL: none)
        LifeYears    int            NULL,             -- expected useful life
        Criticality  varchar(6)     NOT NULL CONSTRAINT DF_AstCategory_Crit DEFAULT ('MEDIUM')
                         CONSTRAINT CK_AstCategory_Crit CHECK (Criticality IN ('HIGH', 'MEDIUM', 'LOW')),
        IsActive     bit            NOT NULL CONSTRAINT DF_AstCategory_Active DEFAULT (1),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_AstCategory_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        UpdatedAt    datetime2(3)   NULL,
        UpdatedBy    varchar(50)    NULL,
        CONSTRAINT CK_AstCategory_Ppm CHECK (PpmMonths IS NULL OR PpmMonths BETWEEN 1 AND 60)
    );
GO
IF OBJECT_ID('ast.Asset') IS NULL
BEGIN
    CREATE TABLE ast.Asset (
        AssetId        bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_AstAsset PRIMARY KEY,
        AssetNo        varchar(30)    NOT NULL CONSTRAINT UQ_AstAsset_No UNIQUE,
        FacilityId     int            NOT NULL CONSTRAINT FK_AstAsset_Facility REFERENCES core.Facility (FacilityId),
        CategoryId     int            NOT NULL CONSTRAINT FK_AstAsset_Category REFERENCES ast.Category (CategoryId),
        Name           nvarchar(150)  NOT NULL,
        Make           nvarchar(100)  NULL,
        Model          nvarchar(100)  NULL,
        SerialNo       nvarchar(80)   NULL,
        TagNo          nvarchar(40)   NULL,             -- an older tag or the hospital's own number
        ItemId         int            NULL CONSTRAINT FK_AstAsset_Item REFERENCES scm.Item (ItemId),
        StockTxnId     bigint         NULL CONSTRAINT FK_AstAsset_Txn REFERENCES scm.StockTxn (TxnId),
        DepartmentId   int            NULL CONSTRAINT FK_AstAsset_Department REFERENCES core.Department (DepartmentId),
        Location       nvarchar(150)  NULL,             -- block, floor, ward, room
        Custodian      nvarchar(100)  NULL,
        Status         varchar(12)    NOT NULL CONSTRAINT DF_AstAsset_Status DEFAULT ('IN_USE')
                           CONSTRAINT CK_AstAsset_Status CHECK (Status IN ('IN_USE', 'IN_STORE', 'UNDER_REPAIR', 'OUT_OF_ORDER', 'CONDEMNED')),
        Criticality    varchar(6)     NOT NULL CONSTRAINT DF_AstAsset_Crit DEFAULT ('MEDIUM')
                           CONSTRAINT CK_AstAsset_Crit CHECK (Criticality IN ('HIGH', 'MEDIUM', 'LOW')),
        PurchaseDate   date           NULL,
        InstallDate    date           NULL,
        Cost           decimal(16,2)  NULL,
        SupplierId     int            NULL CONSTRAINT FK_AstAsset_Supplier REFERENCES scm.Vendor (VendorId),
        WarrantyTill   date           NULL,
        ContractType   varchar(4)     NOT NULL CONSTRAINT DF_AstAsset_Contract DEFAULT ('NONE')
                           CONSTRAINT CK_AstAsset_Contract CHECK (ContractType IN ('NONE', 'AMC', 'CMC')),
        ContractVendorId int          NULL CONSTRAINT FK_AstAsset_ContractVendor REFERENCES scm.Vendor (VendorId),
        ContractNo     nvarchar(60)   NULL,
        ContractFrom   date           NULL,
        ContractTill   date           NULL,
        ContractCost   decimal(16,2)  NULL,
        PpmMonths      int            NULL,
        LastPpmDate    date           NULL,
        NextPpmDue     date           NULL,
        Remarks        nvarchar(500)  NULL,
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_AstAsset_At DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL,
        UpdatedAt      datetime2(3)   NULL,
        UpdatedBy      varchar(50)    NULL,
        CONSTRAINT CK_AstAsset_Ppm CHECK (PpmMonths IS NULL OR PpmMonths BETWEEN 1 AND 60)
    );
    CREATE INDEX IX_AstAsset_Category ON ast.Asset (CategoryId, Status);
    CREATE INDEX IX_AstAsset_Department ON ast.Asset (DepartmentId);
    CREATE INDEX IX_AstAsset_Ppm ON ast.Asset (NextPpmDue) WHERE NextPpmDue IS NOT NULL;
    CREATE INDEX IX_AstAsset_Txn ON ast.Asset (StockTxnId) WHERE StockTxnId IS NOT NULL;
    CREATE INDEX IX_AstAsset_Serial ON ast.Asset (SerialNo) WHERE SerialNo IS NOT NULL;
END
GO
IF OBJECT_ID('ast.AssetItem') IS NULL
    CREATE TABLE ast.AssetItem (
        ItemId       int            NOT NULL CONSTRAINT PK_AstAssetItem PRIMARY KEY CONSTRAINT FK_AstAssetItem_Item REFERENCES scm.Item (ItemId),
        CategoryId   int            NOT NULL CONSTRAINT FK_AstAssetItem_Category REFERENCES ast.Category (CategoryId),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_AstAssetItem_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL
    );
GO
IF OBJECT_ID('ast.AssetEvent') IS NULL
BEGIN
    CREATE TABLE ast.AssetEvent (
        EventId      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_AstAssetEvent PRIMARY KEY,
        AssetId      bigint         NOT NULL CONSTRAINT FK_AstAssetEvent_Asset REFERENCES ast.Asset (AssetId),
        At           datetime2(3)   NOT NULL CONSTRAINT DF_AstAssetEvent_At DEFAULT (sysutcdatetime()),
        Kind         varchar(10)    NOT NULL,   -- CREATED, MOVED, STATUS, EDITED, PPM_DONE, TICKET
        Text         nvarchar(500)  NOT NULL,
        TicketId     bigint         NULL,
        By_          varchar(50)    NOT NULL
    );
    CREATE INDEX IX_AstAssetEvent_Asset ON ast.AssetEvent (AssetId, At DESC);
END
GO

/* ================================================================ Complaints & Maintenance */
IF OBJECT_ID('mnt.Ticket') IS NULL
BEGIN
    CREATE TABLE mnt.Ticket (
        TicketId       bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_MntTicket PRIMARY KEY,
        TicketNo       varchar(30)    NOT NULL CONSTRAINT UQ_MntTicket_No UNIQUE,
        FacilityId     int            NOT NULL CONSTRAINT FK_MntTicket_Facility REFERENCES core.Facility (FacilityId),
        Kind           varchar(10)    NOT NULL CONSTRAINT CK_MntTicket_Kind CHECK (Kind IN ('BREAKDOWN', 'SERVICE', 'PPM')),
        VerticalCode   varchar(10)    NOT NULL CONSTRAINT FK_MntTicket_Vertical REFERENCES ast.Vertical (Code),
        AssetId        bigint         NULL CONSTRAINT FK_MntTicket_Asset REFERENCES ast.Asset (AssetId),
        DepartmentId   int            NULL CONSTRAINT FK_MntTicket_Department REFERENCES core.Department (DepartmentId),
        Location       nvarchar(150)  NULL,
        Title          nvarchar(150)  NOT NULL,
        Description    nvarchar(2000) NULL,
        Priority       varchar(2)     NOT NULL CONSTRAINT CK_MntTicket_Priority CHECK (Priority IN ('P1', 'P2', 'P3', 'P4')),
        Status         varchar(12)    NOT NULL CONSTRAINT DF_MntTicket_Status DEFAULT ('OPEN')
                           CONSTRAINT CK_MntTicket_Status CHECK (Status IN ('OPEN', 'ASSIGNED', 'IN_PROGRESS', 'ON_HOLD', 'RESOLVED', 'CLOSED', 'CANCELLED')),
        HoldReason     nvarchar(200)  NULL,
        AssetDown      bit            NOT NULL CONSTRAINT DF_MntTicket_Down DEFAULT (0),   -- the asset cannot be used until fixed
        RaisedBy       varchar(50)    NOT NULL,
        RaisedAt       datetime2(3)   NOT NULL CONSTRAINT DF_MntTicket_Raised DEFAULT (sysutcdatetime()),
        ContactPhone   varchar(20)    NULL,
        AssignedTo     varchar(50)    NULL,
        AssignedAt     datetime2(3)   NULL,
        RespondedAt    datetime2(3)   NULL,         -- first time a technician started or wrote back
        ResolvedAt     datetime2(3)   NULL,
        ResolvedBy     varchar(50)    NULL,
        Resolution     nvarchar(1000) NULL,
        Cause          nvarchar(300)  NULL,
        ByVendor       bit            NOT NULL CONSTRAINT DF_MntTicket_Vendor DEFAULT (0),   -- fixed by the AMC / warranty vendor
        VendorCallNo   nvarchar(60)   NULL,
        ClosedAt       datetime2(3)   NULL,
        ClosedBy       varchar(50)    NULL,
        Rating         tinyint        NULL CONSTRAINT CK_MntTicket_Rating CHECK (Rating BETWEEN 1 AND 5),
        Feedback       nvarchar(300)  NULL,
        RespondBy      datetime2(3)   NOT NULL,     -- SLA
        ResolveBy      datetime2(3)   NOT NULL,
        PpmDue         date           NULL,         -- PPM jobs: the date it was due
        LabourCost     decimal(16,2)  NULL,
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_MntTicket_At DEFAULT (sysutcdatetime()),
        UpdatedAt      datetime2(3)   NULL,
        UpdatedBy      varchar(50)    NULL
    );
    CREATE INDEX IX_MntTicket_Queue ON mnt.Ticket (VerticalCode, Status, Priority);
    CREATE INDEX IX_MntTicket_Asset ON mnt.Ticket (AssetId, RaisedAt DESC);
    CREATE INDEX IX_MntTicket_Raiser ON mnt.Ticket (RaisedBy, RaisedAt DESC);
    CREATE INDEX IX_MntTicket_Assignee ON mnt.Ticket (AssignedTo, Status);
    -- one open PPM job per asset and due date
    CREATE UNIQUE INDEX UX_MntTicket_Ppm ON mnt.Ticket (AssetId, PpmDue) WHERE Kind = 'PPM';
END
GO
IF OBJECT_ID('mnt.TicketEvent') IS NULL
BEGIN
    CREATE TABLE mnt.TicketEvent (
        EventId      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_MntTicketEvent PRIMARY KEY,
        TicketId     bigint         NOT NULL CONSTRAINT FK_MntTicketEvent_Ticket REFERENCES mnt.Ticket (TicketId),
        At           datetime2(3)   NOT NULL CONSTRAINT DF_MntTicketEvent_At DEFAULT (sysutcdatetime()),
        Kind         varchar(10)    NOT NULL,   -- RAISED, ASSIGNED, STATUS, NOTE, PART, RESOLVED, CLOSED, REOPENED, RATED
        Text         nvarchar(1000) NOT NULL,
        By_          varchar(50)    NOT NULL
    );
    CREATE INDEX IX_MntTicketEvent_Ticket ON mnt.TicketEvent (TicketId, At);
END
GO
IF OBJECT_ID('mnt.TicketPart') IS NULL
    CREATE TABLE mnt.TicketPart (
        PartId       bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_MntTicketPart PRIMARY KEY,
        TicketId     bigint         NOT NULL CONSTRAINT FK_MntTicketPart_Ticket REFERENCES mnt.Ticket (TicketId),
        StoreId      int            NOT NULL CONSTRAINT FK_MntTicketPart_Store REFERENCES scm.Store (StoreId),
        ItemId       int            NOT NULL CONSTRAINT FK_MntTicketPart_Item REFERENCES scm.Item (ItemId),
        Qty          decimal(14,3)  NOT NULL,
        Value        decimal(16,2)  NOT NULL,
        IssuedAt     datetime2(3)   NOT NULL CONSTRAINT DF_MntTicketPart_At DEFAULT (sysutcdatetime()),
        IssuedBy     varchar(50)    NOT NULL,
        CONSTRAINT CK_MntTicketPart_Qty CHECK (Qty > 0)
    );
GO
IF OBJECT_ID('mnt.Sla') IS NULL
    CREATE TABLE mnt.Sla (
        VerticalCode   varchar(10)  NOT NULL CONSTRAINT FK_MntSla_Vertical REFERENCES ast.Vertical (Code),
        Priority       varchar(2)   NOT NULL,
        RespondMinutes int          NOT NULL,
        ResolveMinutes int          NOT NULL,
        CONSTRAINT PK_MntSla PRIMARY KEY (VerticalCode, Priority)
    );
GO
IF OBJECT_ID('mnt.TeamMember') IS NULL
    CREATE TABLE mnt.TeamMember (
        VerticalCode varchar(10)  NOT NULL CONSTRAINT FK_MntTeam_Vertical REFERENCES ast.Vertical (Code),
        UserId       int          NOT NULL CONSTRAINT FK_MntTeam_User REFERENCES sec.AppUser (UserId),
        IsLead       bit          NOT NULL CONSTRAINT DF_MntTeam_Lead DEFAULT (0),
        CONSTRAINT PK_MntTeamMember PRIMARY KEY (VerticalCode, UserId)
    );
GO

/* ================================================================ starting data */
MERGE ast.Vertical AS t
USING (VALUES
    ('BME', N'Biomedical engineering', N'Medical equipment: monitors, ventilators, pumps, imaging, lab and OT equipment', 10),
    ('IT',  N'IT', N'Computers, printers, network, servers, phones and software', 20),
    ('ENG', N'Engineering and maintenance', N'Electrical, plumbing, civil, air-conditioning, lifts, DG sets, medical gases', 30),
    ('HK',  N'Housekeeping and furniture', N'Beds, furniture, trolleys, wheelchairs, laundry and kitchen equipment', 40),
    ('TRN', N'Transport', N'Ambulances and other vehicles', 50)
) AS s (Code, Name, Description, SortOrder)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, Name, Description, SortOrder, CreatedBy) VALUES (s.Code, s.Name, s.Description, s.SortOrder, 'change-039');

IF NOT EXISTS (SELECT 1 FROM ast.Category)
    INSERT ast.Category (VerticalCode, Name, PpmMonths, LifeYears, Criticality, CreatedBy) VALUES
    ('BME', N'Patient monitor', 6, 8, 'HIGH', 'change-039'), ('BME', N'Ventilator', 3, 10, 'HIGH', 'change-039'),
    ('BME', N'Infusion / syringe pump', 6, 7, 'HIGH', 'change-039'), ('BME', N'Defibrillator', 3, 8, 'HIGH', 'change-039'),
    ('BME', N'ECG machine', 6, 8, 'MEDIUM', 'change-039'), ('BME', N'Imaging (X-ray, CT, MRI, USG)', 3, 10, 'HIGH', 'change-039'),
    ('BME', N'Laboratory analyser', 3, 8, 'HIGH', 'change-039'), ('BME', N'OT equipment', 3, 10, 'HIGH', 'change-039'),
    ('BME', N'Dialysis machine', 3, 8, 'HIGH', 'change-039'), ('BME', N'Other medical equipment', 12, 8, 'MEDIUM', 'change-039'),
    ('IT', N'Desktop computer', 12, 5, 'MEDIUM', 'change-039'), ('IT', N'Laptop', 12, 4, 'MEDIUM', 'change-039'),
    ('IT', N'Printer', 6, 5, 'LOW', 'change-039'), ('IT', N'Network switch / router / Wi-Fi', 12, 7, 'HIGH', 'change-039'),
    ('IT', N'Server and storage', 6, 6, 'HIGH', 'change-039'), ('IT', N'UPS', 6, 5, 'HIGH', 'change-039'),
    ('IT', N'Phone / handheld', NULL, 4, 'LOW', 'change-039'),
    ('ENG', N'DG set', 1, 15, 'HIGH', 'change-039'), ('ENG', N'Lift', 1, 20, 'HIGH', 'change-039'),
    ('ENG', N'Air-conditioning / HVAC', 3, 12, 'HIGH', 'change-039'), ('ENG', N'Electrical panel / transformer', 6, 25, 'HIGH', 'change-039'),
    ('ENG', N'Pump / water system', 3, 10, 'MEDIUM', 'change-039'), ('ENG', N'Medical gas plant', 1, 20, 'HIGH', 'change-039'),
    ('ENG', N'Fire safety', 3, 10, 'HIGH', 'change-039'), ('ENG', N'Other engineering', 12, 10, 'MEDIUM', 'change-039'),
    ('HK', N'Patient bed', 12, 10, 'MEDIUM', 'change-039'), ('HK', N'Furniture', NULL, 10, 'LOW', 'change-039'),
    ('HK', N'Trolley / wheelchair / stretcher', 12, 7, 'LOW', 'change-039'), ('HK', N'Laundry and kitchen equipment', 6, 10, 'MEDIUM', 'change-039'),
    ('TRN', N'Ambulance', 3, 8, 'HIGH', 'change-039'), ('TRN', N'Other vehicle', 6, 8, 'MEDIUM', 'change-039');

-- Response / resolution: P1 critical (patient care stopped), P2 high, P3 normal, P4 low.
INSERT mnt.Sla (VerticalCode, Priority, RespondMinutes, ResolveMinutes)
SELECT v.Code, p.Priority, p.R, p.F FROM ast.Vertical v
CROSS JOIN (VALUES ('P1', 15, 240), ('P2', 60, 480), ('P3', 240, 1440), ('P4', 1440, 4320)) p (Priority, R, F)
WHERE NOT EXISTS (SELECT 1 FROM mnt.Sla s WHERE s.VerticalCode = v.Code AND s.Priority = p.Priority);
GO

/* ================================================================ permissions and roles */
MERGE sec.Permission AS t
USING (VALUES
    ('assets.view',   'ASSETS', N'See the asset register', 10),
    ('assets.manage', 'ASSETS', N'Add and change assets, asset categories and Stores items that are assets', 20),
    ('mnt.work',      'MAINT',  N'Work on complaints and maintenance jobs of their team', 10),
    ('mnt.manage',    'MAINT',  N'Assign jobs, set teams and response times, plan preventive maintenance', 20)
) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);

MERGE sec.Role AS t
USING (VALUES
    ('MAINT_TECH', N'Maintenance technician', N'Engineer or technician in Biomedical, IT, Engineering, Housekeeping or Transport: works on the team''s jobs'),
    ('MAINT_SUP',  N'Maintenance supervisor', N'Head of a maintenance team: assigns jobs, keeps the asset register, plans preventive maintenance')
) AS s (Code, Name, Description)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, Name, Description, IsSystem, CreatedBy) VALUES (s.Code, s.Name, s.Description, 1, 'change-039');

INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode FROM sec.Role r JOIN sec.Permission p ON
       (r.Code = 'ADMIN' AND p.ModuleCode IN ('ASSETS', 'MAINT'))
    OR (r.Code = 'MAINT_TECH' AND p.PermissionCode IN ('assets.view', 'mnt.work'))
    OR (r.Code = 'MAINT_SUP' AND p.PermissionCode IN ('assets.view', 'assets.manage', 'mnt.work', 'mnt.manage'))
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO

PRINT 'Change 039 (Asset Management, Complaints & Maintenance) applied.';
GO
