/*
 * HRMS part 3 — payroll (change 101): shared pieces for the salary, payroll, payslip, statutory, loan and reimbursement screens.
 *   HMIS.pay.setup()            GET /api/hr/pay/setup
 *   HMIS.pay.money(n), .words(n), .monthName('2026-11')
 *   HMIS.pay.slipHtml(x)        a payslip (from GET /api/hr/pay/slip) as printable HTML
 *   HMIS.pay.printSlips(list)   prints one or more payslips, one to a page
 */
(function () {
  'use strict';
  const H = window.HMIS;
  const { esc, api } = H;
  let cache = null;
  const money = (n) => '₹' + Number(n || 0).toLocaleString('en-IN', { minimumFractionDigits: 0, maximumFractionDigits: 2 });
  const n0 = (n) => Number(n || 0).toLocaleString('en-IN', { maximumFractionDigits: 2 });
  const MON = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December'];
  const monthName = (m) => (m ? `${MON[Number(m.slice(5, 7)) - 1]} ${m.slice(0, 4)}` : '');
  function words(amount) {
    const ones = ['', 'one', 'two', 'three', 'four', 'five', 'six', 'seven', 'eight', 'nine', 'ten', 'eleven', 'twelve', 'thirteen', 'fourteen', 'fifteen', 'sixteen', 'seventeen', 'eighteen', 'nineteen'];
    const tens = ['', '', 'twenty', 'thirty', 'forty', 'fifty', 'sixty', 'seventy', 'eighty', 'ninety'];
    const two = (n) => (n < 20 ? ones[n] : tens[Math.floor(n / 10)] + (n % 10 ? '-' + ones[n % 10] : ''));
    const three = (n) => (n >= 100 ? ones[Math.floor(n / 100)] + ' hundred' + (n % 100 ? ' ' + two(n % 100) : '') : two(n));
    let n = Math.floor(Math.abs(amount || 0));
    if (n === 0) return 'Zero rupees only';
    const parts = [];
    const crore = Math.floor(n / 1e7); n %= 1e7; const lakh = Math.floor(n / 1e5); n %= 1e5; const th = Math.floor(n / 1e3); n %= 1e3;
    if (crore) parts.push(three(crore) + ' crore'); if (lakh) parts.push(two(lakh) + ' lakh'); if (th) parts.push(two(th) + ' thousand'); if (n) parts.push(three(n));
    const s = parts.join(' ') + ' rupees only';
    return s.charAt(0).toUpperCase() + s.slice(1);
  }
  const setup = async (fresh) => { if (!cache || fresh) cache = await api.get('/api/hr/pay/setup'); return cache; };

  function slipHtml(x) {
    const s = x.slip, earn = x.lines.filter((l) => l.kind === 'EARN'), ded = x.lines.filter((l) => l.kind === 'DED'), er = x.lines.filter((l) => l.kind === 'ER');
    const rows = Math.max(earn.length, ded.length);
    const cell = (l) => (l ? `<td>${esc(l.name)}</td><td class="n">${l.source === 'COMP' && l.rate !== l.amount ? `<small>${n0(l.rate)}</small> ` : ''}${n0(l.amount)}</td>` : '<td></td><td></td>');
    return `<div class="slip"><div class="lh"><b>${esc(H.config.hospitalName)}</b><div>Payslip for ${esc(monthName(s.month))}</div></div>
      <table class="info"><tr><td>Name</td><td><b>${esc(s.name)}</b></td><td>Employee code</td><td>${esc(s.code)}</td></tr>
        <tr><td>Designation</td><td>${esc(s.designation || '')}</td><td>Department</td><td>${esc(s.department || '')}</td></tr>
        <tr><td>Date of joining</td><td>${esc(H.fmtDate(s.joined))}</td><td>Days paid</td><td>${n0(s.paidDays)} of ${s.daysInMonth}${s.lopDays ? ` (${n0(s.lopDays)} unpaid)` : ''}</td></tr>
        <tr><td>UAN</td><td>${esc(s.uan || '—')}</td><td>ESI no.</td><td>${esc(s.esiNo || '—')}</td></tr>
        <tr><td>PAN</td><td>${esc(s.pan || '—')}</td><td>Paid by</td><td>${s.payMode === 'BANK' ? `${esc(s.bankName || 'Bank')} ${esc(s.account || '')}` : esc(s.payMode === 'CHEQUE' ? 'Cheque' : 'Cash')}</td></tr></table>
      <table class="pay"><thead><tr><th>Earnings</th><th class="n">₹</th><th>Deductions</th><th class="n">₹</th></tr></thead><tbody>
        ${Array.from({ length: rows }, (_, i) => `<tr>${cell(earn[i])}${cell(ded[i])}</tr>`).join('')}</tbody>
        <tfoot><tr><td>Total earnings</td><td class="n">${n0(s.earnings)}</td><td>Total deductions</td><td class="n">${n0(s.deductions)}</td></tr></tfoot></table>
      <div class="net">Net pay <b>${money(s.net)}</b><div>${esc(words(s.net))}</div></div>
      ${er.length ? `<div class="er">Paid by the hospital besides your salary: ${er.map((l) => `${esc(l.name)} ${money(l.amount)}`).join(' · ')}</div>` : ''}
      ${s.remarks ? `<div class="er">${esc(s.remarks)}</div>` : ''}
      <div class="ft">This is a computer-made payslip and needs no signature.${s.runStatus === 'DRAFT' ? ' <b>DRAFT — not final.</b>' : ''}</div></div>`;
  }
  const SLIP_CSS = `@page{size:A4;margin:14mm}body{font:10pt Arial,sans-serif;color:#000}.slip{page-break-after:always}.lh{text-align:center;border-bottom:2px solid #000;padding-bottom:6px;margin-bottom:8px}.lh b{font-size:14pt}
    table{width:100%;border-collapse:collapse}.info td{padding:2px 4px}.info td:nth-child(odd){color:#444;width:18%}.pay{margin-top:8px}.pay th,.pay td{border:1px solid #999;padding:3px 6px;text-align:left}.pay .n{text-align:right;white-space:nowrap}
    .pay small{color:#777}.pay tfoot td{font-weight:bold;background:#f2f2f2}.net{margin-top:8px;font-size:12pt;border:1px solid #000;padding:6px}.net div{font-size:9pt}.er{margin-top:6px;font-size:9pt;color:#333}.ft{margin-top:14px;font-size:8.5pt;color:#555}`;
  function printSlips(list) {
    const w = window.open('', '_blank', 'width=900,height=900');
    if (!w) { H.ui.toast('Allow pop-ups to print', 'error'); return; }
    w.document.write(`<!doctype html><html><head><meta charset="utf-8"><title>Payslip</title><style>${SLIP_CSS}</style></head><body>${list.map(slipHtml).join('')}<script>window.onload=function(){window.print()}<\/script></body></html>`);
    w.document.close();
  }
  H.pay = { setup, money, n0, words, monthName, slipHtml, printSlips, SLIP_CSS };
})();
