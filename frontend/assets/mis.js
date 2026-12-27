/*
 * Census and revenue dashboards (change 099): shared pieces.
 *   HMIS.mis.rangeBar(el, onChange)        preset buttons and from / to dates; onChange({ from, to, label })
 *   HMIS.mis.kpis(el, items)               small figure tiles: { label, value, sub, tip, tone }
 *   HMIS.mis.panel(el, { title, sub, chart, table, file })   a card with a chart (HMIS.dash visuals) and / or a table with CSV download
 *   HMIS.mis.money(n), .count(n), .pct(n), .change(now, before)
 */
(function () {
  'use strict';
  const H = window.HMIS;
  const { esc } = H;
  const D = () => H.dash;

  const money = (n) => (n == null ? '—' : '₹ ' + Number(n).toLocaleString('en-IN', { maximumFractionDigits: 0 }));
  const count = (n) => (n == null ? '—' : Number(n).toLocaleString('en-IN'));
  const pct = (n) => (n == null ? '—' : Number(n).toLocaleString('en-IN', { maximumFractionDigits: 1 }) + '%');
  const short = (n) => (n == null ? '—' : '₹ ' + D().compact(Number(n)));
  /** "+12% on the period before" or "" when there is nothing to compare with. */
  function change(now, before) {
    if (!before) return now ? 'nothing in the period before' : '';
    const d = Math.round(((now - before) / Math.abs(before)) * 1000) / 10;
    return `${d > 0 ? '+' : d < 0 ? '−' : ''}${Math.abs(d).toLocaleString('en-IN')}% on the period before`;
  }

  const KEY = 'hmis.mis.range';
  function rangeBar(el, onChange) {
    const presets = D().PRESETS.filter((p) => ['today', 'yesterday', 'last7', 'mtd', 'lastMonth', 'last3m'].includes(p[0]));
    let cur = H.store.get(KEY, null);
    if (!cur || !cur.from) cur = D().rangeDates('today');
    else if (cur.key) cur = D().rangeDates(cur.key);
    el.innerHTML = `<div class="mis-range">${presets.map((p) => `<button type="button" class="chip" data-k="${p[0]}">${esc(p[1])}</button>`).join('')}
      <label class="visually-hidden" for="mis-from">From</label><input type="date" id="mis-from">
      <span class="muted">to</span><label class="visually-hidden" for="mis-to">To</label><input type="date" id="mis-to"></div>`;
    const from = el.querySelector('#mis-from'), to = el.querySelector('#mis-to');
    const sync = () => {
      from.value = cur.from; to.value = cur.to;
      el.querySelectorAll('[data-k]').forEach((b) => b.setAttribute('aria-pressed', String(b.dataset.k === cur.key)));
    };
    const fire = () => { H.store.set(KEY, cur); sync(); onChange(cur); };
    el.addEventListener('click', (e) => { const b = e.target.closest('[data-k]'); if (b) { cur = D().rangeDates(b.dataset.k); fire(); } });
    const typed = () => {
      if (!from.value || !to.value) return;
      if (from.value > to.value) { H.ui.toast('The start date is after the end date', 'error'); sync(); return; }
      cur = { key: null, from: from.value, to: to.value, label: from.value === to.value ? H.fmtDate(from.value) : `${H.fmtDate(from.value)} – ${H.fmtDate(to.value)}` }; fire();
    };
    from.addEventListener('change', typed); to.addEventListener('change', typed);
    sync();
    return cur;
  }

  function kpis(el, items) {
    el.innerHTML = items.map((k) => `<div class="mis-kpi ${k.tone || ''}" title="${esc(k.tip || '')}" tabindex="0"><span class="l">${esc(k.label)}</span><b>${esc(k.value)}</b>${k.sub ? `<span class="s">${esc(k.sub)}</span>` : ''}</div>`).join('');
  }

  /** columns: [{ key, label, type: 'text' | 'number' | 'money' | 'pct' | 'date', total: true }] */
  function cellText(c, v) {
    if (c.type === 'money') return money(v);
    if (c.type === 'number') return count(v);
    if (c.type === 'pct') return pct(v);
    if (c.type === 'date') return v ? H.fmtDate(v) : '';
    return v == null ? '' : String(v);
  }
  function panel(el, o) {
    const rows = o.rows || [];
    const cols = o.columns || [];
    const totals = cols.some((c) => c.total) && rows.length > 1;
    el.innerHTML = `<div class="mis-panel-h"><h3>${esc(o.title)}</h3>${o.sub ? `<span class="sub">${esc(o.sub)}</span>` : ''}
        ${o.table !== false && rows.length ? '<button type="button" class="btn btn-sm btn-ghost" data-csv title="Download as a CSV file for Excel">CSV</button>' : ''}</div>
      ${o.chart && rows.length ? '<div class="mis-chart dash-body"></div>' : ''}
      ${o.table !== false ? (rows.length ? `<div class="mis-tbl"><table class="data"><thead><tr>${cols.map((c) => `<th class="${c.type && c.type !== 'text' && c.type !== 'date' ? 'num' : ''}">${esc(c.label)}</th>`).join('')}</tr></thead>
        <tbody>${rows.map((r) => `<tr>${cols.map((c) => `<td class="${c.type && c.type !== 'text' && c.type !== 'date' ? 'num' : ''}">${esc(cellText(c, r[c.key]))}</td>`).join('')}</tr>`).join('')}</tbody>
        ${totals ? `<tfoot><tr>${cols.map((c, i) => `<td class="${c.total ? 'num' : ''}">${c.total ? esc(cellText(c, rows.reduce((a, r) => a + (Number(r[c.key]) || 0), 0))) : i === 0 ? 'Total' : ''}</td>`).join('')}</tr></tfoot>` : ''}</table></div>`
        : `<div class="mis-none">${esc(o.empty || 'Nothing for these dates')}</div>`) : ''}`;
    if (o.chart && rows.length) {
      const ch = o.chart, ccols = [ch.label, ...ch.values].map((k) => { const c = cols.find((x) => x.key === k) || { key: k, label: k, type: 'number' };
        return { key: c.key, label: c.label, type: c.type === 'money' ? 'money' : c.type === 'date' ? 'date' : c.type === 'text' ? 'text' : 'number' }; });
      const res = { columns: ccols, rows: rows.map((r) => ccols.map((c) => r[c.key])) };
      const box = el.querySelector('.mis-chart');
      const draw = () => D().drawTile(box, { visual: ch.visual || 'column', label: ch.label, values: ch.values, title: o.title, top: ch.top || 60, other: ch.other }, res, {});
      draw();
      if (!el._ro) { el._ro = new ResizeObserver(H.debounce(() => { if (el.querySelector('.mis-chart')) draw(); }, 150)); el._ro.observe(el); }
    }
    const b = el.querySelector('[data-csv]');
    if (b) b.addEventListener('click', () => H.tools.csv.download((o.file || o.title).replace(/[^\w-]+/g, '-').toLowerCase() + '.csv', cols.map((c) => ({ key: c.label, get: (r) => r[c.key] })), rows));
  }

  const css = document.createElement('style');
  css.textContent = `
    .mis-range { display: flex; gap: 6px; align-items: center; flex-wrap: wrap; }
    .mis-range input[type=date] { width: 140px; }
    .mis-kpis { display: grid; grid-template-columns: repeat(5, minmax(0, 1fr)); gap: 8px; margin-bottom: 10px; }
    .mis-kpi { background: var(--surface); border: 1px solid var(--line); border-radius: var(--r-md); padding: 6px 10px; min-width: 0; display: flex; flex-direction: column; cursor: default; }
    .mis-kpi .l { font-size: var(--fs-xs); color: var(--ink-2); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
    .mis-kpi b { font-size: 19px; font-weight: 600; line-height: 1.25; font-variant-numeric: tabular-nums; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
    .mis-kpi .s { font-size: 11px; color: var(--ink-3); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
    .mis-kpi.warn b { color: var(--warn-ink, #8a5a00); } .mis-kpi.bad b { color: var(--danger, #b42318); }
    .mis-grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 10px; }
    .mis-grid .wide { grid-column: 1 / -1; }
    .mis-panel { background: var(--surface); border: 1px solid var(--line); border-radius: var(--r-lg); padding: 8px 12px 10px; min-width: 0; display: flex; flex-direction: column; }
    .mis-panel-h { display: flex; align-items: center; gap: 8px; margin-bottom: 6px; }
    .mis-panel-h h3 { margin: 0; font-size: 13.5px; font-weight: 600; flex: 1; }
    .mis-panel-h .sub { font-size: var(--fs-xs); color: var(--ink-3); }
    .mis-chart { height: 220px; margin-bottom: 6px; }
    .mis-tbl { overflow: auto; max-height: 340px; }
    .mis-tbl table td.num, .mis-tbl table th.num { text-align: right; font-variant-numeric: tabular-nums; white-space: nowrap; }
    .mis-tbl tfoot td { font-weight: 600; border-top: 2px solid var(--line-strong); }
    .mis-none { color: var(--ink-3); font-size: var(--fs-sm); padding: 14px 0; text-align: center; }
    .mis-note { color: var(--ink-3); font-size: var(--fs-xs); margin: 8px 0 0; }
    @media (max-width: 1100px) { .mis-kpis { grid-template-columns: repeat(3, minmax(0, 1fr)); } .mis-grid { grid-template-columns: 1fr; } }`;
  document.head.appendChild(css);

  H.mis = { rangeBar, kpis, panel, money, count, pct, short, change };
})();
