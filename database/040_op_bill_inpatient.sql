/* 040 · OP bill for a patient who is admitted (in-patient).
   Until IP Billing exists such a bill is allowed, but the biller is warned and must give a reason.
   The bill keeps the admission and the reason, so these bills can be moved to the IP bill later and reported. */
SET NOCOUNT ON;
IF COL_LENGTH('bill.Bill', 'AdmissionId') IS NULL
    ALTER TABLE bill.Bill ADD AdmissionId bigint NULL CONSTRAINT FK_BillBill_Admission REFERENCES ipd.Admission (AdmissionId);
IF COL_LENGTH('bill.Bill', 'InpatientReason') IS NULL
    ALTER TABLE bill.Bill ADD InpatientReason nvarchar(200) NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BillBill_Admission')
    CREATE INDEX IX_BillBill_Admission ON bill.Bill (AdmissionId) WHERE AdmissionId IS NOT NULL;
GO
PRINT '040: OP bills of admitted patients carry the admission and a reason';
