using System.Text;
using Hmis.Api.Auth;
using Hmis.Api.Billing;
using Hmis.Api.Data;
using Hmis.Api.Emr;
using Hmis.Api.Endpoints;
using Hmis.Api.Framework;
using Hmis.Api.Lab;
using Hmis.Api.Scm;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Hmis.Api.Staff;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.FileProviders;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);
var cfg = builder.Configuration;

// ---- settings that must be present -------------------------------------------------
string Required(string key, int minLength = 1)
{
    var v = cfg[key];
    if (string.IsNullOrWhiteSpace(v) || v.Length < minLength)
        throw new InvalidOperationException(
            $"Setting '{key}' is missing or too short (needs {minLength}+ characters). " +
            "Set it with an environment variable (e.g. Jwt__Key) or 'dotnet user-secrets set'.");
    return v;
}
var jwtKey = Required("Jwt:Key", 32);
Required("Security:IdHashKey", 32);
Required("ConnectionStrings:Hmis");

// Background jobs (message sending, nursing-form due flags, maintenance schedules). Hosting:BackgroundJobs = false
// switches them off, e.g. on a small free host.
var backgroundJobs = cfg.GetValue("Hosting:BackgroundJobs", true);

// ---- services ----------------------------------------------------------------------
DateOnlyHandler.Register();
builder.Services.AddProblemDetails();
builder.Services.AddSingleton<Db>();
builder.Services.AddSingleton<PasswordHasher>();
builder.Services.AddSingleton<TokenService>();
builder.Services.AddSingleton<IdHasher>();
builder.Services.AddScoped<PatientService>();
builder.Services.AddScoped<PatientImportService>();   // change 079
builder.Services.AddScoped<Hmis.Api.Admin.DataResetService>();   // change 080
builder.Services.AddScoped<Hmis.Api.Hr.HiringService>();   // change 081
builder.Services.AddScoped<Hmis.Api.Hr.CbtService>();      // change 084
builder.Services.AddScoped<Hmis.Api.Hr.HrTimeService>();   // change 100
builder.Services.AddScoped<Hmis.Api.Hr.PayrollService>();   // change 101
builder.Services.AddScoped<Hmis.Api.Hr.HrPeopleService>();   // change 102
builder.Services.AddScoped<Hmis.Api.Patients.PatientRecordsService>();   // change 086
builder.Services.AddScoped<Hmis.Api.Billing.FrontMoneyService>();   // change 087
builder.Services.AddScoped<Hmis.Api.Billing.HealthPlanService>();   // change 090
builder.Services.AddScoped<Hmis.Api.Crm.CrmService>();   // change 107
builder.Services.AddScoped<Hmis.Api.Ot.OtService>();   // change 114
builder.Services.AddScoped<Hmis.Api.Icu.IcuService>();   // change 115
builder.Services.AddScoped<Hmis.Api.Framework.NumberSeries>();   // change 117
Hmis.Api.Framework.NumberSeries.UtcOffsetMinutes = cfg.GetValue("Hospital:UtcOffsetMinutes", 330);
builder.Services.AddScoped<Hmis.Api.Emr.DischargeService>();   // change 091
builder.Services.AddScoped<Hmis.Api.Opd.FrontDeskService>();   // change 088
builder.Services.AddScoped<Hmis.Api.Geo.GeoService>();
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<OpdService>();
builder.Services.AddScoped<StaffService>();
builder.Services.AddScoped<BillingService>();
builder.Services.AddScoped<DataListService>();
builder.Services.AddScoped<FxService>();
builder.Services.AddScoped<ReportService>();
builder.Services.AddScoped<Hmis.Api.Framework.PrintTemplateService>();
builder.Services.AddScoped<Hmis.Api.Framework.DashboardService>();
// Messages (change 038): section "Messaging" of the settings; channels without settings are simulated.
builder.Services.Configure<Hmis.Api.Framework.MessagingOptions>(cfg.GetSection("Messaging"));
builder.Services.AddHttpClient("messaging", h => h.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<Hmis.Api.Framework.MessageSender>();
builder.Services.AddScoped<Hmis.Api.Framework.MessageService>();
if (backgroundJobs) builder.Services.AddHostedService<Hmis.Api.Framework.MessageWorker>();
builder.Services.AddScoped<Hmis.Api.Framework.TaskBoardService>();
builder.Services.AddScoped<Hmis.Api.Emergency.ErService>();
builder.Services.AddScoped<Hmis.Api.Nursing.NursingService>();
builder.Services.AddScoped<Hmis.Api.Nursing.NursingFormService>();
if (backgroundJobs) builder.Services.AddHostedService<Hmis.Api.Nursing.NursingFormSync>();
builder.Services.AddScoped<Hmis.Api.Assets.AssetService>();
builder.Services.AddScoped<Hmis.Api.Assets.MaintService>();
if (backgroundJobs) builder.Services.AddHostedService<Hmis.Api.Assets.MaintWorker>();
builder.Services.AddScoped<EmrService>();
builder.Services.AddScoped<Hmis.Api.Emr.ScribeService>();
builder.Services.AddScoped<Hmis.Api.Emr.DoctorAccessService>();
builder.Services.AddScoped<Hmis.Api.Staff.UserLogService>();
builder.Services.AddScoped<Hmis.Api.Framework.LayoutService>();
builder.Services.AddHttpClient("ai");
builder.Services.AddScoped<LabService>();
builder.Services.AddScoped<Hmis.Api.Reports.MisService>();
builder.Services.AddScoped<Hmis.Api.Radiology.RadService>();
builder.Services.AddScoped<Hmis.Api.BloodBank.BbService>();
builder.Services.AddScoped<Hmis.Api.BloodBank.BbSupportService>();
builder.Services.AddScoped<ScmService>();
builder.Services.AddScoped<Hmis.Api.Org.OrgService>();
builder.Services.AddScoped<Hmis.Api.Ipd.IpdService>();
builder.Services.AddScoped<Hmis.Api.Billing.IpBillingService>();
if (backgroundJobs) builder.Services.AddHostedService<Hmis.Api.Billing.IpChargeWorker>();
// ABDM: section "Abdm" of the settings; Mode Simulator (default), Sandbox or Production.
builder.Services.Configure<Hmis.Api.Abdm.AbdmOptions>(cfg.GetSection("Abdm"));
// Abdm:Proxy: ABDM accepts calls only from servers in India; a server abroad (the demo) sends them through a relay in India.
HttpMessageHandler AbdmHandler(IServiceProvider sp) => Hmis.Api.Abdm.AbdmProxy.Handler(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Hmis.Api.Abdm.AbdmOptions>>().Value);
builder.Services.AddHttpClient<Hmis.Api.Abdm.AbdmAbhaGateway>().ConfigurePrimaryHttpMessageHandler(AbdmHandler);
builder.Services.AddSingleton<Hmis.Api.Abdm.AbhaSimulator>();
builder.Services.AddScoped<Hmis.Api.Abdm.AbhaService>();
// ABDM bridge (change 045): callbacks from the gateway, Scan and Share
builder.Services.AddHttpClient("abdm").ConfigurePrimaryHttpMessageHandler(AbdmHandler);
builder.Services.AddSingleton<Hmis.Api.Abdm.AbdmHie>();
builder.Services.AddSingleton<Hmis.Api.Abdm.GatewaySignature>();
builder.Services.AddSingleton<Hmis.Api.Abdm.AbdmBridge>();
builder.Services.AddScoped<Hmis.Api.Abdm.AbdmShareService>();

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
    o.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
});

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.MapInboundClaims = false;
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = cfg["Jwt:Issuer"],
            ValidateAudience = true,
            ValidAudience = cfg["Jwt:Audience"],
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1),
            NameClaimType = "sub",
            RoleClaimType = "role"
        };
    });

builder.Services.AddAuthorization(o =>
{
    // One policy per permission code; ADMIN passes every check.
    foreach (var p in Permissions.All)
        o.AddPolicy(p, policy => policy.RequireAssertion(ctx =>
            ctx.User.HasClaim("perm", p) || ctx.User.HasClaim("role", "ADMIN")));
    o.AddPolicy(Permissions.OpdAny, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") ||
        ctx.User.HasClaim(cl => cl.Type == "perm" && cl.Value.StartsWith("opd.", StringComparison.Ordinal))));
    o.AddPolicy(Permissions.EmployeesRead, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") || ctx.User.HasClaim("perm", Permissions.MastersEmployees) ||
        ctx.User.HasClaim("perm", Permissions.AdminUsers) || ctx.User.HasClaim("perm", Permissions.OpdMasters) || ctx.User.HasClaim("perm", Permissions.MastersView)));
    o.AddPolicy(Permissions.BillingAny, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") || ctx.User.HasClaim("perm", Permissions.MastersBilling) ||
        ctx.User.HasClaim(cl => cl.Type == "perm" && cl.Value.StartsWith("bill.", StringComparison.Ordinal))));
    o.AddPolicy(Permissions.AbhaUse, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") || ctx.User.HasClaim("perm", Permissions.PatientRegister) || ctx.User.HasClaim("perm", Permissions.PatientEdit)));
    o.AddPolicy(Permissions.PatientsRead, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") || ctx.User.HasClaim("perm", Permissions.PatientView) ||
        ctx.User.HasClaim(cl => cl.Type == "perm" && cl.Value.StartsWith("emr.", StringComparison.Ordinal))));
    o.AddPolicy(Permissions.DocumentsUpload, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") || ctx.User.HasClaim("perm", Permissions.PatientRegister) ||
        ctx.User.HasClaim("perm", Permissions.PatientEdit) || ctx.User.HasClaim("perm", Permissions.EmrWrite)));
    o.AddPolicy(Permissions.DoctorsRead, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") ||
        ctx.User.HasClaim(cl => cl.Type == "perm" && (cl.Value.StartsWith("opd.", StringComparison.Ordinal) || cl.Value.StartsWith("bill.", StringComparison.Ordinal)
            || cl.Value.StartsWith("emr.", StringComparison.Ordinal) || cl.Value == Permissions.MastersBilling))));
    o.AddPolicy(Permissions.ScmAny, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") ||
        ctx.User.HasClaim(cl => cl.Type == "perm" && cl.Value.StartsWith("scm.", StringComparison.Ordinal))));
    o.AddPolicy(Permissions.IpdAny, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") ||
        ctx.User.HasClaim(cl => cl.Type == "perm" && cl.Value.StartsWith("ipd.", StringComparison.Ordinal))));
    o.AddPolicy(Permissions.AdmissionAdvise, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") || ctx.User.HasClaim("perm", Permissions.IpdAdmit) || ctx.User.HasClaim("perm", Permissions.EmrWrite)));
    o.AddPolicy(Permissions.BbAny, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") ||
        ctx.User.HasClaim(cl => cl.Type == "perm" && cl.Value.StartsWith("bb.", StringComparison.Ordinal))));
    o.AddPolicy(Permissions.RadAny, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") ||
        ctx.User.HasClaim(cl => cl.Type == "perm" && cl.Value.StartsWith("rad.", StringComparison.Ordinal))));
    o.AddPolicy(Permissions.LabAny, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") ||
        ctx.User.HasClaim(cl => cl.Type == "perm" && cl.Value.StartsWith("lab.", StringComparison.Ordinal))));
    o.AddPolicy(Permissions.EmrAny, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") ||
        ctx.User.HasClaim(cl => cl.Type == "perm" && cl.Value.StartsWith("emr.", StringComparison.Ordinal))));
    o.AddPolicy(Permissions.FxDesignAny, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") || ctx.User.HasClaim("perm", Permissions.FxFormsDesign) || ctx.User.HasClaim("perm", Permissions.FxMenuDesign) ||
        ctx.User.HasClaim("perm", Permissions.FxReportsDesign) || ctx.User.HasClaim("perm", Permissions.FxDataListsDesign) ||
        ctx.User.HasClaim("perm", Permissions.FxPrintsDesign) || ctx.User.HasClaim("perm", Permissions.FxDashboardsDesign) || ctx.User.HasClaim("perm", Permissions.FxLayoutsDesign)));
    o.AddPolicy(Permissions.ErAny, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") || ctx.User.HasClaim(cl => cl.Type == "perm" && cl.Value.StartsWith("er.", StringComparison.Ordinal))));
    o.AddPolicy(Permissions.NurAny, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") || ctx.User.HasClaim(cl => cl.Type == "perm" && (cl.Value.StartsWith("nur.", StringComparison.Ordinal)
            || cl.Value.StartsWith("emr.", StringComparison.Ordinal) || cl.Value == Permissions.ErClinical))));
    o.AddPolicy(Permissions.IpAccountAny, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") || ctx.User.HasClaim("perm", Permissions.IpBill) || ctx.User.HasClaim("perm", Permissions.IpdAdmit)));
    o.AddPolicy(Permissions.MastersRead, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") || ctx.User.HasClaim("perm", Permissions.AdminUsers) ||
        ctx.User.HasClaim(cl => cl.Type == "perm" && cl.Value.StartsWith("masters.", StringComparison.Ordinal))));
    o.AddPolicy(Permissions.AdviceRead, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") || ctx.User.HasClaim("perm", Permissions.IpdAdmit) || ctx.User.HasClaim("perm", Permissions.EmrWrite) || ctx.User.HasClaim("perm", Permissions.IpdView)));
    o.AddPolicy(Permissions.LabWork, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") || ctx.User.HasClaim(cl => cl.Type == "perm" && cl.Value.StartsWith("lab.", StringComparison.Ordinal) && cl.Value != Permissions.LabView)));
    o.AddPolicy(Permissions.ErWork, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") || ctx.User.HasClaim(cl => cl.Type == "perm" && cl.Value.StartsWith("er.", StringComparison.Ordinal) && cl.Value != Permissions.ErView)));
    o.AddPolicy(Permissions.IpAccountRead, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") || ctx.User.HasClaim("perm", Permissions.IpBill) || ctx.User.HasClaim("perm", Permissions.IpdAdmit)
        || ctx.User.HasClaim("perm", Permissions.IpBillView)));
    o.AddPolicy(Permissions.AssetsRead, policy => policy.RequireAssertion(ctx =>
        ctx.User.HasClaim("role", "ADMIN") ||
        ctx.User.HasClaim(cl => cl.Type == "perm" && (cl.Value.StartsWith("assets.", StringComparison.Ordinal) || cl.Value.StartsWith("mnt.", StringComparison.Ordinal)))));
});

var origins = cfg.GetSection("Cors:Origins").Get<string[]>() ?? Array.Empty<string>();
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
{
    if (origins.Length > 0) p.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod();
}));

var app = builder.Build();

// Database:ApplyScripts = true: the app runs new database\NNN_*.sql scripts itself (hosts without sqlcmd, e.g. MonsterASP).
var dbScripts = cfg.GetValue<bool>("Database:ApplyScripts")
    ? new DbScripts(cfg["ConnectionStrings:Hmis"]!,
        Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, cfg["Database:ScriptsPath"] ?? "database")), app.Logger)
    : null;

// ---- pipeline ----------------------------------------------------------------------
app.UseExceptionHandler();
app.UseStatusCodePages();
if (!app.Environment.IsDevelopment()) app.UseHsts();

// When the server has an https address (Https:Port in the settings, written by deploy\install.ps1), plain http is
// forwarded to it: browsers open the camera (patient photo) only on https. The server itself (localhost) and the
// health check stay on http.
var httpsPort = cfg.GetValue<int?>("Https:Port");
if (httpsPort is > 0)
{
    app.Use(async (ctx, next) =>
    {
        var req = ctx.Request;
        var local = ctx.Connection.RemoteIpAddress is { } ip && System.Net.IPAddress.IsLoopback(ip);
        if (!req.IsHttps && !local && !req.Path.StartsWithSegments("/api/health"))
        {
            var host = httpsPort == 443 ? new HostString(req.Host.Host) : new HostString(req.Host.Host, httpsPort.Value);
            ctx.Response.Redirect($"https://{host}{req.PathBase}{req.Path}{req.QueryString}", permanent: false, preserveMethod: true);
            return;
        }
        await next();
    });
}

// Serve the front-end from the same address as the API, so no CORS set-up is needed.
var frontendPath = cfg["Frontend:Path"];
if (!string.IsNullOrWhiteSpace(frontendPath))
{
    var full = Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, frontendPath));
    if (Directory.Exists(full))
    {
        var files = new PhysicalFileProvider(full);
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = files,
            // Browsers must check for a newer copy each time (a quick 304 when unchanged), so updated screens show without clearing the cache.
            OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache"
        });
        app.Logger.LogInformation("Serving the front-end from {Path}", full);
    }
    else app.Logger.LogWarning("Front-end folder {Path} not found; only the API is served", full);
}

app.UseCors();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/api/health", () => dbScripts is null
    ? Results.Ok(new { status = "ok", time = DateTime.UtcNow })
    : Results.Ok(new { status = dbScripts.Failed ? "database set-up failed" : "ok", time = DateTime.UtcNow, database = dbScripts.Status }));
app.MapAuthEndpoints();
app.MapMasterEndpoints();
app.MapPatientEndpoints();
app.MapDocumentEndpoints();
app.MapOpdEndpoints();
app.MapStaffEndpoints();
app.MapBillingEndpoints();
app.MapFxEndpoints();
app.MapReportEndpoints();
app.MapPrintEndpoints();
app.MapDashboardEndpoints();
app.MapMessageEndpoints();
app.MapAuditEndpoints();
app.MapEmrEndpoints();
app.MapLabEndpoints();
app.MapRadEndpoints();
app.MapBbEndpoints();
app.MapScmEndpoints();
app.MapPurchaseEndpoints();   // change 097
app.MapIpdEndpoints();
app.MapAdmissionEndpoints();
app.MapIpBillingEndpoints();
app.MapGeoEndpoints();
app.MapOrgEndpoints();
app.MapAbdmEndpoints();
app.MapAbdmBridgeEndpoints();
app.MapAssetEndpoints();
app.MapTaskEndpoints();
app.MapHrEndpoints();   // change 081
app.MapHrTimeEndpoints();   // change 100
app.MapPayrollEndpoints();   // change 101
app.MapHrPeopleEndpoints();   // change 102
app.MapPatientRecordEndpoints();   // change 086
app.MapFrontMoneyEndpoints();   // change 087
app.MapHealthPlanEndpoints();   // change 090
app.MapCrmEndpoints();   // change 107
app.MapOtEndpoints();   // change 114
app.MapIcuEndpoints();   // change 115
app.MapNumberSeriesEndpoints();   // change 117
app.MapDischargeEndpoints();   // change 091
app.MapFrontDeskEndpoints();   // change 088
app.MapErEndpoints();
app.MapNursingEndpoints();
app.MapPharmacyEndpoints();
app.MapMisEndpoints();        // change 099

// Give the first administrator a password on first start, if configured.
var hmisDb = app.Services.GetRequiredService<Db>();
var hasher = app.Services.GetRequiredService<PasswordHasher>();
if (dbScripts is null)
    await hmisDb.EnsureAdminPasswordAsync(cfg["Bootstrap:AdminPassword"], hasher, app.Logger);
else
    // After start-up, so a long first set-up does not stop the app from starting; the admin password once the tables exist.
    app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
    {
        await dbScripts.RunAsync(app.Lifetime.ApplicationStopping);
        if (!dbScripts.Failed) await hmisDb.EnsureAdminPasswordAsync(cfg["Bootstrap:AdminPassword"], hasher, app.Logger);
    }));

app.Run();
