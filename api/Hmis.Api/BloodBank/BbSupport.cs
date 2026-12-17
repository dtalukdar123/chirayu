using System.Data;
using System.Globalization;
using System.Text.Json;
using Dapper;
using Hmis.Api.Data;
using Hmis.Api.Framework;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.BloodBank;

/* ======================================================================== models (change 072) */
public sealed class BbEquipmentDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public string? Location { get; set; }
    public string? SerialNo { get; set; }
    public string? Make { get; set; }
    public decimal? MinTemp { get; set; }
    public decimal? MaxTemp { get; set; }
    public int? LogHours { get; set; }
    public DateTime? CalibratedOn { get; set; }
    public DateTime? CalibrationDue { get; set; }
    public string Status { get; set; } = "ACTIVE";
    public string? Note { get; set; }
    public DateTime? LastReadAt { get; set; }
    public decimal? LastTemp { get; set; }
    public bool LastOut { get; set; }
    public bool LogDue { get; set; }
    public bool CalibrationOverdue { get; set; }
    public int OutToday { get; set; }
}
public sealed class BbTempLogDto
{
    public long Id { get; set; }
    public int EquipmentId { get; set; }
    public string? Equipment { get; set; }
    public DateTime ReadAt { get; set; }
    public decimal TempC { get; set; }
    public bool OutOfRange { get; set; }
    public string? Action { get; set; }
    public string ReadBy { get; set; } = "";
}
public sealed class BbEquipmentEventDto
{
    public long Id { get; set; }
    public int EquipmentId { get; set; }
    public string Kind { get; set; } = "";
    public DateTime EventDate { get; set; }
    public string Note { get; set; } = "";
    public string? DoneBy { get; set; }
    public DateTime? NextDue { get; set; }
    public string CreatedBy { get; set; } = "";
}
public sealed record BbEquipmentEdit(string? Code, string? Name, string? Kind, string? Location, string? SerialNo, string? Make, decimal? MinTemp, decimal? MaxTemp,
    int? LogHours, DateOnly? CalibratedOn, DateOnly? CalibrationDue, string? Status, string? Note);
public sealed record BbTempInput(decimal? TempC, DateTime? ReadAt, string? Action);
public sealed record BbEquipmentEventInput(string? Kind, DateOnly? EventDate, string? Note, string? DoneBy, DateOnly? NextDue);

public sealed class BbSupplyDto
{
    public int Id { get; set; }
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Make { get; set; }
    public string? Marker { get; set; }
    public string? BagType { get; set; }
    public string UnitText { get; set; } = "";
    public int ReorderLevel { get; set; }
    public bool Active { get; set; }
    public int Balance { get; set; }
    public int UsableBalance { get; set; }
    public DateTime? NearestExpiry { get; set; }
    public bool Low { get; set; }
    public List<BbSupplyLotDto> Lots { get; set; } = new();
}
public sealed class BbSupplyLotDto
{
    public long Id { get; set; }
    public int SupplyId { get; set; }
    public string LotNo { get; set; } = "";
    public DateTime Expiry { get; set; }
    public int Received { get; set; }
    public int Balance { get; set; }
    public string? Supplier { get; set; }
    public string? InvoiceNo { get; set; }
    public string? LotQc { get; set; }
    public DateTime ReceivedAt { get; set; }
    public string ReceivedBy { get; set; } = "";
    public bool Expired { get; set; }
    public bool ExpiringSoon { get; set; }
}
public sealed class BbSupplyMoveDto
{
    public long Id { get; set; }
    public string Kind { get; set; } = "";
    public int Qty { get; set; }
    public string? Ref { get; set; }
    public string? Note { get; set; }
    public DateTime At { get; set; }
    public string By { get; set; } = "";
    public string LotNo { get; set; } = "";
}
public sealed record BbSupplyEdit(string? Kind, string? Name, string? Make, string? Marker, string? BagType, string? UnitText, int? ReorderLevel, bool? Active);
public sealed record BbLotReceive(string? LotNo, DateOnly? Expiry, int? Qty, string? Supplier, string? InvoiceNo, string? LotQc);
public sealed record BbLotMove(string? Kind, int? Qty, string? Note);

public sealed class BbRecallDto
{
    public int Id { get; set; }
    public string DonorNo { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Gender { get; set; }
    public string? Mobile { get; set; }
    public string? BloodGroup { get; set; }
    public string? PreferredContact { get; set; }
    public int Donations { get; set; }
    public DateTime? LastDonatedAt { get; set; }
    public DateTime? DeferredUntil { get; set; }
    public DateTime? NextEligible { get; set; }
    public DateTime? LastContactAt { get; set; }
    public string? LastOutcome { get; set; }
    public DateTime? CallbackOn { get; set; }
}
public sealed class BbContactDto
{
    public long Id { get; set; }
    public int DonorId { get; set; }
    public string Method { get; set; } = "";
    public string Outcome { get; set; } = "";
    public DateTime? CallbackOn { get; set; }
    public string? Note { get; set; }
    public DateTime At { get; set; }
    public string By { get; set; } = "";
}
public sealed record BbContactInput(string? Method, string? Outcome, DateOnly? CallbackOn, string? Note);
public sealed record BbRecallSend(List<int>? DonorIds, string? Channel, string? Need);

public sealed record BbRegister(string Kind, string Title, List<string[]> Columns, IEnumerable<IDictionary<string, object?>> Rows);

/// <summary>
/// Blood centre support (change 072): equipment and temperature logs, blood bags / TTI kits / reagents in lots,
/// statutory registers and the monthly report, and donor recall.
/// </summary>
public sealed class BbSupportService
{
    private readonly Db _db;
    private readonly int _off;

    public BbSupportService(Db db, IConfiguration cfg)
    {
        _db = db;
        _off = cfg.GetValue("Hospital:UtcOffsetMinutes", 330);
    }

    private DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(_off));
    private DateTime Utc(DateOnly d) => d.ToDateTime(TimeOnly.MinValue).AddMinutes(-_off);
    private static string? Clean(string? s, int max) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static ValidationFailed Invalid(string field, string message) => new(new Dictionary<string, string[]> { [field] = new[] { message } });

    private static Task Audit(SqlConnection c, IDbTransaction? tx, string entity, string key, string action, object? values, string by, string? reason = null) =>
        c.ExecuteAsync(@"INSERT audit.ChangeLog (EntityName, EntityKey, Action, Reason, OldValues, NewValues, ChangedBy) VALUES (@entity, @key, @action, @reason, NULL, @json, @by)",
            new { entity, key, action, json = values is null ? null : JsonSerializer.Serialize(values), by, reason }, tx);

    // ================================================================== equipment and temperature
    private static readonly string[] Kinds = { "REFRIGERATOR", "DEEP_FREEZER", "PLATELET_AGITATOR", "CENTRIFUGE", "PLASMA_THAWER", "WATER_BATH", "INCUBATOR", "OTHER" };

    private string EquipmentSql => $@"SELECT e.EquipmentId AS Id, e.Code, e.Name, e.Kind, e.Location, e.SerialNo, e.Make, e.MinTemp, e.MaxTemp, e.LogHours,
               e.CalibratedOn, e.CalibrationDue, e.Status, e.Note, l.ReadAt AS LastReadAt, l.TempC AS LastTemp, ISNULL(l.OutOfRange, 0) AS LastOut,
               CAST(CASE WHEN e.Status = 'ACTIVE' AND e.LogHours IS NOT NULL AND (l.ReadAt IS NULL OR l.ReadAt < DATEADD(hour, -e.LogHours, SYSUTCDATETIME())) THEN 1 ELSE 0 END AS bit) AS LogDue,
               CAST(CASE WHEN e.Status <> 'RETIRED' AND e.CalibrationDue < CAST(DATEADD(minute, {_off}, SYSUTCDATETIME()) AS date) THEN 1 ELSE 0 END AS bit) AS CalibrationOverdue,
               (SELECT COUNT(*) FROM bb.TempLog x WHERE x.EquipmentId = e.EquipmentId AND x.OutOfRange = 1 AND x.ReadAt >= @dayStart) AS OutToday
          FROM bb.Equipment e
          OUTER APPLY (SELECT TOP (1) t.ReadAt, t.TempC, t.OutOfRange FROM bb.TempLog t WHERE t.EquipmentId = e.EquipmentId ORDER BY t.ReadAt DESC) l";

    public async Task<IEnumerable<BbEquipmentDto>> EquipmentAsync(int facilityId, bool all)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<BbEquipmentDto>(EquipmentSql + " WHERE e.FacilityId = @facilityId AND (@all = 1 OR e.Status <> 'RETIRED') ORDER BY e.Status, e.Kind, e.Name",
            new { facilityId, all, dayStart = Utc(Today) });
    }

    private async Task<BbEquipmentDto> OneEquipment(SqlConnection c, int id, int facilityId) =>
        await c.QuerySingleOrDefaultAsync<BbEquipmentDto>(EquipmentSql + " WHERE e.EquipmentId = @id AND e.FacilityId = @facilityId", new { id, facilityId, dayStart = Utc(Today) })
        ?? throw new NotFound("Equipment not found");

    public async Task<object> EquipmentDetailAsync(int id, int facilityId, DateOnly? from, DateOnly? to)
    {
        await using var c = await _db.OpenAsync();
        var e = await OneEquipment(c, id, facilityId);
        var t = to ?? Today; var f = from ?? t.AddDays(-6);
        var logs = await c.QueryAsync<BbTempLogDto>(@"SELECT LogId AS Id, EquipmentId, ReadAt, TempC, OutOfRange, Action, ReadBy FROM bb.TempLog
              WHERE EquipmentId = @id AND ReadAt >= @a AND ReadAt < @b ORDER BY ReadAt DESC", new { id, a = Utc(f), b = Utc(t.AddDays(1)) });
        var events = await c.QueryAsync<BbEquipmentEventDto>(@"SELECT EventId AS Id, EquipmentId, Kind, EventDate, Note, DoneBy, NextDue, CreatedBy FROM bb.EquipmentEvent
              WHERE EquipmentId = @id ORDER BY EventDate DESC, EventId DESC", new { id });
        return new { equipment = e, logs, events, from = f, to = t };
    }

    public async Task<BbEquipmentDto> SaveEquipmentAsync(int? id, BbEquipmentEdit b, int facilityId, string by)
    {
        var errs = new Dictionary<string, string[]>();
        var code = Clean(b.Code, 20)?.ToUpperInvariant(); if (code is null) errs["code"] = new[] { "Write a short code, e.g. BBR-01" };
        var name = Clean(b.Name, 100); if (name is null) errs["name"] = new[] { "Write the name" };
        var kind = Clean(b.Kind, 20)?.ToUpperInvariant(); if (kind is null || !Kinds.Contains(kind)) errs["kind"] = new[] { "Choose the kind of equipment" };
        var status = (Clean(b.Status, 8) ?? "ACTIVE").ToUpperInvariant(); if (status is not ("ACTIVE" or "DOWN" or "RETIRED")) errs["status"] = new[] { "Active, down or retired" };
        if (b.MinTemp is not null && b.MaxTemp is not null && b.MinTemp >= b.MaxTemp) errs["maxTemp"] = new[] { "The highest temperature must be above the lowest" };
        if ((b.MinTemp is null) != (b.MaxTemp is null)) errs["maxTemp"] = new[] { "Give both the lowest and the highest temperature, or neither" };
        if (b.LogHours is not null && (b.LogHours < 1 || b.LogHours > 24)) errs["logHours"] = new[] { "Every 1 to 24 hours" };
        if (b.LogHours is not null && b.MinTemp is null) errs["minTemp"] = new[] { "A temperature log needs the allowed range" };
        if (errs.Count > 0) throw new ValidationFailed(errs);
        await using var c = await _db.OpenAsync();
        var p = new { id, facilityId, code, name, kind, loc = Clean(b.Location, 100), serial = Clean(b.SerialNo, 60), make = Clean(b.Make, 100), min = b.MinTemp, max = b.MaxTemp,
                      hours = b.LogHours, cal = b.CalibratedOn?.ToDateTime(TimeOnly.MinValue), due = b.CalibrationDue?.ToDateTime(TimeOnly.MinValue), status, note = Clean(b.Note, 300), by };
        try
        {
            if (id is null)
                id = await c.ExecuteScalarAsync<int>(@"INSERT bb.Equipment (FacilityId, Code, Name, Kind, Location, SerialNo, Make, MinTemp, MaxTemp, LogHours, CalibratedOn, CalibrationDue, Status, Note, CreatedBy)
                    OUTPUT INSERTED.EquipmentId VALUES (@facilityId, @code, @name, @kind, @loc, @serial, @make, @min, @max, @hours, @cal, @due, @status, @note, @by)", p);
            else if (await c.ExecuteAsync(@"UPDATE bb.Equipment SET Code = @code, Name = @name, Kind = @kind, Location = @loc, SerialNo = @serial, Make = @make, MinTemp = @min, MaxTemp = @max,
                    LogHours = @hours, CalibratedOn = @cal, CalibrationDue = @due, Status = @status, Note = @note, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
                  WHERE EquipmentId = @id AND FacilityId = @facilityId", p) == 0) throw new NotFound("Equipment not found");
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627) { throw Invalid("code", $"Code {code} is already used"); }
        await Audit(c, null, "BbEquipment", id.ToString()!, "U", p, by);
        return await OneEquipment(c, id!.Value, facilityId);
    }

    /// <summary>A temperature reading. Out of range needs the action taken (unit moved, engineer called …).</summary>
    public async Task<BbEquipmentDto> LogTempAsync(int id, BbTempInput b, int facilityId, string by)
    {
        await using var c = await _db.OpenAsync();
        var e = await OneEquipment(c, id, facilityId);
        if (e.Status == "RETIRED") throw new OpdConflict($"{e.Name} is retired.");
        if (e.MinTemp is null) throw new OpdConflict($"{e.Name} has no temperature range; set it in the equipment details first.");
        if (b.TempC is not { } t || t < -100 || t > 100) throw Invalid("tempC", "Write the temperature in °C");
        var at = b.ReadAt ?? DateTime.UtcNow;
        if (at > DateTime.UtcNow.AddMinutes(5)) throw Invalid("readAt", "The reading time is in the future");
        if (at < DateTime.UtcNow.AddDays(-2)) throw Invalid("readAt", "A reading older than 2 days cannot be entered");
        var outside = t < e.MinTemp || t > e.MaxTemp;
        var action = Clean(b.Action, 300);
        if (outside && action is null) throw Invalid("action", $"{t} °C is outside {e.MinTemp} to {e.MaxTemp} °C: write the action taken");
        await c.ExecuteAsync("INSERT bb.TempLog (EquipmentId, ReadAt, TempC, OutOfRange, Action, ReadBy) VALUES (@id, @at, @t, @outside, @action, @by)", new { id, at, t, outside, action, by });
        return await OneEquipment(c, id, facilityId);
    }

    public async Task<BbEquipmentDto> AddEventAsync(int id, BbEquipmentEventInput b, int facilityId, string by)
    {
        await using var c = await _db.OpenAsync();
        var e = await OneEquipment(c, id, facilityId);
        var kind = Clean(b.Kind, 12)?.ToUpperInvariant();
        if (kind is not ("CALIBRATION" or "MAINTENANCE" or "BREAKDOWN" or "REPAIR")) throw Invalid("kind", "Calibration, maintenance, breakdown or repair");
        var note = Clean(b.Note, 500) ?? throw Invalid("note", "Write what was done or found");
        var date = b.EventDate ?? Today;
        if (date > Today) throw Invalid("eventDate", "The date is in the future");
        if (b.NextDue is { } nd && nd <= date) throw Invalid("nextDue", "The next due date must be after this date");
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await c.ExecuteAsync(@"INSERT bb.EquipmentEvent (EquipmentId, Kind, EventDate, Note, DoneBy, NextDue, CreatedBy) VALUES (@id, @kind, @d, @note, @doneBy, @next, @by)",
            new { id, kind, d = date.ToDateTime(TimeOnly.MinValue), note, doneBy = Clean(b.DoneBy, 100), next = b.NextDue?.ToDateTime(TimeOnly.MinValue), by }, tx);
        // a breakdown takes it out of use; a repair puts it back; a calibration sets the next due date
        var status = kind == "BREAKDOWN" ? "DOWN" : kind == "REPAIR" && e.Status == "DOWN" ? "ACTIVE" : e.Status;
        await c.ExecuteAsync(@"UPDATE bb.Equipment SET Status = @status,
                CalibratedOn = CASE WHEN @kind = 'CALIBRATION' THEN @d ELSE CalibratedOn END,
                CalibrationDue = CASE WHEN @kind = 'CALIBRATION' AND @next IS NOT NULL THEN @next ELSE CalibrationDue END,
                UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE EquipmentId = @id",
            new { id, status, kind, d = date.ToDateTime(TimeOnly.MinValue), next = b.NextDue?.ToDateTime(TimeOnly.MinValue), by }, tx);
        await tx.CommitAsync();
        return await OneEquipment(c, id, facilityId);
    }

    // ================================================================== bags, kits and reagents
    private const string SupplySql = @"SELECT s.SupplyId AS Id, s.Kind, s.Name, s.Make, s.Marker, s.BagType, s.UnitText, s.ReorderLevel, s.IsActive AS Active,
               ISNULL((SELECT SUM(l.Balance) FROM bb.SupplyLot l WHERE l.SupplyId = s.SupplyId), 0) AS Balance,
               ISNULL((SELECT SUM(l.Balance) FROM bb.SupplyLot l WHERE l.SupplyId = s.SupplyId AND l.Expiry >= @today AND ISNULL(l.LotQc, '') <> 'FAILED'), 0) AS UsableBalance,
               (SELECT MIN(l.Expiry) FROM bb.SupplyLot l WHERE l.SupplyId = s.SupplyId AND l.Balance > 0 AND l.Expiry >= @today) AS NearestExpiry
          FROM bb.Supply s";

    public async Task<IEnumerable<BbSupplyDto>> SuppliesAsync(int facilityId, bool all)
    {
        await using var c = await _db.OpenAsync();
        var today = Today.ToDateTime(TimeOnly.MinValue);
        var list = (await c.QueryAsync<BbSupplyDto>(SupplySql + " WHERE s.FacilityId = @facilityId AND (@all = 1 OR s.IsActive = 1) ORDER BY s.Kind, s.Name", new { facilityId, all, today })).ToList();
        var lots = (await c.QueryAsync<BbSupplyLotDto>(LotSql + " WHERE s.FacilityId = @facilityId AND l.Balance > 0 ORDER BY l.Expiry", new { facilityId, today, soon = today.AddDays(30) })).ToLookup(l => l.SupplyId);
        foreach (var s in list) { s.Lots = lots[s.Id].ToList(); s.Low = s.Active && s.UsableBalance <= s.ReorderLevel; }
        return list;
    }

    private const string LotSql = @"SELECT l.LotId AS Id, l.SupplyId, l.LotNo, l.Expiry, l.Received, l.Balance, l.Supplier, l.InvoiceNo, l.LotQc, l.ReceivedAt, l.ReceivedBy,
               CAST(CASE WHEN l.Expiry < @today THEN 1 ELSE 0 END AS bit) AS Expired, CAST(CASE WHEN l.Expiry >= @today AND l.Expiry < @soon THEN 1 ELSE 0 END AS bit) AS ExpiringSoon
          FROM bb.SupplyLot l JOIN bb.Supply s ON s.SupplyId = l.SupplyId";

    public async Task<object> SupplyAsync(int id, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        var today = Today.ToDateTime(TimeOnly.MinValue);
        var s = await c.QuerySingleOrDefaultAsync<BbSupplyDto>(SupplySql + " WHERE s.SupplyId = @id AND s.FacilityId = @facilityId", new { id, facilityId, today }) ?? throw new NotFound("Item not found");
        s.Lots = (await c.QueryAsync<BbSupplyLotDto>(LotSql + " WHERE l.SupplyId = @id ORDER BY CASE WHEN l.Balance > 0 THEN 0 ELSE 1 END, l.Expiry", new { id, today, soon = today.AddDays(30) })).ToList();
        s.Low = s.Active && s.UsableBalance <= s.ReorderLevel;
        var moves = await c.QueryAsync<BbSupplyMoveDto>(@"SELECT TOP (200) m.MoveId AS Id, m.Kind, m.Qty, m.Ref, m.Note, m.At, m.DoneBy AS [By], l.LotNo
              FROM bb.SupplyMove m JOIN bb.SupplyLot l ON l.LotId = m.LotId WHERE l.SupplyId = @id ORDER BY m.At DESC, m.MoveId DESC", new { id });
        return new { supply = s, moves };
    }

    public async Task<object> SaveSupplyAsync(int? id, BbSupplyEdit b, int facilityId, string by)
    {
        var errs = new Dictionary<string, string[]>();
        var kind = Clean(b.Kind, 8)?.ToUpperInvariant(); if (kind is not ("BAG" or "KIT" or "REAGENT" or "OTHER")) errs["kind"] = new[] { "Bag, kit, reagent or other" };
        var name = Clean(b.Name, 150); if (name is null) errs["name"] = new[] { "Write the name" };
        var unit = Clean(b.UnitText, 20) ?? (kind == "BAG" ? "bags" : kind == "KIT" ? "tests" : null); if (unit is null) errs["unitText"] = new[] { "Write the unit (vials, mL …)" };
        var bagType = kind == "BAG" ? Clean(b.BagType, 10)?.ToUpperInvariant() : null;
        if (kind == "BAG" && bagType is not ("SINGLE" or "DOUBLE" or "TRIPLE" or "QUAD")) errs["bagType"] = new[] { "Single, double, triple or quadruple bag" };
        var marker = kind == "KIT" ? Clean(b.Marker, 10)?.ToUpperInvariant() : null;
        if (kind == "KIT" && marker is null) errs["marker"] = new[] { "Which test the kit is for" };
        if (b.ReorderLevel is < 0) errs["reorderLevel"] = new[] { "0 or more" };
        if (errs.Count > 0) throw new ValidationFailed(errs);
        await using var c = await _db.OpenAsync();
        var p = new { id, facilityId, kind, name, make = Clean(b.Make, 100), marker, bagType, unit, reorder = b.ReorderLevel ?? 0, active = b.Active ?? true, by };
        if (id is null)
            id = await c.ExecuteScalarAsync<int>(@"INSERT bb.Supply (FacilityId, Kind, Name, Make, Marker, BagType, UnitText, ReorderLevel, IsActive, CreatedBy)
                OUTPUT INSERTED.SupplyId VALUES (@facilityId, @kind, @name, @make, @marker, @bagType, @unit, @reorder, @active, @by)", p);
        else if (await c.ExecuteAsync(@"UPDATE bb.Supply SET Kind = @kind, Name = @name, Make = @make, Marker = @marker, BagType = @bagType, UnitText = @unit, ReorderLevel = @reorder, IsActive = @active
                WHERE SupplyId = @id AND FacilityId = @facilityId", p) == 0) throw new NotFound("Item not found");
        await Audit(c, null, "BbSupply", id.ToString()!, "U", p, by);
        return await SupplyAsync(id!.Value, facilityId);
    }

    /// <summary>Stock received: a new lot, or more of a lot already in stock (same expiry).</summary>
    public async Task<object> ReceiveAsync(int supplyId, BbLotReceive b, int facilityId, string by)
    {
        var errs = new Dictionary<string, string[]>();
        var lot = Clean(b.LotNo, 40); if (lot is null) errs["lotNo"] = new[] { "Write the lot / batch number" };
        if (b.Expiry is not { } exp || exp <= Today) errs["expiry"] = new[] { "Write the expiry date (in the future)" };
        if (b.Qty is not (> 0 and <= 100000)) errs["qty"] = new[] { "Quantity received" };
        var qc = Clean(b.LotQc, 8)?.ToUpperInvariant(); if (qc is not (null or "PASSED" or "FAILED")) errs["lotQc"] = new[] { "Passed or failed" };
        if (errs.Count > 0) throw new ValidationFailed(errs);
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable);
        var kind = await c.ExecuteScalarAsync<string?>("SELECT Kind FROM bb.Supply WHERE SupplyId = @supplyId AND FacilityId = @facilityId", new { supplyId, facilityId }, tx) ?? throw new NotFound("Item not found");
        var old = await c.QuerySingleOrDefaultAsync<LotRow>("SELECT LotId, SupplyId, LotNo AS Name, Expiry, Balance, LotQc FROM bb.SupplyLot WITH (UPDLOCK) WHERE SupplyId = @supplyId AND LotNo = @lot", new { supplyId, lot }, tx);
        long lotId;
        var expDt = b.Expiry!.Value.ToDateTime(TimeOnly.MinValue);
        if (old is { } o)
        {
            if (o.Expiry != expDt) throw Invalid("expiry", $"Lot {lot} is already in stock with expiry {o.Expiry:dd-MM-yyyy}");
            lotId = o.LotId;
            await c.ExecuteAsync(@"UPDATE bb.SupplyLot SET Received = Received + @q, Balance = Balance + @q, LotQc = ISNULL(@qc, LotQc),
                Supplier = ISNULL(@sup, Supplier), InvoiceNo = ISNULL(@inv, InvoiceNo) WHERE LotId = @lotId",
                new { lotId, q = b.Qty, qc, sup = Clean(b.Supplier, 150), inv = Clean(b.InvoiceNo, 40) }, tx);
        }
        else
            lotId = await c.ExecuteScalarAsync<long>(@"INSERT bb.SupplyLot (SupplyId, LotNo, Expiry, Received, Balance, Supplier, InvoiceNo, LotQc, ReceivedBy)
                OUTPUT INSERTED.LotId VALUES (@supplyId, @lot, @exp, @q, @q, @sup, @inv, @qc, @by)",
                new { supplyId, lot, exp = expDt, q = b.Qty, sup = Clean(b.Supplier, 150), inv = Clean(b.InvoiceNo, 40), qc, by }, tx);
        await c.ExecuteAsync("INSERT bb.SupplyMove (LotId, Kind, Qty, Ref, Note, DoneBy) VALUES (@lotId, 'RECEIVE', @q, @inv, @sup, @by)",
            new { lotId, q = b.Qty, inv = Clean(b.InvoiceNo, 40), sup = Clean(b.Supplier, 150), by }, tx);
        await tx.CommitAsync();
        return await SupplyAsync(supplyId, facilityId);
    }

    /// <summary>Used (by hand: e.g. a reagent), discarded (expired, damaged, failed QC) or adjusted after a count (+ or −).</summary>
    public async Task<object> MoveLotAsync(long lotId, BbLotMove b, int facilityId, string by)
    {
        var kind = Clean(b.Kind, 8)?.ToUpperInvariant();
        if (kind is not ("USE" or "DISCARD" or "ADJUST")) throw Invalid("kind", "Used, discarded or count adjusted");
        if (b.Qty is not { } q || q == 0 || (kind != "ADJUST" && q < 0) || Math.Abs(q) > 100000) throw Invalid("qty", kind == "ADJUST" ? "+ or − quantity" : "Quantity");
        var note = Clean(b.Note, 200);
        if (kind != "USE" && note is null) throw Invalid("note", "Write the reason");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable);
        var l = await c.QuerySingleOrDefaultAsync<LotRow>(@"SELECT l.LotId, l.SupplyId, s.Name, l.Expiry, l.Balance, l.LotQc FROM bb.SupplyLot l WITH (UPDLOCK) JOIN bb.Supply s ON s.SupplyId = l.SupplyId
              WHERE l.LotId = @lotId AND s.FacilityId = @facilityId", new { lotId, facilityId }, tx) ?? throw new NotFound("Lot not found");
        var delta = kind == "ADJUST" ? q : -q;
        if (l.Balance + delta < 0) throw new OpdConflict($"Only {l.Balance} left in this lot.");
        await c.ExecuteAsync("UPDATE bb.SupplyLot SET Balance = Balance + @delta WHERE LotId = @lotId", new { lotId, delta }, tx);
        await c.ExecuteAsync("INSERT bb.SupplyMove (LotId, Kind, Qty, Note, DoneBy) VALUES (@lotId, @kind, @delta, @note, @by)", new { lotId, kind, delta, note, by }, tx);
        await tx.CommitAsync();
        return await SupplyAsync(l.SupplyId, facilityId);
    }

    /// <summary>
    /// Takes stock out when a bag is collected (kind BAG) or a TTI run uses a kit (kind KIT, by marker): only when the lot is kept in the stock
    /// register. An expired lot, a lot that failed QC, or a lot with no balance is refused. Returns false when the lot is not in the register.
    /// </summary>
    internal static async Task<bool> UseAsync(SqlConnection c, IDbTransaction tx, int facilityId, string kind, string? marker, string? lotNo, int qty, string? reference, DateOnly today, string by)
    {
        if (string.IsNullOrWhiteSpace(lotNo)) return false;
        var x = await c.QueryFirstOrDefaultAsync<LotRow>(@"SELECT TOP (1) l.LotId, l.SupplyId, s.Name, l.Expiry, l.Balance, l.LotQc
              FROM bb.SupplyLot l WITH (UPDLOCK) JOIN bb.Supply s ON s.SupplyId = l.SupplyId
             WHERE s.FacilityId = @facilityId AND s.Kind = @kind AND l.LotNo = @lotNo AND (@marker IS NULL OR s.Marker IS NULL OR s.Marker = @marker)
             ORDER BY CASE WHEN s.Marker = @marker THEN 0 ELSE 1 END, CASE WHEN l.Balance > 0 THEN 0 ELSE 1 END, l.Expiry", new { facilityId, kind, lotNo = lotNo.Trim(), marker }, tx);
        if (x is null) return false;
        var what = kind == "BAG" ? "bag" : "kit";
        if (x.Expiry < today.ToDateTime(TimeOnly.MinValue)) throw new OpdConflict($"{x.Name} lot {lotNo} expired on {x.Expiry:dd-MM-yyyy}; do not use it.");
        if (x.LotQc == "FAILED") throw new OpdConflict($"{x.Name} lot {lotNo} failed its quality check; do not use it.");
        if (x.Balance < qty) throw new OpdConflict($"The stock register shows no {what}s left in {x.Name} lot {lotNo}. Receive the stock in Bags & kits first.");
        await c.ExecuteAsync("UPDATE bb.SupplyLot SET Balance = Balance - @qty WHERE LotId = @id", new { id = x.LotId, qty }, tx);
        await c.ExecuteAsync("INSERT bb.SupplyMove (LotId, Kind, Qty, Ref, DoneBy) VALUES (@id, 'USE', @neg, @reference, @by)", new { id = x.LotId, neg = -qty, reference, by }, tx);
        return true;
    }

    private sealed class LotRow
    {
        public long LotId { get; set; }
        public int SupplyId { get; set; }
        public string Name { get; set; } = "";
        public DateTime Expiry { get; set; }
        public int Balance { get; set; }
        public string? LotQc { get; set; }
    }

    // ================================================================== donor recall
    /// <summary>Regular donors who can give again: willing to be called, not permanently deferred, eligible by today (or by the date given).</summary>
    public async Task<IEnumerable<BbRecallDto>> RecallAsync(int facilityId, string? group, string? show, string? q)
    {
        await using var c = await _db.OpenAsync();
        var today = Today.ToDateTime(TimeOnly.MinValue);
        var g = Clean(group, 5)?.ToUpperInvariant();
        var t = Clean(q, 60);
        var s = (Clean(show, 10) ?? "DUE").ToUpperInvariant();
        var rows = await c.QueryAsync<BbRecallDto>(@"SELECT * FROM (
              SELECT d.DonorId AS Id, d.DonorNo, d.Name, d.GenderCode AS Gender, d.Mobile, d.BloodGroup, d.PreferredContact, d.DeferredUntil,
                     (SELECT COUNT(*) FROM bb.Donation x WHERE x.DonorId = d.DonorId AND x.CollectionStart IS NOT NULL) AS Donations,
                     (SELECT MAX(x.CollectionStart) FROM bb.Donation x WHERE x.DonorId = d.DonorId AND x.CollectionStart IS NOT NULL) AS LastDonatedAt,
                     k.At AS LastContactAt, k.Outcome AS LastOutcome, k.CallbackOn
                FROM bb.Donor d
                OUTER APPLY (SELECT TOP (1) x.At, x.Outcome, x.CallbackOn FROM bb.DonorContact x WHERE x.DonorId = d.DonorId ORDER BY x.At DESC) k
               WHERE d.FacilityId = @facilityId AND d.IsActive = 1 AND d.MayCall = 1 AND (d.DeferredUntil IS NULL OR d.DeferredUntil < '99990101')
                 AND (@g IS NULL OR d.BloodGroup = @g) AND (@t IS NULL OR d.DonorNo = @t OR d.Mobile = @t OR d.Name LIKE '%' + @t + '%')) z
             WHERE z.Donations > 0", new { facilityId, g, t });
        var list = new List<BbRecallDto>();
        foreach (var r in rows)
        {
            DateTime? next = r.LastDonatedAt?.AddDays(r.Gender == "F" ? 120 : 90);
            if (r.DeferredUntil is { } u && (next is null || u > next)) next = u;
            r.NextEligible = next;
            var eligible = next is null || DateOnly.FromDateTime(next.Value.AddMinutes(_off)) <= Today;
            // a call-back date that has come; otherwise rest 7 days after a contact (14 after "will come"), except after no answer
            var callback = r.CallbackOn is { } cbd && cbd <= today && r.LastOutcome is "LATER" or "NOT_NOW";
            var restDays = r.LastOutcome switch { null or "NO_ANSWER" => 0, "WILL_COME" => 14, "LATER" or "NOT_NOW" when r.CallbackOn is not null => 3650, _ => 7 };
            var resting = r.LastContactAt is { } la && la > DateTime.UtcNow.AddDays(-restDays);
            var ok = s switch
            {
                "DUE" => eligible && (callback || !resting),
                "CALLBACK" => callback,
                "SOON" => !eligible && next is { } n && n < DateTime.UtcNow.AddDays(14),
                "CONTACTED" => r.LastContactAt is { } lc && lc > DateTime.UtcNow.AddDays(-30),
                _ => true
            };
            if (ok) list.Add(r);
        }
        return list.OrderBy(r => r.CallbackOn ?? DateTime.MaxValue).ThenByDescending(r => r.Donations).ThenBy(r => r.LastDonatedAt).Take(500);
    }

    public async Task<IEnumerable<BbContactDto>> ContactsAsync(int donorId, int facilityId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync<BbContactDto>(@"SELECT k.ContactId AS Id, k.DonorId, k.Method, k.Outcome, k.CallbackOn, k.Note, k.At, k.DoneBy AS [By] FROM bb.DonorContact k
              JOIN bb.Donor d ON d.DonorId = k.DonorId WHERE k.DonorId = @donorId AND d.FacilityId = @facilityId ORDER BY k.At DESC", new { donorId, facilityId });
    }

    /// <summary>A recall call (or message) and its answer. "Do not call" takes the donor off the recall list.</summary>
    public async Task<IEnumerable<BbContactDto>> AddContactAsync(int donorId, BbContactInput b, int facilityId, string by)
    {
        var method = Clean(b.Method, 10)?.ToUpperInvariant();
        if (method is not ("CALL" or "SMS" or "WHATSAPP" or "EMAIL" or "VISIT")) throw Invalid("method", "Call, SMS, WhatsApp, e-mail or visit");
        var outcome = Clean(b.Outcome, 14)?.ToUpperInvariant();
        if (outcome is not ("WILL_COME" or "LATER" or "NOT_NOW" or "NO_ANSWER" or "WRONG_NUMBER" or "DO_NOT_CALL" or "SENT")) throw Invalid("outcome", "Choose the answer");
        if (outcome == "LATER" && b.CallbackOn is null) throw Invalid("callbackOn", "When to call back");
        if (b.CallbackOn is { } cb && cb < Today) throw Invalid("callbackOn", "The call-back date is in the past");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bb.Donor WHERE DonorId = @donorId AND FacilityId = @facilityId", new { donorId, facilityId }, tx) == 0) throw new NotFound("Donor not found");
        await c.ExecuteAsync("INSERT bb.DonorContact (DonorId, Method, Outcome, CallbackOn, Note, DoneBy) VALUES (@donorId, @method, @outcome, @cb, @note, @by)",
            new { donorId, method, outcome, cb = b.CallbackOn?.ToDateTime(TimeOnly.MinValue), note = Clean(b.Note, 300), by }, tx);
        if (outcome == "DO_NOT_CALL")
            await c.ExecuteAsync("UPDATE bb.Donor SET MayCall = 0, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by WHERE DonorId = @donorId", new { donorId, by }, tx);
        await tx.CommitAsync();
        return await ContactsAsync(donorId, facilityId);
    }

    /// <summary>Queues the recall SMS or WhatsApp (templates BB_RECALL_SMS / BB_RECALL_WA in Masters › Messaging) to the donors chosen.</summary>
    public async Task<object> SendRecallAsync(BbRecallSend b, int facilityId, string by)
    {
        var ch = (Clean(b.Channel, 10) ?? "SMS").ToUpperInvariant();
        if (ch is not ("SMS" or "WHATSAPP")) throw Invalid("channel", "SMS or WhatsApp");
        var ids = (b.DonorIds ?? new()).Distinct().ToList();
        if (ids.Count == 0) throw Invalid("donorIds", "Choose the donors to send to");
        if (ids.Count > 500) throw Invalid("donorIds", "At most 500 donors at a time");
        await using var c = await _db.OpenAsync();
        var tpl = await c.QuerySingleOrDefaultAsync<MessageTemplateDto>(@"SELECT TemplateId AS Id, Code, Name, Channel, EventCode, Subject, Body, DltTemplateId, WaTemplate, WaLanguage, IsActive AS Active
              FROM fx.MessageTemplate WHERE Code = @code", new { code = ch == "SMS" ? "BB_RECALL_SMS" : "BB_RECALL_WA" });
        if (tpl is null || !tpl.Active) throw new OpdConflict($"The donor recall {(ch == "SMS" ? "SMS" : "WhatsApp")} template is switched off in Masters › Messaging.");
        var hospital = await c.ExecuteScalarAsync<string?>("SELECT Name FROM core.Facility WHERE FacilityId = @facilityId", new { facilityId }) ?? "our hospital";
        var need = Clean(b.Need, 120);
        var donors = await c.QueryAsync<(int Id, string Name, string? Mobile, bool MayCall, string? BloodGroup)>(
            "SELECT DonorId, Name, Mobile, MayCall, BloodGroup FROM bb.Donor WHERE FacilityId = @facilityId AND DonorId IN @ids", new { facilityId, ids });
        int sent = 0; var skipped = new List<string>();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        foreach (var d in donors)
        {
            var to = MessageService.Phone(d.Mobile, "+91");
            if (!d.MayCall) { skipped.Add($"{d.Name} (does not want calls)"); continue; }
            if (to is null) { skipped.Add($"{d.Name} (no mobile number)"); continue; }
            var fields = new Dictionary<string, string> { ["name"] = d.Name, ["hospital"] = hospital, ["need"] = need is null ? "" : need.TrimEnd('.') + ". " };
            if (await MessageService.EnqueueAsync(c, tx, null, tpl, to, null, fields, $"bbrecall:{d.Id}:{Today:yyyyMMdd}:{ch}", null, null, by))
            {
                await c.ExecuteAsync("INSERT bb.DonorContact (DonorId, Method, Outcome, Note, DoneBy) VALUES (@id, @ch, 'SENT', @need, @by)", new { id = d.Id, ch, need, by }, tx);
                sent++;
            }
            else skipped.Add($"{d.Name} (already sent today)");
        }
        await tx.CommitAsync();
        return new { sent, skipped };
    }

    // ================================================================== registers
    private static readonly Dictionary<string, string> RegisterTitles = new()
    {
        ["DONOR"] = "Donor register", ["COLLECTION"] = "Blood collection register", ["TTI"] = "TTI screening register", ["GROUPING"] = "Blood grouping register (donors)",
        ["COMPONENT"] = "Component preparation register", ["CROSSMATCH"] = "Cross-match register", ["ISSUE"] = "Issue register", ["DISCARD"] = "Discard register",
        ["REACTION"] = "Transfusion reaction register", ["TEMP"] = "Temperature log", ["SUPPLY"] = "Bags, kits and reagents register", ["CAMP"] = "Blood donation camps"
    };

    public async Task<BbRegister> RegisterAsync(int facilityId, string? kind, DateOnly? from, DateOnly? to)
    {
        var k = (Clean(kind, 12) ?? "").ToUpperInvariant();
        if (!RegisterTitles.ContainsKey(k)) throw Invalid("kind", "Choose the register");
        var t = to ?? Today; var f = from ?? t.AddDays(-30);
        if (f > t) throw Invalid("from", "From must be before to");
        if (t.DayNumber - f.DayNumber > 400) throw Invalid("from", "At most about a year at a time");
        var off = _off;
        string L(string col) => $"DATEADD(minute, {off}, {col})";
        const string Pat = "CONCAT_WS(' ', p.FirstName, p.MiddleName, p.LastName)";
        (string sql, string[][] cols) = k switch
        {
            "DONOR" => ($@"SELECT {L("n.ScreenedAt")} AS At, n.BagNo, d.DonorNo, d.Name, d.GenderCode AS Sex, DATEDIFF(year, d.Dob, n.ScreenedAt) AS Age, d.Mobile,
                            d.BloodGroup AS DonorGroup, n.DonationType, ISNULL(c.Name, n.CampName) AS Camp, n.WeightKg, n.HbGdl, CONCAT(n.BpSys, '/', n.BpDia) AS Bp,
                            CASE WHEN n.Accepted = 1 THEN 'Accepted' WHEN n.DeferType IS NOT NULL THEN CONCAT('Deferred (', n.DeferType, ')') ELSE n.Status END AS Outcome, n.DeferReason, n.ScreenedBy
                       FROM bb.Donation n JOIN bb.Donor d ON d.DonorId = n.DonorId LEFT JOIN bb.Camp c ON c.CampId = n.CampId
                      WHERE n.FacilityId = @facilityId AND n.ScreenedAt >= @a AND n.ScreenedAt < @b ORDER BY n.ScreenedAt",
                new[] { new[] { "At", "Date & time", "dt" }, new[] { "BagNo", "Bag no." }, new[] { "DonorNo", "Donor no." }, new[] { "Name", "Name" }, new[] { "Sex", "Sex" }, new[] { "Age", "Age" },
                        new[] { "Mobile", "Mobile" }, new[] { "DonorGroup", "Group", "group" }, new[] { "DonationType", "Type" }, new[] { "Camp", "Camp" }, new[] { "WeightKg", "Wt (kg)" },
                        new[] { "HbGdl", "Hb" }, new[] { "Bp", "BP" }, new[] { "Outcome", "Outcome" }, new[] { "DeferReason", "Deferral reason" }, new[] { "ScreenedBy", "By" } }),
            "COLLECTION" => ($@"SELECT {L("n.CollectionStart")} AS At, n.BagNo, d.Name, n.BagType, n.VolumeMl, n.BagMake, n.BagLot, n.BagExpiry, n.Anticoagulant, n.SegmentNo, n.Arm,
                            DATEDIFF(minute, n.CollectionStart, n.CollectionEnd) AS Minutes, n.CollectedMl, n.CollectionResult, n.ReactionType, n.Phlebotomist
                       FROM bb.Donation n JOIN bb.Donor d ON d.DonorId = n.DonorId
                      WHERE n.FacilityId = @facilityId AND n.CollectionStart >= @a AND n.CollectionStart < @b ORDER BY n.CollectionStart",
                new[] { new[] { "At", "Collected", "dt" }, new[] { "BagNo", "Bag no." }, new[] { "Name", "Donor" }, new[] { "BagType", "Bag" }, new[] { "VolumeMl", "Bag mL" }, new[] { "BagMake", "Make" },
                        new[] { "BagLot", "Lot" }, new[] { "BagExpiry", "Bag expiry", "d" }, new[] { "Anticoagulant", "Anticoag." }, new[] { "SegmentNo", "Segment" }, new[] { "Arm", "Arm" },
                        new[] { "Minutes", "Min" }, new[] { "CollectedMl", "mL" }, new[] { "CollectionResult", "Result" }, new[] { "ReactionType", "Donor reaction" }, new[] { "Phlebotomist", "By" } }),
            "TTI" => ($@"SELECT {L("n.TestedAt")} AS At, n.BagNo, RTRIM(n.Hiv) AS Hiv, RTRIM(n.Hbsag) AS Hbsag, RTRIM(n.Hcv) AS Hcv, RTRIM(n.Syphilis) AS Syphilis, RTRIM(n.Malaria) AS Malaria,
                            (SELECT STRING_AGG(CONCAT(x.Marker, ' ', x.KitName, ' lot ', x.KitLot), '; ') FROM (SELECT DISTINCT t.Marker, t.KitName, t.KitLot FROM bb.TtiTest t WHERE t.DonationId = n.DonationId) x) AS Kits,
                            n.TestedBy
                       FROM bb.Donation n WHERE n.FacilityId = @facilityId AND n.TestedAt >= @a AND n.TestedAt < @b ORDER BY n.TestedAt",
                new[] { new[] { "At", "Tested", "dt" }, new[] { "BagNo", "Bag no." }, new[] { "Hiv", "HIV 1&2" }, new[] { "Hbsag", "HBsAg" }, new[] { "Hcv", "HCV" }, new[] { "Syphilis", "Syphilis" },
                        new[] { "Malaria", "Malaria" }, new[] { "Kits", "Kits & lots" }, new[] { "TestedBy", "By" } }),
            "GROUPING" => ($@"SELECT {L("n.GroupedAt")} AS At, n.BagNo, n.AntiA, n.AntiB, n.AntiAB, n.AntiD, n.ACells, n.BCells, n.OCells, n.WeakD, n.BloodGroup, n.AntibodyScreen, n.GroupMethod, n.GroupedBy, n.GroupResolvedBy
                       FROM bb.Donation n WHERE n.FacilityId = @facilityId AND n.GroupedAt >= @a AND n.GroupedAt < @b ORDER BY n.GroupedAt",
                new[] { new[] { "At", "Grouped", "dt" }, new[] { "BagNo", "Bag no." }, new[] { "AntiA", "Anti-A" }, new[] { "AntiB", "Anti-B" }, new[] { "AntiAB", "Anti-AB" }, new[] { "AntiD", "Anti-D" },
                        new[] { "ACells", "A cells" }, new[] { "BCells", "B cells" }, new[] { "OCells", "O cells" }, new[] { "WeakD", "Weak D" }, new[] { "BloodGroup", "Group", "group" },
                        new[] { "AntibodyScreen", "Antibody screen" }, new[] { "GroupMethod", "Method" }, new[] { "GroupedBy", "By" }, new[] { "GroupResolvedBy", "MO" } }),
            "COMPONENT" => ($@"SELECT {L("u.PreparedAt")} AS At, u.UnitNo, t.Name AS Component, u.BloodGroup, u.VolumeMl, {L("u.ExpiresAt")} AS Expires, u.Location, u.Status, u.PreparedBy
                       FROM bb.Unit u JOIN bb.ComponentType t ON t.Code = u.ComponentCode
                      WHERE u.FacilityId = @facilityId AND ISNULL(u.PreparedAt, u.CreatedAt) >= @a AND ISNULL(u.PreparedAt, u.CreatedAt) < @b ORDER BY ISNULL(u.PreparedAt, u.CreatedAt), u.UnitNo",
                new[] { new[] { "At", "Prepared", "dt" }, new[] { "UnitNo", "Unit no." }, new[] { "Component", "Component" }, new[] { "BloodGroup", "Group", "group" }, new[] { "VolumeMl", "mL" },
                        new[] { "Expires", "Expires", "dt" }, new[] { "Location", "Kept in" }, new[] { "Status", "Status" }, new[] { "PreparedBy", "By" } }),
            "CROSSMATCH" => ($@"SELECT {L("x.DoneAt")} AS At, r.RequestNo, p.Uhid, {Pat} AS Patient, r.PatientGroup, u.UnitNo, u.BloodGroup AS UnitGroup, x.Method, x.IsResult, x.AhgResult, x.Result, x.DoneBy
                       FROM bb.CrossMatch x JOIN bb.Request r ON r.RequestId = x.RequestId JOIN pat.Patient p ON p.PatientId = r.PatientId JOIN bb.Unit u ON u.UnitId = x.UnitId
                      WHERE r.FacilityId = @facilityId AND x.DoneAt >= @a AND x.DoneAt < @b ORDER BY x.DoneAt",
                new[] { new[] { "At", "Done", "dt" }, new[] { "RequestNo", "Request" }, new[] { "Uhid", "UHID" }, new[] { "Patient", "Patient" }, new[] { "PatientGroup", "Pt group", "group" },
                        new[] { "UnitNo", "Unit" }, new[] { "UnitGroup", "Unit group", "group" }, new[] { "Method", "Method" }, new[] { "IsResult", "IS" }, new[] { "AhgResult", "AHG" },
                        new[] { "Result", "Result" }, new[] { "DoneBy", "By" } }),
            "ISSUE" => ($@"SELECT {L("x.IssuedAt")} AS At, r.RequestNo, p.Uhid, {Pat} AS Patient, r.PatientGroup, u.UnitNo, t.Name AS Component, u.BloodGroup AS UnitGroup, u.VolumeMl,
                            x.IssuedTo, x.IssuedToRole, x.IssuedBy, x.Status, {L("x.TransfusedAt")} AS Transfused, x.ReturnReason
                       FROM bb.CrossMatch x JOIN bb.Request r ON r.RequestId = x.RequestId JOIN pat.Patient p ON p.PatientId = r.PatientId
                       JOIN bb.Unit u ON u.UnitId = x.UnitId JOIN bb.ComponentType t ON t.Code = u.ComponentCode
                      WHERE r.FacilityId = @facilityId AND x.IssuedAt >= @a AND x.IssuedAt < @b ORDER BY x.IssuedAt",
                new[] { new[] { "At", "Issued", "dt" }, new[] { "RequestNo", "Request" }, new[] { "Uhid", "UHID" }, new[] { "Patient", "Patient" }, new[] { "PatientGroup", "Pt group", "group" },
                        new[] { "UnitNo", "Unit" }, new[] { "Component", "Component" }, new[] { "UnitGroup", "Unit group", "group" }, new[] { "VolumeMl", "mL" }, new[] { "IssuedTo", "Issued to" },
                        new[] { "IssuedToRole", "Role" }, new[] { "IssuedBy", "By" }, new[] { "Status", "Status" }, new[] { "Transfused", "Transfused", "dt" }, new[] { "ReturnReason", "Returned" } }),
            "DISCARD" => ($@"SELECT * FROM (
                         SELECT {L("u.DiscardedAt")} AS At, u.UnitNo AS No, t.Name AS Item, u.BloodGroup, u.VolumeMl, u.DiscardReason, u.DiscardedBy
                           FROM bb.Unit u JOIN bb.ComponentType t ON t.Code = u.ComponentCode
                          WHERE u.FacilityId = @facilityId AND u.Status = 'DISCARDED' AND u.DiscardedAt >= @a AND u.DiscardedAt < @b
                         UNION ALL
                         SELECT {L("n.DiscardedAt")}, n.BagNo, N'Whole bag (not separated)', n.BloodGroup, n.CollectedMl, n.DiscardReason, n.DiscardedBy
                           FROM bb.Donation n
                          WHERE n.FacilityId = @facilityId AND n.Status = 'DISCARDED' AND n.CollectionStart IS NOT NULL AND n.DiscardedAt >= @a AND n.DiscardedAt < @b
                            AND NOT EXISTS (SELECT 1 FROM bb.Unit u WHERE u.DonationId = n.DonationId)) z ORDER BY At",
                new[] { new[] { "At", "Discarded", "dt" }, new[] { "No", "Unit / bag" }, new[] { "Item", "Component" }, new[] { "BloodGroup", "Group", "group" }, new[] { "VolumeMl", "mL" },
                        new[] { "DiscardReason", "Reason" }, new[] { "DiscardedBy", "By" } }),
            "REACTION" => ($@"SELECT {L("a.ReportedAt")} AS At, r.RequestNo, p.Uhid, {Pat} AS Patient, u.UnitNo, a.ReactionType, a.Severity, a.OnsetMinutes, a.Symptoms, a.Imputability,
                            a.Outcome, CASE WHEN a.HvpiReported = 1 THEN CONCAT('Yes ', a.HvpiRef) ELSE 'No' END AS Hvpi, a.ReportedBy, a.ClosedBy
                       FROM bb.Reaction a JOIN bb.Request r ON r.RequestId = a.RequestId JOIN pat.Patient p ON p.PatientId = r.PatientId
                       LEFT JOIN bb.CrossMatch x ON x.CrossMatchId = a.CrossMatchId LEFT JOIN bb.Unit u ON u.UnitId = x.UnitId
                      WHERE r.FacilityId = @facilityId AND a.ReportedAt >= @a AND a.ReportedAt < @b ORDER BY a.ReportedAt",
                new[] { new[] { "At", "Reported", "dt" }, new[] { "RequestNo", "Request" }, new[] { "Uhid", "UHID" }, new[] { "Patient", "Patient" }, new[] { "UnitNo", "Unit" },
                        new[] { "ReactionType", "Reaction" }, new[] { "Severity", "Severity" }, new[] { "OnsetMinutes", "Onset (min)" }, new[] { "Symptoms", "Symptoms" },
                        new[] { "Imputability", "Imputability" }, new[] { "Outcome", "Outcome" }, new[] { "Hvpi", "HvPI" }, new[] { "ReportedBy", "Reported by" }, new[] { "ClosedBy", "Closed by" } }),
            "TEMP" => ($@"SELECT {L("l.ReadAt")} AS At, e.Code, e.Name, e.Location, CONCAT(e.MinTemp, ' to ', e.MaxTemp) AS Range, l.TempC, CASE WHEN l.OutOfRange = 1 THEN 'OUT' ELSE 'OK' END AS Ok, l.Action, l.ReadBy
                       FROM bb.TempLog l JOIN bb.Equipment e ON e.EquipmentId = l.EquipmentId
                      WHERE e.FacilityId = @facilityId AND l.ReadAt >= @a AND l.ReadAt < @b ORDER BY e.Code, l.ReadAt",
                new[] { new[] { "At", "Read at", "dt" }, new[] { "Code", "Equipment" }, new[] { "Name", "Name" }, new[] { "Location", "Location" }, new[] { "Range", "Range °C" },
                        new[] { "TempC", "°C" }, new[] { "Ok", "In range" }, new[] { "Action", "Action taken" }, new[] { "ReadBy", "By" } }),
            "SUPPLY" => ($@"SELECT {L("m.At")} AS At, s.Kind, s.Name, l.LotNo, l.Expiry, m.Kind AS Move, m.Qty, m.Ref, m.Note, m.DoneBy
                       FROM bb.SupplyMove m JOIN bb.SupplyLot l ON l.LotId = m.LotId JOIN bb.Supply s ON s.SupplyId = l.SupplyId
                      WHERE s.FacilityId = @facilityId AND m.At >= @a AND m.At < @b ORDER BY m.At",
                new[] { new[] { "At", "Date & time", "dt" }, new[] { "Kind", "Kind" }, new[] { "Name", "Item" }, new[] { "LotNo", "Lot" }, new[] { "Expiry", "Expiry", "d" },
                        new[] { "Move", "Entry" }, new[] { "Qty", "Qty" }, new[] { "Ref", "Ref." }, new[] { "Note", "Note" }, new[] { "DoneBy", "By" } }),
            _ => ($@"SELECT c.CampDate AS At, c.CampNo, c.Name, c.Venue, c.City, c.Organiser, c.MedicalOfficer, c.TargetUnits,
                            (SELECT COUNT(*) FROM bb.Donation n WHERE n.CampId = c.CampId) AS Registered,
                            (SELECT COUNT(*) FROM bb.Donation n WHERE n.CampId = c.CampId AND n.CollectionStart IS NOT NULL AND n.CollectionResult <> 'STOPPED') AS Collected,
                            (SELECT COUNT(*) FROM bb.Donation n WHERE n.CampId = c.CampId AND n.DeferType IS NOT NULL) AS Deferred, c.Status
                       FROM bb.Camp c WHERE c.FacilityId = @facilityId AND c.CampDate >= @fd AND c.CampDate <= @td ORDER BY c.CampDate",
                new[] { new[] { "At", "Date", "d" }, new[] { "CampNo", "Camp no." }, new[] { "Name", "Camp" }, new[] { "Venue", "Venue" }, new[] { "City", "City" }, new[] { "Organiser", "Organiser" },
                        new[] { "MedicalOfficer", "MO" }, new[] { "TargetUnits", "Target" }, new[] { "Registered", "Registered" }, new[] { "Collected", "Collected" },
                        new[] { "Deferred", "Deferred" }, new[] { "Status", "Status" } })
        };
        await using var c = await _db.OpenAsync();
        var rows = (await c.QueryAsync(sql, new { facilityId, a = Utc(f), b = Utc(t.AddDays(1)), fd = f.ToDateTime(TimeOnly.MinValue), td = t.ToDateTime(TimeOnly.MinValue) }))
            .Select(r => (IDictionary<string, object?>)r).ToList();
        return new BbRegister(k, RegisterTitles[k], cols.ToList(), rows);
    }

    // ================================================================== monthly report
    public async Task<object> MonthlyAsync(int facilityId, int year, int month)
    {
        if (year is < 2000 or > 2100 || month is < 1 or > 12) throw Invalid("month", "Choose the month");
        var f = new DateOnly(year, month, 1); var t = f.AddMonths(1);
        await using var c = await _db.OpenAsync();
        var p = new { facilityId, a = Utc(f), b = Utc(t), fd = f.ToDateTime(TimeOnly.MinValue), td = t.ToDateTime(TimeOnly.MinValue) };
        using var m = await c.QueryMultipleAsync(@"
            -- 0 donors screened and their outcome
            SELECT COUNT(*) AS Screened,
                   SUM(CASE WHEN z.Accepted = 1 THEN 1 ELSE 0 END) AS Accepted,
                   SUM(CASE WHEN z.DeferType = 'TEMP' THEN 1 ELSE 0 END) AS DeferredTemp,
                   SUM(CASE WHEN z.DeferType = 'PERM' THEN 1 ELSE 0 END) AS DeferredPerm,
                   SUM(CASE WHEN z.CampId IS NOT NULL THEN 1 ELSE 0 END) AS AtCamps,
                   SUM(CASE WHEN z.GenderCode = 'F' THEN 1 ELSE 0 END) AS Women,
                   SUM(z.FirstTime) AS FirstTime
              FROM (SELECT n.Accepted, n.DeferType, n.CampId, d.GenderCode,
                           CASE WHEN EXISTS (SELECT 1 FROM bb.Donation o WHERE o.DonorId = n.DonorId AND o.CollectionStart IS NOT NULL AND o.ScreenedAt < n.ScreenedAt) THEN 0 ELSE 1 END AS FirstTime
                      FROM bb.Donation n JOIN bb.Donor d ON d.DonorId = n.DonorId
                     WHERE n.FacilityId = @facilityId AND n.ScreenedAt >= @a AND n.ScreenedAt < @b) z;
            -- 1 collections by donation type
            SELECT n.DonationType AS Name, COUNT(*) AS N FROM bb.Donation n
             WHERE n.FacilityId = @facilityId AND n.CollectionStart >= @a AND n.CollectionStart < @b AND ISNULL(n.CollectionResult, '') <> 'STOPPED'
             GROUP BY n.DonationType ORDER BY N DESC;
            -- 2 collections by result, bag size
            SELECT CONCAT(ISNULL(n.CollectionResult, '?'), ' · ', n.VolumeMl, ' mL ', ISNULL(n.BagType, '')) AS Name, COUNT(*) AS N FROM bb.Donation n
             WHERE n.FacilityId = @facilityId AND n.CollectionStart >= @a AND n.CollectionStart < @b GROUP BY n.CollectionResult, n.VolumeMl, n.BagType ORDER BY N DESC;
            -- 3 collected by blood group
            SELECT ISNULL(n.BloodGroup, '?') AS Name, COUNT(*) AS N FROM bb.Donation n
             WHERE n.FacilityId = @facilityId AND n.CollectionStart >= @a AND n.CollectionStart < @b AND ISNULL(n.CollectionResult, '') <> 'STOPPED' GROUP BY n.BloodGroup ORDER BY Name;
            -- 4 TTI: tested and reactive by marker
            SELECT COUNT(*) AS Tested,
                   SUM(CASE WHEN RTRIM(n.Hiv) = 'R' THEN 1 ELSE 0 END) AS Hiv, SUM(CASE WHEN RTRIM(n.Hbsag) = 'R' THEN 1 ELSE 0 END) AS Hbsag,
                   SUM(CASE WHEN RTRIM(n.Hcv) = 'R' THEN 1 ELSE 0 END) AS Hcv, SUM(CASE WHEN RTRIM(n.Syphilis) = 'R' THEN 1 ELSE 0 END) AS Syphilis,
                   SUM(CASE WHEN RTRIM(n.Malaria) = 'R' THEN 1 ELSE 0 END) AS Malaria,
                   SUM(CASE WHEN n.NotifyStatus IS NOT NULL THEN 1 ELSE 0 END) AS ToInform, SUM(CASE WHEN n.NotifyStatus IN ('INFORMED', 'REFERRED') THEN 1 ELSE 0 END) AS Informed
              FROM bb.Donation n WHERE n.FacilityId = @facilityId AND n.TestedAt >= @a AND n.TestedAt < @b;
            -- 5 components prepared
            SELECT t.Name, COUNT(*) AS N FROM bb.Unit u JOIN bb.ComponentType t ON t.Code = u.ComponentCode
             WHERE u.FacilityId = @facilityId AND u.Source = 'OWN' AND ISNULL(u.PreparedAt, u.CreatedAt) >= @a AND ISNULL(u.PreparedAt, u.CreatedAt) < @b GROUP BY t.Name, t.SortOrder ORDER BY t.SortOrder;
            -- 6 issued, transfused, returned by component
            SELECT t.Name, SUM(CASE WHEN x.IssuedAt >= @a AND x.IssuedAt < @b THEN 1 ELSE 0 END) AS Issued,
                   SUM(CASE WHEN x.TransfusedAt >= @a AND x.TransfusedAt < @b THEN 1 ELSE 0 END) AS Transfused,
                   SUM(CASE WHEN x.ReturnedAt >= @a AND x.ReturnedAt < @b THEN 1 ELSE 0 END) AS Returned
              FROM bb.CrossMatch x JOIN bb.Request r ON r.RequestId = x.RequestId JOIN bb.Unit u ON u.UnitId = x.UnitId JOIN bb.ComponentType t ON t.Code = u.ComponentCode
             WHERE r.FacilityId = @facilityId AND ((x.IssuedAt >= @a AND x.IssuedAt < @b) OR (x.TransfusedAt >= @a AND x.TransfusedAt < @b) OR (x.ReturnedAt >= @a AND x.ReturnedAt < @b))
             GROUP BY t.Name, t.SortOrder ORDER BY t.SortOrder;
            -- 7 requests and cross-matches
            SELECT (SELECT COUNT(*) FROM bb.Request r WHERE r.FacilityId = @facilityId AND r.RequestedAt >= @a AND r.RequestedAt < @b) AS Requests,
                   (SELECT COUNT(*) FROM bb.Request r WHERE r.FacilityId = @facilityId AND r.RequestedAt >= @a AND r.RequestedAt < @b AND r.Priority = 'EMERGENCY') AS Emergency,
                   (SELECT COUNT(*) FROM bb.Request r WHERE r.FacilityId = @facilityId AND r.RequestedAt >= @a AND r.RequestedAt < @b AND r.AdmissionId IS NOT NULL) AS Inpatient,
                   (SELECT COUNT(*) FROM bb.CrossMatch x JOIN bb.Request r ON r.RequestId = x.RequestId WHERE r.FacilityId = @facilityId AND x.DoneAt >= @a AND x.DoneAt < @b) AS CrossMatched,
                   (SELECT COUNT(*) FROM bb.CrossMatch x JOIN bb.Request r ON r.RequestId = x.RequestId JOIN bb.Unit u ON u.UnitId = x.UnitId JOIN bb.ComponentType t ON t.Code = u.ComponentCode
                     WHERE r.FacilityId = @facilityId AND x.DoneAt >= @a AND x.DoneAt < @b AND t.Kind IN ('RED', 'WHOLE')) AS RedCrossMatched,
                   (SELECT COUNT(*) FROM bb.CrossMatch x JOIN bb.Request r ON r.RequestId = x.RequestId JOIN bb.Unit u ON u.UnitId = x.UnitId JOIN bb.ComponentType t ON t.Code = u.ComponentCode
                     WHERE r.FacilityId = @facilityId AND x.TransfusedAt >= @a AND x.TransfusedAt < @b AND t.Kind IN ('RED', 'WHOLE')) AS RedTransfused;
            -- 8 discards by reason
            SELECT LEFT(ISNULL(z.Reason, N'—'), 60) AS Name, COUNT(*) AS N FROM (
                SELECT CASE WHEN u.DiscardReason LIKE N'%expir%' OR u.ExpiresAt <= u.DiscardedAt THEN N'Expired' ELSE u.DiscardReason END AS Reason
                  FROM bb.Unit u WHERE u.FacilityId = @facilityId AND u.Status = 'DISCARDED' AND u.DiscardedAt >= @a AND u.DiscardedAt < @b
                UNION ALL
                SELECT n.DiscardReason FROM bb.Donation n WHERE n.FacilityId = @facilityId AND n.Status = 'DISCARDED' AND n.CollectionStart IS NOT NULL
                   AND n.DiscardedAt >= @a AND n.DiscardedAt < @b AND NOT EXISTS (SELECT 1 FROM bb.Unit u WHERE u.DonationId = n.DonationId)) z
             GROUP BY LEFT(ISNULL(z.Reason, N'—'), 60) ORDER BY N DESC;
            -- 9 transfusion reactions
            SELECT CONCAT(a.ReactionType, ISNULL(' · ' + a.Severity, '')) AS Name, COUNT(*) AS N, SUM(CASE WHEN a.HvpiReported = 1 THEN 1 ELSE 0 END) AS Hvpi
              FROM bb.Reaction a JOIN bb.Request r ON r.RequestId = a.RequestId
             WHERE r.FacilityId = @facilityId AND a.ReportedAt >= @a AND a.ReportedAt < @b GROUP BY a.ReactionType, a.Severity ORDER BY N DESC;
            -- 10 donor reactions
            SELECT CONCAT(n.ReactionType, ISNULL(' · ' + n.ReactionSeverity, '')) AS Name, COUNT(*) AS N FROM bb.Donation n
             WHERE n.FacilityId = @facilityId AND n.ReactionType IS NOT NULL AND n.CollectionStart >= @a AND n.CollectionStart < @b GROUP BY n.ReactionType, n.ReactionSeverity ORDER BY N DESC;
            -- 11 camps
            SELECT COUNT(DISTINCT c.CampId) AS Camps, COUNT(n.DonationId) AS Units
              FROM bb.Camp c LEFT JOIN bb.Donation n ON n.CampId = c.CampId AND n.CollectionStart IS NOT NULL AND ISNULL(n.CollectionResult, '') <> 'STOPPED'
             WHERE c.FacilityId = @facilityId AND c.CampDate >= @fd AND c.CampDate < @td AND c.Status <> 'CANCELLED';
            -- 12 quality control
            SELECT t.Name, COUNT(DISTINCT q.UnitId) AS Units, SUM(CASE WHEN q.Pass = 1 THEN 1 ELSE 0 END) AS Passed, SUM(CASE WHEN q.Pass = 0 THEN 1 ELSE 0 END) AS Failed
              FROM bb.Qc q JOIN bb.Unit u ON u.UnitId = q.UnitId JOIN bb.ComponentType t ON t.Code = u.ComponentCode
             WHERE u.FacilityId = @facilityId AND q.DoneAt >= @a AND q.DoneAt < @b GROUP BY t.Name, t.SortOrder ORDER BY t.SortOrder;
            -- 13 equipment: readings out of range, breakdowns
            SELECT (SELECT COUNT(*) FROM bb.TempLog l JOIN bb.Equipment e ON e.EquipmentId = l.EquipmentId WHERE e.FacilityId = @facilityId AND l.ReadAt >= @a AND l.ReadAt < @b) AS Readings,
                   (SELECT COUNT(*) FROM bb.TempLog l JOIN bb.Equipment e ON e.EquipmentId = l.EquipmentId WHERE e.FacilityId = @facilityId AND l.ReadAt >= @a AND l.ReadAt < @b AND l.OutOfRange = 1) AS OutOfRange,
                   (SELECT COUNT(*) FROM bb.EquipmentEvent v JOIN bb.Equipment e ON e.EquipmentId = v.EquipmentId WHERE e.FacilityId = @facilityId AND v.EventDate >= @fd AND v.EventDate < @td AND v.Kind = 'BREAKDOWN') AS Breakdowns,
                   (SELECT COUNT(*) FROM bb.EquipmentEvent v JOIN bb.Equipment e ON e.EquipmentId = v.EquipmentId WHERE e.FacilityId = @facilityId AND v.EventDate >= @fd AND v.EventDate < @td AND v.Kind = 'CALIBRATION') AS Calibrations;
            -- 14 stock at month end (units on the shelf now, for the current month)
            SELECT t.Name, u.BloodGroup AS Grp, COUNT(*) AS N FROM bb.Unit u JOIN bb.ComponentType t ON t.Code = u.ComponentCode
             WHERE u.FacilityId = @facilityId AND u.Status IN ('AVAILABLE', 'RESERVED') AND u.ExpiresAt > SYSUTCDATETIME() GROUP BY t.Name, t.SortOrder, u.BloodGroup ORDER BY t.SortOrder, u.BloodGroup;
            -- 15 bags and kits used
            SELECT s.Kind, s.Name, -SUM(mv.Qty) AS Used FROM bb.SupplyMove mv JOIN bb.SupplyLot l ON l.LotId = mv.LotId JOIN bb.Supply s ON s.SupplyId = l.SupplyId
             WHERE s.FacilityId = @facilityId AND mv.Kind IN ('USE', 'DISCARD') AND mv.At >= @a AND mv.At < @b GROUP BY s.Kind, s.Name ORDER BY s.Kind, s.Name;", p);
        // rows as { camelCase: value } so the page reads them like any other answer
        static Dictionary<string, object?> One(object row) => ((IDictionary<string, object?>)row).ToDictionary(kv => char.ToLowerInvariant(kv.Key[0]) + kv.Key[1..], kv => kv.Value);
        async Task<List<Dictionary<string, object?>>> Many() => (await m.ReadAsync()).Select(r => One(r)).ToList();
        async Task<Dictionary<string, object?>> Single() => One(await m.ReadSingleAsync());
        var donors = await Single();
        var byType = await Many(); var byResult = await Many(); var byGroup = await Many();
        var tti = await Single(); var components = await Many(); var issued = await Many(); var requests = await Single();
        var discards = await Many(); var reactions = await Many(); var donorReactions = await Many(); var camps = await Single();
        var qc = await Many(); var equipment = await Single(); var stock = await Many(); var supplies = await Many();
        var facility = await c.ExecuteScalarAsync<string?>("SELECT Name FROM core.Facility WHERE FacilityId = @facilityId", new { facilityId });
        return new
        {
            facility, year, month, monthName = f.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
            donors, byType, byResult, byGroup, tti, components, issued, requests, discards, reactions, donorReactions, camps, qc, equipment,
            stock = f.Year == Today.Year && f.Month == Today.Month ? stock : null, supplies
        };
    }
}
