/*
 * Offline test mode for OPD (no server): departments, doctors, schedules, appointments, visits and the queue.
 * Follows the same rules as the API (Opd/OpdService.cs) so screens behave the same way in both modes.
 * Load after hmis.js. Does nothing when a server is configured.
 */
(function () {
  'use strict';
  const H = window.HMIS;
  if (!H || !H.config.offline) return;
  const { store, offline } = H;
  const KEY = 'hmis.mock.opd';

  const DEPTS = [
    ['GENMED', 'General Medicine'], ['GENSURG', 'General Surgery'], ['ORTHO', 'Orthopaedics'], ['OBG', 'Obstetrics and Gynaecology'],
    ['PAED', 'Paediatrics'], ['CARDIO', 'Cardiology'], ['NEURO', 'Neurology'], ['NEPHRO', 'Nephrology'], ['GASTRO', 'Gastroenterology'],
    ['PULMO', 'Respiratory Medicine'], ['ENT', 'ENT'], ['OPHTH', 'Ophthalmology'], ['DERMA', 'Dermatology'], ['PSYCH', 'Psychiatry'],
    ['URO', 'Urology'], ['ONCO', 'Oncology'], ['ENDO', 'Endocrinology'], ['DENTAL', 'Dentistry'], ['PMR', 'Physical Medicine and Rehabilitation']
  ];
  // Sample doctors for trying the screens. They exist only in this browser.
  const SAMPLE_DOCTORS = [
    ['DR0001', 'Anil Sharma', 'M', 'GENMED', 'MBBS,MD_MED', 'PROF', '101', 500, 300],
    ['DR0002', 'Meera Joshi', 'F', 'OBG', 'MBBS,MS_OBG', 'ASSOC_PROF', '214', 600, 300],
    ['DR0003', 'Rajesh Gupta', 'M', 'ORTHO', 'MBBS,MS_ORTHO', 'PROF_HOD', '118', 700, 400],
    ['DR0004', 'Sunita Verma', 'F', 'PAED', 'MBBS,MD_PAED', 'ASST_PROF', '205', 500, 250],
    ['DR0005', 'Vikram Singh', 'M', 'CARDIO', 'MBBS,MD_MED,DM_CARD', 'CONSULT', '310', 1000, 600],
    ['DR0006', 'Pooja Agarwal', 'F', 'DERMA', 'MBBS,MD_DERM', 'ASST_PROF', '122', 500, 300]
  ];

  const pad = (n, w) => String(n).padStart(w || 2, '0');
  const isoDate = (d) => `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
  const today = () => isoDate(new Date());
  const nowHm = () => { const d = new Date(); return `${pad(d.getHours())}:${pad(d.getMinutes())}`; };
  const toMin = (hm) => { const [h, m] = hm.split(':').map(Number); return h * 60 + m; };
  const toHm = (min) => `${pad(Math.floor(min / 60))}:${pad(min % 60)}`;
  const isoDay = (iso) => { const d = new Date(iso + 'T00:00:00').getDay(); return d === 0 ? 7 : d; };
  const addDays = (iso, n) => { const d = new Date(iso + 'T00:00:00'); d.setDate(d.getDate() + n); return isoDate(d); };
  const dayDiff = (a, b) => Math.round((new Date(b + 'T00:00:00') - new Date(a + 'T00:00:00')) / 86400000);
  const DAY = ['', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday'];
  const HM = /^([01]\d|2[0-3]):[0-5]\d$/;
  const MOBILE = /^[6-9]\d{9}$/;

  const qualText = (codes) => codes.map((c) => H.lookupName('DOC_QUAL', c)).join(', ').slice(0, 150);

  function load() {
    let db = store.get(KEY, null);
    if (db) return db;
    db = { departments: [], doctors: [], sessions: [], leaves: [], appts: [], visits: [], counters: {}, seq: {} };
    DEPTS.forEach(([code, name], i) => db.departments.push({ id: i + 1, code, name, kind: 'CLINICAL', active: true }));
    SAMPLE_DOCTORS.forEach(([code, name, gender, dep, qual, desig, room, fee, fuFee], i) => {
      const id = i + 1;
      db.doctors.push({
        id, code, name, gender, qualificationCodes: qual, qualification: qualText(qual.split(',')), registrationNo: 'RMC/' + (21000 + id * 37), departmentId: db.departments.find((d) => d.code === dep).id,
        designationCode: desig, designation: H.lookupName('DESIGNATION', desig), roomNo: room, mobile: null, email: null, newVisitFee: fee, followUpFee: fuFee, followUpDays: 7, freeFollowUps: 1, active: true
      });
      for (let day = 1; day <= 6; day++) {
        db.sessions.push({ doctorId: id, dayOfWeek: day, startTime: '09:00', endTime: '13:00', slotMinutes: 15, roomNo: null });
        if (id % 2 === 1 && day <= 5) db.sessions.push({ doctorId: id, dayOfWeek: day, startTime: '14:00', endTime: '17:00', slotMinutes: 20, roomNo: null });
      }
    });
    db.seq = { dept: db.departments.length, doctor: db.doctors.length, leave: 0, appt: 0, visit: 0 };
    save(db);
    return db;
  }
  function save(db) { store.set(KEY, db); }
  const next = (db, k) => (db.seq[k] = (db.seq[k] || 0) + 1);

  function invalid(field, message) { const e = new Error(message); e.status = 400; e.errors = { [field]: [message] }; throw e; }
  function invalidMany(errors) {
    const keys = Object.keys(errors);
    const e = new Error(keys.length === 1 ? errors[keys[0]][0] : 'Some fields need attention');
    e.status = 400; e.errors = errors; throw e;
  }
  function conflict(message) { const e = new Error(message); e.status = 409; throw e; }
  function notFound(message) { const e = new Error(message); e.status = 404; throw e; }
  const clean = (s, max) => { const t = String(s ?? '').trim(); return t ? t.slice(0, max) : null; };

  const patientName = (p) => [p.firstName, p.middleName, p.lastName].filter(Boolean).join(' ');
  function findPatient(uhid, field) {
    const u = String(uhid || '').trim().toUpperCase();
    if (!u) invalid(field || 'uhid', 'Choose the patient');
    const p = offline.patients().find((x) => x.uhid === u);
    if (!p) invalid(field || 'uhid', `No patient with UHID ${u}`);
    return p;
  }
  function doctorDto(db, d, withLeaves) {
    const dep = db.departments.find((x) => x.id === d.departmentId) || {};
    const out = Object.assign({}, d, {
      departmentName: dep.name || '',
      employeeCode: d.employeeId && H.staffOffline ? H.staffOffline.employeeCode(d.employeeId) : null,
      username: d.userId && H.staffOffline ? H.staffOffline.username(d.userId) : null,
      sessions: db.sessions.filter((s) => s.doctorId === d.id).sort((a, b) => a.dayOfWeek - b.dayOfWeek || a.startTime.localeCompare(b.startTime))
        .map(({ doctorId, ...s }) => s)
    });
    if (withLeaves) out.leaves = db.leaves.filter((l) => l.doctorId === d.id && l.toDate >= addDays(today(), -30)).sort((a, b) => a.fromDate.localeCompare(b.fromDate)).map(({ doctorId, ...l }) => l);
    return out;
  }
  function findDoctor(db, id, field) {
    if (!id) invalid(field || 'doctorId', 'Choose the doctor');
    const d = db.doctors.find((x) => x.id === Number(id));
    if (!d) invalid(field || 'doctorId', 'This doctor is not in the list');
    if (!d.active) invalid(field || 'doctorId', `Dr ${d.name} is marked inactive`);
    return d;
  }
  const leaveOn = (db, doctorId, date) => db.leaves.find((l) => l.doctorId === doctorId && date >= l.fromDate && date <= l.toDate) || null;
  const sessionsOn = (db, doctorId, date) => db.sessions.filter((s) => s.doctorId === doctorId && s.dayOfWeek === isoDay(date)).sort((a, b) => a.startTime.localeCompare(b.startTime));
  function slotsOf(sessions) {
    const out = [];
    sessions.forEach((s) => { for (let t = toMin(s.startTime); t + s.slotMinutes <= toMin(s.endTime); t += s.slotMinutes) out.push({ start: toHm(t), end: toHm(t + s.slotMinutes), session: s }); });
    return out;
  }
  function roomFor(db, d, date) { const s = sessionsOn(db, d.id, date).find((x) => x.roomNo); return (s && s.roomNo) || d.roomNo; }

  function apptDto(db, a) {
    const d = db.doctors.find((x) => x.id === a.doctorId) || {};
    const dep = db.departments.find((x) => x.id === d.departmentId) || {};
    const p = a.uhid ? offline.patients().find((x) => x.uhid === a.uhid) : null;
    const v = a.visitId ? db.visits.find((x) => x.id === a.visitId) : null;
    return {
      id: a.id, doctorId: a.doctorId, doctorName: d.name, departmentName: dep.name, date: a.date, startTime: a.startTime, endTime: a.endTime,
      uhid: a.uhid || null, patientName: p ? patientName(p) : a.provisionalName, gender: p ? p.gender : null, dob: p ? p.dob : null,
      mobile: p ? p.mobile : a.provisionalMobile, provisional: !a.uhid, visitType: a.visitType, source: a.source, status: a.status,
      remarks: a.remarks, visitId: a.visitId || null, tokenNo: v ? v.tokenNo : null, cancelReason: a.cancelReason || null,
      createdAt: a.createdAt, createdBy: a.createdBy
    };
  }
  function visitDto(db, v) {
    const d = db.doctors.find((x) => x.id === v.doctorId) || {};
    const dep = db.departments.find((x) => x.id === v.departmentId) || {};
    const p = offline.patients().find((x) => x.uhid === v.uhid) || {};
    const a = v.appointmentId ? db.appts.find((x) => x.id === v.appointmentId) : null;
    const out = Object.assign({}, v, {
      patientName: patientName(p), gender: p.gender, dob: p.dob, mobile: p.mobile, isVip: !!p.isVip,
      doctorName: d.name, departmentName: dep.name, roomNo: roomFor(db, d, v.visitDate), appointmentTime: a ? a.startTime : null
    });
    if (v.status === 'WAITING' || v.status === 'CALLED')
      out.waitingAhead = db.visits.filter((x) => x.doctorId === v.doctorId && x.visitDate === v.visitDate && ['WAITING', 'CALLED'].includes(x.status) && x.tokenNo < v.tokenNo).length;
    return out;
  }

  function visitType(db, uhid, d, date) {
    const info = { visitType: 'NEW', fee: d.newVisitFee, lastNewVisit: null, followUpTill: null, freeFollowUpsLeft: 0 };
    if (d.followUpDays <= 0) return info;
    const last = db.visits.filter((v) => v.uhid === uhid && v.doctorId === d.id && v.visitType === 'NEW' && v.status !== 'CANCELLED' && v.visitDate <= date)
      .sort((a, b) => b.visitDate.localeCompare(a.visitDate) || b.id - a.id)[0];
    if (!last) return info;
    const till = addDays(last.visitDate, d.followUpDays);
    if (date > till) return info;
    const used = db.visits.filter((v) => v.uhid === uhid && v.doctorId === d.id && v.visitType === 'FREE_FOLLOWUP' && v.status !== 'CANCELLED' && v.id > last.id).length;
    Object.assign(info, { lastNewVisit: last.visitDate, followUpTill: till, freeFollowUpsLeft: Math.max(0, d.freeFollowUps - used) });
    if (info.freeFollowUpsLeft > 0) Object.assign(info, { visitType: 'FREE_FOLLOWUP', fee: 0 });
    else Object.assign(info, { visitType: 'FOLLOWUP', fee: d.followUpFee });
    return info;
  }

  function checkSlot(db, d, date, startTime) {
    if (!date) invalid('date', 'Choose the date');
    if (!HM.test(startTime || '')) invalid('startTime', 'Choose the time');
    const t = today();
    if (date < t || (date === t && toMin(startTime) < toMin(nowHm()) - 5)) invalid('startTime', 'This time has already passed');
    if (dayDiff(t, date) > 120) invalid('date', 'Appointments can be booked up to 120 days ahead');
    const lv = leaveOn(db, d.id, date);
    if (lv) invalid('date', `Dr ${d.name} is on leave${lv.reason ? ' (' + lv.reason + ')' : ''} that day`);
    const hit = slotsOf(sessionsOn(db, d.id, date)).find((s) => s.start === startTime);
    if (!hit) invalid('startTime', `Dr ${d.name} has no OPD slot at ${startTime} that day`);
    return hit.end;
  }

  const NEXT = { WAITING: ['CALLED', 'IN_CONSULT', 'CANCELLED'], CALLED: ['CALLED', 'IN_CONSULT', 'WAITING', 'CANCELLED'], IN_CONSULT: ['COMPLETED', 'CANCELLED'], COMPLETED: [], CANCELLED: [] };

  offline.handlers.push(async ({ method, parts, q, body, who }) => {
    const p1 = parts[1], p2 = parts[2], p3 = parts[3];
    const isDept = p1 === 'departments';
    if (!isDept && p1 !== 'opd') return offline.PASS;
    const db = load();
    const now = new Date().toISOString();
    const done = (r) => { save(db); return r; };
    body = body || {};

    // ---------------- departments
    if (isDept) {
      if (method === 'GET') {
        const kind = q.get('kind'), all = q.get('all') === '1';
        return db.departments.filter((d) => (!kind || d.kind === kind) && (all || d.active))
          .map((d) => Object.assign({}, d, { doctorCount: db.doctors.filter((x) => x.departmentId === d.id && x.active).length }))
          .sort((a, b) => a.name.localeCompare(b.name));
      }
      const name = clean(body.name, 120);
      const kind = String(body.kind || 'CLINICAL').toUpperCase();
      if (method === 'POST') {
        const errs = {};
        if (!name || name.length < 2) errs.name = ['Enter the department name'];
        if (Object.keys(errs).length) invalidMany(errs);
        if (db.departments.some((d) => d.name.toLowerCase() === name.toLowerCase())) conflict(`A department named ${name} already exists`);
        const stem = name.toUpperCase().replace(/[^A-Z0-9]/g, '').slice(0, 10) || 'DEPT';
        let code = stem;
        for (let n = 2; db.departments.some((d) => d.code === code); n++) code = stem + n;
        const d = { id: next(db, 'dept'), code, name, kind, active: body.active !== false };
        db.departments.push(d);
        return done(d);
      }
      if (method === 'PUT') {
        const d = db.departments.find((x) => x.id === Number(q.get('id')));
        if (!d) notFound('Department not found');
        const active = body.active ?? d.active;
        if (!active && d.active && db.doctors.some((x) => x.departmentId === d.id && x.active)) conflict('Active doctors belong to this department. Move them or mark them inactive first.');
        if (name && db.departments.some((x) => x.id !== d.id && x.name.toLowerCase() === name.toLowerCase())) conflict(`A department named ${name} already exists`);
        Object.assign(d, { name: name || d.name, kind: body.kind ? kind : d.kind, active });
        return done(d);
      }
    }

    // ---------------- doctors
    if (p2 === 'doctors') {
      if (method === 'GET' && p3 === 'one') {
        const d = db.doctors.find((x) => x.id === Number(q.get('id')));
        if (!d) notFound('Doctor not found');
        return doctorDto(db, d, true);
      }
      if (method === 'GET') {
        const dep = Number(q.get('departmentId')) || null, all = q.get('all') === '1';
        return db.doctors.filter((d) => (!dep || d.departmentId === dep) && (all || d.active)).sort((a, b) => a.name.localeCompare(b.name)).map((d) => doctorDto(db, d));
      }
      if (p3 === 'sessions' && method === 'PUT') {
        const id = Number(q.get('id'));
        if (!db.doctors.some((x) => x.id === id)) notFound('Doctor not found');
        const list = Array.isArray(body) ? body : [];
        const errs = {}, rows = [];
        list.forEach((s, n) => {
          const k = 'sessions.' + n;
          if (!(s.dayOfWeek >= 1 && s.dayOfWeek <= 7)) errs[k] = ['Choose the day'];
          else if (!HM.test(s.startTime || '') || !HM.test(s.endTime || '')) errs[k] = ['Enter start and end times as HH:mm'];
          else if (toMin(s.endTime) <= toMin(s.startTime)) errs[k] = ['The end time must be after the start time'];
          else if (!(s.slotMinutes >= 5 && s.slotMinutes <= 120)) errs[k] = ['Slot length must be 5 to 120 minutes'];
          else if (toMin(s.endTime) - toMin(s.startTime) < s.slotMinutes) errs[k] = ['The session is shorter than one slot'];
          else rows.push({ doctorId: id, dayOfWeek: Number(s.dayOfWeek), startTime: s.startTime, endTime: s.endTime, slotMinutes: Number(s.slotMinutes), roomNo: clean(s.roomNo, 20) });
        });
        if (!Object.keys(errs).length) {
          for (let day = 1; day <= 7; day++) {
            const o = rows.filter((r) => r.dayOfWeek === day).sort((a, b) => a.startTime.localeCompare(b.startTime));
            for (let k = 1; k < o.length; k++) if (o[k].startTime < o[k - 1].endTime) errs.sessions = [`Two sessions overlap on ${DAY[day]}`];
          }
        }
        if (Object.keys(errs).length) invalidMany(errs);
        db.sessions = db.sessions.filter((s) => s.doctorId !== id).concat(rows);
        save(db);
        return doctorDto(db, db.doctors.find((x) => x.id === id), true);
      }
      if (p3 === 'leave' && method === 'POST') {
        const id = Number(q.get('id'));
        if (!db.doctors.some((x) => x.id === id)) notFound('Doctor not found');
        if (!body.fromDate) invalid('fromDate', 'Enter the first day of leave');
        const to = body.toDate || body.fromDate;
        if (to < body.fromDate) invalid('toDate', 'The last day must be on or after the first day');
        if (to < today()) invalid('toDate', 'This leave is entirely in the past');
        if (db.leaves.some((l) => l.doctorId === id && l.fromDate <= to && l.toDate >= body.fromDate)) conflict('This overlaps leave already entered. Remove that first.');
        const leave = { id: next(db, 'leave'), doctorId: id, fromDate: body.fromDate, toDate: to, reason: clean(body.reason, 150) };
        db.leaves.push(leave);
        const affected = db.appts.filter((a) => a.doctorId === id && a.date >= leave.fromDate && a.date <= to && a.status === 'BOOKED')
          .sort((a, b) => (a.date + a.startTime).localeCompare(b.date + b.startTime)).map((a) => apptDto(db, a));
        const { doctorId, ...l } = leave;
        return done({ leave: l, affected });
      }
      if (p3 === 'leave' && method === 'DELETE') {
        const i = db.leaves.findIndex((l) => l.id === Number(q.get('leaveId')));
        if (i < 0) notFound('Leave not found');
        db.leaves.splice(i, 1);
        return done(null);
      }
      if (method === 'POST' || method === 'PUT') {
        const isNew = method === 'POST';
        const name = String(body.name || '').trim().replace(/^(dr\.?\s+)+/i, '');
        const mobile = clean(body.mobile, 15), email = clean(body.email, 120);
        const errs = {};
        if (name.length < 2 || name.length > 120) errs.name = ["Enter the doctor's name (without Dr)"];
        if (!body.departmentId) errs.departmentId = ['Choose the department'];
        if (mobile && !MOBILE.test(mobile)) errs.mobile = ['Enter a 10-digit mobile number'];
        if (email && !H.valid.email(email)) errs.email = ['Enter a valid email address'];
        ['newVisitFee', 'followUpFee'].forEach((k) => { if (body[k] != null && (body[k] < 0 || body[k] > 100000)) errs[k] = ['Fee must be between 0 and 1,00,000']; });
        if (body.followUpDays != null && (body.followUpDays < 0 || body.followUpDays > 365)) errs.followUpDays = ['Between 0 and 365 days'];
        if (body.freeFollowUps != null && (body.freeFollowUps < 0 || body.freeFollowUps > 10)) errs.freeFollowUps = ['Between 0 and 10'];
        if (Object.keys(errs).length) invalidMany(errs);
        if (!db.departments.some((x) => x.id === Number(body.departmentId) && x.active)) invalid('departmentId', 'Choose an active department');
        const desig = clean(body.designationCode, 20);
        if (desig && !(H.offline.lookups().DESIGNATION || []).some((x) => x.code === desig && x.active)) invalid('designationCode', 'Choose a designation from the list');
        const empId = Number(body.employeeId) || null;
        if (empId) {
          const emp = H.staffOffline && H.staffOffline.employee(empId);
          if (!emp) invalid('employeeId', 'Choose the employee from the list');
          if (!emp.active) invalid('employeeId', `Employee ${emp.code} is not active`);
          const other = db.doctors.find((x) => x.employeeId === empId && x.id !== Number(q.get('id')));
          if (other) conflict(`Employee ${emp.code} is already linked to Dr ${other.name}`);
        }
        const quals = [...new Set((body.qualificationCodes || []).map((x) => String(x).trim().toUpperCase()).filter(Boolean))];
        if (quals.length > 8) invalid('qualificationCodes', 'Choose up to 8 qualifications');
        const bad = quals.find((c) => !(H.offline.lookups().DOC_QUAL || []).some((x) => x.code === c && x.active));
        if (bad) invalid('qualificationCodes', `Qualification ${bad} is not in the list any more`);
        const values = {
          name, gender: clean(body.gender, 20), qualification: quals.length ? qualText(quals) : null, qualificationCodes: quals.length ? quals.join(',') : null,
          registrationNo: clean(body.registrationNo, 40), departmentId: Number(body.departmentId),
          designation: desig ? H.lookupName('DESIGNATION', desig) : null, designationCode: desig, roomNo: clean(body.roomNo, 20), mobile, email,
          newVisitFee: Number(body.newVisitFee ?? 0), followUpFee: Number(body.followUpFee ?? 0), followUpDays: Number(body.followUpDays ?? 7),
          freeFollowUps: Number(body.freeFollowUps ?? 1), active: body.active !== false, employeeId: empId
        };
        let d;
        if (isNew) {
          const last = Math.max(0, ...db.doctors.map((x) => (/^DR(\d+)$/.exec(x.code) || [0, 0])[1] * 1));
          const code = 'DR' + String(last + 1).padStart(4, '0');
          d = Object.assign({ id: next(db, 'doctor'), code, userId: empId ? H.staffOffline.employeeUser(empId) : null }, values);
          db.doctors.push(d);
        } else {
          d = db.doctors.find((x) => x.id === Number(q.get('id')));
          if (!d) notFound('Doctor not found');
          const hadEmployee = !!d.employeeId;
          Object.assign(d, values);
          if (empId) d.userId = H.staffOffline.employeeUser(empId);
          else if (hadEmployee) d.userId = null;
        }
        save(db);
        return doctorDto(db, d, true);
      }
    }

    // ---------------- slots
    if (p2 === 'slots' && method === 'GET') {
      const d = db.doctors.find((x) => x.id === Number(q.get('doctorId')));
      if (!d) notFound('Doctor not found');
      const date = q.get('date');
      const lv = leaveOn(db, d.id, date);
      const sess = sessionsOn(db, d.id, date);
      const appts = db.appts.filter((a) => a.doctorId === d.id && a.date === date && ['BOOKED', 'ARRIVED', 'NOSHOW'].includes(a.status));
      const t = today(), nm = toMin(nowHm());
      const slots = slotsOf(sess).map((s) => {
        const slot = { time: s.start, end: s.end, status: 'free', roomNo: s.session.roomNo || d.roomNo, offSchedule: false };
        const a = appts.find((x) => x.startTime === s.start);
        if (a) { slot.appointment = apptDto(db, a); slot.status = a.status.toLowerCase(); }
        else if (date < t || (date === t && toMin(s.start) < nm)) slot.status = 'past';
        else if (lv || !d.active) slot.status = 'leave';
        return slot;
      });
      appts.filter((a) => !slots.some((s) => s.time === a.startTime))
        .forEach((a) => slots.push({ time: a.startTime, end: a.endTime, status: a.status.toLowerCase(), roomNo: d.roomNo, offSchedule: true, appointment: apptDto(db, a) }));
      slots.sort((a, b) => a.time.localeCompare(b.time));
      return { doctorId: d.id, date, onLeave: !!lv, leaveReason: lv ? lv.reason : null, sessions: sess.map(({ doctorId, ...s }) => s), slots };
    }

    if (p2 === 'visit-type' && method === 'GET') {
      const p = findPatient(q.get('uhid'));
      const d = findDoctor(db, q.get('doctorId'));
      return visitType(db, p.uhid, d, q.get('date') || today());
    }

    // ---------------- appointments
    if (p2 === 'appointments') {
      if (method === 'GET') {
        const from = q.get('from') || today(), to = q.get('to') || from;
        const doc = Number(q.get('doctorId')) || null, st = q.get('status'), uhid = q.get('uhid');
        return db.appts.filter((a) => a.date >= from && a.date <= to && (!doc || a.doctorId === doc) && (!st || a.status === st.toUpperCase()) && (!uhid || a.uhid === uhid.toUpperCase()))
          .sort((a, b) => (a.date + a.startTime).localeCompare(b.date + b.startTime)).map((a) => apptDto(db, a));
      }
      if (method === 'POST') {
        const source = String(body.source || 'DESK').toUpperCase();
        if (!['DESK', 'PHONE', 'ONLINE', 'REFERRAL'].includes(source)) invalid('source', 'Choose how the booking came in');
        const d = findDoctor(db, body.doctorId);
        const end = checkSlot(db, d, body.date, body.startTime);
        const a = {
          id: next(db, 'appt'), doctorId: d.id, uhid: null, provisionalName: null, provisionalMobile: null, date: body.date,
          startTime: body.startTime, endTime: end, visitType: 'NEW', source, status: 'BOOKED', remarks: clean(body.remarks, 250),
          visitId: null, createdAt: now, createdBy: who
        };
        if (String(body.uhid || '').trim()) {
          const p = findPatient(body.uhid);
          const already = db.appts.find((x) => x.uhid === p.uhid && x.doctorId === d.id && x.date === body.date && ['BOOKED', 'ARRIVED'].includes(x.status));
          if (already) conflict(`This patient already has an appointment with Dr ${d.name} that day at ${already.startTime}`);
          a.uhid = p.uhid;
          a.visitType = visitType(db, p.uhid, d, body.date).visitType;
        } else {
          const errs = {};
          const nm = clean(body.provisionalName, 120), mob = String(body.provisionalMobile || '').trim();
          if (!nm || nm.length < 2) errs.provisionalName = ["Enter the caller's name, or choose a registered patient"];
          if (!MOBILE.test(mob)) errs.provisionalMobile = ['Enter a 10-digit mobile number'];
          if (Object.keys(errs).length) invalidMany(errs);
          a.provisionalName = nm; a.provisionalMobile = mob;
        }
        if (db.appts.some((x) => x.doctorId === d.id && x.date === a.date && x.startTime === a.startTime && ['BOOKED', 'ARRIVED', 'NOSHOW'].includes(x.status)))
          conflict('Someone has just booked this slot. Pick another time.');
        db.appts.push(a);
        return done(apptDto(db, a));
      }
      const a = db.appts.find((x) => x.id === Number(q.get('id')));
      if (!a) notFound('Appointment not found');
      if (method === 'PUT' && p3 === 'reschedule') {
        if (a.status !== 'BOOKED') conflict('Only a booked appointment can be moved');
        const d = findDoctor(db, body.doctorId || a.doctorId);
        const end = checkSlot(db, d, body.date, body.startTime);
        if (db.appts.some((x) => x.id !== a.id && x.doctorId === d.id && x.date === body.date && x.startTime === body.startTime && ['BOOKED', 'ARRIVED', 'NOSHOW'].includes(x.status)))
          conflict('That slot is already booked. Pick another time.');
        Object.assign(a, { doctorId: d.id, date: body.date, startTime: body.startTime, endTime: end });
        if (a.uhid) a.visitType = visitType(db, a.uhid, d, a.date).visitType;
        return done(apptDto(db, a));
      }
      if (method === 'PUT' && p3 === 'cancel') {
        const why = clean(body.reason, 150);
        if (!why || why.length < 3) invalid('reason', 'Give a reason for cancelling');
        if (a.status !== 'BOOKED') conflict(a.status === 'ARRIVED' ? 'The patient has arrived. Cancel the visit in the queue instead.' : 'This appointment is not open');
        Object.assign(a, { status: 'CANCELLED', cancelReason: why, cancelledAt: now, cancelledBy: who });
        return done(apptDto(db, a));
      }
      if (method === 'PUT' && p3 === 'noshow') {
        if (a.status !== 'BOOKED') conflict('Only a booked appointment can be marked as not attended');
        if (a.date > today() || (a.date === today() && a.startTime > nowHm())) conflict('The appointment time has not come yet');
        a.status = 'NOSHOW';
        return done(apptDto(db, a));
      }
    }

    // ---------------- visits and queue
    if (p2 === 'visits') {
      if (method === 'POST' && !p3) {
        const t = today();
        let appt = null;
        if (body.appointmentId) {
          appt = db.appts.find((x) => x.id === Number(body.appointmentId));
          if (!appt) notFound('Appointment not found');
          if (appt.status !== 'BOOKED') conflict(appt.status === 'ARRIVED' ? 'Already arrived' : 'This appointment is not open');
          if (appt.date !== t) conflict("Only today's appointments can be marked as arrived");
        }
        const d = findDoctor(db, appt ? appt.doctorId : body.doctorId);
        const p = findPatient(appt && appt.uhid ? appt.uhid : body.uhid);
        if (leaveOn(db, d.id, t)) conflict(`Dr ${d.name} is on leave today. Choose another doctor.`);
        const existing = db.visits.find((v) => v.uhid === p.uhid && v.doctorId === d.id && v.visitDate === t && v.status !== 'CANCELLED');
        if (existing) conflict(`This patient is already in Dr ${d.name}'s queue today with token ${existing.tokenNo}`);
        const vt = visitType(db, p.uhid, d, t);
        if (String(body.visitType || '').toUpperCase() === 'NEW') Object.assign(vt, { visitType: 'NEW', fee: d.newVisitFee });
        const ck = (k, s) => { const key = `${t}|${k}|${s}`; db.counters[key] = (db.counters[key] || 0) + 1; return db.counters[key]; };
        const seq = ck('VISIT', 0), token = ck('TOKEN', d.id);
        const v = {
          id: next(db, 'visit'), visitNo: 'OP' + t.slice(2).replace(/-/g, '') + pad(seq, 5), visitDate: t, tokenNo: token, uhid: p.uhid,
          doctorId: d.id, departmentId: d.departmentId, visitType: vt.visitType, fee: vt.fee, status: 'WAITING', billStatus: vt.fee === 0 ? 'FREE' : 'UNBILLED',
          appointmentId: appt ? appt.id : null, arrivedAt: now, calledAt: null, startedAt: null, completedAt: null, cancelReason: null, createdBy: who
        };
        db.visits.push(v);
        if (appt) Object.assign(appt, { status: 'ARRIVED', visitId: v.id, uhid: p.uhid });
        return done(visitDto(db, v));
      }
      if (method === 'GET' && p3 === 'one') {
        const v = db.visits.find((x) => x.id === Number(q.get('id')));
        if (!v) notFound('Visit not found');
        return visitDto(db, v);
      }
      if (method === 'GET') {
        const date = q.get('date') || today(), doc = Number(q.get('doctorId')) || null, dep = Number(q.get('departmentId')) || null;
        const st = q.get('status'), uhid = q.get('uhid');
        return db.visits.filter((v) => v.visitDate === date && (!doc || v.doctorId === doc) && (!dep || v.departmentId === dep) && (!st || v.status === st.toUpperCase()) && (!uhid || v.uhid === uhid.toUpperCase()))
          .map((v) => visitDto(db, v)).sort((a, b) => String(a.doctorName).localeCompare(String(b.doctorName)) || a.tokenNo - b.tokenNo);
      }
      if (method === 'PUT' && p3 === 'status') {
        const to = String(body.status || '').toUpperCase();
        if (!NEXT[to]) invalid('status', 'Unknown status');
        const reason = clean(body.reason, 150);
        if (to === 'CANCELLED' && (!reason || reason.length < 3)) invalid('reason', 'Give a reason for cancelling');
        const v = db.visits.find((x) => x.id === Number(q.get('id')));
        if (!v) notFound('Visit not found');
        if (!NEXT[v.status].includes(to)) conflict(`A visit that is ${v.status.replace('_', ' ').toLowerCase()} cannot be changed to ${to.replace('_', ' ').toLowerCase()}`);
        if (to === 'CANCELLED' && v.billStatus === 'BILLED') conflict('This visit has been billed. Cancel or refund the bill first.');
        v.status = to;
        if (to === 'CALLED') v.calledAt = now;
        if (to === 'IN_CONSULT') v.startedAt = v.startedAt || now;
        if (to === 'COMPLETED') v.completedAt = now;
        if (to === 'CANCELLED') v.cancelReason = reason;
        return done(visitDto(db, v));
      }
    }

    // ---------------- waiting-hall display
    if (p2 === 'display' && p3 === 'departments' && method === 'GET')
      return db.departments.filter((d) => d.active && d.kind === 'CLINICAL').map(({ id, code, name }) => ({ id, code, name })).sort((a, b) => a.name.localeCompare(b.name));
    if (p2 === 'display' && method === 'GET') {
      const t = today(), dep = Number(q.get('departmentId')) || null;
      const ids = String(q.get('doctors') || '').split(',').map(Number).filter((x) => x > 0);
      const rows = db.visits.filter((v) => v.visitDate === t && v.status !== 'CANCELLED' && (!dep || v.departmentId === dep) && (!ids.length || ids.includes(v.doctorId)));
      const byDoc = {};
      rows.forEach((v) => { (byDoc[v.doctorId] = byDoc[v.doctorId] || []).push(v); });
      const doctors = Object.keys(byDoc).map((k) => {
        const g = byDoc[k], d = db.doctors.find((x) => x.id === Number(k)) || {};
        const depRow = db.departments.find((x) => x.id === d.departmentId) || {};
        const inConsult = g.filter((v) => v.status === 'IN_CONSULT').sort((a, b) => String(b.startedAt).localeCompare(String(a.startedAt)))[0];
        const called = g.filter((v) => v.status === 'CALLED').sort((a, b) => String(b.calledAt).localeCompare(String(a.calledAt)));
        const calledTimes = g.map((v) => v.calledAt).filter(Boolean).sort();
        return {
          doctorId: d.id, doctorName: d.name, departmentName: depRow.name, roomNo: roomFor(db, d, t),
          nowServing: inConsult ? inConsult.tokenNo : called[0] ? called[0].tokenNo : null,
          calling: called.map((v) => v.tokenNo),
          next: g.filter((v) => v.status === 'WAITING').sort((a, b) => a.tokenNo - b.tokenNo).slice(0, 5).map((v) => v.tokenNo),
          waiting: g.filter((v) => v.status === 'WAITING').length,
          lastCalledAt: calledTimes.length ? calledTimes[calledTimes.length - 1] : null
        };
      }).sort((a, b) => String(a.departmentName).localeCompare(String(b.departmentName)) || String(a.doctorName).localeCompare(String(b.doctorName)));
      return { today: t, doctors };
    }
    return offline.PASS;
  });

  // For billing-offline.js: a consultation billed without a token first (same rules as Opd/OpdWalkIn.cs).
  H.opdOffline = {
    walkInQuote(uhid, doctorId) {
      const db = load(), t = today();
      const d = findDoctor(db, doctorId, 'lines');
      if (leaveOn(db, d.id, t)) conflict(`Dr ${d.name} is on leave today. Choose another doctor.`);
      const ex = db.visits.find((v) => v.uhid === uhid && v.doctorId === d.id && v.visitDate === t && v.status !== 'CANCELLED');
      if (ex) conflict(ex.billStatus === 'UNBILLED' ? `The patient already has token ${ex.tokenNo} with Dr ${d.name} today. Tick it under 'Consultations to bill' instead.`
        : `The patient already has token ${ex.tokenNo} with Dr ${d.name} today, and it is ${ex.billStatus === 'FREE' ? 'free' : 'billed'}.`);
      return { doctor: d, type: visitType(db, uhid, d, t) };
    },
    createWalkIn(uhid, doctorId, who) {
      const { doctor: d, type: vt } = H.opdOffline.walkInQuote(uhid, doctorId);
      const db = load(), t = today();
      const ck = (k, sc) => { const key = `${t}|${k}|${sc}`; db.counters[key] = (db.counters[key] || 0) + 1; return db.counters[key]; };
      const seq = ck('VISIT', 0), token = ck('TOKEN', d.id);
      const v = {
        id: next(db, 'visit'), visitNo: 'OP' + t.slice(2).replace(/-/g, '') + pad(seq, 5), visitDate: t, tokenNo: token, uhid,
        doctorId: d.id, departmentId: d.departmentId, visitType: vt.visitType, fee: vt.fee, status: 'WAITING', billStatus: 'UNBILLED',
        appointmentId: null, arrivedAt: new Date().toISOString(), calledAt: null, startedAt: null, completedAt: null, cancelReason: null, createdBy: who
      };
      db.visits.push(v); save(db);
      return v;
    }
  };
})();
