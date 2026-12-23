/*
 * Printable patient registration card with a Code 128 (set B) barcode of the UHID.
 * HMIS.card.barcodeSvg(text) -> SVG string
 * HMIS.card.print(patient)   -> fills .reg-card-print on the page and opens the print dialog
 */
(function () {
  'use strict';
  // Bar/space widths for Code 128 values 0..105, then the stop pattern (106).
  const P = ['212222','222122','222221','121223','121322','131222','122213','122312','132212','221213','221312','231212','112232','122132','122231','113222','123122','123221','223211','221132','221231','213212','223112','312131','311222','321122','321221','312212','322112','322211','212123','212321','232121','111323','131123','131321','112313','132113','132311','211313','231113','231311','112133','112331','132131','113123','113321','133121','313121','211331','231131','213113','213311','213131','311123','311321','331121','312113','312311','332111','314111','221411','431111','111224','111422','121124','121421','141122','141221','112214','112412','122114','122411','142112','142211','241211','221114','413111','241112','134111','111242','121142','121241','114212','124112','124211','411212','421112','421211','212141','214121','412121','111143','111341','131141','114113','114311','411113','411311','113141','114131','311141','411131','211412','211214','211232','2331112'];

  /** Code 128 set B values for printable ASCII (32..126), with start, checksum and stop. */
  function encode(text) {
    const vals = [104];
    for (const ch of String(text)) {
      const c = ch.charCodeAt(0);
      if (c < 32 || c > 126) throw new Error('Barcode supports printable ASCII only');
      vals.push(c - 32);
    }
    let sum = vals[0];
    for (let i = 1; i < vals.length; i++) sum += i * vals[i];
    vals.push(sum % 103);
    vals.push(106);
    return vals;
  }

  function barcodeSvg(text, height = 48) {
    const vals = encode(text);
    const widths = vals.map((v) => P.at(v)).join('');
    const quiet = 10;
    let x = quiet;
    const rects = [];
    for (let i = 0; i < widths.length; i++) {
      const w = Number(widths[i]);
      if (i % 2 === 0) rects.push(`<rect x="${x}" y="0" width="${w}" height="${height}"/>`);
      x += w;
    }
    const total = x + quiet;
    return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${total} ${height}" preserveAspectRatio="none" role="img" aria-label="Barcode ${String(text).replace(/"/g, '')}"><g fill="#000">${rects.join('')}</g></svg>`;
  }

  /** Prints the card with the default print template (Studio › Print templates), else the built-in card. */
  function print(p) {
    const H = window.HMIS;
    return H.print ? H.print.run('PATIENT_CARD', p, () => builtInCard(p)) : builtInCard(p);
  }
  function builtInCard(p) {
    const { esc, config, fullName, lookupName, ageFrom, fmtDate } = window.HMIS;
    let el = document.querySelector('.reg-card-print');
    if (!el) {
      el = document.createElement('div');
      el.className = 'reg-card-print';
      (document.querySelector('.page-body') || document.body).appendChild(el);
    }
    const age = ageFrom(p.dob);
    el.innerHTML = `<div class="h">${esc(config.hospitalName)}</div>
      <div>${esc(fullName(p))}</div>
      <div class="u">${esc(p.uhid)}</div>
      ${barcodeSvg(p.uhid)}
      <div>${esc(lookupName('GENDER', p.gender))}${age ? ' · ' + esc(age.text) : ''}${p.dob ? ' · DOB ' + esc(fmtDate(p.dob)) : ''}</div>
      <div>${p.mobile ? 'Mobile ' + esc(p.mobile) : ''}</div>
      <div>Registered ${esc(fmtDate(String(p.registeredAt || '').slice(0, 10)))}</div>`;
    window.print();
  }

  /** Prints a patient sticker (label) with the designed layout or print template for stickers, else a built-in 50 × 25 mm label. */
  function sticker(p) {
    const H = window.HMIS;
    return H.print ? H.print.run('PATIENT_STICKER', p, () => builtInSticker(p)) : builtInSticker(p);
  }
  function builtInSticker(p) {
    const { esc, fullName, lookupName, ageFrom } = window.HMIS;
    const age = ageFrom(p.dob);
    const f = document.createElement('iframe');
    f.style.cssText = 'position:fixed;right:0;bottom:0;width:0;height:0;border:0';
    document.body.appendChild(f);
    f.contentDocument.open();
    f.contentDocument.write(`<!doctype html><html><head><meta charset="utf-8"><title>Sticker ${esc(p.uhid)}</title><style>@page{size:50mm 25mm;margin:0}
      body{margin:0;font:7pt/1.2 Arial,sans-serif;color:#000}.s{width:50mm;height:25mm;box-sizing:border-box;padding:1.5mm 2mm;overflow:hidden}
      b{font-size:8pt;display:block;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}svg{width:46mm;height:8mm;display:block;margin:0.6mm 0}</style></head>
      <body><div class="s"><b>${esc(fullName(p))}</b>${esc([age ? age.text : '', lookupName('GENDER', p.gender)].filter(Boolean).join(' / '))}
      ${barcodeSvg(p.uhid, 40)}<div>${esc(p.uhid)}</div></div></body></html>`);
    f.contentDocument.close();
    setTimeout(() => { f.contentWindow.focus(); f.contentWindow.print(); setTimeout(() => f.remove(), 1500); }, 150);
  }

  window.HMIS = window.HMIS || {};
  window.HMIS.card = { barcodeSvg, print, sticker, encode };
})();
