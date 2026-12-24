using System.Data;
using Dapper;
using Hmis.Api.Opd;
using Hmis.Api.Patients;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Ipd;

public sealed record TransferRequest(int? BedId, string? Reason, bool? UpgradeConsent, bool? RetainBed = null, string? RetainReason = null);

/// <summary>
/// Bed transfer (change 049): moves an admitted patient to another free bed. The old bed is freed at once.
/// The bed charge follows by midnight census: the bed held at midnight decides the day's rate.
/// Not once the final bill is made (cancel it first). A transit bed (ER observation) is never a transfer target.
/// </summary>
public sealed partial class IpdService
{
    public async Task<AdmissionDto> TransferAsync(long admissionId, TransferRequest r, int facilityId, string by)
    {
        if (r.BedId is not { } bedId) throw Invalid("bedId", "Choose the new bed");
        var why = Clean(r.Reason, 200) ?? throw Invalid("reason", "Say why the patient is moved (doctor's advice, patient's request, upgrade ...)");
        await using var c = await _db.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        try
        {
            var a = await c.QuerySingleOrDefaultAsync<(string IpNo, string Status, string? GenderCode, string PayerType, string? EntitledClassCode, bool UpgradeConsent)>(@"
                SELECT a.IpNo, a.Status, p.GenderCode, a.PayerType, a.EntitledClassCode, a.UpgradeConsent
                  FROM ipd.Admission a WITH (UPDLOCK) JOIN pat.Patient p ON p.PatientId = a.PatientId
                 WHERE a.AdmissionId = @admissionId AND a.FacilityId = @facilityId", new { admissionId, facilityId }, tx);
            if (a.IpNo is null) throw new NotFound("Admission not found");
            if (a.Status != "ADMITTED") throw new OpdConflict("Only a patient who is admitted now can be moved");
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bill.Bill WHERE AdmissionId = @admissionId AND BillKind = 'IP' AND Status = 'FINAL'", new { admissionId }, tx) > 0)
                throw new OpdConflict("The final bill is made. Cancel it before moving the patient.");
            var cur = await c.QuerySingleOrDefaultAsync<(long Id, int BedId, string Code)>(@"SELECT ab.AdmissionBedId, ab.BedId, bd.Code FROM ipd.AdmissionBed ab WITH (UPDLOCK)
                  JOIN ipd.Bed bd ON bd.BedId = ab.BedId WHERE ab.AdmissionId = @admissionId AND ab.ToAt IS NULL", new { admissionId }, tx);
            if (cur.BedId == bedId) throw Invalid("bedId", "The patient is already in that bed");
            // change 093: back to a bed kept for this patient frees the hold; keeping the bed being left needs a reason
            await c.ExecuteAsync(@"UPDATE ipd.BedRetention SET ReleasedAt = SYSUTCDATETIME(), ReleasedBy = @by, ReleaseReason = N'Patient back in the bed'
                  WHERE BedId = @bedId AND AdmissionId = @admissionId AND ReleasedAt IS NULL", new { bedId, admissionId, by }, tx);
            var retainWhy = r.RetainBed == true ? Clean(r.RetainReason, 200) ?? throw Invalid("retainReason", "Say why the bed is kept (to ICU, to OT, for dialysis …)") : null;
            var bed = await c.QuerySingleOrDefaultAsync<FreeBedDto>(FreeBedSql.Replace("FROM ipd.Bed bd", "FROM ipd.Bed bd WITH (UPDLOCK, HOLDLOCK)") + " AND bd.BedId = @bedId",
                new { facilityId, bedId }, tx) ?? throw new OpdConflict("That bed is no longer free. Choose another.");
            if (bed.IsTransit) throw Invalid("bedId", $"{bed.BedTypeName} is only for the first hours after arrival; move the patient to a ward bed");
            if ((bed.GenderPolicy == "MALE" && a.GenderCode == "F") || (bed.GenderPolicy == "FEMALE" && a.GenderCode == "M"))
                throw Invalid("bedId", $"{bed.WardName} is a {bed.GenderPolicy.ToLowerInvariant()} ward");
            var consent = a.UpgradeConsent;
            if (a.PayerType != "CASH" && a.EntitledClassCode is { } ent)
            {
                var rank = await c.ExecuteScalarAsync<int?>("SELECT SortOrder FROM core.LookupValue WHERE TypeCode = 'WARD_CLASS' AND Code = @ent", new { ent }, tx) ?? 0;
                var upgrade = bed.ClassRank <= RoomClassMaxRank && rank <= RoomClassMaxRank && bed.ClassRank > rank;
                if (upgrade && !consent && r.UpgradeConsent != true)
                    throw Invalid("upgradeConsent", $"The bed is {bed.WardClassName}, above the covered class. Take the patient's written consent to pay the difference, then tick it.");
                if (upgrade && r.UpgradeConsent == true) consent = true;
            }
            var now = DateTime.UtcNow;
            await c.ExecuteAsync("UPDATE ipd.AdmissionBed SET ToAt = @now WHERE AdmissionBedId = @id", new { now, id = cur.Id }, tx);
            await c.ExecuteAsync("INSERT ipd.AdmissionBed (AdmissionId, BedId, FromAt, Reason, CreatedBy) VALUES (@admissionId, @bedId, @now, 'TRANSFER', @by)", new { admissionId, bedId, now, by }, tx);
            if (retainWhy is not null)
                await c.ExecuteAsync("INSERT ipd.BedRetention (BedId, AdmissionId, Reason, FromAt, RetainedBy) VALUES (@old, @admissionId, @retainWhy, @now, @by)", new { old = cur.BedId, admissionId, retainWhy, now, by }, tx);
            if (consent != a.UpgradeConsent) await c.ExecuteAsync("UPDATE ipd.Admission SET UpgradeConsent = 1 WHERE AdmissionId = @admissionId", new { admissionId }, tx);
            await Audit(c, tx, "ipd.Admission", a.IpNo, "U", new { bed = cur.Code }, new { what = "bed transfer", bed = bed.Code, why, retained = retainWhy is not null ? cur.Code : null }, by);
            await tx.CommitAsync();
        }
        catch (SqlException e) when (e.Number is 2601 or 2627)
        {
            await tx.RollbackAsync();
            throw new OpdConflict("Someone has just put a patient in that bed. Choose another.");
        }
        catch { await tx.RollbackAsync(); throw; }
        return await LoadAdmission(c, facilityId, admissionId) ?? throw new NotFound("Admission not found");
    }
}
