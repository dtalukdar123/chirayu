/* Change 097: shared bits for the purchase screens: status tags, the PO view and the printed PO, GRN and debit note. */
(function () {
  'use strict';
  const H = window.HMIS;
  const { esc, api } = H;
  const M = H.scmMoves;
  const ST = { DRAFT: 'Draft', PENDING: 'Waiting for approval', APPROVED: 'Approved', PARTIAL: 'Part received', RECEIVED: 'Received', CLOSED: 'Closed short', CANCELLED: 'Cancelled' };
  const CLS = { DRAFT: 'OPEN', PENDING: 'SUBMITTED', APPROVED: 'PARTIAL', PARTIAL: 'SENT', RECEIVED: 'RECEIVED', CLOSED: 'CANCELLED', CANCELLED: 'CANCELLED' };
  const tag = (s) => `<span class="mv-st ${CLS[s] || ''}">${esc(ST[s] || s)}</span>`;
  const P = { ST, tag, facility: null, facilityState: null, levels: [] };

  P.init = async function () {
    try { const s = await api.get('/api/scm/purchase-setup'); P.facility = s.facility || {}; P.facilityState = P.facility.stateCode || null; P.levels = s.levels || []; } catch { /* optional */ }
  };

  /** The PO's details for a side panel. */
  P.poView = function (p) {
    const h = p.head;
    const gst = h.interState ? `IGST ${M.money(h.gstAmount)}` : `CGST ${M.money(h.gstAmount / 2)} · SGST ${M.money(h.gstAmount / 2)}`;
    return `<div style="display:flex;gap:8px;align-items:center;flex-wrap:wrap"><h3 style="margin:0">${esc(h.poNo)}</h3>${tag(h.status)}${p.waitingFor ? `<span class="help">with ${esc(p.waitingFor)}</span>` : ''}</div>
      <p class="help" style="margin:4px 0 8px"><b>${esc(h.vendorName)}</b>${h.vendorGstin ? ' · GSTIN ' + esc(h.vendorGstin) : ''} · deliver to ${esc(h.storeName)}${h.deliveryBy ? ' by ' + esc(H.fmtDate(h.deliveryBy)) : ''}
        <br>Made ${esc(H.fmtDateTime(h.createdAt))} by ${esc(h.createdBy)}${h.paymentTerms ? ' · ' + esc(h.paymentTerms) : ''}${h.remarks ? '<br>' + esc(h.remarks) : ''}
        ${h.rejectNote ? `<br><b>Sent back:</b> ${esc(h.rejectNote)}` : ''}${h.closedAt ? `<br>${esc(ST[h.status])} by ${esc(h.closedBy)}: ${esc(h.closeReason || '')}` : ''}</p>
      <div class="table-wrap"><table class="data"><thead><tr><th>Item</th><th class="n">Qty</th><th class="n">Free</th><th class="n">Rate</th><th class="n">Disc</th><th class="n">GST</th><th class="n">Amount</th><th class="n">Received</th></tr></thead><tbody>
      ${p.lines.map((l) => `<tr><td><b>${esc(l.itemName)}</b><span class="sub">${esc(l.purchaseUom)} of ${l.packSize}${l.prNo ? ' · ' + esc(l.prNo) : ''}</span></td><td class="n">${M.qty(l.qty)}</td><td class="n">${l.freeQty ? M.qty(l.freeQty) : ''}</td>
        <td class="n">${M.money(l.rate)}</td><td class="n">${l.discountPercent ? Number(l.discountPercent) + '%' : ''}</td><td class="n">${Number(l.gstPercent)}%</td><td class="n">${M.money(l.amount)}</td>
        <td class="n">${M.qty(l.receivedQty)}${l.receivedFree ? ' +' + M.qty(l.receivedFree) : ''}</td></tr>`).join('')}</tbody></table></div>
      <p style="text-align:right;margin:6px 0">Taxable ${M.money(h.taxableAmount)} · ${gst} · <b>PO value ${M.money(h.netAmount)}</b></p>
      ${p.levels && p.levels.length ? `<p class="help">Approval: ${p.levels.map((l) => { const a = (p.approvals || []).find((x) => x.levelNo === l.levelNo && !x.superseded && x.decision === 'APPROVED'); return `${esc(l.name)} ${a ? '✓ ' + esc(a.decidedBy) : '…'}`; }).join(' → ')}</p>` : ''}
      ${(p.approvals || []).filter((a) => a.superseded || a.decision === 'REJECTED').length ? `<p class="help">${p.approvals.filter((a) => a.superseded || a.decision === 'REJECTED').map((a) => `${esc(a.levelName)}: ${esc(a.decision.toLowerCase())} by ${esc(a.decidedBy)} ${esc(H.fmtDateTime(a.decidedAt))}${a.note ? ' (' + esc(a.note) + ')' : ''}`).join('<br>')}</p>` : ''}
      ${(p.grns || []).length ? `<p class="help">Received: ${p.grns.map((g) => `<a href="grn.html?id=${g.id}">${esc(g.grnNo)}</a> (invoice ${esc(g.invoiceNo)}, ${M.money(g.netAmount)})`).join(' · ')}</p>` : ''}`;
  };

  function printDoc(title, body) {
    const f = P.facility || {};
    const html = `<!doctype html><html><head><meta charset="utf-8"><title>${esc(title)}</title><style>
      @page { size: A4 portrait; margin: 12mm; } body { font: 9.5pt/1.4 Arial, sans-serif; color: #000; margin: 0; }
      .t { text-align: center; font-weight: 700; margin: 3mm 0; border-top: 1px solid #000; border-bottom: 1px solid #000; padding: 1mm 0; letter-spacing: .06em; }
      .two { display: grid; grid-template-columns: 1fr 1fr; gap: 4mm; } .box { border: 1px solid #999; padding: 2mm; }
      table { width: 100%; border-collapse: collapse; margin-top: 3mm; } th, td { border: 1px solid #999; padding: 1mm 1.5mm; vertical-align: top; } th { background: #eee; text-align: left; }
      .n { text-align: right; white-space: nowrap; } .tot { width: 50%; margin-left: auto; } .sign { margin-top: 16mm; display: flex; justify-content: space-between; } .s { font-size: 8pt; color: #333; }
    </style></head><body>${H.brand.printHeader({ sub: [f.gstin ? 'GSTIN ' + esc(f.gstin) : '', f.drugLicence ? 'DL ' + esc(f.drugLicence) : ''].filter(Boolean).join(' · ') })}${body}</body></html>`;
    const fr = document.createElement('iframe');
    fr.style.cssText = 'position:fixed;right:0;bottom:0;width:0;height:0;border:0';
    document.body.appendChild(fr);
    fr.contentDocument.open(); fr.contentDocument.write(html); fr.contentDocument.close();
    H.brand.afterImages(fr.contentDocument, () => { try { fr.contentWindow.focus(); fr.contentWindow.print(); } catch { /* blocked */ } setTimeout(() => fr.remove(), 1000); });
  }

  P.printPo = function (p) {
    const h = p.head;
    const rows = p.lines.map((l, i) => `<tr><td>${i + 1}</td><td>${esc(l.itemName)}${l.hsn ? `<div class="s">HSN ${esc(l.hsn)}</div>` : ''}</td><td>${esc(l.purchaseUom)} of ${l.packSize}</td><td class="n">${M.qty(l.qty)}</td>
      <td class="n">${l.freeQty ? M.qty(l.freeQty) : ''}</td><td class="n">${Number(l.rate).toFixed(2)}</td><td class="n">${l.discountPercent ? Number(l.discountPercent) + '%' : ''}</td><td class="n">${Number(l.gstPercent)}%</td>
      <td class="n">${Number(l.amount).toFixed(2)}</td></tr>`).join('');
    const appr = (p.approvals || []).filter((a) => a.decision === 'APPROVED' && !a.superseded);
    printDoc(h.poNo, `<div class="t">PURCHASE ORDER${h.status === 'DRAFT' || h.status === 'PENDING' ? ' (NOT APPROVED)' : ''}</div>
      <div class="two"><div class="box"><b>To:</b> ${esc(h.vendorName)}<br>${esc([h.vendorAddress, h.vendorCity].filter(Boolean).join(', '))}${h.vendorGstin ? '<br>GSTIN ' + esc(h.vendorGstin) : ''}${h.vendorDl ? '<br>DL ' + esc(h.vendorDl) : ''}${h.vendorMobile ? '<br>' + esc(h.vendorMobile) : ''}</div>
        <div class="box">PO no: <b>${esc(h.poNo)}</b><br>Date: ${esc(H.fmtDate(String(h.approvedAt || h.createdAt).slice(0, 10)))}<br>Deliver to: ${esc(h.storeName)}${h.deliveryBy ? '<br>Delivery by: ' + esc(H.fmtDate(h.deliveryBy)) : ''}${h.paymentTerms ? '<br>Payment: ' + esc(h.paymentTerms) : ''}</div></div>
      <table><thead><tr><th>#</th><th>Item</th><th>Pack</th><th class="n">Qty</th><th class="n">Free</th><th class="n">Rate</th><th class="n">Disc</th><th class="n">GST</th><th class="n">Amount</th></tr></thead><tbody>${rows}</tbody></table>
      <table class="tot"><tr><td>Gross</td><td class="n">${Number(h.grossAmount).toFixed(2)}</td></tr>${h.discountAmount ? `<tr><td>Discount</td><td class="n">-${Number(h.discountAmount).toFixed(2)}</td></tr>` : ''}
        <tr><td>Taxable</td><td class="n">${Number(h.taxableAmount).toFixed(2)}</td></tr>${h.interState ? `<tr><td>IGST</td><td class="n">${Number(h.gstAmount).toFixed(2)}</td></tr>` : `<tr><td>CGST</td><td class="n">${(h.gstAmount / 2).toFixed(2)}</td></tr><tr><td>SGST</td><td class="n">${(h.gstAmount / 2).toFixed(2)}</td></tr>`}
        ${h.roundOff ? `<tr><td>Round off</td><td class="n">${Number(h.roundOff).toFixed(2)}</td></tr>` : ''}<tr><td><b>Total</b></td><td class="n"><b>${Number(h.netAmount).toFixed(2)}</b></td></tr></table>
      ${H.billing && H.billing.words ? `<p><i>${esc(H.billing.words(h.netAmount))}</i></p>` : ''}
      ${h.remarks ? `<p>Instructions: ${esc(h.remarks)}</p>` : ''}
      <p class="s">Please quote the PO number on your invoice. Supply batch-wise with expiry and MRP printed; short-expiry stock (under 6 months) may be refused.</p>
      <div class="sign"><span>Prepared by: ${esc(h.createdBy)}</span><span>${appr.length ? 'Approved by: ' + appr.map((a) => esc(a.decidedBy) + ' (' + esc(a.levelName) + ')').join(', ') : 'Authorised signatory'}</span></div>`);
  };

  P.printGrn = function (g) {
    const h = g.head;
    const rows = g.lines.map((l, i) => `<tr><td>${i + 1}</td><td>${esc(l.itemName)}</td><td>${esc(l.batchNo || '')}</td><td>${l.expiry ? esc(H.fmtDate(String(l.expiry).slice(0, 10))) : ''}</td>
      <td class="n">${M.qty(l.qty)}${l.freeQty ? ' + ' + M.qty(l.freeQty) : ''}</td><td class="n">${Number(l.rate).toFixed(2)}</td><td class="n">${Number(l.mrpPerPack).toFixed(2)}</td><td class="n">${Number(l.gstPercent)}%</td><td class="n">${Number(l.amount).toFixed(2)}</td></tr>`).join('');
    printDoc(h.grnNo, `<div class="t">GOODS RECEIPT NOTE</div>
      <div class="two"><div class="box">Vendor: <b>${esc(h.vendorName)}</b>${h.vendorGstin ? '<br>GSTIN ' + esc(h.vendorGstin) : ''}<br>Invoice ${esc(h.invoiceNo)} of ${esc(H.fmtDate(h.invoiceDate))}: ${Number(h.invoiceAmount).toFixed(2)}</div>
        <div class="box">GRN no: <b>${esc(h.grnNo)}</b><br>Date: ${esc(H.fmtDateTime(h.receivedAt))}<br>PO: ${esc(h.poNo)}<br>Store: ${esc(h.storeName)}</div></div>
      <table><thead><tr><th>#</th><th>Item</th><th>Batch</th><th>Expiry</th><th class="n">Qty + free</th><th class="n">Rate</th><th class="n">MRP</th><th class="n">GST</th><th class="n">Amount</th></tr></thead><tbody>${rows}</tbody></table>
      <table class="tot"><tr><td>Taxable</td><td class="n">${Number(h.taxableAmount).toFixed(2)}</td></tr><tr><td>GST</td><td class="n">${Number(h.gstAmount).toFixed(2)}</td></tr>
        <tr><td><b>Net</b></td><td class="n"><b>${Number(h.netAmount).toFixed(2)}</b></td></tr><tr><td>Invoice</td><td class="n">${Number(h.invoiceAmount).toFixed(2)}</td></tr>
        ${Math.abs(h.invoiceAmount - h.netAmount) >= 0.01 ? `<tr><td>Difference</td><td class="n">${(h.invoiceAmount - h.netAmount).toFixed(2)}</td></tr>` : ''}</table>
      ${h.remarks ? `<p>${esc(h.remarks)}</p>` : ''}<div class="sign"><span>Received by: ${esc(h.receivedBy)}</span><span>Checked by</span><span>Store in-charge</span></div>`);
  };

  P.printReturn = function (r) {
    const h = r.head;
    const rows = r.lines.map((l, i) => `<tr><td>${i + 1}</td><td>${esc(l.itemName)}</td><td>${esc(l.batchNo || '')}</td><td>${l.expiry ? esc(H.fmtDate(String(l.expiry).slice(0, 10))) : ''}</td>
      <td class="n">${M.qty(l.qty)} ${esc(l.issueUom)}</td><td class="n">${Number(l.unitCost).toFixed(2)}</td><td class="n">${Number(l.amount).toFixed(2)}</td><td>${esc(l.reason || '')}${l.invoiceNo ? `<div class="s">inv ${esc(l.invoiceNo)}</div>` : ''}</td></tr>`).join('');
    printDoc(h.returnNo, `<div class="t">PURCHASE RETURN / DEBIT NOTE</div>
      <div class="two"><div class="box">To: <b>${esc(h.vendorName)}</b><br>${esc([h.vendorAddress, h.vendorCity].filter(Boolean).join(', '))}${h.vendorGstin ? '<br>GSTIN ' + esc(h.vendorGstin) : ''}</div>
        <div class="box">Debit note: <b>${esc(h.returnNo)}</b><br>Date: ${esc(H.fmtDateTime(h.createdAt))}<br>From store: ${esc(h.storeName)}</div></div>
      <table><thead><tr><th>#</th><th>Item</th><th>Batch</th><th>Expiry</th><th class="n">Qty</th><th class="n">Cost</th><th class="n">Value</th><th>Why</th></tr></thead><tbody>${rows}</tbody></table>
      <p style="text-align:right"><b>Total value: ${Number(h.amount).toFixed(2)}</b></p><p>Reason: ${esc(h.reason)}</p>
      <div class="sign"><span>Sent by: ${esc(h.createdBy)}</span><span>Received for the vendor</span></div>`);
  };

  H.scmPurchase = P;
})();
