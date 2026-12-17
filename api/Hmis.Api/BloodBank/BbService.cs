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

    private const string ComponentSql = @"SELECT t.Code, t.Name, t.Kind, t.ShelfLifeDays, t.Storage, t.DefaultMl, t.ServiceCode, s.Name AS ServiceName, s.Price, t.IsActive AS Active, t.MaxHours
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
        if (b.MaxHours is < 1 or > 72) throw Invalid("maxHours", "Prepare within 1 to 72 hours, or leave empty");
        if (await c.ExecuteAsync(@"UPDATE bb.ComponentType SET Name = @name, ShelfLifeDays = @days, Storage = @storage, DefaultMl = @ml, ServiceCode = @svc, IsActive = @active,
              MaxHours = @maxH, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE Code = @code",
            new { code, name, days, storage = Clean(b.Storage, 100), ml = b.DefaultMl, svc, active = b.Active ?? true, maxH = b.MaxHours, by }) == 0) throw new NotFound("Component not found");
        await Audit(c, null, "BbComponent", code, "U", new { name, days, svc, b.Active }, by);
        return await c.QuerySingleAsync<BbComponentDto>(ComponentSql + " WHERE t.Code = @code", new { code, facilityId });
    }

    // ================================================================== donors

    private const string DonorSql = @"SELECT d.DonorId AS Id, d.DonorNo, d.Name, d.GenderCode AS Gender, d.Dob, d.Mobile, d.BloodGroup, d.Address, d.IdProof,
               d.DeferredUntil, d.DeferReason, d.IsActive AS Active, d.RelationType, d.RelationName, d.MaritalStatus, d.Occupation, d.Email, d.City, d.District,
               d.StateCode, d.Pincode, d.IdType, d.IdLast4, d.DonorType, d.MayCall, d.PreferredContact, d.Organisation, d.Notes,
               (SELECT COUNT(*) FROM bb.Donation x WHERE x.DonorId = d.DonorId AND x.CollectionStart IS NOT NULL) AS Donations,
               (SELECT MAX(ISNULL(CollectionStart, ScreenedAt)) FROM bb.Donation x WHERE x.DonorId = d.DonorId AND x.CollectionStart IS NOT NULL) AS LastDonatedAt
          FROM bb.Donor d";

    /// <summary>Whole blood every 90 days (120 for women), and not before a deferral ends.</summary>
    private static BbDonorDto Eligible(BbDonorDto d)
    {
        DateTime? next = d.LastDonatedAt?.AddDays(d.Gender == "F" ? 120 : 90);
        if (d.DeferredUntil is { } until && (next is null || until > next)) next = until;
        d.NextEligible = next;
        return d;
    }

    public async Task<IEnumerable<BbDonorDto>> DonorsAsync(int facilityId, string? q, string? group)
    {
        await using var c = await _db.OpenAsync();
        var t = Clean(q, 60);
        return (await c.QueryAsync<BbDonorDto>("SELECT TOP (200) * FROM (" + DonorSql + @" WHERE d.FacilityId = @facilityId
               AND (@t IS NULL OR d.DonorNo = @t OR d.Mobile = @t OR d.Name LIKE '%' + @t + '%') AND (@g IS NULL OR d.BloodGroup = @g)) z
             ORDER BY ISNULL(LastDonatedAt, '19000101') DESC, Name", new { facilityId, t, g = Clean(group, 5) })).Select(x => Eligible(x));
    }

    public async Task<object> DonorAsync(int id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var d = await c.QuerySingleOrDefaultAsync<BbDonorDto>(DonorSql + " WHERE d.DonorId = @id AND d.FacilityId = @facilityId", new { id, facilityId }) ?? throw new NotFound("Donor not found");
        var list = await c.QueryAsync<BbDonationDto>(DonationSql + " WHERE n.DonorId = @id ORDER BY n.ScreenedAt DESC", new { id });
        return new { donor = Eligible(d), donations = list };
    }

    private static readonly string[] DonorTypes = { "VOLUNTARY", "REPLACEMENT", "FAMILY", "AUTOLOGOUS", "APHERESIS" };

    public async Task<BbDonorDto> SaveDonorAsync(int? id, BbDonorEdit b, int facilityId, string by)
    {
        var errs = new Dictionary<string, string[]>();
        void bad(string f, string m) => errs[f] = new[] { m };
        var name = Clean(b.Name, 150); if (name is null) bad("name", "Write the donor's name");
        var gender = Clean(b.Gender, 20); if (gender is null) bad("gender", "Choose the gender");
        var rel = Clean(b.RelationType, 3)?.ToUpperInvariant();
        if (rel is not (null or "SO" or "DO" or "WO")) bad("relationType", "Son of, daughter of or wife of");
        var relName = Clean(b.RelationName, 150); if (relName is null) bad("relationName", "Write the father's or husband's name");
        int age = 0;
        if (b.Dob is not { } dob) bad("dob", "Write the date of birth");
        else
        {
            age = Today.Year - dob.Year - (Today < dob.AddYears(Today.Year - dob.Year) ? 1 : 0);
            if (age is < 18 or > 65) bad("dob", "A donor must be 18 to 65 years old");
        }
        var mobile = Clean(b.Mobile, 15);
        if (mobile is null) bad("mobile", "Write the mobile number: the donor is called if a test needs repeating");
        else if (!System.Text.RegularExpressions.Regex.IsMatch(mobile, @"^[6-9]\d{9}$")) bad("mobile", "Mobile: 10 digits");
        var email = Clean(b.Email, 150);
        if (email is not null && !System.Text.RegularExpressions.Regex.IsMatch(email, @"^[^@\s]+@[^@\s]+\.[^@\s]+$")) bad("email", "Check the e-mail");
        var address = Clean(b.Address, 300); if (address is null) bad("address", "Write the address");
        var city = Clean(b.City, 80); if (city is null) bad("city", "Write the city, town or village");
        var pin = Clean(b.Pincode, 6);
        if (pin is not null && !System.Text.RegularExpressions.Regex.IsMatch(pin, @"^[1-9]\d{5}$")) bad("pincode", "PIN code: 6 digits");
        var idType = Clean(b.IdType, 20)?.ToUpperInvariant();
        var idNo = Clean(b.IdNumber, 30)?.Replace(" ", "");
        if (idType is not null && idNo is null && id is null) bad("idNumber", "Write the ID number (only the last 4 characters are kept)");
        var type = (Clean(b.DonorType, 12) ?? "VOLUNTARY").ToUpperInvariant();
        if (!DonorTypes.Contains(type)) bad("donorType", "Choose the donor type");
        var contact = Clean(b.PreferredContact, 10)?.ToUpperInvariant();
        if (contact is not (null or "CALL" or "SMS" or "WHATSAPP" or "EMAIL")) bad("preferredContact", "Call, SMS, WhatsApp or e-mail");
        string? group = null;
        try { group = Group(b.BloodGroup, "bloodGroup"); } catch (ValidationFailed v) { foreach (var kv in v.Errors) errs[kv.Key] = kv.Value; }
        if (errs.Count > 0) throw new ValidationFailed(errs);
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bb.Donor WHERE FacilityId = @facilityId AND Mobile = @mobile AND Name = @name AND (@id IS NULL OR DonorId <> @id)",
                new { facilityId, mobile, name, id }) > 0)
            throw new OpdConflict($"{name} with mobile {mobile} is already registered as a donor. Search for the donor instead.");
        var p = new
        {
            id, facilityId, name, gender, dob = b.Dob!.Value.ToDateTime(TimeOnly.MinValue), mobile, group, address, idp = Clean(b.IdProof, 60), by,
            rel, relName, marital = Clean(b.MaritalStatus, 20), occ = Clean(b.Occupation, 20), email, city, district = Clean(b.District, 80),
            state = Clean(b.StateCode, 10), pin, idType, last4 = idNo is null ? null : idNo[^Math.Min(4, idNo.Length)..].ToUpperInvariant(),
            type, mayCall = b.MayCall ?? true, contact, org = Clean(b.Organisation, 150), notes = Clean(b.Notes, 500)
        };
        const string sets = @"RelationType = @rel, RelationName = @relName, MaritalStatus = @marital, Occupation = @occ, Email = @email, City = @city, District = @district,
                StateCode = @state, Pincode = @pin, IdType = @idType, IdLast4 = ISNULL(@last4, IdLast4), DonorType = @type, MayCall = @mayCall, PreferredContact = @contact,
                Organisation = @org, Notes = @notes";
        if (id is null)
        {
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
            var no = await NextNo(c, tx, facilityId, "BBDONOR", "D", 3);
            id = await c.ExecuteScalarAsync<int>(@"INSERT bb.Donor (FacilityId, DonorNo, Name, GenderCode, Dob, Mobile, BloodGroup, Address, IdProof, CreatedBy)
                OUTPUT INSERTED.DonorId VALUES (@facilityId, @no, @name, @gender, @dob, @mobile, @group, @address, @idp, @by)",
                new { p.facilityId, no, p.name, p.gender, p.dob, p.mobile, p.group, p.address, p.idp, p.by }, tx);
            await c.ExecuteAsync("UPDATE bb.Donor SET " + sets + " WHERE DonorId = @newId", new { newId = id, p.rel, p.relName, p.marital, p.occ, p.email, p.city, p.district, p.state, p.pin, p.idType, p.last4, p.type, p.mayCall, p.contact, p.org, p.notes }, tx);
            await Audit(c, tx, "BbDonor", id.ToString()!, "C", new { no, name, type }, by);
            await tx.CommitAsync();
        }
        else
        {
            // the group found by testing a donation wins over what was written at registration
            if (await c.ExecuteAsync(@"UPDATE bb.Donor SET Name = @name, GenderCode = @gender, Dob = @dob, Mobile = @mobile,
                    BloodGroup = CASE WHEN EXISTS (SELECT 1 FROM bb.Donation x WHERE x.DonorId = @id AND x.BloodGroup IS NOT NULL) THEN BloodGroup ELSE @group END,
                    Address = @address, IdProof = @idp, " + sets + ", UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE DonorId = @id AND FacilityId = @facilityId", p) == 0)
                throw new NotFound("Donor not found");
            await Audit(c, null, "BbDonor", id.ToString()!, "U", new { name, mobile, group, type }, by);
        }
        return Eligible(await c.QuerySingleAsync<BbDonorDto>(DonorSql + " WHERE d.DonorId = @id", new { id }));
    }

    // ================================================================== questionnaire

    public async Task<IEnumerable<BbQuestionDto>> QuestionsAsync(bool all)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<BbQuestionDto>(@"SELECT Code, Category, Text, TextHi, AppliesTo, DeferType, DeferDays, AskWhen, SortOrder, IsActive AS Active
              FROM bb.Question WHERE @all = 1 OR IsActive = 1 ORDER BY SortOrder", new { all });
    }

    public async Task<BbQuestionDto> SaveQuestionAsync(string code, BbQuestionEdit b, string by, bool create)
    {
        code = (Clean(code, 20) ?? throw Invalid("code", "Give the question a short code")).ToUpperInvariant();
        var text = Clean(b.Text, 300) ?? throw Invalid("text", "Write the question");
        var cat = (Clean(b.Category, 12) ?? "ILLNESS").ToUpperInvariant();
        if (cat is not ("TODAY" or "ILLNESS" or "PROCEDURE" or "MEDICINE" or "RISK" or "WOMEN")) throw Invalid("category", "Choose the section");
        var dt = (Clean(b.DeferType, 12) ?? "TEMP").ToUpperInvariant();
        if (dt is not ("TEMP" or "PERM" or "NO_PLATELETS" or "NOTE")) throw Invalid("deferType", "Choose what a yes means");
        var days = b.DeferDays ?? 0;
        if (days is < 0 or > 3650) throw Invalid("deferDays", "0 to 3650 days");
        var forWho = (Clean(b.AppliesTo, 1) ?? "A").ToUpperInvariant();
        if (forWho is not ("A" or "F")) throw Invalid("appliesTo", "Everyone or women");
        await using var c = await _db.OpenAsync();
        var p = new { code, cat, text, hi = Clean(b.TextHi, 300), forWho, dt, days, when = b.AskWhen ?? false, sort = b.SortOrder ?? 999, active = b.Active ?? true, by };
        if (create)
        {
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bb.Question WHERE Code = @code", new { code }) > 0) throw Invalid("code", "This code is used already");
            await c.ExecuteAsync(@"INSERT bb.Question (Code, Category, Text, TextHi, AppliesTo, DeferType, DeferDays, AskWhen, SortOrder, IsActive, UpdatedAt, UpdatedBy)
                VALUES (@code, @cat, @text, @hi, @forWho, @dt, @days, @when, @sort, @active, SYSUTCDATETIME(), @by)", p);
        }
        else if (await c.ExecuteAsync(@"UPDATE bb.Question SET Category = @cat, Text = @text, TextHi = @hi, AppliesTo = @forWho, DeferType = @dt, DeferDays = @days,
                AskWhen = @when, SortOrder = @sort, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE Code = @code", p) == 0)
            throw new NotFound("Question not found");
        await Audit(c, null, "BbQuestion", code, create ? "C" : "U", new { text, dt, days }, by);
        return (await QuestionsAsync(true)).First(q => q.Code == code);
    }

    // ================================================================== camps

    private const string CampSql = @"SELECT c.CampId AS Id, c.CampNo, c.Name, c.Organiser, c.OrganiserContact, c.Venue, c.City, c.CampDate, c.StartTime, c.EndTime, c.TargetUnits,
               c.MedicalOfficer, c.Team, c.Status, c.Note,
               (SELECT COUNT(*) FROM bb.Donation x WHERE x.CampId = c.CampId) AS Registered,
               (SELECT COUNT(*) FROM bb.Donation x WHERE x.CampId = c.CampId AND x.Status = 'DEFERRED') AS Deferred,
               (SELECT COUNT(*) FROM bb.Donation x WHERE x.CampId = c.CampId AND x.CollectionStart IS NOT NULL) AS Collected
          FROM bb.Camp c";

    public async Task<IEnumerable<BbCampDto>> CampsAsync(int facilityId, string? show)
    {
        await using var c = await _db.OpenAsync();
        var upcoming = (Clean(show, 10) ?? "ALL").ToUpperInvariant() == "UPCOMING";
        return await c.QueryAsync<BbCampDto>(CampSql + @" WHERE c.FacilityId = @facilityId AND (@upcoming = 0 OR (c.Status = 'PLANNED' AND c.CampDate >= @today) OR (c.Status <> 'CANCELLED' AND c.CampDate = @today))
             ORDER BY c.CampDate DESC", new { facilityId, upcoming, today = Today.ToDateTime(TimeOnly.MinValue) });
    }

    public async Task<BbCampDto> SaveCampAsync(int? id, BbCampEdit b, int facilityId, string by)
    {
        var name = Clean(b.Name, 150) ?? throw Invalid("name", "Give the camp a name");
        var venue = Clean(b.Venue, 300) ?? throw Invalid("venue", "Write where the camp is held");
        var date = b.CampDate ?? throw Invalid("campDate", "Choose the date");
        TimeSpan? time(string? s, string f) => Clean(s, 8) is { } x ? (TimeSpan.TryParse(x, out var t) ? t : throw Invalid(f, "Time as HH:MM")) : null;
        var start = time(b.StartTime, "startTime"); var end = time(b.EndTime, "endTime");
        if (start is not null && end is not null && end <= start) throw Invalid("endTime", "The camp must end after it starts");
        var status = (Clean(b.Status, 10) ?? "PLANNED").ToUpperInvariant();
        if (status is not ("PLANNED" or "HELD" or "CANCELLED")) throw Invalid("status", "Planned, held or cancelled");
        if (b.TargetUnits is < 0 or > 5000) throw Invalid("targetUnits", "Target 0 to 5000 units");
        await using var c = await _db.OpenAsync();
        var p = new { id, facilityId, name, org = Clean(b.Organiser, 150), orgc = Clean(b.OrganiserContact, 100), venue, city = Clean(b.City, 80), date = date.ToDateTime(TimeOnly.MinValue),
                      start, end, target = b.TargetUnits, mo = Clean(b.MedicalOfficer, 100), team = Clean(b.Team, 500), status, note = Clean(b.Note, 500), by };
        if (id is null)
        {
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
            var no = await NextNo(c, tx, facilityId, "BBCAMP", "C", 2);
            id = await c.ExecuteScalarAsync<int>(@"INSERT bb.Camp (FacilityId, CampNo, Name, Organiser, OrganiserContact, Venue, City, CampDate, StartTime, EndTime, TargetUnits, MedicalOfficer, Team, Status, Note, CreatedBy)
                OUTPUT INSERTED.CampId VALUES (@facilityId, @no, @name, @org, @orgc, @venue, @city, @date, @start, @end, @target, @mo, @team, @status, @note, @by)",
                new { p.facilityId, no, p.name, p.org, p.orgc, p.venue, p.city, p.date, p.start, p.end, p.target, p.mo, p.team, p.status, p.note, p.by }, tx);
            await Audit(c, tx, "BbCamp", id.ToString()!, "C", new { no, name, date }, by);
            await tx.CommitAsync();
        }
        else
        {
            if (await c.ExecuteAsync(@"UPDATE bb.Camp SET Name = @name, Organiser = @org, OrganiserContact = @orgc, Venue = @venue, City = @city, CampDate = @date, StartTime = @start,
                    EndTime = @end, TargetUnits = @target, MedicalOfficer = @mo, Team = @team, Status = @status, Note = @note, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                  WHERE CampId = @id AND FacilityId = @facilityId", p) == 0) throw new NotFound("Camp not found");
            await Audit(c, null, "BbCamp", id.ToString()!, "U", new { name, date, status }, by);
        }
        return await c.QuerySingleAsync<BbCampDto>(CampSql + " WHERE c.CampId = @id", new { id });
    }

    // ================================================================== donations

    private const string DonationSql = @"SELECT n.DonationId AS Id, n.BagNo, n.DonorId, d.DonorNo, d.Name AS DonorName, d.GenderCode AS Gender, d.Dob, n.DonationType,
               p.Uhid AS ForUhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS ForPatientName, ISNULL(cp.Name, n.CampName) AS CampName, n.CampId, cp.CampNo,
               n.WeightKg, n.HbGdl, CAST(n.BpSys AS int) AS BpSys, CAST(n.BpDia AS int) AS BpDia, CAST(n.Pulse AS int) AS Pulse, n.TempC, n.Accepted, n.DeferReason,
               n.BagType, CAST(n.VolumeMl AS int) AS VolumeMl, n.Status, n.ScreenedAt, n.ScreenedBy, n.BloodGroup, d.BloodGroup AS DonorGroup,
               RTRIM(n.Hiv) AS Hiv, RTRIM(n.Hbsag) AS Hbsag, RTRIM(n.Hcv) AS Hcv, RTRIM(n.Syphilis) AS Syphilis, RTRIM(n.Malaria) AS Malaria,
               n.AntibodyScreen, n.TestedAt, n.TestedBy, n.SeparatedAt, n.DiscardReason,
               n.Answers, n.MedicineNote, n.ConsentAt, n.ConsentLanguage, n.ConsentWitness, CAST(CASE WHEN n.Signature IS NULL THEN 0 ELSE 1 END AS bit) AS Signed,
               n.HbMethod, CAST(n.HeightCm AS int) AS HeightCm, n.GeneralOk, n.ArmOk, n.ExamNote, n.ExaminedAt, n.ExaminedBy, n.DeferType, n.DeferUntil, n.NoPlatelets,
               n.BagMake, n.BagLot, n.BagExpiry, n.Anticoagulant, n.SegmentNo, n.Arm, n.CollectionStart, n.CollectionEnd, CAST(n.CollectedMl AS int) AS CollectedMl,
               n.CollectionResult, n.Phlebotomist, n.CollectionNote, n.ReactionType, n.ReactionSeverity, n.ReactionAt, n.ReactionCare,
               CAST(n.ObservedMinutes AS int) AS ObservedMinutes, n.Refreshment, n.CertificateGiven, n.AftercareAt,
               n.AntiA, n.AntiB, n.AntiAB, n.AntiD, n.ACells, n.BCells, n.OCells, n.WeakD, n.GroupMethod, n.GroupNote, n.GroupedAt, n.GroupedBy, n.GroupResolvedBy,
               n.NotifyStatus, n.NotifiedAt, n.NotifiedBy, n.NotifyMethod, n.ReferredTo, n.NotifyNote, n.ReleasedAt, n.ReleasedBy
          FROM bb.Donation n JOIN bb.Donor d ON d.DonorId = n.DonorId LEFT JOIN pat.Patient p ON p.PatientId = n.ForPatientId
          LEFT JOIN bb.Camp cp ON cp.CampId = n.CampId";

    private const string UnitSql = @"SELECT u.UnitId AS Id, u.UnitNo, u.DonationId, n.BagNo, u.ComponentCode, t.Name AS ComponentName, t.Kind, u.BloodGroup, CAST(u.VolumeMl AS int) AS VolumeMl,
               u.CollectedAt, u.ExpiresAt, CAST(CASE WHEN u.ExpiresAt < SYSUTCDATETIME() THEN 1 ELSE 0 END AS bit) AS Expired, u.Source, u.SourceNote, u.Status,
               u.RequestId, r.RequestNo, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName, u.DiscardReason,
               u.PreparedAt, u.Location, u.ReleasedAt, (SELECT COUNT(*) FROM bb.Qc q WHERE q.UnitId = u.UnitId) AS QcCount
          FROM bb.Unit u JOIN bb.ComponentType t ON t.Code = u.ComponentCode LEFT JOIN bb.Donation n ON n.DonationId = u.DonationId
          LEFT JOIN bb.Request r ON r.RequestId = u.RequestId LEFT JOIN pat.Patient p ON p.PatientId = r.PatientId";

    /// <summary>Donations. OPEN: collected bags still to test or to separate. QUEUE: today's donors still in the donor area
    /// (to examine, to bleed, in after-care). DAY: all on a day.</summary>
    public async Task<IEnumerable<BbDonationDto>> DonationsAsync(int facilityId, DateOnly? date, string? show, string? q)
    {
        await using var c = await _db.OpenAsync();
        var t = Clean(q, 60);
        var list = (await c.QueryAsync<BbDonationDto>(DonationSql + @"
             WHERE n.FacilityId = @facilityId
               AND (@t IS NOT NULL
                    OR (@show = 'OPEN' AND ((n.Status IN ('COLLECTED', 'TESTED', 'SEPARATED') AND (n.GroupedAt IS NULL OR n.TestedAt IS NULL OR n.SeparatedAt IS NULL
                            OR EXISTS (SELECT 1 FROM bb.Unit q WHERE q.DonationId = n.DonationId AND q.Status = 'QUARANTINE'))) OR n.NotifyStatus = 'PENDING'))
                    OR (@show = 'GROUP' AND n.Status IN ('COLLECTED', 'TESTED', 'SEPARATED') AND n.GroupedAt IS NULL)
                    OR (@show = 'TTI' AND n.Status IN ('COLLECTED', 'TESTED', 'SEPARATED') AND n.TestedAt IS NULL)
                    OR (@show = 'SEPARATE' AND n.Status IN ('COLLECTED', 'TESTED'))
                    OR (@show = 'RELEASE' AND n.Status <> 'DISCARDED' AND n.GroupedAt IS NOT NULL AND n.TestedAt IS NOT NULL
                        AND EXISTS (SELECT 1 FROM bb.Unit q WHERE q.DonationId = n.DonationId AND q.Status = 'QUARANTINE'))
                    OR (@show = 'INFORM' AND n.NotifyStatus = 'PENDING')
                    OR (@show = 'QUEUE' AND CAST(DATEADD(MINUTE, @off, n.ScreenedAt) AS date) = @today
                        AND (n.Status IN ('SCREENING', 'FIT') OR (n.CollectionStart IS NOT NULL AND n.AftercareAt IS NULL)))
                    OR (@show = 'DAY' AND CAST(DATEADD(MINUTE, @off, n.ScreenedAt) AS date) = @day))
               AND (@t IS NULL OR n.BagNo = @t OR d.DonorNo = @t OR d.Mobile = @t OR d.Name LIKE '%' + @t + '%')
             ORDER BY n.ScreenedAt DESC", new { facilityId, t, show = (Clean(show, 10) ?? "OPEN").ToUpperInvariant(), day = date ?? Today, today = Today, off = _off })).ToList();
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
        d.Tti = (await c.QueryAsync<BbTtiDto>(@"SELECT TtiTestId AS Id, Marker, CAST(Run AS int) AS Run, Method, KitName, KitLot, KitExpiry, OdValue, CutOff, Result, DoneAt, DoneBy
              FROM bb.TtiTest WHERE DonationId = @id ORDER BY Marker, Run", new { id }, tx)).ToList();
        return d;
    }

    public async Task<BbDonationDto> DonationAsync(long id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await Donation(c, null, id, facilityId);
    }

    public async Task<object> SignatureAsync(long id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return new { signature = await c.ExecuteScalarAsync<string?>("SELECT Signature FROM bb.Donation WHERE DonationId = @id AND FacilityId = @facilityId", new { id, facilityId }) };
    }

    /// <summary>
    /// Step 1. The donor answers the questionnaire and gives informed consent, signed on screen.
    /// A "yes" to a deferring question defers the donor at once (temporary from the date given, or permanent);
    /// otherwise the donor waits for the medical officer (SCREENING).
    /// </summary>
    public async Task<BbDonationDto> StartVisitAsync(BbVisitStart b, int facilityId, string by)
    {
        var type = (Clean(b.DonationType, 12) ?? "VOLUNTARY").ToUpperInvariant();
        if (!DonorTypes.Contains(type)) throw Invalid("donationType", "Choose the type of donation");
        if (b.ConsentRead != true || b.ConsentTests != true || b.ConsentResults != true || b.ConsentTruthful != true)
            throw Invalid("consent", "The donor must agree to every point of the consent");
        var sig = Clean(b.Signature, 200_000);
        if (sig is null || !sig.StartsWith("data:image/png;base64,", StringComparison.Ordinal)) throw Invalid("signature", "The donor must sign on the screen");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable);
        var d = Eligible(await c.QuerySingleOrDefaultAsync<BbDonorDto>(DonorSql + " WHERE d.DonorId = @id AND d.FacilityId = @facilityId", new { id = b.DonorId, facilityId }, tx)
            ?? throw Invalid("donorId", "Choose the donor"));
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bb.Donation WHERE DonorId = @id AND Status IN ('SCREENING', 'FIT')", new { id = d.Id }, tx) > 0)
            throw new OpdConflict($"{d.Name} already has a donation in progress. Continue it instead.");
        if (d.NextEligible is { } next && next.Date > Today.ToDateTime(TimeOnly.MinValue))
            throw new OpdConflict(d.DeferredUntil is { } u && u >= next
                ? $"{d.Name} is deferred until {(u.Year == 9999 ? "further notice" : u.ToString("dd-MM-yyyy"))}: {d.DeferReason}."
                : $"{d.Name} last gave blood on {d.LastDonatedAt:dd-MM-yyyy}; the next donation can be from {next:dd-MM-yyyy}.");
        var age = d.Dob is { } dob ? (int)((Today.ToDateTime(TimeOnly.MinValue) - dob).TotalDays / 365.25) : 0;
        if (age is < 18 or > 65) throw new OpdConflict($"{d.Name} is {age}: donors must be 18 to 65.");
        if (d.Donations == 0 && age > 60) throw new OpdConflict("A first-time donor must not be over 60.");
        long? forPatient = null;
        if (type == "REPLACEMENT" || type == "FAMILY" || type == "AUTOLOGOUS")
        {
            var uh = Clean(b.ForUhid, 30) ?? throw Invalid("forUhid", "Write the UHID of the patient this donation is for");
            forPatient = await c.ExecuteScalarAsync<long?>("SELECT PatientId FROM pat.Patient WHERE Uhid = @u", new { u = uh.ToUpperInvariant() }, tx)
                ?? throw Invalid("forUhid", "No patient with this UHID");
        }
        if (b.CampId is { } campId && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bb.Camp WHERE CampId = @campId AND FacilityId = @facilityId AND Status <> 'CANCELLED'", new { campId, facilityId }, tx) == 0)
            throw Invalid("campId", "Choose a camp that is not cancelled");

        // the questionnaire: every active question for this donor must be answered
        var qs = (await c.QueryAsync<BbQuestionDto>("SELECT Code, Category, Text, AppliesTo, DeferType, DeferDays, AskWhen FROM bb.Question WHERE IsActive = 1", transaction: tx))
            .Where(q => q.AppliesTo == "A" || (q.AppliesTo == "F" && d.Gender == "F")).ToList();
        var ans = (b.Answers ?? new()).Where(a => a.Code is not null).GroupBy(a => a.Code!.ToUpperInvariant()).ToDictionary(g => g.Key, g => g.First());
        var missing = qs.Where(q => !ans.ContainsKey(q.Code)).Select(q => q.Text).ToList();
        if (missing.Count > 0) throw Invalid("answers", $"Answer every question ({missing.Count} not answered): {missing[0]}");
        DateOnly? until = null; bool perm = false, noPlt = false; var reasons = new List<string>();
        foreach (var q in qs)
        {
            var a = ans[q.Code];
            if (!a.Yes) continue;
            if (a.When is { } w && w > Today) throw Invalid("answers", $"The date for “{q.Text}” is in the future");
            switch (q.DeferType)
            {
                case "PERM": perm = true; reasons.Add(q.Text); break;
                case "NO_PLATELETS": noPlt = true; break;
                case "TEMP":
                    var end = q.DeferDays == 0 ? Today : (a.When ?? Today).AddDays(q.DeferDays);
                    if (q.DeferDays == 0 || end > Today) { reasons.Add(q.Text); if (until is null || end > until) until = end; }
                    break;
            }
        }
        var deferred = perm || until is not null;
        var reason = deferred ? Trunc(string.Join("; ", reasons), 200) : null;
        var status = deferred ? "DEFERRED" : "SCREENING";
        var answersJson = JsonSerializer.Serialize(qs.Select(q => new { code = q.Code, yes = ans[q.Code].Yes, when = ans[q.Code].When }), Json);
        var id = await c.ExecuteScalarAsync<long>(@"INSERT bb.Donation (FacilityId, DonorId, DonationType, ForPatientId, CampId, Accepted, DeferReason, Status, ScreenedBy,
                Answers, MedicineNote, ConsentAt, ConsentLanguage, ConsentWitness, Signature, DeferType, DeferUntil, NoPlatelets)
            OUTPUT INSERTED.DonationId VALUES (@facilityId, @donor, @type, @forPatient, @camp, 0, @reason, @status, @by,
                @answersJson, @med, SYSUTCDATETIME(), @lang, @witness, @sig, @dtype, @until, @noPlt)",
            new { facilityId, donor = d.Id, type, forPatient, camp = b.CampId, reason, status, by, answersJson, med = Clean(b.MedicineNote, 300),
                  lang = Clean(b.ConsentLanguage, 10) ?? "en", witness = Clean(b.ConsentWitness, 50) ?? by, sig,
                  dtype = perm ? "PERM" : until is not null ? "TEMP" : null, until = perm ? new DateTime(9999, 12, 31) : until?.ToDateTime(TimeOnly.MinValue), noPlt }, tx);
        if (deferred) await DeferDonor(c, tx, d.Id, perm ? new DateOnly(9999, 12, 31) : until!.Value, reason!, by);
        await Audit(c, tx, "BbDonation", id.ToString(), "C", new { d.DonorNo, type, deferred = reason }, by);
        await tx.CommitAsync();
        return await Donation(c, null, id, facilityId);
    }

    private static string Trunc(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private Task DeferDonor(SqlConnection c, IDbTransaction tx, int donorId, DateOnly until, string reason, string by) =>
        until <= Today ? Task.CompletedTask
            : c.ExecuteAsync(@"UPDATE bb.Donor SET DeferredUntil = @u, DeferReason = @reason, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                  WHERE DonorId = @donorId AND (DeferredUntil IS NULL OR DeferredUntil < @u)",
                new { donorId, u = until.ToDateTime(TimeOnly.MinValue), reason = Trunc(reason, 200), by }, tx);

    /// <summary>
    /// Step 2. The medical officer's examination. FIT needs every limit met: weight ≥ 45 kg (≥ 55 kg for 450 mL), Hb ≥ 12.5 g/dL,
    /// pulse 60–100 and regular, BP 100–140 / 60–90, temperature ≤ 37.5 °C, general condition and the arm fine. FIT gives the bag number.
    /// DEFER records the reason and the period (or permanent).
    /// </summary>
    public Task<BbDonationDto> ExamAsync(long id, BbExam b, int facilityId, string by) =>
        DonationStep(id, facilityId, by, "Examined", async (c, tx, d) =>
        {
            if (d.Status != "SCREENING") throw new OpdConflict($"This donation is {d.Status.ToLowerInvariant()}; it is not waiting for the medical officer.");
            var decision = (Clean(b.Decision, 6) ?? "").ToUpperInvariant();
            if (decision is not ("FIT" or "DEFER")) throw Invalid("decision", "Fit or defer");
            var method = Clean(b.HbMethod, 12)?.ToUpperInvariant();
            if (method is not (null or "CUSO4" or "HEMOCUE" or "ANALYSER")) throw Invalid("hbMethod", "Choose how Hb was measured");
            if (b.HeightCm is < 100 or > 230) throw Invalid("heightCm", "Height 100 to 230 cm");
            string? bag = null, bagType = null, reason = null, dtype = null; int? vol = null; DateOnly? until = null;
            if (decision == "FIT")
            {
                var errs = new Dictionary<string, string[]>();
                void need(bool ok, string f, string m) { if (!ok) errs[f] = new[] { m }; }
                vol = b.VolumeMl ?? 350;
                need(vol is 350 or 450, "volumeMl", "Bag of 350 or 450 mL");
                need(b.WeightKg is { } w && w >= (vol == 450 ? 55 : 45) && w <= 250, "weightKg", vol == 450 ? "Weight at least 55 kg for a 450 mL bag" : "Weight at least 45 kg");
                need(b.HbGdl is >= 12.5m and <= 20m, "hbGdl", "Haemoglobin at least 12.5 g/dL");
                need(method is not null, "hbMethod", "Choose how Hb was measured");
                need(b.Pulse is >= 60 and <= 100, "pulse", "Pulse 60 to 100 a minute, regular");
                need(b.BpSys is >= 100 and <= 140 && b.BpDia is >= 60 and <= 90, "bpSys", "Blood pressure 100–140 / 60–90 mmHg");
                need(b.TempC is >= 35m and <= 37.5m, "tempC", "Temperature not above 37.5 °C");
                need(b.GeneralOk == true, "generalOk", "General condition must be fine");
                need(b.ArmOk == true, "armOk", "The veins and the skin at the site must be fine");
                bagType = (Clean(b.BagType, 10) ?? "TRIPLE").ToUpperInvariant();
                need(bagType is "SINGLE" or "DOUBLE" or "TRIPLE" or "QUAD", "bagType", "Choose the bag");
                if (errs.Count > 0) throw new ValidationFailed(errs);
                bag = await NextNo(c, tx, facilityId, "BBBAG", "B", 4);
            }
            else
            {
                reason = Clean(b.DeferReason, 200) ?? throw Invalid("deferReason", "Write why the donor is deferred");
                var days = b.DeferDays ?? 0;
                if (days is < 0 or > 3650) throw Invalid("deferDays", "Deferral: 0 to 3650 days");
                dtype = b.Permanent == true ? "PERM" : "TEMP";
                until = b.Permanent == true ? new DateOnly(9999, 12, 31) : Today.AddDays(days);
                await DeferDonor(c, tx, d.DonorId, until.Value, reason, by);
            }
            await c.ExecuteAsync(@"UPDATE bb.Donation SET WeightKg = @w, HeightCm = @h, HbGdl = @hb, HbMethod = @method, BpSys = @sys, BpDia = @dia, Pulse = @pulse, TempC = @temp,
                    GeneralOk = @gen, ArmOk = @arm, ExamNote = @note, ExaminedAt = SYSUTCDATETIME(), ExaminedBy = @by,
                    Status = @status, Accepted = @acc, BagNo = @bag, BagType = @bagType, VolumeMl = @vol, DeferReason = @reason, DeferType = @dtype, DeferUntil = @until
                  WHERE DonationId = @id",
                new { id, w = b.WeightKg, h = (short?)b.HeightCm, hb = b.HbGdl, method, sys = (short?)b.BpSys, dia = (short?)b.BpDia, pulse = (short?)b.Pulse, temp = b.TempC,
                      gen = b.GeneralOk, arm = b.ArmOk, note = Clean(b.Note, 300), by, status = decision == "FIT" ? "FIT" : "DEFERRED", acc = decision == "FIT", bag, bagType,
                      vol = (short?)vol, reason, dtype, until = until?.ToDateTime(TimeOnly.MinValue) }, tx);
            return new { decision, bag, reason };
        });

    /// <summary>
    /// Step 3. Phlebotomy. Volume within ±10 % of the bag (315–385 / 405–495 mL) is complete; less is LOW (red cells only),
    /// more is OVER (red cells only); STOPPED (donor reaction, vein lost) keeps the record and discards the bag.
    /// Bleeding over 12 minutes: no platelets or plasma from the bag.
    /// </summary>
    public Task<BbDonationDto> CollectAsync(long id, BbCollect b, int facilityId, string by) =>
        DonationStep(id, facilityId, by, "Collected", async (c, tx, d) =>
        {
            if (d.Status != "FIT") throw new OpdConflict($"This donation is {d.Status.ToLowerInvariant()}; it is not ready for collection.");
            var errs = new Dictionary<string, string[]>();
            void need(bool ok, string f, string m) { if (!ok) errs[f] = new[] { m }; }
            var make = Clean(b.BagMake, 60); need(make is not null, "bagMake", "Write the bag make");
            var lot = Clean(b.BagLot, 30); need(lot is not null, "bagLot", "Write the bag lot number");
            need(b.BagExpiry is { } ex && ex > Today, "bagExpiry", "The bag must be within its expiry date");
            var ac = Clean(b.Anticoagulant, 12)?.ToUpperInvariant(); need(ac is "CPDA1" or "CPD_SAGM", "anticoagulant", "CPDA-1 or CPD with SAGM");
            var arm = Clean(b.Arm, 1)?.ToUpperInvariant(); need(arm is "L" or "R", "arm", "Left or right arm");
            var res = (Clean(b.Result, 10) ?? "COMPLETE").ToUpperInvariant(); need(res is "COMPLETE" or "LOW" or "OVER" or "STOPPED", "result", "Choose how the collection went");
            need(b.Start is not null, "start", "Write when the needle went in");
            need(b.End is not null && b.Start is not null && b.End > b.Start && (b.End - b.Start)!.Value.TotalMinutes <= 60, "end", "End time must be after the start (within an hour)");
            need(b.Start is null || b.Start <= DateTime.UtcNow.AddMinutes(5), "start", "The start time is in the future");
            need(b.CollectedMl is >= 0 and <= 600, "collectedMl", "Volume collected (mL), 0 to 600");
            if (errs.Count > 0) throw new ValidationFailed(errs);
            var vol = d.VolumeMl ?? 350;
            int lo = vol == 450 ? 405 : 315, hi = vol == 450 ? 495 : 385;
            if (res == "COMPLETE" && (b.CollectedMl < lo || b.CollectedMl > hi))
                throw Invalid("collectedMl", $"{b.CollectedMl} mL is outside {lo}–{hi} mL for a {vol} mL bag: choose low or over-collected");
            var slow = (b.End - b.Start)!.Value.TotalMinutes > 12;
            var note = Clean(b.Note, 300);
            if (res == "STOPPED" && note is null) throw Invalid("note", "Write why the collection was stopped");
            var fromStock = await BbSupportService.UseAsync(c, tx, facilityId, "BAG", null, lot, 1, d.BagNo, Today, by);   // the bag, when its lot is in the stock register
            await c.ExecuteAsync(@"UPDATE bb.Donation SET BagMake = @make, BagLot = @lot, BagExpiry = @exp, Anticoagulant = @ac, SegmentNo = @seg, Arm = @arm,
                    CollectionStart = @start, CollectionEnd = @end, CollectedMl = @ml, CollectionResult = @res, Phlebotomist = @by, CollectionNote = @note,
                    NoPlatelets = CASE WHEN @noPlt = 1 THEN 1 ELSE NoPlatelets END,
                    Status = CASE WHEN @res = 'STOPPED' THEN 'DISCARDED' ELSE 'COLLECTED' END,
                    DiscardReason = CASE WHEN @res = 'STOPPED' THEN N'Collection stopped: ' + @note END,
                    DiscardedAt = CASE WHEN @res = 'STOPPED' THEN SYSUTCDATETIME() END, DiscardedBy = CASE WHEN @res = 'STOPPED' THEN @by END
                  WHERE DonationId = @id",
                new { id, make, lot, exp = b.BagExpiry!.Value.ToDateTime(TimeOnly.MinValue), ac, seg = Clean(b.SegmentNo, 20), arm, start = b.Start, end = b.End,
                      ml = (short?)b.CollectedMl, res, by, note, noPlt = slow || res is "LOW" or "OVER" }, tx);
            return new { res, ml = b.CollectedMl, slow, fromStock };
        });

    /// <summary>Step 4. After the donation: observation, refreshment, certificate, and any adverse reaction in the donor (donor haemovigilance).</summary>
    public Task<BbDonationDto> AftercareAsync(long id, BbAftercare b, int facilityId, string by) =>
        DonationStep(id, facilityId, by, "After-care", async (c, tx, d) =>
        {
            if (d.CollectionStart is null) throw new OpdConflict("Collection has not started for this donation.");
            var type = Clean(b.ReactionType, 20)?.ToUpperInvariant();
            if (type is not (null or "VASOVAGAL" or "HAEMATOMA" or "NERVE" or "ARTERY" or "ALLERGY" or "OTHER")) throw Invalid("reactionType", "Choose the kind of reaction");
            string? sev = null, when = null, care = null;
            if (type is not null)
            {
                sev = Clean(b.ReactionSeverity, 10)?.ToUpperInvariant();
                if (sev is not ("MILD" or "MODERATE" or "SEVERE")) throw Invalid("reactionSeverity", "Mild, moderate or severe");
                when = Clean(b.ReactionAt, 10)?.ToUpperInvariant();
                if (when is not ("DURING" or "AFTER" or "LATER")) throw Invalid("reactionAt", "During, just after or later");
                care = Clean(b.ReactionCare, 300) ?? throw Invalid("reactionCare", "Write what was done for the donor");
            }
            if (b.ObservedMinutes is < 0 or > 240) throw Invalid("observedMinutes", "Observation 0 to 240 minutes");
            await c.ExecuteAsync(@"UPDATE bb.Donation SET ObservedMinutes = @obs, Refreshment = @ref, CertificateGiven = @cert,
                    ReactionType = @type, ReactionSeverity = @sev, ReactionAt = @when, ReactionCare = @care, AftercareAt = SYSUTCDATETIME(), AftercareBy = @by WHERE DonationId = @id",
                new { id, obs = (short?)b.ObservedMinutes, @ref = b.Refreshment, cert = b.CertificateGiven, type, sev, when, care, by }, tx);
            return new { type, sev };
        });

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

    // ================================================================== lab: grouping, TTI, components, release

    private static readonly string[] Reactions = { "0", "W", "1+", "2+", "3+", "4+" };
    private static readonly string[] Markers = { "HIV", "HBSAG", "HCV", "SYPHILIS", "MALARIA" };
    private static readonly Dictionary<string, string> MarkerName = new() { ["HIV"] = "HIV", ["HBSAG"] = "HBsAg", ["HCV"] = "HCV", ["SYPHILIS"] = "Syphilis", ["MALARIA"] = "Malaria" };
    private static string? Reaction(string? v, string f, bool required = true)
    {
        var x = Clean(v, 3)?.ToUpperInvariant().Replace("W+", "W");
        if (x is null) return required ? throw Invalid(f, "Write the reaction (0, w, 1+ to 4+)") : null;
        return Reactions.Contains(x) ? x : throw Invalid(f, "Reaction: 0, w, 1+, 2+, 3+ or 4+");
    }
    private static bool Pos(string? r) => r is not null and not "0";

    /// <summary>
    /// ABO and Rh grouping of a bag. Forward: anti-A, anti-B (and anti-AB), anti-D. Reverse: A, B and O cells.
    /// The forward and reverse groups must agree and the O cells must not react; otherwise it is a discrepancy, and only
    /// the medical officer can give the group (after the work-up), with a note. A D-negative bag must have a weak D test:
    /// weak D positive is labelled D positive.
    /// </summary>
    public Task<BbDonationDto> GroupAsync(long id, BbGrouping b, bool isMo, int facilityId, string by) =>
        DonationStep(id, facilityId, by, "Grouped", async (c, tx, d) =>
        {
            if (d.CollectionStart is null || d.Status is "DISCARDED" or "DEFERRED") throw new OpdConflict($"This bag is {d.Status.ToLowerInvariant()}.");
            if (d.Units.Any(u => u.Status is "AVAILABLE" or "RESERVED" or "ISSUED" or "TRANSFUSED")) throw new OpdConflict("Units of this bag are released; the group cannot change now.");
            var aA = Reaction(b.AntiA, "antiA"); var aB = Reaction(b.AntiB, "antiB"); var aAB = Reaction(b.AntiAB, "antiAB", false); var aD = Reaction(b.AntiD, "antiD");
            var cA = Reaction(b.ACells, "aCells"); var cB = Reaction(b.BCells, "bCells"); var cO = Reaction(b.OCells, "oCells");
            var fwd = (Pos(aA), Pos(aB)) switch { (true, true) => "AB", (true, false) => "A", (false, true) => "B", _ => "O" };
            var rev = (Pos(cA), Pos(cB)) switch { (false, false) => "AB", (false, true) => "A", (true, false) => "B", _ => "O" };
            var problems = new List<string>();
            if (fwd != rev) problems.Add($"forward {fwd}, reverse {rev}");
            if (Pos(cO)) problems.Add("O cells react (irregular antibody or auto-antibody)");
            if (aAB is not null && Pos(aAB) != (fwd != "O")) problems.Add("anti-AB does not match anti-A / anti-B");
            if (new[] { aA, aB, aD, cA, cB }.Contains("W")) problems.Add("weak reaction");
            string? weakD = null;
            if (!Pos(aD))
            {
                weakD = Clean(b.WeakD, 3)?.ToUpperInvariant();
                if (weakD is not ("POS" or "NEG")) throw Invalid("weakD", "A D-negative bag needs the weak D test");
            }
            var rh = Pos(aD) || weakD == "POS" ? "P" : "N";
            var method = Clean(b.Method, 10)?.ToUpperInvariant() ?? "TUBE";
            if (method is not ("TUBE" or "GEL" or "MICROPLATE")) throw Invalid("method", "Tube, gel card or microplate");
            var ab = (Clean(b.AntibodyScreen, 3) ?? "").ToUpperInvariant();
            if (ab is not ("NEG" or "POS")) throw Invalid("antibodyScreen", "Write the antibody screen: negative or positive");
            var note = Clean(b.Note, 300);
            string group; string? resolvedBy = null;
            if (problems.Count > 0)
            {
                var res = Group(b.ResolveGroup, "resolveGroup");
                if (res is null) throw Invalid("resolveGroup", "Discrepancy: " + string.Join("; ", problems) + ". Repeat the test, or the medical officer resolves it with a note");
                if (!isMo) throw new OpdConflict("Only the blood centre medical officer can resolve a grouping discrepancy.");
                if (note is null) throw Invalid("note", "Write how the discrepancy was resolved");
                group = res; resolvedBy = by;
            }
            else group = fwd + rh;
            await c.ExecuteAsync(@"UPDATE bb.Donation SET AntiA = @aA, AntiB = @aB, AntiAB = @aAB, AntiD = @aD, ACells = @cA, BCells = @cB, OCells = @cO, WeakD = @weakD,
                    GroupMethod = @method, GroupNote = @note, AntibodyScreen = @abScreen, BloodGroup = @group, GroupedAt = SYSUTCDATETIME(), GroupedBy = @by, GroupResolvedBy = @resolvedBy,
                    Status = CASE WHEN Status = 'COLLECTED' AND TestedAt IS NOT NULL THEN 'TESTED' ELSE Status END
                  WHERE DonationId = @id;
                UPDATE bb.Unit SET BloodGroup = @group WHERE DonationId = @id AND Status = 'QUARANTINE';
                UPDATE bb.Donor SET BloodGroup = @group, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE DonorId = @donor",
                new { id, aA, aB, aAB, aD, cA, cB, cO, weakD, method, note, abScreen = ab, group, by, resolvedBy, donor = d.DonorId }, tx);
            return new { group, fwd, rev, rh, ab, discrepancy = problems.Count > 0 ? string.Join("; ", problems) : null };
        });

    public async Task<IEnumerable<BbKitDto>> KitsAsync()
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<BbKitDto>("SELECT Marker, Method, KitName, KitLot, KitExpiry FROM bb.KitInUse");
    }

    /// <summary>
    /// TTI runs. Run 1 for each marker; an initially reactive or equivocal result is repeated in duplicate (runs 2 and 3).
    /// Final: non-reactive when run 1 is non-reactive, or both repeats are; reactive when either repeat is reactive or equivocal.
    /// When all five markers are final: any reactive discards the bag and its units, defers the donor permanently and
    /// puts the donor on the list to be informed and referred.
    /// </summary>
    public Task<BbDonationDto> TtiAsync(long id, BbTti b, int facilityId, string by) =>
        DonationStep(id, facilityId, by, "TTI", async (c, tx, d) =>
        {
            if (d.CollectionStart is null || d.Status is "DISCARDED" or "DEFERRED") throw new OpdConflict($"This bag is {d.Status.ToLowerInvariant()}.");
            if (d.TestedAt is not null) throw new OpdConflict($"The TTI tests of bag {d.BagNo} are complete.");
            var runs = d.Tti.ToList();
            var added = new List<object>();
            foreach (var t in b.Tests ?? new())
            {
                var m = Clean(t.Marker, 10)?.ToUpperInvariant();
                if (m is null || !Markers.Contains(m)) throw Invalid("marker", "Unknown TTI marker");
                var method = Clean(t.Method, 10)?.ToUpperInvariant();
                if (method is not ("ELISA" or "CLIA" or "RAPID" or "NAT" or "RPR" or "TPHA" or "SMEAR")) throw Invalid("method", $"{MarkerName[m]}: choose the method");
                var kit = Clean(t.KitName, 100) ?? throw Invalid("kitName", $"{MarkerName[m]}: write the kit");
                var lot = Clean(t.KitLot, 40) ?? throw Invalid("kitLot", $"{MarkerName[m]}: write the kit lot");
                var exp = t.KitExpiry ?? throw Invalid("kitExpiry", $"{MarkerName[m]}: write the kit expiry");
                if (exp < Today) throw Invalid("kitExpiry", $"{MarkerName[m]}: the kit expired on {exp:dd-MM-yyyy}");
                var res = Clean(t.Result, 3)?.ToUpperInvariant();
                if (res is not ("NR" or "R" or "IND")) throw Invalid("result", $"{MarkerName[m]}: non-reactive, reactive or equivocal");
                var mine = runs.Where(r => r.Marker == m).OrderBy(r => r.Run).ToList();
                if (mine.Count >= 3 || (mine.Count == 1 && mine[0].Result == "NR")) throw new OpdConflict($"{MarkerName[m]} is already concluded for this bag.");
                var run = mine.Count + 1;
                await BbSupportService.UseAsync(c, tx, facilityId, "KIT", m, lot, 1, d.BagNo, Today, by);   // one test from the kit lot, when it is in the stock register
                await c.ExecuteAsync(@"INSERT bb.TtiTest (DonationId, Marker, Run, Method, KitName, KitLot, KitExpiry, OdValue, CutOff, Result, DoneBy)
                    VALUES (@id, @m, @run, @method, @kit, @lot, @exp, @od, @cut, @res, @by)",
                    new { id, m, run = (byte)run, method, kit, lot, exp = exp.ToDateTime(TimeOnly.MinValue), od = t.OdValue, cut = t.CutOff, res, by }, tx);
                await c.ExecuteAsync(@"MERGE bb.KitInUse AS k USING (SELECT @m AS Marker) s ON k.Marker = s.Marker
                    WHEN MATCHED THEN UPDATE SET Method = @method, KitName = @kit, KitLot = @lot, KitExpiry = @exp, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                    WHEN NOT MATCHED THEN INSERT (Marker, Method, KitName, KitLot, KitExpiry, UpdatedAt, UpdatedBy) VALUES (@m, @method, @kit, @lot, @exp, SYSUTCDATETIME(), @by);",
                    new { m, method, kit, lot, exp = exp.ToDateTime(TimeOnly.MinValue), by }, tx);
                runs.Add(new BbTtiDto { Marker = m, Run = run, Result = res });
                added.Add(new { m, run, res });
            }
            if (added.Count == 0) throw Invalid("tests", "Enter at least one result");
            // conclusions
            var final = new Dictionary<string, string?>();
            foreach (var m in Markers)
            {
                var mine = runs.Where(r => r.Marker == m).OrderBy(r => r.Run).ToList();
                final[m] = mine.Count == 0 ? null
                    : mine[0].Result == "NR" ? "NR"
                    : mine.Count < 3 ? null
                    : mine.Skip(1).Any(r => r.Result != "NR") ? "R" : "NR";
            }
            var done = final.Values.All(v => v is not null);
            var reactive = final.Where(kv => kv.Value == "R").Select(kv => MarkerName[kv.Key]).ToList();
            var why = done && reactive.Count > 0 ? "TTI reactive: " + string.Join(", ", reactive) : null;
            await c.ExecuteAsync(@"UPDATE bb.Donation SET Hiv = @hiv, Hbsag = @hbsag, Hcv = @hcv, Syphilis = @syp, Malaria = @mal,
                    TestedAt = CASE WHEN @done = 1 THEN SYSUTCDATETIME() END, TestedBy = CASE WHEN @done = 1 THEN @by END,
                    Status = CASE WHEN @why IS NOT NULL THEN 'DISCARDED' WHEN @done = 1 AND Status = 'COLLECTED' AND GroupedAt IS NOT NULL THEN 'TESTED' ELSE Status END,
                    DiscardReason = ISNULL(@why, DiscardReason), DiscardedAt = CASE WHEN @why IS NULL THEN DiscardedAt ELSE SYSUTCDATETIME() END,
                    DiscardedBy = CASE WHEN @why IS NULL THEN DiscardedBy ELSE @by END, NotifyStatus = CASE WHEN @why IS NULL THEN NotifyStatus ELSE 'PENDING' END
                  WHERE DonationId = @id;
                IF @why IS NOT NULL
                BEGIN
                    UPDATE bb.Unit SET Status = 'DISCARDED', DiscardReason = @why, DiscardedAt = SYSUTCDATETIME(), DiscardedBy = @by WHERE DonationId = @id AND Status = 'QUARANTINE';
                    UPDATE bb.Donor SET DeferredUntil = '99991231', DeferReason = @why, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE DonorId = @donor;
                END",
                new { id, hiv = final["HIV"], hbsag = final["HBSAG"], hcv = final["HCV"], syp = final["SYPHILIS"], mal = final["MALARIA"], done, why, by, donor = d.DonorId }, tx);
            return new { added, done, discarded = why };
        });

    /// <summary>A reactive donor is told (in person or by call), counselled and referred (ICTC for HIV, physician for hepatitis …).</summary>
    public Task<BbDonationDto> NotifyAsync(long id, BbNotify b, int facilityId, string by) =>
        DonationStep(id, facilityId, by, "Donor informed", async (c, tx, d) =>
        {
            if (d.NotifyStatus is null) throw new OpdConflict("This donor has no reactive result to be informed of.");
            var st = (Clean(b.Status, 12) ?? "").ToUpperInvariant();
            if (st is not ("INFORMED" or "UNREACHABLE" or "REFERRED")) throw Invalid("status", "Informed, referred or could not be reached");
            var how = Clean(b.Method, 10)?.ToUpperInvariant();
            if (how is not ("CALL" or "LETTER" or "VISIT")) throw Invalid("method", "Call, letter or visit");
            var to = Clean(b.ReferredTo, 150);
            if (st == "REFERRED" && to is null) throw Invalid("referredTo", "Write where the donor was referred");
            await c.ExecuteAsync(@"UPDATE bb.Donation SET NotifyStatus = @st, NotifiedAt = SYSUTCDATETIME(), NotifiedBy = @by, NotifyMethod = @how, ReferredTo = @to, NotifyNote = @note WHERE DonationId = @id",
                new { id, st, by, how, to, note = Clean(b.Note, 300) }, tx);
            return new { st, how, to };
        });

    /// <summary>
    /// Makes the units of a bag, after it is grouped. The bag decides how many components it can give (single: whole blood only);
    /// platelets, plasma and cryo only within their hours after collection. Every unit stays in quarantine until release.
    /// </summary>
    public Task<BbDonationDto> SeparateAsync(long id, BbSeparate b, int facilityId, string by) =>
        DonationStep(id, facilityId, by, "Components made", async (c, tx, d) =>
        {
            if (d.Status is not ("COLLECTED" or "TESTED")) throw new OpdConflict($"Bag {d.BagNo} is {d.Status.ToLowerInvariant()}.");
            if (d.GroupedAt is null || d.BloodGroup is null) throw Invalid("parts", "Group the bag (forward and reverse) before making components");
            var parts = (b.Parts ?? new()).Where(p => Clean(p.Code, 10) is not null).Select(p => (Code: p.Code!.Trim().ToUpperInvariant(), p.VolumeMl, Location: Clean(p.Location, 100))).ToList();
            if (parts.Count == 0) throw Invalid("parts", "Choose the components made from this bag");
            if (parts.Select(p => p.Code).Distinct().Count() != parts.Count) throw Invalid("parts", "A component can be made once from a bag");
            var max = d.BagType switch { "SINGLE" => 1, "DOUBLE" => 2, "TRIPLE" => 3, _ => 4 };
            if (parts.Count > max) throw Invalid("parts", $"A {d.BagType!.ToLowerInvariant()} bag gives at most {max} component{(max > 1 ? "s" : "")}");
            if (parts.Any(p => p.Code == "WB") && parts.Count > 1) throw Invalid("parts", "Whole blood is the whole bag; it cannot be made with other components");
            if (d.BagType == "SINGLE" && parts[0].Code != "WB") throw Invalid("parts", "A single bag gives whole blood only");
            if (d.CollectionResult is "LOW" or "OVER" && parts.Any(p => p.Code is not ("PRBC" or "WB")))
                throw Invalid("parts", $"This bag was {(d.CollectionResult == "LOW" ? "under" : "over")}-collected ({d.CollectedMl} mL): red cells only");
            if (d.NoPlatelets && parts.Any(p => p.Code is "PC"))
                throw Invalid("parts", "No platelets from this bag (aspirin / painkillers, or bleeding took over 12 minutes)");
            var types = (await c.QueryAsync<BbComponentDto>(ComponentSql + " WHERE t.IsActive = 1", new { facilityId }, tx)).ToDictionary(x => x.Code);
            var collected = d.CollectionEnd ?? d.CollectionStart ?? d.ScreenedAt;
            var hours = (DateTime.UtcNow - collected).TotalHours;
            foreach (var p in parts)
            {
                if (!types.TryGetValue(p.Code, out var t)) throw Invalid("parts", $"Unknown component {p.Code}");
                if (t.MaxHours is { } mh && hours > mh)
                    throw Invalid("parts", $"{t.Name} must be prepared within {mh} hours of collection; this bag was collected {hours:0.#} hours ago");
                var ml = p.VolumeMl ?? t.DefaultMl;
                if (ml is < 5 or > 600) throw Invalid("parts", $"{t.Name}: volume 5 to 600 mL");
                await c.ExecuteAsync(@"INSERT bb.Unit (FacilityId, UnitNo, DonationId, ComponentCode, BloodGroup, VolumeMl, CollectedAt, ExpiresAt, Status, CreatedBy, PreparedAt, PreparedBy, Location)
                    VALUES (@facilityId, @no, @id, @code, @group, @ml, @at, @exp, 'QUARANTINE', @by, SYSUTCDATETIME(), @by, @loc)",
                    new { facilityId, no = d.BagNo + "-" + p.Code, id, code = p.Code, group = d.BloodGroup, ml = (short?)ml, at = collected, exp = collected.AddDays(t.ShelfLifeDays), by, loc = p.Location }, tx);
            }
            await c.ExecuteAsync("UPDATE bb.Donation SET Status = 'SEPARATED', SeparatedAt = SYSUTCDATETIME(), SeparatedBy = @by WHERE DonationId = @id", new { id, by }, tx);
            return new { parts = parts.Select(p => p.Code), hours = Math.Round(hours, 1) };
        });

    /// <summary>
    /// The medical officer releases a bag's units into stock: the bag must be grouped (forward and reverse, no open discrepancy)
    /// and every TTI marker non-reactive. With a positive antibody screen only red cells are released; plasma, platelets
    /// and whole blood are discarded.
    /// </summary>
    public Task<BbDonationDto> ReleaseBagAsync(long id, int facilityId, string by) =>
        DonationStep(id, facilityId, by, "Released", async (c, tx, d) =>
        {
            if (d.Status == "DISCARDED") throw new OpdConflict($"Bag {d.BagNo} is discarded.");
            if (d.GroupedAt is null) throw new OpdConflict("The bag is not grouped yet.");
            if (d.TestedAt is null) throw new OpdConflict("The TTI tests are not complete.");
            if (new[] { d.Hiv, d.Hbsag, d.Hcv, d.Syphilis, d.Malaria }.Any(x => x != "NR")) throw new OpdConflict("A TTI result is not non-reactive.");
            var q = d.Units.Where(u => u.Status == "QUARANTINE").ToList();
            if (q.Count == 0) throw new OpdConflict(d.Units.Count == 0 ? "Make the components first." : "Nothing is waiting for release.");
            var drop = d.AntibodyScreen == "POS" ? q.Where(u => u.Kind != "RED").Select(u => u.Id).ToList() : new List<long>();
            await c.ExecuteAsync(@"UPDATE bb.Unit SET Status = 'AVAILABLE', ReleasedAt = SYSUTCDATETIME(), ReleasedBy = @by WHERE DonationId = @id AND Status = 'QUARANTINE' AND UnitId NOT IN @drop;
                UPDATE bb.Unit SET Status = 'DISCARDED', DiscardReason = N'Irregular antibody screen positive', DiscardedAt = SYSUTCDATETIME(), DiscardedBy = @by WHERE UnitId IN @drop;
                UPDATE bb.Donation SET ReleasedAt = SYSUTCDATETIME(), ReleasedBy = @by WHERE DonationId = @id",
                new { id, by, drop = drop.Count == 0 ? new List<long> { -1 } : drop }, tx);
            return new { released = q.Count - drop.Count, discarded = drop.Count };
        });

    // ================================================================== component QC

    public async Task<IEnumerable<BbQcSpecDto>> QcSpecsAsync()
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<BbQcSpecDto>("SELECT ComponentCode, Parameter, Label, UnitText, MinValue, MaxValue FROM bb.QcSpec ORDER BY ComponentCode, SortOrder");
    }

    /// <summary>QC values for a unit, checked against the specification. A unit used up by the test is discarded ("used for QC").</summary>
    public async Task<IEnumerable<BbQcDto>> SaveQcAsync(long unitId, BbQcInput b, int facilityId, string by)
    {
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var u = await c.QuerySingleOrDefaultAsync<BbUnitDto>(UnitSql + " WHERE u.UnitId = @unitId AND u.FacilityId = @facilityId", new { unitId, facilityId }, tx) ?? throw new NotFound("Unit not found");
        if (u.Status is "ISSUED" or "TRANSFUSED") throw new OpdConflict("This unit has been issued.");
        var specs = (await c.QueryAsync<BbQcSpecDto>("SELECT ComponentCode, Parameter, Label, UnitText, MinValue, MaxValue FROM bb.QcSpec WHERE ComponentCode = @code", new { code = u.ComponentCode }, tx)).ToDictionary(s => s.Parameter);
        var vals = (b.Values ?? new()).Where(v => v.Value is not null && Clean(v.Parameter, 12) is not null).ToList();
        if (vals.Count == 0) throw Invalid("values", "Enter at least one QC value");
        var note = Clean(b.Note, 200);
        foreach (var v in vals)
        {
            var p = v.Parameter!.Trim().ToUpperInvariant();
            if (!specs.TryGetValue(p, out var s)) throw Invalid("values", $"{p} is not a QC parameter for {u.ComponentName}");
            var pass = (s.MinValue is null || v.Value >= s.MinValue) && (s.MaxValue is null || v.Value <= s.MaxValue);
            await c.ExecuteAsync("INSERT bb.Qc (UnitId, Parameter, Value, Pass, Note, DoneBy) VALUES (@unitId, @p, @v, @pass, @note, @by)", new { unitId, p, v = v.Value, pass, note, by }, tx);
        }
        if (b.UsedUp == true)
        {
            if (u.Status is not ("AVAILABLE" or "QUARANTINE")) throw new OpdConflict("Only a unit in stock can be used up for QC.");
            await c.ExecuteAsync("UPDATE bb.Unit SET Status = 'DISCARDED', DiscardReason = N'Used for quality control', DiscardedAt = SYSUTCDATETIME(), DiscardedBy = @by WHERE UnitId = @unitId", new { unitId, by }, tx);
        }
        await Audit(c, tx, "BbUnit", unitId.ToString(), "U", new { qc = vals, usedUp = b.UsedUp }, by, "Quality control");
        await tx.CommitAsync();
        return await c.QueryAsync<BbQcDto>(QcSql + " WHERE q.UnitId = @unitId ORDER BY q.DoneAt DESC", new { unitId });
    }

    private const string QcSql = @"SELECT q.QcId AS Id, q.UnitId, u.UnitNo, u.ComponentCode, q.Parameter, q.Value, q.Pass, q.Note, q.DoneAt, q.DoneBy FROM bb.Qc q JOIN bb.Unit u ON u.UnitId = q.UnitId";

    /// <summary>QC done in a month, and per component how many units were made and how many were checked and passed.</summary>
    public async Task<object> QcMonthAsync(int facilityId, int year, int month)
    {
        if (year is < 2000 or > 2100 || month is < 1 or > 12) throw Invalid("month", "Choose the month");
        var from = new DateTime(year, month, 1); var to = from.AddMonths(1);
        await using var c = await _db.OpenAsync();
        var list = await c.QueryAsync<BbQcDto>(QcSql + " WHERE u.FacilityId = @facilityId AND q.DoneAt >= @from AND q.DoneAt < @to ORDER BY q.DoneAt DESC", new { facilityId, from, to });
        var made = await c.QueryAsync<(string Code, int Made)>(@"SELECT ComponentCode, COUNT(*) FROM bb.Unit WHERE FacilityId = @facilityId AND Source = 'OWN'
              AND PreparedAt >= @from AND PreparedAt < @to GROUP BY ComponentCode", new { facilityId, from, to });
        var summary = made.Select(m => new
        {
            componentCode = m.Code, made = m.Made,
            checkedUnits = list.Where(q => q.ComponentCode == m.Code).Select(q => q.UnitId).Distinct().Count(),
            passedUnits = list.Where(q => q.ComponentCode == m.Code).GroupBy(q => q.UnitId).Count(g => g.All(q => q.Pass))
        });
        return new { summary, tests = list };
    }

    public async Task<IEnumerable<BbQcDto>> UnitQcAsync(long unitId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<BbQcDto>(QcSql + " WHERE q.UnitId = @unitId ORDER BY q.DoneAt DESC", new { unitId });
    }

    public async Task<BbUnitDto> MoveUnitAsync(long id, BbText b, int facilityId, string by)
    {
        var loc = Clean(b.Text, 100) ?? throw Invalid("text", "Write where the unit is kept");
        await using var c = await _db.OpenAsync();
        if (await c.ExecuteAsync("UPDATE bb.Unit SET Location = @loc WHERE UnitId = @id AND FacilityId = @facilityId AND Status IN ('QUARANTINE', 'AVAILABLE', 'RESERVED')", new { id, facilityId, loc }) == 0)
            throw new OpdConflict("Only a unit in the blood centre can be moved.");
        await Audit(c, null, "BbUnit", id.ToString(), "U", new { location = loc }, by, "Moved");
        return await c.QuerySingleAsync<BbUnitDto>(UnitSql + " WHERE u.UnitId = @id", new { id });
    }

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
               r.CancelReason, r.RequisitionNo, r.Diagnosis, r.IndicationCode, r.HbGdl, r.Platelets, r.Inr, r.RequiredBy, r.PrevTransfusion, r.PrevTransfusionNote,
               r.PrevReaction, r.PrevReactionNote, CAST(r.Pregnancies AS int) AS Pregnancies, r.Special, r.ConsentTaken, r.ConsentBy,
               r.SampleStatus, r.SampleCollectedAt, r.SampleCollectedBy, r.SampleReceivedAt, r.SampleReceivedBy, r.SampleRejectReason,
               r.AntiA, r.AntiB, r.AntiD, r.ACells, r.BCells, r.GroupNote, r.GroupResolvedBy, r.Dat, r.AntibodyNote,
               (SELECT TOP (1) o.PatientGroup FROM bb.Request o WHERE o.PatientId = r.PatientId AND o.RequestId <> r.RequestId AND o.PatientGroup IS NOT NULL
                 AND (r.SampleAt IS NULL OR o.SampleAt < r.SampleAt) ORDER BY o.SampleAt DESC) AS PreviousGroup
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
               x.ReactionAt, x.ReactionType, x.Severity, x.ReactionNote, x.IsResult, x.AhgResult, x.ChkVisual, x.ChkLabel, x.ChkExpiry, x.ChkPatient, x.ChkCold, x.IssuedToRole,
               x.BedsideAt, x.BedsideBy, x.BedsideBy2, x.StartedAt, x.EndedAt, CAST(x.VolumeGivenMl AS int) AS VolumeGivenMl, x.Vitals, x.TransfusionNote, x.StoppedEarly
          FROM bb.CrossMatch x JOIN bb.Unit u ON u.UnitId = x.UnitId JOIN bb.ComponentType t ON t.Code = u.ComponentCode";

    private const string ReactionSql = @"SELECT e.ReactionId AS Id, e.CrossMatchId, e.RequestId, u.UnitNo, r.RequestNo, p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName,
               t.Name AS ComponentName, u.BloodGroup AS UnitGroup, r.PatientGroup, e.ReportedAt, e.ReportedBy, e.Symptoms, CAST(e.OnsetMinutes AS int) AS OnsetMinutes, e.TempC,
               CAST(e.Pulse AS int) AS Pulse, CAST(e.BpSys AS int) AS BpSys, CAST(e.BpDia AS int) AS BpDia, CAST(e.Rr AS int) AS Rr, CAST(e.Spo2 AS int) AS Spo2, e.TransfusionStopped,
               CAST(e.VolumeGivenMl AS int) AS VolumeGivenMl, e.ActionTaken, e.PostGroup, e.PostDat, e.RepeatXm, e.BagCulture, e.PlasmaHb, e.UrineHb, e.InvestigationNote,
               e.ReactionType, e.Severity, e.Imputability, e.Outcome, e.HvpiReported, e.HvpiRef, e.HvpiDate, e.ClosedAt, e.ClosedBy
          FROM bb.Reaction e JOIN bb.CrossMatch x ON x.CrossMatchId = e.CrossMatchId JOIN bb.Unit u ON u.UnitId = x.UnitId JOIN bb.ComponentType t ON t.Code = u.ComponentCode
          JOIN bb.Request r ON r.RequestId = e.RequestId JOIN pat.Patient p ON p.PatientId = r.PatientId";

    /// <summary>Requests: open ones (sample, grouping, cross-match, issue) and those issued in the last 3 days (transfusion, returns, reactions); or all on a day.</summary>
    public async Task<IEnumerable<BbRequestDto>> RequestsAsync(int facilityId, DateOnly? date, string? show, string? q)
    {
        await using var c = await _db.OpenAsync();
        var t = Clean(q, 60);
        return await c.QueryAsync<BbRequestDto>(RequestSql + @"
             WHERE r.FacilityId = @facilityId
               AND (@t IS NOT NULL OR (@show = 'OPEN' AND (r.Status IN ('REQUESTED', 'SAMPLE') OR (r.Status = 'ISSUED' AND r.RequestedAt >= DATEADD(DAY, -3, SYSUTCDATETIME()))))
                    OR (@show <> 'OPEN' AND CAST(DATEADD(MINUTE, @off, r.RequestedAt) AS date) = @day))
               AND (@t IS NULL OR r.RequestNo = @t OR r.RequisitionNo = @t OR p.Uhid = @t OR p.Mobile = @t OR ad.IpNo = @t OR b.BillNo = @t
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
        r.Reactions = (await c.QueryAsync<BbReactionDto>(ReactionSql + " WHERE e.RequestId = @id ORDER BY e.ReportedAt", new { id }, tx)).ToList();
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

    /// <summary>Before the patient is grouped, only universal units may go: O red cells, AB plasma, any platelets.</summary>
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

    // ------------------------------------------------------------------ the in-patient requisition (made through the ward order, which charges it)

    private static readonly string[] Indications = { "ANAEMIA", "BLEEDING", "SURGERY", "THROMBOCYTOPENIA", "COAGULOPATHY", "OBSTETRIC", "OTHER" };

    /// <summary>Checks the requisition; returns the components (code, units) and the service charged for each.</summary>
    internal static async Task<List<(string Code, int Units, int ServiceId)>> CheckRequisition(SqlConnection c, IDbTransaction tx, BbRequisition r, int facilityId, string? gender)
    {
        var errs = new Dictionary<string, string[]>();
        void bad(string f, string m) => errs[f] = new[] { m };
        if (Clean(r.Diagnosis, 200) is null) bad("diagnosis", "Write the diagnosis");
        var ind = Clean(r.IndicationCode, 20)?.ToUpperInvariant();
        if (ind is null || !Indications.Contains(ind)) bad("indicationCode", "Choose why blood is needed");
        if (r.HbGdl is < 1 or > 25) bad("hbGdl", "Hb 1 to 25 g/dL");
        if (r.Platelets is < 0 or > 2000) bad("platelets", "Platelets 0 to 2000 × 10³/µL");
        if (r.Inr is < 0.5m or > 20m) bad("inr", "INR 0.5 to 20");
        if (r.HbGdl is null && r.Platelets is null && r.Inr is null) bad("hbGdl", "Write the latest Hb, platelet count or INR that shows the need");
        if (r.PrevTransfusion is null) bad("prevTransfusion", "Has the patient had blood before?");
        if (r.PrevReaction is null) bad("prevReaction", "Any reaction to blood before?");
        if (r.PrevReaction == true && Clean(r.PrevReactionNote, 200) is null) bad("prevReactionNote", "Describe the earlier reaction");
        if (gender == "F" && r.Pregnancies is null) bad("pregnancies", "Number of pregnancies (0 if none)");
        if (r.Pregnancies is < 0 or > 20) bad("pregnancies", "Pregnancies 0 to 20");
        if (r.ConsentTaken != true) bad("consentTaken", "Take the patient's (or relative's) informed consent for transfusion first");
        var pri = (Clean(r.Priority, 10) ?? "ROUTINE").ToUpperInvariant();
        if (pri is not ("ROUTINE" or "URGENT" or "EMERGENCY")) bad("priority", "Routine, urgent or emergency");
        if (r.RequiredBy is { } when && when < DateTime.UtcNow.AddHours(-1)) bad("requiredBy", "Required by: a time from now on");
        var lines = (r.Lines ?? new()).Where(l => Clean(l.ComponentCode, 10) is not null).ToList();
        if (lines.Count == 0) bad("lines", "Choose the component and the units");
        if (errs.Count > 0) throw new ValidationFailed(errs);
        var res = new List<(string, int, int)>();
        foreach (var l in lines)
        {
            var code = l.ComponentCode!.Trim().ToUpperInvariant();
            var units = l.Units ?? 1;
            if (units is < 1 or > 20) throw Invalid("lines", "Units: 1 to 20");
            if (res.Any(x => x.Item1 == code)) throw Invalid("lines", "Each component once");
            var row = await c.QuerySingleOrDefaultAsync<(string Name, int? ServiceId)>(@"SELECT t.Name, s.ServiceId FROM bb.ComponentType t
                  LEFT JOIN bill.Service s ON s.Code = t.ServiceCode AND s.FacilityId = @facilityId AND s.IsActive = 1 WHERE t.Code = @code AND t.IsActive = 1",
                new { code, facilityId }, tx);
            if (row.Name is null) throw Invalid("lines", $"Unknown component {code}");
            if (row.ServiceId is null) throw Invalid("lines", $"{row.Name} has no bill service (Blood centre › Set-up › Components)");
            res.Add((code, units, row.ServiceId.Value));
        }
        return res;
    }

    /// <summary>Writes the requisition details on the requests the ward orders created.</summary>
    internal static async Task<string> ApplyRequisition(SqlConnection c, IDbTransaction tx, int facilityId, List<long> nurOrderIds, BbRequisition r, string by, int off)
    {
        var day = DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(off));
        var p = new DynamicParameters();
        p.Add("@FacilityId", facilityId); p.Add("@CounterDate", day.ToDateTime(TimeOnly.MinValue), DbType.Date);
        p.Add("@Kind", "BBRQN"); p.Add("@ScopeId", 0); p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
        await c.ExecuteAsync("opd.usp_NextDailyNumber", p, tx, commandType: CommandType.StoredProcedure);
        var no = "RQ" + day.ToString("yyMMdd") + p.Get<int>("@Number").ToString("D3");
        await c.ExecuteAsync(@"UPDATE bb.Request SET RequisitionNo = @no, Diagnosis = @diag, IndicationCode = @ind, HbGdl = @hb, Platelets = @plt, Inr = @inr, RequiredBy = @reqBy,
                PrevTransfusion = @pt, PrevTransfusionNote = @ptn, PrevReaction = @pr, PrevReactionNote = @prn, Pregnancies = @preg, Special = @spec,
                ConsentTaken = 1, ConsentBy = @by, Priority = @pri, Indication = ISNULL(@note, Indication)
              WHERE NurOrderId IN @ids",
            new { no, diag = Clean(r.Diagnosis, 200), ind = r.IndicationCode!.Trim().ToUpperInvariant(), hb = r.HbGdl, plt = r.Platelets, inr = r.Inr, reqBy = r.RequiredBy,
                  pt = r.PrevTransfusion, ptn = Clean(r.PrevTransfusionNote, 200), pr = r.PrevReaction, prn = Clean(r.PrevReactionNote, 200), preg = (short?)r.Pregnancies,
                  spec = Clean(r.Special, 100), by, pri = (Clean(r.Priority, 10) ?? "ROUTINE").ToUpperInvariant(), note = Clean(r.Indication, 300), ids = nurOrderIds }, tx);
        return no;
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

    /// <summary>The ward collects the sample, labelled at the bedside with the patient's name and UHID (two identifiers).</summary>
    public Task<BbRequestDto> CollectSampleAsync(long id, BbSampleCollected b, int facilityId, string by) =>
        RequestStep(id, facilityId, by, "Sample collected", new[] { "REQUESTED" }, async (c, tx, r) =>
        {
            if (b.TwoIdentifiers != true) throw Invalid("twoIdentifiers", "Label the tube at the bedside with the patient's name and UHID, checked against the wristband");
            var at = b.CollectedAt ?? DateTime.UtcNow;
            if (at > DateTime.UtcNow.AddMinutes(5) || at < DateTime.UtcNow.AddDays(-3)) throw Invalid("collectedAt", "When the sample was taken (within the last 3 days)");
            await c.ExecuteAsync(@"UPDATE bb.Request SET SampleStatus = 'COLLECTED', SampleCollectedAt = @at, SampleCollectedBy = @by, SampleRejectReason = NULL
                  WHERE RequestId = @id OR (RequisitionNo IS NOT NULL AND RequisitionNo = @rq AND Status = 'REQUESTED')", new { id, at, by, rq = r.RequisitionNo }, tx);
            return new { at };
        });

    /// <summary>The blood centre receives the sample: labelled with two identifiers, matching the form, not haemolysed, taken within 72 hours. Or rejects it (the ward sends another).</summary>
    public Task<BbRequestDto> ReceiveSampleAsync(long id, BbReceive b, int facilityId, string by) =>
        RequestStep(id, facilityId, by, b.Accept ? "Sample accepted" : "Sample rejected", new[] { "REQUESTED", "SAMPLE" }, async (c, tx, r) =>
        {
            string? why = null;
            if (b.Accept)
            {
                if (b.Labelled != true || b.MatchesForm != true || b.NotHaemolysed != true || b.Within72h != true)
                    throw Invalid("checks", "Accept only when every check is fine; otherwise reject the sample with the reason");
            }
            else why = Clean(b.Reason, 200) ?? throw Invalid("reason", "Write why the sample is rejected");
            await c.ExecuteAsync(@"UPDATE bb.Request SET SampleStatus = @st, SampleReceivedAt = SYSUTCDATETIME(), SampleReceivedBy = @by, SampleRejectReason = @why,
                    SampleCollectedAt = ISNULL(SampleCollectedAt, SYSUTCDATETIME()), SampleCollectedBy = ISNULL(SampleCollectedBy, @by)
                  WHERE (RequestId = @id OR (RequisitionNo IS NOT NULL AND RequisitionNo = @rq)) AND Status IN ('REQUESTED', 'SAMPLE')",
                new { id, st = b.Accept ? "ACCEPTED" : "REJECTED", by, why, rq = r.RequisitionNo }, tx);
            return new { accepted = b.Accept, why };
        });

    /// <summary>
    /// The patient's sample is grouped forward (anti-A, anti-B, anti-D) and reverse (A and B cells), with the antibody screen
    /// (and DAT if done). Forward and reverse must agree; a group different from the blood centre's earlier group for this patient
    /// is a possible wrong-blood-in-tube and needs the medical officer; one different from the registration record needs confirming.
    /// </summary>
    public Task<BbRequestDto> GroupPatientAsync(long id, BbPatientGroup b, bool isMo, int facilityId, string by) =>
        RequestStep(id, facilityId, by, "Patient grouped", new[] { "REQUESTED", "SAMPLE" }, async (c, tx, r) =>
        {
            if (r.SampleStatus != "ACCEPTED") throw new OpdConflict("Receive and accept the patient's sample first.");
            var aA = Reaction(b.AntiA, "antiA"); var aB = Reaction(b.AntiB, "antiB"); var aD = Reaction(b.AntiD, "antiD");
            var cA = Reaction(b.ACells, "aCells"); var cB = Reaction(b.BCells, "bCells");
            var fwd = (Pos(aA), Pos(aB)) switch { (true, true) => "AB", (true, false) => "A", (false, true) => "B", _ => "O" };
            var rev = (Pos(cA), Pos(cB)) switch { (false, false) => "AB", (false, true) => "A", (true, false) => "B", _ => "O" };
            var ab = (Clean(b.AntibodyScreen, 3) ?? "").ToUpperInvariant();
            if (ab is not ("NEG" or "POS")) throw Invalid("antibodyScreen", "Write the antibody screen: negative or positive");
            var dat = Clean(b.Dat, 3)?.ToUpperInvariant();
            if (dat is not (null or "NEG" or "POS")) throw Invalid("dat", "DAT: negative or positive");
            var abNote = Clean(b.AntibodyNote, 300);
            if (ab == "POS" && abNote is null) throw Invalid("antibodyNote", "Antibody screen positive: write the antibody identified (or that it is being identified)");
            var note = Clean(b.Note, 300);
            var problems = new List<string>();
            if (fwd != rev) problems.Add($"forward {fwd}, reverse {rev}");
            if (new[] { aA, aB, aD, cA, cB }.Contains("W")) problems.Add("weak reaction");
            string group; string? resolvedBy = null;
            var calc = fwd + (Pos(aD) ? "P" : "N");
            if (problems.Count > 0)
            {
                var res = Group(b.ResolveGroup, "resolveGroup") ?? throw Invalid("resolveGroup", "Discrepancy: " + string.Join("; ", problems) + ". Repeat on a fresh sample, or the medical officer resolves it with a note");
                if (!isMo) throw new OpdConflict("Only the blood centre medical officer can resolve a grouping discrepancy.");
                if (note is null) throw Invalid("note", "Write how the discrepancy was resolved");
                group = res; resolvedBy = by;
            }
            else group = calc;
            if (r.PreviousGroup is { } prev && prev != group)
            {
                if (!isMo || b.Confirm != true || note is null)
                    throw Invalid("antiA", $"The blood centre grouped this patient {GroupName(prev)} before; this sample is {GroupName(group)}. Possible wrong blood in the tube: take a fresh sample. Only the medical officer can accept it, with a note.");
                resolvedBy = by;
            }
            else if (r.RegisteredGroup is { } reg && Groups.Contains(reg) && reg != group && b.Confirm != true)
                throw Invalid("antiA", $"The patient's record says {GroupName(reg)}, the sample is {GroupName(group)}. Re-check; confirm to go on.");
            if (r.CrossMatches.Any(x => x.Status is "RESERVED" or "ISSUED") && r.PatientGroup is not null && r.PatientGroup != group)
                throw new OpdConflict("Units are already cross-matched for this group. Release them before changing the group.");
            await c.ExecuteAsync(@"UPDATE bb.Request SET AntiA = @aA, AntiB = @aB, AntiD = @aD, ACells = @cA, BCells = @cB, PatientGroup = @group, AntibodyScreen = @abScreen,
                    Dat = @dat, AntibodyNote = @abNote, GroupNote = @note, GroupResolvedBy = @resolvedBy, SampleAt = SYSUTCDATETIME(), SampleBy = @by, Status = 'SAMPLE'
                  WHERE RequestId = @id;
                UPDATE bb.Request SET AntiA = @aA, AntiB = @aB, AntiD = @aD, ACells = @cA, BCells = @cB, PatientGroup = @group, AntibodyScreen = @abScreen,
                    Dat = @dat, AntibodyNote = @abNote, GroupNote = @note, GroupResolvedBy = @resolvedBy, SampleAt = SYSUTCDATETIME(), SampleBy = @by, Status = 'SAMPLE'
                  WHERE RequisitionNo IS NOT NULL AND RequisitionNo = @rq AND RequestId <> @id AND Status = 'REQUESTED' AND SampleStatus = 'ACCEPTED';
                UPDATE pat.Patient SET BloodGroupCode = @group WHERE PatientId = @pid AND (BloodGroupCode IS NULL OR BloodGroupCode = '')",
                new { id, aA, aB, aD, cA, cB, group, abScreen = ab, dat, abNote, note, resolvedBy, by, rq = r.RequisitionNo, pid = r.PatientId }, tx);
            return new { group, fwd, rev, ab, dat, discrepancy = problems.Count > 0 ? string.Join("; ", problems) : null };
        });

    /// <summary>
    /// Cross-match of a unit against the patient's sample: tube (immediate spin and AHG) or gel card. Compatible when every phase is
    /// negative: the unit is reserved. Otherwise recorded as incompatible and the unit stays in stock. Emergency requests may take
    /// a universal unit without a cross-match (EMERGENCY).
    /// </summary>
    public Task<BbRequestDto> CrossMatchAsync(long id, BbCrossMatchInput b, int facilityId, string by) =>
        RequestStep(id, facilityId, by, "Cross-match", new[] { "REQUESTED", "SAMPLE" }, async (c, tx, r) =>
        {
            var emergency = b.Emergency == true;
            string result; string? method = null, isR = null, ahg = null;
            if (emergency)
            {
                if (r.Priority != "EMERGENCY") throw Invalid("emergency", "Blood without a cross-match is only for an emergency request");
                result = "EMERGENCY";
            }
            else
            {
                if (r.SampleStatus != "ACCEPTED") throw new OpdConflict("Receive and accept the patient's sample first.");
                if (r.PatientGroup is null) throw new OpdConflict("Group the patient's sample first.");
                if (r.AntibodyScreen is null) throw new OpdConflict("Do the antibody screen first.");
                method = (Clean(b.Method, 10) ?? "TUBE").ToUpperInvariant();
                if (method is not ("TUBE" or "GEL")) throw Invalid("method", "Tube or gel card");
                isR = method == "TUBE" ? Reaction(b.IsResult, "isResult") : null;
                ahg = Reaction(b.AhgResult, "ahgResult");
                result = Pos(isR) || Pos(ahg) ? "INCOMPATIBLE" : "COMPATIBLE";
            }
            var u = await c.QuerySingleOrDefaultAsync<BbUnitDto>(UnitSql + " WHERE u.UnitId = @uid AND u.FacilityId = @facilityId", new { uid = b.UnitId, facilityId }, tx)
                ?? throw Invalid("unitId", "Choose the unit");
            if (u.Status != "AVAILABLE") throw new OpdConflict($"Unit {u.UnitNo} is {u.Status.ToLowerInvariant()}.");
            if (u.Expired) throw new OpdConflict($"Unit {u.UnitNo} has expired.");
            if (u.ComponentCode != r.ComponentCode) throw Invalid("unitId", $"The request is for {r.ComponentName}");
            var okGroup = r.PatientGroup is null ? EmergencyOk(r.Kind!, u.BloodGroup) : Compatible(r.Kind!, r.PatientGroup, u.BloodGroup);
            if (!okGroup) throw Invalid("unitId", $"A {GroupName(u.BloodGroup)} unit cannot be given to {(r.PatientGroup is null ? "an ungrouped patient" : "a " + GroupName(r.PatientGroup) + " patient")}");
            if (result != "INCOMPATIBLE" && r.Reserved + r.Issued >= r.Units) throw new OpdConflict($"{r.Units} unit{(r.Units > 1 ? "s are" : " is")} already cross-matched for this request.");
            await c.ExecuteAsync(@"INSERT bb.CrossMatch (RequestId, UnitId, Result, Method, IsResult, AhgResult, Note, DoneBy, Status) VALUES (@id, @uid, @result, @method, @isR, @ahg, @note, @by, @status)",
                new { id, uid = u.Id, result, method = method == "TUBE" ? "AHG" : method, isR, ahg, note = Clean(b.Note, 200), by, status = result == "INCOMPATIBLE" ? "REJECTED" : "RESERVED" }, tx);
            if (result != "INCOMPATIBLE")
                await c.ExecuteAsync("UPDATE bb.Unit SET Status = 'RESERVED', RequestId = @id WHERE UnitId = @uid", new { id, uid = u.Id }, tx);
            return new { u.UnitNo, result, isR, ahg };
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

    /// <summary>
    /// Issue. Before a unit leaves: the patient's sample accepted, grouped and antibody-screened, the unit cross-matched compatible
    /// (or taken without cross-match for an emergency), and the pre-issue checks done: the bag looked at (no clots, haemolysis,
    /// leaks), its label against the compatibility label, the expiry, the patient's details against the request, sent cold.
    /// </summary>
    public Task<BbRequestDto> IssueAsync(long id, BbIssue b, int facilityId, string by) =>
        RequestStep(id, facilityId, by, "Issued", new[] { "REQUESTED", "SAMPLE" }, async (c, tx, r) =>
        {
            var to = Clean(b.IssuedTo, 100) ?? throw Invalid("issuedTo", "Write who is taking the blood");
            var role = Clean(b.IssuedToRole, 60) ?? throw Invalid("issuedToRole", "Write the designation and ward of the person taking it");
            if (b.ChkVisual != true || b.ChkLabel != true || b.ChkExpiry != true || b.ChkPatient != true || b.ChkCold != true)
                throw Invalid("checks", "Do every pre-issue check before the blood leaves");
            var ids = (b.CrossMatchIds ?? new()).Distinct().ToList();
            if (ids.Count == 0) throw Invalid("crossMatchIds", "Choose the units to issue");
            var chosen = r.CrossMatches.Where(x => ids.Contains(x.Id)).ToList();
            if (chosen.Count != ids.Count || chosen.Any(x => x.Status != "RESERVED")) throw new OpdConflict("Only units cross-matched and reserved for this request can be issued.");
            if (chosen.FirstOrDefault(x => x.ExpiresAt < DateTime.UtcNow) is { } old) throw new OpdConflict($"Unit {old.UnitNo} has expired; release it and discard it.");
            if (chosen.Any(x => x.Result != "EMERGENCY"))
            {
                if (r.SampleStatus != "ACCEPTED" || r.PatientGroup is null || r.AntibodyScreen is null)
                    throw new OpdConflict("The patient's sample must be accepted, grouped and antibody-screened before blood is issued.");
                if (chosen.Any(x => x.Result is not ("COMPATIBLE" or "EMERGENCY"))) throw new OpdConflict("Only compatible units can be issued.");
            }
            await c.ExecuteAsync(@"UPDATE bb.CrossMatch SET Status = 'ISSUED', IssuedAt = SYSUTCDATETIME(), IssuedBy = @by, IssuedTo = @to, IssuedToRole = @role,
                    ChkVisual = 1, ChkLabel = 1, ChkExpiry = 1, ChkPatient = 1, ChkCold = 1 WHERE CrossMatchId IN @ids;
                UPDATE u SET Status = 'ISSUED' FROM bb.Unit u JOIN bb.CrossMatch x ON x.UnitId = u.UnitId WHERE x.CrossMatchId IN @ids",
                new { ids, by, to, role }, tx);
            if (r.Issued + chosen.Count >= r.Units)
            {
                await c.ExecuteAsync("UPDATE bb.Request SET Status = 'ISSUED' WHERE RequestId = @id", new { id }, tx);
                if (r.NurOrderId is { } nur)
                    await c.ExecuteAsync(@"UPDATE nur.[Order] SET Status = 'DONE', DoneAt = SYSUTCDATETIME(), DoneBy = @by, DoneNote = N'Blood issued' WHERE OrderId = @nur AND Status = 'ORDERED'",
                        new { nur, by }, tx);
            }
            return new { units = chosen.Select(x => x.UnitNo), to, role };
        });

    /// <summary>An issued unit comes back unused: into stock again (kept cold and unopened, within 30 minutes) or discarded.</summary>
    public Task<BbRequestDto> ReturnAsync(long crossMatchId, BbReturn b, int facilityId, string by) =>
        CrossStep(crossMatchId, facilityId, by, "Unit returned", new[] { "ISSUED" }, async (c, tx, r, x) =>
        {
            if (x.StartedAt is not null) throw new OpdConflict("The transfusion of this unit has started; it cannot come back to stock.");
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

    /// <summary>The blood centre marks a unit transfused (when the ward has not recorded it).</summary>
    public Task<BbRequestDto> TransfusedAsync(long crossMatchId, int facilityId, string by) =>
        CrossStep(crossMatchId, facilityId, by, "Transfused", new[] { "ISSUED" }, async (c, tx, r, x) =>
        {
            await c.ExecuteAsync(@"UPDATE bb.CrossMatch SET Status = 'TRANSFUSED', TransfusedAt = SYSUTCDATETIME(), TransfusedBy = @by, EndedAt = ISNULL(EndedAt, SYSUTCDATETIME()) WHERE CrossMatchId = @xid;
                UPDATE bb.Unit SET Status = 'TRANSFUSED' WHERE UnitId = @uid", new { xid = x.Id, uid = x.UnitId, by }, tx);
            return new { x.UnitNo };
        });

    // ------------------------------------------------------------------ bedside transfusion (the ward)

    private static string AddVitals(string? json, string phase, BbVitals v, string by)
    {
        if (v.TempC is null || v.Pulse is null || v.BpSys is null || v.BpDia is null) throw Invalid("vitals", "Temperature, pulse and blood pressure");
        if (v.TempC is < 30 or > 43 || v.Pulse is < 20 or > 250 || v.BpSys is < 40 or > 260 || v.BpDia is < 20 or > 180 || v.Rr is < 4 or > 80 || v.Spo2 is < 40 or > 100)
            throw Invalid("vitals", "Check the vital signs");
        var list = string.IsNullOrEmpty(json) ? new List<Dictionary<string, object?>>() : JsonSerializer.Deserialize<List<Dictionary<string, object?>>>(json, Json) ?? new();
        list.Add(new() { ["phase"] = phase, ["at"] = DateTime.UtcNow, ["tempC"] = v.TempC, ["pulse"] = v.Pulse, ["bpSys"] = v.BpSys, ["bpDia"] = v.BpDia, ["rr"] = v.Rr, ["spo2"] = v.Spo2, ["by"] = by });
        return JsonSerializer.Serialize(list, Json);
    }

    /// <summary>At the bedside, two people check the patient (wristband, name, UHID) against the unit, its group, compatibility label and expiry, and that the bag is intact.</summary>
    public Task<BbRequestDto> BedsideAsync(long crossMatchId, BbBedside b, int facilityId, string by) =>
        CrossStep(crossMatchId, facilityId, by, "Bedside check", new[] { "ISSUED" }, async (c, tx, r, x) =>
        {
            if (b.PatientId != true || b.UnitMatches != true || b.GroupMatches != true || b.Expiry != true || b.BagIntact != true)
                throw Invalid("checks", "Do not transfuse: every bedside check must be right. If anything does not match, send the unit back to the blood centre");
            var second = Clean(b.SecondCheckBy, 100) ?? throw Invalid("secondCheckBy", "Write the second person who checked");
            if (string.Equals(second, by, StringComparison.OrdinalIgnoreCase)) throw Invalid("secondCheckBy", "The second check is by another person");
            await c.ExecuteAsync("UPDATE bb.CrossMatch SET BedsideAt = SYSUTCDATETIME(), BedsideBy = @by, BedsideBy2 = @second WHERE CrossMatchId = @xid", new { xid = x.Id, by, second }, tx);
            return new { x.UnitNo, second };
        });

    /// <summary>Starts the transfusion with the vital signs before it; it must start within 30 minutes of issue.</summary>
    public Task<BbRequestDto> StartTransfusionAsync(long crossMatchId, BbStart b, int facilityId, string by) =>
        CrossStep(crossMatchId, facilityId, by, "Transfusion started", new[] { "ISSUED" }, async (c, tx, r, x) =>
        {
            if (x.BedsideAt is null) throw new OpdConflict("Do the bedside check first.");
            if (x.StartedAt is not null) throw new OpdConflict("This transfusion has started already.");
            var at = b.At ?? DateTime.UtcNow;
            if (at > DateTime.UtcNow.AddMinutes(5) || (x.IssuedAt is { } iss && at < iss)) throw Invalid("at", "Start time: after the issue, not in the future");
            var late = x.IssuedAt is { } i && (at - i).TotalMinutes > 30;
            var vit = AddVitals(x.Vitals, "BEFORE", b.Vitals ?? throw Invalid("vitals", "Record the vital signs before starting"), by);
            await c.ExecuteAsync("UPDATE bb.CrossMatch SET StartedAt = @at, Vitals = @vit, TransfusionNote = CASE WHEN @late = 1 THEN N'Started more than 30 minutes after issue' ELSE TransfusionNote END WHERE CrossMatchId = @xid",
                new { xid = x.Id, at, vit, late }, tx);
            return new { x.UnitNo, at, late };
        });

    /// <summary>Observations during the transfusion: at 15 minutes, then hourly.</summary>
    public Task<BbRequestDto> ObservationAsync(long crossMatchId, BbObs b, int facilityId, string by) =>
        CrossStep(crossMatchId, facilityId, by, "Transfusion observation", new[] { "ISSUED" }, async (c, tx, r, x) =>
        {
            if (x.StartedAt is null) throw new OpdConflict("The transfusion has not started.");
            var phase = (Clean(b.Phase, 8) ?? "").ToUpperInvariant();
            if (phase is not ("15MIN" or "HOURLY")) throw Invalid("phase", "At 15 minutes or hourly");
            var vit = AddVitals(x.Vitals, phase, b.Vitals ?? throw Invalid("vitals", "Record the vital signs"), by);
            await c.ExecuteAsync("UPDATE bb.CrossMatch SET Vitals = @vit WHERE CrossMatchId = @xid", new { xid = x.Id, vit }, tx);
            return new { x.UnitNo, phase };
        });

    /// <summary>Ends the transfusion: the volume given and the vital signs at the end. The 15-minute observation must be on record.</summary>
    public Task<BbRequestDto> EndTransfusionAsync(long crossMatchId, BbEnd b, int facilityId, string by) =>
        CrossStep(crossMatchId, facilityId, by, "Transfusion ended", new[] { "ISSUED" }, async (c, tx, r, x) =>
        {
            if (x.StartedAt is null) throw new OpdConflict("The transfusion has not started.");
            if (x.Vitals is null || !x.Vitals.Contains("\"15MIN\"")) throw new OpdConflict("Record the observations at 15 minutes first.");
            var at = b.At ?? DateTime.UtcNow;
            if (at <= x.StartedAt || at > DateTime.UtcNow.AddMinutes(5)) throw Invalid("at", "End time: after the start, not in the future");
            if ((at - x.StartedAt.Value).TotalHours > 4) throw Invalid("at", "A unit must be transfused within 4 hours of starting; record a note and end it");
            var vol = b.VolumeGivenMl ?? throw Invalid("volumeGivenMl", "Write the volume given (mL)");
            if (vol is < 1 or > 700) throw Invalid("volumeGivenMl", "Volume 1 to 700 mL");
            var vit = AddVitals(x.Vitals, "END", b.Vitals ?? throw Invalid("vitals", "Record the vital signs at the end"), by);
            await c.ExecuteAsync(@"UPDATE bb.CrossMatch SET EndedAt = @at, VolumeGivenMl = @vol, Vitals = @vit, TransfusionNote = ISNULL(@note, TransfusionNote),
                    Status = 'TRANSFUSED', TransfusedAt = @at, TransfusedBy = @by WHERE CrossMatchId = @xid;
                UPDATE bb.Unit SET Status = 'TRANSFUSED' WHERE UnitId = @uid", new { xid = x.Id, uid = x.UnitId, at, vol = (short)vol, vit, note = Clean(b.Note, 300), by }, tx);
            return new { x.UnitNo, vol };
        });

    // ------------------------------------------------------------------ transfusion reactions (haemovigilance)

    private static readonly string[] Symptoms = { "FEVER", "CHILLS", "RIGORS", "RASH", "ITCHING", "URTICARIA", "BREATHLESS", "WHEEZE", "CHEST_PAIN", "BACK_PAIN", "HYPOTENSION",
        "HYPERTENSION", "TACHYCARDIA", "NAUSEA", "HAEMATURIA", "JAUNDICE", "BLEEDING", "SHOCK", "ANXIETY", "OTHER" };

    /// <summary>The ward reports a reaction: signs, vital signs, whether the transfusion was stopped and what was done. Stopping ends the unit.</summary>
    public Task<BbRequestDto> WardReactionAsync(long crossMatchId, BbWardReaction b, int facilityId, string by) =>
        CrossStep(crossMatchId, facilityId, by, "Transfusion reaction reported", new[] { "ISSUED", "TRANSFUSED" }, async (c, tx, r, x) =>
        {
            var sym = (b.Symptoms ?? new()).Select(s => (Clean(s, 20) ?? "").ToUpperInvariant()).Where(s => s.Length > 0).Distinct().ToList();
            if (sym.Count == 0) throw Invalid("symptoms", "Tick the signs and symptoms");
            if (sym.Any(s => !Symptoms.Contains(s))) throw Invalid("symptoms", "Unknown sign");
            var action = Clean(b.ActionTaken, 500) ?? throw Invalid("actionTaken", "Write what was done (transfusion stopped, line kept open with saline, doctor informed, medicines given)");
            var v = b.Vitals ?? throw Invalid("vitals", "Record the vital signs now");
            if (v.TempC is null || v.Pulse is null || v.BpSys is null || v.BpDia is null) throw Invalid("vitals", "Temperature, pulse and blood pressure");
            if (b.OnsetMinutes is < 0 or > 10080) throw Invalid("onsetMinutes", "Minutes after the start (up to 7 days)");
            var stopped = b.Stopped == true;
            await c.ExecuteAsync(@"INSERT bb.Reaction (CrossMatchId, RequestId, ReportedBy, Symptoms, OnsetMinutes, TempC, Pulse, BpSys, BpDia, Rr, Spo2, TransfusionStopped, VolumeGivenMl, ActionTaken)
                VALUES (@xid, @rid, @by, @sym, @onset, @t, @p, @s, @d, @rr, @o2, @stopped, @vol, @action)",
                new { xid = x.Id, rid = r.Id, by, sym = string.Join(",", sym), onset = (short?)b.OnsetMinutes, t = v.TempC, p = (short?)v.Pulse, s = (short?)v.BpSys, d = (short?)v.BpDia,
                      rr = (short?)v.Rr, o2 = (short?)v.Spo2, stopped, vol = (short?)b.VolumeGivenMl, action }, tx);
            await c.ExecuteAsync(@"UPDATE bb.CrossMatch SET ReactionAt = ISNULL(ReactionAt, SYSUTCDATETIME()), ReactionNote = ISNULL(ReactionNote, @action), ReactionBy = ISNULL(ReactionBy, @by)
                  WHERE CrossMatchId = @xid;
                IF @stopped = 1 AND @status = 'ISSUED'
                BEGIN
                    UPDATE bb.CrossMatch SET Status = 'TRANSFUSED', StoppedEarly = 1, EndedAt = SYSUTCDATETIME(), TransfusedAt = SYSUTCDATETIME(), TransfusedBy = @by,
                        VolumeGivenMl = @vol, StartedAt = ISNULL(StartedAt, SYSUTCDATETIME()) WHERE CrossMatchId = @xid;
                    UPDATE bb.Unit SET Status = 'TRANSFUSED' WHERE UnitId = @uid;
                END", new { xid = x.Id, uid = x.UnitId, action, by, stopped, status = x.Status, vol = (short?)b.VolumeGivenMl }, tx);
            return new { x.UnitNo, sym, stopped };
        });

    public async Task<IEnumerable<BbReactionDto>> ReactionsAsync(int facilityId, string? show)
    {
        await using var c = await _db.OpenAsync();
        var open = (Clean(show, 6) ?? "OPEN").ToUpperInvariant() == "OPEN";
        return await c.QueryAsync<BbReactionDto>(ReactionSql + " WHERE r.FacilityId = @facilityId AND (@open = 0 OR e.ClosedAt IS NULL) ORDER BY e.ReportedAt DESC", new { facilityId, open });
    }

    /// <summary>
    /// The blood centre investigates: post-transfusion grouping and DAT, repeat cross-match, bag culture, plasma and urine Hb.
    /// Closing needs the classification (type, severity, imputability, outcome) and whether it was reported to the Haemovigilance
    /// Programme of India (HvPI).
    /// </summary>
    public async Task<BbRequestDto> InvestigateAsync(long reactionId, BbInvestigation b, int facilityId, string by)
    {
        long xid;
        await using (var c0 = await _db.OpenAsync())
            xid = await c0.ExecuteScalarAsync<long?>("SELECT CrossMatchId FROM bb.Reaction WHERE ReactionId = @reactionId", new { reactionId }) ?? throw new NotFound("Reaction not found");
        return await CrossStep(xid, facilityId, by, "Reaction investigated", new[] { "ISSUED", "TRANSFUSED", "RETURNED" }, async (c, tx, r, x) =>
        {
            var e = r.Reactions.First(z => z.Id == reactionId);
            if (e.ClosedAt is not null) throw new OpdConflict("This reaction is closed.");
            var pg = Group(b.PostGroup, "postGroup");
            string? opt(string? v, string f, params string[] ok) { var s = Clean(v, 20)?.ToUpperInvariant(); return s is null || ok.Contains(s) ? s : throw Invalid(f, "Choose from the list"); }
            var dat = opt(b.PostDat, "postDat", "NEG", "POS");
            var xm = opt(b.RepeatXm, "repeatXm", "COMPATIBLE", "INCOMPATIBLE");
            var cult = opt(b.BagCulture, "bagCulture", "STERILE", "GROWTH", "PENDING");
            var type = opt(b.ReactionType, "reactionType", "FEBRILE", "ALLERGIC", "ANAPHYLAXIS", "AHTR", "DHTR", "TACO", "TRALI", "TAD", "SEPSIS", "HYPOTENSIVE", "OTHER");
            var sev = opt(b.Severity, "severity", "MILD", "MODERATE", "SEVERE", "DEATH");
            var imp = opt(b.Imputability, "imputability", "DEFINITE", "PROBABLE", "POSSIBLE", "UNLIKELY", "EXCLUDED");
            var outc = opt(b.Outcome, "outcome", "RECOVERED", "SEQUELAE", "DEATH", "UNKNOWN");
            var close = b.Close == true;
            if (close)
            {
                if (type is null || sev is null || imp is null || outc is null) throw Invalid("reactionType", "To close: type, severity, imputability and outcome");
                if (b.HvpiReported is null) throw Invalid("hvpiReported", "Has it been reported to HvPI?");
                if (b.HvpiReported == true && Clean(b.HvpiRef, 40) is null) throw Invalid("hvpiRef", "Write the HvPI reference");
            }
            await c.ExecuteAsync(@"UPDATE bb.Reaction SET PostGroup = @pg, PostDat = @dat, RepeatXm = @xm, BagCulture = @cult, PlasmaHb = @phb, UrineHb = @uhb, InvestigationNote = @note,
                    ReactionType = @type, Severity = @sev, Imputability = @imp, Outcome = @outc, HvpiReported = @hv, HvpiRef = @hvRef, HvpiDate = @hvAt,
                    ClosedAt = CASE WHEN @close = 1 THEN SYSUTCDATETIME() END, ClosedBy = CASE WHEN @close = 1 THEN @by END WHERE ReactionId = @reactionId;
                UPDATE bb.CrossMatch SET ReactionType = ISNULL(@type, ReactionType), Severity = ISNULL(@sev, Severity) WHERE CrossMatchId = @xid",
                new { reactionId, xid = x.Id, pg, dat, xm, cult, phb = Clean(b.PlasmaHb, 30), uhb = Clean(b.UrineHb, 30), note = Clean(b.Note, 500), type, sev, imp, outc,
                      hv = b.HvpiReported, hvRef = Clean(b.HvpiRef, 40), hvAt = b.HvpiDate?.ToDateTime(TimeOnly.MinValue), close, by }, tx);
            return new { type, sev, imp, outc, close };
        });
    }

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

    /// <summary>A patient's transfusions, for the doctor.</summary>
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

    /// <summary>An admission's blood requests with their units, transfusions and reactions, for the ward.</summary>
    public async Task<IEnumerable<BbRequestDto>> AdmissionRequestsAsync(int facilityId, long admissionId)
    {
        await using var c = await _db.OpenAsync();
        var ids = await c.QueryAsync<long>("SELECT RequestId FROM bb.Request WHERE FacilityId = @facilityId AND AdmissionId = @admissionId AND Status <> 'CANCELLED' ORDER BY RequestedAt DESC",
            new { facilityId, admissionId });
        var list = new List<BbRequestDto>();
        foreach (var id in ids) { var r = await Request(c, null, id, facilityId); r.CrossMatches = r.CrossMatches.Where(x => x.Status is not ("REJECTED" or "RELEASED")).ToList(); list.Add(r); }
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
