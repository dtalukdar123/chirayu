using Hmis.Api.Auth;
using Hmis.Api.Patients;
using Hmis.Api.Reports;

namespace Hmis.Api.Endpoints;

/// <summary>
/// Census and revenue dashboards (change 099).
///   GET /api/mis/census?from=&to=     beds, midnight census, admissions, transfers, discharges, OPD and emergency numbers
///   GET /api/mis/revenue?from=&to=    bills, billed by group / department / doctor / payer, money received and refunded
/// </summary>
public static class MisEndpoints
{
    private static async Task<IResult> Run(HttpContext http, Func<int, Task<object>> work)
    {
        var fac = http.User.FacilityId();
        if (fac == 0) return Results.Problem(title: "Your account has no facility. Ask IT to assign one.", statusCode: 403);
        try { return Results.Ok(await work(fac)); }
        catch (ValidationFailed v) { return Results.ValidationProblem(v.Errors, title: v.Errors.Values.First().First()); }
    }

    public static void MapMisEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/mis");
        g.MapGet("/census", (DateOnly? from, DateOnly? to, MisService s, HttpContext http) => Run(http, fac => s.CensusAsync(fac, from, to)))
            .RequireAuthorization(Permissions.RptCensus);
        g.MapGet("/revenue", (DateOnly? from, DateOnly? to, MisService s, HttpContext http) => Run(http, fac => s.RevenueAsync(fac, from, to)))
            .RequireAuthorization(Permissions.RptRevenue);
    }
}
