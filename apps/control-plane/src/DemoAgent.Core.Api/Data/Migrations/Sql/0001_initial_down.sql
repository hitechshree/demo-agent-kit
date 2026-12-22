-- Reverts 0001: drops everything it created. Extensions stay (installed by infra, shared by later migrations).
DROP SCHEMA IF EXISTS knowledge CASCADE;
DROP SCHEMA IF EXISTS analytics CASCADE;
DROP SCHEMA IF EXISTS core CASCADE;
-- The schema-scoped default privileges go with the schemas; the global one is restored here.
ALTER DEFAULT PRIVILEGES GRANT EXECUTE ON FUNCTIONS TO PUBLIC;
