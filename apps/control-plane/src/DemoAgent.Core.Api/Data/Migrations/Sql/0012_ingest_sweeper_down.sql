DROP INDEX knowledge.sources_ingesting_since;
ALTER TABLE knowledge.sources DROP COLUMN ingest_retries, DROP COLUMN ingesting_since;
