-- 0006: retention of session_events partitions (02-database.md section 4, ADR 0042).
-- SECURITY DEFINER like core.ensure_session_event_partitions: the ops role may drop monthly partitions whose whole
-- range lies before `older_than` (the oldest cutoff of any tenant), but cannot drop anything else. The range is read
-- from the partition bound, not the name. Same advisory lock as partition creation.
CREATE FUNCTION core.drop_session_event_partitions(older_than timestamptz) RETURNS SETOF text
LANGUAGE plpgsql SECURITY DEFINER
SET search_path = pg_catalog, pg_temp
SET "TimeZone" = 'UTC'
SET lock_timeout = '5s'
AS $fn$
DECLARE
  part record;
  upper_bound timestamptz;
BEGIN
  -- data_retention_days is at least 7, so a later cutoff is a caller bug: refuse rather than drop recent data.
  IF older_than IS NULL OR older_than > now() - interval '7 days' THEN
    RAISE EXCEPTION 'older_than must be at least 7 days in the past';
  END IF;
  PERFORM pg_advisory_xact_lock(hashtext('core.ensure_session_event_partitions'));
  FOR part IN
    SELECT c.relname, pg_get_expr(c.relpartbound, c.oid) AS bound
    FROM pg_inherits i
    JOIN pg_class c ON c.oid = i.inhrelid
    JOIN pg_namespace n ON n.oid = c.relnamespace
    WHERE i.inhparent = 'core.session_events'::regclass AND n.nspname = 'core'
    ORDER BY c.relname
  LOOP
    upper_bound := (regexp_match(part.bound, 'TO \(''([^'']+)''\)'))[1]::timestamptz;
    IF upper_bound IS NOT NULL AND upper_bound <= older_than THEN
      EXECUTE format('DROP TABLE core.%I', part.relname);
      RETURN NEXT part.relname;
    END IF;
  END LOOP;
END
$fn$;
REVOKE ALL ON FUNCTION core.drop_session_event_partitions(timestamptz) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION core.drop_session_event_partitions(timestamptz) TO demoagent_ops;
