using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Opd;

internal sealed class TodayVisitRow
{
    public int TokenNo { get; set; }
    public string BillStatus { get; set; } = "";
}

/// <summary>
/// A consultation billed straight at the OP bill counter, without an appointment and without a token first.
/// The bill makes the OPD visit (and its token) in the same transaction, so the patient still appears in the
/// doctor's worklist and on the waiting-hall display.
/// </summary>
public sealed partial class OpdService
{
    /// <summary>Checks the doctor can see the patient today and works out new visit / follow-up and the fee.</summary>
    internal static async Task<(DoctorDto Doctor, VisitTypeInfo Type)> WalkInQuote(SqlConnection c, IDbTransaction? tx, long patientId, int doctorId, int facilityId, DateOnly today, string cat = "OPD")
    {
        var doctor = await FindDoctor(c, tx, doctorId, facilityId, "lines");
        var leave = await LeaveOn(c, tx, doctor.Id, today);
        if (leave is not null) throw new OpdConflict($"Dr {doctor.Name} is on leave today. Choose another doctor.");
        var existing = await c.QuerySingleOrDefaultAsync<TodayVisitRow>(@"SELECT TOP 1 TokenNo, BillStatus FROM opd.Visit
             WHERE PatientId = @patientId AND DoctorId = @doctorId AND VisitDate = @today AND VisitCategory = @cat AND Status <> 'CANCELLED'",
            new { patientId, doctorId = doctor.Id, today, cat }, tx);
        if (existing is not null)
            throw new OpdConflict(existing.BillStatus == "UNBILLED"
                ? $"The patient already has token {existing.TokenNo} with Dr {doctor.Name} today. Tick it under 'Consultations to bill' instead."
                : $"The patient already has token {existing.TokenNo} with Dr {doctor.Name} today, and it is {(existing.BillStatus == "FREE" ? "free" : "billed")}.");
        var vt = await ComputeVisitType(c, tx, patientId, doctor, today, cat);
        return (doctor, vt);
    }

    /// <summary>Makes the visit and token for a consultation being billed. The bill marks it billed.</summary>
    internal static async Task<(long VisitId, int TokenNo)> CreateWalkIn(SqlConnection c, IDbTransaction tx, long patientId, string uhid, DoctorDto doctor, VisitTypeInfo vt,
        int facilityId, DateOnly today, string by, string cat = "OPD")
    {
        var visitNo = await Hmis.Api.Framework.NumberSeries.NextAsync(c, tx, facilityId, SeriesKey(cat));
        var token = await NextNumber(c, tx, facilityId, today, "TOKEN", doctor.Id);
        long visitId;
        try
        {
            visitId = await c.ExecuteScalarAsync<long>(@"
                INSERT opd.Visit (VisitNo, FacilityId, PatientId, DoctorId, DepartmentId, VisitDate, TokenNo, VisitType, VisitCategory, Fee, BillStatus, CreatedBy)
                OUTPUT INSERTED.VisitId
                VALUES (@visitNo, @facilityId, @patientId, @did, @dep, @today, @token, @type, @cat, @fee, 'UNBILLED', @by)",
                new { visitNo, facilityId, patientId, did = doctor.Id, dep = doctor.DepartmentId, today, token, type = vt.VisitType, cat, fee = vt.Fee, by }, tx);
        }
        catch (SqlException sx) when (IsUniqueViolation(sx, "UX_Visit_PatientDoctorDay"))
        {
            throw new OpdConflict($"This patient is already in Dr {doctor.Name}'s queue today");
        }
        await Audit(c, tx, "Visit", visitNo, "C", null,
            new { visitNo, uhid, doctorId = doctor.Id, token, vt.VisitType, vt.Fee, source = "OP bill" }, by);
        return (visitId, token);
    }
}
