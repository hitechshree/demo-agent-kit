# 0042: S3-compatible object store, visitor artefact deletion and retention gaps

- Status: accepted (autonomous build; awaiting human review). The S3 adapter is verified against a fake S3 HTTP
  handler only; the live MinIO test needs Docker (see "Needs a human").

## Context
The .NET services only had `FileObjectStore`, although `.env.example` configures MinIO and the worker already writes
session artefacts to MinIO when `OBJECT_STORE_ENDPOINT` is set (so in compose PostProcessing could not read the
worker's transcripts). `delete-visitor` left recordings, transcripts and action logs in the object store (manual
runbook step, ADR 0029). ADR 0028 listed retention gaps: whole `session_events` partitions, artefacts without a ref
(screenshots), `meeting_url_enc`, visitors without sessions, and meeting tables (a meeting session could not be
purged at all: `meetings.meeting_bots` references `core.sessions` without a cascade).

## Decisions
1. **AWS SDK for .NET** (`AWSSDK.S3` 4.1.100, latest stable, pinned in `DemoAgent.Shared`) behind `IObjectStore`
   (`S3ObjectStore`), one instance per bucket. Chosen over the `Minio` package because it also covers AWS S3 with the
   default credential chain (workload identity) and is the more widely used client. Path-style addressing
   (`OBJECT_STORE_FORCE_PATH_STYLE`, default true) for MinIO; request/response checksums `WHEN_REQUIRED` so other
   S3-compatible stores work; 30 s timeout, 3 retries. SDK and transport errors become `ObjectStoreException`
   (an `IOException`) with operation, HTTP status and S3 error code only (hard rule 12).
2. **`IObjectStore` gains `ListAsync(prefix)` and `DeletePrefixAsync(prefix)`.** A prefix must be a folder (ends in
   `/`, no traversal), so a bug cannot empty a bucket. `DeleteAsync` is idempotent in every adapter. The prefix
   delete lists first and then multi-deletes in batches of 1000 (deleting while paging would shift the listing).
   `InMemoryObjectStore` is the fake (hard rule 11), with a `FailOn` switch for retry tests.
3. **Selection**: `OBJECT_STORE_PROVIDER=file|s3`; when empty, `s3` if `OBJECT_STORE_ENDPOINT` is set, else `file`:
   the worker's rule, so in compose every service now uses MinIO. Outside local/dev/test `file` and a plain-http
   endpoint are refused at startup. Credentials come from `OBJECT_STORE_KEY`/`OBJECT_STORE_SECRET` (both or
   neither; neither = SDK default chain). In Kubernetes these env vars are filled from the secret store by the CSI
   driver (ADR 0028 decision 6); no new `ISecretStore` lookup was added.
4. **Logical buckets as keyed services** (`ObjectBuckets.Sessions`, `ObjectBuckets.Knowledge`,
   `AddDemoAgentObjectStores(configuration, defaultBucket)`): S3 bucket names from `OBJECT_STORE_SESSIONS_BUCKET` /
   `OBJECT_STORE_KNOWLEDGE_BUCKET` (defaults match `minio-init`). The file layout is unchanged: knowledge at the root of
   `OBJECT_STORE_PATH`, sessions under `<path>/sessions/`. This fixes a latent bug: Core.Api's retention job deleted
   session refs relative to the root, where the file store never held them.
5. **delete-visitor deletes artefacts first, then the rows.** For each of the visitor's sessions the whole folder
   `tenants/<tenant>/sessions/<session>/` is deleted (screenshots without a ref included); on any object-store failure
   the API answers 503 with the new code `storage_unavailable` (`Retry-After: 60`) before touching the database, so a
   retry is always safe. The transaction then also nulls the three artefact refs and deletes `meetings.participants`
   rows with that email; the audit entry carries counts only (`artefacts`, `participants` added). The response body is
   unchanged (no contract change).
6. **Retention job (Core.Api, ops role, explicit tenant in every statement)**:
   - expired sessions: the whole session folder (not only the three refs) is deleted; the delete statement also
     removes `meetings.participants`, `meetings.meeting_bots` and `core.integration_deliveries` (webhook payloads
     carry the brief; main's delete-visitor already removed them, ADR 0026);
   - visitors without sessions last seen before the tenant's cutoff (max 1000 per tenant and run), audited
     `retention.visitors_purged`;
   - orphan folders: folders under `tenants/<tenant>/sessions/` whose session row does not exist and whose newest
     object is older than 24 h (a session row always exists before its worker uploads). At most 10 000 objects are
     listed per tenant and run (plus the rest of the folder it stopped in); the next run resumes after the last listed
     key (S3 `StartAfter`) and starts over once the listing ends, so large tenants are covered over several runs. The
     resume marker is in memory per process (no table, no migration): a restart or another replica starts from the
     beginning, which only repeats work. Audited `retention.orphan_artefacts_purged`; failures are logged and retried
     (listing: same window next run; a folder delete: next pass over the tenant);
   - `S3ObjectStore` wraps every store-side failure (service and client SDK exceptions, transport errors, HTTP timeouts)
     in `ObjectStoreException`, so privacy delete answers the retryable 503 and retention logs and retries; only the
     caller's own cancellation passes through;
   - meeting URLs: `meeting_url_enc` nulled 24 h after `left_at`, audited per tenant (`retention.meeting_urls_purged`).
     The Meetings sweep already does this; the job is the backstop when Meetings is not running;
   - expired OAuth install states (`core.oauth_states.expires_at` passed) are deleted every run, all tenants at once;
   - a tenant whose purge fails is logged (tenant id and exception type only) and skipped; the other tenants and the
     cross-tenant steps still run, and the failed tenant is retried next run;
   - partitions: migration 0013 (EF `20261220000000_RetentionPartitions`) adds `core.drop_session_event_partitions(older_than)` (SECURITY DEFINER, like partition
     creation; refuses a cutoff less than 7 days ago; reads the range from the partition bound). The job calls it with
     `now - max(data_retention_days)`. Partition drops are logged, not audited (`audit_log` rows need a tenant).

## Assumptions
- Map page screenshots (`map_pages.screenshot_ref`) are not swept: the explorer keeps them on local disk today and
  they are tenant configuration, not visitor data.
- Events of a session kept for retry (artefact delete failed) can still disappear with their partition: they are
  past every tenant's retention anyway.
- Visitors are not yet deleted when only their `link_tokens.prefill` names them (prefill is emptied by delete-visitor).

## Merge notes
- Written as migration 0006 / EF `20261216120000`; renumbered to 0013 / `20261220000000` when main reached 0011
  (0012 / `20261219000000_IngestSweeper` is reserved for the fu-hardening branch). The migration is SQL only, so the
  model snapshot is unchanged; whichever branch merges second only checks that the snapshot equals main's.
- Main's task 3.6 already had the retention job, the delete-visitor endpoint and the ops data source: this ADR extends
  them rather than adding a second job or endpoint.

## Consequences
- Compose: control-plane services wait for `minio-init`; the `objectdata` volume is used only with
  `OBJECT_STORE_PROVIDER=file`.
- Azure Blob still needs its own adapter behind the same interface.
