/* =====================================================================
   Change 063: the asset name is made by the system from its category and a running number,
   e.g. "Patient monitor 004" (numbered per category in each unit). What the equipment is
   (e.g. Multipara patient monitor) moves to Asset type, chosen from the list of change 062.
   Parts keep their own names (Monitor, Keyboard …). Run after 062. Safe to run again.
   ===================================================================== */
IF COL_LENGTH('ast.Asset', 'TypeName') IS NULL
    ALTER TABLE ast.Asset ADD TypeName nvarchar(150) NULL;
GO
IF OBJECT_ID('ast.CategoryCounter') IS NULL
    CREATE TABLE ast.CategoryCounter (
        FacilityId int NOT NULL CONSTRAINT FK_AstCatCounter_Facility REFERENCES core.Facility (FacilityId),
        CategoryId int NOT NULL CONSTRAINT FK_AstCatCounter_Category REFERENCES ast.Category (CategoryId),
        LastNo     int NOT NULL,
        CONSTRAINT PK_AstCategoryCounter PRIMARY KEY (FacilityId, CategoryId)
    );
GO
-- Existing main assets: their name becomes the type, and they are numbered in the order they were registered.
IF NOT EXISTS (SELECT 1 FROM ast.CategoryCounter)
BEGIN
    ;WITH x AS (
        SELECT a.AssetId, a.Name, k.Name AS Cat,
               ROW_NUMBER() OVER (PARTITION BY a.FacilityId, a.CategoryId ORDER BY a.AssetId) AS n
          FROM ast.Asset a JOIN ast.Category k ON k.CategoryId = a.CategoryId
         WHERE a.ParentAssetId IS NULL)
    UPDATE a SET TypeName = ISNULL(a.TypeName, x.Name), Name = x.Cat + N' ' + RIGHT(N'000' + CAST(x.n AS nvarchar(10)), CASE WHEN x.n > 999 THEN 10 ELSE 3 END)
      FROM ast.Asset a JOIN x ON x.AssetId = a.AssetId;

    INSERT ast.CategoryCounter (FacilityId, CategoryId, LastNo)
    SELECT FacilityId, CategoryId, COUNT(*) FROM ast.Asset WHERE ParentAssetId IS NULL GROUP BY FacilityId, CategoryId;
END
GO
PRINT 'Change 063 done: asset names from category and number.';
GO
