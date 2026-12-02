using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Data;
using Microsoft.Extensions.Options;

namespace Hmis.Api.Abdm;

/// <summary>
/// ABHA create and verify, step by step, for the registration desk.
///
///   Create:  aadhaar-otp (Aadhaar, consent) -> aadhaar-verify (OTP, mobile for ABHA)
///            -> [mobile-otp -> mobile-verify when that mobile is not the Aadhaar-linked one]
///            -> address (choose an ABHA address; skipped when the person already had an ABHA) -> profile
///   Verify:  login-otp (mobile / ABHA number / Aadhaar) -> login-verify (OTP) -> [choose account] -> profile
///
/// ABDM's transaction id and tokens stay in this server's memory for 20 minutes under a random id (Sid) that the
/// browser holds. Aadhaar numbers and OTPs are passed to ABDM encrypted and are never stored or logged.
/// </summary>
public sealed class AbhaService
{
    private sealed class Session
    {
        public string Id = "", User = "", Flow = "", Method = "";
        public string? TxnId, XToken, TToken, Mobile;
        public bool MobileVerified, AddressSet;
        public List<AbhaProfile> Accounts = new();
        public AbhaProfile? Profile;
        public DateTime Until;
    }
    private static readonly ConcurrentDictionary<string, Session> Sessions = new();

    private readonly IAbhaGateway _gw;
    private readonly AbdmOptions _o;
    private readonly Db _db;
    private readonly ILogger<AbhaService> _log;

    public AbhaService(IServiceProvider sp, IOptions<AbdmOptions> o, Db db, ILogger<AbhaService> log)
    {
        _o = o.Value; _db = db; _log = log;
        _gw = _o.IsSimulator ? sp.GetRequiredService<AbhaSimulator>() : sp.GetRequiredService<AbdmAbhaGateway>();
    }

    public object Status() => new
    {
        mode = _o.IsSimulator ? "Simulator" : _o.Mode,
        simulator = _o.IsSimulator,
        configured = _o.IsSimulator || (!string.IsNullOrWhiteSpace(_o.ClientId) && !string.IsNullOrWhiteSpace(_o.ClientSecret)),
        addressSuffix = _o.AddressSuffix,
        testOtp = _o.IsSimulator ? AbhaSimulator.TestOtp : null
    };

    // ---------------- sessions ----------------
    private Session New(string user, string flow, string method)
    {
        foreach (var (k, v) in Sessions) if (v.Until < DateTime.UtcNow) Sessions.TryRemove(k, out _);
        var s = new Session { Id = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)), User = user, Flow = flow, Method = method, Until = DateTime.UtcNow.AddMinutes(20) };
        Sessions[s.Id] = s;
        return s;
    }
    private static Session Get(string sid, string user)
    {
        if (string.IsNullOrWhiteSpace(sid) || !Sessions.TryGetValue(sid, out var s) || s.Until < DateTime.UtcNow || s.User != user)
            throw new AbdmError("This ABHA step has expired (20 minutes). Start again.", 400);
        s.Until = DateTime.UtcNow.AddMinutes(20);
        return s;
    }

    private static string D(string? s) => AbdmAbhaGateway.Digits(s);
    private static readonly Regex Otp6 = new("^[0-9]{6}$");

    // ---------------- create ABHA (Aadhaar) ----------------
    public async Task<AbhaStep> EnrolStartAsync(AbhaStart b, string user)
    {
        if (b.Consent != true) throw new AbdmError("The patient's consent is needed to create an ABHA with Aadhaar", 400, "consent");
        var a = D(b.Value);
        if (a.Length != 12 || a[0] is '0' or '1') throw new AbdmError("Aadhaar number has 12 digits and does not start with 0 or 1", 400, "value");
        var s = New(user, "enrol", "aadhaar");
        var r = await Run("enrol.aadhaar-otp", user, () => _gw.EnrolAadhaarOtpAsync(a));
        s.TxnId = r.TxnId;
        return Step(s, "ENTER_OTP", r.Message);
    }

    public async Task<AbhaStep> EnrolVerifyAsync(AbhaOtp b, string user)
    {
        var s = Get(b.Sid, user);
        if (s.Flow != "enrol") throw new AbdmError("Wrong step", 400);
        if (!Otp6.IsMatch(b.Otp ?? "")) throw new AbdmError("Enter the 6-digit OTP", 400, "otp");
        var mobile = D(b.Mobile);
        if (mobile.Length != 10 || mobile[0] < '6') throw new AbdmError("Enter the 10-digit mobile number to use for the ABHA", 400, "mobile");
        var r = await Run("enrol.aadhaar-verify", user, () => _gw.EnrolByAadhaarAsync(s.TxnId!, b.Otp!, mobile));
        s.TxnId = r.TxnId; s.XToken = r.XToken; s.Profile = r.Profile; s.Mobile = mobile; s.MobileVerified = r.MobileVerified;
        s.AddressSet = !r.IsNew && !string.IsNullOrEmpty(r.Profile.AbhaAddress);
        if (!s.MobileVerified)
        {
            var o = await Run("enrol.mobile-otp", user, () => _gw.EnrolMobileOtpAsync(s.TxnId!, mobile));
            s.TxnId = o.TxnId;
            var st = await Finish(s, "VERIFY_MOBILE", (r.IsNew ? "ABHA created. " : "This Aadhaar already has an ABHA. ") + (o.Message ?? $"OTP sent to {Mask(mobile)}"));
            st.IsNew = r.IsNew; return st;
        }
        var next = await AfterMobile(s, user, r.Message);
        next.IsNew = r.IsNew;
        return next;
    }

    public async Task<AbhaStep> EnrolMobileAgainAsync(AbhaMobile b, string user)
    {
        var s = Get(b.Sid, user);
        var mobile = D(b.Mobile);
        if (mobile.Length != 10 || mobile[0] < '6') throw new AbdmError("Enter a 10-digit mobile number", 400, "mobile");
        var o = await Run("enrol.mobile-otp", user, () => _gw.EnrolMobileOtpAsync(s.TxnId!, mobile));
        s.TxnId = o.TxnId; s.Mobile = mobile;
        return await Finish(s, "VERIFY_MOBILE", o.Message ?? $"OTP sent to {Mask(mobile)}");
    }

    public async Task<AbhaStep> EnrolMobileVerifyAsync(AbhaOtp b, string user)
    {
        var s = Get(b.Sid, user);
        if (!Otp6.IsMatch(b.Otp ?? "")) throw new AbdmError("Enter the 6-digit OTP", 400, "otp");
        var r = await Run("enrol.mobile-verify", user, () => _gw.EnrolMobileVerifyAsync(s.TxnId!, b.Otp!));
        s.TxnId = r.TxnId; s.MobileVerified = true;
        if (s.Profile is not null) s.Profile.Mobile = s.Mobile;
        return await AfterMobile(s, user, r.Message);
    }

    private async Task<AbhaStep> AfterMobile(Session s, string user, string? message)
    {
        if (s.AddressSet) return await Done(s, user, message ?? "ABHA found");
        List<string> sug;
        try { sug = await Run("enrol.suggestions", user, () => _gw.SuggestionsAsync(s.TxnId!)); }
        catch (AbdmError) { sug = new(); }      // the user can still type an address
        var st = await Finish(s, "CHOOSE_ADDRESS", message);
        st.Suggestions = sug;
        return st;
    }

    public async Task<AbhaStep> EnrolAddressAsync(AbhaAddressPick b, string user)
    {
        var s = Get(b.Sid, user);
        var a = (b.Address ?? "").Trim().ToLowerInvariant();
        var at = a.IndexOf('@'); if (at >= 0) a = a[..at];
        if (!Regex.IsMatch(a, "^[a-z0-9][a-z0-9._]{2,30}[a-z0-9]$") || a.Contains("..") || a.Contains("__"))
            throw new AbdmError("ABHA address: 4 to 32 letters or digits, may contain one dot or underscore, not at the start or end", 400, "address");
        var full = await Run("enrol.address", user, () => _gw.SetAddressAsync(s.TxnId!, a));
        s.AddressSet = true;
        if (s.Profile is not null) { s.Profile.AbhaAddress = full.Contains('@') ? full : $"{full}@{_o.AddressSuffix}"; s.Profile.AbhaAddresses = new() { s.Profile.AbhaAddress }; }
        return await Done(s, user, "ABHA address created");
    }

    // ---------------- verify an existing ABHA ----------------
    public async Task<AbhaStep> LoginStartAsync(AbhaStart b, string user)
    {
        var method = (b.Method ?? "mobile").Trim().ToLowerInvariant();
        var v = D(b.Value);
        switch (method)
        {
            case "mobile": if (v.Length != 10 || v[0] < '6') throw new AbdmError("Enter the 10-digit mobile number", 400, "value"); break;
            case "abha-number": if (v.Length != 14) throw new AbdmError("ABHA number has 14 digits", 400, "value"); break;
            case "aadhaar":
                if (b.Consent != true) throw new AbdmError("The patient's consent is needed to use Aadhaar", 400, "consent");
                if (v.Length != 12 || v[0] is '0' or '1') throw new AbdmError("Aadhaar number has 12 digits and does not start with 0 or 1", 400, "value");
                break;
            default: throw new AbdmError("Choose how to find the ABHA: mobile, ABHA number or Aadhaar", 400, "method");
        }
        var s = New(user, "login", method);
        var r = await Run("login.otp." + method, user, () => _gw.LoginOtpAsync(method, method == "abha-number" ? AbdmAbhaGateway.Hyphen(v) : v));
        s.TxnId = r.TxnId;
        return Step(s, "ENTER_OTP", r.Message);
    }

    public async Task<AbhaStep> LoginVerifyAsync(AbhaOtp b, string user)
    {
        var s = Get(b.Sid, user);
        if (s.Flow != "login") throw new AbdmError("Wrong step", 400);
        if (!Otp6.IsMatch(b.Otp ?? "")) throw new AbdmError("Enter the 6-digit OTP", 400, "otp");
        var r = await Run("login.verify." + s.Method, user, () => _gw.LoginVerifyAsync(s.Method, s.TxnId!, b.Otp!));
        s.TxnId = r.TxnId; s.Accounts = r.Accounts;
        if (r.TokenIsT)
        {
            s.TToken = r.Token;
            if (r.Accounts.Count == 0) throw new AbdmError("No ABHA is linked to this mobile number. Create one with Aadhaar.", 400);
            if (r.Accounts.Count == 1) return await PickAsync(s, r.Accounts[0].AbhaNumber!, user);
            var st = await Finish(s, "CHOOSE_ACCOUNT", $"{r.Accounts.Count} ABHAs use this mobile number. Choose the patient's.");
            st.Accounts = r.Accounts;
            return st;
        }
        s.XToken = r.Token;
        return await Done(s, user, r.Message ?? "ABHA verified");
    }

    public async Task<AbhaStep> LoginAccountAsync(AbhaAccountPick b, string user)
    {
        var s = Get(b.Sid, user);
        var n = D(b.AbhaNumber);
        if (!s.Accounts.Any(a => a.AbhaNumber == n)) throw new AbdmError("Choose one of the ABHAs listed", 400);
        return await PickAsync(s, n, user);
    }
    private async Task<AbhaStep> PickAsync(Session s, string abhaNumber, string user)
    {
        s.XToken = await Run("login.user", user, () => _gw.LoginUserAsync(s.TxnId!, abhaNumber, s.TToken!));
        return await Done(s, user, "ABHA verified");
    }

    // ---------------- result, card, link to the patient ----------------
    private async Task<AbhaStep> Done(Session s, string user, string? message)
    {
        if (s.XToken is not null)
        {
            try
            {
                var p = await Run("profile", user, () => _gw.ProfileAsync(s.XToken));
                // keep what enrolment already knew when the profile call leaves it out (e.g. photo, address just set)
                if (s.Profile is not null)
                {
                    p.AbhaAddress ??= s.Profile.AbhaAddress; p.Photo ??= s.Profile.Photo; p.Mobile ??= s.Profile.Mobile;
                    p.Address ??= s.Profile.Address; p.Pin ??= s.Profile.Pin; p.District ??= s.Profile.District; p.State ??= s.Profile.State; p.Dob ??= s.Profile.Dob;
                }
                s.Profile = p;
            }
            catch (AbdmError) when (s.Profile is not null) { /* enrolment already gave the profile */ }
        }
        if (s.Profile?.AbhaNumber is null) throw new AbdmError("ABDM did not return the ABHA details. Try again.", 502);
        return await Finish(s, "DONE", message);
    }

    private async Task<AbhaStep> Finish(Session s, string next, string? message)
    {
        var st = Step(s, next, message);
        if (s.Profile?.AbhaNumber is { } n)
        {
            await using var c = await _db.OpenAsync();
            var hit = await c.QueryFirstOrDefaultAsync<(string Uhid, string Name)>(
                @"SELECT TOP 1 Uhid, CONCAT(FirstName, ' ', LastName) FROM pat.Patient WHERE AbhaNumber = @n AND MergedIntoPatientId IS NULL", new { n });
            if (hit.Uhid is not null) { st.ExistingUhid = hit.Uhid; st.ExistingName = hit.Name; }
        }
        return st;
    }

    private AbhaStep Step(Session s, string next, string? message) => new()
    {
        Sid = s.Id, Next = next, Message = message, Profile = next == "DONE" ? s.Profile : null, Simulator = _o.IsSimulator
    };

    public async Task<(byte[] Bytes, string ContentType)> CardAsync(string sid, string user)
    {
        var s = Get(sid, user);
        if (s.XToken is null) throw new AbdmError("Finish verifying the ABHA first", 400);
        return await Run("card", user, () => _gw.CardAsync(s.XToken));
    }

    /// <summary>After the registration is saved: record that its ABHA was verified with ABDM (by OTP) and by whom.</summary>
    public async Task<object> LinkAsync(AbhaLink b, string user)
    {
        var s = Get(b.Sid, user);
        var n = s.Profile?.AbhaNumber ?? throw new AbdmError("Finish verifying the ABHA first", 400);
        await using var c = await _db.OpenAsync();
        var rows = await c.ExecuteAsync(@"UPDATE pat.Patient SET AbhaVerifiedAt = SYSUTCDATETIME(), AbhaVerifiedBy = @user,
                AbhaAddress = COALESCE(@addr, AbhaAddress)
            WHERE Uhid = @uhid AND AbhaNumber = @n",
            new { uhid = b.Uhid, n, user, addr = s.Profile!.AbhaAddress });
        if (rows == 0) throw new AbdmError("That patient does not have this ABHA number. Save the registration with it first.", 400);
        await Log(c, "link", user, true, null, b.Uhid);
        return new { uhid = b.Uhid, abhaNumber = n, verifiedAt = DateTime.UtcNow };
    }

    // ---------------- every ABDM call is logged (no Aadhaar, OTP or token) ----------------
    private async Task<T> Run<T>(string action, string user, Func<Task<T>> call)
    {
        try
        {
            var r = await call();
            await Log(null, action, user, true, null, null);
            return r;
        }
        catch (AbdmError e)
        {
            await Log(null, action, user, false, e.Message, null, e.Status);
            throw;
        }
    }

    private async Task Log(Microsoft.Data.SqlClient.SqlConnection? c, string action, string user, bool ok, string? message, string? uhid, int? status = null)
    {
        try
        {
            var own = c is null;
            c ??= await _db.OpenAsync();
            await c.ExecuteAsync(@"INSERT abdm.CallLog (Action, Mode, Ok, HttpStatus, Message, Uhid, ByUser)
                VALUES (@action, @mode, @ok, @status, @message, @uhid, @user)",
                new { action, mode = _o.IsSimulator ? "Simulator" : _o.Mode, ok, status, message = message is { Length: > 400 } ? message[..400] : message, uhid, user });
            if (own) await c.DisposeAsync();
        }
        catch (Exception ex) { _log.LogWarning(ex, "Could not log ABDM call {Action}", action); }
    }

    private static string Mask(string mobile) => "******" + mobile[^4..];
}
