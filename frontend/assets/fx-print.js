/*
 * Print templates (Studio › Print templates, change 036).
 *
 *   HMIS.print.run(doc, data, fallback)   print `data` with the default template of document `doc`;
 *                                         calls fallback() (the built-in print) when there is no template
 *   HMIS.print.DOCS                       the documents: their fields and tables, sample data, and how to load a real one
 *   HMIS.print.view(doc, data)            -> { f: {field: text}, t: {table: [rows]} } the values a template can show
 *   HMIS.print.render(def, vm, opts)      -> a whole HTML page (opts.preview: shows the paper on screen)
 *   HMIS.print.starter(doc)               a layout like the built-in print, to start a new template from
 *   HMIS.print.api                        list / one / save / setDefault / forDoc (works in offline test mode too)
 *   HMIS.print.qrSvg(text), barcodeSvg(text)
 *
 * Templates hold no HTML: every value and every piece of text is escaped when the page is drawn.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  const { esc } = H;

  /* ================================================================ formatting */
  const n2 = (v) => (v == null || v === '' || isNaN(Number(v)) ? '' : Number(v).toFixed(2));
  const nz = (v) => (Number(v) ? n2(v) : '');
  const dt = (v) => (v ? H.fmtDateTime(v) : '');
  const dd = (v) => (v ? H.fmtDate(String(v).slice(0, 10)) : '');
  const gender = (g) => (g ? H.lookupName('GENDER', g) : '');
  const age = (dob) => { const a = dob ? H.ageFrom(String(dob).slice(0, 10)) : null; return a ? a.text : ''; };
  const ageSex = (dob, g) => [age(dob), gender(g)].filter(Boolean).join(' / ');
  const join = (sep, ...xs) => xs.filter((x) => x != null && x !== '').join(sep);

  function words(amount) {
    const ones = ['', 'one', 'two', 'three', 'four', 'five', 'six', 'seven', 'eight', 'nine', 'ten', 'eleven', 'twelve', 'thirteen', 'fourteen', 'fifteen', 'sixteen', 'seventeen', 'eighteen', 'nineteen'];
    const tens = ['', '', 'twenty', 'thirty', 'forty', 'fifty', 'sixty', 'seventy', 'eighty', 'ninety'];
    const two = (n) => (n < 20 ? ones[n] : tens[Math.floor(n / 10)] + (n % 10 ? '-' + ones[n % 10] : ''));
    const three = (n) => (n >= 100 ? ones[Math.floor(n / 100)] + ' hundred' + (n % 100 ? ' ' + two(n % 100) : '') : two(n));
    const a = Math.abs(Number(amount) || 0);
    let n = Math.floor(a);
    const paise = Math.round((a - n) * 100);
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

  /** Fields every document has: hospital, unit, who printed and when. */
  function common() {
    const u = (H.brand && H.brand.unit()) || {};
    const s = H.auth.session();
    return {
      hospitalName: u.name || H.config.hospitalName, hospitalShort: H.config.hospitalShort,
      unitAddress: join(', ', u.addressLine, u.city, u.pin), unitPhone: u.phone || '', unitEmail: u.email || '', unitGstin: u.gstin || '',
      unitRegNo: u.licenceNumber || '', unitNabh: u.nabhNo || '', unitNabl: u.nablNo || '',
      printedAt: H.fmtDateTime(new Date().toISOString()), printedBy: (s && (s.user.displayName || s.user.username)) || '',
      printFooter: (H.brand && H.brand.printFooter()) || ''
    };
  }
  const COMMON_FIELDS = [
    ['hospitalName', 'Hospital / unit name'], ['hospitalShort', 'Hospital short name'], ['unitAddress', 'Unit address'], ['unitPhone', 'Unit phone'],
    ['unitEmail', 'Unit e-mail'], ['unitGstin', 'GSTIN'], ['unitRegNo', 'Registration no.'], ['unitNabh', 'NABH no.'], ['unitNabl', 'NABL no.'],
    ['printedAt', 'Printed at'], ['printedBy', 'Printed by'], ['printFooter', 'Organisation print footer']];

  /* ================================================================ documents */
  // Each document: name, page (default), fields [[key, label, type?]], tables {key: {label, cols: [[key, label, type?]]}},
  // view(data) -> { f, t }, sample() -> data, load(ref) -> data (a real record, for the designer's preview), loadHint.
  const DOCS = {};

  /* ---------------- patient card / registration slip */
  DOCS.PATIENT_CARD = {
    name: 'Patient card / registration slip', page: { size: 'CARD' },
    fields: [['uhid', 'UHID'], ['name', 'Patient name'], ['ageSex', 'Age / sex'], ['age', 'Age'], ['gender', 'Sex'], ['dob', 'Date of birth'],
      ['mobile', 'Mobile'], ['registeredOn', 'Registered on'], ['address', 'Address'], ['city', 'City'], ['district', 'District'], ['pin', 'PIN code'],
      ['bloodGroup', 'Blood group'], ['abhaNumber', 'ABHA number'], ['abhaAddress', 'ABHA address'], ['payer', 'Who pays'], ['payerName', 'Company / insurer / scheme'],
      ['fatherName', "Father's name"], ['spouseName', "Spouse's name"], ['emergencyContact', 'Emergency contact'], ['vip', 'VIP'], ['photo', 'Photo', 'image']],
    tables: {},
    view(p) {
      const a = p.address || {}, py = p.payer || {};
      const kin = (p.kin || []).find((k) => k.isEmergency) || (p.kin || [])[0];
      return {
        f: {
          uhid: p.uhid || '', name: H.fullName(p), ageSex: ageSex(p.dob, p.gender), age: age(p.dob), gender: gender(p.gender), dob: dd(p.dob),
          mobile: p.mobile ? join(' ', p.mobileCountryCode && p.mobileCountryCode !== '+91' ? p.mobileCountryCode : '', p.mobile) : '',
          registeredOn: dd(p.registeredAt), address: join(', ', a.line1, a.line2, a.locality, a.city, a.district, a.stateCode ? H.lookupName('STATE', a.stateCode) : '', a.pin),
          city: a.city || '', district: a.district || '', pin: a.pin || '', bloodGroup: p.bloodGroup ? H.lookupName('BLOOD', p.bloodGroup) : '',
          abhaNumber: p.abhaNumber ? (H.fmtAbha ? H.fmtAbha(p.abhaNumber) : p.abhaNumber) : '', abhaAddress: p.abhaAddress || '',
          payer: py.type ? H.lookupName('PAYER_TYPE', py.type) : 'Self pay',
          payerName: py.payerName || (py.schemeCode ? H.lookupName('GOV_SCHEME', py.schemeCode) : ''),
          fatherName: p.fatherName || '', spouseName: p.spouseName || '',
          emergencyContact: kin ? join(' · ', kin.name, kin.relation ? H.lookupName('RELATION', kin.relation) : '', kin.phone) : '', vip: p.isVip ? 'VIP' : '',
          photo: typeof p.photo === 'string' && p.photo.startsWith('data:image/') ? p.photo : ''
        },
        t: {}
      };
    },
    sample: () => ({ uhid: 'JM2611000123', title: 'MR', firstName: 'Sample', lastName: 'Patient', gender: 'M', dob: '1980-04-12', mobile: '9876543210',
      registeredAt: new Date().toISOString(), bloodGroup: 'BPOS', address: { line1: '12, Example Colony', city: 'Jaipur', district: 'Jaipur', stateCode: 'RJ', pin: '302017' },
      payer: { type: 'CASH' }, kin: [{ name: 'Sample Relative', relation: 'SPOUSE', phone: '9876500000', isEmergency: true }] }),
    loadHint: 'UHID',
    load: (ref) => H.api.get('/api/patients/record?uhid=' + encodeURIComponent(ref.trim().toUpperCase()))
  };

  /* ---------------- patient sticker (label): the same values as the card (change 078) */
  DOCS.PATIENT_STICKER = Object.assign({}, DOCS.PATIENT_CARD, { name: 'Patient sticker / label', page: { size: 'LABEL' } });

  /* ---------------- OP bill cum receipt */
  const BILL_TITLES = { CASH: 'OP BILL CUM RECEIPT', CREDIT: 'OP CREDIT BILL', FREE: 'OP FREE BILL' };
  DOCS.OP_BILL = {
    name: 'OP bill and receipt', page: { size: 'A5' },
    fields: [['billTitle', 'Bill heading (cash / credit / free)'], ['billNo', 'Bill no.'], ['billDate', 'Bill date and time'], ['billType', 'Bill type'],
      ['cancelled', 'Cancelled (date and reason; empty when not)'], ['patientName', 'Patient name'], ['uhid', 'UHID'], ['ageSex', 'Age / sex'], ['mobile', 'Mobile'],
      ['doctors', 'Doctor(s)'], ['tariff', 'Tariff'], ['payer', 'Payer'], ['payerType', 'Who pays'], ['employeeNo', 'Employee no.'], ['claimNo', 'Claim / authorisation no.'],
      ['policyNo', 'Policy no.'], ['referredBy', 'Referred by'], ['gross', 'Gross amount', 'money'], ['discount', 'Discount', 'money'], ['discountReason', 'Discount reason'],
      ['tax', 'GST', 'money'], ['roundOff', 'Round off', 'money'], ['net', 'Net amount', 'money'], ['paid', 'Paid', 'money'], ['credit', 'Payable by the payer', 'money'],
      ['free', 'Free amount', 'money'], ['due', 'Balance due', 'money'], ['paidWords', 'Amount paid in words'], ['netWords', 'Net amount in words'],
      ['receipts', 'Receipts and payment modes'], ['billedBy', 'Billed by'], ['remarks', 'Remarks']],
    tables: {
      lines: { label: 'Services', cols: [['no', '#'], ['service', 'Service with doctor / token'], ['serviceName', 'Service name'], ['doctor', 'Doctor'], ['token', 'Token'],
        ['qty', 'Qty', 'num'], ['rate', 'Rate', 'money'], ['gross', 'Gross', 'money'], ['discount', 'Discount', 'money'], ['tax', 'GST', 'money'], ['amount', 'Amount', 'money']] },
      payments: { label: 'Payments', cols: [['receiptNo', 'Receipt no.'], ['mode', 'Mode'], ['amount', 'Amount', 'money'], ['reference', 'Reference']] }
    },
    view(b) {
      const active = (b.payments || []).filter((p) => p.status === 'ACTIVE' || !p.status);
      const mode = (m) => (H.billing && H.billing.modeName ? H.billing.modeName(m) : m);
      const receipts = [...new Set(active.map((p) => p.receiptNo))].map((rn) => `Receipt ${rn}: ` + active.filter((p) => p.receiptNo === rn)
        .map((p) => `${mode(p.mode)} ${n2(p.amount)}${p.reference ? ' (' + p.reference + ')' : ''}`).join('; ')).join('\n');
      return {
        f: {
          billTitle: BILL_TITLES[b.billType] || BILL_TITLES.CASH, billNo: b.billNo || '', billDate: dt(b.billDate),
          billType: ({ CASH: 'Cash', CREDIT: 'Credit', FREE: 'Free' })[b.billType] || 'Cash',
          cancelled: b.status === 'CANCELLED' ? `CANCELLED on ${dt(b.cancelledAt)}: ${b.cancelReason || ''}` : '',
          patientName: b.patientName || '', uhid: b.uhid || '', ageSex: ageSex(b.dob, b.gender), mobile: b.mobile || '',
          doctors: b.doctorNames ? 'Dr ' + b.doctorNames : '', tariff: b.tariffName || 'Hospital price', payer: b.payerName || '',
          payerType: b.payerTypeCode ? H.lookupName('PAYER_TYPE', b.payerTypeCode) : '',
          employeeNo: b.employeeNo || '', claimNo: b.claimNo || '', policyNo: b.policyNo || '',
          referredBy: b.referralType === 'INSIDE' && b.referringDoctorName ? 'Dr ' + b.referringDoctorName : b.referralType === 'OUTSIDE' ? (b.referredBy || '') : '',
          gross: n2(b.grossAmount), discount: nz(b.discountAmount), discountReason: b.discountReason || '', tax: nz(b.taxAmount), roundOff: nz(b.roundOff),
          net: n2(b.netAmount), paid: n2(b.paidAmount), credit: nz(b.creditAmount), free: nz(b.freeAmount), due: nz(b.dueAmount),
          paidWords: words(b.paidAmount) + ' received', netWords: words(b.netAmount), receipts, billedBy: b.createdBy || '', remarks: b.remarks || ''
        },
        t: {
          lines: (b.lines || []).map((l) => ({
            no: String(l.lineNo || ''), serviceName: l.serviceName || '',
            service: join('\n', l.serviceName, l.doctorName && !l.visitId ? 'Dr ' + l.doctorName : '', l.visitId && l.tokenNo ? 'Token ' + l.tokenNo : '', l.remarks),
            doctor: l.doctorName ? 'Dr ' + l.doctorName : '', token: l.tokenNo ? String(l.tokenNo) : '', qty: String(l.qty ?? ''), rate: n2(l.unitPrice),
            gross: n2(l.grossAmount), discount: nz(l.discountAmount), tax: nz(l.taxAmount), amount: n2(l.netAmount ?? l.grossAmount)
          })),
          payments: active.map((p) => ({ receiptNo: p.receiptNo || '', mode: mode(p.mode), amount: n2(p.amount), reference: p.reference || '' }))
        }
      };
    },
    sample: () => ({ billNo: 'OPB/26-27/000123', billDate: new Date().toISOString(), billType: 'CASH', status: 'FINAL', patientName: 'Mr Sample Patient', uhid: 'JM2611000123',
      dob: '1980-04-12', gender: 'M', mobile: '9876543210', doctorNames: 'Sample Doctor', tariffName: 'Hospital price',
      grossAmount: 1150, discountAmount: 50, taxAmount: 0, roundOff: 0, netAmount: 1100, paidAmount: 1100, creditAmount: 0, freeAmount: 0, dueAmount: 0, createdBy: 'frontdesk1',
      lines: [{ lineNo: 1, serviceName: 'Consultation – General Medicine', doctorName: 'Sample Doctor', visitId: 1, tokenNo: 14, qty: 1, unitPrice: 500, grossAmount: 500, discountAmount: 0, taxAmount: 0, netAmount: 500 },
        { lineNo: 2, serviceName: 'Complete blood count (CBC)', qty: 1, unitPrice: 350, grossAmount: 350, discountAmount: 50, taxAmount: 0, netAmount: 300 },
        { lineNo: 3, serviceName: 'X-ray chest PA view', qty: 1, unitPrice: 300, grossAmount: 300, discountAmount: 0, taxAmount: 0, netAmount: 300 }],
      payments: [{ receiptNo: 'RCP/26-27/000456', mode: 'CASH', amount: 600, status: 'ACTIVE' }, { receiptNo: 'RCP/26-27/000456', mode: 'UPI', amount: 500, reference: '6123 4567 8901', status: 'ACTIVE' }] }),
    loadHint: 'Bill no.',
    async load(ref) {
      const list = await H.api.get('/api/billing/bills?q=' + encodeURIComponent(ref.trim()) + '&from=2000-01-01&to=' + H.today());
      const hit = (list.items || list || []).find((x) => String(x.billNo).toUpperCase() === ref.trim().toUpperCase()) || (list.items || list || [])[0];
      if (!hit) throw new Error('No bill ' + ref);
      return H.api.get('/api/billing/bills/one?id=' + hit.id);
    }
  };

  /* ---------------- admission */
  const PAY = { CASH: 'Self pay', CORP: 'Corporate', INS: 'Insurance / TPA', GOV: 'Government scheme', FREE: 'Free care' };
  function admissionFields(a) {
    return {
      ipNo: a.ipNo || '', name: a.name || '', uhid: a.uhid || '', ageSex: ageSex(a.dateOfBirth, a.genderCode), dob: dd(a.dateOfBirth), mobile: a.mobile || '', address: a.address || '',
      admittedAt: dt(a.admittedAt), admissionType: a.admissionTypeName || a.admissionTypeCode || '', source: a.sourceName || a.sourceCode || '',
      doctor: a.doctorName || '', department: a.departmentName || '', diagnosis: a.diagnosis || '',
      bed: join(' · ', a.bedCode, join(', ', a.wardName, a.roomNo ? 'room ' + a.roomNo : ''), a.bedTypeName), bedCode: a.bedCode || '', ward: a.wardName || '',
      payer: join(' · ', PAY[a.payerType] || a.payerType, a.payerType === 'GOV' ? (a.schemeName || a.schemeCode) : a.payerName),
      memberPolicy: join(' · ', a.memberId, a.policyNumber), classCovered: a.entitledClassCode ? (a.entitledClassName || a.entitledClassCode) : '',
      attendant: join(' · ', a.attendantName, a.attendantRelation ? H.lookupName('RELATION', a.attendantRelation) : '', a.attendantMobile),
      mlc: a.isMlc ? 'Yes · MLC no ' + (a.mlcNo || '') : '', allergies: a.allergies || 'None recorded', bloodGroup: a.bloodGroupCode ? H.lookupName('BLOOD', a.bloodGroupCode) : '',
      depositTotal: nz(a.depositTotal), expectedDays: a.expectedDays != null ? String(a.expectedDays) : '', admittedBy: a.createdBy || '',
      upgradeNote: a.upgradeConsent ? `The patient has chosen a ${a.bedClassName || ''} bed above the covered class (${a.entitledClassName || ''}) and agrees to pay the difference.` : '',
      remarks: a.remarks || ''
    };
  }
  const ADMISSION_FIELDS = [['ipNo', 'IP number'], ['name', 'Patient name'], ['uhid', 'UHID'], ['ageSex', 'Age / sex'], ['dob', 'Date of birth'], ['mobile', 'Mobile'],
    ['address', 'Address'], ['admittedAt', 'Admitted on'], ['admissionType', 'Admission type'], ['source', 'Comes from'], ['doctor', 'Consultant'], ['department', 'Department'],
    ['diagnosis', 'Provisional diagnosis'], ['bed', 'Bed, ward and room'], ['bedCode', 'Bed'], ['ward', 'Ward'], ['payer', 'Who pays'], ['memberPolicy', 'Member / policy no.'],
    ['classCovered', 'Class covered'], ['attendant', 'Attendant'], ['mlc', 'Medico-legal case'], ['allergies', 'Allergies'], ['bloodGroup', 'Blood group'],
    ['depositTotal', 'Deposit so far', 'money'], ['expectedDays', 'Expected stay (days)'], ['admittedBy', 'Admitted by'], ['upgradeNote', 'Upgrade consent note'], ['remarks', 'Remarks']];
  const sampleAdmission = () => ({ ipNo: 'IP000123', name: 'Mr Sample Patient', uhid: 'JM2611000123', dateOfBirth: '1980-04-12', genderCode: 'M', mobile: '9876543210',
    address: '12, Example Colony, Jaipur 302017', admittedAt: new Date().toISOString(), admissionTypeName: 'Planned', sourceName: 'OPD', doctorName: 'Dr Sample Doctor',
    departmentName: 'General Medicine', diagnosis: 'Sample diagnosis', bedCode: 'GW1-12', wardName: 'General Ward 1', bedTypeName: 'General', payerType: 'CASH',
    attendantName: 'Sample Relative', attendantRelation: 'SPOUSE', attendantMobile: '9876500000', allergies: '', depositTotal: 10000, createdBy: 'admission1',
    deposits: [{ id: 1, receiptNo: 'DEP/26-27/000045', receivedAt: new Date().toISOString(), amount: 10000, mode: 'UPI', reference: '6123 4567 8901', receivedBy: 'admission1' }] });
  const loadAdmission = (ref) => H.api.get('/api/ipd/admissions/one?ipNo=' + encodeURIComponent(ref.trim().toUpperCase()));

  DOCS.ADMISSION_SLIP = {
    name: 'Admission form / slip', page: { size: 'A5' }, fields: ADMISSION_FIELDS, tables: {},
    view: (a) => ({ f: admissionFields(a), t: {} }),
    sample: sampleAdmission, loadHint: 'IP number', load: loadAdmission
  };

  /* ---------------- wristband (change 078): the admission's values */
  DOCS.WRISTBAND = {
    name: 'IP wristband', page: { size: 'CUSTOM', width: 254, height: 25 }, fields: ADMISSION_FIELDS, tables: {},
    view: (a) => ({ f: admissionFields(a), t: {} }),
    sample: sampleAdmission, loadHint: 'IP number', load: loadAdmission
  };

  /* ---------------- letter of intent to a selected candidate (HRMS, change 081): data = the application from /api/hr/hiring/application */
  DOCS.HR_LOI = {
    name: 'Letter of intent (HR)', page: { size: 'A4' },
    fields: [['loiNo', 'LOI number'], ['loiDate', 'LOI date'], ['name', 'Candidate name'], ['appNo', 'Application number'], ['mobile', 'Mobile'], ['city', 'City'],
      ['designation', 'Designation'], ['department', 'Department'], ['opening', 'Job opening'], ['ctc', 'CTC a year'], ['ctcMonthly', 'CTC a month'], ['ctcWords', 'CTC in words'],
      ['joiningDate', 'Joining date'], ['reportsTo', 'Reports to'], ['terms', 'Terms'], ['link', 'Candidate page link']],
    tables: {},
    view: (a) => ({ f: Object.assign({}, H.hiring ? H.hiring.loiData(a) : {}), t: {} }),
    sample: () => ({ row: { name: 'Sunita Sharma', appNo: 'APP/2026-27/0012', mobile: '9829012345', city: 'Jaipur', department: 'Nursing', openingTitle: 'Staff Nurse', offerJoiningDate: '2027-01-15' },
      loiNo: 'LOI/2026-27/0004', loiAt: new Date().toISOString(), offerCtc: 360000, offerDesignationCode: 'STAFF_NURSE', offerDepartmentId: null, reportsToName: 'Nursing Superintendent',
      offerNote: 'Probation of six months. Duty as per the roster.', portalKey: '0'.repeat(32) }),
    loadHint: 'Application number',
    async load(ref) {
      const rows = await H.api.get('/api/hr/hiring/applications?q=' + encodeURIComponent(ref));
      const hit = rows.find((x) => x.appNo === ref) || rows[0];
      if (!hit) throw new Error('No application ' + ref);
      return H.api.get('/api/hr/hiring/application?id=' + hit.id);
    }
  };

  /* ---------------- manpower requisition form (HRMS, change 082): data = the requisition from /api/hr/hiring/requisition */
  DOCS.HR_MRF = {
    name: 'Manpower requisition form (HR)', page: { size: 'A4' },
    fields: [['mrfNo', 'MRF number'], ['status', 'Status'], ['type', 'Type of requisition'], ['position', 'Position asked for'], ['department', 'Department'], ['location', 'Location'],
      ['vacancies', 'No. of vacancies'], ['requisitionDate', 'Date of requisition'], ['expectedDate', 'Expected date of deployment'], ['ageGroup', 'Age group'], ['experience', 'Experience in years'],
      ['experienceType', 'Type of experience'], ['qualification', 'Qualification(s)'], ['level', 'Position level'], ['medical', 'Medical position'], ['ctc', 'Budgeted CTC'],
      ['exitName', 'Exiting employee'], ['exitDesignation', 'Exiting: designation & department'], ['exitEmpCode', 'Exiting: employee ID'], ['exitReason', 'Exiting: reason'],
      ['exitLastDay', 'Exiting: last working day'], ['exitCtc', 'Exiting: last CTC'], ['orgStructure', 'Reporting structure'], ['jobDescription', 'Job description'],
      ['justification', 'Justification'], ['raisedBy', 'Requested by'], ['raisedOn', 'Requested on'], ['hodApproval', 'Approved by HOD'], ['medAdminApproval', 'Approved by Medical Superintendent'],
      ['hrApproval', 'Approved by HEAD-HR'], ['ceoApproval', 'Approved by CEO'], ['romcomApproval', 'Approved by ROMCOM'], ['hospital', 'Hospital']],
    tables: {},
    view: (r) => ({ f: Object.assign({}, H.mrf ? H.mrf.data(r) : {}), t: {} }),
    sample: () => ({ reqNo: 'MRF/2026-27/0007', reason: 'NEW', status: 'APPROVED', positionTitle: 'Staff Nurse (ICU)', department: 'Critical Care', location: 'JMCHRC, Jaipur', positions: 4,
      requisitionDate: '2026-12-20', neededBy: '2027-01-31', ageGroup: '22 – 35 years', experience: '1 – 3', experienceType: 'ICU', qualification: 'B.Sc Nursing, registered with RNC',
      positionLevel: 'JUNIOR', isMedical: true, salaryFrom: 300000, salaryTo: 380000, orgStructure: 'Reports to the ICU Nursing In-charge', jobDescription: 'Patient care in the ICU as per the duty roster.',
      justification: 'Ten new ICU beds from February.', raisedByName: 'Dr. HOD Critical Care', raisedAt: new Date().toISOString(),
      chain: [{ code: 'HOD', status: 'APPROVED', actedByName: 'Dr. HOD' }, { code: 'HEADHR', status: 'APPROVED', actedByName: 'Head HR' }, { code: 'CEO', status: 'APPROVED', actedByName: 'CEO' }] }),
    loadHint: 'MRF number',
    async load(ref) {
      const rows = await H.api.get('/api/hr/hiring/requisitions?scope=all&q=' + encodeURIComponent(ref));
      const hit = rows.find((x) => x.reqNo === ref) || rows[0];
      if (!hit) throw new Error('No requisition ' + ref);
      return H.api.get('/api/hr/hiring/requisition?id=' + hit.id);
    }
  };

  /* ---------------- IP deposit receipt: data = { admission, deposit } */
  DOCS.IP_DEPOSIT = {
    name: 'IP deposit receipt', page: { size: 'A5', landscape: true },
    fields: [['receiptNo', 'Receipt no.'], ['receivedAt', 'Received on'], ['amount', 'Amount', 'money'], ['amountWords', 'Amount in words'], ['mode', 'Paid by'],
      ['reference', 'Reference'], ['receivedBy', 'Received by']].concat(ADMISSION_FIELDS),
    tables: {},
    view(x) {
      const a = x.admission || {}, d = x.deposit || {};
      return { f: Object.assign(admissionFields(a), { receiptNo: d.receiptNo || '', receivedAt: dt(d.receivedAt), amount: n2(d.amount), amountWords: words(d.amount),
        mode: d.mode || '', reference: d.reference || '', receivedBy: d.receivedBy || '' }), t: {} };
    },
    sample: () => { const a = sampleAdmission(); return { admission: a, deposit: a.deposits[0] }; },
    loadHint: 'IP number (latest deposit)',
    async load(ref) { const a = await loadAdmission(ref); const d = (a.deposits || []).slice(-1)[0]; if (!d) throw new Error('No deposit on ' + ref); return { admission: a, deposit: d }; }
  };

  /* ---------------- OPD prescription */
  DOCS.PRESCRIPTION = {
    name: 'OPD prescription', page: { size: 'A4' },
    fields: [['patientName', 'Patient name'], ['uhid', 'UHID'], ['ageSex', 'Age / sex'], ['visitDate', 'Visit date'], ['visitNo', 'Visit no.'], ['token', 'Token'],
      ['doctor', 'Doctor'], ['doctorQualification', "Doctor's qualification"], ['doctorDesignation', "Doctor's designation"], ['doctorRegNo', "Doctor's registration no."],
      ['department', 'Department'], ['allergies', 'Allergies'], ['vitals', 'Vitals'], ['complaints', 'Complaints'], ['history', 'History'], ['examination', 'Examination'],
      ['diagnosis', 'Diagnosis'], ['impression', 'Impression'], ['investigations', 'Investigations / procedures advised'], ['advice', 'Advice'], ['referrals', 'Referred to'],
      ['followUp', 'Follow-up'], ['draft', 'Draft mark (empty when final)']],
    tables: {
      medicines: { label: 'Medicines', cols: [['no', '#'], ['medicine', 'Medicine'], ['generic', 'Generic'], ['dose', 'Dose'], ['when', 'When'], ['route', 'Route'],
        ['days', 'For'], ['qty', 'Qty', 'num'], ['instructions', 'Instructions']] },
      orders: { label: 'Investigations / procedures', cols: [['service', 'Investigation / procedure'], ['priority', 'Priority'], ['remarks', 'Remarks']] }
    },
    view(e) {
      const vit = H.emr && H.emr.vitalsText ? H.emr.vitalsText(e) : '';
      const orders = (e.orders || []).filter((o) => o.status !== 'CANCELLED');
      return {
        f: {
          patientName: e.patientName || '', uhid: e.uhid || '', ageSex: ageSex(e.dob, e.gender), visitDate: dd(e.visitDate), visitNo: e.visitNo || '', token: e.tokenNo != null ? String(e.tokenNo) : '',
          doctor: e.doctorName ? 'Dr ' + e.doctorName : '', doctorQualification: e.doctorQualification || '', doctorDesignation: e.doctorDesignation || '',
          doctorRegNo: e.doctorRegistrationNo || '', department: e.departmentName || '', allergies: e.allergies || '', vitals: vit || '',
          complaints: e.complaints || '', history: e.history || '', examination: e.examination || '',
          diagnosis: (e.diagnoses || []).map((d) => d.description + (d.icdCode ? ` (${d.icdCode})` : '') + (d.kind === 'PROVISIONAL' ? ' – provisional' : '')).join('; '),
          impression: e.impression || '',
          investigations: orders.map((o) => o.serviceName + (o.priority === 'URGENT' ? ' (urgent)' : '') + (o.remarks ? ' – ' + o.remarks : '')).join('\n'),
          advice: e.advice || '',
          referrals: (e.referrals || []).map((r) => (r.toDoctorName ? 'Dr ' + r.toDoctorName + (r.toDepartmentName ? ', ' + r.toDepartmentName : '') : r.toDepartmentName || r.externalTo || '') + ': ' + (r.reason || '')).join('\n'),
          followUp: e.followUpDate ? `On ${dd(e.followUpDate)} (after ${e.followUpDays} days)${e.followUpNote ? '. ' + e.followUpNote : ''}` : '',
          draft: e.status === 'FINAL' ? '' : 'DRAFT'
        },
        t: {
          medicines: (e.medicines || []).map((m, i) => ({
            no: String(i + 1), medicine: m.drugName || '', generic: m.generic && m.generic !== m.drugName ? m.generic : '', dose: m.dose || '',
            when: m.pattern ? `${m.pattern} (${m.frequencyName || m.frequency || ''})` : (m.frequencyName || m.frequency || ''),
            route: m.route ? H.lookupName('MED_ROUTE', m.route) : '', days: m.days ? m.days + ' day' + (m.days > 1 ? 's' : '') : '', qty: m.qty != null ? String(m.qty) : '',
            instructions: join('. ', m.instruction ? H.lookupName('MED_INSTR', m.instruction) : '', m.remarks)
          })),
          orders: orders.map((o) => ({ service: o.serviceName || '', priority: o.priority === 'URGENT' ? 'Urgent' : 'Routine', remarks: o.remarks || '' }))
        }
      };
    },
    sample: () => ({ patientName: 'Mr Sample Patient', uhid: 'JM2611000123', dob: '1980-04-12', gender: 'M', visitDate: H.today(), visitNo: 'OPV/26-27/000789', tokenNo: 14,
      doctorName: 'Sample Doctor', doctorQualification: 'MBBS, MD (Medicine)', doctorDesignation: 'Associate Professor', doctorRegistrationNo: 'RMC 12345', departmentName: 'General Medicine',
      complaints: 'Fever for 3 days\nBody ache', examination: 'Temp 100.4 °F, chest clear', diagnoses: [{ description: 'Viral fever', icdCode: 'B34.9', kind: 'FINAL' }],
      medicines: [{ drugName: 'Paracetamol 650 mg tablet', dose: '1 tab', pattern: '1-1-1', frequencyName: 'three times a day', days: 3, qty: 9, route: 'ORAL' },
        { drugName: 'Cetirizine 10 mg tablet', dose: '1 tab', pattern: '0-0-1', frequencyName: 'at night', days: 5, qty: 5, route: 'ORAL' }],
      orders: [{ serviceName: 'Complete blood count (CBC)', priority: 'ROUTINE' }], advice: 'Plenty of fluids. Rest.', followUpDate: H.today(), followUpDays: 5, status: 'FINAL' }),
    loadHint: 'UHID (latest consultation)',
    async load(ref) {
      const h = await H.api.get('/api/emr/history?uhid=' + encodeURIComponent(ref.trim().toUpperCase()) + '&limit=1');
      const v = (h || [])[0];
      if (!v) throw new Error('No consultation for ' + ref);
      return H.api.get('/api/emr/encounter?visitId=' + v.visitId);
    }
  };

  /* ---------------- lab report */
  DOCS.LAB_REPORT = {
    name: 'Lab report', page: { size: 'A4' },
    fields: [['patientName', 'Patient name'], ['uhid', 'UHID'], ['ageSex', 'Age / sex'], ['sampleNo', 'Sample no.'], ['sampleType', 'Sample / container'],
      ['referredBy', 'Referred by'], ['collectedAt', 'Collected'], ['reportedAt', 'Reported'], ['billNo', 'Bill no.'], ['provisional', 'Provisional mark (empty when all verified)'],
      ['verifiedBy', 'Verified by']],
    tables: {
      results: { label: 'Results', cols: [['section', 'Section'], ['test', 'Test'], ['heading', 'Sub-heading'], ['parameter', 'Parameter'], ['method', 'Method'],
        ['result', 'Result'], ['flag', 'Flag'], ['resultFlag', 'Result with flag'], ['unit', 'Unit'], ['ref', 'Reference interval'], ['note', 'Interpretation of the value'], ['comment', 'Test comment'],
        ['interpretation', 'Test interpretation'], ['signedBy', 'Verified / entered by']] },
      tests: { label: 'Tests', cols: [['section', 'Section'], ['test', 'Test'], ['status', 'Status'], ['interpretation', 'Interpretation'], ['comment', 'Comment'], ['signedBy', 'Verified / entered by']] }
    },
    view(sheet) {
      const s = sheet.Sample || sheet.sample || {};
      const tests = (sheet.tests || []).filter((t) => ['RESULTED', 'VERIFIED'].includes(t.order.status));
      const tube = H.lab && H.lab.tube ? H.lab.tube(s.sampleTypeCode, s.containerCode) : (s.sampleTypeCode || '');
      const signed = (o) => (o.status === 'VERIFIED' ? `Verified by ${o.verifiedBy || ''} on ${dt(o.verifiedAt)}` : `Entered by ${o.resultedBy || ''}, awaiting verification`);
      const results = [];
      tests.forEach((t) => t.lines.filter((l) => l.value != null && l.value !== '').forEach((l) => results.push({
        section: t.order.sectionName || 'Laboratory', test: t.order.serviceName || '', heading: l.heading || '', parameter: l.name || '', method: l.method || '',
        result: String(l.value), flag: l.flag ? (l.flag === 'A' ? '*' : l.flag) : '', resultFlag: String(l.value) + (l.flag ? ' ' + (l.flag === 'A' ? '*' : l.flag) : ''),
        unit: l.unit || '', ref: l.refText || '', note: l.note || '', comment: t.order.comment || '', interpretation: t.order.interpretation || '', signedBy: signed(t.order), _bold: !!l.flag })));
      return {
        f: {
          patientName: s.patientName || '', uhid: s.uhid || '', ageSex: ageSex(s.dob, s.gender), sampleNo: s.sampleNo || '', sampleType: tube,
          referredBy: sheet.doctorName ? 'Dr ' + sheet.doctorName : 'Self', collectedAt: dt(s.collectedAt),
          reportedAt: dt(tests.map((t) => t.order.verifiedAt || t.order.resultedAt).filter(Boolean).sort().pop()),
          billNo: (tests[0] && tests[0].order.billNo) || '', provisional: tests.some((t) => t.order.status !== 'VERIFIED') ? 'PROVISIONAL – not yet verified' : '',
          verifiedBy: [...new Set(tests.filter((t) => t.order.status === 'VERIFIED').map((t) => t.order.verifiedBy))].join(', ')
        },
        t: {
          results,
          tests: tests.map((t) => ({ section: t.order.sectionName || 'Laboratory', test: t.order.serviceName || '', status: t.order.status === 'VERIFIED' ? 'Verified' : 'Awaiting verification',
            interpretation: t.order.interpretation || '', comment: t.order.comment || '', signedBy: signed(t.order) }))
        }
      };
    },
    sample: () => {
      const now = new Date().toISOString();
      const line = (name, value, unit, refText, flag, heading) => ({ name, value, unit, refText, flag, heading });
      return { doctorName: 'Sample Doctor', sample: { patientName: 'Mr Sample Patient', uhid: 'JM2611000123', dob: '1980-04-12', gender: 'M', sampleNo: 'S2611230045', sampleTypeCode: 'BLOOD', collectedAt: now },
        tests: [{ order: { status: 'VERIFIED', sectionName: 'Haematology', serviceName: 'Complete blood count', verifiedBy: 'Dr Pathologist', verifiedAt: now, billNo: 'OPB/26-27/000123' },
          lines: [line('Haemoglobin', '11.2', 'g/dL', '13.0 – 17.0', 'L'), line('Total leucocyte count', '7,800', '/µL', '4,000 – 11,000'),
            line('Neutrophils', '62', '%', '40 – 80', null, 'Differential count'), line('Lymphocytes', '30', '%', '20 – 40', null, 'Differential count'), line('Platelet count', '2.4', 'lakh/µL', '1.5 – 4.1')] },
          { order: { status: 'VERIFIED', sectionName: 'Biochemistry', serviceName: 'Blood sugar (fasting)', verifiedBy: 'Dr Pathologist', verifiedAt: now, comment: 'Fasting 10 hours.' },
            lines: [line('Glucose, fasting', '132', 'mg/dL', '70 – 100', 'H')] }] };
    },
    loadHint: 'Sample no.',
    async load(ref) {
      const s = await H.api.get('/api/lab/samples/one?no=' + encodeURIComponent(ref.trim().toUpperCase()));
      return H.api.get('/api/lab/sheet?sampleId=' + (s.id || s.sampleId));
    }
  };

  /* ---------------- radiology report (change 067) */
  DOCS.RADREPORT = {
    name: 'Radiology report', page: { size: 'A4' },
    fields: [['patientName', 'Patient name'], ['uhid', 'UHID'], ['ageSex', 'Age / sex'], ['accessionNo', 'Accession no.'], ['study', 'Study'], ['modality', 'Modality'],
      ['referredBy', 'Referred by'], ['billNo', 'Bill / IP no.'], ['doneAt', 'Study done'], ['reportedAt', 'Reported'], ['clinical', 'Clinical details'], ['technique', 'Technique'],
      ['contrast', 'Contrast'], ['findings', 'Findings'], ['impression', 'Impression'], ['addendum', 'Addendum'], ['provisional', 'Provisional mark (empty when verified)'],
      ['radiologist', 'Radiologist']],
    tables: {},
    view(s) {
      return { f: {
        patientName: s.patientName || '', uhid: s.uhid || '', ageSex: ageSex(s.dob, s.gender), accessionNo: s.accessionNo || '', study: s.serviceName || '', modality: s.modalityName || '',
        referredBy: s.doctorName ? 'Dr ' + s.doctorName : 'Self', billNo: s.billNo || '', doneAt: dt(s.doneAt), reportedAt: dt(s.verifiedAt || s.reportedAt),
        clinical: s.clinicalNote || '', technique: s.technique || '', contrast: s.contrastGiven || '', findings: s.findings || '', impression: s.impression || '', addendum: s.addendum || '',
        provisional: s.status === 'VERIFIED' ? '' : 'PROVISIONAL – not yet verified', radiologist: s.verifiedByName || s.reportedByName || s.verifiedBy || s.reportedBy || '' }, t: {} };
    },
    sample: () => ({ patientName: 'Mrs Sample Patient', uhid: 'JM2611000123', dob: '1975-02-10', gender: 'F', accessionNo: 'R2612160001', serviceName: 'USG whole abdomen',
      modalityName: 'Ultrasound', doctorName: 'Sample Doctor', billNo: 'OPB/26-27/000123', status: 'VERIFIED', doneAt: new Date().toISOString(), verifiedAt: new Date().toISOString(),
      technique: 'Real-time ultrasonography of the abdomen and pelvis.', findings: 'Liver: normal in size and echotexture.\nGall bladder: normal.', impression: 'No significant abnormality.', verifiedByName: 'Dr Radiologist' }),
    loadHint: 'Accession no.',
    async load(ref) {
      const list = await H.api.get('/api/rad/worklist?status=VERIFIED&q=' + encodeURIComponent(ref.trim().toUpperCase()));
      if (!list || !list[0]) throw new Error('No verified study ' + ref);
      return list[0];
    }
  };

  /** The values a template can show for this document: fields (text) and tables (rows of text). */
  function view(doc, data) {
    const d = DOCS[doc];
    const v = d.view(data || {});
    v.f = Object.assign(common(), v.f);
    v.doc = doc;
    return v;
  }

  /* ================================================================ barcodes */
  const C128 = ['212222','222122','222221','121223','121322','131222','122213','122312','132212','221213','221312','231212','112232','122132','122231','113222','123122','123221','223211','221132','221231','213212','223112','312131','311222','321122','321221','312212','322112','322211','212123','212321','232121','111323','131123','131321','112313','132113','132311','211313','231113','231311','112133','112331','132131','113123','113321','133121','313121','211331','231131','213113','213311','213131','311123','311321','331121','312113','312311','332111','314111','221411','431111','111224','111422','121124','121421','141122','141221','112214','112412','122114','122411','142112','142211','241211','221114','413111','241112','134111','111242','121142','121241','114212','124112','124211','411212','421112','421211','212141','214121','412121','111143','111341','131141','114113','114311','411113','411311','113141','114131','311141','411131','211412','211214','211232','2331112'];
  /** Code 128 (set B) as SVG; characters outside printable ASCII are left out. */
  function barcodeSvg(text) {
    const vals = [104];
    for (const ch of String(text)) { const c = ch.charCodeAt(0); if (c >= 32 && c <= 126) vals.push(c - 32); }
    let sum = vals[0];
    for (let i = 1; i < vals.length; i++) sum += i * vals[i];
    vals.push(sum % 103, 106);
    const widths = vals.map((v) => C128[v]).join('');
    let x = 10; const rects = [];
    for (let i = 0; i < widths.length; i++) { const w = Number(widths[i]); if (i % 2 === 0) rects.push(`<rect x="${x}" y="0" width="${w}" height="40"/>`); x += w; }
    return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${x + 10} 40" preserveAspectRatio="none" style="width:100%;height:100%;display:block"><g fill="#000">${rects.join('')}</g></svg>`;
  }

  /* QR code: byte mode, error correction M, versions 1 to 10 (up to 213 bytes). */
  function qrMatrix(text) {
    const data = Array.from(new TextEncoder().encode(String(text)));
    const ECC = [0, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26], BLK = [0, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5];
    const rawModules = (v) => { let r = (16 * v + 128) * v + 64; if (v >= 2) { const na = Math.floor(v / 7) + 2; r -= (25 * na - 10) * na - 55; if (v >= 7) r -= 36; } return r; };
    let ver = 1, dataCw = 0;
    for (; ver <= 10; ver++) { dataCw = Math.floor(rawModules(ver) / 8) - ECC[ver] * BLK[ver]; if (4 + (ver < 10 ? 8 : 16) + 8 * data.length <= dataCw * 8) break; }
    if (ver > 10) throw new Error('Too long for a QR code');
    const bits = [];
    const put = (val, len) => { for (let i = len - 1; i >= 0; i--) bits.push((val >>> i) & 1); };
    put(4, 4); put(data.length, ver < 10 ? 8 : 16); data.forEach((b) => put(b, 8));
    put(0, Math.min(4, dataCw * 8 - bits.length));
    while (bits.length % 8) bits.push(0);
    const cw = [];
    for (let i = 0; i < bits.length; i += 8) cw.push(bits.slice(i, i + 8).reduce((a, b) => (a << 1) | b, 0));
    for (let p = 0xEC; cw.length < dataCw; p ^= 0xEC ^ 0x11) cw.push(p);
    // Reed–Solomon
    const mul = (x, y) => { let z = 0; for (let i = 7; i >= 0; i--) { z = (z << 1) ^ ((z >>> 7) * 0x11D); z ^= ((y >>> i) & 1) * x; } return z & 0xFF; };
    const eccLen = ECC[ver], nb = BLK[ver], raw = Math.floor(rawModules(ver) / 8);
    const div = new Array(eccLen).fill(0); div[eccLen - 1] = 1;
    for (let i = 0, root = 1; i < eccLen; i++) { for (let j = 0; j < eccLen; j++) { div[j] = mul(div[j], root); if (j + 1 < eccLen) div[j] ^= div[j + 1]; } root = mul(root, 2); }
    const rem = (d) => { const r = new Array(eccLen).fill(0); d.forEach((b) => { const f = b ^ r.shift(); r.push(0); div.forEach((c, i) => { r[i] ^= mul(c, f); }); }); return r; };
    const nShort = nb - (raw % nb), shortLen = Math.floor(raw / nb), blocks = [];
    for (let i = 0, k = 0; i < nb; i++) {
      const dat = cw.slice(k, k + shortLen - eccLen + (i < nShort ? 0 : 1)); k += dat.length;
      const e = rem(dat); if (i < nShort) dat.push(0); blocks.push(dat.concat(e));
    }
    const all = [];
    for (let i = 0; i < blocks[0].length; i++) blocks.forEach((b, j) => { if (i !== shortLen - eccLen || j >= nShort) all.push(b[i]); });
    // modules
    const size = ver * 4 + 17;
    const m = Array.from({ length: size }, () => new Array(size).fill(false));
    const fn = Array.from({ length: size }, () => new Array(size).fill(false));
    const set = (x, y, v) => { m[y][x] = v; fn[y][x] = true; };
    for (let i = 0; i < size; i++) { set(6, i, i % 2 === 0); set(i, 6, i % 2 === 0); }
    [[3, 3], [size - 4, 3], [3, size - 4]].forEach(([cx, cy]) => {
      for (let dy = -4; dy <= 4; dy++) for (let dx = -4; dx <= 4; dx++) {
        const x = cx + dx, y = cy + dy, dist = Math.max(Math.abs(dx), Math.abs(dy));
        if (x >= 0 && x < size && y >= 0 && y < size) set(x, y, dist !== 2 && dist !== 4);
      }
    });
    if (ver >= 2) {
      const na = Math.floor(ver / 7) + 2, step = ver === 32 ? 26 : Math.ceil((ver * 4 + 4) / (na * 2 - 2)) * 2;
      const pos = [6]; for (let p = size - 7; pos.length < na; p -= step) pos.splice(1, 0, p);
      pos.forEach((px, i) => pos.forEach((py, j) => {
        if ((i === 0 && j === 0) || (i === 0 && j === na - 1) || (i === na - 1 && j === 0)) return;
        for (let dy = -2; dy <= 2; dy++) for (let dx = -2; dx <= 2; dx++) set(px + dx, py + dy, Math.max(Math.abs(dx), Math.abs(dy)) !== 1);
      }));
    }
    const formatBits = (mask) => {
      const d = (0 << 3) | mask; let r = d; for (let i = 0; i < 10; i++) r = (r << 1) ^ ((r >>> 9) * 0x537);
      const b = ((d << 10) | r) ^ 0x5412, bit = (i) => ((b >>> i) & 1) === 1;
      for (let i = 0; i <= 5; i++) set(8, i, bit(i));
      set(8, 7, bit(6)); set(8, 8, bit(7)); set(7, 8, bit(8));
      for (let i = 9; i < 15; i++) set(14 - i, 8, bit(i));
      for (let i = 0; i < 8; i++) set(size - 1 - i, 8, bit(i));
      for (let i = 8; i < 15; i++) set(8, size - 15 + i, bit(i));
      set(8, size - 8, true);
    };
    formatBits(0);
    if (ver >= 7) {
      let r = ver; for (let i = 0; i < 12; i++) r = (r << 1) ^ ((r >>> 11) * 0x1F25);
      const b = (ver << 12) | r;
      for (let i = 0; i < 18; i++) { const v = ((b >>> i) & 1) === 1, a = size - 11 + (i % 3), c = Math.floor(i / 3); set(a, c, v); set(c, a, v); }
    }
    let i = 0;
    for (let right = size - 1; right >= 1; right -= 2) {
      if (right === 6) right = 5;
      for (let vert = 0; vert < size; vert++) for (let j = 0; j < 2; j++) {
        const x = right - j, up = ((right + 1) & 2) === 0, y = up ? size - 1 - vert : vert;
        if (!fn[y][x] && i < all.length * 8) { m[y][x] = ((all[i >>> 3] >>> (7 - (i & 7))) & 1) === 1; i++; }
      }
    }
    const MASKS = [(x, y) => (x + y) % 2 === 0, (x, y) => y % 2 === 0, (x) => x % 3 === 0, (x, y) => (x + y) % 3 === 0,
      (x, y) => (Math.floor(x / 3) + Math.floor(y / 2)) % 2 === 0, (x, y) => (x * y) % 2 + (x * y) % 3 === 0,
      (x, y) => ((x * y) % 2 + (x * y) % 3) % 2 === 0, (x, y) => ((x + y) % 2 + (x * y) % 3) % 2 === 0];
    const apply = (k) => { for (let y = 0; y < size; y++) for (let x = 0; x < size; x++) if (!fn[y][x] && MASKS[k](x, y)) m[y][x] = !m[y][x]; };
    const penalty = () => {
      let p = 0, dark = 0;
      for (let y = 0; y < size; y++) {
        for (let dir = 0; dir < 2; dir++) {
          let run = 1;
          for (let x = 1; x < size; x++) {
            const a = dir ? m[x][y] : m[y][x], b = dir ? m[x - 1][y] : m[y][x - 1];
            if (a === b) { run++; if (run === 5) p += 3; else if (run > 5) p++; } else run = 1;
          }
        }
        for (let x = 0; x < size; x++) { if (m[y][x]) dark++; if (y < size - 1 && x < size - 1 && m[y][x] === m[y][x + 1] && m[y][x] === m[y + 1][x] && m[y][x] === m[y + 1][x + 1]) p += 3; }
      }
      return p + Math.floor(Math.abs(dark * 20 - size * size * 10) / (size * size)) * 10;
    };
    let best = 0, bestP = Infinity;
    for (let k = 0; k < 8; k++) { apply(k); formatBits(k); const p = penalty(); if (p < bestP) { bestP = p; best = k; } apply(k); }
    apply(best); formatBits(best);
    return m;
  }
  function qrSvg(text) {
    const m = qrMatrix(text), n = m.length, q = 4;
    let d = '';
    for (let y = 0; y < n; y++) for (let x = 0; x < n; x++) if (m[y][x]) d += `M${x + q},${y + q}h1v1h-1z`;
    return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${n + 2 * q} ${n + 2 * q}" shape-rendering="crispEdges" style="width:100%;height:100%;display:block"><path fill="#000" d="${d}"/></svg>`;
  }

  /* ================================================================ rendering */
  const PAGES = {
    A4: [210, 297], A5: [148, 210], A6: [105, 148], LETTER: [216, 279], R80: [80, 200], R58: [58, 160], CARD: [85.6, 54], LABEL: [100, 50]
  };
  const PAGE_NAMES = { A4: 'A4', A5: 'A5', A6: 'A6', LETTER: 'Letter', R80: 'Thermal roll 80 mm', R58: 'Thermal roll 58 mm', CARD: 'Card (85.6 × 54 mm)', LABEL: 'Label 100 × 50 mm', CUSTOM: 'Custom size' };
  function pageSize(pg) {
    let [w, h] = pg.size === 'CUSTOM' ? [Number(pg.width) || 100, Number(pg.height) || 100] : (PAGES[pg.size] || PAGES.A4);
    if (pg.landscape) [w, h] = [h, w];
    return [w, h];
  }
  const FONTS = { arial: 'Arial, Helvetica, sans-serif', times: '"Times New Roman", Times, serif', georgia: 'Georgia, serif', verdana: 'Verdana, sans-serif', calibri: 'Calibri, Carlito, sans-serif', mono: '"Courier New", monospace' };

  /** {{field}} → its value. Text outside the braces is kept; everything is escaped. */
  const TOKEN = /\{\{\s*([A-Za-z0-9_.]+)\s*\}\}/g;
  function fill(tpl, f) { return esc(String(tpl || '').replace(TOKEN, (_, k) => (f[k] == null ? '' : String(f[k]))).replace(/\s*\(\s*\)/g, '')); }   // "Discount ()" -> "Discount"
  /** True when the text has placeholders and every one of them is empty. */
  function allEmpty(tpl, f) {
    const keys = [...String(tpl || '').matchAll(TOKEN)].map((x) => x[1]);
    return keys.length > 0 && keys.every((k) => f[k] == null || f[k] === '');
  }
  const nl = (s) => s.replace(/\n/g, '<br>');

  function shown(b, vm) {
    const w = b.when;
    if (!w || !w.key) return true;
    const v = vm.f[w.key] != null ? String(vm.f[w.key]) : (vm.t[w.key] ? String(vm.t[w.key].length || '') : '');
    const empty = v === '' || v === '0' || v === '0.00';
    switch (w.op) {
      case 'empty': return empty;
      case 'eq': return v === String(w.value ?? '');
      case 'ne': return v !== String(w.value ?? '');
      default: return !empty;
    }
  }

  function blockStyle(b) {
    const s = [`grid-column:span ${Math.min(12, Math.max(1, Number(b.span) || 12))}`];
    if (b.align) s.push('text-align:' + b.align);
    if (b.size) s.push('font-size:' + Number(b.size) + 'pt');
    if (b.bold) s.push('font-weight:700');
    if (b.italic) s.push('font-style:italic');
    if (b.mt) s.push('margin-top:' + Number(b.mt) + 'mm');
    if (b.box) s.push('border:1px solid #000;padding:1.5mm 2mm');
    return s.join(';');
  }

  function letterhead(b, vm) {
    if (!H.brand || !H.brand.printHeader) return `<div style="font-size:13pt;font-weight:700">${esc(vm.f.hospitalName)}</div>`;
    const right = b.right ? `<div style="font-weight:700">${nl(fill(b.right, vm.f))}</div>` : '';
    return H.brand.printHeader({ sub: String(b.sub || '').replace(TOKEN, (_, k) => vm.f[k] || ''), right, lab: !!b.lab, pharmacy: !!b.pharmacy, logoHeight: Number(b.logoHeight) || 14 })
      .replace(/^<div class="brand-hd" style="/, b.noLine ? '<div class="brand-hd" style="border-bottom:0 !important;' : '<div class="brand-hd" style="');
  }

  function fieldsBlock(b, vm) {
    const items = (b.items || []).map((it) => ({ label: it.label != null ? it.label : labelOf(vm.doc, it.key), value: vm.f[it.key] == null ? '' : String(vm.f[it.key]), key: it.key }))
      .filter((it) => !b.hideEmpty || it.value !== '');
    if (!items.length) return '';
    const cols = Math.min(4, Math.max(1, Number(b.cols) || 2));
    if (b.style === 'table') {
      const rows = [];
      for (let i = 0; i < items.length; i += cols) rows.push(items.slice(i, i + cols));
      return `<table class="kv">${rows.map((r) => `<tr>${r.map((it) => `<th>${esc(it.label)}</th><td>${nl(esc(it.value))}</td>`).join('')}${'<th></th><td></td>'.repeat(cols - r.length)}</tr>`).join('')}</table>`;
    }
    return `<div class="fg" style="grid-template-columns:repeat(${cols},minmax(0,1fr))">${items.map((it) =>
      `<div>${it.label ? `<span class="fl">${esc(it.label)}${b.noColon ? '' : ':'}</span> ` : ''}<span class="${b.plainValues ? '' : 'fv'}">${nl(esc(it.value))}</span></div>`).join('')}</div>`;
  }

  function tableBlock(b, vm) {
    const rows = vm.t[b.source] || [];
    if (!rows.length && b.hideEmpty !== false) return '';
    const cols = (b.cols || []).filter((c) => c.key);
    if (!cols.length) return '';
    const types = {}; (((DOCS[vm.doc] || {}).tables || {})[b.source] || { cols: [] }).cols.forEach(([k, , t]) => { types[k] = t; });
    const al = (c) => c.align || (types[c.key] === 'money' || types[c.key] === 'num' ? 'right' : 'left');
    const g1 = b.groupBy || '', g2 = b.groupBy2 || '';
    let last1 = null, last2 = null, n = 0;
    const body = rows.map((r) => {
      let pre = '';
      if (g1 && r[g1] !== last1) { pre += `<tr class="g1"><td colspan="${cols.length + (b.numbered ? 1 : 0)}">${esc(r[g1] || '')}</td></tr>`; last1 = r[g1]; last2 = null; }
      if (g2 && r[g2] && r[g2] !== last2) { pre += `<tr class="g2"><td colspan="${cols.length + (b.numbered ? 1 : 0)}">${esc(r[g2])}</td></tr>`; }
      if (g2) last2 = r[g2];
      n++;
      return pre + `<tr${r._bold && b.boldFlagged ? ' class="hl"' : ''}>${b.numbered ? `<td>${n}</td>` : ''}${cols.map((c) => `<td style="text-align:${al(c)}">${nl(esc(r[c.key] == null ? '' : r[c.key]))}</td>`).join('')}</tr>`;
    }).join('');
    const head = b.noHeader ? '' : `<thead><tr>${b.numbered ? '<th style="width:6mm">#</th>' : ''}${cols.map((c) =>
      `<th style="text-align:${al(c)}${c.width ? ';width:' + Number(c.width) + '%' : ''}">${esc(c.label != null ? c.label : (c.key))}</th>`).join('')}</tr></thead>`;
    const totals = (b.totals || []).filter((t) => t.key);
    let foot = '';
    if (totals.length) {
      foot = `<tfoot><tr>${b.numbered ? '<td></td>' : ''}${cols.map((c, i) => {
        const t = totals.find((x) => x.key === c.key);
        if (t) return `<td style="text-align:right">${n2(rows.reduce((a, r) => a + (Number(String(r[c.key] || '0').replace(/,/g, '')) || 0), 0))}</td>`;
        return `<td>${i === 0 ? esc(b.totalLabel || 'Total') : ''}</td>`;
      }).join('')}</tr></tfoot>`;
    }
    return `<table class="tb ${esc(b.border || 'lines')}" ${b.fontSize ? `style="font-size:${Number(b.fontSize)}pt"` : ''}>${head}<tbody>${body}</tbody>${foot}</table>`;
  }

  function totalsBlock(b, vm) {
    const rows = (b.items || []).map((it) => ({ it, v: vm.f[it.key] == null ? '' : String(vm.f[it.key]) }))
      .filter(({ it, v }) => !(it.hideZero !== false && (v === '' || Number(v) === 0) && it.always !== true));
    if (!rows.length) return '';
    return `<table class="tot" style="width:${Math.min(100, Math.max(30, Number(b.width) || 55))}%;margin-left:${b.align === 'left' ? '0' : 'auto'}">${rows.map(({ it, v }) =>
      `<tr${it.bold ? ' class="b"' : ''}><td>${fill(it.label != null ? it.label : labelOf(vm.doc, it.key), vm.f)}</td><td class="n">${esc(it.prefix || '')}${esc(v)}</td></tr>`).join('')}</table>`;
  }

  function codeBlock(b, vm) {
    const v = String(vm.f[b.key] == null ? '' : vm.f[b.key]);
    if (!v) return '';
    let svg = '';
    try { svg = b.kind === 'qr' ? qrSvg(v) : barcodeSvg(v); } catch { return `<div>${esc(v)}</div>`; }
    const w = Number(b.width) || (b.kind === 'qr' ? 22 : 50), h = Number(b.height) || (b.kind === 'qr' ? w : 12);
    const ml = b.align === 'center' ? 'auto' : b.align === 'right' ? 'auto' : '0', mr = b.align === 'center' ? 'auto' : '0';
    return `<div style="width:${w}mm;height:${h}mm;margin-left:${ml};margin-right:${mr}">${svg}</div>${b.showText ? `<div style="font-size:8pt">${esc(v)}</div>` : ''}`;
  }

  function signaturesBlock(b, vm) {
    const labels = (b.labels || []).map((l) => fill(l, vm.f)).filter(Boolean);
    if (!labels.length) return '';
    return `<div class="sg" style="margin-top:${Number(b.gap) || 12}mm">${labels.map((l) => `<div><div class="sl"></div>${nl(l)}</div>`).join('')}</div>`;
  }

  function renderBlock(b, vm) {
    if (!shown(b, vm)) return '';
    let inner = '';
    switch (b.type) {
      case 'letterhead': inner = letterhead(b, vm); break;
      case 'title': {
        if (b.hideEmpty !== false && allEmpty(b.text, vm.f)) return '';
        const t = nl(fill(b.text, vm.f));
        inner = `<div class="ti ${esc(b.border || 'none')}"${b.uppercase ? ' style="text-transform:uppercase"' : ''}>${t}</div>`;
        break;
      }
      case 'text': {
        if (b.hideEmpty !== false && allEmpty(b.body, vm.f)) return '';
        inner = `${b.heading ? `<div class="hd">${fill(b.heading, vm.f)}</div>` : ''}<div class="tx">${nl(fill(b.body, vm.f))}</div>`;
        break;
      }
      case 'fields': inner = fieldsBlock(b, vm); break;
      case 'table': inner = (b.heading && (vm.t[b.source] || []).length ? `<div class="hd">${fill(b.heading, vm.f)}</div>` : '') + tableBlock(b, vm); break;
      case 'totals': inner = totalsBlock(b, vm); break;
      case 'code': inner = codeBlock(b, vm); break;
      case 'signatures': inner = signaturesBlock(b, vm); break;
      case 'divider': inner = `<hr style="border:0;border-top:${Number(b.thickness) || 1}px ${b.style === 'dashed' ? 'dashed' : 'solid'} #000;margin:1mm 0">`; break;
      case 'spacer': inner = `<div style="height:${Number(b.height) || 4}mm"></div>`; break;
      case 'pagebreak': return '<div style="grid-column:span 12;break-after:page;page-break-after:always"></div>';
      default: return '';
    }
    if (!inner) return '';
    return `<div class="bk bk-${esc(b.type)}" style="${blockStyle(b)}">${inner}</div>`;
  }

  function labelOf(doc, key) {
    const all = (DOCS[doc] ? DOCS[doc].fields : []).concat(COMMON_FIELDS);
    const f = all.find((x) => x[0] === key);
    return f ? f[1] : key;
  }

  /** The whole page. opts: { title, preview } */
  function render(def, vm, opts) {
    const o = opts || {}, pg = def.page || {}, [w, h] = pageSize(pg);
    const mg = [pg.mt, pg.mr, pg.mb, pg.ml].map((x, i) => (x == null || x === '' ? (w < 90 ? 3 : [8, 8, 8, 8][i]) : Number(x)));
    const font = FONTS[pg.font] || FONTS.arial, fs = Number(pg.fontSize) || (w < 90 ? 8 : 9.5);
    const body = (def.blocks || []).map((b) => renderBlock(b, vm)).join('');
    const footer = pg.footer ? `<div class="pf">${nl(fill(pg.footer, vm.f))}</div>` : '';
    const css = `
      @page { size: ${w}mm ${h}mm; margin: ${mg.join('mm ')}mm; }
      * { box-sizing: border-box; }
      body { font: ${fs}pt/1.35 ${font}; color: #000; margin: 0; -webkit-print-color-adjust: exact; print-color-adjust: exact; }
      .pg { display: grid; grid-template-columns: repeat(12, minmax(0, 1fr)); column-gap: 3mm; row-gap: 1.2mm; align-items: start; }
      .ti { font-weight: 700; padding: .6mm 0; letter-spacing: .04em; } .ti.line { border-top: 1px solid #000; border-bottom: 1px solid #000; }
      .ti.box { border: 2px solid #000; padding: 1mm 2mm; } .ti.under { border-bottom: 1px solid #000; }
      .hd { font-weight: 700; text-transform: uppercase; letter-spacing: .04em; font-size: .92em; margin-top: 1mm; } .tx { white-space: normal; }
      .fg { display: grid; column-gap: 4mm; row-gap: .4mm; } .fl { color: #222; } .fv { font-weight: 600; }
      table { width: 100%; border-collapse: collapse; font-size: inherit; }
      .kv th { text-align: left; font-weight: 600; padding: .8mm 1.5mm; vertical-align: top; width: 1%; white-space: nowrap; } .kv td { padding: .8mm 1.5mm; vertical-align: top; }
      .kv tr { border-bottom: 1px solid #bbb; }
      .tb th, .tb td { padding: .8mm 1.2mm; vertical-align: top; } .tb th { font-size: .92em; }
      .tb.lines thead th { border-bottom: 1px solid #000; } .tb.lines tbody td { border-bottom: 1px solid #ddd; }
      .tb.grid th, .tb.grid td { border: 1px solid #000; } .tb tfoot td { border-top: 1px solid #000; font-weight: 700; }
      .tb tr.g1 td { font-weight: 700; padding-top: 1.6mm; } .tb tr.g2 td { font-weight: 600; text-decoration: underline; padding-left: 2mm; } .tb tr.hl td { font-weight: 800; }
      .tot td { padding: .5mm 1.2mm; } .tot .n { text-align: right; white-space: nowrap; } .tot .b td { font-weight: 700; border-top: 1px solid #000; }
      .sg { display: flex; justify-content: space-between; gap: 6mm; } .sg > div { flex: 1; text-align: center; font-size: .92em; } .sg .sl { border-top: 1px solid #000; margin-bottom: .6mm; }
      .pf { margin-top: 3mm; border-top: 1px solid #000; padding-top: .8mm; font-size: 7.5pt; }
      ${o.preview ? `@media screen { html { background: #9aa3ab; } body { width: ${w}mm; min-height: ${h}mm; margin: 6mm auto; background: #fff; padding: ${mg.join('mm ')}mm; box-shadow: 0 2px 10px rgba(0,0,0,.35); } }` : ''}`;
    return `<!doctype html><html><head><meta charset="utf-8"><title>${esc(o.title || '')}</title><style>${css}</style></head><body><div class="pg">${body}</div>${footer}</body></html>`;
  }

  /* ================================================================ starting layouts (like the built-in prints) */
  const F = (keys, extra) => Object.assign({ type: 'fields', items: keys.map((k) => (Array.isArray(k) ? { key: k[0], label: k[1] } : { key: k })) }, extra || {});
  const STARTERS = {
    PATIENT_CARD: () => ({ page: { size: 'CARD', mt: 3, mr: 3, mb: 3, ml: 3, fontSize: 8 }, blocks: [
      { type: 'title', text: '{{hospitalName}}', align: 'center', border: 'under', size: 9 },
      { type: 'title', text: '{{name}}', align: 'center', size: 10, hideEmpty: false },
      { type: 'code', key: 'uhid', kind: 'barcode', width: 55, height: 9, align: 'center', showText: true },
      { type: 'text', body: '{{ageSex}} · DOB {{dob}}', align: 'center' },
      { type: 'text', body: 'Mobile {{mobile}}', align: 'center' },
      { type: 'text', body: 'Registered {{registeredOn}}', align: 'center', size: 7 }] }),
    OP_BILL: () => ({ page: { size: 'A5' }, blocks: [
      { type: 'letterhead', sub: 'Out-patient department' },
      { type: 'title', text: '{{billTitle}}', align: 'center', border: 'line' },
      { type: 'title', text: '{{cancelled}}', align: 'center', border: 'box' },
      F(['billNo', ['billDate', 'Date'], ['patientName', 'Patient'], 'uhid', 'ageSex', 'mobile'], { cols: 2 }),
      F([['doctors', 'Doctor'], 'tariff', 'payer', 'employeeNo', 'claimNo', 'policyNo', 'referredBy'], { cols: 1, hideEmpty: true, plainValues: true }),
      { type: 'table', source: 'lines', mt: 2, cols: [{ key: 'no', label: '#' }, { key: 'service', label: 'Service' }, { key: 'qty', label: 'Qty' }, { key: 'rate', label: 'Rate' },
        { key: 'discount', label: 'Disc.' }, { key: 'amount', label: 'Amount' }] },
      { type: 'totals', width: 55, items: [{ key: 'gross', label: 'Gross amount', always: true }, { key: 'discount', label: 'Discount ({{discountReason}})' }, { key: 'tax', label: 'GST' },
        { key: 'roundOff', label: 'Round off' }, { key: 'net', label: 'Net amount', bold: true, always: true }, { key: 'paid', label: 'Paid', always: true },
        { key: 'credit', label: 'To be paid by {{payer}}' }, { key: 'free', label: 'Free ({{payer}})' }, { key: 'due', label: 'Balance due', bold: true }] },
      { type: 'text', body: '{{paidWords}}.', italic: true },
      { type: 'text', body: '{{receipts}}', size: 8.5 },
      { type: 'signatures', labels: ['Billed by: {{billedBy}}', 'Authorised signatory'], gap: 10 }] }),
    ADMISSION_SLIP: () => ({ page: { size: 'A5' }, blocks: [
      { type: 'letterhead', sub: 'Admission slip' },
      { type: 'text', heading: 'IP number', body: '{{ipNo}}', span: 7, size: 16, bold: true },
      { type: 'code', key: 'ipNo', kind: 'barcode', width: 50, height: 12, span: 5, align: 'right' },
      F([['name', 'Patient'], 'uhid', 'ageSex', 'mobile', 'address', 'admittedAt', 'admissionType', 'source', 'doctor', 'department', 'diagnosis', 'bed', 'payer',
        'memberPolicy', 'classCovered', 'attendant', 'mlc', 'allergies', 'depositTotal'], { style: 'table', cols: 1, hideEmpty: true }),
      { type: 'text', body: 'Upgrade: {{upgradeNote}}', box: true, mt: 3 },
      { type: 'signatures', labels: ['Patient / attendant', 'Admission desk ({{admittedBy}})'], gap: 14 }] }),
    IP_DEPOSIT: () => ({ page: { size: 'A5', landscape: true }, blocks: [
      { type: 'letterhead', sub: 'Advance deposit receipt' },
      F(['receiptNo', ['receivedAt', 'Date'], ['name', 'Patient'], 'uhid', 'ipNo', 'bedCode', 'doctor', 'mode', 'reference'], { style: 'table', cols: 2, hideEmpty: true }),
      { type: 'text', body: 'Amount: ₹ {{amount}}', size: 16, bold: true, mt: 2 },
      { type: 'text', body: '{{amountWords}}', italic: true },
      { type: 'text', body: 'Advance against the in-patient bill; adjusted in the final bill. Keep this receipt for the refund of any balance.', size: 8.5, mt: 2 },
      { type: 'signatures', labels: ['', 'Received by {{receivedBy}}'], gap: 12 }] }),
    PRESCRIPTION: () => ({ page: { size: 'A4', mt: 10, mr: 12, mb: 10, ml: 12, footer: 'Printed {{printedAt}} · Bring this prescription on your next visit' }, blocks: [
      { type: 'letterhead', sub: 'Department of {{department}} · Out-patient department', right: '{{doctor}}\n{{doctorQualification}}\n{{doctorDesignation}}\nReg. no. {{doctorRegNo}}' },
      { type: 'title', text: '{{draft}}', align: 'center', border: 'box' },
      F([['patientName', 'Patient'], 'uhid', ['visitDate', 'Date'], 'ageSex', ['visitNo', 'Visit'], 'token'], { cols: 3 }),
      { type: 'text', body: 'Allergies: {{allergies}}', bold: true },
      { type: 'divider' },
      { type: 'text', heading: 'Vitals', body: '{{vitals}}' }, { type: 'text', heading: 'Complaints', body: '{{complaints}}' },
      { type: 'text', heading: 'History', body: '{{history}}' }, { type: 'text', heading: 'Examination', body: '{{examination}}' },
      { type: 'text', heading: 'Diagnosis', body: '{{diagnosis}}' },
      { type: 'title', text: '℞', size: 16, when: { key: 'medicines', op: 'filled' } },
      { type: 'table', source: 'medicines', numbered: true, cols: [{ key: 'medicine', label: 'Medicine' }, { key: 'dose', label: 'Dose' }, { key: 'when', label: 'When' },
        { key: 'route', label: 'Route' }, { key: 'days', label: 'For' }, { key: 'qty', label: 'Qty' }, { key: 'instructions', label: 'Instructions' }] },
      { type: 'text', heading: 'Investigations / procedures advised', body: '{{investigations}}' },
      { type: 'text', heading: 'Advice', body: '{{advice}}' }, { type: 'text', heading: 'Referred to', body: '{{referrals}}' },
      { type: 'text', heading: 'Follow-up', body: '{{followUp}}' },
      { type: 'text', body: '{{doctor}}\nReg. no. {{doctorRegNo}}', align: 'right', mt: 12 }] }),
    LAB_REPORT: () => ({ page: { size: 'A4', mt: 10, mr: 12, mb: 10, ml: 12,
      footer: 'H high · L low · HH / LL critical · * abnormal. Results relate to the sample received. Printed {{printedAt}}' }, blocks: [
      { type: 'letterhead', sub: 'Department of Laboratory Medicine', right: 'LABORATORY REPORT', lab: true },
      { type: 'title', text: '{{provisional}}', align: 'center', border: 'box' },
      F([['patientName', 'Patient'], 'uhid', 'ageSex', 'sampleNo', 'referredBy', 'collectedAt', 'billNo', 'reportedAt'], { style: 'table', cols: 2 }),
      { type: 'table', source: 'results', groupBy: 'test', groupBy2: 'heading', boldFlagged: true, mt: 2,
        cols: [{ key: 'parameter', label: 'Test', width: 42 }, { key: 'resultFlag', label: 'Result', width: 18 }, { key: 'unit', label: 'Unit', width: 14 }, { key: 'ref', label: 'Biological reference interval' }] },
      { type: 'table', source: 'tests', heading: 'Comments and sign-off', noHeader: true, border: 'none', size: 8.5, cols: [{ key: 'test' }, { key: 'comment' }, { key: 'signedBy' }] },
      { type: 'title', text: '— End of report —', align: 'center', mt: 4 },
      { type: 'signatures', labels: ['Lab technician', 'Pathologist'], gap: 14 }] })
  };
  const starter = (doc) => (STARTERS[doc] ? STARTERS[doc]() : { page: { size: 'A4' }, blocks: [{ type: 'letterhead' }] });

  /* ================================================================ storage (API, or this browser in offline test mode) */
  const OFF = 'hmis.mock.printTemplates';
  const offList = () => H.store.get(OFF, []);
  const offSave = (list) => H.store.set(OFF, list);
  const api = {
    list: () => (H.config.offline ? Promise.resolve(offList().map((t) => Object.assign({}, t, { definition: undefined })))
      : H.api.get('/api/fx/print-templates')),
    one: (id) => (H.config.offline ? Promise.resolve(offList().find((t) => t.id === id)) : H.api.get('/api/fx/print-templates/one?id=' + id)),
    save(id, t) {
      if (!H.config.offline) return id ? H.api.put('/api/fx/print-templates?id=' + id, t) : H.api.post('/api/fx/print-templates', t);
      const list = offList();
      if (list.some((x) => x.docType === t.docType && x.name === t.name && x.id !== id)) return Promise.reject(new Error('There is already a template called ' + t.name + ' for this document'));
      const now = new Date().toISOString(), who = (H.auth.session() || { user: {} }).user.username;
      let row = id ? list.find((x) => x.id === id) : null;
      if (!row) { row = { id: Math.max(0, ...list.map((x) => x.id)) + 1, version: 0, isDefault: false }; list.push(row); }
      Object.assign(row, { docType: t.docType, name: t.name, facilityId: t.facilityId || null, definition: t.definition, active: t.active !== false,
        version: row.version + 1, updatedAt: now, updatedBy: who });
      if (!row.active) row.isDefault = false;
      offSave(list); return Promise.resolve(row);
    },
    setDefault(id, on) {
      if (!H.config.offline) return H.api.post('/api/fx/print-templates/default?id=' + id + '&on=' + (on ? 1 : 0), {});
      const list = offList(), t = list.find((x) => x.id === id);
      if (on) list.forEach((x) => { if (x.docType === t.docType && (x.facilityId || null) === (t.facilityId || null)) x.isDefault = false; });
      t.isDefault = !!on; offSave(list); return Promise.resolve(t);
    },
    async forDoc(doc) {
      if (H.config.offline) {
        const fac = (H.auth.session() || { user: {} }).user.facilityId || 1;
        const l = offList().filter((t) => t.docType === doc && t.isDefault && t.active !== false && (!t.facilityId || t.facilityId === fac));
        return l.sort((a, b) => (b.facilityId ? 1 : 0) - (a.facilityId ? 1 : 0))[0] || null;
      }
      return H.api.get('/api/fx/print-templates/default?doc=' + doc);
    }
  };

  /* ================================================================ printing */
  const cache = {};   // doc -> { at, tpl }
  async function defaultFor(doc) {
    const c = cache[doc];
    if (c && Date.now() - c.at < 60000) return c.tpl;
    const tpl = (await api.forDoc(doc)) || null;
    cache[doc] = { at: Date.now(), tpl };
    return tpl;
  }

  function printHtml(html) {
    const f = document.createElement('iframe');
    f.style.cssText = 'position:fixed;right:0;bottom:0;width:0;height:0;border:0';
    document.body.appendChild(f);
    f.contentDocument.open(); f.contentDocument.write(html); f.contentDocument.close();
    const go = () => { try { f.contentWindow.focus(); f.contentWindow.print(); } catch { /* blocked */ } setTimeout(() => f.remove(), 1500); };
    if (H.brand && H.brand.afterImages) H.brand.afterImages(f.contentDocument, go); else setTimeout(go, 100);
    return f;
  }

  /* ================================================================ designed layouts on print buttons (change 078) */
  // A document as data for the report layout designer: its fields, and the rows of one of its tables (bill lines, tests…).
  // Table columns are named table_column (e.g. lines_amount) so they never clash with the document's own fields.
  const LTYPE = { money: 'money', num: 'number', image: 'image' };
  function layoutSource(doc) {
    const d = DOCS[doc];
    const head = d.fields.map(([k, l, t]) => ({ key: k, label: l, type: LTYPE[t] || 'text' }));
    const tables = Object.entries(d.tables || {}).map(([tk, t]) => ({ key: tk, label: t.label,
      columns: t.cols.map(([k, l, ty]) => ({ key: tk + '_' + k, label: t.label + ' · ' + l, type: LTYPE[ty] || 'text' })) }));
    return { key: 'doc:' + doc, doc, isDoc: true, name: d.name, description: `What the “${d.name}” print button prints. Design it here, then in Settings choose to use it on the print button.`,
      head, tables, columns: head.concat(...tables.map((t) => t.columns)), page: d.page, loadHint: d.loadHint };
  }
  /** { columns, rows } for HMIS.layout.render: one row for each row of `table` (the document's fields repeated on each), or one row when there is no table. */
  function layoutData(doc, data, table) {
    const v = view(doc, data), src = layoutSource(doc);
    const t = src.tables.find((x) => x.key === table);
    const columns = src.head.concat(t ? t.columns : []);
    const val = (c, x) => (c.type === 'money' || c.type === 'number' ? (x == null || String(x).trim() === '' || isNaN(Number(String(x).replace(/,/g, ''))) ? null : Number(String(x).replace(/,/g, ''))) : x == null ? '' : x);
    const headVals = src.head.map((c) => val(c, v.f[c.key]));
    const lines = t ? (v.t[table] || []) : [];
    const rows = lines.length ? lines.map((r) => headVals.concat(t.columns.map((c) => val(c, r[c.key.slice(table.length + 1)])))) : [headVals.concat(t ? t.columns.map(() => null) : [])];
    return { columns, rows, count: lines.length || 1 };
  }
  const lcache = {};   // doc -> { at, list }
  async function designedFor(doc) {
    if (H.config.offline) return [];
    const c = lcache[doc];
    if (c && Date.now() - c.at < 60000) return c.list;
    const list = (await H.api.get('/api/fx/layouts/prints?doc=' + encodeURIComponent(doc))) || [];
    lcache[doc] = { at: Date.now(), list };
    return list;
  }
  let layoutLoad = null;
  function needLayout() {
    if (H.layout) return Promise.resolve();
    layoutLoad = layoutLoad || new Promise((res, rej) => { const s = document.createElement('script'); s.src = H.root() + 'assets/fx-layout.js'; s.onload = res; s.onerror = rej; document.head.appendChild(s); });
    return layoutLoad;
  }
  /** Prints `data` with a designed layout ({ name, layout }). */
  async function printLayout(lay, doc, data) {
    await needLayout();
    const L = lay.layout || {};
    const out = H.layout.render(L, layoutData(doc, data, L.docTable || null), {});
    return printHtml(H.layout.doc(lay.name, out));
  }
  /** Which design to print with, when the print button offers a choice. Resolves to a layout, 'STD' (the standard print) or null (cancelled). */
  function choose(doc, list) {
    return new Promise((resolve) => {
      const body = document.createElement('div');
      body.innerHTML = `<div style="display:grid;gap:6px">${list.map((x, i) => `<button type="button" class="btn${i === 0 ? ' btn-primary' : ''}" data-i="${i}">${esc(x.name)}</button>`).join('')}
        <button type="button" class="btn btn-ghost" data-i="std">Standard print</button></div>`;
      const dlg = H.ui.dialog({ title: 'Print ' + DOCS[doc].name.toLowerCase(), body, buttons: [{ label: 'Cancel', value: 'cancel' }] });
      let picked = null;
      body.addEventListener('click', (e) => { const b = e.target.closest('[data-i]'); if (!b) return; picked = b.dataset.i === 'std' ? 'STD' : list[Number(b.dataset.i)]; dlg.close('ok'); });
      dlg.result.then(() => resolve(picked));
      setTimeout(() => { const f = body.querySelector('button'); if (f) f.focus(); }, 30);
    });
  }

  /** Prints with a designed layout (Studio › Report layout designer) when one is set for this print button; otherwise the default template;
   *  otherwise calls fallback() (the built-in print). */
  async function run(doc, data, fallback) {
    let list = [];
    try { list = await designedFor(doc); } catch { list = []; }
    if (list.length) {
      const def = list.filter((x) => x.printUse === 'DEFAULT'), more = list.filter((x) => x.printUse !== 'DEFAULT');
      const pick = more.length ? await choose(doc, def.concat(more)) : def[0];
      if (pick === null) return undefined;
      if (pick !== 'STD') {
        try { return await printLayout(pick, doc, data); }
        catch (e) {
          if (H.ui && H.ui.toast) H.ui.toast(`The design "${pick.name}" could not be printed (${e.message}); printed the standard layout`, 'error');
        }
      }
    }
    return standard(doc, data, fallback);
  }

  /** Prints with the default template, or calls fallback() (the built-in print) when there is none or it fails. */
  async function standard(doc, data, fallback) {
    let tpl = null;
    try { tpl = await defaultFor(doc); } catch { tpl = null; }
    if (!tpl || !tpl.definition) return fallback ? fallback() : undefined;
    try {
      const vm = view(doc, data);
      return printHtml(render(tpl.definition, vm, { title: tpl.name }));
    } catch (e) {
      if (H.ui && H.ui.toast) H.ui.toast(`The print template "${tpl.name}" could not be used (${e.message}); printed the standard layout`, 'error');
      return fallback ? fallback() : undefined;
    }
  }

  H.print = { DOCS, COMMON_FIELDS, PAGE_NAMES, FONTS, view, render, starter, run, standard, layoutSource, layoutData, printLayout, api, printHtml, qrSvg, barcodeSvg, qrMatrix, words, labelOf, clearCache: () => { Object.keys(cache).forEach((k) => delete cache[k]); Object.keys(lcache).forEach((k) => delete lcache[k]); } };
})();
