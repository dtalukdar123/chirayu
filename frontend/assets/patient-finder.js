/*
 * HMIS.patientFinder: browse every registered patient in pages, with filters
 * (name, mobile, UHID, gender, who pays, company / insurer, scheme), and pick one or several.
 *
 *   const p = await HMIS.patientFinder.pick();                 // one patient, or null
 *   const list = await HMIS.patientFinder.pick({ multi: true }); // several (array), or null
 *   opts: { multi, title, okLabel, initial: { name, mobile, payerType, ... }, exclude: [uhid] }
 *
 * Uses GET /api/patients/search?browse=1&page=&limit=&name=&mobile=&uhid=&gender=&payerType=&payerId=&scheme=
 */
(function () {
  const H = window.HMIS;
  const { $, $$, esc, api, ui } = H;
  const PAY = { CASH: 'Cash', CORP: 'Corporate', INS: 'Insurance / TPA', GOV: 'Govt scheme' };

  const css = `
  dialog.pf { width: min(1180px, calc(100vw - 24px)); }
  .pf .modal-body { padding: 0; display: flex; flex-direction: column; max-height: calc(100vh - 170px); }
  .pf-filters { display: grid; grid-template-columns: 1.4fr 1fr 1fr .8fr 1fr 1.4fr auto; gap: 6px 8px; padding: 10px 14px; border-bottom: 1px solid var(--line); background: var(--surface-2); align-items: end; }
  .pf-filters label { display: block; font-size: var(--fs-xs); color: var(--ink-2); margin-bottom: 2px; }
  .pf-filters input, .pf-filters select { width: 100%; }
  .pf-grid { overflow: auto; flex: 1; min-height: 200px; }
  .pf table { width: 100%; border-collapse: collapse; font-size: var(--fs-sm); }
  .pf th { position: sticky; top: 0; background: var(--surface); text-align: left; font-size: var(--fs-xs); color: var(--ink-2); font-weight: 600; padding: 6px 8px; border-bottom: 1px solid var(--line-strong); white-space: nowrap; z-index: 1; }
  .pf td { padding: 5px 8px; border-bottom: 1px solid var(--line); white-space: nowrap; }
  .pf tbody tr { cursor: pointer; }
  .pf tbody tr:hover { background: var(--surface-2); }
  .pf tbody tr.on { background: var(--primary-tint); }
  .pf tbody tr.used { opacity: .45; cursor: not-allowed; }
  .pf td.nm { font-weight: 600; max-width: 230px; overflow: hidden; text-overflow: ellipsis; }
  .pf .pay { font-size: 10.5px; font-weight: 700; padding: 0 6px; border-radius: 4px; border: 1px solid var(--line); line-height: 17px; display: inline-block; }
  .pf .pay.CASH { color: #3D4A56; background: #fff; }
  .pf .pay.INS { color: #1E4F8C; border-color: #B9D3F2; background: #E6F0FB; }
  .pf .pay.GOV { color: #5B2E92; border-color: #D9C2F5; background: #F4EBFF; }
  .pf .pay.CORP { color: #6E3B00; border-color: #F0D29B; background: #FFF3DD; }
  .pf .sub { color: var(--ink-3); font-size: 11px; }
  .pf-pager { display: flex; gap: 8px; align-items: center; padding: 8px 14px; border-top: 1px solid var(--line); font-size: var(--fs-sm); color: var(--ink-2); flex-wrap: wrap; }
  .pf-pager .sp { flex: 1; }
  .pf-pager select { width: auto; }
  .pf-empty { padding: 30px; text-align: center; color: var(--ink-2); }
  .pf-chosen { font-weight: 600; color: var(--primary); }
  .pp-browse { position: absolute; right: 4px; bottom: 4px; height: calc(var(--ctl-h) - 8px); padding: 0 8px; font-size: var(--fs-xs); }
  @media (max-width: 900px) { .pf-filters { grid-template-columns: 1fr 1fr; } }`;
  if (!document.getElementById('pf-css')) { const st = document.createElement('style'); st.id = 'pf-css'; st.textContent = css; document.head.appendChild(st); }

  let payerCache = {};
  async function payers(type) {
    if (!payerCache[type]) { try { payerCache[type] = await api.get('/api/payers?type=' + type); } catch { payerCache[type] = []; } }
    return payerCache[type];
  }
  function schemes() {
    const l = (window.HMIS_LOOKUPS && window.HMIS_LOOKUPS.lookups && window.HMIS_LOOKUPS.lookups.GOV_SCHEME) || [];
    return l.length ? l.filter((x) => x.active !== false)
      : [['PMJAY', 'Ayushman Bharat PM-JAY'], ['MAA', 'Mukhyamantri Ayushman Arogya'], ['CGHS', 'CGHS'], ['ECHS', 'ECHS'], ['ESIC', 'ESIC'], ['RGHS', 'RGHS']].map(([code, name]) => ({ code, name }));
  }
  const ageSex = (p) => { const a = H.ageFrom(p.dob); return [a ? a.text : '', p.gender].filter(Boolean).join(' / '); };
  const payText = (p) => (p.payerType === 'GOV' ? (H.lookupName('GOV_SCHEME', p.schemeCode) || p.schemeCode) : p.payerType === 'CASH' || !p.payerType ? 'Cash' : (p.payerName || PAY[p.payerType]));

  async function pick(opts = {}) {
    const multi = !!opts.multi, exclude = new Set(opts.exclude || []);
    const chosen = new Map();
    let page = 1, size = 25, rows = [], total = 0, seq = 0;
    const d = ui.dialog({
      title: opts.title || (multi ? 'Choose patients' : 'Find patient'), wide: true,
      body: `<div class="pf-filters">
          <div><label for="pf-name">Name</label><input id="pf-name" type="search" autocomplete="off" placeholder="Any part of the name"></div>
          <div><label for="pf-mobile">Mobile</label><input id="pf-mobile" type="search" inputmode="numeric" autocomplete="off" placeholder="Start of number"></div>
          <div><label for="pf-uhid">UHID</label><input id="pf-uhid" type="search" autocomplete="off" placeholder="UHID"></div>
          <div><label for="pf-gender">Gender</label><select id="pf-gender"><option value="">All</option><option value="M">Male</option><option value="F">Female</option><option value="T">Transgender</option></select></div>
          <div><label for="pf-pt">Who pays</label><select id="pf-pt"><option value="">All</option>${Object.entries(PAY).map(([k, v]) => `<option value="${k}">${v}</option>`).join('')}</select></div>
          <div><label for="pf-org" id="pf-org-l">Company / insurer / scheme</label><select id="pf-org" disabled><option value="">All</option></select></div>
          <div><button type="button" class="btn btn-sm" id="pf-clear">Clear</button></div>
        </div>
        <div class="pf-grid" id="pf-grid"></div>
        <div class="pf-pager"><span id="pf-count"></span><span class="sp"></span>${multi ? '<span class="pf-chosen" id="pf-chosen"></span>' : '<span class="sub">Click a patient to choose</span>'}
          <label>Rows <select id="pf-size"><option>25</option><option>50</option><option>100</option></select></label>
          <button type="button" class="btn btn-sm" id="pf-prev">‹ Previous</button><span id="pf-page"></span><button type="button" class="btn btn-sm" id="pf-next">Next ›</button></div>`,
      buttons: multi ? [{ label: 'Cancel', value: 'close' }, { label: opts.okLabel || 'Use chosen patients', value: 'ok', primary: true }] : [{ label: 'Cancel', value: 'close' }]
    });
    d.classList.add('pf');
    const init = opts.initial || {};
    ['name', 'mobile', 'uhid', 'gender'].forEach((k) => { if (init[k]) $('#pf-' + k, d).value = init[k]; });
    if (init.payerType) $('#pf-pt', d).value = init.payerType;

    async function fillOrg() {
      const t = $('#pf-pt', d).value, sel = $('#pf-org', d);
      sel.disabled = !['CORP', 'INS', 'GOV'].includes(t);
      $('#pf-org-l', d).textContent = t === 'GOV' ? 'Scheme' : t === 'INS' ? 'Insurer / TPA' : t === 'CORP' ? 'Company' : 'Company / insurer / scheme';
      const list = t === 'GOV' ? schemes().map((x) => ({ v: x.code, n: x.name })) : t ? (await payers(t)).map((x) => ({ v: String(x.id ?? x.payerId), n: x.name })) : [];
      sel.innerHTML = '<option value="">All</option>' + list.map((x) => `<option value="${esc(x.v)}">${esc(x.n)}</option>`).join('');
    }

    async function load() {
      const my = ++seq, qs = new URLSearchParams({ browse: '1', page: String(page), limit: String(size) });
      const v = (id) => $('#pf-' + id, d).value.trim();
      if (v('name')) qs.set('name', v('name')); if (v('mobile')) qs.set('mobile', v('mobile')); if (v('uhid')) qs.set('uhid', v('uhid'));
      if (v('gender')) qs.set('gender', v('gender'));
      const t = v('pt'), org = v('org');
      if (t) qs.set('payerType', t);
      if (org) qs.set(t === 'GOV' ? 'scheme' : 'payerId', org);
      $('#pf-grid', d).innerHTML = '<div class="pf-empty">Loading…</div>';
      try {
        const r = await api.get('/api/patients/search?' + qs);
        if (my !== seq) return;
        rows = r.items; total = r.total; draw();
      } catch (e) { $('#pf-grid', d).innerHTML = `<div class="pf-empty">${esc(e.message)}</div>`; }
    }
    function draw() {
      const pages = Math.max(1, Math.ceil(total / size));
      $('#pf-count', d).textContent = total ? `${(page - 1) * size + 1}–${Math.min(total, page * size)} of ${total} patients` : 'No patient';
      $('#pf-page', d).textContent = `Page ${page} of ${pages}`;
      $('#pf-prev', d).disabled = page <= 1; $('#pf-next', d).disabled = page >= pages;
      if (multi) $('#pf-chosen', d).textContent = chosen.size ? `${chosen.size} chosen` : '';
      const allOn = rows.length && rows.every((p) => chosen.has(p.uhid) || exclude.has(p.uhid));
      $('#pf-grid', d).innerHTML = rows.length ? `<table><thead><tr>${multi ? `<th><input type="checkbox" id="pf-all" ${allOn ? 'checked' : ''} aria-label="Choose all on this page"></th>` : ''}
          <th>UHID</th><th>Name</th><th>Age / sex</th><th>Mobile</th><th>City</th><th>Who pays</th><th>Card / member ID</th><th>Registered</th></tr></thead><tbody>
          ${rows.map((p, i) => { const used = exclude.has(p.uhid);
            return `<tr data-i="${i}" class="${chosen.has(p.uhid) ? 'on' : ''} ${used ? 'used' : ''}" ${used ? 'title="Already in the list"' : ''}>${multi ? `<td><input type="checkbox" ${chosen.has(p.uhid) || used ? 'checked' : ''} ${used ? 'disabled' : ''} tabindex="-1"></td>` : ''}
            <td>${esc(p.uhid)}</td><td class="nm" title="${esc(H.fullName(p))}">${esc(H.fullName(p))} ${p.isVip ? '<span class="tag vip">VIP</span>' : ''}</td><td>${esc(ageSex(p))}</td>
            <td>${esc(p.mobile || '')}</td><td>${esc(p.city || '')}</td><td><span class="pay ${esc(p.payerType || 'CASH')}">${esc(payText(p))}</span></td>
            <td class="sub">${esc(p.memberId || '')}</td><td class="sub">${esc(H.fmtDate(p.registeredAt))}</td></tr>`; }).join('')}</tbody></table>`
        : '<div class="pf-empty">No patient matches these filters.</div>';
    }
    const reload = () => { page = 1; load(); };
    $$('#pf-name, #pf-mobile, #pf-uhid', d).forEach((el) => el.addEventListener('input', H.debounce(reload, 250)));
    $('#pf-gender', d).addEventListener('change', reload);
    $('#pf-pt', d).addEventListener('change', async () => { await fillOrg(); reload(); });
    $('#pf-org', d).addEventListener('change', reload);
    $('#pf-size', d).addEventListener('change', () => { size = Number($('#pf-size', d).value); reload(); });
    $('#pf-prev', d).addEventListener('click', () => { if (page > 1) { page--; load(); } });
    $('#pf-next', d).addEventListener('click', () => { page++; load(); });
    $('#pf-clear', d).addEventListener('click', async () => { $$('.pf-filters input, .pf-filters select', d).forEach((el) => { el.value = ''; }); await fillOrg(); reload(); });
    $('#pf-grid', d).addEventListener('click', (e) => {
      if (e.target.id === 'pf-all') { rows.forEach((p) => { if (exclude.has(p.uhid)) return; if (e.target.checked) chosen.set(p.uhid, p); else chosen.delete(p.uhid); }); draw(); return; }
      const tr = e.target.closest('tr[data-i]'); if (!tr) return;
      const p = rows[Number(tr.dataset.i)]; if (exclude.has(p.uhid)) return;
      if (!multi) { result = p; d.close('picked'); return; }
      if (chosen.has(p.uhid)) chosen.delete(p.uhid); else chosen.set(p.uhid, p);
      draw();
    });
    let result = null;
    d.beforeClose = (v) => {
      if (v === 'ok' && !chosen.size) { ui.toast('Tick at least one patient'); return false; }
      return true;
    };
    await fillOrg();
    if (init.payerId || init.scheme) $('#pf-org', d).value = String(init.payerId || init.scheme);
    setTimeout(() => $('#pf-name', d).focus(), 30);
    load();
    const v = await d.result;
    if (multi) return v === 'ok' ? [...chosen.values()] : null;
    return v === 'picked' ? result : null;
  }

  H.patientFinder = { pick };
})();
