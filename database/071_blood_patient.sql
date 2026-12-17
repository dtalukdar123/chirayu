/* =====================================================================
   Change 071: Blood Centre, patients: in-patient requisition, processing before issue, bedside transfusion, haemovigilance.
   - bb.Request: the requisition (diagnosis, indication, Hb, platelets, INR, required by, previous transfusions and reactions,
     pregnancies, special needs, transfusion consent), the sample (collected on the ward with two identifiers, received and
     accepted or rejected by the blood centre), the patient's forward and reverse grouping, antibody screen and DAT.
   - bb.CrossMatch: the phases (immediate spin, AHG / gel), the pre-issue checklist and who took the blood; on the ward the
     bedside check by two people, start and end, vital signs (before, at 15 minutes, hourly, at the end) and volume given.
   - bb.Reaction: a transfusion reaction reported from the ward (signs, vitals, what was done) and investigated by the
     blood centre (repeat grouping, DAT, cross-match, bag culture, plasma / urine Hb), classified and reported to HvPI.
   Run after 070. Safe to run again.
   ===================================================================== */
IF COL_LENGTH('bb.Request', 'RequisitionNo') IS NULL
    ALTER TABLE bb.Request ADD
        RequisitionNo      varchar(20)    NULL,
        Diagnosis          nvarchar(200)  NULL,
        IndicationCode     varchar(20)    NULL,   -- ANAEMIA, BLEEDING, SURGERY, THROMBOCYTOPENIA, COAGULOPATHY, OBSTETRIC, OTHER
        HbGdl              decimal(4,1)   NULL,
        Platelets          int            NULL,   -- × 10³ / µL
        Inr                decimal(4,2)   NULL,
        RequiredBy         datetime2(3)   NULL,
        PrevTransfusion    bit            NULL,
        PrevTransfusionNote nvarchar(200) NULL,
        PrevReaction       bit            NULL,
        PrevReactionNote   nvarchar(200)  NULL,
        Pregnancies        smallint       NULL,
        Special            nvarchar(100)  NULL,   -- irradiated, leucodepleted, CMV negative …
        ConsentTaken       bit            NULL,
        ConsentBy          varchar(50)    NULL,
        SampleStatus       varchar(10)    NULL,   -- COLLECTED, ACCEPTED, REJECTED
        SampleCollectedAt  datetime2(3)   NULL,
        SampleCollectedBy  varchar(50)    NULL,
        SampleReceivedAt   datetime2(3)   NULL,
        SampleReceivedBy   varchar(50)    NULL,
        SampleRejectReason nvarchar(200)  NULL,
        AntiA              varchar(3)     NULL,
        AntiB              varchar(3)     NULL,
        AntiD              varchar(3)     NULL,
        ACells             varchar(3)     NULL,
        BCells             varchar(3)     NULL,
        GroupNote          nvarchar(300)  NULL,
        GroupResolvedBy    varchar(50)    NULL,
        Dat                varchar(3)     NULL,   -- NEG, POS
        AntibodyNote       nvarchar(300)  NULL;
GO
IF COL_LENGTH('bb.CrossMatch', 'IsResult') IS NULL
    ALTER TABLE bb.CrossMatch ADD
        IsResult        varchar(3)     NULL,   -- immediate spin: 0, W, 1+ … 4+
        AhgResult       varchar(3)     NULL,   -- AHG (tube) or gel card
        ChkVisual       bit            NULL,   -- no clots, haemolysis, leaks or discolouring
        ChkLabel        bit            NULL,   -- unit no., group and component match the compatibility label
        ChkExpiry       bit            NULL,
        ChkPatient      bit            NULL,   -- patient's name, UHID and group match the request
        ChkCold         bit            NULL,   -- sent in a cold box / at the right temperature
        IssuedToRole    nvarchar(60)   NULL,
        BedsideAt       datetime2(3)   NULL,
        BedsideBy       varchar(50)    NULL,
        BedsideBy2      nvarchar(100)  NULL,   -- the second person who checked
        StartedAt       datetime2(3)   NULL,
        EndedAt         datetime2(3)   NULL,
        VolumeGivenMl   smallint       NULL,
        Vitals          nvarchar(max)  NULL,   -- JSON [{phase, at, tempC, pulse, bpSys, bpDia, rr, spo2, by}]
        TransfusionNote nvarchar(300)  NULL,
        StoppedEarly    bit            NOT NULL CONSTRAINT DF_BbCrossMatch_Stopped DEFAULT (0);
GO
IF OBJECT_ID('bb.Reaction') IS NULL
BEGIN
    CREATE TABLE bb.Reaction (
        ReactionId        bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BbReaction PRIMARY KEY,
        CrossMatchId      bigint         NOT NULL CONSTRAINT FK_BbReaction_CrossMatch REFERENCES bb.CrossMatch (CrossMatchId),
        RequestId         bigint         NOT NULL,
        ReportedAt        datetime2(3)   NOT NULL CONSTRAINT DF_BbReaction_At DEFAULT (sysutcdatetime()),
        ReportedBy        varchar(50)    NOT NULL,
        Symptoms          varchar(300)   NOT NULL,   -- codes, comma separated
        OnsetMinutes      smallint       NULL,
        TempC             decimal(4,1)   NULL,
        Pulse             smallint       NULL,
        BpSys             smallint       NULL,
        BpDia             smallint       NULL,
        Rr                smallint       NULL,
        Spo2              smallint       NULL,
        TransfusionStopped bit           NOT NULL,
        VolumeGivenMl     smallint       NULL,
        ActionTaken       nvarchar(500)  NOT NULL,
        PostGroup         varchar(5)     NULL,
        PostDat           varchar(3)     NULL,
        RepeatXm          varchar(12)    NULL,   -- COMPATIBLE, INCOMPATIBLE
        BagCulture        varchar(10)    NULL,   -- STERILE, GROWTH, PENDING
        PlasmaHb          nvarchar(30)   NULL,
        UrineHb           nvarchar(30)   NULL,
        InvestigationNote nvarchar(500)  NULL,
        ReactionType      varchar(20)    NULL,   -- FEBRILE, ALLERGIC, ANAPHYLAXIS, AHTR, DHTR, TACO, TRALI, TAD, SEPSIS, HYPOTENSIVE, OTHER
        Severity          varchar(10)    NULL,   -- MILD, MODERATE, SEVERE, DEATH
        Imputability      varchar(12)    NULL,   -- DEFINITE, PROBABLE, POSSIBLE, UNLIKELY, EXCLUDED
        Outcome           varchar(12)    NULL,   -- RECOVERED, SEQUELAE, DEATH, UNKNOWN
        HvpiReported      bit            NULL,
        HvpiRef           varchar(40)    NULL,
        HvpiDate          date           NULL,
        ClosedAt          datetime2(3)   NULL,
        ClosedBy          varchar(50)    NULL
    );
    CREATE INDEX IX_BbReaction_Open ON bb.Reaction (ClosedAt, ReportedAt);
END
GO
PRINT 'Change 071 done: blood centre patient side.';
GO
