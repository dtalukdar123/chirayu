/* =====================================================================
   Change 028: substitutes shown when a medicine is stopped for a drug allergy.
   Run once against the HMIS database after 027. Safe to run again.

   - emr.DrugSubstitute: for an allergen class, medicines the doctor may use instead, with when each suits.
       ForPattern '' = any medicine of the class; a piece of a generic name = only that medicine
       (e.g. silver sulfadiazine cream -> povidone iodine, mupirocin; cotrimoxazole -> nitrofurantoin ...).
       The most specific rows win. The screen leaves out any substitute the patient is also allergic to,
       marks a possible cross-reaction, and offers the products of the drug list for each generic.
   A starter list for common OPD use: the pharmacy and therapeutics committee should review and extend it.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID('emr.DrugSubstitute') IS NULL
    CREATE TABLE emr.DrugSubstitute (
        AllergenCode varchar(20)   NOT NULL CONSTRAINT FK_DrugSubstitute_Allergen REFERENCES emr.Allergen (Code),
        ForPattern   nvarchar(60)  NOT NULL CONSTRAINT DF_DrugSubstitute_For DEFAULT (''),   -- '' = any medicine of the class
        Generic      nvarchar(120) NOT NULL,
        Note         nvarchar(200) NULL,                                                     -- when it suits
        SortOrder    int           NOT NULL CONSTRAINT DF_DrugSubstitute_Sort DEFAULT (100),
        IsActive     bit           NOT NULL CONSTRAINT DF_DrugSubstitute_Active DEFAULT (1),
        CONSTRAINT PK_DrugSubstitute PRIMARY KEY (AllergenCode, ForPattern, Generic)
    );
GO

MERGE emr.DrugSubstitute AS t
USING (VALUES
    ('SULFA', N'silver sulfadiazine', N'Povidone iodine', N'Burns and wounds (check for iodine allergy)', 10),
    ('SULFA', N'silver sulfadiazine', N'Mupirocin', N'Small infected wounds and burns', 20),
    ('SULFA', N'silver sulfadiazine', N'Nitrofurazone', N'Burns dressing', 30),
    ('SULFA', N'sulfamethoxazole', N'Nitrofurantoin', N'Uncomplicated urinary infection', 10),
    ('SULFA', N'sulfamethoxazole', N'Fosfomycin', N'Uncomplicated urinary infection (single dose)', 20),
    ('SULFA', N'sulfamethoxazole', N'Doxycycline', N'Respiratory and skin infections', 30),
    ('SULFA', N'sulfamethoxazole', N'Azithromycin', N'Respiratory infections', 40),
    ('SULFA', N'cotrimoxazole', N'Nitrofurantoin', N'Uncomplicated urinary infection', 10),
    ('SULFA', N'cotrimoxazole', N'Fosfomycin', N'Uncomplicated urinary infection (single dose)', 20),
    ('SULFA', N'cotrimoxazole', N'Doxycycline', N'Respiratory and skin infections', 30),
    ('SULFA', N'cotrimoxazole', N'Azithromycin', N'Respiratory infections', 40),
    ('SULFA', N'sulfasalazine', N'Mesalamine', N'Ulcerative colitis (sulfa-free 5-ASA)', 10),
    ('SULFA', N'sulfasalazine', N'Hydroxychloroquine', N'Rheumatoid arthritis, with specialist advice', 20),
    ('SULFA', N'sulfacetamide', N'Moxifloxacin', N'Bacterial conjunctivitis (eye drops)', 10),
    ('SULFA', N'sulfacetamide', N'Tobramycin', N'Bacterial conjunctivitis (eye drops)', 20),
    ('PENICILLIN', N'', N'Azithromycin', N'Respiratory, throat and ENT infections', 10),
    ('PENICILLIN', N'', N'Doxycycline', N'Respiratory and skin infections', 20),
    ('PENICILLIN', N'', N'Clindamycin', N'Skin, dental and throat infections', 30),
    ('CEPHALOSPORIN', N'', N'Azithromycin', N'Respiratory and ENT infections', 10),
    ('CEPHALOSPORIN', N'', N'Doxycycline', N'Respiratory and skin infections', 20),
    ('CEPHALOSPORIN', N'', N'Nitrofurantoin', N'Uncomplicated urinary infection', 30),
    ('CEPHALOSPORIN', N'', N'Levofloxacin', N'Respiratory or urinary infection in adults', 40),
    ('QUINOLONE', N'', N'Nitrofurantoin', N'Uncomplicated urinary infection', 10),
    ('QUINOLONE', N'', N'Cefixime', N'Urinary infection, typhoid', 20),
    ('QUINOLONE', N'', N'Azithromycin', N'Respiratory infections, typhoid', 30),
    ('QUINOLONE', N'', N'Doxycycline', N'Respiratory and skin infections', 40),
    ('MACROLIDE', N'', N'Doxycycline', N'Respiratory and skin infections', 10),
    ('MACROLIDE', N'', N'Amoxicillin', N'Respiratory and ENT infections', 20),
    ('TETRACYCLINE', N'', N'Azithromycin', N'Respiratory and skin infections', 10),
    ('TETRACYCLINE', N'', N'Amoxicillin', N'Respiratory and ENT infections', 20),
    ('NSAID', N'', N'Paracetamol', N'Pain and fever', 10),
    ('ASPIRIN', N'', N'Paracetamol', N'Pain and fever', 10),
    ('ASPIRIN', N'', N'Clopidogrel', N'Antiplatelet instead of aspirin (heart, stroke)', 20),
    ('OPIOID', N'', N'Paracetamol', N'Mild to moderate pain', 10),
    ('OPIOID', N'', N'Diclofenac', N'Pain with inflammation (check kidneys, stomach)', 20),
    ('ANTIEPILEPTIC', N'', N'Levetiracetam', N'Seizures', 10),
    ('ANTIEPILEPTIC', N'', N'Sodium valproate', N'Seizures (avoid in pregnancy)', 20),
    ('ACEI', N'', N'Telmisartan', N'Hypertension (ARB; angioedema is rare but possible)', 10),
    ('ACEI', N'', N'Amlodipine', N'Hypertension', 20)
) AS s (AllergenCode, ForPattern, Generic, Note, SortOrder)
ON t.AllergenCode = s.AllergenCode AND t.ForPattern = s.ForPattern AND t.Generic = s.Generic
WHEN NOT MATCHED THEN INSERT (AllergenCode, ForPattern, Generic, Note, SortOrder) VALUES (s.AllergenCode, s.ForPattern, s.Generic, s.Note, s.SortOrder);
GO

PRINT 'Change 028 done: substitutes for a medicine stopped by a drug allergy.';
GO
