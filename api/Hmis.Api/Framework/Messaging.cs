using System.Data;
using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Hmis.Api.Framework;

/* =====================================================================================================
   Messages (change 038): templates, rules (events and scheduled reports), the outbox, the providers and
   the background worker that makes and sends messages.

   Provider settings live only in C:\HMIS\config\appsettings.Production.json, section "Messaging" (see README).
   A channel without settings is SIMULATED: messages are written to the outbox but nothing is sent.
   ===================================================================================================== */

public sealed class MessagingOptions
{
    public bool Worker { get; set; } = true;            // run the background sender in this API
    public int PollSeconds { get; set; } = 30;
    public EmailOptions Email { get; set; } = new();
    public HttpChannelOptions Sms { get; set; } = new();
    public WhatsAppOptions WhatsApp { get; set; } = new();

    public sealed class EmailOptions
    {
        public string Host { get; set; } = "";
        public int Port { get; set; } = 587;
        public bool Ssl { get; set; } = true;
        public string User { get; set; } = "";
        public string Password { get; set; } = "";
        public string From { get; set; } = "";
        public string FromName { get; set; } = "";
        public bool Configured => Host.Length > 0 && From.Length > 0;
    }
    /// <summary>A gateway called over HTTP. Placeholders: {to} 91XXXXXXXXXX, {to10}, {text}, {templateId}, {sender}, {params} (JSON array).</summary>
    public class HttpChannelOptions
    {
        public string Url { get; set; } = "";
        public string Method { get; set; } = "POST";
        public string ContentType { get; set; } = "application/json";
        public string Body { get; set; } = "";
        public Dictionary<string, string> Headers { get; set; } = new();
        public string Sender { get; set; } = "";
        public string SuccessContains { get; set; } = "";
        public bool Configured => Url.Length > 0;
    }
    public sealed class WhatsAppOptions : HttpChannelOptions
    {
        public string Provider { get; set; } = "meta";   // meta (WhatsApp Cloud API) or http
        public string ApiVersion { get; set; } = "v20.0";
        public string PhoneNumberId { get; set; } = "";
        public string Token { get; set; } = "";
        public new bool Configured => Provider == "meta" ? PhoneNumberId.Length > 0 && Token.Length > 0 : Url.Length > 0;
    }
}

/// <summary>An event that can send a message, with the fields its templates can use and sample values for tests.</summary>
public sealed record MessageEventInfo(string Code, string Name, string About, IReadOnlyList<string[]> Fields, bool Reminder = false);

public static class MessageEvents
{
    private static readonly string[][] PatientFields =
    {
        new[] { "patientName", "Patient name", "Mr Sample Patient" }, new[] { "firstName", "First name", "Sample" }, new[] { "uhid", "UHID", "JM2611000123" },
        new[] { "mobile", "Mobile", "9876543210" }, new[] { "hospitalName", "Hospital / unit", "JMCHRC" }
    };
    private static IReadOnlyList<string[]> F(params string[][] own) => own.Concat(PatientFields).ToList();

    public static readonly IReadOnlyList<MessageEventInfo> All = new List<MessageEventInfo>
    {
        new("PATIENT_REGISTERED", "Patient registered", "When a new patient is registered.",
            F(new[] { "registeredOn", "Registered on", "23-11-2026" })),
        new("APPOINTMENT_BOOKED", "Appointment booked", "When an appointment is booked (also for callers not yet registered).",
            F(new[] { "doctorName", "Doctor", "Dr Sample Doctor" }, new[] { "department", "Department", "General Medicine" }, new[] { "apptDate", "Date", "24-11-2026" }, new[] { "apptTime", "Time", "10:30 AM" })),
        new("APPOINTMENT_REMINDER", "Appointment reminder", "A set time before a booked appointment (e.g. 24 hours or 2 hours).",
            F(new[] { "doctorName", "Doctor", "Dr Sample Doctor" }, new[] { "department", "Department", "General Medicine" }, new[] { "apptDate", "Date", "24-11-2026" }, new[] { "apptTime", "Time", "10:30 AM" }), Reminder: true),
        new("BILL_CREATED", "OP bill made", "When an OP bill is made.",
            F(new[] { "billNo", "Bill no.", "OPB/26-27/000123" }, new[] { "billDate", "Bill date", "23-11-2026" }, new[] { "netAmount", "Net amount", "1,100.00" },
              new[] { "paidAmount", "Paid", "1,100.00" }, new[] { "dueAmount", "Due", "0.00" })),
        new("LAB_REPORT_READY", "Lab report ready", "When every test on a sample is verified.",
            F(new[] { "sampleNo", "Sample no.", "S2611230045" }, new[] { "tests", "Tests", "Complete blood count, Blood sugar (fasting)" }, new[] { "reportedAt", "Reported", "23-11-2026 13:05" })),
        new("ADMITTED", "Patient admitted", "When a patient is admitted.",
            F(new[] { "ipNo", "IP number", "IP000123" }, new[] { "admittedAt", "Admitted on", "23-11-2026 11:40" }, new[] { "doctorName", "Consultant", "Dr Sample Doctor" }, new[] { "department", "Department", "General Medicine" }))
    };
    public static readonly string[][] ScheduleFields =
    {
        new[] { "reportName", "Report name", "Collections by month" }, new[] { "from", "From", "01-11-2026" }, new[] { "to", "To", "23-11-2026" },
        new[] { "rows", "Number of rows", "12" }, new[] { "hospitalName", "Hospital / unit", "JMCHRC" }
    };
    public static MessageEventInfo? Find(string? code) => All.FirstOrDefault(e => e.Code == code);

    /// <summary>
    /// New records since the rule last looked (or, for reminders, appointments now inside the lead time).
    /// Every row: Id, PatientId, Cc, Mobile, Email, CommSms, CommWa, CommEmail, then the event's fields.
    /// </summary>
    public static string Sql(string code) => code switch
    {
        "PATIENT_REGISTERED" => @"SELECT TOP (200) p.PatientId AS Id, p.PatientId, p.MobileCountryCode AS Cc, p.Mobile, p.Email, p.CommSms, p.CommWhatsapp AS CommWa, p.CommEmail,
              FORMAT(DATEADD(minute, @off, p.CreatedAt), 'dd-MM-yyyy') AS registeredOn, " + Pat + @"
            FROM pat.Patient p JOIN core.Facility f ON f.FacilityId = p.FacilityId
           WHERE p.PatientId > @lastId AND p.IsDeceased = 0 AND p.MergedIntoPatientId IS NULL AND (@fac IS NULL OR p.FacilityId = @fac) ORDER BY p.PatientId",
        "APPOINTMENT_BOOKED" or "APPOINTMENT_REMINDER" => @"SELECT TOP (200) a.AppointmentId AS Id, a.PatientId,
              ISNULL(p.MobileCountryCode, '+91') AS Cc, ISNULL(p.Mobile, a.ProvisionalMobile) AS Mobile, p.Email,
              CAST(ISNULL(p.CommSms, 1) AS bit) AS CommSms, CAST(ISNULL(p.CommWhatsapp, 1) AS bit) AS CommWa, CAST(ISNULL(p.CommEmail, 0) AS bit) AS CommEmail,
              'Dr ' + d.FullName AS doctorName, dep.Name AS department, FORMAT(a.ApptDate, 'dd-MM-yyyy') AS apptDate,
              FORMAT(CAST(a.StartTime AS datetime), 'h:mm tt') AS apptTime,
              ISNULL(NULLIF(CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName), ''), a.ProvisionalName) AS patientName,
              ISNULL(p.FirstName, a.ProvisionalName) AS firstName, p.Uhid AS uhid, ISNULL(p.Mobile, a.ProvisionalMobile) AS mobile, f.Name AS hospitalName
            FROM opd.Appointment a JOIN opd.Doctor d ON d.DoctorId = a.DoctorId LEFT JOIN core.Department dep ON dep.DepartmentId = d.DepartmentId
            LEFT JOIN pat.Patient p ON p.PatientId = a.PatientId JOIN core.Facility f ON f.FacilityId = a.FacilityId
           WHERE a.Status = 'BOOKED' AND (@fac IS NULL OR a.FacilityId = @fac) AND " + (code == "APPOINTMENT_BOOKED"
                ? "a.AppointmentId > @lastId ORDER BY a.AppointmentId"
                : @"DATEADD(second, DATEDIFF(second, CAST('00:00' AS time), a.StartTime), CAST(a.ApptDate AS datetime2(0))) > @localNow
                    AND DATEADD(second, DATEDIFF(second, CAST('00:00' AS time), a.StartTime), CAST(a.ApptDate AS datetime2(0))) <= DATEADD(minute, @lead, @localNow)
                    AND a.CreatedAt < DATEADD(minute, -10, SYSUTCDATETIME()) ORDER BY a.ApptDate, a.StartTime"),
        "BILL_CREATED" => @"SELECT TOP (200) b.BillId AS Id, p.PatientId, p.MobileCountryCode AS Cc, p.Mobile, p.Email, p.CommSms, p.CommWhatsapp AS CommWa, p.CommEmail,
              b.BillNo AS billNo, FORMAT(DATEADD(minute, @off, b.BillDate), 'dd-MM-yyyy') AS billDate,
              FORMAT(b.NetAmount, 'N2', 'en-IN') AS netAmount, FORMAT(b.PaidAmount, 'N2', 'en-IN') AS paidAmount, FORMAT(b.DueAmount, 'N2', 'en-IN') AS dueAmount, " + Pat + @"
            FROM bill.Bill b JOIN pat.Patient p ON p.PatientId = b.PatientId JOIN core.Facility f ON f.FacilityId = b.FacilityId
           WHERE b.BillId > @lastId AND (@fac IS NULL OR b.FacilityId = @fac) ORDER BY b.BillId",
        "LAB_REPORT_READY" => @"SELECT TOP (200) s.SampleId AS Id, p.PatientId, p.MobileCountryCode AS Cc, p.Mobile, p.Email, p.CommSms, p.CommWhatsapp AS CommWa, p.CommEmail,
              s.SampleNo AS sampleNo, x.Tests AS tests, FORMAT(DATEADD(minute, @off, x.LastAt), 'dd-MM-yyyy HH:mm') AS reportedAt, x.LastAt AS EventAt, " + Pat + @"
            FROM lab.Sample s JOIN pat.Patient p ON p.PatientId = s.PatientId JOIN core.Facility f ON f.FacilityId = s.FacilityId
            CROSS APPLY (SELECT MAX(o.VerifiedAt) AS LastAt, STRING_AGG(CAST(o.ServiceName AS nvarchar(max)), ', ') AS Tests,
                                SUM(CASE WHEN o.Status <> 'VERIFIED' THEN 1 ELSE 0 END) AS Open_
                           FROM lab.LabOrder o WHERE o.SampleId = s.SampleId AND o.Status <> 'CANCELLED') x
           WHERE x.Open_ = 0 AND x.LastAt > @lastAt AND (@fac IS NULL OR s.FacilityId = @fac) ORDER BY x.LastAt",
        "ADMITTED" => @"SELECT TOP (200) a.AdmissionId AS Id, p.PatientId, p.MobileCountryCode AS Cc, p.Mobile, p.Email, p.CommSms, p.CommWhatsapp AS CommWa, p.CommEmail,
              a.IpNo AS ipNo, FORMAT(DATEADD(minute, @off, a.AdmittedAt), 'dd-MM-yyyy HH:mm') AS admittedAt, 'Dr ' + d.FullName AS doctorName, dep.Name AS department, " + Pat + @"
            FROM ipd.Admission a JOIN pat.Patient p ON p.PatientId = a.PatientId JOIN opd.Doctor d ON d.DoctorId = a.DoctorId
            JOIN core.Department dep ON dep.DepartmentId = a.DepartmentId JOIN core.Facility f ON f.FacilityId = a.FacilityId
           WHERE a.AdmissionId > @lastId AND (@fac IS NULL OR a.FacilityId = @fac) ORDER BY a.AdmissionId",
        _ => throw new ArgumentException("Unknown event " + code)
    };
    private const string Pat = "CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS patientName, p.FirstName AS firstName, p.Uhid AS uhid, p.Mobile AS mobile, f.Name AS hospitalName";

    /// <summary>Where a new rule starts, so it does not message everything that happened before it.</summary>
    public static string StartSql(string code) => code switch
    {
        "PATIENT_REGISTERED" => "SELECT ISNULL(MAX(PatientId), 0) FROM pat.Patient",
        "APPOINTMENT_BOOKED" => "SELECT ISNULL(MAX(AppointmentId), 0) FROM opd.Appointment",
        "BILL_CREATED" => "SELECT ISNULL(MAX(BillId), 0) FROM bill.Bill",
        "ADMITTED" => "SELECT ISNULL(MAX(AdmissionId), 0) FROM ipd.Admission",
        _ => "SELECT CAST(0 AS bigint)"
    };
}

/* ------------------------------------------------------------------------------------------- DTOs */

public sealed class MessageTemplateDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Channel { get; set; } = "SMS";
    public string? EventCode { get; set; }
    public string? Subject { get; set; }
    public string Body { get; set; } = "";
    public string? DltTemplateId { get; set; }
    public string? WaTemplate { get; set; }
    public string? WaLanguage { get; set; }
    public bool Active { get; set; } = true;
    public int Rules { get; set; }
}

public sealed class MessageRuleDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "EVENT";
    public string? EventCode { get; set; }
    public int? LeadMinutes { get; set; }
    public int TemplateId { get; set; }
    public string? TemplateName { get; set; }
    public string? Channel { get; set; }
    public string Recipient { get; set; } = "PATIENT";
    public string? FixedTo { get; set; }
    public string? ReportCode { get; set; }
    public string? RangeKey { get; set; }
    public string? Frequency { get; set; }
    public string? AtTime { get; set; }            // HH:mm, hospital time
    public int? WeekDay { get; set; }
    public int? MonthDay { get; set; }
    public int? FacilityId { get; set; }
    public string? Owner { get; set; }
    public bool Active { get; set; } = true;
    public DateTime? NextRunAt { get; set; }
    public DateTime? LastRunAt { get; set; }
    public string? LastResult { get; set; }
    public int Sent7 { get; set; }
}

public sealed record OutboxRow(long Id, int? RuleId, string? RuleName, string Channel, string ToAddress, string? Subject, string Body, string Status, int Attempts,
    string? LastError, DateTime CreatedAt, DateTime? SentAt, string CreatedBy, string? Uhid, string? AttachmentName);
public sealed record TestSend(int TemplateId, string? To);

/* ------------------------------------------------------------------------------------------- service */

public sealed partial class MessageService
{
    public static readonly string[] Channels = { "EMAIL", "SMS", "WHATSAPP" };
    private static readonly string[] Ranges = { "today", "yesterday", "last7", "last30", "mtd", "lastMonth", "ytd", "lastYear" };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    [GeneratedRegex(@"\{\{\s*([A-Za-z0-9_]+)\s*\}\}")] private static partial Regex Token();
    [GeneratedRegex(@"^[^@\s,;]+@[^@\s,;]+\.[^@\s,;]+$")] private static partial Regex EmailRx();

    private readonly Db _db;
    private readonly MessagingOptions _o;
    private readonly int _off;
    public MessageService(Db db, IOptions<MessagingOptions> o, IConfiguration cfg)
    {
        _db = db; _o = o.Value; _off = cfg.GetValue("Hospital:UtcOffsetMinutes", 330);
    }

    public object Catalog() => new
    {
        events = MessageEvents.All.Select(e => new { e.Code, e.Name, e.About, e.Reminder, fields = e.Fields.Select(f => new[] { f[0], f[1] }) }),
        scheduleFields = MessageEvents.ScheduleFields.Select(f => new[] { f[0], f[1] }),
        channels = new
        {
            EMAIL = _o.Email.Configured ? "live" : "simulated",
            SMS = _o.Sms.Configured ? "live" : "simulated",
            WHATSAPP = _o.WhatsApp.Configured ? "live" : "simulated"
        },
        worker = _o.Worker
    };

    /// <summary>{{field}} → value. Unknown fields become empty.</summary>
    public static string Fill(string? tpl, IReadOnlyDictionary<string, string> f) =>
        Token().Replace(tpl ?? "", m => f.TryGetValue(m.Groups[1].Value, out var v) ? v : "");
    /// <summary>The fields in the order they appear (WhatsApp template parameters {{1}}, {{2}} ...).</summary>
    public static List<string> ParamOrder(string? body) => Token().Matches(body ?? "").Select(m => m.Groups[1].Value).ToList();

    /* ---------------- templates */
    private const string TplSql = @"SELECT t.TemplateId AS Id, t.Code, t.Name, t.Channel, t.EventCode, t.Subject, t.Body, t.DltTemplateId, t.WaTemplate, t.WaLanguage, t.IsActive AS Active,
           (SELECT COUNT(*) FROM fx.MessageRule r WHERE r.TemplateId = t.TemplateId) AS Rules FROM fx.MessageTemplate t";
    public async Task<IEnumerable<MessageTemplateDto>> TemplatesAsync()
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<MessageTemplateDto>(TplSql + " ORDER BY t.Name");
    }
    public async Task<MessageTemplateDto> SaveTemplateAsync(int? id, MessageTemplateDto b, string by)
    {
        var e = new Dictionary<string, string[]>();
        void Bad(string k, string m) => e.TryAdd(k, new[] { m });
        var t = new MessageTemplateDto
        {
            Name = (b.Name ?? "").Trim(), Channel = (b.Channel ?? "").Trim().ToUpperInvariant(), EventCode = string.IsNullOrWhiteSpace(b.EventCode) ? null : b.EventCode.Trim().ToUpperInvariant(),
            Subject = Clean(b.Subject, 200), Body = (b.Body ?? "").Trim(), DltTemplateId = Clean(b.DltTemplateId, 40), WaTemplate = Clean(b.WaTemplate, 100),
            WaLanguage = Clean(b.WaLanguage, 10), Active = b.Active
        };
        if (t.Name.Length is < 2 or > 100) Bad("name", "Enter a name of 2 to 100 characters");
        if (!Channels.Contains(t.Channel)) Bad("channel", "Choose e-mail, SMS or WhatsApp");
        if (t.EventCode is not null && MessageEvents.Find(t.EventCode) is null) Bad("eventCode", "Unknown event");
        if (t.Body.Length is < 2 or > 2000) Bad("body", "Write the message (up to 2000 characters)");
        if (t.Channel == "EMAIL" && t.Subject is null) Bad("subject", "Enter the e-mail subject");
        if (t.Channel == "SMS" && t.Body.Length > 900) Bad("body", "An SMS can be up to 900 characters (6 parts)");
        if (t.Channel != "EMAIL") t.Subject = null;
        if (t.Channel != "SMS") t.DltTemplateId = null;
        if (t.Channel != "WHATSAPP") { t.WaTemplate = null; t.WaLanguage = null; }
        var known = (t.EventCode is null ? MessageEvents.ScheduleFields : MessageEvents.Find(t.EventCode)?.Fields ?? Array.Empty<string[]>()).Select(f => f[0]).ToHashSet();
        var unknown = ParamOrder(t.Body + " " + t.Subject).Where(k => !known.Contains(k)).Distinct().ToList();
        if (unknown.Count > 0)
            Bad("body", "Unknown field(s): " + string.Join(", ", unknown.Select(u => "{{" + u + "}}")));
        if (e.Count > 0) throw new ValidationFailed(e);

        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM fx.MessageTemplate WHERE Name = @Name AND (@id IS NULL OR TemplateId <> @id)", new { t.Name, id }, tx) > 0)
            throw new ValidationFailed(new() { ["name"] = new[] { $"There is already a template called {t.Name}" } });
        var args = new DynamicParameters(t); args.Add("by", by); args.Add("rowId", id);   // not "id"/"code": the template object already has Id and Code
        var isNew = id is null;
        if (id is null)
        {
            var last = await c.ExecuteScalarAsync<int?>("SELECT MAX(TRY_CAST(SUBSTRING(Code, 2, 10) AS int)) FROM fx.MessageTemplate WITH (UPDLOCK, HOLDLOCK)", transaction: tx);
            args.Add("newCode", "M" + ((last ?? 0) + 1).ToString("D4"));
            id = await c.ExecuteScalarAsync<int>(@"INSERT fx.MessageTemplate (Code, Name, Channel, EventCode, Subject, Body, DltTemplateId, WaTemplate, WaLanguage, IsActive, CreatedBy)
                OUTPUT INSERTED.TemplateId VALUES (@newCode, @Name, @Channel, @EventCode, @Subject, @Body, @DltTemplateId, @WaTemplate, @WaLanguage, @Active, @by)", args, tx);
        }
        else
        {
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM fx.MessageTemplate WHERE TemplateId = @id", new { id }, tx) == 0) throw new NotFound("Template not found");
            await c.ExecuteAsync(@"UPDATE fx.MessageTemplate SET Name = @Name, Channel = @Channel, EventCode = @EventCode, Subject = @Subject, Body = @Body, DltTemplateId = @DltTemplateId,
                WaTemplate = @WaTemplate, WaLanguage = @WaLanguage, IsActive = @Active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE TemplateId = @rowId", args, tx);
        }
        await Audit(c, tx, "MessageTemplate", id.Value.ToString(), isNew ? "C" : "U", new { t.Name, t.Channel, t.EventCode, t.Active }, by);
        await tx.CommitAsync();
        return await c.QuerySingleAsync<MessageTemplateDto>(TplSql + " WHERE t.TemplateId = @id", new { id });
    }

    /* ---------------- rules */
    private const string RuleSql = @"SELECT r.RuleId AS Id, r.Name, r.Kind, r.EventCode, r.LeadMinutes, r.TemplateId, t.Name AS TemplateName, t.Channel, r.Recipient, r.FixedTo,
           r.ReportCode, r.RangeKey, r.Frequency, CONVERT(varchar(5), r.AtTime, 108) AS AtTime, CAST(r.WeekDay AS int) AS WeekDay, CAST(r.MonthDay AS int) AS MonthDay,
           r.FacilityId, r.Owner, r.IsActive AS Active, r.NextRunAt, r.LastRunAt, r.LastResult,
           (SELECT COUNT(*) FROM fx.MessageOutbox o WHERE o.RuleId = r.RuleId AND o.Status IN ('SENT', 'SIMULATED') AND o.CreatedAt > DATEADD(day, -7, SYSUTCDATETIME())) AS Sent7
      FROM fx.MessageRule r JOIN fx.MessageTemplate t ON t.TemplateId = r.TemplateId";
    public async Task<IEnumerable<MessageRuleDto>> RulesAsync()
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<MessageRuleDto>(RuleSql + " ORDER BY r.Kind, r.Name");
    }

    public async Task<MessageRuleDto> SaveRuleAsync(int? id, MessageRuleDto b, string by, ReportService reports, ReportService.Caller who)
    {
        var e = new Dictionary<string, string[]>();
        void Bad(string k, string m) => e.TryAdd(k, new[] { m });
        var r = new MessageRuleDto
        {
            Name = (b.Name ?? "").Trim(), Kind = (b.Kind ?? "").Trim().ToUpperInvariant(), EventCode = Clean(b.EventCode, 30)?.ToUpperInvariant(), LeadMinutes = b.LeadMinutes,
            TemplateId = b.TemplateId, Recipient = (b.Recipient ?? "PATIENT").Trim().ToUpperInvariant(), FixedTo = Clean(b.FixedTo, 1000),
            ReportCode = Clean(b.ReportCode, 20)?.ToUpperInvariant(), RangeKey = Clean(b.RangeKey, 20), Frequency = Clean(b.Frequency, 10)?.ToUpperInvariant(),
            AtTime = Clean(b.AtTime, 5), WeekDay = b.WeekDay, MonthDay = b.MonthDay, FacilityId = b.FacilityId, Active = b.Active
        };
        if (r.Name.Length is < 2 or > 100) Bad("name", "Enter a name of 2 to 100 characters");
        if (r.Kind is not ("EVENT" or "SCHEDULE")) Bad("kind", "Choose when it sends");
        await using var c = await _db.OpenAsync();
        var tpl = await c.QuerySingleOrDefaultAsync<MessageTemplateDto>(TplSql + " WHERE t.TemplateId = @TemplateId", new { r.TemplateId });
        if (tpl is null) Bad("templateId", "Choose the message");
        if (r.Kind == "EVENT")
        {
            var ev = MessageEvents.Find(r.EventCode);
            if (ev is null) Bad("eventCode", "Choose the event");
            else if (tpl is not null && tpl.EventCode != r.EventCode) Bad("templateId", $"This message is written for another event; choose one made for “{ev.Name}”");
            if (ev is { Reminder: true } && r.LeadMinutes is not (>= 15 and <= 10080)) Bad("leadMinutes", "Send the reminder 15 minutes to 7 days before");
            if (ev is not { Reminder: true }) r.LeadMinutes = null;
            r.ReportCode = null; r.RangeKey = null; r.Frequency = null; r.AtTime = null; r.WeekDay = null; r.MonthDay = null;
        }
        else if (r.Kind == "SCHEDULE")
        {
            r.EventCode = null; r.LeadMinutes = null; r.Recipient = "FIXED";
            if (tpl is not null && (tpl.Channel != "EMAIL" || tpl.EventCode is not null)) Bad("templateId", "A scheduled report goes by e-mail: choose an e-mail message made for scheduled reports");
            if (r.ReportCode is null) Bad("reportCode", "Choose the report");
            else
            {
                try { await reports.RunInfoAsync(r.ReportCode, who); }
                catch (Exception ex) when (ex is NotFound or Forbidden) { Bad("reportCode", "You cannot run this report, so you cannot schedule it"); }
            }
            if (!Ranges.Contains(r.RangeKey ?? "")) Bad("rangeKey", "Choose the dates");
            if (r.Frequency is not ("DAILY" or "WEEKLY" or "MONTHLY")) Bad("frequency", "Choose how often");
            if (!TimeOnly.TryParseExact(r.AtTime ?? "", "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) Bad("atTime", "Enter the time as HH:mm");
            if (r.Frequency == "WEEKLY" && r.WeekDay is not (>= 1 and <= 7)) Bad("weekDay", "Choose the day of the week");
            if (r.Frequency == "MONTHLY" && r.MonthDay is not (>= 1 and <= 28)) Bad("monthDay", "Choose a day from 1 to 28");
            if (r.Frequency != "WEEKLY") r.WeekDay = null;
            if (r.Frequency != "MONTHLY") r.MonthDay = null;
        }
        if (r.Recipient is not ("PATIENT" or "FIXED")) Bad("recipient", "Choose who gets it");
        var to = SplitTo(r.FixedTo);
        if (r.Recipient == "FIXED")
        {
            if (to.Count == 0) Bad("fixedTo", "Enter at least one recipient");
            else if (to.Count > 30) Bad("fixedTo", "Up to 30 recipients");
            else if (tpl is not null)
            {
                var bad = to.Where(x => tpl.Channel == "EMAIL" ? !EmailRx().IsMatch(x) : Phone(x, "+91") is null).ToList();
                if (bad.Count > 0) Bad("fixedTo", (tpl.Channel == "EMAIL" ? "Not an e-mail address: " : "Not a mobile number: ") + string.Join(", ", bad));
            }
            r.FixedTo = string.Join(", ", to);
        }
        else r.FixedTo = null;
        if (e.Count > 0) throw new ValidationFailed(e);

        await using var tx = await c.BeginTransactionAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM fx.MessageRule WHERE Name = @Name AND (@id IS NULL OR RuleId <> @id)", new { r.Name, id }, tx) > 0)
            throw new ValidationFailed(new() { ["name"] = new[] { $"There is already a rule called {r.Name}" } });
        var next = r.Kind == "SCHEDULE" ? NextRun(r, DateTime.UtcNow) : (DateTime?)null;
        var args = new DynamicParameters(r);
        args.Add("by", by); args.Add("rowId", id); args.Add("next", next);   // not "id": the rule object already has Id
        args.Add("at", r.AtTime is null ? null : TimeSpan.ParseExact(r.AtTime, "hh\\:mm", CultureInfo.InvariantCulture), DbType.Time);
        if (id is null)
        {
            // Start from now: a new rule does not message what happened before it.
            var start = r.EventCode is null ? 0 : await c.ExecuteScalarAsync<long>(MessageEvents.StartSql(r.EventCode), transaction: tx);
            args.Add("lastId", start);
            id = await c.ExecuteScalarAsync<int>(@"INSERT fx.MessageRule (Name, Kind, EventCode, LeadMinutes, TemplateId, Recipient, FixedTo, ReportCode, RangeKey, Frequency, AtTime, WeekDay, MonthDay,
                    FacilityId, Owner, IsActive, LastId, LastAt, NextRunAt, CreatedBy)
                OUTPUT INSERTED.RuleId VALUES (@Name, @Kind, @EventCode, @LeadMinutes, @TemplateId, @Recipient, @FixedTo, @ReportCode, @RangeKey, @Frequency, @at, @WeekDay, @MonthDay,
                    @FacilityId, @by, @Active, @lastId, SYSUTCDATETIME(), @next, @by)", args, tx);
            await Audit(c, tx, "MessageRule", id.Value.ToString(), "C", new { r.Name, r.Kind, r.EventCode, r.TemplateId, r.Recipient, r.FixedTo, r.ReportCode, r.Active }, by);
        }
        else
        {
            var old = await c.QuerySingleOrDefaultAsync<MessageRuleDto>(RuleSql + " WHERE r.RuleId = @id", new { id }, tx) ?? throw new NotFound("Rule not found");
            if (old.EventCode != r.EventCode && r.EventCode is not null)
            {
                args.Add("lastId", await c.ExecuteScalarAsync<long>(MessageEvents.StartSql(r.EventCode), transaction: tx));
                await c.ExecuteAsync("UPDATE fx.MessageRule SET LastId = @lastId, LastAt = SYSUTCDATETIME() WHERE RuleId = @rowId", args, tx);
            }
            // The owner becomes whoever saves it, so a scheduled report never runs with more rights than the last editor.
            await c.ExecuteAsync(@"UPDATE fx.MessageRule SET Name = @Name, Kind = @Kind, EventCode = @EventCode, LeadMinutes = @LeadMinutes, TemplateId = @TemplateId, Recipient = @Recipient,
                    FixedTo = @FixedTo, ReportCode = @ReportCode, RangeKey = @RangeKey, Frequency = @Frequency, AtTime = @at, WeekDay = @WeekDay, MonthDay = @MonthDay,
                    FacilityId = @FacilityId, Owner = @by, IsActive = @Active, NextRunAt = @next, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE RuleId = @rowId", args, tx);
            await Audit(c, tx, "MessageRule", id.Value.ToString(), "U", new { r.Name, r.Kind, r.EventCode, r.TemplateId, r.Recipient, r.FixedTo, r.ReportCode, r.Active }, by);
        }
        await tx.CommitAsync();
        return await c.QuerySingleAsync<MessageRuleDto>(RuleSql + " WHERE r.RuleId = @id", new { id });
    }

    /// <summary>The next time a schedule runs, in UTC.</summary>
    public DateTime? NextRun(MessageRuleDto r, DateTime afterUtc)
    {
        if (r.Frequency is null || !TimeOnly.TryParseExact(r.AtTime ?? "", "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) return null;
        var local = afterUtc.AddMinutes(_off);
        for (var d = DateOnly.FromDateTime(local); d <= DateOnly.FromDateTime(local).AddDays(62); d = d.AddDays(1))
        {
            var when = d.ToDateTime(at);
            if (when <= local) continue;
            var ok = r.Frequency switch
            {
                "DAILY" => true,
                "WEEKLY" => ((int)d.DayOfWeek == 0 ? 7 : (int)d.DayOfWeek) == r.WeekDay,
                "MONTHLY" => d.Day == r.MonthDay,
                _ => false
            };
            if (ok) return DateTime.SpecifyKind(when.AddMinutes(-_off), DateTimeKind.Utc);
        }
        return null;
    }

    /// <summary>A schedule's dates, e.g. yesterday or last month, in hospital time.</summary>
    public (DateOnly From, DateOnly To) RangeDates(string? key)
    {
        var t = DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(_off));
        var fyStart = new DateOnly(t.Month >= 4 ? t.Year : t.Year - 1, 4, 1);
        return key switch
        {
            "today" => (t, t),
            "last7" => (t.AddDays(-6), t),
            "last30" => (t.AddDays(-29), t),
            "mtd" => (new DateOnly(t.Year, t.Month, 1), t),
            "lastMonth" => (new DateOnly(t.Year, t.Month, 1).AddMonths(-1), new DateOnly(t.Year, t.Month, 1).AddDays(-1)),
            "ytd" => (fyStart, t),
            "lastYear" => (fyStart.AddYears(-1), fyStart.AddDays(-1)),
            _ => (t.AddDays(-1), t.AddDays(-1))
        };
    }

    /* ---------------- outbox */
    public async Task<IEnumerable<OutboxRow>> OutboxAsync(string? status, string? channel, string? q, int? days, int? ruleId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<OutboxRow>(@"SELECT TOP (500) o.MessageId AS Id, o.RuleId, r.Name AS RuleName, o.Channel, o.ToAddress, o.Subject,
                LEFT(o.Body, 400) AS Body, o.Status, o.Attempts, o.LastError, o.CreatedAt, o.SentAt, o.CreatedBy, p.Uhid, o.AttachmentName
            FROM fx.MessageOutbox o LEFT JOIN fx.MessageRule r ON r.RuleId = o.RuleId LEFT JOIN pat.Patient p ON p.PatientId = o.PatientId
           WHERE o.CreatedAt > DATEADD(day, -@days, SYSUTCDATETIME()) AND (@status IS NULL OR o.Status = @status) AND (@channel IS NULL OR o.Channel = @channel)
             AND (@ruleId IS NULL OR o.RuleId = @ruleId) AND (@q IS NULL OR o.ToAddress LIKE '%' + @q + '%' OR p.Uhid = @q OR o.Subject LIKE '%' + @q + '%')
           ORDER BY o.MessageId DESC",
            new { status = Clean(status, 10)?.ToUpperInvariant(), channel = Clean(channel, 10)?.ToUpperInvariant(), q = Clean(q, 60), days = Math.Clamp(days ?? 7, 1, 180), ruleId });
    }
    public async Task<object> OutboxActionAsync(long id, string action, string by)
    {
        await using var c = await _db.OpenAsync();
        var n = action == "retry"
            ? await c.ExecuteAsync("UPDATE fx.MessageOutbox SET Status = 'QUEUED', NextTryAt = SYSUTCDATETIME(), LastError = NULL WHERE MessageId = @id AND Status IN ('FAILED', 'CANCELLED')", new { id })
            : await c.ExecuteAsync("UPDATE fx.MessageOutbox SET Status = 'CANCELLED', LastError = CONCAT('Cancelled by ', @by) WHERE MessageId = @id AND Status = 'QUEUED'", new { id, by });
        if (n == 0) throw new OpdConflict(action == "retry" ? "Only failed or cancelled messages can be sent again" : "Only queued messages can be cancelled");
        return new { ok = true };
    }

    /// <summary>Queues a test message with sample values to one address.</summary>
    public async Task<object> TestAsync(TestSend t, string by)
    {
        await using var c = await _db.OpenAsync();
        var tpl = await c.QuerySingleOrDefaultAsync<MessageTemplateDto>(TplSql + " WHERE t.TemplateId = @id", new { id = t.TemplateId }) ?? throw new NotFound("Template not found");
        var to = (t.To ?? "").Trim();
        if (tpl.Channel == "EMAIL" ? !EmailRx().IsMatch(to) : Phone(to, "+91") is null)
            throw new ValidationFailed(new() { ["to"] = new[] { tpl.Channel == "EMAIL" ? "Enter an e-mail address" : "Enter a mobile number" } });
        var fields = (tpl.EventCode is null ? MessageEvents.ScheduleFields : MessageEvents.Find(tpl.EventCode)!.Fields).ToDictionary(f => f[0], f => f[2]);
        await EnqueueAsync(c, null, null, tpl, tpl.Channel == "EMAIL" ? to : Phone(to, "+91")!, null, fields, null, null, null, by);
        return new { queued = true, simulated = !LiveChannel(tpl.Channel) };
    }

    public bool LiveChannel(string ch) => ch switch { "EMAIL" => _o.Email.Configured, "SMS" => _o.Sms.Configured, "WHATSAPP" => _o.WhatsApp.Configured, _ => false };

    /// <summary>Writes one message to the outbox. Returns false when the same rule already made it for this record and recipient.</summary>
    internal static async Task<bool> EnqueueAsync(SqlConnection c, IDbTransaction? tx, int? ruleId, MessageTemplateDto tpl, string to, long? patientId,
        IReadOnlyDictionary<string, string> fields, string? dedupe, string? extraHtml, (byte[] Data, string Name)? attachment, string by)
    {
        var body = Fill(tpl.Body, fields);
        var subject = tpl.Channel == "EMAIL" ? Fill(tpl.Subject, fields) : null;
        string? html = null;
        if (tpl.Channel == "EMAIL")
            html = "<div style=\"font:14px/1.5 Arial,sans-serif;color:#111\">" + string.Join("", body.Split('\n').Select(l => WebUtility.HtmlEncode(l) + "<br>")) + "</div>" + (extraHtml ?? "");
        var pars = tpl.Channel == "WHATSAPP" ? JsonSerializer.Serialize(ParamOrder(tpl.Body).Select(k => fields.TryGetValue(k, out var v) ? v : "")) : null;
        try
        {
            await c.ExecuteAsync(@"INSERT fx.MessageOutbox (RuleId, TemplateId, Channel, ToAddress, PatientId, Subject, Body, HtmlBody, Params, Attachment, AttachmentName, DedupeKey, CreatedBy)
                VALUES (@ruleId, @tid, @ch, @to, @patientId, @subject, @body, @html, @pars, @att, @attName, @dedupe, @by)",
                new { ruleId, tid = tpl.Id, ch = tpl.Channel, to, patientId, subject, body, html, pars, att = attachment?.Data, attName = attachment?.Name,
                      dedupe = dedupe is null ? null : dedupe + ":" + to, by }, tx);
            return true;
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627) { return false; }
    }

    /// <summary>+91 9876543210 → "+919876543210"; null when it is not a mobile number.</summary>
    public static string? Phone(string? number, string? cc)
    {
        var raw = (number ?? "").Trim();
        var digits = new string(raw.Where(char.IsDigit).ToArray());
        if (raw.StartsWith('+')) return digits.Length is >= 8 and <= 15 ? "+" + digits : null;
        var code = new string((cc ?? "+91").Where(char.IsDigit).ToArray());
        if (code == "91")
        {
            if (digits.Length == 12 && digits.StartsWith("91")) digits = digits[2..];
            if (digits.Length == 11 && digits.StartsWith('0')) digits = digits[1..];
            return Regex.IsMatch(digits, "^[6-9][0-9]{9}$") ? "+91" + digits : null;
        }
        return digits.Length is >= 6 and <= 13 ? "+" + code + digits : null;
    }
    public static List<string> SplitTo(string? s) => (s ?? "").Split(new[] { ',', ';', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }

    private static Task Audit(SqlConnection c, IDbTransaction tx, string entity, string key, string action, object newV, string by) =>
        c.ExecuteAsync("INSERT audit.ChangeLog (EntityName, EntityKey, Action, NewValues, ChangedBy) VALUES (@entity, @key, @action, @json, @by)",
            new { entity, key, action, json = JsonSerializer.Serialize(newV, Json), by }, tx);
}

/* ------------------------------------------------------------------------------------------- providers */

public sealed class MessageSender
{
    private readonly MessagingOptions _o;
    private readonly IHttpClientFactory _http;
    public MessageSender(IOptions<MessagingOptions> o, IHttpClientFactory http) { _o = o.Value; _http = http; }

    public sealed class Item
    {
        public long Id { get; set; }
        public string Channel { get; set; } = "";
        public string ToAddress { get; set; } = "";
        public string? Subject { get; set; }
        public string Body { get; set; } = "";
        public string? HtmlBody { get; set; }
        public string? Params { get; set; }
        public byte[]? Attachment { get; set; }
        public string? AttachmentName { get; set; }
        public string? DltTemplateId { get; set; }
        public string? WaTemplate { get; set; }
        public string? WaLanguage { get; set; }
        public int? Tid { get; set; }
    }

    /// <summary>Sends one message. Returns (simulated, provider reference); throws on failure.</summary>
    public async Task<(bool Simulated, string? Ref)> SendAsync(Item m, CancellationToken ct)
    {
        switch (m.Channel)
        {
            case "EMAIL":
            {
                var o = _o.Email;
                if (!o.Configured) return (true, null);
                using var mail = new MailMessage { From = new MailAddress(o.From, string.IsNullOrWhiteSpace(o.FromName) ? null : o.FromName), Subject = m.Subject ?? "",
                    Body = m.HtmlBody ?? m.Body, IsBodyHtml = m.HtmlBody is not null, BodyEncoding = Encoding.UTF8, SubjectEncoding = Encoding.UTF8 };
                mail.To.Add(m.ToAddress);
                if (m.Attachment is { Length: > 0 }) mail.Attachments.Add(new Attachment(new MemoryStream(m.Attachment), m.AttachmentName ?? "report.csv", "text/csv"));
                using var smtp = new SmtpClient(o.Host, o.Port) { EnableSsl = o.Ssl, DeliveryMethod = SmtpDeliveryMethod.Network, Timeout = 30000 };
                if (o.User.Length > 0) smtp.Credentials = new NetworkCredential(o.User, o.Password);
                await smtp.SendMailAsync(mail, ct);
                return (false, null);
            }
            case "SMS":
                if (!_o.Sms.Configured) return (true, null);
                return (false, await HttpSendAsync(_o.Sms, m, ct));
            case "WHATSAPP":
            {
                var o = _o.WhatsApp;
                if (!o.Configured) return (true, null);
                if (o.Provider != "meta") return (false, await HttpSendAsync(o, m, ct));
                var to = Digits(m.ToAddress);
                object payload = m.WaTemplate is { Length: > 0 }
                    ? new
                    {
                        messaging_product = "whatsapp", to, type = "template",
                        template = new
                        {
                            name = m.WaTemplate, language = new { code = m.WaLanguage ?? "en" },
                            components = new[] { new { type = "body", parameters = (JsonSerializer.Deserialize<string[]>(m.Params ?? "[]") ?? Array.Empty<string>()).Select(p => new { type = "text", text = p }).ToArray() } }
                        }
                    }
                    : new { messaging_product = "whatsapp", to, type = "text", text = new { body = m.Body } };
                using var req = new HttpRequestMessage(HttpMethod.Post, $"https://graph.facebook.com/{o.ApiVersion}/{o.PhoneNumberId}/messages")
                {
                    Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
                };
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", o.Token);
                var res = await _http.CreateClient("messaging").SendAsync(req, ct);
                var text = await res.Content.ReadAsStringAsync(ct);
                if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"WhatsApp {(int)res.StatusCode}: {Short(text)}");
                try { using var j = JsonDocument.Parse(text); return (false, j.RootElement.GetProperty("messages")[0].GetProperty("id").GetString()); } catch { return (false, null); }
            }
            default: throw new InvalidOperationException("Unknown channel " + m.Channel);
        }
    }

    private async Task<string?> HttpSendAsync(MessagingOptions.HttpChannelOptions o, Item m, CancellationToken ct)
    {
        var json = o.ContentType.Contains("json", StringComparison.OrdinalIgnoreCase);
        var digits = Digits(m.ToAddress);
        var vals = new Dictionary<string, string>
        {
            ["to"] = digits, ["to10"] = digits.Length > 10 ? digits[^10..] : digits, ["text"] = m.Body, ["templateId"] = m.DltTemplateId ?? m.WaTemplate ?? "",
            ["sender"] = o.Sender, ["language"] = m.WaLanguage ?? "en"
        };
        string Put(string tpl, Func<string, string> enc) => Regex.Replace(tpl, @"\{(to|to10|text|templateId|sender|language|params)\}", x =>
            x.Groups[1].Value == "params" ? (json ? (m.Params ?? "[]") : Uri.EscapeDataString(m.Params ?? "[]")) : enc(vals[x.Groups[1].Value]));
        var url = Put(o.Url, Uri.EscapeDataString);
        using var req = new HttpRequestMessage(new HttpMethod(o.Method.ToUpperInvariant()), url);
        if (o.Body.Length > 0 && !o.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
            req.Content = new StringContent(Put(o.Body, json ? (s => JsonSerializer.Serialize(s)[1..^1]) : Uri.EscapeDataString), Encoding.UTF8, o.ContentType);
        foreach (var (k, v) in o.Headers) req.Headers.TryAddWithoutValidation(k, v);
        var res = await _http.CreateClient("messaging").SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"Gateway {(int)res.StatusCode}: {Short(text)}");
        if (o.SuccessContains.Length > 0 && !text.Contains(o.SuccessContains, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Gateway said: " + Short(text));
        return Short(text, 200);
    }
    private static string Digits(string s) => new(s.Where(char.IsDigit).ToArray());
    private static string Short(string s, int n = 300) => s.Length > n ? s[..n] : s;
}

/* ------------------------------------------------------------------------------------------- the worker */

/// <summary>
/// Every PollSeconds: looks for new events, runs scheduled reports that are due, and sends queued messages.
/// Only one API process works at a time (SQL application lock), so the two IIS sites never send twice.
/// </summary>
public sealed class MessageWorker : BackgroundService
{
    private static readonly int[] RetryMinutes = { 1, 5, 30, 120 };
    private readonly IServiceProvider _sp;
    private readonly MessagingOptions _o;
    private readonly ILogger<MessageWorker> _log;
    private readonly int _off;
    public MessageWorker(IServiceProvider sp, IOptions<MessagingOptions> o, ILogger<MessageWorker> log, IConfiguration cfg)
    {
        _sp = sp; _o = o.Value; _log = log; _off = cfg.GetValue("Hospital:UtcOffsetMinutes", 330);
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!_o.Worker) { _log.LogInformation("Messages: the background sender is off (Messaging:Worker = false)."); return; }
        await Task.Delay(TimeSpan.FromSeconds(20), stop);
        while (!stop.IsCancellationRequested)
        {
            try { await CycleAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (SqlException ex) when (ex.Number == 208) { /* database change 038 not run yet */ }
            catch (Exception ex) { _log.LogError(ex, "Messages: cycle failed"); }
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(_o.PollSeconds, 10, 600)), stop);
        }
    }

    private async Task CycleAsync(CancellationToken ct)
    {
        using var scope = _sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Db>();
        await using var c = await db.OpenAsync(ct);
        var got = await c.ExecuteScalarAsync<int>("DECLARE @r int; EXEC @r = sp_getapplock @Resource = 'hmis-messages', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; SELECT @r;");
        if (got < 0) return;
        try
        {
            await EventsAsync(c, scope.ServiceProvider);
            await SchedulesAsync(c, scope.ServiceProvider, ct);
            await SendAsync(c, scope.ServiceProvider.GetRequiredService<MessageSender>(), ct);
        }
        finally { await c.ExecuteAsync("EXEC sp_releaseapplock @Resource = 'hmis-messages', @LockOwner = 'Session'"); }
    }

    private sealed class RuleRow
    {
        public int Id { get; set; }
        public string EventCode { get; set; } = "";
        public int? LeadMinutes { get; set; }
        public int TemplateId { get; set; }
        public string Recipient { get; set; } = "";
        public string? FixedTo { get; set; }
        public int? FacilityId { get; set; }
        public long LastId { get; set; }
        public DateTime? LastAt { get; set; }
    }

    private async Task EventsAsync(SqlConnection c, IServiceProvider sp)
    {
        var rules = (await c.QueryAsync<RuleRow>(@"SELECT RuleId AS Id, EventCode, LeadMinutes, TemplateId, Recipient, FixedTo, FacilityId, ISNULL(LastId, 0) AS LastId, LastAt
            FROM fx.MessageRule WHERE Kind = 'EVENT' AND IsActive = 1")).ToList();
        foreach (var r in rules)
        {
            var tpl = await c.QuerySingleOrDefaultAsync<MessageTemplateDto>(@"SELECT TemplateId AS Id, Code, Name, Channel, EventCode, Subject, Body, DltTemplateId, WaTemplate, WaLanguage, IsActive AS Active
                FROM fx.MessageTemplate WHERE TemplateId = @id AND IsActive = 1", new { id = r.TemplateId });
            if (tpl is null) continue;
            var localNow = DateTime.UtcNow.AddMinutes(_off);
            var rows = (await c.QueryAsync(MessageEvents.Sql(r.EventCode), new { lastId = r.LastId, lastAt = r.LastAt ?? DateTime.UtcNow, fac = r.FacilityId, off = _off, localNow, lead = r.LeadMinutes ?? 0 }))
                .Select(x => (IDictionary<string, object?>)x).ToList();
            if (rows.Count == 0) continue;
            int made = 0, noContact = 0;
            foreach (var row in rows)
            {
                var fields = row.Where(kv => char.IsLower(kv.Key[0])).ToDictionary(kv => kv.Key, kv => Convert.ToString(kv.Value, CultureInfo.InvariantCulture) ?? "");
                var id = Convert.ToInt64(row["Id"]);
                var key = r.EventCode[..3] + id;
                var to = new List<string>();
                if (r.Recipient == "FIXED") to.AddRange(MessageService.SplitTo(r.FixedTo).Select(x => tpl.Channel == "EMAIL" ? x : MessageService.Phone(x, "+91") ?? ""));
                else
                {
                    bool Yes(string k) => row[k] is bool b ? b : Convert.ToInt32(row[k] ?? 0) == 1;
                    var addr = tpl.Channel switch
                    {
                        "EMAIL" => Yes("CommEmail") ? row["Email"] as string : null,
                        "SMS" => Yes("CommSms") ? MessageService.Phone(row["Mobile"] as string, row["Cc"] as string) : null,
                        _ => Yes("CommWa") ? MessageService.Phone(row["Mobile"] as string, row["Cc"] as string) : null
                    };
                    if (string.IsNullOrWhiteSpace(addr)) noContact++; else to.Add(addr.Trim());
                }
                long? pid = row["PatientId"] is null ? null : Convert.ToInt64(row["PatientId"]);
                foreach (var a in to.Where(x => x.Length > 0))
                    if (await MessageService.EnqueueAsync(c, null, r.Id, tpl, a, pid, fields, key, null, null, "system")) made++;
            }
            // Move the bookmark past what was looked at (reminders are kept from repeating by the outbox instead).
            var maxId = rows.Max(x => Convert.ToInt64(x["Id"]));
            var maxAt = r.EventCode == "LAB_REPORT_READY" ? rows.Max(x => (DateTime?)x["EventAt"]) : null;
            await c.ExecuteAsync(@"UPDATE fx.MessageRule SET LastId = CASE WHEN @reminder = 1 THEN LastId ELSE @maxId END, LastAt = ISNULL(@maxAt, LastAt), LastRunAt = SYSUTCDATETIME(),
                    LastResult = @res WHERE RuleId = @id",
                new { id = r.Id, maxId, maxAt, reminder = r.EventCode == "APPOINTMENT_REMINDER" ? 1 : 0,
                      res = $"{made} queued" + (noContact > 0 ? $", {noContact} without consent or {(tpl.Channel == "EMAIL" ? "e-mail" : "mobile")}" : "") });
        }
    }

    private sealed class ScheduleRow
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int TemplateId { get; set; }
        public string? FixedTo { get; set; }
        public string ReportCode { get; set; } = "";
        public string? RangeKey { get; set; }
        public string? Frequency { get; set; }
        public string? AtTime { get; set; }
        public int? WeekDay { get; set; }
        public int? MonthDay { get; set; }
        public int? FacilityId { get; set; }
        public string Owner { get; set; } = "";
    }

    private async Task SchedulesAsync(SqlConnection c, IServiceProvider sp, CancellationToken ct)
    {
        var due = (await c.QueryAsync<ScheduleRow>(@"SELECT RuleId AS Id, Name, TemplateId, FixedTo, ReportCode, RangeKey, Frequency, CONVERT(varchar(5), AtTime, 108) AS AtTime,
                CAST(WeekDay AS int) AS WeekDay, CAST(MonthDay AS int) AS MonthDay, FacilityId, Owner
            FROM fx.MessageRule WHERE Kind = 'SCHEDULE' AND IsActive = 1 AND NextRunAt <= SYSUTCDATETIME()")).ToList();
        var svc = sp.GetRequiredService<MessageService>();
        foreach (var s in due)
        {
            var next = svc.NextRun(new MessageRuleDto { Frequency = s.Frequency, AtTime = s.AtTime, WeekDay = s.WeekDay, MonthDay = s.MonthDay }, DateTime.UtcNow);
            string result;
            try { result = await RunScheduleAsync(c, sp, s.Id, ct); }
            catch (Exception ex) { result = "Failed: " + (ex.Message.Length > 250 ? ex.Message[..250] : ex.Message); _log.LogWarning(ex, "Messages: schedule {Rule} failed", s.Name); }
            await c.ExecuteAsync("UPDATE fx.MessageRule SET NextRunAt = @next, LastRunAt = SYSUTCDATETIME(), LastResult = @result WHERE RuleId = @id", new { id = s.Id, next, result });
        }
    }

    /// <summary>Runs a scheduled report now with its owner's rights and queues the e-mails. Also used by “Send now”.</summary>
    public static async Task<string> RunScheduleAsync(SqlConnection c, IServiceProvider sp, int ruleId, CancellationToken ct)
    {
        var s = await c.QuerySingleOrDefaultAsync<ScheduleRow>(@"SELECT RuleId AS Id, Name, TemplateId, FixedTo, ReportCode, RangeKey, Frequency, FacilityId, Owner
            FROM fx.MessageRule WHERE RuleId = @ruleId AND Kind = 'SCHEDULE'", new { ruleId }) ?? throw new NotFound("Schedule not found");
        var svc = sp.GetRequiredService<MessageService>();
        var reports = sp.GetRequiredService<ReportService>();
        var tpl = await c.QuerySingleOrDefaultAsync<MessageTemplateDto>(@"SELECT TemplateId AS Id, Code, Name, Channel, EventCode, Subject, Body, IsActive AS Active
            FROM fx.MessageTemplate WHERE TemplateId = @id AND IsActive = 1", new { id = s.TemplateId }) ?? throw new InvalidOperationException("The message template is switched off");
        var user = await c.QuerySingleOrDefaultAsync<(int UserId, int? Fac)>("SELECT UserId, DefaultFacilityId FROM sec.AppUser WHERE Username = @Owner AND IsActive = 1", new { s.Owner });
        if (user.UserId == 0) throw new InvalidOperationException($"{s.Owner} (who saved it) is no longer an active user; save the schedule again");
        var roles = (await c.QueryAsync<string>("SELECT r.Code FROM sec.UserRole ur JOIN sec.Role r ON r.RoleId = ur.RoleId WHERE ur.UserId = @UserId", new { user.UserId })).ToArray();
        var perms = (await c.QueryAsync<string>(@"SELECT DISTINCT rp.PermissionCode FROM sec.UserRole ur JOIN sec.RolePermission rp ON rp.RoleId = ur.RoleId WHERE ur.UserId = @UserId", new { user.UserId })).ToArray();
        var who = new ReportService.Caller(s.FacilityId ?? user.Fac ?? 1, s.Owner, roles, perms);
        var (from, to) = svc.RangeDates(s.RangeKey);
        var res = await reports.RunAsync(s.ReportCode, new ReportRunInput(from, to, null, 5000), who);
        var info = await reports.RunInfoAsync(s.ReportCode, who);
        var fac = await c.ExecuteScalarAsync<string>("SELECT Name FROM core.Facility WHERE FacilityId = @f", new { f = who.FacilityId }) ?? "";
        var fields = new Dictionary<string, string>
        {
            ["reportName"] = info.Name, ["from"] = from.ToString("dd-MM-yyyy"), ["to"] = to.ToString("dd-MM-yyyy"), ["rows"] = res.Rows.Count.ToString(), ["hospitalName"] = fac
        };
        var (html, csv) = Tabulate(res);
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmm");
        var made = 0;
        foreach (var a in MessageService.SplitTo(s.FixedTo))
            if (await MessageService.EnqueueAsync(c, null, s.Id, tpl, a, null, fields, "RUN" + stamp, html, (csv, $"{info.Code}_{from:yyyyMMdd}_{to:yyyyMMdd}.csv"), s.Owner)) made++;
        return $"{res.Rows.Count} rows, {made} e-mails queued";
    }

    /// <summary>The report as an HTML table (first 200 rows) for the e-mail, and as CSV (all rows) for the attachment.</summary>
    private static (string Html, byte[] Csv) Tabulate(ReportResult res)
    {
        static string Cell(object? v) => v switch { null => "", DateTime d => d.ToString("dd-MM-yyyy HH:mm"), DateOnly d => d.ToString("dd-MM-yyyy"),
            decimal m => m.ToString("N2", CultureInfo.GetCultureInfo("en-IN")), double f => f.ToString("N2", CultureInfo.GetCultureInfo("en-IN")), _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "" };
        var h = new StringBuilder("<table style=\"border-collapse:collapse;font:13px Arial,sans-serif;margin-top:12px\"><thead><tr>");
        foreach (var col in res.Columns) h.Append("<th style=\"text-align:left;border-bottom:1px solid #999;padding:4px 8px\">").Append(WebUtility.HtmlEncode(col.Label)).Append("</th>");
        h.Append("</tr></thead><tbody>");
        foreach (var row in res.Rows.Take(200))
        {
            h.Append("<tr>");
            for (var i = 0; i < res.Columns.Count; i++)
            {
                var num = res.Columns[i].Type is "number" or "money";
                h.Append("<td style=\"border-bottom:1px solid #e3e3e3;padding:4px 8px;").Append(num ? "text-align:right" : "").Append("\">").Append(WebUtility.HtmlEncode(Cell(row[i]))).Append("</td>");
            }
            h.Append("</tr>");
        }
        h.Append("</tbody></table>");
        if (res.Rows.Count > 200) h.Append($"<p style=\"font:12px Arial;color:#555\">First 200 of {res.Rows.Count} rows. All rows are in the attached file.</p>");
        var csv = new StringBuilder();
        static string Q(string s) => s.Contains(',') || s.Contains('"') || s.Contains('\n') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        csv.AppendLine(string.Join(",", res.Columns.Select(x => Q(x.Label))));
        foreach (var row in res.Rows) csv.AppendLine(string.Join(",", row.Select(v => Q(Cell(v)))));
        return (h.ToString(), Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray());
    }

    private async Task SendAsync(SqlConnection c, MessageSender sender, CancellationToken ct)
    {
        // Messages left half-sent by a stopped process go back in the queue.
        await c.ExecuteAsync("UPDATE fx.MessageOutbox SET Status = 'QUEUED' WHERE Status = 'SENDING' AND NextTryAt < DATEADD(minute, -10, SYSUTCDATETIME())");
        var batch = (await c.QueryAsync<MessageSender.Item>(@"
            UPDATE TOP (25) o SET Status = 'SENDING', Attempts = Attempts + 1, NextTryAt = SYSUTCDATETIME()
            OUTPUT inserted.MessageId AS Id, inserted.Channel, inserted.ToAddress, inserted.Subject, inserted.Body, inserted.HtmlBody, inserted.Params,
                   inserted.Attachment, inserted.AttachmentName, inserted.TemplateId AS Tid
              FROM fx.MessageOutbox o WITH (READPAST, ROWLOCK)
             WHERE o.Status = 'QUEUED' AND o.NextTryAt <= SYSUTCDATETIME()")).ToList();
        if (batch.Count == 0) return;
        var tpls = (await c.QueryAsync<MessageTemplateDto>("SELECT TemplateId AS Id, DltTemplateId, WaTemplate, WaLanguage FROM fx.MessageTemplate")).ToDictionary(t => t.Id);
        foreach (var m in batch)
        {
            if (m.Tid is { } t && tpls.TryGetValue(t, out var tp)) { m.DltTemplateId = tp.DltTemplateId; m.WaTemplate = tp.WaTemplate; m.WaLanguage = tp.WaLanguage; }
            try
            {
                var (sim, rf) = await sender.SendAsync(m, ct);
                await c.ExecuteAsync("UPDATE fx.MessageOutbox SET Status = @st, SentAt = SYSUTCDATETIME(), ProviderRef = @rf, LastError = NULL WHERE MessageId = @Id",
                    new { m.Id, st = sim ? "SIMULATED" : "SENT", rf });
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var attempts = await c.ExecuteScalarAsync<int>("SELECT Attempts FROM fx.MessageOutbox WHERE MessageId = @Id", new { m.Id });
                var err = ex.Message.Length > 900 ? ex.Message[..900] : ex.Message;
                if (attempts > RetryMinutes.Length)
                    await c.ExecuteAsync("UPDATE fx.MessageOutbox SET Status = 'FAILED', LastError = @err WHERE MessageId = @Id", new { m.Id, err });
                else
                    await c.ExecuteAsync("UPDATE fx.MessageOutbox SET Status = 'QUEUED', LastError = @err, NextTryAt = DATEADD(minute, @wait, SYSUTCDATETIME()) WHERE MessageId = @Id",
                        new { m.Id, err, wait = RetryMinutes[attempts - 1] });
            }
        }
    }
}
