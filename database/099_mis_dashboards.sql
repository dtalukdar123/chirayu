/* Change 099: Reports › Census and Revenue dashboards.
   - rpt.census: bed census, admissions, transfers, discharges, OPD and emergency numbers.
     Given to the Administrator and to every role that can admit patients (ipd.admit).
   - rpt.revenue: bills, billed amounts by group / department / doctor / payer, money received and refunded, by cashier.
     Given to the Administrator only; give it to finance roles in Roles and permissions. */

MERGE sec.Permission AS t
USING (VALUES
    ('rpt.census',  'REPORTS', N'See the census dashboard (beds, admissions, discharges, OPD and emergency numbers)', 10),
    ('rpt.revenue', 'REPORTS', N'See the revenue dashboard (billing, collections, refunds, by cashier)',             20)
) AS s (PermissionCode, ModuleCode, Name, SortOrder)
ON t.PermissionCode = s.PermissionCode
WHEN NOT MATCHED THEN INSERT (PermissionCode, ModuleCode, Name, SortOrder) VALUES (s.PermissionCode, s.ModuleCode, s.Name, s.SortOrder);
GO
INSERT sec.RolePermission (RoleId, PermissionCode)
SELECT r.RoleId, p.PermissionCode FROM sec.Role r JOIN sec.Permission p ON
       (r.Code = 'ADMIN' AND p.PermissionCode IN ('rpt.census', 'rpt.revenue'))
    OR (p.PermissionCode = 'rpt.census' AND EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = 'ipd.admit'))
 WHERE NOT EXISTS (SELECT 1 FROM sec.RolePermission x WHERE x.RoleId = r.RoleId AND x.PermissionCode = p.PermissionCode);
GO

PRINT 'Change 099 done: census and revenue dashboards.';
