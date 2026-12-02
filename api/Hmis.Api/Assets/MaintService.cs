using System.Data;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;
using static Hmis.Api.Assets.AssetService;

namespace Hmis.Api.Assets;

/// <summary>Who is asking: their unit, user name, and whether they work on jobs (mnt.work) or run the teams (mnt.manage).</summary>
public sealed record MaintUser(int FacilityId, string Username, bool Work, bool Manage, bool AllStores);

/// <summary>
/// Complaints & Maintenance (change 039). A ticket is a complaint, a service request or a preventive maintenance job, and also its work order:
/// OPEN → ASSIGNED → IN_PROGRESS (↔ ON_HOLD) → RESOLVED → CLOSED (by the person who raised it, or automatically after 3 days); CANCELLED.
/// </summary>
public sealed class MaintService
{
    public static readonly string[] Priorities = { "P1", "P2", "P3", "P4" };
    private static readonly string[] Open = { "OPEN", "ASSIGNED", "IN_PROGRESS", "ON_HOLD" };
    private readonly Db _db;
    private readonly AssetService _assets;
    public MaintService(Db db, AssetService assets) { _db = db; _assets = assets; }

    internal const string ListSql = @"
        SELECT t.TicketId AS Id, t.TicketNo, t.Kind, t.VerticalCode, v.Name AS VerticalName, t.AssetId, a.AssetNo, a.Name AS AssetName, d.Name AS DepartmentName, t.Location,
               t.Title, t.Priority, t.Status, t.AssetDown, t.RaisedBy, ru.DisplayName AS RaisedByName, t.RaisedAt, t.AssignedTo, au.DisplayName AS AssignedName,
               t.RespondBy, t.ResolveBy, t.RespondedAt, t.ResolvedAt,
               CAST(CASE WHEN t.Status = 'CANCELLED' THEN 0 WHEN ISNULL(t.ResolvedAt, SYSUTCDATETIME()) > t.ResolveBy THEN 1 ELSE 0 END AS bit) AS Late, t.PpmDue
          FROM mnt.Ticket t JOIN ast.Vertical v ON v.Code = t.VerticalCode LEFT JOIN ast.Asset a ON a.AssetId = t.AssetId
          LEFT JOIN core.Department d ON d.DepartmentId = t.DepartmentId LEFT JOIN sec.AppUser ru ON ru.Username = t.RaisedBy LEFT JOIN sec.AppUser au ON au.Username = t.AssignedTo";

    private static Task<string[]> TeamsOf(SqlConnection c, IDbTransaction? tx, string username, bool leadOnly = false) =>
        c.QueryAsync<string>("SELECT m.VerticalCode FROM mnt.TeamMember m JOIN sec.AppUser u ON u.UserId = m.UserId WHERE u.Username = @username AND (@leadOnly = 0 OR m.IsLead = 1)",
            new { username, leadOnly }, tx).ContinueWith(t => t.Result.ToArray());

    // ================================================================ raise

    public async Task<TicketDto> RaiseAsync(TicketNew b, MaintUser me)
    {
        var kind = (b.Kind ?? "BREAKDOWN").ToUpperInvariant();
        var pri = (b.Priority ?? "P3").ToUpperInvariant();
        var title = (b.Title ?? "").Trim();
        if (kind is not ("BREAKDOWN" or "SERVICE")) throw Invalid("kind", "Choose a breakdown or a service request");
        if (!Priorities.Contains(pri)) throw Invalid("priority", "Choose how urgent it is");
        if (title.Length is < 3 or > 150) throw Invalid("title", "Say in a few words what is wrong");
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        string? vertical = Clean(b.VerticalCode, 10)?.ToUpperInvariant();
        int? dep = b.DepartmentId; var loc = Clean(b.Location, 150);
        AssetLookupRow? asset = null;
        if (b.AssetId is { } aid)
        {
            asset = await c.QuerySingleOrDefaultAsync<AssetLookupRow>(@"SELECT a.AssetId AS Id, a.AssetNo, a.Name, a.SerialNo, k.Name AS CategoryName, k.VerticalCode, CAST(NULL AS nvarchar(100)) AS DepartmentName, a.Location, a.Status, a.DepartmentId
                FROM ast.Asset a JOIN ast.Category k ON k.CategoryId = a.CategoryId WHERE a.AssetId = @aid AND a.FacilityId = @f", new { aid, f = me.FacilityId }, tx)
                ?? throw Invalid("assetId", "That asset was not found");
            if (asset.Status == "CONDEMNED") throw Invalid("assetId", "That asset is condemned");
            vertical = asset.VerticalCode; dep ??= asset.DepartmentId; loc ??= asset.Location;
            var open = await c.ExecuteScalarAsync<string?>(@"SELECT TOP 1 TicketNo FROM mnt.Ticket WHERE AssetId = @aid AND Kind <> 'PPM' AND Status IN ('OPEN', 'ASSIGNED', 'IN_PROGRESS', 'ON_HOLD')", new { aid }, tx);
            if (open is not null) throw new OpdConflict($"{asset.AssetNo} already has an open complaint, {open}. Add a note to it instead.");
        }
        if (vertical is null || await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ast.Vertical WHERE Code = @vertical AND IsActive = 1", new { vertical }, tx) == 0)
            throw Invalid("verticalCode", "Choose which team should attend");
        if (dep is { } d && await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.Department WHERE DepartmentId = @d AND FacilityId = @f", new { d, f = me.FacilityId }, tx) == 0)
            throw Invalid("departmentId", "Choose a department of this unit");
        if (dep is null && loc is null) throw Invalid("location", "Say where: the department or the place");
        var id = await InsertAsync(c, tx, me.FacilityId, kind, vertical, asset?.Id, dep, loc, title, Clean(b.Description, 2000), pri, Clean(b.ContactPhone, 20),
            b.AssetDown && asset is not null, me.Username, null);
        if (asset is not null && b.AssetDown && asset.Status is "IN_USE" or "IN_STORE")
        {
            await c.ExecuteAsync("UPDATE ast.Asset SET Status = 'OUT_OF_ORDER', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE AssetId = @aid", new { aid = asset.Id, by = me.Username }, tx);
            await Event(c, tx, asset.Id, "STATUS", "Out of order: complaint raised", id, me.Username);
        }
        else if (asset is not null) await Event(c, tx, asset.Id, "TICKET", "Complaint raised: " + title, id, me.Username);
        await tx.CommitAsync();
        return await OneAsync(id, me);
    }

    private async Task<long> InsertAsync(SqlConnection c, IDbTransaction tx, int facilityId, string kind, string vertical, long? assetId, int? dep, string? loc, string title,
        string? desc, string pri, string? phone, bool down, string by, DateOnly? ppmDue)
    {
        var sla = await c.QuerySingleOrDefaultAsync<(int R, int F)>("SELECT RespondMinutes, ResolveMinutes FROM mnt.Sla WHERE VerticalCode = @vertical AND Priority = @pri", new { vertical, pri }, tx);
        if (sla.R == 0) sla = pri switch { "P1" => (15, 240), "P2" => (60, 480), "P3" => (240, 1440), _ => (1440, 4320) };
        var no = $"CMP/{_assets.FinancialYear}/{await NextNumber(c, tx, facilityId, "TICKET", _assets.FinancialYear):D6}";
        var now = DateTime.UtcNow;
        var id = await c.ExecuteScalarAsync<long>(@"INSERT mnt.Ticket (TicketNo, FacilityId, Kind, VerticalCode, AssetId, DepartmentId, Location, Title, Description, Priority, AssetDown,
                RaisedBy, RaisedAt, ContactPhone, RespondBy, ResolveBy, PpmDue)
            OUTPUT INSERTED.TicketId VALUES (@no, @facilityId, @kind, @vertical, @assetId, @dep, @loc, @title, @desc, @pri, @down, @by, @now, @phone, @rb, @fb, @ppm)",
            new { no, facilityId, kind, vertical, assetId, dep, loc, title, desc, pri, down, by, now, phone, rb = now.AddMinutes(sla.R), fb = now.AddMinutes(sla.F),
                  ppm = ppmDue?.ToDateTime(TimeOnly.MinValue) }, tx);
        await Note(c, tx, id, "RAISED", kind == "PPM" ? "Preventive maintenance due " + ppmDue?.ToString("dd-MM-yyyy") : "Raised" + (down ? "; the asset is out of order" : ""), by);
        return id;
    }
    private static Task Note(SqlConnection c, IDbTransaction tx, long id, string kind, string text, string by) =>
        c.ExecuteAsync("INSERT mnt.TicketEvent (TicketId, Kind, Text, By_) VALUES (@id, @kind, @text, @by)", new { id, kind, text = text.Length > 1000 ? text[..1000] : text, by }, tx);

    // ================================================================ lists

    /// <param name="scope">mine: raised by me; assigned: given to me; team: my teams' jobs (all teams for mnt.manage); all.</param>
    public async Task<IEnumerable<TicketListRow>> ListAsync(MaintUser me, string? scope, string? status, string? vertical, string? kind, string? q, int days)
    {
        await using var c = await _db.OpenAsync();
        scope = (scope ?? "mine").ToLowerInvariant();
        if (scope != "mine" && !me.Work && !me.Manage) scope = "mine";
        var teams = await TeamsOf(c, null, me.Username);
        var all = teams.Length == 0 && (me.Manage || me.Work) || scope == "all" && me.Manage;
        var st = (status ?? "").ToUpperInvariant();
        return await c.QueryAsync<TicketListRow>($@"SELECT TOP (1000) * FROM ({ListSql}
             WHERE t.FacilityId = @f
               AND (@scope <> 'mine' OR t.RaisedBy = @u)
               AND (@scope <> 'assigned' OR t.AssignedTo = @u)
               AND (@scope <> 'team' OR @all = 1 OR t.VerticalCode IN @teams)
               AND (@st = '' OR (@st = 'OPEN_ALL' AND t.Status IN ('OPEN', 'ASSIGNED', 'IN_PROGRESS', 'ON_HOLD')) OR t.Status = @st)
               AND (@vertical IS NULL OR t.VerticalCode = @vertical) AND (@kind IS NULL OR t.Kind = @kind)
               AND (@q IS NULL OR t.TicketNo LIKE '%' + @q + '%' OR t.Title LIKE '%' + @q + '%' OR a.AssetNo LIKE '%' + @q + '%' OR t.Location LIKE '%' + @q + '%')
               AND (t.Status IN ('OPEN', 'ASSIGNED', 'IN_PROGRESS', 'ON_HOLD') OR t.RaisedAt > DATEADD(day, -@days, SYSUTCDATETIME()))) z
             ORDER BY CASE WHEN z.Status IN ('OPEN', 'ASSIGNED', 'IN_PROGRESS', 'ON_HOLD') THEN 0 ELSE 1 END, z.Priority, z.RaisedAt DESC",
            new { f = me.FacilityId, u = me.Username, scope, all = all ? 1 : 0, teams = teams.Length == 0 ? new[] { "-" } : teams, st,
                  vertical = Clean(vertical, 10)?.ToUpperInvariant(), kind = Clean(kind, 8)?.ToUpperInvariant(), q = Clean(q, 60), days = Math.Clamp(days, 1, 730) });
    }

    public async Task<object> SummaryAsync(MaintUser me)
    {
        await using var c = await _db.OpenAsync();
        var teams = await TeamsOf(c, null, me.Username);
        var all = me.Manage || teams.Length == 0;
        return await c.QuerySingleAsync(@"SELECT
                SUM(CASE WHEN Status IN ('OPEN', 'ASSIGNED', 'IN_PROGRESS', 'ON_HOLD') THEN 1 ELSE 0 END) AS openJobs,
                SUM(CASE WHEN Status = 'OPEN' THEN 1 ELSE 0 END) AS unassigned,
                SUM(CASE WHEN Status IN ('OPEN', 'ASSIGNED', 'IN_PROGRESS', 'ON_HOLD') AND SYSUTCDATETIME() > ResolveBy THEN 1 ELSE 0 END) AS late,
                SUM(CASE WHEN Status IN ('OPEN', 'ASSIGNED', 'IN_PROGRESS', 'ON_HOLD') AND AssignedTo = @u THEN 1 ELSE 0 END) AS mine,
                SUM(CASE WHEN Status IN ('OPEN', 'ASSIGNED', 'IN_PROGRESS', 'ON_HOLD') AND Kind = 'PPM' THEN 1 ELSE 0 END) AS ppmOpen,
                SUM(CASE WHEN Status IN ('OPEN', 'ASSIGNED', 'IN_PROGRESS', 'ON_HOLD') AND AssetDown = 1 THEN 1 ELSE 0 END) AS assetsDown
            FROM mnt.Ticket WHERE FacilityId = @f AND (@all = 1 OR VerticalCode IN @teams)",
            new { f = me.FacilityId, u = me.Username, all = all ? 1 : 0, teams = teams.Length == 0 ? new[] { "-" } : teams });
    }

    // ================================================================ one ticket

    public async Task<TicketDto> OneAsync(long id, MaintUser me)
    {
        await using var c = await _db.OpenAsync();
        var t = await c.QuerySingleOrDefaultAsync<TicketDto>(@"SELECT t.TicketId AS Id, t.TicketNo, t.Kind, t.VerticalCode, v.Name AS VerticalName, t.AssetId, a.AssetNo, a.Name AS AssetName,
                a.Status AS AssetStatus, a.ContractType, cv.Name AS ContractVendorName, a.ContractTill, a.WarrantyTill, t.DepartmentId, d.Name AS DepartmentName, t.Location, t.Title, t.Description,
                t.Priority, t.Status, t.HoldReason, t.AssetDown, t.RaisedBy, ru.DisplayName AS RaisedByName, t.RaisedAt, t.ContactPhone, t.AssignedTo, au.DisplayName AS AssignedName, t.AssignedAt,
                t.RespondedAt, t.ResolvedAt, t.ResolvedBy, t.Resolution, t.Cause, t.ByVendor, t.VendorCallNo, t.LabourCost, t.ClosedAt, t.ClosedBy, CAST(t.Rating AS int) AS Rating, t.Feedback,
                t.RespondBy, t.ResolveBy, t.PpmDue
            FROM mnt.Ticket t JOIN ast.Vertical v ON v.Code = t.VerticalCode LEFT JOIN ast.Asset a ON a.AssetId = t.AssetId LEFT JOIN scm.Vendor cv ON cv.VendorId = a.ContractVendorId
            LEFT JOIN core.Department d ON d.DepartmentId = t.DepartmentId LEFT JOIN sec.AppUser ru ON ru.Username = t.RaisedBy LEFT JOIN sec.AppUser au ON au.Username = t.AssignedTo
           WHERE t.TicketId = @id AND t.FacilityId = @f", new { id, f = me.FacilityId }) ?? throw new NotFound("Complaint not found");
        var teams = await TeamsOf(c, null, me.Username);
        var leads = await TeamsOf(c, null, me.Username, true);
        var worker = me.Manage || (me.Work && (teams.Length == 0 || teams.Contains(t.VerticalCode)));
        if (!worker && t.RaisedBy != me.Username && t.AssignedTo != me.Username) throw new NotFound("Complaint not found");
        t.Events = (await c.QueryAsync<TicketEventDto>(@"SELECT e.At, e.Kind, e.Text, e.By_ AS [By], u.DisplayName AS ByName FROM mnt.TicketEvent e LEFT JOIN sec.AppUser u ON u.Username = e.By_
            WHERE e.TicketId = @id ORDER BY e.At", new { id })).ToList();
        t.Parts = (await c.QueryAsync<TicketPartDto>(@"SELECT p.PartId AS Id, s.Name AS StoreName, i.Name AS ItemName, p.Qty, i.IssueUom AS Uom, p.Value, p.IssuedAt, p.IssuedBy
            FROM mnt.TicketPart p JOIN scm.Store s ON s.StoreId = p.StoreId JOIN scm.Item i ON i.ItemId = p.ItemId WHERE p.TicketId = @id ORDER BY p.PartId", new { id })).ToList();
        t.Can = Can(t, me, worker, me.Manage || leads.Contains(t.VerticalCode)).ToArray();
        return t;
    }

    private static IEnumerable<string> Can(TicketDto t, MaintUser me, bool worker, bool boss)
    {
        var open = Open.Contains(t.Status);
        var mineToDo = t.AssignedTo == me.Username;
        if (open && worker && t.AssignedTo is null) yield return "take";
        if (open && boss) yield return "assign";
        if (open && (mineToDo || boss) && t.Status is "ASSIGNED" or "ON_HOLD") yield return "start";
        if (open && (mineToDo || boss) && t.Status is "IN_PROGRESS" or "ASSIGNED") yield return "hold";
        if (open && (mineToDo || boss) && t.Status is not "OPEN") yield return "resolve";
        if (open && (mineToDo || boss)) yield return "parts";
        if (t.Status is not ("CLOSED" or "CANCELLED") && (worker || t.RaisedBy == me.Username)) yield return "note";
        if (t.Status == "RESOLVED" && (t.RaisedBy == me.Username || boss)) { yield return "close"; yield return "reopen"; }
        if (open && boss) yield return "priority";
        if (open && t.Kind != "PPM" && ((t.RaisedBy == me.Username && t.Status == "OPEN") || boss)) yield return "cancel";
    }

    // ================================================================ actions

    public async Task<TicketDto> ActAsync(long id, TicketAction a, MaintUser me)
    {
        var t = await OneAsync(id, me);
        var act = (a.Action ?? "").ToLowerInvariant();
        if (!t.Can.Contains(act == "take" ? "take" : act)) throw new OpdConflict(act switch
        {
            "close" or "reopen" => "Only the person who raised it, or a team lead, can close or reopen it once it is resolved",
            "cancel" => "Only the person who raised it (before it is assigned) or a team lead can cancel it",
            _ => $"You cannot do that now (the job is {t.Status.ToLowerInvariant().Replace('_', ' ')})"
        });
        var text = Clean(a.Text, 1000);
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        // Lock the ticket so two people do not change it at once.
        await c.ExecuteAsync("UPDATE mnt.Ticket SET UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u WHERE TicketId = @id", new { id, u = me.Username }, tx);
        switch (act)
        {
            case "take":
            case "assign":
            {
                var to = act == "take" ? me.Username : Clean(a.To, 50) ?? throw Invalid("to", "Choose who will do it");
                var ok = await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM sec.AppUser u WHERE u.Username = @to AND u.IsActive = 1", new { to }, tx);
                if (ok == 0) throw Invalid("to", "Unknown user");
                await c.ExecuteAsync(@"UPDATE mnt.Ticket SET AssignedTo = @to, AssignedAt = SYSUTCDATETIME(), Status = CASE WHEN Status = 'OPEN' THEN 'ASSIGNED' ELSE Status END WHERE TicketId = @id", new { id, to }, tx);
                var name = await c.ExecuteScalarAsync<string>("SELECT DisplayName FROM sec.AppUser WHERE Username = @to", new { to }, tx);
                await Note(c, tx, id, "ASSIGNED", (act == "take" ? "Taken by " : "Assigned to ") + name + (text is null ? "" : ". " + text), me.Username);
                break;
            }
            case "start":
                await c.ExecuteAsync(@"UPDATE mnt.Ticket SET Status = 'IN_PROGRESS', HoldReason = NULL, RespondedAt = ISNULL(RespondedAt, SYSUTCDATETIME()) WHERE TicketId = @id", new { id }, tx);
                if (t.AssetId is { } aid && t.AssetDown) await c.ExecuteAsync("UPDATE ast.Asset SET Status = 'UNDER_REPAIR' WHERE AssetId = @aid AND Status = 'OUT_OF_ORDER'", new { aid }, tx);
                await Note(c, tx, id, "STATUS", "Work started" + (text is null ? "" : ". " + text), me.Username);
                break;
            case "hold":
                if (text is null) throw Invalid("text", "Say what it is waiting for (spares, vendor, the department …)");
                await c.ExecuteAsync(@"UPDATE mnt.Ticket SET Status = 'ON_HOLD', HoldReason = LEFT(@text, 200), RespondedAt = ISNULL(RespondedAt, SYSUTCDATETIME()) WHERE TicketId = @id", new { id, text }, tx);
                await Note(c, tx, id, "STATUS", "On hold: " + text, me.Username);
                break;
            case "note":
                if (text is null) throw Invalid("text", "Write the note");
                if (me.Username != t.RaisedBy) await c.ExecuteAsync("UPDATE mnt.Ticket SET RespondedAt = ISNULL(RespondedAt, SYSUTCDATETIME()) WHERE TicketId = @id", new { id }, tx);
                await Note(c, tx, id, "NOTE", text, me.Username);
                break;
            case "priority":
            {
                var pri = (a.Priority ?? "").ToUpperInvariant();
                if (!Priorities.Contains(pri)) throw Invalid("priority", "Choose the priority");
                var sla = await c.QuerySingleOrDefaultAsync<(int R, int F)>("SELECT RespondMinutes, ResolveMinutes FROM mnt.Sla WHERE VerticalCode = @v AND Priority = @pri", new { v = t.VerticalCode, pri }, tx);
                await c.ExecuteAsync(@"UPDATE mnt.Ticket SET Priority = @pri, RespondBy = DATEADD(minute, @r, RaisedAt), ResolveBy = DATEADD(minute, @f, RaisedAt) WHERE TicketId = @id",
                    new { id, pri, r = sla.R == 0 ? 240 : sla.R, f = sla.F == 0 ? 1440 : sla.F }, tx);
                await Note(c, tx, id, "STATUS", $"Priority {t.Priority} → {pri}" + (text is null ? "" : ". " + text), me.Username);
                break;
            }
            case "resolve":
            {
                if (text is null) throw Invalid("text", "Say what was done");
                if (a.LabourCost is < 0) throw Invalid("labourCost", "The cost cannot be negative");
                await c.ExecuteAsync(@"UPDATE mnt.Ticket SET Status = 'RESOLVED', ResolvedAt = SYSUTCDATETIME(), ResolvedBy = @u, Resolution = @text, Cause = @cause, ByVendor = @byVendor,
                        VendorCallNo = @call, LabourCost = @cost, HoldReason = NULL, RespondedAt = ISNULL(RespondedAt, SYSUTCDATETIME()) WHERE TicketId = @id",
                    new { id, u = me.Username, text, cause = Clean(a.Cause, 300), byVendor = a.ByVendor == true, call = Clean(a.VendorCallNo, 60), cost = a.LabourCost }, tx);
                await Note(c, tx, id, "RESOLVED", "Resolved: " + text, me.Username);
                if (t.AssetId is { } xid)
                {
                    if (t.Kind == "PPM")
                    {
                        // Next maintenance is a full interval from today.
                        await c.ExecuteAsync(@"UPDATE ast.Asset SET LastPpmDate = @today, NextPpmDue = CASE WHEN PpmMonths IS NULL THEN NULL ELSE DATEADD(month, PpmMonths, @today) END
                            WHERE AssetId = @aid", new { aid = xid, today = _assets.Today.ToDateTime(TimeOnly.MinValue) }, tx);
                        await Event(c, tx, xid, "PPM_DONE", "Preventive maintenance done: " + text, id, me.Username);
                    }
                    else
                    {
                        await c.ExecuteAsync("UPDATE ast.Asset SET Status = 'IN_USE' WHERE AssetId = @aid AND Status IN ('OUT_OF_ORDER', 'UNDER_REPAIR')", new { aid = xid }, tx);
                        await Event(c, tx, xid, "TICKET", $"{t.TicketNo} resolved: {text}", id, me.Username);
                    }
                }
                break;
            }
            case "close":
                if (a.Rating is not null and not (>= 1 and <= 5)) throw Invalid("rating", "Rate from 1 to 5");
                await c.ExecuteAsync("UPDATE mnt.Ticket SET Status = 'CLOSED', ClosedAt = SYSUTCDATETIME(), ClosedBy = @u, Rating = @r, Feedback = LEFT(@text, 300) WHERE TicketId = @id",
                    new { id, u = me.Username, r = a.Rating, text }, tx);
                await Note(c, tx, id, "CLOSED", "Closed" + (a.Rating is { } rr ? $", rated {rr}/5" : "") + (text is null ? "" : ". " + text), me.Username);
                break;
            case "reopen":
                if (text is null) throw Invalid("text", "Say what is still wrong");
                await c.ExecuteAsync(@"UPDATE mnt.Ticket SET Status = CASE WHEN AssignedTo IS NULL THEN 'OPEN' ELSE 'ASSIGNED' END, ResolvedAt = NULL, ResolvedBy = NULL WHERE TicketId = @id", new { id }, tx);
                if (t.AssetId is { } raid && t.AssetDown) await c.ExecuteAsync("UPDATE ast.Asset SET Status = 'OUT_OF_ORDER' WHERE AssetId = @raid AND Status = 'IN_USE'", new { raid }, tx);
                await Note(c, tx, id, "REOPENED", "Reopened: " + text, me.Username);
                break;
            case "cancel":
                if (text is null) throw Invalid("text", "Say why it is cancelled");
                await c.ExecuteAsync("UPDATE mnt.Ticket SET Status = 'CANCELLED', ClosedAt = SYSUTCDATETIME(), ClosedBy = @u WHERE TicketId = @id", new { id, u = me.Username }, tx);
                if (t.AssetId is { } cid && t.AssetDown) await c.ExecuteAsync("UPDATE ast.Asset SET Status = 'IN_USE' WHERE AssetId = @cid AND Status IN ('OUT_OF_ORDER', 'UNDER_REPAIR')", new { cid }, tx);
                await Note(c, tx, id, "STATUS", "Cancelled: " + text, me.Username);
                break;
            default: throw Invalid("action", "Unknown action");
        }
        await tx.CommitAsync();
        return await OneAsync(id, me);
    }

    /// <summary>Spares used on a job, issued from a store the user works in (first expiry, first out). Writes the Stores ledger.</summary>
    public async Task<TicketDto> IssuePartAsync(long id, PartIssue b, MaintUser me)
    {
        var t = await OneAsync(id, me);
        if (!t.Can.Contains("parts")) throw new OpdConflict("Spares can be added only by whoever is doing the job, while it is open");
        if (b.StoreId is not { } storeId) throw Invalid("storeId", "Choose the store");
        if (b.ItemId is not { } itemId) throw Invalid("itemId", "Choose the spare");
        if (b.Qty is not { } qty || qty <= 0 || qty != Math.Round(qty, 3)) throw Invalid("qty", "Enter the quantity");
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var fac = await c.ExecuteScalarAsync<int?>("SELECT FacilityId FROM scm.Store WHERE StoreId = @storeId AND IsActive = 1", new { storeId }, tx);
        if (fac != me.FacilityId) throw new NotFound("Store not found");
        if (!me.AllStores && !await c.ExecuteScalarAsync<bool>(@"SELECT CAST(COUNT(*) AS bit) FROM scm.UserStore us JOIN sec.AppUser u ON u.UserId = us.UserId
                WHERE us.StoreId = @storeId AND u.Username = @u", new { storeId, u = me.Username }, tx))
            throw new OpdConflict("You are not assigned to this store. Ask the store keeper to issue it, or the administrator to add you to the store.");
        var batches = (await c.QueryAsync<(long BatchId, decimal Qty, decimal UnitCost, DateTime? Exp)>(@"SELECT BatchId, Qty, UnitCost, ExpiryDate FROM scm.StockBatch WITH (UPDLOCK, ROWLOCK)
            WHERE StoreId = @storeId AND ItemId = @itemId AND Qty > 0 AND (ExpiryDate IS NULL OR ExpiryDate >= @today)
            ORDER BY CASE WHEN ExpiryDate IS NULL THEN 1 ELSE 0 END, ExpiryDate, BatchId", new { storeId, itemId, today = _assets.Today.ToDateTime(TimeOnly.MinValue) }, tx)).ToList();
        var have = batches.Sum(x => x.Qty);
        if (have < qty) throw new OpdConflict($"Only {have:0.###} in stock in this store");
        decimal left = qty, value = 0;
        foreach (var bt in batches)
        {
            if (left <= 0) break;
            var take = Math.Min(left, bt.Qty);
            var after = await c.ExecuteScalarAsync<decimal>("UPDATE scm.StockBatch SET Qty = Qty - @take, UpdatedAt = SYSUTCDATETIME() OUTPUT INSERTED.Qty WHERE BatchId = @b", new { take, b = bt.BatchId }, tx);
            await c.ExecuteAsync(@"INSERT scm.StockTxn (FacilityId, StoreId, ItemId, BatchId, TxnType, RefType, RefId, RefNo, QtyOut, UnitCost, BalanceAfter, CreatedBy)
                VALUES (@f, @storeId, @itemId, @b, 'MAINT_ISSUE', 'JOB', @id, @no, @take, @cost, @after, @u)",
                new { f = me.FacilityId, storeId, itemId, b = bt.BatchId, id, no = t.TicketNo, take, cost = bt.UnitCost, after, u = me.Username }, tx);
            value += take * bt.UnitCost; left -= take;
        }
        value = Math.Round(value, 2);
        await c.ExecuteAsync("INSERT mnt.TicketPart (TicketId, StoreId, ItemId, Qty, Value, IssuedBy) VALUES (@id, @storeId, @itemId, @qty, @value, @u)", new { id, storeId, itemId, qty, value, u = me.Username }, tx);
        var name = await c.ExecuteScalarAsync<string>("SELECT Name FROM scm.Item WHERE ItemId = @itemId", new { itemId }, tx);
        await Note(c, tx, id, "PART", $"Spare used: {name} × {qty:0.###} (₹ {value:N2})", me.Username);
        await tx.CommitAsync();
        return await OneAsync(id, me);
    }

    // ================================================================ teams, response times, preventive maintenance

    public async Task<object> TeamsAsync(int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var members = await c.QueryAsync<TeamRow>(@"SELECT m.VerticalCode, u.UserId, u.Username, u.DisplayName, m.IsLead FROM mnt.TeamMember m JOIN sec.AppUser u ON u.UserId = m.UserId ORDER BY m.VerticalCode, m.IsLead DESC, u.DisplayName");
        var sla = await c.QueryAsync<SlaRow>("SELECT VerticalCode, Priority, RespondMinutes, ResolveMinutes FROM mnt.Sla ORDER BY VerticalCode, Priority");
        var users = await c.QueryAsync("SELECT UserId AS userId, Username AS username, DisplayName AS displayName FROM sec.AppUser WHERE IsActive = 1 ORDER BY DisplayName");
        return new { members, sla, users };
    }
    public async Task<object> SaveTeamAsync(TeamEdit b, string by)
    {
        if ((b.Members ?? new()).Count > 200) throw Invalid("members", "Up to 200 people in a team");
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ast.Vertical WHERE Code = @VerticalCode", new { b.VerticalCode }, tx) == 0) throw new NotFound("Team not found");
        await c.ExecuteAsync("DELETE mnt.TeamMember WHERE VerticalCode = @VerticalCode", new { b.VerticalCode }, tx);
        foreach (var m in (b.Members ?? new()).GroupBy(x => x.UserId).Select(g => g.First()))
            await c.ExecuteAsync("INSERT mnt.TeamMember (VerticalCode, UserId, IsLead) SELECT @v, UserId, @lead FROM sec.AppUser WHERE UserId = @id", new { v = b.VerticalCode, id = m.UserId, lead = m.IsLead }, tx);
        await Audit(c, tx, "MaintTeam", b.VerticalCode, "U", null, new { members = (b.Members ?? new()).Select(x => new { x.UserId, x.IsLead }) }, by);
        await tx.CommitAsync();
        return new { ok = true };
    }
    public async Task<object> SaveSlaAsync(List<SlaRow> rows, string by)
    {
        if (rows.Any(r => r.RespondMinutes is < 5 or > 20160 || r.ResolveMinutes < r.RespondMinutes || r.ResolveMinutes > 129600 || !Priorities.Contains(r.Priority)))
            throw Invalid("sla", "Response 5 minutes to 14 days; resolution at least the response time and at most 90 days");
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        foreach (var r in rows)
            await c.ExecuteAsync(@"UPDATE mnt.Sla SET RespondMinutes = @RespondMinutes, ResolveMinutes = @ResolveMinutes WHERE VerticalCode = @VerticalCode AND Priority = @Priority;
                IF @@ROWCOUNT = 0 INSERT mnt.Sla (VerticalCode, Priority, RespondMinutes, ResolveMinutes) SELECT @VerticalCode, @Priority, @RespondMinutes, @ResolveMinutes
                    WHERE EXISTS (SELECT 1 FROM ast.Vertical WHERE Code = @VerticalCode);", r, tx);
        await Audit(c, tx, "MaintSla", "all", "U", null, rows, by);
        await tx.CommitAsync();
        return new { ok = true };
    }

    /// <summary>People who can be given a job of a team: its members (or everyone with mnt.work when the team has none), with their open jobs.</summary>
    public async Task<IEnumerable<PersonRow>> PeopleAsync(string vertical, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<PersonRow>(@"SELECT u.UserId, u.Username, u.DisplayName,
                (SELECT COUNT(*) FROM mnt.Ticket t WHERE t.AssignedTo = u.Username AND t.FacilityId = @facilityId AND t.Status IN ('ASSIGNED', 'IN_PROGRESS', 'ON_HOLD')) AS [Open]
            FROM sec.AppUser u WHERE u.IsActive = 1 AND (
                u.UserId IN (SELECT UserId FROM mnt.TeamMember WHERE VerticalCode = @vertical)
                OR (NOT EXISTS (SELECT 1 FROM mnt.TeamMember WHERE VerticalCode = @vertical) AND u.UserId IN (
                    SELECT ur.UserId FROM sec.UserRole ur JOIN sec.RolePermission rp ON rp.RoleId = ur.RoleId WHERE rp.PermissionCode = 'mnt.work')))
            ORDER BY u.DisplayName", new { vertical, facilityId });
    }

    /// <summary>Makes preventive maintenance jobs for assets due within the next days (one per asset and due date). Returns how many were made.</summary>
    public async Task<int> GeneratePpmAsync(int facilityId, int days, string by)
    {
        await using var c = await _db.OpenAsync();
        var due = (await c.QueryAsync<PpmDueRow>(@"SELECT a.AssetId AS Id, a.AssetNo, a.Name, k.VerticalCode AS Vertical, a.DepartmentId AS Dep, a.Location AS Loc, a.Criticality AS Crit, a.NextPpmDue AS Due
            FROM ast.Asset a JOIN ast.Category k ON k.CategoryId = a.CategoryId
           WHERE a.FacilityId = @facilityId AND a.NextPpmDue IS NOT NULL AND a.NextPpmDue <= DATEADD(day, @days, @today) AND a.Status NOT IN ('CONDEMNED')
             AND NOT EXISTS (SELECT 1 FROM mnt.Ticket t WHERE t.AssetId = a.AssetId AND t.Kind = 'PPM' AND (t.PpmDue = a.NextPpmDue OR t.Status IN ('OPEN', 'ASSIGNED', 'IN_PROGRESS', 'ON_HOLD')))",
            new { facilityId, days = Math.Clamp(days, 0, 90), today = _assets.Today.ToDateTime(TimeOnly.MinValue) })).ToList();
        var made = 0;
        foreach (var a in due)
        {
            await using var tx = await c.BeginTransactionAsync();
            try
            {
                var pri = a.Crit == "HIGH" ? "P2" : a.Crit == "LOW" ? "P4" : "P3";
                var id = await InsertAsync(c, tx, facilityId, "PPM", a.Vertical, a.Id, a.Dep, a.Loc, $"Preventive maintenance: {a.Name} ({a.AssetNo})", null, pri, null, false, by, a.Due);
                await Event(c, tx, a.Id, "TICKET", $"Preventive maintenance job made (due {a.Due:dd-MM-yyyy})", id, by);
                await tx.CommitAsync(); made++;
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627) { await tx.RollbackAsync(); }
        }
        return made;
    }

    /// <summary>Resolved jobs nobody closed are closed after 3 days.</summary>
    public async Task<int> AutoCloseAsync()
    {
        await using var c = await _db.OpenAsync();
        return await c.ExecuteAsync(@"
            INSERT mnt.TicketEvent (TicketId, Kind, Text, By_) SELECT TicketId, 'CLOSED', 'Closed automatically 3 days after it was resolved', 'system'
              FROM mnt.Ticket WHERE Status = 'RESOLVED' AND ResolvedAt < DATEADD(day, -3, SYSUTCDATETIME());
            UPDATE mnt.Ticket SET Status = 'CLOSED', ClosedAt = SYSUTCDATETIME(), ClosedBy = 'system' WHERE Status = 'RESOLVED' AND ResolvedAt < DATEADD(day, -3, SYSUTCDATETIME());");
    }

    // ================================================================ look-ups for the job card and the register (no Stores permission needed)

    public async Task<IEnumerable<object>> StoresAsync(MaintUser me)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(@"SELECT s.StoreId AS id, s.Name AS name FROM scm.Store s WHERE s.FacilityId = @f AND s.IsActive = 1
              AND (@all = 1 OR EXISTS (SELECT 1 FROM scm.UserStore us JOIN sec.AppUser u ON u.UserId = us.UserId WHERE us.StoreId = s.StoreId AND u.Username = @u))
            ORDER BY s.Name", new { f = me.FacilityId, all = me.AllStores ? 1 : 0, u = me.Username });
    }
    public async Task<IEnumerable<object>> StockAsync(int storeId, string? q, MaintUser me)
    {
        var t = Clean(q, 60);
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(@"SELECT TOP (30) i.ItemId AS itemId, i.Code AS code, i.Name AS name, i.IssueUom AS uom, SUM(b.Qty) AS qty
            FROM scm.StockBatch b JOIN scm.Item i ON i.ItemId = b.ItemId JOIN scm.Store s ON s.StoreId = b.StoreId
           WHERE b.StoreId = @storeId AND s.FacilityId = @f AND b.Qty > 0 AND (b.ExpiryDate IS NULL OR b.ExpiryDate >= @today)
             AND (@t IS NULL OR i.Name LIKE '%' + @t + '%' OR i.Code LIKE @t + '%')
           GROUP BY i.ItemId, i.Code, i.Name, i.IssueUom ORDER BY i.Name", new { storeId, f = me.FacilityId, t, today = _assets.Today.ToDateTime(TimeOnly.MinValue) });
    }
    public async Task<IEnumerable<object>> VendorsAsync(string? q)
    {
        var t = Clean(q, 60);
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(@"SELECT TOP (30) VendorId AS id, Code AS code, Name AS name, Mobile AS mobile FROM scm.Vendor WHERE IsActive = 1
            AND (@t IS NULL OR Name LIKE '%' + @t + '%' OR Code LIKE @t + '%') ORDER BY Name", new { t });
    }
}

internal sealed class PpmDueRow { public long Id { get; set; } public string AssetNo { get; set; } = ""; public string Name { get; set; } = ""; public string Vertical { get; set; } = "";
    public int? Dep { get; set; } public string? Loc { get; set; } public string Crit { get; set; } = ""; public DateOnly Due { get; set; } }

/// <summary>Once an hour: makes preventive maintenance jobs due in the next 7 days, and closes resolved jobs after 3 days. One API process at a time.</summary>
public sealed class MaintWorker : BackgroundService
{
    private readonly IServiceProvider _sp;
    private readonly ILogger<MaintWorker> _log;
    public MaintWorker(IServiceProvider sp, ILogger<MaintWorker> log) { _sp = sp; _log = log; }
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await Task.Delay(TimeSpan.FromSeconds(45), stop);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var scope = _sp.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<Db>();
                await using var c = await db.OpenAsync(stop);
                var got = await c.ExecuteScalarAsync<int>("DECLARE @r int; EXEC @r = sp_getapplock @Resource = 'hmis-maint', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; SELECT @r;");
                if (got >= 0)
                {
                    try
                    {
                        var svc = scope.ServiceProvider.GetRequiredService<MaintService>();
                        foreach (var f in await c.QueryAsync<int>("SELECT FacilityId FROM core.Facility"))
                            await svc.GeneratePpmAsync(f, 7, "system");
                        await svc.AutoCloseAsync();
                    }
                    finally { await c.ExecuteAsync("EXEC sp_releaseapplock @Resource = 'hmis-maint', @LockOwner = 'Session'"); }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (SqlException ex) when (ex.Number == 208) { /* change 039 not run yet */ }
            catch (Exception ex) { _log.LogError(ex, "Maintenance: hourly job failed"); }
            await Task.Delay(TimeSpan.FromHours(1), stop);
        }
    }
}
