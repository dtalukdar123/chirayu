/*
 * Offline test mode for the location masters (Geo/GeoService.cs): Rajasthan's districts and PIN codes only
 * (assets/geo-rj.json, from the same India Post data as change 033). Other states have no districts here.
 * Data: localStorage 'hmis.mock.geo' (cities). Does nothing when a server is configured.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  if (!H || !H.config.offline) return;
  const { store, offline } = H;
  const KEY = 'hmis.mock.geo';
  let rj = null;
  const SRC = document.currentScript ? document.currentScript.src : null;
  async function rjData() { if (!rj) rj = await fetch(SRC ? new URL('geo-rj.json', SRC) : '../assets/geo-rj.json').then((r) => r.json()); return rj; }
  function err(status, message, field) { const e = new Error(message); e.status = status; if (field) e.errors = { [field]: [message] }; throw e; }
  const lk = () => offline.lookups().STATE || [];
  async function db() {
    let d = store.get(KEY, null);
    if (!d) {
      const r = await rjData();
      d = { districts: r.districts.map((n, i) => ({ id: i + 1, stateCode: 'RJ', name: n, lgdCode: null, active: true })), cities: [], seq: 0 };
      d.districts.forEach((x) => d.cities.push({ id: ++d.seq, districtId: x.id, name: x.name, verified: true, active: true, mergedInto: null }));
      store.set(KEY, d);
    }
    return d;
  }
  const save = (d) => store.set(KEY, d);
  const eq = (a, b) => String(a || '').trim().toLowerCase() === String(b || '').trim().toLowerCase();
  const patients = () => offline.patients().filter((p) => !p.mergedInto && p.address);
  const stOf = (a) => a.stateCode || a.state || null;   // registration saves stateCode (older test data: state)
  const districtOf = (d, a) => d.districts.find((x) => x.stateCode === stOf(a) && (eq(x.name, a.district) || (!String(a.district || '').trim() && eq(x.name, a.city))));
  const count = (d, c) => patients().filter((p) => { const x = districtOf(d, p.address); return x && x.id === c.districtId && eq(p.address.city, c.name); }).length;
  const cityDto = (d, c) => { const x = d.districts.find((y) => y.id === c.districtId); return { id: c.id, districtId: c.districtId, name: c.name, verified: c.verified, active: c.active, patients: count(d, c), district: x.name, stateCode: x.stateCode }; };
  /** Cities typed at registration that are not in the list become "to review" (the server does this when the patient is saved). */
  function absorb(d) {
    let changed = false;
    patients().forEach((p) => {
      const x = districtOf(d, p.address); const n = String(p.address.city || '').trim();
      if (x && n && !d.cities.some((c) => c.districtId === x.id && eq(c.name, n))) { d.cities.push({ id: ++d.seq, districtId: x.id, name: n, verified: false, active: true, mergedInto: null }); changed = true; }
    });
    if (changed) save(d);
  }

  offline.handlers.push(async ({ method, parts, q, body, who }) => {
    if (parts[1] !== 'geo') return offline.PASS;
    const d = await db(); absorb(d);
    const a = parts[2];
    if (a === 'states') return lk().map((s) => ({ code: s.code, name: s.name, lgdCode: null, isUnionTerritory: false, districts: d.districts.filter((x) => x.stateCode === s.code && x.active).length }));
    if (a === 'districts' && method === 'GET') {
      const st = (q.get('state') || '').toUpperCase();
      return d.districts.filter((x) => (!st || x.stateCode === st) && (q.get('all') === '1' || x.active))
        .map((x) => ({ id: x.id, stateCode: x.stateCode, name: x.name, lgdCode: x.lgdCode, active: x.active,
          cities: d.cities.filter((c) => c.districtId === x.id && !c.mergedInto && c.active).length, patients: patients().filter((p) => (districtOf(d, p.address) || {}).id === x.id).length }));
    }
    if (a === 'districts' && method === 'PUT') {
      const x = d.districts.find((y) => y.id === Number(q.get('id'))); if (!x) err(404, 'District not found');
      const name = String(body.name || '').trim(); if (!name) err(400, 'Enter the district name', 'name');
      if (body.lgdCode != null && d.districts.some((y) => y.lgdCode === body.lgdCode && y.id !== x.id)) err(409, `LGD code ${body.lgdCode} belongs to another district`);
      Object.assign(x, { name, lgdCode: body.lgdCode ?? null, active: body.active ?? x.active }); save(d);
      return { id: x.id, stateCode: x.stateCode, name: x.name, lgdCode: x.lgdCode, active: x.active, cities: 0, patients: 0 };
    }
    if (a === 'cities' && !parts[3] && method === 'GET') {
      const did = Number(q.get('districtId')) || null, st = (q.get('state') || '').toUpperCase(), t = (q.get('q') || '').toLowerCase();
      if (!did && !st && q.get('review') !== '1') err(400, 'Choose the district', 'districtId');
      return d.cities.filter((c) => !c.mergedInto && (q.get('all') === '1' || c.active) && (!did || c.districtId === did)
        && (!st || d.districts.find((x) => x.id === c.districtId).stateCode === st) && (q.get('review') !== '1' || !c.verified) && (!t || c.name.toLowerCase().includes(t)))
        .sort((x, y) => (y.verified - x.verified) || x.name.localeCompare(y.name)).map((c) => cityDto(d, c));
    }
    if (a === 'cities' && !parts[3] && (method === 'POST' || method === 'PUT')) {
      const name = String(body.name || '').trim().replace(/\s+/g, ' '); if (!name) err(400, 'Enter the city name', 'name');
      let c = method === 'PUT' ? d.cities.find((x) => x.id === Number(q.get('id'))) : null;
      const did = c ? c.districtId : Number(body.districtId);
      if (d.cities.some((x) => x.districtId === did && eq(x.name, name) && !x.mergedInto && (!c || x.id !== c.id))) err(409, `${name} is already in this district. Merge into it instead.`);
      if (!c) { c = { id: ++d.seq, districtId: did, name, verified: body.verified ?? true, active: true, mergedInto: null }; d.cities.push(c); }
      else {
        const old = c.name;
        Object.assign(c, { name, verified: body.verified ?? c.verified, active: body.active ?? c.active });
        const list = offline.patients(); list.forEach((p) => { if (p.address && eq(p.address.city, old) && (districtOf(d, p.address) || {}).id === c.districtId) p.address.city = name; }); offline.savePatients(list);
      }
      save(d); return cityDto(d, c);
    }
    if (a === 'cities' && parts[3] === 'merge') {
      const from = d.cities.find((x) => x.id === Number(q.get('id'))), to = d.cities.find((x) => x.id === Number(q.get('into')));
      if (!from || !to) err(404, 'City not found');
      const list = offline.patients(); list.forEach((p) => { if (p.address && eq(p.address.city, from.name) && (districtOf(d, p.address) || {}).id === from.districtId) { p.address.city = to.name; p.address.district = d.districts.find((x) => x.id === to.districtId).name; } });
      offline.savePatients(list); Object.assign(from, { mergedInto: to.id, active: false }); save(d);
      return cityDto(d, to);
    }
    if (a === 'pin') {
      const pin = String(q.get('pin') || ''); if (!/^[1-9]\d{5}$/.test(pin)) err(400, 'PIN code has 6 digits', 'pin');
      const r = (await rjData()).pins[pin]; if (!r) err(404, `PIN code ${pin} is not in the list (offline test mode has Rajasthan only)`);
      const ds = d.districts.filter((x) => r.districts.includes(x.name));
      return { pin, districts: ds.map((x) => ({ id: x.id, name: x.name, stateCode: 'RJ', stateName: 'Rajasthan' })), localities: r.localities,
        cities: d.cities.filter((c) => ds.some((x) => x.id === c.districtId) && !c.mergedInto && c.active).sort((x, y) => (y.verified - x.verified) || x.name.localeCompare(y.name)).map((c) => c.name) };
    }
    if (a === 'unlinked') {
      const g = new Map();
      patients().filter((p) => !districtOf(d, p.address)).forEach((p) => { const k = JSON.stringify([p.address.city || null, p.address.district || null, stOf(p.address)]); g.set(k, (g.get(k) || 0) + 1); });
      return [...g.entries()].map(([k, n]) => { const [city, district, stateCode] = JSON.parse(k); const s = lk().find((x) => x.code === stateCode); return { city, district, stateCode, stateName: s ? s.name : null, patients: n }; }).sort((x, y) => y.patients - x.patients);
    }
    if (a === 'link') {
      const x = d.districts.find((y) => y.id === Number(body.districtId)); if (!x) err(400, 'Choose the district', 'districtId');
      const name = String(body.cityName || '').trim(); if (!name) err(400, 'Enter the city', 'cityName');
      if (!d.cities.some((c) => c.districtId === x.id && eq(c.name, name))) d.cities.push({ id: ++d.seq, districtId: x.id, name, verified: true, active: true, mergedInto: null });
      let n = 0; const list = offline.patients();
      list.forEach((p) => { const ad = p.address; if (ad && !districtOf(d, ad) && eq(ad.city, body.city) && eq(ad.district, body.district) && stOf(ad) === (body.state || null)) { Object.assign(ad, { city: name, district: x.name, stateCode: x.stateCode }); if ('state' in ad) ad.state = x.stateCode; n++; } });
      offline.savePatients(list); save(d); return { linked: n };
    }
    return err(404, 'Not available in offline test mode: ' + method + ' /api/geo/' + parts.slice(2).join('/'));
  });
})();
