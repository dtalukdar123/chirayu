/* =====================================================================
   Change 025: company and scheme prices by ward class (bed charges and any other service).
   Run once against the HMIS database after 024. Safe to run again.

   - bill.TariffItemRate: for a service listed in a tariff, a price for each ward class
     (e.g. a company pays Rs 1,200 for a general-ward bed, Rs 3,000 for a private room, Rs 6,500 for ICU).
     A class left blank uses the tariff's flat price for the service.

   Price of a service for an in-patient (bed type gives the ward class):
     1. the tariff's price for that ward class           (bill.TariffItemRate)
     2. the tariff's flat price for the service          (bill.TariffItem)
     3. the hospital price for that ward class, less the tariff's % off   (bill.ServiceRate)
     4. the hospital price, less the tariff's % off      (bill.Service)
   Out-patients have no ward class: steps 2 and 4, as before.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID('bill.TariffItemRate') IS NULL
    CREATE TABLE bill.TariffItemRate (
        TariffId       int            NOT NULL,
        ServiceId      int            NOT NULL,
        WardClassCode  varchar(20)    NOT NULL,                 -- WARD_CLASS
        Price          decimal(12,2)  NOT NULL CONSTRAINT CK_TariffItemRate_Price CHECK (Price >= 0),
        CONSTRAINT PK_TariffItemRate PRIMARY KEY (TariffId, ServiceId, WardClassCode),
        CONSTRAINT FK_TariffItemRate_Item FOREIGN KEY (TariffId, ServiceId) REFERENCES bill.TariffItem (TariffId, ServiceId) ON DELETE CASCADE
    );
GO

PRINT 'Change 025 done: tariff prices by ward class.';
GO
