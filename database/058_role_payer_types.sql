/* =====================================================================
   Change 058: which payer types ("Who pays") each role may choose at patient registration. Run after 057. Safe to run again.
   A role with no rows here may choose every payer type (as before). A login may choose a type if any of its active
   roles allows it; a login with a role that allows all, or the Administrator role, may choose every type.
   A patient who already has a type keeps it when edited by someone not allowed to choose it.
   ===================================================================== */
IF OBJECT_ID('sec.RolePayerType') IS NULL
    CREATE TABLE sec.RolePayerType (
        RoleId        int         NOT NULL CONSTRAINT FK_RolePayerType_Role REFERENCES sec.Role (RoleId) ON DELETE CASCADE,
        PayerTypeCode varchar(10) NOT NULL,
        CONSTRAINT PK_RolePayerType PRIMARY KEY (RoleId, PayerTypeCode)
    );
GO
PRINT 'Change 058 done: payer types by role.';
GO
