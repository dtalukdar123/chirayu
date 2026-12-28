namespace Hmis.Api.Patients;

// JSON contract shared with the front-end (frontend/front-office/patient-registration.html).
// Property names serialise as camelCase.

public sealed class PatientDto
{
    public string? Uhid { get; set; }
    /// <summary>Read only (change 086): recorded deaths and the UHIDs merged into this record.</summary>
    public bool IsDeceased { get; set; }
    public DateTime? DeceasedAt { get; set; }
    public List<string>? MergedFrom { get; set; }
    public string? Title { get; set; }
    public string? FirstName { get; set; }
    public string? MiddleName { get; set; }
    public string? LastName { get; set; }
    public string? Gender { get; set; }
    public DateOnly? Dob { get; set; }
    public bool DobEstimated { get; set; }
    public string? MaritalStatus { get; set; }
    public string? BloodGroup { get; set; }
    public string? Nationality { get; set; }
    public string? PreferredLanguage { get; set; }
    public string? Religion { get; set; }
    public string? Occupation { get; set; }
    public string? Education { get; set; }
    public string? MobileCountryCode { get; set; }
    public string? Mobile { get; set; }
    public string? AltPhone { get; set; }
    public string? Email { get; set; }
    public bool CommSms { get; set; } = true;
    public bool CommWhatsapp { get; set; } = true;
    public bool CommEmail { get; set; }
    public string? FatherName { get; set; }
    public string? MotherName { get; set; }
    public string? SpouseName { get; set; }
    public string? AbhaNumber { get; set; }
    public string? AbhaAddress { get; set; }
    /// <summary>When and by whom the ABHA was verified with ABDM by OTP (read only; set by /api/abdm/link).</summary>
    public DateTime? AbhaVerifiedAt { get; set; }
    public string? AbhaVerifiedBy { get; set; }
    public string? ReferralSource { get; set; }
    public string? ReferredBy { get; set; }
    public bool IsVip { get; set; }
    public string? VipNote { get; set; }
    public string? Remarks { get; set; }
    public AddressDto? Address { get; set; }
    /// <summary>Change 094: the permanent address when it differs from the present one (empty = same as present).</summary>
    public AddressDto? PermanentAddress { get; set; }
    /// <summary>Change 094: who referred the patient (up to four).</summary>
    public List<ReferralDto> Referrals { get; set; } = new();
    /// <summary>Change 094: where reports go (REPORT_TO list).</summary>
    public string? ReportTo { get; set; }
    /// <summary>Change 094: disability (Divyang) type and percentage.</summary>
    public string? DisabilityCode { get; set; }
    public int? DisabilityPercent { get; set; }
    /// <summary>Change 094: a newborn's mother (her UHID), filled with her name on the way out.</summary>
    public string? MotherUhid { get; set; }
    public string? MotherPatientName { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public long? MotherPatientId { get; set; }
    /// <summary>Change 094: medico-legal case noted at registration.</summary>
    public bool IsMlc { get; set; }
    public string? MlcNumber { get; set; }
    public string? MlcPoliceStation { get; set; }
    public string? MlcNote { get; set; }
    /// <summary>Change 094: the company's referral letter (LOA) now in use. Saved with a company or insurer payer.</summary>
    public LetterDto? Letter { get; set; }
    public List<IdentifierDto> Identifiers { get; set; } = new();
    public List<KinDto> Kin { get; set; } = new();
    public PayerDto? Payer { get; set; }
    /// <summary>Present only for international patients (foreign nationals).</summary>
    public InternationalDto? International { get; set; }
    /// <summary>Photo as a data URL (data:image/jpeg;base64,...).</summary>
    public string? Photo { get; set; }

    // Read-only on the way out
    public int? FacilityId { get; set; }
    public DateTime? RegisteredAt { get; set; }
    public string? RegisteredBy { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }

    // Required on update
    public string? ModificationReason { get; set; }
}

public sealed class AddressDto
{
    public string? Line1 { get; set; }
    public string? Line2 { get; set; }
    public string? Locality { get; set; }
    public string? City { get; set; }
    public string? District { get; set; }
    public string? StateCode { get; set; }
    public string? Pin { get; set; }
    public string? CountryCode { get; set; }
}

public sealed class ReferralDto
{
    public string? Type { get; set; }       // REF_TYPE list
    public int? DoctorId { get; set; }      // DOCTOR_IN: a doctor of this hospital
    public int? ReferrerId { get; set; }    // change 108: a referrer on the CRM list
    public string? Name { get; set; }       // filled from the doctor for DOCTOR_IN
    public string? Place { get; set; }
    public string? Phone { get; set; }
    public string? Note { get; set; }
}

/// <summary>A company's referral letter (letter of authorisation) for one patient (change 094).</summary>
public sealed class LetterDto
{
    public long? Id { get; set; }
    public int? PayerId { get; set; }
    public string? PayerName { get; set; }
    public string? LetterNo { get; set; }
    public DateOnly? IssueDate { get; set; }
    public DateOnly? ValidTill { get; set; }
    public decimal? SumInsured { get; set; }
    public decimal? CreditLimit { get; set; }
    public decimal? OrgPercent { get; set; }
    public bool CoversConsult { get; set; } = true;
    public bool CoversServices { get; set; } = true;
    public bool CoversPharmacy { get; set; }
    public bool CoversIp { get; set; }
    public string? EmployeeName { get; set; }
    public string? EmployeeCode { get; set; }
    public string? Relation { get; set; }
    public string? Grade { get; set; }
    public string? Designation { get; set; }
    public string? PolicyHolder { get; set; }
    public string? Remarks { get; set; }
    // read only
    public string? Status { get; set; }
    public decimal CreditUsed { get; set; }
    public DateTime? CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
}

public sealed class IdentifierDto
{
    public string? Type { get; set; }
    /// <summary>Full number on the way in. On the way out, the masked number for Aadhaar.</summary>
    public string? Number { get; set; }
    /// <summary>True when Number is masked; send it back unchanged with Keep = true to retain it.</summary>
    public bool Masked { get; set; }
    public bool Keep { get; set; }
}

public sealed class KinDto
{
    public string? Name { get; set; }
    public string? Relation { get; set; }
    public string? Phone { get; set; }
    public bool IsEmergency { get; set; }
}

public sealed class PayerDto
{
    public string? Type { get; set; }          // payer type code (core.PayerType): CASH, CORP, INS, GOV or one added in Payer types
    public string? Settle { get; set; }        // how bills are settled, filled by the server: CASH, CORP, INS, GOV or FREE
    public string? Reason { get; set; }        // free care: why (compulsory when the payer type says so)
    public int? PayerId { get; set; }
    public string? PayerName { get; set; }     // filled on the way out
    public string? PolicyNumber { get; set; }
    public string? MemberId { get; set; }
    public string? EmployeeCode { get; set; }
    public string? SchemeCode { get; set; }
    public DateOnly? ValidTill { get; set; }
}

public sealed class InternationalDto
{
    // Passport
    public string? PassportNumber { get; set; }
    public string? PassportCountry { get; set; }
    public string? PassportPlace { get; set; }
    public DateOnly? PassportIssueDate { get; set; }
    public DateOnly? PassportExpiryDate { get; set; }
    public string? OciNumber { get; set; }
    // Visa (not needed for OCI holders and citizens of Nepal or Bhutan)
    public string? VisaType { get; set; }
    public string? VisaNumber { get; set; }
    public string? VisaEntries { get; set; }
    public string? VisaPlace { get; set; }
    public DateOnly? VisaIssueDate { get; set; }
    public DateOnly? VisaValidTill { get; set; }
    // Arrival in India
    public DateOnly? ArrivalDate { get; set; }
    public string? ArrivedFrom { get; set; }
    public string? PortOfArrival { get; set; }
    public int? IntendedStayDays { get; set; }
    public string? LocalStay { get; set; }
    // Home country
    public string? HomeAddress { get; set; }
    public string? HomeCity { get; set; }
    public string? HomeCountry { get; set; }
    public string? HomePhone { get; set; }
    public string? HomeContactName { get; set; }
    public string? HomeContactRelation { get; set; }
    public string? HomeContactPhone { get; set; }
    // Treatment arrangement
    public string? Sponsor { get; set; }
    public string? SponsorName { get; set; }
    public string? SponsorLetterNumber { get; set; }
    public DateOnly? SponsorLetterDate { get; set; }
    public string? FacilitatorName { get; set; }
    public string? FacilitatorPhone { get; set; }
    public string? ReferringHospital { get; set; }
    public bool InterpreterNeeded { get; set; }
    public string? InterpreterLanguage { get; set; }
    // FRRO
    public bool FormCSubmitted { get; set; }
    public string? FormCNumber { get; set; }
    public DateOnly? FormCDate { get; set; }

    public List<AttendantDto> Attendants { get; set; } = new();

    /// <summary>Visa types that need no visa number or validity.</summary>
    public static readonly string[] NoVisaTypes = { "OCI", "NEPBHU" };
}

public sealed class AttendantDto
{
    public string? Name { get; set; }
    public string? Relation { get; set; }
    public string? PassportNumber { get; set; }
    public string? VisaNumber { get; set; }
}

public sealed class PatientSummary
{
    public string Uhid { get; set; } = "";
    public string? Title { get; set; }
    public string FirstName { get; set; } = "";
    public string? MiddleName { get; set; }
    public string? LastName { get; set; }
    public string Gender { get; set; } = "";
    public DateOnly? Dob { get; set; }
    public string? Mobile { get; set; }
    public string? City { get; set; }
    public bool IsVip { get; set; }
    public string? AbhaNumber { get; set; }
    public string? Nationality { get; set; }
    public bool IsInternational { get; set; }
    public DateTime RegisteredAt { get; set; }
    // Who pays by default: CASH, CORP, INS or GOV, the company or insurer, or the scheme.
    public string? PayerType { get; set; }
    public string? PayerName { get; set; }
    public string? SchemeCode { get; set; }
    public string? MemberId { get; set; }
    public bool IsDeceased { get; set; }
    /// <summary>UHIDs merged into this record (change 086).</summary>
    public string? Aliases { get; set; }
}

public sealed record SearchResult(int Total, IReadOnlyList<PatientSummary> Items, int Page = 1, int PageSize = 20);
public sealed record PayerFilter(string? Type, int? PayerId, string? Scheme);

public sealed class DuplicateQuery
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public DateOnly? Dob { get; set; }
    public string? Mobile { get; set; }
    public string? Gender { get; set; }
    public string? AbhaNumber { get; set; }
    public List<IdentifierDto> Identifiers { get; set; } = new();
    public string? PassportNumber { get; set; }
    public string? ExcludeUhid { get; set; }
}
