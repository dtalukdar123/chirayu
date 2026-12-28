/*
 * Operation theatre (change 114): shared pieces for the OT screens.
 *   HMIS.ot.setup()                 theatres, doctors, procedures, settings, checklist and what the user may do (loaded once)
 *   HMIS.ot.statusTag(s), .urgTag(u), .time(iso), .localInput(iso)
 *   HMIS.ot.requestForm(surgery?)   new or changed surgery request; resolves to the id
 *   HMIS.ot.scheduleForm(surgery, day?)  put a surgery in a theatre at a time; resolves true when saved
 *   HMIS.ot.theatresForm()          theatres and OT charge settings
 */
(function () {
  const H = window.HMIS;
  const { $, $$, esc, api, ui } = H;
  const O = {};
  let setupP = null;
  O.setup = (fresh) => (setupP = (!fresh && setupP) || api.get('/api/ot/setup'));

  const ST = { REQUESTED: ['Requested', 'info'], SCHEDULED: ['Scheduled', ''], IN_OT: ['In theatre', 'warn'], DONE: ['Done', 'ok'], CANCELLED: ['Cancelled', 'muted'], POSTPONED: ['Postponed', 'muted'] };
  O.ST = ST;
  O.statusTag = (s) => `<span class="tag ${ST[s] ? ST[s][1] : ''}">${esc(ST[s] ? ST[s][0] : s)}</span>`;
  O.urgTag = (u) => (u === 'EMERGENCY' ? '<span class="tag danger">Emergency</span>' : u === 'URGENT' ? '<span class="tag warn">Urgent</span>' : '');
  const pad = (n) => String(n).padStart(2, '0');
  /** UTC ISO from the server → the hospital's local time as hh:mm. */
  O.time = (iso) => { if (!iso) return ''; const d = new Date(iso.endsWith('Z') ? iso : iso + 'Z'); return d.toLocaleTimeString('en-IN', { hour: '2-digit', minute: '2-digit', hour12: false, timeZone: 'Asia/Kolkata' }); };
  /** UTC ISO → yyyy-MM-ddTHH:mm in local time, for a datetime-local input. */
  O.localInput = (iso) => {
    const d = iso ? new Date(iso.endsWith('Z') ? iso : iso + 'Z') : new Date();
    const k = new Date(d.getTime() + 330 * 60000);
    return `${k.getUTCFullYear()}-${pad(k.getUTCMonth() + 1)}-${pad(k.getUTCDate())}T${pad(k.getUTCHours())}:${pad(k.getUTCMinutes())}`;
  };
  O.todayIso = () => O.localInput().slice(0, 10);
  const SIDE = { NA: 'Not applicable', LEFT: 'Left', RIGHT: 'Right', BOTH: 'Both sides' };
  O.SIDE = SIDE;
  const opts = (list, val, ph, vk = 'id', lk = 'name') => (ph !== null ? `<option value="">${esc(ph || 'Choose…')}</option>` : '') +
    list.map((x) => `<option value="${esc(x[vk])}" ${String(x[vk]) === String(val ?? '') ? 'selected' : ''}>${esc(x[lk])}</option>`).join('');
  O.opts = opts;
  const fieldErrors = (box, e) => {
    $$('.field-error', box).forEach((x) => x.remove());
    if (!e.errors) return;
    Object.entries(e.errors).forEach(([k, msgs]) => {
      const el = box.querySelector(`[name="${k}" i]`) || box.querySelector(`[data-name="${k}" i]`);
      if (el) el.insertAdjacentHTML('afterend', `<span class="field-error" role="alert">${esc(msgs[0])}</span>`);
    });
  };
  O.fieldErrors = fieldErrors;
  const val = (box, n) => { const el = box.querySelector(`[name="${n}"]`); return el ? (el.type === 'checkbox' ? el.checked : el.value.trim()) : ''; };
  const num = (v) => (v === '' || v == null ? null : Number(v));

  O.requestForm = async (x) => {
    const S = await O.setup();
    const body = document.createElement('div');
    body.className = 'fields crm-form';
    body.innerHTML = `
      ${x ? `<div class="field w12"><b>${esc(x.patientName)}</b> <span class="help">${esc(x.uhid)}${x.ipNo ? ' · ' + esc(x.ipNo) : ''}</span></div>` : '<div class="field w12 ot-pp"></div>'}
      <div class="field w8"><label>Procedure (from the service list)</label><select name="procedureServiceId">${opts(S.services.map((s) => ({ id: s.id, name: s.name + (s.price ? ' · ₹' + s.price : '') })), x ? x.procedureServiceId : '', 'Not in the list: type it')}</select></div>
      <div class="field w4"><label>Side</label><select name="side">${opts(Object.entries(SIDE).map(([id, name]) => ({ id, name })), x ? x.side : 'NA', null)}</select></div>
      <div class="field w12"><label>Procedure as typed (if not in the list)</label><input name="procedureName" maxlength="200" value="${esc(x && !x.procedureServiceId ? x.procedureName : '')}"></div>
      <div class="field w12"><label>Diagnosis</label><input name="diagnosis" maxlength="300" value="${esc(x ? x.diagnosis || '' : '')}"></div>
      <div class="field w4"><label>Surgeon</label><select name="surgeonId">${opts(S.doctors, x ? x.surgeonId : '')}</select></div>
      <div class="field w4"><label>Assistant surgeon</label><select name="assistantId">${opts(S.doctors, x ? x.assistantId : '', 'None')}</select></div>
      <div class="field w4"><label>Anaesthetist</label><select name="anaesthetistId">${opts(S.doctors, x ? x.anaesthetistId : '', 'Not yet')}</select></div>
      <div class="field w4"><label>Anaesthesia</label><select name="anaesthesiaType">${opts(S.anaesthesia, x ? x.anaesthesiaType : '', 'Not decided', 'code')}</select></div>
      <div class="field w4"><label>Urgency</label><select name="urgency">${opts([{ id: 'ELECTIVE', name: 'Elective' }, { id: 'URGENT', name: 'Urgent' }, { id: 'EMERGENCY', name: 'Emergency' }], x ? x.urgency : 'ELECTIVE', null)}</select></div>
      <div class="field w4"><label>Planned date</label><input type="date" name="plannedDate" value="${esc(x ? String(x.plannedDate).slice(0, 10) : O.todayIso())}"></div>
      <div class="field w4"><label>Time needed (minutes)</label><input type="number" name="estimatedMinutes" min="10" max="1440" step="5" value="${x ? x.estimatedMinutes : 60}"></div>
      <div class="field w8"><label class="check" style="margin-top:22px"><input type="checkbox" name="consentTaken" ${x && x.consentTaken ? 'checked' : ''}> Written consent taken for surgery and anaesthesia</label></div>
      <div class="field w12"><label>Pre-op notes (investigations, fitness, blood arranged, special needs)</label><textarea name="preOpNotes" rows="2" maxlength="1000">${esc(x ? x.preOpNotes || '' : '')}</textarea></div>`;
    let picker = null;
    if (!x) picker = H.opd.patientPicker($('.ot-pp', body), { label: 'Patient (UHID, mobile or name)' });
    const d = ui.dialog({ title: x ? 'Change surgery ' + x.no : 'Request a surgery', body, wide: true, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: x ? 'Save' : 'Request', value: 'ok', primary: true }] });
    let id = null;
    d.beforeClose = async (v) => {
      if (v !== 'ok') return true;
      const p = picker ? picker.value : null;
      if (!x && !p) { ui.toast('Choose the patient', 'error'); return false; }
      const b = { uhid: p ? p.uhid : null, procedureServiceId: num(val(body, 'procedureServiceId')), procedureName: val(body, 'procedureName') || null, side: val(body, 'side'),
        diagnosis: val(body, 'diagnosis') || null, surgeonId: num(val(body, 'surgeonId')), assistantId: num(val(body, 'assistantId')), anaesthetistId: num(val(body, 'anaesthetistId')),
        anaesthesiaType: val(body, 'anaesthesiaType') || null, urgency: val(body, 'urgency'), plannedDate: val(body, 'plannedDate') || null,
        estimatedMinutes: num(val(body, 'estimatedMinutes')), consentTaken: val(body, 'consentTaken'), preOpNotes: val(body, 'preOpNotes') || null };
      try { id = (await api.post('/api/ot/surgery' + (x ? '?id=' + x.id : ''), b)).id; ui.toast(x ? 'Saved' : 'Surgery requested'); return true; }
      catch (e) { fieldErrors(body, e); ui.toast(e.message, 'error'); return false; }
    };
    await d.result;
    return id;
  };

  O.scheduleForm = async (x, day) => {
    const S = await O.setup();
    const th = S.theatres.filter((t) => t.active);
    if (!th.length) { ui.toast('Add a theatre first (Theatres and OT charges)', 'error'); return false; }
    const body = document.createElement('div');
    body.className = 'fields crm-form';
    const start = x.scheduledStart ? O.localInput(x.scheduledStart) : `${day || String(x.plannedDate).slice(0, 10)}T09:00`;
    body.innerHTML = `<div class="field w12"><b>${esc(x.procedureName)}</b> · ${esc(x.patientName)} <span class="help">${esc(x.uhid)} · ${esc(x.surgeonName)}</span></div>
      <div class="field w4"><label>Theatre</label><select name="theatreId">${opts(th, x.theatreId || th[0].id, null)}</select></div>
      <div class="field w4"><label>Start</label><input type="datetime-local" name="start" value="${esc(start)}" step="300"></div>
      <div class="field w4"><label>Minutes</label><input type="number" name="minutes" min="10" max="1440" step="5" value="${x.estimatedMinutes || 60}"></div>
      <div class="field w8"><label>Anaesthetist</label><select name="anaesthetistId">${opts(S.doctors, x.anaesthetistId || '', 'Not yet')}</select></div>`;
    const d = ui.dialog({ title: (x.status === 'SCHEDULED' ? 'Reschedule ' : 'Schedule ') + x.no, body, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Schedule', value: 'ok', primary: true }] });
    let ok = false;
    const send = async (force) => {
      const b = { theatreId: num(val(body, 'theatreId')), start: val(body, 'start') || null, minutes: num(val(body, 'minutes')), anaesthetistId: num(val(body, 'anaesthetistId')), force };
      try { await api.post('/api/ot/surgery/schedule?id=' + x.id, b); ok = true; ui.toast('Scheduled'); return true; }
      catch (e) {
        if (e.status === 409 && !force && /Schedule anyway/.test(e.message)) { if (await ui.confirm('Doctor already booked', e.message, 'Schedule anyway')) return send(true); return false; }
        fieldErrors(body, e); ui.toast(e.message, 'error'); return false;
      }
    };
    d.beforeClose = (v) => (v === 'ok' ? send(false) : true);
    await d.result;
    return ok;
  };

  O.theatresForm = async () => {
    let S = await O.setup(true);
    const body = document.createElement('div');
    const draw = () => {
      body.innerHTML = `<table class="data"><thead><tr><th>Code</th><th>Theatre</th><th>Kind</th><th>Charged at</th><th></th></tr></thead><tbody>
        ${S.theatres.map((t) => `<tr class="clickable" data-id="${t.id}"><td>${esc(t.code)}</td><td>${esc(t.name)}</td><td>${esc(t.kind.toLowerCase())}</td><td>${esc(t.serviceName || 'OT charges (per hour)')}</td><td>${t.active ? '' : '<span class="tag muted">off</span>'}</td></tr>`).join('') || '<tr><td colspan="5" class="help">No theatre yet.</td></tr>'}</tbody></table>
        <p style="margin:8px 0"><button type="button" class="btn btn-sm" data-add>+ Theatre</button></p>
        <h3 style="margin:14px 0 6px">Surgery charges</h3>
        <div class="fields crm-form ot-set">
          <div class="field w3"><label>Anaesthesia (% of surgeon's fee)</label><input type="number" name="anaesthesiaPct" min="0" max="100" step="0.5" value="${S.settings ? S.settings.anaesthesiaPct : 30}"></div>
          <div class="field w3"><label>Assistant (% of surgeon's fee)</label><input type="number" name="assistantPct" min="0" max="100" step="0.5" value="${S.settings ? S.settings.assistantPct : 20}"></div>
          <div class="field w3"><label>Least OT time charged (min)</label><input type="number" name="minBillMinutes" min="0" max="600" value="${S.settings ? S.settings.minBillMinutes : 60}"></div>
          <div class="field w3"><label>Then in steps of (min)</label><input type="number" name="billStepMinutes" min="1" max="120" value="${S.settings ? S.settings.billStepMinutes : 30}"></div>
        </div>
        <p class="help" style="margin:4px 0 0">Set the prices of "OT charges (per hour)", "Anaesthesia charges" and "Assistant surgeon's fee" and of each surgery in Masters › Services and prices (group: Surgery and operation theatre).</p>`;
    };
    draw();
    const edit = async (t) => {
      const b2 = document.createElement('div');
      b2.className = 'fields crm-form';
      b2.innerHTML = `<div class="field w4"><label>Code</label><input name="code" maxlength="20" value="${esc(t ? t.code : '')}" style="text-transform:uppercase"></div>
        <div class="field w8"><label>Name</label><input name="name" maxlength="80" value="${esc(t ? t.name : '')}"></div>
        <div class="field w4"><label>Kind</label><select name="kind">${opts([{ id: 'MAJOR', name: 'Major OT' }, { id: 'MINOR', name: 'Minor OT' }, { id: 'CATH', name: 'Cath lab' }, { id: 'DAYCARE', name: 'Day care' }], t ? t.kind : 'MAJOR', null)}</select></div>
        <div class="field w8"><label>Time charged at</label><select name="serviceId">${opts(S.services.filter((s) => s.groupCode === 'SURG'), t ? t.serviceId : '', 'OT charges (per hour)')}</select></div>
        <div class="field w4"><label>Order</label><input type="number" name="sortOrder" value="${t ? t.sortOrder : 0}"></div>
        <div class="field w8"><label class="check" style="margin-top:22px"><input type="checkbox" name="active" ${!t || t.active ? 'checked' : ''}> In use</label></div>`;
      const d2 = ui.dialog({ title: t ? 'Theatre ' + t.code : 'New theatre', body: b2, wide: true, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Save', value: 'ok', primary: true }] });
      d2.beforeClose = async (v) => {
        if (v !== 'ok') return true;
        try { await api.post('/api/ot/theatres' + (t ? '?id=' + t.id : ''), { code: val(b2, 'code'), name: val(b2, 'name'), kind: val(b2, 'kind'), serviceId: num(val(b2, 'serviceId')), sortOrder: num(val(b2, 'sortOrder')), active: val(b2, 'active') }); return true; }
        catch (e) { fieldErrors(b2, e); ui.toast(e.message, 'error'); return false; }
      };
      if ((await d2.result) === 'ok') { S = await O.setup(true); draw(); }
    };
    body.addEventListener('click', (e) => {
      if (e.target.closest('[data-add]')) { edit(null); return; }
      const r = e.target.closest('tr[data-id]'); if (r) edit(S.theatres.find((t) => t.id === Number(r.dataset.id)));
    });
    const d = ui.dialog({ title: 'Theatres and OT charges', body, wide: true, buttons: [{ label: 'Close', value: 'cancel' }, { label: 'Save charges', value: 'ok', primary: true }] });
    d.beforeClose = async (v) => {
      if (v !== 'ok') return true;
      const box = $('.ot-set', body);
      try { await api.post('/api/ot/settings', { anaesthesiaPct: num(val(box, 'anaesthesiaPct')), assistantPct: num(val(box, 'assistantPct')), minBillMinutes: num(val(box, 'minBillMinutes')), billStepMinutes: num(val(box, 'billStepMinutes')) }); ui.toast('Saved'); O.setup(true); return true; }
      catch (e) { fieldErrors(box, e); ui.toast(e.message, 'error'); return false; }
    };
    await d.result;
  };

  /** One row for the surgery lists. */
  O.row = (r) => `<tr class="clickable" data-id="${r.id}"><td>${esc(r.no)}<div class="help">${r.scheduledStart ? H.fmtDate(r.scheduledStart) + ' ' + O.time(r.scheduledStart) : 'planned ' + H.fmtDate(r.plannedDate)}</div></td>
    <td><b>${esc(r.patientName)}</b><div class="help">${esc(r.uhid)}${r.ipNo ? ' · ' + esc(r.ipNo) : ' · not admitted'}</div></td>
    <td>${esc(r.procedureName)}${r.side && r.side !== 'NA' ? ` <span class="help">(${esc(SIDE[r.side].toLowerCase())})</span>` : ''} ${O.urgTag(r.urgency)}<div class="help">${esc(r.surgeonName)}${r.anaesthetistName ? ' · ' + esc(r.anaesthetistName) : ''}</div></td>
    <td>${esc(r.theatreName || '')}</td><td>${O.statusTag(r.status)}${O.pacTag ? ' ' + O.pacTag(r) : ''}${r.recovery === 'IN' ? ' <span class="tag warn">in recovery</span>' : ''}</td>
    <td>${['SIGN_IN', 'TIME_OUT', 'SIGN_OUT'].map((p) => `<span class="ot-dot ${(r.checklist || '').includes(p) ? 'on' : ''}" title="${p.replace('_', ' ').toLowerCase()}"></span>`).join('')}</td>
    <td>${r.chargesPosted ? '<span class="tag ok">billed</span>' : r.status === 'DONE' && r.admissionId ? '<span class="tag warn">to bill</span>' : ''}</td></tr>`;
  O.head = '<tr><th>Surgery</th><th>Patient</th><th>Procedure</th><th>Theatre</th><th>Status</th><th title="Safety checklist: sign in, time out, sign out">Checklist</th><th>Bill</th></tr>';

  H.ot = O;
})();
