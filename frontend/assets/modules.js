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
    { id: 'governance', name: 'Records and administration', color: '#4E5E69' },
    { id: 'people', name: 'Human resources', color: '#8A4B7A' }
  ];

  // Shorthand: s(name, href?, phase?)
  // opts.newTab: opens in its own browser tab (screens shown on a TV or second monitor).
  const s = (name, href, phase, opts) => Object.assign({ name, href: href || null, phase: phase || null }, opts || {});
  // Work waiting, shown as task tiles on the module page (and added up on the home tile). The count comes from GET /api/tasks
  // (Framework/TaskBoard.cs, which also decides who sees it). kind: 'alert' (urgent), 'todo' (to be done), 'info' (how things stand).
  const t = (key, name, href, kind, hint) => ({ key, name, href, kind: kind || 'todo', hint: hint || '' });

  const modules = [
    {
      id: 'hrms', name: 'HRMS', domain: 'people', icon: 'users', phase: 7,
      summary: 'Hiring to exit: requisitions, openings, interviews, offers, joining',
      tasks: [
        t('hr.myreq', 'My requisitions returned for correction', 'hr/requisitions.html?tab=mine&status=RETURNED', 'todo'),
        t('hr.reqapprove', 'Requisitions (MRF) waiting for my approval', 'hr/mrf-approvals.html', 'alert'),
        t('hr.reqcheck', 'Approved requisitions: job opening to make', 'hr/mrf-register.html?status=APPROVED', 'todo'),
        t('hr.new', 'New applications to screen', 'hr/review.html', 'todo'),
        t('hr.review', 'Candidates waiting for my review', 'hr/review.html', 'todo'),
        t('hr.cbtlive', 'CBT: candidates writing the exam now', 'hr/cbt-monitor.html', 'info'),
        t('hr.psych', 'Psychometric profiles to review', 'hr/cbt-psych.html', 'todo'),
        t('hr.myint', 'Interviews given to me', 'hr/interviews.html', 'todo'),
        t('hr.inttoday', 'Interviews today', 'hr/interviews.html', 'info'),
        t('hr.selected', 'Selected: letter of intent to issue', 'hr/candidates.html', 'todo'),
        t('hr.offered', 'LOIs waiting for the candidate', 'hr/candidates.html', 'info'),
        t('hr.docs', 'Joining documents to verify', 'hr/joining.html', 'todo'),
t('hr.joining', 'Joining in the next 7 days', 'hr/joining.html', 'info'),
        t('hr.leaveme', 'Leave waiting for my approval', 'hr/leave.html?tab=approve', 'alert'),
        t('hr.induct', 'New joiners with induction items overdue', 'hr/induction.html', 'todo'),
        t('hr.probation', 'Probation ending in 30 days or past', 'hr/probation.html', 'todo'),
        t('hr.missing', 'Missing punches yesterday', 'hr/attendance.html?tab=day&show=MISSING', 'todo'),
        t('hr.claimme', 'Reimbursement claims waiting for my approval', 'hr/reimbursements.html?tab=approve', 'alert'),
        t('hr.payrun', 'Payroll months not locked yet', 'hr/payroll.html', 'todo'),
        t('hr.paytopay', 'Locked payroll: salary to be paid', 'hr/payroll.html', 'todo'),
        t('hr.apprself', 'My appraisal: self review to send', 'hr/appraisals.html?tab=mine', 'todo'),
        t('hr.apprteam', 'Appraisals of my team to review', 'hr/appraisals.html?tab=team', 'alert'),
        t('hr.apprhr', 'Appraisals to finalise', 'hr/appraisals.html?tab=all', 'todo'),
        t('hr.creds', 'Licences and certificates expiring in 60 days or expired', 'hr/training.html', 'todo'),
        t('hr.resign', 'Resignations waiting for acceptance', 'hr/separations.html?tab=open', 'alert'),
        t('hr.nodues', 'No-dues of leaving employees to clear', 'hr/separations.html?tab=nodues', 'todo'),
        t('hr.relieve', 'Past the last working day: to relieve', 'hr/separations.html?tab=open', 'todo')],
      groups: [
        { name: 'Requisition', screens: [s('Manpower requisition (MRF)', 'hr/requisitions.html'), s('MRF approvals', 'hr/mrf-approvals.html'), s('MRF register', 'hr/mrf-register.html')] },
        { name: 'Sourcing', screens: [s('Job openings', 'hr/openings.html'), s('Careers page', 'careers.html', null, { open: true, newTab: true })] },
        { name: 'Screening', screens: [s('Candidate review', 'hr/review.html'), s('Candidates', 'hr/candidates.html')] },
        { name: 'CBT (computer based test)', screens: [s('Exams and question bank', 'hr/cbt-exams.html'), s('Exam mapping', 'hr/cbt-mapping.html'), s('Exam-day desk', 'hr/cbt-examday.html'),
          s('Live monitor', 'hr/cbt-monitor.html'), s('Results and analysis', 'hr/cbt-results.html'), s('Psychometric review', 'hr/cbt-psych.html')] },
        { name: 'Interviews and selection', screens: [s('My interviews', 'hr/interviews.html')] },
        { name: 'Joining', screens: [s('Joining calendar', 'hr/joining.html')] },
        { name: 'Onboarding', screens: [s('Induction checklist', 'hr/induction.html'), s('Probation and confirmation', 'hr/probation.html')] },
        { name: 'Time', screens: [s('Shifts and duty roster', 'hr/roster.html'), s('Attendance (biometric import)', 'hr/attendance.html'), s('Leave application and approval', 'hr/leave.html'), s('Holidays and leave rules', 'hr/leave-rules.html')] },
        { name: 'Payroll', screens: [s('Salary structures', 'hr/salary.html?tab=structs'), s('Employee salaries', 'hr/salary.html'), s('Assign structures in bulk', 'hr/salary.html?tab=assign'), s('Bulk salary revision and arrears', 'hr/salary.html?tab=revise'), s('Monthly payroll run', 'hr/payroll.html'), s('Payslips', 'hr/payslips.html'), s('PF, ESI and TDS', 'hr/statutory.html'), s('Loans and advances', 'hr/loans.html'), s('Reimbursements', 'hr/reimbursements.html')] },
        { name: 'Growth', screens: [s('Appraisals', 'hr/appraisals.html'), s('Training and credentialing', 'hr/training.html'), s('Transfers and promotions', 'hr/movements.html'), s('Discipline and grievances', 'hr/cases.html')] },
        { name: 'Separation', screens: [s('Resignation and notice', 'hr/separations.html'), s('Exit interview', 'hr/separations.html?tab=exit'), s('No-dues clearance', 'hr/separations.html?tab=nodues'), s('Full and final settlement', 'hr/separations.html?tab=settle'), s('Relieving and experience letters', 'hr/separations.html?tab=letters')] },
        { name: 'Reports', screens: [s('Headcount, attrition and HR dashboard', 'hr/dashboard.html')] },
        { name: 'Masters', screens: [s('Departments', 'admin/departments.html?m=hrms'), s('Designations and document lists', 'admin/lookups.html?m=hrms'), s('Employees', 'admin/employees.html?m=hrms'), s('MRF approval matrix', 'hr/mrf-matrix.html'), s('Reviewer scopes', 'hr/review-scopes.html')] }
      ]
    },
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
        t('fo.regq', 'Waiting at the registration counter', 'front-office/registration-queue.html', 'info'),
        t('fo.checkups', "Today's health check-ups", 'front-office/checkups.html', 'todo'),
        t('fo.homecare', 'Home visits to do', 'front-office/home-care.html', 'todo'),
        t('fo.refunds', 'Refunds waiting for my approval', 'front-office/refunds.html?view=mine', 'alert'),
        t('fo.refundpay', 'Approved refunds to pay out', 'front-office/refunds.html?status=APPROVED', 'todo'),
        t('fo.dups', 'Possible duplicate records', 'front-office/patient-merge.html', 'todo', 'Same person registered twice: check and merge'),
        t('fo.due', 'Bills with money due', 'front-office/bills.html', 'todo', 'From the last 30 days'),
        t('fo.registered', 'Registered today', 'front-office/patient-search.html', 'info'),
        t('fo.billed', 'Bills made today', 'front-office/bills.html', 'info')],
      groups: [
        { name: 'Patients', screens: [
          s('Register patient', 'front-office/patient-registration.html'),
          s('Find patient', 'front-office/patient-search.html'),
          s('ABHA Scan and Share', 'front-office/abha-queue.html'),
          s('Merge duplicate records', 'front-office/patient-merge.html'),
          s('Mark patient deceased', 'front-office/deceased.html'),
          s('Family linking', 'front-office/family.html'),
          s('Patient documents', 'front-office/patient-documents.html')
        ]},
        { name: 'Appointments', screens: [
          s('Book appointment', 'front-office/appointments.html'), s('Appointment list', 'front-office/appointment-list.html'), s('Book in bulk', 'front-office/appointment-list.html?tab=bulk'), s('Doctor schedules', 'admin/doctors.html'),
          s('Block schedule', 'admin/doctors.html#leave'), s('Doctor roster', 'front-office/roster.html'),
          s('Health check-up booking', 'front-office/checkups.html'), s('Home care booking', 'front-office/home-care.html')
        ]},
        { name: 'OP billing', screens: [
          s('OP bill', 'front-office/op-bill.html'), s('Orders to bill', 'front-office/orders-to-bill.html'), s('Bills and receipts', 'front-office/bills.html'), s('Discount approvals', 'front-office/discount-approvals.html'),
          s('Deposits', 'front-office/deposits.html'), s('Refund approval', 'front-office/refunds.html'), s('Surgery and medical estimate', 'front-office/estimates.html'), s('Price enquiry', 'front-office/price-enquiry.html')
        ]},
        { name: 'Queues', screens: [ s('Consultation queue', 'front-office/opd-queue.html'), s('Registration queue', 'front-office/registration-queue.html') ] }
      ]
    },
    {
      id: 'queue', name: 'Queue Display', domain: 'access', icon: 'queue', phase: 1,
      summary: 'Token screens for OPD, lab and pharmacy',
      groups: [{ name: 'Queues', screens: [s('OPD token display', 'queue/display.html', null, { newTab: true }), s('Registration display', 'queue/counter-display.html?q=REG', null, { newTab: true }), s('Lab queue', 'queue/counter-display.html?q=LAB', null, { newTab: true }), s('Pharmacy queue', 'queue/counter-display.html?q=PHARM', null, { newTab: true })] }]
    },
    {
      id: 'plans', name: 'Health Plans', domain: 'access', icon: 'plan', phase: 0,
      summary: 'Individual and family plans, prepaid wallet',
      tasks: [
        t('hp.expiring', 'Plans ending in 30 days', 'plans/ledger.html?state=EXPIRING', 'alert', 'Offer renewal'),
        t('hp.active', 'Members covered now', 'plans/ledger.html?state=ACTIVE', 'info')],
      groups: [
        { name: 'Set up', screens: [s('Create plan', 'plans/plans.html')] },
        { name: 'Members', screens: [s('Assign plan', 'plans/assign.html'), s('Plan ledger', 'plans/ledger.html')] },
        { name: 'Money', screens: [s('Patient wallet', 'plans/wallet.html'), s('Advance deposits', 'front-office/deposits.html')] }
      ]
    },
    {
      id: 'crm', name: 'CRM', domain: 'access', icon: 'megaphone', phase: 8,
      summary: 'Leads and enquiries, follow-ups, campaigns, patient reminders',
      tasks: [
        t('crm.mine', 'Lead follow-ups due for me', 'crm/followups.html?kind=lead&scope=mine', 'alert', 'Calls due today or late'),
        t('crm.new', 'New leads not yet called', 'crm/leads.html?stage=NEW', 'todo'),
        t('crm.reminders', 'Patient reminders due', 'crm/followups.html?kind=patient', 'todo', 'Revisits, check-ups, vaccinations'),
        t('crm.hot', 'Hot leads open', 'crm/leads.html?priority=HOT', 'info'),
        t('crm.visits', 'My visits planned today', 'crm/visits.html', 'todo'),
        t('crm.visitdue', 'My referrers due a visit', 'crm/visits.html', 'alert', 'Not visited within their visit interval'),
        t('crm.mdl', 'My tasks (MDL) due', 'crm/tasks.html', 'todo'),
        t('crm.payapprove', 'Payout statements to approve or pay', 'crm/payouts.html', 'todo'),
        t('crm.grvlate', 'Complaints past their time', 'crm/grievances.html?view=late', 'alert', 'Escalated to the CRM manager'),
        t('crm.grvmine', 'Complaints given to me', 'crm/grievances.html?view=mine', 'todo'),
        t('crm.grvnew', 'New complaints to give to someone', 'crm/grievances.html', 'todo'),
        t('crm.fbip', 'Discharged patients: feedback to take', 'crm/feedback.html', 'info', 'Last 7 days')],
      groups: [
        { name: 'Leads', screens: [s('Leads', 'crm/leads.html'), s('Add a lead', 'crm/leads.html?new=1'), s('Follow-ups', 'crm/followups.html?kind=lead')] },
        { name: 'Patients', screens: [s('Patient reminders', 'crm/followups.html?kind=patient')] },
        { name: 'Referrals', screens: [s('Referring doctors and hospitals', 'crm/referrers.html'), s('Referral tracking', 'crm/referrals.html'), s('Referral payouts', 'crm/payouts.html')] },
        { name: 'Field team', screens: [s('Field visits (DCR)', 'crm/visits.html'), s('Tasks (MDL)', 'crm/tasks.html'), s('Targets', 'crm/targets.html')] },
        { name: 'Marketing', screens: [s('Campaigns', 'crm/campaigns.html'), s('CRM dashboard', 'crm/dashboard.html')] },
        { name: 'Feedback', screens: [s('Patient feedback', 'crm/feedback.html'), s('Complaints and grievances', 'crm/grievances.html'), s('Feedback and NPS dashboard', 'crm/feedback-dashboard.html'), s('Feedback questions', 'crm/feedback-questions.html')] }
      ]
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
        t('doc.er', 'My patients in Emergency', 'doctor/emergency.html', 'todo'),
        t('doc.rxquery', 'Pharmacy queries on my prescriptions', 'doctor/rx-queries.html', 'alert', 'Answer the pharmacist'),
        t('doc.dsum', 'Discharged without a final summary', 'doctor/discharge-list.html?state=DISCHARGED', 'alert', 'Finish and sign the discharge summary'),
        t('doc.seen', 'Seen today', 'doctor/worklist.html', 'info')],
      groups: [
        { name: 'Worklists', screens: [s('OPD worklist', 'doctor/worklist.html'), s('Referrals to me', 'doctor/worklist.html?tab=ref'), s('My in-patients', 'nursing/station.html?mine=1'), s('Emergency', 'doctor/emergency.html')] },
        { name: 'Records', screens: [s('Discharge summary', 'doctor/discharge-list.html'), s('Pharmacy queries', 'doctor/rx-queries.html')] }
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
        t('nur.patients', 'Patients in my stations', 'nursing/station.html', 'info'),
        t('nur.receive', 'Medicines issued, not received', 'nursing/requests.html?status=receive', 'todo', 'Check and receive'),
        t('nur.nodiet', 'Patients with no diet set', 'nursing/diet.html', 'todo')],
      groups: [
        { name: 'Ward work', screens: [s('Nursing station board', 'nursing/station.html')] },
        { name: 'Set-up', screens: [s('NABH forms set-up', 'nursing/forms-setup.html')] },
        { name: 'Medication', screens: [s('Drug requests', 'nursing/requests.html'), s('Drug returns', 'nursing/returns.html')] },
        { name: 'Orders', screens: [s('Diet status', 'nursing/diet.html')] }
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
      tasks: [
        t('icu.patients', 'Patients in ICU beds', 'icu/board.html', 'info'),
        t('icu.due', 'ICU patients: no flowsheet entry in 2 hours', 'icu/board.html?due=1', 'alert', 'Chart the hour'),
        t('icu.high', 'ICU patients with NEWS2 of 7 or more', 'icu/board.html', 'alert', 'From the last hour charted')],
      groups: [{ name: 'ICU', screens: [s('ICU patient board', 'icu/board.html'), s('Hourly flowsheet', 'icu/flowsheet.html'), s('Severity scores', 'icu/scores.html')] }]
    },
    {
      id: 'ot', name: 'Operation Theatre', domain: 'clinical', icon: 'ot', phase: 4,
      summary: 'OT scheduling, surgery records, consumables',
      tasks: [
        t('ot.requests', 'Surgeries waiting to be scheduled', 'ot/requests.html', 'todo'),
        t('ot.today', 'Surgeries today', 'ot/schedule.html', 'info'),
        t('ot.checklist', 'Safety checklist not complete', 'ot/worklist.html?view=checklist', 'alert', 'In the theatre or due today'),
        t('ot.tobill', 'Surgeries done, not billed', 'ot/worklist.html?view=billing', 'todo'),
        t('ot.pac', 'Surgeries waiting for a pre-anaesthesia check-up', 'ot/pac.html', 'todo', 'No valid PAC that says fit'),
        t('ot.recovery', 'Patients in the recovery room', 'ot/worklist.html?view=recovery', 'info', 'Or out of the theatre, not yet in recovery')],
      groups: [
        { name: 'Theatre', screens: [s('OT schedule', 'ot/schedule.html'), s('Surgery requests', 'ot/requests.html'), s('Pre-anaesthesia check-up (PAC)', 'ot/pac.html'), s('Surgical safety checklist', 'ot/worklist.html?view=checklist'),
          s('Recovery room', 'ot/worklist.html?view=recovery'),
          s('OT consumables', 'ot/worklist.html?view=consumables'), s('Surgery billing', 'ot/worklist.html?view=billing')] },
        { name: 'Set-up', screens: [s('Theatres and OT charges', 'ot/schedule.html?setup=1')] }]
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
        t('adt.blocked', 'Beds blocked or under maintenance', 'ipd/bed-board.html?m=adt', 'todo'),
        t('adt.bookings', 'Bed bookings due in 24 hours', 'ipd/bookings.html?m=adt', 'todo'),
        t('adt.overdue', 'Booked patients not come', 'ipd/bookings.html?m=adt&state=overdue', 'alert', 'Admit, or mark not come'),
        t('adt.retained', 'Beds kept for patients', 'ipd/retained.html?m=adt', 'info', 'Release when not needed'),
        t('adt.preauth', 'Pre-authorisations to chase', 'ipd/preauth.html?m=adt', 'alert', 'Queries, or no answer in 4 hours')],
      groups: [
        { name: 'Admission', screens: [s('Admit patient', 'ipd/admit.html?m=adt'), s('Admitted patients', 'ipd/admit.html?m=adt#list'), s('Admission advice from OPD', 'ipd/admit.html?m=adt#advice'), s('Bed booking', 'ipd/bookings.html?m=adt'), s('Pre-authorisation', 'ipd/preauth.html?m=adt')] },
        { name: 'Beds', screens: [s('Bed board', 'ipd/bed-board.html?m=adt'), s('Bed transfer', 'ipd/bed-board.html?m=adt'), s('Release retained bed', 'ipd/retained.html?m=adt')] },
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
        t('smp.today', 'Samples collected today', 'lab/collection.html', 'info'),
        t('lab.queue', 'Tokens waiting for sample collection', 'lab/collection.html', 'todo'),
        t('smp.tosend', 'Samples to send to the lab', 'lab/dispatch.html', 'todo'),
        t('smp.home', 'Home collections to do', 'lab/home-collection.html', 'todo')],
      groups: [{ name: 'Samples', screens: [s('Collect samples', 'lab/collection.html'), s('Dispatch to lab', 'lab/dispatch.html'), s('Home collection', 'lab/home-collection.html')] }]
    },
    {
      id: 'lab', name: 'Laboratory', domain: 'diagnostics', icon: 'lab', phase: 1,
      summary: 'Results entry, verification, analyzer interface',
      tasks: [
        t('lab.critical', 'Critical results (48 h)', 'lab/worklist.html?show=CRIT', 'alert', 'Tell the doctor at once'),
        t('lab.receive', 'Samples to receive', 'lab/worklist.html', 'todo'),
        t('lab.dispatches', 'Sample dispatches to receive', 'lab/dispatch.html?tab=sent&m=lab', 'todo'),
        t('lab.result', 'Results to enter', 'lab/worklist.html', 'todo'),
        t('lab.verify', 'Results to verify', 'lab/worklist.html', 'todo'),
        t('lab.verified', 'Reports released today', 'lab/worklist.html', 'info')],
      groups: [
        { name: 'Bench', screens: [s('Lab worklist (receive, results, verify)', 'lab/worklist.html'), s('Critical results', 'lab/worklist.html?show=CRIT'), s('Receive sample dispatches', 'lab/dispatch.html?tab=sent&m=lab')] },
        { name: 'Set-up', screens: [s('Lab tests and parameters', 'lab/tests.html'), s('Analyzer interface', null, 3)] }
      ]
    },
    {
      id: 'radiology', name: 'Radiology and Imaging', domain: 'diagnostics', icon: 'scan', phase: 3,
      summary: 'Imaging worklist, scheduling, reporting with templates, verification',
      tasks: [
        t('rad.critical', 'Critical findings (48 h)', 'radiology/worklist.html?status=CRIT', 'alert', 'Tell the doctor at once'),
        t('rad.todo', 'Patients to see', 'radiology/worklist.html?status=ORDERED', 'todo'),
        t('rad.report', 'Studies to report', 'radiology/worklist.html?status=DONE', 'todo'),
        t('rad.verify', 'Reports to verify', 'radiology/worklist.html?status=REPORTED', 'todo'),
        t('rad.verified', 'Reports released today', 'radiology/worklist.html?status=VERIFIED', 'info')],
      groups: [
        { name: 'Imaging', screens: [s('Imaging worklist', 'radiology/worklist.html'), s('PACS / DICOM link', null, 'F')] },
        { name: 'Masters', screens: [s('Radiology tests and report templates', 'radiology/setup.html')] }]
    },
    {
      id: 'bloodbank', name: 'Blood Centre', domain: 'diagnostics', icon: 'blood', phase: 3,
      summary: 'Donors, screening, TTI testing, components and stock, cross-match, issue, transfusion reactions',
      tasks: [
        t('bb.emergency', 'Emergency requests', 'bloodbank/requests.html', 'alert', 'Blood needed now'),
        t('bb.samples', 'Samples to receive', 'bloodbank/requests.html', 'todo'),
        t('bb.requests', 'Requests to group, cross-match or issue', 'bloodbank/requests.html', 'todo'),
        t('bb.reactions', 'Transfusion reactions to investigate', 'bloodbank/reactions.html', 'alert'),
        t('bb.toinform', 'Reactive donors to inform', 'bloodbank/donations.html?show=INFORM', 'alert'),
        t('bb.totest', 'Bags to group and test', 'bloodbank/donations.html?show=TTI', 'todo'),
        t('bb.torelease', 'Bags to release (medical officer)', 'bloodbank/donations.html?show=RELEASE', 'todo'),
        t('bb.toseparate', 'Bags to separate into components', 'bloodbank/donations.html?show=SEPARATE', 'todo'),
        t('bb.expiring', 'Units expiring in 3 days', 'bloodbank/stock.html?status=EXPIRING', 'alert'),
        t('bb.tomo', 'Donors waiting for the doctor', 'bloodbank/donors.html', 'todo'),
        t('bb.tempdue', 'Temperature readings due', 'bloodbank/equipment.html', 'alert'),
        t('bb.equipment', 'Equipment down or calibration overdue', 'bloodbank/equipment.html', 'alert'),
        t('bb.lowstock', 'Bags, kits or reagents running low', 'bloodbank/supplies.html', 'todo'),
        t('bb.callbacks', 'Donors to call back', 'bloodbank/recall.html?show=CALLBACK', 'todo'),
        t('bb.donors', 'Donations today', 'bloodbank/donors.html', 'info')],
      groups: [
        { name: 'Donors', screens: [s('Donor registration', 'bloodbank/donors.html'), s('Blood donation camps', 'bloodbank/camps.html'), s('Donor recall', 'bloodbank/recall.html'), s('Testing and components', 'bloodbank/donations.html')] },
        { name: 'Patients', screens: [s('Cross-match and issue', 'bloodbank/requests.html'), s('Haemovigilance (reactions)', 'bloodbank/reactions.html')] },
        { name: 'Stock', screens: [s('Component stock', 'bloodbank/stock.html'), s('Component quality control', 'bloodbank/qc.html'), s('Bags, kits and reagents', 'bloodbank/supplies.html'), s('Equipment and temperature', 'bloodbank/equipment.html')] },
        { name: 'Reports', screens: [s('Registers and reports', 'bloodbank/reports.html'), s('Monthly report', 'bloodbank/reports.html?tab=month')] },
        { name: 'Masters', screens: [s('Blood components', 'bloodbank/setup.html'), s('Donor questionnaire', 'bloodbank/setup.html?tab=questions')] }]
    },
    {
      id: 'billing', name: 'IP Billing', domain: 'revenue', icon: 'bill', phase: 2,
      summary: 'Interim and final bills, clearances, discounts',
      groups: [{ name: 'Billing', screens: [s('IP bill', 'billing/ip-bill.html?m=billing'), s('Discharged patients', 'billing/ip-bill.html?m=billing#discharged'), s('Due settlement', 'front-office/bills.html?m=billing'), s('Discount approvals', 'front-office/discount-approvals.html?m=billing')] },
        { name: 'Masters', screens: [s('Packages', 'billing/packages.html?m=billing'), s('OP packages', 'billing/packages.html?type=OP&m=billing'), s('Services and prices', 'admin/services.html?m=billing'), s('Tariffs', 'admin/tariffs.html?m=billing')] }]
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
        t('phm.queue', 'Prescriptions being prepared', 'pharmacy/pickup-queue.html', 'todo'),
        t('phm.returns', 'Medicines returned by wards, to check', 'pharmacy/ip-return.html', 'todo'),
        t('phm.rx', "Today's OPD prescriptions not yet sold", 'pharmacy/rx-review.html', 'todo'),
        t('phm.answered', 'Doctor answered a pharmacy query', 'pharmacy/rx-review.html?status=query', 'alert'),
        t('ph.expired', 'Expired batches in stock', 'scm/stock.html?m=pharmacy', 'alert', 'Take them off the shelf'),
        t('ph.expiring', 'Batches expiring in 90 days', 'scm/stock.html?m=pharmacy', 'todo'),
        t('ph.low', 'Items below reorder level', 'scm/stock.html?m=pharmacy', 'todo')],
      groups: [
        { name: 'Pharmacy', screens: [s('OP sale', 'pharmacy/op-sale.html'), s('Sales and returns', 'pharmacy/sales.html'), s('Pickup queue', 'pharmacy/pickup-queue.html'), s('IP issue', 'scm/ip-issue.html?m=pharmacy'), s('IP return', 'pharmacy/ip-return.html'), s('Prescription review', 'pharmacy/rx-review.html'), s('Schedule H1 register', 'pharmacy/sales.html?tab=h1')] },
        { name: 'Stock', screens: [s('Stock enquiry', 'scm/stock.html?m=pharmacy'), s('Opening stock', 'scm/opening.html?m=pharmacy'), s('Indent to the main store', 'scm/indents.html?m=pharmacy'),
          s('Receive issued stock', 'scm/receive.html?m=pharmacy'), s('Return to the main store', 'scm/dept-return.html?m=pharmacy'), s('Physical stock verification', 'scm/stock-count.html?m=pharmacy')] },
        { name: 'Masters', screens: [s('Stores', 'admin/stores.html?m=pharmacy'), s('Item master', 'admin/items.html?m=pharmacy'), s('Vendors', 'admin/vendors.html?m=pharmacy'), s('Item groups, categories and PO approval', 'admin/scm-setup.html?m=pharmacy')] }
      ]
    },
    {
      id: 'inventory', name: 'Stores and Purchase', domain: 'supply', icon: 'box', phase: 1,
      summary: 'Stock, indents, purchase orders, GRN',
      tasks: [
        t('inv.toapprove', 'Purchase orders waiting for my approval', 'scm/po-approval.html', 'todo'),
        t('inv.prs', 'Purchase requests to order', 'scm/purchase-orders.html?tab=prs', 'todo'),
        t('inv.toget', 'Purchase orders to receive (GRN)', 'scm/grn.html', 'todo'),
        t('inv.toissue', 'Indents to issue', 'scm/issue.html', 'todo'),
        t('inv.toreceive', 'Stock sent to my store, to receive', 'scm/receive.html', 'todo'),
        t('inv.counts', 'Stock counts open', 'scm/stock-count.html', 'todo'),
        t('inv.expired', 'Expired batches in stock', 'scm/stock.html', 'alert'),
        t('inv.expiring', 'Batches expiring in 90 days', 'scm/stock.html', 'todo'),
        t('inv.low', 'Items below reorder level', 'scm/stock.html', 'todo')],
      groups: [
        { name: 'Stock', screens: [s('Stock enquiry', 'scm/stock.html'), s('Opening stock', 'scm/opening.html')] },
        { name: 'Stores', screens: [s('Indent', 'scm/indents.html'), s('Issue against indent', 'scm/issue.html'), s('Receive issued stock', 'scm/receive.html'), s('Department return', 'scm/dept-return.html'), s('Physical stock verification', 'scm/stock-count.html')] },
        { name: 'Purchase', screens: [s('Purchase request', 'scm/purchase-requests.html'), s('Purchase order', 'scm/purchase-orders.html'), s('PO approval', 'scm/po-approval.html'), s('Goods receipt (GRN)', 'scm/grn.html'), s('Purchase return', 'scm/purchase-return.html')] },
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
        { name: 'Assets', screens: [s('Asset register', 'asset/register.html'), s('In store, to issue to departments', 'asset/register.html?due=store'), s('Contracts and warranties ending', 'asset/register.html?due=contract'), s('Assets out of order', 'asset/register.html?due=down')] },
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
      groups: [{ name: 'Reports', screens: [s('Analytics (all dashboards)', 'analytics.html'), s('Report library', 'framework/report.html', null, { open: true }), s('Designed reports', 'framework/layout.html', null, { open: true }), s('Census', 'reports/census.html'), s('Revenue dashboards', 'reports/revenue.html')] }]
    },
    {
      id: 'studio', name: 'Studio', domain: 'governance', icon: 'studio', phase: 'F',
      summary: 'Design your own forms, menus, reports, prints, dashboards and messages',
      tasks: [
        t('fx.failed', 'Messages that failed (7 days)', 'framework/messages.html', 'alert')],
      groups: [
        { name: 'Build', screens: [s('Form designer', 'framework/form-designer.html'), s('Data lists', 'framework/data-lists.html'), s('Report designer', 'framework/report-designer.html'), s('Report layout designer', 'framework/layout-designer.html'), s('SQL queries', 'framework/sql-queries.html'), s('Print templates', 'framework/print-designer.html'), s('Dashboard designer', 'framework/dashboard-designer.html'), s('Messages and schedules', 'framework/messages.html'), s('Menu builder', 'framework/menu-builder.html'), s('Patient import', 'framework/patient-import.html'), s('Clear patient data', 'framework/data-reset.html')] },
        { name: 'Use', screens: [s('Dashboards', 'framework/dashboard.html'), s('Report library', 'framework/report.html'), s('Designed reports', 'framework/layout.html')] }
      ]
    },
    {
      id: 'admin', name: 'Masters and Access', domain: 'governance', icon: 'gear', phase: 0,
      summary: 'Organisation and units, wards and beds, departments, employees, doctors, users and lists',
      groups: [
        { name: 'Organisation', screens: [s('Organisation, logo and units', 'admin/organisation.html'), s('Departments', 'admin/departments.html'), s('Designations', 'admin/lookups.html?type=DESIGNATION'), s('Number series (bill, receipt, UHID numbers)', 'admin/number-series.html')] },
        { name: 'People', screens: [s('Employees', 'admin/employees.html'), s('Doctors and OPD schedules', 'admin/doctors.html'), s('Doctor qualifications', 'admin/lookups.html?type=DOC_QUAL')] },
        { name: 'Access', screens: [s('Users', 'admin/users.html'), s('Roles and permissions', 'admin/roles.html'), s('Doctor workbench access', 'admin/doctor-access.html'), s('User log', 'admin/user-log.html')] },
        { name: 'Integrations', screens: [s('ABDM set-up', 'admin/abdm.html')] },
        { name: 'Lists', screens: [s('Lists and codes', 'admin/lookups.html'), s('Locations: states, districts, cities', 'admin/locations.html')] },
        { name: 'Clinical', screens: [s('Drug list', 'admin/drugs.html'), s('Medicine forms, routes and instructions', 'admin/lookups.html?type=MED_INSTR')] },
        { name: 'Wards and beds', screens: [s('Wards, rooms and beds', 'admin/wards.html'), s('Bed types and charges', 'admin/ipd-setup.html'), s('Nursing stations', 'admin/ipd-setup.html#ns')] },
        { name: 'Stores and purchase', screens: [s('Stores', 'admin/stores.html'), s('Item master', 'admin/items.html'), s('Vendors', 'admin/vendors.html'), s('Item groups, categories and PO approval', 'admin/scm-setup.html')] },
        { name: 'Billing', screens: [s('Services and prices', 'admin/services.html'), s('Tariffs', 'admin/tariffs.html'), s('In-patient packages', 'billing/packages.html'), s('OP packages', 'billing/packages.html?type=OP'), s('Payer types', 'admin/payer-types.html'), s('Companies and insurers', 'admin/payers.html'), s('Registration fee and validity', 'admin/registration-setup.html'), s('Service groups and types', 'admin/service-groups.html')] }
      ]
    }
  ];

  /* ---- what each built screen lets a role do (Roles and permissions shows one row per screen: View, Create, Modify) ----
   * a(view, create, modify, special): the permissions each tick gives. null = that tick does not apply to the screen (shown as –);
   * [] = the tick applies and needs no permission (open screens). special: extra rights shown on the same row (cancel, approve, verify).
   * also: other permissions that open the screen too (a doctor's in-patients on the nursing board), given by no tick here.
   * A role's permissions are worked out from its ticks when it is saved; the server checks them on every request.
   * Where two screens share a permission (Items and Vendors both use scm.masters), a tick on one also allows the other on the server. */
  const a = (v, c, m, x, also) => ({ v, c, m, x: x || [], also: also || [] });
  const access = {
    'crm/leads.html': a(['crm.view'], ['crm.leads'], ['crm.leads'], ['crm.manage']),
    'crm/followups.html': a(['crm.view'], ['crm.leads'], ['crm.leads']),
    'crm/campaigns.html': a(['crm.view'], ['crm.manage'], ['crm.manage']),
    'crm/dashboard.html': a(['crm.view'], null, null),
    'crm/feedback.html': a(['crm.feedback', 'crm.view'], ['crm.feedback'], ['crm.feedback']),
    'icu/board.html': a(['icu.view', 'icu.chart', 'icu.score'], null, null),
    'icu/flowsheet.html': a(['icu.view', 'icu.chart', 'icu.score'], ['icu.chart'], ['icu.chart']),
    'icu/scores.html': a(['icu.view', 'icu.chart', 'icu.score'], ['icu.score'], null),
    'ot/schedule.html': a(['ot.view', 'ot.request', 'ot.schedule', 'ot.nurse', 'ot.bill', 'ot.anaes'], ['ot.schedule'], ['ot.schedule']),
    'ot/requests.html': a(['ot.view', 'ot.request', 'ot.schedule', 'ot.nurse', 'ot.bill', 'ot.anaes'], ['ot.request', 'ot.schedule'], ['ot.request', 'ot.schedule']),
    'ot/worklist.html': a(['ot.view', 'ot.request', 'ot.schedule', 'ot.nurse', 'ot.bill', 'ot.anaes'], ['ot.nurse', 'ot.bill'], ['ot.nurse', 'ot.bill']),
    'ot/pac.html': a(['ot.view', 'ot.request', 'ot.schedule', 'ot.nurse', 'ot.bill', 'ot.anaes'], ['ot.anaes'], ['ot.anaes']),
    'ot/surgery.html': a(['ot.view', 'ot.request', 'ot.schedule', 'ot.nurse', 'ot.bill', 'ot.anaes'], ['ot.nurse', 'ot.request', 'ot.anaes'], ['ot.nurse', 'ot.request', 'ot.schedule', 'ot.bill', 'ot.anaes']),
    'crm/grievances.html': a(['crm.grievance'], ['crm.grievance'], ['crm.grievance'], ['crm.manage']),
    'crm/feedback-dashboard.html': a(['crm.view', 'crm.feedback', 'crm.grievance'], null, null),
    'crm/feedback-questions.html': a(['crm.view', 'crm.feedback'], ['crm.manage'], ['crm.manage']),
    'crm/referrers.html': a(['crm.view', 'crm.field'], ['crm.field', 'crm.leads'], ['crm.field', 'crm.leads'], ['crm.manage']),
    'crm/referrals.html': a(['crm.view', 'crm.field'], null, ['crm.field', 'crm.leads']),
    'crm/payouts.html': a(['crm.payout', 'crm.manage'], ['crm.manage'], ['crm.manage'], ['crm.payout']),
    'crm/visits.html': a(['crm.field'], ['crm.field'], ['crm.field'], ['crm.manage']),
    'crm/tasks.html': a(['crm.view', 'crm.field'], ['crm.view', 'crm.field'], ['crm.view', 'crm.field'], ['crm.manage']),
    'crm/targets.html': a(['crm.view', 'crm.field'], ['crm.manage'], ['crm.manage']),
    'front-office/patient-registration.html': a(['patient.view'], ['patient.register'], ['patient.edit']),
    'front-office/patient-search.html': a(['patient.view'], null, ['patient.edit']),
    'front-office/abha-queue.html': a(null, ['patient.register'], ['patient.edit']),
    'front-office/roster.html': a(['opd.view', 'patient.view'], ['opd.masters'], ['opd.masters']),
    'front-office/checkups.html': a(['opd.view', 'patient.view'], ['opd.book', 'patient.register'], ['opd.book', 'patient.register'], ['masters.billing']),
    'front-office/home-care.html': a(['opd.view', 'patient.view'], ['opd.book', 'patient.register'], ['opd.book', 'patient.register']),
    'front-office/registration-queue.html': a(['opd.view', 'patient.view'], ['patient.register', 'opd.book'], ['patient.register', 'opd.book']),
    'queue/registration-display.html': a(['opd.view', 'patient.view'], null, null),
    'queue/counter-display.html': a(['opd.view', 'patient.view', 'lab.view', 'lab.collect', 'phm.counter', 'phm.ipissue'], null, null),
    'pharmacy/op-sale.html': a(['phm.sale'], ['phm.sale'], ['phm.sale']),
    'pharmacy/sales.html': a(['phm.sale'], ['phm.sale'], ['phm.sale']),
    'pharmacy/rx-review.html': a(['phm.sale'], ['phm.sale'], ['phm.sale']),
    'doctor/rx-queries.html': a(['emr.write'], ['emr.write'], ['emr.write']),
    'pharmacy/pickup-queue.html': a(['phm.counter', 'phm.ipissue'], ['phm.counter', 'phm.ipissue'], ['phm.counter', 'phm.ipissue']),
    'front-office/deposits.html': a(['bill.view'], ['bill.create'], ['bill.create'], ['bill.cancel']),
    'front-office/refunds.html': a(['bill.view', 'bill.discount.approve'], ['bill.create'], ['bill.create', 'bill.discount.approve'], ['masters.billing']),
    'front-office/estimates.html': a(['bill.view', 'patient.view'], ['bill.create', 'patient.register'], ['bill.create', 'patient.register']),
    'front-office/price-enquiry.html': a(['bill.view', 'patient.view', 'opd.view'], null, null),
    'front-office/patient-merge.html': a(['patient.merge'], ['patient.merge'], ['patient.merge']),
    'front-office/deceased.html': a(['patient.view'], ['patient.deceased'], ['patient.deceased']),
    'front-office/family.html': a(['patient.view'], ['patient.edit', 'patient.register'], ['patient.edit', 'patient.register']),
    'front-office/patient-documents.html': a(['patient.view'], ['patient.edit', 'patient.register'], ['patient.edit']),
    'front-office/appointments.html': a(['opd.view'], ['opd.book'], ['opd.queue']),
    'front-office/appointment-list.html': a(['opd.view'], ['opd.book'], ['opd.queue']),
    'front-office/opd-queue.html': a(['opd.view'], null, ['opd.queue']),
    'queue/display.html': a(['opd.view'], null, null),
    'admin/doctors.html': a(['opd.view'], ['opd.masters'], ['opd.masters']),
    'front-office/op-bill.html': a(['bill.view'], ['bill.create'], ['bill.create'], ['bill.cancel']),
    'front-office/orders-to-bill.html': a(['bill.view'], ['bill.create'], null),
    'front-office/bills.html': a(['bill.view'], ['bill.create'], ['bill.create'], ['bill.cancel']),
    'front-office/discount-approvals.html': a(['bill.view'], null, ['bill.discount.approve']),
    'doctor/worklist.html': a(['emr.view'], ['emr.write'], ['emr.write']),
    'nursing/station.html': a(['nur.view'], ['nur.chart'], ['nur.chart'], null, ['emr.view', 'emr.write', 'er.clinical']),
    'nursing/forms-setup.html': a(['nur.view'], ['nur.manage'], ['nur.manage']),
    'er/board.html': a(['er.view'], ['er.desk'], ['er.clinical']),
    'er/register.html': a(['er.view'], ['er.desk'], ['er.clinical']),
    'er/setup.html': a(['er.view'], ['er.manage'], ['er.manage']),
    'ipd/admit.html': a(['ipd.view'], ['ipd.admit'], ['ipd.admit']),
    'ipd/bed-board.html': a(['ipd.view'], null, ['ipd.admit']),
    'billing/ip-bill.html': a(['ipbill.view'], ['ipbill.manage'], ['ipbill.manage'], null, ['ipd.admit']),
    'admin/wards.html': a(['ipd.view'], ['ipd.masters'], ['ipd.masters']),
    'admin/ipd-setup.html': a(['ipd.view'], ['ipd.masters'], ['ipd.masters']),
    'lab/collection.html': a(['lab.view'], ['lab.collect'], ['lab.collect']),
    'lab/worklist.html': a(['lab.view'], ['lab.result'], ['lab.result'], ['lab.verify']),
    'lab/tests.html': a(['lab.view'], ['lab.masters'], ['lab.masters']),
    'lab/dispatch.html': a(['lab.view'], ['lab.collect'], ['lab.result']),
    'lab/home-collection.html': a(['lab.view'], ['lab.collect'], ['lab.collect']),
    'reports/census.html': a(['rpt.census'], null, null),
    'reports/revenue.html': a(['rpt.revenue'], null, null),
    'hr/induction.html': a(['hr.time.view'], ['hr.time.manage'], ['hr.time.manage']),
    'hr/probation.html': a(['hr.time.view'], ['hr.time.manage'], ['hr.time.manage']),
    'hr/roster.html': a(['hr.time.view', 'hr.roster'], ['hr.roster', 'hr.time.manage'], ['hr.roster', 'hr.time.manage']),
    'hr/attendance.html': a(['hr.time.view', 'hr.roster'], ['hr.time.manage'], ['hr.time.manage']),
    'hr/leave.html': a([], null, null),
    'hr/leave-rules.html': a(['hr.time.view'], ['hr.time.manage'], ['hr.time.manage']),
    'hr/salary.html': a(['hr.payroll.view'], ['hr.payroll.manage'], ['hr.payroll.manage']),
    'hr/payroll.html': a(['hr.payroll.view'], ['hr.payroll.manage'], ['hr.payroll.manage']),
    'hr/payslips.html': a([], null, null),
    'hr/statutory.html': a(['hr.payroll.view'], null, null),
    'hr/loans.html': a(['hr.payroll.view'], ['hr.payroll.manage'], ['hr.payroll.manage']),
    'hr/reimbursements.html': a([], null, null),
    'hr/appraisals.html': a([], null, null),
    'hr/training.html': a([], ['hr.people.manage'], ['hr.people.manage'], null, ['hr.people.view']),
    'hr/movements.html': a(['hr.people.view'], ['hr.people.manage'], ['hr.people.manage']),
    'hr/cases.html': a([], null, null),
    'hr/separations.html': a([], null, null),
    'hr/dashboard.html': a(['hr.people.view'], null, null, null, ['hr.hiring.manage', 'hr.time.view', 'hr.time.manage']),
    'radiology/worklist.html': a(['rad.view'], ['rad.work'], ['rad.work'], ['rad.report']),
    'radiology/setup.html': a(['rad.view'], ['rad.masters'], ['rad.masters']),
    'bloodbank/donors.html': a(['bb.view'], ['bb.donor'], ['bb.donor'], ['bb.mo']),
    'bloodbank/camps.html': a(['bb.view'], ['bb.donor'], ['bb.donor']),
    'bloodbank/donations.html': a(['bb.view'], ['bb.lab'], ['bb.lab'], ['bb.mo']),
    'bloodbank/qc.html': a(['bb.view'], ['bb.lab'], ['bb.lab']),
    'bloodbank/requests.html': a(['bb.view'], ['bb.lab', 'bb.issue'], ['bb.lab', 'bb.issue']),
    'bloodbank/stock.html': a(['bb.view'], ['bb.issue'], ['bb.issue']),
    'bloodbank/reactions.html': a(['bb.view'], ['bb.mo'], ['bb.mo']),
    'bloodbank/setup.html': a(['bb.view'], ['bb.masters'], ['bb.masters']),
    'bloodbank/recall.html': a(['bb.view'], ['bb.donor'], ['bb.donor']),
    'bloodbank/supplies.html': a(['bb.view'], ['bb.lab', 'bb.issue', 'bb.masters'], ['bb.lab', 'bb.issue', 'bb.masters']),
    'bloodbank/equipment.html': a(['bb.view'], ['bb.masters'], ['bb.lab', 'bb.issue', 'bb.donor', 'bb.mo', 'bb.masters']),
    'bloodbank/reports.html': a(['bb.view']),
    'billing/packages.html': a(['bill.view'], ['masters.billing'], ['masters.billing']),
    'admin/services.html': a(['bill.view'], ['masters.billing'], ['masters.billing']),
    'admin/tariffs.html': a(['bill.view'], ['masters.billing'], ['masters.billing']),
    'admin/payers.html': a(['bill.view'], ['masters.billing'], ['masters.billing']),
    'admin/payer-types.html': a(['bill.view'], ['masters.billing'], ['masters.billing']),
    'admin/registration-setup.html': a(['masters.billing'], ['masters.billing'], ['masters.billing']),
    'admin/service-groups.html': a(['bill.view'], ['masters.billing'], ['masters.billing']),
    'scm/ip-issue.html': a(null, ['phm.ipissue'], ['phm.ipissue']),
    'scm/stock.html': a(['scm.stock.view'], null, null),
    'scm/opening.html': a(['scm.stock.view'], ['scm.opening'], ['scm.opening']),
    'scm/purchase-requests.html': a(['scm.pr', 'scm.po'], ['scm.pr'], ['scm.pr', 'scm.po']),
    'scm/purchase-orders.html': a(['scm.po', 'scm.po.approve', 'scm.grn'], ['scm.po'], ['scm.po']),
    'scm/po-approval.html': a(['scm.po.approve'], ['scm.po.approve'], ['scm.po.approve']),
    'scm/grn.html': a(['scm.grn', 'scm.po'], ['scm.grn'], ['scm.grn']),
    'scm/purchase-return.html': a(['scm.grn', 'scm.po'], ['scm.grn'], ['scm.grn']),
    'scm/indents.html': a(['scm.indent', 'scm.issue'], ['scm.indent'], ['scm.indent']),
    'scm/issue.html': a(['scm.issue'], ['scm.issue'], ['scm.issue']),
    'scm/receive.html': a(['scm.issue'], ['scm.issue'], ['scm.issue']),
    'scm/dept-return.html': a(['scm.indent', 'scm.issue'], ['scm.indent'], ['scm.indent']),
    'scm/stock-count.html': a(['scm.count', 'scm.adjust'], ['scm.count'], ['scm.count', 'scm.adjust']),
    'admin/stores.html': a(['scm.stock.view'], ['scm.masters'], ['scm.masters']),
    'admin/items.html': a(['scm.stock.view'], ['scm.masters'], ['scm.masters']),
    'admin/vendors.html': a(['scm.stock.view'], ['scm.masters'], ['scm.masters']),
    'admin/scm-setup.html': a(['scm.stock.view'], ['scm.masters'], ['scm.masters']),
    'asset/register.html': a(['assets.view'], ['assets.manage'], ['assets.manage'], null, ['mnt.view', 'mnt.work', 'mnt.manage']),
    'asset/intake.html': a(['assets.view'], ['assets.manage'], null),
    'asset/setup.html': a(['assets.view'], ['assets.manage'], ['assets.manage']),
    'maint/complaints.html': a([], [], null),
    'maint/queue.html': a(['mnt.view'], ['mnt.work'], ['mnt.work'], ['mnt.manage']),
    'maint/ppm.html': a(['mnt.view'], ['mnt.manage'], ['mnt.work']),
    'maint/setup.html': a(['mnt.view'], ['mnt.manage'], ['mnt.manage']),
    'framework/report.html': a([], null, null),
    'framework/layout.html': a([], null, null),
    'framework/patient-import.html': a(null, ['admin.only'], ['admin.only']),   // the administrator only (change 079)
    'framework/data-reset.html': a(null, ['admin.only'], ['admin.only']),      // the administrator only (change 080)
    // HRMS hiring (change 081)
    'hr/requisitions.html': a(['hr.hiring.request'], ['hr.hiring.request'], ['hr.hiring.manage'], null, ['hr.hiring.manage']),
    'hr/mrf-approvals.html': a(['hr.hiring.approve'], null, null, ['hr.hiring.approve'], ['hr.hiring.request', 'hr.hiring.manage']),
    'hr/mrf-register.html': a(['hr.hiring.view'], null, ['hr.hiring.manage'], null, ['hr.hiring.manage', 'hr.hiring.setup']),
    'hr/review.html': a(['hr.hiring.review'], null, ['hr.hiring.review'], null, ['hr.hiring.reviewall', 'hr.hiring.manage']),
    'hr/review-one.html': a(['hr.hiring.review'], null, ['hr.hiring.review'], null, ['hr.hiring.reviewall', 'hr.hiring.manage']),
    'hr/review-scopes.html': a(['hr.hiring.setup'], ['hr.hiring.setup'], ['hr.hiring.setup'], null, ['hr.hiring.manage']),
    'hr/cbt-exams.html': a(['hr.cbt.manage'], ['hr.cbt.manage'], ['hr.cbt.manage']),
    'hr/cbt-mapping.html': a(['hr.cbt.manage'], ['hr.cbt.manage'], ['hr.cbt.manage'], null, ['hr.cbt.view']),
    'hr/cbt-examday.html': a(['hr.cbt.manage'], ['hr.cbt.manage'], ['hr.cbt.manage']),
    'hr/cbt-monitor.html': a(['hr.cbt.view'], null, null, ['hr.cbt.manage'], ['hr.cbt.manage']),
    'hr/cbt-results.html': a(['hr.cbt.view'], null, null, null, ['hr.cbt.manage']),
    'hr/cbt-psych.html': a(['hr.cbt.psych'], null, ['hr.cbt.psych']),
    'hr/mrf-matrix.html': a(['hr.hiring.view'], ['hr.hiring.setup'], ['hr.hiring.setup'], null, ['hr.hiring.setup', 'hr.hiring.manage']),
    'hr/openings.html': a(['hr.hiring.view'], ['hr.hiring.manage'], ['hr.hiring.manage']),
    'hr/candidates.html': a(['hr.hiring.view'], ['hr.hiring.manage'], ['hr.hiring.manage'], ['hr.hiring.approve']),
    'hr/interviews.html': a(['hr.hiring.interview'], null, null, ['hr.hiring.approve'], ['hr.hiring.manage']),
    'hr/joining.html': a(['hr.hiring.view'], null, ['hr.hiring.manage']),
    'framework/layout-designer.html': a(null, ['fx.layouts.design'], ['fx.layouts.design']),
    'framework/dashboard.html': a([], null, null),
    'analytics.html': a([], null, null),
    'framework/form-designer.html': a(null, ['fx.forms.design'], ['fx.forms.design']),
    'framework/data-lists.html': a(null, ['fx.datalists.design'], ['fx.datalists.design']),
    'framework/report-designer.html': a(null, ['fx.reports.design'], ['fx.reports.design']),
    'framework/sql-queries.html': a(null, ['fx.reports.sql'], ['fx.reports.sql']),
    'framework/print-designer.html': a(null, ['fx.prints.design'], ['fx.prints.design']),
    'framework/dashboard-designer.html': a(null, ['fx.dashboards.design'], ['fx.dashboards.design']),
    'framework/messages.html': a(null, ['fx.messages.manage'], ['fx.messages.manage']),
    'framework/menu-builder.html': a(null, ['fx.menu.design'], ['fx.menu.design']),
    'admin/organisation.html': a(['masters.view'], ['masters.facilities'], ['masters.facilities']),
    'admin/number-series.html': a(['masters.view', 'masters.facilities'], ['masters.facilities'], ['masters.facilities']),
    'admin/departments.html': a(['masters.view'], ['masters.facilities'], ['masters.facilities'], null, ['opd.masters']),
    'admin/employees.html': a(['masters.view'], ['masters.employees'], ['masters.employees']),
    'admin/users.html': a(null, ['admin.users'], ['admin.users']),
    'admin/doctor-access.html': a(null, ['admin.users'], ['admin.users']),
    'admin/user-log.html': a(['admin.users']),
    'admin/roles.html': a(null, ['admin.users'], ['admin.users']),
    'admin/abdm.html': a(null, null, ['abdm.manage']),
    'admin/lookups.html': a(['masters.view'], ['masters.lookups'], ['masters.lookups']),
    'admin/locations.html': a(['masters.view'], ['masters.lookups'], ['masters.lookups']),
    'admin/drugs.html': a(['masters.view'], ['emr.masters'], ['emr.masters'])
  };
  const accessOf = (href) => (href ? access[href.split(/[?#]/)[0]] || null : null);
  // Which permission opens each built screen (any one of them is enough; the Administrator role opens all): every permission any of
  // its ticks gives. The menu and home tiles hide a screen the signed-in user cannot use. A built screen with no permissions
  // (raise a complaint, report library) needs none: its tick alone decides.
  const screenPerms = {};
  Object.entries(access).forEach(([href, x]) => { screenPerms[href] = [...new Set([...(x.v || []), ...(x.c || []), ...(x.m || []), ...x.also])]; });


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

  window.HMIS_MENU = { domains, modules, screenPerms, access, accessOf, screenKey, needOf, byPermissions };
})();
