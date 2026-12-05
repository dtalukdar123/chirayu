using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Hmis.Api.Abdm;

/* ======================================================================================
 * ABDM bridge (change 045)
 *
 * The ABDM gateway (HIE-CM) works by callbacks: it POSTs to the hospital's bridge URL
 * ({BridgeUrl}/api/v3/hip/...), the HMIS answers 202 at once, and later sends its answer to the gateway
 * (e.g. /patient-share/v3/on-share) quoting the REQUEST-ID it received.
 *
 *   AbdmHie          calls to the gateway (session token, standard headers), every message logged in abdm.Message
 *   GatewaySignature checks the gateway's signed token (JWKS from Abdm:CertsUrl) on every callback
 *   AbdmBridge       receives the callbacks; Scan and Share (M1) now; the M2 and M3 paths are logged and answered 202
 *   AbdmShareService the registration desk's queue of shared profiles, counters, set-up
 *
 * Simulator mode: nothing goes to ABDM; answers are logged as "not sent"; the set-up screen can play a Scan and Share.
 * ====================================================================================== */

public sealed class AbdmHie
{
    private readonly IHttpClientFactory _hf;
    private readonly AbdmOptions _o;
    private readonly Db _db;
    private readonly ILogger<AbdmHie> _log;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string? _token; private static DateTime _tokenUntil;

    public AbdmHie(IHttpClientFactory hf, IOptions<AbdmOptions> o, Db db, ILogger<AbdmHie> log) { _hf = hf; _o = o.Value; _db = db; _log = log; }
    public AbdmOptions Options => _o;
    public string ModeName => _o.IsSimulator ? "Simulator" : _o.Mode;
    private static string Stamp() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
    private HttpClient Http() { var h = _hf.CreateClient("abdm"); h.Timeout = TimeSpan.FromSeconds(Math.Clamp(_o.TimeoutSeconds, 5, 120)); return h; }

    /// <summary>The gateway session token, cached until a minute before it expires.</summary>
    public async Task<(string Token, DateTime Until)> SessionAsync(bool fresh = false)
    {
        if (!fresh && _token is not null && DateTime.UtcNow < _tokenUntil) return (_token, _tokenUntil);
        await Gate.WaitAsync();
        try
        {
            if (!fresh && _token is not null && DateTime.UtcNow < _tokenUntil) return (_token, _tokenUntil);
            if (string.IsNullOrWhiteSpace(_o.ClientId) || string.IsNullOrWhiteSpace(_o.ClientSecret))
                throw new AbdmError("ABDM keys are not set on the server (Abdm:ClientId and Abdm:ClientSecret in C:\\HMIS\\config\\appsettings.Production.json).", 503);
            using var req = new HttpRequestMessage(HttpMethod.Post, _o.SessionUrl)
            {
                Content = new StringContent(new JsonObject { ["clientId"] = _o.ClientId, ["clientSecret"] = _o.ClientSecret, ["grantType"] = "client_credentials" }.ToJsonString(), Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("REQUEST-ID", Guid.NewGuid().ToString());
            req.Headers.TryAddWithoutValidation("TIMESTAMP", Stamp());
            req.Headers.TryAddWithoutValidation("X-CM-ID", _o.CmId);
            var (status, text) = await Raw(req);
            JsonNode? body = null; try { body = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text); } catch (JsonException) { }
            await LogAsync("OUT", "POST", _o.SessionUrl, null, null, status, status is >= 200 and < 300, null, null, status is >= 200 and < 300 ? null : Short(text));
            if (status is < 200 or >= 300) throw new AbdmError($"ABDM did not accept the hospital's keys (HTTP {status}): {Short(text)}", 502);
            var tok = body?["accessToken"]?.GetValue<string>() ?? body?["access_token"]?.GetValue<string>() ?? throw new AbdmError("ABDM sent no session token", 502);
            var secs = 600; try { secs = body?["expiresIn"]?.GetValue<int>() ?? body?["expires_in"]?.GetValue<int>() ?? 600; } catch { }
            _token = tok; _tokenUntil = DateTime.UtcNow.AddSeconds(Math.Max(60, secs - 60));
            return (_token, _tokenUntil);
        }
        finally { Gate.Release(); }
    }

    private async Task<(int Status, string Text)> Raw(HttpRequestMessage req)
    {
        try
        {
            using var res = await Http().SendAsync(req);
            return ((int)res.StatusCode, await res.Content.ReadAsStringAsync());
        }
        catch (TaskCanceledException) { return (504, "ABDM did not answer in time"); }
        catch (HttpRequestException ex) { _log.LogWarning(ex, "ABDM unreachable"); return (502, "The HMIS server cannot reach ABDM (internet, firewall or proxy to *.abdm.gov.in)"); }
    }

    /// <summary>Sends a message to the gateway. In the simulator nothing is sent and the message is logged as "not sent".</summary>
    public async Task<(bool Ok, int? Status, string? Error)> SendAsync(HttpMethod method, string url, JsonNode body, string? hipId = null, string? responseTo = null)
    {
        var requestId = Guid.NewGuid().ToString();
        if (_o.IsSimulator)
        {
            await LogAsync("OUT", method.Method, url, requestId, responseTo, null, true, null, body, "Simulator: not sent to ABDM");
            return (true, null, null);
        }
        try
        {
            var (token, _) = await SessionAsync();
            using var req = new HttpRequestMessage(method, url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            req.Headers.TryAddWithoutValidation("REQUEST-ID", requestId);
            req.Headers.TryAddWithoutValidation("TIMESTAMP", Stamp());
            req.Headers.TryAddWithoutValidation("X-CM-ID", _o.CmId);
            if (!string.IsNullOrWhiteSpace(hipId)) req.Headers.TryAddWithoutValidation("X-HIP-ID", hipId);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            var (status, text) = await Raw(req);
            if (status == 401) _token = null;
            var ok = status is >= 200 and < 300;
            await LogAsync("OUT", method.Method, url, requestId, responseTo, status, ok, null, body, ok ? null : Short(text));
            return (ok, status, ok ? null : $"HTTP {status}: {Short(text)}");
        }
        catch (AbdmError e)
        {
            await LogAsync("OUT", method.Method, url, requestId, responseTo, e.Status, false, null, body, e.Message);
            return (false, e.Status, e.Message);
        }
    }

    public async Task LogAsync(string dir, string method, string path, string? requestId, string? responseTo, int? status, bool ok, bool? verified, JsonNode? body, string? error)
    {
        try
        {
            await using var c = await _db.OpenAsync();
            await c.ExecuteAsync(@"INSERT abdm.Message (Direction, Mode, Method, Path, RequestId, ResponseTo, HttpStatus, Ok, Verified, Body, Error)
                VALUES (@dir, @mode, @method, @path, @requestId, @responseTo, @status, @ok, @verified, @body, @error)",
                new { dir, mode = ModeName, method, path = path.Length > 300 ? path[..300] : path, requestId, responseTo, status, ok, verified,
                      body = body is null ? null : Mask(body).ToJsonString(), error = error is { Length: > 400 } ? error[..400] : error });
        }
        catch (Exception ex) { _log.LogWarning(ex, "Could not log an ABDM message"); }
    }

    private static string Short(string? t) { t = (t ?? "").Replace('\n', ' ').Trim(); return t.Length > 300 ? t[..300] : t; }

    private static readonly Regex Phone = new(@"^\+?[0-9\- ]{8,15}$");
    /// <summary>A copy for the log: Aadhaar removed, mobile numbers masked to the last 4 digits.</summary>
    public static JsonNode Mask(JsonNode n)
    {
        var copy = JsonNode.Parse(n.ToJsonString())!;
        void Walk(JsonNode? x)
        {
            if (x is JsonObject o)
                foreach (var k in o.Select(p => p.Key).ToList())
                {
                    var lk = k.ToLowerInvariant();
                    if (lk.Contains("aadhaar") || lk.Contains("otp") || lk.Contains("token") && lk != "tokennumber") { o[k] = "***"; continue; }
                    if ((lk.Contains("mobile") || lk.Contains("phone")) && o[k] is JsonValue v && v.TryGetValue<string>(out var s) && Phone.IsMatch(s))
                    { var d = new string(s.Where(char.IsDigit).ToArray()); o[k] = d.Length > 4 ? new string('*', d.Length - 4) + d[^4..] : "****"; continue; }
                    Walk(o[k]);
                }
            else if (x is JsonArray a) foreach (var i in a) Walk(i);
        }
        Walk(copy);
        return copy;
    }
}

/// <summary>Checks that a callback was signed by the ABDM gateway (RS256 token, keys from Abdm:CertsUrl, cached one hour).</summary>
public sealed class GatewaySignature
{
    private readonly IHttpClientFactory _hf; private readonly AbdmOptions _o; private readonly ILogger<GatewaySignature> _log;
    private static Dictionary<string, RSA>? _keys; private static DateTime _until;
    public GatewaySignature(IHttpClientFactory hf, IOptions<AbdmOptions> o, ILogger<GatewaySignature> log) { _hf = hf; _o = o.Value; _log = log; }

    private static byte[] B64Url(string s) { s = s.Replace('-', '+').Replace('_', '/'); return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=')); }

    private async Task<Dictionary<string, RSA>> KeysAsync(bool fresh)
    {
        if (!fresh && _keys is not null && DateTime.UtcNow < _until) return _keys;
        using var h = _hf.CreateClient("abdm");
        var text = await h.GetStringAsync(_o.CertsUrl);
        var doc = JsonNode.Parse(text);
        var keys = new Dictionary<string, RSA>();
        foreach (var k in doc?["keys"]?.AsArray() ?? new JsonArray())
        {
            if (k?["kty"]?.GetValue<string>() != "RSA") continue;
            var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters { Modulus = B64Url(k["n"]!.GetValue<string>()), Exponent = B64Url(k["e"]!.GetValue<string>()) });
            keys[k["kid"]?.GetValue<string>() ?? ""] = rsa;
        }
        _keys = keys; _until = DateTime.UtcNow.AddHours(1);
        return keys;
    }

    /// <summary>(ok, reason). The token is the Authorization header's bearer token.</summary>
    public async Task<(bool Ok, string? Reason)> VerifyAsync(string? authorization)
    {
        var tok = authorization?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true ? authorization[7..].Trim() : authorization?.Trim();
        if (string.IsNullOrEmpty(tok)) return (false, "no Authorization token");
        var parts = tok.Split('.');
        if (parts.Length != 3) return (false, "not a signed token");
        try
        {
            var head = JsonNode.Parse(B64Url(parts[0]))!; var payload = JsonNode.Parse(B64Url(parts[1]))!;
            if (head["alg"]?.GetValue<string>() != "RS256") return (false, "unexpected signing method");
            var kid = head["kid"]?.GetValue<string>() ?? "";
            var data = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]); var sig = B64Url(parts[2]);
            bool Check(Dictionary<string, RSA> ks) => (ks.TryGetValue(kid, out var one) ? new[] { one } : ks.Values.ToArray())
                .Any(r => r.VerifyData(data, sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            var ok = Check(await KeysAsync(false)) || Check(await KeysAsync(true));
            if (!ok) return (false, "signature does not match ABDM's keys");
            var exp = payload["exp"]?.GetValue<long>();
            if (exp is { } e && DateTimeOffset.FromUnixTimeSeconds(e) < DateTimeOffset.UtcNow.AddMinutes(-2)) return (false, "token expired");
            return (true, null);
        }
        catch (Exception ex) { _log.LogWarning(ex, "ABDM callback token check failed"); return (false, "token could not be checked: " + ex.Message); }
    }
}

public sealed class AbdmShareDto
{
    public long Id { get; set; }
    public DateTime TokenDate { get; set; }
    public int TokenNo { get; set; }
    public string? CounterCode { get; set; }
    public string? CounterName { get; set; }
    public string? AbhaNumber { get; set; }
    public string? AbhaAddress { get; set; }
    public string? Name { get; set; }
    public string? Gender { get; set; }
    public DateTime? DateOfBirth { get; set; }
    public int? YearOfBirth { get; set; }
    public string? Mobile { get; set; }
    public string? Address { get; set; }
    public string? District { get; set; }
    public string? State { get; set; }
    public string? Pin { get; set; }
    public string Status { get; set; } = "";
    public DateTime ReceivedAt { get; set; }
    public string? AckStatus { get; set; }
    public string? AckError { get; set; }
    public string? Uhid { get; set; }
    public string? PatientName { get; set; }
    /// <summary>A patient already registered with this ABHA number (when the share is not linked yet).</summary>
    public string? MatchUhid { get; set; }
    public string? MatchName { get; set; }
    public DateTime? HandledAt { get; set; }
    public string? HandledBy { get; set; }
}

public sealed class AbdmCounterDto { public int Id { get; set; } public string Code { get; set; } = ""; public string Name { get; set; } = ""; public bool IsActive { get; set; } public int SharesToday { get; set; } }
public sealed record AbdmCounterInput(int? Id, string? Code, string? Name, bool? IsActive);
public sealed record AbdmSimShare(string? Counter, string? Name, string? Gender, int? YearOfBirth, string? Mobile, string? AbhaAddress, string? AbhaNumber);
/// <summary>The phone test page (abha-share.html): what a patient would share from the ABHA app.</summary>
public sealed record AbdmTestShare(string? Counter, string? Name, string? Gender, int? YearOfBirth, string? Mobile, string? AbhaAddress);

/// <summary>Receives the gateway's callbacks at {BridgeUrl}/....</summary>
public sealed class AbdmBridge
{
    private readonly AbdmHie _hie; private readonly GatewaySignature _sig; private readonly Db _db; private readonly ILogger<AbdmBridge> _log; private readonly int _off;
    public AbdmBridge(AbdmHie hie, GatewaySignature sig, Db db, ILogger<AbdmBridge> log, IConfiguration cfg) { _hie = hie; _sig = sig; _db = db; _log = log; _off = cfg.GetValue("Hospital:UtcOffsetMinutes", 330); }
    private AbdmOptions O => _hie.Options;

    public async Task<IResult> HandleAsync(HttpContext ctx, string path)
    {
        string text;
        using (var r = new StreamReader(ctx.Request.Body, Encoding.UTF8)) text = await r.ReadToEndAsync();
        if (text.Length > 2_000_000) return Results.StatusCode(413);
        JsonNode? body = null;
        try { body = string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text); } catch (JsonException) { }
        var requestId = ctx.Request.Headers["REQUEST-ID"].FirstOrDefault() ?? ctx.Request.Headers["request-id"].FirstOrDefault() ?? "";
        var full = "/" + path.TrimStart('/');
        bool? verified = null;
        if (!O.IsSimulator && O.VerifyCallbacks)
        {
            var (ok, why) = await _sig.VerifyAsync(ctx.Request.Headers.Authorization.FirstOrDefault());
            verified = ok;
            if (!ok)
            {
                await _hie.LogAsync("IN", ctx.Request.Method, full, requestId, null, 401, false, false, body, "Refused: " + why);
                return Results.StatusCode(401);
            }
        }
        if (body is null)
        {
            await _hie.LogAsync("IN", ctx.Request.Method, full, requestId, null, 400, false, verified, null, "Not JSON");
            return Results.BadRequest();
        }
        var handled = full.EndsWith("/hip/patient/share", StringComparison.OrdinalIgnoreCase);
        await _hie.LogAsync("IN", ctx.Request.Method, full, requestId, body["response"]?["requestId"]?.ToString(), 202, true, verified, body,
            handled ? null : "Received; not handled yet (M2/M3 comes next)");
        if (handled)
        {
            var hipHeader = ctx.Request.Headers["X-HIP-ID"].FirstOrDefault();
            _ = Task.Run(async () =>
            {
                try { await ShareAsync(body, requestId, hipHeader); }
                catch (Exception ex) { _log.LogError(ex, "Scan and Share {RequestId} failed", requestId); }
            });
        }
        return Results.Accepted();
    }

    private static string? S(JsonNode? n) { try { var s = n?.ToString()?.Trim(); return string.IsNullOrEmpty(s) ? null : s; } catch { return null; } }
    private static string Digits(string? s) => new((s ?? "").Where(char.IsDigit).ToArray());

    /// <summary>
    /// Scan and Share: a patient scanned a counter's QR in their ABHA app and shared their profile.
    /// The HMIS gives a token number (the same one if the same ABHA scans again within Abdm:ShareRepeatMinutes),
    /// shows it on the desk's queue, and answers ABDM with on-share.
    /// </summary>
    public async Task<long> ShareAsync(JsonNode body, string requestId, string? hipHeader)
    {
        var meta = body["metaData"] ?? body["metadata"];
        var pt = body["profile"]?["patient"] ?? body["patient"];
        var hipId = S(meta?["hipId"]) ?? hipHeader ?? O.HipId;
        var counter = S(meta?["context"]);
        var abhaAddress = S(pt?["abhaAddress"]);
        var abhaNumber = Digits(S(pt?["abhaNumber"]));
        var name = S(pt?["name"]);
        var gender = S(pt?["gender"])?.ToUpperInvariant()[..1];
        int? Int(JsonNode? n) => int.TryParse(S(n), out var v) ? v : null;
        int? d = Int(pt?["dayOfBirth"]), m = Int(pt?["monthOfBirth"]), y = Int(pt?["yearOfBirth"]);
        DateTime? dob = y is { } yy && m is { } mm && d is { } dd && mm is >= 1 and <= 12 && dd >= 1 && dd <= DateTime.DaysInMonth(yy, mm) ? new DateTime(yy, mm, dd) : null;
        var addr = pt?["address"];
        var mobile = Digits(S(pt?["phoneNumber"]) ?? S(pt?["mobile"]));
        if (mobile.Length > 10) mobile = mobile[^10..];
        var local = DateTime.UtcNow.AddMinutes(_off);

        await using var c = await _db.OpenAsync();
        var fac = await c.ExecuteScalarAsync<int?>("SELECT TOP 1 FacilityId FROM abdm.Counter WHERE Code = @counter AND IsActive = 1", new { counter })
                  ?? await c.ExecuteScalarAsync<int>("SELECT TOP 1 FacilityId FROM core.Facility WHERE IsActive = 1 ORDER BY FacilityId");
        long id; int token;
        await using (var tx = (SqlTransaction)await c.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
        {
            var again = abhaAddress is null ? null : await c.QuerySingleOrDefaultAsync<IdToken>(
                @"SELECT TOP 1 ShareId, TokenNo FROM abdm.ProfileShare WHERE FacilityId = @fac AND AbhaAddress = @abhaAddress AND TokenDate = @day
                    AND ReceivedAt > DATEADD(minute, -@mins, sysutcdatetime()) AND Status <> 'DISMISSED' ORDER BY ReceivedAt DESC",
                new { fac, abhaAddress, day = local.Date, mins = O.ShareRepeatMinutes }, tx);
            if (again is not null) { id = again.ShareId; token = again.TokenNo; }
            else
            {
                token = await c.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(TokenNo), 0) + 1 FROM abdm.ProfileShare WITH (UPDLOCK, HOLDLOCK) WHERE FacilityId = @fac AND TokenDate = @day", new { fac, day = local.Date }, tx);
                var match = abhaNumber.Length == 14 ? await c.ExecuteScalarAsync<long?>("SELECT TOP 1 PatientId FROM pat.Patient WHERE AbhaNumber = @abhaNumber", new { abhaNumber }, tx) : null;
                id = await c.ExecuteScalarAsync<long>(@"INSERT abdm.ProfileShare (FacilityId, RequestId, HipId, CounterCode, TokenDate, TokenNo, AbhaNumber, AbhaAddress, Name, Gender, DateOfBirth, YearOfBirth,
                        Mobile, Address, District, State, Pin, PatientId)
                    OUTPUT INSERTED.ShareId
                    VALUES (@fac, @requestId, @hipId, @counter, @day, @token, @abhaNumber, @abhaAddress, @name, @gender, @dob, @y, @mobile, @address, @district, @state, @pin, @match)",
                    new { fac, requestId, hipId, counter, day = local.Date, token, abhaNumber = abhaNumber.Length == 14 ? abhaNumber : null, abhaAddress, name, gender, dob, y,
                          mobile = mobile.Length == 10 ? mobile : null, address = Trim(S(addr?["line"]) ?? S(addr?["address"]), 400), district = Trim(S(addr?["district"]), 80),
                          state = Trim(S(addr?["state"]), 80), pin = Digits(S(addr?["pincode"]) ?? S(addr?["pinCode"])) is { Length: 6 } pin ? pin : null, match }, tx);
            }
            await tx.CommitAsync();
        }

        // answer ABDM: the token number for this patient at this counter
        var ack = new JsonObject
        {
            ["acknowledgement"] = new JsonObject
            {
                ["abhaAddress"] = abhaAddress,
                ["status"] = "SUCCESS",
                ["profile"] = new JsonObject { ["context"] = counter, ["tokenNumber"] = token.ToString(CultureInfo.InvariantCulture), ["expiry"] = O.ShareTokenSeconds.ToString(CultureInfo.InvariantCulture) },
            },
            ["response"] = new JsonObject { ["requestId"] = requestId },
        };
        var (sent, _, err) = await _hie.SendAsync(HttpMethod.Post, O.GatewayBaseUrl.TrimEnd('/') + O.OnSharePath, ack, hipId, requestId);
        await c.ExecuteAsync("UPDATE abdm.ProfileShare SET AckStatus = @st, AckError = @err WHERE ShareId = @id",
            new { id, st = O.IsSimulator ? "SIMULATED" : sent ? "SENT" : "FAILED", err });
        return id;
    }
    private sealed class IdToken { public long ShareId { get; set; } public int TokenNo { get; set; } }
    private static string? Trim(string? s, int max) => s is null ? null : s.Length > max ? s[..max] : s;
}

/// <summary>The desk's queue of shared profiles, the counters, and the ABDM set-up screen.</summary>
public sealed class AbdmShareService
{
    private readonly Db _db; private readonly AbdmHie _hie; private readonly AbdmBridge _bridge; private readonly int _off;
    public AbdmShareService(Db db, AbdmHie hie, AbdmBridge bridge, IConfiguration cfg) { _db = db; _hie = hie; _bridge = bridge; _off = cfg.GetValue("Hospital:UtcOffsetMinutes", 330); }
    private AbdmOptions O => _hie.Options;
    private DateTime Today => DateTime.UtcNow.AddMinutes(_off).Date;
    private sealed class PatRow { public long PatientId { get; set; } public string? AbhaNumber { get; set; } }

    private const string ShareSql = @"SELECT s.ShareId AS Id, s.TokenDate, s.TokenNo, s.CounterCode, k.Name AS CounterName, s.AbhaNumber, s.AbhaAddress, s.Name, s.Gender, s.DateOfBirth,
            CAST(s.YearOfBirth AS int) AS YearOfBirth, s.Mobile, s.Address, s.District, s.State, s.Pin, s.Status, s.ReceivedAt, s.AckStatus, s.AckError,
            p.Uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS PatientName, s.HandledAt, s.HandledBy,
            m.Uhid AS MatchUhid, CONCAT_WS(' ', m.FirstName, m.MiddleName, m.LastName) AS MatchName
          FROM abdm.ProfileShare s
          LEFT JOIN abdm.Counter k ON k.FacilityId = s.FacilityId AND k.Code = s.CounterCode
          LEFT JOIN pat.Patient p ON p.PatientId = s.PatientId
          OUTER APPLY (SELECT TOP 1 x.Uhid, x.FirstName, x.MiddleName, x.LastName FROM pat.Patient x WHERE s.PatientId IS NULL AND x.AbhaNumber = s.AbhaNumber) m";

    public async Task<IEnumerable<AbdmShareDto>> SharesAsync(int facilityId, DateOnly? date)
    {
        await using var c = await _db.OpenAsync();
        var day = date?.ToDateTime(TimeOnly.MinValue) ?? Today;
        return await c.QueryAsync<AbdmShareDto>(ShareSql + " WHERE s.FacilityId = @facilityId AND s.TokenDate = @day ORDER BY s.TokenNo DESC", new { facilityId, day });
    }

    public async Task<AbdmShareDto> ShareAsync(int facilityId, long id)
    {
        await using var c = await _db.OpenAsync();
        return await c.QuerySingleOrDefaultAsync<AbdmShareDto>(ShareSql + " WHERE s.FacilityId = @facilityId AND s.ShareId = @id", new { facilityId, id })
            ?? throw new AbdmError("Not found", 404);
    }

    /// <summary>The patient registered (or found) for a shared profile. Their ABHA counts as verified: the patient authenticated it in the ABHA app.</summary>
    public async Task<AbdmShareDto> LinkAsync(int facilityId, long id, string? uhid, string user)
    {
        await using var c = await _db.OpenAsync();
        var s = await ShareAsync(facilityId, id);
        var p = await c.QuerySingleOrDefaultAsync<PatRow>("SELECT PatientId, AbhaNumber FROM pat.Patient WHERE Uhid = @uhid", new { uhid })
                ?? throw new AbdmError("Patient not found", 404, "uhid");
        await c.ExecuteAsync("UPDATE abdm.ProfileShare SET PatientId = @pid, Status = 'REGISTERED', HandledAt = sysutcdatetime(), HandledBy = @user WHERE ShareId = @id AND Status IN ('WAITING', 'REGISTERED')",
            new { id, pid = p.PatientId, user });
        if (s.AbhaNumber is not null && p.AbhaNumber == s.AbhaNumber)
            await c.ExecuteAsync(@"UPDATE pat.Patient SET AbhaVerifiedAt = ISNULL(AbhaVerifiedAt, sysutcdatetime()), AbhaVerifiedBy = ISNULL(AbhaVerifiedBy, @user),
                    AbhaAddress = ISNULL(AbhaAddress, @addr) WHERE PatientId = @pid", new { pid = p.PatientId, user, addr = s.AbhaAddress });
        return await ShareAsync(facilityId, id);
    }

    public async Task<AbdmShareDto> SetStatusAsync(int facilityId, long id, string status, string user)
    {
        if (status is not ("DONE" or "DISMISSED" or "WAITING")) throw new AbdmError("Unknown status", 400);
        await using var c = await _db.OpenAsync();
        await ShareAsync(facilityId, id);
        await c.ExecuteAsync("UPDATE abdm.ProfileShare SET Status = @status, HandledAt = sysutcdatetime(), HandledBy = @user WHERE ShareId = @id", new { id, status, user });
        return await ShareAsync(facilityId, id);
    }

    // ---------------- counters ----------------
    public async Task<IEnumerable<AbdmCounterDto>> CountersAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<AbdmCounterDto>(@"SELECT k.CounterId AS Id, k.Code, k.Name, k.IsActive,
                (SELECT COUNT(*) FROM abdm.ProfileShare s WHERE s.FacilityId = k.FacilityId AND s.CounterCode = k.Code AND s.TokenDate = @day) AS SharesToday
              FROM abdm.Counter k WHERE k.FacilityId = @facilityId ORDER BY k.IsActive DESC, k.Code", new { facilityId, day = Today });
    }

    private static readonly Regex CodeRx = new("^[A-Za-z0-9_-]{2,20}$");
    public async Task<IEnumerable<AbdmCounterDto>> SaveCounterAsync(int facilityId, AbdmCounterInput r, string user)
    {
        var code = (r.Code ?? "").Trim().ToUpperInvariant(); var name = (r.Name ?? "").Trim();
        if (!CodeRx.IsMatch(code)) throw new AbdmError("Code: 2 to 20 letters, digits, - or _", 400, "code");
        if (name.Length is < 2 or > 80) throw new AbdmError("Name the counter, e.g. OPD registration 1", 400, "name");
        await using var c = await _db.OpenAsync();
        try
        {
            if (r.Id is { } id)
            {
                var n = await c.ExecuteAsync("UPDATE abdm.Counter SET Code = @code, Name = @name, IsActive = @on WHERE CounterId = @id AND FacilityId = @facilityId",
                    new { id, facilityId, code, name, on = r.IsActive ?? true });
                if (n == 0) throw new AbdmError("Counter not found", 404);
            }
            else await c.ExecuteAsync("INSERT abdm.Counter (FacilityId, Code, Name, IsActive, CreatedBy) VALUES (@facilityId, @code, @name, @on, @user)",
                new { facilityId, code, name, on = r.IsActive ?? true, user });
        }
        catch (SqlException x) when (x.Number is 2601 or 2627) { throw new AbdmError($"Code {code} is already used", 409, "code"); }
        return await CountersAsync(facilityId);
    }

    // ---------------- set-up ----------------
    public async Task<object> SetupAsync()
    {
        await using var c = await _db.OpenAsync();
        var lastIn = await c.ExecuteScalarAsync<DateTime?>("SELECT MAX(At) FROM abdm.Message WHERE Direction = 'IN' AND Mode <> 'Simulator' AND (Error IS NULL OR Error NOT LIKE 'Test%')");
        var lastOk = await c.ExecuteScalarAsync<DateTime?>("SELECT MAX(At) FROM abdm.Message WHERE Direction = 'OUT' AND Ok = 1 AND HttpStatus BETWEEN 200 AND 299");
        string? Mask(string? s) => string.IsNullOrEmpty(s) ? null : s.Length <= 6 ? "***" : s[..4] + new string('*', Math.Min(8, s.Length - 6)) + s[^2..];
        return new
        {
            mode = _hie.ModeName, simulator = O.IsSimulator, clientId = Mask(O.ClientId), hasSecret = !string.IsNullOrWhiteSpace(O.ClientSecret),
            hipId = O.HipId, hipName = O.HipName, bridgeUrl = O.BridgeUrl, cmId = O.CmId, gatewayBaseUrl = O.GatewayBaseUrl, sessionUrl = O.SessionUrl, certsUrl = O.CertsUrl,
            bridgeRegisterUrl = O.BridgeRegisterUrl, hipRegisterUrl = O.HipRegisterUrl, verifyCallbacks = O.VerifyCallbacks, lastInbound = lastIn, lastAccepted = lastOk,
        };
    }

    public async Task<object> TestSessionAsync()
    {
        if (O.IsSimulator) return new { ok = true, message = "Simulator: no ABDM keys are used. Set Abdm:Mode to Sandbox with the sandbox client ID and secret to test the real gateway." };
        var (_, until) = await _hie.SessionAsync(fresh: true);
        return new { ok = true, message = "ABDM accepted the hospital's keys. Session valid until " + until.ToString("HH:mm") + " UTC." };
    }

    /// <summary>Registers the bridge URL for the client ID (PATCH { url }).</summary>
    public async Task<object> RegisterBridgeAsync()
    {
        if (string.IsNullOrWhiteSpace(O.BridgeUrl) || !O.BridgeUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            throw new AbdmError("Set Abdm:BridgeUrl on the server first: the public https:// address of the HMIS ending in /abdm-bridge.", 400);
        var (ok, status, err) = await _hie.SendAsync(HttpMethod.Patch, O.BridgeRegisterUrl, new JsonObject { ["url"] = O.BridgeUrl.TrimEnd('/') });
        if (!ok) throw new AbdmError("ABDM did not take the bridge URL: " + err, status ?? 502);
        return new { ok = true, message = O.IsSimulator ? "Simulator: logged, not sent." : "Bridge URL registered with ABDM: " + O.BridgeUrl };
    }

    /// <summary>Attaches the hospital (HFR ID) to the bridge as a HIP.</summary>
    public async Task<object> RegisterHipAsync()
    {
        if (string.IsNullOrWhiteSpace(O.HipId)) throw new AbdmError("Set Abdm:HipId (the hospital's HFR ID) on the server first.", 400);
        var body = new JsonObject
        {
            ["id"] = O.HipId, ["name"] = O.HipName ?? O.HipId, ["type"] = "HIP", ["active"] = true, ["alias"] = new JsonArray(JsonValue.Create(O.HipName ?? O.HipId)),
        };
        var (ok, status, err) = await _hie.SendAsync(HttpMethod.Post, O.HipRegisterUrl, body, O.HipId);
        if (!ok) throw new AbdmError("ABDM did not take the facility: " + err, status ?? 502);
        return new { ok = true, message = O.IsSimulator ? "Simulator: logged, not sent." : $"{O.HipId} attached to the bridge as a HIP." };
    }

    public async Task<IEnumerable<object>> MessagesAsync(string? dir, string? q, int take)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(@"SELECT TOP (@take) MessageId AS id, At AS at, RTRIM(Direction) AS direction, Mode AS mode, Method AS method, Path AS path, RequestId AS requestId,
                ResponseTo AS responseTo, HttpStatus AS httpStatus, Ok AS ok, Verified AS verified, Body AS body, Error AS error
              FROM abdm.Message WHERE (@dir IS NULL OR Direction = @dir) AND (@q IS NULL OR Path LIKE @like OR RequestId = @q OR ResponseTo = @q)
              ORDER BY MessageId DESC", new { take = Math.Clamp(take, 1, 500), dir = dir is "IN" or "OUT" ? dir : null, q = string.IsNullOrWhiteSpace(q) ? null : q.Trim(), like = "%" + (q ?? "").Trim() + "%" });
    }

    // Phone test page: at most this many shares a minute from everyone together, so the open page cannot flood the queue.
    private static readonly object TestGate = new();
    private static readonly Queue<DateTime> TestTimes = new();

    /// <summary>Whether the phone test page works (only in Simulator mode: never with real ABDM keys), with the hospital and counters for it.</summary>
    public async Task<object> TestShareInfoAsync()
    {
        if (!O.IsSimulator) return new { enabled = false };
        await using var c = await _db.OpenAsync();
        var hospital = await c.ExecuteScalarAsync<string?>("SELECT TOP 1 Name FROM core.Facility WHERE IsActive = 1 ORDER BY FacilityId");
        var counters = await c.QueryAsync<AbdmCounterDto>("SELECT Code, Name FROM abdm.Counter WHERE IsActive = 1 ORDER BY Code");
        return new { enabled = true, hospital = string.IsNullOrWhiteSpace(O.HipName) ? hospital : O.HipName, counters };
    }

    /// <summary>
    /// The phone test page: a patient's ABHA profile arrives as if from the ABHA app, and the token comes back. Simulator mode only
    /// (the demo); with Sandbox or Production keys the real ABHA app and ABDM do this, and the page is switched off.
    /// </summary>
    public async Task<object> TestShareAsync(AbdmTestShare r)
    {
        if (!O.IsSimulator) throw new AbdmError("The phone test is switched off: this server talks to ABDM. Use the ABHA app.", 404);
        var name = (r.Name ?? "").Trim();
        if (name.Length is < 2 or > 80) throw new AbdmError("Enter the name as on ABHA", 400, "name");
        var gender = (r.Gender ?? "").Trim().ToUpperInvariant();
        if (gender is not ("M" or "F" or "O")) throw new AbdmError("Choose the gender", 400, "gender");
        var year = r.YearOfBirth ?? 0;
        if (year < 1900 || year > DateTime.UtcNow.Year) throw new AbdmError("Enter the year of birth", 400, "yearOfBirth");
        var mobile = new string((r.Mobile ?? "").Where(char.IsDigit).ToArray());
        if (mobile.Length != 10) throw new AbdmError("Enter the 10-digit mobile number", 400, "mobile");
        var addr = string.IsNullOrWhiteSpace(r.AbhaAddress) ? null : r.AbhaAddress.Trim().ToLowerInvariant();
        if (addr is not null && (addr.Length > 60 || !System.Text.RegularExpressions.Regex.IsMatch(addr, @"^[a-z0-9._]+(@[a-z]+)?$"))) throw new AbdmError("An ABHA address looks like name.1990@sbx", 400, "abhaAddress");
        lock (TestGate)
        {
            var now = DateTime.UtcNow;
            while (TestTimes.Count > 0 && TestTimes.Peek() < now.AddMinutes(-1)) TestTimes.Dequeue();
            if (TestTimes.Count >= 30) throw new AbdmError("Too many shares this minute. Try again in a minute.", 429);
            TestTimes.Enqueue(now);
        }
        await using var c = await _db.OpenAsync();
        var counter = string.IsNullOrWhiteSpace(r.Counter) ? null
            : await c.ExecuteScalarAsync<string?>("SELECT TOP 1 Code FROM abdm.Counter WHERE Code = @code AND IsActive = 1", new { code = r.Counter.Trim() });
        var body = new JsonObject
        {
            ["intent"] = "PROFILE_SHARE",
            ["metaData"] = new JsonObject { ["hipId"] = O.HipId ?? "SIMULATOR-HIP", ["context"] = counter, ["hprId"] = "", ["latitude"] = "", ["longitude"] = "" },
            ["profile"] = new JsonObject
            {
                ["patient"] = new JsonObject
                {
                    ["abhaAddress"] = addr ?? $"{name.ToLowerInvariant().Replace(' ', '.')}.{year}@{O.AddressSuffix}", ["name"] = name, ["gender"] = gender,
                    ["yearOfBirth"] = year.ToString(CultureInfo.InvariantCulture), ["phoneNumber"] = mobile,
                },
            },
        };
        var reqId = Guid.NewGuid().ToString();
        await _hie.LogAsync("IN", "POST", "/api/v3/hip/patient/share (phone test page)", reqId, null, 202, true, null, body, "Test, not from ABDM");
        var id = await _bridge.ShareAsync(body, reqId, null);
        var s = await c.QuerySingleAsync<(int TokenNo, string? CounterName)>(
            "SELECT s.TokenNo, k.Name AS CounterName FROM abdm.ProfileShare s LEFT JOIN abdm.Counter k ON k.FacilityId = s.FacilityId AND k.Code = s.CounterCode WHERE s.ShareId = @id", new { id });
        return new { token = s.TokenNo, counter = s.CounterName, name, minutes = Math.Max(1, O.ShareTokenSeconds / 60) };
    }

    /// <summary>Simulator and sandbox testing: plays a Scan and Share as if ABDM had sent it.</summary>
    public async Task<AbdmShareDto> SimulateShareAsync(int facilityId, AbdmSimShare r)
    {
        if (string.Equals(O.Mode, "Production", StringComparison.OrdinalIgnoreCase)) throw new AbdmError("Not in production.", 403);
        var name = string.IsNullOrWhiteSpace(r.Name) ? "Test Patient" : r.Name.Trim();
        var addr = string.IsNullOrWhiteSpace(r.AbhaAddress) ? name.ToLowerInvariant().Replace(' ', '.') + "@" + O.AddressSuffix : r.AbhaAddress.Trim();
        var body = new JsonObject
        {
            ["intent"] = "PROFILE_SHARE",
            ["metaData"] = new JsonObject { ["hipId"] = O.HipId ?? "SIMULATOR-HIP", ["context"] = r.Counter, ["hprId"] = "", ["latitude"] = "", ["longitude"] = "" },
            ["profile"] = new JsonObject
            {
                ["patient"] = new JsonObject
                {
                    ["abhaNumber"] = r.AbhaNumber, ["abhaAddress"] = addr, ["name"] = name, ["gender"] = (r.Gender ?? "M")[..1].ToUpperInvariant(),
                    ["dayOfBirth"] = "15", ["monthOfBirth"] = "6", ["yearOfBirth"] = (r.YearOfBirth ?? 1980).ToString(CultureInfo.InvariantCulture),
                    ["address"] = new JsonObject { ["line"] = "12, Malviya Nagar", ["district"] = "Jaipur", ["state"] = "Rajasthan", ["pincode"] = "302017" },
                    ["phoneNumber"] = string.IsNullOrWhiteSpace(r.Mobile) ? "9829012345" : r.Mobile,
                },
            },
        };
        var reqId = Guid.NewGuid().ToString();
        await _hie.LogAsync("IN", "POST", "/api/v3/hip/patient/share (played from the set-up screen)", reqId, null, 202, true, null, body, "Test, not from ABDM");
        var id = await _bridge.ShareAsync(body, reqId, null);
        return await ShareAsync(facilityId, id);
    }
}
