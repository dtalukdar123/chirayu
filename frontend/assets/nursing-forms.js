/*
 * Nursing e-forms for NABH (change 044): draws the forms defined in nursing-forms.json, and offline test mode.
 *   HMIS.nurForms.defs()                       the forms switched on for this unit (cached)
 *   HMIS.nurForms.fill(adm, def, entry?)       fill a new form, or add to one still open (an episode); resolves to the saved entry
 *   HMIS.nurForms.view(def, entry, opts)       one filled form, read only, with countersign and strike off
 *   HMIS.nurForms.renderForm(def, data, ro)    the form as an element (also used by the set-up preview)
 *   HMIS.nurForms.STATE                        labels of the due states
 * Load after hmis.js and nursing.js. The server checks and scores every entry (Nursing/NursingForms.cs); the score shown here is a preview.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  if (!H || H.nurForms) return;
  const { $, $$, esc, api, ui, store } = H;
  const STATE = { DONE: 'Done', DUE: 'Due', OVERDUE: 'Overdue', OPEN: 'Open', NONE: 'When needed', SEEN: 'Filled' };
  const RISK = { NONE: 'No risk', LOW: 'Low', MODERATE: 'Moderate', HIGH: 'High', VERY_HIGH: 'Very high' };
  const dt = (iso) => iso ? H.fmtDateTime(iso) : '';
  const localInput = (iso) => { if (!iso) return ''; const d = new Date(iso); return new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16); };
  const optLabel = (o) => Array.isArray(o) ? o[1] : o;
  const fieldsOf = (def) => def.sections.flatMap((s) => s.fields);

  function visible(f, data) {
    const si = f.showIf; if (!si) return true;
    const v = data[si.field], vals = Array.isArray(v) ? v.map(String) : v == null || v === '' ? [] : [String(v)];
    if (si.eq != null) return vals.includes(si.eq);
    if (si.in) return vals.some((x) => si.in.includes(x));
    if (si.truthy) return vals.some((x) => x && x !== 'false');
    return true;
  }
  /** Same scoring as the server: score and multiscore fields that show; the band is the last whose minimum the score reaches. */
  function score(def, data, preview) {
    if (!def.score) return null;
    let s = 0, any = false, answered = false, onlyTicks = true;
    fieldsOf(def).forEach((f) => {
      if (!visible(f, data)) return;
      if (f.type === 'score') { any = true; onlyTicks = false; if (data[f.key] != null && data[f.key] !== '') { s += Number(data[f.key]); answered = true; } }
      if (f.type === 'multiscore') { any = true; (data[f.key] || []).forEach((l) => { const o = f.options.find((x) => x[1] === l); if (o) s += o[0]; }); }
    });
    if (!any || (preview && !answered && !onlyTicks)) return null;
    let band = null; def.score.bands.forEach((b) => { if (s >= b[0]) band = b; });
    return { score: s, risk: band && band[1], label: band && band[2], action: band && band[3] };
  }
  const riskTag = (risk, label) => risk ? `<span class="rk rk-${risk.toLowerCase()}">${esc(label || RISK[risk] || risk)}</span>` : '';

  /* ================================================================ drawing a form */
  let seq = 0;
  function input(f, v, ro, id) {
    const dis = ro ? 'disabled' : '';
    switch (f.type) {
      case 'text': return `<input type="text" id="${id}" maxlength="500" value="${esc(v ?? '')}" ${dis}>`;
      case 'textarea': return `<textarea id="${id}" rows="3" maxlength="4000" ${dis}>${esc(v ?? '')}</textarea>`;
      case 'number': return `<input type="number" id="${id}" ${f.min != null ? `min="${f.min}"` : ''} ${f.max != null ? `max="${f.max}"` : ''} step="any" value="${v ?? ''}" ${dis}>`;
      case 'datetime': return `<input type="datetime-local" id="${id}" value="${localInput(v)}" ${dis}>`;
      case 'time': return `<input type="time" id="${id}" value="${esc(v ?? '')}" ${dis}>`;
      case 'yesno': return `<div class="nf-opts" role="radiogroup">${[[true, 'Yes'], [false, 'No']].map(([b, l]) => `<label><input type="radio" name="${id}" value="${b}" ${v === b ? 'checked' : ''} ${dis}><span>${l}</span></label>`).join('')}</div>`;
      case 'choice':
        return f.options.length > 7 ? `<select id="${id}" ${dis}><option value="">Choose</option>${f.options.map((o) => `<option ${o === v ? 'selected' : ''}>${esc(o)}</option>`).join('')}</select>`
          : `<div class="nf-opts" role="radiogroup">${f.options.map((o) => `<label><input type="radio" name="${id}" value="${esc(o)}" ${o === v ? 'checked' : ''} ${dis}><span>${esc(o)}</span></label>`).join('')}</div>`;
      case 'score': return `<div class="nf-opts" role="radiogroup">${f.options.map(([p, l]) => `<label><input type="radio" name="${id}" value="${p}" ${v != null && Number(v) === p ? 'checked' : ''} ${dis}><span>${esc(l)} <em>${p}</em></span></label>`).join('')}</div>`;
      case 'multi': case 'multiscore':
        return `<div class="nf-opts nf-multi">${f.options.map((o) => { const l = optLabel(o); return `<label><input type="checkbox" name="${id}" value="${esc(l)}" ${(v || []).includes(l) ? 'checked' : ''} ${dis}><span>${esc(l)}${Array.isArray(o) ? ` <em>${o[0]}</em>` : ''}</span></label>`; }).join('')}</div>`;
      case 'grid': {
        const rows = (v || []).slice(); if (!ro) rows.push({});
        return `<div class="nf-grid" id="${id}"><table class="ch-tbl"><thead><tr>${f.columns.map((c) => `<th>${esc(c.label)}</th>`).join('')}</tr></thead><tbody>
          ${rows.map((r, i) => `<tr data-row="${i}">${f.columns.map((c) => `<td>${cell(c, r[c.key], ro)}</td>`).join('')}</tr>`).join('')}</tbody></table>
          ${ro ? '' : '<button type="button" class="btn btn-sm nf-addrow">＋ Row</button>'}</div>`;
      }
      case 'info': return '';
      default: return '';
    }
  }
  function cell(c, v, ro) {
    const dis = ro ? 'disabled' : '';
    if (c.type === 'yesno') return `<select data-c="${c.key}" ${dis}><option value=""></option><option value="true" ${v === true ? 'selected' : ''}>Yes</option><option value="false" ${v === false ? 'selected' : ''}>No</option></select>`;
    if (c.type === 'choice') return `<select data-c="${c.key}" ${dis}><option value=""></option>${c.options.map((o) => `<option ${o === v ? 'selected' : ''}>${esc(o)}</option>`).join('')}</select>`;
    if (c.type === 'number') return `<input type="number" data-c="${c.key}" step="any" value="${v ?? ''}" ${dis}>`;
    if (c.type === 'time') return `<input type="time" data-c="${c.key}" value="${esc(v ?? '')}" ${dis}>`;
    return `<input type="text" data-c="${c.key}" maxlength="500" value="${esc(v ?? '')}" ${dis}>`;
  }
  const nowHm = () => new Date().toTimeString().slice(0, 5);

  /** The form as an element: el.read() gives the answers, el.refresh() redraws what shows and the score. */
  function renderForm(def, data, ro) {
    data = Object.assign({}, data || {});
    const pre = 'nf' + (++seq) + '-';
    const el = document.createElement('div');
    el.className = 'nf';
    el.innerHTML = def.sections.map((s) => `<fieldset class="nf-sec"><legend>${esc(s.title)}</legend>${s.fields.map((f) =>
      `<div class="field nf-f nf-t-${f.type}" data-k="${f.key}"><label for="${pre + f.key}">${esc(f.label)}${f.required ? '<span class="req">*</span>' : ''}</label>${input(f, data[f.key], ro, pre + f.key)}</div>`).join('')}</fieldset>`).join('')
      + (def.score ? '<div class="nur-news nf-score" aria-live="polite"></div>' : '');
    const byKey = Object.fromEntries(fieldsOf(def).map((f) => [f.key, f]));
    el.read = () => {
      const out = {};
      fieldsOf(def).forEach((f) => {
        const id = pre + f.key, box = $(`.nf-f[data-k="${f.key}"]`, el);
        if (!box || box.hidden) return;
        let v;
        switch (f.type) {
          case 'text': case 'textarea': case 'time': v = $('#' + CSS.escape(id), el).value.trim() || null; break;
          case 'number': { const x = $('#' + CSS.escape(id), el).value; v = x === '' ? null : Number(x); break; }
          case 'datetime': { const x = $('#' + CSS.escape(id), el).value; v = x ? new Date(x).toISOString() : null; break; }
          case 'yesno': { const x = $(`input[name="${id}"]:checked`, el); v = x ? x.value === 'true' : null; break; }
          case 'choice': { const s = $('#' + CSS.escape(id), el); if (s) v = s.value || null; else { const x = $(`input[name="${id}"]:checked`, el); v = x ? x.value : null; } break; }
          case 'score': { const x = $(`input[name="${id}"]:checked`, el); v = x ? Number(x.value) : null; break; }
          case 'multi': case 'multiscore': v = $$(`input[name="${id}"]:checked`, el).map((x) => x.value); if (!v.length) v = null; break;
          case 'grid': v = $$(`#${CSS.escape(id)} tbody tr`, el).map((tr) => {
            const r = {}; $$('[data-c]', tr).forEach((x) => { const c = byKey[f.key].columns.find((cc) => cc.key === x.dataset.c); let val = x.value;
              if (val === '') return; if (c.type === 'number') val = Number(val); if (c.type === 'yesno') val = val === 'true'; r[x.dataset.c] = val; });
            return r; }).filter((r) => Object.keys(r).length); if (!v.length) v = null; break;
          default: v = null;
        }
        if (v != null) out[f.key] = v;
      });
      return out;
    };
    el.refresh = () => {
      const cur = el.read();
      fieldsOf(def).forEach((f) => { const box = $(`.nf-f[data-k="${f.key}"]`, el); if (box) box.hidden = !visible(f, cur); });
      $$('.nf-sec', el).forEach((s) => { s.hidden = $$('.nf-f', s).every((b) => b.hidden); });
      const sc = $('.nf-score', el);
      if (sc) { const r = score(def, el.read(), true); sc.innerHTML = r ? `Score <b>${r.score}</b> · ${riskTag(r.risk, r.label)}${r.action ? ` <span>${esc(r.action)}</span>` : ''}` : 'Answer the scored questions'; }
    };
    if (!ro) {
      el.addEventListener('change', el.refresh); el.addEventListener('input', el.refresh);
      el.addEventListener('click', (e) => {
        const b = e.target.closest('.nf-addrow'); if (!b) return;
        const grid = b.closest('.nf-grid'), f = byKey[grid.closest('.nf-f').dataset.k], tb = $('tbody', grid);
        const tr = document.createElement('tr'); tr.innerHTML = f.columns.map((c) => `<td>${cell(c, c.type === 'time' ? nowHm() : null, false)}</td>`).join('');
        tb.appendChild(tr); const first = $('input:not([type=time]),select', tr); if (first) first.focus();
      });
      // a new grid row starts with the time now
      $$('.nf-grid tbody tr:last-child input[type=time]', el).forEach((x) => { if (!x.value) x.value = nowHm(); });
    }
    el.refresh();
    return el;
  }

  function markErrors(el, e) {
    $$('.nf-f.invalid', el).forEach((f) => f.classList.remove('invalid'));
    Object.keys((e && e.errors) || {}).forEach((k) => { const f = $(`.nf-f[data-k="${k}"]`, el); if (f) f.classList.add('invalid'); });
    const first = $('.nf-f.invalid', el); if (first) first.scrollIntoView({ block: 'center', behavior: 'smooth' });
  }

  /* ================================================================ fill, view */
  let cache = null;
  async function defs(fresh) { if (!cache || fresh) cache = await api.get('/api/nursing/forms/defs'); return cache; }

  async function fill(adm, def, entry) {
    const data = entry ? JSON.parse(entry.data || '{}') : {};
    const el = renderForm(def, data, false);
    const episode = def.mode === 'episode';
    const head = document.createElement('div');
    head.innerHTML = `<p class="help" style="margin:0 0 10px">${esc(def.nabh ? 'NABH ' + def.nabh + ' · ' : '')}${esc(adm.name)}${adm.bedCode ? ' · ' + esc(adm.bedCode) : ''}${entry ? ` · started ${esc(dt(entry.at))} by ${esc(entry.by)}` : ''}${episode ? ' · stays open: add rows over time, then close it' : ''}</p>`;
    head.appendChild(el);
    const buttons = [{ label: 'Cancel', value: 'cancel' }].concat(episode ? [{ label: 'Save, keep open', value: 'save' }, { label: 'Save and close', value: 'close', primary: true }] : [{ label: 'Save and sign', value: 'close', primary: true }]);
    const d = ui.dialog({ title: def.name, body: head, wide: true, buttons });
    let out = null;
    d.beforeClose = (b) => {
      if (b !== 'save' && b !== 'close') return true;
      const body = { admissionId: adm.admissionId, code: def.code, data: el.read(), close: b === 'close' };
      const call = entry ? api.put('/api/nursing/forms/entries?id=' + entry.id, body) : api.post('/api/nursing/forms/entries', body);
      return call.then((r) => { out = r; ui.toast(def.name + (b === 'close' ? ' saved' : ' saved, still open') + (r.risk ? ' · ' + (RISK[r.risk] || r.risk) + ' risk' : '')); return true; })
        .catch((e) => { markErrors(el, e); ui.toast(e.message, 'error'); return false; });
    };
    await d.result; return out;
  }

  /** One entry read only. opts: { canSign, canStrike, me, onChange } */
  async function view(def, entry, opts) {
    opts = opts || {};
    const body = document.createElement('div');
    const cs = def.countersign;
    body.innerHTML = `<p class="help" style="margin:0 0 10px">${esc(dt(entry.at))} · ${esc(entry.by)}${entry.status === 'OPEN' ? ' · <b>open</b>' : ''}${entry.updatedAt ? ` · last added ${esc(dt(entry.updatedAt))} by ${esc(entry.updatedBy)}` : ''}
      ${entry.score != null ? ` · score <b>${entry.score}</b> ${riskTag(entry.risk)}` : ''}${cs ? ` · ${esc(cs.label)}: ${entry.countersignedAt ? esc(entry.countersignedBy + ', ' + dt(entry.countersignedAt)) : '<b class="ch-hi">not signed yet</b>'}` : ''}
      ${entry.struckAt ? `<br><b class="ch-hi">Struck off</b> by ${esc(entry.struckBy)}: ${esc(entry.struckReason)}` : ''}</p>`;
    body.appendChild(renderForm(def, JSON.parse(entry.data || '{}'), true));
    const buttons = [{ label: 'Close', value: 'close' }];
    if (opts.canStrike && !entry.struckAt) buttons.unshift({ label: 'Strike off', value: 'strike', danger: true });
    if (cs && !entry.countersignedAt && !entry.struckAt && opts.canSign) buttons.push({ label: 'Sign: ' + cs.label, value: 'sign', primary: true });
    if (entry.status === 'OPEN' && !entry.struckAt && opts.canChart) buttons.push({ label: 'Add to it', value: 'add', primary: !buttons.some((b) => b.primary) });
    const d = ui.dialog({ title: def.name, body, wide: true, buttons });
    let changed = false;
    d.beforeClose = (b) => {
      if (b === 'sign') return api.post('/api/nursing/forms/countersign?id=' + entry.id, {}).then(() => { ui.toast('Signed'); changed = true; return true; }).catch((e) => { ui.toast(e.message, 'error'); return false; });
      return true;
    };
    const r = await d.result;
    if (r === 'strike' && H.nur && await H.nur.strike('form', entry.id)) changed = true;
    if (r === 'add' && opts.adm && await fill(opts.adm, def, entry)) changed = true;
    return changed;
  }

  /* ================================================================ offline test mode */
  if (H.config.offline) {
    const { offline } = H;
    const KEY = 'hmis.mock.nurforms';
    let catalog = null;
    async function cat() { if (!catalog) catalog = await fetch(H.root() + 'assets/nursing-forms.json').then((r) => r.json()); return catalog; }
    const load = () => store.get(KEY, null) || { settings: {}, entries: [], seq: 0 };
    const save = (db) => store.set(KEY, db);
    function err(status, message, errors) { const e = new Error(message); e.status = status; if (errors) e.errors = errors; throw e; }
    const all = (c) => c.builtins.map((b) => Object.assign({ builtin: true, due: b.due || 'event' }, b)).concat(c.forms);
    const setting = (db, d) => Object.assign({ enabled: d.default !== false, hours: d.due === 'event' ? null : d.hours ?? null }, db.settings[d.code] || {});
    function check(d, data, requireAll) {
      const out = {}, errors = {};
      fieldsOf(d).forEach((f) => {
        if (f.type === 'info' || !visible(f, data)) return;
        const v = data[f.key];
        if (v == null || v === '' || (Array.isArray(v) && !v.length)) { if (f.required && (requireAll || f.type !== 'grid')) errors[f.key] = [f.label + ': required']; return; }
        if (f.type === 'choice' && !f.options.includes(v)) { errors[f.key] = [f.label + ': choose from the list']; return; }
        if (f.type === 'number' && ((f.min != null && v < f.min) || (f.max != null && v > f.max))) { errors[f.key] = [`${f.label}: ${f.min} to ${f.max}`]; return; }
        if (f.type === 'score' && !f.options.some((o) => o[0] === Number(v))) { errors[f.key] = [f.label + ': choose from the list']; return; }
        out[f.key] = v;
      });
      const k = Object.keys(errors); if (k.length) err(400, k.length === 1 ? errors[k[0]][0] : 'Some answers are missing', errors);
      const s = score(d, out);
      return { data: out, score: s ? s.score : null, risk: s ? s.risk : null };
    }
    const dto = (e) => Object.assign({}, e, { data: JSON.stringify(e.data) });
    offline.handlers.push(async ({ method, parts, q, body, who }) => {
      if (parts[1] !== 'nursing' || parts[2] !== 'forms') return offline.PASS;
      const c = await cat(), db = load(), p3 = parts[3] || ''; body = body || {};
      const find = (code) => all(c).find((d) => d.code === String(code || '').toUpperCase());
      if (p3 === 'defs') return { builtins: c.builtins.map((b) => { const s = setting(db, b); return { code: b.code, name: b.name, tab: b.tab, enabled: s.enabled, hours: s.hours, due: b.due || 'event' }; }),
        forms: c.forms.filter((d) => setting(db, d).enabled).map((d) => Object.assign({}, d, { hours: setting(db, d).hours })) };
      if (p3 === 'config' && method === 'GET') return all(c).map((d) => { const s = setting(db, d); return { code: d.code, name: d.name, group: d.group, nabh: d.nabh, due: d.due || 'event', hours: s.hours,
        defaultHours: d.hours ?? null, enabled: s.enabled, builtin: !!d.builtin, countersign: d.countersign ? d.countersign.label : null, updatedAt: s.at || null, updatedBy: s.by || null }; });
      if (p3 === 'config') {
        (Array.isArray(body) ? body : []).forEach((i) => { const d = find(i.code); if (!d) err(400, 'Unknown form ' + i.code);
          const hours = d.due === 'admission' || d.due === 'every' ? (i.hours ?? d.hours) : null; if (hours != null && (hours < 1 || hours > 720)) err(400, d.name + ': hours must be 1 to 720');
          const old = setting(db, d); if (old.enabled !== !!i.enabled || old.hours !== hours) db.settings[d.code] = { enabled: !!i.enabled, hours, at: new Date().toISOString(), by: who }; });
        save(db); return offline.route('GET', '/api/nursing/forms/config');
      }
      if (p3 === 'entries' && method === 'GET') { const aid = Number(q.get('admissionId')), code = q.get('code'); return db.entries.filter((e) => e.admissionId === aid && (!code || e.formCode === code)).sort((a, b) => b.at.localeCompare(a.at)).map(dto); }
      if (p3 === 'entries') {
        const now = new Date().toISOString();
        if (method === 'PUT') {
          const e = db.entries.find((x) => x.id === Number(q.get('id'))); if (!e) err(404, 'Form not found');
          if (e.status !== 'OPEN' || e.struckAt) err(409, 'This form is closed. Fill a new one.');
          const r = check(find(e.formCode), body.data || {}, !!body.close);
          Object.assign(e, r, { updatedAt: now, updatedBy: who }); if (body.close) Object.assign(e, { status: 'FINAL', closedAt: now });
          save(db); return dto(e);
        }
        const d = find(body.code); if (!d || d.builtin) err(400, 'Choose the form');
        if (!setting(db, d).enabled) err(409, d.name + ' is switched off for this unit (Nursing > NABH forms set-up).');
        const close = d.mode !== 'episode' || !!body.close, r = check(d, body.data || {}, close);
        const a = (store.get('hmis.mock.adt', null) || { admissions: [] }).admissions.find((x) => x.id === Number(body.admissionId));
        if (!a) err(404, 'Admission not found'); if (a.status !== 'ADMITTED') err(409, 'This patient is not admitted any more, so the chart is closed.');
        const e = Object.assign({ id: ++db.seq, admissionId: a.id, formCode: d.code, status: close ? 'FINAL' : 'OPEN', at: now, by: who, closedAt: close ? now : null }, r);
        db.entries.push(e); save(db); return dto(e);
      }
      if (p3 === 'countersign') {
        const e = db.entries.find((x) => x.id === Number(q.get('id'))); if (!e) err(404, 'Form not found');
        const d = find(e.formCode); if (!d.countersign) err(409, 'This form is not countersigned.');
        if (e.countersignedAt) err(409, 'Already signed by ' + e.countersignedBy + '.');
        if (d.countersign.notSameUser && e.by === who) err(403, 'A second person must sign: not the one who filled it.');
        Object.assign(e, { countersignedAt: new Date().toISOString(), countersignedBy: who }); save(db); return dto(e);
      }
      if (p3 === 'status') {
        const aid = Number(q.get('admissionId')), a = (store.get('hmis.mock.adt', null) || { admissions: [] }).admissions.find((x) => x.id === aid); if (!a) err(404, 'Admission not found');
        const nur = store.get('hmis.mock.nur', null) || { assessments: [] }, now = Date.now();
        return all(c).filter((d) => setting(db, d).enabled && !(d.builtin && d.due === 'event')).map((d) => {
          const hours = setting(db, d).hours ?? d.hours;
          const mine = db.entries.filter((e) => e.admissionId === aid && e.formCode === d.code && !e.struckAt).map((e) => ({ at: e.at, status: e.status, score: e.score, risk: e.risk, cs: e.countersignedAt }))
            .concat((nur.assessments || []).filter((x) => x.admissionId === aid && x.kind === d.code).map((x) => ({ at: x.at, status: 'FINAL', score: x.score, risk: x.risk, cs: x.at }))).sort((x, y) => y.at.localeCompare(x.at));
          const last = mine[0], st = { code: d.code, entries: mine.length, lastAt: last ? last.at : null, lastScore: last ? last.score : null, lastRisk: last ? last.risk : null, countersignPending: 0, countersignOverdue: false };
          if (d.due === 'admission' && hours) { const due = Date.parse(a.admittedAt) + hours * 3600000; st.dueAt = new Date(due).toISOString(); st.state = last ? (last.status === 'OPEN' ? 'OPEN' : 'DONE') : now > due ? 'OVERDUE' : 'DUE'; }
          else if (d.due === 'every' && hours) { const due = Date.parse(last ? last.at : a.admittedAt) + hours * 3600000; st.dueAt = new Date(due).toISOString(); st.state = now > due ? 'OVERDUE' : now > due - Math.min(2, hours / 4) * 3600000 ? 'DUE' : 'DONE'; }
          else st.state = mine.some((x) => x.status === 'OPEN') ? 'OPEN' : mine.length ? 'SEEN' : 'NONE';
          if (d.countersign && !d.builtin) { const p = mine.filter((x) => !x.cs); st.countersignPending = p.length; st.countersignOverdue = !!d.countersign.withinHours && p.some((x) => Date.parse(x.at) + d.countersign.withinHours * 3600000 < now); }
          return st;
        });
      }
      if (p3 === 'to-sign') return db.entries.filter((e) => !e.countersignedAt && !e.struckAt && e.by !== who && (find(e.formCode) || {}).countersign).map((e) => ({ id: e.id, admissionId: e.admissionId, formCode: e.formCode, at: e.at, by: e.by }));
      err(404, 'Not found');
    });
    // strike off a form entry (the nursing.js handler knows vitals, io, mar and note)
    offline.handlers.unshift(async ({ parts, q, body, who }) => {
      if (parts[1] !== 'nursing' || parts[2] !== 'strike' || q.get('kind') !== 'form') return offline.PASS;
      const db = load(), e = db.entries.find((x) => x.id === Number(q.get('id'))); if (!e) err(404, 'Entry not found');
      const why = String((body || {}).text || '').trim(); if (!why) err(400, 'Give the reason, e.g. entered for the wrong patient', { text: ['Give the reason'] });
      if (e.struckAt) err(409, 'This entry is already struck off.');
      Object.assign(e, { struckAt: new Date().toISOString(), struckBy: who, struckReason: why.slice(0, 200) }); save(db); return { ok: true };
    });
  }

  H.nurForms = { defs, fill, view, renderForm, score, visible, STATE, RISK };
})();
