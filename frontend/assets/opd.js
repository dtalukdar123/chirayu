/*
 * OPD screen helpers, shared by appointments, the consultation queue and the doctors master.
 *   HMIS.opd.time('14:30')           -> '2:30 pm'
 *   HMIS.opd.patientPicker(el, opts)   search-and-pick a registered patient
 *   HMIS.opd.issueVisit(opts)          dialog: arrival or walk-in -> token slip
 *   HMIS.opd.slip(visit)               token slip dialog with Print
 * Load after hmis.js (and opd-offline.js).
 */
(function () {
  'use strict';
  const H = window.HMIS;
  const { $, $$, esc, api, ui } = H;

  const VT = { NEW: 'New visit', FOLLOWUP: 'Paid follow-up', FREE_FOLLOWUP: 'Free follow-up', EMERGENCY: 'Emergency' };
  /** Visit categories (change 120). */
  const CAT = { OPD: 'OPD', ER: 'Emergency', DAYCARE: 'Day care' };
  const catTag = (c) => (c && c !== 'OPD' ? `<span class="tag ${c === 'ER' ? 'danger' : 'info'}">${CAT[c]}</span>` : '');
  const VISIT_STATUS = { WAITING: 'Waiting', CALLED: 'Called', IN_CONSULT: 'In consultation', COMPLETED: 'Completed', CANCELLED: 'Cancelled' };
  const APPT_STATUS = { BOOKED: 'Booked', ARRIVED: 'Arrived', CANCELLED: 'Cancelled', NOSHOW: 'Did not come' };
  const SOURCES = [{ code: 'DESK', name: 'At the desk' }, { code: 'PHONE', name: 'Phone call' }, { code: 'ONLINE', name: 'Online' }, { code: 'REFERRAL', name: 'Referral' }];
  const DAYS = ['', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat', 'Sun'];
  const DAYS_LONG = ['', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday'];

  /** '14:30' -> '2:30 pm' */
  function time(hm) {
    if (!hm) return '';
    const [h, m] = String(hm).split(':').map(Number);
    return `${((h + 11) % 12) + 1}:${String(m).padStart(2, '0')} ${h < 12 ? 'am' : 'pm'}`;
  }
  const money = (n) => '₹' + Number(n || 0).toLocaleString('en-IN', { maximumFractionDigits: 2 });
  const isoDay = (iso) => { const d = new Date(iso + 'T00:00:00').getDay(); return d === 0 ? 7 : d; };
  const addDays = (iso, n) => { const d = new Date(iso + 'T00:00:00'); d.setDate(d.getDate() + n); return new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 10); };
  const dayLabel = (iso) => {
    const t = H.today();
    const rel = iso === t ? 'Today' : iso === addDays(t, 1) ? 'Tomorrow' : iso === addDays(t, -1) ? 'Yesterday' : DAYS_LONG[isoDay(iso)];
    return `${rel}, ${H.fmtDate(iso)}`;
  };
  const ageSex = (p) => { const a = H.ageFrom(p.dob); return [p.gender ? H.lookupName('GENDER', p.gender) : '', a ? a.text : ''].filter(Boolean).join(', '); };
  const minutesSince = (iso) => Math.max(0, Math.round((Date.now() - new Date(iso).getTime()) / 60000));

  /** Sessions in words: 'Mon–Fri 9:00 am–1:00 pm, 2:00–5:00 pm · Sat 9:00 am–1:00 pm' */
  function sessionsText(sessions, onlyDay) {
    const byDay = {};
    (sessions || []).forEach((s) => { (byDay[s.dayOfWeek] = byDay[s.dayOfWeek] || []).push(s); });
    const text = (list) => list.sort((a, b) => a.startTime.localeCompare(b.startTime)).map((s) => `${time(s.startTime)}–${time(s.endTime)}`).join(', ');
    if (onlyDay) return byDay[onlyDay] ? text(byDay[onlyDay]) : '';
    const parts = [];
    let d = 1;
    while (d <= 7) {
      if (!byDay[d]) { d++; continue; }
      const key = text(byDay[d].slice());
      let e = d;
      while (e + 1 <= 7 && byDay[e + 1] && text(byDay[e + 1].slice()) === key) e++;
      parts.push(`${e > d ? DAYS[d] + '–' + DAYS[e] : DAYS[d]} ${key}`);
      d = e + 1;
    }
    return parts.join(' · ');
  }

  // Cached lists for the page's lifetime.
  let deptCache = null, docCache = null;
  async function departments(force) {
    if (!deptCache || force) deptCache = await api.get('/api/departments?kind=CLINICAL');
    return deptCache;
  }
  async function doctors(force) {
    if (!docCache || force) docCache = await api.get('/api/opd/doctors');
    return docCache;
  }

  async function loadLookups() {
    try {
      const l = await api.get('/api/lookups');
      Object.keys(l).forEach((t) => { window.HMIS_LOOKUPS.lookups[t] = l[t]; });
    } catch { /* names fall back to codes */ }
  }

  /* ------------------------------------------------------------------ patient finder (loaded when first needed) */
  let finderLoad = null;
  function finder() {
    if (H.patientFinder) return Promise.resolve(H.patientFinder);
    if (!finderLoad) finderLoad = new Promise((resolve, reject) => {
      const sc = document.createElement('script'); sc.src = H.root() + 'assets/patient-finder.js';
      sc.onload = () => resolve(H.patientFinder); sc.onerror = () => { finderLoad = null; reject(new Error('Could not load the patient finder')); };
      document.head.appendChild(sc);
    });
    return finderLoad;
  }

  /* ------------------------------------------------------------------ patient picker */
  /**
   * Search box that picks one registered patient.
   * opts: { label, onChange(patient|null), initial: uhid, initialQuery, autofocus }
   * Returns { get value(), set(uhid), clear(), focus() }
   */
  function patientPicker(el, opts = {}) {
    const id = 'pp' + Math.random().toString(36).slice(2, 7);
    el.classList.add('pp');
    el.innerHTML = `<div class="field pp-search"><label for="${id}">${esc(opts.label || 'Patient')}</label>
        <div style="position:relative"><input id="${id}" type="search" autocomplete="off" placeholder="UHID, mobile or name" style="padding-right:96px">
        <button type="button" class="btn btn-sm pp-browse" title="Browse all patients with filters (name, mobile, who pays, company)">🔍 Browse</button></div>
        <div class="pp-results" hidden></div><span class="err" role="alert"></span></div>
      <div class="pp-picked" hidden></div>`;
    const input = $('input', el), box = $('.pp-results', el), picked = $('.pp-picked', el), search = $('.pp-search', el);
    let value = null, hits = [], active = 0, seq = 0;

    const show = (p) => {
      value = p;
      search.hidden = !!p;
      picked.hidden = !p;
      if (p) {
        picked.innerHTML = `<div class="pp-card"><div><strong>${esc(H.fullName(p))}</strong> ${p.isVip ? '<span class="tag vip">VIP</span>' : ''}
            <div class="pp-meta">${esc(p.uhid)} · ${esc(ageSex(p))}${p.mobile ? ' · ' + esc(p.mobile) : ''}</div></div>
            <button type="button" class="btn btn-ghost btn-sm">Change</button></div>`;
        $('button', picked).addEventListener('click', () => { show(null); input.value = ''; input.focus(); });
      }
      search.classList.remove('invalid');
      if (opts.onChange) opts.onChange(p);
    };
    const draw = () => {
      box.hidden = false;
      box.innerHTML = hits.length ? hits.map((p, i) => `<button type="button" class="pp-hit ${i === active ? 'active' : ''}" data-i="${i}">
          <strong>${esc(H.fullName(p))}</strong> <span class="pp-meta">${esc(p.uhid)} · ${esc(ageSex(p))}${p.mobile ? ' · ' + esc(p.mobile) : ''}</span></button>`).join('')
        : `<div class="pp-none">No patient matches. <a href="${H.root()}front-office/patient-registration.html" target="_blank" rel="noopener">Register a new patient</a></div>`;
    };
    const run = H.debounce(async () => {
      const q = input.value.trim();
      if (q.length < 2) { box.hidden = true; return; }
      const my = ++seq;
      try {
        const r = await api.get('/api/patients/search?limit=8&q=' + encodeURIComponent(q));
        if (my !== seq) return;
        hits = r.items; active = 0; draw();
      } catch (e) { box.hidden = false; box.innerHTML = `<div class="pp-none">${esc(e.message)}</div>`; }
    }, 200);
    input.addEventListener('input', run);
    input.addEventListener('keydown', (e) => {
      if (box.hidden) return;
      if (e.key === 'ArrowDown') { e.preventDefault(); active = Math.min(hits.length - 1, active + 1); draw(); }
      else if (e.key === 'ArrowUp') { e.preventDefault(); active = Math.max(0, active - 1); draw(); }
      else if (e.key === 'Enter' && hits[active]) { e.preventDefault(); box.hidden = true; show(hits[active]); }
      else if (e.key === 'Escape') { e.stopPropagation(); box.hidden = true; }
    });
    box.addEventListener('mousedown', (e) => { const b = e.target.closest('[data-i]'); if (b) { e.preventDefault(); box.hidden = true; show(hits[Number(b.dataset.i)]); } });
    input.addEventListener('blur', () => setTimeout(() => { box.hidden = true; }, 150));
    $('.pp-browse', el).addEventListener('click', async () => {
      box.hidden = true;
      const f = await finder();
      const q = input.value.trim(), digits = /^\d{3,}$/.test(q);
      const p = await f.pick({ initial: q ? (digits ? { mobile: q } : { name: q }) : {} });
      if (p) show(p);
    });

    const api_ = {
      get value() { return value; },
      async set(uhid) {
        if (!uhid) { show(null); return; }
        try {
          const r = await api.get('/api/patients/search?limit=1&uhid=' + encodeURIComponent(uhid));
          const p = r.items.find((x) => x.uhid === uhid) || r.items[0];
          if (p) show(p); else { input.value = uhid; run(); }
        } catch (e) { ui.toast(e.message, 'error'); }
      },
      clear() { show(null); input.value = ''; },
      focus() { (value ? $('button', picked) : input).focus(); },
      error(msg) { search.classList.toggle('invalid', !!msg); $('.err', search).textContent = msg || ''; if (msg) input.focus(); }
    };
    if (opts.initial) api_.set(opts.initial);
    else if (opts.initialQuery) { input.value = opts.initialQuery; run(); }
    return api_;
  }

  /* ------------------------------------------------------------------ visit type readout */
  function visitTypeHtml(info) {
    if (!info) return '';
    const cls = info.visitType === 'NEW' ? '' : info.visitType === 'FREE_FOLLOWUP' ? 'ok' : 'info';
    let note = '';
    if (info.lastNewVisit) note = `Last new visit ${H.fmtDate(info.lastNewVisit)}; follow-up valid till ${H.fmtDate(info.followUpTill)}`;
    return `<span class="tag ${cls}">${esc(VT[info.visitType])}</span> <strong>${info.fee ? esc(money(info.fee)) : 'No charge'}</strong>${note ? `<div class="help">${esc(note)}</div>` : ''}`;
  }

  /* ------------------------------------------------------------------ token slip */
  function slipHtml(v) {
    const hosp = H.config.hospitalName;
    return `<div class="slip">
      <div class="slip-h">${esc(hosp)}</div>
      <div class="slip-k">${esc((CAT[v.visitCategory] || 'OPD') === 'OPD' ? 'OPD' : CAT[v.visitCategory])} token · ${esc(v.visitNo || '')}</div>
      <div class="slip-token">${esc(v.tokenNo)}</div>
      <div class="slip-doc">Dr ${esc(v.doctorName)}</div>
      <div>${esc(v.departmentName || '')}${v.roomNo ? ' · Room ' + esc(v.roomNo) : ''}</div>
      <hr>
      <div><strong>${esc(v.patientName)}</strong></div>
      <div>${esc(v.uhid)} · ${esc(ageSex(v))}</div>
      <div>${esc(VT[v.visitType] || v.visitType)} · ${v.fee ? esc(money(v.fee)) + (v.billStatus === 'BILLED' ? ' paid' : ' to pay at billing') : 'No charge'}</div>
      <div>Visit ${esc(v.visitNo)}${v.appointmentTime ? ' · Appointment ' + esc(time(v.appointmentTime)) : ''}</div>
      <div>${esc(H.fmtDateTime(v.arrivedAt))}</div>
      ${v.waitingAhead != null ? `<div class="slip-ahead">${v.waitingAhead === 0 ? 'You are next' : esc(v.waitingAhead) + (v.waitingAhead === 1 ? ' patient' : ' patients') + ' ahead of you'}</div>` : ''}
    </div>`;
  }

  /** Prints the slip from a hidden frame, so the page behind is not printed. Sized for 80 mm token printers. */
  function printSlip(v) {
    const f = document.createElement('iframe');
    f.style.cssText = 'position:fixed;right:0;bottom:0;width:0;height:0;border:0';
    document.body.appendChild(f);
    const doc = f.contentDocument;
    doc.open();
    doc.write(`<!doctype html><html><head><meta charset="utf-8"><title>Token ${esc(v.tokenNo)}</title><style>
      @page { size: 80mm auto; margin: 3mm; }
      body { font: 10pt/1.35 Arial, sans-serif; color: #000; margin: 0; }
      .slip { width: 72mm; text-align: center; }
      .slip-h { font-weight: 700; font-size: 10pt; }
      .slip-k { text-transform: uppercase; letter-spacing: .1em; font-size: 8pt; margin-top: 2mm; }
      .slip-token { font-size: 34pt; font-weight: 700; line-height: 1.1; }
      .slip-doc { font-weight: 700; font-size: 11pt; }
      .slip-ahead { margin-top: 2mm; font-weight: 700; }
      hr { border: 0; border-top: 1px dashed #000; margin: 2mm 0; }
    </style></head><body>${slipHtml(v)}</body></html>`);
    doc.close();
    setTimeout(() => {
      try { f.contentWindow.focus(); f.contentWindow.print(); } catch { /* printing blocked */ }
      setTimeout(() => f.remove(), 1000);
    }, 50);
  }

  function slip(v, { autoPrint } = {}) {
    const d = ui.dialog({
      title: `Token ${v.tokenNo} issued`,
      body: `<div class="slip-preview">${slipHtml(v)}</div>`,
      buttons: [{ label: 'Close', value: 'close' }, { label: 'Print token', value: 'print', primary: true }]
    });
    d.classList.add('slip-dialog');
    d.beforeClose = (val) => { if (val === 'print') { printSlip(v); return false; } return true; };
    if (autoPrint) printSlip(v);
    return d.result;
  }

  /* ------------------------------------------------------------------ issue a visit (arrival or walk-in) */
  /**
   * opts: { appointment } to mark a booked patient as arrived, or { uhid, doctorId, departmentId } for a walk-in.
   * Resolves with the new visit, or null if closed.
   */
  async function issueVisit(opts = {}) {
    const appt = opts.appointment || null;
    const body = document.createElement('div');
    body.className = 'issue-visit';
    const [deps, docs] = await Promise.all([departments(), doctors()]).catch((e) => { ui.toast(e.message, 'error'); return [[], []]; });
    const todayDay = isoDay(H.today());

    body.innerHTML = `
      ${appt ? `<div class="alert alert-info" style="margin:0 0 8px"><div><p><strong>Appointment ${esc(time(appt.startTime))}</strong> with Dr ${esc(appt.doctorName)} · ${esc(appt.patientName)}${appt.mobile ? ' · ' + esc(appt.mobile) : ''}${appt.provisional ? '<br>Booked by phone or online before registration. Find the registered patient, or register them first.' : ''}</p></div></div>` : ''}
      <div class="fields">
        <div class="field" style="grid-column:1/-1"><span class="label">Visit</span><div class="seg" id="iv-cat">${Object.entries(CAT).map(([k, l], i) => `<label><input type="radio" name="iv-cat" value="${k}" ${i === 0 ? 'checked' : ''}><span>${l}</span></label>`).join('')}</div></div>
        <div class="pp-host" style="grid-column:1/-1"></div>
        ${appt ? '' : `<div class="field w6"><label for="iv-dep">Department</label><select id="iv-dep"></select></div>
        <div class="field w6"><label for="iv-doc">Doctor <span class="req">*</span></label><select id="iv-doc"></select><span class="help" id="iv-doc-help"></span><span class="err" role="alert"></span></div>`}
        <div class="field" style="grid-column:1/-1"><span class="label">Visit type and fee</span><div id="iv-type" class="iv-type"><span class="help">Choose the patient${appt ? '' : ' and doctor'}</span></div>
          <label class="check" id="iv-new-wrap" hidden><input type="checkbox" id="iv-new"> Charge as a new visit (new complaint)</label></div>
      </div>
      ${appt && appt.provisional ? `<p class="help" style="margin:4px 0 0"><a href="${H.root()}front-office/patient-registration.html?firstName=${encodeURIComponent(appt.patientName || '')}&mobile=${encodeURIComponent(appt.mobile || '')}" target="_blank" rel="noopener">Register ${esc(appt.patientName)} as a new patient</a> (opens a new tab), then search here.</p>` : ''}`;

    const d = ui.dialog({
      title: appt ? 'Patient arrived: issue token' : 'New visit: OPD, emergency or day care',
      body,
      buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Issue token', value: 'ok', primary: true }]
    });
    d.classList.add('dlg-md');

    let typeInfo = null, seq = 0;
    const docSel = $('#iv-doc', body), depSel = $('#iv-dep', body);
    const doctorId = () => (appt ? appt.doctorId : Number(docSel.value) || null);
    const cat = () => ($('input[name="iv-cat"]:checked', body) || {}).value || 'OPD';
    $('#iv-cat', body).addEventListener('change', () => refreshType());

    async function refreshType() {
      const p = picker.value, did = doctorId();
      const box = $('#iv-type', body);
      typeInfo = null;
      $('#iv-new-wrap', body).hidden = true;
      if (!p || !did) { box.innerHTML = `<span class="help">Choose the patient${appt ? '' : ' and doctor'}</span>`; return; }
      const my = ++seq;
      box.innerHTML = '<span class="help">Checking earlier visits…</span>';
      try {
        const info = await api.get(`/api/opd/visit-type?uhid=${encodeURIComponent(p.uhid)}&doctorId=${did}&date=${H.today()}&category=${cat()}`);
        if (my !== seq) return;
        typeInfo = info;
        box.innerHTML = visitTypeHtml(info);
        $('#iv-new-wrap', body).hidden = info.visitType === 'NEW' || cat() !== 'OPD';
      } catch (e) { box.innerHTML = `<span class="help">${esc(e.message)}</span>`; }
    }

    const picker = patientPicker($('.pp-host', body), {
      label: 'Patient',
      initial: appt && !appt.provisional ? appt.uhid : opts.uhid,
      initialQuery: appt && appt.provisional ? appt.mobile : '',
      onChange: refreshType
    });

    if (!appt) {
      const fillDocs = () => {
        const dep = Number(depSel.value) || null;
        const list = docs.filter((x) => !dep || x.departmentId === dep);
        docSel.innerHTML = '<option value="">Select</option>' + list.map((x) => {
          const today = sessionsText(x.sessions, todayDay);
          return `<option value="${x.id}">Dr ${esc(x.name)}${dep ? '' : ' · ' + esc(x.departmentName)}${today ? '' : ' · no OPD today'}</option>`;
        }).join('');
        if (opts.doctorId && list.some((x) => x.id === Number(opts.doctorId))) docSel.value = String(opts.doctorId);
      };
      depSel.innerHTML = '<option value="">All departments</option>' + deps.map((x) => `<option value="${x.id}">${esc(x.name)}</option>`).join('');
      if (opts.departmentId) depSel.value = String(opts.departmentId);
      fillDocs();
      const docHelp = () => {
        const x = docs.find((y) => y.id === Number(docSel.value));
        const t = x ? sessionsText(x.sessions, todayDay) : '';
        $('#iv-doc-help', body).textContent = x ? (t ? `Today ${t}${x.roomNo ? ' · Room ' + x.roomNo : ''}` : 'No OPD session today. The token is still issued.') : '';
      };
      depSel.addEventListener('change', () => { fillDocs(); docHelp(); refreshType(); });
      docSel.addEventListener('change', () => { docSel.closest('.field').classList.remove('invalid'); docHelp(); refreshType(); });
      docHelp();
    }
    setTimeout(() => picker.focus(), 30);

    let created = null;
    d.beforeClose = (v) => {
      if (v !== 'ok') return true;
      (async () => {
        const p = picker.value;
        if (!p) { picker.error('Choose the patient'); return; }
        if (!appt && !docSel.value) { const f = docSel.closest('.field'); f.classList.add('invalid'); $('.err', f).textContent = 'Choose the doctor'; docSel.focus(); return; }
        const btn = $('[data-v="ok"]', d);
        btn.disabled = true;
        try {
          created = await api.post('/api/opd/visits', {
            uhid: p.uhid, doctorId: doctorId(), appointmentId: appt ? appt.id : null,
            visitType: $('#iv-new', body).checked ? 'NEW' : null, category: cat()
          });
          d.close('done');
        } catch (e) {
          btn.disabled = false;
          if (e.errors && e.errors.uhid) picker.error(e.errors.uhid[0]); else ui.toast(e.message, 'error');
        }
      })();
      return false;
    };
    await d.result;
    if (created) await slip(created);
    return created;
  }

  /** Asks for a reason. Resolves with the text, or null if closed. */
  async function askReason(title, label, okLabel) {
    const body = document.createElement('div');
    body.innerHTML = `<div class="field"><label for="rs-text">${esc(label || 'Reason')} <span class="req">*</span></label>
      <input id="rs-text" type="text" maxlength="150" autocomplete="off"><span class="err" role="alert"></span></div>`;
    const d = ui.dialog({ title, body, buttons: [{ label: 'Back', value: 'cancel' }, { label: okLabel || 'Confirm', value: 'ok', danger: true }] });
    const inp = $('#rs-text', body);
    setTimeout(() => inp.focus(), 30);
    let text = null;
    inp.addEventListener('keydown', (e) => { if (e.key === 'Enter') { e.preventDefault(); $('[data-v="ok"]', d).click(); } });
    d.beforeClose = (v) => {
      if (v !== 'ok') return true;
      const t = inp.value.trim();
      if (t.length < 3) { inp.closest('.field').classList.add('invalid'); $('.err', body).textContent = 'Write at least a few words'; inp.focus(); return false; }
      text = t;
      return true;
    };
    await d.result;
    return text;
  }

  H.opd = {
    VT, CAT, catTag, VISIT_STATUS, APPT_STATUS, SOURCES, DAYS, DAYS_LONG,
    time, money, isoDay, addDays, dayLabel, ageSex, minutesSince, sessionsText,
    departments, doctors, loadLookups, patientPicker, finder, visitTypeHtml, slip, slipHtml, printSlip, issueVisit, askReason
  };
})();
