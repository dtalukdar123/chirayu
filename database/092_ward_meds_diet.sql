/* =====================================================================
   Change 092: the ward's drug requests and returns, and diet status.
     ipd.PharmacyIndent gains ReceivedAt / ReceivedBy: the ward confirms it got what the pharmacy issued.
     ipd.PharmacyIssue gains ReturnedQty: how much of each issued batch came back.
     ipd.PharmacyReturn / ipd.PharmacyReturnLine (RTN/26-27/000001): medicines the ward sends back to the pharmacy,
       line by issued batch. The pharmacy accepts all or part (stock goes back to the batch; the IP account charge
       comes down, or for medicines paid at the pharmacy a refund is raised for approval) or rejects the return.
     nur.DietOrder: the patient's diet now (and before): type, notes, nil by mouth until when.
     Lookup DIET_TYPE.
   Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF COL_LENGTH('ipd.PharmacyIndent', 'ReceivedAt') IS NULL
    ALTER TABLE ipd.PharmacyIndent ADD ReceivedAt datetime2(3) NULL, ReceivedBy varchar(50) NULL;
IF COL_LENGTH('ipd.PharmacyIssue', 'ReturnedQty') IS NULL
    ALTER TABLE ipd.PharmacyIssue ADD ReturnedQty int NOT NULL CONSTRAINT DF_PharmacyIssue_Returned DEFAULT (0);
GO
IF OBJECT_ID('ipd.PharmacyReturn') IS NULL
BEGIN
    CREATE TABLE ipd.PharmacyReturn (
        ReturnId     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PharmacyReturn PRIMARY KEY,
        FacilityId   int            NOT NULL CONSTRAINT FK_PharmacyReturn_Facility REFERENCES core.Facility (FacilityId),
        ReturnNo     varchar(30)    NOT NULL CONSTRAINT UQ_PharmacyReturn_No UNIQUE,
        AdmissionId  bigint         NOT NULL CONSTRAINT FK_PharmacyReturn_Admission REFERENCES ipd.Admission (AdmissionId),
        PatientId    bigint         NOT NULL CONSTRAINT FK_PharmacyReturn_Patient REFERENCES pat.Patient (PatientId),
        StoreId      int            NOT NULL CONSTRAINT FK_PharmacyReturn_Store REFERENCES scm.Store (StoreId),
        Reason       nvarchar(200)  NOT NULL,
        Status       varchar(10)    NOT NULL CONSTRAINT DF_PharmacyReturn_Status DEFAULT ('REQUESTED')
                     CONSTRAINT CK_PharmacyReturn_Status CHECK (Status IN ('REQUESTED', 'ACCEPTED', 'PARTIAL', 'REJECTED', 'CANCELLED')),
        RequestedAt  datetime2(3)   NOT NULL CONSTRAINT DF_PharmacyReturn_At DEFAULT (sysutcdatetime()),
        RequestedBy  varchar(50)    NOT NULL,
        DecidedAt    datetime2(3)   NULL,
        DecidedBy    varchar(50)    NULL,
        DecisionNote nvarchar(200)  NULL,
        CreditAmount decimal(12,2)  NOT NULL CONSTRAINT DF_PharmacyReturn_Credit DEFAULT (0),   -- off the IP account
        RefundAmount decimal(12,2)  NOT NULL CONSTRAINT DF_PharmacyReturn_Refund DEFAULT (0)    -- raised as refunds (paid at the pharmacy)
    );
    CREATE INDEX IX_PharmacyReturn_Store ON ipd.PharmacyReturn (StoreId, Status);
    CREATE INDEX IX_PharmacyReturn_Admission ON ipd.PharmacyReturn (AdmissionId);
END
GO
IF OBJECT_ID('ipd.PharmacyReturnLine') IS NULL
BEGIN
    CREATE TABLE ipd.PharmacyReturnLine (
        LineId       bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_PharmacyReturnLine PRIMARY KEY,
        ReturnId     bigint         NOT NULL CONSTRAINT FK_PharmacyReturnLine_Return REFERENCES ipd.PharmacyReturn (ReturnId),
        IssueId      bigint         NOT NULL CONSTRAINT FK_PharmacyReturnLine_Issue REFERENCES ipd.PharmacyIssue (IssueId),
        ItemName     nvarchar(200)  NOT NULL,
        Qty          int            NOT NULL CONSTRAINT CK_PharmacyReturnLine_Qty CHECK (Qty BETWEEN 1 AND 999),
        AcceptedQty  int            NULL,
        Amount       decimal(12,2)  NOT NULL CONSTRAINT DF_PharmacyReturnLine_Amount DEFAULT (0),   -- value of what was accepted, after the line's discount
        Note         nvarchar(200)  NULL
    );
    CREATE INDEX IX_PharmacyReturnLine_Return ON ipd.PharmacyReturnLine (ReturnId);
    CREATE INDEX IX_PharmacyReturnLine_Issue ON ipd.PharmacyReturnLine (IssueId);
END
GO
IF OBJECT_ID('nur.DietOrder') IS NULL
BEGIN
    CREATE TABLE nur.DietOrder (
        DietOrderId  bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_DietOrder PRIMARY KEY,
        AdmissionId  bigint         NOT NULL CONSTRAINT FK_DietOrder_Admission REFERENCES ipd.Admission (AdmissionId),
        DietCode     varchar(20)    NOT NULL,
        Notes        nvarchar(300)  NULL,
        NpoUntil     datetime2(3)   NULL,     -- nil by mouth: until when, if known (UTC)
        StartAt      datetime2(3)   NOT NULL CONSTRAINT DF_DietOrder_Start DEFAULT (sysutcdatetime()),
        OrderedBy    varchar(50)    NOT NULL,
        EndAt        datetime2(3)   NULL,
        EndedBy      varchar(50)    NULL
    );
    CREATE INDEX IX_DietOrder_Admission ON nur.DietOrder (AdmissionId, EndAt);
END
GO
IF NOT EXISTS (SELECT 1 FROM core.LookupType WHERE TypeCode = 'DIET_TYPE')
    INSERT core.LookupType (TypeCode, Name, IsSystem) VALUES ('DIET_TYPE', N'Diet types', 1);
MERGE core.LookupValue AS t
USING (VALUES
    ('NORMAL',   N'Normal',              10),
    ('SOFT',     N'Soft',                20),
    ('LIQUID',   N'Full liquid',         30),
    ('CLEAR',    N'Clear liquid',        40),
    ('DIABETIC', N'Diabetic',            50),
    ('LOWSALT',  N'Low salt',            60),
    ('CARDIAC',  N'Cardiac',             70),
    ('RENAL',    N'Renal',               80),
    ('HIGHPROT', N'High protein',        90),
    ('BLAND',    N'Bland',               100),
    ('RT',       N'Ryle''s tube feed',   110),
    ('NPO',      N'Nil by mouth',        120)) AS s (Code, Name, SortOrder)
ON t.TypeCode = 'DIET_TYPE' AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, CreatedBy) VALUES ('DIET_TYPE', s.Code, s.Name, s.SortOrder, 'system');
GO
PRINT 'Change 092 done: ward drug requests and returns, diet status.';
GO
