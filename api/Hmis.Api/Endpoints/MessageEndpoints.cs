using Hmis.Api.Auth;
using Hmis.Api.Data;
using Hmis.Api.Framework;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Studio › Messages (change 038). All need fx.messages.manage.
///   GET  /api/fx/messages/catalog                  events and their fields, channels (live or simulated)
///   GET  /api/fx/messages/templates   POST /api/fx/messages/templates   PUT /api/fx/messages/templates?id=
///   GET  /api/fx/messages/rules       POST /api/fx/messages/rules       PUT /api/fx/messages/rules?id=
///   POST /api/fx/messages/rules/run?id=            a scheduled report: send it now
///   GET  /api/fx/messages/outbox?status=&amp;channel=&amp;q=&amp;days=&amp;ruleId=
///   POST /api/fx/messages/outbox/retry?id=   POST /api/fx/messages/outbox/cancel?id=
///   POST /api/fx/messages/test                     { templateId, to }: a test message with sample values
/// </summary>
public static class MessageEndpoints
{
    private static async Task<IResult> Run(HttpContext http, Func<ReportService.Caller, Task<IResult>> work)
    {
        var fac = http.User.FacilityId();
        if (fac == 0) return Results.Problem(title: "Your account has no facility. Ask IT to assign one.", statusCode: 403);
        var who = new ReportService.Caller(fac, http.User.Username(),
            http.User.FindAll("role").Select(c => c.Value).ToArray(), http.User.FindAll("perm").Select(c => c.Value).ToArray());
        try { return await work(who); }
        catch (ValidationFailed v) { return Results.ValidationProblem(v.Errors, title: v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message); }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (Forbidden f) { return Results.Problem(title: f.Message, statusCode: 403); }
        catch (OpdConflict x) { return Results.Problem(title: x.Message, statusCode: 409); }
        catch (InvalidOperationException x) { return Results.Problem(title: x.Message, statusCode: 409); }
    }

    public static void MapMessageEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/fx/messages").RequireAuthorization(Permissions.FxMessagesManage);
        g.MapGet("/catalog", (MessageService svc, HttpContext http) => Run(http, _ => Task.FromResult(Results.Ok(svc.Catalog()))));
        g.MapGet("/templates", (MessageService svc, HttpContext http) => Run(http, async _ => Results.Ok(await svc.TemplatesAsync())));
        g.MapPost("/templates", (MessageTemplateDto body, MessageService svc, HttpContext http) => Run(http, async w => Results.Ok(await svc.SaveTemplateAsync(null, body, w.Username))));
        g.MapPut("/templates", (int id, MessageTemplateDto body, MessageService svc, HttpContext http) => Run(http, async w => Results.Ok(await svc.SaveTemplateAsync(id, body, w.Username))));
        g.MapGet("/rules", (MessageService svc, HttpContext http) => Run(http, async _ => Results.Ok(await svc.RulesAsync())));
        g.MapPost("/rules", (MessageRuleDto body, MessageService svc, ReportService rep, HttpContext http) => Run(http, async w => Results.Ok(await svc.SaveRuleAsync(null, body, w.Username, rep, w))));
        g.MapPut("/rules", (int id, MessageRuleDto body, MessageService svc, ReportService rep, HttpContext http) => Run(http, async w => Results.Ok(await svc.SaveRuleAsync(id, body, w.Username, rep, w))));
        g.MapPost("/rules/run", (int id, Db db, IServiceProvider sp, HttpContext http) => Run(http, async _ =>
        {
            await using var c = await db.OpenAsync();
            return Results.Ok(new { result = await MessageWorker.RunScheduleAsync(c, sp, id, http.RequestAborted) });
        }));
        g.MapGet("/outbox", (string? status, string? channel, string? q, int? days, int? ruleId, MessageService svc, HttpContext http) =>
            Run(http, async _ => Results.Ok(await svc.OutboxAsync(status, channel, q, days, ruleId))));
        g.MapPost("/outbox/retry", (long id, MessageService svc, HttpContext http) => Run(http, async w => Results.Ok(await svc.OutboxActionAsync(id, "retry", w.Username))));
        g.MapPost("/outbox/cancel", (long id, MessageService svc, HttpContext http) => Run(http, async w => Results.Ok(await svc.OutboxActionAsync(id, "cancel", w.Username))));
        g.MapPost("/test", (TestSend body, MessageService svc, HttpContext http) => Run(http, async w => Results.Ok(await svc.TestAsync(body, w.Username))));
    }
}
