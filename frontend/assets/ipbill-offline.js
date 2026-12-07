/*
 * Offline test mode for IP billing (no server). Same rules as Billing/IpBilling.cs:
 * charges that post themselves by midnight census (bed type charges, the consultant's daily visit, ward orders),
 * charges added by hand, packages, the final bill (deposits set off, payer share, refund or due), cancel bill, discharge.
 * Load after billing-offline.js, ipd-offline.js and adt-offline.js.
 * Data: localStorage 'hmis.mock.ipbill' (and the admission desk's 'hmis.mock.adt' for discharge). Does nothing when a server is configured.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  if (!H || !H.config.offline) return;
  const { store, offline } = H;
  const KEY = 'hmis.mock.ipbill', OFF = 330 * 60000, DAY = 864e5, SYS = 'system';
  const MODES = ['CASH', 'CARD', 'UPI', 'CHEQUE', 'NEFT'];
  const pad = (n, w) => String(n).padStart(w, '0');
  const r2 = (x) => Math.round((Number(x) + Number.EPSILON) * 100) / 100;
  const r0 = (x) => Math.round(Number(x) + Number.EPSILON);
  const clean = (v, max) => { const t = String(v ?? '').trim(); return t ? t.slice(0, max) : null; };
  function err(status, message, field) { const e = new Error(message); e.status = status; if (field) e.errors = { [field]: [message] }; throw e; }
  const localDay = (iso) => new Date(new Date(iso).getTime() + OFF).toISOString().slice(0, 10);
  const todayDay = () => localDay(new Date().toISOString());
  const addDays = (d, n) => new Date(Date.parse(d + 'T00:00:00Z') + n * DAY).toISOString().slice(0, 10);
  const utcStartOf = (d) => new Date(Date.parse(d + 'T00:00:00Z') - OFF).toISOString();
  const dayNo = (d) => Math.round(Date.parse(d + 'T00:00:00Z') / DAY);
  const fy = () => { const n = new Date(Date.now() + OFF); const s = n.getUTCMonth() >= 3 ? n.getUTCFullYear() : n.getUTCFullYear() - 1; return `${pad(s % 100, 2)}-${pad((s + 1) % 100, 2)}`; };
  const lookupName = (type, code) => H.lookupName(type, code);
  const adt = () => store.get('hmis.mock.adt', null) || { admissions: [], beds: [], deposits: [], advice: [], seq: {} };
  const ipd = () => store.get('hmis.mock.ipd', null) || { bedTypes: [], charges: [], beds: [], rooms: [], wards: [] };
  const bill = () => store.get('hmis.mock.billing', null) || { services: [], tariffs: [], items: [], payers: [] };
  const nur = () => store.get('hmis.mock.nur', null) || { orders: [] };
  const doctors = () => ((store.get('hmis.mock.opd', null) || {}).doctors || []);

  // Sample prices for the consultant's daily visit and two packages (offline only; real ones are set in the masters).
  const VISIT_RATES = { GENERAL: 500, SEMI_PVT: 700, PRIVATE: 1000, DELUXE: 1200, SUITE: 1500, HDU: 1200, ICU: 1500, NICU: 1200, PICU: 1200, DAYCARE: 500, ER: 500 };
  function ensureServices() {
    const b = store.get('hmis.mock.billing', null); if (!b) return;
    let changed = false;
    const add = (code, name, groupCode, price, extra) => {
      if (b.services.some((s) => s.code === code)) return null;
      b.seq.service = Math.max(b.seq.service || 0, ...b.services.map((s) => s.id)) + 1;
      const s = Object.assign({ id: b.seq.service, code, name, groupCode, departmentId: null, price, gstPercent: 0, sacCode: null, allowPriceEdit: false, isSystem: false, active: true }, extra || {});
      b.services.push(s); changed = true; return s;
    };
    add('IPVISIT', 'Consultant visit (in-patient)', 'CONSULT', 0, { chargeUnit: 'DAY', autoPost: true, doctorRequirement: 'OPTIONAL',
      rates: Object.entries(VISIT_RATES).map(([k, v]) => ({ wardClassCode: k, price: v, doctorShareValue: null })) });
    if (changed) store.set('hmis.mock.billing', b);
  }

  function load() {
    const db = store.get(KEY, null) || { charges: [], packages: [], rules: [], admPackages: [], bills: [], refunds: [], payments: [], settings: {}, counters: {}, seq: {} };
    if (!db.seeded) {
      db.seeded = true;
      const b = store.get('hmis.mock.billing', null);
      if (b) {
        const mk = (name, price, days, notes, groups) => {
          b.seq.service = Math.max(b.seq.service || 0, ...b.services.map((s) => s.id)) + 1;
          const n = b.services.filter((s) => /^IPK\d+$/.test(s.code)).length + 1;
          const s = { id: b.seq.service, code: 'IPK' + pad(n, 4), name, groupCode: 'IPPKG', departmentId: null, price, gstPercent: 0, sacCode: null, allowPriceEdit: false, isSystem: false, active: true, chargeUnit: 'EACH' };
          b.services.push(s);
          const id = next(db, 'package');
          db.packages.push({ id, serviceId: s.id, days, notes });
          groups.forEach((g) => db.rules.push({ id: next(db, 'rule'), packageId: id, serviceId: null, groupCode: g }));
        };
        if (!b.services.some((s) => s.groupCode === 'IPPKG')) {
          mk('Normal delivery package', 25000, 3, 'Includes bed, nursing, doctor visits, routine tests and the delivery. Medicines and blood extra.', ['BED', 'CONSULT', 'LAB']);
          mk('Lower segment caesarean (LSCS) package', 55000, 5, 'Includes bed, nursing, doctor visits, routine tests and the surgery. Medicines and blood extra.', ['BED', 'CONSULT', 'LAB', 'PROC']);
          store.set('hmis.mock.billing', b);
        }
      }
      store.set(KEY, db);
    }
    return db;
  }
  function next(db, k) { db.seq[k] = (db.seq[k] || 0) + 1; return db.seq[k]; }
  const counter = (db, kind) => { const k = kind + '|' + fy(); db.counters[k] = (db.counters[k] || 0) + 1; return db.counters[k]; };

  /* ---------------- the admission, its beds and its settings */
  function admission(id) { return adt().admissions.find((a) => a.id === id) || null; }
  function settings(db, a) { return db.settings[a.id] || (db.settings[a.id] = { tariffId: null, tariffChosen: false, autoVisit: true }); }
  function finalBill(db, a) { return db.bills.find((b) => b.admissionId === a.id && b.status === 'FINAL') || null; }
  function bedInfo(bedId) {
    const m = ipd(), b = m.beds.find((x) => x.id === bedId) || {}, r = m.rooms.find((x) => x.id === b.roomId) || {}, w = m.wards.find((x) => x.id === r.wardId) || {}, t = m.bedTypes.find((x) => x.id === b.bedTypeId) || {};
    return { bedId, bedCode: b.code || '?', wardName: w.name || null, bedTypeId: t.id || 0, bedTypeName: t.name || null, wardClassCode: t.wardClassCode || null, wardClassName: lookupName('WARD_CLASS', t.wardClassCode) };
  }
  function stays(a) {
    return adt().beds.filter((x) => x.admissionId === a.id).sort((x, y) => x.fromAt.localeCompare(y.fromAt) || x.id - y.id)
      .map((x) => Object.assign(bedInfo(x.bedId), { fromAt: x.fromAt, toAt: x.toAt, reason: x.reason }));
  }
  function stayAt(list, iso) {
    const t = Date.parse(iso);
    const inside = list.filter((s) => Date.parse(s.fromAt) <= t && (!s.toAt || Date.parse(s.toAt) > t));
    if (inside.length) return inside[inside.length - 1];
    const before = list.filter((s) => Date.parse(s.fromAt) <= t);
    return before.length ? before[before.length - 1] : list[0] || null;
  }

  /* ---------------- prices: the in-patient price rule (change 025) */
  function tariffFor(db, a) {
    const st = settings(db, a);
    if (st.tariffChosen) return st.tariffId;
    const b = bill(), today = H.today();
    const t = (b.tariffs || []).filter((x) => x.active !== false && (!x.validFrom || x.validFrom <= today) && (!x.validTo || x.validTo >= today)
      && ((a.payerId && x.payerId === a.payerId) || (a.schemeCode && x.schemeCode === a.schemeCode))).sort((x, y) => x.id - y.id)[0];
    st.tariffId = t ? t.id : null;
    return st.tariffId;
  }
  function price(serviceId, wardClass, tariffId) {
    const b = bill(), s = b.services.find((x) => x.id === serviceId); if (!s) return null;
    const rate = (s.rates || []).find((r) => r.wardClassCode === wardClass);
    const base = rate && rate.price != null ? rate.price : (s.price || 0);
    const tf = tariffId ? (b.tariffs || []).find((x) => x.id === tariffId) : null;
    const it = tf ? (b.items || []).find((i) => i.tariffId === tf.id && i.serviceId === serviceId) : null;
    const tr = it && it.rates ? it.rates[wardClass] : null;
    const p = tr != null ? tr : it ? it.price : r2(base * (100 - ((tf && tf.defaultDiscountPercent) || 0)) / 100);
    return { serviceId: s.id, code: s.code, name: s.name, groupCode: s.groupCode, gstPercent: s.gstPercent || 0, basePrice: base, price: p, active: s.active !== false,
      isSystem: !!s.isSystem, allowPriceEdit: !!s.allowPriceEdit, doctorRequirement: s.doctorRequirement || 'NONE' };
  }

  function chargeDays(a, finalising) {
    const first = localDay(a.admittedAt), end = a.dischargedAt ? localDay(a.dischargedAt) : todayDay();
    if (!finalising && !a.dischargedAt) return [first, end < first ? first : end];
    return [first, end > first ? addDays(end, -1) : first];
  }

  /* ---------------- posting the charges that post themselves */
  function postAuto(db, a, finalising) {
    if (a.status === 'CANCELLED' || finalBill(db, a)) return;
    const list = stays(a); if (!list.length) return;
    const tariffId = tariffFor(db, a), st = settings(db, a);
    const endIso = a.dischargedAt || new Date().toISOString();
    const [first, last] = chargeDays(a, finalising);
    const bedCharges = ipd().charges || [];
    const visit = st.autoVisit ? bill().services.find((s) => s.code === 'IPVISIT' && s.active !== false) : null;
    const want = [];
    for (let d = first; d <= last; d = addDays(d, 1)) {
      const midnight = utcStartOf(addDays(d, 1));
      let probe = new Date(Math.min(Date.parse(midnight), Date.parse(endIso)) - 1000).toISOString();
      if (probe < a.admittedAt) probe = a.admittedAt;
      const s = stayAt(list, probe);
      bedCharges.filter((c) => c.bedTypeId === s.bedTypeId).sort((x, y) => x.sortOrder - y.sortOrder).forEach((c) => {
        if (c.chargeWhen === 'DAILY') want.push({ key: `BED|${d.replace(/-/g, '')}|${c.serviceId}|${s.bedTypeId}`, source: 'BED', date: d, serviceId: c.serviceId, qty: 1, doctorId: null, bedId: s.bedId, wardClass: s.wardClassCode });
        else if (!want.some((w) => w.key === `ONCE|${c.serviceId}`)) want.push({ key: `ONCE|${c.serviceId}`, source: 'BED', date: d, serviceId: c.serviceId, qty: 1, doctorId: null, bedId: s.bedId, wardClass: s.wardClassCode });
      });
      if (visit) want.push({ key: `VISIT|${d.replace(/-/g, '')}`, source: 'VISIT', date: d, serviceId: visit.id, qty: 1, doctorId: a.doctorId, bedId: s.bedId, wardClass: s.wardClassCode });
    }
    (nur().orders || []).filter((o) => o.admissionId === a.id && o.status !== 'CANCELLED').forEach((o) => {
      const s = stayAt(list, o.orderedAt);
      want.push({ key: `ORDER|${o.id}`, source: 'ORDER', date: localDay(o.orderedAt), serviceId: o.serviceId, qty: o.qty || 1, doctorId: o.doctorId || null, bedId: s.bedId, wardClass: s.wardClassCode, remarks: 'Ward order' });
    });
    const have = db.charges.filter((c) => c.admissionId === a.id && c.autoKey);
    const blocked = new Set(have.filter((h) => h.status === 'ACTIVE' || (h.cancelledBy || SYS) !== SYS).map((h) => h.autoKey));
    const wanted = new Set(want.map((w) => w.key));
    have.filter((h) => h.status === 'ACTIVE' && !h.billId && !wanted.has(h.autoKey))
      .forEach((h) => Object.assign(h, { status: 'CANCELLED', cancelReason: 'Recalculated: bed, dates or order changed', cancelledAt: new Date().toISOString(), cancelledBy: SYS }));
    want.filter((w) => !blocked.has(w.key)).forEach((w) => {
      const p = price(w.serviceId, w.wardClass, tariffId); if (!p) return;
      db.charges.push({ id: next(db, 'charge'), admissionId: a.id, chargeDate: w.date, serviceId: p.serviceId, serviceCode: p.code, serviceName: p.name, groupCode: p.groupCode,
        doctorId: w.doctorId, bedId: w.bedId, wardClassCode: w.wardClass, qty: w.qty, unitPrice: p.price, basePrice: p.basePrice, grossAmount: r2(p.price * w.qty), taxPercent: p.gstPercent,
        source: w.source, autoKey: w.key, remarks: w.remarks || null, status: 'ACTIVE', cancelReason: null, cancelledAt: null, cancelledBy: null, billId: null, createdAt: new Date().toISOString(), createdBy: SYS });
    });
  }

  /* ---------------- reading the account */
  function terms(a) {
    const b = bill();
    if (a.payerType === 'FREE') return { type: 'FREE', payer: 'Free care', copay: 0, note: null };
    if (a.payerType === 'GOV' && a.schemeCode) return { type: 'CREDIT', payer: lookupName('GOV_SCHEME', a.schemeCode) || a.schemeCode, copay: 0, note: null };
    if (['CORP', 'INS'].includes(a.payerType) && a.payerId) {
      const r = (b.payers || []).find((x) => x.id === Number(a.payerId));
      if (!r) return { type: 'CASH', payer: null, copay: 0, note: "The patient's company or insurer no longer exists, so this is a cash bill." };
      const o = Object.assign({ billingType: 'CREDIT', creditScope: 'BOTH', copayPercent: 0, active: true, mouEnd: null }, r);
      if (!o.active) return { type: 'CASH', payer: o.name, copay: 0, note: `${o.name} is inactive, so this is a cash bill.` };
      if (o.mouEnd && o.mouEnd < H.today()) return { type: 'CASH', payer: o.name, copay: 0, note: `The MOU with ${o.name} ended on ${o.mouEnd.split('-').reverse().join('-')}, so this is a cash bill.` };
      if (o.creditScope === 'OPD') return { type: 'CASH', payer: o.name, copay: 0, note: `${o.name} gives credit for OPD only, so the IP bill is cash.` };
      return o.billingType === 'FREE' ? { type: 'FREE', payer: o.name, copay: 0, note: null }
        : { type: 'CREDIT', payer: o.name, copay: o.copayPercent || 0, note: o.copayPercent > 0 ? `Co-payment ${o.copayPercent}% by the patient` : null };
    }
    return { type: 'CASH', payer: null, copay: 0, note: null };
  }
  const svcName = (id) => (bill().services.find((s) => s.id === id) || {}).name || null;
  function packagesOf(db, a) {
    return db.admPackages.filter((x) => x.admissionId === a.id).sort((x, y) => x.id - y.id).map((x) => {
      const pk = db.packages.find((p) => p.id === x.packageId) || {}, s = bill().services.find((y) => y.id === pk.serviceId) || {}, ch = db.charges.find((c) => c.id === x.ipChargeId);
      return { id: x.id, packageId: x.packageId, name: s.name, code: s.code, fromDate: x.fromDate, toDate: x.toDate, days: pk.days, ipChargeId: x.ipChargeId, amount: ch ? ch.grossAmount : 0,
        status: x.status, cancelReason: x.cancelReason || null, notes: pk.notes || null, createdBy: x.createdBy,
        rules: db.rules.filter((r) => r.packageId === x.packageId).map((r) => ({ serviceId: r.serviceId, serviceName: svcName(r.serviceId), groupCode: r.groupCode, groupName: lookupName('SERVICE_GROUP', r.groupCode) })) };
    });
  }
  function cover(charges, pkgs) {
    const active = pkgs.filter((p) => p.status === 'ACTIVE');
    charges.filter((c) => c.status === 'ACTIVE' && c.source !== 'PACKAGE').forEach((c) => {
      const p = active.find((p) => c.chargeDate >= p.fromDate && c.chargeDate <= p.toDate && p.rules.some((r) => r.serviceId === c.serviceId || (r.groupCode && r.groupCode === c.groupCode)));
      if (p) { c.coveredBy = p.id; c.coveredByName = p.name; }
    });
  }
  function chargeDto(c) {
    const d = doctors().find((x) => x.id === c.doctorId), bd = ipd().beds.find((x) => x.id === c.bedId);
    return Object.assign({}, c, { id: c.id, groupName: lookupName('SERVICE_GROUP', c.groupCode), doctorName: d ? d.name : null, bedCode: bd ? bd.code : null, coveredBy: null, coveredByName: null });
  }
  // Same as the server: the highest discount limit of the user's roles; ADMIN and discount approvers are not limited.
  function limit(session) {
    const roles = (session && session.user.roles) || [];
    if (roles.includes('ADMIN')) return 100;
    return H.staffOffline ? H.staffOffline.discountLimit(roles) : 10;
  }
  const approver = (session) => { const s = session && session.user; return !!s && ((s.roles || []).includes('ADMIN') || (s.permissions || []).includes('bill.discount.approve')); };

  // Room upgrade (change 052), as IpBillingService.EntitledGross: room classes in order; clinical units are never an upgrade.
  const ROOM = ['GENERAL', 'SEMI_PVT', 'PRIVATE', 'DELUXE', 'SUITE'];
  function entitledGross(a, type, tariffId, charges) {
    const out = {};
    const cover = ROOM.indexOf(a.entitledClassCode || '');
    if (type === 'CASH' || cover < 0) return out;
    charges.filter((c) => c.status === 'ACTIVE' && !c.coveredBy && ROOM.indexOf(c.wardClassCode || '') > cover).forEach((c) => {
      const p = price(c.serviceId, a.entitledClassCode, tariffId);
      if (p) out[c.id] = Math.min(c.grossAmount, r2(p.price * c.qty));
    });
    return out;
  }
  // OP bills made for the patient during the stay (kept in the billing mock).
  function opBills(a) {
    const b = bill();
    return (b.bills || []).filter((x) => x.uhid === a.uhid && (x.movedToAdmissionId === a.id || (x.billDate >= a.admittedAt && (!a.dischargedAt || x.billDate <= a.dischargedAt))))
      .sort((x, y) => x.id - y.id).map((x) => ({ id: x.id, billNo: x.billNo, billDate: x.billDate, status: x.status, netAmount: x.netAmount, paidAmount: x.paidAmount, creditAmount: x.creditAmount || 0,
        dueAmount: x.dueAmount, cancelReason: x.cancelReason || null, moved: x.movedToAdmissionId === a.id, lineCount: (x.lines || []).length, services: (x.lines || []).map((l) => l.serviceName).join(', ') }));
  }
  const ipRequests = (a) => (bill().requests || []).filter((r) => r.admissionId === a.id).sort((x, y) => y.id - x.id);
  function account(db, a, session) {
    const st = settings(db, a), t = terms(a), fb = finalBill(db, a), d = doctors().find((x) => x.id === a.doctorId);
    const tf = st.tariffId ? (bill().tariffs || []).find((x) => x.id === st.tariffId) : null;
    const [f, l] = chargeDays(a, a.status !== 'ADMITTED' || !!fb);
    const charges = db.charges.filter((c) => c.admissionId === a.id).sort((x, y) => x.chargeDate.localeCompare(y.chargeDate) || x.groupCode.localeCompare(y.groupCode) || x.id - y.id).map(chargeDto);
    const pkgs = packagesOf(db, a); cover(charges, pkgs);
    const live = charges.filter((c) => c.status === 'ACTIVE');
    const gross = r2(live.filter((c) => !c.coveredBy).reduce((s, c) => s + c.grossAmount, 0));
    const tax = r2(live.filter((c) => !c.coveredBy).reduce((s, c) => s + r2(c.grossAmount * c.taxPercent / 100), 0));
    const deposits = adt().deposits.filter((x) => x.admissionId === a.id && x.status === 'OK').reduce((s, x) => s + x.amount, 0);
    const refunds = db.refunds.filter((x) => x.admissionId === a.id && x.status === 'OK');
    const refunded = refunds.reduce((s, x) => s + x.amount, 0);
    const bills = db.bills.filter((b) => b.admissionId === a.id).sort((x, y) => y.id - x.id);
    return { admissionId: a.id, ipNo: a.ipNo, status: a.status, admittedAt: a.admittedAt, dischargedAt: a.dischargedAt || null, tariffId: st.tariffId, tariffName: tf ? tf.name : null,
      tariffChosen: !!st.tariffChosen, autoVisit: st.autoVisit !== false, doctorId: a.doctorId, doctorName: d ? d.name : null, billType: t.type, payerName: t.payer, copayPercent: t.copay, billTypeNote: t.note,
      bedDays: dayNo(l) - dayNo(f) + 1, stays: stays(a), charges, packages: pkgs, grossAmount: gross, coveredAmount: r2(live.filter((c) => c.coveredBy).reduce((s, c) => s + c.grossAmount, 0)),
      taxAmount: tax, estimatedNet: r0(gross + tax), deposits, refunded, refunds, depositBalance: r2(deposits - refunded - (fb ? fb.depositAdjusted : 0)),
      zeroPriced: live.filter((c) => c.unitPrice === 0 && !c.coveredBy).length, discountLimitPercent: limit(session), bill: fb, cancelledBills: bills.filter((b) => b.status !== 'FINAL'),
      ...upgradeOf(a, t.type, st.tariffId, live.filter((c) => !c.billId)), entitledClassCode: a.entitledClassCode || null, entitledClassName: a.entitledClassCode ? lookupName('WARD_CLASS', a.entitledClassCode) : null,
      discountRequest: fb ? null : (ipRequests(a).find((r) => ['PENDING', 'APPROVED', 'REJECTED'].includes(r.status)) || null), opBills: opBills(a) };
  }
  function upgradeOf(a, type, tariffId, unbilled) {
    const ent = entitledGross(a, type, tariffId, unbilled);
    let g = 0, amt = 0;
    unbilled.forEach((c) => { if (ent[c.id] != null && c.grossAmount > ent[c.id]) { c.entitledGross = ent[c.id]; g += c.grossAmount - ent[c.id]; amt += r2((c.grossAmount - ent[c.id]) * (100 + c.taxPercent) / 100); } });
    return { upgradeGross: r2(g), upgradeAmount: r0(amt) };
  }

  /* ---------------- routes */
  offline.handlers.push(async ({ method, parts, q, body, who, session }) => {
    if (parts[1] !== 'ipbill') return offline.PASS;
    if (!store.get('hmis.mock.billing', null)) await offline.route('GET', '/api/billing/services').catch(() => null);
    if (!store.get('hmis.mock.ipd', null)) await offline.route('GET', '/api/ipd/summary').catch(() => null);
    ensureServices();
    const db = load(); body = body || {};
    let adtDb = null;
    const done = (r) => { if (!store.set(KEY, db) || (adtDb && !store.set('hmis.mock.adt', adtDb))) err(507, 'This browser has no room left in offline test mode.'); return r; };
    const p2 = parts[2], p3 = parts[3];
    const aid = Number(q.get('admissionId')) || null, id = Number(q.get('id')) || null;
    const open = (x) => {
      const a = admission(x); if (!a) err(404, 'Admission not found');
      if (a.status !== 'ADMITTED') err(409, a.status === 'DISCHARGED' ? 'The patient is discharged; the account is closed.' : 'This admission was cancelled.');
      if (finalBill(db, a)) err(409, 'The final bill is made, so the account is closed. Cancel the final bill to change it.');
      return a;
    };

    if (p2 === 'accounts' && method === 'GET') {
      const st = (clean(q.get('status'), 12) || 'ADMITTED').toUpperCase(), term = (clean(q.get('q'), 60) || '').toUpperCase();
      const to = q.get('to') || H.today(), from = q.get('from') || addDays(to, -30);
      const A = adt();
      return A.admissions.filter((a) => a.status === st && (st === 'ADMITTED' || (a.dischargedAt && localDay(a.dischargedAt) >= from && localDay(a.dischargedAt) <= to))).map((a) => {
        const p = offline.patients().find((x) => x.uhid === a.uhid) || {}, nm = [p.firstName, p.middleName, p.lastName].filter(Boolean).join(' ');
        const cur = A.beds.filter((x) => x.admissionId === a.id).sort((x, y) => (x.toAt ? 1 : 0) - (y.toAt ? 1 : 0) || y.fromAt.localeCompare(x.fromAt))[0];
        const bi = cur ? bedInfo(cur.bedId) : {}, fb = finalBill(db, a), d = doctors().find((x) => x.id === a.doctorId);
        return { id: a.id, ipNo: a.ipNo, uhid: a.uhid, name: nm, genderCode: p.gender || null, dateOfBirth: p.dob || null, admittedAt: a.admittedAt, dischargedAt: a.dischargedAt || null, status: a.status,
          doctorName: d ? d.name : null, payerType: a.payerType, payerName: a.payerName, schemeCode: a.schemeCode, bedCode: bi.bedCode || null, wardName: bi.wardName || null,
          charges: r2(db.charges.filter((c) => c.admissionId === a.id && c.status === 'ACTIVE').reduce((s, c) => s + c.grossAmount, 0)),
          deposits: A.deposits.filter((x) => x.admissionId === a.id && x.status === 'OK').reduce((s, x) => s + x.amount, 0),
          billNo: fb ? fb.billNo : null, billId: fb ? fb.id : null, billNet: fb ? fb.netAmount : null, billDue: fb ? fb.dueAmount : null };
      }).filter((x) => !term || x.ipNo.startsWith(term) || x.uhid.startsWith(term) || x.name.toUpperCase().includes(term))
        .sort((x, y) => String(st === 'ADMITTED' ? y.admittedAt : y.dischargedAt).localeCompare(String(st === 'ADMITTED' ? x.admittedAt : x.dischargedAt)));
    }
    if (p2 === 'account' && method === 'GET') {
      const a = admission(aid); if (!a) err(404, 'Admission not found');
      if (a.status === 'ADMITTED') postAuto(db, a, false);
      return done(account(db, a, session));
    }
    if (p2 === 'charges' && !p3 && method === 'POST') {
      const a = open(aid);
      const sid = Number(body.serviceId) || null; if (!sid) err(400, 'Choose the service', 'serviceId');
      const qty = body.qty == null ? 1 : Number(body.qty); if (!(qty >= 1 && qty <= 999)) err(400, 'Quantity: 1 to 999', 'qty');
      const date = body.chargeDate || todayDay(), first = localDay(a.admittedAt);
      if (date < first || date > todayDay()) err(400, `The date must be between ${first.split('-').reverse().join('-')} (admission) and today`, 'chargeDate');
      const s = stayAt(stays(a), date === todayDay() ? new Date().toISOString() : new Date(Date.parse(utcStartOf(addDays(date, 1))) - 1000).toISOString());
      const p = price(sid, s && s.wardClassCode, tariffFor(db, a)); if (!p) err(400, 'The service is not in the service master', 'serviceId');
      if (!p.active) err(400, `${p.name} is no longer offered`, 'serviceId');
      if (p.isSystem) err(400, 'OPD consultations are not added to the IP bill. Add a consultant visit instead.', 'serviceId');
      if (p.groupCode === 'IPPKG') err(400, 'Give a package with + Package, so that what it covers is worked out', 'serviceId');
      let doctorId = null;
      if (body.doctorId) {
        if (p.doctorRequirement === 'NONE') err(400, `${p.name} is not done by a doctor; remove the doctor`, 'doctorId');
        if (!doctors().some((d) => d.id === Number(body.doctorId))) err(400, 'Choose the doctor from the list', 'doctorId');
        doctorId = Number(body.doctorId);
      } else if (p.doctorRequirement === 'REQUIRED') err(400, `Choose the doctor for ${p.name}`, 'doctorId');
      let unit = p.price;
      if (body.rate != null && body.rate !== '') {
        if (!p.allowPriceEdit) err(400, `The price of ${p.name} cannot be changed here`, 'rate');
        unit = r2(Number(body.rate)); if (!(unit >= 0 && unit <= 1e7)) err(400, `Check the rate for ${p.name}`, 'rate');
      }
      db.charges.push({ id: next(db, 'charge'), admissionId: a.id, chargeDate: date, serviceId: p.serviceId, serviceCode: p.code, serviceName: p.name, groupCode: p.groupCode, doctorId,
        bedId: s ? s.bedId : null, wardClassCode: s ? s.wardClassCode : null, qty, unitPrice: unit, basePrice: p.basePrice, grossAmount: r2(unit * qty), taxPercent: p.gstPercent,
        source: 'MANUAL', autoKey: null, remarks: clean(body.remarks, 200), status: 'ACTIVE', cancelReason: null, cancelledAt: null, cancelledBy: null, billId: null, createdAt: new Date().toISOString(), createdBy: who });
      return done(account(db, a, session));
    }
    if (p2 === 'charges' && p3 === 'cancel' && method === 'POST') {
      const why = clean(body.reason, 200); if (!why) err(400, 'Say why the charge is taken off', 'reason');
      const c = db.charges.find((x) => x.id === id); if (!c) err(404, 'Charge not found');
      const a = open(c.admissionId);
      if (c.status !== 'ACTIVE') err(409, 'This charge is already taken off');
      if (c.source === 'PACKAGE') err(409, 'Remove the package instead (Packages, Remove)');
      Object.assign(c, { status: 'CANCELLED', cancelReason: why, cancelledAt: new Date().toISOString(), cancelledBy: who });
      return done(account(db, a, session));
    }
    if (p2 === 'settings' && method === 'POST') {
      const a = open(aid), st = settings(db, a), old = st.tariffId;
      if (body.chooseTariff != null) {
        let t = null;
        if (body.chooseTariff && body.tariffId) {
          const tf = (bill().tariffs || []).find((x) => x.id === Number(body.tariffId)); if (!tf) err(400, 'Choose the tariff from the list', 'tariffId');
          const today = H.today();
          if (tf.active === false || (tf.validFrom && tf.validFrom > today) || (tf.validTo && tf.validTo < today)) err(400, `'${tf.name}' is not in force today`, 'tariffId');
          if ((tf.payerId && tf.payerId !== a.payerId) || (tf.schemeCode && tf.schemeCode !== a.schemeCode)) err(400, `'${tf.name}' belongs to another company, insurer or scheme`, 'tariffId');
          t = tf.id;
        }
        st.tariffChosen = !!body.chooseTariff; st.tariffId = t; tariffFor(db, a);
      }
      if (body.autoVisit != null) st.autoVisit = !!body.autoVisit;
      if (st.tariffId !== old) {
        db.charges.filter((c) => c.admissionId === a.id && c.status === 'ACTIVE' && !c.billId).forEach((c) => {
          const p = price(c.serviceId, c.wardClassCode, st.tariffId); if (!p || (c.source === 'MANUAL' && p.allowPriceEdit)) return;
          Object.assign(c, { unitPrice: p.price, basePrice: p.basePrice, grossAmount: r2(p.price * c.qty), taxPercent: p.gstPercent });
        });
      }
      postAuto(db, a, false);
      return done(account(db, a, session));
    }
    if (p2 === 'packages' && !p3 && method === 'POST') {
      const a = open(aid);
      const pk = db.packages.find((x) => x.id === Number(body.packageId)); if (!pk) err(400, 'Choose the package from the list', 'packageId');
      const s = bill().services.find((x) => x.id === pk.serviceId) || {}; if (s.active === false) err(400, 'This package is no longer offered', 'packageId');
      if (db.admPackages.some((x) => x.admissionId === a.id && x.packageId === pk.id && x.status === 'ACTIVE')) err(409, 'This package is already on the account');
      const from = body.fromDate || localDay(a.admittedAt);
      if (from < localDay(a.admittedAt) || from > todayDay()) err(400, 'The package starts between the admission day and today', 'fromDate');
      const to = addDays(from, pk.days - 1);
      const stv = stayAt(stays(a), from === todayDay() ? new Date().toISOString() : new Date(Date.parse(utcStartOf(addDays(from, 1))) - 1000).toISOString());
      const p = price(pk.serviceId, stv && stv.wardClassCode, tariffFor(db, a));
      const cid = next(db, 'charge');
      db.charges.push({ id: cid, admissionId: a.id, chargeDate: from, serviceId: p.serviceId, serviceCode: p.code, serviceName: p.name, groupCode: p.groupCode, doctorId: null, bedId: stv ? stv.bedId : null,
        wardClassCode: stv ? stv.wardClassCode : null, qty: 1, unitPrice: p.price, basePrice: p.basePrice, grossAmount: p.price, taxPercent: p.gstPercent, source: 'PACKAGE', autoKey: null,
        remarks: `${from.split('-').reverse().join('-')} to ${to.split('-').reverse().join('-')} (${pk.days} day${pk.days === 1 ? '' : 's'})`, status: 'ACTIVE', billId: null, createdAt: new Date().toISOString(), createdBy: who });
      db.admPackages.push({ id: next(db, 'admpkg'), admissionId: a.id, packageId: pk.id, ipChargeId: cid, fromDate: from, toDate: to, status: 'ACTIVE', createdBy: who });
      return done(account(db, a, session));
    }
    if (p2 === 'packages' && p3 === 'cancel' && method === 'POST') {
      const why = clean(body.reason, 200); if (!why) err(400, 'Say why the package is removed', 'reason');
      const x = db.admPackages.find((y) => y.id === id); if (!x) err(404, 'Package not found');
      const a = open(x.admissionId);
      if (x.status !== 'ACTIVE') err(409, 'This package is already removed');
      Object.assign(x, { status: 'CANCELLED', cancelReason: why });
      const c = db.charges.find((y) => y.id === x.ipChargeId && y.status === 'ACTIVE');
      if (c) Object.assign(c, { status: 'CANCELLED', cancelReason: why, cancelledAt: new Date().toISOString(), cancelledBy: who });
      return done(account(db, a, session));
    }
    if (p2 === 'final' && method === 'POST') {
      const a = open(aid);
      const payments = body.payments || [];
      payments.forEach((pm) => {
        const mode = String(pm.mode || '').toUpperCase();
        if (!MODES.includes(mode)) err(400, 'Choose how the money is paid', 'payments');
        if (!(pm.amount > 0) || r2(pm.amount) !== pm.amount) err(400, 'Enter the amount received, in rupees and paise', 'payments');
        if (mode !== 'CASH' && !clean(pm.reference, 60)) err(400, 'Enter the card, UPI, cheque or bank reference', 'payments');
      });
      postAuto(db, a, true);
      const charges = db.charges.filter((c) => c.admissionId === a.id && c.status === 'ACTIVE' && !c.billId).map(chargeDto);
      if (!charges.length) err(409, 'There is nothing on the account to bill');
      cover(charges, packagesOf(db, a));
      const lines = charges.map((c) => ({ c, gross: c.coveredBy ? 0 : c.grossAmount }));
      const gross = r2(lines.reduce((s, x) => s + x.gross, 0));
      const disc = r2(body.discountAmount || 0);
      if (disc < 0 || disc > gross) err(400, 'The discount must be between 0 and the bill amount', 'discountAmount');
      const reason = clean(body.discountReason, 200); if (disc > 0 && !reason) err(400, 'Give the reason for the discount', 'discountReason');
      const pct = gross ? Math.round(disc * 10000 / gross) / 100 : 0, lim = limit(session);
      let requestId = null;
      if (pct > lim && !approver(session)) {
        const req = ipRequests(a).find((r) => ['PENDING', 'APPROVED', 'REJECTED'].includes(r.status) && (!body.discountRequestId || r.id === Number(body.discountRequestId)));
        if (!req) err(409, `A discount of ${pct}% is above your limit of ${lim}%. Send it for approval.`);
        if (req.status === 'PENDING') err(409, 'The discount is still waiting for approval');
        if (req.status === 'REJECTED') err(409, 'The discount was not approved. Lower it to your limit, or send a new request.');
        if (disc > (req.approvedAmount || 0)) err(409, `The approved discount is ₹${(req.approvedAmount || 0).toFixed(2)}. Lower the discount.`);
        requestId = req.id;
      }
      const discs = lines.map(() => 0);
      if (disc > 0) {
        let left = disc; const big = lines.indexOf(lines.slice().sort((x, y) => y.gross - x.gross)[0]);
        lines.forEach((x, n) => { if (n === big || !x.gross) return; const sh = Math.min(r2(disc * x.gross / gross), left, x.gross); discs[n] = sh; left = r2(left - sh); });
        discs[big] = Math.min(left, lines[big].gross);
      }
      const taxes = lines.map((x, n) => r2((x.gross - discs[n]) * x.c.taxPercent / 100));
      const tax = r2(taxes.reduce((s, x) => s + x, 0)), exact = r2(gross - disc + tax), net = r0(exact), round = r2(net - exact);
      const t = terms(a);
      const ent = entitledGross(a, t.type, settings(db, a).tariffId, charges);
      let upgExact = 0;
      lines.forEach((x, n) => { if (x.gross > 0 && ent[x.c.id] != null && x.gross > ent[x.c.id]) upgExact += (x.gross - ent[x.c.id]) * (x.gross - discs[n] + taxes[n]) / x.gross; });
      const upgrade = Math.min(net, r0(upgExact));
      let credit = 0, free = 0;
      if (t.type === 'FREE') free = net - upgrade;
      else if (t.type === 'CREDIT') {
        credit = body.payerAmount != null && body.payerAmount !== '' ? r2(body.payerAmount) : (net - upgrade) - r0((net - upgrade) * t.copay / 100);
        if (credit < 0 || credit > net) err(400, `${t.payer}'s share must be between 0 and ₹${net.toFixed(2)}`, 'payerAmount');
      }
      const patient = r2(net - credit - free);
      const deposits = adt().deposits.filter((x) => x.admissionId === a.id && x.status === 'OK').reduce((s, x) => s + x.amount, 0)
        - db.refunds.filter((x) => x.admissionId === a.id && x.status === 'OK').reduce((s, x) => s + x.amount, 0);
      const depAdj = Math.min(Math.max(deposits, 0), patient), refund = r2(Math.max(deposits, 0) - depAdj);
      const paid = r2(payments.reduce((s, x) => s + r2(x.amount), 0));
      if (paid > r2(patient - depAdj)) err(400, refund > 0 || patient - depAdj === 0 ? 'Nothing is left to collect: the deposits cover the patient\'s share' : `Only ₹${(patient - depAdj).toFixed(2)} is left to collect`, 'payments');
      const due = r2(patient - depAdj - paid), remarks = clean(body.remarks, 250);
      if (due > 0 && body.allowDue !== true) err(400, `₹${due.toFixed(2)} is not paid. Collect it, or leave it due with a remark.`, 'payments');
      if (due > 0 && !remarks) err(400, 'Say why the balance is left due', 'remarks');
      let refundMode = null, refundRef = null;
      if (refund > 0) {
        refundMode = (clean(body.refundMode, 10) || 'CASH').toUpperCase(); if (!MODES.includes(refundMode)) err(400, 'Choose how the refund is paid', 'refundMode');
        refundRef = clean(body.refundReference, 60); if (refundMode !== 'CASH' && !refundRef) err(400, 'Enter the cheque, UPI or bank reference of the refund', 'refundReference');
      }
      const billId = next(db, 'bill'), billNo = `IPB/${fy()}/${pad(counter(db, 'IPBILL'), 6)}`;
      db.bills.push({ id: billId, billNo, admissionId: a.id, billDate: new Date().toISOString(), status: 'FINAL', billType: t.type, grossAmount: gross, discountAmount: disc, taxAmount: tax, roundOff: round,
        netAmount: net, creditAmount: credit, freeAmount: free, depositAdjusted: depAdj, paidAmount: r2(depAdj + paid), refundAmount: refund, dueAmount: due, discountReason: reason, remarks,
        claimNo: clean(body.claimNo, 50), createdBy: who, cancelReason: null, upgradeAmount: upgrade, discountRequestId: requestId,
        lines: lines.map((x, n) => ({ lineNo: n + 1, serviceDate: x.c.chargeDate, serviceCode: x.c.serviceCode, serviceName: x.c.serviceName, groupCode: x.c.groupCode, doctorName: x.c.doctorName, qty: x.c.qty,
          unitPrice: x.c.coveredBy ? 0 : x.c.unitPrice, grossAmount: x.gross, discountAmount: discs[n], taxAmount: taxes[n], netAmount: r2(x.gross - discs[n] + taxes[n]), remarks: x.c.coveredBy ? `In package: ${x.c.coveredByName}` : x.c.remarks })) });
      charges.forEach((c) => { db.charges.find((x) => x.id === c.id).billId = billId; });
      if (payments.length) {
        const receiptNo = `RCT/${fy()}/${pad(counter(db, 'RECEIPT'), 6)}`;
        payments.forEach((pm) => db.payments.push({ id: next(db, 'payment'), billId, receiptNo, mode: pm.mode.toUpperCase(), amount: r2(pm.amount), reference: clean(pm.reference, 60), status: 'ACTIVE', receivedAt: new Date().toISOString(), receivedBy: who }));
      }
      if (refund > 0) db.refunds.push({ id: next(db, 'refund'), admissionId: a.id, billId, receiptNo: `REF/${fy()}/${pad(counter(db, 'REFUND'), 6)}`, mode: refundMode, amount: refund, reference: refundRef, paidAt: new Date().toISOString(), paidBy: who, status: 'OK' });
      if (requestId) { const bm = bill(), r = bm.requests.find((x) => x.id === requestId); if (r && r.status === 'APPROVED') { r.status = 'USED'; r.billId = billId; store.set('hmis.mock.billing', bm); } }
      offline.audit('Bill', billNo, 'C', null, { ipNo: a.ipNo, net, upgrade, credit, depAdj, paid, due, refund }, who);
      return done(account(db, a, session));
    }
    if (p2 === 'discount-request' && method === 'POST') {
      const a = open(aid), bm = bill();
      if (p3 === 'withdraw') {
        (bm.requests || []).filter((r) => r.admissionId === a.id && ['PENDING', 'APPROVED'].includes(r.status)).forEach((r) => { r.status = 'WITHDRAWN'; });
        store.set('hmis.mock.billing', bm); return done(account(db, a, session));
      }
      const reason = clean(body.reason, 200); if (!reason || reason.length < 3) err(400, 'Give the reason for the discount', 'discountReason');
      const charges = db.charges.filter((c) => c.admissionId === a.id && c.status === 'ACTIVE' && !c.billId).map(chargeDto);
      cover(charges, packagesOf(db, a));
      const billed = charges.filter((c) => !c.coveredBy), gross = r2(billed.reduce((s2, c) => s2 + c.grossAmount, 0)), disc = r2(body.discountAmount || 0);
      if (gross <= 0) err(409, 'There is nothing on the account to discount');
      if (!(disc > 0 && disc <= gross)) err(400, `Enter a discount between ₹1 and ₹${gross.toFixed(2)}`, 'discountAmount');
      bm.requests = bm.requests || []; bm.seq = bm.seq || {};
      bm.requests.filter((r) => r.admissionId === a.id && ['PENDING', 'APPROVED'].includes(r.status)).forEach((r) => { r.status = 'WITHDRAWN'; });
      const groups = {};
      billed.forEach((c) => { const k = c.groupName || c.groupCode; groups[k] = r2((groups[k] || 0) + c.grossAmount); });
      bm.seq.request = (bm.seq.request || 0) + 1;
      bm.requests.push({ id: bm.seq.request, uhid: a.uhid, tariffId: settings(db, a).tariffId, grossAmount: gross, discountAmount: disc, discountPercent: Math.round(disc * 10000 / gross) / 100,
        reason, status: 'PENDING', approvedAmount: null, requestedBy: who, requestedAt: new Date().toISOString(), decidedBy: null, decidedAt: null, decisionNote: null, billId: null,
        admissionId: a.id, ipNo: a.ipNo, linesJson: JSON.stringify(Object.keys(groups).map((k) => ({ serviceName: k, qty: 1, unitPrice: groups[k], grossAmount: groups[k] }))) });
      store.set('hmis.mock.billing', bm);
      return done(account(db, a, session));
    }
    if (p2 === 'op-bills' && p3 === 'move' && method === 'POST') {
      const a = open(aid), bm = bill(), ob = (bm.bills || []).find((x) => x.id === Number(q.get('billId')));
      if (!ob || ob.uhid !== a.uhid) err(404, 'OP bill not found for this patient');
      if (ob.status !== 'FINAL') err(409, `${ob.billNo} is cancelled`);
      if (ob.billDate < a.admittedAt) err(409, 'Only OP bills made during this stay can be moved to the IP bill');
      const date = localDay(ob.billDate);
      (ob.lines || []).forEach((l) => {
        const s2 = bm.services.find((x) => x.id === l.serviceId) || {};
        const disc = l.discountAmount || 0, gross = r2(Math.max(0, l.grossAmount - disc));
        const whole = !disc && l.qty >= 1 && l.qty <= 999 && r2(l.qty * l.unitPrice) === l.grossAmount;
        const note = `From OP bill ${ob.billNo}` + (whole ? '' : ` (${l.qty} × ₹${Number(l.unitPrice).toFixed(2)}` + (disc ? `, less ₹${disc.toFixed(2)}` : '') + ')');
        db.charges.push({ id: next(db, 'charge'), admissionId: a.id, chargeDate: date, serviceId: l.serviceId, serviceCode: l.serviceCode || s2.code, serviceName: l.serviceName, groupCode: s2.groupCode || l.groupCode || 'MISC',
          doctorId: l.doctorId || l.consultDoctorId || null, bedId: null, wardClassCode: null, qty: whole ? l.qty : 1, unitPrice: whole ? l.unitPrice : gross, basePrice: l.basePrice ?? l.unitPrice,
          grossAmount: whole ? l.grossAmount : gross, taxPercent: l.taxPercent || 0, source: 'OPBILL', autoKey: null, remarks: note.slice(0, 200), status: 'ACTIVE', cancelReason: null, cancelledAt: null,
          cancelledBy: null, billId: null, createdAt: new Date().toISOString(), createdBy: who });
      });
      adtDb = adt();
      (ob.payments || []).filter((pm) => pm.status !== 'CANCELLED').forEach((pm) => {
        pm.status = 'CANCELLED';
        const f = fy(); adtDb.seq['dep' + f] = (adtDb.seq['dep' + f] || 0) + 1; adtDb.seq.deposit = (adtDb.seq.deposit || 0) + 1;
        adtDb.deposits.push({ id: adtDb.seq.deposit, admissionId: a.id, receiptNo: `DEP/${f}/${pad(adtDb.seq['dep' + f], 6)}`, mode: pm.mode, amount: pm.amount,
          reference: `From ${ob.billNo}` + (pm.reference ? ' · ' + pm.reference : ''), receivedAt: new Date().toISOString(), receivedBy: who, status: 'OK', cancelReason: null });
      });
      Object.assign(ob, { status: 'CANCELLED', cancelReason: `Moved to IP bill ${a.ipNo}`, cancelledAt: new Date().toISOString(), cancelledBy: who, movedToAdmissionId: a.id });
      store.set('hmis.mock.billing', bm); store.set('hmis.mock.adt', adtDb); adtDb = null;
      offline.audit('Bill', ob.billNo, 'U', { status: 'FINAL' }, { status: 'CANCELLED', what: `Moved to IP bill ${a.ipNo}` }, who);
      return done(account(db, a, session));
    }
    if (p2 === 'bills' && p3 === 'cancel' && method === 'POST') {
      const why = clean(body.reason, 200); if (!why) err(400, 'Say why the bill is cancelled', 'reason');
      const b = db.bills.find((x) => x.id === id); if (!b) err(404, 'IP bill not found');
      if (b.status !== 'FINAL') err(409, 'This bill is already cancelled');
      adtDb = adt(); const a = adtDb.admissions.find((x) => x.id === b.admissionId);
      if (!a || a.status !== 'ADMITTED') err(409, 'The patient is discharged, so the final bill cannot be cancelled');
      Object.assign(b, { status: 'CANCELLED', cancelReason: why });
      db.charges.filter((c) => c.billId === b.id).forEach((c) => { c.billId = null; });
      { const bm = bill(); (bm.requests || []).filter((r) => r.billId === b.id && r.status === 'USED' && r.admissionId).forEach((r) => { r.status = 'APPROVED'; r.billId = null; }); store.set('hmis.mock.billing', bm); }
      db.payments.filter((p) => p.billId === b.id && p.status === 'ACTIVE').forEach((p) => {
        p.status = 'CANCELLED';
        const f = fy(); adtDb.seq['dep' + f] = (adtDb.seq['dep' + f] || 0) + 1; adtDb.seq.deposit = (adtDb.seq.deposit || 0) + 1;
        adtDb.deposits.push({ id: adtDb.seq.deposit, admissionId: a.id, receiptNo: `DEP/${f}/${pad(adtDb.seq['dep' + f], 6)}`, mode: p.mode, amount: p.amount,
          reference: `From cancelled ${b.billNo}` + (p.reference ? ' · ' + p.reference : ''), receivedAt: new Date().toISOString(), receivedBy: who, status: 'OK', cancelReason: null });
      });
      store.set('hmis.mock.adt', adtDb);
      adtDb = null;
      return done(account(db, admission(a.id), session));
    }
    if (p2 === 'discharge' && method === 'POST') {
      adtDb = adt(); const a = adtDb.admissions.find((x) => x.id === aid); if (!a) err(404, 'Admission not found');
      if (a.status !== 'ADMITTED') err(409, a.status === 'DISCHARGED' ? 'The patient is already discharged' : 'This admission was cancelled');
      if (!finalBill(db, a)) err(409, 'Make the final bill first (billing clearance)');
      const now = new Date().toISOString();
      Object.assign(a, { status: 'DISCHARGED', dischargedAt: now, dischargedBy: who });
      adtDb.beds.filter((x) => x.admissionId === a.id && !x.toAt).forEach((x) => { x.toAt = now; });
      store.set('hmis.mock.adt', adtDb); adtDb = null;
      offline.audit('ipd.Admission', a.ipNo, 'U', { status: 'ADMITTED' }, { status: 'DISCHARGED' }, who);
      return done(account(db, admission(a.id), session));
    }
    if (p2 === 'package-master' && method === 'GET') {
      const all = q.get('all') === 'true';
      return db.packages.map((p) => {
        const s = bill().services.find((x) => x.id === p.serviceId) || {};
        return { id: p.id, serviceId: p.serviceId, code: s.code, name: s.name, price: s.price || 0, days: p.days, notes: p.notes || null, active: s.active !== false,
          rules: db.rules.filter((r) => r.packageId === p.id).map((r) => ({ serviceId: r.serviceId, serviceName: svcName(r.serviceId), groupCode: r.groupCode, groupName: lookupName('SERVICE_GROUP', r.groupCode) })) };
      }).filter((p) => all || p.active).sort((x, y) => String(x.name).localeCompare(String(y.name)));
    }
    if (p2 === 'package-master' && method === 'POST') {
      const name = clean(body.name, 150); if (!name || name.length < 3) err(400, 'Enter the package name', 'name');
      const pr = Number(body.price); if (body.price == null || !(pr >= 0 && pr <= 1e7) || r2(pr) !== pr) err(400, 'Enter the package price (rupees and paise)', 'price');
      const days = Number(body.days); if (!(days >= 1 && days <= 90) || !Number.isInteger(days)) err(400, 'Days covered: 1 to 90', 'days');
      const rules = (body.rules || []).map((r) => ({ serviceId: Number(r.serviceId) || null, groupCode: clean(r.groupCode, 20) && clean(r.groupCode, 20).toUpperCase() }));
      if (!rules.length) err(400, 'List what the package covers (services or whole groups)', 'rules');
      if (rules.some((r) => !r.serviceId === !r.groupCode)) err(400, 'Each line is a service or a group', 'rules');
      const b = bill();
      if (rules.some((r) => r.serviceId && !b.services.some((s) => s.id === r.serviceId && s.groupCode !== 'IPPKG'))) err(400, 'A service in the list is not in the service master (or is a package)', 'rules');
      let pk;
      if (!id) {
        if (b.services.some((s) => s.name.toLowerCase() === name.toLowerCase())) err(400, 'A service with this name already exists', 'name');
        b.seq.service = Math.max(b.seq.service || 0, ...b.services.map((s) => s.id)) + 1;
        const n = Math.max(0, ...b.services.filter((s) => /^IPK\d+$/.test(s.code)).map((s) => Number(s.code.slice(3)))) + 1;
        b.services.push({ id: b.seq.service, code: 'IPK' + pad(n, 4), name, groupCode: 'IPPKG', departmentId: null, price: pr, gstPercent: 0, sacCode: null, allowPriceEdit: false, isSystem: false, active: body.active !== false, chargeUnit: 'EACH' });
        pk = { id: next(db, 'package'), serviceId: b.seq.service, days, notes: clean(body.notes, 500) }; db.packages.push(pk);
      } else {
        pk = db.packages.find((x) => x.id === id); if (!pk) err(404, 'Package not found');
        const s = b.services.find((x) => x.id === pk.serviceId);
        if (b.services.some((x) => x.id !== s.id && x.name.toLowerCase() === name.toLowerCase())) err(400, 'A service with this name already exists', 'name');
        Object.assign(s, { name, price: pr, active: body.active !== false }); Object.assign(pk, { days, notes: clean(body.notes, 500) });
        db.rules = db.rules.filter((r) => r.packageId !== pk.id);
      }
      rules.forEach((r) => db.rules.push({ id: next(db, 'rule'), packageId: pk.id, serviceId: r.serviceId, groupCode: r.serviceId ? null : r.groupCode }));
      store.set('hmis.mock.billing', b);
      done(null);
      return (await offline.route('GET', '/api/ipbill/package-master?all=true')).find((x) => x.id === pk.id);
    }
    return err(404, 'Not available in offline test mode: ' + method + ' /api/ipbill/' + parts.slice(2).join('/'));
  });
})();
