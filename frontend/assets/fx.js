/*
 * Studio runtime: draws a designed form from its definition, reads and checks the values.
 * Used by the form designer (canvas preview and "Try it") and by the form screen (framework/form.html).
 * The same rules are applied again on the server (Framework/FormRules.cs).
 *
 *   HMIS.fx.TYPES                    field types: { id, name, group, hasValue, ... }
 *   HMIS.fx.render(el, def, opts)    → controller { values(), set(data), check(), reset(), on(fn) }
 *   HMIS.fx.display(field, value)    a value as text (for lists and printing)
 *   HMIS.fx.evaluate(formula, vals)  works out a calculated field; null when an input is missing
 *   HMIS.fx.keyFrom(label, taken)    a data name from a label (users never type it)
 *   HMIS.fx.sources()                lists, doctors and departments used by option fields (cached)
 *   HMIS.fx.dlItems(code, opts)      choices from a Studio data list (a query on the server): { q, parent, codes, limit }
 *   HMIS.fx.loadNames(def, rows)     fetches the names of data-list codes saved in records (before printing or export)
 *
 * Definition: { sections: [{ id, title, fields: [field] }] }
 * Field: { id, key, label, type, w (1-12), required, help, placeholder, maxLength, min, max, decimals, unit,
 *          list (a Lists-and-codes type) | options [{ code, name }] | dataList (a data list code), parentKey (filter by),
 *          multiple, minChars (Type and search), formula, noFuture, noPast, defaultToday,
 *          showIf { key, value }, inList, searchable, text (heading and note), columns [field] (table) }
 * Values: select / radio = code, multi = [code], search = { code, name } or [{ code, name }] when multiple.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  const { $, $$, esc, api } = H;

  const TYPES = [
    { id: 'text', name: 'Text', group: 'Basic', hasValue: true, w: 3 },
    { id: 'textarea', name: 'Long text', group: 'Basic', hasValue: true, w: 6 },
    { id: 'number', name: 'Number', group: 'Basic', hasValue: true, w: 2 },
    { id: 'date', name: 'Date', group: 'Basic', hasValue: true, w: 2 },
    { id: 'time', name: 'Time', group: 'Basic', hasValue: true, w: 2 },
    { id: 'datetime', name: 'Date and time', group: 'Basic', hasValue: true, w: 3 },
    { id: 'yesno', name: 'Tick box', group: 'Basic', hasValue: true, w: 2 },
    { id: 'select', name: 'Drop-down', group: 'Choice', hasValue: true, w: 3, options: true },
    { id: 'radio', name: 'Buttons (pick one)', group: 'Choice', hasValue: true, w: 4, options: true },
    { id: 'multi', name: 'Tick list (pick many)', group: 'Choice', hasValue: true, w: 6, options: true },
    { id: 'search', name: 'Type and search', group: 'Choice', hasValue: true, w: 4, options: true },
    { id: 'mobile', name: 'Mobile number', group: 'Contact', hasValue: true, w: 2 },
    { id: 'email', name: 'Email', group: 'Contact', hasValue: true, w: 3 },
    { id: 'patient', name: 'Patient', group: 'Hospital', hasValue: true, w: 6 },
    { id: 'doctor', name: 'Doctor', group: 'Hospital', hasValue: true, w: 3 },
    { id: 'department', name: 'Department', group: 'Hospital', hasValue: true, w: 3 },
    { id: 'employee', name: 'Employee', group: 'Hospital', hasValue: true, w: 4 },
    { id: 'calc', name: 'Calculated', group: 'Special', hasValue: true, w: 2 },
    { id: 'grid', name: 'Table (rows)', group: 'Special', hasValue: true, w: 12 },
    { id: 'heading', name: 'Heading', group: 'Layout', hasValue: false, w: 12 },
    { id: 'note', name: 'Note', group: 'Layout', hasValue: false, w: 12 }
  ];
  /** Column types allowed inside a table field. */
  const GRID_TYPES = ['text', 'number', 'date', 'select', 'yesno'];
  const typeOf = (id) => TYPES.find((t) => t.id === id) || TYPES[0];
  /** Field types whose value can filter a data list ("filter by"). */
  const PARENT_TYPES = ['select', 'radio', 'search', 'doctor', 'department', 'employee', 'patient', 'text', 'number', 'date'];
  const MAX = { text: 200, textarea: 2000, gridRows: 100 };

  /* ------------------------------------------------------------------ data names */
  function keyFrom(label, taken) {
    let stem = String(label || '').toLowerCase().replace(/[^a-z0-9]+/g, '_').replace(/^_+|_+$/g, '').slice(0, 30).replace(/_+$/, '');
    if (!stem || !/^[a-z]/.test(stem)) stem = 'f_' + (stem || 'field');
    let k = stem;
    for (let n = 2; taken && taken.has(k); n++) k = stem + '_' + n;
    return k;
  }
  const allFields = (def) => (def.sections || []).flatMap((s) => s.fields || []);

  /* ------------------------------------------------------------------ formula */
  /** + - * / and brackets over numbers and {data_name}. Returns null when an input is empty or the sum is undefined. */
  function evaluate(formula, vals) {
    const src = String(formula || '');
    if (!src.trim()) return null;
    let missing = false;
    const text = src.replace(/\{([a-z0-9_]+)\}/g, (_, k) => {
      const v = vals[k];
      const n = typeof v === 'number' ? v : (v === '' || v == null ? NaN : Number(v));
      if (!Number.isFinite(n)) { missing = true; return '0'; }
      return '(' + n + ')';
    });
    if (missing) return null;
    let i = 0;
    const peek = () => { while (text[i] === ' ') i++; return text[i]; };
    const fail = () => { throw new Error('Formula is not valid'); };
    function expr() { let v = term(); for (;;) { const c = peek(); if (c === '+') { i++; v += term(); } else if (c === '-') { i++; v -= term(); } else return v; } }
    function term() { let v = factor(); for (;;) { const c = peek(); if (c === '*') { i++; v *= factor(); } else if (c === '/') { i++; const d = factor(); v = d === 0 ? NaN : v / d; } else return v; } }
    function factor() {
      const c = peek();
      if (c === '-') { i++; return -factor(); }
      if (c === '(') { i++; const v = expr(); if (peek() !== ')') fail(); i++; return v; }
      const m = /^\d+(\.\d+)?/.exec(text.slice(i));
      if (!m) fail();
      i += m[0].length;
      return Number(m[0]);
    }
    const v = expr();
    if (peek() !== undefined) fail();
    return Number.isFinite(v) ? v : null;
  }
  /** Checks a formula against the form's number fields. Returns an error message or ''. */
  function checkFormula(formula, numberKeys) {
    const refs = Array.from(String(formula || '').matchAll(/\{([a-z0-9_]+)\}/g)).map((m) => m[1]);
    if (!String(formula || '').trim()) return 'Enter the formula';
    const bad = refs.find((k) => !numberKeys.includes(k));
    if (bad) return `{${bad}} is not a number field on this form`;
    if (/[^0-9+\-*/().\s{}a-z_]/.test(formula)) return 'Use only numbers, fields, + - * / and brackets';
    const sample = {}; numberKeys.forEach((k) => { sample[k] = 7; });
    try { evaluate(formula, sample); } catch (e) { return e.message; }
    return '';
  }
  const round = (v, d) => (v == null ? null : Math.round(v * 10 ** d) / 10 ** d);

  /* ------------------------------------------------------------------ option sources */
  let sourcesP = null;
  function sources() {
    if (!sourcesP) {
      sourcesP = Promise.all([
        api.get('/api/fx/lookups').catch(() => ({})),
        api.get('/api/fx/pick/doctors').catch(() => []),
        api.get('/api/departments').catch(() => [])
      ]).then(([lookups, doctors, departments]) => ({ lookups, doctors, departments: departments.filter((d) => d.active !== false) }));
    }
    return sourcesP;
  }
  /* ------------------------------------------------------------------ data lists (choices from the database) */
  const DL_NAMES = {};   // data list code → { code: name }, filled as choices are loaded
  function rememberNames(code, items) { const m = DL_NAMES[code] || (DL_NAMES[code] = {}); (items || []).forEach((i) => { m[i.code] = i.name; }); }
  /** Choices from a data list. opts: { q (typed text), parent (filter value), codes (look up these), limit }. */
  async function dlItems(code, opts = {}) {
    const p = new URLSearchParams({ code });
    if (opts.q) p.set('q', opts.q);
    if (opts.parent != null && opts.parent !== '') p.set('parent', String(opts.parent));
    if (opts.codes) p.set('codes', JSON.stringify(opts.codes));
    p.set('limit', String(opts.limit || 50));
    const items = await api.get('/api/fx/datalists/items?' + p.toString());
    rememberNames(code, items);
    return items;
  }
  /** Names for the data-list codes held in saved records, so display() and printing show names. */
  async function loadNames(def, rows) {
    const want = {};
    allFields(def).forEach((f) => {
      if (!f.dataList || !['select', 'radio', 'multi'].includes(f.type)) return;
      (rows || []).forEach((r) => {
        const v = r && r.data ? r.data[f.key] : (r || {})[f.key];
        (Array.isArray(v) ? v : [v]).forEach((c) => { if (c != null && c !== '' && !(DL_NAMES[f.dataList] || {})[c]) (want[f.dataList] = want[f.dataList] || new Set()).add(String(c)); });
      });
    });
    await Promise.all(Object.entries(want).map(async ([code, set]) => {
      const all = [...set];
      for (let i = 0; i < all.length; i += 500) { try { await dlItems(code, { codes: all.slice(i, i + 500), limit: 1000 }); } catch { /* names stay as codes */ } }
    }));
  }
  /** A value as the text passed to a data list's @parent. */
  function parentValue(v) {
    if (v == null || v === '') return null;
    if (Array.isArray(v)) return null;
    if (typeof v === 'object') { const x = v.code ?? v.id ?? v.uhid; return x == null ? null : String(x); }
    return String(v);
  }
  const knownNames = (code) => Object.entries(DL_NAMES[code] || {}).map(([c, n]) => ({ code: c, name: n }));
  const optionsOf = (f, src) => (f.dataList ? ((src && src.dl && src.dl[f.key]) || knownNames(f.dataList))
    : f.list ? ((src && src.lookups[f.list]) || []) : (f.options || []));

  /* ------------------------------------------------------------------ display */
  function display(f, v, src) {
    if (v == null || v === '' || (Array.isArray(v) && !v.length)) return '';
    switch (f.type) {
      case 'select': case 'radio': { const o = optionsOf(f, src).find((x) => x.code === v); return o ? o.name : String(v); }
      case 'multi': return v.map((c) => { const o = optionsOf(f, src).find((x) => x.code === c); return o ? o.name : c; }).join(', ');
      case 'search': return (Array.isArray(v) ? v : [v]).map((x) => (x && typeof x === 'object' ? x.name || x.code : String(x))).join(', ');
      case 'yesno': return v ? 'Yes' : 'No';
      case 'date': return H.fmtDate(v);
      case 'datetime': return H.fmtDate(String(v).slice(0, 10)) + ' ' + String(v).slice(11, 16);
      case 'number': case 'calc': return String(v) + (f.unit ? ' ' + f.unit : '');
      case 'patient': return v.name ? `${v.name} (${v.uhid})` : v.uhid;
      case 'doctor': case 'department': case 'employee': return v.name || String(v.id);
      case 'grid': return v.length + (v.length === 1 ? ' row' : ' rows');
      default: return String(v);
    }
  }

  /* ------------------------------------------------------------------ show-if */
  function visible(f, vals) {
    if (!f.showIf || !f.showIf.key) return true;
    const v = vals[f.showIf.key], want = f.showIf.value;
    if (Array.isArray(v)) return v.some((x) => (x && typeof x === 'object' ? String(x.code) : x) === want);
    if (typeof v === 'boolean') return String(v) === String(want);
    if (v && typeof v === 'object') return String(v.code ?? v.id ?? '') === String(want);
    return v != null && String(v) === String(want);
  }

  /* ------------------------------------------------------------------ checking values */
  const MOBILE = /^[6-9]\d{9}$/, EMAIL = /^[^\s@]+@[^\s@]+\.[^\s@]{2,}$/;
  const isEmpty = (v) => v == null || v === '' || (Array.isArray(v) && v.length === 0) || v === false;

  /** One field's value. Returns an error message or ''. */
  function checkValue(f, v, src) {
    if (isEmpty(v)) {
      if (!f.required) return '';
      if (f.type === 'yesno') return 'Tick this box';
      if (f.type === 'grid') return 'Add at least one row';
      const pick = ['select', 'radio', 'multi', 'search', 'patient', 'doctor', 'department', 'employee'].includes(f.type);
      return (pick ? 'Choose ' : 'Enter ') + String(f.label || '').toLowerCase();
    }
    switch (f.type) {
      case 'text': case 'textarea': {
        const max = Math.min(Number(f.maxLength) || MAX[f.type], MAX[f.type]);
        return String(v).length > max ? `Use at most ${max} characters` : '';
      }
      case 'number': {
        const n = Number(v);
        if (!Number.isFinite(n)) return 'Enter a number';
        if (f.min !== '' && f.min != null && n < Number(f.min)) return `Must be at least ${f.min}`;
        if (f.max !== '' && f.max != null && n > Number(f.max)) return `Must be at most ${f.max}`;
        const d = Number(f.decimals) || 0;
        if (Math.abs(round(n, d) - n) > 1e-9) return d ? `Use at most ${d} decimal places` : 'Enter a whole number';
        return '';
      }
      case 'date': {
        if (!/^\d{4}-\d{2}-\d{2}$/.test(v)) return 'Enter a date';
        if (f.noFuture && v > H.today()) return 'Cannot be in the future';
        if (f.noPast && v < H.today()) return 'Cannot be in the past';
        return '';
      }
      case 'time': return /^([01]\d|2[0-3]):[0-5]\d$/.test(v) ? '' : 'Enter a time as HH:MM';
      case 'datetime': return /^\d{4}-\d{2}-\d{2}T([01]\d|2[0-3]):[0-5]\d$/.test(v) ? '' : 'Enter a date and time';
      case 'mobile': return MOBILE.test(v) ? '' : 'Enter a 10-digit mobile number';
      case 'email': return EMAIL.test(v) ? '' : 'Enter a valid email address';
      // Data-list choices are checked on the server (the list may be long and filtered).
      case 'select': case 'radio': return !src || f.dataList || f.list && !src.lookups[f.list] || optionsOf(f, src).some((o) => o.code === v) ? '' : 'Choose from the list';
      case 'multi': return !src || f.dataList || f.list && !src.lookups[f.list] || v.every((c) => optionsOf(f, src).some((o) => o.code === c)) ? '' : 'Choose from the list';
      case 'search': return '';
      case 'grid': {
        if (v.length > MAX.gridRows) return `At most ${MAX.gridRows} rows`;
        for (let r = 0; r < v.length; r++) {
          for (const c of f.columns || []) {
            const m = checkValue(c, v[r][c.key], src);
            if (m) return `Row ${r + 1}, ${c.label}: ${m.charAt(0).toLowerCase() + m.slice(1)}`;
          }
        }
        return '';
      }
      default: return '';
    }
  }

  /* ------------------------------------------------------------------ drawing */
  const wClass = (f) => 'w' + Math.min(12, Math.max(1, Number(f.w) || typeOf(f.type).w));
  const nowLocal = () => { const d = new Date(); return new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16); };

  const optionHtml = (list) => list.map((o) => `<option value="${esc(o.code)}">${esc(o.name)}</option>`).join('');
  const radioHtml = (id, list) => list.map((o) => `<label><input type="radio" name="${id}" value="${esc(o.code)}"><span>${esc(o.name)}</span></label>`).join('');
  const checksHtml = (list) => list.map((o) => `<label class="check"><input type="checkbox" value="${esc(o.code)}"> ${esc(o.name)}</label>`).join('');

  /**
   * "Type and search" box: type a few letters, pick from the matches (from a data list on the server, or from the
   * field's own choices). Single choice shows as a chip with ×; multiple choices as a row of chips.
   */
  function searchPicker(el, f, src, opts) {
    const multiple = !!f.multiple;
    const min = Number(f.minChars) || (f.dataList ? 2 : 0);
    const hint = f.placeholder || (min ? `Type ${min > 1 ? min + ' letters' : 'a letter'} to search` : 'Type to search, or pick');
    el.classList.add('fx-search');
    el.innerHTML = `<div class="fx-box"><span class="fx-chips"></span><input id="${opts.id}" type="search" autocomplete="off" aria-labelledby="${opts.labelId}" aria-autocomplete="list" placeholder="${esc(hint)}"></div>
      <div class="pp-results" hidden role="listbox"></div>`;
    const input = $('input', el), chips = $('.fx-chips', el), box = $('.pp-results', el);
    let value = multiple ? [] : null, hits = [], active = 0, seq = 0, parent = null;
    const fire = () => { if (opts.onChange) opts.onChange(); };
    const drawChips = () => {
      const list = multiple ? value : (value ? [value] : []);
      chips.innerHTML = list.map((v, i) => `<span class="fx-chip" title="${esc(v.name)}"><span>${esc(v.name)}</span><button type="button" data-x="${i}" aria-label="Remove ${esc(v.name)}" title="Remove">×</button></span>`).join('');
      input.hidden = !multiple && !!value;
      el.classList.toggle('has-value', list.length > 0);
    };
    // The list floats over the page (position: fixed) so a dialog's or card's scroll area cannot cut it off.
    const place = () => {
      if (box.hidden) return;
      const r = $('.fx-box', el).getBoundingClientRect();
      if (r.bottom < 0 || r.top > innerHeight) { box.hidden = true; return; }
      const below = innerHeight - r.bottom - 8, above = r.top - 8;
      const up = below < 180 && above > below;
      box.style.left = Math.max(4, Math.min(r.left, innerWidth - Math.max(r.width, 240) - 4)) + 'px';
      box.style.width = Math.max(r.width, 240) + 'px';
      box.style.maxHeight = Math.max(120, Math.min(280, up ? above : below)) + 'px';
      if (up) { box.style.top = 'auto'; box.style.bottom = (innerHeight - r.top + 2) + 'px'; }
      else { box.style.bottom = 'auto'; box.style.top = (r.bottom + 2) + 'px'; }
    };
    let watching = false;
    const watch = (on) => {
      if (on === watching) return;
      watching = on;
      window[on ? 'addEventListener' : 'removeEventListener']('scroll', place, true);
      window[on ? 'addEventListener' : 'removeEventListener']('resize', place);
    };
    const draw = (msg) => {
      box.hidden = false; watch(true); requestAnimationFrame(place); place();
      if (msg) { box.innerHTML = `<div class="pp-none">${esc(msg)}</div>`; return; }
      box.innerHTML = hits.length ? hits.map((h, i) => `<button type="button" class="pp-hit ${i === active ? 'active' : ''}" data-i="${i}" role="option">
          <strong>${esc(h.name)}</strong>${h.info ? ` <span class="pp-meta">${esc(h.info)}</span>` : ''}${multiple && value.some((x) => x.code === h.code) ? ' <span class="pp-meta">· picked</span>' : ''}</button>`).join('')
        : '<div class="pp-none">Nothing matches.</div>';
    };
    const choose = (h) => {
      if (!h) return;
      const v = { code: String(h.code), name: h.name };
      if (multiple) { if (!value.some((x) => x.code === v.code)) value = value.concat([v]); } else value = v;
      input.value = ''; box.hidden = true; drawChips(); fire();
      if (multiple) input.focus();
    };
    const local = (q) => {
      const t = q.toLowerCase();
      return optionsOf(f, src).filter((o) => !t || o.name.toLowerCase().includes(t) || String(o.code).toLowerCase().includes(t)).slice(0, 30);
    };
    const run = H.debounce(async () => {
      const q = input.value.trim();
      if (q.length < min) { if (q.length) draw(`Type at least ${min} letters`); else box.hidden = true; return; }
      const my = ++seq;
      if (!f.dataList) { hits = local(q); active = 0; draw(); return; }
      try {
        const r = await dlItems(f.dataList, { q, parent, limit: 20 });
        if (my !== seq) return;
        hits = r; active = 0; draw();
      } catch (ex) { if (my === seq) draw(ex.message); }
    }, 220);
    input.addEventListener('input', run);
    input.addEventListener('focus', () => { if (input.value.trim().length >= min) run(); });
    input.addEventListener('keydown', (e) => {
      if (e.key === 'Backspace' && !input.value && multiple && value.length) { value = value.slice(0, -1); drawChips(); fire(); return; }
      if (box.hidden) { if (e.key === 'ArrowDown' && input.value.trim().length >= min) { e.preventDefault(); run(); } return; }
      if (e.key === 'ArrowDown') { e.preventDefault(); active = Math.min(hits.length - 1, active + 1); draw(); }
      else if (e.key === 'ArrowUp') { e.preventDefault(); active = Math.max(0, active - 1); draw(); }
      else if (e.key === 'Enter' && hits[active]) { e.preventDefault(); choose(hits[active]); }
      else if (e.key === 'Escape') { e.stopPropagation(); box.hidden = true; }
    });
    box.addEventListener('mousedown', (e) => { const b = e.target.closest('[data-i]'); if (b) { e.preventDefault(); choose(hits[Number(b.dataset.i)]); } });
    input.addEventListener('blur', () => setTimeout(() => { box.hidden = true; watch(false); }, 150));
    chips.addEventListener('click', (e) => {
      const b = e.target.closest('[data-x]'); if (!b || b.disabled) return;
      const i = Number(b.dataset.x);
      value = multiple ? value.filter((_, j) => j !== i) : null;
      drawChips(); fire();
      if (!input.hidden) input.focus();
    });
    const norm = (x) => (x && typeof x === 'object' && x.code != null && x.code !== '' ? { code: String(x.code), name: x.name || String(x.code) } : null);
    drawChips();
    return {
      get value() { return multiple ? value.slice() : value; },
      set(v) {
        const list = (Array.isArray(v) ? v : [v]).map(norm).filter(Boolean);
        value = multiple ? list : (list[0] || null);
        input.value = ''; box.hidden = true; drawChips();
      },
      clear(silent) { input.value = ''; box.hidden = true; value = multiple ? [] : null; drawChips(); if (!silent) fire(); },
      set parent(p) { parent = p; }
    };
  }

  function controlHtml(f, id, src) {
    const ph = f.placeholder ? ` placeholder="${esc(f.placeholder)}"` : '';
    switch (f.type) {
      case 'text': return `<input id="${id}" type="text" maxlength="${Math.min(Number(f.maxLength) || MAX.text, MAX.text)}" autocomplete="off"${ph}>`;
      case 'textarea': return `<textarea id="${id}" rows="2" maxlength="${Math.min(Number(f.maxLength) || MAX.textarea, MAX.textarea)}"${ph}></textarea>`;
      case 'number': return f.unit ? `<div class="prefix fx-unit"><input id="${id}" type="text" inputmode="decimal" autocomplete="off"${ph}><span class="addon">${esc(f.unit)}</span></div>`
        : `<input id="${id}" type="text" inputmode="decimal" autocomplete="off"${ph}>`;
      case 'calc': return `<div class="prefix fx-unit"><input id="${id}" type="text" readonly tabindex="-1" placeholder="Worked out">${f.unit ? `<span class="addon">${esc(f.unit)}</span>` : ''}</div>`;
      case 'date': return `<input id="${id}" type="date"${f.noFuture ? ` max="${H.today()}"` : ''}${f.noPast ? ` min="${H.today()}"` : ''}>`;
      case 'time': return `<input id="${id}" type="time">`;
      case 'datetime': return `<input id="${id}" type="datetime-local">`;
      case 'mobile': return `<div class="prefix"><span class="addon">+91</span><input id="${id}" type="tel" inputmode="numeric" maxlength="10" autocomplete="off"${ph}></div>`;
      case 'email': return `<input id="${id}" type="email" maxlength="120" autocomplete="off"${ph}>`;
      case 'yesno': return `<label class="check fx-yes"><input id="${id}" type="checkbox"> ${esc(f.placeholder || 'Yes')}</label>`;
      case 'select': return `<select id="${id}"><option value="">${esc(f.dataList ? 'Loading…' : f.placeholder || 'Select')}</option>${f.dataList ? '' : optionHtml(optionsOf(f, src))}</select>`;
      case 'radio': return `<div class="seg fx-seg" role="radiogroup" id="${id}">${f.dataList ? '<span class="help">Loading…</span>' : radioHtml(id, optionsOf(f, src))}</div>`;
      case 'multi': return `<div class="checks fx-multi" id="${id}">${f.dataList ? '<span class="help">Loading…</span>' : checksHtml(optionsOf(f, src))}</div>`;
      case 'doctor': return `<select id="${id}"><option value="">Select doctor</option>${(src ? src.doctors : []).map((d) => `<option value="${d.id}">${esc(d.name)}${d.departmentName ? ' · ' + esc(d.departmentName) : ''}</option>`).join('')}</select>`;
      case 'department': return `<select id="${id}"><option value="">Select department</option>${(src ? src.departments : []).map((d) => `<option value="${d.id}">${esc(d.name)}</option>`).join('')}</select>`;
      case 'employee': return `<div id="${id}" class="fx-emp"></div>`;
      case 'search': return `<div id="${id}" class="fx-search"></div>`;
      case 'patient': return `<div id="${id}" class="fx-pp"></div>`;
      default: return '';
    }
  }

  function gridHtml(f, id) {
    const cols = f.columns || [];
    return `<div class="fx-grid" id="${id}"><table class="data edit"><thead><tr><th class="n" style="width:34px">#</th>${cols.map((c) => `<th>${esc(c.label)}${c.required ? ' <span class="req">*</span>' : ''}</th>`).join('')}<th style="width:34px"></th></tr></thead><tbody></tbody></table>
      <button type="button" class="btn btn-sm fx-add-row">${H.icon('plus')} Add row</button></div>`;
  }
  function gridCell(c, v, src) {
    switch (c.type) {
      case 'number': return `<input data-c="${esc(c.key)}" type="text" inputmode="decimal" value="${esc(v ?? '')}">`;
      case 'date': return `<input data-c="${esc(c.key)}" type="date" value="${esc(v ?? '')}">`;
      case 'yesno': return `<input data-c="${esc(c.key)}" type="checkbox" ${v ? 'checked' : ''} style="width:auto">`;
      case 'select': return `<select data-c="${esc(c.key)}"><option value=""></option>${optionsOf(c, src).map((o) => `<option value="${esc(o.code)}" ${o.code === v ? 'selected' : ''}>${esc(o.name)}</option>`).join('')}</select>`;
      default: return `<input data-c="${esc(c.key)}" type="text" maxlength="${MAX.text}" value="${esc(v ?? '')}">`;
    }
  }

  /**
   * Draws the form into el. opts: { src (from sources()), readonly, idPrefix }.
   * Returns a controller.
   */
  function render(el, def, opts = {}) {
    const src = opts.src || null;
    const dl = {};   // data-list choices loaded for this form, by field data name
    const pre = opts.idPrefix || 'fx';
    const fields = allFields(def);
    const ctl = {};          // key → { f, el (wrapper), get(), set(v) }
    const listeners = [];
    el.classList.add('fx-form');
    el.innerHTML = (def.sections || []).map((s, si) => `<section class="form-section fx-section" data-s="${si}">
        ${s.title ? `<header><h2>${esc(s.title)}</h2></header>` : ''}
        <div class="fields">${(s.fields || []).map((f) => {
          const id = `${pre}-${f.key}`;
          if (f.type === 'heading') return `<div class="subhead fx-heading" data-k="${esc(f.key)}">${esc(f.text || f.label)}</div>`;
          if (f.type === 'note') return `<div class="fx-note" style="grid-column:span ${wClass(f).slice(1)}" data-k="${esc(f.key)}">${esc(f.text || f.label)}</div>`;
          if (f.type === 'patient') return `<div class="fx-pp-host" style="grid-column:span ${wClass(f).slice(1)}" data-k="${esc(f.key)}"><div class="fx-pp" id="${id}"></div><span class="err fx-pp-err" role="alert"></span></div>`;
          const lbl = f.type === 'radio' || f.type === 'multi' || f.type === 'grid' || f.type === 'employee' || f.type === 'search' ? `<span class="label" id="${id}-l">${esc(f.label)}${f.required ? ' <span class="req">*</span>' : ''}</span>`
            : `<label for="${id}">${esc(f.label)}${f.required ? ' <span class="req">*</span>' : ''}</label>`;
          return `<div class="field ${wClass(f)} fx-f-${f.type}" data-k="${esc(f.key)}">${lbl}${f.type === 'grid' ? gridHtml(f, id) : controlHtml(f, id, src)}
            ${f.help ? `<span class="help">${esc(f.help)}</span>` : ''}<span class="err" role="alert"></span></div>`;
        }).join('')}</div></section>`).join('');

    const changed = () => { refresh(); cascade(true); listeners.forEach((fn) => fn()); };
    const dlSrc = () => Object.assign({ lookups: {} }, src || {}, { dl });

    fields.forEach((f) => {
      if (!typeOf(f.type).hasValue) return;
      const wrap = $(`[data-k="${CSS.escape(f.key)}"]`, el);
      const id = `${pre}-${f.key}`;
      const c = { f, el: wrap };
      const input = $('#' + CSS.escape(id), el);
      switch (f.type) {
        case 'yesno':
          c.get = () => input.checked; c.set = (v) => { input.checked = !!v; }; break;
        case 'number':
          c.get = () => { const t = input.value.trim(); if (!t) return null; const n = Number(t); return Number.isFinite(n) ? n : t; };
          c.set = (v) => { input.value = v == null ? '' : String(v); }; break;
        case 'calc':
          c.get = () => { const t = input.value; return t === '' ? null : Number(t); };
          c.set = () => {}; c.calc = input; break;
        case 'radio':
          c.get = () => { const r = $('input:checked', input); return r ? r.value : ''; };
          c.set = (v) => { $$('input', input).forEach((r) => { r.checked = r.value === v; }); }; break;
        case 'multi':
          c.get = () => $$('input:checked', input).map((x) => x.value);
          c.set = (v) => { const s = new Set(v || []); $$('input', input).forEach((x) => { x.checked = s.has(x.value); }); }; break;
        case 'doctor': case 'department': {
          const list = src ? (f.type === 'doctor' ? src.doctors : src.departments) : [];
          c.get = () => { const id_ = Number(input.value); const d = list.find((x) => x.id === id_); return d ? { id: d.id, name: d.name } : null; };
          c.set = (v) => {
            if (v && v.id && !list.some((x) => x.id === v.id)) input.insertAdjacentHTML('beforeend', `<option value="${v.id}">${esc(v.name || v.id)}</option>`);
            input.value = v && v.id ? String(v.id) : '';
          };
          if (!list.length && f.type === 'doctor') c.get = () => (input.value ? { id: Number(input.value), name: input.selectedOptions[0].textContent } : null);
          break;
        }
        case 'search': {
          const pick = searchPicker(input, f, dlSrc(), { id: id + '-q', labelId: id + '-l', onChange: changed });
          c.get = () => pick.value;
          c.set = (v) => pick.set(v);
          c.picker = pick;
          // A new filter value (e.g. another department) clears what was picked when the user made the change.
          c.reload = (pv, user) => { pick.parent = pv; if (user) pick.clear(); };
          break;
        }
        case 'employee': {
          if (H.staff) {
            const pick = H.staff.employeePicker(input, { id: id + '-q', onChange: changed });
            c.get = () => (pick.value ? { id: pick.value.id, name: pick.value.name } : null);
            c.set = (v) => pick.setFromRecord(v && v.id ? { id: v.id, name: v.name, code: v.code || '' } : null);
            c.picker = pick;
          } else { c.get = () => null; c.set = () => {}; }
          break;
        }
        case 'patient': {
          if (H.opd) {
            const pick = H.opd.patientPicker(input, { label: f.label + (f.required ? ' *' : ''), onChange: changed });
            c.get = () => (pick.value ? { uhid: pick.value.uhid, name: H.fullName(pick.value) } : null);
            c.set = (v) => pick.set(v && v.uhid ? v.uhid : null);
            c.picker = pick;
          } else { c.get = () => null; c.set = () => {}; }
          break;
        }
        case 'grid': {
          const tbody = $('tbody', input);
          const rowHtml = (r, i) => `<tr><td class="n">${i + 1}</td>${(f.columns || []).map((col) => `<td>${gridCell(col, r[col.key], src)}</td>`).join('')}
            <td><button type="button" class="btn btn-ghost btn-sm fx-del-row" title="Remove this row" aria-label="Remove row ${i + 1}">${H.icon('trash')}</button></td></tr>`;
          const read = () => $$('tr', tbody).map((tr) => {
            const o = {};
            (f.columns || []).forEach((col) => {
              const x = $(`[data-c="${CSS.escape(col.key)}"]`, tr);
              if (col.type === 'yesno') o[col.key] = x.checked;
              else if (col.type === 'number') { const t = x.value.trim(); o[col.key] = t === '' ? null : (Number.isFinite(Number(t)) ? Number(t) : t); }
              else o[col.key] = x.value.trim();
            });
            return o;
          });
          const write = (rows) => { tbody.innerHTML = rows.map(rowHtml).join(''); };
          c.get = () => read().filter((o) => Object.values(o).some((v) => !isEmpty(v)));
          c.set = (v) => write(Array.isArray(v) ? v : []);
          $('.fx-add-row', input).addEventListener('click', () => {
            const rows = read();
            if (rows.length >= MAX.gridRows) return;
            rows.push({}); write(rows);
            const first = $('tr:last-child [data-c]', tbody); if (first) first.focus();
          });
          tbody.addEventListener('click', (e) => { const b = e.target.closest('.fx-del-row'); if (!b) return; const rows = read(); rows.splice(b.closest('tr').rowIndex - 1, 1); write(rows); changed(); });
          break;
        }
        default:
          c.get = () => input.value.trim(); c.set = (v) => { input.value = v == null ? '' : String(v); };
      }
      if (f.dataList && ['select', 'radio', 'multi'].includes(f.type)) attachDataList(c, f, input, id);
      ctl[f.key] = c;
    });

    /** Drop-down, buttons or tick list filled from a data list: loads after drawing and again when the filter field changes. */
    function attachDataList(c, f, input, id) {
      let items = [], want = f.type === 'multi' ? [] : null, seq = 0;
      const baseGet = c.get, baseSet = c.set;
      const draw = () => {
        if (f.type === 'select') input.innerHTML = `<option value="">${esc(f.placeholder || 'Select')}</option>${optionHtml(items)}`;
        else if (f.type === 'radio') input.innerHTML = items.length ? radioHtml(id, items) : '<span class="help">No choices</span>';
        else input.innerHTML = items.length ? checksHtml(items) : '<span class="help">No choices</span>';
        if (el.dataset.fxRo === '1' && f.type !== 'select') $$('input', input).forEach((x) => { x.disabled = true; });
      };
      const codesOf = (v) => (v == null || v === '' ? [] : Array.isArray(v) ? v : [v]);
      /** Shows saved codes even when they are no longer offered (inactive, or another filter). */
      const keepShown = (v) => {
        const miss = codesOf(v).filter((x) => !items.some((o) => o.code === x));
        if (miss.length) { items = items.concat(miss.map((code) => ({ code, name: (DL_NAMES[f.dataList] || {})[code] || code }))); draw(); }
      };
      c.set = (v) => { want = v; keepShown(v); baseSet(v); };
      input.addEventListener('change', () => { want = baseGet(); });
      c.reload = async (pv, user) => {
        const my = ++seq;
        if (f.type === 'select') input.innerHTML = '<option value="">Loading…</option>';
        try {
          const list = await dlItems(f.dataList, { parent: pv, limit: 1000 });
          if (my !== seq) return;
          items = list.slice(); dl[f.key] = items;
          draw();
          let v = want;
          if (user) {   // the user changed the filter: drop what the new list does not offer
            const ok = codesOf(v).filter((x) => items.some((o) => o.code === x));
            const nv = f.type === 'multi' ? ok : (ok[0] ?? null);
            const was = JSON.stringify(v ?? null);
            want = v = nv;
            baseSet(v);
            if (JSON.stringify(nv ?? null) !== was) changed();
          } else { keepShown(v); baseSet(v); }
        } catch (ex) {
          if (my !== seq) return;
          if (f.type === 'select') input.innerHTML = `<option value="">${esc(ex.message || 'The list could not be loaded')}</option>`;
          else input.innerHTML = `<span class="help">${esc(ex.message || 'The list could not be loaded')}</span>`;
        }
      };
      if (!f.parentKey) c.reload(null, false);
    }

    /** Passes each "filter by" field's value to the fields it filters; reloads them when it changes. */
    function cascade(user) {
      const vals = raw();
      Object.values(ctl).forEach((c) => {
        const f = c.f;
        if (!f.parentKey || !c.reload) return;
        const pv = parentValue(vals[f.parentKey]);
        if (c.parentNow === pv) return;
        const first = c.parentNow === undefined;
        c.parentNow = pv;
        c.reload(pv, user && !first);
      });
    }

    el.addEventListener('input', changed);
    el.addEventListener('change', changed);

    function raw() { const o = {}; Object.values(ctl).forEach((c) => { o[c.f.key] = c.get(); }); return o; }

    /** Shows or hides fields by their conditions and works out calculated fields. */
    function refresh() {
      const vals = raw();
      fields.forEach((f) => {
        const wrap = $(`[data-k="${CSS.escape(f.key)}"]`, el);
        if (wrap) wrap.hidden = !visible(f, vals);
      });
      Object.values(ctl).forEach((c) => {
        if (c.f.type !== 'calc') return;
        const v = round((() => { try { return evaluate(c.f.formula, vals); } catch { return null; } })(), Number(c.f.decimals ?? 2));
        c.calc.value = v == null ? '' : String(v);
        vals[c.f.key] = v;
      });
    }

    const api_ = {
      fields,
      /** Values of the visible fields, keyed by data name. */
      values() {
        refresh();
        const vals = raw(), out = {};
        fields.forEach((f) => { if (typeOf(f.type).hasValue && visible(f, vals)) out[f.key] = vals[f.key]; });
        return out;
      },
      set(data) {
        const d = data || {};
        Object.values(ctl).forEach((c) => c.set(d[c.f.key] ?? null));
        refresh();
        cascade(false);
        api_.clearErrors();
      },
      /** Fresh form with default values. */
      reset() {
        Object.values(ctl).forEach((c) => {
          const f = c.f;
          if ((f.type === 'date') && f.defaultToday) c.set(H.today());
          else if (f.type === 'datetime' && f.defaultToday) c.set(nowLocal());
          else if (f.type === 'grid') c.set([]);
          else if (f.type === 'patient' && c.picker) c.picker.clear ? c.picker.clear() : c.set(null);
          else if (f.type === 'employee' && c.picker) c.picker.clear(true);
          else c.set(f.type === 'multi' ? [] : null);
        });
        refresh();
        cascade(false);
        api_.clearErrors();
      },
      clearErrors() { $$('.invalid', el).forEach((x) => x.classList.remove('invalid')); $$('.fx-pp-err', el).forEach((x) => { x.textContent = ''; }); },
      /** Checks every visible field; marks the wrong ones. Returns { ok, errors: { key: message } }. */
      check() {
        api_.clearErrors();
        const vals = api_.values(), errors = {};
        Object.entries(vals).forEach(([k, v]) => {
          const m = checkValue(ctl[k].f, v, src);
          if (m) errors[k] = m;
        });
        api_.showErrors(errors);
        return { ok: !Object.keys(errors).length, errors, values: vals };
      },
      showErrors(errors) {
        let first = null;
        Object.entries(errors || {}).forEach(([k, m]) => {
          const c = ctl[k];
          if (!c) return;
          if (c.f.type === 'patient') { const e = $('.fx-pp-err', c.el); e.textContent = m; e.style.display = 'block'; }
          else { c.el.classList.add('invalid'); const e = $(':scope > .err', c.el); if (e) e.textContent = m; }
          if (!first) first = c.el;
        });
        if (first) { first.scrollIntoView({ block: 'nearest' }); const i = $('input:not([type=hidden]):not([readonly]), select, textarea', first); if (i) i.focus(); }
      },
      readonly(on) { el.dataset.fxRo = on ? '1' : ''; $$('input, select, textarea, button', el).forEach((x) => { x.disabled = !!on; }); },
      on(fn) { listeners.push(fn); }
    };
    api_.reset();
    if (opts.readonly) api_.readonly(true);
    return api_;
  }

  /* ------------------------------------------------------------------ checking a design */
  const KEY_RX = /^[a-z][a-z0-9_]{0,39}$/;
  /**
   * Checks a form design before it is published. lists = the Lists-and-codes types that exist.
   * previous = the last published definition (a field's type cannot change once records may hold it).
   * dataLists = codes of the active data lists (leave out to skip that check).
   * Returns a list of { fieldId, message }; empty when the design is fine.
   */
  function checkDefinition(def, lists, previous, dataLists) {
    const out = [];
    const add = (f, message) => out.push({ fieldId: f ? f.id : null, message });
    const secs = (def && def.sections) || [];
    if (!secs.length) add(null, 'Add at least one section');
    const fields = allFields(def || {});
    if (!fields.some((f) => typeOf(f.type).hasValue)) add(null, 'Add at least one field that takes a value');
    if (fields.length > 150) add(null, 'A form can have at most 150 fields');
    const keys = new Set();
    const prev = new Map(previous ? allFields(previous).map((f) => [f.key, f.type]) : []);
    const numberKeys = fields.filter((f) => f.type === 'number').map((f) => f.key);
    if (fields.filter((f) => f.type === 'patient').length > 1) add(fields.filter((f) => f.type === 'patient')[1], 'A form can have only one Patient field');
    const checkOptions = (f, where, inTable) => {
      if (f.dataList) {
        if (inTable) { add(f, `${where}: table columns cannot use a data list yet; pick a list in Lists and codes`); return; }
        if (f.list) add(f, `${where}: pick either a list or a data list, not both`);
        if (dataLists && !dataLists.includes(f.dataList)) add(f, `${where}: the data list ${f.dataList} does not exist or is inactive`);
        return;
      }
      if (f.list) { if (lists && !lists.includes(f.list)) add(f, `${where}: the list ${f.list} does not exist`); return; }
      const opts = f.options || [];
      if (!opts.length) add(f, `${where}: add the choices, or pick a list`);
      if (opts.some((o) => !String(o.name || '').trim())) add(f, `${where}: a choice has no name`);
      if (new Set(opts.map((o) => o.code)).size !== opts.length) add(f, `${where}: two choices are the same`);
    };
    fields.forEach((f) => {
      const where = f.label || '(no label)';
      if (!TYPES.some((t) => t.id === f.type)) { add(f, `${where}: unknown field type`); return; }
      if (!String(f.label || '').trim()) add(f, 'A field has no label');
      else if (f.label.length > 80) add(f, `${where}: label is longer than 80 characters`);
      if (!KEY_RX.test(f.key || '')) add(f, `${where}: data name is not valid`);
      else if (keys.has(f.key)) add(f, `${where}: two fields have the same data name`);
      keys.add(f.key);
      if (!(Number(f.w) >= 1 && Number(f.w) <= 12)) add(f, `${where}: width must be 1 to 12`);
      if (prev.has(f.key) && prev.get(f.key) !== f.type) add(f, `${where}: the type cannot change after publishing (saved records hold this field). Add a new field instead.`);
      if (typeOf(f.type).options) checkOptions(f, where, false);
      if (f.type === 'search' && f.minChars != null && !(f.minChars >= 1 && f.minChars <= 3)) add(f, `${where}: letters before searching must be 1 to 3`);
      if (f.parentKey) {
        const pf = fields.find((x) => x.key === f.parentKey);
        if (!f.dataList) add(f, `${where}: "filter by" works only with a data list`);
        else if (!pf || pf === f || !PARENT_TYPES.includes(pf.type) || (pf.type === 'search' && pf.multiple)) add(f, `${where}: "filter by" must point to another single-choice field on the form`);
        else if (pf.parentKey === f.key) add(f, `${where}: two fields cannot filter each other`);
      }
      if (f.type === 'number' && f.min !== '' && f.min != null && f.max !== '' && f.max != null && Number(f.min) > Number(f.max)) add(f, `${where}: lowest is more than highest`);
      if (f.type === 'calc') { const m = checkFormula(f.formula, numberKeys); if (m) add(f, `${where}: ${m}`); }
      if (f.type === 'grid') {
        const cols = f.columns || [];
        if (!cols.length) add(f, `${where}: add at least one column`);
        if (cols.length > 12) add(f, `${where}: at most 12 columns`);
        const ck = new Set();
        cols.forEach((c) => {
          if (!String(c.label || '').trim()) add(f, `${where}: a column has no name`);
          if (!GRID_TYPES.includes(c.type)) add(f, `${where}: column ${c.label} has a type tables cannot hold`);
          if (!KEY_RX.test(c.key || '') || ck.has(c.key)) add(f, `${where}: column ${c.label} has a data name that is not valid or is repeated`);
          ck.add(c.key);
          if (c.type === 'select') checkOptions(c, `${where} › ${c.label}`, true);
        });
      }
      if (f.showIf && f.showIf.key) {
        const t = fields.find((x) => x.key === f.showIf.key);
        if (!t || t === f || !typeOf(t.type).hasValue) add(f, `${where}: "show only when" points to a field that is not on the form`);
      }
    });
    return out;
  }

  /* ------------------------------------------------------------------ printing a record */
  function printHtml(form, rec, src) {
    const data = rec.data || {};
    const rows = (form.definition.sections || []).map((s) => {
      const items = (s.fields || []).filter((f) => f.type !== 'note' && (f.type === 'heading' || visible(f, data) && !isEmpty(data[f.key]) || f.type === 'yesno' && f.key in data));
      if (!items.length) return '';
      return `${s.title ? `<h2>${esc(s.title)}</h2>` : ''}<table class="kv">${items.map((f) => {
        if (f.type === 'heading') return `<tr><th colspan="2" class="sub">${esc(f.text || f.label)}</th></tr>`;
        if (f.type === 'grid') {
          const cols = f.columns || [];
          return `<tr><td colspan="2"><div class="gl">${esc(f.label)}</div><table class="grid"><thead><tr><th>#</th>${cols.map((c) => `<th>${esc(c.label)}</th>`).join('')}</tr></thead>
            <tbody>${data[f.key].map((r, i) => `<tr><td>${i + 1}</td>${cols.map((c) => `<td>${esc(display(c, r[c.key], src))}</td>`).join('')}</tr>`).join('')}</tbody></table></td></tr>`;
        }
        return `<tr><th>${esc(f.label)}</th><td>${esc(display(f, data[f.key], src)).replace(/\n/g, '<br>')}</td></tr>`;
      }).join('')}</table>`;
    }).join('');
    return `<!doctype html><html><head><meta charset="utf-8"><title>${esc(form.name)} ${esc(rec.recordNo)}</title><style>
      @page { size: A4; margin: 14mm 14mm 16mm; }
      body { font: 11pt/1.4 'Segoe UI', Arial, sans-serif; color: #111; margin: 0; }
      .hd { display: flex; justify-content: space-between; align-items: flex-end; border-bottom: 2px solid #111; padding-bottom: 6px; margin-bottom: 10px; }
      .hd h1 { font-size: 15pt; margin: 0; } .hd .h { font-size: 12pt; font-weight: 600; } .hd .r { text-align: right; font-size: 9.5pt; }
      h2 { font-size: 11.5pt; margin: 12px 0 4px; border-bottom: 1px solid #999; padding-bottom: 2px; }
      table.kv { width: 100%; border-collapse: collapse; } table.kv th { text-align: left; font-weight: 600; width: 32%; padding: 3px 8px 3px 0; vertical-align: top; color: #333; }
      table.kv td { padding: 3px 0; vertical-align: top; } table.kv th.sub { padding-top: 8px; color: #111; }
      table.grid { width: 100%; border-collapse: collapse; margin-top: 2px; font-size: 10pt; } table.grid th, table.grid td { border: 1px solid #999; padding: 2px 5px; text-align: left; }
      .gl { font-weight: 600; color: #333; margin-top: 4px; }
      .ft { margin-top: 18px; font-size: 9pt; color: #444; display: flex; justify-content: space-between; } .cx { color: #b00; font-weight: 700; }
    </style></head><body>
      ${H.brand.printHeader({ logoHeight: 12 })}<div class="hd"><div><h1>${esc(form.name)}</h1></div>
        <div class="r">${esc(rec.recordNo)}<br>${esc(H.fmtDateTime(rec.createdAt))}${rec.status === 'CANCELLED' ? '<br><span class="cx">CANCELLED</span>' : ''}</div></div>
      ${rows}
      <div class="ft"><span>Entered by ${esc(rec.createdBy)}${rec.updatedBy ? ' · last changed by ' + esc(rec.updatedBy) + ', ' + esc(H.fmtDateTime(rec.updatedAt)) : ''}</span><span>Printed ${esc(H.fmtDateTime(new Date().toISOString()))}</span></div>
    </body></html>`;
  }
  function print(form, rec, src) {
    const f = document.createElement('iframe');
    f.style.cssText = 'position:fixed;right:0;bottom:0;width:0;height:0;border:0';
    document.body.appendChild(f);
    f.srcdoc = printHtml(form, rec, src);
    f.onload = () => { f.contentWindow.focus(); f.contentWindow.print(); setTimeout(() => f.remove(), 60000); };
  }

  H.fx = { TYPES, GRID_TYPES, PARENT_TYPES, typeOf, keyFrom, allFields, evaluate, checkFormula, checkDefinition, sources, optionsOf, display, visible, checkValue, isEmpty, round, render, printHtml, print, MAX,
    dlItems, loadNames, rememberNames, parentValue };
})();
