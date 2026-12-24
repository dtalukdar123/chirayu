/* =====================================================================
   Change 093: bed booking, pre-authorisation, retained beds.
     ipd.BedBooking (BKG/26-27/000001): a planned admission: who, when, which kind of bed (or one bed), for whom.
       A booked bed is held for others from 4 hours before the expected time to 6 hours after it.
       Admitting the patient from the booking closes it.
     ipd.BedRetention: the bed a patient leaves for a while (ICU, OT, dialysis) kept for their return.
       Nobody else is put in it until it is released (by hand, by the patient coming back, or at discharge).
     ipd.PreAuth (PA/26-27/000001) and ipd.PreAuthEvent: cashless approval from the insurer, TPA, company or scheme:
       sent, query and reply, approved (initial), enhancement asked and approved, final approval, rejected; the timeline.
     Permission ipd.preauth (Admissions: pre-authorisation), for roles that admit.
   Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF OBJECT_ID('ipd.BedBooking') IS NULL
BEGIN
    CREATE TABLE ipd.BedBooking (
        BookingId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BedBooking PRIMARY KEY,
        FacilityId    int            NOT NULL CONSTRAINT FK_BedBooking_Facility REFERENCES core.Facility (FacilityId),
        BookingNo     varchar(30)    NOT NULL CONSTRAINT UQ_BedBooking_No UNIQUE,
        PatientId     bigint         NOT NULL CONSTRAINT FK_BedBooking_Patient REFERENCES pat.Patient (PatientId),
        AdviceId      bigint         NULL,
        ExpectedAt    datetime2(3)   NOT NULL,          -- UTC
        ExpectedDays  smallint       NULL,
        WardClassCode varchar(20)    NULL,
        BedTypeId     int            NULL CONSTRAINT FK_BedBooking_BedType REFERENCES ipd.BedType (BedTypeId),
        BedId         int            NULL CONSTRAINT FK_BedBooking_Bed REFERENCES ipd.Bed (BedId),     -- one bed held, if chosen
        DoctorId      int            NULL CONSTRAINT FK_BedBooking_Doctor REFERENCES opd.Doctor (DoctorId),
        DepartmentId  int            NULL CONSTRAINT FK_BedBooking_Dept REFERENCES core.Department (DepartmentId),
        Purpose       nvarchar(200)  NULL,              -- surgery or treatment planned
        Notes         nvarchar(300)  NULL,
        Status        varchar(10)    NOT NULL CONSTRAINT DF_BedBooking_Status DEFAULT ('BOOKED')
                      CONSTRAINT CK_BedBooking_Status CHECK (Status IN ('BOOKED', 'ADMITTED', 'CANCELLED', 'NOSHOW')),
        AdmissionId   bigint         NULL CONSTRAINT FK_BedBooking_Admission REFERENCES ipd.Admission (AdmissionId),
        CloseReason   nvarchar(200)  NULL,
        ClosedAt      datetime2(3)   NULL,
        ClosedBy      varchar(50)    NULL,
        CreatedAt     datetime2(3)   NOT NULL CONSTRAINT DF_BedBooking_At DEFAULT (sysutcdatetime()),
        CreatedBy     varchar(50)    NOT NULL,
        UpdatedAt     datetime2(3)   NULL,
        UpdatedBy     varchar(50)    NULL
    );
    CREATE INDEX IX_BedBooking_Status ON ipd.BedBooking (FacilityId, Status, ExpectedAt);
    CREATE INDEX IX_BedBooking_Bed ON ipd.BedBooking (BedId, Status);
END
GO
IF OBJECT_ID('ipd.BedRetention') IS NULL
BEGIN
    CREATE TABLE ipd.BedRetention (
        RetentionId   bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BedRetention PRIMARY KEY,
        BedId         int            NOT NULL CONSTRAINT FK_BedRetention_Bed REFERENCES ipd.Bed (BedId),
        AdmissionId   bigint         NOT NULL CONSTRAINT FK_BedRetention_Admission REFERENCES ipd.Admission (AdmissionId),
        Reason        nvarchar(200)  NOT NULL,
        FromAt        datetime2(3)   NOT NULL CONSTRAINT DF_BedRetention_From DEFAULT (sysutcdatetime()),
        RetainedBy    varchar(50)    NOT NULL,
        ReleasedAt    datetime2(3)   NULL,
        ReleasedBy    varchar(50)    NULL,
        ReleaseReason nvarchar(200)  NULL
    );
    CREATE UNIQUE INDEX UX_BedRetention_Open ON ipd.BedRetention (BedId) WHERE ReleasedAt IS NULL;   -- one hold per bed
    CREATE INDEX IX_BedRetention_Admission ON ipd.BedRetention (AdmissionId, ReleasedAt);
END
GO
IF OBJECT_ID('ipd.PreAuth') IS NULL
BEGIN
    CREATE TABLE ipd.PreAuth (
        PreAuthId      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PreAuth PRIMARY KEY,
        FacilityId     int            NOT NULL CONSTRAINT FK_PreAuth_Facility REFERENCES core.Facility (FacilityId),
        PreAuthNo      varchar(30)    NOT NULL CONSTRAINT UQ_PreAuth_No UNIQUE,
        PatientId      bigint         NOT NULL CONSTRAINT FK_PreAuth_Patient REFERENCES pat.Patient (PatientId),
        AdmissionId    bigint         NULL CONSTRAINT FK_PreAuth_Admission REFERENCES ipd.Admission (AdmissionId),
        BookingId      bigint         NULL CONSTRAINT FK_PreAuth_Booking REFERENCES ipd.BedBooking (BookingId),
        PayerType      varchar(10)    NOT NULL,          -- INS, CORP, GOV
        PayerId        int            NULL CONSTRAINT FK_PreAuth_Payer REFERENCES core.Payer (PayerId),
        SchemeCode     varchar(20)    NULL,
        PolicyNumber   nvarchar(60)   NULL,
        MemberId       nvarchar(60)   NULL,
        PayerRef       nvarchar(60)   NULL,              -- the insurer's / TPA's claim or approval number
        Diagnosis      nvarchar(300)  NULL,
        Treatment      nvarchar(300)  NULL,
        ExpectedDays   smallint       NULL,
        RequestedAmount decimal(12,2) NOT NULL CONSTRAINT DF_PreAuth_Requested DEFAULT (0),
        ApprovedAmount decimal(12,2)  NOT NULL CONSTRAINT DF_PreAuth_Approved DEFAULT (0),
        Status         varchar(12)    NOT NULL CONSTRAINT DF_PreAuth_Status DEFAULT ('DRAFT')
                       CONSTRAINT CK_PreAuth_Status CHECK (Status IN ('DRAFT', 'SENT', 'QUERY', 'APPROVED', 'ENHANCEMENT', 'FINAL', 'REJECTED', 'CANCELLED')),
        ValidTill      date           NULL,
        LastEventAt    datetime2(3)   NULL,
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_PreAuth_At DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL
    );
    CREATE INDEX IX_PreAuth_Status ON ipd.PreAuth (FacilityId, Status);
    CREATE INDEX IX_PreAuth_Admission ON ipd.PreAuth (AdmissionId);
END
GO
IF OBJECT_ID('ipd.PreAuthEvent') IS NULL
BEGIN
    CREATE TABLE ipd.PreAuthEvent (
        EventId    bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PreAuthEvent PRIMARY KEY,
        PreAuthId  bigint         NOT NULL CONSTRAINT FK_PreAuthEvent_PreAuth REFERENCES ipd.PreAuth (PreAuthId),
        Kind       varchar(16)    NOT NULL CONSTRAINT CK_PreAuthEvent_Kind CHECK (Kind IN ('CREATED', 'SENT', 'QUERY', 'REPLY', 'APPROVED', 'ENHANCE_ASKED', 'ENHANCED',
                                                                                         'FINAL_ASKED', 'FINAL', 'REJECTED', 'CANCELLED', 'NOTE')),
        Amount     decimal(12,2)  NULL,
        RefNo      nvarchar(60)   NULL,
        Note       nvarchar(500)  NULL,
        At         datetime2(3)   NOT NULL CONSTRAINT DF_PreAuthEvent_At DEFAULT (sysutcdatetime()),
        DoneBy     varchar(50)    NOT NULL
    );
    CREATE INDEX IX_PreAuthEvent_PreAuth ON ipd.PreAuthEvent (PreAuthId, At);
END
GO
MERGE sec.Permission AS t
USING (VALUES ('ipd.preauth', 'IPD', N'Admissions: pre-authorisation with insurers, TPAs and schemes')) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN MATCHED THEN UPDATE SET Name = s.Name
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT DISTINCT rp.RoleId, 'ipd.preauth' FROM sec.RolePermission rp
 WHERE rp.PermissionCode = 'ipd.admit' AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = rp.RoleId AND x.PermissionCode = 'ipd.preauth');
GO
PRINT 'Change 093 done: bed booking, pre-authorisation, retained beds.';
GO
