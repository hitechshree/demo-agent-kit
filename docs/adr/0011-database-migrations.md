# ADR 0011: Database schema, migrations, RLS wiring and dev seed (task 1.1)

- Status: accepted (autonomous build; awaiting human review)
- Date: 2026-12-15
- Context: docs/build/02-database.md, CLAUDE.md hard rule 7, task 1.1 in prompts/phase-1-widget-mvp.md

## Decisions
1. **The SQL is the source of truth; EF maps it.** `Data/Migrations/Sql/0001_initial_up.sql` is the DDL from
   02-database.md (tables, checks, indexes, RLS, grants). The EF migration `InitialSchema` only runs the embedded up and
   down scripts. Entities, `SchemaMapping` and the model snapshot describe the same schema so EF queries work and
   `HasPendingModelChanges()` stays false (unit test). A schema-parity integration test compares every EF column with
   `information_schema` in both directions, so the two cannot drift silently. Later migrations follow the same
   pattern: a numbered SQL pair plus an EF migration that runs it.
2. **`core.session_events` primary key is `(id, ts)`**, not `id`: PostgreSQL requires the partition key in every
   unique constraint of a partitioned table. Ids are UUID v7, so `id` stays unique in practice. Consumers that may
   see a message twice must de-duplicate on `(id, ts)`, so producers set `ts` once, when the event is emitted.
3. **Tenant-safe references (stricter than the spec DDL).** Foreign-key checks bypass RLS, so with the spec's
   single-column FKs tenant A could insert a row pointing at tenant B's map or session (an existence oracle, and B's
   deletes would cascade into A's rows). Every tenant-scoped parent has `UNIQUE (tenant_id, id)`, every reference to
   it is a composite `(tenant_id, x_id)` FK (`ON DELETE SET NULL (col)` where the spec allowed nulls), and every
   `tenant_id` references `core.tenants`. `sessions` also gets the FKs the spec left out (app, persona, map version,
   link token). Added indexes cover RLS's tenant filter and every FK, and CHECKs reject negative counters, a usage
   month that is not the first of the month, and empty viewports.
4. **Partitions are created by `core.ensure_session_event_partitions(months_ahead)`**, a `SECURITY DEFINER` function
   owned by the migrator with `search_path` pinned and `TimeZone` UTC. It creates the current month and
   `months_ahead` months (default 2), revokes all direct privileges on each new partition (access only through the
   parent, so RLS always applies) and may only be executed by `demoagent_ops`. The migration calls it once; Core.Api
   runs it daily (`PartitionMaintenanceService`, only when `POSTGRES_OPS_CONNECTION` is set; failures are logged by
   type and SQLSTATE and retried after 15 min) and after `migrate`. Callers are serialised with a transaction-level
   advisory lock and wait at most 5 s for the table lock, so several replicas can run it safely. There is no DEFAULT
   partition: an event outside the horizon fails loudly instead of landing in a partition that later blocks
   `CREATE ... PARTITION OF`. Dropping old partitions (retention) needs a second hardened function; it is added with
   the retention job.
5. **Tenant on the connection, set by an interceptor.** `TenantConnectionInterceptor` (DemoAgent.Shared) runs
   `set_config('app.tenant_id', <tenant>, false)` whenever EF opens a connection, taking the tenant from the scoped
   `TenantContext`, which is set once per request from the JWT or `AssignSession` (hard rule 7) and cannot change.
   Session-level (not `SET LOCAL`) so it also covers queries outside explicit transactions; Npgsql's pool reset
   (`DISCARD ALL`) clears it when the connection returns to the pool (integration-tested with a pool of 1). With no
   tenant the setting is empty and every policy fails with an invalid-uuid error: **fail closed**. This deviates
   from 02-database.md section 2 (`SET LOCAL` at transaction start). It needs the pool to reset connections:
   `CreateDataSource` refuses `No Reset On Close` and `Multiplexing`, and PgBouncer in transaction mode must not be
   put in front of the database. The app role can itself call `set_config`, so raw SQL in services is reviewed like
   any other cross-tenant risk; EF parameterises everything else. `TenantContext.Set` is public; only the
   authentication middleware, the AssignSession handler and the dev seeder call it.
6. **Three connection strings, three roles.** `POSTGRES_CONNECTION` (app, under RLS), `POSTGRES_MIGRATOR_CONNECTION`
   (schema owner, `migrate` only) and `POSTGRES_OPS_CONNECTION` (BYPASSRLS, partition maintenance here; metering and
   Orchestrator later). Services never get the migrator or ops role unless they need it. Tenant rows are created
   by ops (`TenantProvisioner`); the app role may only read its tenant and update the settings an admin edits
   (name, widget origins, recording switches), never plan, quota, region or retention, and never delete it. New
   tables in later migrations get the same row privileges by default (they still need RLS; SchemaTests fails
   otherwise) and new functions are not executable by PUBLIC.
7. **`audit_log` is append-only**: UPDATE and DELETE are revoked from the app and ops roles, and a trigger rejects
   UPDATE, DELETE and TRUNCATE for everyone, the owner included. The retention job will need to drop that trigger
   in its own migration or delete through a dedicated function.
8. **Commands instead of a separate tool**: `dotnet run --project ...Core.Api -- migrate|seed` (Makefile `migrate`,
   `seed`). `.env` holds container host names, so `infra/scripts/db-env.sh` builds host-side connection strings from
   the role passwords for `DB_HOST`/`DB_PORT` (`make migrate DB_PORT=5433` for the local cluster below). Command
   failures are logged by exception type and SQLSTATE only, never the driver message (which can name the host,
   port or user). `seed` refuses to run unless `ENVIRONMENT` is `local` or `dev` (read from the raw environment
   variable: ASP.NET Core maps `ASPNETCORE_ENVIRONMENT` to the `ENVIRONMENT` configuration key). The down script
   drops the schemas with CASCADE; it is for development and tests, not for production rollback.
9. **Dev seed** (`Seed/DevSeeder.cs` + `Seed/fixture-app.seed.json`): internal tenant, owner and admin users, the
   fixture app (`http://fixture-app:4000`, allowlist `http://fixture-app:4000/**`, credential ref `dev/fixture/login`,
   reset hook `/__reset`), 3 forbidden rules, persona Ava (en, hi; qualification fields role, team_size, current_tool,
   timeline, budget_authority), a published product map with 13 pages, 5 features and 5 playbooks. It runs as the app
   role under RLS (the tenant row through `TenantProvisioner`), with fixed ids, in one transaction, and does nothing
   when the fixture app exists. It is the one place outside a JWT or AssignSession that sets a tenant. Playbook steps
   target elements by ARIA role and accessible name, never selectors (hard rule 1; unit-tested).
10. **Entities are immutable records of rows** (`{ get; init; }`) instead of the private setters in CLAUDE.md
   section 6: there is no domain behaviour on them yet, and init-only properties keep them immutable while still
   letting EF materialise them. Revisit when entities gain behaviour.
11. **Tests without Docker.** `DemoAgent.IntegrationTests` starts one server per run (the server in
    `TEST_POSTGRES_ADMIN_CONNECTION`, a superuser connection, or else one `pgvector/pgvector:0.8.1-pg16`
    Testcontainer), creates the roles once under an advisory lock, and gives each test class a fresh database with the
    migration applied; the classes run one at a time. Tests act as a role with `SET ROLE`, so no role passwords are needed.
    On this laptop (no Docker, BLOCKERS.md B-001) PostgreSQL 16.15 + pgvector 0.8.6 run in user space from
    conda-forge via a checksum-verified micromamba, on 127.0.0.1:5433 (`infra/scripts/local-postgres.sh`).

## Consequences
- RLS is checked behaviourally on two tenants, where tenant B has a row in every tenant table: no cross-tenant
  reads in any table, writes and references to another tenant rejected, updates and deletes cannot reach another
  tenant, consecutive interceptor scopes on one pooled connection stay isolated, no tenant fails closed, ops
  bypasses. Structurally, every table with a `tenant_id` (core, knowledge, analytics) must have RLS enabled, forced,
  and a tenant policy with USING and WITH CHECK.
- Knowledge search (task 1.8) must turn on pgvector's iterative HNSW scan (`hnsw.iterative_scan`) or raise
  `hnsw.ef_search`: RLS filters after the index scan, so a small tenant in a shared table could otherwise get fewer
  than k chunks.
- The Testcontainers path has not run here (no Docker); CI runs it.
- Two packages were pinned to keep EF assemblies aligned: `Microsoft.EntityFrameworkCore.Relational` 10.0.16 in
  DemoAgent.Shared (Npgsql 10.0.4 alone pulled 10.0.15 next to Design 10.0.16).
