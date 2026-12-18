/* Voice dictation and the AI scribe (change 074).
   - H.speech: the browser's own speech recognition (Chrome / Edge; needs https). Nothing is stored by the hospital.
   - H.scribe.dictate(textarea, button): speak into one note box.
   - H.scribe.panel(opts): listens to the doctor–patient conversation (after the doctor ticks the patient's consent),
     sends the text to the AI service (POST /api/emr/scribe) and shows the suggestions for the doctor to accept. */
(function () {
  const H = window.HMIS;
  const { esc, api, ui } = H;
  const SR = window.SpeechRecognition || window.webkitSpeechRecognition;
  const LANGS = [['en-IN', 'English (India)'], ['hi-IN', 'Hindi / Hinglish'], ['hi-IN|raj', 'Rajasthani / Marwari (heard as Hindi)']];
  const KEY = 'hmis.speechLang';
  const lang = () => { try { return localStorage.getItem(KEY) || 'en-IN'; } catch { return 'en-IN'; } };
  const setLang = (v) => { try { localStorage.setItem(KEY, v); } catch { /* private mode */ } };
  const code = (v) => String(v || 'en-IN').split('|')[0];
  const secure = window.isSecureContext;
  const supported = !!SR && secure;
  const why = () => (!SR ? 'Voice input needs Google Chrome or Microsoft Edge.' : !secure ? 'Voice input needs the HMIS to be opened over https (the browser blocks the microphone otherwise).' : '');

  // Spoken punctuation in dictation (English and Hindi).
  function tidy(t) {
    return (' ' + t + ' ')
      .replace(/\s+(full stop|period|पूर्ण विराम)\s+/gi, '. ').replace(/\s+(comma|अल्पविराम)\s+/gi, ', ')
      .replace(/\s+(new line|next line|नई लाइन|अगली लाइन)\s+/gi, '\n').replace(/\s+(question mark)\s+/gi, '? ')
      .replace(/\s+/g, (m) => (m.includes('\n') ? '\n' : ' ')).trim();
  }

  /** One recogniser that keeps listening until stopped (Chrome stops after a pause; it is restarted). */
  function listener(onText, onInterim, onState) {
    let rec = null, on = false;
    function start(l) {
      if (!supported) { ui.toast(why(), 'error'); return false; }
      on = true;
      rec = new SR(); rec.lang = code(l); rec.continuous = true; rec.interimResults = true; rec.maxAlternatives = 1;
      rec.onresult = (e) => {
        let interim = '';
        for (let i = e.resultIndex; i < e.results.length; i++) {
          const r = e.results[i];
          if (r.isFinal) onText(r[0].transcript.trim()); else interim += r[0].transcript;
        }
        if (onInterim) onInterim(interim);
      };
      rec.onerror = (e) => {
        if (e.error === 'not-allowed' || e.error === 'service-not-allowed') { on = false; ui.toast('The microphone is blocked. Allow it for this site in the browser (the lock icon next to the address).', 'error'); }
        else if (e.error === 'network') { on = false; ui.toast('Voice input needs the internet (the browser sends the sound to its speech service).', 'error'); }
      };
      rec.onend = () => { if (on) { try { rec.start(); } catch { /* already started */ } } else if (onState) onState(false); };
      try { rec.start(); } catch { /* already started */ }
      if (onState) onState(true);
      return true;
    }
    function stop() { on = false; if (rec) try { rec.stop(); } catch { /* not running */ } if (onInterim) onInterim(''); if (onState) onState(false); }
    return { start, stop, get on() { return on; } };
  }

  let active = null;   // only one microphone at a time
  /** A microphone button for one note box: speaks into the box at the cursor. */
  function dictate(ta, btn, onChange) {
    if (!supported) { btn.title = why(); btn.classList.add('mic-off'); }
    let anchor = null;
    const L = listener((t) => {
      t = tidy(t); if (!t) return;
      const v = ta.value, at = anchor ?? v.length;
      const before = v.slice(0, at), after = v.slice(at);
      const sep = before && !/[\s\n]$/.test(before) ? ' ' : '';
      const ins = sep + (before.trim() === '' || /[.?!\n]\s*$/.test(before) ? t.charAt(0).toUpperCase() + t.slice(1) : t);
      if (ta.maxLength > 0 && (before + ins + after).length > ta.maxLength) { ui.toast('The box is full.'); return; }
      ta.value = before + ins + after; anchor = at + ins.length;
      ta.dispatchEvent(new Event('input', { bubbles: true })); if (onChange) onChange();
    }, (interim) => { btn.dataset.hear = interim ? '…' : ''; ta.placeholder = interim ? '🎙 ' + interim : ta.dataset.ph || ''; }, (on) => {
      btn.classList.toggle('mic-on', on); btn.setAttribute('aria-pressed', on);
      btn.title = on ? 'Listening… click to stop' : supported ? `Speak into this box (${LANGS.find((x) => x[0] === lang())?.[1] || lang()})` : why();
    });
    ta.dataset.ph = ta.placeholder;
    btn.addEventListener('click', () => {
      if (ta.readOnly || ta.disabled) return;
      if (L.on) { L.stop(); active = null; return; }
      if (active) active.stop();
      anchor = ta.selectionStart != null && document.activeElement === ta ? ta.selectionEnd : null;
      if (L.start(lang())) active = L;
    });
    btn.title = supported ? 'Speak into this box' : why();
    return L;
  }

  function langSelect(id) {
    return `<select id="${id}" title="Language spoken" style="width:auto;max-width:190px">${LANGS.map(([v, n]) => `<option value="${v}" ${v === lang() ? 'selected' : ''}>${n}</option>`).join('')}</select>`;
  }

  /* ---------------------------------------------------------------- the AI scribe panel */
  function panel(o) {
    // o: { visitId, locked(), onApply(suggestions, chosen) → Promise<string[]> (lines not applied) }
    let status = null;
    api.get('/api/emr/scribe/status').then((s) => { status = s; draw(); }).catch(() => {});
    const el = document.createElement('aside');
    el.className = 'scribe card'; el.hidden = true; el.setAttribute('aria-label', 'AI scribe');
    el.innerHTML = `<div class="sc-h"><strong>AI scribe</strong><span class="sc-prov" id="sc-prov"></span><span class="sp"></span>
        <button type="button" class="btn btn-sm btn-ghost" id="sc-past" title="Conversations recorded in this visit">Earlier</button>
        <button type="button" class="btn btn-sm btn-ghost" id="sc-x" aria-label="Close" title="Close">✕</button></div>
      <label class="sc-consent"><input type="checkbox" id="sc-ok"> The patient agrees to this conversation being recorded and sent to the AI service to write the note.</label>
      <input id="sc-note" maxlength="200" placeholder="Consent given by (if not the patient), e.g. son – patient unwell" style="margin-top:4px">
      <div class="sc-bar">${langSelect('sc-lang')}
        <button type="button" class="btn btn-primary btn-sm" id="sc-rec">● Start listening</button>
        <span class="sc-live" id="sc-live" aria-live="polite"></span></div>
      <textarea id="sc-text" placeholder="The conversation appears here as it is heard. You can also type or paste it, and correct mistakes before filling the note."></textarea>
      <div class="sc-bar"><span class="help" id="sc-n"></span><span class="sp"></span>
        <button type="button" class="btn btn-sm btn-ghost" id="sc-clear">Clear</button>
        <button type="button" class="btn btn-sm btn-primary" id="sc-go">Fill the note</button></div>
      <p class="help" style="margin:4px 0 0">Only the conversation, the patient's age and sex go to the AI service: no name, UHID or phone. You check every suggestion before it goes into the note.</p>`;
    document.body.appendChild(el);
    const $ = (s) => el.querySelector(s);
    const L = listener((t) => { const ta = $('#sc-text'); ta.value = (ta.value.trim() ? ta.value.trim() + '\n' : '') + t; ta.scrollTop = ta.scrollHeight; count(); },
      (i) => { $('#sc-live').textContent = i ? '🎙 ' + i : L.on ? '🎙 Listening…' : ''; },
      (on) => { $('#sc-rec').textContent = on ? '■ Stop' : '● Start listening'; $('#sc-rec').classList.toggle('btn-danger', on); $('#sc-live').textContent = on ? '🎙 Listening…' : ''; el.classList.toggle('rec', on); });
    const count = () => { const n = $('#sc-text').value.trim().split(/\s+/).filter(Boolean).length; $('#sc-n').textContent = n ? n + ' words' : ''; };
    function draw() {
      if (!status) return;
      $('#sc-prov').textContent = status.name; $('#sc-prov').classList.toggle('practice', status.provider === 'PRACTICE');
      if (status.provider === 'OFF') { $('#sc-go').disabled = true; $('#sc-go').title = 'The AI scribe is switched off'; }
    }
    $('#sc-x').addEventListener('click', () => { L.stop(); el.hidden = true; });
    $('#sc-lang').addEventListener('change', () => { setLang($('#sc-lang').value); if (L.on) { L.stop(); setTimeout(() => L.start(lang()), 300); } });
    $('#sc-text').addEventListener('input', count);
    $('#sc-clear').addEventListener('click', async () => { if ($('#sc-text').value.trim() && !(await ui.confirm('Clear the conversation text?'))) return; $('#sc-text').value = ''; count(); });
    $('#sc-rec').addEventListener('click', () => {
      if (L.on) { L.stop(); return; }
      if (!$('#sc-ok').checked) { ui.toast('Tick the patient\'s consent first.', 'error'); $('#sc-ok').focus(); return; }
      if (active) active.stop();
      L.start($('#sc-lang').value);
    });
    $('#sc-go').addEventListener('click', fillNote);
    $('#sc-past').addEventListener('click', past);

    async function fillNote() {
      if (o.locked()) { ui.toast('The note is finished. Use Amend to change it.'); return; }
      if (!$('#sc-ok').checked) { ui.toast('Tick the patient\'s consent first.', 'error'); return; }
      L.stop();
      const b = $('#sc-go'); b.disabled = true; b.textContent = 'Reading the conversation…';
      try {
        const r = await api.post('/api/emr/scribe?visitId=' + o.visitId, { transcript: $('#sc-text').value, language: code($('#sc-lang').value), consent: true, consentNote: $('#sc-note').value.trim() || null });
        review(r);
      } catch (ex) { ui.toast(ex.message, 'error'); }
      finally { b.disabled = false; b.textContent = 'Fill the note'; }
    }

    const VIT = [['tempF', 'Temp', '°F'], ['pulse', 'Pulse', '/min'], ['bpSystolic', 'BP systolic', ''], ['bpDiastolic', 'BP diastolic', ''], ['respRate', 'Resp', '/min'], ['spO2', 'SpO2', '%'], ['weightKg', 'Weight', 'kg'], ['heightCm', 'Height', 'cm']];
    const TXT = [['complaints', 'Presenting complaints'], ['history', 'History'], ['examination', 'Examination'], ['impression', 'Clinical impression'], ['advice', 'Advice'], ['clinicalNotes', 'Clinical notes']];
    function review(r) {
      const s = r.suggestions || {};
      const row = (key, label, val) => `<label class="sc-row"><input type="checkbox" data-pick="${esc(key)}" checked><span class="sc-l">${esc(label)}</span><span class="sc-v">${val}</span></label>`;
      const vit = VIT.filter(([k]) => s.vitals && s.vitals[k] != null).map(([k, n, u]) => row('v:' + k, n, `<b>${esc(s.vitals[k])}</b> ${u}`)).join('');
      const txt = TXT.filter(([k]) => s[k]).map(([k, n]) => row('t:' + k, n, esc(s[k]).replace(/\n/g, '<br>'))).join('');
      const dx = (s.diagnoses || []).map((d, i) => row('d:' + i, 'Diagnosis', `${esc(d.name)}${d.icd10 ? ` <span class="g">${esc(d.icd10)}</span>` : ''}`)).join('');
      const rx = (s.medicines || []).map((m, i) => row('m:' + i, 'Medicine', `<b>${esc(m.name)}</b> ${esc([m.dose, m.frequency, m.route, m.days ? m.days + ' days' : '', m.instruction].filter(Boolean).join(' · '))}`)).join('');
      const or = (s.investigations || []).map((t, i) => row('o:' + i, 'Test', esc(t))).join('');
      const fu = s.followUpDays ? row('f', 'Follow-up', `after <b>${s.followUpDays}</b> days`) : '';
      const any = vit + txt + dx + rx + or + fu;
      const body = document.createElement('div');
      body.innerHTML = `${r.practice ? '<p class="help" style="margin-top:0"><b>Practice mode:</b> no AI service is set up, so only numbers and simple phrases were picked out.</p>' : ''}
        ${(s.warnings || []).length ? `<div class="sc-warn">${s.warnings.map((w) => `<div>⚠ ${esc(w)}</div>`).join('')}</div>` : ''}
        ${any ? `<div class="sc-list">${vit ? '<h4>Vitals</h4>' + vit : ''}${txt ? '<h4>Note</h4>' + txt : ''}${dx || rx || or || fu ? '<h4>Orders and plan</h4>' + dx + rx + or + fu : ''}</div>
          <p class="help">Untick what is wrong. Vitals replace the boxes; text is added after what is already written; medicines are checked against the patient's allergies; tests are matched to the service list.</p>`
          : '<p>Nothing could be picked out of the conversation.</p>'}
        ${(s.transcript || []).length ? `<details class="sc-tr"><summary>Conversation in English (${s.transcript.length} turns)</summary>${s.transcript.map((t) => `<p><b>${esc({ DOCTOR: 'Doctor', PATIENT: 'Patient', ATTENDANT: 'Attendant' }[t.speaker] || 'Other')}:</b> ${esc(t.text)}</p>`).join('')}</details>` : ''}`;
      const d = ui.dialog({ title: 'Suggestions for the note', body, wide: true, buttons: any ? [{ label: 'Cancel', value: 'cancel' }, { label: 'Put the ticked ones in the note', value: 'ok', primary: true }] : [{ label: 'Close', value: 'cancel' }] });
      d.beforeClose = async (v) => {
        if (v !== 'ok') return true;
        const chosen = [...body.querySelectorAll('[data-pick]:checked')].map((x) => x.dataset.pick);
        const left = await o.onApply(s, chosen);
        ui.toast(left && left.length ? 'Put in the note. Not added: ' + left.join('; ') : 'Put in the note. Check it before you finish.', left && left.length ? 'warn' : undefined);
        return true;
      };
    }

    async function past() {
      let list; try { list = await api.get('/api/emr/scribe?visitId=' + o.visitId); } catch (ex) { ui.toast(ex.message, 'error'); return; }
      ui.dialog({ title: 'Conversations recorded in this visit', wide: true, body: list.length ? list.map((x) => `<div class="sc-past">
          <div><b>${esc(H.fmtDateTime(x.createdAt))}</b> · ${esc(x.createdBy)} · ${esc(x.provider)}${x.model ? ' ' + esc(x.model) : ''}${x.seconds ? ' · ' + x.seconds + ' s' : ''}${x.error ? ` · <span style="color:var(--danger-ink)">${esc(x.error)}</span>` : ''}</div>
          <div class="help">Consent confirmed by ${esc(x.consentBy)}${x.consentNote ? ' · ' + esc(x.consentNote) : ''} · ${esc(x.language)}</div>
          <pre>${esc(x.transcript)}</pre></div>`).join('') : '<p class="help">None yet.</p>' });
    }

    return {
      open() { el.hidden = false; draw(); },
      toggle() { el.hidden = !el.hidden; if (el.hidden) L.stop(); },
      stop() { L.stop(); },
    };
  }

  H.scribe = { supported, why, dictate, panel, LANGS, lang, setLang, langSelect };
})();
