/*
 * Offline test mode for stores and purchase (no server). Same rules as Scm/ScmService.cs.
 * Load after hmis.js (and staff-offline.js, opd-offline.js, emr-offline.js for users, departments and drugs). Does nothing when a server is configured.
 * HMIS.scmOffline.stockIn / stockOut are used by the later SCM screens (GRN, issues) in offline mode.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  if (!H || !H.config.offline) return;
  const { store, offline } = H;
  const KEY = 'hmis.mock.scm';
  const CATS = [['Medicines', 'DRUG', 1, 1, 5], ['IV fluids', 'DRUG', 1, 1, 5], ['Surgical consumables', 'CONSUMABLE', 1, 1, 5], ['Sutures', 'CONSUMABLE', 1, 1, 5],
    ['Implants', 'IMPLANT', 1, 1, 5], ['Lab reagents', 'REAGENT', 1, 1, 12], ['Housekeeping', 'GENERAL', 0, 0, 18], ['Stationery and printing', 'GENERAL', 0, 0, 12],
    ['Linen', 'GENERAL', 0, 0, 5], ['General items', 'GENERAL', 0, 0, 18]];
  const PU = { TAB: 'STRIP', CAP: 'STRIP', SYP: 'BOTTLE', SUSP: 'BOTTLE', DROP: 'BOTTLE', INJ: 'VIAL', OINT: 'TUBE', CREAM: 'TUBE', GEL: 'TUBE', SACHET: 'SACHET' };
  const IU = { TAB: 'TAB', CAP: 'CAP', SYP: 'BOTTLE', SUSP: 'BOTTLE', DROP: 'BOTTLE', INJ: 'VIAL', OINT: 'TUBE', CREAM: 'TUBE', GEL: 'TUBE', SACHET: 'SACHET' };
  const pad = (n, w) => String(n).padStart(w, '0');
  const now = () => new Date().toISOString();
  const today = () => H.today();
  const fy = () => { const d = new Date(); const s = d.getMonth() >= 3 ? d.getFullYear() : d.getFullYear() - 1; return `${pad(s % 100, 2)}-${pad((s + 1) % 100, 2)}`; };
  const r4 = (n) => Math.round(n * 10000) / 10000;
  const r2 = (n) => Math.round(n * 100) / 100;
  const clean = (v, max) => { const t = String(v ?? '').trim(); return t ? t.slice(0, max) : null; };
  function err(status, message, field) { const e = new Error(message); e.status = status; if (field) e.errors = { [field]: [message] }; throw e; }
  function bad(errors) { const k = Object.keys(errors); const e = new Error(errors[k[0]][0]); e.status = 400; e.errors = errors; throw e; }
  const next = (db, k) => (db.seq[k] = (db.seq[k] || 0) + 1);
  const emr = () => store.get('hmis.mock.emr', null);
  const opd = () => store.get('hmis.mock.opd', null);
  const staff = () => store.get('hmis.mock.staff', null);
  const lookupOk = (type, code) => ((window.HMIS_LOOKUPS.lookups[type] || []).some((x) => x.code === code && x.active !== false));

  function load() {
    let db = store.get(KEY, null);
    if (db) return db;
    db = { stores: [], userStores: [], categories: [], manufacturers: [], generics: [], items: [], levels: [], vendors: [], poLevels: [], batches: [], txns: [], entries: [], counters: {}, seq: {} };
    db.stores.push({ id: 1, code: 'ST001', name: 'Main Store', storeType: 'MAIN', departmentId: null, indentToStoreId: null, canReceivePurchase: true, isSaleCounter: false, location: null, active: true });
    db.stores.push({ id: 2, code: 'ST002', name: 'Central Pharmacy', storeType: 'PHARMACY', departmentId: null, indentToStoreId: 1, canReceivePurchase: false, isSaleCounter: true, location: null, active: true });
    db.seq.store = 2;
    CATS.forEach(([name, itemType, b, e, gst], i) => db.categories.push({ id: i + 1, code: 'CAT' + pad(i + 1, 2), name, itemType, batchControl: !!b, expiryControl: !!e, gstPercent: gst, active: true }));
    db.seq.cat = CATS.length;
    db.poLevels = [{ id: 1, levelNo: 1, name: 'Purchase head', roleCode: 'PURCHASE_HEAD', fromAmount: 0, active: true },
      { id: 2, levelNo: 2, name: 'Administrator (change to MS / CEO)', roleCode: 'ADMIN', fromAmount: 50000, active: true }];
    (emr() || { drugs: [] }).drugs.filter((d) => d.active !== false).forEach((d, i) => db.items.push({
      id: i + 1, code: 'ITM' + pad(i + 1, 6), name: d.name, genericName: d.generic || null, categoryId: 1, manufacturerId: null, drugId: d.id, hsnCode: '3004', gstPercent: 5,
      purchaseUom: PU[d.form] || 'NOS', packSize: ['TAB', 'CAP'].includes(d.form) ? 10 : 1, issueUom: IU[d.form] || 'NOS', batchControl: true, expiryControl: true,
      scheduleCode: 'H', isColdChain: false, isSaleable: true, reorderLevel: null, minLevel: null, maxLevel: null, remarks: null, active: true,
      formCode: d.form || null, strength: d.strength || null, routeCode: d.defaultRoute || null }));
    db.seq.item = db.items.length;
    seedGenerics(db);
    seedGroups(db);
    store.set(KEY, db);
    return db;
  }
  const GROUPS = [['Pharmacy', ['Medicines', 'IV fluids', 'Surgical consumables', 'Sutures', 'Implants']], ['Laboratory', ['Lab reagents']],
    ['General stores', ['Housekeeping', 'Stationery and printing', 'Linen', 'General items']]];
  function seedGroups(db) {
    if (db.groups) return;
    db.groups = [];
    GROUPS.forEach(([top, subs], i) => {
      const t = { id: next(db, 'grp'), parentId: null, level: 1, name: top, sortOrder: (i + 1) * 10, active: true }; t.code = 'IG' + pad(t.id, 4); db.groups.push(t);
      subs.forEach((n, j) => { const g = { id: next(db, 'grp'), parentId: t.id, level: 2, name: n, sortOrder: (j + 1) * 10, active: true }; g.code = 'IG' + pad(g.id, 4); db.groups.push(g); });
    });
    db.items.forEach((i) => { if (i.itemGroupId) return; const k = db.categories.find((c) => c.id === i.categoryId); const g = k && db.groups.find((x) => x.level === 2 && x.name === k.name); if (g) i.itemGroupId = g.id; });
  }
  const groupPath = (db, id) => { const out = []; let g = (db.groups || []).find((x) => x.id === id); let n = 0; while (g && n++ < 6) { out.unshift(g.name); g = db.groups.find((x) => x.id === g.parentId); } return out.join(' › ') || null; };
  function seedGenerics(db) {
    db.generics = db.generics || [];
    [...new Set(db.items.map((i) => (i.genericName || '').trim()).filter(Boolean))].sort().forEach((n) => {
      if (db.generics.some((g) => g.name === n)) return;
      const k = next(db, 'gen');
      const ab = /colistin|linezolid|tigecycline/i.test(n) ? 'RESERVE' : /meropenem|vancomycin|piperacillin|ceftriaxone|cefixime|azithromycin|ciprofloxacin|levofloxacin|cefuroxime/i.test(n) ? 'WATCH'
        : /amoxicillin|doxycycline|metronidazole|nitrofurantoin|cefalexin|cephalexin|gentamicin/i.test(n) ? 'ACCESS' : null;
      db.generics.push({ id: k, code: 'GEN' + pad(k, 4), name: n, therapeuticClass: null, hsnCode: '3004', gstPercent: 5, scheduleCode: 'H', isRestrictedAntibiotic: ab === 'WATCH' || ab === 'RESERVE', awareCategory: ab, active: true });
    });
    db.items.forEach((i) => {
      const g = db.generics.find((x) => x.name === (i.genericName || '').trim());
      if (g && !i.genericId) { i.genericId = g.id; i.awareCategory = i.awareCategory || g.awareCategory; if (g.isRestrictedAntibiotic) i.flags = [...new Set((i.flags || []).concat('RESTRICTED_ABX'))]; }
      if (!i.itemStatus) i.itemStatus = i.active === false ? 'INACTIVE' : 'ACTIVE';
      if (!i.flags) i.flags = i.packSize > 1 ? ['LOOSE_SALE'] : [];
      if (!i.storageType) i.storageType = i.isColdChain ? 'COLD' : 'NORMAL';
      if (!i.salePriceBasis) i.salePriceBasis = 'MRP';
      if (i.isReturnable == null) i.isReturnable = true;
    });
  }
  const save = (db) => store.set(KEY, db);
  const allStores = () => H.auth.can('scm.masters');   // the administrator passes every check
  function myStoreIds(db, who) {
    if (allStores()) return db.stores.map((s) => s.id);
    const u = (staff() || { users: [] }).users.find((x) => x.username === who);
    return u ? db.userStores.filter((x) => x.userId === u.id).map((x) => x.storeId) : [];
  }
  function checkStore(db, id, who) {
    const s = db.stores.find((x) => x.id === Number(id) && x.active); if (!s) err(404, 'Store not found');
    if (!myStoreIds(db, who).includes(s.id)) err(409, 'You are not assigned to this store. Ask the administrator to add you in the store master.');
    return s;
  }
  const order = { MAIN: 0, PHARMACY: 1, SUB: 2, DEPT: 3 };
  const sortStores = (a, b) => (order[a.storeType] - order[b.storeType]) || a.name.localeCompare(b.name);
  function storeDto(db, s) {
    const dep = s.departmentId ? (opd() || { departments: [] }).departments.find((d) => d.id === s.departmentId) : null;
    const to = s.indentToStoreId ? db.stores.find((x) => x.id === s.indentToStoreId) : null;
    return Object.assign({}, s, { departmentName: dep ? dep.name : null, indentToStoreName: to ? to.name : null, userCount: db.userStores.filter((x) => x.storeId === s.id).length });
  }
  const qtyOf = (db, itemId, storeId) => db.batches.filter((b) => b.itemId === itemId && (!storeId || b.storeId === storeId)).reduce((t, b) => t + b.qty, 0);
  function itemDto(db, i, withLevels) {
    const k = db.categories.find((x) => x.id === i.categoryId) || {}, m = db.manufacturers.find((x) => x.id === i.manufacturerId);
    const d = i.drugId ? (emr() || { drugs: [] }).drugs.find((x) => x.id === i.drugId) : null;
    const out = Object.assign({}, i, { categoryName: k.name, itemType: k.itemType, manufacturerName: m ? m.name : null, drugName: d ? d.name : null, stockQty: qtyOf(db, i.id), flags: (i.flags || []).join(',') || null, itemGroupPath: groupPath(db, i.itemGroupId) });
    if (withLevels) out.storeLevels = db.stores.filter((s) => s.active || db.levels.some((l) => l.storeId === s.id && l.itemId === i.id)).sort(sortStores).map((s) => {
      const l = db.levels.find((x) => x.storeId === s.id && x.itemId === i.id) || {};
      return { storeId: s.id, storeName: s.name, reorderLevel: l.reorderLevel ?? null, minLevel: l.minLevel ?? null, maxLevel: l.maxLevel ?? null, rackNo: l.rackNo ?? null, safetyStock: l.safetyStock ?? null, stockQty: qtyOf(db, i.id, s.id) };
    });
    return out;
  }
  const like = (t, ...vals) => !t || vals.some((v) => String(v || '').toLowerCase().includes(t));

  /* ---------------- stock posting */
  function stockIn(db, { storeId, itemId, batchNo, expiryDate, unitMrp, unitCost, qty, txnType, refType, refId, refNo, who }) {
    let b = db.batches.find((x) => x.storeId === storeId && x.itemId === itemId && x.batchNo === batchNo && (x.expiryDate || null) === (expiryDate || null) && x.unitMrp === unitMrp);
    if (!b) { b = { batchId: next(db, 'batch'), storeId, itemId, batchNo, expiryDate: expiryDate || null, unitMrp, unitCost, qty: 0 }; db.batches.push(b); }
    else b.unitCost = r4((b.qty * b.unitCost + qty * unitCost) / (b.qty + qty));
    b.qty = Math.round((b.qty + qty) * 1000) / 1000;
    db.txns.push({ txnId: next(db, 'txn'), storeId, itemId, batchId: b.batchId, txnAt: now(), txnType, refType, refId, refNo, qtyIn: qty, qtyOut: 0, unitCost, balanceAfter: b.qty, createdBy: who });
    return b.batchId;
  }
  function stockOut(db, { batchId, qty, txnType, refType, refId, refNo, who }) {
    const b = db.batches.find((x) => x.batchId === batchId); if (!b) err(404, 'Stock batch not found');
    const it = db.items.find((x) => x.id === b.itemId) || {};
    if (b.qty < qty) err(409, `${it.name}${b.batchNo ? ' batch ' + b.batchNo : ''}: only ${b.qty} in stock`);
    b.qty = Math.round((b.qty - qty) * 1000) / 1000;
    db.txns.push({ txnId: next(db, 'txn'), storeId: b.storeId, itemId: b.itemId, batchId, txnAt: now(), txnType, refType, refId, refNo, qtyIn: 0, qtyOut: qty, unitCost: b.unitCost, balanceAfter: b.qty, createdBy: who });
    return b.unitCost;
  }

  offline.handlers.push(async ({ method, parts, q, body, who }) => {
    if (parts[1] !== 'scm') return offline.PASS;
    if (!emr()) await offline.route('GET', '/api/emr/drugs').catch(() => null);
    if (!opd()) await offline.route('GET', '/api/departments').catch(() => null);
    if (!staff()) await offline.route('GET', '/api/roles').catch(() => null);
    const db = load();
    body = body || {};
    const p2 = parts[2], p3 = parts[3];
    const id = q.get('id') ? Number(q.get('id')) : null;
    const all = q.get('all') === '1';
    const done = (r) => { save(db); return r; };

    /* ---------- stores */
    if (p2 === 'stores') {
      if (p3 === 'mine') { const ids = myStoreIds(db, who); return db.stores.filter((s) => s.active && ids.includes(s.id)).sort(sortStores).map((s) => storeDto(db, s)); }
      if (p3 === 'users') {
        const sid = Number(q.get('storeId')); if (!db.stores.some((s) => s.id === sid)) err(404, 'Store not found');
        if (method === 'PUT') {
          const ids = [...new Set((body.userIds || []).map(Number))];
          db.userStores = db.userStores.filter((x) => x.storeId !== sid).concat(ids.map((u) => ({ userId: u, storeId: sid })));
          save(db);
        }
        return (staff() || { users: [] }).users.map((u) => ({ userId: u.id, username: u.username, displayName: u.displayName, active: u.active !== false,
          assigned: db.userStores.some((x) => x.storeId === sid && x.userId === u.id) })).sort((a, b) => (b.assigned - a.assigned) || a.displayName.localeCompare(b.displayName));
      }
      if (method === 'GET') return db.stores.filter((s) => all || s.active).sort(sortStores).map((s) => storeDto(db, s));
      const name = clean(body.name, 100), type = String(body.storeType || '').toUpperCase(), e = {};
      if (!name) e.name = ['Enter the store name'];
      if (!['MAIN', 'PHARMACY', 'SUB', 'DEPT'].includes(type)) e.storeType = ['Choose the kind of store'];
      if (type === 'DEPT' && !body.departmentId) e.departmentId = ['Choose the department this store belongs to'];
      if (id && Number(body.indentToStoreId) === id) e.indentToStoreId = ['A store cannot indent from itself'];
      if (Object.keys(e).length) bad(e);
      if (db.stores.some((s) => s.name.toLowerCase() === name.toLowerCase() && s.id !== id)) err(400, `There is already a store called '${name}'`, 'name');
      let s = id ? db.stores.find((x) => x.id === id) : null; if (id && !s) err(404, 'Store not found');
      if (s && body.active === false && db.batches.some((b) => b.storeId === s.id && b.qty > 0)) err(409, 'This store still has stock. Move or adjust the stock before marking it inactive.');
      if (!s) { const n = next(db, 'store'); s = { id: n, code: 'ST' + pad(n, 3) }; db.stores.push(s); }
      Object.assign(s, { name, storeType: type, departmentId: body.departmentId ? Number(body.departmentId) : null, indentToStoreId: body.indentToStoreId ? Number(body.indentToStoreId) : null,
        canReceivePurchase: body.canReceivePurchase ?? type === 'MAIN', isSaleCounter: body.isSaleCounter ?? type === 'PHARMACY', location: clean(body.location, 100), active: body.active !== false });
      return done(storeDto(db, s));
    }

    /* ---------- categories */
    if (p2 === 'categories') {
      const dto = (k) => Object.assign({}, k, { itemCount: db.items.filter((i) => i.categoryId === k.id).length });
      if (method === 'GET') return db.categories.filter((k) => all || k.active).sort((a, b) => a.name.localeCompare(b.name)).map(dto);
      const name = clean(body.name, 100), type = String(body.itemType || '').toUpperCase(), e = {};
      if (!name) e.name = ['Enter the category name'];
      if (!['DRUG', 'CONSUMABLE', 'IMPLANT', 'REAGENT', 'GENERAL'].includes(type)) e.itemType = ['Choose the kind of items'];
      if (Object.keys(e).length) bad(e);
      if (db.categories.some((k) => k.name.toLowerCase() === name.toLowerCase() && k.id !== id)) err(400, `There is already a category called '${name}'`, 'name');
      let k = id ? db.categories.find((x) => x.id === id) : null; if (id && !k) err(404, 'Category not found');
      if (!k) { const n = next(db, 'cat'); k = { id: n, code: 'CAT' + pad(n, 2) }; db.categories.push(k); }
      Object.assign(k, { name, itemType: type, batchControl: body.batchControl !== false, expiryControl: body.expiryControl !== false, gstPercent: body.gstPercent ?? null, active: body.active !== false });
      return done(dto(k));
    }

    /* ---------- manufacturers */
    if (p2 === 'manufacturers') {
      const dto = (m) => Object.assign({}, m, { itemCount: db.items.filter((i) => i.manufacturerId === m.id).length });
      if (method === 'GET') { const t = (q.get('q') || '').toLowerCase(); return db.manufacturers.filter((m) => (all || m.active) && like(t, m.name)).sort((a, b) => a.name.localeCompare(b.name)).map(dto); }
      const name = clean(body.name, 150); if (!name) err(400, 'Enter the manufacturer name', 'name');
      if (db.manufacturers.some((m) => m.name.toLowerCase() === name.toLowerCase() && m.id !== id)) err(400, `There is already a manufacturer called '${name}'`, 'name');
      let m = id ? db.manufacturers.find((x) => x.id === id) : null;
      if (!m) { const n = next(db, 'mfr'); m = { id: n, code: 'MFR' + pad(n, 4) }; db.manufacturers.push(m); }
      Object.assign(m, { name, active: body.active !== false });
      return done(dto(m));
    }

    /* ---------- item groups */
    if (p2 === 'item-groups') {
      seedGroups(db);
      const dto = (g) => Object.assign({}, g, { path: groupPath(db, g.id), childCount: db.groups.filter((x) => x.parentId === g.id).length, itemCount: db.items.filter((i) => i.itemGroupId === g.id).length });
      if (method === 'GET') { save(db); return db.groups.filter((g) => all || g.active).sort((a, b) => a.level - b.level || a.sortOrder - b.sortOrder || a.name.localeCompare(b.name)).map(dto); }
      const name = clean(body.name, 100); if (!name) err(400, 'Enter the group name', 'name');
      let g = id ? db.groups.find((x) => x.id === id) : null; if (id && !g) err(404, 'Item group not found');
      const parentId = g ? g.parentId : (body.parentId ? Number(body.parentId) : null);
      let level = 1;
      if (parentId) { const p = db.groups.find((x) => x.id === parentId); if (!p) err(400, 'The group above is not in the list any more', 'parentId'); level = p.level + 1;
        if (level > 4) err(400, `Groups go 4 levels deep: ${groupPath(db, p.id)} is already at level ${p.level}`, 'parentId'); }
      if (db.groups.some((x) => x.name.toLowerCase() === name.toLowerCase() && (x.parentId || null) === (parentId || null) && x.id !== id)) err(400, `There is already a group called '${name}' here`, 'name');
      const active = body.active !== false;
      if (g && g.active && !active) {
        if (db.groups.some((x) => x.parentId === g.id && x.active)) err(409, 'Make the groups under it inactive first');
        if (db.items.some((i) => i.itemGroupId === g.id && i.active)) err(409, 'Active items are in this group. Move them to another group first.');
      }
      if (!g) { g = { id: next(db, 'grp'), parentId, level }; g.code = 'IG' + pad(g.id, 4); db.groups.push(g); }
      Object.assign(g, { name, sortOrder: body.sortOrder ?? 100, active });
      return done(dto(g));
    }

    /* ---------- generics */
    if (p2 === 'generics') {
      if (!db.generics) { seedGenerics(db); }
      const dto = (g) => Object.assign({}, g, { itemCount: db.items.filter((i) => i.genericId === g.id).length });
      if (method === 'GET') { const t = (q.get('q') || '').trim().toLowerCase(), lim = Number(q.get('limit')) || 200;
        return db.generics.filter((g) => (all || g.active) && (!t || like(t, g.name, g.therapeuticClass) || g.code.toLowerCase() === t)).sort((a, b) => ((a.name.toLowerCase().startsWith(t) ? 0 : 1) - (b.name.toLowerCase().startsWith(t) ? 0 : 1)) || a.name.localeCompare(b.name)).slice(0, lim).map(dto); }
      const name = clean(body.name, 250); if (!name) err(400, 'Enter the generic name', 'name');
      if (body.hsnCode && !/^\d{4}(\d{2}){0,2}$/.test(body.hsnCode)) err(400, 'HSN code is 4, 6 or 8 digits', 'hsnCode');
      if (db.generics.some((g) => g.name.toLowerCase() === name.toLowerCase() && g.id !== id)) err(400, `There is already a generic called '${name}'`, 'name');
      let g = id ? db.generics.find((x) => x.id === id) : null; if (id && !g) err(404, 'Generic not found');
      if (!g) { const k = next(db, 'gen'); g = { id: k, code: 'GEN' + pad(k, 4) }; db.generics.push(g); }
      Object.assign(g, { name, therapeuticClass: clean(body.therapeuticClass, 100), hsnCode: clean(body.hsnCode, 10), gstPercent: body.gstPercent ?? null, scheduleCode: clean(body.scheduleCode, 20),
        isRestrictedAntibiotic: !!body.isRestrictedAntibiotic, awareCategory: body.awareCategory || null, active: body.active !== false });
      db.items.filter((i) => i.genericId === g.id).forEach((i) => { i.genericName = g.name; });
      return done(dto(g));
    }

    /* ---------- items */
    if (p2 === 'items') {
      if (method === 'GET' && p3 === 'one') { const i = db.items.find((x) => x.id === id); if (!i) err(404, 'Item not found'); return itemDto(db, i, true); }
      if (method === 'GET') {
        const t = (q.get('q') || '').trim().toLowerCase(), cat = Number(q.get('categoryId')) || null, lim = Number(q.get('limit')) || 200;
        seedGroups(db); const grp = Number(q.get('groupId')) || null;
        const under = (gid) => { let g = db.groups.find((x) => x.id === gid), n = 0; while (g && n++ < 6) { if (g.id === grp) return true; g = db.groups.find((x) => x.id === g.parentId); } return false; };
        return db.items.filter((i) => (all || i.active) && (!cat || i.categoryId === cat) && (!grp || under(i.itemGroupId)) && (!t || like(t, i.name, i.genericName) || i.code.toLowerCase() === t || String(i.manualCode || '').toLowerCase() === t))
          .sort((a, b) => ((a.name.toLowerCase().startsWith(t) ? 0 : 1) - (b.name.toLowerCase().startsWith(t) ? 0 : 1)) || a.name.localeCompare(b.name)).slice(0, lim).map((i) => itemDto(db, i));
      }
      const name = clean(body.name, 200), pu = clean(body.purchaseUom, 20), iu = clean(body.issueUom, 20), hsn = clean(body.hsnCode, 10), pack = Number(body.packSize ?? 1), e = {};
      if (!name) e.name = ['Enter the item name'];
      if (!body.categoryId) e.categoryId = ['Choose the category'];
      if (!pu) e.purchaseUom = ['Choose how it is bought'];
      if (!iu) e.issueUom = ['Choose how it is issued'];
      if (!(pack >= 1 && pack <= 100000 && Number.isInteger(pack))) e.packSize = ['Pack size must be 1 to 100000'];
      else if (pu && iu && pu === iu && pack !== 1) e.packSize = ['When it is bought and issued in the same unit, the pack size is 1'];
      if (hsn && !/^\d{4}(\d{2}){0,2}$/.test(hsn)) e.hsnCode = ['HSN code is 4, 6 or 8 digits'];
      if (body.gstPercent == null || body.gstPercent < 0 || body.gstPercent > 40) e.gstPercent = ['Choose the GST rate'];
      if (body.minLevel != null && body.maxLevel != null && Number(body.maxLevel) < Number(body.minLevel)) e.maxLevel = ['Maximum is below the minimum'];
      if (Object.keys(e).length) bad(e);
      if (pu && !lookupOk('ITEM_UOM', pu)) err(400, 'Choose the purchase unit from the list', 'purchaseUom');
      if (iu && !lookupOk('ITEM_UOM', iu)) err(400, 'Choose the issue unit from the list', 'issueUom');
      if (db.items.some((i) => i.name.toLowerCase() === name.toLowerCase() && i.id !== id)) err(400, `'${name}' is already in the item master`, 'name');
      let it = id ? db.items.find((x) => x.id === id) : null; if (id && !it) err(404, 'Item not found');
      if (it) {
        const used = db.txns.some((x) => x.itemId === it.id);
        if (used && (it.packSize !== pack || it.issueUom !== iu)) err(400, 'Stock has already moved for this item, so its issue unit and pack size cannot change. Make a new item instead.', 'packSize');
        if (used && it.batchControl && body.batchControl === false) err(400, 'Stock has already been kept by batch for this item; batch control cannot be switched off.', 'batchControl');
        if (body.active === false && it.active && qtyOf(db, it.id) > 0) err(409, `${it.name} still has ${qtyOf(db, it.id)} in stock. Issue or adjust it before marking the item inactive.`);
      }
      let mfr = body.manufacturerId ? Number(body.manufacturerId) : null;
      const mname = clean(body.manufacturerName, 150);
      if (!mfr && mname) {
        let m = db.manufacturers.find((x) => x.name.toLowerCase() === mname.toLowerCase());
        if (!m) { const n = next(db, 'mfr'); m = { id: n, code: 'MFR' + pad(n, 4), name: mname, active: true }; db.manufacturers.push(m); }
        mfr = m.id;
      }
      const status = body.itemStatus || (body.active === false ? 'INACTIVE' : 'ACTIVE');
      seedGroups(db);
      if (!body.itemGroupId) err(400, 'Choose the item group', 'itemGroupId');
      if (!db.groups.some((g) => g.id === Number(body.itemGroupId) && g.active)) err(400, 'Choose the item group from the list', 'itemGroupId');
      if (!['ACTIVE', 'NO_PURCHASE', 'QUARANTINE', 'INACTIVE'].includes(status)) err(400, 'Choose the status', 'itemStatus');
      if (body.salePriceBasis === 'MARGIN' && body.marginPercent == null) err(400, 'Enter the margin on cost for the sale price', 'marginPercent');
      if (body.isDpco && body.dpcoCeilingPrice == null) err(400, 'Enter the DPCO ceiling price', 'dpcoCeilingPrice');
      if (body.manualCode && db.items.some((x) => x.manualCode === body.manualCode && x.id !== id)) err(400, `Old code ${body.manualCode} is already used by ${db.items.find((x) => x.manualCode === body.manualCode).name}`, 'manualCode');
      let gen = body.genericId ? db.generics.find((g) => g.id === Number(body.genericId)) : null;
      const gname = gen ? gen.name : clean(body.genericName, 250);
      if (!gen && gname) {
        gen = db.generics.find((g) => g.name.toLowerCase() === gname.toLowerCase());
        if (!gen) { const k = next(db, 'gen'); gen = { id: k, code: 'GEN' + pad(k, 4), name: gname, therapeuticClass: null, hsnCode: hsn, gstPercent: Number(body.gstPercent), scheduleCode: clean(body.scheduleCode, 20),
          isRestrictedAntibiotic: (body.flags || []).includes('RESTRICTED_ABX'), awareCategory: body.awareCategory || null, active: true }; db.generics.push(gen); }
      }
      if (!it) { const n = next(db, 'item'); it = { id: n, code: 'ITM' + pad(n, 6) }; db.items.push(it); }
      const X = ['formCode', 'manualCode', 'strength', 'routeCode', 'brandType', 'marginPercent', 'opDiscountPercent', 'ipDiscountPercent', 'orderMultiple', 'minShelfLifeDays', 'saleBlockDays',
        'billHeadCode', 'glCode', 'dpcoCeilingPrice', 'dpcoNotificationNo', 'dpcoNotificationDate', 'abcClass', 'vedClass', 'riskLevel', 'awareCategory'];
      X.forEach((k) => { it[k] = body[k] === '' || body[k] == null ? null : body[k]; });
      Object.assign(it, { genericId: gen ? gen.id : null, itemStatus: status, salePriceBasis: body.salePriceBasis || 'MRP', storageType: body.storageType || 'NORMAL', isReturnable: body.isReturnable !== false,
        isDpco: !!body.isDpco, flags: [...new Set(body.flags || [])], itemGroupId: Number(body.itemGroupId) });
      Object.assign(it, { name, genericName: gname || null, categoryId: Number(body.categoryId), manufacturerId: mfr, drugId: body.drugId ? Number(body.drugId) : null,
        hsnCode: hsn, gstPercent: Number(body.gstPercent), purchaseUom: pu, packSize: pack, issueUom: iu, batchControl: body.batchControl !== false, expiryControl: body.expiryControl !== false,
        scheduleCode: clean(body.scheduleCode, 20), isColdChain: (body.storageType || 'NORMAL') === 'COLD', isSaleable: body.isSaleable !== false,
        reorderLevel: body.reorderLevel ?? null, minLevel: body.minLevel ?? null, maxLevel: body.maxLevel ?? null, remarks: clean(body.remarks, 300), active: status !== 'INACTIVE' });
      if (body.storeLevels) {
        db.levels = db.levels.filter((l) => l.itemId !== it.id).concat(body.storeLevels.filter((l) => l.reorderLevel != null || l.minLevel != null || l.maxLevel != null || l.safetyStock != null || clean(l.rackNo, 30))
          .map((l) => ({ storeId: Number(l.storeId), itemId: it.id, reorderLevel: l.reorderLevel ?? null, minLevel: l.minLevel ?? null, maxLevel: l.maxLevel ?? null, safetyStock: l.safetyStock ?? null, rackNo: clean(l.rackNo, 30) })));
      }
      return done(itemDto(db, it, true));
    }

    /* ---------- vendors */
    if (p2 === 'vendors') {
      if (method === 'GET' && p3 === 'one') { const v = db.vendors.find((x) => x.id === id); if (!v) err(404, 'Vendor not found'); return v; }
      if (method === 'GET') { const t = (q.get('q') || '').trim().toLowerCase(); return db.vendors.filter((v) => (all || v.active) && (!t || like(t, v.name, v.city) || [v.code, v.gstin, v.mobile].map((x) => String(x || '').toLowerCase()).includes(t))).sort((a, b) => a.name.localeCompare(b.name)); }
      const S = (k, m) => clean(body[k], m);
      const name = S('name', 150), gstin = (S('gstin', 15) || '').toUpperCase() || null, ifsc = (S('bankIfsc', 11) || '').toUpperCase() || null;
      let pan = (S('pan', 10) || '').toUpperCase() || null;
      const e = {};
      if (!name) e.name = ['Enter the vendor name'];
      if (gstin && !/^\d{2}[A-Z]{5}\d{4}[A-Z][1-9A-Z]Z[0-9A-Z]$/.test(gstin)) e.gstin = ['GSTIN is 15 characters, e.g. 08ABCDE1234F1Z5'];
      if (pan && !/^[A-Z]{5}\d{4}[A-Z]$/.test(pan)) e.pan = ['PAN is 10 characters, e.g. ABCDE1234F'];
      if (gstin && pan && !e.gstin && !e.pan && gstin.slice(2, 12) !== pan) e.pan = ['The PAN does not match the GSTIN'];
      if (gstin && !pan && !e.gstin) pan = gstin.slice(2, 12);
      if (S('mobile', 15) && !/^[6-9]\d{9}$/.test(S('mobile', 15))) e.mobile = ['Mobile number is 10 digits starting with 6 to 9'];
      if (S('email', 120) && !/^[^@\s]+@[^@\s]+\.[^@\s]+$/.test(S('email', 120))) e.email = ['Check the email address'];
      if (S('pin', 10) && !/^[1-9]\d{5}$/.test(S('pin', 10))) e.pin = ['PIN code is 6 digits'];
      if (ifsc && !/^[A-Z]{4}0[A-Z0-9]{6}$/.test(ifsc)) e.bankIfsc = ['IFSC is 11 characters, e.g. SBIN0001234'];
      if (S('bankAccountNo', 30) && !/^\d{6,20}$/.test(S('bankAccountNo', 30))) e.bankAccountNo = ['Account number is 6 to 20 digits'];
      if (body.creditDays != null && (body.creditDays < 0 || body.creditDays > 365)) e.creditDays = ['Credit days must be 0 to 365'];
      if (Object.keys(e).length) bad(e);
      if (db.vendors.some((v) => v.name.toLowerCase() === name.toLowerCase() && v.id !== id)) err(400, `There is already a vendor called '${name}'`, 'name');
      const dup = gstin && db.vendors.find((v) => v.gstin === gstin && v.id !== id); if (dup) err(400, `This GSTIN is already used by ${dup.name}`, 'gstin');
      let v = id ? db.vendors.find((x) => x.id === id) : null; if (id && !v) err(404, 'Vendor not found');
      if (!v) { const n = next(db, 'ven'); v = { id: n, code: 'VEN' + pad(n, 4) }; db.vendors.push(v); }
      Object.assign(v, { name, vendorType: S('vendorType', 20), gstin, pan, addressLine: S('addressLine', 250), city: S('city', 80), stateCode: S('stateCode', 20), pin: S('pin', 10),
        contactPerson: S('contactPerson', 100), mobile: S('mobile', 15), phone: S('phone', 20), email: S('email', 120), drugLicenceNo: S('drugLicenceNo', 100),
        drugLicenceValidTill: body.drugLicenceValidTill || null, creditDays: body.creditDays ?? null, paymentTerms: S('paymentTerms', 200), bankName: S('bankName', 100),
        bankAccountNo: S('bankAccountNo', 30), bankIfsc: ifsc, remarks: S('remarks', 300), active: body.active !== false });
      return done(v);
    }

    if (p2 === 'roles') return ((staff() || { roles: [] }).roles || []).filter((r) => r.active !== false).map((r) => ({ code: r.code, name: r.name })).sort((a, b) => a.name.localeCompare(b.name));

    /* ---------- PO approval levels */
    if (p2 === 'po-levels') {
      const roles = (staff() || { roles: [] }).roles || [];
      const dto = () => db.poLevels.map((l) => Object.assign({}, l, { roleName: (roles.find((r) => r.code === l.roleCode) || {}).name || l.roleCode }));
      if (method === 'GET') return dto();
      const list = body.levels || [];
      if (list.length > 6) err(400, 'Up to 6 approval levels', 'levels');
      list.forEach((x, i) => {
        if (!clean(x.name, 60)) err(400, `Level ${i + 1}: enter the name`, 'levels');
        if (!clean(x.roleCode, 30)) err(400, `Level ${i + 1}: choose the role that approves`, 'levels');
        if (x.fromAmount == null || x.fromAmount < 0) err(400, `Level ${i + 1}: enter the PO value from which it applies`, 'levels');
        if (i > 0 && x.fromAmount < list[i - 1].fromAmount) err(400, `Level ${i + 1} starts below level ${i}: list the levels from the smallest value up`, 'levels');
      });
      db.poLevels = list.map((x, i) => ({ id: i + 1, levelNo: i + 1, name: clean(x.name, 60), roleCode: String(x.roleCode).toUpperCase(), fromAmount: Number(x.fromAmount), active: x.active !== false }));
      save(db); return dto();
    }

    /* ---------- stock */
    if (p2 === 'stock') {
      const sid = q.get('storeId') ? Number(q.get('storeId')) : null;
      if (sid) checkStore(db, sid, who);
      const ids = sid ? [sid] : myStoreIds(db, who);
      if (p3 === 'batches') {
        const itemId = Number(q.get('itemId')), empty = q.get('empty') === '1';
        return db.batches.filter((b) => b.itemId === itemId && ids.includes(b.storeId) && (empty || b.qty > 0)).map((b) => Object.assign({}, b, { storeName: (db.stores.find((s) => s.id === b.storeId) || {}).name }))
          .sort((a, b) => a.storeName.localeCompare(b.storeName) || String(a.expiryDate || '9999').localeCompare(String(b.expiryDate || '9999')) || a.batchId - b.batchId);
      }
      if (p3 === 'ledger') {
        const itemId = Number(q.get('itemId')), t = q.get('to') || today(), f = q.get('from') || H.opd.addDays(t, -90);
        return db.txns.filter((x) => x.storeId === sid && x.itemId === itemId).filter((x) => { const d = x.txnAt.slice(0, 10); return d >= f && d <= t; })
          .map((x) => { const b = db.batches.find((y) => y.batchId === x.batchId) || {}; return Object.assign({}, x, { batchNo: b.batchNo, expiryDate: b.expiryDate }); }).reverse();
      }
      const t = (q.get('q') || '').trim().toLowerCase(), cat = Number(q.get('categoryId')) || null, mode = (q.get('show') || 'all').toLowerCase(), tdy = today(), near = H.opd.addDays(tdy, 90);
      return db.items.map((i) => {
        const bs = db.batches.filter((b) => b.itemId === i.id && ids.includes(b.storeId));
        const live = bs.filter((b) => b.qty > 0);
        const l = sid ? db.levels.find((x) => x.itemId === i.id && x.storeId === sid) || {} : {};
        const k = db.categories.find((x) => x.id === i.categoryId) || {};
        return { itemId: i.id, code: i.code, name: i.name, genericName: i.genericName, categoryName: k.name, categoryId: i.categoryId, issueUom: i.issueUom, purchaseUom: i.purchaseUom, packSize: i.packSize,
          qty: r2(bs.reduce((s, b) => s + b.qty, 0)), costValue: r2(bs.reduce((s, b) => s + b.qty * b.unitCost, 0)), mrpValue: r2(bs.reduce((s, b) => s + b.qty * b.unitMrp, 0)),
          batches: live.length, nearestExpiry: live.map((b) => b.expiryDate).filter(Boolean).sort()[0] || null, active: i.active,
          reorderLevel: l.reorderLevel ?? i.reorderLevel, minLevel: l.minLevel ?? i.minLevel, maxLevel: l.maxLevel ?? i.maxLevel, rackNo: l.rackNo || null };
      }).filter((r) => (r.active || r.qty > 0) && (!cat || r.categoryId === cat) && (!t || like(t, r.name, r.genericName) || r.code.toLowerCase() === t)
        && (mode === 'zero' || mode === 'low' || r.qty > 0)
        && (mode !== 'low' || (r.reorderLevel != null && r.qty <= r.reorderLevel))
        && (mode !== 'near' || (r.nearestExpiry && r.nearestExpiry <= near))
        && (mode !== 'expired' || (r.nearestExpiry && r.nearestExpiry < tdy)))
        .sort((a, b) => (['near', 'expired'].includes(mode) ? String(a.nearestExpiry).localeCompare(String(b.nearestExpiry)) : 0) || a.name.localeCompare(b.name));
    }

    /* ---------- opening stock */
    if (p2 === 'opening') {
      const dto = (e, withLines) => { const s = db.stores.find((x) => x.id === e.storeId) || {}; const o = Object.assign({}, e, { storeName: s.name, lineCount: e.lines.length });
        if (withLines) o.lines = e.lines.map((l) => { const i = db.items.find((x) => x.id === l.itemId) || {}; return Object.assign({}, l, { itemCode: i.code, itemName: i.name, issueUom: i.issueUom, packSize: i.packSize }); });
        else delete o.lines; return o; };
      if (method === 'GET' && p3 === 'one') { const e = db.entries.find((x) => x.id === id); if (!e) err(404, 'Entry not found'); return dto(e, true); }
      if (method === 'GET') { const sid = Number(q.get('storeId')) || null; return db.entries.filter((e) => !sid || e.storeId === sid).slice().reverse().map((e) => dto(e)); }
      if (!body.storeId) err(400, 'Choose the store', 'storeId');
      const st = checkStore(db, body.storeId, who);
      const lines = (body.lines || []).filter((x) => x.itemId);
      if (!lines.length) err(400, 'Add the items and quantities', 'lines');
      const date = body.entryDate || today(); if (date > today()) err(400, 'The date cannot be in the future', 'entryDate');
      const errs = [], ok = [];
      lines.forEach((x, i) => {
        const n = i + 1, it = db.items.find((y) => y.id === Number(x.itemId) && y.active);
        if (!it) { errs.push(`Line ${n}: the item is not in the item master`); return; }
        const batch = (clean(x.batchNo, 40) || '').toUpperCase();
        if (it.batchControl && !batch) errs.push(`Line ${n} (${it.name}): enter the batch number`);
        if (it.expiryControl && !x.expiryDate) errs.push(`Line ${n} (${it.name}): enter the expiry date`);
        if (!(Number(x.qty) > 0)) { errs.push(`Line ${n} (${it.name}): enter the quantity`); return; }
        if (x.packCost == null || x.packCost < 0) { errs.push(`Line ${n} (${it.name}): enter the cost per pack`); return; }
        if (x.packMrp == null || x.packMrp < 0) { errs.push(`Line ${n} (${it.name}): enter the MRP per pack`); return; }
        if (x.packMrp > 0 && x.packCost > x.packMrp) errs.push(`Line ${n} (${it.name}): the cost is more than the MRP`);
        ok.push({ it, batch, exp: x.expiryDate || null, qty: Number(x.qty), unitCost: r4(x.packCost / it.packSize), unitMrp: r4(x.packMrp / it.packSize) });
      });
      if (errs.length) { const e = new Error(errs[0]); e.status = 400; e.errors = { lines: errs.slice(0, 10) }; throw e; }
      const keys = ok.map((x) => [x.it.id, x.batch, x.exp, x.unitMrp].join('|')); const d = keys.find((k, i) => keys.indexOf(k) !== i);
      if (d) { const x = ok[keys.indexOf(d)]; err(400, `${x.it.name} batch ${x.batch} is listed twice. Add the quantities on one line.`, 'lines'); }
      const k = 'OPSTOCK' + fy(); db.counters[k] = (db.counters[k] || 0) + 1;
      const e = { id: next(db, 'entry'), entryNo: `OS/${fy()}/${pad(db.counters[k], 6)}`, storeId: st.id, entryType: 'OPENING', entryDate: date, remarks: clean(body.remarks, 500),
        totalValue: r2(ok.reduce((s, x) => s + x.qty * x.unitCost, 0)), createdAt: now(), createdBy: who, lines: [] };
      ok.forEach((x, i) => {
        const batchId = stockIn(db, { storeId: st.id, itemId: x.it.id, batchNo: x.batch, expiryDate: x.exp, unitMrp: x.unitMrp, unitCost: x.unitCost, qty: x.qty, txnType: 'OPENING', refType: 'OPENING', refId: e.id, refNo: e.entryNo, who });
        e.lines.push({ lineNo: i + 1, itemId: x.it.id, batchId, batchNo: x.batch, expiryDate: x.exp, qty: x.qty, unitCost: x.unitCost, unitMrp: x.unitMrp });
      });
      db.entries.push(e);
      return done(dto(e, true));
    }
    err(404, 'Not found');
  });

  H.scmOffline = { load, save, stockIn, stockOut, checkStore, myStoreIds };
})();
