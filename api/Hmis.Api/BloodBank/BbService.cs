using System.Data;
using System.Text.Json;
using Dapper;
using Hmis.Api.Billing;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.BloodBank;

/// <summary>
/// Blood centre (change 068).
/// Donors → donation (screening; accepted gets a bag number, or deferred) → TTI tests and grouping → components (units).
/// Units stay in quarantine until the bag is tested non-reactive; a reactive bag and its units are discarded and the donor deferred.
/// Requests (from a BLOOD service on the OP bill, a ward order, or made here) → patient sample grouped → units cross-matched
/// (only ABO/Rh-compatible units) and reserved → issued → transfused or returned; transfusion reactions are recorded on the unit.
/// </summary>
public sealed class BbService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] Groups = { "AP", "AN", "BP", "BN", "ABP", "ABN", "OP", "ON" };
    private readonly Db _db;
    private readonly int _off;

    public BbService(Db db, IConfiguration cfg)
    {
        _db = db;
        _off = cfg.GetValue("Hospital:UtcOffsetMinutes", 330);
    }

    private DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(_off));
    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static ValidationFailed Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = new[] { message } });
    private static string GroupName(string? g) => g switch
    {
        "AP" => "A+", "AN" => "A−", "BP" => "B+", "BN" => "B−", "ABP" => "AB+", "ABN" => "AB−", "OP" => "O+", "ON" => "O−", _ => g ?? ""
    };
    private static string? Group(string? g, string field)
    {
        var x = Clean(g, 5)?.ToUpperInvariant();
        if (x is null) return null;
        return Groups.Contains(x) ? x : throw Invalid(field, "Choose the blood group from the list");
    }

    /// <summary>ABO/Rh compatibility of a donor unit for a patient: red cells (and whole blood, which must be ABO identical) by the
    /// patient's antibodies; plasma and cryo the other way round; platelets any ABO (identical preferred), Rh as red cells.</summary>
    public static bool Compatible(string kind, string patient, string unit)
    {
        string pa = patient[..^1], ua = unit[..^1];
        bool pNeg = patient[^1] == 'N', uNeg = unit[^1] == 'N';
        bool rhOk = !pNeg || uNeg;
        return kind switch
        {
            "WHOLE" => pa == ua && rhOk,
            "RED" => rhOk && (ua == "O" || ua == pa || pa == "AB"),
            "PLASMA" => ua == "AB" || ua == pa || pa == "O",
            "PLATELET" => rhOk,
            _ => false
        };
    }

    private static Task Audit(SqlConnection c, IDbTransaction? tx, string entity, string key, string action, object? newValues, string by, string? reason = null) =>
        c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, Reason, OldValues, NewValues, ChangedBy)
                         VALUES (@entity, @key, @action, @reason, NULL, @newJson, @by)",
            new { entity, key, action, reason, by, newJson = newValues is null ? null : JsonSerializer.Serialize(newValues, Json) }, tx);

    private async Task<string> NextNo(SqlConnection c, IDbTransaction tx, int facilityId, string kind, string prefix, int digits)
    {
        var p = new DynamicParameters();
        p.Add("@FacilityId", facilityId); p.Add("@CounterDate", Today.ToDateTime(TimeOnly.MinValue), DbType.Date);
        p.Add("@Kind", kind); p.Add("@ScopeId", 0); p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
        await c.ExecuteAsync("opd.usp_NextDailyNumber", p, tx, commandType: CommandType.StoredProcedure);
        return prefix + Today.ToString("yyMMdd") + p.Get<int>("@Number").ToString("D" + digits);
    }

    // ================================================================== requests from bills and ward orders

    /// <summary>A BLOOD service on an OP bill whose component is set up (Blood centre › Components) becomes a request; its quantity is the units.</summary>
    internal static async Task CreateForBill(SqlConnection c, IDbTransaction tx, long billId, int facilityId, long patientId, IReadOnlyList<QuoteLine> lines, string by, int off)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (l.GroupCode != "BLOOD") continue;
            var comp = await c.ExecuteScalarAsync<string?>("SELECT TOP (1) Code FROM bb.ComponentType WHERE ServiceCode = @code AND IsActive = 1", new { code = l.ServiceCode }, tx);
            if (comp is null) continue;
            var no = await NextRequestNo(c, tx, facilityId, off);
            await c.ExecuteAsync(@"INSERT bb.Request (FacilityId, RequestNo, PatientId, BillId, BillLineNo, ServiceId, ComponentCode, Units, Priority, Indication, DoctorId, RequestedBy, Status)
                VALUES (@facilityId, @no, @patientId, @billId, @lineNo, @sid, @comp, @units, 'ROUTINE', @rem, @doc, @by, 'REQUESTED')",
                new { facilityId, no, patientId, billId, lineNo = (short)(i + 1), sid = l.ServiceId, comp, units = (short)Math.Max(1, l.Qty), rem = l.Remarks, doc = l.DoctorId, by }, tx);
        }
    }

    private static async Task<string> NextRequestNo(SqlConnection c, IDbTransaction tx, int facilityId, int off)
    {
        var day = DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(off));
        var p = new DynamicParameters();
        p.Add("@FacilityId", facilityId); p.Add("@CounterDate", day.ToDateTime(TimeOnly.MinValue), DbType.Date);
        p.Add("@Kind", "BBREQ"); p.Add("@ScopeId", 0); p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
        await c.ExecuteAsync("opd.usp_NextDailyNumber", p, tx, commandType: CommandType.StoredProcedure);
        return "BR" + day.ToString("yyMMdd") + p.Get<int>("@Number").ToString("D4");
    }

    /// <summary>Cancelling the bill cancels its requests, unless blood has already been issued for them.</summary>
    internal static async Task CancelForBill(SqlConnection c, IDbTransaction tx, long billId, string by)
    {
        if (await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM bb.CrossMatch x JOIN bb.Request r ON r.RequestId = x.RequestId
              WHERE r.BillId = @billId AND x.Status IN ('ISSUED', 'TRANSFUSED')", new { billId }, tx) > 0)
            throw new OpdConflict("Blood has already been issued against this bill, so it cannot be cancelled. Return the blood first.");
        await CancelRequests(c, tx, "r.BillId = @key", billId, by, "Bill cancelled");
    }

    internal static async Task CreateForWard(SqlConnection c, IDbTransaction tx, long nurOrderId, int off)
    {
        var o = await c.QuerySingleOrDefaultAsync<(int FacilityId, long PatientId, long AdmissionId, int ServiceId, string GroupCode, int Qty, string Priority, string? Remarks, int? DoctorId, string OrderedBy, string? Comp)>(
            @"SELECT o.FacilityId, o.PatientId, o.AdmissionId, o.ServiceId, o.GroupCode, o.Qty, o.Priority, o.Remarks, o.DoctorId, o.OrderedBy,
                     (SELECT TOP (1) t.Code FROM bb.ComponentType t JOIN bill.Service s ON s.Code = t.ServiceCode WHERE s.ServiceId = o.ServiceId AND t.IsActive = 1) AS Comp
                FROM nur.[Order] o WHERE o.OrderId = @nurOrderId", new { nurOrderId }, tx);
        if (o.GroupCode != "BLOOD" || o.Comp is null) return;
        var no = await NextRequestNo(c, tx, o.FacilityId, off);
        await c.ExecuteAsync(@"INSERT bb.Request (FacilityId, RequestNo, PatientId, AdmissionId, NurOrderId, ServiceId, ComponentCode, Units, Priority, Indication, DoctorId, RequestedBy, Status)
            VALUES (@FacilityId, @no, @PatientId, @AdmissionId, @nurOrderId, @ServiceId, @Comp, @Qty, @pri, @Remarks, @DoctorId, @OrderedBy, 'REQUESTED')",
            new { o.FacilityId, no, o.PatientId, o.AdmissionId, nurOrderId, o.ServiceId, o.Comp, Qty = (short)o.Qty, pri = o.Priority switch { "STAT" => "EMERGENCY", "URGENT" => "URGENT", _ => "ROUTINE" }, o.Remarks, o.DoctorId, o.OrderedBy }, tx);
    }

    internal static async Task CancelForWard(SqlConnection c, IDbTransaction tx, long nurOrderId, string by, string? why)
    {
        if (await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM bb.CrossMatch x JOIN bb.Request r ON r.RequestId = x.RequestId
              WHERE r.NurOrderId = @nurOrderId AND x.Status IN ('ISSUED', 'TRANSFUSED')", new { nurOrderId }, tx) > 0)
            throw new OpdConflict("The blood centre has already issued blood for this order, so it cannot be cancelled here. Ask the blood centre.");
        await CancelRequests(c, tx, "r.NurOrderId = @key", nurOrderId, by, why ?? "Cancelled on the ward");
    }

    private static async Task CancelRequests(SqlConnection c, IDbTransaction tx, string where, long key, string by, string why)
    {
        await c.ExecuteAsync($@"UPDATE u SET Status = 'AVAILABLE', RequestId = NULL FROM bb.Unit u JOIN bb.CrossMatch x ON x.UnitId = u.UnitId AND x.Status = 'RESERVED'
              JOIN bb.Request r ON r.RequestId = x.RequestId WHERE {where};
            UPDATE x SET Status = 'RELEASED' FROM bb.CrossMatch x JOIN bb.Request r ON r.RequestId = x.RequestId WHERE x.Status = 'RESERVED' AND {where};
            UPDATE r SET Status = 'CANCELLED', CancelReason = @why, CancelledAt = SYSUTCDATETIME(), CancelledBy = @by
              FROM bb.Request r WHERE r.Status IN ('REQUESTED', 'SAMPLE') AND {where};", new { key, by, why }, tx);
    }

    // ================================================================== components

    private const string ComponentSql = @"SELECT t.Code, t.Name, t.Kind, t.ShelfLifeDays, t.Storage, t.DefaultMl, t.ServiceCode, s.Name AS ServiceName, s.Price, t.IsActive AS Active
          FROM bb.ComponentType t OUTER APPLY (SELECT TOP (1) Name, Price FROM bill.Service x WHERE x.Code = t.ServiceCode AND x.FacilityId = @facilityId) s";

    public async Task<IEnumerable<BbComponentDto>> ComponentsAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<BbComponentDto>(ComponentSql + " ORDER BY t.SortOrder", new { facilityId });
    }

    public async Task<BbComponentDto> SaveComponentAsync(string code, BbComponentEdit b, int facilityId, string by)
    {
        var name = Clean(b.Name, 100) ?? throw Invalid("name", "Give the component a name");
        var days = b.ShelfLifeDays ?? 0;
        if (days is < 1 or > 3650) throw Invalid("shelfLifeDays", "Shelf life: 1 to 3650 days");
        var svc = Clean(b.ServiceCode, 30)?.ToUpperInvariant();
        await using var c = await _db.OpenAsync();
        if (svc is not null && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bill.Service WHERE Code = @svc AND FacilityId = @facilityId", new { svc, facilityId }) == 0)
            throw Invalid("serviceCode", $"There is no service with code {svc} (Billing masters › Services)");
        if (await c.ExecuteAsync(@"UPDATE bb.ComponentType SET Name = @name, ShelfLifeDays = @days, Storage = @storage, DefaultMl = @ml, ServiceCode = @svc, IsActive = @active,
              UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE Code = @code",
            new { code, name, days, storage = Clean(b.Storage, 100), ml = b.DefaultMl, svc, active = b.Active ?? true, by }) == 0) throw new NotFound("Component not found");
        await Audit(c, null, "BbComponent", code, "U", new { name, days, svc, b.Active }, by);
        return await c.QuerySingleAsync<BbComponentDto>(ComponentSql + " WHERE t.Code = @code", new { code, facilityId });
    }

    // ================================================================== donors

    private const string DonorSql = @"SELECT d.DonorId AS Id, d.DonorNo, d.Name, d.GenderCode AS Gender, d.Dob, d.Mobile, d.BloodGroup, d.Address, d.IdProof,
               d.DeferredUntil, d.DeferReason, d.IsActive AS Active,
               (SELECT COUNT(*) FROM bb.Donation x WHERE x.DonorId = d.DonorId AND x.Accepted = 1) AS Donations,
               (SELECT MAX(ScreenedAt) FROM bb.Donation x WHERE x.DonorId = d.DonorId AND x.Accepted = 1) AS LastDonatedAt
          FROM bb.Donor d";

    public async Task<IEnumerable<BbDonorDto>> DonorsAsync(int facilityId, string? q, string? group)
    {
        await using var c = await _db.OpenAsync();
        var t = Clean(q, 60);
        return await c.QueryAsync<BbDonorDto>("SELECT TOP (200) * FROM (" + DonorSql + @" WHERE d.FacilityId = @facilityId
               AND (@t IS NULL OR d.DonorNo = @t OR d.Mobile = @t OR d.Name LIKE '%' + @t + '%') AND (@g IS NULL OR d.BloodGroup = @g)) z
             ORDER BY ISNULL(LastDonatedAt, '19000101') DESC, Name", new { facilityId, t, g = Clean(group, 5) });
    }

    public async Task<object> DonorAsync(int id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var d = await c.QuerySingleOrDefaultAsync<BbDonorDto>(DonorSql + " WHERE d.DonorId = @id AND d.FacilityId = @facilityId", new { id, facilityId }) ?? throw new NotFound("Donor not found");
        var list = await c.QueryAsync<BbDonationDto>(DonationSql + " WHERE n.DonorId = @id ORDER BY n.ScreenedAt DESC", new { id });
        return new { donor = d, donations = list };
    }

    public async Task<BbDonorDto> SaveDonorAsync(int? id, BbDonorEdit b, int facilityId, string by)
    {
        var name = Clean(b.Name, 150) ?? throw Invalid("name", "Write the donor's name");
        var gender = Clean(b.Gender, 20) ?? throw Invalid("gender", "Choose the gender");
        var dob = b.Dob ?? throw Invalid("dob", "Write the date of birth");
        var age = Today.Year - dob.Year - (Today < dob.AddYears(Today.Year - dob.Year) ? 1 : 0);
        if (age is < 18 or > 65) throw Invalid("dob", "A donor must be 18 to 65 years old");
        var mobile = Clean(b.Mobile, 15);
        if (mobile is not null && !System.Text.RegularExpressions.Regex.IsMatch(mobile, @"^[6-9]\d{9}$")) throw Invalid("mobile", "Mobile: 10 digits");
        var group = Group(b.BloodGroup, "bloodGroup");
        await using var c = await _db.OpenAsync();
        if (mobile is not null && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bb.Donor WHERE FacilityId = @facilityId AND Mobile = @mobile AND Name = @name AND (@id IS NULL OR DonorId <> @id)",
                new { facilityId, mobile, name, id }) > 0)
            throw new OpdConflict($"{name} with mobile {mobile} is already registered as a donor. Search for the donor instead.");
        var p = new { id, facilityId, name, gender, dob = dob.ToDateTime(TimeOnly.MinValue), mobile, group, address = Clean(b.Address, 300), idp = Clean(b.IdProof, 60), by };
        if (id is null)
        {
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
            var no = await NextNo(c, tx, facilityId, "BBDONOR", "D", 3);
            id = await c.ExecuteScalarAsync<int>(@"INSERT bb.Donor (FacilityId, DonorNo, Name, GenderCode, Dob, Mobile, BloodGroup, Address, IdProof, CreatedBy)
                OUTPUT INSERTED.DonorId VALUES (@facilityId, @no, @name, @gender, @dob, @mobile, @group, @address, @idp, @by)",
                new { p.facilityId, no, p.name, p.gender, p.dob, p.mobile, p.group, p.address, p.idp, p.by }, tx);
            await Audit(c, tx, "BbDonor", id.ToString()!, "C", new { no, name }, by);
            await tx.CommitAsync();
        }
        else
        {
            // the group found by testing a donation wins over what was written at registration
            if (await c.ExecuteAsync(@"UPDATE bb.Donor SET Name = @name, GenderCode = @gender, Dob = @dob, Mobile = @mobile,
                    BloodGroup = CASE WHEN EXISTS (SELECT 1 FROM bb.Donation x WHERE x.DonorId = @id AND x.BloodGroup IS NOT NULL) THEN BloodGroup ELSE @group END,
                    Address = @address, IdProof = @idp, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE DonorId = @id AND FacilityId = @facilityId", p) == 0)
                throw new NotFound("Donor not found");
            await Audit(c, null, "BbDonor", id.ToString()!, "U", new { name, mobile, group }, by);
        }
        return await c.QuerySingleAsync<BbDonorDto>(DonorSql + " WHERE d.DonorId = @id", new { id });
    }

    // ================================================================== donations

    private const string DonationSql = @"SELECT n.DonationId AS Id, n.BagNo, n.DonorId, d.DonorNo, d.Name AS DonorName, d.GenderCode AS Gender, d.Dob, n.DonationType,
               p.Uhid AS ForUhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS ForPatientName, n.CampName,
               n.WeightKg, n.HbGdl, CAST(n.BpSys AS int) AS BpSys, CAST(n.BpDia AS int) AS BpDia, CAST(n.Pulse AS int) AS Pulse, n.TempC, n.Accepted, n.DeferReason,
               n.BagType, CAST(n.VolumeMl AS int) AS VolumeMl, n.Status, n.ScreenedAt, n.ScreenedBy, n.BloodGroup, d.BloodGroup AS DonorGroup,
               n.Hiv, n.Hbsag, n.Hcv, n.Syphilis, n.Malaria, n.AntibodyScreen, n.TestedAt, n.TestedBy, n.SeparatedAt, n.DiscardReason
          FROM bb.Donation n JOIN bb.Donor d ON d.DonorId = n.DonorId LEFT JOIN pat.Patient p ON p.PatientId = n.ForPatientId";

    private const string UnitSql = @"SELECT u.UnitId AS Id, u.UnitNo, u.DonationId, n.BagNo, u.ComponentCode, t.Name AS ComponentName, t.Kind, u.BloodGroup, CAST(u.VolumeMl AS int) AS VolumeMl,
               u.CollectedAt, u.ExpiresAt, CAST(CASE WHEN u.ExpiresAt < SYSUTCDATETIME() THEN 1 ELSE 0 END AS bit) AS Expired, u.Source, u.SourceNote, u.Status,
               u.RequestId, r.RequestNo, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName, u.DiscardReason
          FROM bb.Unit u JOIN bb.ComponentType t ON t.Code = u.ComponentCode LEFT JOIN bb.Donation n ON n.DonationId = u.DonationId
          LEFT JOIN bb.Request r ON r.RequestId = u.RequestId LEFT JOIN pat.Patient p ON p.PatientId = r.PatientId";

    /// <summary>Donations: open = collected bags still to test or to separate; otherwise those screened on the day.</summary>
    public async Task<IEnumerable<BbDonationDto>> DonationsAsync(int facilityId, DateOnly? date, string? show, string? q)
    {
        await using var c = await _db.OpenAsync();
        var t = Clean(q, 60);
        var list = (await c.QueryAsync<BbDonationDto>(DonationSql + @"
             WHERE n.FacilityId = @facilityId
               AND (@t IS NOT NULL OR (@show = 'OPEN' AND n.Status IN ('COLLECTED', 'TESTED', 'SEPARATED') AND (n.TestedAt IS NULL OR n.SeparatedAt IS NULL))
                    OR (@show <> 'OPEN' AND CAST(DATEADD(MINUTE, @off, n.ScreenedAt) AS date) = @day))
               AND (@t IS NULL OR n.BagNo = @t OR d.DonorNo = @t OR d.Mobile = @t OR d.Name LIKE '%' + @t + '%')
             ORDER BY n.ScreenedAt DESC", new { facilityId, t, show = (Clean(show, 10) ?? "OPEN").ToUpperInvariant(), day = date ?? Today, off = _off })).ToList();
        if (list.Count > 0)
        {
            var units = (await c.QueryAsync<BbUnitDto>(UnitSql + " WHERE u.DonationId IN @ids", new { ids = list.Select(x => x.Id).ToArray() })).ToLookup(u => u.DonationId);
            foreach (var d in list) d.Units = units[d.Id].ToList();
        }
        return list;
    }

    private async Task<BbDonationDto> Donation(SqlConnection c, IDbTransaction? tx, long id, int facilityId)
    {
        var d = await c.QuerySingleOrDefaultAsync<BbDonationDto>(DonationSql + " WHERE n.DonationId = @id AND n.FacilityId = @facilityId", new { id, facilityId }, tx)
            ?? throw new NotFound("Donation not found");
        d.Units = (await c.QueryAsync<BbUnitDto>(UnitSql + " WHERE u.DonationId = @id ORDER BY t.SortOrder", new { id }, tx)).ToList();
        return d;
    }

    public async Task<BbDonationDto> DonationAsync(long id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await Donation(c, null, id, facilityId);
    }

    /// <summary>
    /// Screening a donor. Accepted: the checks of the Drugs and Cosmetics Rules are applied (18–65 years, weight ≥ 45 kg
    /// (≥ 55 kg for a 450 mL bag), Hb ≥ 12.5 g/dL, pulse 60–100, BP 100–140 / 60–90, temperature ≤ 37.5 °C, 90 days since the
    /// last donation for men and 120 for women) and the bag gets its number. Deferred: the reason, and for how many days.
    /// </summary>
    public async Task<BbDonationDto> ScreenAsync(BbDonationInput b, int facilityId, string by)
    {
        var type = (Clean(b.DonationType, 12) ?? "VOLUNTARY").ToUpperInvariant();
        if (type is not ("VOLUNTARY" or "REPLACEMENT" or "CAMP")) throw Invalid("donationType", "Voluntary, replacement or camp");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable);
        var d = await c.QuerySingleOrDefaultAsync<BbDonorDto>(DonorSql + " WHERE d.DonorId = @id AND d.FacilityId = @facilityId", new { id = b.DonorId, facilityId }, tx)
            ?? throw Invalid("donorId", "Choose the donor");
        long? forPatient = null;
        if (type == "REPLACEMENT")
        {
            var u = Clean(b.ForUhid, 30) ?? throw Invalid("forUhid", "Write the UHID of the patient this replacement is for");
            forPatient = await c.ExecuteScalarAsync<long?>("SELECT PatientId FROM pat.Patient WHERE Uhid = @u", new { u = u.ToUpperInvariant() }, tx)
                ?? throw Invalid("forUhid", "No patient with this UHID");
        }
        string? reason = null, bag = null; int? vol = null; string status;
        if (b.Accepted)
        {
            if (d.DeferredUntil is { } until && DateOnly.FromDateTime(until) > Today)
                throw new OpdConflict($"{d.Name} is deferred until {until:dd-MM-yyyy} ({d.DeferReason}).");
            var errs = new Dictionary<string, string[]>();
            void need(bool ok, string f, string m) { if (!ok) errs[f] = new[] { m }; }
            var age = d.Dob is { } dob ? (int)((Today.ToDateTime(TimeOnly.MinValue) - dob).TotalDays / 365.25) : 0;
            need(age is >= 18 and <= 65, "dob", "Age must be 18 to 65 years");
            vol = b.VolumeMl ?? 350;
            need(vol is 350 or 450, "volumeMl", "Bag of 350 or 450 mL");
            need(b.WeightKg is { } w && w >= (vol == 450 ? 55 : 45), "weightKg", vol == 450 ? "Weight at least 55 kg for a 450 mL bag" : "Weight at least 45 kg");
            need(b.HbGdl is >= 12.5m and <= 20m, "hbGdl", "Haemoglobin at least 12.5 g/dL");
            need(b.Pulse is >= 60 and <= 100, "pulse", "Pulse 60 to 100 a minute");
            need(b.BpSys is >= 100 and <= 140 && b.BpDia is >= 60 and <= 90, "bpSys", "Blood pressure 100–140 / 60–90 mmHg");
            need(b.TempC is >= 35m and <= 37.5m, "tempC", "Temperature not above 37.5 °C");
            var gap = d.Gender == "F" ? 120 : 90;
            need(d.LastDonatedAt is null || (DateTime.UtcNow - d.LastDonatedAt.Value).TotalDays >= gap, "donorId",
                $"Last donation was on {d.LastDonatedAt:dd-MM-yyyy}; the gap must be {gap} days");
            var bagType = (Clean(b.BagType, 10) ?? "TRIPLE").ToUpperInvariant();
            need(bagType is "SINGLE" or "DOUBLE" or "TRIPLE" or "QUAD", "bagType", "Choose the bag");
            if (errs.Count > 0) throw new ValidationFailed(errs);
            bag = await NextNo(c, tx, facilityId, "BBBAG", "B", 4);
            status = "COLLECTED";
            b = b with { BagType = bagType };
        }
        else
        {
            reason = Clean(b.DeferReason, 200) ?? throw Invalid("deferReason", "Write why the donor is deferred");
            var days = b.DeferDays ?? 0;
            if (days is < 0 or > 36500) throw Invalid("deferDays", "Deferral: 0 to 36500 days");
            if (days > 0)
                await c.ExecuteAsync("UPDATE bb.Donor SET DeferredUntil = @until, DeferReason = @reason, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE DonorId = @id",
                    new { id = d.Id, until = Today.AddDays(days).ToDateTime(TimeOnly.MinValue), reason, by }, tx);
            status = "DEFERRED";
        }
        var id = await c.ExecuteScalarAsync<long>(@"INSERT bb.Donation (FacilityId, DonorId, BagNo, DonationType, ForPatientId, CampName, WeightKg, HbGdl, BpSys, BpDia, Pulse, TempC,
                Accepted, DeferReason, BagType, VolumeMl, Status, ScreenedBy)
            OUTPUT INSERTED.DonationId VALUES (@facilityId, @donor, @bag, @type, @forPatient, @camp, @w, @hb, @sys, @dia, @pulse, @temp, @acc, @reason, @bagType, @vol, @status, @by)",
            new { facilityId, donor = d.Id, bag, type, forPatient, camp = Clean(b.CampName, 150), w = b.WeightKg, hb = b.HbGdl, sys = (short?)b.BpSys, dia = (short?)b.BpDia,
                  pulse = (short?)b.Pulse, temp = b.TempC, acc = b.Accepted, reason, bagType = b.Accepted ? b.BagType : null, vol = (short?)vol, status, by }, tx);
        await Audit(c, tx, "BbDonation", id.ToString(), "C", new { d.DonorNo, bag, accepted = b.Accepted, reason }, by);
        await tx.CommitAsync();
        return await Donation(c, null, id, facilityId);
    }

    private async Task<BbDonationDto> DonationStep(long id, int facilityId, string by, string action, Func<SqlConnection, SqlTransaction, BbDonationDto, Task<object>> work)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable);
        await c.ExecuteAsync("UPDATE bb.Donation SET Status = Status WHERE DonationId = @id", new { id }, tx);   // lock the row
        var d = await Donation(c, tx, id, facilityId);
        var changes = await work(c, tx, d);
        await Audit(c, tx, "BbDonation", id.ToString(), "U", changes, by, action);
        await tx.CommitAsync();
        return await Donation(c, null, id, facilityId);
    }

    /// <summary>TTI tests and grouping of a bag. Non-reactive: its units leave quarantine. Reactive: the bag and its units are
    /// discarded and the donor is deferred permanently (to be told and referred by the medical officer).</summary>
    public Task<BbDonationDto> TestAsync(long id, BbDonationTest b, int facilityId, string by) =>
        DonationStep(id, facilityId, by, "Tested", async (c, tx, d) =>
        {
            if (d.Status is "DEFERRED" or "DISCARDED" || d.TestedAt is not null) throw new OpdConflict($"Bag {d.BagNo} is {(d.TestedAt is null ? d.Status.ToLowerInvariant() : "already tested")}.");
            var g = Group(b.BloodGroup, "bloodGroup") ?? throw Invalid("bloodGroup", "Write the blood group found");
            string tti(string? v, string f) => (Clean(v, 2)?.ToUpperInvariant()) switch { "NR" => "NR", "R" => "R", _ => throw Invalid(f, "Reactive or non-reactive") };
            var r = new { hiv = tti(b.Hiv, "hiv"), hbsag = tti(b.Hbsag, "hbsag"), hcv = tti(b.Hcv, "hcv"), syphilis = tti(b.Syphilis, "syphilis"), malaria = tti(b.Malaria, "malaria") };
            var ab = (Clean(b.AntibodyScreen, 3) ?? "NEG").ToUpperInvariant();
            if (ab is not ("NEG" or "POS")) throw Invalid("antibodyScreen", "Negative or positive");
            var reactive = new[] { ("HIV", r.hiv), ("HBsAg", r.hbsag), ("HCV", r.hcv), ("Syphilis", r.syphilis), ("Malaria", r.malaria) }.Where(x => x.Item2 == "R").Select(x => x.Item1).ToList();
            var why = reactive.Count > 0 ? "TTI reactive: " + string.Join(", ", reactive) : null;
            await c.ExecuteAsync(@"UPDATE bb.Donation SET BloodGroup = @g, Hiv = @hiv, Hbsag = @hbsag, Hcv = @hcv, Syphilis = @syphilis, Malaria = @malaria, AntibodyScreen = @ab,
                    TestedAt = SYSUTCDATETIME(), TestedBy = @by,
                    Status = CASE WHEN @why IS NOT NULL THEN 'DISCARDED' WHEN Status = 'COLLECTED' THEN 'TESTED' ELSE Status END,
                    DiscardReason = @why, DiscardedAt = CASE WHEN @why IS NULL THEN NULL ELSE SYSUTCDATETIME() END, DiscardedBy = CASE WHEN @why IS NULL THEN NULL ELSE @by END
                  WHERE DonationId = @id;
                UPDATE bb.Unit SET BloodGroup = @g, Status = CASE WHEN @why IS NOT NULL THEN 'DISCARDED' ELSE 'AVAILABLE' END,
                    DiscardReason = @why, DiscardedAt = CASE WHEN @why IS NULL THEN NULL ELSE SYSUTCDATETIME() END, DiscardedBy = CASE WHEN @why IS NULL THEN NULL ELSE @by END
                  WHERE DonationId = @id AND Status = 'QUARANTINE';
                UPDATE bb.Donor SET BloodGroup = @g,
                    DeferredUntil = CASE WHEN @why IS NOT NULL THEN '99991231' ELSE DeferredUntil END, DeferReason = CASE WHEN @why IS NOT NULL THEN @why ELSE DeferReason END,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE DonorId = @donor",
                new { id, g, r.hiv, r.hbsag, r.hcv, r.syphilis, r.malaria, ab, by, why, donor = d.DonorId }, tx);
            return new { group = g, r.hiv, r.hbsag, r.hcv, r.syphilis, r.malaria, ab, discarded = why };
        });

    /// <summary>Makes the units of a bag. The bag decides how many components it can give (single: whole blood only).</summary>
    public Task<BbDonationDto> SeparateAsync(long id, BbSeparate b, int facilityId, string by) =>
        DonationStep(id, facilityId, by, "Components made", async (c, tx, d) =>
        {
            if (d.Status is not ("COLLECTED" or "TESTED")) throw new OpdConflict($"Bag {d.BagNo} is {d.Status.ToLowerInvariant()}.");
            var parts = (b.Parts ?? new()).Where(p => Clean(p.Code, 10) is not null).Select(p => (Code: p.Code!.Trim().ToUpperInvariant(), p.VolumeMl)).ToList();
            if (parts.Count == 0) throw Invalid("parts", "Choose the components made from this bag");
            if (parts.Select(p => p.Code).Distinct().Count() != parts.Count) throw Invalid("parts", "A component can be made once from a bag");
            var max = d.BagType switch { "SINGLE" => 1, "DOUBLE" => 2, "TRIPLE" => 3, _ => 4 };
            if (parts.Count > max) throw Invalid("parts", $"A {d.BagType!.ToLowerInvariant()} bag gives at most {max} component{(max > 1 ? "s" : "")}");
            if (parts.Any(p => p.Code == "WB") && parts.Count > 1) throw Invalid("parts", "Whole blood is the whole bag; it cannot be made with other components");
            if (d.BagType == "SINGLE" && parts[0].Code != "WB") throw Invalid("parts", "A single bag gives whole blood only");
            var types = (await c.QueryAsync<BbComponentDto>(ComponentSql + " WHERE t.IsActive = 1", new { facilityId }, tx)).ToDictionary(x => x.Code);
            var group = d.BloodGroup ?? d.DonorGroup ?? throw Invalid("parts", "Group the bag (or the donor) before making components");
            var ok = d.TestedAt is not null;
            foreach (var p in parts)
            {
                if (!types.TryGetValue(p.Code, out var t)) throw Invalid("parts", $"Unknown component {p.Code}");
                var ml = p.VolumeMl ?? t.DefaultMl;
                if (ml is < 5 or > 600) throw Invalid("parts", $"{t.Name}: volume 5 to 600 mL");
                await c.ExecuteAsync(@"INSERT bb.Unit (FacilityId, UnitNo, DonationId, ComponentCode, BloodGroup, VolumeMl, CollectedAt, ExpiresAt, Status, CreatedBy)
                    VALUES (@facilityId, @no, @id, @code, @group, @ml, @at, @exp, @status, @by)",
                    new { facilityId, no = d.BagNo + "-" + p.Code, id, code = p.Code, group, ml = (short?)ml, at = d.ScreenedAt, exp = d.ScreenedAt.AddDays(t.ShelfLifeDays), status = ok ? "AVAILABLE" : "QUARANTINE", by }, tx);
            }
            await c.ExecuteAsync("UPDATE bb.Donation SET Status = 'SEPARATED', SeparatedAt = SYSUTCDATETIME(), SeparatedBy = @by WHERE DonationId = @id", new { id, by }, tx);
            return new { parts = parts.Select(p => p.Code) };
        });

    public Task<BbDonationDto> DiscardDonationAsync(long id, BbText b, int facilityId, string by) =>
        DonationStep(id, facilityId, by, "Bag discarded", async (c, tx, d) =>
        {
            var why = Clean(b.Text, 200) ?? throw Invalid("text", "Write why the bag is discarded");
            if (d.Status is "DEFERRED" or "DISCARDED") throw new OpdConflict($"This donation is already {d.Status.ToLowerInvariant()}.");
            if (d.Units.Any(u => u.Status is "RESERVED" or "ISSUED" or "TRANSFUSED")) throw new OpdConflict("A unit of this bag is reserved or issued; discard the other units one by one.");
            await c.ExecuteAsync(@"UPDATE bb.Donation SET Status = 'DISCARDED', DiscardReason = @why, DiscardedAt = SYSUTCDATETIME(), DiscardedBy = @by WHERE DonationId = @id;
                UPDATE bb.Unit SET Status = 'DISCARDED', DiscardReason = @why, DiscardedAt = SYSUTCDATETIME(), DiscardedBy = @by WHERE DonationId = @id AND Status IN ('QUARANTINE', 'AVAILABLE')",
                new { id, why, by }, tx);
            return new { why };
        });

    // ================================================================== stock

    /// <summary>Stock by group and component: available (not expired), reserved, in quarantine, expiring within 3 days, expired still on the shelf.</summary>
    public async Task<IEnumerable<dynamic>> StockAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(@"SELECT u.BloodGroup AS bloodGroup, u.ComponentCode AS componentCode,
              SUM(CASE WHEN u.Status = 'AVAILABLE' AND u.ExpiresAt >= SYSUTCDATETIME() THEN 1 ELSE 0 END) AS available,
              SUM(CASE WHEN u.Status = 'RESERVED' THEN 1 ELSE 0 END) AS reserved,
              SUM(CASE WHEN u.Status = 'QUARANTINE' THEN 1 ELSE 0 END) AS quarantine,
              SUM(CASE WHEN u.Status = 'AVAILABLE' AND u.ExpiresAt >= SYSUTCDATETIME() AND u.ExpiresAt < DATEADD(DAY, 3, SYSUTCDATETIME()) THEN 1 ELSE 0 END) AS expiring,
              SUM(CASE WHEN u.Status IN ('AVAILABLE', 'QUARANTINE', 'RESERVED') AND u.ExpiresAt < SYSUTCDATETIME() THEN 1 ELSE 0 END) AS expired
            FROM bb.Unit u WHERE u.FacilityId = @facilityId AND u.Status IN ('AVAILABLE', 'RESERVED', 'QUARANTINE')
            GROUP BY u.BloodGroup, u.ComponentCode", new { facilityId });
    }

    public async Task<IEnumerable<BbUnitDto>> UnitsAsync(int facilityId, string? status, string? group, string? component, string? q)
    {
        await using var c = await _db.OpenAsync();
        var st = (Clean(status, 12) ?? "STOCK").ToUpperInvariant();
        return await c.QueryAsync<BbUnitDto>("SELECT TOP (500) * FROM (" + UnitSql + @"
             WHERE u.FacilityId = @facilityId
               AND (@st = 'ALL' OR (@st = 'STOCK' AND u.Status IN ('AVAILABLE', 'RESERVED', 'QUARANTINE'))
                    OR (@st = 'EXPIRING' AND u.Status IN ('AVAILABLE', 'RESERVED', 'QUARANTINE') AND u.ExpiresAt < DATEADD(DAY, 3, SYSUTCDATETIME()))
                    OR (@st = 'EXPIRED' AND u.Status IN ('AVAILABLE', 'RESERVED', 'QUARANTINE') AND u.ExpiresAt < SYSUTCDATETIME())
                    OR u.Status = @st)
               AND (@g IS NULL OR u.BloodGroup = @g) AND (@comp IS NULL OR u.ComponentCode = @comp)
               AND (@t IS NULL OR u.UnitNo LIKE @t + '%' OR n.BagNo = @t)) z
             ORDER BY ExpiresAt", new { facilityId, st, g = Clean(group, 5), comp = Clean(component, 10), t = Clean(q, 30) });
    }

    /// <summary>A unit received from another licensed blood centre (already tested): straight into stock.</summary>
    public async Task<BbUnitDto> AddOutsideUnitAsync(BbOutsideUnit b, int facilityId, string by)
    {
        var no = Clean(b.UnitNo, 30)?.ToUpperInvariant() ?? throw Invalid("unitNo", "Write the unit (bag) number");
        var comp = Clean(b.ComponentCode, 10)?.ToUpperInvariant() ?? throw Invalid("componentCode", "Choose the component");
        var g = Group(b.BloodGroup, "bloodGroup") ?? throw Invalid("bloodGroup", "Choose the blood group");
        var src = Clean(b.SourceNote, 150) ?? throw Invalid("sourceNote", "Write which blood centre it came from");
        var col = b.CollectedAt ?? throw Invalid("collectedAt", "Write the collection date");
        var exp = b.ExpiresAt ?? throw Invalid("expiresAt", "Write the expiry date");
        if (exp <= DateTime.UtcNow) throw Invalid("expiresAt", "This unit has already expired");
        if (exp <= col) throw Invalid("expiresAt", "Expiry must be after collection");
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bb.ComponentType WHERE Code = @comp", new { comp }) == 0) throw Invalid("componentCode", "Choose the component");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bb.Unit WHERE UnitNo = @no", new { no }) > 0) throw Invalid("unitNo", $"Unit {no} is already in the register");
        var id = await c.ExecuteScalarAsync<long>(@"INSERT bb.Unit (FacilityId, UnitNo, ComponentCode, BloodGroup, VolumeMl, CollectedAt, ExpiresAt, Source, SourceNote, Status, CreatedBy)
            OUTPUT INSERTED.UnitId VALUES (@facilityId, @no, @comp, @g, @ml, @col, @exp, 'OUTSIDE', @src, 'AVAILABLE', @by)",
            new { facilityId, no, comp, g, ml = (short?)b.VolumeMl, col, exp, src, by });
        await Audit(c, null, "BbUnit", id.ToString(), "C", new { no, comp, g, src }, by);
        return await c.QuerySingleAsync<BbUnitDto>(UnitSql + " WHERE u.UnitId = @id", new { id });
    }

    public async Task<BbUnitDto> DiscardUnitAsync(long id, BbText b, int facilityId, string by)
    {
        var why = Clean(b.Text, 200) ?? throw Invalid("text", "Write why the unit is discarded (expired, leaking, haemolysed …)");
        await using var c = await _db.OpenAsync();
        var n = await c.ExecuteAsync(@"UPDATE bb.Unit SET Status = 'DISCARDED', DiscardReason = @why, DiscardedAt = SYSUTCDATETIME(), DiscardedBy = @by
              WHERE UnitId = @id AND FacilityId = @facilityId AND Status IN ('QUARANTINE', 'AVAILABLE')", new { id, facilityId, why, by });
        if (n == 0) throw new OpdConflict("Only a unit in stock (not reserved or issued) can be discarded.");
        await Audit(c, null, "BbUnit", id.ToString(), "U", new { status = "DISCARDED" }, by, why);
        return await c.QuerySingleAsync<BbUnitDto>(UnitSql + " WHERE u.UnitId = @id", new { id });
    }

    // ================================================================== requests

    private const string RequestSql = @"
        SELECT r.RequestId AS Id, r.RequestNo, r.PatientId, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName,
               p.GenderCode AS Gender, p.DateOfBirth AS Dob, p.Mobile, p.BloodGroupCode AS RegisteredGroup,
               r.AdmissionId, ad.IpNo, wb.WardBed, r.BillId, b.BillNo, r.NurOrderId, r.ComponentCode, t.Name AS ComponentName, t.Kind, CAST(r.Units AS int) AS Units,
               r.Priority, r.Indication, d.FullName AS DoctorName, r.RequestedAt, r.RequestedBy, r.Status, r.PatientGroup, r.AntibodyScreen, r.SampleAt, r.SampleBy,
               (SELECT COUNT(*) FROM bb.CrossMatch x WHERE x.RequestId = r.RequestId AND x.Status = 'RESERVED') AS Reserved,
               (SELECT COUNT(*) FROM bb.CrossMatch x WHERE x.RequestId = r.RequestId AND x.Status IN ('ISSUED', 'TRANSFUSED')) AS Issued,
               r.CancelReason
          FROM bb.Request r
          JOIN pat.Patient p ON p.PatientId = r.PatientId
          JOIN bb.ComponentType t ON t.Code = r.ComponentCode
          LEFT JOIN bill.Bill b ON b.BillId = r.BillId
          LEFT JOIN ipd.Admission ad ON ad.AdmissionId = r.AdmissionId
          OUTER APPLY (SELECT TOP (1) CONCAT_WS(' · ', w.Name, bd.Code) AS WardBed FROM ipd.AdmissionBed ab JOIN ipd.Bed bd ON bd.BedId = ab.BedId
                        JOIN ipd.Room rm ON rm.RoomId = bd.RoomId JOIN ipd.Ward w ON w.WardId = rm.WardId
                       WHERE ab.AdmissionId = r.AdmissionId ORDER BY CASE WHEN ab.ToAt IS NULL THEN 0 ELSE 1 END, ab.FromAt DESC) wb
          LEFT JOIN opd.Doctor d ON d.DoctorId = r.DoctorId";

    private const string CrossMatchSql = @"SELECT x.CrossMatchId AS Id, x.RequestId, x.UnitId, u.UnitNo, t.Name AS ComponentName, u.BloodGroup, CAST(u.VolumeMl AS int) AS VolumeMl, u.ExpiresAt,
               x.Result, x.Method, x.Note, x.DoneAt, x.DoneBy, x.Status, x.IssuedAt, x.IssuedBy, x.IssuedTo, x.ReturnedAt, x.ReturnReason, x.TransfusedAt,
               x.ReactionAt, x.ReactionType, x.Severity, x.ReactionNote
          FROM bb.CrossMatch x JOIN bb.Unit u ON u.UnitId = x.UnitId JOIN bb.ComponentType t ON t.Code = u.ComponentCode";

    /// <summary>Requests: open ones (to group, cross-match or issue) and those issued in the last 3 days (for returns and reactions); or all on a day.</summary>
    public async Task<IEnumerable<BbRequestDto>> RequestsAsync(int facilityId, DateOnly? date, string? show, string? q)
    {
        await using var c = await _db.OpenAsync();
        var t = Clean(q, 60);
        return await c.QueryAsync<BbRequestDto>(RequestSql + @"
             WHERE r.FacilityId = @facilityId
               AND (@t IS NOT NULL OR (@show = 'OPEN' AND (r.Status IN ('REQUESTED', 'SAMPLE') OR (r.Status = 'ISSUED' AND r.RequestedAt >= DATEADD(DAY, -3, SYSUTCDATETIME()))))
                    OR (@show <> 'OPEN' AND CAST(DATEADD(MINUTE, @off, r.RequestedAt) AS date) = @day))
               AND (@t IS NULL OR r.RequestNo = @t OR p.Uhid = @t OR p.Mobile = @t OR ad.IpNo = @t OR b.BillNo = @t
                    OR CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) LIKE '%' + @t + '%')
             ORDER BY CASE r.Status WHEN 'REQUESTED' THEN 0 WHEN 'SAMPLE' THEN 1 ELSE 2 END,
                      CASE r.Priority WHEN 'EMERGENCY' THEN 0 WHEN 'URGENT' THEN 1 ELSE 2 END, r.RequestedAt",
            new { facilityId, t, show = (Clean(show, 10) ?? "OPEN").ToUpperInvariant(), day = date ?? Today, off = _off });
    }

    private static async Task<BbRequestDto> Request(SqlConnection c, IDbTransaction? tx, long id, int facilityId)
    {
        var r = await c.QuerySingleOrDefaultAsync<BbRequestDto>(RequestSql + " WHERE r.RequestId = @id AND r.FacilityId = @facilityId", new { id, facilityId }, tx)
            ?? throw new NotFound("Request not found");
        r.CrossMatches = (await c.QueryAsync<BbCrossMatchDto>(CrossMatchSql + " WHERE x.RequestId = @id ORDER BY x.DoneAt", new { id }, tx)).ToList();
        return r;
    }

    public async Task<BbRequestDto> RequestAsync(long id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await Request(c, null, id, facilityId);
    }

    /// <summary>Units that can be cross-matched for the request: in stock, not expired, ABO/Rh compatible; same group first, then the earliest expiry.</summary>
    public async Task<IEnumerable<BbUnitDto>> CandidatesAsync(long id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var r = await Request(c, null, id, facilityId);
        var g = r.PatientGroup;
        var units = await c.QueryAsync<BbUnitDto>(UnitSql + " WHERE u.FacilityId = @facilityId AND u.Status = 'AVAILABLE' AND u.ExpiresAt >= SYSUTCDATETIME() AND u.ComponentCode = @comp",
            new { facilityId, comp = r.ComponentCode });
        return units.Where(u => g is null ? EmergencyOk(r.Kind!, u.BloodGroup) : Compatible(r.Kind!, g, u.BloodGroup))
            .Select(u => { u.Identical = g == u.BloodGroup; return u; })
            .OrderByDescending(u => u.Identical).ThenBy(u => u.ExpiresAt).Take(50).ToList();
    }

    /// <summary>Before the patient is grouped, only universal units may go: O− red cells (O+ for a man in need), AB plasma, any platelets.</summary>
    private static bool EmergencyOk(string kind, string unit) => kind switch
    {
        "RED" or "WHOLE" => unit is "ON" or "OP",
        "PLASMA" => unit is "ABP" or "ABN",
        _ => true
    };

    public async Task<BbRequestDto> CreateRequestAsync(BbRequestInput b, int facilityId, string by)
    {
        var uhid = Clean(b.Uhid, 30)?.ToUpperInvariant() ?? throw Invalid("uhid", "Find the patient");
        var comp = Clean(b.ComponentCode, 10)?.ToUpperInvariant() ?? throw Invalid("componentCode", "Choose the component");
        var units = b.Units ?? 1;
        if (units is < 1 or > 20) throw Invalid("units", "Units: 1 to 20");
        var pri = (Clean(b.Priority, 10) ?? "ROUTINE").ToUpperInvariant();
        if (pri is not ("ROUTINE" or "URGENT" or "EMERGENCY")) throw Invalid("priority", "Routine, urgent or emergency");
        await using var c = await _db.OpenAsync();
        var pid = await c.ExecuteScalarAsync<long?>("SELECT PatientId FROM pat.Patient WHERE Uhid = @uhid", new { uhid }) ?? throw Invalid("uhid", "No patient with this UHID");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bb.ComponentType WHERE Code = @comp AND IsActive = 1", new { comp }) == 0) throw Invalid("componentCode", "Choose the component");
        var aid = b.AdmissionId ?? await c.ExecuteScalarAsync<long?>("SELECT AdmissionId FROM ipd.Admission WHERE PatientId = @pid AND FacilityId = @facilityId AND Status = 'ADMITTED'", new { pid, facilityId });
        if (b.AdmissionId is { } a && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ipd.Admission WHERE AdmissionId = @a AND PatientId = @pid", new { a, pid }) == 0)
            throw Invalid("admissionId", "This admission is not of this patient");
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var no = await NextRequestNo(c, tx, facilityId, _off);
        var id = await c.ExecuteScalarAsync<long>(@"INSERT bb.Request (FacilityId, RequestNo, PatientId, AdmissionId, ComponentCode, Units, Priority, Indication, RequestedBy, Status)
            OUTPUT INSERTED.RequestId VALUES (@facilityId, @no, @pid, @aid, @comp, @units, @pri, @ind, @by, 'REQUESTED')",
            new { facilityId, no, pid, aid, comp, units = (short)units, pri, ind = Clean(b.Indication, 300), by }, tx);
        await Audit(c, tx, "BbRequest", id.ToString(), "C", new { no, uhid, comp, units, pri }, by);
        await tx.CommitAsync();
        return await Request(c, null, id, facilityId);
    }

    private async Task<BbRequestDto> RequestStep(long id, int facilityId, string by, string action, string[] from, Func<SqlConnection, SqlTransaction, BbRequestDto, Task<object>> work)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable);
        await c.ExecuteAsync("UPDATE bb.Request SET Status = Status WHERE RequestId = @id", new { id }, tx);   // lock the row
        var r = await Request(c, tx, id, facilityId);
        if (!from.Contains(r.Status)) throw new OpdConflict($"Request {r.RequestNo} is {r.Status.ToLowerInvariant()} now. Refresh the list.");
        var changes = await work(c, tx, r);
        await Audit(c, tx, "BbRequest", id.ToString(), "U", changes, by, action);
        await tx.CommitAsync();
        return await Request(c, null, id, facilityId);
    }

    /// <summary>The patient's sample is grouped. A group different from the one on the patient's record needs confirming (re-check the sample).</summary>
    public Task<BbRequestDto> SampleAsync(long id, BbSample b, int facilityId, string by) =>
        RequestStep(id, facilityId, by, "Sample grouped", new[] { "REQUESTED", "SAMPLE" }, async (c, tx, r) =>
        {
            var g = Group(b.BloodGroup, "bloodGroup") ?? throw Invalid("bloodGroup", "Write the patient's blood group");
            var ab = (Clean(b.AntibodyScreen, 3) ?? "NEG").ToUpperInvariant();
            if (ab is not ("NEG" or "POS")) throw Invalid("antibodyScreen", "Negative or positive");
            if (r.RegisteredGroup is { } reg && Groups.Contains(reg) && reg != g && b.Confirm != true)
                throw Invalid("bloodGroup", $"The patient's record says {GroupName(reg)}, the sample is {GroupName(g)}. Re-check the sample; confirm to go on.");
            if (r.CrossMatches.Any(x => x.Status is "RESERVED" or "ISSUED") && r.PatientGroup is not null && r.PatientGroup != g)
                throw new OpdConflict("Units are already cross-matched for this group. Release them before changing the group.");
            await c.ExecuteAsync(@"UPDATE bb.Request SET PatientGroup = @g, AntibodyScreen = @ab, SampleAt = SYSUTCDATETIME(), SampleBy = @by, Status = 'SAMPLE' WHERE RequestId = @id;
                UPDATE pat.Patient SET BloodGroupCode = @g WHERE PatientId = @pid AND (BloodGroupCode IS NULL OR BloodGroupCode = '')",
                new { id, g, ab, by, pid = r.PatientId }, tx);
            return new { group = g, ab };
        });

    /// <summary>Cross-matches a unit. Compatible: the unit is reserved for the patient. Incompatible: recorded, the unit stays in stock.
    /// EMERGENCY: issued without a cross-match (emergency requests only; universal units until the patient is grouped).</summary>
    public Task<BbRequestDto> CrossMatchAsync(long id, BbCrossMatchInput b, int facilityId, string by) =>
        RequestStep(id, facilityId, by, "Cross-match", new[] { "REQUESTED", "SAMPLE" }, async (c, tx, r) =>
        {
            var result = (Clean(b.Result, 12) ?? "").ToUpperInvariant();
            if (result is not ("COMPATIBLE" or "INCOMPATIBLE" or "EMERGENCY")) throw Invalid("result", "Compatible or incompatible");
            if (result == "EMERGENCY" && r.Priority != "EMERGENCY") throw Invalid("result", "Blood without a cross-match is only for an emergency request");
            if (result != "EMERGENCY" && r.PatientGroup is null) throw new OpdConflict("Group the patient's sample first.");
            var u = await c.QuerySingleOrDefaultAsync<BbUnitDto>(UnitSql + " WHERE u.UnitId = @uid AND u.FacilityId = @facilityId", new { uid = b.UnitId, facilityId }, tx)
                ?? throw Invalid("unitId", "Choose the unit");
            if (u.Status != "AVAILABLE") throw new OpdConflict($"Unit {u.UnitNo} is {u.Status.ToLowerInvariant()}.");
            if (u.Expired) throw new OpdConflict($"Unit {u.UnitNo} has expired.");
            if (u.ComponentCode != r.ComponentCode) throw Invalid("unitId", $"The request is for {r.ComponentName}");
            var okGroup = r.PatientGroup is null ? EmergencyOk(r.Kind!, u.BloodGroup) : Compatible(r.Kind!, r.PatientGroup, u.BloodGroup);
            if (!okGroup) throw Invalid("unitId", $"A {GroupName(u.BloodGroup)} unit cannot be given to {(r.PatientGroup is null ? "an ungrouped patient" : "a " + GroupName(r.PatientGroup) + " patient")}");
            if (result != "INCOMPATIBLE" && r.Reserved + r.Issued >= r.Units) throw new OpdConflict($"{r.Units} unit{(r.Units > 1 ? "s are" : " is")} already cross-matched for this request.");
            var method = Clean(b.Method, 10)?.ToUpperInvariant();
            if (method is not (null or "IS" or "AHG" or "GEL")) throw Invalid("method", "Immediate spin, AHG or gel card");
            await c.ExecuteAsync(@"INSERT bb.CrossMatch (RequestId, UnitId, Result, Method, Note, DoneBy, Status) VALUES (@id, @uid, @result, @method, @note, @by, @status)",
                new { id, uid = u.Id, result, method, note = Clean(b.Note, 200), by, status = result == "INCOMPATIBLE" ? "REJECTED" : "RESERVED" }, tx);
            if (result != "INCOMPATIBLE")
                await c.ExecuteAsync("UPDATE bb.Unit SET Status = 'RESERVED', RequestId = @id WHERE UnitId = @uid", new { id, uid = u.Id }, tx);
            return new { u.UnitNo, result };
        });

    private async Task<BbRequestDto> CrossStep(long crossMatchId, int facilityId, string by, string action, string[] from, Func<SqlConnection, SqlTransaction, BbRequestDto, BbCrossMatchDto, Task<object>> work)
    {
        long rid;
        await using (var c0 = await _db.OpenAsync())
            rid = await c0.ExecuteScalarAsync<long?>("SELECT RequestId FROM bb.CrossMatch WHERE CrossMatchId = @crossMatchId", new { crossMatchId }) ?? throw new NotFound("Cross-match not found");
        return await RequestStep(rid, facilityId, by, action, new[] { "REQUESTED", "SAMPLE", "ISSUED", "CLOSED" }, async (c, tx, r) =>
        {
            var x = r.CrossMatches.First(m => m.Id == crossMatchId);
            if (!from.Contains(x.Status)) throw new OpdConflict($"Unit {x.UnitNo} is {x.Status.ToLowerInvariant()}.");
            return await work(c, tx, r, x);
        });
    }

    /// <summary>Takes a reserved unit back into stock.</summary>
    public Task<BbRequestDto> ReleaseAsync(long crossMatchId, int facilityId, string by) =>
        CrossStep(crossMatchId, facilityId, by, "Unit released", new[] { "RESERVED" }, async (c, tx, r, x) =>
        {
            await c.ExecuteAsync(@"UPDATE bb.CrossMatch SET Status = 'RELEASED' WHERE CrossMatchId = @xid;
                UPDATE bb.Unit SET Status = 'AVAILABLE', RequestId = NULL WHERE UnitId = @uid", new { xid = x.Id, uid = x.UnitId }, tx);
            return new { x.UnitNo };
        });

    /// <summary>Issues reserved units to the person who takes them to the patient. The request is issued when all its units are out;
    /// a ward order is then done.</summary>
    public Task<BbRequestDto> IssueAsync(long id, BbIssue b, int facilityId, string by) =>
        RequestStep(id, facilityId, by, "Issued", new[] { "REQUESTED", "SAMPLE" }, async (c, tx, r) =>
        {
            var to = Clean(b.IssuedTo, 100) ?? throw Invalid("issuedTo", "Write who is taking the blood (name, ward)");
            var ids = (b.CrossMatchIds ?? new()).Distinct().ToList();
            if (ids.Count == 0) throw Invalid("crossMatchIds", "Choose the units to issue");
            var chosen = r.CrossMatches.Where(x => ids.Contains(x.Id)).ToList();
            if (chosen.Count != ids.Count || chosen.Any(x => x.Status != "RESERVED")) throw new OpdConflict("Only units cross-matched and reserved for this request can be issued.");
            if (chosen.FirstOrDefault(x => x.ExpiresAt < DateTime.UtcNow) is { } old) throw new OpdConflict($"Unit {old.UnitNo} has expired; release it and discard it.");
            await c.ExecuteAsync(@"UPDATE bb.CrossMatch SET Status = 'ISSUED', IssuedAt = SYSUTCDATETIME(), IssuedBy = @by, IssuedTo = @to WHERE CrossMatchId IN @ids;
                UPDATE u SET Status = 'ISSUED' FROM bb.Unit u JOIN bb.CrossMatch x ON x.UnitId = u.UnitId WHERE x.CrossMatchId IN @ids",
                new { ids, by, to }, tx);
            if (r.Issued + chosen.Count >= r.Units)
            {
                await c.ExecuteAsync("UPDATE bb.Request SET Status = 'ISSUED' WHERE RequestId = @id", new { id }, tx);
                if (r.NurOrderId is { } nur)
                    await c.ExecuteAsync(@"UPDATE nur.[Order] SET Status = 'DONE', DoneAt = SYSUTCDATETIME(), DoneBy = @by, DoneNote = N'Blood issued' WHERE OrderId = @nur AND Status = 'ORDERED'",
                        new { nur, by }, tx);
            }
            return new { units = chosen.Select(x => x.UnitNo), to };
        });

    /// <summary>An issued unit comes back unused: into stock again (kept cold and unopened) or discarded.</summary>
    public Task<BbRequestDto> ReturnAsync(long crossMatchId, BbReturn b, int facilityId, string by) =>
        CrossStep(crossMatchId, facilityId, by, "Unit returned", new[] { "ISSUED" }, async (c, tx, r, x) =>
        {
            var why = Clean(b.Text, 200) ?? throw Invalid("text", "Write why the unit came back");
            var back = b.ToStock == true;
            await c.ExecuteAsync(@"UPDATE bb.CrossMatch SET Status = 'RETURNED', ReturnedAt = SYSUTCDATETIME(), ReturnReason = @why WHERE CrossMatchId = @xid;
                UPDATE bb.Unit SET Status = @st, RequestId = CASE WHEN @back = 1 THEN NULL ELSE RequestId END,
                    DiscardReason = CASE WHEN @back = 1 THEN NULL ELSE N'Returned: ' + @why END,
                    DiscardedAt = CASE WHEN @back = 1 THEN NULL ELSE SYSUTCDATETIME() END, DiscardedBy = CASE WHEN @back = 1 THEN NULL ELSE @by END WHERE UnitId = @uid;
                UPDATE bb.Request SET Status = 'SAMPLE' WHERE RequestId = @rid AND Status = 'ISSUED'",
                new { xid = x.Id, uid = x.UnitId, why, back, st = back ? "AVAILABLE" : "DISCARDED", by, rid = r.Id }, tx);
            return new { x.UnitNo, toStock = back };
        });

    public Task<BbRequestDto> TransfusedAsync(long crossMatchId, int facilityId, string by) =>
        CrossStep(crossMatchId, facilityId, by, "Transfused", new[] { "ISSUED" }, async (c, tx, r, x) =>
        {
            await c.ExecuteAsync(@"UPDATE bb.CrossMatch SET Status = 'TRANSFUSED', TransfusedAt = SYSUTCDATETIME(), TransfusedBy = @by WHERE CrossMatchId = @xid;
                UPDATE bb.Unit SET Status = 'TRANSFUSED' WHERE UnitId = @uid", new { xid = x.Id, uid = x.UnitId, by }, tx);
            return new { x.UnitNo };
        });

    /// <summary>A transfusion reaction on an issued or transfused unit (haemovigilance).</summary>
    public Task<BbRequestDto> ReactionAsync(long crossMatchId, BbReaction b, int facilityId, string by) =>
        CrossStep(crossMatchId, facilityId, by, "Transfusion reaction", new[] { "ISSUED", "TRANSFUSED" }, async (c, tx, r, x) =>
        {
            if (x.ReactionAt is not null) throw new OpdConflict("A reaction is already recorded for this unit.");
            var type = (Clean(b.Type, 20) ?? "").ToUpperInvariant();
            if (type is not ("FEBRILE" or "ALLERGIC" or "HAEMOLYTIC" or "TACO" or "TRALI" or "ANAPHYLAXIS" or "OTHER")) throw Invalid("type", "Choose the kind of reaction");
            var sev = (Clean(b.Severity, 10) ?? "").ToUpperInvariant();
            if (sev is not ("MILD" or "MODERATE" or "SEVERE")) throw Invalid("severity", "Mild, moderate or severe");
            var note = Clean(b.Note, 500) ?? throw Invalid("note", "Write the signs and what was done");
            await c.ExecuteAsync(@"UPDATE bb.CrossMatch SET ReactionAt = SYSUTCDATETIME(), ReactionType = @type, Severity = @sev, ReactionNote = @note, ReactionBy = @by WHERE CrossMatchId = @xid",
                new { xid = x.Id, type, sev, note, by }, tx);
            return new { x.UnitNo, type, sev };
        });

    /// <summary>Closes a request that needs no more blood; reserved units go back to stock.</summary>
    public Task<BbRequestDto> CloseAsync(long id, BbText b, int facilityId, string by) =>
        RequestStep(id, facilityId, by, "Closed", new[] { "REQUESTED", "SAMPLE", "ISSUED" }, async (c, tx, r) =>
        {
            var why = Clean(b.Text, 200);
            if (r.Issued == 0)
            {
                if (why is null) throw Invalid("text", "Write why the request is cancelled");
                if (r.BillId is not null || r.NurOrderId is not null)
                    throw new OpdConflict(r.BillId is not null ? "This request came with an OP bill: cancel or refund the bill line instead." : "This request came from a ward order: cancel the order on the ward.");
            }
            await c.ExecuteAsync(@"UPDATE u SET Status = 'AVAILABLE', RequestId = NULL FROM bb.Unit u JOIN bb.CrossMatch x ON x.UnitId = u.UnitId WHERE x.RequestId = @id AND x.Status = 'RESERVED';
                UPDATE bb.CrossMatch SET Status = 'RELEASED' WHERE RequestId = @id AND Status = 'RESERVED';
                UPDATE bb.Request SET Status = CASE WHEN @issued = 0 THEN 'CANCELLED' ELSE 'CLOSED' END, ClosedAt = SYSUTCDATETIME(),
                    CancelReason = @why, CancelledAt = CASE WHEN @issued = 0 THEN SYSUTCDATETIME() END, CancelledBy = CASE WHEN @issued = 0 THEN @by END WHERE RequestId = @id",
                new { id, issued = r.Issued, why, by }, tx);
            if (r.Issued > 0 && r.NurOrderId is { } nur)
                await c.ExecuteAsync("UPDATE nur.[Order] SET Status = 'DONE', DoneAt = SYSUTCDATETIME(), DoneBy = @by, DoneNote = N'Blood issued' WHERE OrderId = @nur AND Status = 'ORDERED'", new { nur, by }, tx);
            return new { why };
        });

    /// <summary>A patient's transfusions, for the doctor and the ward.</summary>
    public async Task<IEnumerable<BbRequestDto>> PatientRequestsAsync(int facilityId, string uhid)
    {
        await using var c = await _db.OpenAsync();
        var list = (await c.QueryAsync<BbRequestDto>(RequestSql + " WHERE r.FacilityId = @facilityId AND p.Uhid = @uhid AND r.Status <> 'CANCELLED' ORDER BY r.RequestedAt DESC",
            new { facilityId, uhid = Clean(uhid, 30) })).ToList();
        if (list.Count > 0)
        {
            var x = (await c.QueryAsync<BbCrossMatchDto>(CrossMatchSql + " WHERE x.RequestId IN @ids AND x.Status IN ('ISSUED', 'TRANSFUSED', 'RETURNED')", new { ids = list.Select(r => r.Id).ToArray() })).ToLookup(m => m.RequestId);
            foreach (var r in list) r.CrossMatches = x[r.Id].ToList();
        }
        return list;
    }

    public async Task<object> CountsAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QuerySingleAsync(@"SELECT
              (SELECT COUNT(*) FROM bb.Request WHERE FacilityId = @facilityId AND Status IN ('REQUESTED', 'SAMPLE')) AS requests,
              (SELECT COUNT(*) FROM bb.Request WHERE FacilityId = @facilityId AND Status IN ('REQUESTED', 'SAMPLE') AND Priority = 'EMERGENCY') AS emergency,
              (SELECT COUNT(*) FROM bb.Donation WHERE FacilityId = @facilityId AND Status IN ('COLLECTED', 'SEPARATED') AND TestedAt IS NULL) AS toTest,
              (SELECT COUNT(*) FROM bb.Donation WHERE FacilityId = @facilityId AND Status IN ('COLLECTED', 'TESTED')) AS toSeparate,
              (SELECT COUNT(*) FROM bb.Unit WHERE FacilityId = @facilityId AND Status IN ('AVAILABLE', 'RESERVED', 'QUARANTINE') AND ExpiresAt < DATEADD(DAY, 3, SYSUTCDATETIME())) AS expiring",
            new { facilityId });
    }
}
