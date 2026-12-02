/*
 * HMIS.abha.open(opts): create or verify a patient's ABHA with ABDM (through the HMIS server, /api/abdm/*).
 *   opts.mobile     mobile already typed on the form (suggested for the ABHA)
 *   opts.uhid       the patient being edited, if any (an ABHA already on another patient is flagged)
 *   resolves { sid, profile } when the user chooses "Use these details", or null.
 *   profile: { abhaNumber, abhaAddress, firstName, middleName, lastName, gender (M/F/T), dob, yearOfBirth, mobile, email,
 *              address, pin, district, state, photo (data URL), existingUhid?, existingName? }
 */
(function () {
  const H = window.HMIS;
  const { $, $$, esc, api, ui } = H;

  // Shown before Aadhaar is used. Replace with ABDM's official consent wording before going live (certification checks it).
  const CONSENT = `I, the patient (or their guardian), voluntarily share my Aadhaar number and demographic details with the
    National Health Authority (NHA) for creating or verifying my Ayushman Bharat Health Account (ABHA) under the Ayushman Bharat
    Digital Mission, using Aadhaar OTP authentication. I understand that my ABHA can be used to share my health records only with my consent,
    that I may use other ID documents instead of Aadhaar, and that my Aadhaar number is not stored by this hospital.`;

  const css = `
  dialog.abha { width: min(760px, calc(100vw - 24px)); }
  .abha .tabs { display: flex; gap: 0; margin: -4px 0 10px; border-bottom: 1px solid var(--line); }
  .abha .tabs button { border: 0; background: none; font: inherit; font-weight: 600; color: var(--ink-2); padding: 8px 14px; cursor: pointer; border-bottom: 3px solid transparent; margin-bottom: -1px; }
  .abha .tabs button[aria-selected="true"] { color: var(--primary); border-bottom-color: var(--primary); }
  .abha .tabs button:hover { color: var(--primary); }
  .abha .sim { background: var(--warn-tint); border: 1px solid var(--warn-line); color: var(--warn-ink); border-radius: 6px; padding: 5px 10px; font-size: var(--fs-sm); margin-bottom: 8px; }
  .abha .msg { background: var(--surface-2); border-radius: 6px; padding: 6px 10px; font-size: var(--fs-sm); margin-bottom: 8px; }
  .abha .row { display: flex; gap: 8px; align-items: flex-end; flex-wrap: wrap; }
  .abha .row .field { flex: 1 1 200px; margin: 0; }
  .abha .field input { width: 100%; }
  .abha input.otp { letter-spacing: .4em; font-size: 18px; text-align: center; font-family: var(--font-mono, monospace); }
  .abha .consent { font-size: var(--fs-xs); color: var(--ink-2); background: var(--surface-2); border-radius: 6px; padding: 8px 10px; margin-bottom: 6px; line-height: 1.45; }
  .abha .chips { display: flex; flex-wrap: wrap; gap: 6px; margin: 4px 0 8px; }
  .abha .chips button { border: 1px solid var(--line-strong); background: var(--surface); border-radius: 999px; padding: 3px 12px; cursor: pointer; font: inherit; font-size: var(--fs-sm); }
  .abha .chips button:hover { border-color: var(--primary); color: var(--primary); }
  .abha .suffix { align-self: center; color: var(--ink-2); padding-bottom: 6px; }
  .abha .acct { display: flex; gap: 10px; align-items: center; border: 1px solid var(--line); border-radius: 8px; padding: 8px 10px; margin-bottom: 6px; cursor: pointer; }
  .abha .acct:hover { border-color: var(--primary); background: var(--primary-tint); }
  .abha .prof { display: grid; grid-template-columns: 96px minmax(0, 1fr); gap: 12px; border: 1px solid var(--ok-line); background: var(--ok-tint); border-radius: 10px; padding: 12px; }
  .abha .prof .ph { width: 96px; height: 116px; border-radius: 8px; background: var(--surface-2); display: grid; place-items: center; color: var(--ink-3); font-size: 11px; overflow: hidden; }
  .abha .prof .ph img { width: 100%; height: 100%; object-fit: cover; }
  .abha .prof h3 { margin: 0 0 2px; font-size: 18px; }
  .abha .prof dl { display: grid; grid-template-columns: 110px minmax(0, 1fr); gap: 3px 10px; margin: 6px 0 0; font-size: var(--fs-sm); }
  .abha .prof dt { color: var(--ink-2); } .abha .prof dd { margin: 0; font-weight: 500; }
  .abha .exists { margin-top: 8px; }
  .abha .acts { display: flex; gap: 8px; justify-content: flex-end; margin-top: 10px; flex-wrap: wrap; }
  .abha .err-line { color: var(--danger); font-size: var(--fs-sm); min-height: 18px; margin-top: 4px; }
  .abha .steps { display: flex; gap: 6px; font-size: 11px; color: var(--ink-3); margin-bottom: 8px; flex-wrap: wrap; }
  .abha .steps span.on { color: var(--primary); font-weight: 700; }
  .abha .steps span.done { color: var(--ok); }
  .abha-ok { display: inline-flex; gap: 4px; align-items: center; color: var(--ok); font-weight: 600; font-size: var(--fs-xs); }`;
  if (!document.getElementById('abha-css')) { const st = document.createElement('style'); st.id = 'abha-css'; st.textContent = css; document.head.appendChild(st); }

  const digits = (s) => String(s || '').replace(/\D/g, '');
  const maskAadhaar = (v) => { const d = digits(v).slice(0, 12); return d.replace(/(\d{4})(?=\d)/g, '$1 '); };

  async function open(opts = {}) {
    let status = { simulator: false, addressSuffix: 'abdm' };
    try { status = await api.get('/api/abdm/status'); } catch (e) { ui.toast(e.message, 'error'); return null; }
    if (!status.configured) { ui.toast('ABDM is not set up on the server yet (ClientId / ClientSecret). Ask IT.', 'error'); return null; }

    const d = ui.dialog({ title: 'ABHA: Ayushman Bharat Health Account', wide: true, body: '<div id="abha-body"></div>', buttons: [{ label: 'Close', value: 'close' }] });
    d.classList.add('abha');
    const body = $('#abha-body', d);
    let tab = opts.tab || 'verify', sid = null, chosen = null, last = null;

    const sim = status.simulator ? `<div class="sim"><b>Simulator</b>: not connected to ABDM yet. Every OTP is <b>${esc(status.testOtp)}</b>. Aadhaar ending in 0 already has an ABHA; a mobile ending in an even digit has two ABHAs.</div>` : '';
    const tabs = () => `<div class="tabs" role="tablist"><button type="button" data-tab="verify" aria-selected="${tab === 'verify'}">Patient has an ABHA: verify</button>
      <button type="button" data-tab="create" aria-selected="${tab === 'create'}">Create ABHA with Aadhaar</button></div>`;
    const steps = (list, at) => `<div class="steps">${list.map((x, i) => `<span class="${i < at ? 'done' : i === at ? 'on' : ''}">${i < at ? '✓' : (i + 1) + '.'} ${esc(x)}</span>`).join(' › ')}</div>`;
    const errLine = '<div class="err-line" role="alert"></div>';
    const showErr = (m) => { const e = $('.err-line', body); if (e) e.textContent = m || ''; };
    const busy = (b, on) => { if (b) { b.disabled = on; b.dataset.label = b.dataset.label || b.textContent; b.textContent = on ? 'Please wait…' : b.dataset.label; } };

    async function call(path, payload, btn) {
      showErr(''); busy(btn, true);
      try { const r = await api.post(path, payload); sid = r.sid; last = r; return r; }
      catch (e) { showErr((e.errors && Object.values(e.errors)[0] && Object.values(e.errors)[0][0]) || e.message); return null; }
      finally { busy(btn, false); }
    }

    /* ---------- verify an existing ABHA ---------- */
    function verifyStart() {
      body.innerHTML = sim + tabs() + steps(['Find the ABHA', 'OTP', 'Details'], 0) + `
        <div class="seg" role="radiogroup" style="margin-bottom:8px">
          <label><input type="radio" name="am" value="mobile" checked><span>Mobile number</span></label>
          <label><input type="radio" name="am" value="abha-number"><span>ABHA number</span></label>
          <label><input type="radio" name="am" value="aadhaar"><span>Aadhaar</span></label></div>
        <div class="row"><div class="field"><label for="ab-v" id="ab-l">Mobile number linked to the ABHA</label><input id="ab-v" inputmode="numeric" autocomplete="off" maxlength="17"></div>
          <button type="button" class="btn btn-primary" id="ab-send">Send OTP</button></div>
        <div id="ab-consent" hidden><div class="consent" style="margin-top:8px">${esc(CONSENT)}</div><label class="check"><input type="checkbox" id="ab-ok"> The patient agrees</label></div>
        ${errLine}<p class="help">ABHA address login is not offered by ABDM for verification; ask for the mobile number or ABHA number on the card.</p>`;
      const v = $('#ab-v', body);
      if (opts.mobile) v.value = digits(opts.mobile);
      const method = () => $('input[name=am]:checked', body).value;
      body.addEventListener('change', (e) => {
        if (e.target.name !== 'am') return;
        const m = method();
        $('#ab-l', body).textContent = { mobile: 'Mobile number linked to the ABHA', 'abha-number': 'ABHA number (14 digits)', aadhaar: 'Aadhaar number' }[m];
        v.value = m === 'mobile' && opts.mobile ? digits(opts.mobile) : ''; $('#ab-consent', body).hidden = m !== 'aadhaar'; v.focus();
      });
      v.addEventListener('input', () => { const m = method(); v.value = m === 'abha-number' ? H.fmtAbha(v.value) : m === 'aadhaar' ? maskAadhaar(v.value) : digits(v.value).slice(0, 10); });
      v.addEventListener('keydown', (e) => { if (e.key === 'Enter') $('#ab-send', body).click(); });
      $('#ab-send', body).addEventListener('click', async (e) => {
        const m = method();
        const r = await call('/api/abdm/login/start', { method: m, value: digits(v.value), consent: m === 'aadhaar' ? $('#ab-ok', body).checked : null }, e.target);
        if (r) otpStep(r, 'login');
      });
      setTimeout(() => v.focus(), 30);
    }

    function otpStep(r, flow) {
      const create = flow === 'enrol';
      body.innerHTML = sim + tabs() + (create ? steps(['Aadhaar', 'OTP', 'Mobile', 'ABHA address', 'Details'], 1) : steps(['Find the ABHA', 'OTP', 'Details'], 1)) + `
        <div class="msg">${esc(r.message || 'OTP sent')}</div>
        <div class="row"><div class="field" style="flex:0 1 220px"><label for="ab-otp">OTP</label><input id="ab-otp" class="otp" inputmode="numeric" maxlength="6" autocomplete="one-time-code"></div>
          ${create ? `<div class="field"><label for="ab-mob">Mobile for the ABHA (receives ABHA messages)</label><input id="ab-mob" inputmode="numeric" maxlength="10" value="${esc(digits(opts.mobile))}"></div>` : ''}
          <button type="button" class="btn btn-primary" id="ab-go">${create ? 'Create ABHA' : 'Verify'}</button></div>
        ${errLine}<p class="help"><a href="#" id="ab-again">Start again</a> if the OTP did not arrive.</p>`;
      const otp = $('#ab-otp', body);
      otp.addEventListener('input', () => { otp.value = digits(otp.value).slice(0, 6); if (otp.value.length === 6 && !create) $('#ab-go', body).click(); });
      otp.addEventListener('keydown', (e) => { if (e.key === 'Enter') $('#ab-go', body).click(); });
      $('#ab-again', body).addEventListener('click', (e) => { e.preventDefault(); create ? createStart() : verifyStart(); });
      $('#ab-go', body).addEventListener('click', async (e) => {
        const x = create ? await call('/api/abdm/enrol/verify', { sid, otp: otp.value, mobile: digits($('#ab-mob', body).value) }, e.target)
          : await call('/api/abdm/login/verify', { sid, otp: otp.value }, e.target);
        if (x) route(x);
      });
      setTimeout(() => otp.focus(), 30);
    }

    function accountsStep(r) {
      body.innerHTML = sim + tabs() + steps(['Find the ABHA', 'OTP', 'Choose', 'Details'], 2) + `<div class="msg">${esc(r.message)}</div>
        ${r.accounts.map((a, i) => `<div class="acct" data-i="${i}" tabindex="0" role="button"><div style="flex:1"><b>${esc(a.name || [a.firstName, a.lastName].join(' '))}</b>
          <div class="help">${esc(H.fmtAbha(a.abhaNumber))} · ${esc(a.abhaAddress || '')}${a.gender ? ' · ' + esc(a.gender) : ''}${a.yearOfBirth ? ' · born ' + a.yearOfBirth : ''}</div></div><span class="btn btn-sm">Choose</span></div>`).join('')}${errLine}`;
      body.addEventListener('click', async function pick(e) {
        const a = e.target.closest('.acct'); if (!a) return;
        body.removeEventListener('click', pick);
        const x = await call('/api/abdm/login/account', { sid, abhaNumber: r.accounts[Number(a.dataset.i)].abhaNumber });
        if (x) route(x); else body.addEventListener('click', pick);
      });
    }

    /* ---------- create with Aadhaar ---------- */
    function createStart() {
      body.innerHTML = sim + tabs() + steps(['Aadhaar', 'OTP', 'Mobile', 'ABHA address', 'Details'], 0) + `
        <div class="consent">${esc(CONSENT)}</div>
        <label class="check" style="margin-bottom:8px"><input type="checkbox" id="ab-ok"> The patient has read this (or it was read out to them) and agrees</label>
        <div class="row"><div class="field"><label for="ab-v">Aadhaar number</label><input id="ab-v" inputmode="numeric" autocomplete="off" maxlength="14" placeholder="1234 5678 9012"></div>
          <button type="button" class="btn btn-primary" id="ab-send">Send OTP to Aadhaar mobile</button></div>${errLine}
        <p class="help">The OTP goes to the mobile linked with Aadhaar. The Aadhaar number is passed to ABDM encrypted and is not stored by the hospital.</p>`;
      const v = $('#ab-v', body);
      v.addEventListener('input', () => { v.value = maskAadhaar(v.value); });
      v.addEventListener('keydown', (e) => { if (e.key === 'Enter') $('#ab-send', body).click(); });
      $('#ab-ok', body).addEventListener('change', () => showErr(''));
      $('#ab-send', body).addEventListener('click', async (e) => {
        if (!$('#ab-ok', body).checked) { showErr("Tick the patient's consent first"); return; }
        const r = await call('/api/abdm/enrol/start', { value: digits(v.value), consent: true }, e.target);
        if (r) { v.value = ''; otpStep(r, 'enrol'); }
      });
      setTimeout(() => v.focus(), 30);
    }

    function mobileStep(r) {
      body.innerHTML = sim + tabs() + steps(['Aadhaar', 'OTP', 'Mobile', 'ABHA address', 'Details'], 2) + `
        <div class="msg">${esc(r.message)}</div><p class="help" style="margin-top:0">This mobile is not the one linked with Aadhaar, so ABDM checks it with its own OTP.</p>
        <div class="row"><div class="field" style="flex:0 1 220px"><label for="ab-otp">OTP sent to the mobile</label><input id="ab-otp" class="otp" inputmode="numeric" maxlength="6"></div>
          <button type="button" class="btn btn-primary" id="ab-go">Verify mobile</button></div>
        <div class="row" style="margin-top:8px"><div class="field" style="flex:0 1 220px"><label for="ab-mob">Or use another mobile</label><input id="ab-mob" inputmode="numeric" maxlength="10"></div>
          <button type="button" class="btn" id="ab-re">Send OTP to it</button></div>${errLine}`;
      const otp = $('#ab-otp', body);
      otp.addEventListener('input', () => { otp.value = digits(otp.value).slice(0, 6); });
      otp.addEventListener('keydown', (e) => { if (e.key === 'Enter') $('#ab-go', body).click(); });
      $('#ab-go', body).addEventListener('click', async (e) => { const x = await call('/api/abdm/enrol/mobile-verify', { sid, otp: otp.value }, e.target); if (x) route(x); });
      $('#ab-re', body).addEventListener('click', async (e) => { const x = await call('/api/abdm/enrol/mobile', { sid, mobile: digits($('#ab-mob', body).value) }, e.target); if (x) mobileStep(x); });
      setTimeout(() => otp.focus(), 30);
    }

    function addressStep(r) {
      body.innerHTML = sim + tabs() + steps(['Aadhaar', 'OTP', 'Mobile', 'ABHA address', 'Details'], 3) + `
        ${r.message ? `<div class="msg">${esc(r.message)}</div>` : ''}
        <p style="margin:0 0 4px">Choose the patient's ABHA address (like an e-mail ID for health records):</p>
        <div class="chips">${(r.suggestions || []).map((s) => `<button type="button" data-s="${esc(s)}">${esc(s)}@${esc(status.addressSuffix)}</button>`).join('') || '<span class="help">No suggestions: type one.</span>'}</div>
        <div class="row"><div class="field" style="flex:0 1 300px"><label for="ab-addr">ABHA address</label><input id="ab-addr" maxlength="32" autocomplete="off"></div><span class="suffix">@${esc(status.addressSuffix)}</span>
          <button type="button" class="btn btn-primary" id="ab-go">Create ABHA address</button></div>${errLine}
        <p class="help">4 to 32 letters or digits; one dot or underscore allowed, not at the start or end.</p>`;
      const a = $('#ab-addr', body);
      $('.chips', body).addEventListener('click', (e) => { const b = e.target.closest('[data-s]'); if (b) { a.value = b.dataset.s; a.focus(); } });
      a.addEventListener('keydown', (e) => { if (e.key === 'Enter') $('#ab-go', body).click(); });
      $('#ab-go', body).addEventListener('click', async (e) => { const x = await call('/api/abdm/enrol/address', { sid, address: a.value }, e.target); if (x) route(x); });
      setTimeout(() => a.focus(), 30);
    }

    /* ---------- result ---------- */
    function doneStep(r) {
      const p = r.profile || {};
      const elsewhere = r.existingUhid && r.existingUhid !== opts.uhid;
      const age = p.dob ? H.ageFrom(p.dob) : null;
      body.innerHTML = sim + `<div class="msg">✓ ${esc(r.message || 'ABHA verified')}${r.isNew ? ' (new ABHA)' : ''}</div>
        <div class="prof"><div class="ph">${p.photo ? `<img alt="Photo from ABHA" src="${esc(p.photo)}">` : 'No photo'}</div>
          <div><h3>${esc([p.firstName, p.middleName, p.lastName].filter(Boolean).join(' ') || p.name || '')}</h3>
            <div class="help">${esc({ M: 'Male', F: 'Female', T: 'Transgender', O: 'Other' }[p.gender] || '')}${age ? ' · ' + esc(age.text) : p.yearOfBirth ? ' · born ' + p.yearOfBirth : ''}${p.kycVerified ? ' · KYC verified' : ''}</div>
            <dl><dt>ABHA number</dt><dd>${esc(H.fmtAbha(p.abhaNumber))}</dd><dt>ABHA address</dt><dd>${esc(p.abhaAddress || '—')}</dd>
              <dt>Date of birth</dt><dd>${esc(p.dob ? H.fmtDate(p.dob) : p.yearOfBirth || '—')}</dd><dt>Mobile</dt><dd>${esc(p.mobile || '—')}</dd>
              <dt>Address</dt><dd>${esc([p.address, p.district, p.state, p.pin].filter(Boolean).join(', ') || '—')}</dd></dl></div></div>
        ${elsewhere ? `<div class="alert alert-warn exists"><div><h3>Already registered</h3><p>${esc(r.existingName || 'A patient')} has this ABHA as UHID <b>${esc(r.existingUhid)}</b>. Open that record instead of registering again.</p></div></div>` : ''}
        <div class="acts"><button type="button" class="btn" id="ab-card">ABHA card</button>
          ${elsewhere ? `<a class="btn btn-primary" href="patient-registration.html?uhid=${encodeURIComponent(r.existingUhid)}">Open ${esc(r.existingUhid)}</a>`
            : '<button type="button" class="btn btn-primary" id="ab-use">Use these details</button>'}</div>`;
      $('#ab-card', body).addEventListener('click', async (e) => {
        busy(e.target, true);
        try { window.open(await api.fileUrl('/api/abdm/card?sid=' + encodeURIComponent(sid)), '_blank'); }
        catch (ex) { ui.toast(ex.message, 'error'); } finally { busy(e.target, false); }
      });
      const use = $('#ab-use', body);
      if (use) use.addEventListener('click', () => { chosen = { sid, profile: Object.assign({}, p, { existingUhid: r.existingUhid }) }; d.close('use'); });
    }

    function route(r) {
      if (r.next === 'ENTER_OTP') return otpStep(r, tab === 'create' ? 'enrol' : 'login');
      if (r.next === 'VERIFY_MOBILE') return mobileStep(r);
      if (r.next === 'CHOOSE_ADDRESS') return addressStep(r);
      if (r.next === 'CHOOSE_ACCOUNT') return accountsStep(r);
      return doneStep(r);
    }

    d.addEventListener('click', (e) => {
      const t = e.target.closest('.tabs [data-tab]'); if (!t || t.dataset.tab === tab) return;
      tab = t.dataset.tab; sid = null; tab === 'create' ? createStart() : verifyStart();
    });
    tab === 'create' ? createStart() : verifyStart();
    const v = await d.result;
    return v === 'use' ? chosen : null;
  }

  /** Link a saved patient to the verified ABHA (records that it was confirmed with ABDM). */
  async function link(sid, uhid) { return api.post('/api/abdm/link', { sid, uhid }); }

  H.abha = { open, link };
})();
