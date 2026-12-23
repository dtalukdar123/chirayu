/* Report layouts (change 077): the engine that turns a designed page and its data into printable pages.
   A layout: { page, font, groups, bands, sort }. Units are millimetres.
   Bands: reportHeader, pageHeader, groupHeader[level], detail, groupFooter[level], reportFooter, pageFooter.
   Items: text (with {Field} and {=formula} inside), field, expr (formula), image, logo, line, box, barcode, qr, pageno, now.
   Formulas: a small, safe language (no JavaScript): fields by name or [Field name], + - * / % & = <> < > <= >= and or not,
   functions sum avg min max count distinct first last running page pages rownum if iif coalesce isempty upper lower trim left right
   mid len round abs format words age year month day today now param hospital. */
(function () {
  const H = window.HMIS;
  const esc = H.esc;
  const PX_PER_MM = 96 / 25.4;

  const PAGES = {
    Card: [85.6, 54], A4: [210, 297], A5: [148, 210], A3: [297, 420], Letter: [216, 279], Legal: [216, 356],
    Thermal80: [80, 200], Thermal58: [58, 150], Label100x50: [100, 50], Label75x50: [75, 50], Label50x25: [50, 25], Wristband: [254, 25], Custom: null
  };
  const PAGE_NAMES = { Card: 'Card 85.6 × 54 mm (ID card)', A4: 'A4', A5: 'A5', A3: 'A3', Letter: 'Letter', Legal: 'Legal', Thermal80: 'Thermal roll 80 mm', Thermal58: 'Thermal roll 58 mm',
    Label100x50: 'Label 100 × 50 mm', Label75x50: 'Label 75 × 50 mm', Label50x25: 'Label 50 × 25 mm', Wristband: 'Wristband 254 × 25 mm', Custom: 'Custom size' };
  const BAND_NAMES = { reportHeader: 'Report header (once, at the start)', pageHeader: 'Page header (top of every page)', groupHeader: 'Group header', detail: 'Detail (once for each row)',
    groupFooter: 'Group footer', reportFooter: 'Report footer (once, at the end)', pageFooter: 'Page footer (bottom of every page)' };

  function blank() {
    return {
      page: { size: 'A4', orient: 'portrait', w: 210, h: 297, mt: 12, mr: 10, mb: 12, ml: 10 },
      font: { family: 'Plus Jakarta Sans', size: 9 },
      groups: [], sort: [],
      bands: {
        reportHeader: { h: 22, items: [] }, pageHeader: { h: 10, items: [] }, groupHeader: [], detail: { h: 7, items: [] },
        groupFooter: [], reportFooter: { h: 12, items: [] }, pageFooter: { h: 10, items: [] }
      },
      noData: 'Nothing to show for the choices made.'
    };
  }
  /** Width and height of the paper in mm, with orientation. */
  function paper(pg) {
    const s = PAGES[pg.size] || [Number(pg.w) || 210, Number(pg.h) || 297];
    const [w, h] = pg.size === 'Custom' ? [Number(pg.w) || 210, Number(pg.h) || 297] : s;
    return pg.orient === 'landscape' ? [Math.max(w, h), Math.min(w, h)] : [w, h];
  }

  /* ================================================================ values and formats */
  const pad = (n) => String(n).padStart(2, '0');
  const MON = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
  function toDate(v) {
    if (v == null || v === '') return null;
    if (v instanceof Date) return isNaN(v) ? null : v;
    const s = String(v);
    const d = new Date(/^\d{4}-\d{2}-\d{2}$/.test(s) ? s + 'T00:00:00' : s);
    return isNaN(d) ? null : d;
  }
  function dateFmt(d, pattern) {
    return pattern.replace(/yyyy|yy|MMMM|MMM|MM|dd|HH|hh|mm|ss|tt/g, (t) => ({
      yyyy: d.getFullYear(), yy: String(d.getFullYear()).slice(2), MMMM: d.toLocaleString('en-IN', { month: 'long' }), MMM: MON[d.getMonth()], MM: pad(d.getMonth() + 1),
      dd: pad(d.getDate()), HH: pad(d.getHours()), hh: pad(d.getHours() % 12 || 12), mm: pad(d.getMinutes()), ss: pad(d.getSeconds()), tt: d.getHours() < 12 ? 'AM' : 'PM'
    })[t]);
  }
  const inr = (n, dec) => Number(n).toLocaleString('en-IN', { minimumFractionDigits: dec, maximumFractionDigits: dec });
  /** Formats a value: type auto|text|number|money|percent|date|datetime|time|upper or a date pattern like dd-MM-yyyy. */
  function fmt(v, type, dec, colType) {
    if (v == null || v === '') return '';
    const t = !type || type === 'auto' ? colType || (typeof v === 'number' ? 'number' : 'text') : type;
    const d = dec == null || dec === '' ? null : Number(dec);
    switch (t) {
      case 'money': return isNaN(Number(v)) ? String(v) : inr(v, d ?? 2);
      case 'number': return isNaN(Number(v)) ? String(v) : inr(v, d ?? (Number.isInteger(Number(v)) ? 0 : 2));
      case 'percent': return isNaN(Number(v)) ? String(v) : inr(v, d ?? 1) + '%';
      case 'date': { const x = toDate(v); return x ? dateFmt(x, 'dd-MM-yyyy') : String(v); }
      case 'datetime': { const x = toDate(v); return x ? dateFmt(x, 'dd-MM-yyyy hh:mm tt') : String(v); }
      case 'time': { const x = toDate(v); return x ? dateFmt(x, 'hh:mm tt') : String(v); }
      case 'upper': return String(v).toUpperCase();
      case 'text': return typeof v === 'boolean' ? (v ? 'Yes' : 'No') : String(v);
      default: { if (/[yMdHhms]/.test(t)) { const x = toDate(v); return x ? dateFmt(x, t) : String(v); } return String(v); }
    }
  }
  function words(amount) {
    if (H.print && H.print.words) return H.print.words(amount);
    return String(amount);
  }
  function common() {
    const u = (H.brand && H.brand.unit && H.brand.unit()) || {};
    const s = H.auth.session();
    const j = (...a) => a.filter((x) => x).join(', ');
    return {
      hospital: u.name || H.config.hospitalName, hospitalshort: H.config.hospitalShort, address: j(u.addressLine, u.city, u.pin), phone: u.phone || '', email: u.email || '',
      gstin: u.gstin || '', regno: u.licenceNumber || '', nabh: u.nabhNo || '', nabl: u.nablNo || '',
      printedby: (s && s.user && (s.user.displayName || s.user.username)) || '', printedat: dateFmt(new Date(), 'dd-MM-yyyy hh:mm tt'),
      footer: (H.brand && H.brand.printFooter && H.brand.printFooter()) || ''
    };
  }

  /* ================================================================ formulas */
  function tokenize(src) {
    const t = []; let i = 0; const s = String(src);
    while (i < s.length) {
      const c = s[i];
      if (/\s/.test(c)) { i++; continue; }
      if (/[0-9]/.test(c) || (c === '.' && /[0-9]/.test(s[i + 1] || ''))) { let j = i; while (j < s.length && /[0-9.]/.test(s[j])) j++; t.push({ k: 'n', v: Number(s.slice(i, j)) }); i = j; continue; }
      if (c === '"' || c === "'") { let j = i + 1, out = ''; while (j < s.length && s[j] !== c) { if (s[j] === '\\' && j + 1 < s.length) j++; out += s[j]; j++; } if (j >= s.length) throw new Error('A text in quotes is not closed'); t.push({ k: 's', v: out }); i = j + 1; continue; }
      if (c === '[') { const j = s.indexOf(']', i); if (j < 0) throw new Error('A [field] is not closed'); t.push({ k: 'f', v: s.slice(i + 1, j).trim() }); i = j + 1; continue; }
      if (/[A-Za-z_$\u0900-\u097F]/.test(c)) { let j = i; while (j < s.length && /[A-Za-z0-9_$.\u0900-\u097F]/.test(s[j])) j++; t.push({ k: 'i', v: s.slice(i, j) }); i = j; continue; }
      const two = s.slice(i, i + 2);
      if (['<=', '>=', '<>', '!=', '==', '&&', '||'].includes(two)) { t.push({ k: 'o', v: two }); i += 2; continue; }
      if ('+-*/%&=<>(),!?:'.includes(c)) { t.push({ k: 'o', v: c }); i++; continue; }
      throw new Error(`“${c}” is not understood`);
    }
    return t;
  }
  /** Parses a formula into a tree. */
  function parse(src) {
    const t = tokenize(src); let p = 0;
    const peek = (v) => t[p] && t[p].k === 'o' && t[p].v === v;
    const word = (v) => t[p] && t[p].k === 'i' && t[p].v.toLowerCase() === v;
    const need = (v) => { if (!peek(v)) throw new Error(`“${v}” expected`); p++; };
    function expr() { return ternary(); }
    function ternary() { const c = or(); if (peek('?')) { p++; const a = expr(); need(':'); const b = expr(); return { op: 'if', a: [c, a, b] }; } return c; }
    function or() { let l = and(); while (word('or') || peek('||')) { p++; l = { op: 'or', l, r: and() }; } return l; }
    function and() { let l = not(); while (word('and') || peek('&&')) { p++; l = { op: 'and', l, r: not() }; } return l; }
    function not() { if (word('not') || peek('!')) { p++; return { op: 'not', l: not() }; } return cmp(); }
    function cmp() { let l = cat(); while (t[p] && t[p].k === 'o' && ['=', '==', '<>', '!=', '<', '>', '<=', '>='].includes(t[p].v)) { const o = t[p++].v; l = { op: o, l, r: cat() }; } return l; }
    function cat() { let l = add(); while (peek('&')) { p++; l = { op: '&', l, r: add() }; } return l; }
    function add() { let l = mul(); while (peek('+') || peek('-')) { const o = t[p++].v; l = { op: o, l, r: mul() }; } return l; }
    function mul() { let l = un(); while (peek('*') || peek('/') || peek('%')) { const o = t[p++].v; l = { op: o, l, r: un() }; } return l; }
    function un() { if (peek('-')) { p++; return { op: 'neg', l: un() }; } return prim(); }
    function prim() {
      const k = t[p];
      if (!k) throw new Error('The formula ends too early');
      if (k.k === 'n' || k.k === 's') { p++; return { v: k.v }; }
      if (k.k === 'f') { p++; return { f: k.v }; }
      if (peek('(')) { p++; const e = expr(); need(')'); return e; }
      if (k.k === 'i') {
        p++;
        const lw = k.v.toLowerCase();
        if (lw === 'true') return { v: true }; if (lw === 'false') return { v: false }; if (lw === 'null') return { v: null };
        if (peek('(')) {
          p++; const a = [];
          if (!peek(')')) { a.push(expr()); while (peek(',')) { p++; a.push(expr()); } }
          need(')');
          return { fn: lw, a };
        }
        return { f: k.v };
      }
      throw new Error(`“${k.v}” is not expected here`);
    }
    const tree = expr();
    if (p < t.length) throw new Error(`“${t[p].v}” is not expected here`);
    return tree;
  }
  const cache = new Map();
  function compile(src) { if (!cache.has(src)) { try { cache.set(src, { tree: parse(src) }); } catch (e) { cache.set(src, { err: e.message }); } } return cache.get(src); }
  const num = (v) => (v == null || v === '' ? 0 : typeof v === 'number' ? v : typeof v === 'boolean' ? (v ? 1 : 0) : Number(String(v).replace(/,/g, '')) || 0);
  const empty = (v) => v == null || v === '' || (typeof v === 'number' && isNaN(v));
  const AGG = ['sum', 'avg', 'min', 'max', 'count', 'distinct', 'first', 'last', 'running'];

  /** Evaluates a parsed formula. ctx: { row, rows (the scope: group, page or report), cols, params, vars, page, pages, rowNo, runRows } */
  function ev(n, ctx) {
    if ('v' in n) return n.v;
    if (n.f !== undefined) return field(n.f, ctx);
    if (n.fn) return call(n.fn, n.a, ctx);
    const L = () => ev(n.l, ctx), R = () => ev(n.r, ctx);
    switch (n.op) {
      case 'or': return !!L() || !!R();
      case 'and': return !!L() && !!R();
      case 'not': return !L();
      case 'neg': return -num(L());
      case '&': return (L() ?? '') + '' + (R() ?? '');
      case '+': { const a = L(), b = R(); return (typeof a === 'string' && isNaN(Number(a))) || (typeof b === 'string' && isNaN(Number(b))) ? (a ?? '') + '' + (b ?? '') : num(a) + num(b); }
      case '-': return num(L()) - num(R());
      case '*': return num(L()) * num(R());
      case '/': { const b = num(R()); return b === 0 ? 0 : num(L()) / b; }
      case '%': { const b = num(R()); return b === 0 ? 0 : num(L()) % b; }
      case '=': case '==': return cmpv(L(), R()) === 0;
      case '<>': case '!=': return cmpv(L(), R()) !== 0;
      case '<': return cmpv(L(), R()) < 0;
      case '>': return cmpv(L(), R()) > 0;
      case '<=': return cmpv(L(), R()) <= 0;
      case '>=': return cmpv(L(), R()) >= 0;
      case 'if': return ev(n.a[0], ctx) ? ev(n.a[1], ctx) : ev(n.a[2], ctx);
    }
    throw new Error('Unknown operation');
  }
  function cmpv(a, b) {
    if (a == null && b == null) return 0;
    const na = Number(a), nb = Number(b);
    if (a !== '' && b !== '' && !isNaN(na) && !isNaN(nb) && typeof a !== 'boolean') return na - nb;
    return String(a ?? '').localeCompare(String(b ?? ''), 'en', { sensitivity: 'base' });
  }
  function field(name, ctx) {
    const k = String(name);
    if (k.startsWith('$')) { const c = ctx.common || (ctx.common = common()); const v = k.slice(1).toLowerCase(); if (v in c) return c[v]; return ctx.params && ctx.params[k.slice(1)]; }
    const row = ctx.row || {};
    if (k in row) return row[k];
    const low = k.toLowerCase();
    const col = (ctx.cols || []).find((c) => c.key.toLowerCase() === low || (c.label || '').toLowerCase() === low);
    if (col) return row[col.key];
    if (ctx.params && k in ctx.params) return ctx.params[k];
    throw new Error(`There is no field “${k}”`);
  }
  function call(fn, a, ctx) {
    const A = (i) => (a[i] ? ev(a[i], ctx) : undefined);
    if (AGG.includes(fn)) {
      const rows = fn === 'running' ? (ctx.runRows || []) : (ctx.rows || []);
      const val = (r) => (a[0] ? ev(a[0], Object.assign({}, ctx, { row: r })) : 1);
      const vals = rows.map(val);
      switch (fn) {
        case 'sum': case 'running': return vals.reduce((s, x) => s + num(x), 0);
        case 'count': return a[0] ? vals.filter((x) => !empty(x)).length : rows.length;
        case 'distinct': return new Set(vals.filter((x) => !empty(x)).map(String)).size;
        case 'avg': { const v = vals.filter((x) => !empty(x)); return v.length ? v.reduce((s, x) => s + num(x), 0) / v.length : 0; }
        case 'min': { const v = vals.filter((x) => !empty(x)); return v.length ? v.reduce((m, x) => (cmpv(x, m) < 0 ? x : m)) : null; }
        case 'max': { const v = vals.filter((x) => !empty(x)); return v.length ? v.reduce((m, x) => (cmpv(x, m) > 0 ? x : m)) : null; }
        case 'first': return vals.length ? vals[0] : null;
        case 'last': return vals.length ? vals[vals.length - 1] : null;
      }
    }
    switch (fn) {
      case 'if': case 'iif': return A(0) ? A(1) : A(2);
      case 'coalesce': { for (let i = 0; i < a.length; i++) { const v = A(i); if (!empty(v)) return v; } return null; }
      case 'isempty': return empty(A(0));
      case 'upper': return String(A(0) ?? '').toUpperCase();
      case 'lower': return String(A(0) ?? '').toLowerCase();
      case 'proper': return String(A(0) ?? '').toLowerCase().replace(/\b\w/g, (m) => m.toUpperCase());
      case 'trim': return String(A(0) ?? '').trim();
      case 'left': return String(A(0) ?? '').slice(0, num(A(1)));
      case 'right': { const s = String(A(0) ?? ''); return s.slice(Math.max(0, s.length - num(A(1)))); }
      case 'mid': return String(A(0) ?? '').substr(Math.max(0, num(A(1)) - 1), a[2] ? num(A(2)) : undefined);
      case 'len': return String(A(0) ?? '').length;
      case 'replace': return String(A(0) ?? '').split(String(A(1) ?? '')).join(String(A(2) ?? ''));
      case 'contains': return String(A(0) ?? '').toLowerCase().includes(String(A(1) ?? '').toLowerCase());
      case 'round': { const d = num(A(1)); const f = Math.pow(10, d); return Math.round(num(A(0)) * f) / f; }
      case 'abs': return Math.abs(num(A(0)));
      case 'int': return Math.trunc(num(A(0)));
      case 'number': return num(A(0));
      case 'text': return A(0) == null ? '' : String(A(0));
      case 'format': return fmt(A(0), A(1) == null ? 'auto' : String(A(1)).split(':')[0], String(A(1) ?? '').split(':')[1]);
      case 'words': return words(A(0));
      case 'today': { const d = new Date(); d.setHours(0, 0, 0, 0); return d; }
      case 'now': return new Date();
      case 'year': { const d = toDate(A(0)); return d ? d.getFullYear() : null; }
      case 'month': { const d = toDate(A(0)); return d ? d.getMonth() + 1 : null; }
      case 'day': { const d = toDate(A(0)); return d ? d.getDate() : null; }
      case 'monthname': { const d = toDate(A(0)); return d ? dateFmt(d, 'MMM yyyy') : ''; }
      case 'days': { const x = toDate(A(0)), y = toDate(A(1)) || new Date(); return x ? Math.round((y - x) / 864e5) : null; }
      case 'age': {
        const d = toDate(A(0)); if (!d) return '';
        const n = new Date(); let y = n.getFullYear() - d.getFullYear(), m = n.getMonth() - d.getMonth();
        if (n.getDate() < d.getDate()) m--; if (m < 0) { y--; m += 12; }
        return y >= 1 ? `${y} Y` : m >= 1 ? `${m} M` : `${Math.max(0, Math.round((n - d) / 864e5))} D`;
      }
      case 'page': return ctx.page || 1;
      case 'pages': return ctx.pages == null ? '%%PAGES%%' : ctx.pages;
      case 'rownum': return ctx.rowNo || 0;
      case 'param': { const v = ctx.params ? ctx.params[A(0)] : null; return Array.isArray(v) ? v.join(', ') : v; }
      case 'hospital': { const c = ctx.common || (ctx.common = common()); return c.hospital; }
    }
    throw new Error(`There is no function “${fn}”`);
  }
  /** Evaluates a formula; errors are shown in the output as #error so the designer sees them. */
  function evaluate(src, ctx) {
    const c = compile(String(src));
    if (c.err) return '#' + c.err;
    try { return ev(c.tree, ctx); } catch (e) { return '#' + e.message; }
  }
  /** Checks a formula against the fields: returns null or the error. */
  function check(src, cols) {
    const c = compile(String(src));
    if (c.err) return c.err;
    const row = {}; (cols || []).forEach((x) => { row[x.key] = x.type === 'number' || x.type === 'money' ? 1 : x.type === 'date' || x.type === 'datetime' ? '2026-01-01' : 'x'; });
    try { ev(c.tree, { row, rows: [row], runRows: [row], cols, params: {}, page: 1, pages: 1 }); return null; } catch (e) { return e.message; }
  }
  /** A text with {Field} and {=formula} inside. */
  function fill(text, ctx, item) {
    return String(text || '').replace(/\{(=?)([^{}]+)\}/g, (m, isExpr, body) => {
      const v = isExpr ? evaluate(body, ctx) : (() => { try { return field(body.trim(), ctx); } catch (e) { return '#' + e.message; } })();
      const col = !isExpr && (ctx.cols || []).find((c) => c.key === body.trim());
      return v instanceof Date ? dateFmt(v, 'dd-MM-yyyy') : fmt(v, item && item.fmt && item.fmt.type, item && item.fmt && item.fmt.dec, col && col.type);
    });
  }

  /* ================================================================ drawing one band */
  function styleOf(it, font) {
    const s = it.s || {};
    const st = [`left:${it.x}mm`, `top:${it.y}mm`, `width:${Math.max(0, it.w)}mm`, `height:${Math.max(0, it.h)}mm`];
    if (['text', 'field', 'expr', 'pageno', 'now'].includes(it.t)) {
      st.push(`font-size:${s.fs || font.size}pt`, `text-align:${s.al || 'left'}`, `justify-content:${{ top: 'flex-start', middle: 'center', bottom: 'flex-end' }[s.va || 'top']}`);
      if (s.ff) st.push(`font-family:${s.ff}`);
      if (s.b) st.push('font-weight:700'); if (s.i) st.push('font-style:italic'); if (s.u) st.push('text-decoration:underline');
      if (s.c) st.push(`color:${s.c}`);
      st.push(`white-space:${s.wrap === false ? 'nowrap' : 'pre-wrap'}`);
      if (s.pad != null) st.push(`padding:${s.pad}mm`);
    }
    if (s.bg && it.t !== 'line') st.push(`background:${s.bg}`);
    if (s.bw && it.t !== 'line') st.push(`border:${s.bw}px ${s.dash ? 'dashed' : 'solid'} ${s.bc || '#000'}`);
    if (s.br && it.t !== 'line') st.push(`border-radius:${s.br}mm`);
    return st.join(';');
  }
  function itemValue(it, ctx) {
    const col = it.field && (ctx.cols || []).find((c) => c.key === it.field);
    switch (it.t) {
      case 'text': return fill(it.text, ctx, it);
      case 'field': { let v; try { v = field(it.field, ctx); } catch (e) { v = '#' + e.message; } return fmt(v, it.fmt && it.fmt.type, it.fmt && it.fmt.dec, col && col.type); }
      case 'expr': { const v = evaluate(it.expr || '', ctx); return v instanceof Date ? fmt(v.toISOString(), it.fmt && it.fmt.type && it.fmt.type !== 'auto' ? it.fmt.type : 'date') : fmt(v, it.fmt && it.fmt.type, it.fmt && it.fmt.dec); }
      case 'pageno': return fill(it.text || 'Page {=page()} of {=pages()}', ctx, it);
      case 'now': return fmt(new Date().toISOString(), (it.fmt && it.fmt.type && it.fmt.type !== 'auto') ? it.fmt.type : 'datetime');
      case 'barcode': case 'qr': return it.field ? (() => { try { return String(field(it.field, ctx) ?? ''); } catch { return ''; } })() : fill(it.text, ctx);
    }
    return '';
  }
  /** HTML of one item. */
  function itemHtml(it, ctx, font, h) {
    const box = Object.assign({}, it, h != null ? { h } : {});
    if (it.visible && !evaluate(it.visible, ctx)) return '';
    const st = styleOf(box, font);
    switch (it.t) {
      case 'line': {
        const s = it.s || {}, bw = s.bw || 1, c = s.bc || '#000', d = s.dash ? 'dashed' : 'solid';
        const vert = it.w < it.h;
        return `<div class="li" style="left:${it.x}mm;top:${it.y}mm;width:${vert ? 0 : it.w}mm;height:${vert ? it.h : 0}mm;${vert ? `border-left:${bw}px ${d} ${c}` : `border-top:${bw}px ${d} ${c}`}"></div>`;
      }
      case 'box': return `<div class="li" style="${st}"></div>`;
      case 'image': {
        // a picture from a field (e.g. the patient's photo), else the picture saved in the design
        if (it.field) {
          let v = ''; try { v = String(field(it.field, ctx) ?? ''); } catch { v = ''; }
          if (!/^data:image\/(png|jpe?g|gif|webp|svg\+xml);base64,[A-Za-z0-9+/=]+$/i.test(v) && !/^https?:\/\/\S+$/i.test(v)) return it.hideIfEmpty ? '' : `<div class="li" style="${st}"></div>`;
          return `<div class="li" style="${st}"><img src="${esc(v)}" alt="" style="width:100%;height:100%;object-fit:${it.fit || 'cover'}"></div>`;
        }
        return it.src ? `<div class="li" style="${st}"><img src="${esc(it.src)}" alt="" style="width:100%;height:100%;object-fit:${it.fit || 'contain'}"></div>` : `<div class="li ph" style="${st}">Picture</div>`;
      }
      case 'logo': { const l = H.brand && H.brand.logo && H.brand.logo(); return l ? `<div class="li" style="${st}"><img src="${esc(l)}" alt="" style="width:100%;height:100%;object-fit:contain"></div>` : `<div class="li ph" style="${st}">Logo</div>`; }
      case 'barcode': { const v = itemValue(it, ctx); if (!v) return ''; return `<div class="li" style="${st}">${H.print && H.print.barcodeSvg ? H.print.barcodeSvg(v) : esc(v)}</div>`; }
      case 'qr': { const v = itemValue(it, ctx); if (!v) return ''; let svg; try { svg = H.print.qrSvg(v); } catch (e) { svg = esc('#' + e.message); } return `<div class="li" style="${st}">${svg}</div>`; }
      default: {
        const v = itemValue(it, ctx);
        if (it.hideIfEmpty && (v === '' || v == null)) return '';
        const bad = typeof v === 'string' && v.startsWith('#') && /^#(There is no|“|The formula|A text|A \[|Unknown|.* expected)/.test(v);
        return `<div class="li tx${bad ? ' err' : ''}" style="${st}">${esc(v)}</div>`;
      }
    }
  }
  let meter = null;
  /** Height in mm a growing text needs at its width. */
  function measure(it, text, font) {
    if (!meter) { meter = document.createElement('div'); meter.style.cssText = 'position:absolute;left:-10000px;top:0;visibility:hidden'; document.body.appendChild(meter); }
    const s = it.s || {};
    meter.style.width = it.w + 'mm'; meter.style.fontSize = (s.fs || font.size) + 'pt'; meter.style.fontFamily = s.ff || font.family;
    meter.style.fontWeight = s.b ? '700' : '400'; meter.style.whiteSpace = 'pre-wrap'; meter.style.lineHeight = '1.25'; meter.style.padding = s.pad != null ? s.pad + 'mm' : '0';
    meter.style.wordBreak = 'break-word';
    meter.textContent = text;
    return meter.offsetHeight / PX_PER_MM + 0.6;
  }
  /** One band for one context: its height (growing texts push the items under them down) and its HTML. */
  function band(b, ctx, font) {
    if (!b) return null;
    if (b.visible && !evaluate(b.visible, ctx)) return null;
    const items = b.items || [];
    const grow = [];
    items.forEach((it) => {
      if (!it.grow || !['text', 'field', 'expr'].includes(it.t)) return;
      if (it.visible && !evaluate(it.visible, ctx)) return;
      const need = measure(it, itemValue(it, ctx), font);
      if (need > it.h) grow.push({ it, by: need - it.h, need });
    });
    let h = Number(b.h) || 0;
    const shift = (it) => grow.reduce((m, g) => (g.it !== it && it.y >= g.it.y + g.it.h - 0.01 ? Math.max(m, g.by) : m), 0);
    const html = items.map((it) => {
      const g = grow.find((x) => x.it === it);
      const dy = shift(it);
      const moved = dy ? Object.assign({}, it, { y: it.y + dy }) : it;
      const hh = g ? g.need : null;
      h = Math.max(h, moved.y + (hh || it.h));
      return itemHtml(moved, ctx, font, hh);
    }).join('');
    return { h, html, bg: b.bg || null };
  }

  /* ================================================================ the whole report */
  function bucketOf(v, bucket) {
    if (!bucket || v == null || v === '') return v;
    const d = toDate(v); if (!d) return v;
    if (bucket === 'day') return dateFmt(d, 'dd-MM-yyyy');
    if (bucket === 'month') return dateFmt(d, 'MMM yyyy');
    if (bucket === 'year') return String(d.getFullYear());
    return v;
  }
  /** Turns the server's result into row objects, sorted by the groups and then the layout's sort. */
  function rowsOf(data, L) {
    const cols = data.columns || [];
    const rows = (data.rows || []).map((r) => { const o = {}; cols.forEach((c, i) => { o[c.key] = r[i]; }); return o; });
    const keys = (L.groups || []).map((g) => ({ key: g.key, desc: !!g.desc })).concat((L.sort || []).map((s) => ({ key: s.key, desc: !!s.desc })));
    if (keys.length) {
      const idx = rows.map((r, i) => [r, i]);
      idx.sort((a, b) => { for (const k of keys) { const c = cmpv(a[0][k.key], b[0][k.key]); if (c) return k.desc ? -c : c; } return a[1] - b[1]; });
      return idx.map((x) => x[0]);
    }
    return rows;
  }
  /**
   * Lays the report out on pages. Returns { pages: [html…], count, css }.
   * opts: { params, vars, maxPages }
   */
  function render(L, data, opts) {
    opts = opts || {};
    const B = L.bands || {};
    const font = L.font || { family: 'Plus Jakarta Sans', size: 9 };
    const [pw, ph] = paper(L.page || {});
    const pg = L.page || {};
    const mt = Number(pg.mt) || 0, mb = Number(pg.mb) || 0, ml = Number(pg.ml) || 0, mr = Number(pg.mr) || 0;
    const cols = data.columns || [];
    const rows = rowsOf(data, L);
    const groups = L.groups || [];
    const base = { cols, params: opts.params || {}, common: common() };
    const pages = [];
    let cur = null;
    const bodyTop = () => mt + (cur.no === 1 && B.pageHeader && B.pageHeader.skipFirst ? 0 : 0);
    const footH = () => Number((B.pageFooter || {}).h) || 0;
    const limit = () => ph - mb - footH();
    const openGroups = [];   // { level, rowsInGroup, row }
    const maxPages = opts.maxPages || 2000;

    function newPage() {
      if (cur) closePage();
      cur = { no: pages.length + 1, parts: [], y: mt, rows: [] };
      // the report header comes first on the first page, above the page header (as in Crystal Reports)
      if (cur.no === 1 && B.reportHeader) {
        const b = band(B.reportHeader, Object.assign({}, base, { row: rows[0] || {}, rows, page: 1, pages: null }), font);
        if (b) { cur.parts.push(place(b, cur.y)); cur.y += b.h; }
      }
      // page header (all pages, or all but the first)
      if (B.pageHeader && !(cur.no === 1 && B.pageHeader.skipFirst)) {
        const b = band(B.pageHeader, Object.assign({}, base, { row: rows[0] || {}, rows, page: cur.no, pages: null }), font);
        if (b) { cur.parts.push(place(b, cur.y)); cur.y += b.h; }
      }
      // repeat the open group headers that ask for it
      if (cur.no > 1) openGroups.forEach((g) => {
        const gb = (B.groupHeader || [])[g.level];
        if (gb && gb.repeat) { const b = band(gb, Object.assign({}, base, { row: g.row, rows: g.rows, page: cur.no, pages: null }), font); if (b) { cur.parts.push(place(b, cur.y)); cur.y += b.h; } }
      });
    }
    function closePage() {
      if (B.pageFooter) {
        const b = band(B.pageFooter, Object.assign({}, base, { row: cur.rows[cur.rows.length - 1] || rows[rows.length - 1] || {}, rows: cur.rows, page: cur.no, pages: null }), font);
        if (b) cur.parts.push(place(b, ph - mb - b.h));
      }
      pages.push(cur);
    }
    const place = (b, y) => `<div class="lb" style="top:${y}mm;left:${ml}mm;width:${pw - ml - mr}mm;height:${b.h}mm;${b.bg ? 'background:' + b.bg : ''}">${b.html}</div>`;
    function put(b, opt) {
      if (!b) return;
      if (!(b.h > 0)) { if (opt && opt.row) cur.rows.push(opt.row); return; }   // an empty band never starts a new page
      if (cur.y + b.h > limit() + 0.01 && cur.y > bodyTop() + 0.01) {
        if (pages.length >= maxPages) throw new Error(`The report is longer than ${maxPages} pages. Narrow the choices.`);
        newPage();
      }
      cur.parts.push(place(b, cur.y)); cur.y += b.h;
      if (opt && opt.row) cur.rows.push(opt.row);
    }

    newPage();
    if (!rows.length) {
      put({ h: 10, html: `<div class="li tx" style="left:0;top:2mm;width:${pw - ml - mr}mm;height:8mm;text-align:center;color:#666">${esc(L.noData || 'Nothing to show.')}</div>` });
    }
    const keyOf = (r, lv) => groups.slice(0, lv + 1).map((g) => String(bucketOf(r[g.key], g.bucket) ?? '')).join('\u0001');
    // the end (exclusive) of the group at level lv that starts at i
    const endOf = (i, lv) => { const k = keyOf(rows[i], lv); let j = i + 1; while (j < rows.length && keyOf(rows[j], lv) === k) j++; return j; };
    let rowNo = 0;
    const groupRow = new Array(groups.length).fill(0);
    for (let i = 0; i < rows.length; i++) {
      const r = rows[i];
      const first = i === 0 ? 0 : groups.findIndex((g, lv) => keyOf(r, lv) !== keyOf(rows[i - 1], lv));
      if (i > 0 && first >= 0) {
        for (let lv = groups.length - 1; lv >= first; lv--) footer(lv, i);
      }
      const startLv = i === 0 ? 0 : first;
      if (startLv >= 0) {
        for (let lv = startLv; lv < groups.length; lv++) {
          const end = endOf(i, lv);
          const scope = rows.slice(i, end);
          const g = { level: lv, rows: scope, row: Object.assign({}, r, groups[lv].bucket ? { [groups[lv].key]: bucketOf(r[groups[lv].key], groups[lv].bucket) } : {}), start: i };
          openGroups[lv] = g; openGroups.length = lv + 1;
          groupRow[lv] = 0;
          if (groups[lv].newPage && i > 0 && cur.y > bodyTop() + 0.01) newPage();
          put(band((B.groupHeader || [])[lv], Object.assign({}, base, { row: g.row, rows: scope, page: cur.no, pages: null }), font));
        }
      }
      rowNo++; groupRow.forEach((_, lv) => { groupRow[lv]++; });
      const inner = openGroups.length ? openGroups[openGroups.length - 1] : null;
      const ctx = Object.assign({}, base, { row: r, rows: inner ? inner.rows : rows, runRows: rows.slice(inner ? inner.start : 0, i + 1), rowNo, page: cur.no, pages: null });
      const b = band(B.detail, ctx, font);
      if (b && B.detail && B.detail.alt && rowNo % 2 === 0) b.bg = B.detail.alt === true ? '#f3f5f7' : B.detail.alt;
      put(b, { row: r });
      if (!b) cur.rows.push(r);
    }
    function footer(lv, endIdx) {
      const g = openGroups[lv]; if (!g) return;
      put(band((B.groupFooter || [])[lv], Object.assign({}, base, { row: g.row, rows: g.rows, page: cur.no, pages: null }), font));
      openGroups.length = lv;
      void endIdx;
    }
    if (rows.length) for (let lv = groups.length - 1; lv >= 0; lv--) footer(lv, rows.length);
    put(band(B.reportFooter, Object.assign({}, base, { row: rows[rows.length - 1] || {}, rows, page: cur.no, pages: null }), font));
    closePage();
    const total = pages.length;
    const html = pages.map((p) => `<div class="lp" style="width:${pw}mm;height:${ph}mm;font-family:${esc(font.family)},system-ui,sans-serif;font-size:${font.size}pt">${p.parts.join('')}</div>`
      .replace(/%%PAGES%%/g, String(total)));
    return { pages: html, count: total, width: pw, height: ph, rows: rows.length };
  }

  const CSS = `
    .lp { position: relative; background: #fff; color: #000; overflow: hidden; box-sizing: border-box; }
    .lp .lb { position: absolute; }
    .lp .li { position: absolute; box-sizing: border-box; overflow: hidden; line-height: 1.25; }
    .lp .li.tx { display: flex; flex-direction: column; word-break: break-word; }
    .lp .li.err { color: #c00 !important; background: #fee; }
    .lp .li.ph { border: 1px dashed #bbb; color: #999; font-size: 8pt; display: flex; align-items: center; justify-content: center; }`;

  /** The pages in a print window: Print, or Save as PDF from the print dialog. */
  /** The whole page as HTML (autoPrint: prints itself when opened). */
  function doc(title, r, autoPrint) {
    const fontCss = `@font-face { font-family: 'Plus Jakarta Sans'; font-weight: 200 800; src: url('${new URL((document.body.dataset.root || '') + 'assets/fonts/plus-jakarta-sans-latin-wght-normal.woff2', location.href).href}') format('woff2'); }`;
    return `<!doctype html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>${fontCss}
      @page { size: ${r.width}mm ${r.height}mm; margin: 0; } html, body { margin: 0; padding: 0; } ${CSS}
      .lp { page-break-after: always; break-after: page; } .lp:last-child { page-break-after: auto; break-after: auto; }
      @media screen { body { background: #888; } .lp { margin: 10px auto; box-shadow: 0 2px 8px rgba(0,0,0,.3); } }
      </style></head><body>${r.pages.join('')}${autoPrint ? '<script>document.fonts.ready.then(function(){setTimeout(function(){window.focus();window.print();},150);});<\/script>' : ''}</body></html>`;
  }
  function print(title, r) {
    const w = window.open('', '_blank');
    if (!w) { H.ui.toast('Allow pop-ups for this site to print.', 'error'); return; }
    const fontCss = `@font-face { font-family: 'Plus Jakarta Sans'; font-weight: 200 800; src: url('${new URL((document.body.dataset.root || '') + 'assets/fonts/plus-jakarta-sans-latin-wght-normal.woff2', location.href).href}') format('woff2'); }`;
    w.document.write(`<!doctype html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>${fontCss}
      @page { size: ${r.width}mm ${r.height}mm; margin: 0; } html, body { margin: 0; padding: 0; } ${CSS}
      .lp { page-break-after: always; break-after: page; } .lp:last-child { page-break-after: auto; break-after: auto; }
      @media screen { body { background: #888; } .lp { margin: 10px auto; box-shadow: 0 2px 8px rgba(0,0,0,.3); } }
      </style></head><body>${r.pages.join('')}<script>document.fonts.ready.then(function(){setTimeout(function(){window.focus();window.print();},150);});<\/script></body></html>`);
    w.document.close();
  }

  /** The data as a CSV file Excel opens: column headings, then one line for each row. */
  function csv(name, data) {
    const cols = data.columns || [];
    const cell = (v) => { const s = v == null ? '' : String(v); return /[",\r\n]/.test(s) || /^[=+\-@]/.test(s) ? '"' + s.replace(/"/g, '""').replace(/^([=+\-@])/, "'$1") + '"' : s; };
    const text = '\ufeff' + [cols.map((c) => cell(c.label)).join(','), ...(data.rows || []).map((r) => r.map((v, i) => cell(cols[i] && (cols[i].type === 'date' || cols[i].type === 'datetime') ? fmt(v, cols[i].type) : v)).join(','))].join('\r\n') + '\r\n';
    const a = document.createElement('a');
    a.href = URL.createObjectURL(new Blob([text], { type: 'text/csv;charset=utf-8' }));
    a.download = String(name || 'report').replace(/[^\w\- ]+/g, '').trim().replace(/\s+/g, '-') + '.csv';
    document.body.appendChild(a); a.click(); setTimeout(() => { URL.revokeObjectURL(a.href); a.remove(); }, 500);
  }

  const FUNCTIONS = [
    ['sum(Amount)', 'Total of a field in the group (group bands), on the page (page footer) or in the whole report'], ['count()', 'Number of rows'], ['avg(x) · min(x) · max(x)', 'Average, lowest, highest'],
    ['distinct(Uhid)', 'Number of different values'], ['running(Amount)', 'Running total up to this row'], ['rownum()', 'Row number'], ['page() · pages()', 'Page number, number of pages'],
    ['if(Amount > 0, "Due", "Paid")', 'Choose a value'], ['coalesce(Mobile, "-")', 'First value that is not empty'], ['Qty * Rate', 'Arithmetic: + - * / %'],
    ['FirstName & " " & LastName', 'Join texts'], ['format(Amount, "money")', 'money, number:2, percent, date, datetime, dd-MMM-yyyy'], ['words(NetAmount)', 'Amount in words (rupees)'],
    ['age(DateOfBirth)', 'Age, e.g. 34 Y'], ['upper(x) · proper(x) · left(x, 3)', 'Text functions'], ['param("Doctor")', 'The answer to a question'],
    ['$hospital · $address · $phone · $gstin · $printedby · $printedat', 'Hospital and printing details']
  ];

  H.layout = { PAGES, PAGE_NAMES, BAND_NAMES, blank, paper, render, print, doc, csv, fmt, evaluate, check, compile, fill, CSS, FUNCTIONS, common, rowsOf };
})();
