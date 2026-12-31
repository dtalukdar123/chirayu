namespace Hmis.Api.Abdm;

/// <summary>
/// Settings, section "Abdm" of appsettings (on the server: C:\HMIS\config\appsettings.Production.json).
/// The client secret is never put in the code or the release package.
/// </summary>
public sealed class AbdmOptions
{
    /// <summary>Simulator (default: no ABDM keys needed, fixed test OTP), Sandbox or Production.</summary>
    public string Mode { get; set; } = "Simulator";
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    /// <summary>
    /// Optional relay for servers outside India (ABDM refuses them): an HTTP proxy in India, e.g. "http://203.0.113.10:8888".
    /// Leave empty on a server in India. ProxyUser / ProxyPassword when the proxy asks for a sign-in (keep them in the server settings only).
    /// </summary>
    public string? Proxy { get; set; }
    public string? ProxyUser { get; set; }
    public string? ProxyPassword { get; set; }
    /// <summary>Gateway session (access token) address.</summary>
    public string SessionUrl { get; set; } = "https://dev.abdm.gov.in/api/hiecm/gateway/v3/sessions";
    /// <summary>ABHA V3 base address (enrolment, login, profile, card).</summary>
    public string AbhaBaseUrl { get; set; } = "https://abhasbx.abdm.gov.in/abha/api/v3";
    /// <summary>Consent manager id sent as X-CM-ID: sbx in the sandbox, abdm in production.</summary>
    public string CmId { get; set; } = "sbx";
    /// <summary>Suffix of ABHA addresses: sbx in the sandbox, abdm in production.</summary>
    public string AddressSuffix { get; set; } = "sbx";
    /// <summary>Header name carrying the transaction id on the ABHA address suggestion call.</summary>
    public string SuggestionTxnHeader { get; set; } = "Transaction_Id";
    public int TimeoutSeconds { get; set; } = 30;

    // ---------------- the bridge: ABDM's gateway (HIE-CM) calls the HMIS back (change 045) ----------------
    /// <summary>The hospital's Health Facility Registry ID (HFR ID). ABDM uses it as the HIP ID (X-HIP-ID).</summary>
    public string? HipId { get; set; }
    public string? HipName { get; set; }
    /// <summary>The HMIS address ABDM calls back, reachable from the internet over HTTPS, ending in /abdm-bridge,
    /// e.g. https://abdm.jmchrc.in/abdm-bridge. Registered with ABDM from Masters > ABDM set-up.</summary>
    public string? BridgeUrl { get; set; }
    /// <summary>Base address of the gateway's HIE-CM APIs (callbacks such as on-share go to it).</summary>
    public string GatewayBaseUrl { get; set; } = "https://dev.abdm.gov.in/api/hiecm";
    /// <summary>The gateway's public keys (JWKS), to check that a callback really comes from ABDM.</summary>
    public string CertsUrl { get; set; } = "https://dev.abdm.gov.in/api/hiecm/gateway/v3/certs";
    /// <summary>Where the bridge URL is registered for the client ID (PATCH { url }).</summary>
    public string BridgeRegisterUrl { get; set; } = "https://dev.abdm.gov.in/api/hiecm/gateway/v3/bridge/url";
    /// <summary>Where the facility (HIP) is attached to the bridge (POST, see AbdmBridge.RegisterHipAsync).</summary>
    public string HipRegisterUrl { get; set; } = "https://dev.abdm.gov.in/api/hiecm/gateway/v3/bridge-service/serviceId";
    /// <summary>Path (under GatewayBaseUrl) of the answer to a Scan and Share.</summary>
    public string OnSharePath { get; set; } = "/patient-share/v3/on-share";
    /// <summary>Check the gateway's signature on every callback (always on in Sandbox and Production unless switched off here for a test).</summary>
    public bool VerifyCallbacks { get; set; } = true;
    /// <summary>How long a Scan and Share token stays valid (seconds), and how soon the same ABHA scanning again gets the same token (minutes).</summary>
    public int ShareTokenSeconds { get; set; } = 1800;
    public int ShareRepeatMinutes { get; set; } = 30;
    /// <summary>The hospital's public web address (e.g. https://hmis.jmchrc.in), for the details link sent to a patient after Scan and Share.
    /// Empty: the address of BridgeUrl is used.</summary>
    public string? PublicSiteUrl { get; set; }

    public bool IsSimulator => !string.Equals(Mode, "Sandbox", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(Mode, "Production", StringComparison.OrdinalIgnoreCase);
}

/// <summary>An ABHA as the HMIS uses it, whatever shape ABDM sent it in.</summary>
public sealed class AbhaProfile
{
    public string? AbhaNumber { get; set; }          // 14 digits
    public string? AbhaAddress { get; set; }         // preferred, e.g. ravi.kumar@sbx
    public List<string> AbhaAddresses { get; set; } = new();
    public string? FirstName { get; set; }
    public string? MiddleName { get; set; }
    public string? LastName { get; set; }
    public string? Name { get; set; }
    public string? Gender { get; set; }              // M, F, O (ABDM "O" = others), T
    public string? Dob { get; set; }                 // yyyy-MM-dd when day and month are known
    public int? YearOfBirth { get; set; }
    public string? Mobile { get; set; }
    public string? Email { get; set; }
    public string? Address { get; set; }
    public string? Pin { get; set; }
    public string? District { get; set; }
    public string? State { get; set; }
    public string? Photo { get; set; }               // data:image/jpeg;base64,...
    public string? Status { get; set; }              // ACTIVE ...
    public bool? KycVerified { get; set; }
}

/// <summary>What the browser gets back from each step. Sid is the HMIS's own key to the ABDM transaction (tokens stay on the server).</summary>
public sealed class AbhaStep
{
    public string Sid { get; set; } = "";
    public string? Message { get; set; }
    /// <summary>Next step: ENTER_OTP, VERIFY_MOBILE, CHOOSE_ADDRESS, CHOOSE_ACCOUNT, DONE.</summary>
    public string Next { get; set; } = "";
    public bool IsNew { get; set; }
    public List<string>? Suggestions { get; set; }
    public List<AbhaProfile>? Accounts { get; set; }
    public AbhaProfile? Profile { get; set; }
    /// <summary>UHID of the patient already registered with this ABHA number, if any.</summary>
    public string? ExistingUhid { get; set; }
    public string? ExistingName { get; set; }
    public bool Simulator { get; set; }
}

public sealed record AbhaStart(string? Value, string? Method, bool? Consent);
public sealed record AbhaOtp(string Sid, string? Otp, string? Mobile);
public sealed record AbhaMobile(string Sid, string? Mobile);
public sealed record AbhaAddressPick(string Sid, string? Address);
public sealed record AbhaAccountPick(string Sid, string? AbhaNumber);
public sealed record AbhaLink(string Sid, string? Uhid);

/// <summary>A refusal or failure to show the user (ABDM's own message where it gave one).</summary>
public sealed class AbdmError : Exception
{
    public int Status { get; }
    public string? Field { get; }
    public AbdmError(string message, int status = 400, string? field = null) : base(message) { Status = status; Field = field; }
}

/// <summary>The HTTP handler for calls to ABDM: direct, or through Abdm:Proxy (a relay in India).</summary>
public static class AbdmProxy
{
    public static HttpMessageHandler Handler(AbdmOptions o)
    {
        var h = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        if (!string.IsNullOrWhiteSpace(o.Proxy))
        {
            var p = new System.Net.WebProxy(new Uri(o.Proxy.Trim()));
            if (!string.IsNullOrEmpty(o.ProxyUser)) p.Credentials = new System.Net.NetworkCredential(o.ProxyUser, o.ProxyPassword);
            h.Proxy = p; h.UseProxy = true;
        }
        return h;
    }
}
