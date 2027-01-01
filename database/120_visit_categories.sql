/* =====================================================================
   Change 120: visit categories. An out-patient visit is OPD, ER (emergency) or DAYCARE:
     opd.Visit.VisitCategory   chosen at the desk; each has its own number series (VISIT, ERVISIT, DCVISIT) and fee.
     opd.Doctor.EmergencyFee, DaycareFee   (blank = the doctor's new-visit fee).
   One visit per patient, doctor, day and category. Emergency visits made by the emergency desk (change 041) are ER.
   Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
GO
IF COL_LENGTH('opd.Visit', 'VisitCategory') IS NULL
    ALTER TABLE opd.Visit ADD VisitCategory varchar(8) NOT NULL CONSTRAINT DF_Visit_Category DEFAULT ('OPD')
        CONSTRAINT CK_Visit_Category CHECK (VisitCategory IN ('OPD', 'ER', 'DAYCARE'));
GO
UPDATE opd.Visit SET VisitCategory = 'ER' WHERE VisitType = 'EMERGENCY' AND VisitCategory <> 'ER';
GO
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_Visit_PatientDoctorDay' AND object_id = OBJECT_ID('opd.Visit'))
   AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                    JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
                   WHERE i.name = 'UX_Visit_PatientDoctorDay' AND c.name = 'VisitCategory')
    DROP INDEX UX_Visit_PatientDoctorDay ON opd.Visit;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_Visit_PatientDoctorDay' AND object_id = OBJECT_ID('opd.Visit'))
    CREATE UNIQUE INDEX UX_Visit_PatientDoctorDay ON opd.Visit (PatientId, DoctorId, VisitDate, VisitCategory) WHERE Status <> 'CANCELLED';
GO
IF COL_LENGTH('opd.Doctor', 'EmergencyFee') IS NULL
    ALTER TABLE opd.Doctor ADD EmergencyFee decimal(10,2) NULL, DaycareFee decimal(10,2) NULL;
GO
PRINT 'Change 120 done: visit categories (OPD, emergency, day care).';
GO
