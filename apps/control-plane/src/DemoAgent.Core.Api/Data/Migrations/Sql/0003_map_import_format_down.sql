DROP INDEX IF EXISTS core.playbooks_app_key;
ALTER TABLE core.playbooks DROP COLUMN key;
ALTER TABLE core.product_maps
  DROP COLUMN sample_data,
  DROP COLUMN home_marker,
  DROP COLUMN login_url_globs,
  DROP COLUMN app_summary;
