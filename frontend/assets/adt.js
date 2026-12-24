/*
 * Admission desk helpers shared by the bed board, admitted patients and IP billing.
 *   HMIS.adt.transfer(admission, { onDone })   dialog: move an admitted patient to another free bed
 *   admission needs { id, ipNo, name, genderCode, bedCode, wardName }.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  const { $, esc, api, ui } = H;

  async function transfer(a, opts = {}) {
    let beds;
    try { beds = await api.get('/api/ipd/free-beds' + (a.genderCode ? '?gender=' + encodeURIComponent(a.genderCode) : '')); }
    catch (e) { ui.toast(e.message, 'error'); return null; }
    beds = beds.filter((b) => !b.isTransit);
    const wards = [...new Set(beds.map((b) => b.wardName))];
    const body = document.createElement('div');
    body.innerHTML = `<p style="margin:0 0 10px"><b>${esc(a.name || '')}</b> · ${esc(a.ipNo || '')} · now in bed <b>${esc(a.bedCode || '—')}</b>${a.wardName ? ' (' + esc(a.wardName) + ')' : ''}</p>
      ${beds.length ? '' : '<div class="alert">No free bed this patient can be moved to.</div>'}
      <div class="field"><label for="tr-bed">New bed</label>
        <select id="tr-bed" ${beds.length ? '' : 'disabled'}><option value="">Choose a free bed</option>${wards.map((w) => `<optgroup label="${esc(w)}">${beds.filter((b) => b.wardName === w).map((b) =>
          `<option value="${b.bedId}">${esc(b.code)}${b.roomNo ? ' · room ' + esc(b.roomNo) : ''} · ${esc(b.bedTypeName)}${b.wardClassName ? ' (' + esc(b.wardClassName) + ')' : ''}</option>`).join('')}</optgroup>`).join('')}</select></div>
      <div class="field"><label for="tr-why">Why</label><input id="tr-why" maxlength="200" placeholder="Doctor's advice, patient's request, upgrade, isolation …"></div>
      <label class="check"><input type="checkbox" id="tr-keep"> Keep bed ${esc(a.bedCode || '')} for the patient's return (ICU, OT, dialysis …)</label>
      <div class="field" id="tr-keep-w" hidden><label for="tr-keep-why">Why it is kept</label><input id="tr-keep-why" maxlength="200" placeholder="e.g. Shifted to ICU after surgery; back in 2 days"></div>
      <label class="check" id="tr-consent-w" hidden><input type="checkbox" id="tr-consent"> The patient has signed the consent to pay the difference for a higher class</label>
      <p class="help" style="margin-top:8px">The bed charge follows the bed held at midnight. The old bed is free at once, unless it is kept (Release retained bed frees it).</p>
      <div class="err" id="tr-err" role="alert" style="color:var(--danger)"></div>`;
    $('#tr-keep', body).addEventListener('change', (ev) => { $('#tr-keep-w', body).hidden = !ev.target.checked; });
    const d = ui.dialog({ title: 'Move to another bed', body, buttons: [{ label: 'Cancel', value: 'cancel' }, { label: 'Move patient', value: 'ok', primary: true }] });
    let result = null;
    d.beforeClose = async (v) => {
      if (v !== 'ok') return true;
      const bedId = Number($('#tr-bed', body).value), reason = $('#tr-why', body).value.trim();
      if (!bedId) { $('#tr-err', body).textContent = 'Choose the new bed'; return false; }
      if (!reason) { $('#tr-err', body).textContent = 'Say why the patient is moved'; return false; }
      try {
        const keep = $('#tr-keep', body).checked;
        result = await api.post('/api/ipd/admissions/transfer?id=' + a.id, { bedId, reason, upgradeConsent: $('#tr-consent', body).checked,
          retainBed: keep, retainReason: keep ? $('#tr-keep-why', body).value.trim() : null });
        ui.toast(`Moved to bed ${result.bedCode}`);
        return true;
      } catch (e) {
        if (e.errors && e.errors.upgradeConsent) $('#tr-consent-w', body).hidden = false;
        $('#tr-err', body).textContent = e.message; return false;
      }
    };
    await d.result;
    if (result && opts.onDone) opts.onDone(result);
    return result;
  }

  H.adt = { transfer };
})();
