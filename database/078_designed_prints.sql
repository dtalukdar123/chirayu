/* =====================================================================
   078: Designed prints — a report layout (change 077) can print what a screen's print button prints:
   the patient card, the patient sticker, the OP bill, the admission slip, the wristband, the deposit receipt,
   the prescription, the lab report and the radiology report.
   - PrintDoc: the print button's document (PATIENT_CARD, PATIENT_STICKER, OP_BILL, …); the layout's data is that document.
   - PrintUse: DEFAULT = printed instead of the standard print; CHOICE = offered when printing; NULL = not on the button yet.
     One DEFAULT for each document: making another the default turns the old one into a choice.
   ===================================================================== */
IF COL_LENGTH('fx.ReportLayout', 'PrintDoc') IS NULL
    ALTER TABLE fx.ReportLayout ADD PrintDoc varchar(30) NULL;
GO
IF COL_LENGTH('fx.ReportLayout', 'PrintUse') IS NULL
    ALTER TABLE fx.ReportLayout ADD PrintUse varchar(10) NULL CONSTRAINT CK_FxReportLayout_PrintUse CHECK (PrintUse IN ('DEFAULT', 'CHOICE'));
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_FxReportLayout_PrintDoc')
    CREATE INDEX IX_FxReportLayout_PrintDoc ON fx.ReportLayout (PrintDoc) WHERE PrintDoc IS NOT NULL;
GO
