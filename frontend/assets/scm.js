/*
 * Stores and purchase (SCM) helpers.
 *   HMIS.scm.STORE_TYPES, ITEM_TYPES, GST_RATES
 *   HMIS.scm.uom(code)                        unit name in lower case ("strip")
 *   HMIS.scm.qtyText(qty, item)              "25 strip + 3 tab" for an item with packs; item = { packSize, purchaseUom, issueUom }
 *   HMIS.scm.money(n), num(n, d)             Indian number format
 *   HMIS.scm.expiryTag(date)                 "expired" / "expires in 40 days" tag
 *   HMIS.scm.fillStores(select, stores, key) fill a store picker and remember the choice in this browser
 *   HMIS.scm.itemSearch(input, onPick, opts) type-and-search over the item master (needs emr.js)
 *   HMIS.scm.findRecord(opts)                the 🔍 search dialog of the master forms; resolves to the chosen row or null
 *   HMIS.scm.masterMode(rec, label)          sets the New / Editing badge of a master form
 */
(function () {
  'use strict';
  const H = window.HMIS;
  const { esc, store } = H;
  const STORE_TYPES = { MAIN: 'Main store', PHARMACY: 'Pharmacy', SUB: 'Sub-store', DEPT: 'Department / ward store' };
  const ITEM_TYPES = { DRUG: 'Medicines', CONSUMABLE: 'Consumables', IMPLANT: 'Implants', REAGENT: 'Reagents', GENERAL: 'General items' };
  const GST_RATES = [0, 5, 12, 18, 28, 40];
  const uom = (c) => (c ? (H.lookupName('ITEM_UOM', c) || c).toLowerCase() : '');
  const num = (n, d = 2) => Number(n || 0).toLocaleString('en-IN', { minimumFractionDigits: d, maximumFractionDigits: d });
  const money = (n) => '₹' + num(n, 2);
  const qn = (n) => Number(n || 0).toLocaleString('en-IN', { maximumFractionDigits: 3 });
  function qtyText(qty, it) {
    const q = Number(qty || 0);
    if (!it || !(it.packSize > 1)) return `${qn(q)} ${uom(it && it.issueUom)}`.trim();
    const packs = Math.floor(q / it.packSize), loose = Math.round((q - packs * it.packSize) * 1000) / 1000;
    return [packs ? `${qn(packs)} ${uom(it.purchaseUom)}` : '', loose ? `${qn(loose)} ${uom(it.issueUom)}` : ''].filter(Boolean).join(' + ') || `0 ${uom(it.issueUom)}`;
  }
  function expiryTag(d) {
    if (!d) return '';
    const days = Math.round((new Date(d + 'T00:00:00') - new Date(H.today() + 'T00:00:00')) / 86400000);
    if (days < 0) return '<span class="tag danger">expired</span>';
    if (days <= 90) return `<span class="tag warn" title="${esc(H.fmtDate(d))}">expires in ${days} day${days === 1 ? '' : 's'}</span>`;
    return '';
  }
  function fillStores(sel, stores, key, opts) {
    const o = opts || {};
    const saved = key ? store.get(key, '') : '';
    sel.innerHTML = (o.allLabel ? `<option value="">${esc(o.allLabel)}</option>` : '') + stores.map((s) => `<option value="${s.id}">${esc(s.name)}</option>`).join('');
    if (saved && stores.some((s) => String(s.id) === String(saved))) sel.value = String(saved);
    if (key) sel.addEventListener('change', () => { try { store.set(key, sel.value); } catch { /* ignore */ } });
    return sel.value;
  }
  function itemSearch(input, onPick, opts) {
    const o = opts || {};
    return H.emr.typeahead(input, {
      width: 560, minChars: 2,
      fetch: (q) => H.api.get('/api/scm/items?limit=30&q=' + encodeURIComponent(q) + (o.categoryId ? '&categoryId=' + o.categoryId : '')),
      render: (it) => `<span style="display:block"><b>${esc(it.name)}</b> <span class="sub">${esc(it.code)}</span></span>
        <span class="sub" style="display:block">${esc([it.genericName, it.manufacturerName, it.packSize > 1 ? `${uom(it.purchaseUom)} of ${it.packSize} ${uom(it.issueUom)}` : uom(it.issueUom), 'GST ' + it.gstPercent + '%'].filter(Boolean).join(' · '))}</span>`,
      onPick, emptyText: 'No item matches. Add it in the item master first.'
    });
  }
  /*
   * opts: { title, label, placeholder, q, head: ['Name', ...] (a header ending in ' n' is right-aligned),
   *         row(r) -> '<td>..</td>...', load({ q, all }) -> Promise<rows>, what: 'store' }
   */
  async function findRecord(o) {
    const { $, ui } = H;
    const head = o.head.map((h) => (h.endsWith(' n') ? `<th class="n">${esc(h.slice(0, -2))}</th>` : `<th>${esc(h)}</th>`)).join('');
    const cols = o.head.length;
    const d = ui.dialog({ title: o.title, wide: true, body: `
      <div class="find-tools two">
        <div class="field"><label for="f-q">${esc(o.label)}</label><input id="f-q" type="search" autocomplete="off" placeholder="${esc(o.placeholder || '')}" value="${esc(o.q || '')}"></div>
        <label class="check"><input type="checkbox" id="f-all"> Show inactive</label>
      </div>
      <div class="find-list"><table class="grid"><thead><tr>${head}</tr></thead><tbody id="f-rows"><tr><td colspan="${cols}" class="sub">Loading…</td></tr></tbody></table></div>
      <p class="help" style="margin:6px 0 0">↑ ↓ to move, Enter or double-click to open the ${esc(o.what || 'record')} for changes.</p>`,
      buttons: [{ label: 'Cancel', value: 'close' }, { label: 'Open for changes', value: 'ok', primary: true }] });
    d.classList.add('find');
    let rows = [], sel = 0, seq = 0;
    const draw = () => {
      $('#f-rows', d).innerHTML = rows.length ? rows.map((r, n) => `<tr class="clickable ${n === sel ? 'sel' : ''}" data-n="${n}">${o.row(r)}</tr>`).join('')
        : `<tr><td colspan="${cols}" class="sub">Nothing matches.</td></tr>`;
      const tr = $('#f-rows tr.sel', d); if (tr) tr.scrollIntoView({ block: 'nearest' });
    };
    const load = async () => {
      const my = ++seq;
      try { const r = await o.load({ q: $('#f-q', d).value.trim(), all: $('#f-all', d).checked }); if (my === seq) { rows = r; sel = 0; draw(); } }
      catch (e) { ui.toast(e.message, 'error'); }
    };
    $('#f-q', d).addEventListener('input', H.debounce(load, 200));
    $('#f-all', d).addEventListener('change', load);
    $('#f-rows', d).addEventListener('click', (e) => { const tr = e.target.closest('[data-n]'); if (tr) { sel = Number(tr.dataset.n); draw(); } });
    $('#f-rows', d).addEventListener('dblclick', (e) => { const tr = e.target.closest('[data-n]'); if (tr) { sel = Number(tr.dataset.n); d.close('ok'); } });
    d.addEventListener('keydown', (e) => {
      if (e.key === 'ArrowDown') { e.preventDefault(); sel = Math.min(rows.length - 1, sel + 1); draw(); }
      else if (e.key === 'ArrowUp') { e.preventDefault(); sel = Math.max(0, sel - 1); draw(); }
      else if (e.key === 'Enter' && e.target.id === 'f-q') { e.preventDefault(); if (rows.length) d.close('ok'); }
    });
    d.beforeClose = (v) => (v !== 'ok' || rows[sel] ? true : (ui.toast('Choose one from the list', 'error'), false));
    setTimeout(() => { $('#f-q', d).focus(); load(); }, 30);
    return (await d.result) === 'ok' && rows[sel] ? rows[sel] : null;
  }
  function masterMode(rec) {
    const m = document.getElementById('mode'); if (!m) return;
    m.textContent = rec ? 'Editing' : 'New'; m.className = 'mode ' + (rec ? 'edit' : 'new');
  }
  H.scm = { STORE_TYPES, ITEM_TYPES, GST_RATES, uom, num, qn, money, qtyText, expiryTag, fillStores, itemSearch, findRecord, masterMode };
})();
