/*
 * Offline test mode for Studio: forms, records and menu changes. Same rules as Framework/FxService.cs.
 * Load after hmis.js and fx.js. Does nothing when a server is configured.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  if (!H || !H.config.offline) return;
  const { store, offline } = H;
  const FX = H.fx;
  const KEY = 'hmis.mock.fx';
  const ROLES = [
    { code: 'ADMIN', name: 'System administrator' }, { code: 'FRONT_OFFICE', name: 'Front office executive' },
    { code: 'DOCTOR', name: 'Doctor' }, { code: 'NURSE', name: 'Nurse' }, { code: 'BILLING', name: 'Billing executive' }
  ];
  const DOMAINS = () => window.HMIS_MENU.domains.map((d) => d.id);
  const ICONS = ['folder', 'clip', 'layers', 'users', 'star', 'steth', 'nurse', 'lab', 'bill', 'chart', 'shield', 'box', 'bed', 'desk'];

  function load() {
    const db = store.get(KEY, null) || {};
    return Object.assign({ modules: [], items: [], hidden: [], forms: [], versions: [], records: [], seq: {} }, db);
  }
  const save = (db) => { if (!store.set(KEY, db)) err(507, 'This browser has no room left in offline test mode.'); };
  const next = (db, k) => (db.seq[k] = (db.seq[k] || 0) + 1);
  function err(status, message, field) { const e = new Error(message); e.status = status; if (field) e.errors = { [field]: [message] }; throw e; }
  const clean = (v, max) => { const t = String(v ?? '').trim(); return t ? t.slice(0, max) : null; };
  const roleList = (r) => (Array.isArray(r) ? r : String(r || '').split(',')).map((x) => String(x).trim().toUpperCase()).filter((x) => ROLES.some((y) => y.code === x));
  const fy = () => { const d = new Date(Date.now() + 330 * 60000); const y = d.getUTCFullYear() % 100, m = d.getUTCMonth() + 1; const s = m >= 4 ? y : y - 1; return `${String(s).padStart(2, '0')}-${String(s + 1).padStart(2, '0')}`; };
  const sessionRoles = (session) => (session && session.user.roles) || [];
  const mayIn = (r, session) => { const mine = sessionRoles(session); return !(r || []).length || mine.includes('ADMIN') || r.some((x) => mine.includes(x)); };
  // Same rule as FxService.PublishedAsync: read = View, Create or Modify; add = Create (entryRoles); change or cancel = Modify.
  // A View or Modify list that is null is the same as the Create list.
  function mayDo(form, session, need) {
    const create = form.entryRoles || [], view = form.viewRoles ?? create, modify = form.modifyRoles ?? create;
    if (need === 'create') return mayIn(create, session);
    if (need === 'modify') return mayIn(modify, session);
    return mayIn(view, session) || mayIn(create, session) || mayIn(modify, session);
  }
  const NEED_MSG = { create: 'Your role cannot add records to this form. Ask IT to give your role Create on it.', modify: 'Your role cannot change records on this form. Ask IT to give your role Modify on it.', read: 'Your role cannot use this form. Ask IT to give your role View on it.' };
  const levelList = (v) => (v == null ? null : roleList(v));

  function formDto(db, f, withDraft) {
    const o = { id: f.id, code: f.code, name: f.name, description: f.description, publishedVersion: f.publishedVersion, hasDraftChanges: f.hasDraftChanges,
      entryRoles: f.entryRoles || [], viewRoles: f.viewRoles ?? null, modifyRoles: f.modifyRoles ?? null, pilotRoles: f.pilotRoles || [], releasedVersion: f.releasedVersion ?? f.publishedVersion, active: f.active, createdAt: f.createdAt, createdBy: f.createdBy, updatedAt: f.updatedAt, updatedBy: f.updatedBy,
      recordCount: db.records.filter((r) => r.formId === f.id).length };
    if (withDraft) {
      o.definition = f.draft;
      const v = db.versions.find((x) => x.formId === f.id && x.version === f.publishedVersion);
      o.publishedDefinition = v ? v.definition : null;
    }
    return o;
  }
  function published(db, code, session, need = 'read') {
    const f = db.forms.find((x) => x.code === String(code || '').toUpperCase());
    if (!f || !f.active || !f.publishedVersion) err(404, 'This form is not published yet');
    const pilot = f.pilotRoles || [], mine = sessionRoles(session);
    const inPilot = pilot.length > 0 && (mine.includes('ADMIN') || pilot.some((r) => mine.includes(r)));
    const version = inPilot ? f.publishedVersion : (f.releasedVersion ?? f.publishedVersion);
    if (!version) err(404, 'This form is still being tried out by the pilot users');
    if (!mayDo(f, session, need)) err(403, NEED_MSG[need]);
    const v = db.versions.find((x) => x.formId === f.id && x.version === version);
    return { f, def: v.definition, version };
  }
  /** Light checks on a draft; the full check runs when publishing. */
  function readDraft(body) {
    const name = clean(body.name, 100);
    if (!name || name.length < 3) err(400, 'Enter the form name (3 characters or more)', 'name');
    const def = body.definition && Array.isArray(body.definition.sections) ? body.definition : null;
    if (!def) err(400, 'The design is missing');
    if (JSON.stringify(def).length > 200000) err(400, 'The design is too large');
    return { name, description: clean(body.description, 300), entryRoles: roleList(body.entryRoles), viewRoles: levelList(body.viewRoles), modifyRoles: levelList(body.modifyRoles), pilotRoles: roleList(body.pilotRoles), active: body.active !== false, def };
  }

  // ------------------------------------------------------------ record values (mirror of FormRules.Clean)
  function cleanRecord(def, body, old, lists) {
    const src = { lookups: Object.fromEntries(Object.entries(offline.lookups()).map(([t, l]) => [t, l.filter((x) => x.active)])) };
    const opd = store.get('hmis.mock.opd', { doctors: [], departments: [] });
    const staff = store.get('hmis.mock.staff', { employees: [] });
    const patients = offline.patients();
    const fields = FX.allFields(def).filter((f) => FX.typeOf(f.type).hasValue);
    const input = (body && body.data) || {};
    const vals = {};
    const errors = {};
    const nameOf = (e) => [e.firstName, e.middleName, e.lastName].filter(Boolean).join(' ');
    // First pass: plain values, so "show only when" and formulas can read them.
    fields.forEach((f) => {
      let v = input[f.key];
      switch (f.type) {
        case 'yesno': v = v === true; break;
        case 'number': v = v === '' || v == null ? null : (typeof v === 'number' ? v : Number.isFinite(Number(v)) ? Number(v) : String(v)); break;
        case 'multi': v = Array.isArray(v) ? v.map(String) : []; break;
        case 'grid': v = Array.isArray(v) ? v.slice(0, FX.MAX.gridRows + 1).map((r) => {
          const o = {};
          (f.columns || []).forEach((c) => {
            const x = r ? r[c.key] : null;
            o[c.key] = c.type === 'yesno' ? x === true : c.type === 'number' ? (x === '' || x == null ? null : Number.isFinite(Number(x)) ? Number(x) : String(x)) : (x == null ? '' : String(x).trim());
          });
          return o;
        }).filter((o) => Object.values(o).some((x) => !FX.isEmpty(x))) : []; break;
        case 'patient': {
          const uhid = v && typeof v === 'object' ? String(v.uhid || '') : '';
          if (!uhid) { v = null; break; }
          const p = patients.find((x) => x.uhid === uhid);
          if (!p) { errors[f.key] = 'Choose a registered patient'; v = null; break; }
          v = { uhid: p.uhid, name: H.fullName(p) }; break;
        }
        case 'doctor': case 'department': case 'employee': {
          const id = v && typeof v === 'object' ? Number(v.id) : 0;
          if (!id) { v = null; break; }
          const list = f.type === 'doctor' ? opd.doctors : f.type === 'department' ? opd.departments : staff.employees;
          const hit = list.find((x) => x.id === id);
          if (!hit) { errors[f.key] = 'Choose from the list'; v = null; break; }
          v = { id: hit.id, name: f.type === 'employee' ? nameOf(hit) : hit.name }; break;
        }
        case 'search': {
          const picks = (Array.isArray(v) ? v : v ? [v] : []).map((x) => String(x && typeof x === 'object' ? x.code ?? '' : x)).filter(Boolean);
          v = f.multiple ? [...new Set(picks)].slice(0, 200) : (picks[0] || null);   // codes for now, names are filled in below
          break;
        }
        case 'calc': v = null; break;
        default: v = v == null ? '' : String(v).trim();
      }
      vals[f.key] = v;
    });
    // Choices from data lists and "Type and search" values: check the codes and take the names from the list.
    const ofList = (f) => {
      const dl = (lists || []).find((x) => x.code === f.dataList && x.active);
      if (!dl) { errors[f.key] = `The list for ${f.label} is not available`; return null; }
      const rows = runList(dl.query, f.parentKey ? FX.parentValue(vals[f.parentKey]) : null).rows;
      FX.rememberNames(dl.code, rows);
      return rows;
    };
    fields.filter((f) => f.type === 'search' || (f.dataList && ['select', 'radio', 'multi'].includes(f.type))).forEach((f) => {
      if (!FX.visible(f, vals)) return;
      const v = vals[f.key];
      const codes = Array.isArray(v) ? v : v == null || v === '' ? [] : [v];
      if (!codes.length) { if (f.type === 'search') vals[f.key] = f.multiple ? [] : null; return; }
      const rows = f.dataList ? ofList(f) : FX.optionsOf(f, src);
      if (!rows) return;
      const hits = codes.map((c) => rows.find((r) => String(r.code) === String(c)));
      if (hits.some((h) => !h)) { errors[f.key] = f.parentKey ? 'Choose from the list (it depends on ' + ((fields.find((x) => x.key === f.parentKey) || {}).label || 'another field') + ')' : 'Choose from the list'; return; }
      if (f.type === 'search') { const o = hits.map((h) => ({ code: String(h.code), name: h.name })); vals[f.key] = f.multiple ? o : o[0]; }
    });
    fields.filter((f) => f.type === 'calc').forEach((f) => {
      let r = null;
      try { r = FX.evaluate(f.formula, vals); } catch { r = null; }
      vals[f.key] = FX.round(r, Number(f.decimals ?? 2));
    });
    const data = {};
    fields.forEach((f) => {
      if (!FX.visible(f, vals)) return;
      if (!errors[f.key]) { const m = FX.checkValue(f, vals[f.key], src); if (m) errors[f.key] = m; }
      data[f.key] = vals[f.key];
    });
    const keys = Object.keys(errors);
    if (keys.length) { const e = new Error(keys.length === 1 ? errors[keys[0]] : 'Some fields need attention'); e.status = 400; e.errors = Object.fromEntries(keys.map((k) => [k, [errors[k]]])); throw e; }
    // Values of fields no longer on the form are kept as they were.
    if (old) Object.keys(old).forEach((k) => { if (!fields.some((f) => f.key === k)) data[k] = old[k]; });
    const summary = fields.filter((f) => f.inList && !FX.isEmpty(data[f.key])).map((f) => FX.display(f, data[f.key], src)).join(' · ').slice(0, 400) || null;
    const search = fields.filter((f) => f.searchable && !FX.isEmpty(data[f.key])).map((f) => FX.display(f, data[f.key], src)).join(' ').toUpperCase().slice(0, 400) || null;
    const pf = fields.find((f) => f.type === 'patient');
    return { data, summary, search, patient: pf && data[pf.key] ? data[pf.key] : null };
  }
  const recDto = (db, r, withData) => {
    const f = db.forms.find((x) => x.id === r.formId);
    const o = { id: r.id, formCode: f.code, recordNo: r.recordNo, formVersion: r.formVersion, uhid: r.patient ? r.patient.uhid : null, patientName: r.patient ? r.patient.name : null,
      summary: r.summary, status: r.status, cancelReason: r.cancelReason, rowVer: r.rowVer, createdAt: r.createdAt, createdBy: r.createdBy, updatedAt: r.updatedAt, updatedBy: r.updatedBy };
    if (withData) o.data = r.data;
    return o;
  };

  // ------------------------------------------------------------ menu
  const isUrl = (u) => /^https:\/\/[^\s"'<>]+$/i.test(u) || /^[a-z0-9][a-z0-9/_.-]*\.html(\?[a-z0-9=&_.%-]*)?(#[a-z0-9_-]*)?$/i.test(u);
  function readItem(db, body) {
    const name = clean(body.name, 80);
    if (!name) err(400, 'Enter the menu name', 'name');
    const group = clean(body.group, 60);
    if (!group) err(400, 'Enter or pick the group heading', 'group');
    const module = String(body.module || '');
    if (!window.HMIS_MENU.modules.some((m) => m.id === module) && !db.modules.some((m) => m.code === module)) err(400, 'Pick the module', 'module');
    const targetType = ['LINK', 'REPORT'].includes(body.targetType) ? body.targetType : 'FORM';
    let formId = null, url = null, reportId = null;
    if (targetType === 'REPORT') {
      const r = (db.reports || []).find((x) => x.id === Number(body.reportId));
      if (!r) err(400, 'Pick the report this entry opens', 'reportId');
      reportId = r.id;
    } else if (targetType === 'FORM') {
      const f = db.forms.find((x) => x.id === Number(body.formId));
      if (!f) err(400, 'Pick the form this entry opens', 'formId');
      formId = f.id;
    } else {
      url = clean(body.url, 300);
      if (!url || !isUrl(url) || /\.\./.test(url)) err(400, 'Enter an HMIS screen (e.g. admin/doctors.html) or an https:// address', 'url');
    }
    return { module, group, name, targetType, formId, reportId, url, roles: roleList(body.roles), sort: Number(body.sort) || 100, active: body.active !== false };
  }

  // ------------------------------------------------------------ data lists (mirror of Framework/DataLists.cs)
  // Offline test mode has no SQL Server, so a query is imitated: the table after FROM decides which
  // sample rows come back (opd.Doctor, core.Department, hr.Employee, bill.Service, core.LookupValue).
  const DL_SEED = [
    ['Clinical departments', 'Active clinical departments of the hospital.', null,
      "SELECT d.DepartmentId AS code, d.Name AS name\n  FROM core.Department d\n WHERE d.FacilityId = @facilityId AND d.IsActive = 1 AND d.Kind = 'CLINICAL'"],
    ['Doctors (by department)', 'Active doctors. Set "Filter by" to a Department field to show only that department\'s doctors.', 'Department',
      "SELECT d.DoctorId AS code, d.FullName AS name, CONCAT_WS(' - ', d.Designation, dep.Name) AS info\n  FROM opd.Doctor d\n  JOIN core.Department dep ON dep.DepartmentId = d.DepartmentId\n WHERE d.FacilityId = @facilityId AND d.IsActive = 1\n   AND (@parent IS NULL OR d.DepartmentId = TRY_CAST(@parent AS int))"],
    ['Services', 'Active billable services with their hospital price.', null,
      "SELECT s.Code AS code, s.Name AS name, CONCAT(s.Code, ' - Rs ', CAST(s.Price AS varchar(20))) AS info\n  FROM bill.Service s\n WHERE s.FacilityId = @facilityId AND s.IsActive = 1"],
    ['Employees', 'Active employees with their code and department.', null,
      "SELECT e.EmployeeId AS code, CONCAT_WS(' ', e.FirstName, e.MiddleName, e.LastName) AS name,\n       CONCAT_WS(' - ', e.EmpCode, dep.Name) AS info\n  FROM hr.Employee e\n  JOIN core.Department dep ON dep.DepartmentId = e.DepartmentId\n WHERE e.FacilityId = @facilityId AND e.IsActive = 1"]
  ];
  function dataLists(db) {
    if (!db.dataLists) {
      db.dataLists = DL_SEED.map(([name, description, parentLabel, query], i) => Object.assign({ id: i + 1, code: 'DL' + String(i + 1).padStart(4, '0'), name, description, parentLabel, query, roles: [], active: true,
        createdAt: new Date().toISOString(), createdBy: 'setup' }, shapeOf(query)));
      db.seq.dataList = Math.max(db.seq.dataList || 0, DL_SEED.length);
    }
    return db.dataLists;
  }
  const FORBIDDEN = new Set(['INSERT', 'UPDATE', 'DELETE', 'MERGE', 'DROP', 'ALTER', 'CREATE', 'TRUNCATE', 'EXEC', 'EXECUTE', 'GRANT', 'REVOKE', 'DENY',
    'INTO', 'OPENROWSET', 'OPENQUERY', 'OPENDATASOURCE', 'OPENXML', 'BACKUP', 'RESTORE', 'DBCC', 'WAITFOR', 'SHUTDOWN', 'KILL',
    'RECONFIGURE', 'DECLARE', 'SET', 'USE', 'GO', 'BULK', 'RAISERROR', 'THROW', 'BEGIN', 'COMMIT', 'ROLLBACK', 'TRANSACTION',
    'CURSOR', 'DEALLOCATE', 'PRINT', 'RETURN', 'REVERT', 'SETUSER']);
  /** Same checks as SqlGuard.Problem on the server. */
  function sqlProblem(query) {
    const sql = String(query || '').trim();
    if (!sql) return 'Enter the query';
    if (sql.length > 8000) return 'The query is longer than 8000 characters';
    if (sql.includes('--') || sql.includes('/*')) return 'Remove the comments (-- and /* */). Use the description box for notes.';
    let text = '';
    for (let i = 0; i < sql.length; i++) {
      const ch = sql[i];
      if (ch === "'") {
        let end = i + 1;
        for (; end < sql.length; end++) { if (sql[end] !== "'") continue; if (sql[end + 1] === "'") { end++; continue; } break; }
        if (end >= sql.length) return 'A text value in quotes is not closed';
        text += "''"; i = end;
      } else if (ch === '[' || ch === '"') {
        const end = sql.indexOf(ch === '[' ? ']' : '"', i + 1);
        if (end < 0) return ch === '[' ? 'A [name] is not closed' : 'A "name" is not closed';
        text += sql.slice(i + 1, end).replace(/[^\w]/g, '_'); i = end;
      } else text += ch;
    }
    text = text.trim().replace(/;\s*$/, '');
    if (!/^\s*SELECT\b/i.test(text)) return 'The query must start with SELECT';
    if (text.includes(';')) return 'Use one SELECT statement only (no ;)';
    for (const m of text.matchAll(/[A-Za-z_][A-Za-z0-9_]*/g)) { const w = m[0].toUpperCase(); if (FORBIDDEN.has(w)) return `${w} is not allowed in a data list. The query may only read data with SELECT.`; }
    if (/\b(xp|sp)_\w+/i.test(text)) return 'System procedures (sp_..., xp_...) cannot be used';
    if (/\b(sec|audit|sys|INFORMATION_SCHEMA)\s*\./i.test(text)) return 'Logins, passwords, the audit trail and system views cannot be read by a data list';
    if (/\w\s*\.\s*(\w+\s*)?\./.test(text)) return 'Read only from this database: use schema.table names, not database.schema.table';
    for (const m of text.matchAll(/@(@?)(\w*)/g)) {
      if (m[1]) return 'System values such as @@... cannot be used';
      if (!['facilityid', 'parent', 'today'].includes(m[2].toLowerCase())) return `@${m[2]} is not available. Use @facilityId, @parent or @today.`;
    }
    return null;
  }
  /** Columns of the query, read from its "AS alias" names (the server asks SQL Server instead). */
  function columnsOf(query) { return [...String(query).matchAll(/\bAS\s+\[?([A-Za-z_]\w*)\]?/gi)].map((m) => m[1]).filter((c, i, a) => !/^(int|varchar|nvarchar|bigint|decimal|date|datetime2?|bit|money)$/i.test(c) && a.indexOf(c) === i); }
  function shapeOf(query) { const cols = columnsOf(query).map((c) => c.toLowerCase()); return { hasInfo: cols.includes('info'), hasSort: cols.includes('sort') }; }
  /** Makes sure the sample stores the imitation reads from exist (they are filled the first time their screens are used). */
  async function seedFor(query) {
    const tries = [];
    if (/\b(opd\.Doctor|core\.Department)\b/i.test(query) && !store.get('hmis.mock.opd', null)) tries.push('/api/departments');
    if (/\bhr\.Employee\b/i.test(query) && !store.get('hmis.mock.staff', null)) tries.push('/api/employees');
    if (/\bbill\.Service\b/i.test(query) && !store.get('hmis.mock.billing', null)) tries.push('/api/billing/services');
    for (const t of tries) { try { await H.api.get(t); } catch { /* that module is not loaded on this screen */ } }
  }
  /** Imitates running the query: { rows: [{ code, name, info, sort }], table, known }. */
  function runList(query, parent) {
    const table = ((/\bFROM\s+\[?(\w+)\]?\s*\.\s*\[?(\w+)\]?/i.exec(query) || []).slice(1, 3).join('.') || '').toLowerCase();
    const usesParent = /@parent\b/i.test(query) && parent != null && parent !== '';
    const opd = store.get('hmis.mock.opd', { doctors: [], departments: [] });
    const depName = (id) => (opd.departments.find((d) => d.id === id) || {}).name || '';
    let rows = null;
    if (table === 'opd.doctor') rows = opd.doctors.filter((d) => d.active && (!usesParent || String(d.departmentId) === String(parent)))
      .map((d) => ({ code: String(d.id), name: d.name, info: [d.designation, depName(d.departmentId)].filter(Boolean).join(' - ') }));
    else if (table === 'core.department') rows = opd.departments.filter((d) => d.active && (!/'CLINICAL'/i.test(query) || d.kind === 'CLINICAL')).map((d) => ({ code: String(d.id), name: d.name, info: null }));
    else if (table === 'hr.employee') rows = (store.get('hmis.mock.staff', { employees: [] }).employees || []).filter((e) => e.active && (!usesParent || String(e.departmentId) === String(parent)))
      .map((e) => ({ code: String(e.id), name: [e.firstName, e.middleName, e.lastName].filter(Boolean).join(' '), info: [e.code, depName(e.departmentId)].filter(Boolean).join(' - ') }));
    else if (table === 'bill.service') rows = (store.get('hmis.mock.billing', { services: [] }).services || []).filter((s) => s.active)
      .map((s) => ({ code: s.code, name: s.name, info: `${s.code} - Rs ${s.price}` }));
    else if (table === 'core.lookupvalue') {
      const t = (/TypeCode\s*=\s*'([^']+)'/i.exec(query) || [])[1] || (usesParent ? String(parent) : '');
      rows = (offline.lookups()[t] || []).filter((x) => x.active).map((x) => ({ code: x.code, name: x.name, info: null, sort: x.sort }));
    }
    const known = rows !== null;
    rows = (rows || []).sort((a, b) => (a.sort != null && b.sort != null ? a.sort - b.sort : 0) || a.name.localeCompare(b.name));
    return { rows, table, known };
  }
  async function seedForForm(db, def) {
    const used = new Set(FX.allFields(def).filter((f) => f.dataList).map((f) => f.dataList));
    for (const d of dataLists(db)) if (used.has(d.code)) await seedFor(d.query);
  }
  const dlDto = (d, withQuery) => { const o = Object.assign({}, d); if (!withQuery) delete o.query; return o; };
  function readDataList(db, body, id) {
    const name = clean(body.name, 100);
    if (!name || name.length < 3) err(400, 'Enter the name (3 characters or more)', 'name');
    if (dataLists(db).some((d) => d.id !== id && d.name.toLowerCase() === name.toLowerCase())) err(409, 'A data list with this name already exists');
    const query = String(body.query || '').trim().replace(/;\s*$/, '');
    const problem = sqlProblem(query);
    if (problem) err(400, problem, 'query');
    const cols = columnsOf(query).map((c) => c.toLowerCase());
    if (!cols.includes('code')) err(400, 'The query must return a column named code (for example: d.DoctorId AS code)', 'query');
    if (!cols.includes('name')) err(400, 'The query must return a column named name (for example: d.FullName AS name)', 'query');
    return { name, description: clean(body.description, 300), parentLabel: clean(body.parentLabel, 60), query, roles: roleList(body.roles), active: body.active !== false, ...shapeOf(query) };
  }

  offline.handlers.push(async ({ method, parts, q, body, who, session }) => {
    if (parts[1] !== 'fx') return offline.PASS;
    const db = load();
    const p2 = parts[2], p3 = parts[3];
    const now = new Date().toISOString();

    if (p2 === 'roles' && method === 'GET') return ROLES;
    if (p2 === 'lookups' && method === 'GET') {
      const all = offline.lookups(), out = {};
      Object.keys(all).forEach((t) => { out[t] = all[t].filter((x) => x.active).sort((a, b) => a.sort - b.sort).map(({ code, name }) => ({ code, name })); });
      return out;
    }
    if (p2 === 'lists' && method === 'GET') return Object.entries(window.HMIS_LOOKUPS.lookupTypes).map(([type, name]) => ({ type, name }));
    if (p2 === 'pick' && p3 === 'doctors') {
      const o = store.get('hmis.mock.opd', { doctors: [], departments: [] });
      return o.doctors.filter((d) => d.active).map((d) => ({ id: d.id, name: d.name, departmentName: (o.departments.find((x) => x.id === d.departmentId) || {}).name }));
    }

    // ---------------- data lists
    if (p2 === 'datalists') {
      const all = dataLists(db);
      const mine = sessionRoles(session);
      const designer = mine.includes('ADMIN');
      if (method === 'GET' && p3 === 'items') {
        const dl = all.find((d) => d.code === String(q.get('code') || '').toUpperCase());
        if (!dl || !dl.active) err(404, `The data list ${q.get('code')} is not available`);
        if (dl.roles.length && !mine.includes('ADMIN') && !dl.roles.some((r) => mine.includes(r))) err(403, 'Your role cannot use this list.');
        await seedFor(dl.query);
        let rows = runList(dl.query, q.get('parent')).rows;
        const codes = q.get('codes');
        if (codes) { let want; try { want = JSON.parse(codes); } catch { err(400, 'codes must be a JSON list', 'codes'); } want = (want || []).map(String); rows = rows.filter((r) => want.includes(String(r.code))); }
        else if (q.get('q')) { const t = q.get('q').trim().toLowerCase(); rows = rows.filter((r) => r.name.toLowerCase().includes(t) || String(r.code).toLowerCase().includes(t)); }
        const limit = Math.min(Math.max(Number(q.get('limit')) || 50, 1), 1000);
        return rows.slice(0, limit).map((r) => ({ code: String(r.code), name: r.name, info: dl.hasInfo ? r.info || null : null }));
      }
      if (method === 'GET' && !p3) return all.filter((d) => q.get('all') === '1' || d.active).map((d) => dlDto(d, false)).sort((a, b) => a.name.localeCompare(b.name));
      if (!designer) err(403, 'Only users with the "Write data lists" permission can do this.');
      if (method === 'GET' && p3 === 'one') { const d = all.find((x) => x.id === Number(q.get('id'))); if (!d) err(404, 'Data list not found'); return dlDto(d, true); }
      if (method === 'POST' && p3 === 'test') {
        const query = String(body.query || '').trim().replace(/;\s*$/, '');
        const problem = sqlProblem(query);
        if (problem) err(400, problem, 'query');
        await seedFor(query);
        const parent = clean(body.parent, 100);
        const r = runList(query, parent);
        const cols = columnsOf(query);
        const notes = ['Offline test mode imitates the query with sample data; on the server the real query runs.'];
        if (!r.known) notes.push(`Offline test mode can only imitate queries on opd.Doctor, core.Department, hr.Employee, bill.Service and core.LookupValue${r.table ? ` (this one reads ${r.table})` : ''}.`);
        if (!cols.some((c) => c.toLowerCase() === 'code')) notes.push('Add a column named code (for example: d.DoctorId AS code). It is what the form saves.');
        if (!cols.some((c) => c.toLowerCase() === 'name')) notes.push('Add a column named name (for example: d.FullName AS name). It is what users see.');
        if (r.known && !r.rows.length) notes.push(parent ? 'The query ran but returned no rows for this filter value.' : 'The query ran but returned no rows.');
        const rows = r.rows.slice(0, 20).map((x) => Object.fromEntries(cols.map((c) => [c, (() => { const v = x[c.toLowerCase()]; return v == null ? null : String(v); })()])));
        return { columns: cols, rows, notes };
      }
      if (method === 'POST' && !p3) {
        const v = readDataList(db, body, 0);
        const n = Math.max(next(db, 'dataList'), ...all.map((d) => d.id + 1));
        db.seq.dataList = n;
        const d = Object.assign({ id: n, code: 'DL' + String(n).padStart(4, '0'), createdAt: now, createdBy: who }, v);
        all.push(d); save(db);
        offline.audit('FxDataList', d.code, 'C', null, { name: d.name, parentLabel: d.parentLabel, roles: d.roles.join(','), active: d.active, query: d.query }, who);
        return dlDto(d, true);
      }
      if (method === 'PUT' && !p3) {
        const d = all.find((x) => x.id === Number(q.get('id')));
        if (!d) err(404, 'Data list not found');
        const v = readDataList(db, body, d.id);
        offline.audit('FxDataList', d.code, 'U', { name: d.name, parentLabel: d.parentLabel, roles: d.roles.join(','), active: d.active, query: d.query },
          { name: v.name, parentLabel: v.parentLabel, roles: v.roles.join(','), active: v.active, query: v.query }, who);
        Object.assign(d, v, { updatedAt: now, updatedBy: who }); save(db);
        return dlDto(d, true);
      }
    }

    // ---------------- menu
    if (p2 === 'menu' && method === 'GET') {
      if (q.get('all') !== '1') return H.menuOverlay.fromStore(db);
      return {
        modules: db.modules.map((m) => Object.assign({}, m, { itemCount: db.items.filter((i) => i.module === m.code).length })),
        items: db.items.map((i) => Object.assign({}, i, { formCode: i.formId ? (db.forms.find((f) => f.id === i.formId) || {}).code : null, formName: i.formId ? (db.forms.find((f) => f.id === i.formId) || {}).name : null,
          reportCode: i.reportId ? ((db.reports || []).find((r) => r.id === i.reportId) || {}).code : null, reportName: i.reportId ? ((db.reports || []).find((r) => r.id === i.reportId) || {}).name : null })),
        hidden: db.hidden, domains: DOMAINS(), icons: ICONS
      };
    }
    if (p2 === 'modules' && (method === 'POST' || method === 'PUT')) {
      const name = clean(body.name, 60);
      if (!name || name.length < 3) err(400, 'Enter the module name', 'name');
      if (!DOMAINS().includes(body.domain)) err(400, 'Pick where the module sits on the home page', 'domain');
      const row = { name, domain: body.domain, icon: ICONS.includes(body.icon) ? body.icon : 'folder', summary: clean(body.summary, 150), sort: Number(body.sort) || 100, active: body.active !== false };
      if ([...window.HMIS_MENU.modules.map((m) => m.name), ...db.modules.filter((m) => m.id !== Number(q.get('id'))).map((m) => m.name)].some((n) => n.toLowerCase() === name.toLowerCase())) err(409, 'A module with this name already exists');
      let m;
      if (method === 'POST') { const n = next(db, 'module'); m = Object.assign({ id: n, code: 'MOD' + String(n).padStart(3, '0'), createdAt: now, createdBy: who }, row); db.modules.push(m); }
      else { m = db.modules.find((x) => x.id === Number(q.get('id'))); if (!m) err(404, 'Module not found'); Object.assign(m, row, { updatedAt: now, updatedBy: who }); }
      save(db); return m;
    }
    if (p2 === 'menu-items') {
      if (method === 'POST') { const it = Object.assign({ id: next(db, 'item'), createdAt: now, createdBy: who }, readItem(db, body)); db.items.push(it); save(db); return it; }
      const it = db.items.find((x) => x.id === Number(q.get('id')));
      if (!it) err(404, 'Menu entry not found');
      if (method === 'PUT') { Object.assign(it, readItem(db, body), { updatedAt: now, updatedBy: who }); save(db); return it; }
      if (method === 'DELETE') { db.items = db.items.filter((x) => x !== it); save(db); return null; }
    }
    if (p2 === 'menu-hidden' && method === 'PUT') {
      const list = Array.isArray(body.hidden) ? body.hidden : [];
      db.hidden = list.filter((h) => window.HMIS_MENU.modules.some((m) => m.id === h.module && (!h.screen || m.groups.some((g) => g.screens.some((s) => s.name === h.screen)))))
        .filter((h) => h.module !== 'studio' && h.module !== 'admin' || h.screen)   // Studio and Masters cannot be hidden whole
        .map((h) => ({ module: h.module, screen: h.screen || '' }));
      if (db.hidden.some((h) => h.module === 'studio' && h.screen === 'Menu builder')) err(400, 'Menu builder cannot be hidden, or there would be no way to show it again');
      save(db); return db.hidden;
    }

    // ---------------- forms (designer)
    if (p2 === 'forms') {
      if (method === 'GET' && p3 === 'run') { const { f, def, version } = published(db, q.get('code'), session); return { id: f.id, code: f.code, name: f.name, description: f.description, version, definition: def }; }
      if (method === 'GET' && !p3) return db.forms.filter((f) => q.get('all') === '1' || f.active).map((f) => formDto(db, f, false)).sort((a, b) => a.name.localeCompare(b.name));
      if (method === 'GET' && p3 === 'one') { const f = db.forms.find((x) => x.id === Number(q.get('id'))); if (!f) err(404, 'Form not found'); return formDto(db, f, true); }
      if (method === 'GET' && p3 === 'versions') return db.versions.filter((v) => v.formId === Number(q.get('id'))).sort((a, b) => b.version - a.version).map(({ version, publishedAt, publishedBy }) => ({ version, publishedAt, publishedBy }));
      if (method === 'GET' && p3 === 'version') { const v = db.versions.find((x) => x.formId === Number(q.get('id')) && x.version === Number(q.get('v'))); if (!v) err(404, 'That version does not exist'); return v.definition; }
      if (method === 'POST' && !p3) {
        const r = readDraft(body);
        if (db.forms.some((f) => f.name.toLowerCase() === r.name.toLowerCase())) err(409, 'A form with this name already exists');
        const n = next(db, 'form');
        const f = { id: n, code: 'F' + String(n).padStart(4, '0'), name: r.name, description: r.description, draft: r.def, publishedVersion: 0, releasedVersion: 0, hasDraftChanges: true, entryRoles: r.entryRoles, viewRoles: r.viewRoles, modifyRoles: r.modifyRoles, pilotRoles: r.pilotRoles, active: r.active, createdAt: now, createdBy: who };
        db.forms.push(f); save(db); return formDto(db, f, true);
      }
      const f = db.forms.find((x) => x.id === Number(q.get('id')));
      if (!f) err(404, 'Form not found');
      if (method === 'PUT' && !p3) {
        const r = readDraft(body);
        if (db.forms.some((x) => x !== f && x.name.toLowerCase() === r.name.toLowerCase())) err(409, 'A form with this name already exists');
        const changed = JSON.stringify(f.draft) !== JSON.stringify(r.def);
        offline.audit('FxForm', f.code, 'U', { name: f.name, roles: (f.entryRoles || []).join(','), active: f.active, design: '' },
          { name: r.name, roles: r.entryRoles.join(','), active: r.active, design: changed ? 'changed' : '' }, who);
        Object.assign(f, { name: r.name, description: r.description, entryRoles: r.entryRoles, viewRoles: r.viewRoles, modifyRoles: r.modifyRoles, pilotRoles: r.pilotRoles, active: r.active, draft: r.def, hasDraftChanges: f.hasDraftChanges || changed, updatedAt: now, updatedBy: who });
        save(db); return formDto(db, f, true);
      }
      if (method === 'POST' && p3 === 'publish') {
        const prev = db.versions.find((x) => x.formId === f.id && x.version === f.publishedVersion);
        const problems = FX.checkDefinition(f.draft, Object.keys(offline.lookups()), prev ? prev.definition : null, dataLists(db).filter((d) => d.active).map((d) => d.code));
        if (problems.length) { const e = new Error(problems[0].message); e.status = 400; e.problems = problems; throw e; }
        f.publishedVersion += 1;
        db.versions.push({ formId: f.id, version: f.publishedVersion, definition: f.draft, publishedAt: now, publishedBy: who });
        f.hasDraftChanges = false; f.updatedAt = now; f.updatedBy = who;
        if (!(f.pilotRoles || []).length) f.releasedVersion = f.publishedVersion;
        else if (f.releasedVersion == null) f.releasedVersion = 0;
        offline.audit('FxForm', f.code, 'U', null, { published: f.publishedVersion }, who, 'Published');
        save(db); return formDto(db, f, true);
      }
      if (method === 'POST' && p3 === 'release') {
        if (!f.publishedVersion) err(409, 'Publish the form first');
        if (f.releasedVersion === f.publishedVersion) err(409, `Version ${f.publishedVersion} is already released to everyone`);
        f.releasedVersion = f.publishedVersion; f.updatedAt = now; f.updatedBy = who;
        offline.audit('FxForm', f.code, 'U', null, { released: f.publishedVersion }, who, 'Released to everyone');
        save(db); return formDto(db, f, true);
      }
      if (method === 'POST' && p3 === 'copy') {
        let name = 'Copy of ' + f.name;
        for (let i = 2; db.forms.some((x) => x.name.toLowerCase() === name.toLowerCase()); i++) name = `Copy ${i} of ${f.name}`;
        const n = next(db, 'form');
        const c = { id: n, code: 'F' + String(n).padStart(4, '0'), name: name.slice(0, 100), description: f.description, draft: JSON.parse(JSON.stringify(f.draft)), publishedVersion: 0, releasedVersion: 0, hasDraftChanges: true, entryRoles: f.entryRoles, viewRoles: f.viewRoles ?? null, modifyRoles: f.modifyRoles ?? null, pilotRoles: f.pilotRoles || [], active: true, createdAt: now, createdBy: who };
        db.forms.push(c); save(db); return formDto(db, c, true);
      }
    }

    // ---------------- records
    if (p2 === 'records') {
      if (method === 'GET' && !p3) {
        const { f } = published(db, q.get('form'), session);
        const term = String(q.get('q') || '').trim().toUpperCase();
        const withData = q.get('data') === '1';
        const lim = Math.min(Number(q.get('limit')) || 100, withData ? 5000 : 500);
        return db.records.filter((r) => r.formId === f.id && (q.get('cancelled') === '1' || r.status === 'ACTIVE')
            && (!q.get('uhid') || (r.patient && r.patient.uhid === q.get('uhid')))
            && (!term || r.recordNo.toUpperCase().includes(term) || String(r.search || '').includes(term) || (r.patient && (r.patient.uhid.toUpperCase().includes(term) || r.patient.name.toUpperCase().includes(term)))))
          .sort((a, b) => b.id - a.id).slice(0, lim).map((r) => recDto(db, r, withData));
      }
      if (method === 'GET' && p3 === 'history') {
        const r = db.records.find((x) => x.id === Number(q.get('id')));
        if (!r) err(404, 'Record not found');
        published(db, db.forms.find((x) => x.id === r.formId).code, session);
        return { current: recDto(db, r, true), entries: offline.history('FxRecord', r.recordNo) };
      }
      if (method === 'GET' && p3 === 'one') {
        const r = db.records.find((x) => x.id === Number(q.get('id')));
        if (!r) err(404, 'Record not found');
        published(db, db.forms.find((x) => x.id === r.formId).code, session);
        return recDto(db, r, true);
      }
      if (method === 'POST' && !p3) {
        const { f, def, version } = published(db, q.get('form'), session, 'create');
        await seedForForm(db, def);
        const c = cleanRecord(def, body, null, dataLists(db));
        const key = 'rec:' + f.code + ':' + fy();
        const n = next(db, key);
        const r = { id: next(db, 'record'), formId: f.id, formVersion: version, recordNo: `${f.code}/${fy()}/${String(n).padStart(6, '0')}`, data: c.data, summary: c.summary, search: c.search, patient: c.patient, status: 'ACTIVE', rowVer: 1, createdAt: now, createdBy: who };
        db.records.push(r); save(db); offline.audit('FxRecord', r.recordNo, 'C', null, r.data, who); return recDto(db, r, true);
      }
      const r = db.records.find((x) => x.id === Number(q.get('id')));
      if (!r) err(404, 'Record not found');
      const fcode = db.forms.find((x) => x.id === r.formId).code;
      if (method === 'PUT' && !p3) {
        const { def, version } = published(db, fcode, session, 'modify');
        if (r.status !== 'ACTIVE') err(409, 'This record is cancelled and cannot be changed');
        if (Number(body.rowVer) !== r.rowVer) err(409, 'Someone else changed this record after you opened it. Open it again to see their changes.');
        await seedForForm(db, def);
        const c = cleanRecord(def, body, r.data, dataLists(db));
        offline.audit('FxRecord', r.recordNo, 'U', r.data, c.data, who);
        Object.assign(r, { data: c.data, summary: c.summary, search: c.search, patient: c.patient, formVersion: version, rowVer: r.rowVer + 1, updatedAt: now, updatedBy: who });
        save(db); return recDto(db, r, true);
      }
      if (method === 'POST' && p3 === 'cancel') {
        published(db, fcode, session, 'modify');
        if (r.status !== 'ACTIVE') err(409, 'This record is already cancelled');
        const reason = clean(body.reason, 300);
        if (!reason || reason.length < 5) err(400, 'Give the reason for cancelling (5 characters or more)', 'reason');
        offline.audit('FxRecord', r.recordNo, 'U', null, { status: 'CANCELLED' }, who, reason);
        Object.assign(r, { status: 'CANCELLED', cancelReason: reason, rowVer: r.rowVer + 1, updatedAt: now, updatedBy: who });
        save(db); return recDto(db, r, true);
      }
    }
    return offline.PASS;
  });
})();
