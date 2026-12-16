/* =====================================================================
   Change 061: interpretations in lab reporting ("smart reporting"). Run after 060. Safe to run again.
   - lab.Parameter: a note for a low, high, critically low, critically high or abnormal value
     (shown beside the value as it is entered, and printed under it).
   - lab.Result.Note: the note printed for that value (the lab may change it).
   - lab.InterpRule: rules over several values of one test, e.g. "HB:L & MCV:L & MCH:L" gives
     "Microcytic hypochromic anaemia ...". The matching rules make the suggested interpretation.
   - lab.LabOrder.Interpretation: the interpretation printed under the test (the lab may change it).
   Notes and rules below are starting texts; the lab's pathologist should review and edit them in Lab tests.
   ===================================================================== */
IF COL_LENGTH('lab.Parameter', 'NoteLow') IS NULL
    ALTER TABLE lab.Parameter ADD NoteLow nvarchar(300) NULL, NoteHigh nvarchar(300) NULL, NoteCritLow nvarchar(300) NULL,
        NoteCritHigh nvarchar(300) NULL, NoteAbnormal nvarchar(300) NULL;
GO
IF COL_LENGTH('lab.Result', 'Note') IS NULL
    ALTER TABLE lab.Result ADD Note nvarchar(300) NULL;
GO
IF COL_LENGTH('lab.LabOrder', 'Interpretation') IS NULL
    ALTER TABLE lab.LabOrder ADD Interpretation nvarchar(2000) NULL;
GO
IF OBJECT_ID('lab.InterpRule') IS NULL
    CREATE TABLE lab.InterpRule (
        RuleId     int IDENTITY(1,1) NOT NULL CONSTRAINT PK_LabInterpRule PRIMARY KEY,
        Name       nvarchar(100)  NOT NULL CONSTRAINT UQ_LabInterpRule_Name UNIQUE,
        Condition  varchar(400)   NOT NULL,   -- clauses joined by &: CODE:L, CODE:H, CODE:LL, CODE:HH, CODE:N, CODE:A, CODE>=n, CODE<n …
        [Text]     nvarchar(600)  NOT NULL,
        SortOrder  int            NOT NULL CONSTRAINT DF_LabInterpRule_Sort DEFAULT (100),
        IsActive   bit            NOT NULL CONSTRAINT DF_LabInterpRule_Active DEFAULT (1),
        CreatedAt  datetime2(3)   NOT NULL CONSTRAINT DF_LabInterpRule_At DEFAULT (sysutcdatetime()),
        CreatedBy  varchar(50)    NOT NULL,
        UpdatedAt  datetime2(3)   NULL,
        UpdatedBy  varchar(50)    NULL
    );
GO

-- Notes for the standard parameters, only where none is set yet (edits in Lab tests are kept).
UPDATE p SET NoteLow = v.L, NoteHigh = v.H, NoteCritLow = v.LL, NoteCritHigh = v.HH, NoteAbnormal = v.A, UpdatedBy = 'change-061', UpdatedAt = sysutcdatetime()
  FROM lab.Parameter p JOIN (VALUES
    (N'HB',     N'Low haemoglobin (anaemia)', N'Raised haemoglobin', N'Severe anaemia – critical value', N'Very high haemoglobin – critical value', NULL),
    (N'RBC',    N'Low RBC count', N'Raised RBC count (erythrocytosis)', NULL, NULL, NULL),
    (N'PCV',    N'Low haematocrit', N'Raised haematocrit', NULL, NULL, NULL),
    (N'MCV',    N'Microcytosis (small red cells)', N'Macrocytosis (large red cells)', NULL, NULL, NULL),
    (N'MCH',    N'Hypochromia', N'Raised MCH', NULL, NULL, NULL),
    (N'MCHC',   N'Hypochromia', N'Raised MCHC (may be seen in spherocytosis)', NULL, NULL, NULL),
    (N'RDW',    NULL, N'Anisocytosis (variation in red cell size)', NULL, NULL, NULL),
    (N'TLC',    N'Leucopenia', N'Leucocytosis', N'Severe leucopenia – critical value', N'Marked leucocytosis – critical value', NULL),
    (N'NEUT',   N'Neutropenia', N'Neutrophilia', NULL, NULL, NULL),
    (N'LYMPH',  N'Lymphopenia', N'Lymphocytosis', NULL, NULL, NULL),
    (N'MONO',   NULL, N'Monocytosis', NULL, NULL, NULL),
    (N'EOS',    NULL, N'Eosinophilia', NULL, NULL, NULL),
    (N'BASO',   NULL, N'Basophilia', NULL, NULL, NULL),
    (N'PLT',    N'Thrombocytopenia', N'Thrombocytosis', N'Severe thrombocytopenia – critical value', N'Extreme thrombocytosis – critical value', NULL),
    (N'ESR',    NULL, N'Raised ESR (a non-specific sign of inflammation)', NULL, NULL, NULL),
    (N'GLU_F',  N'Low glucose', N'Raised fasting glucose', N'Hypoglycaemia – critical value', N'Marked hyperglycaemia – critical value', NULL),
    (N'GLU_PP', N'Low glucose', N'Raised post-prandial glucose', N'Hypoglycaemia – critical value', N'Marked hyperglycaemia – critical value', NULL),
    (N'GLU_R',  N'Low glucose', N'Raised random glucose', N'Hypoglycaemia – critical value', N'Marked hyperglycaemia – critical value', NULL),
    (N'HBA1C',  NULL, N'Raised HbA1c', NULL, NULL, NULL),
    (N'CHOL',   NULL, N'Raised total cholesterol', NULL, NULL, NULL),
    (N'TG',     NULL, N'Raised triglycerides', NULL, NULL, NULL),
    (N'HDL',    N'Low HDL cholesterol', NULL, NULL, NULL, NULL),
    (N'LDL',    NULL, N'Raised LDL cholesterol', NULL, NULL, NULL),
    (N'TBIL',   NULL, N'Hyperbilirubinaemia', NULL, N'Very high bilirubin – critical value', NULL),
    (N'DBIL',   NULL, N'Raised direct (conjugated) bilirubin', NULL, NULL, NULL),
    (N'SGOT',   NULL, N'Raised AST', NULL, NULL, NULL),
    (N'SGPT',   NULL, N'Raised ALT', NULL, NULL, NULL),
    (N'ALP',    N'Low ALP', N'Raised ALP', NULL, NULL, NULL),
    (N'TP',     N'Low total protein', N'Raised total protein', NULL, NULL, NULL),
    (N'ALB',    N'Hypoalbuminaemia', NULL, NULL, NULL, NULL),
    (N'GLOB',   N'Low globulin', N'Raised globulin', NULL, NULL, NULL),
    (N'UREA',   N'Low blood urea', N'Raised blood urea', NULL, N'Very high urea – critical value', NULL),
    (N'CREAT',  NULL, N'Raised creatinine', NULL, N'Very high creatinine – critical value', NULL),
    (N'UA',     NULL, N'Hyperuricaemia', NULL, NULL, NULL),
    (N'NA',     N'Hyponatraemia', N'Hypernatraemia', N'Severe hyponatraemia – critical value', N'Severe hypernatraemia – critical value', NULL),
    (N'K',      N'Hypokalaemia', N'Hyperkalaemia (exclude a haemolysed sample)', N'Severe hypokalaemia – critical value', N'Severe hyperkalaemia – critical value', NULL),
    (N'CL',     N'Hypochloraemia', N'Hyperchloraemia', NULL, NULL, NULL),
    (N'T3',     N'Low T3', N'Raised T3', NULL, NULL, NULL),
    (N'T4',     N'Low T4', N'Raised T4', NULL, NULL, NULL),
    (N'TSH',    N'Low TSH', N'Raised TSH', NULL, NULL, NULL),
    (N'U_PH',   N'Acidic urine', N'Alkaline urine', NULL, NULL, NULL),
    (N'U_PROT', NULL, NULL, NULL, NULL, N'Proteinuria'),
    (N'U_SUGAR',NULL, NULL, NULL, NULL, N'Glycosuria'),
    (N'U_KET',  NULL, NULL, NULL, NULL, N'Ketonuria'),
    (N'U_PUS',  NULL, NULL, NULL, NULL, N'Pus cells raised (pyuria)'),
    (N'U_RBC',  NULL, NULL, NULL, NULL, N'Red cells in urine (haematuria)'),
    (N'U_CAST', NULL, NULL, NULL, NULL, N'Casts present'),
    (N'U_CRYST',NULL, NULL, NULL, NULL, N'Crystals present')
  ) AS v (Code, L, H, LL, HH, A) ON v.Code = p.Code
 WHERE p.NoteLow IS NULL AND p.NoteHigh IS NULL AND p.NoteCritLow IS NULL AND p.NoteCritHigh IS NULL AND p.NoteAbnormal IS NULL;
GO

-- Rules over several values; added once by name (edits and deletions in Lab tests are kept).
INSERT lab.InterpRule (Name, Condition, [Text], SortOrder, CreatedBy)
SELECT v.Name, v.Cond, v.Txt, v.Sort, 'change-061'
  FROM (VALUES
    (N'Pancytopenia', 'HB:L & TLC:L & PLT:L', N'Pancytopenia (low haemoglobin, leucocytes and platelets). Peripheral smear review and further evaluation are suggested.', 10),
    (N'Microcytic hypochromic anaemia', 'HB:L & MCV:L & MCH:L', N'Microcytic hypochromic anaemia. Common causes are iron deficiency and thalassaemia trait; serum ferritin / iron studies and a peripheral smear are suggested.', 20),
    (N'Macrocytic anaemia', 'HB:L & MCV:H', N'Macrocytic anaemia. Vitamin B12 and folate levels and a peripheral smear are suggested.', 30),
    (N'Normocytic anaemia', 'HB:L & MCV:N', N'Normocytic anaemia. Consider blood loss, chronic disease, renal disease or haemolysis; a reticulocyte count may help.', 40),
    (N'Neutrophilic leucocytosis', 'TLC:H & NEUT:H', N'Neutrophilic leucocytosis, as may be seen in bacterial infection or inflammation.', 50),
    (N'Lymphocytic leucocytosis', 'TLC:H & LYMPH:H', N'Leucocytosis with lymphocytosis, as may be seen in viral infection. Correlate clinically.', 60),
    (N'Eosinophilia', 'EOS:H', N'Eosinophilia, as may be seen in allergic conditions or parasitic infestation.', 70),
    (N'Thrombocytopenia', 'PLT:L', N'Thrombocytopenia. Confirmation on a peripheral smear is suggested to exclude platelet clumping.', 80),
    (N'Fasting glucose – diabetic range', 'GLU_F>=126', N'Fasting plasma glucose is in the diabetic range (126 mg/dL or more). Confirm with a repeat test or HbA1c.', 110),
    (N'Fasting glucose – impaired', 'GLU_F>=100 & GLU_F<126', N'Impaired fasting glucose (100–125 mg/dL).', 120),
    (N'Post-prandial glucose – diabetic range', 'GLU_PP>=200', N'2-hour post-prandial glucose is in the diabetic range (200 mg/dL or more).', 130),
    (N'Post-prandial glucose – impaired', 'GLU_PP>=140 & GLU_PP<200', N'Post-prandial glucose is in the impaired glucose tolerance range (140–199 mg/dL).', 140),
    (N'Random glucose – high', 'GLU_R>=200', N'Random glucose of 200 mg/dL or more; with typical symptoms this is consistent with diabetes mellitus.', 150),
    (N'HbA1c – diabetic range', 'HBA1C>=6.5', N'HbA1c is in the diabetic range (6.5% or more).', 160),
    (N'HbA1c – prediabetes', 'HBA1C>=5.7 & HBA1C<6.5', N'HbA1c is in the prediabetes range (5.7–6.4%).', 170),
    (N'Total cholesterol – high', 'CHOL>=240', N'High total cholesterol (240 mg/dL or more).', 210),
    (N'LDL – high', 'LDL>=160', N'High LDL cholesterol (160 mg/dL or more).', 220),
    (N'Triglycerides – very high', 'TG>=500', N'Very high triglycerides (500 mg/dL or more), with a risk of pancreatitis.', 230),
    (N'HDL – low', 'HDL:L', N'Low HDL cholesterol, an added cardiovascular risk factor.', 240),
    (N'Conjugated hyperbilirubinaemia', 'TBIL:H & DBIL:H', N'Raised bilirubin with a raised direct fraction (conjugated hyperbilirubinaemia); consider hepatocellular or obstructive causes.', 310),
    (N'Unconjugated hyperbilirubinaemia', 'TBIL:H & DBIL:N', N'Raised bilirubin with a normal direct fraction (unconjugated hyperbilirubinaemia); consider haemolysis or Gilbert syndrome.', 320),
    (N'Hepatocellular pattern', 'SGOT:H & SGPT:H', N'Raised transaminases, suggesting hepatocellular injury. Correlate clinically.', 330),
    (N'Cholestatic pattern', 'ALP:H & DBIL:H', N'Raised ALP with direct hyperbilirubinaemia suggests a cholestatic pattern.', 340),
    (N'Low albumin', 'ALB:L', N'Low albumin, as may be seen in liver disease, malnutrition or protein loss.', 350),
    (N'Impaired renal function', 'UREA:H & CREAT:H', N'Raised urea and creatinine suggest impaired renal function. Correlate with eGFR and urine output.', 410),
    (N'Primary hypothyroidism', 'TSH:H & T4:L', N'High TSH with low T4, consistent with primary hypothyroidism.', 510),
    (N'Subclinical hypothyroidism', 'TSH:H & T4:N', N'High TSH with normal T4, consistent with subclinical hypothyroidism. A repeat test in 6–8 weeks is suggested.', 520),
    (N'Hyperthyroidism', 'TSH:L & T4:H', N'Low TSH with high T4, consistent with hyperthyroidism.', 530),
    (N'Subclinical hyperthyroidism', 'TSH:L & T4:N', N'Low TSH with normal T4, consistent with subclinical hyperthyroidism; free T3 / free T4 may help.', 540),
    (N'Urine – glycosuria', 'U_SUGAR:A', N'Glycosuria; correlate with blood glucose.', 610),
    (N'Urine – proteinuria', 'U_PROT:A', N'Proteinuria; urine albumin or protein to creatinine ratio is suggested.', 620),
    (N'Urine – infection', 'U_PUS:A', N'Pus cells are raised, suggesting urinary tract infection; urine culture is suggested.', 630)
  ) AS v (Name, Cond, Txt, Sort)
 WHERE NOT EXISTS (SELECT 1 FROM lab.InterpRule r WHERE r.Name = v.Name);
GO
PRINT 'Change 061 done: lab interpretations.';
GO
