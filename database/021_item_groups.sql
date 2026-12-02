/* =====================================================================
   Change 021: item groups in up to four levels (e.g. Pharmacy › Medicines › Antibiotics › Injectable antibiotics).
   Run once against the HMIS database after 020. Safe to run again.

   - scm.ItemGroup   the group tree (ParentId; Level 1 to 4)
   - scm.Item gains  ItemGroupId: every item belongs to one group, at any level
   - scm.fnItemGroupPath(id)  the full name of a group, e.g. Pharmacy › Medicines › Antibiotics
   Starting groups: Pharmacy, Laboratory and General stores, with a second level matching the item categories.
   Existing items are put in the second-level group named like their category.
   ===================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID('scm.ItemGroup') IS NULL
    CREATE TABLE scm.ItemGroup (
        GroupId    int IDENTITY(1,1) NOT NULL CONSTRAINT PK_ScmItemGroup PRIMARY KEY,
        ParentId   int            NULL CONSTRAINT FK_ScmItemGroup_Parent REFERENCES scm.ItemGroup (GroupId),
        GroupLevel tinyint        NOT NULL,
        Code       varchar(10)    NOT NULL CONSTRAINT UQ_ScmItemGroup_Code UNIQUE,   -- IG0001, made by the system
        Name       nvarchar(100)  NOT NULL,
        SortOrder  int            NOT NULL CONSTRAINT DF_ScmItemGroup_Sort DEFAULT (100),
        IsActive   bit            NOT NULL CONSTRAINT DF_ScmItemGroup_Active DEFAULT (1),
        CreatedAt  datetime2(3)   NOT NULL CONSTRAINT DF_ScmItemGroup_At DEFAULT (sysutcdatetime()),
        CreatedBy  varchar(50)    NOT NULL,
        UpdatedAt  datetime2(3)   NULL,
        UpdatedBy  varchar(50)    NULL,
        CONSTRAINT CK_ScmItemGroup_Level CHECK (GroupLevel BETWEEN 1 AND 4),
        CONSTRAINT CK_ScmItemGroup_Parent CHECK ((GroupLevel = 1 AND ParentId IS NULL) OR (GroupLevel > 1 AND ParentId IS NOT NULL))
    );
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ScmItemGroup_Name')
    CREATE UNIQUE INDEX UX_ScmItemGroup_Name ON scm.ItemGroup (ParentId, Name);   -- one NULL parent allowed per name: top-level names are unique too
GO
IF COL_LENGTH('scm.Item', 'ItemGroupId') IS NULL
    ALTER TABLE scm.Item ADD ItemGroupId int NULL CONSTRAINT FK_ScmItem_Group REFERENCES scm.ItemGroup (GroupId);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ScmItem_Group')
    CREATE INDEX IX_ScmItem_Group ON scm.Item (ItemGroupId);
GO

/* The full name of a group, e.g. Pharmacy › Medicines › Antibiotics */
CREATE OR ALTER FUNCTION scm.fnItemGroupPath (@GroupId int)
RETURNS nvarchar(500)
AS
BEGIN
    DECLARE @path nvarchar(500) = NULL, @id int = @GroupId, @name nvarchar(100), @parent int, @n int = 0;
    WHILE @id IS NOT NULL AND @n < 6
    BEGIN
        SELECT @name = Name, @parent = ParentId FROM scm.ItemGroup WHERE GroupId = @id;
        IF @@ROWCOUNT = 0 BREAK;
        SET @path = CASE WHEN @path IS NULL THEN @name ELSE CONCAT(@name, N' ', NCHAR(8250), N' ', @path) END;
        SET @id = @parent; SET @n += 1;
    END
    RETURN @path;
END;
GO

/* ---------------- starting groups (only when there are none) */
IF NOT EXISTS (SELECT 1 FROM scm.ItemGroup)
BEGIN
    DECLARE @top TABLE (Name nvarchar(100), Sort int);
    INSERT @top VALUES (N'Pharmacy', 10), (N'Laboratory', 20), (N'General stores', 30);
    DECLARE @sub TABLE (Parent nvarchar(100), Name nvarchar(100), Sort int);
    INSERT @sub VALUES
        (N'Pharmacy', N'Medicines', 10), (N'Pharmacy', N'IV fluids', 20), (N'Pharmacy', N'Surgical consumables', 30), (N'Pharmacy', N'Sutures', 40), (N'Pharmacy', N'Implants', 50),
        (N'Laboratory', N'Lab reagents', 10),
        (N'General stores', N'Housekeeping', 10), (N'General stores', N'Stationery and printing', 20), (N'General stores', N'Linen', 30), (N'General stores', N'General items', 40);

    DECLARE @n int = 0, @name nvarchar(100), @sort int, @pid int;
    DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT Name, Sort FROM @top ORDER BY Sort;
    OPEN c; FETCH NEXT FROM c INTO @name, @sort;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SET @n += 1;
        INSERT scm.ItemGroup (ParentId, GroupLevel, Code, Name, SortOrder, CreatedBy) VALUES (NULL, 1, CONCAT('IG', RIGHT(CONCAT('0000', @n), 4)), @name, @sort, 'change-021');
        FETCH NEXT FROM c INTO @name, @sort;
    END
    CLOSE c; DEALLOCATE c;

    DECLARE @parent nvarchar(100);
    DECLARE c2 CURSOR LOCAL FAST_FORWARD FOR SELECT Parent, Name, Sort FROM @sub ORDER BY Parent, Sort;
    OPEN c2; FETCH NEXT FROM c2 INTO @parent, @name, @sort;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SET @n += 1;
        SET @pid = (SELECT GroupId FROM scm.ItemGroup WHERE ParentId IS NULL AND Name = @parent);
        INSERT scm.ItemGroup (ParentId, GroupLevel, Code, Name, SortOrder, CreatedBy) VALUES (@pid, 2, CONCAT('IG', RIGHT(CONCAT('0000', @n), 4)), @name, @sort, 'change-021');
        FETCH NEXT FROM c2 INTO @parent, @name, @sort;
    END
    CLOSE c2; DEALLOCATE c2;
END;
GO

/* Existing items go to the second-level group with their category's name. */
UPDATE i SET ItemGroupId = g.GroupId
  FROM scm.Item i JOIN scm.ItemCategory k ON k.CategoryId = i.CategoryId JOIN scm.ItemGroup g ON g.GroupLevel = 2 AND g.Name = k.Name
 WHERE i.ItemGroupId IS NULL;

DECLARE @g int = (SELECT COUNT(*) FROM scm.ItemGroup), @left int = (SELECT COUNT(*) FROM scm.Item WHERE ItemGroupId IS NULL);
PRINT CONCAT('Change 021 (item groups) applied. Groups: ', @g, '. Items without a group: ', @left, '.');
GO
