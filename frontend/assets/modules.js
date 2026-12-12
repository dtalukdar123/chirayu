/*
 * HMIS module and menu definition.
 * One source for the home tiles, the side menu and the menu search.
 * A screen with `href` is built; a screen without one is planned and shows as "Coming in phase N".
 * Paths in `href` are relative to the frontend root folder.
 */
(function () {
  const domains = [
    { id: 'access', name: 'Patient access', color: '#2E6DB0' },
    { id: 'clinical', name: 'Clinical care', color: '#0B8466' },
    { id: 'inpatient', name: 'Inpatient services', color: '#6F4BB0' },
    { id: 'diagnostics', name: 'Diagnostics', color: '#B4730C' },
    { id: 'revenue', name: 'Revenue cycle', color: '#B0442E' },
    { id: 'supply', name: 'Supply chain', color: '#5A6B2B' },
    { id: 'governance', name: 'Records and administration', color: '#4E5E69' }
  ];

  // Shorthand: s(name, href?, phase?)
  // opts.newTab: opens in its own browser tab (screens shown on a TV or second monitor).
  const s = (name, href, phase, opts) => Object.assign({ name, href: href || null, phase: phase || null }, opts || {});
  // Work waiting, shown as task tiles on the module page (and added up on the home tile). The count comes from GET /api/tasks
  // (Framework/TaskBoard.cs, which also decides who sees it). kind: 'alert' (urgent), 'todo' (to be done), 'info' (how things stand).
  const t = (key, name, href, kind, hint) => ({ key, name, href, kind: kind || 'todo', hint: hint || '' });

  const modules = [
    {
      id: 'front-office', name: 'Front Office', domain: 'access', icon: 'desk', phase: 0,
      summary: 'Register patients, book appointments, OP billing',
      tasks: [
        t('fo.abha', 'ABHA Scan and Share waiting', 'front-office/abha-queue.html', 'todo', 'Patients who shared their ABHA profile at a counter'),
        t('fo.queue', 'Waiting in the OPD queue', 'front-office/opd-queue.html', 'todo', 'Patients who have arrived and not yet seen'),
        t('fo.appt', "Today's appointments not arrived", 'front-office/appointment-list.html', 'todo', 'Mark them arrived when they come'),
        t('fo.unbilled', 'Visits today not billed', 'front-office/op-bill.html', 'todo', 'Consultation fee still to be billed'),
        t('fo.orders', 'Patients with orders to bill', 'front-office/orders-to-bill.html', 'todo', 'Tests and procedures ordered by doctors'),
        t('fo.discount', 'Discounts waiting for approval', 'front-office/discount-approvals.html', 'alert'),
        t('fo.due', 'Bills with money due', 'front-office/bills.html', 'todo', 'From the last 30 days'),
        t('fo.registered', 'Registered today', 'front-office/patient-search.html', 'info'),
        t('fo.billed', 'Bills made today', 'front-office/bills.html', 'info')],
      groups: [
        { name: 'Patients', screens: [
          s('Register patient', 'front-office/patient-registration.html'),
          s('Find patient', 'front-office/patient-search.html'),
          s('ABHA Scan and Share', 'front-office/abha-queue.html'),
          s('Merge duplicate records', null, 1),
          s('Mark patient deceased', null, 1),
          s('Family linking', null, 1),
          s('Patient documents', null, 1)
        ]},
        { name: 'Appointments', screens: [
          s('Book appointment', 'front-office/appointments.html'), s('Appointment list', 'front-office/appointment-list.html'), s('Book in bulk', 'front-office/appointment-list.html?tab=bulk'), s('Doctor schedules', 'admin/doctors.html'),
          s('Block schedule', 'admin/doctors.html#leave'), s('Doctor roster', null, 1),
          s('Health check-up booking', null, 1), s('Home care booking', null, 1)
        ]},
        { name: 'OP billing', screens: [
          s('OP bill', 'front-office/op-bill.html'), s('Orders to bill', 'front-office/orders-to-bill.html'), s('Bills and receipts', 'front-office/bills.html'), s('Discount approvals', 'front-office/discount-approvals.html'),
          s('Deposits', null, 1), s('Refund approval', null, 1), s('Surgery and medical estimate', null, 1), s('Price enquiry', null, 1)
        ]},
        { name: 'Queues', screens: [ s('Consultation queue', 'front-office/opd-queue.html'), s('Registration queue', null, 1) ] }
      ]
    },
    {
      id: 'queue', name: 'Queue Display', domain: 'access', icon: 'queue', phase: 1,
      summary: 'Token screens for OPD, lab and pharmacy',
      groups: [{ name: 'Queues', screens: [s('OPD token display', 'queue/display.html', null, { newTab: true }), s('Lab queue', null, 1), s('Pharmacy queue', null, 1)] }]
    },
    {
      id: 'plans', name: 'Health Plans', domain: 'access', icon: 'plan', phase: 6,
      summary: 'Individual and family plans, prepaid wallet',
      groups: [{ name: 'Plans', screens: [s('Create plan', null, 6), s('Assign plan', null, 6), s('Plan ledger', null, 6), s('Patient wallet', null, 6)] }]
    },
    {
      id: 'physician', name: 'Doctor Workbench', domain: 'clinical', icon: 'steth', phase: 1,
      summary: 'Worklists, EMR, orders, prescriptions',
      tasks: [
        t('doc.waiting', 'My patients waiting', 'doctor/worklist.html', 'todo'),
        t('doc.drafts', 'Notes not finished', 'doctor/worklist.html', 'alert', 'Consultations saved as draft'),
        t('doc.referrals', 'Referrals to me', 'doctor/worklist.html?tab=ref', 'todo'),
        t('doc.sign', 'Nursing forms to countersign', 'nursing/station.html?mine=1', 'todo', 'Care plans, verbal orders, restraint'),
        t('doc.inpatients', 'My in-patients', 'nursing/station.html?mine=1', 'info'),
        t('doc.seen', 'Seen today', 'doctor/worklist.html', 'info')],
      groups: [
        { name: 'Worklists', screens: [s('OPD worklist', 'doctor/worklist.html'), s('Referrals to me', 'doctor/worklist.html?tab=ref'), s('My in-patients', 'nursing/station.html?mine=1'), s('Emergency', null, 4)] },
        { name: 'Records', screens: [s('Discharge summary', null, 2)] }
      ]
    },
    {
      id: 'nursing', name: 'Nursing', domain: 'clinical', icon: 'nurse', phase: 1,
      summary: 'Station board, vitals with NEWS2, medicine chart, intake-output, handover',
      tasks: [
        t('nur.overdue', 'Medicine doses overdue', 'nursing/station.html', 'alert', 'More than an hour late today'),
        t('nur.high', 'NEWS2 5 or more', 'nursing/station.html', 'alert', 'Inform the doctor; vitals every hour'),
        t('nur.vitals', 'Vitals due', 'nursing/station.html', 'todo', 'From the last NEWS2'),
        t('nur.neworders', 'Patients with new doctor orders', 'nursing/station.html', 'todo', 'Read and acknowledge'),
        t('nur.forms', 'NABH forms overdue', 'nursing/station.html', 'alert', 'Assessments past their time limit'),
        t('nur.sign', 'Forms waiting for my check', 'nursing/station.html', 'todo', 'Second-nurse checks, transfers, pre-op'),
        t('nur.tests', 'Investigations not done yet', 'nursing/station.html', 'todo'),
        t('nur.patients', 'Patients in my stations', 'nursing/station.html', 'info')],
      groups: [
        { name: 'Ward work', screens: [s('Nursing station board', 'nursing/station.html')] },
        { name: 'Set-up', screens: [s('NABH forms set-up', 'nursing/forms-setup.html')] },
        { name: 'Medication', screens: [s('Drug requests', null, 2), s('Drug returns', null, 2)] },
        { name: 'Orders', screens: [s('Blood requisition', null, 3), s('Diet status', null, 2)] }
      ]
    },
    {
      id: 'emergency', name: 'Emergency', domain: 'clinical', icon: 'er', phase: 1,
      summary: 'Registration incl. unknown patients, triage, bays, MLC, doctor, disposition',
      tasks: [
        t('er.red', 'Red patients in the emergency', 'er/board.html', 'alert'),
        t('er.untriaged', 'Waiting for triage', 'er/board.html', 'alert', 'Registered, not triaged yet'),
        t('er.unseen', 'Waiting for a doctor', 'er/board.html', 'todo'),
        t('er.police', 'MLC: police not informed', 'er/register.html?mlc=1', 'todo', 'Medico-legal cases of the last 3 days'),
        t('er.observation', 'Under observation', 'er/board.html', 'info'),
        t('er.inside', 'In the emergency now', 'er/board.html', 'info'),
        t('er.today', 'Came today', 'er/register.html', 'info')],
      groups: [
        { name: 'Emergency', screens: [s('Emergency board', 'er/board.html'), s('Register a patient', 'er/board.html?new=1'), s('Emergency register', 'er/register.html'), s('Medico-legal register', 'er/register.html?mlc=1')] },
        { name: 'Billing', screens: [s('Emergency billing (OP Bill)', 'front-office/op-bill.html')] },
        { name: 'Set-up', screens: [s('Emergency bays', 'er/setup.html')] }
      ]
    },
    {
      id: 'icu', name: 'Critical Care', domain: 'clinical', icon: 'icu', phase: 4,
      summary: 'ICU flowsheets, ventilator and infusion charting',
      groups: [{ name: 'ICU', screens: [s('ICU patient board', null, 4), s('Hourly flowsheet', null, 4), s('Severity scores', null, 4)] }]
    },
    {
      id: 'ot', name: 'Operation Theatre', domain: 'clinical', icon: 'ot', phase: 4,
      summary: 'OT scheduling, surgery records, consumables',
      groups: [{ name: 'Theatre', screens: [s('OT schedule', null, 4), s('Surgery request', null, 4), s('Surgical safety checklist', null, 4), s('OT consumables', null, 4), s('Surgery billing', null, 4)] }]
    },
    {
      id: 'daycare', name: 'Day Care and Dialysis', domain: 'clinical', icon: 'daycare', phase: 4,
      summary: 'Day-care admissions, dialysis, chemotherapy',
      groups: [{ name: 'Day care', screens: [s('Day-care worklist', null, 4), s('Dialysis sessions', null, 4), s('Rehabilitation worklist', null, 4)] }]
    },
    {
      id: 'adt', name: 'Admissions and Beds', domain: 'inpatient', icon: 'bed', phase: 2,
      summary: 'Admission, bed board, transfers, discharge',
      tasks: [
        t('adt.urgent', 'Urgent admissions advised', 'ipd/admit.html?m=adt#advice', 'alert'),
        t('adt.advice', 'Admission advice waiting', 'ipd/admit.html?m=adt#advice', 'todo', 'Advised by OPD doctors, not yet admitted'),
        t('adt.free', 'Beds free now', 'ipd/bed-board.html?m=adt', 'info'),
        t('adt.inpatients', 'Patients admitted', 'ipd/admit.html?m=adt#list', 'info'),
        t('adt.today', 'Admitted today', 'ipd/admit.html?m=adt#list', 'info'),
        t('adt.blocked', 'Beds blocked or under maintenance', 'ipd/bed-board.html?m=adt', 'todo')],
      groups: [
        { name: 'Admission', screens: [s('Admit patient', 'ipd/admit.html?m=adt'), s('Admitted patients', 'ipd/admit.html?m=adt#list'), s('Admission advice from OPD', 'ipd/admit.html?m=adt#advice'), s('Bed booking', null, 2), s('Pre-authorisation', null, 2)] },
        { name: 'Beds', screens: [s('Bed board', 'ipd/bed-board.html?m=adt'), s('Bed transfer', 'ipd/bed-board.html?m=adt'), s('Release retained bed', null, 2)] },
        { name: 'Deposits', screens: [s('IP deposit', 'ipd/admit.html?m=adt#list'), s('IP bill, refund and discharge', 'billing/ip-bill.html?m=adt')] },
        { name: 'Masters', screens: [s('Wards, rooms and beds', 'admin/wards.html?m=adt'), s('Bed types and charges', 'admin/ipd-setup.html?m=adt'),
          s('Nursing stations', 'admin/ipd-setup.html?m=adt#ns')] }
      ]
    },
    {
      id: 'diet', name: 'Diet and Kitchen', domain: 'inpatient', icon: 'diet', phase: 6,
      summary: 'Diet orders, menus, meal tickets',
      groups: [{ name: 'Diet', screens: [s('Diet plan', null, 6), s('Meal orders', null, 6), s('Tray labels', null, 6), s('Diet masters', null, 6)] }]
    },
    {
      id: 'housekeeping', name: 'Housekeeping', domain: 'inpatient', icon: 'broom', phase: 6,
      summary: 'Bed cleaning and patient transport',
      groups: [{ name: 'Housekeeping', screens: [s('Bed cleaning worklist', null, 6), s('Patient transport', null, 6)] }]
    },
    {
      id: 'sample', name: 'Sample Collection', domain: 'diagnostics', icon: 'tube', phase: 1,
      summary: 'Phlebotomy, barcodes, dispatch',
      tasks: [
        t('smp.pending', 'Tests waiting for a sample', 'lab/collection.html', 'todo'),
        t('smp.today', 'Samples collected today', 'lab/collection.html', 'info')],
      groups: [{ name: 'Samples', screens: [s('Collect samples', 'lab/collection.html'), s('Dispatch to lab', null, 3), s('Home collection', null, 3)] }]
    },
    {
      id: 'lab', name: 'Laboratory', domain: 'diagnostics', icon: 'lab', phase: 1,
      summary: 'Results entry, verification, analyzer interface',
      tasks: [
        t('lab.critical', 'Critical results (48 h)', 'lab/worklist.html?show=CRIT', 'alert', 'Tell the doctor at once'),
        t('lab.receive', 'Samples to receive', 'lab/worklist.html', 'todo'),
        t('lab.result', 'Results to enter', 'lab/worklist.html', 'todo'),
        t('lab.verify', 'Results to verify', 'lab/worklist.html', 'todo'),
        t('lab.verified', 'Reports released today', 'lab/worklist.html', 'info')],
      groups: [
        { name: 'Bench', screens: [s('Lab worklist (receive, results, verify)', 'lab/worklist.html'), s('Critical results', 'lab/worklist.html?show=CRIT')] },
        { name: 'Set-up', screens: [s('Lab tests and parameters', 'lab/tests.html'), s('Analyzer interface', null, 3)] }
      ]
    },
    {
      id: 'radiology', name: 'Radiology and Imaging', domain: 'diagnostics', icon: 'scan', phase: 3,
      summary: 'Worklists, reporting, PACS link',
      groups: [{ name: 'Imaging', screens: [s('Imaging worklist', null, 3), s('Report entry', null, 3), s('Report templates', null, 3)] }]
    },
    {
      id: 'bloodbank', name: 'Blood Bank', domain: 'diagnostics', icon: 'blood', phase: 3,
      summary: 'Donors, components, cross-match, issue',
      groups: [{ name: 'Blood bank', screens: [s('Donor registration', null, 3), s('Component stock', null, 3), s('Cross-match and issue', null, 3)] }]
    },
    {
      id: 'billing', name: 'IP Billing', domain: 'revenue', icon: 'bill', phase: 2,
      summary: 'Interim and final bills, clearances, discounts',
      groups: [{ name: 'Billing', screens: [s('IP bill', 'billing/ip-bill.html?m=billing'), s('Discharged patients', 'billing/ip-bill.html?m=billing#discharged'), s('Due settlement', 'front-office/bills.html?m=billing'), s('Discount approvals', 'front-office/discount-approvals.html?m=billing')] },
        { name: 'Masters', screens: [s('Packages', 'billing/packages.html?m=billing'), s('Services and prices', 'admin/services.html?m=billing'), s('Tariffs', 'admin/tariffs.html?m=billing')] }]
    },
    {
      id: 'claims', name: 'Insurance and Claims', domain: 'revenue', icon: 'claim', phase: 6,
      summary: 'TPA claims, receipts, ageing',
      groups: [{ name: 'Claims', screens: [s('Claim submission', null, 6), s('Payment receipts', null, 6), s('Claim ageing', null, 6)] }]
    },
    {
      id: 'payout', name: 'Doctor Payout', domain: 'revenue', icon: 'payout', phase: 6,
      summary: 'Contracts and payout computation',
      groups: [{ name: 'Payout', screens: [s('Doctor contracts', null, 6), s('Compute payout', null, 6)] }]
    },
    {
      id: 'pharmacy', name: 'Pharmacy', domain: 'supply', icon: 'pill', phase: 1,
      summary: 'OP sales, IP issue and returns',
      tasks: [
        t('ph.expired', 'Expired batches in stock', 'scm/stock.html?m=pharmacy', 'alert', 'Take them off the shelf'),
        t('ph.expiring', 'Batches expiring in 90 days', 'scm/stock.html?m=pharmacy', 'todo'),
        t('ph.low', 'Items below reorder level', 'scm/stock.html?m=pharmacy', 'todo')],
      groups: [
        { name: 'Pharmacy', screens: [s('OP sale', null, 1), s('IP issue', 'scm/ip-issue.html?m=pharmacy'), s('IP return', null, 2), s('Prescription review', null, 2)] },
        { name: 'Stock', screens: [s('Stock enquiry', 'scm/stock.html?m=pharmacy'), s('Opening stock', 'scm/opening.html?m=pharmacy')] },
        { name: 'Masters', screens: [s('Stores', 'admin/stores.html?m=pharmacy'), s('Item master', 'admin/items.html?m=pharmacy'), s('Vendors', 'admin/vendors.html?m=pharmacy'), s('Item groups, categories and PO approval', 'admin/scm-setup.html?m=pharmacy')] }
      ]
    },
    {
      id: 'inventory', name: 'Stores and Purchase', domain: 'supply', icon: 'box', phase: 1,
      summary: 'Stock, indents, purchase orders, GRN',
      tasks: [
        t('inv.expired', 'Expired batches in stock', 'scm/stock.html', 'alert'),
        t('inv.expiring', 'Batches expiring in 90 days', 'scm/stock.html', 'todo'),
        t('inv.low', 'Items below reorder level', 'scm/stock.html', 'todo')],
      groups: [
        { name: 'Stock', screens: [s('Stock enquiry', 'scm/stock.html'), s('Opening stock', 'scm/opening.html')] },
        { name: 'Stores', screens: [s('Indent', null, 1), s('Issue against indent', null, 1), s('Receive issued stock', null, 1), s('Department return', null, 1), s('Physical stock verification', null, 1)] },
        { name: 'Purchase', screens: [s('Purchase request', null, 1), s('Purchase order', null, 1), s('PO approval', null, 1), s('Goods receipt (GRN)', null, 1), s('Purchase return', null, 1)] },
        { name: 'Masters', screens: [s('Stores', 'admin/stores.html?m=inventory'), s('Item master', 'admin/items.html?m=inventory'), s('Vendors', 'admin/vendors.html?m=inventory'), s('Item groups, categories and PO approval', 'admin/scm-setup.html?m=inventory')] }
      ]
    },
    {
      id: 'cssd', name: 'CSSD', domain: 'supply', icon: 'steam', phase: 5,
      summary: 'Sterilisation tracking',
      groups: [{ name: 'CSSD', screens: [s('Sterilisation cycle', null, 5), s('Instrument sets', null, 5)] }]
    },
    {
      id: 'assets', name: 'Asset Management', domain: 'supply', icon: 'box', phase: 1,
      summary: 'Every asset of every team: biomedical, IT, engineering, furniture, vehicles',
      tasks: [
        t('ast.down', 'Assets out of order', 'asset/register.html?due=down', 'alert'),
        t('ast.intake', 'Received in Stores, not registered', 'asset/intake.html', 'todo'),
        t('ast.ppm', 'Maintenance due in 30 days', 'maint/ppm.html', 'todo'),
        t('ast.contract', 'Warranty or contract ending in 60 days', 'asset/register.html?due=contract', 'todo'),
        t('ast.total', 'Assets in the register', 'asset/register.html', 'info')],
      groups: [
        { name: 'Assets', screens: [s('Asset register', 'asset/register.html'), s('Contracts and warranties ending', 'asset/register.html?due=contract'), s('Assets out of order', 'asset/register.html?due=down')] },
        { name: 'From Stores', screens: [s('Register assets received', 'asset/intake.html'), s('Stores items that are assets', 'asset/setup.html?tab=items')] },
        { name: 'Set-up', screens: [s('Teams and categories', 'asset/setup.html')] }
      ]
    },
    {
      id: 'maint', name: 'Complaints & Maintenance', domain: 'supply', icon: 'wrench', phase: 1,
      summary: 'Raise complaints, work orders with response times, preventive maintenance',
      tasks: [
        t('my.confirm', 'My complaints fixed: please confirm', 'maint/complaints.html', 'alert'),
        t('my.complaints', 'My complaints open', 'maint/complaints.html', 'info'),
        t('mnt.late', 'Jobs past their fix time', 'maint/queue.html', 'alert'),
        t('mnt.unassigned', 'Complaints not assigned', 'maint/queue.html', 'todo'),
        t('mnt.mine', 'Jobs given to me', 'maint/queue.html?scope=assigned', 'todo'),
        t('mnt.ppm', 'Preventive maintenance jobs open', 'maint/ppm.html', 'todo')],
      groups: [
        { name: 'Complaints', screens: [s('Raise a complaint', 'maint/complaints.html?raise=1'), s('My complaints', 'maint/complaints.html')] },
        { name: 'Work', screens: [s('Work queue', 'maint/queue.html'), s('My jobs', 'maint/queue.html?scope=assigned'), s('Preventive maintenance', 'maint/ppm.html')] },
        { name: 'Set-up', screens: [s('Team members and response times', 'maint/setup.html')] }
      ]
    },
    {
      id: 'mrd', name: 'Medical Records', domain: 'governance', icon: 'folder', phase: 6,
      summary: 'Files, ICD coding, certificates',
      groups: [{ name: 'Records', screens: [s('File movement', null, 6), s('ICD coding', null, 6), s('Record requests', null, 6)] }]
    },
    {
      id: 'quality', name: 'Quality and Safety', domain: 'governance', icon: 'shield', phase: 6,
      summary: 'Incidents, NABH indicators',
      groups: [{ name: 'Quality', screens: [s('Report incident', null, 6), s('Quality indicators', null, 6)] }]
    },
    {
      id: 'reports', name: 'Reports', domain: 'governance', icon: 'chart', phase: 6,
      summary: 'Report library and dashboards',
      groups: [{ name: 'Reports', screens: [s('Report library', 'framework/report.html', null, { open: true }), s('Census', null, 2), s('Revenue dashboards', null, 'F3')] }]
    },
    {
      id: 'studio', name: 'Studio', domain: 'governance', icon: 'studio', phase: 'F',
      summary: 'Design your own forms, menus, reports, prints, dashboards and messages',
      tasks: [
        t('fx.failed', 'Messages that failed (7 days)', 'framework/messages.html', 'alert')],
      groups: [
        { name: 'Build', screens: [s('Form designer', 'framework/form-designer.html'), s('Data lists', 'framework/data-lists.html'), s('Report designer', 'framework/report-designer.html'), s('SQL queries', 'framework/sql-queries.html'), s('Print templates', 'framework/print-designer.html'), s('Dashboard designer', 'framework/dashboard-designer.html'), s('Messages and schedules', 'framework/messages.html'), s('Menu builder', 'framework/menu-builder.html')] },
        { name: 'Use', screens: [s('Dashboards', 'framework/dashboard.html'), s('Report library', 'framework/report.html')] }
      ]
    },
    {
      id: 'admin', name: 'Masters and Access', domain: 'governance', icon: 'gear', phase: 0,
      summary: 'Organisation and units, wards and beds, departments, employees, doctors, users and lists',
      groups: [
        { name: 'Organisation', screens: [s('Organisation, logo and units', 'admin/organisation.html'), s('Departments', 'admin/departments.html'), s('Designations', 'admin/lookups.html?type=DESIGNATION')] },
        { name: 'People', screens: [s('Employees', 'admin/employees.html'), s('Doctors and OPD schedules', 'admin/doctors.html'), s('Doctor qualifications', 'admin/lookups.html?type=DOC_QUAL')] },
        { name: 'Access', screens: [s('Users', 'admin/users.html'), s('Roles and permissions', 'admin/roles.html')] },
        { name: 'Integrations', screens: [s('ABDM set-up', 'admin/abdm.html')] },
        { name: 'Lists', screens: [s('Lists and codes', 'admin/lookups.html'), s('Locations: states, districts, cities', 'admin/locations.html')] },
        { name: 'Clinical', screens: [s('Drug list', 'admin/drugs.html'), s('Medicine forms, routes and instructions', 'admin/lookups.html?type=MED_INSTR')] },
        { name: 'Wards and beds', screens: [s('Wards, rooms and beds', 'admin/wards.html'), s('Bed types and charges', 'admin/ipd-setup.html'), s('Nursing stations', 'admin/ipd-setup.html#ns')] },
        { name: 'Stores and purchase', screens: [s('Stores', 'admin/stores.html'), s('Item master', 'admin/items.html'), s('Vendors', 'admin/vendors.html'), s('Item groups, categories and PO approval', 'admin/scm-setup.html')] },
        { name: 'Billing', screens: [s('Services and prices', 'admin/services.html'), s('Tariffs', 'admin/tariffs.html'), s('In-patient packages', 'billing/packages.html'), s('Payer types', 'admin/payer-types.html'), s('Companies and insurers', 'admin/payers.html'), s('Service groups and types', 'admin/service-groups.html')] }
      ]
    }
  ];

  // Which permission opens each built screen (any one of them is enough; the Administrator role opens all).
  // The menu and home tiles hide a screen the signed-in user cannot use. The server still checks every request.
  // Ticking a screen on Roles and permissions also gives the role the first permission listed for it.
  // A built screen not listed here needs no permission (raise a complaint, report library): its tick alone decides.
  const screenPerms = {
    'queue/display.html': ['opd.queue', 'opd.book'],
    'scm/ip-issue.html': ['phm.ipissue'],
    'front-office/patient-registration.html': ['patient.register', 'patient.edit'],
    'front-office/patient-search.html': ['patient.view'],
    'front-office/abha-queue.html': ['patient.register', 'patient.edit'],
    'admin/abdm.html': ['abdm.manage'],
    'front-office/appointments.html': ['opd.book'],
    'front-office/appointment-list.html': ['opd.book', 'opd.queue'],
    'front-office/opd-queue.html': ['opd.queue', 'opd.book'],
    'front-office/op-bill.html': ['bill.create'],
    'front-office/orders-to-bill.html': ['bill.create'],
    'admin/stores.html': ['scm.masters'],
    'ipd/admit.html': ['ipd.admit'],
    'ipd/bed-board.html': ['ipd.masters', 'ipd.admit'],
    'billing/ip-bill.html': ['ipbill.manage', 'ipd.admit'],
    'billing/packages.html': ['masters.billing'],
    'admin/wards.html': ['ipd.masters'],
    'admin/ipd-setup.html': ['ipd.masters'],
    'admin/items.html': ['scm.masters', 'scm.stock.view'],
    'admin/vendors.html': ['scm.masters'],
    'admin/scm-setup.html': ['scm.masters'],
    'scm/stock.html': ['scm.stock.view'],
    'scm/opening.html': ['scm.opening'],
    'front-office/bills.html': ['bill.create', 'bill.cancel', 'bill.discount.approve'],
    'front-office/discount-approvals.html': ['bill.discount.approve', 'bill.create'],
    'framework/form-designer.html': ['fx.forms.design'],
    'framework/data-lists.html': ['fx.datalists.design'],
    'framework/report-designer.html': ['fx.reports.design'],
    'framework/print-designer.html': ['fx.prints.design'],
    'framework/dashboard-designer.html': ['fx.dashboards.design'],
    'framework/messages.html': ['fx.messages.manage'],
    'framework/sql-queries.html': ['fx.reports.sql'],
    'framework/menu-builder.html': ['fx.menu.design'],
    'admin/departments.html': ['opd.masters', 'masters.facilities'],
    'admin/organisation.html': ['masters.facilities'],
    'admin/doctors.html': ['opd.masters', 'opd.book'],
    'admin/employees.html': ['masters.employees'],
    'admin/users.html': ['admin.users'],
    'admin/roles.html': ['admin.users'],
    'admin/lookups.html': ['masters.lookups'],
    'admin/locations.html': ['masters.lookups'],
    'admin/services.html': ['masters.billing'],
    'admin/tariffs.html': ['masters.billing'],
    'admin/payers.html': ['masters.billing'],
    'admin/payer-types.html': ['masters.billing'],
    'admin/service-groups.html': ['masters.billing'],
    'admin/drugs.html': ['emr.masters'],
    'doctor/worklist.html': ['emr.view', 'emr.write'],
    'lab/collection.html': ['lab.collect'],
    'lab/worklist.html': ['lab.result', 'lab.verify'],
    'lab/tests.html': ['lab.masters', 'lab.result', 'lab.verify'],
    'asset/register.html': ['assets.view', 'assets.manage', 'mnt.work', 'mnt.manage'],
    'asset/intake.html': ['assets.manage'],
    'asset/setup.html': ['assets.manage'],
    'maint/queue.html': ['mnt.work', 'mnt.manage'],
    'maint/ppm.html': ['mnt.work', 'mnt.manage'],
    'maint/setup.html': ['mnt.manage'],
    'er/board.html': ['er.desk', 'er.clinical', 'er.manage'],
    'er/register.html': ['er.desk', 'er.clinical', 'er.manage'],
    'er/setup.html': ['er.manage'],
    'nursing/forms-setup.html': ['nur.manage', 'nur.chart', 'nur.view'],
    'nursing/station.html': ['nur.chart', 'nur.view', 'emr.view', 'emr.write', 'er.clinical']
  };

  /* ---- who sees which screen (used by the menu in hmis.js and by Roles and permissions) ----
   * Each role ticks menu screens on Roles and permissions (key "module/screen name", stored in sec.RoleScreen).
   * A role whose screens were never saved keeps the older rule, byPermissions() below.
   * Planned screens (no href) are never shown in the menu, whatever is ticked. */
  const screenKey = (m, sc) => m.id + '/' + sc.name;
  const needOf = (href) => (href ? screenPerms[href.split(/[?#]/)[0]] || null : null);
  /** Older rule: a listed screen shows with one of its permissions; an unlisted one marked open shows for everyone;
   *  any other unlisted one shows only beside another screen of the same module that the role opens. */
  function byPermissions(m, can) {
    const out = new Set();
    const listedOk = (sc) => { const n = needOf(sc.href); return !!n && (!n.length || n.some(can)); };
    const any = m.groups.some((g) => g.screens.some((sc) => sc.href && listedOk(sc)));
    m.groups.forEach((g) => g.screens.forEach((sc) => {
      if (!sc.href) return;
      const n = needOf(sc.href);
      if (n ? listedOk(sc) : (sc.open || any)) out.add(screenKey(m, sc));
    }));
    return out;
  }

  window.HMIS_MENU = { domains, modules, screenPerms, screenKey, needOf, byPermissions };
})();
