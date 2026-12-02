/* 042 · Emergency case sheet, and shifting an emergency patient straight to the operation theatre.
   - er.CaseSheet   the emergency doctor's case sheet: history, mechanism of injury, primary survey (airway, breathing, circulation,
                    disability, exposure), secondary survey, treatment and procedures done in the emergency, plan (JSON).
                    The complaint, history, examination, diagnosis, orders and home medicines are also kept in the doctor's note of the
                    emergency visit (emr.Encounter), so orders are billed and lab tests run as for any visit.
   - er.Visit       a new disposition OT (shifted to the operation theatre for emergency surgery), with the operation and the surgeon. */
SET NOCOUNT ON;
IF OBJECT_ID('er.CaseSheet') IS NULL
    CREATE TABLE er.CaseSheet (
        ErVisitId   bigint         NOT NULL CONSTRAINT PK_ErCaseSheet PRIMARY KEY CONSTRAINT FK_ErCaseSheet_Visit REFERENCES er.Visit (ErVisitId),
        Data        nvarchar(max)  NOT NULL,
        RowVer      rowversion     NOT NULL,
        CreatedAt   datetime2(3)   NOT NULL CONSTRAINT DF_ErCaseSheet_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy   varchar(50)    NOT NULL,
        UpdatedAt   datetime2(3)   NULL,
        UpdatedBy   varchar(50)    NULL,
        CONSTRAINT CK_ErCaseSheet_Json CHECK (ISJSON(Data) = 1)
    );
GO
IF COL_LENGTH('er.Visit', 'OtProcedure') IS NULL
    ALTER TABLE er.Visit ADD OtProcedure nvarchar(300) NULL, OtSurgeonId int NULL CONSTRAINT FK_ErVisit_OtSurgeon REFERENCES opd.Doctor (DoctorId);
GO
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_ErVisit_Disposition' AND definition NOT LIKE '%''OT''%')
BEGIN
    ALTER TABLE er.Visit DROP CONSTRAINT CK_ErVisit_Disposition;
    ALTER TABLE er.Visit ADD CONSTRAINT CK_ErVisit_Disposition CHECK (Disposition IS NULL OR Disposition IN ('ADMIT', 'OT', 'DISCHARGE', 'REFER', 'LAMA', 'ABSCONDED', 'DEATH', 'BROUGHT_DEAD'));
END
GO
PRINT 'Change 042 (emergency case sheet, shift to OT) applied.';
GO
