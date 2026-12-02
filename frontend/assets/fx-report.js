/*
 * Studio reports: drawing a report result (shared by the report screen and the designer preview).
 *   HMIS.report.fmt(col, value)                 a value as people read it (money, dates, month, weekday …)
 *   HMIS.report.tableHtml(result, opts)         list (with group headings and subtotals) or pivot table
 *   HMIS.report.wire(host, result, opts)        collapse / expand groups, drill-down clicks
 *   HMIS.report.flatten(result)                 { headers, rows } for Excel, with group and subtotal lines
 *   HMIS.report.drillUrl(result, target, vals, range)   report.html link that opens the drill report
 *   HMIS.report.picker(host, opts)              searchable pick list (one or many), values loaded on demand
 * Result shape: Framework/ReportModels.cs ReportResult (kind table|pivot, groups, groupDetail, pivotCol, drill).
 */
(function () {
  'use strict';
  const H = window.HMIS;
  const esc = H.esc;
  const WD = ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday'];
  const MON = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
  const isNum = (c) => c && (c.type === 'money' || c.type === 'number');
  const pad = (n) => String(n).padStart(2, '0');

  function fmt(c, v) {
    if (v == null || v === '') return '';
    switch (c.type) {
      case 'money': return Number(v).toLocaleString('en-IN', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
      case 'number': return Number(v).toLocaleString('en-IN', { maximumFractionDigits: c.agg === 'avg' ? 2 : 4 });
      case 'date': return H.fmtDate(String(v).slice(0, 10));
      case 'datetime': return H.fmtDate(String(v).slice(0, 10)) + (String(v).length > 10 ? ' ' + String(v).slice(11, 16) : '');
      case 'month': { const s = String(v); return MON[Number(s.slice(5, 7)) - 1] + ' ' + s.slice(0, 4); }
      case 'year': return String(v);
      case 'weekday': return WD[Number(v) - 1] || String(v);
      case 'hour': return pad(v) + ':00–' + pad((Number(v) + 1) % 24) + ':00';
      default: return String(v);
    }
  }
  const blank = (c, v) => (v == null || v === '' ? '(blank)' : fmt(c, v));

  /** Same rules as the server's Aggregate: sum, avg, count, min, max over non-empty values. */
  function aggregate(mode, values) {
    if (!mode) return null;
    const list = values.filter((v) => v != null && v !== '');
    const cmp = (a, b) => (typeof a === 'number' && typeof b === 'number' ? a - b : String(a).localeCompare(String(b)));
    switch (mode) {
      case 'count': return list.length;
      case 'sum': return Math.round(list.reduce((a, v) => a + Number(v), 0) * 10000) / 10000;
      case 'avg': return list.length ? Math.round(list.reduce((a, v) => a + Number(v), 0) / list.length * 10000) / 10000 : null;
      case 'min': return list.length ? list.slice().sort(cmp)[0] : null;
      case 'max': return list.length ? list.slice().sort(cmp)[list.length - 1] : null;
      default: return null;
    }
  }

  /** Consecutive runs of rows with the same value in column i (the server sorts by the group columns). */
  function runs(rows, i) {
    const out = [];
    rows.forEach((r) => { const last = out[out.length - 1]; if (last && last.value === r[i]) last.rows.push(r); else out.push({ value: r[i], rows: [r] }); });
    return out;
  }

  /* ------------------------------------------------------------------ drawing */
  const td = (c, v, extra) => `<td class="${isNum(c) ? 'n' : ''}${extra ? ' ' + extra : ''}">${esc(fmt(c, v))}</td>`;
  const th = (c, extra) => `<th class="${isNum(c) ? 'n' : ''}"${extra || ''}>${esc(c.label)}</th>`;

  function tableHtml(r, o) {
    o = o || {};
    if (r.kind === 'pivot') return pivotHtml(r, o);
    const ng = r.groups || 0, gcols = r.columns.slice(0, ng), cols = r.columns.slice(ng);
    const drill = !!(r.drill && o.drill !== false);
    const rowIndex = new Map(r.rows.map((row, i) => [row, i]));
    const lead = !r.groupDetail && ng;   // the one-line-per-group layout has its own first column
    const tAt = lead ? -1 : cols.findIndex((c, j) => r.totals && r.totals[ng + j] == null);
    const total = r.totals ? `<tfoot><tr>${lead ? '<td>Total</td>' : ''}${cols.map((c, j) => {
      const t = r.totals[ng + j];
      if (j === tAt) return '<td>Total</td>';
      if (!lead && tAt < 0 && j === 0) return `<td class="${isNum(c) ? 'n' : ''}"><span style="float:left">Total</span>${esc(fmt(c, t))}</td>`;
      return td(c, t);
    }).join('')}</tr></tfoot>` : '';
    if (!r.rows.length) return '';
    const plain = (row, path) => `<tr class="rr${drill ? ' dr' : ''}" data-r="${rowIndex.get(row)}"${path ? ` data-p="${path}"` : ''}>${cols.map((c, j) => td(c, row[ng + j])).join('')}</tr>`;
    if (!ng) return `<table class="data rpt"><thead><tr>${cols.map((c) => th(c)).join('')}</tr></thead><tbody>${r.rows.map((x) => plain(x, '')).join('')}</tbody>${total}</table>`;

    let html = '';
    let gid = 0;
    const walk = (rows, level, anc, vals) => {
      runs(rows, level).forEach((run) => {
        const id = 'g' + (gid++);
        const path = anc.join(' ');
        const subs = cols.map((c, j) => aggregate(c.total, run.rows.map((x) => x[ng + j])));
        const gv = vals.concat([run.value]);
        const label = `${esc(gcols[level].label)}: <b>${esc(blank(gcols[level], run.value))}</b>`;
        const count = `<span class="rg-n">${run.rows.length.toLocaleString('en-IN')} row${run.rows.length === 1 ? '' : 's'}</span>`;
        const dattr = drill ? ` data-gv="${esc(JSON.stringify(gv))}"` : '';
        if (r.groupDetail) {
          html += `<tr class="rg rg${level}${drill ? ' dr' : ''}" data-g="${id}"${path ? ` data-p="${path}"` : ''}${dattr}><td colspan="${cols.length}">${o.print ? '' : '<button type="button" class="rg-t" aria-label="Show or hide">▾</button>'}${label} ${count}</td></tr>`;
          if (level + 1 < ng) walk(run.rows, level + 1, anc.concat(id), gv);
          else run.rows.forEach((x) => { html += plain(x, anc.concat(id).join(' ')); });
          if (subs.some((s) => s != null)) {
            // The label goes in the first column without a subtotal; if every column has one, in front of the first value.
            const at = subs.findIndex((v) => v == null);
            const lbl = `Subtotal ${esc(blank(gcols[level], run.value))}`;
            html += `<tr class="rs rs${level}"${path ? ` data-p="${path}"` : ''} data-s="${id}">${cols.map((c, j) => (j === at ? `<td class="rs-l">${lbl}</td>`
              : at < 0 && j === 0 ? `<td class="${isNum(c) ? 'n' : ''}"><span class="rs-l" style="float:left">${lbl}</span>${esc(fmt(c, subs[j]))}</td>` : td(c, subs[j]))).join('')}</tr>`;
          }
        } else {
          html += `<tr class="rgs rgs${level}${drill ? ' dr' : ''}" data-g="${id}"${path ? ` data-p="${path}"` : ''}${dattr}><td style="padding-left:${6 + level * 16}px">${level + 1 < ng && !o.print ? '<button type="button" class="rg-t" aria-label="Show or hide">▾</button>' : ''}<b>${esc(blank(gcols[level], run.value))}</b> ${count}</td>${cols.map((c, j) => td(c, subs[j])).join('')}</tr>`;
          if (level + 1 < ng) walk(run.rows, level + 1, anc.concat(id), gv);
        }
      });
    };
    walk(r.rows, 0, [], []);
    const head = !r.groupDetail ? `<th>${esc(gcols.map((g) => g.label).join(' / '))}</th>` : '';
    return `<table class="data rpt grouped"><thead><tr>${head}${cols.map((c) => th(c)).join('')}</tr></thead><tbody>${html}</tbody>${total}</table>`;
  }

  function pivotHtml(r, o) {
    if (!r.rows.length) return '';
    const drill = !!(r.drill && o.drill !== false);
    const rowCols = r.columns.filter((c) => c.role === 'row');
    const valCols = r.columns.filter((c) => c.role === 'value');
    const totCols = r.columns.filter((c) => c.role === 'total');
    const nr = rowCols.length, nv = totCols.length || new Set(valCols.map((c) => c.key)).size;
    const bands = [];
    valCols.forEach((c, i) => { if (i % nv === 0) bands.push(c.band); });
    const pc = r.pivotCol;
    let head;
    if (nv === 1) {
      head = `<tr>${rowCols.map((c) => th(c)).join('')}${bands.map((b) => `<th class="n">${esc(blank(pc, b))}</th>`).join('')}${totCols.map((c) => th(c, ' style="font-weight:700"')).join('')}</tr>`;
    } else {
      head = `<tr>${rowCols.map((c) => th(c, ' rowspan="2"')).join('')}${bands.map((b) => `<th class="n pb" colspan="${nv}">${esc(blank(pc, b))}</th>`).join('')}${totCols.length ? `<th class="n pb" colspan="${nv}">Total</th>` : ''}</tr>
        <tr>${valCols.concat(totCols).map((c) => `<th class="n">${esc(c.role === 'total' ? c.label.replace(/^Total · /, '') : c.label)}</th>`).join('')}</tr>`;
    }
    const body = r.rows.map((row, i) => `<tr data-r="${i}">${rowCols.map((c, j) => `<td class="${j === 0 && drill ? 'dr' : ''}">${esc(blank(c, row[j]))}</td>`).join('')}${
      valCols.map((c, j) => `<td class="n${drill && row[nr + j] != null ? ' dr' : ''}" data-b="${Math.floor(j / nv)}">${esc(fmt(c, row[nr + j]))}</td>`).join('')}${
      totCols.map((c, j) => `<td class="n pt">${esc(fmt(c, row[nr + valCols.length + j]))}</td>`).join('')}</tr>`).join('');
    const foot = r.totals ? `<tfoot><tr>${rowCols.map((c, j) => `<td>${j === 0 ? 'Total' : ''}</td>`).join('')}${valCols.concat(totCols).map((c, j) => td(c, r.totals[nr + j])).join('')}</tr></tfoot>` : '';
    return `<table class="data rpt pivot"><thead>${head}</thead><tbody>${body}</tbody>${foot}</table>`;
  }

  /** Collapse and expand groups; drill-down clicks. onDrill(values) gets [{ key, bucket, type, value }]. */
  function wire(host, r, o) {
    o = o || {};
    host.addEventListener('click', (e) => {
      const t = e.target.closest('.rg-t');
      if (t) {
        const tr = t.closest('tr'); const id = tr.dataset.g; const closing = !tr.classList.contains('closed');
        tr.classList.toggle('closed', closing);
        host.querySelectorAll(`tr[data-p~="${id}"]`).forEach((x) => {
          if (closing) x.hidden = true;
          else { // show unless an inner group is still closed
            const anc = (x.dataset.p || '').split(' ').filter(Boolean);
            x.hidden = anc.some((a) => a !== id && host.querySelector(`tr[data-g="${a}"].closed`));
          }
        });
        return;
      }
      if (!r.drill || !o.onDrill) return;
      const cell = e.target.closest('td'); const tr = e.target.closest('tr');
      if (!tr || !cell || !(tr.classList.contains('dr') || cell.classList.contains('dr'))) return;
      o.onDrill(drillValues(r, tr, cell));
    });
  }
  function setAll(host, open) {
    host.querySelectorAll('tr[data-g]').forEach((x) => x.classList.toggle('closed', !open));
    host.querySelectorAll('tr[data-p]').forEach((x) => { x.hidden = !open; });
  }

  function drillValues(r, tr, cell) {
    const out = [];
    const add = (c, v) => { if (c && !c.agg && c.role !== 'value' && c.role !== 'total') out.push({ key: c.key, bucket: c.bucket || null, type: c.type, value: v }); };
    if (r.kind === 'pivot') {
      const row = r.rows[Number(tr.dataset.r)];
      r.columns.filter((c) => c.role === 'row').forEach((c, j) => add(c, row[j]));
      if (cell.dataset.b != null && r.pivotCol) {
        const nv = r.columns.filter((c) => c.role === 'total').length || 1;
        const band = r.columns.filter((c) => c.role === 'value')[Number(cell.dataset.b) * nv].band;
        add(r.pivotCol, band);
      }
      return out;
    }
    if (tr.dataset.gv) {
      JSON.parse(tr.dataset.gv).forEach((v, i) => add(r.columns[i], v));
      return out;
    }
    const row = r.rows[Number(tr.dataset.r)];
    r.columns.forEach((c, i) => add(c, row[i]));
    return out;
  }

  /** The URL that opens report `code` with these values and dates: report.html?r=…&from=…&to=…&key=value&run=1 */
  function drillUrl(code, values, range) {
    const q = new URLSearchParams({ r: code });
    let from = range && range.from, to = range && range.to;
    const clip = (f, t) => { from = from && from > f ? from : f; to = to && to < t ? to : t; };
    values.forEach((v) => {
      if (v.value == null || v.value === '') return;
      const s = String(v.value);
      if (v.bucket === 'day' || (!v.bucket && v.type === 'date')) { clip(s.slice(0, 10), s.slice(0, 10)); if (!v.bucket) q.append(v.key, s.slice(0, 10)); return; }
      if (v.bucket === 'month') { const y = Number(s.slice(0, 4)), m = Number(s.slice(5, 7)); clip(`${s.slice(0, 7)}-01`, `${s.slice(0, 7)}-${pad(new Date(y, m, 0).getDate())}`); return; }
      if (v.bucket === 'year') { clip(`${s}-01-01`, `${s}-12-31`); return; }
      if (v.bucket === 'fy') { const y = 2000 + Number(s.slice(0, 2)); clip(`${y}-04-01`, `${y + 1}-03-31`); return; }
      if (v.bucket) return;   // weekday, hour: nothing to pass
      if (v.type === 'datetime') return;
      q.append(v.key, s);
    });
    if (from) q.set('from', from); if (to) q.set('to', to);
    q.set('run', '1');
    return 'report.html?' + q.toString();
  }

  /** Rows for Excel: group columns repeated on every row, subtotal lines after each group; pivot headings as "Band · Value". */
  function flatten(r) {
    const val = (c, v) => (c.type === 'money' || c.type === 'number' ? v : fmt(c, v));
    const num = (c, v) => (typeof v === 'number' ? v : val(c, v));   // subtotals and totals stay numbers in Excel
    if (r.kind === 'pivot') {
      const nv = r.columns.filter((c) => c.role === 'total').length || new Set(r.columns.filter((c) => c.role === 'value').map((c) => c.key)).size;
      const headers = r.columns.map((c) => (c.role === 'value' ? blank(r.pivotCol, c.band) + (nv > 1 ? ' · ' + c.label : '') : c.label));
      const rows = r.rows.map((row) => row.map((v, i) => (r.columns[i].role === 'row' ? blank(r.columns[i], v) : val(r.columns[i], v))));
      if (r.totals) rows.push(r.totals.map((v, i) => (i === 0 ? 'Total' : r.columns[i].role === 'row' ? '' : val(r.columns[i], v))));
      return { headers, rows };
    }
    const ng = r.groups || 0, cols = r.columns.slice(ng);
    const headers = r.columns.map((c) => c.label);
    const rows = [];
    if (!ng) r.rows.forEach((row) => rows.push(row.map((v, i) => val(r.columns[i], v))));
    else {
      const walk = (list, level, prefix) => runs(list, level).forEach((run) => {
        const pre = prefix.concat([blank(r.columns[level], run.value)]);
        if (level + 1 < ng) walk(run.rows, level + 1, pre);
        else if (r.groupDetail) run.rows.forEach((row) => rows.push(pre.concat(cols.map((c, j) => val(c, row[ng + j])))));
        const subs = cols.map((c, j) => aggregate(c.total, run.rows.map((x) => x[ng + j])));
        if (r.groupDetail ? subs.some((s) => s != null) : true) {
          const lead = pre.map((p, i) => (i === level ? (r.groupDetail ? 'Subtotal ' + p : p) : i < level ? p : ''));
          rows.push(lead.concat(Array(ng - lead.length).fill('')).concat(cols.map((c, j) => (subs[j] == null ? '' : num(c, subs[j])))));
        }
      });
      walk(r.rows, 0, []);
    }
    if (r.totals) rows.push(r.totals.map((v, i) => (i === 0 && (v == null || i < ng) ? 'Total' : i < ng ? '' : v == null ? '' : num(r.columns[i], v))));
    return { headers, rows };
  }

  /* ------------------------------------------------------------------ pick list */
  /**
   * Searchable pick list. opts: { id, label, single, required, values: async (q) => [strings], initial: [strings], onChange(list), allowTyped }
   * Values load when the list opens and again when the person types (server search), so long lists work.
   */
  function picker(host, opts) {
    const chosen = new Set(opts.initial || []);
    host.innerHTML = `<div class="ms"><button type="button" ${opts.id ? `id="${esc(opts.id)}"` : ''} aria-haspopup="listbox" class="ms-btn"></button><div class="ms-pop" hidden>
      <input type="search" placeholder="Type to find" aria-label="Find in ${esc(opts.label || '')}"><div class="acts">${opts.single ? '' : '<button type="button" data-a="all">Select all shown</button>'}<button type="button" data-a="none">Clear</button></div><div class="list"></div></div></div>`;
    const btn = host.querySelector('.ms-btn'), pop = host.querySelector('.ms-pop'), list = host.querySelector('.list'), find = pop.querySelector('input');
    let shown = [], timer = 0, seq = 0;
    const label = () => {
      btn.textContent = !chosen.size ? (opts.required ? 'Choose…' : opts.single ? 'Any' : 'All') : chosen.size === 1 ? [...chosen][0] : `${chosen.size} chosen`;
      btn.title = [...chosen].join(', ');
    };
    const changed = () => { label(); if (opts.onChange) opts.onChange([...chosen]); };
    const draw = () => {
      const t = find.value.trim();
      const extra = opts.allowTyped !== false && t && !shown.some((x) => x.toLowerCase() === t.toLowerCase()) ? [t] : [];
      const items = [...new Set([...chosen].filter((c) => !t || c.toLowerCase().includes(t.toLowerCase())).concat(shown))];
      list.innerHTML = (extra.length ? `<label class="check typed"><input type="${opts.single ? 'radio' : 'checkbox'}" name="ms" value="${esc(t)}" ${chosen.has(t) ? 'checked' : ''}> Use “${esc(t)}”</label>` : '')
        + (items.map((c) => `<label class="check"><input type="${opts.single ? 'radio' : 'checkbox'}" name="ms" value="${esc(c)}" ${chosen.has(c) ? 'checked' : ''}> ${esc(c)}</label>`).join('')
        || (extra.length ? '' : '<span class="help">Nothing matches</span>'));
    };
    const load = async () => {
      const my = ++seq;
      list.innerHTML = '<span class="help">Loading…</span>';
      let v = [];
      try { v = await opts.values(find.value.trim()); } catch { v = []; }
      if (my !== seq) return;
      shown = (v || []).map(String);
      draw();
    };
    btn.addEventListener('click', () => { pop.hidden = !pop.hidden; if (!pop.hidden) { load(); find.focus(); } });
    find.addEventListener('input', () => { clearTimeout(timer); draw(); timer = setTimeout(load, 250); });
    find.addEventListener('keydown', (e) => { if (e.key === 'Enter') { e.preventDefault(); e.stopPropagation(); const first = list.querySelector('input'); if (first) { first.click(); } } if (e.key === 'Escape') pop.hidden = true; });
    list.addEventListener('change', (e) => {
      const v = e.target.value;
      if (opts.single) { chosen.clear(); if (e.target.checked) chosen.add(v); pop.hidden = true; }
      else if (e.target.checked) chosen.add(v); else chosen.delete(v);
      changed(); if (!opts.single) draw();
    });
    pop.querySelector('.acts').addEventListener('click', (e) => {
      const a = e.target.dataset.a; if (!a) return;
      if (a === 'all') shown.forEach((c) => chosen.add(c)); else chosen.clear();
      draw(); changed();
    });
    document.addEventListener('click', (e) => { if (!host.contains(e.target)) pop.hidden = true; });
    label();
    return { get: () => [...chosen], set: (v) => { chosen.clear(); (v || []).forEach((x) => chosen.add(x)); label(); } };
  }

  /* ------------------------------------------------------------------ styles (shared by both screens) */
  const css = `
    table.rpt td.n, table.rpt th.n { text-align: right; }
    table.rpt tfoot td { font-weight: 700; background: var(--surface-2, #f4f4f4); }
    table.rpt tr.rg td { background: var(--primary-tint, #eef4f1); font-weight: 400; border-top: 1px solid var(--line-strong, #ccc); }
    table.rpt tr.rg1 td { background: var(--surface-2, #f6f6f6); padding-left: 22px; }
    table.rpt tr.rg2 td { background: var(--surface, #fff); padding-left: 38px; }
    table.rpt .rg-n { color: var(--ink-3, #777); font-size: 11px; margin-left: 6px; }
    table.rpt tr.rs td { font-weight: 600; border-bottom: 2px solid var(--line, #ddd); background: var(--surface, #fff); }
    table.rpt tr.rs td.rs-l { color: var(--ink-2, #444); }
    table.rpt tr.rgs td { font-weight: 400; }
    table.rpt tr.rgs0 td { background: var(--primary-tint, #eef4f1); }
    table.rpt tr.rgs1 td { background: var(--surface-2, #f6f6f6); }
    table.rpt .rg-t { border: 0; background: none; cursor: pointer; width: 18px; padding: 0; color: var(--ink-2, #444); transition: transform .12s; }
    table.rpt tr.closed .rg-t { transform: rotate(-90deg); }
    table.rpt tr.dr, table.rpt td.dr { cursor: pointer; }
    table.rpt tr.dr:hover td, table.rpt td.dr:hover { background: var(--primary-tint, #eef4f1); text-decoration: underline; text-decoration-color: var(--primary, #1a6); }
    table.rpt.pivot th.pb { text-align: center; border-bottom: 1px solid var(--line, #ddd); }
    table.rpt.pivot td.pt { font-weight: 600; background: var(--surface-2, #f6f6f6); }
    .ms { position: relative; }
    .ms .ms-btn { width: 100%; text-align: left; height: 30px; border: 1px solid var(--line-strong, #bbb); border-radius: var(--r-sm, 4px); background: var(--surface, #fff); padding: 0 24px 0 8px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; cursor: pointer; position: relative; font: inherit; }
    .ms .ms-btn::after { content: '▾'; position: absolute; right: 8px; color: var(--ink-3, #777); }
    .ms .ms-pop { position: absolute; z-index: 30; left: 0; top: 32px; min-width: 100%; width: max-content; max-width: 360px; background: var(--surface, #fff); border: 1px solid var(--line-strong, #bbb); border-radius: var(--r-md, 6px); box-shadow: 0 8px 24px -8px rgba(0,0,0,.3); padding: 6px; }
    .ms .ms-pop input[type=search] { width: 100%; height: 28px; }
    .ms .acts { display: flex; gap: 8px; margin: 4px 0; } .ms .acts button { border: 0; background: none; color: var(--primary, #1a6); cursor: pointer; padding: 0; font-size: 12px; }
    .ms .list { max-height: 240px; overflow: auto; display: flex; flex-direction: column; gap: 1px; }
    .ms .list .check { white-space: nowrap; } .ms .list .typed { font-style: italic; }
  `;
  if (!document.getElementById('fx-report-css')) { const st = document.createElement('style'); st.id = 'fx-report-css'; st.textContent = css; document.head.appendChild(st); }

  H.report = { fmt, aggregate, tableHtml, wire, setAll, flatten, drillUrl, picker, isNum, css };
})();
