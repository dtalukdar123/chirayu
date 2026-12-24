using System.Data;
using System.Text.Json;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Billing;

/// <summary>
/// IP billing (change 049): the running account of an admitted patient, charges that post themselves,
/// packages, the final bill (deposits set off, payer share, refund or due) and discharge.
///
/// Charges that post themselves, kept up to date each time the account is opened and every hour:
///   bed type charges (bed, nursing, RMO ...) by midnight census: one day for each midnight in hospital,
///   a same-day discharge is one day, and the bed held at midnight decides the rate. While the patient is in,
///   today is counted too; the final bill takes it off again (the day of discharge is not charged).
///   'Once' charges of a bed type (admission charges) are posted once.
///   The treating consultant's visit once a day (service IPVISIT), unless switched off for the admission.
///   Investigations and procedures ordered on the ward (nur.Order), until the order is cancelled.
/// A charge a user cancels is not posted again. Prices follow the in-patient price rule (change 025) for the
/// ward class of the bed on the day, under the admission's tariff (the payer's tariff unless the biller chose one).
/// </summary>
public sealed partial class IpBillingService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] PayModes = { "CASH", "CARD", "UPI", "CHEQUE", "NEFT" };
    private const string System = "system";
    private readonly Db _db;
    private readonly int _off;

    public IpBillingService(Db db, IConfiguration cfg)
    {
        _db = db;
        _off = cfg.GetValue("Hospital:UtcOffsetMinutes", 330);
    }

    private DateTime LocalNow => DateTime.UtcNow.AddMinutes(_off);
    private DateOnly Today => DateOnly.FromDateTime(LocalNow);
    private DateOnly Local(DateTime utc) => DateOnly.FromDateTime(utc.AddMinutes(_off));
    private DateTime UtcStartOf(DateOnly d) => d.ToDateTime(TimeOnly.MinValue).AddMinutes(-_off);
    private string FinancialYear { get { var n = LocalNow; var s = n.Month >= 4 ? n.Year : n.Year - 1; return $"{s % 100:D2}-{(s + 1) % 100:D2}"; } }

    private static decimal R2(decimal x) => Math.Round(x, 2, MidpointRounding.AwayFromZero);
    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static ValidationFailed Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = new[] { message } });

    private static Task Audit(SqlConnection c, IDbTransaction? tx, string entity, string key, string action, object? oldValues, object? newValues, string by) =>
        c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, OldValues, NewValues, ChangedBy) VALUES (@entity, @key, @action, @oldJson, @newJson, @by)",
            new
            {
                entity, key, action, by,
                oldJson = oldValues is null ? null : JsonSerializer.Serialize(oldValues, Json),
                newJson = newValues is null ? null : JsonSerializer.Serialize(newValues, Json)
            }, tx);

    private static async Task<int> NextNumber(SqlConnection c, IDbTransaction tx, int facilityId, string kind, string period)
    {
        var p = new DynamicParameters();
        p.Add("@FacilityId", facilityId);
        p.Add("@Kind", kind);
        p.Add("@Period", period);
        p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
        await c.ExecuteAsync("bill.usp_NextNumber", p, tx, commandType: CommandType.StoredProcedure);
        return p.Get<int>("@Number");
    }

    /// <summary>One writer per account at a time (posting, adding, billing).</summary>
    private static async Task Lock(SqlConnection c, IDbTransaction tx, long admissionId)
    {
        var r = await c.ExecuteScalarAsync<int>("DECLARE @r int; EXEC @r = sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000; SELECT @r;",
            new { res = "hmis-ipbill-" + admissionId }, tx);
        if (r < 0) throw new OpdConflict("Someone else is working on this account. Try again in a moment.");
    }

    // ================================================================== rows

    private sealed class AdmRow
    {
        public long Id { get; set; }
        public string IpNo { get; set; } = "";
        public int FacilityId { get; set; }
        public long PatientId { get; set; }
        public DateTime AdmittedAt { get; set; }
        public DateTime? DischargedAt { get; set; }
        public string Status { get; set; } = "";
        public int DoctorId { get; set; }
        public string? DoctorName { get; set; }
        public string PayerType { get; set; } = "CASH";
        public string? PayerTypeCode { get; set; }
        public int? PayerId { get; set; }
        public string? SchemeCode { get; set; }
        public string? PolicyNumber { get; set; }
        public int? TariffId { get; set; }
        public bool TariffChosen { get; set; }
        public bool AutoVisit { get; set; }
        public long? FinalBillId { get; set; }
        public string? EntitledClassCode { get; set; }
    }

    /// <summary>WARD_CLASS sort orders up to here are room classes (general … suite); above are clinical units, never an upgrade.</summary>
    private const int RoomClassMaxRank = 50;

    private sealed class StayRow
    {
        public int BedId { get; set; }
        public string BedCode { get; set; } = "";
        public string? WardName { get; set; }
        public int BedTypeId { get; set; }
        public string? BedTypeName { get; set; }
        public string? WardClassCode { get; set; }
        public string? WardClassName { get; set; }
        public DateTime FromAt { get; set; }
        public DateTime? ToAt { get; set; }
        public string Reason { get; set; } = "";
    }

    private sealed class PriceRow
    {
        public int ServiceId { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string GroupCode { get; set; } = "";
        public decimal GstPercent { get; set; }
        public decimal BasePrice { get; set; }
        public decimal Price { get; set; }
        public bool Active { get; set; }
        public bool IsSystem { get; set; }
        public bool AllowPriceEdit { get; set; }
        public string DoctorRequirement { get; set; } = "NONE";
    }

    private sealed record Want(string Key, string Source, DateOnly Date, int ServiceId, int Qty, int? DoctorId, int? BedId, string? WardClass, string? Remarks, decimal DiscPct = 0);

    private static Task<AdmRow?> LoadAdm(SqlConnection c, IDbTransaction? tx, long id, int? facilityId, bool forUpdate = false) =>
        c.QuerySingleOrDefaultAsync<AdmRow>($@"
            SELECT a.AdmissionId AS Id, a.IpNo, a.FacilityId, a.PatientId, a.AdmittedAt, a.DischargedAt, a.Status, a.DoctorId, d.FullName AS DoctorName,
                   a.PayerType, a.PayerTypeCode, a.PayerId, a.SchemeCode, a.PolicyNumber, a.TariffId, a.TariffChosen, a.AutoVisit, a.EntitledClassCode,
                   (SELECT TOP 1 b.BillId FROM bill.Bill b WHERE b.AdmissionId = a.AdmissionId AND b.BillKind = 'IP' AND b.Status = 'FINAL') AS FinalBillId
              FROM ipd.Admission a {(forUpdate ? "WITH (UPDLOCK)" : "")}
              LEFT JOIN opd.Doctor d ON d.DoctorId = a.DoctorId
             WHERE a.AdmissionId = @id AND (@facilityId IS NULL OR a.FacilityId = @facilityId)", new { id, facilityId }, tx);

    private static async Task<List<StayRow>> Stays(SqlConnection c, IDbTransaction? tx, long id) =>
        (await c.QueryAsync<StayRow>(@"
            SELECT ab.BedId, bd.Code AS BedCode, w.Name AS WardName, bd.BedTypeId, bt.Name AS BedTypeName, bt.WardClassCode, wc.Name AS WardClassName, ab.FromAt, ab.ToAt, ab.Reason
              FROM ipd.AdmissionBed ab
              JOIN ipd.Bed bd ON bd.BedId = ab.BedId
              LEFT JOIN ipd.Room r ON r.RoomId = bd.RoomId
              LEFT JOIN ipd.Ward w ON w.WardId = r.WardId
              LEFT JOIN ipd.BedType bt ON bt.BedTypeId = bd.BedTypeId
              LEFT JOIN core.LookupValue wc ON wc.TypeCode = 'WARD_CLASS' AND wc.Code = bt.WardClassCode
             WHERE ab.AdmissionId = @id ORDER BY ab.FromAt, ab.AdmissionBedId", new { id }, tx)).ToList();

    /// <summary>The bed held at a moment (the last one taken before it, if the moment falls between two).</summary>
    private static StayRow? StayAt(List<StayRow> stays, DateTime utc) =>
        stays.LastOrDefault(s => s.FromAt <= utc && (s.ToAt is null || s.ToAt > utc)) ?? stays.LastOrDefault(s => s.FromAt <= utc) ?? stays.FirstOrDefault();

    /// <summary>Prices of services for a ward class under a tariff: the in-patient price rule (change 025).</summary>
    private static async Task<Dictionary<int, PriceRow>> Prices(SqlConnection c, IDbTransaction? tx, IEnumerable<int> serviceIds, string? wardClass, int? tariffId)
    {
        var ids = serviceIds.Distinct().ToArray();
        if (ids.Length == 0) return new();
        return (await c.QueryAsync<PriceRow>(@"
            SELECT s.ServiceId, s.Code, s.Name, s.GroupCode, s.GstPercent, s.IsActive AS Active, s.IsSystem, s.AllowPriceEdit, s.DoctorRequirement,
                   COALESCE(r.Price, s.Price) AS BasePrice,
                   COALESCE(tr.Price, ti.Price, ROUND(COALESCE(r.Price, s.Price) * (100 - ISNULL(tf.DefaultDiscountPercent, 0)) / 100, 2)) AS Price
              FROM bill.Service s
              LEFT JOIN bill.ServiceRate r ON r.ServiceId = s.ServiceId AND r.WardClassCode = @wardClass
              LEFT JOIN bill.Tariff tf ON tf.TariffId = @tariffId
              LEFT JOIN bill.TariffItem ti ON ti.TariffId = @tariffId AND ti.ServiceId = s.ServiceId
              LEFT JOIN bill.TariffItemRate tr ON tr.TariffId = @tariffId AND tr.ServiceId = s.ServiceId AND tr.WardClassCode = @wardClass
             WHERE s.ServiceId IN @ids", new { ids, wardClass, tariffId }, tx)).ToDictionary(x => x.ServiceId);
    }

    /// <summary>The payer's tariff in force today (unless the biller chose one for this admission). Saved on the admission.</summary>
    private async Task<int?> TariffFor(SqlConnection c, IDbTransaction tx, AdmRow a)
    {
        if (a.TariffChosen) return a.TariffId;
        int? t = null;
        if (a.PayerId is not null || a.SchemeCode is not null)
            t = await c.ExecuteScalarAsync<int?>(@"SELECT TOP 1 TariffId FROM bill.Tariff
                 WHERE FacilityId = @f AND IsActive = 1 AND (ValidFrom IS NULL OR ValidFrom <= @today) AND (ValidTo IS NULL OR ValidTo >= @today)
                   AND ((@payerId IS NOT NULL AND PayerId = @payerId) OR (@scheme IS NOT NULL AND SchemeCode = @scheme))
                 ORDER BY TariffId", new { f = a.FacilityId, today = Today.ToDateTime(TimeOnly.MinValue), payerId = a.PayerId, scheme = a.SchemeCode }, tx);
        if (t != a.TariffId)
        {
            await c.ExecuteAsync("UPDATE ipd.Admission SET TariffId = @t WHERE AdmissionId = @id", new { t, id = a.Id }, tx);
            a.TariffId = t;
        }
        return t;
    }

    /// <summary>The days charged by midnight census: admission day up to the day before discharge (a same-day stay is one day);
    /// while the patient is still in, up to today.</summary>
    private (DateOnly First, DateOnly Last) ChargeDays(AdmRow a, bool finalising)
    {
        var first = Local(a.AdmittedAt);
        var end = a.DischargedAt is { } d ? Local(d) : Today;
        if (!finalising && a.DischargedAt is null) return (first, end < first ? first : end);
        return (first, end > first ? end.AddDays(-1) : first);
    }

    // ================================================================== posting the charges that post themselves

    /// <summary>Brings the automatic charges up to date. Returns how many were added and taken off.</summary>
    private async Task<(int Added, int Removed)> PostAuto(SqlConnection c, IDbTransaction tx, AdmRow a, bool finalising)
    {
        if (a.Status == "CANCELLED" || a.FinalBillId is not null) return (0, 0);
        var stays = await Stays(c, tx, a.Id);
        if (stays.Count == 0) return (0, 0);
        var tariffId = await TariffFor(c, tx, a);
        var endUtc = a.DischargedAt ?? DateTime.UtcNow;
        var (first, last) = ChargeDays(a, finalising);

        var typeIds = stays.Select(s => s.BedTypeId).Distinct().ToArray();
        var bedCharges = (await c.QueryAsync<(int BedTypeId, int ServiceId, string ChargeWhen)>(
            "SELECT BedTypeId, ServiceId, ChargeWhen FROM ipd.BedTypeCharge WHERE BedTypeId IN @typeIds ORDER BY SortOrder", new { typeIds }, tx)).ToList();
        var visitSvc = a.AutoVisit
            ? await c.ExecuteScalarAsync<int?>("SELECT ServiceId FROM bill.Service WHERE FacilityId = @f AND Code = 'IPVISIT' AND IsActive = 1", new { f = a.FacilityId }, tx)
            : null;

        var want = new List<Want>();
        for (var d = first; d <= last; d = d.AddDays(1))
        {
            var midnight = UtcStartOf(d.AddDays(1));
            var probe = (midnight < endUtc ? midnight : endUtc).AddSeconds(-1);
            if (probe < a.AdmittedAt) probe = a.AdmittedAt;
            var s = StayAt(stays, probe)!;
            foreach (var ch in bedCharges.Where(x => x.BedTypeId == s.BedTypeId))
            {
                if (ch.ChargeWhen == "DAILY") want.Add(new($"BED|{d:yyyyMMdd}|{ch.ServiceId}|{s.BedTypeId}", "BED", d, ch.ServiceId, 1, null, s.BedId, s.WardClassCode, null));
                else if (!want.Any(w => w.Key == $"ONCE|{ch.ServiceId}")) want.Add(new($"ONCE|{ch.ServiceId}", "BED", d, ch.ServiceId, 1, null, s.BedId, s.WardClassCode, null));
            }
            if (visitSvc is { } vs) want.Add(new($"VISIT|{d:yyyyMMdd}", "VISIT", d, vs, 1, a.DoctorId, s.BedId, s.WardClassCode, null));
        }
        // ward orders (investigations and procedures), until cancelled
        var orders = await c.QueryAsync<(long OrderId, int ServiceId, short Qty, int? DoctorId, DateTime OrderedAt, string? Remarks, decimal DiscountPercent)>(
            "SELECT OrderId, ServiceId, Qty, DoctorId, OrderedAt, Remarks, DiscountPercent FROM nur.[Order] WHERE AdmissionId = @id AND Status <> 'CANCELLED'", new { id = a.Id }, tx);
        foreach (var o in orders)
        {
            var s = StayAt(stays, o.OrderedAt)!;
            want.Add(new($"ORDER|{o.OrderId}", "ORDER", Local(o.OrderedAt), o.ServiceId, o.Qty, o.DoctorId, s.BedId, s.WardClassCode, "Ward order", o.DiscountPercent));
        }

        var have = (await c.QueryAsync<(long Id, string AutoKey, string Status, string? CancelledBy, long? BillId)>(
            "SELECT IpChargeId, AutoKey, Status, CancelledBy, BillId FROM bill.IpCharge WHERE AdmissionId = @id AND AutoKey IS NOT NULL", new { id = a.Id }, tx)).ToList();
        var blocked = have.Where(h => h.Status == "ACTIVE" || (h.CancelledBy ?? System) != System).Select(h => h.AutoKey).ToHashSet();
        var wanted = want.Select(w => w.Key).ToHashSet();

        var removed = 0;
        var gone = have.Where(h => h.Status == "ACTIVE" && h.BillId is null && !wanted.Contains(h.AutoKey)).Select(h => h.Id).ToArray();
        if (gone.Length > 0)
            removed = await c.ExecuteAsync(@"UPDATE bill.IpCharge SET Status = 'CANCELLED', CancelReason = 'Recalculated: bed, dates or order changed', CancelledAt = sysutcdatetime(), CancelledBy = @sys
                  WHERE IpChargeId IN @gone AND Status = 'ACTIVE' AND BillId IS NULL", new { gone, sys = System }, tx);

        var add = want.Where(w => !blocked.Contains(w.Key)).ToList();
        foreach (var grp in add.GroupBy(w => w.WardClass))
        {
            var prices = await Prices(c, tx, grp.Select(w => w.ServiceId), grp.Key, tariffId);
            foreach (var w in grp)
            {
                if (!prices.TryGetValue(w.ServiceId, out var p)) continue;
                var full = R2(p.Price * w.Qty);
                var off = R2(full * w.DiscPct / 100);
                await c.ExecuteAsync(@"INSERT bill.IpCharge (AdmissionId, ChargeDate, ServiceId, ServiceCode, ServiceName, GroupCode, DoctorId, BedId, WardClassCode, Qty, UnitPrice, BasePrice, GrossAmount, TaxPercent, Source, AutoKey, Remarks, CreatedBy,
                        DiscountPercent, DiscountAmount)
                    VALUES (@id, @date, @svc, @code, @name, @grp, @doc, @bed, @wc, @qty, @price, @base, @gross, @tax, @src, @key, @remarks, @sys, @pct, @off)",
                    new
                    {
                        id = a.Id, date = w.Date.ToDateTime(TimeOnly.MinValue), svc = p.ServiceId, code = p.Code, name = p.Name, grp = p.GroupCode, doc = w.DoctorId, bed = w.BedId, wc = w.WardClass,
                        qty = w.Qty, price = p.Price, @base = p.BasePrice, gross = full - off, tax = p.GstPercent, src = w.Source, key = w.Key, remarks = w.Remarks, sys = System, pct = w.DiscPct, off
                    }, tx);
            }
        }
        return (add.Count, removed);
    }

    /// <summary>Hourly: brings every open account of every unit up to date.</summary>
    public async Task<int> PostAllAsync(CancellationToken stop = default)
    {
        await using var c = await _db.OpenAsync(stop);
        var ids = (await c.QueryAsync<long>(@"SELECT a.AdmissionId FROM ipd.Admission a WHERE a.Status = 'ADMITTED'
              AND NOT EXISTS (SELECT 1 FROM bill.Bill b WHERE b.AdmissionId = a.AdmissionId AND b.BillKind = 'IP' AND b.Status = 'FINAL')")).ToList();
        var n = 0;
        foreach (var id in ids)
        {
            if (stop.IsCancellationRequested) break;
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync(stop);
            try
            {
                await Lock(c, tx, id);
                var a = await LoadAdm(c, tx, id, null, forUpdate: true);
                if (a is not null) { var (add, _) = await PostAuto(c, tx, a, false); n += add; }
                await tx.CommitAsync(stop);
            }
            catch { await tx.RollbackAsync(CancellationToken.None); throw; }
        }
        return n;
    }

    // ================================================================== reading the account

    /// <summary>Cash, credit or free, for an in-patient bill. Like OPD, but a company's "OPD only" credit or "OPD as cash" do not apply.</summary>
    private async Task<(string Type, string? Payer, decimal Copay, string? Note)> Terms(SqlConnection c, IDbTransaction? tx, AdmRow a)
    {
        var code = a.PayerTypeCode ?? a.PayerType;
        if (code == "FREE" || a.PayerType == "FREE")
            return ("FREE", await c.ExecuteScalarAsync<string?>("SELECT Name FROM core.PayerType WHERE Code = @code", new { code }, tx) ?? "Free care", 0, null);
        if (a.PayerType == "GOV" && a.SchemeCode is not null)
            return ("CREDIT", await c.ExecuteScalarAsync<string?>("SELECT Name FROM core.LookupValue WHERE TypeCode = 'GOV_SCHEME' AND Code = @s", new { s = a.SchemeCode }, tx) ?? a.SchemeCode, 0, null);
        if (a.PayerType is "CORP" or "INS" && a.PayerId is { } pid)
        {
            var r = await c.QuerySingleOrDefaultAsync<(string Name, bool Active, string BillingType, string CreditScope, decimal CopayPercent, DateTime? MouEnd)>(
                "SELECT Name, IsActive, BillingType, CreditScope, CopayPercent, CAST(MouEnd AS datetime2) FROM core.Payer WHERE PayerId = @pid", new { pid }, tx);
            if (r.Name is null) return ("CASH", null, 0, "The patient's company or insurer no longer exists, so this is a cash bill.");
            if (!r.Active) return ("CASH", r.Name, 0, $"{r.Name} is inactive, so this is a cash bill.");
            if (r.MouEnd is { } end && DateOnly.FromDateTime(end) < Today) return ("CASH", r.Name, 0, $"The MOU with {r.Name} ended on {end:dd-MM-yyyy}, so this is a cash bill.");
            if (r.CreditScope == "OPD") return ("CASH", r.Name, 0, $"{r.Name} gives credit for OPD only, so the IP bill is cash.");
            return r.BillingType == "FREE" ? ("FREE", r.Name, 0, null) : ("CREDIT", r.Name, r.CopayPercent, r.CopayPercent > 0 ? $"Co-payment {r.CopayPercent:0.##}% by the patient" : null);
        }
        return ("CASH", null, 0, null);
    }

    private const string ChargeSql = @"
        SELECT ch.IpChargeId AS Id, ch.ChargeDate, ch.ServiceId, ch.ServiceCode, ch.ServiceName, ch.GroupCode, g.Name AS GroupName, ch.DoctorId, d.FullName AS DoctorName,
               ch.BedId, bd.Code AS BedCode, ch.WardClassCode, ch.Qty, ch.UnitPrice, ch.BasePrice, ch.GrossAmount, ch.TaxPercent, ch.Source, ch.AutoKey, ch.Remarks,
               ch.Status, ch.CancelReason, ch.CancelledBy, ch.CancelledAt, ch.BillId, ch.CreatedAt, ch.CreatedBy, ch.ItemId, ch.DiscountPercent, ch.DiscountAmount
          FROM bill.IpCharge ch
          LEFT JOIN core.LookupValue g ON g.TypeCode = 'SERVICE_GROUP' AND g.Code = ch.GroupCode
          LEFT JOIN opd.Doctor d ON d.DoctorId = ch.DoctorId
          LEFT JOIN ipd.Bed bd ON bd.BedId = ch.BedId";

    private const string BillSql = @"SELECT BillId AS Id, BillNo, BillDate, Status, BillType, GrossAmount, DiscountAmount, TaxAmount, RoundOff, NetAmount, CreditAmount, FreeAmount,
            DepositAdjusted, PaidAmount, RefundAmount, DueAmount, DiscountReason, Remarks, ClaimNo, CreatedBy, CancelReason, UpgradeAmount FROM bill.Bill";

    /// <summary>
    /// For company, insurance and scheme patients with a covered ward class: each charge taken at a higher room class,
    /// with what it would have cost at the covered class. The difference is the patient's to pay.
    /// </summary>
    private static async Task<Dictionary<long, decimal>> EntitledGross(SqlConnection c, IDbTransaction? tx, AdmRow a, string billType, IEnumerable<IpChargeDto> charges)
    {
        var result = new Dictionary<long, decimal>();
        if (billType == "CASH" || a.EntitledClassCode is null) return result;
        var ranks = (await c.QueryAsync<(string Code, int Rank)>("SELECT Code, SortOrder FROM core.LookupValue WHERE TypeCode = 'WARD_CLASS'", null, tx))
            .ToDictionary(x => x.Code, x => x.Rank, StringComparer.OrdinalIgnoreCase);
        if (!ranks.TryGetValue(a.EntitledClassCode, out var cover) || cover > RoomClassMaxRank) return result;
        var up = charges.Where(x => x.Status == "ACTIVE" && x.CoveredBy is null && x.WardClassCode is { } wc
                                    && ranks.TryGetValue(wc, out var r) && r <= RoomClassMaxRank && r > cover).ToList();
        if (up.Count == 0) return result;
        var prices = await Prices(c, tx, up.Select(x => x.ServiceId), a.EntitledClassCode, a.TariffId);
        foreach (var x in up)
            if (prices.TryGetValue(x.ServiceId, out var pr)) result[x.Id] = Math.Min(x.GrossAmount, R2(pr.Price * x.Qty));
        return result;
    }

    private const string OpBillSql = @"
        SELECT b.BillId AS Id, b.BillNo, b.BillDate, b.Status, b.NetAmount, b.PaidAmount, b.CreditAmount, b.DueAmount, b.CancelReason,
               CAST(CASE WHEN b.MovedToAdmissionId = @id THEN 1 ELSE 0 END AS bit) AS Moved,
               (SELECT COUNT(*) FROM bill.BillLine l WHERE l.BillId = b.BillId) AS LineCount,
               (SELECT STRING_AGG(CAST(l.ServiceName AS nvarchar(max)), ', ') FROM bill.BillLine l WHERE l.BillId = b.BillId) AS Services
          FROM bill.Bill b
         WHERE b.PatientId = @pid AND b.FacilityId = @fac AND b.BillKind = 'OP'
           AND (b.MovedToAdmissionId = @id OR (b.BillDate >= @from AND (@to IS NULL OR b.BillDate <= @to)))
         ORDER BY b.BillId";

    private static async Task<List<IpPackageDto>> Packages(SqlConnection c, IDbTransaction? tx, long id)
    {
        var list = (await c.QueryAsync<IpPackageDto>(@"
            SELECT ap.AdmissionPackageId AS Id, ap.PackageId, s.Name, s.Code, ap.FromDate, ap.ToDate, pk.Days, ap.IpChargeId, ISNULL(ch.GrossAmount, 0) AS Amount,
                   ap.Status, ap.CancelReason, pk.Notes, ap.CreatedBy
              FROM ipd.AdmissionPackage ap
              JOIN bill.Package pk ON pk.PackageId = ap.PackageId
              JOIN bill.Service s ON s.ServiceId = pk.ServiceId
              LEFT JOIN bill.IpCharge ch ON ch.IpChargeId = ap.IpChargeId
             WHERE ap.AdmissionId = @id ORDER BY ap.AdmissionPackageId", new { id }, tx)).ToList();
        if (list.Count == 0) return list;
        var rules = (await c.QueryAsync<(int PackageId, int? ServiceId, string? ServiceName, string? GroupCode, string? GroupName)>(@"
            SELECT r.PackageId, r.ServiceId, s.Name, r.GroupCode, g.Name FROM bill.PackageRule r
              LEFT JOIN bill.Service s ON s.ServiceId = r.ServiceId
              LEFT JOIN core.LookupValue g ON g.TypeCode = 'SERVICE_GROUP' AND g.Code = r.GroupCode
             WHERE r.PackageId IN @ids", new { ids = list.Select(x => x.PackageId).Distinct().ToArray() }, tx)).ToLookup(r => r.PackageId);
        foreach (var p in list)
            p.Rules = rules[p.PackageId].Select(r => new PackageRuleDto { ServiceId = r.ServiceId, ServiceName = r.ServiceName, GroupCode = r.GroupCode, GroupName = r.GroupName }).ToList();
        return list;
    }

    /// <summary>Marks the charges an active package of the admission covers (the package line itself is never covered).</summary>
    private static void Cover(List<IpChargeDto> charges, List<IpPackageDto> packages)
    {
        var active = packages.Where(p => p.Status == "ACTIVE").ToList();
        foreach (var ch in charges.Where(x => x.Status == "ACTIVE" && x.Source != "PACKAGE"))
        {
            var p = active.FirstOrDefault(p => ch.ChargeDate >= p.FromDate && ch.ChargeDate <= p.ToDate
                                               && p.Rules.Any(r => r.ServiceId == ch.ServiceId || (r.GroupCode is not null && r.GroupCode == ch.GroupCode)));
            if (p is not null) { ch.CoveredBy = p.Id; ch.CoveredByName = p.Name; }
        }
    }

    private async Task<decimal> DiscountLimit(SqlConnection c, IDbTransaction? tx, string username) =>
        await c.ExecuteScalarAsync<decimal?>(@"SELECT MAX(dl.MaxPercent) FROM sec.AppUser u
              JOIN sec.UserRole ur ON ur.UserId = u.UserId JOIN bill.DiscountLimit dl ON dl.RoleId = ur.RoleId WHERE u.Username = @username", new { username }, tx) ?? 0m;

    private async Task<IpAccountDto> Build(SqlConnection c, IDbTransaction? tx, AdmRow a, string by)
    {
        var (type, payer, copay, note) = await Terms(c, tx, a);
        var acc = new IpAccountDto
        {
            AdmissionId = a.Id, IpNo = a.IpNo, Status = a.Status, AdmittedAt = a.AdmittedAt, DischargedAt = a.DischargedAt,
            TariffId = a.TariffId, TariffChosen = a.TariffChosen, AutoVisit = a.AutoVisit, DoctorId = a.DoctorId, DoctorName = a.DoctorName,
            BillType = type, PayerName = payer, CopayPercent = copay, BillTypeNote = note,
            TariffName = a.TariffId is { } t ? await c.ExecuteScalarAsync<string?>("SELECT Name FROM bill.Tariff WHERE TariffId = @t", new { t }, tx) : null,
            DiscountLimitPercent = await DiscountLimit(c, tx, by)
        };
        acc.Stays = (await Stays(c, tx, a.Id)).Select(s => new IpStayDto
        {
            BedId = s.BedId, BedCode = s.BedCode, WardName = s.WardName, BedTypeId = s.BedTypeId, BedTypeName = s.BedTypeName, WardClassCode = s.WardClassCode,
            WardClassName = s.WardClassName, FromAt = s.FromAt, ToAt = s.ToAt, Reason = s.Reason
        }).ToList();
        var (f, l) = ChargeDays(a, a.Status != "ADMITTED" || a.FinalBillId is not null);
        acc.BedDays = l.DayNumber - f.DayNumber + 1;
        acc.Charges = (await c.QueryAsync<IpChargeDto>(ChargeSql + " WHERE ch.AdmissionId = @id ORDER BY ch.ChargeDate, ch.GroupCode, ch.IpChargeId", new { id = a.Id }, tx)).ToList();
        acc.Packages = await Packages(c, tx, a.Id);
        Cover(acc.Charges, acc.Packages);
        var live = acc.Charges.Where(x => x.Status == "ACTIVE").ToList();
        acc.GrossAmount = live.Where(x => x.CoveredBy is null).Sum(x => x.GrossAmount);
        acc.CoveredAmount = live.Where(x => x.CoveredBy is not null).Sum(x => x.GrossAmount);
        acc.TaxAmount = live.Where(x => x.CoveredBy is null).Sum(x => R2(x.GrossAmount * x.TaxPercent / 100));
        acc.EstimatedNet = Math.Round(acc.GrossAmount + acc.TaxAmount, 0, MidpointRounding.AwayFromZero);
        acc.ZeroPriced = live.Count(x => x.UnitPrice == 0 && x.CoveredBy is null);
        acc.Deposits = await c.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(Amount), 0) FROM ipd.Deposit WHERE AdmissionId = @id AND Status = 'OK'", new { id = a.Id }, tx);
        acc.Refunds = (await c.QueryAsync<IpRefundDto>("SELECT RefundId AS Id, BillId, ReceiptNo, Mode, Amount, Reference, PaidAt, PaidBy FROM ipd.Refund WHERE AdmissionId = @id AND Status = 'OK' ORDER BY RefundId",
            new { id = a.Id }, tx)).ToList();
        acc.Refunded = acc.Refunds.Sum(x => x.Amount);
        var bills = (await c.QueryAsync<IpBillSummary>(BillSql + " WHERE AdmissionId = @id AND BillKind = 'IP' ORDER BY BillId DESC", new { id = a.Id }, tx)).ToList();
        acc.Bill = bills.FirstOrDefault(b => b.Status == "FINAL");
        acc.CancelledBills = bills.Where(b => b.Status != "FINAL").ToList();
        acc.DepositBalance = acc.Deposits - acc.Refunded - (acc.Bill?.DepositAdjusted ?? 0);

        // room upgrade: the difference between the bed's class and the class the payer covers
        acc.EntitledClassCode = a.EntitledClassCode;
        if (a.EntitledClassCode is not null)
        {
            acc.EntitledClassName = await c.ExecuteScalarAsync<string?>("SELECT Name FROM core.LookupValue WHERE TypeCode = 'WARD_CLASS' AND Code = @code",
                new { code = a.EntitledClassCode }, tx);
            var unbilled = live.Where(x => x.BillId is null).ToList();
            var ent = await EntitledGross(c, tx, a, type, unbilled);
            foreach (var x in unbilled)
                if (ent.TryGetValue(x.Id, out var eg) && x.GrossAmount > eg)
                {
                    x.EntitledGross = eg;
                    acc.UpgradeGross += x.GrossAmount - eg;
                    acc.UpgradeAmount += R2((x.GrossAmount - eg) * (100 + x.TaxPercent) / 100);
                }
            acc.UpgradeAmount = Math.Round(acc.UpgradeAmount, 0, MidpointRounding.AwayFromZero);
        }

        // an open discount request for the final bill (none once the bill is made)
        if (acc.Bill is null)
            acc.DiscountRequest = await c.QuerySingleOrDefaultAsync<IpDiscountRequestDto>(@"
                SELECT TOP 1 RequestId AS Id, Status, GrossAmount, DiscountAmount, DiscountPercent, ApprovedAmount, Reason, RequestedBy, RequestedAt, DecidedBy, DecidedAt, DecisionNote
                  FROM bill.DiscountRequest WHERE AdmissionId = @id AND Status IN ('PENDING', 'APPROVED', 'REJECTED')
                 ORDER BY RequestId DESC", new { id = a.Id }, tx);
        acc.OpBills = (await c.QueryAsync<IpOpBillDto>(OpBillSql, new { id = a.Id, pid = a.PatientId, fac = a.FacilityId, from = a.AdmittedAt, to = a.DischargedAt }, tx)).ToList();
        return acc;
    }

    /// <summary>The account, with the automatic charges brought up to date first (while it is open).</summary>
    public async Task<IpAccountDto> AccountAsync(long admissionId, int facilityId, string by)
    {
        await using var c = await _db.OpenAsync();
        await using (var tx = (SqlTransaction)await c.BeginTransactionAsync())
        {
            try
            {
                await Lock(c, tx, admissionId);
                var a = await LoadAdm(c, tx, admissionId, facilityId, forUpdate: true) ?? throw new NotFound("Admission not found");
                if (a.Status == "ADMITTED") await PostAuto(c, tx, a, false);
                await tx.CommitAsync();
            }
            catch { await tx.RollbackAsync(); throw; }
        }
        var adm = await LoadAdm(c, null, admissionId, facilityId) ?? throw new NotFound("Admission not found");
        return await Build(c, null, adm, by);
    }

    /// <summary>Accounts of current in-patients (default), or of patients discharged between two dates.</summary>
    public async Task<IEnumerable<IpAccountListItem>> AccountsAsync(int facilityId, string? status, DateOnly? from, DateOnly? to, string? q)
    {
        var st = (Clean(status, 12) ?? "ADMITTED").ToUpperInvariant();
        if (st is not ("ADMITTED" or "DISCHARGED")) throw Invalid("status", "Status: ADMITTED or DISCHARGED");
        var term = Clean(q, 60)?.ToUpperInvariant();
        var t = to ?? Today; var f = from ?? t.AddDays(-30);
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<IpAccountListItem>(@"
            SELECT TOP 500 a.AdmissionId AS Id, a.IpNo, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS Name, p.GenderCode, p.DateOfBirth,
                   a.AdmittedAt, a.DischargedAt, a.Status, doc.FullName AS DoctorName, a.PayerType, py.Name AS PayerName, a.SchemeCode, bd.Code AS BedCode, w.Name AS WardName,
                   ISNULL((SELECT SUM(x.GrossAmount) FROM bill.IpCharge x WHERE x.AdmissionId = a.AdmissionId AND x.Status = 'ACTIVE'), 0) AS Charges,
                   ISNULL((SELECT SUM(x.Amount) FROM ipd.Deposit x WHERE x.AdmissionId = a.AdmissionId AND x.Status = 'OK'), 0) AS Deposits,
                   b.BillNo, b.BillId, b.NetAmount AS BillNet, b.DueAmount AS BillDue
              FROM ipd.Admission a
              JOIN pat.Patient p ON p.PatientId = a.PatientId
              LEFT JOIN opd.Doctor doc ON doc.DoctorId = a.DoctorId
              LEFT JOIN core.Payer py ON py.PayerId = a.PayerId
              OUTER APPLY (SELECT TOP 1 x.BedId FROM ipd.AdmissionBed x WHERE x.AdmissionId = a.AdmissionId ORDER BY CASE WHEN x.ToAt IS NULL THEN 0 ELSE 1 END, x.FromAt DESC) cb
              LEFT JOIN ipd.Bed bd ON bd.BedId = cb.BedId
              LEFT JOIN ipd.Room r ON r.RoomId = bd.RoomId
              LEFT JOIN ipd.Ward w ON w.WardId = r.WardId
              OUTER APPLY (SELECT TOP 1 x.BillNo, x.BillId, x.NetAmount, x.DueAmount FROM bill.Bill x WHERE x.AdmissionId = a.AdmissionId AND x.BillKind = 'IP' AND x.Status = 'FINAL') b
             WHERE a.FacilityId = @facilityId AND a.Status = @st
               AND (@st = 'ADMITTED' OR (a.DischargedAt >= DATEADD(minute, -@off, CAST(@f AS datetime2)) AND a.DischargedAt < DATEADD(minute, -@off, DATEADD(day, 1, CAST(@t AS datetime2)))))
               AND (@term IS NULL OR a.IpNo LIKE @term + '%' OR p.Uhid LIKE @term + '%' OR p.Mobile LIKE @term + '%' OR p.SearchName LIKE '%' + @term + '%')
             ORDER BY CASE WHEN @st = 'ADMITTED' THEN a.AdmittedAt ELSE a.DischargedAt END DESC",
            new { facilityId, st, f = f.ToDateTime(TimeOnly.MinValue), t = t.ToDateTime(TimeOnly.MinValue), off = _off, term });
    }

    // ================================================================== changing the account

    private async Task<(SqlConnection C, SqlTransaction Tx, AdmRow A)> OpenForChange(long admissionId, int facilityId)
    {
        var c = await _db.OpenAsync();
        var tx = (SqlTransaction)await c.BeginTransactionAsync();
        try
        {
            await Lock(c, tx, admissionId);
            var a = await LoadAdm(c, tx, admissionId, facilityId, forUpdate: true) ?? throw new NotFound("Admission not found");
            if (a.Status != "ADMITTED") throw new OpdConflict(a.Status == "DISCHARGED" ? "The patient is discharged; the account is closed." : "This admission was cancelled.");
            if (a.FinalBillId is not null) throw new OpdConflict("The final bill is made, so the account is closed. Cancel the final bill to change it.");
            return (c, tx, a);
        }
        catch { await tx.RollbackAsync(); await tx.DisposeAsync(); await c.DisposeAsync(); throw; }
    }

    private async Task<IpAccountDto> Finish(SqlConnection c, SqlTransaction tx, long admissionId, int facilityId, string by)
    {
        await tx.CommitAsync();
        await tx.DisposeAsync();
        var a = await LoadAdm(c, null, admissionId, facilityId) ?? throw new NotFound("Admission not found");
        var acc = await Build(c, null, a, by);
        await c.DisposeAsync();
        return acc;
    }

    private async Task<T> Change<T>(long admissionId, int facilityId, Func<SqlConnection, SqlTransaction, AdmRow, Task<T>> work)
    {
        var (c, tx, a) = await OpenForChange(admissionId, facilityId);
        try { return await work(c, tx, a); }
        catch
        {
            if (tx.Connection is not null) await tx.RollbackAsync();
            await tx.DisposeAsync(); await c.DisposeAsync();
            throw;
        }
    }

    /// <summary>A charge added by hand (a procedure, consumable, extra visit ...), priced for the bed's class on that day.</summary>
    public Task<IpAccountDto> AddChargeAsync(long admissionId, IpChargeInput b, int facilityId, string by) => Change(admissionId, facilityId, async (c, tx, a) =>
    {
        if (b.ServiceId is not { } sid) throw Invalid("serviceId", "Choose the service");
        var qty = b.Qty ?? 1;
        if (qty is < 1 or > 999) throw Invalid("qty", "Quantity: 1 to 999");
        var date = b.ChargeDate ?? Today;
        var first = Local(a.AdmittedAt);
        if (date < first || date > Today) throw Invalid("chargeDate", $"The date must be between {first:dd-MM-yyyy} (admission) and today");
        var stays = await Stays(c, tx, a.Id);
        var probe = date == Today ? DateTime.UtcNow : UtcStartOf(date.AddDays(1)).AddSeconds(-1);
        var stay = StayAt(stays, probe);
        var tariffId = await TariffFor(c, tx, a);
        var p = (await Prices(c, tx, new[] { sid }, stay?.WardClassCode, tariffId)).GetValueOrDefault(sid);
        if (p is null || await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bill.Service WHERE ServiceId = @sid AND FacilityId = @facilityId", new { sid, facilityId }, tx) == 0)
            throw Invalid("serviceId", "The service is not in the service master");
        if (!p.Active) throw Invalid("serviceId", $"{p.Name} is no longer offered");
        if (p.IsSystem) throw Invalid("serviceId", "OPD consultations are not added to the IP bill. Add a consultant visit instead.");
        if (p.GroupCode == "IPPKG") throw Invalid("serviceId", "Give a package with + Package, so that what it covers is worked out");
        if (p.GroupCode == "OPPKG") throw Invalid("serviceId", $"{p.Name} is an OP package: bill it on the OP bill");
        int? doctorId = null;
        if (b.DoctorId is { } did)
        {
            if (p.DoctorRequirement == "NONE") throw Invalid("doctorId", $"{p.Name} is not done by a doctor; remove the doctor");
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opd.Doctor WHERE DoctorId = @did AND FacilityId = @facilityId AND IsActive = 1", new { did, facilityId }, tx) == 0)
                throw Invalid("doctorId", "Choose the doctor from the list");
            doctorId = did;
        }
        else if (p.DoctorRequirement == "REQUIRED") throw Invalid("doctorId", $"Choose the doctor for {p.Name}");
        var price = p.Price;
        if (b.Rate is { } rate)
        {
            if (!p.AllowPriceEdit) throw Invalid("rate", $"The price of {p.Name} cannot be changed here");
            if (rate is < 0 or > 10000000) throw Invalid("rate", $"Check the rate for {p.Name}");
            price = R2(rate);
        }
        var id = await c.ExecuteScalarAsync<long>(@"INSERT bill.IpCharge (AdmissionId, ChargeDate, ServiceId, ServiceCode, ServiceName, GroupCode, DoctorId, BedId, WardClassCode, Qty, UnitPrice, BasePrice, GrossAmount, TaxPercent, Source, Remarks, CreatedBy)
            OUTPUT INSERTED.IpChargeId
            VALUES (@id, @date, @svc, @code, @name, @grp, @doc, @bed, @wc, @qty, @price, @base, @gross, @tax, 'MANUAL', @remarks, @by)",
            new
            {
                id = a.Id, date = date.ToDateTime(TimeOnly.MinValue), svc = p.ServiceId, code = p.Code, name = p.Name, grp = p.GroupCode, doc = doctorId, bed = stay?.BedId, wc = stay?.WardClassCode,
                qty, price, @base = p.BasePrice, gross = R2(price * qty), tax = p.GstPercent, remarks = Clean(b.Remarks, 200), by
            }, tx);
        await Audit(c, tx, "bill.IpCharge", id.ToString(), "C", null, new { what = "IP charge added", a.IpNo, service = p.Code, qty, price, date }, by);
        return await Finish(c, tx, a.Id, facilityId, by);
    });

    /// <summary>Takes a charge off the account. A charge that posted itself is not posted again.</summary>
    public async Task<IpAccountDto> CancelChargeAsync(long chargeId, string? reason, int facilityId, string by)
    {
        var why = Clean(reason, 200) ?? throw Invalid("reason", "Say why the charge is taken off");
        long admissionId;
        await using (var c0 = await _db.OpenAsync())
            admissionId = await c0.ExecuteScalarAsync<long?>("SELECT AdmissionId FROM bill.IpCharge WHERE IpChargeId = @chargeId", new { chargeId }) ?? throw new NotFound("Charge not found");
        return await Change(admissionId, facilityId, async (c, tx, a) =>
        {
            var ch = await c.QuerySingleAsync<(string Status, string Source, string ServiceCode, decimal GrossAmount, long? BillId)>(
                "SELECT Status, Source, ServiceCode, GrossAmount, BillId FROM bill.IpCharge WHERE IpChargeId = @chargeId", new { chargeId }, tx);
            if (ch.Status != "ACTIVE") throw new OpdConflict("This charge is already taken off");
            if (ch.Source == "PACKAGE") throw new OpdConflict("Remove the package instead (Packages, Remove)");
            if (ch.Source == "PHARM")
                await c.ExecuteAsync(@"UPDATE ipd.PharmacyIndentLine SET Status = 'CANCELLED', CancelReason = @why, CancelledAt = sysutcdatetime(), CancelledBy = @by
                     WHERE IpChargeId = @chargeId AND Status = 'PENDING' AND IssuedQty = 0", new { chargeId, why, by }, tx);
            await c.ExecuteAsync("UPDATE bill.IpCharge SET Status = 'CANCELLED', CancelReason = @why, CancelledAt = sysutcdatetime(), CancelledBy = @by WHERE IpChargeId = @chargeId",
                new { chargeId, why, by }, tx);
            await Audit(c, tx, "bill.IpCharge", chargeId.ToString(), "U", new { ch.Status }, new { what = "IP charge taken off", a.IpNo, ch.ServiceCode, ch.GrossAmount, why }, by);
            return await Finish(c, tx, a.Id, facilityId, by);
        });
    }

    /// <summary>The tariff (the payer's, or one the biller chooses) and the daily consultant visit. A tariff change re-prices the open charges.</summary>
    public Task<IpAccountDto> SettingsAsync(long admissionId, IpAccountSettings b, int facilityId, string by) => Change(admissionId, facilityId, async (c, tx, a) =>
    {
        var oldTariff = a.TariffId;
        if (b.ChooseTariff is { } choose)
        {
            int? t = null;
            if (choose && b.TariffId is { } tid)
            {
                var tf = await c.QuerySingleOrDefaultAsync<(string Name, int? PayerId, string? SchemeCode, bool IsActive, DateTime? ValidFrom, DateTime? ValidTo)>(
                    "SELECT Name, PayerId, SchemeCode, IsActive, CAST(ValidFrom AS datetime2), CAST(ValidTo AS datetime2) FROM bill.Tariff WHERE TariffId = @tid AND FacilityId = @facilityId",
                    new { tid, facilityId }, tx);
                if (tf.Name is null) throw Invalid("tariffId", "Choose the tariff from the list");
                var today = Today.ToDateTime(TimeOnly.MinValue);
                if (!tf.IsActive || tf.ValidFrom > today || tf.ValidTo < today) throw Invalid("tariffId", $"'{tf.Name}' is not in force today");
                if ((tf.PayerId is not null && tf.PayerId != a.PayerId) || (tf.SchemeCode is not null && tf.SchemeCode != a.SchemeCode))
                    throw Invalid("tariffId", $"'{tf.Name}' belongs to another company, insurer or scheme");
                t = tid;
            }
            await c.ExecuteAsync("UPDATE ipd.Admission SET TariffChosen = @choose, TariffId = @t WHERE AdmissionId = @id", new { choose, t, id = a.Id }, tx);
            a.TariffChosen = choose; a.TariffId = t;
            await TariffFor(c, tx, a);
        }
        if (b.AutoVisit is { } av && av != a.AutoVisit)
        {
            await c.ExecuteAsync("UPDATE ipd.Admission SET AutoVisit = @av WHERE AdmissionId = @id", new { av, id = a.Id }, tx);
            a.AutoVisit = av;
        }
        if (a.TariffId != oldTariff)
        {
            // re-price what is on the account and not billed (a rate typed by hand stays)
            var open = (await c.QueryAsync<(long Id, int ServiceId, string? WardClassCode, int Qty, string Source)>(
                "SELECT IpChargeId, ServiceId, WardClassCode, Qty, Source FROM bill.IpCharge WHERE AdmissionId = @id AND Status = 'ACTIVE' AND BillId IS NULL", new { id = a.Id }, tx)).ToList();
            foreach (var grp in open.GroupBy(x => x.WardClassCode))
            {
                var prices = await Prices(c, tx, grp.Select(x => x.ServiceId), grp.Key, a.TariffId);
                foreach (var x in grp)
                {
                    if (!prices.TryGetValue(x.ServiceId, out var p) || x.Source is "OPBILL" or "PHARM" || (x.Source == "MANUAL" && p.AllowPriceEdit)) continue;
                    var full = R2(p.Price * x.Qty);
                    await c.ExecuteAsync(@"UPDATE bill.IpCharge SET UnitPrice = @price, BasePrice = @base, DiscountAmount = ROUND(@full * DiscountPercent / 100, 2),
                            GrossAmount = @full - ROUND(@full * DiscountPercent / 100, 2), TaxPercent = @tax WHERE IpChargeId = @Id",
                        new { price = p.Price, @base = p.BasePrice, full, tax = p.GstPercent, x.Id }, tx);
                }
            }
        }
        await PostAuto(c, tx, a, false);
        await Audit(c, tx, "ipd.Admission", a.IpNo, "U", new { tariffId = oldTariff }, new { what = "IP account settings", a.TariffId, a.TariffChosen, a.AutoVisit }, by);
        return await Finish(c, tx, a.Id, facilityId, by);
    });

    // ================================================================== packages on the account

    public Task<IpAccountDto> ApplyPackageAsync(long admissionId, IpPackageApply b, int facilityId, string by) => Change(admissionId, facilityId, async (c, tx, a) =>
    {
        if (b.PackageId is not { } pid) throw Invalid("packageId", "Choose the package");
        var pk = await c.QuerySingleOrDefaultAsync<(int ServiceId, int Days, bool Active)>(
            "SELECT p.ServiceId, p.Days, s.IsActive FROM bill.Package p JOIN bill.Service s ON s.ServiceId = p.ServiceId WHERE p.PackageId = @pid AND p.FacilityId = @facilityId AND p.PackageType = 'IP'",
            new { pid, facilityId }, tx);
        if (pk.ServiceId == 0) throw Invalid("packageId", "Choose the package from the list");
        if (!pk.Active) throw Invalid("packageId", "This package is no longer offered");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ipd.AdmissionPackage WHERE AdmissionId = @id AND PackageId = @pid AND Status = 'ACTIVE'", new { id = a.Id, pid }, tx) > 0)
            throw new OpdConflict("This package is already on the account");
        var from = b.FromDate ?? Local(a.AdmittedAt);
        if (from < Local(a.AdmittedAt) || from > Today) throw Invalid("fromDate", "The package starts between the admission day and today");
        var to = from.AddDays(pk.Days - 1);
        var stays = await Stays(c, tx, a.Id);
        var stay = StayAt(stays, from == Today ? DateTime.UtcNow : UtcStartOf(from.AddDays(1)).AddSeconds(-1));
        var tariffId = await TariffFor(c, tx, a);
        var p = (await Prices(c, tx, new[] { pk.ServiceId }, stay?.WardClassCode, tariffId))[pk.ServiceId];
        var chargeId = await c.ExecuteScalarAsync<long>(@"INSERT bill.IpCharge (AdmissionId, ChargeDate, ServiceId, ServiceCode, ServiceName, GroupCode, BedId, WardClassCode, Qty, UnitPrice, BasePrice, GrossAmount, TaxPercent, Source, Remarks, CreatedBy)
            OUTPUT INSERTED.IpChargeId
            VALUES (@id, @from, @svc, @code, @name, @grp, @bed, @wc, 1, @price, @base, @price, @tax, 'PACKAGE', @remarks, @by)",
            new
            {
                id = a.Id, from = from.ToDateTime(TimeOnly.MinValue), svc = p.ServiceId, code = p.Code, name = p.Name, grp = p.GroupCode, bed = stay?.BedId, wc = stay?.WardClassCode,
                price = p.Price, @base = p.BasePrice, tax = p.GstPercent, remarks = $"{from:dd-MM-yyyy} to {to:dd-MM-yyyy} ({pk.Days} day{(pk.Days == 1 ? "" : "s")})", by
            }, tx);
        await c.ExecuteAsync("INSERT ipd.AdmissionPackage (AdmissionId, PackageId, IpChargeId, FromDate, ToDate, CreatedBy) VALUES (@id, @pid, @chargeId, @from, @to, @by)",
            new { id = a.Id, pid, chargeId, from = from.ToDateTime(TimeOnly.MinValue), to = to.ToDateTime(TimeOnly.MinValue), by }, tx);
        await Audit(c, tx, "ipd.AdmissionPackage", a.IpNo, "C", null, new { what = "package given", package = p.Code, p.Price, from, to }, by);
        return await Finish(c, tx, a.Id, facilityId, by);
    });

    public async Task<IpAccountDto> CancelPackageAsync(long admissionPackageId, string? reason, int facilityId, string by)
    {
        var why = Clean(reason, 200) ?? throw Invalid("reason", "Say why the package is removed");
        long admissionId;
        await using (var c0 = await _db.OpenAsync())
            admissionId = await c0.ExecuteScalarAsync<long?>("SELECT AdmissionId FROM ipd.AdmissionPackage WHERE AdmissionPackageId = @admissionPackageId", new { admissionPackageId })
                          ?? throw new NotFound("Package not found");
        return await Change(admissionId, facilityId, async (c, tx, a) =>
        {
            var chargeId = await c.ExecuteScalarAsync<long?>("SELECT IpChargeId FROM ipd.AdmissionPackage WHERE AdmissionPackageId = @admissionPackageId AND Status = 'ACTIVE'",
                new { admissionPackageId }, tx);
            var n = await c.ExecuteAsync("UPDATE ipd.AdmissionPackage SET Status = 'CANCELLED', CancelReason = @why WHERE AdmissionPackageId = @admissionPackageId AND Status = 'ACTIVE'",
                new { admissionPackageId, why }, tx);
            if (n == 0) throw new OpdConflict("This package is already removed");
            if (chargeId is { } ch)
                await c.ExecuteAsync("UPDATE bill.IpCharge SET Status = 'CANCELLED', CancelReason = @why, CancelledAt = sysutcdatetime(), CancelledBy = @by WHERE IpChargeId = @ch AND Status = 'ACTIVE'",
                    new { ch, why, by }, tx);
            await Audit(c, tx, "ipd.AdmissionPackage", a.IpNo, "U", null, new { what = "package removed", admissionPackageId, why }, by);
            return await Finish(c, tx, a.Id, facilityId, by);
        });
    }

    // ================================================================== discount approval (change 052)

    /// <summary>
    /// Sends a discount above the biller's limit for approval. It is approved on the Discount approvals screen
    /// (bill.discount.approve), then the final bill can be made with a discount up to the approved amount.
    /// A new request replaces an open one for the same admission.
    /// </summary>
    public Task<IpAccountDto> RequestDiscountAsync(long admissionId, IpDiscountAsk b, int facilityId, string by) => Change(admissionId, facilityId, async (c, tx, a) =>
    {
        var reason = Clean(b.Reason, 200);
        if (reason is null || reason.Length < 3) throw Invalid("discountReason", "Give the reason for the discount");
        var charges = (await c.QueryAsync<IpChargeDto>(ChargeSql + " WHERE ch.AdmissionId = @id AND ch.Status = 'ACTIVE' AND ch.BillId IS NULL", new { id = a.Id }, tx)).ToList();
        Cover(charges, await Packages(c, tx, a.Id));
        var billed = charges.Where(x => x.CoveredBy is null).ToList();
        var gross = billed.Sum(x => x.GrossAmount);
        var disc = R2(b.DiscountAmount ?? 0);
        if (gross <= 0) throw new OpdConflict("There is nothing on the account to discount");
        if (disc <= 0 || disc > gross) throw Invalid("discountAmount", $"Enter a discount between ₹1 and ₹{gross:0.00}");
        var pct = Math.Round(disc * 100 / gross, 2);
        await c.ExecuteAsync("UPDATE bill.DiscountRequest SET Status = 'WITHDRAWN' WHERE AdmissionId = @id AND Status IN ('PENDING', 'APPROVED')", new { id = a.Id }, tx);
        var lines = billed.GroupBy(x => x.GroupName ?? x.GroupCode)
            .Select(g => new { ServiceName = g.Key, Qty = 1, UnitPrice = g.Sum(x => x.GrossAmount), GrossAmount = g.Sum(x => x.GrossAmount) });
        var rid = await c.ExecuteScalarAsync<long>(@"INSERT bill.DiscountRequest (FacilityId, PatientId, TariffId, GrossAmount, DiscountAmount, DiscountPercent, Reason, LinesJson, RequestedBy, AdmissionId)
            OUTPUT INSERTED.RequestId VALUES (@facilityId, @pid, @tariffId, @gross, @disc, @pct, @reason, @lines, @by, @id)",
            new { facilityId, pid = a.PatientId, tariffId = a.TariffId, gross, disc, pct, reason, lines = JsonSerializer.Serialize(lines, Json), by, id = a.Id }, tx);
        await Audit(c, tx, "DiscountRequest", rid.ToString(), "C", null, new { a.IpNo, gross, disc, pct, reason }, by);
        return await Finish(c, tx, a.Id, facilityId, by);
    });

    public Task<IpAccountDto> WithdrawDiscountAsync(long admissionId, int facilityId, string by) => Change(admissionId, facilityId, async (c, tx, a) =>
    {
        var n = await c.ExecuteAsync("UPDATE bill.DiscountRequest SET Status = 'WITHDRAWN' WHERE AdmissionId = @id AND Status IN ('PENDING', 'APPROVED')", new { id = a.Id }, tx);
        if (n > 0) await Audit(c, tx, "DiscountRequest", a.IpNo, "U", null, new { what = "IP discount request withdrawn" }, by);
        return await Finish(c, tx, a.Id, facilityId, by);
    });

    // ================================================================== OP bills made during the stay (change 052)

    /// <summary>
    /// Moves an OP bill made during the stay onto the IP account: its lines become charges (at the price billed, after any
    /// line discount), money taken on it becomes a deposit of the admission, and the OP bill is cancelled.
    /// The visit, orders and lab samples stay as they are: the services were given.
    /// </summary>
    public Task<IpAccountDto> MoveOpBillAsync(long admissionId, long billId, int facilityId, string by) => Change(admissionId, facilityId, async (c, tx, a) =>
    {
        var bill = await c.QuerySingleOrDefaultAsync<(long Id, string BillNo, string Status, string BillKind, long PatientId, DateTime CreatedAt)>(
            "SELECT BillId, BillNo, Status, BillKind, PatientId, BillDate FROM bill.Bill WITH (UPDLOCK) WHERE BillId = @billId AND FacilityId = @facilityId", new { billId, facilityId }, tx);
        if (bill.BillNo is null || bill.BillKind != "OP" || bill.PatientId != a.PatientId) throw new NotFound("OP bill not found for this patient");
        if (bill.Status != "FINAL") throw new OpdConflict($"{bill.BillNo} is cancelled");
        if (bill.CreatedAt < a.AdmittedAt) throw new OpdConflict("Only OP bills made during this stay can be moved to the IP bill");
        var lines = (await c.QueryAsync<(int ServiceId, string ServiceCode, string ServiceName, string GroupCode, int? DoctorId, int Qty, decimal UnitPrice, decimal BasePrice,
                decimal GrossAmount, decimal DiscountAmount, decimal TaxPercent)>(@"
            SELECT l.ServiceId, l.ServiceCode, l.ServiceName, s.GroupCode, l.DoctorId, l.Qty, l.UnitPrice, l.BasePrice, l.GrossAmount, l.DiscountAmount, l.TaxPercent
              FROM bill.BillLine l JOIN bill.Service s ON s.ServiceId = l.ServiceId WHERE l.BillId = @billId ORDER BY l.[LineNo]", new { billId }, tx)).ToList();
        if (lines.Count == 0) throw new OpdConflict($"{bill.BillNo} has no lines");
        var date = Local(bill.CreatedAt);
        foreach (var l in lines)
        {
            var gross = Math.Max(0, l.GrossAmount - l.DiscountAmount);
            var whole = l.DiscountAmount == 0 && l.Qty is >= 1 and <= 999 && R2(l.Qty * l.UnitPrice) == l.GrossAmount;
            var (qty, unit) = whole ? (l.Qty, l.UnitPrice) : (1, gross);
            var note = $"From OP bill {bill.BillNo}" + (whole ? "" : $" ({l.Qty} × ₹{l.UnitPrice:0.00}" + (l.DiscountAmount > 0 ? $", less ₹{l.DiscountAmount:0.00}" : "") + ")");
            await c.ExecuteAsync(@"INSERT bill.IpCharge (AdmissionId, ChargeDate, ServiceId, ServiceCode, ServiceName, GroupCode, DoctorId, Qty, UnitPrice, BasePrice, GrossAmount, TaxPercent, Source, Remarks, CreatedBy)
                VALUES (@id, @date, @ServiceId, @ServiceCode, @ServiceName, @GroupCode, @DoctorId, @qty, @unit, @BasePrice, @gross, @TaxPercent, 'OPBILL', @note, @by)",
                new { id = a.Id, date = date.ToDateTime(TimeOnly.MinValue), l.ServiceId, l.ServiceCode, l.ServiceName, l.GroupCode, l.DoctorId, qty, unit, l.BasePrice,
                      gross = whole ? l.GrossAmount : gross, l.TaxPercent, note = note.Length > 200 ? note[..200] : note, by }, tx);
        }
        var pays = (await c.QueryAsync<(long PaymentId, string Mode, decimal Amount, string? Reference)>(
            "SELECT PaymentId, Mode, Amount, Reference FROM bill.Payment WHERE BillId = @billId AND Status = 'ACTIVE'", new { billId }, tx)).ToList();
        var fy = FinancialYear;
        foreach (var pm in pays)
        {
            var dep = $"DEP/{fy}/{await NextNumber(c, tx, facilityId, "DEPOSIT", fy):D6}";
            await c.ExecuteAsync("INSERT ipd.Deposit (AdmissionId, ReceiptNo, Mode, Amount, Reference, ReceivedBy) VALUES (@id, @dep, @Mode, @Amount, @refText, @by)",
                new { id = a.Id, dep, pm.Mode, pm.Amount, refText = $"From {bill.BillNo}" + (pm.Reference is null ? "" : " · " + pm.Reference), by }, tx);
            await c.ExecuteAsync("UPDATE bill.Payment SET Status = 'CANCELLED' WHERE PaymentId = @PaymentId", new { pm.PaymentId }, tx);
        }
        var why = $"Moved to IP bill {a.IpNo}";
        await c.ExecuteAsync(@"UPDATE bill.Bill SET Status = 'CANCELLED', CancelReason = @why, CancelledAt = sysutcdatetime(), CancelledBy = @by, MovedToAdmissionId = @id
            WHERE BillId = @billId", new { why, by, id = a.Id, billId }, tx);
        await Audit(c, tx, "Bill", bill.BillNo, "U", new { status = "FINAL" }, new { status = "CANCELLED", what = why, lines = lines.Count, paymentsToDeposit = pays.Sum(x => x.Amount) }, by);
        return await Finish(c, tx, a.Id, facilityId, by);
    });

    // ================================================================== final bill

    private static async Task<bool> CanApproveDiscount(SqlConnection c, IDbTransaction tx, string username) =>
        await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM sec.AppUser u JOIN sec.UserRole ur ON ur.UserId = u.UserId JOIN sec.Role r ON r.RoleId = ur.RoleId
              WHERE u.Username = @username AND (r.Code = 'ADMIN' OR EXISTS (SELECT 1 FROM sec.RolePermission rp WHERE rp.RoleId = r.RoleId AND rp.PermissionCode = 'bill.discount.approve'))",
            new { username }, tx) > 0;

    /// <summary>
    /// The final bill: charges up to the day before today (midnight census; a same-day stay is one day), packages, discount,
    /// the payer's share, deposits set off, then what the patient still pays (collected now or left due) or the refund.
    /// </summary>
    public Task<IpAccountDto> FinalBillAsync(long admissionId, IpFinalRequest b, int facilityId, string by) => Change(admissionId, facilityId, async (c, tx, a) =>
    {
        var payments = b.Payments ?? new List<PaymentInput>();
        foreach (var pm in payments)
        {
            var mode = (pm.Mode ?? "").Trim().ToUpperInvariant();
            if (!PayModes.Contains(mode)) throw Invalid("payments", "Choose how the money is paid");
            if (pm.Amount <= 0 || R2(pm.Amount) != pm.Amount) throw Invalid("payments", "Enter the amount received, in rupees and paise");
            if (mode != "CASH" && Clean(pm.Reference, 60) is null) throw Invalid("payments", "Enter the card, UPI, cheque or bank reference");
        }
        await PostAuto(c, tx, a, true);
        var pendingPharmacy = await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM ipd.PharmacyIndentLine l JOIN ipd.PharmacyIndent i ON i.IndentId = l.IndentId
              WHERE i.AdmissionId = @id AND i.PayMode = 'ACCOUNT' AND l.Status = 'PENDING'", new { id = a.Id }, tx);
        if (pendingPharmacy > 0)
            throw new OpdConflict($"{pendingPharmacy} medicine line(s) asked from the pharmacy are not issued yet. The pharmacy issues them, or the ward cancels them, before the final bill.");
        var charges = (await c.QueryAsync<IpChargeDto>(ChargeSql + " WHERE ch.AdmissionId = @id AND ch.Status = 'ACTIVE' AND ch.BillId IS NULL ORDER BY ch.ChargeDate, ch.GroupCode, ch.IpChargeId",
            new { id = a.Id }, tx)).ToList();
        if (charges.Count == 0) throw new OpdConflict("There is nothing on the account to bill");
        if (charges.Count > 30000) throw new OpdConflict("Too many charges for one bill");
        var packages = await Packages(c, tx, a.Id);
        Cover(charges, packages);

        // lines: covered charges stay on the bill at no cost
        var lines = charges.Select(ch => new
        {
            Ch = ch,
            Gross = ch.CoveredBy is null ? ch.GrossAmount : 0m,
            Unit = ch.CoveredBy is null ? ch.UnitPrice : 0m
        }).ToList();
        var gross = lines.Sum(x => x.Gross);
        var disc = R2(b.DiscountAmount ?? 0);
        if (disc < 0 || disc > gross) throw Invalid("discountAmount", "The discount must be between 0 and the bill amount");
        var reason = Clean(b.DiscountReason, 200);
        if (disc > 0 && reason is null) throw Invalid("discountReason", "Give the reason for the discount");
        var pct = gross == 0 ? 0 : Math.Round(disc * 100 / gross, 2);
        var limit = await DiscountLimit(c, tx, by);
        long? requestId = null;
        if (pct > limit && !await CanApproveDiscount(c, tx, by))
        {
            var req = await c.QuerySingleOrDefaultAsync<(long Id, string Status, decimal? ApprovedAmount)>(@"
                SELECT TOP 1 RequestId, Status, ApprovedAmount FROM bill.DiscountRequest
                 WHERE AdmissionId = @id AND Status IN ('PENDING', 'APPROVED', 'REJECTED') AND (@rid IS NULL OR RequestId = @rid)
                 ORDER BY RequestId DESC", new { id = a.Id, rid = b.DiscountRequestId }, tx);
            if (req.Id == 0) throw new OpdConflict($"A discount of {pct:0.##}% is above your limit of {limit:0.##}%. Send it for approval.");
            if (req.Status == "PENDING") throw new OpdConflict("The discount is still waiting for approval");
            if (req.Status == "REJECTED") throw new OpdConflict("The discount was not approved. Lower it to your limit, or send a new request.");
            if (disc > (req.ApprovedAmount ?? 0)) throw new OpdConflict($"The approved discount is ₹{req.ApprovedAmount:0.00}. Lower the discount.");
            requestId = req.Id;
        }

        // spread the discount over the billed lines in proportion; the biggest takes the rounding
        var discs = new decimal[lines.Count];
        if (disc > 0)
        {
            var left = disc;
            var biggest = lines.IndexOf(lines.OrderByDescending(x => x.Gross).First());
            for (var n = 0; n < lines.Count; n++)
            {
                if (n == biggest || lines[n].Gross == 0) continue;
                var share = Math.Min(R2(disc * lines[n].Gross / gross), Math.Min(left, lines[n].Gross));
                discs[n] = share; left -= share;
            }
            discs[biggest] = Math.Min(left, lines[biggest].Gross);
        }
        var taxes = lines.Select((x, n) => R2((x.Gross - discs[n]) * x.Ch.TaxPercent / 100)).ToArray();
        var tax = taxes.Sum();
        var exact = gross - disc + tax;
        var net = Math.Round(exact, 0, MidpointRounding.AwayFromZero);
        var round = net - exact;

        // who pays what: the room-upgrade difference is the patient's; the payer takes the rest, less any co-payment
        var (type, payerName, copay, _) = await Terms(c, tx, a);
        var ent = await EntitledGross(c, tx, a, type, charges);
        decimal upgExact = 0;
        for (var n = 0; n < lines.Count; n++)
            if (lines[n].Gross > 0 && ent.TryGetValue(lines[n].Ch.Id, out var eg) && lines[n].Gross > eg)
                upgExact += (lines[n].Gross - eg) * (lines[n].Gross - discs[n] + taxes[n]) / lines[n].Gross;
        var upgrade = Math.Min(net, Math.Round(upgExact, 0, MidpointRounding.AwayFromZero));
        decimal credit = 0, free = 0;
        if (type == "FREE") free = net - upgrade;
        else if (type == "CREDIT")
        {
            var covered = net - upgrade;
            credit = b.PayerAmount is { } pa ? R2(pa) : covered - Math.Round(covered * copay / 100, 0, MidpointRounding.AwayFromZero);
            if (credit < 0 || credit > net) throw Invalid("payerAmount", $"{payerName}'s share must be between 0 and ₹{net:0.00}");
        }
        var patient = net - credit - free;
        var deposits = await c.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(Amount), 0) FROM ipd.Deposit WHERE AdmissionId = @id AND Status = 'OK'", new { id = a.Id }, tx)
                       - await c.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(Amount), 0) FROM ipd.Refund WHERE AdmissionId = @id AND Status = 'OK'", new { id = a.Id }, tx);
        var depAdj = Math.Min(Math.Max(deposits, 0), patient);
        var refund = Math.Max(deposits, 0) - depAdj;
        var paid = payments.Sum(x => R2(x.Amount));
        if (paid > patient - depAdj) throw Invalid("payments", refund > 0 || patient - depAdj == 0
            ? "Nothing is left to collect: the deposits cover the patient's share"
            : $"Only ₹{patient - depAdj:0.00} is left to collect");
        var due = patient - depAdj - paid;
        var remarks = Clean(b.Remarks, 250);
        if (due > 0 && b.AllowDue != true) throw Invalid("payments", $"₹{due:0.00} is not paid. Collect it, or leave it due with a remark.");
        if (due > 0 && remarks is null) throw Invalid("remarks", "Say why the balance is left due");
        string? refundMode = null, refundRef = null;
        if (refund > 0)
        {
            refundMode = (Clean(b.RefundMode, 10) ?? "CASH").ToUpperInvariant();
            if (!PayModes.Contains(refundMode)) throw Invalid("refundMode", "Choose how the refund is paid");
            refundRef = Clean(b.RefundReference, 60);
            if (refundMode != "CASH" && refundRef is null) throw Invalid("refundReference", "Enter the cheque, UPI or bank reference of the refund");
        }

        var fy = FinancialYear;
        var billNo = $"IPB/{fy}/{await NextNumber(c, tx, facilityId, "IPBILL", fy):D6}";
        var billId = await c.ExecuteScalarAsync<long>(@"
            INSERT bill.Bill (BillNo, FacilityId, PatientId, TariffId, PayerId, SchemeCode, PayerTypeCode, BillType, BillKind, GrossAmount, DiscountAmount, TaxAmount, RoundOff, NetAmount,
                              PaidAmount, CreditAmount, FreeAmount, DueAmount, DepositAdjusted, RefundAmount, DiscountReason, Remarks, ClaimNo, PolicyNo, CreatedBy, AdmissionId,
                              UpgradeAmount, DiscountRequestId)
            OUTPUT INSERTED.BillId
            VALUES (@billNo, @facilityId, @pid, @tariffId, @payerId, @scheme, @payerTypeCode, @type, 'IP', @gross, @disc, @tax, @round, @net,
                    @paidTotal, @credit, @free, @due, @depAdj, @refund, @reason, @remarks, @claim, @policy, @by, @id, @upgrade, @requestId)",
            new
            {
                billNo, facilityId, pid = a.PatientId, tariffId = a.TariffId, payerId = type == "CASH" ? null : a.PayerId, scheme = a.SchemeCode, payerTypeCode = a.PayerTypeCode ?? a.PayerType, type,
                gross, disc, tax, round, net, paidTotal = depAdj + paid, credit, free, due, depAdj, refund, reason, remarks, claim = Clean(b.ClaimNo, 50), policy = a.PolicyNumber, by, id = a.Id,
                upgrade, requestId
            }, tx);
        short lineNo = 0;
        for (var n = 0; n < lines.Count; n++)
        {
            var x = lines[n];
            var remark = x.Ch.CoveredBy is not null ? $"In package: {x.Ch.CoveredByName}"
                : x.Ch.DiscountAmount > 0 ? Clean($"Less {x.Ch.DiscountPercent:0.##}% (Rs {x.Ch.DiscountAmount:0.00}){(x.Ch.Remarks is null ? "" : "; " + x.Ch.Remarks)}", 250)
                : x.Ch.Remarks;
            await c.ExecuteAsync(@"INSERT bill.BillLine (BillId, [LineNo], ServiceId, ServiceCode, ServiceName, DoctorId, Qty, UnitPrice, BasePrice, GrossAmount, DiscountAmount, TaxPercent, TaxAmount, NetAmount, Remarks, ServiceDate)
                VALUES (@billId, @lineNo, @ServiceId, @ServiceCode, @ServiceName, @DoctorId, @Qty, @unit, @BasePrice, @gross, @disc, @TaxPercent, @tax, @net, @remark, @date)",
                new
                {
                    billId, lineNo = ++lineNo, x.Ch.ServiceId, x.Ch.ServiceCode, x.Ch.ServiceName, x.Ch.DoctorId, x.Ch.Qty, unit = x.Unit, x.Ch.BasePrice, gross = x.Gross, disc = discs[n],
                    x.Ch.TaxPercent, tax = taxes[n], net = x.Gross - discs[n] + taxes[n], remark, date = x.Ch.ChargeDate.ToDateTime(TimeOnly.MinValue)
                }, tx);
        }
        var ids = charges.Select(x => x.Id).ToArray();
        await c.ExecuteAsync("UPDATE bill.IpCharge SET BillId = @billId WHERE IpChargeId IN @ids", new { billId, ids }, tx);
        if (payments.Count > 0)
        {
            var receiptNo = $"RCT/{fy}/{await NextNumber(c, tx, facilityId, "RECEIPT", fy):D6}";
            foreach (var pm in payments)
                await c.ExecuteAsync("INSERT bill.Payment (BillId, ReceiptNo, Mode, Amount, Reference, ReceivedBy) VALUES (@billId, @receiptNo, @mode, @amount, @reference, @by)",
                    new { billId, receiptNo, mode = pm.Mode!.Trim().ToUpperInvariant(), amount = R2(pm.Amount), reference = Clean(pm.Reference, 60), by }, tx);
        }
        if (refund > 0)
        {
            var refNo = $"REF/{fy}/{await NextNumber(c, tx, facilityId, "REFUND", fy):D6}";
            await c.ExecuteAsync("INSERT ipd.Refund (AdmissionId, BillId, ReceiptNo, Mode, Amount, Reference, PaidBy) VALUES (@id, @billId, @refNo, @refundMode, @refund, @refundRef, @by)",
                new { id = a.Id, billId, refNo, refundMode, refund, refundRef, by }, tx);
        }
        if (requestId is { } usedId)
            await c.ExecuteAsync("UPDATE bill.DiscountRequest SET Status = 'USED', BillId = @billId WHERE RequestId = @usedId AND Status = 'APPROVED'", new { billId, usedId }, tx);
        await Audit(c, tx, "Bill", billNo, "C", null, new { billNo, a.IpNo, type, payerName, gross, disc, tax, net, upgrade, credit, free, depAdj, paid, due, refund, discountRequestId = requestId }, by);
        return await Finish(c, tx, a.Id, facilityId, by);
    });

    /// <summary>Cancels the final bill (before discharge) so the account opens again. Money collected on it becomes a deposit; a refund paid stays paid.</summary>
    public async Task<IpAccountDto> CancelBillAsync(long billId, string? reason, int facilityId, string by)
    {
        var why = Clean(reason, 200) ?? throw Invalid("reason", "Say why the bill is cancelled");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        long admissionId;
        try
        {
            var bill = await c.QuerySingleOrDefaultAsync<(string BillNo, string Status, string BillKind, long? AdmissionId)>(
                "SELECT BillNo, Status, BillKind, AdmissionId FROM bill.Bill WITH (UPDLOCK) WHERE BillId = @billId AND FacilityId = @facilityId", new { billId, facilityId }, tx);
            if (bill.BillNo is null || bill.BillKind != "IP" || bill.AdmissionId is null) throw new NotFound("IP bill not found");
            admissionId = bill.AdmissionId.Value;
            await Lock(c, tx, admissionId);
            if (bill.Status != "FINAL") throw new OpdConflict("This bill is already cancelled");
            var st = await c.ExecuteScalarAsync<string>("SELECT Status FROM ipd.Admission WITH (UPDLOCK) WHERE AdmissionId = @admissionId", new { admissionId }, tx);
            if (st != "ADMITTED") throw new OpdConflict("The patient is discharged, so the final bill cannot be cancelled");
            await c.ExecuteAsync("UPDATE bill.Bill SET Status = 'CANCELLED', CancelReason = @why, CancelledAt = sysutcdatetime(), CancelledBy = @by WHERE BillId = @billId", new { billId, why, by }, tx);
            await c.ExecuteAsync("UPDATE bill.IpCharge SET BillId = NULL WHERE BillId = @billId", new { billId }, tx);
            // an approved discount used on the bill can be used again on the next one
            await c.ExecuteAsync("UPDATE bill.DiscountRequest SET Status = 'APPROVED', BillId = NULL WHERE BillId = @billId AND Status = 'USED' AND AdmissionId IS NOT NULL", new { billId }, tx);
            // money taken on the bill stays with the hospital as a deposit of the admission
            var pays = (await c.QueryAsync<(long PaymentId, string Mode, decimal Amount, string? Reference)>(
                "SELECT PaymentId, Mode, Amount, Reference FROM bill.Payment WHERE BillId = @billId AND Status = 'ACTIVE'", new { billId }, tx)).ToList();
            var fy = FinancialYear;
            foreach (var p in pays)
            {
                var dep = $"DEP/{fy}/{await NextNumber(c, tx, facilityId, "DEPOSIT", fy):D6}";
                await c.ExecuteAsync("INSERT ipd.Deposit (AdmissionId, ReceiptNo, Mode, Amount, Reference, ReceivedBy) VALUES (@admissionId, @dep, @Mode, @Amount, @refText, @by)",
                    new { admissionId, dep, p.Mode, p.Amount, refText = $"From cancelled {bill.BillNo}" + (p.Reference is null ? "" : " · " + p.Reference), by }, tx);
                await c.ExecuteAsync("UPDATE bill.Payment SET Status = 'CANCELLED' WHERE PaymentId = @PaymentId", new { p.PaymentId }, tx);
            }
            await Audit(c, tx, "Bill", bill.BillNo, "U", new { status = "FINAL" }, new { what = "IP bill cancelled", status = "CANCELLED", why, paymentsToDeposit = pays.Sum(x => x.Amount) }, by);
            await tx.CommitAsync();
        }
        catch { await tx.RollbackAsync(); throw; }
        var a = await LoadAdm(c, null, admissionId, facilityId) ?? throw new NotFound("Admission not found");
        return await Build(c, null, a, by);
    }

    // ================================================================== discharge

    /// <summary>Discharges the patient once the final bill is made: frees the bed and closes the account.</summary>
    public async Task<IpAccountDto> DischargeAsync(long admissionId, int facilityId, string by)
    {
        await using var c = await _db.OpenAsync();
        await using (var tx = (SqlTransaction)await c.BeginTransactionAsync())
        {
            try
            {
                await Lock(c, tx, admissionId);
                var a = await LoadAdm(c, tx, admissionId, facilityId, forUpdate: true) ?? throw new NotFound("Admission not found");
                if (a.Status != "ADMITTED") throw new OpdConflict(a.Status == "DISCHARGED" ? "The patient is already discharged" : "This admission was cancelled");
                if (a.FinalBillId is null) throw new OpdConflict("Make the final bill first (billing clearance)");
                await c.ExecuteAsync("UPDATE ipd.Admission SET Status = 'DISCHARGED', DischargedAt = sysutcdatetime(), DischargedBy = @by, UpdatedAt = sysutcdatetime(), UpdatedBy = @by WHERE AdmissionId = @admissionId",
                    new { admissionId, by }, tx);
                await c.ExecuteAsync("UPDATE ipd.AdmissionBed SET ToAt = sysutcdatetime() WHERE AdmissionId = @admissionId AND ToAt IS NULL", new { admissionId }, tx);
                await c.ExecuteAsync(@"UPDATE ipd.BedRetention SET ReleasedAt = sysutcdatetime(), ReleasedBy = @by, ReleaseReason = N'Patient discharged'
                    WHERE AdmissionId = @admissionId AND ReleasedAt IS NULL", new { admissionId, by }, tx);   // change 093: beds kept for the patient
                await Audit(c, tx, "ipd.Admission", a.IpNo, "U", new { status = "ADMITTED" }, new { what = "discharged", status = "DISCHARGED" }, by);
                await tx.CommitAsync();
            }
            catch { await tx.RollbackAsync(); throw; }
        }
        var adm = await LoadAdm(c, null, admissionId, facilityId) ?? throw new NotFound("Admission not found");
        return await Build(c, null, adm, by);
    }

    // ================================================================== package master

    private const string PackageSql = @"SELECT p.PackageId AS Id, p.ServiceId, s.Code, s.Name, s.Price, p.Days, p.Notes, s.IsActive AS Active, p.PackageType AS Type
          FROM bill.Package p JOIN bill.Service s ON s.ServiceId = p.ServiceId";

    public async Task<List<PackageDto>> PackageListAsync(int facilityId, bool includeInactive, string? type = "IP")
    {
        await using var c = await _db.OpenAsync();
        type = type?.ToUpperInvariant() is "OP" ? "OP" : "IP";
        var list = (await c.QueryAsync<PackageDto>(PackageSql + " WHERE p.FacilityId = @facilityId AND p.PackageType = @type AND (@all = 1 OR s.IsActive = 1) ORDER BY s.Name",
            new { facilityId, all = includeInactive, type })).ToList();
        if (list.Count == 0) return list;
        var rules = (await c.QueryAsync<PackageRuleRow>(@"
            SELECT r.PackageId, r.ServiceId, CASE WHEN r.DepartmentId IS NOT NULL THEN N'Consultation, ' + rd.Name ELSE s.Name END AS ServiceName, r.GroupCode, g.Name AS GroupName,
                   r.Qty, CASE WHEN r.DepartmentId IS NULL THEN s.Price END AS ServicePrice, r.Price, r.DepartmentId, rd.Name AS DepartmentName, sd.Name AS ServiceDepartment
              FROM bill.PackageRule r
              LEFT JOIN core.Department rd ON rd.DepartmentId = r.DepartmentId
              OUTER APPLY (SELECT d.Name FROM bill.Service s2 JOIN core.Department d ON d.DepartmentId = s2.DepartmentId WHERE s2.ServiceId = r.ServiceId) sd
              LEFT JOIN bill.Service s ON s.ServiceId = r.ServiceId
              LEFT JOIN core.LookupValue g ON g.TypeCode = 'SERVICE_GROUP' AND g.Code = r.GroupCode
             WHERE r.PackageId IN @ids ORDER BY r.PackageRuleId", new { ids = list.Select(x => x.Id).ToArray() })).ToLookup(r => r.PackageId);
        foreach (var p in list)
            p.Rules = rules[p.Id].Select(r => new PackageRuleDto { ServiceId = r.DepartmentId is null ? r.ServiceId : null, ServiceName = r.ServiceName, GroupCode = r.GroupCode, GroupName = r.GroupName,
                Qty = r.Qty, ServicePrice = r.ServicePrice, Price = r.Price, DepartmentId = r.DepartmentId, DepartmentName = r.DepartmentName, ServiceDepartment = r.ServiceDepartment }).ToList();
        return list;
    }

    /// <summary>Creates or edits a package. Its name and hospital price live in the service master (group IPPKG), where ward-class prices can be set too.</summary>
    public async Task<PackageDto> SavePackageAsync(int? id, PackageEdit b, int facilityId, string by)
    {
        var name = Clean(b.Name, 150) ?? throw Invalid("name", "Enter the package name");
        if (name.Length < 3) throw Invalid("name", "Enter the package name");
        if (b.Price is not { } price || price < 0 || price > 10000000 || R2(price) != price) throw Invalid("price", "Enter the package price (rupees and paise)");
        await using var c = await _db.OpenAsync();
        // An edit keeps its kind; a new package is IP unless asked for OP (change 065).
        var type = id is null ? (b.Type?.Trim().ToUpperInvariant() is "OP" ? "OP" : "IP")
            : await c.ExecuteScalarAsync<string?>("SELECT PackageType FROM bill.Package WHERE PackageId = @id AND FacilityId = @facilityId", new { id, facilityId }) ?? throw new NotFound("Package not found");
        var op = type == "OP";
        var days = op ? 1 : b.Days ?? 0;
        if (!op && days is < 1 or > 90) throw Invalid("days", "Days covered: 1 to 90");
        // An OP package's consultation in a department is held as the OPD consultation service with that department (change 066).
        var consultId = op ? await c.ExecuteScalarAsync<int?>("SELECT ServiceId FROM bill.Service WHERE FacilityId = @facilityId AND IsSystem = 1 AND Code = 'CONSULT'", new { facilityId }) : null;
        var raw = b.Rules ?? new();
        if (!op && raw.Any(r => r.DepartmentId is not null || r.Price is not null)) throw Invalid("rules", "Prices and consultations are for OP packages");
        if (op && raw.Any(r => r.DepartmentId is not null) && consultId is null) throw new OpdConflict("The consultation service is missing. Run database change 007.");
        var rules = raw.Select(r => (ServiceId: op && r.DepartmentId is not null ? consultId : r.ServiceId, Group: Clean(r.GroupCode, 20)?.ToUpperInvariant(),
                                     Qty: op ? (r.DepartmentId is not null ? 1 : r.Qty ?? 1) : 1, Price: op ? r.Price : null, Dept: op ? r.DepartmentId : null))
            .GroupBy(r => (r.ServiceId, r.Group, r.Dept)).Select(g => g.First()).ToList();
        if (rules.Count == 0) throw Invalid("rules", op ? "List the services in the package" : "List what the package covers (services or whole groups)");
        if (rules.Count > 200) throw Invalid("rules", "Up to 200 lines in what a package covers");
        if (rules.Any(r => (r.ServiceId is null) == (r.Group is null))) throw Invalid("rules", "Each line is a service or a group");
        if (op && rules.Any(r => r.Group is not null)) throw Invalid("rules", "An OP package lists single services, not whole groups");
        if (rules.Any(r => r.Qty is < 1 or > 99)) throw Invalid("rules", "Quantity: 1 to 99");
        if (op)
        {
            // Every item has its share of the price, and the shares add up to the package price, so revenue can be counted by item.
            if (rules.Any(r => r.Price is null)) throw Invalid("rules", "Give each item its price in the package (Spread the price fills them in)");
            if (rules.Any(r => r.Price is < 0 || R2(r.Price!.Value) != r.Price)) throw Invalid("rules", "Check the item prices (rupees and paise, not negative)");
            var sum = rules.Sum(r => r.Price!.Value * r.Qty);
            if (sum != price) throw Invalid("rules", $"The item prices add up to ₹{sum:0.00}; they must add up to the package price ₹{price:0.00}");
            var depts = rules.Where(r => r.Dept is not null).Select(r => r.Dept!.Value).Distinct().ToArray();
            if (depts.Length > 0 && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE FacilityId = @facilityId AND DepartmentId IN @depts AND IsActive = 1",
                    new { facilityId, depts }) != depts.Length) throw Invalid("rules", "Choose the consultation's department from the list");
        }
        var svcIds = rules.Where(r => r.ServiceId is not null && r.Dept is null).Select(r => r.ServiceId!.Value).Distinct().ToArray();
        if (svcIds.Length > 0 && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bill.Service WHERE FacilityId = @facilityId AND ServiceId IN @svcIds AND GroupCode NOT IN ('IPPKG', 'OPPKG') AND IsSystem = 0",
                new { facilityId, svcIds }) != svcIds.Length)
            throw Invalid("rules", op ? "A service in the list is not in the service master, or is a package or the OPD consultation" : "A service in the list is not in the service master (or is a package)");
        var groups = rules.Where(r => r.Group is not null).Select(r => r.Group!).ToArray();
        if (groups.Length > 0 && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = 'SERVICE_GROUP' AND Code IN @groups AND Code <> 'IPPKG'", new { groups }) != groups.Length)
            throw Invalid("rules", "A group in the list is not a service group");
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        try
        {
            int pid, sid;
            if (id is null)
            {
                var prefix = op ? "OPK" : "IPK";
                var n = await c.ExecuteScalarAsync<int>(@"SELECT ISNULL(MAX(TRY_CAST(SUBSTRING(Code, 4, 12) AS int)), 0) FROM bill.Service WITH (UPDLOCK, HOLDLOCK)
                      WHERE FacilityId = @facilityId AND Code LIKE @like", new { facilityId, like = prefix + "[0-9]%" }, tx);
                var code = prefix + (n + 1).ToString("D4");
                sid = await c.ExecuteScalarAsync<int>(@"INSERT bill.Service (FacilityId, Code, Name, GroupCode, Price, GstPercent, ChargeUnit, IsActive, CreatedBy)
                    OUTPUT INSERTED.ServiceId VALUES (@facilityId, @code, @name, @grp, @price, 0, 'EACH', @active, @by)",
                    new { facilityId, code, name, grp = op ? "OPPKG" : "IPPKG", price, active = b.Active ?? true, by }, tx);
                pid = await c.ExecuteScalarAsync<int>("INSERT bill.Package (FacilityId, ServiceId, Days, Notes, PackageType, CreatedBy) OUTPUT INSERTED.PackageId VALUES (@facilityId, @sid, @days, @notes, @type, @by)",
                    new { facilityId, sid, days, notes = Clean(b.Notes, 500), type, by }, tx);
            }
            else
            {
                pid = id.Value;
                sid = await c.ExecuteScalarAsync<int?>("SELECT ServiceId FROM bill.Package WHERE PackageId = @pid AND FacilityId = @facilityId", new { pid, facilityId }, tx)
                      ?? throw new NotFound("Package not found");
                await c.ExecuteAsync("UPDATE bill.Service SET Name = @name, Price = @price, IsActive = @active, UpdatedAt = sysutcdatetime(), UpdatedBy = @by WHERE ServiceId = @sid",
                    new { name, price, active = b.Active ?? true, by, sid }, tx);
                await c.ExecuteAsync("UPDATE bill.Package SET Days = @days, Notes = @notes, UpdatedAt = sysutcdatetime(), UpdatedBy = @by WHERE PackageId = @pid",
                    new { days, notes = Clean(b.Notes, 500), by, pid }, tx);
                await c.ExecuteAsync("DELETE bill.PackageRule WHERE PackageId = @pid", new { pid }, tx);
            }
            foreach (var r in rules)
                await c.ExecuteAsync("INSERT bill.PackageRule (PackageId, ServiceId, GroupCode, Qty, Price, DepartmentId) VALUES (@pid, @ServiceId, @Group, @Qty, @Price, @Dept)",
                    new { pid, r.ServiceId, r.Group, r.Qty, r.Price, r.Dept }, tx);
            await Audit(c, tx, "bill.Package", pid.ToString(), id is null ? "C" : "U", null, new { type, name, price, days, rules = rules.Count }, by);
            await tx.CommitAsync();
            return (await PackageListAsync(facilityId, true, type)).First(x => x.Id == pid);
        }
        catch (SqlException e) when (e.Number is 2601 or 2627)
        {
            await tx.RollbackAsync();
            throw Invalid("name", "A service with this name already exists");
        }
        catch { await tx.RollbackAsync(); throw; }
    }
}

/// <summary>Hourly: posts the day's automatic charges (bed, nursing, visits, ward orders) on every open account.</summary>
public sealed class IpChargeWorker : BackgroundService
{
    private readonly IServiceProvider _sp;
    private readonly ILogger<IpChargeWorker> _log;
    public IpChargeWorker(IServiceProvider sp, ILogger<IpChargeWorker> log) { _sp = sp; _log = log; }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await Task.Delay(TimeSpan.FromSeconds(60), stop);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var scope = _sp.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IpBillingService>().PostAllAsync(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (SqlException ex) when (ex.Number is 207 or 208) { /* change 049 not run yet */ }
            catch (Exception ex) { _log.LogError(ex, "IP billing: hourly posting failed"); }
            await Task.Delay(TimeSpan.FromHours(1), stop);
        }
    }
}
