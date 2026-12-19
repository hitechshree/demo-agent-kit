-- 0007: pages read by the Sarvam document parser per tenant and month (ADR 0037), for the per-tenant monthly page
-- cap (SARVAM_DOC_MONTHLY_PAGE_CAP). core.usage_monthly already has RLS and the app role's grants.
ALTER TABLE core.usage_monthly
  ADD COLUMN doc_parse_pages int NOT NULL DEFAULT 0 CHECK (doc_parse_pages >= 0);
