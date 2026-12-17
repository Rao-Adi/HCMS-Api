-- Document Attribute > Mandatory (cabinet wise): a cabinet level left blank means "All" and is stored as NULL.
-- The columns were NOT NULL, so such a row could not be saved ("Failed to fetch created Attribute Mandatory").
-- Safe to run twice.
ALTER TABLE public.attributemandatoryscopes
    ALTER COLUMN divisioncode       DROP NOT NULL,
    ALTER COLUMN departmentcode     DROP NOT NULL,
    ALTER COLUMN subdepartmentcode  DROP NOT NULL,
    ALTER COLUMN businessdomaincode DROP NOT NULL;

-- Check: all four must say YES
SELECT column_name, is_nullable FROM information_schema.columns
WHERE table_name = 'attributemandatoryscopes' AND column_name LIKE '%code';
