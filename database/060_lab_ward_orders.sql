/* =====================================================================
   Change 060: lab tests ordered for in-patients reach the lab. Run after 059. Safe to run again.
   Until now a lab test became a lab request only through an OP bill. Tests ordered on the ward (nursing chart,
   order sheet) are charged to the patient's IP account, so the lab never saw them.
   - lab.LabOrder: BillId / BillLineNo may be empty; AdmissionId and NurOrderId (the ward order) are added.
   - The bill-line uniqueness now applies only to orders from a bill.
   - Lab tests already ordered on the ward and not yet done are sent to the lab now.
   ===================================================================== */
IF EXISTS (SELECT 1 FROM sys.objects WHERE name = 'UQ_LabOrder_BillLine' AND type = 'UQ')
    ALTER TABLE lab.LabOrder DROP CONSTRAINT UQ_LabOrder_BillLine;
GO
IF COLUMNPROPERTY(OBJECT_ID('lab.LabOrder'), 'BillId', 'AllowsNull') = 0
    ALTER TABLE lab.LabOrder ALTER COLUMN BillId bigint NULL;
GO
IF COLUMNPROPERTY(OBJECT_ID('lab.LabOrder'), 'BillLineNo', 'AllowsNull') = 0
    ALTER TABLE lab.LabOrder ALTER COLUMN BillLineNo smallint NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_LabOrder_BillLine')
    CREATE UNIQUE INDEX UX_LabOrder_BillLine ON lab.LabOrder (BillId, BillLineNo) WHERE BillId IS NOT NULL;
GO
IF COL_LENGTH('lab.LabOrder', 'AdmissionId') IS NULL
    ALTER TABLE lab.LabOrder ADD AdmissionId bigint NULL CONSTRAINT FK_LabOrder_Admission REFERENCES ipd.Admission (AdmissionId);
GO
IF COL_LENGTH('lab.LabOrder', 'NurOrderId') IS NULL
    ALTER TABLE lab.LabOrder ADD NurOrderId bigint NULL CONSTRAINT FK_LabOrder_NurOrder REFERENCES nur.[Order] (OrderId);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_LabOrder_NurOrder')
    CREATE INDEX IX_LabOrder_NurOrder ON lab.LabOrder (NurOrderId) WHERE NurOrderId IS NOT NULL;
GO
-- Ward lab orders already placed and not done: one lab request per unit ordered.
INSERT lab.LabOrder (FacilityId, PatientId, AdmissionId, NurOrderId, ServiceId, ServiceName, DoctorId, Priority, OrderedAt)
SELECT o.FacilityId, o.PatientId, o.AdmissionId, o.OrderId, o.ServiceId, o.ServiceName, o.DoctorId,
       CASE WHEN o.Priority = 'ROUTINE' THEN 'ROUTINE' ELSE 'URGENT' END, o.OrderedAt
  FROM nur.[Order] o
  CROSS APPLY (SELECT TOP (o.Qty) 1 AS n FROM sys.all_objects) x
 WHERE o.GroupCode = 'LAB' AND o.Status = 'ORDERED'
   AND NOT EXISTS (SELECT 1 FROM lab.LabOrder lo WHERE lo.NurOrderId = o.OrderId);
GO
PRINT 'Change 060 done: ward lab orders reach the lab.';
GO
