/*
 * Dashboards (Studio › Dashboards, change 037; free layout and data tiles: dashboards v2).
 *
 * A dashboard is a canvas of tiles. Each tile has a place and size on a 24-column grid (x, y, w, h; one row = ROW px)
 * and a visual: card, columns, stacked columns, bars, stacked bars, line, area or table.
 * A tile gets its numbers either
 *   - from a saved report (tile.report), or
 *   - straight from data (tile.data): a view, a form or a SQL query, with fields placed in wells like a chart tool:
 *       axis (categories, dates by day / month / year …), legend (splits into series), values (sum, count, average, min, max), filters.
 *
 *   HMIS.dash.normalize(def)               old dashboards (span / kind) -> canvas layout
 *   HMIS.dash.runTile(t, range, ctx)        -> report result   (ctx.code: saved dashboard; ctx.preview: designer)
 *   HMIS.dash.drawTile(el, t, res, ctx)     draws the visual to fill el
 *   HMIS.dash.place / resolve               layout helpers for the designer
 */
(function () {
  'use strict';
  const H = window.HMIS;
  const { esc } = H;

  // Categorical slots in fixed order (validated: adjacent CVD ΔE ≥ 9.1, normal-vision ≥ 19.6 on white).
  const SERIES = ['#2a78d6', '#eb6834', '#1baf7a', '#eda100', '#e87ba4', '#008300', '#6250d6', '#e34948'];
  const INK = '#0b0b0b', INK2 = '#52514e', MUTED = '#898781', GRID = '#e1e0d9', BASE = '#c3c2b7';
  const COLS = 24, ROW = 30, GAP = 10;
  const VISUALS = [
    ['card', 'Card (one number)'], ['column', 'Columns'], ['scolumn', 'Stacked columns'], ['bar', 'Bars'], ['sbar', 'Stacked bars'],
    ['line', 'Line'], ['area', 'Area'], ['table', 'Table']];
  const AGGS = [['sum', 'Sum'], ['count', 'Count'], ['avg', 'Average'], ['min', 'Minimum'], ['max', 'Maximum']];
  const BUCKETS = [['', 'Exact value'], ['day', 'Day'], ['month', 'Month'], ['year', 'Year'], ['fy', 'Financial year'], ['weekday', 'Weekday'], ['hour', 'Hour']];

  /* ---------------------------------------------------------------- dates */
  const iso = (d) => new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 10);
  const PRESETS = [
    ['today', 'Today', () => { const t = new Date(); return [t, t]; }],
    ['yesterday', 'Yesterday', () => { const t = new Date(); t.setDate(t.getDate() - 1); return [t, t]; }],
    ['last7', 'Last 7 days', () => { const t = new Date(), f = new Date(); f.setDate(f.getDate() - 6); return [f, t]; }],
    ['last30', 'Last 30 days', () => { const t = new Date(), f = new Date(); f.setDate(f.getDate() - 29); return [f, t]; }],
    ['mtd', 'This month', () => { const t = new Date(); return [new Date(t.getFullYear(), t.getMonth(), 1), t]; }],
    ['lastMonth', 'Last month', () => { const t = new Date(); return [new Date(t.getFullYear(), t.getMonth() - 1, 1), new Date(t.getFullYear(), t.getMonth(), 0)]; }],
    ['last3m', 'Last 3 months', () => { const t = new Date(); return [new Date(t.getFullYear(), t.getMonth() - 2, 1), t]; }],
    ['last6m', 'Last 6 months', () => { const t = new Date(); return [new Date(t.getFullYear(), t.getMonth() - 5, 1), t]; }],
    ['last12m', 'Last 12 months', () => { const t = new Date(); return [new Date(t.getFullYear(), t.getMonth() - 11, 1), t]; }],
    ['ytd', 'This financial year', () => { const t = new Date(); const y = t.getMonth() >= 3 ? t.getFullYear() : t.getFullYear() - 1; return [new Date(y, 3, 1), t]; }],
    ['lastYear', 'Last financial year', () => { const t = new Date(); const y = (t.getMonth() >= 3 ? t.getFullYear() : t.getFullYear() - 1) - 1; return [new Date(y, 3, 1), new Date(y + 1, 2, 31)]; }]
  ];
  const presetName = (k) => (PRESETS.find((p) => p[0] === k) || [0, k])[1];
  function rangeDates(key) { const p = PRESETS.find((x) => x[0] === key) || PRESETS[0]; const [f, t] = p[2](); return { key: p[0], from: iso(f), to: iso(t), label: p[1] }; }

  /* ---------------------------------------------------------------- numbers and labels */
  const num = (v) => { if (v == null || v === '') return null; const n = typeof v === 'number' ? v : Number(String(v).replace(/[,₹\s]/g, '')); return isNaN(n) ? null : n; };
  const trim = (x) => (x >= 100 ? x.toFixed(0) : x >= 10 ? x.toFixed(1).replace(/\.0$/, '') : x.toFixed(2).replace(/\.?0+$/, ''));
  function compact(n) {
    const a = Math.abs(n), s = n < 0 ? '-' : '';
    if (a >= 1e7) return s + trim(a / 1e7) + ' Cr';
    if (a >= 1e5) return s + trim(a / 1e5) + ' L';
    if (a >= 1e4) return s + trim(a / 1e3) + 'K';
    return n.toLocaleString('en-IN', { maximumFractionDigits: a < 10 && a % 1 ? 1 : 0 });
  }
  function full(n, type) {
    if (n == null) return '';
    return (type === 'money' ? '₹ ' : '') + n.toLocaleString('en-IN', { maximumFractionDigits: 2 });
  }
  const figure = (n, type) => (n == null ? '—' : (type === 'money' ? '₹ ' : '') + compact(n));
  function ticks(min, max, count) {
    const lo = Math.min(0, min), hi = max <= lo ? lo + 1 : max;
    const raw = (hi - lo) / (count || 4), mag = Math.pow(10, Math.floor(Math.log10(raw)));
    const step = [1, 2, 2.5, 5, 10].map((m) => m * mag).find((s) => s >= raw) || raw;
    const out = []; for (let v = Math.floor(lo / step) * step; v <= hi + step * 0.999; v += step) out.push(Math.round(v * 1e6) / 1e6);
    return out;
  }
  const MON = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
  const WEEK = ['', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat', 'Sun'];
  /** Labels as people say them: months "Dec 2025", days "23 Nov", weekdays "Mon". */
  function labelText(v, col) {
    if (v == null || v === '') return '(blank)';
    const b = col && col.bucket, t = col && col.type;
    if (b === 'weekday' || t === 'weekday') return WEEK[Number(v)] || String(v);
    if (b === 'hour' || t === 'hour') return String(v).padStart(2, '0') + ':00';
    const m = /^(\d{4})-(\d{2})-(\d{2})/.exec(String(v));
    if (!m || !(t === 'date' || t === 'datetime' || t === 'month' || b === 'day' || b === 'month')) return String(v);
    if (b === 'month' || t === 'month') return MON[Number(m[2]) - 1] + ' ' + m[1];
    return Number(m[3]) + ' ' + MON[Number(m[2]) - 1] + (m[1] !== String(new Date().getFullYear()) ? ' ' + m[1].slice(2) : '');
  }
  const short = (t, n) => (t.length > n ? t.slice(0, Math.max(1, n - 1)) + '…' : t);
  const isNum = (c) => c && (c.type === 'number' || c.type === 'money');

  /* ---------------------------------------------------------------- layout */
  const uid = () => 't' + Math.random().toString(36).slice(2, 9);
  const overlap = (a, b) => a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + b.h && b.y < a.y + a.h;
  /** First free place for a w×h tile, scanning rows top to bottom. */
  function place(tiles, w, h) {
    for (let y = 0; ; y++) for (let x = 0; x + w <= COLS; x++) {
      const r = { x, y, w, h };
      if (!tiles.some((t) => overlap(r, t))) return r;
    }
  }
  /** After `moved` changes, tiles it now covers move down (and so on), so nothing overlaps. */
  function resolve(tiles, moved) {
    const queue = [moved];
    let guard = 0;
    while (queue.length && guard++ < 500) {
      const m = queue.shift();
      tiles.forEach((t) => { if (t !== m && overlap(t, m)) { t.y = m.y + m.h; queue.push(t); } });
    }
  }
  const DEF_SIZE = { card: [6, 4], table: [12, 9], bar: [12, 9] };
  /** Fills in ids and places; old dashboards (12-column span, kind) are moved onto the canvas in reading order. */
  function normalize(def) {
    def.tiles = def.tiles || [];
    const KIND = { number: 'card', bar: 'column', hbar: 'bar', line: 'line', table: 'table' };
    const H_ = { S: 7, M: 9, L: 12 };
    const placed = [];
    def.tiles.forEach((t) => {
      if (!t.id) t.id = uid();
      if (!t.visual) t.visual = KIND[t.kind] || 'column';
      if (t.x == null || t.y == null || !t.w || !t.h) {
        const w = Math.min(COLS, (Number(t.span) || 4) * 2), h = t.visual === 'card' ? 4 : (H_[t.height] || 9);
        Object.assign(t, place(placed, w, h));
      }
      placed.push(t);
    });
    return def;
  }
  const sizeFor = (visual) => DEF_SIZE[visual] || [12, 9];

  /* ---------------------------------------------------------------- data */
  /** The field wells as a report design (same as the server's), used for the designer's preview in offline test mode. */
  function toReport(t) {
    const d = t.data || {}, vals = (d.values || []).filter((v) => v.key);
    const def = { source: d.source, filters: d.filters || [], totals: false, columns: [] };
    if (d.axis && d.axis.key && d.legend && d.legend.key) {
      const v = vals[0] || { key: '*', agg: 'count' };
      def.pivot = { rows: [{ key: d.axis.key, bucket: d.axis.bucket || null }], column: { key: d.legend.key, bucket: d.legend.bucket || null },
        values: [{ key: v.key, agg: v.key === '*' ? 'count' : v.agg || 'sum', label: v.label || null }], totals: false };
      return def;
    }
    if (d.axis && d.axis.key) def.columns.push({ key: d.axis.key, bucket: d.axis.bucket || null });
    vals.forEach((v) => def.columns.push({ key: v.key === '*' ? (d.axis && d.axis.key) || d.countKey : v.key, agg: v.key === '*' ? 'count' : v.agg || 'sum', label: v.label || (v.key === '*' ? 'Number of rows' : null), total: 'none' }));
    return def;
  }
  function params(t) {
    const p = {};
    Object.entries(t.params || {}).forEach(([k, v]) => { if (v !== '' && v != null) p[k] = String(v).split('|'); });
    return p;
  }
  /** ctx: { code } for a saved dashboard (the server reads the tile itself), { preview: true } in the designer. */
  async function runTile(t, range, ctx) {
    const r = t.range ? rangeDates(t.range) : range, c = ctx || {};
    const body = { from: r.from, to: r.to, params: params(t) };
    if (!t.data) {
      if (!t.report) throw new Error('Choose a report or the data for this tile');
      return H.api.post('/api/fx/reports/run?code=' + encodeURIComponent(t.report), Object.assign(body, { limit: 5000 }));
    }
    if (H.config.offline) return H.api.post('/api/fx/reports/preview', Object.assign(body, { definition: toReport(t) }));
    if (c.preview || !c.code) return H.api.post('/api/fx/dashboards/tile-preview', Object.assign(body, { tile: t }));
    return H.api.post('/api/fx/dashboards/tile?code=' + encodeURIComponent(c.code) + '&tile=' + encodeURIComponent(t.id), body);
  }

  /**
   * A result as { rows: [{ label, key, values[] }], series: [{ label, type }], axis } — the first column is the axis,
   * pivot value columns (or summary value columns) are the series. Report tiles may pick their columns (t.label, t.values).
   */
  function shape(t, res) {
    const cols = res.columns || [];
    let li = 0, vi;
    if (res.kind === 'pivot') {
      li = cols.findIndex((c) => c.role === 'row'); if (li < 0) li = 0;
      vi = cols.map((c, i) => (c.role === 'value' ? i : -1)).filter((i) => i >= 0);
    } else if (t.data) {
      const hasAxis = !!(t.data.axis && t.data.axis.key);
      li = hasAxis ? 0 : -1;
      vi = cols.map((c, i) => i).filter((i) => i !== li);
    } else {
      const idx = (k) => cols.findIndex((c) => c.key === k);
      li = idx(t.label) >= 0 ? idx(t.label) : 0;
      vi = (t.values || []).map(idx).filter((i) => i >= 0);
      if (!vi.length) vi = cols.map((c, i) => (i !== li && isNum(c) ? i : -1)).filter((i) => i >= 0).slice(0, 1);
    }
    const series = vi.map((i) => ({ label: cols[i].band != null ? labelText(cols[i].band, res.pivotCol) : cols[i].label, type: cols[i].type }));
    let rows = (res.rows || []).map((r) => ({ label: li >= 0 ? labelText(r[li], cols[li]) : '', key: li >= 0 && r[li] != null ? String(r[li]) : '', values: vi.map((i) => num(r[i])) }));
    if (t.sort === 'desc') rows.sort((a, b) => sum(b) - sum(a));
    if (t.sort === 'asc') rows.sort((a, b) => sum(a) - sum(b));
    if (t.sort === 'label') rows.sort((a, b) => a.label.localeCompare(b.label, undefined, { numeric: true }));
    const top = Number(t.top) || (['line', 'area'].includes(t.visual) ? 60 : 12);
    if (rows.length > top && !['line', 'area', 'table'].includes(t.visual) && t.other !== false) {
      const rest = rows.slice(top - 1);
      rows = rows.slice(0, top - 1).concat([{ label: `Other (${rest.length})`, key: '', other: true, values: series.map((_, i) => rest.reduce((a, r) => a + (r.values[i] || 0), 0)) }]);
    } else rows = rows.slice(0, top);
    // A legend can make many series: keep the 8 biggest, fold the rest into "Other".
    if (series.length > 8) {
      const tot = series.map((_, i) => rows.reduce((a, r) => a + (r.values[i] || 0), 0));
      const keep = tot.map((v, i) => [v, i]).sort((a, b) => b[0] - a[0]).slice(0, 7).map((x) => x[1]).sort((a, b) => a - b);
      const restIdx = series.map((_, i) => i).filter((i) => !keep.includes(i));
      rows.forEach((r) => { r.values = keep.map((i) => r.values[i]).concat([restIdx.reduce((a, i) => a + (r.values[i] || 0), 0)]); });
      return { rows, series: keep.map((i) => series[i]).concat([{ label: `Other (${restIdx.length})`, type: series[0].type }]), axis: cols[li] };
    }
    return { rows, series, axis: li >= 0 ? cols[li] : null };
  }
  const sum = (r) => r.values.reduce((a, v) => a + (v || 0), 0);

  /* ---------------------------------------------------------------- tooltip */
  let tip = null;
  function showTip(e, html) {
    if (!tip) { tip = document.createElement('div'); tip.className = 'dash-tip'; tip.setAttribute('role', 'tooltip'); document.body.appendChild(tip); }
    tip.innerHTML = html; tip.hidden = false;
    const r = tip.getBoundingClientRect(), x = Math.min(window.innerWidth - r.width - 8, e.clientX + 14), y = Math.max(8, e.clientY - r.height - 10);
    tip.style.left = x + 'px'; tip.style.top = y + 'px';
  }
  const hideTip = () => { if (tip) tip.hidden = true; };
  const color = (i, s) => (s.series[i] && /^Other \(/.test(s.series[i].label) ? MUTED : SERIES[i % SERIES.length]);
  const swatch = (c) => `<span class="dash-sw" style="background:${c}"></span>`;
  const tipHtml = (row, s) => `<div class="dash-tip-h">${esc(row.label)}</div>` + s.series.map((se, i) => row.values[i] == null ? '' :
    `<div class="dash-tip-r">${s.series.length > 1 ? swatch(color(i, s)) : ''}<span>${esc(se.label)}</span><b>${esc(full(row.values[i], se.type))}</b></div>`).join('') +
    (s.series.length > 1 ? `<div class="dash-tip-r dash-tip-t"><span>Total</span><b>${esc(full(sum(row), s.series[0].type))}</b></div>` : '');
  function legend(s) {
    if (s.series.length < 2) return '';
    return `<div class="dash-legend">${s.series.map((se, i) => `<span>${swatch(color(i, s))}${esc(se.label)}</span>`).join('')}</div>`;
  }

  /* ---------------------------------------------------------------- marks */
  // A bar with 4 px rounding on its data end only, anchored to the baseline.
  function vbar(x, y0, y1, w, round) {
    const top = Math.min(y0, y1), h = Math.abs(y0 - y1), r = round ? Math.min(4, w / 2, h) : 0, up = y1 <= y0;
    if (!r) return `M${x},${top}h${w}v${h}h${-w}Z`;
    return up ? `M${x},${y0}V${top + r}Q${x},${top} ${x + r},${top}H${x + w - r}Q${x + w},${top} ${x + w},${top + r}V${y0}Z`
      : `M${x},${y0}V${top + h - r}Q${x},${top + h} ${x + r},${top + h}H${x + w - r}Q${x + w},${top + h} ${x + w},${top + h - r}V${y0}Z`;
  }
  function hbar(x0, x1, y, h, round) {
    const left = Math.min(x0, x1), w = Math.abs(x1 - x0), r = round ? Math.min(4, h / 2, w) : 0, right = x1 >= x0;
    if (!r) return `M${left},${y}h${w}v${h}h${-w}Z`;
    return right ? `M${x0},${y}H${x1 - r}Q${x1},${y} ${x1},${y + r}V${y + h - r}Q${x1},${y + h} ${x1 - r},${y + h}H${x0}Z`
      : `M${x0},${y}H${left + r}Q${left},${y} ${left},${y + r}V${y + h - r}Q${left},${y + h} ${left + r},${y + h}H${x0}Z`;
  }
  /** Value range of the plot: stacked charts use the stack totals. */
  function extent(s, stacked) {
    let lo = 0, hi = 0;
    s.rows.forEach((r) => {
      if (stacked) { let p = 0, n = 0; r.values.forEach((v) => { if (v > 0) p += v; else if (v < 0) n += v; }); hi = Math.max(hi, p); lo = Math.min(lo, n); }
      else r.values.forEach((v) => { if (v != null) { hi = Math.max(hi, v); lo = Math.min(lo, v); } });
    });
    return [lo, hi];
  }

  function columnChart(W, Hh, s, stacked) {
    const padL = 46, padB = 26, padT = 10, padR = 8;
    const [mn, mx] = extent(s, stacked), tk = ticks(mn, mx, Math.max(2, Math.floor((Hh - 40) / 40))), lo = tk[0], hi = tk[tk.length - 1];
    const y = (v) => padT + (Hh - padT - padB) * (1 - (v - lo) / (hi - lo || 1));
    const band = (W - padL - padR) / Math.max(1, s.rows.length), n = stacked ? 1 : s.series.length;
    const bw = Math.min(stacked ? 40 : 24, Math.max(3, (band * 0.72 - (n - 1) * 2) / n)), groupW = n * bw + (n - 1) * 2;
    let g = tk.map((v) => `<line x1="${padL}" x2="${W - padR}" y1="${y(v)}" y2="${y(v)}" stroke="${v === 0 ? BASE : GRID}"/><text x="${padL - 6}" y="${y(v) + 3.5}" text-anchor="end" fill="${MUTED}" font-size="10.5">${esc(compact(v))}</text>`).join('');
    const every = Math.ceil(s.rows.length / Math.max(1, Math.floor((W - padL) / 54)));
    s.rows.forEach((r, i) => {
      const cx = padL + band * i + band / 2, x0 = cx - groupW / 2;
      if (stacked) {
        let pos = 0, neg = 0;
        const last = r.values.map((v, j) => (v ? j : -1)).filter((j) => j >= 0).pop();
        r.values.forEach((v, j) => {
          if (!v) return;
          const base = v > 0 ? pos : neg, end = base + v;
          if (v > 0) pos = end; else neg = end;
          // 2 px surface gap between stacked segments
          const ya = y(base) - (base !== 0 ? (v > 0 ? 1 : -1) : 0), yb = y(end) + (j !== last ? (v > 0 ? 1 : -1) : 0);
          g += `<path d="${vbar(x0, ya, yb, bw, j === last)}" fill="${color(j, s)}"/>`;
        });
      } else r.values.forEach((v, j) => { if (v != null) g += `<path d="${vbar(x0 + j * (bw + 2), y(0), y(v), bw, true)}" fill="${r.other ? MUTED : color(j, s)}"/>`; });
      if (i % every === 0) g += `<text x="${cx}" y="${Hh - padB + 14}" text-anchor="middle" fill="${INK2}" font-size="10.5">${esc(short(r.label, Math.max(5, Math.floor(band * every / 6.5))))}</text>`;
      g += `<rect class="dash-hit" data-i="${i}" x="${padL + band * i}" y="${padT}" width="${band}" height="${Hh - padT - padB}" fill="transparent"/>`;
    });
    return { svg: g };
  }

  function barChart(W, Hh, s, stacked) {
    const n = stacked ? 1 : s.series.length, rowH = Math.max(18, Math.min(34, Hh / Math.max(1, s.rows.length))), labelW = Math.min(170, Math.max(80, W * 0.32));
    const padR = stacked || n > 1 ? 16 : 56;
    const [mn, mx] = extent(s, stacked), span = (mx - mn) || 1;
    const x = (v) => labelW + (W - labelW - padR) * ((v - mn) / span);
    const bh = Math.min(18, Math.max(5, (rowH - 8 - (n - 1) * 2) / n));
    let g = `<line x1="${x(0)}" x2="${x(0)}" y1="0" y2="${s.rows.length * rowH}" stroke="${BASE}"/>`;
    s.rows.forEach((r, i) => {
      const y0 = i * rowH + (rowH - (n * bh + (n - 1) * 2)) / 2;
      g += `<text x="${labelW - 8}" y="${i * rowH + rowH / 2 + 4}" text-anchor="end" fill="${r.other ? MUTED : INK2}" font-size="11">${esc(short(r.label, Math.floor(labelW / 6.2)))}</text>`;
      if (stacked) {
        let pos = 0, neg = 0;
        const last = r.values.map((v, j) => (v ? j : -1)).filter((j) => j >= 0).pop();
        r.values.forEach((v, j) => {
          if (!v) return;
          const base = v > 0 ? pos : neg, end = base + v;
          if (v > 0) pos = end; else neg = end;
          const xa = x(base) + (base !== 0 ? (v > 0 ? 1 : -1) : 0), xb = x(end) - (j !== last ? (v > 0 ? 1 : -1) : 0);
          g += `<path d="${hbar(xa, xb, y0, bh, j === last)}" fill="${color(j, s)}"/>`;
        });
      } else r.values.forEach((v, j) => {
        if (v == null) return;
        const yy = y0 + j * (bh + 2);
        g += `<path d="${hbar(x(0), x(v), yy, bh, true)}" fill="${r.other ? MUTED : color(j, s)}"/>`;
        if (n === 1) g += `<text x="${Math.max(x(0), x(v)) + 5}" y="${yy + bh / 2 + 3.5}" fill="${INK}" font-size="10.5">${esc(compact(v))}</text>`;
      });
      g += `<rect class="dash-hit" data-i="${i}" x="0" y="${i * rowH}" width="${W}" height="${rowH}" fill="transparent"/>`;
    });
    return { svg: g, height: s.rows.length * rowH + 4 };
  }

  function lineChart(W, Hh, s, area) {
    const padL = 46, padB = 26, padT = 10, padR = s.series.length <= 4 ? 52 : 10;
    const [mn, mx] = extent(s, false), tk = ticks(mn, mx, Math.max(2, Math.floor((Hh - 40) / 40))), lo = tk[0], hi = tk[tk.length - 1];
    const y = (v) => padT + (Hh - padT - padB) * (1 - (v - lo) / (hi - lo || 1));
    const n = s.rows.length, step = (W - padL - padR) / Math.max(1, n - 1), x = (i) => (n === 1 ? padL + (W - padL - padR) / 2 : padL + step * i);
    let g = tk.map((v) => `<line x1="${padL}" x2="${W - padR}" y1="${y(v)}" y2="${y(v)}" stroke="${v === 0 ? BASE : GRID}"/><text x="${padL - 6}" y="${y(v) + 3.5}" text-anchor="end" fill="${MUTED}" font-size="10.5">${esc(compact(v))}</text>`).join('');
    const every = Math.ceil(n / Math.max(1, Math.floor((W - padL - padR) / 60)));
    s.rows.forEach((r, i) => { if ((i % every === 0 && (i === n - 1 || x(n - 1) - x(i) >= 56)) || i === n - 1) g += `<text x="${x(i)}" y="${Hh - padB + 14}" text-anchor="middle" fill="${INK2}" font-size="10.5">${esc(short(r.label, 10))}</text>`; });
    s.series.forEach((_, j) => {
      const pts = s.rows.map((r, i) => (r.values[j] == null ? null : [x(i), y(r.values[j])]));
      let d = '', pen = false;
      pts.forEach((p) => { if (!p) { pen = false; return; } d += (pen ? 'L' : 'M') + p[0].toFixed(1) + ',' + p[1].toFixed(1); pen = true; });
      const c = color(j, s);
      if (area && s.series.length === 1) {
        const ok = pts.filter(Boolean);
        if (ok.length) g += `<path d="${d}L${ok[ok.length - 1][0]},${y(Math.max(lo, 0))}L${ok[0][0]},${y(Math.max(lo, 0))}Z" fill="${c}" fill-opacity=".16"/>`;
      }
      g += `<path d="${d}" fill="none" stroke="${c}" stroke-width="2" stroke-linejoin="round" stroke-linecap="round"/>`;
      const li = pts.map((p, i) => (p ? i : -1)).filter((i) => i >= 0).pop();
      if (li != null) {
        g += `<circle cx="${pts[li][0]}" cy="${pts[li][1]}" r="4" fill="${c}" stroke="#fff" stroke-width="2"/>`;
        if (s.series.length <= 4) g += `<text x="${pts[li][0] + 8}" y="${pts[li][1] + 3.5}" fill="${INK}" font-size="10.5">${esc(compact(s.rows[li].values[j]))}</text>`;
      }
    });
    g += `<line class="dash-cross" x1="0" x2="0" y1="${padT}" y2="${Hh - padB}" stroke="${BASE}" visibility="hidden"/>`;
    g += s.series.map((_, j) => `<circle class="dash-dot" data-j="${j}" r="4" fill="${color(j, s)}" stroke="#fff" stroke-width="2" visibility="hidden"/>`).join('');
    s.rows.forEach((r, i) => { const w = Math.max(step, 8); g += `<rect class="dash-hit" data-i="${i}" x="${x(i) - w / 2}" y="${padT}" width="${w}" height="${Hh - padT - padB}" fill="transparent"/>`; });
    return { svg: g, x, y };
  }

  function tableHtml(t, res) {
    const cols = res.columns || [];
    let idx = cols.map((_, i) => i);
    if (!t.data && t.visual === 'table' && t.values && t.values.length) idx = [t.label].concat(t.values).map((k) => cols.findIndex((c) => c.key === k)).filter((i) => i >= 0);
    const head = (c) => (c.band != null ? labelText(c.band, res.pivotCol) : c.label);
    const rows = (res.rows || []).slice(0, Number(t.top) || 500);
    return `<table class="dash-tbl"><thead><tr>${idx.map((i) => `<th class="${isNum(cols[i]) ? 'n' : ''}">${esc(head(cols[i]))}</th>`).join('')}</tr></thead>
      <tbody>${rows.map((r) => `<tr>${idx.map((i) => { const c = cols[i], n = isNum(c); return `<td class="${n ? 'n' : ''}">${esc(n ? full(num(r[i]), c.type) : r[i] == null ? '' : labelText(r[i], c))}</td>`; }).join('')}</tr>`).join('')}</tbody></table>`;
  }

  /** Draws the tile's visual to fill el. ctx: { onDrill(value), tableView }. */
  function drawTile(el, t, res, ctx) {
    const c = ctx || {};
    const vis = t.visual || 'column';
    if (vis === 'card') {
      const s = shape(t, res), se = s.series[0] || { type: 'number', label: '' };
      const v = s.rows.reduce((a, r) => a + (r.values[0] || 0), 0);
      el.innerHTML = `<div class="dash-card"><button type="button" class="dash-fig" title="Open the detail">${esc(s.rows.length ? figure(v, se.type) : '—')}</button>
        <div class="dash-fig-sub">${esc(t.note || se.label || '')}${s.rows.length ? ' · ' + esc(full(v, se.type)) : ''}</div></div>`;
      const fig = el.querySelector('.dash-fig');
      fig.addEventListener('click', () => c.onDrill && c.onDrill(null));
      const fit = () => { let fs = Math.min(48, Math.max(20, el.clientHeight * 0.42)); fig.style.fontSize = fs + 'px'; while (fs > 14 && fig.scrollWidth > el.clientWidth) { fs -= 2; fig.style.fontSize = fs + 'px'; } };
      fit();
      return;
    }
    if (!(res.rows || []).length) { el.innerHTML = '<div class="dash-empty">Nothing for these dates</div>'; return; }
    if (vis === 'table' || c.tableView) { el.innerHTML = `<div class="dash-tbl-wrap">${tableHtml(t, res)}</div>`; return; }
    const s = shape(t, res);
    if (!s.series.length) { el.innerHTML = '<div class="dash-empty">Add a value to show</div>'; return; }
    el.innerHTML = legend(s) + '<div class="dash-plot"></div>';
    const plot = el.querySelector('.dash-plot');
    const W = Math.max(160, plot.clientWidth), Hh = Math.max(90, plot.clientHeight);
    let geo, height = Hh;
    if (vis === 'line' || vis === 'area') geo = lineChart(W, Hh, s, vis === 'area');
    else if (vis === 'bar' || vis === 'sbar') { geo = barChart(W, Hh, s, vis === 'sbar'); height = Math.max(Hh, geo.height); }
    else geo = columnChart(W, Hh, s, vis === 'scolumn');
    plot.innerHTML = `<svg width="${W}" height="${height}" role="img" aria-label="${esc(t.title || '')}" font-family="inherit">${geo.svg}</svg>`;
    const svg = plot.querySelector('svg');
    svg.addEventListener('mousemove', (e) => {
      const hit = e.target.closest('.dash-hit'); if (!hit) { hideTip(); return; }
      const r = s.rows[Number(hit.dataset.i)];
      showTip(e, tipHtml(r, s) + (r.other || !c.onDrill ? '' : '<div class="dash-tip-f">Click for the detail</div>'));
      if (geo.x) {
        const i = Number(hit.dataset.i), cx = geo.x(i), cross = svg.querySelector('.dash-cross');
        cross.setAttribute('x1', cx); cross.setAttribute('x2', cx); cross.setAttribute('visibility', 'visible');
        svg.querySelectorAll('.dash-dot').forEach((d) => { const v = r.values[Number(d.dataset.j)]; if (v == null) { d.setAttribute('visibility', 'hidden'); return; } d.setAttribute('cx', cx); d.setAttribute('cy', geo.y(v)); d.setAttribute('visibility', 'visible'); });
      }
      svg.querySelectorAll('.dash-hit').forEach((h) => h.classList.toggle('on', h === hit));
    });
    svg.addEventListener('mouseleave', () => {
      hideTip();
      if (geo.x) { svg.querySelector('.dash-cross').setAttribute('visibility', 'hidden'); svg.querySelectorAll('.dash-dot').forEach((d) => d.setAttribute('visibility', 'hidden')); }
      svg.querySelectorAll('.dash-hit.on').forEach((h) => h.classList.remove('on'));
    });
    svg.addEventListener('click', (e) => { const hit = e.target.closest('.dash-hit'); if (!hit) return; const r = s.rows[Number(hit.dataset.i)]; if (!r.other && c.onDrill) { hideTip(); c.onDrill(r.key); } });
  }

  /** Where a click goes: a report tile opens its report; a data tile opens the report chosen for drilling, if any. */
  function drillUrl(t, range, value) {
    const code = t.data ? t.drillReport : t.report;
    if (!code) return null;
    const r = t.range ? rangeDates(t.range) : range;
    const q = new URLSearchParams({ r: code, from: r.from, to: r.to, run: '1' });
    if (!t.data) Object.entries(t.params || {}).forEach(([k, v]) => { if (v !== '' && v != null) q.set(k, String(v)); });
    if (value != null && value !== '' && t.drillParam) q.set(t.drillParam, value);
    return H.root() + 'framework/report.html?' + q.toString();
  }

  /* ---------------------------------------------------------------- storage */
  const OFF = 'hmis.mock.dashboards';
  const offList = () => H.store.get(OFF, []);
  const api = {
    list: (all) => (H.config.offline ? Promise.resolve(offList().filter((d) => all || d.active !== false).map((d) => Object.assign({}, d, { definition: undefined, tiles: ((d.definition || {}).tiles || []).length })))
      : H.api.get('/api/fx/dashboards' + (all ? '?all=1' : ''))),
    one: (q) => {
      if (!H.config.offline) return H.api.get('/api/fx/dashboards/one?' + (q.id ? 'id=' + q.id : 'code=' + encodeURIComponent(q.code)));
      const d = offList().find((x) => (q.id ? x.id === q.id : x.code === q.code));
      return d ? Promise.resolve(JSON.parse(JSON.stringify(d))) : Promise.reject(Object.assign(new Error('Dashboard not found'), { status: 404 }));
    },
    save(id, d) {
      if (!H.config.offline) return id ? H.api.put('/api/fx/dashboards?id=' + id, d) : H.api.post('/api/fx/dashboards', d);
      const list = offList();
      if (list.some((x) => x.name === d.name && x.id !== id)) return Promise.reject(new Error('There is already a dashboard called ' + d.name));
      let row = id ? list.find((x) => x.id === id) : null;
      if (!row) { const n = Math.max(0, ...list.map((x) => x.id)) + 1; row = { id: n, code: 'D' + String(n).padStart(4, '0') }; list.push(row); }
      Object.assign(row, { name: d.name, description: d.description, roles: d.roles || [], definition: d.definition, sort: d.sort || 0, active: d.active !== false,
        updatedAt: new Date().toISOString(), updatedBy: (H.auth.session() || { user: {} }).user.username });
      H.store.set(OFF, list); return Promise.resolve(row);
    }
  };

  /* ---------------------------------------------------------------- styles (once) */
  const css = document.createElement('style');
  css.textContent = `
    .dash-canvas { display: grid; grid-template-columns: repeat(${COLS}, minmax(0, 1fr)); grid-auto-rows: ${ROW}px; gap: ${GAP}px; }
    .dash-tile { background: var(--surface); border: 1px solid var(--line); border-radius: var(--r-lg); padding: 8px 12px 10px; min-width: 0; min-height: 0; display: flex; flex-direction: column; overflow: hidden; }
    .dash-tile-h { display: flex; align-items: center; gap: 6px; margin-bottom: 4px; min-height: 22px; flex: none; }
    .dash-tile-h h3 { margin: 0; font-size: 13.5px; font-weight: 600; color: var(--ink); flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
    .dash-tile-h .sub { font-size: var(--fs-xs); color: var(--ink-3); white-space: nowrap; }
    .dash-tile-h .btn { height: 22px; padding: 0 6px; font-size: var(--fs-xs); }
    .dash-body { flex: 1; min-height: 0; display: flex; flex-direction: column; }
    .dash-card { flex: 1; display: flex; flex-direction: column; justify-content: center; min-height: 0; }
    .dash-fig { font-family: inherit; font-size: 40px; font-weight: 600; line-height: 1.1; white-space: nowrap; max-width: 100%; font-variant-numeric: tabular-nums; color: ${INK}; background: none; border: 0; padding: 0; cursor: pointer; text-align: left; }
    .dash-fig:hover { text-decoration: underline; text-decoration-thickness: 1px; }
    .dash-fig-sub { font-size: var(--fs-xs); color: ${INK2}; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
    .dash-plot { flex: 1; min-height: 0; overflow-y: auto; overflow-x: hidden; }
    .dash-plot svg { display: block; } .dash-plot .dash-hit { cursor: pointer; } .dash-plot .dash-hit.on { fill: rgba(11,11,11,.04); }
    .dash-legend { display: flex; flex-wrap: wrap; gap: 2px 12px; font-size: 11.5px; color: ${INK2}; margin: 0 0 4px; flex: none; }
    .dash-legend span { display: inline-flex; align-items: center; gap: 5px; }
    .dash-sw { width: 10px; height: 10px; border-radius: 3px; display: inline-block; flex: none; }
    .dash-tip { position: fixed; z-index: 9999; background: #fff; color: ${INK}; border: 1px solid rgba(11,11,11,.12); border-radius: 8px; box-shadow: 0 4px 16px rgba(0,0,0,.14); padding: 7px 10px; font-size: 12px; pointer-events: none; max-width: 300px; }
    .dash-tip-h { font-weight: 600; margin-bottom: 3px; } .dash-tip-r { display: flex; align-items: center; gap: 6px; } .dash-tip-r b { margin-left: auto; padding-left: 12px; font-variant-numeric: tabular-nums; }
    .dash-tip-t { border-top: 1px solid #eee; margin-top: 3px; padding-top: 3px; } .dash-tip-f { color: ${MUTED}; font-size: 11px; margin-top: 3px; }
    .dash-tbl-wrap { overflow: auto; flex: 1; min-height: 0; } .dash-tbl { width: 100%; border-collapse: collapse; font-size: 12.5px; }
    .dash-tbl th { text-align: left; font-weight: 600; color: var(--ink-2); font-size: 11.5px; border-bottom: 1px solid var(--line); padding: 3px 6px; position: sticky; top: 0; background: var(--surface); }
    .dash-tbl td { padding: 3px 6px; border-bottom: 1px solid var(--line); } .dash-tbl .n { text-align: right; font-variant-numeric: tabular-nums; white-space: nowrap; }
    .dash-empty, .dash-err { color: var(--ink-3); font-size: var(--fs-sm); padding: 14px 4px; text-align: center; margin: auto; } .dash-err { color: var(--danger, #b42318); }
    .dash-skel { flex: 1; border-radius: 6px; background: linear-gradient(90deg, var(--surface-2) 0, var(--line) 50%, var(--surface-2) 100%); background-size: 200% 100%; animation: dashsk 1.2s infinite linear; }
    @keyframes dashsk { to { background-position: -200% 0; } }
    @media (max-width: 900px) { .dash-canvas { display: flex; flex-direction: column; } .dash-canvas .dash-tile { height: var(--h-mobile, 280px); } }`;
  document.head.appendChild(css);

  H.dash = { SERIES, PRESETS, VISUALS, AGGS, BUCKETS, COLS, ROW, GAP, presetName, rangeDates, normalize, place, resolve, overlap, sizeFor, uid,
    toReport, runTile, shape, drawTile, drillUrl, api, compact, labelText };
})();
