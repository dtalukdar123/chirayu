/*
 * Offline test mode for the in-patient masters (no server). Same rules as Ipd/IpdService.cs.
 * Load after hmis.js (and staff-offline.js, opd-offline.js, billing-offline.js, scm-offline.js for users, departments, services and stores).
 * Data: localStorage 'hmis.mock.ipd'. Does nothing when a server is configured.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  if (!H || !H.config.offline) return;
  const { store, offline } = H;
  const KEY = 'hmis.mock.ipd';
  const pad = (n, w) => String(n).padStart(w, '0');
  const clean = (v, max) => { const t = String(v ?? '').trim(); return t ? t.slice(0, max) : null; };
  const upper = (v, max) => { const t = clean(v, max); return t && t.toUpperCase(); };
  function err(status, message, field) { const e = new Error(message); e.status = status; if (field) e.errors = { [field]: [message] }; throw e; }
  function bad(errors) { const k = Object.keys(errors); const e = new Error(k.length === 1 ? errors[k[0]][0] : 'Some fields need attention'); e.status = 400; e.errors = errors; throw e; }
  const next = (db, k) => (db.seq[k] = (db.seq[k] || 0) + 1);
  const lookups = () => window.HMIS_LOOKUPS.lookups;
  const lookupOk = (type, code) => ((lookups()[type] || []).some((x) => x.code === code && x.active !== false));
  const lookupName = (type, code) => ((lookups()[type] || []).find((x) => x.code === code) || {}).name || null;
  const staffUsers = () => ((store.get('hmis.mock.staff', null) || {}).users || [{ id: 1, username: 'admin', displayName: 'Administrator', active: true }]);
  const departments = () => ((store.get('hmis.mock.opd', null) || {}).departments || []);
  const scmStores = () => ((store.get('hmis.mock.scm', null) || {}).stores || []);
  const billing = () => store.get('hmis.mock.billing', null);
  const GENDERS = ['ANY', 'MALE', 'FEMALE'], AGES = ['ALL', 'ADULT', 'CHILD', 'NEONATE'], STATUSES = ['ACTIVE', 'MAINTENANCE', 'BLOCKED', 'INACTIVE'];
  const RX = { ward: /^[A-Z0-9]{1,6}$/, room: /^[A-Z0-9][A-Z0-9/-]{0,7}$/, label: /^[A-Z0-9]{1,4}$/, prefix: /^[A-Z0-9]{0,4}$/ };
  const BED_SERVICES = [['Bed charges', 'DAY', true], ['Nursing charges', 'DAY', true], ['Resident doctor (RMO) charges', 'DAY', true], ['Admission charges', 'EACH', false]];
  // Sample ward-class rates (offline only; the real ones are entered in the service master).
  const SAMPLE_RATES = { 'Bed charges': { GENERAL: 1500, SEMI_PVT: 2500, PRIVATE: 4000, DELUXE: 6000, SUITE: 9000, HDU: 6000, ICU: 8000, NICU: 6000, PICU: 7000, DAYCARE: 800, ER: 1000 },
    'Nursing charges': { GENERAL: 500, SEMI_PVT: 700, PRIVATE: 900, DELUXE: 1100, SUITE: 1300, HDU: 1500, ICU: 2000, NICU: 1800, PICU: 1800 },
    'Resident doctor (RMO) charges': { GENERAL: 400, SEMI_PVT: 500, PRIVATE: 600, DELUXE: 800, SUITE: 1000, HDU: 1000, ICU: 1500, NICU: 1200, PICU: 1200 },
    'Admission charges': { GENERAL: 300, SEMI_PVT: 500, PRIVATE: 700, DELUXE: 1000, SUITE: 1500, HDU: 1000, ICU: 1000, NICU: 1000, PICU: 1000 } };
  const BED_TYPES = [['General ward bed', 'GENERAL', 1, 0, 0, 5000], ['Semi-private bed', 'SEMI_PVT', 1, 0, 0, 15000], ['Private room', 'PRIVATE', 1, 0, 0, 25000],
    ['Deluxe room', 'DELUXE', 1, 0, 0, 40000], ['Suite', 'SUITE', 1, 0, 0, 60000], ['HDU bed', 'HDU', 1, 1, 0, 40000], ['ICU bed', 'ICU', 1, 1, 0, 50000],
    ['NICU bed / incubator', 'NICU', 1, 1, 0, 30000], ['PICU bed', 'PICU', 1, 1, 0, 40000], ['Day-care bed', 'DAYCARE', 0, 0, 0, null], ['Emergency observation bed', 'ER', 0, 0, 1, null]];

  function floorName(level) {
    if (level === 0) return 'Ground floor';
    if (level < 0) return `Basement ${-level}`;
    const t = level % 100, u = level % 10;
    return `${level}${t >= 11 && t <= 13 ? 'th' : u === 1 ? 'st' : u === 2 ? 'nd' : u === 3 ? 'rd' : 'th'} floor`;
  }
  function nextLabels(used, count, style) {
    const taken = new Set(used.map((x) => x.toUpperCase())), out = [];
    for (let i = 1; out.length < count && i <= 400; i++) {
      let l;
      if (style === 'NUMBER') l = String(i);
      else if (style === 'NUMBER2') l = pad(i, 2);
      else { const n = i - 1; l = n < 26 ? String.fromCharCode(65 + n) : String.fromCharCode(65 + Math.floor(n / 26) - 1) + String.fromCharCode(65 + (n % 26)); }
      if (!taken.has(l)) out.push(l);
    }
    return out;
  }
  function codeList(codes, type, field, what) {
    const list = Array.from(new Set((codes || []).map((x) => String(x || '').trim().toUpperCase()).filter(Boolean)));
    if (!list.length) return null;
    const badOne = list.find((x) => !lookupOk(type, x));
    if (badOne) err(400, `${what} '${badOne}' is not in the list`, field);
    return list.join(',');
  }
  const csv = (v) => (v ? v.split(',').filter(Boolean) : []);
  const styleOf = (v) => ({ NUMBER: 'NUMBER', NUMBER2: 'NUMBER2' })[upper(v, 10)] || 'LETTER';
  // Open ward: WARD-01. Room with an occupancy: 301 (single), 301-A, 301-B (sharing). Older rooms: WARD-ROOM-BED.
  const bedCode = (ward, room, label) => (room.isOpenBay ? `${ward.code}-${label}` : !room.occupancy ? `${ward.code}-${room.roomNo}-${label}`
    : room.occupancy === 1 && label === 'A' ? room.roomNo : `${room.roomNo}-${label}`);
  const recodeRoom = (db, w, r) => {
    db.beds.filter((x) => x.roomId === r.id).forEach((x) => { x.code = bedCode(w, r, x.label); });
    const codes = db.beds.filter((x) => x.roomId === r.id).map((x) => x.code);
    if (db.beds.some((x) => x.roomId !== r.id && codes.includes(x.code))) err(409, 'A bed with this number is already in another ward. Room numbers must be unique in the hospital: use another room number (e.g. with the floor or block, like B301).');
  };
  const roomNoFree = (db, numbers, exceptId) => {
    const used = db.rooms.find((x) => !x.isOpenBay && x.occupancy && numbers.includes(x.roomNo) && x.id !== exceptId);
    if (used) err(400, `Room ${used.roomNo} is already in ${(db.wards.find((w) => w.id === used.wardId) || {}).name}. Room numbers are bed numbers, so each is used once in the hospital.`, numbers.length === 1 ? 'roomNo' : 'from');
  };
  // The ward's open area: beds standing in the ward itself (no room). Made when first needed.
  function openBay(db, w) {
    let r = db.rooms.find((x) => x.wardId === w.id && x.isOpenBay);
    if (!r) { r = { id: next(db, 'room'), wardId: w.id, roomNo: '-', isOpenBay: true, isIsolation: false, facilities: null, remarks: null, sortOrder: 0, active: true }; db.rooms.push(r); }
    return r;
  }

  async function ensureServices() {
    if (!billing()) await offline.route('GET', '/api/billing/services').catch(() => null);
    const have = (await offline.route('GET', '/api/billing/services?group=BED&all=1').catch(() => [])) || [];
    for (const [name, unit, auto] of BED_SERVICES) {
      if (have.some((s) => s.name === name)) continue;
      const rates = Object.entries(SAMPLE_RATES[name] || {}).map(([wardClassCode, price]) => ({ wardClassCode, price, doctorShareValue: null }));
      await offline.route('POST', '/api/billing/services', { name, groupCode: 'BED', price: 0, chargeUnit: unit, autoPost: auto, allowZeroRate: true, billHeadCode: 'ROOM', rates }).catch(() => null);
    }
    return ((billing() || {}).services || []).filter((s) => s.groupCode === 'BED');
  }

  async function load() {
    let db = store.get(KEY, null);
    if (db) return db;
    db = { buildings: [], floors: [], ns: [], nsUsers: {}, bedTypes: [], charges: [], wards: [], wardDeps: [], rooms: [], beds: [], seq: {} };
    const svcs = await ensureServices();
    const sid = (n) => (svcs.find((s) => s.name === n) || {}).id;
    BED_TYPES.forEach(([name, wc, census, critical, transit, adv], i) => {
      const t = { id: next(db, 'bt'), name, wardClassCode: wc, countsInCensus: !!census, isCritical: !!critical, isTransit: !!transit, minimumAdvance: adv, description: null, sortOrder: (i + 1) * 10, active: true };
      t.code = 'BT' + pad(t.id, 2);
      db.bedTypes.push(t);
      BED_SERVICES.forEach(([n, unit], j) => {
        if (n !== 'Bed charges' && !census) return;
        if (sid(n)) db.charges.push({ bedTypeId: t.id, serviceId: sid(n), chargeWhen: unit === 'DAY' ? 'DAILY' : 'ONCE', sortOrder: (j + 1) * 10 });
      });
    });
    const b = { id: next(db, 'bld'), code: 'BLD01', name: 'Main block', sortOrder: 10, active: true };
    db.buildings.push(b);
    db.floors.push({ id: next(db, 'floor'), buildingId: b.id, levelNo: 0, name: 'Ground floor', active: true });
    store.set(KEY, db);
    return db;
  }
  const save = (db) => { if (!store.set(KEY, db)) err(507, 'This browser has no room left in offline test mode.'); };

  /* ---------------- views */
  const roomOf = (db, id) => db.rooms.find((r) => r.id === id);
  const wardOf = (db, id) => db.wards.find((w) => w.id === id);
  const typeOf = (db, id) => db.bedTypes.find((t) => t.id === id);
  const floorOf = (db, id) => db.floors.find((f) => f.id === id);
  const bldOf = (db, id) => db.buildings.find((x) => x.id === id);
  function wardBeds(db, wardId, roomsActiveOnly) {
    const rooms = db.rooms.filter((r) => r.wardId === wardId && (!roomsActiveOnly || r.active)).map((r) => r.id);
    return db.beds.filter((x) => rooms.includes(x.roomId));
  }
  function floorDto(db, f) {
    const wards = db.wards.filter((w) => w.floorId === f.id);
    return Object.assign({}, f, { wardCount: wards.filter((w) => w.active).length, bedCount: wards.reduce((n, w) => n + wardBeds(db, w.id, false).filter((x) => x.status !== 'INACTIVE').length, 0) });
  }
  function bedDto(db, x) {
    const t = typeOf(db, x.bedTypeId) || {}, p = x.parentBedId ? db.beds.find((y) => y.id === x.parentBedId) : null;
    return Object.assign({}, x, { bedTypeName: t.name, countsInCensus: !!t.countsInCensus, isCritical: !!t.isCritical, parentBedCode: p ? p.code : null, equipment: csv(x.equipment) });
  }
  function roomDto(db, r) {
    return Object.assign({}, r, { isOpenBay: !!r.isOpenBay, facilities: csv(r.facilities),
      beds: db.beds.filter((x) => x.roomId === r.id).sort((a, b) => (a.sortOrder - b.sortOrder) || a.label.length - b.label.length || a.label.localeCompare(b.label)).map((x) => bedDto(db, x)) });
  }
  function wardDto(db, w, withRooms) {
    const f = floorOf(db, w.floorId) || {}, b = bldOf(db, f.buildingId) || {}, ns = db.ns.find((n) => n.id === w.nursingStationId), t = typeOf(db, w.defaultBedTypeId);
    const beds = wardBeds(db, w.id, true);
    const inUse = beds.filter((x) => x.status !== 'INACTIVE');
    const deps = db.wardDeps.filter((d) => d.wardId === w.id).map((d) => ({ wardId: w.id, departmentId: d.departmentId, name: (departments().find((x) => x.id === d.departmentId) || {}).name || '?', isPrimary: d.isPrimary }))
      .sort((a, b) => (b.isPrimary - a.isPrimary) || a.name.localeCompare(b.name));
    const out = Object.assign({ bedLayout: 'OPEN' }, w, { floorName: f.name, levelNo: f.levelNo, buildingId: b.id, buildingName: b.name, nursingStationName: ns ? ns.name : null,
      defaultBedTypeName: t ? t.name : null, roomCount: db.rooms.filter((r) => r.wardId === w.id && r.active && !r.isOpenBay).length, bedCount: inUse.length,
      censusBeds: inUse.filter((x) => (typeOf(db, x.bedTypeId) || {}).countsInCensus).length, activeBeds: beds.filter((x) => x.status === 'ACTIVE').length,
      maintenanceBeds: beds.filter((x) => x.status === 'MAINTENANCE').length, blockedBeds: beds.filter((x) => x.status === 'BLOCKED').length, departments: deps, rooms: null });
    if (withRooms) out.rooms = db.rooms.filter((r) => r.wardId === w.id).sort((a, c) => (a.sortOrder - c.sortOrder) || a.roomNo.length - c.roomNo.length || a.roomNo.localeCompare(c.roomNo)).map((r) => roomDto(db, r));
    return out;
  }
  function nsDto(db, n) {
    const f = floorOf(db, n.floorId), b = f ? bldOf(db, f.buildingId) : null, u = staffUsers().find((x) => x.id === n.inchargeUserId), s = scmStores().find((x) => x.id === n.storeId);
    const wards = db.wards.filter((w) => w.nursingStationId === n.id && w.active).sort((a, c) => (a.sortOrder - c.sortOrder) || a.name.localeCompare(c.name));
    return Object.assign({}, n, { floorName: f ? f.name : null, buildingName: b ? b.name : null, inchargeName: u ? u.displayName : null, storeName: s ? s.name : null,
      userCount: (db.nsUsers[n.id] || []).length, bedCount: wards.reduce((k, w) => k + wardBeds(db, w.id, true).filter((x) => x.status !== 'INACTIVE').length, 0),
      wardNames: wards.length ? wards.map((w) => w.name).join(', ') : null });
  }
  function bedTypeDto(db, t, tariffId) {
    const bdb = billing() || {};
    const svcs = bdb.services || [];
    const tf = tariffId ? (bdb.tariffs || []).find((x) => x.id === tariffId) : null;
    const tItem = (sid) => (tf ? (bdb.items || []).find((i) => i.tariffId === tf.id && i.serviceId === sid) : null);
    return Object.assign({}, t, { wardClassName: lookupName('WARD_CLASS', t.wardClassCode), bedCount: db.beds.filter((x) => x.bedTypeId === t.id && x.status !== 'INACTIVE').length,
      charges: db.charges.filter((c) => c.bedTypeId === t.id).sort((a, b) => a.sortOrder - b.sortOrder).map((c) => {
        const s = svcs.find((x) => x.id === c.serviceId) || {};
        const rate = (s.rates || []).find((r) => r.wardClassCode === t.wardClassCode);
        const hosp = rate && rate.price != null ? rate.price : (s.price || 0);
        const it = tItem(c.serviceId), tr = it && it.rates ? it.rates[t.wardClassCode] : null;
        const price = tr != null ? tr : it ? it.price : Math.round(hosp * (100 - ((tf && tf.defaultDiscountPercent) || 0))) / 100;
        const priceFrom = tr != null ? 'TARIFF_CLASS' : it ? 'TARIFF' : rate && rate.price != null ? 'HOSPITAL_CLASS' : 'HOSPITAL';
        return Object.assign({}, c, { serviceCode: s.code, serviceName: s.name, serviceActive: s.active !== false, price, priceFrom });
      }) });
  }
  const checkFloor = (db, id, field) => { const f = id && floorOf(db, Number(id)); if (id && (!f || !f.active || !(bldOf(db, f.buildingId) || {}).active)) err(400, 'Choose the floor from the list', field); };

  offline.handlers.push(async ({ method, parts, q, body, who }) => {
    if (parts[1] !== 'ipd') return offline.PASS;
    if (!store.get('hmis.mock.opd', null)) await offline.route('GET', '/api/departments').catch(() => null);
    if (!store.get('hmis.mock.staff', null)) await offline.route('GET', '/api/roles').catch(() => null);
    if (!store.get('hmis.mock.scm', null)) await offline.route('GET', '/api/scm/stores').catch(() => null);
    const db = await load();
    body = body || {};
    const p2 = parts[2], p3 = parts[3];
    const id = q.get('id') ? Number(q.get('id')) : null;
    const all = q.get('all') === '1';
    const done = (r) => { save(db); return r; };
    const audit = (entity, key, action, before, after) => offline.audit(entity, key, action, before, after, who);

    if (p2 === 'summary' && method === 'GET') {
      const wards = db.wards.filter((w) => w.active);
      const beds = wards.flatMap((w) => wardBeds(db, w.id, true));
      const live = beds.filter((x) => x.status !== 'INACTIVE');
      return { wards: wards.length, rooms: db.rooms.filter((r) => r.active && !r.isOpenBay && wards.some((w) => w.id === r.wardId)).length, beds: live.length,
        censusBeds: live.filter((x) => (typeOf(db, x.bedTypeId) || {}).countsInCensus).length, criticalBeds: live.filter((x) => (typeOf(db, x.bedTypeId) || {}).isCritical).length,
        maintenance: beds.filter((x) => x.status === 'MAINTENANCE').length, blocked: beds.filter((x) => x.status === 'BLOCKED').length, inactive: beds.filter((x) => x.status === 'INACTIVE').length };
    }

    /* ---------- buildings and floors */
    if (p2 === 'buildings') {
      if (method === 'GET') return db.buildings.filter((b) => all || b.active).sort((a, b) => (a.sortOrder - b.sortOrder) || a.name.localeCompare(b.name))
        .map((b) => Object.assign({}, b, { floors: db.floors.filter((f) => f.buildingId === b.id && (all || f.active)).sort((x, y) => x.levelNo - y.levelNo).map((f) => floorDto(db, f)) }));
      const name = clean(body.name, 80); if (!name) err(400, 'Enter the building name', 'name');
      if (db.buildings.some((b) => b.name.toLowerCase() === name.toLowerCase() && b.id !== id)) err(400, `There is already a building called '${name}'`, 'name');
      const v = { name, sortOrder: body.sortOrder ?? 100, active: body.active !== false };
      let b;
      if (method === 'POST') {
        b = Object.assign({ id: next(db, 'bld') }, v); b.code = 'BLD' + pad(b.id, 2); db.buildings.push(b);
        db.floors.push({ id: next(db, 'floor'), buildingId: b.id, levelNo: 0, name: 'Ground floor', active: true });
        audit('Building', b.code, 'C', null, v);
      } else {
        b = db.buildings.find((x) => x.id === id); if (!b) err(404, 'Building not found');
        if (!v.active && b.active && db.floors.some((f) => f.buildingId === id && f.active)) err(409, 'This building still has active floors. Mark them inactive first.');
        const before = Object.assign({}, b); Object.assign(b, v); audit('Building', b.code, 'U', before, v);
      }
      save(db);
      return Object.assign({}, b, { floors: db.floors.filter((f) => f.buildingId === b.id).sort((x, y) => x.levelNo - y.levelNo).map((f) => floorDto(db, f)) });
    }
    if (p2 === 'floors') {
      const e = {};
      const bid = Number(body.buildingId) || null, level = body.levelNo === '' || body.levelNo == null ? null : Number(body.levelNo);
      if (!bid) e.buildingId = ['Choose the building'];
      if (level == null || !Number.isInteger(level) || level < -3 || level > 150) e.levelNo = ['Choose the floor: basement 3 to floor 150'];
      if (Object.keys(e).length) bad(e);
      const b = bldOf(db, bid); if (!b || !b.active) err(400, 'Choose the building from the list', 'buildingId');
      if (db.floors.some((f) => f.buildingId === bid && f.levelNo === level && f.id !== id)) err(400, `This building already has the ${floorName(level).toLowerCase()}`, 'levelNo');
      const v = { buildingId: bid, levelNo: level, name: clean(body.name, 60) || floorName(level), active: body.active !== false };
      let f;
      if (method === 'POST') { f = Object.assign({ id: next(db, 'floor') }, v); db.floors.push(f); audit('Floor', String(f.id), 'C', null, v); }
      else {
        f = floorOf(db, id); if (!f) err(404, 'Floor not found');
        if (f.buildingId !== bid && db.wards.some((w) => w.floorId === id)) err(409, 'This floor has wards, so it stays in its building.');
        if (!v.active && f.active && db.wards.some((w) => w.floorId === id && w.active)) err(409, 'This floor still has active wards. Mark them inactive first.');
        const before = Object.assign({}, f); Object.assign(f, v); audit('Floor', String(f.id), 'U', before, v);
      }
      return done(floorDto(db, f));
    }

    /* ---------- nursing stations */
    if (p2 === 'user-stations') {
      const userId = Number(q.get('userId'));
      const user = staffUsers().find((u) => u.id === userId); if (!user) err(404, 'User not found');
      db.allStations = db.allStations || {};
      const view = () => ({ allStations: !!db.allStations[userId],
        stations: db.ns.filter((n) => n.active || (db.nsUsers[n.id] || []).includes(userId)).sort((a, b) => a.name.localeCompare(b.name))
          .map((n) => ({ id: n.id, code: n.code, name: n.name, wardNames: nsDto(db, n).wardNames, active: n.active, assigned: (db.nsUsers[n.id] || []).includes(userId), isIncharge: n.inchargeUserId === userId })) });
      if (method === 'GET') return view();
      const ids = Array.from(new Set((body.nursingStationIds || []).map(Number)));
      if (ids.some((i) => !db.ns.some((n) => n.id === i))) err(400, 'One of the nursing stations is not in the list any more', 'nursingStationIds');
      const inchargeOf = db.ns.filter((n) => n.inchargeUserId === userId && !ids.includes(n.id)).map((n) => n.name);
      if (inchargeOf.length) err(400, `This user is the in-charge of ${inchargeOf.join(', ')}: keep it ticked, or choose another in-charge there first`, 'nursingStationIds');
      const before = { stations: db.ns.filter((n) => (db.nsUsers[n.id] || []).includes(userId)).map((n) => n.id), allStations: !!db.allStations[userId] };
      db.ns.forEach((n) => {
        const l = (db.nsUsers[n.id] || []).filter((u) => u !== userId);
        if (ids.includes(n.id)) l.push(userId);
        db.nsUsers[n.id] = l;
      });
      db.allStations[userId] = !!body.allStations;
      audit('UserNursingStations', user.username, 'U', before, { stations: ids, allStations: !!body.allStations });
      return done(view());
    }
    if (p2 === 'users' && method === 'GET') return staffUsers().filter((u) => u.active !== false).map((u) => ({ id: u.id, name: u.displayName, sub: u.username })).sort((a, b) => a.name.localeCompare(b.name));
    if (p2 === 'stores' && method === 'GET') return scmStores().filter((s) => s.active).map((s) => ({ id: s.id, name: s.name, sub: s.code }));
    if (p2 === 'nursing-stations' && p3 === 'users') {
      const n = db.ns.find((x) => x.id === id); if (!n) err(404, 'Nursing station not found');
      const view = () => staffUsers().map((u) => ({ userId: u.id, username: u.username, displayName: u.displayName, active: u.active !== false, assigned: (db.nsUsers[n.id] || []).includes(u.id),
        allStations: !!(db.allStations || {})[u.id] }))
        .sort((a, b) => (b.assigned - a.assigned) || a.displayName.localeCompare(b.displayName));
      if (method === 'GET') return view();
      const ids = Array.from(new Set((body.userIds || []).map(Number)));
      if (n.inchargeUserId && !ids.includes(n.inchargeUserId)) err(400, 'The in-charge works here: keep them ticked, or choose another in-charge first', 'userIds');
      const before = db.nsUsers[n.id] || []; db.nsUsers[n.id] = ids; audit('NursingStationUsers', n.code, 'U', { users: before }, { users: ids });
      return done(view());
    }
    if (p2 === 'nursing-stations') {
      if (method === 'GET') return db.ns.filter((n) => all || n.active).sort((a, b) => a.name.localeCompare(b.name)).map((n) => nsDto(db, n));
      const name = clean(body.name, 80); if (!name) err(400, 'Enter the nursing station name', 'name');
      const v = { name, floorId: Number(body.floorId) || null, phone: clean(body.phone, 20), inchargeUserId: Number(body.inchargeUserId) || null, storeId: Number(body.storeId) || null, active: body.active !== false };
      checkFloor(db, v.floorId, 'floorId');
      if (v.inchargeUserId && !staffUsers().some((u) => u.id === v.inchargeUserId && u.active !== false)) err(400, 'Choose the in-charge from the list of users of this unit', 'inchargeUserId');
      if (v.storeId && !scmStores().some((s) => s.id === v.storeId && s.active)) err(400, 'Choose the ward store from the list', 'storeId');
      if (db.ns.some((n) => n.name.toLowerCase() === name.toLowerCase() && n.id !== id)) err(400, `There is already a nursing station called '${name}'`, 'name');
      let n;
      if (method === 'POST') { n = Object.assign({ id: next(db, 'ns') }, v); n.code = 'NS' + pad(n.id, 3); db.ns.push(n); audit('NursingStation', n.code, 'C', null, v); }
      else {
        n = db.ns.find((x) => x.id === id); if (!n) err(404, 'Nursing station not found');
        const dto = nsDto(db, n);
        if (!v.active && n.active && db.wards.some((w) => w.nursingStationId === id && w.active)) err(409, `Active wards are looked after by this nursing station (${dto.wardNames}). Move them to another one first.`);
        const before = Object.assign({}, n); Object.assign(n, v); audit('NursingStation', n.code, 'U', before, v);
      }
      if (v.inchargeUserId) { const l = db.nsUsers[n.id] || (db.nsUsers[n.id] = []); if (!l.includes(v.inchargeUserId)) l.push(v.inchargeUserId); }
      return done(nsDto(db, n));
    }

    if (p2 === 'tariffs' && method === 'GET') {
      const bdb = billing() || {};
      return (bdb.tariffs || []).filter((t) => t.active).sort((a, b) => a.name.localeCompare(b.name))
        .map((t) => ({ id: t.id, name: t.name, sub: ((bdb.payers || []).find((p) => p.id === t.payerId) || {}).name || t.schemeCode || null }));
    }
    if (p2 === 'charge-services' && method === 'GET') {
      const t = (q.get('q') || '').trim().toLowerCase();
      return ((billing() || {}).services || []).filter((s) => s.active !== false && (t ? (s.name.toLowerCase().includes(t) || s.code.toLowerCase().startsWith(t)) : s.groupCode === 'BED'))
        .sort((a, b) => ((a.groupCode === 'BED' ? 0 : 1) - (b.groupCode === 'BED' ? 0 : 1)) || a.name.localeCompare(b.name)).slice(0, 60)
        .map((s) => ({ id: s.id, code: s.code, name: s.name, groupCode: s.groupCode, chargeUnit: s.chargeUnit || 'EACH', price: s.price || 0,
          rates: Object.fromEntries((s.rates || []).filter((r) => r.price != null).map((r) => [r.wardClassCode, r.price])) }));
    }

    /* ---------- bed types */
    if (p2 === 'bed-types') {
      if (method === 'GET') {
        const tid = Number(q.get('tariffId')) || null;
        if (tid && !((billing() || {}).tariffs || []).some((x) => x.id === tid)) err(400, 'Choose the tariff from the list', 'tariffId');
        return db.bedTypes.filter((t) => all || t.active).sort((a, b) => (a.sortOrder - b.sortOrder) || a.name.localeCompare(b.name)).map((t) => bedTypeDto(db, t, tid));
      }
      const e = {};
      const name = clean(body.name, 80), wc = upper(body.wardClassCode, 20);
      if (!name) e.name = ['Enter the bed type name'];
      if (!wc) e.wardClassCode = ['Choose the ward class (it decides the rates)'];
      const adv = body.minimumAdvance === '' || body.minimumAdvance == null ? null : Number(body.minimumAdvance);
      if (adv != null && !(adv >= 0 && adv <= 10000000)) e.minimumAdvance = ['Check the minimum advance'];
      const charges = (body.charges || []).map((c, i) => ({ serviceId: Number(c.serviceId) || 0, chargeWhen: String(c.chargeWhen || 'DAILY').toUpperCase(), sortOrder: (i + 1) * 10 }));
      if (charges.some((c) => !c.serviceId)) e.charges = ['Choose a service for every charge row'];
      else if (charges.some((c) => !['DAILY', 'ONCE'].includes(c.chargeWhen))) e.charges = ['Each charge is daily or once at admission'];
      else if (new Set(charges.map((c) => c.serviceId)).size !== charges.length) e.charges = ['A service is listed twice'];
      if (Object.keys(e).length) bad(e);
      if (!lookupOk('WARD_CLASS', wc)) err(400, 'Choose the ward class from the list', 'wardClassCode');
      const svcs = (billing() || {}).services || [];
      if (charges.some((c) => !svcs.some((s) => s.id === c.serviceId && s.active))) err(400, 'One of the charge services is not in the service list (or is inactive)', 'charges');
      if (db.bedTypes.some((t) => t.name.toLowerCase() === name.toLowerCase() && t.id !== id)) err(400, `There is already a bed type called '${name}'`, 'name');
      const v = { name, wardClassCode: wc, countsInCensus: body.countsInCensus !== false, isCritical: !!body.isCritical, isTransit: !!body.isTransit, minimumAdvance: adv,
        description: clean(body.description, 300), sortOrder: body.sortOrder ?? 100, active: body.active !== false };
      let t;
      if (method === 'POST') { t = Object.assign({ id: next(db, 'bt') }, v); t.code = 'BT' + pad(t.id, 2); db.bedTypes.push(t); audit('BedType', t.code, 'C', null, v); }
      else {
        t = typeOf(db, id); if (!t) err(404, 'Bed type not found');
        const n = db.beds.filter((x) => x.bedTypeId === id && x.status !== 'INACTIVE').length;
        if (!v.active && t.active && n) err(409, `${n} bed(s) are of this type. Give them another bed type before marking it inactive.`);
        const before = Object.assign({}, t); Object.assign(t, v);
        if (!v.active) db.wards.forEach((w) => { if (w.defaultBedTypeId === id) w.defaultBedTypeId = null; });
        audit('BedType', t.code, 'U', before, v);
      }
      db.charges = db.charges.filter((c) => c.bedTypeId !== t.id).concat(charges.map((c) => Object.assign({ bedTypeId: t.id }, c)));
      return done(bedTypeDto(db, t));
    }

    /* ---------- wards */
    if (p2 === 'wards') {
      if (method === 'GET' && p3 === 'one') { const w = wardOf(db, id); if (!w) err(404, 'Ward not found'); return wardDto(db, w, true); }
      if (method === 'GET') {
        return db.wards.filter((w) => all || w.active).map((w) => wardDto(db, w, false)).sort((a, b) => {
          const ba = bldOf(db, a.buildingId) || {}, bb = bldOf(db, b.buildingId) || {};
          return (ba.sortOrder - bb.sortOrder) || String(ba.name).localeCompare(bb.name) || (a.levelNo - b.levelNo) || (a.sortOrder - b.sortOrder) || a.name.localeCompare(b.name);
        });
      }
      const e = {};
      const code = upper(body.code, 6), name = clean(body.name, 80), cat = upper(body.categoryCode, 20);
      const gender = upper(body.genderPolicy, 10) || 'ANY', age = upper(body.ageGroup, 10) || 'ALL';
      if (!code) e.code = ['Enter a short ward code, e.g. MW1 (it starts every bed code)']; else if (!RX.ward.test(code)) e.code = ['1 to 6 letters or digits, e.g. MW1, ICU2'];
      if (!name) e.name = ['Enter the ward name'];
      if (!body.floorId) e.floorId = ['Choose the floor'];
      if (!cat) e.categoryCode = ['Choose the kind of ward'];
      if (!GENDERS.includes(gender)) e.genderPolicy = ['Choose who the ward is for'];
      if (!AGES.includes(age)) e.ageGroup = ['Choose the age group'];
      const layoutIn = upper(body.bedLayout, 10);
      if (layoutIn && !['OPEN', 'ROOMS'].includes(layoutIn)) e.bedLayout = ['Choose where the beds are: in the ward, or in rooms'];
      const deps = Array.from(new Set((body.departmentIds || []).map(Number)));
      const primaryIn = Number(body.primaryDepartmentId) || null;
      if (primaryIn && !deps.includes(primaryIn)) e.departmentIds = ['The main department must be one of the ticked departments'];
      if (Object.keys(e).length) bad(e);
      checkFloor(db, body.floorId, 'floorId');
      if (!lookupOk('WARD_CATEGORY', cat)) err(400, 'Choose the kind of ward from the list', 'categoryCode');
      const ns = Number(body.nursingStationId) || null, bt = Number(body.defaultBedTypeId) || null;
      if (ns && !db.ns.some((n) => n.id === ns && n.active)) err(400, 'Choose the nursing station from the list', 'nursingStationId');
      if (bt && !db.bedTypes.some((t) => t.id === bt && t.active)) err(400, 'Choose the bed type from the list', 'defaultBedTypeId');
      if (deps.some((d) => !departments().some((x) => x.id === d && x.active !== false))) err(400, 'One of the departments is not in the list any more', 'departmentIds');
      if (db.wards.some((w) => w.code === code && w.id !== id)) err(400, `Another ward already uses the code ${code}`, 'code');
      if (db.wards.some((w) => w.name.toLowerCase() === name.toLowerCase() && w.id !== id)) err(400, `There is already a ward called '${name}'`, 'name');
      const v = { code, name, floorId: Number(body.floorId), categoryCode: cat, genderPolicy: gender, ageGroup: age, nursingStationId: ns, defaultBedTypeId: bt,
        phone: clean(body.phone, 20), remarks: clean(body.remarks, 300), sortOrder: body.sortOrder ?? 100, active: body.active !== false };
      if (layoutIn) v.bedLayout = layoutIn; else if (method === 'POST') v.bedLayout = ['PRIVATE', 'SEMI_PVT'].includes(cat) ? 'ROOMS' : 'OPEN';
      let w;
      if (method === 'POST') { w = Object.assign({ id: next(db, 'ward') }, v); db.wards.push(w); audit('Ward', code, 'C', null, v); }
      else {
        w = wardOf(db, id); if (!w) err(404, 'Ward not found');
        const dto = wardDto(db, w, false);
        if (!v.active && w.active && dto.bedCount) err(409, `This ward still has ${dto.bedCount} bed(s) in use. Mark its beds inactive first.`);
        const before = Object.assign({}, w), oldCode = w.code; Object.assign(w, v);
        if (oldCode !== code) db.rooms.filter((r) => r.wardId === w.id).forEach((r) => db.beds.filter((x) => x.roomId === r.id).forEach((x) => { x.code = bedCode(w, r, x.label); }));
        audit('Ward', code, 'U', before, v);
      }
      const primary = primaryIn || deps[0] || null;
      db.wardDeps = db.wardDeps.filter((d) => d.wardId !== w.id).concat(deps.map((d) => ({ wardId: w.id, departmentId: d, isPrimary: d === primary })));
      return done(wardDto(db, w, true));
    }

    /* ---------- rooms */
    if (p2 === 'rooms' && p3 === 'bulk' && method === 'POST') {
      const e = {};
      const prefix = upper(body.prefix, 4) || '', style = body.occupancy ? 'LETTER' : styleOf(body.labelStyle);
      const from = body.from === '' || body.from == null ? null : Number(body.from), to = body.to === '' || body.to == null ? null : Number(body.to);
      const occ = body.occupancy == null || body.occupancy === '' ? null : Number(body.occupancy);
      const bpr = occ != null ? occ : body.bedsPerRoom === '' || body.bedsPerRoom == null ? null : Number(body.bedsPerRoom);
      if (occ != null && !(occ >= 1 && occ <= 6)) e.occupancy = ['Choose single, twin, triple … sharing'];
      if (!body.wardId) e.wardId = ['Choose the ward'];
      if (from == null || !Number.isInteger(from) || from < 0 || from > 99999) e.from = ['Enter the first room number'];
      if (to == null || !Number.isInteger(to) || to < 0 || to > 99999) e.to = ['Enter the last room number'];
      else if (from != null && (to < from || to - from + 1 > 200)) e.to = ['The last number must be after the first, and at most 200 rooms at a time'];
      if (!RX.prefix.test(prefix)) e.prefix = ['Up to 4 letters or digits'];
      if (bpr == null || !Number.isInteger(bpr) || bpr < 0 || bpr > 60) e.bedsPerRoom = ['0 to 60 beds in each room'];
      if (Object.keys(e).length) bad(e);
      const numbers = []; for (let n = from; n <= to; n++) numbers.push(prefix + n);
      if (numbers.some((n) => n.length > 8)) err(400, 'Room numbers can be at most 8 characters with the prefix', 'to');
      const facilities = codeList(body.facilities, 'ROOM_FACILITY', 'facilities', 'Facility');
      const w = wardOf(db, Number(body.wardId)); if (!w) err(400, 'Choose the ward from the list', 'wardId');
      if (!w.active) err(409, 'This ward is inactive. Make it active before adding rooms.');
      if (w.bedLayout !== 'ROOMS') err(409, 'This is an open ward: its beds stand in the ward itself, without rooms. Add beds with + Beds, or choose \'In rooms\' under Beds in Edit ward to give it rooms.');
      const bedType = Number(body.bedTypeId) || w.defaultBedTypeId;
      if (bpr > 0) { if (!bedType) err(400, 'Choose the bed type of the new beds', 'bedTypeId'); if (!db.bedTypes.some((t) => t.id === bedType && t.active)) err(400, 'Choose the bed type from the list', 'bedTypeId'); }
      const existing = numbers.filter((n) => db.rooms.some((r) => r.wardId === w.id && r.roomNo === n));
      if (existing.length) err(400, `Already in this ward: room ${existing.slice(0, 10).join(', ')}${existing.length > 10 ? ' …' : ''}`, 'from');
      if (occ != null) roomNoFree(db, numbers, null);
      const labels = nextLabels([], bpr, style);
      let sort = Math.max(0, ...db.rooms.filter((r) => r.wardId === w.id).map((r) => r.sortOrder));
      numbers.forEach((no) => {
        sort += 10;
        const r = { id: next(db, 'room'), wardId: w.id, roomNo: no, occupancy: occ, isIsolation: !!body.isIsolation, facilities, remarks: null, sortOrder: sort, active: true };
        db.rooms.push(r);
        labels.forEach((l, i) => db.beds.push({ id: next(db, 'bed'), roomId: r.id, label: l, code: bedCode(w, r, l), bedTypeId: bedType, status: 'ACTIVE', statusReason: null, statusTill: null,
          parentBedId: null, equipment: null, deviceNo: null, sortOrder: (i + 1) * 10 }));
      });
      audit('Rooms', w.code, 'C', null, { rooms: numbers, bedsEach: bpr, bedType, labels: style, facilities });
      return done(wardDto(db, w, true));
    }
    if (p2 === 'rooms' && p3 === 'to-open' && method === 'POST') {
      const r = roomOf(db, id); if (!r) err(404, 'Room not found');
      if (r.isOpenBay) err(409, 'These beds already stand in the open ward.');
      const w = wardOf(db, r.wardId), bay = openBay(db, w);
      if (w.bedLayout === 'ROOMS') err(409, 'This ward keeps its beds in rooms. To make it an open ward, choose \'In the ward itself\' under Beds in Edit ward first.');
      const used = db.beds.filter((x) => x.roomId === bay.id), beds = db.beds.filter((x) => x.roomId === r.id).sort((a, b) => a.sortOrder - b.sortOrder);
      if (used.length + beds.length > 100) err(409, `An open ward holds up to 100 beds; it has ${used.length} and this room ${beds.length}.`);
      const labels = nextLabels(used.map((x) => x.label), beds.length, styleOf(q.get('labelStyle') || 'NUMBER2'));
      let sort = Math.max(0, ...used.map((x) => x.sortOrder));
      const moved = beds.map((x, i) => { sort += 10; const from = x.label; Object.assign(x, { roomId: bay.id, label: labels[i], sortOrder: sort }); x.code = bedCode(w, bay, x.label); return { from, to: x.code }; });
      r.active = false;
      audit('Room', `${w.code}-${r.roomNo}`, 'U', { roomNo: r.roomNo, beds: beds.length }, { toOpenWard: true, moved });
      return done(roomDto(db, bay));
    }
    if (p2 === 'rooms') {
      const e = {};
      const no = upper(body.roomNo, 8);
      if (!body.wardId) e.wardId = ['Choose the ward'];
      if (!no) e.roomNo = ['Enter the room number as on the door']; else if (!RX.room.test(no)) e.roomNo = ['Up to 8 letters or digits (/ and - allowed), e.g. 101, B12'];
      if (Object.keys(e).length) bad(e);
      const facilities = codeList(body.facilities, 'ROOM_FACILITY', 'facilities', 'Facility');
      const w = wardOf(db, Number(body.wardId)); if (!w) err(400, 'Choose the ward from the list', 'wardId');
      if (db.rooms.some((r) => r.wardId === w.id && r.roomNo === no && r.id !== id)) err(400, `Room ${no} is already in this ward`, 'roomNo');
      const occ = body.occupancy == null || body.occupancy === '' ? null : Number(body.occupancy);
      if (occ != null && !(occ >= 1 && occ <= 6)) err(400, 'Choose single, twin, triple … sharing', 'occupancy');
      if (method === 'POST' && occ == null) err(400, 'Choose single, twin, triple … sharing', 'occupancy');
      if (occ != null) roomNoFree(db, [no], id);
      const v = { wardId: w.id, roomNo: no, isIsolation: !!body.isIsolation, facilities, remarks: clean(body.remarks, 200), sortOrder: body.sortOrder ?? 100, active: body.active !== false };
      let r;
      if (method === 'POST') {
        if (!w.active) err(409, 'This ward is inactive. Make it active before adding rooms.');
        if (w.bedLayout !== 'ROOMS') err(409, 'This is an open ward: its beds stand in the ward itself, without rooms. Add beds with + Beds, or choose \'In rooms\' under Beds in Edit ward to give it rooms.');
        const bt = Number(body.bedTypeId) || w.defaultBedTypeId; if (!bt) err(400, 'Choose the bed type of the room\'s beds', 'bedTypeId');
        r = Object.assign({ id: next(db, 'room'), occupancy: occ }, v); db.rooms.push(r);
        nextLabels([], occ, 'LETTER').forEach((l, i) => db.beds.push({ id: next(db, 'bed'), roomId: r.id, label: l, code: bedCode(w, r, l), bedTypeId: bt, status: 'ACTIVE', statusReason: null,
          statusTill: null, parentBedId: null, equipment: null, deviceNo: null, sortOrder: (i + 1) * 10 }));
        recodeRoom(db, w, r); audit('Room', no, 'C', null, Object.assign({ occupancy: occ }, v));
      } else {
        r = roomOf(db, id); if (!r) err(404, 'Room not found');
        if (r.isOpenBay) err(409, 'The open ward is not a room: change its beds instead.');
        const inUse = db.beds.filter((x) => x.roomId === id && x.status !== 'INACTIVE').length;
        if (!v.active && r.active && inUse) err(409, `This room still has ${inUse} bed(s) in use. Mark them inactive first.`);
        if (r.wardId !== w.id && inUse) err(409, 'A room with beds in use stays in its ward.');
        const before = Object.assign({}, r);
        if (occ != null && occ !== r.occupancy) {
          const beds = db.beds.filter((x) => x.roomId === r.id), active = beds.filter((x) => x.status !== 'INACTIVE').length;
          if (active > occ) err(409, `Room ${r.roomNo} has ${active} beds in use. Mark ${active - occ} of them inactive first, then change the sharing.`);
          const bt = beds.length ? beds[beds.length - 1].bedTypeId : w.defaultBedTypeId;
          let sort = beds.length * 10;
          nextLabels(beds.map((x) => x.label), occ - active, 'LETTER').forEach((l) => { sort += 10; db.beds.push({ id: next(db, 'bed'), roomId: r.id, label: l, code: `${w.code}-${no}-${l}`, bedTypeId: bt,
            status: 'ACTIVE', statusReason: null, statusTill: null, parentBedId: null, equipment: null, deviceNo: null, sortOrder: sort }); });
          r.occupancy = occ;
        }
        Object.assign(r, v);
        recodeRoom(db, w, r);
        audit('Room', `${w.code}-${no}`, 'U', before, v);
      }
      return done(roomDto(db, r));
    }

    /* ---------- beds */
    if (p2 === 'beds' && p3 === 'bulk' && method === 'POST') {
      const n = Number(body.count), open = !body.roomId, max = open ? 100 : 60;
      if (!body.roomId && !body.wardId) err(400, 'Choose the room, or the ward for beds without a room', 'roomId');
      if (!(Number.isInteger(n) && n >= 1 && n <= max)) err(400, `1 to ${max} beds at a time`, 'count');
      let r, w;
      if (open) { w = wardOf(db, Number(body.wardId)); if (!w) err(400, 'Choose the ward from the list', 'wardId'); if (w.bedLayout === 'ROOMS') err(409, 'This ward keeps its beds in rooms: add the bed to a room. For beds standing in the ward itself, choose \'In the ward itself\' under Beds in Edit ward.'); if (!w.active) err(409, 'This room or its ward is inactive. Make it active before adding beds.'); }
      else { r = roomOf(db, Number(body.roomId)); if (!r) err(400, 'Choose the room from the list', 'roomId'); w = wardOf(db, r.wardId); if (!r.active || !w.active) err(409, 'This room or its ward is inactive. Make it active before adding beds.'); }
      const bedType = Number(body.bedTypeId) || w.defaultBedTypeId; if (!bedType) err(400, 'Choose the bed type of the new beds', 'bedTypeId');
      if (!db.bedTypes.some((t) => t.id === bedType && t.active)) err(400, 'Choose the bed type from the list', 'bedTypeId');
      if (open) r = openBay(db, w);
      const used = db.beds.filter((x) => x.roomId === r.id);
      const labels = nextLabels(used.map((x) => x.label), n, styleOf(body.labelStyle));
      let sort = Math.max(0, ...used.map((x) => x.sortOrder));
      labels.forEach((l) => { sort += 10; db.beds.push({ id: next(db, 'bed'), roomId: r.id, label: l, code: bedCode(w, r, l), bedTypeId: bedType, status: 'ACTIVE', statusReason: null,
        statusTill: null, parentBedId: null, equipment: null, deviceNo: null, sortOrder: sort }); });
      audit('Beds', r.isOpenBay ? w.code : `${w.code}-${r.roomNo}`, 'C', null, { labels, bedType, openWard: !!r.isOpenBay });
      return done(roomDto(db, r));
    }
    if (p2 === 'beds') {
      const e = {};
      const label = upper(body.label, 4), status = upper(body.status, 12) || 'ACTIVE', reason = clean(body.statusReason, 200);
      if (!body.roomId && !body.wardId) e.roomId = ['Choose the room, or the ward for a bed without a room'];
      if (!label) e.label = ['Enter the bed letter or number, e.g. A or 1']; else if (!RX.label.test(label)) e.label = ['1 to 4 letters or digits'];
      if (!body.bedTypeId) e.bedTypeId = ['Choose the bed type'];
      if (!STATUSES.includes(status)) e.status = ['Choose the bed status'];
      else if (['MAINTENANCE', 'BLOCKED'].includes(status) && !reason) e.statusReason = ['Say why the bed is out of use'];
      if (['MAINTENANCE', 'BLOCKED'].includes(status) && body.statusTill && body.statusTill < H.today()) e.statusTill = ['The date cannot be in the past'];
      const parent = Number(body.parentBedId) || null;
      if (id && parent === id) e.parentBedId = ["A bed cannot be its own mother's bed"];
      if (Object.keys(e).length) bad(e);
      const equipment = codeList(body.equipment, 'BED_EQUIPMENT', 'equipment', 'Equipment');
      let r = body.roomId ? roomOf(db, Number(body.roomId)) : null, w;
      if (body.roomId) { if (!r) err(400, 'Choose the room from the list', 'roomId'); w = wardOf(db, r.wardId); }
      else { w = wardOf(db, Number(body.wardId)); if (!w) err(400, 'Choose the ward from the list', 'wardId'); if (method === 'POST' && w.bedLayout === 'ROOMS') err(409, 'This ward keeps its beds in rooms: add the bed to a room. For beds standing in the ward itself, choose \'In the ward itself\' under Beds in Edit ward.'); r = db.rooms.find((x) => x.wardId === w.id && x.isOpenBay) || null; }
      if (!db.bedTypes.some((t) => t.id === Number(body.bedTypeId) && t.active)) err(400, 'Choose the bed type from the list', 'bedTypeId');
      if (parent) {
        const p = db.beds.find((x) => x.id === parent && x.status !== 'INACTIVE');
        if (!p || (roomOf(db, p.roomId) || {}).wardId !== w.id) err(400, "The mother's bed must be in the same ward", 'parentBedId');
        if (p.parentBedId) err(400, "Choose the mother's own bed, not another cradle", 'parentBedId');
        if (id && db.beds.some((x) => x.parentBedId === id)) err(400, 'Cradles sit next to this bed, so it cannot be a cradle itself', 'parentBedId');
      }
      if (r && db.beds.some((x) => x.roomId === r.id && x.label === label && x.id !== id)) err(400, r.isOpenBay ? `The ward already has bed ${label}` : `Room ${r.roomNo} already has bed ${label}`, 'label');
      if (method === 'POST' && ((r && !r.active) || !w.active)) err(409, 'This room or its ward is inactive. Make it active before adding beds.');
      if (!r) r = openBay(db, w);
      const v = { roomId: r.id, label, code: bedCode(w, r, label), bedTypeId: Number(body.bedTypeId), status,
        statusReason: ['MAINTENANCE', 'BLOCKED', 'INACTIVE'].includes(status) ? reason : null, statusTill: ['MAINTENANCE', 'BLOCKED'].includes(status) ? (body.statusTill || null) : null,
        parentBedId: parent, equipment, deviceNo: clean(body.deviceNo, 40) };
      let x;
      if (method === 'POST') {
        x = Object.assign({ id: next(db, 'bed'), sortOrder: body.sortOrder ?? Math.max(0, ...db.beds.filter((y) => y.roomId === r.id).map((y) => y.sortOrder)) + 10 }, v);
        db.beds.push(x); audit('Bed', v.code, 'C', null, v);
      } else {
        x = db.beds.find((y) => y.id === id); if (!x) err(404, 'Bed not found');
        if (status === 'INACTIVE' && x.status !== 'INACTIVE' && db.beds.some((y) => y.parentBedId === id && y.status !== 'INACTIVE')) err(409, 'A cradle is linked to this bed. Mark the cradle inactive first.');
        const before = Object.assign({}, x); Object.assign(x, v); if (body.sortOrder != null) x.sortOrder = body.sortOrder;
        audit('Bed', v.code, 'U', before, v);
      }
      return done(bedDto(db, x));
    }
    return offline.PASS;
  });
})();
