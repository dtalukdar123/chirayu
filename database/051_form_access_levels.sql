/* =====================================================================
   Change 051: forms get separate View and Modify role lists.

   Forms already have EntryRoles (who may add records, the Create level).
   - ViewRoles:   who may open and read the form's records. NULL = same as EntryRoles.
   - ModifyRoles: who may change or cancel records.       NULL = same as EntryRoles.
   Reports, dashboards and data lists keep their single Roles list (the View level).
   An empty list means every signed-in user, as before.
   ===================================================================== */

IF COL_LENGTH('fx.Form', 'ViewRoles') IS NULL
    ALTER TABLE fx.Form ADD ViewRoles varchar(400) NULL;
GO

IF COL_LENGTH('fx.Form', 'ModifyRoles') IS NULL
    ALTER TABLE fx.Form ADD ModifyRoles varchar(400) NULL;
GO
