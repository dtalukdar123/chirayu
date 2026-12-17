using Hmis.Api.Auth;
using Hmis.Api.BloodBank;
using Hmis.Api.Opd;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Blood centre (change 068).
///   GET  /api/bb/components, PUT /api/bb/components?code=                 components (bb.masters)
///   GET  /api/bb/donors?q=&group=, GET /api/bb/donor?id=, POST/PUT /api/bb/donors[?id=]   (bb.donor)
///   GET  /api/bb/donations?date=&show=OPEN|DAY&q=, GET /api/bb/donation?id=
///   POST /api/bb/donations                     screening: accepted (bag no.) or deferred (bb.donor)
///   POST /api/bb/donations/group?id=, /tti?id= (bb.lab), /notify?id=, /release?id= (bb.mo); GET /api/bb/kits
///   GET  /api/bb/qc/specs, GET /api/bb/qc?year=&month=, GET/POST /api/bb/units/qc?id=, POST /api/bb/units/move?id=
///   POST /api/bb/donations/separate?id=        components (bb.lab)
///   POST /api/bb/donations/discard?id=         (bb.lab)
///   GET  /api/bb/stock, GET /api/bb/units?status=&group=&component=&q=
///   POST /api/bb/units/outside, POST /api/bb/units/discard?id=   (bb.issue)
///   GET  /api/bb/requests?date=&show=&q=, GET /api/bb/request?id=, GET /api/bb/request/units?id=
///   POST /api/bb/requests                      a request made in the blood centre (bb.lab or bb.issue)
///   POST /api/bb/requests/sample?id=, /crossmatch?id= (bb.lab), /issue?id=, /close?id= (bb.issue)
///   POST /api/bb/crossmatch/release?id= (bb.lab), /return?id=, /transfused?id=, /reaction?id= (bb.issue)
///   GET  /api/bb/patient?uhid=                 a patient's transfusions (doctor, ward)
///   GET  /api/bb/counts
/// </summary>
public static class BbEndpoints
{
    private static async Task<IResult> Run(HttpContext http, Func<int, string, Task<object>> work)
    {
        var fac = http.User.FacilityId();
        if (fac == 0) return Results.Problem(title: "Your account has no facility. Ask IT to assign one.", statusCode: 403);
        try { return Results.Ok(await work(fac, http.User.Username())); }
        catch (ValidationFailed v)
        {
            var title = v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message;
            return Results.ValidationProblem(v.Errors, title: title);
        }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (OpdConflict x) { return Results.Problem(title: x.Message, statusCode: 409); }
    }

    private static bool Can(HttpContext h, params string[] perms) => h.User.HasClaim("role", "ADMIN") || perms.Any(p => h.User.HasClaim("perm", p));
    private static IResult Denied() => Results.Problem(title: "You do not have permission for this.", statusCode: 403);

    public static void MapBbEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/api/bb");
        g.MapGet("/components", (BbService s, HttpContext h) => Run(h, async (f, _) => await s.ComponentsAsync(f))).RequireAuthorization(Permissions.BbAny);
        g.MapPut("/components", (string code, BbComponentEdit b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.SaveComponentAsync(code, b, f, by))).RequireAuthorization(Permissions.BbMasters);

        g.MapGet("/donors", (string? q, string? group, BbService s, HttpContext h) => Run(h, async (f, _) => await s.DonorsAsync(f, q, group))).RequireAuthorization(Permissions.BbAny);
        g.MapGet("/donor", (int id, BbService s, HttpContext h) => Run(h, async (f, _) => await s.DonorAsync(id, f))).RequireAuthorization(Permissions.BbAny);
        g.MapPost("/donors", (BbDonorEdit b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.SaveDonorAsync(null, b, f, by))).RequireAuthorization(Permissions.BbDonor);
        g.MapPut("/donors", (int id, BbDonorEdit b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.SaveDonorAsync(id, b, f, by))).RequireAuthorization(Permissions.BbDonor);

        g.MapGet("/donations", (DateOnly? date, string? show, string? q, BbService s, HttpContext h) => Run(h, async (f, _) => await s.DonationsAsync(f, date, show, q))).RequireAuthorization(Permissions.BbAny);
        g.MapGet("/donation", (long id, BbService s, HttpContext h) => Run(h, async (f, _) => await s.DonationAsync(id, f))).RequireAuthorization(Permissions.BbAny);
        g.MapPost("/donations", (BbVisitStart b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.StartVisitAsync(b, f, by))).RequireAuthorization(Permissions.BbDonor);
        g.MapPost("/donations/exam", (long id, BbExam b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.ExamAsync(id, b, f, by))).RequireAuthorization(Permissions.BbMo);
        g.MapPost("/donations/collect", (long id, BbCollect b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.CollectAsync(id, b, f, by))).RequireAuthorization(Permissions.BbDonor);
        g.MapPost("/donations/aftercare", (long id, BbAftercare b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.AftercareAsync(id, b, f, by))).RequireAuthorization(Permissions.BbDonor);
        g.MapGet("/donation/signature", (long id, BbService s, HttpContext h) => Run(h, async (f, _) => await s.SignatureAsync(id, f))).RequireAuthorization(Permissions.BbAny);

        g.MapGet("/questions", (bool? all, BbService s, HttpContext h) => Run(h, async (_, _) => await s.QuestionsAsync(all == true))).RequireAuthorization(Permissions.BbAny);
        g.MapPost("/questions", (string code, BbQuestionEdit b, BbService s, HttpContext h) => Run(h, async (_, by) => await s.SaveQuestionAsync(code, b, by, true))).RequireAuthorization(Permissions.BbMasters);
        g.MapPut("/questions", (string code, BbQuestionEdit b, BbService s, HttpContext h) => Run(h, async (_, by) => await s.SaveQuestionAsync(code, b, by, false))).RequireAuthorization(Permissions.BbMasters);

        g.MapGet("/camps", (string? show, BbService s, HttpContext h) => Run(h, async (f, _) => await s.CampsAsync(f, show))).RequireAuthorization(Permissions.BbAny);
        g.MapPost("/camps", (BbCampEdit b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.SaveCampAsync(null, b, f, by))).RequireAuthorization(Permissions.BbDonor);
        g.MapPut("/camps", (int id, BbCampEdit b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.SaveCampAsync(id, b, f, by))).RequireAuthorization(Permissions.BbDonor);
        g.MapPost("/donations/group", (long id, BbGrouping b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.GroupAsync(id, b, Can(h, Permissions.BbMo), f, by))).RequireAuthorization(Permissions.BbLab);
        g.MapPost("/donations/tti", (long id, BbTti b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.TtiAsync(id, b, f, by))).RequireAuthorization(Permissions.BbLab);
        g.MapPost("/donations/notify", (long id, BbNotify b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.NotifyAsync(id, b, f, by))).RequireAuthorization(Permissions.BbMo);
        g.MapPost("/donations/release", (long id, BbService s, HttpContext h) => Run(h, async (f, by) => await s.ReleaseBagAsync(id, f, by))).RequireAuthorization(Permissions.BbMo);
        g.MapGet("/kits", (BbService s, HttpContext h) => Run(h, async (_, _) => await s.KitsAsync())).RequireAuthorization(Permissions.BbAny);
        g.MapGet("/qc/specs", (BbService s, HttpContext h) => Run(h, async (_, _) => await s.QcSpecsAsync())).RequireAuthorization(Permissions.BbAny);
        g.MapGet("/qc", (int year, int month, BbService s, HttpContext h) => Run(h, async (f, _) => await s.QcMonthAsync(f, year, month))).RequireAuthorization(Permissions.BbAny);
        g.MapGet("/units/qc", (long id, BbService s, HttpContext h) => Run(h, async (_, _) => await s.UnitQcAsync(id))).RequireAuthorization(Permissions.BbAny);
        g.MapPost("/units/qc", (long id, BbQcInput b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.SaveQcAsync(id, b, f, by))).RequireAuthorization(Permissions.BbLab);
        g.MapPost("/units/move", (long id, BbText b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.MoveUnitAsync(id, b, f, by))).RequireAuthorization(Permissions.BbAny);
        g.MapPost("/donations/separate", (long id, BbSeparate b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.SeparateAsync(id, b, f, by))).RequireAuthorization(Permissions.BbLab);
        g.MapPost("/donations/discard", (long id, BbText b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.DiscardDonationAsync(id, b, f, by))).RequireAuthorization(Permissions.BbLab);

        g.MapGet("/stock", (BbService s, HttpContext h) => Run(h, async (f, _) => await s.StockAsync(f))).RequireAuthorization(Permissions.BbAny);
        g.MapGet("/units", (string? status, string? group, string? component, string? q, BbService s, HttpContext h) =>
            Run(h, async (f, _) => await s.UnitsAsync(f, status, group, component, q))).RequireAuthorization(Permissions.BbAny);
        g.MapPost("/units/outside", (BbOutsideUnit b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.AddOutsideUnitAsync(b, f, by))).RequireAuthorization(Permissions.BbIssue);
        g.MapPost("/units/discard", (long id, BbText b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.DiscardUnitAsync(id, b, f, by))).RequireAuthorization(Permissions.BbIssue);

        g.MapGet("/requests", (DateOnly? date, string? show, string? q, BbService s, HttpContext h) => Run(h, async (f, _) => await s.RequestsAsync(f, date, show, q))).RequireAuthorization(Permissions.BbAny);
        g.MapGet("/request", (long id, BbService s, HttpContext h) => Run(h, async (f, _) => await s.RequestAsync(id, f))).RequireAuthorization(Permissions.BbAny);
        g.MapGet("/request/units", (long id, BbService s, HttpContext h) => Run(h, async (f, _) => await s.CandidatesAsync(id, f))).RequireAuthorization(Permissions.BbAny);
        g.MapPost("/requests", (BbRequestInput b, BbService s, HttpContext h) =>
            Can(h, Permissions.BbLab, Permissions.BbIssue) ? Run(h, async (f, by) => await s.CreateRequestAsync(b, f, by)) : Task.FromResult(Denied())).RequireAuthorization(Permissions.BbAny);
        g.MapPost("/requests/receive", (long id, BbReceive b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.ReceiveSampleAsync(id, b, f, by))).RequireAuthorization(Permissions.BbLab);
        g.MapPost("/requests/group", (long id, BbPatientGroup b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.GroupPatientAsync(id, b, Can(h, Permissions.BbMo), f, by))).RequireAuthorization(Permissions.BbLab);
        g.MapPost("/requests/crossmatch", (long id, BbCrossMatchInput b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.CrossMatchAsync(id, b, f, by))).RequireAuthorization(Permissions.BbLab);
        g.MapPost("/requests/issue", (long id, BbIssue b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.IssueAsync(id, b, f, by))).RequireAuthorization(Permissions.BbIssue);
        g.MapPost("/requests/close", (long id, BbText b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.CloseAsync(id, b, f, by))).RequireAuthorization(Permissions.BbIssue);
        g.MapPost("/crossmatch/release", (long id, BbService s, HttpContext h) => Run(h, async (f, by) => await s.ReleaseAsync(id, f, by))).RequireAuthorization(Permissions.BbLab);
        g.MapPost("/crossmatch/return", (long id, BbReturn b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.ReturnAsync(id, b, f, by))).RequireAuthorization(Permissions.BbIssue);
        g.MapPost("/crossmatch/transfused", (long id, BbService s, HttpContext h) => Run(h, async (f, by) => await s.TransfusedAsync(id, f, by))).RequireAuthorization(Permissions.BbIssue);
        g.MapPost("/crossmatch/reaction", (long id, BbWardReaction b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.WardReactionAsync(id, b, f, by))).RequireAuthorization(Permissions.BbIssue);
        g.MapGet("/reactions", (string? show, BbService s, HttpContext h) => Run(h, async (f, _) => await s.ReactionsAsync(f, show))).RequireAuthorization(Permissions.BbAny);
        g.MapPost("/reactions/investigate", (long id, BbInvestigation b, BbService s, HttpContext h) => Run(h, async (f, by) => await s.InvestigateAsync(id, b, f, by))).RequireAuthorization(Permissions.BbMo);

        g.MapGet("/patient", (string uhid, BbService s, HttpContext h) => Run(h, async (f, _) => await s.PatientRequestsAsync(f, uhid))).RequireAuthorization(Permissions.PatientsRead);
        g.MapGet("/counts", (BbService s, HttpContext h) => Run(h, async (f, _) => await s.CountsAsync(f))).RequireAuthorization(Permissions.BbAny);
    }
}
