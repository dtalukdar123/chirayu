/*
 * HRMS part 2 — onboarding and time (change 100): shared pieces for the induction, probation, roster, attendance and leave screens.
 *   HMIS.hrt.setup(year)                 GET /api/hr/time/setup (cached per page load)
 *   HMIS.hrt.tabs(el, list, cur, onPick) chips as tabs: list [[key, label, count?]]
 *   HMIS.hrt.form(title, fields, save, o)   a dialog form; save(values) may throw to keep it open
 *   HMIS.hrt.empPicker(input, o)         search box that picks an employee (o.onPick(emp), o.departmentId)
 *   HMIS.hrt.deptSelect(sel, list, cur, o)
 *   HMIS.hrt.printLetter(title, html)    an A4 letter on the hospital letterhead
 *   HMIS.hrt.STATUS / statusTag / mins
 */
(function () {
  'use strict';
  const H = window.HMIS;
  const { esc, api, ui } = H;
  let cache = null;

  const STATUS = { PRESENT: ['ok', 'Present', 'P'], HALF: ['warn', 'Half day', 'H'], ABSENT: ['danger', 'Absent', 'A'], OFF: ['muted', 'Weekly off', 'O'],
    HOLIDAY: ['info', 'Holiday', 'HO'], LEAVE: ['info', 'Leave', 'L'], MISSING: ['warn', 'Missing punch', 'M'] };
  const statusTag = (s) => (s ? `<span class="tag ${(STATUS[s] || [''])[0]}">${esc((STATUS[s] || ['', s])[1])}</span>` : '<span class="muted">Not worked out</span>');
  const mins = (m) => (m ? `${Math.floor(m / 60)}h ${String(m % 60).padStart(2, '0')}m` : '');
  const time = (iso) => (iso ? String(iso).slice(11, 16) : '');
  const LSTATUS = { PENDING: ['warn', 'Waiting'], APPROVED: ['ok', 'Approved'], REJECTED: ['danger', 'Not approved'], CANCELLED: ['muted', 'Cancelled'] };
  const leaveTag = (s) => `<span class="tag ${(LSTATUS[s] || [''])[0]}">${esc((LSTATUS[s] || ['', s])[1])}</span>`;
  const n1 = (v) => (v == null ? '' : Number(v).toLocaleString('en-IN', { maximumFractionDigits: 1 }));

  async function setup(year, fresh) {
    if (!cache || fresh || (year && cache.year !== year)) cache = await api.get('/api/hr/time/setup' + (year ? '?year=' + year : ''));
    return cache;
  }

  function tabs(el, list, cur, onPick) {
    el.innerHTML = list.map(([k, l, n]) => `<button type="button" class="chip" data-k="${esc(k)}" aria-pressed="${k === cur}">${esc(l)}${n != null ? `<b>${esc(n)}</b>` : ''}</button>`).join('');
    el.onclick = (e) => { const b = e.target.closest('[data-k]'); if (b) onPick(b.dataset.k); };
  }

  /** fields: [{ k, label, type: text | number | date | time | select | textarea | check | color, value, options: [[v, label]], req, hint, wide, step, min, max }] */
  function form(title, fields, save, o) {
    o = o || {};
    const body = document.createElement('div');
    body.className = 'hrt-form';
    body.innerHTML = fields.map((f, i) => {
      const id = 'hf' + i, v = f.value == null ? '' : f.value;
      let input;
      if (f.type === 'select') input = `<select id="${id}">${(f.options || []).map(([ov, ol]) => `<option value="${esc(ov)}" ${String(ov) === String(v) ? 'selected' : ''}>${esc(ol)}</option>`).join('')}</select>`;
      else if (f.type === 'textarea') input = `<textarea id="${id}" rows="3" maxlength="${f.max || 500}">${esc(v)}</textarea>`;
      else if (f.type === 'check') return `<label class="check ${f.wide ? 'wide' : ''}"><input type="checkbox" id="${id}" ${v ? 'checked' : ''}> ${esc(f.label)}</label>`;
      else input = `<input id="${id}" type="${f.type || 'text'}" value="${esc(v)}" ${f.step ? `step="${f.step}"` : ''} ${f.min != null ? `min="${f.min}"` : ''} ${f.max != null && f.type === 'number' ? `max="${f.max}"` : ''} ${f.type === 'text' || !f.type ? `maxlength="${f.max || 150}"` : ''}>`;
      return `<div class="field ${f.wide ? 'wide' : ''}"><label for="${id}">${esc(f.label)}${f.req ? ' <span class="req">*</span>' : ''}</label>${input}${f.hint ? `<span class="help">${esc(f.hint)}</span>` : ''}</div>`;
    }).join('') + (o.note ? `<p class="help wide">${esc(o.note)}</p>` : '');
    const d = ui.dialog({ title, body, wide: o.wide, buttons: [{ label: 'Back', value: 'cancel' }, { label: o.ok || 'Save', value: 'ok', primary: true }] });
    const vals = () => {
      const r = {};
      fields.forEach((f, i) => {
        const el = body.querySelector('#hf' + i);
        if (f.type === 'check') r[f.k] = el.checked;
        else if (f.type === 'number') r[f.k] = el.value === '' ? null : Number(el.value);
        else r[f.k] = el.value.trim() === '' ? null : el.value.trim();
      });
      return r;
    };
    if (o.onInput) body.addEventListener('input', () => o.onInput(vals(), body));
    let result = null;
    d.beforeClose = async (v) => {
      if (v !== 'ok') return true;
      const r = vals();
      const miss = fields.find((f) => f.req && (r[f.k] == null || r[f.k] === ''));
      if (miss) { ui.toast(`Fill in ${miss.label.toLowerCase()}`, 'error'); return false; }
      try { result = await save(r); return true; } catch (e) { ui.toast(e.message, 'error'); return false; }
    };
    setTimeout(() => { const f = body.querySelector('input,select,textarea'); if (f) f.focus(); }, 30);
    return d.result.then((v) => (v === 'ok' ? (result === undefined ? true : result) : null));
  }

  /** asks for a reason; resolves to the text, or null when closed */
  const reason = (title, label, ok) => form(title, [{ k: 'r', label, type: 'textarea', req: true, wide: true, max: 300 }], (v) => v.r, { ok });

  function empPicker(input, o) {
    o = o || {};
    const list = document.createElement('div');
    list.className = 'hrt-pick'; list.hidden = true;
    input.parentNode.style.position = 'relative';
    input.after(list);
    let rows = [];
    const search = H.debounce(async () => {
      const q = input.value.trim();
      if (q.length < 2) { list.hidden = true; return; }
      try { rows = await api.get(`${o.url || '/api/hr/time/employees'}?q=${encodeURIComponent(q)}${o.departmentId ? '&departmentId=' + o.departmentId : ''}`); } catch (e) { rows = []; }
      list.innerHTML = rows.length ? rows.map((r, i) => `<button type="button" data-i="${i}"><b>${esc(r.name)}</b> <span class="muted">${esc(r.code)} · ${esc(r.designation || '')} · ${esc(r.department || '')}</span></button>`).join('')
        : '<div class="muted" style="padding:6px 8px">No employee found</div>';
      list.hidden = false;
    }, 250);
    input.addEventListener('input', search);
    input.addEventListener('blur', () => setTimeout(() => { list.hidden = true; }, 200));
    list.addEventListener('mousedown', (e) => {
      const b = e.target.closest('[data-i]'); if (!b) return;
      const r = rows[Number(b.dataset.i)]; input.value = `${r.name} (${r.code})`; list.hidden = true; if (o.onPick) o.onPick(r);
    });
  }

  function deptSelect(sel, list, cur, o) {
    o = o || {};
    sel.innerHTML = (o.all ? `<option value="">${esc(o.all)}</option>` : '') + list.map((d) => `<option value="${d.id}" ${String(d.id) === String(cur) ? 'selected' : ''}>${esc(d.name)}</option>`).join('');
  }

  function printLetter(title, html) {
    const w = window.open('', '_blank', 'width=900,height=900');
    if (!w) { ui.toast('Allow pop-ups to print', 'error'); return; }
    w.document.write(`<!doctype html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>
      @page{size:A4;margin:20mm}body{font:11pt/1.5 'Times New Roman',serif;color:#000}.lh{text-align:center;border-bottom:2px solid #000;padding-bottom:6px;margin-bottom:18px}
      .lh b{font-size:15pt}.r{text-align:right}h2{text-align:center;font-size:13pt;text-decoration:underline;margin:18px 0}.sg{margin-top:60px}table{border-collapse:collapse}td{padding:2px 8px 2px 0;vertical-align:top}</style></head>
      <body><div class="lh"><b>${esc(H.config.hospitalName)}</b><br><span>Human Resources Department</span></div>${html}<script>window.onload=function(){window.print()}<\/script></body></html>`);
    w.document.close();
  }

  const css = document.createElement('style');
  css.textContent = `
    .hrt-form { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 8px 12px; min-width: min(560px, 80vw); }
    .hrt-form .field { margin: 0; } .hrt-form .wide { grid-column: 1 / -1; } .hrt-form textarea { width: 100%; }
    .hrt-pick { position: absolute; z-index: 20; left: 0; right: 0; top: 100%; background: var(--surface); border: 1px solid var(--line-strong); border-radius: var(--r-md); box-shadow: 0 6px 18px rgba(0,0,0,.12); max-height: 260px; overflow: auto; }
    .hrt-pick button { display: block; width: 100%; text-align: left; border: 0; background: none; padding: 6px 8px; font: inherit; font-size: var(--fs-sm); cursor: pointer; }
    .hrt-pick button:hover { background: var(--surface-2); }
    .hrt-bar { display: flex; gap: 8px; align-items: end; flex-wrap: wrap; margin-bottom: 8px; }
    .hrt-bar .field { margin: 0; } .hrt-bar .sp { flex: 1; }
    .hrt-prog { height: 6px; border-radius: 3px; background: var(--surface-2); overflow: hidden; margin-top: 3px; } .hrt-prog i { display: block; height: 100%; background: var(--ok, #1c6b37); }
    table.data td.num, table.data th.num { text-align: right; font-variant-numeric: tabular-nums; }
    .sub { color: var(--ink-2); font-size: var(--fs-xs); }
    @media (max-width: 800px) { .hrt-form { grid-template-columns: 1fr; } }`;
  document.head.appendChild(css);

  H.hrt = { setup, tabs, form, reason, empPicker, deptSelect, printLetter, STATUS, statusTag, leaveTag, LSTATUS, mins, time, n1 };
})();
