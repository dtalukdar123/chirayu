/* Change 098: sample collection — dispatch to the lab and home collection.
   - lab.Sample gets CollectedPoint (the collection room, ward or "Home HV/…") and HomeVisitId (a sample taken on a home visit).
   - lab.Dispatch (D yyMMdd + 3 digits): a bag or box of collected samples sent from a collection point to the lab,
     carried by a porter or courier, with the box temperature; the lab receives it sample by sample.
   - lab.DispatchSample: each sample in the bag: SENT → RECEIVED, MISSING (not in the bag when the lab closed receiving)
     or REJECTED. A sample goes in one dispatch only.
   Home collection uses the home visits of change 088 (service SAMPLE). */

IF COL_LENGTH('lab.Sample', 'CollectedPoint') IS NULL
    ALTER TABLE lab.Sample ADD CollectedPoint nvarchar(40) NULL, HomeVisitId bigint NULL;
GO

IF OBJECT_ID('lab.Dispatch') IS NULL
BEGIN
    CREATE TABLE lab.Dispatch (
        DispatchId   bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_LabDispatch PRIMARY KEY,
        DispatchNo   varchar(20)    NOT NULL CONSTRAINT UQ_LabDispatch_No UNIQUE,
        FacilityId   int            NOT NULL CONSTRAINT FK_LabDispatch_Facility REFERENCES core.Facility (FacilityId),
        FromPoint    nvarchar(40)   NOT NULL,
        CarriedBy    nvarchar(80)   NULL,
        BoxTemp      nvarchar(20)   NULL,
        Note         nvarchar(300)  NULL,
        Status       varchar(10)    NOT NULL CONSTRAINT DF_LabDispatch_Status DEFAULT ('SENT')
                     CONSTRAINT CK_LabDispatch_Status CHECK (Status IN ('SENT', 'PARTIAL', 'RECEIVED')),
        SentAt       datetime2(3)   NOT NULL CONSTRAINT DF_LabDispatch_At DEFAULT (sysutcdatetime()),
        SentBy       varchar(50)    NOT NULL,
        ReceivedAt   datetime2(3)   NULL,
        ReceivedBy   varchar(50)    NULL,
        ReceiveNote  nvarchar(300)  NULL
    );
    CREATE INDEX IX_LabDispatch_Open ON lab.Dispatch (FacilityId, Status, SentAt DESC);
END
GO

IF OBJECT_ID('lab.DispatchSample') IS NULL
BEGIN
    CREATE TABLE lab.DispatchSample (
        DispatchId  bigint        NOT NULL CONSTRAINT FK_LabDispatchSample_Dispatch REFERENCES lab.Dispatch (DispatchId),
        SampleId    bigint        NOT NULL CONSTRAINT FK_LabDispatchSample_Sample REFERENCES lab.Sample (SampleId),
        Status      varchar(10)   NOT NULL CONSTRAINT DF_LabDispatchSample_Status DEFAULT ('SENT')
                    CONSTRAINT CK_LabDispatchSample_Status CHECK (Status IN ('SENT', 'RECEIVED', 'MISSING', 'REJECTED')),
        ReceivedAt  datetime2(3)  NULL,
        ReceivedBy  varchar(50)   NULL,
        CONSTRAINT PK_LabDispatchSample PRIMARY KEY (DispatchId, SampleId),
        CONSTRAINT UQ_LabDispatchSample_Sample UNIQUE (SampleId)
    );
END
GO

PRINT 'Change 098 done: sample dispatch to the lab, home collection.';
