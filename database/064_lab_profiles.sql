/* =====================================================================
   Change 064: lab profiles (panels): a lab service made of other lab tests, e.g. "Liver function profile"
   = Bilirubin + SGOT + SGPT + ALP + Proteins. The profile is billed at its own price; the lab gets one
   request per test in it, each with its own parameters, results and verification.
   Run after 063. Safe to run again.
   ===================================================================== */
IF OBJECT_ID('lab.ProfileTest') IS NULL
    CREATE TABLE lab.ProfileTest (
        ProfileServiceId int NOT NULL CONSTRAINT FK_LabProfileTest_Profile REFERENCES bill.Service (ServiceId),
        TestServiceId    int NOT NULL CONSTRAINT FK_LabProfileTest_Test REFERENCES bill.Service (ServiceId),
        SortOrder        int NOT NULL,
        CONSTRAINT PK_LabProfileTest PRIMARY KEY (ProfileServiceId, TestServiceId),
        CONSTRAINT CK_LabProfileTest_Self CHECK (ProfileServiceId <> TestServiceId)
    );
GO
IF COL_LENGTH('lab.LabOrder', 'ProfileServiceId') IS NULL
    ALTER TABLE lab.LabOrder ADD ProfileServiceId int NULL CONSTRAINT FK_LabOrder_Profile REFERENCES bill.Service (ServiceId),
        ProfileName nvarchar(150) NULL;
GO
-- one bill line can now give several lab requests (one per test of a profile)
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_LabOrder_BillLine' AND object_id = OBJECT_ID('lab.LabOrder'))
   AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                    JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
                   WHERE i.name = 'UX_LabOrder_BillLine' AND c.name = 'ServiceId')
    DROP INDEX UX_LabOrder_BillLine ON lab.LabOrder;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_LabOrder_BillLine' AND object_id = OBJECT_ID('lab.LabOrder'))
    CREATE UNIQUE INDEX UX_LabOrder_BillLine ON lab.LabOrder (BillId, BillLineNo, ServiceId) WHERE BillId IS NOT NULL;
GO
PRINT 'Change 064 done: lab profiles.';
GO
