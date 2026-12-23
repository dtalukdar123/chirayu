/*
 * HRMS — CBT (change 084): what the CBT screens share.
 *   H.cbt.tag(map, code) · ATT / RES / CALL status maps · link(path) absolute link to a public page · wa(mobile, text)
 *   H.cbt.csvParse(text) → rows of objects (first line = headers) · H.cbt.csvDownload(name, cols, rows)
 *   H.cbt.status(appId) → the candidate's CBT status · H.cbt.statusHtml(s) · H.cbt.sendLink(app, onDone) · H.cbt.reattempt(app, onDone)
 */
(function () {
  const H = window.HMIS;
  const { esc, api, ui } = H;

  const ATT = { IN_PROGRESS: ['In progress', 'amber'], SUBMITTING: ['Submitting', 'amber'], COMPLETED: ['Completed', 'blue'], VOIDED: ['Reset', 'gray'] };
  const RES = { CLEARED: ['Cleared', 'green'], NOT_CLEARED: ['Not cleared', 'red'] };
  const CALL = { CALLED: ['Called', 'blue'], ARRIVED: ['Arrived', 'green'], ABSENT: ['Absent', 'red'], CANCELLED: ['Cancelled', 'gray'] };
  const STATUS = { 'Cleared': 'green', 'In progress': 'amber', 'Pending': 'purple', 'Not required': 'gray' };
  const BAND = { 'Favourable': 'green', 'Average': 'amber', 'Needs attention': 'red' };
  const tag = (map, code) => { const x = map[code] || [code || '—', 'gray']; return `<span class="hr-tag hr-${x[1]}">${esc(x[0])}</span>`; };
  const tagOf = (text, color) => `<span class="hr-tag hr-${color || 'gray'}">${esc(text || '—')}</span>`;

  const CSS = `
    .hr-tag { display:inline-block; padding:1px 8px; border-radius:999px; font-size:var(--fs-xs); font-weight:600; white-space:nowrap }
    .hr-gray{background:#eef1f3;color:#45525b}.hr-blue{background:#e3eefb;color:#1f4e85}.hr-purple{background:#efe7fb;color:#553c9a}.hr-teal{background:#dff4f1;color:#0b5d63}
    .hr-amber{background:#fdf0d5;color:#8a5a00}.hr-green{background:#e2f5e8;color:#1c6b37}.hr-red{background:#fde7e5;color:#a12a1f}
    .cbt-card { border:1px solid var(--line); border-radius:12px; background:var(--surface, #fff); padding:12px 14px; margin-bottom:12px }
    .cbt-card h3 { margin:0 0 8px; font-size:14px; text-transform:uppercase; letter-spacing:.03em; color:var(--ink-2) }
    .cbt-kpis { display:flex; gap:8px; flex-wrap:wrap; margin-bottom:10px } .cbt-kpis div { border:1px solid var(--line); border-radius:10px; padding:6px 12px; background:var(--surface, #fff); min-width:110px }
    .cbt-kpis b { display:block; font-size:19px } .cbt-kpis span { color:var(--ink-2); font-size:var(--fs-xs) }
    .cbt-bar { height:8px; background:#eef1f3; border-radius:99px; overflow:hidden; min-width:80px } .cbt-bar i { display:block; height:100%; background:var(--primary) }
    .cbt-bar.warn i { background:#d97706 } .cbt-bar.bad i { background:#c8321f }
    table.mini { width:100%; border-collapse:collapse; font-size:var(--fs-sm) } table.mini th, table.mini td { border-bottom:1px solid var(--line); padding:5px 6px; text-align:left; vertical-align:top }
    table.mini th { color:var(--ink-2); font-weight:600; font-size:var(--fs-xs) }
    .cbt-g { display:grid; grid-template-columns: repeat(3, minmax(0,1fr)); gap:10px } @media (max-width: 800px) { .cbt-g { grid-template-columns: 1fr 1fr } }
    .cbt-g .full { grid-column: 1 / -1 }
  `;
  if (!document.getElementById('cbt-css')) { const s = document.createElement('style'); s.id = 'cbt-css'; s.textContent = CSS; document.head.appendChild(s); }

  const link = (path) => new URL((document.body.dataset.root || '') + path, location.href).href;
  const wa = (mobile, text) => `https://wa.me/91${encodeURIComponent(String(mobile || '').replace(/\D/g, '').slice(-10))}?text=${encodeURIComponent(text)}`;
  const can = (p) => H.auth.can(p);
  const bar = (pct, cls) => `<div class="cbt-bar ${cls || ''}" title="${pct == null ? '' : esc(String(pct)) + '%'}"><i style="width:${Math.max(0, Math.min(100, Number(pct) || 0))}%"></i></div>`;
  const pctCls = (p, pass) => (p == null ? '' : p >= (pass ?? 50) ? '' : p >= (pass ?? 50) * 0.75 ? 'warn' : 'bad');

  /** RFC-4180-ish CSV: quotes, doubled quotes, commas and new lines inside quotes. The first row gives the field names. */
  function csvParse(text) {
    const rows = []; let row = [], cell = '', q = false;
    text = String(text || '').replace(/^\ufeff/, '');
    for (let i = 0; i < text.length; i++) {
      const ch = text[i];
      if (q) { if (ch === '"') { if (text[i + 1] === '"') { cell += '"'; i++; } else q = false; } else cell += ch; continue; }
      if (ch === '"') q = true;
      else if (ch === ',') { row.push(cell); cell = ''; }
      else if (ch === '\n' || ch === '\r') { if (ch === '\r' && text[i + 1] === '\n') i++; row.push(cell); rows.push(row); row = []; cell = ''; }
      else cell += ch;
    }
    if (cell !== '' || row.length) { row.push(cell); rows.push(row); }
    const data = rows.filter((r) => r.some((x) => String(x).trim() !== ''));
    if (!data.length) return [];
    const head = data[0].map((h) => String(h).trim());
    return data.slice(1).map((r) => { const o = {}; head.forEach((h, i) => { o[h] = (r[i] ?? '').trim(); }); return o; });
  }
  function csvDownload(name, cols, rows) {
    const q = (v) => `"${String(v == null ? '' : v).replace(/"/g, '""')}"`;
    const csv = [cols.map((c) => q(c[0])).join(','), ...rows.map((r) => cols.map((c) => q(c[1](r))).join(','))].join('\r\n');
    const a = document.createElement('a'); a.href = URL.createObjectURL(new Blob(['\ufeff' + csv], { type: 'text/csv' })); a.download = name; a.click();
  }

  const status = (appId) => api.get('/api/hr/cbt/status?applicationId=' + appId);
  function statusHtml(s) {
    if (!s) return '';
    const last = (s.attempts || []).find((a) => a.status !== 'VOIDED');
    return `<div style="display:flex;gap:8px;align-items:center;flex-wrap:wrap">${tagOf(s.status, STATUS[s.status])}
        ${s.examName ? `<span>${esc(s.examName)}${s.passingPct != null ? ` <span class="help">(pass ${esc(String(s.passingPct))}%)</span>` : ''}</span>` : '<span class="help">No exam is mapped to this post.</span>'}
        ${s.call ? `<span class="help">called for ${esc(H.fmtDate(s.call.examDate))}${s.call.reportingTime ? ' ' + esc(s.call.reportingTime) : ''} · ${esc((CALL[s.call.status] || [s.call.status])[0])}</span>` : ''}</div>
      ${(s.attempts || []).length ? `<table class="mini" style="margin-top:6px"><thead><tr><th>Attempt</th><th>Exam</th><th>Started</th><th>Status</th><th>Result</th><th>%</th></tr></thead><tbody>
        ${s.attempts.map((a) => `<tr><td>${a.attemptNo}</td><td>${esc(a.examName)}</td><td>${esc(H.fmtDateTime(a.startedAt))}</td><td>${tag(ATT, a.status)}</td><td>${a.result ? tag(RES, a.result) : '—'}</td>
          <td>${a.status === 'COMPLETED' ? esc(String(a.percentage)) : '—'}${a.remarks ? `<div class="help">${esc(a.remarks)}</div>` : ''}</td></tr>`).join('')}</tbody></table>` : ''}
      ${last && last.status === 'COMPLETED' && can('hr.cbt.view') ? `<p style="margin:6px 0 0"><a href="${link('hr/cbt-results.html?sheet=' + last.id)}">Answer sheet</a></p>` : ''}`;
  }

  /** HR: a personal exam link for the candidate, to send by WhatsApp or copy. */
  async function sendLink(app, onDone, reattempt) {
    let reason = null;
    if (reattempt) {
      const f = document.createElement('div');
      f.innerHTML = '<p class="help" style="margin-top:0">The latest attempt is cancelled (kept on record) and a new link is made.</p><div class="field"><label for="ra-why">Reason</label><input id="ra-why" maxlength="300"></div>';
      const d = ui.dialog({ title: 'Allow another attempt', body: f, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Cancel the attempt and make a link', value: 'ok', primary: true }] });
      const v = await d.result;
      if (v !== 'ok') return;
      reason = f.querySelector('#ra-why').value.trim();
    }
    let r;
    try { r = await api.post(reattempt ? '/api/hr/cbt/reattempt' : '/api/hr/cbt/invite', { applicationId: app.id, hours: 48, reason }); }
    catch (e) { ui.toast(e.message, 'error'); return; }
    const url = link(r.link);
    const text = `Dear ${app.name}, please take the online test (${r.exam || 'CBT'}) for your application ${app.appNo || ''} at ${H.config.hospitalName || 'the hospital'}: ${url} — the link works until ${H.fmtDateTime(r.expiresAt)}. Use a computer or phone with a steady internet connection; once started, the timer runs.`;
    const box = document.createElement('div');
    box.innerHTML = `<p class="help" style="margin-top:0">${esc(r.message || 'The link is ready.')} Older links for this exam no longer work. Valid until ${esc(H.fmtDateTime(r.expiresAt))}.</p>
      <div style="display:flex;gap:6px"><input readonly value="${esc(url)}" style="flex:1" id="cbt-l"><button class="btn" type="button" id="cbt-c">Copy</button>
        <a class="btn btn-primary" target="_blank" rel="noopener" href="${esc(wa(app.mobile || r.mobile, text))}">WhatsApp</a></div>
      <p class="help">The link is shown only now; make a new one if it is lost.</p>`;
    box.querySelector('#cbt-c').addEventListener('click', async () => { try { await navigator.clipboard.writeText(url); ui.toast('Copied'); } catch (e) { box.querySelector('#cbt-l').select(); } });
    ui.dialog({ title: 'Exam link for ' + app.name, body: box, wide: true });
    if (onDone) onDone(r);
  }

  H.cbt = { ATT, RES, CALL, STATUS, BAND, tag, tagOf, link, wa, bar, pctCls, csvParse, csvDownload, status, statusHtml, sendLink, reattempt: (app, cb) => sendLink(app, cb, true) };
})();
