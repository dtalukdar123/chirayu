/*
 * HRMS — Manpower Requisition Form (MRF, change 082): what the MRF screens share.
 *   H.mrf.detail(r)   the requisition as read-only blocks · H.mrf.tracker(r) the approval route of this round · H.mrf.history(r) earlier rounds
 *   H.mrf.print(r)    the paper form (a designed layout for HR_MRF when one is set; else the built-in form) · H.mrf.print(null) a blank form
 */
(function () {
  const H = window.HMIS;
  const { esc, api, ui } = H;

  const STATUS = { SAVED: ['Saved', 'gray'], PENDING: ['Waiting for approval', 'amber'], RETURNED: ['Returned for correction', 'purple'], APPROVED: ['Approved', 'green'],
    REJECTED: ['Rejected', 'red'], FILLED: ['Filled', 'teal'], WITHDRAWN: ['Withdrawn', 'gray'] };
  const STEP = { WAITING: ['Waiting', 'gray'], PENDING: ['Pending', 'amber'], APPROVED: ['Approved', 'green'], REJECTED: ['Rejected', 'red'], RETURNED: ['Returned', 'purple'], CANCELLED: ['Cancelled', 'gray'] };
  const TYPE = { REPLACEMENT: 'Replacement', NEW: 'New position', ADDITIONAL: 'Additional position' };
  const LEVEL = { SENIOR: 'Assistant Manager & above', JUNIOR: 'Below Assistant Manager' };
  const tag = (map, code) => { const x = map[code] || [code, 'gray']; return `<span class="hr-tag hr-${x[1]}">${esc(x[0])}</span>`; };
  const money = (n) => (n == null || n === '' ? '' : '₹' + Number(n).toLocaleString('en-IN', { maximumFractionDigits: 0 }));
  const ctc = (r) => (r.salaryFrom != null || r.salaryTo != null ? [money(r.salaryFrom), money(r.salaryTo)].filter(Boolean).join(' – ') + ' a year' : '');
  const post = (r) => r.positionTitle || r.designation || r.designationCode || '';
  const stage = (r) => (r.status === 'PENDING' ? 'Waiting for ' + (r.waitingFor || 'approver') : (STATUS[r.status] || [r.status])[0]);

  const CSS = `
    .hr-tag { display:inline-block; padding:1px 8px; border-radius:999px; font-size:var(--fs-xs); font-weight:600; white-space:nowrap }
    .hr-gray{background:#eef1f3;color:#45525b}.hr-blue{background:#e3eefb;color:#1f4e85}.hr-purple{background:#efe7fb;color:#553c9a}.hr-teal{background:#dff4f1;color:#0b5d63}
    .hr-amber{background:#fdf0d5;color:#8a5a00}.hr-green{background:#e2f5e8;color:#1c6b37}.hr-red{background:#fde7e5;color:#a12a1f}
    .mrf-kv { display:grid; grid-template-columns: 190px 1fr; gap:4px 14px; font-size:var(--fs-sm); margin:0 0 10px } .mrf-kv dt { color:var(--ink-2) } .mrf-kv dd { margin:0; white-space:pre-wrap }
    .mrf-h { font-weight:700; margin:14px 0 6px; font-size:var(--fs-sm); text-transform:uppercase; letter-spacing:.03em; color:var(--ink-2) }
    .mrf-blk { white-space:pre-wrap; font-size:var(--fs-sm); background:var(--surface-2, #f6f8f9); border-radius:8px; padding:8px 10px }
    .mrf-trk { display:flex; gap:6px; flex-wrap:wrap; align-items:stretch }
    .mrf-stp { border:1px solid var(--line); border-radius:10px; padding:7px 10px; min-width:150px; flex:1; font-size:var(--fs-sm) }
    .mrf-stp .n { font-size:var(--fs-xs); color:var(--ink-2) } .mrf-stp b { display:block; margin:1px 0 3px }
    .mrf-stp.PENDING { border-color:#e0a800; background:#fffaf0 } .mrf-stp.APPROVED { border-color:#9fd4b0 } .mrf-stp.REJECTED, .mrf-stp.RETURNED { border-color:#e9a39a }
    .mrf-stp .who { color:var(--ink-2); font-size:var(--fs-xs); margin-top:3px }
    .mrf-route .mrf-rs { display:flex; gap:8px; padding:6px 0; border-bottom:1px dotted var(--line); font-size:var(--fs-sm) }
    .mrf-route .dot { width:22px; height:22px; border-radius:50%; background:var(--primary); color:#fff; display:grid; place-items:center; font-size:var(--fs-xs); flex:none }
    .mrf-route .mrf-no { color:#a12a1f }
  `;
  if (!document.getElementById('mrf-css')) { const s = document.createElement('style'); s.id = 'mrf-css'; s.textContent = CSS; document.head.appendChild(s); }

  const kv = (rows) => `<dl class="mrf-kv">${rows.map(([k, v]) => `<dt>${esc(k)}</dt><dd>${v == null || String(v).trim() === '' ? '<span class="muted">—</span>' : esc(String(v))}</dd>`).join('')}</dl>`;
  const date = (d) => (d ? H.fmtDate(d) : '');

  function detail(r) {
    const repl = r.reason === 'REPLACEMENT';
    return `<div class="mrf-h">Requisition overview</div>` + kv([
      ['MRF number', r.reqNo], ['Type', TYPE[r.reason] || r.reason], ['Position asked for', post(r)], ['Designation', r.designation || r.designationCode], ['Department', r.department],
      ['Location of position', r.location], ['No. of vacancies', r.filled ? `${r.positions} (${r.filled} filled)` : r.positions], ['Date of requisition', date(r.requisitionDate)],
      ['Expected date of deployment', date(r.neededBy)], ['Age group', r.ageGroup], ['Experience in years', r.experience], ['Type of experience', r.experienceType],
      ['Educational qualification(s)', r.qualification], ['Position level', LEVEL[r.positionLevel] || ''], ['Medical position', r.isMedical == null ? '' : r.isMedical ? 'Yes' : 'No'],
      ['Staff category', r.staffCategoryCode ? H.lookupName('STAFF_CAT', r.staffCategoryCode) : ''], ['Employment type', r.employmentTypeCode ? H.lookupName('EMP_TYPE', r.employmentTypeCode) : ''],
      ['Budgeted CTC', ctc(r)], ['Raised by', `${r.raisedByName || r.raisedBy} · ${H.fmtDateTime(r.raisedAt)}`]])
      + (repl ? `<div class="mrf-h">Employee on exit</div>` + kv([['Name', r.replacesName], ['Designation & department', r.exitDesignation], ['Employee ID', r.exitEmpCode],
        ['Reason for leaving', r.exitReason], ['Last working day', date(r.exitLastDay)], ['Last drawn CTC / salary', r.exitCtc]])
        : `<div class="mrf-h">Organisation / reporting structure</div><div class="mrf-blk">${esc(r.orgStructure || '—')}</div>
           <div class="mrf-h">Detailed job description</div><div class="mrf-blk">${esc(r.jobDescription || '—')}</div>
           <div class="mrf-h">Justification</div><div class="mrf-blk">${esc(r.justification || '—')}</div>`)
      + (repl && r.justification ? `<div class="mrf-h">Remarks</div><div class="mrf-blk">${esc(r.justification)}</div>` : '')
      + (r.hrNote ? `<div class="mrf-h">Note</div><div class="mrf-blk">${esc(r.hrNote)}</div>` : '');
  }
  function tracker(r) {
    if (r.status === 'SAVED') return '<p class="help">Saved — not sent for online approval. Print it for signatures, or send it for online approval.</p>';
    const ch = r.chain || [];
    if (!ch.length) return '<p class="help">No approval steps recorded.</p>';
    return `${r.ruleName ? `<p class="help" style="margin:0 0 6px">Route: ${esc(r.ruleName)}${r.cycle > 1 ? ` · round ${r.cycle}` : ''}</p>` : ''}<div class="mrf-trk">${ch.map((c) => `
      <div class="mrf-stp ${c.status}"><div class="n">Step ${c.step}</div><b>${esc(c.name)}</b>${tag(STEP, c.status)}
        ${c.actedByName ? `<div class="who">${esc(c.actedByName)} · ${esc(H.fmtDateTime(c.actedAt))}</div>` : c.status === 'PENDING' || c.status === 'WAITING' ? `<div class="who">${esc(c.approvers || 'no approver set')}</div>` : ''}
        ${c.remarks ? `<div class="who" style="color:var(--ink)">“${esc(c.remarks)}”</div>` : ''}</div>`).join('')}</div>`;
  }
  function history(r) {
    const h = r.history || [];
    if (!h.length) return '';
    return `<div class="mrf-h">Earlier rounds (before correction)</div><div class="mrf-blk" style="white-space:normal">${h.map((x) =>
      `<div>Round ${x.cycle} · ${esc(x.name)} · ${tag(STEP, x.status)} ${esc(x.actedByName || '')} ${x.actedAt ? esc(H.fmtDateTime(x.actedAt)) : ''}${x.remarks ? ` — “${esc(x.remarks)}”` : ''}</div>`).join('')}</div>`;
  }
  /** The approval route preview while the form is filled in. */
  function routeHtml(route) {
    if (!route) return '<p class="help">Choose the type, department, level and medical position to see who will approve.</p>';
    if (!route.items || !route.items.length) return `<p class="help mrf-route"><span class="mrf-no">${esc(route.note || 'No approval route found.')}</span></p>`;
    const steps = {};
    route.items.forEach((i) => { (steps[i.step] = steps[i.step] || []).push(i); });
    return `<div class="mrf-route"><p class="help" style="margin:0 0 4px">${esc(route.rule)}</p>${Object.keys(steps).map((k) => `<div class="mrf-rs"><div class="dot">${k}</div><div>
      ${steps[k].length > 1 ? '<div class="help" style="margin:0">all of these</div>' : ''}${steps[k].map((i) => `<div><b>${esc(i.name)}</b><br>${i.approvers.length ? esc(i.approvers.join(', ')) : '<span class="mrf-no">no approver set yet</span>'}</div>`).join('')}</div></div>`).join('')}</div>`;
  }

  /** Fields for a designed layout (Studio › Report layout designer, document HR_MRF). */
  function data(r) {
    const org = (H.brand && H.brand.unit && H.brand.unit()) || {};
    const by = (code) => ((r.chain || []).find((c) => c.code === code && c.status === 'APPROVED') || {});
    return {
      hospital: org.name || H.config.hospitalName || '', mrfNo: r.reqNo || '', status: (STATUS[r.status] || [r.status || ''])[0], type: TYPE[r.reason] || '', position: post(r),
      department: r.department || '', location: r.location || '', vacancies: r.positions == null ? '' : String(r.positions), requisitionDate: date(r.requisitionDate), expectedDate: date(r.neededBy),
      ageGroup: r.ageGroup || '', experience: r.experience || '', experienceType: r.experienceType || '', qualification: r.qualification || '', level: LEVEL[r.positionLevel] || '',
      medical: r.isMedical == null ? '' : r.isMedical ? 'Yes' : 'No', ctc: ctc(r), exitName: r.replacesName || '', exitDesignation: r.exitDesignation || '', exitEmpCode: r.exitEmpCode || '',
      exitReason: r.exitReason || '', exitLastDay: date(r.exitLastDay), exitCtc: r.exitCtc || '', orgStructure: r.orgStructure || '', jobDescription: r.jobDescription || '',
      justification: r.justification || '', raisedBy: r.raisedByName || r.raisedBy || '', raisedOn: date(r.raisedAt),
      hodApproval: by('HOD').actedByName || '', medAdminApproval: by('MEDADMIN').actedByName || '', hrApproval: by('HEADHR').actedByName || '', ceoApproval: by('CEO').actedByName || '', romcomApproval: by('ROMCOM').actedByName || ''
    };
  }

  /** The paper Manpower Requisition Form: filled in, or blank (r = null). Online approvals print in the signature block. */
  function print(r) {
    const blank = !r; r = r || {};
    const builtIn = () => {
      const d = data(r), v = (k) => (blank ? '' : esc(d[k] || ''));
      const tick = (on) => `<span class="cb">${on && !blank ? '✔' : ''}</span>`;
      const repl = r.reason === 'REPLACEMENT';
      const rows = (list) => `<table class="t">${list.map(([k, id]) => `<tr><td class="k">${k}</td><td>${v(id)}</td></tr>`).join('')}</table>`;
      const online = !blank && (r.chain || []).length;
      const signers = online ? (r.chain || []).map((c) => [c.name, c.status === 'APPROVED' ? (c.actedByName || '') : '', c.remarks || '', c.status === 'APPROVED' ? 'Approved online' : (STEP[c.status] || [c.status])[0], c.actedAt ? H.fmtDate(c.actedAt) : ''])
        : [['Head of Department (HOD)', '', '', '', ''], ['Medical Superintendent' + (blank || r.isMedical ? '' : ' (not applicable)'), '', '', '', ''], ['HEAD – HR', '', '', '', ''], ['CEO / ROMCOM', '', '', '', '']];
      const html = `<!doctype html><html><head><meta charset="utf-8"><title>${esc(r.reqNo || 'Manpower Requisition Form')}</title><style>
        @page{size:A4;margin:12mm 13mm}body{font:10pt/1.4 Arial,Helvetica,sans-serif;color:#111;margin:0}
        .ph{display:flex;justify-content:space-between;align-items:flex-start;border-bottom:2px solid #111;padding-bottom:6px}.ph b{font-size:12pt}.ref{text-align:right}
        h2{text-align:center;font-size:13pt;margin:10px 0 8px;letter-spacing:.04em}.types{margin:0 0 6px}.cb{display:inline-block;width:12px;height:12px;border:1px solid #111;text-align:center;line-height:12px;font-size:9pt;margin-right:3px;vertical-align:-2px}
        .psec{font-weight:700;margin:9px 0 3px}table.t{width:100%;border-collapse:collapse}table.t td{border:1px solid #555;padding:4px 6px;vertical-align:top}td.k{width:36%;background:#f2f2f2}
        .box{border:1px solid #555;min-height:46px;padding:5px 6px;white-space:pre-wrap}.box.tall{min-height:110px}
        table.sig{width:100%;border-collapse:collapse;margin-top:4px}table.sig th,table.sig td{border:1px solid #555;padding:6px;text-align:left;vertical-align:top}table.sig td{height:30px}
        .hruse{margin-top:8px;font-size:9pt}.note{margin-top:8px;font-size:8.5pt;color:#333}.keep{page-break-inside:avoid}</style></head><body>
        <div class="ph"><div>${H.brand && H.brand.logo && H.brand.logo() ? `<img src="${esc(H.brand.logo())}" style="height:40px;vertical-align:middle;margin-right:8px">` : ''}<b>${esc(d.hospital)}</b><br><span>Human Resources Department</span></div>
          <div class="ref">MRF No.: ${blank || !r.reqNo ? '____________' : `<b>${esc(r.reqNo)}</b>`}<br>Date: ${v('requisitionDate') || '____________'}${!blank && r.status ? `<br>Status: ${esc(d.status)}` : ''}</div></div>
        <h2>MANPOWER REQUISITION FORM</h2>
        <div class="types">Type of requisition: ${tick(r.reason === 'REPLACEMENT')} Replacement &nbsp; ${tick(r.reason === 'NEW')} New position &nbsp; ${tick(r.reason === 'ADDITIONAL')} Additional position<br>
          Position level: ${tick(r.positionLevel === 'SENIOR')} Assistant Manager &amp; above &nbsp; ${tick(r.positionLevel === 'JUNIOR')} Below Assistant Manager &nbsp;&nbsp; Medical position: ${tick(r.isMedical === true)} Yes ${tick(r.isMedical === false)} No</div>
        <div class="psec">Requisition Overview:</div>
        ${rows([['Position asked for', 'position'], ['Department', 'department'], ['Location of Position', 'location'], ['No. of Vacancies', 'vacancies'], ['Date of Requisition', 'requisitionDate'],
          ['Expected Date of deployment', 'expectedDate'], ['Age Group', 'ageGroup'], ['Experience in Years', 'experience'], ['Type of Experience', 'experienceType'], ['Educational Qualification(s)', 'qualification'], ['Budgeted CTC', 'ctc']])}
        ${blank || repl ? `<div class="psec">Details of Employee on Exit: (applicable only if manpower requisition is for replacement)</div>
          ${rows([['Name', 'exitName'], ['Designation &amp; Department', 'exitDesignation'], ['Employee ID', 'exitEmpCode'], ['Reason for leaving', 'exitReason'], ['Last working day', 'exitLastDay'], ['Last drawn CTC / Salary', 'exitCtc']])}` : ''}
        ${blank || !repl ? `<div class="psec">Organization / Reporting Structure (For new / additional positions)</div><div class="box">${v('orgStructure')}</div>
          <div class="psec">Detailed Job Description: (For new / additional positions)</div><div class="box tall">${v('jobDescription')}</div>
          <div class="psec">Justification for new / additional position</div><div class="box">${v('justification')}</div>` : ''}
        <div class="keep"><div class="psec">Approvals ${online ? '(online)' : '(sign with date)'}</div>
          <table class="sig"><tr><th style="width:30%">Authority</th><th>Name</th><th style="width:20%">Remarks</th><th style="width:17%">${online ? 'Status' : 'Signature'}</th><th style="width:12%">Date</th></tr>
            <tr><td><b>Requested by</b></td><td>${blank ? '' : esc(d.raisedBy)}</td><td></td><td></td><td>${blank ? '' : esc(d.raisedOn)}</td></tr>
            ${signers.map((s) => `<tr><td><b>${esc(s[0])}</b></td><td>${esc(s[1])}</td><td>${esc(s[2])}</td><td>${esc(s[3])}</td><td>${esc(s[4])}</td></tr>`).join('')}</table>
          <div class="hruse"><b>For HR use:</b> Received on ________________ &nbsp; Remarks ____________________________ &nbsp; Received by ____________________</div></div>
        <div class="note">Note: 1. For replacements – approval from the CEO / HOD / Medical Superintendent / HEAD-HR. 2. For new / additional positions of Assistant Manager &amp; above – approvals from Medical Superintendent (for medical positions), HEAD-HR and approval of CEO / ROMCOM.</div>
        <script>window.onload=function(){setTimeout(function(){window.print()},200)}<\/script></body></html>`;
      const w = window.open('', '_blank'); if (!w) { ui.toast('Allow pop-ups to print', 'error'); return; }
      w.document.write(html); w.document.close();
    };
    if (!blank && H.print && H.print.run && H.print.DOCS && H.print.DOCS.HR_MRF) return H.print.run('HR_MRF', r, builtIn);
    return builtIn();
  }

  /** Look up a requisition (with its route and what I may do). */
  const one = (id) => api.get('/api/hr/hiring/requisition?id=' + id);

  H.mrf = { STATUS, STEP, TYPE, LEVEL, tag, money, ctc, post, stage, detail, tracker, history, routeHtml, data, print, one };
})();
