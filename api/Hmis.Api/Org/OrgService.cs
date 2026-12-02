using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Org;

/// <summary>
/// The organisation that runs the hospital (one row, with its logos) and its units / locations (core.Facility).
/// Each unit keeps its own address, GSTIN, licences, UHID prefix, departments, stores, stock and bill numbers;
/// users are given the units they may work in and switch between them from the top bar.
/// </summary>
public sealed partial class OrgService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] EntityTypes = { "TRUST", "SOCIETY", "COMPANY", "LLP", "PARTNERSHIP", "PROPRIETOR", "GOVERNMENT" };
    private const int MaxImageBytes = 1024 * 1024;
    private readonly Db _db;
    private readonly string? _notice;
    public OrgService(Db db, IConfiguration cfg)
    {
        _db = db;
        _notice = string.IsNullOrWhiteSpace(cfg["Demo:Notice"]) ? null : cfg["Demo:Notice"]!.Trim();
    }

    [GeneratedRegex(@"^[0-9]{2}[A-Z]{5}[0-9]{4}[A-Z][1-9A-Z]Z[0-9A-Z]$")] private static partial Regex GstinPattern();
    [GeneratedRegex(@"^[A-Z]{5}[0-9]{4}[A-Z]$")] private static partial Regex PanPattern();
    [GeneratedRegex(@"^[A-Z]{4}[0-9]{5}[A-Z]$")] private static partial Regex TanPattern();
    [GeneratedRegex(@"^[LU][0-9]{5}[A-Z]{2}[0-9]{4}[A-Z]{3}[0-9]{6}$")] private static partial Regex CinPattern();
    [GeneratedRegex(@"^[1-9][0-9]{5}$")] private static partial Regex PinPattern();
    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")] private static partial Regex EmailPattern();
    [GeneratedRegex(@"^[A-Z0-9][A-Z0-9:/\-]{1,9}$")] private static partial Regex PrefixPattern();
    [GeneratedRegex(@"^data:(image/(?:png|jpeg|webp));base64,([A-Za-z0-9+/]+={0,2})$")] private static partial Regex DataUrlPattern();

    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static string? Upper(string? s, int max) => Clean(s, max)?.ToUpperInvariant();
    private static ValidationFailed Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = new[] { message } });
    private static string? DataUrl(byte[]? bytes, string? type) => bytes is null || type is null ? null : $"data:{type};base64,{Convert.ToBase64String(bytes)}";

    private static Task Audit(SqlConnection c, IDbTransaction? tx, string entity, string key, string action, object? oldValues, object? newValues, string by) =>
        c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, OldValues, NewValues, ChangedBy)
                         VALUES (@entity, @key, @action, @oldJson, @newJson, @by)",
            new
            {
                entity, key, action, by,
                oldJson = oldValues is null ? null : JsonSerializer.Serialize(oldValues, Json),
                newJson = newValues is null ? null : JsonSerializer.Serialize(newValues, Json)
            }, tx);

    private static Task<bool> LookupOk(SqlConnection c, IDbTransaction? tx, string type, string code) =>
        c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM core.LookupValue WHERE TypeCode = @type AND Code = @code AND IsActive = 1", new { type, code }, tx);

    /// <summary>Checks a data URL is a PNG, JPEG or WebP picture of at most 1 MB (by its first bytes, not only its label).</summary>
    private static (byte[] Bytes, string Type) ParseImage(string data, string field)
    {
        var m = DataUrlPattern().Match(data.Trim());
        if (!m.Success) throw Invalid(field, "Choose a PNG, JPEG or WebP picture");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(m.Groups[2].Value); }
        catch (FormatException) { throw Invalid(field, "The picture could not be read"); }
        if (bytes.Length > MaxImageBytes) throw Invalid(field, "The picture is larger than 1 MB");
        var type = m.Groups[1].Value;
        var ok = type switch
        {
            "image/png" => bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47,
            "image/jpeg" => bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF,
            "image/webp" => bytes.Length > 12 && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
                            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P',
            _ => false
        };
        if (!ok) throw Invalid(field, "The file is not a PNG, JPEG or WebP picture");
        return (bytes, type);
    }

    private static void CheckContact(Dictionary<string, string[]> err, string? gstin, string? pin, string? email)
    {
        if (gstin is not null && !GstinPattern().IsMatch(gstin)) err["gstin"] = new[] { "Enter the 15-character GSTIN, e.g. 08ABCDE1234F1Z5" };
        if (pin is not null && !PinPattern().IsMatch(pin)) err["pin"] = new[] { "Enter the 6-digit PIN code" };
        if (email is not null && !EmailPattern().IsMatch(email)) err["email"] = new[] { "Check the e-mail address" };
    }

    // ================================================================== branding (sign-in page and every screen)

    public async Task<BrandingDto> BrandingAsync()
    {
        await using var c = await _db.OpenAsync();
        var r = await c.QuerySingleOrDefaultAsync(@"SELECT DisplayName, ShortName, LegalName, Tagline, PrintFooter, LogoVersion, LogoData, LogoType, MarkData, MarkType
            FROM core.Organisation WHERE OrganisationId = 1");
        var units = (await c.QueryAsync<LoginUnitDto>("SELECT FacilityId AS Id, Name, ShortName, City, UnitType FROM core.Facility WHERE IsActive = 1 ORDER BY SortOrder, Name")).ToList();
        if (r is null) return new BrandingDto { DisplayName = "Hospital", ShortName = "HMIS", LegalName = "Hospital", Units = units, Notice = _notice };
        return new BrandingDto
        {
            DisplayName = r.DisplayName, ShortName = r.ShortName, LegalName = r.LegalName, Tagline = r.Tagline, PrintFooter = r.PrintFooter,
            LogoVersion = r.LogoVersion, Logo = DataUrl((byte[]?)r.LogoData, (string?)r.LogoType), Mark = DataUrl((byte[]?)r.MarkData, (string?)r.MarkType),
            Units = units, Notice = _notice
        };
    }

    // ================================================================== organisation

    private const string OrgSql = @"SELECT LegalName, DisplayName, ShortName, Tagline, EntityType, Cin, Pan, Tan, Gstin, AddressLine, City, StateCode, Pin,
            Phone, Email, Website, PrintFooter, LogoVersion, UpdatedAt, UpdatedBy,
            CAST(CASE WHEN LogoData IS NULL THEN 0 ELSE 1 END AS bit) AS HasLogo, CAST(CASE WHEN MarkData IS NULL THEN 0 ELSE 1 END AS bit) AS HasMark
        FROM core.Organisation WHERE OrganisationId = 1";

    public async Task<OrganisationDto> OrganisationAsync()
    {
        await using var c = await _db.OpenAsync();
        return await c.QuerySingleOrDefaultAsync<OrganisationDto>(OrgSql) ?? throw new NotFound("The organisation is not set up. Run database change 022.");
    }

    public async Task<OrganisationDto> SaveOrganisationAsync(OrganisationEdit b, string by)
    {
        var v = new
        {
            legal = Clean(b.LegalName, 200), display = Clean(b.DisplayName, 150), shortName = Clean(b.ShortName, 20), tagline = Clean(b.Tagline, 120),
            entity = Upper(b.EntityType, 20), cin = Upper(b.Cin, 21), pan = Upper(b.Pan, 10), tan = Upper(b.Tan, 10), gstin = Upper(b.Gstin, 15),
            address = Clean(b.AddressLine, 250), city = Clean(b.City, 80), state = Upper(b.StateCode, 20), pin = Clean(b.Pin, 10),
            phone = Clean(b.Phone, 20), email = Clean(b.Email, 120), website = Clean(b.Website, 150), footer = Clean(b.PrintFooter, 300), by
        };
        var err = new Dictionary<string, string[]>();
        if (v.legal is null) err["legalName"] = new[] { "Enter the registered name" };
        if (v.display is null) err["displayName"] = new[] { "Enter the name to show in the application" };
        if (v.shortName is null) err["shortName"] = new[] { "Enter a short name" };
        if (v.entity is not null && !EntityTypes.Contains(v.entity)) err["entityType"] = new[] { "Choose the kind of organisation" };
        if (v.cin is not null && !CinPattern().IsMatch(v.cin)) err["cin"] = new[] { "Enter the 21-character CIN" };
        if (v.pan is not null && !PanPattern().IsMatch(v.pan)) err["pan"] = new[] { "Enter the 10-character PAN, e.g. ABCDE1234F" };
        if (v.tan is not null && !TanPattern().IsMatch(v.tan)) err["tan"] = new[] { "Enter the 10-character TAN, e.g. JPRA12345B" };
        CheckContact(err, v.gstin, v.pin, v.email);
        if (err.Count > 0) throw new ValidationFailed(err);

        await using var c = await _db.OpenAsync();
        if (v.state is not null && !await LookupOk(c, null, "STATE", v.state)) throw Invalid("stateCode", "Choose the state from the list");
        await using var tx = await c.BeginTransactionAsync();
        var old = await c.QuerySingleOrDefaultAsync<OrganisationDto>(OrgSql, transaction: tx) ?? throw new NotFound("The organisation is not set up. Run database change 022.");
        await c.ExecuteAsync(@"UPDATE core.Organisation SET LegalName = @legal, DisplayName = @display, ShortName = @shortName, Tagline = @tagline,
                EntityType = @entity, Cin = @cin, Pan = @pan, Tan = @tan, Gstin = @gstin, AddressLine = @address, City = @city, StateCode = @state,
                Pin = @pin, Phone = @phone, Email = @email, Website = @website, PrintFooter = @footer, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
            WHERE OrganisationId = 1", v, tx);
        await Audit(c, tx, "Organisation", "1", "U", old, v, by);
        await tx.CommitAsync();
        return await c.QuerySingleAsync<OrganisationDto>(OrgSql);
    }

    public async Task<OrganisationDto> SaveLogoAsync(LogoEdit b, string by)
    {
        var kind = (Clean(b.Kind, 10) ?? "").ToUpperInvariant();
        if (kind is not ("LOGO" or "MARK")) throw Invalid("kind", "Say which picture: LOGO or MARK");
        var field = kind == "LOGO" ? "logo" : "mark";
        (byte[] Bytes, string Type)? img = string.IsNullOrWhiteSpace(b.Data) ? null : ParseImage(b.Data, field);
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var sql = kind == "LOGO"
            ? "UPDATE core.Organisation SET LogoData = @data, LogoType = @type, LogoVersion = LogoVersion + 1, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE OrganisationId = 1"
            : "UPDATE core.Organisation SET MarkData = @data, MarkType = @type, LogoVersion = LogoVersion + 1, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE OrganisationId = 1";
        var p = new DynamicParameters();
        p.Add("@data", img?.Bytes, DbType.Binary, size: -1);
        p.Add("@type", img?.Type);
        p.Add("@by", by);
        if (await c.ExecuteAsync(sql, p, tx) == 0) throw new NotFound("The organisation is not set up. Run database change 022.");
        await Audit(c, tx, "Organisation", "1", "U", null, new { picture = field, removed = img is null, bytes = img?.Bytes.Length, type = img?.Type }, by);
        await tx.CommitAsync();
        return await c.QuerySingleAsync<OrganisationDto>(OrgSql);
    }

    // ================================================================== units / locations

    private const string UnitSql = @"SELECT f.FacilityId AS Id, f.Code, f.Name, f.ShortName, f.UnitType, f.ParentFacilityId AS ParentId, p.Name AS ParentName,
            f.AddressLine, f.City, f.StateCode, f.Pin, f.Phone, f.Email, f.Website, f.Gstin, f.LicenceNumber, f.NabhNo, f.NablNo, f.DrugLicenceNo, f.RohiniId,
            f.BedCount, f.UhidPrefix, f.PrintLine, f.SortOrder, f.IsActive AS Active, f.LogoVersion,
            CAST(CASE WHEN f.LogoData IS NULL THEN 0 ELSE 1 END AS bit) AS HasLogo,
            (SELECT COUNT(*) FROM sec.UserFacility uf WHERE uf.FacilityId = f.FacilityId) AS UserCount,
            (SELECT COUNT(*) FROM pat.Patient pt WHERE pt.FacilityId = f.FacilityId) AS PatientCount
        FROM core.Facility f LEFT JOIN core.Facility p ON p.FacilityId = f.ParentFacilityId";

    public async Task<List<UnitDto>> UnitsAsync(bool includeInactive)
    {
        await using var c = await _db.OpenAsync();
        return (await c.QueryAsync<UnitDto>(UnitSql + " WHERE (@all = 1 OR f.IsActive = 1) ORDER BY f.SortOrder, f.Name", new { all = includeInactive ? 1 : 0 })).ToList();
    }

    public async Task<UnitDto> UnitAsync(int id)
    {
        await using var c = await _db.OpenAsync();
        return await c.QuerySingleOrDefaultAsync<UnitDto>(UnitSql + " WHERE f.FacilityId = @id", new { id }) ?? throw new NotFound("Unit not found");
    }

    public async Task<UnitDto> SaveUnitAsync(int? id, UnitEdit b, int currentFacilityId, string by)
    {
        var v = new
        {
            name = Clean(b.Name, 150), shortName = Clean(b.ShortName, 40), type = Upper(b.UnitType, 20), parent = b.ParentId, prefix = Upper(b.UhidPrefix, 10),
            address = Clean(b.AddressLine, 250), city = Clean(b.City, 80), state = Upper(b.StateCode, 20), pin = Clean(b.Pin, 10),
            phone = Clean(b.Phone, 20), email = Clean(b.Email, 120), website = Clean(b.Website, 150), gstin = Upper(b.Gstin, 15),
            licence = Clean(b.LicenceNumber, 60), nabh = Clean(b.NabhNo, 60), nabl = Clean(b.NablNo, 60), drug = Clean(b.DrugLicenceNo, 100),
            rohini = Clean(b.RohiniId, 20), beds = b.BedCount, printLine = Clean(b.PrintLine, 200), sort = b.SortOrder ?? 100, active = b.Active ?? true, by, id
        };
        var err = new Dictionary<string, string[]>();
        if (v.name is null) err["name"] = new[] { "Enter the unit name" };
        if (v.shortName is null) err["shortName"] = new[] { "Enter a short name, e.g. JMCHRC Sitapura" };
        if (v.type is null) err["unitType"] = new[] { "Choose the kind of unit" };
        if (v.prefix is null) err["uhidPrefix"] = new[] { "Enter the UHID prefix, e.g. JMCHRC:" };
        else if (!PrefixPattern().IsMatch(v.prefix)) err["uhidPrefix"] = new[] { "2 to 10 letters or digits; : / - allowed after the first" };
        if (v.beds is < 0 or > 100000) err["bedCount"] = new[] { "Check the number of beds" };
        if (id is not null && v.parent == id) err["parentId"] = new[] { "A unit cannot sit under itself" };
        CheckContact(err, v.gstin, v.pin, v.email);
        if (err.Count > 0) throw new ValidationFailed(err);

        await using var c = await _db.OpenAsync();
        if (!await LookupOk(c, null, "UNIT_TYPE", v.type!)) throw Invalid("unitType", "Choose the kind of unit from the list");
        if (v.state is not null && !await LookupOk(c, null, "STATE", v.state)) throw Invalid("stateCode", "Choose the state from the list");
        if (v.parent is { } par)
        {
            var parentRow = await c.QuerySingleOrDefaultAsync<ParentRow>(
                "SELECT FacilityId AS Id, ParentFacilityId AS ParentId FROM core.Facility WHERE FacilityId = @par AND IsActive = 1", new { par });
            if (parentRow is null) throw Invalid("parentId", "Choose the main unit from the list");
            if (parentRow.ParentId is not null) throw Invalid("parentId", "Choose a main unit: a location cannot sit under another location");
            if (id is not null && await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM core.Facility WHERE ParentFacilityId = @id", new { id }))
                throw Invalid("parentId", "Other locations sit under this unit, so it cannot move under another one");
        }
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM core.Facility WHERE Name = @name AND (@id IS NULL OR FacilityId <> @id)", new { v.name, id }))
            throw Invalid("name", $"There is already a unit called '{v.name}'");
        if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM core.Facility WHERE UhidPrefix = @prefix AND (@id IS NULL OR FacilityId <> @id)", new { v.prefix, id }))
            throw Invalid("uhidPrefix", "Another unit already uses this UHID prefix");

        await using var tx = await c.BeginTransactionAsync();
        if (id is null)
        {
            var n = await c.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(CAST(SUBSTRING(Code, 2, 9) AS int)), 0) FROM core.Facility WITH (UPDLOCK, HOLDLOCK) WHERE Code LIKE 'U[0-9]%' AND Code NOT LIKE 'U%[^0-9]%'", transaction: tx);
            var code = "U" + (n + 1).ToString().PadLeft(3, '0');
            id = await c.ExecuteScalarAsync<int>(@"INSERT core.Facility (OrganisationId, Code, Name, ShortName, UnitType, ParentFacilityId, UhidPrefix, AddressLine, City, StateCode, Pin,
                    Phone, Email, Website, Gstin, LicenceNumber, NabhNo, NablNo, DrugLicenceNo, RohiniId, BedCount, PrintLine, SortOrder, IsActive, CreatedBy)
                OUTPUT INSERTED.FacilityId
                VALUES (1, @code, @name, @shortName, @type, @parent, @prefix, @address, @city, @state, @pin,
                    @phone, @email, @website, @gstin, @licence, @nabh, @nabl, @drug, @rohini, @beds, @printLine, @sort, @active, @by)",
                new { code, v.name, v.shortName, v.type, v.parent, v.prefix, v.address, v.city, v.state, v.pin, v.phone, v.email, v.website, v.gstin,
                      v.licence, v.nabh, v.nabl, v.drug, v.rohini, v.beds, v.printLine, v.sort, v.active, by }, tx);
            // Whoever adds a unit can work in it straight away (to set up its departments, stores and so on).
            await c.ExecuteAsync(@"INSERT sec.UserFacility (UserId, FacilityId) SELECT UserId, @id FROM sec.AppUser WHERE Username = @by
                AND NOT EXISTS (SELECT 1 FROM sec.UserFacility x WHERE x.UserId = sec.AppUser.UserId AND x.FacilityId = @id)", new { id, by }, tx);
            await Audit(c, tx, "Unit", code, "C", null, v, by);
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<UnitDto>(UnitSql + " WHERE f.FacilityId = @id", new { id }, tx) ?? throw new NotFound("Unit not found");
            if (old.UhidPrefix != v.prefix && old.PatientCount > 0)
                throw Invalid("uhidPrefix", $"{old.PatientCount} patients already have UHIDs with '{old.UhidPrefix}'. The prefix cannot change now.");
            if (!v.active && old.Active)
            {
                if (id == currentFacilityId) throw new OpdConflict("You are signed in to this unit. Switch to another unit before marking it inactive.");
                if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Facility WHERE IsActive = 1 AND FacilityId <> @id", new { id }, tx) == 0)
                    throw new OpdConflict("This is the only active unit.");
                if (await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM core.Facility WHERE ParentFacilityId = @id AND IsActive = 1", new { id }, tx))
                    throw new OpdConflict("Active locations sit under this unit. Mark them inactive first.");
            }
            await c.ExecuteAsync(@"UPDATE core.Facility SET Name = @name, ShortName = @shortName, UnitType = @type, ParentFacilityId = @parent, UhidPrefix = @prefix,
                    AddressLine = @address, City = @city, StateCode = @state, Pin = @pin, Phone = @phone, Email = @email, Website = @website, Gstin = @gstin,
                    LicenceNumber = @licence, NabhNo = @nabh, NablNo = @nabl, DrugLicenceNo = @drug, RohiniId = @rohini, BedCount = @beds, PrintLine = @printLine,
                    SortOrder = @sort, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                WHERE FacilityId = @id", v, tx);
            await Audit(c, tx, "Unit", old.Code, "U", old, v, by);
        }
        await tx.CommitAsync();
        return await c.QuerySingleAsync<UnitDto>(UnitSql + " WHERE f.FacilityId = @id", new { id });
    }

    public async Task<UnitDto> SaveUnitLogoAsync(int id, LogoEdit b, string by)
    {
        (byte[] Bytes, string Type)? img = string.IsNullOrWhiteSpace(b.Data) ? null : ParseImage(b.Data, "logo");
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var p = new DynamicParameters();
        p.Add("@data", img?.Bytes, DbType.Binary, size: -1);
        p.Add("@type", img?.Type);
        p.Add("@by", by);
        p.Add("@id", id);
        var code = await c.ExecuteScalarAsync<string?>("SELECT Code FROM core.Facility WHERE FacilityId = @id", new { id }, tx) ?? throw new NotFound("Unit not found");
        await c.ExecuteAsync("UPDATE core.Facility SET LogoData = @data, LogoType = @type, LogoVersion = LogoVersion + 1, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE FacilityId = @id", p, tx);
        await Audit(c, tx, "Unit", code, "U", null, new { picture = "logo", removed = img is null, bytes = img?.Bytes.Length, type = img?.Type }, by);
        await tx.CommitAsync();
        return await c.QuerySingleAsync<UnitDto>(UnitSql + " WHERE f.FacilityId = @id", new { id });
    }

    private sealed class ParentRow { public int Id { get; set; } public int? ParentId { get; set; } }

    // ================================================================== the units a user can work in

    private sealed class MyUnitRow
    {
        public int Id { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string? ShortName { get; set; }
        public string? UnitType { get; set; }
        public string? AddressLine { get; set; }
        public string? City { get; set; }
        public string? StateCode { get; set; }
        public string? Pin { get; set; }
        public string? Phone { get; set; }
        public string? Email { get; set; }
        public string? Website { get; set; }
        public string? Gstin { get; set; }
        public string? LicenceNumber { get; set; }
        public string? NabhNo { get; set; }
        public string? NablNo { get; set; }
        public string? DrugLicenceNo { get; set; }
        public string? PrintLine { get; set; }
        public int LogoVersion { get; set; }
        public byte[]? LogoData { get; set; }
        public string? LogoType { get; set; }
    }

    public async Task<List<MyUnitDto>> MyUnitsAsync(string username, int currentFacilityId)
    {
        await using var c = await _db.OpenAsync();
        var rows = await c.QueryAsync<MyUnitRow>(@"SELECT f.FacilityId AS Id, f.Code, f.Name, f.ShortName, f.UnitType, f.AddressLine, f.City, f.StateCode, f.Pin, f.Phone,
                f.Email, f.Website, f.Gstin, f.LicenceNumber, f.NabhNo, f.NablNo, f.DrugLicenceNo, f.PrintLine, f.LogoVersion, f.LogoData, f.LogoType
              FROM core.Facility f
             WHERE f.IsActive = 1 AND EXISTS (SELECT 1 FROM sec.UserFacility uf JOIN sec.AppUser u ON u.UserId = uf.UserId
                                               WHERE uf.FacilityId = f.FacilityId AND u.Username = @username)
             ORDER BY f.SortOrder, f.Name", new { username });
        return rows.Select(r => new MyUnitDto
        {
            Id = r.Id, Code = r.Code, Name = r.Name, ShortName = r.ShortName, UnitType = r.UnitType, AddressLine = r.AddressLine, City = r.City,
            StateCode = r.StateCode, Pin = r.Pin, Phone = r.Phone, Email = r.Email, Website = r.Website, Gstin = r.Gstin, LicenceNumber = r.LicenceNumber,
            NabhNo = r.NabhNo, NablNo = r.NablNo, DrugLicenceNo = r.DrugLicenceNo, PrintLine = r.PrintLine, LogoVersion = r.LogoVersion,
            Logo = DataUrl(r.LogoData, r.LogoType), Current = r.Id == currentFacilityId
        }).ToList();
    }

    public async Task<List<UserUnitDto>> UserUnitsAsync(int userId)
    {
        await using var c = await _db.OpenAsync();
        if (!await c.ExecuteScalarAsync<bool>("SELECT CAST(COUNT(*) AS bit) FROM sec.AppUser WHERE UserId = @userId", new { userId })) throw new NotFound("User not found");
        return (await c.QueryAsync<UserUnitDto>(@"SELECT f.FacilityId AS Id, f.Code, f.Name, p.Name AS ParentName, f.IsActive AS Active,
                CAST(CASE WHEN uf.UserId IS NULL THEN 0 ELSE 1 END AS bit) AS Assigned,
                CAST(CASE WHEN u.DefaultFacilityId = f.FacilityId THEN 1 ELSE 0 END AS bit) AS IsDefault
              FROM core.Facility f
              LEFT JOIN core.Facility p ON p.FacilityId = f.ParentFacilityId
              LEFT JOIN sec.UserFacility uf ON uf.FacilityId = f.FacilityId AND uf.UserId = @userId
              JOIN sec.AppUser u ON u.UserId = @userId
             WHERE f.IsActive = 1 OR uf.UserId IS NOT NULL
             ORDER BY f.SortOrder, f.Name", new { userId })).ToList();
    }

    public async Task<List<UserUnitDto>> SaveUserUnitsAsync(int userId, UserUnitsEdit b, string by)
    {
        var ids = (b.FacilityIds ?? Array.Empty<int>()).Distinct().ToArray();
        if (ids.Length == 0) throw Invalid("facilityIds", "Tick at least one unit");
        var def = b.DefaultFacilityId is { } d && ids.Contains(d) ? d : ids[0];
        await using var c = await _db.OpenAsync();
        var username = await c.ExecuteScalarAsync<string?>("SELECT Username FROM sec.AppUser WHERE UserId = @userId", new { userId }) ?? throw new NotFound("User not found");
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Facility WHERE FacilityId IN @ids", new { ids }) != ids.Length)
            throw Invalid("facilityIds", "One of the units is not in the list any more");
        await using var tx = await c.BeginTransactionAsync();
        var old = (await c.QueryAsync<int>("SELECT FacilityId FROM sec.UserFacility WHERE UserId = @userId", new { userId }, tx)).ToArray();
        await c.ExecuteAsync("DELETE sec.UserFacility WHERE UserId = @userId AND FacilityId NOT IN @ids", new { userId, ids }, tx);
        await c.ExecuteAsync(@"INSERT sec.UserFacility (UserId, FacilityId) SELECT @userId, @f
                WHERE NOT EXISTS (SELECT 1 FROM sec.UserFacility WHERE UserId = @userId AND FacilityId = @f)", ids.Select(f => new { userId, f }), tx);
        await c.ExecuteAsync("UPDATE sec.AppUser SET DefaultFacilityId = @def, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE UserId = @userId", new { def, by, userId }, tx);
        await Audit(c, tx, "UserUnits", username, "U", new { units = old }, new { units = ids, defaultUnit = def }, by);
        await tx.CommitAsync();
        return await UserUnitsAsync(userId);
    }
}
