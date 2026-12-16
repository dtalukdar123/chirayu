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
    donation: { DEFERRED: ['Deferred', 'muted'], COLLECTED: ['To test', 'warn'], TESTED: ['To separate', 'warn'], SEPARATED: ['Components made', 'ok'], DISCARDED: ['Discarded', 'danger'] },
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
        <div class="r s"><span>${esc(H.brand.displayName())}</span><span>${u.status === 'QUARANTINE' ? 'QUARANTINE – not tested' : 'TTI non-reactive'}</span></div></div>`;
    printHtml('Bag labels', `@page { size: 70mm 40mm; margin: 0; }
      .lb { width: 70mm; height: 40mm; box-sizing: border-box; padding: 1.5mm 2.5mm; page-break-after: always; overflow: hidden; font-size: 8pt; }
      .r { display: flex; justify-content: space-between; gap: 2mm; white-space: nowrap; } .g { font-size: 20pt; line-height: 1; } .c { font-weight: 700; font-size: 9pt; align-self: center; }
      .bc svg { width: 100%; height: 10mm; display: block; margin: 1mm 0; } .s { font-size: 6.5pt; margin-top: .6mm; }`, units.map(one).join(''));
  }

  function printIssueSlip(r, list) {
    const rows = list.map((x) => `<tr><td><b>${esc(x.unitNo)}</b></td><td>${esc(x.componentName || '')}</td><td><b>${esc(groupName(x.bloodGroup))}</b></td><td>${x.volumeMl ? esc(x.volumeMl) + ' mL' : ''}</td>
        <td>${esc(H.fmtDate(x.expiresAt))}</td><td>${x.result === 'EMERGENCY' ? '<b>NOT CROSS-MATCHED (emergency)</b>' : 'Compatible' + (x.method ? ' (' + esc({ IS: 'immediate spin', AHG: 'AHG', GEL: 'gel card' }[x.method] || x.method) + ')' : '')}</td></tr>`).join('');
    const body = `${H.brand.printHeader({ sub: 'Blood Centre', right: '<b>BLOOD ISSUE AND<br>COMPATIBILITY REPORT</b>' })}
      <table class="pt"><tr><td>Patient</td><td><b>${esc(r.patientName)}</b></td><td>UHID</td><td><b>${esc(r.uhid)}</b></td></tr>
        <tr><td>Age / sex</td><td>${esc(ageSex(r))}</td><td>Patient's group</td><td><b style="font-size:12pt">${esc(groupName(r.patientGroup))}</b>${r.antibodyScreen === 'POS' ? ' · antibody screen positive' : ''}</td></tr>
        <tr><td>${r.ipNo ? 'IP no. / bed' : 'Bill no.'}</td><td>${esc(r.ipNo ? r.ipNo + (r.wardBed ? ' · ' + r.wardBed : '') : r.billNo || '')}</td><td>Request</td><td>${esc(r.requestNo)} · ${esc(r.priority.toLowerCase())}</td></tr>
        <tr><td>Doctor</td><td>${r.doctorName ? 'Dr ' + esc(r.doctorName) : ''}</td><td>Issued</td><td>${esc(dt(list[0] && list[0].issuedAt))}</td></tr></table>
      <table class="u"><thead><tr><th>Unit no.</th><th>Component</th><th>Group</th><th>Volume</th><th>Expiry</th><th>Cross-match</th></tr></thead><tbody>${rows}</tbody></table>
      <p>Issued by <b>${esc((list[0] && list[0].issuedBy) || '')}</b> to <b>${esc((list[0] && list[0].issuedTo) || '')}</b>.</p>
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

  H.bb = { GROUPS, groupName, groupTag, statusTag, compatible, ageSex, printUnitLabels, printIssueSlip };
})();
