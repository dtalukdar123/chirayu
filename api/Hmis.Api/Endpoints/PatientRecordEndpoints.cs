using System.Security.Claims;
using Hmis.Api.Auth;
using Hmis.Api.Hr;
using Hmis.Api.Patients;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Front Office patient records (change 086), under /api/patients/records:
///   duplicates, duplicates/not, merge/compare, merge, merges, merge/undo (administrator)
///   death (info), death (record), death/reverse (administrator), deaths (register)
///   family, family/link, family/unlink
///   documents (one patient, removed ones too), documents/register
/// </summary>
public static class PatientRecordEndpoints
{
    private static HrCaller Caller(ClaimsPrincipal u) => new(u.FacilityId(), u.Username(),
        u.FindAll("role").Select(c => c.Value).ToHashSet(StringComparer.Ordinal),
        u.FindAll("perm").Select(c => c.Value).ToHashSet(StringComparer.Ordinal));

    private static async Task<IResult> Run(ClaimsPrincipal u, string[] need, Func<HrCaller, Task<IResult>> work)
    {
        var who = Caller(u);
        if (need.Length > 0 && !need.Any(who.Can)) return Results.Problem(title: "You do not have permission for this.", statusCode: 403);
        try { return await work(who); }
        catch (ValidationFailed v)
        {
            var title = v.Errors.Count == 1 ? v.Errors.Values.First().First() : v.Message;
            return Results.ValidationProblem(v.Errors, title: title);
        }
        catch (NotFound n) { return Results.Problem(title: n.Message, statusCode: 404); }
        catch (Hmis.Api.Hr.Forbidden f) { return Results.Problem(title: f.Message, statusCode: 403); }
    }

    private static readonly string[] Merge = { "patient.merge" };
    private static readonly string[] View = { "patient.view" };
    private static readonly string[] Edit = { "patient.edit", "patient.register" };
    private static readonly string[] Death = { "patient.deceased" };

    public static void MapPatientRecordEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/patients/records").RequireAuthorization();

        g.MapGet("/duplicates", (int? limit, PatientRecordsService s, ClaimsPrincipal u) => Run(u, Merge, async w => Results.Ok(await s.DuplicatesAsync(w, limit ?? 200))));
        g.MapPost("/duplicates/not", (PairInput b, PatientRecordsService s, ClaimsPrincipal u) => Run(u, Merge, async w => { await s.NotDuplicateAsync(w, b); return Results.NoContent(); }));
        g.MapGet("/merge/compare", (string? kept, string? dup, PatientRecordsService s, ClaimsPrincipal u) => Run(u, Merge, async w => Results.Ok(await s.ComparePairAsync(w, kept, dup))));
        g.MapPost("/merge", (MergeInput b, PatientRecordsService s, ClaimsPrincipal u) => Run(u, Merge, async w => Results.Ok(await s.MergeAsync(w, b))));
        g.MapGet("/merges", (string? q, PatientRecordsService s, ClaimsPrincipal u) => Run(u, Merge, async w => Results.Ok(await s.MergesAsync(w, q))));
        g.MapPost("/merge/undo", (int id, UndoInput b, PatientRecordsService s, ClaimsPrincipal u) => Run(u, Merge, async w => Results.Ok(await s.UndoAsync(w, id, b))));

        g.MapGet("/death", (string? uhid, PatientRecordsService s, ClaimsPrincipal u) => Run(u, View, async w => Results.Ok(await s.DeathInfoAsync(w, uhid))));
        g.MapPost("/death", (DeathInput b, PatientRecordsService s, ClaimsPrincipal u) => Run(u, Death, async w => Results.Ok(await s.RecordDeathAsync(w, b))));
        g.MapPost("/death/reverse", (int id, UndoInput b, PatientRecordsService s, ClaimsPrincipal u) => Run(u, Death, async w => { await s.ReverseDeathAsync(w, id, b); return Results.NoContent(); }));
        g.MapGet("/deaths", (DateOnly? from, DateOnly? to, string? place, string? reversed, PatientRecordsService s, ClaimsPrincipal u) =>
            Run(u, View, async w => Results.Ok(await s.DeathRegisterAsync(w, from, to, place, reversed is "1" or "true"))));

        g.MapGet("/family", (string? uhid, PatientRecordsService s, ClaimsPrincipal u) => Run(u, View, async w => Results.Ok(await s.FamilyAsync(w, uhid))));
        g.MapPost("/family/link", (FamilyInput b, PatientRecordsService s, ClaimsPrincipal u) => Run(u, Edit, async w => Results.Ok(await s.LinkAsync(w, b))));
        g.MapPost("/family/unlink", (Guid key, PatientRecordsService s, ClaimsPrincipal u) => Run(u, Edit, async w => { await s.UnlinkAsync(w, key); return Results.NoContent(); }));

        g.MapGet("/documents", (string? uhid, PatientRecordsService s, ClaimsPrincipal u) => Run(u, View, async w => Results.Ok(await s.DocumentsAsync(w, uhid))));
        g.MapGet("/documents/register", (DateOnly? from, DateOnly? to, string? type, string? by, string? removed, PatientRecordsService s, ClaimsPrincipal u) =>
            Run(u, View, async w => Results.Ok(await s.DocumentRegisterAsync(w, from, to, type, by, removed is "1" or "true"))));
    }
}
