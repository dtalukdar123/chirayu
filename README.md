# HMIS

Hospital management system for JECRC Medical College Hospital And Research Centre.

- **Phase 0 (foundation):** app shell, sign-in, patient registration and search, patient documents, the "Lists and codes" master, colour themes.
- **Phase 1, part 1 (OPD set-up and appointments):** doctors and weekly OPD timings, leave, appointment booking, arrival and walk-in tokens, the consultation queue and the waiting-hall token display.

```
hmis/
  frontend/                 Standalone HTML screens (no build step)
    login.html              Sign in (plus first-time password change)
    index.html              Home: department board; ?module=<id> shows one module's screens
    front-office/
      patient-registration.html   Register or edit a patient (?uhid=... to edit)
      patient-search.html         Find a patient; patient summary panel
      appointments.html           Book, move, cancel appointments; arrival and walk-in tokens
      opd-queue.html              Consultation queue: call, start, complete, cancel
    admin/lookups.html      Lists and codes (drop-down choices)
    admin/departments.html  Departments (add, rename, deactivate)
    admin/employees.html    Employee master
    admin/users.html        Logins: link to employee or visiting doctor, roles, reset password, unlock
    admin/doctors.html      Doctors, fees, follow-up rules, weekly OPD timings, leave
    queue/display.html      Waiting-hall token screen (no sign-in; token numbers only)
    assets/
      config.js             Site settings: hospital name, API address  <- edit this
      hmis.css              Shared styles
      hmis.js               Shared runtime: API client, offline store, sign-in, top bar, side menu, search
      modules.js            Every module and screen (drives home tiles and side menu)
      lookups.js            Standard lists (also used to generate the SQL seed)
      patient-card.js       Printable registration card with a Code 128 barcode
      opd.js                OPD helpers: patient picker, token slip, arrival / walk-in dialog
      opd-offline.js        OPD rules for offline test mode (same rules as the API)
  database/
    001_schema.sql          Tables, indexes, UHID generator, views
    002_seed.sql            Facility, lists, roles, permissions, admin user (generated)
    003_patient_documents.sql   Patient documents
    004_opd.sql             OPD: doctors, sessions, leave, appointments, visits, tokens
    005_doctor_masters.sql  Doctor qualification list
    006_employees_users.sql Common designations, employee master, logins linked to employees and doctors
    007_billing.sql         Services, tariffs, OP bills, receipts, discount approval
    008_service_types.sql   Service types under service groups (Radiology › CT scan, MRI ...)
    tools/gen-seed.js       Regenerates 002_seed.sql from frontend/assets/lookups.js
  api/Hmis.Api/             ASP.NET Core 10 minimal API (Dapper + Microsoft.Data.SqlClient)
```

## 1. Try the screens on their own (no server)

Open `frontend/login.html` in Chrome or Edge, or serve the folder:

```
cd frontend
python -m http.server 8080        # then open http://localhost:8080/login.html
```

With `apiBase: ''` in `assets/config.js`, the app runs in **offline test mode**. You sign in with any name, and patients are saved in that browser's storage. A yellow "Offline test mode" badge shows in the top bar. Use this mode to review screens one at a time.

## 2. Set up the database

On SQL Server 2019 or later:

```sql
CREATE DATABASE HMIS;
```

Then run the two scripts against it, in order (SSMS, Azure Data Studio, or `sqlcmd`):

```
sqlcmd -I -S <server> -d HMIS -E -i database/001_schema.sql
sqlcmd -I -S <server> -d HMIS -E -i database/002_seed.sql
```

The seed creates the facility JECRC Medical College Hospital And Research Centre (code `JMCHRC`, UHID prefix `JMCHRC:`). Before go-live, delete or replace the five sample payers.

UHIDs look like `JMCHRC:000000001`: the facility's prefix (`core.Facility.UhidPrefix`) followed by a 9-digit running number that never restarts. `pat.usp_NextUhid` issues them safely when many counters register at once.

**International patients:** a foreign nationality switches on the International patient section of registration. Front-office staff can also tick "Foreign national" there. The section records:

- passport and visa details
- arrival in India
- home-country address and contact
- sponsor (self, embassy, foreign government, insurer)
- facilitator and interpreter needs
- FRRO Form C status
- medical attendants

The details are stored in `pat.PatientInternational` and `pat.PatientAttendant`. Indexes support follow-up lists such as "visas expiring soon" and "Form C not yet submitted". An expired passport or visa does not block registration; the screen asks the user to confirm and to inform the FRRO. Passport numbers also count toward duplicate checks and work in patient search.

**Database changes after the first install** come as numbered scripts: `003_patient_documents.sql`, and later `004_...` and so on. Run each one once, in order, against the live database. They are safe to run again.

**Patient documents** (`003`): scanned ID proof, insurance letter, BPL card and so on, attached on the registration form. Files are PDF, JPG or PNG, up to 10 MB each, and are stored in `pat.PatientDocument`. The API checks each file's real contents, not just its name. A removed document is only marked deleted, so the audit history keeps it.

**Aadhaar:** UIDAI rules require full Aadhaar numbers to be kept only in an Aadhaar Data Vault. The API therefore stores only the last 4 digits plus a keyed hash, which is enough to catch duplicate registrations. Other ID documents store the number as well as the hash.

## 3. Run the API

Requires the .NET 10 SDK.

```
cd api/Hmis.Api
dotnet user-secrets set "Jwt:Key"              "<random 48+ characters>"
dotnet user-secrets set "Security:IdHashKey"   "<a different random 48+ characters>"
dotnet user-secrets set "Bootstrap:AdminPassword" "<temporary admin password>"
dotnet user-secrets set "ConnectionStrings:Hmis" "Server=<server>;Database=HMIS;Trusted_Connection=True;TrustServerCertificate=True"
dotnet run
```

On servers, use environment variables instead of user secrets: `Jwt__Key`, `Security__IdHashKey`, `Bootstrap__AdminPassword`, `ConnectionStrings__Hmis`.

- **Keep `Security:IdHashKey` safe and never change it.** Duplicate checks on ID documents depend on it.
- On first start, the API gives the `admin` user the bootstrap password. It asks for a new one at first sign-in. After that, remove the `Bootstrap:AdminPassword` setting.
- The API also serves the `frontend` folder (setting `Frontend:Path`). Set `apiBase: 'same-origin'` in `frontend/assets/config.js`, then open `https://<api-host>/login.html`.

### Endpoints

| Method | Path | Permission |
| --- | --- | --- |
| POST | `/api/auth/login` | none |
| POST | `/api/auth/change-password` | signed in |
| GET | `/api/lookups` | patient.view |
| GET, POST | `/api/lookups/{type}` | masters.lookups |
| PUT | `/api/lookups/{type}/{code}` | masters.lookups |
| GET | `/api/facilities`, `/api/payers?type=CORP\|INS` | patient.view |
| GET | `/api/patients/search?q=&mobile=&uhid=&name=&dob=&gender=&from=&to=&limit=` | patient.view |
| POST | `/api/patients/duplicates` | patient.register |
| GET | `/api/patients/record?uhid=` | patient.view |
| POST | `/api/patients` | patient.register |
| PUT | `/api/patients/record?uhid=` (needs `modificationReason`) | patient.edit |
| GET, POST | `/api/patients/documents?uhid=` (POST: multipart form with `file`, `docType`, `documentName`) | patient.view / patient.register |
| GET | `/api/patients/documents/file?id=` | patient.view |
| DELETE | `/api/patients/documents?id=` (kept in the audit history) | patient.edit |
| GET | `/api/health` | none |

Validation errors come back as HTTP 400 with `errors` keyed by the form field name (for example `address.city`). The registration screen marks those fields.

### Security in place

- PBKDF2-SHA256 password hashing (210,000 iterations). Accounts lock for 15 minutes after 5 wrong passwords. Every sign-in attempt is logged in `sec.LoginAudit`.
- JWT bearer tokens carry the user's roles and permissions. A user who must change their password gets no permissions until they do.
- Every patient create and change is written to `audit.ChangeLog` with old and new values, who made it and why. Photos and ID numbers are masked in the log.

## OPD (change 004)

Run `database/004_opd.sql` once against the database, then restart the API. Everyone must **sign out and sign in again** afterwards, so their sign-in carries the new OPD permissions.

| Permission | Who has it (seeded) | Allows |
| --- | --- | --- |
| `opd.book` | Admin, Front office | Book, move, cancel appointments; issue tokens |
| `opd.queue` | Admin, Front office, Doctor, Nurse | Call, start, complete, cancel visits in the queue |
| `opd.masters` | Admin | Doctors, fees, timings, leave |
| `masters.facilities` | Admin | Add or rename departments |

How it works:

- **Doctors** (Masters and Access › Doctors and OPD schedules): department, room, new-visit fee, follow-up fee, follow-up days and free follow-ups, weekly sessions (several a day, each with its own slot length and room), and leave. Adding leave lists the patients already booked in that period.
- **Codes and lists:** doctor codes (DR0001, DR0002, ...) and department codes are issued by the system. Designation and qualifications are picked from Lists and codes (Doctor designations, Doctor qualifications); add new ones there (change 005).
- **Visit type and fee** are worked out by the system. A visit within the doctor's follow-up days of the patient's last *new* visit with that doctor is a follow-up. The first *N* follow-ups (the doctor's "free follow-ups") cost nothing; later ones pay the follow-up fee. The desk can still charge a follow-up as a new visit (new complaint).
- **Appointments** (Front Office › Book appointment): for a registered patient, or for a caller not registered yet (name and mobile). One live booking per slot is enforced by the database, so two counters cannot book the same slot.
- **Tokens:** when a booked patient arrives, or for a walk-in, the desk issues a token. Tokens run per doctor per day; visit numbers look like `OP26100900001` (`OP` + date as yyMMdd + 5-digit running number). The 80 mm token slip prints from the dialog.
- **Queue** (Front Office › Consultation queue): Waiting → Called → In consultation → Completed, or Cancelled with a reason. The list refreshes every 20 seconds.
- **Waiting-hall display** (`queue/display.html`): open it on the TV's browser and press F11. It needs no sign-in and shows token numbers and doctor names only, never patient names. Use Settings on the screen to pick a department.
- Times are India time. For another time zone set `Hospital:UtcOffsetMinutes` (default 330).

OPD endpoints (ids go in the query string):

| Method | Path | Permission |
| --- | --- | --- |
| GET | `/api/departments?kind=CLINICAL&all=1` | any OPD permission |
| POST, PUT | `/api/departments` (PUT `?id=`) | masters.facilities |
| GET | `/api/opd/doctors?departmentId=&all=1`, `/api/opd/doctors/one?id=` | any OPD permission |
| POST, PUT | `/api/opd/doctors` (PUT `?id=`) | opd.masters |
| PUT | `/api/opd/doctors/sessions?id=` (replaces the weekly timings) | opd.masters |
| POST, DELETE | `/api/opd/doctors/leave?id=` / `?leaveId=` | opd.masters |
| GET | `/api/opd/slots?doctorId=&date=` | any OPD permission |
| GET | `/api/opd/visit-type?uhid=&doctorId=&date=` | any OPD permission |
| GET, POST | `/api/opd/appointments?from=&to=&doctorId=&status=&uhid=` | any OPD permission / opd.book |
| PUT | `/api/opd/appointments/reschedule?id=`, `/cancel?id=`, `/noshow?id=` | opd.book |
| POST | `/api/opd/visits` (`{uhid, doctorId}` walk-in, or `{appointmentId, uhid?}` arrival) | opd.book |
| GET | `/api/opd/visits?date=&doctorId=&departmentId=&status=`, `/api/opd/visits/one?id=` | any OPD permission |
| PUT | `/api/opd/visits/status?id=` (`{status, reason}`) | opd.queue |
| GET | `/api/opd/display?departmentId=`, `/api/opd/display/departments` | none (token numbers only) |

Rule errors come back as 400 (a field to fix) or 409 (a clash, such as a slot just taken or a patient already in the queue), with the message in `title`.

## Employees and logins (change 006)

- **Designations** are one common list for all staff (Masters and Access › Designations).
- **Employees** (Masters and Access › Employees): code EMP00001, EMP00002, ... given on save; name, gender, date of birth, mobile, email, photo, department, designation, staff category, employment type, joining and leaving dates, reports to. When an employee leaves (leaving date reached, or marked inactive), their login is switched off.
- **Doctors**: a doctor on the payroll is linked to his or her employee record (Employee record field on the doctor screen). Visiting consultants have no employee record.
- **Users** (Masters and Access › Users): each login belongs to an employee, a visiting doctor, or nobody (shared/system). A doctor on the payroll signs in with the employee's login. Saving a new login shows a temporary password once; the user must change it at first sign-in. Reset password and Unlock are on the same screen. You cannot switch off your own login or remove the last administrator.

| Method | Path | Permission |
| --- | --- | --- |
| GET | `/api/employees?q=&departmentId=&all=1`, `/api/employees/one?id=` | masters.employees, admin.users or opd.masters |
| POST, PUT | `/api/employees` (PUT `?id=`) | masters.employees |
| GET | `/api/roles`, `/api/users?q=&all=1`, `/api/users/one?id=` | admin.users |
| POST, PUT | `/api/users` (POST returns `temporaryPassword` once) | admin.users |
| POST | `/api/users/reset-password?id=`, `/api/users/unlock?id=` | admin.users |

## Services, tariffs and OP billing (change 007)

- **Services and prices** (Masters and Access › Billing): every chargeable service with its hospital (cash) price, GST % and SAC code. Codes are given by group (LAB0001, RAD0001, ...). "Open-priced" services take their rate at billing. The consultation service is built in; its fee comes from the doctor master.
- **Service groups and types** (Masters and Access › Billing): groups such as Laboratory and Radiology, each with types (Biochemistry, Haematology; X-ray, CT scan, MRI ...). A service belongs to a group and, optionally, one of its types (change 008).
- **Companies and insurers**: the payers patients are linked to at registration.
- **Tariffs**: one per company, insurer or government scheme (or other, such as staff rates): a % off the hospital price, plus fixed prices for chosen services. Only one active tariff per payer at a time. The billing screen picks it from the patient's payer.
- **OP bill** (Front Office › OP billing): choose the patient (or press Bill in the consultation queue), tick the unbilled consultations, add services. Prices come from the server. Discount by % or ₹ with a reason. Payment by cash, card, UPI, cheque or bank transfer, split as needed; the company/scheme share can be put on credit; a balance can be left due with a remark. Bill numbers run per financial year: `OPB/26-27/000001`, receipts `RCT/26-27/000001`. Prints an A5 bill cum receipt.
- **Discounts above the role limit** (Admin 100 %, Billing 10 %, Front office 5 %; table `bill.DiscountLimit`) are sent for approval. Approvers see them in Front Office › Discount approvals; the billing screen updates on its own when approved. Nobody can approve their own request.
- **Bills and receipts**: search, day collection by mode, reprint, collect a due balance, cancel (Admin) with a reason. Cancelling marks the receipts cancelled, shows the refund to give, and makes the consultations unbilled again.

| Permission | Seeded to | Allows |
| --- | --- | --- |
| `bill.create` | Admin, Billing, Front office | Make bills, collect dues, ask for discount approval |
| `bill.cancel` | Admin | Cancel bills |
| `bill.discount.approve` | Admin | Approve discounts above the limit |
| `masters.billing` | Admin | Services, tariffs, companies and insurers |

## Data lists and Type and search (change 012)

Designed forms can now take their choices straight from database tables.

- **Type and search** (new field type in the Form designer, under Choice): the user types a few letters and picks from the matches. Tick "Allow more than one choice" for a multi-select search; "Start searching after" sets 1 to 3 letters (2 by default for data lists). The value is saved as `{ code, name }` (or a list of them).
- **Choices › Database** for Drop-down, Buttons (pick one), Tick list (pick many) and Type and search: pick a **data list** instead of a Lists-and-codes type or typed options.
- **Filter by**: a field can pass another field's value to its data list as `@parent`, e.g. Department → Doctor shows only that department's doctors. Changing the department clears a doctor who no longer fits.
- **Studio › Data lists** (`framework/data-lists.html`): where the queries are written, tested and saved. Forms never carry SQL; they name the list by its code (`DL0001` ...). Four samples come with the script: clinical departments, doctors by department, services, employees.

Query rules (checked by the API and again by SQL Server): one `SELECT` returning `code` and `name`, optionally `info` (second line) and `sort`; parameters `@facilityId`, `@parent`, `@today`; no `;`, comments, `ORDER BY`, statements that change data, other databases, or the `sec` / `audit` / system tables. Queries run inside a transaction that is always rolled back, with a 5-second limit and at most 1000 rows. For extra safety create the read-only login at the end of `012_data_lists.sql` and set `ConnectionStrings:HmisReadOnly` to it.

On save the server checks every picked code against the data list again (with the filter value) and takes the names from the database, not from the browser.

| Endpoint | Who |
| --- | --- |
| `GET /api/fx/datalists/items?code=&q=&parent=&codes=&limit=` | any signed-in user (the list's roles apply) |
| `GET /api/fx/datalists?all=1` | form, menu, report or data-list designers (no query text) |
| `GET /api/fx/datalists/one?id=`, `POST /api/fx/datalists`, `PUT /api/fx/datalists?id=`, `POST /api/fx/datalists/test` | `fx.datalists.design` (seeded to Admin) |

Needs SQL Server 2016 or later (`OPENJSON`, database compatibility level 130+).

## Organisation master and Cash / Credit / Free bills (change 013)

**Masters and Access › Companies and insurers** now holds everything the hospital keeps about a company, insurer or TPA, in six tabs:
- **Organisation details:** type, classification, category, contact, GSTIN / PAN, MOU number and dates
- **Billing and credit:** billing type, where credit applies, cash-bill overrides, co-payment %, credit days and limit, deposit %, how claims are sent, pharmacy sale basis
- **Policies:** registration charges, consultation fee from the organisation, approval, deposit, estimate, KYC, CCN / case number, free follow-up validity, lab reports, cover-letter header
- **Address and contacts:** address, plus other contacts and e-mail IDs
- **Documents and doctor fees:** documents the patient must show, and consultation fees the organisation fixes (all doctors or per doctor)
- **Finance:** GL codes, Tally ledger, cost centre

The Classification and Organisation category drop-downs come from Lists and codes (`ORG_CLASS`, `ORG_CATEGORY`).

**Which kind of OPD bill a patient gets.** The server decides this from the patient's payer at registration:

| Patient's payer | Bill |
| --- | --- |
| Self pay | **Cash**: the patient pays by cash, card, UPI, cheque or bank transfer |
| Company / insurer with billing type **Credit** | **Credit**: the organisation pays the net amount less the co-payment %; the patient pays the co-payment |
| Company / insurer with billing type **Free** | **Free**: nothing is collected; the amount is kept as `FreeAmount` |
| Company / insurer that is inactive, has an ended MOU, has *Cash bill for OPD* ticked, or gives credit for IPD only | **Cash** (the screen says why) |
| Government scheme | **Credit** (the scheme pays) |

A tariff made for a payer can only be used for that payer's patients. Self-pay patients get the hospital price or a general tariff. The OP bill screen shows the kind of bill and the split; payments are hidden for a free bill. `bill.Bill` gains `BillType` and `FreeAmount`. Earlier bills with a credit amount are marked CREDIT.

## OP bill screen (change 014)

The OP bill screen was rebuilt along the lines of a full OPD billing desk:

- **Top strip.**
  - Patient: search by UHID, mobile or name; then last consultation, visit count, dues (with a link to collect them) and MOU validity.
  - Payer and tariff: Cash / Credit / Free badge and the tariff. Credit bills also get employee no, claim / authorisation no and policy no, prefilled from the patient's payer.
  - Referred by: self, one of our doctors, or an outside doctor or clinic.
- **Items.**
  - Pending consultations to tick.
  - A quick-add row: search by name, code or search words, then doctor and qty. Services that need a doctor ask for one.
  - The grid has a doctor and a remark per line, the hospital price struck through when a tariff is cheaper, and discount % or ₹ per line, plus "discount % on all services".
- **Money.**
  - Totals with tariff saving, and the organisation / patient split.
  - Discount reason from Lists and codes (`DISC_REASON`) plus a remark; approval above the role limit as before.
  - Split payment, cash handed over and change to return, and a due balance with a remark.
  - Save and print (F9) or save only.
- **Keys:** F2 patient, F3 add service, F9 save and print, Alt+N new bill.

**Database (014):**
- `bill.Bill` gains `ReferralType`, `ReferringDoctorId`, `ReferredBy`, `EmployeeNo`, `ClaimNo`, `PolicyNo` and `DiscountReasonCode`.
- `bill.BillLine` gains `Remarks`.

**API:** each bill line can now carry `doctorId`, `discountAmount` and `remarks`. When any line has a discount, the bill-level discount is not spread. The printed bill shows the doctor and remark per line, per-line discount and GST, and the referral and claim numbers.

## Roles and permissions (change 015)

Masters and Access › Access › **Roles and permissions** (`admin/roles.html`, needs `admin.users`).

- **Roles list** with permission count, active logins and discount limit. Built-in and inactive roles are tagged.
- **Role form:** name, description, active, and the **discount limit %** (the largest bill discount without approval, kept in `bill.DiscountLimit`). The code is made from the name (`Lab reception` → `LAB_RECEPTION`) and never changes.
- **Permissions** are grouped by module, with a tick for the whole group, a search, Tick all / Clear all, and **Copy from role**. Changed ticks are marked until saved.
- **Logins with this role** link to the Users screen.
- **Compare roles** shows every role against every permission in one table.
- **Rules:**
  - The Administrator role always has every permission and cannot be changed or switched off.
  - A role that active logins hold cannot be switched off. A role that any login holds, or a built-in role, cannot be deleted.
  - An inactive role cannot be given to a login, and it gives no permission at sign-in.
  - Changes apply when the user next signs in.
- **Menu:** the side menu, home tiles and screen search now hide screens the signed-in user's permissions do not open (`screenPerms` in `assets/modules.js`). The server still checks every request.

**Database (015):** `sec.Role` gains `IsActive`, `UpdatedAt` and `UpdatedBy`. `sec.Permission` gains `SortOrder`, and the permission names were made clearer.

**API:**
- `GET /api/permissions`
- `GET /api/roles?all=1`, `GET /api/roles/one?id=`
- `POST /api/roles`, `PUT /api/roles?id=`, `DELETE /api/roles?id=`

All of these need `admin.users`. Changes are written to the audit log as entity `Role`.

## Doctor workbench (change 016)

Doctor Workbench › **OPD worklist** (`doctor/worklist.html`) and the **consultation** screen (`doctor/consult.html?visitId=`). Needs `emr.view` to read and `emr.write` to write (given to the Doctor role; Nurse gets `emr.view`).

- **Worklist:** the day's tokens for the doctor linked to the login (or any doctor chosen from the list).
  - It shows who is waiting and for how long, allergies, VIP, whether the fee is paid, and the state of the note (not started, draft, finished) with the first diagnosis.
  - **Call next patient (F6)** calls the next waiting token; the waiting-hall display shows it. It refreshes every 20 seconds.
  - **Referred to me** lists open referrals from other doctors to this doctor or department.
- **Consultation:**
  - A patient banner with age and sex, UHID, payer, the token and visit, **allergies** and **long-term conditions** (these are kept with the patient), and any referral note.
  - Vitals (temperature °F, pulse, BP, respiratory rate, SpO2, weight, height, BMI worked out), with out-of-range values marked.
  - Complaints, history, examination, clinical impression.
  - **Diagnosis** from the ICD-10 list, or written as free text, marked provisional or final.
  - **Prescription** from the drug list with the usual dose, frequency, route, days and instruction filled in; the quantity is worked out for tablets and capsules. A medicine not in the list can be typed. **Repeat last** copies the previous prescription.
  - **Investigations and procedures** from the service master. They appear at the **OP bill counter** under "Doctor's orders to bill". A billed order cannot be removed from the note; cancelling the bill puts it back.
  - Advice (printed), clinical notes (not printed), **referral** to a department, doctor or outside, and **follow-up** (days or date).
  - **Save draft** (Ctrl+S; a draft also saves by itself a minute after the last change). **Finish consultation** (Ctrl+Enter) locks the note and completes the visit. **Amend** re-opens a finished note with a reason.
  - **Print (F9)** gives the A4 prescription with the doctor's name, qualification and registration number.
  - Left panel: **History** (earlier consultations, with "Repeat medicines"), **Templates** (save a typical note and apply it to another patient; personal or for every doctor), and **Certificates**.
  - **Medical certificate:** sick leave, fitness to resume, attended OPD, or general, numbered `MC/25-26/000001`, printed, and can be cancelled with a reason.
- **Masters and Access › Clinical › Drug list** (`admin/drugs.html`, needs `emr.masters`): 77 common medicines to start with. Forms, routes and instructions are in Lists and codes (`MED_FORM`, `MED_ROUTE`, `MED_INSTR`).
- **Queue display:** OPD token display now opens in its own browser tab (for the waiting-hall TV).

**Database (016):**
- New schema `emr`: `Frequency`, `Drug`, `IcdCode` (119 common ICD-10 codes), `PatientClinical`, `Encounter`, `EncounterDiagnosis`, `EncounterMedicine`, `EncounterOrder`, `Referral`, `Certificate`, `Template`.
- `bill.BillLine` gains `OrderId`.
- Permissions `emr.view`, `emr.write`, `emr.masters`.

**API:**
- `GET /api/emr/me`, `GET /api/emr/worklist?date=&doctorId=`
- `GET /api/emr/encounter?visitId=`, `PUT /api/emr/encounter?visitId=`, `POST /api/emr/encounter/finish?visitId=`, `POST /api/emr/encounter/amend?visitId=`
- `GET /api/emr/history?uhid=`, `GET /api/emr/icd?q=`, `GET /api/emr/frequencies`, `GET /api/emr/orderables?q=&group=`
- `GET/POST/PUT /api/emr/drugs`
- `GET/POST/PUT/DELETE /api/emr/templates`
- `GET/POST /api/emr/certificates`, `PUT /api/emr/certificates/cancel?id=`

The billing context now returns `pendingOrders`, and a bill line can carry `orderId`.

## Reports in the consultation (change 017)

The consultation screen has a **Reports** tab next to History:
- **Documents and outside reports:** every document attached for the patient, clinical ones first (lab report, X-ray / scan report, scan images, ECG / echo, discharge summary, old prescription). One click opens it in a viewer; **Attach…** lets the doctor add a report (PDF, JPG or PNG up to 10 MB, with the date on the report).
- **Tests and procedures ordered here:** grouped by visit, with ordered / billed status. Results will show against each test once the Laboratory and Radiology modules are built.

**Database (017):** new document types, and `pat.PatientDocument.ReportDate`.

**API:**
- `GET /api/emr/orders?uhid=`
- Documents can now be listed and viewed with `patient.view` or any `emr.*` permission, and attached with `patient.register`, `patient.edit` or `emr.write`.
- The upload takes an optional `reportDate`.

## Laboratory (change 018)

How a test flows: **bill → collect → receive → enter results → verify → report**.
1. **Billing:** when an OP bill is saved, every LAB line becomes a lab order. A doctor's order keeps its link, so the result shows in that doctor's consultation. Cancelling the bill cancels the tests that are not verified yet.
2. **Sample collection** (Sample Collection → Collect samples): patients with tests to collect are listed. Tick the tests and press **Collect and print labels**. Tests with the same sample type and tube share one sample number (yyMMdd + 4 digits, for example 2610220001). Each tube gets a 50 × 25 mm barcode label (Code 128). Labels can be reprinted, and a sample can be rejected, which sends its tests back to collection.
3. **Lab worklist** (Laboratory → Lab worklist): scan the barcode into the box to receive the sample. Enter the results; flags (L, H, LL, HH, and * for an abnormal choice) appear as you type, along with the normal range for the patient's sex and age and the previous verified value. Enter moves to the next box. **Save** keeps the results, and **Save and verify** (pathologist) releases the report. Critical values ask for confirmation. A verified report can be un-verified, with a reason. **Print report** gives the A4 report.
4. **Consultation:** the Reports tab shows the lab results with their flags. A test the doctor ordered shows **Result** next to it.

**Set-up** (Laboratory → Lab tests and parameters): give each lab test its sample type and tube, and its parameters in print order, each with an optional heading and a Required tick. Under **Parameters and normal ranges**, each parameter has a unit, a result type (number, choice from a list, text, long text), decimals, method, and ranges by sex and age, including critical limits. Change 018 seeds 53 common parameters and 11 standard sets (CBC, ESR, FBS, PPBS, RBS, HbA1c, lipid, LFT, KFT, thyroid, urine routine). It links these sets to your existing lab services by name; check the links on this screen.

**Database (018):** schema `lab`: Parameter, ParameterRange, TestParameter, StdPanel, StdPanelItem, Sample, LabOrder and Result. Permissions `lab.collect`, `lab.result`, `lab.verify` and `lab.masters`, and the roles **LAB_TECH** (collect, enter) and **PATHOLOGIST** (also verify and masters).

**API:** under `/api/lab`:
- Collection and samples: `collection`, `collect`, `samples/receive?no=`, `samples/reject?id=`, `samples/one`
- Results: `worklist`, `sheet?sampleId=`, `PUT results?labOrderId=`, `results/unverify`, `patient-results?uhid=`
- Masters: `sections`, `parameters`, `tests`, `tests/one`, `panels`

## Stores and purchase, stage 1: masters and stock (change 019)

One item master for medicines, consumables, implants, reagents and general items. The pharmacy, main store, sub-stores and ward or department stores are all **stores**. Stock is counted in each item's **issue unit** (tablet, nos, ml); a **purchase pack** (strip, box, bottle) holds "pack size" issue units. Cost and MRP are entered per pack and kept per issue unit.

**Masters** (Masters and Access › Stores and purchase):
- **Stores:** kind (main, pharmacy, sub-store, department / ward), department, the store it usually indents from, whether it receives goods from vendors (GRN) and whether it sells to patients. Each store lists **who works in it**: those users can enter stock for it. The administrator and users with `scm.masters` work in every store.
- **Item master:** name, generic, category, manufacturer (type a new one to add it), the prescription drug it dispenses, pack and units, HSN, GST, schedule, batch / expiry / cold-chain control, and reorder / minimum / maximum levels for the hospital and per store (with rack). Once stock has moved, the pack size and issue unit are locked.
- **Vendors:** GSTIN (PAN filled from it), drug licence and its validity, address and state, contact, credit days, bank details.
- **Item categories and PO approval:** categories with their usual batch, expiry and GST; manufacturers; and **PO approval levels by value**: a PO goes to every level whose "from" value it reaches, in order. Change 019 sets level 1 = Purchase head from ₹0 and level 2 = Administrator from ₹50,000; change level 2 to the MS / CEO role.

**Stores and Purchase module:**
- **Opening stock:** choose the store and add lines: item, batch, expiry, quantity in packs and loose units, cost and MRP per pack. Saved entries (OS/26-27/000001) cannot be edited.
- **Stock enquiry:** by store (or all your stores), with In stock, Low stock (at or below the reorder level), Expiring in 90 days, Expired and All items. Click an item for its batches and, for one store, its stock movements. Download CSV.

Change 019 also makes an item for each medicine in the prescription drug list (strips of 10 for tablets and capsules, GST 5%, schedule H): check their pack sizes, GST and schedules in the item master.

**Database (019):** schema `scm`: Store, UserStore, ItemCategory, Manufacturer, Item, ItemStoreLevel, Vendor, PoApprovalLevel, StockBatch, StockTxn (the stock ledger), StockEntry and StockEntryLine. Lists ITEM_UOM, DRUG_SCHEDULE, VENDOR_TYPE. Permissions `scm.masters`, `scm.stock.view`, `scm.opening`. Roles **STORE_KEEPER**, **PHARMACIST**, **PURCHASE_OFFICER**, **PURCHASE_HEAD** (stage 2 and 3 add their purchase and store permissions).

**API:** under `/api/scm`: `stores`, `stores/mine`, `stores/users`, `categories`, `manufacturers`, `items`, `items/one`, `vendors`, `vendors/one`, `po-levels`, `roles`, `stock`, `stock/batches`, `stock/ledger`, `opening`, `opening/one`.

### Fuller item master and generics (change 020)

Modelled on the Shivam item master. The item master now has tabs:
- **Item details:** category, name, status (active, no more purchase, quarantine, inactive), generic / composition (picked from the generic list, which fills HSN, GST, schedule and antibiotic group), form / type, strength, manufacturer, brand type (brand, generic, monopoly), old / manual code (searchable, for migration), the prescription drug it dispenses, pack and units, HSN, GST, schedule, and control ticks (batch, expiry, chargeable, loose sale, decimal quantity, consignment, rate contract, infusion).
- **Sale policy:** MRP or cost + margin (non-MRP items), OP and IP discount on MRP, billing head on the patient bill.
- **Clinical:** route, drug risk, WHO AWaRe antibiotic group, restricted antibiotic, high-alert, look-alike / sound-alike, formulary, emergency medicine.
- **Purchase and storage:** storage (normal, cold chain, warm), order multiple, minimum shelf life accepted at GRN, days before expiry to stop sale, returnable to vendor, consumed on issue.
- **Classification:** ABC and VED class; asset, CSSD, reusable, disposable, diet and blood bank items.
- **DPCO and accounts:** DPCO price control with ceiling price, notification number and date; GL code.
- **Store levels:** reorder, minimum, maximum, safety stock and rack per store.

**Generics** (Categories, generics and PO approval › Generics): name, therapeutic class, HSN, GST, schedule, AWaRe group and restricted flag. Change 020 makes one for each generic name already used, and marks common antibiotics by AWaRe group: check them.

**Database (020):** `scm.Generic`; new columns on `scm.Item` (the yes / no properties are kept in `Flags`); `scm.ItemStoreLevel.SafetyStock`. Lists ITEM_FORM; DRUG_SCHEDULE gains C, C1 and food supplement; BILL_HEAD gains pharmacy, consumable and implant charges.

**API:** `/api/scm/generics` (GET, POST, PUT).

### Item groups in four levels (change 021)

Item groups form a tree up to **4 levels**, e.g. Pharmacy › Medicines › Antibiotics › Injectable antibiotics. They are set up in **Item groups, categories and PO approval › Item groups** (New top-level group, + Sub-group on any row up to level 3, Edit to rename, reorder or make inactive). A group with active sub-groups or active items cannot be made inactive.

In the **item master**, every item has an item group, chosen with four linked drop-downs (the item belongs to the last one chosen); a new item takes the category named like its group. The item list can be filtered by any group, and shows the group path of each item.

**Database (021):** `scm.ItemGroup` (ParentId, GroupLevel 1 to 4), `scm.Item.ItemGroupId`, function `scm.fnItemGroupPath`. Starting groups: Pharmacy (Medicines, IV fluids, Surgical consumables, Sutures, Implants), Laboratory (Lab reagents) and General stores (Housekeeping, Stationery and printing, Linen, General items); existing items are put in the group named like their category.

**API:** `/api/scm/item-groups` (GET, POST, PUT); `/api/scm/items?groupId=` lists the items of a group and all groups under it.

### Organisation, logo and units / locations (change 022)

**Masters and Access › Organisation, logo and units** holds:

- **The organisation** (one for the whole application): registered name, the name shown in the application, short name, tagline, kind (trust, society, company…), CIN, PAN, TAN, head-office GSTIN, registered address and the last line printed on every page.
- **The logo**: the full logo (sign-in page, prints, queue display) and a square mark (top bar, browser tab). Upload or drop a PNG, JPEG or WebP; large pictures are made smaller before saving (at most 1 MB). Change 022 starts with the JECRC Hospital logo.
- **Units and locations**: Organisation › units (hospital, medical college, clinic, day-care centre…) › locations under a unit (collection centre, pharmacy outlet, city OPD). Each has its own address, GSTIN (a unit in another state has its own), clinical establishment, NABH, NABL, drug licence and ROHINI numbers, beds, UHID prefix, a line under the name on prints and, if needed, its own logo. Patients, bills, stores and stock belong to the unit they are entered in.

**Users** (Masters and Access › Users) are given one or more units, and a default. With more than one, a picker in the top bar switches unit (a new sign-in token); the default is where they land at sign-in. Whoever adds a unit is given it at once.

Prints (OP bill, lab report, prescription, report library, Studio forms) now carry the logo, the current unit's name, address and registration numbers (NABL on lab reports).

**Database (022):** `core.Organisation` (one row, with LogoData / MarkData); `core.Facility` gains OrganisationId, ParentFacilityId, UnitType, Website, NabhNo, NablNo, DrugLicenceNo, RohiniId, BedCount, PrintLine, SortOrder and its own LogoData. List UNIT_TYPE.

**API:** `GET /api/org/branding` (no sign-in needed), `GET /api/org/my-units`, `GET/PUT /api/org`, `PUT /api/org/logo`, `/api/org/units` (GET, POST, PUT, `/one`, `/logo`), `GET/PUT /api/org/user-units?userId=`, `POST /api/auth/switch-unit`.

### In-patient masters: wards, rooms and beds (change 023)

Built after studying Shivam's bed masters, and fixing what goes wrong there: no real ward (only room type + floor), floors typed by hand ("1ST FLOOR" vs "1st Floor"), free-text bed numbers, a rate on every bed as well as on the room type, a fixed gender on each bed, and day-care / OPD beds mixed into in-patient occupancy.

**Masters and Access › In-patient** (also under Admissions and Beds › Masters):

- **Wards, rooms and beds**: the tree Building › Floor › Ward on the left, the rooms and beds of the chosen ward on the right (colour = in use / critical care / not in census / under maintenance / blocked / inactive).
  - **Floors** are picked from a list (basement 3 to floor 40), never typed. A new building starts with its ground floor.
  - **Ward**: short code (starts every bed code), name, floor, kind (WARD_CATEGORY), for men / women / both, age group, nursing station, bed type of new beds, the departments that admit there with the main one.
  - **+ Add rooms and beds** makes many at once, e.g. rooms 101 to 120 with 4 beds each (A–D or 1–4), with their facilities. **+ bed** on a room adds more beds after the ones it has.
  - **Bed**: code `WARD-ROOM-BED` (e.g. `MW1-101-A`, unique in the unit; renaming a ward or room renames its bed codes), bed type, status (in use / under maintenance / blocked / inactive, with the reason and expected date), equipment at the bed, monitor / sensor device number, and "cradle of the mother's bed". Occupied / vacant comes later from admissions.
  - A ward, room, floor or building with beds in use cannot be made inactive.
- **Bed types and charges**: the billing class of a bed — its **ward class** (which picks the ward-class price of every service the patient gets), whether it counts in the census, critical care, "only at admission" (e.g. ER observation), minimum advance, and the **services charged every bed-day or once at admission**. The table shows the price for each class and the total per day. Prices are kept only in the service master (group *Bed, room and nursing charges*, rates per ward class).
- **Nursing stations**: name, floor, phone / extension, in-charge, ward store (for indents), and the staff who work there; the wards they look after are set on each ward.

**Starting data (each unit):** services *Bed charges*, *Nursing charges*, *Resident doctor (RMO) charges* (per day) and *Admission charges* (once), at price 0 — set their ward-class rates in Services and prices; eleven bed types (general, semi-private, private, deluxe, suite, HDU, ICU, NICU, PICU, day care, ER observation) with their charges; building *Main block* with its ground floor.

**Database (023):** schema `ipd`: `Building`, `Floor`, `NursingStation`, `NursingStationUser`, `BedType`, `BedTypeCharge`, `Ward`, `WardDepartment`, `Room`, `Bed`. Lists WARD_CATEGORY, ROOM_FACILITY, BED_EQUIPMENT; SERVICE_GROUP gains BED. Permission `ipd.masters` (Administrator).

**API:** `/api/ipd/…` — `summary`, `buildings`, `floors`, `nursing-stations` (+ `/users`), `users`, `stores`, `bed-types`, `charge-services`, `wards` (+ `/one`), `rooms` (+ `/bulk`), `beds` (+ `/bulk`).

### Company and scheme prices by ward class (change 025)

A company, insurer or scheme can pay different bed (and other) charges in each ward class. On **Tariffs**, tick **Prices by ward class** to get a column per ward class next to each fixed price; **+ Bed charges** adds the bed, nursing, RMO and admission charge services in one go. A ward class left blank uses the row's tariff price.

**Bed types and nursing stations › Prices for** shows every bed type's charges as a chosen tariff pays them (purple = from the tariff, else the hospital price less the tariff's % off).

Price of a service for an in-patient (the bed type gives the ward class): 1) the tariff's price for the ward class, 2) the tariff's flat price, 3) the hospital's ward-class price less the tariff's % off, 4) the hospital price less the % off. Out-patients: 2 and 4, as before.

**Database (025):** `bill.TariffItemRate` (TariffId, ServiceId, WardClassCode, Price). **API:** tariff items carry `rates` { WARD_CLASS: price }; `GET /api/ipd/bed-types?tariffId=`, `GET /api/ipd/tariffs`.

### Open wards: beds without rooms (change 026)

A ward can hold beds directly, with no room (e.g. a 30-bed general ward), rooms (e.g. deluxe or private rooms), or both (a general ward with two isolation rooms). On **Wards, rooms and beds**, open the ward and use **+ Beds (no room)**: up to 100 at a time, named A, B, C …, 1, 2, 3 … or 01, 02, 03 …. Open-ward beds are coded `WARD-BED` (e.g. `GW1-01` … `GW1-30`); beds in rooms stay `WARD-ROOM-BED` (e.g. `DLX-201-A`). A bed can be moved between the open ward and a room on its own dialog (Room: *No room (open ward)*); its code changes with it. Room counts leave the open ward out.

**Database (026):** `ipd.Room.IsOpenBay`: one hidden "open ward" row per ward (room number `-`), made when its first bed is added. **API:** `POST /api/ipd/beds/bulk` and `POST/PUT /api/ipd/beds` take `wardId` instead of `roomId` for a bed without a room; `labelStyle` `NUMBER2` gives 01, 02 ….

### Drug allergy check when prescribing (change 027)

On the consultation, click the allergy chip to tick the patient's allergen classes (sulfa drugs, penicillins, cephalosporins, NSAIDs, aspirin, fluoroquinolones, macrolides, opioids, contrast, local anaesthetics …, and latex and foods) and write a note. The note is read too: "Sulphur" or "sulpha" means sulfa drugs (as whole words, so "ferrous sulphate" does not count), and a drug named in it ("amoxicillin rash") marks its class.

When a medicine of an allergic class is added, a red warning stops it: **Do not prescribe**, or **Prescribe anyway** with a reason (kept on the prescription line and in the record). A possible cross-reaction (e.g. furosemide or glimepiride with sulfa allergy, a cephalosporin with penicillin allergy) shows an amber caution only. A medicine typed in without a generic name is marked "not checked for allergy". The server repeats the check when the note is saved, so a prescription cannot be saved without the reason.

**Database (027):** `emr.Allergen` (classes, synonyms for the note), `emr.AllergenRule` (pieces of generic names: `cillin`, `floxacin`, `sulfamethoxazole` …; ALLERGY or CROSS), `emr.PatientClinical.AllergyCodes`, `emr.EncounterMedicine.AllergyOverride`. The pharmacy can add rules in `emr.AllergenRule` without a program change. **API:** `GET /api/emr/allergens`; the encounter carries `allergyCodes` and each medicine `allergyOverride`. Drug-drug interactions, duplicate therapy and dose checks need a licensed drug database (e.g. MIMS Integrated / CIMS), whose allergy data would feed the same check.

**Substitutes (change 028):** the allergy warning lists medicines to use instead, each with when it suits, and the products of the drug list for one-click prescribing (a red line on the prescription has a **Substitutes** link that swaps it). Rows written for the very medicine win over class-wide ones (silver sulfadiazine cream → povidone iodine, mupirocin; cotrimoxazole → nitrofurantoin, fosfomycin, doxycycline, azithromycin; any penicillin → azithromycin, doxycycline, clindamycin …), and a substitute the patient is also allergic to is left out. The list is in `emr.DrugSubstitute` (`GET /api/emr/substitutes`): a starter list for the pharmacy and therapeutics committee to review and extend.

Next: stage 2 (purchase request, purchase order with approval, GRN, purchase return) and stage 3 (indent, issue, receive, department return, physical stock verification).

## ABDM: ABHA at registration (change 029)

On **Register patient**, **Create or verify ABHA** opens the ABHA dialog:

- **Patient has an ABHA: verify**: by mobile number, ABHA number or Aadhaar, then the OTP. When several ABHAs share a mobile (a family), the desk chooses the patient's.
- **Create ABHA with Aadhaar**: the patient's consent, Aadhaar number, OTP to the Aadhaar-linked mobile, the mobile for the ABHA (ABDM sends its own OTP when it is a different number), then the ABHA address (suggestions, or typed).
- The result shows the ABHA details and photo. **Use these details** fills the form (name, gender, date of birth, mobile, address, photo, ABHA number and address); if the form already has another name it asks before replacing. **ABHA card** opens the card.
- If another patient already has that ABHA, it says so and offers to open that record instead of registering twice.
- After **Register**, the patient's ABHA is marked **✓ Verified with ABDM** (when and by whom). Typing a different ABHA number by hand removes the mark.

All calls go through the HMIS server (`/api/abdm/*`): ABDM's tokens never reach the browser, the Aadhaar number and OTPs are sent to ABDM encrypted (RSA-OAEP with ABDM's public key) and are not stored or logged. Each call is written to `abdm.CallLog` (what, worked or not, ABDM's message, who), which is what ABDM's testers ask for when something fails.

**Settings** (server, `C:\HMIS\config\appsettings.Production.json`), section `Abdm`:

```json
"Abdm": {
  "Mode": "Simulator",
  "ClientId": "",
  "ClientSecret": "",
  "SessionUrl": "https://dev.abdm.gov.in/api/hiecm/gateway/v3/sessions",
  "AbhaBaseUrl": "https://abhasbx.abdm.gov.in/abha/api/v3",
  "CmId": "sbx",
  "AddressSuffix": "sbx"
}
```

- `Simulator` (the default) needs no keys: every OTP is 123456; an Aadhaar ending in 0 already has an ABHA; a mobile ending in an even digit has two ABHAs. The dialog shows a yellow "Simulator" line so nobody mistakes it for ABDM.
- When NHA issues the **sandbox** keys: set `Mode` to `Sandbox` and put the client ID and secret here (never in the code), then restart the site (or run `Deploy-HMIS.bat install`). The server needs outgoing internet access to `*.abdm.gov.in`.
- **Production** (after NHA's functional test and the WASA audit): `Mode` `Production`, the production keys and addresses NHA gives, `CmId` `abdm`, `AddressSuffix` `abdm`.
- Before going live, replace the consent wording at the top of `frontend/assets/abha.js` with ABDM's official text.

Still to come for ABDM: Scan & Share (OPD token from the patient's QR scan) and M2 record sharing, both of which need a public HTTPS address for ABDM's callbacks and the hospital's HFR ID.

## Report designer, part 2: grouping, pivot, SQL queries (change 031)

**Layout.** A report is a **List** or a **Pivot table**.

- **List: columns.** Each column has **Show as** (as it is, or Count, Total, Average, Lowest, Highest for a summary), **Date as** (day, month, year, financial year, weekday, hour of day: "Visit date (month)" + "Count of visits" gives visits per month) and **Subtotal** (automatic, none, total, average, count, lowest, highest), used by group subtotals and the total row.
- **Group rows** (up to 3 levels, e.g. Department › Doctor): each group gets a heading with its row count and a subtotal row; groups collapse and expand (▾, or Collapse all / Expand all). Untick "Show the rows under each group" for one line per group with its subtotals.
- **Pivot table**: up to 3 row headings down the side, one field across the top (a date as month or year keeps it under the 60-column limit), and 1 to 4 values in each cell (number of rows, or count / total / average / lowest / highest of a field). There is an optional total column and total row, and "biggest rows first".

**Filters.**

- **Always filter** has more conditions: is none of, starts with, between. Values for "is one of", "is none of", "is" and "is not" are picked from a list: the fixed list, doctors, departments, payers, or the values actually in the data (city, company, staff…), searchable as you type.
- A date-and-time column (e.g. Registered at) is compared by its date, so "is 14-11-2026" finds that day's rows.
- **Ask when it runs**:
  - **Pick from a list** now lists the values found in the data for any text column, with search; this fixes typed text finding nothing.
  - **Type part of it** still matches part of a word.
  - Numbers and dates can be asked as **From – to**.

**Passing values into a report.**

- A link can open a report with values already set: `framework/report.html?r=R0001&from=2026-11-01&to=2026-11-30&city=Jaipur&run=1`. Each column key is a question; repeat it for several values, use `lo~hi` for From – to, `range=mtd` (today, yesterday, last7, mtd, lastMonth, last3m, last6m, ytd, lastYear) instead of from/to, and `run=1` to run at once.
- **Copy link** on the result copies the link for the current choices, to send, bookmark or add to a menu with Menu builder.
- **Click for details (drill-down)**: choose a report to open when a row, a group heading or a pivot cell is clicked. It opens with the same dates and the row's values in its questions of the same column; a month, year or financial-year value sets the dates to that period.

**SQL queries** (Studio › Build › SQL queries; permission **fx.reports.sql**, given to ADMIN by change 031):

- IT writes one `SELECT` (or `WITH … SELECT`). It may use `@FromDate`, `@ToDate` (the report's date range), `@FacilityId` (the user's unit) and its own `@parameters`, which are asked when the report runs. An empty answer is NULL, so write `(@Department IS NULL OR dep.Name = @Department)`.
- **Test** runs it without saving (first 200 rows) and lists the parameters and columns. Give them headings, types (number or money, date) and pick lists (doctor, department, payer).
- **Save** stores it as `rpt.[Q0001]`, an inline table function. SQL Server only allows a reading query there; on top of that, semicolons, INSERT / UPDATE / DELETE / MERGE / EXEC / SELECT INTO / WAITFOR / OPENROWSET and the `sec` and `sys` schemas are refused.
- **New report from this query** opens the Report designer on it: columns, groups, pivot, filters and questions all work as on the built-in data.
- Reports built on a query are run by each report's roles. A query cannot be changed so that a report's column disappears; the save names the report.

API: `GET /api/fx/reports/values?code=&key=&q=` (pick lists), `POST /api/fx/report-sources/values` (designer), `/api/fx/report-queries` (list, `one`, `test`, POST, PUT).

## Locations: states, districts, cities, PIN codes (changes 032, 033)

**The masters.**

- `geo.State`: the 36 states and union territories, with the same codes as the STATE list (RJ…) and their LGD codes.
- `geo.District`: the current 782 districts (Rajasthan 41).
- `geo.City`: cities and towns per district. It starts with each district's headquarters (named like the district) and the cities already typed in registrations.
- `geo.PinCode` and `geo.PinLocality`: about 18,800 PIN codes, each with its district and its post-office localities (1.55 lakh).
- Source: India Post's All India Pincode Directory (data.gov.in) and the current district list. Change 033 is large (5.5 MB) and takes a minute or two in the installer.

**Registration.**

- Typing the PIN fills the district and state and shows them under the PIN (e.g. "Jaipur, Rajasthan").
- The Locality, City and District boxes then offer pick lists: the PIN's localities, the district's cities, and the state's districts. Typing something else is still allowed.
- On save, the address is linked to the masters (`pat.PatientAddress.DistrictId`, `CityId`) and stored with the masters' spelling. A city not in the list is added as **to review**.

**Admin › Masters and Access › Lists › Locations** (permission `masters.lookups`):

- **Cities to review**: cities typed at registration. **Correct as it is**, **Correct the spelling** (the patients' addresses change too), or **Merge into…** the right city ("jaipur city", "JPR" into Jaipur); the patients move with it.
- **Cities**: per district; add, rename, merge, make inactive.
- **Districts**: rename, make inactive, and enter the **LGD code**. Only the state LGD codes are loaded. District codes should be copied from the official list (lgdirectory.gov.in or data.gov.in, "LGD - Districts"); ABDM uses them.
- **Addresses not linked**: addresses whose district could not be matched (e.g. a district that no longer exists such as "Jaipur Gramin", or none typed). **Link to district and city** fixes all the patients with the same city / district / state at once.

**Known gap.** India Post has not yet moved the PIN codes of the districts created in 2023-24 (Balotra, Beawar, Deeg, Didwana-Kuchaman, Khairthal-Tijara, Kotputli-Behror, Phalodi, Salumbar). Their PINs still show the district they came from, so the desk changes the district by hand.

API: `/api/geo/states`, `districts?state=`, `cities?districtId=`, `pin?pin=`; editing: `cities` (POST, PUT, `merge`), `districts` (PUT), `unlinked`, `link`.

## Admitting patients (change 030)

**Admissions and Beds › Admit patient** (`ipd/admit.html`) has three tabs.

**New admission**, in five steps on one screen:

1. **Patient**: UHID, mobile or name. Shows age, sex, allergies and any open admission advice. A patient who is already admitted cannot be admitted again (move them with bed transfer instead).
2. **Admission**: type (planned, emergency, day care, transfer from another hospital), where it comes from (OPD, emergency, direct, referral), admitting consultant (the department follows), provisional diagnosis, expected stay, and MLC with its number.
3. **Bed**: only free beds the patient may go to (a man is never offered a female ward), grouped by ward, with a filter by ward class. Choosing a bed shows its type, the minimum advance and an age-group warning (child in an adult ward).
4. **Who pays**: copied from the patient's registration at the moment of admission. For a scheme or company, **Ward class covered** records what the payer pays for (required for government schemes, General ward by default). A bed of a higher room class (general < semi-private < private < deluxe < suite) is an **upgrade**: the patient's written consent must be ticked, and the difference is the patient's to pay in the IP bill. HDU, ICU, NICU and PICU are never upgrades: the doctor decides those.
5. **Attendant and deposit**: next of kin from the registration fills the attendant. For self-pay patients the deposit starts at the bed type's minimum advance; admitting with less asks first. Card, UPI, cheque and NEFT need a reference.

**Admit patient** (F9) gives the IP number (**IP000001**, continuous for the unit, never restarts) and prints the **admission slip** (A5, with IP barcode), the **wristband** (250 × 25 mm band, name, age, sex, UHID, IP number, bed, blood group, allergy in a box, barcode) and the **deposit receipt** (DEP/26-27/000001).

**Advised from OPD**: the doctor presses **Advise admission** in the consultation (urgency, ward or unit wanted, reason, expected stay, notes). The desk sees the list (urgent first, with a red count on the tab) and **Admit** opens the form already filled. The doctor can withdraw it, the desk can cancel it with a reason.

**Admitted patients**: current admissions (or by date), searchable by IP number, UHID, name or mobile. **Open** shows the admission and its deposits, takes a further deposit (with receipt), reprints the slip and wristband, cancels a deposit taken today (money handed back, with a reason), and cancels an admission made in error (within 24 hours, after its deposits are cancelled; the bed is freed and the OPD advice reopens).

The **bed board** now shows real patients when your wards have beds: occupied beds come from admissions, the rest are vacant (or under maintenance or blocked as set in the ward master). **+ Admit here** on a vacant bed opens Admit patient with that bed chosen; an occupied bed links to its admission. Tick **Show the made-up hospital** for the sample board. Cleaning, reservations and planned discharges arrive with discharge and housekeeping.

Rules kept by the database: one open admission per patient, one patient per bed (two desks cannot take the same bed: the second gets "Someone has just put a patient in that bed"). Permission **ipd.admit** (admit, deposits, cancellations) is given to ADMIN by the change script; give it to the admission desk role in **Roles and permissions**. Doctors need **emr.write** to advise admission.

API (`/api/ipd/...`): `free-beds`, `admit-patient`, `admissions` (list, `one`, POST, `cancel`), `deposits` (POST, `cancel`), `occupancy`, `advice` (list, POST, `cancel`).

Still to come: bed transfer, discharge (summary, clearance, final IP bill against the deposits), housekeeping (cleaning after discharge), bed reservation, and Emergency registration admitting from the emergency department.

## Payer types: the "Who pays" buttons (change 034)

Masters › Billing › **Payer types** (permission masters.billing) decides the buttons under *Who pays* at registration.
Each type has a code, a name, a short button text, an order and on/off, and works in one of four ways:

| Works as | At registration | Bill |
|---|---|---|
| The patient pays | nothing more | Cash |
| An organisation pays | pick the organisation; optionally policy / member ID and valid till, employee code | as the organisation is set up: Credit (with co-pay) or Free |
| A government scheme pays | pick the scheme; optionally beneficiary ID | Credit to the scheme |
| The hospital gives free care | reason (can be made compulsory) | Free, nothing collected |

- The built-in types (Self pay, Corporate, Insurance, Govt scheme) can be renamed, reordered or switched off (not Self pay), but not changed to work another way.
- A type's way of working cannot change once patients are registered under it; add a new type instead.
- Organisations are listed under a type in Companies and insurers › *Listed at registration under*. Example: add type **Staff** (an organisation pays), then an organisation "JMCHRC staff" with billing type Free, listed under Staff. If only one organisation is listed under a type, registration picks it.
- A free-care type can have a **default reason** (change 035). Registration fills it in when that type is chosen; staff can change it for the patient. If the box is left empty, the default is saved.
- A **Free** row added earlier in Lists and codes becomes a free-care type with a compulsory reason. Any other row added there is shown as *Not set up* until you choose how it works. Payer types are no longer edited in Lists and codes.
- Recorded: `pat.PatientPayer.PayerTypeCode` and `Reason`, `core.Payer.PayerTypeCode`, `bill.Bill.PayerTypeCode`, `ipd.Admission.PayerTypeCode`. Reports: *Who pays* and *Free care reason* on Patients; *Who pays*, *Bill type* and *Free (hospital bears)* on OP bills.

## Studio › Print templates (change 036)

Studio › Build › **Print templates** (permission fx.prints.design; ADMIN to start with) changes how documents look on paper,
without code. Documents: patient card / registration slip, OP bill and receipt, admission slip, IP deposit receipt,
OPD prescription, lab report.

- **New template** starts from the standard layout (or a blank page with the letterhead). The page is built from blocks:
  letterhead, heading, fields, text, table, totals, barcode / QR code, signatures, line, space, new page.
  Each block can be full width or share a row (half, third, quarter), and can print only when a field has a value
  (e.g. a CANCELLED box only on cancelled bills).
- Text shows values with `{{field}}` (or the “Insert field” list). A text block whose fields are all empty is left out.
- **Page**: A4, A5, A6, Letter, thermal roll 80 / 58 mm, card, label or a custom size; landscape; margins; font; footer.
- **Preview** with sample data or a real record (UHID, bill no., IP number, sample no.). **Test print** prints the preview.
- **Make default**: that document prints with this template from now on (all units, or one unit if the template is for a unit;
  a unit's own default wins). **Stop using** goes back to the standard layout. With no default, nothing changes.
- If a template cannot be used, the standard layout prints and the user sees a message, so printing never stops.
- Templates hold no HTML: values and text are always escaped. Every save and default change is in the audit log.
- Wristbands and sample tube labels keep their built-in layouts.

## Studio › Dashboards (change 037)

- **Studio › Use › Dashboards** shows a page of tiles; pick the dashboard and the dates (today, last 7 / 30 days, this month,
  last month, last 3 / 6 / 12 months, this or last financial year). Tiles can refresh by themselves every 5 to 60 minutes.
- Every tile is a **saved report** (Report designer), shown as a number, columns, ranked bars, a line over time or a small table.
  Hover shows the values; **Table** shows any chart as a table; clicking a bar, a point or the number opens the full report with
  the same dates (and, when “drill by” is set, filtered to what was clicked).
- **Studio › Build › Dashboard designer** (permission fx.dashboards.design; ADMIN to start with): add tiles, pick the report,
  the columns and the chart, width (quarter to full), height, fixed dates for a tile, report options, and who sees the dashboard.
  The preview runs the real reports while you design.
- A dashboard never shows more than its reports allow: each tile runs with the viewer's own roles and data permissions.
- Chart colours follow a fixed, colour-blind-checked order; a legend appears when a chart has two or more series.

**Dashboards v2 (no database change):**
- **Free layout**: the canvas is 24 columns wide. Drag a tile by its title to move it, by its bottom-right corner to resize it;
  tiles it lands on move down. With a tile selected, arrow keys move it and Shift + arrows resize it. **Tidy up** closes the gaps.
- **Tiles straight from data**, like a chart tool's field wells: pick a SQL query, a view or a form, then
  **Axis** (dates by day, month, year, financial year, weekday or hour), **Legend** (splits the value into series),
  **Values** (sum, count, average, minimum, maximum, or number of rows) and **Filters**. SQL queries' own questions can be answered per tile.
  Tiles can still come from a saved report.
- Visuals: card, columns, stacked columns, bars, stacked bars, line, area, table. **Clicking** a data tile can open a chosen report,
  filtered to the bar clicked.
- Viewers run only the tiles saved on the dashboard (the server reads the tile from the saved layout). Tiles on SQL queries show their data to
  everyone who may open the dashboard, as a report on a query does; tiles on views and forms still check each viewer's permissions.
  Designing tiles on SQL queries needs the SQL queries permission.

## Studio › Messages and schedules (change 038)

Studio › Build › **Messages and schedules** (permission fx.messages.manage; ADMIN to start with).

- **Messages**: the words of an e-mail, SMS or WhatsApp message, with `{{fields}}` (patient name, doctor, date, bill no. …).
  SMS keeps its TRAI DLT template ID; WhatsApp its approved template name and language (fields go as {{1}}, {{2}} … in the order written).
  A preview shows sample values; **Send a test** queues one to any number or address.
- **When to send** (rules):
  - on an event: patient registered, appointment booked, appointment reminder (30 minutes to 2 days before), OP bill made,
    lab report ready (every test on the sample verified), patient admitted. To the patient (only on channels ticked at
    registration) or to fixed people (staff alerts). A new rule starts from now; nothing earlier is sent.
  - on a schedule: a saved report e-mailed daily / weekly / monthly at a set time, for yesterday, last 7 days, last month …,
    as a table with all rows in an attached CSV file. It runs with the rights of whoever saved the rule last. **Send now** runs it at once.
- **Outbox**: every message made, its status (queued, sent, simulated, failed, cancelled), tries and errors; **Send again** and **Cancel**.
  Failed sends are retried after 1, 5, 30 and 120 minutes.
- The API sends in the background every 30 seconds. With two IIS sites only one sends at a time (SQL application lock).

**Providers** go only in `C:\HMIS\config\appsettings.Production.json` on the server (never in the code or the database), then restart the site:

```json
"Messaging": {
  "Email":    { "Host": "smtp.office365.com", "Port": 587, "Ssl": true, "User": "hmis@…", "Password": "…", "From": "hmis@…", "FromName": "JMCHRC" },
  "Sms":      { "Url": "https://gateway…/send", "Method": "POST", "ContentType": "application/json",
                "Body": "{\"to\":\"{to}\",\"sender\":\"{sender}\",\"template_id\":\"{templateId}\",\"message\":\"{text}\"}",
                "Headers": { "authkey": "…" }, "Sender": "JMCHRC" },
  "WhatsApp": { "Provider": "meta", "ApiVersion": "v20.0", "PhoneNumberId": "…", "Token": "…" }
}
```

A channel without settings is **simulated**: messages are made and kept in the Outbox, but nothing leaves the hospital. The
Channels tab shows which are live. `"Worker": false` in the same section stops sending from that server.

## Asset Management, and Complaints & Maintenance (change 039)

Two modules that work together. The old "Biomedical Assets" menu entry is replaced by them.

**Asset Management** (permissions assets.view, assets.manage):
- **Teams**: Biomedical engineering, IT, Engineering and maintenance, Housekeeping and furniture, Transport. Add more in *Teams and categories*.
- **Categories** (31 to start with) decide the team, how often preventive maintenance (PPM) is due, expected life and criticality.
- **Asset register**: number `AST/26-27/000001`, make, model, serial, old tag, department, place, custodian, status (in use, in store,
  under repair, out of order, condemned), purchase, cost, supplier, warranty, AMC / CMC with vendor and dates, PPM interval and due date.
  Filters for out of order, PPM due in 30 days, and warranty or contract ending in 60 days. **Move or change status** keeps a history.
- **QR tags**: select assets and print A4 sheets of tags. Scanning a tag opens the asset; anyone signed in can raise a complaint from it.
- **Link to Stores**: mark Stores items that are equipment (*Stores items that are assets*). Each unit received into Stores (opening stock
  now, goods receipts later) waits in **Register assets received** until it is registered; item, make, cost and date come from Stores.

**Complaints & Maintenance** (permissions mnt.work, mnt.manage):
- **Raise complaint** is on the top bar of every screen, for every signed-in user: pick the asset (or the team, for rooms, plumbing, lights),
  what is wrong, where, how urgent (P1 critical to P4 low) and whether the asset is down. Number `CMP/26-27/000001`.
- Each team's **response and fix times** per priority (P1 15 min / 4 h, P2 1 h / 8 h, P3 4 h / 1 day, P4 1 day / 3 days to start with).
- **Work queue**: open jobs of my teams, counts (not assigned, past fix time, assets down), take or assign, start, hold, notes, mark fixed
  (cause, by the vendor, call no., cost). The person who raised it confirms and rates it, or reopens it; it closes by itself 3 days after it is fixed.
  An asset marked down goes *out of order*, *under repair* while being worked on, and back *in use* when fixed.
- **Spares** used on a job are issued from a store the technician is assigned to, first expiry first, and written in the Stores ledger
  (type MAINT_ISSUE, against the job number).
- **Preventive maintenance**: jobs are made automatically 7 days before an asset is due (hourly, one server at a time); a supervisor can
  make them earlier. When the job is done the next due date moves on a full interval.
- **Team members and response times**: who belongs to each team and who leads it. Leads assign, re-prioritise and cancel.
- Two new roles: *Maintenance technician* (assets.view, mnt.work) and *Maintenance supervisor* (all four). Give them to the users in Users.
- Reports and dashboards can use two new views: **Asset register** and **Complaints and maintenance jobs** (response and fix minutes, late, spares).

## Home and task boards (change 040)

- **Home** is a set of coloured tiles, one per module, sized to fill the screen with no scrolling. Modules in use are solid; planned
  ones are pale with their phase. The coloured chips filter by department; the box filters by module or screen name.
  The number on a tile is the work waiting in that module (red when something is urgent); hover to see what it is.
- **Opening a module** shows its task board, also without scrolling:
  - **Waiting for you**: a tile per piece of pending work with its count (urgent in red, to-do in the module colour, "all clear" in grey,
    figures such as "admitted today" in neutral). Each opens the screen where the work is done. Counts refresh every minute.
  - **Screens**: a tile for every screen of the module.
- The tasks of each module are listed in `frontend/assets/modules.js` (`tasks:` with key, label, link, kind); their counts and who may see
  them are in `api/Hmis.Api/Framework/TaskBoard.cs`, served by `GET /api/tasks?keys=…` in one query. A user sees a task only with one
  of its permissions. Tasks now: Front Office, Doctor Workbench, Admissions and Beds, Sample Collection, Laboratory, Pharmacy,
  Stores, Asset Management, Complaints & Maintenance and Studio (failed messages).
- On a small screen (under 900 px wide) the boards scroll as usual.

## OP bill for an admitted patient (change 040)

- When OP Bill opens a patient who is admitted now, a red alert shows the IP number, ward, bed, consultant and since when, and asks
  **why an OP bill is being made** (pick a reason or type one). "Choose another patient" goes back. The alert stays on the bill screen.
- The server refuses an OP bill for an admitted patient without that reason (also from Orders to bill), so it cannot be bypassed.
- The bill keeps the admission and the reason (`bill.Bill.AdmissionId`, `InpatientReason`), so these bills can be found and moved to
  the IP bill once IP Billing is live.

## Emergency (change 041)

- **Emergency board** (Emergency module): every patient in the emergency as a card coloured by triage, most urgent first, with the bay,
  time since arrival (red when past the time to be seen: red at once, yellow 30 min, green 2 h), doctor, MLC and the next step
  (Triage, Assign doctor, Doctor's note). Counters on top filter the board; **Bays** shows the red, yellow and green zones and who is in each bay.
- **Register a patient** (F2): a registered patient (search), a **new patient** with the least details (name, gender, age, a mobile), or an
  **unknown patient** (gender, identifying marks; named "Unknown Male 12" and completed later at Front Office). Arrival (walk-in, ambulance,
  referred, police), complaint, who brought them, **medico-legal case** (number MLC/26-27/000001, kind, police station, when informed),
  and optionally triage, vitals, bay and doctor at once. Number ER/26-27/000001.
- **The record** of each patient: triage and vitals again (re-triage kept in the timeline), bay, assign / hand over the doctor, MLC details,
  notes, observation, **disposition** (admit, discharge, refer, LAMA, absconded, died, brought dead, each asking for what it needs),
  cancel a wrong registration, print the emergency record and the **intimation to police**.
- **Doctor's note, orders and medicines**: assigning a doctor opens an OPD visit of type *Emergency* for that doctor (fee = the doctor's
  new-visit fee). The doctor writes the note in the doctor workbench (diagnosis, medicines with allergy checks, investigations and procedures,
  admission advice) and it shows in their worklist. The fee and orders are billed at **OP Bill** like any visit.
- **Admit** sends an urgent admission advice to the admission desk (Admissions › Admit), or uses the one the doctor already gave.
- **Emergency register**: attendances by date, outcome and MLC (Medico-legal register), with "police not informed" flagged.
- **Set-up**: emergency bays by zone. Emergency doctors are the doctors of a department named Emergency, Casualty or Trauma (listed first).
- Roles: *Emergency reception* (er.desk), *Emergency nurse* (er.desk, er.clinical), *Emergency doctor* (also emr.write). Bays: er.manage.
- Task board: red patients, waiting for triage, waiting for a doctor, MLC without police intimation, under observation, inside now, came today.
- Reports and dashboards: new view **Emergency attendances** (arrival hour, triage, MLC, minutes to doctor, minutes in the emergency, outcome).

### Emergency case sheet, admit and OT (change 042)

- The emergency doctor writes an **emergency case sheet** (Emergency board › patient › Case sheet), not the OPD consultation:
  complaint and history / mechanism of injury, past history, allergies; **primary survey ABCDE** with quick choices and vitals;
  secondary survey with system templates; **treatment given in the emergency** (drug or fluid, dose, route, time, who gave it) and
  procedures done; **investigations and procedures ordered** (billed at OP Bill, lab tests go to the lab); diagnosis (ICD);
  plan, advice and medicines to take home. Save (Ctrl+S), **sign**, correct with a reason, print.
  An emergency visit opened from the doctor workbench also goes to the case sheet.
- **Disposition › Admit (convert to IP)** and **Shift to OT (emergency surgery)**: OT asks the operation, surgeon and surgical department,
  and sends an urgent admission advice under the surgeon so the bed is ready after the operation. **Admit now** opens the admission
  screen with the patient and the advice (for users who can admit).

## Nursing (change 043)

- **Nursing station board** (Nursing module): every admitted patient of the nursing station as a tile by bed, with the last vitals and
  **NEWS2** early warning score, when the next vitals are due (NEWS2 0: 12 h; 1–4: 4 h; 5–6 or one sign at 3: 1 h; 7+: 15 min),
  medicine doses due now and overdue, new doctor orders, investigations not done, allergy, fall and pressure-sore risk, MLC.
  Counters on top filter the board. A nurse sees her own nursing stations (Masters › Nursing stations, or Users); "all nursing stations"
  and administrators see every one. Doctors open **My in-patients** from the Doctor Workbench.
- **Nursing chart** of each patient: *Overview*, *Vitals* (NEWS2 worked out as you type), *Medicines* (the medicine chart: each dose as a
  button for the day, due from an hour before its time, red when an hour late; record given, held, refused, not available or missed, with
  a reason; SOS doses when needed; STAT once), *Investigations* (mark done), *Intake and output* (8 am to 8 am, by shift, balance),
  *Assessments* (Morse fall scale, Braden scale) and *Notes and handover* (nursing notes, SBAR shift handover, doctor's progress notes).
- **Doctors' in-patient orders** (emr.write): medicines with dose, route, how often, dose times (set from how often, can be changed), days,
  SOS reason and instructions; a medicine that matches a recorded allergy needs a reason. Stop a medicine with a reason. Investigations and
  procedures (they go on the in-patient bill when it comes). Nurses acknowledge new orders.
- Nothing is deleted: a wrong entry is **struck off** with a reason by the nurse who made it, within 24 hours, and stays on the chart.
- Permissions: nur.chart (chart, only for one's nursing stations), nur.view (read). Roles *Ward nurse* and *Nursing in-charge*.
- Task board: doses overdue, NEWS2 5 or more, vitals due, patients with new orders, investigations not done, patients in my stations;
  doctors see *My in-patients*.

### NABH nursing e-forms (change 044)

- **26 nursing e-forms** for the NABH 6th edition (AAC, COP, MOM, PRE, IPC, PSQ): nursing initial assessment, care plan (doctor countersigns),
  reassessment each shift, wound chart, pain (NRS, Wong-Baker, FLACC), nutrition (MUST), DVT risk (Padua), vulnerable patient, restraint order
  and monitoring, neuro observation (GCS), diabetic chart, ICU flowsheet, high-alert medicine double check, verbal orders, narcotic register,
  adverse drug reaction, blood transfusion, lines and devices bundles (IV, central line, catheter, ventilator), pre-op checklist, procedural
  sedation, post-op monitoring, transfer note, patient education, discharge checklist, end-of-life care, incident report.
- **Nursing › NABH forms set-up** (nur.manage): switch each form on or off for the unit, and set its time limit (within N hours of admission,
  or every N hours). Vitals, intake-output, the medicine chart, Morse, Braden, notes and handover can be switched off too. Preview any form.
- In the nursing chart, **Forms** lists the forms switched on, with Due / Overdue / Done, the last score and risk, history, and the
  countersigns still needed (a second nurse, or the doctor). Forms that run over time (restraint, transfusion, post-op, sedation, care plan,
  end of life) stay open while rows are added and are then closed. Struck off with a reason, never deleted; earlier versions are kept.
- The station board and task boards show forms overdue and forms waiting for a countersign (nurses; doctors: "Nursing forms to countersign").
- The forms are defined in `frontend/assets/nursing-forms.json`. The API embeds the same file at build time, checks every answer and works out
  the score from it, so a change to a form is one edit to that file (then Deploy).

## ABDM bridge and Scan and Share (change 045)

- **Bridge**: the ABDM gateway calls the HMIS back at `{Abdm:BridgeUrl}` = `https://<public address>/abdm-bridge/...`. Every callback's signed
  token is checked against ABDM's keys (Abdm:CertsUrl) in Sandbox and Production; the HMIS answers 202 and replies to the gateway later.
  Every message both ways is kept in `abdm.Message` (Aadhaar and OTPs never; mobile numbers masked).
- **Scan and Share (M1)**: a patient scans a registration counter's ABDM QR in the ABHA app and shares the profile; the HMIS gives a token number
  (the same token if the same ABHA scans again within 30 minutes) and sends it to the phone. **Front Office › ABHA Scan and Share** lists the
  tokens; *Register* opens the registration form filled from the shared profile, and saving it marks the ABHA as verified. A patient
  registered before shows *Use JMCHRC:…*.
- **Masters › ABDM set-up** (abdm.manage): the connection and the steps still to do, *Test the keys*, *Register the bridge URL*, *Attach the
  hospital as HIP*, registration counters (their codes go into the counter QR codes downloaded from the HFR portal), a test Scan and Share
  (not in production), and the message log.
- Server settings (in `C:\HMIS\config\appsettings.Production.json`, section `Abdm`): `Mode` (Simulator, Sandbox, Production), `ClientId`,
  `ClientSecret`, `HipId` (the hospital's HFR ID), `HipName`, `BridgeUrl`. The gateway addresses (`GatewayBaseUrl`, `CertsUrl`,
  `BridgeRegisterUrl`, `HipRegisterUrl`, `OnSharePath`) have sandbox defaults and can be changed there if ABDM moves them.

## 4. Coming next

- Refunds and deposits, day-end cash handover report, price enquiry and surgery estimate.
- The OP pharmacy (item master, stock and sale against the prescription).
- Bed transfer and discharge with the final IP bill.
- Nursing: drug requests to the ward store, diet, care plans; the IP bill picks up nursing orders.

## Notes for developers

- Each screen is one HTML file that loads `config.js`, `modules.js`, `lookups.js` and `hmis.js`. To add a screen, copy an existing one, set `data-module` and `data-root` on `<body>`, and add its `href` in `modules.js`.
- Codes for lists live in `frontend/assets/lookups.js`. After changing them, regenerate the seed with `node database/tools/gen-seed.js > database/002_seed.sql`. The seed only adds rows that are missing.
- Keyboard: `/` focuses patient search from any screen; `Ctrl+S` saves the registration form.
