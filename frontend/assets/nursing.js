/*
 * Nursing (change 043): shared parts of the nursing screens, and offline test mode.
 *   HMIS.nur.news2(v)                    NEWS2 score of a set of vitals { score, red } (score null unless all six signs)
 *   HMIS.nur.newsBand(score, red)        { key: low|watch|medium|high, label, cls }
 *   HMIS.nur.vitalsDialog(adm)           record vitals (live NEWS2)
 *   HMIS.nur.ioDialog(adm, dir)          add intake or output
 *   HMIS.nur.doseDialog(order, dose)     record a dose: given, held, refused, missed, not available
 *   HMIS.nur.medOrderDialog(adm, setup)  the doctor orders a medicine
 *   HMIS.nur.testOrderDialog(adm)        the doctor orders an investigation or procedure
 *   HMIS.nur.medGridDialog(adm, setup, { canOrder })   medicines and items from the pharmacy as a priced grid (change 054)
 *   HMIS.nur.serviceGridDialog(adm)      investigations and procedures as a priced grid, charged to the IP account
 *   HMIS.nur.balanceHtml(b, after), loadBalance(adm)   the advance strip (advance, charges, patient's share, what is left)
 *   HMIS.nur.assessDialog(adm, kind)     Morse fall scale or Braden scale
 *   HMIS.nur.noteDialog(adm, kind)       nursing note, SBAR handover, doctor's progress note
 *   HMIS.nur.strike(kind, id)            strike off a wrong entry, with a reason
 * Load after hmis.js and emr.js (typeahead). The offline part follows Nursing/NursingService.cs.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  if (!H || H.nur) return;
  const { $, $$, esc, api, ui, store } = H;

  const IO = { ORAL: 'Oral', IV: 'IV fluids', RT_FEED: 'Ryles tube feed', BLOOD: 'Blood and products', OTHER_IN: 'Other intake',
    URINE: 'Urine', DRAIN: 'Drain', VOMIT: 'Vomit', STOOL: 'Stool', RT_ASPIRATE: 'Ryles tube aspirate', OTHER_OUT: 'Other output' };
  const IO_IN = ['ORAL', 'IV', 'RT_FEED', 'BLOOD', 'OTHER_IN'], IO_OUT = ['URINE', 'DRAIN', 'VOMIT', 'STOOL', 'RT_ASPIRATE', 'OTHER_OUT'];
  const DOSE = { GIVEN: 'Given', HELD: 'Held', REFUSED: 'Refused', MISSED: 'Missed', NOT_AVAILABLE: 'Not available', DUE: 'Due now', OVERDUE: 'Overdue', UPCOMING: 'Later' };
  const AVPU = { A: 'Alert', C: 'New confusion', V: 'Responds to voice', P: 'Responds to pain', U: 'Unresponsive' };
  const RISK = { NONE: 'No risk', LOW: 'Low', MODERATE: 'Moderate', HIGH: 'High', VERY_HIGH: 'Very high' };
  const NOTE = { NURSING: 'Nursing note', HANDOVER: 'Shift handover', PROGRESS: 'Doctor\'s progress note' };
  const MORSE = [
    ['history', 'Fallen in the last 3 months', [[0, 'No'], [25, 'Yes']]],
    ['secondary', 'More than one medical diagnosis', [[0, 'No'], [15, 'Yes']]],
    ['aid', 'Walking aid', [[0, 'None, bed rest, or a nurse helps'], [15, 'Crutches, stick or walker'], [30, 'Holds on to furniture']]],
    ['iv', 'IV line or cannula', [[0, 'No'], [20, 'Yes']]],
    ['gait', 'Gait', [[0, 'Normal, bed rest or wheelchair'], [10, 'Weak'], [20, 'Impaired']]],
    ['mental', 'Mental status', [[0, 'Knows own limits'], [15, 'Overestimates or forgets limits']]]];
  const BRADEN = [
    ['sensory', 'Sensory perception', [[1, 'Completely limited'], [2, 'Very limited'], [3, 'Slightly limited'], [4, 'No impairment']]],
    ['moisture', 'Moisture', [[1, 'Constantly moist'], [2, 'Very moist'], [3, 'Occasionally moist'], [4, 'Rarely moist']]],
    ['activity', 'Activity', [[1, 'Bedfast'], [2, 'Chairfast'], [3, 'Walks occasionally'], [4, 'Walks frequently']]],
    ['mobility', 'Mobility', [[1, 'Completely immobile'], [2, 'Very limited'], [3, 'Slightly limited'], [4, 'No limitation']]],
    ['nutrition', 'Nutrition', [[1, 'Very poor'], [2, 'Probably inadequate'], [3, 'Adequate'], [4, 'Excellent']]],
    ['friction', 'Friction and shear', [[1, 'Problem'], [2, 'Potential problem'], [3, 'No apparent problem']]]];
  const DEFAULT_TIMES = { OD: ['08:00'], BD: ['08:00', '20:00'], TDS: ['08:00', '14:00', '20:00'], QID: ['06:00', '12:00', '18:00', '22:00'], HS: ['21:00'],
    Q4H: ['02:00', '06:00', '10:00', '14:00', '18:00', '22:00'], Q6H: ['00:00', '06:00', '12:00', '18:00'], Q8H: ['06:00', '14:00', '22:00'], ALT: ['08:00'], WEEKLY: ['08:00'], SOS: [], STAT: [] };

  /** NEWS2 (Royal College of Physicians 2017, SpO₂ scale 1), same as the server. */
  function news2(v) {
    const n = (x) => (x === '' || x == null || isNaN(Number(x))) ? null : Number(x);
    const rr = n(v.respRate), sp = n(v.spO2), sys = n(v.bpSystolic), pr = n(v.pulse), t = n(v.tempF), avpu = v.consciousness || null;
    if ([rr, sp, sys, pr, t].some((x) => x == null) || !avpu) return { score: null, red: false };
    const c = (t - 32) * 5 / 9;
    const parts = [rr <= 8 ? 3 : rr <= 11 ? 1 : rr <= 20 ? 0 : rr <= 24 ? 2 : 3, sp <= 91 ? 3 : sp <= 93 ? 2 : sp <= 95 ? 1 : 0, v.onOxygen ? 2 : 0,
      sys <= 90 ? 3 : sys <= 100 ? 2 : sys <= 110 ? 1 : sys <= 219 ? 0 : 3, pr <= 40 ? 3 : pr <= 50 ? 1 : pr <= 90 ? 0 : pr <= 110 ? 1 : pr <= 130 ? 2 : 3,
      avpu === 'A' ? 0 : 3, c <= 35 ? 3 : c <= 36 ? 1 : c <= 38 ? 0 : c <= 39 ? 1 : 2];
    return { score: parts.reduce((a, b) => a + b, 0), red: parts.includes(3) };
  }
  function newsBand(score, red) {
    if (score == null) return { key: 'none', label: 'No score', cls: 'nb-none', act: 'Take all six signs for a NEWS2 score' };
    if (score >= 7) return { key: 'high', label: 'High', cls: 'nb-high', act: 'Emergency response: inform the doctor now; monitor continuously' };
    if (score >= 5) return { key: 'medium', label: 'Medium', cls: 'nb-medium', act: 'Urgent response: inform the doctor; vitals every hour' };
    if (red) return { key: 'watch', label: 'Low (one sign at 3)', cls: 'nb-watch', act: 'Inform the doctor; vitals every hour' };
    return { key: 'low', label: 'Low', cls: 'nb-low', act: score === 0 ? 'Vitals every 12 hours' : 'Vitals every 4 hours' };
  }
  const newsChip = (score, red) => { const b = newsBand(score, red); return `<span class="nb ${b.cls}" title="${esc(b.act)}">NEWS2 ${score == null ? '–' : score}</span>`; };
  const hm = (iso) => iso ? new Date(iso).toLocaleTimeString('en-IN', { hour: '2-digit', minute: '2-digit', hour12: false }) : '';
  const dayOfStay = (iso) => Math.floor((Date.now() - new Date(iso)) / 86400000) + 1;
  const ageSex = (r) => { const a = r.dateOfBirth ? H.ageFrom(r.dateOfBirth) : null; return [a ? a.text : '', r.genderCode ? H.lookupName('GENDER', r.genderCode) : ''].filter(Boolean).join(' · '); };
  const localInput = (d) => { d = d ? new Date(d) : new Date(); return new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16); };
  const F = (w, id, label, input, extra) => `<div class="field w${w}"><label for="${id}">${label}</label>${input}${extra || ''}</div>`;
  const grid = (html) => `<div class="fields" style="display:grid;grid-template-columns:repeat(12,1fr);gap:10px 14px">${html}</div>`;
  function markErrors(root, e) {
    $$('.field.invalid', root).forEach((f) => f.classList.remove('invalid'));
    Object.keys((e && e.errors) || {}).forEach((k) => { const el = root.querySelector('#' + CSS.escape('f-' + k)) || root.querySelector(`[data-f="${k}"]`); if (el) { const f = el.closest('.field'); if (f) f.classList.add('invalid'); } });
  }
  const num = (root, id) => { const v = $('#' + id, root).value.trim(); return v === '' ? null : Number(v); };

  /* ================================================================ offline test mode */
  if (H.config.offline) {
    const { offline } = H;
    const KEY = 'hmis.mock.nur', OFF = 330 * 60000, DAY = 86400000;
    const now = () => new Date().toISOString();
    const clean = (v, max) => { const t = String(v ?? '').trim(); return t ? t.slice(0, max) : null; };
    function err(status, message, field) { const e = new Error(message); e.status = status; if (field) e.errors = { [field]: [message] }; throw e; }
    const load = () => store.get(KEY, null) || { medOrders: [], admins: [], orders: [], vitals: [], io: [], assessments: [], notes: [], seq: {} };
    const save = (db) => store.set(KEY, db);
    const next = (db, k) => (db.seq[k] = (db.seq[k] || 0) + 1);
    const ipd = () => store.get('hmis.mock.ipd', null) || { wards: [], rooms: [], beds: [], ns: [], nsUsers: {} };
    const adt = () => store.get('hmis.mock.adt', null) || { admissions: [], beds: [] };
    const opdDb = () => store.get('hmis.mock.opd', null) || { doctors: [], departments: [] };
    const emrDb = () => store.get('hmis.mock.emr', null) || { clinical: {}, drugs: [] };
    const localDate = (ms) => new Date(ms + OFF).toISOString().slice(0, 10);
    const dayStartUtc = (date) => Date.parse(date + 'T00:00:00Z') - OFF;

    function bedOf(a) {
      const rows = adt().beds.filter((x) => x.admissionId === a.id).sort((x, y) => (x.toAt ? 1 : 0) - (y.toAt ? 1 : 0) || String(y.fromAt).localeCompare(String(x.fromAt)));
      const m = ipd(), b = rows[0] ? m.beds.find((x) => x.id === rows[0].bedId) : null, r = b ? m.rooms.find((x) => x.id === b.roomId) : null, w = r ? m.wards.find((x) => x.id === r.wardId) : null;
      const ns = w ? (m.ns || []).find((n) => n.id === w.nursingStationId) : null;
      return { bedId: b ? b.id : null, bedCode: b ? b.code : null, wardName: w ? w.name : null, nursingStationId: w ? w.nursingStationId || null : null, stationName: ns ? ns.name : null };
    }
    function doseTimes(o, from, to) {
      if (o.isPrn) return [];
      const start = Date.parse(o.startAt), end = Math.min(o.endAt ? Date.parse(o.endAt) : Infinity, o.stoppedAt ? Date.parse(o.stoppedAt) : Infinity);
      if (o.isStat) return start >= from && start < to ? [start] : [];
      const out = [], sd = Date.parse(o.startDate + 'T00:00:00Z') / DAY;
      for (let day = Math.floor((from + OFF) / DAY) - 1; day <= Math.floor((to + OFF) / DAY); day++) {
        const n = day - sd; if (n < 0 || n % (o.intervalDays || 1)) continue;
        o.times.slice().sort().forEach((t) => { const [h, mi] = t.split(':').map(Number); const at = day * DAY + (h * 60 + mi) * 60000 - OFF; if (at >= start && at < end && at >= from && at < to) out.push(at); });
      }
      return out;
    }
    const stateOf = (at, t, stat) => t > at + (stat ? 30 : 60) * 60000 ? 'OVERDUE' : t >= at - 3600000 ? 'DUE' : 'UPCOMING';
    const vitalsDue = (last, score, red) => score === undefined ? last : score == null ? last + 4 * 3600000 : score >= 7 ? last + 15 * 60000 : (score >= 5 || red) ? last + 3600000 : score === 0 ? last + 12 * 3600000 : last + 4 * 3600000;
    const doctorName = (id) => (opdDb().doctors.find((d) => d.id === id) || {}).name || null;
    async function myDoctor() { const r = await offline.route('GET', '/api/emr/me').catch(() => null); return r && r.doctor; }
    function tile(db, a) {
      const p = offline.patients().find((x) => x.uhid === a.uhid) || {}, b = bedOf(a), dep = opdDb().departments.find((d) => d.id === a.departmentId) || {};
      const v = db.vitals.filter((x) => x.admissionId === a.id && !x.struckAt).sort((x, y) => y.takenAt.localeCompare(x.takenAt))[0];
      const last = (k) => { const x = db.assessments.filter((y) => y.admissionId === a.id && y.kind === k).sort((m, n) => n.at.localeCompare(m.at))[0]; return x ? x.risk : null; };
      const t = Date.now(), from = t - DAY, to = t + DAY;
      let due = 0, overdue = 0, nextAt = null;
      db.medOrders.filter((o) => o.admissionId === a.id && (o.status === 'ACTIVE' || Date.parse(o.stoppedAt) >= from)).forEach((o) => doseTimes(o, from, to).forEach((at) => {
        if (db.admins.some((x) => x.medOrderId === o.id && !x.struckAt && Date.parse(x.scheduledAt) === at)) return;
        const s = stateOf(at, t, o.isStat); if (s === 'DUE') due++; else if (s === 'OVERDUE') overdue++; else if (!nextAt || at < nextAt) nextAt = at;
      }));
      const dueAt = vitalsDue(v ? Date.parse(v.takenAt) : Date.parse(a.admittedAt), v ? v.news2 : undefined, v ? v.news2Red : false);
      return { admissionId: a.id, ipNo: a.ipNo, uhid: a.uhid, name: [p.firstName, p.middleName, p.lastName].filter(Boolean).join(' '), genderCode: p.gender || null, dateOfBirth: p.dob || null,
        admittedAt: a.admittedAt, diagnosis: a.diagnosis || null, doctorName: doctorName(a.doctorId), departmentName: dep.name || null, bedId: b.bedId, bedCode: b.bedCode, wardName: b.wardName,
        nursingStationId: b.nursingStationId, allergies: (emrDb().clinical[a.uhid] || {}).allergies || null, isMlc: !!a.isMlc, isVip: !!p.isVip,
        vitalsAt: v ? v.takenAt : null, news2: v ? v.news2 : null, news2Red: v ? !!v.news2Red : false, pulse: v ? v.pulse : null, bpSystolic: v ? v.bpSystolic : null, bpDiastolic: v ? v.bpDiastolic : null,
        spO2: v ? v.spO2 : null, tempF: v ? v.tempF : null, fallRisk: last('MORSE'), skinRisk: last('BRADEN'),
        newOrders: db.medOrders.filter((o) => o.admissionId === a.id && o.status === 'ACTIVE' && !o.ackAt).length + db.orders.filter((o) => o.admissionId === a.id && o.status === 'ORDERED' && !o.ackAt).length,
        pendingTests: db.orders.filter((o) => o.admissionId === a.id && o.status === 'ORDERED').length,
        medsDue: due, medsOverdue: overdue, nextDoseAt: nextAt ? new Date(nextAt).toISOString() : null, vitalsDueAt: new Date(dueAt).toISOString(), vitalsOverdue: dueAt < t };
    }
    const adm = (id) => { const a = adt().admissions.find((x) => x.id === Number(id)); if (!a) err(404, 'Admission not found'); return a; };
    const forChart = (id) => { const a = adm(id); if (a.status !== 'ADMITTED') err(409, 'This patient is not admitted any more, so the chart is closed.'); return a; };
    const chartTime = (v, f) => { if (!v) return now(); const t = Date.parse(v); if (t > Date.now() + 300000) err(400, 'The time cannot be in the future', f); if (t < Date.now() - 3 * DAY) err(400, 'Entries older than 3 days cannot be added', f); return new Date(t).toISOString(); };
    const orderDto = (o) => Object.assign({}, o, { frequencyName: ({ OD: 'Once a day', BD: 'Twice a day', TDS: 'Three times a day', QID: 'Four times a day', HS: 'At bedtime', Q4H: 'Every 4 hours', Q6H: 'Every 6 hours', Q8H: 'Every 8 hours', ALT: 'Alternate days', WEEKLY: 'Once a week', SOS: 'When needed (SOS)', STAT: 'Once, immediately' })[o.frequencyCode] || o.frequencyCode, doctorName: doctorName(o.doctorId), timesText: o.times.join(',') });
    const NOALLERGY = ['NKDA', 'NIL', 'NONE', 'NO', 'NA', 'N/A', 'NOT KNOWN', 'NO KNOWN DRUG ALLERGY', 'NO KNOWN ALLERGY'];
    function allergyMatch(al, drug, generic) {
      const a = String(al || '').trim(); if (!a || NOALLERGY.includes(a.toUpperCase())) return null;
      const hay = (drug + ' ' + (generic || '')).toLowerCase(), words = hay.split(/[\s+(),]+/).filter((w) => w.length >= 4);
      const hits = a.split(/[,;/\n]/).map((x) => x.trim()).filter(Boolean).filter((x) => x.split(/\s+/).some((w) => w.length >= 4 && hay.includes(w.toLowerCase())) || words.some((w) => x.toLowerCase().includes(w)));
      return hits.length ? hits.join(', ') : null;
    }
    function score(kind, items) {
      const def = kind === 'MORSE' ? MORSE : BRADEN; let s = 0;
      def.forEach(([k, , opts]) => { const v = Number(items[k]); if (items[k] == null || !opts.some((o) => o[0] === v)) err(400, 'Answer every question', k); s += v; });
      const risk = kind === 'MORSE' ? (s >= 45 ? 'HIGH' : s >= 25 ? 'MODERATE' : 'LOW') : (s <= 9 ? 'VERY_HIGH' : s <= 12 ? 'HIGH' : s <= 14 ? 'MODERATE' : s <= 18 ? 'LOW' : 'NONE');
      return { score: s, risk };
    }

    offline.handlers.push(async ({ method, parts, q, body, who }) => {
      if (parts[1] !== 'nursing' || parts[2] === 'forms') return offline.PASS;
      const db = load(); body = body || {};
      const done = (r) => { save(db); return r; };
      const p2 = parts[2] || '', p3 = parts[3] || '';
      const aid = Number(q.get('admissionId') || body.admissionId);
      const all = () => adt().admissions.filter((a) => a.status === 'ADMITTED');

      if (p2 === 'setup') return { frequencies: Object.keys(DEFAULT_TIMES).map((c) => ({ code: c, name: orderDto({ frequencyCode: c, times: [] }).frequencyName })),
        routes: (window.HMIS_LOOKUPS.lookups.MED_ROUTE || []).map((x) => ({ code: x.code, name: x.name })), defaultTimes: DEFAULT_TIMES, ioIn: IO_IN, ioOut: IO_OUT,
        adminStatuses: ['GIVEN', 'HELD', 'REFUSED', 'MISSED', 'NOT_AVAILABLE'], me: { canChart: true, canOrder: true, isAdmin: true, allStations: true, stations: null, doctor: await myDoctor() } };
      if (p2 === 'stations') {
        const m = ipd();
        return (m.ns || []).filter((n) => n.active !== false).map((n) => ({ id: n.id, code: n.code, name: n.name, phone: n.phone || null, mine: false,
          patients: all().filter((a) => bedOf(a).nursingStationId === n.id).length })).sort((a, b) => a.name.localeCompare(b.name));
      }
      if (p2 === 'board') {
        let list = all();
        if (q.get('mine') === '1') { const d = await myDoctor(); if (!d) err(400, 'Your login is not linked to a doctor.', 'mine'); list = list.filter((a) => a.doctorId === d.id); }
        else if (q.get('stationId')) list = list.filter((a) => bedOf(a).nursingStationId === Number(q.get('stationId')));
        const tiles = list.map((a) => tile(db, a)).sort((x, y) => String(x.wardName).localeCompare(String(y.wardName)) || String(x.bedCode).localeCompare(String(y.bedCode)));
        for (const t of tiles) {
          const st = await offline.route('GET', '/api/nursing/forms/status?admissionId=' + t.admissionId).catch(() => []);
          t.formsDue = st.filter((x) => x.state === 'DUE').length; t.formsOverdue = st.filter((x) => x.state === 'OVERDUE').length; t.signPending = st.reduce((n, x) => n + x.countersignPending, 0);
        }
        return tiles;
      }
      if (p2 === 'patient') {
        const a = adm(aid), b = bedOf(a);
        return { patient: tile(db, a), status: a.status, chronic: (emrDb().clinical[a.uhid] || {}).chronicConditions || null, stationName: b.stationName, mayChart: a.status === 'ADMITTED', mayOrder: a.status === 'ADMITTED' };
      }
      if (p2 === 'vitals' && method === 'GET') { adm(aid); const from = Date.now() - (Number(q.get('hours')) || 72) * 3600000;
        return db.vitals.filter((v) => v.admissionId === aid && Date.parse(v.takenAt) >= from).sort((x, y) => y.takenAt.localeCompare(x.takenAt)); }
      if (p2 === 'vitals') {
        const e = {}, rng = (k, lo, hi, what) => { const v = body[k]; if (v != null && (v < lo || v > hi)) e[k] = [`${what}: ${lo} to ${hi}`]; };
        rng('pulse', 20, 250, 'Pulse'); rng('bpSystolic', 40, 300, 'Systolic BP'); rng('bpDiastolic', 20, 200, 'Diastolic BP'); rng('respRate', 4, 80, 'Respiratory rate'); rng('spO2', 50, 100, 'SpO₂');
        rng('tempF', 90, 110, 'Temperature °F'); rng('painScore', 0, 10, 'Pain score'); rng('rbs', 10, 999, 'RBS mg/dL'); rng('weightKg', 0.3, 300, 'Weight kg');
        if ((body.bpSystolic == null) !== (body.bpDiastolic == null)) e.bpDiastolic = ['Enter both numbers of the BP'];
        else if (body.bpSystolic != null && body.bpSystolic <= body.bpDiastolic) e.bpDiastolic = ['The lower BP number must be below the upper one'];
        if (Object.keys(e).length) { const x = new Error(Object.values(e)[0][0]); x.status = 400; x.errors = e; throw x; }
        if (['pulse', 'bpSystolic', 'respRate', 'spO2', 'tempF', 'consciousness', 'painScore', 'rbs', 'weightKg'].every((k) => body[k] == null)) err(400, 'Enter at least one reading', 'pulse');
        forChart(aid);
        const n = news2(body);
        const v = { id: next(db, 'v'), admissionId: aid, takenAt: chartTime(body.takenAt, 'takenAt'), pulse: body.pulse ?? null, bpSystolic: body.bpSystolic ?? null, bpDiastolic: body.bpDiastolic ?? null,
          respRate: body.respRate ?? null, spO2: body.spO2 ?? null, onOxygen: !!body.onOxygen, oxygenLpm: body.onOxygen ? body.oxygenLpm ?? null : null, tempF: body.tempF ?? null,
          consciousness: body.consciousness || null, painScore: body.painScore ?? null, rbs: body.rbs ?? null, weightKg: body.weightKg ?? null, news2: n.score, news2Red: n.red, note: clean(body.note, 200), by: who };
        db.vitals.push(v); return done(v);
      }
      if (p2 === 'med-orders' && method === 'GET') { adm(aid); return db.medOrders.filter((o) => o.admissionId === aid).sort((x, y) => (x.status === 'ACTIVE' ? 0 : 1) - (y.status === 'ACTIVE' ? 0 : 1) || y.orderedAt.localeCompare(x.orderedAt)).map(orderDto); }
      if (p2 === 'med-orders' && p3 === 'stop') {
        const o = db.medOrders.find((x) => x.id === Number(q.get('id'))); if (!o) err(404, 'Order not found');
        const why = clean(body.text, 200); if (!why) err(400, 'Give the reason for stopping', 'text');
        forChart(o.admissionId); if (o.status !== 'ACTIVE') err(409, 'This order is already stopped.');
        Object.assign(o, { status: 'STOPPED', stoppedAt: now(), stoppedBy: who, stopReason: why }); return done({ ok: true });
      }
      if (p2 === 'med-orders') {
        const e = {}; const name0 = clean(body.drugName, 150), dose = clean(body.dose, 40), route = String(body.routeCode || '').toUpperCase(), freq = String(body.frequencyCode || '').toUpperCase();
        if (!name0 && !body.drugId) e.drugName = ['Choose the medicine']; if (!dose) e.dose = ['Enter the dose, e.g. 500 mg or 1 tab'];
        if (!route) e.routeCode = ['Choose the route']; if (!DEFAULT_TIMES[freq]) e.frequencyCode = ['Choose how often'];
        if (body.days != null && (body.days < 1 || body.days > 90)) e.days = ['Days: 1 to 90, or empty until stopped'];
        if (Object.keys(e).length) { const x = new Error(Object.values(e)[0][0]); x.status = 400; x.errors = e; throw x; }
        const stat = freq === 'STAT', prn = freq === 'SOS';
        let times = [];
        if (!stat && !prn) {
          const given = (body.times || []).map((t) => String(t).trim()).filter(Boolean);
          (given.length ? given : DEFAULT_TIMES[freq]).forEach((t) => { if (!/^([01]?\d|2[0-3]):[0-5]\d$/.test(t)) err(400, `'${t}' is not a time like 08:00`, 'times'); const v = t.padStart(5, '0'); if (!times.includes(v)) times.push(v); });
          if (!times.length) err(400, 'Enter the times of the doses, e.g. 08:00, 20:00', 'times');
        }
        const a = forChart(aid);
        const drug = body.drugId ? (emrDb().drugs || []).find((d) => d.id === Number(body.drugId)) : null;
        const name = drug ? drug.name : name0, generic = drug ? drug.generic || null : clean(body.generic, 250);
        const al = allergyMatch((emrDb().clinical[a.uhid] || {}).allergies, name, generic), why = clean(body.allergyOverride, 200);
        if (al && !why) err(400, `Allergy recorded: ${al}. Give the reason to order ${name} anyway, or choose another medicine.`, 'allergyOverride');
        if (!stat && db.medOrders.some((o) => o.admissionId === aid && o.status === 'ACTIVE' && !o.isStat && o.drugName === name && o.routeCode === route)) err(409, `${name} (${route}) is already ordered for this patient. Stop that order first to change it.`);
        const startMs = stat || !body.startAt ? Date.now() : Date.parse(body.startAt), d = await myDoctor();
        const startDate = localDate(startMs);
        const o = { id: next(db, 'mo'), admissionId: aid, drugId: drug ? drug.id : null, drugName: name, generic, dose, routeCode: route, frequencyCode: freq, intervalDays: freq === 'ALT' ? 2 : freq === 'WEEKLY' ? 7 : 1,
          isPrn: prn, prnReason: prn ? clean(body.prnReason, 100) : null, isStat: stat, startAt: new Date(startMs).toISOString(), startDate,
          endAt: body.days && !stat ? new Date(dayStartUtc(startDate) + body.days * DAY).toISOString() : null, instructions: clean(body.instructions, 200), allergyOverride: al ? why : null,
          doctorId: d ? d.id : null, status: 'ACTIVE', orderedAt: now(), orderedBy: who, ackAt: null, ackBy: null, stoppedAt: null, stoppedBy: null, stopReason: null, times };
        db.medOrders.push(o); return done(Object.assign(orderDto(o), { times }));
      }
      if (p2 === 'mar' && method === 'GET') {
        adm(aid);
        const date = q.get('date') || localDate(Date.now()), from = dayStartUtc(date), to = from + DAY, t = Date.now();
        const orders = db.medOrders.filter((o) => o.admissionId === aid && Date.parse(o.startAt) < to && (o.status === 'ACTIVE' || Date.parse(o.stoppedAt) >= from))
          .sort((x, y) => (y.isStat - x.isStat) || (x.isPrn - y.isPrn) || x.orderedAt.localeCompare(y.orderedAt)).map((o) => {
            const mine = db.admins.filter((x) => x.medOrderId === o.id);
            const dto = (x) => ({ at: x.scheduledAt, state: x.status, adminId: x.id, givenAt: x.givenAt, dose: x.dose, note: x.note, by: x.by });
            const doses = doseTimes(o, from, to).map((at) => {
              const live = mine.find((x) => !x.struckAt && Date.parse(x.scheduledAt) === at);
              const d = live ? dto(live) : { at: new Date(at).toISOString(), state: stateOf(at, t, o.isStat) };
              const struck = mine.filter((x) => x.struckAt && Date.parse(x.scheduledAt) === at).map(dto); if (struck.length) d.struck = struck;
              return d;
            });
            return Object.assign(orderDto(o), { doses, prnGiven: mine.filter((x) => !x.scheduledAt && !x.struckAt && Date.parse(x.givenAt) >= from && Date.parse(x.givenAt) < to).map(dto) });
          });
        return { date, orders };
      }
      if (p2 === 'mar') {
        const st = String(body.status || '').toUpperCase(); if (!['GIVEN', 'HELD', 'REFUSED', 'MISSED', 'NOT_AVAILABLE'].includes(st)) err(400, 'Choose given, held, refused, missed or not available', 'status');
        const note = clean(body.note, 300); if (st !== 'GIVEN' && !note) err(400, 'Give the reason', 'note');
        const o = db.medOrders.find((x) => x.id === Number(body.medOrderId)); if (!o) err(404, 'Order not found');
        forChart(o.admissionId);
        const givenAt = chartTime(body.givenAt, 'givenAt');
        if (!body.scheduledAt) {
          if (!o.isPrn) err(400, 'Choose the dose', 'scheduledAt'); if (st !== 'GIVEN') err(400, 'An SOS dose is recorded only when given', 'status'); if (o.status !== 'ACTIVE') err(409, 'This order is stopped.');
        } else {
          const at = Date.parse(body.scheduledAt);
          if (!doseTimes(o, at - 60000, at + 60000).includes(at)) err(400, 'There is no dose of this medicine at that time', 'scheduledAt');
          if (st === 'GIVEN' && at > Date.now() + 3600000) err(400, 'This dose is not due yet: it can be given from an hour before its time', 'scheduledAt');
          if (st === 'MISSED' && at > Date.now()) err(400, 'A dose can be marked missed only after its time', 'status');
          if (db.admins.some((x) => x.medOrderId === o.id && !x.struckAt && Date.parse(x.scheduledAt) === at)) err(409, 'This dose is already recorded. Refresh the chart.');
        }
        const x = { id: next(db, 'ma'), medOrderId: o.id, scheduledAt: body.scheduledAt ? new Date(Date.parse(body.scheduledAt)).toISOString() : null, status: st, givenAt, dose: clean(body.dose, 40) || o.dose, note, by: who, recordedAt: now() };
        db.admins.push(x); return done({ id: x.id });
      }
      if (p2 === 'orders' && method === 'GET' && !p3) { adm(aid); return db.orders.filter((o) => o.admissionId === aid).sort((x, y) => (x.status === 'ORDERED' ? 0 : 1) - (y.status === 'ORDERED' ? 0 : 1) || y.orderedAt.localeCompare(x.orderedAt)).map((o) => Object.assign({}, o, { doctorName: doctorName(o.doctorId) })); }
      if (p2 === 'orders' && !p3) {
        const pri = String(body.priority || 'ROUTINE').toUpperCase(); if (!['ROUTINE', 'URGENT', 'STAT'].includes(pri)) err(400, 'Routine, urgent or STAT', 'priority');
        const svc = await offline.route('GET', '/api/emr/orderables?limit=100').then((l) => l.find((s) => s.id === Number(body.serviceId))).catch(() => null);
        if (!svc) err(400, 'Choose the investigation or procedure', 'serviceId');
        forChart(aid);
        if (db.orders.some((o) => o.admissionId === aid && o.serviceId === svc.id && o.status === 'ORDERED')) err(409, `${svc.name} is already ordered and not done yet.`);
        const d = await myDoctor();
        const o = { id: next(db, 'o'), admissionId: aid, serviceId: svc.id, serviceName: svc.name, groupCode: svc.groupCode, groupName: svc.groupName || null, qty: body.qty || 1, priority: pri, remarks: clean(body.remarks, 200),
          doctorId: d ? d.id : null, status: 'ORDERED', orderedAt: now(), orderedBy: who, ackAt: null, ackBy: null, doneAt: null, doneBy: null, doneNote: null, cancelledAt: null, cancelledBy: null, cancelReason: null };
        db.orders.push(o); return done(Object.assign({}, o, { doctorName: d ? d.name : null }));
      }
      if (p2 === 'orders' && (p3 === 'done' || p3 === 'cancel')) {
        const o = db.orders.find((x) => x.id === Number(q.get('id'))); if (!o) err(404, 'Order not found');
        forChart(o.admissionId); if (o.status !== 'ORDERED') err(409, 'This order is already done or cancelled.');
        if (p3 === 'done') Object.assign(o, { status: 'DONE', doneAt: now(), doneBy: who, doneNote: clean(body.text, 200), ackAt: o.ackAt || now(), ackBy: o.ackBy || who });
        else { const why = clean(body.text, 200); if (!why) err(400, 'Give the reason for cancelling', 'text'); Object.assign(o, { status: 'CANCELLED', cancelledAt: now(), cancelledBy: who, cancelReason: why }); }
        return done({ ok: true });
      }
      if (p2 === 'ack') {
        forChart(aid); let n = 0;
        db.medOrders.filter((o) => o.admissionId === aid && o.status === 'ACTIVE' && !o.ackAt).forEach((o) => { o.ackAt = now(); o.ackBy = who; n++; });
        db.orders.filter((o) => o.admissionId === aid && o.status === 'ORDERED' && !o.ackAt).forEach((o) => { o.ackAt = now(); o.ackBy = who; n++; });
        return done({ acknowledged: n });
      }
      if (p2 === 'io' && method === 'GET') {
        adm(aid);
        const local = new Date(Date.now() + OFF), date = q.get('date') || (local.getUTCHours() < 8 ? localDate(Date.now() - DAY) : localDate(Date.now()));
        const from = dayStartUtc(date) + 8 * 3600000, to = from + DAY;
        const rows = db.io.filter((x) => x.admissionId === aid && Date.parse(x.at) >= from && Date.parse(x.at) < to).sort((x, y) => x.at.localeCompare(y.at));
        const live = rows.filter((x) => !x.struckAt), shift = (iso) => { const h = new Date(Date.parse(iso) + OFF).getUTCHours(); return h >= 8 && h < 14 ? 'MORNING' : h >= 14 && h < 20 ? 'EVENING' : 'NIGHT'; };
        const sum = (f) => live.filter(f).reduce((s, x) => s + x.volumeMl, 0);
        const intake = sum((x) => x.direction === 'IN'), output = sum((x) => x.direction === 'OUT');
        const cats = {}; live.forEach((x) => { cats[x.category] = cats[x.category] || { category: x.category, direction: x.direction, ml: 0 }; cats[x.category].ml += x.volumeMl; });
        return { date, from: new Date(from).toISOString(), to: new Date(to).toISOString(), rows, byCategory: Object.values(cats), intake, output, balance: intake - output,
          shifts: ['MORNING', 'EVENING', 'NIGHT'].map((s) => ({ shift: s, intake: sum((x) => x.direction === 'IN' && shift(x.at) === s), output: sum((x) => x.direction === 'OUT' && shift(x.at) === s) })) };
      }
      if (p2 === 'io') {
        const cat = String(body.category || '').toUpperCase(), dir = IO_IN.includes(cat) ? 'IN' : IO_OUT.includes(cat) ? 'OUT' : err(400, 'Choose what was taken in or put out', 'category');
        if (!(body.volumeMl >= 1 && body.volumeMl <= 10000)) err(400, 'Volume: 1 to 10000 ml', 'volumeMl');
        forChart(aid);
        const x = { id: next(db, 'io'), admissionId: aid, at: chartTime(body.at, 'at'), direction: dir, category: cat, volumeMl: Math.round(body.volumeMl), note: clean(body.note, 200), by: who, recordedAt: now() };
        db.io.push(x); return done(x);
      }
      if (p2 === 'assessments' && method === 'GET') { adm(aid); return db.assessments.filter((x) => x.admissionId === aid).sort((x, y) => y.at.localeCompare(x.at)); }
      if (p2 === 'assessments') {
        const kind = String(body.kind || '').toUpperCase(); if (!['MORSE', 'BRADEN'].includes(kind)) err(400, 'Choose the assessment', 'kind');
        const s = score(kind, body.items || {}); forChart(aid);
        const x = { id: next(db, 'as'), admissionId: aid, kind, data: JSON.stringify(body.items), score: s.score, risk: s.risk, at: now(), by: who };
        db.assessments.push(x); return done(x);
      }
      if (p2 === 'notes' && method === 'GET') { adm(aid); const k = q.get('kind'); return db.notes.filter((x) => x.admissionId === aid && (!k || x.kind === k)).sort((x, y) => y.at.localeCompare(x.at)); }
      if (p2 === 'notes') {
        const kind = String(body.kind || 'NURSING').toUpperCase(); if (!NOTE[kind]) err(400, 'Nursing note, handover or progress note', 'kind');
        let text, data = null;
        if (kind === 'HANDOVER') {
          const s = clean(body.situation, 1000), b = clean(body.background, 1000), a = clean(body.assessment, 1000), r = clean(body.recommendation, 1000);
          if (!s && !a && !r) err(400, 'Write the situation, your assessment and what the next shift should do', 'situation');
          data = JSON.stringify({ situation: s, background: b, assessment: a, recommendation: r });
          text = [['S', s], ['B', b], ['A', a], ['R', r]].filter((x) => x[1]).map((x) => x[0] + ': ' + x[1]).join('\n');
        } else { text = clean(body.text, 4000); if (!text) err(400, 'Write the note', 'text'); }
        forChart(aid);
        const x = { id: next(db, 'n'), admissionId: aid, kind, text, data, at: now(), by: who };
        db.notes.push(x); return done(x);
      }
      if (p2 === 'strike') {
        const kind = q.get('kind'), id = Number(q.get('id')), list = { vitals: db.vitals, io: db.io, mar: db.admins, note: db.notes }[kind];
        if (!list) err(400, 'Unknown entry', 'kind');
        const why = clean(body.text, 200); if (!why) err(400, 'Give the reason, e.g. entered for the wrong patient', 'text');
        const x = list.find((y) => y.id === id); if (!x) err(404, 'Entry not found'); if (x.struckAt) err(409, 'This entry is already struck off.');
        Object.assign(x, { struckAt: now(), struckBy: who, struckReason: why }); return done({ ok: true });
      }
      err(404, 'Not found');
    });
  }

  /* ================================================================ dialogs */

  function vitalsDialog(adm) {
    const body = document.createElement('div');
    body.innerHTML = grid(
      F(3, 'f-pulse', 'Pulse /min', '<input id="f-pulse" type="number" inputmode="numeric" min="20" max="250">')
      + F(3, 'f-bpSystolic', 'BP mmHg', '<div class="nur-bp"><input id="f-bpSystolic" type="number" inputmode="numeric" min="40" max="300" placeholder="upper"><span>/</span><input id="f-bpDiastolic" data-f="bpDiastolic" type="number" inputmode="numeric" min="20" max="200" placeholder="lower"></div>')
      + F(3, 'f-respRate', 'Resp. rate /min', '<input id="f-respRate" type="number" inputmode="numeric" min="4" max="80">')
      + F(3, 'f-tempF', 'Temperature °F', '<input id="f-tempF" type="number" inputmode="decimal" step="0.1" min="90" max="110">')
      + F(3, 'f-spO2', 'SpO₂ %', '<input id="f-spO2" type="number" inputmode="numeric" min="50" max="100">')
      + F(3, 'f-onOxygen', 'Oxygen', '<label class="check"><input id="f-onOxygen" type="checkbox"> On oxygen</label>')
      + F(2, 'f-oxygenLpm', 'L/min', '<input id="f-oxygenLpm" type="number" inputmode="decimal" step="0.5" min="0" max="60" disabled>')
      + F(4, 'f-consciousness', 'Consciousness (ACVPU)', `<select id="f-consciousness"><option value="">Not checked</option>${Object.entries(AVPU).map(([k, l]) => `<option value="${k}">${k} · ${esc(l)}</option>`).join('')}</select>`)
      + F(3, 'f-painScore', 'Pain 0–10', '<input id="f-painScore" type="number" inputmode="numeric" min="0" max="10">')
      + F(3, 'f-rbs', 'RBS mg/dL', '<input id="f-rbs" type="number" inputmode="numeric" min="10" max="999">')
      + F(3, 'f-weightKg', 'Weight kg', '<input id="f-weightKg" type="number" inputmode="decimal" step="0.1" min="0.3" max="300">')
      + F(3, 'f-takenAt', 'Taken at', `<input id="f-takenAt" type="datetime-local" value="${localInput()}">`)
      + F(12, 'f-note', 'Note', '<input id="f-note" type="text" maxlength="200" placeholder="e.g. informed Dr. on duty">'))
      + '<div class="nur-news" id="n-live" aria-live="polite"></div>';
    const read = () => ({ admissionId: adm.admissionId, pulse: num(body, 'f-pulse'), bpSystolic: num(body, 'f-bpSystolic'), bpDiastolic: num(body, 'f-bpDiastolic'), respRate: num(body, 'f-respRate'),
      spO2: num(body, 'f-spO2'), onOxygen: $('#f-onOxygen', body).checked, oxygenLpm: num(body, 'f-oxygenLpm'), tempF: num(body, 'f-tempF'), consciousness: $('#f-consciousness', body).value || null,
      painScore: num(body, 'f-painScore'), rbs: num(body, 'f-rbs'), weightKg: num(body, 'f-weightKg'), takenAt: $('#f-takenAt', body).value ? new Date($('#f-takenAt', body).value).toISOString() : null,
      note: $('#f-note', body).value.trim() || null });
    const live = () => {
      $('#f-oxygenLpm', body).disabled = !$('#f-onOxygen', body).checked;
      const n = news2(read()), b = newsBand(n.score, n.red);
      $('#n-live', body).innerHTML = `${newsChip(n.score, n.red)} <b>${esc(b.label)}</b> <span>${esc(b.act)}</span>`;
      $('#n-live', body).className = 'nur-news ' + b.cls;
    };
    body.addEventListener('input', live); body.addEventListener('change', live); live();
    const d = ui.dialog({ title: 'Vitals · ' + adm.name + (adm.bedCode ? ' · ' + adm.bedCode : ''), body, wide: true, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Save vitals', value: 'save', primary: true }] });
    let out = null;
    d.beforeClose = (b) => b !== 'save' || api.post('/api/nursing/vitals', read()).then((r) => { out = r; ui.toast('Vitals saved' + (r.news2 != null ? ' · NEWS2 ' + r.news2 : '')); return true; })
      .catch((e) => { markErrors(body, e); ui.toast(e.message, 'error'); return false; });
    setTimeout(() => $('#f-pulse', body).focus(), 50);
    return d.result.then(() => out);
  }

  function ioDialog(adm, dir) {
    const cats = dir === 'OUT' ? IO_OUT : IO_IN;
    const body = document.createElement('div');
    body.innerHTML = `<div class="nur-cats" id="f-category">${cats.map((c, i) => `<label><input type="radio" name="io-cat" value="${c}" ${i === 0 ? 'checked' : ''}><span>${esc(IO[c])}</span></label>`).join('')}</div>`
      + grid(F(4, 'f-volumeMl', 'Volume ml<span class="req">*</span>', '<input id="f-volumeMl" type="number" inputmode="numeric" min="1" max="10000" step="10">')
        + F(4, 'f-at', 'At', `<input id="f-at" type="datetime-local" value="${localInput()}">`)
        + F(12, 'f-note', 'Note', `<input id="f-note" type="text" maxlength="200" placeholder="${dir === 'OUT' ? 'e.g. colour, catheter' : 'e.g. NS 500 ml at 100 ml/h'}">`))
      + `<div class="nur-quick">${[50, 100, 150, 200, 250, 500].map((v) => `<button type="button" class="btn btn-sm" data-ml="${v}">${v} ml</button>`).join('')}</div>`;
    $$('[data-ml]', body).forEach((b) => b.addEventListener('click', () => { $('#f-volumeMl', body).value = b.dataset.ml; }));
    const d = ui.dialog({ title: (dir === 'OUT' ? 'Output · ' : 'Intake · ') + adm.name, body, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Add', value: 'save', primary: true }] });
    let out = null;
    d.beforeClose = (b) => {
      if (b !== 'save') return true;
      const at = $('#f-at', body).value;
      return api.post('/api/nursing/io', { admissionId: adm.admissionId, category: $('input[name="io-cat"]:checked', body).value, volumeMl: num(body, 'f-volumeMl'), at: at ? new Date(at).toISOString() : null, note: $('#f-note', body).value.trim() || null })
        .then((r) => { out = r; ui.toast((dir === 'OUT' ? 'Output' : 'Intake') + ' added'); return true; }).catch((e) => { markErrors(body, e); ui.toast(e.message, 'error'); return false; });
    };
    setTimeout(() => $('#f-volumeMl', body).focus(), 50);
    return d.result.then(() => out);
  }

  function doseDialog(order, dose) {
    const prn = !dose;
    const body = document.createElement('div');
    const opts = prn ? ['GIVEN'] : ['GIVEN', 'HELD', 'REFUSED', 'NOT_AVAILABLE', 'MISSED'];
    body.innerHTML = `<div class="nur-dose-head"><b>${esc(order.drugName)}</b> ${esc(order.dose)} · ${esc(order.routeCode)} · ${esc(order.frequencyName || order.frequencyCode)}
        ${order.instructions ? `<div class="help">${esc(order.instructions)}</div>` : ''}${order.allergyOverride ? `<div class="alert alert-danger">Allergy override by the doctor: ${esc(order.allergyOverride)}</div>` : ''}
        ${prn ? `<div class="help">When needed${order.prnReason ? ': ' + esc(order.prnReason) : ''}</div>` : `<div class="help">Dose of ${hm(dose.at)}</div>`}</div>
      <div class="nur-cats" id="f-status">${opts.map((s, i) => `<label class="st-${s.toLowerCase()}"><input type="radio" name="d-st" value="${s}" ${i === 0 ? 'checked' : ''}><span>${esc(DOSE[s])}</span></label>`).join('')}</div>`
      + grid(F(4, 'f-dose', 'Dose given', `<input id="f-dose" type="text" maxlength="40" value="${esc(order.dose)}">`)
        + F(4, 'f-givenAt', 'At', `<input id="f-givenAt" type="datetime-local" value="${localInput()}">`)
        + F(12, 'f-note', 'Note <span id="n-req" class="req" hidden>*</span>', '<input id="f-note" type="text" maxlength="300" placeholder="Site, or why it was not given">'));
    const sync = () => { const st = $('input[name="d-st"]:checked', body).value; $('#n-req', body).hidden = st === 'GIVEN'; $('#f-dose', body).disabled = st !== 'GIVEN'; };
    $$('input[name="d-st"]', body).forEach((x) => x.addEventListener('change', sync)); sync();
    const d = ui.dialog({ title: prn ? 'SOS dose' : 'Medicine dose', body, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Record', value: 'save', primary: true }] });
    let out = null;
    d.beforeClose = (b) => {
      if (b !== 'save') return true;
      const at = $('#f-givenAt', body).value;
      return api.post('/api/nursing/mar', { medOrderId: order.id, scheduledAt: prn ? null : dose.at, status: $('input[name="d-st"]:checked', body).value, dose: $('#f-dose', body).value.trim() || null,
        givenAt: at ? new Date(at).toISOString() : null, note: $('#f-note', body).value.trim() || null })
        .then((r) => { out = r; ui.toast('Recorded'); return true; }).catch((e) => { markErrors(body, e); ui.toast(e.message, 'error'); return false; });
    };
    return d.result.then(() => out);
  }

  async function medOrderDialog(adm, setup) {
    const body = document.createElement('div');
    const freqs = (setup.frequencies || []), routes = setup.routes || [];
    body.innerHTML = (adm.allergies ? `<div class="alert alert-danger" style="margin-bottom:10px">Allergies: <b>${esc(adm.allergies)}</b></div>` : '')
      + grid(F(12, 'f-drugName', 'Medicine<span class="req">*</span>', '<input id="f-drugName" type="text" autocomplete="off" placeholder="Type the name or generic">', '<div class="help" id="m-gen"></div>')
      + F(3, 'f-dose', 'Dose<span class="req">*</span>', '<input id="f-dose" type="text" maxlength="40" placeholder="500 mg">')
      + F(3, 'f-routeCode', 'Route<span class="req">*</span>', `<select id="f-routeCode"><option value="">Choose</option>${routes.map((r) => `<option value="${esc(r.code)}">${esc(r.name)}</option>`).join('')}</select>`)
      + F(3, 'f-frequencyCode', 'How often<span class="req">*</span>', `<select id="f-frequencyCode"><option value="">Choose</option>${freqs.map((f) => `<option value="${esc(f.code)}">${esc(f.code)} · ${esc(f.name)}</option>`).join('')}</select>`)
      + F(3, 'f-days', 'Days', '<input id="f-days" type="number" min="1" max="90" placeholder="until stopped">')
      + F(6, 'f-times', 'Dose times', '<input id="f-times" type="text" placeholder="08:00, 20:00">', '<div class="help">Set from how often; change if needed</div>')
      + F(6, 'f-startAt', 'Start', `<input id="f-startAt" type="datetime-local" value="${localInput()}">`)
      + F(12, 'f-prnReason', 'Give when', '<input id="f-prnReason" type="text" maxlength="100" placeholder="e.g. fever above 100 °F, pain score above 4">')
      + F(12, 'f-instructions', 'Instructions', '<input id="f-instructions" type="text" maxlength="200" placeholder="e.g. dilute in 100 ml NS over 30 min; check BP before">')
      + F(12, 'f-allergyOverride', 'Reason to order despite the allergy', '<input id="f-allergyOverride" type="text" maxlength="200">'));
    let drug = null;
    const sync = () => {
      const f = $('#f-frequencyCode', body).value;
      $('#f-prnReason', body).closest('.field').hidden = f !== 'SOS';
      $('#f-times', body).closest('.field').hidden = f === 'SOS' || f === 'STAT';
      $('#f-days', body).closest('.field').hidden = f === 'STAT';
      $('#f-startAt', body).closest('.field').hidden = f === 'STAT';
    };
    $('#f-allergyOverride', body).closest('.field').hidden = true;
    $('#f-frequencyCode', body).addEventListener('change', () => { const f = $('#f-frequencyCode', body).value; $('#f-times', body).value = ((setup.defaultTimes || DEFAULT_TIMES)[f] || []).join(', '); sync(); });
    sync();
    if (H.emr && H.emr.typeahead) H.emr.typeahead($('#f-drugName', body), { fetch: H.emr.findDrugs,
      render: (x) => `<span class="ta-row"><strong>${esc(x.name)}</strong><span class="pp-meta">${esc(H.emr.drugMeta(x))}</span></span>`,
      onPick: async (x) => { x = await H.emr.resolveDrug(x); if (!x) return; drug = x; $('#f-drugName', body).value = x.name; $('#m-gen', body).textContent = x.generic || '';
        if (x.defaultDose) $('#f-dose', body).value = x.defaultDose; if (x.defaultRoute) $('#f-routeCode', body).value = x.defaultRoute;
        if (x.defaultFrequency) { $('#f-frequencyCode', body).value = x.defaultFrequency; $('#f-frequencyCode', body).dispatchEvent(new Event('change')); } },
      onEnterText: (t) => { drug = null; $('#f-drugName', body).value = t; $('#m-gen', body).textContent = 'Not in the drug list: typed as written'; } });
    $('#f-drugName', body).addEventListener('input', () => { if (drug && $('#f-drugName', body).value !== drug.name) { drug = null; $('#m-gen', body).textContent = ''; } });
    const d = ui.dialog({ title: 'Order a medicine · ' + adm.name, body, wide: true, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Order', value: 'save', primary: true }] });
    let out = null;
    d.beforeClose = (b) => {
      if (b !== 'save') return true;
      const st = $('#f-startAt', body).value;
      return api.post('/api/nursing/med-orders', { admissionId: adm.admissionId, drugId: drug ? drug.id : null, drugName: $('#f-drugName', body).value.trim() || null, generic: drug ? drug.generic : null,
        dose: $('#f-dose', body).value.trim() || null, routeCode: $('#f-routeCode', body).value || null, frequencyCode: $('#f-frequencyCode', body).value || null,
        times: $('#f-times', body).value.split(/[,\s]+/).filter(Boolean), days: num(body, 'f-days'), startAt: st ? new Date(st).toISOString() : null,
        prnReason: $('#f-prnReason', body).value.trim() || null, instructions: $('#f-instructions', body).value.trim() || null, allergyOverride: $('#f-allergyOverride', body).value.trim() || null })
        .then((r) => { out = r; ui.toast(r.drugName + ' ordered'); return true; })
        .catch((e) => { if (e.errors && e.errors.allergyOverride) { $('#f-allergyOverride', body).closest('.field').hidden = false; $('#f-allergyOverride', body).focus(); } markErrors(body, e); ui.toast(e.message, 'error'); return false; });
    };
    setTimeout(() => $('#f-drugName', body).focus(), 50);
    await d.result; return out;
  }

  async function testOrderDialog(adm) {
    const body = document.createElement('div');
    body.innerHTML = grid(F(12, 'f-serviceId', 'Investigation or procedure<span class="req">*</span>', '<input id="f-svc" data-f="serviceId" type="text" autocomplete="off" placeholder="Type to search: CBC, X-ray chest, dressing">', '<div class="help" id="t-picked"></div>')
      + F(4, 'f-priority', 'Priority', '<select id="f-priority"><option value="ROUTINE">Routine</option><option value="URGENT">Urgent</option><option value="STAT">STAT</option></select>')
      + F(2, 'f-qty', 'Qty', '<input id="f-qty" type="number" min="1" max="99" value="1">')
      + F(12, 'f-remarks', 'Remarks', '<input id="f-remarks" type="text" maxlength="200" placeholder="e.g. fasting sample; with contrast">'));
    let svc = null;
    if (H.emr && H.emr.typeahead) H.emr.typeahead($('#f-svc', body), { fetch: (t) => api.get('/api/emr/orderables?q=' + encodeURIComponent(t)),
      render: (s) => `<span class="ta-row"><strong>${esc(s.name)}</strong><span class="pp-meta">${esc(s.code)} · ${esc(s.groupName || s.groupCode)}</span></span>`,
      onPick: (s) => { svc = s; $('#f-svc', body).value = s.name; $('#t-picked', body).textContent = (s.groupName || s.groupCode) + ' · ' + s.code; } });
    const d = ui.dialog({ title: 'Order an investigation · ' + adm.name, body, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Order', value: 'save', primary: true }] });
    let out = null;
    d.beforeClose = (b) => {
      if (b !== 'save') return true;
      if (!svc) { ui.toast('Choose from the list', 'error'); return false; }
      return api.post('/api/nursing/orders', { admissionId: adm.admissionId, serviceId: svc.id, qty: num(body, 'f-qty') || 1, priority: $('#f-priority', body).value, remarks: $('#f-remarks', body).value.trim() || null })
        .then((r) => { out = r; ui.toast(r.serviceName + ' ordered'); return true; }).catch((e) => { markErrors(body, e); ui.toast(e.message, 'error'); return false; });
    };
    setTimeout(() => $('#f-svc', body).focus(), 50);
    await d.result; return out;
  }

  async function assessDialog(adm, kind) {
    const def = kind === 'MORSE' ? MORSE : BRADEN;
    const body = document.createElement('div');
    body.innerHTML = def.map(([k, label, opts]) => `<fieldset class="nur-q" data-f="${k}"><legend>${esc(label)}</legend>${opts.map(([v, l]) =>
      `<label><input type="radio" name="q-${k}" value="${v}"><span>${esc(l)} <em>${v}</em></span></label>`).join('')}</fieldset>`).join('') + '<div class="nur-news" id="a-live"></div>';
    const read = () => { const o = {}; def.forEach(([k]) => { const x = $(`input[name="q-${k}"]:checked`, body); if (x) o[k] = Number(x.value); }); return o; };
    const live = () => {
      const it = read(), n = Object.keys(it).length, s = Object.values(it).reduce((a, b) => a + b, 0);
      const risk = n < def.length ? null : kind === 'MORSE' ? (s >= 45 ? 'HIGH' : s >= 25 ? 'MODERATE' : 'LOW') : (s <= 9 ? 'VERY_HIGH' : s <= 12 ? 'HIGH' : s <= 14 ? 'MODERATE' : s <= 18 ? 'LOW' : 'NONE');
      $('#a-live', body).innerHTML = risk ? `Score <b>${s}</b> · <span class="rk rk-${risk.toLowerCase()}">${esc(RISK[risk])} risk</span>` : `${n} of ${def.length} answered`;
    };
    body.addEventListener('change', live); live();
    const d = ui.dialog({ title: (kind === 'MORSE' ? 'Fall risk (Morse) · ' : 'Pressure sore risk (Braden) · ') + adm.name, body, wide: true, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Save', value: 'save', primary: true }] });
    let out = null;
    d.beforeClose = (b) => {
      if (b !== 'save') return true;
      const it = read(); $$('.nur-q', body).forEach((f) => f.classList.toggle('invalid', it[f.dataset.f] == null));
      if (Object.keys(it).length < def.length) { ui.toast('Answer every question', 'error'); return false; }
      return api.post('/api/nursing/assessments', { admissionId: adm.admissionId, kind, items: it }).then((r) => { out = r; ui.toast('Saved: ' + RISK[r.risk] + ' risk'); return true; })
        .catch((e) => { ui.toast(e.message, 'error'); return false; });
    };
    await d.result; return out;
  }

  async function noteDialog(adm, kind) {
    const body = document.createElement('div');
    body.innerHTML = kind === 'HANDOVER'
      ? grid(F(12, 'f-situation', 'S · Situation: how the patient is now', '<textarea id="f-situation" rows="2" maxlength="1000"></textarea>')
        + F(12, 'f-background', 'B · Background: diagnosis, what was done this shift', '<textarea id="f-background" rows="2" maxlength="1000"></textarea>')
        + F(12, 'f-assessment', 'A · Assessment: your concerns, NEWS2, lines, drains', '<textarea id="f-assessment" rows="2" maxlength="1000"></textarea>')
        + F(12, 'f-recommendation', 'R · Recommendation: what the next shift should do', '<textarea id="f-recommendation" rows="2" maxlength="1000"></textarea>'))
      : grid(F(12, 'f-text', esc(NOTE[kind]), `<textarea id="f-text" rows="7" maxlength="4000" placeholder="${kind === 'PROGRESS' ? 'S: … O: … A: … P: …' : 'What you saw and did'}"></textarea>`));
    const d = ui.dialog({ title: NOTE[kind] + ' · ' + adm.name, body, wide: true, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Save', value: 'save', primary: true }] });
    let out = null;
    d.beforeClose = (b) => {
      if (b !== 'save') return true;
      const v = (id) => { const x = $('#f-' + id, body); return x ? x.value.trim() || null : null; };
      return api.post('/api/nursing/notes', { admissionId: adm.admissionId, kind, text: v('text'), situation: v('situation'), background: v('background'), assessment: v('assessment'), recommendation: v('recommendation') })
        .then((r) => { out = r; ui.toast('Saved'); return true; }).catch((e) => { markErrors(body, e); ui.toast(e.message, 'error'); return false; });
    };
    setTimeout(() => { const x = $('textarea', body); if (x) x.focus(); }, 50);
    await d.result; return out;
  }

  /* ================================================================ order sheets (change 054)
   * Full-window sheets: the patient's details on top, the advance strip, then a spreadsheet of ready rows.
   * Enter / Tab move along a row and on to the next; ↑ ↓ move between rows in the same column. Rows are added by themselves. */
  const rs = (n) => '₹' + Number(n || 0).toLocaleString('en-IN', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
  const r2 = (n) => Math.round((Number(n) || 0) * 100) / 100;
  const SHEET_ROWS = 8;

  /** The advance strip: advance, used so far, the patient's share, what is left. after: this order's amount, if it goes on the account. */
  function balanceHtml(b, after) {
    if (!b) return '<div class="gb"><span class="gb-note">Advance and charges could not be loaded.</span></div>';
    const left = r2(b.balance - (after || 0));
    const low = left < 0;
    const cell = (k, v, cls) => `<span class="gb-c ${cls || ''}"><small>${k}</small><b>${v}</b></span>`;
    return `<div class="gb ${low ? 'gb-low' : ''}">
      ${cell('Advance paid', rs(b.advance))}
      ${cell('Charges so far', rs(b.charges))}
      ${b.billType !== 'CASH' ? cell(esc(b.payerName || 'Payer') + ' pays', rs(b.payerShare)) : ''}
      ${cell('Patient\'s share', rs(b.patientShare))}
      ${after ? cell('This order', rs(after)) : ''}
      ${cell(after ? 'Left after this' : 'Advance left', (left < 0 ? '−' : '') + rs(Math.abs(left)), low ? 'neg' : 'pos')}
      ${b.pendingCash ? cell('Waiting at pharmacy (cash)', rs(b.pendingCash)) : ''}
      ${low ? `<span class="gb-warn">Advance short by ${rs(-left)}: ask the family to pay more at the billing counter.</span>` : ''}
      ${b.note ? `<span class="gb-note">${esc(b.note)}</span>` : ''}</div>`;
  }
  const loadBalance = (adm) => api.get('/api/nursing/balance?admissionId=' + adm.admissionId).catch(() => null);

  /** The patient's details for an order sheet. */
  function patientBanner(adm, bal) {
    const age = adm.dateOfBirth ? (H.ageFrom(adm.dateOfBirth) || {}).text : '';
    const sex = adm.genderCode ? H.lookupName('GENDER', adm.genderCode) : '';
    const al = (adm.allergies || '').trim();
    const nk = /^(nkda|nil|none|no|no known.*)$/i.test(al);
    const day = adm.admittedAt ? Math.max(1, Math.floor((Date.now() - new Date(adm.admittedAt)) / 86400000) + 1) : null;
    const payer = bal ? [bal.payerTypeName, bal.billType !== 'CASH' && bal.payerName && bal.payerName !== bal.payerTypeName ? bal.payerName : null].filter(Boolean).join(' · ') : '';
    const f = (k, v) => v ? `<div><dt>${k}</dt><dd>${v}</dd></div>` : '';
    return `<div class="os-pt">
      <div class="os-who"><b>${esc(adm.name)}</b><span>${esc([age, sex].filter(Boolean).join(' · '))}</span>
        ${adm.isMlc ? '<span class="ns-flag bad">MLC</span>' : ''}${adm.isVip ? '<span class="ns-flag info">VIP</span>' : ''}
        <span class="os-al ${al && !nk ? 'bad' : nk ? 'ok' : 'warn'}">${al ? (nk ? 'No known allergies' : 'Allergies: ' + esc(al)) : 'Allergies not recorded'}</span></div>
      <dl class="os-dl">
        ${f('UHID', esc(adm.uhid))}${f('IP no', esc(adm.ipNo) + (day ? ` <span class="help">· day ${day}</span>` : ''))}
        ${f('Ward · bed', esc([adm.wardName, adm.bedCode].filter(Boolean).join(' · ') || '—'))}
        ${f('Consultant', esc([adm.doctorName, adm.departmentName].filter(Boolean).join(' · ')))}
        ${f('Payer', esc(payer || '—'))}${f('Diagnosis', esc(adm.diagnosis || ''))}
      </dl></div>`;
  }

  /** Keyboard movement in a sheet: Enter goes to the next cell (and on to the next row), ↑ ↓ to the same column in the row above or below. */
  function sheetKeys(tbody, onLastRow) {
    const cells = (tr) => $$('input:not([disabled]):not([readonly]), select:not([disabled])', tr);
    const rowsOf = () => $$('tr.os-row', tbody);
    tbody.addEventListener('keydown', (e) => {
      const el = e.target; if (!el.matches('input, select')) return;
      const tr = el.closest('tr.os-row'); if (!tr) return;
      const visibleList = tbody.closest('dialog') && $('.emr-ta:not([hidden])', tbody.closest('dialog'));
      if ((e.key === 'ArrowDown' || e.key === 'ArrowUp') && !visibleList && el.tagName !== 'SELECT') {
        const rows = rowsOf(), i = rows.indexOf(tr), next = rows[i + (e.key === 'ArrowDown' ? 1 : -1)];
        if (!next) return;
        const k = el.dataset.k, target = $(`[data-k="${k}"]`, next);
        if (target && !target.disabled) { e.preventDefault(); target.focus(); if (target.select) target.select(); }
        return;
      }
      if (e.key !== 'Enter' || e.defaultPrevented) return;
      e.preventDefault();
      const list = cells(tr), i = list.indexOf(el);
      if (i < list.length - 1) { list[i + 1].focus(); if (list[i + 1].select) list[i + 1].select(); return; }
      const rows = rowsOf(), next = rows[rows.indexOf(tr) + 1] || onLastRow();
      const first = next && cells(next)[0]; if (first) first.focus();
    });
  }

  /** Full-window dialog for a sheet. */
  function sheetDialog(title, body, saveLabel) {
    const d = ui.dialog({ title, body, wide: true, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: saveLabel, value: 'save', primary: true }] });
    d.classList.add('os-dlg');
    return d;
  }

  /**
   * Medicines and items from the pharmacy as an order sheet. A row with dose, route and how often is also a medicine order on the
   * chart (doctors); a row without them only asks the pharmacy (a refill or a consumable). The batch shown is the one the pharmacy
   * issues first; rate is that batch's sale rate; amount = qty × rate less discount.
   */
  async function medGridDialog(adm, setup, opts = {}) {
    const chartOk = !!opts.canOrder;
    const [ph, bal] = await Promise.all([api.get('/api/nursing/pharmacy?admissionId=' + adm.admissionId), loadBalance(adm)]);
    if (!ph.stores.length) { ui.toast('No pharmacy is set up to sell to patients. Tick "Sells to patients" on a store in the store master.', 'error'); return null; }
    const freqs = setup.frequencies || [], routes = setup.routes || [];
    const times = setup.defaultTimes || DEFAULT_TIMES;
    const lastStore = Number(store.get('hmis.nur.pharmacy', 0));
    let storeId = ph.stores.some((s) => s.id === lastStore) ? lastStore : (ph.defaultStoreId || ph.stores[0].id);
    const onAccount = ph.pharmacyMode === 'ACCOUNT';
    const fmtExp = (d) => d ? new Date(d + 'T00:00:00Z').toLocaleDateString('en-IN', { month: 'short', year: 'numeric', timeZone: 'UTC' }) : '';
    const soon = (d) => d && (new Date(d) - Date.now()) < 90 * 86400000;
    const body = document.createElement('div');
    body.className = 'os';
    body.innerHTML = `${patientBanner(adm, bal)}
      <div id="g-bal"></div>
      <div class="os-bar">
        <label>Pharmacy <select id="g-store">${ph.stores.map((s) => `<option value="${s.id}" ${s.id === storeId ? 'selected' : ''}>${esc(s.name)}</option>`).join('')}</select></label>
        <label>Priority <select id="g-pri"><option value="ROUTINE">Routine</option><option value="URGENT">Urgent</option><option value="STAT">STAT</option></select></label>
        <span class="gd-mode ${onAccount ? '' : 'cash'}">${onAccount ? 'Charged to the IP account' : 'Paid at the pharmacy counter, not from the advance'}</span>
        <span class="help">${chartOk ? 'Dose, route and how often chart the medicine; leave them empty to only ask the pharmacy (refill, consumable).' : 'Refills and consumables. Medicine orders are written by doctors.'} Enter moves to the next cell.</span>
      </div>
      <div class="os-wrap"><table class="os-tbl"><thead><tr><th class="c-no">#</th><th class="c-item">Medicine or item</th><th style="width:96px">Batch</th><th style="width:84px">Expiry</th><th class="n" style="width:78px">Stock</th>
        ${chartOk ? '<th style="width:110px">Dose</th><th style="width:120px">Route</th><th style="width:96px">How often</th><th class="n" style="width:62px">Days</th>' : ''}
        <th class="n" style="width:68px">Qty</th><th class="n" style="width:84px">MRP</th><th class="n" style="width:84px">Rate</th><th class="n" style="width:70px">Disc %</th><th class="n" style="width:104px">Amount</th><th class="c-act"></th></tr></thead>
        <tbody id="g-rows"></tbody></table></div>
      <div class="os-foot"><span id="g-count"></span><span class="sp"></span>
        <span>Gross <b id="g-gross"></b></span><span>Discount <b id="g-disc"></b></span><span class="os-net">Net <b id="g-total"></b></span></div>
      <div class="os-note"><label for="g-remarks">Note to the pharmacy</label><input id="g-remarks" type="text" maxlength="200" placeholder="e.g. send with the porter; patient going to OT at 2 pm"></div>`;
    const tbody = $('#g-rows', body);
    const used = () => $$('tr.os-row', tbody).map((tr) => tr._r).filter((r) => r.item);
    const drawTotals = () => {
      const u = used();
      const gross = r2(u.reduce((a, r) => a + r2(r.qty * (r.rate || 0)), 0)), net = r2(u.reduce((a, r) => a + r.amount, 0));
      $('#g-count', body).textContent = u.length ? `${u.length} line${u.length === 1 ? '' : 's'}` : 'No lines yet';
      $('#g-gross', body).textContent = rs(gross); $('#g-disc', body).textContent = rs(gross - net); $('#g-total', body).textContent = rs(net);
      $('#g-bal', body).innerHTML = balanceHtml(bal, onAccount ? net : 0);
    };
    const perDay = (r) => r.freq === 'STAT' || r.freq === 'SOS' ? 1 : (r.times && r.times.length) || (times[r.freq] || []).length || 1;
    function calc(r, tr) {
      if (r.item && r.isDrug && !r.qtyTyped && r.freq) {
        const units = Number((String(r.dose || '').match(/^\s*(\d+(?:\.\d+)?)/) || [])[1]);
        const countable = /^(TAB|CAP)$/i.test(r.item.form || r.item.issueUom || '') || /\b(tab|tabs|tablet|cap|caps|capsule|amp|vial|sachet|no|nos)\b/i.test(r.dose || '');
        r.qty = Math.max(1, Math.min(999, Math.ceil(perDay(r) * (r.freq === 'STAT' ? 1 : (r.days || 1)) * (countable && units > 0 ? units : 1))));
        $('[data-k="qty"]', tr).value = r.qty;
      }
      r.amount = r.item && r.rate != null ? r2(r2(r.qty * r.rate) * (100 - (r.disc || 0)) / 100) : 0;
      $('[data-c="amount"]', tr).textContent = r.item ? rs(r.amount) : '';
      $('[data-c="stock"]', tr).classList.toggle('neg', !!r.item && r.qty > r.item.stock);
      $('[data-c="batch"]', tr).classList.toggle('neg', !!r.item && r.item.batchQty > 0 && r.qty > r.item.batchQty);
      $('[data-c="batch"]', tr).title = r.item && r.item.batchQty > 0 && r.qty > r.item.batchQty ? `This batch has ${Number(r.item.batchQty)}; the rest comes from the next batch` : '';
      tr.classList.toggle('filled', !!r.item);
      drawTotals();
    }
    function clearRow(tr) {
      const r = tr._r;
      Object.assign(r, { item: null, rate: null, disc: 0, amount: 0, qty: 1, qtyTyped: false, isDrug: false, dose: '', route: '', freq: '', days: null, times: null, timesText: '', prn: '', instr: '', override: '' });
      $$('input, select', tr).forEach((el) => { el.value = el.dataset.k === 'qty' ? 1 : el.dataset.k === 'discountPercent' ? 0 : ''; el.disabled = false; });
      ['batch', 'expiry', 'stock', 'mrp', 'rate', 'amount'].forEach((c) => { const x = $(`[data-c="${c}"]`, tr); x.textContent = ''; x.className = x.className.replace(/\b(neg|warn)\b/g, ''); });
      $('.os-sub', tr).textContent = '';
      tr._more.hidden = true;
      calc(r, tr);
    }
    function addRow() {
      const r = { item: null, qty: 1, rate: null, disc: 0, amount: 0, dose: '', route: '', freq: '', days: null, timesText: '', start: '', instr: '', prn: '', override: '', qtyTyped: false, isDrug: false };
      const tr = document.createElement('tr');
      tr.className = 'os-row';
      tr.innerHTML = `<td class="c-no"></td>
        <td class="c-item"><input data-k="item" type="text" autocomplete="off" placeholder="Type name, generic or code"><div class="os-sub"></div></td>
        <td data-c="batch"></td><td data-c="expiry"></td><td class="n" data-c="stock"></td>
        ${chartOk ? `<td><input data-k="dose" type="text" maxlength="40" class="w-dose"></td>
        <td><select data-k="routeCode" class="w-route"><option value=""></option>${routes.map((x) => `<option value="${esc(x.code)}">${esc(x.name)}</option>`).join('')}</select></td>
        <td><select data-k="frequencyCode" class="w-freq"><option value=""></option>${freqs.map((f) => `<option value="${esc(f.code)}" title="${esc(f.name)}">${esc(f.code)}</option>`).join('')}</select></td>
        <td class="n"><input data-k="days" type="number" min="1" max="90" class="w-num"></td>` : ''}
        <td class="n"><input data-k="qty" type="number" min="1" max="999" value="1" class="w-num"></td>
        <td class="n" data-c="mrp"></td><td class="n" data-c="rate"></td>
        <td class="n"><input data-k="discountPercent" type="number" min="0" max="100" step="0.01" value="0" class="w-num" ${ph.mayDiscount ? '' : 'readonly tabindex="-1" title="Only IP billing staff can change the discount"'}></td>
        <td class="n os-amt" data-c="amount"></td>
        <td class="c-act">${chartOk ? '<button type="button" class="os-ic" data-more title="Dose times, start, instructions" aria-label="More">⋯</button>' : ''}<button type="button" class="os-ic" data-del title="Clear the row" aria-label="Clear the row">✕</button></td>`;
      tbody.appendChild(tr);
      const more = document.createElement('tr');
      more.className = 'os-more'; more.hidden = true;
      more.innerHTML = chartOk ? `<td></td><td colspan="14"><div class="gd-more-in">
          <label>Dose times <input data-m="times" type="text" placeholder="08:00, 20:00" style="width:150px"></label>
          <label>Start <input data-m="start" type="datetime-local" value="${localInput()}"></label>
          <label data-prn hidden>Give when <input data-m="prn" type="text" maxlength="100" placeholder="fever above 100 °F" style="width:180px"></label>
          <label style="flex:1">Instructions <input data-m="instr" type="text" maxlength="200" placeholder="dilute in 100 ml NS over 30 min" style="width:100%"></label>
          <label data-ovr hidden style="flex:1 1 100%">Reason to order despite the allergy <input data-m="override" type="text" maxlength="200" style="width:100%"></label></div></td>` : '<td></td>';
      tr.after(more);
      tr._r = r; tr._more = more; more._r = r;
      const inp = $('[data-k="item"]', tr), sub = $('.os-sub', tr);
      const setItem = (x) => {
        if (used().some((u) => u !== r && u.item.id === x.id)) ui.toast(x.name + ' is already in the list', 'warn');
        r.item = x; r.rate = x.rate; r.isDrug = x.itemType === 'DRUG'; r.disc = x.discountPercent || 0; r.qtyTyped = false;
        inp.value = x.name;
        sub.innerHTML = [x.generic ? esc(x.generic) : '', x.strength ? esc(x.strength) : '', x.issueUom ? 'per ' + esc(x.issueUom) : '', x.rate == null ? '<b class="ch-hi">never stocked here: no rate</b>' : ''].filter(Boolean).join(' · ');
        const bt = $('[data-c="batch"]', tr), ex = $('[data-c="expiry"]', tr);
        bt.textContent = x.batchNo || (x.rate == null ? '' : '—');
        if (x.batches > 1) bt.innerHTML += ` <small class="help">+${x.batches - 1}</small>`;
        ex.textContent = fmtExp(x.expiryDate); ex.classList.toggle('warn', !!soon(x.expiryDate));
        $('[data-c="stock"]', tr).textContent = Number(x.stock) + (x.issueUom ? ' ' + x.issueUom.toLowerCase() : '');
        $('[data-c="mrp"]', tr).textContent = x.mrp == null ? '' : rs(x.mrp);
        $('[data-c="rate"]', tr).textContent = x.rate == null ? '—' : rs(x.rate);
        $('[data-k="discountPercent"]', tr).value = r.disc;
        if (chartOk) {
          const dis = !r.isDrug;
          ['dose', 'routeCode', 'frequencyCode', 'days'].forEach((k) => { const el = $(`[data-k="${k}"]`, tr); el.disabled = dis; if (dis) el.value = ''; });
          $('[data-more]', tr).disabled = dis;
          if (r.isDrug) {
            if (x.defaultDose && !$('[data-k="dose"]', tr).value) $('[data-k="dose"]', tr).value = r.dose = x.defaultDose;
            if (x.defaultRoute && !$('[data-k="routeCode"]', tr).value && routes.some((o) => o.code === x.defaultRoute)) $('[data-k="routeCode"]', tr).value = r.route = x.defaultRoute;
            if (x.defaultFrequency && !$('[data-k="frequencyCode"]', tr).value && freqs.some((o) => o.code === x.defaultFrequency)) {
              $('[data-k="frequencyCode"]', tr).value = r.freq = x.defaultFrequency; r.times = (times[r.freq] || []).slice(); $('[data-m="times"]', more).value = r.times.join(', ');
            }
          }
        }
        calc(r, tr);
        ensureSpare();
        const next = chartOk && r.isDrug ? $('[data-k="dose"]', tr) : $('[data-k="qty"]', tr);
        setTimeout(() => { next.focus(); if (next.select) next.select(); }, 30);
      };
      if (H.emr && H.emr.typeahead) H.emr.typeahead(inp, { minChars: 2, width: 640, emptyText: 'No pharmacy item matches.',
        fetch: (t) => api.get(`/api/nursing/pharmacy/items?storeId=${storeId}&q=${encodeURIComponent(t)}`),
        render: (x) => `<span class="ta-row"><strong>${esc(x.name)}</strong><span class="pp-meta">${esc(x.generic || x.itemType)} · stock ${Number(x.stock)} ${esc((x.issueUom || '').toLowerCase())}${x.batchNo ? ' · batch ' + esc(x.batchNo) : ''}${x.expiryDate ? ' · exp ' + esc(fmtExp(x.expiryDate)) : ''} · ${x.rate == null ? 'no rate' : rs(x.rate)}</span></span>`,
        onPick: setItem });
      inp.addEventListener('input', () => { if (r.item && inp.value !== r.item.name) { const v = inp.value; clearRow(tr); inp.value = v; } });
      renumber();
      return tr;
    }
    const renumber = () => $$('tr.os-row', tbody).forEach((tr, i) => { $('.c-no', tr).textContent = i + 1; });
    const ensureSpare = () => { const rows = $$('tr.os-row', tbody); if (rows.every((tr) => tr._r.item) || rows.length < SHEET_ROWS) addRow(); };
    tbody.addEventListener('input', (e) => {
      const tr = e.target.closest('tr'); if (!tr) return;
      const r = tr._r, k = e.target.dataset.k, m = e.target.dataset.m;
      const row = tr.classList.contains('os-more') ? tr.previousElementSibling : tr;
      if (k === 'qty') { r.qty = Number(e.target.value) || 0; r.qtyTyped = true; }
      if (k === 'discountPercent') r.disc = Number(e.target.value) || 0;
      if (k === 'dose') r.dose = e.target.value;
      if (k === 'days') r.days = e.target.value ? Number(e.target.value) : null;
      if (m) { r[m === 'times' ? 'timesText' : m] = e.target.value; if (m === 'times') r.times = e.target.value.split(/[,\s]+/).filter(Boolean); }
      if ((k && k !== 'item') || m === 'times') calc(r, row);
    });
    tbody.addEventListener('change', (e) => {
      const tr = e.target.closest('tr.os-row'); if (!tr) return;
      const r = tr._r, k = e.target.dataset.k;
      if (k === 'routeCode') r.route = e.target.value;
      if (k === 'frequencyCode') {
        r.freq = e.target.value;
        r.times = (times[r.freq] || []).slice(); $('[data-m="times"]', tr._more).value = r.times.join(', ');
        $('[data-prn]', tr._more).hidden = r.freq !== 'SOS';
        if (r.freq === 'SOS') tr._more.hidden = false;
        calc(r, tr);
      }
    });
    tbody.addEventListener('click', (e) => {
      const tr = e.target.closest('tr.os-row'); if (!tr) return;
      if (e.target.closest('[data-del]')) { clearRow(tr); $('[data-k="item"]', tr).focus(); }
      if (e.target.closest('[data-more]')) tr._more.hidden = !tr._more.hidden;
    });
    sheetKeys(tbody, () => addRow());
    $('#g-store', body).addEventListener('change', (e) => {
      storeId = Number(e.target.value); store.set('hmis.nur.pharmacy', storeId);
      if (used().length) ui.toast('Pharmacy changed: pick the items again for its batches, rates and stock', 'warn');
      $$('tr.os-row', tbody).forEach(clearRow);
    });
    for (let i = 0; i < SHEET_ROWS; i++) addRow();
    drawTotals();

    const d = sheetDialog((chartOk ? 'Order medicines' : 'Ask the pharmacy') + ' · ' + adm.name, body, onAccount ? 'Order and charge' : 'Order');
    let out = null;
    d.beforeClose = (b) => {
      if (b !== 'save') return true;
      const trs = $$('tr.os-row', tbody).filter((tr) => tr._r.item || $('[data-k="item"]', tr).value.trim());
      $$('.invalid', tbody).forEach((x) => x.classList.remove('invalid'));
      if (!trs.length) { ui.toast('Add at least one medicine or item', 'error'); return false; }
      const bad = trs.find((tr) => !tr._r.item);
      if (bad) { $('[data-k="item"]', bad).closest('td').classList.add('invalid'); ui.toast('Choose each item from the list', 'error'); return false; }
      const lines = trs.map((tr) => {
        const r = tr._r, chart = chartOk && r.isDrug && (r.dose || r.route || r.freq);
        return { itemId: r.item.id, qty: r.qty, discountPercent: ph.mayDiscount ? r.disc : null,
          dose: chart ? r.dose.trim() || null : null, routeCode: chart ? r.route || null : null, frequencyCode: chart ? r.freq || null : null,
          days: chart ? r.days : null, times: chart && r.times ? r.times : null,
          startAt: chart && r.start ? new Date(r.start).toISOString() : null, prnReason: chart ? r.prn.trim() || null : null,
          instructions: chart ? r.instr.trim() || null : null, allergyOverride: chart ? r.override.trim() || null : null };
      });
      return api.post('/api/nursing/med-grid', { admissionId: adm.admissionId, storeId, priority: $('#g-pri', body).value, remarks: $('#g-remarks', body).value.trim() || null, lines })
        .then((r) => { out = r; ui.toast(`${r.indentNo} sent to ${r.storeName}: ${r.lines} line${r.lines === 1 ? '' : 's'}, ${rs(r.total)}${r.payMode === 'CASH' ? ' (paid at the pharmacy)' : ''}`); return true; })
        .catch((e) => {
          Object.keys((e && e.errors) || {}).forEach((k) => {
            const m = /^lines\.(\d+)\.(\w+)/.exec(k); if (!m) return;
            const tr = trs[Number(m[1])]; if (!tr) return;
            if (m[2] === 'allergyOverride') { tr._more.hidden = false; $('[data-ovr]', tr._more).hidden = false; $('[data-m="override"]', tr._more).focus(); }
            const mk = { times: 'times', startAt: 'start', prnReason: 'prn' }[m[2]];
            if (mk) tr._more.hidden = false;
            const cell = tr.querySelector(`[data-k="${m[2]}"]`) || (mk && tr._more.querySelector(`[data-m="${mk}"]`)) || tr.querySelector('[data-k="item"]');
            if (cell) (cell.closest('td') || cell.closest('label') || cell).classList.add('invalid');
          });
          ui.toast(e.message, 'error'); return false;
        });
    };
    setTimeout(() => { const i = $('[data-k="item"]', tbody); if (i) i.focus(); }, 60);
    await d.result; return out;
  }

  /** Investigations and procedures as an order sheet: rate for the patient's bed class and tariff, qty, discount (IP billing), amount. */
  async function serviceGridDialog(adm) {
    const [ph, bal] = await Promise.all([api.get('/api/nursing/pharmacy?admissionId=' + adm.admissionId).catch(() => ({ mayDiscount: false })), loadBalance(adm)]);
    const body = document.createElement('div');
    body.className = 'os';
    body.innerHTML = `${patientBanner(adm, bal)}<div id="g-bal"></div>
      <div class="os-bar"><span class="gd-mode">Charged to the IP account when ordered</span><span class="help">Prices for the patient's bed class and tariff today. Enter moves to the next cell.</span></div>
      <div class="os-wrap"><table class="os-tbl"><thead><tr><th class="c-no">#</th><th class="c-item">Investigation or procedure</th><th style="width:150px">Department</th><th style="width:110px">Priority</th><th class="n" style="width:68px">Qty</th><th class="n" style="width:96px">Rate</th><th class="n" style="width:70px">Disc %</th><th class="n" style="width:110px">Amount</th><th style="width:24%">Remarks</th><th class="c-act"></th></tr></thead>
        <tbody id="g-rows"></tbody></table></div>
      <div class="os-foot"><span id="g-count"></span><span class="sp"></span><span>Gross <b id="g-gross"></b></span><span>Discount <b id="g-disc"></b></span><span class="os-net">Net <b id="g-total"></b></span></div>`;
    const tbody = $('#g-rows', body);
    const used = () => $$('tr.os-row', tbody).map((tr) => tr._r).filter((r) => r.svc);
    const drawTotals = () => {
      const u = used(), gross = r2(u.reduce((a, r) => a + r2(r.qty * (r.rate || 0)), 0)), net = r2(u.reduce((a, r) => a + r.amount, 0));
      $('#g-count', body).textContent = u.length ? `${u.length} line${u.length === 1 ? '' : 's'}` : 'No lines yet';
      $('#g-gross', body).textContent = rs(gross); $('#g-disc', body).textContent = rs(gross - net); $('#g-total', body).textContent = rs(net);
      $('#g-bal', body).innerHTML = balanceHtml(bal, net);
    };
    function calc(r, tr) {
      r.amount = r.svc && r.rate != null ? r2(r2(r.qty * r.rate) * (100 - (r.disc || 0)) / 100) : 0;
      $('[data-c="amount"]', tr).textContent = r.svc ? rs(r.amount) : '';
      tr.classList.toggle('filled', !!r.svc);
      drawTotals();
    }
    function clearRow(tr) {
      Object.assign(tr._r, { svc: null, qty: 1, rate: null, disc: 0, amount: 0 });
      $$('input', tr).forEach((el) => { el.value = el.dataset.k === 'qty' ? 1 : el.dataset.k === 'discountPercent' ? 0 : ''; });
      $('[data-k="priority"]', tr).value = 'ROUTINE';
      ['dept', 'rate', 'amount'].forEach((c) => { $(`[data-c="${c}"]`, tr).textContent = ''; });
      calc(tr._r, tr);
    }
    function addRow() {
      const r = { svc: null, qty: 1, rate: null, disc: 0, amount: 0 };
      const tr = document.createElement('tr');
      tr.className = 'os-row'; tr._r = r;
      tr.innerHTML = `<td class="c-no"></td><td class="c-item"><input data-k="serviceId" type="text" autocomplete="off" placeholder="Type to search: CBC, X-ray chest, dressing"></td><td data-c="dept"></td>
        <td><select data-k="priority" class="w-route"><option value="ROUTINE">Routine</option><option value="URGENT">Urgent</option><option value="STAT">STAT</option></select></td>
        <td class="n"><input data-k="qty" type="number" min="1" max="99" value="1" class="w-num"></td><td class="n" data-c="rate"></td>
        <td class="n"><input data-k="discountPercent" type="number" min="0" max="100" step="0.01" value="0" class="w-num" ${ph.mayDiscount ? '' : 'readonly tabindex="-1" title="Only IP billing staff can give a discount"'}></td>
        <td class="n os-amt" data-c="amount"></td><td><input data-k="remarks" type="text" maxlength="200"></td>
        <td class="c-act"><button type="button" class="os-ic" data-del title="Clear the row" aria-label="Clear the row">✕</button></td>`;
      tbody.appendChild(tr);
      const inp = $('[data-k="serviceId"]', tr);
      if (H.emr && H.emr.typeahead) H.emr.typeahead(inp, { width: 520, fetch: (t) => api.get('/api/emr/orderables?q=' + encodeURIComponent(t)),
        render: (s) => `<span class="ta-row"><strong>${esc(s.name)}</strong><span class="pp-meta">${esc(s.code)} · ${esc(s.groupName || s.groupCode)}</span></span>`,
        onPick: async (s) => {
          if (used().some((x) => x !== r && x.svc.id === s.id)) { ui.toast(s.name + ' is already in the list', 'warn'); inp.value = ''; return; }
          r.svc = s; inp.value = s.name; $('[data-c="dept"]', tr).textContent = s.groupName || s.groupCode || '';
          $('[data-c="rate"]', tr).textContent = '…';
          try { const p = await api.get(`/api/nursing/prices?admissionId=${adm.admissionId}&ids=${s.id}`); r.rate = p.length ? p[0].rate : 0; } catch (e) { r.rate = null; }
          $('[data-c="rate"]', tr).innerHTML = r.rate == null ? '—' : rs(r.rate) + (r.rate === 0 ? ' <small class="ch-hi">no price</small>' : '');
          calc(r, tr);
          if ($$('tr.os-row', tbody).every((x) => x._r.svc)) addRow();
          setTimeout(() => { const q = $('[data-k="qty"]', tr); q.focus(); q.select(); }, 30);
        } });
      inp.addEventListener('input', () => { if (r.svc && inp.value !== r.svc.name) { const v = inp.value; clearRow(tr); inp.value = v; } });
      $$('tr.os-row', tbody).forEach((x, i) => { $('.c-no', x).textContent = i + 1; });
      return tr;
    }
    tbody.addEventListener('input', (e) => {
      const tr = e.target.closest('tr.os-row'); if (!tr) return;
      const r = tr._r, k = e.target.dataset.k;
      if (k === 'qty') r.qty = Number(e.target.value) || 0;
      if (k === 'discountPercent') r.disc = Number(e.target.value) || 0;
      if (k === 'qty' || k === 'discountPercent') calc(r, tr);
    });
    tbody.addEventListener('click', (e) => { const tr = e.target.closest('tr.os-row'); if (tr && e.target.closest('[data-del]')) { clearRow(tr); $('[data-k="serviceId"]', tr).focus(); } });
    sheetKeys(tbody, () => addRow());
    for (let i = 0; i < SHEET_ROWS; i++) addRow();
    drawTotals();
    const d = sheetDialog('Order investigations and procedures · ' + adm.name, body, 'Order and charge');
    let out = null;
    d.beforeClose = (b) => {
      if (b !== 'save') return true;
      const trs = $$('tr.os-row', tbody).filter((tr) => tr._r.svc || $('[data-k="serviceId"]', tr).value.trim());
      $$('.invalid', tbody).forEach((x) => x.classList.remove('invalid'));
      if (!trs.length) { ui.toast('Add at least one investigation or procedure', 'error'); return false; }
      const bad = trs.find((tr) => !tr._r.svc);
      if (bad) { $('[data-k="serviceId"]', bad).closest('td').classList.add('invalid'); ui.toast('Choose each one from the list', 'error'); return false; }
      const lines = trs.map((tr) => ({ serviceId: tr._r.svc.id, qty: tr._r.qty, priority: $('[data-k="priority"]', tr).value,
        remarks: $('[data-k="remarks"]', tr).value.trim() || null, discountPercent: ph.mayDiscount ? tr._r.disc : null }));
      return api.post('/api/nursing/service-grid', { admissionId: adm.admissionId, lines })
        .then((r) => { out = r; ui.toast(`${r.ordered} ordered and charged`); return true; })
        .catch((e) => {
          Object.keys((e && e.errors) || {}).forEach((k) => { const m = /^lines\.(\d+)\.(\w+)/.exec(k); const tr = m && trs[Number(m[1])]; const cell = tr && (tr.querySelector(`[data-k="${m[2]}"]`) || tr.querySelector('[data-k="serviceId"]')); if (cell) cell.closest('td').classList.add('invalid'); });
          ui.toast(e.message, 'error'); return false;
        });
    };
    setTimeout(() => { const i = $('[data-k="serviceId"]', tbody); if (i) i.focus(); }, 60);
    await d.result; return out;
  }

  async function askText(title, label, okLabel, danger) {
    const body = document.createElement('div');
    body.innerHTML = grid(F(12, 'f-text', label, '<input id="f-text" type="text" maxlength="200">'));
    const d = ui.dialog({ title, body, buttons: [{ label: 'Back', value: 'cancel' }, { label: okLabel, value: 'ok', primary: !danger, danger: !!danger }] });
    let out = null;
    d.beforeClose = (b) => { if (b !== 'ok') return true; out = $('#f-text', body).value.trim(); if (!out && /reason/i.test(label)) { $('#f-text', body).closest('.field').classList.add('invalid'); return false; } return true; };
    setTimeout(() => $('#f-text', body).focus(), 50);
    const r = await d.result; return r === 'ok' ? out : null;
  }

  async function strike(kind, id) {
    const why = await askText('Strike off this entry', 'Reason<span class="req">*</span> (e.g. entered for the wrong patient)', 'Strike off', true);
    if (!why) return false;
    try { await api.post(`/api/nursing/strike?kind=${kind}&id=${id}`, { text: why }); ui.toast('Struck off'); return true; } catch (e) { ui.toast(e.message, 'error'); return false; }
  }

  H.nur = { IO, IO_IN, IO_OUT, DOSE, AVPU, RISK, NOTE, MORSE, BRADEN, news2, newsBand, newsChip, hm, dayOfStay, ageSex, localInput,
    vitalsDialog, ioDialog, doseDialog, medOrderDialog, testOrderDialog, assessDialog, noteDialog, strike, askText,
    medGridDialog, serviceGridDialog, balanceHtml, loadBalance, money: rs };
})();
