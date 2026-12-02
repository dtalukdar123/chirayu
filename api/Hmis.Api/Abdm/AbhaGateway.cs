using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace Hmis.Api.Abdm;

public sealed record OtpResult(string TxnId, string? Message);
public sealed record EnrolResult(string TxnId, string? XToken, AbhaProfile Profile, bool IsNew, bool MobileVerified, string? Message);
/// <summary>Token is an X-token (ready) unless TokenIsT: then an account must be chosen first (login by mobile).</summary>
public sealed record LoginResult(string TxnId, string? Token, bool TokenIsT, List<AbhaProfile> Accounts, string? Message);

/// <summary>The ABHA V3 calls the HMIS makes. ABDM (sandbox or production) or the simulator.</summary>
public interface IAbhaGateway
{
    Task<OtpResult> EnrolAadhaarOtpAsync(string aadhaar);
    Task<EnrolResult> EnrolByAadhaarAsync(string txnId, string otp, string mobile);
    Task<OtpResult> EnrolMobileOtpAsync(string txnId, string mobile);
    Task<OtpResult> EnrolMobileVerifyAsync(string txnId, string otp);
    Task<List<string>> SuggestionsAsync(string txnId);
    Task<string> SetAddressAsync(string txnId, string address);
    /// <summary>method: mobile, abha-number or aadhaar.</summary>
    Task<OtpResult> LoginOtpAsync(string method, string value);
    Task<LoginResult> LoginVerifyAsync(string method, string txnId, string otp);
    Task<string> LoginUserAsync(string txnId, string abhaNumber, string tToken);
    Task<AbhaProfile> ProfileAsync(string xToken);
    Task<(byte[] Bytes, string ContentType)> CardAsync(string xToken);
}

/* ======================================================================================
 * ABDM ABHA V3 (sandbox or production)
 *   session:    POST {SessionUrl} { clientId, clientSecret, grantType } -> accessToken (cached until near expiry)
 *   every call: Authorization: Bearer <accessToken>, REQUEST-ID (uuid), TIMESTAMP (UTC ISO), X-CM-ID
 *   Aadhaar, mobile, ABHA number and OTP values are encrypted with ABDM's public key
 *   (GET /profile/public/certificate), RSA/ECB/OAEPWithSHA-1AndMGF1Padding, base64.
 * ====================================================================================== */
public sealed class AbdmAbhaGateway : IAbhaGateway
{
    private readonly HttpClient _http;
    private readonly AbdmOptions _o;
    private readonly ILogger<AbdmAbhaGateway> _log;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string? _token; private static DateTime _tokenUntil;
    private static RSA? _key; private static DateTime _keyUntil;

    public AbdmAbhaGateway(HttpClient http, IOptions<AbdmOptions> o, ILogger<AbdmAbhaGateway> log)
    {
        _http = http; _o = o.Value; _log = log;
        _http.Timeout = TimeSpan.FromSeconds(Math.Clamp(_o.TimeoutSeconds, 5, 120));
    }

    private string U(string path) => _o.AbhaBaseUrl.TrimEnd('/') + path;
    private static string Stamp() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private async Task<string> SessionAsync()
    {
        if (_token is not null && DateTime.UtcNow < _tokenUntil) return _token;
        await Gate.WaitAsync();
        try
        {
            if (_token is not null && DateTime.UtcNow < _tokenUntil) return _token;
            if (string.IsNullOrWhiteSpace(_o.ClientId) || string.IsNullOrWhiteSpace(_o.ClientSecret))
                throw new AbdmError("ABDM is not set up on the server: Abdm:ClientId and Abdm:ClientSecret are missing. Ask IT.", 503);
            using var req = new HttpRequestMessage(HttpMethod.Post, _o.SessionUrl)
            {
                Content = JsonContent(new JsonObject { ["clientId"] = _o.ClientId, ["clientSecret"] = _o.ClientSecret, ["grantType"] = "client_credentials" })
            };
            Std(req);
            var (status, body) = await SendRaw(req, "session");
            if (status is < 200 or >= 300) throw Fail(status, body, "ABDM did not accept the hospital's keys (session)");
            var tok = Str(body, "accessToken", "access_token") ?? throw new AbdmError("ABDM sent no session token", 502);
            var secs = Int(body, "expiresIn", "expires_in") ?? 600;
            _token = tok; _tokenUntil = DateTime.UtcNow.AddSeconds(Math.Max(60, secs - 60));
            return tok;
        }
        finally { Gate.Release(); }
    }

    private async Task<RSA> KeyAsync()
    {
        if (_key is not null && DateTime.UtcNow < _keyUntil) return _key;
        var (_, body) = await Call(HttpMethod.Get, "/profile/public/certificate", null, "certificate");
        var pem = Str(body, "publicKey", "certificate") ?? (body is JsonValue v ? v.ToString() : null)
                  ?? throw new AbdmError("ABDM sent no public key", 502);
        var b64 = string.Concat(pem.Split('\n').Where(l => !l.StartsWith("-----"))).Replace("\r", "").Trim();
        var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(b64), out _);
        _key = rsa; _keyUntil = DateTime.UtcNow.AddMinutes(30);
        return rsa;
    }
    private async Task<string> Enc(string plain) =>
        Convert.ToBase64String((await KeyAsync()).Encrypt(Encoding.UTF8.GetBytes(plain), RSAEncryptionPadding.OaepSHA1));

    private void Std(HttpRequestMessage r)
    {
        r.Headers.TryAddWithoutValidation("REQUEST-ID", Guid.NewGuid().ToString());
        r.Headers.TryAddWithoutValidation("TIMESTAMP", Stamp());
        r.Headers.TryAddWithoutValidation("X-CM-ID", _o.CmId);
        r.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }
    private static StringContent JsonContent(JsonNode n) => new(n.ToJsonString(), Encoding.UTF8, "application/json");

    private async Task<(int, JsonNode?)> Call(HttpMethod m, string path, JsonNode? body, string what, Dictionary<string, string>? headers = null)
    {
        var token = await SessionAsync();
        using var req = new HttpRequestMessage(m, U(path));
        Std(req);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (headers is not null) foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
        if (body is not null) req.Content = JsonContent(body);
        var (status, resp) = await SendRaw(req, what);
        if (status == 401) { _token = null; }          // session expired: the next call gets a new one
        if (status is < 200 or >= 300) throw Fail(status, resp, null);
        return (status, resp);
    }

    private async Task<(int, JsonNode?)> SendRaw(HttpRequestMessage req, string what)
    {
        try
        {
            using var res = await _http.SendAsync(req);
            var text = await res.Content.ReadAsStringAsync();
            JsonNode? node = null;
            if (!string.IsNullOrWhiteSpace(text)) { try { node = JsonNode.Parse(text); } catch (JsonException) { node = JsonValue.Create(text); } }
            return ((int)res.StatusCode, node);
        }
        catch (TaskCanceledException) { throw new AbdmError($"ABDM did not answer in time ({what}). Try again.", 504); }
        catch (HttpRequestException ex)
        {
            _log.LogWarning(ex, "ABDM {What} unreachable", what);
            throw new AbdmError("The HMIS server cannot reach ABDM. Check the server's internet access (firewall/proxy to *.abdm.gov.in).", 502);
        }
    }

    /// <summary>ABDM errors come as {code,message}, {error:{code,message}} or {field: message}.</summary>
    private static AbdmError Fail(int status, JsonNode? body, string? prefix)
    {
        string? msg = null;
        if (body is JsonObject o)
        {
            msg = Str(o, "message", "errorMessage", "details") ?? (o["error"] is JsonObject e ? Str(e, "message") : null);
            if (msg is null) msg = o.Select(kv => kv.Value is JsonValue jv ? jv.ToString() : null).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        }
        else if (body is JsonValue bv) msg = bv.ToString();
        msg ??= $"ABDM refused the request (HTTP {status})";
        if (msg.Length > 300) msg = msg[..300];
        return new AbdmError(prefix is null ? msg : $"{prefix}: {msg}", status is >= 500 ? 502 : 400);
    }

    // ---------------- enrolment (create ABHA) ----------------
    public async Task<OtpResult> EnrolAadhaarOtpAsync(string aadhaar)
    {
        var (_, r) = await Call(HttpMethod.Post, "/enrollment/request/otp", new JsonObject
        {
            ["txnId"] = "", ["scope"] = new JsonArray("abha-enrol"), ["loginHint"] = "aadhaar",
            ["loginId"] = await Enc(aadhaar), ["otpSystem"] = "aadhaar"
        }, "aadhaar otp");
        return new OtpResult(Str(r, "txnId") ?? throw new AbdmError("ABDM sent no transaction id", 502), Str(r, "message"));
    }

    public async Task<EnrolResult> EnrolByAadhaarAsync(string txnId, string otp, string mobile)
    {
        var (_, r) = await Call(HttpMethod.Post, "/enrollment/enrol/byAadhaar", new JsonObject
        {
            ["authData"] = new JsonObject
            {
                ["authMethods"] = new JsonArray("otp"),
                ["otp"] = new JsonObject { ["timeStamp"] = DateTime.UtcNow.AddMinutes(330).ToString("yyyy-MM-dd HH:mm:ss"), ["txnId"] = txnId, ["otpValue"] = await Enc(otp), ["mobile"] = mobile }
            },
            ["consent"] = new JsonObject { ["code"] = "abha-enrollment", ["version"] = "1.4" }
        }, "enrol by aadhaar");
        var prof = r?["ABHAProfile"] ?? r?["abhaProfile"] ?? r;
        var p = Map(prof);
        var xt = r?["tokens"] is JsonObject t ? Str(t, "token") : Str(r, "token");
        // The mobile is verified when the one given is the Aadhaar-linked one (ABDM then puts it on the profile).
        var verified = !string.IsNullOrEmpty(p.Mobile) && Digits(p.Mobile).EndsWith(Digits(mobile)[^4..]);
        return new EnrolResult(Str(r, "txnId") ?? txnId, xt, p, Bool(r, "isNew") ?? true, verified, Str(r, "message"));
    }

    public async Task<OtpResult> EnrolMobileOtpAsync(string txnId, string mobile)
    {
        var (_, r) = await Call(HttpMethod.Post, "/enrollment/request/otp", new JsonObject
        {
            ["txnId"] = txnId, ["scope"] = new JsonArray("abha-enrol", "mobile-verify"), ["loginHint"] = "mobile",
            ["loginId"] = await Enc(mobile), ["otpSystem"] = "abdm"
        }, "mobile otp");
        return new OtpResult(Str(r, "txnId") ?? txnId, Str(r, "message"));
    }

    public async Task<OtpResult> EnrolMobileVerifyAsync(string txnId, string otp)
    {
        var (_, r) = await Call(HttpMethod.Post, "/enrollment/auth/byAbdm", new JsonObject
        {
            ["scope"] = new JsonArray("abha-enrol", "mobile-verify"),
            ["authData"] = new JsonObject
            {
                ["authMethods"] = new JsonArray("otp"),
                ["otp"] = new JsonObject { ["timeStamp"] = DateTime.UtcNow.AddMinutes(330).ToString("yyyy-MM-dd HH:mm:ss"), ["txnId"] = txnId, ["otpValue"] = await Enc(otp) }
            }
        }, "mobile verify");
        var result = Str(r, "authResult");
        if (result is not null && !result.Equals("success", StringComparison.OrdinalIgnoreCase))
            throw new AbdmError(Str(r, "message") ?? "The mobile OTP was not accepted", 400, "otp");
        return new OtpResult(Str(r, "txnId") ?? txnId, Str(r, "message"));
    }

    public async Task<List<string>> SuggestionsAsync(string txnId)
    {
        var (_, r) = await Call(HttpMethod.Get, "/enrollment/enrol/suggestion", null, "address suggestions",
            new() { [_o.SuggestionTxnHeader] = txnId });
        return (r?["abhaAddressList"] as JsonArray ?? r as JsonArray ?? new JsonArray()).Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList();
    }

    public async Task<string> SetAddressAsync(string txnId, string address)
    {
        var (_, r) = await Call(HttpMethod.Post, "/enrollment/enrol/abha-address", new JsonObject
        {
            ["txnId"] = txnId, ["abhaAddress"] = address, ["preferred"] = 1
        }, "set abha address");
        return Str(r, "preferredAbhaAddress", "abhaAddress") ?? address;
    }

    // ---------------- login (verify an existing ABHA) ----------------
    private static (string[] scope, string hint, string otpSystem) Login(string method) => method switch
    {
        "abha-number" => (new[] { "abha-login", "mobile-verify" }, "abha-number", "abdm"),
        "aadhaar" => (new[] { "abha-login", "aadhaar-verify" }, "aadhaar", "aadhaar"),
        _ => (new[] { "abha-login", "mobile-verify" }, "mobile", "abdm")
    };

    public async Task<OtpResult> LoginOtpAsync(string method, string value)
    {
        var (scope, hint, sys) = Login(method);
        var (_, r) = await Call(HttpMethod.Post, "/profile/login/request/otp", new JsonObject
        {
            ["scope"] = new JsonArray(scope.Select(s => (JsonNode)s).ToArray()), ["loginHint"] = hint,
            ["loginId"] = await Enc(value), ["otpSystem"] = sys
        }, "login otp");
        return new OtpResult(Str(r, "txnId") ?? throw new AbdmError("ABDM sent no transaction id", 502), Str(r, "message"));
    }

    public async Task<LoginResult> LoginVerifyAsync(string method, string txnId, string otp)
    {
        var (scope, _, _) = Login(method);
        var (_, r) = await Call(HttpMethod.Post, "/profile/login/verify", new JsonObject
        {
            ["scope"] = new JsonArray(scope.Select(s => (JsonNode)s).ToArray()),
            ["authData"] = new JsonObject { ["authMethods"] = new JsonArray("otp"), ["otp"] = new JsonObject { ["txnId"] = txnId, ["otpValue"] = await Enc(otp) } }
        }, "login verify");
        var result = Str(r, "authResult");
        if (result is not null && !result.Equals("success", StringComparison.OrdinalIgnoreCase))
            throw new AbdmError(Str(r, "message") ?? "The OTP was not accepted", 400, "otp");
        var accounts = (r?["accounts"] as JsonArray ?? new JsonArray()).Select(Map).ToList();
        var token = Str(r, "token") ?? (r?["tokens"] is JsonObject t ? Str(t, "token") : null);
        return new LoginResult(Str(r, "txnId") ?? txnId, token, method == "mobile", accounts, Str(r, "message"));
    }

    public async Task<string> LoginUserAsync(string txnId, string abhaNumber, string tToken)
    {
        var (_, r) = await Call(HttpMethod.Post, "/profile/login/verify/user", new JsonObject
        {
            ["ABHANumber"] = Hyphen(abhaNumber), ["txnId"] = txnId
        }, "choose account", new() { ["T-token"] = "Bearer " + tToken });
        return Str(r, "token") ?? (r?["tokens"] is JsonObject t ? Str(t, "token") : null) ?? throw new AbdmError("ABDM sent no token for the account", 502);
    }

    public async Task<AbhaProfile> ProfileAsync(string xToken)
    {
        var (_, r) = await Call(HttpMethod.Get, "/profile/account", null, "profile", new() { ["X-token"] = "Bearer " + xToken });
        return Map(r);
    }

    public async Task<(byte[] Bytes, string ContentType)> CardAsync(string xToken)
    {
        var token = await SessionAsync();
        using var req = new HttpRequestMessage(HttpMethod.Get, U("/profile/account/abha-card"));
        Std(req);
        req.Headers.Accept.Clear(); req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.TryAddWithoutValidation("X-token", "Bearer " + xToken);
        try
        {
            using var res = await _http.SendAsync(req);
            var bytes = await res.Content.ReadAsByteArrayAsync();
            if (!res.IsSuccessStatusCode) throw new AbdmError($"ABDM did not send the ABHA card (HTTP {(int)res.StatusCode})", 502);
            return (bytes, res.Content.Headers.ContentType?.MediaType ?? "image/png");
        }
        catch (HttpRequestException) { throw new AbdmError("The HMIS server cannot reach ABDM", 502); }
    }

    // ---------------- reading ABDM's JSON (field names vary between calls) ----------------
    internal static string? Str(JsonNode? n, params string[] names)
    {
        if (n is not JsonObject o) return null;
        foreach (var name in names)
            foreach (var kv in o)
                if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase) && kv.Value is JsonValue v)
                {
                    var s = v.ToString();
                    if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
                }
        return null;
    }
    private static int? Int(JsonNode? n, params string[] names) => int.TryParse(Str(n, names), out var i) ? i : null;
    private static bool? Bool(JsonNode? n, params string[] names) => bool.TryParse(Str(n, names), out var b) ? b : null;
    internal static string Digits(string? s) => new((s ?? "").Where(char.IsDigit).ToArray());
    internal static string Hyphen(string abha)
    {
        var d = Digits(abha);
        return d.Length == 14 ? $"{d[..2]}-{d[2..6]}-{d[6..10]}-{d[10..]}" : abha;
    }

    /// <summary>"JAIPUR" -> "Jaipur" (ABDM sends some names in capitals).</summary>
    private static string? Title(string? s) => s is null ? null : s.Any(char.IsLower) ? s
        : System.Globalization.CultureInfo.GetCultureInfo("en-IN").TextInfo.ToTitleCase(s.ToLowerInvariant());

    internal static AbhaProfile Map(JsonNode? n)
    {
        var p = new AbhaProfile();
        if (n is not JsonObject) return p;
        var num = Digits(Str(n, "ABHANumber", "abhaNumber", "healthIdNumber"));
        p.AbhaNumber = num.Length == 14 ? num : null;
        p.AbhaAddress = Str(n, "preferredAbhaAddress", "abhaAddress", "healthId");
        if (n["phrAddress"] is JsonArray pa) p.AbhaAddresses = pa.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList();
        if (p.AbhaAddress is null && p.AbhaAddresses.Count > 0) p.AbhaAddress = p.AbhaAddresses[0];
        p.FirstName = Str(n, "firstName"); p.MiddleName = Str(n, "middleName"); p.LastName = Str(n, "lastName");
        p.Name = Str(n, "name", "fullName") ?? string.Join(' ', new[] { p.FirstName, p.MiddleName, p.LastName }.Where(x => !string.IsNullOrWhiteSpace(x)));
        if (p.FirstName is null && !string.IsNullOrWhiteSpace(p.Name))
        {
            var parts = p.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            p.FirstName = parts[0];
            if (parts.Length > 1) p.LastName = parts[^1];
            if (parts.Length > 2) p.MiddleName = string.Join(' ', parts[1..^1]);
        }
        p.Gender = Str(n, "gender")?.ToUpperInvariant() switch { "M" or "MALE" => "M", "F" or "FEMALE" => "F", "T" or "TRANSGENDER" => "T", "O" or "OTHER" or "OTHERS" => "O", _ => null };
        // dob: "31-12-1990", "1990-12-31", or dayOfBirth / monthOfBirth / yearOfBirth
        var dob = Str(n, "dob", "dateOfBirth");
        int? d = Int(n, "dayOfBirth"), m = Int(n, "monthOfBirth"), y = Int(n, "yearOfBirth");
        if (dob is not null)
        {
            var bits = dob.Split('-', '/');
            static int? N(string s) => int.TryParse(s, out var i) ? i : null;
            int? a0 = bits.Length == 3 ? N(bits[0]) : null, a1 = bits.Length == 3 ? N(bits[1]) : null, a2 = bits.Length == 3 ? N(bits[2]) : null;
            if (a0 is not null && a1 is not null && a2 is not null)
            {
                if (bits[0].Length == 4) { y = a0; m = a1; d = a2; } else { d = a0; m = a1; y = a2; }
            }
        }
        p.YearOfBirth = y;
        if (y is > 1880 && m is >= 1 and <= 12 && d is >= 1 and <= 31) p.Dob = $"{y:0000}-{m:00}-{d:00}";
        p.Mobile = Digits(Str(n, "mobile")) is { Length: >= 10 } mob ? mob[^10..] : null;
        p.Email = Str(n, "email");
        p.Address = Str(n, "address");
        p.Pin = Digits(Str(n, "pinCode", "pincode", "pin")) is { Length: 6 } pin ? pin : null;
        p.District = Title(Str(n, "districtName", "district"));
        p.State = Title(Str(n, "stateName", "state"));
        var photo = Str(n, "photo", "profilePhoto");
        p.Photo = photo is null ? null : photo.StartsWith("data:") ? photo : "data:image/jpeg;base64," + photo;
        p.Status = Str(n, "abhaStatus", "status");
        p.KycVerified = Bool(n, "kycVerified", "kycverified");
        return p;
    }
}

/* ======================================================================================
 * Simulator: the same steps with made-up people, so the screens can be used before the ABDM keys arrive.
 *   Every OTP is 123456. Aadhaar ending in 0: the person already has an ABHA.
 *   Login by mobile ending in an even digit: two ABHAs on that mobile (to choose from).
 *   The Aadhaar-linked mobile of a simulated person is 98290 + the last 5 digits of the Aadhaar.
 * ====================================================================================== */
public sealed class AbhaSimulator : IAbhaGateway
{
    public const string TestOtp = "123456";
    private sealed class Txn { public string Kind = ""; public string? Aadhaar; public string? Value; public string? Method; public AbhaProfile? P; public bool OtpOk; public string? PendingMobile; public List<AbhaProfile> Accounts = new(); }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Txn> Txns = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, AbhaProfile> Tokens = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, AbhaProfile> Abhas = new();
    private readonly AbdmOptions _o;
    public AbhaSimulator(IOptions<AbdmOptions> o) { _o = o.Value; }

    private static readonly string[] Men = { "Ramesh", "Suresh", "Vikram", "Arjun", "Mahesh", "Rohit", "Deepak", "Kailash" };
    private static readonly string[] Women = { "Sunita", "Pooja", "Kavita", "Meena", "Priya", "Neha", "Rekha", "Anita" };
    private static readonly string[] Last = { "Sharma", "Meena", "Gupta", "Jain", "Choudhary", "Saini", "Agarwal", "Rathore" };
    private static void Otp(string otp) { if (otp != TestOtp) throw new AbdmError("Invalid OTP. (Simulator: use 123456)", 400, "otp"); }
    private static string NewTxn() => Guid.NewGuid().ToString();

    private AbhaProfile Person(string seed, bool withAbha)
    {
        var h = seed.Aggregate(17, (a, c) => unchecked(a * 31 + c)) & 0x7fffffff;
        var female = h % 2 == 1;
        var first = (female ? Women : Men)[h % 8];
        var last = Last[(h / 8) % 8];
        var num = "91" + (h % 1_000_000_000_000L).ToString("000000000000");
        var p = new AbhaProfile
        {
            FirstName = first, LastName = last, Name = $"{first} {last}", Gender = female ? "F" : "M",
            Dob = new DateOnly(1960 + h % 45, 1 + h % 12, 1 + h % 28).ToString("yyyy-MM-dd"), Mobile = "98290" + seed[^5..],
            Address = $"{10 + h % 300}, Malviya Nagar", Pin = "302017", District = "Jaipur", State = "Rajasthan",
            Status = "ACTIVE", KycVerified = true, AbhaNumber = withAbha ? num : null
        };
        p.YearOfBirth = int.Parse(p.Dob[..4]);
        if (withAbha) { p.AbhaAddress = $"{first.ToLowerInvariant()}.{last.ToLowerInvariant()}{h % 100}@{_o.AddressSuffix}"; p.AbhaAddresses = new() { p.AbhaAddress }; Abhas[num] = p; }
        return p;
    }

    public Task<OtpResult> EnrolAadhaarOtpAsync(string aadhaar)
    {
        var t = NewTxn(); Txns[t] = new Txn { Kind = "enrol", Aadhaar = aadhaar };
        return Task.FromResult(new OtpResult(t, $"OTP sent to Aadhaar registered mobile number ending with ******{aadhaar[^4..^2]}{aadhaar[^2..]}. (Simulator: OTP is 123456)"));
    }

    public Task<EnrolResult> EnrolByAadhaarAsync(string txnId, string otp, string mobile)
    {
        if (!Txns.TryGetValue(txnId, out var t) || t.Kind != "enrol") throw new AbdmError("The transaction has expired. Start again.", 400);
        Otp(otp);
        var existing = t.Aadhaar![^1] == '0';
        var p = Person(t.Aadhaar, withAbha: true);
        if (!existing) { p.AbhaAddress = null; p.AbhaAddresses.Clear(); }
        var verified = p.Mobile == mobile;
        if (!verified) p.Mobile = null; else p.Mobile = mobile;
        t.P = p; t.OtpOk = true;
        var tok = "sim-" + Guid.NewGuid(); Tokens[tok] = p;
        return Task.FromResult(new EnrolResult(txnId, tok, p, !existing, verified, existing ? "This Aadhaar already has an ABHA" : "Account created successfully"));
    }

    public Task<OtpResult> EnrolMobileOtpAsync(string txnId, string mobile)
    {
        if (!Txns.TryGetValue(txnId, out var t) || !t.OtpOk) throw new AbdmError("The transaction has expired. Start again.", 400);
        t.PendingMobile = mobile;
        return Task.FromResult(new OtpResult(txnId, $"OTP sent to mobile number ending with ******{mobile[^4..]}. (Simulator: OTP is 123456)"));
    }

    public Task<OtpResult> EnrolMobileVerifyAsync(string txnId, string otp)
    {
        if (!Txns.TryGetValue(txnId, out var t) || t.PendingMobile is null) throw new AbdmError("Send the mobile OTP first", 400);
        Otp(otp);
        t.P!.Mobile = t.PendingMobile;
        return Task.FromResult(new OtpResult(txnId, "Mobile number is now successfully linked to your Account"));
    }

    public Task<List<string>> SuggestionsAsync(string txnId)
    {
        if (!Txns.TryGetValue(txnId, out var t) || t.P is null) throw new AbdmError("The transaction has expired. Start again.", 400);
        var f = t.P.FirstName!.ToLowerInvariant(); var l = t.P.LastName!.ToLowerInvariant(); var y = t.P.Dob![2..4];
        return Task.FromResult(new List<string> { $"{f}.{l}", $"{f}{l}{y}", $"{f}_{l}", $"{l}.{f}{t.P.Dob[..4]}" });
    }

    public Task<string> SetAddressAsync(string txnId, string address)
    {
        if (!Txns.TryGetValue(txnId, out var t) || t.P is null) throw new AbdmError("The transaction has expired. Start again.", 400);
        if (address.StartsWith("taken")) throw new AbdmError("This ABHA address is already taken. Choose another.", 400, "address");
        var full = address.Contains('@') ? address : $"{address}@{_o.AddressSuffix}";
        t.P.AbhaAddress = full; t.P.AbhaAddresses = new() { full };
        return Task.FromResult(full);
    }

    public Task<OtpResult> LoginOtpAsync(string method, string value)
    {
        if (method == "abha-number" && !Abhas.ContainsKey(value) && value[^1] == '9') throw new AbdmError("ABHA number not found", 400, "value");
        var t = NewTxn(); Txns[t] = new Txn { Kind = "login", Method = method, Value = value };
        var where = method == "aadhaar" ? "Aadhaar registered mobile" : "mobile number linked to this ABHA";
        return Task.FromResult(new OtpResult(t, $"OTP sent to {where} ending with ******{value[^4..]}. (Simulator: OTP is 123456)"));
    }

    public Task<LoginResult> LoginVerifyAsync(string method, string txnId, string otp)
    {
        if (!Txns.TryGetValue(txnId, out var t) || t.Kind != "login") throw new AbdmError("The transaction has expired. Start again.", 400);
        Otp(otp);
        var v = t.Value!;
        if (method == "abha-number")
        {
            var p = Abhas.TryGetValue(v, out var known) ? known : Person(v, true);
            var tok = "sim-" + Guid.NewGuid(); Tokens[tok] = p;
            return Task.FromResult(new LoginResult(txnId, tok, false, new() { p }, "OTP verified successfully"));
        }
        if (method == "aadhaar")
        {
            var p = Person(v, true);
            var tok = "sim-" + Guid.NewGuid(); Tokens[tok] = p;
            return Task.FromResult(new LoginResult(txnId, tok, false, new() { p }, "OTP verified successfully"));
        }
        // mobile: one ABHA, or two (a family sharing the number) when it ends in an even digit
        var list = new List<AbhaProfile> { Person(v + "1", true) };
        if ((v[^1] - '0') % 2 == 0) list.Add(Person(v + "2", true));
        list.ForEach(a => a.Mobile = v);
        t.Accounts = list;
        return Task.FromResult(new LoginResult(txnId, "sim-t-" + txnId, true, list, "OTP verified successfully"));
    }

    public Task<string> LoginUserAsync(string txnId, string abhaNumber, string tToken)
    {
        if (!Txns.TryGetValue(txnId, out var t)) throw new AbdmError("The transaction has expired. Start again.", 400);
        var p = t.Accounts.FirstOrDefault(a => a.AbhaNumber == AbdmAbhaGateway.Digits(abhaNumber)) ?? throw new AbdmError("That ABHA is not on this mobile", 400);
        var tok = "sim-" + Guid.NewGuid(); Tokens[tok] = p;
        return Task.FromResult(tok);
    }

    public Task<AbhaProfile> ProfileAsync(string xToken) =>
        Tokens.TryGetValue(xToken, out var p) ? Task.FromResult(p) : throw new AbdmError("The ABHA session has expired. Verify again.", 400);

    public Task<(byte[] Bytes, string ContentType)> CardAsync(string xToken)
    {
        if (!Tokens.TryGetValue(xToken, out var p)) throw new AbdmError("The ABHA session has expired. Verify again.", 400);
        static string E(string? s) => System.Security.SecurityElement.Escape(s ?? "") ?? "";
        var svg = $@"<svg xmlns='http://www.w3.org/2000/svg' width='640' height='380' viewBox='0 0 640 380'>
<rect width='640' height='380' rx='22' fill='#fff' stroke='#1d4f91' stroke-width='3'/><rect width='640' height='70' rx='22' fill='#1d4f91'/>
<text x='24' y='44' font-family='Arial' font-size='24' fill='#fff' font-weight='bold'>Ayushman Bharat Health Account</text>
<text x='470' y='44' font-family='Arial' font-size='14' fill='#ffd36b'>SIMULATOR</text>
<text x='24' y='120' font-family='Arial' font-size='15' fill='#555'>Name</text><text x='24' y='146' font-family='Arial' font-size='22' font-weight='bold'>{E(p.Name)}</text>
<text x='24' y='190' font-family='Arial' font-size='15' fill='#555'>ABHA number</text><text x='24' y='216' font-family='Arial' font-size='22'>{E(AbdmAbhaGateway.Hyphen(p.AbhaNumber ?? ""))}</text>
<text x='24' y='260' font-family='Arial' font-size='15' fill='#555'>ABHA address</text><text x='24' y='286' font-family='Arial' font-size='20'>{E(p.AbhaAddress)}</text>
<text x='24' y='330' font-family='Arial' font-size='15' fill='#555'>Gender {E(p.Gender)}   ·   Date of birth {E(p.Dob)}   ·   Mobile {E(p.Mobile)}</text>
<rect x='470' y='100' width='140' height='140' fill='#eee' stroke='#999'/><text x='496' y='176' font-family='Arial' font-size='14' fill='#777'>QR (sandbox)</text></svg>";
        return Task.FromResult((Encoding.UTF8.GetBytes(svg), "image/svg+xml"));
    }
}
