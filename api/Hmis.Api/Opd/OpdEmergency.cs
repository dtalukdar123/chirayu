using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Hmis.Api.Opd;

/// <summary>
/// The OPD visit behind an emergency attendance (change 041). It carries the emergency doctor's note (doctor workbench),
/// the consultation fee (the doctor's new-visit fee) and the orders, which are billed at OP Bill like any visit.
/// </summary>
public sealed partial class OpdService
{
    internal static async Task<(long VisitId, string VisitNo, string DoctorName)> CreateEmergencyVisit(SqlConnection c, IDbTransaction tx, long patientId, string uhid,
        int doctorId, int facilityId, DateOnly today, string erNo, string by)
    {
        var doctor = await FindDoctor(c, tx, doctorId, facilityId);
        var fee = await c.ExecuteScalarAsync<decimal>("SELECT NewVisitFee FROM opd.Doctor WHERE DoctorId = @doctorId", new { doctorId = doctor.Id }, tx);
        var visitSeq = await NextNumber(c, tx, facilityId, today, "VISIT", 0);
        var token = await NextNumber(c, tx, facilityId, today, "TOKEN", doctor.Id);
        var visitNo = "OP" + today.ToString("yyMMdd") + visitSeq.ToString("D5");
        long visitId;
        try
        {
            visitId = await c.ExecuteScalarAsync<long>(@"
                INSERT opd.Visit (VisitNo, FacilityId, PatientId, DoctorId, DepartmentId, VisitDate, TokenNo, VisitType, Fee, Status, BillStatus, StartedAt, CreatedBy)
                OUTPUT INSERTED.VisitId
                VALUES (@visitNo, @facilityId, @patientId, @did, @dep, @today, @token, 'EMERGENCY', @fee, 'IN_CONSULT', 'UNBILLED', SYSUTCDATETIME(), @by)",
                new { visitNo, facilityId, patientId, did = doctor.Id, dep = doctor.DepartmentId, today, token, fee, by }, tx);
        }
        catch (SqlException sx) when (IsUniqueViolation(sx, "UX_Visit_PatientDoctorDay"))
        {
            throw new OpdConflict($"The patient already has a visit with Dr {doctor.Name} today. Choose another doctor, or continue that visit.");
        }
        await Audit(c, tx, "Visit", visitNo, "C", null, new { visitNo, uhid, doctorId = doctor.Id, token, visitType = "EMERGENCY", fee, source = erNo }, by);
        return (visitId, visitNo, doctor.Name);
    }

    /// <summary>The emergency doctor changes before the note is started: the visit moves to the new doctor.</summary>
    internal static async Task<string> MoveEmergencyVisit(SqlConnection c, IDbTransaction tx, long visitId, int doctorId, int facilityId, string by)
    {
        var doctor = await FindDoctor(c, tx, doctorId, facilityId);
        var fee = await c.ExecuteScalarAsync<decimal>("SELECT NewVisitFee FROM opd.Doctor WHERE DoctorId = @doctorId", new { doctorId = doctor.Id }, tx);
        var day = await c.ExecuteScalarAsync<DateTime>("SELECT VisitDate FROM opd.Visit WHERE VisitId = @visitId", new { visitId }, tx);
        var token = await NextNumber(c, tx, facilityId, DateOnly.FromDateTime(day), "TOKEN", doctor.Id);   // tokens are per doctor and day
        await c.ExecuteAsync(@"UPDATE opd.Visit SET DoctorId = @did, DepartmentId = @dep, TokenNo = @token, Fee = CASE WHEN BillStatus = 'UNBILLED' THEN @fee ELSE Fee END, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @by
             WHERE VisitId = @visitId", new { did = doctor.Id, dep = doctor.DepartmentId, token, fee, by, visitId }, tx);
        return doctor.Name;
    }
}
