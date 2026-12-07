/*
 * Offline test mode for the employee master and user logins. Same rules as Staff/StaffService.cs.
 * Load after hmis.js. Does nothing when a server is configured.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  if (!H || !H.config.offline) return;
  const { store, offline } = H;
  const KEY = 'hmis.mock.staff';
  // Same list, screens and levels as sec.Permission and sec.Screen (database/050_role_levels.sql).
  const SCREENS = new Map([
    ['PAT_RECORDS', 'Patient records', 10],
    ['OPD_VISITS', 'Appointments and OPD visits', 10],
    ['OPD_MASTERS', 'OPD masters: departments, doctors, schedules', 20],
    ['EMR_NOTES', 'Consultation notes and orders', 10],
    ['EMR_MASTERS', 'Drug list and shared templates', 20],
    ['BILL_OP', 'OP bills and payments', 10],
    ['BILL_IP', 'IP bills (in-patient account)', 20],
    ['BILL_MASTERS', 'Services, tariffs, companies and insurers', 30],
    ['IPD_ADMIT', 'Admissions and deposits', 10],
    ['IPD_MASTERS', 'Buildings, wards, rooms and beds', 20],
    ['LAB_COLLECT', 'Sample collection', 10],
    ['LAB_RESULT', 'Lab results and verification', 20],
    ['LAB_MASTERS', 'Lab tests, parameters and ranges', 30],
    ['SCM_STOCK', 'Stock, batches and stock ledger', 10],
    ['SCM_OPENING', 'Opening stock', 20],
    ['SCM_MASTERS', 'Stores, items, vendors and PO levels', 30],
    ['AST_REGISTER', 'Asset register', 10],
    ['MNT_JOBS', 'Complaints and maintenance jobs', 10],
    ['ER_DESK', 'Emergency registration and board', 10],
    ['ER_CLINICAL', 'Emergency triage and care', 20],
    ['ER_MASTERS', 'Emergency bays set-up', 30],
    ['NUR_CHART', 'Nursing chart', 10],
    ['NUR_MASTERS', 'Nursing forms set-up', 20],
    ['ABDM_SETUP', 'ABDM set-up', 10],
    ['ADM_EMP', 'Employees', 10],
    ['ADM_FAC', 'Organisation, units and departments', 20],
    ['ADM_LISTS', 'Lists and codes', 30],
    ['ADM_USERS', 'Logins, roles and permissions', 40],
    ['STD_FORMS', 'Forms (design and publish)', 10],
    ['STD_REPORTS', 'Reports (design)', 20],
    ['STD_DASH', 'Dashboards (design)', 30],
    ['STD_PRINTS', 'Print templates (design)', 40],
    ['STD_DATALISTS', 'Data lists (design)', 50],
    ['STD_MENU', 'Menus and modules', 60],
    ['STD_MESSAGES', 'Messages and schedules', 70]
  ].map(([code, name, sort]) => [code, { name, sort }]));
  const PERMS = [
    ['abdm.manage', 'ABDM', 'ABDM set-up: check the keys, register the bridge URL, registration counters and their QR codes, message log', 10, 'ABDM_SETUP', 'Modify'],
    ['masters.lookups', 'ADMIN', 'Edit lists and codes', 10, 'ADM_LISTS', 'Modify'],
    ['masters.facilities', 'ADMIN', 'Edit facilities and departments', 20, 'ADM_FAC', 'Modify'],
    ['masters.employees', 'ADMIN', 'Add and edit employees', 30, 'ADM_EMP', 'Modify'],
    ['admin.users', 'ADMIN', 'Manage users and roles', 40, 'ADM_USERS', 'Modify'],
    ['assets.view', 'ASSETS', 'See the asset register', 10, 'AST_REGISTER', 'View'],
    ['assets.manage', 'ASSETS', 'Add and change assets, asset categories and Stores items that are assets', 20, 'AST_REGISTER', 'Modify'],
    ['bill.create', 'BILLING', 'Make OP bills and collect payments', 10, 'BILL_OP', 'Create'],
    ['bill.cancel', 'BILLING', 'Cancel bills', 20, 'BILL_OP', 'Action'],
    ['bill.discount.approve', 'BILLING', 'Approve discounts above the role limit', 30, 'BILL_OP', 'Action'],
    ['masters.billing', 'BILLING', 'Edit services, tariffs, companies and insurers', 40, 'BILL_MASTERS', 'Modify'],
    ['ipbill.manage', 'BILLING', 'IP billing: post and cancel charges, packages, final bill, refunds and discharge', 100, 'BILL_IP', 'Modify'],
    ['emr.masters', 'EMR', 'Edit the drug list and shared templates', 100, 'EMR_MASTERS', 'Modify'],
    ['emr.view', 'EMR', 'See consultation notes and the patient\'s clinical history', 100, 'EMR_NOTES', 'View'],
    ['emr.write', 'EMR', 'Write consultation notes, prescriptions, orders, referrals and certificates', 100, 'EMR_NOTES', 'Create'],
    ['er.desk', 'ER', 'Register emergency patients and see the emergency board', 10, 'ER_DESK', 'Create'],
    ['er.clinical', 'ER', 'Triage, bays, doctor, medico-legal details and disposition of emergency patients', 20, 'ER_CLINICAL', 'Modify'],
    ['er.manage', 'ER', 'Set up emergency bays', 30, 'ER_MASTERS', 'Modify'],
    ['patient.view', 'FRONT_OFFICE', 'View patient records', 10, 'PAT_RECORDS', 'View'],
    ['patient.register', 'FRONT_OFFICE', 'Register new patients', 20, 'PAT_RECORDS', 'Create'],
    ['patient.edit', 'FRONT_OFFICE', 'Change patient details', 30, 'PAT_RECORDS', 'Modify'],
    ['ipd.masters', 'IPD', 'Set up buildings, wards, rooms, beds, bed types and nursing stations', 10, 'IPD_MASTERS', 'Modify'],
    ['ipd.admit', 'IPD', 'Admit patients, take deposits, cancel an admission made in error', 100, 'IPD_ADMIT', 'Create'],
    ['lab.collect', 'LAB', 'Collect samples and print sample labels', 100, 'LAB_COLLECT', 'Create'],
    ['lab.masters', 'LAB', 'Set up lab tests, parameters and normal ranges', 100, 'LAB_MASTERS', 'Modify'],
    ['lab.result', 'LAB', 'Receive samples and enter lab results', 100, 'LAB_RESULT', 'Modify'],
    ['lab.verify', 'LAB', 'Verify (authorise) lab reports', 100, 'LAB_RESULT', 'Action'],
    ['mnt.work', 'MAINT', 'Work on complaints and maintenance jobs of their team', 10, 'MNT_JOBS', 'Modify'],
    ['mnt.manage', 'MAINT', 'Assign jobs, set teams and response times, plan preventive maintenance', 20, 'MNT_JOBS', 'Action'],
    ['nur.chart', 'NUR', 'Chart for in-patients of one\'s nursing stations: vitals, medicines given, intake and output, assessments, notes and handover', 10, 'NUR_CHART', 'Create'],
    ['nur.view', 'NUR', 'Read the nursing chart of in-patients', 20, 'NUR_CHART', 'View'],
    ['nur.manage', 'NUR', 'Switch nursing forms on or off for NABH and set their time limits', 30, 'NUR_MASTERS', 'Modify'],
    ['opd.book', 'OPD', 'Book appointments and register OPD visits', 10, 'OPD_VISITS', 'Create'],
    ['opd.queue', 'OPD', 'Call, start, complete or cancel OPD visits', 20, 'OPD_VISITS', 'Modify'],
    ['opd.masters', 'OPD', 'Edit departments, doctors and OPD schedules', 30, 'OPD_MASTERS', 'Modify'],
    ['scm.masters', 'SCM', 'Set up stores, items, vendors and PO approval levels', 10, 'SCM_MASTERS', 'Modify'],
    ['scm.stock.view', 'SCM', 'See stock, batches, expiry and the stock ledger', 20, 'SCM_STOCK', 'View'],
    ['scm.opening', 'SCM', 'Enter opening stock', 30, 'SCM_OPENING', 'Create'],
    ['fx.forms.design', 'STUDIO', 'Design forms and publish them', 10, 'STD_FORMS', 'Modify'],
    ['fx.datalists.design', 'STUDIO', 'Write data lists (queries that fill drop-downs and search fields)', 20, 'STD_DATALISTS', 'Modify'],
    ['fx.reports.design', 'STUDIO', 'Design reports', 30, 'STD_REPORTS', 'Modify'],
    ['fx.menu.design', 'STUDIO', 'Add modules and menu entries, hide built-in screens', 40, 'STD_MENU', 'Modify'],
    ['fx.dashboards.design', 'STUDIO', 'Design dashboards', 100, 'STD_DASH', 'Modify'],
    ['fx.messages.manage', 'STUDIO', 'Manage messages and schedules', 100, 'STD_MESSAGES', 'Modify'],
    ['fx.prints.design', 'STUDIO', 'Design print templates', 100, 'STD_PRINTS', 'Modify'],
    ['fx.reports.sql', 'STUDIO', 'Write SQL queries for reports', 100, 'STD_REPORTS', 'Action']
  ].map(([code, module, name, sortOrder, screenCode, level]) => {
    const s = screenCode ? SCREENS.get(screenCode) : null;
    return { code, module, name, sortOrder, screenCode, screenName: s ? s.name : null, screenSort: s ? s.sort : 0, level };
  });
  const ALL = PERMS.map((p) => p.code);
  const seedRoles = () => [
    { id: 1, code: 'ADMIN', name: 'System administrator', description: 'Full access, including users and masters', isSystem: true, active: true, discountLimit: 100, permissions: ALL.slice() },
    { id: 2, code: 'FRONT_OFFICE', name: 'Front office executive', description: 'Registers patients, books appointments, issues tokens', isSystem: true, active: true, discountLimit: 5,
      permissions: ['patient.view', 'patient.register', 'patient.edit', 'opd.book', 'opd.queue', 'bill.create'] },
    { id: 3, code: 'DOCTOR', name: 'Doctor', description: 'Clinical access, consultation queue', isSystem: true, active: true, discountLimit: null, permissions: ['patient.view', 'opd.queue'] },
    { id: 4, code: 'NURSE', name: 'Nurse', description: 'Ward and queue access', isSystem: true, active: true, discountLimit: null, permissions: ['patient.view', 'opd.queue'] },
    { id: 5, code: 'BILLING', name: 'Billing executive', description: 'Billing access', isSystem: true, active: true, discountLimit: 10, permissions: ['patient.view', 'bill.create', 'bill.cancel', 'ipbill.manage'] },
    { id: 6, code: 'STORE_KEEPER', name: 'Store keeper', description: 'Runs a store: opening stock, indents, issues, receipts and stock checks', isSystem: true, active: true, discountLimit: null, permissions: ['scm.stock.view', 'scm.opening'] },
    { id: 7, code: 'PHARMACIST', name: 'Pharmacist', description: 'Runs the pharmacy store and sells to patients', isSystem: true, active: true, discountLimit: null, permissions: ['scm.stock.view', 'scm.opening'] },
    { id: 8, code: 'PURCHASE_OFFICER', name: 'Purchase officer', description: 'Maintains items and vendors, raises purchase orders and receives goods', isSystem: true, active: true, discountLimit: null, permissions: ['scm.masters', 'scm.stock.view'] },
    { id: 9, code: 'PURCHASE_HEAD', name: 'Purchase head', description: 'Approves purchase orders', isSystem: true, active: true, discountLimit: null, permissions: ['scm.masters', 'scm.stock.view'] },
    { id: 10, code: 'MAINT_TECH', name: 'Maintenance technician', description: 'Engineer or technician in Biomedical, IT, Engineering, Housekeeping or Transport: works on the team\'s jobs', isSystem: true, active: true, discountLimit: null, permissions: ['assets.view', 'mnt.work'] },
    { id: 11, code: 'MAINT_SUP', name: 'Maintenance supervisor', description: 'Head of a maintenance team: assigns jobs, keeps the asset register, plans preventive maintenance', isSystem: true, active: true, discountLimit: null, permissions: ['assets.view', 'assets.manage', 'mnt.work', 'mnt.manage'] },
    { id: 12, code: 'ER_RECEPTION', name: 'Emergency reception', description: 'Registers emergency patients, including unknown patients, and medico-legal cases', isSystem: true, active: true, discountLimit: null, permissions: ['er.desk', 'patient.view'] },
    { id: 13, code: 'ER_NURSE', name: 'Emergency nurse', description: 'Triage, vitals, bays and the emergency board', isSystem: true, active: true, discountLimit: null, permissions: ['er.desk', 'er.clinical', 'patient.view'] },
    { id: 14, code: 'ER_DOCTOR', name: 'Emergency doctor', description: 'Sees emergency patients: note, orders, medicines, admission advice and disposition', isSystem: true, active: true, discountLimit: null, permissions: ['er.desk', 'er.clinical', 'patient.view', 'emr.write', 'emr.view'] },
    { id: 15, code: 'NURSE', name: 'Ward nurse', description: 'Charts for the patients of her nursing stations: vitals, medicine chart, intake and output, assessments, notes and handover', isSystem: true, active: true, discountLimit: null, permissions: ['nur.chart', 'nur.view', 'patient.view'] },
    { id: 16, code: 'NURSE_INCHARGE', name: 'Nursing in-charge', description: 'Ward nurse, and reads every nursing station\'s chart', isSystem: true, active: true, discountLimit: null, permissions: ['nur.chart', 'nur.view', 'nur.manage', 'patient.view'] }
  ].map((r) => Object.assign({ createdAt: new Date().toISOString(), createdBy: 'seed', updatedAt: null, updatedBy: null }, r));

  function load() {
    let db = store.get(KEY, null);
    if (db) { if (!db.roles) { db.roles = seedRoles(); db.seq.role = 16; store.set(KEY, db); } return db; }
    db = { employees: [], users: [], roles: seedRoles(), seq: { emp: 0, user: 1, role: 16 } };
    db.users.push({ id: 1, username: 'admin', displayName: 'Administrator', email: null, mobile: null, active: true, locked: false, mustChangePassword: false,
      hasPassword: true, lastLoginAt: null, createdAt: new Date().toISOString(), createdBy: 'seed', employeeId: null, roles: ['ADMIN'] });
    store.set(KEY, db);
    return db;
  }
  const save = (db) => store.set(KEY, db);
  const opd = () => store.get('hmis.mock.opd', null);
  const saveOpd = (o) => store.set('hmis.mock.opd', o);
  const clean = (v, max) => { const t = String(v ?? '').trim(); return t ? t.slice(0, max) : null; };
  const nm = (e) => [e.firstName, e.middleName, e.lastName].filter(Boolean).join(' ');
  function err(status, message, field) { const e = new Error(message); e.status = status; if (field) e.errors = { [field]: [message] }; throw e; }
  function many(errors) { const k = Object.keys(errors); err(400, k.length === 1 ? errors[k[0]][0] : 'Some fields need attention'); }
  const lookupOk = (type, code) => !code || (offline.lookups()[type] || []).some((x) => x.code === code && x.active);
  const depName = (id) => { const o = opd(); const d = o && o.departments.find((x) => x.id === id); return d ? d.name : ''; };

  function empDto(db, e, withPhoto) {
    const u = db.users.find((x) => x.employeeId === e.id);
    const o = opd();
    const doc = o && o.doctors.find((x) => x.employeeId === e.id);
    const rt = e.reportsToId ? db.employees.find((x) => x.id === e.reportsToId) : null;
    const { photo, ...rest } = e;
    return Object.assign(rest, {
      name: nm(e), departmentName: depName(e.departmentId), designation: e.designationCode ? H.lookupName('DESIGNATION', e.designationCode) : null,
      reportsToName: rt ? nm(rt) : null, hasPhoto: !!photo, userId: u ? u.id : null, username: u ? u.username : null,
      doctorId: doc ? doc.id : null, doctorCode: doc ? doc.code : null
    }, withPhoto && photo ? { photo } : {});
  }
  function userDto(db, u) {
    const e = u.employeeId ? db.employees.find((x) => x.id === u.employeeId) : null;
    const o = opd();
    const doc = o && o.doctors.find((x) => x.userId === u.id);
    return Object.assign({}, u, { employeeCode: e ? e.code : null, employeeName: e ? nm(e) : null, doctorId: doc ? doc.id : null, doctorCode: doc ? doc.code : null, doctorName: doc ? doc.name : null });
  }
  function tempPassword() {
    const chars = 'ABCDEFGHJKMNPQRSTUVWXYZabcdefghjkmnpqrstuvwxyz23456789';
    for (;;) {
      const a = new Uint32Array(10); crypto.getRandomValues(a);
      const p = Array.from(a, (n) => chars[n % chars.length]).join('');
      if (/\d/.test(p) && /[A-Za-z]/.test(p)) return p;
    }
  }

  /* ---------------- roles: same rules as Staff/Roles.cs */
  const activeHolders = (db, code) => db.users.filter((u) => u.active && u.roles.includes(code));
  function roleDto(db, r, withUsers) {
    const d = Object.assign({}, r, { userCount: activeHolders(db, r.code).length, permissions: r.code === 'ADMIN' ? ALL.slice() : r.permissions.slice().sort() });
    if (withUsers) d.users = db.users.filter((u) => u.roles.includes(r.code)).map((u) => ({ id: u.id, username: u.username, displayName: u.displayName, active: u.active }))
      .sort((a, b) => (b.active - a.active) || a.displayName.localeCompare(b.displayName));
    return d;
  }
  // Mirror of StaffService RoleAccess: forms (View, Modify, Create) and reports (View), kept on the items in hmis.mock.fx.
  // Dashboards and data lists are not kept in offline test mode.
  function itemAccess() {
    const fx = store.get('hmis.mock.fx', {});
    const codes = (v) => (v || []).map((x) => String(x).toUpperCase());
    const forms = (fx.forms || []).map((f) => ({ kind: 'form', code: f.code, name: f.name, active: f.active !== false, levels: ['View', 'Modify', 'Create'],
      view: codes(f.viewRoles ?? f.entryRoles), modify: codes(f.modifyRoles ?? f.entryRoles), create: codes(f.entryRoles) }));
    const reps = (fx.reports || []).map((r) => ({ kind: 'report', code: r.code, name: r.name, active: r.active !== false, levels: ['View'], view: codes(r.roles), modify: [], create: [] }));
    return [...forms, ...reps].sort((a, b) => a.kind.localeCompare(b.kind) || a.name.localeCompare(b.name));
  }
  function saveItemAccess(db, roleId, body, who) {
    const role = db.roles.find((x) => x.id === roleId); if (!role) err(404, 'Role not found');
    if (role.code === 'ADMIN') err(409, 'The Administrator role always has access to every form, report and dashboard. It cannot be changed here.');
    const changes = (body && body.changes) || [];
    if (!role.active && changes.some((x) => x.granted)) err(400, `The role '${role.name}' is inactive. Make it active first.`, 'roles');
    const fx = store.get('hmis.mock.fx', {}), rc = role.code;
    const groups = new Map();
    changes.forEach((ch) => {
      const kind = String(ch.kind || '').toLowerCase(), level = String(ch.level || '');
      if (!['form', 'report'].includes(kind)) err(400, `Unknown kind '${ch.kind}'`, 'kind');
      if (!['View', 'Modify', 'Create'].includes(level) || (kind !== 'form' && level !== 'View')) err(400, `Unknown level '${ch.level}'`, 'level');
      const k = kind + '|' + String(ch.code || '').toUpperCase();
      if (!groups.has(k)) groups.set(k, []); groups.get(k).push(Object.assign({}, ch, { kind, level }));
    });
    groups.forEach((list, k) => {
      const [kind, code] = k.split('|');
      const it = (kind === 'form' ? fx.forms : fx.reports || []).find((x) => x.code === code);
      if (!it) err(400, `The ${kind} '${code}' does not exist`, 'code');
      const create = [...(kind === 'form' ? it.entryRoles || [] : [])];
      const view = [...(kind === 'form' ? (it.viewRoles ?? it.entryRoles ?? []) : (it.roles || []))];
      const modify = [...(kind === 'form' ? (it.modifyRoles ?? it.entryRoles ?? []) : [])];
      const before = { view: view.join(), modify: modify.join(), create: create.join() };
      const add = (a) => { if (!a.includes(rc)) a.push(rc); }, del = (a) => { const i = a.indexOf(rc); if (i >= 0) a.splice(i, 1); };
      list.forEach((ch) => {
        if (ch.granted) { add(view); if (ch.level === 'Create') add(create); if (ch.level === 'Modify') add(modify); }
        else if (ch.level === 'View') { del(view); del(create); del(modify); }
        else if (ch.level === 'Create') del(create); else del(modify);
      });
      [['View', before.view, view], ['Modify', before.modify, modify], ['Create', before.create, create]].forEach(([lv, b, a]) => {
        if (a.join() === b) return;
        if (!b) err(400, `'${it.name}' is open to every signed-in user at ${lv}. Limiting it here would cut off everyone else. Set its roles in its designer first.`, 'access');
        if (!a.length) err(400, `'${it.name}' would be open to every signed-in user at ${lv} if this role is taken off. Keep another role on it.`, 'access');
      });
      if (kind === 'form') Object.assign(it, { entryRoles: create, viewRoles: view, modifyRoles: modify });
      else it.roles = view;
      offline.audit(kind === 'form' ? 'FxForm' : 'FxReport', code, 'U', before, { view: view.join(), modify: modify.join(), create: create.join(), roleCode: rc }, who);
    });
    if (!store.set('hmis.mock.fx', fx)) err(507, 'This browser has no room left in offline test mode.');
    return itemAccess();
  }

  function rolesRoute(db, method, parts, q, body, who) {
    const find = () => { const r = db.roles.find((x) => x.id === Number(q.get('id'))); if (!r) err(404, 'Role not found'); return r; };
    if (parts[2] === 'access') return method === 'GET' ? itemAccess() : saveItemAccess(db, Number(q.get('roleId')), body, who);
    if (method === 'GET' && parts[2] === 'one') return roleDto(db, find(), true);
    if (method === 'GET') return db.roles.filter((r) => r.active || q.get('all') === '1').map((r) => roleDto(db, r)).sort((a, b) => a.name.localeCompare(b.name));
    if (method === 'DELETE') {
      const r = find();
      if (r.isSystem) err(409, 'Built-in roles cannot be deleted. Switch the role off instead.');
      const n = db.users.filter((u) => u.roles.includes(r.code)).length;
      if (n) err(409, `${n} login(s) hold this role. Take it off them in Users first, or switch the role off.`);
      db.roles = db.roles.filter((x) => x !== r); save(db);
      return null;
    }
    const isNew = method === 'POST';
    const old = isNew ? null : find();
    const name = clean(body.name, 100), description = clean(body.description, 300), active = body.active !== false;
    const perms = [...new Set((body.permissions || []).map((p) => String(p).trim().toLowerCase()).filter(Boolean))].sort();
    const errs = {};
    if (!name) errs.name = ['Enter the role name'];
    const lim = body.discountLimit == null || body.discountLimit === '' ? null : Number(body.discountLimit);
    if (lim != null && !(lim >= 0 && lim <= 100)) errs.discountLimit = ['The discount limit is a % from 0 to 100'];
    if (Object.keys(errs).length) many(errs);
    const unknown = perms.find((p) => !ALL.includes(p));
    if (unknown) err(400, `The permission '${unknown}' is not in the list any more. Reload the screen.`, 'permissions');
    if (old && old.code === 'ADMIN') err(409, 'The Administrator role always has every permission. It cannot be changed or switched off.');
    if (db.roles.some((r) => r !== old && r.name.toLowerCase() === name.toLowerCase())) err(400, `Another role is already called '${name}'`, 'name');
    if (old && old.active && !active) { const n = activeHolders(db, old.code).length; if (n) err(409, `${n} active login(s) hold this role. Take the role off them in Users first, then switch it off.`); }
    let r = old;
    if (isNew) {
      let stem = name.toUpperCase().replace(/[^A-Z0-9]+/g, '_').replace(/^_+|_+$/g, '') || 'ROLE';
      if (stem.length > 26) stem = stem.slice(0, 26).replace(/_+$/, '');
      let code = stem;
      for (let n = 2; db.roles.some((x) => x.code === code); n++) code = stem + '_' + n;
      db.seq.role = (db.seq.role || 5) + 1;
      r = { id: db.seq.role, code, isSystem: false, createdAt: new Date().toISOString(), createdBy: who, updatedAt: null, updatedBy: null };
      db.roles.push(r);
    } else Object.assign(r, { updatedAt: new Date().toISOString(), updatedBy: who });
    Object.assign(r, { name, description, active, discountLimit: lim == null ? null : Math.round(lim * 100) / 100, permissions: perms });
    save(db);
    return roleDto(db, r, true);
  }

  offline.handlers.push(async ({ method, parts, q, body, who }) => {
    const p1 = parts[1];
    if (!['employees', 'users', 'roles', 'permissions'].includes(p1)) return offline.PASS;
    const db = load();
    body = body || {};
    const today = H.today();

    if (p1 === 'permissions') return PERMS;
    if (p1 === 'roles') return rolesRoute(db, method, parts, q, body, who);

    if (p1 === 'employees') {
      if (method === 'GET' && parts[2] === 'one') {
        const e = db.employees.find((x) => x.id === Number(q.get('id')));
        if (!e) err(404, 'Employee not found');
        return empDto(db, e, true);
      }
      if (method === 'GET') {
        const term = (q.get('q') || '').toLowerCase(), dep = Number(q.get('departmentId')) || null, all = q.get('all') === '1';
        return db.employees.filter((e) => (all || e.active) && (!dep || e.departmentId === dep) &&
          (!term || nm(e).toLowerCase().includes(term) || e.code.toLowerCase().includes(term) || String(e.mobile || '').includes(term)))
          .map((e) => empDto(db, e)).sort((a, b) => a.name.localeCompare(b.name)).slice(0, Number(q.get('limit')) || 300);
      }
      const isNew = method === 'POST';
      const id = isNew ? null : Number(q.get('id'));
      const errs = {};
      const first = clean(body.firstName, 60), mobile = clean(body.mobile, 15), email = clean(body.email, 120);
      if (!first) errs.firstName = ['Enter the first name'];
      if (!body.departmentId) errs.departmentId = ['Choose the department'];
      if (mobile && !H.valid.mobileIN(mobile)) errs.mobile = ['Enter a 10-digit mobile number'];
      if (email && !H.valid.email(email)) errs.email = ['Enter a valid email address'];
      const latestDob = (Number(today.slice(0, 4)) - 14) + today.slice(4);
      if (body.dob && (body.dob < '1930-01-01' || body.dob > latestDob)) errs.dob = ['Check the date of birth'];
      if (body.dateOfJoining && body.dateOfLeaving && body.dateOfLeaving < body.dateOfJoining) errs.dateOfLeaving = ['Leaving date cannot be before the joining date'];
      if (id && Number(body.reportsToId) === id) errs.reportsToId = ['An employee cannot report to himself or herself'];
      if (body.photo && body.photo.length > 700000) errs.photo = ['The photo is larger than 500 KB'];
      if (Object.keys(errs).length) many(errs);
      if (!lookupOk('DESIGNATION', body.designationCode)) err(400, 'Choose a designation from the list', 'designationCode');
      const active = body.active !== false && !(body.dateOfLeaving && body.dateOfLeaving <= today);
      const values = {
        title: clean(body.title, 20), firstName: first, middleName: clean(body.middleName, 60), lastName: clean(body.lastName, 60), gender: clean(body.gender, 20),
        dob: body.dob || null, mobile, email, departmentId: Number(body.departmentId), designationCode: clean(body.designationCode, 20),
        staffCategoryCode: clean(body.staffCategoryCode, 20), employmentTypeCode: clean(body.employmentTypeCode, 20),
        dateOfJoining: body.dateOfJoining || null, dateOfLeaving: body.dateOfLeaving || null, reportsToId: Number(body.reportsToId) || null, active
      };
      let e;
      if (isNew) {
        db.seq.emp = (db.seq.emp || 0) + 1;
        e = Object.assign({ id: db.seq.emp, code: 'EMP' + String(db.seq.emp).padStart(5, '0'), photo: body.photo || null }, values);
        db.employees.push(e);
      } else {
        e = db.employees.find((x) => x.id === id);
        if (!e) err(404, 'Employee not found');
        const wasActive = e.active;
        Object.assign(e, values);
        if (body.photo != null) e.photo = body.photo || null;
        const u = db.users.find((x) => x.employeeId === e.id);
        if (wasActive && !active && u) u.active = false;
      }
      if (!save(db)) err(507, 'This browser has no room left in offline test mode. Use a smaller photo.');
      return empDto(db, e, true);
    }

    // ---------------- users
    if (method === 'GET' && parts[2] === 'one') {
      const u = db.users.find((x) => x.id === Number(q.get('id')));
      if (!u) err(404, 'User not found');
      return userDto(db, u);
    }
    if (method === 'GET') {
      const term = (q.get('q') || '').toLowerCase(), all = q.get('all') === '1';
      return db.users.filter((u) => (all || u.active) && (!term || u.username.includes(term) || u.displayName.toLowerCase().includes(term)))
        .map((u) => userDto(db, u)).sort((a, b) => a.displayName.localeCompare(b.displayName));
    }
    if (method === 'POST' && (parts[2] === 'reset-password' || parts[2] === 'unlock')) {
      const u = db.users.find((x) => x.id === Number(q.get('id')));
      if (!u) err(404, 'User not found');
      u.locked = false;
      if (parts[2] === 'unlock') { save(db); return userDto(db, u); }
      u.mustChangePassword = true; u.hasPassword = true;
      save(db);
      return { user: userDto(db, u), temporaryPassword: tempPassword() };
    }
    const isNew = method === 'POST';
    const id = isNew ? null : Number(q.get('id'));
    const username = String(body.username || '').trim().toLowerCase();
    const display = clean(body.displayName, 100), email = clean(body.email, 120), mobile = clean(body.mobile, 15);
    const link = String(body.linkType || 'NONE').toUpperCase();
    const roles = [...new Set((body.roles || []).map((r) => String(r).toUpperCase()))];
    const errs = {};
    if (isNew && !/^[a-z0-9._-]{3,50}$/.test(username)) errs.username = ['Use 3 to 50 small letters, digits, dot, - or _ (no spaces)'];
    if (!display) errs.displayName = ['Enter the name shown on screen'];
    if (email && !H.valid.email(email)) errs.email = ['Enter a valid email address'];
    if (mobile && !H.valid.mobileIN(mobile)) errs.mobile = ['Enter a 10-digit mobile number'];
    if (link === 'EMPLOYEE' && !body.employeeId) errs.employeeId = ['Choose the employee'];
    if (link === 'DOCTOR' && !body.doctorId) errs.doctorId = ['Choose the doctor'];
    if (!roles.length) errs.roles = ['Give the login at least one role'];
    if (Object.keys(errs).length) many(errs);
    const held = id ? ((db.users.find((x) => x.id === id) || {}).roles || []) : [];
    roles.forEach((c) => {
      const r = db.roles.find((x) => x.code === c);
      if (!r) err(400, 'One of the roles is not in the list any more', 'roles');
      if (!r.active && !held.includes(c)) err(400, `The role '${r.name}' is inactive. Make it active in Roles and permissions first.`, 'roles');
    });
    const o = opd();
    let employeeId = null, doctorId = null;
    if (link === 'EMPLOYEE') {
      const e = db.employees.find((x) => x.id === Number(body.employeeId));
      if (!e) err(400, 'Choose the employee from the list', 'employeeId');
      if (!e.active) err(400, `${nm(e)} (${e.code}) is not an active employee`, 'employeeId');
      const other = db.users.find((x) => x.employeeId === e.id && x.id !== id);
      if (other) err(409, `${nm(e)} (${e.code}) already has the login '${other.username}'`);
      employeeId = e.id;
      const doc = o && o.doctors.find((x) => x.employeeId === e.id);
      doctorId = doc ? doc.id : null;
    } else if (link === 'DOCTOR') {
      const doc = o && o.doctors.find((x) => x.id === Number(body.doctorId));
      if (!doc) err(400, 'Choose the doctor from the list', 'doctorId');
      if (doc.userId && doc.userId !== id) err(409, `Dr ${doc.name} already has another login`);
      if (doc.employeeId) err(400, `Dr ${doc.name} is on the payroll. Link this login to the employee record instead; the doctor will use it too.`, 'doctorId');
      doctorId = doc.id;
    }
    let u, temp = null;
    if (isNew) {
      if (db.users.some((x) => x.username === username)) err(409, `The user name '${username}' is already taken`);
      db.seq.user = (db.seq.user || 1) + 1;
      temp = tempPassword();
      u = { id: db.seq.user, username, createdAt: new Date().toISOString(), createdBy: who, locked: false, mustChangePassword: true, hasPassword: true, lastLoginAt: null };
      db.users.push(u);
    } else {
      u = db.users.find((x) => x.id === id);
      if (!u) err(404, 'User not found');
      const active = body.active !== false;
      if (u.username === String(who).toLowerCase()) {
        if (!active) err(409, 'You cannot make your own login inactive');
        if (u.roles.includes('ADMIN') && !roles.includes('ADMIN')) err(409, 'You cannot remove the Administrator role from your own login');
      }
      if (u.roles.includes('ADMIN') && (!roles.includes('ADMIN') || !active) && !db.users.some((x) => x.id !== u.id && x.active && x.roles.includes('ADMIN')))
        err(409, 'This is the last active administrator. Give another login the Administrator role first.');
    }
    Object.assign(u, { displayName: display, email, mobile, employeeId, roles, active: body.active !== false });
    if (o) {
      o.doctors.forEach((d) => { if (d.userId === u.id && d.id !== doctorId) d.userId = null; });
      if (doctorId) o.doctors.find((d) => d.id === doctorId).userId = u.id;
      saveOpd(o);
    }
    save(db);
    return isNew ? { user: userDto(db, u), temporaryPassword: temp } : userDto(db, u);
  });

  // Doctors master (opd-offline.js) asks this for the employee's login.
  H.staffOffline = {
    employeeUser(empId) { const u = load().users.find((x) => x.employeeId === empId); return u ? u.id : null; },
    employeeCode(empId) { const e = load().employees.find((x) => x.id === empId); return e ? e.code : null; },
    employee(empId) { return load().employees.find((x) => x.id === empId) || null; },
    username(userId) { const u = load().users.find((x) => x.id === userId); return u ? u.username : null; },
    /** Largest discount % any of these roles may give (billing-offline.js). */
    discountLimit(codes) { return Math.max(0, ...load().roles.filter((r) => r.active && (codes || []).includes(r.code)).map((r) => r.code === 'ADMIN' ? 100 : Number(r.discountLimit) || 0)); }
  };
})();
