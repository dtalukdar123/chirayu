/* =====================================================================
   Change 074: Voice and AI scribe on the OP consultation.
   - Dictation into any note box uses the browser's own speech recognition (nothing stored here).
   - The AI scribe listens to the doctor–patient conversation (with the patient's consent, ticked by the doctor
     each time), then an AI service (Claude, OpenAI or Gemini: appsettings "Ai") turns it into vitals,
     complaints, history, examination, impression, diagnoses, medicines, tests, advice and follow-up.
     The doctor reviews every suggestion before it goes into the note.
   - emr.ScribeSession keeps the consent, the conversation text and what the AI suggested, per visit.
     Only the patient's age and sex go to the AI service with the conversation: no name, UHID or mobile.
   Run after 073. Safe to run again.
   ===================================================================== */
IF OBJECT_ID('emr.ScribeSession') IS NULL
BEGIN
    CREATE TABLE emr.ScribeSession (
        SessionId      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_EmrScribeSession PRIMARY KEY,
        VisitId        bigint         NOT NULL CONSTRAINT FK_EmrScribe_Visit REFERENCES opd.Visit (VisitId),
        ConsentBy      varchar(50)    NOT NULL,      -- the doctor who confirmed the patient agreed
        ConsentAt      datetime2(3)   NOT NULL,
        ConsentNote    nvarchar(200)  NULL,          -- e.g. "consent given by son (patient unwell)"
        Language       varchar(10)    NOT NULL,      -- en-IN, hi-IN …
        Transcript     nvarchar(max)  NOT NULL,      -- as the browser heard it
        Provider       varchar(12)    NOT NULL,      -- ANTHROPIC, OPENAI, GEMINI, PRACTICE
        Model          varchar(80)    NULL,
        Result         nvarchar(max)  NULL,          -- what the AI suggested (JSON)
        Error          nvarchar(500)  NULL,
        Seconds        int            NULL,          -- how long the AI took
        InputTokens    int            NULL,
        OutputTokens   int            NULL,
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_EmrScribe_At DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL
    );
    CREATE INDEX IX_EmrScribe_Visit ON emr.ScribeSession (VisitId, CreatedAt DESC);
END
GO
PRINT 'Change 074 done: voice and AI scribe.';
GO
