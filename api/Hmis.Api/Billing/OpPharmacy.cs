using System.Data;
using Dapper;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Billing;

/// <summary>
/// Change 095: pharmacy OP sale and prescription review.
///   - Sale at the counter to a registered patient, by first expiry (FEFO), at the batch's sale rate (MRP includes GST),
///     on a pharmacy bill (kind PH). Discount up to the item's OP discount, more only with discount approval rights.
///     Schedule H1 and X medicines need the OPD prescription or the outside prescriber's name and registration number.
///   - A company patient whose company gives pharmacy credit is billed on credit (with a referral letter that covers
///     pharmacy, when there is one, up to the credit left on it); the patient pays the co-payment.
///   - Medicines brought back go back to their batch; the money comes back through refund approval.
///   - Prescription review: finalised OPD prescriptions, checked by the pharmacist, with queries to the doctor.
/// </summary>
public sealed partial class IpBillingService
{
    private static readonly string[] RxSchedules = { "H1", "X" };

    // ================================================================== items

    public async Task<IEnumerable<dynamic>> OpItemsAsync(int storeId, string? q, int facilityId, string username, bool allStores)
    {
        var term = Clean(q, 60);
        if (term is null || term.Length < 2) return Array.Empty<object>();
        await using var c = await _db.OpenAsync();
        await CheckStore(c, null, storeId, facilityId, username, allStores);
        var ids = await Hmis.Api.Scm.ItemFinder.FindAsync(c, term, 120, "i.IsActive = 1 AND i.IsSaleable = 1 AND i.ItemStatus IN ('ACTIVE', 'NO_PURCHASE')");
        if (ids.Count == 0) return Array.Empty<object>();
        return await c.QueryAsync($@"
            SELECT TOP 30 i.ItemId AS id, i.Code AS code, i.Name AS name, i.GenericName AS generic, i.IssueUom AS uom, i.ScheduleCode AS schedule,
                   i.GstPercent AS gstPercent, ISNULL(i.OpDiscountPercent, 0) AS maxDiscount,
                   ISNULL((SELECT SUM(b.Qty) FROM scm.StockBatch b WHERE b.StoreId = @storeId AND b.ItemId = i.ItemId AND {Sellable}), 0) AS stock,
                   r.Rate AS rate, r.Mrp AS mrp, r.BatchNo AS batchNo, r.ExpiryDate AS expiry
              FROM OPENJSON(@ids) j
              JOIN scm.Item i ON i.ItemId = CAST(j.[value] AS int)
              OUTER APPLY (SELECT TOP 1 {BatchRate} AS Rate, CAST(ROUND(b.UnitMrp, 2) AS decimal(12,2)) AS Mrp, NULLIF(b.BatchNo, '') AS BatchNo, b.ExpiryDate
                             FROM scm.StockBatch b WHERE b.StoreId = @storeId AND b.ItemId = i.ItemId AND {Sellable}
                            ORDER BY ISNULL(b.ExpiryDate, '9999-12-31'), b.BatchId) r
             ORDER BY CASE WHEN r.Rate IS NULL THEN 1 ELSE 0 END, CAST(j.[key] AS int)",
            new { storeId, ids = global::System.Text.Json.JsonSerializer.Serialize(ids), today = Today.ToDateTime(TimeOnly.MinValue) });
    }

    // ================================================================== prescriptions

    private const string RxHeadSql = @"SELECT e.EncounterId AS encounterId, p.Uhid AS uhid, TRIM(CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName)) AS patientName,
               p.GenderCode AS gender, p.DateOfBirth AS dob, p.Mobile AS mobile, d.FullName AS doctorName, d.DoctorId AS doctorId, v.VisitNo AS visitNo, v.VisitDate AS visitDate,
               e.Status AS encounterStatus, ISNULL(r.Status, 'NEW') AS status, r.Note AS note, r.QueryText AS queryText, r.QueryAt AS queryAt, r.QueryBy AS queryBy,
               r.ReplyText AS replyText, r.ReplyAt AS replyAt, r.ReplyBy AS replyBy, r.ReviewedAt AS reviewedAt, r.ReviewedBy AS reviewedBy, b.BillNo AS billNo,
               (SELECT COUNT(*) FROM emr.EncounterMedicine m WHERE m.EncounterId = e.EncounterId) AS medicines
          FROM emr.Encounter e
          JOIN pat.Patient p ON p.PatientId = e.PatientId
          JOIN opd.Visit v ON v.VisitId = e.VisitId
          JOIN opd.Doctor d ON d.DoctorId = e.DoctorId
          LEFT JOIN phm.RxReview r ON r.EncounterId = e.EncounterId
          LEFT JOIN bill.Bill b ON b.BillId = r.BillId";

    /// <summary>Finalised OPD prescriptions with medicines, for review. status: open (new, query, answered, reviewed), query, done, all.</summary>
    public async Task<IEnumerable<dynamic>> RxListAsync(DateOnly? date, string? status, string? q, int facilityId)
    {
        var day = date ?? Today;
        var term = Clean(q, 60);
        var st = (status ?? "open").ToLowerInvariant();
        var filter = st switch
        {
            "query" => "AND r.Status IN ('QUERY', 'ANSWERED')",
            "done" => "AND r.Status IN ('DISPENSED', 'PARTIAL', 'NOTTAKEN')",
            "all" => "",
            _ => "AND (r.Status IS NULL OR r.Status IN ('REVIEWED', 'QUERY', 'ANSWERED'))"
        };
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(RxHeadSql + $@"
             WHERE v.FacilityId = @facilityId AND e.Status = 'FINAL' AND v.VisitDate = @day
               AND EXISTS (SELECT 1 FROM emr.EncounterMedicine m WHERE m.EncounterId = e.EncounterId) {filter}
               AND (@term IS NULL OR p.Uhid LIKE '%' + @term + '%' OR p.Mobile = @term OR CONCAT(p.FirstName, ' ', p.LastName) LIKE '%' + @term + '%' OR d.FullName LIKE '%' + @term + '%')
             ORDER BY CASE ISNULL(r.Status, 'NEW') WHEN 'ANSWERED' THEN 0 WHEN 'NEW' THEN 1 WHEN 'REVIEWED' THEN 2 WHEN 'QUERY' THEN 3 ELSE 4 END, e.EncounterId DESC",
            new { facilityId, day = day.ToDateTime(TimeOnly.MinValue), term });
    }

    /// <summary>One prescription with its medicines, each matched to a saleable item in stock in this pharmacy (by the drug).</summary>
    public async Task<object> RxAsync(long encounterId, int? storeId, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var head = await c.QuerySingleOrDefaultAsync(RxHeadSql + " WHERE e.EncounterId = @encounterId AND v.FacilityId = @facilityId", new { encounterId, facilityId })
            ?? throw new NotFound("Prescription not found");
        var meds = await c.QueryAsync($@"
            SELECT m.[LineNo] AS [lineNo], m.DrugName AS drugName, m.Generic AS generic, m.Dose AS dose, m.FrequencyCode AS frequency, m.RouteCode AS route, m.Days AS days,
                   m.Qty AS qty, m.InstructionCode AS instruction, m.Remarks AS remarks, m.DrugId AS drugId,
                   it.ItemId AS itemId, it.Name AS itemName, it.ScheduleCode AS schedule, it.GstPercent AS gstPercent, it.MaxDiscount AS maxDiscount, it.Stock AS stock, it.Rate AS rate
              FROM emr.EncounterMedicine m
              OUTER APPLY (SELECT TOP 1 i.ItemId, i.Name, i.ScheduleCode, i.GstPercent, ISNULL(i.OpDiscountPercent, 0) AS MaxDiscount,
                                  ISNULL(s.Stock, 0) AS Stock, r.Rate
                             FROM scm.Item i
                             OUTER APPLY (SELECT SUM(b.Qty) AS Stock FROM scm.StockBatch b WHERE b.StoreId = @storeId AND b.ItemId = i.ItemId AND {Sellable}) s
                             OUTER APPLY (SELECT TOP 1 {BatchRate} AS Rate FROM scm.StockBatch b WHERE b.StoreId = @storeId AND b.ItemId = i.ItemId AND {Sellable}
                                           ORDER BY ISNULL(b.ExpiryDate, '9999-12-31'), b.BatchId) r
                            WHERE m.DrugId IS NOT NULL AND i.DrugId = m.DrugId AND i.IsActive = 1 AND i.IsSaleable = 1
                            ORDER BY CASE WHEN ISNULL(s.Stock, 0) > 0 THEN 0 ELSE 1 END, i.Name) it
             WHERE m.EncounterId = @encounterId ORDER BY m.[LineNo]",
            new { encounterId, storeId = storeId ?? 0, today = Today.ToDateTime(TimeOnly.MinValue) });
        var allergies = await c.QueryAsync<string>(@"SELECT TOP 1 Allergies FROM emr.PatientClinical pc JOIN emr.Encounter e ON e.PatientId = pc.PatientId WHERE e.EncounterId = @encounterId",
            new { encounterId });
        return new { head, medicines = meds, allergies = allergies.FirstOrDefault() };
    }

    public sealed record RxActionIn(string? Action, string? Text);

    /// <summary>The pharmacist's action on a prescription: REVIEWED (with a note), QUERY (to the doctor), NOTTAKEN (the patient did not buy).</summary>
    public async Task RxActAsync(long encounterId, RxActionIn b, int facilityId, string username)
    {
        var action = (b.Action ?? "").Trim().ToUpperInvariant();
        var text = Clean(b.Text, 500);
        if (action is not ("REVIEWED" or "QUERY" or "NOTTAKEN")) throw Invalid("action", "Choose reviewed, query to the doctor or not taken");
        if (action == "QUERY" && text is null) throw Invalid("text", "Write the query for the doctor");
        await using var c = await _db.OpenAsync();
        var ok = await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM emr.Encounter e JOIN opd.Visit v ON v.VisitId = e.VisitId
            WHERE e.EncounterId = @encounterId AND v.FacilityId = @facilityId AND e.Status = 'FINAL'", new { encounterId, facilityId });
        if (ok == 0) throw new NotFound("Prescription not found");
        var cur = await c.ExecuteScalarAsync<string?>("SELECT Status FROM phm.RxReview WHERE EncounterId = @encounterId", new { encounterId });
        if (cur is "DISPENSED" or "PARTIAL") throw new OpdConflict("These medicines are already sold.");
        if (cur == "QUERY" && action == "QUERY") throw new OpdConflict("A query is already waiting for the doctor's reply.");
        await c.ExecuteAsync(@"MERGE phm.RxReview AS t USING (SELECT @encounterId AS EncounterId) s ON t.EncounterId = s.EncounterId
            WHEN NOT MATCHED THEN INSERT (EncounterId, Status) VALUES (@encounterId, 'REVIEWED');", new { encounterId });
        if (action == "QUERY")
            await c.ExecuteAsync(@"UPDATE phm.RxReview SET Status = 'QUERY', QueryText = @text, QueryAt = SYSUTCDATETIME(), QueryBy = @username, ReplyText = NULL, ReplyAt = NULL, ReplyBy = NULL,
                UpdatedAt = SYSUTCDATETIME() WHERE EncounterId = @encounterId", new { encounterId, text, username });
        else
            await c.ExecuteAsync(@"UPDATE phm.RxReview SET Status = @action, Note = ISNULL(@text, Note), ReviewedAt = SYSUTCDATETIME(), ReviewedBy = @username,
                UpdatedAt = SYSUTCDATETIME() WHERE EncounterId = @encounterId", new { encounterId, action, text, username });
        await Audit(c, null, "phm.RxReview", encounterId.ToString(), "U", cur, new { action, text }, username);
    }

    /// <summary>Queries from the pharmacy to this doctor (their own patients), waiting or answered in the last 7 days.</summary>
    public async Task<IEnumerable<dynamic>> RxQueriesAsync(string username, bool all, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(RxHeadSql + @"
             WHERE v.FacilityId = @facilityId AND r.QueryText IS NOT NULL AND (r.Status = 'QUERY' OR r.QueryAt >= DATEADD(day, -7, SYSUTCDATETIME()))
               AND (@all = 1 OR d.UserId = (SELECT UserId FROM sec.AppUser WHERE Username = @username))
             ORDER BY CASE WHEN r.Status = 'QUERY' THEN 0 ELSE 1 END, r.QueryAt DESC", new { username, all, facilityId });
    }

    public async Task RxReplyAsync(long encounterId, string? reply, int facilityId, string username, bool anyDoctor)
    {
        var text = Clean(reply, 500) ?? throw Invalid("reply", "Write the reply");
        await using var c = await _db.OpenAsync();
        var row = await c.QuerySingleOrDefaultAsync<(string Status, int? DoctorUser)>(@"SELECT r.Status, d.UserId FROM phm.RxReview r
              JOIN emr.Encounter e ON e.EncounterId = r.EncounterId JOIN opd.Doctor d ON d.DoctorId = e.DoctorId JOIN opd.Visit v ON v.VisitId = e.VisitId
             WHERE r.EncounterId = @encounterId AND v.FacilityId = @facilityId", new { encounterId, facilityId });
        if (row.Status is null) throw new NotFound("Query not found");
        if (row.Status != "QUERY") throw new OpdConflict("There is no query waiting on this prescription.");
        if (!anyDoctor && row.DoctorUser != await c.ExecuteScalarAsync<int?>("SELECT UserId FROM sec.AppUser WHERE Username = @username", new { username }))
            throw new OpdConflict("Only the prescribing doctor answers this query.");
        await c.ExecuteAsync(@"UPDATE phm.RxReview SET Status = 'ANSWERED', ReplyText = @text, ReplyAt = SYSUTCDATETIME(), ReplyBy = @username, UpdatedAt = SYSUTCDATETIME()
            WHERE EncounterId = @encounterId", new { encounterId, text, username });
        await Audit(c, null, "phm.RxReview", encounterId.ToString(), "U", null, new { reply = text }, username);
    }

    // ================================================================== sale

    public sealed record OpSaleLineIn(int ItemId, int Qty, decimal? DiscountPercent);
    public sealed record OpSaleIn(int StoreId, string? Uhid, long? EncounterId, List<OpSaleLineIn>? Lines, List<PaymentInput>? Payments,
        string? PrescriberName, string? PrescriberRegNo, string? RxRef, string? Remarks, bool? Quote);

    private sealed class SaleTerms
    {
        public string BillType = "CASH";
        public int? PayerId; public string? PayerName; public decimal Copay; public long? LetterId; public string? LetterNo; public decimal? CreditLeft; public string? Note;
    }

    /// <summary>Pharmacy credit for a company patient: the company gives pharmacy credit, and its letter (if any) covers pharmacy.</summary>
    private async Task<SaleTerms> SaleTermsAsync(SqlConnection c, IDbTransaction? tx, long patientId)
    {
        var t = new SaleTerms();
        var pp = await c.QuerySingleOrDefaultAsync<(string? Settle, int? PayerId)>(
            "SELECT PayerType, PayerId FROM pat.PatientPayer WHERE PatientId = @patientId AND IsDefault = 1 AND IsActive = 1", new { patientId }, tx);
        if (pp.Settle is not ("CORP" or "INS") || pp.PayerId is not { } pid) return t;
        var o = await c.QuerySingleAsync<(string Name, bool Active, string BillingType, string CreditScope, bool CashBillPharmacy, decimal CopayPercent, DateTime? MouEnd, bool LetterRequired)>(
            "SELECT Name, IsActive, BillingType, CreditScope, CashBillPharmacy, CopayPercent, MouEnd, LetterRequired FROM core.Payer WHERE PayerId = @pid", new { pid }, tx);
        t.PayerName = o.Name;
        if (!o.Active || (o.MouEnd is { } end && DateOnly.FromDateTime(end) < Today)) { t.Note = $"{o.Name}: no credit now, so this is a cash sale."; return t; }
        if (o.CashBillPharmacy || o.CreditScope == "IPD") { t.Note = $"{o.Name} patients pay for OP medicines themselves."; return t; }
        var l = await c.QuerySingleOrDefaultAsync<(long Id, string LetterNo, DateTime ValidTill, bool CoversPharmacy, decimal? OrgPercent, decimal? CreditLimit, decimal Used)>(@"
            SELECT TOP 1 l.LetterId, l.LetterNo, l.ValidTill, l.CoversPharmacy, l.OrgPercent, l.CreditLimit,
                   ISNULL((SELECT SUM(b.CreditAmount) FROM bill.Bill b WHERE b.LetterId = l.LetterId AND b.Status = 'FINAL'), 0)
              FROM pat.PatientLetter l WHERE l.PatientId = @patientId AND l.PayerId = @pid AND l.Status = 'ACTIVE'
             ORDER BY l.IssueDate DESC, l.LetterId DESC", new { patientId, pid }, tx);
        var valid = l.LetterNo is not null && DateOnly.FromDateTime(l.ValidTill) >= Today;
        if (valid && !l.CoversPharmacy) { t.Note = $"Letter {l.LetterNo} does not cover pharmacy, so this is a cash sale."; return t; }
        if (!valid && o.LetterRequired) { t.Note = $"{o.Name} gives credit only with a valid referral letter, so this is a cash sale."; return t; }
        t.BillType = "CREDIT"; t.PayerId = pid;
        t.Copay = o.BillingType == "FREE" ? 0 : valid && l.OrgPercent is { } op ? 100 - op : o.CopayPercent;
        if (valid) { t.LetterId = l.Id; t.LetterNo = l.LetterNo; t.CreditLeft = l.CreditLimit is { } cl ? Math.Max(0, cl - l.Used) : null; }
        return t;
    }

    /// <summary>
    /// Sells (or, with Quote, only prices) medicines. Each item is taken from its batches by first expiry; a line per batch is kept.
    /// The bill: MRP includes GST; money is rounded to the rupee; a credit bill splits it with the company.
    /// </summary>
    public async Task<object> SellAsync(OpSaleIn b, int facilityId, string username, bool allStores, bool canApproveDiscount)
    {
        var lines = (b.Lines ?? new()).Where(x => x.Qty != 0).ToList();
        if (lines.Count == 0) throw Invalid("lines", "Add the medicines to sell");
        if (lines.Any(x => x.Qty is < 1 or > 9999)) throw Invalid("lines", "Quantity: 1 to 9999");
        if (lines.GroupBy(x => x.ItemId).Any(g => g.Count() > 1)) throw Invalid("lines", "Each medicine once on the bill: change its quantity");
        if (lines.Any(x => x.DiscountPercent is < 0 or > 100)) throw Invalid("lines", "Discount: 0 to 100%");
        var uhid = Clean(b.Uhid, 30) ?? throw Invalid("uhid", "Choose the patient");
        var quote = b.Quote ?? false;
        var payments = b.Payments ?? new List<PaymentInput>();
        if (!quote)
            foreach (var pm in payments)
            {
                var mode = (pm.Mode ?? "").Trim().ToUpperInvariant();
                if (!PayModes.Contains(mode)) throw Invalid("payments", "Choose how the money is paid");
                if (pm.Amount <= 0 || R2(pm.Amount) != pm.Amount) throw Invalid("payments", "Enter the amount received, in rupees and paise");
                if (mode != "CASH" && Clean(pm.Reference, 60) is null) throw Invalid("payments", "Enter the card, UPI, cheque or bank reference");
            }

        await using var c = await _db.OpenAsync();
        await CheckStore(c, null, b.StoreId, facilityId, username, allStores);
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM scm.Store WHERE StoreId = @StoreId AND IsSaleCounter = 1 AND IsActive = 1", new { b.StoreId }) == 0)
            throw Invalid("storeId", "Choose a selling pharmacy");
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var p = await c.QuerySingleOrDefaultAsync<(long Id, string Uhid, bool Deceased, string? PayerTypeCode)>(@"SELECT p.PatientId, p.Uhid, p.IsDeceased,
                (SELECT TOP 1 ISNULL(pp.PayerTypeCode, pp.PayerType) FROM pat.PatientPayer pp WHERE pp.PatientId = p.PatientId AND pp.IsDefault = 1 AND pp.IsActive = 1)
              FROM pat.Patient p WHERE p.PatientId = (SELECT ISNULL(MergedIntoPatientId, PatientId) FROM pat.Patient WHERE Uhid = @uhid)", new { uhid }, tx);
        if (p.Id == 0) throw Invalid("uhid", "No patient with this UHID");
        if (p.Deceased && !quote) throw new OpdConflict("This patient is recorded as deceased.");
        if (b.EncounterId is { } eid)
        {
            var enc = await c.QuerySingleOrDefaultAsync<(long PatientId, string Status)>("SELECT PatientId, Status FROM emr.Encounter WHERE EncounterId = @eid", new { eid }, tx);
            if (enc.Status is null || enc.PatientId != p.Id) throw Invalid("encounterId", "That prescription is not this patient's");
            if (enc.Status != "FINAL") throw Invalid("encounterId", "The doctor has not finished this prescription");
            if (!quote && await c.ExecuteScalarAsync<string?>("SELECT Status FROM phm.RxReview WHERE EncounterId = @eid", new { eid }, tx) == "QUERY")
                throw new OpdConflict("A query on this prescription is waiting for the doctor's reply.");
        }
        var prescriber = Clean(b.PrescriberName, 120); var regNo = Clean(b.PrescriberRegNo, 40);

        var today = Today.ToDateTime(TimeOnly.MinValue);
        var outLines = new List<(int ItemId, string Name, long BatchId, string? BatchNo, DateTime? Expiry, int Qty, decimal Mrp, decimal Rate, decimal Pct, decimal Gst, string? Schedule, decimal Amount)>();
        foreach (var ln in lines)
        {
            var it = await c.QuerySingleOrDefaultAsync<(string Name, bool Saleable, string? Schedule, decimal Gst, decimal? MaxDisc)>(
                "SELECT Name, CAST(CASE WHEN IsActive = 1 AND IsSaleable = 1 THEN 1 ELSE 0 END AS bit), ScheduleCode, GstPercent, OpDiscountPercent FROM scm.Item WHERE ItemId = @ItemId",
                new { ln.ItemId }, tx);
            if (it.Name is null || !it.Saleable) throw Invalid("lines", "A medicine on the bill cannot be sold. Remove it.");
            var pct = R2(ln.DiscountPercent ?? 0);
            if (pct > (it.MaxDisc ?? 0) && !canApproveDiscount)
                throw Invalid("lines", $"{it.Name}: discount up to {it.MaxDisc ?? 0:0.##}% (more needs discount approval rights)");
            if (it.Schedule is { } sc && RxSchedules.Contains(sc) && b.EncounterId is null && (prescriber is null || regNo is null))
                throw Invalid("prescriberName", $"{it.Name} is Schedule {sc}: choose the OPD prescription, or enter the prescribing doctor's name and registration number");
            var batches = (await c.QueryAsync<(long BatchId, decimal Qty, decimal UnitMrp, decimal Rate, string? BatchNo, DateTime? Expiry)>($@"
                SELECT b.BatchId, b.Qty, b.UnitMrp, {BatchRate}, NULLIF(b.BatchNo, ''), b.ExpiryDate FROM scm.StockBatch b {(quote ? "" : "WITH (UPDLOCK)")} JOIN scm.Item i ON i.ItemId = b.ItemId
                 WHERE b.StoreId = @StoreId AND b.ItemId = @ItemId AND {Sellable}
                 ORDER BY ISNULL(b.ExpiryDate, '9999-12-31'), b.BatchId", new { b.StoreId, ln.ItemId, today }, tx)).ToList();
            var have = batches.Sum(x => Math.Floor(x.Qty));
            if (have < ln.Qty) throw new OpdConflict($"{it.Name}: only {have:0} in stock that can be sold");
            var left = ln.Qty;
            foreach (var bt in batches)
            {
                if (left == 0) break;
                var take = (int)Math.Min(left, Math.Floor(bt.Qty));
                if (take <= 0) continue;
                var gross = take * bt.Rate;
                outLines.Add((ln.ItemId, it.Name, bt.BatchId, bt.BatchNo, bt.Expiry, take, R2(bt.UnitMrp), bt.Rate, pct, it.Gst, it.Schedule, R2(gross - R2(gross * pct / 100))));
                left -= take;
            }
        }
        var grossAll = outLines.Sum(x => R2(x.Qty * x.Rate));
        var exact = outLines.Sum(x => x.Amount);
        var discAll = grossAll - exact;
        var net = Math.Round(exact, 0, MidpointRounding.AwayFromZero);
        var gstIncluded = outLines.Sum(x => x.Gst > 0 ? R2(x.Amount * x.Gst / (100 + x.Gst)) : 0);
        var terms = await SaleTermsAsync(c, tx, p.Id);
        decimal credit = 0;
        var notes = new List<string>();
        if (terms.Note is not null) notes.Add(terms.Note);
        if (terms.BillType == "CREDIT")
        {
            credit = net - Math.Round(net * terms.Copay / 100, 0, MidpointRounding.AwayFromZero);
            if (terms.CreditLeft is { } cl && credit > cl) { notes.Add($"Only ₹{cl:0.00} of credit is left on letter {terms.LetterNo}; the patient pays the rest."); credit = cl; }
            if (credit <= 0) { terms.BillType = "CASH"; credit = 0; }
        }
        var patientPays = net - credit;
        var summary = new
        {
            billType = terms.BillType, payerName = terms.PayerName, letterNo = terms.LetterNo, copayPercent = terms.BillType == "CREDIT" ? terms.Copay : 0,
            note = notes.Count == 0 ? null : string.Join(" ", notes),
            gross = grossAll, discount = discAll, roundOff = net - exact, net, gstIncluded, creditAmount = credit, patientAmount = patientPays,
            lines = outLines.Select(x => new { itemId = x.ItemId, itemName = x.Name, batchNo = x.BatchNo, expiry = x.Expiry, qty = x.Qty, mrp = x.Mrp, rate = x.Rate, discountPercent = x.Pct, gstPercent = x.Gst, schedule = x.Schedule, amount = x.Amount })
        };
        if (quote) { await tx.RollbackAsync(); return summary; }

        var paid = payments.Sum(x => R2(x.Amount));
        if (paid != patientPays) throw Invalid("payments", patientPays == 0 ? $"{terms.PayerName} pays the whole bill: take no payment" : $"Collect ₹{patientPays:0.00} (entered ₹{paid:0.00})");
        var fy = FinancialYear;
        var billNo = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "PHBILL");
        var svc = await c.ExecuteScalarAsync<int?>("SELECT ServiceId FROM bill.Service WHERE FacilityId = @facilityId AND Code = 'PHARMACY'", new { facilityId }, tx)
            ?? throw new OpdConflict("The service PHARMACY is missing. Run database change 054.");
        var remarks = Clean(b.Remarks, 250) ?? "Pharmacy OP sale";
        var billId = await c.ExecuteScalarAsync<long>(@"
            INSERT bill.Bill (BillNo, FacilityId, PatientId, PayerId, PayerTypeCode, BillType, BillKind, GrossAmount, DiscountAmount, TaxAmount, RoundOff, NetAmount,
                              PaidAmount, CreditAmount, FreeAmount, DueAmount, Remarks, CreatedBy, LetterId)
            OUTPUT INSERTED.BillId
            VALUES (@billNo, @facilityId, @pid, @payerId, @ptype, @billType, 'PH', @gross, @disc, 0, @round, @net, @paid, @credit, 0, 0, @remarks, @username, @letterId)",
            new
            {
                billNo, facilityId, pid = p.Id, payerId = terms.BillType == "CREDIT" ? terms.PayerId : null, ptype = p.PayerTypeCode, billType = terms.BillType,
                gross = grossAll, disc = discAll, round = net - exact, net, paid, credit, remarks, username, letterId = credit > 0 ? terms.LetterId : null
            }, tx);
        await c.ExecuteAsync(@"INSERT phm.SaleInfo (BillId, StoreId, EncounterId, PrescriberName, PrescriberRegNo, RxRef) VALUES (@billId, @StoreId, @EncounterId, @prescriber, @regNo, @rxRef)",
            new { billId, b.StoreId, b.EncounterId, prescriber, regNo, rxRef = Clean(b.RxRef, 60) }, tx);
        short lineNo = 0;
        foreach (var x in outLines)
        {
            var cost = await Hmis.Api.Scm.ScmService.StockOut(c, tx, facilityId, x.BatchId, x.Qty, "SALE", "OPSALE", billId, billNo, username);
            lineNo++;
            await c.ExecuteAsync(@"INSERT phm.SaleLine (BillId, [LineNo], ItemId, ItemName, BatchId, Qty, UnitMrp, UnitRate, UnitCost, DiscountPercent, GstPercent, Amount, ScheduleCode)
                VALUES (@billId, @lineNo, @ItemId, @Name, @BatchId, @Qty, @Mrp, @Rate, @cost, @Pct, @Gst, @Amount, @Schedule)",
                new { billId, lineNo, x.ItemId, x.Name, x.BatchId, x.Qty, x.Mrp, x.Rate, cost, x.Pct, x.Gst, x.Amount, x.Schedule }, tx);
            var g = R2(x.Qty * x.Rate);
            await c.ExecuteAsync(@"INSERT bill.BillLine (BillId, [LineNo], ServiceId, ServiceCode, ServiceName, Qty, UnitPrice, BasePrice, GrossAmount, DiscountAmount, TaxPercent, TaxAmount, NetAmount, ServiceDate, Remarks)
                VALUES (@billId, @lineNo, @svc, 'PHARMACY', @Name, @Qty, @Rate, @Rate, @g, @d, 0, 0, @Amount, @today, @remark)",
                new { billId, lineNo, svc, x.Name, x.Qty, x.Rate, g, d = g - x.Amount, x.Amount, today, remark = $"Batch {x.BatchNo ?? "-"}{(x.Expiry is { } e ? " exp " + e.ToString("MM/yy") : "")}" }, tx);
        }
        if (payments.Count > 0)
        {
            var receiptNo = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "RECEIPT");
            foreach (var pm in payments) await BillingService.InsertPaymentAsync(c, tx, billId, receiptNo, pm with { Mode = pm.Mode!.Trim() }, username);
        }
        if (b.EncounterId is { } enId)
        {
            var prescribed = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM emr.EncounterMedicine WHERE EncounterId = @enId", new { enId }, tx);
            var status = lines.Count >= prescribed ? "DISPENSED" : "PARTIAL";
            await c.ExecuteAsync(@"MERGE phm.RxReview AS t USING (SELECT @enId AS EncounterId) s ON t.EncounterId = s.EncounterId
                WHEN MATCHED THEN UPDATE SET Status = @status, BillId = @billId, UpdatedAt = SYSUTCDATETIME()
                WHEN NOT MATCHED THEN INSERT (EncounterId, Status, BillId, ReviewedAt, ReviewedBy) VALUES (@enId, @status, @billId, SYSUTCDATETIME(), @username);",
                new { enId, status, billId, username }, tx);
        }
        await Audit(c, tx, "Bill", billNo, "C", null, new { what = "Pharmacy OP sale", uhid = p.Uhid, b.StoreId, b.EncounterId, net, credit, lines = outLines.Count }, username);
        await tx.CommitAsync();
        return await SaleAsync(billId, facilityId);
    }

    // ================================================================== sales, returns

    public async Task<IEnumerable<dynamic>> SalesAsync(int storeId, DateOnly? from, DateOnly? to, string? q, int facilityId, string username, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        await CheckStore(c, null, storeId, facilityId, username, allStores);
        var f = from ?? Today; var t = to ?? Today;
        return await c.QueryAsync(@"SELECT b.BillId AS id, b.BillNo AS billNo, b.BillDate AS billDate, b.BillType AS billType, b.NetAmount AS netAmount, b.PaidAmount AS paidAmount,
                   b.CreditAmount AS creditAmount, b.Status AS status, p.Uhid AS uhid, TRIM(CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName)) AS patientName, b.CreatedBy AS createdBy,
                   ISNULL((SELECT SUM(r.Amount) FROM phm.SaleReturn r WHERE r.BillId = b.BillId), 0) AS returnedAmount,
                   (SELECT COUNT(*) FROM phm.SaleLine l WHERE l.BillId = b.BillId) AS lines
              FROM bill.Bill b JOIN phm.SaleInfo si ON si.BillId = b.BillId JOIN pat.Patient p ON p.PatientId = b.PatientId
             WHERE b.FacilityId = @facilityId AND si.StoreId = @storeId AND b.BillDate >= @f0 AND b.BillDate < @t1
               AND (@q IS NULL OR b.BillNo LIKE '%' + @q + '%' OR p.Uhid LIKE '%' + @q + '%' OR p.Mobile = @q OR CONCAT(p.FirstName, ' ', p.LastName) LIKE '%' + @q + '%')
             ORDER BY b.BillId DESC",
            new { facilityId, storeId, f0 = UtcStartOf(f), t1 = UtcStartOf(t.AddDays(1)), q = Clean(q, 60) });
    }

    public async Task<object> SaleAsync(long billId, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var head = await c.QuerySingleOrDefaultAsync(@"SELECT b.BillId AS id, b.BillNo AS billNo, b.BillDate AS billDate, b.BillType AS billType, b.Status AS status,
                   b.GrossAmount AS grossAmount, b.DiscountAmount AS discountAmount, b.RoundOff AS roundOff, b.NetAmount AS netAmount, b.PaidAmount AS paidAmount, b.CreditAmount AS creditAmount,
                   py.Name AS payerName, l.LetterNo AS letterNo, b.CreatedBy AS createdBy, p.Uhid AS uhid, TRIM(CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName)) AS patientName,
                   p.GenderCode AS gender, p.DateOfBirth AS dob, p.Mobile AS mobile, si.StoreId AS storeId, s.Name AS storeName, si.EncounterId AS encounterId,
                   COALESCE('Dr ' + d.FullName, si.PrescriberName) AS prescriber, si.PrescriberRegNo AS prescriberRegNo, si.RxRef AS rxRef,
                   ISNULL((SELECT SUM(r.Amount) FROM bill.Refund r WHERE r.BillId = b.BillId AND r.Status NOT IN ('REJECTED', 'WITHDRAWN')), 0) AS refundedAmount
              FROM bill.Bill b JOIN phm.SaleInfo si ON si.BillId = b.BillId JOIN pat.Patient p ON p.PatientId = b.PatientId JOIN scm.Store s ON s.StoreId = si.StoreId
              LEFT JOIN core.Payer py ON py.PayerId = b.PayerId LEFT JOIN pat.PatientLetter l ON l.LetterId = b.LetterId
              LEFT JOIN emr.Encounter e ON e.EncounterId = si.EncounterId LEFT JOIN opd.Doctor d ON d.DoctorId = e.DoctorId
             WHERE b.BillId = @billId AND b.FacilityId = @facilityId", new { billId, facilityId }) ?? throw new NotFound("Pharmacy sale not found");
        var lines = await c.QueryAsync(@"SELECT l.SaleLineId AS id, l.[LineNo] AS [lineNo], l.ItemId AS itemId, l.ItemName AS itemName, NULLIF(bt.BatchNo, '') AS batchNo, bt.ExpiryDate AS expiry,
                   l.Qty AS qty, l.ReturnedQty AS returnedQty, l.UnitMrp AS mrp, l.UnitRate AS rate, l.DiscountPercent AS discountPercent, l.GstPercent AS gstPercent,
                   l.Amount AS amount, l.ScheduleCode AS schedule
              FROM phm.SaleLine l JOIN scm.StockBatch bt ON bt.BatchId = l.BatchId WHERE l.BillId = @billId ORDER BY l.[LineNo]", new { billId });
        var payments = await c.QueryAsync<PaymentDto>(@"SELECT PaymentId AS Id, ReceiptNo, Mode, Amount, Reference, CardType, BankName, TerminalId, ReceivedAt, ReceivedBy, Status
              FROM bill.Payment WHERE BillId = @billId ORDER BY PaymentId", new { billId });
        var returns = await c.QueryAsync(@"SELECT r.ReturnNo AS returnNo, r.Amount AS amount, r.Reason AS reason, r.At AS at, r.DoneBy AS doneBy, f.Status AS refundStatus
              FROM phm.SaleReturn r LEFT JOIN bill.Refund f ON f.RefundId = r.RefundId WHERE r.BillId = @billId ORDER BY r.ReturnId", new { billId });
        return new { head, lines, payments, returns };
    }

    public sealed record SaleReturnLineIn(long SaleLineId, int Qty);
    public sealed record SaleReturnIn(List<SaleReturnLineIn>? Lines, string? Reason);

    /// <summary>Medicines brought back: stock back to the batch, and a refund for approval of what the patient paid for them.</summary>
    public async Task<object> ReturnSaleAsync(long billId, SaleReturnIn b, int facilityId, string username, bool allStores)
    {
        var reason = Clean(b.Reason, 200);
        if (reason is null || reason.Length < 3) throw Invalid("reason", "Give the reason for the return");
        var want = (b.Lines ?? new()).Where(x => x.Qty > 0).ToList();
        if (want.Count == 0) throw Invalid("lines", "Enter the quantity coming back");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var bill = await c.QuerySingleOrDefaultAsync<(string BillNo, string Status, long PatientId, int StoreId, decimal Net, decimal Paid, decimal Credit, DateTime BillDate)>(@"
            SELECT b.BillNo, b.Status, b.PatientId, si.StoreId, b.NetAmount, b.PaidAmount, b.CreditAmount, b.BillDate FROM bill.Bill b WITH (UPDLOCK)
              JOIN phm.SaleInfo si ON si.BillId = b.BillId WHERE b.BillId = @billId AND b.FacilityId = @facilityId", new { billId, facilityId }, tx);
        if (bill.BillNo is null) throw new NotFound("Pharmacy sale not found");
        await CheckStore(c, tx, bill.StoreId, facilityId, username, allStores);
        if (bill.Status != "FINAL") throw new OpdConflict("This bill is cancelled.");
        var fy = FinancialYear;
        var returnNo = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "PHSRETURN");
        var returnId = await c.ExecuteScalarAsync<long>(@"INSERT phm.SaleReturn (FacilityId, ReturnNo, BillId, Amount, Reason, DoneBy) OUTPUT INSERTED.ReturnId
            VALUES (@facilityId, @returnNo, @billId, 0, @reason, @username)", new { facilityId, returnNo, billId, reason, username }, tx);
        decimal value = 0;
        foreach (var w in want)
        {
            var l = await c.QuerySingleOrDefaultAsync<(long BillId, string ItemName, long BatchId, int Qty, int Returned, decimal Amount)>(
                "SELECT BillId, ItemName, BatchId, Qty, ReturnedQty, Amount FROM phm.SaleLine WITH (UPDLOCK) WHERE SaleLineId = @SaleLineId", new { w.SaleLineId }, tx);
            if (l.BillId != billId) throw Invalid("lines", "A line is not on this bill. Reload the screen.");
            if (w.Qty > l.Qty - l.Returned) throw Invalid("lines", $"{l.ItemName}: only {l.Qty - l.Returned} can come back");
            var amt = w.Qty == l.Qty - l.Returned ? l.Amount - R2(l.Amount * l.Returned / l.Qty) : R2(l.Amount * w.Qty / l.Qty);
            await Hmis.Api.Scm.ScmService.StockBack(c, tx, facilityId, l.BatchId, w.Qty, "SALE_RETURN", "OPSALERET", returnId, returnNo, username);
            await c.ExecuteAsync("UPDATE phm.SaleLine SET ReturnedQty = ReturnedQty + @Qty WHERE SaleLineId = @SaleLineId", new { w.Qty, w.SaleLineId }, tx);
            await c.ExecuteAsync("INSERT phm.SaleReturnLine (ReturnId, SaleLineId, Qty, Amount) VALUES (@returnId, @SaleLineId, @Qty, @amt)", new { returnId, w.SaleLineId, w.Qty, amt }, tx);
            value += amt;
        }
        // The patient gets back their share of what came back, never more than they paid less refunds already raised.
        var refunded = await c.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(Amount), 0) FROM bill.Refund WHERE BillId = @billId AND Status NOT IN ('REJECTED', 'WITHDRAWN')", new { billId }, tx);
        var share = bill.Net > 0 ? bill.Paid / bill.Net : 0;
        var give = Math.Min(Math.Round(value * share, 0, MidpointRounding.AwayFromZero), bill.Paid - refunded);
        long? refundId = null;
        if (give > 0)
        {
            var (limit, _, _) = await FrontMoneyService.TierAsync(c, tx, facilityId, give);
            refundId = await c.ExecuteScalarAsync<long>(@"INSERT bill.Refund (FacilityId, PatientId, Source, BillId, Amount, Reason, RuleLimit, RequestedBy) OUTPUT INSERTED.RefundId
                VALUES (@facilityId, @pid, 'BILL', @billId, @give, @why, @limit, @username)",
                new { facilityId, pid = bill.PatientId, billId, give, why = $"Medicines returned ({returnNo}) from pharmacy bill {bill.BillNo}: {reason}", limit, username }, tx);
        }
        await c.ExecuteAsync("UPDATE phm.SaleReturn SET Amount = @value, RefundId = @refundId WHERE ReturnId = @returnId", new { value, refundId, returnId }, tx);
        await Audit(c, tx, "phm.SaleReturn", returnNo, "C", null, new { bill.BillNo, value, refund = give, lines = want }, username);
        await tx.CommitAsync();
        return new { returnNo, amount = value, refundAmount = give, refundId, sale = await SaleAsync(billId, facilityId) };
    }

    /// <summary>Schedule H1 and X sales register (Drugs and Cosmetics Rules): date, bill, patient, prescriber, medicine, batch, quantity.</summary>
    public async Task<IEnumerable<dynamic>> H1RegisterAsync(int storeId, DateOnly? from, DateOnly? to, int facilityId, string username, bool allStores)
    {
        await using var c = await _db.OpenAsync();
        await CheckStore(c, null, storeId, facilityId, username, allStores);
        var f = from ?? Today.AddDays(-30); var t = to ?? Today;
        return await c.QueryAsync(@"SELECT b.BillDate AS billDate, b.BillNo AS billNo, p.Uhid AS uhid, TRIM(CONCAT(p.FirstName, ' ' + p.MiddleName, ' ' + p.LastName)) AS patientName,
                   COALESCE('Dr ' + d.FullName, si.PrescriberName) AS prescriber, COALESCE(d.RegistrationNo, si.PrescriberRegNo) AS regNo,
                   l.ItemName AS itemName, l.ScheduleCode AS schedule, NULLIF(bt.BatchNo, '') AS batchNo, l.Qty AS qty, l.ReturnedQty AS returnedQty
              FROM phm.SaleLine l JOIN bill.Bill b ON b.BillId = l.BillId JOIN phm.SaleInfo si ON si.BillId = b.BillId JOIN pat.Patient p ON p.PatientId = b.PatientId
              JOIN scm.StockBatch bt ON bt.BatchId = l.BatchId
              LEFT JOIN emr.Encounter e ON e.EncounterId = si.EncounterId LEFT JOIN opd.Doctor d ON d.DoctorId = e.DoctorId
             WHERE b.FacilityId = @facilityId AND si.StoreId = @storeId AND l.ScheduleCode IN ('H1', 'X') AND b.BillDate >= @f0 AND b.BillDate < @t1
             ORDER BY b.BillDate, l.SaleLineId", new { facilityId, storeId, f0 = UtcStartOf(f), t1 = UtcStartOf(t.AddDays(1)) });
    }
}
