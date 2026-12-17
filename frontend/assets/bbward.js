/* HMIS blood on the ward (change 071): the doctor's requisition, the sample, the bedside check, the transfusion with its
 * observations, and reporting a reaction. Drawn in the nursing chart's Blood tab.
 *   HMIS.bbWard.render(pane, patientInfo, { canChart, canOrder, admissionId, gender })
 */
(function () {
  const H = window.HMIS, B = H.bb, esc = H.esc;
  const { $, $$, api, ui } = H;
  const dt = (v) => (v ? H.fmtDateTime(v) : '');
  const IND = [['ANAEMIA', 'Anaemia'], ['BLEEDING', 'Active bleeding'], ['SURGERY', 'Surgery (planned or ongoing)'], ['THROMBOCYTOPENIA', 'Low platelets'], ['COAGULOPATHY', 'Coagulopathy / bleeding risk'], ['OBSTETRIC', 'Obstetric'], ['OTHER', 'Other']];
  const SPECIAL = ['Irradiated', 'Leucodepleted', 'Washed', 'CMV negative'];
  const opt = (list, v, blank) => (blank != null ? `<option value="">${blank}</option>` : '') + list.map(([c, n]) => `<option value="${esc(c)}" ${v === c ? 'selected' : ''}>${esc(n)}</option>`).join('');
  let comps = null;

  function stage(r) {
    if (r.status === 'CANCELLED') return ['Cancelled', 'muted'];
    if (r.status === 'CLOSED') return ['Closed', 'muted'];
    if (r.status === 'ISSUED') return ['Issued', 'ok'];
    if (r.status === 'SAMPLE') return [r.reserved ? `${r.reserved} unit(s) ready to collect` : 'Being cross-matched', 'info'];
    if (r.sampleStatus === 'ACCEPTED') return ['Sample accepted; being grouped', 'info'];
    if (r.sampleStatus === 'COLLECTED') return ['Sample sent', 'info'];
    if (r.sampleStatus === 'REJECTED') return ['Sample rejected: send a fresh one', 'danger'];
    return ['Send the patient\'s sample', 'warn'];
  }

  async function render(pane, ctx) {
    comps = comps || await api.get('/api/nursing/blood/components').catch(() => []);
    const list = await api.get('/api/nursing/blood?admissionId=' + ctx.admissionId);
    const vt = (x) => { let a = []; try { a = JSON.parse(x.vitals || '[]'); } catch { a = []; } return a; };
    const unit = (r, x) => {
      const v = vt(x), has15 = v.some((o) => o.phase === '15MIN');
      const step = x.status === 'ISSUED' ? (!x.bedsideAt ? 'bedside' : !x.startedAt ? 'start' : !has15 ? '15MIN' : 'run') : 'done';
      const btn = !ctx.canChart ? '' : step === 'bedside' ? `<button type="button" class="btn btn-sm btn-primary" data-b="bedside" data-x="${x.id}">Bedside check…</button>`
        : step === 'start' ? `<button type="button" class="btn btn-sm btn-primary" data-b="start" data-x="${x.id}">Start transfusion…</button>`
        : step === '15MIN' ? `<button type="button" class="btn btn-sm btn-primary" data-b="15MIN" data-x="${x.id}">15-minute check…</button>`
        : step === 'run' ? `<button type="button" class="btn btn-sm" data-b="HOURLY" data-x="${x.id}">Hourly check…</button> <button type="button" class="btn btn-sm btn-primary" data-b="end" data-x="${x.id}">End transfusion…</button>` : '';
      const rx = ctx.canChart && ['ISSUED', 'TRANSFUSED'].includes(x.status) ? ` <button type="button" class="btn btn-sm btn-danger" data-b="reaction" data-x="${x.id}">Reaction…</button>` : '';
      return `<tr><td><b>${esc(x.unitNo)}</b><br><span class="help">${esc(x.componentName || '')}${x.volumeMl ? ', ' + x.volumeMl + ' mL' : ''}</span></td><td>${B.groupTag(x.bloodGroup)}</td>
        <td>${esc(dt(x.issuedAt))}<br><span class="help">to ${esc(x.issuedTo || '')}</span></td>
        <td>${x.bedsideAt ? '✓ ' + esc(dt(x.bedsideAt)) + '<br><span class="help">' + esc(x.bedsideBy) + ' + ' + esc(x.bedsideBy2 || '') + '</span>' : ''}</td>
        <td>${v.map((o) => `<span class="help">${esc({ BEFORE: 'Before', '15MIN': '15 min', HOURLY: 'Hourly', END: 'End' }[o.phase] || o.phase)}: ${esc(o.tempC)}°, P ${esc(o.pulse)}, BP ${esc(o.bpSys)}/${esc(o.bpDia)}</span>`).join('<br>')}</td>
        <td>${x.startedAt ? 'Started ' + esc(dt(x.startedAt)) : ''}${x.endedAt ? `<br>${x.stoppedEarly ? '<b style="color:var(--danger)">Stopped</b>' : 'Ended'} ${esc(dt(x.endedAt))}${x.volumeGivenMl ? ', ' + x.volumeGivenMl + ' mL' : ''}` : ''}
          ${x.status === 'RETURNED' ? 'Returned to the blood centre' : ''}${x.reactionAt ? '<br><b style="color:var(--danger)">Reaction reported</b>' : ''}</td>
        <td style="white-space:nowrap">${btn}${rx}</td></tr>`;
    };
    const card = (r) => {
      const s = stage(r), units = r.crossMatches.filter((x) => ['ISSUED', 'TRANSFUSED', 'RETURNED'].includes(x.status));
      const needSample = ctx.canChart && r.status === 'REQUESTED' && (!r.sampleStatus || r.sampleStatus === 'REJECTED');
      return `<div class="ch-card" style="margin-bottom:10px"><div style="display:flex;justify-content:space-between;gap:8px;flex-wrap:wrap;align-items:flex-start">
          <div><b>${esc(r.componentName)} × ${r.units}</b> <span class="tag ${s[1]}">${esc(s[0])}</span> ${r.priority !== 'ROUTINE' ? `<span class="tag ${r.priority === 'EMERGENCY' ? 'danger' : 'warn'}">${esc(r.priority.toLowerCase())}</span>` : ''}
            <div class="help">${esc(r.requestNo)}${r.requisitionNo ? ' · ' + esc(r.requisitionNo) : ''} · ${esc(dt(r.requestedAt))} by ${esc(r.requestedBy)}${r.requiredBy ? ' · needed by ' + esc(dt(r.requiredBy)) : ''}${r.diagnosis ? ' · ' + esc(r.diagnosis) : ''}</div>
            <div class="help">${r.patientGroup ? 'Group ' + esc(B.groupName(r.patientGroup)) + ' · ' : ''}${r.sampleCollectedAt ? 'Sample ' + esc(dt(r.sampleCollectedAt)) + ' by ' + esc(r.sampleCollectedBy) : 'No sample yet'}${r.sampleRejectReason ? ' · <b style="color:var(--danger)">rejected: ' + esc(r.sampleRejectReason) + '</b>' : ''}</div></div>
          ${needSample ? `<button type="button" class="btn btn-sm btn-primary" data-b="sample" data-r="${r.id}">Sample collected…</button>` : ''}</div>
        ${units.length ? `<div style="overflow:auto;margin-top:6px"><table class="grid"><thead><tr><th>Unit</th><th>Group</th><th>Issued</th><th>Bedside check</th><th>Observations</th><th>Transfusion</th><th></th></tr></thead><tbody>${units.map((x) => unit(r, x)).join('')}</tbody></table></div>` : ''}</div>`;
    };
    pane.innerHTML = `<div class="ch-card" style="margin-bottom:10px;display:flex;justify-content:space-between;gap:8px;align-items:center;flex-wrap:wrap">
        <div><b>Blood and blood components</b><div class="help">The doctor writes the requisition; the nurse sends the sample labelled at the bedside, checks each unit at the bedside with a second person, and records the transfusion.</div></div>
        ${ctx.canOrder ? '<button type="button" class="btn btn-primary" data-b="req">New blood requisition</button>' : ''}</div>
      ${list.length ? list.map(card).join('') : '<div class="empty" style="padding:20px"><strong>No blood asked for</strong>The doctor makes the requisition here.</div>'}`;
    pane.onclick = (e) => {
      const b = e.target.closest('[data-b]'); if (!b) return;
      const k = b.dataset.b, again = () => render(pane, ctx);
      if (k === 'req') requisition(ctx, again);
      else if (k === 'sample') sample(Number(b.dataset.r), again);
      else if (k === 'bedside') bedside(Number(b.dataset.x), again);
      else if (k === 'start') vitalsStep('Start transfusion', '/api/nursing/blood/start?id=' + b.dataset.x, 'BEFORE', again);
      else if (k === '15MIN' || k === 'HOURLY') vitalsStep(k === '15MIN' ? 'Check at 15 minutes' : 'Hourly check', '/api/nursing/blood/observe?id=' + b.dataset.x, k, again);
      else if (k === 'end') vitalsStep('End transfusion', '/api/nursing/blood/end?id=' + b.dataset.x, 'END', again);
      else if (k === 'reaction') B.reactionDialog('/api/nursing/blood/reaction?id=' + b.dataset.x, again);
    };
  }

  function dialog(title, html, ok, fn, wide) {
    const body = document.createElement('div'); body.innerHTML = html;
    const d = ui.dialog({ title, body, wide, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: ok, value: 'ok', primary: true }] });
    d.beforeClose = async (v) => { if (v !== 'ok') return true; try { await fn(body); return true; } catch (e) { ui.toast(e.message, 'error'); return false; } };
    return body;
  }
  const nowLocal = () => { const d = new Date(); return new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16); };
  const iso = (v) => (v ? new Date(v).toISOString() : null);

  function requisition(ctx, after) {
    const female = ctx.gender === 'F';
    const line = () => `<div class="rl" style="display:flex;gap:6px;margin-bottom:4px"><select class="rl-c" style="flex:1">${opt(comps.map((c) => [c.code, c.name]), '', '— component —')}</select>
      <input class="rl-n" type="number" min="1" max="20" value="1" style="width:80px" aria-label="Units"><button type="button" class="btn btn-sm btn-ghost rl-x" title="Remove">✕</button></div>`;
    const body = dialog('Blood requisition', `<div class="grid-auto" style="display:grid;grid-template-columns:repeat(3,minmax(0,1fr));gap:8px">
        <div class="field" style="grid-column:1/-1;margin:0"><label>Components and units <span class="req">*</span></label><div id="rq-lines">${line()}</div><button type="button" class="btn btn-sm btn-ghost" id="rq-add">+ Another component</button></div>
        <div class="field" style="grid-column:span 2;margin:0"><label for="rq-dx">Diagnosis <span class="req">*</span></label><input id="rq-dx" maxlength="200"></div>
        <div class="field" style="margin:0"><label for="rq-ind">Indication <span class="req">*</span></label><select id="rq-ind">${opt(IND, '', '—')}</select></div>
        <div class="field" style="margin:0"><label for="rq-hb">Hb (g/dL)</label><input id="rq-hb" type="number" step="0.1"></div>
        <div class="field" style="margin:0"><label for="rq-plt">Platelets (×10³/µL)</label><input id="rq-plt" type="number"></div>
        <div class="field" style="margin:0"><label for="rq-inr">INR</label><input id="rq-inr" type="number" step="0.01"></div>
        <div class="field" style="margin:0"><label for="rq-pri">Priority</label><select id="rq-pri">${opt([['ROUTINE', 'Routine'], ['URGENT', 'Urgent'], ['EMERGENCY', 'Emergency']], 'ROUTINE')}</select></div>
        <div class="field" style="margin:0"><label for="rq-by">Needed by</label><input id="rq-by" type="datetime-local"></div>
        <div class="field" style="margin:0"><label for="rq-preg">Pregnancies ${female ? '<span class="req">*</span>' : ''}</label><input id="rq-preg" type="number" min="0" max="20" ${female ? '' : 'disabled placeholder="—"'}></div>
        <div class="field" style="margin:0"><label for="rq-pt">Blood given before? <span class="req">*</span></label><select id="rq-pt">${opt([['N', 'No'], ['Y', 'Yes']], '', '—')}</select></div>
        <div class="field" style="grid-column:span 2;margin:0"><label for="rq-ptn">When, what (if yes)</label><input id="rq-ptn" maxlength="200"></div>
        <div class="field" style="margin:0"><label for="rq-pr">Reaction before? <span class="req">*</span></label><select id="rq-pr">${opt([['N', 'No'], ['Y', 'Yes']], '', '—')}</select></div>
        <div class="field" style="grid-column:span 2;margin:0"><label for="rq-prn">Describe the reaction (if yes)</label><input id="rq-prn" maxlength="200"></div>
        <div class="field" style="grid-column:1/-1;margin:0"><label>Special requirements</label><div>${SPECIAL.map((s) => `<label class="check" style="display:inline-flex;margin-right:12px"><input type="checkbox" class="rq-sp" value="${esc(s)}"> <span>${esc(s)}</span></label>`).join('')}</div></div>
        <div class="field" style="grid-column:1/-1;margin:0"><label for="rq-note">Note for the blood centre</label><input id="rq-note" maxlength="300"></div></div>
      <label class="check" style="margin-top:8px;white-space:normal"><input type="checkbox" id="rq-cons"> <span>The patient (or relative) has been told why blood is needed, its risks and alternatives, and has signed the transfusion consent.</span></label>
      <p class="help">Each component is charged to the patient's account as a ward order. Send the patient's sample (EDTA, labelled at the bedside) to the blood centre.</p>`, 'Send requisition', async (bd) => {
      const n = (s) => { const v = $(s, bd).value; return v === '' ? null : Number(v); };
      const yn = (s) => ({ Y: true, N: false }[$(s, bd).value] ?? null);
      const lines = $$('.rl', bd).map((l) => ({ componentCode: $('.rl-c', l).value, units: Number($('.rl-n', l).value) || 1 })).filter((l) => l.componentCode);
      const r = await api.post('/api/nursing/blood/requisition', { admissionId: ctx.admissionId, lines, diagnosis: $('#rq-dx', bd).value, indicationCode: $('#rq-ind', bd).value || null,
        hbGdl: n('#rq-hb'), platelets: n('#rq-plt'), inr: n('#rq-inr'), priority: $('#rq-pri', bd).value, requiredBy: iso($('#rq-by', bd).value), pregnancies: n('#rq-preg'),
        prevTransfusion: yn('#rq-pt'), prevTransfusionNote: $('#rq-ptn', bd).value || null, prevReaction: yn('#rq-pr'), prevReactionNote: $('#rq-prn', bd).value || null,
        special: $$('.rq-sp:checked', bd).map((c) => c.value).join(', ') || null, consentTaken: $('#rq-cons', bd).checked, indication: $('#rq-note', bd).value || null });
      ui.toast('Requisition ' + r.requisitionNo + ' sent. Now send the sample.'); after();
    }, true);
    $('#rq-add', body).addEventListener('click', () => $('#rq-lines', body).insertAdjacentHTML('beforeend', line()));
    $('#rq-lines', body).addEventListener('click', (e) => { const x = e.target.closest('.rl-x'); if (x && $$('.rl', body).length > 1) x.closest('.rl').remove(); });
  }

  function sample(id, after) {
    const b = dialog('Sample for grouping and cross-match', `<div class="field"><label for="sm-at">Taken at</label><input id="sm-at" type="datetime-local" value="${nowLocal()}"></div>
      <label class="check" style="white-space:normal"><input type="checkbox" id="sm-id"> <span>Taken from the right patient (asked the name, checked the wristband) and the tube labelled at the bedside with the full name, UHID, date, time and my signature</span></label>
      <p class="help">One EDTA tube (about 3 mL). Never label tubes away from the patient.</p>`, 'Sample sent', async (bd) => {
      await api.post('/api/nursing/blood/sample?id=' + id, { collectedAt: iso($('#sm-at', bd).value), twoIdentifiers: $('#sm-id', bd).checked });
      ui.toast('Sample recorded: send it to the blood centre'); after();
    });
    return b;
  }

  function bedside(id, after) {
    dialog('Bedside check (two people)', `<p class="help" style="margin-top:0">Read aloud and check with a second nurse or doctor, at the bedside:</p>
      ${[['patientId', 'Patient asked their name and date of birth; wristband name and UHID match the compatibility label'], ['unitMatches', 'Unit number on the bag matches the compatibility label'],
        ['groupMatches', 'Blood group of the bag is compatible with the patient\'s group on the label'], ['expiry', 'Within expiry; issued less than 30 minutes ago (or kept cold)'],
        ['bagIntact', 'Bag intact: no leaks, clots or unusual colour']].map(([k, t]) => `<label class="check" style="white-space:normal;margin:3px 0"><input type="checkbox" class="bs" data-k="${k}"> <span>${esc(t)}</span></label>`).join('')}
      <div class="field" style="margin-top:6px"><label for="bs-2">Second person (name)</label><input id="bs-2" maxlength="100"></div>
      <p class="help">If anything does not match: do not transfuse; send the unit back to the blood centre.</p>`, 'Checked', async (bd) => {
      const b = { secondCheckBy: $('#bs-2', bd).value }; $$('.bs', bd).forEach((c) => { b[c.dataset.k] = c.checked; });
      await api.post('/api/nursing/blood/bedside?id=' + id, b); ui.toast('Bedside check recorded'); after();
    });
  }

  function vitalsStep(title, path, phase, after) {
    dialog(title, `${phase === 'BEFORE' || phase === 'END' ? `<div class="field"><label for="vs-at">${phase === 'END' ? 'Ended at' : 'Started at'}</label><input id="vs-at" type="datetime-local" value="${nowLocal()}"></div>` : ''}
      <b style="font-size:13px">Vital signs</b>${B.vitalsHtml('vs')}
      ${phase === 'END' ? '<div class="grid-auto" style="display:grid;grid-template-columns:1fr 2fr;gap:8px;margin-top:8px"><div class="field" style="margin:0"><label for="vs-vol">Volume given (mL)</label><input id="vs-vol" type="number" min="1" max="700"></div><div class="field" style="margin:0"><label for="vs-note">Note</label><input id="vs-note" maxlength="300"></div></div>' : ''}
      <p class="help">${phase === 'BEFORE' ? 'Start slowly for the first 15 minutes and stay with the patient.' : phase === '15MIN' ? 'Compare with the values before the start; a rise of 1 °C or more, a fall in BP, breathlessness or a rash is a reaction: stop and report.' : 'Finish each unit within 4 hours of starting.'}</p>`,
    'Save', async (bd) => {
      const vitals = B.readVitals(bd);
      const body = phase === 'BEFORE' ? { at: iso($('#vs-at', bd).value), vitals } : phase === 'END' ? { at: iso($('#vs-at', bd).value), vitals, volumeGivenMl: Number($('#vs-vol', bd).value) || null, note: $('#vs-note', bd).value || null } : { phase, vitals };
      await api.post(path, body); ui.toast('Saved'); after();
    });
  }

  H.bbWard = { render };
})();
