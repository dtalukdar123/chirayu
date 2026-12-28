/*
 * Anaesthesia (change 116): the pre-anaesthesia check-up (PAC), the anaesthesia record and the recovery room.
 *   HMIS.ot.pacState(row)              {valid, label, tag} from a surgery row's pac column
 *   HMIS.ot.pacPage()                  the PAC screen (ot/pac.html): PACs due, or the PAC of one patient
 *   HMIS.ot.anaesTab(box, surgery, S, reload)     the Anaesthesia tab of a surgery
 *   HMIS.ot.recoveryTab(box, surgery, S, reload)  the Recovery tab of a surgery
 */
(function () {
  const H = window.HMIS, O = H.ot;
  const { $, $$, esc, api, ui } = H;
  const FIT = { FIT: ['Fit', 'ok'], FIT_RISK: ['Fit, with risk', 'warn'], DEFER: ['Deferred', 'danger'], UNFIT: ['Unfit', 'danger'] };
  const ASA = ['', 'I · healthy', 'II · mild illness', 'III · severe illness', 'IV · a constant threat to life', 'V · not expected to survive without the surgery', 'VI · brain dead, organ donor'];
  const MP = ['', 'Class I', 'Class II', 'Class III', 'Class IV'];
  const AIRWAY = { NONE: 'None (breathing on own)', MASK: 'Face mask', LMA: 'Laryngeal mask (LMA)', ETT: 'Endotracheal tube', TRACHE: 'Tracheostomy' };
  const COND = { STABLE: 'Stable', GUARDED: 'Needs watching', CRITICAL: 'Critical' };
  const TO = { WARD: 'Ward', ICU: 'ICU', HOME: 'Home (day care)' };
  const ALD = [
    ['activity', 'Activity', ['Cannot move', 'Moves 2 limbs', 'Moves 4 limbs']],
    ['respiration', 'Breathing', ['Not breathing', 'Short of breath, shallow', 'Breathes deeply, coughs']],
    ['circulation', 'Circulation (BP against before)', ['50% or more off', '20–49% off', 'Within 20%']],
    ['consciousness', 'Consciousness', ['Not responding', 'Wakes when called', 'Fully awake']],
    ['saturation', 'Oxygen saturation', ['Below 90% with oxygen', 'Needs oxygen to stay above 90%', 'Above 92% on room air']]];
  const todayIso = () => O.todayIso();
  const dt = (iso) => (iso ? H.fmtDate(iso) + ' ' + O.time(iso) : '');
  const val = (box, n) => { const el = box.querySelector(`[name="${n}"]`); return !el ? '' : el.type === 'checkbox' ? el.checked : el.value.trim(); };
  const num = (v) => (v === '' || v == null ? null : Number(v));
  const opts = O.opts;
  const kv = (o) => Object.entries(o).map(([id, name]) => ({ id, name }));

  O.pacState = (r) => {
    if (!r.pac) return { valid: false, label: 'no PAC', tag: r.urgency === 'EMERGENCY' ? '' : 'warn' };
    const [fit, until, no] = r.pac.split('|');
    const valid = (fit === 'FIT' || fit === 'FIT_RISK') && until && until >= todayIso();
    return { valid, no, fit, until, label: valid ? 'PAC ' + FIT[fit][0].toLowerCase() : fit === 'DEFER' || fit === 'UNFIT' ? 'PAC ' + FIT[fit][0].toLowerCase() : 'PAC out of date', tag: valid ? FIT[fit][1] : 'danger' };
  };
  O.pacTag = (r) => { if (['DONE', 'CANCELLED'].includes(r.status)) return ''; const p = O.pacState(r); return p.tag || p.valid ? `<span class="tag ${p.tag}">${esc(p.label)}</span>` : ''; };

  /* ================================================================ PAC view (read only) */
  function pacView(p) {
    const co = (p.comorbidities || '').split(',').filter(Boolean);
    const line = (l, v) => (v != null && v !== '' ? `<dt>${l}</dt><dd style="white-space:pre-line">${esc(String(v))}</dd>` : '');
    const bmi = p.weightKg && p.heightCm ? (p.weightKg / ((p.heightCm / 100) ** 2)).toFixed(1) : null;
    return `<div class="crm-tags"><span class="tag ${FIT[p.fitness][1]}">${esc(FIT[p.fitness][0])}</span> <span class="tag">ASA ${['', 'I', 'II', 'III', 'IV', 'V', 'VI'][p.asa]}${p.asaE ? 'E' : ''}</span>
        ${p.difficultAirway ? '<span class="tag danger">difficult airway expected</span>' : ''}<span class="tag">${esc(p.no)}</span></div>
      <dl class="crm-dl" style="margin-top:6px">
        ${line('Seen by', p.anaesthetistName + ' · ' + dt(p.doneAt))}${line('For', p.surgeryNo ? p.surgeryNo + ' · ' + p.procedureName : 'any surgery while valid')}
        ${line('Valid until', p.validUntil ? H.fmtDate(p.validUntil) : null)}
        ${line('Illnesses', co.length ? co.map((c) => (O.pacLists && O.pacLists.co[c]) || c).join(', ') : 'none')}
        ${line('Medicines', p.medications)}${line('Allergies', p.allergies)}${line('Past anaesthesia', p.pastAnaesthesia)}${line('Habits', p.habits)}${line('Other history', p.otherHistory)}
        ${line('Examination', [p.weightKg && p.weightKg + ' kg', p.heightCm && p.heightCm + ' cm', bmi && 'BMI ' + bmi, p.pulse && 'pulse ' + p.pulse, p.sbp && 'BP ' + p.sbp + '/' + (p.dbp || '?'), p.spo2 && 'SpO2 ' + p.spo2 + '%', p.rr && 'RR ' + p.rr].filter(Boolean).join(' · '))}
        ${line('Heart', p.cvs)}${line('Lungs', p.rs)}
        ${line('Airway', [MP[p.mallampati], p.mouthOpening && 'mouth opening ' + p.mouthOpening.toLowerCase(), p.thyromental && (p.thyromental === 'OVER6' ? 'TMD over 6 cm' : 'TMD under 6 cm'), p.neckMovement && 'neck ' + p.neckMovement.toLowerCase(), p.dentition && 'teeth ' + p.dentition.toLowerCase()].filter(Boolean).join(' · '))}
        ${line('Investigations', p.investigations)}
        ${line('Plan', ((O.pacLists && O.pacLists.anaes[p.planType]) || p.planType) + (p.planNotes ? ' · ' + p.planNotes : ''))}
        ${line(p.fitness === 'FIT' ? 'Notes' : 'Risk / reason', p.riskNotes)}
        ${line('Fasting', p.npoSolidsHours != null || p.npoClearHours != null ? `nothing to eat ${p.npoSolidsHours ?? '?'} h before; clear fluids until ${p.npoClearHours ?? '?'} h before` : null)}
        ${line('Premedication', p.premedication)}${line('Instructions', p.instructions)}${line('Blood to reserve', p.bloodUnits ? p.bloodUnits + ' unit(s)' : null)}
        ${line('Anaesthesia consent', p.consentTaken ? 'taken' : 'not yet')}</dl>`;
  }

  /* ================================================================ PAC form */
  function pacForm(box, ctx, S, onSaved) {
    const l = ctx.last || {}, s = ctx.surgery;
    const co = new Set((l.comorbidities || '').split(',').filter(Boolean));
    const seg = (name, list, v) => `<select name="${name}">${opts(list, v ?? '', 'Choose…')}</select>`;
    box.innerHTML = `<div class="fields crm-form" id="pf">
      <div class="field w12"><h3 style="margin:4px 0 0">History</h3>${ctx.last ? `<p class="help" style="margin:2px 0 0">Filled in from ${esc(ctx.last.no)} of ${H.fmtDate(ctx.last.doneAt)}. Check each part with the patient.</p>` : ''}</div>
      <div class="field w12" data-name="comorbidities"><label>Illnesses</label><div class="chips">${ctx.comorbidities.map((c) => `<label class="chip"><input type="checkbox" value="${c.code}" ${co.has(c.code) ? 'checked' : ''}> ${esc(c.name)}</label>`).join('')}</div></div>
      <div class="field w6"><label>Medicines taken now (blood thinners, insulin…)</label><textarea name="medications" rows="2" maxlength="1000">${esc(l.medications || '')}</textarea></div>
      <div class="field w6"><label>Allergies</label><textarea name="allergies" rows="2" maxlength="500">${esc(l.allergies || '')}</textarea></div>
      <div class="field w6"><label>Past anaesthesia and any problem with it</label><input name="pastAnaesthesia" maxlength="500" value="${esc(l.pastAnaesthesia || '')}"></div>
      <div class="field w3"><label>Smoking, alcohol</label><input name="habits" maxlength="300" value="${esc(l.habits || '')}"></div>
      <div class="field w3"><label>Other history</label><input name="otherHistory" maxlength="1000" value="${esc(l.otherHistory || '')}"></div>
      <div class="field w12"><h3 style="margin:8px 0 0">Examination</h3></div>
      <div class="field w2"><label>Weight (kg)</label><input type="number" name="weightKg" step="0.1" min="0.5" max="300" value="${l.weightKg ?? ''}"></div>
      <div class="field w2"><label>Height (cm)</label><input type="number" name="heightCm" min="30" max="250" value="${l.heightCm ?? ''}"></div>
      <div class="field w2"><label>Pulse</label><input type="number" name="pulse" min="20" max="250"></div>
      <div class="field w2"><label>BP systolic</label><input type="number" name="sbp" min="50" max="280"></div>
      <div class="field w2"><label>BP diastolic</label><input type="number" name="dbp" min="20" max="180"></div>
      <div class="field w1"><label>SpO2</label><input type="number" name="spo2" min="50" max="100"></div>
      <div class="field w1"><label>RR</label><input type="number" name="rr" min="4" max="60"></div>
      <div class="field w6"><label>Heart (CVS)</label><input name="cvs" maxlength="300" placeholder="S1 S2 heard, no murmur"></div>
      <div class="field w6"><label>Lungs (RS)</label><input name="rs" maxlength="300" placeholder="Air entry equal, clear"></div>
      <div class="field w12"><h3 style="margin:8px 0 0">Airway</h3></div>
      <div class="field w3"><label>Mallampati</label>${seg('mallampati', [1, 2, 3, 4].map((i) => ({ id: i, name: MP[i] })), l.mallampati)}</div>
      <div class="field w2"><label>Mouth opening</label>${seg('mouthOpening', kv({ ADEQUATE: 'Adequate', LIMITED: 'Limited' }), l.mouthOpening)}</div>
      <div class="field w2"><label>Thyromental distance</label>${seg('thyromental', kv({ OVER6: 'Over 6 cm', UNDER6: 'Under 6 cm' }), l.thyromental)}</div>
      <div class="field w2"><label>Neck movement</label>${seg('neckMovement', kv({ FULL: 'Full', LIMITED: 'Limited' }), l.neckMovement)}</div>
      <div class="field w3"><label>Teeth</label>${seg('dentition', kv({ NORMAL: 'Normal', LOOSE: 'Loose teeth', DENTURES: 'Dentures', MISSING: 'Some missing', EDENTULOUS: 'No teeth' }), l.dentition)}</div>
      <div class="field w12"><label class="check"><input type="checkbox" name="difficultAirway" ${l.difficultAirway ? 'checked' : ''}> A difficult airway is expected</label></div>
      <div class="field w12"><h3 style="margin:8px 0 0">Investigations</h3></div>
      <div class="field w12"><label>Results seen (Hb, platelets, PT/INR, sugar, creatinine, electrolytes, ECG, chest X-ray, echo…)</label><textarea name="investigations" rows="3" maxlength="2000"></textarea></div>
      <div class="field w12"><h3 style="margin:8px 0 0">Assessment and plan</h3></div>
      <div class="field w5"><label>ASA grade</label>${seg('asa', [1, 2, 3, 4, 5, 6].map((i) => ({ id: i, name: 'ASA ' + ASA[i] })), null)}</div>
      <div class="field w2"><label>&nbsp;</label><label class="check"><input type="checkbox" name="asaE" ${s && s.urgency === 'EMERGENCY' ? 'checked' : ''}> Emergency (E)</label></div>
      <div class="field w5"><label>Anaesthesia planned</label>${seg('planType', S.anaesthesia.map((a) => ({ id: a.code, name: a.name })), (s && s.anaesthesiaType) || '')}</div>
      <div class="field w12"><label>Plan notes (airway plan, lines, post-op bed…)</label><input name="planNotes" maxlength="1000"></div>
      <div class="field w5"><label>Fitness for anaesthesia</label>${seg('fitness', ctx.fitness.map((f) => ({ id: f.code, name: f.name })), null)}</div>
      <div class="field w3"><label>Valid until</label><input type="date" name="validUntil" min="${todayIso()}"></div>
      <div class="field w4"><label>Anaesthetist</label><select name="anaesthetistId">${opts(S.doctors, (s && s.anaesthetistId) || l.anaesthetistId || '')}</select></div>
      <div class="field w12" id="pf-risk"><label>Risk explained, or why deferred or unfit and what is needed</label><textarea name="riskNotes" rows="2" maxlength="1000"></textarea></div>
      <div class="field w12"><h3 style="margin:8px 0 0">Orders before surgery</h3></div>
      <div class="field w3"><label>Nothing to eat for (hours)</label><input type="number" name="npoSolidsHours" min="0" max="24" value="8"></div>
      <div class="field w3"><label>Clear fluids until (hours before)</label><input type="number" name="npoClearHours" min="0" max="24" value="2"></div>
      <div class="field w3"><label>Blood to reserve (units)</label><input type="number" name="bloodUnits" min="0" max="20"></div>
      <div class="field w3"><label>&nbsp;</label><label class="check"><input type="checkbox" name="consentTaken"> Anaesthesia consent taken</label></div>
      <div class="field w6"><label>Premedication</label><textarea name="premedication" rows="2" maxlength="1000"></textarea></div>
      <div class="field w6"><label>Instructions (medicines to continue or stop…)</label><textarea name="instructions" rows="2" maxlength="1000"></textarea></div>
      <div class="field w12"><button class="btn btn-primary" id="pf-save">Save PAC</button> <span class="help">A saved PAC is not changed; a new one takes its place.</span></div></div>`;
    const f = $('#pf', box);
    const valid = f.querySelector('[name="validUntil"]');
    const d = new Date(); d.setDate(d.getDate() + ctx.validDays); valid.value = new Date(d.getTime() + 330 * 60000).toISOString().slice(0, 10);
    const sync = () => { const fit = val(f, 'fitness'); valid.disabled = !(fit === 'FIT' || fit === 'FIT_RISK'); };
    f.querySelector('[name="fitness"]').addEventListener('change', sync); sync();
    $('#pf-save', box).onclick = async () => {
      const b = {
        surgeryId: s ? s.id : null, uhid: s ? null : ctx.patient.uhid, anaesthetistId: num(val(f, 'anaesthetistId')),
        comorbidities: $$('[data-name="comorbidities"] input:checked', f).map((i) => i.value),
        medications: val(f, 'medications') || null, allergies: val(f, 'allergies') || null, pastAnaesthesia: val(f, 'pastAnaesthesia') || null, habits: val(f, 'habits') || null, otherHistory: val(f, 'otherHistory') || null,
        weightKg: num(val(f, 'weightKg')), heightCm: num(val(f, 'heightCm')), pulse: num(val(f, 'pulse')), sbp: num(val(f, 'sbp')), dbp: num(val(f, 'dbp')), spo2: num(val(f, 'spo2')), rr: num(val(f, 'rr')),
        cvs: val(f, 'cvs') || null, rs: val(f, 'rs') || null, mallampati: num(val(f, 'mallampati')), mouthOpening: val(f, 'mouthOpening') || null, thyromental: val(f, 'thyromental') || null,
        neckMovement: val(f, 'neckMovement') || null, dentition: val(f, 'dentition') || null, difficultAirway: val(f, 'difficultAirway'), investigations: val(f, 'investigations') || null,
        asa: num(val(f, 'asa')), asaE: val(f, 'asaE'), planType: val(f, 'planType') || null, planNotes: val(f, 'planNotes') || null, fitness: val(f, 'fitness') || null, riskNotes: val(f, 'riskNotes') || null,
        validUntil: valid.disabled ? null : val(f, 'validUntil') || null, npoSolidsHours: num(val(f, 'npoSolidsHours')), npoClearHours: num(val(f, 'npoClearHours')), bloodUnits: num(val(f, 'bloodUnits')),
        consentTaken: val(f, 'consentTaken'), premedication: val(f, 'premedication') || null, instructions: val(f, 'instructions') || null };
      try { const r = await api.post('/api/ot/pac', b); ui.toast(`${r.no} saved: ${FIT[r.fitness][0].toLowerCase()}`); onSaved(r); }
      catch (e) { O.fieldErrors(f, e); ui.toast(e.message, 'error'); }
    };
  }

  O.pacPage = async () => {
    const S = await O.setup();
    const qs = new URLSearchParams(location.search);
    const sid = qs.get('surgery'), uhid = qs.get('uhid');
    const out = $('#out');
    if (!sid && !uhid) {
      let x;
      try { x = await api.get('/api/ot/list?view=pac'); } catch (e) { out.innerHTML = `<div class="empty"><strong>${esc(e.message)}</strong></div>`; return; }
      out.innerHTML = `<div class="crm-filters"><label for="p-uhid">Patient without a surgery yet</label><input id="p-uhid" placeholder="UHID" style="width:160px"><button class="btn" id="p-go">Open</button></div>
        <h3 style="margin:10px 0 6px">Surgeries waiting for a PAC <span class="help">${x.rows.length}</span></h3>
        <p class="help" style="margin:0 0 8px">Not emergencies, and with no PAC, a PAC that is not fit, or one out of date. The patient cannot go into the theatre until this is done.</p>
        ${x.rows.length ? `<table class="data"><thead>${O.head}</thead><tbody>${x.rows.map(O.row).join('')}</tbody></table>` : '<div class="empty"><strong>No PAC waiting</strong></div>'}`;
      $('#p-go').onclick = () => { const u = $('#p-uhid').value.trim(); if (u) location.href = 'pac.html?uhid=' + encodeURIComponent(u); };
      $('#p-uhid').addEventListener('keydown', (e) => { if (e.key === 'Enter') $('#p-go').click(); });
      out.addEventListener('click', (e) => { const r = e.target.closest('tr[data-id]'); if (r) location.href = 'pac.html?surgery=' + r.dataset.id; });
      return;
    }
    let ctx;
    try { ctx = await api.get('/api/ot/pac?' + (sid ? 'surgeryId=' + sid : 'uhid=' + encodeURIComponent(uhid))); } catch (e) { out.innerHTML = `<div class="empty"><strong>${esc(e.message)}</strong></div>`; return; }
    O.pacLists = { co: Object.fromEntries(ctx.comorbidities.map((c) => [c.code, c.name])), anaes: Object.fromEntries(S.anaesthesia.map((a) => [a.code, a.name])) };
    const p = ctx.patient, s = ctx.surgery;
    $('#title').textContent = 'PAC · ' + p.name;
    const st = s ? O.pacState(s) : null;
    out.innerHTML = `<dl class="crm-dl" style="margin:0 0 10px"><dt>Patient</dt><dd><b>${esc(p.name)}</b> · ${esc([p.uhid, p.dob && (H.ageFrom(p.dob) || {}).text, p.gender && H.lookupName('GENDER', p.gender)].filter(Boolean).join(' · '))}</dd>
        ${s ? `<dt>Surgery</dt><dd><a href="surgery.html?id=${s.id}#anaes">${esc(s.no)}</a> · ${esc(s.procedureName)} · ${esc(s.surgeonName)} · ${s.scheduledStart ? dt(s.scheduledStart) : 'planned ' + H.fmtDate(s.plannedDate)} ${O.urgTag(s.urgency)}</dd>
          <dt>PAC</dt><dd>${st.valid ? `<span class="tag ${st.tag}">${esc(st.label)}</span> until ${H.fmtDate(st.until)}` : `<span class="tag ${st.tag || 'warn'}">${esc(st.label)}</span>`}</dd>` : ''}</dl>
      <div class="ot-tabs" role="tablist"><button type="button" role="tab" data-t="new" aria-selected="true">${S.can.anaes ? 'New PAC' : 'Latest PAC'}</button><button type="button" role="tab" data-t="old" aria-selected="false">Earlier PACs <span class="help">${ctx.pacs.length}</span></button></div>
      <section id="pt"></section>`;
    const draw = (t) => {
      $$('.ot-tabs [data-t]', out).forEach((b) => b.setAttribute('aria-selected', String(b.dataset.t === t)));
      const box = $('#pt');
      if (t === 'old') {
        box.innerHTML = ctx.pacs.length ? `<table class="data"><thead><tr><th>PAC</th><th>Fitness</th><th>ASA</th><th>For</th><th>Valid until</th><th>Seen by</th></tr></thead><tbody>${ctx.pacs.map((x) => `<tr class="clickable" data-pac="${x.id}">
            <td>${esc(x.no)}<div class="help">${dt(x.doneAt)}</div></td><td><span class="tag ${FIT[x.fitness][1]}">${esc(FIT[x.fitness][0])}</span></td><td>${['', 'I', 'II', 'III', 'IV', 'V', 'VI'][x.asa]}${x.asaE ? 'E' : ''}</td>
            <td>${esc(x.surgeryNo ? x.surgeryNo + ' · ' + x.procedureName : 'any surgery')}</td><td>${x.validUntil ? H.fmtDate(x.validUntil) : '—'}</td><td>${esc(x.anaesthetistName)}</td></tr>`).join('')}</tbody></table>` : '<p class="help">No PAC yet.</p>';
        return;
      }
      if (!S.can.anaes) { box.innerHTML = ctx.last ? pacView(ctx.last) : '<p class="help">No PAC yet. The anaesthetist records it.</p>'; return; }
      if (s && ['DONE', 'CANCELLED'].includes(s.status)) { box.innerHTML = '<p class="help">This surgery is closed.</p>' + (ctx.last ? pacView(ctx.last) : ''); return; }
      pacForm(box, ctx, S, () => { location.href = s ? 'surgery.html?id=' + s.id + '#anaes' : 'pac.html?uhid=' + encodeURIComponent(p.uhid); });
    };
    out.addEventListener('click', async (e) => {
      const t = e.target.closest('[data-t]'); if (t) { draw(t.dataset.t); return; }
      const r = e.target.closest('[data-pac]');
      if (r) { const x = await api.get('/api/ot/pac/one?id=' + r.dataset.pac); const body = document.createElement('div'); body.innerHTML = pacView(x); ui.dialog({ title: x.no, body, buttons: [{ label: 'Close', value: 'ok', primary: true }] }); }
    });
    draw('new');
  };

  /* ================================================================ anaesthesia tab */
  O.anaesTab = async (box, s, S, reload) => {
    let a;
    try { a = await api.get('/api/ot/surgery/anaes?id=' + s.id); } catch (e) { box.innerHTML = `<div class="empty"><strong>${esc(e.message)}</strong></div>`; return; }
    const p = a.pac;
    const pacBox = `<div class="ot-ck"><h3>Pre-anaesthesia check-up</h3>${p
      ? `<div class="crm-tags"><span class="tag ${p.valid ? FIT[p.fitness][1] : 'danger'}">${esc(FIT[p.fitness][0])}${p.valid ? '' : p.fitness === 'FIT' || p.fitness === 'FIT_RISK' ? ' · out of date' : ''}</span> <span class="tag">ASA ${['', 'I', 'II', 'III', 'IV', 'V', 'VI'][p.asa]}${p.asaE ? 'E' : ''}</span>
          ${p.difficultAirway ? '<span class="tag danger">difficult airway expected</span>' : ''}</div><p class="help" style="margin:6px 0 0">${esc(p.no)} · ${esc(p.anaesthetistName)} · ${dt(p.doneAt)}${p.validUntil ? ' · valid until ' + H.fmtDate(p.validUntil) : ''}</p>`
      : `<p class="help" style="margin:0">${a.urgency === 'EMERGENCY' ? 'No PAC. This is an emergency, so the patient can go in without one.' : 'No PAC yet.'}</p>`}
      ${a.pacBlock ? `<p class="help" style="color:var(--danger);margin:6px 0 0">${esc(a.pacBlock)}</p>` : ''}
      <p style="margin:8px 0 0"><a class="btn btn-sm${a.pacBlock && S.can.anaes ? ' btn-primary' : ''}" href="pac.html?surgery=${s.id}">${S.can.anaes && !['DONE', 'CANCELLED'].includes(s.status) ? (p ? 'New PAC' : 'Record the PAC') : 'Open the PAC'}</a></p></div>`;
    const r = a.record || {};
    const drugs = r.drugs ? JSON.parse(r.drugs) : [], vit = r.vitals ? JSON.parse(r.vitals) : [];
    const live = S.can.anaes && ['IN_OT', 'DONE'].includes(s.status) && !a.locked;
    const dis = live ? '' : 'disabled';
    if (!['IN_OT', 'DONE'].includes(s.status)) { box.innerHTML = pacBox + '<p class="help">The anaesthesia record opens when the patient is in the theatre.</p>'; return; }
    const tIn = (iso) => (iso ? O.localInput(iso).slice(11) : '');
    const drugRow = (d = {}) => `<tr><td><input type="time" class="d-at" value="${tIn(d.at)}" ${dis} aria-label="Time"></td><td><input class="d-drug" maxlength="100" value="${esc(d.drug || '')}" placeholder="Propofol" ${dis} aria-label="Drug"></td>
      <td><input class="d-dose" maxlength="40" value="${esc(d.dose || '')}" placeholder="120 mg" style="width:110px" ${dis} aria-label="Dose"></td><td><input class="d-route" maxlength="20" value="${esc(d.route || '')}" placeholder="IV" style="width:80px" ${dis} aria-label="Route"></td></tr>`;
    const vitRow = (v = {}) => `<tr><td><input type="time" class="v-at" value="${tIn(v.at)}" ${dis} aria-label="Time"></td>${['hr', 'sbp', 'dbp', 'spo2', 'etco2', 'temp'].map((k) => `<td><input type="number" class="v-${k}" value="${v[k] ?? ''}" ${k === 'temp' ? 'step="0.1"' : ''} style="width:70px" ${dis} aria-label="${k}"></td>`).join('')}</tr>`;
    box.innerHTML = pacBox + `<div class="fields crm-form" id="af">
      <div class="field w12"><h3 style="margin:4px 0 0">Anaesthesia record</h3>${r.savedAt ? `<p class="help" style="margin:2px 0 0">Saved ${dt(r.savedAt)} · ${esc(r.savedBy)}${a.locked ? ' · closed: the patient has left recovery' : ''}</p>` : ''}</div>
      <div class="field w4"><label>Anaesthesia given</label><select name="technique" ${dis}>${opts(S.anaesthesia.map((x) => ({ id: x.code, name: x.name })), r.technique || s.anaesthesiaType || '')}</select></div>
      <div class="field w4"><label>Airway</label><select name="airwayDevice" ${dis}>${opts(kv(AIRWAY), r.airwayDevice || '', 'Choose…')}</select></div>
      <div class="field w2"><label>Tube / LMA size</label><input name="tubeSize" maxlength="20" value="${esc(r.tubeSize || '')}" ${dis}></div>
      <div class="field w2"><label>Position</label><input name="position" maxlength="20" value="${esc(r.position || '')}" placeholder="Supine" ${dis}></div>
      <div class="field w6"><label>Monitoring</label><input name="monitoring" maxlength="200" value="${esc(r.monitoring || 'ECG, NIBP, SpO2, EtCO2, temperature')}" ${dis}></div>
      <div class="field w6"><label>Block or spinal details (level, needle, drug)</label><input name="regionalDetails" maxlength="500" value="${esc(r.regionalDetails || '')}" ${dis}></div>
      <div class="field w12"><label>Induction and maintenance</label><textarea name="induction" rows="2" maxlength="1000" ${dis}>${esc(r.induction || '')}</textarea></div>
      <div class="field w6"><label>Drugs given</label><table class="data ot-mini"><thead><tr><th>Time</th><th>Drug</th><th>Dose</th><th>Route</th></tr></thead><tbody id="a-drugs">${(drugs.length ? drugs : [{}, {}, {}]).map(drugRow).join('')}</tbody></table>${live ? '<button type="button" class="btn btn-sm" id="a-drug-add">+ Drug</button>' : ''}</div>
      <div class="field w6"><label>Vitals in the theatre</label><table class="data ot-mini"><thead><tr><th>Time</th><th>HR</th><th>BP sys</th><th>BP dia</th><th>SpO2</th><th>EtCO2</th><th>Temp</th></tr></thead><tbody id="a-vit">${(vit.length ? vit : [{}, {}, {}]).map(vitRow).join('')}</tbody></table>${live ? '<button type="button" class="btn btn-sm" id="a-vit-add">+ Vitals</button>' : ''}</div>
      <div class="field w2"><label>Crystalloids (ml)</label><input type="number" name="crystalloidMl" min="0" value="${r.crystalloidMl ?? ''}" ${dis}></div>
      <div class="field w2"><label>Colloids (ml)</label><input type="number" name="colloidMl" min="0" value="${r.colloidMl ?? ''}" ${dis}></div>
      <div class="field w2"><label>Blood given (ml)</label><input type="number" name="bloodMl" min="0" value="${r.bloodMl ?? ''}" ${dis}></div>
      <div class="field w2"><label>Urine (ml)</label><input type="number" name="urineMl" min="0" value="${r.urineMl ?? ''}" ${dis}></div>
      <div class="field w2"><label>Blood loss (ml)</label><input type="number" name="bloodLossMl" min="0" value="${r.bloodLossMl ?? s.bloodLossMl ?? ''}" ${dis}></div>
      <div class="field w12"><label>Events and problems</label><textarea name="events" rows="2" maxlength="2000" ${dis}>${esc(r.events || '')}</textarea></div>
      <div class="field w6"><label>Reversal</label><input name="reversal" maxlength="500" value="${esc(r.reversal || '')}" ${dis}></div>
      <div class="field w3"><label>Extubated at</label><input type="datetime-local" name="extubatedAt" value="${r.extubatedAt ? O.localInput(r.extubatedAt) : ''}" ${dis}></div>
      <div class="field w3"><label>Condition on transfer</label><select name="condition" ${dis}>${opts(kv(COND), r.condition || '', 'Choose…')}</select></div>
      ${live ? '<div class="field w12"><button class="btn btn-primary" id="a-save">Save anaesthesia record</button></div>' : ''}</div>`;
    if (!live) return;
    const f = $('#af', box);
    $('#a-drug-add', box).onclick = () => $('#a-drugs', box).insertAdjacentHTML('beforeend', drugRow());
    $('#a-vit-add', box).onclick = () => $('#a-vit', box).insertAdjacentHTML('beforeend', vitRow());
    const day = (O.localInput(s.inAt || null)).slice(0, 10);
    const at = (t) => (t ? day + 'T' + t : null);
    $('#a-save', box).onclick = async () => {
      const b = { technique: val(f, 'technique') || null, airwayDevice: val(f, 'airwayDevice') || null, tubeSize: val(f, 'tubeSize') || null, position: val(f, 'position') || null,
        monitoring: val(f, 'monitoring') || null, regionalDetails: val(f, 'regionalDetails') || null, induction: val(f, 'induction') || null,
        drugs: $$('#a-drugs tr', f).map((tr) => ({ at: at($('.d-at', tr).value), drug: $('.d-drug', tr).value.trim() || null, dose: $('.d-dose', tr).value.trim() || null, route: $('.d-route', tr).value.trim() || null })),
        vitals: $$('#a-vit tr', f).map((tr) => ({ at: at($('.v-at', tr).value), hr: num($('.v-hr', tr).value), sbp: num($('.v-sbp', tr).value), dbp: num($('.v-dbp', tr).value), spo2: num($('.v-spo2', tr).value), etco2: num($('.v-etco2', tr).value), temp: num($('.v-temp', tr).value) })),
        crystalloidMl: num(val(f, 'crystalloidMl')), colloidMl: num(val(f, 'colloidMl')), bloodMl: num(val(f, 'bloodMl')), urineMl: num(val(f, 'urineMl')), bloodLossMl: num(val(f, 'bloodLossMl')),
        events: val(f, 'events') || null, reversal: val(f, 'reversal') || null, extubatedAt: val(f, 'extubatedAt') || null, condition: val(f, 'condition') || null };
      try { await api.post('/api/ot/surgery/anaes?id=' + s.id, b); ui.toast('Anaesthesia record saved'); reload(); }
      catch (e) { $$('.field-error', f).forEach((x) => x.remove()); O.fieldErrors(f, e); if (e.errors) Object.entries(e.errors).filter(([k]) => /^(drugs|vitals)\./.test(k)).forEach(([, m]) => $('#a-save', box).insertAdjacentHTML('beforebegin', `<span class="field-error" role="alert">${esc(m[0])}</span> `)); ui.toast(e.message, 'error'); }
    };
  };

  /* ================================================================ recovery tab */
  O.recoveryTab = async (box, s, S, reload) => {
    let x;
    try { x = await api.get('/api/ot/surgery/recovery?id=' + s.id); } catch (e) { box.innerHTML = `<div class="empty"><strong>${esc(e.message)}</strong></div>`; return; }
    const r = x.recovery, can = S.can.nurse;
    if (!r) {
      box.innerHTML = `<p class="help">${s.status === 'DONE' ? 'The patient is out of the theatre and not yet in recovery.' : 'The patient comes to recovery after leaving the theatre.'}</p>
        ${can && s.status === 'DONE' ? '<button class="btn btn-primary" id="r-in">Into recovery now</button>' : ''}`;
      if ($('#r-in', box)) $('#r-in', box).onclick = async () => { try { await api.post('/api/ot/surgery/recovery/in?id=' + s.id, {}); ui.toast('In recovery'); reload(); } catch (e) { ui.toast(e.message, 'error'); } };
      return;
    }
    const last = x.obs[x.obs.length - 1];
    const tag = (n) => `<span class="tag ${n >= 9 ? 'ok' : n >= 7 ? 'warn' : 'danger'}">${n}</span>`;
    const open = !r.outAt;
    box.innerHTML = `<div class="crm-tags">${open ? '<span class="tag warn">in recovery</span>' : `<span class="tag ok">out to ${esc(TO[r.dischargeTo].toLowerCase())}</span>`}
        ${last ? `<span class="help">last Aldrete</span> ${tag(last.aldrete)}` : ''}</div>
      <p class="help" style="margin:6px 0 10px">In ${dt(r.inAt)} · ${esc(r.inBy)}${r.outAt ? ` · out ${dt(r.outAt)} · ${esc(r.outBy)}${r.notes ? ' · ' + esc(r.notes) : ''}` : ''}${x.baselineSbp ? ` · BP before surgery ${x.baselineSbp} systolic` : ''}</p>
      ${x.obs.length ? `<table class="data"><thead><tr><th>Time</th><th>HR</th><th>BP</th><th>SpO2</th><th>RR</th><th>Pain</th>${ALD.map(([, l]) => `<th title="${esc(l)}">${esc(l.split(' ')[0])}</th>`).join('')}<th>Aldrete</th><th>Notes</th></tr></thead>
        <tbody>${x.obs.map((o) => `<tr><td>${O.time(o.at)}</td><td>${o.hr ?? ''}</td><td>${o.sbp ? o.sbp + '/' + (o.dbp ?? '') : ''}</td><td>${o.spo2 ?? ''}</td><td>${o.rr ?? ''}</td><td>${o.pain ?? ''}</td>
          ${ALD.map(([k]) => `<td>${o[k]}</td>`).join('')}<td>${tag(o.aldrete)}</td><td class="help">${esc([o.notes, o.createdBy].filter(Boolean).join(' · '))}</td></tr>`).join('')}</tbody></table>` : '<p class="help">No observations yet.</p>'}
      ${open && can ? `<div class="ot-ck" style="margin-top:12px" id="ro"><h3>Observation</h3>
        <div class="fields crm-form"><div class="field w2"><label>Pulse</label><input type="number" name="hr" min="20" max="250"></div><div class="field w2"><label>BP sys</label><input type="number" name="sbp"></div>
          <div class="field w2"><label>BP dia</label><input type="number" name="dbp"></div><div class="field w2"><label>SpO2</label><input type="number" name="spo2" min="40" max="100"></div>
          <div class="field w2"><label>RR</label><input type="number" name="rr"></div><div class="field w2"><label>Pain (0–10)</label><input type="number" name="pain" min="0" max="10"></div></div>
        ${ALD.map(([k, l, c]) => `<div class="q"><span>${esc(l)}</span><span class="seg" data-name="${k}">${c.map((t, i) => `<label><input type="radio" name="ro-${k}" value="${i}"><span>${i} · ${esc(t)}</span></label>`).join('')}</span></div>`).join('')}
        <div style="display:flex;gap:8px;margin-top:8px;align-items:center"><b id="ro-sum">Aldrete —</b><input name="notes" placeholder="Notes (optional)" maxlength="500" style="flex:1"><button class="btn btn-primary" id="ro-save">Save observation</button></div></div>
        <div class="ot-ck"><h3>Out of recovery</h3><div style="display:flex;gap:8px;flex-wrap:wrap;align-items:center" id="rx">
          <select name="to" aria-label="Where to">${opts(kv(TO), '', 'Where to…')}</select><input name="notes" placeholder="Handover notes (why, for the ICU)" maxlength="1000" style="flex:1;min-width:220px">
          <button class="btn" id="rx-save">Out of recovery</button></div><p class="help" style="margin:6px 0 0">To the ward or home only with a last Aldrete score of 9 or more.</p></div>` : ''}`;
    if (!open || !can) return;
    const ro = $('#ro', box);
    const sum = () => { const v = ALD.map(([k]) => $(`input[name="ro-${k}"]:checked`, ro)); $('#ro-sum', ro).textContent = 'Aldrete ' + (v.every(Boolean) ? v.reduce((a, i) => a + Number(i.value), 0) : '—'); };
    ro.addEventListener('change', sum);
    $('#ro-save', ro).onclick = async () => {
      const b = { hr: num(val(ro, 'hr')), sbp: num(val(ro, 'sbp')), dbp: num(val(ro, 'dbp')), spo2: num(val(ro, 'spo2')), rr: num(val(ro, 'rr')), pain: num(val(ro, 'pain')), notes: val(ro, 'notes') || null };
      ALD.forEach(([k]) => { const c = $(`input[name="ro-${k}"]:checked`, ro); b[k] = c ? Number(c.value) : null; });
      try { const res = await api.post('/api/ot/surgery/recovery/obs?id=' + s.id, b); ui.toast('Aldrete ' + res.aldrete); reload(); } catch (e) { O.fieldErrors(ro, e); ui.toast(e.message, 'error'); }
    };
    $('#rx-save', box).onclick = async () => {
      const rx = $('#rx', box);
      try { await api.post('/api/ot/surgery/recovery/out?id=' + s.id, { to: val(rx, 'to') || null, notes: val(rx, 'notes') || null }); ui.toast('Out of recovery'); reload(); } catch (e) { ui.toast(e.message, 'error'); }
    };
  };
})();
