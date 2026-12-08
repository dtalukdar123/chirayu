/* =====================================================================
   Change 053: menu access by role, screen by screen.

   Roles and permissions now lists every module and screen of the menu
   (built and planned). A tick decides whether the role sees the screen.
   - sec.RoleScreen:      the screens ticked for a role. ScreenKey = module id + '/' + screen name (frontend/assets/modules.js).
   - sec.Role.ScreensSet: 1 once the role's screens are saved on that page. A role still at 0 keeps the
                          old rule (a screen shows when the role has a permission it needs), so nothing
                          changes for anyone until an administrator saves the role.
   Planned screens can be ticked ahead; they show only once they are built.
   ===================================================================== */

IF OBJECT_ID('sec.RoleScreen') IS NULL
CREATE TABLE sec.RoleScreen (
    RoleId    int           NOT NULL CONSTRAINT FK_RoleScreen_Role REFERENCES sec.Role (RoleId) ON DELETE CASCADE,
    ScreenKey nvarchar(200) NOT NULL,
    CONSTRAINT PK_RoleScreen PRIMARY KEY (RoleId, ScreenKey)
);
GO

IF COL_LENGTH('sec.Role', 'ScreensSet') IS NULL
    ALTER TABLE sec.Role ADD ScreensSet bit NOT NULL CONSTRAINT DF_Role_ScreensSet DEFAULT (0);
GO
