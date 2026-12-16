/* =====================================================================
   Change 062: asset names chosen from a list per category (Asset name instead of "What it is").
   - ast.AssetName: the names an asset of a category can have, e.g. Patient monitor → "Multipara patient monitor".
   - Names already used in the register are added; a starting list is added for the standard categories.
   - A new name typed while adding an asset is added to its category's list (Asset setup › Asset names keeps the list).
   Run after 061. Safe to run again.
   ===================================================================== */
IF OBJECT_ID('ast.AssetName') IS NULL
    CREATE TABLE ast.AssetName (
        AssetNameId int IDENTITY(1,1) NOT NULL CONSTRAINT PK_AstAssetName PRIMARY KEY,
        CategoryId  int            NOT NULL CONSTRAINT FK_AstAssetName_Category REFERENCES ast.Category (CategoryId),
        Name        nvarchar(150)  NOT NULL,
        IsActive    bit            NOT NULL CONSTRAINT DF_AstAssetName_Active DEFAULT (1),
        CreatedAt   datetime2(3)   NOT NULL CONSTRAINT DF_AstAssetName_At DEFAULT (sysutcdatetime()),
        CreatedBy   varchar(50)    NOT NULL,
        UpdatedAt   datetime2(3)   NULL,
        UpdatedBy   varchar(50)    NULL,
        CONSTRAINT UQ_AstAssetName UNIQUE (CategoryId, Name)
    );
GO
-- names already in the register (main assets, not their parts)
INSERT ast.AssetName (CategoryId, Name, CreatedBy)
SELECT DISTINCT a.CategoryId, a.Name, 'change-062' FROM ast.Asset a
 WHERE a.ParentAssetId IS NULL
   AND NOT EXISTS (SELECT 1 FROM ast.AssetName n WHERE n.CategoryId = a.CategoryId AND n.Name = a.Name);
GO
-- a starting list for the standard categories
INSERT ast.AssetName (CategoryId, Name, CreatedBy)
SELECT k.CategoryId, v.Name, 'change-062'
  FROM (VALUES
    (N'Patient monitor', N'Multipara patient monitor'), (N'Patient monitor', N'Central monitoring station'), (N'Patient monitor', N'Pulse oximeter'), (N'Patient monitor', N'Fetal monitor (CTG)'),
    (N'Ventilator', N'ICU ventilator'), (N'Ventilator', N'Transport ventilator'), (N'Ventilator', N'Neonatal ventilator'), (N'Ventilator', N'BiPAP / CPAP machine'), (N'Ventilator', N'High-flow nasal cannula'),
    (N'Infusion / syringe pump', N'Syringe pump'), (N'Infusion / syringe pump', N'Infusion pump'),
    (N'Defibrillator', N'Defibrillator (biphasic)'), (N'Defibrillator', N'AED'),
    (N'ECG machine', N'ECG machine, 12-channel'), (N'ECG machine', N'ECG machine, 3-channel'), (N'ECG machine', N'Holter monitor'), (N'ECG machine', N'TMT machine'),
    (N'Imaging (X-ray, CT, MRI, USG)', N'X-ray machine'), (N'Imaging (X-ray, CT, MRI, USG)', N'Portable X-ray'), (N'Imaging (X-ray, CT, MRI, USG)', N'C-arm'), (N'Imaging (X-ray, CT, MRI, USG)', N'CT scanner'),
    (N'Imaging (X-ray, CT, MRI, USG)', N'MRI scanner'), (N'Imaging (X-ray, CT, MRI, USG)', N'Ultrasound machine'), (N'Imaging (X-ray, CT, MRI, USG)', N'Mammography unit'), (N'Imaging (X-ray, CT, MRI, USG)', N'CR / DR system'),
    (N'Laboratory analyser', N'Haematology analyser'), (N'Laboratory analyser', N'Biochemistry analyser'), (N'Laboratory analyser', N'Immunoassay analyser'), (N'Laboratory analyser', N'Electrolyte analyser'),
    (N'Laboratory analyser', N'Blood gas analyser'), (N'Laboratory analyser', N'Coagulation analyser'), (N'Laboratory analyser', N'Urine analyser'), (N'Laboratory analyser', N'Centrifuge'), (N'Laboratory analyser', N'Microscope'),
    (N'OT equipment', N'Operating table'), (N'OT equipment', N'OT light'), (N'OT equipment', N'Anaesthesia workstation'), (N'OT equipment', N'Electrosurgical unit (cautery)'), (N'OT equipment', N'Laparoscopy tower'),
    (N'OT equipment', N'Autoclave'), (N'OT equipment', N'Suction machine'),
    (N'Dialysis machine', N'Haemodialysis machine'), (N'Dialysis machine', N'RO plant (dialysis)'),
    (N'Other medical equipment', N'Nebuliser'), (N'Other medical equipment', N'Infant warmer'), (N'Other medical equipment', N'Phototherapy unit'), (N'Other medical equipment', N'Incubator'),
    (N'Other medical equipment', N'Glucometer'), (N'Other medical equipment', N'BP apparatus'), (N'Other medical equipment', N'Oxygen concentrator'), (N'Other medical equipment', N'Weighing scale'),
    (N'Desktop computer', N'Desktop computer'), (N'Desktop computer', N'All-in-one computer'), (N'Desktop computer', N'Thin client'),
    (N'Laptop', N'Laptop'), (N'Laptop', N'Tablet'),
    (N'Printer', N'Laser printer'), (N'Printer', N'Multifunction printer'), (N'Printer', N'Barcode / label printer'), (N'Printer', N'Thermal receipt printer'), (N'Printer', N'Wristband printer'), (N'Printer', N'Scanner'),
    (N'Network switch / router / Wi-Fi', N'Network switch'), (N'Network switch / router / Wi-Fi', N'Router'), (N'Network switch / router / Wi-Fi', N'Firewall'), (N'Network switch / router / Wi-Fi', N'Wi-Fi access point'),
    (N'Server and storage', N'Server'), (N'Server and storage', N'Storage (NAS / SAN)'),
    (N'UPS', N'Online UPS'), (N'UPS', N'Line-interactive UPS'),
    (N'Phone / handheld', N'IP phone'), (N'Phone / handheld', N'Mobile phone'), (N'Phone / handheld', N'Barcode scanner'),
    (N'DG set', N'DG set'), (N'Lift', N'Passenger lift'), (N'Lift', N'Bed lift'), (N'Lift', N'Service lift'),
    (N'Air-conditioning / HVAC', N'Split AC'), (N'Air-conditioning / HVAC', N'Chiller'), (N'Air-conditioning / HVAC', N'AHU'), (N'Air-conditioning / HVAC', N'Cassette AC'),
    (N'Electrical panel / transformer', N'Transformer'), (N'Electrical panel / transformer', N'Electrical panel'), (N'Electrical panel / transformer', N'Isolation transformer'),
    (N'Pump / water system', N'Water pump'), (N'Pump / water system', N'RO plant'), (N'Pump / water system', N'Water cooler'),
    (N'Medical gas plant', N'Oxygen manifold'), (N'Medical gas plant', N'PSA oxygen plant'), (N'Medical gas plant', N'Vacuum plant'), (N'Medical gas plant', N'Medical air compressor'),
    (N'Fire safety', N'Fire extinguisher'), (N'Fire safety', N'Fire alarm panel'), (N'Fire safety', N'Fire pump'),
    (N'Patient bed', N'ICU bed, 5-function'), (N'Patient bed', N'Semi-Fowler bed'), (N'Patient bed', N'Fowler bed'), (N'Patient bed', N'Plain ward bed'), (N'Patient bed', N'Paediatric cot'), (N'Patient bed', N'Labour bed'),
    (N'Furniture', N'Office table'), (N'Furniture', N'Office chair'), (N'Furniture', N'Bedside locker'), (N'Furniture', N'Over-bed table'), (N'Furniture', N'Almirah / cupboard'), (N'Furniture', N'Waiting chair (3-seater)'),
    (N'Furniture', N'Examination table'), (N'Furniture', N'Steel rack'),
    (N'Trolley / wheelchair / stretcher', N'Wheelchair'), (N'Trolley / wheelchair / stretcher', N'Stretcher trolley'), (N'Trolley / wheelchair / stretcher', N'Crash cart'),
    (N'Trolley / wheelchair / stretcher', N'Medicine trolley'), (N'Trolley / wheelchair / stretcher', N'Dressing trolley'), (N'Trolley / wheelchair / stretcher', N'IV stand'),
    (N'Laundry and kitchen equipment', N'Washing machine'), (N'Laundry and kitchen equipment', N'Dryer'), (N'Laundry and kitchen equipment', N'Refrigerator'), (N'Laundry and kitchen equipment', N'Food trolley'),
    (N'Ambulance', N'ALS ambulance'), (N'Ambulance', N'BLS ambulance'), (N'Ambulance', N'Patient transport ambulance'),
    (N'Other vehicle', N'Car'), (N'Other vehicle', N'Bus / van')
  ) AS v (Category, Name)
  JOIN ast.Category k ON k.Name = v.Category
 WHERE NOT EXISTS (SELECT 1 FROM ast.AssetName n WHERE n.CategoryId = k.CategoryId AND n.Name = v.Name);
GO
PRINT 'Change 062 done: asset names.';
GO
