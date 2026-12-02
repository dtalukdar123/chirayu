using System.Data;
using System.Globalization;
using Dapper;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Billing;

/// <summary>Service master: details, investigation set-up, turnaround targets, billing options, ward-class rates and consumables.</summary>
public sealed partial class BillingService
{
    private const string ServiceSql = @"
        SELECT s.ServiceId AS Id, s.Code, s.Name, s.DisplayName, s.SearchWords, s.GroupCode, g.Name AS GroupName, s.ServiceTypeId, st.Name AS ServiceTypeName,
               s.DepartmentId, dep.Name AS DepartmentName, s.DoctorRequirement, s.IsPackage, s.IsSurgery, s.GenderApplicable,
               CAST(s.AgeMinYears AS int) AS AgeMinYears, CAST(s.AgeMaxYears AS int) AS AgeMaxYears, s.Instructions, s.IsActive AS Active,
               s.ReportFormatCode, s.SampleTypeCode, s.ContainerCode, s.SampleVolume, s.PerformedAt, s.OutsourceLab, s.DoubleEntry,
               CAST(s.ApprovalsRequired AS int) AS ApprovalsRequired, s.IsConfidential, s.ResultValidDays, s.NeedsConsent, s.PatientPreparation,
               s.TatCollectMin, s.TatReceiveMin, s.TatReportMin, s.TatApproveMin, s.StatCollectMin, s.StatReceiveMin, s.StatReportMin, s.StatApproveMin,
               s.Price, s.GstPercent, s.SacCode, s.AllowPriceEdit, s.AllowZeroRate, s.IsAdminCharge, s.ChargeUnit, s.DurationMinutes, s.AutoPost,
               s.BillHeadCode, s.DoctorShareType, s.DoctorShareValue, s.ReferralSharePercent, s.ShowOnline, s.IsSystem, s.UpdatedAt, s.UpdatedBy
          FROM bill.Service s
          LEFT JOIN core.LookupValue g ON g.TypeCode = 'SERVICE_GROUP' AND g.Code = s.GroupCode
          LEFT JOIN bill.ServiceType st ON st.ServiceTypeId = s.ServiceTypeId
          LEFT JOIN core.Department dep ON dep.DepartmentId = s.DepartmentId";

    private static readonly string[] DoctorReqs = { "NONE", "OPTIONAL", "REQUIRED" };
    private static readonly string[] Genders = { "A", "M", "F" };
    private static readonly string[] ChargeUnits = { "EACH", "HOUR", "DAY" };
    private static readonly string[] ShareTypes = { "NONE", "PERCENT", "AMOUNT" };

    public async Task<IEnumerable<ServiceDto>> ServicesAsync(int facilityId, string? q, string? group, int? typeId, bool includeInactive, int limit, bool withRates = false)
    {
        var term = Clean(q, 60);
        var like = term is null ? null : "%" + term.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%";
        await using var c = await _db.OpenAsync();
        var list = (await c.QueryAsync<ServiceDto>($@"SELECT TOP ({Math.Clamp(limit, 1, 5000)}) * FROM ({ServiceSql}
             WHERE s.FacilityId = @facilityId AND (@all = 1 OR s.IsActive = 1) AND (@group IS NULL OR s.GroupCode = @group)
               AND (@typeId IS NULL OR s.ServiceTypeId = @typeId)
               AND (@like IS NULL OR s.Name LIKE @like OR s.Code LIKE @like OR s.DisplayName LIKE @like OR s.SearchWords LIKE @like)) x ORDER BY x.Name",
            new { facilityId, all = includeInactive ? 1 : 0, group = Clean(group, 20), typeId, like })).ToList();
        if (withRates && list.Count > 0)
        {
            // In chunks: SQL Server takes at most 2,100 parameters per command.
            var all = new List<(int ServiceId, string WardClassCode, decimal? Price, decimal? DoctorShareValue)>();
            foreach (var ids in list.Select(x => x.Id).Chunk(1000))
                all.AddRange(await c.QueryAsync<(int ServiceId, string WardClassCode, decimal? Price, decimal? DoctorShareValue)>(
                    "SELECT ServiceId, WardClassCode, Price, DoctorShareValue FROM bill.ServiceRate WHERE ServiceId IN @ids", new { ids }));
            var rates = all.ToLookup(r => r.ServiceId);
            foreach (var s in list)
                s.Rates = rates[s.Id].Select(r => new ServiceRateDto { WardClassCode = r.WardClassCode, Price = r.Price, DoctorShareValue = r.DoctorShareValue }).ToList();
        }
        return list;
    }

    public async Task<ServiceDto> ServiceAsync(int id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await ServiceAsync(c, null, id, facilityId);
    }

    private static async Task<ServiceDto> ServiceAsync(SqlConnection c, IDbTransaction? tx, int id, int facilityId)
    {
        var s = await c.QuerySingleOrDefaultAsync<ServiceDto>(ServiceSql + " WHERE s.ServiceId = @id AND s.FacilityId = @facilityId", new { id, facilityId }, tx)
                ?? throw new NotFound("Service not found");
        s.Rates = (await c.QueryAsync<ServiceRateDto>(@"SELECT r.WardClassCode, r.Price, r.DoctorShareValue FROM bill.ServiceRate r
                LEFT JOIN core.LookupValue w ON w.TypeCode = 'WARD_CLASS' AND w.Code = r.WardClassCode
                WHERE r.ServiceId = @id ORDER BY w.SortOrder", new { id }, tx)).ToList();
        s.Consumables = (await c.QueryAsync<ServiceConsumableDto>(
            "SELECT ItemName, Qty, IsBillable FROM bill.ServiceConsumable WHERE ServiceId = @id ORDER BY [LineNo]", new { id }, tx)).ToList();
        return s;
    }

    /// <summary>Checks and normalises one service. Fields left null keep their stored value when `old` is given.</summary>
    private async Task<(Dictionary<string, object?> Values, Dictionary<string, string[]> Errors)> ReadService(SqlConnection c, ServiceFields b, ServiceDto? old, int facilityId)
    {
        var e = new Dictionary<string, string[]>();
        void Err(string k, string m) { if (!e.ContainsKey(k)) e[k] = new[] { m }; }
        T Pick<T>(T? v, T? o, T d) where T : struct => v ?? o ?? d;
        string? PickS(string? v, string? o, int max) => v is null ? o : Clean(v, max);

        var name = PickS(b.Name, old?.Name, 150);
        if (name is null || name.Length < 2) Err("name", "Enter the service name");
        // Checked here too so an import check (dry run) reports it.
        else if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bill.Service WHERE FacilityId = @facilityId AND Name = @name AND ServiceId <> @id",
                     new { facilityId, name, id = old?.Id ?? 0 }) > 0)
            Err("name", $"A service named {name} already exists");
        var group = (PickS(b.GroupCode, old?.GroupCode, 20))?.ToUpperInvariant();
        if (group is null) Err("groupCode", "Choose the service group");
        else if (group == "CONSULT") Err("groupCode", "Consultation fees come from the doctor master. Choose another group.");

        var price = b.Price ?? old?.Price ?? 0m;
        if (price is < 0 or > 1000000) Err("price", "Price must be between 0 and 10,00,000");
        var gst = b.GstPercent ?? old?.GstPercent ?? 0m;
        if (!GstRates.Contains(gst)) Err("gstPercent", "GST must be 0, 5, 12, 18 or 28 %");
        var sac = PickS(b.SacCode, old?.SacCode, 10);
        if (sac is not null && !SacRx().IsMatch(sac)) Err("sacCode", "SAC/HSN code is 4 to 8 digits");

        var docReq = (PickS(b.DoctorRequirement, old?.DoctorRequirement, 10) ?? "NONE").ToUpperInvariant();
        if (!DoctorReqs.Contains(docReq)) Err("doctorRequirement", "Choose whether a doctor is needed");
        var gender = (PickS(b.GenderApplicable, old?.GenderApplicable, 1) ?? "A").ToUpperInvariant();
        if (!Genders.Contains(gender)) Err("genderApplicable", "Choose all, male only or female only");
        int? ageMin = b.AgeMinYears ?? old?.AgeMinYears, ageMax = b.AgeMaxYears ?? old?.AgeMaxYears;
        if (ageMin is < 0 or > 120) Err("ageMinYears", "Age must be 0 to 120");
        if (ageMax is < 0 or > 120) Err("ageMaxYears", "Age must be 0 to 120");
        if (ageMin is not null && ageMax is not null && ageMin > ageMax) Err("ageMaxYears", "The upper age is below the lower age");

        var performedAt = (PickS(b.PerformedAt, old?.PerformedAt, 10) ?? "IN").ToUpperInvariant();
        if (performedAt is not ("IN" or "OUT")) Err("performedAt", "Choose in-house or out-sourced");
        var outLab = PickS(b.OutsourceLab, old?.OutsourceLab, 150);
        if (performedAt == "OUT" && outLab is null) Err("outsourceLab", "Enter the lab the test is sent to");
        var approvals = b.ApprovalsRequired ?? old?.ApprovalsRequired ?? 1;
        if (approvals is < 0 or > 3) Err("approvalsRequired", "Approvals must be 0 to 3");
        var validDays = b.ResultValidDays ?? old?.ResultValidDays;
        if (validDays is < 1 or > 36500) Err("resultValidDays", "Enter days between 1 and 36500, or leave empty");

        var tat = new Dictionary<string, int?>
        {
            ["tatCollectMin"] = b.TatCollectMin ?? old?.TatCollectMin, ["tatReceiveMin"] = b.TatReceiveMin ?? old?.TatReceiveMin,
            ["tatReportMin"] = b.TatReportMin ?? old?.TatReportMin, ["tatApproveMin"] = b.TatApproveMin ?? old?.TatApproveMin,
            ["statCollectMin"] = b.StatCollectMin ?? old?.StatCollectMin, ["statReceiveMin"] = b.StatReceiveMin ?? old?.StatReceiveMin,
            ["statReportMin"] = b.StatReportMin ?? old?.StatReportMin, ["statApproveMin"] = b.StatApproveMin ?? old?.StatApproveMin
        };
        foreach (var (k, m) in tat) if (m is < 0 or > 43200) Err(k, "Enter minutes between 0 and 43200 (30 days)");

        var unit = (PickS(b.ChargeUnit, old?.ChargeUnit, 10) ?? "EACH").ToUpperInvariant();
        if (!ChargeUnits.Contains(unit)) Err("chargeUnit", "Choose per service, per hour or per day");
        var duration = b.DurationMinutes ?? old?.DurationMinutes;
        if (duration is < 1 or > 1440) Err("durationMinutes", "Enter minutes between 1 and 1440, or leave empty");
        var shareType = (PickS(b.DoctorShareType, old?.DoctorShareType, 10) ?? "NONE").ToUpperInvariant();
        if (!ShareTypes.Contains(shareType)) Err("doctorShareType", "Choose none, a percentage or a fixed amount");
        var shareValue = shareType == "NONE" ? null : b.DoctorShareValue ?? old?.DoctorShareValue;
        if (shareType != "NONE" && shareValue is null) Err("doctorShareValue", "Enter the doctor's share");
        if (shareType == "PERCENT" && shareValue is < 0 or > 100) Err("doctorShareValue", "Share must be 0 to 100 %");
        if (shareType == "AMOUNT" && shareValue is < 0 or > 1000000) Err("doctorShareValue", "Share must be 0 to 10,00,000");
        var refShare = b.ReferralSharePercent ?? old?.ReferralSharePercent;
        if (refShare is < 0 or > 100) Err("referralSharePercent", "Referral share must be 0 to 100 %");

        // Choices that come from Lists and codes.
        async Task<string?> ListCode(string type, string? v, string? o, string field, string label)
        {
            var code = PickS(v, o, 20)?.ToUpperInvariant();
            if (code is null || v == "") return v == "" ? null : code;
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = @type AND Code = @code AND IsActive = 1", new { type, code }) == 0)
                Err(field, $"Choose the {label} from the list");
            return code;
        }
        var reportFormat = await ListCode("REPORT_FORMAT", b.ReportFormatCode, old?.ReportFormatCode, "reportFormatCode", "report format");
        var sample = await ListCode("SAMPLE_TYPE", b.SampleTypeCode, old?.SampleTypeCode, "sampleTypeCode", "sample type");
        var container = await ListCode("CONTAINER", b.ContainerCode, old?.ContainerCode, "containerCode", "container");
        var billHead = await ListCode("BILL_HEAD", b.BillHeadCode, old?.BillHeadCode, "billHeadCode", "billing head");
        if (group is not null && group != "CONSULT" &&
            await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = 'SERVICE_GROUP' AND Code = @group AND IsActive = 1", new { group }) == 0)
            Err("groupCode", "Choose a service group from the list");

        var dep = b.DepartmentId ?? old?.DepartmentId;
        if (b.DepartmentId == 0) dep = null;
        if (dep is { } d && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE DepartmentId = @d AND FacilityId = @facilityId", new { d, facilityId }) == 0)
            Err("departmentId", "Choose the department from the list");
        var typeId = b.ServiceTypeId ?? old?.ServiceTypeId;
        if (b.ServiceTypeId == 0) typeId = null;
        if (typeId is { } t)
        {
            var typeGroup = await c.ExecuteScalarAsync<string?>("SELECT GroupCode FROM bill.ServiceType WHERE ServiceTypeId = @t AND IsActive = 1", new { t });
            if (typeGroup is null) Err("serviceTypeId", "Choose an active service type");
            else if (typeGroup != group) Err("serviceTypeId", "That type belongs to another group");
        }

        var v = new Dictionary<string, object?>
        {
            ["name"] = name, ["displayName"] = PickS(b.DisplayName, old?.DisplayName, 150), ["searchWords"] = PickS(b.SearchWords, old?.SearchWords, 300),
            ["group"] = group, ["typeId"] = typeId, ["dep"] = dep, ["docReq"] = docReq,
            ["isPackage"] = Pick(b.IsPackage, old?.IsPackage, false), ["isSurgery"] = Pick(b.IsSurgery, old?.IsSurgery, false),
            ["gender"] = gender, ["ageMin"] = ageMin, ["ageMax"] = ageMax, ["instructions"] = PickS(b.Instructions, old?.Instructions, 1000),
            ["active"] = Pick(b.Active, old?.Active, true),
            ["reportFormat"] = reportFormat, ["sample"] = sample, ["container"] = container, ["sampleVolume"] = PickS(b.SampleVolume, old?.SampleVolume, 30),
            ["performedAt"] = performedAt, ["outLab"] = performedAt == "OUT" ? outLab : null,
            ["doubleEntry"] = Pick(b.DoubleEntry, old?.DoubleEntry, false), ["approvals"] = approvals,
            ["confidential"] = Pick(b.IsConfidential, old?.IsConfidential, false), ["validDays"] = validDays,
            ["consent"] = Pick(b.NeedsConsent, old?.NeedsConsent, false), ["prep"] = PickS(b.PatientPreparation, old?.PatientPreparation, 1000),
            ["price"] = R2(price), ["gst"] = gst, ["sac"] = sac,
            ["allowEdit"] = Pick(b.AllowPriceEdit, old?.AllowPriceEdit, false), ["zeroRate"] = Pick(b.AllowZeroRate, old?.AllowZeroRate, false),
            ["adminCharge"] = Pick(b.IsAdminCharge, old?.IsAdminCharge, false), ["unit"] = unit, ["duration"] = duration,
            ["autoPost"] = Pick(b.AutoPost, old?.AutoPost, false), ["billHead"] = billHead,
            ["shareType"] = shareType, ["shareValue"] = shareValue is null ? null : R2(shareValue.Value), ["refShare"] = refShare,
            ["online"] = Pick(b.ShowOnline, old?.ShowOnline, true)
        };
        foreach (var (k, x) in tat) v[k] = x;
        return (v, e);
    }

    private const string ServiceColumns = @"Name = @name, DisplayName = @displayName, SearchWords = @searchWords, GroupCode = @group, ServiceTypeId = @typeId,
        DepartmentId = @dep, DoctorRequirement = @docReq, IsPackage = @isPackage, IsSurgery = @isSurgery, GenderApplicable = @gender,
        AgeMinYears = @ageMin, AgeMaxYears = @ageMax, Instructions = @instructions, IsActive = @active,
        ReportFormatCode = @reportFormat, SampleTypeCode = @sample, ContainerCode = @container, SampleVolume = @sampleVolume,
        PerformedAt = @performedAt, OutsourceLab = @outLab, DoubleEntry = @doubleEntry, ApprovalsRequired = @approvals,
        IsConfidential = @confidential, ResultValidDays = @validDays, NeedsConsent = @consent, PatientPreparation = @prep,
        TatCollectMin = @tatCollectMin, TatReceiveMin = @tatReceiveMin, TatReportMin = @tatReportMin, TatApproveMin = @tatApproveMin,
        StatCollectMin = @statCollectMin, StatReceiveMin = @statReceiveMin, StatReportMin = @statReportMin, StatApproveMin = @statApproveMin,
        Price = @price, GstPercent = @gst, SacCode = @sac, AllowPriceEdit = @allowEdit, AllowZeroRate = @zeroRate, IsAdminCharge = @adminCharge,
        ChargeUnit = @unit, DurationMinutes = @duration, AutoPost = @autoPost, BillHeadCode = @billHead,
        DoctorShareType = @shareType, DoctorShareValue = @shareValue, ReferralSharePercent = @refShare, ShowOnline = @online";

    private static DynamicParameters Params(Dictionary<string, object?> v)
    {
        var p = new DynamicParameters();
        foreach (var (k, x) in v) p.Add("@" + k, x);
        return p;
    }

    private async Task<List<ServiceRateDto>> ReadRates(SqlConnection c, List<ServiceRateDto> rates, string shareType, Dictionary<string, string[]> e)
    {
        var known = (await c.QueryAsync<string>("SELECT Code FROM core.LookupValue WHERE TypeCode = 'WARD_CLASS'")).ToHashSet();
        var out_ = new List<ServiceRateDto>();
        foreach (var r in rates)
        {
            var code = (r.WardClassCode ?? "").Trim().ToUpperInvariant();
            if (!known.Contains(code)) { e["rates"] = new[] { $"Ward class {code} is not in the list" }; continue; }
            if (r.Price is < 0 or > 1000000) { e["rates"] = new[] { "Ward-class prices must be between 0 and 10,00,000" }; continue; }
            if (r.DoctorShareValue is < 0 || (shareType == "PERCENT" && r.DoctorShareValue > 100)) { e["rates"] = new[] { "Check the doctor share in the ward-class rates" }; continue; }
            if (r.Price is null && r.DoctorShareValue is null) continue;   // nothing set for this class
            if (out_.Any(x => x.WardClassCode == code)) { e["rates"] = new[] { $"Ward class {code} is listed twice" }; continue; }
            out_.Add(new ServiceRateDto { WardClassCode = code, Price = r.Price is null ? null : R2(r.Price.Value), DoctorShareValue = shareType == "NONE" ? null : r.DoctorShareValue });
        }
        return out_;
    }

    public async Task<ServiceDto> SaveServiceAsync(int? id, ServiceEdit b, int facilityId, string by)
    {
        await using var c = await _db.OpenAsync();
        ServiceDto? old = null;
        if (id is not null) old = await ServiceAsync(c, null, id.Value, facilityId);

        if (old is { IsSystem: true })
        {
            // The consultation service: only its name and SAC code can change; the fee comes from the doctor master.
            var name = Clean(b.Name, 150) ?? old.Name;
            var sac = b.SacCode is null ? old.SacCode : Clean(b.SacCode, 10);
            if (name is null || name.Length < 2) throw Invalid("name", "Enter the service name");
            if (sac is not null && !SacRx().IsMatch(sac)) throw Invalid("sacCode", "SAC/HSN code is 4 to 8 digits");
            await c.ExecuteAsync("UPDATE bill.Service SET Name = @name, SacCode = @sac, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ServiceId = @id",
                new { name, sac, by, id });
            await Audit(c, null, "Service", old.Code, "U", old, await ServiceAsync(c, null, id!.Value, facilityId), by);
            return await ServiceAsync(c, null, id!.Value, facilityId);
        }

        // A new service starts from the defaults; an edit keeps what the form did not send.
        var (v, e) = await ReadService(c, b, old, facilityId);
        var rates = b.Rates is null ? null : await ReadRates(c, b.Rates, (string)v["shareType"]!, e);
        List<ServiceConsumableDto>? cons = null;
        if (b.Consumables is not null)
        {
            cons = b.Consumables.Where(x => !string.IsNullOrWhiteSpace(x.ItemName)).Select(x => new ServiceConsumableDto { ItemName = Clean(x.ItemName, 150)!, Qty = x.Qty, IsBillable = x.IsBillable }).ToList();
            if (cons.Count > 100) e["consumables"] = new[] { "At most 100 consumable items" };
            if (cons.Any(x => x.Qty is <= 0 or > 9999)) e["consumables"] = new[] { "Each consumable needs a quantity above 0" };
        }
        if (e.Count > 0) throw new ValidationFailed(e);

        try
        {
            await using var tx = await c.BeginTransactionAsync();
            var p = Params(v);
            p.Add("@by", by); p.Add("@facilityId", facilityId);
            if (old is null)
            {
                // Code = group code + running number, e.g. LAB0001.
                var group = (string)v["group"]!;
                var prefix = group.Length > 8 ? group[..8] : group;
                var last = await c.ExecuteScalarAsync<int?>(@"SELECT MAX(TRY_CAST(SUBSTRING(Code, LEN(@prefix) + 1, 12) AS int))
                      FROM bill.Service WITH (UPDLOCK, HOLDLOCK) WHERE FacilityId = @facilityId AND LEFT(Code, LEN(@prefix)) = @prefix", new { prefix, facilityId }, tx);
                var code = prefix + ((last ?? 0) + 1).ToString("D4");
                p.Add("@code", code);
                id = await c.ExecuteScalarAsync<int>(@"INSERT bill.Service (FacilityId, Code, Name, GroupCode, CreatedBy) OUTPUT INSERTED.ServiceId
                    VALUES (@facilityId, @code, @name, @group, @by)", p, tx);
                p.Add("@id", id);
                await c.ExecuteAsync($"UPDATE bill.Service SET {ServiceColumns} WHERE ServiceId = @id", p, tx);
            }
            else
            {
                p.Add("@id", id);
                await c.ExecuteAsync($"UPDATE bill.Service SET {ServiceColumns}, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE ServiceId = @id", p, tx);
            }
            if (rates is not null)
            {
                await c.ExecuteAsync("DELETE bill.ServiceRate WHERE ServiceId = @id", new { id }, tx);
                foreach (var r in rates)
                    await c.ExecuteAsync("INSERT bill.ServiceRate (ServiceId, WardClassCode, Price, DoctorShareValue) VALUES (@id, @WardClassCode, @Price, @DoctorShareValue)",
                        new { id, r.WardClassCode, r.Price, r.DoctorShareValue }, tx);
            }
            if (cons is not null)
            {
                await c.ExecuteAsync("DELETE bill.ServiceConsumable WHERE ServiceId = @id", new { id }, tx);
                short n = 0;
                foreach (var x in cons)
                    await c.ExecuteAsync("INSERT bill.ServiceConsumable (ServiceId, [LineNo], ItemName, Qty, IsBillable) VALUES (@id, @n, @ItemName, @Qty, @IsBillable)",
                        new { id, n = ++n, x.ItemName, Qty = Math.Round(x.Qty, 2), x.IsBillable }, tx);
            }
            // History keeps the whole service before and after, so Tracking can show field-by-field changes.
            var now = await ServiceAsync(c, tx, id!.Value, facilityId);
            await Audit(c, tx, "Service", now.Code, old is null ? "C" : "U", old, now, by);
            await tx.CommitAsync();
        }
        catch (SqlException ex) when (IsUniqueViolation(ex, "UQ_Service_Name"))
        {
            throw Invalid("name", $"A service named {v["name"]} already exists");
        }
        return await ServiceAsync(c, null, id!.Value, facilityId);
    }

    // ================================================================== Excel (CSV) import

    /// <summary>
    /// Adds or updates services from sheet rows. Columns are the field names of the export (code, name, groupCode, price, …,
    /// rate_GENERAL, rate_ICU, …). A row with a code updates that service, and only the columns that have a value change;
    /// a row without a code adds a new service. With dryRun nothing is saved, so the sheet can be checked first.
    /// </summary>
    public async Task<ImportResult> ImportServicesAsync(ServiceImport body, int facilityId, string by)
    {
        var rows = body.Rows ?? new();
        if (rows.Count == 0) throw Invalid("rows", "The sheet has no rows");
        if (rows.Count > 2000) throw Invalid("rows", "Import at most 2,000 rows at a time");
        var dry = body.DryRun ?? true;
        var results = new List<ImportRow>();
        int added = 0, updated = 0, failed = 0;
        await using var c = await _db.OpenAsync();
        var types = (await c.QueryAsync<(int Id, string GroupCode, string Name)>("SELECT ServiceTypeId, GroupCode, Name FROM bill.ServiceType WHERE IsActive = 1")).ToList();
        var deps = (await c.QueryAsync<(int Id, string Name)>("SELECT DepartmentId, Name FROM core.Department WHERE FacilityId = @facilityId", new { facilityId })).ToList();
        var wards = (await c.QueryAsync<string>("SELECT Code FROM core.LookupValue WHERE TypeCode = 'WARD_CLASS'")).ToList();

        for (var i = 0; i < rows.Count; i++)
        {
            var r = new Dictionary<string, string?>(rows[i] ?? new(), StringComparer.OrdinalIgnoreCase);
            string? S(string k) => r.TryGetValue(k, out var x) && !string.IsNullOrWhiteSpace(x) ? x.Trim() : null;
            var code = S("code")?.ToUpperInvariant();
            try
            {
                decimal? Dec(string k) { var x = S(k); if (x is null) return null; return decimal.TryParse(x.Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : throw Invalid(k, $"{k} is not a number"); }
                int? Int(string k) { var x = S(k); if (x is null) return null; return int.TryParse(x, out var d) ? d : throw Invalid(k, $"{k} is not a whole number"); }
                bool? Yes(string k) { var x = S(k)?.ToUpperInvariant(); return x is null ? null : x is "Y" or "YES" or "TRUE" or "1" ? true : x is "N" or "NO" or "FALSE" or "0" ? false : throw Invalid(k, $"{k} must be Y or N"); }

                ServiceDto? old = null;
                if (code is not null)
                {
                    var oid = await c.ExecuteScalarAsync<int?>("SELECT ServiceId FROM bill.Service WHERE FacilityId = @facilityId AND Code = @code", new { facilityId, code });
                    if (oid is null) throw Invalid("code", $"No service with code {code}. Leave the code empty to add a new service.");
                    old = await ServiceAsync(c, null, oid.Value, facilityId);
                }
                var group = S("groupCode")?.ToUpperInvariant() ?? old?.GroupCode;
                int? typeId = null;
                if (S("serviceType") is { } tn)
                {
                    var t = types.FirstOrDefault(x => x.GroupCode == group && string.Equals(x.Name, tn, StringComparison.OrdinalIgnoreCase));
                    if (t.Name is null) throw Invalid("serviceType", $"Type '{tn}' is not in group {group}");
                    typeId = t.Id;
                }
                int? depId = null;
                if (S("department") is { } dn)
                {
                    var d = deps.FirstOrDefault(x => string.Equals(x.Name, dn, StringComparison.OrdinalIgnoreCase));
                    if (d.Name is null) throw Invalid("department", $"Department '{dn}' is not in the master");
                    depId = d.Id;
                }
                var edit = new ServiceEdit
                {
                    Name = S("name"), DisplayName = S("displayName"), SearchWords = S("searchWords"), GroupCode = group, ServiceTypeId = typeId, DepartmentId = depId,
                    DoctorRequirement = S("doctorRequirement"), GenderApplicable = S("genderApplicable"), IsPackage = Yes("isPackage"), IsSurgery = Yes("isSurgery"),
                    AgeMinYears = Int("ageMinYears"), AgeMaxYears = Int("ageMaxYears"), Active = Yes("active"),
                    ReportFormatCode = S("reportFormatCode"), SampleTypeCode = S("sampleTypeCode"), ContainerCode = S("containerCode"), SampleVolume = S("sampleVolume"),
                    PerformedAt = S("performedAt"), OutsourceLab = S("outsourceLab"), ApprovalsRequired = Int("approvalsRequired"),
                    TatCollectMin = Int("tatCollectMin"), TatReceiveMin = Int("tatReceiveMin"), TatReportMin = Int("tatReportMin"), TatApproveMin = Int("tatApproveMin"),
                    Price = Dec("price"), GstPercent = Dec("gstPercent"), SacCode = S("sacCode"), AllowPriceEdit = Yes("allowPriceEdit"),
                    ChargeUnit = S("chargeUnit"), BillHeadCode = S("billHeadCode"), DoctorShareType = S("doctorShareType"), DoctorShareValue = Dec("doctorShareValue")
                };
                var rateCols = wards.Where(w => r.ContainsKey("rate_" + w)).ToList();
                if (rateCols.Count > 0)
                {
                    var merged = (old?.Rates ?? new()).ToDictionary(x => x.WardClassCode);
                    foreach (var w in rateCols)
                    {
                        var p = Dec("rate_" + w);
                        if (p is null) continue;
                        merged[w] = new ServiceRateDto { WardClassCode = w, Price = p, DoctorShareValue = merged.TryGetValue(w, out var m) ? m.DoctorShareValue : null };
                    }
                    edit.Rates = merged.Values.ToList();
                }
                if (old is { IsSystem: true }) throw Invalid("code", "The consultation service cannot be changed by import");
                var (_, errors) = await ReadService(c, edit, old, facilityId);
                if (errors.Count > 0) throw new ValidationFailed(errors);
                if (old is null && edit.Price is null) throw Invalid("price", "Enter the price for a new service");
                if (!dry)
                {
                    var saved = await SaveServiceAsync(old?.Id, edit, facilityId, by);
                    code = saved.Code;
                }
                if (old is null) added++; else updated++;
                results.Add(new ImportRow(i + 2, code, edit.Name ?? old?.Name, old is null ? (dry ? "will add" : "added") : (dry ? "will update" : "updated"), null));
            }
            catch (ValidationFailed v)
            {
                failed++;
                results.Add(new ImportRow(i + 2, code, S("name"), "refused", string.Join("; ", v.Errors.Values.SelectMany(x => x))));
            }
        }
        return new ImportResult(added, updated, failed, results);
    }
}
