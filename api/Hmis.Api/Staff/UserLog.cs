using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Patients;

namespace Hmis.Api.Staff;

public sealed class UserEventDto
{
    public long Id { get; set; }
    public DateTime At { get; set; }
    public string Username { get; set; } = "";
    public string? DisplayName { get; set; }
    public string Event { get; set; } = "";
    public bool Succeeded { get; set; }
    public string? Reason { get; set; }
    public string? ClientIp { get; set; }
    public string? Facility { get; set; }
    public string? UserAgent { get; set; }
}

public sealed class UserChangeDto
{
    public long Id { get; set; }
    public DateTime At { get; set; }
    public string Username { get; set; } = "";
    public string? DisplayName { get; set; }
    public string Entity { get; set; } = "";
    public string Key { get; set; } = "";
    public string Action { get; set; } = "";
    public string? Reason { get; set; }
    public string? OldValues { get; set; }
    public string? NewValues { get; set; }
    public string? ClientIp { get; set; }
}

public sealed class UserLogSummaryDto
{
    public string Username { get; set; } = "";
    public string? DisplayName { get; set; }
    public bool? Active { get; set; }
    public int SignIns { get; set; }
    public int Failed { get; set; }
    public int Changes { get; set; }
    public DateTime? LastSignIn { get; set; }
    public string? LastIp { get; set; }
    public DateTime? LastFailed { get; set; }
    public DateTime? LastActivity { get; set; }
}

/// <summary>The user log (change 076): sign-ins and other account events, and the changes each user made.</summary>
public sealed class UserLogService
{
    private readonly Db _db;
    private readonly int _off;
    public UserLogService(Db db, IConfiguration cfg) { _db = db; _off = cfg.GetValue("Hospital:UtcOffsetMinutes", 330); }

    private (DateTime A, DateTime B) Range(DateOnly? from, DateOnly? to)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(_off));
        var t = to ?? today; var f = from ?? t.AddDays(-6);
        if (f > t) throw new ValidationFailed(new Dictionary<string, string[]> { ["from"] = new[] { "From must be before to" } });
        if (t.DayNumber - f.DayNumber > 370) throw new ValidationFailed(new Dictionary<string, string[]> { ["from"] = new[] { "At most a year at a time" } });
        return (f.ToDateTime(TimeOnly.MinValue).AddMinutes(-_off), t.AddDays(1).ToDateTime(TimeOnly.MinValue).AddMinutes(-_off));
    }
    private static string? U(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    public async Task<IEnumerable<UserLogSummaryDto>> SummaryAsync(DateOnly? from, DateOnly? to, string? user)
    {
        var (a, b) = Range(from, to);
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<UserLogSummaryDto>(@"
            WITH s AS (
                SELECT Username, SUM(CASE WHEN ISNULL(Event, 'SIGN_IN') = 'SIGN_IN' AND Succeeded = 1 THEN 1 ELSE 0 END) AS SignIns,
                       SUM(CASE WHEN Succeeded = 0 THEN 1 ELSE 0 END) AS Failed,
                       MAX(CASE WHEN ISNULL(Event, 'SIGN_IN') = 'SIGN_IN' AND Succeeded = 1 THEN At END) AS LastSignIn,
                       MAX(CASE WHEN Succeeded = 0 THEN At END) AS LastFailed, MAX(At) AS LastAt
                  FROM sec.LoginAudit WHERE At >= @a AND At < @b GROUP BY Username),
            ch AS (SELECT ChangedBy AS Username, COUNT(*) AS Changes, MAX(ChangedAt) AS LastAt FROM audit.ChangeLog WHERE ChangedAt >= @a AND ChangedAt < @b GROUP BY ChangedBy),
            names AS (SELECT Username FROM s UNION SELECT Username FROM ch)
            SELECT n.Username, u.DisplayName, u.IsActive AS Active, ISNULL(s.SignIns, 0) AS SignIns, ISNULL(s.Failed, 0) AS Failed, ISNULL(ch.Changes, 0) AS Changes,
                   s.LastSignIn, s.LastFailed,
                   (SELECT TOP 1 x.ClientIp FROM sec.LoginAudit x WHERE x.Username = n.Username AND x.Succeeded = 1 AND ISNULL(x.Event, 'SIGN_IN') = 'SIGN_IN' ORDER BY x.At DESC) AS LastIp,
                   CASE WHEN ch.LastAt > ISNULL(s.LastAt, '19000101') THEN ch.LastAt ELSE s.LastAt END AS LastActivity
              FROM names n LEFT JOIN s ON s.Username = n.Username LEFT JOIN ch ON ch.Username = n.Username LEFT JOIN sec.AppUser u ON u.Username = n.Username
             WHERE @user IS NULL OR n.Username LIKE '%' + @user + '%' OR u.DisplayName LIKE '%' + @user + '%'
             ORDER BY CASE WHEN ch.LastAt > ISNULL(s.LastAt, '19000101') THEN ch.LastAt ELSE s.LastAt END DESC", new { a, b, user = U(user) });
    }

    public async Task<IEnumerable<UserEventDto>> EventsAsync(DateOnly? from, DateOnly? to, string? user, bool failedOnly)
    {
        var (a, b) = Range(from, to);
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<UserEventDto>(@"SELECT TOP (5000) l.LoginAuditId AS Id, l.At, l.Username, u.DisplayName, ISNULL(l.Event, 'SIGN_IN') AS Event, l.Succeeded, l.Reason, l.ClientIp,
                   f.Name AS Facility, l.UserAgent
              FROM sec.LoginAudit l LEFT JOIN sec.AppUser u ON u.Username = l.Username LEFT JOIN core.Facility f ON f.FacilityId = l.FacilityId
             WHERE l.At >= @a AND l.At < @b AND (@user IS NULL OR l.Username = @user) AND (@failedOnly = 0 OR l.Succeeded = 0)
             ORDER BY l.At DESC", new { a, b, user = U(user), failedOnly });
    }

    public async Task<IEnumerable<UserChangeDto>> ChangesAsync(DateOnly? from, DateOnly? to, string? user, string? what)
    {
        var (a, b) = Range(from, to);
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<UserChangeDto>(@"SELECT TOP (5000) x.ChangeLogId AS Id, x.ChangedAt AS At, x.ChangedBy AS Username, u.DisplayName, x.EntityName AS Entity, x.EntityKey AS [Key],
                   x.Action, x.Reason, x.OldValues, x.NewValues, x.ClientIp
              FROM audit.ChangeLog x LEFT JOIN sec.AppUser u ON u.Username = x.ChangedBy
             WHERE x.ChangedAt >= @a AND x.ChangedAt < @b AND (@user IS NULL OR x.ChangedBy = @user)
               AND (@what IS NULL OR x.EntityName LIKE '%' + @what + '%' OR x.EntityKey LIKE '%' + @what + '%')
             ORDER BY x.ChangedAt DESC", new { a, b, user = U(user), what = U(what) });
    }
}
