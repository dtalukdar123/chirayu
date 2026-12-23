/*
 * HRMS hiring (change 081): what the hiring screens share — stage names, lists, and the candidate window
 * (details, CV, interviews HOD → HR → CEO, offer and letter of intent, documents, joining, history).
 */
(function () {
  const H = window.HMIS;
  const { $, $$, esc, api, ui } = H;

  const STAGES = {
    APPLIED: ['Applied', 'gray'], SHORTLISTED: ['Shortlisted', 'blue'], TO_INTERVIEW: ['To be interviewed', 'blue'], INTERVIEW: ['Interview', 'purple'], SELECTED: ['Selected', 'teal'],
    OFFERED: ['LOI issued', 'amber'], ACCEPTED: ['Offer accepted', 'green'], JOINED: ['Joined', 'green'], ON_HOLD: ['On hold', 'amber'],
    REJECTED: ['Not selected', 'red'], DECLINED: ['Offer declined', 'red'], WITHDRAWN: ['Withdrawn', 'gray'], DATABANK: ['Databank', 'gray']
  };
  const REQ = { SAVED: ['Saved', 'gray'], PENDING: ['Waiting for approval', 'amber'], RETURNED: ['Returned for correction', 'purple'], APPROVED: ['Approved', 'green'], REJECTED: ['Rejected', 'red'], FILLED: ['Filled', 'teal'], WITHDRAWN: ['Withdrawn', 'gray'] };
  const SOURCES = { ONLINE: 'Careers page', WALKIN: 'Walk-in', REFERRAL: 'Referral', CONSULTANT: 'Consultant', CAMPUS: 'Campus', OTHER: 'Other' };
  const ROUNDS = { HOD: 'HOD', HR: 'HR', CEO: 'CEO' };
  const RESULT = { PENDING: ['Waiting', 'amber'], PASS: ['Passed', 'green'], FAIL: ['Not suitable', 'red'], HOLD: ['On hold', 'amber'], NO_SHOW: ['Did not come / cancelled', 'gray'] };
  const SCORES = ['Knowledge', 'Skills', 'Communication', 'Attitude', 'Experience fit'];
  const tag = (map, code) => { const x = map[code] || [code, 'gray']; return `<span class="hr-tag hr-${x[1]}">${esc(x[0])}</span>`; };
  const money = (n) => (n == null ? '' : '₹' + Number(n).toLocaleString('en-IN', { maximumFractionDigits: 0 }));
  const L = () => window.HMIS_LOOKUPS.lookups;
  const name = (t, c) => (c ? H.lookupName(t, c) : '');
  const can = (p) => H.auth.can(p);
  const isHr = () => can('hr.hiring.manage');
  const isApprover = () => can('hr.hiring.approve');
  const localIso = (d) => new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString();

  const CSS = `
    .hr-tag { display:inline-block; padding:1px 8px; border-radius:999px; font-size:var(--fs-xs); font-weight:600; white-space:nowrap }
    .hr-gray{background:#eef1f3;color:#45525b}.hr-blue{background:#e3eefb;color:#1f4e85}.hr-purple{background:#efe7fb;color:#553c9a}.hr-teal{background:#dff4f1;color:#0b5d63}
    .hr-amber{background:#fdf0d5;color:#8a5a00}.hr-green{background:#e2f5e8;color:#1c6b37}.hr-red{background:#fde7e5;color:#a12a1f}
    .hr-kv { display:grid; grid-template-columns: 150px 1fr; gap:3px 12px; font-size:var(--fs-sm) } .hr-kv dt { color:var(--ink-2) } .hr-kv dd { margin:0 }
    .hr-tabs { display:flex; gap:2px; border-bottom:1px solid var(--line); margin:-4px 0 10px; flex-wrap:wrap }
    .hr-tabs button { border:0; background:none; padding:8px 12px; font:inherit; cursor:pointer; border-bottom:2px solid transparent; color:var(--ink-2) }
    .hr-tabs button.on { border-bottom-color: var(--primary); color: var(--ink); font-weight:600 }
    .hr-acts { display:flex; gap:6px; flex-wrap:wrap; margin-top:10px }
    .hr-iv { border:1px solid var(--line); border-radius:10px; padding:8px 12px; margin-bottom:8px }
    .hr-iv h4 { margin:0 0 4px; display:flex; gap:8px; align-items:center; font-size:var(--fs-sm) }
    .hr-doc { display:grid; grid-template-columns: 1fr auto; gap:6px; padding:6px 0; border-bottom:1px solid var(--line); font-size:var(--fs-sm); align-items:center }
    .hr-log { font-size:var(--fs-sm) } .hr-log div { padding:4px 0; border-bottom:1px dotted var(--line) } .hr-log span { color:var(--ink-2) }
    .hr-stars { color:#c58a00; letter-spacing:1px }
    .hr-scores { display:grid; grid-template-columns: 140px repeat(5, 34px); gap:4px; align-items:center; font-size:var(--fs-sm) }
    .hr-scores label { display:flex; justify-content:center } .hr-scores .h { font-size:var(--fs-xs); color:var(--ink-2); text-align:center }`;
  if (!document.getElementById('hr-css')) { const s = document.createElement('style'); s.id = 'hr-css'; s.textContent = CSS; document.head.appendChild(s); }

  let refs = null;
  /** Lists the hiring screens need: lookups and departments. */
  async function loadRefs() {
    if (refs) return refs;
    const [l, deps] = await Promise.all([api.get('/api/lookups'), api.get('/api/departments').catch(() => [])]);
    Object.keys(l).forEach((t) => { window.HMIS_LOOKUPS.lookups[t] = l[t]; });
    refs = { deps: deps.filter((d) => d.active !== false) };
    return refs;
  }
  const opts = (items, cur, valueKey = 'code', labelKey = 'name', blank = 'Choose…') =>
    (blank != null ? `<option value="">${esc(blank)}</option>` : '') + items.map((x) => `<option value="${esc(x[valueKey])}" ${String(x[valueKey]) === String(cur ?? '') ? 'selected' : ''}>${esc(x[labelKey])}</option>`).join('');
  const readFile = (f) => new Promise((res, rej) => { const r = new FileReader(); r.onload = () => res(r.result); r.onerror = rej; r.readAsDataURL(f); });
  const ACCEPT = '.pdf,.doc,.docx,.jpg,.jpeg,.png,application/pdf,image/jpeg,image/png';
  const stars = (n) => (n ? `<span class="hr-stars" title="${n} of 5">${'★'.repeat(n)}${'☆'.repeat(5 - n)}</span>` : '');

  /** Opens a file the server sends (CV, document) in a new tab, with the sign-in token. */
  async function openFile(url) {
    const w = window.open('', '_blank');
    try {
      const s = H.auth.session();
      const r = await fetch(H.config.apiBase.replace(/\/$/, '') + url, { headers: s && s.token ? { Authorization: 'Bearer ' + s.token } : {} });
      if (!r.ok) throw new Error((await r.json().catch(() => ({}))).title || 'The file could not be opened');
      const blob = await r.blob();
      const u = URL.createObjectURL(blob);
      if (w) w.location = u; else window.open(u, '_blank');
      setTimeout(() => URL.revokeObjectURL(u), 120000);
    } catch (e) { if (w) w.close(); ui.toast(e.message, 'error'); }
  }

  // ------------------------------------------------------------------ the candidate window
  /** Opens one application. onChange() runs after anything is saved. */
  async function openApplication(id, onChange) {
    await loadRefs();
    let a;
    try { a = await api.get('/api/hr/hiring/application?id=' + id); } catch (e) { ui.toast(e.message, 'error'); return; }
    let tab = 'details';
    const body = document.createElement('div');
    const dlg = ui.dialog({ title: `${a.row.name} · ${a.row.appNo}`, body, wide: true });
    const changed = () => { if (onChange) onChange(); };
    const save = async (fn, ok) => {
      try { a = await fn(); if (ok) ui.toast(ok); changed(); draw(); return true; }
      catch (e) { ui.toast(e.message, 'error'); return false; }
    };
    function draw() {
      const r = a.row, st = r.stage;
      const tabs = [['details', 'Details'], ['interviews', `Interviews (${a.interviews.length})`], ['offer', 'Offer and LOI'], ['docs', `Documents (${a.docs.length})`], ['log', 'History']];
      body.innerHTML = `
        <div style="display:flex;gap:10px;align-items:center;margin-bottom:8px;flex-wrap:wrap">${tag(STAGES, st)} ${stars(r.rating)}
          <span class="help">${esc(r.openingTitle)} · ${esc(r.department)} · ${esc(SOURCES[r.source] || r.source)} · applied ${esc(H.fmtDate(r.createdAt))}</span>
          ${a.employeeCode ? `<span class="hr-tag hr-green">Employee ${esc(a.employeeCode)}</span>` : ''}</div>
        <div class="hr-tabs">${tabs.map(([k, l]) => `<button type="button" data-tab="${k}" class="${tab === k ? 'on' : ''}">${esc(l)}</button>`).join('')}</div>
        <div id="hr-pane"></div>`;
      $$('[data-tab]', body).forEach((b) => b.addEventListener('click', () => { tab = b.dataset.tab; draw(); }));
      const pane = $('#hr-pane', body);
      ({ details, interviews, offer, docs, log })[tab](pane);
    }

    function details(p) {
      const r = a.row;
      p.innerHTML = `<dl class="hr-kv">
          <dt>Mobile</dt><dd>${esc(r.mobile)}</dd><dt>Email</dt><dd>${esc(r.email || '—')}</dd>
          <dt>Gender, date of birth</dt><dd>${esc([name('GENDER', r.gender), a.dob ? H.fmtDate(a.dob) + (H.ageFrom(a.dob) ? ` (${H.ageFrom(a.dob).text})` : '') : ''].filter(Boolean).join(' · ') || '—')}</dd>
          <dt>City</dt><dd>${esc(r.city || '—')}</dd><dt>Qualification</dt><dd>${esc(r.qualification || '—')}</dd>
          <dt>Experience</dt><dd>${r.experienceYears != null ? esc(r.experienceYears + ' years') : '—'}${a.currentEmployer ? ' · now at ' + esc(a.currentEmployer) : ''}</dd>
          <dt>Salary</dt><dd>${a.currentCtc ? 'now ' + money(a.currentCtc) + ' a year · ' : ''}${r.expectedCtc ? 'expects ' + money(r.expectedCtc) + ' a year' : '—'}</dd>
          <dt>Notice period</dt><dd>${a.noticeDays != null ? esc(a.noticeDays + ' days') : '—'}</dd>
          ${a.referredBy ? `<dt>Referred by</dt><dd>${esc(a.referredBy)}</dd>` : ''}
          <dt>Screening note</dt><dd>${esc(a.screenNote || '—')}</dd></dl>
        <div class="hr-acts">
          ${r.hasResume ? '<button type="button" class="btn" id="cv">Open the CV</button>' : '<span class="help">No CV attached.</span>'}
          <span style="flex:1"></span>
          ${isHr() && ['APPLIED', 'ON_HOLD', 'DATABANK'].includes(r.stage) ? '<button type="button" class="btn btn-primary" data-st="SHORTLISTED">Shortlist</button>' : ''}
          ${isHr() && ['APPLIED', 'SHORTLISTED', 'ON_HOLD'].includes(r.stage) ? '<button type="button" class="btn" data-st="TO_INTERVIEW">To be interviewed</button>' : ''}
          ${can('hr.hiring.review') || can('hr.hiring.reviewall') || isHr() ? `<a class="btn" href="${document.body.dataset.root || ''}hr/review-one.html?id=${r.id}">Full file &amp; review</a>` : ''}
          ${isHr() && ['APPLIED', 'SHORTLISTED', 'TO_INTERVIEW', 'INTERVIEW'].includes(r.stage) ? '<button type="button" class="btn" data-st="ON_HOLD">Put on hold</button>' : ''}
          ${isHr() && ['SHORTLISTED', 'TO_INTERVIEW', 'ON_HOLD', 'DATABANK'].includes(r.stage) ? '<button type="button" class="btn" data-st="APPLIED">Back to applied</button>' : ''}
          ${isHr() && !['JOINED', 'REJECTED', 'WITHDRAWN', 'DECLINED'].includes(r.stage) ? '<button type="button" class="btn" data-st="REJECTED">Not selected</button><button type="button" class="btn" data-st="WITHDRAWN">Withdrew</button>' : ''}
          ${isHr() ? '<button type="button" class="btn" data-st="RATE">Rate / note</button>' : ''}
        </div>`;
      const cv = $('#cv', p); if (cv) cv.addEventListener('click', () => openFile(`/api/hr/hiring/resume?id=${a.row.id}&view=true`));
      $$('[data-st]', p).forEach((b) => b.addEventListener('click', () => stageDialog(b.dataset.st)));
    }
    function stageDialog(st) {
      const rate = st === 'RATE';
      const need = ['REJECTED', 'WITHDRAWN', 'ON_HOLD'].includes(st);
      const f = document.createElement('div');
      f.innerHTML = `${rate || st === 'SHORTLISTED' ? `<div class="field"><label>Rating</label><div class="seg">${[1, 2, 3, 4, 5].map((n) => `<label><input type="radio" name="rt" value="${n}" ${a.row.rating === n ? 'checked' : ''}><span>${n}</span></label>`).join('')}</div></div>` : ''}
        <div class="field"><label for="st-note">${need ? 'Reason' : 'Note (optional)'}</label><textarea id="st-note" rows="3" maxlength="1000"></textarea></div>`;
      const d = ui.dialog({ title: rate ? 'Rate and note' : STAGES[st][0], body: f, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Save', value: 'ok', primary: true }] });
      d.beforeClose = (v) => {
        if (v !== 'ok') return true;
        const rt = $('input[name="rt"]:checked', f);
        return save(() => api.post(`/api/hr/hiring/stage?id=${a.row.id}`, { stage: rate ? a.row.stage : st, note: $('#st-note', f).value.trim() || null, rating: rt ? Number(rt.value) : null }), 'Saved');
      };
    }

    function interviews(p) {
      const done = (rd) => a.interviews.some((i) => i.round === rd && i.result === 'PASS');
      const waiting = (rd) => a.interviews.some((i) => i.round === rd && i.result === 'PENDING');
      const nextRound = ['HOD', 'HR', 'CEO'].find((rd, i) => !done(rd) && !waiting(rd) && (i === 0 || done(['HOD', 'HR', 'CEO'][i - 1])));
      const open = ['APPLIED', 'SHORTLISTED', 'TO_INTERVIEW', 'INTERVIEW', 'ON_HOLD'].includes(a.row.stage);
      p.innerHTML = `<p class="help" style="margin-top:0">Rounds go HOD → HR → CEO. Passing the CEO round selects the candidate.</p>
        ${a.interviews.map((i) => {
          let sc = {}; try { sc = i.scores ? JSON.parse(i.scores) : {}; } catch (e) { sc = {}; }
          return `<div class="hr-iv"><h4>${esc(ROUNDS[i.round])} round ${tag(RESULT, i.result)} <span class="help" style="font-weight:400">${esc(H.fmtDateTime(i.scheduledAt))} · ${esc({ IN_PERSON: 'In person', VIDEO: 'Video', PHONE: 'Phone' }[i.mode])}${i.place ? ' · ' + esc(i.place) : ''} · ${esc(i.interviewerName || '')}</span></h4>
            ${Object.keys(sc).length ? `<div class="help">${Object.entries(sc).map(([k, v]) => `${esc(k)} ${v}/5`).join(' · ')}</div>` : ''}
            ${i.remarks ? `<div>${esc(i.remarks)}</div>` : ''}${i.doneBy ? `<div class="help">Recorded by ${esc(i.doneBy)}, ${esc(H.fmtDateTime(i.doneAt))}</div>` : ''}
            ${i.result === 'PENDING' && (isHr() || i.interviewerUser === H.auth.session().user.username || (i.round === 'CEO' && isApprover())) ? `<div class="hr-acts"><button type="button" class="btn btn-primary btn-sm" data-rec="${i.id}">Record the result</button></div>` : ''}</div>`;
        }).join('') || '<p class="help">No interview yet.</p>'}
        ${isHr() && open && nextRound ? `<div class="hr-acts"><button type="button" class="btn btn-primary" id="sched">Schedule the ${nextRound} interview</button></div>` : ''}`;
      const s = $('#sched', p); if (s) s.addEventListener('click', () => scheduleDialog(nextRound));
      $$('[data-rec]', p).forEach((b) => b.addEventListener('click', () => resultDialog(Number(b.dataset.rec), save)));
    }
    function scheduleDialog(round) {
      const f = document.createElement('div');
      const t = new Date(); t.setDate(t.getDate() + 1); t.setHours(11, 0, 0, 0);
      f.innerHTML = `<div style="display:grid;grid-template-columns:1fr 1fr;gap:10px">
        <div class="field"><label for="iv-at">Date and time</label><input type="datetime-local" id="iv-at" value="${localIso(t).slice(0, 16)}"></div>
        <div class="field"><label for="iv-mode">How</label><select id="iv-mode"><option value="IN_PERSON">In person</option><option value="VIDEO">Video call</option><option value="PHONE">Phone</option></select></div>
        <div class="field" style="grid-column:1/-1"><label for="iv-place">Where, or the video link</label><input id="iv-place" maxlength="200" placeholder="e.g. HR office, ground floor"></div>
        <div class="field"><label for="iv-q">Interviewer (an HMIS user)</label><input id="iv-q" list="iv-users" autocomplete="off" placeholder="Type a name"><datalist id="iv-users"></datalist>
          <span class="help">They see it in My interviews and record the result there.</span></div>
        <div class="field"><label for="iv-name">or the name, if not an HMIS user</label><input id="iv-name" maxlength="120"></div></div>`;
      let users = [];
      const look = H.debounce(async () => {
        try { users = await api.get('/api/hr/hiring/users?q=' + encodeURIComponent($('#iv-q', f).value.replace(/\s+\(.+\)$/, ''))); } catch (e) { users = []; }
        $('#iv-users', f).innerHTML = users.map((u) => `<option value="${esc(u.name)} (${esc(u.username)})"></option>`).join('');
      }, 250);
      $('#iv-q', f).addEventListener('input', look); look();
      const d = ui.dialog({ title: `Schedule the ${round} interview`, body: f, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Schedule', value: 'ok', primary: true }] });
      d.beforeClose = (v) => {
        if (v !== 'ok') return true;
        const m = $('#iv-q', f).value.match(/\(([^()]+)\)\s*$/);
        return save(() => api.post('/api/hr/hiring/interviews', { applicationId: a.row.id, round, at: $('#iv-at', f).value, mode: $('#iv-mode', f).value, place: $('#iv-place', f).value.trim() || null,
          interviewerUser: m ? m[1] : null, interviewerName: $('#iv-name', f).value.trim() || null }), 'Interview scheduled');
      };
    }

    function offer(p) {
      const r = a.row;
      const mayOffer = isHr() && ['SELECTED', 'OFFERED'].includes(r.stage);
      p.innerHTML = a.loiNo ? `<dl class="hr-kv">
          <dt>Letter of intent</dt><dd><b>${esc(a.loiNo)}</b> · ${esc(H.fmtDateTime(a.loiAt))}</dd>
          <dt>Post</dt><dd>${esc(name('DESIGNATION', a.offerDesignationCode))} · ${esc((refs.deps.find((x) => x.id === a.offerDepartmentId) || {}).name || '')}</dd>
          <dt>CTC</dt><dd>${money(a.offerCtc)} a year (${money(Math.round(a.offerCtc / 12))} a month)</dd>
          <dt>Joining date</dt><dd>${esc(H.fmtDate(r.offerJoiningDate))}</dd>
          <dt>Reports to</dt><dd>${esc(a.reportsToName || '—')}</dd>
          ${a.offerNote ? `<dt>Terms</dt><dd style="white-space:pre-wrap">${esc(a.offerNote)}</dd>` : ''}
          <dt>Candidate's answer</dt><dd>${a.response ? tag({ ACCEPTED: ['Accepted', 'green'], DECLINED: ['Declined', 'red'] }, a.response) + ' ' + esc(H.fmtDateTime(a.respondedAt)) + (a.responseNote ? ' · ' + esc(a.responseNote) : '') : '<span class="hr-tag hr-amber">Waiting</span>'}</dd></dl>
        <div class="field" style="margin-top:10px"><label>The candidate's own page (to read the LOI, accept it, and send documents)</label>
          <div style="display:flex;gap:6px"><input readonly id="plink" value="${esc(portalLink(a))}" style="flex:1"><button type="button" class="btn" id="copy">Copy</button>
          <a class="btn" target="_blank" rel="noopener" href="https://wa.me/91${esc(r.mobile)}?text=${encodeURIComponent(`Dear ${r.name}, your letter of intent ${a.loiNo} from ${H.config.hospitalName || ''} is ready. Please read it, accept it and upload your joining documents here: ${portalLink(a)}`)}">WhatsApp</a></div>
          <span class="help">Anyone with this link sees this offer: send it only to the candidate.</span></div>
        <div class="hr-acts"><button type="button" class="btn" id="print">Print the LOI</button>
          ${mayOffer ? '<button type="button" class="btn" id="revise">Change the offer</button>' : ''}
          ${isHr() && r.stage === 'OFFERED' ? '<button type="button" class="btn btn-primary" data-ans="1">Candidate accepted</button><button type="button" class="btn" data-ans="0">Candidate declined</button>' : ''}
          ${isHr() && r.stage === 'ACCEPTED' ? '<button type="button" class="btn btn-primary" id="join">Mark as joined</button>' : ''}</div>`
        : mayOffer ? `<p>${esc(r.name)} is selected. Issue the letter of intent with the offer.</p><div class="hr-acts"><button type="button" class="btn btn-primary" id="revise">Issue the letter of intent</button></div>`
        : `<p class="help">The letter of intent is issued once the candidate is selected (after the CEO round).</p>`;
      const c = $('#copy', p); if (c) c.addEventListener('click', () => { navigator.clipboard.writeText($('#plink', p).value).then(() => ui.toast('Link copied'), () => { $('#plink', p).select(); }); });
      const rv = $('#revise', p); if (rv) rv.addEventListener('click', offerDialog);
      const pr = $('#print', p); if (pr) pr.addEventListener('click', () => printLoi(a));
      $$('[data-ans]', p).forEach((b) => b.addEventListener('click', () => answerDialog(b.dataset.ans === '1')));
      const j = $('#join', p); if (j) j.addEventListener('click', joinDialog);
    }
    async function offerDialog() {
      const f = document.createElement('div');
      let emps = [];
      try { emps = await api.get('/api/employees?limit=500'); } catch (e) { emps = []; }
      const t = new Date(); t.setDate(t.getDate() + 15);
      f.innerHTML = `<div style="display:grid;grid-template-columns:1fr 1fr;gap:10px">
        <div class="field"><label for="of-ctc">CTC, rupees a year</label><input id="of-ctc" type="number" min="1" step="1000" value="${a.offerCtc || a.row.expectedCtc || ''}"></div>
        <div class="field"><label for="of-join">Joining date</label><input id="of-join" type="date" value="${a.row.offerJoiningDate || localIso(t).slice(0, 10)}"></div>
        <div class="field"><label for="of-dep">Department</label><select id="of-dep">${opts(refs.deps, a.offerDepartmentId || a.openingDepartmentId, 'id')}</select></div>
        <div class="field"><label for="of-des">Designation</label><select id="of-des">${opts(L().DESIGNATION || [], a.offerDesignationCode || a.openingDesignationCode)}</select></div>
        <div class="field" style="grid-column:1/-1"><label for="of-rt">Reports to</label><select id="of-rt">${opts(emps, a.reportsToId, 'id', 'name', 'Choose later')}</select></div>
        <div class="field" style="grid-column:1/-1"><label for="of-note">Terms (shown on the letter)</label><textarea id="of-note" rows="5" maxlength="2000" placeholder="e.g. Probation of six months. Duty hours as per the roster. The appointment letter follows on joining.">${esc(a.offerNote || '')}</textarea></div></div>`;
      const d = ui.dialog({ title: a.loiNo ? 'Change the offer' : 'Issue the letter of intent', body: f, wide: true, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: a.loiNo ? 'Save the new LOI' : 'Issue the LOI', value: 'ok', primary: true }] });
      d.beforeClose = (v) => {
        if (v !== 'ok') return true;
        return save(() => api.post(`/api/hr/hiring/offer?id=${a.row.id}`, { ctc: Number($('#of-ctc', f).value) || null, joiningDate: $('#of-join', f).value || null,
          departmentId: Number($('#of-dep', f).value) || null, designationCode: $('#of-des', f).value || null, reportsToId: Number($('#of-rt', f).value) || null, note: $('#of-note', f).value.trim() || null }),
          a.loiNo ? 'The offer is changed' : 'Letter of intent issued');
      };
    }
    function answerDialog(accept) {
      const f = document.createElement('div');
      f.innerHTML = `${accept ? `<div class="field"><label for="an-join">Joining date agreed</label><input type="date" id="an-join" value="${a.row.offerJoiningDate || ''}"></div>` : ''}
        <div class="field"><label for="an-note">${accept ? 'Note (optional)' : 'Why the candidate declined'}</label><textarea id="an-note" rows="3" maxlength="500"></textarea></div>`;
      const d = ui.dialog({ title: accept ? 'The candidate accepted' : 'The candidate declined', body: f, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Save', value: 'ok', primary: true }] });
      d.beforeClose = (v) => v !== 'ok' || save(() => api.post(`/api/hr/hiring/response?id=${a.row.id}`, { accept, note: $('#an-note', f).value.trim() || null, joiningDate: accept ? $('#an-join', f).value || null : null }), 'Saved');
    }
    function joinDialog() {
      const f = document.createElement('div');
      const today = localIso(new Date()).slice(0, 10);
      f.innerHTML = `<p style="margin-top:0">This makes the employee record of ${esc(a.row.name)} (Masters › Employees), with the photo from the documents if there is one.</p>
        <div style="display:grid;grid-template-columns:1fr 1fr;gap:10px">
        <div class="field"><label for="jn-on">Joined on</label><input type="date" id="jn-on" value="${a.row.offerJoiningDate && a.row.offerJoiningDate <= today ? a.row.offerJoiningDate : today}" max="${today}"></div>
        <div class="field"><label for="jn-title">Title</label><select id="jn-title">${opts(L().TITLE || [], null, 'code', 'name', '—')}</select></div>
        <div class="field"><label for="jn-cat">Staff category</label><select id="jn-cat">${opts(L().STAFF_CAT || [], a.openingStaffCategory)}</select></div>
        <div class="field"><label for="jn-type">Employment type</label><select id="jn-type">${opts(L().EMP_TYPE || [], a.openingEmploymentType || 'PROB')}</select></div></div>
        ${a.docs.some((x) => x.status === 'RECEIVED') ? '<p class="help" style="color:var(--warn-ink)">Some documents are not verified yet.</p>' : ''}`;
      const d = ui.dialog({ title: 'Mark as joined', body: f, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Make the employee record', value: 'ok', primary: true }] });
      d.beforeClose = (v) => v !== 'ok' || save(() => api.post(`/api/hr/hiring/join?id=${a.row.id}`, { joinedOn: $('#jn-on', f).value, title: $('#jn-title', f).value || null,
        staffCategoryCode: $('#jn-cat', f).value || null, employmentTypeCode: $('#jn-type', f).value || null }), 'Joined: the employee record is made');
    }

    function docs(p) {
      const types = L().HR_DOC || [];
      p.innerHTML = `${a.loiNo ? '<p class="help" style="margin-top:0">The candidate can also send these from their own page (the link on Offer and LOI).</p>' : '<p class="help" style="margin-top:0">Documents are asked for once the letter of intent is issued.</p>'}
        ${types.map((t) => {
          const files = a.docs.filter((x) => x.docType === t.code);
          return `<div class="hr-doc"><div><b>${esc(t.name)}</b>${files.map((x) => `<div class="help">${esc(x.fileName)} · ${(x.size / 1024).toFixed(0)} KB · ${esc(H.fmtDateTime(x.uploadedAt))} by ${esc(x.uploadedBy)}
              ${tag({ RECEIVED: ['To verify', 'amber'], VERIFIED: ['Verified', 'green'], REJECTED: ['Not accepted', 'red'] }, x.status)}${x.note ? ' ' + esc(x.note) : ''}
              <a href="#" data-open="${x.id}">open</a>${isHr() && x.status === 'RECEIVED' ? ` · <a href="#" data-ok="${x.id}">verified</a> · <a href="#" data-no="${x.id}">not accepted</a>` : ''}</div>`).join('') || '<div class="help">Not received</div>'}</div>
            <div>${isHr() && ['SELECTED', 'OFFERED', 'ACCEPTED', 'JOINED'].includes(a.row.stage) ? `<label class="btn btn-sm">Add<input type="file" accept="${ACCEPT}" data-up="${esc(t.code)}" hidden></label>` : ''}</div></div>`;
        }).join('')}`;
      $$('[data-open]', p).forEach((x) => x.addEventListener('click', (e) => { e.preventDefault(); openFile(`/api/hr/hiring/docs/file?id=${x.dataset.open}&view=true`); }));
      $$('[data-ok]', p).forEach((x) => x.addEventListener('click', (e) => { e.preventDefault(); save(() => api.post(`/api/hr/hiring/docs/check?id=${x.dataset.ok}`, { status: 'VERIFIED' }), 'Verified'); }));
      $$('[data-no]', p).forEach((x) => x.addEventListener('click', async (e) => {
        e.preventDefault();
        const f = document.createElement('div');
        f.innerHTML = '<div class="field"><label for="dn">What is wrong (the candidate sees this)</label><input id="dn" maxlength="300"></div>';
        const d = ui.dialog({ title: 'Not accepted', body: f, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Save', value: 'ok', primary: true }] });
        d.beforeClose = (v) => v !== 'ok' || save(() => api.post(`/api/hr/hiring/docs/check?id=${x.dataset.no}`, { status: 'REJECTED', note: $('#dn', f).value.trim() }), 'Saved');
      }));
      $$('[data-up]', p).forEach((inp) => inp.addEventListener('change', async () => {
        const file = inp.files[0]; if (!file) return;
        if (file.size > 5 * 1024 * 1024) { ui.toast('The file is larger than 5 MB', 'error'); return; }
        save(async () => api.post(`/api/hr/hiring/docs?id=${a.row.id}`, { docType: inp.dataset.up, fileName: file.name, file: await readFile(file) }), 'Added');
      }));
    }
    function log(p) {
      p.innerHTML = `<div class="hr-log">${a.log.map((x) => `<div><span>${esc(H.fmtDateTime(x.at))} · ${esc(x.doneBy)}</span> — <b>${esc(x.action)}</b>${x.note ? ': ' + esc(x.note) : ''}</div>`).join('')}</div>`;
    }
    draw();
    return dlg;
  }
  const portalLink = (a) => new URL((document.body.dataset.root || '') + 'candidate.html?k=' + a.portalKey, location.href).href;

  /** Records an interview's result (My interviews, and the candidate window). saveFn gets a function that posts. */
  function resultDialog(interviewId, saveFn) {
    const f = document.createElement('div');
    f.innerHTML = `<div class="hr-scores"><span></span>${[1, 2, 3, 4, 5].map((n) => `<span class="h">${n}</span>`).join('')}
        ${SCORES.map((s, i) => `<span>${esc(s)}</span>${[1, 2, 3, 4, 5].map((n) => `<label><input type="radio" name="sc${i}" value="${n}" aria-label="${esc(s)} ${n}"></label>`).join('')}`).join('')}</div>
      <p class="help">1 = poor, 5 = excellent. Scores are optional.</p>
      <div class="field"><label>Result</label><div class="seg" id="rs">
        <label><input type="radio" name="rs" value="PASS"><span>Passed</span></label><label><input type="radio" name="rs" value="HOLD"><span>On hold</span></label>
        <label><input type="radio" name="rs" value="FAIL"><span>Not suitable</span></label><label><input type="radio" name="rs" value="NO_SHOW"><span>Did not come</span></label></div></div>
      <div class="field"><label for="rs-rem">Remarks</label><textarea id="rs-rem" rows="4" maxlength="1000"></textarea></div>`;
    const d = ui.dialog({ title: 'Interview result', body: f, wide: false, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Save the result', value: 'ok', primary: true }] });
    d.beforeClose = (v) => {
      if (v !== 'ok') return true;
      const rs = $('input[name="rs"]:checked', f);
      if (!rs) { ui.toast('Choose the result', 'error'); return false; }
      const scores = {};
      SCORES.forEach((s, i) => { const x = $(`input[name="sc${i}"]:checked`, f); if (x) scores[s] = Number(x.value); });
      return saveFn(() => api.post(`/api/hr/hiring/interviews/result?id=${interviewId}`, { result: rs.value, scores, remarks: $('#rs-rem', f).value.trim() || null }), 'Result saved');
    };
    return d;
  }

  /** Adds a candidate by hand (walk-in, referral, consultant, campus). */
  async function addCandidate(openings, openingId, onDone) {
    await loadRefs();
    const f = document.createElement('div');
    f.innerHTML = `<div style="display:grid;grid-template-columns:1fr 1fr 1fr;gap:10px">
      <div class="field" style="grid-column:1/-1"><label for="ac-op">Opening</label><select id="ac-op">${opts(openings.filter((o) => o.status !== 'CLOSED').map((o) => ({ id: o.id, name: `${o.code} · ${o.title} (${o.department})` })), openingId, 'id')}</select></div>
      <div class="field"><label for="ac-name">Full name</label><input id="ac-name" maxlength="120"></div>
      <div class="field"><label for="ac-mob">Mobile</label><input id="ac-mob" inputmode="numeric" maxlength="10"></div>
      <div class="field"><label for="ac-email">Email</label><input id="ac-email" type="email" maxlength="120"></div>
      <div class="field"><label for="ac-g">Gender</label><select id="ac-g">${opts(L().GENDER || [], null)}</select></div>
      <div class="field"><label for="ac-dob">Date of birth</label><input id="ac-dob" type="date"></div>
      <div class="field"><label for="ac-city">City</label><input id="ac-city" maxlength="80"></div>
      <div class="field" style="grid-column:span 2"><label for="ac-q">Qualification</label><input id="ac-q" maxlength="300"></div>
      <div class="field"><label for="ac-x">Experience, years</label><input id="ac-x" type="number" min="0" max="60" step="0.5"></div>
      <div class="field"><label for="ac-emp">Now working at</label><input id="ac-emp" maxlength="150"></div>
      <div class="field"><label for="ac-cur">Present CTC, ₹ a year</label><input id="ac-cur" type="number" min="0" step="1000"></div>
      <div class="field"><label for="ac-exp">Expected CTC, ₹ a year</label><input id="ac-exp" type="number" min="0" step="1000"></div>
      <div class="field"><label for="ac-src">Came from</label><select id="ac-src">${Object.entries(SOURCES).filter(([k]) => k !== 'ONLINE').map(([k, v]) => `<option value="${k}">${v}</option>`).join('')}</select></div>
      <div class="field"><label for="ac-ref">Referred by / consultant</label><input id="ac-ref" maxlength="120"></div>
      <div class="field"><label for="ac-notice">Notice period, days</label><input id="ac-notice" type="number" min="0" max="365"></div>
      <div class="field" style="grid-column:1/-1"><label for="ac-cv">CV (PDF or Word, up to 3 MB)</label><input id="ac-cv" type="file" accept=".pdf,.doc,.docx"></div></div>`;
    const d = ui.dialog({ title: 'Add a candidate', body: f, wide: true, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Add', value: 'ok', primary: true }] });
    d.beforeClose = async (v) => {
      if (v !== 'ok') return true;
      const n = (id) => ($(id, f).value === '' ? null : Number($(id, f).value));
      const cv = $('#ac-cv', f).files[0];
      if (cv && cv.size > 3 * 1024 * 1024) { ui.toast('The CV is larger than 3 MB', 'error'); return false; }
      try {
        const r = await api.post('/api/hr/hiring/applications', {
          openingId: Number($('#ac-op', f).value) || null, name: $('#ac-name', f).value.trim(), mobile: $('#ac-mob', f).value.trim(), email: $('#ac-email', f).value.trim() || null,
          gender: $('#ac-g', f).value || null, dob: $('#ac-dob', f).value || null, city: $('#ac-city', f).value.trim() || null, qualification: $('#ac-q', f).value.trim() || null,
          experienceYears: n('#ac-x'), currentEmployer: $('#ac-emp', f).value.trim() || null, currentCtc: n('#ac-cur'), expectedCtc: n('#ac-exp'), noticeDays: n('#ac-notice'),
          source: $('#ac-src', f).value, referredBy: $('#ac-ref', f).value.trim() || null, resumeName: cv ? cv.name : null, resume: cv ? await readFile(cv) : null });
        ui.toast('Candidate added: ' + r.row.appNo);
        if (onDone) onDone(r);
        return true;
      } catch (e) { ui.toast(e.message, 'error'); return false; }
    };
  }

  /** The letter of intent: a designed layout or print template when one is set for HR_LOI, else the built-in letter. */
  function printLoi(a) {
    const r = a.row;
    const data = loiData(a);
    const builtIn = () => {
      const html = `<!doctype html><html><head><meta charset="utf-8"><title>${esc(a.loiNo)}</title><style>@page{size:A4;margin:18mm 18mm}body{font:11pt/1.55 Georgia,'Times New Roman',serif;color:#111}
        h1{font-size:14pt;text-align:center;margin:0 0 2px}h2{font-size:12pt;text-align:center;margin:14px 0;text-decoration:underline}.hd{text-align:center;font-size:9pt;color:#444}.r{text-align:right}
        table{border-collapse:collapse;margin:8px 0}td{padding:3px 10px 3px 0;vertical-align:top}.sig{margin-top:50px;display:flex;justify-content:space-between}</style></head><body>
        ${H.brand && H.brand.logo && H.brand.logo() ? `<div style="text-align:center"><img src="${esc(H.brand.logo())}" style="height:56px"></div>` : ''}
        <h1>${esc(data.hospital)}</h1><div class="hd">${esc(data.address || '')}</div>
        <p class="r">${esc(a.loiNo)}<br>Date: ${esc(data.loiDate)}</p>
        <p>To,<br><b>${esc(r.name)}</b>${r.city ? '<br>' + esc(r.city) : ''}<br>Mobile: ${esc(r.mobile)}</p>
        <h2>LETTER OF INTENT</h2>
        <p>Dear ${esc(r.name)},</p>
        <p>With reference to your application (${esc(r.appNo)}) and the interviews held, we are pleased to offer you the post of <b>${esc(data.designation)}</b> in the department of <b>${esc(data.department)}</b>, on the following terms:</p>
        <table><tr><td>Cost to company (CTC)</td><td><b>${esc(data.ctc)}</b> a year (${esc(data.ctcWords)})</td></tr><tr><td>Joining date</td><td><b>${esc(data.joiningDate)}</b></td></tr>
          ${data.reportsTo ? `<tr><td>Reporting to</td><td>${esc(data.reportsTo)}</td></tr>` : ''}</table>
        ${a.offerNote ? `<p style="white-space:pre-wrap">${esc(a.offerNote)}</p>` : ''}
        <p>Please confirm your acceptance and send the documents asked for through your candidate page: ${esc(data.link)}<br>This letter of intent is followed by the appointment letter on joining, after verification of your documents.</p>
        <div class="sig"><div>Accepted by the candidate<br><br>Signature: ____________________<br>Date:</div><div style="text-align:right">For ${esc(data.hospital)}<br><br><br>Authorised signatory (HR)</div></div>
        <script>window.onload=function(){setTimeout(function(){window.print()},200)}<\/script></body></html>`;
      const w = window.open('', '_blank'); if (!w) { ui.toast('Allow pop-ups to print', 'error'); return; }
      w.document.write(html); w.document.close();
    };
    if (H.print && H.print.run && H.print.DOCS && H.print.DOCS.HR_LOI) return H.print.run('HR_LOI', a, builtIn);
    return builtIn();
  }
  function loiData(a) {
    const r = a.row, org = (H.brand && H.brand.unit && H.brand.unit()) || {};
    const words = H.print && H.print.words ? H.print.words(Math.round(a.offerCtc || 0)) : '';
    return {
      hospital: org.name || H.config.hospitalName || '', address: [org.addressLine, org.city, org.pin].filter(Boolean).join(', '), loiNo: a.loiNo || '', loiDate: H.fmtDate(a.loiAt),
      name: r.name, appNo: r.appNo, mobile: r.mobile, city: r.city || '', designation: H.lookupName('DESIGNATION', a.offerDesignationCode),
      department: ((refs && refs.deps.find((x) => x.id === a.offerDepartmentId)) || {}).name || r.department, ctc: money(a.offerCtc), ctcMonthly: money(Math.round((a.offerCtc || 0) / 12)),
      ctcWords: words ? words.charAt(0).toUpperCase() + words.slice(1) : '', joiningDate: H.fmtDate(r.offerJoiningDate), reportsTo: a.reportsToName || '', terms: a.offerNote || '', link: portalLink(a), opening: r.openingTitle
    };
  }

  H.hiring = { STAGES, REQ, SOURCES, RESULT, tag, money, loadRefs, opts, openApplication, resultDialog, addCandidate, openFile, readFile, printLoi, loiData, isHr, isApprover, stars, localIso, portalLink };
})();
