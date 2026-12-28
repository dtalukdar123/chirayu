/* =====================================================================
   Change 114: Operation Theatre.
     ot.Theatre       the theatres (major, minor, cath lab...), each with the service its time is charged at
                      (none: the OT_ROOM service, per hour)
     ot.Setting       per unit: anaesthesia and assistant fees as % of the surgeon's fee, the least OT time charged
     ot.Surgery       a surgery (SRG/26-27/000001): patient and admission, procedure (a service or typed), side, urgency,
                      diagnosis, surgeon, assistant, anaesthetist, anaesthesia, planned date and time needed;
                      REQUESTED -> SCHEDULED (theatre, start, end) -> IN_OT -> DONE, or CANCELLED / POSTPONED;
                      times in and out, anaesthesia, incision and closure; operative notes, findings, implants, blood loss,
                      post-op orders; when it was billed.
     ot.SurgeryStaff  scrub and circulating nurses, technicians (names)
     ot.Checklist     the WHO surgical safety checklist: sign in, time out, sign out (answers kept as JSON)
     ot.SurgeryIndent pharmacy requests made from the theatre (OT consumables), charged to the patient's IP account
   Services OT_ROOM (OT charges, per hour), OT_ANAES (anaesthesia charges) and OT_ASSIST (assistant surgeon's fee), group SURG.
   IP charges posted from the theatre carry Source OT. Permissions ot.view, ot.request (surgeons), ot.schedule (OT desk),
   ot.nurse (checklist, times, notes, consumables), ot.bill (post surgery charges). Role OT_NURSE.
   Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF SCHEMA_ID('ot') IS NULL EXEC('CREATE SCHEMA ot');
GO
IF OBJECT_ID('ot.Theatre') IS NULL
BEGIN
    CREATE TABLE ot.Theatre (
        TheatreId    int IDENTITY(1,1) NOT NULL CONSTRAINT PK_OtTheatre PRIMARY KEY,
        FacilityId   int            NOT NULL CONSTRAINT FK_OtTheatre_Facility REFERENCES core.Facility (FacilityId),
        Code         varchar(20)    NOT NULL,
        Name         nvarchar(80)   NOT NULL,
        Kind         varchar(10)    NOT NULL CONSTRAINT DF_OtTheatre_Kind DEFAULT ('MAJOR') CONSTRAINT CK_OtTheatre_Kind CHECK (Kind IN ('MAJOR', 'MINOR', 'CATH', 'DAYCARE')),
        ServiceId    int            NULL CONSTRAINT FK_OtTheatre_Service REFERENCES bill.Service (ServiceId),
        SortOrder    smallint       NOT NULL CONSTRAINT DF_OtTheatre_Sort DEFAULT (0),
        IsActive     bit            NOT NULL CONSTRAINT DF_OtTheatre_Active DEFAULT (1),
        CreatedAt    datetime2(3)   NOT NULL CONSTRAINT DF_OtTheatre_At DEFAULT (sysutcdatetime()),
        CreatedBy    varchar(50)    NOT NULL,
        CONSTRAINT UQ_OtTheatre_Code UNIQUE (FacilityId, Code)
    );
END
GO
IF OBJECT_ID('ot.Setting') IS NULL
BEGIN
    CREATE TABLE ot.Setting (
        FacilityId      int           NOT NULL CONSTRAINT PK_OtSetting PRIMARY KEY CONSTRAINT FK_OtSetting_Facility REFERENCES core.Facility (FacilityId),
        AnaesthesiaPct  decimal(5,2)  NOT NULL CONSTRAINT DF_OtSetting_Anaes DEFAULT (30),
        AssistantPct    decimal(5,2)  NOT NULL CONSTRAINT DF_OtSetting_Asst DEFAULT (20),
        MinBillMinutes  int           NOT NULL CONSTRAINT DF_OtSetting_Min DEFAULT (60),
        BillStepMinutes int           NOT NULL CONSTRAINT DF_OtSetting_Step DEFAULT (30),
        UpdatedAt       datetime2(3)  NULL,
        UpdatedBy       varchar(50)   NULL,
        CONSTRAINT CK_OtSetting_Values CHECK (AnaesthesiaPct BETWEEN 0 AND 100 AND AssistantPct BETWEEN 0 AND 100 AND MinBillMinutes BETWEEN 0 AND 600 AND BillStepMinutes BETWEEN 1 AND 120)
    );
END
GO
IF OBJECT_ID('ot.Surgery') IS NULL
BEGIN
    CREATE TABLE ot.Surgery (
        SurgeryId         bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_OtSurgery PRIMARY KEY,
        FacilityId        int            NOT NULL CONSTRAINT FK_OtSurgery_Facility REFERENCES core.Facility (FacilityId),
        SurgeryNo         varchar(30)    NOT NULL CONSTRAINT UQ_OtSurgery_No UNIQUE,
        PatientId         bigint         NOT NULL CONSTRAINT FK_OtSurgery_Patient REFERENCES pat.Patient (PatientId),
        AdmissionId       bigint         NULL CONSTRAINT FK_OtSurgery_Admission REFERENCES ipd.Admission (AdmissionId),
        ProcedureServiceId int           NULL CONSTRAINT FK_OtSurgery_Service REFERENCES bill.Service (ServiceId),
        ProcedureName     nvarchar(200)  NOT NULL,
        Side              varchar(10)    NOT NULL CONSTRAINT DF_OtSurgery_Side DEFAULT ('NA') CONSTRAINT CK_OtSurgery_Side CHECK (Side IN ('NA', 'LEFT', 'RIGHT', 'BOTH')),
        Urgency           varchar(10)    NOT NULL CONSTRAINT DF_OtSurgery_Urg DEFAULT ('ELECTIVE') CONSTRAINT CK_OtSurgery_Urg CHECK (Urgency IN ('ELECTIVE', 'URGENT', 'EMERGENCY')),
        Diagnosis         nvarchar(300)  NULL,
        SurgeonId         int            NOT NULL CONSTRAINT FK_OtSurgery_Surgeon REFERENCES opd.Doctor (DoctorId),
        AssistantId       int            NULL CONSTRAINT FK_OtSurgery_Assistant REFERENCES opd.Doctor (DoctorId),
        AnaesthetistId    int            NULL CONSTRAINT FK_OtSurgery_Anaes REFERENCES opd.Doctor (DoctorId),
        AnaesthesiaType   varchar(10)    NULL CONSTRAINT CK_OtSurgery_AnaesType CHECK (AnaesthesiaType IN ('GA', 'SPINAL', 'EPIDURAL', 'BLOCK', 'LOCAL', 'SEDATION')),
        PlannedDate       date           NOT NULL,
        EstimatedMinutes  int            NOT NULL CONSTRAINT DF_OtSurgery_Est DEFAULT (60) CONSTRAINT CK_OtSurgery_Est CHECK (EstimatedMinutes BETWEEN 10 AND 1440),
        TheatreId         int            NULL CONSTRAINT FK_OtSurgery_Theatre REFERENCES ot.Theatre (TheatreId),
        ScheduledStart    datetime2(3)   NULL,   -- UTC
        ScheduledEnd      datetime2(3)   NULL,
        Status            varchar(10)    NOT NULL CONSTRAINT DF_OtSurgery_Status DEFAULT ('REQUESTED')
                          CONSTRAINT CK_OtSurgery_Status CHECK (Status IN ('REQUESTED', 'SCHEDULED', 'IN_OT', 'DONE', 'CANCELLED', 'POSTPONED')),
        ConsentTaken      bit            NOT NULL CONSTRAINT DF_OtSurgery_Consent DEFAULT (0),
        PreOpNotes        nvarchar(1000) NULL,
        InAt              datetime2(3)   NULL,
        AnaesStartAt      datetime2(3)   NULL,
        IncisionAt        datetime2(3)   NULL,
        ClosureAt         datetime2(3)   NULL,
        OutAt             datetime2(3)   NULL,
        OperativeNotes    nvarchar(4000) NULL,
        Findings          nvarchar(2000) NULL,
        Implants          nvarchar(1000) NULL,
        BloodLossMl       int            NULL,
        PostOpOrders      nvarchar(2000) NULL,
        CancelReason      nvarchar(300)  NULL,
        BilledAt          datetime2(3)   NULL,
        BilledBy          varchar(50)    NULL,
        RequestedBy       varchar(50)    NOT NULL,
        CreatedAt         datetime2(3)   NOT NULL CONSTRAINT DF_OtSurgery_At DEFAULT (sysutcdatetime()),
        UpdatedAt         datetime2(3)   NULL,
        UpdatedBy         varchar(50)    NULL,
        CONSTRAINT CK_OtSurgery_Slot CHECK ((ScheduledStart IS NULL AND ScheduledEnd IS NULL) OR (ScheduledStart IS NOT NULL AND ScheduledEnd > ScheduledStart)),
        CONSTRAINT CK_OtSurgery_Scheduled CHECK (Status IN ('REQUESTED', 'CANCELLED', 'POSTPONED') OR (TheatreId IS NOT NULL AND ScheduledStart IS NOT NULL))
    );
    CREATE INDEX IX_OtSurgery_Slot ON ot.Surgery (FacilityId, TheatreId, ScheduledStart) WHERE ScheduledStart IS NOT NULL;
    CREATE INDEX IX_OtSurgery_Status ON ot.Surgery (FacilityId, Status, PlannedDate);
    CREATE INDEX IX_OtSurgery_Admission ON ot.Surgery (AdmissionId) WHERE AdmissionId IS NOT NULL;
END
GO
IF OBJECT_ID('ot.SurgeryStaff') IS NULL
BEGIN
    CREATE TABLE ot.SurgeryStaff (
        StaffId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_OtSurgeryStaff PRIMARY KEY,
        SurgeryId   bigint         NOT NULL CONSTRAINT FK_OtSurgeryStaff_Surgery REFERENCES ot.Surgery (SurgeryId) ON DELETE CASCADE,
        Role        varchar(12)    NOT NULL CONSTRAINT CK_OtSurgeryStaff_Role CHECK (Role IN ('SCRUB', 'CIRCULATING', 'TECHNICIAN', 'OTHER')),
        Name        nvarchar(120)  NOT NULL
    );
    CREATE INDEX IX_OtSurgeryStaff_S ON ot.SurgeryStaff (SurgeryId);
END
GO
IF OBJECT_ID('ot.Checklist') IS NULL
BEGIN
    CREATE TABLE ot.Checklist (
        SurgeryId   bigint         NOT NULL CONSTRAINT FK_OtChecklist_Surgery REFERENCES ot.Surgery (SurgeryId) ON DELETE CASCADE,
        Phase       varchar(10)    NOT NULL CONSTRAINT CK_OtChecklist_Phase CHECK (Phase IN ('SIGN_IN', 'TIME_OUT', 'SIGN_OUT')),
        Answers     nvarchar(4000) NOT NULL,
        Notes       nvarchar(1000) NULL,
        DoneAt      datetime2(3)   NOT NULL CONSTRAINT DF_OtChecklist_At DEFAULT (sysutcdatetime()),
        DoneBy      varchar(50)    NOT NULL,
        CONSTRAINT PK_OtChecklist PRIMARY KEY (SurgeryId, Phase)
    );
END
GO
IF OBJECT_ID('ot.SurgeryIndent') IS NULL
BEGIN
    CREATE TABLE ot.SurgeryIndent (
        SurgeryId   bigint NOT NULL CONSTRAINT FK_OtSurgeryIndent_Surgery REFERENCES ot.Surgery (SurgeryId),
        IndentId    bigint NOT NULL CONSTRAINT FK_OtSurgeryIndent_Indent REFERENCES ipd.PharmacyIndent (IndentId),
        CONSTRAINT PK_OtSurgeryIndent PRIMARY KEY (SurgeryId, IndentId)
    );
END
GO
/* IP charges may come from the theatre */
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_BillIpCharge_Source' AND definition NOT LIKE '%''OT''%')
    ALTER TABLE bill.IpCharge DROP CONSTRAINT CK_BillIpCharge_Source;
GO
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_BillIpCharge_Source')
    ALTER TABLE bill.IpCharge ADD CONSTRAINT CK_BillIpCharge_Source CHECK (Source IN ('BED', 'VISIT', 'ORDER', 'MANUAL', 'PACKAGE', 'OPBILL', 'PHARM', 'OT'));
GO
/* the service group and the OT services, for each unit; prices are set in the service master */
IF NOT EXISTS (SELECT 1 FROM core.LookupValue WHERE TypeCode = 'SERVICE_GROUP' AND Code = 'SURG')
    INSERT core.LookupValue (TypeCode, Code, Name, SortOrder, CreatedBy) VALUES ('SERVICE_GROUP', 'SURG', N'Surgery and operation theatre', 65, 'change-114');
GO
INSERT bill.Service (FacilityId, Code, Name, GroupCode, Price, GstPercent, AllowPriceEdit, IsSystem, CreatedBy)
SELECT f.FacilityId, v.c, v.n, 'SURG', 0, 0, 1, 0, 'change-114'
  FROM core.Facility f
 CROSS JOIN (VALUES ('OT_ROOM', N'OT charges (per hour)'), ('OT_ANAES', N'Anaesthesia charges'), ('OT_ASSIST', N'Assistant surgeon''s fee')) v (c, n)
 WHERE NOT EXISTS (SELECT 1 FROM bill.Service s WHERE s.FacilityId = f.FacilityId AND s.Code = v.c);
GO
INSERT ot.Setting (FacilityId) SELECT f.FacilityId FROM core.Facility f WHERE NOT EXISTS (SELECT 1 FROM ot.Setting s WHERE s.FacilityId = f.FacilityId);
GO
MERGE sec.Permission AS t
USING (VALUES ('ot.view',     'OT', N'Operation theatre: see the OT schedule and surgeries'),
              ('ot.request',  'OT', N'Operation theatre: request a surgery'),
              ('ot.schedule', 'OT', N'Operation theatre: schedule, postpone and cancel surgeries; theatres and OT settings'),
              ('ot.nurse',    'OT', N'Operation theatre: safety checklist, times, notes and OT consumables'),
              ('ot.bill',     'OT', N'Operation theatre: post surgery charges to the IP bill')) AS s (PermissionCode, ModuleCode, Name)
ON t.PermissionCode = s.PermissionCode
WHEN MATCHED THEN UPDATE SET Name = s.Name
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name) VALUES (s.PermissionCode, s.ModuleCode, s.Name);
GO
IF NOT EXISTS (SELECT 1 FROM sec.Role WHERE Code = 'OT_NURSE')
    INSERT sec.Role (Code, Name, Description, CreatedBy) VALUES ('OT_NURSE', N'OT nurse / OT desk', N'Schedules surgeries, fills the safety checklist, times and consumables in the theatre', 'system');
GO
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.p FROM sec.Role r CROSS JOIN (VALUES ('ot.view'), ('ot.schedule'), ('ot.nurse'), ('patient.view')) p (p)
 WHERE r.Code = 'OT_NURSE' AND EXISTS (SELECT 1 FROM sec.Permission x WHERE x.PermissionCode = p.p)
   AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.p);
-- doctors who write notes can request surgery; IP billing posts the charges
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT DISTINCT rp.RoleId, v.p FROM sec.RolePermission rp
  JOIN (VALUES ('emr.write', 'ot.view'), ('emr.write', 'ot.request'), ('ipbill.manage', 'ot.view'), ('ipbill.manage', 'ot.bill')) v (src, p) ON v.src = rp.PermissionCode
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = rp.RoleId AND x.PermissionCode = v.p);
GO
PRINT 'Change 114 done: operation theatre.';
GO
