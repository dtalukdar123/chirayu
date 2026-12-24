/* Change 096: shared bits for the store movement screens (indent, issue, receive, department return, stock count). */
(function () {
  'use strict';
  const H = window.HMIS;
  const { $, esc, api, ui } = H;
  const KEY = 'hmis.scmStore';

  /** Fills a store <select> with the stores this user works in; remembers the choice. Returns the list. */
  async function storePicker(sel, onChange) {
    let list = [];
    try { list = await api.get('/api/scm/stores/mine'); } catch (e) { ui.toast(e.message, 'error'); }
    sel.innerHTML = list.map((s) => `<option value="${s.id}">${esc(s.name)}</option>`).join('');
    const want = Number(new URLSearchParams(location.search).get('storeId')) || H.store.get(KEY, null);
    if (want && list.some((s) => s.id === want)) sel.value = String(want);
    if (!list.length) ui.toast('You are not assigned to any store. Ask the administrator to add you in the store master.', 'error');
    sel.addEventListener('change', () => { H.store.set(KEY, Number(sel.value)); if (onChange) onChange(); });
    return list;
  }

  const qty = (n) => Number(n || 0).toLocaleString('en-IN', { maximumFractionDigits: 3 });
  const money = (n) => '₹' + Number(n || 0).toLocaleString('en-IN', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
  const exp = (d) => (d ? H.fmtDate(String(d).slice(0, 10)) : '');
  const ST = { SUBMITTED: 'Waiting', PARTIAL: 'Part issued', ISSUED: 'Issued', CLOSED: 'Closed short', CANCELLED: 'Cancelled', SENT: 'In transit', RECEIVED: 'Received', SHORT: 'Received short', OPEN: 'Counting', POSTED: 'Posted' };
  const tag = (s) => `<span class="mv-st ${esc(s)}">${esc(ST[s] || s)}</span>`;

  /** Prints an issue or return slip (A4) for signatures. */
  function printSlip(t) {
    const h = t.head;
    const rows = t.lines.map((l, i) => `<tr><td>${i + 1}</td><td>${esc(l.itemName)}</td><td>${esc(l.batchNo || '')}</td><td>${esc(exp(l.expiry))}</td>
      <td class="n">${qty(l.qty)} ${esc(l.uom || '')}</td><td class="n">${l.receivedQty != null ? qty(l.receivedQty) : ''}</td><td class="n">${money(l.qty * l.unitCost)}</td>${h.kind === 'RETURN' ? `<td>${esc(l.reason || '')}</td>` : ''}</tr>`).join('');
    const html = `<!doctype html><html><head><meta charset="utf-8"><title>${esc(h.transferNo)}</title><style>
      @page { size: A4 portrait; margin: 12mm; } body { font: 10pt/1.4 Arial, sans-serif; color: #000; margin: 0; }
      .t { text-align: center; font-weight: 700; margin: 3mm 0; border-top: 1px solid #000; border-bottom: 1px solid #000; padding: 1mm 0; letter-spacing: .06em; }
      .meta { display: grid; grid-template-columns: 1fr 1fr; gap: 1mm 8mm; } table { width: 100%; border-collapse: collapse; margin-top: 4mm; }
      th, td { border: 1px solid #999; padding: 1mm 1.5mm; vertical-align: top; } th { background: #eee; text-align: left; } .n { text-align: right; white-space: nowrap; }
      .sign { margin-top: 18mm; display: flex; justify-content: space-between; }
    </style></head><body>
      ${H.brand.printHeader({ sub: '' })}
      <div class="t">${h.kind === 'RETURN' ? 'STOCK RETURN SLIP' : 'STOCK ISSUE SLIP'}</div>
      <div class="meta"><div>No: <b>${esc(h.transferNo)}</b></div><div>Date: ${esc(H.fmtDateTime(h.sentAt))}</div>
        <div>From: <b>${esc(h.fromStore)}</b></div><div>To: <b>${esc(h.toStore)}</b></div>
        ${h.indentNo ? `<div>Against indent: ${esc(h.indentNo)}</div>` : ''}${h.remarks ? `<div style="grid-column:1/-1">Remarks: ${esc(h.remarks)}</div>` : ''}</div>
      <table><thead><tr><th>#</th><th>Item</th><th>Batch</th><th>Expiry</th><th class="n">Sent</th><th class="n">Received</th><th class="n">Value</th>${h.kind === 'RETURN' ? '<th>Why</th>' : ''}</tr></thead><tbody>${rows}</tbody></table>
      <p>Total value (cost): <b>${money(h.totalValue)}</b></p>
      <div class="sign"><span>Sent by: ${esc(h.sentBy)}</span><span>Received by: ${esc(h.receivedBy || '')}</span></div>
    </body></html>`;
    const f = document.createElement('iframe');
    f.style.cssText = 'position:fixed;right:0;bottom:0;width:0;height:0;border:0';
    document.body.appendChild(f);
    f.contentDocument.open(); f.contentDocument.write(html); f.contentDocument.close();
    H.brand.afterImages(f.contentDocument, () => { try { f.contentWindow.focus(); f.contentWindow.print(); } catch { /* blocked */ } setTimeout(() => f.remove(), 1000); });
  }

  /** The common look: a list on the left, details on the right. */
  const css = `.mv { display: grid; grid-template-columns: 400px 1fr; gap: 14px; align-items: start; } @media (max-width: 1100px) { .mv { grid-template-columns: 1fr; } }
    .mv-bar { display: flex; gap: 8px; align-items: flex-end; flex-wrap: wrap; margin-bottom: 10px; } .mv-bar .field { margin: 0; }
    .mv-list { display: flex; flex-direction: column; gap: 6px; }
    .mv-i { text-align: left; border: 1px solid var(--line); border-radius: 10px; padding: 8px 10px; background: var(--surface); cursor: pointer; font: inherit; color: inherit; }
    .mv-i.on { border-color: var(--primary); box-shadow: 0 0 0 2px var(--primary-tint); }
    .mv-i.urgent { border-left: 4px solid #b42318; }
    .sub { display: block; color: var(--ink-3); font-size: var(--fs-xs); } .n { text-align: right; font-variant-numeric: tabular-nums; }
    td input.q { width: 84px; text-align: right; } td input.nt { width: 100%; min-width: 120px; }
    .mv-st { display: inline-block; padding: 1px 8px; border-radius: 10px; font-size: var(--fs-xs); font-weight: 600; background: #f1f1f1; color: #555; }
    .mv-st.SUBMITTED, .mv-st.SENT, .mv-st.OPEN { background: #fff4e5; color: #b45309; } .mv-st.PARTIAL { background: #eef2ff; color: #3730a3; }
    .mv-st.ISSUED, .mv-st.RECEIVED, .mv-st.POSTED { background: #e7f6ec; color: #1b7a3d; } .mv-st.SHORT, .mv-st.CANCELLED { background: #fdecec; color: #b42318; }
    .mv-hits { position: absolute; z-index: 20; left: 0; right: 0; top: 100%; background: var(--surface); border: 1px solid var(--line-strong); border-radius: var(--r-md); box-shadow: 0 8px 24px rgba(0,0,0,.12); max-height: 340px; overflow: auto; }
    .mv-hit { padding: 6px 10px; cursor: pointer; border-bottom: 1px solid var(--line); display: grid; grid-template-columns: minmax(0, 1fr) auto; gap: 8px; } .mv-hit:hover, .mv-hit.on { background: var(--primary-tint); }
    .mv-find { position: relative; }`;
  const st = document.createElement('style'); st.textContent = css; document.head.appendChild(st);

  /** A search box with a drop-down of results. fetch(q) → rows; row(r) → html; pick(r). */
  function finder(input, box, fetch, row, pick) {
    let hits = [], act = 0, timer = null;
    const draw = () => { box.innerHTML = hits.map((h, i) => `<div class="mv-hit ${i === act ? 'on' : ''}" data-i="${i}">${row(h)}</div>`).join('') || '<div class="mv-hit"><span>Nothing found</span></div>'; box.hidden = false; };
    input.addEventListener('input', () => {
      clearTimeout(timer);
      const q = input.value.trim();
      if (q.length < 2) { box.hidden = true; return; }
      timer = setTimeout(async () => { try { hits = await fetch(q); act = 0; draw(); } catch (e) { ui.toast(e.message, 'error'); } }, 250);
    });
    input.addEventListener('keydown', (e) => {
      if (box.hidden) return;
      if (e.key === 'ArrowDown') { e.preventDefault(); act = Math.min(hits.length - 1, act + 1); draw(); }
      else if (e.key === 'ArrowUp') { e.preventDefault(); act = Math.max(0, act - 1); draw(); }
      else if (e.key === 'Enter' && hits[act]) { e.preventDefault(); box.hidden = true; input.value = ''; pick(hits[act]); }
      else if (e.key === 'Escape') box.hidden = true;
    });
    box.addEventListener('click', (e) => { const r = e.target.closest('[data-i]'); if (r) { box.hidden = true; input.value = ''; pick(hits[Number(r.dataset.i)]); } });
    document.addEventListener('click', (e) => { if (!e.target.closest('.mv-find')) box.hidden = true; });
  }

  /* The SCM_RETURN_REASON list (database change 096); the server checks the code. */
  const RETURN_REASONS = [{ code: 'EXCESS', name: 'Excess / not needed' }, { code: 'NEAR_EXPIRY', name: 'Near expiry' }, { code: 'EXPIRED', name: 'Expired' },
    { code: 'DAMAGED', name: 'Damaged' }, { code: 'RECALL', name: 'Recalled by the maker' }, { code: 'OTHER', name: 'Other' }];

  H.scmMoves = { RETURN_REASONS, storePicker, qty, money, exp, tag, printSlip, finder, ST };
})();
