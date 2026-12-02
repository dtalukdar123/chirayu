/*
 * Offline test mode for the organisation, its logo and its units / locations. Same rules as Org/OrgService.cs.
 * Load after hmis.js. Does nothing when a server is configured.
 * Data: localStorage 'hmis.mock.org' = { org, units, userUnits: { username: { ids, def } }, seq }.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  if (!H || !H.config.offline) return;
  const { store, offline } = H;
  const KEY = 'hmis.mock.org';
  const ENTITY = ['TRUST', 'SOCIETY', 'COMPANY', 'LLP', 'PARTNERSHIP', 'PROPRIETOR', 'GOVERNMENT'];
  const RX = {
    gstin: /^[0-9]{2}[A-Z]{5}[0-9]{4}[A-Z][1-9A-Z]Z[0-9A-Z]$/, pan: /^[A-Z]{5}[0-9]{4}[A-Z]$/, tan: /^[A-Z]{4}[0-9]{5}[A-Z]$/,
    cin: /^[LU][0-9]{5}[A-Z]{2}[0-9]{4}[A-Z]{3}[0-9]{6}$/, pin: /^[1-9][0-9]{5}$/, email: /^[^@\s]+@[^@\s]+\.[^@\s]+$/, prefix: /^[A-Z0-9][A-Z0-9:/-]{1,9}$/,
    image: /^data:(image\/(?:png|jpeg|webp));base64,([A-Za-z0-9+/]+={0,2})$/
  };
  const clean = (v, max) => { const t = String(v ?? '').trim(); return t ? t.slice(0, max) : null; };
  const upper = (v, max) => { const t = clean(v, max); return t && t.toUpperCase(); };
  const lookupOk = (type, code) => ((window.HMIS_LOOKUPS.lookups[type] || []).some((x) => x.code === code && x.active !== false));
  const UNIT_TYPES = [['HOSPITAL', 'Hospital'], ['COLLEGE', 'Medical college'], ['CLINIC', 'Clinic / OPD centre'], ['DAYCARE', 'Day-care centre'],
    ['DIAGNOSTIC', 'Diagnostic centre'], ['COLLECTION', 'Sample collection centre'], ['PHARMACY', 'Pharmacy outlet'], ['WAREHOUSE', 'Central store / warehouse'], ['OFFICE', 'Office']];
  // The UNIT_TYPE list comes with database change 022; offline, add it to the lists if lookups.js does not have it.
  if (!window.HMIS_LOOKUPS.lookups.UNIT_TYPE) window.HMIS_LOOKUPS.lookups.UNIT_TYPE = UNIT_TYPES.map(([code, name]) => ({ code, name }));

  function load() {
    let db = store.get(KEY, null);
    if (!db) {
      const { org, units } = H.brand.offlineData();
      db = {
        org: Object.assign({ legalName: org.legalName || org.displayName, displayName: org.displayName, shortName: org.shortName, tagline: null, entityType: null,
          cin: null, pan: null, tan: null, gstin: null, addressLine: null, city: H.config.defaultCity || null, stateCode: H.config.defaultStateCode || null, pin: null,
          phone: null, email: null, website: null, printFooter: null, logo: null, mark: null, logoVersion: 0, updatedAt: null, updatedBy: null }),
        units: units.map((u) => Object.assign({ shortName: u.shortName || u.name, unitType: 'HOSPITAL', parentId: null, addressLine: null, city: H.config.defaultCity || null,
          stateCode: H.config.defaultStateCode || null, pin: null, phone: null, email: null, website: null, gstin: null, licenceNumber: null, nabhNo: null, nablNo: null,
          drugLicenceNo: null, rohiniId: null, bedCount: null, uhidPrefix: H.config.uhidPrefix || 'UHID:', printLine: null, sortOrder: 100, active: true, logo: null, logoVersion: 0 }, u)),
        userUnits: {}, seq: units.length
      };
      store.set(KEY, db);
    }
    return db;
  }
  const save = (db, fail) => { if (!store.set(KEY, db)) fail(507, 'This browser has no room left in offline test mode. Use a smaller picture.'); };
  const staffUsers = () => ((store.get('hmis.mock.staff', null) || {}).users || [{ id: 1, username: 'admin', displayName: 'Administrator', active: true }]);
  const patientsOf = (id) => (id === 1 ? offline.patients().length : 0);
  const orgDto = (o) => { const { logo, mark, ...rest } = o; return Object.assign(rest, { hasLogo: !!logo, hasMark: !!mark }); };
  function unitDto(db, u) {
    const { logo, ...rest } = u;
    const parent = u.parentId ? db.units.find((x) => x.id === u.parentId) : null;
    const users = staffUsers().filter((s) => { const m = db.userUnits[s.username]; return m ? m.ids.includes(u.id) : u.id === 1; }).length;
    return Object.assign(rest, { hasLogo: !!logo, parentName: parent ? parent.name : null, userCount: users, patientCount: patientsOf(u.id) });
  }
  function image(data, field, fail) {
    const m = RX.image.exec(String(data).trim());
    if (!m) fail(400, 'Choose a PNG, JPEG or WebP picture', field);
    if (m[2].length * 0.75 > 1024 * 1024) fail(400, 'The picture is larger than 1 MB', field);
    return m[0];
  }
  function contact(err, gstin, pin, email) {
    if (gstin && !RX.gstin.test(gstin)) err.gstin = 'Enter the 15-character GSTIN, e.g. 08ABCDE1234F1Z5';
    if (pin && !RX.pin.test(pin)) err.pin = 'Enter the 6-digit PIN code';
    if (email && !RX.email.test(email)) err.email = 'Check the e-mail address';
  }
  function invalid(err) {
    const keys = Object.keys(err);
    const e = new Error(keys.length === 1 ? err[keys[0]] : 'Some fields need attention');
    e.status = 400;
    e.errors = Object.fromEntries(keys.map((k) => [k, [err[k]]]));
    throw e;
  }

  offline.handlers.push(async ({ method, parts, q, body, fail: fail0, who, session }) => {
    if (parts[1] !== 'org') return offline.PASS;
    const fail = (status, msg, field) => { if (field) invalid({ [field]: msg }); fail0(status, msg); };
    const db = load();
    const p2 = parts[2] || '';

    if (p2 === 'branding') {
      const o = db.org;
      return { displayName: o.displayName, shortName: o.shortName, legalName: o.legalName, tagline: o.tagline, printFooter: o.printFooter, logoVersion: o.logoVersion, logo: o.logo, mark: o.mark };
    }
    if (p2 === 'my-units') {
      const mine = session && db.userUnits[session.user.username];
      const cur = (session && session.user.facilityId) || 1;
      return db.units.filter((u) => u.active && (!mine || mine.ids.includes(u.id))).map((u) => Object.assign({}, u, { current: u.id === cur }));
    }
    if (!p2) {
      if (method === 'GET') return orgDto(db.org);
      if (method === 'PUT') {
        const v = {
          legalName: clean(body.legalName, 200), displayName: clean(body.displayName, 150), shortName: clean(body.shortName, 20), tagline: clean(body.tagline, 120),
          entityType: upper(body.entityType, 20), cin: upper(body.cin, 21), pan: upper(body.pan, 10), tan: upper(body.tan, 10), gstin: upper(body.gstin, 15),
          addressLine: clean(body.addressLine, 250), city: clean(body.city, 80), stateCode: upper(body.stateCode, 20), pin: clean(body.pin, 10),
          phone: clean(body.phone, 20), email: clean(body.email, 120), website: clean(body.website, 150), printFooter: clean(body.printFooter, 300)
        };
        const err = {};
        if (!v.legalName) err.legalName = 'Enter the registered name';
        if (!v.displayName) err.displayName = 'Enter the name to show in the application';
        if (!v.shortName) err.shortName = 'Enter a short name';
        if (v.entityType && !ENTITY.includes(v.entityType)) err.entityType = 'Choose the kind of organisation';
        if (v.cin && !RX.cin.test(v.cin)) err.cin = 'Enter the 21-character CIN';
        if (v.pan && !RX.pan.test(v.pan)) err.pan = 'Enter the 10-character PAN, e.g. ABCDE1234F';
        if (v.tan && !RX.tan.test(v.tan)) err.tan = 'Enter the 10-character TAN, e.g. JPRA12345B';
        if (v.stateCode && !lookupOk('STATE', v.stateCode)) err.stateCode = 'Choose the state from the list';
        contact(err, v.gstin, v.pin, v.email);
        if (Object.keys(err).length) invalid(err);
        const old = orgDto(db.org);
        Object.assign(db.org, v, { updatedAt: new Date().toISOString(), updatedBy: who });
        save(db, fail);
        offline.audit('Organisation', '1', 'U', old, v, who);
        return orgDto(db.org);
      }
    }
    if (p2 === 'logo' && method === 'PUT') {
      const kind = String(body.kind || '').toUpperCase();
      if (kind !== 'LOGO' && kind !== 'MARK') fail(400, 'Say which picture: LOGO or MARK');
      const field = kind === 'LOGO' ? 'logo' : 'mark';
      const data = body.data ? image(body.data, field, fail) : null;
      db.org[field] = data;
      db.org.logoVersion = (db.org.logoVersion || 0) + 1;
      db.org.updatedAt = new Date().toISOString(); db.org.updatedBy = who;
      save(db, fail);
      offline.audit('Organisation', '1', 'U', null, { picture: field, removed: !data }, who);
      return orgDto(db.org);
    }
    if (p2 === 'units') {
      const id = Number(q.get('id')) || null;
      if (parts[3] === 'logo' && method === 'PUT') {
        const u = db.units.find((x) => x.id === id); if (!u) fail(404, 'Unit not found');
        u.logo = body.data ? image(body.data, 'logo', fail) : null;
        u.logoVersion = (u.logoVersion || 0) + 1;
        save(db, fail);
        offline.audit('Unit', u.code, 'U', null, { picture: 'logo', removed: !u.logo }, who);
        return unitDto(db, u);
      }
      if (method === 'GET' && parts[3] === 'one') { const u = db.units.find((x) => x.id === id); if (!u) fail(404, 'Unit not found'); return unitDto(db, u); }
      if (method === 'GET') {
        const all = q.get('all') === '1';
        return db.units.filter((u) => all || u.active).sort((a, b) => (a.sortOrder - b.sortOrder) || a.name.localeCompare(b.name)).map((u) => unitDto(db, u));
      }
      const v = {
        name: clean(body.name, 150), shortName: clean(body.shortName, 40), unitType: upper(body.unitType, 20), parentId: body.parentId ? Number(body.parentId) : null,
        uhidPrefix: upper(body.uhidPrefix, 10), addressLine: clean(body.addressLine, 250), city: clean(body.city, 80), stateCode: upper(body.stateCode, 20), pin: clean(body.pin, 10),
        phone: clean(body.phone, 20), email: clean(body.email, 120), website: clean(body.website, 150), gstin: upper(body.gstin, 15), licenceNumber: clean(body.licenceNumber, 60),
        nabhNo: clean(body.nabhNo, 60), nablNo: clean(body.nablNo, 60), drugLicenceNo: clean(body.drugLicenceNo, 100), rohiniId: clean(body.rohiniId, 20),
        bedCount: body.bedCount == null || body.bedCount === '' ? null : Number(body.bedCount), printLine: clean(body.printLine, 200),
        sortOrder: body.sortOrder == null || body.sortOrder === '' ? 100 : Number(body.sortOrder), active: body.active !== false
      };
      const err = {};
      if (!v.name) err.name = 'Enter the unit name';
      if (!v.shortName) err.shortName = 'Enter a short name, e.g. JMCHRC Sitapura';
      if (!v.unitType) err.unitType = 'Choose the kind of unit';
      else if (!lookupOk('UNIT_TYPE', v.unitType)) err.unitType = 'Choose the kind of unit from the list';
      if (!v.uhidPrefix) err.uhidPrefix = 'Enter the UHID prefix, e.g. JMCHRC:';
      else if (!RX.prefix.test(v.uhidPrefix)) err.uhidPrefix = '2 to 10 letters or digits; : / - allowed after the first';
      if (v.bedCount != null && (v.bedCount < 0 || v.bedCount > 100000 || !Number.isInteger(v.bedCount))) err.bedCount = 'Check the number of beds';
      if (v.stateCode && !lookupOk('STATE', v.stateCode)) err.stateCode = 'Choose the state from the list';
      if (id && v.parentId === id) err.parentId = 'A unit cannot sit under itself';
      contact(err, v.gstin, v.pin, v.email);
      if (Object.keys(err).length) invalid(err);
      if (v.parentId) {
        const par = db.units.find((x) => x.id === v.parentId && x.active);
        if (!par) fail(400, 'Choose the main unit from the list', 'parentId');
        if (par.parentId) fail(400, 'Choose a main unit: a location cannot sit under another location', 'parentId');
        if (id && db.units.some((x) => x.parentId === id)) fail(400, 'Other locations sit under this unit, so it cannot move under another one', 'parentId');
      }
      if (db.units.some((x) => x.name.toLowerCase() === v.name.toLowerCase() && x.id !== id)) fail(400, `There is already a unit called '${v.name}'`, 'name');
      if (db.units.some((x) => x.uhidPrefix === v.uhidPrefix && x.id !== id)) fail(400, 'Another unit already uses this UHID prefix', 'uhidPrefix');
      let u;
      if (method === 'POST') {
        db.seq = Math.max(db.seq || 0, ...db.units.map((x) => x.id)) + 1;
        const n = db.units.filter((x) => /^U\d+$/.test(x.code)).map((x) => Number(x.code.slice(1)));
        u = Object.assign({ id: db.seq, code: 'U' + String((n.length ? Math.max(...n) : 0) + 1).padStart(3, '0'), logo: null, logoVersion: 0 }, v);
        db.units.push(u);
        // Whoever adds a unit can work in it straight away.
        const mine = db.userUnits[who];
        if (mine && !mine.ids.includes(u.id)) mine.ids.push(u.id);
        offline.audit('Unit', u.code, 'C', null, v, who);
      } else if (method === 'PUT') {
        u = db.units.find((x) => x.id === id); if (!u) fail(404, 'Unit not found');
        const old = unitDto(db, u);
        if (old.uhidPrefix !== v.uhidPrefix && old.patientCount > 0) fail(400, `${old.patientCount} patients already have UHIDs with '${old.uhidPrefix}'. The prefix cannot change now.`, 'uhidPrefix');
        if (!v.active && u.active) {
          if (id === ((session && session.user.facilityId) || 1)) fail(409, 'You are signed in to this unit. Switch to another unit before marking it inactive.');
          if (!db.units.some((x) => x.active && x.id !== id)) fail(409, 'This is the only active unit.');
          if (db.units.some((x) => x.parentId === id && x.active)) fail(409, 'Active locations sit under this unit. Mark them inactive first.');
        }
        Object.assign(u, v);
        offline.audit('Unit', u.code, 'U', old, v, who);
      } else return offline.PASS;
      save(db, fail);
      return unitDto(db, u);
    }
    if (p2 === 'user-units') {
      const userId = Number(q.get('userId'));
      const user = staffUsers().find((x) => x.id === userId); if (!user) fail(404, 'User not found');
      const view = () => {
        const m = db.userUnits[user.username] || { ids: [1], def: 1 };
        return db.units.filter((u) => u.active || m.ids.includes(u.id)).sort((a, b) => (a.sortOrder - b.sortOrder) || a.name.localeCompare(b.name))
          .map((u) => ({ id: u.id, code: u.code, name: u.name, parentName: u.parentId ? (db.units.find((x) => x.id === u.parentId) || {}).name : null,
            active: u.active, assigned: m.ids.includes(u.id), isDefault: m.def === u.id }));
      };
      if (method === 'GET') return view();
      if (method === 'PUT') {
        const ids = Array.from(new Set((body.facilityIds || []).map(Number)));
        if (!ids.length) fail(400, 'Tick at least one unit', 'facilityIds');
        if (ids.some((i) => !db.units.some((u) => u.id === i))) fail(400, 'One of the units is not in the list any more', 'facilityIds');
        const def = ids.includes(Number(body.defaultFacilityId)) ? Number(body.defaultFacilityId) : ids[0];
        const old = db.userUnits[user.username] || { ids: [1], def: 1 };
        db.userUnits[user.username] = { ids, def };
        save(db, fail);
        offline.audit('UserUnits', user.username, 'U', { units: old.ids }, { units: ids, defaultUnit: def }, who);
        return view();
      }
    }
    return offline.PASS;
  });
  load();
})();
