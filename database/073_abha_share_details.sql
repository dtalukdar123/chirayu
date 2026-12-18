/* =====================================================================
   Change 073: Scan and Share with the full profile and the patient's own details.
   - abdm.ProfileShare keeps the whole ABHA profile: first, middle and last name, e-mail, locality.
   - Each share gets a private link (DetailsKey). The patient opens it on their phone (by SMS / WhatsApp, or by
     scanning the QR shown at the counter) and fills in what ABHA does not carry: father's / mother's / spouse's name,
     marital status, blood group, full address, emergency contact, language, occupation, allergies, long-term
     illnesses, regular medicines, reason for the visit and department, who pays (insurance, company, scheme).
     The registration form is filled from it; allergies and illnesses go to the patient's clinical summary.
   - Message templates ABHA_DETAILS_SMS and ABHA_DETAILS_WA (Masters › Messaging) carry the link.
   Run after 072. Safe to run again.
   ===================================================================== */
IF COL_LENGTH('abdm.ProfileShare', 'FirstName') IS NULL
    ALTER TABLE abdm.ProfileShare ADD
        FirstName      nvarchar(60)   NULL,
        MiddleName     nvarchar(60)   NULL,
        LastName       nvarchar(60)   NULL,
        Email          varchar(120)   NULL,
        Locality       nvarchar(100)  NULL,
        DetailsKey     varchar(40)    NULL,      -- the private link's key
        Details        nvarchar(max)  NULL,      -- what the patient filled in (JSON)
        DetailsAt      datetime2(3)   NULL,
        DetailsSentAt  datetime2(3)   NULL;      -- the link last sent by SMS / WhatsApp
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_AbdmProfileShare_Key')
    CREATE UNIQUE INDEX UX_AbdmProfileShare_Key ON abdm.ProfileShare (DetailsKey) WHERE DetailsKey IS NOT NULL;
GO

IF NOT EXISTS (SELECT 1 FROM fx.MessageTemplate WHERE Code = 'ABHA_DETAILS_SMS')
    INSERT fx.MessageTemplate (Code, Name, Channel, EventCode, Subject, Body, IsActive, CreatedBy)
    VALUES ('ABHA_DETAILS_SMS', N'Scan and Share: details link (SMS)', 'SMS', NULL, NULL,
            N'Dear {{name}}, your token at {{hospital}} is {{token}}. Save time at the counter: fill in your details here {{link}}', 1, 'change-073');
IF NOT EXISTS (SELECT 1 FROM fx.MessageTemplate WHERE Code = 'ABHA_DETAILS_WA')
    INSERT fx.MessageTemplate (Code, Name, Channel, EventCode, Subject, Body, IsActive, CreatedBy)
    VALUES ('ABHA_DETAILS_WA', N'Scan and Share: details link (WhatsApp)', 'WHATSAPP', NULL, NULL,
            N'Dear {{name}}, your token at {{hospital}} is {{token}}. Save time at the counter: fill in your details here {{link}}', 0, 'change-073');   -- WhatsApp: switch on once the approved template is set
GO
PRINT 'Change 073 done: Scan and Share details.';
GO
