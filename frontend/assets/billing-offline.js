/*
 * Offline test mode for services, companies/insurers, tariffs, OP bills and discount approval.
 * Same rules as Billing/BillingService.cs. Load after hmis.js. Does nothing when a server is configured.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  if (!H || !H.config.offline) return;
  const { store, offline } = H;
  const KEY = 'hmis.mock.billing';

  // A few services to try the screens with. They exist only in this browser.
  const SAMPLE = [
    ['REG', 'Registration fee', 100, 0], ['LAB', 'Complete blood count (CBC)', 300, 0], ['LAB', 'Blood sugar fasting', 80, 0],
    ['LAB', 'Lipid profile', 600, 0], ['LAB', 'Liver function test (LFT)', 700, 0], ['LAB', 'Kidney function test (KFT)', 650, 0],
    ['LAB', 'Thyroid profile (T3, T4, TSH)', 550, 0], ['LAB', 'HbA1c', 450, 0], ['LAB', 'Urine routine', 150, 0],
    ['RAD', 'X-ray chest PA view', 400, 0], ['RAD', 'Ultrasound whole abdomen', 1200, 0], ['RAD', 'CT scan brain (plain)', 2500, 0],
    ['RAD', 'MRI brain (plain)', 6000, 0], ['CARD', 'ECG', 250, 0], ['CARD', '2D Echo', 2000, 0], ['CARD', 'TMT', 1800, 0],
    ['DRESS', 'Dressing (small)', 150, 0], ['DRESS', 'Suture removal', 200, 0], ['PROC', 'Nebulisation', 150, 0],
    ['PROC', 'Injection charges (IM/IV)', 50, 0], ['PHYSIO', 'Physiotherapy session', 400, 0], ['CERT', 'Medical certificate', 200, 18],
    ['MISC', 'Miscellaneous charges', 0, 0, true]
  ];
  const r2 = (x) => Math.round((Number(x) + Number.EPSILON) * 100) / 100;
  const today = () => H.today();
  const fy = () => { const d = new Date(); const s = d.getMonth() >= 3 ? d.getFullYear() : d.getFullYear() - 1; return `${String(s % 100).padStart(2, '0')}-${String((s + 1) % 100).padStart(2, '0')}`; };

  function seedTypes(db) {
    const TYPES = { LAB: ['Biochemistry', 'Haematology', 'Clinical pathology', 'Microbiology', 'Serology and immunology', 'Histopathology', 'Cytology', 'Molecular diagnostics'],
      RAD: ['X-ray', 'Ultrasound', 'CT scan', 'MRI', 'Doppler', 'Mammography', 'Fluoroscopy', 'DEXA (bone density)', 'Interventional radiology'],
      CARD: ['ECG', 'Echocardiography', 'TMT (stress test)', 'Holter monitoring', 'Ambulatory BP monitoring'],
      PROC: ['Minor procedures', 'Endoscopy', 'Bronchoscopy', 'Day-care procedures'], PHYSIO: ['Electrotherapy', 'Exercise therapy'],
      DENTAL: ['Restorative', 'Endodontics', 'Prosthodontics', 'Oral surgery', 'Orthodontics'],
      PKG: ['Executive health check-up', 'Pre-employment check-up', 'Pre-operative check-up'] };
    db.types = [];
    Object.entries(TYPES).forEach(([g, names]) => names.forEach((n, i) => db.types.push({ id: db.types.length + 1, groupCode: g, code: g + String(i + 1).padStart(2, '0'), name: n, sortOrder: (i + 1) * 10, active: true })));
    // Sample services get a type by name.
    const typeOf = (g, name) => { const n = name.toLowerCase(); const t = db.types.find((x) => x.groupCode === g && (
      (g === 'LAB' && ((x.name === 'Haematology' && /cbc|blood count/.test(n)) || (x.name === 'Clinical pathology' && /urine/.test(n)) || (x.name === 'Biochemistry' && /sugar|lipid|liver|kidney|thyroid|hba1c/.test(n)))) ||
      (g === 'RAD' && ((x.name === 'X-ray' && /x-ray/.test(n)) || (x.name === 'Ultrasound' && /ultrasound/.test(n)) || (x.name === 'CT scan' && /ct /.test(n)) || (x.name === 'MRI' && /mri/.test(n)))) ||
      (g === 'CARD' && ((x.name === 'ECG' && /ecg/.test(n)) || (x.name === 'Echocardiography' && /echo/.test(n)) || (x.name === 'TMT (stress test)' && /tmt/.test(n)))))); return t ? t.id : null; };
    db.services.forEach((sv) => { sv.serviceTypeId = sv.isSystem ? null : typeOf(sv.groupCode, sv.name); });
  }

  function load() {
    let db = store.get(KEY, null);
    if (db) { if (!db.types) { seedTypes(db); store.set(KEY, db); } return db; }
    db = { services: [], payers: [], tariffs: [], items: [], bills: [], requests: [], counters: {}, seq: {} };
    db.services.push({ id: 1, code: 'CONSULT', name: 'OPD consultation', groupCode: 'CONSULT', departmentId: null, price: 0, gstPercent: 0, sacCode: '999312', allowPriceEdit: false, isSystem: true, active: true });
    const per = {};
    SAMPLE.forEach(([g, name, price, gst, open], i) => {
      per[g] = (per[g] || 0) + 1;
      db.services.push({ id: i + 2, code: g + String(per[g]).padStart(4, '0'), name, groupCode: g, departmentId: null, price, gstPercent: gst, sacCode: null, allowPriceEdit: !!open, isSystem: false, active: true });
    });
    seedTypes(db);
    db.payers = window.HMIS_LOOKUPS.samplePayers.map((p, i) => ({ id: p.id, type: p.type, code: (p.type === 'CORP' ? 'CO' : 'IN') + String(i + 1).padStart(4, '0'), name: p.name, active: true }));
    db.seq = { service: db.services.length, payer: db.payers.length, tariff: 0, bill: 0, payment: 0, request: 0 };
    store.set(KEY, db);
    return db;
  }
  const save = (db) => store.set(KEY, db);
  const next = (db, k) => (db.seq[k] = (db.seq[k] || 0) + 1);
  const counter = (db, kind) => { const k = kind + '|' + fy(); db.counters[k] = (db.counters[k] || 0) + 1; return db.counters[k]; };
  function err(status, message, field) { const e = new Error(message); e.status = status; if (field) e.errors = { [field]: [message] }; throw e; }
  const clean = (v, max) => { const t = String(v ?? '').trim(); return t ? t.slice(0, max) : null; };
  const opd = () => store.get('hmis.mock.opd', null);
  const lookups = () => offline.lookups();
  const groupName = (c) => H.lookupName('SERVICE_GROUP', c);
  const depName = (id) => { const o = opd(); const d = o && o.departments.find((x) => x.id === id); return d ? d.name : null; };
  const patient = (uhid) => {
    const u = String(uhid || '').trim().toUpperCase();
    if (!u) err(400, 'Choose the patient', 'uhid');
    const p = offline.patients().find((x) => x.uhid === u);
    if (!p) err(400, `No patient with UHID ${u}`, 'uhid');
    return p;
  };
  const pname = (p) => [p.firstName, p.middleName, p.lastName].filter(Boolean).join(' ');
  const svcDto = (s) => { const db = store.get(KEY, {}); const t = (db.types || []).find((x) => x.id === s.serviceTypeId);
    return Object.assign({}, s, { groupName: groupName(s.groupCode), departmentName: depName(s.departmentId), serviceTypeName: t ? t.name : null }); };

  /* ---------------- service master rules (mirror of Billing/ServiceMaster.cs) */
  const LISTS = { reportFormatCode: ['REPORT_FORMAT', 'report format'], sampleTypeCode: ['SAMPLE_TYPE', 'sample type'], containerCode: ['CONTAINER', 'container'], billHeadCode: ['BILL_HEAD', 'billing head'] };
  const TAT = ['tatCollectMin', 'tatReceiveMin', 'tatReportMin', 'tatApproveMin', 'statCollectMin', 'statReceiveMin', 'statReportMin', 'statApproveMin'];
  const DEFAULTS = { displayName: null, searchWords: null, serviceTypeId: null, departmentId: null, doctorRequirement: 'NONE', isPackage: false, isSurgery: false, genderApplicable: 'A',
    ageMinYears: null, ageMaxYears: null, instructions: null, active: true, reportFormatCode: null, sampleTypeCode: null, containerCode: null, sampleVolume: null,
    performedAt: 'IN', outsourceLab: null, doubleEntry: false, approvalsRequired: 1, isConfidential: false, resultValidDays: null, needsConsent: false, patientPreparation: null,
    price: 0, gstPercent: 0, sacCode: null, allowPriceEdit: false, allowZeroRate: false, isAdminCharge: false, chargeUnit: 'EACH', durationMinutes: null, autoPost: false,
    billHeadCode: null, doctorShareType: 'NONE', doctorShareValue: null, referralSharePercent: null, showOnline: true };
  TAT.forEach((k) => { DEFAULTS[k] = null; });
  const TEXT_MAX = { name: 150, displayName: 150, searchWords: 300, instructions: 1000, sampleVolume: 30, outsourceLab: 150, patientPreparation: 1000, sacCode: 10 };

  function readService(db, b, old) {
    const base = Object.assign({}, DEFAULTS, old || {});
    const v = {};
    const errs = {};
    const bad = (k, m) => { if (!errs[k]) errs[k] = [m]; };
    Object.keys(DEFAULTS).concat(['name', 'groupCode']).forEach((k) => {
      let x = b[k];
      if (x === undefined || x === null && !(k in b)) { v[k] = base[k] ?? null; return; }
      if (typeof x === 'string') { x = x.trim(); if (TEXT_MAX[k]) x = x.slice(0, TEXT_MAX[k]); if (x === '') x = null; }
      v[k] = x;
    });
    if (!v.name || v.name.length < 2) bad('name', 'Enter the service name');
    v.groupCode = v.groupCode ? String(v.groupCode).toUpperCase() : null;
    if (!v.groupCode) bad('groupCode', 'Choose the service group');
    else if (v.groupCode === 'CONSULT') bad('groupCode', 'Consultation fees come from the doctor master. Choose another group.');
    else if (!(lookups().SERVICE_GROUP || []).some((g) => g.code === v.groupCode && g.active)) bad('groupCode', 'Choose a service group from the list');
    v.price = Number(v.price ?? 0);
    if (!(v.price >= 0 && v.price <= 1000000)) bad('price', 'Price must be between 0 and 10,00,000');
    v.price = r2(v.price);
    v.gstPercent = Number(v.gstPercent ?? 0);
    if (![0, 5, 12, 18, 28].includes(v.gstPercent)) bad('gstPercent', 'GST must be 0, 5, 12, 18 or 28 %');
    if (v.sacCode && !/^\d{4,8}$/.test(v.sacCode)) bad('sacCode', 'SAC/HSN code is 4 to 8 digits');
    v.doctorRequirement = String(v.doctorRequirement || 'NONE').toUpperCase();
    if (!['NONE', 'OPTIONAL', 'REQUIRED'].includes(v.doctorRequirement)) bad('doctorRequirement', 'Choose whether a doctor is needed');
    v.genderApplicable = String(v.genderApplicable || 'A').toUpperCase();
    if (!['A', 'M', 'F'].includes(v.genderApplicable)) bad('genderApplicable', 'Choose all, male only or female only');
    ['ageMinYears', 'ageMaxYears'].forEach((k) => { if (v[k] != null) { v[k] = Number(v[k]); if (!(Number.isInteger(v[k]) && v[k] >= 0 && v[k] <= 120)) bad(k, 'Age must be 0 to 120'); } });
    if (v.ageMinYears != null && v.ageMaxYears != null && v.ageMinYears > v.ageMaxYears) bad('ageMaxYears', 'The upper age is below the lower age');
    v.performedAt = String(v.performedAt || 'IN').toUpperCase();
    if (!['IN', 'OUT'].includes(v.performedAt)) bad('performedAt', 'Choose in-house or out-sourced');
    if (v.performedAt === 'OUT' && !v.outsourceLab) bad('outsourceLab', 'Enter the lab the test is sent to');
    if (v.performedAt !== 'OUT') v.outsourceLab = null;
    v.approvalsRequired = Number(v.approvalsRequired ?? 1);
    if (!(v.approvalsRequired >= 0 && v.approvalsRequired <= 3)) bad('approvalsRequired', 'Approvals must be 0 to 3');
    if (v.resultValidDays != null) { v.resultValidDays = Number(v.resultValidDays); if (!(v.resultValidDays >= 1 && v.resultValidDays <= 36500)) bad('resultValidDays', 'Enter days between 1 and 36500, or leave empty'); }
    TAT.forEach((k) => { if (v[k] != null) { v[k] = Number(v[k]); if (!(Number.isInteger(v[k]) && v[k] >= 0 && v[k] <= 43200)) bad(k, 'Enter minutes between 0 and 43200 (30 days)'); } });
    v.chargeUnit = String(v.chargeUnit || 'EACH').toUpperCase();
    if (!['EACH', 'HOUR', 'DAY'].includes(v.chargeUnit)) bad('chargeUnit', 'Choose per service, per hour or per day');
    if (v.durationMinutes != null) { v.durationMinutes = Number(v.durationMinutes); if (!(v.durationMinutes >= 1 && v.durationMinutes <= 1440)) bad('durationMinutes', 'Enter minutes between 1 and 1440, or leave empty'); }
    v.doctorShareType = String(v.doctorShareType || 'NONE').toUpperCase();
    if (!['NONE', 'PERCENT', 'AMOUNT'].includes(v.doctorShareType)) bad('doctorShareType', 'Choose none, a percentage or a fixed amount');
    if (v.doctorShareType === 'NONE') v.doctorShareValue = null;
    else if (v.doctorShareValue == null) bad('doctorShareValue', "Enter the doctor's share");
    else {
      v.doctorShareValue = r2(Number(v.doctorShareValue));
      if (v.doctorShareType === 'PERCENT' && !(v.doctorShareValue >= 0 && v.doctorShareValue <= 100)) bad('doctorShareValue', 'Share must be 0 to 100 %');
      if (v.doctorShareType === 'AMOUNT' && !(v.doctorShareValue >= 0 && v.doctorShareValue <= 1000000)) bad('doctorShareValue', 'Share must be 0 to 10,00,000');
    }
    if (v.referralSharePercent != null) { v.referralSharePercent = Number(v.referralSharePercent); if (!(v.referralSharePercent >= 0 && v.referralSharePercent <= 100)) bad('referralSharePercent', 'Referral share must be 0 to 100 %'); }
    Object.entries(LISTS).forEach(([k, [type, label]]) => {
      if (v[k] == null) return;
      v[k] = String(v[k]).toUpperCase();
      if (!(lookups()[type] || []).some((x) => x.code === v[k] && x.active)) bad(k, `Choose the ${label} from the list`);
    });
    v.departmentId = Number(v.departmentId) || null;
    if (v.departmentId) { const o = opd(); if (!o || !o.departments.some((d) => d.id === v.departmentId)) bad('departmentId', 'Choose the department from the list'); }
    v.serviceTypeId = Number(v.serviceTypeId) || null;
    if (v.serviceTypeId) {
      const t = (db.types || []).find((x) => x.id === v.serviceTypeId && x.active);
      if (!t) bad('serviceTypeId', 'Choose an active service type');
      else if (t.groupCode !== v.groupCode) bad('serviceTypeId', 'That type belongs to another group');
    }
    ['isPackage', 'isSurgery', 'doubleEntry', 'isConfidential', 'needsConsent', 'allowPriceEdit', 'allowZeroRate', 'isAdminCharge', 'autoPost', 'showOnline', 'active'].forEach((k) => { v[k] = !!v[k]; });
    if (v.name && db.services.some((s) => s.name.toLowerCase() === v.name.toLowerCase() && (!old || s.id !== old.id))) bad('name', `A service named ${v.name} already exists`);

    let rates = null;
    if (Array.isArray(b.rates)) {
      const known = (lookups().WARD_CLASS || []).map((x) => x.code);
      rates = [];
      b.rates.forEach((r) => {
        const code = String(r.wardClassCode || '').toUpperCase();
        const price = r.price === '' || r.price == null ? null : Number(r.price);
        const share = r.doctorShareValue === '' || r.doctorShareValue == null ? null : Number(r.doctorShareValue);
        if (!known.includes(code)) { bad('rates', `Ward class ${code} is not in the list`); return; }
        if (price != null && !(price >= 0 && price <= 1000000)) { bad('rates', 'Ward-class prices must be between 0 and 10,00,000'); return; }
        if (share != null && (share < 0 || (v.doctorShareType === 'PERCENT' && share > 100))) { bad('rates', 'Check the doctor share in the ward-class rates'); return; }
        if (price == null && share == null) return;
        if (rates.some((x) => x.wardClassCode === code)) { bad('rates', `Ward class ${code} is listed twice`); return; }
        rates.push({ wardClassCode: code, price: price == null ? null : r2(price), doctorShareValue: v.doctorShareType === 'NONE' ? null : share });
      });
    }
    let consumables = null;
    if (Array.isArray(b.consumables)) {
      consumables = b.consumables.filter((x) => clean(x.itemName, 150)).map((x) => ({ itemName: clean(x.itemName, 150), qty: Number(x.qty), isBillable: !!x.isBillable }));
      if (consumables.length > 100) bad('consumables', 'At most 100 consumable items');
      if (consumables.some((x) => !(x.qty > 0 && x.qty <= 9999))) bad('consumables', 'Each consumable needs a quantity above 0');
    }
    const k = Object.keys(errs);
    if (k.length) { const e = new Error(k.length === 1 ? errs[k[0]][0] : 'Some fields need attention'); e.status = 400; e.errors = errs; throw e; }
    return { values: v, rates, consumables };
  }

  /** Excel (CSV) import, same rules as ImportServicesAsync. */
  function importServices(db, body) {
    const rows = Array.isArray(body.rows) ? body.rows : [];
    if (!rows.length) err(400, 'The sheet has no rows', 'rows');
    if (rows.length > 2000) err(400, 'Import at most 2,000 rows at a time', 'rows');
    const dry = body.dryRun !== false;
    const work = dry ? JSON.parse(JSON.stringify(db)) : db;
    const o = opd() || { departments: [] };
    const wards = (lookups().WARD_CLASS || []).map((x) => x.code);
    const out = { added: 0, updated: 0, failed: 0, rows: [] };
    rows.forEach((raw, i) => {
      const r = {}; Object.keys(raw || {}).forEach((k) => { r[k.toLowerCase()] = raw[k]; });
      const S = (k) => { const x = r[k.toLowerCase()]; return x == null || String(x).trim() === '' ? undefined : String(x).trim(); };
      let code = S('code') ? S('code').toUpperCase() : null;
      try {
        const num = (k) => { const x = S(k); if (x === undefined) return undefined; const n = Number(x.replace(/,/g, '')); if (!Number.isFinite(n)) err(400, `${k} is not a number`, k); return n; };
        const yes = (k) => { const x = S(k); if (x === undefined) return undefined; const u = x.toUpperCase(); if (['Y', 'YES', 'TRUE', '1'].includes(u)) return true; if (['N', 'NO', 'FALSE', '0'].includes(u)) return false; err(400, `${k} must be Y or N`, k); return undefined; };
        const old = code ? work.services.find((x) => x.code === code) : null;
        if (code && !old) err(400, `No service with code ${code}. Leave the code empty to add a new service.`, 'code');
        if (old && old.isSystem) err(400, 'The consultation service cannot be changed by import', 'code');
        const group = S('groupCode') ? S('groupCode').toUpperCase() : old && old.groupCode;
        const b = { name: S('name'), displayName: S('displayName'), searchWords: S('searchWords'), groupCode: group, doctorRequirement: S('doctorRequirement'),
          genderApplicable: S('genderApplicable'), isPackage: yes('isPackage'), isSurgery: yes('isSurgery'), ageMinYears: num('ageMinYears'), ageMaxYears: num('ageMaxYears'), active: yes('active'),
          reportFormatCode: S('reportFormatCode'), sampleTypeCode: S('sampleTypeCode'), containerCode: S('containerCode'), sampleVolume: S('sampleVolume'),
          performedAt: S('performedAt'), outsourceLab: S('outsourceLab'), approvalsRequired: num('approvalsRequired'),
          tatCollectMin: num('tatCollectMin'), tatReceiveMin: num('tatReceiveMin'), tatReportMin: num('tatReportMin'), tatApproveMin: num('tatApproveMin'),
          price: num('price'), gstPercent: num('gstPercent'), sacCode: S('sacCode'), allowPriceEdit: yes('allowPriceEdit'), chargeUnit: S('chargeUnit'),
          billHeadCode: S('billHeadCode'), doctorShareType: S('doctorShareType'), doctorShareValue: num('doctorShareValue') };
        if (S('serviceType')) { const t = (work.types || []).find((x) => x.groupCode === group && x.name.toLowerCase() === S('serviceType').toLowerCase()); if (!t) err(400, `Type '${S('serviceType')}' is not in group ${group}`, 'serviceType'); b.serviceTypeId = t.id; }
        if (S('department')) { const d = o.departments.find((x) => x.name.toLowerCase() === S('department').toLowerCase()); if (!d) err(400, `Department '${S('department')}' is not in the master`, 'department'); b.departmentId = d.id; }
        const rateCols = wards.filter((w) => ('rate_' + w).toLowerCase() in r);
        if (rateCols.length) {
          const merged = {}; ((old && old.rates) || []).forEach((x) => { merged[x.wardClassCode] = Object.assign({}, x); });
          rateCols.forEach((w) => { const p = num('rate_' + w); if (p !== undefined) merged[w] = { wardClassCode: w, price: p, doctorShareValue: merged[w] ? merged[w].doctorShareValue : null }; });
          b.rates = Object.values(merged);
        }
        Object.keys(b).forEach((k) => { if (b[k] === undefined) delete b[k]; });
        if (!old && b.price === undefined) err(400, 'Enter the price for a new service', 'price');
        const { values, rates } = readService(work, b, old);
        let s;
        if (old) s = Object.assign(old, values);
        else {
          const prefix = values.groupCode.slice(0, 8);
          const last = Math.max(0, ...work.services.filter((x) => x.code.startsWith(prefix)).map((x) => Number(x.code.slice(prefix.length)) || 0));
          s = Object.assign({ id: next(work, 'service'), code: prefix + String(last + 1).padStart(4, '0'), isSystem: false }, values);
          work.services.push(s);
        }
        if (rates) s.rates = rates;
        if (!dry) { code = s.code; offline.audit('Service', s.code, old ? 'U' : 'C', null, svcDto(s), 'import'); }
        old ? out.updated++ : out.added++;
        out.rows.push({ row: i + 2, code, name: s.name, result: old ? (dry ? 'will update' : 'updated') : (dry ? 'will add' : 'added'), message: null });
      } catch (e) {
        out.failed++;
        out.rows.push({ row: i + 2, code, name: S('name') || null, result: 'refused', message: e.errors ? Object.values(e.errors).flat().join('; ') : e.message });
      }
    });
    return out;
  }

  const tariffDto = (db, t, withItems) => {
    const p = db.payers.find((x) => x.id === t.payerId);
    const items = db.items.filter((i) => i.tariffId === t.id);
    const out = Object.assign({}, t, { payerName: p ? p.name : null, itemCount: items.length });
    if (withItems) out.items = items.map((i) => { const s = db.services.find((x) => x.id === i.serviceId); return { serviceId: i.serviceId, serviceCode: s.code, serviceName: s.name, groupCode: s.groupCode, basePrice: s.price, price: i.price, rates: Object.assign({}, i.rates || {}) }; })
      .sort((a, b) => a.serviceName.localeCompare(b.serviceName));
    return out;
  };
  function billDto(db, b, full) {
    const p = offline.patients().find((x) => x.uhid === b.uhid) || {};
    const t = db.tariffs.find((x) => x.id === b.tariffId);
    const py = db.payers.find((x) => x.id === b.payerId);
    const o = opd();
    const docs = [...new Set(b.lines.filter((l) => l.doctorId).map((l) => { const d = o && o.doctors.find((x) => x.id === l.doctorId); return d ? d.name : ''; }))].filter(Boolean);
    const out = Object.assign({}, b, {
      patientName: pname(p), gender: p.gender, dob: p.dob, mobile: p.mobile, tariffName: t ? t.name : null, payerName: py ? py.name : null,
      doctorNames: docs.join(', ') || null,
      referringDoctorName: b.referringDoctorId && o ? ((o.doctors.find((x) => x.id === b.referringDoctorId) || {}).name || null) : null
    });
    if (!full) { delete out.lines; delete out.payments; }
    return out;
  }

  // ------------------------------------------------------------ organisations (mirror of Billing/Organisations.cs)
  const ORG_DEFAULTS = {
    classification: null, category: 'NONE', shortName: null, isInternational: false,
    billingType: 'CREDIT', creditScope: 'BOTH', cashBillOpd: false, cashBillIpd: false, cashBillPharmacy: false, copayPercent: 0,
    creditDays: null, creditLimit: null, dispatchBillDays: null, securityDepositPercent: null, mouNumber: null, mouStart: null, mouEnd: null,
    contactPerson: null, designation: null, phone1: null, phone2: null, mobileCode: '+91', mobile: null, email: null, fax: null, website: null, gstNo: null, panNo: null,
    addressLine: null, city: null, district: null, stateCode: null, countryCode: 'IN', pinCode: null,
    consultFeeFromOrg: false, registrationFeeWaived: false, approvalRequired: false, employeeDetailsOptional: false, depositNotRequired: false,
    estimateNotRequired: false, kycRequired: false, kycLimit: null, ccnRequired: false, caseNoRequired: false, sendLabReports: false,
    hideBillsFromPatient: false, noDischargeIndent: false, lowCostBrand: false, validityApplies: false, freeFollowUpDays: null, freeFollowUpVisits: null,
    pharmacySaleBasis: 'MRP', purchaseAddOnPercent: null, claimSubmission: null, coverLetterHeader: null, remarks: null,
    glOpd: null, glIpd: null, glPharmacy: null, glTdsReceivable: null, glDisallowed: null, glMou: null, glMouDiscount: null, glCashDiscount: null,
    glPortalFees: null, tallyLedger: null, costCenter: null, contacts: [], documents: [], doctorFees: []
  };
  const orgOf = (p) => Object.assign({}, ORG_DEFAULTS, p);
  const orgDto = (db, p, full) => {
    const o = orgOf(p);
    o.tariffCount = db.tariffs.filter((t) => t.payerId === p.id).length;
    if (full) {
      const od = opd();
      o.doctorFees = (o.doctorFees || []).map((f) => Object.assign({}, f, { doctorName: f.doctorId ? ((od && od.doctors.find((d) => d.id === f.doctorId)) || {}).name || null : null }));
    } else { delete o.contacts; delete o.documents; delete o.doctorFees; }
    return o;
  };
  function readOrg(db, b, id) {
    const e = {};
    const bad = (f, m) => { if (!e[f]) e[f] = [m]; };
    const up = (v, n) => { const t = clean(v, n); return t ? t.toUpperCase() : null; };
    const num = (v) => (v === '' || v == null ? null : Number(v));
    const pct = (v) => v == null || (v >= 0 && v <= 100);
    const o = {
      name: clean(b.name, 200) || '', type: String(b.type || '').toUpperCase(), active: b.active !== false,
      classification: up(b.classification, 20), category: up(b.category, 20) || 'NONE', shortName: clean(b.shortName, 40), isInternational: !!b.isInternational,
      billingType: up(b.billingType, 10) || 'CREDIT', creditScope: up(b.creditScope, 10) || 'BOTH', cashBillOpd: !!b.cashBillOpd, cashBillIpd: !!b.cashBillIpd, cashBillPharmacy: !!b.cashBillPharmacy,
      copayPercent: r2(num(b.copayPercent) || 0), creditDays: num(b.creditDays), creditLimit: num(b.creditLimit), dispatchBillDays: num(b.dispatchBillDays),
      securityDepositPercent: num(b.securityDepositPercent), mouNumber: clean(b.mouNumber, 50), mouStart: b.mouStart || null, mouEnd: b.mouEnd || null,
      contactPerson: clean(b.contactPerson, 100), designation: clean(b.designation, 80), phone1: clean(b.phone1, 20), phone2: clean(b.phone2, 20),
      mobileCode: clean(b.mobileCode, 6), mobile: clean(b.mobile, 15), email: (clean(b.email, 120) || '').toLowerCase() || null, fax: clean(b.fax, 20), website: clean(b.website, 150),
      gstNo: up(b.gstNo, 15), panNo: up(b.panNo, 10), addressLine: clean(b.addressLine, 300), city: clean(b.city, 60), district: clean(b.district, 60),
      stateCode: up(b.stateCode, 20), countryCode: up(b.countryCode, 20), pinCode: clean(b.pinCode, 10),
      consultFeeFromOrg: !!b.consultFeeFromOrg, registrationFeeWaived: !!b.registrationFeeWaived, approvalRequired: !!b.approvalRequired,
      employeeDetailsOptional: !!b.employeeDetailsOptional, depositNotRequired: !!b.depositNotRequired, estimateNotRequired: !!b.estimateNotRequired,
      kycRequired: !!b.kycRequired, kycLimit: b.kycRequired ? num(b.kycLimit) : null, ccnRequired: !!b.ccnRequired, caseNoRequired: !!b.caseNoRequired,
      sendLabReports: !!b.sendLabReports, hideBillsFromPatient: !!b.hideBillsFromPatient, noDischargeIndent: !!b.noDischargeIndent, lowCostBrand: !!b.lowCostBrand,
      validityApplies: !!b.validityApplies, freeFollowUpDays: b.validityApplies ? num(b.freeFollowUpDays) : null, freeFollowUpVisits: b.validityApplies ? num(b.freeFollowUpVisits) : null,
      pharmacySaleBasis: up(b.pharmacySaleBasis, 10) || 'MRP', purchaseAddOnPercent: num(b.purchaseAddOnPercent), claimSubmission: up(b.claimSubmission, 10),
      coverLetterHeader: clean(b.coverLetterHeader, 2000), remarks: clean(b.remarks, 500),
      glOpd: up(b.glOpd, 50), glIpd: up(b.glIpd, 50), glPharmacy: up(b.glPharmacy, 50), glTdsReceivable: up(b.glTdsReceivable, 50), glDisallowed: up(b.glDisallowed, 50),
      glMou: up(b.glMou, 50), glMouDiscount: up(b.glMouDiscount, 50), glCashDiscount: up(b.glCashDiscount, 50), glPortalFees: up(b.glPortalFees, 50),
      tallyLedger: clean(b.tallyLedger, 100), costCenter: clean(b.costCenter, 100)
    };
    if (o.name.length < 2) bad('name', 'Enter the organisation name');
    if (!['CORP', 'INS'].includes(o.type)) bad('type', 'Choose company or insurer / TPA');
    if (db.payers.some((x) => x.name.toLowerCase() === o.name.toLowerCase() && x.id !== id)) bad('name', `${o.name} is already in the list`);
    if (!['CREDIT', 'FREE'].includes(o.billingType)) bad('billingType', 'Choose Credit or Free');
    if (!['BOTH', 'OPD', 'IPD'].includes(o.creditScope)) bad('creditScope', 'Choose where credit applies');
    if (!pct(o.copayPercent)) bad('copayPercent', 'Co-payment must be 0 to 100 %');
    if (o.billingType === 'FREE' && o.copayPercent > 0) bad('copayPercent', 'A free organisation has no co-payment');
    if (!pct(o.securityDepositPercent)) bad('securityDepositPercent', 'Must be 0 to 100 %');
    if (!pct(o.purchaseAddOnPercent)) bad('purchaseAddOnPercent', 'Must be 0 to 100 %');
    if (o.creditDays != null && !(o.creditDays >= 0 && o.creditDays <= 365)) bad('creditDays', 'Credit days must be 0 to 365');
    if (o.dispatchBillDays != null && !(o.dispatchBillDays >= 0 && o.dispatchBillDays <= 365)) bad('dispatchBillDays', 'Must be 0 to 365 days');
    if (o.creditLimit != null && !(o.creditLimit >= 0)) bad('creditLimit', 'The credit limit cannot be negative');
    if (o.freeFollowUpDays != null && !(o.freeFollowUpDays >= 0 && o.freeFollowUpDays <= 365)) bad('freeFollowUpDays', 'Must be 0 to 365 days');
    if (o.freeFollowUpVisits != null && !(o.freeFollowUpVisits >= 0 && o.freeFollowUpVisits <= 50)) bad('freeFollowUpVisits', 'Must be 0 to 50 visits');
    if (o.mouStart && o.mouEnd && o.mouEnd < o.mouStart) bad('mouEnd', 'The MOU ends before it starts');
    if (o.email && !/^[^@\s]+@[^@\s]+\.[^@\s]+$/.test(o.email)) bad('email', 'Enter a valid e-mail address');
    ['phone1', 'phone2', 'fax'].forEach((k) => { if (o[k] && !/^[0-9+\-() ]{5,20}$/.test(o[k])) bad(k, k === 'fax' ? 'Enter a valid fax number' : 'Enter a valid phone number'); });
    if (o.mobile) {
      const dg = o.mobile.replace(/\D/g, '');
      if ((o.mobileCode || '+91') === '+91' ? !/^[6-9]\d{9}$/.test(dg) : !(dg.length >= 6 && dg.length <= 15)) bad('mobile', 'Enter a valid mobile number');
      o.mobile = dg;
    }
    if (o.gstNo && !/^[0-9]{2}[A-Z]{5}[0-9]{4}[A-Z][1-9A-Z]Z[0-9A-Z]$/.test(o.gstNo)) bad('gstNo', 'Enter the 15-character GSTIN, e.g. 08AABCU9603R1ZM');
    if (o.panNo && !/^[A-Z]{5}[0-9]{4}[A-Z]$/.test(o.panNo)) bad('panNo', 'Enter the 10-character PAN, e.g. AABCU9603R');
    if (o.gstNo && o.panNo && o.gstNo.slice(2, 12) !== o.panNo) bad('panNo', 'The PAN does not match the GSTIN');
    if (o.pinCode && (!o.countryCode || o.countryCode === 'IN') && !/^[1-9]\d{5}$/.test(o.pinCode)) bad('pinCode', 'Enter the 6-digit PIN code');
    const lk = offline.lookups();
    const inList = (t, c) => !c || (lk[t] || []).some((x) => x.code === c);
    if (!inList('ORG_CLASS', o.classification)) bad('classification', 'Choose the classification from the list');
    if (!inList('ORG_CATEGORY', o.category)) bad('category', 'Choose the category from the list');
    if (!inList('STATE', o.stateCode)) bad('stateCode', 'Choose the state from the list');
    if (!inList('COUNTRY', o.countryCode)) bad('countryCode', 'Choose the country from the list');
    o.contacts = (b.contacts || []).map((x) => ({ name: clean(x.name, 100), role: clean(x.role, 80), mobile: clean(x.mobile, 15), phone: clean(x.phone, 20), email: (clean(x.email, 120) || '').toLowerCase() || null }))
      .filter((x) => x.name || x.role || x.mobile || x.phone || x.email);
    o.contacts.forEach((x) => { if (!x.name) bad('contacts', 'Each contact needs a name'); if (x.email && !/^[^@\s]+@[^@\s]+\.[^@\s]+$/.test(x.email)) bad('contacts', `Check the e-mail of ${x.name || 'a contact'}`); });
    if (o.contacts.length > 20) bad('contacts', 'Up to 20 contacts');
    o.documents = [];
    (b.documents || []).forEach((x) => {
      const c = up(x.docTypeCode, 20); if (!c) return;
      if (!inList('ID_TYPE', c)) bad('documents', 'Choose the document from the list');
      else if (o.documents.some((d) => d.docTypeCode === c)) bad('documents', 'A document is listed twice');
      else o.documents.push({ docTypeCode: c, mandatory: x.mandatory !== false });
    });
    o.doctorFees = [];
    (b.doctorFees || []).forEach((x) => {
      const f = { doctorId: Number(x.doctorId) || null, newVisitFee: r2(Number(x.newVisitFee) || 0), followUpFee: r2(Number(x.followUpFee) || 0) };
      if (!(f.newVisitFee >= 0 && f.newVisitFee <= 1000000 && f.followUpFee >= 0 && f.followUpFee <= 1000000)) bad('doctorFees', 'Check the consultation fees');
      else if (o.doctorFees.some((d) => d.doctorId === f.doctorId)) bad('doctorFees', f.doctorId ? 'A doctor is listed twice' : '"All doctors" is listed twice');
      else o.doctorFees.push(f);
    });
    if (o.consultFeeFromOrg && !o.doctorFees.length) bad('doctorFees', 'Add the consultation fees, or untick "OPD consultation fee from organisation"');
    const k = Object.keys(e);
    if (k.length) { const x = new Error(k.length === 1 ? e[k[0]][0] : 'Some fields need attention'); x.status = 400; x.errors = e; throw x; }
    return o;
  }
  /** Cash, Credit or Free for an OPD bill, from the patient's payer (same rules as OpdTermsAsync). */
  function opdTerms(db, p) {
    const pay = p.payer || {};
    const t = { billType: 'CASH', payerType: pay.type || 'CASH', payerId: null, schemeCode: null, payerName: null, copayPercent: 0, note: null, org: null };
    if (pay.type === 'GOV' && pay.schemeCode) return Object.assign(t, { billType: 'CREDIT', schemeCode: pay.schemeCode, payerName: H.lookupName('GOV_SCHEME', pay.schemeCode) });
    if (['CORP', 'INS'].includes(pay.type) && pay.payerId) {
      const r = db.payers.find((x) => x.id === Number(pay.payerId));
      if (!r) return Object.assign(t, { note: "The patient's company or insurer no longer exists, so this is a cash bill." });
      const o = orgOf(r);
      Object.assign(t, { payerId: o.id, payerName: o.name, org: o });
      if (!o.active) t.note = `${o.name} is inactive, so this is a cash bill.`;
      else if (o.mouEnd && o.mouEnd < today()) t.note = `The MOU with ${o.name} ended on ${o.mouEnd.split('-').reverse().join('-')}, so this is a cash bill.`;
      else if (o.cashBillOpd) t.note = `${o.name} patients pay for OPD themselves (cash bill for OPD).`;
      else if (o.creditScope === 'IPD') t.note = `${o.name} gives credit for IPD only, so OPD is a cash bill.`;
      else Object.assign(t, { billType: o.billingType === 'FREE' ? 'FREE' : 'CREDIT', copayPercent: o.billingType === 'FREE' ? 0 : o.copayPercent });
    }
    return t;
  }
  function applyTerms(q, t) {
    if ((q.payerId && q.payerId !== t.payerId) || (q.schemeCode && q.schemeCode !== t.schemeCode))
      err(400, t.payerName ? `'${q.tariffName}' belongs to another payer. Choose ${t.payerName}'s tariff or the hospital price.`
        : `'${q.tariffName}' is a company / insurer / scheme tariff. A self-pay patient is billed at the hospital price or a general tariff.`, 'tariffId');
    Object.assign(q, { payerId: t.payerId, schemeCode: t.schemeCode, payerName: t.payerName, billType: t.billType, billTypeNote: t.note, copayPercent: t.copayPercent });
    if (t.billType === 'FREE') Object.assign(q, { freeAmount: q.netAmount, creditAmount: 0, patientAmount: 0 });
    else if (t.billType === 'CREDIT') { q.patientAmount = Math.round(q.netAmount * t.copayPercent / 100); q.creditAmount = r2(q.netAmount - q.patientAmount); q.freeAmount = 0; }
    else Object.assign(q, { patientAmount: q.netAmount, creditAmount: 0, freeAmount: 0 });
    return q;
  }

  function price(db, uhid, tariffId, lines, discountAmount) {
    const p = patient(uhid);
    const terms = opdTerms(db, p);
    const orgFees = terms.org && terms.org.active && terms.org.consultFeeFromOrg ? terms.org.doctorFees || [] : null;
    lines = lines || [];
    if (!lines.length) err(400, 'Add at least one service', 'lines');
    const q = { tariffId: null, tariffName: 'Hospital price', payerId: null, schemeCode: null, lines: [] };
    let t = null;
    if (tariffId) {
      t = db.tariffs.find((x) => x.id === Number(tariffId));
      if (!t) err(400, 'Choose the tariff from the list', 'tariffId');
      if (!t.active || (t.validFrom && t.validFrom > today()) || (t.validTo && t.validTo < today())) err(400, `The tariff '${t.name}' is not in force today`, 'tariffId');
      Object.assign(q, { tariffId: t.id, tariffName: t.name, payerId: t.payerId, schemeCode: t.schemeCode });
    }
    const disc = t ? t.defaultDiscountPercent : 0;
    const consult = db.services.find((s) => s.isSystem);
    const o = opd();
    const seen = new Set();
    lines.forEach((l) => {
      const qty = Number(l.qty ?? 1);
      if (!(qty >= 1 && qty <= 999)) err(400, 'Quantity must be between 1 and 999', 'lines');
      const line = { qty, doctorId: null, visitId: null, priceEditable: false };
      if (l.visitId) {
        if (seen.has(l.visitId)) err(400, 'A consultation is listed twice', 'lines');
        seen.add(l.visitId);
        const v = o && o.visits.find((x) => x.id === Number(l.visitId));
        if (!v || v.uhid !== p.uhid) err(400, 'The consultation does not belong to this patient', 'lines');
        if (v.status === 'CANCELLED') err(400, 'That visit was cancelled', 'lines');
        const d = o.doctors.find((x) => x.id === v.doctorId) || {};
        if (v.billStatus !== 'UNBILLED') err(409, `The consultation with Dr ${d.name} is already ${v.billStatus === 'FREE' ? 'free' : 'billed'}`);
        Object.assign(line, { serviceId: consult.id, serviceCode: consult.code, groupCode: consult.groupCode, qty: 1,
          serviceName: `Consultation, Dr ${d.name} (${v.visitType === 'NEW' ? 'new visit' : 'follow-up'})`, doctorId: v.doctorId, doctorName: d.name, doctorRequirement: 'REQUIRED', visitId: v.id,
          basePrice: v.fee, unitPrice: r2(v.fee * (100 - disc) / 100), taxPercent: consult.gstPercent });
        const of = orgFees && ['NEW', 'FOLLOWUP'].includes(v.visitType) && (orgFees.find((f) => f.doctorId === v.doctorId) || orgFees.find((f) => !f.doctorId));
        if (of) line.unitPrice = line.basePrice = v.visitType === 'NEW' ? of.newVisitFee : of.followUpFee;
      } else if (l.consultDoctorId) {
        // A consultation without a token: priced now, the visit and token are made when the bill is saved.
        const { doctor: d, type: vt } = H.opdOffline.walkInQuote(p.uhid, Number(l.consultDoctorId));
        if (seen.has('d' + d.id) || lines.some((x) => x.visitId && (o.visits.find((v) => v.id === Number(x.visitId)) || {}).doctorId === d.id))
          err(400, `The consultation with Dr ${d.name} is listed twice`, 'lines');
        seen.add('d' + d.id);
        Object.assign(line, { serviceId: consult.id, serviceCode: consult.code, groupCode: consult.groupCode, qty: 1,
          serviceName: `Consultation, Dr ${d.name} (${vt.visitType === 'NEW' ? 'new visit' : vt.visitType === 'FREE_FOLLOWUP' ? 'free follow-up' : 'follow-up'})`,
          doctorId: d.id, doctorName: d.name, doctorRequirement: 'REQUIRED', consultDoctorId: d.id, visitType: vt.visitType,
          basePrice: vt.fee, unitPrice: r2(vt.fee * (100 - disc) / 100), taxPercent: consult.gstPercent });
        const of = orgFees && ['NEW', 'FOLLOWUP'].includes(vt.visitType) && (orgFees.find((f) => f.doctorId === d.id) || orgFees.find((f) => !f.doctorId));
        if (of) line.unitPrice = line.basePrice = vt.visitType === 'NEW' ? of.newVisitFee : of.followUpFee;
      } else {
        if (l.orderId) {
          // A doctor's order (Doctor workbench, emr-offline.js)
          const od = H.emrOffline && H.emrOffline.order(Number(l.orderId));
          if (!od || od.uhid !== p.uhid) err(400, 'The order does not belong to this patient', 'lines');
          if (od.status !== 'ORDERED') err(409, `${od.serviceName} ordered by Dr ${od.doctorName} is already ${od.status === 'BILLED' ? 'billed' : 'withdrawn'}`);
          if (Number(l.serviceId) !== od.serviceId) err(400, `${od.serviceName}: the service does not match the doctor's order`, 'lines');
          if (seen.has('o' + l.orderId)) err(400, 'An order is listed twice', 'lines');
          seen.add('o' + l.orderId);
          line.orderId = od.orderId;
        }
        const s = db.services.find((x) => x.id === Number(l.serviceId));
        if (!s) err(400, 'One of the services is not in the service master', 'lines');
        if (!s.active) err(400, `${s.name} is no longer offered`, 'lines');
        if (s.isSystem) err(400, "Add consultations from the patient's visits", 'lines');
        const item = t && db.items.find((i) => i.tariffId === t.id && i.serviceId === s.id);
        Object.assign(line, { serviceId: s.id, serviceCode: s.code, serviceName: s.name, groupCode: s.groupCode, basePrice: s.price,
          priceEditable: s.allowPriceEdit, taxPercent: s.gstPercent, unitPrice: item ? item.price : r2(s.price * (100 - disc) / 100), doctorRequirement: s.doctorRequirement || 'NONE' });
        if (l.doctorId) {
          if (line.doctorRequirement === 'NONE') err(400, `${s.name} is not done by a doctor; remove the doctor`, 'lines');
          const dr = o && o.doctors.find((x) => x.id === Number(l.doctorId) && x.active);
          if (!dr) err(400, `Choose the doctor for ${s.name} from the list`, 'lines');
          Object.assign(line, { doctorId: dr.id, doctorName: dr.name });
        } else if (line.doctorRequirement === 'REQUIRED') err(400, `Choose the doctor for ${s.name}`, 'lines');
        if (s.allowPriceEdit && l.rate != null && l.rate !== '') {
          if (!(Number(l.rate) >= 0 && Number(l.rate) <= 1000000)) err(400, `Check the rate for ${s.name}`, 'lines');
          line.unitPrice = r2(l.rate);
        }
      }
      line.remarks = clean(l.remarks, 200);
      line.grossAmount = r2(line.unitPrice * line.qty);
      q.lines.push(line);
    });
    q.tariffSaving = r2(q.lines.reduce((a, x) => a + Math.max(0, r2((x.basePrice - x.unitPrice) * x.qty)), 0));
    q.grossAmount = r2(q.lines.reduce((a, x) => a + x.grossAmount, 0));
    const perLine = lines.some((l) => l.discountAmount != null && l.discountAmount !== '');
    if (perLine) {
      lines.forEach((l, n) => {
        const ld = r2(Number(l.discountAmount || 0));
        if (!(ld >= 0 && ld <= q.lines[n].grossAmount)) err(400, `Check the discount on ${q.lines[n].serviceName}`, 'lines');
        q.lines[n].discountAmount = ld;
      });
      discountAmount = r2(q.lines.reduce((a, x) => a + x.discountAmount, 0));
    }
    const d = r2(discountAmount || 0);
    if (d < 0) err(400, 'The discount cannot be negative', 'discountAmount');
    if (d > q.grossAmount) err(400, 'The discount is more than the bill', 'discountAmount');
    let left = d;
    if (perLine) left = 0;
    const biggest = q.lines.reduce((bi, x, i) => (x.grossAmount > q.lines[bi].grossAmount ? i : bi), 0);
    if (!perLine) q.lines.forEach((ln, n) => {
      if (n === biggest) return;
      const share = q.grossAmount ? Math.min(r2(d * ln.grossAmount / q.grossAmount), left, ln.grossAmount) : 0;
      ln.discountAmount = r2(share); left = r2(left - share);
    });
    if (!perLine) { q.lines[biggest].discountAmount = r2(Math.min(left, q.lines[biggest].grossAmount)); left = r2(left - q.lines[biggest].discountAmount); }
    q.lines.forEach((ln) => {
      ln.taxAmount = r2((ln.grossAmount - ln.discountAmount) * ln.taxPercent / 100);
      ln.netAmount = r2(ln.grossAmount - ln.discountAmount + ln.taxAmount);
    });
    q.discountAmount = r2(d - left);
    q.discountPercent = q.grossAmount ? Math.round(q.discountAmount * 10000 / q.grossAmount) / 100 : 0;
    q.taxAmount = r2(q.lines.reduce((a, x) => a + x.taxAmount, 0));
    const exact = r2(q.grossAmount - q.discountAmount + q.taxAmount);
    q.netAmount = Math.round(exact);
    q.roundOff = r2(q.netAmount - exact);
    applyTerms(q, terms);
    return { q, p };
  }

  const MODES = ['CASH', 'CARD', 'UPI', 'CHEQUE', 'NEFT'];
  function checkPayments(list) {
    (list || []).forEach((pm) => {
      const m = String(pm.mode || '').toUpperCase();
      if (!MODES.includes(m)) err(400, 'Choose cash, card, UPI, cheque or bank transfer', 'payments');
      if (!(Number(pm.amount) > 0)) err(400, 'Each payment must be more than zero', 'payments');
      if (m !== 'CASH' && !clean(pm.reference, 60)) err(400, { CARD: "Enter the card's last 4 digits or the approval code", UPI: 'Enter the UPI transaction reference', CHEQUE: 'Enter the cheque number and bank' }[m] || 'Enter the bank transfer reference (UTR)', 'payments');
    });
  }
  const myLimit = (session) => {
    const roles = (session && session.user.roles) || [];
    if (roles.includes('ADMIN')) return 100;
    return H.staffOffline ? H.staffOffline.discountLimit(roles) : 10;
  };

  offline.handlers.push(async ({ method, parts, q, body, who, session }) => {
    if (parts[1] !== 'billing') return offline.PASS;
    const db = load();
    body = body || {};
    const p2 = parts[2], p3 = parts[3];
    const done = (r) => { save(db); return r; };

    // ---------------- services
    if (p2 === 'services') {
      if (method === 'GET' && p3 === 'one') { const s = db.services.find((x) => x.id === Number(q.get('id'))); if (!s) err(404, 'Service not found'); return svcDto(s); }
      if (method === 'GET') {
        const term = (q.get('q') || '').toLowerCase(), g = q.get('group'), all = q.get('all') === '1', tid = Number(q.get('typeId')) || null;
        return db.services.filter((s) => (all || s.active) && (!g || s.groupCode === g) && (!tid || s.serviceTypeId === tid) && (!term || [s.name, s.code, s.displayName, s.searchWords].some((x) => String(x || '').toLowerCase().includes(term))))
          .sort((a, b) => a.name.localeCompare(b.name)).slice(0, Number(q.get('limit')) || 2000).map(svcDto);
      }
      if (method === 'POST' && p3 === 'import') return done(importServices(db, body));
      const id = method === 'PUT' ? Number(q.get('id')) : null;
      const old = id ? db.services.find((x) => x.id === id) : null;
      if (id && !old) err(404, 'Service not found');
      const before = old ? JSON.parse(JSON.stringify(svcDto(old))) : null;
      if (old && old.isSystem) {
        const name = clean(body.name, 150) || old.name;
        if (body.sacCode && !/^\d{4,8}$/.test(body.sacCode)) err(400, 'SAC/HSN code is 4 to 8 digits', 'sacCode');
        Object.assign(old, { name, sacCode: body.sacCode === undefined ? old.sacCode : clean(body.sacCode, 10) });
        offline.audit('Service', old.code, 'U', before, svcDto(old), who);
        return done(svcDto(old));
      }
      const { values, rates, consumables } = readService(db, body, old);
      let s;
      if (old) { s = Object.assign(old, values); }
      else {
        const prefix = values.groupCode.slice(0, 8);
        const last = Math.max(0, ...db.services.filter((x) => x.code.startsWith(prefix)).map((x) => Number(x.code.slice(prefix.length)) || 0));
        s = Object.assign({ id: next(db, 'service'), code: prefix + String(last + 1).padStart(4, '0'), isSystem: false }, values);
        db.services.push(s);
      }
      if (rates) s.rates = rates;
      if (consumables) s.consumables = consumables;
      s.updatedAt = new Date().toISOString(); s.updatedBy = who;
      offline.audit('Service', s.code, old ? 'U' : 'C', before, svcDto(s), who);
      return done(svcDto(s));
    }

    // ---------------- service types
    if (p2 === 'service-types') {
      db.types = db.types || [];
      const tdto = (t) => Object.assign({}, t, { groupName: groupName(t.groupCode), serviceCount: db.services.filter((s) => s.serviceTypeId === t.id).length });
      if (method === 'GET') {
        const g = q.get('group'), all = q.get('all') === '1';
        return db.types.filter((t) => (!g || t.groupCode === g) && (all || t.active)).sort((a, b) => a.groupCode.localeCompare(b.groupCode) || a.sortOrder - b.sortOrder || a.name.localeCompare(b.name)).map(tdto);
      }
      const id = method === 'PUT' ? Number(q.get('id')) : null;
      const name = clean(body.name, 100), group = clean(body.groupCode, 20);
      if (!name || name.length < 2) err(400, 'Enter the type name', 'name');
      if (!group) err(400, 'Choose the group', 'groupCode');
      if (group === 'CONSULT') err(400, 'Consultation has no types', 'groupCode');
      if (db.types.some((t) => t.groupCode === group && t.name.toLowerCase() === name.toLowerCase() && t.id !== id)) err(400, `${name} is already a type in this group`, 'name');
      let t;
      if (id) {
        t = db.types.find((x) => x.id === id); if (!t) err(404, 'Service type not found');
        const used = db.services.filter((s) => s.serviceTypeId === id).length;
        if (t.groupCode !== group && used) err(409, `${used} services use this type, so it cannot move to another group`);
        Object.assign(t, { groupCode: group, name, sortOrder: body.sortOrder ?? t.sortOrder, active: body.active ?? t.active });
      } else {
        const prefix = group.slice(0, 16);
        const last = Math.max(0, ...db.types.filter((x) => x.code.startsWith(prefix)).map((x) => Number(x.code.slice(prefix.length)) || 0));
        const sort = body.sortOrder ?? (Math.max(0, ...db.types.filter((x) => x.groupCode === group).map((x) => x.sortOrder)) + 10);
        t = { id: Math.max(0, ...db.types.map((x) => x.id)) + 1, groupCode: group, code: prefix + String(last + 1).padStart(2, '0'), name, sortOrder: sort, active: body.active !== false };
        db.types.push(t);
      }
      return done(tdto(t));
    }

    // ---------------- payers
    if (p2 === 'payers') {
      if (method === 'GET' && p3 === 'one') { const p = db.payers.find((x) => x.id === Number(q.get('id'))); if (!p) err(404, 'Company or insurer not found'); return orgDto(db, p, true); }
      if (method === 'GET') {
        const all = q.get('all') === '1';
        return db.payers.filter((x) => all || x.active).map((x) => orgDto(db, x, false)).sort((a, b) => a.name.localeCompare(b.name));
      }
      const id = method === 'PUT' ? Number(q.get('id')) : null;
      const v = readOrg(db, body, id);
      let p;
      if (id) {
        p = db.payers.find((x) => x.id === id); if (!p) err(404, 'Company or insurer not found');
        if (p.type !== v.type && offline.patients().some((x) => x.payer && Number(x.payer.payerId) === id)) err(400, 'Patients are already linked to it, so company / insurer cannot be changed', 'type');
        offline.audit('Payer', p.code, 'U', orgOf(p), v, who);
        Object.assign(p, v, { updatedAt: new Date().toISOString(), updatedBy: who });
      } else {
        const prefix = v.type === 'CORP' ? 'CO' : 'IN';
        const last = Math.max(0, ...db.payers.filter((x) => x.code.startsWith(prefix)).map((x) => Number(x.code.slice(2)) || 0));
        p = Object.assign({ id: next(db, 'payer'), code: prefix + String(last + 1).padStart(4, '0'), createdAt: new Date().toISOString(), createdBy: who }, v);
        db.payers.push(p);
        offline.audit('Payer', p.code, 'C', null, v, who);
      }
      return done(orgDto(db, p, true));
    }

    // ---------------- tariffs
    if (p2 === 'tariffs') {
      if (method === 'GET' && p3 === 'one') { const t = db.tariffs.find((x) => x.id === Number(q.get('id'))); if (!t) err(404, 'Tariff not found'); return tariffDto(db, t, true); }
      if (method === 'GET') { const all = q.get('all') === '1'; return db.tariffs.filter((t) => all || t.active).map((t) => tariffDto(db, t)).sort((a, b) => a.name.localeCompare(b.name)); }
      const id = Number(q.get('id')) || null;
      if (method === 'PUT' && p3 === 'items') {
        const t = db.tariffs.find((x) => x.id === id); if (!t) err(404, 'Tariff not found');
        const items = Array.isArray(body) ? body : [];
        if (items.some((x) => !(x.price >= 0 && x.price <= 1000000))) err(400, 'Prices must be between 0 and 10,00,000', 'items');
        if (new Set(items.map((x) => x.serviceId)).size !== items.length) err(400, 'A service is listed twice', 'items');
        const classes = (lookups().WARD_CLASS || []).map((w) => w.code);
        const rateOf = (x) => {
          const out = {};
          Object.entries(x.rates || {}).forEach(([k, v]) => {
            if (v === null || v === '' || v === undefined) return;
            const code = String(k).toUpperCase(), pr = Number(v);
            if (!classes.includes(code)) err(400, `Ward class ${code} is not in the list`, 'items');
            if (!(pr >= 0 && pr <= 1000000)) err(400, 'Ward-class prices must be between 0 and 10,00,000', 'items');
            out[code] = r2(pr);
          });
          return out;
        };
        db.items = db.items.filter((i) => i.tariffId !== id).concat(items.map((x) => ({ tariffId: id, serviceId: Number(x.serviceId), price: r2(x.price), rates: rateOf(x) })));
        return done(tariffDto(db, t, true));
      }
      const name = clean(body.name, 150), scheme = clean(body.schemeCode, 20), payerId = Number(body.payerId) || null;
      const errs = {};
      if (!name || name.length < 2) errs.name = ['Enter the tariff name'];
      if (payerId && scheme) errs.payerId = ['Choose either a company/insurer or a government scheme, not both'];
      if (body.defaultDiscountPercent != null && !(body.defaultDiscountPercent >= 0 && body.defaultDiscountPercent <= 100)) errs.defaultDiscountPercent = ['Between 0 and 100 %'];
      if (body.validFrom && body.validTo && body.validTo < body.validFrom) errs.validTo = ['The end date must be after the start date'];
      const k = Object.keys(errs); if (k.length) { const e = new Error(k.length === 1 ? errs[k[0]][0] : 'Some fields need attention'); e.status = 400; e.errors = errs; throw e; }
      const active = body.active !== false;
      if (active && (payerId || scheme)) {
        const clash = db.tariffs.find((t) => t.id !== id && t.active && ((payerId && t.payerId === payerId) || (scheme && t.schemeCode === scheme)) &&
          (!t.validTo || !body.validFrom || t.validTo >= body.validFrom) && (!t.validFrom || !body.validTo || t.validFrom <= body.validTo));
        if (clash) err(409, `The tariff '${clash.name}' already covers this payer for these dates. End it or make it inactive first.`);
      }
      const values = { name, payerId, schemeCode: scheme, defaultDiscountPercent: Number(body.defaultDiscountPercent || 0), validFrom: body.validFrom || null, validTo: body.validTo || null, active };
      let t;
      if (id) { t = db.tariffs.find((x) => x.id === id); if (!t) err(404, 'Tariff not found'); Object.assign(t, values); }
      else { const n = next(db, 'tariff'); t = Object.assign({ id: n, code: 'TAR' + String(n).padStart(3, '0') }, values); db.tariffs.push(t); }
      return done(tariffDto(db, t, true));
    }

    // ---------------- billing
    if (p2 === 'my-discount-limit') return { maxPercent: myLimit(session) };
    /* The patient's open admission (change 040), from the in-patient test data. */
    const admittedNow = (uhid) => {
      const a = store.get('hmis.mock.adt', null); if (!a) return null;
      const x = (a.admissions || []).find((y) => y.uhid === uhid && y.status === 'ADMITTED'); if (!x) return null;
      const bed = (a.beds || []).find((b) => b.admissionId === x.id && !b.toAt);
      return { admissionId: x.id, ipNo: x.ipNo, admittedAt: x.admittedAt, wardName: bed ? bed.wardName || null : null, bedCode: bed ? bed.bedCode || null : null, doctorName: x.doctorName || null };
    };
    if (p2 === 'context') {
      const p = patient(q.get('uhid'));
      const pay = p.payer || {};
      const ctx = { uhid: p.uhid, patientName: pname(p), payerType: pay.type || 'CASH', payerId: pay.payerId || null, schemeCode: pay.schemeCode || null, suggestedTariffId: null, unbilledVisits: [], dueBills: [] };
      const py = db.payers.find((x) => x.id === Number(pay.payerId)); ctx.payerName = py ? py.name : null;
      const t = db.tariffs.find((x) => x.active && (!x.validFrom || x.validFrom <= today()) && (!x.validTo || x.validTo >= today()) &&
        ((ctx.payerId && x.payerId === Number(ctx.payerId)) || (ctx.schemeCode && x.schemeCode === ctx.schemeCode)));
      ctx.suggestedTariffId = t ? t.id : null;
      ctx.admission = admittedNow(p.uhid);
      const terms = opdTerms(db, p);
      Object.assign(ctx, { billType: terms.billType, billTypeNote: terms.note, copayPercent: terms.copayPercent,
        employeeNo: pay.employeeCode || null, policyNo: pay.policyNumber || null, memberId: pay.memberId || null, payerValidTill: pay.validTill || null,
        mouEnd: terms.org ? terms.org.mouEnd : null });
      const od = opd();
      const seen = od ? od.visits.filter((v) => v.uhid === p.uhid && v.status !== 'CANCELLED') : [];
      const lastV = seen.filter((v) => v.billStatus !== 'UNBILLED').sort((a, b) => (b.visitDate || '').localeCompare(a.visitDate || '') || b.id - a.id)[0];
      Object.assign(ctx, { visitCount: seen.length, lastDoctorName: lastV ? ((od.doctors.find((x) => x.id === lastV.doctorId) || {}).name || null) : null,
        lastVisitDate: lastV ? lastV.visitDate : null, lastVisitFee: lastV ? lastV.fee : null });
      const o = opd();
      const since = H.opd ? H.opd.addDays(today(), -7) : today();
      if (o) ctx.unbilledVisits = o.visits.filter((v) => v.uhid === p.uhid && v.billStatus === 'UNBILLED' && v.status !== 'CANCELLED' && v.visitDate >= since).map((v) => {
        const d = o.doctors.find((x) => x.id === v.doctorId) || {}; const dep = o.departments.find((x) => x.id === v.departmentId) || {};
        return { visitId: v.id, visitNo: v.visitNo, visitDate: v.visitDate, tokenNo: v.tokenNo, doctorId: v.doctorId, doctorName: d.name, departmentName: dep.name, visitType: v.visitType, fee: v.fee };
      });
      ctx.pendingOrders = H.emrOffline ? H.emrOffline.pendingOrders(p.uhid) : [];
      ctx.dueBills = db.bills.filter((b) => b.uhid === p.uhid && b.status === 'FINAL' && b.dueAmount > 0).map((b) => billDto(db, b));
      ctx.totalDue = r2(ctx.dueBills.reduce((a, b) => a + b.dueAmount, 0));
      return ctx;
    }
    if (p2 === 'quote' && method === 'POST') return price(db, body.uhid, body.tariffId, body.lines, body.discountAmount).q;
    if (p2 === 'bills') {
      if (method === 'GET' && p3 === 'one') { const b = db.bills.find((x) => x.id === Number(q.get('id'))); if (!b) err(404, 'Bill not found'); return billDto(db, b, true); }
      if (method === 'GET') {
        const from = q.get('from') || today(), to = q.get('to') || from, term = (q.get('q') || '').toLowerCase(), st = q.get('status'), due = q.get('due') === '1';
        return db.bills.filter((b) => { const d = new Date(b.billDate); const iso = new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 10); return iso >= from && iso <= to; })
          .filter((b) => (!st || b.status === st) && (!due || (b.dueAmount > 0 && b.status === 'FINAL')))
          .map((b) => billDto(db, b)).filter((b) => !term || b.billNo.toLowerCase().includes(term) || b.uhid.toLowerCase().includes(term) || b.patientName.toLowerCase().includes(term))
          .sort((a, b) => b.billDate.localeCompare(a.billDate));
      }
      if (method === 'POST' && !p3) {
        const pays = body.payments || [];
        checkPayments(pays);
        const { q: qt, p } = price(db, body.uhid, body.tariffId, body.lines, body.discountAmount);
        const adm = admittedNow(p.uhid), ipReason = adm ? clean(body.inpatientReason, 200) : null;
        if (adm && !ipReason) err(409, `${pname(p)} is admitted now (${adm.ipNo}). Give the reason for an OP bill.`);
        let reasonCode = clean(body.discountReasonCode, 20);
        if (reasonCode) { reasonCode = reasonCode.toUpperCase(); if (!(offline.lookups().DISC_REASON || []).some((x) => x.code === reasonCode && x.active)) err(400, 'Choose the discount reason from the list', 'discountReasonCode'); }
        let reason = clean(body.discountReason, 200) || (reasonCode ? H.lookupName('DISC_REASON', reasonCode) : null);
        if (qt.discountAmount > 0 && !reason) err(400, 'Give the reason for the discount', 'discountReason');
        if (!qt.discountAmount) { reason = null; reasonCode = null; }
        const referral = clean(body.referralType, 10) ? String(body.referralType).toUpperCase() : null;
        if (referral && !['SELF', 'INSIDE', 'OUTSIDE'].includes(referral)) err(400, 'Choose self, our doctor or outside doctor', 'referralType');
        const od0 = opd();
        const refDoctor = referral === 'INSIDE' ? Number(body.referringDoctorId) || null : null;
        if (referral === 'INSIDE' && !(refDoctor && od0 && od0.doctors.some((x) => x.id === refDoctor))) err(400, 'Choose the referring doctor', 'referringDoctorId');
        const referredBy = referral === 'OUTSIDE' ? clean(body.referredBy, 100) : null;
        if (referral === 'OUTSIDE' && !referredBy) err(400, 'Enter the outside doctor or clinic', 'referredBy');
        let requestId = null;
        const limit = myLimit(session);
        if (qt.discountPercent > limit) {
          if (!body.discountRequestId) err(409, `A discount of ${qt.discountPercent}% is above your limit of ${limit}%. Send it for approval.`);
          const r = db.requests.find((x) => x.id === Number(body.discountRequestId) && !x.admissionId);
          if (!r) err(400, 'Approval not found', 'discountRequestId');
          if (r.status !== 'APPROVED') err(409, r.status === 'PENDING' ? 'The discount is still waiting for approval' : `The discount request is ${r.status.toLowerCase()}`);
          if (r.uhid !== p.uhid || (r.tariffId || null) !== (qt.tariffId || null) || Math.abs(r.grossAmount - qt.grossAmount) > 0.01) err(409, 'The bill has changed since the discount was approved. Send it for approval again.');
          if (qt.discountAmount > r.approvedAmount) err(409, `The approved discount is ${r.approvedAmount.toFixed(2)}. Lower the discount.`);
          requestId = r.id;
        }
        const paid = r2(pays.reduce((a, x) => a + Number(x.amount), 0)), credit = qt.creditAmount, free = qt.freeAmount;
        if (qt.billType === 'FREE' && pays.length) err(400, `This is a free bill for ${qt.payerName}. Nothing is collected.`, 'payments');
        const due = r2(qt.netAmount - free - credit - paid);
        if (due < 0) err(400, qt.billType === 'CREDIT' ? `The patient pays only ₹${qt.patientAmount.toFixed(2)}; ${qt.payerName} pays ₹${credit.toFixed(2)}` : 'The payments are more than the bill', 'payments');
        const remarks = clean(body.remarks, 250);
        if (due > 0 && !body.allowDue) err(400, `₹${due.toFixed(2)} is not paid. Collect it, or mark it as due with a remark.`, 'payments');
        if (due > 0 && !remarks) err(400, 'Say why the balance is left due', 'remarks');
        const now = new Date().toISOString();
        const b = {
          id: next(db, 'bill'), billNo: `OPB/${fy()}/${String(counter(db, 'BILL')).padStart(6, '0')}`, billDate: now, uhid: p.uhid, tariffId: qt.tariffId, payerId: qt.payerId,
          schemeCode: qt.schemeCode, grossAmount: qt.grossAmount, discountAmount: qt.discountAmount, taxAmount: qt.taxAmount, roundOff: qt.roundOff, netAmount: qt.netAmount,
          referralType: referral, referringDoctorId: refDoctor, referredBy, discountReasonCode: reasonCode,
          employeeNo: clean(body.employeeNo, 30), claimNo: qt.billType === 'CASH' ? null : clean(body.claimNo, 50), policyNo: clean(body.policyNo, 50),
          billType: qt.billType, paidAmount: paid, creditAmount: credit, freeAmount: free, dueAmount: due, discountReason: reason, status: 'FINAL', remarks, createdBy: who,
          lines: qt.lines.map((l, i) => Object.assign({ lineNo: i + 1 }, l)), payments: []
        };
        if (pays.length) { const rn = `RCT/${fy()}/${String(counter(db, 'RECEIPT')).padStart(6, '0')}`; pays.forEach((pm) => b.payments.push({ id: next(db, 'payment'), receiptNo: rn, mode: pm.mode.toUpperCase(), amount: r2(pm.amount), reference: clean(pm.reference, 60), receivedAt: now, receivedBy: who, status: 'ACTIVE' })); }
        b.lines.filter((l) => l.consultDoctorId).forEach((l) => { const v = H.opdOffline.createWalkIn(p.uhid, l.consultDoctorId, who); l.visitId = v.id; l.tokenNo = v.tokenNo; });
        const o = opd();
        if (o) { b.lines.filter((l) => l.visitId).forEach((l) => { const v = o.visits.find((x) => x.id === l.visitId); if (v) { v.billStatus = 'BILLED'; l.tokenNo = l.tokenNo || v.tokenNo; } }); store.set('hmis.mock.opd', o); }
        if (requestId) { const r = db.requests.find((x) => x.id === requestId); r.status = 'USED'; r.billId = b.id; }
        const ords = b.lines.filter((l) => l.orderId).map((l) => l.orderId);
        if (ords.length && H.emrOffline) H.emrOffline.markBilled(ords, b.id, b.billNo);
        db.bills.push(b);
        if (H.labOffline) H.labOffline.createForBill(b, who);
        return done(billDto(db, b, true));
      }
      const b = db.bills.find((x) => x.id === Number(q.get('id')));
      if (!b) err(404, 'Bill not found');
      if (method === 'POST' && p3 === 'collect') {
        const pays = body.payments || [];
        if (!pays.length) err(400, 'Enter the amount received', 'payments');
        checkPayments(pays);
        if (b.status !== 'FINAL') err(409, 'This bill is cancelled');
        const sum = r2(pays.reduce((a, x) => a + Number(x.amount), 0));
        if (sum > b.dueAmount) err(400, `Only ₹${b.dueAmount.toFixed(2)} is due on this bill`, 'payments');
        const rn = `RCT/${fy()}/${String(counter(db, 'RECEIPT')).padStart(6, '0')}`, now = new Date().toISOString();
        pays.forEach((pm) => b.payments.push({ id: next(db, 'payment'), receiptNo: rn, mode: pm.mode.toUpperCase(), amount: r2(pm.amount), reference: clean(pm.reference, 60), receivedAt: now, receivedBy: who, status: 'ACTIVE' }));
        b.paidAmount = r2(b.paidAmount + sum); b.dueAmount = r2(b.dueAmount - sum);
        return done(billDto(db, b, true));
      }
      if (method === 'PUT' && p3 === 'cancel') {
        const why = clean(body.reason, 200);
        if (!why || why.length < 3) err(400, 'Give the reason for cancelling the bill', 'reason');
        if (b.status !== 'FINAL') err(409, 'This bill is already cancelled');
        Object.assign(b, { status: 'CANCELLED', cancelReason: why, cancelledAt: new Date().toISOString(), cancelledBy: who });
        b.payments.forEach((pm) => { pm.status = 'CANCELLED'; });
        const o = opd();
        if (o) { b.lines.filter((l) => l.visitId).forEach((l) => { const v = o.visits.find((x) => x.id === l.visitId); if (v && v.billStatus === 'BILLED') v.billStatus = 'UNBILLED'; }); store.set('hmis.mock.opd', o); }
        if (H.emrOffline) H.emrOffline.unbill(b.id);
        if (H.labOffline) H.labOffline.cancelForBill(b.id, who);
        return done(billDto(db, b, true));
      }
    }
    if (p2 === 'orders-to-bill') {
      const t = q.get('to') || today(), f = q.get('from') || (H.opd ? H.opd.addDays(t, -7) : t), term = (q.get('q') || '').trim().toLowerCase();
      const o = opd() || { visits: [], doctors: [], departments: [] };
      const pats = offline.patients();
      const rows = (H.emrOffline ? H.emrOffline.allPending() : []).map((x) => {
        const v = o.visits.find((y) => y.id === x.visitId) || {}, d = o.doctors.find((y) => y.id === x.doctorId) || {}, dep = o.departments.find((y) => y.id === v.departmentId) || {};
        const pt = pats.find((y) => y.uhid === x.uhid) || {};
        return { orderId: x.orderId, uhid: x.uhid, patientName: [pt.firstName, pt.middleName, pt.lastName].filter(Boolean).join(' '), gender: pt.gender, dob: pt.dob, mobile: pt.mobile, isVip: !!pt.isVip,
          serviceName: x.serviceName, groupCode: x.groupCode, qty: x.qty, priority: x.priority, remarks: x.remarks, orderedAt: x.orderedAt, doctorName: d.name || '', departmentName: dep.name || null,
          visitNo: x.visitNo, visitDate: v.visitDate, tokenNo: v.tokenNo ?? null };
      }).filter((r) => r.visitDate >= f && r.visitDate <= t && (!term || r.uhid.toLowerCase() === term || String(r.mobile || '') === term || r.patientName.toLowerCase().includes(term)));
      const urgent = new Set(rows.filter((r) => r.priority === 'URGENT').map((r) => r.uhid));
      return rows.sort((a, b) => ((urgent.has(b.uhid) ? 1 : 0) - (urgent.has(a.uhid) ? 1 : 0)) || String(b.visitDate).localeCompare(String(a.visitDate)) || String(a.orderedAt).localeCompare(String(b.orderedAt)));
    }
    if (p2 === 'collections') {
      const from = q.get('from') || today(), to = q.get('to') || from, rows = {};
      db.bills.forEach((b) => b.payments.forEach((pm) => {
        const d = new Date(pm.receivedAt); const iso = new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 10);
        if (iso < from || iso > to) return;
        const k = pm.receivedBy + '|' + pm.mode + '|' + pm.status;
        rows[k] = rows[k] || { receivedBy: pm.receivedBy, mode: pm.mode, status: pm.status, amount: 0, count: 0 };
        rows[k].amount = r2(rows[k].amount + pm.amount); rows[k].count++;
      }));
      return Object.values(rows);
    }

    // ---------------- discount approval
    if (p2 === 'discount-requests') {
      const rdto = (r) => { const p = offline.patients().find((x) => x.uhid === r.uhid) || {}; return Object.assign({}, r, { patientName: pname(p) }); };
      if (method === 'POST' && !p3) {
        const reason = clean(body.reason, 200);
        if (!reason || reason.length < 3) err(400, 'Give the reason for the discount', 'discountReason');
        const { q: qt, p } = price(db, body.uhid, body.tariffId, body.lines, body.discountAmount);
        if (!(qt.discountAmount > 0)) err(400, 'Enter the discount to be approved', 'discountAmount');
        db.requests.forEach((r) => { if (r.uhid === p.uhid && !r.admissionId && r.requestedBy === who && ['PENDING', 'APPROVED'].includes(r.status)) r.status = 'WITHDRAWN'; });
        const r = { id: next(db, 'request'), uhid: p.uhid, tariffId: qt.tariffId, grossAmount: qt.grossAmount, discountAmount: qt.discountAmount, discountPercent: qt.discountPercent,
          reason, status: 'PENDING', approvedAmount: null, requestedBy: who, requestedAt: new Date().toISOString(), decidedBy: null, decidedAt: null, decisionNote: null, billId: null,
          linesJson: JSON.stringify(qt.lines.map((l) => ({ serviceName: l.serviceName, qty: l.qty, unitPrice: l.unitPrice, grossAmount: l.grossAmount }))) };
        db.requests.push(r);
        return done(rdto(r));
      }
      if (method === 'GET' && p3 === 'one') { const r = db.requests.find((x) => x.id === Number(q.get('id'))); if (!r) err(404, 'Discount request not found'); return rdto(r); }
      if (method === 'GET') {
        const st = q.get('status'), mine = q.get('mine') === '1';
        return db.requests.filter((r) => (!st || r.status === st) && (!mine || r.requestedBy === who)).sort((a, b) => b.requestedAt.localeCompare(a.requestedAt)).map(rdto);
      }
      const r = db.requests.find((x) => x.id === Number(q.get('id')));
      if (!r) err(404, 'Discount request not found');
      if (p3 === 'withdraw') { if (['PENDING', 'APPROVED'].includes(r.status) && r.requestedBy === who) r.status = 'WITHDRAWN'; return done(null); }
      if (p3 === 'decide') {
        if (r.status !== 'PENDING') err(409, `This request is already ${r.status.toLowerCase()}`);
        if (r.requestedBy.toLowerCase() === String(who).toLowerCase()) err(409, 'You cannot approve your own discount request');
        const note = clean(body.note, 200);
        if (body.approve) {
          const amt = r2(body.approvedAmount ?? r.discountAmount);
          if (!(amt > 0 && amt <= r.discountAmount)) err(400, `Approve between ₹1 and ₹${r.discountAmount.toFixed(2)}`, 'approvedAmount');
          Object.assign(r, { status: 'APPROVED', approvedAmount: amt });
        } else {
          if (!note) err(400, 'Say why the discount is not approved', 'note');
          r.status = 'REJECTED';
        }
        Object.assign(r, { decidedBy: who, decidedAt: new Date().toISOString(), decisionNote: note });
        return done(rdto(r));
      }
    }
    return offline.PASS;
  });
})();
