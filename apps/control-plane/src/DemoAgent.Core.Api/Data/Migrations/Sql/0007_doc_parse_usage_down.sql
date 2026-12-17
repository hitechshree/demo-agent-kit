-- Reverts 0005.
ALTER TABLE core.usage_monthly DROP COLUMN IF EXISTS doc_parse_pages;
