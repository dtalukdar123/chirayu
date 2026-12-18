using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Emr;

/// <summary>
/// appsettings "Ai": the AI service the consultation scribe uses (change 074). The key stays on the server.
///   Provider  ANTHROPIC | OPENAI | GEMINI | PRACTICE (no AI: simple pattern matching, for training) | OFF
///   ApiKey    the service's key (keep it in appsettings.Production.json or an environment variable, never in the repository)
///   Model     e.g. claude-sonnet-5-5, gpt-4.1-mini, gemini-2.5-flash (a default is used when empty)
///   BaseUrl   optional: another address for an OpenAI-compatible service
/// </summary>
public sealed class AiOptions
{
    public string Provider { get; set; } = "";
    public string? ApiKey { get; set; }
    public string? Model { get; set; }
    public string? BaseUrl { get; set; }
    public int TimeoutSeconds { get; set; } = 90;

    public string Effective => (Provider ?? "").Trim().ToUpperInvariant() switch
    {
        "ANTHROPIC" or "CLAUDE" when !string.IsNullOrWhiteSpace(ApiKey) => "ANTHROPIC",
        "OPENAI" or "GPT" when !string.IsNullOrWhiteSpace(ApiKey) => "OPENAI",
        "GEMINI" or "GOOGLE" when !string.IsNullOrWhiteSpace(ApiKey) => "GEMINI",
        "OFF" => "OFF",
        _ => "PRACTICE",
    };
    public string ModelName => !string.IsNullOrWhiteSpace(Model) ? Model!.Trim() : Effective switch
    {
        "ANTHROPIC" => "claude-sonnet-5-5", "OPENAI" => "gpt-4.1-mini", "GEMINI" => "gemini-2.5-flash", _ => "",
    };
}

public sealed record ScribeRequest(string? Transcript, string? Language, bool? Consent, string? ConsentNote);

public sealed class ScribeSessionDto
{
    public long Id { get; set; }
    public string ConsentBy { get; set; } = "";
    public DateTime ConsentAt { get; set; }
    public string? ConsentNote { get; set; }
    public string Language { get; set; } = "";
    public string Transcript { get; set; } = "";
    public string Provider { get; set; } = "";
    public string? Model { get; set; }
    public string? Result { get; set; }
    public string? Error { get; set; }
    public int? Seconds { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
}

public sealed class ScribeService
{
    private readonly Db _db;
    private readonly AiOptions _o;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<ScribeService> _log;

    public ScribeService(Db db, IConfiguration cfg, IHttpClientFactory http, ILogger<ScribeService> log)
    {
        _db = db; _http = http; _log = log;
        _o = cfg.GetSection("Ai").Get<AiOptions>() ?? new AiOptions();
    }

    private static ValidationFailed Invalid(string f, string m) => new(new Dictionary<string, string[]> { [f] = new[] { m } });

    public object Status() => new
    {
        provider = _o.Effective, model = _o.ModelName,
        name = _o.Effective switch { "ANTHROPIC" => "Claude (Anthropic)", "OPENAI" => "OpenAI", "GEMINI" => "Google Gemini", "OFF" => "Switched off", _ => "Practice mode (no AI service set up)" },
    };

    public async Task<IEnumerable<ScribeSessionDto>> SessionsAsync(long visitId, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<ScribeSessionDto>(@"SELECT s.SessionId AS Id, s.ConsentBy, s.ConsentAt, s.ConsentNote, s.Language, s.Transcript, s.Provider, s.Model, s.Result, s.Error, s.Seconds, s.CreatedAt, s.CreatedBy
              FROM emr.ScribeSession s JOIN opd.Visit v ON v.VisitId = s.VisitId WHERE s.VisitId = @visitId AND v.FacilityId = @facilityId ORDER BY s.CreatedAt DESC", new { visitId, facilityId });
    }

    /// <summary>Turns the conversation into suggestions for the note. Nothing is written to the note here: the doctor applies what they accept.</summary>
    public async Task<object> FillAsync(long visitId, ScribeRequest b, int facilityId, string by)
    {
        if (_o.Effective == "OFF") throw new OpdConflict("The AI scribe is switched off. Ask IT to set it up (appsettings \"Ai\").");
        if (b.Consent != true) throw Invalid("consent", "Confirm that the patient agreed to the conversation being recorded and sent to the AI service");
        var text = (b.Transcript ?? "").Trim();
        if (text.Length < 20) throw Invalid("transcript", "The conversation is too short. Record it first, or type it in.");
        if (text.Length > 40000) text = text[..40000];
        var lang = Regex.IsMatch(b.Language ?? "", @"^[a-z]{2}-[A-Z]{2}$") ? b.Language! : "en-IN";
        await using var c = await _db.OpenAsync();
        var v = await c.QuerySingleOrDefaultAsync<(string? Gender, DateTime? Dob, string Department)>(@"SELECT p.GenderCode, p.DateOfBirth, d.Name
              FROM opd.Visit v JOIN pat.Patient p ON p.PatientId = v.PatientId JOIN core.Department d ON d.DepartmentId = v.DepartmentId
             WHERE v.VisitId = @visitId AND v.FacilityId = @facilityId", new { visitId, facilityId });
        if (v.Department is null) throw new NotFound("Visit not found");
        var age = v.Dob is { } dob ? (int)((DateTime.Today - dob).TotalDays / 365.25) : (int?)null;
        var ctx = $"Patient: {(age is null ? "age not known" : age + " years")}, {(v.Gender switch { "M" => "male", "F" => "female", _ => "sex not recorded" })}. Department: {v.Department}. Speech recognition language: {lang}.";

        var sw = Stopwatch.StartNew();
        JsonObject? result = null; string? error = null; int? tin = null, tout = null;
        try
        {
            (result, tin, tout) = _o.Effective == "PRACTICE" ? (Practice(text), null, null) : await CallAsync(ctx, text);
            result = Clean(result);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            error = ex is TaskCanceledException ? "The AI service did not answer in time." : ex.Message;
            _log.LogWarning(ex, "AI scribe failed for visit {Visit}", visitId);
        }
        var id = await c.ExecuteScalarAsync<long>(@"INSERT emr.ScribeSession (VisitId, ConsentBy, ConsentAt, ConsentNote, Language, Transcript, Provider, Model, Result, Error, Seconds, InputTokens, OutputTokens, CreatedBy)
              OUTPUT INSERTED.SessionId VALUES (@visitId, @by, SYSUTCDATETIME(), @note, @lang, @text, @prov, @model, @res, @err, @secs, @tin, @tout, @by)",
            new { visitId, by, note = string.IsNullOrWhiteSpace(b.ConsentNote) ? null : b.ConsentNote.Trim()[..Math.Min(200, b.ConsentNote.Trim().Length)], lang, text,
                  prov = _o.Effective, model = _o.Effective == "PRACTICE" ? null : _o.ModelName, res = result?.ToJsonString(), err = error is null ? null : error[..Math.Min(500, error.Length)],
                  secs = (int)Math.Ceiling(sw.Elapsed.TotalSeconds), tin, tout });
        if (error is not null) throw new OpdConflict("The AI service could not read the conversation: " + error + " The conversation is kept; try again, or fill in the note by hand.");
        return new { sessionId = id, provider = _o.Effective, practice = _o.Effective == "PRACTICE", suggestions = result };
    }

    // ------------------------------------------------------------------ the AI services
    private const string Instructions = """
You are a clinical scribe for an outpatient consultation at a hospital in India. You get the text of a conversation
between a doctor and a patient (and sometimes a relative), as heard by speech recognition. It may be in English, Hindi,
Hinglish or Rajasthani/Marwari, in Devanagari or Latin script, with recognition mistakes and no speaker labels.

Write the consultation note in clear English medical style. Rules:
- Use only what was said. Never invent findings, values, doses or diagnoses. Leave a field empty ("" or null) when it was not discussed.
- Vitals: only numbers actually stated (temperature in °F: convert °C to °F; BP as systolic and diastolic; pulse, respiratory rate, SpO2 %, weight kg, height cm).
- complaints: each complaint with its duration, e.g. "Fever x 3 days; dry cough x 2 days".
- history: present illness, past illness, medicines taken, allergies, family and personal history mentioned.
- examination: findings the doctor stated aloud.
- impression: the doctor's stated or clearly implied assessment; diagnoses: the conditions the doctor named, with ICD-10 code when you are sure.
- medicines: only medicines the doctor prescribed, with dose, frequency (OD, BD, TDS, QID, HS, SOS, STAT or as said), days and instruction (e.g. after food).
- investigations: tests the doctor ordered (e.g. CBC, LFT, X-ray chest PA, ECG).
- advice: what the doctor told the patient to do; followUpDays: when to come back, in days.
- transcript: the conversation translated to English, as turns with speaker DOCTOR, PATIENT or ATTENDANT (your best judgement).
- warnings: anything the doctor should double-check (unclear doses, possible recognition errors, allergy mentioned with a prescribed medicine, red-flag symptoms).
Answer with one JSON object only, no other text, in exactly this shape:
{"vitals":{"tempF":null,"pulse":null,"bpSystolic":null,"bpDiastolic":null,"respRate":null,"spO2":null,"weightKg":null,"heightCm":null},
 "complaints":"","history":"","examination":"","impression":"","advice":"","clinicalNotes":"",
 "diagnoses":[{"name":"","icd10":""}],
 "medicines":[{"name":"","dose":"","frequency":"","route":"","days":null,"instruction":""}],
 "investigations":[""],"followUpDays":null,
 "transcript":[{"speaker":"DOCTOR","text":""}],"warnings":[""]}
""";

    private async Task<(JsonObject, int?, int?)> CallAsync(string ctx, string text)
    {
        var http = _http.CreateClient("ai");
        http.Timeout = TimeSpan.FromSeconds(Math.Clamp(_o.TimeoutSeconds, 15, 300));
        var user = ctx + "\n\nConversation:\n" + text;
        HttpRequestMessage req;
        switch (_o.Effective)
        {
            case "ANTHROPIC":
                req = new HttpRequestMessage(HttpMethod.Post, (_o.BaseUrl?.TrimEnd('/') ?? "https://api.anthropic.com") + "/v1/messages")
                {
                    Content = JsonContent(new JsonObject
                    {
                        ["model"] = _o.ModelName, ["max_tokens"] = 4000, ["temperature"] = 0, ["system"] = Instructions,
                        ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = user }),
                    }),
                };
                req.Headers.Add("x-api-key", _o.ApiKey);
                req.Headers.Add("anthropic-version", "2023-06-01");
                break;
            case "OPENAI":
                req = new HttpRequestMessage(HttpMethod.Post, (_o.BaseUrl?.TrimEnd('/') ?? "https://api.openai.com/v1") + "/chat/completions")
                {
                    Content = JsonContent(new JsonObject
                    {
                        ["model"] = _o.ModelName, ["temperature"] = 0, ["response_format"] = new JsonObject { ["type"] = "json_object" },
                        ["messages"] = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = Instructions }, new JsonObject { ["role"] = "user", ["content"] = user }),
                    }),
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _o.ApiKey);
                break;
            default: // GEMINI
                req = new HttpRequestMessage(HttpMethod.Post, (_o.BaseUrl?.TrimEnd('/') ?? "https://generativelanguage.googleapis.com/v1beta") + $"/models/{Uri.EscapeDataString(_o.ModelName)}:generateContent")
                {
                    Content = JsonContent(new JsonObject
                    {
                        ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = Instructions }) },
                        ["contents"] = new JsonArray(new JsonObject { ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["text"] = user }) }),
                        ["generationConfig"] = new JsonObject { ["temperature"] = 0, ["responseMimeType"] = "application/json" },
                    }),
                };
                req.Headers.Add("x-goog-api-key", _o.ApiKey);
                break;
        }
        using var res = await http.SendAsync(req);
        var body = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode)
        {
            var msg = JsonNode.Parse(body.Length > 0 && body.TrimStart().StartsWith('{') ? body : "{}")?["error"] is { } e ? (e["message"]?.ToString() ?? e.ToString()) : body;
            throw new HttpRequestException($"{(int)res.StatusCode}: {(msg.Length > 300 ? msg[..300] : msg)}");
        }
        var j = JsonNode.Parse(body)!;
        string? output; int? tin, tout;
        switch (_o.Effective)
        {
            case "ANTHROPIC":
                output = string.Concat((j["content"]?.AsArray() ?? new JsonArray()).Where(x => x?["type"]?.ToString() == "text").Select(x => x!["text"]!.ToString()));
                tin = (int?)j["usage"]?["input_tokens"]; tout = (int?)j["usage"]?["output_tokens"]; break;
            case "OPENAI":
                output = j["choices"]?[0]?["message"]?["content"]?.ToString();
                tin = (int?)j["usage"]?["prompt_tokens"]; tout = (int?)j["usage"]?["completion_tokens"]; break;
            default:
                output = string.Concat((j["candidates"]?[0]?["content"]?["parts"]?.AsArray() ?? new JsonArray()).Select(x => x?["text"]?.ToString()));
                tin = (int?)j["usageMetadata"]?["promptTokenCount"]; tout = (int?)j["usageMetadata"]?["candidatesTokenCount"]; break;
        }
        return (ParseObject(output), tin, tout);
    }

    private static StringContent JsonContent(JsonObject o) => new(o.ToJsonString(), Encoding.UTF8, "application/json");

    internal static JsonObject ParseObject(string? s)
    {
        s ??= "";
        int a = s.IndexOf('{'), z = s.LastIndexOf('}');
        if (a < 0 || z <= a) throw new InvalidOperationException("The AI service did not answer with a note.");
        return JsonNode.Parse(s[a..(z + 1)]) as JsonObject ?? throw new InvalidOperationException("The AI service did not answer with a note.");
    }

    // ------------------------------------------------------------------ checking what comes back
    private static readonly (string Key, decimal Min, decimal Max)[] VitalRange =
    {
        ("tempF", 90, 110), ("pulse", 20, 250), ("bpSystolic", 50, 260), ("bpDiastolic", 30, 160), ("respRate", 4, 80), ("spO2", 50, 100), ("weightKg", 0.3m, 350), ("heightCm", 25, 250),
    };

    /// <summary>Keeps only the expected fields, in range and of sensible length.</summary>
    internal static JsonObject Clean(JsonObject r)
    {
        static string S(JsonNode? n, int max) { var t = n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : n?.ToString().Trim() ?? ""; return t.Length > max ? t[..max] : t; }
        static decimal? D(JsonNode? n)
        {
            if (n is null) return null;
            if (n is JsonValue v && v.TryGetValue<decimal>(out var d)) return d;
            return decimal.TryParse(Regex.Match(n.ToString(), @"-?\d+(\.\d+)?").Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var x) ? x : null;
        }
        var o = new JsonObject();
        var vit = new JsonObject();
        foreach (var (k, min, max) in VitalRange)
            if (D(r["vitals"]?[k]) is { } d && d >= min && d <= max) vit[k] = d;
        o["vitals"] = vit;
        foreach (var (k, max) in new[] { ("complaints", 2000), ("history", 4000), ("examination", 4000), ("impression", 2000), ("advice", 2000), ("clinicalNotes", 4000) })
            o[k] = S(r[k], max);
        o["diagnoses"] = new JsonArray((r["diagnoses"] as JsonArray ?? new()).OfType<JsonObject>()
            .Select(x => new { name = S(x["name"], 300), icd = S(x["icd10"] ?? x["icd"], 10).ToUpperInvariant() }).Where(x => x.name.Length > 0).Take(15)
            .Select(x => (JsonNode)new JsonObject { ["name"] = x.name, ["icd10"] = Regex.IsMatch(x.icd, @"^[A-Z][0-9]{2}(\.[0-9A-Z]{1,4})?$") ? x.icd : "" }).ToArray());
        o["medicines"] = new JsonArray((r["medicines"] as JsonArray ?? new()).OfType<JsonObject>().Where(x => S(x["name"], 150).Length > 0).Take(25)
            .Select(x => (JsonNode)new JsonObject
            {
                ["name"] = S(x["name"], 150), ["dose"] = S(x["dose"], 40), ["frequency"] = S(x["frequency"], 40), ["route"] = S(x["route"], 30),
                ["days"] = D(x["days"]) is { } dd && dd > 0 && dd <= 365 ? (int)dd : null, ["instruction"] = S(x["instruction"], 120),
            }).ToArray());
        o["investigations"] = new JsonArray((r["investigations"] as JsonArray ?? new()).Select(x => S(x, 150)).Where(x => x.Length > 0).Distinct().Take(25).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
        o["followUpDays"] = D(r["followUpDays"]) is { } f && f >= 1 && f <= 365 ? (int)f : null;
        o["transcript"] = new JsonArray((r["transcript"] as JsonArray ?? new()).OfType<JsonObject>().Take(400)
            .Select(x => new { sp = S(x["speaker"], 12).ToUpperInvariant(), t = S(x["text"], 2000) }).Where(x => x.t.Length > 0)
            .Select(x => (JsonNode)new JsonObject { ["speaker"] = x.sp is "DOCTOR" or "PATIENT" or "ATTENDANT" ? x.sp : "OTHER", ["text"] = x.t }).ToArray());
        o["warnings"] = new JsonArray((r["warnings"] as JsonArray ?? new()).Select(x => S(x, 300)).Where(x => x.Length > 0).Take(15).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
        return o;
    }

    // ------------------------------------------------------------------ practice mode (no AI service): numbers and plain phrases only
    internal static JsonObject Practice(string text)
    {
        var t = " " + Regex.Replace(text, @"\s+", " ") + " ";
        string? M(string pattern) { var m = Regex.Match(t, pattern, RegexOptions.IgnoreCase); return m.Success ? m.Groups[1].Value : null; }
        var vit = new JsonObject();
        var temp = M(@"(?:temp(?:erature)?|बुखार|tapman|तापमान)\D{0,12}(\d{2,3}(?:\.\d)?)");
        if (temp is not null) { var tv = decimal.Parse(temp, CultureInfo.InvariantCulture); vit["tempF"] = tv < 45 ? Math.Round(tv * 9 / 5 + 32, 1) : tv; }
        var bp = Regex.Match(t, @"(?:bp|b\.p\.|blood pressure|बीपी)\D{0,12}(\d{2,3})\s*(?:/|by|over|बटा)\s*(\d{2,3})", RegexOptions.IgnoreCase);
        if (bp.Success) { vit["bpSystolic"] = int.Parse(bp.Groups[1].Value); vit["bpDiastolic"] = int.Parse(bp.Groups[2].Value); }
        foreach (var (k, p) in new[] { ("pulse", @"(?:pulse|heart rate|पल्स|नब्ज)\D{0,10}(\d{2,3})"), ("respRate", @"(?:resp(?:iratory)?(?: rate)?|breathing rate)\D{0,10}(\d{1,2})"),
                                       ("spO2", @"(?:spo2|sp o2|saturation|oxygen|ऑक्सीजन)\D{0,10}(\d{2,3})"), ("weightKg", @"(?:weight|वजन|wajan)\D{0,10}(\d{1,3}(?:\.\d)?)"),
                                       ("heightCm", @"(?:height|लंबाई|कद)\D{0,10}(\d{2,3})") })
            if (M(p) is { } v) vit[k] = decimal.Parse(v, CultureInfo.InvariantCulture);
        var sentences = Regex.Split(text, @"(?<=[.?!।])\s+|\n+").Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        var complaints = sentences.Where(x => Regex.IsMatch(x, @"\b(since|for)\s+(\d+|one|two|three|four|five|a)\s+(day|days|week|weeks|month|months)\b|\d+\s*(दिन|हफ्ते|महीने)", RegexOptions.IgnoreCase));
        var advice = sentences.Where(x => Regex.IsMatch(x, @"^(take|drink|avoid|rest|do not|don't|eat|come back|continue)\b|(लीजिए|पीजिए|आराम|मत\s)", RegexOptions.IgnoreCase));
        var fu = M(@"(?:come back|follow[- ]?up|review)\D{0,15}(\d{1,2})\s*(?:day|days|दिन)");
        var tests = new[] { "CBC", "LFT", "KFT", "RFT", "ECG", "X-ray chest", "HbA1c", "Lipid profile", "Thyroid profile", "Urine routine", "Blood sugar", "USG abdomen", "Dengue", "Malaria", "Widal" }
            .Where(x => t.Contains(x, StringComparison.OrdinalIgnoreCase)).ToArray();
        return new JsonObject
        {
            ["vitals"] = vit, ["complaints"] = string.Join("; ", complaints), ["history"] = "", ["examination"] = "", ["impression"] = "",
            ["advice"] = string.Join(" ", advice), ["clinicalNotes"] = "", ["diagnoses"] = new JsonArray(), ["medicines"] = new JsonArray(),
            ["investigations"] = new JsonArray(tests.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
            ["followUpDays"] = fu is null ? null : int.Parse(fu),
            ["transcript"] = new JsonArray(), ["warnings"] = new JsonArray(JsonValue.Create("Practice mode: no AI service is set up, so only numbers and simple phrases were picked out. Ask IT to set up the AI service (Claude, OpenAI or Gemini) for a full note.")),
        };
    }
}
