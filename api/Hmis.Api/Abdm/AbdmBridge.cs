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
    public string? FirstName { get; set; }
    public string? MiddleName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? Locality { get; set; }
    /// <summary>The private link's key (the patient's details form), and what the patient filled in (JSON).</summary>
    public string? DetailsKey { get; set; }
    public string? Details { get; set; }
    public DateTime? DetailsAt { get; set; }
    public DateTime? DetailsSentAt { get; set; }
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

/// <summary>What the patient adds on their phone after Scan and Share (stored as JSON on the share).</summary>
public sealed class AbdmPatientDetails
{
    public string? FatherName { get; set; }
    public string? MotherName { get; set; }
    public string? SpouseName { get; set; }
    public string? MaritalStatus { get; set; }
    public string? BloodGroup { get; set; }
    public string? Email { get; set; }
    public string? AltPhone { get; set; }
    public string? PreferredLanguage { get; set; }
    public string? Occupation { get; set; }
    public string? Education { get; set; }
    public string? Religion { get; set; }
    public string? Line1 { get; set; }
    public string? Locality { get; set; }
    public string? City { get; set; }
    public string? District { get; set; }
    public string? StateCode { get; set; }
    public string? Pin { get; set; }
    public string? EmergencyName { get; set; }
    public string? EmergencyRelation { get; set; }
    public string? EmergencyPhone { get; set; }
    public bool? NoAllergies { get; set; }
    public string? Allergies { get; set; }
    public List<string>? Conditions { get; set; }
    public string? OtherConditions { get; set; }
    public string? Medicines { get; set; }
    public string? VisitReason { get; set; }
    public int? DepartmentId { get; set; }
    public string? Department { get; set; }
    public string? PayerType { get; set; }
    public string? PayerName { get; set; }
    public string? PolicyNumber { get; set; }
    public string? MemberId { get; set; }
    public string? EmployeeCode { get; set; }
    public string? ReferralSource { get; set; }
    public bool? WhatsappOk { get; set; }
    public bool? Consent { get; set; }
}

public sealed class AbdmCounterDto { public int Id { get; set; } public string Code { get; set; } = ""; public string Name { get; set; } = ""; public bool IsActive { get; set; } public int SharesToday { get; set; } }
public sealed record AbdmCounterInput(int? Id, string? Code, string? Name, bool? IsActive);
public sealed record AbdmSimShare(string? Counter, string? Name, string? Gender, int? YearOfBirth, string? Mobile, string? AbhaAddress, string? AbhaNumber);
/// <summary>The phone test page (abha-share.html): what a patient would share from the ABHA app.</summary>
public sealed record AbdmTestShare(string? Counter, string? Name, string? Gender, int? YearOfBirth, string? Mobile, string? AbhaAddress,
    DateOnly? DateOfBirth = null, string? Email = null, string? AbhaNumber = null, string? Address = null, string? District = null, string? State = null, string? Pin = null);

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
    /// <param name="played">A share played from the set-up screen: ABDM never sent it, so no on-share answer goes to ABDM.</param>
    public async Task<long> ShareAsync(JsonNode body, string requestId, string? hipHeader, bool played = false)
    {
        var meta = body["metaData"] ?? body["metadata"];
        var pt = body["profile"]?["patient"] ?? body["patient"];
        var hipId = S(meta?["hipId"]) ?? hipHeader ?? O.HipId;
        var counter = S(meta?["context"]);
        var abhaAddress = S(pt?["abhaAddress"]);
        var abhaNumber = Digits(S(pt?["abhaNumber"]));
        var first = S(pt?["firstName"]); var middle = S(pt?["middleName"]); var last = S(pt?["lastName"]);
        var name = S(pt?["name"]) ?? (string.Join(' ', new[] { first, middle, last }.Where(x => x is not null)) is { Length: > 0 } nm ? nm : null);
        var email = S(pt?["email"]) is { } em && em.Contains('@') && em.Length <= 120 ? em.ToLowerInvariant() : null;
        var gender = S(pt?["gender"])?.ToUpperInvariant()[..1];
        int? Int(JsonNode? n) => int.TryParse(S(n), out var v) ? v : null;
        int? d = Int(pt?["dayOfBirth"]), m = Int(pt?["monthOfBirth"]), y = Int(pt?["yearOfBirth"]);
        DateTime? dob = y is { } yy && m is { } mm && d is { } dd && mm is >= 1 and <= 12 && dd >= 1 && dd <= DateTime.DaysInMonth(yy, mm) ? new DateTime(yy, mm, dd) : null;
        var addr = pt?["address"];
        var locality = Trim(S(addr?["subDistrict"]) ?? S(addr?["town"]) ?? S(addr?["village"]) ?? S(addr?["locality"]), 100);
        var mobile = Digits(S(pt?["phoneNumber"]) ?? S(pt?["mobile"]));
        if (mobile.Length > 10) mobile = mobile[^10..];
        var local = DateTime.UtcNow.AddMinutes(_off);

        await using var c = await _db.OpenAsync();
        var fac = await c.ExecuteScalarAsync<int?>("SELECT TOP 1 FacilityId FROM abdm.Counter WHERE Code = @counter AND IsActive = 1", new { counter })
                  ?? await c.ExecuteScalarAsync<int>("SELECT TOP 1 FacilityId FROM core.Facility WHERE IsActive = 1 ORDER BY FacilityId");
        long id; int token; var isNew = false;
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
                        Mobile, Address, District, State, Pin, PatientId, FirstName, MiddleName, LastName, Email, Locality, DetailsKey)
                    OUTPUT INSERTED.ShareId
                    VALUES (@fac, @requestId, @hipId, @counter, @day, @token, @abhaNumber, @abhaAddress, @name, @gender, @dob, @y, @mobile, @address, @district, @state, @pin, @match,
                            @first, @middle, @last, @email, @locality, @key)",
                    new { fac, requestId, hipId, counter, day = local.Date, token, abhaNumber = abhaNumber.Length == 14 ? abhaNumber : null, abhaAddress, name, gender, dob, y,
                          first = Trim(first, 60), middle = Trim(middle, 60), last = Trim(last, 60), email, locality, key = NewKey(),
                          mobile = mobile.Length == 10 ? mobile : null, address = Trim(S(addr?["line"]) ?? S(addr?["address"]), 400), district = Trim(S(addr?["district"]), 80),
                          state = Trim(S(addr?["state"]), 80), pin = Digits(S(addr?["pincode"]) ?? S(addr?["pinCode"])) is { Length: 6 } pin ? pin : null, match }, tx);
                isNew = true;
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
        bool sent = false; string? err = null;
        if (played) await _hie.LogAsync("OUT", "POST", O.OnSharePath + " (not sent: the share was played from the set-up screen)", Guid.NewGuid().ToString(), requestId, null, true, null, ack, "Test, not sent to ABDM");
        else (sent, _, err) = await _hie.SendAsync(HttpMethod.Post, O.GatewayBaseUrl.TrimEnd('/') + O.OnSharePath, ack, hipId, requestId);
        await c.ExecuteAsync("UPDATE abdm.ProfileShare SET AckStatus = @st, AckError = @err WHERE ShareId = @id",
            new { id, st = O.IsSimulator || played ? "SIMULATED" : sent ? "SENT" : "FAILED", err });
        // the link to the patient's details form, by SMS (and WhatsApp when switched on)
        if (isNew)
            try { await SendDetailsLinkAsync(c, O, id, null, "abdm"); }
            catch (Exception ex) { _log.LogWarning(ex, "Scan and Share {Id}: details link not sent", id); }
        return id;
    }

    internal static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    /// <summary>The web address of the patient's details form, or null when the hospital's public address is not known.</summary>
    internal static string? DetailsLink(AbdmOptions o, string? key, string? fallbackBase)
    {
        if (string.IsNullOrEmpty(key)) return null;
        string? site = o.PublicSiteUrl;
        if (string.IsNullOrWhiteSpace(site) && Uri.TryCreate(o.BridgeUrl, UriKind.Absolute, out var u)) site = u.GetLeftPart(UriPartial.Authority);
        if (string.IsNullOrWhiteSpace(site)) site = fallbackBase;
        return string.IsNullOrWhiteSpace(site) ? null : site.TrimEnd('/') + "/abha-details.html?k=" + Uri.EscapeDataString(key);
    }

    /// <summary>Queues the details link to the patient's mobile (templates ABHA_DETAILS_SMS / _WA). Returns how many messages were queued.</summary>
    internal static async Task<int> SendDetailsLinkAsync(SqlConnection c, AbdmOptions o, long id, string? fallbackBase, string by)
    {
        var s = await c.QuerySingleOrDefaultAsync<(string? Mobile, string? Name, string? FirstName, int TokenNo, string? DetailsKey, int FacilityId)>(
            "SELECT Mobile, Name, FirstName, TokenNo, DetailsKey, FacilityId FROM abdm.ProfileShare WHERE ShareId = @id", new { id });
        var to = Hmis.Api.Framework.MessageService.Phone(s.Mobile, "+91");
        var link = DetailsLink(o, s.DetailsKey, fallbackBase);
        if (to is null || link is null) return 0;
        var hospital = string.IsNullOrWhiteSpace(o.HipName) ? await c.ExecuteScalarAsync<string?>("SELECT Name FROM core.Facility WHERE FacilityId = @f", new { f = s.FacilityId }) ?? "the hospital" : o.HipName;
        var fields = new Dictionary<string, string>
        {
            ["name"] = s.FirstName ?? (s.Name ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "", ["hospital"] = hospital,
            ["token"] = s.TokenNo.ToString(CultureInfo.InvariantCulture), ["link"] = link,
        };
        var tpls = await c.QueryAsync<Hmis.Api.Framework.MessageTemplateDto>(@"SELECT TemplateId AS Id, Code, Name, Channel, EventCode, Subject, Body, DltTemplateId, WaTemplate, WaLanguage, IsActive AS Active
              FROM fx.MessageTemplate WHERE Code IN ('ABHA_DETAILS_SMS', 'ABHA_DETAILS_WA') AND IsActive = 1");
        var n = 0;
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        foreach (var t in tpls)
            if (await Hmis.Api.Framework.MessageService.EnqueueAsync(c, tx, null, t, to, null, fields, $"abhadetails:{id}:{t.Channel}:{DateTime.UtcNow:yyyyMMddHHmm}", null, null, by)) n++;
        if (n > 0) await c.ExecuteAsync("UPDATE abdm.ProfileShare SET DetailsSentAt = SYSUTCDATETIME() WHERE ShareId = @id", new { id }, tx);
        await tx.CommitAsync();
        return n;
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
            CAST(s.YearOfBirth AS int) AS YearOfBirth, s.Mobile, s.Address, s.District, s.State, s.Pin,
            s.FirstName, s.MiddleName, s.LastName, s.Email, s.Locality, s.DetailsKey, s.Details, s.DetailsAt, s.DetailsSentAt, s.Status, s.ReceivedAt, s.AckStatus, s.AckError,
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
        if (s.Details is not null && JsonSerializer.Deserialize<AbdmPatientDetails>(s.Details, new JsonSerializerOptions(JsonSerializerDefaults.Web)) is { } det)
            await ClinicalAsync(c, p.PatientId, det, user);
        return await ShareAsync(facilityId, id);
    }

    // ---------------- the patient's details form (no sign-in: the private link's key is the permission) ----------------
    /// <summary>Long-term illnesses the form offers; the patient ticks the ones they have.</summary>
    internal static readonly (string Code, string Name)[] Conditions =
    {
        ("DIABETES", "Diabetes"), ("HYPERTENSION", "High blood pressure"), ("HEART", "Heart disease"), ("ASTHMA", "Asthma / COPD"), ("THYROID", "Thyroid disorder"),
        ("KIDNEY", "Kidney disease"), ("LIVER", "Liver disease"), ("STROKE", "Stroke / paralysis"), ("EPILEPSY", "Epilepsy / fits"), ("TB", "Tuberculosis"),
        ("CANCER", "Cancer"), ("BLEEDING", "Bleeding disorder"), ("PREGNANT", "Pregnant now"),
    };
    private static readonly string[] FormLists = { "MARITAL", "BLOOD", "RELATION", "LANGUAGE", "OCCUPATION", "EDUCATION", "RELIGION", "REF_SOURCE", "STATE" };
    private sealed class KeyRow { public long Id { get; set; } public int FacilityId { get; set; } public string Status { get; set; } = ""; public DateTime TokenDate { get; set; } public long? PatientId { get; set; } }

    private async Task<KeyRow> ByKey(Microsoft.Data.SqlClient.SqlConnection c, string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 40) throw new AbdmError("This link is not valid.", 404);
        var r = await c.QuerySingleOrDefaultAsync<KeyRow>("SELECT ShareId AS Id, FacilityId, Status, TokenDate, PatientId FROM abdm.ProfileShare WHERE DetailsKey = @key", new { key })
                ?? throw new AbdmError("This link is not valid.", 404);
        if (r.Status == "DISMISSED" || r.TokenDate < Today.AddDays(-2)) throw new AbdmError("This link has expired. Please give your details at the registration counter.", 410);
        return r;
    }

    public async Task<object> DetailsFormAsync(string? key)
    {
        await using var c = await _db.OpenAsync();
        var k = await ByKey(c, key);
        var s = await ShareAsync(k.FacilityId, k.Id);
        var lists = (await c.QueryAsync<(string TypeCode, string Code, string Name)>(
                "SELECT TypeCode, Code, Name FROM core.LookupValue WHERE TypeCode IN @FormLists AND IsActive = 1 ORDER BY TypeCode, SortOrder, Name", new { FormLists }))
            .GroupBy(x => x.TypeCode).ToDictionary(g => g.Key, g => g.Select(x => new { code = x.Code, name = x.Name }).ToList());
        var departments = await c.QueryAsync<(int Id, string Name)>(@"SELECT d.DepartmentId, d.Name FROM core.Department d
              WHERE d.FacilityId = @f AND d.IsActive = 1 AND d.Kind = 'CLINICAL'
                AND EXISTS (SELECT 1 FROM opd.Doctor x WHERE x.DepartmentId = d.DepartmentId AND x.IsActive = 1) ORDER BY d.Name", new { f = k.FacilityId });
        var payers = await c.QueryAsync<(string Code, string Name, string Kind, string? OrgLabel, bool AskPolicy, bool AskEmployeeCode, bool AskMemberId)>(
            "SELECT Code, Name, Kind, OrgLabel, AskPolicy, AskEmployeeCode, AskMemberId FROM core.PayerType WHERE IsActive = 1 AND Kind IN ('SELF', 'ORG', 'SCHEME') ORDER BY SortOrder, Name");
        var hospital = string.IsNullOrWhiteSpace(O.HipName) ? await c.ExecuteScalarAsync<string?>("SELECT Name FROM core.Facility WHERE FacilityId = @f", new { f = k.FacilityId }) : O.HipName;
        return new
        {
            hospital, token = s.TokenNo, counter = s.CounterName, name = s.Name, firstName = s.FirstName ?? (s.Name ?? "").Split(' ').FirstOrDefault(), gender = s.Gender,
            mobile = s.Mobile is { Length: 10 } m ? "******" + m[^4..] : null, registered = s.Uhid is not null, filledAt = s.DetailsAt,
            // what ABHA already gave, so the form starts from it
            details = s.Details is not null ? JsonNode.Parse(s.Details) : new JsonObject
            {
                ["email"] = s.Email, ["line1"] = s.Address, ["locality"] = s.Locality, ["city"] = s.District, ["district"] = s.District, ["pin"] = s.Pin,
                ["stateCode"] = lists.TryGetValue("STATE", out var st) ? st.FirstOrDefault(x => string.Equals(x.name, s.State, StringComparison.OrdinalIgnoreCase))?.code : null,
            },
            lists, conditions = Conditions.Select(x => new { code = x.Code, name = x.Name }),
            departments = departments.Select(x => new { id = x.Id, name = x.Name }),
            payers = payers.Select(x => new { code = x.Code, name = x.Name, kind = x.Kind, orgLabel = x.OrgLabel, askPolicy = x.AskPolicy, askEmployeeCode = x.AskEmployeeCode, askMemberId = x.AskMemberId }),
        };
    }

    private static readonly object KeyGate = new();
    private static readonly Dictionary<string, Queue<DateTime>> KeyTimes = new();

    public async Task<object> SaveDetailsAsync(string? key, AbdmPatientDetails b)
    {
        lock (KeyGate)
        {
            var now = DateTime.UtcNow; var k0 = key ?? "";
            if (!KeyTimes.TryGetValue(k0, out var q)) KeyTimes[k0] = q = new();
            while (q.Count > 0 && q.Peek() < now.AddMinutes(-10)) q.Dequeue();
            if (q.Count >= 20) throw new AbdmError("Too many tries. Please wait a few minutes.", 429);
            q.Enqueue(now);
            if (KeyTimes.Count > 5000) KeyTimes.Clear();
        }
        await using var c = await _db.OpenAsync();
        var k = await ByKey(c, key);
        var lists = (await c.QueryAsync<(string TypeCode, string Code)>("SELECT TypeCode, Code FROM core.LookupValue WHERE TypeCode IN @FormLists AND IsActive = 1", new { FormLists }))
            .GroupBy(x => x.TypeCode).ToDictionary(g => g.Key, g => g.Select(x => x.Code).ToHashSet(StringComparer.OrdinalIgnoreCase));
        static string? T(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
        string? Code(string list, string? v, string field)
        {
            var t = T(v, 20)?.ToUpperInvariant(); if (t is null) return null;
            if (!lists.TryGetValue(list, out var set) || !set.Contains(t)) throw new AbdmError("Choose from the list", 400, field);
            return t;
        }
        string? Phone(string? v, string field)
        {
            var d = new string((v ?? "").Where(char.IsDigit).ToArray()); if (d.Length == 0) return null;
            if (d.Length == 12 && d.StartsWith("91")) d = d[2..];
            if (d.Length != 10 || d[0] < '6') throw new AbdmError("Enter a 10-digit mobile number", 400, field);
            return d;
        }
        if (b.Consent != true) throw new AbdmError("Please confirm the details are correct", 400, "consent");
        var d = new AbdmPatientDetails
        {
            FatherName = T(b.FatherName, 100), MotherName = T(b.MotherName, 100), SpouseName = T(b.SpouseName, 100),
            MaritalStatus = Code("MARITAL", b.MaritalStatus, "maritalStatus"), BloodGroup = Code("BLOOD", b.BloodGroup, "bloodGroup"),
            AltPhone = Phone(b.AltPhone, "altPhone"), PreferredLanguage = Code("LANGUAGE", b.PreferredLanguage, "preferredLanguage"),
            Occupation = Code("OCCUPATION", b.Occupation, "occupation"), Education = Code("EDUCATION", b.Education, "education"), Religion = Code("RELIGION", b.Religion, "religion"),
            Line1 = T(b.Line1, 150), Locality = T(b.Locality, 80), City = T(b.City, 80), District = T(b.District, 80), StateCode = Code("STATE", b.StateCode, "stateCode"),
            EmergencyName = T(b.EmergencyName, 100), EmergencyRelation = Code("RELATION", b.EmergencyRelation, "emergencyRelation"), EmergencyPhone = Phone(b.EmergencyPhone, "emergencyPhone"),
            NoAllergies = b.NoAllergies == true ? true : null, Allergies = b.NoAllergies == true ? null : T(b.Allergies, 300),
            OtherConditions = T(b.OtherConditions, 200), Medicines = T(b.Medicines, 300), VisitReason = T(b.VisitReason, 300),
            PayerName = T(b.PayerName, 100), PolicyNumber = T(b.PolicyNumber, 40), MemberId = T(b.MemberId, 40), EmployeeCode = T(b.EmployeeCode, 30),
            ReferralSource = Code("REF_SOURCE", b.ReferralSource, "referralSource"), WhatsappOk = b.WhatsappOk, Consent = true,
        };
        var email = T(b.Email, 120)?.ToLowerInvariant();
        if (email is not null && !Regex.IsMatch(email, @"^[^@\s]+@[^@\s]+\.[^@\s]+$")) throw new AbdmError("Enter a valid e-mail address", 400, "email");
        d.Email = email;
        var pin = new string((b.Pin ?? "").Where(char.IsDigit).ToArray());
        if (pin.Length != 6 || pin[0] == '0') throw new AbdmError("Enter the 6-digit PIN code", 400, "pin");
        d.Pin = pin;
        if (d.Line1 is null) throw new AbdmError("Enter the house and street", 400, "line1");
        if (d.City is null && d.District is null) throw new AbdmError("Enter the city or town", 400, "city");
        if (d.StateCode is null) throw new AbdmError("Choose the state", 400, "stateCode");
        if (d.EmergencyName is null) throw new AbdmError("Enter the name of a person to contact in an emergency", 400, "emergencyName");
        if (d.EmergencyRelation is null) throw new AbdmError("Choose how they are related to you", 400, "emergencyRelation");
        if (d.EmergencyPhone is null) throw new AbdmError("Enter their mobile number", 400, "emergencyPhone");
        if (d.NoAllergies != true && d.Allergies is null) throw new AbdmError("Write your allergies, or tick “No known allergies”", 400, "allergies");
        var known = Conditions.Select(x => x.Code).ToHashSet();
        d.Conditions = (b.Conditions ?? new()).Select(x => (x ?? "").ToUpperInvariant()).Where(known.Contains).Distinct().ToList();
        if (b.DepartmentId is { } dep)
        {
            d.Department = await c.ExecuteScalarAsync<string?>("SELECT Name FROM core.Department WHERE DepartmentId = @dep AND FacilityId = @f AND IsActive = 1", new { dep, f = k.FacilityId })
                ?? throw new AbdmError("Choose from the list", 400, "departmentId");
            d.DepartmentId = dep;
        }
        if (T(b.PayerType, 10)?.ToUpperInvariant() is { } pt)
        {
            var kind = await c.ExecuteScalarAsync<string?>("SELECT Kind FROM core.PayerType WHERE Code = @pt AND IsActive = 1 AND Kind IN ('SELF', 'ORG', 'SCHEME')", new { pt })
                ?? throw new AbdmError("Choose from the list", 400, "payerType");
            d.PayerType = pt;
            if (kind == "SELF") { d.PayerName = null; d.PolicyNumber = null; d.MemberId = null; d.EmployeeCode = null; }
            else if (d.PayerName is null) throw new AbdmError(kind == "SCHEME" ? "Write the scheme name" : "Write the insurance company / TPA or employer", 400, "payerName");
        }
        var json = JsonSerializer.Serialize(d, new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
        await c.ExecuteAsync("UPDATE abdm.ProfileShare SET Details = @json, DetailsAt = SYSUTCDATETIME() WHERE ShareId = @id", new { id = k.Id, json });
        // already registered: the allergies and illnesses go to the clinical summary now
        if (k.PatientId is { } pid) await ClinicalAsync(c, pid, d, "patient (Scan and Share)");
        return new { saved = true };
    }

    /// <summary>Allergies and long-term illnesses from the patient's form go to emr.PatientClinical when it has none yet.</summary>
    private static async Task ClinicalAsync(Microsoft.Data.SqlClient.SqlConnection c, long patientId, AbdmPatientDetails d, string by)
    {
        var allergies = d.NoAllergies == true ? "NKDA" : d.Allergies;
        var cond = string.Join(", ", (d.Conditions ?? new()).Select(x => Conditions.FirstOrDefault(y => y.Code == x).Name).Where(x => x is not null)
            .Concat(d.OtherConditions is null ? Array.Empty<string>() : new[] { d.OtherConditions }));
        if (allergies is null && cond.Length == 0) return;
        await c.ExecuteAsync(@"IF EXISTS (SELECT 1 FROM emr.PatientClinical WHERE PatientId = @patientId)
                UPDATE emr.PatientClinical SET Allergies = ISNULL(NULLIF(Allergies, ''), @allergies), ChronicConditions = ISNULL(NULLIF(ChronicConditions, ''), @cond),
                       UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE PatientId = @patientId
            ELSE INSERT emr.PatientClinical (PatientId, Allergies, ChronicConditions, UpdatedBy) VALUES (@patientId, @allergies, @cond, @by)",
            new { patientId, allergies = allergies?.Length > 500 ? allergies[..500] : allergies, cond = cond.Length == 0 ? null : cond.Length > 500 ? cond[..500] : cond, by = by.Length > 50 ? by[..50] : by });
    }

    /// <summary>Sends the details link again (or for the first time, e.g. once the public address is set).</summary>
    public async Task<object> SendDetailsAsync(int facilityId, long id, string? fallbackBase, string user)
    {
        var s = await ShareAsync(facilityId, id);
        if (s.Mobile is null) throw new AbdmError("The shared profile has no mobile number. Show the QR code to the patient instead.", 400);
        await using var c = await _db.OpenAsync();
        if (s.DetailsKey is null)
            await c.ExecuteAsync("UPDATE abdm.ProfileShare SET DetailsKey = @key WHERE ShareId = @id AND DetailsKey IS NULL", new { id, key = AbdmBridge.NewKey() });
        var n = await AbdmBridge.SendDetailsLinkAsync(c, O, id, fallbackBase, user);
        if (n == 0) throw new AbdmError("The message could not be queued: switch on the template “Scan and Share: details link” in Masters › Messaging.", 409);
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
            bridgeRegisterUrl = O.BridgeRegisterUrl, hipRegisterUrl = O.HipRegisterUrl, verifyCallbacks = O.VerifyCallbacks, relay = string.IsNullOrWhiteSpace(O.Proxy) ? null : (Uri.TryCreate(O.Proxy.Trim(), UriKind.Absolute, out var pu) ? pu.Host : "set"), lastInbound = lastIn?.AddMinutes(_off), lastAccepted = lastOk?.AddMinutes(_off),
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
        // times in the hospital's local time (stored in UTC), like the other screens
        return await c.QueryAsync(@"SELECT TOP (@take) MessageId AS id, DATEADD(minute, @off, At) AS at, RTRIM(Direction) AS direction, Mode AS mode, Method AS method, Path AS path, RequestId AS requestId,
                ResponseTo AS responseTo, HttpStatus AS httpStatus, Ok AS ok, Verified AS verified, Body AS body, Error AS error
              FROM abdm.Message WHERE (@dir IS NULL OR Direction = @dir) AND (@q IS NULL OR Path LIKE @like OR RequestId = @q OR ResponseTo = @q)
              ORDER BY MessageId DESC", new { off = _off, take = Math.Clamp(take, 1, 500), dir = dir is "IN" or "OUT" ? dir : null, q = string.IsNullOrWhiteSpace(q) ? null : q.Trim(), like = "%" + (q ?? "").Trim() + "%" });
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
        var year = r.DateOfBirth?.Year ?? r.YearOfBirth ?? 0;
        if (year < 1900 || year > DateTime.UtcNow.Year) throw new AbdmError("Enter the year of birth", 400, "yearOfBirth");
        var mobile = new string((r.Mobile ?? "").Where(char.IsDigit).ToArray());
        if (mobile.Length != 10) throw new AbdmError("Enter the 10-digit mobile number", 400, "mobile");
        DateOnly? dob = r.DateOfBirth;
        if (dob is { } db0) { if (db0 > DateOnly.FromDateTime(DateTime.UtcNow) || db0.Year < 1900) throw new AbdmError("Enter the date of birth", 400, "dateOfBirth"); year = db0.Year; }
        var email = string.IsNullOrWhiteSpace(r.Email) ? null : r.Email.Trim();
        if (email is not null && (email.Length > 120 || !Regex.IsMatch(email, @"^[^@\s]+@[^@\s]+\.[^@\s]+$"))) throw new AbdmError("Enter a valid e-mail address", 400, "email");
        var abhaNo = new string((r.AbhaNumber ?? "").Where(char.IsDigit).ToArray());
        if (abhaNo.Length is not (0 or 14)) throw new AbdmError("The ABHA number has 14 digits", 400, "abhaNumber");
        var pin = new string((r.Pin ?? "").Where(char.IsDigit).ToArray());
        if (pin.Length is not (0 or 6)) throw new AbdmError("The PIN code has 6 digits", 400, "pin");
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
                    ["dayOfBirth"] = dob?.Day.ToString(CultureInfo.InvariantCulture), ["monthOfBirth"] = dob?.Month.ToString(CultureInfo.InvariantCulture),
                    ["abhaNumber"] = abhaNo.Length == 14 ? abhaNo : null, ["email"] = email,
                    ["address"] = new JsonObject { ["line"] = string.IsNullOrWhiteSpace(r.Address) ? null : r.Address.Trim(), ["district"] = string.IsNullOrWhiteSpace(r.District) ? null : r.District.Trim(),
                                                   ["state"] = string.IsNullOrWhiteSpace(r.State) ? null : r.State.Trim(), ["pincode"] = pin.Length == 6 ? pin : null },
                },
            },
        };
        var reqId = Guid.NewGuid().ToString();
        await _hie.LogAsync("IN", "POST", "/api/v3/hip/patient/share (phone test page)", reqId, null, 202, true, null, body, "Test, not from ABDM");
        var id = await _bridge.ShareAsync(body, reqId, null, played: true);
        var s = await c.QuerySingleAsync<(int TokenNo, string? CounterName, string? DetailsKey)>(
            "SELECT s.TokenNo, k.Name AS CounterName, s.DetailsKey FROM abdm.ProfileShare s LEFT JOIN abdm.Counter k ON k.FacilityId = s.FacilityId AND k.Code = s.CounterCode WHERE s.ShareId = @id", new { id });
        return new { token = s.TokenNo, counter = s.CounterName, name, minutes = Math.Max(1, O.ShareTokenSeconds / 60), detailsKey = s.DetailsKey };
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
        var id = await _bridge.ShareAsync(body, reqId, null, played: true);
        return await ShareAsync(facilityId, id);
    }
}
