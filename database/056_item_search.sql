/* =====================================================================
   Change 056: fast item search on a big item master (lakhs of items). Run after 055. Safe to run again.
   - scm.Item.SearchKey: name and generic in upper case with a binary collation, with its own index,
     so "contains" searches read a narrow index quickly instead of the whole item table.
   - Indexes on the manufacturer, category and item group of an item (lists with item counts, group filters).
   ===================================================================== */
IF COL_LENGTH('scm.Item', 'SearchKey') IS NULL
    ALTER TABLE scm.Item ADD SearchKey AS CAST(UPPER(Name + N' ' + ISNULL(GenericName, N'')) AS nvarchar(460)) COLLATE Latin1_General_100_BIN2 PERSISTED;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ScmItem_SearchKey')
    CREATE INDEX IX_ScmItem_SearchKey ON scm.Item (SearchKey);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ScmItem_Manufacturer')
    CREATE INDEX IX_ScmItem_Manufacturer ON scm.Item (ManufacturerId) WHERE ManufacturerId IS NOT NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ScmItem_Category')
    CREATE INDEX IX_ScmItem_Category ON scm.Item (CategoryId);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ScmItem_Group')
    CREATE INDEX IX_ScmItem_Group ON scm.Item (ItemGroupId);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ScmManufacturer_Name' AND object_id = OBJECT_ID('scm.Manufacturer'))
   AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic JOIN sys.columns col ON col.object_id = ic.object_id AND col.column_id = ic.column_id
                    WHERE ic.object_id = OBJECT_ID('scm.Manufacturer') AND ic.key_ordinal = 1 AND col.name = 'Name')
    CREATE INDEX IX_ScmManufacturer_Name ON scm.Manufacturer (Name);
GO
PRINT 'Change 056 done: fast item search.';
GO
