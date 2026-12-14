/*
 * Doctor workbench helpers.
 *   HMIS.emr.typeahead(input, { fetch(q), render(item), onPick(item), onEnterText(text), minChars })
 *   HMIS.emr.qty(dose, perDay, days, form)       suggested quantity for a medicine line
 *   HMIS.emr.printPrescription(encounter, freqs)  the OPD prescription (A4, or A5 when short)
 *   HMIS.emr.printCertificate(cert)               a medical certificate
 *   HMIS.emr.CERT_KINDS, vitalsText(e), bmi(w, h)
 */
(function () {
  'use strict';
  const H = window.HMIS;
  const { $, esc } = H;

  /* ---------------- type-and-search box with a floating result list */
  function typeahead(input, opts) {
    const box = document.createElement('div');
    box.className = 'pp-results emr-ta';
    box.hidden = true;
    document.body.appendChild(box);
    let items = [], act = 0, seq = 0;
    const place = () => {
      const r = input.getBoundingClientRect();
      box.style.left = r.left + 'px'; box.style.top = (r.bottom + 2) + 'px';
      box.style.width = Math.max(r.width, opts.width || 360) + 'px';
    };
    const close = () => { box.hidden = true; };
    const draw = () => {
      // inside a modal dialog the list must live in the dialog: a modal sits above everything else on the page
      const host = input.closest('dialog') || document.body;
      if (box.parentNode !== host) host.appendChild(box);
      place();
      box.hidden = false;
      box.innerHTML = items.length ? items.map((it, i) => `<button type="button" class="pp-hit ${i === act ? 'active' : ''}" data-i="${i}">${opts.render(it)}</button>`).join('')
        : `<div class="pp-none">${esc(opts.emptyText || 'Nothing matches.')}${opts.onEnterText ? ' Press Enter to add it as written.' : ''}</div>`;
    };
    const run = H.debounce(async () => {
      const q = input.value.trim();
      if (q.length < (opts.minChars ?? 1)) { close(); return; }
      const my = ++seq;
      try { const r = await opts.fetch(q); if (my !== seq) return; items = r || []; act = 0; draw(); } catch (e) { items = []; close(); }
    }, 160);
    const pick = (it) => { close(); input.value = ''; opts.onPick(it); };
    input.addEventListener('input', run);
    input.addEventListener('focus', () => { if (input.value.trim() && items.length) draw(); });
    input.addEventListener('blur', () => setTimeout(close, 180));
    input.addEventListener('keydown', (e) => {
      if (e.key === 'ArrowDown' && !box.hidden) { e.preventDefault(); act = Math.min(items.length - 1, act + 1); draw(); }
      else if (e.key === 'ArrowUp' && !box.hidden) { e.preventDefault(); act = Math.max(0, act - 1); draw(); }
      else if (e.key === 'Escape') close();
      else if (e.key === 'Enter') {
        e.preventDefault();
        if (!box.hidden && items[act]) pick(items[act]);
        else if (opts.onEnterText && input.value.trim()) { const t = input.value.trim(); close(); input.value = ''; opts.onEnterText(t); }
      }
    });
    box.addEventListener('mousedown', (e) => e.preventDefault());
    box.addEventListener('click', (e) => { const b = e.target.closest('[data-i]'); if (b) pick(items[Number(b.dataset.i)]); });
    window.addEventListener('scroll', () => { if (!box.hidden) place(); }, true);
    window.addEventListener('resize', () => { if (!box.hidden) place(); });
    return { close, el: box };
  }

  /* ---------------- quantity: tablets and capsules are counted; anything else is one pack */
  const COUNTED = ['TAB', 'CAP'];
  function qty(dose, perDay, days, form, freqCode) {
    if (!days) return null;
    const m = String(dose || '1').match(/(\d+(?:\.\d+)?)(?:\s*\/\s*(\d+))?/);
    let per = m ? Number(m[1]) / (m[2] ? Number(m[2]) : 1) : 1;
    if (/^\s*(half|½)/i.test(dose || '')) per = 0.5;
    if (form && !COUNTED.includes(form)) return 1;
    if (freqCode === 'STAT') return Math.ceil(per);
    if (perDay == null) return null;   // when needed: the doctor writes the quantity
    const pd = freqCode === 'WEEKLY' ? 1 / 7 : freqCode === 'ALT' ? 0.5 : perDay;   // stored rounded (0.143); use the exact value
    return Math.ceil(Math.round(per * pd * days * 1e6) / 1e6);
  }

  const bmi = (w, h) => (w && h ? Math.round((w / ((h / 100) ** 2)) * 10) / 10 : null);
  function vitalsText(e) {
    return [
      e.tempF != null ? `Temp ${e.tempF} °F` : '', e.pulse != null ? `Pulse ${e.pulse}/min` : '',
      e.bpSystolic != null ? `BP ${e.bpSystolic}/${e.bpDiastolic} mmHg` : '', e.respRate != null ? `RR ${e.respRate}/min` : '',
      e.spO2 != null ? `SpO2 ${e.spO2}%` : '', e.weightKg != null ? `Wt ${e.weightKg} kg` : '', e.heightCm != null ? `Ht ${e.heightCm} cm` : '',
      bmi(e.weightKg, e.heightCm) ? `BMI ${bmi(e.weightKg, e.heightCm)}` : ''
    ].filter(Boolean).join(' · ');
  }

  const CERT_KINDS = [
    { code: 'SICK', name: 'Sick leave (rest advised)' },
    { code: 'FITNESS', name: 'Fitness to resume duty' },
    { code: 'ATTEND', name: 'Attended the OPD' },
    { code: 'GENERAL', name: 'General medical certificate' }
  ];

  function printHtml(title, css, body) {
    const html = `<!doctype html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>
      body { font: 10pt/1.4 Arial, sans-serif; color: #000; margin: 0; }
      .hd { display: flex; justify-content: space-between; align-items: flex-end; border-bottom: 2px solid #000; padding-bottom: 2mm; }
      .hd h1 { font-size: 13pt; margin: 0; } .hd .sub { font-size: 8.5pt; }
      .dr { text-align: right; font-size: 9pt; } .dr b { font-size: 10.5pt; }
      .pt { display: grid; grid-template-columns: 2fr 1fr 1fr; gap: 1mm 4mm; font-size: 9pt; padding: 2mm 0; border-bottom: 1px solid #000; }
      .lbl { font-weight: 700; font-size: 9pt; margin-top: 3mm; text-transform: uppercase; letter-spacing: .04em; }
      .txt { white-space: pre-wrap; font-size: 9.5pt; }
      table { width: 100%; border-collapse: collapse; font-size: 9.5pt; margin-top: 1mm; }
      th, td { padding: 1mm 1.2mm; text-align: left; vertical-align: top; border-bottom: 1px solid #ccc; } th { border-bottom: 1px solid #000; font-size: 8.5pt; }
      .rx { font: 700 16pt Georgia, serif; margin-top: 2mm; }
      .g { font-size: 8pt; color: #333; }
      .sign { margin-top: 14mm; text-align: right; font-size: 9pt; }
      .foot { margin-top: 6mm; border-top: 1px solid #000; padding-top: 1mm; font-size: 8pt; display: flex; justify-content: space-between; }
      .cx { border: 2px solid #000; text-align: center; font-weight: 700; padding: 1mm; margin: 2mm 0; }
      ${css || ''}
    </style></head><body>${body}</body></html>`;
    const f = document.createElement('iframe');
    f.style.cssText = 'position:fixed;right:0;bottom:0;width:0;height:0;border:0';
    document.body.appendChild(f);
    f.contentDocument.open(); f.contentDocument.write(html); f.contentDocument.close();
    H.brand.afterImages(f.contentDocument, () => { try { f.contentWindow.focus(); f.contentWindow.print(); } catch { /* blocked */ } setTimeout(() => f.remove(), 1000); });
  }

  const header = (e) => H.brand.printHeader({ sub: 'Department of ' + (e.departmentName || '') + ' · Out-patient department',
    right: `<div class="dr"><b>Dr ${esc(e.doctorName)}</b><br>${esc(e.doctorQualification || '')}${e.doctorDesignation ? '<br>' + esc(e.doctorDesignation) : ''}${e.doctorRegistrationNo ? '<br>Reg. no. ' + esc(e.doctorRegistrationNo) : ''}</div>` });
  const ageSex = (p) => { const a = H.ageFrom(p.dob); return [a ? a.text : '', p.gender ? H.lookupName('GENDER', p.gender) : ''].filter(Boolean).join(' / '); };

  function printPrescription(e) { return H.print ? H.print.run('PRESCRIPTION', e, () => builtInPrescription(e)) : builtInPrescription(e); }
  function builtInPrescription(e) {
    const dx = (e.diagnoses || []).map((d) => `${esc(d.description)}${d.icdCode ? ` <span class="g">(${esc(d.icdCode)})</span>` : ''}${d.kind === 'PROVISIONAL' ? ' <span class="g">provisional</span>' : ''}`).join('; ');
    const meds = (e.medicines || []).map((m, i) => `<tr><td>${i + 1}</td><td><b>${esc(m.drugName)}</b>${m.generic && m.generic !== m.drugName ? `<div class="g">${esc(m.generic)}</div>` : ''}</td>
      <td>${esc(m.dose || '')}</td><td>${esc(m.pattern ? m.pattern + ' (' + (m.frequencyName || m.frequency) + ')' : (m.frequencyName || m.frequency || ''))}</td>
      <td>${esc(m.route ? H.lookupName('MED_ROUTE', m.route) : '')}</td><td>${m.days ? esc(m.days + ' day' + (m.days > 1 ? 's' : '')) : ''}</td><td>${m.qty != null ? esc(String(m.qty)) : ''}</td>
      <td>${esc([m.instruction ? H.lookupName('MED_INSTR', m.instruction) : '', m.remarks || ''].filter(Boolean).join('. '))}</td></tr>`).join('');
    const orders = (e.orders || []).filter((o) => o.status !== 'CANCELLED');
    const vit = vitalsText(e);
    const body = `${header(e)}
      <div class="pt"><div>Patient: <b>${esc(e.patientName)}</b></div><div>UHID: <b>${esc(e.uhid)}</b></div><div>Date: ${esc(H.fmtDate(e.visitDate))}</div>
        <div>Age / sex: ${esc(ageSex(e))}</div><div>Visit: ${esc(e.visitNo)}</div><div>Token: ${esc(e.tokenNo)}</div>
        ${e.allergies ? `<div style="grid-column:1/-1"><b>Allergies:</b> ${esc(e.allergies)}</div>` : ''}</div>
      ${vit ? `<div class="lbl">Vitals</div><div class="txt">${esc(vit)}</div>` : ''}
      ${e.complaints ? `<div class="lbl">Complaints</div><div class="txt">${esc(e.complaints)}</div>` : ''}
      ${e.history ? `<div class="lbl">History</div><div class="txt">${esc(e.history)}</div>` : ''}
      ${e.examination ? `<div class="lbl">Examination</div><div class="txt">${esc(e.examination)}</div>` : ''}
      ${dx ? `<div class="lbl">Diagnosis</div><div class="txt">${dx}</div>` : e.impression ? `<div class="lbl">Impression</div><div class="txt">${esc(e.impression)}</div>` : ''}
      ${meds ? `<div class="rx">℞</div><table><thead><tr><th>#</th><th>Medicine</th><th>Dose</th><th>When</th><th>Route</th><th>For</th><th>Qty</th><th>Instructions</th></tr></thead><tbody>${meds}</tbody></table>` : ''}
      ${orders.length ? `<div class="lbl">Investigations / procedures advised</div><div class="txt">${orders.map((o) => esc(o.serviceName) + (o.priority === 'URGENT' ? ' (urgent)' : '') + (o.remarks ? ' – ' + esc(o.remarks) : '')).join('<br>')}</div>` : ''}
      ${e.advice ? `<div class="lbl">Advice</div><div class="txt">${esc(e.advice)}</div>` : ''}
      ${(e.referrals || []).length ? `<div class="lbl">Referred to</div><div class="txt">${e.referrals.map((r) => esc(r.toDoctorName ? 'Dr ' + r.toDoctorName + (r.toDepartmentName ? ', ' + r.toDepartmentName : '') : r.toDepartmentName || r.externalTo || '') + ': ' + esc(r.reason)).join('<br>')}</div>` : ''}
      ${e.followUpDate ? `<div class="lbl">Follow-up</div><div class="txt">On ${esc(H.fmtDate(e.followUpDate))} (after ${esc(e.followUpDays)} days)${e.followUpNote ? '. ' + esc(e.followUpNote) : ''}</div>` : ''}
      <div class="sign">Dr ${esc(e.doctorName)}${e.doctorRegistrationNo ? '<br>Reg. no. ' + esc(e.doctorRegistrationNo) : ''}</div>
      <div class="foot"><span>${e.status === 'FINAL' ? '' : 'Draft · '}Printed ${esc(H.fmtDateTime(new Date().toISOString()))}</span><span>Bring this prescription on your next visit</span></div>`;
    printHtml('Prescription ' + e.visitNo, '@page { size: A4 portrait; margin: 10mm 12mm; }', body);
  }

  function printCertificate(c) {
    const nm = esc(c.patientName), age = esc(ageSex(c));
    const range = c.fromDate && c.toDate ? `from <b>${esc(H.fmtDate(c.fromDate))}</b> to <b>${esc(H.fmtDate(c.toDate))}</b> (${Math.round((new Date(c.toDate) - new Date(c.fromDate)) / 86400000) + 1} days)` : '';
    const textFor = {
      SICK: `This is to certify that ${nm} (${age}), UHID ${esc(c.uhid)}, was examined by me${c.visitDate ? ' on ' + esc(H.fmtDate(c.visitDate)) : ''}${c.diagnosis ? ' and is suffering from <b>' + esc(c.diagnosis) + '</b>' : ''}. Rest is advised ${range}.`,
      FITNESS: `This is to certify that ${nm} (${age}), UHID ${esc(c.uhid)}, was under my treatment${c.diagnosis ? ' for <b>' + esc(c.diagnosis) + '</b>' : ''} and is now fit to resume duty from <b>${esc(H.fmtDate(c.fromDate))}</b>.`,
      ATTEND: `This is to certify that ${nm} (${age}), UHID ${esc(c.uhid)}, attended the out-patient department of ${esc(c.departmentName || '')}${c.visitDate ? ' on ' + esc(H.fmtDate(c.visitDate)) : ''}${c.fromDate && c.toDate ? ' ' + range : ''}.`,
      GENERAL: `This is to certify that ${nm} (${age}), UHID ${esc(c.uhid)}, was examined by me${c.visitDate ? ' on ' + esc(H.fmtDate(c.visitDate)) : ''}${c.diagnosis ? '. Diagnosis: <b>' + esc(c.diagnosis) + '</b>' : ''}.`
    };
    const kind = (CERT_KINDS.find((k) => k.code === c.kind) || { name: 'Medical certificate' }).name;
    const body = `${header(c)}
      <h2 style="text-align:center;margin:8mm 0 2mm;letter-spacing:.08em">MEDICAL CERTIFICATE</h2>
      <div style="text-align:center;font-size:9pt">${esc(kind)}</div>
      ${c.status === 'CANCELLED' ? `<div class="cx">CANCELLED: ${esc(c.cancelReason || '')}</div>` : ''}
      <div style="display:flex;justify-content:space-between;margin:6mm 0 4mm;font-size:9.5pt"><span>Certificate no: <b>${esc(c.certNo)}</b></span><span>Date: ${esc(H.fmtDate(c.issuedAt))}</span></div>
      <p style="font-size:11pt;line-height:1.8">${textFor[c.kind] || textFor.GENERAL}</p>
      ${c.remarks ? `<p style="font-size:10.5pt;line-height:1.6">${esc(c.remarks)}</p>` : ''}
      <div style="display:flex;justify-content:space-between;margin-top:22mm;font-size:9.5pt"><span>Signature / thumb impression of the patient</span>
        <span style="text-align:right">Dr ${esc(c.doctorName)}<br>${esc(c.doctorQualification || '')}${c.doctorRegistrationNo ? '<br>Reg. no. ' + esc(c.doctorRegistrationNo) : ''}<br>Seal</span></div>
      <div class="foot"><span>Issued by ${esc(c.issuedBy)} · ${esc(H.fmtDateTime(c.issuedAt))}</span><span>Not valid for medico-legal purposes</span></div>`;
    printHtml(c.certNo, '@page { size: A4 portrait; margin: 14mm 16mm; }', body);
  }

  /* ------------------------------------------------------------------ vitals readout
   * Rule-based reading of the vitals: the same answer every time, worked out in the browser (no data leaves it).
   *   BMI      Asian-Indian cut-offs (Indian consensus 2009, WHO Asia-Pacific): <18.5 / 18.5-22.9 / 23-24.9 / >=25
   *   BP       ISH 2020: normal <130/85, high-normal 130-139/85-89, grade 1 140-159/90-99, grade 2 >=160/100
   *   NEWS2    Royal College of Physicians 2017, worked out assuming the patient is alert and on room air
   * Adults (18+) only for BP, pulse, breathing and NEWS2 ranges; children need age charts.
   * Returns [{ level: 'ok' | 'watch' | 'alert' | 'info', title, text }] and a short line for the notes.
   */
  function vitalsReadout(v, who = {}) {
    const out = [], age = who.age, adult = age == null || age >= 18;
    const add = (level, title, text) => out.push({ level, title, text });
    const r1 = (x) => Math.round(x * 10) / 10;
    const lc = (x) => x.charAt(0).toLowerCase() + x.slice(1);
    const { tempF: t, pulse: p, bpSystolic: s, bpDiastolic: d, respRate: rr, spO2: o, weightKg: w, heightCm: h } = v;
    const notes = [];
    // BMI
    const b = bmi(w, h);
    if (b && adult) {
      const cls = b < 16 ? ['alert', 'Severely underweight'] : b < 18.5 ? ['watch', 'Underweight'] : b < 23 ? ['ok', 'Normal weight'] : b < 25 ? ['watch', 'Overweight'] : b < 30 ? ['watch', 'Obese, class I'] : ['alert', 'Obese, class II'];
      const who_ = b < 18.5 ? 'underweight' : b < 25 ? 'normal' : b < 30 ? 'overweight' : 'obese';
      const m = (h / 100) ** 2, lo = r1(18.5 * m), hi = r1(22.9 * m);
      const gap = w > hi ? `about ${r1(w - hi)} kg above` : w < lo ? `about ${r1(lo - w)} kg below` : 'within';
      add(cls[0], `BMI ${b}: ${cls[1]} (Asian cut-off)`, `Healthy weight for ${h} cm: ${lo}–${hi} kg; ${gap === 'within' ? 'within it' : gap + ' it'}. WHO scale: ${who_}.`
        + (b >= 23 ? ' Higher risk of diabetes, hypertension and heart disease: check waist, sugar and lipids.' : '')
        + (who.gender === 'F' && age >= 15 && age <= 50 ? ' Not valid in pregnancy.' : ''));
      notes.push(`BMI ${b} (${lc(cls[1])}, Asian cut-off)`);
    } else if (b) add('info', `BMI ${b}`, 'Children and teenagers: read BMI on the IAP growth chart for age and sex.');
    // Blood pressure
    if (s && d && adult) {
      let c;
      if (s >= 180 || d >= 110) c = ['alert', 'Severe hypertension (≥180/110)', 'Recheck now. Look for headache, chest pain, breathlessness, vision change or weakness (hypertensive emergency).'];
      else if (s >= 160 || d >= 100) c = ['alert', 'Grade 2 hypertension', 'Recheck after 5 minutes of rest; confirm with repeat or home readings.'];
      else if (s >= 140 || d >= 90) c = ['watch', 'Grade 1 hypertension', 'Recheck after 5 minutes of rest; a single reading does not confirm hypertension.'];
      else if (s >= 130 || d >= 85) c = ['watch', 'High-normal BP', 'Advise lifestyle measures and yearly checks.'];
      else if (s < 90 || d < 60) c = ['alert', 'Low BP (hypotension)', 'Check for dizziness, dehydration, bleeding or infection.'];
      else c = ['ok', 'Normal BP', ''];
      const map = Math.round((s + 2 * d) / 3);
      add(c[0], `BP ${s}/${d}: ${c[1]}`, `${c[2]} Mean arterial pressure ${map} mmHg${map < 65 ? ' (low: poor organ perfusion)' : ''}.`.trim());
      notes.push(`BP ${s}/${d} (${lc(c[1])})`);
    }
    // Pulse
    if (p && adult) {
      if (p > 220 || p < 25) add('alert', `Pulse ${p}`, 'Outside the usual range: check the entry.');
      else if (p > 130) add('alert', `Pulse ${p}: Marked tachycardia`, 'Look for fever, dehydration, pain, bleeding, arrhythmia; consider ECG.');
      else if (p > 100) add('watch', `Pulse ${p}: Tachycardia`, 'Common with fever, anxiety, pain or dehydration.');
      else if (p < 50) add('watch', `Pulse ${p}: Bradycardia`, 'Normal in athletes; otherwise check drugs (beta blockers) and consider ECG.');
      else add('ok', `Pulse ${p}: Normal`, '');
    }
    // Temperature
    if (t) {
      if (t < 95) add('alert', `Temp ${t} °F: Hypothermia`, 'Below 95 °F (35 °C).');
      else if (t >= 103) add('alert', `Temp ${t} °F: High fever`, 'Above 103 °F (39.4 °C).');
      else if (t >= 100.4) add('watch', `Temp ${t} °F: Fever`, `${r1((t - 32) * 5 / 9)} °C.`);
      else if (t >= 99.5) add('watch', `Temp ${t} °F: Slightly raised`, '');
      else add('ok', `Temp ${t} °F: Normal`, '');
    }
    // SpO2
    if (o) {
      if (o < 90) add('alert', `SpO2 ${o}%: Severe hypoxaemia`, 'Needs oxygen and urgent assessment.');
      else if (o < 92) add('alert', `SpO2 ${o}%: Hypoxaemia`, 'Below 92%: assess and consider oxygen (target 88–92% in known COPD).');
      else if (o < 95) add('watch', `SpO2 ${o}%: Low-normal`, 'Recheck with a warm finger; acceptable in known COPD.');
      else add('ok', `SpO2 ${o}%: Normal`, '');
    }
    // Breathing rate
    if (rr && adult) {
      if (rr > 60 || rr < 5) add('alert', `Resp ${rr}/min`, 'Very unusual for an adult: check the entry (was SpO2 or pulse typed here?).');
      else if (rr >= 25) add('alert', `Resp ${rr}/min: Marked tachypnoea`, '');
      else if (rr > 20) add('watch', `Resp ${rr}/min: Tachypnoea`, '');
      else if (rr < 12) add('watch', `Resp ${rr}/min: Slow breathing`, 'Check for sedation or opioids.');
      else add('ok', `Resp ${rr}/min: Normal`, '');
    }
    // Combined signs (adults)
    if (adult && p && s && p <= 220 && s >= 50) {
      const si = r1(p / s);
      if (si >= 1) add('alert', `Shock index ${si}`, 'Pulse higher than systolic BP: look for blood loss, sepsis or dehydration.');
    }
    if (adult && rr && s && rr >= 22 && rr <= 60 && s <= 100) add('alert', 'Sepsis screen (qSOFA)', 'Breathing ≥22/min and systolic BP ≤100: if there is also confusion, suspect sepsis.');
    if (adult && [t, p, s, rr, o].every((x) => x != null) && rr <= 60) {
      const c = (t - 32) * 5 / 9;
      const sc = [rr <= 8 ? 3 : rr <= 11 ? 1 : rr <= 20 ? 0 : rr <= 24 ? 2 : 3, o <= 91 ? 3 : o <= 93 ? 2 : o <= 95 ? 1 : 0,
        s <= 90 ? 3 : s <= 100 ? 2 : s <= 110 ? 1 : s <= 219 ? 0 : 3, p <= 40 ? 3 : p <= 50 ? 1 : p <= 90 ? 0 : p <= 110 ? 1 : p <= 130 ? 2 : 3,
        c <= 35 ? 3 : c <= 36 ? 1 : c <= 38 ? 0 : c <= 39 ? 1 : 2];
      const n = sc.reduce((a, x) => a + x, 0), red = sc.some((x) => x === 3);
      const lvl = n >= 7 ? ['alert', 'High risk: urgent clinical review'] : n >= 5 ? ['alert', 'Medium risk: prompt review'] : red ? ['watch', 'One vital sign in the red range'] : n >= 1 ? ['watch', 'Low risk'] : ['ok', 'Low risk'];
      add(lvl[0], `NEWS2 ${n}: ${lvl[1]}`, 'Early warning score, assuming the patient is alert and breathing room air.');
      notes.push(`NEWS2 ${n}`);
    }
    return { items: out, note: notes.join(', ') };
  }

  /* ------------------------------------------------------------------ drug allergy check (same rules as the server, Emr/Allergy.cs)
   * all: GET /api/emr/allergens. A patient's classes = ticked codes + classes named in the free-text note.
   */
  const allergy = {
    isNkda: (note) => /^\s*nkda\s*$/i.test(note || ''),
    fromNote(note, all) {
      const t = String(note || '').toLowerCase();
      if (!t || allergy.isNkda(t)) return [];
      const word = (s) => new RegExp('(^|[^\\p{L}])' + s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&') + '($|[^\\p{L}])', 'u').test(t);
      return all.filter((a) => a.synonyms.some(word) || a.rules.some((r) => r.level === 'ALLERGY' && r.pattern.length >= 5 && t.includes(r.pattern))).map((a) => a.code);
    },
    classes(codes, note, all) { return [...new Set([...(allergy.isNkda(note) ? [] : codes || []), ...allergy.fromNote(note, all)])]; },
    check(name, generic, codes, all) {
      const t = `${name || ''} ${generic || ''}`.toLowerCase(), set = new Set(codes);
      const hits = [];
      all.filter((a) => set.has(a.code)).forEach((a) => {
        const r = a.rules.filter((x) => t.includes(x.pattern)).sort((x, y) => (x.level === 'ALLERGY' ? 0 : 1) - (y.level === 'ALLERGY' ? 0 : 1))[0];
        if (r) hits.push({ code: a.code, name: a.name, level: r.level, pattern: r.pattern, note: r.note });
      });
      return hits.sort((x, y) => (x.level === 'ALLERGY' ? 0 : 1) - (y.level === 'ALLERGY' ? 0 : 1));
    },
    /** What to consider instead of a medicine stopped for allergen class `code` (subs: GET /api/emr/substitutes).
     *  Rows written for this very medicine win over the class-wide ones; any the patient is also allergic to are left out. */
    substitutes(name, generic, code, subs, codes, all) {
      const t = `${name || ''} ${generic || ''}`.toLowerCase();
      const mine = subs.filter((s) => s.allergenCode === code);
      const specific = mine.filter((s) => s.forPattern && t.includes(s.forPattern));
      const longest = specific.reduce((n, s) => Math.max(n, s.forPattern.length), 0);
      const rows = specific.length ? specific.filter((s) => s.forPattern.length === longest) : mine.filter((s) => !s.forPattern);
      const seen = new Set();
      return rows.sort((a, b) => a.sortOrder - b.sortOrder).filter((s) => !seen.has(s.generic.toLowerCase()) && seen.add(s.generic.toLowerCase())).map((s) => {
        const hits = allergy.check(s.generic, s.generic, codes, all);
        return { generic: s.generic, note: s.note, blocked: hits.find((h) => h.level === 'ALLERGY'), caution: hits.find((h) => h.level === 'CROSS') };
      }).filter((s) => !s.blocked);
    }
  };

  /** Medicine search for prescribing: the drug list, then medicines from the item master. */
  const findDrugs = (q) => H.api.get('/api/emr/drugs?items=1&q=' + encodeURIComponent(q));
  /** A picked medicine as a drug-list entry: an item-master medicine not yet in the drug list is added to it (and linked) first.
   *  Returns null (after saying why) when that fails. */
  async function resolveDrug(d) {
    if (d.id || !d.itemId) return d;
    try { return await H.api.post('/api/emr/drugs/from-item?itemId=' + d.itemId, {}); }
    catch (e) { H.ui.toast('Could not add ' + d.name + ' to the drug list: ' + e.message, 'error'); return null; }
  }
  const drugMeta = (d) => [d.generic, d.strength && !(d.generic || '').includes(d.strength) ? d.strength : '', d.manufacturer].filter(Boolean).join(' · ');

  H.emr = { typeahead, findDrugs, resolveDrug, drugMeta, qty, bmi, vitalsText, vitalsReadout, allergy, CERT_KINDS, printPrescription, printCertificate };
})();
