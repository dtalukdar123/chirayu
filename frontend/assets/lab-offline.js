/*
 * Offline test mode for the laboratory (no server). Same rules as Lab/LabService.cs.
 * Load after hmis.js, opd-offline.js, billing-offline.js and emr-offline.js. Does nothing when a server is configured.
 * billing-offline.js calls HMIS.labOffline.createForBill / cancelForBill when a bill is saved or cancelled.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  if (!H || !H.config.offline) return;
  const { store, offline } = H;
  const KEY = 'hmis.mock.lab';
  const SEED = {"params":[["HB","Haemoglobin","Hb","g/dL","NUMERIC",1,null,null,"Photometry"],["RBC","Total RBC count","RBC","million/cumm","NUMERIC",2,null,null,"Impedance"],["PCV","Packed cell volume (PCV)","PCV","%","NUMERIC",1,null,null,"Calculated"],["MCV","Mean corpuscular volume (MCV)","MCV","fL","NUMERIC",1,null,null,"Calculated"],["MCH","Mean corpuscular haemoglobin (MCH)","MCH","pg","NUMERIC",1,null,null,"Calculated"],["MCHC","Mean corpuscular Hb concentration (MCHC)","MCHC","g/dL","NUMERIC",1,null,null,"Calculated"],["RDW","Red cell distribution width (RDW-CV)","RDW","%","NUMERIC",1,null,null,"Calculated"],["TLC","Total leucocyte count (TLC)","TLC","cells/cumm","NUMERIC",0,null,null,"Impedance"],["NEUT","Neutrophils","Neut","%","NUMERIC",0,null,null,"Microscopy / flow"],["LYMPH","Lymphocytes","Lymph","%","NUMERIC",0,null,null,"Microscopy / flow"],["MONO","Monocytes","Mono","%","NUMERIC",0,null,null,"Microscopy / flow"],["EOS","Eosinophils","Eos","%","NUMERIC",0,null,null,"Microscopy / flow"],["BASO","Basophils","Baso","%","NUMERIC",0,null,null,"Microscopy / flow"],["PLT","Platelet count","Plt","cells/cumm","NUMERIC",0,null,null,"Impedance"],["ESR","Erythrocyte sedimentation rate (ESR)","ESR","mm/1st hr","NUMERIC",0,null,null,"Westergren"],["GLU_F","Glucose, fasting","FBS","mg/dL","NUMERIC",0,null,null,"GOD-POD"],["GLU_PP","Glucose, post-prandial (2 hr)","PPBS","mg/dL","NUMERIC",0,null,null,"GOD-POD"],["GLU_R","Glucose, random","RBS","mg/dL","NUMERIC",0,null,null,"GOD-POD"],["HBA1C","Glycated haemoglobin (HbA1c)","HbA1c","%","NUMERIC",1,null,null,"HPLC"],["CHOL","Total cholesterol","Chol","mg/dL","NUMERIC",0,null,null,"CHOD-POD"],["TG","Triglycerides","TG","mg/dL","NUMERIC",0,null,null,"GPO-POD"],["HDL","HDL cholesterol","HDL","mg/dL","NUMERIC",0,null,null,"Direct"],["LDL","LDL cholesterol","LDL","mg/dL","NUMERIC",0,null,null,"Calculated"],["VLDL","VLDL cholesterol","VLDL","mg/dL","NUMERIC",0,null,null,"Calculated"],["TBIL","Bilirubin, total","T.Bil","mg/dL","NUMERIC",2,null,null,"Diazo"],["DBIL","Bilirubin, direct","D.Bil","mg/dL","NUMERIC",2,null,null,"Diazo"],["SGOT","SGOT (AST)","AST","U/L","NUMERIC",0,null,null,"IFCC"],["SGPT","SGPT (ALT)","ALT","U/L","NUMERIC",0,null,null,"IFCC"],["ALP","Alkaline phosphatase","ALP","U/L","NUMERIC",0,null,null,"IFCC"],["TP","Total protein","TP","g/dL","NUMERIC",1,null,null,"Biuret"],["ALB","Albumin","Alb","g/dL","NUMERIC",1,null,null,"BCG"],["GLOB","Globulin","Glob","g/dL","NUMERIC",1,null,null,"Calculated"],["UREA","Blood urea","Urea","mg/dL","NUMERIC",0,null,null,"Urease-GLDH"],["CREAT","Serum creatinine","Creat","mg/dL","NUMERIC",2,null,null,"Jaffe"],["UA","Uric acid","UA","mg/dL","NUMERIC",1,null,null,"Uricase"],["NA","Sodium","Na","mmol/L","NUMERIC",0,null,null,"ISE"],["K","Potassium","K","mmol/L","NUMERIC",1,null,null,"ISE"],["CL","Chloride","Cl","mmol/L","NUMERIC",0,null,null,"ISE"],["T3","Total T3","T3","ng/dL","NUMERIC",0,null,null,"CLIA"],["T4","Total T4","T4","\u00b5g/dL","NUMERIC",1,null,null,"CLIA"],["TSH","TSH","TSH","\u00b5IU/mL","NUMERIC",2,null,null,"CLIA"],["U_COLOUR","Colour","Colour",null,"OPTION",0,"Pale yellow|Yellow|Dark yellow|Colourless|Red|Brown","Pale yellow",null],["U_APPEAR","Appearance","Appearance",null,"OPTION",0,"Clear|Slightly turbid|Turbid","Clear",null],["U_PH","pH","pH",null,"NUMERIC",1,null,null,"Dipstick"],["U_SG","Specific gravity","SG",null,"NUMERIC",3,null,null,"Dipstick"],["U_PROT","Protein","Protein",null,"OPTION",0,"Nil|Trace|+|++|+++|++++","Nil","Dipstick"],["U_SUGAR","Sugar","Sugar",null,"OPTION",0,"Nil|Trace|+|++|+++|++++","Nil","Dipstick"],["U_KET","Ketone bodies","Ketones",null,"OPTION",0,"Negative|Positive","Negative","Dipstick"],["U_PUS","Pus cells","Pus cells","/hpf","TEXT",0,null,"0-5","Microscopy"],["U_RBC","Red blood cells","RBC","/hpf","TEXT",0,null,"Nil","Microscopy"],["U_EPI","Epithelial cells","Epithelial","/hpf","TEXT",0,null,"0-5","Microscopy"],["U_CAST","Casts","Casts",null,"TEXT",0,null,"Nil","Microscopy"],["U_CRYST","Crystals","Crystals",null,"TEXT",0,null,"Nil","Microscopy"]],"ranges":[["HB","M",13.0,17.0,7,20,null],["HB","F",12.0,15.0,7,20,null],["RBC","M",4.5,5.5,null,null,null],["RBC","F",3.8,4.8,null,null,null],["PCV","M",40,50,null,null,null],["PCV","F",36,46,null,null,null],["MCV","A",83,101,null,null,null],["MCH","A",27,32,null,null,null],["MCHC","A",31.5,34.5,null,null,null],["RDW","A",11.6,14.0,null,null,null],["TLC","A",4000,11000,2000,30000,null],["NEUT","A",40,80,null,null,null],["LYMPH","A",20,40,null,null,null],["MONO","A",2,10,null,null,null],["EOS","A",1,6,null,null,null],["BASO","A",0,2,null,null,null],["PLT","A",150000,410000,20000,1000000,null],["ESR","M",0,15,null,null,null],["ESR","F",0,20,null,null,null],["GLU_F","A",70,100,40,400,null],["GLU_PP","A",70,140,40,400,null],["GLU_R","A",70,140,40,400,null],["HBA1C","A",4.0,5.6,null,null,"4.0 - 5.6 (prediabetes 5.7 - 6.4; diabetes 6.5 or more)"],["CHOL","A",null,199,null,null,"Desirable below 200"],["TG","A",null,149,null,null,"Normal below 150"],["HDL","M",40,null,null,null,"40 or more"],["HDL","F",50,null,null,null,"50 or more"],["LDL","A",null,99,null,null,"Optimal below 100"],["VLDL","A",5,40,null,null,null],["TBIL","A",0.3,1.2,null,15,null],["DBIL","A",0.0,0.3,null,null,null],["SGOT","A",5,40,null,null,null],["SGPT","M",0,41,null,null,null],["SGPT","F",0,33,null,null,null],["ALP","A",44,147,null,null,null],["TP","A",6.4,8.3,null,null,null],["ALB","A",3.5,5.2,null,null,null],["GLOB","A",2.0,3.5,null,null,null],["UREA","A",15,40,null,200,null],["CREAT","M",0.7,1.3,null,10,null],["CREAT","F",0.6,1.1,null,10,null],["UA","M",3.5,7.2,null,null,null],["UA","F",2.6,6.0,null,null,null],["NA","A",136,145,120,160,null],["K","A",3.5,5.1,2.5,6.5,null],["CL","A",98,107,null,null,null],["T3","A",80,200,null,null,null],["T4","A",5.1,14.1,null,null,null],["TSH","A",0.27,4.2,null,null,null],["U_PH","A",4.5,8.0,null,null,null],["U_SG","A",1.005,1.03,null,null,null]],"panels":[["CBC","Complete blood count","BLOOD","EDTA",["HB","RBC","PCV","MCV","MCH","MCHC","RDW","TLC","#Differential leucocyte count","NEUT","LYMPH","MONO","EOS","BASO","#Platelets","PLT"],["%complete blood count%","%cbc%","%haemogram%","%hemogram%"]],["ESR","ESR","BLOOD","EDTA",["ESR"],["%esr%","%sedimentation%"]],["FBS","Blood sugar, fasting","PLASMA","FLUORIDE",["GLU_F"],["%sugar%fasting%","%fasting%sugar%","%fbs%","%glucose%fasting%"]],["PPBS","Blood sugar, post-prandial","PLASMA","FLUORIDE",["GLU_PP"],["%post%prandial%","%ppbs%"]],["RBS","Blood sugar, random","PLASMA","FLUORIDE",["GLU_R"],["%random%sugar%","%sugar%random%","%rbs%"]],["HBA1C","HbA1c","BLOOD","EDTA",["HBA1C"],["%hba1c%","%glycated%"]],["LIPID","Lipid profile","SERUM","SST",["CHOL","TG","HDL","LDL","VLDL"],["%lipid%"]],["LFT","Liver function test","SERUM","SST",["TBIL","DBIL","SGOT","SGPT","ALP","TP","ALB","GLOB"],["%liver function%","%lft%"]],["KFT","Kidney function test","SERUM","SST",["UREA","CREAT","UA","NA","K","CL"],["%kidney function%","%renal function%","%kft%","%rft%"]],["THYROID","Thyroid profile","SERUM","SST",["T3","T4","TSH"],["%thyroid%"]],["URINE","Urine routine and microscopy","URINE","STERILE",["#Physical examination","U_COLOUR","U_APPEAR","U_PH","U_SG","#Chemical examination","U_PROT","U_SUGAR","U_KET","#Microscopy","U_PUS","U_RBC","U_EPI","U_CAST","U_CRYST"],["%urine routine%","%urine r/m%","%urine r&m%","%urine examination%"]]]};

  function load() {
    let db = store.get(KEY, null);
    if (db) { if (!db.linked && link(db)) store.set(KEY, db); return db; }
    db = { tube: {}, params: [], testParams: {}, orders: [], samples: [], results: [], counters: {}, seq: {} };
    SEED.params.forEach(([code, name, shortName, unit, resultType, decimals, options, normalText, method], i) => db.params.push({
      id: i + 1, code, name, shortName, unit, resultType, decimals, options, normalText, method, active: true, ranges: [] }));
    SEED.ranges.forEach(([code, sex, low, high, criticalLow, criticalHigh, rangeText]) => {
      const p = db.params.find((x) => x.code === code);
      p.ranges.push({ id: next(db, 'range'), sex, ageFromDays: 0, ageToDays: 54750, low, high, criticalLow, criticalHigh, rangeText });
    });
    db.seq.param = db.params.length;
    link(db);
    store.set(KEY, db);
    return db;
  }
  // Link the standard panels to the sample lab services by name (as change 018 does), once the billing data exists.
  function link(db) {
    const b = billing(); if (!b) return false;
    b.services.filter((s) => s.groupCode === 'LAB' && !s.isSystem).forEach((s) => {
      const n = s.name.toLowerCase(), c = s.code.toLowerCase();
      const panel = SEED.panels.find((pn) => pn[5].some((pt) => like(n, pt) || like(c, pt)));
      if (!panel) return;
      db.testParams[s.id] = items(db, panel);
      db.tube[s.id] = [s.sampleTypeCode || panel[2], s.containerCode || panel[3]];
    });
    db.linked = true; return true;
  }
  function like(text, pattern) { const re = new RegExp('^' + pattern.split('%').map((x) => x.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join('.*') + '$'); return re.test(text); }
  function items(db, panel) {
    let h = null; const out = [];
    panel[4].forEach((x) => { if (x.startsWith('#')) { h = x.slice(1); return; } const p = db.params.find((y) => y.code === x); out.push({ parameterId: p.id, heading: h, isMandatory: true }); h = null; });
    // A heading applies to the parameter right after it only (later rows repeat nothing).
    return out;
  }
  const save = (db) => store.set(KEY, db);
  const next = (db, k) => (db.seq[k] = (db.seq[k] || 0) + 1);
  const billing = () => store.get('hmis.mock.billing', null);
  const opd = () => store.get('hmis.mock.opd', null);
  const clean = (v, max) => { const t = String(v ?? '').trim(); return t ? t.slice(0, max) : null; };
  const pname = (p) => [p.firstName, p.middleName, p.lastName].filter(Boolean).join(' ');
  const patient = (uhid) => offline.patients().find((p) => p.uhid === uhid) || {};
  function err(status, message, field) { const e = new Error(message); e.status = status; if (field) e.errors = { [field]: [message] }; throw e; }
  const pad = (n, w) => String(n).padStart(w || 2, '0');
  const localDay = (iso) => { const d = new Date(iso); return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`; };
  const daysAgo = (iso, n) => Date.now() - new Date(iso).getTime() <= n * 86400000;
  // Sample type and tube are kept here: billing-offline.js rewrites its own store after calling createForBill.
  const svc = (id) => { const s = Object.assign({}, (billing() || { services: [] }).services.find((x) => x.id === id) || {}); const t = (store.get(KEY, {}).tube || {})[id]; if (t) { s.sampleTypeCode = t[0]; s.containerCode = t[1]; } return s; };
  const section = (id) => ((billing() || { types: [] }).types || []).find((t) => t.id === id) || null;

  function orderDto(db, o) {
    const p = patient(o.uhid), s = svc(o.serviceId), sm = o.sampleId ? db.samples.find((x) => x.id === o.sampleId) : null;
    const b = (billing() || { bills: [] }).bills.find((x) => x.id === o.billId) || {};
    const od = opd(), d = od && o.doctorId ? od.doctors.find((x) => x.id === o.doctorId) : null;
    const res = db.results.filter((r) => r.labOrderId === o.id);
    const sec = section(s.serviceTypeId);
    return Object.assign({}, o, { billNo: b.billNo, patientName: pname(p), gender: p.gender, dob: p.dob, mobile: p.mobile, isVip: !!p.isVip,
      serviceCode: s.code, sectionId: s.serviceTypeId || null, sectionName: sec ? sec.name : null, sampleTypeCode: s.sampleTypeCode || null, containerCode: s.containerCode || null,
      doctorName: d ? d.name : null, sampleNo: sm ? sm.sampleNo : null, sampleStatus: sm ? sm.status : null, collectedAt: sm ? sm.collectedAt : null, collectedBy: sm ? sm.collectedBy : null,
      receivedAt: sm ? sm.receivedAt : null, tatReportMin: s.tatReportMin || null,
      abnormalCount: res.filter((r) => r.flag).length, criticalCount: res.filter((r) => r.flag === 'LL' || r.flag === 'HH').length });
  }
  function sampleDto(db, sm) {
    const p = patient(sm.uhid);
    return Object.assign({}, sm, { patientName: pname(p), gender: p.gender, dob: p.dob, tests: db.orders.filter((o) => o.sampleId === sm.id && o.status !== 'CANCELLED').map((o) => o.serviceName) });
  }

  /* ---------------- ranges and flags */
  function pickRange(p, gender, ageDays) {
    const sex = gender === 'M' || gender === 'F' ? gender : 'A', age = ageDays ?? 365 * 30;
    return p.ranges.filter((r) => (r.sex === sex || r.sex === 'A') && age >= r.ageFromDays && age <= r.ageToDays)
      .sort((a, b) => ((a.sex === 'A') - (b.sex === 'A')) || ((a.ageToDays - a.ageFromDays) - (b.ageToDays - b.ageFromDays)))[0] || null;
  }
  const fmt = (v, d) => Number(v).toFixed(Math.max(0, Math.min(4, d || 0)));
  function refText(r, p) {
    if (p.resultType === 'OPTION' || p.resultType === 'TEXT') return p.normalText || null;
    if (!r) return null;
    if (r.rangeText) return r.rangeText;
    if (r.low != null && r.high != null) return `${fmt(r.low, p.decimals)} - ${fmt(r.high, p.decimals)}`;
    if (r.low != null) return `${fmt(r.low, p.decimals)} or more`;
    if (r.high != null) return `up to ${fmt(r.high, p.decimals)}`;
    return null;
  }
  const num = (v) => { const m = String(v).trim().replace(/^[<>=\s]+/, '').replace(/,/g, ''); return m !== '' && !isNaN(Number(m)) ? Number(m) : null; };

  // Same as HMIS.lab.flagFor (lab.js is not loaded on every page).
  function flagFor(l, v) {
    if (l.resultType === 'NUMERIC') {
      const n = num(v); if (n == null) return null;
      if (l.criticalLow != null && n < l.criticalLow) return 'LL';
      if (l.criticalHigh != null && n > l.criticalHigh) return 'HH';
      if (l.low != null && n < l.low) return 'L';
      if (l.high != null && n > l.high) return 'H';
      return null;
    }
    if (l.resultType === 'OPTION' && l.normalText && String(v).trim().toLowerCase() !== l.normalText.trim().toLowerCase()) return 'A';
    return null;
  }

  function sheet(db, sampleId, onlyOrderId) {
    const sm = db.samples.find((x) => x.id === sampleId); if (!sm) err(404, 'Sample not found');
    const p = patient(sm.uhid);
    const ageDays = p.dob ? Math.round((new Date(sm.collectedAt) - new Date(p.dob + 'T00:00:00')) / 86400000) : null;
    const orders = db.orders.filter((o) => o.sampleId === sampleId && o.status !== 'CANCELLED' && (!onlyOrderId || o.id === onlyOrderId)).sort((a, b) => a.billLineNo - b.billLineNo);
    const out = { sample: sampleDto(db, sm), doctorName: null, tests: [] };
    orders.forEach((o) => {
      const od = orderDto(db, o); out.doctorName = out.doctorName || od.doctorName;
      const defs = (db.testParams[o.serviceId] || []);
      const lines = defs.map((d, i) => {
        const pr = db.params.find((x) => x.id === d.parameterId), r = pickRange(pr, p.gender, ageDays);
        const st = db.results.find((x) => x.labOrderId === o.id && x.parameterId === pr.id);
        const prev = db.results.filter((x) => x.parameterId === pr.id && x.labOrderId !== o.id).map((x) => ({ x, o: db.orders.find((y) => y.id === x.labOrderId) }))
          .filter(({ o: y }) => y && y.uhid === o.uhid && y.status === 'VERIFIED' && y.verifiedAt < (sm.collectedAt || '')).sort((a, b) => String(b.o.verifiedAt).localeCompare(String(a.o.verifiedAt)))[0];
        return { parameterId: pr.id, code: pr.code, name: pr.name, unit: pr.unit, resultType: pr.resultType, decimals: pr.decimals, options: pr.options, normalText: pr.normalText, method: pr.method,
          heading: d.heading, isMandatory: d.isMandatory !== false, sortOrder: (i + 1) * 10, low: r ? r.low : null, high: r ? r.high : null, criticalLow: r ? r.criticalLow : null, criticalHigh: r ? r.criticalHigh : null,
          refText: st ? st.refText : refText(r, pr), value: st ? st.valueText : null, flag: st ? st.flag : null, previousValue: prev ? prev.x.valueText : null, previousAt: prev ? prev.o.verifiedAt : null };
      });
      // A heading also covers the rows after it until the next heading (as printed).
      let h = null; lines.forEach((l) => { if (l.heading) h = l.heading; else l.heading = h; });
      out.tests.push({ order: od, lines });
    });
    return out;
  }

  offline.handlers.push(async ({ method, parts, q, body, who }) => {
    if (parts[1] !== 'lab') return offline.PASS;
    // The lab tests are billing services: make sure the billing test data exists first.
    if (!billing()) await H.api.get('/api/billing/services').catch(() => null);
    const db = load();
    body = body || {};
    const p2 = parts[2], p3 = parts[3];

    if (p2 === 'collection') {
      const day = q.get('date') || H.today(), t = (q.get('q') || '').trim().toLowerCase();
      return db.orders.filter((o) => o.status !== 'CANCELLED' && ((o.status === 'ORDERED' && daysAgo(o.orderedAt, 7)) || localDay(o.orderedAt) === day))
        .map((o) => orderDto(db, o)).filter((o) => !t || o.uhid.toLowerCase() === t || String(o.mobile || '') === t || String(o.billNo || '').toLowerCase() === t || o.patientName.toLowerCase().includes(t))
        .sort((a, b) => ((a.status === 'ORDERED' ? 0 : 1) - (b.status === 'ORDERED' ? 0 : 1)) || ((a.priority === 'URGENT' ? 0 : 1) - (b.priority === 'URGENT' ? 0 : 1)) || String(a.orderedAt).localeCompare(String(b.orderedAt)));
    }
    if (p2 === 'collect') {
      const ids = [...new Set(body.labOrderIds || [])];
      if (!ids.length) err(400, 'Tick the tests to collect', 'labOrderIds');
      const orders = ids.map((id) => db.orders.find((o) => o.id === Number(id)));
      if (orders.some((o) => !o)) err(404, 'One of the tests is not in the list any more');
      if (new Set(orders.map((o) => o.uhid)).size > 1) err(400, 'Collect one patient at a time', 'labOrderIds');
      const doneOne = orders.find((o) => o.status !== 'ORDERED'); if (doneOne) err(409, `${doneOne.serviceName} is already ${doneOne.status.toLowerCase()}. Refresh the list.`);
      const groups = {};
      orders.forEach((o) => { const s = svc(o.serviceId); const k = (s.sampleTypeCode || '') + '|' + (s.containerCode || ''); (groups[k] = groups[k] || []).push(o); });
      const t = H.today().replace(/-/g, '').slice(2);
      const out = Object.entries(groups).map(([k, list]) => {
        db.counters[t] = (db.counters[t] || 0) + 1;
        const [st, ct] = k.split('|');
        const sm = { id: next(db, 'sample'), sampleNo: t + pad(db.counters[t], 4), uhid: orders[0].uhid, sampleTypeCode: st || null, containerCode: ct || null,
          priority: list.some((o) => o.priority === 'URGENT') ? 'URGENT' : 'ROUTINE', status: 'COLLECTED', collectedAt: new Date().toISOString(), collectedBy: who, receivedAt: null, rejectReason: null };
        db.samples.push(sm);
        list.forEach((o) => { o.status = 'COLLECTED'; o.sampleId = sm.id; });
        return sm;
      });
      save(db);
      return out.map((sm) => sampleDto(db, sm));
    }
    if (p2 === 'samples') {
      if (p3 === 'one') {
        const sm = q.get('id') ? db.samples.find((x) => x.id === Number(q.get('id'))) : db.samples.find((x) => x.sampleNo === q.get('no'));
        if (!sm) err(404, `No sample ${q.get('no') || ''}`);
        return sampleDto(db, sm);
      }
      if (p3 === 'receive') {
        const sm = db.samples.find((x) => x.sampleNo === String(q.get('no') || '').trim()); if (!sm) err(404, `No sample ${q.get('no')}`);
        if (sm.status === 'REJECTED') err(409, `Sample ${sm.sampleNo} was rejected. Collect a new sample.`);
        if (sm.status === 'COLLECTED') { Object.assign(sm, { status: 'RECEIVED', receivedAt: new Date().toISOString(), receivedBy: who }); db.orders.filter((o) => o.sampleId === sm.id && o.status === 'COLLECTED').forEach((o) => { o.status = 'RECEIVED'; }); save(db); }
        return sampleDto(db, sm);
      }
      if (p3 === 'reject') {
        const sm = db.samples.find((x) => x.id === Number(q.get('id'))); if (!sm) err(404, 'Sample not found');
        const why = clean(body.reason, 200); if (!why || why.length < 3) err(400, 'Give the reason for rejecting the sample', 'reason');
        if (sm.status === 'REJECTED') err(409, 'This sample is already rejected');
        if (db.orders.some((o) => o.sampleId === sm.id && ['RESULTED', 'VERIFIED'].includes(o.status))) err(409, 'Results are already entered on this sample. Remove them first.');
        Object.assign(sm, { status: 'REJECTED', rejectReason: why });
        db.orders.filter((o) => o.sampleId === sm.id && ['COLLECTED', 'RECEIVED'].includes(o.status)).forEach((o) => { o.status = 'ORDERED'; o.sampleId = null; });
        save(db); return sampleDto(db, sm);
      }
    }
    if (p2 === 'worklist') {
      const day = q.get('date') || H.today(), sec = Number(q.get('sectionId')) || null, t = (q.get('q') || '').trim().toLowerCase();
      return db.orders.filter((o) => o.sampleId && ((['COLLECTED', 'RECEIVED', 'RESULTED'].includes(o.status)) || (o.status === 'VERIFIED' && localDay(o.verifiedAt) === day)))
        .map((o) => orderDto(db, o)).filter((o) => (!sec || o.sectionId === sec) && (!t || o.sampleNo === t || o.uhid.toLowerCase() === t || o.patientName.toLowerCase().includes(t)))
        .sort((a, b) => ((a.priority === 'URGENT' ? 0 : 1) - (b.priority === 'URGENT' ? 0 : 1)) || String(a.collectedAt).localeCompare(String(b.collectedAt)));
    }
    if (p2 === 'sheet') return sheet(db, Number(q.get('sampleId')));
    if (p2 === 'report') {
      const o = db.orders.find((x) => x.id === Number(q.get('labOrderId')));
      if (!o || !o.sampleId) err(404, 'Lab report not found');
      if (!['RESULTED', 'VERIFIED'].includes(o.status)) err(409, `The ${o.serviceName} report is not ready yet`);
      return sheet(db, o.sampleId, o.id);
    }
    if (p2 === 'results' && p3 === 'unverify') {
      const o = db.orders.find((x) => x.id === Number(q.get('labOrderId'))); if (!o) err(404, 'Lab test not found');
      const why = clean(body.reason, 200); if (!why || why.length < 3) err(400, 'Give the reason for changing a verified report', 'reason');
      if (o.status !== 'VERIFIED') err(409, `${o.serviceName} is not verified`);
      Object.assign(o, { status: 'RESULTED', verifiedAt: null, verifiedBy: null }); save(db);
      return sheet(db, o.sampleId);
    }
    if (p2 === 'results') {
      const o = db.orders.find((x) => x.id === Number(q.get('labOrderId'))); if (!o) err(404, 'Lab test not found');
      if (o.status === 'VERIFIED') err(409, `${o.serviceName} is verified. Un-verify it first to change a result.`);
      if (['ORDERED', 'CANCELLED'].includes(o.status) || !o.sampleId) err(409, `${o.serviceName} has no sample collected`);
      const verify = body.verify === true;
      if (verify && !H.auth.can('lab.verify')) err(409, 'Your role cannot verify lab reports');
      const t = sheet(db, o.sampleId, o.id).tests[0];
      const errors = {};
      (body.values || []).forEach((v) => {
        const l = t.lines.find((x) => x.parameterId === Number(v.parameterId)); if (!l) err(400, 'One of the values is not a parameter of this test', 'values');
        const value = clean(v.value, 1000);
        db.results = db.results.filter((r) => !(r.labOrderId === o.id && r.parameterId === l.parameterId));
        if (value == null) { l.value = null; return; }
        if (l.resultType === 'NUMERIC' && num(value) == null) { errors['p' + l.parameterId] = [`${l.name}: enter a number`]; return; }
        if (l.resultType === 'OPTION' && l.options && !l.options.split('|').some((x) => x.trim().toLowerCase() === value.toLowerCase())) { errors['p' + l.parameterId] = [`${l.name}: choose from the list`]; return; }
        const flag = flagFor(l, value);
        db.results.push({ labOrderId: o.id, parameterId: l.parameterId, sortOrder: l.sortOrder, heading: l.heading, valueText: value, valueNum: num(value), flag, unit: l.unit, refText: l.refText });
        l.value = value;
      });
      if (Object.keys(errors).length) { const e = new Error(Object.values(errors)[0][0]); e.status = 400; e.errors = errors; throw e; }
      o.comment = clean(body.comment, 1000);
      const any = t.lines.some((l) => l.value != null) || !!o.comment;
      if (verify) {
        if (!any) err(400, 'Enter the results before verifying', 'values');
        const missing = t.lines.filter((l) => l.isMandatory && l.value == null).map((l) => l.name);
        if (missing.length) err(400, 'Fill in before verifying: ' + missing.slice(0, 6).join(', ') + (missing.length > 6 ? ' …' : ''), 'values');
      }
      const now = new Date().toISOString();
      if (any) Object.assign(o, { status: 'RESULTED', resultedAt: now, resultedBy: who }); else if (o.status === 'RESULTED') o.status = 'RECEIVED';
      if (verify) Object.assign(o, { status: 'VERIFIED', verifiedAt: now, verifiedBy: who });
      if (o.status === 'COLLECTED') o.status = 'RECEIVED';
      const sm = db.samples.find((x) => x.id === o.sampleId); if (sm.status === 'COLLECTED') Object.assign(sm, { status: 'RECEIVED', receivedAt: now, receivedBy: who });
      save(db);
      return sheet(db, o.sampleId);
    }
    if (p2 === 'patient-results') {
      const u = (q.get('uhid') || '').toUpperCase();
      return db.orders.filter((o) => o.uhid.toUpperCase() === u && ['RESULTED', 'VERIFIED'].includes(o.status)).map((o) => {
        const sm = db.samples.find((x) => x.id === o.sampleId) || {};
        return { labOrderId: o.id, encounterOrderId: o.encounterOrderId, serviceName: o.serviceName, status: o.status, sampleNo: sm.sampleNo, collectedAt: sm.collectedAt, verifiedAt: o.verifiedAt,
          verifiedBy: o.verifiedBy, comment: o.comment, lines: db.results.filter((r) => r.labOrderId === o.id).sort((a, b) => a.sortOrder - b.sortOrder).map((r) => {
            const pr = db.params.find((x) => x.id === r.parameterId); return { parameterId: r.parameterId, code: pr.code, name: pr.name, resultType: pr.resultType, heading: r.heading, value: r.valueText, flag: r.flag, unit: r.unit, refText: r.refText };
          }) };
      }).sort((a, b) => String(b.collectedAt).localeCompare(String(a.collectedAt)));
    }
    if (p2 === 'sections') return ((billing() || { types: [] }).types || []).filter((t) => t.groupCode === 'LAB' && t.active).map((t) => ({ id: t.id, name: t.name }));
    if (p2 === 'panels') return SEED.panels.map((pn) => ({ code: pn[0], name: pn[1], sampleTypeCode: pn[2], containerCode: pn[3],
      items: items(db, pn).map((it) => { const pr = db.params.find((x) => x.id === it.parameterId); return Object.assign({ code: pr.code, name: pr.name, unit: pr.unit, resultType: pr.resultType }, it); }) }));
    if (p2 === 'parameters') {
      const withCount = (x) => Object.assign({}, x, { testCount: Object.values(db.testParams).filter((l) => l.some((i) => i.parameterId === x.id)).length });
      if (method === 'GET') {
        const t = (q.get('q') || '').toLowerCase(), all = q.get('all') === '1';
        return db.params.filter((x) => (all || x.active) && (!t || x.name.toLowerCase().includes(t) || x.code.toLowerCase().startsWith(t))).map(withCount);
      }
      const id = method === 'PUT' ? Number(q.get('id')) : null;
      const name = clean(body.name, 120); if (!name) err(400, 'Enter the parameter name', 'name');
      const type = String(body.resultType || 'NUMERIC').toUpperCase();
      if (type === 'OPTION' && String(body.options || '').split('|').filter(Boolean).length < 2) err(400, 'Give at least two choices, separated by |', 'options');
      if (db.params.some((x) => x.name.toLowerCase() === name.toLowerCase() && x.id !== id)) err(400, `There is already a parameter called '${name}'`, 'name');
      (body.ranges || []).forEach((r, i) => { if (r.low != null && r.high != null && r.high < r.low) err(400, `Range ${i + 1}: high is below low`, 'ranges'); });
      let pr = id ? db.params.find((x) => x.id === id) : null;
      if (id && !pr) err(404, 'Parameter not found');
      if (!pr) { const n = next(db, 'prm'); pr = { id: next(db, 'param'), code: 'PRM' + pad(n, 4) }; db.params.push(pr); }
      Object.assign(pr, { name, shortName: clean(body.shortName, 30), unit: clean(body.unit, 30), resultType: type, decimals: Number(body.decimals) || 0, options: type === 'OPTION' ? clean(body.options, 400) : null,
        normalText: clean(body.normalText, 100), method: clean(body.method, 100), active: body.active !== false,
        ranges: (body.ranges || []).map((r) => Object.assign({ id: next(db, 'range') }, r)) });
      save(db); return withCount(pr);
    }
    if (p2 === 'tests') {
      const b = billing() || { services: [], types: [] };
      const dto = (s) => { const sec = section(s.serviceTypeId); return { serviceId: s.id, code: s.code, name: s.name, sectionId: s.serviceTypeId || null, sectionName: sec ? sec.name : null,
        sampleTypeCode: (db.tube[s.id] || [s.sampleTypeCode])[0] || null, containerCode: (db.tube[s.id] || [0, s.containerCode])[1] || null, active: s.active, parameterCount: (db.testParams[s.id] || []).length }; };
      if (method === 'GET' && !p3) { const t = (q.get('q') || '').toLowerCase(); return b.services.filter((s) => s.groupCode === 'LAB' && !s.isSystem && (!t || s.name.toLowerCase().includes(t))).map(dto); }
      const s = b.services.find((x) => x.id === Number(q.get('serviceId')) && x.groupCode === 'LAB'); if (!s) err(404, 'Lab test not found');
      if (method === 'PUT') {
        const ps = body.parameters || [];
        if (new Set(ps.map((x) => x.parameterId)).size !== ps.length) err(400, 'A parameter is listed twice', 'parameters');
        db.tube[s.id] = [body.sampleTypeCode || null, body.containerCode || null];
        db.testParams[s.id] = ps.map((x) => ({ parameterId: Number(x.parameterId), heading: clean(x.heading, 80), isMandatory: x.isMandatory !== false }));
        save(db);
      }
      const out = dto(s);
      out.parameters = (db.testParams[s.id] || []).map((x, i) => { const pr = db.params.find((y) => y.id === x.parameterId); return { parameterId: pr.id, code: pr.code, name: pr.name, unit: pr.unit, resultType: pr.resultType, sortOrder: (i + 1) * 10, heading: x.heading, isMandatory: x.isMandatory }; });
      return out;
    }
    err(404, 'Not found');
  });

  H.labOffline = {
    createForBill(bill, who) {
      const db = load();
      const enc = H.emrOffline ? (id) => H.emrOffline.order(id) : () => null;
      bill.lines.forEach((l, i) => {
        if (l.groupCode !== 'LAB') return;
        const eo = l.orderId ? enc(l.orderId) : null;
        db.orders.push({ id: next(db, 'order'), uhid: bill.uhid, billId: bill.id, billLineNo: i + 1, serviceId: l.serviceId, serviceName: l.serviceName, encounterOrderId: l.orderId || null,
          doctorId: l.doctorId || (eo ? eo.doctorId : null) || bill.referringDoctorId || null, priority: eo ? eo.priority : 'ROUTINE', status: 'ORDERED', sampleId: null,
          orderedAt: new Date().toISOString(), resultedAt: null, resultedBy: null, verifiedAt: null, verifiedBy: null, comment: null });
      });
      save(db);
    },
    cancelForBill(billId, who) {
      const db = load();
      db.orders.filter((o) => o.billId === billId && !['VERIFIED', 'CANCELLED'].includes(o.status)).forEach((o) => Object.assign(o, { status: 'CANCELLED', cancelReason: 'Bill cancelled', cancelledBy: who }));
      save(db);
    }
  };
})();
