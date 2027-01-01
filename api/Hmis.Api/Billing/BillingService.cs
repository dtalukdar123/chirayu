using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Billing;

/// <summary>Service master, payers, tariffs, pricing, OP bills, receipts and discount approval.</summary>
public sealed partial class BillingService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly decimal[] GstRates = { 0m, 5m, 12m, 18m, 28m };
    private static readonly string[] PayModes = { "CASH", "CARD", "UPI", "CHEQUE", "NEFT" };

    [GeneratedRegex("^[0-9]{4,8}$")] private static partial Regex SacRx();

    private readonly Db _db;
    private readonly int _utcOffsetMinutes;

    public BillingService(Db db, IConfiguration cfg)
    {
        _db = db;
        _utcOffsetMinutes = cfg.GetValue("Hospital:UtcOffsetMinutes", 330);
    }

    private DateTime LocalNow => DateTime.UtcNow.AddMinutes(_utcOffsetMinutes);
    private DateOnly Today => DateOnly.FromDateTime(LocalNow);
    /// <summary>Financial year April to March, e.g. "26-27".</summary>
    private string FinancialYear
    {
        get
        {
            var n = LocalNow;
            var start = n.Month >= 4 ? n.Year : n.Year - 1;
            return $"{start % 100:D2}-{(start + 1) % 100:D2}";
        }
    }

    private static decimal R2(decimal x) => Math.Round(x, 2, MidpointRounding.AwayFromZero);
    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static ValidationFailed Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = new[] { message } });
    private static bool IsUniqueViolation(SqlException ex, string index) => ex.Number is 2601 or 2627 && ex.Message.Contains(index);

    private static Task Audit(SqlConnection c, IDbTransaction? tx, string entity, string key, string action, object? oldValues, object? newValues, string by, string? reason = null) =>
        c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, Reason, OldValues, NewValues, ChangedBy)
                         VALUES (@entity, @key, @action, @reason, @oldJson, @newJson, @by)",
            new
            {
                entity, key, action, reason, by,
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

    // Services: see ServiceMaster.cs

    // ================================================================== service types

    private const string ServiceTypeSql = @"
        SELECT t.ServiceTypeId AS Id, t.GroupCode, g.Name AS GroupName, t.Code, t.Name, t.SortOrder, t.IsActive AS Active,
               (SELECT COUNT(*) FROM bill.Service s WHERE s.ServiceTypeId = t.ServiceTypeId) AS ServiceCount
          FROM bill.ServiceType t
          LEFT JOIN core.LookupValue g ON g.TypeCode = 'SERVICE_GROUP' AND g.Code = t.GroupCode";

    public async Task<IEnumerable<ServiceTypeDto>> ServiceTypesAsync(string? group, bool includeInactive)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<ServiceTypeDto>(ServiceTypeSql + @" WHERE (@group IS NULL OR t.GroupCode = @group) AND (@all = 1 OR t.IsActive = 1)
             ORDER BY t.GroupCode, t.SortOrder, t.Name", new { group = Clean(group, 20), all = includeInactive ? 1 : 0 });
    }

    public async Task<ServiceTypeDto> SaveServiceTypeAsync(int? id, ServiceTypeEdit b, string by)
    {
        var name = Clean(b.Name, 100);
        var group = Clean(b.GroupCode, 20)?.ToUpperInvariant();
        if (name is null || name.Length < 2) throw Invalid("name", "Enter the type name");
        if (group is null) throw Invalid("groupCode", "Choose the group");
        if (group == "CONSULT") throw Invalid("groupCode", "Consultation has no types");
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = 'SERVICE_GROUP' AND Code = @group", new { group }) == 0)
            throw Invalid("groupCode", "Choose a service group from the list");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bill.ServiceType WHERE GroupCode = @group AND Name = @name AND (@id IS NULL OR ServiceTypeId <> @id)",
                new { group, name, id }) > 0)
            throw Invalid("name", $"{name} is already a type in this group");
        if (id is null)
        {
            await using var tx = await c.BeginTransactionAsync();
            var prefix = group.Length > 16 ? group[..16] : group;
            var last = await c.ExecuteScalarAsync<int?>(@"SELECT MAX(TRY_CAST(SUBSTRING(Code, LEN(@prefix) + 1, 6) AS int)) FROM bill.ServiceType WITH (UPDLOCK, HOLDLOCK)
                  WHERE LEFT(Code, LEN(@prefix)) = @prefix", new { prefix }, tx);
            var code = prefix + ((last ?? 0) + 1).ToString("D2");
            var sort = b.SortOrder ?? await c.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(SortOrder), 0) + 10 FROM bill.ServiceType WHERE GroupCode = @group", new { group }, tx);
            id = await c.ExecuteScalarAsync<int>(@"INSERT bill.ServiceType (GroupCode, Code, Name, SortOrder, IsActive, CreatedBy) OUTPUT INSERTED.ServiceTypeId
                VALUES (@group, @code, @name, @sort, @active, @by)", new { group, code, name, sort, active = b.Active ?? true, by }, tx);
            await Audit(c, tx, "ServiceType", code, "C", null, new { group, code, name }, by);
            await tx.CommitAsync();
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<ServiceTypeDto>(ServiceTypeSql + " WHERE t.ServiceTypeId = @id", new { id })
                      ?? throw new NotFound("Service type not found");
            if (old.GroupCode != group && old.ServiceCount > 0)
                throw new OpdConflict($"{old.ServiceCount} services use this type, so it cannot move to another group");
            await c.ExecuteAsync(@"UPDATE bill.ServiceType SET GroupCode = @group, Name = @name, SortOrder = @sort, IsActive = @active,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ServiceTypeId = @id",
                new { group, name, sort = b.SortOrder ?? old.SortOrder, active = b.Active ?? old.Active, by, id });
            await Audit(c, null, "ServiceType", old.Code, "U", old, new { group, name, active = b.Active ?? old.Active }, by);
        }
        return await c.QuerySingleAsync<ServiceTypeDto>(ServiceTypeSql + " WHERE t.ServiceTypeId = @id", new { id });
    }

    // Payers (companies and insurers): see Organisations.cs

    // ================================================================== tariffs

    private const string TariffSql = @"
        SELECT t.TariffId AS Id, t.Code, t.Name, t.PayerId, p.Name AS PayerName, t.SchemeCode, t.DefaultDiscountPercent,
               t.ValidFrom, t.ValidTo, t.IsActive AS Active, (SELECT COUNT(*) FROM bill.TariffItem i WHERE i.TariffId = t.TariffId) AS ItemCount
          FROM bill.Tariff t LEFT JOIN core.Payer p ON p.PayerId = t.PayerId";

    public async Task<IEnumerable<TariffDto>> TariffsAsync(int facilityId, bool includeInactive)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<TariffDto>(TariffSql + " WHERE t.FacilityId = @facilityId AND (@all = 1 OR t.IsActive = 1) ORDER BY t.Name",
            new { facilityId, all = includeInactive ? 1 : 0 });
    }

    public async Task<TariffDto> TariffAsync(int id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var t = await c.QuerySingleOrDefaultAsync<TariffDto>(TariffSql + " WHERE t.TariffId = @id AND t.FacilityId = @facilityId", new { id, facilityId })
                ?? throw new NotFound("Tariff not found");
        t.Items = (await c.QueryAsync<TariffItemDto>(@"SELECT i.ServiceId, s.Code AS ServiceCode, s.Name AS ServiceName, s.GroupCode, s.Price AS BasePrice, i.Price
              FROM bill.TariffItem i JOIN bill.Service s ON s.ServiceId = i.ServiceId WHERE i.TariffId = @id ORDER BY s.Name", new { id })).ToList();
        if (t.Items.Count > 0)
        {
            var byService = t.Items.ToDictionary(x => x.ServiceId);
            foreach (var r in await c.QueryAsync<(int ServiceId, string WardClassCode, decimal Price)>(
                         "SELECT ServiceId, WardClassCode, Price FROM bill.TariffItemRate WHERE TariffId = @id", new { id }))
                if (byService.TryGetValue(r.ServiceId, out var it)) it.Rates[r.WardClassCode] = r.Price;
        }
        return t;
    }

    public async Task<TariffDto> SaveTariffAsync(int? id, TariffEdit b, int facilityId, string by)
    {
        var errors = new Dictionary<string, string[]>();
        var name = Clean(b.Name, 150);
        var scheme = Clean(b.SchemeCode, 20)?.ToUpperInvariant();
        if (name is null || name.Length < 2) errors["name"] = new[] { "Enter the tariff name" };
        if (b.PayerId is not null && scheme is not null) errors["payerId"] = new[] { "Choose either a company/insurer or a government scheme, not both" };
        if (b.DefaultDiscountPercent is < 0 or > 100) errors["defaultDiscountPercent"] = new[] { "Between 0 and 100 %" };
        if (b.ValidFrom is { } vf && b.ValidTo is { } vt && vt < vf) errors["validTo"] = new[] { "The end date must be after the start date" };
        if (errors.Count > 0) throw new ValidationFailed(errors);

        await using var c = await _db.OpenAsync();
        if (b.PayerId is { } pid && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Payer WHERE PayerId = @pid AND IsActive = 1", new { pid }) == 0)
            throw Invalid("payerId", "Choose an active company or insurer");
        if (scheme is not null && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = 'GOV_SCHEME' AND Code = @scheme AND IsActive = 1", new { scheme }) == 0)
            throw Invalid("schemeCode", "Choose a government scheme from the list");
        var active = b.Active ?? true;
        // Only one active tariff per company or scheme at a time, so the billing screen can pick it on its own.
        if (active && (b.PayerId is not null || scheme is not null))
        {
            var clash = await c.ExecuteScalarAsync<string?>(@"SELECT TOP 1 Name FROM bill.Tariff
                 WHERE FacilityId = @facilityId AND IsActive = 1 AND (@id IS NULL OR TariffId <> @id)
                   AND ((@payerId IS NOT NULL AND PayerId = @payerId) OR (@scheme IS NOT NULL AND SchemeCode = @scheme))
                   AND (ValidTo IS NULL OR @from IS NULL OR ValidTo >= @from) AND (ValidFrom IS NULL OR @to IS NULL OR ValidFrom <= @to)",
                new { facilityId, id, payerId = b.PayerId, scheme, from = b.ValidFrom, to = b.ValidTo });
            if (clash is not null) throw new OpdConflict($"The tariff '{clash}' already covers this payer for these dates. End it or make it inactive first.");
        }
        var values = new { name, payerId = b.PayerId, scheme, disc = b.DefaultDiscountPercent ?? 0, from = b.ValidFrom, to = b.ValidTo, active };
        if (id is null)
        {
            await using var tx = await c.BeginTransactionAsync();
            var last = await c.ExecuteScalarAsync<int?>(@"SELECT MAX(TRY_CAST(SUBSTRING(Code, 4, 10) AS int)) FROM bill.Tariff WITH (UPDLOCK, HOLDLOCK)
                  WHERE FacilityId = @facilityId AND LEFT(Code, 3) = 'TAR'", new { facilityId }, tx);
            var code = "TAR" + ((last ?? 0) + 1).ToString("D3");
            id = await c.ExecuteScalarAsync<int>(@"INSERT bill.Tariff (FacilityId, Code, Name, PayerId, SchemeCode, DefaultDiscountPercent, ValidFrom, ValidTo, IsActive, CreatedBy)
                OUTPUT INSERTED.TariffId VALUES (@facilityId, @code, @name, @payerId, @scheme, @disc, @from, @to, @active, @by)",
                new { facilityId, code, values.name, values.payerId, values.scheme, values.disc, values.from, values.to, values.active, by }, tx);
            await Audit(c, tx, "Tariff", code, "C", null, values, by);
            await tx.CommitAsync();
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<TariffDto>(TariffSql + " WHERE t.TariffId = @id AND t.FacilityId = @facilityId", new { id, facilityId })
                      ?? throw new NotFound("Tariff not found");
            await c.ExecuteAsync(@"UPDATE bill.Tariff SET Name = @name, PayerId = @payerId, SchemeCode = @scheme, DefaultDiscountPercent = @disc,
                    ValidFrom = @from, ValidTo = @to, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE TariffId = @id",
                new { values.name, values.payerId, values.scheme, values.disc, values.from, values.to, values.active, by, id });
            await Audit(c, null, "Tariff", old.Code, "U", old, values, by);
        }
        return await TariffAsync(id!.Value, facilityId);
    }

    /// <summary>Replaces the fixed prices of a tariff.</summary>
    public async Task<TariffDto> SaveTariffItemsAsync(int id, List<TariffItemEdit>? items, int facilityId, string by)
    {
        items ??= new List<TariffItemEdit>();
        if (items.Count > 5000) throw Invalid("items", "Up to 5,000 services per tariff");
        if (items.Any(x => x.Price < 0 || x.Price > 1000000)) throw Invalid("items", "Prices must be between 0 and 10,00,000");
        if (items.Select(x => x.ServiceId).Distinct().Count() != items.Count) throw Invalid("items", "A service is listed twice");
        // Ward-class prices: blank ones are left out (the flat price applies).
        var rates = items.SelectMany(x => (x.Rates ?? new()).Where(r => r.Value is not null)
            .Select(r => new { x.ServiceId, Ward = (r.Key ?? "").Trim().ToUpperInvariant(), Price = R2(r.Value!.Value) })).ToList();
        if (rates.Any(r => r.Price < 0 || r.Price > 1000000)) throw Invalid("items", "Ward-class prices must be between 0 and 10,00,000");
        await using var c = await _db.OpenAsync();
        if (rates.Count > 0)
        {
            var classes = (await c.QueryAsync<string>("SELECT Code FROM core.LookupValue WHERE TypeCode = 'WARD_CLASS'")).ToHashSet();
            var badClass = rates.FirstOrDefault(r => !classes.Contains(r.Ward));
            if (badClass is not null) throw Invalid("items", $"Ward class {badClass.Ward} is not in the list");
        }
        var code = await c.ExecuteScalarAsync<string?>("SELECT Code FROM bill.Tariff WHERE TariffId = @id AND FacilityId = @facilityId", new { id, facilityId })
                   ?? throw new NotFound("Tariff not found");
        var ids = items.Select(x => x.ServiceId).ToArray();
        if (ids.Length > 0)
        {
            var ok = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bill.Service WHERE ServiceId IN @ids AND FacilityId = @facilityId AND IsSystem = 0", new { ids, facilityId });
            if (ok != ids.Length) throw Invalid("items", "One of the services is not in the service master");
        }
        await using var tx = await c.BeginTransactionAsync();
        await c.ExecuteAsync("DELETE bill.TariffItem WHERE TariffId = @id", new { id }, tx);
        foreach (var it in items)
            await c.ExecuteAsync("INSERT bill.TariffItem (TariffId, ServiceId, Price) VALUES (@id, @ServiceId, @price)", new { id, it.ServiceId, price = R2(it.Price) }, tx);
        if (rates.Count > 0)
            await c.ExecuteAsync("INSERT bill.TariffItemRate (TariffId, ServiceId, WardClassCode, Price) VALUES (@id, @ServiceId, @Ward, @Price)",
                rates.Select(r => new { id, r.ServiceId, r.Ward, r.Price }), tx);
        await Audit(c, tx, "Tariff", code, "U", null, new { items = items.Count, wardClassPrices = rates.Count }, by, "Tariff prices replaced");
        await tx.CommitAsync();
        return await TariffAsync(id, facilityId);
    }

    // ================================================================== pricing

    private static async Task<PatientPayerRow> FindPatient(SqlConnection c, IDbTransaction? tx, string? uhid)
    {
        var u = (uhid ?? "").Trim().ToUpperInvariant();
        if (u.Length == 0) throw Invalid("uhid", "Choose the patient");
        var p = await c.QuerySingleOrDefaultAsync<PatientPayerRow>(@"
            SELECT p.PatientId, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS Name,
                   pp.PayerType, ISNULL(pp.PayerTypeCode, pp.PayerType) AS PayerTypeCode, pt.Name AS PayerTypeName, pp.Reason AS FreeReason,
                   pp.PayerId, py.Name AS PayerName, pp.SchemeCode, pp.PolicyNumber, pp.MemberId, pp.EmployeeCode, pp.ValidTill
              FROM pat.Patient p
              OUTER APPLY (SELECT TOP 1 x.PayerType, x.PayerTypeCode, x.Reason, x.PayerId, x.SchemeCode, x.PolicyNumber, x.MemberId, x.EmployeeCode, x.ValidTill FROM pat.PatientPayer x
                            WHERE x.PatientId = p.PatientId AND x.IsActive = 1 ORDER BY x.IsDefault DESC, x.PatientPayerId DESC) pp
              LEFT JOIN core.Payer py ON py.PayerId = pp.PayerId
              LEFT JOIN core.PayerType pt ON pt.Code = ISNULL(pp.PayerTypeCode, pp.PayerType)
             WHERE p.Uhid = @u AND p.MergedIntoPatientId IS NULL", new { u }, tx);
        return p ?? throw Invalid("uhid", $"No patient with UHID {u}");
    }

    /// <summary>Prices the lines under a tariff (or the hospital price), spreads the bill discount over them, adds GST and rounds the total.</summary>
    private async Task<Quote> PriceAsync(SqlConnection c, IDbTransaction? tx, int facilityId, long patientId, int? tariffId, List<LineInput>? lines, decimal? discountAmount,
        Dictionary<int, (decimal New, decimal FollowUp)>? orgFees = null)
    {
        lines ??= new List<LineInput>();
        if (lines.Count == 0) throw Invalid("lines", "Add at least one service");
        if (lines.Count > 200) throw Invalid("lines", "Up to 200 lines on one bill");
        var q = new Quote();
        TariffRow? tariff = null;
        if (tariffId is { } tid)
        {
            tariff = await c.QuerySingleOrDefaultAsync<TariffRow>(@"SELECT TariffId AS Id, Name, PayerId, SchemeCode, DefaultDiscountPercent, ValidFrom, ValidTo, IsActive AS Active
                  FROM bill.Tariff WHERE TariffId = @tid AND FacilityId = @facilityId", new { tid, facilityId }, tx)
                     ?? throw Invalid("tariffId", "Choose the tariff from the list");
            var today = Today;
            if (!tariff.Active || (tariff.ValidFrom is { } f && f > today) || (tariff.ValidTo is { } t && t < today))
                throw Invalid("tariffId", $"The tariff '{tariff.Name}' is not in force today");
            q.TariffId = tariff.Id; q.TariffName = tariff.Name; q.PayerId = tariff.PayerId; q.SchemeCode = tariff.SchemeCode;
        }
        var disc = tariff?.DefaultDiscountPercent ?? 0m;

        var serviceIds = lines.Where(l => l.VisitId is null).Select(l => l.ServiceId ?? 0).Distinct().ToArray();
        var services = (await c.QueryAsync<ServiceRow>(@"SELECT ServiceId AS Id, Code, Name, GroupCode, Price, GstPercent, AllowPriceEdit, IsSystem, IsActive AS Active, DoctorRequirement
              FROM bill.Service WHERE FacilityId = @facilityId AND (ServiceId IN @serviceIds OR (IsSystem = 1 AND Code = 'CONSULT'))",
            new { facilityId, serviceIds }, tx)).ToList();
        var consult = services.FirstOrDefault(s => s.IsSystem && s.Code == "CONSULT")
                      ?? throw new OpdConflict("The consultation service is missing. Run database change 007.");
        var tariffPrices = tariff is null || serviceIds.Length == 0 ? new Dictionary<int, decimal>() :
            (await c.QueryAsync<PriceRow>("SELECT ServiceId, Price FROM bill.TariffItem WHERE TariffId = @tid AND ServiceId IN @serviceIds",
                new { tid = tariff.Id, serviceIds }, tx)).ToDictionary(x => x.ServiceId, x => x.Price);

        var visitIds = lines.Where(l => l.VisitId is not null).Select(l => l.VisitId!.Value).ToArray();
        if (visitIds.Distinct().Count() != visitIds.Length) throw Invalid("lines", "A consultation is listed twice");
        var visits = visitIds.Length == 0 ? new Dictionary<long, VisitBillRow>() :
            (await c.QueryAsync<VisitBillRow>(@"SELECT v.VisitId, v.PatientId, v.DoctorId, d.FullName AS DoctorName, v.VisitType, v.Fee, v.Status, v.BillStatus, v.VisitDate
                  FROM opd.Visit v JOIN opd.Doctor d ON d.DoctorId = v.DoctorId WHERE v.VisitId IN @visitIds", new { visitIds }, tx))
            .ToDictionary(x => x.VisitId);

        var orderIds = lines.Where(l => l.OrderId is not null).Select(l => l.OrderId!.Value).ToArray();
        if (orderIds.Distinct().Count() != orderIds.Length) throw Invalid("lines", "An order is listed twice");
        var orders = orderIds.Length == 0 ? new Dictionary<long, OrderBillRow>() :
            (await c.QueryAsync<OrderBillRow>(@"SELECT o.OrderId, o.PatientId, o.ServiceId, CAST(o.Qty AS int) AS Qty, o.Status, o.ServiceName, d.FullName AS DoctorName
                  FROM emr.EncounterOrder o JOIN emr.Encounter e ON e.EncounterId = o.EncounterId JOIN opd.Doctor d ON d.DoctorId = e.DoctorId
                 WHERE o.OrderId IN @orderIds", new { orderIds }, tx)).ToDictionary(x => x.OrderId);

        var consultDoctors = new HashSet<int>(visits.Values.Select(v => v.DoctorId));

        var lineDoctorIds = lines.Where(l => l.VisitId is null && l.DoctorId is not null).Select(l => l.DoctorId!.Value).Distinct().ToArray();
        var lineDoctors = lineDoctorIds.Length == 0 ? new Dictionary<int, string>() :
            (await c.QueryAsync<(int Id, string Name)>("SELECT DoctorId, FullName FROM opd.Doctor WHERE DoctorId IN @lineDoctorIds AND IsActive = 1 AND FacilityId = @facilityId",
                new { lineDoctorIds, facilityId }, tx)).ToDictionary(x => x.Id, x => x.Name);

        foreach (var l in lines)
        {
            var qty = l.Qty ?? 1;
            if (qty is < 1 or > 999) throw Invalid("lines", "Quantity must be between 1 and 999");
            var line = new QuoteLine { Qty = qty };
            if (l.VisitId is { } vid)
            {
                if (!visits.TryGetValue(vid, out var v) || v.PatientId != patientId) throw Invalid("lines", "The consultation does not belong to this patient");
                if (v.Status == "CANCELLED") throw Invalid("lines", "That visit was cancelled");
                if (v.BillStatus != "UNBILLED") throw new OpdConflict($"The consultation with Dr {v.DoctorName} is already {(v.BillStatus == "FREE" ? "free" : "billed")}");
                line.ServiceId = consult.Id; line.ServiceCode = consult.Code; line.GroupCode = consult.GroupCode;
                line.ServiceName = $"Consultation, Dr {v.DoctorName} ({(v.VisitType == "NEW" ? "new visit" : v.VisitType == "EMERGENCY" ? "emergency" : "follow-up")})";
                line.DoctorId = v.DoctorId; line.DoctorName = v.DoctorName; line.VisitId = v.VisitId; line.Qty = 1; line.DoctorRequirement = "REQUIRED";
                line.BasePrice = v.Fee;
                line.UnitPrice = R2(v.Fee * (100 - disc) / 100);
                // The organisation fixed its own consultation fee (for this doctor, or for every doctor): no tariff discount on top.
                if (orgFees is not null && v.VisitType is "NEW" or "FOLLOWUP" && (orgFees.TryGetValue(v.DoctorId, out var of) || orgFees.TryGetValue(0, out of)))
                    line.UnitPrice = line.BasePrice = v.VisitType == "NEW" ? of.New : of.FollowUp;
                line.TaxPercent = consult.GstPercent;
            }
            else if (l.ConsultDoctorId is { } cdid)
            {
                // A consultation without a token: priced like one; the visit is made when the bill is saved.
                var ccat = OpdService.Category(l.ConsultCategory);
                var (doc, vt) = await OpdService.WalkInQuote(c, tx, patientId, cdid, facilityId, Today, ccat);
                if (!consultDoctors.Add(doc.Id)) throw Invalid("lines", $"The consultation with Dr {doc.Name} is listed twice");
                line.ServiceId = consult.Id; line.ServiceCode = consult.Code; line.GroupCode = consult.GroupCode;
                line.ServiceName = $"Consultation, Dr {doc.Name} ({(ccat == "ER" ? "emergency" : ccat == "DAYCARE" ? "day care" : vt.VisitType == "NEW" ? "new visit" : vt.VisitType == "FREE_FOLLOWUP" ? "free follow-up" : "follow-up")})";
                line.ConsultCategory = ccat;
                line.DoctorId = doc.Id; line.DoctorName = doc.Name; line.ConsultDoctorId = doc.Id; line.VisitType = vt.VisitType; line.Qty = 1; line.DoctorRequirement = "REQUIRED";
                line.BasePrice = vt.Fee;
                line.UnitPrice = R2(vt.Fee * (100 - disc) / 100);
                if (orgFees is not null && vt.VisitType is "NEW" or "FOLLOWUP" && (orgFees.TryGetValue(doc.Id, out var of2) || orgFees.TryGetValue(0, out of2)))
                    line.UnitPrice = line.BasePrice = vt.VisitType == "NEW" ? of2.New : of2.FollowUp;
                line.TaxPercent = consult.GstPercent;
            }
            else
            {
                if (l.OrderId is { } oid)
                {
                    if (!orders.TryGetValue(oid, out var o) || o.PatientId != patientId) throw Invalid("lines", "The order does not belong to this patient");
                    if (o.Status != "ORDERED") throw new OpdConflict($"{o.ServiceName} ordered by Dr {o.DoctorName} is already {(o.Status == "BILLED" ? "billed" : "withdrawn")}");
                    if (l.ServiceId != o.ServiceId) throw Invalid("lines", $"{o.ServiceName}: the service does not match the doctor's order");
                    line.OrderId = oid;
                }
                var s = services.FirstOrDefault(x => x.Id == l.ServiceId) ?? throw Invalid("lines", "One of the services is not in the service master");
                if (!s.Active) throw Invalid("lines", $"{s.Name} is no longer offered");
                if (s.IsSystem) throw Invalid("lines", "Add consultations from the patient's visits");
                line.ServiceId = s.Id; line.ServiceCode = s.Code; line.ServiceName = s.Name; line.GroupCode = s.GroupCode;
                line.BasePrice = s.Price; line.PriceEditable = s.AllowPriceEdit; line.TaxPercent = s.GstPercent;
                line.DoctorRequirement = s.DoctorRequirement ?? "NONE";
                if (l.DoctorId is { } did)
                {
                    if (line.DoctorRequirement == "NONE") throw Invalid("lines", $"{s.Name} is not done by a doctor; remove the doctor");
                    if (!lineDoctors.TryGetValue(did, out var dn)) throw Invalid("lines", $"Choose the doctor for {s.Name} from the list");
                    line.DoctorId = did; line.DoctorName = dn;
                }
                else if (line.DoctorRequirement == "REQUIRED") throw Invalid("lines", $"Choose the doctor for {s.Name}");
                line.UnitPrice = tariffPrices.TryGetValue(s.Id, out var fixedPrice) ? fixedPrice : R2(s.Price * (100 - disc) / 100);
                if (s.AllowPriceEdit && l.Rate is { } rate)
                {
                    if (rate is < 0 or > 1000000) throw Invalid("lines", $"Check the rate for {s.Name}");
                    line.UnitPrice = R2(rate);
                }
            }
            line.Remarks = Clean(l.Remarks, 200);
            line.GrossAmount = R2(line.UnitPrice * line.Qty);
            q.Lines.Add(line);
        }
        // OP packages (changes 065, 066): what each holds, billed with it at ₹0 when the bill is saved; a consultation
        // in a department takes the doctor chosen on the bill (the token is issued with the bill).
        var pkgIds = q.Lines.Where(x => x.GroupCode == "OPPKG").Select(x => x.ServiceId).Distinct().ToArray();
        if (pkgIds.Length > 0)
        {
            var items = (await c.QueryAsync<PackageItemRow>(@"
                SELECT p.ServiceId AS PackageServiceId, s.ServiceId, s.Code, s.Name, s.GroupCode, r.Qty, s.Price, r.Price AS Share, r.DepartmentId, d.Name AS DepartmentName
                  FROM bill.Package p JOIN bill.PackageRule r ON r.PackageId = p.PackageId JOIN bill.Service s ON s.ServiceId = r.ServiceId
                  LEFT JOIN core.Department d ON d.DepartmentId = r.DepartmentId
                 WHERE p.ServiceId IN @pkgIds AND p.PackageType = 'OP' ORDER BY r.PackageRuleId", new { pkgIds }, tx)).ToLookup(x => x.PackageServiceId);
            var picks = lines.SelectMany(l => l.PackageDoctors ?? new()).Where(x => x.DoctorId is not null).Select(x => x.DoctorId!.Value).Distinct().ToArray();
            var pickDocs = picks.Length == 0 ? new Dictionary<int, (int DepartmentId, string Name)>() :
                (await c.QueryAsync<(int Id, int DepartmentId, string Name)>("SELECT DoctorId, DepartmentId, FullName FROM opd.Doctor WHERE DoctorId IN @picks AND FacilityId = @facilityId AND IsActive = 1",
                    new { picks, facilityId }, tx)).ToDictionary(x => x.Id, x => (x.DepartmentId, x.Name));
            for (var n = 0; n < q.Lines.Count; n++)
            {
                var ln = q.Lines[n];
                if (ln.GroupCode != "OPPKG") continue;
                if (ln.Qty != 1 && items[ln.ServiceId].Any(x => x.DepartmentId is not null)) throw Invalid("lines", $"{ln.ServiceName} has consultations: bill one at a time");
                ln.Included = items[ln.ServiceId].Select(x =>
                {
                    var it = new PackageItem { ServiceId = x.ServiceId, ServiceCode = x.Code, ServiceName = x.Name, GroupCode = x.GroupCode, Qty = x.Qty * ln.Qty, Price = x.Price, Share = x.Share };
                    if (x.DepartmentId is { } dep)
                    {
                        it.IsConsult = true; it.DepartmentId = dep; it.DepartmentName = x.DepartmentName; it.Price = 0;
                        it.ServiceName = $"Consultation, {x.DepartmentName}";
                        var pick = lines[n].PackageDoctors?.FirstOrDefault(p => p.DepartmentId == dep)?.DoctorId;
                        if (pick is { } did)
                        {
                            if (!pickDocs.TryGetValue(did, out var doc) || doc.DepartmentId != dep) throw Invalid("lines", $"Choose a {x.DepartmentName} doctor for {ln.ServiceName}");
                            it.DoctorId = did; it.DoctorName = doc.Name; it.ServiceName = $"Consultation, Dr {doc.Name} ({x.DepartmentName})";
                        }
                    }
                    return it;
                }).ToList();
                if (ln.Included.Count == 0) throw Invalid("lines", $"{ln.ServiceName} has no services in it yet (Packages, OP packages)");
            }
        }
        q.TariffSaving = q.Lines.Sum(x => Math.Max(0, R2((x.BasePrice - x.UnitPrice) * x.Qty)));

        q.GrossAmount = q.Lines.Sum(x => x.GrossAmount);
        // A discount typed on the lines wins over the bill-level discount.
        if (lines.Any(l => l.DiscountAmount is not null))
        {
            for (var n = 0; n < lines.Count; n++)
            {
                var ld = R2(lines[n].DiscountAmount ?? 0);
                if (ld < 0 || ld > q.Lines[n].GrossAmount) throw Invalid("lines", $"Check the discount on {q.Lines[n].ServiceName}");
                q.Lines[n].DiscountAmount = ld;
            }
            discountAmount = q.Lines.Sum(x => x.DiscountAmount);
            foreach (var ln in q.Lines) { ln.TaxAmount = R2((ln.GrossAmount - ln.DiscountAmount) * ln.TaxPercent / 100); ln.NetAmount = ln.GrossAmount - ln.DiscountAmount + ln.TaxAmount; }
            return Totals(q, discountAmount.Value, 0);
        }
        var d = R2(discountAmount ?? 0);
        if (d < 0) throw Invalid("discountAmount", "The discount cannot be negative");
        if (d > q.GrossAmount) throw Invalid("discountAmount", "The discount is more than the bill");
        // Spread the discount over the lines in proportion; the largest line takes the rounding difference.
        var biggest = q.Lines.IndexOf(q.Lines.OrderByDescending(x => x.GrossAmount).First());
        var left = d;
        for (var n = 0; n < q.Lines.Count; n++)
        {
            if (n == biggest) continue;
            var ln = q.Lines[n];
            var share = q.GrossAmount == 0 ? 0 : Math.Min(R2(d * ln.GrossAmount / q.GrossAmount), Math.Min(left, ln.GrossAmount));
            ln.DiscountAmount = share;
            left -= share;
        }
        q.Lines[biggest].DiscountAmount = Math.Min(left, q.Lines[biggest].GrossAmount);
        left -= q.Lines[biggest].DiscountAmount;
        foreach (var ln in q.Lines)
        {
            ln.TaxAmount = R2((ln.GrossAmount - ln.DiscountAmount) * ln.TaxPercent / 100);
            ln.NetAmount = ln.GrossAmount - ln.DiscountAmount + ln.TaxAmount;
        }
        return Totals(q, d, left);
    }

    private static Quote Totals(Quote q, decimal d, decimal left)
    {
        q.DiscountAmount = d - left;
        q.DiscountPercent = q.GrossAmount == 0 ? 0 : Math.Round(q.DiscountAmount * 100 / q.GrossAmount, 2);
        q.TaxAmount = q.Lines.Sum(x => x.TaxAmount);
        var exact = q.GrossAmount - q.DiscountAmount + q.TaxAmount;
        q.NetAmount = Math.Round(exact, 0, MidpointRounding.AwayFromZero);
        q.RoundOff = q.NetAmount - exact;
        return q;
    }

    public async Task<Quote> QuoteAsync(QuoteRequest b, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var p = await FindPatient(c, null, b.Uhid);
        var terms = await OpdTermsAsync(c, null, p);
        var (q, plan) = await PriceWithPlanAsync(c, null, facilityId, p.PatientId, b.TariffId, b.Lines, b.DiscountAmount, await OrgFeesAsync(c, null, terms), b.PlanEnrolmentId);
        ApplyTerms(q, terms);
        if (plan is not null && q.BillType != "CASH") throw Invalid("planEnrolmentId", "Health plan benefits are for self-pay bills");
        return q;
    }

    /// <summary>
    /// Prices the bill; with a health plan (change 090) the plan's free services and discounts go on the lines as line
    /// discounts. A plan's benefits are not combined with another discount.
    /// </summary>
    private async Task<(Quote Q, HealthPlanService.Applied? Plan)> PriceWithPlanAsync(SqlConnection c, IDbTransaction? tx, int facilityId, long patientId, int? tariffId,
        List<LineInput>? lines, decimal? discountAmount, Dictionary<int, (decimal New, decimal FollowUp)>? orgFees, long? planEnrolmentId)
    {
        var q = await PriceAsync(c, tx, facilityId, patientId, tariffId, lines, discountAmount, orgFees);
        if (planEnrolmentId is not { } eid) return (q, null);
        if ((discountAmount ?? 0) > 0 || lines!.Any(l => (l.DiscountAmount ?? 0) > 0))
            throw Invalid("planEnrolmentId", "A health plan's benefits cannot be combined with another discount. Remove the discount, or do not use the plan.");
        var plan = await HealthPlanService.ApplyAsync(c, tx, patientId, eid, q);
        if (plan.Total > 0)
            q = await PriceAsync(c, tx, facilityId, patientId, tariffId, lines!.Select((l, i) => l with { DiscountAmount = plan.LineAmounts[i] }).ToList(), null, orgFees);
        q.PlanEnrolmentId = plan.EnrolmentId; q.PlanNo = plan.EnrolmentNo; q.PlanName = plan.PlanName; q.PlanDiscount = q.DiscountAmount;
        q.PlanWallet = plan.WalletBalance; q.PlanLineAmounts = plan.LineAmounts;
        return (q, plan);
    }

    public async Task<decimal> DiscountLimitAsync(string username)
    {
        await using var c = await _db.OpenAsync();
        return await c.ExecuteScalarAsync<decimal?>(@"SELECT MAX(dl.MaxPercent) FROM sec.AppUser u
              JOIN sec.UserRole ur ON ur.UserId = u.UserId JOIN bill.DiscountLimit dl ON dl.RoleId = ur.RoleId WHERE u.Username = @username",
            new { username }) ?? 0m;
    }

    /// <summary>Doctors' orders not billed yet (visit dates from..to, default the last 7 days), for the billing counter.</summary>
    public async Task<List<OrderToBill>> OrdersToBillAsync(int facilityId, DateOnly? from, DateOnly? to, string? q)
    {
        var t = to ?? Today;
        var f = from ?? t.AddDays(-7);
        if (f > t) (f, t) = (t, f);
        if (t.DayNumber - f.DayNumber > 92) f = t.AddDays(-92);
        var term = Clean(q, 60);
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<OrderToBill>(@"
            SELECT o.OrderId, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName, p.GenderCode AS Gender, p.DateOfBirth AS Dob, p.Mobile, p.IsVip,
                   o.ServiceName, o.GroupCode, CAST(o.Qty AS int) AS Qty, o.Priority, o.Remarks, o.OrderedAt,
                   d.FullName AS DoctorName, dep.Name AS DepartmentName, v.VisitNo, v.VisitDate, v.TokenNo
              FROM emr.EncounterOrder o
              JOIN emr.Encounter e ON e.EncounterId = o.EncounterId
              JOIN opd.Visit v ON v.VisitId = e.VisitId
              JOIN opd.Doctor d ON d.DoctorId = e.DoctorId
              JOIN pat.Patient p ON p.PatientId = o.PatientId
              LEFT JOIN core.Department dep ON dep.DepartmentId = v.DepartmentId
             WHERE o.Status = 'ORDERED' AND e.FacilityId = @facilityId AND v.VisitDate BETWEEN @f AND @t
               AND (@term IS NULL OR p.Uhid = @term OR p.Mobile = @term OR CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) LIKE '%' + @term + '%')
             ORDER BY CASE WHEN EXISTS (SELECT 1 FROM emr.EncounterOrder u WHERE u.PatientId = o.PatientId AND u.Status = 'ORDERED' AND u.Priority = 'URGENT') THEN 0 ELSE 1 END,
                      v.VisitDate DESC, o.OrderedAt, o.OrderId",
            new { facilityId, f, t, term })).ToList();
    }

    public async Task<PatientBillingContext> ContextAsync(string? uhid, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var p = await FindPatient(c, null, uhid);
        var ctx = new PatientBillingContext
        {
            Uhid = p.Uhid, PatientName = p.Name, PayerType = p.PayerType, PayerId = p.PayerId, PayerName = p.PayerName, SchemeCode = p.SchemeCode,
            PayerTypeCode = p.PayerTypeCode, PayerTypeName = p.PayerTypeName
        };
        ctx.Admission = await CurrentAdmissionAsync(c, null, p.PatientId);
        var terms = await OpdTermsAsync(c, null, p);
        ctx.BillType = terms.BillType; ctx.BillTypeNote = terms.Note; ctx.CopayPercent = terms.CopayPercent;
        ctx.EmployeeNo = p.EmployeeCode; ctx.PolicyNo = p.PolicyNumber; ctx.MemberId = p.MemberId; ctx.PayerValidTill = p.ValidTill;
        ctx.MouEnd = terms.Rules?.MouEnd;
        // change 094: the registration fee due, and the referral letter in use
        ctx.Registration = await Hmis.Api.Patients.PatientService.RegistrationStatusAsync(c, null, p.PatientId, facilityId);
        if (terms.Letter is { } lt) { ctx.LetterNo = lt.LetterNo; ctx.LetterValidTill = lt.ValidTill; ctx.LetterCreditLeft = lt.CreditLeft; ctx.LetterCoversConsult = lt.CoversConsult; ctx.LetterCoversServices = lt.CoversServices; }
        var last = await c.QuerySingleOrDefaultAsync<LastVisitRow>(@"
            SELECT TOP 1 d.FullName AS DoctorName, v.VisitDate, v.Fee, (SELECT COUNT(*) FROM opd.Visit x WHERE x.PatientId = @pid AND x.Status <> 'CANCELLED') AS VisitCount
              FROM opd.Visit v JOIN opd.Doctor d ON d.DoctorId = v.DoctorId
             WHERE v.PatientId = @pid AND v.Status <> 'CANCELLED' AND v.BillStatus <> 'UNBILLED'
             ORDER BY v.VisitDate DESC, v.VisitId DESC", new { pid = p.PatientId });
        if (last is not null) { ctx.LastDoctorName = last.DoctorName; ctx.LastVisitDate = last.VisitDate; ctx.LastVisitFee = last.Fee; ctx.VisitCount = last.VisitCount; }
        if (p.PayerId is not null || p.SchemeCode is not null)
            ctx.SuggestedTariffId = await c.ExecuteScalarAsync<int?>(@"SELECT TOP 1 TariffId FROM bill.Tariff
                 WHERE FacilityId = @facilityId AND IsActive = 1 AND (ValidFrom IS NULL OR ValidFrom <= @today) AND (ValidTo IS NULL OR ValidTo >= @today)
                   AND ((@payerId IS NOT NULL AND PayerId = @payerId) OR (@scheme IS NOT NULL AND SchemeCode = @scheme))
                 ORDER BY ValidFrom DESC", new { facilityId, today = Today, payerId = p.PayerId, scheme = p.SchemeCode });
        ctx.UnbilledVisits = (await c.QueryAsync<UnbilledVisit>(@"
            SELECT v.VisitId, v.VisitNo, v.VisitDate, v.TokenNo, v.DoctorId, d.FullName AS DoctorName, dep.Name AS DepartmentName, v.VisitType, v.Fee
              FROM opd.Visit v JOIN opd.Doctor d ON d.DoctorId = v.DoctorId JOIN core.Department dep ON dep.DepartmentId = v.DepartmentId
             WHERE v.PatientId = @pid AND v.BillStatus = 'UNBILLED' AND v.Status <> 'CANCELLED' AND v.VisitDate >= @since
             ORDER BY v.VisitDate DESC, v.TokenNo", new { pid = p.PatientId, since = Today.AddDays(-7) })).ToList();
        ctx.PendingOrders = (await c.QueryAsync<PendingOrder>(@"
            SELECT o.OrderId, o.ServiceId, s.Code AS ServiceCode, o.ServiceName, o.GroupCode, CAST(o.Qty AS int) AS Qty, o.Priority, o.Remarks, o.OrderedAt,
                   e.DoctorId, d.FullName AS DoctorName, v.VisitNo
              FROM emr.EncounterOrder o
              JOIN emr.Encounter e ON e.EncounterId = o.EncounterId
              JOIN opd.Visit v ON v.VisitId = e.VisitId
              JOIN opd.Doctor d ON d.DoctorId = e.DoctorId
              JOIN bill.Service s ON s.ServiceId = o.ServiceId
             WHERE o.PatientId = @pid AND o.Status = 'ORDERED' AND o.OrderedAt >= @since
             ORDER BY o.OrderedAt DESC, o.OrderId", new { pid = p.PatientId, since = DateTime.UtcNow.AddDays(-30) })).ToList();
        ctx.DueBills = (await c.QueryAsync<BillDto>(BillSql + " WHERE b.PatientId = @pid AND b.Status = 'FINAL' AND b.DueAmount > 0 ORDER BY b.BillDate DESC",
            new { pid = p.PatientId })).ToList();
        ctx.TotalDue = ctx.DueBills.Sum(x => x.DueAmount);
        return ctx;
    }

    // ================================================================== bills

    private const string BillSql = @"
        SELECT b.BillId AS Id, b.BillNo, b.BillDate, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName,
               p.GenderCode AS Gender, p.DateOfBirth AS Dob, p.Mobile, b.TariffId, t.Name AS TariffName, py.Name AS PayerName, b.SchemeCode,
               b.ReferralType, b.ReferringDoctorId, rd.FullName AS ReferringDoctorName, b.ReferredBy, b.EmployeeNo, b.ClaimNo, b.PolicyNo, b.DiscountReasonCode,
               b.BillType, b.GrossAmount, b.DiscountAmount, b.TaxAmount, b.RoundOff, b.NetAmount, b.PaidAmount, b.CreditAmount, b.FreeAmount, b.DueAmount,
               b.DiscountReason, b.Status, b.CancelReason, b.CancelledAt, b.CancelledBy, b.Remarks, b.CreatedBy,
               (SELECT STRING_AGG(x.FullName, ', ') FROM (SELECT DISTINCT d.FullName FROM bill.BillLine bl JOIN opd.Doctor d ON d.DoctorId = bl.DoctorId
                  WHERE bl.BillId = b.BillId) x) AS DoctorNames
          FROM bill.Bill b
          JOIN pat.Patient p ON p.PatientId = b.PatientId
          LEFT JOIN bill.Tariff t ON t.TariffId = b.TariffId
          LEFT JOIN core.Payer py ON py.PayerId = b.PayerId
          LEFT JOIN opd.Doctor rd ON rd.DoctorId = b.ReferringDoctorId";

    private static async Task<BillDto> LoadBill(SqlConnection c, IDbTransaction? tx, long id)
    {
        var b = await c.QuerySingleOrDefaultAsync<BillDto>(BillSql + " WHERE b.BillId = @id", new { id }, tx) ?? throw new NotFound("Bill not found");
        b.Lines = (await c.QueryAsync<BillLineDto>(@"SELECT CAST(bl.[LineNo] AS int) AS [LineNo], bl.ServiceCode, bl.ServiceName, bl.DoctorId, d.FullName AS DoctorName, bl.Remarks, bl.VisitId, v.TokenNo, bl.Qty, bl.BasePrice, bl.UnitPrice,
                bl.GrossAmount, bl.DiscountAmount, bl.TaxPercent, bl.TaxAmount, bl.NetAmount
                FROM bill.BillLine bl LEFT JOIN opd.Doctor d ON d.DoctorId = bl.DoctorId LEFT JOIN opd.Visit v ON v.VisitId = bl.VisitId
               WHERE bl.BillId = @id ORDER BY bl.[LineNo]", new { id }, tx)).ToList();
        b.Payments = (await c.QueryAsync<PaymentDto>(@"SELECT PaymentId AS Id, ReceiptNo, Mode, Amount, Reference, CardType, BankName, TerminalId, ReceivedAt, ReceivedBy, Status
                FROM bill.Payment WHERE BillId = @id ORDER BY PaymentId", new { id }, tx)).ToList();
        return b;
    }

    public async Task<BillDto> BillAsync(long id)
    {
        await using var c = await _db.OpenAsync();
        return await LoadBill(c, null, id);
    }

    public async Task<IEnumerable<BillDto>> BillsAsync(int facilityId, DateOnly? from, DateOnly? to, string? q, string? status, bool dueOnly)
    {
        var f = from ?? Today;
        var t = to ?? f;
        var term = Clean(q, 60);
        var like = term is null ? null : "%" + term.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%";
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<BillDto>($@"SELECT TOP (500) * FROM ({BillSql}
             WHERE b.FacilityId = @facilityId
               AND CAST(DATEADD(MINUTE, @offset, b.BillDate) AS date) BETWEEN @f AND @t
               AND (@status IS NULL OR b.Status = @status) AND (@dueOnly = 0 OR (b.DueAmount > 0 AND b.Status = 'FINAL'))
               AND (@like IS NULL OR b.BillNo LIKE @like OR p.Uhid LIKE @like OR CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) LIKE @like)) x
             ORDER BY x.BillDate DESC",
            new { facilityId, offset = _utcOffsetMinutes, f, t, status = Clean(status, 10)?.ToUpperInvariant(), dueOnly = dueOnly ? 1 : 0, like });
    }

    /// <summary>Money received in a period, by payment mode and by user (for cash handover).</summary>
    public async Task<object> CollectionsAsync(int facilityId, DateOnly? from, DateOnly? to)
    {
        var f = from ?? Today;
        var t = to ?? f;
        await using var c = await _db.OpenAsync();
        var rows = await c.QueryAsync<CollectionRow>(@"
            SELECT pm.ReceivedBy, pm.Mode, pm.Status, SUM(pm.Amount) AS Amount, COUNT(*) AS Count
              FROM bill.Payment pm JOIN bill.Bill b ON b.BillId = pm.BillId
             WHERE b.FacilityId = @facilityId AND CAST(DATEADD(MINUTE, @offset, pm.ReceivedAt) AS date) BETWEEN @f AND @t
             GROUP BY pm.ReceivedBy, pm.Mode, pm.Status", new { facilityId, offset = _utcOffsetMinutes, f, t });
        return rows;
    }

    private static readonly string[] CardTypes = { "DEBIT", "CREDIT", "INTL", "PREPAID" };

    /// <summary>A payment row; for a card also the card type, bank and terminal (change 094).</summary>
    internal static Task InsertPaymentAsync(SqlConnection c, IDbTransaction tx, long billId, string receiptNo, PaymentInput pm, string by)
    {
        var mode = pm.Mode!.ToUpperInvariant();
        var card = mode == "CARD";
        var cardType = card ? pm.CardType?.Trim().ToUpperInvariant() : null;
        return c.ExecuteAsync(@"INSERT bill.Payment (BillId, ReceiptNo, Mode, Amount, Reference, ReceivedBy, CardType, BankName, TerminalId)
            VALUES (@billId, @receiptNo, @mode, @amount, @reference, @by, @cardType, @bank, @terminal)",
            new
            {
                billId, receiptNo, mode, amount = R2(pm.Amount), reference = Clean(pm.Reference, 60), by,
                cardType = CardTypes.Contains(cardType) ? cardType : null,
                bank = mode is "CARD" or "CHEQUE" or "NEFT" ? Clean(pm.BankName, 60) : null,
                terminal = card ? Clean(pm.TerminalId, 20) : null
            }, tx);
    }

    private static void CheckPayments(List<PaymentInput> payments)
    {
        foreach (var pm in payments)
        {
            var mode = (pm.Mode ?? "").ToUpperInvariant();
            if (!PayModes.Contains(mode)) throw Invalid("payments", "Choose cash, card, UPI, cheque or bank transfer");
            if (pm.Amount <= 0) throw Invalid("payments", "Each payment must be more than zero");
            if (mode != "CASH" && Clean(pm.Reference, 60) is null)
                throw Invalid("payments", mode switch
                {
                    "CARD" => "Enter the card's last 4 digits or the approval code",
                    "UPI" => "Enter the UPI transaction reference",
                    "CHEQUE" => "Enter the cheque number and bank",
                    _ => "Enter the bank transfer reference (UTR)"
                });
        }
    }

    internal const string CurrentAdmissionSql = @"SELECT TOP 1 a.AdmissionId, a.IpNo, a.AdmittedAt, w.Name AS WardName, bd.Code AS BedCode, d.FullName AS DoctorName
          FROM ipd.Admission a LEFT JOIN ipd.AdmissionBed ab ON ab.AdmissionId = a.AdmissionId AND ab.ToAt IS NULL LEFT JOIN ipd.Bed bd ON bd.BedId = ab.BedId
          LEFT JOIN ipd.Room r ON r.RoomId = bd.RoomId LEFT JOIN ipd.Ward w ON w.WardId = r.WardId LEFT JOIN opd.Doctor d ON d.DoctorId = a.DoctorId
         WHERE a.PatientId = @pid AND a.Status = 'ADMITTED' ORDER BY a.AdmittedAt DESC";
    /// <summary>The patient's open admission, if they are in the hospital now (change 040).</summary>
    private static async Task<CurrentAdmission?> CurrentAdmissionAsync(SqlConnection c, IDbTransaction? tx, long pid)
    {
        try { return await c.QuerySingleOrDefaultAsync<CurrentAdmission>(CurrentAdmissionSql, new { pid }, tx); }
        catch (SqlException ex) when (ex.Number == 208) { return null; }   // in-patient tables not there yet
    }

    public async Task<BillDto> CreateBillAsync(BillRequest b, int facilityId, string by)
    {
        var payments = b.Payments ?? new List<PaymentInput>();
        CheckPayments(payments);
        await using var c = await _db.OpenAsync();
        var p = await FindPatient(c, null, b.Uhid);
        var limit = await c.ExecuteScalarAsync<decimal?>(@"SELECT MAX(dl.MaxPercent) FROM sec.AppUser u
              JOIN sec.UserRole ur ON ur.UserId = u.UserId JOIN bill.DiscountLimit dl ON dl.RoleId = ur.RoleId WHERE u.Username = @by", new { by }) ?? 0m;

        await using var tx = await c.BeginTransactionAsync();
        // An admitted patient's charges belong on the IP bill. Until IP Billing exists the OP bill is allowed, with a reason (change 040).
        var admission = await CurrentAdmissionAsync(c, tx, p.PatientId);
        var inpatientReason = admission is null ? null : Clean(b.InpatientReason, 200);
        if (admission is not null && inpatientReason is null)
            throw new OpdConflict($"{p.Name} is admitted now ({admission.IpNo}{(admission.WardName is null ? "" : ", " + admission.WardName)}{(admission.BedCode is null ? "" : " bed " + admission.BedCode)}). Give the reason for an OP bill.");
        var terms = await OpdTermsAsync(c, tx, p);
        var (q, plan) = await PriceWithPlanAsync(c, tx, facilityId, p.PatientId, b.TariffId, b.Lines, b.DiscountAmount, await OrgFeesAsync(c, tx, terms), b.PlanEnrolmentId);
        ApplyTerms(q, terms);
        if (plan is not null && q.BillType != "CASH") throw Invalid("planEnrolmentId", "Health plan benefits are for self-pay bills");
        var walletAmount = R2(b.PlanWalletAmount ?? 0);
        if (walletAmount < 0) throw Invalid("planWalletAmount", "Enter the amount from the plan wallet");
        if (walletAmount > 0 && plan is null) throw Invalid("planWalletAmount", "Choose the plan whose wallet pays");
        if (walletAmount > 0 && walletAmount > plan!.WalletBalance) throw Invalid("planWalletAmount", $"The plan wallet has ₹{plan.WalletBalance:0.00}");
        if (walletAmount > q.NetAmount) throw Invalid("planWalletAmount", "The wallet pays more than the bill");
        var reasonCode = Clean(b.DiscountReasonCode, 20)?.ToUpperInvariant();
        if (reasonCode is not null && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = 'DISC_REASON' AND Code = @reasonCode AND IsActive = 1",
                new { reasonCode }, tx) == 0) throw Invalid("discountReasonCode", "Choose the discount reason from the list");
        var reason = Clean(b.DiscountReason, 200)
                     ?? (reasonCode is null ? null : await c.ExecuteScalarAsync<string?>("SELECT Name FROM core.LookupValue WHERE TypeCode = 'DISC_REASON' AND Code = @reasonCode", new { reasonCode }, tx));
        if (plan is not null && q.DiscountAmount > 0) { reason = $"Health plan {plan.EnrolmentNo} · {plan.PlanName}"; reasonCode = null; }
        if (q.DiscountAmount > 0 && reason is null) throw Invalid("discountReason", "Give the reason for the discount");
        if (q.DiscountAmount == 0) { reason = null; reasonCode = null; }

        var referral = Clean(b.ReferralType, 10)?.ToUpperInvariant();
        if (referral is not (null or "SELF" or "INSIDE" or "OUTSIDE")) throw Invalid("referralType", "Choose self, our doctor or outside doctor");
        int? refDoctor = referral == "INSIDE" ? b.ReferringDoctorId : null;
        var referredBy = referral == "OUTSIDE" ? Clean(b.ReferredBy, 100) : null;
        if (referral == "INSIDE" && (refDoctor is null || await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM opd.Doctor WHERE DoctorId = @refDoctor AND FacilityId = @facilityId",
                new { refDoctor, facilityId }, tx) == 0)) throw Invalid("referringDoctorId", "Choose the referring doctor");
        if (referral == "OUTSIDE" && referredBy is null) throw Invalid("referredBy", "Enter the outside doctor or clinic");
        var employeeNo = Clean(b.EmployeeNo, 30); var claimNo = Clean(b.ClaimNo, 50); var policyNo = Clean(b.PolicyNo, 50);
        if (q.BillType == "CASH") { claimNo = null; }

        long? requestId = null;
        if (plan is null && q.DiscountPercent > limit)   // a plan's benefits need no approval: the plan sets them (change 090)
        {
            if (b.DiscountRequestId is not { } rid)
                throw new OpdConflict($"A discount of {q.DiscountPercent:0.##}% is above your limit of {limit:0.##}%. Send it for approval.");
            var req = await c.QuerySingleOrDefaultAsync<DiscountRequestDto>(@"SELECT r.RequestId AS Id, p.Uhid, r.TariffId, r.GrossAmount, r.DiscountAmount,
                    r.Status, r.ApprovedAmount FROM bill.DiscountRequest r JOIN pat.Patient p ON p.PatientId = r.PatientId
                  WHERE r.RequestId = @rid AND r.FacilityId = @facilityId AND r.AdmissionId IS NULL", new { rid, facilityId }, tx)
                      ?? throw Invalid("discountRequestId", "Approval not found");
            if (req.Status != "APPROVED") throw new OpdConflict(req.Status == "PENDING" ? "The discount is still waiting for approval" : $"The discount request is {req.Status.ToLowerInvariant()}");
            if (req.Uhid != p.Uhid || req.TariffId != q.TariffId || Math.Abs(req.GrossAmount - q.GrossAmount) > 0.01m)
                throw new OpdConflict("The bill has changed since the discount was approved. Send it for approval again.");
            if (q.DiscountAmount > (req.ApprovedAmount ?? 0)) throw new OpdConflict($"The approved discount is {req.ApprovedAmount:0.00}. Lower the discount.");
            requestId = rid;
        }

        // The split comes from the patient's payer (ApplyTerms): Cash = the patient pays all, Credit = the organisation pays
        // all but the co-payment, Free = nobody pays. What the screen sent as a credit amount is not used.
        var paid = payments.Sum(x => R2(x.Amount)) + walletAmount;
        var credit = q.CreditAmount;
        var free = q.FreeAmount;
        if (q.BillType == "FREE" && payments.Count > 0) throw Invalid("payments", $"This is a free bill for {q.PayerName}. Nothing is collected.");
        var due = q.NetAmount - free - credit - paid;
        if (due < 0) throw Invalid("payments", q.BillType == "CREDIT"
            ? $"The patient pays only ₹{q.PatientAmount:0.00}; {q.PayerName} pays ₹{credit:0.00}"
            : "The payments are more than the bill");
        var remarks = Clean(b.Remarks, 250);
        if (due > 0 && !(b.AllowDue ?? false)) throw Invalid("payments", $"₹{due:0.00} is not paid. Collect it, or mark it as due with a remark.");
        if (due > 0 && remarks is null) throw Invalid("remarks", "Say why the balance is left due");

        var fy = FinancialYear;
        var billNo = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "BILL");
        var billId = await c.ExecuteScalarAsync<long>(@"
            INSERT bill.Bill (BillNo, FacilityId, PatientId, TariffId, PayerId, SchemeCode, PayerTypeCode, BillType, GrossAmount, DiscountAmount, TaxAmount, RoundOff, NetAmount,
                              PaidAmount, CreditAmount, FreeAmount, DueAmount, DiscountReason, DiscountReasonCode, DiscountRequestId, Remarks,
                              ReferralType, ReferringDoctorId, ReferredBy, EmployeeNo, ClaimNo, PolicyNo, CreatedBy, AdmissionId, InpatientReason, LetterId)
            OUTPUT INSERTED.BillId
            VALUES (@billNo, @facilityId, @pid, @tariffId, @payerId, @scheme, @payerTypeCode, @billType, @gross, @disc, @tax, @round, @net, @paid, @credit, @free, @due, @reason, @reasonCode, @requestId, @remarks,
                    @referral, @refDoctor, @referredBy, @employeeNo, @claimNo, @policyNo, @by, @admissionId, @inpatientReason, @letterId)",
            new
            {
                billNo, facilityId, pid = p.PatientId, tariffId = q.TariffId, payerId = q.PayerId, scheme = q.SchemeCode, payerTypeCode = p.PayerTypeCode ?? p.PayerType, billType = q.BillType, gross = q.GrossAmount,
                disc = q.DiscountAmount, tax = q.TaxAmount, round = q.RoundOff, net = q.NetAmount, paid, credit, free, due, reason, reasonCode, requestId, remarks,
                referral, refDoctor, referredBy, employeeNo, claimNo, policyNo, by, admissionId = admission?.AdmissionId, inpatientReason,
                letterId = credit > 0 ? q.LetterId : null
            }, tx);
        // Consultations billed without a token: make the OPD visit and token now, in the same transaction.
        foreach (var ln in q.Lines.Where(x => x.ConsultDoctorId is not null))
        {
            var ccat = OpdService.Category(ln.ConsultCategory);
            var (doc, vt) = await OpdService.WalkInQuote(c, tx, p.PatientId, ln.ConsultDoctorId!.Value, facilityId, Today, ccat);
            var (visitId, _) = await OpdService.CreateWalkIn(c, tx, p.PatientId, p.Uhid, doc, vt, facilityId, Today, by, ccat);
            ln.VisitId = visitId;
        }
        // An OP package's services follow it on the bill at ₹0, so the lab (and the record) gets each of them (change 065).
        // Each carries its share of what was charged for the package, in proportion to its price in the package (change 066);
        // a consultation gets its token now, with the doctor chosen.
        var saved = new List<QuoteLine>();
        foreach (var ln in q.Lines)
        {
            saved.Add(ln);
            var inc = ln.Included ?? new();
            if (inc.Count == 0) continue;
            var pkgNo = saved.Count;
            var weights = inc.Select(it => (it.Share ?? it.Price) * (it.IsConsult ? 1 : it.Qty)).ToList();
            var total = weights.Sum();
            var left = ln.NetAmount;
            for (var k = 0; k < inc.Count; k++)
            {
                var it = inc[k];
                var share = k == inc.Count - 1 ? left : total == 0 ? R2(ln.NetAmount / inc.Count) : R2(ln.NetAmount * weights[k] / total);
                left -= share;
                var item = new QuoteLine { ServiceId = it.ServiceId, ServiceCode = it.ServiceCode, ServiceName = it.ServiceName, GroupCode = it.GroupCode, Qty = it.Qty,
                    BasePrice = it.Price, UnitPrice = 0, DoctorRequirement = "NONE", Remarks = $"In package {ln.ServiceName}", PackageLineNo = pkgNo, PackageShare = share };
                if (it.IsConsult)
                {
                    if (it.DoctorId is not { } did) throw Invalid("lines", $"Choose the {it.DepartmentName} doctor for {ln.ServiceName}");
                    var (doc, vt) = await OpdService.WalkInQuote(c, tx, p.PatientId, did, facilityId, Today);
                    var (visitId, _) = await OpdService.CreateWalkIn(c, tx, p.PatientId, p.Uhid, doc, vt, facilityId, Today, by);
                    item.VisitId = visitId; item.DoctorId = did; item.DoctorName = doc.Name; item.Qty = 1;
                }
                saved.Add(item);
            }
        }
        if (saved.Count > 400) throw Invalid("lines", "Too many lines on one bill once the packages are opened out");
        var lineNo = 0;
        foreach (var ln in saved)
            await c.ExecuteAsync(@"INSERT bill.BillLine (BillId, [LineNo], ServiceId, ServiceCode, ServiceName, DoctorId, VisitId, OrderId, Qty, UnitPrice, BasePrice,
                    GrossAmount, DiscountAmount, TaxPercent, TaxAmount, NetAmount, Remarks, PackageLineNo, PackageShare)
                VALUES (@billId, @lineNo, @ServiceId, @ServiceCode, @ServiceName, @DoctorId, @VisitId, @OrderId, @Qty, @UnitPrice, @BasePrice,
                    @GrossAmount, @DiscountAmount, @TaxPercent, @TaxAmount, @NetAmount, @Remarks, @PackageLineNo, @PackageShare)",
                new
                {
                    billId, lineNo = ++lineNo, ln.ServiceId, ln.ServiceCode, ln.ServiceName, ln.DoctorId, ln.VisitId, ln.OrderId, ln.Qty, ln.UnitPrice, ln.BasePrice,
                    ln.GrossAmount, ln.DiscountAmount, ln.TaxPercent, ln.TaxAmount, ln.NetAmount, ln.Remarks, PackageLineNo = (short?)ln.PackageLineNo, ln.PackageShare
                }, tx);
        string? receiptNo = null;
        if (payments.Count > 0 || walletAmount > 0)
        {
            receiptNo = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "RECEIPT");
            foreach (var pm in payments)
                await InsertPaymentAsync(c, tx, billId, receiptNo, pm, by);
        }
        if (plan is not null) await HealthPlanService.RecordAsync(c, tx, plan, billId, p.PatientId, q.Lines, walletAmount, receiptNo, by);   // change 090
        var visitIds = saved.Where(x => x.VisitId is not null).Select(x => x.VisitId!.Value).ToArray();
        if (visitIds.Length > 0)
        {
            var n = await c.ExecuteAsync("UPDATE opd.Visit SET BillStatus = 'BILLED', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE VisitId IN @visitIds AND BillStatus = 'UNBILLED'",
                new { visitIds, by }, tx);
            if (n != visitIds.Length) throw new OpdConflict("A consultation on this bill was billed by someone else just now. Refresh and try again.");
        }
        var billedOrders = q.Lines.Where(x => x.OrderId is not null).Select(x => x.OrderId!.Value).ToArray();
        if (billedOrders.Length > 0)
        {
            var n = await c.ExecuteAsync("UPDATE emr.EncounterOrder SET Status = 'BILLED', BillId = @billId WHERE OrderId IN @billedOrders AND Status = 'ORDERED'",
                new { billId, billedOrders }, tx);
            if (n != billedOrders.Length) throw new OpdConflict("A doctor's order on this bill was billed or withdrawn just now. Refresh and try again.");
        }
        // Each billed lab test becomes a lab request (sample collection, then results).
        await Lab.LabService.CreateOrdersForBill(c, tx, billId, facilityId, p.PatientId, saved, refDoctor);
        await Radiology.RadService.CreateForBill(c, tx, billId, facilityId, p.PatientId, saved, refDoctor);
        await BloodBank.BbService.CreateForBill(c, tx, billId, facilityId, p.PatientId, saved, by, _utcOffsetMinutes);   // blood components reach the blood centre
        if (requestId is not null)
        {
            var used = await c.ExecuteAsync("UPDATE bill.DiscountRequest SET Status = 'USED', BillId = @billId WHERE RequestId = @requestId AND Status = 'APPROVED'",
                new { billId, requestId }, tx);
            if (used == 0) throw new OpdConflict("This approval has already been used on another bill");
        }
        await Audit(c, tx, "Bill", billNo, "C", null, new { billNo, uhid = p.Uhid, q.BillType, q.PayerName, q.TariffName, q.GrossAmount, q.DiscountAmount, q.NetAmount, paid, credit, free, due }, by);
        await tx.CommitAsync();
        return await LoadBill(c, null, billId);
    }

    public async Task<BillDto> CollectAsync(long id, CollectRequest b, int facilityId, string by)
    {
        var payments = b.Payments ?? new List<PaymentInput>();
        if (payments.Count == 0) throw Invalid("payments", "Enter the amount received");
        CheckPayments(payments);
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var bill = await c.QuerySingleOrDefaultAsync<BillStateRow>(@"SELECT BillId AS Id, BillNo, Status, DueAmount, PaidAmount, NetAmount
              FROM bill.Bill WITH (UPDLOCK) WHERE BillId = @id AND FacilityId = @facilityId", new { id, facilityId }, tx) ?? throw new NotFound("Bill not found");
        if (bill.Status != "FINAL") throw new OpdConflict("This bill is cancelled");
        var sum = payments.Sum(x => R2(x.Amount));
        if (sum > bill.DueAmount) throw Invalid("payments", $"Only ₹{bill.DueAmount:0.00} is due on this bill");
        var fy = FinancialYear;
        var receiptNo = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, "RECEIPT");
        foreach (var pm in payments)
            await InsertPaymentAsync(c, tx, id, receiptNo, pm, by);
        await c.ExecuteAsync("UPDATE bill.Bill SET PaidAmount = PaidAmount + @sum, DueAmount = DueAmount - @sum WHERE BillId = @id", new { sum, id }, tx);
        await Audit(c, tx, "Bill", bill.BillNo, "U", null, new { collected = sum, receiptNo }, by, "Due collected");
        await tx.CommitAsync();
        return await LoadBill(c, null, id);
    }

    public async Task<BillDto> CancelBillAsync(long id, string? reason, int facilityId, string by)
    {
        var why = Clean(reason, 200);
        if (why is null || why.Length < 3) throw Invalid("reason", "Give the reason for cancelling the bill");
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var bill = await c.QuerySingleOrDefaultAsync<BillStateRow>(@"SELECT BillId AS Id, BillNo, Status, DueAmount, PaidAmount, NetAmount
              FROM bill.Bill WITH (UPDLOCK) WHERE BillId = @id AND FacilityId = @facilityId", new { id, facilityId }, tx) ?? throw new NotFound("Bill not found");
        if (bill.Status != "FINAL") throw new OpdConflict("This bill is already cancelled");
        var kind = await c.ExecuteScalarAsync<string>("SELECT BillKind FROM bill.Bill WHERE BillId = @id", new { id }, tx);
        if (kind == "IP") throw new OpdConflict("This is an in-patient final bill. Cancel it from the patient's IP account.");
        if (kind == "PH") throw new OpdConflict("This is a pharmacy bill for medicines already issued, so it cannot be cancelled here.");
        await c.ExecuteAsync(@"UPDATE bill.Bill SET Status = 'CANCELLED', CancelReason = @why, CancelledAt = SYSUTCDATETIME(), CancelledBy = @by WHERE BillId = @id;
            UPDATE bill.Payment SET Status = 'CANCELLED' WHERE BillId = @id;
            UPDATE opd.Visit SET BillStatus = 'UNBILLED', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
             WHERE VisitId IN (SELECT VisitId FROM bill.BillLine WHERE BillId = @id AND VisitId IS NOT NULL) AND BillStatus = 'BILLED';
            UPDATE emr.EncounterOrder SET Status = 'ORDERED', BillId = NULL WHERE BillId = @id AND Status = 'BILLED';",
            new { why, by, id }, tx);
        await FrontMoneyService.AfterBillCancelAsync(c, tx, id, why, by);   // change 087: back to the advance, or a refund to approve
        await HealthPlanService.AfterBillCancelAsync(c, tx, id, by);        // change 090: plan benefits and wallet money given back
        await Lab.LabService.CancelOrdersForBill(c, tx, id, by);
        await Radiology.RadService.CancelForBill(c, tx, id, by);
        await BloodBank.BbService.CancelForBill(c, tx, id, by);
        await Audit(c, tx, "Bill", bill.BillNo, "U", new { status = "FINAL" }, new { status = "CANCELLED", refund = bill.PaidAmount }, by, why);
        await tx.CommitAsync();
        return await LoadBill(c, null, id);
    }

    // ================================================================== discount approval

    private const string RequestSql = @"
        SELECT r.RequestId AS Id, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName, r.TariffId, r.GrossAmount,
               r.DiscountAmount, r.DiscountPercent, r.Reason, r.Status, r.ApprovedAmount, r.RequestedBy, r.RequestedAt, r.DecidedBy, r.DecidedAt,
               r.DecisionNote, r.BillId, r.LinesJson, r.AdmissionId, adm.IpNo
          FROM bill.DiscountRequest r JOIN pat.Patient p ON p.PatientId = r.PatientId
          LEFT JOIN ipd.Admission adm ON adm.AdmissionId = r.AdmissionId";

    public async Task<DiscountRequestDto> RequestDiscountAsync(DiscountRequestInput b, int facilityId, string by)
    {
        var reason = Clean(b.Reason, 200);
        if (reason is null || reason.Length < 3) throw Invalid("discountReason", "Give the reason for the discount");
        await using var c = await _db.OpenAsync();
        var p = await FindPatient(c, null, b.Uhid);
        var terms = await OpdTermsAsync(c, null, p);
        var q = await PriceAsync(c, null, facilityId, p.PatientId, b.TariffId, b.Lines, b.DiscountAmount, await OrgFeesAsync(c, null, terms));
        ApplyTerms(q, terms);
        if (q.BillType == "FREE") throw Invalid("discountAmount", "A free bill needs no discount");
        if (q.DiscountAmount <= 0) throw Invalid("discountAmount", "Enter the discount to be approved");
        // One open request per patient: a new one replaces the old.
        await c.ExecuteAsync("UPDATE bill.DiscountRequest SET Status = 'WITHDRAWN' WHERE PatientId = @pid AND Status IN ('PENDING', 'APPROVED') AND RequestedBy = @by AND AdmissionId IS NULL",
            new { pid = p.PatientId, by });
        var id = await c.ExecuteScalarAsync<long>(@"INSERT bill.DiscountRequest (FacilityId, PatientId, TariffId, GrossAmount, DiscountAmount, DiscountPercent, Reason, LinesJson, RequestedBy)
            OUTPUT INSERTED.RequestId VALUES (@facilityId, @pid, @tariffId, @gross, @disc, @pct, @reason, @lines, @by)",
            new
            {
                facilityId, pid = p.PatientId, tariffId = q.TariffId, gross = q.GrossAmount, disc = q.DiscountAmount, pct = q.DiscountPercent, reason,
                lines = JsonSerializer.Serialize(q.Lines.Select(x => new { x.ServiceName, x.Qty, x.UnitPrice, x.GrossAmount }), Json), by
            });
        return await c.QuerySingleAsync<DiscountRequestDto>(RequestSql + " WHERE r.RequestId = @id", new { id });
    }

    public async Task<IEnumerable<DiscountRequestDto>> DiscountRequestsAsync(int facilityId, string? status, string? requestedBy)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<DiscountRequestDto>(RequestSql + @"
             WHERE r.FacilityId = @facilityId AND (@status IS NULL OR r.Status = @status) AND (@requestedBy IS NULL OR r.RequestedBy = @requestedBy)
               AND r.RequestedAt >= DATEADD(DAY, -7, SYSUTCDATETIME())
             ORDER BY r.RequestedAt DESC", new { facilityId, status = Clean(status, 10)?.ToUpperInvariant(), requestedBy });
    }

    public async Task<DiscountRequestDto> DiscountRequestAsync(long id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QuerySingleOrDefaultAsync<DiscountRequestDto>(RequestSql + " WHERE r.RequestId = @id AND r.FacilityId = @facilityId", new { id, facilityId })
               ?? throw new NotFound("Discount request not found");
    }

    public async Task<DiscountRequestDto> DecideAsync(long id, DiscountDecision d, int facilityId, string by)
    {
        await using var c = await _db.OpenAsync();
        var r = await c.QuerySingleOrDefaultAsync<DiscountRequestDto>(RequestSql + " WHERE r.RequestId = @id AND r.FacilityId = @facilityId", new { id, facilityId })
                ?? throw new NotFound("Discount request not found");
        if (r.Status != "PENDING") throw new OpdConflict($"This request is already {r.Status.ToLowerInvariant()}");
        if (string.Equals(r.RequestedBy, by, StringComparison.OrdinalIgnoreCase)) throw new OpdConflict("You cannot approve your own discount request");
        var note = Clean(d.Note, 200);
        decimal? amount = null;
        if (d.Approve)
        {
            amount = R2(d.ApprovedAmount ?? r.DiscountAmount);
            if (amount <= 0 || amount > r.DiscountAmount) throw Invalid("approvedAmount", $"Approve between ₹1 and ₹{r.DiscountAmount:0.00}");
        }
        else if (note is null) throw Invalid("note", "Say why the discount is not approved");
        var n = await c.ExecuteAsync(@"UPDATE bill.DiscountRequest SET Status = @status, ApprovedAmount = @amount, DecidedBy = @by, DecidedAt = SYSUTCDATETIME(),
                DecisionNote = @note WHERE RequestId = @id AND Status = 'PENDING'", new { status = d.Approve ? "APPROVED" : "REJECTED", amount, by, note, id });
        if (n == 0) throw new OpdConflict("Someone else has just decided this request");
        await Audit(c, null, "DiscountRequest", id.ToString(), "U", new { status = "PENDING" }, new { status = d.Approve ? "APPROVED" : "REJECTED", amount }, by, note);
        return await c.QuerySingleAsync<DiscountRequestDto>(RequestSql + " WHERE r.RequestId = @id", new { id });
    }

    public async Task WithdrawAsync(long id, string by)
    {
        await using var c = await _db.OpenAsync();
        await c.ExecuteAsync("UPDATE bill.DiscountRequest SET Status = 'WITHDRAWN' WHERE RequestId = @id AND Status IN ('PENDING', 'APPROVED') AND RequestedBy = @by", new { id, by });
    }
}

internal sealed class CollectionRow
{
    public string ReceivedBy { get; set; } = "";
    public string Mode { get; set; } = "";
    public string Status { get; set; } = "";
    public decimal Amount { get; set; }
    public int Count { get; set; }
}
