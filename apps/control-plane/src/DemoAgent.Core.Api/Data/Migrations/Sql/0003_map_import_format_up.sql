-- 0003: product map import/export format v1 (task 1.9, ADR 0021; docs/runbooks/product-map-format.md).
-- Map-level fields of the import format live on the map version, so they reach live sessions only when the draft
-- is published (playbooks are per app; see ADR 0021). Playbooks get a stable key so a re-import updates instead
-- of duplicating.
ALTER TABLE core.product_maps
  ADD COLUMN app_summary text,
  ADD COLUMN login_url_globs text[] NOT NULL DEFAULT '{}',
  ADD COLUMN home_marker text,
  ADD COLUMN sample_data jsonb NOT NULL DEFAULT '{}' CHECK (jsonb_typeof(sample_data) = 'object');

ALTER TABLE core.playbooks
  ADD COLUMN key text CHECK (key ~ '^[a-z0-9_]+(\.[a-z0-9_]+)*$');
CREATE UNIQUE INDEX playbooks_app_key ON core.playbooks (app_id, key) WHERE key IS NOT NULL;
