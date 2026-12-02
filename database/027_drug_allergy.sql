/* =====================================================================
   Change 027: drug allergy check when prescribing.
   Run once against the HMIS database after 026. Safe to run again.

   - emr.Allergen       allergen classes the doctor ticks for a patient (sulfa drugs, penicillins, NSAIDs ... and
                        latex, foods). Synonyms: words that mean this class in the free-text allergy note
                        (e.g. "sulphur" -> sulfa drugs), matched as whole words so "ferrous sulphate" does not count.
   - emr.AllergenRule   which medicines belong to a class: a piece of the generic name ("cillin" = every penicillin,
                        "floxacin" = every fluoroquinolone). ALLERGY = the patient must not get it (the doctor has to give a
                        reason to prescribe it anyway); CROSS = possible cross-reaction, a caution only.
                        The pharmacy can add rules here; no program change is needed.
   - emr.PatientClinical.AllergyCodes      the classes ticked for the patient (comma list), next to the free-text note
   - emr.EncounterMedicine.AllergyOverride the doctor's reason for prescribing a medicine the patient is allergic to

   This is the hospital's own safety net. A licensed drug database (e.g. MIMS Integrated / CIMS) adds drug-drug
   interactions, duplicate therapy and dose checks; its allergy data would feed the same check.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID('emr.Allergen') IS NULL
    CREATE TABLE emr.Allergen (
        Code       varchar(20)   NOT NULL CONSTRAINT PK_Allergen PRIMARY KEY,
        Name       nvarchar(80)  NOT NULL,
        Kind       varchar(10)   NOT NULL CONSTRAINT CK_Allergen_Kind CHECK (Kind IN ('DRUG', 'FOOD', 'OTHER')),
        SortOrder  int           NOT NULL CONSTRAINT DF_Allergen_Sort DEFAULT (100),
        Synonyms   nvarchar(400) NULL,
        IsActive   bit           NOT NULL CONSTRAINT DF_Allergen_Active DEFAULT (1)
    );
GO
IF OBJECT_ID('emr.AllergenRule') IS NULL
    CREATE TABLE emr.AllergenRule (
        AllergenCode varchar(20)   NOT NULL CONSTRAINT FK_AllergenRule_Allergen REFERENCES emr.Allergen (Code),
        Pattern      nvarchar(60)  NOT NULL,       -- lower case; found anywhere in the medicine's name or generic
        Level        varchar(10)   NOT NULL CONSTRAINT CK_AllergenRule_Level CHECK (Level IN ('ALLERGY', 'CROSS')),
        Note         nvarchar(200) NULL,
        CONSTRAINT PK_AllergenRule PRIMARY KEY (AllergenCode, Pattern)
    );
GO
IF COL_LENGTH('emr.PatientClinical', 'AllergyCodes') IS NULL
    ALTER TABLE emr.PatientClinical ADD AllergyCodes varchar(400) NULL;
GO
IF COL_LENGTH('emr.EncounterMedicine', 'AllergyOverride') IS NULL
    ALTER TABLE emr.EncounterMedicine ADD AllergyOverride nvarchar(200) NULL;
GO

MERGE emr.Allergen AS t
USING (VALUES
    ('SULFA', N'Sulfonamides (sulfa drugs)', 'DRUG', 10, N'sulfa,sulpha,sulphur,sulfur,sulfonamide,sulphonamide,sulfonamides,sulphonamides,septran,bactrim'),
    ('PENICILLIN', N'Penicillins', 'DRUG', 20, N'penicillin,penicillins,augmentin'),
    ('CEPHALOSPORIN', N'Cephalosporins', 'DRUG', 30, N'cephalosporin,cephalosporins'),
    ('CARBAPENEM', N'Carbapenems', 'DRUG', 40, N'carbapenem,carbapenems'),
    ('NSAID', N'NSAIDs (painkillers)', 'DRUG', 50, N'nsaid,nsaids'),
    ('ASPIRIN', N'Aspirin', 'DRUG', 60, N'aspirin,disprin,ecosprin'),
    ('QUINOLONE', N'Fluoroquinolones', 'DRUG', 70, N'quinolone,quinolones,fluoroquinolone,fluoroquinolones'),
    ('MACROLIDE', N'Macrolides', 'DRUG', 80, N'macrolide,macrolides'),
    ('TETRACYCLINE', N'Tetracyclines', 'DRUG', 90, N'tetracycline,tetracyclines'),
    ('AMINOGLYCOSIDE', N'Aminoglycosides', 'DRUG', 100, N'aminoglycoside,aminoglycosides'),
    ('NITROIMIDAZOLE', N'Metronidazole and related', 'DRUG', 110, N''),
    ('OPIOID', N'Opioids', 'DRUG', 120, N'opioid,opioids,opiate,opiates'),
    ('ANTIEPILEPTIC', N'Aromatic anti-epileptics', 'DRUG', 130, N''),
    ('ACEI', N'ACE inhibitors', 'DRUG', 140, N'ace inhibitor,ace inhibitors'),
    ('LOCALANAES', N'Local anaesthetics (amide)', 'DRUG', 150, N'local anaesthetic,local anesthetic'),
    ('CONTRAST', N'Iodinated contrast', 'DRUG', 160, N'contrast,iodine,dye'),
    ('LATEX', N'Latex', 'OTHER', 200, N'latex'),
    ('EGG', N'Egg', 'FOOD', 210, N'egg,eggs'),
    ('MILK', N'Milk', 'FOOD', 220, N'milk,dairy'),
    ('PEANUT', N'Peanut / nuts', 'FOOD', 230, N'peanut,peanuts,nut,nuts'),
    ('SEAFOOD', N'Seafood / shellfish', 'FOOD', 240, N'seafood,shellfish,fish,prawn,prawns')
) AS s (Code, Name, Kind, SortOrder, Synonyms)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (Code, Name, Kind, SortOrder, Synonyms) VALUES (s.Code, s.Name, s.Kind, s.SortOrder, s.Synonyms);
GO

MERGE emr.AllergenRule AS t
USING (VALUES
    ('SULFA', N'sulfamethoxazole', 'ALLERGY', NULL),
    ('SULFA', N'sulphamethoxazole', 'ALLERGY', NULL),
    ('SULFA', N'cotrimoxazole', 'ALLERGY', NULL),
    ('SULFA', N'co-trimoxazole', 'ALLERGY', NULL),
    ('SULFA', N'sulfadiazine', 'ALLERGY', NULL),
    ('SULFA', N'sulphadiazine', 'ALLERGY', NULL),
    ('SULFA', N'sulfasalazine', 'ALLERGY', NULL),
    ('SULFA', N'sulphasalazine', 'ALLERGY', NULL),
    ('SULFA', N'sulfacetamide', 'ALLERGY', NULL),
    ('SULFA', N'sulphacetamide', 'ALLERGY', NULL),
    ('SULFA', N'sulfadoxine', 'ALLERGY', NULL),
    ('SULFA', N'dapsone', 'ALLERGY', NULL),
    ('SULFA', N'furosemide', 'CROSS', N'Non-antibiotic sulfonamide: cross-reaction is uncommon but possible.'),
    ('SULFA', N'frusemide', 'CROSS', N'Non-antibiotic sulfonamide: cross-reaction is uncommon but possible.'),
    ('SULFA', N'torsemide', 'CROSS', N'Non-antibiotic sulfonamide: cross-reaction is uncommon but possible.'),
    ('SULFA', N'torasemide', 'CROSS', N'Non-antibiotic sulfonamide: cross-reaction is uncommon but possible.'),
    ('SULFA', N'bumetanide', 'CROSS', N'Non-antibiotic sulfonamide: cross-reaction is uncommon but possible.'),
    ('SULFA', N'hydrochlorothiazide', 'CROSS', N'Non-antibiotic sulfonamide: cross-reaction is uncommon but possible.'),
    ('SULFA', N'chlorthalidone', 'CROSS', N'Non-antibiotic sulfonamide: cross-reaction is uncommon but possible.'),
    ('SULFA', N'chlortalidone', 'CROSS', N'Non-antibiotic sulfonamide: cross-reaction is uncommon but possible.'),
    ('SULFA', N'indapamide', 'CROSS', N'Non-antibiotic sulfonamide: cross-reaction is uncommon but possible.'),
    ('SULFA', N'metolazone', 'CROSS', N'Non-antibiotic sulfonamide: cross-reaction is uncommon but possible.'),
    ('SULFA', N'acetazolamide', 'CROSS', N'Non-antibiotic sulfonamide: cross-reaction is uncommon but possible.'),
    ('SULFA', N'glimepiride', 'CROSS', N'Non-antibiotic sulfonamide: cross-reaction is uncommon but possible.'),
    ('SULFA', N'gliclazide', 'CROSS', N'Non-antibiotic sulfonamide: cross-reaction is uncommon but possible.'),
    ('SULFA', N'glibenclamide', 'CROSS', N'Non-antibiotic sulfonamide: cross-reaction is uncommon but possible.'),
    ('SULFA', N'glipizide', 'CROSS', N'Non-antibiotic sulfonamide: cross-reaction is uncommon but possible.'),
    ('SULFA', N'celecoxib', 'CROSS', N'Non-antibiotic sulfonamide: cross-reaction is uncommon but possible.'),
    ('SULFA', N'zonisamide', 'CROSS', N'Non-antibiotic sulfonamide: cross-reaction is uncommon but possible.'),
    ('PENICILLIN', N'cillin', 'ALLERGY', NULL),
    ('PENICILLIN', N'benzathine', 'ALLERGY', NULL),
    ('PENICILLIN', N'cef', 'CROSS', N'Beta-lactam: a small cross-reaction risk with penicillin allergy.'),
    ('PENICILLIN', N'ceph', 'CROSS', N'Beta-lactam: a small cross-reaction risk with penicillin allergy.'),
    ('PENICILLIN', N'penem', 'CROSS', N'Beta-lactam: a small cross-reaction risk with penicillin allergy.'),
    ('CEPHALOSPORIN', N'cef', 'ALLERGY', NULL),
    ('CEPHALOSPORIN', N'ceph', 'ALLERGY', NULL),
    ('CEPHALOSPORIN', N'cillin', 'CROSS', N'Beta-lactam: a small cross-reaction risk with cephalosporin allergy.'),
    ('CEPHALOSPORIN', N'penem', 'CROSS', N'Beta-lactam: a small cross-reaction risk with cephalosporin allergy.'),
    ('CARBAPENEM', N'penem', 'ALLERGY', NULL),
    ('CARBAPENEM', N'cillin', 'CROSS', N'Beta-lactam: a small cross-reaction risk with carbapenem allergy.'),
    ('CARBAPENEM', N'cef', 'CROSS', N'Beta-lactam: a small cross-reaction risk with carbapenem allergy.'),
    ('CARBAPENEM', N'ceph', 'CROSS', N'Beta-lactam: a small cross-reaction risk with carbapenem allergy.'),
    ('NSAID', N'ibuprofen', 'ALLERGY', NULL),
    ('NSAID', N'diclofenac', 'ALLERGY', NULL),
    ('NSAID', N'aceclofenac', 'ALLERGY', NULL),
    ('NSAID', N'naproxen', 'ALLERGY', NULL),
    ('NSAID', N'ketorolac', 'ALLERGY', NULL),
    ('NSAID', N'mefenamic', 'ALLERGY', NULL),
    ('NSAID', N'indomethacin', 'ALLERGY', NULL),
    ('NSAID', N'indometacin', 'ALLERGY', NULL),
    ('NSAID', N'piroxicam', 'ALLERGY', NULL),
    ('NSAID', N'lornoxicam', 'ALLERGY', NULL),
    ('NSAID', N'meloxicam', 'ALLERGY', NULL),
    ('NSAID', N'etoricoxib', 'ALLERGY', NULL),
    ('NSAID', N'celecoxib', 'ALLERGY', NULL),
    ('NSAID', N'nimesulide', 'ALLERGY', NULL),
    ('NSAID', N'ketoprofen', 'ALLERGY', NULL),
    ('NSAID', N'flurbiprofen', 'ALLERGY', NULL),
    ('NSAID', N'etodolac', 'ALLERGY', NULL),
    ('NSAID', N'aspirin', 'ALLERGY', NULL),
    ('NSAID', N'acetylsalicylic', 'ALLERGY', NULL),
    ('ASPIRIN', N'aspirin', 'ALLERGY', NULL),
    ('ASPIRIN', N'acetylsalicylic', 'ALLERGY', NULL),
    ('ASPIRIN', N'ibuprofen', 'CROSS', N'NSAIDs can cause the same reaction in aspirin-sensitive patients.'),
    ('ASPIRIN', N'diclofenac', 'CROSS', N'NSAIDs can cause the same reaction in aspirin-sensitive patients.'),
    ('ASPIRIN', N'aceclofenac', 'CROSS', N'NSAIDs can cause the same reaction in aspirin-sensitive patients.'),
    ('ASPIRIN', N'naproxen', 'CROSS', N'NSAIDs can cause the same reaction in aspirin-sensitive patients.'),
    ('ASPIRIN', N'ketorolac', 'CROSS', N'NSAIDs can cause the same reaction in aspirin-sensitive patients.'),
    ('ASPIRIN', N'mefenamic', 'CROSS', N'NSAIDs can cause the same reaction in aspirin-sensitive patients.'),
    ('ASPIRIN', N'indomethacin', 'CROSS', N'NSAIDs can cause the same reaction in aspirin-sensitive patients.'),
    ('ASPIRIN', N'piroxicam', 'CROSS', N'NSAIDs can cause the same reaction in aspirin-sensitive patients.'),
    ('ASPIRIN', N'etoricoxib', 'CROSS', N'NSAIDs can cause the same reaction in aspirin-sensitive patients.'),
    ('ASPIRIN', N'nimesulide', 'CROSS', N'NSAIDs can cause the same reaction in aspirin-sensitive patients.'),
    ('ASPIRIN', N'ketoprofen', 'CROSS', N'NSAIDs can cause the same reaction in aspirin-sensitive patients.'),
    ('QUINOLONE', N'floxacin', 'ALLERGY', NULL),
    ('MACROLIDE', N'thromycin', 'ALLERGY', NULL),
    ('TETRACYCLINE', N'cycline', 'ALLERGY', NULL),
    ('AMINOGLYCOSIDE', N'gentamicin', 'ALLERGY', NULL),
    ('AMINOGLYCOSIDE', N'amikacin', 'ALLERGY', NULL),
    ('AMINOGLYCOSIDE', N'tobramycin', 'ALLERGY', NULL),
    ('AMINOGLYCOSIDE', N'streptomycin', 'ALLERGY', NULL),
    ('AMINOGLYCOSIDE', N'neomycin', 'ALLERGY', NULL),
    ('AMINOGLYCOSIDE', N'netilmicin', 'ALLERGY', NULL),
    ('NITROIMIDAZOLE', N'nidazole', 'ALLERGY', NULL),
    ('OPIOID', N'morphine', 'ALLERGY', NULL),
    ('OPIOID', N'tramadol', 'ALLERGY', NULL),
    ('OPIOID', N'codeine', 'ALLERGY', NULL),
    ('OPIOID', N'fentanyl', 'ALLERGY', NULL),
    ('OPIOID', N'pethidine', 'ALLERGY', NULL),
    ('OPIOID', N'tapentadol', 'ALLERGY', NULL),
    ('OPIOID', N'buprenorphine', 'ALLERGY', NULL),
    ('OPIOID', N'oxycodone', 'ALLERGY', NULL),
    ('OPIOID', N'hydromorphone', 'ALLERGY', NULL),
    ('OPIOID', N'methadone', 'ALLERGY', NULL),
    ('OPIOID', N'nalbuphine', 'ALLERGY', NULL),
    ('OPIOID', N'butorphanol', 'ALLERGY', NULL),
    ('ANTIEPILEPTIC', N'carbamazepine', 'ALLERGY', NULL),
    ('ANTIEPILEPTIC', N'oxcarbazepine', 'ALLERGY', NULL),
    ('ANTIEPILEPTIC', N'phenytoin', 'ALLERGY', NULL),
    ('ANTIEPILEPTIC', N'phenobarbital', 'ALLERGY', NULL),
    ('ANTIEPILEPTIC', N'phenobarbitone', 'ALLERGY', NULL),
    ('ANTIEPILEPTIC', N'primidone', 'ALLERGY', NULL),
    ('ANTIEPILEPTIC', N'lamotrigine', 'CROSS', N'Anti-epileptic: cross-sensitivity with aromatic anti-epileptics is possible.'),
    ('ACEI', N'enalapril', 'ALLERGY', NULL),
    ('ACEI', N'ramipril', 'ALLERGY', NULL),
    ('ACEI', N'lisinopril', 'ALLERGY', NULL),
    ('ACEI', N'perindopril', 'ALLERGY', NULL),
    ('ACEI', N'captopril', 'ALLERGY', NULL),
    ('ACEI', N'fosinopril', 'ALLERGY', NULL),
    ('ACEI', N'trandolapril', 'ALLERGY', NULL),
    ('LOCALANAES', N'lidocaine', 'ALLERGY', NULL),
    ('LOCALANAES', N'lignocaine', 'ALLERGY', NULL),
    ('LOCALANAES', N'bupivacaine', 'ALLERGY', NULL),
    ('LOCALANAES', N'ropivacaine', 'ALLERGY', NULL),
    ('LOCALANAES', N'prilocaine', 'ALLERGY', NULL),
    ('LOCALANAES', N'mepivacaine', 'ALLERGY', NULL),
    ('LOCALANAES', N'articaine', 'ALLERGY', NULL),
    ('CONTRAST', N'iohexol', 'ALLERGY', NULL),
    ('CONTRAST', N'iopamidol', 'ALLERGY', NULL),
    ('CONTRAST', N'iodixanol', 'ALLERGY', NULL),
    ('CONTRAST', N'ioversol', 'ALLERGY', NULL),
    ('CONTRAST', N'iopromide', 'ALLERGY', NULL),
    ('CONTRAST', N'diatrizoate', 'ALLERGY', NULL),
    ('CONTRAST', N'iomeprol', 'ALLERGY', NULL)
) AS s (AllergenCode, Pattern, Level, Note)
ON t.AllergenCode = s.AllergenCode AND t.Pattern = s.Pattern
WHEN NOT MATCHED THEN INSERT (AllergenCode, Pattern, Level, Note) VALUES (s.AllergenCode, s.Pattern, s.Level, s.Note);
GO

PRINT 'Change 027 done: drug allergy check when prescribing.';
GO
