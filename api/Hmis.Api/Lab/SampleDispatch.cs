using System.Data;
using Dapper;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Lab;

public sealed record DispatchCreate(List<long>? SampleIds, string? FromPoint, string? CarriedBy, string? BoxTemp, string? Note);
public sealed record DispatchReceive(List<long>? SampleIds, bool Close, string? Note);
public sealed record HomeCollectStatus(string? Status, string? Outcome, string? Reason);

internal sealed class HomeVisitRow
{
    public long Id { get; set; }
    public string VisitNo { get; set; } = "";
    public long PatientId { get; set; }
    public int FacilityId { get; set; }
    public string ServiceCode { get; set; } = "";
    public string Status { get; set; } = "";
    public string? AssignedTo { get; set; }
}

/// <summary>
/// Change 098: collected samples sent to the lab in a dispatch (bag or box) and received there sample by sample;
/// home collection visits (service SAMPLE) for the phlebotomist.
/// </summary>
public sealed partial class LabService
{
    /// <summary>Works out a dispatch's status from its samples: RECEIVED when none are still on the way or missing,
    /// PARTIAL when the lab closed receiving with samples missing, SENT otherwise.</summary>
    private static Task DispatchStatus(SqlConnection c, IDbTransaction? tx, long sampleId, string by) =>
        c.ExecuteAsync(@"UPDATE d SET Status = CASE WHEN NOT EXISTS (SELECT 1 FROM lab.DispatchSample x WHERE x.DispatchId = d.DispatchId AND x.Status IN ('SENT', 'MISSING')) THEN 'RECEIVED'
                                              WHEN EXISTS (SELECT 1 FROM lab.DispatchSample x WHERE x.DispatchId = d.DispatchId AND x.Status = 'MISSING') THEN 'PARTIAL' ELSE 'SENT' END,
                                ReceivedAt = ISNULL(d.ReceivedAt, SYSUTCDATETIME()), ReceivedBy = ISNULL(d.ReceivedBy, @by)
              FROM lab.Dispatch d JOIN lab.DispatchSample ds ON ds.DispatchId = d.DispatchId WHERE ds.SampleId = @sampleId", new { sampleId, by }, tx);

    private const string ToSendSql = @"
        SELECT sm.SampleId AS id, sm.SampleNo AS sampleNo, sm.SampleTypeCode AS sampleTypeCode, sm.ContainerCode AS containerCode, sm.Priority AS priority,
               sm.CollectedAt AS collectedAt, sm.CollectedBy AS collectedBy, sm.CollectedPoint AS collectedPoint, p.Uhid AS uhid,
               CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS patientName, p.GenderCode AS gender, p.DateOfBirth AS dob,
               (SELECT STRING_AGG(lo.ServiceName, ', ') FROM lab.LabOrder lo WHERE lo.SampleId = sm.SampleId AND lo.Status <> 'CANCELLED') AS tests
          FROM lab.Sample sm JOIN pat.Patient p ON p.PatientId = sm.PatientId";

    /// <summary>Collected samples not yet in the lab and not yet sent (last 7 days), optionally from one collection point.</summary>
    public async Task<object> ToSendAsync(int facilityId, string? point)
    {
        await using var c = await _db.OpenAsync();
        var pt = Clean(point, 40);
        var rows = await c.QueryAsync(ToSendSql + @"
             WHERE sm.FacilityId = @facilityId AND sm.Status = 'COLLECTED' AND sm.CollectedAt >= DATEADD(DAY, -7, SYSUTCDATETIME())
               AND NOT EXISTS (SELECT 1 FROM lab.DispatchSample ds WHERE ds.SampleId = sm.SampleId)
               AND (@pt IS NULL OR sm.CollectedPoint = @pt)
             ORDER BY CASE sm.Priority WHEN 'URGENT' THEN 0 ELSE 1 END, sm.CollectedAt", new { facilityId, pt });
        var points = await c.QueryAsync<string>(@"SELECT DISTINCT CollectedPoint FROM lab.Sample WHERE FacilityId = @facilityId AND CollectedPoint IS NOT NULL
              AND CollectedAt >= DATEADD(DAY, -30, SYSUTCDATETIME()) ORDER BY CollectedPoint", new { facilityId });
        return new { rows, points };
    }

    public async Task<object> CreateDispatchAsync(DispatchCreate b, int facilityId, string by)
    {
        var ids = (b.SampleIds ?? new()).Distinct().ToArray();
        if (ids.Length == 0) throw Invalid("sampleIds", "Tick the samples going in the bag");
        var from = Clean(b.FromPoint, 40) ?? throw Invalid("fromPoint", "Say where the samples are sent from");
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var rows = (await c.QueryAsync<(long Id, string No, string Status, int Fac, int InBag)>(@"SELECT sm.SampleId, sm.SampleNo, sm.Status, sm.FacilityId,
                (SELECT COUNT(*) FROM lab.DispatchSample ds WHERE ds.SampleId = sm.SampleId) FROM lab.Sample sm WITH (UPDLOCK) WHERE sm.SampleId IN @ids", new { ids }, tx)).ToList();
        if (rows.Count != ids.Length || rows.Any(r => r.Fac != facilityId)) throw new NotFound("One of the samples is not in the list any more");
        var bad = rows.FirstOrDefault(r => r.Status != "COLLECTED");
        if (bad.Id != 0) throw new OpdConflict($"Sample {bad.No} is {(bad.Status == "RECEIVED" ? "already in the lab" : "rejected")}. Refresh the list.");
        var sent = rows.FirstOrDefault(r => r.InBag > 0);
        if (sent.Id != 0) throw new OpdConflict($"Sample {sent.No} is already in another dispatch. Refresh the list.");
        var today = Today;
        var p = new DynamicParameters();
        p.Add("@FacilityId", facilityId); p.Add("@CounterDate", today.ToDateTime(TimeOnly.MinValue), DbType.Date);
        p.Add("@Kind", "LABDISP"); p.Add("@ScopeId", 0); p.Add("@Number", dbType: DbType.Int32, direction: ParameterDirection.Output);
        await c.ExecuteAsync("opd.usp_NextDailyNumber", p, tx, commandType: CommandType.StoredProcedure);
        var no = "D" + today.ToString("yyMMdd") + p.Get<int>("@Number").ToString("D3");
        var id = await c.ExecuteScalarAsync<long>(@"INSERT lab.Dispatch (DispatchNo, FacilityId, FromPoint, CarriedBy, BoxTemp, Note, SentBy)
            OUTPUT INSERTED.DispatchId VALUES (@no, @facilityId, @from, @carried, @temp, @note, @by)",
            new { no, facilityId, from, carried = Clean(b.CarriedBy, 80), temp = Clean(b.BoxTemp, 20), note = Clean(b.Note, 300), by }, tx);
        await c.ExecuteAsync("INSERT lab.DispatchSample (DispatchId, SampleId) SELECT @id, SampleId FROM lab.Sample WHERE SampleId IN @ids", new { id, ids }, tx);
        await Audit(c, tx, "LabDispatch", no, "C", null, new { from, samples = rows.Select(r => r.No).ToArray() }, by);
        await tx.CommitAsync();
        return await DispatchAsync(id, null, facilityId);
    }

    private const string DispatchSql = @"
        SELECT d.DispatchId AS id, d.DispatchNo AS dispatchNo, d.FromPoint AS fromPoint, d.CarriedBy AS carriedBy, d.BoxTemp AS boxTemp, d.Note AS note, d.Status AS status,
               d.SentAt AS sentAt, d.SentBy AS sentBy, ISNULL(us.DisplayName, d.SentBy) AS sentByName, d.ReceivedAt AS receivedAt, d.ReceivedBy AS receivedBy, d.ReceiveNote AS receiveNote,
               (SELECT COUNT(*) FROM lab.DispatchSample x WHERE x.DispatchId = d.DispatchId) AS samples,
               (SELECT COUNT(*) FROM lab.DispatchSample x WHERE x.DispatchId = d.DispatchId AND x.Status = 'RECEIVED') AS received,
               (SELECT COUNT(*) FROM lab.DispatchSample x WHERE x.DispatchId = d.DispatchId AND x.Status = 'MISSING') AS missing,
               (SELECT COUNT(*) FROM lab.DispatchSample x WHERE x.DispatchId = d.DispatchId AND x.Status = 'REJECTED') AS rejected,
               (SELECT COUNT(*) FROM lab.DispatchSample x JOIN lab.Sample s ON s.SampleId = x.SampleId WHERE x.DispatchId = d.DispatchId AND s.Priority = 'URGENT') AS urgent
          FROM lab.Dispatch d LEFT JOIN sec.AppUser us ON us.Username = d.SentBy";

    /// <summary>Dispatches still on the way or with samples missing, and those sent on the chosen day.</summary>
    public async Task<object> DispatchesAsync(int facilityId, DateOnly? date)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(DispatchSql + @" WHERE d.FacilityId = @facilityId
               AND (d.Status IN ('SENT', 'PARTIAL') OR CAST(DATEADD(MINUTE, @off, d.SentAt) AS date) = @day)
             ORDER BY CASE d.Status WHEN 'SENT' THEN 0 WHEN 'PARTIAL' THEN 1 ELSE 2 END, d.SentAt DESC",
            new { facilityId, off = _utcOffsetMinutes, day = date ?? Today });
    }

    public async Task<object> DispatchAsync(long? id, string? no, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var n = Clean(no, 20);
        dynamic? d = await c.QuerySingleOrDefaultAsync(DispatchSql + " WHERE d.FacilityId = @facilityId AND (d.DispatchId = @id OR d.DispatchNo = @n)", new { facilityId, id, n });
        if (d == null) throw new NotFound(n is null ? "Dispatch not found" : $"No dispatch {n}");
        long did = d.id;
        var lines = await c.QueryAsync(ToSendSql.Replace("FROM lab.Sample sm", "FROM lab.DispatchSample ds JOIN lab.Sample sm ON sm.SampleId = ds.SampleId")
            .Replace("SELECT sm.SampleId AS id,", "SELECT ds.Status AS lineStatus, ds.ReceivedAt AS receivedAt, ds.ReceivedBy AS receivedBy, sm.Status AS sampleStatus, sm.RejectReason AS rejectReason, sm.SampleId AS id,")
            + " WHERE ds.DispatchId = @did ORDER BY CASE sm.Priority WHEN 'URGENT' THEN 0 ELSE 1 END, sm.SampleNo", new { did });
        return new { dispatch = d, lines };
    }

    /// <summary>The lab receives samples from a dispatch. With Close, samples not received are marked missing.</summary>
    public async Task<object> ReceiveDispatchAsync(long id, DispatchReceive b, int facilityId, string by)
    {
        var ids = (b.SampleIds ?? new()).Distinct().ToArray();
        if (ids.Length == 0 && !b.Close) throw Invalid("sampleIds", "Tick or scan the samples that came");
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var d = await c.QuerySingleOrDefaultAsync<(long Id, string No, int Fac, string Status)>("SELECT DispatchId, DispatchNo, FacilityId, Status FROM lab.Dispatch WITH (UPDLOCK) WHERE DispatchId = @id", new { id }, tx);
        if (d.Id == 0 || d.Fac != facilityId) throw new NotFound("Dispatch not found");
        if (ids.Length > 0)
        {
            var lines = (await c.QueryAsync<(long SampleId, string No, string Line, string Sample)>(@"SELECT sm.SampleId, sm.SampleNo, ds.Status, sm.Status FROM lab.DispatchSample ds
                    JOIN lab.Sample sm WITH (UPDLOCK) ON sm.SampleId = ds.SampleId WHERE ds.DispatchId = @id AND ds.SampleId IN @ids", new { id, ids }, tx)).ToList();
            if (lines.Count != ids.Length) throw Invalid("sampleIds", "One of the samples is not in this dispatch");
            var rej = lines.FirstOrDefault(l => l.Sample == "REJECTED");
            if (rej.SampleId != 0) throw new OpdConflict($"Sample {rej.No} was rejected. Collect a new sample.");
            var todo = lines.Where(l => l.Line is "SENT" or "MISSING").Select(l => l.SampleId).ToArray();
            if (todo.Length > 0)
            {
                await c.ExecuteAsync(@"UPDATE lab.DispatchSample SET Status = 'RECEIVED', ReceivedAt = SYSUTCDATETIME(), ReceivedBy = @by WHERE DispatchId = @id AND SampleId IN @todo;
                    UPDATE lab.Sample SET Status = 'RECEIVED', ReceivedAt = SYSUTCDATETIME(), ReceivedBy = @by WHERE SampleId IN @todo AND Status = 'COLLECTED';
                    UPDATE lab.LabOrder SET Status = 'RECEIVED' WHERE SampleId IN @todo AND Status = 'COLLECTED';", new { id, todo, by }, tx);
            }
        }
        if (b.Close)
            await c.ExecuteAsync("UPDATE lab.DispatchSample SET Status = 'MISSING' WHERE DispatchId = @id AND Status = 'SENT'", new { id }, tx);
        await c.ExecuteAsync(@"UPDATE lab.Dispatch SET Status = CASE WHEN NOT EXISTS (SELECT 1 FROM lab.DispatchSample x WHERE x.DispatchId = @id AND x.Status IN ('SENT', 'MISSING')) THEN 'RECEIVED'
                    WHEN EXISTS (SELECT 1 FROM lab.DispatchSample x WHERE x.DispatchId = @id AND x.Status = 'MISSING') THEN 'PARTIAL' ELSE 'SENT' END,
                ReceivedAt = ISNULL(ReceivedAt, SYSUTCDATETIME()), ReceivedBy = ISNULL(ReceivedBy, @by), ReceiveNote = ISNULL(@note, ReceiveNote) WHERE DispatchId = @id",
            new { id, by, note = Clean(b.Note, 300) }, tx);
        await Audit(c, tx, "LabDispatch", d.No, "U", new { status = d.Status }, new { received = ids.Length, close = b.Close }, by, Clean(b.Note, 300));
        await tx.CommitAsync();
        return await DispatchAsync(id, null, facilityId);
    }

    // ================================================================== home collection

    private const string HomeSql = @"
        SELECT h.HomeVisitId AS id, h.VisitNo AS visitNo, h.Details AS details, h.Address AS address, h.Pin AS pin, h.Landmark AS landmark,
               h.ContactName AS contactName, h.ContactPhone AS contactPhone, h.VisitDate AS visitDate, CONVERT(varchar(5), h.TimeFrom, 108) AS timeFrom, CONVERT(varchar(5), h.TimeTo, 108) AS timeTo,
               h.Charges AS charges, h.AssignedTo AS assignedTo, h.AssignedName AS assignedName, h.Status AS status, h.Outcome AS outcome, h.DoneAt AS doneAt, h.CancelReason AS cancelReason,
               p.Uhid AS uhid, CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName) AS patientName, p.GenderCode AS gender, p.DateOfBirth AS dob, p.Mobile AS mobile,
               (SELECT COUNT(*) FROM lab.LabOrder lo WHERE lo.PatientId = h.PatientId AND lo.FacilityId = h.FacilityId AND lo.Status = 'ORDERED') AS toCollect,
               (SELECT COUNT(*) FROM lab.Sample sm WHERE sm.HomeVisitId = h.HomeVisitId AND sm.Status <> 'REJECTED') AS samples
          FROM opd.HomeVisit h JOIN pat.Patient p ON p.PatientId = h.PatientId";

    /// <summary>Home sample collection visits for a day, with open visits from earlier days; mine = assigned to me.</summary>
    public async Task<object> HomeCollectionsAsync(int facilityId, DateOnly? date, bool mine, string by)
    {
        await using var c = await _db.OpenAsync();
        var day = date ?? Today;
        var rows = await c.QueryAsync(HomeSql + @" WHERE h.FacilityId = @facilityId AND h.ServiceCode = 'SAMPLE'
               AND (h.VisitDate = @day OR (h.VisitDate < @day AND h.Status IN ('BOOKED', 'ASSIGNED', 'ON_THE_WAY') AND @day = @today))
               AND (@mine = 0 OR h.AssignedTo = @by)
             ORDER BY CASE h.Status WHEN 'ON_THE_WAY' THEN 0 WHEN 'ASSIGNED' THEN 1 WHEN 'BOOKED' THEN 2 WHEN 'DONE' THEN 3 ELSE 4 END, h.VisitDate, h.TimeFrom, h.HomeVisitId",
            new { facilityId, day = day.ToDateTime(TimeOnly.MinValue), today = Today.ToDateTime(TimeOnly.MinValue), mine = mine ? 1 : 0, by });
        return rows;
    }

    /// <summary>One home visit with the patient's tests waiting for a sample and the samples taken on the visit.</summary>
    public async Task<object> HomeCollectionAsync(long id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        dynamic? h = await c.QuerySingleOrDefaultAsync(HomeSql + " WHERE h.HomeVisitId = @id AND h.FacilityId = @facilityId AND h.ServiceCode = 'SAMPLE'", new { id, facilityId });
        if (h == null) throw new NotFound("Home collection visit not found");
        string uhid = h.uhid;
        var orders = await c.QueryAsync<LabOrderDto>(OrderSql + @" WHERE lo.FacilityId = @facilityId AND p.Uhid = @uhid
               AND (lo.Status = 'ORDERED' OR sm.HomeVisitId = @id) ORDER BY CASE lo.Status WHEN 'ORDERED' THEN 0 ELSE 1 END, lo.OrderedAt", new { facilityId, uhid, id });
        return new { visit = h, orders };
    }

    /// <summary>The phlebotomist takes the visit (ASSIGNED to me), sets off (ON_THE_WAY), closes it (DONE, with what was done) or cancels it.</summary>
    public async Task HomeCollectionStatusAsync(long id, HomeCollectStatus b, int facilityId, string by)
    {
        var st = (b.Status ?? "").Trim().ToUpperInvariant();
        await using var c = await _db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var h = await c.QuerySingleOrDefaultAsync<HomeVisitRow>("SELECT HomeVisitId AS Id, VisitNo, PatientId, FacilityId, ServiceCode, Status, AssignedTo FROM opd.HomeVisit WITH (UPDLOCK) WHERE HomeVisitId = @id", new { id }, tx);
        if (h is null || h.FacilityId != facilityId || h.ServiceCode != "SAMPLE") throw new NotFound("Home collection visit not found");
        if (h.Status is "DONE" or "CANCELLED") throw new OpdConflict($"Home visit {h.VisitNo} is closed");
        var name = await c.ExecuteScalarAsync<string?>("SELECT DisplayName FROM sec.AppUser WHERE Username = @by", new { by }, tx) ?? by;
        switch (st)
        {
            case "ASSIGNED":
                await c.ExecuteAsync("UPDATE opd.HomeVisit SET Status = 'ASSIGNED', AssignedTo = @by, AssignedName = @name, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE HomeVisitId = @id", new { id, by, name }, tx);
                break;
            case "ON_THE_WAY":
                await c.ExecuteAsync(@"UPDATE opd.HomeVisit SET Status = 'ON_THE_WAY', AssignedTo = ISNULL(AssignedTo, @by), AssignedName = ISNULL(AssignedName, @name), UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                    WHERE HomeVisitId = @id", new { id, by, name }, tx);
                break;
            case "DONE":
                var outcome = Clean(b.Outcome, 300) ?? throw Invalid("outcome", "Write what was done (for example: patient not at home, sample refused)");
                await c.ExecuteAsync(@"UPDATE opd.HomeVisit SET Status = 'DONE', Outcome = LEFT(CONCAT(Outcome + N'; ', @outcome), 300), AssignedTo = ISNULL(AssignedTo, @by), AssignedName = ISNULL(AssignedName, @name),
                    DoneAt = SYSUTCDATETIME(), DoneBy = @by, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE HomeVisitId = @id", new { id, by, name, outcome }, tx);
                break;
            case "CANCELLED":
                var why = Clean(b.Reason, 150) ?? throw Invalid("reason", "Say why the visit is cancelled");
                if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM lab.Sample WHERE HomeVisitId = @id AND Status <> 'REJECTED'", new { id }, tx) > 0)
                    throw new OpdConflict("Samples were already taken on this visit. Close it as done instead.");
                await c.ExecuteAsync("UPDATE opd.HomeVisit SET Status = 'CANCELLED', CancelReason = @why, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE HomeVisitId = @id", new { id, why, by }, tx);
                break;
            default: throw Invalid("status", "That change is not allowed");
        }
        await Audit(c, tx, "HomeVisit", h.VisitNo, "U", new { status = h.Status }, new { status = st }, by, Clean(b.Reason ?? b.Outcome, 300));
        await tx.CommitAsync();
    }
}
