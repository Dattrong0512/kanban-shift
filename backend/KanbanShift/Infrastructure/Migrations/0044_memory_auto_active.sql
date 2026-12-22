-- 0044: Promote legacy candidate memories directly to active ('verified') state (D22).
UPDATE memories
SET state = 'verified', revision = revision + 1
WHERE state = 'candidate' AND merged_into IS NULL;
