/*
 * Asset Management and Complaints & Maintenance (change 039): shared pieces of the screens, and offline test mode.
 *   HMIS.assets.raise({ asset })        the "Raise a complaint" dialog (any signed-in user); resolves with the new ticket, or null
 *   HMIS.assets.openTicket(id, onChange) the job card: details, history, spares and the actions this user may take
 *   HMIS.assets.printLabels(assets)      QR asset tags (scan opens the asset, or raises a complaint on it)
 *   HMIS.assets.STATUS / TSTATUS / PRI / KIND, tag helpers, fmtMins
 * Load after hmis.js (and scm-offline.js in offline test mode, for stores, stock and vendors).
 * The offline part follows Assets/AssetService.cs and Assets/MaintService.cs.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  if (!H || H.assets) return;
  const { $, $$, esc, api, ui, store } = H;

  const STATUS = { IN_USE: ['In use', 'ok'], IN_STORE: ['In store', ''], UNDER_REPAIR: ['Under repair', 'warn'], OUT_OF_ORDER: ['Out of order', 'danger'], CONDEMNED: ['Condemned', 'muted'] };
  const TSTATUS = { OPEN: ['Open', 'info'], ASSIGNED: ['Assigned', 'info'], IN_PROGRESS: ['In progress', 'warn'], ON_HOLD: ['On hold', 'warn'], RESOLVED: ['Resolved', 'ok'], CLOSED: ['Closed', ''], CANCELLED: ['Cancelled', 'muted'] };
  const PRI = { P1: ['P1 · Critical', 'Patient care has stopped or is unsafe'], P2: ['P2 · High', 'Work is badly affected'], P3: ['P3 · Normal', 'Needs fixing, work goes on'], P4: ['P4 · Low', 'When convenient'] };
  const KIND = { BREAKDOWN: 'Breakdown', SERVICE: 'Service request', PPM: 'Preventive maintenance' };
  const CRIT = { HIGH: 'High', MEDIUM: 'Medium', LOW: 'Low' };
  const OPEN = ['OPEN', 'ASSIGNED', 'IN_PROGRESS', 'ON_HOLD'];
  const tag = (map, k) => { const v = map[k] || [k, '']; return `<span class="tag ${v[1]}">${esc(v[0])}</span>`; };
  const statusTag = (s) => tag(STATUS, s);
  const ticketTag = (s) => tag(TSTATUS, s);
  const priTag = (p) => `<span class="tag pri pri-${esc(String(p).toLowerCase())}">${esc(p)}</span>`;
  function fmtMins(n) {
    if (n == null) return '';
    if (n < 60) return n + ' min';
    if (n < 1440) return (Math.round(n / 6) / 10) + ' h';
    return (Math.round(n / 144) / 10) + (n === 1440 ? ' day' : ' days');
  }
  /** "in 3 h" / "2 h late" against a UTC time. */
  function dueText(iso, doneIso) {
    if (!iso) return '';
    const ms = new Date(iso) - (doneIso ? new Date(doneIso) : new Date());
    const m = Math.round(Math.abs(ms) / 60000);
    return ms >= 0 ? (doneIso ? 'on time' : 'in ' + fmtMins(m)) : fmtMins(m) + ' late';
  }
  const fmtMoney = (n) => n == null ? '' : '₹ ' + Number(n).toLocaleString('en-IN', { minimumFractionDigits: 2, maximumFractionDigits: 2 });

  /* ================================================================ offline test mode */
  if (H.config.offline) {
    const { offline } = H;
    const KEY = 'hmis.mock.ast';
    const pad = (n, w) => String(n).padStart(w, '0');
    const now = () => new Date().toISOString();
    const today = () => H.today();
    const fy = () => { const d = new Date(); const s = d.getMonth() >= 3 ? d.getFullYear() : d.getFullYear() - 1; return `${pad(s % 100, 2)}-${pad((s + 1) % 100, 2)}`; };
    const clean = (v, max) => { const t = String(v ?? '').trim(); return t ? t.slice(0, max) : null; };
    const addMonths = (iso, m) => { const d = new Date(iso + 'T00:00:00Z'); d.setUTCMonth(d.getUTCMonth() + m); return d.toISOString().slice(0, 10); };
    const addDays = (iso, n) => { const d = new Date(iso + 'T00:00:00Z'); d.setUTCDate(d.getUTCDate() + n); return d.toISOString().slice(0, 10); };
    function err(status, message, field) { const e = new Error(message); e.status = status; if (field) e.errors = { [field]: [message] }; throw e; }
    const next = (db, k) => (db.seq[k] = (db.seq[k] || 0) + 1);
    const opd = () => store.get('hmis.mock.opd', null) || { departments: [] };
    const staff = () => store.get('hmis.mock.staff', null) || { users: [] };
    const scm = () => (H.scmOffline ? H.scmOffline.load() : null);
    const SLA = { P1: [15, 240], P2: [60, 480], P3: [240, 1440], P4: [1440, 4320] };
    const CATS = [
      ['BME', 'Patient monitor', 6, 8, 'HIGH'], ['BME', 'Ventilator', 3, 10, 'HIGH'], ['BME', 'Infusion / syringe pump', 6, 7, 'HIGH'], ['BME', 'Defibrillator', 3, 8, 'HIGH'],
      ['BME', 'ECG machine', 6, 8, 'MEDIUM'], ['BME', 'Imaging (X-ray, CT, MRI, USG)', 3, 10, 'HIGH'], ['BME', 'Laboratory analyser', 3, 8, 'HIGH'], ['BME', 'OT equipment', 3, 10, 'HIGH'],
      ['BME', 'Dialysis machine', 3, 8, 'HIGH'], ['BME', 'Other medical equipment', 12, 8, 'MEDIUM'],
      ['IT', 'Desktop computer', 12, 5, 'MEDIUM'], ['IT', 'Laptop', 12, 4, 'MEDIUM'], ['IT', 'Printer', 6, 5, 'LOW'], ['IT', 'Network switch / router / Wi-Fi', 12, 7, 'HIGH'],
      ['IT', 'Server and storage', 6, 6, 'HIGH'], ['IT', 'UPS', 6, 5, 'HIGH'], ['IT', 'Phone / handheld', null, 4, 'LOW'],
      ['ENG', 'DG set', 1, 15, 'HIGH'], ['ENG', 'Lift', 1, 20, 'HIGH'], ['ENG', 'Air-conditioning / HVAC', 3, 12, 'HIGH'], ['ENG', 'Electrical panel / transformer', 6, 25, 'HIGH'],
      ['ENG', 'Pump / water system', 3, 10, 'MEDIUM'], ['ENG', 'Medical gas plant', 1, 20, 'HIGH'], ['ENG', 'Fire safety', 3, 10, 'HIGH'], ['ENG', 'Other engineering', 12, 10, 'MEDIUM'],
      ['HK', 'Patient bed', 12, 10, 'MEDIUM'], ['HK', 'Furniture', null, 10, 'LOW'], ['HK', 'Trolley / wheelchair / stretcher', 12, 7, 'LOW'], ['HK', 'Laundry and kitchen equipment', 6, 10, 'MEDIUM'],
      ['TRN', 'Ambulance', 3, 8, 'HIGH'], ['TRN', 'Other vehicle', 6, 8, 'MEDIUM']];

    function load() {
      let db = store.get(KEY, null);
      if (db) return db;
      db = { verticals: [], categories: [], assets: [], assetItems: [], events: [], tickets: [], tevents: [], parts: [], sla: [], team: [], seq: {} };
      [['BME', 'Biomedical engineering', 'Medical equipment: monitors, ventilators, pumps, imaging, lab and OT equipment'],
        ['IT', 'IT', 'Computers, printers, network, servers, phones and software'],
        ['ENG', 'Engineering and maintenance', 'Electrical, plumbing, civil, air-conditioning, lifts, DG sets, medical gases'],
        ['HK', 'Housekeeping and furniture', 'Beds, furniture, trolleys, wheelchairs, laundry and kitchen equipment'],
        ['TRN', 'Transport', 'Ambulances and other vehicles']].forEach(([code, name, description], i) => {
        db.verticals.push({ code, name, description, sort: (i + 1) * 10, active: true });
        Object.entries(SLA).forEach(([p, [r, f]]) => db.sla.push({ verticalCode: code, priority: p, respondMinutes: r, resolveMinutes: f }));
      });
      CATS.forEach(([v, name, ppm, life, crit]) => db.categories.push({ id: next(db, 'cat'), verticalCode: v, name, ppmMonths: ppm, lifeYears: life, criticality: crit, active: true }));
      return db;
    }
    const save = (db) => store.set(KEY, db);
    const dept = (id) => opd().departments.find((d) => d.id === Number(id));
    const userOf = (u) => staff().users.find((x) => x.username === u);
    const nameOf = (u) => (userOf(u) || {}).displayName || u;
    const vendor = (id) => { const s = scm(); return s && id ? s.vendors.find((v) => v.id === Number(id)) : null; };
    const event = (db, assetId, kind, text, ticketId, by) => db.events.push({ id: next(db, 'ev'), assetId, at: now(), kind, text: String(text).slice(0, 500), ticketId: ticketId || null, by });
    const note = (db, ticketId, kind, text, by) => db.tevents.push({ id: next(db, 'tev'), ticketId, at: now(), kind, text: String(text).slice(0, 1000), by, byName: nameOf(by) });
    const can = (p) => H.auth.can(p);
    const me = (who) => ({ username: who, work: can('mnt.work') || can('mnt.manage'), manage: can('mnt.manage'), allStores: can('scm.masters') });
    const teamsOf = (db, who, lead) => { const u = userOf(who); return u ? db.team.filter((t) => t.userId === u.id && (!lead || t.isLead)).map((t) => t.verticalCode) : []; };

    function assetDto(db, a, full) {
      const k = db.categories.find((x) => x.id === a.categoryId) || {}, v = db.verticals.find((x) => x.code === k.verticalCode) || {};
      const s = scm(), it = s && a.itemId ? s.items.find((i) => i.id === a.itemId) : null, tx = s && a.stockTxnId ? s.txns.find((t) => t.txnId === a.stockTxnId) : null;
      const out = Object.assign({}, a, { categoryName: k.name, verticalCode: k.verticalCode, verticalName: v.name, departmentName: (dept(a.departmentId) || {}).name || null,
        itemName: it ? it.name : null, stockRefNo: tx ? tx.refNo : null, supplierName: (vendor(a.supplierId) || {}).name || null, contractVendorName: (vendor(a.contractVendorId) || {}).name || null,
        openTickets: db.tickets.filter((t) => t.assetId === a.id && OPEN.includes(t.status)).length });
      if (full) {
        out.events = db.events.filter((e) => e.assetId === a.id).sort((x, y) => y.at.localeCompare(x.at)).slice(0, 100).map((e) => ({ at: e.at, kind: e.kind, text: e.text, ticketId: e.ticketId, by: e.by }));
        out.tickets = db.tickets.filter((t) => t.assetId === a.id).sort((x, y) => y.raisedAt.localeCompare(x.raisedAt)).map((t) => listRow(db, t));
        const ids = db.tickets.filter((t) => t.assetId === a.id).map((t) => t.id);
        const sv = db.parts.filter((p) => ids.includes(p.ticketId)).reduce((n, p) => n + p.value, 0);
        out.sparesValue = sv || null;
      }
      return out;
    }
    function listRow(db, t) {
      const a = t.assetId ? db.assets.find((x) => x.id === t.assetId) : null, v = db.verticals.find((x) => x.code === t.verticalCode) || {};
      return { id: t.id, ticketNo: t.ticketNo, kind: t.kind, verticalCode: t.verticalCode, verticalName: v.name, assetId: t.assetId, assetNo: a ? a.assetNo : null, assetName: a ? a.name : null,
        departmentName: (dept(t.departmentId) || {}).name || null, location: t.location, title: t.title, priority: t.priority, status: t.status, assetDown: t.assetDown,
        raisedBy: t.raisedBy, raisedByName: nameOf(t.raisedBy), raisedAt: t.raisedAt, assignedTo: t.assignedTo, assignedName: t.assignedTo ? nameOf(t.assignedTo) : null,
        respondBy: t.respondBy, resolveBy: t.resolveBy, respondedAt: t.respondedAt, resolvedAt: t.resolvedAt,
        late: t.status !== 'CANCELLED' && new Date(t.resolvedAt || now()) > new Date(t.resolveBy), ppmDue: t.ppmDue || null };
    }
    function canList(db, t, m, worker, boss) {
      const open = OPEN.includes(t.status), mine = t.assignedTo === m.username, out = [];
      if (open && worker && !t.assignedTo) out.push('take');
      if (open && boss) out.push('assign');
      if (open && (mine || boss) && ['ASSIGNED', 'ON_HOLD'].includes(t.status)) out.push('start');
      if (open && (mine || boss) && ['IN_PROGRESS', 'ASSIGNED'].includes(t.status)) out.push('hold');
      if (open && (mine || boss) && t.status !== 'OPEN') out.push('resolve');
      if (open && (mine || boss)) out.push('parts');
      if (!['CLOSED', 'CANCELLED'].includes(t.status) && (worker || t.raisedBy === m.username)) out.push('note');
      if (t.status === 'RESOLVED' && (t.raisedBy === m.username || boss)) out.push('close', 'reopen');
      if (open && boss) out.push('priority');
      if (open && t.kind !== 'PPM' && ((t.raisedBy === m.username && t.status === 'OPEN') || boss)) out.push('cancel');
      return out;
    }
    function ticketDto(db, t, m) {
      const teams = teamsOf(db, m.username), leads = teamsOf(db, m.username, true);
      const worker = m.manage || (m.work && (teams.length === 0 || teams.includes(t.verticalCode)));
      if (!worker && t.raisedBy !== m.username && t.assignedTo !== m.username) err(404, 'Complaint not found');
      const a = t.assetId ? db.assets.find((x) => x.id === t.assetId) : null, s = scm();
      return Object.assign(listRow(db, t), {
        assetStatus: a ? a.status : null, contractType: a ? a.contractType : null, contractVendorName: a ? (vendor(a.contractVendorId) || {}).name || null : null,
        contractTill: a ? a.contractTill : null, warrantyTill: a ? a.warrantyTill : null, departmentId: t.departmentId, description: t.description, holdReason: t.holdReason,
        contactPhone: t.contactPhone, assignedAt: t.assignedAt, resolvedBy: t.resolvedBy, resolution: t.resolution, cause: t.cause, byVendor: !!t.byVendor, vendorCallNo: t.vendorCallNo,
        labourCost: t.labourCost, closedAt: t.closedAt, closedBy: t.closedBy, rating: t.rating, feedback: t.feedback,
        events: db.tevents.filter((e) => e.ticketId === t.id).map((e) => ({ at: e.at, kind: e.kind, text: e.text, by: e.by, byName: e.byName })),
        parts: db.parts.filter((p) => p.ticketId === t.id).map((p) => {
          const st = s && s.stores.find((x) => x.id === p.storeId), it = s && s.items.find((x) => x.id === p.itemId);
          return { id: p.id, storeName: st ? st.name : '', itemName: it ? it.name : '', qty: p.qty, uom: it ? it.issueUom : null, value: p.value, issuedAt: p.issuedAt, issuedBy: p.issuedBy };
        }),
        can: canList(db, t, m, worker, m.manage || leads.includes(t.verticalCode))
      });
    }
    function insertTicket(db, { kind, verticalCode, assetId, departmentId, location, title, description, priority, contactPhone, assetDown, by, ppmDue }) {
      const sla = db.sla.find((x) => x.verticalCode === verticalCode && x.priority === priority) || { respondMinutes: SLA[priority][0], resolveMinutes: SLA[priority][1] };
      const n = next(db, 'ticket'), at = new Date();
      const t = { id: n, ticketNo: `CMP/${fy()}/${pad(n, 6)}`, kind, verticalCode, assetId: assetId || null, departmentId: departmentId || null, location: location || null, title,
        description: description || null, priority, status: 'OPEN', holdReason: null, assetDown: !!assetDown, raisedBy: by, raisedAt: at.toISOString(), contactPhone: contactPhone || null,
        assignedTo: null, assignedAt: null, respondedAt: null, resolvedAt: null, resolvedBy: null, resolution: null, cause: null, byVendor: false, vendorCallNo: null,
        closedAt: null, closedBy: null, rating: null, feedback: null, labourCost: null, ppmDue: ppmDue || null,
        respondBy: new Date(at.getTime() + sla.respondMinutes * 60000).toISOString(), resolveBy: new Date(at.getTime() + sla.resolveMinutes * 60000).toISOString() };
      db.tickets.push(t);
      note(db, t.id, 'RAISED', kind === 'PPM' ? 'Preventive maintenance due ' + H.fmtDate(ppmDue) : 'Raised' + (assetDown ? '; the asset is out of order' : ''), by);
      return t;
    }
    function generatePpm(db, days, by) {
      const until = addDays(today(), Math.max(0, Math.min(90, days))); let made = 0;
      db.assets.filter((a) => a.nextPpmDue && a.nextPpmDue <= until && a.status !== 'CONDEMNED').forEach((a) => {
        if (db.tickets.some((t) => t.assetId === a.id && t.kind === 'PPM' && (t.ppmDue === a.nextPpmDue || OPEN.includes(t.status)))) return;
        const k = db.categories.find((x) => x.id === a.categoryId);
        const t = insertTicket(db, { kind: 'PPM', verticalCode: k.verticalCode, assetId: a.id, departmentId: a.departmentId, location: a.location, title: `Preventive maintenance: ${a.name} (${a.assetNo})`,
          priority: a.criticality === 'HIGH' ? 'P2' : a.criticality === 'LOW' ? 'P4' : 'P3', by, ppmDue: a.nextPpmDue });
        event(db, a.id, 'TICKET', `Preventive maintenance job made (due ${H.fmtDate(a.nextPpmDue)})`, t.id, by);
        made++;
      });
      return made;
    }

    offline.handlers.push(async ({ method, parts, q, body, who }) => {
      if (parts[1] !== 'assets' && parts[1] !== 'mnt') return offline.PASS;
      if (!store.get('hmis.mock.opd', null)) await offline.route('GET', '/api/departments').catch(() => null);
      if (!store.get('hmis.mock.staff', null)) await offline.route('GET', '/api/roles').catch(() => null);
      if (H.scmOffline && !store.get('hmis.mock.scm', null)) await offline.route('GET', '/api/scm/stores').catch(() => null);
      const db = load(); body = body || {};
      const done = (r) => { save(db); return r; };
      const p2 = parts[2] || '', p3 = parts[3] || '';
      const m = me(who);
      // The server makes maintenance jobs every hour; here they are made when the lists are read.
      if (parts[1] === 'mnt' && method === 'GET' && (p2 === 'tickets' || p2 === 'summary') && generatePpm(db, 7, 'system')) save(db);

      if (parts[1] === 'assets') {
        if (p2 === 'setup') return {
          verticals: db.verticals.map((v) => Object.assign({}, v, { assets: db.assets.filter((a) => a.status !== 'CONDEMNED' && (db.categories.find((k) => k.id === a.categoryId) || {}).verticalCode === v.code).length,
            openTickets: db.tickets.filter((t) => t.verticalCode === v.code && OPEN.includes(t.status)).length })).sort((a, b) => a.sort - b.sort),
          categories: db.categories.map((k) => Object.assign({}, k, { verticalName: (db.verticals.find((v) => v.code === k.verticalCode) || {}).name, assets: db.assets.filter((a) => a.categoryId === k.id).length })),
          departments: opd().departments.filter((d) => d.active !== false).map((d) => ({ id: d.id, name: d.name })).sort((a, b) => a.name.localeCompare(b.name))
        };
        if (p2 === 'lookup') {
          const t = (clean(q.get('q'), 60) || '').toLowerCase(); if (t.length < 2) return [];
          return db.assets.filter((a) => a.status !== 'CONDEMNED' && [a.assetNo, a.serialNo, a.tagNo, a.name, a.location].some((x) => x && String(x).toLowerCase().includes(t))).slice(0, 20).map((a) => {
            const d = assetDto(db, a); return { id: a.id, assetNo: a.assetNo, name: a.name, serialNo: a.serialNo, categoryName: d.categoryName, verticalCode: d.verticalCode, departmentName: d.departmentName, location: a.location, status: a.status, departmentId: a.departmentId };
          });
        }
        if (p2 === 'verticals') {
          const code = (q.get('code') || body.code || '').trim().toUpperCase();
          if (!/^[A-Z][A-Z0-9_]{1,9}$/.test(code)) err(400, 'Use 2 to 10 capital letters or digits', 'code');
          const name = clean(body.name, 80); if (!name || name.length < 2) err(400, 'Enter the name', 'name');
          let v = db.verticals.find((x) => x.code === code);
          if (method === 'POST') { if (v) err(400, code + ' is already used', 'code'); v = { code }; db.verticals.push(v); Object.entries(SLA).forEach(([p, [r, f]]) => db.sla.push({ verticalCode: code, priority: p, respondMinutes: r, resolveMinutes: f })); }
          else if (!v) err(404, 'Team not found');
          if (db.verticals.some((x) => x.code !== code && x.name === name)) err(400, 'That name is already used', 'name');
          Object.assign(v, { name, description: clean(body.description, 200), sort: Number(body.sort) || 0, active: body.active !== false });
          return done(v);
        }
        if (p2 === 'categories') {
          const id = q.get('id') ? Number(q.get('id')) : null, name = clean(body.name, 100);
          if (!name || name.length < 2) err(400, 'Enter the name', 'name');
          if (!db.verticals.some((v) => v.code === body.verticalCode)) err(400, 'Choose the team', 'verticalCode');
          if (body.ppmMonths != null && !(body.ppmMonths >= 1 && body.ppmMonths <= 60)) err(400, 'Every 1 to 60 months, or empty for none', 'ppmMonths');
          if (db.categories.some((k) => k.name === name && k.id !== id)) err(400, 'That name is already used', 'name');
          let k = id ? db.categories.find((x) => x.id === id) : null;
          if (id && !k) err(404, 'Category not found');
          if (!k) { k = { id: next(db, 'cat') }; db.categories.push(k); }
          Object.assign(k, { verticalCode: body.verticalCode, name, ppmMonths: body.ppmMonths ?? null, lifeYears: body.lifeYears ?? null, criticality: body.criticality || 'MEDIUM', active: body.active !== false });
          return done(k);
        }
        if (p2 === 'items') {
          const s = scm(); if (!s) return [];
          if (method === 'POST') {
            const it = s.items.find((i) => i.id === Number(body.itemId)); if (!it) err(404, 'Item not found');
            db.assetItems = db.assetItems.filter((x) => x.itemId !== it.id);
            if (body.categoryId) { if (!db.categories.some((k) => k.id === Number(body.categoryId))) err(400, 'Choose the asset category', 'categoryId'); db.assetItems.push({ itemId: it.id, categoryId: Number(body.categoryId) }); }
            return done({ ok: true });
          }
          const t = (clean(q.get('q'), 60) || '').toLowerCase();
          return s.items.filter((i) => t ? (i.active !== false && (i.name.toLowerCase().includes(t) || i.code.toLowerCase() === t)) : db.assetItems.some((x) => x.itemId === i.id)).slice(0, 200).map((i) => {
            const ai = db.assetItems.find((x) => x.itemId === i.id), k = ai ? db.categories.find((c) => c.id === ai.categoryId) : null;
            return { itemId: i.id, itemCode: i.code, itemName: i.name, categoryId: ai ? ai.categoryId : null, categoryName: k ? k.name : null, registered: db.assets.filter((a) => a.itemId === i.id).length };
          }).sort((a, b) => (a.categoryId ? 0 : 1) - (b.categoryId ? 0 : 1) || a.itemName.localeCompare(b.itemName));
        }
        if (p2 === 'intake') {
          const s = scm(); if (!s) return [];
          return s.txns.filter((x) => x.qtyIn > 0 && ['OPENING', 'GRN'].includes(x.txnType) && db.assetItems.some((ai) => ai.itemId === x.itemId)).map((x) => {
            const ai = db.assetItems.find((y) => y.itemId === x.itemId), k = db.categories.find((c) => c.id === ai.categoryId), it = s.items.find((i) => i.id === x.itemId) || {};
            const st = s.stores.find((y) => y.id === x.storeId) || {}, b = s.batches.find((y) => y.batchId === x.batchId) || {}, mf = s.manufacturers.find((y) => y.id === it.manufacturerId);
            return { txnId: x.txnId, txnAt: x.txnAt, refNo: x.refNo, storeName: st.name, itemId: x.itemId, itemName: it.name, manufacturerName: mf ? mf.name : null, categoryId: k.id, categoryName: k.name,
              received: x.qtyIn, registered: db.assets.filter((a) => a.stockTxnId === x.txnId).length, unitCost: x.unitCost, batchNo: b.batchNo || null };
          }).filter((r) => r.registered < r.received).sort((a, b) => String(b.txnAt).localeCompare(String(a.txnAt)));
        }
        if (p2 === 'vendors') {
          const s = scm(); if (!s) return [];
          const t = (clean(q.get('q'), 60) || '').toLowerCase();
          return s.vendors.filter((v) => v.active !== false && (!t || v.name.toLowerCase().includes(t) || v.code.toLowerCase().startsWith(t))).slice(0, 30).map((v) => ({ id: v.id, code: v.code, name: v.name, mobile: v.mobile }));
        }
        if (p2 === 'one') {
          const id = Number(q.get('id')), no = (q.get('no') || '').trim().toUpperCase();
          const a = db.assets.find((x) => x.id === id || (no && x.assetNo === no)); if (!a) err(404, 'Asset not found');
          return assetDto(db, a, true);
        }
        if (p2 === 'move') {
          const a = db.assets.find((x) => x.id === Number(q.get('id'))); if (!a) err(404, 'Asset not found');
          const status = clean(body.status, 12);
          if (status && !STATUS[status]) err(400, 'Choose the status', 'status');
          const old = a.status;
          Object.assign(a, { departmentId: body.departmentId || null, location: clean(body.location, 150), custodian: clean(body.custodian, 100), status: status || a.status, updatedAt: now(), updatedBy: who });
          if (a.status === 'CONDEMNED') a.nextPpmDue = null;
          const where = [(dept(a.departmentId) || {}).name, a.location].filter(Boolean).join(', ');
          event(db, a.id, status && status !== old ? 'STATUS' : 'MOVED', `Moved to ${where}` + (a.custodian ? ` (custodian ${a.custodian})` : '') + (status && status !== old ? `; status ${old} → ${status}` : '') + (clean(body.note, 200) ? '. ' + clean(body.note, 200) : ''), null, who);
          return done(assetDto(db, a, true));
        }
        if (p2 === '' && method === 'GET') {
          const t = (clean(q.get('q'), 60) || '').toLowerCase(), v = q.get('vertical'), cat = Number(q.get('categoryId')) || null, dep = Number(q.get('departmentId')) || null, st = q.get('status'), due = q.get('due');
          const td = today(), in30 = addDays(td, 30), in60 = addDays(td, 60);
          return db.assets.map((a) => assetDto(db, a)).filter((a) =>
            (!t || [a.assetNo, a.name, a.serialNo, a.tagNo, a.model, a.make, a.location, a.custodian].some((x) => x && String(x).toLowerCase().includes(t)))
            && (!v || a.verticalCode === v) && (!cat || a.categoryId === cat) && (!dep || a.departmentId === dep) && (st ? a.status === st : a.status !== 'CONDEMNED')
            && (!due || (due === 'ppm' && a.nextPpmDue && a.nextPpmDue <= in30) || (due === 'contract' && ((a.contractTill && a.contractTill >= td && a.contractTill <= in60) || (a.warrantyTill && a.warrantyTill >= td && a.warrantyTill <= in60)))
              || (due === 'down' && ['OUT_OF_ORDER', 'UNDER_REPAIR'].includes(a.status)))).sort((x, y) => y.assetNo.localeCompare(x.assetNo)).slice(0, Number(q.get('limit')) || 500);
        }
        if (p2 === '' && (method === 'POST' || method === 'PUT')) {
          const id = method === 'PUT' ? Number(q.get('id')) : null, e = {};
          const k = db.categories.find((x) => x.id === Number(body.categoryId));
          const a = { categoryId: Number(body.categoryId), name: clean(body.name, 150), make: clean(body.make, 100), model: clean(body.model, 100), serialNo: (clean(body.serialNo, 80) || '').toUpperCase() || null,
            tagNo: clean(body.tagNo, 40), itemId: body.itemId || null, departmentId: body.departmentId || null, location: clean(body.location, 150), custodian: clean(body.custodian, 100),
            status: body.status || 'IN_USE', criticality: body.criticality || 'MEDIUM', purchaseDate: body.purchaseDate || null, installDate: body.installDate || null, cost: body.cost ?? null,
            supplierId: body.supplierId || null, warrantyTill: body.warrantyTill || null, contractType: body.contractType || 'NONE', contractVendorId: body.contractVendorId || null,
            contractNo: clean(body.contractNo, 60), contractFrom: body.contractFrom || null, contractTill: body.contractTill || null, contractCost: body.contractCost ?? null,
            ppmMonths: body.ppmMonths ?? null, lastPpmDate: body.lastPpmDate || null, nextPpmDue: body.nextPpmDue || null, remarks: clean(body.remarks, 500) };
          if (!a.name || a.name.length < 2) e.name = ['Enter what the asset is'];
          if (!k) e.categoryId = ['Choose what kind of asset it is'];
          if (a.contractType === 'NONE') Object.assign(a, { contractVendorId: null, contractNo: null, contractFrom: null, contractTill: null, contractCost: null });
          else { if (!a.contractVendorId) e.contractVendorId = ['Choose the contract vendor']; if (!a.contractTill) e.contractTill = ['Enter when the contract ends']; if (a.contractFrom && a.contractTill && a.contractTill < a.contractFrom) e.contractTill = ['The contract ends before it starts']; }
          if (a.purchaseDate && a.purchaseDate > today()) e.purchaseDate = ['The date cannot be in the future'];
          if (a.ppmMonths != null && !(a.ppmMonths >= 1 && a.ppmMonths <= 60)) e.ppmMonths = ['Every 1 to 60 months, or empty for none'];
          if (a.serialNo && db.assets.some((x) => x.id !== id && x.serialNo === a.serialNo && (x.itemId || null) === (a.itemId || null) && (x.make || '') === (a.make || ''))) e.serialNo = [`Serial number ${a.serialNo} is already in the register`];
          if (Object.keys(e).length) { const x = new Error(Object.values(e)[0][0]); x.status = 400; x.errors = e; throw x; }
          if (id == null && a.ppmMonths == null) a.ppmMonths = k.ppmMonths;
          if (a.ppmMonths && !a.nextPpmDue) a.nextPpmDue = addMonths(a.lastPpmDate || a.installDate || today(), a.ppmMonths);
          if (!a.ppmMonths || a.status === 'CONDEMNED') a.nextPpmDue = null;
          if (id == null) {
            if (body.stockTxnId) {
              const s = scm(), x = s && s.txns.find((y) => y.txnId === Number(body.stockTxnId)); if (!x) err(400, 'That stock receipt was not found', 'stockTxnId');
              if (db.assets.filter((y) => y.stockTxnId === x.txnId).length >= x.qtyIn) err(400, 'Every unit of that receipt is already registered', 'stockTxnId');
              a.stockTxnId = x.txnId; a.itemId = x.itemId;
            } else a.stockTxnId = null;
            const n = next(db, 'asset');
            Object.assign(a, { id: n, assetNo: `AST/${fy()}/${pad(n, 6)}`, createdAt: now(), updatedAt: now(), updatedBy: who });
            db.assets.push(a);
            event(db, n, 'CREATED', 'Registered' + (a.stockTxnId ? ' from a Stores receipt' : ''), null, who);
            return done(assetDto(db, a, true));
          }
          const old = db.assets.find((x) => x.id === id); if (!old) err(404, 'Asset not found');
          const ch = [];
          if (old.departmentId !== a.departmentId || old.location !== a.location) ch.push('moved to ' + (a.location || '—'));
          if (old.status !== a.status) ch.push(`status ${old.status} → ${a.status}`);
          if (old.custodian !== a.custodian) ch.push('custodian ' + (a.custodian || '—'));
          if (old.contractTill !== a.contractTill || old.contractType !== a.contractType) ch.push(`contract ${a.contractType} till ${H.fmtDate(a.contractTill)}`);
          Object.assign(old, a, { updatedAt: now(), updatedBy: who });
          event(db, id, ch.length && ch.some((c) => c.startsWith('status')) ? 'STATUS' : 'EDITED', ch.length ? ch.join('; ') : 'Details changed', null, who);
          return done(assetDto(db, old, true));
        }
        return offline.PASS;
      }

      /* ---------------- /api/mnt */
      if (p2 === 'tickets' && p3 === '' && method === 'POST') {
        const kind = (body.kind || 'BREAKDOWN').toUpperCase(), pri = (body.priority || 'P3').toUpperCase(), title = (body.title || '').trim();
        if (!['BREAKDOWN', 'SERVICE'].includes(kind)) err(400, 'Choose a breakdown or a service request', 'kind');
        if (!PRI[pri]) err(400, 'Choose how urgent it is', 'priority');
        if (title.length < 3 || title.length > 150) err(400, 'Say in a few words what is wrong', 'title');
        let v = clean(body.verticalCode, 10), dep = body.departmentId || null, loc = clean(body.location, 150), a = null;
        if (body.assetId) {
          a = db.assets.find((x) => x.id === Number(body.assetId)); if (!a) err(400, 'That asset was not found', 'assetId');
          if (a.status === 'CONDEMNED') err(400, 'That asset is condemned', 'assetId');
          v = (db.categories.find((k) => k.id === a.categoryId) || {}).verticalCode; dep = dep || a.departmentId; loc = loc || a.location;
          const open = db.tickets.find((t) => t.assetId === a.id && t.kind !== 'PPM' && OPEN.includes(t.status));
          if (open) err(409, `${a.assetNo} already has an open complaint, ${open.ticketNo}. Add a note to it instead.`);
        }
        if (!v || !db.verticals.some((x) => x.code === v && x.active)) err(400, 'Choose which team should attend', 'verticalCode');
        if (dep && !dept(dep)) err(400, 'Choose a department of this unit', 'departmentId');
        if (!dep && !loc) err(400, 'Say where: the department or the place', 'location');
        const down = !!body.assetDown && !!a;
        const t = insertTicket(db, { kind, verticalCode: v, assetId: a ? a.id : null, departmentId: dep, location: loc, title, description: clean(body.description, 2000), priority: pri, contactPhone: clean(body.contactPhone, 20), assetDown: down, by: who });
        if (a && down && ['IN_USE', 'IN_STORE'].includes(a.status)) { a.status = 'OUT_OF_ORDER'; event(db, a.id, 'STATUS', 'Out of order: complaint raised', t.id, who); }
        else if (a) event(db, a.id, 'TICKET', 'Complaint raised: ' + title, t.id, who);
        return done(ticketDto(db, t, m));
      }
      if (p2 === 'tickets' && p3 === '' && method === 'GET') {
        let scope = (q.get('scope') || 'mine').toLowerCase();
        if (scope !== 'mine' && !m.work && !m.manage) scope = 'mine';
        const teams = teamsOf(db, who), all = (teams.length === 0 && (m.manage || m.work)) || (scope === 'all' && m.manage);
        const st = (q.get('status') || '').toUpperCase(), v = q.get('vertical'), kind = q.get('kind'), t = (clean(q.get('q'), 60) || '').toLowerCase(), days = Number(q.get('days')) || 90;
        const since = Date.now() - days * 86400000;
        return db.tickets.filter((x) => (scope !== 'mine' || x.raisedBy === who) && (scope !== 'assigned' || x.assignedTo === who) && (scope !== 'team' || all || teams.includes(x.verticalCode))
          && (!st || (st === 'OPEN_ALL' ? OPEN.includes(x.status) : x.status === st)) && (!v || x.verticalCode === v) && (!kind || x.kind === kind)
          && (OPEN.includes(x.status) || new Date(x.raisedAt).getTime() > since)).map((x) => listRow(db, x))
          .filter((r) => !t || [r.ticketNo, r.title, r.assetNo, r.location].some((y) => y && y.toLowerCase().includes(t)))
          .sort((a, b) => (OPEN.includes(a.status) ? 0 : 1) - (OPEN.includes(b.status) ? 0 : 1) || a.priority.localeCompare(b.priority) || b.raisedAt.localeCompare(a.raisedAt));
      }
      const tid = Number(q.get('id'));
      const ticket = () => { const t = db.tickets.find((x) => x.id === tid); if (!t) err(404, 'Complaint not found'); return t; };
      if (p2 === 'tickets' && p3 === 'one') return ticketDto(db, ticket(), m);
      if (p2 === 'tickets' && p3 === 'act') {
        const t = ticket(), dto = ticketDto(db, t, m), act = (body.action || '').toLowerCase(), text = clean(body.text, 1000);
        if (!dto.can.includes(act)) err(409, ['close', 'reopen'].includes(act) ? 'Only the person who raised it, or a team lead, can close or reopen it once it is resolved'
          : act === 'cancel' ? 'Only the person who raised it (before it is assigned) or a team lead can cancel it' : `You cannot do that now (the job is ${t.status.toLowerCase().replace('_', ' ')})`);
        const a = t.assetId ? db.assets.find((x) => x.id === t.assetId) : null;
        const respond = () => { t.respondedAt = t.respondedAt || now(); };
        if (act === 'take' || act === 'assign') {
          const to = act === 'take' ? who : clean(body.to, 50); if (!to) err(400, 'Choose who will do it', 'to');
          if (!userOf(to) && to !== who) err(400, 'Unknown user', 'to');
          t.assignedTo = to; t.assignedAt = now(); if (t.status === 'OPEN') t.status = 'ASSIGNED';
          note(db, t.id, 'ASSIGNED', (act === 'take' ? 'Taken by ' : 'Assigned to ') + nameOf(to) + (text ? '. ' + text : ''), who);
        } else if (act === 'start') {
          t.status = 'IN_PROGRESS'; t.holdReason = null; respond();
          if (a && t.assetDown && a.status === 'OUT_OF_ORDER') a.status = 'UNDER_REPAIR';
          note(db, t.id, 'STATUS', 'Work started' + (text ? '. ' + text : ''), who);
        } else if (act === 'hold') {
          if (!text) err(400, 'Say what it is waiting for (spares, vendor, the department …)', 'text');
          t.status = 'ON_HOLD'; t.holdReason = text.slice(0, 200); respond(); note(db, t.id, 'STATUS', 'On hold: ' + text, who);
        } else if (act === 'note') {
          if (!text) err(400, 'Write the note', 'text');
          if (who !== t.raisedBy) respond();
          note(db, t.id, 'NOTE', text, who);
        } else if (act === 'priority') {
          const pri = (body.priority || '').toUpperCase(); if (!PRI[pri]) err(400, 'Choose the priority', 'priority');
          const s = db.sla.find((x) => x.verticalCode === t.verticalCode && x.priority === pri) || { respondMinutes: 240, resolveMinutes: 1440 };
          const r = new Date(t.raisedAt).getTime();
          note(db, t.id, 'STATUS', `Priority ${t.priority} → ${pri}` + (text ? '. ' + text : ''), who);
          Object.assign(t, { priority: pri, respondBy: new Date(r + s.respondMinutes * 60000).toISOString(), resolveBy: new Date(r + s.resolveMinutes * 60000).toISOString() });
        } else if (act === 'resolve') {
          if (!text) err(400, 'Say what was done', 'text');
          if (body.labourCost != null && body.labourCost < 0) err(400, 'The cost cannot be negative', 'labourCost');
          Object.assign(t, { status: 'RESOLVED', resolvedAt: now(), resolvedBy: who, resolution: text, cause: clean(body.cause, 300), byVendor: !!body.byVendor, vendorCallNo: clean(body.vendorCallNo, 60),
            labourCost: body.labourCost ?? null, holdReason: null });
          respond(); note(db, t.id, 'RESOLVED', 'Resolved: ' + text, who);
          if (a && t.kind === 'PPM') { a.lastPpmDate = today(); a.nextPpmDue = a.ppmMonths ? addMonths(today(), a.ppmMonths) : null; event(db, a.id, 'PPM_DONE', 'Preventive maintenance done: ' + text, t.id, who); }
          else if (a) { if (['OUT_OF_ORDER', 'UNDER_REPAIR'].includes(a.status)) a.status = 'IN_USE'; event(db, a.id, 'TICKET', `${t.ticketNo} resolved: ${text}`, t.id, who); }
        } else if (act === 'close') {
          if (body.rating != null && !(body.rating >= 1 && body.rating <= 5)) err(400, 'Rate from 1 to 5', 'rating');
          Object.assign(t, { status: 'CLOSED', closedAt: now(), closedBy: who, rating: body.rating ?? null, feedback: text ? text.slice(0, 300) : null });
          note(db, t.id, 'CLOSED', 'Closed' + (body.rating ? `, rated ${body.rating}/5` : '') + (text ? '. ' + text : ''), who);
        } else if (act === 'reopen') {
          if (!text) err(400, 'Say what is still wrong', 'text');
          Object.assign(t, { status: t.assignedTo ? 'ASSIGNED' : 'OPEN', resolvedAt: null, resolvedBy: null });
          if (a && t.assetDown && a.status === 'IN_USE') a.status = 'OUT_OF_ORDER';
          note(db, t.id, 'REOPENED', 'Reopened: ' + text, who);
        } else if (act === 'cancel') {
          if (!text) err(400, 'Say why it is cancelled', 'text');
          Object.assign(t, { status: 'CANCELLED', closedAt: now(), closedBy: who });
          if (a && t.assetDown && ['OUT_OF_ORDER', 'UNDER_REPAIR'].includes(a.status)) a.status = 'IN_USE';
          note(db, t.id, 'STATUS', 'Cancelled: ' + text, who);
        } else err(400, 'Unknown action', 'action');
        return done(ticketDto(db, t, m));
      }
      if (p2 === 'tickets' && p3 === 'parts') {
        const t = ticket(), dto = ticketDto(db, t, m);
        if (!dto.can.includes('parts')) err(409, 'Spares can be added only by whoever is doing the job, while it is open');
        const s = scm(); if (!s) err(409, 'Stores is not available on this screen');
        const storeId = Number(body.storeId), itemId = Number(body.itemId), qty = Number(body.qty);
        if (!storeId) err(400, 'Choose the store', 'storeId'); if (!itemId) err(400, 'Choose the spare', 'itemId'); if (!(qty > 0)) err(400, 'Enter the quantity', 'qty');
        H.scmOffline.checkStore(s, storeId, who);
        const td = today();
        const bs = s.batches.filter((b) => b.storeId === storeId && b.itemId === itemId && b.qty > 0 && (!b.expiryDate || b.expiryDate >= td))
          .sort((x, y) => (x.expiryDate ? 0 : 1) - (y.expiryDate ? 0 : 1) || String(x.expiryDate).localeCompare(String(y.expiryDate)) || x.batchId - y.batchId);
        const have = bs.reduce((n, b) => n + b.qty, 0);
        if (have < qty) err(409, `Only ${have} in stock in this store`);
        let left = qty, value = 0;
        for (const b of bs) { if (left <= 0) break; const take = Math.min(left, b.qty); const cost = H.scmOffline.stockOut(s, { batchId: b.batchId, qty: take, txnType: 'MAINT_ISSUE', refType: 'JOB', refId: t.id, refNo: t.ticketNo, who }); value += take * cost; left -= take; }
        H.scmOffline.save(s);
        value = Math.round(value * 100) / 100;
        db.parts.push({ id: next(db, 'part'), ticketId: t.id, storeId, itemId, qty, value, issuedAt: now(), issuedBy: who });
        const it = s.items.find((i) => i.id === itemId) || {};
        note(db, t.id, 'PART', `Spare used: ${it.name} × ${qty} (${fmtMoney(value)})`, who);
        return done(ticketDto(db, t, m));
      }
      if (p2 === 'summary') {
        const teams = teamsOf(db, who), all = m.manage || teams.length === 0;
        const open = db.tickets.filter((t) => OPEN.includes(t.status) && (all || teams.includes(t.verticalCode)));
        return { openJobs: open.length, unassigned: open.filter((t) => t.status === 'OPEN').length, late: open.filter((t) => new Date() > new Date(t.resolveBy)).length,
          mine: open.filter((t) => t.assignedTo === who).length, ppmOpen: open.filter((t) => t.kind === 'PPM').length, assetsDown: open.filter((t) => t.assetDown).length };
      }
      if (p2 === 'people') {
        const v = q.get('vertical'), mem = db.team.filter((t) => t.verticalCode === v).map((t) => t.userId);
        const users = staff().users.filter((u) => u.active !== false && (mem.length ? mem.includes(u.id) : true));
        const list = users.map((u) => ({ userId: u.id, username: u.username, displayName: u.displayName, open: db.tickets.filter((t) => t.assignedTo === u.username && ['ASSIGNED', 'IN_PROGRESS', 'ON_HOLD'].includes(t.status)).length }));
        if (!list.some((u) => u.username === who)) list.push({ userId: 0, username: who, displayName: nameOf(who), open: db.tickets.filter((t) => t.assignedTo === who && OPEN.includes(t.status)).length });
        return list.sort((a, b) => a.displayName.localeCompare(b.displayName));
      }
      if (p2 === 'stores') { const s = scm(); if (!s) return []; const ids = H.scmOffline.myStoreIds(s, who); return s.stores.filter((x) => x.active && ids.includes(x.id)).map((x) => ({ id: x.id, name: x.name })); }
      if (p2 === 'stock') {
        const s = scm(); if (!s) return [];
        const sid = Number(q.get('storeId')), t = (clean(q.get('q'), 60) || '').toLowerCase(), td = today(), by = {};
        s.batches.filter((b) => b.storeId === sid && b.qty > 0 && (!b.expiryDate || b.expiryDate >= td)).forEach((b) => { by[b.itemId] = (by[b.itemId] || 0) + b.qty; });
        return Object.entries(by).map(([id, qty]) => { const it = s.items.find((i) => i.id === Number(id)) || {}; return { itemId: Number(id), code: it.code, name: it.name, uom: it.issueUom, qty }; })
          .filter((r) => !t || (r.name || '').toLowerCase().includes(t) || (r.code || '').toLowerCase().startsWith(t)).sort((a, b) => a.name.localeCompare(b.name)).slice(0, 30);
      }
      if (p2 === 'teams' && method === 'GET') return {
        members: db.team.map((t) => { const u = staff().users.find((x) => x.id === t.userId) || {}; return { verticalCode: t.verticalCode, userId: t.userId, username: u.username, displayName: u.displayName, isLead: t.isLead }; }),
        sla: db.sla, users: staff().users.filter((u) => u.active !== false).map((u) => ({ userId: u.id, username: u.username, displayName: u.displayName }))
      };
      if (p2 === 'teams' && method === 'PUT') {
        if (!db.verticals.some((v) => v.code === body.verticalCode)) err(404, 'Team not found');
        db.team = db.team.filter((t) => t.verticalCode !== body.verticalCode);
        const seen = new Set();
        (body.members || []).forEach((x) => { if (!seen.has(x.userId)) { seen.add(x.userId); db.team.push({ verticalCode: body.verticalCode, userId: x.userId, isLead: !!x.isLead }); } });
        return done({ ok: true });
      }
      if (p2 === 'sla' && method === 'PUT') {
        const rows = body || [];
        if (rows.some((r) => !(r.respondMinutes >= 5 && r.respondMinutes <= 20160) || r.resolveMinutes < r.respondMinutes || r.resolveMinutes > 129600 || !PRI[r.priority]))
          err(400, 'Response 5 minutes to 14 days; resolution at least the response time and at most 90 days', 'sla');
        rows.forEach((r) => { const x = db.sla.find((y) => y.verticalCode === r.verticalCode && y.priority === r.priority); if (x) Object.assign(x, r); else if (db.verticals.some((v) => v.code === r.verticalCode)) db.sla.push(Object.assign({}, r)); });
        return done({ ok: true });
      }
      if (p2 === 'ppm' && p3 === 'generate') return done({ made: generatePpm(db, Number(q.get('days') ?? 30), who) });
      return offline.PASS;
    });
  }

  /* ================================================================ shared UI */

  let setupCache = null;
  const setup = () => (setupCache = setupCache || api.get('/api/assets/setup').catch((e) => { setupCache = null; throw e; }));

  /** Asset picker: type an asset no., serial, tag, name or place. onPick(row or null). */
  function assetPicker(host, onPick, initial) {
    host.innerHTML = `<div class="ap"><input type="search" class="ap-q" placeholder="Asset no., serial, tag, name or place (optional)" autocomplete="off">
      <div class="ap-list" hidden></div><div class="ap-chosen" hidden></div></div>`;
    const qEl = $('.ap-q', host), list = $('.ap-list', host), chosen = $('.ap-chosen', host);
    let rows = [];
    const pick = (r) => {
      onPick(r);
      list.hidden = true;
      chosen.hidden = !r; qEl.hidden = !!r;
      if (r) chosen.innerHTML = `<div><strong>${esc(r.assetNo)}</strong> · ${esc(r.name)} ${statusTag(r.status)}<small>${esc([r.categoryName, r.departmentName, r.location].filter(Boolean).join(' · '))}</small></div>
        <button type="button" class="btn btn-ghost btn-sm">Change</button>`;
      else { qEl.value = ''; qEl.focus(); }
    };
    chosen.addEventListener('click', (e) => { if (e.target.closest('button')) pick(null); });
    qEl.addEventListener('input', H.debounce(async () => {
      const t = qEl.value.trim();
      if (t.length < 2) { list.hidden = true; return; }
      try { rows = await api.get('/api/assets/lookup?q=' + encodeURIComponent(t)); } catch { rows = []; }
      list.innerHTML = rows.length ? rows.map((r, i) => `<button type="button" data-i="${i}"><strong>${esc(r.assetNo)}</strong> ${esc(r.name)}<small>${esc([r.serialNo && 'S/N ' + r.serialNo, r.departmentName, r.location].filter(Boolean).join(' · '))}</small></button>`).join('')
        : '<div class="ap-none">No asset found. Leave it empty and describe the place below.</div>';
      list.hidden = false;
    }, 250));
    list.addEventListener('click', (e) => { const b = e.target.closest('[data-i]'); if (b) pick(rows[Number(b.dataset.i)]); });
    if (initial) pick(initial);
  }

  /** Raise a complaint. opts.asset: an asset row to complain about. Resolves with the new ticket (or null). */
  async function raise(opts) {
    opts = opts || {};
    let s;
    try { s = await setup(); } catch (e) { ui.toast(e.message, 'error'); return null; }
    const verticals = s.verticals.filter((v) => v.active);
    const body = document.createElement('div');
    body.className = 'raise-form';
    body.innerHTML = `<div class="fields" style="display:grid;grid-template-columns:repeat(12,1fr);gap:12px 14px">
      <div class="field w12"><span class="label">What is it?</span><div class="seg" id="r-kind">
        <label><input type="radio" name="r-kind" value="BREAKDOWN" checked><span>Something is not working</span></label>
        <label><input type="radio" name="r-kind" value="SERVICE"><span>A request (shift, install, new point …)</span></label></div></div>
      <div class="field w12"><label>Asset <span class="help" style="display:inline">(scan or type its tag; leave empty for rooms, plumbing, lights and the like)</span></label><div id="r-asset"></div></div>
      <div class="field w12" id="r-team-f"><span class="label">Which team<span class="req">*</span></span><div class="seg" id="r-team">${verticals.map((v) => `<label><input type="radio" name="r-team" value="${esc(v.code)}"><span>${esc(v.name)}</span></label>`).join('')}</div>
        <span class="err">Choose which team should attend</span></div>
      <div class="field w12"><label for="r-title">What is wrong<span class="req">*</span></label><input id="r-title" type="text" maxlength="150" placeholder="e.g. Monitor shows no SpO2 reading; AC not cooling in room 304"><span class="err">Say in a few words what is wrong</span></div>
      <div class="field w12"><label for="r-desc">More detail</label><textarea id="r-desc" rows="2" maxlength="2000" placeholder="Error shown, since when, what was tried"></textarea></div>
      <div class="field w6"><label for="r-dep">Department</label><select id="r-dep"></select></div>
      <div class="field w6"><label for="r-loc">Place</label><input id="r-loc" type="text" maxlength="150" placeholder="Floor, room or bed"><span class="err">Say where: the department or the place</span></div>
      <div class="field w12"><span class="label">How urgent</span><div class="seg" id="r-pri">${Object.entries(PRI).map(([k, v]) => `<label title="${esc(v[1])}"><input type="radio" name="r-pri" value="${k}" ${k === 'P3' ? 'checked' : ''}><span>${esc(v[0])}</span></label>`).join('')}</div>
        <span class="help" id="r-pri-help">${esc(PRI.P3[1])}</span></div>
      <div class="field w6" id="r-down-f" hidden><span class="label">The asset</span><div class="checks"><label class="check"><input type="checkbox" id="r-down"> Cannot be used until it is fixed</label></div></div>
      <div class="field w6"><label for="r-phone">Phone / extension to call back</label><input id="r-phone" type="text" maxlength="20" inputmode="tel"></div>
    </div>`;
    ui.fillSelect($('#r-dep', body), s.departments, { placeholder: 'Choose', valueKey: 'id' });
    let asset = null;
    const onAsset = (r) => {
      asset = r;
      $('#r-team-f', body).hidden = !!r;
      $('#r-down-f', body).hidden = !r;
      if (r) { if (r.departmentId) $('#r-dep', body).value = r.departmentId; if (r.location && !$('#r-loc', body).value) $('#r-loc', body).value = r.location; }
    };
    assetPicker($('#r-asset', body), onAsset, opts.asset || null);
    $('#r-pri', body).addEventListener('change', (e) => { $('#r-pri-help', body).textContent = PRI[e.target.value][1]; });
    const d = ui.dialog({ title: 'Raise a complaint', body, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Raise complaint', value: 'save', primary: true }] });
    let made = null;
    d.beforeClose = (btn) => {
      if (btn !== 'save') return true;
      const val = (n) => { const x = $(`input[name="${n}"]:checked`, body); return x ? x.value : null; };
      const title = $('#r-title', body).value.trim(), team = val('r-team'), dep = Number($('#r-dep', body).value) || null, loc = $('#r-loc', body).value.trim();
      const mark = (sel, ok) => { $(sel, body).closest('.field').classList.toggle('invalid', !ok); return ok; };
      const ok = [mark('#r-title', title.length >= 3), asset ? true : mark('#r-team', !!team), mark('#r-loc', !!(dep || loc))].every(Boolean);
      if (!ok) return false;
      const payload = { kind: val('r-kind'), assetId: asset ? asset.id : null, verticalCode: asset ? null : team, title, description: $('#r-desc', body).value.trim() || null,
        departmentId: dep, location: loc || null, priority: val('r-pri'), assetDown: !!asset && $('#r-down', body).checked, contactPhone: $('#r-phone', body).value.trim() || null };
      return api.post('/api/mnt/tickets', payload).then((t) => { made = t; ui.toast(`Complaint ${t.ticketNo} raised with ${t.verticalName}`); return true; })
        .catch((e) => { ui.toast(e.message, 'error'); return false; });
    };
    await d.result;
    return made;
  }

  const KIND_ICON = { RAISED: '●', ASSIGNED: '→', STATUS: '◆', NOTE: '✎', PART: '⚙', RESOLVED: '✓', CLOSED: '■', REOPENED: '↺' };

  /** The job card. onChange(ticket) after every action. */
  async function openTicket(id, onChange) {
    let t;
    try { t = await api.get('/api/mnt/tickets/one?id=' + id); } catch (e) { ui.toast(e.message, 'error'); return; }
    const body = document.createElement('div');
    body.className = 'job';
    const d = ui.dialog({ title: t.ticketNo, body, wide: true });
    const draw = () => {
      $('.modal-head h2', d).textContent = `${t.ticketNo} · ${KIND[t.kind]}`;
      const sla = OPEN.includes(t.status) || t.resolvedAt
        ? `<span class="${t.late ? 'late' : ''}">Fix ${dueText(t.resolveBy, t.resolvedAt)}</span>` : '';
      const contract = t.assetId ? (t.contractType && t.contractType !== 'NONE' && t.contractTill && t.contractTill >= H.today()
        ? `<span class="tag info">${esc(t.contractType)} with ${esc(t.contractVendorName || '')} till ${esc(H.fmtDate(t.contractTill))}</span>`
        : t.warrantyTill && t.warrantyTill >= H.today() ? `<span class="tag info">Under warranty till ${esc(H.fmtDate(t.warrantyTill))}</span>` : '<span class="tag">No warranty or contract</span>') : '';
      body.innerHTML = `<div class="job-head">
          <div class="job-title"><h3>${esc(t.title)}</h3>
            <div class="job-tags">${ticketTag(t.status)} ${priTag(t.priority)} <span class="tag">${esc(t.verticalName)}</span>${t.assetDown ? ' <span class="tag danger">Asset down</span>' : ''} ${sla}</div></div>
          <div class="job-acts">${actionButtons(t.can)}</div></div>
        <div class="job-grid">
          <div class="job-main">
            ${t.description ? `<p class="job-desc">${esc(t.description)}</p>` : ''}
            ${t.holdReason ? `<p class="job-hold"><strong>On hold:</strong> ${esc(t.holdReason)}</p>` : ''}
            ${t.resolution ? `<div class="job-res"><strong>What was done:</strong> ${esc(t.resolution)}${t.cause ? `<br><strong>Cause:</strong> ${esc(t.cause)}` : ''}${t.byVendor ? `<br>By the vendor${t.vendorCallNo ? ', call no. ' + esc(t.vendorCallNo) : ''}` : ''}${t.labourCost ? `<br>Labour / vendor cost ${esc(fmtMoney(t.labourCost))}` : ''}</div>` : ''}
            <h4>History</h4>
            <ol class="timeline">${t.events.map((e) => `<li class="ev-${esc(e.kind.toLowerCase())}"><span class="ev-dot">${KIND_ICON[e.kind] || '●'}</span><div><div class="ev-text">${esc(e.text)}</div><small>${esc(e.byName || e.by)} · ${esc(H.fmtDateTime(e.at))}</small></div></li>`).join('')}</ol>
            <h4>Spares used ${t.can.includes('parts') ? '<button type="button" class="btn btn-sm" data-act="parts">Add spare from store</button>' : ''}</h4>
            ${t.parts.length ? `<table class="data compact"><thead><tr><th>Spare</th><th>Store</th><th class="num">Qty</th><th class="num">Value</th><th>Issued</th></tr></thead><tbody>
              ${t.parts.map((p) => `<tr><td>${esc(p.itemName)}</td><td>${esc(p.storeName)}</td><td class="num">${esc(p.qty)} ${esc(p.uom || '')}</td><td class="num">${esc(fmtMoney(p.value))}</td><td>${esc(H.fmtDateTime(p.issuedAt))}</td></tr>`).join('')}
              <tr class="total"><td colspan="3">Total</td><td class="num">${esc(fmtMoney(t.parts.reduce((n, p) => n + p.value, 0)))}</td><td></td></tr></tbody></table>` : '<p class="muted">None</p>'}
          </div>
          <dl class="job-side">
            ${t.assetId ? `<dt>Asset</dt><dd><a href="${H.root()}asset/register.html?id=${t.assetId}">${esc(t.assetNo)}</a> ${esc(t.assetName)}<br>${statusTag(t.assetStatus)} ${contract}</dd>` : ''}
            <dt>Where</dt><dd>${esc([t.departmentName, t.location].filter(Boolean).join(', ') || '—')}</dd>
            <dt>Raised</dt><dd>${esc(t.raisedByName || t.raisedBy)}, ${esc(H.fmtDateTime(t.raisedAt))}${t.contactPhone ? `<br>Call back on ${esc(t.contactPhone)}` : ''}</dd>
            <dt>Being done by</dt><dd>${esc(t.assignedName || 'Not assigned yet')}</dd>
            <dt>Respond by</dt><dd>${esc(H.fmtDateTime(t.respondBy))}${t.respondedAt ? ` · responded ${esc(H.fmtDateTime(t.respondedAt))}` : ''}</dd>
            <dt>Fix by</dt><dd>${esc(H.fmtDateTime(t.resolveBy))}${t.resolvedAt ? ` · fixed ${esc(H.fmtDateTime(t.resolvedAt))}` : ''}</dd>
            ${t.ppmDue ? `<dt>Maintenance due</dt><dd>${esc(H.fmtDate(t.ppmDue))}</dd>` : ''}
            ${t.rating ? `<dt>Rating</dt><dd>${'★'.repeat(t.rating)}${'☆'.repeat(5 - t.rating)}${t.feedback ? '<br>' + esc(t.feedback) : ''}</dd>` : ''}
          </dl>
        </div>`;
    };
    function actionButtons(can) {
      const L = [['take', 'Take this job', 'primary'], ['start', 'Start work', 'primary'], ['resolve', 'Mark fixed', 'primary'], ['close', 'Confirm fixed and close', 'primary'],
        ['assign', 'Assign'], ['hold', 'Put on hold'], ['note', 'Add note'], ['priority', 'Change priority'], ['reopen', 'Not fixed: reopen'], ['cancel', 'Cancel complaint', 'danger']];
      return L.filter(([k]) => can.includes(k)).map(([k, l, cls]) => `<button type="button" class="btn btn-sm ${cls ? 'btn-' + cls : ''}" data-act="${k}">${esc(l)}</button>`).join('');
    }
    const after = (nt) => { t = nt; draw(); if (onChange) onChange(t); };
    draw();
    body.addEventListener('click', async (e) => {
      const b = e.target.closest('[data-act]'); if (!b) return;
      const act = b.dataset.act;
      if (act === 'take' || act === 'start') {
        b.disabled = true;
        try { after(await api.post('/api/mnt/tickets/act?id=' + t.id, { action: act })); ui.toast(act === 'take' ? 'The job is yours' : 'Work started'); } catch (x) { ui.toast(x.message, 'error'); b.disabled = false; }
        return;
      }
      if (act === 'parts') { const nt = await partDialog(t); if (nt) after(nt); return; }
      const nt = await actionDialog(t, act); if (nt) after(nt);
    });
    await d.result;
  }

  async function actionDialog(t, act) {
    const T = { assign: 'Assign the job', hold: 'Put on hold', note: 'Add a note', priority: 'Change priority', resolve: 'Mark fixed', close: 'Confirm it is fixed', reopen: 'Not fixed: reopen', cancel: 'Cancel the complaint' };
    const ask = { hold: 'What is it waiting for?', note: 'Note', resolve: 'What was done?', close: 'Comments (optional)', reopen: 'What is still wrong?', cancel: 'Why is it cancelled?', assign: 'Note (optional)', priority: 'Why (optional)' };
    const body = document.createElement('div');
    body.innerHTML = `<div class="fields" style="display:grid;grid-template-columns:repeat(12,1fr);gap:12px 14px">
      ${act === 'assign' ? '<div class="field w12"><label for="a-to">Give it to<span class="req">*</span></label><select id="a-to"><option value="">Loading…</option></select><span class="err">Choose who will do it</span></div>' : ''}
      ${act === 'priority' ? `<div class="field w12"><span class="label">Priority</span><div class="seg">${Object.entries(PRI).map(([k, v]) => `<label><input type="radio" name="a-pri" value="${k}" ${k === t.priority ? 'checked' : ''}><span>${esc(v[0])}</span></label>`).join('')}</div>
        <span class="help">The response and fix times are worked out again from when it was raised.</span></div>` : ''}
      ${act === 'close' ? `<div class="field w12"><span class="label">How was the service?</span><div class="stars" id="a-rate">${[1, 2, 3, 4, 5].map((n) => `<button type="button" data-n="${n}" aria-label="${n} of 5">☆</button>`).join('')}</div></div>` : ''}
      <div class="field w12"><label for="a-text">${esc(ask[act])}${['hold', 'note', 'resolve', 'reopen', 'cancel'].includes(act) ? '<span class="req">*</span>' : ''}</label><textarea id="a-text" rows="3" maxlength="1000"></textarea><span class="err">Please write this</span></div>
      ${act === 'resolve' ? `<div class="field w6"><label for="a-cause">Cause</label><input id="a-cause" type="text" maxlength="300" placeholder="e.g. Worn cable, user error, power surge"></div>
        <div class="field w6"><label for="a-cost">Labour / vendor cost (₹)</label><input id="a-cost" type="number" min="0" step="0.01"></div>
        <div class="field w6"><span class="label">Fixed by</span><div class="checks"><label class="check"><input type="checkbox" id="a-vendor"> The vendor (warranty, AMC or CMC)</label></div></div>
        <div class="field w6"><label for="a-call">Vendor call / service report no.</label><input id="a-call" type="text" maxlength="60"></div>` : ''}
    </div>`;
    let rating = null;
    if (act === 'assign') api.get('/api/mnt/people?vertical=' + encodeURIComponent(t.verticalCode)).then((ps) => {
      ui.fillSelect($('#a-to', body), ps.map((p) => ({ code: p.username, name: `${p.displayName} (${p.open} open)` })), { placeholder: 'Choose', value: t.assignedTo || '' });
    }).catch((e) => ui.toast(e.message, 'error'));
    if (act === 'close') $('#a-rate', body).addEventListener('click', (e) => {
      const b = e.target.closest('[data-n]'); if (!b) return; rating = Number(b.dataset.n);
      $$('#a-rate button', body).forEach((x) => { x.textContent = Number(x.dataset.n) <= rating ? '★' : '☆'; x.classList.toggle('on', Number(x.dataset.n) <= rating); });
    });
    const d = ui.dialog({ title: T[act] + ' · ' + t.ticketNo, body, buttons: [{ label: 'Back', value: 'cancel' }, { label: T[act], value: 'save', primary: act !== 'cancel', danger: act === 'cancel' }] });
    let out = null;
    d.beforeClose = (btn) => {
      if (btn !== 'save') return true;
      const text = $('#a-text', body).value.trim();
      const need = ['hold', 'note', 'resolve', 'reopen', 'cancel'].includes(act);
      $('#a-text', body).closest('.field').classList.toggle('invalid', need && !text);
      if (need && !text) return false;
      const p = { action: act, text: text || null };
      if (act === 'assign') { p.to = $('#a-to', body).value; $('#a-to', body).closest('.field').classList.toggle('invalid', !p.to); if (!p.to) return false; }
      if (act === 'priority') p.priority = ($('input[name="a-pri"]:checked', body) || {}).value;
      if (act === 'close') p.rating = rating;
      if (act === 'resolve') { p.cause = $('#a-cause', body).value.trim() || null; p.labourCost = $('#a-cost', body).value === '' ? null : Number($('#a-cost', body).value); p.byVendor = $('#a-vendor', body).checked; p.vendorCallNo = $('#a-call', body).value.trim() || null; }
      return api.post('/api/mnt/tickets/act?id=' + t.id, p).then((nt) => { out = nt; ui.toast(T[act] + ': done'); return true; }).catch((e) => { ui.toast(e.message, 'error'); return false; });
    };
    await d.result;
    return out;
  }

  async function partDialog(t) {
    const body = document.createElement('div');
    body.innerHTML = `<div class="fields" style="display:grid;grid-template-columns:repeat(12,1fr);gap:12px 14px">
      <div class="field w12"><label for="p-store">From store<span class="req">*</span></label><select id="p-store"><option value="">Loading…</option></select><span class="err">Choose the store</span></div>
      <div class="field w9"><label for="p-q">Spare<span class="req">*</span></label><input id="p-q" type="search" placeholder="Type to find the item in stock" autocomplete="off"><div class="ap-list" id="p-list" hidden></div><span class="err">Choose the spare</span></div>
      <div class="field w3"><label for="p-qty">Quantity<span class="req">*</span></label><input id="p-qty" type="number" min="0" step="any" value="1"><span class="help" id="p-have"></span><span class="err">Enter the quantity</span></div>
      <p class="help" style="grid-column:span 12;margin:0">Issued first-expiry-first from the store and written in the Stores ledger against ${esc(t.ticketNo)}.</p></div>`;
    let item = null, rows = [];
    api.get('/api/mnt/stores').then((ss) => {
      ui.fillSelect($('#p-store', body), ss, { placeholder: ss.length ? 'Choose' : 'You are not assigned to any store', valueKey: 'id' });
      if (ss.length === 1) $('#p-store', body).value = ss[0].id;
    }).catch((e) => ui.toast(e.message, 'error'));
    const find = H.debounce(async () => {
      const sid = $('#p-store', body).value; if (!sid) return;
      try { rows = await api.get(`/api/mnt/stock?storeId=${sid}&q=${encodeURIComponent($('#p-q', body).value.trim())}`); } catch { rows = []; }
      $('#p-list', body).innerHTML = rows.length ? rows.map((r, i) => `<button type="button" data-i="${i}">${esc(r.name)}<small>${esc(r.code)} · ${esc(r.qty)} ${esc(r.uom || '')} in stock</small></button>`).join('') : '<div class="ap-none">Nothing in stock that matches</div>';
      $('#p-list', body).hidden = false;
    }, 250);
    $('#p-q', body).addEventListener('input', () => { item = null; $('#p-have', body).textContent = ''; find(); });
    $('#p-q', body).addEventListener('focus', find);
    $('#p-store', body).addEventListener('change', () => { item = null; $('#p-q', body).value = ''; find(); });
    $('#p-list', body).addEventListener('click', (e) => {
      const b = e.target.closest('[data-i]'); if (!b) return; item = rows[Number(b.dataset.i)];
      $('#p-q', body).value = item.name; $('#p-have', body).textContent = `${item.qty} ${item.uom || ''} in stock`; $('#p-list', body).hidden = true;
    });
    const d = ui.dialog({ title: 'Add spare · ' + t.ticketNo, body, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Issue spare', value: 'save', primary: true }] });
    let out = null;
    d.beforeClose = (btn) => {
      if (btn !== 'save') return true;
      const sid = Number($('#p-store', body).value), qty = Number($('#p-qty', body).value);
      const mark = (sel, ok) => { $(sel, body).closest('.field').classList.toggle('invalid', !ok); return ok; };
      if (![mark('#p-store', !!sid), mark('#p-q', !!item), mark('#p-qty', qty > 0)].every(Boolean)) return false;
      return api.post('/api/mnt/tickets/parts?id=' + t.id, { storeId: sid, itemId: item.itemId, qty }).then((nt) => { out = nt; ui.toast(`Issued ${item.name} × ${qty}`); return true; })
        .catch((e) => { ui.toast(e.message, 'error'); return false; });
    };
    await d.result;
    return out;
  }

  /* ---------------- QR asset tags */
  let printLoad = null;
  const loadPrint = () => (printLoad = printLoad || new Promise((res, rej) => {
    if (window.HMIS.print && window.HMIS.print.qrSvg) { res(); return; }
    const s = document.createElement('script'); s.src = H.root() + 'assets/fx-print.js'; s.onload = res; s.onerror = rej; document.head.appendChild(s);
  }));
  /** The address a tag's QR code opens: the asset page of this HMIS (it offers "Raise a complaint" to anyone signed in). */
  function tagUrl(a) {
    const base = new URL(H.root() + 'asset/register.html', location.href);
    base.search = '?no=' + encodeURIComponent(a.assetNo);
    return base.href;
  }
  async function printLabels(assets) {
    try { await loadPrint(); } catch { ui.toast('Could not load the print tools', 'error'); return; }
    const P = window.HMIS.print;
    const name = H.brand && H.brand.displayName ? H.brand.displayName() : '';
    const cards = assets.map((a) => `<div class="lbl"><div class="qr">${P.qrSvg(tagUrl(a))}</div><div class="tx">
      <div class="h">${esc(name)}</div><div class="no">${esc(a.assetNo)}</div><div class="nm">${esc(a.name)}</div>
      <div class="sm">${esc([a.make, a.model].filter(Boolean).join(' '))}${a.serialNo ? ' · S/N ' + esc(a.serialNo) : ''}</div>
      <div class="sm">${esc(a.verticalName || '')} · Scan to report a fault</div></div></div>`).join('');
    P.printHtml(`<!doctype html><html><head><meta charset="utf-8"><title>Asset tags</title><style>
      @page { size: A4; margin: 10mm; } body { font-family: Arial, sans-serif; margin: 0; }
      .sheet { display: grid; grid-template-columns: repeat(3, 1fr); gap: 4mm; }
      .lbl { border: 0.3mm solid #000; border-radius: 2mm; padding: 2mm; display: flex; gap: 2mm; align-items: center; height: 30mm; box-sizing: border-box; break-inside: avoid; }
      .qr { width: 25mm; height: 25mm; flex: none; } .qr svg { width: 100%; height: 100%; }
      .tx { min-width: 0; font-size: 7.5pt; line-height: 1.25; } .h { font-weight: 700; font-size: 7pt; text-transform: uppercase; }
      .no { font-weight: 700; font-size: 10pt; } .nm { font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; } .sm { color: #333; }
    </style></head><body><div class="sheet">${cards}</div></body></html>`);
  }

  H.assets = { STATUS, TSTATUS, PRI, KIND, CRIT, OPEN, statusTag, ticketTag, priTag, fmtMins, dueText, fmtMoney, setup, raise, openTicket, printLabels, assetPicker, tagUrl,
    resetSetup: () => { setupCache = null; } };
})();
