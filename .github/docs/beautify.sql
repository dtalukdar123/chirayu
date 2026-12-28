/* Docs only: test names made to read like a real hospital for the screenshots. */
SET NOCOUNT ON;
DECLARE @sql nvarchar(max) = N'';
SELECT @sql += N'BEGIN TRY UPDATE ' + QUOTENAME(s.name) + N'.' + QUOTENAME(t.name) + N' SET ' + QUOTENAME(c.name) + N' = LTRIM(RTRIM(REPLACE(REPLACE(REPLACE(' + QUOTENAME(c.name) + N', N'' (CI)'', N''''), N'' (test)'', N''''), N''(CI)'', N''''))) WHERE ' + QUOTENAME(c.name) + N' LIKE N''%(CI)%'' OR ' + QUOTENAME(c.name) + N' LIKE N''%(test)%''; END TRY BEGIN CATCH END CATCH;' + CHAR(10)
  FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id JOIN sys.schemas s ON s.schema_id = t.schema_id JOIN sys.types ty ON ty.user_type_id = c.user_type_id
 WHERE ty.name IN ('nvarchar', 'varchar') AND (c.max_length = -1 OR c.max_length >= 20) AND s.name NOT IN ('sys') AND c.is_computed = 0;
EXEC sp_executesql @sql;

DECLARE @sur TABLE (i int, n nvarchar(40));
INSERT @sur VALUES (0,N'Sharma'),(1,N'Verma'),(2,N'Gupta'),(3,N'Agarwal'),(4,N'Meena'),(5,N'Choudhary'),(6,N'Rathore'),(7,N'Shekhawat'),(8,N'Jain'),(9,N'Saini'),
                   (10,N'Mathur'),(11,N'Joshi'),(12,N'Bhati'),(13,N'Kumawat'),(14,N'Yadav'),(15,N'Khan'),(16,N'Singh'),(17,N'Purohit'),(18,N'Soni'),(19,N'Vyas');
BEGIN TRY UPDATE e SET LastName = s.n FROM hr.Employee e JOIN @sur s ON s.i = e.EmployeeId % 20 WHERE e.LastName IN (N'Ci', N'CI', N'Test'); END TRY BEGIN CATCH END CATCH;
BEGIN TRY EXEC (N'UPDATE c SET LastName = s.n FROM hr.Candidate c JOIN (SELECT i, n FROM (VALUES (0,N''Sharma''),(1,N''Verma''),(2,N''Gupta''),(3,N''Agarwal''),(4,N''Meena''),(5,N''Joshi''),(6,N''Rathore''),(7,N''Jain'')) v(i, n)) s ON s.i = c.CandidateId % 8 WHERE c.LastName IN (N''Ci'', N''CI'', N''Test'')'); END TRY BEGIN CATCH END CATCH;

UPDATE core.Department SET Name = N'General Medicine' WHERE Code = 'CI-MED';
UPDATE core.Department SET Name = N'Critical Care' WHERE Code = 'CI-ICU';
UPDATE ipd.Ward SET Name = N'Medical Ward 1' WHERE Code = 'CIW';
UPDATE ipd.Building SET Name = N'Main block' WHERE Code = 'BLDCI';
UPDATE ipd.NursingStation SET Name = N'Medical Ward 1 station' WHERE Code = 'NSCI';
UPDATE ipd.BedType SET Name = N'General bed' WHERE Code = 'BTCI';
UPDATE opd.Doctor SET FullName = N'Dr Asha Verma' WHERE Code = 'CI-DOC' AND FullName NOT LIKE N'Dr %';

/* user names: the linked employee's name, else a staff name */
UPDATE u SET DisplayName = LEFT(CONCAT_WS(' ', e.FirstName, e.LastName), 100) FROM sec.AppUser u JOIN hr.Employee e ON e.EmployeeId = u.EmployeeId WHERE u.Username <> 'admin';
DECLARE @fn TABLE (i int, n nvarchar(60));
INSERT @fn VALUES (0,N'Neha Sharma'),(1,N'Rohit Meena'),(2,N'Pooja Jain'),(3,N'Vikas Saini'),(4,N'Kavita Rathore'),(5,N'Sunil Gupta'),(6,N'Anjali Joshi'),(7,N'Manoj Yadav'),
                  (8,N'Priya Agarwal'),(9,N'Deepak Soni'),(10,N'Ritu Mathur'),(11,N'Arvind Choudhary');
UPDATE u SET DisplayName = f.n FROM sec.AppUser u JOIN @fn f ON f.i = u.UserId % 12 WHERE u.Username <> 'admin' AND u.EmployeeId IS NULL;
UPDATE sec.AppUser SET DisplayName = N'Administrator' WHERE Username = 'admin';
PRINT 'beautified';
