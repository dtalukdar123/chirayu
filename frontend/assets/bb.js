/* HMIS blood centre helpers (change 068).
 *   HMIS.bb.GROUPS, groupName(code), groupTag(code), statusTag(kind, status), compatible(kind, patient, unit)
 *   HMIS.bb.printUnitLabels(units)   bag labels with a barcode (70 × 40 mm)
 *   HMIS.bb.printIssueSlip(request, crossMatches)   compatibility report and issue slip (A5), which goes with the blood
 */
(function () {
  const H = window.HMIS, esc = H.esc;
  const GROUPS = [['AP', 'A+'], ['AN', 'A−'], ['BP', 'B+'], ['BN', 'B−'], ['ABP', 'AB+'], ['ABN', 'AB−'], ['OP', 'O+'], ['ON', 'O−']];
  const groupName = (g) => (GROUPS.find((x) => x[0] === g) || [g, g || '—'])[1];
  const groupTag = (g) => (g ? `<span class="tag" style="font-weight:700">${esc(groupName(g))}</span>` : '<span class="tag muted">not grouped</span>');
  const ST = {
    unit: { QUARANTINE: ['Quarantine', 'warn'], AVAILABLE: ['Available', 'ok'], RESERVED: ['Reserved', 'info'], ISSUED: ['Issued', 'info'], TRANSFUSED: ['Transfused', 'muted'], DISCARDED: ['Discarded', 'danger'] },
    donation: { SCREENING: ['With the doctor', 'warn'], FIT: ['To collect', 'info'], DEFERRED: ['Deferred', 'muted'], COLLECTED: ['To test', 'warn'], TESTED: ['To separate', 'warn'], SEPARATED: ['Components made', 'ok'], DISCARDED: ['Discarded', 'danger'] },
    request: { REQUESTED: ['To group', 'warn'], SAMPLE: ['To cross-match / issue', 'info'], ISSUED: ['Issued', 'ok'], CLOSED: ['Closed', 'muted'], CANCELLED: ['Cancelled', 'muted'] },
    cross: { RESERVED: ['Reserved', 'info'], RELEASED: ['Released', 'muted'], REJECTED: ['Incompatible', 'danger'], ISSUED: ['Issued', 'ok'], RETURNED: ['Returned', 'muted'], TRANSFUSED: ['Transfused', 'ok'] }
  };
  const statusTag = (kind, s) => { const x = (ST[kind] || {})[s] || [s, 'muted']; return `<span class="tag ${x[1]}">${esc(x[0])}</span>`; };
  /** Same rule as the server: red cells by the patient's antibodies, plasma the other way, platelets any ABO; Rh− patients get Rh− cells. */
  function compatible(kind, p, u) {
    const pa = p.slice(0, -1), ua = u.slice(0, -1), rhOk = p.slice(-1) !== 'N' || u.slice(-1) === 'N';
    if (kind === 'WHOLE') return pa === ua && rhOk;
    if (kind === 'RED') return rhOk && (ua === 'O' || ua === pa || pa === 'AB');
    if (kind === 'PLASMA') return ua === 'AB' || ua === pa || pa === 'O';
    if (kind === 'PLATELET') return rhOk;
    return false;
  }
  const dt = (v) => (v ? H.fmtDateTime(v) : '');
  const ageSex = (p) => { const a = H.ageFrom(p.dob); return [a ? a.text : '', p.gender ? H.lookupName('GENDER', p.gender) : ''].filter(Boolean).join(' / '); };

  function printHtml(title, css, body) {
    const f = document.createElement('iframe');
    f.style.cssText = 'position:fixed;right:0;bottom:0;width:0;height:0;border:0';
    document.body.appendChild(f);
    f.contentDocument.open();
    f.contentDocument.write(`<!doctype html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>body { font: 10pt/1.35 Arial, sans-serif; color: #000; margin: 0; } ${css}</style></head><body>${body}</body></html>`);
    f.contentDocument.close();
    H.brand.afterImages(f.contentDocument, () => { try { f.contentWindow.focus(); f.contentWindow.print(); } catch { /* blocked */ } setTimeout(() => f.remove(), 1500); });
  }

  function printUnitLabels(units) {
    const one = (u) => `<div class="lb">
        <div class="r"><b class="g">${esc(groupName(u.bloodGroup))}</b><span class="c">${esc(u.componentName || u.componentCode)}</span></div>
        <div class="bc">${H.lab ? H.lab.barcode(u.unitNo) : ''}</div>
        <div class="r"><b>${esc(u.unitNo)}</b><span>${u.volumeMl ? esc(u.volumeMl) + ' mL' : ''}</span></div>
        <div class="r"><span>Collected ${esc(H.fmtDate(u.collectedAt))}</span><span><b>Expires ${esc(H.fmtDate(u.expiresAt))}</b></span></div>
        <div class="r s"><span>${esc(H.brand.displayName())}</span><span>${u.status === 'QUARANTINE' ? 'QUARANTINE – NOT FOR ISSUE' : 'Released · TTI non-reactive'}</span></div></div>`;
    units = units.filter((u) => u.status !== 'DISCARDED');
    printHtml('Bag labels', `@page { size: 70mm 40mm; margin: 0; }
      .lb { width: 70mm; height: 40mm; box-sizing: border-box; padding: 1.5mm 2.5mm; page-break-after: always; overflow: hidden; font-size: 8pt; }
      .r { display: flex; justify-content: space-between; gap: 2mm; white-space: nowrap; } .g { font-size: 20pt; line-height: 1; } .c { font-weight: 700; font-size: 9pt; align-self: center; }
      .bc svg { width: 100%; height: 10mm; display: block; margin: 1mm 0; } .s { font-size: 6.5pt; margin-top: .6mm; }`, units.map(one).join(''));
  }

  function printIssueSlip(r, list) {
    const rows = list.map((x) => `<tr><td><b>${esc(x.unitNo)}</b></td><td>${esc(x.componentName || '')}</td><td><b>${esc(groupName(x.bloodGroup))}</b></td><td>${x.volumeMl ? esc(x.volumeMl) + ' mL' : ''}</td>
        <td>${esc(H.fmtDate(x.expiresAt))}</td><td>${x.result === 'EMERGENCY' ? '<b>NOT CROSS-MATCHED (emergency)</b>' : 'Compatible' + (x.method === 'GEL' ? ' (gel card ' + esc(x.ahgResult || '0') + ')' : x.isResult || x.ahgResult ? ' (IS ' + esc(x.isResult || '0') + ', AHG ' + esc(x.ahgResult || '0') + ')' : '')}</td></tr>`).join('');
    const body = `${H.brand.printHeader({ sub: 'Blood Centre', right: '<b>BLOOD ISSUE AND<br>COMPATIBILITY REPORT</b>' })}
      <table class="pt"><tr><td>Patient</td><td><b>${esc(r.patientName)}</b></td><td>UHID</td><td><b>${esc(r.uhid)}</b></td></tr>
        <tr><td>Age / sex</td><td>${esc(ageSex(r))}</td><td>Patient's group</td><td><b style="font-size:12pt">${esc(groupName(r.patientGroup))}</b>${r.antibodyScreen === 'POS' ? ' · antibody screen positive' : ''}</td></tr>
        <tr><td>${r.ipNo ? 'IP no. / bed' : 'Bill no.'}</td><td>${esc(r.ipNo ? r.ipNo + (r.wardBed ? ' · ' + r.wardBed : '') : r.billNo || '')}</td><td>Request</td><td>${esc(r.requestNo)} · ${esc(r.priority.toLowerCase())}</td></tr>
        <tr><td>Doctor</td><td>${r.doctorName ? 'Dr ' + esc(r.doctorName) : ''}</td><td>Issued</td><td>${esc(dt(list[0] && list[0].issuedAt))}</td></tr></table>
      <table class="u"><thead><tr><th>Unit no.</th><th>Component</th><th>Group</th><th>Volume</th><th>Expiry</th><th>Cross-match</th></tr></thead><tbody>${rows}</tbody></table>
      <p>Antibody screen ${r.antibodyScreen === 'POS' ? '<b>positive</b>' + (r.antibodyNote ? ' (' + esc(r.antibodyNote) + ')' : '') : 'negative'}. Issued by <b>${esc((list[0] && list[0].issuedBy) || '')}</b> to <b>${esc((list[0] && list[0].issuedTo) || '')}</b>${list[0] && list[0].issuedToRole ? ', ' + esc(list[0].issuedToRole) : ''}, after the pre-issue checks.</p>
      <div class="chk"><b>Before starting the transfusion, at the bedside:</b> check the patient's name, UHID and group against this slip and the bag label, and the unit number and expiry;
        start within 30 minutes of issue; watch the patient closely for the first 15 minutes, and record pulse, BP and temperature before, at 15 minutes and at the end.
        If there is any reaction (fever, chills, rash, breathlessness, back pain, fall in BP, dark urine), <b>stop the transfusion</b>, keep the line open with normal saline,
        inform the doctor and send the bag, the giving set and fresh blood and urine samples to the blood centre.</div>
      <div class="sg"><span>Blood centre technician</span><span>Received by (name, sign, time)</span><span>Transfusion started by</span></div>`;
    printHtml('Blood issue ' + r.requestNo, `@page { size: A5 landscape; margin: 8mm 10mm; }
      table { width: 100%; border-collapse: collapse; } .pt td { padding: .6mm 1.5mm; font-size: 9pt; } .pt td:nth-child(odd) { color: #333; width: 15%; }
      .pt { border-bottom: 1px solid #000; margin-bottom: 2mm; }
      .u th, .u td { border: 1px solid #000; padding: 1mm 1.5mm; font-size: 9pt; text-align: left; } .u th { background: #eee; }
      p { font-size: 9pt; margin: 2mm 0; } .chk { border: 1px solid #000; padding: 1.5mm 2mm; font-size: 8pt; line-height: 1.35; }
      .sg { display: flex; justify-content: space-between; margin-top: 12mm; font-size: 8.5pt; } .sg span { border-top: 1px solid #000; padding-top: 1mm; width: 30%; text-align: center; }`, body);
  }

  /** Signature box on a canvas: pen by mouse, finger or stylus. */
  function signaturePad(cv) {
    const ctx = cv.getContext('2d'); let drawing = false, used = false, last = null;
    ctx.lineWidth = 3; ctx.lineCap = 'round'; ctx.lineJoin = 'round'; ctx.strokeStyle = '#111';
    const pos = (e) => { const r = cv.getBoundingClientRect(); return [(e.clientX - r.left) * cv.width / r.width, (e.clientY - r.top) * cv.height / r.height]; };
    cv.addEventListener('pointerdown', (e) => { drawing = true; last = pos(e); cv.setPointerCapture(e.pointerId); e.preventDefault(); });
    cv.addEventListener('pointermove', (e) => { if (!drawing) return; const p = pos(e); ctx.beginPath(); ctx.moveTo(last[0], last[1]); ctx.lineTo(p[0], p[1]); ctx.stroke(); last = p; used = true; });
    const stop = () => { drawing = false; };
    cv.addEventListener('pointerup', stop); cv.addEventListener('pointercancel', stop);
    return { clear() { ctx.clearRect(0, 0, cv.width, cv.height); used = false; }, empty: () => !used, data: () => cv.toDataURL('image/png') };
  }

  const relName = (d) => ({ SO: 'S/o', DO: 'D/o', WO: 'W/o' }[d.relationType] || '') + ' ' + (d.relationName || '');
  const nextDate = (d) => (d.nextEligible ? H.fmtDate(d.nextEligible) : 'now');

  /** Donor card, credit-card size (85.6 × 54 mm), two sides. */
  function printDonorCard(d) {
    const perm = String(d.deferredUntil || '').startsWith('9999');
    printHtml('Donor card ' + d.donorNo, `@page { size: 85.6mm 54mm; margin: 0; }
      .c { width: 85.6mm; height: 54mm; box-sizing: border-box; padding: 3mm 4mm; page-break-after: always; overflow: hidden; font-size: 7.5pt; position: relative; }
      .h { display: flex; justify-content: space-between; align-items: center; border-bottom: .3mm solid #000; padding-bottom: 1mm; font-weight: 700; font-size: 8pt; }
      .g { position: absolute; right: 4mm; top: 11mm; font-size: 26pt; font-weight: 700; border: .6mm solid #000; border-radius: 2mm; padding: 0 2mm; }
      .n { font-size: 11pt; font-weight: 700; margin-top: 2mm; } .r { margin-top: .8mm; } .bc svg { width: 52mm; height: 9mm; display: block; margin-top: 2mm; }
      ul { margin: 1mm 0 0 3mm; padding: 0; } li { margin: .4mm 0; }`,
      `<div class="c"><div class="h"><span>${esc(H.brand.displayName())}</span><span>BLOOD DONOR CARD</span></div>
        <div class="g">${esc(groupName(d.bloodGroup) || '?')}</div>
        <div class="n">${esc(d.name)}</div><div class="r">${esc(relName(d))}</div>
        <div class="r">Donor no. <b>${esc(d.donorNo)}</b> · ${esc(ageSex(d))}</div>
        <div class="r">Donations: <b>${esc(d.donations)}</b>${d.lastDonatedAt ? ' · last ' + esc(H.fmtDate(d.lastDonatedAt)) : ''}</div>
        <div class="r">${perm ? '' : 'Next donation from: <b>' + esc(nextDate(d)) + '</b>'}</div>
        <div class="bc">${H.lab ? H.lab.barcode(d.donorNo) : ''}</div></div>
       <div class="c"><div class="h"><span>Thank you for giving blood</span><span>Show this card when you donate</span></div>
        <ul><li>Men may give whole blood every 3 months, women every 4 months.</li><li>Eat well and sleep well before donating; do not come on an empty stomach.</li>
        <li>Tell the blood centre if you fall ill within 2 weeks after donating.</li><li>Bring your family and friends: one donation can help up to three patients.</li></ul>
        <div class="r" style="margin-top:2mm">${esc(H.brand.displayName())} Blood Centre${d.mobile ? '' : ''}</div></div>`);
  }

  /** Certificate of appreciation for a donation (A4 landscape). */
  function printCertificate(d, n) {
    printHtml('Certificate ' + (n.bagNo || ''), `@page { size: A4 landscape; margin: 12mm; }
      .f { border: 3mm double #8a1c1c; height: 180mm; box-sizing: border-box; padding: 12mm 18mm; text-align: center; font-family: Georgia, 'Times New Roman', serif; }
      h1 { font-size: 30pt; color: #8a1c1c; margin: 6mm 0 2mm; letter-spacing: .04em; } h2 { font-size: 14pt; font-weight: 400; margin: 0 0 10mm; }
      .nm { font-size: 24pt; font-weight: 700; margin: 4mm 0; border-bottom: .4mm solid #000; display: inline-block; padding: 0 10mm 1mm; }
      p { font-size: 13pt; line-height: 1.6; margin: 3mm 0; } .sg { display: flex; justify-content: space-between; margin-top: 24mm; font-size: 11pt; }
      .sg span { border-top: .3mm solid #000; padding-top: 1mm; width: 70mm; } .meta { font-size: 10pt; margin-top: 6mm; }`,
      `<div class="f">${H.brand.printHeader({ sub: 'Blood Centre', right: '' })}
        <h1>Certificate of Appreciation</h1><h2>for voluntary blood donation</h2>
        <p>This is to certify that</p><div class="nm">${esc(d.name)}</div><p>${esc(relName(d))}</p>
        <p>donated blood on <b>${esc(H.fmtDate(n.collectionStart || n.screenedAt))}</b>${n.campName ? ' at <b>' + esc(n.campName) + '</b>' : ' at our blood centre'}.
          This gift of life will help patients in need. We thank you for this noble act.</p>
        <div class="meta">Donor no. ${esc(d.donorNo)} · Bag no. ${esc(n.bagNo || '')} · Donation no. ${esc(d.donations)}</div>
        <div class="sg"><span>Medical officer, Blood Centre</span><span>In-charge, Blood Centre</span></div></div>`);
  }

  /** The donor record: registration, questionnaire, consent with signature, examination, collection, after-care (A4). */
  function printConsent(d, n, questions, signature) {
    let a = []; try { a = JSON.parse(n.answers || '[]'); } catch { a = []; }
    const qrow = (x) => { const q = questions.find((y) => y.code === x.code) || { text: x.code }; return `<tr><td>${esc(q.text)}</td><td class="c"><b>${x.yes ? 'Yes' : 'No'}</b></td><td>${x.when ? esc(H.fmtDate(x.when)) : ''}</td></tr>`; };
    const v = (label, val) => `<td class="l">${label}</td><td>${val == null || val === '' ? '—' : esc(val)}</td>`;
    const body = `${H.brand.printHeader({ sub: 'Blood Centre', right: '<b>BLOOD DONOR RECORD<br>AND CONSENT</b>' })}
      <table class="k"><tr>${v('Name', d.name)}${v('Donor no.', d.donorNo)}</tr><tr>${v('Relation', relName(d))}${v('Age / sex', ageSex(d))}</tr>
        <tr>${v('Address', [d.address, d.city, d.district, d.pincode].filter(Boolean).join(', '))}${v('Mobile', d.mobile)}</tr>
        <tr>${v('Occupation', d.occupation ? H.lookupName('OCCUPATION', d.occupation) : '')}${v('ID', d.idType ? d.idType + ' …' + (d.idLast4 || '') : '')}</tr>
        <tr>${v('Donation', ({ VOLUNTARY: 'Voluntary', REPLACEMENT: 'Replacement', FAMILY: 'Family / friend', AUTOLOGOUS: 'Autologous', APHERESIS: 'Apheresis' }[n.donationType] || n.donationType) + (n.forUhid ? ' for ' + n.forPatientName + ' (' + n.forUhid + ')' : ''))}${v('Date', H.fmtDateTime(n.screenedAt))}</tr>
        ${n.campName ? `<tr>${v('Camp', n.campName)}${v('Previous donations', d.donations)}</tr>` : ''}</table>
      <h3>Questionnaire</h3><table class="q"><thead><tr><th>Question</th><th>Answer</th><th>When</th></tr></thead><tbody>${a.map(qrow).join('')}</tbody></table>
      ${n.medicineNote ? `<p>Medicines: ${esc(n.medicineNote)}</p>` : ''}
      <h3>Consent</h3><ol class="cs"><li>I have read (or been read) the donor information, understood it, and had my questions answered. I am donating of my own free will and without payment.</li>
        <li>I agree that my blood will be tested for HIV, hepatitis B and C, syphilis and malaria, grouped, and used for any patient, or discarded if found unsafe.</li>
        <li>I agree to be informed of any abnormal test result, and to be called for counselling and further tests.</li>
        <li>The answers I have given are true to the best of my knowledge.</li></ol>
      <div class="sig"><div>${signature ? `<img src="${signature}" alt="Signature">` : ''}<span>Donor's signature · ${esc(H.fmtDateTime(n.consentAt))}</span></div><div><span style="margin-top:14mm">Witness: ${esc(n.consentWitness || '')}</span></div></div>
      ${n.examinedAt ? `<h3>Medical examination</h3><table class="k"><tr>${v('Weight', n.weightKg + ' kg')}${v('Hb', n.hbGdl + ' g/dL (' + (n.hbMethod || '') + ')')}</tr>
        <tr>${v('BP', n.bpSys + '/' + n.bpDia + ' mmHg')}${v('Pulse / temp', n.pulse + ' /min, ' + n.tempC + ' °C')}</tr>
        <tr>${v('Decision', n.status === 'DEFERRED' && !n.bagNo ? 'Deferred: ' + (n.deferReason || '') : 'Fit to donate')}${v('Medical officer', n.examinedBy + ', ' + H.fmtDateTime(n.examinedAt))}</tr></table>` : ''}
      ${n.collectionStart ? `<h3>Collection</h3><table class="k"><tr>${v('Bag no.', n.bagNo)}${v('Bag', (n.bagType || '').toLowerCase() + ' ' + n.volumeMl + ' mL · ' + (n.bagMake || '') + ' lot ' + (n.bagLot || ''))}</tr>
        <tr>${v('Time', H.fmtDateTime(n.collectionStart) + ' – ' + H.fmtDateTime(n.collectionEnd).slice(-5))}${v('Collected', n.collectedMl + ' mL (' + (n.collectionResult || '').toLowerCase() + ')')}</tr>
        <tr>${v('Phlebotomist', n.phlebotomist)}${v('Donor reaction', n.reactionType ? n.reactionType.toLowerCase() + ', ' + (n.reactionSeverity || '').toLowerCase() + ': ' + (n.reactionCare || '') : (n.aftercareAt ? 'None' : ''))}</tr></table>` : ''}`;
    printHtml('Donor record ' + d.donorNo, `@page { size: A4 portrait; margin: 10mm 12mm; }
      h3 { font-size: 10pt; margin: 3mm 0 1mm; text-transform: uppercase; letter-spacing: .04em; border-bottom: .3mm solid #000; }
      table { width: 100%; border-collapse: collapse; } .k td { padding: .6mm 1.5mm; font-size: 8.5pt; vertical-align: top; } .k td.l { color: #333; width: 16%; }
      .q th, .q td { border: .2mm solid #999; padding: .5mm 1.5mm; font-size: 7.8pt; text-align: left; } .q td.c { text-align: center; width: 12mm; } .q td:last-child { width: 22mm; }
      .cs { font-size: 8pt; margin: 1mm 0 0 5mm; padding: 0; } p { font-size: 8.5pt; margin: 1mm 0; }
      .sig { display: flex; justify-content: space-between; margin-top: 2mm; font-size: 8pt; } .sig div { width: 45%; } .sig img { height: 16mm; display: block; } .sig span { display: block; border-top: .3mm solid #000; padding-top: .5mm; }`, body);
  }

  /** Quality control of one unit: a value for each parameter of its component, checked against the limits. */
  let specCache = null;
  async function qcDialog(u, after) {
    if (!u) return;
    try { specCache = specCache || await H.api.get('/api/bb/qc/specs'); } catch (e) { H.ui.toast(e.message, 'error'); return; }
    const specs = specCache.filter((s) => s.componentCode === u.componentCode);
    if (!specs.length) { H.ui.toast('No QC parameters are set for ' + (u.componentName || u.componentCode), 'error'); return; }
    const lim = (s) => [s.minValue != null ? '≥ ' + s.minValue : '', s.maxValue != null ? '≤ ' + s.maxValue : ''].filter(Boolean).join(', ');
    let old = []; try { old = await H.api.get('/api/bb/units/qc?id=' + u.id); } catch { old = []; }
    const body = document.createElement('div');
    body.innerHTML = `<p class="help" style="margin-top:0">Unit <b>${esc(u.unitNo)}</b> · ${esc(u.componentName || '')}</p>
      <table class="grid"><thead><tr><th>Parameter</th><th>Limit</th><th>Value</th><th></th></tr></thead><tbody>
      ${specs.map((s) => `<tr data-p="${esc(s.parameter)}"><td>${esc(s.label)}${s.unitText ? ' <span class="help">(' + esc(s.unitText) + ')</span>' : ''}</td><td>${esc(lim(s))}</td>
        <td><input type="number" step="0.01" style="width:100px"></td><td class="pf"></td></tr>`).join('')}</tbody></table>
      <div class="field" style="margin-top:8px"><label for="qc-n">Note</label><input id="qc-n" maxlength="200"></div>
      <label class="check"><input type="checkbox" id="qc-used"> <span>The unit was used up for the test (it is discarded as “used for QC”)</span></label>
      ${old.length ? `<p class="help" style="margin-bottom:0">Earlier: ${old.map((q) => esc(q.parameter + ' ' + q.value + (q.pass ? ' ✓' : ' ✗'))).join(', ')}</p>` : ''}`;
    body.addEventListener('input', () => {
      body.querySelectorAll('tr[data-p]').forEach((tr) => {
        const s = specs.find((x) => x.parameter === tr.dataset.p), v = tr.querySelector('input').value;
        const ok = v === '' ? null : (s.minValue == null || Number(v) >= s.minValue) && (s.maxValue == null || Number(v) <= s.maxValue);
        tr.querySelector('.pf').innerHTML = ok == null ? '' : ok ? '<span class="tag ok">Pass</span>' : '<span class="tag danger">Fail</span>';
      });
    });
    const dlg = H.ui.dialog({ title: 'Quality control', body, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Save', value: 'ok', primary: true }] });
    dlg.beforeClose = async (v) => {
      if (v !== 'ok') return true;
      const values = [...body.querySelectorAll('tr[data-p]')].map((tr) => ({ parameter: tr.dataset.p, value: tr.querySelector('input').value === '' ? null : Number(tr.querySelector('input').value) })).filter((x) => x.value != null);
      try { await H.api.post('/api/bb/units/qc?id=' + u.id, { values, usedUp: body.querySelector('#qc-used').checked, note: body.querySelector('#qc-n').value || null }); H.ui.toast('QC saved'); if (after) after(); return true; }
      catch (e) { H.ui.toast(e.message, 'error'); return false; }
    };
  }

  const SYMPTOMS = [['FEVER', 'Fever (rise ≥ 1 °C)'], ['CHILLS', 'Chills'], ['RIGORS', 'Rigors'], ['RASH', 'Rash'], ['ITCHING', 'Itching'], ['URTICARIA', 'Hives'],
    ['BREATHLESS', 'Breathlessness'], ['WHEEZE', 'Wheeze'], ['CHEST_PAIN', 'Chest pain'], ['BACK_PAIN', 'Back / loin pain'], ['HYPOTENSION', 'Fall in BP'], ['HYPERTENSION', 'Rise in BP'],
    ['TACHYCARDIA', 'Fast pulse'], ['NAUSEA', 'Nausea / vomiting'], ['HAEMATURIA', 'Red / dark urine'], ['JAUNDICE', 'Jaundice'], ['BLEEDING', 'Unexplained bleeding'], ['SHOCK', 'Shock'],
    ['ANXIETY', 'Restlessness, sense of doom'], ['OTHER', 'Other']];
  const symptomNames = (csv) => String(csv || '').split(',').filter(Boolean).map((c) => (SYMPTOMS.find((s) => s[0] === c) || [c, c])[1]).join(', ');
  const vitalsHtml = (p) => `<div class="grid-auto" style="display:grid;grid-template-columns:repeat(6,minmax(0,1fr));gap:6px">
      ${[['tempC', 'Temp °C', '0.1'], ['pulse', 'Pulse', '1'], ['bpSys', 'BP sys', '1'], ['bpDia', 'BP dia', '1'], ['rr', 'Resp.', '1'], ['spo2', 'SpO₂ %', '1']].map(([k, l, s]) =>
        `<div class="field" style="margin:0"><label for="${p}-${k}">${l}</label><input id="${p}-${k}" data-v="${k}" type="number" step="${s}"></div>`).join('')}</div>`;
  const readVitals = (el) => { const v = {}; el.querySelectorAll('[data-v]').forEach((i) => { v[i.dataset.v] = i.value === '' ? null : Number(i.value); }); return v; };

  /** Report a transfusion reaction: signs, vital signs now, whether the transfusion was stopped, what was done. */
  function reactionDialog(path, after) {
    const body = document.createElement('div');
    body.innerHTML = `<p class="rx" style="margin-top:0;color:var(--danger);font-weight:600">Stop the transfusion, keep the line open with normal saline, inform the doctor, and send the bag, giving set and fresh blood and urine samples to the blood centre.</p>
      <b style="font-size:13px">Signs and symptoms</b><div class="grid-auto" style="display:grid;grid-template-columns:repeat(3,minmax(0,1fr));gap:2px 12px;margin:4px 0 8px">
      ${SYMPTOMS.map(([c, n]) => `<label class="check"><input type="checkbox" class="sy" value="${c}"> <span>${esc(n)}</span></label>`).join('')}</div>
      <b style="font-size:13px">Vital signs now</b>${vitalsHtml('rv')}
      <div class="grid-auto" style="display:grid;grid-template-columns:1fr 1fr;gap:8px;margin-top:8px">
        <div class="field" style="margin:0"><label for="rv-on">Minutes after the start</label><input id="rv-on" type="number" min="0"></div>
        <div class="field" style="margin:0"><label for="rv-vol">Volume given so far (mL)</label><input id="rv-vol" type="number" min="0" max="700"></div></div>
      <label class="check" style="margin-top:6px"><input type="checkbox" id="rv-stop" checked> <span>Transfusion stopped</span></label>
      <div class="field"><label for="rv-act">What was done</label><textarea id="rv-act" rows="2" style="width:100%" placeholder="e.g. Stopped at 14:20, NS running, Dr informed, inj. hydrocortisone and pheniramine given; bag and samples sent"></textarea></div>`;
    const dlg = H.ui.dialog({ title: 'Transfusion reaction', body, wide: true, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Report', value: 'ok', danger: true }] });
    dlg.beforeClose = async (v) => {
      if (v !== 'ok') return true;
      const num = (s) => { const x = body.querySelector(s).value; return x === '' ? null : Number(x); };
      try {
        await H.api.post(path, { symptoms: [...body.querySelectorAll('.sy:checked')].map((c) => c.value), vitals: readVitals(body), onsetMinutes: num('#rv-on'), volumeGivenMl: num('#rv-vol'),
          stopped: body.querySelector('#rv-stop').checked, actionTaken: body.querySelector('#rv-act').value });
        H.ui.toast('Reaction reported to the blood centre'); if (after) after(); return true;
      } catch (e) { H.ui.toast(e.message, 'error'); return false; }
    };
  }

  /** A <datalist id="bb-eq"> of the blood centre's storage equipment, for the "kept in" fields. */
  let eqList = null;
  function equipmentList() {
    if (eqList) return eqList;
    eqList = H.api.get('/api/bb/equipment').then((list) => {
      const dl = document.createElement('datalist'); dl.id = 'bb-eq';
      dl.innerHTML = list.filter((x) => x.status === 'ACTIVE' && ['REFRIGERATOR', 'DEEP_FREEZER', 'PLATELET_AGITATOR'].includes(x.kind))
        .map((x) => `<option value="${esc(x.name)}">${esc([x.code, x.location].filter(Boolean).join(' · '))}</option>`).join('');
      document.body.appendChild(dl);
    }).catch(() => {});
    return eqList;
  }

  H.bb = { printHtml, equipmentList, GROUPS, groupName, groupTag, statusTag, compatible, ageSex, printUnitLabels, printIssueSlip, signaturePad, printDonorCard, printCertificate, printConsent, qcDialog,
    SYMPTOMS, symptomNames, vitalsHtml, readVitals, reactionDialog };
})();
