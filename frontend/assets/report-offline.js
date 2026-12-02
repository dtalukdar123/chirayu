/*
 * Offline test mode for Studio reports: the same data views as Framework/ReportSources.cs, built from this
 * browser's test data, and the same rules for designing and running reports (Framework/ReportService.cs).
 * Load after hmis.js, fx.js and fx-offline.js. Does nothing when a server is configured.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  if (!H || !H.config.offline) return;
  const { store, offline } = H;
  const FX = H.fx;
  const KEY = 'hmis.mock.fx';
  const MAX_ROWS = 10000;
  const AGGS = ['sum', 'count', 'avg', 'min', 'max'];
  const OPS = ['eq', 'ne', 'in', 'notIn', 'contains', 'startsWith', 'gt', 'ge', 'lt', 'le', 'between', 'empty', 'notEmpty'];
  const BUCKETS = ['day', 'month', 'year', 'fy', 'weekday', 'hour'];
  const TOTALS = ['none', 'sum', 'avg', 'count', 'min', 'max'];

  const load = () => Object.assign({ reports: [], seq: {} }, store.get(KEY, {}));
  const save = (db) => store.set(KEY, Object.assign(store.get(KEY, {}), { reports: db.reports, seq: db.seq }));
  function err(status, message, field) { const e = new Error(message); e.status = status; if (field) e.errors = { [field]: [message] }; throw e; }
  function many(errs) { const k = Object.keys(errs); if (!k.length) return; const e = new Error(k.length === 1 ? errs[k[0]][0] : 'Some fields need attention'); e.status = 400; e.errors = errs; throw e; }
  const clean = (v, max) => { const t = String(v ?? '').trim(); return t ? t.slice(0, max) : null; };
  const roles = (s) => (s && s.user.roles) || [];
  const isAdmin = (s) => roles(s).includes('ADMIN');
  const mayUse = (allowed, s) => !allowed || !allowed.length || isAdmin(s) || allowed.some((r) => roles(s).includes(r));
  const perms = (s) => (s && s.user.permissions) || [];
  const local = (iso) => { if (!iso) return null; const d = new Date(new Date(iso).getTime() + 330 * 60000); return d.toISOString().slice(0, 16); };
  const lk = (type, code) => { if (!code) return null; const l = (offline.lookups()[type] || []).find((x) => x.code === code); return l ? l.name : code; };
  const nm = (p) => p ? [p.firstName, p.middleName, p.lastName].filter(Boolean).join(' ') : null;
  const ageOf = (dob) => { const a = H.ageFrom(dob); return a ? a.years : null; };

  const T = (key, label, pick, options) => ({ key, label, type: 'text', pick: pick || null, options: options || null });
  const N = (key, label) => ({ key, label, type: 'number' });
  const M = (key, label) => ({ key, label, type: 'money' });
  const D = (key, label) => ({ key, label, type: 'date' });
  const DT = (key, label) => ({ key, label, type: 'datetime' });
  const BILL_PERMS = ['bill.create', 'bill.cancel', 'bill.discount.approve', 'masters.billing'];
  const OPD_PERMS = ['opd.book', 'opd.queue', 'opd.masters'];

  const opd = () => store.get('hmis.mock.opd', { visits: [], appts: [], doctors: [], departments: [] });
  const bill = () => store.get('hmis.mock.billing', { bills: [], services: [], payers: [], tariffs: [], types: [] });
  const patientOf = (uhid) => offline.patients().find((p) => p.uhid === uhid);
  const doctorName = (o, id) => (o.doctors.find((d) => d.id === id) || {}).name || null;
  const depName = (o, id) => (o.departments.find((d) => d.id === id) || {}).name || null;
  const payerName = (b, x) => { const p = (b.payers || []).find((y) => y.id === x.payerId); return p ? p.name : x.schemeCode ? lk('GOV_SCHEME', x.schemeCode) : 'Self-paying'; };
  const VT = { NEW: 'New', FOLLOWUP: 'Follow-up', FREE_FOLLOWUP: 'Free follow-up' };

  const SOURCES = [
    { key: 'patients', name: 'Patients registered', description: 'Every registered patient with contact and registration details.', perms: ['patient.view'], dateKey: 'registeredOn',
      columns: [T('uhid', 'UHID'), T('patientName', 'Patient'), T('gender', 'Gender', 'lookup:GENDER'), D('dob', 'Date of birth'), N('ageYears', 'Age (years)'), T('mobile', 'Mobile'),
        T('address', 'Address (house, street)'), T('locality', 'Locality'), T('city', 'City'), T('district', 'District'), T('pin', 'PIN code'), T('state', 'State', 'lookup:STATE'),
        T('payerType', 'Who pays', 'lookup:PAYER_TYPE'), T('payerName', 'Company / insurer', 'payer'), T('nationality', 'Nationality', 'lookup:NATIONALITY'), T('referralSource', 'How they heard of us', 'lookup:REF_SOURCE'),
        T('vip', 'VIP', null, ['Yes', 'No']), D('registeredOn', 'Registered on'), DT('registeredAt', 'Registered at'), T('registeredBy', 'Registered by')],
      rows: () => offline.patients().filter((p) => !p.mergedInto).map((p) => ({ uhid: p.uhid, patientName: nm(p), gender: lk('GENDER', p.gender), dob: p.dob, ageYears: ageOf(p.dob), mobile: p.mobile,
        address: p.address && p.address.line1, locality: p.address && p.address.locality, city: p.address && p.address.city, district: p.address && p.address.district,
        pin: p.address && p.address.pin, state: lk('STATE', p.address && (p.address.stateCode || p.address.state)),
        payerType: lk('PAYER_TYPE', p.payer && p.payer.type), payerName: p.payer && p.payer.payerName || null, nationality: lk('NATIONALITY', p.nationality), referralSource: lk('REF_SOURCE', p.referralSource),
        vip: p.isVip ? 'Yes' : 'No', registeredOn: (local(p.registeredAt) || '').slice(0, 10), registeredAt: local(p.registeredAt), registeredBy: p.registeredBy })) },
    { key: 'opd_visits', name: 'OPD visits', description: 'Each out-patient visit: token, doctor, visit type, status and billing.', perms: OPD_PERMS, dateKey: 'visitDate',
      columns: [T('visitNo', 'Visit no.'), D('visitDate', 'Visit date'), N('tokenNo', 'Token'), T('uhid', 'UHID'), T('patientName', 'Patient'), T('gender', 'Gender', 'lookup:GENDER'),
        T('doctor', 'Doctor', 'doctor'), T('department', 'Department', 'department'), T('visitType', 'Visit type', null, ['New', 'Follow-up', 'Free follow-up']),
        T('status', 'Status', null, ['Waiting', 'Called', 'In consultation', 'Completed', 'Cancelled']), T('billStatus', 'Billing', null, ['Not billed', 'Billed', 'Free']),
        M('fee', 'Fee'), DT('arrivedAt', 'Arrived at'), N('waitMinutes', 'Wait (minutes)'), T('arrival', 'Came by', null, ['Walk-in', 'Appointment']), T('createdBy', 'Token issued by')],
      rows: () => { const o = opd(); return o.visits.map((v) => { const p = patientOf(v.uhid);
        return { visitNo: v.visitNo, visitDate: v.visitDate, tokenNo: v.tokenNo, uhid: v.uhid, patientName: nm(p), gender: p ? lk('GENDER', p.gender) : null, doctor: doctorName(o, v.doctorId),
          department: depName(o, v.departmentId), visitType: VT[v.visitType] || v.visitType,
          status: { WAITING: 'Waiting', CALLED: 'Called', IN_CONSULT: 'In consultation', COMPLETED: 'Completed' }[v.status] || 'Cancelled',
          billStatus: { UNBILLED: 'Not billed', BILLED: 'Billed' }[v.billStatus] || 'Free', fee: v.fee, arrivedAt: local(v.arrivedAt),
          waitMinutes: v.startedAt ? Math.round((new Date(v.startedAt) - new Date(v.arrivedAt)) / 60000) : null, arrival: v.appointmentId ? 'Appointment' : 'Walk-in', createdBy: v.createdBy }; }); } },
    { key: 'appointments', name: 'Appointments', description: 'Appointments booked, with the doctor, source and outcome.', perms: OPD_PERMS, dateKey: 'apptDate',
      columns: [D('apptDate', 'Date'), T('apptTime', 'Time'), T('doctor', 'Doctor', 'doctor'), T('department', 'Department', 'department'), T('uhid', 'UHID'), T('patientName', 'Patient'),
        T('mobile', 'Mobile'), T('source', 'Booked through', null, ['Front desk', 'Phone', 'Online', 'Referral']), T('status', 'Status', null, ['Booked', 'Arrived', 'Cancelled', 'No-show']),
        T('bookedBy', 'Booked by')],
      rows: () => { const o = opd(); return o.appts.map((a) => { const p = a.uhid ? patientOf(a.uhid) : null; const d = o.doctors.find((x) => x.id === a.doctorId) || {};
        return { apptDate: a.date, apptTime: a.startTime, doctor: d.name || null, department: depName(o, d.departmentId), uhid: a.uhid || '', patientName: p ? nm(p) : a.provisionalName,
          mobile: p ? p.mobile : a.provisionalMobile, source: { DESK: 'Front desk', PHONE: 'Phone', ONLINE: 'Online' }[a.source] || 'Referral',
          status: { BOOKED: 'Booked', ARRIVED: 'Arrived', CANCELLED: 'Cancelled' }[a.status] || 'No-show', bookedBy: a.createdBy }; }); } },
    { key: 'op_bills', name: 'OP bills', description: 'OP bills with amounts, payer, collection and dues.', perms: BILL_PERMS, dateKey: 'billDate',
      columns: [T('billNo', 'Bill no.'), D('billDate', 'Bill date'), DT('billedAt', 'Billed at'), T('uhid', 'UHID'), T('patientName', 'Patient'), T('payer', 'Payer', 'payer'), T('tariff', 'Tariff'),
        M('gross', 'Gross'), M('discount', 'Discount'), M('tax', 'GST'), M('net', 'Net'), M('paid', 'Paid'), M('credit', 'Credit to payer'), M('due', 'Due from patient'),
        T('discountReason', 'Discount reason'), T('status', 'Status', null, ['Final', 'Cancelled']), T('billedBy', 'Billed by')],
      rows: () => { const b = bill(); return b.bills.map((x) => ({ billNo: x.billNo, billDate: (local(x.billDate) || '').slice(0, 10), billedAt: local(x.billDate), uhid: x.uhid, patientName: nm(patientOf(x.uhid)),
        payer: payerName(b, x), tariff: ((b.tariffs || []).find((t) => t.id === x.tariffId) || {}).name || 'Hospital price', gross: x.grossAmount, discount: x.discountAmount, tax: x.taxAmount,
        net: x.netAmount, paid: x.paidAmount, credit: x.creditAmount, due: x.dueAmount, discountReason: x.discountReason, status: x.status === 'FINAL' ? 'Final' : 'Cancelled', billedBy: x.createdBy })); } },
    { key: 'op_bill_lines', name: 'Billed services', description: 'Each service on OP bills: group, doctor, quantity and amounts.', perms: BILL_PERMS, dateKey: 'billDate',
      columns: [T('billNo', 'Bill no.'), D('billDate', 'Bill date'), T('uhid', 'UHID'), T('patientName', 'Patient'), T('serviceCode', 'Service code'), T('serviceName', 'Service'),
        T('serviceGroup', 'Service group', 'lookup:SERVICE_GROUP'), T('serviceType', 'Service type'), T('doctor', 'Doctor', 'doctor'), T('department', 'Department', 'department'),
        N('qty', 'Qty'), M('unitPrice', 'Rate'), M('gross', 'Gross'), M('discount', 'Discount'), M('tax', 'GST'), M('net', 'Net'), T('payer', 'Payer', 'payer'),
        T('status', 'Status', null, ['Final', 'Cancelled']), T('billedBy', 'Billed by')],
      rows: () => { const b = bill(), o = opd(); return b.bills.flatMap((x) => x.lines.map((l) => { const s = b.services.find((y) => y.id === l.serviceId) || {}; const t = (b.types || []).find((y) => y.id === s.serviceTypeId);
        const d = l.doctorId ? o.doctors.find((y) => y.id === l.doctorId) : null;
        return { billNo: x.billNo, billDate: (local(x.billDate) || '').slice(0, 10), uhid: x.uhid, patientName: nm(patientOf(x.uhid)), serviceCode: l.serviceCode, serviceName: l.serviceName,
          serviceGroup: lk('SERVICE_GROUP', s.groupCode), serviceType: t ? t.name : null, doctor: d ? d.name : null, department: depName(o, d ? d.departmentId : s.departmentId),
          qty: l.qty, unitPrice: l.unitPrice, gross: l.grossAmount, discount: l.discountAmount, tax: l.taxAmount, net: l.netAmount, payer: payerName(b, x),
          status: x.status === 'FINAL' ? 'Final' : 'Cancelled', billedBy: x.createdBy }; })); } },
    { key: 'receipts', name: 'Receipts (collections)', description: 'Money received against OP bills, by mode and collector.', perms: BILL_PERMS, dateKey: 'receivedOn',
      columns: [T('receiptNo', 'Receipt no.'), D('receivedOn', 'Date'), DT('receivedAt', 'Received at'), T('billNo', 'Bill no.'), T('uhid', 'UHID'), T('patientName', 'Patient'),
        T('mode', 'Mode', null, ['Cash', 'Card', 'UPI', 'Cheque', 'Bank transfer']), M('amount', 'Amount'), T('reference', 'Reference'), T('receivedBy', 'Received by'), T('status', 'Status', null, ['Active', 'Cancelled'])],
      rows: () => bill().bills.flatMap((x) => (x.payments || []).map((r) => ({ receiptNo: r.receiptNo, receivedOn: (local(r.receivedAt) || '').slice(0, 10), receivedAt: local(r.receivedAt), billNo: x.billNo,
        uhid: x.uhid, patientName: nm(patientOf(x.uhid)), mode: { CASH: 'Cash', CARD: 'Card', UPI: 'UPI', CHEQUE: 'Cheque' }[r.mode] || 'Bank transfer', amount: r.amount, reference: r.reference,
        receivedBy: r.receivedBy, status: r.status === 'ACTIVE' ? 'Active' : 'Cancelled' }))) },
    { key: 'services', name: 'Service master', description: 'Services with prices, GST, groups and investigation set-up.', perms: ['bill.create', 'masters.billing', 'bill.cancel', 'bill.discount.approve'], dateKey: '',
      columns: [T('code', 'Code'), T('name', 'Service'), T('serviceGroup', 'Group', 'lookup:SERVICE_GROUP'), T('serviceType', 'Type'), T('department', 'Department', 'department'), M('price', 'Hospital price'),
        N('gstPercent', 'GST %'), T('sacCode', 'SAC'), T('performedAt', 'Performed', null, ['In-house', 'Sent out']), T('outsourceLab', 'Out-source lab'), T('sampleType', 'Sample', 'lookup:SAMPLE_TYPE'),
        N('tatMinutes', 'Turnaround (min)'), T('status', 'Status', null, ['Active', 'Inactive'])],
      rows: () => { const b = bill(), o = opd(); return b.services.map((s) => { const t = (b.types || []).find((y) => y.id === s.serviceTypeId);
        return { code: s.code, name: s.name, serviceGroup: lk('SERVICE_GROUP', s.groupCode), serviceType: t ? t.name : null, department: depName(o, s.departmentId), price: s.price, gstPercent: s.gstPercent,
          sacCode: s.sacCode, performedAt: s.performedAt === 'OUT' ? 'Sent out' : 'In-house', outsourceLab: s.outsourceLab || null, sampleType: lk('SAMPLE_TYPE', s.sampleTypeCode),
          tatMinutes: ['tatCollectMin', 'tatReceiveMin', 'tatReportMin', 'tatApproveMin'].reduce((a, k) => a + (Number(s[k]) || 0), 0), status: s.active ? 'Active' : 'Inactive' }; }); } }
  ];

  /** A designed form's records as a view ("form:F0001"), from its last published version. */
  function formSource(key) {
    const db = store.get(KEY, {});
    const code = key.slice(5);
    const f = (db.forms || []).find((x) => x.code === code);
    if (!f || !f.publishedVersion) err(400, `Form ${code} is not published`, 'source');
    const def = (db.versions || []).find((v) => v.formId === f.id && v.version === f.publishedVersion).definition;
    const cols = [T('recordNo', 'Record no.'), D('recordDate', 'Date'), DT('createdAt', 'Entered at'), T('createdBy', 'Entered by'), T('status', 'Status', null, ['Active', 'Cancelled']), T('uhid', 'UHID'), T('patientName', 'Patient')];
    const fields = [];
    FX.allFields(def).forEach((fd) => {
      if (cols.some((c) => c.key === fd.key)) return;
      let col = null;
      if (['text', 'textarea', 'mobile', 'email', 'time'].includes(fd.type)) col = T(fd.key, fd.label);
      else if (['number', 'calc'].includes(fd.type)) col = N(fd.key, fd.label);
      else if (fd.type === 'date') col = D(fd.key, fd.label);
      else if (fd.type === 'datetime') col = DT(fd.key, fd.label);
      else if (fd.type === 'yesno') col = T(fd.key, fd.label, null, ['Yes', 'No']);
      else if (['select', 'radio'].includes(fd.type)) col = fd.list ? T(fd.key, fd.label, 'lookup:' + fd.list) : T(fd.key, fd.label, null, (fd.options || []).map((o) => o.name));
      else if (['patient', 'doctor', 'department', 'employee'].includes(fd.type)) col = T(fd.key, fd.label, ['doctor', 'department'].includes(fd.type) ? fd.type : null);
      if (col) { cols.push(col); fields.push(fd); }
    });
    const src = { lookups: offline.lookups() };
    return {
      key, name: 'Form: ' + f.name, description: `Records entered on the form ${f.name}.`, perms: [], dateKey: 'recordDate', formRoles: f.entryRoles || [], columns: cols,
      rows: () => (db.records || []).filter((r) => r.formId === f.id).map((r) => {
        const o = { recordNo: r.recordNo, recordDate: (local(r.createdAt) || '').slice(0, 10), createdAt: local(r.createdAt), createdBy: r.createdBy,
          status: r.status === 'ACTIVE' ? 'Active' : 'Cancelled', uhid: r.patient ? r.patient.uhid : null, patientName: r.patient ? r.patient.name : null };
        fields.forEach((fd) => {
          const v = r.data[fd.key];
          if (['patient', 'doctor', 'department', 'employee'].includes(fd.type)) o[fd.key] = v ? v.name : null;
          else if (fd.type === 'yesno') o[fd.key] = v === true ? 'Yes' : 'No';
          else if (['select', 'radio'].includes(fd.type)) { const opt = FX.optionsOf(fd, src).find((x) => x.code === v); o[fd.key] = opt ? opt.name : (v || null); }
          else if (fd.type === 'datetime') o[fd.key] = v ? String(v).slice(0, 16) : null;
          else o[fd.key] = v === '' ? null : v ?? null;
        });
        return o;
      })
    };
  }
  const resolve = (key) => SOURCES.find((s) => s.key === key) || (/^form:F\d{4,8}$/.test(key || '') ? formSource(key) : err(400, 'Choose the data the report reads', 'source'));
  const canRead = (s, session) => isAdmin(session) || (s.key.startsWith('form:') ? mayUse(s.formRoles, session) : !s.perms.length || s.perms.some((p) => perms(session).includes(p)));
  const srcDto = (s) => ({ key: s.key, name: s.name, description: s.description, dateKey: s.dateKey, columns: s.columns });

  /* ------------------------------------------------------------------ checking a design */
  const isDate = (t) => t === 'date' || t === 'datetime';
  const isNumT = (t) => t === 'number' || t === 'money';
  const bucketType = (t, b) => ({ day: 'date', month: 'month', year: 'year', fy: 'text', weekday: 'weekday', hour: 'hour' })[b] || t;
  const bucketLabel = (l, b) => (b ? `${l} (${{ day: 'day', month: 'month', year: 'year', fy: 'financial year', weekday: 'weekday', hour: 'hour' }[b]})` : l);
  const aggLabel = (agg, l) => ({ count: 'Count of ', sum: 'Total ', avg: 'Average ', min: 'Lowest ', max: 'Highest ' }[agg] || '') + (agg && l !== l.toUpperCase() ? l.toLowerCase() : l);
  function check(d, s) {
    const e = {};
    const bad = (k, m) => { if (!e[k]) e[k] = [m]; };
    const col = (k) => s.columns.find((c) => c.key === k);
    const checkBucket = (field, sc, b) => {
      b = b ? String(b).toLowerCase() : null;
      if (!b) return null;
      if (!BUCKETS.includes(b) || !isDate(sc.type)) { bad(field, `${sc.label}: group by day, month or year works on dates only`); return null; }
      if (b === 'hour' && sc.type !== 'datetime') { bad(field, `${sc.label}: has no time, so it cannot be grouped by hour`); return null; }
      return b;
    };
    ['columns', 'filters', 'params', 'sort', 'groups'].forEach((k) => { d[k] = Array.isArray(d[k]) ? d[k] : []; });
    if (d.pivot && !(d.pivot.rows || []).length && !(d.pivot.values || []).length && !(d.pivot.column || {}).key) d.pivot = null;
    const pivot = !!d.pivot;
    if (!d.columns.length && !pivot) bad('columns', 'Choose at least one column');
    if (d.columns.length > 40) bad('columns', 'A report can show at most 40 columns');
    const seen = new Set();
    d.columns.forEach((c) => {
      const sc = col(c.key);
      if (!sc) { bad('columns', `Column ${c.key} is not in ${s.name}`); return; }
      c.agg = c.agg ? String(c.agg).toLowerCase() : null;
      if (c.agg && !AGGS.includes(c.agg)) bad('columns', `${sc.label}: unknown total`);
      if (['sum', 'avg'].includes(c.agg) && !isNumT(sc.type)) bad('columns', `${sc.label}: only numbers can be added up or averaged`);
      c.bucket = checkBucket('columns', sc, c.bucket);
      c.total = !c.total || c.total === 'auto' ? null : String(c.total).toLowerCase();
      const shown = c.agg === 'count' ? 'number' : bucketType(sc.type, c.bucket);
      if (c.total && !TOTALS.includes(c.total)) bad('columns', `${sc.label}: unknown subtotal`);
      if (['sum', 'avg'].includes(c.total) && !isNumT(shown)) bad('columns', `${sc.label}: only numbers can be added up or averaged in the subtotal`);
      const k = c.key + '|' + c.agg + '|' + c.bucket;
      if (seen.has(k)) bad('columns', `${sc.label} is listed twice`);
      seen.add(k);
      c.label = clean(c.label, 60);
      ['agg', 'label', 'bucket', 'total'].forEach((x) => { if (!c[x]) delete c[x]; });
    });
    d.filters.forEach((f) => {
      const sc = col(f.key);
      if (!sc) { bad('filters', `Filter column ${f.key} is not in ${s.name}`); return; }
      f.op = f.op || 'eq';
      if (f.values) f.values = f.values.map((v) => String(v ?? '').trim());
      if (f.values && f.op !== 'between') f.values = f.values.filter(Boolean);
      if (!OPS.includes(f.op)) bad('filters', `${sc.label}: unknown condition`);
      if (['contains', 'startsWith'].includes(f.op) && sc.type !== 'text') bad('filters', `${sc.label}: “${f.op === 'contains' ? 'contains' : 'starts with'}” works on text only`);
      if (f.op === 'between' && sc.type === 'text') bad('filters', `${sc.label}: “between” works on numbers and dates`);
      if (['in', 'notIn'].includes(f.op) && !(f.values && f.values.length)) bad('filters', `${sc.label}: pick at least one value`);
      if (f.op === 'between' && !(f.values || []).slice(0, 2).some(Boolean)) bad('filters', `${sc.label}: enter the from or the to value`);
      if (!['in', 'notIn', 'between', 'empty', 'notEmpty'].includes(f.op) && !String(f.value ?? '').trim()) bad('filters', `${sc.label}: enter the value`);
    });
    if (d.filters.length > 20) bad('filters', 'At most 20 filters');
    d.params.forEach((p) => {
      const sc = col(p.key);
      if (!sc) { bad('params', `Question column ${p.key} is not in ${s.name}`); return; }
      p.op = p.op === 'contains' ? 'contains' : p.op === 'between' ? 'between' : 'in';
      p.list = p.op === 'in' && p.list ? String(p.list).trim().toUpperCase() : undefined;
      if (p.list && !/^DL[0-9]{4,8}$/.test(p.list)) bad('params', `${sc.label}: choose a data list`);
      if (!p.list) delete p.list;
      if (p.op === 'contains' && sc.type !== 'text') bad('params', `${sc.label}: “contains” works on text only`);
      if (p.op === 'between' && sc.type === 'text') bad('params', `${sc.label}: “from – to” works on numbers and dates`);
      p.label = clean(p.label, 60);
    });
    if (d.params.length > 10) bad('params', 'At most 10 questions');
    if (new Set(d.params.map((p) => p.key)).size !== d.params.length) bad('params', 'A column is asked twice');
    d.sort.forEach((o) => { if (!d.columns.some((c) => c.key === o.key)) bad('sort', 'Sort only by columns the report shows'); });
    if (pivot) d.groups = [];
    if (d.groups.length > 3) bad('groups', 'Group by at most 3 levels');
    d.groups.forEach((g) => {
      const sc = col(g.key);
      if (!sc) { bad('groups', `Group column ${g.key} is not in ${s.name}`); return; }
      g.bucket = checkBucket('groups', sc, g.bucket); g.label = clean(g.label, 60);
      ['bucket', 'label', 'desc'].forEach((x) => { if (!g[x]) delete g[x]; });
    });
    if (new Set(d.groups.map((g) => g.key + '|' + g.bucket)).size !== d.groups.length) bad('groups', 'A column is grouped twice');
    if (!d.groups.length) delete d.groupDetail;
    if (pivot) {
      const p = d.pivot;
      p.rows = p.rows || []; p.values = p.values || []; p.column = p.column || {};
      if (!p.rows.length || p.rows.length > 3) bad('pivot', 'A pivot has 1 to 3 row headings');
      p.rows.forEach((r) => { const sc = col(r.key); if (!sc) { bad('pivot', `Row heading ${r.key} is not in ${s.name}`); return; } r.bucket = checkBucket('pivot', sc, r.bucket); r.label = clean(r.label, 60); });
      const cc = col(p.column.key);
      if (!cc) bad('pivot', 'Choose the column heading of the pivot'); else { p.column.bucket = checkBucket('pivot', cc, p.column.bucket); p.column.label = clean(p.column.label, 60); }
      if (!p.values.length || p.values.length > 4) bad('pivot', 'A pivot shows 1 to 4 values in each cell');
      p.values.forEach((v) => {
        v.agg = String(v.agg || 'count').toLowerCase(); v.label = clean(v.label, 60);
        if (!AGGS.includes(v.agg)) { bad('pivot', 'Unknown value'); return; }
        if (v.key === '*') { v.agg = 'count'; return; }
        const sc = col(v.key);
        if (!sc) { bad('pivot', `Value column ${v.key} is not in ${s.name}`); return; }
        if (['sum', 'avg'].includes(v.agg) && !isNumT(sc.type)) bad('pivot', `${sc.label}: only numbers can be added up or averaged`);
      });
    }
    if (d.drill) { const c = String(d.drill.report || '').trim().toUpperCase(); d.drill = /^R[0-9]{4,8}$/.test(c) ? { report: c } : null; }
    if (!d.dateKey || d.dateKey === '$dates') d.dateKey = null;
    if (d.dateKey && !isDate((col(d.dateKey) || {}).type)) bad('dateKey', 'Choose a date column for the date range');
    many(e);
    return d;
  }

  /* ------------------------------------------------------------------ running */
  const DATE_RX = /^(\d{4})-(\d{2})-(\d{2})$|^(\d{1,2})[-/](\d{1,2})[-/](\d{4})$/;
  const typed = (c, v, what) => {
    v = String(v).trim();
    if (isNumT(c.type)) { const n = Number(v.replace(/,/g, '')); if (!Number.isFinite(n)) err(400, `${what}: enter a number`, 'params'); return n; }
    if (isDate(c.type)) {
      const m = DATE_RX.exec(v.slice(0, 10).length === 10 && v[10] === 'T' ? v.slice(0, 10) : v);
      if (!m) err(400, `${what}: enter a date`, 'params');
      return m[1] ? `${m[1]}-${m[2]}-${m[3]}` : `${m[6]}-${String(m[5]).padStart(2, '0')}-${String(m[4]).padStart(2, '0')}`;
    }
    return v;
  };
  const cmp = (a, b) => (a == null && b == null ? 0 : a == null ? 1 : b == null ? -1 : typeof a === 'number' && typeof b === 'number' ? a - b : String(a).localeCompare(String(b)));
  /** A view value with an optional date bucket (same as the server's Expr). */
  function bucketed(v, b) {
    if (!b || v == null || v === '') return v ?? null;
    const s = String(v), y = Number(s.slice(0, 4)), m = Number(s.slice(5, 7)), d = Number(s.slice(8, 10));
    switch (b) {
      case 'day': return s.slice(0, 10);
      case 'month': return s.slice(0, 7) + '-01';
      case 'year': return y;
      case 'fy': { const f = m >= 4 ? y : y - 1; return `${String(f % 100).padStart(2, '0')}-${String((f + 1) % 100).padStart(2, '0')}`; }
      case 'weekday': return ((new Date(y, m - 1, d).getDay() + 6) % 7) + 1;
      case 'hour': return s.length > 11 ? Number(s.slice(11, 13)) : null;
      default: return v;
    }
  }
  function aggregate(mode, vals) {
    const list = vals.filter((v) => v != null && v !== '');
    switch (mode) {
      case 'count': return list.length;
      case 'sum': return Math.round(list.reduce((a, v) => a + Number(v), 0) * 10000) / 10000;
      case 'avg': return list.length ? Math.round(list.reduce((a, v) => a + Number(v), 0) / list.length * 10000) / 10000 : null;
      case 'min': return list.length ? list.slice().sort(cmp)[0] : null;
      case 'max': return list.length ? list.slice().sort(cmp)[list.length - 1] : null;
      default: return null;
    }
  }
  function matches(c, op, x, value, values) {
    const xv = c.type === 'datetime' && x != null ? String(x).slice(0, 10) : x;
    const eq = (a, b) => a === b || String(a ?? '').toLowerCase() === String(b ?? '').toLowerCase();
    const T = (v) => typed(c, v, c.label);
    switch (op) {
      case 'eq': return eq(xv, T(value));
      case 'ne': return !eq(xv, T(value));
      case 'gt': return xv != null && cmp(xv, T(value)) > 0;
      case 'ge': return xv != null && cmp(xv, T(value)) >= 0;
      case 'lt': return xv != null && cmp(xv, T(value)) < 0;
      case 'le': return xv != null && cmp(xv, T(value)) <= 0;
      case 'contains': return String(x || '').toLowerCase().includes(String(value).trim().toLowerCase());
      case 'startsWith': return String(x || '').toLowerCase().startsWith(String(value).trim().toLowerCase());
      case 'in': return values.some((v) => eq(xv, T(v)));
      case 'notIn': return !values.some((v) => eq(xv, T(v)));
      case 'between': { const lo = String(values[0] || '').trim(), hi = String(values[1] || '').trim(); return xv != null && xv !== '' && (!lo || cmp(xv, T(lo)) >= 0) && (!hi || cmp(xv, T(hi)) <= 0); }
      case 'empty': return x == null || x === '';
      default: return !(x == null || x === '');
    }
  }
  function filtered(d, s, from, to, answers, preview) {
    const col = (k) => s.columns.find((c) => c.key === k);
    let rows = s.rows();
    if (d.dateKey && (from || to)) {
      const f = from || to, t = to || from;
      if (t < f) err(400, 'The end date is before the start date', 'to');
      rows = rows.filter((r) => { const v = String(r[d.dateKey] || '').slice(0, 10); return v && v >= f && v <= t; });
    } else if (d.dateKey && !preview) err(400, 'Choose the dates', 'from');
    d.filters.forEach((fl) => { const c = col(fl.key); rows = rows.filter((r) => matches(c, fl.op, r[fl.key], fl.value, fl.values || [])); });
    d.params.forEach((q) => {
      const c = col(q.key);
      const raw = answers ? answers[q.key] : null;
      let values = (Array.isArray(raw) ? raw : raw == null ? [] : [raw]).map((v) => String(v ?? ''));
      if (q.op !== 'between') values = values.filter((v) => v.trim());
      if (!values.some((v) => v.trim())) { if (q.required && !preview) err(400, `Answer “${q.label || c.label}”`, 'params'); return; }
      rows = rows.filter((r) => matches(c, q.op === 'contains' ? 'contains' : q.op === 'between' ? 'between' : 'in', r[q.key], values[0], values));
    });
    return rows;
  }
  function execute(d, s, from, to, answers, limit, preview) {
    const t0 = Date.now();
    const col = (k) => s.columns.find((c) => c.key === k);
    const rows = filtered(d, s, from, to, answers, preview);
    const res = d.pivot ? pivotOf(d, s, rows, limit) : tableOf(d, s, rows, limit);
    return Object.assign(res, { ms: Date.now() - t0, drill: d.drill ? d.drill.report : null });
  }
  function tableOf(d, s, rows, limit) {
    const col = (k) => s.columns.find((c) => c.key === k);
    const ng = d.groups.length;
    const summary = d.columns.some((c) => c.agg);
    let out;
    const gv = (r) => d.groups.map((g) => bucketed(r[g.key], g.bucket));
    const cv = (r, c) => bucketed(r[c.key], c.bucket);
    if (summary) {
      const map = new Map();
      rows.forEach((r) => { const k = JSON.stringify(gv(r).concat(d.columns.filter((c) => !c.agg).map((c) => cv(r, c)))); if (!map.has(k)) map.set(k, []); map.get(k).push(r); });
      out = [...map.values()].map((g) => gv(g[0]).concat(d.columns.map((c) => (c.agg ? aggregate(c.agg, g.map((r) => cv(r, c))) : cv(g[0], c) ?? null))));
    } else out = rows.map((r) => gv(r).concat(d.columns.map((c) => cv(r, c) ?? null)));
    const order = d.groups.map((g, i) => ({ i, desc: !!g.desc })).concat(d.sort.length ? d.sort.map((o) => ({ i: ng + d.columns.findIndex((c) => c.key === o.key), desc: !!o.desc })) : d.columns.length ? [{ i: ng + Math.max(0, d.columns.findIndex((c) => !c.agg)), desc: false }] : []);
    out.sort((a, b) => { for (const o of order) { const r = cmp(a[o.i], b[o.i]); if (r) return o.desc ? -r : r; } return 0; });
    const truncated = out.length > limit;
    out = out.slice(0, limit);
    const cols = d.groups.map((g) => { const sc = col(g.key); return { key: g.key, label: g.label || bucketLabel(sc.label, g.bucket), type: bucketType(sc.type, g.bucket), agg: null, total: null, role: 'group', bucket: g.bucket || null }; })
      .concat(d.columns.map((c) => {
        const sc = col(c.key);
        const type = c.agg === 'count' ? 'number' : bucketType(sc.type, c.bucket);
        const auto = summary ? (['sum', 'count'].includes(c.agg) ? 'sum' : null) : (type === 'money' || ['qty', 'amount', 'fee'].includes(c.key) ? 'sum' : null);
        return { key: c.key, label: c.label || aggLabel(c.agg, bucketLabel(sc.label, c.bucket)), type, agg: c.agg || null, total: c.total === 'none' ? null : c.total || auto, role: null, bucket: c.bucket || null };
      }));
    let totals = null;
    if (d.totals !== false && out.length) {
      totals = cols.map((c, i) => (c.role === 'group' || !c.total ? null : aggregate(c.total, out.map((r) => r[i]))));
      if (totals.every((t) => t == null)) totals = null;
    }
    return { columns: cols, rows: out, totals, truncated, count: out.length, kind: 'table', groups: ng, groupDetail: d.groupDetail !== false };
  }
  function pivotOf(d, s, rows, limit) {
    const col = (k) => s.columns.find((c) => c.key === k);
    const p = d.pivot, nr = p.rows.length, nv = p.values.length, totals = p.totals !== false;
    const rk = (r) => p.rows.map((x) => bucketed(r[x.key], x.bucket) ?? null);
    const kk = (r) => bucketed(r[p.column.key], p.column.bucket) ?? null;
    const val = (v, list) => (v.key === '*' ? list.length : aggregate(v.agg, list.map((r) => r[v.key])));
    const colVals = [...new Set(rows.map((r) => JSON.stringify(kk(r))))].map((x) => JSON.parse(x)).sort(cmp);
    const colLabel = p.column.label || bucketLabel(col(p.column.key).label, p.column.bucket);
    if (colVals.length > 60) err(400, `${colLabel} has ${colVals.length} different values; a pivot can show 60 columns. Group it by month or year, or add a filter.`, 'pivot');
    const byRow = new Map();
    rows.forEach((r) => { const k = JSON.stringify(rk(r)); if (!byRow.has(k)) byRow.set(k, []); byRow.get(k).push(r); });
    let out = [...byRow.entries()].map(([k, list]) => {
      const row = JSON.parse(k);
      colVals.forEach((cvv) => { const sub = list.filter((r) => cmp(kk(r), cvv) === 0); p.values.forEach((v) => row.push(sub.length ? val(v, sub) : null)); });
      if (totals) p.values.forEach((v) => row.push(val(v, list)));
      return row;
    });
    if (p.sortByTotal) { const at = totals ? nr + colVals.length * nv : -1; const score = (r) => (at >= 0 ? Number(r[at] || 0) : colVals.reduce((a, _, i) => a + Number(r[nr + i * nv] || 0), 0)); out.sort((a, b) => score(b) - score(a)); }
    else out.sort((a, b) => { for (let i = 0; i < nr; i++) { const r = cmp(a[i], b[i]); if (r) return p.rows[i].desc ? -r : r; } return 0; });
    const lim = Math.min(limit, 5000), truncated = out.length > lim;
    out = out.slice(0, lim);
    const vLabel = (v) => v.label || (v.key === '*' ? 'Number of rows' : aggLabel(v.agg, col(v.key).label));
    const vType = (v) => (v.key === '*' || ['count', 'avg'].includes(v.agg) ? 'number' : col(v.key).type);
    const cols = p.rows.map((x) => { const sc = col(x.key); return { key: x.key, label: x.label || bucketLabel(sc.label, x.bucket), type: bucketType(sc.type, x.bucket), agg: null, role: 'row', bucket: x.bucket || null }; });
    colVals.forEach((cvv) => p.values.forEach((v, j) => cols.push({ key: 'v' + j, label: vLabel(v), type: vType(v), agg: v.agg, role: 'value', band: cvv })));
    if (totals) p.values.forEach((v, j) => cols.push({ key: 't' + j, label: nv > 1 ? 'Total · ' + vLabel(v) : 'Total', type: vType(v), agg: v.agg, role: 'total' }));
    let totalRow = null;
    if (totals && rows.length) {
      totalRow = p.rows.map(() => null);
      colVals.forEach((cvv) => { const sub = rows.filter((r) => cmp(kk(r), cvv) === 0); p.values.forEach((v) => totalRow.push(val(v, sub))); });
      p.values.forEach((v) => totalRow.push(val(v, rows)));
    }
    const cc = col(p.column.key);
    return { columns: cols, rows: out, totals: totalRow, truncated, count: out.length, kind: 'pivot', groups: 0, groupDetail: true,
      pivotCol: { key: p.column.key, label: colLabel, type: bucketType(cc.type, p.column.bucket), agg: null, role: 'pivot', bucket: p.column.bucket || null } };
  }
  function distinct(s, key, q, from, to, dateKey) {
    const c = s.columns.find((x) => x.key === key);
    if (!c) err(400, 'Unknown column', 'key');
    if (c.type !== 'text') return [];
    let rows = s.rows();
    if (dateKey && from && to) rows = rows.filter((r) => { const v = String(r[dateKey] || '').slice(0, 10); return v && v >= from && v <= to; });
    const t = String(q || '').trim().toLowerCase();
    return [...new Set(rows.map((r) => r[key]).filter((v) => v != null && v !== '').map(String))].filter((v) => !t || v.toLowerCase().includes(t)).sort((a, b) => a.localeCompare(b)).slice(0, 500);
  }

  /* ------------------------------------------------------------------ routes */
  const dto = (r) => ({ id: r.id, code: r.code, name: r.name, description: r.description, roles: r.roles || [], active: r.active, definition: r.definition });
  function runnable(db, code, session) {
    const r = db.reports.find((x) => x.code === String(code || '').toUpperCase());
    if (!r || !r.active) err(404, 'This report is not available');
    if (!mayUse(r.roles, session)) err(403, 'Your role cannot run this report. Ask IT to add your role to it.');
    const s = resolve(r.definition.source);
    if (!canRead(s, session)) err(403, 'Your role cannot see the data this report reads.');
    return { r, d: check(JSON.parse(JSON.stringify(r.definition)), s), s };
  }

  offline.handlers.push(async ({ method, parts, q, body, who, session }) => {
    if (parts[1] === 'fx' && parts[2] === 'pick' && parts[3] === 'values') {
      const o = opd(), b = bill();
      if (q.get('kind') === 'doctor') return o.doctors.filter((d) => d.active).map((d) => d.name).sort();
      if (q.get('kind') === 'department') return o.departments.filter((d) => d.active).map((d) => d.name).sort();
      if (q.get('kind') === 'payer') return (b.payers || []).filter((p) => p.active !== false).map((p) => p.name).sort();
      err(400, 'Unknown list');
    }
    if (parts[1] === 'fx' && parts[2] === 'report-queries') err(400, 'SQL queries need the HMIS server: offline test mode has no database.');
    if (parts[1] === 'fx' && parts[2] === 'report-sources' && parts[3] === 'values' && method === 'POST') {
      const s = resolve((body || {}).source);
      if (!canRead(s, session)) err(403, 'Your role cannot read this data.');
      return distinct(s, body.key, body.q, body.from, body.to, null);
    }
    if (parts[1] === 'fx' && parts[2] === 'report-sources') {
      const db = store.get(KEY, {});
      const list = SOURCES.filter((s) => canRead(s, session)).map(srcDto);
      (db.forms || []).filter((f) => f.active && f.publishedVersion).forEach((f) => { const s = formSource('form:' + f.code); if (canRead(s, session)) list.push(srcDto(s)); });
      return list;
    }
    if (parts[1] !== 'fx' || parts[2] !== 'reports') return offline.PASS;
    const db = load();
    const p3 = parts[3];
    const now = new Date().toISOString();

    if (method === 'GET' && p3 === 'library') {
      return db.reports.filter((r) => r.active && mayUse(r.roles, session)).map((r) => {
        try { const s = resolve(r.definition.source); return canRead(s, session) ? { id: r.id, code: r.code, name: r.name, description: r.description, source: s.key, sourceName: s.name, active: true } : null; }
        catch { return null; }
      }).filter(Boolean).sort((a, b) => a.name.localeCompare(b.name));
    }
    if (method === 'GET' && p3 === 'run-info') {
      const { r, d, s } = runnable(db, q.get('code'), session);
      return { code: r.code, name: r.name, description: r.description, about: d.about || null, dateKey: d.dateKey, defaultRange: d.defaultRange || null,
        params: d.params.map((p) => { const c = s.columns.find((x) => x.key === p.key); return { key: p.key, label: p.label || c.label, op: p.op, required: !!p.required, type: c.type, pick: c.pick, options: c.options, list: p.list || null }; }),
        columns: s.columns, drill: d.drill ? d.drill.report : null };
    }
    if (method === 'GET' && p3 === 'values') {
      const { d, s } = runnable(db, q.get('code'), session);
      if (!d.params.some((x) => x.key === q.get('key'))) err(400, 'This report does not ask about that column', 'key');
      return distinct(s, q.get('key'), q.get('q'), q.get('from'), q.get('to'), d.dateKey);
    }
    if (method === 'POST' && p3 === 'run') {
      const { d, s } = runnable(db, q.get('code'), session);
      return execute(d, s, body.from, body.to, body.params, Math.min(Math.max(Number(body.limit) || MAX_ROWS, 1), MAX_ROWS), false);
    }
    if (method === 'POST' && p3 === 'preview') {
      const s = resolve((body.definition || {}).source);
      if (!canRead(s, session)) err(403, 'Your role cannot read this data.');
      const d = check(JSON.parse(JSON.stringify(body.definition)), s);
      return execute(d, s, body.from, body.to, body.params, 200, true);
    }
    if (method === 'GET' && !p3) return db.reports.filter((r) => q.get('all') === '1' || r.active).map((r) => {
      const s = SOURCES.find((x) => x.key === r.definition.source);
      return { id: r.id, code: r.code, name: r.name, description: r.description, source: r.definition.source, sourceName: s ? s.name : r.definition.source, roles: r.roles || [], active: r.active, updatedAt: r.updatedAt, updatedBy: r.updatedBy };
    }).sort((a, b) => a.name.localeCompare(b.name));
    if (method === 'GET' && p3 === 'one') { const r = db.reports.find((x) => x.id === Number(q.get('id'))); if (!r) err(404, 'Report not found'); return dto(r); }
    if ((method === 'POST' || method === 'PUT') && !p3) {
      const id = method === 'PUT' ? Number(q.get('id')) : null;
      const old = id ? db.reports.find((x) => x.id === id) : null;
      if (id && !old) err(404, 'Report not found');
      const name = clean(body.name, 100);
      if (!name || name.length < 3) err(400, 'Enter the report name (3 characters or more)', 'name');
      if (!body.definition) err(400, 'The design is missing', 'definition');
      const s = resolve(body.definition.source);
      if (!canRead(s, session)) err(403, 'Your role cannot read this data, so it cannot build a report on it.');
      const def = check(JSON.parse(JSON.stringify(body.definition)), s);
      if (def.about) { def.about = { what: clean(def.about.what, 1000), verify: clean(def.about.verify, 1000) }; }
      if (db.reports.some((r) => r !== old && r.name.toLowerCase() === name.toLowerCase())) err(409, 'A report with this name already exists');
      const known = ['ADMIN', 'FRONT_OFFICE', 'DOCTOR', 'NURSE', 'BILLING'];
      const rl = (body.roles || []).map((x) => String(x).toUpperCase()).filter(Boolean);
      if (rl.some((x) => !known.includes(x))) err(400, 'Choose roles from the list', 'roles');
      let r = old;
      if (!r) { const n = (db.seq.report = (db.seq.report || 0) + 1); r = { id: n, code: 'R' + String(n).padStart(4, '0'), createdAt: now, createdBy: who }; db.reports.push(r); }
      Object.assign(r, { name, description: clean(body.description, 300), definition: def, roles: rl, active: body.active !== false, updatedAt: old ? now : null, updatedBy: old ? who : null });
      offline.audit('FxReport', r.code, old ? 'U' : 'C', null, def, who);
      save(db); return dto(r);
    }
    return offline.PASS;
  });
})();
