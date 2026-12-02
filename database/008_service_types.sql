/* =====================================================================
   Change 008: service types under service groups.
   Run once against the HMIS database after 007. Safe to run again.

   A service group (Lists and codes › Service groups) can have types:
   Radiology › X-ray, Ultrasound, CT scan, MRI ...
   Laboratory › Biochemistry, Haematology, Microbiology ...
   - bill.ServiceType          the types, each under one group
   - bill.Service.ServiceTypeId  the type of a service (optional)
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID('bill.ServiceType') IS NULL
BEGIN
    CREATE TABLE bill.ServiceType (
        ServiceTypeId  int IDENTITY(1,1) NOT NULL CONSTRAINT PK_ServiceType PRIMARY KEY,
        GroupCode      varchar(20)    NOT NULL,
        Code           varchar(20)    NOT NULL CONSTRAINT UQ_ServiceType_Code UNIQUE,
        Name           nvarchar(100)  NOT NULL,
        SortOrder      int            NOT NULL CONSTRAINT DF_ServiceType_Sort DEFAULT (0),
        IsActive       bit            NOT NULL CONSTRAINT DF_ServiceType_Active DEFAULT (1),
        CreatedAt      datetime2(3)   NOT NULL CONSTRAINT DF_ServiceType_CreatedAt DEFAULT (sysutcdatetime()),
        CreatedBy      varchar(50)    NOT NULL,
        UpdatedAt      datetime2(3)   NULL,
        UpdatedBy      varchar(50)    NULL,
        CONSTRAINT UQ_ServiceType_Name UNIQUE (GroupCode, Name)
    );
END
GO

IF COL_LENGTH('bill.Service', 'ServiceTypeId') IS NULL
    ALTER TABLE bill.Service ADD ServiceTypeId int NULL CONSTRAINT FK_Service_ServiceType REFERENCES bill.ServiceType (ServiceTypeId);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Service_Type')
    CREATE INDEX IX_Service_Type ON bill.Service (ServiceTypeId);
GO

/* Starting types. Codes are the group code + a number (RAD01, RAD02 ...). Add more on the Service groups and types screen. */
MERGE bill.ServiceType AS t
USING (VALUES
    ('LAB', 'LAB01', N'Biochemistry', 10), ('LAB', 'LAB02', N'Haematology', 20), ('LAB', 'LAB03', N'Clinical pathology', 30),
    ('LAB', 'LAB04', N'Microbiology', 40), ('LAB', 'LAB05', N'Serology and immunology', 50), ('LAB', 'LAB06', N'Histopathology', 60),
    ('LAB', 'LAB07', N'Cytology', 70), ('LAB', 'LAB08', N'Molecular diagnostics', 80),
    ('RAD', 'RAD01', N'X-ray', 10), ('RAD', 'RAD02', N'Ultrasound', 20), ('RAD', 'RAD03', N'CT scan', 30), ('RAD', 'RAD04', N'MRI', 40),
    ('RAD', 'RAD05', N'Doppler', 50), ('RAD', 'RAD06', N'Mammography', 60), ('RAD', 'RAD07', N'Fluoroscopy', 70),
    ('RAD', 'RAD08', N'DEXA (bone density)', 80), ('RAD', 'RAD09', N'Interventional radiology', 90),
    ('CARD', 'CARD01', N'ECG', 10), ('CARD', 'CARD02', N'Echocardiography', 20), ('CARD', 'CARD03', N'TMT (stress test)', 30),
    ('CARD', 'CARD04', N'Holter monitoring', 40), ('CARD', 'CARD05', N'Ambulatory BP monitoring', 50),
    ('PROC', 'PROC01', N'Minor procedures', 10), ('PROC', 'PROC02', N'Endoscopy', 20), ('PROC', 'PROC03', N'Bronchoscopy', 30), ('PROC', 'PROC04', N'Day-care procedures', 40),
    ('PHYSIO', 'PHYSIO01', N'Electrotherapy', 10), ('PHYSIO', 'PHYSIO02', N'Exercise therapy', 20),
    ('DENTAL', 'DENTAL01', N'Restorative', 10), ('DENTAL', 'DENTAL02', N'Endodontics', 20), ('DENTAL', 'DENTAL03', N'Prosthodontics', 30),
    ('DENTAL', 'DENTAL04', N'Oral surgery', 40), ('DENTAL', 'DENTAL05', N'Orthodontics', 50),
    ('PKG', 'PKG01', N'Executive health check-up', 10), ('PKG', 'PKG02', N'Pre-employment check-up', 20), ('PKG', 'PKG03', N'Pre-operative check-up', 30)
) AS s (GroupCode, Code, Name, SortOrder)
ON t.Code = s.Code
WHEN NOT MATCHED THEN INSERT (GroupCode, Code, Name, SortOrder, CreatedBy) VALUES (s.GroupCode, s.Code, s.Name, s.SortOrder, 'change-008');
GO

PRINT 'Change 008 applied.';
