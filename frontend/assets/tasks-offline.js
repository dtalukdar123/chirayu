/*
 * Offline test mode for the task boards (change 040): GET /api/tasks?keys=… counted from the test data in this browser.
 * Follows Framework/TaskBoard.cs. A count whose test data is not kept here is left out (its tile is not shown).
 * Does nothing when a server is configured.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  if (!H || !H.config.offline) return;
  const { offline, store } = H;
  const get = (k, d) => store.get('hmis.mock.' + k, null) || d;
  const today = () => H.today();
  const localDay = (iso) => { if (!iso) return ''; const d = new Date(iso); return new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 10); };
  const addDays = (iso, n) => { const d = new Date(iso + 'T00:00:00Z'); d.setUTCDate(d.getUTCDate() + n); return d.toISOString().slice(0, 10); };
  const OPEN = ['OPEN', 'ASSIGNED', 'IN_PROGRESS', 'ON_HOLD'];
  const can = (...p) => p.length === 0 || p.some((x) => H.auth.can(x));

  function count(key, who) {
    const td = today(), now = Date.now();
    const opd = get('opd', { appts: [], visits: [] }), bill = get('billing', { bills: [], requests: [] }), lab = get('lab', { orders: [], samples: [] });
    const adt = get('adt', { admissions: [], beds: [], advice: [] }), ipd = get('ipd', { beds: [] }), emr = get('emr', { encounters: [], orders: [], referrals: [] });
    const ast = get('ast', { assets: [], tickets: [] }), scm = get('scm', null);
    const visitsToday = (opd.visits || []).filter((v) => v.visitDate === td);
    const batches = (pharm, expired) => {
      if (!scm) return 0;
      const st = new Set(scm.stores.filter((s) => (s.storeType === 'PHARMACY') === pharm).map((s) => s.id));
      return scm.batches.filter((b) => st.has(b.storeId) && b.qty > 0 && b.expiryDate && (expired ? b.expiryDate < td : b.expiryDate >= td && b.expiryDate <= addDays(td, 90))).length;
    };
    switch (key) {
      case 'fo.appt': return can('opd.book', 'opd.queue') ? (opd.appts || []).filter((a) => a.date === td && a.status === 'BOOKED').length : null;
      case 'fo.queue': return can('opd.book', 'opd.queue') ? visitsToday.filter((v) => ['WAITING', 'CALLED'].includes(v.status)).length : null;
      case 'fo.unbilled': return can('bill.create') ? visitsToday.filter((v) => v.billStatus === 'UNBILLED' && v.status !== 'CANCELLED').length : null;
      case 'fo.orders': return can('bill.create') ? new Set((emr.orders || []).filter((o) => o.status === 'ORDERED').map((o) => o.uhid)).size : null;
      case 'fo.discount': return can('bill.discount.approve') ? (bill.requests || []).filter((r) => r.status === 'PENDING').length : null;
      case 'fo.due': return can('bill.create', 'bill.cancel') ? (bill.bills || []).filter((b) => b.status === 'FINAL' && b.dueAmount > 0 && now - new Date(b.billDate) < 30 * 864e5).length : null;
      case 'fo.registered': return can('patient.register', 'patient.view') ? store.get('hmis.mock.patients', []).filter((p) => localDay(p.registeredAt) === td).length : null;
      case 'fo.billed': return can('bill.create') ? (bill.bills || []).filter((b) => b.status === 'FINAL' && localDay(b.billDate) === td).length : null;
      case 'doc.drafts': return can('emr.write', 'emr.view') ? (emr.encounters || []).filter((e) => e.status === 'DRAFT' && e.createdBy === who).length : null;
      case 'adt.urgent': return can('ipd.admit', 'ipd.masters') ? (adt.advice || []).filter((x) => x.status === 'OPEN' && x.urgency === 'URGENT').length : null;
      case 'adt.advice': return can('ipd.admit', 'ipd.masters') ? (adt.advice || []).filter((x) => x.status === 'OPEN').length : null;
      case 'adt.inpatients': return can('ipd.admit', 'ipd.masters') ? (adt.admissions || []).filter((a) => a.status === 'ADMITTED').length : null;
      case 'adt.today': return can('ipd.admit', 'ipd.masters') ? (adt.admissions || []).filter((a) => a.status !== 'CANCELLED' && localDay(a.admittedAt) === td).length : null;
      case 'adt.free': {
        if (!can('ipd.admit', 'ipd.masters')) return null;
        const taken = new Set((adt.beds || []).filter((x) => !x.toAt).map((x) => x.bedId));
        return (ipd.beds || []).filter((b) => b.status === 'ACTIVE' && !taken.has(b.id)).length;
      }
      case 'adt.blocked': return can('ipd.admit', 'ipd.masters') ? (ipd.beds || []).filter((b) => ['MAINTENANCE', 'BLOCKED'].includes(b.status)).length : null;
      case 'smp.pending': return can('lab.collect') ? (lab.orders || []).filter((o) => o.status === 'ORDERED').length : null;
      case 'smp.today': return can('lab.collect') ? (lab.samples || []).filter((s) => localDay(s.collectedAt) === td).length : null;
      case 'lab.receive': return can('lab.result', 'lab.verify', 'lab.collect') ? (lab.orders || []).filter((o) => o.status === 'COLLECTED').length : null;
      case 'lab.result': return can('lab.result') ? (lab.orders || []).filter((o) => o.status === 'RECEIVED').length : null;
      case 'lab.verify': return can('lab.verify') ? (lab.orders || []).filter((o) => o.status === 'RESULTED').length : null;
      case 'ph.expiring': return can('scm.stock.view', 'scm.masters') ? batches(true, false) : null;
      case 'ph.expired': return can('scm.stock.view', 'scm.masters') ? batches(true, true) : null;
      case 'inv.expiring': return can('scm.stock.view', 'scm.masters') ? batches(false, false) : null;
      case 'inv.expired': return can('scm.stock.view', 'scm.masters') ? batches(false, true) : null;
      case 'ast.down': return (ast.assets || []).filter((a) => ['OUT_OF_ORDER', 'UNDER_REPAIR'].includes(a.status)).length;
      case 'ast.ppm': return (ast.assets || []).filter((a) => a.status !== 'CONDEMNED' && a.nextPpmDue && a.nextPpmDue <= addDays(td, 30)).length;
      case 'ast.contract': return (ast.assets || []).filter((a) => a.status !== 'CONDEMNED' && ((a.contractType !== 'NONE' && a.contractTill >= td && a.contractTill <= addDays(td, 60)) || (a.warrantyTill >= td && a.warrantyTill <= addDays(td, 60)))).length;
      case 'ast.total': return (ast.assets || []).filter((a) => a.status !== 'CONDEMNED').length;
      case 'mnt.unassigned': return (ast.tickets || []).filter((t) => t.status === 'OPEN').length;
      case 'mnt.late': return (ast.tickets || []).filter((t) => OPEN.includes(t.status) && now > new Date(t.resolveBy)).length;
      case 'mnt.mine': return (ast.tickets || []).filter((t) => OPEN.includes(t.status) && t.assignedTo === who).length;
      case 'mnt.ppm': return (ast.tickets || []).filter((t) => OPEN.includes(t.status) && t.kind === 'PPM').length;
      case 'my.complaints': return (ast.tickets || []).filter((t) => OPEN.includes(t.status) && t.raisedBy === who).length;
      case 'my.confirm': return (ast.tickets || []).filter((t) => t.status === 'RESOLVED' && t.raisedBy === who).length;
      case 'er.untriaged': case 'er.unseen': case 'er.red': case 'er.police': case 'er.observation': case 'er.inside': case 'er.today': {
        if (!can('er.desk', 'er.clinical', 'er.manage')) return null;
        const vs = (get('er', { visits: [] }).visits || []), op = ['WAITING', 'TRIAGED', 'IN_TREATMENT', 'OBSERVATION'];
        if (key === 'er.untriaged') return vs.filter((v) => v.status === 'WAITING').length;
        if (key === 'er.unseen') return vs.filter((v) => v.status === 'TRIAGED').length;
        if (key === 'er.red') return vs.filter((v) => op.includes(v.status) && v.triageLevel === 'RED').length;
        if (key === 'er.police') return vs.filter((v) => v.isMlc && !v.policeInformedAt && v.status !== 'CANCELLED' && now - new Date(v.arrivedAt) < 3 * 864e5).length;
        if (key === 'er.observation') return vs.filter((v) => v.status === 'OBSERVATION').length;
        if (key === 'er.inside') return vs.filter((v) => op.includes(v.status)).length;
        return vs.filter((v) => v.status !== 'CANCELLED' && localDay(v.arrivedAt) === td).length;
      }
      case 'nur.patients': case 'nur.neworders': case 'nur.tests': case 'nur.high': {
        if (!can('nur.chart', 'nur.view')) return null;
        const nur = get('nur', { medOrders: [], orders: [], vitals: [] }), ids = new Set((adt.admissions || []).filter((a) => a.status === 'ADMITTED').map((a) => a.id));
        if (key === 'nur.patients') return ids.size;
        if (key === 'nur.tests') return nur.orders.filter((o) => ids.has(o.admissionId) && o.status === 'ORDERED').length;
        if (key === 'nur.neworders') return [...ids].filter((i) => nur.medOrders.some((o) => o.admissionId === i && o.status === 'ACTIVE' && !o.ackAt) || nur.orders.some((o) => o.admissionId === i && o.status === 'ORDERED' && !o.ackAt)).length;
        return [...ids].filter((i) => { const v = nur.vitals.filter((x) => x.admissionId === i && !x.struckAt).sort((a, b) => b.takenAt.localeCompare(a.takenAt))[0]; return v && (v.news2 >= 5 || v.news2Red); }).length;
      }
      case 'fo.abha': { if (!can('patient.register', 'patient.edit')) return null; const d = new Date(Date.now() + 330 * 60000).toISOString().slice(0, 10);
        return (get('abdm', { shares: [] }).shares || []).filter((x) => x.tokenDate === d && x.status === 'WAITING').length; }
      case 'doc.inpatients': return can('emr.view', 'emr.write') ? (adt.admissions || []).filter((a) => a.status === 'ADMITTED').length : null;
      default: return null;
    }
  }

  offline.handlers.push(async ({ method, parts, q, who }) => {
    if (parts[1] !== 'tasks' || method !== 'GET') return offline.PASS;
    const out = {};
    (q.get('keys') || '').split(',').map((k) => k.trim()).filter(Boolean).forEach((k) => {
      try { const n = count(k, who); if (n != null) out[k] = n; } catch { /* test data not there */ }
    });
    return out;
  });
})();
