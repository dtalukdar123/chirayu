/*
 * Staff helpers: employee search-and-pick box, used by the employee, user and doctor masters.
 *   HMIS.staff.employeePicker(el, { id, label, onChange, excludeId })
 */
(function () {
  'use strict';
  const H = window.HMIS;
  const { $, esc, api } = H;

  /** One-line picker: type a name, code or mobile; pick from the list; shows the chosen employee with ×. */
  function employeePicker(el, opts = {}) {
    const id = opts.id || 'ep' + Math.random().toString(36).slice(2, 7);
    el.classList.add('ep');
    el.innerHTML = `<input id="${id}" type="search" autocomplete="off" placeholder="${esc(opts.placeholder || 'Name, code or mobile')}">
      <div class="ep-chosen" hidden><span class="ep-text"></span><button type="button" class="ep-x" aria-label="Clear" title="Clear">×</button></div>
      <div class="pp-results" hidden></div>`;
    const input = $('input', el), chosen = $('.ep-chosen', el), box = $('.pp-results', el);
    let value = null, hits = [], active = 0, seq = 0;
    const line = (e) => [e.code, e.name, e.designation, e.departmentName].filter(Boolean).join(' · ');
    const show = (e, silent) => {
      value = e || null;
      chosen.hidden = !value; input.hidden = !!value;
      if (value) { $('.ep-text', chosen).textContent = line(value); chosen.title = line(value); }
      if (!silent && opts.onChange) opts.onChange(value);
    };
    const draw = () => {
      box.hidden = false;
      box.innerHTML = hits.length ? hits.map((e, i) => `<button type="button" class="pp-hit ${i === active ? 'active' : ''}" data-i="${i}">
          <strong>${esc(e.name)}</strong> <span class="pp-meta">${esc(e.code)}${e.designation ? ' · ' + esc(e.designation) : ''} · ${esc(e.departmentName)}</span></button>`).join('')
        : '<div class="pp-none">No employee matches.</div>';
    };
    const run = H.debounce(async () => {
      const q = input.value.trim();
      if (q.length < 1) { box.hidden = true; return; }
      const my = ++seq;
      try {
        const r = await api.get('/api/employees?limit=10&q=' + encodeURIComponent(q));
        if (my !== seq) return;
        hits = r.filter((e) => e.id !== opts.excludeId); active = 0; draw();
      } catch (ex) { box.hidden = false; box.innerHTML = `<div class="pp-none">${esc(ex.message)}</div>`; }
    }, 200);
    input.addEventListener('input', run);
    input.addEventListener('focus', () => { if (input.value.trim()) run(); });
    input.addEventListener('keydown', (e) => {
      if (box.hidden) return;
      if (e.key === 'ArrowDown') { e.preventDefault(); active = Math.min(hits.length - 1, active + 1); draw(); }
      else if (e.key === 'ArrowUp') { e.preventDefault(); active = Math.max(0, active - 1); draw(); }
      else if (e.key === 'Enter' && hits[active]) { e.preventDefault(); box.hidden = true; input.value = ''; show(hits[active]); }
      else if (e.key === 'Escape') { e.stopPropagation(); box.hidden = true; }
    });
    box.addEventListener('mousedown', (e) => { const b = e.target.closest('[data-i]'); if (b) { e.preventDefault(); box.hidden = true; input.value = ''; show(hits[Number(b.dataset.i)]); } });
    input.addEventListener('blur', () => setTimeout(() => { box.hidden = true; }, 150));
    $('.ep-x', chosen).addEventListener('click', () => { show(null); input.focus(); });

    return {
      get value() { return value; },
      /** Shows an employee already chosen (from a saved record) without firing onChange. */
      setFromRecord(e) { show(e && e.id ? e : null, true); },
      clear(silent) { input.value = ''; show(null, silent); },
      set disabled(v) { input.disabled = v; $('.ep-x', chosen).disabled = v; },
      set excludeId(v) { opts.excludeId = v; }
    };
  }

  /** Shrinks a photo to fit 300 px and returns a JPEG data URL (a few tens of KB). */
  function shrinkPhoto(file, max = 300) {
    return new Promise((resolve, reject) => {
      if (!/^image\/(jpeg|png)$/.test(file.type)) { reject(new Error('Choose a JPG or PNG photo')); return; }
      const img = new Image();
      img.onload = () => {
        const k = Math.min(1, max / Math.max(img.width, img.height));
        const cv = document.createElement('canvas');
        cv.width = Math.round(img.width * k); cv.height = Math.round(img.height * k);
        cv.getContext('2d').drawImage(img, 0, 0, cv.width, cv.height);
        URL.revokeObjectURL(img.src);
        resolve(cv.toDataURL('image/jpeg', 0.85));
      };
      img.onerror = () => reject(new Error('The photo could not be read'));
      img.src = URL.createObjectURL(file);
    });
  }

  H.staff = { employeePicker, shrinkPhoto };
})();
