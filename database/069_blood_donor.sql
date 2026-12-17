/* =====================================================================
   Change 069: Blood Centre, the donor side in full (NBTC donor selection guidelines, Drugs and Cosmetics Rules).
   - bb.Donor        relation (S/O, D/O, W/O) and name, marital status, occupation, e-mail, full address, ID type and number
                     (last 4 digits only), donor type, regular donor / may be called, preferred contact, notes.
   - bb.Question     the donor questionnaire: each question, for whom (all / women), and what a "yes" means:
                     TEMP (deferred for N days from the date given, or from today), PERM (permanent),
                     NO_PLATELETS (donation allowed, no platelets from the bag) or NOTE (for the medical officer).
   - bb.Camp         blood donation camps: organiser, venue, date, team, target, status.
   - bb.Donation     the visit, step by step:
                       1 questionnaire and informed consent (signed on screen)  → SCREENING (or DEFERRED)
                       2 medical officer's examination (weight, Hb and method, BP, pulse, temperature, arm, decision) → FIT (bag no.) or DEFERRED
                       3 phlebotomy: bag make, lot, expiry, anticoagulant, segment no., start and end time, volume, arm, phlebotomist → COLLECTED
                       4 after donation: observation, refreshment, adverse reaction, certificate
                     A slow (> 12 min) or under / over-collected bag is flagged: no platelets / plasma from it.
   Permission bb.mo: medical officer (examines donors; releases units in part 2).
   Run after 068. Safe to run again.
   ===================================================================== */

/* ---------------- donor */
IF COL_LENGTH('bb.Donor', 'RelationType') IS NULL
    ALTER TABLE bb.Donor ADD
        RelationType   varchar(3)     NULL,     -- SO, DO, WO
        RelationName   nvarchar(150)  NULL,
        MaritalStatus  varchar(20)    NULL,     -- lookup MARITAL
        Occupation     varchar(20)    NULL,     -- lookup OCCUPATION
        Email          varchar(150)   NULL,
        City           nvarchar(80)   NULL,
        District       nvarchar(80)   NULL,
        StateCode      varchar(10)    NULL,     -- lookup STATE
        Pincode        varchar(6)     NULL,
        IdType         varchar(20)    NULL,     -- AADHAAR, VOTER, PAN, DL, PASSPORT, OTHER
        IdLast4        varchar(4)     NULL,     -- only the last 4 characters are kept
        DonorType      varchar(12)    NULL,     -- VOLUNTARY, REPLACEMENT, FAMILY, AUTOLOGOUS, APHERESIS
        MayCall        bit            NOT NULL CONSTRAINT DF_BbDonor_MayCall DEFAULT (1),
        PreferredContact varchar(10)  NULL,     -- CALL, SMS, WHATSAPP, EMAIL
        Organisation   nvarchar(150)  NULL,
        Notes          nvarchar(500)  NULL;
GO

/* ---------------- questionnaire */
IF OBJECT_ID('bb.Question') IS NULL
    CREATE TABLE bb.Question (
        Code       varchar(20)    NOT NULL CONSTRAINT PK_BbQuestion PRIMARY KEY,
        Category   varchar(12)    NOT NULL,     -- TODAY, ILLNESS, PROCEDURE, MEDICINE, RISK, WOMEN
        Text       nvarchar(300)  NOT NULL,
        TextHi     nvarchar(300)  NULL,         -- Hindi, shown under the English
        AppliesTo  char(1)        NOT NULL CONSTRAINT DF_BbQuestion_For DEFAULT ('A'),   -- A all, F women
        DeferType  varchar(12)    NOT NULL,     -- TEMP, PERM, NO_PLATELETS, NOTE
        DeferDays  int            NOT NULL CONSTRAINT DF_BbQuestion_Days DEFAULT (0),     -- TEMP: from the date given (or today); 0 = today only
        AskWhen    bit            NOT NULL CONSTRAINT DF_BbQuestion_When DEFAULT (0),     -- ask the date of the event
        SortOrder  int            NOT NULL,
        IsActive   bit            NOT NULL CONSTRAINT DF_BbQuestion_Active DEFAULT (1),
        UpdatedAt  datetime2(3)   NULL,
        UpdatedBy  varchar(50)    NULL
    );
GO
MERGE bb.Question AS t
USING (VALUES
    ('UNWELL',     'TODAY',     N'Are you feeling unwell today?',                                                               'A', 'TEMP', 0,    0, 10),
    ('NOMEAL',     'TODAY',     N'Have you NOT eaten anything in the last 4 hours?',                                           'A', 'TEMP', 0,    0, 20),
    ('NOSLEEP',    'TODAY',     N'Did you sleep less than 5 hours last night?',                                                'A', 'TEMP', 0,    0, 30),
    ('ALCOHOL',    'TODAY',     N'Have you had alcohol in the last 24 hours?',                                                 'A', 'TEMP', 1,    0, 40),
    ('FEVER',      'TODAY',     N'Fever, cold, cough, sore throat or loose motions in the last 2 weeks?',                     'A', 'TEMP', 14,   1, 50),
    ('DONATED',    'TODAY',     N'Have you given blood anywhere else in the last 3 months?',                                   'A', 'TEMP', 90,   1, 60),
    ('MALARIA',    'ILLNESS',   N'Malaria, or treatment for malaria, in the last 3 months?',                                   'A', 'TEMP', 90,   1, 110),
    ('TYPHOID',    'ILLNESS',   N'Typhoid in the last 12 months?',                                                             'A', 'TEMP', 365,  1, 120),
    ('JAUNDICE',   'ILLNESS',   N'Jaundice (hepatitis A or E, or cause not known) in the last 12 months?',                    'A', 'TEMP', 365,  1, 130),
    ('TB',         'ILLNESS',   N'Tuberculosis, treatment finished less than 2 years ago?',                                   'A', 'TEMP', 730,  1, 140),
    ('DOGBITE',    'ILLNESS',   N'Dog or animal bite, or rabies vaccine after a bite, in the last 12 months?',                'A', 'TEMP', 365,  1, 150),
    ('TRANSFUSED', 'ILLNESS',   N'Have you received blood or blood components in the last 12 months?',                        'A', 'TEMP', 365,  1, 160),
    ('HEPBC',      'ILLNESS',   N'Have you ever had hepatitis B or C, or tested positive for it?',                            'A', 'PERM', 0,    0, 170),
    ('HIV',        'ILLNESS',   N'Have you ever tested positive for HIV?',                                                     'A', 'PERM', 0,    0, 180),
    ('STD',        'ILLNESS',   N'Have you ever had syphilis, gonorrhoea or another sexually transmitted disease?',            'A', 'PERM', 0,    0, 190),
    ('HEART',      'ILLNESS',   N'Heart disease, chest pain, stroke, or fainting attacks?',                                    'A', 'PERM', 0,    0, 200),
    ('INSULIN',    'ILLNESS',   N'Diabetes treated with insulin?',                                                             'A', 'PERM', 0,    0, 210),
    ('EPILEPSY',   'ILLNESS',   N'Epilepsy or fits (convulsions)?',                                                            'A', 'PERM', 0,    0, 220),
    ('ASTHMA',     'ILLNESS',   N'Asthma needing steroids, or asthma attacks?',                                                'A', 'PERM', 0,    0, 230),
    ('CANCER',     'ILLNESS',   N'Cancer, at any time?',                                                                       'A', 'PERM', 0,    0, 240),
    ('BLEEDING',   'ILLNESS',   N'A bleeding disorder, or bleeding that does not stop easily?',                                'A', 'PERM', 0,    0, 250),
    ('KIDNEYLIVER','ILLNESS',   N'Long-standing kidney or liver disease?',                                                     'A', 'PERM', 0,    0, 260),
    ('THAL',       'ILLNESS',   N'Thalassaemia major or sickle cell disease?',                                                 'A', 'PERM', 0,    0, 270),
    ('THYROIDBP',  'ILLNESS',   N'Thyroid disease, or high blood pressure on medicines? (the doctor will decide)',             'A', 'NOTE', 0,    0, 280),
    ('SURGMAJOR',  'PROCEDURE', N'Major surgery in the last 12 months?',                                                       'A', 'TEMP', 365,  1, 310),
    ('SURGMINOR',  'PROCEDURE', N'Minor surgery in the last 6 months?',                                                        'A', 'TEMP', 180,  1, 320),
    ('DENTAL',     'PROCEDURE', N'Tooth extraction or dental surgery in the last 6 months?',                                   'A', 'TEMP', 180,  1, 330),
    ('TATTOO',     'PROCEDURE', N'Tattoo, ear or body piercing, or acupuncture in the last 12 months?',                        'A', 'TEMP', 365,  1, 340),
    ('ANTIBIOTIC', 'MEDICINE',  N'Antibiotics in the last 14 days?',                                                           'A', 'TEMP', 14,   1, 410),
    ('ASPIRIN',    'MEDICINE',  N'Aspirin or painkillers (like ibuprofen) in the last 3 days?',                                'A', 'NO_PLATELETS', 0, 0, 420),
    ('LIVEVAC',    'MEDICINE',  N'A live vaccine (oral polio, measles, mumps, rubella, yellow fever, BCG) in the last 28 days?', 'A', 'TEMP', 28, 1, 430),
    ('VACCINE',    'MEDICINE',  N'Another vaccine (tetanus, typhoid, cholera, hepatitis B, COVID) in the last 14 days?',       'A', 'TEMP', 14,   1, 440),
    ('HBIG',       'MEDICINE',  N'Hepatitis B immunoglobulin in the last 12 months?',                                          'A', 'TEMP', 365,  1, 450),
    ('OTHERMED',   'MEDICINE',  N'Any other medicine now? (write it below; the doctor will decide)',                          'A', 'NOTE', 0,    0, 460),
    ('DRUGS',      'RISK',      N'Have you ever injected drugs not prescribed by a doctor?',                                   'A', 'PERM', 0,    0, 510),
    ('SEXRISK',    'RISK',      N'In the last 12 months, sex with a sex worker, or with several or unknown partners?',         'A', 'PERM', 0,    0, 520),
    ('PREGNANT',   'WOMEN',     N'Are you pregnant, or have you had a baby in the last 12 months?',                            'F', 'TEMP', 365,  1, 610),
    ('BREASTFEED', 'WOMEN',     N'Are you breastfeeding?',                                                                     'F', 'TEMP', 0,    0, 620),
    ('ABORTION',   'WOMEN',     N'Miscarriage or abortion in the last 6 months?',                                              'F', 'TEMP', 180,  1, 630),
    ('PERIOD',     'WOMEN',     N'Are you having your period today?',                                                          'F', 'TEMP', 0,    0, 640)
) AS s (Code, Category, Text, AppliesTo, DeferType, DeferDays, AskWhen, SortOrder)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, Category, Text, AppliesTo, DeferType, DeferDays, AskWhen, SortOrder)
     VALUES (s.Code, s.Category, s.Text, s.AppliesTo, s.DeferType, s.DeferDays, s.AskWhen, s.SortOrder);
GO

/* ---------------- Hindi wording of the questions (only where none is set) */
UPDATE q SET TextHi = h.TextHi FROM bb.Question q JOIN (VALUES
    ('UNWELL', N'क्या आज आपकी तबीयत ठीक नहीं है?'),
    ('NOMEAL', N'क्या आपने पिछले 4 घंटों में कुछ नहीं खाया है?'),
    ('NOSLEEP', N'क्या आप पिछली रात 5 घंटे से कम सोए?'),
    ('ALCOHOL', N'क्या आपने पिछले 24 घंटों में शराब पी है?'),
    ('FEVER', N'क्या पिछले 2 सप्ताह में बुखार, सर्दी, खांसी, गले में खराश या दस्त हुए?'),
    ('DONATED', N'क्या आपने पिछले 3 महीनों में कहीं और रक्तदान किया है?'),
    ('MALARIA', N'क्या पिछले 3 महीनों में मलेरिया हुआ या उसका इलाज लिया?'),
    ('TYPHOID', N'क्या पिछले 12 महीनों में टाइफाइड हुआ?'),
    ('JAUNDICE', N'क्या पिछले 12 महीनों में पीलिया हुआ?'),
    ('TB', N'क्या टीबी का इलाज 2 साल से कम पहले पूरा हुआ?'),
    ('DOGBITE', N'क्या पिछले 12 महीनों में कुत्ते या जानवर ने काटा, या रेबीज़ का टीका लगा?'),
    ('TRANSFUSED', N'क्या पिछले 12 महीनों में आपको खून या खून के घटक चढ़ाए गए?'),
    ('HEPBC', N'क्या आपको कभी हेपेटाइटिस बी या सी हुआ, या उसकी जाँच पॉज़िटिव आई?'),
    ('HIV', N'क्या आपकी एचआईवी जाँच कभी पॉज़िटिव आई है?'),
    ('STD', N'क्या आपको कभी सिफलिस, गोनोरिया या कोई यौन रोग हुआ है?'),
    ('HEART', N'क्या आपको हृदय रोग, सीने में दर्द, लकवा या बेहोशी के दौरे हैं?'),
    ('INSULIN', N'क्या आप डायबिटीज़ के लिए इंसुलिन लेते हैं?'),
    ('EPILEPSY', N'क्या आपको मिर्गी या दौरे पड़ते हैं?'),
    ('ASTHMA', N'क्या आपको ऐसा दमा है जिसमें स्टेरॉयड लेने पड़ते हैं, या दमे के दौरे पड़ते हैं?'),
    ('CANCER', N'क्या आपको कभी कैंसर हुआ है?'),
    ('BLEEDING', N'क्या आपको खून बहने की बीमारी है, या खून आसानी से नहीं रुकता?'),
    ('KIDNEYLIVER', N'क्या आपको गुर्दे या लिवर की पुरानी बीमारी है?'),
    ('THAL', N'क्या आपको थैलेसीमिया मेजर या सिकल सेल रोग है?'),
    ('THYROIDBP', N'क्या आपको थायरॉइड है, या आप ब्लड प्रेशर की दवा लेते हैं? (डॉक्टर तय करेंगे)'),
    ('SURGMAJOR', N'क्या पिछले 12 महीनों में कोई बड़ा ऑपरेशन हुआ?'),
    ('SURGMINOR', N'क्या पिछले 6 महीनों में कोई छोटा ऑपरेशन हुआ?'),
    ('DENTAL', N'क्या पिछले 6 महीनों में दाँत निकलवाया या दाँत का ऑपरेशन हुआ?'),
    ('TATTOO', N'क्या पिछले 12 महीनों में टैटू, कान या शरीर छिदवाया, या एक्यूपंक्चर करवाया?'),
    ('ANTIBIOTIC', N'क्या पिछले 14 दिनों में एंटीबायोटिक दवा ली?'),
    ('ASPIRIN', N'क्या पिछले 3 दिनों में एस्पिरिन या दर्द की दवा (जैसे आइबुप्रोफेन) ली?'),
    ('LIVEVAC', N'क्या पिछले 28 दिनों में जीवित टीका (पोलियो ड्रॉप, खसरा, कण्ठमाला, रूबेला, पीत ज्वर, बीसीजी) लगा?'),
    ('VACCINE', N'क्या पिछले 14 दिनों में कोई और टीका (टिटनेस, टाइफाइड, हैजा, हेपेटाइटिस बी, कोविड) लगा?'),
    ('HBIG', N'क्या पिछले 12 महीनों में हेपेटाइटिस बी इम्यूनोग्लोबुलिन लगा?'),
    ('OTHERMED', N'क्या आप अभी कोई और दवा ले रहे हैं? (नीचे लिखें; डॉक्टर तय करेंगे)'),
    ('DRUGS', N'क्या आपने कभी बिना डॉक्टर की पर्ची के नशे का इंजेक्शन लिया है?'),
    ('SEXRISK', N'क्या पिछले 12 महीनों में किसी यौनकर्मी, या कई या अनजान साथियों से यौन संबंध रहा?'),
    ('PREGNANT', N'क्या आप गर्भवती हैं, या पिछले 12 महीनों में आपका प्रसव हुआ है?'),
    ('BREASTFEED', N'क्या आप बच्चे को स्तनपान करा रही हैं?'),
    ('ABORTION', N'क्या पिछले 6 महीनों में गर्भपात हुआ?'),
    ('PERIOD', N'क्या आज आपका मासिक धर्म चल रहा है?')
) h (Code, TextHi) ON h.Code = q.Code WHERE q.TextHi IS NULL;
GO

/* ---------------- camps */
IF OBJECT_ID('bb.Camp') IS NULL
BEGIN
    CREATE TABLE bb.Camp (
        CampId           int IDENTITY(1,1) NOT NULL CONSTRAINT PK_BbCamp PRIMARY KEY,
        FacilityId       int            NOT NULL,
        CampNo           varchar(20)    NOT NULL CONSTRAINT UQ_BbCamp_No UNIQUE,
        Name             nvarchar(150)  NOT NULL,
        Organiser        nvarchar(150)  NULL,
        OrganiserContact nvarchar(100)  NULL,
        Venue            nvarchar(300)  NOT NULL,
        City             nvarchar(80)   NULL,
        CampDate         date           NOT NULL,
        StartTime        time(0)        NULL,
        EndTime          time(0)        NULL,
        TargetUnits      int            NULL,
        MedicalOfficer   nvarchar(100)  NULL,
        Team             nvarchar(500)  NULL,
        Status           varchar(10)    NOT NULL,   -- PLANNED, HELD, CANCELLED
        Note             nvarchar(500)  NULL,
        CreatedAt        datetime2(3)   NOT NULL CONSTRAINT DF_BbCamp_At DEFAULT (sysutcdatetime()),
        CreatedBy        varchar(50)    NOT NULL,
        UpdatedAt        datetime2(3)   NULL,
        UpdatedBy        varchar(50)    NULL
    );
    CREATE INDEX IX_BbCamp_Date ON bb.Camp (FacilityId, CampDate DESC);
END
GO

/* ---------------- donation: questionnaire, consent, examination, collection, after donation */
IF COL_LENGTH('bb.Donation', 'Answers') IS NULL
    ALTER TABLE bb.Donation ADD
        CampId           int            NULL CONSTRAINT FK_BbDonation_Camp REFERENCES bb.Camp (CampId),
        Answers          nvarchar(max)  NULL,     -- JSON [{code, yes, when}]
        MedicineNote     nvarchar(300)  NULL,
        ConsentAt        datetime2(3)   NULL,
        ConsentLanguage  varchar(10)    NULL,
        ConsentWitness   varchar(50)    NULL,
        Signature        nvarchar(max)  NULL,     -- PNG data URL, signed on screen
        HbMethod         varchar(12)    NULL,     -- CUSO4, HEMOCUE, ANALYSER
        HeightCm         smallint       NULL,
        GeneralOk        bit            NULL,
        ArmOk            bit            NULL,     -- veins and skin at the site are fine
        ExamNote         nvarchar(300)  NULL,
        ExaminedAt       datetime2(3)   NULL,
        ExaminedBy       varchar(50)    NULL,
        DeferType        varchar(4)     NULL,     -- TEMP, PERM
        DeferUntil       date           NULL,
        NoPlatelets      bit            NOT NULL CONSTRAINT DF_BbDonation_NoPlt DEFAULT (0),
        BagMake          nvarchar(60)   NULL,
        BagLot           varchar(30)    NULL,
        BagExpiry        date           NULL,
        Anticoagulant    varchar(12)    NULL,     -- CPDA1, CPD_SAGM
        SegmentNo        varchar(20)    NULL,
        Arm              char(1)        NULL,     -- L, R
        CollectionStart  datetime2(3)   NULL,
        CollectionEnd    datetime2(3)   NULL,
        CollectedMl      smallint       NULL,
        CollectionResult varchar(10)    NULL,     -- COMPLETE, LOW, OVER, STOPPED
        Phlebotomist     varchar(50)    NULL,
        CollectionNote   nvarchar(300)  NULL,
        ReactionType     varchar(20)    NULL,     -- VASOVAGAL, HAEMATOMA, NERVE, ARTERY, ALLERGY, OTHER
        ReactionSeverity varchar(10)    NULL,     -- MILD, MODERATE, SEVERE
        ReactionAt       varchar(10)    NULL,     -- DURING, AFTER, LATER
        ReactionCare     nvarchar(300)  NULL,
        ObservedMinutes  smallint       NULL,
        Refreshment      bit            NULL,
        CertificateGiven bit            NULL,
        AftercareAt      datetime2(3)   NULL,
        AftercareBy      varchar(50)    NULL;
GO

/* ---------------- medical officer permission */
MERGE sec.Permission AS t
USING (VALUES ('bb.mo', 'BB', N'Blood centre medical officer: examine donors, release units', 15)) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, 'bb.mo' FROM sec.Role r
 WHERE r.Code IN ('ADMIN', 'BB_OFFICER') AND NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = 'bb.mo');
GO
PRINT 'Change 069 done: blood donor side.';
GO
