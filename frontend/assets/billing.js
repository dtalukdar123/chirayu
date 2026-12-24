/*
 * Billing helpers shared by the OP bill, bills list and approval screens.
 *   HMIS.billing.money(n), words(n), MODES, paymentEditor(el, opts), printBill(bill)
 */
(function () {
  'use strict';
  const H = window.HMIS;
  const { $, $$, esc } = H;

  const MODES = [
    { code: 'CASH', name: 'Cash', ref: '' },
    { code: 'CARD', name: 'Card', ref: 'Last 4 digits / approval code' },
    { code: 'UPI', name: 'UPI', ref: 'UPI transaction ref.' },
    { code: 'CHEQUE', name: 'Cheque', ref: 'Cheque no. and bank' },
    { code: 'NEFT', name: 'Bank transfer', ref: 'UTR / reference' }
  ];
  const OTHER_MODES = { ADVANCE: 'From the advance', WALLET: 'Plan wallet' };
  /* Card payments also record the card type, bank and terminal (change 094). */
  const CARD_TYPES = [{ code: 'DEBIT', name: 'Debit' }, { code: 'CREDIT', name: 'Credit' }, { code: 'INTL', name: 'International' }, { code: 'PREPAID', name: 'Prepaid' }];
  const cardName = (c) => (CARD_TYPES.find((x) => x.code === c) || { name: c || '' }).name;
  const modeName = (c) => (MODES.find((m) => m.code === c) || { name: OTHER_MODES[c] || c }).name;
  const money = (n) => '₹' + Number(n || 0).toLocaleString('en-IN', { minimumFractionDigits: 2, maximumFractionDigits: 2 });

  /** Rupees in words, Indian style: 1,25,050 -> "One lakh twenty-five thousand fifty rupees only". */
  function words(amount) {
    const ones = ['', 'one', 'two', 'three', 'four', 'five', 'six', 'seven', 'eight', 'nine', 'ten', 'eleven', 'twelve', 'thirteen', 'fourteen', 'fifteen', 'sixteen', 'seventeen', 'eighteen', 'nineteen'];
    const tens = ['', '', 'twenty', 'thirty', 'forty', 'fifty', 'sixty', 'seventy', 'eighty', 'ninety'];
    const two = (n) => (n < 20 ? ones[n] : tens[Math.floor(n / 10)] + (n % 10 ? '-' + ones[n % 10] : ''));
    const three = (n) => (n >= 100 ? ones[Math.floor(n / 100)] + ' hundred' + (n % 100 ? ' ' + two(n % 100) : '') : two(n));
    let n = Math.floor(Math.abs(amount));
    const paise = Math.round((Math.abs(amount) - n) * 100);
    if (n === 0 && !paise) return 'Zero rupees only';
    const parts = [];
    const crore = Math.floor(n / 1e7); n %= 1e7;
    const lakh = Math.floor(n / 1e5); n %= 1e5;
    const thousand = Math.floor(n / 1e3); n %= 1e3;
    if (crore) parts.push(three(crore) + ' crore');
    if (lakh) parts.push(two(lakh) + ' lakh');
    if (thousand) parts.push(two(thousand) + ' thousand');
    if (n) parts.push(three(n));
    let s = parts.join(' ') + (parts.length ? ' rupees' : '');
    if (paise) s += (parts.length ? ' and ' : '') + two(paise) + ' paise';
    s += ' only';
    return s.charAt(0).toUpperCase() + s.slice(1);
  }

  /**
   * Payment rows: mode, amount, reference. opts: { onChange(), allowNone }
   * Returns { list, sum, setAmount(n) (sets the first row), reset(n), error(msg) }
   */
  function paymentEditor(el, opts = {}) {
    const blank = (mode, amount) => ({ mode, amount: amount || 0, reference: '', cardType: 'DEBIT', bankName: '', terminalId: '' });
    let rows = [blank('CASH')];
    el.classList.add('pay-editor');
    const cardRow = (r) => r.mode !== 'CARD' ? '' : `<div class="pay-card">
          <select data-k="cardType" aria-label="Card type">${CARD_TYPES.map((t) => `<option value="${t.code}" ${t.code === r.cardType ? 'selected' : ''}>${t.name}</option>`).join('')}</select>
          <input data-k="bankName" type="text" maxlength="60" value="${esc(r.bankName)}" aria-label="Card bank" placeholder="Bank">
          <input data-k="terminalId" type="text" maxlength="20" value="${esc(r.terminalId)}" aria-label="Card machine" placeholder="Card machine / TID">
        </div>`;
    const draw = () => {
      el.innerHTML = rows.map((r, i) => `<div class="pay-row" data-i="${i}">
          <select data-k="mode" aria-label="Payment mode">${MODES.map((m) => `<option value="${m.code}" ${m.code === r.mode ? 'selected' : ''}>${m.name}</option>`).join('')}</select>
          <input data-k="amount" type="number" min="0" step="0.01" value="${r.amount || ''}" aria-label="Amount" placeholder="0.00">
          ${r.mode === 'CASH' ? '<span></span>' : `<input data-k="reference" type="text" maxlength="60" value="${esc(r.reference)}" aria-label="Reference" placeholder="${esc((MODES.find((m) => m.code === r.mode) || {}).ref)}">`}
          ${rows.length > 1 ? `<button type="button" class="btn btn-ghost btn-sm" data-del title="Remove" aria-label="Remove">${H.icon('trash')}</button>` : '<span></span>'}
          ${cardRow(r)}
        </div>`).join('') + `<div class="pay-tools"><button type="button" class="btn btn-ghost btn-sm" data-add>+ Split payment</button><span class="err" role="alert"></span></div>`;
    };
    el.addEventListener('input', (e) => {
      const row = e.target.closest('[data-i]'); if (!row) return;
      const r = rows[Number(row.dataset.i)], k = e.target.dataset.k;
      r[k] = k === 'amount' ? Number(e.target.value || 0) : e.target.value;
      if (k === 'mode') { if (r.mode === 'CASH') r.reference = ''; draw(); }
      el.classList.remove('invalid');
      if (opts.onChange) opts.onChange();
    });
    el.addEventListener('change', (e) => { if (e.target.dataset.k === 'mode') { const r = rows[Number(e.target.closest('[data-i]').dataset.i)]; r.mode = e.target.value; if (r.mode === 'CASH') r.reference = ''; draw(); if (opts.onChange) opts.onChange(); } });
    el.addEventListener('click', (e) => {
      if (e.target.closest('[data-add]')) { rows.push(blank('UPI')); draw(); const ins = $$('input[data-k="amount"]', el); ins[ins.length - 1].focus(); if (opts.onChange) opts.onChange(); }
      const del = e.target.closest('[data-del]');
      if (del) { rows.splice(Number(del.closest('[data-i]').dataset.i), 1); draw(); if (opts.onChange) opts.onChange(); }
    });
    draw();
    return {
      get list() {
        return rows.filter((r) => Number(r.amount) > 0).map((r) => Object.assign({ mode: r.mode, amount: Math.round(Number(r.amount) * 100) / 100, reference: r.reference.trim() || null },
          r.mode === 'CARD' ? { cardType: r.cardType || null, bankName: r.bankName.trim() || null, terminalId: r.terminalId.trim() || null } : {}));
      },
      get sum() { return Math.round(rows.reduce((a, r) => a + (Number(r.amount) || 0), 0) * 100) / 100; },
      setAmount(n) { rows[0].amount = n; draw(); },
      reset(n) { rows = [blank('CASH', n)]; draw(); },
      error(msg) { el.classList.toggle('invalid', !!msg); $('.err', el).textContent = msg || ''; },
      set disabled(v) { $$('input, select, button', el).forEach((x) => { x.disabled = v || (x.dataset.k === 'reference' && rows[Number(x.closest('[data-i]') && x.closest('[data-i]').dataset.i)]?.mode === 'CASH'); }); }
    };
  }

  /** " (Debit card · HDFC · TID 1234 · ref)" for the receipt line. */
  function payDetail(p) {
    const bits = [p.cardType ? cardName(p.cardType) + ' card' : '', p.bankName || '', p.terminalId ? 'TID ' + p.terminalId : '', p.reference || ''].filter(Boolean);
    return bits.length ? ' (' + esc(bits.join(' · ')) + ')' : '';
  }

  /** Prints an OP bill cum receipt: with the default print template (Studio › Print templates), else the built-in layout. */
  function printBill(b) { return H.print ? H.print.run('OP_BILL', b, () => builtInBill(b)) : builtInBill(b); }

  /** The built-in OP bill cum receipt (A5 portrait), printed from a hidden frame. */
  function builtInBill(b) {
    const age = H.ageFrom(b.dob);
    const active = (b.payments || []).filter((p) => p.status === 'ACTIVE');
    const anyDisc = (b.lines || []).some((l) => l.discountAmount > 0), anyTax = (b.lines || []).some((l) => l.taxAmount > 0);
    const rows = (b.lines || []).map((l) => `<tr><td>${l.lineNo}</td><td>${esc(l.serviceName)}${l.doctorName && !l.visitId ? `<div class="s">Dr ${esc(l.doctorName)}</div>` : ''}${l.visitId && l.tokenNo ? `<div class="s">Token ${esc(l.tokenNo)}</div>` : ''}${l.remarks ? `<div class="s">${esc(l.remarks)}</div>` : ''}</td>
      <td class="n">${l.qty}</td><td class="n">${Number(l.unitPrice).toFixed(2)}</td>${anyDisc ? `<td class="n">${l.discountAmount > 0 ? Number(l.discountAmount).toFixed(2) : ''}</td>` : ''}
      ${anyTax ? `<td class="n">${l.taxAmount > 0 ? Number(l.taxAmount).toFixed(2) : ''}</td>` : ''}<td class="n">${Number(anyDisc || anyTax ? l.netAmount : l.grossAmount).toFixed(2)}</td></tr>`).join('');
    const t = (k, v, strong) => `<tr${strong ? ' class="b"' : ''}><td>${k}</td><td class="n">${v}</td></tr>`;
    const html = `<!doctype html><html><head><meta charset="utf-8"><title>${esc(b.billNo)}</title><style>
      @page { size: A5 portrait; margin: 8mm; }
      body { font: 9.5pt/1.35 Arial, sans-serif; color: #000; margin: 0; }
      h1 { font-size: 12pt; margin: 0; text-align: center; } .sub { text-align: center; font-size: 8.5pt; }
      .t { text-align: center; font-weight: 700; margin: 3mm 0 2mm; border-top: 1px solid #000; border-bottom: 1px solid #000; padding: 1mm 0; letter-spacing: .06em; }
      .meta { display: grid; grid-template-columns: 1fr 1fr; gap: 0 6mm; font-size: 9pt; }
      table { width: 100%; border-collapse: collapse; margin-top: 3mm; font-size: inherit; }
      th, td { padding: 1mm 1.2mm; vertical-align: top; } th { border-bottom: 1px solid #000; text-align: left; font-size: 8.5pt; }
      .n { text-align: right; white-space: nowrap; } .tot { width: 55%; margin-left: auto; } .tot td { padding: .6mm 1.2mm; } .b td { font-weight: 700; border-top: 1px solid #000; }
      .w { margin-top: 2mm; font-style: italic; } .pay { margin-top: 2mm; font-size: 9pt; } .sign { margin-top: 10mm; display: flex; justify-content: space-between; font-size: 8.5pt; }
      .s { font-size: 8pt; color: #333; }
      .cx { border: 2px solid #000; text-align: center; font-weight: 700; padding: 1mm; margin-top: 2mm; }
    </style></head><body>
      ${H.brand.printHeader({ sub: 'Out-patient department' })}
      <div class="t">${b.billType === 'CREDIT' ? 'OP CREDIT BILL' : b.billType === 'FREE' ? 'OP FREE BILL' : 'OP BILL CUM RECEIPT'}</div>
      ${b.status === 'CANCELLED' ? `<div class="cx">CANCELLED on ${esc(H.fmtDateTime(b.cancelledAt))}: ${esc(b.cancelReason || '')}</div>` : ''}
      <div class="meta">
        <div>Bill no: <b>${esc(b.billNo)}</b></div><div>Date: ${esc(H.fmtDateTime(b.billDate))}</div>
        <div>Patient: <b>${esc(b.patientName)}</b></div><div>UHID: ${esc(b.uhid)}</div>
        <div>Age / sex: ${esc([age ? age.text : '', b.gender ? H.lookupName('GENDER', b.gender) : ''].filter(Boolean).join(' / '))}</div><div>Mobile: ${esc(b.mobile || '')}</div>
        ${b.doctorNames ? `<div style="grid-column:1/-1">Doctor: Dr ${esc(b.doctorNames)}</div>` : ''}
        <div style="grid-column:1/-1">Tariff: ${esc(b.tariffName || 'Hospital price')}${b.payerName ? ' · ' + esc(b.payerName) : ''}</div>
        ${b.employeeNo || b.claimNo || b.policyNo ? `<div style="grid-column:1/-1">${[b.employeeNo ? 'Employee no: ' + esc(b.employeeNo) : '', b.claimNo ? 'Claim / auth. no: ' + esc(b.claimNo) : '', b.policyNo ? 'Policy no: ' + esc(b.policyNo) : ''].filter(Boolean).join(' · ')}</div>` : ''}
        ${b.referralType === 'INSIDE' && b.referringDoctorName ? `<div style="grid-column:1/-1">Referred by: Dr ${esc(b.referringDoctorName)}</div>` : b.referralType === 'OUTSIDE' && b.referredBy ? `<div style="grid-column:1/-1">Referred by: ${esc(b.referredBy)}</div>` : ''}
      </div>
      <table><thead><tr><th>#</th><th>Service</th><th class="n">Qty</th><th class="n">Rate</th>${anyDisc ? '<th class="n">Disc.</th>' : ''}${anyTax ? '<th class="n">GST</th>' : ''}<th class="n">Amount</th></tr></thead><tbody>${rows}</tbody></table>
      <table class="tot">
        ${t('Gross amount', Number(b.grossAmount).toFixed(2))}
        ${b.discountAmount > 0 ? t('Discount' + (b.discountReason ? ' (' + esc(b.discountReason) + ')' : ''), '-' + Number(b.discountAmount).toFixed(2)) : ''}
        ${b.taxAmount > 0 ? t('GST', Number(b.taxAmount).toFixed(2)) : ''}
        ${b.roundOff ? t('Round off', Number(b.roundOff).toFixed(2)) : ''}
        ${t('Net amount', Number(b.netAmount).toFixed(2), true)}
        ${t('Paid', Number(b.paidAmount).toFixed(2))}
        ${b.creditAmount > 0 ? t('To be paid by ' + esc(b.payerName || 'the scheme'), Number(b.creditAmount).toFixed(2)) : ''}
        ${b.freeAmount > 0 ? t('Free' + (b.payerName ? ' (' + esc(b.payerName) + ')' : ''), Number(b.freeAmount).toFixed(2)) : ''}
        ${b.dueAmount > 0 ? t('Balance due', Number(b.dueAmount).toFixed(2), true) : ''}
      </table>
      <div class="w">${esc(words(b.paidAmount))} received.</div>
      ${[...new Set(active.map((p) => p.receiptNo))].map((rn) => `<div class="pay">Receipt ${esc(rn)}: ${active.filter((p) => p.receiptNo === rn).map((p) => `${esc(modeName(p.mode))} ${Number(p.amount).toFixed(2)}${payDetail(p)}`).join('; ')}</div>`).join('')}
      <div class="sign"><span>Billed by: ${esc(b.createdBy)}</span><span>Authorised signatory</span></div>
    </body></html>`;
    const f = document.createElement('iframe');
    f.style.cssText = 'position:fixed;right:0;bottom:0;width:0;height:0;border:0';
    document.body.appendChild(f);
    f.contentDocument.open(); f.contentDocument.write(html); f.contentDocument.close();
    H.brand.afterImages(f.contentDocument, () => { try { f.contentWindow.focus(); f.contentWindow.print(); } catch { /* blocked */ } setTimeout(() => f.remove(), 1000); });
  }

  /** Pharmacy OP sale bill (change 095): medicine, batch, expiry, qty, MRP, rate, discount, amount; GST included in MRP. A5 portrait. */
  function printPharmacy(s) {
    const h = s.head, age = H.ageFrom(h.dob);
    const active = (s.payments || []).filter((p) => p.status === 'ACTIVE');
    const exp = (d) => (d ? String(d).slice(5, 7) + '/' + String(d).slice(2, 4) : '');
    const gst = (s.lines || []).reduce((a, l) => a + (l.gstPercent > 0 ? l.amount * l.gstPercent / (100 + l.gstPercent) : 0), 0);
    const rows = (s.lines || []).map((l, i) => `<tr><td>${i + 1}</td><td>${esc(l.itemName)}${l.schedule && l.schedule !== 'OTC' ? ` <span class="s">(Sch ${esc(l.schedule)})</span>` : ''}</td><td>${esc(l.batchNo || '')}</td><td>${esc(exp(l.expiry))}</td>
      <td class="n">${l.qty}${l.returnedQty ? `<div class="s">-${l.returnedQty} back</div>` : ''}</td><td class="n">${Number(l.mrp).toFixed(2)}</td><td class="n">${l.discountPercent ? Number(l.discountPercent) + '%' : ''}</td><td class="n">${Number(l.amount).toFixed(2)}</td></tr>`).join('');
    const t = (k, v, strong) => `<tr${strong ? ' class="b"' : ''}><td>${k}</td><td class="n">${v}</td></tr>`;
    const html = `<!doctype html><html><head><meta charset="utf-8"><title>${esc(h.billNo)}</title><style>
      @page { size: A5 portrait; margin: 8mm; } body { font: 9pt/1.35 Arial, sans-serif; color: #000; margin: 0; }
      .t { text-align: center; font-weight: 700; margin: 3mm 0 2mm; border-top: 1px solid #000; border-bottom: 1px solid #000; padding: 1mm 0; letter-spacing: .06em; }
      .meta { display: grid; grid-template-columns: 1fr 1fr; gap: 0 6mm; } table { width: 100%; border-collapse: collapse; margin-top: 3mm; font-size: inherit; }
      th, td { padding: .8mm 1mm; vertical-align: top; } th { border-bottom: 1px solid #000; text-align: left; font-size: 8pt; } .n { text-align: right; white-space: nowrap; }
      .tot { width: 55%; margin-left: auto; } .b td { font-weight: 700; border-top: 1px solid #000; } .s { font-size: 7.5pt; color: #333; } .w { margin-top: 2mm; font-style: italic; }
      .sign { margin-top: 10mm; display: flex; justify-content: space-between; font-size: 8.5pt; }
    </style></head><body>
      ${H.brand.printHeader({ sub: esc(h.storeName) })}
      <div class="t">${h.billType === 'CREDIT' ? 'PHARMACY CREDIT BILL' : 'PHARMACY BILL CUM RECEIPT'}</div>
      <div class="meta"><div>Bill no: <b>${esc(h.billNo)}</b></div><div>Date: ${esc(H.fmtDateTime(h.billDate))}</div>
        <div>Patient: <b>${esc(h.patientName)}</b></div><div>UHID: ${esc(h.uhid)}</div>
        <div>Age / sex: ${esc([age ? age.text : '', h.gender || ''].filter(Boolean).join(' / '))}</div><div>Mobile: ${esc(h.mobile || '')}</div>
        ${h.prescriber ? `<div style="grid-column:1/-1">Prescribed by: ${esc(h.prescriber)}${h.prescriberRegNo ? ' (Reg. ' + esc(h.prescriberRegNo) + ')' : ''}</div>` : ''}
        ${h.payerName ? `<div style="grid-column:1/-1">${esc(h.payerName)}${h.letterNo ? ' · letter ' + esc(h.letterNo) : ''}</div>` : ''}</div>
      <table><thead><tr><th>#</th><th>Medicine</th><th>Batch</th><th>Exp</th><th class="n">Qty</th><th class="n">MRP</th><th class="n">Disc</th><th class="n">Amount</th></tr></thead><tbody>${rows}</tbody></table>
      <table class="tot">${t('Gross', Number(h.grossAmount).toFixed(2))}${h.discountAmount > 0 ? t('Discount', '-' + Number(h.discountAmount).toFixed(2)) : ''}
        ${h.roundOff ? t('Round off', Number(h.roundOff).toFixed(2)) : ''}${t('Net amount', Number(h.netAmount).toFixed(2), true)}
        ${h.creditAmount > 0 ? t('To be paid by ' + esc(h.payerName || 'the company'), Number(h.creditAmount).toFixed(2)) : ''}${t('Paid', Number(h.paidAmount).toFixed(2))}</table>
      <div class="s">Prices include GST${gst > 0 ? ' (₹' + gst.toFixed(2) + ')' : ''}.</div>
      <div class="w">${esc(words(h.paidAmount))} received.</div>
      ${active.map((p) => `<div class="s">Receipt ${esc(p.receiptNo)}: ${esc(modeName(p.mode))} ${Number(p.amount).toFixed(2)}${payDetail(p)}</div>`).join('')}
      <div class="sign"><span>Billed by: ${esc(h.createdBy)}</span><span>Pharmacist</span></div>
    </body></html>`;
    const f = document.createElement('iframe');
    f.style.cssText = 'position:fixed;right:0;bottom:0;width:0;height:0;border:0';
    document.body.appendChild(f);
    f.contentDocument.open(); f.contentDocument.write(html); f.contentDocument.close();
    H.brand.afterImages(f.contentDocument, () => { try { f.contentWindow.focus(); f.contentWindow.print(); } catch { /* blocked */ } setTimeout(() => f.remove(), 1000); });
  }

  H.billing = { MODES, CARD_TYPES, modeName, cardName, payDetail, money, words, paymentEditor, printBill, printPharmacy };
})();
