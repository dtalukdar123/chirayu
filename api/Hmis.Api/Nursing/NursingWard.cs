using System.Data;
using Dapper;
using Hmis.Api.Billing;
using Hmis.Api.Framework;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Nursing;

public sealed record DietInput(long AdmissionId, string? DietCode, string? Notes, DateTime? NpoUntil);

/// <summary>
/// Ward work across a nursing station (change 092): the drug requests sent to the pharmacy and receiving what was issued,
/// medicines sent back (returns), and each patient's diet.
/// </summary>
public sealed partial class NursingService
{
    /// <summary>The admissions (current bed's nursing station) in the stations this user sees, or in one station.</summary>
    private async Task<(string Sql, DynamicParameters P)> StationFilterAsync(SqlConnection c, NurUser me, int? stationId, string admissionColumn)
    {
        var p = new DynamicParameters();
        var stationOf = $@"(SELECT TOP 1 w.NursingStationId FROM ipd.AdmissionBed ab JOIN ipd.Bed bd ON bd.BedId = ab.BedId JOIN ipd.Room rm ON rm.RoomId = bd.RoomId
             JOIN ipd.Ward w ON w.WardId = rm.WardId WHERE ab.AdmissionId = {admissionColumn} ORDER BY CASE WHEN ab.ToAt IS NULL THEN 0 ELSE 1 END, ab.FromAt DESC)";
        if (stationId is { } s) { p.Add("stid", s); return ($" AND {stationOf} = @stid", p); }
        var mine = me.CanChart && !me.IsAdmin ? await ChartStationsAsync(c, me) : null;
        if (mine is null) return ("", p);
        p.Add("sts", mine.DefaultIfEmpty(-1).ToArray());
        return ($" AND {stationOf} IN @sts", p);
    }

    private async Task<AdmRow> ForWardAsync(SqlConnection c, NurUser me, long admissionId)
    {
        var a = await AdmissionAsync(c, me.FacilityId, admissionId) ?? throw new NotFound("Admission not found");
        if (!await MayChartAsync(c, me, a))
            throw new Forbidden(me.CanChart ? $"This patient is in {(a.StationName ?? "a ward without a nursing station")}, which is not one of your nursing stations." : "Only nurses do this (permission nur.chart).");
        return a;
    }

    /* ================================================================ drug requests */

    /// <summary>What the stations asked the pharmacy for: open ones, those issued in the last days, or all.</summary>
    public async Task<object> RequestsAsync(NurUser me, int? stationId, string? status, int days)
    {
        days = Math.Clamp(days, 1, 30);
        await using var c = await _db.OpenAsync();
        var (filter, p) = await StationFilterAsync(c, me, stationId, "i.AdmissionId");
        p.Add("f", me.FacilityId); p.Add("days", days); p.Add("st", (status ?? "open").ToLowerInvariant());
        var rows = (await c.QueryAsync(@"SELECT TOP 300 i.IndentId AS id, i.IndentNo AS indentNo, i.AdmissionId AS admissionId, a.IpNo AS ipNo, pt.Uhid AS uhid,
                CONCAT_WS(' ', pt.FirstName, pt.LastName) AS patientName,
                (SELECT TOP 1 b.Code FROM ipd.AdmissionBed ab JOIN ipd.Bed b ON b.BedId = ab.BedId WHERE ab.AdmissionId = a.AdmissionId ORDER BY CASE WHEN ab.ToAt IS NULL THEN 0 ELSE 1 END, ab.FromAt DESC) AS bedCode,
                s.Name AS storeName, i.Priority AS priority, i.Status AS status, i.PayMode AS payMode, i.OrderedAt AS orderedAt, i.OrderedBy AS orderedBy, i.IssuedAt AS issuedAt,
                i.ReceivedAt AS receivedAt, i.ReceivedBy AS receivedBy, i.Remarks AS remarks,
                (SELECT MAX(x.IssuedAt) FROM ipd.PharmacyIssue x JOIN ipd.PharmacyIndentLine l ON l.LineId = x.LineId WHERE l.IndentId = i.IndentId) AS lastIssuedAt,
                (SELECT STRING_AGG(CONCAT(l.ItemName, ' ', l.IssuedQty, '/', l.Qty), ', ') FROM ipd.PharmacyIndentLine l WHERE l.IndentId = i.IndentId AND l.Status <> 'CANCELLED') AS items,
                (SELECT COUNT(*) FROM ipd.PharmacyIndentLine l WHERE l.IndentId = i.IndentId AND l.Status <> 'CANCELLED') AS lineCount
              FROM ipd.PharmacyIndent i JOIN ipd.Admission a ON a.AdmissionId = i.AdmissionId JOIN pat.Patient pt ON pt.PatientId = i.PatientId JOIN scm.Store s ON s.StoreId = i.StoreId
             WHERE i.FacilityId = @f AND (
                   (@st = 'open' AND i.Status IN ('PENDING', 'PARTIAL'))
                OR (@st = 'receive' AND EXISTS (SELECT 1 FROM ipd.PharmacyIssue x JOIN ipd.PharmacyIndentLine l ON l.LineId = x.LineId WHERE l.IndentId = i.IndentId AND (i.ReceivedAt IS NULL OR x.IssuedAt > i.ReceivedAt)))
                OR (@st = 'all' AND i.OrderedAt >= DATEADD(day, -@days, SYSUTCDATETIME())))" + filter + @"
             ORDER BY CASE i.Priority WHEN 'STAT' THEN 0 WHEN 'URGENT' THEN 1 ELSE 2 END, i.OrderedAt DESC", p)).ToList();
        var (f2, p2) = await StationFilterAsync(c, me, stationId, "i.AdmissionId");
        p2.Add("f", me.FacilityId);
        var counts = await c.QuerySingleAsync(@"SELECT
                ISNULL(SUM(CASE WHEN q.Status IN ('PENDING', 'PARTIAL') THEN 1 ELSE 0 END), 0) AS [open],
                ISNULL(SUM(CASE WHEN q.Status IN ('PENDING', 'PARTIAL') AND q.Priority <> 'ROUTINE' THEN 1 ELSE 0 END), 0) AS urgent,
                ISNULL(SUM(CASE WHEN q.Status IN ('PENDING', 'PARTIAL') AND q.OrderedAt < DATEADD(hour, -2, SYSUTCDATETIME()) THEN 1 ELSE 0 END), 0) AS late,
                ISNULL(SUM(q.ToRecv), 0) AS toReceive
              FROM (SELECT i.Status, i.Priority, i.OrderedAt,
                       CASE WHEN EXISTS (SELECT 1 FROM ipd.PharmacyIssue x JOIN ipd.PharmacyIndentLine l ON l.LineId = x.LineId WHERE l.IndentId = i.IndentId AND (i.ReceivedAt IS NULL OR x.IssuedAt > i.ReceivedAt)) THEN 1 ELSE 0 END AS ToRecv
                      FROM ipd.PharmacyIndent i WHERE i.FacilityId = @f AND i.OrderedAt >= DATEADD(day, -30, SYSUTCDATETIME())" + f2 + ") q", p2);
        return new { items = rows, counts };
    }

    /// <summary>The ward confirms it got what the pharmacy issued (so far).</summary>
    public async Task ReceiveAsync(NurUser me, long indentId)
    {
        await using var c = await _db.OpenAsync();
        var aid = await c.ExecuteScalarAsync<long?>("SELECT AdmissionId FROM ipd.PharmacyIndent WHERE IndentId = @indentId AND FacilityId = @f", new { indentId, f = me.FacilityId })
            ?? throw new NotFound("Request not found");
        await ForWardAsync(c, me, aid);
        var issued = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ipd.PharmacyIssue x JOIN ipd.PharmacyIndentLine l ON l.LineId = x.LineId WHERE l.IndentId = @indentId", new { indentId });
        if (issued == 0) throw new OpdConflict("Nothing is issued on this request yet.");
        await c.ExecuteAsync("UPDATE ipd.PharmacyIndent SET ReceivedAt = SYSUTCDATETIME(), ReceivedBy = @u WHERE IndentId = @indentId", new { indentId, u = me.Username });
    }

    /* ================================================================ drug returns */

    public async Task<List<ReturnableRow>> ReturnableAsync(NurUser me, long admissionId)
    {
        await using var c = await _db.OpenAsync();
        await ForWardAsync(c, me, admissionId);
        return await _ipbill.ReturnableAsync(admissionId, me.FacilityId);
    }

    public async Task<List<ReturnDto>> RequestReturnAsync(NurUser me, ReturnRequestIn b)
    {
        await using (var c = await _db.OpenAsync()) await ForChartAsync(c, me, b.AdmissionId);
        return await _ipbill.RequestReturnAsync(b, me.FacilityId, me.Username);
    }

    public async Task<List<ReturnDto>> ReturnsAsync(NurUser me, int? stationId, string? status)
    {
        await using var c = await _db.OpenAsync();
        var (filter, p) = await StationFilterAsync(c, me, stationId, "r.AdmissionId");
        p.Add("f", me.FacilityId); p.Add("st", (status ?? "open").ToLowerInvariant());
        var list = await IpBillingService.ReturnListAsync(c, "r.FacilityId = @f AND (@st = 'all' OR (@st = 'open' AND r.Status = 'REQUESTED') OR (@st = 'done' AND r.Status <> 'REQUESTED' AND r.RequestedAt >= DATEADD(day, -30, SYSUTCDATETIME())))" + filter, p);
        foreach (var r in list) r.Lines = (await IpBillingService.LoadReturn(c, null, r.Id)).Lines;
        return list;
    }

    public async Task WithdrawReturnAsync(NurUser me, long id)
    {
        await using var c = await _db.OpenAsync();
        var aid = await c.ExecuteScalarAsync<long?>("SELECT AdmissionId FROM ipd.PharmacyReturn WHERE ReturnId = @id AND FacilityId = @f", new { id, f = me.FacilityId }) ?? throw new NotFound("Return not found");
        await ForWardAsync(c, me, aid);
        await _ipbill.WithdrawReturnAsync(id, me.FacilityId, me.Username);
    }

    /* ================================================================ diet */

    private const string DietNow = @"OUTER APPLY (SELECT TOP 1 d.DietOrderId, d.DietCode, d.Notes, d.NpoUntil, d.StartAt, d.OrderedBy FROM nur.DietOrder d
             WHERE d.AdmissionId = a.AdmissionId AND d.EndAt IS NULL ORDER BY d.StartAt DESC) dn";

    /// <summary>Each patient of the station with the diet now, and how many patients are on each diet (for the kitchen).</summary>
    public async Task<object> DietBoardAsync(NurUser me, int? stationId)
    {
        await using var c = await _db.OpenAsync();
        var (filter, p) = await StationFilterAsync(c, me, stationId, "a.AdmissionId");
        p.Add("f", me.FacilityId);
        var rows = (await c.QueryAsync(@"SELECT a.AdmissionId AS admissionId, a.IpNo AS ipNo, pt.Uhid AS uhid, CONCAT_WS(' ', pt.FirstName, pt.MiddleName, pt.LastName) AS name,
                pt.GenderCode AS gender, pt.DateOfBirth AS dob, pc.Allergies AS allergies, pc.ChronicConditions AS conditions, a.Diagnosis AS diagnosis, doc.FullName AS doctorName,
                bd.Code AS bedCode, w.Name AS wardName, ns.Name AS stationName,
                dn.DietCode AS dietCode, lv.Name AS dietName, dn.Notes AS dietNotes, dn.NpoUntil AS npoUntil, dn.StartAt AS dietSince, dn.OrderedBy AS dietBy
              FROM ipd.Admission a JOIN pat.Patient pt ON pt.PatientId = a.PatientId LEFT JOIN emr.PatientClinical pc ON pc.PatientId = a.PatientId
              LEFT JOIN opd.Doctor doc ON doc.DoctorId = a.DoctorId
              OUTER APPLY (SELECT TOP 1 x.BedId FROM ipd.AdmissionBed x WHERE x.AdmissionId = a.AdmissionId ORDER BY CASE WHEN x.ToAt IS NULL THEN 0 ELSE 1 END, x.FromAt DESC) b
              LEFT JOIN ipd.Bed bd ON bd.BedId = b.BedId LEFT JOIN ipd.Room r ON r.RoomId = bd.RoomId LEFT JOIN ipd.Ward w ON w.WardId = r.WardId
              LEFT JOIN ipd.NursingStation ns ON ns.NursingStationId = w.NursingStationId
              " + DietNow + @" LEFT JOIN core.LookupValue lv ON lv.TypeCode = 'DIET_TYPE' AND lv.Code = dn.DietCode
             WHERE a.FacilityId = @f AND a.Status = 'ADMITTED'" + filter + " ORDER BY w.Name, bd.Code", p)).ToList();
        var types = await c.QueryAsync("SELECT Code AS code, Name AS name FROM core.LookupValue WHERE TypeCode = 'DIET_TYPE' AND IsActive = 1 ORDER BY SortOrder");
        var counts = rows.GroupBy(r => (string?)r.dietCode ?? "").Select(g => new { code = g.Key == "" ? null : g.Key, name = g.Key == "" ? "Not set" : (string?)g.First().dietName ?? g.Key, count = g.Count() })
            .OrderByDescending(x => x.count).ToList();
        return new { patients = rows, types, counts, canSet = me.CanChart || me.CanOrder || me.IsAdmin };
    }

    public async Task<object> SetDietAsync(NurUser me, DietInput b)
    {
        var code = b.DietCode?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(code)) throw Invalid("dietCode", "Choose the diet");
        var notes = b.Notes?.Trim(); if (notes is { Length: > 300 }) notes = notes[..300]; if (string.IsNullOrEmpty(notes)) notes = null;
        await using var c = await _db.OpenAsync();
        if (!me.CanOrder && !me.IsAdmin) await ForChartAsync(c, me, b.AdmissionId);
        else
        {
            var a = await AdmissionAsync(c, me.FacilityId, b.AdmissionId) ?? throw new NotFound("Admission not found");
            if (a.Status != "ADMITTED") throw new OpdConflict("This patient is not admitted any more.");
        }
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core.LookupValue WHERE TypeCode = 'DIET_TYPE' AND Code = @code AND IsActive = 1", new { code }) == 0)
            throw Invalid("dietCode", "Choose the diet from the list");
        DateTime? npo = code == "NPO" ? b.NpoUntil : null;
        if (npo is { } n && (n < DateTime.UtcNow.AddMinutes(-5) || n > DateTime.UtcNow.AddDays(7))) throw Invalid("npoUntil", "Nil by mouth until: a time in the next 7 days");
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await c.ExecuteAsync("UPDATE nur.DietOrder SET EndAt = SYSUTCDATETIME(), EndedBy = @u WHERE AdmissionId = @aid AND EndAt IS NULL", new { aid = b.AdmissionId, u = me.Username }, tx);
        var id = await c.ExecuteScalarAsync<long>("INSERT nur.DietOrder (AdmissionId, DietCode, Notes, NpoUntil, OrderedBy) OUTPUT INSERTED.DietOrderId VALUES (@aid, @code, @notes, @npo, @u)",
            new { aid = b.AdmissionId, code, notes, npo, u = me.Username }, tx);
        await tx.CommitAsync();
        return new { id };
    }

    public async Task<object> DietHistoryAsync(NurUser me, long admissionId)
    {
        await using var c = await _db.OpenAsync();
        _ = await AdmissionAsync(c, me.FacilityId, admissionId) ?? throw new NotFound("Admission not found");
        return await c.QueryAsync(@"SELECT d.DietOrderId AS id, d.DietCode AS dietCode, lv.Name AS dietName, d.Notes AS notes, d.NpoUntil AS npoUntil, d.StartAt AS startAt, d.OrderedBy AS orderedBy,
                d.EndAt AS endAt, d.EndedBy AS endedBy
              FROM nur.DietOrder d LEFT JOIN core.LookupValue lv ON lv.TypeCode = 'DIET_TYPE' AND lv.Code = d.DietCode WHERE d.AdmissionId = @admissionId ORDER BY d.StartAt DESC", new { admissionId });
    }
}
