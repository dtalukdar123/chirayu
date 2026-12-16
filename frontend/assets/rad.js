/* HMIS radiology helpers (change 067): status tags and the radiology report (A4, built-in layout or the RADREPORT print template).
 *   HMIS.rad.statusTag(status)
 *   HMIS.rad.printReport(study)  /  HMIS.rad.reportDocument(study)   the report as a page (for showing on screen)
 */
(function () {
  const H = window.HMIS, esc = H.esc;
  const STATUS = { ORDERED: ['To see', 'muted'], SCHEDULED: ['Scheduled', 'info'], ARRIVED: ['Arrived', 'warn'], DONE: ['To report', 'warn'],
    REPORTED: ['To verify', 'info'], VERIFIED: ['Verified', 'ok'], CANCELLED: ['Cancelled', 'muted'] };
  const statusTag = (s) => { const x = STATUS[s] || [s, 'muted']; return `<span class="tag ${x[1]}">${esc(x[0])}</span>`; };
  const ageSex = (p) => { const a = H.ageFrom(p.dob); return [a ? a.text : '', p.gender ? H.lookupName('GENDER', p.gender) : ''].filter(Boolean).join(' / '); };
  const dt = (iso) => (iso ? H.fmtDateTime(iso) : '');
  const para = (t) => String(t || '').split('\n').map((x) => `<div>${esc(x) || '&nbsp;'}</div>`).join('');

  function parts(s) {
    const final = s.status === 'VERIFIED';
    const body = `
      ${H.brand.printHeader({ sub: 'Department of Radiology and Imaging', right: '<b>RADIOLOGY REPORT</b>' })}
      ${final ? '' : '<div class="prov">PROVISIONAL – not yet verified</div>'}
      <table class="pt"><tr><td>Patient</td><td><b>${esc(s.patientName)}</b></td><td>UHID</td><td><b>${esc(s.uhid)}</b></td></tr>
        <tr><td>Age / sex</td><td>${esc(ageSex(s))}</td><td>Accession no.</td><td>${esc(s.accessionNo || '')}</td></tr>
        <tr><td>Referred by</td><td>${s.doctorName ? 'Dr ' + esc(s.doctorName) : 'Self'}</td><td>Study done</td><td>${esc(dt(s.doneAt))}</td></tr>
        <tr><td>${s.ipNo ? 'IP no.' : 'Bill no.'}</td><td>${esc(s.billNo || '')}${s.wardBed ? ' · ' + esc(s.wardBed) : ''}</td><td>Reported</td><td>${esc(dt(s.verifiedAt || s.reportedAt))}</td></tr></table>
      <h2>${esc(s.serviceName)}${s.modalityName ? ` <span class="mod">(${esc(s.modalityName)})</span>` : ''}</h2>
      ${s.clinicalNote ? `<div class="blk"><b>Clinical details</b>${para(s.clinicalNote)}</div>` : ''}
      ${s.technique ? `<div class="blk"><b>Technique</b>${para(s.technique)}${s.contrastGiven ? `<div>Contrast: ${esc(s.contrastGiven)}</div>` : ''}</div>` : ''}
      ${s.findings ? `<div class="blk"><b>Findings</b>${para(s.findings)}</div>` : ''}
      ${s.impression ? `<div class="blk imp"><b>Impression</b>${para(s.impression)}</div>` : ''}
      ${s.addendum ? `<div class="blk"><b>Addendum</b>${para(s.addendum)}</div>` : ''}
      <div class="end">— End of report —</div>
      <div class="sg"><span>${final ? `Verified by ${esc(s.verifiedByName || s.verifiedBy || '')}` : `Reported by ${esc(s.reportedByName || s.reportedBy || '')}`}<br>Radiologist</span></div>
      <div class="ft">This report is an opinion on the images and should be read with the clinical findings. Printed ${esc(dt(new Date().toISOString()))}</div>`;
    const css = `@page { size: A4 portrait; margin: 12mm 14mm; }
      .prov { border: 2px solid #000; text-align: center; font-weight: 700; padding: 1mm; margin-top: 2mm; letter-spacing: .05em; }
      table { width: 100%; border-collapse: collapse; } .pt td { padding: .8mm 1.5mm; font-size: 9pt; } .pt td:nth-child(odd) { color: #333; width: 15%; }
      .pt { border-bottom: 1px solid #000; margin-bottom: 3mm; }
      h2 { font-size: 12pt; text-align: center; text-decoration: underline; margin: 4mm 0 3mm; } h2 .mod { font-weight: 400; font-size: 10pt; text-decoration: none; }
      .blk { margin: 0 0 3mm; font-size: 10pt; line-height: 1.45; } .blk b { display: block; text-transform: uppercase; font-size: 9pt; letter-spacing: .05em; margin-bottom: .8mm; }
      .imp { border-top: 1px solid #000; padding-top: 2mm; font-weight: 600; }
      .end { text-align: center; margin-top: 5mm; font-size: 9pt; } .sg { display: flex; justify-content: flex-end; margin-top: 16mm; font-size: 9.5pt; text-align: center; }
      .ft { margin-top: 5mm; border-top: 1px solid #000; padding-top: 1mm; font-size: 7.5pt; }`;
    return ['Radiology report ' + (s.accessionNo || ''), css, body];
  }
  const htmlDoc = (title, css, body) => `<!doctype html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>body { font: 10pt/1.35 Arial, sans-serif; color: #000; margin: 0; } ${css}</style></head><body>${body}</body></html>`;
  function printHtml(html) {
    const f = document.createElement('iframe');
    f.style.cssText = 'position:fixed;right:0;bottom:0;width:0;height:0;border:0';
    document.body.appendChild(f);
    f.contentDocument.open(); f.contentDocument.write(html); f.contentDocument.close();
    H.brand.afterImages(f.contentDocument, () => { try { f.contentWindow.focus(); f.contentWindow.print(); } catch { /* blocked */ } setTimeout(() => f.remove(), 1500); });
  }
  function printReport(s) {
    const builtIn = () => { const [t, css, body] = parts(s); printHtml(htmlDoc(t, css, body)); };
    return H.print ? H.print.run('RADREPORT', s, builtIn) : builtIn();
  }
  function reportDocument(s) {
    const [t, css, body] = parts(s);
    return htmlDoc(t, css + ' @media screen { html { background: #f3f4f6; } body { background: #fff; max-width: 182mm; margin: 10px auto; padding: 10mm 12mm; box-shadow: 0 1px 4px rgba(0,0,0,.18); } }', body);
  }
  H.rad = { STATUS, statusTag, ageSex, printReport, reportDocument };
})();
