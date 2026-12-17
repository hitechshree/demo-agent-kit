# Runbook: deleting a visitor's data

**When:** a visitor (buyer) or the tenant asks us to erase a person's data, or a tenant forwards a data subject
request. The tenant is the controller; act on a request from the tenant's owner/admin (or the visitor, verified and
confirmed with the tenant). **Promise:** deleted within 24 h (03-api.md section 4.6, 02-database.md section 4).
Do not confirm whether a person exists in another tenant's data: every step below is scoped to one tenant.

## 1. Export first if the request is an access request
`POST /v1/privacy/export-visitor` (owner) with body `{"email": "priya@acme.com"}` returns visitors, sessions, briefs
and up to 10 000 session events as JSON (audit `privacy.export_visitor`). Prefer POST over
`GET /v1/privacy/export-visitor?email=`: the email stays out of proxy and access logs (ADR 0012). Hand the file to
the tenant over a secure channel; do not store it in tickets.

## 2. Delete through the API
```http
POST /v1/privacy/delete-visitor        (admin or owner of the tenant)
{ "email": "priya@acme.com" }
-> 202 { "visitors": 1, "sessions": 3 }
```
The email is trimmed and lower-cased; matching is exact (`core.visitors.email` is stored lower-case). Ask for every
address the person used: each one is a separate call.

What the endpoint does now, in one transaction under the caller's tenant (RLS; `PrivacyEndpoints.DeleteAsync`):
| Data | Action |
| --- | --- |
| `core.visitors` rows with that email | deleted |
| `core.briefs` of their sessions | deleted |
| `core.session_events` of their sessions (transcript turns, tool calls, qualification answers) | deleted |
| `core.sessions` of the visitor | kept for usage counting, with `visitor_id`, `user_agent` and `client_ip_hash` set to null |
| `core.link_tokens.prefill` naming the email | emptied to `{}` (the link keeps working, anonymously) |
| `core.audit_log` | one `privacy.delete_visitor` entry with the counts only (no email) |

## 3. What the API does not delete yet (do these by hand, or track them)
| Data | Where | Status / manual step |
| --- | --- | --- |
| Session artefacts: `transcript.json`, `actions.jsonl`, `recording.webm` | object store bucket `sessions`, keys `tenants/<tenant_id>/sessions/<session_id>/...` (worker `session/artefacts.py`); refs in `core.sessions.transcript_ref` / `action_log_ref` / `recording_ref` | **Not deleted** (ADR 0012 assigned it to post-processing; not built yet: task 3.6 retention jobs). Before calling the API, list the session ids (step 4 query A), then remove each prefix: `mc rm --recursive --force local/sessions/tenants/<tenant_id>/sessions/<session_id>/` (MinIO; S3/Azure equivalents in the cloud) and null the three refs (query C) |
| Data already delivered | brief emails and Slack posts (PostProcessing), the tenant's CRM (task 3.3, not built yet) | outside our systems: tell the tenant to delete there; we cannot recall sent messages |
| Meeting participants | `meetings.participants.email` / `display_name` | table not built yet (task 2.1); once it exists, add it to the endpoint |
| Logs and traces | Loki / Tempo | emails are masked in logs (hard rule 12) and the collector drops sensitive attributes; logs expire with the Loki retention. Nothing to do unless an unmasked email is found (that is a bug: file it) |
| Backups / PITR | managed Postgres (Phase 3) | rows age out with the backup retention; record the request so a restore re-applies the deletion |
| Embeddings / knowledge | `knowledge.*` | holds tenant documents, not visitor data: nothing to do |
| Cached login state, Redis | `storage:*` | target-app cookies only: nothing to do |

## 4. Verification queries (RLS-safe)
Run as the application role (`demoagent_app`, the `POSTGRES_CONNECTION` user), never as `demoagent_ops` or a
superuser: RLS then limits every query to the one tenant, exactly like the API. Each query runs in a transaction
that sets the tenant:

```sql
BEGIN;
SELECT set_config('app.tenant_id', '<tenant-uuid>', true);   -- true = this transaction only

-- A. Before deleting: the sessions whose artefacts you must remove (keep the ids, not the email, in the ticket)
SELECT s.id, s.transcript_ref, s.action_log_ref, s.recording_ref
FROM core.sessions s JOIN core.visitors v ON v.id = s.visitor_id
WHERE v.email = lower('priya@acme.com');

-- B. After the API call: all must be 0
SELECT count(*) AS visitors FROM core.visitors WHERE email = lower('priya@acme.com');
SELECT count(*) AS link_prefills FROM core.link_tokens WHERE lower(prefill->>'email') = lower('priya@acme.com');
SELECT count(*) AS events  FROM core.session_events WHERE session_id = ANY('{<id1>,<id2>}'::uuid[]);
SELECT count(*) AS briefs  FROM core.briefs         WHERE session_id = ANY('{<id1>,<id2>}'::uuid[]);
SELECT count(*) AS linked  FROM core.sessions
WHERE id = ANY('{<id1>,<id2>}'::uuid[])
  AND (visitor_id IS NOT NULL OR user_agent IS NOT NULL OR client_ip_hash IS NOT NULL);

-- C. After removing the objects: clear the artefact refs
UPDATE core.sessions SET transcript_ref = NULL, action_log_ref = NULL, recording_ref = NULL
WHERE id = ANY('{<id1>,<id2>}'::uuid[]);

-- D. The audit entry exists (counts only)
SELECT at, action, after FROM core.audit_log
WHERE action = 'privacy.delete_visitor' ORDER BY at DESC LIMIT 1;
COMMIT;
```
`demoagent_app` has SELECT/INSERT/UPDATE/DELETE on `core.*` under RLS (migration `0001_initial_up.sql`), so these
statements need no extra grant. If query A or B
returns another tenant's data you have a cross-tenant bug: stop and escalate as a security incident.

Then confirm in the object store that the prefixes are gone
(`mc ls local/sessions/tenants/<tenant_id>/sessions/<session_id>/` prints nothing), and
`POST /v1/privacy/export-visitor` for the email returns empty lists.

## 5. Close
Reply to the tenant with: date/time of deletion, what was deleted, what they must delete themselves (emails, Slack,
CRM), and that backups expire on their schedule. Keep only the ticket id, tenant id and counts; not the email.
