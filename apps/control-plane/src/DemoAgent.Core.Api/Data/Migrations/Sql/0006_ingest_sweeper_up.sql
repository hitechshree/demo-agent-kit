-- 0006: ingestion sweeper (B-006, ADR 0040). A source left `ingesting` by a dead Ingestion service is found by the
-- sweeper through ingesting_since, reset to `pending` and re-enqueued; after INGEST_STUCK_MAX_RETRIES resets it goes
-- to `error`. The number may change when parallel branches are merged.
ALTER TABLE knowledge.sources
  ADD COLUMN ingesting_since timestamptz,
  ADD COLUMN ingest_retries int NOT NULL DEFAULT 0 CHECK (ingest_retries >= 0);
-- Sources already ingesting get a start time now, so the sweeper picks them up once the timeout has passed.
UPDATE knowledge.sources SET ingesting_since = now() WHERE status = 'ingesting';
-- The sweep's lookup (ops role, across tenants): only rows that are ingesting.
CREATE INDEX sources_ingesting_since ON knowledge.sources(ingesting_since) WHERE status = 'ingesting';
