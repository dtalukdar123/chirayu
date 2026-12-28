/*
 * CRM (change 107): shared pieces for the CRM screens.
 *   HMIS.crm.setup()                    the lists (sources, lost reasons, departments, users, campaigns, doctors), loaded once
 *   HMIS.crm.leadForm(lead?)            add or change a lead; resolves to the saved lead id (or null)
 *   HMIS.crm.openLead(id, onChange)     the lead card: details, actions (log a contact, book, convert, lost, give to), timeline, follow-ups
 *   HMIS.crm.stageTag(stage), .prioTag(p), .dueText(date)
 */
(function () {
  const H = window.HMIS;
  const { $, $$, esc, api, ui } = H;
  const C = {};
  let setupP = null;
  C.setup = () => (setupP = setupP || api.get('/api/crm/setup'));

  const STAGE_TONE = { NEW: 'info', CONTACTED: '', INTERESTED: 'warn', BOOKED: 'info', CONVERTED: 'ok', LOST: 'muted' };
  const STAGE_NAME = { NEW: 'New', CONTACTED: 'Contacted', INTERESTED: 'Interested', BOOKED: 'Appointment booked', CONVERTED: 'Converted', LOST: 'Lost' };
  C.STAGE_NAME = STAGE_NAME;
  C.stageTag = (s) => `<span class="tag ${STAGE_TONE[s] || ''}">${esc(STAGE_NAME[s] || s)}</span>`;
  C.prioTag = (p) => p === 'HOT' ? '<span class="tag danger">Hot</span>' : p === 'COLD' ? '<span class="tag muted">Cold</span>' : '<span class="tag">Warm</span>';
  const todayIso = () => { const d = new Date(Date.now() + (330 + new Date().getTimezoneOffset()) * 60000); return d.toISOString().slice(0, 10); };
  C.todayIso = todayIso;
  const addDays = (iso, n) => { const d = new Date(iso + 'T00:00:00Z'); d.setUTCDate(d.getUTCDate() + n); return d.toISOString().slice(0, 10); };
  C.addDays = addDays;
  /** "Today", "Tomorrow", "3 days late", or the date. */
  C.dueText = (iso) => {
    if (!iso) return '';
    const d = String(iso).slice(0, 10), t = todayIso();
    const days = Math.round((new Date(d) - new Date(t)) / 86400000);
    if (days === 0) return '<span class="tag warn">Today</span>';
    if (days === 1) return 'Tomorrow';
    if (days < 0) return `<span class="tag danger">${-days} day${days === -1 ? '' : 's'} late</span>`;
    return H.fmtDate(d);
  };
  const opts = (list, val, ph, vk = 'code', lk = 'name') => (ph !== null ? `<option value="">${esc(ph || 'Choose…')}</option>` : '') +
    list.map((x) => `<option value="${esc(x[vk])}" ${String(x[vk]) === String(val ?? '') ? 'selected' : ''}>${esc(x[lk])}</option>`).join('');
  const fieldErrors = (box, e) => {
    $$('.field-error', box).forEach((x) => x.remove());
    if (!e.errors) return;
    Object.entries(e.errors).forEach(([k, msgs]) => {
      const el = box.querySelector(`[name="${k}" i]`);
      if (el) el.closest('.field').insertAdjacentHTML('beforeend', `<span class="field-error" style="color:var(--danger);font-size:var(--fs-xs)">${esc(msgs[0])}</span>`);
    });
  };
  const val = (box, n) => { const el = box.querySelector(`[name="${n}"]`); return el ? el.value.trim() : ''; };
  const num = (v) => (v === '' || v == null ? null : Number(v));

  /**
   * A text box that finds a referrer on the CRM list (change 108). input.dataset.referrerId holds the chosen id ('' when the text is not one of them).
   * onPick(referrer) is called when one is chosen.
   */
  C.referrerPicker = (input, onPick) => {
    const id = 'rfl-' + Math.random().toString(36).slice(2);
    const dl = document.createElement('datalist'); dl.id = id; input.after(dl); input.setAttribute('list', id);
    let found = [], t = null;
    const label = (r) => `${r.name}${r.organisation ? ' · ' + r.organisation : ''}${r.city ? ' · ' + r.city : ''} (${r.code})`;
    const match = () => { const r = found.find((x) => label(x) === input.value); input.dataset.referrerId = r ? String(r.id) : ''; if (r) { input.value = r.name; if (onPick) onPick(r); } };
    input.addEventListener('input', () => {
      if (found.some((x) => label(x) === input.value)) { match(); return; }
      input.dataset.referrerId = '';
      clearTimeout(t); t = setTimeout(async () => {
        try { found = await api.get('/api/crm/referrers/pick?q=' + encodeURIComponent(input.value.trim())); } catch { found = []; }
        dl.innerHTML = found.map((r) => `<option value="${esc(label(r))}">`).join('');
      }, 250);
    });
    input.addEventListener('change', match);
  };

  /** Add or change a lead. */
  C.leadForm = async (l) => {
    const S = await C.setup();
    const body = document.createElement('div');
    body.className = 'fields crm-form';
    body.innerHTML = `
      <div class="field w5"><label>Name *</label><input name="name" maxlength="120" value="${esc(l ? l.name : '')}" autocomplete="off"></div>
      <div class="field w3"><label>Mobile *</label><input name="mobile" inputmode="numeric" maxlength="14" value="${esc(l ? l.mobile : '')}"></div>
      <div class="field w2"><label>Gender</label><select name="gender"><option value="">—</option>${[['M', 'Male'], ['F', 'Female'], ['O', 'Other']].map(([k, v]) => `<option value="${k}" ${l && l.gender === k ? 'selected' : ''}>${v}</option>`).join('')}</select></div>
      <div class="field w2"><label>Age (years)</label><input name="ageYears" type="number" min="0" max="120" value="${l && l.ageYears != null ? l.ageYears : ''}"></div>
      <div class="field w3"><label>Came from *</label><select name="sourceCode">${opts(S.sources, l ? l.sourceCode : 'CALL')}</select></div>
      <div class="field w3"><label>Campaign</label><select name="campaignId">${opts(S.campaigns.map((c) => ({ code: c.id, name: `${c.name} · ${c.no}` })), l ? l.campaignId : '', 'None')}</select></div>
      <div class="field w3"><label>Department</label><select name="departmentId">${opts(S.departments.map((d) => ({ code: d.id, name: d.name })), l ? l.departmentId : '', 'Not known')}</select></div>
      <div class="field w3"><label>Priority</label><select name="priority">${[['HOT', 'Hot: wants it soon'], ['WARM', 'Warm'], ['COLD', 'Cold: only asking']].map(([k, v]) => `<option value="${k}" ${(l ? l.priority : 'WARM') === k ? 'selected' : ''}>${v}</option>`).join('')}</select></div>
      <div class="field w8"><label>What they asked about</label><input name="interest" maxlength="200" placeholder="e.g. knee replacement cost, cardiology OPD timing" value="${esc(l ? l.interest || '' : '')}"></div>
      <div class="field w4"><label>City or area</label><input name="city" maxlength="60" value="${esc(l ? l.city || '' : '')}"></div>
      <div class="field w4"><label>E-mail</label><input name="email" type="email" maxlength="120" value="${esc(l ? l.email || '' : '')}"></div>
      <div class="field w4"><label>Referred by (from the list)</label><input name="referrer" maxlength="120" placeholder="Type to find the doctor or hospital" value="${esc(l ? l.referrerName || '' : '')}" data-referrer-id="${l && l.referrerId ? l.referrerId : ''}"></div>
      <div class="field w4"><label>UHID (if already a patient)</label><input name="uhid" maxlength="30" style="text-transform:uppercase" value="${esc(l ? l.uhid || '' : '')}"></div>
      ${!l && S.canManage ? `<div class="field w4"><label>Give to</label><select name="ownerUserId">${opts(S.users.map((u) => ({ code: u.id, name: u.name })), S.me, 'Nobody yet')}</select></div>` : ''}
      ${!l ? `<div class="field w4"><label>First call on</label><input name="followUpDate" type="date" min="${todayIso()}" value="${todayIso()}"></div>
      <div class="field w8"><label>Note for the call</label><input name="followUpNote" maxlength="300" placeholder="e.g. send the package rates"></div>` : ''}
      <div class="field w12"><label>Notes</label><textarea name="notes" rows="2" maxlength="1000">${esc(l ? l.notes || '' : '')}</textarea></div>`;
    C.referrerPicker($('[name="referrer"]', body));
    const d = ui.dialog({ title: l ? 'Change lead ' + l.leadNo : 'New lead', body, wide: true, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: l ? 'Save' : 'Save lead', value: 'save', primary: true }] });
    let savedId = null;
    const send = async (force) => {
      const b = {
        name: val(body, 'name'), mobile: val(body, 'mobile'), gender: val(body, 'gender') || null, ageYears: num(val(body, 'ageYears')), sourceCode: val(body, 'sourceCode'),
        campaignId: num(val(body, 'campaignId')), departmentId: num(val(body, 'departmentId')), priority: val(body, 'priority'), interest: val(body, 'interest') || null,
        city: val(body, 'city') || null, email: val(body, 'email') || null, uhid: val(body, 'uhid') || null, notes: val(body, 'notes') || null,
        ownerUserId: body.querySelector('[name="ownerUserId"]') ? num(val(body, 'ownerUserId')) : null,
        followUpDate: val(body, 'followUpDate') || null, followUpNote: val(body, 'followUpNote') || null, force,
        referrerId: num($('[name="referrer"]', body).dataset.referrerId || '')
      };
      try { savedId = (await api.post('/api/crm/leads' + (l ? '?id=' + l.id : ''), b)).id; ui.toast(l ? 'Lead saved' : 'Lead added'); return true; }
      catch (e) {
        if (e.status === 409 && !l) {
          if (await ui.confirm('This mobile already has an open lead', e.message, 'Save as a new lead')) return send(true);
          return false;
        }
        fieldErrors(body, e); ui.toast(e.message, 'error'); return false;
      }
    };
    d.beforeClose = (v) => (v === 'save' ? send(false) : true);
    $('[name="name"]', body).focus();
    await d.result;
    return savedId;
  };

  /** Log a call, visit or message; move the stage; plan the next follow-up. stage: preset target (e.g. LOST). */
  C.logContact = async (lead, preset) => {
    const S = await C.setup();
    const lost = preset === 'LOST';
    const body = document.createElement('div');
    body.className = 'fields crm-form';
    body.innerHTML = lost ? `
      <div class="field w6"><label>Why is it lost? *</label><select name="lostCode">${opts(S.lost, '')}</select></div>
      <div class="field w12"><label>More detail</label><input name="lostNote" maxlength="200"></div>` : `
      <div class="field w4"><label>What was done</label><select name="kind">${opts(S.activityKinds, 'CALL', null)}</select></div>
      <div class="field w8"><label>Move the lead to</label><select name="stageTo"><option value="">Keep as ${esc(STAGE_NAME[lead.stage])}</option>
        ${['CONTACTED', 'INTERESTED'].filter((s) => s !== lead.stage).map((s) => `<option value="${s}">${STAGE_NAME[s]}</option>`).join('')}</select></div>
      <div class="field w12"><label>What happened *</label><textarea name="outcome" rows="2" maxlength="500" placeholder="e.g. asked for the package rates; will decide after talking to family"></textarea></div>
      <div class="field w4"><label>Next follow-up</label><input name="followUpDate" type="date" min="${todayIso()}" value="${addDays(todayIso(), 2)}"></div>
      <div class="field w8"><label>Note for the next call</label><input name="followUpNote" maxlength="300"></div>
      <p class="help" style="grid-column:1/-1;margin:0">Clear the date if no further call is needed. Booking an appointment or converting the lead are separate buttons on the lead.</p>`;
    const d = ui.dialog({ title: (lost ? 'Mark lost: ' : 'Log a contact: ') + lead.name, body, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: lost ? 'Mark lost' : 'Save', value: 'save', primary: !lost, danger: lost }] });
    let done = false;
    d.beforeClose = async (v) => {
      if (v !== 'save') return true;
      const b = lost ? { kind: 'NOTE', stageTo: 'LOST', lostCode: val(body, 'lostCode') || null, lostNote: val(body, 'lostNote') || null }
        : { kind: val(body, 'kind'), stageTo: val(body, 'stageTo') || null, outcome: val(body, 'outcome') || null, followUpDate: val(body, 'followUpDate') || null, followUpNote: val(body, 'followUpNote') || null };
      try { await api.post('/api/crm/leads/activity?id=' + lead.id, b); done = true; ui.toast('Saved'); return true; }
      catch (e) { fieldErrors(body, e); ui.toast(e.message, 'error'); return false; }
    };
    await d.result;
    return done;
  };

  /** Book an OPD appointment: department, doctor, day, free slot. */
  C.book = async (lead) => {
    const S = await C.setup();
    const body = document.createElement('div');
    body.innerHTML = `<div class="crm-form">
      <div class="field w4"><label>Department</label><select name="dep">${opts(S.departments.filter((d) => S.doctors.some((x) => x.departmentId === d.id)).map((d) => ({ code: d.id, name: d.name })), lead.departmentId || '', 'All')}</select></div>
      <div class="field w5"><label>Doctor *</label><select name="doctorId"></select></div>
      <div class="field w3"><label>Day *</label><input name="date" type="date" min="${todayIso()}" value="${todayIso()}"></div>
      <div class="field w12"><label>Remarks</label><input name="remarks" maxlength="200" value="${esc(lead.interest || '')}"></div></div>
      <div class="crm-slots" style="margin-top:10px"><span class="help">Choose the doctor and the day.</span></div>
      <p class="help" style="margin:8px 0 0">${lead.uhid ? `Booked for patient ${esc(lead.uhid)}.` : `Booked under the lead's name and mobile; the front office registers the patient when they come.`}</p>`;
    const docSel = $('[name="doctorId"]', body);
    const fillDocs = () => { const dep = Number($('[name="dep"]', body).value || 0); docSel.innerHTML = opts(S.doctors.filter((x) => !dep || x.departmentId === dep).map((x) => ({ code: x.id, name: `${x.name}${x.department ? ' · ' + x.department : ''}` })), '', 'Choose the doctor'); };
    fillDocs();
    let slot = null;
    const loadSlots = async () => {
      slot = null;
      const box = $('.crm-slots', body), doc = docSel.value, date = val(body, 'date');
      if (!doc || !date) { box.innerHTML = '<span class="help">Choose the doctor and the day.</span>'; return; }
      box.innerHTML = '<span class="help">Loading…</span>';
      try {
        const x = await api.get(`/api/crm/slots?doctorId=${doc}&date=${date}`);
        if (x.onLeave) { box.innerHTML = `<span class="tag warn">On leave${x.leaveReason ? ': ' + esc(x.leaveReason) : ''}</span>`; return; }
        const free = x.slots.filter((s) => s.status === 'free');
        box.innerHTML = free.length ? free.map((s) => `<button type="button" class="chip" data-t="${esc(s.time)}">${esc(s.time)}</button>`).join(' ')
          : '<span class="help">No free slot on this day. Try another day.</span>';
      } catch (e) { box.innerHTML = `<span class="help">${esc(e.message)}</span>`; }
    };
    $('[name="dep"]', body).addEventListener('change', () => { fillDocs(); loadSlots(); });
    docSel.addEventListener('change', loadSlots); $('[name="date"]', body).addEventListener('change', loadSlots);
    $('.crm-slots', body).addEventListener('click', (e) => { const b = e.target.closest('[data-t]'); if (!b) return; slot = b.dataset.t; $$('[data-t]', body).forEach((x) => x.setAttribute('aria-pressed', String(x === b))); });
    const d = ui.dialog({ title: 'Book an appointment: ' + lead.name, body, wide: true, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Book', value: 'save', primary: true }] });
    let booked = null;
    d.beforeClose = async (v) => {
      if (v !== 'save') return true;
      if (!slot) { ui.toast('Choose a free slot', 'error'); return false; }
      try { booked = await api.post('/api/crm/leads/book?id=' + lead.id, { doctorId: Number(docSel.value), date: val(body, 'date'), startTime: slot, remarks: val(body, 'remarks') || null }); ui.toast(`Booked with ${booked.doctorName} at ${booked.startTime}`); return true; }
      catch (e) { ui.toast(e.message, 'error'); if (e.status === 409) loadSlots(); return false; }
    };
    await d.result;
    return booked;
  };

  const KIND_NAME = { CALL: 'Call', VISIT: 'Visit', WHATSAPP: 'WhatsApp', SMS: 'SMS', EMAIL: 'E-mail', NOTE: 'Note', STAGE: 'Stage', ASSIGN: 'Given to', BOOK: 'Appointment', CREATE: 'Lead added' };

  /** The lead card. onChange() is called after anything is saved. */
  C.openLead = async (id, onChange) => {
    const S = await C.setup();
    const body = document.createElement('div');
    body.className = 'crm-card';
    const d = ui.dialog({ title: 'Lead', body, wide: true, buttons: [{ label: 'Close', value: 'close' }] });
    let changed = false;
    const after = async () => { changed = true; await draw(); };
    async function draw() {
      let x;
      try { x = await api.get('/api/crm/leads/one?id=' + id); } catch (e) { body.innerHTML = `<div class="empty"><strong>${esc(e.message)}</strong></div>`; return; }
      const l = x.lead, open = !['CONVERTED', 'LOST'].includes(l.stage), work = S.canWork || S.canManage;
      $('.modal-head h2', d).textContent = `${l.name} · ${l.leadNo}`;
      const tel = String(l.mobile || '');
      body.innerHTML = `
        <div class="crm-top">
          <div>
            <div class="crm-tags">${C.stageTag(l.stage)} ${C.prioTag(l.priority)} ${l.uhid ? `<span class="tag ok">Patient ${esc(l.uhid)}</span>` : ''}</div>
            <div class="crm-big"><a href="tel:${esc(tel)}">${esc(tel)}</a>${l.email ? ` · ${esc(l.email)}` : ''}</div>
            <div class="help">${[l.gender === 'M' ? 'Male' : l.gender === 'F' ? 'Female' : l.gender ? 'Other' : '', l.ageYears != null ? l.ageYears + ' y' : '', l.city].filter(Boolean).map(esc).join(' · ')}</div>
          </div>
          <dl class="crm-dl">
            <dt>Asked about</dt><dd>${esc(l.interest || '—')}${l.departmentName ? ` <span class="help">(${esc(l.departmentName)})</span>` : ''}</dd>
            <dt>Came from</dt><dd>${esc(l.sourceName || l.sourceCode)}${l.campaignName ? ` · ${esc(l.campaignName)}` : ''}${l.referrerName ? ` · referred by ${esc(l.referrerName)}` : ''}</dd>
            <dt>With</dt><dd>${esc(l.ownerName || 'Nobody yet')}</dd>
            <dt>Next follow-up</dt><dd>${l.nextFollowUp ? C.dueText(l.nextFollowUp) : '—'}</dd>
            <dt>Added</dt><dd>${H.fmtDateTime(l.createdAt)}</dd>
            ${l.stage === 'LOST' ? `<dt>Lost</dt><dd>${esc(l.lostName || '')}${l.lostNote ? ' · ' + esc(l.lostNote) : ''}</dd>` : ''}
          </dl>
        </div>
        ${x.appointment ? `<div class="crm-appt">Appointment: <b>${esc(x.appointment.doctorName)}</b>${x.appointment.departmentName ? ' · ' + esc(x.appointment.departmentName) : ''} on <b>${H.fmtDate(x.appointment.date)}</b> at <b>${esc(x.appointment.startTime)}</b> <span class="tag ${x.appointment.status === 'ARRIVED' ? 'ok' : x.appointment.status === 'BOOKED' ? 'info' : 'muted'}">${esc(x.appointment.status.toLowerCase())}</span></div>` : ''}
        ${l.notes ? `<p class="crm-notes">${esc(l.notes)}</p>` : ''}
        ${work ? `<div class="crm-acts">
          ${open ? `<button class="btn btn-primary btn-sm" data-a="log">Log a contact</button>
            <button class="btn btn-sm" data-a="book">Book appointment</button>
            <button class="btn btn-sm" data-a="convert">Became a patient</button>
            <button class="btn btn-sm" data-a="lost">Mark lost</button>` : ''}
          ${l.stage === 'LOST' ? '<button class="btn btn-sm" data-a="reopen">Reopen</button>' : ''}
          ${S.canManage ? '<button class="btn btn-sm" data-a="assign">Give to…</button>' : (open && !l.ownerUserId && S.canWork ? '<button class="btn btn-sm" data-a="take">Take this lead</button>' : '')}
          <button class="btn btn-sm btn-ghost" data-a="edit">${H.icon('edit')} Change details</button>
          ${open ? '<button class="btn btn-sm btn-ghost" data-a="fu">+ Follow-up</button>' : ''}
        </div>` : ''}
        ${x.matches.length && !l.uhid ? `<div class="crm-match"><b>Registered patients with this mobile:</b> ${x.matches.map((m) => `<button class="chip" data-uhid="${esc(m.uhid)}" ${work && open ? '' : 'disabled'}>${esc(m.name)} · ${esc(m.uhid)}</button>`).join(' ')} <span class="help">${work && open ? 'Click to link the lead to the patient (converted).' : ''}</span></div>` : ''}
        ${x.others.length ? `<div class="help" style="margin-top:6px">Other leads for this mobile: ${x.others.map((o) => `${esc(o.leadNo)} (${esc(STAGE_NAME[o.stage])}, ${H.fmtDate(o.createdAt)})`).join(', ')}</div>` : ''}
        <div class="crm-cols">
          <section><h3>Timeline</h3><ol class="crm-tl">${x.activities.map((a) => `<li><span class="when">${H.fmtDateTime(a.at)}</span>
            <b>${esc(KIND_NAME[a.kind] || a.kind)}</b>${a.kind === 'STAGE' ? `: ${esc(STAGE_NAME[a.stageFrom] || '')} → ${esc(STAGE_NAME[a.stageTo] || '')}` : ''}${a.outcome ? ` — ${esc(a.outcome)}` : ''}
            <span class="help"> · ${esc(a.byName || a.byUser)}</span></li>`).join('')}</ol></section>
          <section><h3>Follow-ups</h3>${x.followUps.length ? `<table class="data"><tbody>${x.followUps.map((f) => `<tr><td>${f.status === 'OPEN' ? C.dueText(f.dueDate) : H.fmtDate(f.dueDate)}</td>
            <td>${esc(f.note || '')}${f.outcome ? `<div class="help">${esc(f.outcome)}</div>` : ''}</td><td>${f.status === 'OPEN' ? '<span class="tag info">open</span>' : `<span class="tag ${f.status === 'DONE' ? 'ok' : 'muted'}">${f.status.toLowerCase()}</span>`}</td></tr>`).join('')}</tbody></table>` : '<p class="help">None.</p>'}</section>
        </div>`;
      body.onclick = async (e) => {
        const b = e.target.closest('[data-a],[data-uhid]'); if (!b) return;
        const a = b.dataset.a;
        try {
          if (b.dataset.uhid) {
            if (await ui.confirm('Link to this patient?', `The lead becomes converted, linked to ${b.dataset.uhid}.`, 'Link and convert')) { await api.post('/api/crm/leads/convert?id=' + id, { uhid: b.dataset.uhid }); ui.toast('Lead converted'); await after(); }
          } else if (a === 'log') { if (await C.logContact(l)) await after(); }
          else if (a === 'lost') { if (await C.logContact(l, 'LOST')) await after(); }
          else if (a === 'book') { if (await C.book(l)) await after(); }
          else if (a === 'edit') { if (await C.leadForm(l)) await after(); }
          else if (a === 'reopen') { await api.post('/api/crm/leads/reopen?id=' + id, {}); ui.toast('Lead reopened'); await after(); }
          else if (a === 'take') { await api.post('/api/crm/leads/assign?id=' + id, { ownerUserId: S.me }); ui.toast('The lead is yours'); await after(); }
          else if (a === 'convert') {
            const bx = document.createElement('div'); bx.className = 'fields crm-form';
            bx.innerHTML = `<div class="field w6"><label>Patient's UHID *</label><input name="uhid" maxlength="30" style="text-transform:uppercase" value="${esc(x.matches[0] ? x.matches[0].uhid : '')}"></div>
              <p class="help" style="grid-column:1/-1;margin:0">Register the patient at the front office first if needed. A lead with a booked appointment is converted by itself when the patient comes.</p>`;
            const dd = ui.dialog({ title: 'Became a patient', body: bx, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Convert', value: 'ok', primary: true }] });
            dd.beforeClose = async (v) => { if (v !== 'ok') return true; try { await api.post('/api/crm/leads/convert?id=' + id, { uhid: val(bx, 'uhid') }); ui.toast('Lead converted'); return true; } catch (er) { ui.toast(er.message, 'error'); return false; } };
            if ((await dd.result) === 'ok') await after();
          } else if (a === 'assign') {
            const bx = document.createElement('div'); bx.className = 'fields crm-form';
            bx.innerHTML = `<div class="field w8"><label>Give the lead to</label><select name="o">${opts(S.users.map((u) => ({ code: u.id, name: u.name })), l.ownerUserId || '', 'Nobody')}</select></div>`;
            const dd = ui.dialog({ title: 'Give to…', body: bx, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Save', value: 'ok', primary: true }] });
            dd.beforeClose = async (v) => { if (v !== 'ok') return true; try { await api.post('/api/crm/leads/assign?id=' + id, { ownerUserId: num(val(bx, 'o')) }); ui.toast('Saved'); return true; } catch (er) { ui.toast(er.message, 'error'); return false; } };
            if ((await dd.result) === 'ok') await after();
          } else if (a === 'fu') {
            const bx = document.createElement('div'); bx.className = 'fields crm-form';
            bx.innerHTML = `<div class="field w4"><label>On *</label><input name="dueDate" type="date" min="${todayIso()}" value="${addDays(todayIso(), 1)}"></div>
              <div class="field w8"><label>Note</label><input name="note" maxlength="300"></div>`;
            const dd = ui.dialog({ title: 'Add a follow-up', body: bx, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Add', value: 'ok', primary: true }] });
            dd.beforeClose = async (v) => { if (v !== 'ok') return true; try { await api.post('/api/crm/followups', { leadId: id, dueDate: val(bx, 'dueDate'), note: val(bx, 'note') || null }); ui.toast('Follow-up added'); return true; } catch (er) { ui.toast(er.message, 'error'); return false; } };
            if ((await dd.result) === 'ok') await after();
          }
        } catch (er) { ui.toast(er.message, 'error'); }
      };
    }
    await draw();
    await d.result;
    if (changed && onChange) onChange();
  };

  /* ---------------- change 108: field visits and tasks (MDL) ---------------- */
  const PURPOSES = [['INTRO', 'Introduction'], ['FOLLOWUP', 'Follow-up'], ['RELATION', 'Relationship visit'], ['CAMP', 'Camp planning'], ['ISSUE', 'Complaint or issue'], ['COLLECT', 'Collect a referral'], ['OTHER', 'Other']];
  C.PURPOSES = Object.fromEntries(PURPOSES);
  /** Log a done visit or plan one. v: { id?, referrerId?, referrerName?, placeName?, status, visitDate?, purpose?, metWith?, outcome?, nextVisit?, userId? } */
  C.visitForm = async (v) => {
    const S = await C.setup();
    const plan = v.status === 'PLANNED';
    const bx = document.createElement('div'); bx.className = 'fields crm-form';
    bx.innerHTML = `
      <div class="field w6"><label>Whom *</label><input name="referrer" maxlength="150" placeholder="Type to find on the list, or write a new place" value="${esc(v.referrerName || v.placeName || '')}" data-referrer-id="${v.referrerId || ''}"></div>
      <div class="field w3"><label>Day *</label><input name="visitDate" type="date" ${plan ? `min="${todayIso()}"` : `max="${todayIso()}"`} value="${v.visitDate ? String(v.visitDate).slice(0, 10) : (plan ? addDays(todayIso(), 1) : todayIso())}"></div>
      <div class="field w3"><label>Purpose</label><select name="purpose">${PURPOSES.map(([k, n]) => `<option value="${k}" ${(v.purpose || 'FOLLOWUP') === k ? 'selected' : ''}>${n}</option>`).join('')}</select></div>
      ${plan ? '' : `<div class="field w6"><label>Met with</label><input name="metWith" maxlength="120" value="${esc(v.metWith || '')}" placeholder="e.g. Dr Sharma and his receptionist"></div>
      <div class="field w3"><label>Next visit</label><input name="nextVisit" type="date" min="${addDays(todayIso(), 1)}" value="${v.nextVisit ? String(v.nextVisit).slice(0, 10) : ''}"></div>
      <div class="field w3"><label class="check" style="margin-top:18px"><input type="checkbox" name="loc"> Add my location</label></div>
      <div class="field w12"><label>What came of it *</label><textarea name="outcome" rows="3" maxlength="1000" placeholder="e.g. promised to send knee cases; asked for camp in March">${esc(v.outcome || '')}</textarea></div>`}`;
    C.referrerPicker($('[name="referrer"]', bx));
    const d = ui.dialog({ title: plan ? 'Plan a visit' : 'Log a visit', body: bx, wide: true, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Save', value: 'ok', primary: true }] });
    let ok = false;
    d.beforeClose = async (k) => {
      if (k !== 'ok') return true;
      const g = (n) => { const el = bx.querySelector(`[name="${n}"]`); return el ? el.value.trim() : ''; };
      const rid = Number($('[name="referrer"]', bx).dataset.referrerId) || null;
      const b = { visitDate: g('visitDate') || null, referrerId: rid, placeName: rid ? null : g('referrer') || null, purpose: g('purpose'), status: v.status || 'DONE',
        metWith: g('metWith') || null, outcome: g('outcome') || null, nextVisit: g('nextVisit') || null, userId: v.userId || null };
      const loc = bx.querySelector('[name="loc"]');
      if (loc && loc.checked && navigator.geolocation) {
        try { const p = await new Promise((res, rej) => navigator.geolocation.getCurrentPosition(res, rej, { timeout: 8000 })); b.lat = Math.round(p.coords.latitude * 1e6) / 1e6; b.lng = Math.round(p.coords.longitude * 1e6) / 1e6; }
        catch { ui.toast('The location could not be read; saved without it'); }
      }
      try { await api.post('/api/crm/visits' + (v.id ? '?id=' + v.id : ''), b); ok = true; ui.toast(plan ? 'Visit planned' : 'Visit saved'); return true; }
      catch (e) { fieldErrors(bx, e); ui.toast(e.message, 'error'); return false; }
    };
    await d.result;
    return ok;
  };

  /** A task (MDL) for oneself or others. t: { id?, title?, detail?, dueDate?, priority?, assignees?: [userId], referrerId?, referrerName?, leadId? } */
  C.taskForm = async (t) => {
    const S = await C.setup();
    const mine = new Set((t.assignees && t.assignees.length) ? t.assignees : [S.me]);
    const bx = document.createElement('div'); bx.className = 'fields crm-form';
    bx.innerHTML = `<div class="field w8"><label>Task *</label><input name="title" maxlength="150" value="${esc(t.title || '')}" placeholder="e.g. Deliver camp posters to Dr Sharma"></div>
      <div class="field w2"><label>Due *</label><input name="dueDate" type="date" value="${t.dueDate ? String(t.dueDate).slice(0, 10) : addDays(todayIso(), 1)}"></div>
      <div class="field w2"><label>Priority</label><select name="priority">${[['HIGH', 'High'], ['NORMAL', 'Normal'], ['LOW', 'Low']].map(([k, n]) => `<option value="${k}" ${(t.priority || 'NORMAL') === k ? 'selected' : ''}>${n}</option>`).join('')}</select></div>
      <div class="field w12"><label>Details</label><textarea name="detail" rows="2" maxlength="1000">${esc(t.detail || '')}</textarea></div>
      <div class="field w6"><label>About a referrer</label><input name="referrer" maxlength="120" value="${esc(t.referrerName || '')}" data-referrer-id="${t.referrerId || ''}" placeholder="Optional"></div>
      <fieldset class="field w12" style="border:0;padding:0;margin:0"><legend style="font-size:var(--fs-xs);color:var(--ink-2)">For</legend>
        <div style="display:flex;flex-wrap:wrap;gap:4px 14px">${S.users.map((u) => `<label class="check"><input type="checkbox" name="who" value="${u.id}" ${mine.has(u.id) ? 'checked' : ''}> ${esc(u.name)}${u.id === S.me ? ' (me)' : ''}</label>`).join('')}</div></fieldset>`;
    C.referrerPicker($('[name="referrer"]', bx));
    const d = ui.dialog({ title: t.id ? 'Change task' : 'New task (MDL)', body: bx, wide: true, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Save', value: 'ok', primary: true }] });
    let ok = false;
    d.beforeClose = async (k) => {
      if (k !== 'ok') return true;
      const g = (n) => bx.querySelector(`[name="${n}"]`).value.trim();
      const b = { title: g('title'), dueDate: g('dueDate') || null, priority: g('priority'), detail: g('detail') || null, referrerId: Number($('[name="referrer"]', bx).dataset.referrerId) || null,
        leadId: t.leadId || null, assigneeIds: $$('[name="who"]:checked', bx).map((x) => Number(x.value)) };
      try { await api.post('/api/crm/tasks' + (t.id ? '?id=' + t.id : ''), b); ok = true; ui.toast('Task saved'); return true; }
      catch (e) { fieldErrors(bx, e); ui.toast(e.message, 'error'); return false; }
    };
    await d.result;
    return ok;
  };

  /* ---------------- change 112: feedback ---------------- */
  C.npsBand = (n) => (n >= 9 ? 'g' : n >= 7 ? 'p' : 'd');
  C.npsTag = (n) => `<span class="nps-tag ${C.npsBand(n)}" title="${n >= 9 ? 'Promoter' : n >= 7 ? 'Passive' : 'Detractor'}">${n}</span>`;
  /** Draws the questions and the NPS question into box; returns read() giving { nps, answers, comments, givenBy } or null with a message. */
  C.feedbackFields = (box, questions, opts) => {
    const o = opts || {};
    box.innerHTML = `<div class="fb-q"><div class="t"><b>${esc(o.npsText || 'How likely are you to recommend us to family and friends?')}</b><div class="help">0 = not at all, 10 = certainly</div></div>
        <div class="fb-nps" data-nps>${Array.from({ length: 11 }, (_, i) => `<button type="button" data-v="${i}" aria-label="${i}">${i}</button>`).join('')}</div></div>
      ${questions.map((q) => `<div class="fb-q" data-q="${q.id}" data-t="${q.answerType}"><div class="t">${esc(q.text)}</div>
        ${q.answerType === 'RATING' ? `<div class="fb-stars">${[1, 2, 3, 4, 5].map((i) => `<button type="button" data-v="${i}" aria-label="${i} of 5">★</button>`).join('')}</div>`
          : q.answerType === 'YESNO' ? '<div class="fb-yn"><button type="button" data-v="1">Yes</button><button type="button" data-v="0">No</button></div>'
          : '<input class="fb-text" maxlength="500" style="flex:1 1 260px">'}</div>`).join('')}
      <div style="margin-top:10px"><label style="display:block;font-size:var(--fs-xs);color:var(--ink-2)">${esc(o.commentLabel || 'Anything else you would like to tell us?')}</label><textarea class="fb-c" rows="3" maxlength="2000" style="width:100%"></textarea></div>
      ${o.askName ? '<div style="margin-top:6px"><label style="display:block;font-size:var(--fs-xs);color:var(--ink-2)">Answered by (if not the patient)</label><input class="fb-by" maxlength="120" style="width:100%"></div>' : ''}`;
    box.addEventListener('click', (e) => {
      const b = e.target.closest('button[data-v]'); if (!b) return;
      const grp = b.parentElement, v = Number(b.dataset.v);
      if (grp.matches('[data-nps]')) [...grp.children].forEach((x) => { x.className = Number(x.dataset.v) === v ? 'on ' + C.npsBand(v) : ''; });
      else if (grp.matches('.fb-stars')) [...grp.children].forEach((x) => x.classList.toggle('on', Number(x.dataset.v) <= v));
      else [...grp.children].forEach((x) => x.classList.toggle('on', x === b));
      grp.dataset.val = String(v);
    });
    return () => {
      const n = $('[data-nps]', box).dataset.val;
      if (n === undefined) return { error: 'Choose 0 to 10 for how likely you are to recommend us' };
      const answers = $$('[data-q]', box).map((r) => {
        const id = Number(r.dataset.q), t = r.dataset.t, g = $('.fb-stars, .fb-yn', r);
        if (t === 'TEXT') { const v = $('.fb-text', r).value.trim(); return v ? { questionId: id, text: v } : null; }
        if (!g || g.dataset.val === undefined) return null;
        return t === 'RATING' ? { questionId: id, rating: Number(g.dataset.val) } : { questionId: id, yesNo: g.dataset.val === '1' };
      }).filter(Boolean);
      return { nps: Number(n), answers, comments: $('.fb-c', box).value.trim() || null, givenBy: $('.fb-by', box) ? $('.fb-by', box).value.trim() || null : null };
    };
  };
  /** Staff take a patient's feedback for a visit (kind OP) or a stay (IP). */
  C.takeFeedback = async (kind, id) => {
    let x;
    try { x = await api.get(`/api/crm/feedback/form?kind=${kind}&${kind === 'OP' ? 'visitId' : 'admissionId'}=${id}`); } catch (e) { ui.toast(e.message, 'error'); return null; }
    const body = document.createElement('div');
    body.innerHTML = `<div class="crm-filters" style="margin:0 0 6px"><b>${esc(x.patient.name)}</b><span class="help">${esc(x.patient.uhid)}</span><span style="flex:1"></span>
      <label for="fb-ch" class="help">Taken</label><select id="fb-ch"><option value="DESK">at the desk</option><option value="PHONE">by phone</option><option value="TABLET">on a tablet</option></select></div><div class="fb-box"></div>`;
    const read = C.feedbackFields($('.fb-box', body), x.questions, { askName: true });
    const d = ui.dialog({ title: (kind === 'OP' ? 'OPD feedback' : 'In-patient feedback'), body, wide: true, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Save feedback', value: 'ok', primary: true }] });
    let res = null;
    d.beforeClose = async (v) => {
      if (v !== 'ok') return true;
      const r = read(); if (r.error) { ui.toast(r.error, 'error'); return false; }
      try { res = await api.post('/api/crm/feedback', { kind, visitId: kind === 'OP' ? id : null, admissionId: kind === 'IP' ? id : null, channel: $('#fb-ch', body).value, ...r }); ui.toast(res.grievanceNo ? `Feedback saved. Low score: complaint ${res.grievanceNo} opened for a call back.` : 'Feedback saved, thank you'); return true; }
      catch (e) { ui.toast(e.message, 'error'); return false; }
    };
    await d.result;
    return res;
  };
  /** A one-time link for the patient: copy, or send on WhatsApp. */
  C.sendLink = async (kind, id) => {
    let x;
    try { x = await api.post('/api/crm/feedback/invite', { kind, visitId: kind === 'OP' ? id : null, admissionId: kind === 'IP' ? id : null }); } catch (e) { ui.toast(e.message, 'error'); return false; }
    const url = new URL(H.root() + x.path, location.href).href;
    const msg = `Dear ${x.name}, thank you for choosing us. Please tell us about your ${kind === 'OP' ? 'visit' : 'stay'} (1 minute): ${url}`;
    const body = document.createElement('div');
    body.innerHTML = `<p style="margin:0 0 6px">This link works once and ends in 14 days.</p><input readonly value="${esc(url)}" style="width:100%"><p class="help" style="margin:8px 0 0">${esc(msg)}</p>`;
    const d = ui.dialog({ title: 'Feedback link for ' + x.name, body, wide: true, buttons: [{ label: 'Close', value: 'close' }, { label: 'Copy message', value: 'copy' },
      ...(x.mobile ? [{ label: 'Send on WhatsApp', value: 'wa', primary: true }] : [])] });
    d.beforeClose = (v) => {
      if (v === 'copy') { navigator.clipboard.writeText(msg).then(() => ui.toast('Copied'), () => ui.toast('Copy the link from the box', 'error')); return false; }
      if (v === 'wa') { window.open(`https://wa.me/91${String(x.mobile).replace(/\D/g, '').slice(-10)}?text=${encodeURIComponent(msg)}`, '_blank', 'noopener'); }
      return true;
    };
    await d.result;
    return true;
  };

  C.opts = opts; C.fieldErrors = fieldErrors;
  H.crm = C;
})();
