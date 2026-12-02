/*
 * Screen tools: the small bar of Info, History, Excel and Versions buttons that sits in a screen's header.
 * Any screen (built-in or designed) switches on the tools it needs:
 *
 *   HMIS.tools.attach({
 *     info:     { what: 'What this screen is for', verify: 'How to check the figures' },
 *     history:  () => current record ? { entity: 'Service', key: 'LAB0001', title: 'CBC', labels: { price: 'Price' } } : null,
 *               // or { title, load: async () => entries } for records that keep their own history
 *     exportCsv: async () => ({ fileName: 'services.csv', columns: [{ key, label }], rows: [...] }),
 *     importCsv: { title, help: 'html', template: { fileName, columns }, run: async (rows, dryRun) => result, done: () => reload() },
 *     versions: { list: async () => [{ version, publishedAt, publishedBy }], get: async (v) => definition }
 *   });
 *
 *   HMIS.tools.csv.build(columns, rows) / .parse(text) / .download(fileName, columns, rows)
 * Excel opens and saves the CSV files directly.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  const { $, $$, esc, api, ui, icon } = H;

  /* ------------------------------------------------------------------ CSV */
  const csv = {
    cell(v) {
      if (v == null) return '';
      const s = typeof v === 'object' ? JSON.stringify(v) : String(v);
      // A leading = + - @ would be run as a formula by Excel; a quote mark in front keeps it as text.
      const safe = /^[=+\-@]/.test(s) && !/^-?\d+(\.\d+)?$/.test(s) ? "'" + s : s;
      return /[",\r\n]/.test(safe) ? '"' + safe.replace(/"/g, '""') + '"' : safe;
    },
    build(columns, rows) {
      // Headings are the field names, so a downloaded sheet can be uploaded back.
      const head = columns.map((c) => csv.cell(c.key)).join(',');
      const body = rows.map((r) => columns.map((c) => csv.cell(typeof c.get === 'function' ? c.get(r) : r[c.key])).join(','));
      return '\ufeff' + [head, ...body].join('\r\n') + '\r\n';
    },
    parse(text) {
      const t = String(text || '').replace(/^\ufeff/, '');
      const rows = []; let row = [], cur = '', q = false;
      for (let i = 0; i < t.length; i++) {
        const ch = t[i];
        if (q) {
          if (ch === '"') { if (t[i + 1] === '"') { cur += '"'; i++; } else q = false; }
          else cur += ch;
        } else if (ch === '"') q = true;
        else if (ch === ',') { row.push(cur); cur = ''; }
        else if (ch === '\n' || ch === '\r') {
          if (ch === '\r' && t[i + 1] === '\n') i++;
          row.push(cur); cur = '';
          if (row.some((x) => x !== '')) rows.push(row);
          row = [];
        } else cur += ch;
      }
      row.push(cur);
      if (row.some((x) => x !== '')) rows.push(row);
      if (!rows.length) return { headers: [], rows: [] };
      const headers = rows[0].map((h) => h.trim());
      return {
        headers,
        rows: rows.slice(1).map((r) => {
          const o = {};
          headers.forEach((h, i) => { if (h) o[h] = (r[i] ?? '').replace(/^'(?=[=+\-@])/, ''); });
          return o;
        })
      };
    },
    download(fileName, columns, rows) {
      const blob = new Blob([csv.build(columns, rows)], { type: 'text/csv;charset=utf-8' });
      const a = document.createElement('a');
      a.href = URL.createObjectURL(blob);
      a.download = fileName;
      document.body.appendChild(a); a.click();
      setTimeout(() => { URL.revokeObjectURL(a.href); a.remove(); }, 1000);
    }
  };

  /* ------------------------------------------------------------------ history */
  const SKIP = new Set(['updatedAt', 'updatedBy', 'createdAt', 'createdBy', 'groupName', 'serviceTypeName', 'departmentName', 'rowVer', 'id']);
  const human = (k) => k.replace(/\[(\d+)\]/g, ' $1').replace(/\./g, ' › ').replace(/([a-z])([A-Z])/g, '$1 $2').replace(/^./, (c) => c.toUpperCase());
  function flatten(o, pre, out) {
    out = out || {};
    if (o == null || typeof o !== 'object') { if (pre) out[pre] = o; return out; }
    if (Array.isArray(o)) {
      if (!o.length) { out[pre] = ''; return out; }
      if (o.every((x) => x == null || typeof x !== 'object')) { out[pre] = o.join(', '); return out; }
      o.forEach((x, i) => flatten(x, `${pre}[${i + 1}]`, out));
      return out;
    }
    Object.keys(o).forEach((k) => { if (!SKIP.has(k)) flatten(o[k], pre ? pre + '.' + k : k, out); });
    return out;
  }
  const show = (v) => (v === true ? 'Yes' : v === false ? 'No' : v == null || v === '' ? '—' : String(v));
  function diff(a, b) {
    const fa = flatten(a || {}), fb = flatten(b || {});
    const keys = [...new Set([...Object.keys(fa), ...Object.keys(fb)])];
    return keys.filter((k) => show(fa[k]) !== show(fb[k])).map((k) => ({ key: k, from: fa[k], to: fb[k] }));
  }
  async function historyDialog(h) {
    const body = document.createElement('div');
    body.innerHTML = '<div class="empty">Loading…</div>';
    ui.dialog({ title: 'History · ' + (h.title || h.key), body, wide: true });
    let entries;
    try { entries = h.load ? await h.load() : await api.get(`/api/audit/history?entity=${encodeURIComponent(h.entity)}&key=${encodeURIComponent(h.key)}`); }
    catch (e) { body.innerHTML = `<div class="empty"><strong>History could not be read</strong>${esc(e.message)}</div>`; return; }
    if (!entries.length) { body.innerHTML = '<div class="empty"><strong>No changes recorded</strong>Changes made from now on will be listed here.</div>'; return; }
    const label = (k) => (h.labels && h.labels[k.split(/[.[]/)[0]] && !/[.[]/.test(k) ? h.labels[k] : human(k));
    body.innerHTML = `<div class="tl-list">${entries.map((e) => {
      const act = e.action === 'C' ? 'Created' : e.action === 'D' ? 'Removed' : 'Changed';
      const changes = e.action === 'U' && (e.oldValues || e.newValues) ? diff(e.oldValues, e.newValues) : [];
      return `<section class="tl-item"><header><strong>${act}</strong> <span>${esc(H.fmtDateTime(e.at))} · ${esc(e.by)}</span>${e.reason ? `<em>${esc(e.reason)}</em>` : ''}</header>
        ${changes.length ? `<table class="data tl-tbl"><thead><tr><th style="width:34%">Field</th><th>Before</th><th>After</th></tr></thead><tbody>${changes.slice(0, 80).map((c) =>
          `<tr><td>${esc(label(c.key))}</td><td class="tl-old">${esc(show(c.from))}</td><td class="tl-new">${esc(show(c.to))}</td></tr>`).join('')}</tbody></table>`
          : e.action === 'U' ? '<p class="help" style="margin:2px 0 0">No field values changed.</p>' : ''}</section>`;
    }).join('')}</div>`;
  }

  /* ------------------------------------------------------------------ import */
  function importDialog(o) {
    const body = document.createElement('div');
    body.innerHTML = `<div class="imp">
      <p style="margin-top:0">${o.help || 'Choose a CSV file saved from Excel. The first row must hold the column names.'}</p>
      <div class="inline" style="gap:8px;flex-wrap:wrap"><input type="file" accept=".csv,text/csv" id="imp-file">
        ${o.template ? '<button type="button" class="btn btn-sm" id="imp-tpl">Download blank sheet</button>' : ''}</div>
      <div id="imp-sum" class="imp-sum" hidden></div>
      <div id="imp-res" class="imp-res"></div></div>`;
    const d = ui.dialog({ title: o.title || 'Import from Excel', body, wide: true, buttons: [{ label: 'Close', value: 'close' }, { label: 'Check sheet', value: 'check' }, { label: 'Import now', value: 'run', primary: true }] });
    const runBtn = $('[data-v="run"]', d), checkBtn = $('[data-v="check"]', d);
    runBtn.disabled = true; checkBtn.disabled = true;
    let rows = null, checked = false;
    if (o.template) $('#imp-tpl', body).addEventListener('click', () => csv.download(o.template.fileName, o.template.columns, []));
    $('#imp-file', body).addEventListener('change', async (e) => {
      const f = e.target.files[0];
      rows = null; checked = false; runBtn.disabled = true; $('#imp-res', body).innerHTML = '';
      if (!f) { checkBtn.disabled = true; return; }
      if (f.size > 5 * 1024 * 1024) { ui.toast('The file is larger than 5 MB', 'error'); return; }
      const p = csv.parse(await f.text());
      rows = p.rows;
      $('#imp-sum', body).hidden = false;
      $('#imp-sum', body).textContent = `${rows.length} row(s) · columns: ${p.headers.filter(Boolean).join(', ')}`;
      checkBtn.disabled = !rows.length;
    });
    const draw = (r, dry) => {
      $('#imp-res', body).innerHTML = `<p class="imp-counts"><span class="tag ok">${r.added} ${dry ? 'to add' : 'added'}</span> <span class="tag info">${r.updated} ${dry ? 'to update' : 'updated'}</span> <span class="tag ${r.failed ? 'danger' : 'muted'}">${r.failed} refused</span></p>
        <div class="imp-tbl"><table class="data"><thead><tr><th class="n" style="width:60px">Row</th><th style="width:110px">Code</th><th>Name</th><th style="width:110px">Result</th><th>Why</th></tr></thead>
        <tbody>${r.rows.map((x) => `<tr class="${x.result === 'refused' ? 'imp-bad' : ''}"><td class="n">${x.row}</td><td>${esc(x.code || '')}</td><td>${esc(x.name || '')}</td><td>${esc(x.result)}</td><td>${esc(x.message || '')}</td></tr>`).join('')}</tbody></table></div>`;
    };
    d.beforeClose = (v) => {
      if (v === 'check' && rows) {
        checkBtn.disabled = true;
        o.run(rows, true).then((r) => { draw(r, true); checked = true; runBtn.disabled = !(r.added + r.updated); })
          .catch((e) => ui.toast(e.message, 'error')).finally(() => { checkBtn.disabled = false; });
        return false;
      }
      if (v === 'run' && rows && checked) {
        runBtn.disabled = true; checkBtn.disabled = true;
        o.run(rows, false).then((r) => { draw(r, false); ui.toast(`${r.added} added, ${r.updated} updated${r.failed ? ', ' + r.failed + ' refused' : ''}`); if (o.done) o.done(); })
          .catch((e) => { ui.toast(e.message, 'error'); runBtn.disabled = false; });
        return false;
      }
      return v === 'close';
    };
  }

  /* ------------------------------------------------------------------ versions (designed forms) */
  const FIELD_PROPS = ['label', 'type', 'w', 'required', 'list', 'options', 'min', 'max', 'decimals', 'unit', 'formula', 'showIf', 'inList', 'searchable', 'help', 'text', 'columns'];
  function compareDefs(a, b) {
    const map = (d) => { const m = new Map(); (d.sections || []).forEach((s) => (s.fields || []).forEach((f) => m.set(f.key, Object.assign({ section: s.title || '' }, f)))); return m; };
    const A = map(a), B = map(b), out = [];
    B.forEach((f, k) => { if (!A.has(k)) out.push({ kind: 'Added', label: f.label, detail: `${H.fx ? H.fx.typeOf(f.type).name : f.type} in “${f.section}”` }); });
    A.forEach((f, k) => { if (!B.has(k)) out.push({ kind: 'Removed', label: f.label, detail: `was in “${f.section}”` }); });
    A.forEach((f, k) => {
      const g = B.get(k); if (!g) return;
      const ch = [];
      if (f.section !== g.section) ch.push(`moved from “${f.section}” to “${g.section}”`);
      FIELD_PROPS.forEach((p) => { const x = JSON.stringify(f[p] ?? null), y = JSON.stringify(g[p] ?? null); if (x !== y) ch.push(`${human(p).toLowerCase()}: ${p === 'options' || p === 'columns' ? 'changed' : `${show(f[p])} → ${show(g[p])}`}`); });
      if (ch.length) out.push({ kind: 'Changed', label: g.label, detail: ch.join('; ') });
    });
    return out;
  }
  async function versionsDialog(o) {
    let list;
    try { list = await o.list(); } catch (e) { ui.toast(e.message, 'error'); return; }
    if (list.length < 2) { ui.toast(list.length ? 'Only one version is published so far' : 'Nothing is published yet'); return; }
    const opt = (v) => `<option value="${v.version}">Version ${v.version} · ${esc(H.fmtDateTime(v.publishedAt))} · ${esc(v.publishedBy)}</option>`;
    const body = document.createElement('div');
    body.innerHTML = `<div class="inline" style="gap:8px;flex-wrap:wrap;margin-bottom:8px"><label>From <select id="vc-a">${list.map(opt).join('')}</select></label>
      <label>To <select id="vc-b">${list.map(opt).join('')}</select></label></div><div id="vc-out"></div>`;
    ui.dialog({ title: 'Compare versions', body, wide: true });
    $('#vc-a', body).value = String(list[1].version); $('#vc-b', body).value = String(list[0].version);
    const run = async () => {
      const a = Number($('#vc-a', body).value), b = Number($('#vc-b', body).value);
      try {
        const [da, db] = await Promise.all([o.get(a), o.get(b)]);
        const ch = compareDefs(da, db);
        $('#vc-out', body).innerHTML = ch.length ? `<table class="data"><thead><tr><th style="width:90px">Change</th><th style="width:30%">Field</th><th>Detail</th></tr></thead><tbody>${ch.map((c) =>
          `<tr><td><span class="tag ${c.kind === 'Added' ? 'ok' : c.kind === 'Removed' ? 'danger' : 'info'}">${c.kind}</span></td><td>${esc(c.label)}</td><td>${esc(c.detail)}</td></tr>`).join('')}</tbody></table>`
          : '<div class="empty"><strong>No differences</strong>The fields are the same in both versions.</div>';
      } catch (e) { ui.toast(e.message, 'error'); }
    };
    $('#vc-a', body).addEventListener('change', run); $('#vc-b', body).addEventListener('change', run);
    run();
  }

  /* ------------------------------------------------------------------ info */
  function infoDialog(info) {
    const i = typeof info === 'function' ? info() : info;
    const body = document.createElement('div');
    body.innerHTML = `<div class="info-pane"><h3>What is this screen for?</h3><p>${esc(i.what || 'Not written yet.').replace(/\n/g, '<br>')}</p>
      <h3>How do I check it is right?</h3><p>${esc(i.verify || 'Not written yet.').replace(/\n/g, '<br>')}</p></div>`;
    const d = ui.dialog({ title: 'About this screen', body });
    d.classList.add('dlg-sm');
  }

  /* ------------------------------------------------------------------ the bar */
  function attach(o) {
    const head = $('.page-head');
    if (!head) return null;
    let actions = $('.page-actions', head);
    if (!actions) { actions = document.createElement('div'); actions.className = 'page-actions'; head.appendChild(actions); }
    const bar = document.createElement('div');
    bar.className = 'tools-bar';
    const btn = (id, ic, text, title) => `<button type="button" class="btn btn-ghost btn-sm" data-tool="${id}" title="${esc(title)}">${icon(ic)}<span>${text}</span></button>`;
    bar.innerHTML = [
      o.info ? btn('info', 'info', 'Info', 'What this screen is for and how to check it') : '',
      o.history ? btn('history', 'clock', 'History', 'Who changed this record, when, and what changed') : '',
      o.versions ? btn('versions', 'layers', 'Versions', 'Compare published versions of this form') : '',
      o.exportCsv || o.importCsv ? `<span class="tools-excel">${btn('excel', 'sheet', 'Excel', 'Download to Excel or upload from Excel')}<span class="tools-menu" hidden>
        ${o.exportCsv ? '<button type="button" data-tool="export">Download to Excel (CSV)</button>' : ''}${o.importCsv ? '<button type="button" data-tool="import">Upload from Excel (CSV)…</button>' : ''}</span></span>` : ''
    ].join('');
    const close = $('.head-close', actions);
    actions.insertBefore(bar, close || null);
    const menu = $('.tools-menu', bar);
    const api_ = {
      /** Kept for screens that call it after opening a record; History works out the record when clicked. */
      refresh() {}
    };
    bar.addEventListener('click', async (e) => {
      const b = e.target.closest('[data-tool]'); if (!b) return;
      const t = b.dataset.tool;
      if (t === 'excel') { menu.hidden = !menu.hidden; return; }
      if (menu) menu.hidden = true;
      if (t === 'info') infoDialog(o.info);
      if (t === 'history') { const h = o.history(); if (h) historyDialog(h); else ui.toast('Open a record first'); }
      if (t === 'versions') versionsDialog(o.versions);
      if (t === 'export') {
        try { const x = await o.exportCsv(); csv.download(x.fileName, x.columns, x.rows); ui.toast(`${x.rows.length} row(s) downloaded`); }
        catch (ex) { ui.toast(ex.message, 'error'); }
      }
      if (t === 'import') importDialog(o.importCsv);
    });
    document.addEventListener('click', (e) => { if (menu && !bar.contains(e.target)) menu.hidden = true; });
    api_.refresh();
    return api_;
  }

  H.tools = { attach, csv, diff, compareDefs, historyDialog };
})();
