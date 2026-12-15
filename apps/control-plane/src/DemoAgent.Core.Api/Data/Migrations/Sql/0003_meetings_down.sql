-- Reverts 0003: drops the meetings schema (tables, policies and the schema's default privileges).
DROP SCHEMA IF EXISTS meetings CASCADE;
