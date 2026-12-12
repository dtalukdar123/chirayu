/* =====================================================================
   Change 055: item master import from Excel. Run after 054. Safe to run again.
   - An index on scm.Item.ManualCode (the old code): a sheet row with an old code updates the item that has it,
     so importing the same sheet again changes items instead of adding them twice.
   ===================================================================== */
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ScmItem_ManualCode')
    CREATE INDEX IX_ScmItem_ManualCode ON scm.Item (ManualCode) WHERE ManualCode IS NOT NULL;
GO
PRINT 'Change 055 done: item import.';
GO
