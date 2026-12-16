/*
 * Laboratory helpers.
 *   HMIS.lab.STATUS, statusTag(s), flagTag(f), tube(sampleType, container)
 *   HMIS.lab.barcode(text)            Code 128 barcode as SVG markup
 *   HMIS.lab.printLabels(samples)     sample labels (50 x 25 mm), one per tube
 *   HMIS.lab.printReport(sheet)       the lab report (A4)
 *   HMIS.lab.reportDocument(sheet)    the same report as an HTML page, to show on screen
 *   HMIS.lab.flagFor(line, value)     H / L / LL / HH / A for a value, as the server works it out
 *   HMIS.lab.noteFor(line, flag)      the parameter's note for that flag (change 061)
 *   HMIS.lab.suggest(rules, lines, values)  the interpretation the rules suggest, as the server works it out (LabInterp.cs)
 */
(function () {
  'use strict';
  const H = window.HMIS;
  const { esc } = H;

  const STATUS = { ORDERED: ['', 'To collect'], COLLECTED: ['warn', 'Collected'], RECEIVED: ['info', 'In lab'], RESULTED: ['info', 'Results entered'], VERIFIED: ['ok', 'Verified'], CANCELLED: ['muted', 'Cancelled'] };
  const statusTag = (s) => `<span class="tag ${(STATUS[s] || [''])[0]}">${esc((STATUS[s] || ['', s])[1])}</span>`;
  const FLAG = { H: ['warn', 'High'], L: ['warn', 'Low'], HH: ['danger', 'Critical high'], LL: ['danger', 'Critical low'], A: ['warn', 'Abnormal'] };
  const flagTag = (f) => (f ? `<span class="tag ${FLAG[f][0]}" title="${esc(FLAG[f][1])}">${esc(f === 'A' ? '*' : f)}</span>` : '');
  const tube = (st, ct) => [ct ? H.lookupName('CONTAINER', ct) : '', st ? H.lookupName('SAMPLE_TYPE', st) : ''].filter(Boolean).join(' · ') || 'Sample';

  /** The number in a result as written (same rules as LabService.TryNumber): a leading < > ≤ ≥ = ~ ≈ is a qualifier, commas and spaces group digits, − is minus. */
  function num(v) {
    const m = String(v ?? '').trim().replace(/^[<>=≤≥~≈±\s\u00a0]+/, '').replace(/[\u2212\u2013]/g, '-').replace(/[,\s\u00a0\u2009]/g, '');
    return /^[+-]?(\d+\.?\d*|\.\d+)$/.test(m) ? Number(m) : null;
  }
  /** A number result that holds no number (e.g. "Haemolysed"): kept as written, not flagged. */
  const notNumber = (l, v) => l.resultType === 'NUMERIC' && String(v ?? '').trim() !== '' && num(v) == null;
  function flagFor(l, v) {
    if (v == null || String(v).trim() === '') return null;
    if (l.resultType === 'NUMERIC') {
      const n = num(v); if (n == null) return null;
      if (l.criticalLow != null && n < l.criticalLow) return 'LL';
      if (l.criticalHigh != null && n > l.criticalHigh) return 'HH';
      if (l.low != null && n < l.low) return 'L';
      if (l.high != null && n > l.high) return 'H';
      return null;
    }
    if (l.resultType === 'OPTION' && l.normalText && String(v).trim().toLowerCase() !== l.normalText.trim().toLowerCase()) return 'A';
    return null;
  }

  /* ---------------- smart reporting (change 061): same rules as LabInterp.cs */
  function noteFor(l, f) {
    return ({ LL: l.noteCritLow || l.noteLow, HH: l.noteCritHigh || l.noteHigh, L: l.noteLow, H: l.noteHigh, A: l.noteAbnormal })[f] || null;
  }
  const CLAUSE = /^([A-Z0-9_]{1,20})\s*(?::\s*(LL|HH|L|H|N|A)|(>=|<=|>|<|=)\s*(-?\d+(?:\.\d+)?))$/;
  function parseRule(cond) {
    const parts = String(cond || '').toUpperCase().split('&').map((x) => x.trim()).filter(Boolean);
    const out = [];
    for (const p of parts) { const m = CLAUSE.exec(p); if (!m) return null; out.push({ code: m[1], flag: m[2] || null, op: m[3] || null, n: m[4] != null ? Number(m[4]) : null }); }
    return out.length ? out : null;
  }
  function holds(c, x) {
    if (!x || x.value == null || String(x.value).trim() === '' || x.nn) return false;
    if (c.flag) return c.flag === 'L' ? ['L', 'LL'].includes(x.flag) : c.flag === 'H' ? ['H', 'HH'].includes(x.flag) : c.flag === 'N' ? !x.flag : c.flag === 'A' ? !!x.flag : x.flag === c.flag;
    const v = num(x.value); if (v == null) return false;
    return { '>=': v >= c.n, '<=': v <= c.n, '>': v > c.n, '<': v < c.n, '=': v === c.n }[c.op];
  }
  /** values: { CODE: { value, flag, nn } }; nn: a number result that holds no number (it matches no rule) */
  function suggest(rules, values) {
    const texts = [];
    (rules || []).forEach((r) => { const cs = parseRule(r.condition); if (cs && cs.every((c) => holds(c, values[c.code])) && !texts.includes(r.text.trim())) texts.push(r.text.trim()); });
    return texts.join('\n') || null;
  }

  /* ---------------- special characters: a small palette that types into the box last used */
  const SYMBOLS = ['µ', '°', '±', '×', '÷', '≤', '≥', '<', '>', '≠', '≈', '²', '³', '⁶', '⁹', '⁻', '^', '%', '‰', '½', 'α', 'β', 'γ', 'δ', 'κ', 'λ', 'Ω', '↑', '↓', '→',
    '10³/µL', '10⁶/µL', '×10⁹/L', '×10¹²/L', 'µIU/mL', 'µg/dL', 'ng/mL', 'pg/mL', 'mmol/L', 'mEq/L', 'g/dL', 'mg/dL', 'IU/L', 'U/L', '/hpf', '/µL', 'mm/1st hr', 'fL', 'pg'];
  /** Makes button open a palette of symbols that are typed at the caret of the last text box used inside scope. */
  function symbols(button, scope) {
    let last = null, pop = null;
    scope.addEventListener('focusin', (e) => { if (e.target.matches('input[type=text], input:not([type]), input[type=search], textarea')) last = e.target; });
    const close = () => { if (pop) { pop.remove(); pop = null; } };
    button.addEventListener('mousedown', (e) => e.preventDefault());   // keep the caret where it is
    button.addEventListener('click', () => {
      if (pop) { close(); return; }
      pop = document.createElement('div');
      pop.className = 'sym-pop';
      pop.innerHTML = `<div class="sym-h">Click to type into ${last ? 'the box you were in' : 'a box: click into one first'}</div>` +
        SYMBOLS.map((s) => `<button type="button" class="sym ${s.length > 2 ? 'w' : ''}" data-s="${esc(s)}">${esc(s)}</button>`).join('');
      const r = button.getBoundingClientRect();
      pop.style.cssText = `position:fixed;z-index:1000;top:${Math.min(r.bottom + 4, innerHeight - 260)}px;left:${Math.max(8, Math.min(r.left, innerWidth - 340))}px`;
      document.body.appendChild(pop);
      pop.addEventListener('mousedown', (e) => e.preventDefault());
      pop.addEventListener('click', (e) => {
        const b = e.target.closest('[data-s]'); if (!b || !last || last.readOnly || last.disabled) return;
        const s = b.dataset.s, a = last.selectionStart ?? last.value.length, z = last.selectionEnd ?? a;
        last.value = last.value.slice(0, a) + s + last.value.slice(z);
        last.focus(); last.setSelectionRange(a + s.length, a + s.length);
        last.dispatchEvent(new Event('input', { bubbles: true }));
      });
    });
    document.addEventListener('mousedown', (e) => { if (pop && !pop.contains(e.target) && e.target !== button) close(); });
    document.addEventListener('keydown', (e) => { if (e.key === 'Escape') close(); });
  }
  if (!document.getElementById('sym-css')) {
    const st = document.createElement('style'); st.id = 'sym-css';
    st.textContent = `.sym-pop { background: var(--surface, #fff); border: 1px solid var(--line-strong, #bbb); border-radius: 8px; box-shadow: 0 6px 24px rgba(0,0,0,.18); padding: 8px; width: 330px; display: flex; flex-wrap: wrap; gap: 4px; }
      .sym-pop .sym-h { width: 100%; font-size: 12px; color: var(--ink-2, #555); margin-bottom: 2px; }
      .sym-pop .sym { min-width: 30px; height: 28px; border: 1px solid var(--line, #ddd); background: var(--surface-2, #f6f6f6); border-radius: 5px; cursor: pointer; font: inherit; font-size: 14px; padding: 0 6px; }
      .sym-pop .sym.w { font-size: 12px; } .sym-pop .sym:hover { border-color: var(--primary, #0a6); }`;
    document.head.appendChild(st);
  }

  /* ---------------- Code 128 (B, or C for an even number of digits) */
  const P = ['212222', '222122', '222221', '121223', '121322', '131222', '122213', '122312', '132212', '221213', '221312', '231212', '112232', '122132', '122231', '113222', '123122', '123221',
    '223211', '221132', '221231', '213212', '223112', '312131', '311222', '321122', '321221', '312212', '322112', '322211', '212123', '212321', '232121', '111323', '131123', '131321',
    '112313', '132113', '132311', '211313', '231113', '231311', '112133', '112331', '132131', '113123', '113321', '133121', '313121', '211331', '231131', '213113', '213311', '213131',
    '311123', '311321', '331121', '312113', '312311', '332111', '314111', '221411', '431111', '111224', '111422', '121124', '121421', '141122', '141221', '112214', '112412', '122114',
    '122411', '142112', '142211', '241211', '221114', '413111', '241112', '134111', '111242', '121142', '121241', '114212', '124112', '124211', '411212', '421112', '421211', '212141',
    '214121', '412121', '111143', '111341', '131141', '114113', '114311', '411113', '411311', '113141', '114131', '311141', '411131', '211412', '211214', '211232', '2331112'];
  function barcode(text, { height = 34, module = 1.4 } = {}) {
    const t = String(text);
    const codes = [];
    if (/^\d+$/.test(t) && t.length % 2 === 0) { codes.push(105); for (let i = 0; i < t.length; i += 2) codes.push(Number(t.slice(i, i + 2))); }
    else { codes.push(104); for (const ch of t) { const c = ch.charCodeAt(0) - 32; codes.push(c >= 0 && c < 95 ? c : 0); } }
    let sum = codes[0]; for (let i = 1; i < codes.length; i++) sum += codes[i] * i;
    codes.push(sum % 103, 106);
    let x = 10 * module, rects = '';
    codes.forEach((c) => {
      const w = P[c];
      for (let i = 0; i < w.length; i++) {
        const width = Number(w[i]) * module;
        if (i % 2 === 0) rects += `<rect x="${x.toFixed(2)}" y="0" width="${width.toFixed(2)}" height="${height}"/>`;
        x += width;
      }
    });
    const total = x + 10 * module;
    return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${total.toFixed(2)} ${height}" width="${total.toFixed(2)}" height="${height}" preserveAspectRatio="none">${rects}</svg>`;
  }

  function printHtml(title, css, body) {
    const html = htmlDoc(title, css, body);
    const f = document.createElement('iframe');
    f.style.cssText = 'position:fixed;right:0;bottom:0;width:0;height:0;border:0';
    document.body.appendChild(f);
    f.contentDocument.open(); f.contentDocument.write(html); f.contentDocument.close();
    H.brand.afterImages(f.contentDocument, () => { try { f.contentWindow.focus(); f.contentWindow.print(); } catch { /* blocked */ } setTimeout(() => f.remove(), 1500); });
    return f;
  }
  const ageSex = (p) => { const a = H.ageFrom(p.dob); return [a ? a.text : '', p.gender ? H.lookupName('GENDER', p.gender) : ''].filter(Boolean).join(' / '); };
  const dt = (iso) => (iso ? H.fmtDateTime(iso) : '');

  function printLabels(samples, copies) {
    const n = Math.max(1, Math.min(5, copies || 1));
    const one = (s) => `<div class="lb">
        <div class="t"><b>${esc(s.patientName)}</b><span>${esc(ageSex(s))}</span></div>
        <div class="t"><span>${esc(s.uhid)}</span><span>${esc(H.fmtDateTime(s.collectedAt))}</span></div>
        <div class="bc">${barcode(s.sampleNo)}</div>
        <div class="t"><b>${esc(s.sampleNo)}</b><span>${s.priority === 'URGENT' ? '<b>URGENT</b> ' : ''}${esc(s.containerCode ? H.lookupName('CONTAINER', s.containerCode) : tube(s.sampleTypeCode, null))}</span></div>
        <div class="ts">${esc((s.tests || []).join(', '))}</div></div>`;
    const body = samples.map((s) => Array.from({ length: n }, () => one(s)).join('')).join('');
    return printHtml('Sample labels', `@page { size: 50mm 25mm; margin: 0; }
      .lb { width: 50mm; height: 25mm; box-sizing: border-box; padding: 1mm 1.5mm; page-break-after: always; overflow: hidden; font-size: 6.5pt; line-height: 1.15; }
      .t { display: flex; justify-content: space-between; gap: 2mm; white-space: nowrap; overflow: hidden; } .t b { font-size: 7pt; }
      .bc svg { width: 100%; height: 8mm; display: block; margin: .4mm 0; } .ts { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; font-size: 6pt; }`, body);
  }

  function reportParts(sheet, { hospital } = {}) {
    const s = sheet.Sample || sheet.sample;
    const tests = (sheet.tests || []).filter((t) => ['RESULTED', 'VERIFIED'].includes(t.order.status));
    const provisional = tests.some((t) => t.order.status !== 'VERIFIED');
    const bySection = {};
    tests.forEach((t) => { const k = t.order.sectionName || 'Laboratory'; (bySection[k] = bySection[k] || []).push(t); });
    const rows = (t) => {
      let head = null;
      return t.lines.filter((l) => l.value != null && l.value !== '').map((l) => {
        const h = l.heading && l.heading !== head ? `<tr class="hd"><td colspan="4">${esc(l.heading)}</td></tr>` : '';
        head = l.heading || head;
        const fl = l.flag ? ` <b>${esc(l.flag === 'A' ? '*' : l.flag)}</b>` : '';
        return `${h}<tr><td class="pn">${esc(l.name)}${l.method ? `<div class="m">${esc(l.method)}</div>` : ''}${l.note ? `<div class="nt">${esc(l.note)}</div>` : ''}</td>
          <td class="v ${l.flag ? 'ab' : ''}">${esc(l.value)}${fl}</td><td>${esc(l.unit || '')}</td><td>${esc(l.refText || '')}</td></tr>`;
      }).join('');
    };
    const body = `
      ${hospital ? `<div class="hd1"><div><h1>${esc(hospital)}</h1><div class="sub">Department of Laboratory Medicine</div></div><div class="rt"><b>LABORATORY REPORT</b></div></div>`
                  : H.brand.printHeader({ sub: 'Department of Laboratory Medicine', right: '<b>LABORATORY REPORT</b>', lab: true })}
      ${provisional ? '<div class="prov">PROVISIONAL – not yet verified</div>' : ''}
      <table class="pt"><tr><td>Patient</td><td><b>${esc(s.patientName)}</b></td><td>UHID</td><td><b>${esc(s.uhid)}</b></td></tr>
        <tr><td>Age / sex</td><td>${esc(ageSex(s))}</td><td>Sample no.</td><td>${esc(s.sampleNo)} · ${esc(tube(s.sampleTypeCode, s.containerCode))}</td></tr>
        <tr><td>Referred by</td><td>${sheet.doctorName ? 'Dr ' + esc(sheet.doctorName) : 'Self'}</td><td>Collected</td><td>${esc(dt(s.collectedAt))}</td></tr>
        <tr><td>Bill no.</td><td>${esc((tests[0] && tests[0].order.billNo) || '')}</td><td>Reported</td><td>${esc(dt(tests.map((t) => t.order.verifiedAt || t.order.resultedAt).filter(Boolean).sort().pop()))}</td></tr></table>
      ${Object.keys(bySection).map((sec) => `<div class="sec">${esc(sec.toUpperCase())}</div>
        ${bySection[sec].map((t) => `<table class="rs"><thead><tr><th style="width:42%">${esc(t.order.serviceName)}${t.order.profileName ? `<div class="pf">${esc(t.order.profileName)}</div>` : ''}</th><th style="width:18%">Result</th><th style="width:14%">Unit</th><th>Biological reference interval</th></tr></thead>
          <tbody>${rows(t)}</tbody></table>${t.order.interpretation ? `<div class="ip"><b>Interpretation</b>${String(t.order.interpretation).split('\n').map((x) => `<div>${esc(x)}</div>`).join('')}</div>` : ''}${t.order.comment ? `<div class="cm"><b>Comment:</b> ${esc(t.order.comment)}</div>` : ''}
          <div class="by">${t.order.status === 'VERIFIED' ? `Verified by ${esc(t.order.verifiedBy)} on ${esc(dt(t.order.verifiedAt))}` : `Entered by ${esc(t.order.resultedBy || '')}, awaiting verification`}</div>`).join('')}`).join('')}
      <div class="end">— End of report —</div>
      <div class="sg"><span>Lab technician</span><span>Pathologist</span></div>
      <div class="ft">H high · L low · HH / LL critical · * abnormal. Results relate to the sample received. Printed ${esc(dt(new Date().toISOString()))}</div>`;
    return ['Lab report ' + s.sampleNo, `@page { size: A4 portrait; margin: 10mm 12mm; }
      .hd1 { display: flex; justify-content: space-between; align-items: flex-end; border-bottom: 2px solid #000; padding-bottom: 2mm; } h1 { font-size: 13pt; margin: 0; } .sub { font-size: 8.5pt; }
      .prov { border: 2px solid #000; text-align: center; font-weight: 700; padding: 1mm; margin-top: 2mm; letter-spacing: .05em; }
      table { width: 100%; border-collapse: collapse; } .pt td { padding: .8mm 1.5mm; font-size: 9pt; } .pt td:nth-child(odd) { color: #333; width: 14%; }
      .pt { border-bottom: 1px solid #000; margin-bottom: 2mm; }
      .sec { font-weight: 700; letter-spacing: .08em; margin: 4mm 0 1mm; text-align: center; border-bottom: 1px solid #999; }
      .rs { margin-top: 2mm; } .rs th { text-align: left; border-bottom: 1px solid #000; font-size: 9pt; padding: 1mm 1.5mm; } .rs td { padding: .8mm 1.5mm; font-size: 9.5pt; vertical-align: top; }
      .rs tr.hd td { font-weight: 700; font-size: 9pt; padding-top: 2mm; text-decoration: underline; } .pn { padding-left: 3mm !important; } .m { font-size: 7.5pt; color: #444; } .pf { font-size: 7.5pt; font-weight: 400; color: #333; } .nt { font-size: 8pt; font-style: italic; }
      .ip { font-size: 9pt; margin: 1.5mm 0 0 1.5mm; padding: 1mm 2mm; border-left: 2px solid #000; } .ip b { display: block; }
      .v { font-weight: 600; } .v.ab { font-weight: 800; } .cm { font-size: 9pt; margin: 1mm 0 0 1.5mm; } .by { font-size: 8pt; color: #333; text-align: right; margin-top: 1mm; }
      .end { text-align: center; margin-top: 5mm; font-size: 9pt; } .sg { display: flex; justify-content: space-between; margin-top: 14mm; font-size: 9pt; }
      .ft { margin-top: 4mm; border-top: 1px solid #000; padding-top: 1mm; font-size: 7.5pt; }`, body];
  }

  function htmlDoc(title, css, body) {
    return `<!doctype html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>body { font: 10pt/1.35 Arial, sans-serif; color: #000; margin: 0; } ${css}</style></head><body>${body}</body></html>`;
  }
  /** The lab report (A4). */
  function printReport(sheet, opts) {
    const builtIn = () => { const [t, css, body] = reportParts(sheet, opts); return printHtml(t, css, body); };
    return H.print ? H.print.run('LAB_REPORT', sheet, builtIn) : builtIn();   // default print template, else the built-in layout
  }
  /** The same report as a whole HTML page, to show on screen (for example in an iframe). */
  function reportDocument(sheet, opts) {
    const [t, css, body] = reportParts(sheet, opts);
    return htmlDoc(t, css + ' @media screen { html { background: #f3f4f6; } body { background: #fff; max-width: 186mm; margin: 10px auto; padding: 8mm 10mm; box-shadow: 0 1px 4px rgba(0,0,0,.18); } }', body);
  }

  H.lab = { STATUS, statusTag, flagTag, tube, barcode, printLabels, printReport, reportDocument, flagFor, noteFor, suggest, parseRule, num, notNumber, SYMBOLS, symbols };
})();
