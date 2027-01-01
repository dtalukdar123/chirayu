/* =====================================================================
   Change 117: Number series. How each document number is made, per unit (Masters and Access › Number series):
     fx.NumberSeries   prefix, period part (NONE, FY, YEAR, MONTH, DATE), separator, digits, reset (NEVER, FY, YEAR, MONTH, DAY)
                       for a document kind (BILL, RECEIPT, VISIT, UHID ...). No row = the format the HMIS always used.
     fx.SeriesCounter  the running number per unit, kind and period (the period the series starts again in).
   The UHID prefix itself stays on core.Facility.UhidPrefix. Safe to run again.
   ===================================================================== */
SET NOCOUNT ON;
GO
IF OBJECT_ID('fx.NumberSeries') IS NULL
    CREATE TABLE fx.NumberSeries (
        FacilityId  int          NOT NULL CONSTRAINT FK_FxNumberSeries_Facility REFERENCES core.Facility (FacilityId),
        DocKey      varchar(20)  NOT NULL,
        Prefix      varchar(12)  NOT NULL CONSTRAINT DF_FxNumberSeries_Prefix DEFAULT (''),
        PeriodPart  varchar(6)   NOT NULL CONSTRAINT CK_FxNumberSeries_Period CHECK (PeriodPart IN ('NONE', 'FY', 'YEAR', 'MONTH', 'DATE')),
        Separator   varchar(1)   NOT NULL CONSTRAINT DF_FxNumberSeries_Sep DEFAULT (''),
        Digits      tinyint      NOT NULL CONSTRAINT CK_FxNumberSeries_Digits CHECK (Digits BETWEEN 3 AND 10),
        ResetEvery  varchar(6)   NOT NULL CONSTRAINT CK_FxNumberSeries_Reset CHECK (ResetEvery IN ('NEVER', 'FY', 'YEAR', 'MONTH', 'DAY')),
        UpdatedAt   datetime2(3) NOT NULL CONSTRAINT DF_FxNumberSeries_At DEFAULT (sysutcdatetime()),
        UpdatedBy   varchar(50)  NOT NULL,
        CONSTRAINT PK_FxNumberSeries PRIMARY KEY (FacilityId, DocKey)
    );
GO
IF OBJECT_ID('fx.SeriesCounter') IS NULL
    CREATE TABLE fx.SeriesCounter (
        FacilityId  int          NOT NULL,
        DocKey      varchar(20)  NOT NULL,
        PeriodKey   varchar(10)  NOT NULL,     -- '-' never, 26-27, 2027, 2027-01, 2027-01-01
        LastNumber  int          NOT NULL,
        CONSTRAINT PK_FxSeriesCounter PRIMARY KEY (FacilityId, DocKey, PeriodKey)
    );
GO
PRINT 'Change 117 done: number series.';
GO
