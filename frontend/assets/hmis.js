/*
 * HMIS shared front-end runtime.
 *
 *   HMIS.config   settings (API address, hospital name); edit assets/config.js
 *   HMIS.api      JSON calls to the ASP.NET Core API, or to the offline store when no API is set
 *   HMIS.auth     sign-in session
 *   HMIS.shell    draws the top bar, side menu and page frame around a screen
 *   HMIS.ui       toasts, dialogs, small helpers
 *   HMIS.valid    field validators (mobile, PIN, Aadhaar, ABHA, PAN, email)
 *
 * Every screen is a standalone HTML file that loads config.js, modules.js, lookups.js and this file.
 * With no API address configured, everything runs in "offline test mode" on this browser's storage.
 */
(function () {
  'use strict';

  /* ------------------------------------------------------------------ config */
  const defaults = {
    apiBase: '',                       // e.g. 'https://hmis-api.hospital.local'; empty = offline test mode
    hospitalName: 'Hospital',
    hospitalShort: 'HMIS',
    defaultCountryCode: '+91',
    defaultStateCode: 'RJ',
    defaultCity: 'Jaipur',
    uhidPrefix: 'JMCHRC:'
  };
  const override = (() => { try { return JSON.parse(localStorage.getItem('hmis.config') || '{}'); } catch { return {}; } })();
  const config = Object.assign({}, defaults, window.HMIS_CONFIG || {}, override);
  // 'same-origin' = the API serves these pages itself (the normal production set-up).
  if (config.apiBase === 'same-origin') config.apiBase = location.protocol.startsWith('http') ? location.origin : '';
  config.offline = !config.apiBase;

  /* ------------------------------------------------------------------ helpers */
  const $ = (sel, el = document) => el.querySelector(sel);
  const $$ = (sel, el = document) => Array.from(el.querySelectorAll(sel));
  const esc = (v) => String(v ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const store = {
    get(k, d) { try { const v = localStorage.getItem(k); return v == null ? d : JSON.parse(v); } catch { return d; } },
    set(k, v) { try { localStorage.setItem(k, JSON.stringify(v)); return true; } catch { return false; } }
  };
  /* ------------------------------------------------------------------ colour themes */
  // sw = swatches shown in the menu: top bar, buttons, page background.
  const THEMES = [
    { id: 'teal', name: 'Teal', note: 'Default', sw: ['#142E2C', '#0C6964', '#F2F5F4'] },
    { id: 'blue', name: 'Hospital blue', sw: ['#102A4C', '#1D5FA8', '#F1F4F9'] },
    { id: 'indigo', name: 'Indigo', sw: ['#221D54', '#4B3FB8', '#F3F2F9'] },
    { id: 'maroon', name: 'Maroon', sw: ['#3B0D1E', '#8C1D40', '#F7F3F4'] },
    { id: 'green', name: 'Forest green', sw: ['#163220', '#2E6B34', '#F2F5F1'] },
    { id: 'slate', name: 'Slate grey', sw: ['#1F2A35', '#3E5C76', '#F2F4F6'] },
    { id: 'dark', name: 'Dark', note: 'For night shifts', sw: ['#0A1110', '#3FB8AE', '#16211F'] }
  ];
  const theme = {
    list: THEMES,
    /** Each user keeps their own theme on this computer; the login page uses the last one chosen here. */
    userKey() {
      try { const s = JSON.parse(sessionStorage.getItem('hmis.session') || 'null'); return s ? 'hmis.theme.' + String(s.user.username).toLowerCase() : null; } catch { return null; }
    },
    current() { const k = theme.userKey(); return (k && store.get(k, null)) || store.get('hmis.theme', 'teal'); },
    apply(id) {
      if (!THEMES.some((t) => t.id === id)) id = 'teal';
      if (id === 'teal') document.documentElement.removeAttribute('data-theme');
      else document.documentElement.setAttribute('data-theme', id);
    },
    set(id) {
      theme.apply(id);
      const k = theme.userKey();
      if (k) store.set(k, id);
      store.set('hmis.theme', id);
    }
  };
  theme.apply(theme.current());   // before the page is drawn, so there is no flash of the default colours

  const root = () => document.body.dataset.root || './';
  const today = () => { const d = new Date(); return new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 10); };

  const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
  function fmtDate(iso) {
    if (!iso) return '';
    const [y, m, d] = String(iso).slice(0, 10).split('-').map(Number);
    if (!y) return '';
    return `${String(d).padStart(2, '0')} ${MONTHS.at(m - 1)} ${y}`;
  }
  function fmtDateTime(iso) {
    if (!iso) return '';
    const dt = new Date(iso);
    if (isNaN(dt)) return '';
    const hh = String(dt.getHours()).padStart(2, '0'), mm = String(dt.getMinutes()).padStart(2, '0');
    return `${String(dt.getDate()).padStart(2, '0')} ${MONTHS.at(dt.getMonth())} ${dt.getFullYear()}, ${hh}:${mm}`;
  }
  /** Age from an ISO date of birth: { years, months, days, text } */
  function ageFrom(dobIso, asOf) {
    if (!dobIso) return null;
    const dob = new Date(dobIso + 'T00:00:00');
    const now = asOf ? new Date(asOf + 'T00:00:00') : new Date();
    if (isNaN(dob) || dob > now) return null;
    let y = now.getFullYear() - dob.getFullYear();
    let m = now.getMonth() - dob.getMonth();
    let d = now.getDate() - dob.getDate();
    if (d < 0) { m -= 1; d += new Date(now.getFullYear(), now.getMonth(), 0).getDate(); }
    if (m < 0) { y -= 1; m += 12; }
    let text;
    if (y >= 2) text = `${y} y`;
    else if (y === 1) text = m ? `1 y ${m} m` : '1 y';
    else if (m >= 1) text = d ? `${m} m ${d} d` : `${m} m`;
    else text = `${d} d`;
    return { years: y, months: m, days: d, text };
  }
  /** Estimated DOB from an age value and unit (Y, M, D). Returns ISO date. */
  function dobFromAge(value, unit) {
    const n = Number(value);
    if (!Number.isFinite(n) || n < 0) return '';
    const d = new Date();
    if (unit === 'Y') { d.setFullYear(d.getFullYear() - n); d.setMonth(0); d.setDate(1); }
    else if (unit === 'M') { d.setMonth(d.getMonth() - n); d.setDate(1); }
    else d.setDate(d.getDate() - n);
    return new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 10);
  }
  const fullName = (p) => [p.title ? lookupName('TITLE', p.title) : '', p.firstName, p.middleName, p.lastName].filter(Boolean).join(' ');
  function lookupName(type, code) {
    const list = (window.HMIS_LOOKUPS && window.HMIS_LOOKUPS.lookups[type]) || [];
    const hit = list.find((x) => x.code === code);
    return hit ? hit.name : code || '';
  }
  const debounce = (fn, ms) => { let t; return (...a) => { clearTimeout(t); t = setTimeout(() => fn(...a), ms); }; };

  /* ------------------------------------------------------------------ validators */
  // Verhoeff checksum, used by Aadhaar numbers.
  const VD = [[0,1,2,3,4,5,6,7,8,9],[1,2,3,4,0,6,7,8,9,5],[2,3,4,0,1,7,8,9,5,6],[3,4,0,1,2,8,9,5,6,7],[4,0,1,2,3,9,5,6,7,8],[5,9,8,7,6,0,4,3,2,1],[6,5,9,8,7,1,0,4,3,2],[7,6,5,9,8,2,1,0,4,3],[8,7,6,5,9,3,2,1,0,4],[9,8,7,6,5,4,3,2,1,0]];
  const VP = [[0,1,2,3,4,5,6,7,8,9],[1,5,7,6,2,8,3,0,9,4],[5,8,0,3,7,9,6,1,4,2],[8,9,1,6,0,4,3,5,2,7],[9,4,5,3,1,2,6,8,7,0],[4,2,8,6,5,7,3,9,0,1],[2,7,9,3,8,0,6,4,1,5],[7,0,4,6,9,1,3,2,5,8]];
  function verhoeffOk(num) {
    let c = 0;
    const digits = String(num).split('').reverse().map(Number);
    for (let i = 0; i < digits.length; i++) c = VD[c][VP[i % 8][digits[i]]];
    return c === 0;
  }
  const valid = {
    mobileIN: (v) => /^[6-9]\d{9}$/.test(v),
    mobileAny: (v) => /^\d{6,15}$/.test(v),
    pin: (v) => /^[1-9]\d{5}$/.test(v),
    email: (v) => /^[^\s@]+@[^\s@]+\.[^\s@]{2,}$/.test(v),
    aadhaar: (v) => /^[2-9]\d{11}$/.test(v) && verhoeffOk(v),
    pan: (v) => /^[A-Z]{5}\d{4}[A-Z]$/.test(v),
    abhaNumber: (v) => /^\d{14}$/.test(String(v).replace(/-/g, '')),
    abhaAddress: (v) => /^[a-zA-Z0-9._]{4,32}@(abdm|sbx)$/.test(v),
    passport: (v) => /^[A-Z0-9]{6,12}$/.test(v),
    idNumber(type, v) {
      switch (type) {
        case 'AADHAAR': return valid.aadhaar(v) || 'Aadhaar number must be 12 digits and pass the check digit';
        case 'PAN': return valid.pan(v) || 'PAN must look like ABCDE1234F';
        case 'PASSPORT': return valid.passport(v) || 'Passport number must be 6 to 12 letters or digits';
        default: return v.length >= 3 || 'Enter the document number';
      }
    }
  };
  const fmtAbha = (v) => { const d = String(v || '').replace(/\D/g, '').slice(0, 14); return [d.slice(0, 2), d.slice(2, 6), d.slice(6, 10), d.slice(10, 14)].filter(Boolean).join('-'); };
  const maskId = (type, v) => (type === 'AADHAAR' && v && v.length === 12 ? 'XXXX XXXX ' + v.slice(8) : v);

  /* ------------------------------------------------------------------ offline store (mock API) */
  const offline = {
    patients() { return store.get('hmis.mock.patients', []); },
    savePatients(list) { store.set('hmis.mock.patients', list); },
    lookups() {
      const base = window.HMIS_LOOKUPS.lookups;
      const edits = store.get('hmis.mock.lookups', {});
      const out = {};
      Object.keys(base).forEach((t) => {
        out[t] = (edits[t] || base[t].map((x, i) => ({ code: x.code, name: x.name, sort: (i + 1) * 10, active: true })));
      });
      return out;
    },
    nextUhid() {
      const n = store.get('hmis.mock.uhidSeq', 0) + 1;
      store.set('hmis.mock.uhidSeq', n);
      return `${config.uhidPrefix}${String(n).padStart(9, '0')}`;
    },
    norm: (s) => String(s || '').toLowerCase().replace(/[^a-z0-9]/g, ''),
    match(p, q) {
      const n = offline.norm(q);
      if (!n) return false;
      const digits = String(q).replace(/\D/g, '');
      if (offline.norm(p.uhid).includes(n)) return true;
      if (digits.length >= 4 && (String(p.mobile || '').includes(digits) || String(p.abhaNumber || '').replace(/-/g, '').includes(digits))) return true;
      const name = offline.norm([p.firstName, p.middleName, p.lastName].join(' '));
      return n.length >= 2 && name.includes(n);
    },
    async route(method, path, body) {
      await new Promise((r) => setTimeout(r, 120)); // feel of a network call
      const url = new URL(path, 'http://x');
      const parts = url.pathname.split('/').filter(Boolean); // ['api', ...]
      const q = url.searchParams;
      const fail = (status, message) => { const e = new Error(message); e.status = status; throw e; };
      const session = auth.session();
      const who = session ? session.user.username : 'system';

      if (method === 'POST' && path === '/api/auth/login') {
        const name = String(body.username || '').trim();
        if (!name) fail(400, 'Enter your user name');
        const { units } = brand.offlineData();
        const want = Number(body.facilityId) || 0, fac = units.some((u) => u.id === want && u.active !== false) ? want : (units[0] || { id: 1 }).id;
        return { token: 'offline', user: { username: name, displayName: name, roles: ['ADMIN'], facilityId: fac } };
      }
      if (method === 'POST' && path === '/api/auth/switch-unit') {
        if (!session) fail(401, 'Sign in first');
        const { units } = brand.offlineData();
        if (!units.some((u) => u.id === Number(body.facilityId) && u.active !== false)) fail(403, 'You are not given this unit.');
        return { token: 'offline', user: Object.assign({}, session.user, { facilityId: Number(body.facilityId) }) };
      }
      if (parts[1] === 'facilities') return [{ id: 1, code: config.hospitalShort, name: config.hospitalName }];
      if (parts[1] === 'billing' && parts[2] === 'payer-types' && method === 'GET') {
        const all = q.get('all') === '1';
        return window.HMIS_LOOKUPS.samplePayerTypes.filter((t) => all || (t.active && t.kind));
      }
      if (parts[1] === 'payers') {
        const t = q.get('type');
        return window.HMIS_LOOKUPS.samplePayers.filter((p) => !t || p.type === t);
      }
      if (parts[1] === 'lookups') {
        const all = offline.lookups();
        if (method === 'GET' && parts.length === 2) {
          const out = {};
          Object.keys(all).forEach((t) => { out[t] = all[t].filter((x) => x.active).sort((a, b) => a.sort - b.sort).map(({ code, name }) => ({ code, name })); });
          return out;
        }
        const type = parts[2];
        if (!all[type]) fail(404, 'Unknown list');
        if (method === 'GET') return all[type].slice().sort((a, b) => a.sort - b.sort);
        if (method === 'POST') {
          let code = String(body.code || '').trim().toUpperCase();
          if (!body.name) fail(400, 'Enter a name');
          if (!code) {
            const stem = (String(body.name).toUpperCase().replace(/[^A-Z0-9]+/g, '_').replace(/^_+|_+$/g, '').slice(0, 16).replace(/_+$/, '')) || 'ITEM';
            code = stem;
            for (let n = 2; all[type].some((x) => x.code === code); n++) code = stem + '_' + n;
          }
          if (all[type].some((x) => x.code === code)) fail(409, `Code ${code} is already in this list`);
          all[type].push({ code, name: body.name.trim(), sort: Number(body.sort) || (all[type].length + 1) * 10, active: body.active !== false });
        } else if (method === 'PUT') {
          const row = all[type].find((x) => x.code === parts[3]);
          if (!row) fail(404, 'Not found');
          Object.assign(row, { name: body.name ?? row.name, sort: Number(body.sort ?? row.sort), active: body.active ?? row.active });
        }
        const edits = store.get('hmis.mock.lookups', {});
        edits[type] = all[type];
        store.set('hmis.mock.lookups', edits);
        return all[type];
      }
      if (parts[1] === 'patients') {
        const list = offline.patients();
        if (parts[2] === 'documents') {
          const docs = store.get('hmis.mock.docs', []);
          const meta = ({ dataUrl, ...m }) => m;
          if (method === 'GET' && parts[3] === 'file') {
            const d = docs.find((x) => x.id === Number(q.get('id')) && !x.deleted);
            if (!d) fail(404, 'Document not found');
            return { dataUrl: d.dataUrl, contentType: d.contentType, fileName: d.fileName };
          }
          if (method === 'GET') {
            if (!list.some((x) => x.uhid === q.get('uhid'))) fail(404, `No patient with UHID ${q.get('uhid')}`);
            return docs.filter((d) => d.uhid === q.get('uhid') && !d.deleted).map(meta);
          }
          if (method === 'POST') {
            if (!list.some((x) => x.uhid === q.get('uhid'))) fail(404, `No patient with UHID ${q.get('uhid')}`);
            if (!body.docType) fail(400, 'Choose the document type');
            if (!/^(application\/pdf|image\/jpeg|image\/png)$/.test(body.contentType)) fail(400, 'Only PDF, JPG and PNG files can be attached');
            if (body.size > 10 * 1024 * 1024) fail(400, 'The file is larger than 10 MB');
            if (body.size > 2 * 1024 * 1024) fail(400, 'Offline test mode keeps files in this browser, so it takes files up to 2 MB. The server takes up to 10 MB.');
            const d = {
              id: Date.now() * 10 + docs.length % 10, uhid: q.get('uhid'), docType: body.docType,
              documentName: body.documentName || lookupName('DOC_TYPE', body.docType), fileName: body.fileName,
              contentType: body.contentType, sizeBytes: body.size, reportDate: body.reportDate || null, uploadedAt: new Date().toISOString(), uploadedBy: who, dataUrl: body.dataUrl
            };
            docs.push(d);
            if (!store.set('hmis.mock.docs', docs)) fail(507, 'This browser has no room left for more files in offline test mode.');
            return meta(d);
          }
          if (method === 'DELETE') {
            const d = docs.find((x) => x.id === Number(q.get('id')) && !x.deleted);
            if (!d) fail(404, 'Document not found');
            d.deleted = true;
            delete d.dataUrl;
            store.set('hmis.mock.docs', docs);
            return null;
          }
        }
        if (method === 'GET' && parts[2] === 'search') {
          const term = q.get('q') || '';
          const limit = Number(q.get('limit')) || 20;
          const f = {
            mobile: q.get('mobile'), name: q.get('name'), uhid: q.get('uhid'), dob: q.get('dob'),
            gender: q.get('gender'), from: q.get('from'), to: q.get('to')
          };
          let hits = list.filter((p) => !p.mergedInto);
          if (term) hits = hits.filter((p) => offline.match(p, term));
          if (f.uhid) hits = hits.filter((p) => offline.norm(p.uhid).includes(offline.norm(f.uhid)));
          if (f.mobile) hits = hits.filter((p) => String(p.mobile || '').includes(f.mobile));
          if (q.get('international') === '1') hits = hits.filter((p) => !!p.international);
          if (term && !hits.length) {
            const pp = term.toUpperCase().replace(/\s/g, '');
            hits = list.filter((p) => !p.mergedInto && p.international && p.international.passportNumber === pp);
          }
          if (f.name) hits = hits.filter((p) => offline.norm([p.firstName, p.middleName, p.lastName].join(' ')).includes(offline.norm(f.name)));
          if (f.dob) hits = hits.filter((p) => p.dob === f.dob);
          if (f.gender) hits = hits.filter((p) => p.gender === f.gender);
          if (f.from) hits = hits.filter((p) => String(p.registeredAt).slice(0, 10) >= f.from);
          if (f.to) hits = hits.filter((p) => String(p.registeredAt).slice(0, 10) <= f.to);
          const pt = (q.get('payerType') || '').toUpperCase(), pid = Number(q.get('payerId')) || 0, sch = (q.get('scheme') || '').toUpperCase();
          const payerOf = (p) => p.payer || { type: 'CASH' };
          if (pt) hits = hits.filter((p) => (payerOf(p).type || 'CASH') === pt);
          if (pid) hits = hits.filter((p) => Number(payerOf(p).payerId) === pid);
          if (sch) hits = hits.filter((p) => payerOf(p).schemeCode === sch);
          const filtered = term || Object.values(f).some(Boolean) || pt || pid || sch || q.get('international') === '1';
          if (!filtered && q.get('browse') !== '1') return { total: 0, items: [], page: 1, pageSize: limit };
          hits.sort((a, b) => String(b.registeredAt).localeCompare(String(a.registeredAt)));
          const page = Math.max(1, Number(q.get('page')) || 1);
          return { total: hits.length, items: hits.slice((page - 1) * limit, page * limit).map(offline.summary), page, pageSize: limit };
        }
        if (method === 'POST' && parts[2] === 'duplicates') {
          const fn = offline.norm(body.firstName), ln = offline.norm(body.lastName);
          const hits = list.filter((p) => {
            if (body.excludeUhid && p.uhid === body.excludeUhid) return false;
            const sameMobile = body.mobile && p.mobile === body.mobile;
            const sameName = fn && offline.norm(p.firstName) === fn && (!ln || offline.norm(p.lastName) === ln);
            const sameDob = body.dob && p.dob === body.dob;
            const sameAbha = body.abhaNumber && p.abhaNumber && p.abhaNumber.replace(/-/g, '') === body.abhaNumber.replace(/-/g, '');
            const sameId = (body.identifiers || []).some((i) => (p.identifiers || []).some((j) => j.type === i.type && j.number === i.number));
            const samePassport = body.passportNumber && p.international && p.international.passportNumber === body.passportNumber;
            return sameAbha || sameId || samePassport || (sameName && (sameDob || sameMobile)) || (sameMobile && sameDob);
          });
          return hits.map(offline.summary);
        }
        const recUhid = parts[2] === 'record' ? q.get('uhid') : null;
        if (method === 'GET' && recUhid) {
          const p = list.find((x) => x.uhid === recUhid);
          if (!p) fail(404, `No patient with UHID ${recUhid}`);
          return p;
        }
        if (method === 'POST' && parts.length === 2) {
          const now = new Date().toISOString();
          const p = Object.assign({}, body, { uhid: offline.nextUhid(), patientId: list.length + 1, registeredAt: now, registeredBy: who, facilityId: 1 });
          list.push(p);
          offline.savePatients(list);
          return { uhid: p.uhid, patientId: p.patientId, registeredAt: now };
        }
        if (method === 'PUT' && recUhid) {
          const i = list.findIndex((x) => x.uhid === recUhid);
          if (i < 0) fail(404, 'Patient not found');
          if (!body.modificationReason) fail(400, 'Give a reason for the change');
          const keep = { uhid: list[i].uhid, patientId: list[i].patientId, registeredAt: list[i].registeredAt, registeredBy: list[i].registeredBy, facilityId: list[i].facilityId };
          list[i] = Object.assign({}, body, keep, { updatedAt: new Date().toISOString(), updatedBy: who });
          offline.savePatients(list);
          return { uhid: list[i].uhid, updatedAt: list[i].updatedAt };
        }
      }
      if (method === 'GET' && parts[1] === 'audit' && parts[2] === 'history') {
        return offline.history(q.get('entity'), q.get('key'));
      }
      for (const h of offline.handlers) {
        const r = await h({ method, path, url, parts, q, body, fail, who, session });
        if (r !== offline.PASS) return r;
      }
      fail(404, 'Not available in offline test mode: ' + method + ' ' + path);
    },
    /** Change history kept in this browser (offline test mode only), same shape as GET /api/audit/history. */
    audit(entity, key, action, oldValues, newValues, by, reason) {
      const log = store.get('hmis.mock.audit', []);
      log.push({ entity, key, at: new Date().toISOString(), by: by || 'system', action, reason: reason || null,
        oldValues: oldValues == null ? null : JSON.parse(JSON.stringify(oldValues)), newValues: newValues == null ? null : JSON.parse(JSON.stringify(newValues)) });
      store.set('hmis.mock.audit', log.slice(-2000));
    },
    history(entity, key) {
      return store.get('hmis.mock.audit', []).filter((x) => x.entity === entity && x.key === key).reverse()
        .map(({ at, by, action, reason, oldValues, newValues }) => ({ at, by, action, reason, oldValues, newValues }));
    },
    /** Extra offline routes (e.g. opd-offline.js). A handler returns offline.PASS when the path is not its own. */
    handlers: [],
    PASS: Symbol('pass'),
    summary(p) {
      return {
        uhid: p.uhid, title: p.title, firstName: p.firstName, middleName: p.middleName, lastName: p.lastName,
        gender: p.gender, dob: p.dob, mobile: p.mobile, city: p.address && p.address.city,
        isVip: !!p.isVip, registeredAt: p.registeredAt, abhaNumber: p.abhaNumber,
        isInternational: !!p.international, nationality: p.nationality,
        payerType: (p.payer && p.payer.type) || 'CASH', payerName: (p.payer && p.payer.payerName) || null,
        schemeCode: (p.payer && p.payer.schemeCode) || null, memberId: (p.payer && p.payer.memberId) || null
      };
    }
  };

  /* ------------------------------------------------------------------ API client */
  const api = {
    /** Sends a request to the server and turns error replies into Error objects with .status and .errors. */
    async send(method, path, init) {
      const s = auth.session();
      let res;
      try {
        res = await fetch(config.apiBase.replace(/\/$/, '') + path, Object.assign({ method }, init, {
          headers: Object.assign({ Accept: 'application/json' }, init.headers || {}, s && s.token ? { Authorization: 'Bearer ' + s.token } : {})
        }));
      } catch (e) {
        const err = new Error('Cannot reach the HMIS server at ' + config.apiBase + '. Check the network or the server.');
        err.status = 0;
        throw err;
      }
      if (res.status === 401 && path !== '/api/auth/login') { auth.signOut(true); }
      if (init.raw && res.ok) return res;
      const text = await res.text();
      let data = null;
      try { data = text ? JSON.parse(text) : null; } catch { data = text; }
      if (!res.ok) {
        const msg = res.status === 403 ? 'Your role does not allow this. Ask IT to add the permission to your role.'
          : res.status === 413 ? 'The file is too large for the server.'
          : (data && (data.detail || data.title || data.message)) || `Request failed (${res.status})`;
        const err = new Error(msg);
        err.status = res.status;
        err.errors = data && data.errors;
        err.problems = data && data.problems;   // Studio: what stops a form design from publishing
        if (err.errors && typeof err.errors === 'object') {
          const first = Object.values(err.errors).flat()[0];
          if (first && /attention|validation/i.test(msg)) err.message = first;
        }
        throw err;
      }
      return data;
    },
    async request(method, path, body) {
      if (config.offline) return offline.route(method, path, body ? JSON.parse(JSON.stringify(body)) : undefined);
      return api.send(method, path, body ? { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) } : {});
    },
    get: (p) => api.request('GET', p),
    post: (p, b) => api.request('POST', p, b),
    put: (p, b) => api.request('PUT', p, b),
    del: (p) => api.request('DELETE', p),

    /** Uploads a file with form fields. fields: { name: value }, file: a File. */
    async upload(path, fields, file) {
      if (config.offline) {
        const dataUrl = await new Promise((resolve, reject) => {
          const r = new FileReader();
          r.onload = () => resolve(r.result);
          r.onerror = () => reject(new Error('Could not read the file'));
          r.readAsDataURL(file);
        });
        return offline.route('POST', path, Object.assign({}, fields, { fileName: file.name, contentType: file.type, size: file.size, dataUrl }));
      }
      const fd = new FormData();
      Object.entries(fields).forEach(([k, v]) => fd.append(k, v == null ? '' : v));
      fd.append('file', file, file.name);
      return api.send('POST', path, { body: fd });
    },

    /** Returns a temporary browser address (blob: URL) for a stored file, to show it in a new tab. */
    async fileUrl(path) {
      if (config.offline) {
        const r = await offline.route('GET', path);
        const blob = await (await fetch(r.dataUrl)).blob();
        return URL.createObjectURL(blob);
      }
      const res = await api.send('GET', path, { raw: true });
      return URL.createObjectURL(await res.blob());
    }
  };

  /* ------------------------------------------------------------------ auth */
  /*
   * The sign-in lives in this tab's sessionStorage, so closing the browser signs out. A tab opened with a link
   * (Open report, Ctrl+click, a pasted link) starts empty: it asks the HMIS tabs already open for the sign-in over a
   * BroadcastChannel (same site only) and reloads with it. Signing out in one tab signs out every tab.
   */
  const channel = (() => { try { return new BroadcastChannel('hmis-auth'); } catch { return null; } })();
  if (channel) channel.onmessage = (e) => {
    const m = e.data || {};
    const mine = sessionStorage.getItem('hmis.session');
    if (m.type === 'need' && mine) channel.postMessage({ type: 'session', id: m.id, session: mine });
    if (m.type === 'signout' && mine) { sessionStorage.removeItem('hmis.session'); sessionStorage.removeItem('hmis.units'); location.href = root() + 'login.html'; }
  };
  /** Asks the other open tabs for the sign-in; resolves true if one answered (within 0.6 s). */
  function borrowSession() {
    return new Promise((resolve) => {
      if (!channel) return resolve(false);
      const id = Math.random().toString(36).slice(2);
      const listen = (e) => {
        const m = e.data || {};
        if (m.type !== 'session' || m.id !== id) return;
        try {
          const s = JSON.parse(m.session);
          if (!s || !s.token || (s.expiresAt && new Date(s.expiresAt) <= new Date())) return;
          sessionStorage.setItem('hmis.session', m.session);
          channel.removeEventListener('message', listen); clearTimeout(t); resolve(true);
        } catch { /* ignore a bad answer */ }
      };
      channel.addEventListener('message', listen);
      const t = setTimeout(() => { channel.removeEventListener('message', listen); resolve(false); }, 600);
      channel.postMessage({ type: 'need', id });
    });
  }
  const auth = {
    session() { try { return JSON.parse(sessionStorage.getItem('hmis.session') || 'null'); } catch { return null; } },
    /** facilityId: the location chosen on the sign-in page (optional). It is remembered in this browser for next time. */
    async signIn(username, password, facilityId) {
      const s = await api.post('/api/auth/login', { username, password, facilityId: facilityId || null });
      if (s && s.user && s.user.facilityId) store.set('hmis.lastUnit', s.user.facilityId);
      sessionStorage.setItem('hmis.session', JSON.stringify(s));
      sessionStorage.removeItem('hmis.units');
      store.set('hmis.sideCollapsed', true);   // every sign-in starts with the side menu collapsed (change 113); the button opens it
      return s;
    },
    signOut(expired) {
      // the user log (change 076): a sign-out is recorded; an expired sign-in has no valid token to send
      const s0 = auth.session();
      if (!expired && s0 && s0.token && !config.offline) {
        try { fetch(config.apiBase.replace(/\/$/, '') + '/api/auth/logout', { method: 'POST', keepalive: true, headers: { 'Content-Type': 'application/json', Authorization: 'Bearer ' + s0.token }, body: '{}' }).catch(() => {}); } catch { /* best effort */ }
      }
      sessionStorage.removeItem('hmis.session');
      sessionStorage.removeItem('hmis.units');
      if (channel && !expired) channel.postMessage({ type: 'signout' });
      location.href = root() + 'login.html' + (expired ? '?expired=1&next=' + encodeURIComponent(relFromRoot()) : '');
    },
    require() {
      let s = auth.session();
      if (s && s.user.mustChangePassword) { sessionStorage.removeItem('hmis.session'); s = null; }
      if (!s) {
        // A new tab: borrow the sign-in from an open HMIS tab, else go to the sign-in page.
        document.documentElement.style.visibility = 'hidden';
        borrowSession().then((ok) => {
          if (ok) location.reload();
          else location.replace(root() + 'login.html?next=' + encodeURIComponent(relFromRoot()));
        });
        return null;
      }
      return s;
    },
    hasRole(r) { const s = auth.session(); return !!(s && s.user.roles && (s.user.roles.includes(r) || s.user.roles.includes('ADMIN'))); },
    /** True when the signed-in user's role has this permission code (ADMIN has all). */
    can(perm) { const s = auth.session(); return !!(s && ((s.user.roles || []).includes('ADMIN') || (s.user.permissions || []).includes(perm))); },
    /** What the user may do on this page, from Roles and permissions (change 057): a Set of 'V', 'C', 'M', or null when not set
     *  (Administrator, a role saved on the older screen, or a page that is not in the menu). The server still checks every request. */
    pageLevels() {
      const s = auth.session(), u = (s && s.user) || {};
      if ((u.roles || []).includes('ADMIN') || u.menuByPermissions !== false || !u.levels || !window.HMIS_MENU) return null;
      const rootPath = new URL(root(), location.href).pathname, here = location.pathname.startsWith(rootPath) ? location.pathname.slice(rootPath.length) : '';
      const out = new Set(); let found = false;
      window.HMIS_MENU.modules.forEach((m) => m.groups.forEach((g) => g.screens.forEach((sc) => {
        if (!sc.href || sc.href.split(/[?#]/)[0] !== here) return;
        found = true;
        const lv = u.levels[window.HMIS_MENU.screenKey(m, sc)];
        if (lv) [...lv].forEach((l) => out.add(l));
      })));
      return found ? out : null;
    }
  };
  /* ------------------------------------------------------------------ the application: Sanjeevani */
  // The application's own name and logo (the top bar, sign-in page, browser tab). The hospital's names and logos stay on
  // printed documents (bills, prescriptions, reports, cards) and the patients' queue screens.
  const APP = {
    name: 'Sanjeevani',
    tagline: 'Hospital Information System',
    /** The logo: the Sanjeevani herb glowing on a mountain peak (sanjeevani: the life-giving herb). */
    logo(size) {
      return `<svg class="app-logo" ${size ? `width="${size}" height="${size}"` : ''} viewBox="0 0 64 64" xmlns="http://www.w3.org/2000/svg" role="img" aria-label="Sanjeevani">
        <defs><linearGradient id="sanjeevani-g" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#14a38b"/><stop offset="1" stop-color="#0b5d63"/></linearGradient></defs>
        <rect width="64" height="64" rx="16" fill="url(#sanjeevani-g)"/>
        <g transform="translate(6 4) scale(0.52)"><circle cx="40" cy="36" r="17" fill="#f5b83d" opacity=".35"/><path d="M8 88 L40 46 L53 62 L63 50 L92 88 Z" fill="#fff"/>
        <path d="M53 62 L63 50 L92 88 L72 88 Z" fill="#bfe6dc"/><path d="M40 47 C31 41 29 30 31 21 C40 25 43 36 40 47 Z" fill="#8fe3c4"/>
        <path d="M40 47 C49 41 53 32 53 23 C44 26 40 36 40 47 Z" fill="#c9f2e3"/></g></svg>`;
    },
    favicon() { return 'data:image/svg+xml,' + encodeURIComponent(APP.logo().replace('role="img" aria-label="Sanjeevani"', '')); },
  };
  (function tabIdentity() {
    let link = document.querySelector('link[rel="icon"]');
    if (!link) { link = document.createElement('link'); link.rel = 'icon'; document.head.appendChild(link); }
    link.type = 'image/svg+xml'; link.href = APP.favicon();
    // Pages name the tab "<screen> · HMIS" or "<screen> · <hospital short name>": the application's name is used instead.
    const fix = () => {
      const t = document.title, ends = [' · HMIS', ' · ' + config.hospitalShort, ' · ' + ((store.get('hmis.brand', null) || {}).shortName || '')];
      const e = ends.find((x) => x.length > 3 && t.endsWith(x));
      if (e) document.title = t.slice(0, -e.length) + ' · ' + APP.name;
    };
    fix();
    let el = document.querySelector('title');
    if (!el) { el = document.createElement('title'); document.head.appendChild(el); }
    new MutationObserver(fix).observe(el, { childList: true, characterData: true, subtree: true });
  })();

  /* ------------------------------------------------------------------ organisation, unit and logo */
  // The organisation's names and logos (GET /api/org/branding, no sign-in needed) are kept in this browser so each page
  // draws them at once; the units the user can work in (GET /api/org/my-units) are kept for this sign-in only.
  const brand = {
    org() { return store.get('hmis.brand', null); },
    units() { try { return JSON.parse(sessionStorage.getItem('hmis.units') || 'null'); } catch { return null; } },
    /** The unit / location the user is signed in to, with its address and licence numbers (for prints). */
    unit() { const u = brand.units(); return (u && (u.find((x) => x.current) || u[0])) || null; },
    /** The current unit's own logo, else the organisation's (data URL), or null. */
    logo() { const u = brand.unit(), o = brand.org(); return (u && u.logo) || (o && o.logo) || null; },
    mark() { const o = brand.org(); return (o && o.mark) || null; },
    displayName() { const o = brand.org(); return (o && o.displayName) || config.hospitalShort; },
    /** Titles and prints use the organisation's short name and the current unit's full name. */
    apply() {
      const o = brand.org(), u = brand.unit();
      if (o && o.shortName) config.hospitalShort = o.shortName;
      if (u && u.name) config.hospitalName = u.name;
    },
    offlineData() {
      const m = store.get('hmis.mock.org', null);
      const fileName = (window.HMIS_CONFIG && window.HMIS_CONFIG.hospitalName) || defaults.hospitalName;
      const fileShort = (window.HMIS_CONFIG && window.HMIS_CONFIG.hospitalShort) || defaults.hospitalShort;
      const org = m && m.org ? m.org : { displayName: fileName, shortName: fileShort, legalName: fileName };
      const units = m && m.units ? m.units : [{ id: 1, code: fileShort, name: fileName, shortName: fileShort, active: true }];
      return { m, org, units };
    },
    async refresh() {
      let o = null;
      try {
        if (config.offline) {
          const { org, units: ou } = brand.offlineData();
          o = { units: ou.filter((u) => u.active !== false).map((u) => ({ id: u.id, name: u.name, shortName: u.shortName || null, city: u.city || null, unitType: u.unitType || null })),
            displayName: org.displayName, shortName: org.shortName, legalName: org.legalName, tagline: org.tagline || null,
            printFooter: org.printFooter || null, logoVersion: org.logoVersion || 0, logo: org.logo || null, mark: org.mark || null };
        } else o = await api.get('/api/org/branding');
      } catch { o = null; }   // e.g. before database change 022: keep what this browser has
      if (o) store.set('hmis.brand', o);
      const s = auth.session();
      if (s && !s.user.mustChangePassword) {
        try {
          let units;
          if (config.offline) {
            const { m, units: all } = brand.offlineData();
            const mine = m && m.userUnits && m.userUnits[s.user.username];
            const cur = s.user.facilityId || 1;
            units = all.filter((u) => u.active !== false && (!mine || mine.ids.includes(u.id))).map((u) => Object.assign({}, u, { current: u.id === cur }));
          } else units = await api.get('/api/org/my-units');
          sessionStorage.setItem('hmis.units', JSON.stringify(units));
        } catch { /* the API may not have this yet */ }
      }
      brand.apply();
      brand.paint();
      return o;
    },
    /** Puts the logo, names and unit picker into the top bar, and the mark into the browser tab. */
    paint() {
      brand.paintNotice();
      const bar = document.querySelector('.topbar');
      if (!bar) return;
      const u = brand.unit();
      const bn = $('.brand-name', bar);
      const o = brand.org();
      if (bn) bn.textContent = APP.name;
      const sel = $('.facility-select', bar);
      const list = brand.units() || [];
      if (sel) {
        sel.hidden = list.length < 2;
        sel.innerHTML = list.map((x) => `<option value="${x.id}" ${x.current ? 'selected' : ''}>${esc(x.shortName || x.name)}</option>`).join('');
      }
      const one = $('.unit-one', bar);
      if (one) { one.hidden = list.length >= 2; one.textContent = (u && (u.shortName || u.name)) || config.hospitalShort; }
      const chip = $('.unit-chip', bar);
      if (chip) chip.hidden = list.length < 2;   // one location: nothing to choose, so no location name in the bar
      if (chip) chip.title = 'Location you are working in: ' + ((u && u.name) || config.hospitalName) + (list.length >= 2 ? ' (choose to switch)' : '');
    },
    /** The server's notice (setting Demo:Notice, e.g. "demo server: test data only"), as a small strip on every page. */
    paintNotice() {
      if (!document.body) return;
      const o = brand.org();
      let n = document.getElementById('hmis-notice');
      if (o && o.notice) {
        if (!n) { n = document.createElement('div'); n.id = 'hmis-notice'; n.className = 'site-notice'; n.setAttribute('role', 'status'); document.body.appendChild(n); }
        n.textContent = o.notice;
      } else if (n) n.remove();
    },
    /** Switches the signed-in user to another unit (a new token), then opens the home page of that unit. */
    async switchTo(id) {
      const s = await api.post('/api/auth/switch-unit', { facilityId: id });
      sessionStorage.setItem('hmis.session', JSON.stringify(s));
      sessionStorage.removeItem('hmis.units');
      location.href = root() + 'index.html';
    },
    /**
     * The top of a printed page: logo, unit name, address, registration numbers.
     * opts: { sub: 'Department of ...', right: '<b>LAB REPORT</b>' (HTML), lab: true (adds NABL), pharmacy: true (adds drug licence), logoHeight: mm }
     */
    printHeader(opts) {
      const o = opts || {}, u = brand.unit() || {};
      const logo = brand.logo();
      const addr = [u.addressLine, u.city, u.pin].filter(Boolean).join(', ');
      const contact = [u.phone ? 'Ph ' + u.phone : '', u.email, u.website].filter(Boolean).join(' · ');
      const regs = [u.gstin ? 'GSTIN ' + u.gstin : '', u.licenceNumber ? 'Reg. no. ' + u.licenceNumber : '', u.nabhNo ? 'NABH ' + u.nabhNo : '',
        o.lab && u.nablNo ? 'NABL ' + u.nablNo : '', o.pharmacy && u.drugLicenceNo ? 'DL ' + u.drugLicenceNo : ''].filter(Boolean).join(' · ');
      return `<div class="brand-hd" style="display:flex;align-items:center;gap:4mm;border-bottom:1.5px solid #000;padding-bottom:2mm;margin-bottom:2mm;text-align:left">
        ${logo ? `<img src="${esc(logo)}" alt="" style="height:${o.logoHeight || 14}mm;width:auto;max-width:60mm;object-fit:contain;flex:none">` : ''}
        <div style="flex:1;min-width:0">
          <div style="font-size:13pt;font-weight:700;line-height:1.2">${esc(u.name || config.hospitalName)}</div>
          ${u.printLine ? `<div style="font-size:8pt;font-style:italic">${esc(u.printLine)}</div>` : ''}
          ${addr || contact ? `<div style="font-size:8pt">${esc([addr, contact].filter(Boolean).join(' · '))}</div>` : ''}
          ${regs ? `<div style="font-size:8pt">${esc(regs)}</div>` : ''}
          ${o.sub ? `<div style="font-size:9pt;font-weight:600;margin-top:1mm">${esc(o.sub)}</div>` : ''}
        </div>
        ${o.right ? `<div style="text-align:right;flex:none">${o.right}</div>` : ''}
      </div>`;
    },
    /** Runs fn once every picture in a print document has loaded, so the logo is on the printed page. */
    afterImages(doc, fn) {
      const imgs = Array.from((doc && doc.images) || []);
      Promise.all(imgs.map((i) => (i.complete ? null : new Promise((r) => { i.onload = r; i.onerror = r; }))))
        .then(() => setTimeout(fn, 40));
    },
    /** The organisation's last line for printed pages (may be empty). */
    printFooter() { const o = brand.org(); return (o && o.printFooter) || ''; }
  };

  function relFromRoot() {
    const depth = (root().match(/\.\.\//g) || []).length;
    const segs = location.pathname.split('/');
    return segs.slice(segs.length - 1 - depth).join('/') + location.search;
  }

  /* ------------------------------------------------------------------ icons */
  const ICON_PATHS = {
    menu: '<path d="M3 6h18M3 12h18M3 18h18"/>',
    search: '<circle cx="11" cy="11" r="7"/><path d="m20 20-3.5-3.5"/>',
    chev: '<path d="m9 6 6 6-6 6"/>',
    back: '<path d="M19 12H5M11 18l-6-6 6-6"/>',
    home: '<path d="M3 11 12 4l9 7"/><path d="M5 10v10h14V10"/>',
    close: '<path d="M6 6l12 12M18 6 6 18"/>',
    plus: '<path d="M12 5v14M5 12h14"/>',
    print: '<path d="M7 9V3h10v6"/><rect x="3" y="9" width="18" height="8" rx="2"/><path d="M7 14h10v7H7z"/>',
    warn: '<path d="M12 3 2 21h20L12 3z"/><path d="M12 10v5M12 18v.01"/>',
    check: '<path d="m5 12 5 5 9-10"/>',
    info: '<circle cx="12" cy="12" r="9"/><path d="M12 11v6M12 7.5v.01"/>',
    camera: '<path d="M4 8h3l2-3h6l2 3h3v11H4z"/><circle cx="12" cy="13" r="3.5"/>',
    upload: '<path d="M12 16V4M7 9l5-5 5 5"/><path d="M4 16v4h16v-4"/>',
    trash: '<path d="M4 7h16M9 7V4h6v3M6 7l1 13h10l1-13"/>',
    edit: '<path d="M4 20h4L19 9l-4-4L4 16z"/>',
    desk: '<rect x="3" y="10" width="18" height="4" rx="1"/><path d="M5 14v6M19 14v6"/><circle cx="12" cy="5" r="2.5"/>',
    queue: '<rect x="3" y="4" width="18" height="12" rx="2"/><path d="M8 20h8M7 10h3M13 10h4"/>',
    plan: '<path d="M12 21s-7-4.5-7-11a4 4 0 0 1 7-2.6A4 4 0 0 1 19 10c0 6.5-7 11-7 11z"/>',
    steth: '<path d="M6 3v6a4 4 0 0 0 8 0V3"/><path d="M10 13v3a4 4 0 0 0 8 0v-2"/><circle cx="18" cy="12" r="2"/>',
    nurse: '<circle cx="12" cy="8" r="4"/><path d="M4 21c1-4 4-6 8-6s7 2 8 6"/><path d="M12 6v4M10 8h4"/>',
    er: '<rect x="3" y="7" width="18" height="12" rx="2"/><path d="M12 10v6M9 13h6M8 7V5h8v2"/>',
    icu: '<path d="M3 12h4l2-5 4 10 2-5h6"/>',
    ot: '<circle cx="12" cy="7" r="3"/><path d="M5 21v-3a7 7 0 0 1 14 0v3"/><path d="M3 21h18"/>',
    daycare: '<circle cx="12" cy="12" r="8"/><path d="M12 8v4l3 2"/>',
    bed: '<path d="M3 18V7M3 14h18v4M21 14v-3a3 3 0 0 0-3-3h-7v6"/><circle cx="7" cy="11" r="2"/>',
    diet: '<path d="M7 3v8a2 2 0 0 0 4 0V3M9 11v10"/><path d="M16 3c-2 2-2 6 0 8v10"/>',
    broom: '<path d="M14 3 9 13"/><path d="M5 13h8l2 8H3z"/>',
    tube: '<path d="M9 3h6M10 3v14a2 2 0 0 0 4 0V3"/><path d="M10 11h4"/>',
    lab: '<path d="M9 3h6M10 3v6L4 19a1.5 1.5 0 0 0 1.3 2h13.4A1.5 1.5 0 0 0 20 19l-6-10V3"/><path d="M7 15h10"/>',
    scan: '<rect x="3" y="4" width="18" height="16" rx="2"/><circle cx="12" cy="12" r="4"/><path d="M12 8v8"/>',
    blood: '<path d="M12 3s6 7 6 11a6 6 0 0 1-12 0c0-4 6-11 6-11z"/>',
    bill: '<path d="M6 3h12v18l-3-2-3 2-3-2-3 2z"/><path d="M9 8h6M9 12h6"/>',
    claim: '<path d="M12 3 4 6v6c0 5 3.5 8 8 9 4.5-1 8-4 8-9V6z"/><path d="m9 12 2 2 4-4"/>',
    payout: '<circle cx="12" cy="12" r="9"/><path d="M9 8h6M9 11h6M11 8c3 0 3 3 0 3l4 5"/>',
    pill: '<rect x="3" y="9" width="18" height="6" rx="3" transform="rotate(-45 12 12)"/><path d="m9.5 9.5 5 5"/>',
    box: '<path d="M3 7l9-4 9 4v10l-9 4-9-4z"/><path d="M3 7l9 4 9-4M12 11v10"/>',
    steam: '<rect x="4" y="9" width="16" height="11" rx="2"/><path d="M8 3c1 1.5-1 2.5 0 4M12 3c1 1.5-1 2.5 0 4M16 3c1 1.5-1 2.5 0 4"/>',
    wrench: '<path d="M14 6a4 4 0 0 0 5 5l-9 9a2 2 0 0 1-3-3z"/>',
    folder: '<path d="M3 6h6l2 2h10v11H3z"/>',
    shield: '<path d="M12 3 4 6v6c0 5 3.5 8 8 9 4.5-1 8-4 8-9V6z"/>',
    chart: '<path d="M4 20V10M10 20V4M16 20v-7M22 20H2"/>',
    gear: '<circle cx="12" cy="12" r="3"/><path d="M12 2v3M12 19v3M2 12h3M19 12h3M4.9 4.9l2.1 2.1M17 17l2.1 2.1M4.9 19.1 7 17M17 7l2.1-2.1"/>',
    clock: '<circle cx="12" cy="12" r="9"/><path d="M12 7v5l3 2"/>',
    sheet: '<rect x="4" y="3" width="16" height="18" rx="2"/><path d="M4 9h16M4 15h16M10 3v18"/>',
    studio: '<rect x="3" y="3" width="18" height="18" rx="2"/><path d="M3 9h18M9 9v12"/>',
    clip: '<rect x="5" y="4" width="14" height="17" rx="2"/><path d="M9 4V3h6v1M9 10h6M9 14h6M9 18h3"/>',
    layers: '<path d="m12 3 9 5-9 5-9-5z"/><path d="m3 13 9 5 9-5"/>',
    megaphone: '<path d="M3 10v4a1 1 0 0 0 1 1h2l5 4V5L6 9H4a1 1 0 0 0-1 1z"/><path d="M15 8.5a5 5 0 0 1 0 7M18 6a8.5 8.5 0 0 1 0 12"/>',
    users: '<circle cx="9" cy="8" r="3.5"/><path d="M2 20c.8-3.5 3.6-5.5 7-5.5s6.2 2 7 5.5"/><path d="M16 4.5a3.5 3.5 0 0 1 0 7M18 14.8c2 .8 3.4 2.6 4 5.2"/>',
    star: '<path d="m12 3 2.8 5.8 6.2.9-4.5 4.4 1.1 6.2L12 17.4 6.4 20.3l1.1-6.2L3 9.7l6.2-.9z"/>',
    logo: '<path d="M10 3h4v7h7v4h-7v7h-4v-7H3v-4h7z"/>',
    mapPin: '<path d="M12 21s-7-6.2-7-11.5a7 7 0 0 1 14 0C19 14.8 12 21 12 21z"/><circle cx="12" cy="9.5" r="2.5"/>',
    eye: '<path d="M2 12s3.6-7 10-7 10 7 10 7-3.6 7-10 7S2 12 2 12z"/><circle cx="12" cy="12" r="3"/>',
    eyeOff: '<path d="M3 3l18 18"/><path d="M10.6 5.1A10 10 0 0 1 12 5c6.4 0 10 7 10 7a17 17 0 0 1-3.2 4.1M6.6 6.6C3.7 8.4 2 12 2 12s3.6 7 10 7a9.6 9.6 0 0 0 5.4-1.6"/><path d="M9.9 9.9a3 3 0 0 0 4.2 4.2"/>',
    lock: '<rect x="4" y="10" width="16" height="11" rx="2"/><path d="M8 10V7a4 4 0 0 1 8 0v3"/>',
    user: '<circle cx="12" cy="8" r="4"/><path d="M4 21c1.2-4 4.4-6 8-6s6.8 2 8 6"/>',
    palette: '<path d="M12 3a9 9 0 1 0 0 18c1.1 0 1.6-.8 1.6-1.6 0-.5-.2-.9-.5-1.3-.3-.4-.5-.8-.5-1.3 0-.9.7-1.6 1.6-1.6H16a5 5 0 0 0 5-5c0-4-4-7.2-9-7.2z"/><circle cx="7.5" cy="11" r="1.1"/><circle cx="10" cy="7.3" r="1.1"/><circle cx="14.6" cy="7.3" r="1.1"/>'
  };
  const icon = (name, cls) => `<svg class="${cls || ''}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${ICON_PATHS[name] || ''}</svg>`;

  /* ------------------------------------------------------------------ UI helpers */
  const ui = {
    toast(msg, kind) {
      let box = $('.toasts');
      if (!box) { box = document.createElement('div'); box.className = 'toasts'; box.setAttribute('role', 'status'); document.body.appendChild(box); }
      const t = document.createElement('div');
      t.className = 'toast' + (kind === 'error' ? ' error' : '');
      t.textContent = msg;
      box.appendChild(t);
      setTimeout(() => t.remove(), kind === 'error' ? 6000 : 3500);
    },
    /** Simple modal. Returns the dialog element; resolves `result` promise with the clicked button's value. */
    dialog({ title, body, buttons = [{ label: 'Close', value: 'close' }], wide }) {
      const d = document.createElement('dialog');
      d.className = 'modal';
      if (wide) d.style.width = 'min(980px, calc(100vw - 32px))';
      d.innerHTML = `<div class="modal-head"><h2>${esc(title)}</h2><button type="button" class="btn btn-ghost btn-sm close" data-v="close" aria-label="Close">${icon('close')}</button></div>
        <div class="modal-body"></div>
        <div class="modal-foot">${buttons.map((b) => `<button type="button" class="btn ${b.primary ? 'btn-primary' : ''} ${b.danger ? 'btn-danger' : ''}" data-v="${esc(b.value)}">${esc(b.label)}</button>`).join('')}</div>`;
      const bodyEl = $('.modal-body', d);
      if (typeof body === 'string') bodyEl.innerHTML = body; else if (body) bodyEl.appendChild(body);
      document.body.appendChild(d);
      d.result = new Promise((resolve) => {
        d.addEventListener('click', (e) => {
          const b = e.target.closest('[data-v]');
          if (!b || b.disabled) return;
          const v = b.dataset.v;
          const r = d.beforeClose ? d.beforeClose(v) : true;
          // beforeClose may return a promise (e.g. it saves first): the dialog closes when it resolves to anything but false.
          if (r && typeof r.then === 'function') {
            b.disabled = true;
            r.then((ok) => { b.disabled = false; if (ok !== false) d.close(v); }, () => { b.disabled = false; });
            return;
          }
          if (r === false) return;
          d.close(v);
        });
        d.addEventListener('close', () => { resolve(d.returnValue || 'close'); d.remove(); });
      });
      d.showModal();
      return d;
    },
    async confirm(title, message, okLabel = 'Continue', danger) {
      const d = ui.dialog({ title, body: `<p style="margin:0">${esc(message)}</p>`, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: okLabel, value: 'ok', primary: !danger, danger }] });
      return (await d.result) === 'ok';
    },
    fillSelect(sel, items, { placeholder = 'Select', value, valueKey = 'code', labelKey = 'name' } = {}) {
      const cur = value !== undefined ? value : sel.value;
      sel.innerHTML = (placeholder !== null ? `<option value="">${esc(placeholder)}</option>` : '') +
        items.map((x) => `<option value="${esc(x[valueKey])}">${esc(x[labelKey])}</option>`).join('');
      if (cur != null) sel.value = cur;
    }
  };

  /* ------------------------------------------------------------------ shell */
  /*
   * Studio menu changes (modules and entries added in Menu builder, built-in screens hidden there).
   * Kept for the browser tab in sessionStorage and merged over modules.js, so drawing stays instant.
   * Offline test mode reads them straight from the offline store.
   */
  const menuOverlay = {
    KEY: 'hmis.fxmenu',
    /** Builds the overlay from the offline store (same shape as GET /api/fx/menu). */
    fromStore(db) {
      const forms = db.forms || [];
      return {
        modules: (db.modules || []).filter((m) => m.active).map(({ code, name, domain, icon, summary, sort }) => ({ code, name, domain, icon, summary, sort })),
        items: (db.items || []).filter((i) => i.active).map((i) => {
          let href = i.url;
          if (i.targetType === 'FORM') { const f = forms.find((x) => x.id === i.formId); href = f && f.active && f.publishedVersion > 0 ? 'framework/form.html?f=' + f.code : null; }
          if (i.targetType === 'REPORT') { const r = (db.reports || []).find((x) => x.id === i.reportId); href = r && r.active ? 'framework/report.html?r=' + r.code : null; }
          return { module: i.module, group: i.group, name: i.name, href, roles: i.roles || [], sort: i.sort };
        }).filter((i) => i.href),
        hidden: (db.hidden || []).map(({ module, screen }) => ({ module, screen: screen || '' }))
      };
    },
    get() {
      if (config.offline) { const db = store.get('hmis.mock.fx', null); return db ? menuOverlay.fromStore(db) : null; }
      try { return JSON.parse(sessionStorage.getItem(menuOverlay.KEY) || 'null'); } catch { return null; }
    },
    /** Fetches the latest menu changes. Resolves true when they differ from the copy in hand. */
    async refresh() {
      if (config.offline || !auth.session()) return false;
      try {
        const s = JSON.stringify(await api.get('/api/fx/menu'));
        if (s === sessionStorage.getItem(menuOverlay.KEY)) return false;
        sessionStorage.setItem(menuOverlay.KEY, s);
        return true;
      } catch { return false; }
    }
  };
  let mergedMenu = null, mergedFrom = null;
  /** modules.js with the Studio changes applied, for the signed-in user's roles. */
  /** The built-in menu cut down to what the signed-in user may open: planned screens never show, and a built screen shows
   *  when one of their roles has it ticked (Roles and permissions) and they hold a permission it needs (screenPerms).
   *  For a role whose screens were never saved, the older permission rule decides (HMIS_MENU.byPermissions). */
  function permittedBase() {
    const raw = window.HMIS_MENU;
    const map = raw.screenPerms || {};
    const s = auth.session();
    const u = (s && s.user) || {};
    const admin = (u.roles || []).includes('ADMIN');
    const ticked = new Set(u.screens || []);
    const byPerms = u.menuByPermissions !== false;   // sessions from before change 053 have no flag
    const can = (p) => auth.can(p);
    const modules = raw.modules.map((m) => {
      const legacy = !admin && byPerms ? raw.byPermissions(m, can) : null;
      const ok = (sc) => {
        if (!sc.href) return false;
        if (admin) return true;
        const k = raw.screenKey(m, sc);
        if (!(ticked.has(k) || (legacy && legacy.has(k)))) return false;
        const need = raw.needOf(sc.href);
        return !need || !need.length || need.some(can);
      };
      return Object.assign({}, m, {
        groups: m.groups.map((g) => Object.assign({}, g, { screens: g.screens.filter(ok) })).filter((g) => g.screens.length)
      });
    }).filter((m) => m.groups.length);
    return { domains: raw.domains, modules, screenPerms: map };
  }
  function menu() {
    const ov = menuOverlay.get();
    const s = auth.session();
    const roles = (s && s.user.roles) || [];
    const sig = JSON.stringify(ov) + '|' + roles.join(',') + '|' + ((s && s.user.permissions) || []).join(',') + '|' + ((s && s.user.screens) || []).join(',') + '|' + (s && s.user.menuByPermissions);
    if (mergedMenu && mergedFrom === sig) return mergedMenu;
    const base = permittedBase();
    if (!ov) { mergedMenu = base; mergedFrom = sig; return base; }
    const allowed = (r) => !r || !r.length || roles.includes('ADMIN') || r.some((x) => roles.includes(x));
    const hide = new Set((ov.hidden || []).map((h) => h.module + '|' + (h.screen || '')));
    const modules = base.modules.filter((m) => !hide.has(m.id + '|')).map((m) => Object.assign({}, m, {
      groups: m.groups.map((g) => Object.assign({}, g, { screens: g.screens.filter((x) => !hide.has(m.id + '|' + x.name)) })).filter((g) => g.screens.length)
    }));
    (ov.modules || []).slice().sort((a, b) => (a.sort || 0) - (b.sort || 0)).forEach((cm) => {
      modules.push({ id: cm.code, name: cm.name, domain: cm.domain, icon: cm.icon || 'folder', summary: cm.summary || cm.name, phase: '', custom: true, groups: [] });
    });
    (ov.items || []).filter((i) => allowed(i.roles)).slice().sort((a, b) => (a.sort || 0) - (b.sort || 0)).forEach((it) => {
      const m = modules.find((x) => x.id === it.module);
      if (!m) return;
      let g = m.groups.find((x) => x.name === it.group);
      if (!g) { g = { name: it.group, screens: [] }; m.groups.push(g); }
      g.screens.push({ name: it.name, href: it.href, phase: null, custom: true });
    });
    mergedMenu = { domains: base.domains, modules: modules.filter((m) => !m.custom || m.groups.length) };
    mergedFrom = sig;
    return mergedMenu;
  }
  const isExternal = (href) => /^https:\/\//i.test(href || '');
  const domainOf = (mod) => menu().domains.find((d) => d.id === mod.domain);

  const shell = {
    /**
     * Draw the frame around the current page.
     * Page markup: <body data-root="../" data-module="front-office" data-screen="Register patient" data-title="Register patient">
     *              <main id="page"> ...page head + body... </main>
     */
    render() {
      const session = auth.require();
      if (!session) return null;
      const body = document.body;
      const modId = shell.moduleId();
      const mod = menu().modules.find((m) => m.id === modId);
      const dom = mod ? domainOf(mod) : null;
      const page = $('#page');
      // ?embed=1 inside another screen (change 094: OP bill inside registration): no top bar or menu.
      if (new URLSearchParams(location.search).get('embed') === '1' && window.parent !== window) {
        body.classList.add('embedded');
        if (body.dataset.title) document.title = body.dataset.title + ' · ' + APP.name;
        const lv0 = auth.pageLevels();
        if (lv0) { body.classList.toggle('acc-no-create', !lv0.has('C')); body.classList.toggle('acc-no-modify', !lv0.has('M')); body.classList.toggle('acc-view-only', !lv0.has('C') && !lv0.has('M')); }
        brand.paint();
        return { session, module: mod, domain: dom };
      }
      const app = document.createElement('div');
      // <body data-side="collapsed"> starts the page with the menu collapsed (busy screens such as the consultation).
      app.className = 'app' + (body.dataset.side === 'collapsed' || store.get('hmis.sideCollapsed', true) ? ' side-collapsed' : '');
      app.innerHTML = shell.topbarHtml(session) + '<nav class="sidenav" aria-label="Modules"></nav><div class="main"></div>';
      body.insertBefore(app, page);
      const main = $('.main', app);
      if (dom) main.style.setProperty('--zone', dom.color);
      main.insertAdjacentHTML('afterbegin', '<div class="zone-strip"></div>');
      main.appendChild(page);
      if (dom) {
        const crumbs = $('.crumbs', page);
        if (crumbs) crumbs.innerHTML = `<a href="${root()}index.html">Home</a><span aria-hidden="true">/</span><a class="zone-name" href="${root()}index.html?module=${mod.id}">${esc(mod.name)}</a>`;
      }
      if (body.dataset.title) document.title = body.dataset.title + ' · ' + APP.name;
      // Look-only or no-create access on this screen: the "New" button goes (the server refuses the save anyway).
      const lv = auth.pageLevels();
      if (lv) { body.classList.toggle('acc-no-create', !lv.has('C')); body.classList.toggle('acc-no-modify', !lv.has('M')); body.classList.toggle('acc-view-only', !lv.has('C') && !lv.has('M')); }
      shell.addNav($('.page-head', page), mod);
      shell.renderNav($('.sidenav', app), modId);
      shell.wireTopbar(app);
      brand.paint();
      brand.refresh();   // newer logo, names and units from the server
      // Pick up menu changes made in Menu builder since this tab last looked.
      menuOverlay.refresh().then((changed) => { if (changed) shell.redrawNav(); });
      return { session, module: mod, domain: dom };
    },

    /** The module this page belongs to. A screen listed under more than one module (e.g. the item master under
        Masters, Stores and Purchase, and Pharmacy) is opened with ?m=<module id> so the menu and breadcrumb follow the way in. */
    moduleId() {
      const m = new URLSearchParams(location.search).get('m');
      if (m && window.HMIS_MENU && window.HMIS_MENU.modules.some((x) => x.id === m)) return m;
      return document.body.dataset.module || '';
    },

    /** Draws the side menu again (after Menu builder changes it). */
    redrawNav() {
      const old = $('.app .sidenav');
      if (!old) return;
      const nav = document.createElement('nav');
      nav.className = 'sidenav'; nav.setAttribute('aria-label', 'Modules');
      old.replaceWith(nav);
      shell.renderNav(nav, shell.moduleId());
    },

    /** Pages with unsaved work set this to a function returning true; Back and Close then ask first. */
    isDirty: null,

    /**
     * Adds Back (to the previous screen) and Close (to the module's screen list) to a page header.
     * Back goes to the module's list when there is no previous HMIS screen (e.g. a page opened in a new tab).
     */
    addNav(head, mod) {
      if (!head || head.dataset.nav) return;
      head.dataset.nav = '1';
      const home = root() + 'index.html' + (mod ? '?module=' + mod.id : '');
      const here = location.pathname + location.search;
      const isLanding = /index\.html$/.test(location.pathname) || location.pathname.endsWith('/');
      const leave = async (go) => {
        if (shell.isDirty && shell.isDirty() && !(await ui.confirm('Unsaved changes', 'Leave this screen without saving the changes?', 'Leave without saving'))) return;
        shell.isDirty = null;
        go();
      };
      const back = document.createElement('button');
      back.type = 'button';
      back.className = 'btn btn-ghost btn-sm head-back';
      back.title = 'Back to the previous screen (Alt+←)';
      back.innerHTML = icon('back') + '<span>Back</span>';
      back.addEventListener('click', () => leave(() => {
        if (isLanding) { location.href = root() + 'index.html'; return; }   // a module's screen list always goes back to Home
        let fromHmis = false;
        try { fromHmis = !!document.referrer && new URL(document.referrer).origin === location.origin && new URL(document.referrer).pathname + new URL(document.referrer).search !== here; } catch { /* no referrer */ }
        if (fromHmis && history.length > 1) history.back();
        else location.href = isLanding ? root() + 'index.html' : home;
      }));
      head.insertBefore(back, head.firstChild);
      if (isLanding) return;   // a module's screen list: Back is enough
      let actions = $('.page-actions', head);
      if (!actions) { actions = document.createElement('div'); actions.className = 'page-actions'; head.appendChild(actions); }
      const close = document.createElement('button');
      close.type = 'button';
      close.className = 'btn btn-ghost btn-sm head-close';
      close.title = 'Close this screen' + (mod ? ' and go to ' + mod.name : '');
      close.setAttribute('aria-label', 'Close this screen');
      close.innerHTML = icon('close');
      close.addEventListener('click', () => leave(() => { location.href = home; }));
      actions.appendChild(close);
    },

    topbarHtml(s) {
      const initials = (s.user.displayName || s.user.username || '?').split(/\s+/).map((w) => w[0]).join('').slice(0, 2).toUpperCase();
      return `<header class="topbar">
        <button class="menu-toggle" type="button" aria-label="Show or hide the menu" title="Show or hide the menu">${icon('menu')}</button>
        <a class="brand" href="${root()}index.html" title="${esc(APP.name)} · Home"><span class="brand-mark brand-app">${APP.logo()}</span><span class="brand-name">${esc(APP.name)}<span class="brand-sub">${esc(((brand.org() || {}).shortName) || config.hospitalShort)}</span></span></a>
        <div class="global-search" role="search">
          <label class="visually-hidden" for="gsearch">Find a patient</label>
          <input id="gsearch" type="search" autocomplete="off" placeholder="Find patient by UHID, mobile or name  (press /)" aria-controls="gsearch-results" />
          ${icon('search', 'icon')}
          <div class="search-results" id="gsearch-results" hidden></div>
        </div>
        <button class="screen-btn" type="button" title="Go to any screen (Ctrl+K)" aria-label="Go to any screen">${icon('menu')}<span>Screens</span><kbd>Ctrl K</kbd></button>
        <div class="topbar-right">
          ${shell.canOpen('analytics.html') || shell.canOpen('framework/dashboard.html') || auth.can('fx.dashboards.design') ? `<a class="screen-btn analytics-btn" href="${root()}analytics.html" title="All dashboards">${icon('chart')}<span>Analytics</span></a>` : ''}
          ${shell.canOpen('maint/complaints.html') ? `<button class="screen-btn raise-btn" type="button" title="Report something not working or ask for a service: equipment, IT, electrical, plumbing, furniture, vehicles">${icon('wrench')}<span>Raise complaint</span></button>` : ''}
          ${config.offline ? '<span class="mode-badge" title="No server is configured. Data stays in this browser only.">Offline test mode</span>' : ''}
          <label class="unit-chip" title="Location you are working in">${icon('mapPin')}<span class="unit-one"></span><select class="facility-select" aria-label="Location you are working in" hidden></select></label>
          <button class="theme-btn" type="button" aria-haspopup="menu" aria-expanded="false" aria-label="Colour theme" title="Colour theme">${icon('palette')}</button>
          <div class="theme-menu" role="menu" aria-label="Colour theme" hidden></div>
          <button class="user-btn" type="button" aria-haspopup="true" aria-expanded="false"><span class="avatar">${esc(initials)}</span></button>
          <div class="user-menu" hidden>
            <div class="who"><strong>${esc(s.user.displayName || s.user.username)}</strong><small>${esc((s.user.roles || []).join(', '))}</small></div>
            <button type="button" data-act="settings">Connection settings</button>
            <button type="button" data-act="signout">Sign out</button>
          </div>
        </div>
      </header>`;
    },

    /** True when the signed-in user's menu has this screen (page path from the app root, without ?query), in any module. */
    canOpen(path) {
      return menu().modules.some((m) => m.groups.some((g) => g.screens.some((x) => x.href && x.href.split(/[?#]/)[0] === path)));
    },

    wireTopbar(app) {
      $('.menu-toggle', app).addEventListener('click', () => {
        if (window.matchMedia('(max-width: 900px)').matches) { app.classList.toggle('side-open'); return; }
        app.classList.toggle('side-collapsed');
        if (document.body.dataset.side !== 'collapsed') store.set('hmis.sideCollapsed', app.classList.contains('side-collapsed'));
      });
      shell.wireTheme(app);
      const ubtn = $('.user-btn', app), umenu = $('.user-menu', app);
      ubtn.addEventListener('click', (e) => { e.stopPropagation(); umenu.hidden = !umenu.hidden; ubtn.setAttribute('aria-expanded', String(!umenu.hidden)); });
      document.addEventListener('click', (e) => { if (!umenu.contains(e.target)) { umenu.hidden = true; ubtn.setAttribute('aria-expanded', 'false'); } });
      umenu.addEventListener('click', (e) => {
        const act = e.target.dataset.act;
        if (act === 'signout') auth.signOut();
        if (act === 'settings') shell.settingsDialog();
      });
      shell.wireSearch(app);
      const unitSel = $('.facility-select', app);
      unitSel.addEventListener('change', async () => {
        const cur = brand.unit();
        const id = Number(unitSel.value);
        if (cur && cur.id === id) return;
        const back = () => { if (cur) unitSel.value = String(cur.id); };
        if (shell.isDirty && shell.isDirty() && !(await ui.confirm('Unsaved changes', 'Switch to another unit without saving this screen?', 'Switch without saving'))) { back(); return; }
        try { await brand.switchTo(id); } catch (e) { ui.toast(e.message, 'error'); back(); }
      });
      $('.screen-btn:not(.raise-btn):not(.analytics-btn)', app).addEventListener('click', () => shell.screenFinder());
      const raise = $('.raise-btn', app);
      if (raise) raise.addEventListener('click', () => shell.raiseComplaint());
      document.addEventListener('keydown', (e) => {
        if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k') { e.preventDefault(); shell.screenFinder(); }
        const tag = (e.target.tagName || '').toLowerCase();
        if (e.key === '/' && !['input', 'textarea', 'select'].includes(tag)) { e.preventDefault(); $('#gsearch').focus(); }
      });
    },

    /** Any signed-in user: raise a complaint (Complaints & Maintenance). The screen code is loaded the first time. */
    raiseComplaint(opts) {
      const load = (src, css) => new Promise((res, rej) => {
        if (css) { if (!document.querySelector(`link[href="${src}"]`)) { const l = document.createElement('link'); l.rel = 'stylesheet'; l.href = src; document.head.appendChild(l); } res(); return; }
        const sc = document.createElement('script'); sc.src = src; sc.onload = res; sc.onerror = rej; document.head.appendChild(sc);
      });
      const go = () => window.HMIS.assets.raise(opts);
      if (window.HMIS.assets) return go();
      return load(root() + 'assets/asset.css', true).then(() => load(root() + 'assets/asset.js')).then(go, () => ui.toast('Could not open the complaint form', 'error'));
    },

    wireTheme(app) {
      const btn = $('.theme-btn', app), menu = $('.theme-menu', app);
      const tick = icon('check', 'tick');
      const draw = () => {
        const cur = theme.current();
        menu.innerHTML = '<div class="tm-title">Colour theme</div>' + theme.list.map((t) => `<button type="button" role="menuitemradio" aria-checked="${t.id === cur}" data-theme-id="${t.id}">
            <span class="sw" aria-hidden="true">${t.sw.map((c) => `<i style="background:${c}"></i>`).join('')}</span>
            <span>${esc(t.name)}${t.note ? ` <small style="color:var(--ink-3);font-weight:400">· ${esc(t.note)}</small>` : ''}</span>${t.id === cur ? tick : ''}</button>`).join('') +
          '<div class="tm-note">Saved for you on this computer.</div>';
      };
      const close = () => { menu.hidden = true; btn.setAttribute('aria-expanded', 'false'); };
      btn.addEventListener('click', (e) => {
        e.stopPropagation();
        if (!menu.hidden) { close(); return; }
        draw();
        menu.hidden = false;
        btn.setAttribute('aria-expanded', 'true');
        const sel = $('[aria-checked="true"]', menu) || $('button', menu);
        if (sel) sel.focus();
      });
      menu.addEventListener('click', (e) => {
        const b = e.target.closest('[data-theme-id]');
        if (!b) return;
        theme.set(b.dataset.themeId);
        draw();
        close();
        btn.focus();
      });
      menu.addEventListener('keydown', (e) => {
        const items = $$('[data-theme-id]', menu), i = items.indexOf(document.activeElement);
        if (e.key === 'ArrowDown') { e.preventDefault(); items.at((i + 1) % items.length).focus(); }
        else if (e.key === 'ArrowUp') { e.preventDefault(); items.at((i - 1 + items.length) % items.length).focus(); }
        else if (e.key === 'Escape') { close(); btn.focus(); }
      });
      document.addEventListener('click', (e) => { if (!menu.hidden && !menu.contains(e.target)) close(); });
    },

    wireSearch(app) {
      const input = $('#gsearch', app), box = $('#gsearch-results', app);
      let hits = [], active = -1, seq = 0;
      const open = (html) => { box.innerHTML = html; box.hidden = false; };
      const close = () => { box.hidden = true; active = -1; };
      const go = (uhid) => { location.href = root() + 'front-office/patient-search.html?uhid=' + encodeURIComponent(uhid); };
      const draw = () => {
        if (!hits.length) return open(`<div class="hint">No patient matches “${esc(input.value)}”. <a href="${root()}front-office/patient-registration.html">Register a new patient</a></div>`);
        open(hits.map((p, i) => `<a class="search-hit ${i === active ? 'active' : ''}" href="#" data-uhid="${esc(p.uhid)}">
            <span class="name">${esc(fullName(p))} ${p.isVip ? '<span class="tag vip">VIP</span>' : ''}</span><span class="uhid">${esc(p.uhid)}</span>
            <span class="meta">${esc(lookupName('GENDER', p.gender))}${p.dob ? ' · ' + esc(ageFrom(p.dob)?.text || '') : ''}${p.mobile ? ' · ' + esc(p.mobile) : ''}${p.city ? ' · ' + esc(p.city) : ''}</span></a>`).join(''));
      };
      const run = debounce(async () => {
        const q = input.value.trim();
        if (q.length < 2) return close();
        const my = ++seq;
        open('<div class="hint">Searching…</div>');
        try {
          const r = await api.get('/api/patients/search?limit=8&q=' + encodeURIComponent(q));
          if (my !== seq) return;
          hits = r.items; active = hits.length ? 0 : -1; draw();
        } catch (e) { open(`<div class="hint">${esc(e.message)}</div>`); }
      }, 220);
      input.addEventListener('input', run);
      input.addEventListener('keydown', (e) => {
        if (box.hidden) return;
        if (e.key === 'ArrowDown') { e.preventDefault(); active = Math.min(hits.length - 1, active + 1); draw(); }
        else if (e.key === 'ArrowUp') { e.preventDefault(); active = Math.max(0, active - 1); draw(); }
        else if (e.key === 'Enter' && hits[active]) { e.preventDefault(); go(hits[active].uhid); }
        else if (e.key === 'Escape') { close(); input.blur(); }
      });
      box.addEventListener('mousedown', (e) => { const a = e.target.closest('[data-uhid]'); if (a) { e.preventDefault(); go(a.dataset.uhid); } });
      input.addEventListener('blur', () => setTimeout(close, 150));
    },

    renderNav(nav, currentModule) {
      const full = relFromRoot(), path = full.split('?')[0];
      // An entry with a query (e.g. lookups.html?type=DOC_QUAL) wins over the plain page when it matches exactly.
      const exact = menu().modules.some((m) => m.groups.some((g) => g.screens.some((x) => x.href === full)));
      const here = exact ? full : path;
      const openSet = new Set(store.get('hmis.navOpen', []));
      if (currentModule) openSet.add(currentModule);
      const html = [`<div class="sidenav-search">${icon('search')}<label class="visually-hidden" for="navq">Search the menu</label><input id="navq" type="search" placeholder="Search the menu" autocomplete="off"></div>
        <a class="nav-home" href="${root()}index.html">${icon('home', 'nav-ico')}<span class="label">Home</span></a><div class="nav-tree">`];
      menu().domains.forEach((d) => {
        const mods = menu().modules.filter((m) => m.domain === d.id);
        html.push(`<div class="nav-domain" style="--dc:${d.color}"><div class="nav-domain-name">${esc(d.name)}</div>`);
        mods.forEach((m) => {
          const isOpen = openSet.has(m.id);
          html.push(`<div class="nav-module ${isOpen ? 'open' : ''} ${m.id === currentModule ? 'current' : ''}" data-mod="${m.id}">
            <button type="button" aria-expanded="${isOpen}" title="${esc(m.name)}">${icon(m.icon, 'nav-ico')}<span class="label">${esc(m.name)}</span>${icon('chev', 'chev')}</button>
            <div class="nav-screens" ${isOpen ? '' : 'hidden'}>`);
          m.groups.forEach((g) => {
            if (m.groups.length > 1) html.push(`<div class="nav-group-name">${esc(g.name)}</div>`);
            g.screens.forEach((sc) => {
              if (sc.href && isExternal(sc.href)) html.push(`<a href="${esc(sc.href)}" target="_blank" rel="noopener" data-name="${esc(sc.name)}">${esc(sc.name)}</a>`);
              else if (sc.href && sc.newTab) html.push(`<a href="${root()}${esc(sc.href)}" target="_blank" rel="noopener" data-name="${esc(sc.name)}" title="Opens in a new tab">${esc(sc.name)} <small aria-hidden="true">↗</small></a>`);
              else if (sc.href) html.push(`<a href="${root()}${esc(sc.href)}" class="${sc.href === here ? 'current' : ''}" data-name="${esc(sc.name)}">${esc(sc.name)}</a>`);
              else html.push(`<span class="planned" data-name="${esc(sc.name)}" data-phase="${sc.phase}">${esc(sc.name)} <small>· phase ${sc.phase}</small></span>`);
            });
          });
          html.push('</div></div>');
        });
        html.push('</div>');
      });
      html.push('</div><div class="nav-empty" hidden>No menu item matches.</div>');
      nav.innerHTML = html.join('');

      nav.addEventListener('click', (e) => {
        const btn = e.target.closest('.nav-module > button');
        if (!btn) return;
        const app = nav.closest('.app');
        const wrap = btn.parentElement;
        if (app.classList.contains('side-collapsed')) { location.href = root() + 'index.html?module=' + wrap.dataset.mod; return; }
        const open = !wrap.classList.contains('open');
        wrap.classList.toggle('open', open);
        btn.setAttribute('aria-expanded', String(open));
        $('.nav-screens', wrap).hidden = !open;
        const set = new Set(store.get('hmis.navOpen', []));
        open ? set.add(wrap.dataset.mod) : set.delete(wrap.dataset.mod);
        store.set('hmis.navOpen', Array.from(set));
      });

      const q = $('#navq', nav);
      q.addEventListener('input', () => {
        const term = q.value.trim().toLowerCase();
        let any = false;
        $$('.nav-domain', nav).forEach((dEl) => {
          let domainHit = false;
          $$('.nav-module', dEl).forEach((mEl) => {
            const mName = $('.label', mEl).textContent.toLowerCase();
            let modHit = !term || mName.includes(term);
            $$('[data-name]', mEl).forEach((a) => {
              const name = a.dataset.name;
              const own = !!term && name.toLowerCase().includes(term);
              const hit = !term || own || mName.includes(term);
              a.hidden = !hit;
              const idx = own ? name.toLowerCase().indexOf(term) : -1;
              const label = idx >= 0
                ? esc(name.slice(0, idx)) + '<mark>' + esc(name.slice(idx, idx + term.length)) + '</mark>' + esc(name.slice(idx + term.length))
                : esc(name);
              a.innerHTML = label + (a.dataset.phase ? ` <small>· phase ${esc(a.dataset.phase)}</small>` : '');
              if (own) modHit = true;
            });
            $$('.nav-group-name', mEl).forEach((g) => { g.hidden = !!term; });
            mEl.hidden = !modHit;
            const showScreens = term ? modHit : mEl.classList.contains('open');
            $('.nav-screens', mEl).hidden = !showScreens;
            if (modHit) domainHit = true;
          });
          dEl.hidden = !domainHit;
          if (domainHit) any = true;
        });
        $('.nav-empty', nav).hidden = any;
      });
      q.addEventListener('keydown', (e) => {
        if (e.key === 'Enter') { const first = $$('.nav-screens a', nav).find((a) => !a.hidden && a.offsetParent); if (first) location.href = first.href; }
        if (e.key === 'Escape') { q.value = ''; q.dispatchEvent(new Event('input')); }
      });
    },

    /** Finds any screen in the menu by name, module or group, like the side menu search but in one list. */
    screenFinder() {
      if ($('dialog.screen-finder')) return;
      const all = [];
      menu().modules.forEach((m) => m.groups.forEach((g) => g.screens.forEach((sc) => {
        const kind = !sc.href ? 'Planned' : /form\.html\?f=/.test(sc.href) ? 'Form' : /report\.html\?r=/.test(sc.href) ? 'Report' : isExternal(sc.href) ? 'Web' : 'Screen';
        all.push({ name: sc.name, where: m.name + ' › ' + g.name, href: sc.href, newTab: !!sc.newTab, kind, phase: sc.phase, q: (sc.name + ' ' + m.name + ' ' + g.name).toLowerCase() });
      })));
      const body = document.createElement('div');
      body.innerHTML = `<input type="search" class="sf-q" placeholder="Type a screen, module or group" autocomplete="off" aria-label="Find a screen">
        <div class="sf-list" role="listbox"></div><p class="sf-hint">↑ ↓ to move, Enter to open, Esc to close</p>`;
      const d = ui.dialog({ title: 'Go to a screen', body, buttons: [] });
      d.classList.add('screen-finder');
      $('.modal-foot', d).remove();
      const q = $('.sf-q', body), list = $('.sf-list', body);
      let hits = [], act = 0;
      const draw = () => {
        const t = q.value.trim().toLowerCase().split(/\s+/).filter(Boolean);
        hits = all.filter((x) => t.every((w) => x.q.includes(w))).sort((a, b) => (a.href ? 0 : 1) - (b.href ? 0 : 1)).slice(0, 60);
        act = Math.min(act, Math.max(0, hits.length - 1));
        list.innerHTML = hits.length ? hits.map((x, i) => `<button type="button" class="sf-hit ${i === act ? 'active' : ''} ${x.href ? '' : 'planned'}" data-i="${i}" role="option">
            <span class="n">${esc(x.name)}</span><span class="w">${esc(x.where)}</span><span class="tag ${x.kind === 'Form' ? 'info' : x.kind === 'Report' ? 'ok' : x.kind === 'Planned' ? 'muted' : ''}">${esc(x.kind === 'Planned' ? 'Phase ' + x.phase : x.kind)}</span></button>`).join('')
          : '<div class="empty"><strong>No screen matches</strong></div>';
        const a = $('.sf-hit.active', list); if (a) a.scrollIntoView({ block: 'nearest' });
      };
      const go = (x) => { if (!x || !x.href) return; d.close(); if (isExternal(x.href)) window.open(x.href, '_blank', 'noopener'); else if (x.newTab) window.open(root() + x.href, '_blank', 'noopener'); else location.href = root() + x.href; };
      q.addEventListener('input', () => { act = 0; draw(); });
      q.addEventListener('keydown', (e) => {
        if (e.key === 'ArrowDown') { e.preventDefault(); act = Math.min(hits.length - 1, act + 1); draw(); }
        else if (e.key === 'ArrowUp') { e.preventDefault(); act = Math.max(0, act - 1); draw(); }
        else if (e.key === 'Enter') { e.preventDefault(); go(hits[act]); }
      });
      list.addEventListener('click', (e) => { const b = e.target.closest('[data-i]'); if (b) go(hits[Number(b.dataset.i)]); });
      draw();
      setTimeout(() => q.focus(), 20);
    },

    settingsDialog() {
      const body = document.createElement('div');
      body.innerHTML = `<p style="margin-top:0">Leave the server address empty to keep using offline test mode on this browser.</p>
        <div class="field" style="grid-column:auto"><label for="cfg-api">HMIS server address</label>
        <input id="cfg-api" type="text" placeholder="https://hmis-api.hospital.local" value="${esc(config.apiBase)}">
        <span class="help">This setting is saved in this browser only.</span></div>`;
      const d = ui.dialog({ title: 'Connection settings', body, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Save and sign in again', value: 'save', primary: true }] });
      d.result.then((v) => {
        if (v !== 'save') return;
        const val = $('#cfg-api', body).value.trim();
        const cur = store.get('hmis.config', {});
        cur.apiBase = val;
        store.set('hmis.config', cur);
        auth.signOut();
      });
    }
  };

  const fmtSize = (n) => n >= 1048576 ? (n / 1048576).toFixed(1) + ' MB' : Math.max(1, Math.round(n / 1024)) + ' KB';
  brand.apply();
  /* Print templates (change 036): assets/fx-print.js is loaded the first time something is printed.
     print.run(doc, data, fallback) prints with the document's default template, or calls fallback (the built-in print). */
  let printLoad = null;
  const print = {
    run(doc, data, fallback) {
      printLoad = printLoad || new Promise((res, rej) => {
        const s = document.createElement('script'); s.src = root() + 'assets/fx-print.js'; s.onload = res; s.onerror = rej; document.head.appendChild(s);
      });
      return printLoad.then(() => (window.HMIS.print !== print ? window.HMIS.print.run(doc, data, fallback) : fallback()), () => fallback());
    }
  };

  window.HMIS = { app: APP, print, offline, config, api, auth, brand, shell, ui, valid, icon, esc, $, $$, store, theme, fmtSize, fmtDate, fmtDateTime, ageFrom, dobFromAge, fullName, lookupName, today, debounce, fmtAbha, maskId, root, menu, menuOverlay, isExternal };
})();
