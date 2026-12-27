/*
 * HRMS part 4 — growth and separation (change 102): shared pieces for the appraisal, training, movement, case and exit screens.
 *   HMIS.hrp.setup(fresh)            GET /api/hr/people/setup (cached per page load)
 *   HMIS.hrp.who(r)                  "code · designation · department"
 *   HMIS.hrp.rate(el, n, cur)        five 1–5 pickers; HMIS.hrp.readRate(el) → [n…] or null
 *   HMIS.hrp.stars(list)             "4 · 3 · 5" with the average
 *   HMIS.hrp.tag(map, code)          a status tag from a { CODE: [tone, label] } map
 *   HMIS.hrp.relieving(s), .experience(s)   letters printed on the letterhead (uses HMIS.hrt.printLetter)
 */
(function () {
  'use strict';
  const H = window.HMIS;
  const { esc, api } = H;
  let cache = null;

  async function setup(fresh) { if (!cache || fresh) cache = await api.get('/api/hr/people/setup'); return cache; }
  const who = (r) => esc([r.code, r.designation, r.department].filter(Boolean).join(' · '));
  const words = (s) => String(s || '').replace(/_/g, ' ').toLowerCase().replace(/^./, (x) => x.toUpperCase());
  const tag = (map, c) => `<span class="tag ${(map[c] || [''])[0]}">${esc((map[c] || ['', words(c)])[1])}</span>`;
  const RATE = ['', 'Poor', 'Needs improvement', 'Satisfactory', 'Good', 'Excellent'];

  function rate(el, labels, cur) {
    const vals = cur ? String(cur).split(',').map(Number) : [];
    el.innerHTML = labels.map((l, i) => `<div class="hrp-rate" data-i="${i}"><span>${esc(l)}</span><div>${[1, 2, 3, 4, 5].map((n) =>
      `<button type="button" class="chip" data-n="${n}" aria-pressed="${vals[i] === n}" title="${n} ${RATE[n]}">${n}</button>`).join('')}</div></div>`).join('');
    el.onclick = (e) => {
      const b = e.target.closest('[data-n]'); if (!b) return;
      b.parentNode.querySelectorAll('[data-n]').forEach((x) => x.setAttribute('aria-pressed', String(x === b)));
    };
  }
  function readRate(el) {
    const r = [...el.querySelectorAll('.hrp-rate')].map((row) => { const b = row.querySelector('[aria-pressed="true"]'); return b ? Number(b.dataset.n) : null; });
    return r.some((x) => x == null) ? null : r;
  }
  function stars(list) {
    if (!list) return '';
    const v = String(list).split(',').map(Number);
    const avg = v.reduce((a, b) => a + b, 0) / v.length;
    return `<b>${avg.toFixed(1)}</b> <span class="muted">(${v.join(' · ')})</span>`;
  }

  const d = (x) => esc(H.fmtDate(x));
  const head = (s) => `<div class="r">Date: ${d(H.today())}</div><p>Ref: ${esc(s.sepNo)}</p>`;
  const sign = () => `<div class="sg">For ${esc(H.config.hospitalName)}<br><br><br>Head, Human Resources</div>`;
  function relieving(s) {
    H.hrt.printLetter('Relieving letter', `${head(s)}<p>To,<br><b>${esc(s.name)}</b><br>Employee code: ${esc(s.code)}</p><h2>Relieving letter</h2>
      <p>Dear ${esc(s.name)},</p><p>With reference to your ${s.kind === 'RESIGNATION' ? `resignation dated ${d(s.submittedOn)}` : 'separation'}, you are relieved from the services of the hospital
      as <b>${esc(s.designation || '')}</b> in the department of ${esc(s.department || '')} at the close of working hours on <b>${d(s.lastWorkingDay)}</b>.</p>
      <p>You have handed over your charge and cleared all dues. Your full and final settlement has been made as per the rules.</p><p>We wish you success in your future endeavours.</p>${sign()}`);
  }
  function experience(s) {
    H.hrt.printLetter('Experience certificate', `${head(s)}<h2>To whomsoever it may concern</h2>
      <p>This is to certify that <b>${esc(s.name)}</b> (employee code ${esc(s.code)}) worked with ${esc(H.config.hospitalName)} as <b>${esc(s.designation || '')}</b>
      in the department of ${esc(s.department || '')} from <b>${d(s.joined)}</b> to <b>${d(s.lastWorkingDay)}</b>.</p>
      <p>During this period we found ${esc(s.name.split(' ')[0])} sincere and hard-working. We wish ${esc(s.name.split(' ')[0])} every success.</p>${sign()}`);
  }

  const css = document.createElement('style');
  css.textContent = `
    .hrp-rate { display: flex; justify-content: space-between; align-items: center; gap: 10px; padding: 4px 0; border-bottom: 1px solid var(--line); }
    .hrp-rate .chip { min-width: 30px; justify-content: center; }
    .hrp-sec { border: 1px solid var(--line); border-radius: var(--r-md); padding: 8px 12px; margin-bottom: 10px; background: var(--surface); }
    .hrp-sec h3 { margin: 0 0 6px; font-size: var(--fs-md, 14px); display: flex; justify-content: space-between; align-items: center; gap: 8px; }
    .hrp-kv { display: grid; grid-template-columns: max-content 1fr; gap: 2px 14px; font-size: var(--fs-sm); }
    .hrp-kv dt { color: var(--ink-2); } .hrp-kv dd { margin: 0; }
    .hrp-money td.num { font-variant-numeric: tabular-nums; } .hrp-money tr.t td { font-weight: 600; border-top: 2px solid var(--line-strong); }
    .hrp-split { display: grid; grid-template-columns: minmax(320px, 1fr) minmax(0, 1.4fr); gap: 12px; align-items: start; }
    @media (max-width: 1000px) { .hrp-split { grid-template-columns: 1fr; } }`;
  document.head.appendChild(css);

  H.hrp = { setup, who, words, tag, rate, readRate, stars, RATE, relieving, experience };
})();
