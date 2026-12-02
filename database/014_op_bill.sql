/* =====================================================================
   Change 014: OP bill details.
   Run once against the HMIS database after 013. Safe to run again.

   - List DISC_REASON (reasons for a discount, picked at billing)
   - bill.Bill gains: referral (self / our doctor / outside doctor), employee number, claim or
     authorisation number and policy number for credit bills, and the discount reason code
   - bill.BillLine gains a remark per line (the doctor per line already exists: DoctorId)
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

MERGE core.LookupType AS t
USING (VALUES ('DISC_REASON', N'Discount reasons')) AS s (TypeCode, Name)
ON t.TypeCode = s.TypeCode
WHEN NOT MATCHED THEN INSERT (TypeCode, Name, IsSystem) VALUES (s.TypeCode, s.Name, 1);

MERGE core.LookupValue AS t
USING (VALUES
    ('DISC_REASON', 'STAFF',     N'Staff / staff relative', 10),
    ('DISC_REASON', 'SENIOR',    N'Senior citizen', 20),
    ('DISC_REASON', 'POOR',      N'Poor patient / BPL', 30),
    ('DISC_REASON', 'DOCTOR',    N'Doctor''s request', 40),
    ('DISC_REASON', 'MGMT',      N'Management approval', 50),
    ('DISC_REASON', 'COMPLAINT', N'Complaint / service recovery', 60),
    ('DISC_REASON', 'CAMP',      N'Camp / outreach', 70),
    ('DISC_REASON', 'OTHER',     N'Other (write in remarks)', 90)
) AS s (TypeCode, Code, Name, SortOrder)
ON t.TypeCode = s.TypeCode AND t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (TypeCode, Code, Name, SortOrder, IsActive, CreatedBy) VALUES (s.TypeCode, s.Code, s.Name, s.SortOrder, 1, 'setup');
GO

IF COL_LENGTH('bill.Bill', 'ReferralType') IS NULL
    ALTER TABLE bill.Bill ADD ReferralType varchar(10) NULL;         -- SELF, INSIDE (our doctor), OUTSIDE
IF COL_LENGTH('bill.Bill', 'ReferringDoctorId') IS NULL
    ALTER TABLE bill.Bill ADD ReferringDoctorId int NULL CONSTRAINT FK_Bill_RefDoctor REFERENCES opd.Doctor (DoctorId);
IF COL_LENGTH('bill.Bill', 'ReferredBy') IS NULL
    ALTER TABLE bill.Bill ADD ReferredBy nvarchar(100) NULL;         -- outside doctor or clinic
IF COL_LENGTH('bill.Bill', 'EmployeeNo') IS NULL
    ALTER TABLE bill.Bill ADD EmployeeNo varchar(30) NULL;
IF COL_LENGTH('bill.Bill', 'ClaimNo') IS NULL
    ALTER TABLE bill.Bill ADD ClaimNo varchar(50) NULL;              -- claim / authorisation / referral letter number
IF COL_LENGTH('bill.Bill', 'PolicyNo') IS NULL
    ALTER TABLE bill.Bill ADD PolicyNo varchar(50) NULL;
IF COL_LENGTH('bill.Bill', 'DiscountReasonCode') IS NULL
    ALTER TABLE bill.Bill ADD DiscountReasonCode varchar(20) NULL;
IF COL_LENGTH('bill.BillLine', 'Remarks') IS NULL
    ALTER TABLE bill.BillLine ADD Remarks nvarchar(200) NULL;
GO

IF OBJECT_ID('bill.CK_Bill_Referral') IS NULL
    ALTER TABLE bill.Bill ADD CONSTRAINT CK_Bill_Referral CHECK (ReferralType IS NULL OR ReferralType IN ('SELF', 'INSIDE', 'OUTSIDE'));
GO

PRINT 'Change 014 (OP bill details) applied.';
