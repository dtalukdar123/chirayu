using Dapper;
using Hmis.Api.Opd;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Billing;

/// <summary>A surgery charge line posted from the theatre (change 114).</summary>
public sealed record OtChargeLine(string Kind, int ServiceId, int? DoctorId, decimal Rate, string? Remarks);

/// <summary>Operation theatre (change 114): the surgery's charges go onto the patient's IP account, Source OT.</summary>
public sealed partial class IpBillingService
{
    /// <summary>
    /// Posts the surgery's lines in one go. A line keeps its key (OT:surgery:kind[:service]) while active, so the same surgery
    /// cannot be charged twice; when billing cancels a line on the IP bill, it can be posted again.
    /// </summary>
    public Task<IpAccountDto> PostSurgeryChargesAsync(long admissionId, long surgeryId, string surgeryNo, IReadOnlyList<OtChargeLine> lines, int facilityId, string by,
        Func<SqlConnection, SqlTransaction, Task>? also = null) => Change(admissionId, facilityId, async (c, tx, a) =>
    {
        if (lines.Count == 0) throw Invalid("lines", "Nothing to post");
        var stay = StayAt(await Stays(c, tx, a.Id), DateTime.UtcNow);
        var tariffId = await TariffFor(c, tx, a);
        var prices = await Prices(c, tx, lines.Select(l => l.ServiceId), stay?.WardClassCode, tariffId);
        var today = Today.ToDateTime(TimeOnly.MinValue);
        var i = 0;
        foreach (var l in lines)
        {
            var f = $"lines.{i++}.";
            if (!prices.TryGetValue(l.ServiceId, out var p) || await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bill.Service WHERE ServiceId = @id AND FacilityId = @facilityId",
                    new { id = l.ServiceId, facilityId }, tx) == 0)
                throw Invalid(f + "serviceId", "The service is not in the service master");
            if (!p.Active) throw Invalid(f + "serviceId", $"{p.Name} is no longer offered");
            var rate = R2(l.Rate);
            if (rate is < 0 or > 10000000) throw Invalid(f + "rate", $"Check the amount for {p.Name}");
            if (rate != p.Price && !p.AllowPriceEdit) throw Invalid(f + "rate", $"The price of {p.Name} is set in the service master ({p.Price:0.00}); it cannot be changed here");
            var key = l.Kind == "OTHER" ? $"OT:{surgeryId}:OTHER:{l.ServiceId}" : $"OT:{surgeryId}:{l.Kind}";
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bill.IpCharge WHERE AdmissionId = @aid AND AutoKey = @key AND Status = 'ACTIVE'", new { aid = a.Id, key }, tx) > 0)
                throw new OpdConflict($"{p.Name} for this surgery is already on the IP bill. Cancel it there first to post it again.");
            var id = await c.ExecuteScalarAsync<long>(@"INSERT bill.IpCharge (AdmissionId, ChargeDate, ServiceId, ServiceCode, ServiceName, GroupCode, DoctorId, BedId, WardClassCode, Qty, UnitPrice, BasePrice,
                    GrossAmount, TaxPercent, Source, AutoKey, Remarks, CreatedBy)
                OUTPUT INSERTED.IpChargeId
                VALUES (@aid, @today, @svc, @code, @name, @grp, @doc, @bed, @wc, 1, @rate, @base, @rate, @tax, 'OT', @key, @remarks, @by)",
                new { aid = a.Id, today, svc = p.ServiceId, code = p.Code, name = p.Name, grp = p.GroupCode, doc = l.DoctorId, bed = stay?.BedId, wc = stay?.WardClassCode,
                      rate, @base = p.BasePrice, tax = p.GstPercent, key, remarks = Clean($"{surgeryNo} {l.Remarks}".Trim(), 200), by }, tx);
            await Audit(c, tx, "bill.IpCharge", id.ToString(), "C", null, new { what = "Surgery charge", a.IpNo, surgeryNo, service = p.Code, rate }, by);
        }
        if (also is not null) await also(c, tx);
        return await Finish(c, tx, a.Id, facilityId, by);
    });

    /// <summary>The surgery's charges on the IP bill (active and cancelled).</summary>
    public async Task<IEnumerable<dynamic>> SurgeryChargesAsync(long admissionId, long surgeryId)
    {
        await using var c = await _db.OpenAsync();
        return await c.QueryAsync(@"SELECT IpChargeId AS id, ServiceName AS service, GrossAmount AS amount, Status AS status, AutoKey AS autoKey, CreatedAt AS createdAt, CreatedBy AS createdBy
              FROM bill.IpCharge WHERE AdmissionId = @admissionId AND AutoKey LIKE @key ORDER BY IpChargeId", new { admissionId, key = $"OT:{surgeryId}:%" });
    }
}
