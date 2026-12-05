/*
 * Standard lookup lists. Used by the offline (no API) mode and to generate
 * database/002_seed.sql, so both start from the same codes.
 * Each list: { code, name } in display order.
 */
(function () {
  const L = (rows) => rows.map(([code, name]) => ({ code, name }));

  // [ISO code, country, nationality, dialling code]
  const COUNTRIES = [
    ['IN', 'India', 'Indian', '+91'],
    ['BD', 'Bangladesh', 'Bangladeshi', '+880'], ['NP', 'Nepal', 'Nepalese', '+977'], ['AF', 'Afghanistan', 'Afghan', '+93'],
    ['IQ', 'Iraq', 'Iraqi', '+964'], ['OM', 'Oman', 'Omani', '+968'], ['YE', 'Yemen', 'Yemeni', '+967'], ['MV', 'Maldives', 'Maldivian', '+960'],
    ['LK', 'Sri Lanka', 'Sri Lankan', '+94'], ['MM', 'Myanmar', 'Burmese', '+95'], ['BT', 'Bhutan', 'Bhutanese', '+975'],
    ['NG', 'Nigeria', 'Nigerian', '+234'], ['KE', 'Kenya', 'Kenyan', '+254'], ['TZ', 'Tanzania', 'Tanzanian', '+255'], ['ET', 'Ethiopia', 'Ethiopian', '+251'],
    ['SD', 'Sudan', 'Sudanese', '+249'], ['UZ', 'Uzbekistan', 'Uzbek', '+998'], ['TM', 'Turkmenistan', 'Turkmen', '+993'],
    ['AE', 'United Arab Emirates', 'Emirati', '+971'], ['SA', 'Saudi Arabia', 'Saudi', '+966'], ['KW', 'Kuwait', 'Kuwaiti', '+965'],
    ['BH', 'Bahrain', 'Bahraini', '+973'], ['QA', 'Qatar', 'Qatari', '+974'], ['IR', 'Iran', 'Iranian', '+98'],
    ['AU', 'Australia', 'Australian', '+61'], ['CA', 'Canada', 'Canadian', '+1'], ['CD', 'DR Congo', 'Congolese', '+243'],
    ['CM', 'Cameroon', 'Cameroonian', '+237'], ['DE', 'Germany', 'German', '+49'], ['FR', 'France', 'French', '+33'],
    ['GB', 'United Kingdom', 'British', '+44'], ['KG', 'Kyrgyzstan', 'Kyrgyz', '+996'], ['KZ', 'Kazakhstan', 'Kazakh', '+7'],
    ['MU', 'Mauritius', 'Mauritian', '+230'], ['PK', 'Pakistan', 'Pakistani', '+92'], ['RU', 'Russia', 'Russian', '+7'],
    ['SO', 'Somalia', 'Somali', '+252'], ['SS', 'South Sudan', 'South Sudanese', '+211'], ['TJ', 'Tajikistan', 'Tajik', '+992'],
    ['UG', 'Uganda', 'Ugandan', '+256'], ['US', 'United States', 'American', '+1'], ['ZM', 'Zambia', 'Zambian', '+260'],
    ['ZW', 'Zimbabwe', 'Zimbabwean', '+263'], ['OTH', 'Other', 'Other', '']
  ];
  const dialCodes = [...new Set(COUNTRIES.map((c) => c[3]).filter(Boolean))];
  // Main entry points for international patients; free text is also accepted.
  const ports = ['Delhi airport (DEL)', 'Mumbai airport (BOM)', 'Jaipur airport (JAI)', 'Chennai airport (MAA)', 'Kolkata airport (CCU)',
    'Bengaluru airport (BLR)', 'Hyderabad airport (HYD)', 'Ahmedabad airport (AMD)', 'Kochi airport (COK)', 'Lucknow airport (LKO)',
    'Attari land border', 'Petrapole land border', 'Raxaul land border', 'Sonauli land border', 'Agartala land border'];

  const lookups = {
    TITLE: L([['MR', 'Mr'], ['MRS', 'Mrs'], ['MS', 'Ms'], ['MISS', 'Miss'], ['MSTR', 'Master'], ['BABY', 'Baby'], ['BO', 'Baby of'], ['DR', 'Dr'], ['PROF', 'Prof']]),
    GENDER: L([['M', 'Male'], ['F', 'Female'], ['T', 'Transgender'], ['O', 'Other'], ['U', 'Unknown']]),
    MARITAL: L([['S', 'Single'], ['M', 'Married'], ['W', 'Widowed'], ['D', 'Divorced'], ['X', 'Separated'], ['U', 'Unknown']]),
    BLOOD: L([['AP', 'A+'], ['AN', 'A−'], ['BP', 'B+'], ['BN', 'B−'], ['ABP', 'AB+'], ['ABN', 'AB−'], ['OP', 'O+'], ['ON', 'O−'], ['UNK', 'Not known']]),
    RELIGION: L([['HIN', 'Hindu'], ['MUS', 'Muslim'], ['CHR', 'Christian'], ['SIK', 'Sikh'], ['JAI', 'Jain'], ['BUD', 'Buddhist'], ['OTH', 'Other'], ['NA', 'Prefer not to say']]),
    OCCUPATION: L([['SAL', 'Salaried'], ['SELF', 'Self-employed'], ['BUS', 'Business'], ['FARM', 'Farmer'], ['LAB', 'Labourer'], ['HOME', 'Homemaker'], ['STU', 'Student'], ['RET', 'Retired'], ['UNEMP', 'Not working'], ['OTH', 'Other']]),
    EDUCATION: L([['NONE', 'No formal education'], ['PRI', 'Primary'], ['SEC', 'Secondary'], ['HSEC', 'Higher secondary'], ['GRAD', 'Graduate'], ['PG', 'Postgraduate'], ['DOC', 'Doctorate']]),
    LANGUAGE: L([['HI', 'Hindi'], ['EN', 'English'], ['RJ', 'Rajasthani'], ['UR', 'Urdu'], ['PA', 'Punjabi'], ['GU', 'Gujarati'], ['MR', 'Marathi'], ['BN', 'Bengali'], ['TA', 'Tamil'], ['TE', 'Telugu'], ['OTH', 'Other']]),
    RELATION: L([['SPOUSE', 'Spouse'], ['FATHER', 'Father'], ['MOTHER', 'Mother'], ['SON', 'Son'], ['DAUGHTER', 'Daughter'], ['BROTHER', 'Brother'], ['SISTER', 'Sister'], ['GUARDIAN', 'Guardian'], ['FRIEND', 'Friend'], ['RELATIVE', 'Other relative'], ['OTHER', 'Other']]),
    ID_TYPE: L([['AADHAAR', 'Aadhaar'], ['PAN', 'PAN card'], ['VOTER', 'Voter ID'], ['DL', 'Driving licence'], ['PASSPORT', 'Passport'], ['RATION', 'Ration card'], ['EMP', 'Employee ID'], ['OTHER', 'Other']]),
    REF_SOURCE: L([['WALKIN', 'Walk-in'], ['DOCTOR', 'Doctor referral'], ['FAMILY', 'Family or friends'], ['ONLINE', 'Website or search'], ['SOCIAL', 'Social media'], ['NEWS', 'Newspaper or TV'], ['CAMP', 'Health camp'], ['CORP', 'Employer'], ['OTHER', 'Other']]),
    PAYER_TYPE: L([['CASH', 'Self pay'], ['CORP', 'Corporate'], ['INS', 'Insurance / TPA'], ['GOV', 'Government scheme'], ['FREE', 'Free care']]),
    // Same codes in both lists. Indian first, then the countries most patients travel from, then the rest alphabetically.
    NATIONALITY: L(COUNTRIES.map(([c, , n]) => [c, n])),
    COUNTRY: L(COUNTRIES.map(([c, n]) => [c, n])),
    VISA_TYPE: L([['MED', 'Medical visa (MED)'], ['EMED', 'e-Medical visa'], ['MEDX', 'Medical attendant visa (MED X)'], ['EMEDX', 'e-Medical attendant visa'],
      ['TOUR', 'Tourist / e-Tourist'], ['BUS', 'Business / e-Business'], ['EMP', 'Employment'], ['STU', 'Student'], ['DIP', 'Diplomatic / official'],
      ['OCI', 'OCI card holder (no visa)'], ['NEPBHU', 'Nepal / Bhutan citizen (no visa)'], ['OTH', 'Other']]),
    VISA_ENTRY: L([['S', 'Single entry'], ['D', 'Double entry'], ['T', 'Triple entry'], ['M', 'Multiple entry']]),
    DOC_TYPE: L([['IDPROOF', 'ID proof (Aadhaar, PAN, voter ID)'], ['ADDRPROOF', 'Address proof'], ['INSCARD', 'Insurance card / policy copy'],
      ['INSLETTER', 'Insurance letter / pre-authorisation'], ['CORPLETTER', 'Corporate / employer letter'], ['BPL', 'BPL card'],
      ['SCHEMECARD', 'Government scheme card (PM-JAY, CGHS, ...)'], ['REFERRAL', 'Referral letter'], ['PREVREC', 'Previous medical records'], ['LABREPORT', 'Lab report'], ['RADREPORT', 'X-ray / scan report'], ['IMAGING', 'X-ray film / scan images'],
      ['ECGREPORT', 'ECG / echo / cardiac report'], ['DISCHARGE', 'Discharge summary'], ['OLDRX', 'Old prescription'],
      ['PASSVISA', 'Passport / visa copy'], ['CONSENT', 'Signed consent'], ['OTHER', 'Other']]),
    SPONSOR: L([['SELF', 'Self'], ['EMBASSY', 'Embassy / High Commission'], ['GOVT', 'Foreign government or ministry'], ['INSURER', 'International insurer'], ['EMPLOYER', 'Employer'], ['OTHER', 'Other']]),
    STATE: L([
      ['AN', 'Andaman and Nicobar Islands'], ['AP', 'Andhra Pradesh'], ['AR', 'Arunachal Pradesh'], ['AS', 'Assam'], ['BR', 'Bihar'],
      ['CH', 'Chandigarh'], ['CG', 'Chhattisgarh'], ['DH', 'Dadra and Nagar Haveli and Daman and Diu'], ['DL', 'Delhi'], ['GA', 'Goa'],
      ['GJ', 'Gujarat'], ['HR', 'Haryana'], ['HP', 'Himachal Pradesh'], ['JK', 'Jammu and Kashmir'], ['JH', 'Jharkhand'],
      ['KA', 'Karnataka'], ['KL', 'Kerala'], ['LA', 'Ladakh'], ['LD', 'Lakshadweep'], ['MP', 'Madhya Pradesh'],
      ['MH', 'Maharashtra'], ['MN', 'Manipur'], ['ML', 'Meghalaya'], ['MZ', 'Mizoram'], ['NL', 'Nagaland'],
      ['OD', 'Odisha'], ['PY', 'Puducherry'], ['PB', 'Punjab'], ['RJ', 'Rajasthan'], ['SK', 'Sikkim'],
      ['TN', 'Tamil Nadu'], ['TS', 'Telangana'], ['TR', 'Tripura'], ['UP', 'Uttar Pradesh'], ['UK', 'Uttarakhand'], ['WB', 'West Bengal']
    ]),
    // Designations are common to all staff (doctors, nurses, technicians, office). Qualifications are for doctors (several each).
    DESIGNATION: L([['PROF_HOD', 'Professor & Head'], ['PROF', 'Professor'], ['ASSOC_PROF', 'Associate Professor'], ['ASST_PROF', 'Assistant Professor'],
      ['SR_CONSULT', 'Senior Consultant'], ['CONSULT', 'Consultant'], ['VISIT_CONSULT', 'Visiting Consultant'], ['SR_RES', 'Senior Resident'],
      ['JR_RES', 'Junior Resident'], ['MO', 'Medical Officer'], ['DIRECTOR', 'Director'], ['MED_SUPDT', 'Medical Superintendent'],
      ['NURS_SUPDT', 'Nursing Superintendent'], ['DY_NURS_SUPDT', 'Deputy Nursing Superintendent'], ['NURS_SISTER', 'Nursing Sister / Ward In-charge'],
      ['STAFF_NURSE', 'Staff Nurse'], ['ANM', 'ANM'], ['PHARMACIST', 'Pharmacist'], ['LAB_TECH', 'Laboratory Technician'], ['RAD_TECH', 'Radiographer'],
      ['OT_TECH', 'OT Technician'], ['PHYSIO', 'Physiotherapist'], ['DIETITIAN', 'Dietitian'], ['FO_EXEC', 'Front Office Executive'],
      ['BILL_EXEC', 'Billing Executive'], ['MRD_OFFICER', 'Medical Records Officer'], ['IT_EXEC', 'IT Executive'], ['HR_EXEC', 'HR Executive'],
      ['ACCOUNTANT', 'Accountant'], ['MANAGER', 'Manager'], ['ADMINISTRATOR', 'Hospital Administrator'], ['STORE_KEEPER', 'Store Keeper'],
      ['BIOMED_ENGG', 'Biomedical Engineer'], ['HK_SUPERVISOR', 'Housekeeping Supervisor'], ['WARD_ATTENDANT', 'Ward Attendant'],
      ['SECURITY', 'Security Guard'], ['DRIVER', 'Ambulance Driver']]),
    STAFF_CAT: L([['MEDICAL', 'Medical (doctors)'], ['NURSING', 'Nursing'], ['PARAMED', 'Paramedical and technical'], ['ADMIN', 'Administrative'], ['SUPPORT', 'Support services']]),
    EMP_TYPE: L([['PERM', 'Permanent'], ['PROB', 'On probation'], ['CONTRACT', 'Contract'], ['RESIDENT', 'Resident / trainee'], ['VISITING', 'Visiting / part-time'], ['OUTSRC', 'Outsourced']]),
    DOC_QUAL: L([['MBBS', 'MBBS'], ['BDS', 'BDS'], ['MDS', 'MDS'], ['BAMS', 'BAMS'], ['BHMS', 'BHMS'], ['BPT', 'BPT'], ['MPT', 'MPT'],
      ['MD_MED', 'MD (General Medicine)'], ['MD_PAED', 'MD (Paediatrics)'], ['MD_DERM', 'MD (Dermatology)'], ['MD_PSY', 'MD (Psychiatry)'],
      ['MD_PULM', 'MD (Respiratory Medicine)'], ['MD_ANAES', 'MD (Anaesthesiology)'], ['MD_RADIO', 'MD (Radiodiagnosis)'], ['MD_PATH', 'MD (Pathology)'],
      ['MD_PMR', 'MD (Physical Medicine and Rehabilitation)'], ['MD_OBG', 'MD (Obstetrics and Gynaecology)'],
      ['MS_SURG', 'MS (General Surgery)'], ['MS_ORTHO', 'MS (Orthopaedics)'], ['MS_OBG', 'MS (Obstetrics and Gynaecology)'], ['MS_ENT', 'MS (ENT)'], ['MS_OPHTH', 'MS (Ophthalmology)'],
      ['DM_CARD', 'DM (Cardiology)'], ['DM_NEURO', 'DM (Neurology)'], ['DM_NEPH', 'DM (Nephrology)'], ['DM_GASTRO', 'DM (Gastroenterology)'],
      ['DM_ENDO', 'DM (Endocrinology)'], ['DM_ONCO', 'DM (Medical Oncology)'], ['MCH_URO', 'MCh (Urology)'], ['MCH_NEURO', 'MCh (Neurosurgery)'],
      ['MCH_CTVS', 'MCh (Cardiothoracic and Vascular Surgery)'], ['MCH_SONCO', 'MCh (Surgical Oncology)'], ['MCH_PLASTIC', 'MCh (Plastic Surgery)'],
      ['DNB', 'DNB'], ['DGO', 'DGO'], ['DCH', 'DCH'], ['D_ORTHO', 'D.Ortho'], ['DLO', 'DLO'], ['DOMS', 'DOMS'], ['DPM', 'DPM'],
      ['FRCS', 'FRCS'], ['MRCP', 'MRCP'], ['FELLOW', 'Fellowship']]),
    // Billing: groups of chargeable services.
    SERVICE_GROUP: L([['CONSULT', 'Consultation'], ['REG', 'Registration'], ['LAB', 'Laboratory'], ['RAD', 'Radiology and imaging'],
      ['CARD', 'Cardiology tests (ECG, Echo, TMT)'], ['PROC', 'Procedures'], ['DRESS', 'Dressing and minor procedures'], ['PHYSIO', 'Physiotherapy'],
      ['DENTAL', 'Dental'], ['PKG', 'Health check-up packages'], ['CERT', 'Certificates and documents'], ['MISC', 'Miscellaneous'],
      ['BED', 'Bed, room and nursing charges'], ['IPPKG', 'In-patient packages']]),
    // Service master (change 010)
    WARD_CLASS: L([['GENERAL', 'General ward'], ['SEMI_PVT', 'Semi-private'], ['PRIVATE', 'Private room'], ['DELUXE', 'Deluxe room'], ['SUITE', 'Suite'],
      ['HDU', 'High dependency unit'], ['ICU', 'ICU'], ['NICU', 'NICU'], ['PICU', 'PICU'], ['DAYCARE', 'Day care'], ['ER', 'Emergency']]),
    SAMPLE_TYPE: L([['BLOOD', 'Whole blood'], ['SERUM', 'Serum'], ['PLASMA', 'Plasma'], ['URINE', 'Urine'], ['URINE24', '24-hour urine'], ['STOOL', 'Stool'],
      ['CSF', 'CSF'], ['FLUID', 'Body fluid'], ['SWAB', 'Swab'], ['SPUTUM', 'Sputum'], ['TISSUE', 'Tissue / biopsy']]),
    CONTAINER: L([['PLAIN', 'Plain (red top)'], ['SST', 'Gel / SST (yellow top)'], ['EDTA', 'EDTA (lavender top)'], ['CITRATE', 'Citrate (light blue top)'],
      ['FLUORIDE', 'Fluoride (grey top)'], ['HEPARIN', 'Heparin (green top)'], ['STERILE', 'Sterile container'], ['SLIDE', 'Slide']]),
    REPORT_FORMAT: L([['NUMERIC', 'Values with reference ranges'], ['TEXT', 'Written report (template)'], ['CULTURE', 'Culture and sensitivity'], ['IMAGING', 'Imaging report'], ['NONE', 'No report']]),
    BILL_HEAD: L([['CONSULT', 'Consultation charges'], ['INVEST', 'Investigation charges'], ['PROC', 'Procedure charges'], ['ROOM', 'Room and nursing charges'], ['OT', 'Operation theatre charges'], ['MISC', 'Other charges'],
      ['PHARM', 'Pharmacy charges'], ['CONSUM', 'Consumable charges'], ['IMPLANT', 'Implant charges']]),
    ADMISSION_TYPE: L([['PLANNED', 'Planned'], ['EMERGENCY', 'Emergency'], ['DAYCARE', 'Day care'], ['TRANSFER_IN', 'Transfer from another hospital']]),
    ADMISSION_SOURCE: L([['OPD', 'OPD'], ['EMERGENCY', 'Emergency department'], ['DIRECT', "Direct (consultant's instruction)"], ['REFERRAL', 'Referred by another hospital or doctor']]),
    GOV_SCHEME: L([['PMJAY', 'Ayushman Bharat PM-JAY'], ['MAA', 'Mukhyamantri Ayushman Arogya (Rajasthan)'], ['CGHS', 'CGHS'], ['ECHS', 'ECHS'], ['ESIC', 'ESIC'], ['RGHS', 'RGHS (Rajasthan Govt.)']]),
    ORG_CLASS: L([['CORPORATE', 'Corporate / organisation'], ['PSU', 'PSU / Government undertaking'], ['PANEL', 'Panel'], ['INSURANCE', 'Insurance company'],
      ['TPA', 'TPA'], ['PPN', 'PPN (preferred provider network)'], ['GOVT', 'Government department'], ['TRUST', 'Trust / NGO']]),
    DISC_REASON: L([['STAFF', 'Staff / staff relative'], ['SENIOR', 'Senior citizen'], ['POOR', 'Poor patient / BPL'], ['DOCTOR', "Doctor's request"],
      ['MGMT', 'Management approval'], ['COMPLAINT', 'Complaint / service recovery'], ['CAMP', 'Camp / outreach'], ['OTHER', 'Other (write in remarks)']]),
    ORG_CATEGORY: L([['NONE', 'None'], ['FREE_CARE', 'Free care'], ['STAFF', 'Staff'], ['STAFF_DEP', 'Staff dependent'], ['STUDENT', 'Students'], ['CAMP', 'Camp']]),
    MED_FORM: L([['TAB', 'Tablet'], ['CAP', 'Capsule'], ['SYP', 'Syrup'], ['SUSP', 'Suspension'], ['DROP', 'Drops'], ['INJ', 'Injection'], ['INH', 'Inhaler'],
      ['OINT', 'Ointment'], ['CREAM', 'Cream'], ['GEL', 'Gel'], ['LOTION', 'Lotion'], ['SPRAY', 'Spray'], ['SACHET', 'Sachet'], ['SOLN', 'Solution'], ['OTHER', 'Other']]),
    MED_ROUTE: L([['ORAL', 'Oral'], ['SL', 'Under the tongue'], ['IV', 'Intravenous'], ['IM', 'Intramuscular'], ['SC', 'Subcutaneous'], ['TOPICAL', 'On the skin'],
      ['INHAL', 'Inhalation'], ['NASAL', 'Nasal'], ['EYE', 'Eye'], ['EAR', 'Ear'], ['PR', 'Rectal'], ['PV', 'Vaginal']]),
    MED_INSTR: L([['AF', 'After food'], ['BF', 'Before food'], ['ES', 'Empty stomach'], ['BB', 'Before breakfast'], ['WM', 'With meals'], ['HS', 'At bedtime'],
      ['APPLY', 'Apply a thin layer'], ['GARGLE', 'Gargle and spit'], ['SHAKE', 'Shake well before use'], ['AS_DIR', 'As directed']]),
    ITEM_UOM: L([['NOS', 'Nos'], ['TAB', 'Tablet'], ['CAP', 'Capsule'], ['STRIP', 'Strip'], ['BOX', 'Box'], ['BOTTLE', 'Bottle'], ['VIAL', 'Vial'], ['AMP', 'Ampoule'],
      ['TUBE', 'Tube'], ['SACHET', 'Sachet'], ['ML', 'ml'], ['LTR', 'Litre'], ['GM', 'Gram'], ['KG', 'Kg'], ['PKT', 'Packet'], ['PAIR', 'Pair'], ['SET', 'Set'],
      ['ROLL', 'Roll'], ['MTR', 'Metre'], ['BAG', 'Bag'], ['CAN', 'Can'], ['REAM', 'Ream']]),
    DRUG_SCHEDULE: L([['OTC', 'Over the counter'], ['G', 'Schedule G'], ['H', 'Schedule H'], ['H1', 'Schedule H1'], ['X', 'Schedule X'], ['NDPS', 'Narcotic (NDPS)'],
      ['C', 'Schedule C'], ['C1', 'Schedule C1'], ['FOOD', 'Food supplement']]),
    WARD_CATEGORY: L([['GENERAL', 'General ward'], ['SEMI_PVT', 'Semi-private ward'], ['PRIVATE', 'Private rooms'], ['ICU', 'ICU'], ['HDU', 'HDU / step-down'],
      ['CCU', 'Cardiac care unit (CCU)'], ['NICU', 'NICU'], ['PICU', 'PICU'], ['LABOUR', 'Labour and delivery'], ['POSTOP', 'Post-operative / recovery'],
      ['DAYCARE', 'Day care'], ['DIALYSIS', 'Dialysis'], ['ER', 'Emergency / casualty'], ['ISOLATION', 'Isolation'], ['BURNS', 'Burns unit']]),
    ROOM_FACILITY: L([['AC', 'Air conditioning'], ['TOILET', 'Attached toilet'], ['TV', 'Television'], ['FRIDGE', 'Refrigerator'], ['ATTENDANT', 'Attendant bed / sofa'],
      ['WIFI', 'Wi-Fi'], ['PHONE', 'Telephone'], ['CALLBELL', 'Nurse call bell'], ['OXYGEN', 'Piped oxygen'], ['SUCTION', 'Piped suction'], ['NEGPRES', 'Negative pressure (isolation)']]),
    BED_EQUIPMENT: L([['OXYGEN', 'Oxygen point'], ['SUCTION', 'Suction point'], ['MONITOR', 'Multi-parameter monitor'], ['VENTILATOR', 'Ventilator'],
      ['INFUSION', 'Infusion / syringe pump'], ['MOTORISED', 'Motorised (Fowler) bed'], ['WARMER', 'Radiant warmer'], ['INCUBATOR', 'Incubator'], ['PHOTOTHERAPY', 'Phototherapy unit']]),
    ITEM_FORM: L([['TAB', 'Tablet'], ['CAP', 'Capsule'], ['SYP', 'Syrup'], ['SUSP', 'Suspension'], ['INJ', 'Injection'], ['INF', 'Infusion / IV fluid'], ['DROP', 'Drops'],
      ['OINT', 'Ointment'], ['CREAM', 'Cream'], ['GEL', 'Gel'], ['LOTION', 'Lotion'], ['INH', 'Inhaler / rotacap'], ['NEB', 'Respule / nebuliser'], ['POWDER', 'Powder'],
      ['SACHET', 'Sachet'], ['SPRAY', 'Spray'], ['SUPP', 'Suppository'], ['SOLN', 'Solution'], ['VACCINE', 'Vaccine'], ['SURGICAL', 'Surgical item'], ['SUTURE', 'Suture'],
      ['IMPLANT', 'Implant'], ['REAGENT', 'Reagent / kit'], ['GENERAL', 'General item']]),
    VENDOR_TYPE: L([['DIST', 'Distributor'], ['MFR', 'Manufacturer'], ['STOCKIST', 'Stockist'], ['LOCAL', 'Local supplier'], ['SERVICE', 'Service provider']])
  };

  // Display names for the list types, used by the "Lists and codes" screen.
  const lookupTypes = {
    TITLE: 'Titles', GENDER: 'Gender', MARITAL: 'Marital status', BLOOD: 'Blood group', RELIGION: 'Religion',
    OCCUPATION: 'Occupation', EDUCATION: 'Education', LANGUAGE: 'Preferred language', RELATION: 'Relationship',
    ID_TYPE: 'Identity documents', REF_SOURCE: 'How the patient heard of us', PAYER_TYPE: 'Payer type',
    NATIONALITY: 'Nationality', COUNTRY: 'Country', STATE: 'State / UT', GOV_SCHEME: 'Government schemes', ADMISSION_TYPE: 'Admission types', ADMISSION_SOURCE: 'Where admissions come from',
    VISA_TYPE: 'Visa type', VISA_ENTRY: 'Visa entries', SPONSOR: 'Sponsor of treatment', DOC_TYPE: 'Patient document types',
    DESIGNATION: 'Designations', DOC_QUAL: 'Doctor qualifications',
    STAFF_CAT: 'Staff category', EMP_TYPE: 'Employment type', SERVICE_GROUP: 'Service groups',
    WARD_CLASS: 'Ward classes (rate categories)', SAMPLE_TYPE: 'Sample types', CONTAINER: 'Sample containers',
    REPORT_FORMAT: 'Report formats', BILL_HEAD: 'Billing group heads',
    ORG_CLASS: 'Organisation classification', ORG_CATEGORY: 'Organisation category', DISC_REASON: 'Discount reasons',
    MED_FORM: 'Medicine forms', MED_ROUTE: 'Medicine routes', MED_INSTR: 'Medicine instructions',
    ITEM_UOM: 'Item units and packs', DRUG_SCHEDULE: 'Drug schedules', VENDOR_TYPE: 'Vendor types', ITEM_FORM: 'Item forms (dosage form or kind)',
    WARD_CATEGORY: 'Ward categories', ROOM_FACILITY: 'Room facilities', BED_EQUIPMENT: 'Bedside equipment'
  };

  // A few sample payers for offline testing only. Real payers come from the Companies master (phase 1).
  const samplePayers = [
    { id: 1, type: 'CORP', name: 'Rajasthan State Electricity Board' },
    { id: 2, type: 'CORP', name: 'Infosys Ltd' },
    { id: 3, type: 'INS', name: 'Star Health and Allied Insurance' },
    { id: 4, type: 'INS', name: 'HDFC ERGO Health' },
    { id: 5, type: 'INS', name: 'Medi Assist TPA' }
  ];

  // "Who pays" buttons for offline testing. Real ones come from Masters > Billing > Payer types (change 034).
  const samplePayerTypes = [
    { code: 'CASH', name: 'Self pay', buttonLabel: 'Self pay', kind: 'SELF', sort: 10, active: true, system: true },
    { code: 'CORP', name: 'Corporate', buttonLabel: 'Corporate', kind: 'ORG', orgLabel: 'Company', askPolicy: true, askEmployeeCode: true, sort: 20, active: true, system: true },
    { code: 'INS', name: 'Insurance / TPA', buttonLabel: 'Insurance', kind: 'ORG', orgLabel: 'Insurer or TPA', askPolicy: true, sort: 30, active: true, system: true },
    { code: 'GOV', name: 'Government scheme', buttonLabel: 'Govt scheme', kind: 'SCHEME', askMemberId: true, sort: 40, active: true, system: true },
    { code: 'FREE', name: 'Free care', buttonLabel: 'Free', kind: 'FREE', reasonRequired: true, defaultReason: 'Free OPD as per hospital policy', note: 'Free care needs the Medical Superintendent\'s approval.', sort: 50, active: true }
  ];

  window.HMIS_LOOKUPS = { lookups, lookupTypes, samplePayers, samplePayerTypes, dialCodes, ports };
})();
