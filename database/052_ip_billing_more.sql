/* =====================================================================
   Change 052: IP billing follow-ups.

   - Discount approval for IP bills: bill.DiscountRequest gets AdmissionId. A request with an
     AdmissionId is for that admission's final bill; OP bills only use requests without one.
   - Room upgrade: bill.Bill.UpgradeAmount is the part of the bill the patient pays because the
     bed was above the ward class the payer covers (company, insurance or scheme bills).
   - OP bills made during the stay can be moved onto the IP account: the OP bill is cancelled,
     its lines become charges, money taken on it becomes a deposit. bill.Bill.MovedToAdmissionId
     records where it went.
   ===================================================================== */

IF COL_LENGTH('bill.DiscountRequest', 'AdmissionId') IS NULL
    ALTER TABLE bill.DiscountRequest ADD AdmissionId bigint NULL CONSTRAINT FK_DiscountRequest_Admission REFERENCES ipd.Admission (AdmissionId);
GO

IF COL_LENGTH('bill.Bill', 'UpgradeAmount') IS NULL
    ALTER TABLE bill.Bill ADD UpgradeAmount decimal(12,2) NOT NULL CONSTRAINT DF_Bill_UpgradeAmount DEFAULT (0);
GO

IF COL_LENGTH('bill.Bill', 'MovedToAdmissionId') IS NULL
    ALTER TABLE bill.Bill ADD MovedToAdmissionId bigint NULL CONSTRAINT FK_Bill_MovedToAdmission REFERENCES ipd.Admission (AdmissionId);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_DiscountRequest_Admission')
    CREATE INDEX IX_DiscountRequest_Admission ON bill.DiscountRequest (AdmissionId) WHERE AdmissionId IS NOT NULL;
GO

-- Charges moved from an OP bill keep the price billed: their own source, never re-priced.
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_BillIpCharge_Source' AND definition NOT LIKE '%OPBILL%')
    ALTER TABLE bill.IpCharge DROP CONSTRAINT CK_BillIpCharge_Source;
GO
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_BillIpCharge_Source')
    ALTER TABLE bill.IpCharge ADD CONSTRAINT CK_BillIpCharge_Source CHECK (Source IN ('BED', 'VISIT', 'ORDER', 'MANUAL', 'PACKAGE', 'OPBILL'));
GO
