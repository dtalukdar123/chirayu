/*
 * Critical care (change 115): shared pieces for the ICU screens.
 *   HMIS.icu.time(iso), .localHour(iso), .ago(iso)    the hospital's local time
 *   HMIS.icu.bad(key, value)                           true when a value is out of the usual ICU range (shown red)
 *   HMIS.icu.header(h)                                 patient strip for a flowsheet or scores page
 *   HMIS.icu.pick(el, page)                            when no patient is chosen: the ICU patients to choose from
 */
(function () {
  const H = window.HMIS;
  const { esc, api } = H;
  const I = {};
  const z = (iso) => new Date(String(iso).endsWith('Z') ? iso : iso + 'Z');
  I.time = (iso) => (iso ? z(iso).toLocaleTimeString('en-IN', { hour: '2-digit', minute: '2-digit', hour12: false, timeZone: 'Asia/Kolkata' }) : '');
  const pad = (n) => String(n).padStart(2, '0');
  I.local = (iso) => { const k = new Date((iso ? z(iso) : new Date()).getTime() + 330 * 60000); return { y: k.getUTCFullYear(), mo: k.getUTCMonth() + 1, d: k.getUTCDate(), h: k.getUTCHours(), mi: k.getUTCMinutes() }; };
  I.todayIso = () => { const l = I.local(); return `${l.y}-${pad(l.mo)}-${pad(l.d)}`; };
  I.hourOf = (iso) => I.local(iso).h;
  I.ago = (iso) => { if (!iso) return ''; const m = Math.round((Date.now() - z(iso).getTime()) / 60000); return m < 60 ? m + ' min ago' : m < 1440 ? Math.floor(m / 60) + ' h ago' : Math.floor(m / 1440) + ' days ago'; };
  const RULES = { pulse: [50, 120], bpSystolic: [90, 180], map: [65, 110], respRate: [10, 25], spO2: [92, 100], tempF: [96.8, 100.4], rbs: [70, 250], cvp: [2, 15], fiO2: [21, 60], news2: [0, 4] };
  I.bad = (k, v) => v != null && RULES[k] && (Number(v) < RULES[k][0] || Number(v) > RULES[k][1]);
  I.v = (k, v, unit) => (v == null ? '<span class="help">—</span>' : `<span class="${I.bad(k, v) ? 'icu-bad' : ''}">${esc(String(v))}${unit || ''}</span>`);
  I.newsTag = (n, red) => (n == null ? '' : `<span class="tag ${n >= 7 ? 'danger' : n >= 5 || red ? 'warn' : 'ok'}" title="NEWS2">NEWS2 ${n}</span>`);
  I.header = (h) => `<div class="crm-tags"><b style="font-size:16px">${esc(h.name)}</b> <span class="tag">${esc(h.uhid)}</span> <span class="tag">${esc(h.ipNo)}</span>
      ${h.bed ? `<span class="tag ${h.critical ? 'warn' : ''}">${esc(h.ward)} · ${esc(h.bed)}</span>` : ''}${h.status !== 'ADMITTED' ? '<span class="tag muted">discharged</span>' : ''}
      <span class="help">${esc(h.doctorName || '')} · admitted ${H.fmtDate(h.admittedAt)}</span></div>`;
  I.pick = async (el, page) => {
    let b; try { b = await api.get('/api/icu/board'); } catch (e) { el.innerHTML = `<div class="empty"><strong>${esc(e.message)}</strong></div>`; return; }
    el.innerHTML = `<p class="help" style="margin:0 0 8px">Choose the patient.</p>` + (b.rows.length ? `<table class="data"><thead><tr><th>Bed</th><th>Patient</th><th>IP no.</th><th>Last charted</th></tr></thead><tbody>
      ${b.rows.map((r) => `<tr class="clickable" onclick="location.href='${page}?admissionId=${r.admissionId}'"><td>${esc(r.ward)} · ${esc(r.bed)}</td><td><b>${esc(r.name)}</b><div class="help">${esc(r.uhid)}</div></td><td>${esc(r.ipNo)}</td>
        <td>${r.lastHour ? I.ago(r.lastHour) : '<span class="tag warn">not yet</span>'}</td></tr>`).join('')}</tbody></table>` : '<div class="empty"><strong>No patient is in an ICU bed</strong><p>ICU beds are those whose bed type is marked critical in Bed types and charges.</p></div>');
  };
  H.icu = I;
})();
