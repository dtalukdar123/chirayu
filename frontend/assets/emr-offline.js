/*
 * Offline test mode for the doctor workbench (no server). Same rules as Emr/EmrService.cs.
 * Load after hmis.js, opd-offline.js and billing-offline.js. Does nothing when a server is configured.
 * Also gives billing-offline.js the doctor's pending orders: HMIS.emrOffline.pendingOrders / order / markBilled / unbill.
 */
(function () {
  // Allergen classes and medicine patterns: the same list as database\027_drug_allergy.sql.
  // Substitutes for a medicine stopped by an allergy: the same list as database\028_drug_substitutes.sql.
  const SUBSTITUTES = [{"allergenCode": "SULFA", "forPattern": "silver sulfadiazine", "generic": "Povidone iodine", "note": "Burns and wounds (check for iodine allergy)", "sortOrder": 10}, {"allergenCode": "SULFA", "forPattern": "silver sulfadiazine", "generic": "Mupirocin", "note": "Small infected wounds and burns", "sortOrder": 20}, {"allergenCode": "SULFA", "forPattern": "silver sulfadiazine", "generic": "Nitrofurazone", "note": "Burns dressing", "sortOrder": 30}, {"allergenCode": "SULFA", "forPattern": "sulfamethoxazole", "generic": "Nitrofurantoin", "note": "Uncomplicated urinary infection", "sortOrder": 10}, {"allergenCode": "SULFA", "forPattern": "sulfamethoxazole", "generic": "Fosfomycin", "note": "Uncomplicated urinary infection (single dose)", "sortOrder": 20}, {"allergenCode": "SULFA", "forPattern": "sulfamethoxazole", "generic": "Doxycycline", "note": "Respiratory and skin infections", "sortOrder": 30}, {"allergenCode": "SULFA", "forPattern": "sulfamethoxazole", "generic": "Azithromycin", "note": "Respiratory infections", "sortOrder": 40}, {"allergenCode": "SULFA", "forPattern": "cotrimoxazole", "generic": "Nitrofurantoin", "note": "Uncomplicated urinary infection", "sortOrder": 10}, {"allergenCode": "SULFA", "forPattern": "cotrimoxazole", "generic": "Fosfomycin", "note": "Uncomplicated urinary infection (single dose)", "sortOrder": 20}, {"allergenCode": "SULFA", "forPattern": "cotrimoxazole", "generic": "Doxycycline", "note": "Respiratory and skin infections", "sortOrder": 30}, {"allergenCode": "SULFA", "forPattern": "cotrimoxazole", "generic": "Azithromycin", "note": "Respiratory infections", "sortOrder": 40}, {"allergenCode": "SULFA", "forPattern": "sulfasalazine", "generic": "Mesalamine", "note": "Ulcerative colitis (sulfa-free 5-ASA)", "sortOrder": 10}, {"allergenCode": "SULFA", "forPattern": "sulfasalazine", "generic": "Hydroxychloroquine", "note": "Rheumatoid arthritis, with specialist advice", "sortOrder": 20}, {"allergenCode": "SULFA", "forPattern": "sulfacetamide", "generic": "Moxifloxacin", "note": "Bacterial conjunctivitis (eye drops)", "sortOrder": 10}, {"allergenCode": "SULFA", "forPattern": "sulfacetamide", "generic": "Tobramycin", "note": "Bacterial conjunctivitis (eye drops)", "sortOrder": 20}, {"allergenCode": "PENICILLIN", "forPattern": "", "generic": "Azithromycin", "note": "Respiratory, throat and ENT infections", "sortOrder": 10}, {"allergenCode": "PENICILLIN", "forPattern": "", "generic": "Doxycycline", "note": "Respiratory and skin infections", "sortOrder": 20}, {"allergenCode": "PENICILLIN", "forPattern": "", "generic": "Clindamycin", "note": "Skin, dental and throat infections", "sortOrder": 30}, {"allergenCode": "CEPHALOSPORIN", "forPattern": "", "generic": "Azithromycin", "note": "Respiratory and ENT infections", "sortOrder": 10}, {"allergenCode": "CEPHALOSPORIN", "forPattern": "", "generic": "Doxycycline", "note": "Respiratory and skin infections", "sortOrder": 20}, {"allergenCode": "CEPHALOSPORIN", "forPattern": "", "generic": "Nitrofurantoin", "note": "Uncomplicated urinary infection", "sortOrder": 30}, {"allergenCode": "CEPHALOSPORIN", "forPattern": "", "generic": "Levofloxacin", "note": "Respiratory or urinary infection in adults", "sortOrder": 40}, {"allergenCode": "QUINOLONE", "forPattern": "", "generic": "Nitrofurantoin", "note": "Uncomplicated urinary infection", "sortOrder": 10}, {"allergenCode": "QUINOLONE", "forPattern": "", "generic": "Cefixime", "note": "Urinary infection, typhoid", "sortOrder": 20}, {"allergenCode": "QUINOLONE", "forPattern": "", "generic": "Azithromycin", "note": "Respiratory infections, typhoid", "sortOrder": 30}, {"allergenCode": "QUINOLONE", "forPattern": "", "generic": "Doxycycline", "note": "Respiratory and skin infections", "sortOrder": 40}, {"allergenCode": "MACROLIDE", "forPattern": "", "generic": "Doxycycline", "note": "Respiratory and skin infections", "sortOrder": 10}, {"allergenCode": "MACROLIDE", "forPattern": "", "generic": "Amoxicillin", "note": "Respiratory and ENT infections", "sortOrder": 20}, {"allergenCode": "TETRACYCLINE", "forPattern": "", "generic": "Azithromycin", "note": "Respiratory and skin infections", "sortOrder": 10}, {"allergenCode": "TETRACYCLINE", "forPattern": "", "generic": "Amoxicillin", "note": "Respiratory and ENT infections", "sortOrder": 20}, {"allergenCode": "NSAID", "forPattern": "", "generic": "Paracetamol", "note": "Pain and fever", "sortOrder": 10}, {"allergenCode": "ASPIRIN", "forPattern": "", "generic": "Paracetamol", "note": "Pain and fever", "sortOrder": 10}, {"allergenCode": "ASPIRIN", "forPattern": "", "generic": "Clopidogrel", "note": "Antiplatelet instead of aspirin (heart, stroke)", "sortOrder": 20}, {"allergenCode": "OPIOID", "forPattern": "", "generic": "Paracetamol", "note": "Mild to moderate pain", "sortOrder": 10}, {"allergenCode": "OPIOID", "forPattern": "", "generic": "Diclofenac", "note": "Pain with inflammation (check kidneys, stomach)", "sortOrder": 20}, {"allergenCode": "ANTIEPILEPTIC", "forPattern": "", "generic": "Levetiracetam", "note": "Seizures", "sortOrder": 10}, {"allergenCode": "ANTIEPILEPTIC", "forPattern": "", "generic": "Sodium valproate", "note": "Seizures (avoid in pregnancy)", "sortOrder": 20}, {"allergenCode": "ACEI", "forPattern": "", "generic": "Telmisartan", "note": "Hypertension (ARB; angioedema is rare but possible)", "sortOrder": 10}, {"allergenCode": "ACEI", "forPattern": "", "generic": "Amlodipine", "note": "Hypertension", "sortOrder": 20}];
  const ALLERGENS = [{"code": "SULFA", "name": "Sulfonamides (sulfa drugs)", "kind": "DRUG", "sortOrder": 10, "synonyms": ["sulfa", "sulpha", "sulphur", "sulfur", "sulfonamide", "sulphonamide", "sulfonamides", "sulphonamides", "septran", "bactrim"], "rules": [{"pattern": "sulfamethoxazole", "level": "ALLERGY", "note": null}, {"pattern": "sulphamethoxazole", "level": "ALLERGY", "note": null}, {"pattern": "cotrimoxazole", "level": "ALLERGY", "note": null}, {"pattern": "co-trimoxazole", "level": "ALLERGY", "note": null}, {"pattern": "sulfadiazine", "level": "ALLERGY", "note": null}, {"pattern": "sulphadiazine", "level": "ALLERGY", "note": null}, {"pattern": "sulfasalazine", "level": "ALLERGY", "note": null}, {"pattern": "sulphasalazine", "level": "ALLERGY", "note": null}, {"pattern": "sulfacetamide", "level": "ALLERGY", "note": null}, {"pattern": "sulphacetamide", "level": "ALLERGY", "note": null}, {"pattern": "sulfadoxine", "level": "ALLERGY", "note": null}, {"pattern": "dapsone", "level": "ALLERGY", "note": null}, {"pattern": "furosemide", "level": "CROSS", "note": "Non-antibiotic sulfonamide: cross-reaction is uncommon but possible."}, {"pattern": "frusemide", "level": "CROSS", "note": "Non-antibiotic sulfonamide: cross-reaction is uncommon but possible."}, {"pattern": "torsemide", "level": "CROSS", "note": "Non-antibiotic sulfonamide: cross-reaction is uncommon but possible."}, {"pattern": "torasemide", "level": "CROSS", "note": "Non-antibiotic sulfonamide: cross-reaction is uncommon but possible."}, {"pattern": "bumetanide", "level": "CROSS", "note": "Non-antibiotic sulfonamide: cross-reaction is uncommon but possible."}, {"pattern": "hydrochlorothiazide", "level": "CROSS", "note": "Non-antibiotic sulfonamide: cross-reaction is uncommon but possible."}, {"pattern": "chlorthalidone", "level": "CROSS", "note": "Non-antibiotic sulfonamide: cross-reaction is uncommon but possible."}, {"pattern": "chlortalidone", "level": "CROSS", "note": "Non-antibiotic sulfonamide: cross-reaction is uncommon but possible."}, {"pattern": "indapamide", "level": "CROSS", "note": "Non-antibiotic sulfonamide: cross-reaction is uncommon but possible."}, {"pattern": "metolazone", "level": "CROSS", "note": "Non-antibiotic sulfonamide: cross-reaction is uncommon but possible."}, {"pattern": "acetazolamide", "level": "CROSS", "note": "Non-antibiotic sulfonamide: cross-reaction is uncommon but possible."}, {"pattern": "glimepiride", "level": "CROSS", "note": "Non-antibiotic sulfonamide: cross-reaction is uncommon but possible."}, {"pattern": "gliclazide", "level": "CROSS", "note": "Non-antibiotic sulfonamide: cross-reaction is uncommon but possible."}, {"pattern": "glibenclamide", "level": "CROSS", "note": "Non-antibiotic sulfonamide: cross-reaction is uncommon but possible."}, {"pattern": "glipizide", "level": "CROSS", "note": "Non-antibiotic sulfonamide: cross-reaction is uncommon but possible."}, {"pattern": "celecoxib", "level": "CROSS", "note": "Non-antibiotic sulfonamide: cross-reaction is uncommon but possible."}, {"pattern": "zonisamide", "level": "CROSS", "note": "Non-antibiotic sulfonamide: cross-reaction is uncommon but possible."}]}, {"code": "PENICILLIN", "name": "Penicillins", "kind": "DRUG", "sortOrder": 20, "synonyms": ["penicillin", "penicillins", "augmentin"], "rules": [{"pattern": "cillin", "level": "ALLERGY", "note": null}, {"pattern": "benzathine", "level": "ALLERGY", "note": null}, {"pattern": "cef", "level": "CROSS", "note": "Beta-lactam: a small cross-reaction risk with penicillin allergy."}, {"pattern": "ceph", "level": "CROSS", "note": "Beta-lactam: a small cross-reaction risk with penicillin allergy."}, {"pattern": "penem", "level": "CROSS", "note": "Beta-lactam: a small cross-reaction risk with penicillin allergy."}]}, {"code": "CEPHALOSPORIN", "name": "Cephalosporins", "kind": "DRUG", "sortOrder": 30, "synonyms": ["cephalosporin", "cephalosporins"], "rules": [{"pattern": "cef", "level": "ALLERGY", "note": null}, {"pattern": "ceph", "level": "ALLERGY", "note": null}, {"pattern": "cillin", "level": "CROSS", "note": "Beta-lactam: a small cross-reaction risk with cephalosporin allergy."}, {"pattern": "penem", "level": "CROSS", "note": "Beta-lactam: a small cross-reaction risk with cephalosporin allergy."}]}, {"code": "CARBAPENEM", "name": "Carbapenems", "kind": "DRUG", "sortOrder": 40, "synonyms": ["carbapenem", "carbapenems"], "rules": [{"pattern": "penem", "level": "ALLERGY", "note": null}, {"pattern": "cillin", "level": "CROSS", "note": "Beta-lactam: a small cross-reaction risk with carbapenem allergy."}, {"pattern": "cef", "level": "CROSS", "note": "Beta-lactam: a small cross-reaction risk with carbapenem allergy."}, {"pattern": "ceph", "level": "CROSS", "note": "Beta-lactam: a small cross-reaction risk with carbapenem allergy."}]}, {"code": "NSAID", "name": "NSAIDs (painkillers)", "kind": "DRUG", "sortOrder": 50, "synonyms": ["nsaid", "nsaids"], "rules": [{"pattern": "ibuprofen", "level": "ALLERGY", "note": null}, {"pattern": "diclofenac", "level": "ALLERGY", "note": null}, {"pattern": "aceclofenac", "level": "ALLERGY", "note": null}, {"pattern": "naproxen", "level": "ALLERGY", "note": null}, {"pattern": "ketorolac", "level": "ALLERGY", "note": null}, {"pattern": "mefenamic", "level": "ALLERGY", "note": null}, {"pattern": "indomethacin", "level": "ALLERGY", "note": null}, {"pattern": "indometacin", "level": "ALLERGY", "note": null}, {"pattern": "piroxicam", "level": "ALLERGY", "note": null}, {"pattern": "lornoxicam", "level": "ALLERGY", "note": null}, {"pattern": "meloxicam", "level": "ALLERGY", "note": null}, {"pattern": "etoricoxib", "level": "ALLERGY", "note": null}, {"pattern": "celecoxib", "level": "ALLERGY", "note": null}, {"pattern": "nimesulide", "level": "ALLERGY", "note": null}, {"pattern": "ketoprofen", "level": "ALLERGY", "note": null}, {"pattern": "flurbiprofen", "level": "ALLERGY", "note": null}, {"pattern": "etodolac", "level": "ALLERGY", "note": null}, {"pattern": "aspirin", "level": "ALLERGY", "note": null}, {"pattern": "acetylsalicylic", "level": "ALLERGY", "note": null}]}, {"code": "ASPIRIN", "name": "Aspirin", "kind": "DRUG", "sortOrder": 60, "synonyms": ["aspirin", "disprin", "ecosprin"], "rules": [{"pattern": "aspirin", "level": "ALLERGY", "note": null}, {"pattern": "acetylsalicylic", "level": "ALLERGY", "note": null}, {"pattern": "ibuprofen", "level": "CROSS", "note": "NSAIDs can cause the same reaction in aspirin-sensitive patients."}, {"pattern": "diclofenac", "level": "CROSS", "note": "NSAIDs can cause the same reaction in aspirin-sensitive patients."}, {"pattern": "aceclofenac", "level": "CROSS", "note": "NSAIDs can cause the same reaction in aspirin-sensitive patients."}, {"pattern": "naproxen", "level": "CROSS", "note": "NSAIDs can cause the same reaction in aspirin-sensitive patients."}, {"pattern": "ketorolac", "level": "CROSS", "note": "NSAIDs can cause the same reaction in aspirin-sensitive patients."}, {"pattern": "mefenamic", "level": "CROSS", "note": "NSAIDs can cause the same reaction in aspirin-sensitive patients."}, {"pattern": "indomethacin", "level": "CROSS", "note": "NSAIDs can cause the same reaction in aspirin-sensitive patients."}, {"pattern": "piroxicam", "level": "CROSS", "note": "NSAIDs can cause the same reaction in aspirin-sensitive patients."}, {"pattern": "etoricoxib", "level": "CROSS", "note": "NSAIDs can cause the same reaction in aspirin-sensitive patients."}, {"pattern": "nimesulide", "level": "CROSS", "note": "NSAIDs can cause the same reaction in aspirin-sensitive patients."}, {"pattern": "ketoprofen", "level": "CROSS", "note": "NSAIDs can cause the same reaction in aspirin-sensitive patients."}]}, {"code": "QUINOLONE", "name": "Fluoroquinolones", "kind": "DRUG", "sortOrder": 70, "synonyms": ["quinolone", "quinolones", "fluoroquinolone", "fluoroquinolones"], "rules": [{"pattern": "floxacin", "level": "ALLERGY", "note": null}]}, {"code": "MACROLIDE", "name": "Macrolides", "kind": "DRUG", "sortOrder": 80, "synonyms": ["macrolide", "macrolides"], "rules": [{"pattern": "thromycin", "level": "ALLERGY", "note": null}]}, {"code": "TETRACYCLINE", "name": "Tetracyclines", "kind": "DRUG", "sortOrder": 90, "synonyms": ["tetracycline", "tetracyclines"], "rules": [{"pattern": "cycline", "level": "ALLERGY", "note": null}]}, {"code": "AMINOGLYCOSIDE", "name": "Aminoglycosides", "kind": "DRUG", "sortOrder": 100, "synonyms": ["aminoglycoside", "aminoglycosides"], "rules": [{"pattern": "gentamicin", "level": "ALLERGY", "note": null}, {"pattern": "amikacin", "level": "ALLERGY", "note": null}, {"pattern": "tobramycin", "level": "ALLERGY", "note": null}, {"pattern": "streptomycin", "level": "ALLERGY", "note": null}, {"pattern": "neomycin", "level": "ALLERGY", "note": null}, {"pattern": "netilmicin", "level": "ALLERGY", "note": null}]}, {"code": "NITROIMIDAZOLE", "name": "Metronidazole and related", "kind": "DRUG", "sortOrder": 110, "synonyms": [], "rules": [{"pattern": "nidazole", "level": "ALLERGY", "note": null}]}, {"code": "OPIOID", "name": "Opioids", "kind": "DRUG", "sortOrder": 120, "synonyms": ["opioid", "opioids", "opiate", "opiates"], "rules": [{"pattern": "morphine", "level": "ALLERGY", "note": null}, {"pattern": "tramadol", "level": "ALLERGY", "note": null}, {"pattern": "codeine", "level": "ALLERGY", "note": null}, {"pattern": "fentanyl", "level": "ALLERGY", "note": null}, {"pattern": "pethidine", "level": "ALLERGY", "note": null}, {"pattern": "tapentadol", "level": "ALLERGY", "note": null}, {"pattern": "buprenorphine", "level": "ALLERGY", "note": null}, {"pattern": "oxycodone", "level": "ALLERGY", "note": null}, {"pattern": "hydromorphone", "level": "ALLERGY", "note": null}, {"pattern": "methadone", "level": "ALLERGY", "note": null}, {"pattern": "nalbuphine", "level": "ALLERGY", "note": null}, {"pattern": "butorphanol", "level": "ALLERGY", "note": null}]}, {"code": "ANTIEPILEPTIC", "name": "Aromatic anti-epileptics", "kind": "DRUG", "sortOrder": 130, "synonyms": [], "rules": [{"pattern": "carbamazepine", "level": "ALLERGY", "note": null}, {"pattern": "oxcarbazepine", "level": "ALLERGY", "note": null}, {"pattern": "phenytoin", "level": "ALLERGY", "note": null}, {"pattern": "phenobarbital", "level": "ALLERGY", "note": null}, {"pattern": "phenobarbitone", "level": "ALLERGY", "note": null}, {"pattern": "primidone", "level": "ALLERGY", "note": null}, {"pattern": "lamotrigine", "level": "CROSS", "note": "Anti-epileptic: cross-sensitivity with aromatic anti-epileptics is possible."}]}, {"code": "ACEI", "name": "ACE inhibitors", "kind": "DRUG", "sortOrder": 140, "synonyms": ["ace inhibitor", "ace inhibitors"], "rules": [{"pattern": "enalapril", "level": "ALLERGY", "note": null}, {"pattern": "ramipril", "level": "ALLERGY", "note": null}, {"pattern": "lisinopril", "level": "ALLERGY", "note": null}, {"pattern": "perindopril", "level": "ALLERGY", "note": null}, {"pattern": "captopril", "level": "ALLERGY", "note": null}, {"pattern": "fosinopril", "level": "ALLERGY", "note": null}, {"pattern": "trandolapril", "level": "ALLERGY", "note": null}]}, {"code": "LOCALANAES", "name": "Local anaesthetics (amide)", "kind": "DRUG", "sortOrder": 150, "synonyms": ["local anaesthetic", "local anesthetic"], "rules": [{"pattern": "lidocaine", "level": "ALLERGY", "note": null}, {"pattern": "lignocaine", "level": "ALLERGY", "note": null}, {"pattern": "bupivacaine", "level": "ALLERGY", "note": null}, {"pattern": "ropivacaine", "level": "ALLERGY", "note": null}, {"pattern": "prilocaine", "level": "ALLERGY", "note": null}, {"pattern": "mepivacaine", "level": "ALLERGY", "note": null}, {"pattern": "articaine", "level": "ALLERGY", "note": null}]}, {"code": "CONTRAST", "name": "Iodinated contrast", "kind": "DRUG", "sortOrder": 160, "synonyms": ["contrast", "iodine", "dye"], "rules": [{"pattern": "iohexol", "level": "ALLERGY", "note": null}, {"pattern": "iopamidol", "level": "ALLERGY", "note": null}, {"pattern": "iodixanol", "level": "ALLERGY", "note": null}, {"pattern": "ioversol", "level": "ALLERGY", "note": null}, {"pattern": "iopromide", "level": "ALLERGY", "note": null}, {"pattern": "diatrizoate", "level": "ALLERGY", "note": null}, {"pattern": "iomeprol", "level": "ALLERGY", "note": null}]}, {"code": "LATEX", "name": "Latex", "kind": "OTHER", "sortOrder": 200, "synonyms": ["latex"], "rules": []}, {"code": "EGG", "name": "Egg", "kind": "FOOD", "sortOrder": 210, "synonyms": ["egg", "eggs"], "rules": []}, {"code": "MILK", "name": "Milk", "kind": "FOOD", "sortOrder": 220, "synonyms": ["milk", "dairy"], "rules": []}, {"code": "PEANUT", "name": "Peanut / nuts", "kind": "FOOD", "sortOrder": 230, "synonyms": ["peanut", "peanuts", "nut", "nuts"], "rules": []}, {"code": "SEAFOOD", "name": "Seafood / shellfish", "kind": "FOOD", "sortOrder": 240, "synonyms": ["seafood", "shellfish", "fish", "prawn", "prawns"], "rules": []}];
  'use strict';
  const H = window.HMIS;
  if (!H || !H.config.offline) return;
  const { store, offline } = H;
  const KEY = 'hmis.mock.emr';
  const SEED = {
    icd: [
      ["A01.0", "Typhoid fever"],
      ["A09", "Infectious gastroenteritis and colitis, unspecified"],
      ["A15.0", "Tuberculosis of lung"],
      ["A90", "Dengue fever [classical dengue]"],
      ["B01.9", "Varicella without complication"],
      ["B34.9", "Viral infection, unspecified"],
      ["B35.4", "Tinea corporis"],
      ["B37.0", "Candidal stomatitis"],
      ["B54", "Unspecified malaria"],
      ["B82.9", "Intestinal parasitism, unspecified"],
      ["B86", "Scabies"],
      ["D50.9", "Iron deficiency anaemia, unspecified"],
      ["D64.9", "Anaemia, unspecified"],
      ["E03.9", "Hypothyroidism, unspecified"],
      ["E05.9", "Thyrotoxicosis, unspecified"],
      ["E10.9", "Type 1 diabetes mellitus without complications"],
      ["E11.9", "Type 2 diabetes mellitus without complications"],
      ["E28.2", "Polycystic ovarian syndrome"],
      ["E55.9", "Vitamin D deficiency, unspecified"],
      ["E66.9", "Obesity, unspecified"],
      ["E78.5", "Hyperlipidaemia, unspecified"],
      ["E86", "Volume depletion (dehydration)"],
      ["F32.9", "Depressive episode, unspecified"],
      ["F41.1", "Generalized anxiety disorder"],
      ["F41.9", "Anxiety disorder, unspecified"],
      ["G40.9", "Epilepsy, unspecified"],
      ["G43.9", "Migraine, unspecified"],
      ["G44.2", "Tension-type headache"],
      ["G47.0", "Insomnia (disorders of initiating and maintaining sleep)"],
      ["G56.0", "Carpal tunnel syndrome"],
      ["H10.9", "Conjunctivitis, unspecified"],
      ["H25.9", "Senile cataract, unspecified"],
      ["H52.1", "Myopia"],
      ["H60.9", "Otitis externa, unspecified"],
      ["H61.2", "Impacted cerumen"],
      ["H66.9", "Otitis media, unspecified"],
      ["I10", "Essential (primary) hypertension"],
      ["I20.9", "Angina pectoris, unspecified"],
      ["I21.9", "Acute myocardial infarction, unspecified"],
      ["I25.1", "Atherosclerotic heart disease"],
      ["I48", "Atrial fibrillation and flutter"],
      ["I50.9", "Heart failure, unspecified"],
      ["I63.9", "Cerebral infarction, unspecified"],
      ["I83.9", "Varicose veins of lower extremities without ulcer or inflammation"],
      ["J00", "Acute nasopharyngitis [common cold]"],
      ["J01.9", "Acute sinusitis, unspecified"],
      ["J02.9", "Acute pharyngitis, unspecified"],
      ["J03.9", "Acute tonsillitis, unspecified"],
      ["J06.9", "Acute upper respiratory infection, unspecified"],
      ["J18.9", "Pneumonia, unspecified"],
      ["J20.9", "Acute bronchitis, unspecified"],
      ["J30.4", "Allergic rhinitis, unspecified"],
      ["J44.9", "Chronic obstructive pulmonary disease, unspecified"],
      ["J45.9", "Asthma, unspecified"],
      ["K02.9", "Dental caries, unspecified"],
      ["K05.1", "Chronic gingivitis"],
      ["K21.9", "Gastro-oesophageal reflux disease without oesophagitis"],
      ["K29.7", "Gastritis, unspecified"],
      ["K30", "Dyspepsia"],
      ["K37", "Unspecified appendicitis"],
      ["K40.9", "Inguinal hernia, without obstruction or gangrene"],
      ["K52.9", "Noninfective gastroenteritis and colitis, unspecified"],
      ["K58.9", "Irritable bowel syndrome without diarrhoea"],
      ["K59.0", "Constipation"],
      ["K64.9", "Haemorrhoids, unspecified"],
      ["K80.2", "Calculus of gallbladder without cholecystitis"],
      ["L02.9", "Cutaneous abscess, furuncle and carbuncle, unspecified"],
      ["L03.9", "Cellulitis, unspecified"],
      ["L20.9", "Atopic dermatitis, unspecified"],
      ["L23.9", "Allergic contact dermatitis, unspecified cause"],
      ["L30.9", "Dermatitis, unspecified"],
      ["L40.9", "Psoriasis, unspecified"],
      ["L50.9", "Urticaria, unspecified"],
      ["L70.0", "Acne vulgaris"],
      ["M06.9", "Rheumatoid arthritis, unspecified"],
      ["M10.9", "Gout, unspecified"],
      ["M17.9", "Gonarthrosis (knee osteoarthritis), unspecified"],
      ["M54.2", "Cervicalgia (neck pain)"],
      ["M54.5", "Low back pain"],
      ["M75.0", "Adhesive capsulitis of shoulder"],
      ["M79.1", "Myalgia"],
      ["M81.9", "Osteoporosis, unspecified"],
      ["N18.9", "Chronic kidney disease, unspecified"],
      ["N20.0", "Calculus of kidney"],
      ["N39.0", "Urinary tract infection, site not specified"],
      ["N40", "Hyperplasia of prostate"],
      ["N76.0", "Acute vaginitis"],
      ["N92.0", "Excessive and frequent menstruation with regular cycle"],
      ["N94.6", "Dysmenorrhoea, unspecified"],
      ["N97.9", "Female infertility, unspecified"],
      ["O21.0", "Mild hyperemesis gravidarum"],
      ["R05", "Cough"],
      ["R06.0", "Dyspnoea"],
      ["R07.4", "Chest pain, unspecified"],
      ["R10.4", "Other and unspecified abdominal pain"],
      ["R11", "Nausea and vomiting"],
      ["R19.7", "Diarrhoea, unspecified"],
      ["R42", "Dizziness and giddiness"],
      ["R50.9", "Fever, unspecified"],
      ["R51", "Headache"],
      ["R53", "Malaise and fatigue"],
      ["R63.4", "Abnormal weight loss"],
      ["S06.0", "Concussion"],
      ["S52.5", "Fracture of lower end of radius"],
      ["S61.9", "Open wound of wrist and hand, part unspecified"],
      ["S93.4", "Sprain and strain of ankle"],
      ["T14.9", "Injury, unspecified"],
      ["T63.0", "Toxic effect of snake venom"],
      ["T78.4", "Allergy, unspecified"],
      ["U07.1", "COVID-19, virus identified"],
      ["Z00.0", "General medical examination"],
      ["Z02.7", "Issue of medical certificate"],
      ["Z09.9", "Follow-up examination after unspecified treatment"],
      ["Z20.3", "Contact with and exposure to rabies"],
      ["Z23.5", "Need for immunization against tetanus alone"],
      ["Z30.0", "General counselling and advice on contraception"],
      ["Z34.9", "Supervision of normal pregnancy, unspecified"],
      ["Z71.3", "Dietary counselling and surveillance"],
      ["Z76.0", "Issue of repeat prescription"]
    ],
    drugs: [
      ["Paracetamol 500 mg", "Paracetamol", "TAB", "500 mg", "1 tab", "TDS", "ORAL", 3, "AF"],
      ["Paracetamol 650 mg", "Paracetamol", "TAB", "650 mg", "1 tab", "TDS", "ORAL", 3, "AF"],
      ["Paracetamol syrup 120 mg/5 ml", "Paracetamol", "SYP", "120 mg/5 ml", "5 ml", "TDS", "ORAL", 3, "AF"],
      ["Ibuprofen 400 mg", "Ibuprofen", "TAB", "400 mg", "1 tab", "TDS", "ORAL", 3, "AF"],
      ["Diclofenac 50 mg", "Diclofenac sodium", "TAB", "50 mg", "1 tab", "BD", "ORAL", 3, "AF"],
      ["Aceclofenac 100 mg + Paracetamol 325 mg", "Aceclofenac + Paracetamol", "TAB", "100/325 mg", "1 tab", "BD", "ORAL", 5, "AF"],
      ["Mefenamic acid 500 mg", "Mefenamic acid", "TAB", "500 mg", "1 tab", "TDS", "ORAL", 3, "AF"],
      ["Diclofenac gel 1%", "Diclofenac diethylamine", "GEL", "1%", "Apply", "TDS", "TOPICAL", 7, "APPLY"],
      ["Cetirizine 10 mg", "Cetirizine", "TAB", "10 mg", "1 tab", "HS", "ORAL", 5, "HS"],
      ["Levocetirizine 5 mg", "Levocetirizine", "TAB", "5 mg", "1 tab", "HS", "ORAL", 5, "HS"],
      ["Montelukast 10 mg + Levocetirizine 5 mg", "Montelukast + Levocetirizine", "TAB", "10/5 mg", "1 tab", "HS", "ORAL", 10, "HS"],
      ["Fexofenadine 120 mg", "Fexofenadine", "TAB", "120 mg", "1 tab", "OD", "ORAL", 5, null],
      ["Amoxicillin 500 mg", "Amoxicillin", "CAP", "500 mg", "1 cap", "TDS", "ORAL", 5, "AF"],
      ["Amoxicillin + Clavulanic acid 625 mg", "Amoxicillin + Clavulanic acid", "TAB", "500/125 mg", "1 tab", "BD", "ORAL", 5, "AF"],
      ["Azithromycin 500 mg", "Azithromycin", "TAB", "500 mg", "1 tab", "OD", "ORAL", 3, null],
      ["Cefixime 200 mg", "Cefixime", "TAB", "200 mg", "1 tab", "BD", "ORAL", 5, "AF"],
      ["Cefuroxime 500 mg", "Cefuroxime axetil", "TAB", "500 mg", "1 tab", "BD", "ORAL", 5, "AF"],
      ["Ciprofloxacin 500 mg", "Ciprofloxacin", "TAB", "500 mg", "1 tab", "BD", "ORAL", 5, "AF"],
      ["Ofloxacin 200 mg + Ornidazole 500 mg", "Ofloxacin + Ornidazole", "TAB", "200/500 mg", "1 tab", "BD", "ORAL", 5, "AF"],
      ["Doxycycline 100 mg", "Doxycycline", "CAP", "100 mg", "1 cap", "BD", "ORAL", 7, "AF"],
      ["Metronidazole 400 mg", "Metronidazole", "TAB", "400 mg", "1 tab", "TDS", "ORAL", 5, "AF"],
      ["Nitrofurantoin 100 mg", "Nitrofurantoin", "CAP", "100 mg", "1 cap", "BD", "ORAL", 5, "AF"],
      ["Fluconazole 150 mg", "Fluconazole", "TAB", "150 mg", "1 tab", "WEEKLY", "ORAL", 14, null],
      ["Albendazole 400 mg", "Albendazole", "TAB", "400 mg", "1 tab", "STAT", "ORAL", 1, "HS"],
      ["Pantoprazole 40 mg", "Pantoprazole", "TAB", "40 mg", "1 tab", "OD", "ORAL", 14, "BB"],
      ["Omeprazole 20 mg", "Omeprazole", "CAP", "20 mg", "1 cap", "OD", "ORAL", 14, "BB"],
      ["Rabeprazole 20 mg + Domperidone 30 mg SR", "Rabeprazole + Domperidone", "CAP", "20/30 mg", "1 cap", "OD", "ORAL", 14, "BB"],
      ["Domperidone 10 mg", "Domperidone", "TAB", "10 mg", "1 tab", "TDS", "ORAL", 5, "BF"],
      ["Ondansetron 4 mg", "Ondansetron", "TAB", "4 mg", "1 tab", "SOS", "ORAL", 3, null],
      ["Drotaverine 80 mg", "Drotaverine", "TAB", "80 mg", "1 tab", "SOS", "ORAL", 3, null],
      ["Dicyclomine 20 mg", "Dicyclomine", "TAB", "20 mg", "1 tab", "SOS", "ORAL", 3, null],
      ["Oral rehydration salts", "ORS (WHO formula)", "SACHET", "21.8 g", "1 sachet in 1 litre water", "SOS", "ORAL", 3, "AS_DIR"],
      ["Racecadotril 100 mg", "Racecadotril", "CAP", "100 mg", "1 cap", "TDS", "ORAL", 3, null],
      ["Lactulose solution", "Lactulose", "SOLN", "10 g/15 ml", "15 ml", "HS", "ORAL", 7, "HS"],
      ["Metformin 500 mg", "Metformin", "TAB", "500 mg", "1 tab", "BD", "ORAL", 30, "AF"],
      ["Metformin SR 1000 mg", "Metformin (sustained release)", "TAB", "1000 mg", "1 tab", "OD", "ORAL", 30, "AF"],
      ["Glimepiride 1 mg", "Glimepiride", "TAB", "1 mg", "1 tab", "OD", "ORAL", 30, "BB"],
      ["Cotrimoxazole DS", "Sulfamethoxazole + Trimethoprim", "TAB", "800/160 mg", "1 tab", "BD", "ORAL", 5, "AF"],
      ["Furosemide 40 mg", "Furosemide", "TAB", "40 mg", "1 tab", "OD", "ORAL", 7, "BB"],
      ["Ferrous sulphate 200 mg", "Ferrous sulphate", "TAB", "200 mg", "1 tab", "OD", "ORAL", 30, "AF"],
      ["Sitagliptin 100 mg", "Sitagliptin", "TAB", "100 mg", "1 tab", "OD", "ORAL", 30, null],
      ["Amlodipine 5 mg", "Amlodipine", "TAB", "5 mg", "1 tab", "OD", "ORAL", 30, null],
      ["Telmisartan 40 mg", "Telmisartan", "TAB", "40 mg", "1 tab", "OD", "ORAL", 30, null],
      ["Losartan 50 mg", "Losartan", "TAB", "50 mg", "1 tab", "OD", "ORAL", 30, null],
      ["Atenolol 50 mg", "Atenolol", "TAB", "50 mg", "1 tab", "OD", "ORAL", 30, null],
      ["Metoprolol succinate 25 mg", "Metoprolol succinate (extended release)", "TAB", "25 mg", "1 tab", "OD", "ORAL", 30, null],
      ["Atorvastatin 10 mg", "Atorvastatin", "TAB", "10 mg", "1 tab", "HS", "ORAL", 30, "HS"],
      ["Rosuvastatin 10 mg", "Rosuvastatin", "TAB", "10 mg", "1 tab", "HS", "ORAL", 30, "HS"],
      ["Aspirin 75 mg", "Acetylsalicylic acid", "TAB", "75 mg", "1 tab", "OD", "ORAL", 30, "AF"],
      ["Clopidogrel 75 mg", "Clopidogrel", "TAB", "75 mg", "1 tab", "OD", "ORAL", 30, "AF"],
      ["Levothyroxine 50 mcg", "Levothyroxine sodium", "TAB", "50 mcg", "1 tab", "OD", "ORAL", 30, "ES"],
      ["Prednisolone 10 mg", "Prednisolone", "TAB", "10 mg", "1 tab", "OD", "ORAL", 5, "AF"],
      ["Salbutamol inhaler 100 mcg", "Salbutamol", "INH", "100 mcg/puff", "2 puffs", "SOS", "INHAL", 30, null],
      ["Budesonide + Formoterol inhaler 200/6", "Budesonide + Formoterol", "INH", "200/6 mcg", "1 puff", "BD", "INHAL", 30, null],
      ["Dextromethorphan + Chlorpheniramine syrup", "Dextromethorphan + Chlorpheniramine", "SYP", "10/2 mg per 5 ml", "10 ml", "TDS", "ORAL", 5, null],
      ["Ambroxol syrup 30 mg/5 ml", "Ambroxol", "SYP", "30 mg/5 ml", "5 ml", "TDS", "ORAL", 5, "AF"],
      ["Vitamin D3 60000 IU", "Cholecalciferol", "CAP", "60000 IU", "1 cap", "WEEKLY", "ORAL", 56, "AF"],
      ["Calcium carbonate 500 mg + Vitamin D3", "Calcium carbonate + Cholecalciferol", "TAB", "500 mg/250 IU", "1 tab", "OD", "ORAL", 30, "AF"],
      ["Ferrous ascorbate + Folic acid", "Ferrous ascorbate + Folic acid", "TAB", "100 mg/1.5 mg", "1 tab", "OD", "ORAL", 30, "AF"],
      ["Folic acid 5 mg", "Folic acid", "TAB", "5 mg", "1 tab", "OD", "ORAL", 30, null],
      ["Methylcobalamin 1500 mcg", "Methylcobalamin", "TAB", "1500 mcg", "1 tab", "OD", "ORAL", 30, "AF"],
      ["Vitamin B complex", "Vitamin B complex", "CAP", null, "1 cap", "OD", "ORAL", 15, "AF"],
      ["Escitalopram 10 mg", "Escitalopram", "TAB", "10 mg", "1 tab", "OD", "ORAL", 30, null],
      ["Amitriptyline 10 mg", "Amitriptyline", "TAB", "10 mg", "1 tab", "HS", "ORAL", 30, "HS"],
      ["Pregabalin 75 mg", "Pregabalin", "CAP", "75 mg", "1 cap", "HS", "ORAL", 14, "HS"],
      ["Tranexamic acid 500 mg", "Tranexamic acid", "TAB", "500 mg", "1 tab", "TDS", "ORAL", 5, "AF"],
      ["Norethisterone 5 mg", "Norethisterone", "TAB", "5 mg", "1 tab", "TDS", "ORAL", 10, null],
      ["Mupirocin ointment 2%", "Mupirocin", "OINT", "2%", "Apply", "BD", "TOPICAL", 7, "APPLY"],
      ["Clotrimazole cream 1%", "Clotrimazole", "CREAM", "1%", "Apply", "BD", "TOPICAL", 14, "APPLY"],
      ["Betamethasone valerate cream 0.1%", "Betamethasone valerate", "CREAM", "0.1%", "Apply", "BD", "TOPICAL", 7, "APPLY"],
      ["Permethrin cream 5%", "Permethrin", "CREAM", "5%", "Apply neck down", "STAT", "TOPICAL", 1, "AS_DIR"],
      ["Povidone iodine ointment 5%", "Povidone iodine", "OINT", "5%", "Apply", "BD", "TOPICAL", 7, "APPLY"],
      ["Silver sulfadiazine cream 1%", "Silver sulfadiazine", "CREAM", "1%", "Apply", "BD", "TOPICAL", 7, "APPLY"],
      ["Ciprofloxacin eye drops 0.3%", "Ciprofloxacin", "DROP", "0.3%", "1 drop", "QID", "EYE", 5, null],
      ["Moxifloxacin eye drops 0.5%", "Moxifloxacin", "DROP", "0.5%", "1 drop", "QID", "EYE", 5, null],
      ["Carboxymethylcellulose eye drops 0.5%", "Carboxymethylcellulose", "DROP", "0.5%", "1 drop", "TDS", "EYE", 30, null],
      ["Saline nasal drops 0.65%", "Sodium chloride", "DROP", "0.65%", "2 drops", "TDS", "NASAL", 5, null],
      ["Xylometazoline nasal spray 0.1%", "Xylometazoline", "SPRAY", "0.1%", "1 spray", "BD", "NASAL", 5, null],
      ["Chlorhexidine mouthwash 0.2%", "Chlorhexidine gluconate", "SOLN", "0.2%", "10 ml", "BD", "ORAL", 7, "GARGLE"],
      ["Tetanus toxoid injection", "Tetanus toxoid", "INJ", "0.5 ml", "0.5 ml", "STAT", "IM", 1, null]
    ],
    freqs: [
      {"code": "OD", "name": "Once a day", "pattern": "1-0-0", "perDay": 1.0},
      {"code": "BD", "name": "Twice a day", "pattern": "1-0-1", "perDay": 2.0},
      {"code": "TDS", "name": "Three times a day", "pattern": "1-1-1", "perDay": 3.0},
      {"code": "QID", "name": "Four times a day", "pattern": "1-1-1-1", "perDay": 4.0},
      {"code": "HS", "name": "At bedtime", "pattern": "0-0-1", "perDay": 1.0},
      {"code": "Q4H", "name": "Every 4 hours", "pattern": null, "perDay": 6.0},
      {"code": "Q6H", "name": "Every 6 hours", "pattern": null, "perDay": 4.0},
      {"code": "Q8H", "name": "Every 8 hours", "pattern": null, "perDay": 3.0},
      {"code": "ALT", "name": "Alternate days", "pattern": null, "perDay": 0.5},
      {"code": "WEEKLY", "name": "Once a week", "pattern": null, "perDay": 0.143},
      {"code": "SOS", "name": "When needed (SOS)", "pattern": null, "perDay": null},
      {"code": "STAT", "name": "Once, immediately", "pattern": null, "perDay": null}
    ]
  };
  const CERT_KINDS = ['SICK', 'FITNESS', 'ATTEND', 'GENERAL'];

  function load() {
    let db = store.get(KEY, null);
    if (db) return db;
    db = { encounters: [], orders: [], referrals: [], certs: [], templates: [], clinical: {}, drugs: [], counters: {}, seq: {} };
    SEED.drugs.forEach(([name, generic, form, strength, dose, freq, route, days, instr], i) => db.drugs.push({
      id: i + 1, code: 'DRG' + String(i + 1).padStart(5, '0'), name, generic, form, strength, defaultDose: dose, defaultFrequency: freq, defaultRoute: route,
      defaultDays: days, defaultInstruction: instr, active: true }));
    db.seq.drug = db.drugs.length;
    store.set(KEY, db);
    return db;
  }
  const save = (db) => store.set(KEY, db);
  const next = (db, k) => (db.seq[k] = (db.seq[k] || 0) + 1);
  const opd = () => store.get('hmis.mock.opd', null);
  const saveOpd = (o) => store.set('hmis.mock.opd', o);
  const clean = (v, max) => { const t = String(v ?? '').trim(); return t ? t.slice(0, max) : null; };
  const pname = (p) => [p.firstName, p.middleName, p.lastName].filter(Boolean).join(' ');
  const patient = (uhid) => offline.patients().find((p) => p.uhid === uhid) || {};
  function err(status, message, field) { const e = new Error(message); e.status = status; if (field) e.errors = { [field]: [message] }; throw e; }
  function many(errors) { const k = Object.keys(errors); const e = new Error(k.length === 1 ? errors[k[0]][0] : 'Some fields need attention'); e.status = 400; e.errors = errors; throw e; }
  const pad = (n) => String(n).padStart(2, '0');
  const today = () => { const d = new Date(); return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`; };
  const addDays = (iso, n) => { const d = new Date(iso + 'T00:00:00'); d.setDate(d.getDate() + n); return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`; };
  const dayDiff = (a, b) => Math.round((new Date(b + 'T00:00:00') - new Date(a + 'T00:00:00')) / 86400000);
  const fy = () => { const d = new Date(); const s = d.getMonth() >= 3 ? d.getFullYear() : d.getFullYear() - 1; return `${pad(s % 100)}-${pad((s + 1) % 100)}`; };
  const lkOk = (type, code) => !code || (offline.lookups()[type] || window.HMIS_LOOKUPS.lookups[type] || []).some((x) => x.code === code && x.active !== false);
  const freq = (c) => SEED.freqs.find((f) => f.code === c);

  function me(who) {
    const o = opd(); if (!o || !H.staffOffline) return null;
    const d = o.doctors.find((x) => x.active && x.userId && H.staffOffline.username(x.userId) === String(who).toLowerCase());
    if (!d) return null;
    const dep = o.departments.find((x) => x.id === d.departmentId) || {};
    return { id: d.id, name: d.name, departmentId: d.departmentId, departmentName: dep.name };
  }
  async function services() {
    let b = store.get('hmis.mock.billing', null);
    if (!b) { await offline.route('GET', '/api/billing/services'); b = store.get('hmis.mock.billing', null); }
    return (b && b.services) || [];
  }

  function refDto(r) {
    const o = opd() || { doctors: [], departments: [] };
    const fd = o.doctors.find((x) => x.id === r.fromDoctorId) || {}, td = o.doctors.find((x) => x.id === r.toDoctorId), dep = o.departments.find((x) => x.id === r.toDepartmentId);
    const p = patient(r.uhid);
    return Object.assign({}, r, { fromDoctorName: fd.name, toDoctorName: td ? td.name : null, toDepartmentName: dep ? dep.name : null,
      patientName: pname(p), gender: p.gender, dob: p.dob, mobile: p.mobile });
  }
  const forDoctor = (r, doc, dep) => r.toDoctorId === doc || (!r.toDoctorId && r.toDepartmentId === dep);

  function head(visitId) {
    const o = opd();
    const v = o && o.visits.find((x) => x.id === Number(visitId));
    if (!v) err(404, 'Visit not found');
    const d = o.doctors.find((x) => x.id === v.doctorId) || {}, dep = o.departments.find((x) => x.id === v.departmentId) || {};
    const p = patient(v.uhid);
    return { o, v, d, dep, p };
  }
  function encDto(db, visitId) {
    const { v, d, dep, p } = head(visitId);
    const e = db.encounters.find((x) => x.visitId === v.id);
    const cl = db.clinical[v.uhid] || {};
    const out = {
      visitId: v.id, visitNo: v.visitNo, visitDate: v.visitDate, tokenNo: v.tokenNo, visitType: v.visitType, visitStatus: v.status, billStatus: v.billStatus,
      doctorId: v.doctorId, doctorName: d.name, doctorQualification: d.qualification, doctorDesignation: d.designation, doctorRegistrationNo: d.registrationNo,
      departmentId: v.departmentId, departmentName: dep.name, uhid: v.uhid, patientName: pname(p), gender: p.gender, dob: p.dob, mobile: p.mobile, bloodGroup: p.bloodGroup,
      isVip: !!p.isVip, payerName: null, allergies: cl.allergies || null, allergyCodes: cl.allergyCodes || [], chronicConditions: cl.chronicConditions || null,
      encounterId: null, status: 'NEW', version: null, diagnoses: [], medicines: [], orders: [], referrals: [], amendCount: 0
    };
    if (e) {
      Object.assign(out, {
        encounterId: e.id, status: e.status, version: e.version, amendCount: e.amendCount || 0,
        createdAt: e.createdAt, createdBy: e.createdBy, updatedAt: e.updatedAt, updatedBy: e.updatedBy, finalisedAt: e.finalisedAt, finalisedBy: e.finalisedBy,
        diagnoses: e.diagnoses.map((x) => Object.assign({}, x)),
        medicines: e.medicines.map((m) => { const f = freq(m.frequency); return Object.assign({}, m, { frequencyName: f ? f.name : null, pattern: f ? f.pattern : null }); }),
        orders: db.orders.filter((x) => x.encounterId === e.id && x.status !== 'CANCELLED').map((x) => Object.assign({}, x)),
        referrals: db.referrals.filter((x) => x.encounterId === e.id && x.status !== 'CANCELLED').map(refDto)
      });
      ['complaints', 'history', 'examination', 'impression', 'clinicalNotes', 'advice', 'tempF', 'pulse', 'respRate', 'bpSystolic', 'bpDiastolic', 'spO2', 'weightKg', 'heightCm',
        'followUpDays', 'followUpDate', 'followUpNote'].forEach((k) => { out[k] = e[k] ?? null; });
    }
    out.referredIn = db.referrals.filter((r) => r.uhid === v.uhid && (r.status === 'OPEN' || r.seenVisitId === v.id) && (!e || r.encounterId !== e.id) && forDoctor(r, v.doctorId, v.departmentId)).map(refDto);
    return out;
  }

  function range(errs, k, v, min, max, label) { if (v != null && (v < min || v > max)) errs[k] = [`${label} should be between ${min} and ${max}`]; }

  async function saveEncounter(db, visitId, b, finish, who) {
    const errs = {};
    range(errs, 'tempF', b.tempF, 90, 110, 'Temperature (°F)'); range(errs, 'pulse', b.pulse, 20, 250, 'Pulse'); range(errs, 'respRate', b.respRate, 4, 80, 'Respiratory rate');
    range(errs, 'bpSystolic', b.bpSystolic, 50, 260, 'Systolic BP'); range(errs, 'bpDiastolic', b.bpDiastolic, 30, 160, 'Diastolic BP'); range(errs, 'spO2', b.spO2, 50, 100, 'SpO2');
    range(errs, 'weightKg', b.weightKg, 0.3, 350, 'Weight (kg)'); range(errs, 'heightCm', b.heightCm, 25, 250, 'Height (cm)');
    if ((b.bpSystolic == null) !== (b.bpDiastolic == null)) errs.bpSystolic = ['Enter both BP numbers (systolic / diastolic)'];
    else if (b.bpSystolic != null && b.bpDiastolic >= b.bpSystolic) errs.bpDiastolic = ['Diastolic BP must be lower than systolic'];
    if (b.followUpDays != null && (b.followUpDays < 1 || b.followUpDays > 365)) errs.followUpDays = ['Follow-up is 1 to 365 days'];
    const diags = b.diagnoses || [], meds = b.medicines || [], orders = b.orders || [], refs = b.referrals || [];
    diags.forEach((d, i) => { if (!clean(d.description, 250) && !clean(d.icdCode, 10)) errs.diagnoses = [`Diagnosis ${i + 1}: write the diagnosis or pick an ICD code`]; });
    meds.forEach((m, i) => {
      if (!clean(m.drugName, 150) && !m.drugId) errs.medicines = [`Medicine ${i + 1}: choose or write the medicine`];
      if (m.days != null && (m.days < 1 || m.days > 365)) errs.medicines = [`Medicine ${i + 1}: days must be 1 to 365`];
    });
    orders.forEach((o, i) => { if (!o.orderId && !o.serviceId) errs.orders = [`Order ${i + 1}: choose the test or service`]; if (o.qty != null && (o.qty < 1 || o.qty > 99)) errs.orders = [`Order ${i + 1}: quantity 1 to 99`]; });
    refs.forEach((r, i) => {
      if (r.referralId) return;
      if (!r.toDepartmentId && !r.toDoctorId && !clean(r.externalTo, 150)) errs.referrals = [`Referral ${i + 1}: choose the department or doctor, or write where to`];
      if ((clean(r.reason, 500) || '').length < 3) errs.referrals = [`Referral ${i + 1}: write the reason`];
    });
    if (Object.keys(errs).length) many(errs);

    const { o, v, p } = head(visitId);
    if (v.status === 'CANCELLED') err(409, 'This visit was cancelled');
    let e = db.encounters.find((x) => x.visitId === v.id);
    if (e && e.status === 'FINAL') err(409, 'This consultation is finished. Use Amend to change it.');
    if (e && b.version !== e.version) err(409, `${e.updatedBy || e.createdBy} saved this note just now. Reload the note, then make your change again.`);
    diags.forEach((d) => { const c = clean(d.icdCode, 10); if (c && !SEED.icd.some((x) => x[0] === c.toUpperCase())) err(400, `ICD code ${c} is not in the list. Pick it from the search, or write the diagnosis without a code.`, 'diagnoses'); });
    meds.forEach((m, i) => {
      if (m.drugId && !db.drugs.some((x) => x.id === Number(m.drugId))) err(400, `Medicine ${i + 1} is not in the drug list any more`, 'medicines');
      if (m.frequency && !freq(m.frequency)) err(400, `Medicine ${i + 1}: choose how often from the list`, 'medicines');
      if (!lkOk('MED_ROUTE', m.route)) err(400, `Medicine ${i + 1}: choose the route from the list`, 'medicines');
      if (!lkOk('MED_INSTR', m.instruction)) err(400, `Medicine ${i + 1}: choose the instruction from the list`, 'medicines');
    });
    const svcs = await services();
    orders.filter((x) => !x.orderId).forEach((x) => {
      const s = svcs.find((y) => y.id === Number(x.serviceId));
      if (!s) err(400, 'One of the orders is not in the service master', 'orders');
      if (!s.active) err(400, `${s.name} is no longer offered`, 'orders');
      if (s.isSystem) err(400, `${s.name} cannot be ordered`, 'orders');
    });
    refs.filter((r) => !r.referralId).forEach((r) => {
      if (r.toDoctorId && !o.doctors.some((x) => x.id === Number(r.toDoctorId) && x.active)) err(400, 'Choose the doctor to refer to from the list', 'referrals');
      if (Number(r.toDoctorId) === v.doctorId) err(400, 'A patient cannot be referred to the same doctor', 'referrals');
    });
    let followDate = b.followUpDate || (b.followUpDays ? addDays(v.visitDate, b.followUpDays) : null);
    if (followDate && followDate <= v.visitDate) err(400, 'The follow-up date must be after the visit date', 'followUpDate');
    const followDays = b.followUpDays || (followDate ? dayDiff(v.visitDate, followDate) : null);
    const note = { complaints: clean(b.complaints, 2000), history: clean(b.history, 4000), examination: clean(b.examination, 4000), impression: clean(b.impression, 2000),
      clinicalNotes: clean(b.clinicalNotes, 4000), advice: clean(b.advice, 2000), tempF: b.tempF ?? null, pulse: b.pulse ?? null, respRate: b.respRate ?? null,
      bpSystolic: b.bpSystolic ?? null, bpDiastolic: b.bpDiastolic ?? null, spO2: b.spO2 ?? null, weightKg: b.weightKg ?? null, heightCm: b.heightCm ?? null,
      followUpDays: followDays, followUpDate: followDate, followUpNote: clean(b.followUpNote, 200) };
    if (finish && !note.complaints && !note.impression && !diags.length) err(400, 'Write the complaints, the impression or a diagnosis before finishing', 'complaints');

    // drug allergy (same rules as the server): a medicine of the patient's allergy class needs a reason
    const AL = HMIS.emr && HMIS.emr.allergy;
    const alCodes = AL && AL.isNkda(b.allergies) ? [] : (b.allergyCodes || []).filter((c) => ALLERGENS.some((a) => a.code === c));
    const alCheck = AL ? AL.classes(alCodes, b.allergies, ALLERGENS) : [];
    if (AL) meds.forEach((m) => {
      const dr = m.drugId ? db.drugs.find((x) => x.id === Number(m.drugId)) : null;
      const name = clean(m.drugName, 150) || (dr && dr.name), hit = AL.check(name, clean(m.generic, 250) || (dr && dr.generic), alCheck, ALLERGENS).find((h) => h.level === 'ALLERGY');
      if (hit && String(m.allergyOverride || '').trim().length < 3) err(400, `${name}: the patient is allergic to ${hit.name}. Remove it, or give the reason for prescribing it anyway.`, 'medicines');
    });
    const now = new Date().toISOString();
    if (!e) { e = { id: next(db, 'enc'), visitId: v.id, uhid: v.uhid, doctorId: v.doctorId, status: 'DRAFT', createdAt: now, createdBy: who, amendCount: 0 }; db.encounters.push(e); }
    else Object.assign(e, { updatedAt: now, updatedBy: who });
    Object.assign(e, note, { version: next(db, 'ver') });
    e.diagnoses = diags.map((d) => { const c = clean(d.icdCode, 10); const code = c ? c.toUpperCase() : null; return { icdCode: code, description: clean(d.description, 250) || (code ? SEED.icd.find((x) => x[0] === code)[1] : ''), kind: (d.kind || 'PROVISIONAL').toUpperCase(), remarks: clean(d.remarks, 200) }; });
    e.medicines = meds.map((m) => { const dr = m.drugId ? db.drugs.find((x) => x.id === Number(m.drugId)) : null; return { drugId: dr ? dr.id : null, drugName: clean(m.drugName, 150) || dr.name, generic: clean(m.generic, 250) || (dr ? dr.generic : null),
      dose: clean(m.dose, 40), frequency: m.frequency ? String(m.frequency).toUpperCase() : null, route: m.route || null, days: m.days || null, qty: m.qty ?? null, instruction: m.instruction || null, remarks: clean(m.remarks, 200), allergyOverride: clean(m.allergyOverride, 200) }; });

    const cur = db.orders.filter((x) => x.encounterId === e.id && x.status !== 'CANCELLED');
    const keep = new Set(orders.filter((x) => x.orderId).map((x) => Number(x.orderId)));
    cur.filter((x) => !keep.has(x.orderId)).forEach((x) => {
      if (x.status === 'BILLED') err(409, `${x.serviceName} has been billed. It cannot be taken off; ask the billing counter to cancel the bill first.`);
      Object.assign(x, { status: 'CANCELLED', cancelledAt: now, cancelledBy: who });
    });
    orders.forEach((x) => {
      const pr = String(x.priority || 'ROUTINE').toUpperCase() === 'URGENT' ? 'URGENT' : 'ROUTINE';
      if (x.orderId) {
        const c = cur.find((y) => y.orderId === Number(x.orderId)); if (!c) err(400, 'One of the orders is not on this consultation any more. Reload the note.', 'orders');
        c.priority = pr; c.remarks = clean(x.remarks, 200); if (c.status === 'ORDERED') c.qty = x.qty || 1;
      } else {
        const s = svcs.find((y) => y.id === Number(x.serviceId));
        db.orders.push({ orderId: next(db, 'order'), encounterId: e.id, visitId: v.id, visitNo: v.visitNo, uhid: v.uhid, doctorId: v.doctorId, serviceId: s.id, serviceCode: s.code, serviceName: s.name,
          groupCode: s.groupCode, qty: x.qty || 1, priority: pr, remarks: clean(x.remarks, 200), status: 'ORDERED', billId: null, billNo: null, orderedAt: now, orderedBy: who });
      }
    });
    const keepRef = new Set(refs.filter((r) => r.referralId).map((r) => Number(r.referralId)));
    db.referrals.filter((r) => r.encounterId === e.id && r.status === 'OPEN' && !keepRef.has(r.referralId)).forEach((r) => { r.status = 'CANCELLED'; });
    refs.filter((r) => !r.referralId).forEach((r) => {
      const td = r.toDoctorId ? o.doctors.find((x) => x.id === Number(r.toDoctorId)) : null;
      db.referrals.push({ referralId: next(db, 'ref'), encounterId: e.id, uhid: v.uhid, fromDoctorId: v.doctorId, toDepartmentId: Number(r.toDepartmentId) || (td ? td.departmentId : null),
        toDoctorId: td ? td.id : null, externalTo: clean(r.externalTo, 150), priority: String(r.priority).toUpperCase() === 'URGENT' ? 'URGENT' : 'ROUTINE', reason: clean(r.reason, 500),
        status: 'OPEN', seenVisitId: null, createdAt: now, createdBy: who });
    });
    db.clinical[v.uhid] = { allergies: clean(b.allergies, 500), allergyCodes: alCodes, chronicConditions: clean(b.chronicConditions, 500) };
    if (['WAITING', 'CALLED'].includes(v.status)) { v.status = 'IN_CONSULT'; v.startedAt = v.startedAt || now; }
    if (finish) {
      Object.assign(e, { status: 'FINAL', finalisedAt: now, finalisedBy: who });
      v.status = 'COMPLETED'; v.completedAt = now;
      db.referrals.filter((r) => r.uhid === v.uhid && r.status === 'OPEN' && r.encounterId !== e.id && forDoctor(r, v.doctorId, v.departmentId)).forEach((r) => { r.status = 'SEEN'; r.seenVisitId = v.id; });
    }
    saveOpd(o); save(db);
    return encDto(db, v.id);
  }

  offline.handlers.push(async ({ method, parts, q, body, who }) => {
    if (parts[1] !== 'emr') return offline.PASS;
    const db = load();
    body = body || {};
    const p2 = parts[2], p3 = parts[3];

    if (p2 === 'me') return { doctor: me(who) };
    if (p2 === 'frequencies') return SEED.freqs;
    if (p2 === 'allergens') return ALLERGENS;
    if (p2 === 'substitutes') return SUBSTITUTES;
    if (p2 === 'icd') {
      const t = (q.get('q') || '').trim().toLowerCase();
      return SEED.icd.filter(([c, d]) => !t || c.toLowerCase().startsWith(t) || d.toLowerCase().includes(t))
        .sort((a, b) => (a[0].toLowerCase().startsWith(t) ? 0 : 1) - (b[0].toLowerCase().startsWith(t) ? 0 : 1) || a[0].localeCompare(b[0]))
        .slice(0, Number(q.get('limit')) || 30).map(([code, description]) => ({ code, description }));
    }
    if (p2 === 'orderables') {
      const t = (q.get('q') || '').trim().toLowerCase(), g = q.get('group');
      return (await services()).filter((s) => s.active && !s.isSystem && !['CONSULT', 'REG'].includes(s.groupCode) && (!g || s.groupCode === g) &&
        (!t || s.name.toLowerCase().includes(t) || s.code.toLowerCase().startsWith(t) || String(s.searchWords || '').toLowerCase().includes(t)))
        .slice(0, Number(q.get('limit')) || 30).map((s) => ({ id: s.id, code: s.code, name: s.name, groupCode: s.groupCode, groupName: H.lookupName('SERVICE_GROUP', s.groupCode) }));
    }
    if (p2 === 'drugs') {
      if (method === 'GET') {
        const t = (q.get('q') || '').trim().toLowerCase(), all = q.get('all') === '1';
        return db.drugs.filter((d) => (all || d.active) && (!t || d.name.toLowerCase().includes(t) || String(d.generic || '').toLowerCase().includes(t) || d.code.toLowerCase().startsWith(t)))
          .sort((a, b) => (a.name.toLowerCase().startsWith(t) ? 0 : 1) - (b.name.toLowerCase().startsWith(t) ? 0 : 1) || a.name.localeCompare(b.name))
          .slice(0, Number(q.get('limit')) || 30);
      }
      const id = method === 'PUT' ? Number(q.get('id')) : null;
      const name = clean(body.name, 150);
      if (!name) err(400, 'Enter the medicine name as it should print', 'name');
      if (body.defaultDays != null && (body.defaultDays < 1 || body.defaultDays > 365)) err(400, 'Days must be 1 to 365', 'defaultDays');
      if (!lkOk('MED_FORM', body.form)) err(400, 'Choose the form from the list', 'form');
      if (body.defaultFrequency && !freq(body.defaultFrequency)) err(400, 'Choose how often from the list', 'defaultFrequency');
      if (db.drugs.some((d) => d.name.toLowerCase() === name.toLowerCase() && d.id !== id)) err(400, `'${name}' is already in the drug list`, 'name');
      const v = { name, generic: clean(body.generic, 250), form: body.form || null, strength: clean(body.strength, 60), defaultDose: clean(body.defaultDose, 40),
        defaultFrequency: body.defaultFrequency || null, defaultRoute: body.defaultRoute || null, defaultDays: body.defaultDays || null, defaultInstruction: body.defaultInstruction || null, active: body.active !== false };
      let d;
      if (id) { d = db.drugs.find((x) => x.id === id); if (!d) err(404, 'Medicine not found'); Object.assign(d, v); }
      else { const n = next(db, 'drug'); d = Object.assign({ id: n, code: 'DRG' + String(n).padStart(5, '0') }, v); db.drugs.push(d); }
      save(db); return d;
    }
    if (p2 === 'worklist') {
      const o = opd() || { visits: [], doctors: [] };
      const m = me(who), day = q.get('date') || today(), docId = Number(q.get('doctorId')) || (m ? m.id : null);
      const w = { date: day, me: m, doctorId: docId, visits: [], referrals: [] };
      if (!docId) return w;
      const doc = o.doctors.find((x) => x.id === docId) || {};
      w.visits = o.visits.filter((v) => v.visitDate === day && v.doctorId === docId && v.status !== 'CANCELLED').sort((a, b) => a.tokenNo - b.tokenNo).map((v) => {
        const p = patient(v.uhid), e = db.encounters.find((x) => x.visitId === v.id), a = v.appointmentId && o.appts ? o.appts.find((x) => x.id === v.appointmentId) : null;
        return { visitId: v.id, visitNo: v.visitNo, visitDate: v.visitDate, tokenNo: v.tokenNo, doctorId: v.doctorId, doctorName: doc.name, uhid: v.uhid, patientName: pname(p), gender: p.gender, dob: p.dob,
          mobile: p.mobile, isVip: !!p.isVip, visitType: v.visitType, status: v.status, billStatus: v.billStatus, appointmentTime: a ? a.startTime : null, arrivedAt: v.arrivedAt, calledAt: v.calledAt,
          startedAt: v.startedAt, completedAt: v.completedAt, noteStatus: e ? e.status : null, allergies: (db.clinical[v.uhid] || {}).allergies || null,
          diagnosis: e && e.diagnoses.length ? e.diagnoses[0].description : null, referred: db.referrals.some((r) => r.uhid === v.uhid && r.status === 'OPEN' && forDoctor(r, v.doctorId, v.departmentId)) };
      });
      w.referrals = db.referrals.filter((r) => r.status === 'OPEN' && forDoctor(r, docId, doc.departmentId)).map(refDto);
      return w;
    }
    if (p2 === 'encounter') {
      const visitId = Number(q.get('visitId'));
      if (method === 'GET') return encDto(db, visitId);
      if (method === 'PUT') return saveEncounter(db, visitId, body, false, who);
      if (method === 'POST' && p3 === 'finish') return saveEncounter(db, visitId, body, true, who);
      if (method === 'POST' && p3 === 'amend') {
        const why = clean(body.reason, 200);
        if (!why || why.length < 3) err(400, 'Give the reason for the change', 'reason');
        const e = db.encounters.find((x) => x.visitId === visitId);
        if (!e || e.status !== 'FINAL') err(409, 'This note is not finished; change it and save');
        Object.assign(e, { status: 'DRAFT', amendCount: (e.amendCount || 0) + 1, updatedAt: new Date().toISOString(), updatedBy: who, version: next(db, 'ver') });
        save(db); return encDto(db, visitId);
      }
    }
    if (p2 === 'history') {
      const u = (q.get('uhid') || '').toUpperCase(), except = Number(q.get('exceptVisitId')) || null;
      const o = opd() || { visits: [], doctors: [], departments: [] };
      return db.encounters.filter((e) => e.uhid.toUpperCase() === u && e.visitId !== except).map((e) => {
        const v = o.visits.find((x) => x.id === e.visitId) || {}, d = o.doctors.find((x) => x.id === e.doctorId) || {}, dep = o.departments.find((x) => x.id === v.departmentId) || {};
        return { visitId: e.visitId, visitDate: v.visitDate, doctorName: d.name, departmentName: dep.name, status: e.status, complaints: e.complaints, impression: e.impression, advice: e.advice,
          followUpDate: e.followUpDate, tempF: e.tempF, pulse: e.pulse, bpSystolic: e.bpSystolic, bpDiastolic: e.bpDiastolic, spO2: e.spO2, weightKg: e.weightKg,
          diagnoses: e.diagnoses, medicines: e.medicines, orders: db.orders.filter((x) => x.encounterId === e.id && x.status !== 'CANCELLED').map((x) => x.serviceName) };
      }).sort((a, b) => String(b.visitDate).localeCompare(String(a.visitDate)) || b.visitId - a.visitId).slice(0, 20);
    }
    if (p2 === 'orders') {
      const u = (q.get('uhid') || '').toUpperCase(), o = opd() || { visits: [], doctors: [] };
      return db.orders.filter((x) => x.uhid.toUpperCase() === u && x.status !== 'CANCELLED').sort((a, b) => String(b.orderedAt).localeCompare(String(a.orderedAt)) || b.orderId - a.orderId).map((x) => {
        const v = o.visits.find((y) => y.id === x.visitId) || {}, d = o.doctors.find((y) => y.id === x.doctorId) || {};
        return Object.assign({}, x, { visitDate: v.visitDate, doctorName: d.name, groupName: H.lookupName('SERVICE_GROUP', x.groupCode) });
      });
    }
    if (p2 === 'templates') {
      const m = me(who);
      if (method === 'GET') return db.templates.filter((t) => t.active && (!t.doctorId || (m && t.doctorId === m.id) || (!m && t.createdBy === who))).map((t) => Object.assign({ shared: !t.doctorId }, t));
      const mayShare = !!(H.auth.can('emr.masters'));
      if (method === 'DELETE') {
        const t = db.templates.find((x) => x.id === Number(q.get('id')) && x.active); if (!t) err(404, 'Template not found');
        if (t.doctorId ? !(m && t.doctorId === m.id) : !mayShare) err(409, 'This template belongs to another doctor');
        t.active = false; save(db); return null;
      }
      const name = clean(body.name, 80);
      if (!name) err(400, 'Give the template a name', 'name');
      if (!body.content || typeof body.content !== 'object') err(400, 'The template is empty', 'content');
      const shared = body.shared === true;
      if (shared && !mayShare) err(409, "Only a user with 'Edit the drug list and shared templates' can save a template for every doctor");
      // Offline: a login not linked to a doctor keeps personal templates under its user name.
      const doc = shared ? null : (m ? m.id : null);
      if (db.templates.some((t) => t.active && t.name.toLowerCase() === name.toLowerCase() && (t.doctorId || null) === doc && (doc || shared || t.createdBy === who))) err(400, `There is already a template called '${name}'`, 'name');
      const t = { id: next(db, 'tpl'), name, doctorId: doc, content: body.content, active: true, createdBy: who };
      db.templates.push(t); save(db); return Object.assign({ shared: !doc && shared }, t);
    }
    if (p2 === 'certificates') {
      const certDto = (c) => {
        const o = opd() || { doctors: [], departments: [], visits: [] };
        const d = o.doctors.find((x) => x.id === c.doctorId) || {}, dep = o.departments.find((x) => x.id === d.departmentId) || {}, v = o.visits.find((x) => x.id === c.visitId) || {};
        const p = patient(c.uhid);
        return Object.assign({}, c, { visitDate: v.visitDate, patientName: pname(p), gender: p.gender, dob: p.dob, doctorName: d.name, doctorQualification: d.qualification,
          doctorRegistrationNo: d.registrationNo, departmentName: dep.name });
      };
      if (method === 'GET') {
        const u = (q.get('uhid') || '').toUpperCase(), vid = Number(q.get('visitId')) || null;
        return db.certs.filter((c) => (!u || c.uhid === u) && (!vid || c.visitId === vid)).sort((a, b) => b.id - a.id).map(certDto);
      }
      if (method === 'PUT' && p3 === 'cancel') {
        const c = db.certs.find((x) => x.id === Number(q.get('id'))); if (!c) err(404, 'Certificate not found');
        const why = clean(body.reason, 200); if (!why || why.length < 3) err(400, 'Give the reason for cancelling', 'reason');
        if (c.status !== 'ISSUED') err(409, 'This certificate is already cancelled');
        Object.assign(c, { status: 'CANCELLED', cancelReason: why }); save(db); return certDto(c);
      }
      const kind = String(body.kind || '').toUpperCase();
      if (!CERT_KINDS.includes(kind)) err(400, 'Choose the kind of certificate', 'kind');
      if (!body.visitId) err(400, "Open the patient's consultation first", 'visitId');
      if (kind === 'SICK' && (!body.fromDate || !body.toDate)) err(400, 'Enter the rest period, from and to', 'fromDate');
      if (kind === 'FITNESS' && !body.fromDate) err(400, 'Enter the date from which the patient is fit', 'fromDate');
      if (body.fromDate && body.toDate && body.toDate < body.fromDate) err(400, "The 'to' date cannot be before the 'from' date", 'toDate');
      const { v } = head(body.visitId);
      const e = db.encounters.find((x) => x.visitId === v.id);
      if (!e) err(409, 'Save the consultation note first, then issue the certificate');
      db.counters.cert = (db.counters.cert || 0) + 1;
      const c = { id: next(db, 'cert'), certNo: `MC/${fy()}/${String(db.counters.cert).padStart(6, '0')}`, kind, fromDate: body.fromDate || null, toDate: body.toDate || null,
        diagnosis: clean(body.diagnosis, 300), remarks: clean(body.remarks, 1000), status: 'ISSUED', cancelReason: null, issuedAt: new Date().toISOString(), issuedBy: who,
        visitId: v.id, uhid: v.uhid, doctorId: v.doctorId };
      db.certs.push(c); save(db); return certDto(c);
    }
    err(404, 'Not found');
  });

  // For billing-offline.js
  H.emrOffline = {
    order(id) {
      const db = load(); const x = db.orders.find((o) => o.orderId === id); if (!x) return null;
      const o = opd(); const d = o && o.doctors.find((y) => y.id === x.doctorId);
      return Object.assign({}, x, { doctorName: d ? d.name : '' });
    },
    // All orders not billed yet (for the billing worklist).
    allPending() { return load().orders.filter((x) => x.status === 'ORDERED').map((x) => Object.assign({}, x)); },
    pendingOrders(uhid) {
      const db = load(), o = opd() || { doctors: [] };
      return db.orders.filter((x) => x.uhid === uhid && x.status === 'ORDERED').map((x) => {
        const d = o.doctors.find((y) => y.id === x.doctorId) || {};
        return { orderId: x.orderId, serviceId: x.serviceId, serviceCode: x.serviceCode, serviceName: x.serviceName, groupCode: x.groupCode, qty: x.qty, priority: x.priority,
          remarks: x.remarks, orderedAt: x.orderedAt, doctorId: x.doctorId, doctorName: d.name, visitNo: x.visitNo };
      });
    },
    markBilled(ids, billId, billNo) { const db = load(); db.orders.forEach((x) => { if (ids.includes(x.orderId) && x.status === 'ORDERED') Object.assign(x, { status: 'BILLED', billId, billNo }); }); save(db); },
    unbill(billId) { const db = load(); db.orders.forEach((x) => { if (x.billId === billId && x.status === 'BILLED') Object.assign(x, { status: 'ORDERED', billId: null, billNo: null }); }); save(db); }
  };
})();
