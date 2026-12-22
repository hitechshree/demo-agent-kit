# 0019: Post-processing and briefs (task 1.11)

Status: accepted
Date: 2026-12-16

## Context
Task 1.11 builds `DemoAgent.PostProcessing`: on `SessionCompleted` it cleans the transcript, writes the brief with the
`brief` prompt (05-prompts.md section 4) validated against `brief.json`, scores the lead, stores `core.briefs`,
publishes `BriefReady`, and delivers the brief by email and Slack (target p95 <= 2 min from session end).

## Decisions
1. **Own queue, same messaging layer.** `session.completed.postprocessing` (already bound to `session.completed` in
   definitions.json) now also dead-letters to `demo.dead`, like the Orchestrator's queue. One `RabbitMqConsumer`,
   in-process retries (ADR 0014). The Orchestrator's queue is unchanged.
2. **Tenant scope.** PostProcessing uses the app role (`POSTGRES_CONNECTION`), not the ops role: every call opens a
   transaction with `app.tenant_id` set locally to the message's tenant, so RLS limits reads and writes to it; a
   message naming another tenant's session finds nothing and is dropped. The worker is trusted for the tenant/session
   pair as in ADR 0015 (HUMAN-TODO item 21).
3. **Inputs.** Events come from `core.session_events`. The transcript comes from the worker's `transcript.json` when
   its ref lies under `tenants/<tenant>/sessions/<session>/` and can be read (max 5 MB), else from `utterance.final`
   events (same text). `IObjectStore` and `FileObjectStore` moved from Core.Api to `DemoAgent.Shared.Storage`;
   PostProcessing reads `<OBJECT_STORE_PATH>/sessions/` (the worker's bucket folder). There is no MinIO adapter in
   .NET yet, so in compose (worker on MinIO) the events path is used. `BRIEF_SETTLE_SECONDS` (default 5) lets the
   worker's last event batch land first.
4. **Transcript cleanup.** Whitespace normalised; system lines and empty text dropped; an agent reply with an
   `utterance.interrupted` event is cut to `spoken_chars` and marked `[interrupted]`; consecutive fragments of the
   same speaker are merged when they share a `turn_id` or follow within 4 s; an exact repeat is dropped. Labels:
   persona name, visitor name or "Buyer", participant `speaker_name` or "Participant". The prompt gets at most
   30,000 characters (middle cut).
5. **Brief generation.** The template is stored verbatim as `Prompts/brief/v1.md` (a unit test checks it against
   05-prompts.md) and rendered in one pass (no re-expansion of transcript text, missing variable = error). Prompt
   version `brief@v1`. The model sees brief.json without `brief_id`, `session_id`, `generated_at`, `links`
   (filled by code), with `lead_score.json` inlined. The answer is validated with NJsonSchema 11.6.2 (MIT; same
   library as the C# codegen; JsonSchema.Net was rejected because its binaries need acceptance of a fee EULA). An
   invalid answer is retried once with the validation paths and kinds (no content). If the second answer is invalid
   or the model is unreachable, a **facts-only fallback brief** is stored (`model = fallback`: buyer's questions,
   recorded qualification, formula score) so sales is still told; no call is made when the buyer never spoke. The
   finished brief is validated against the full contract; a model brief that fails it is replaced by the fallback.
   `brief.json` and `lead_score.json` are copied into `DemoAgent.Shared/Contracts/Schemas` by `gen-csharp.sh` (the
   control-plane image is built from `apps/control-plane` only); a unit test fails on drift.
6. **LLM access from .NET.** `ILlmClient` with `OpenAiCompatibleLlmClient` (chat completions, JSON mode, temperature
   0.2, `<think>` blocks dropped) for `LLM_STRONG_MODEL` = `ollama/<id>` (`OLLAMA_BASE_URL`/v1, no key) or
   `openai/<id>` (`OPENAI_API_KEY`). Other providers fail at startup with a clear message until adapters exist.
   Tests use a scripted fake (hard rule 11). Timeout `BRIEF_LLM_TIMEOUT_SECONDS` (60).
7. **Lead score formula** (`Scoring/LeadScorer.cs`). Points: each answered required qualification field 10, optional
   5 (max 30; "unknown"/"null" do not count); timeline within 3 months (ASAP, this week/month/quarter, next
   week/month, <= 90 days / 13 weeks / 3 months) 20; asked about pricing/cost/quote/licence/seats/contract 15;
   `booking.made` 25; buyer turns 2-4: 5, 5-9: 10, 10+: 15; duration 5-10 min: 5, 10+ min: 10. Bands: **hot** at
   60+ points with at least one buying signal (timeline, pricing, booking; mirrors the prompt's hot rule), **warm** at
   30+, else **cold**; no buyer speech = cold. The model's `disqualified` (explicit no fit, abuse) overrides, since no
   count can see it. The model's reasons are kept when it reached the same band, otherwise the formula's reasons
   (booking, timeline, pricing, "n of m qualification questions answered", "n buyer turns in m min"). Qualification
   answers come from `qualification.recorded` events, overridden by `SessionCompleted.qualification`, then the model. *Amended by ADR 0046:* model-only answers count for at most 10 points, a model-only timeline is no buying
   signal, and pricing is detected in buyer turns only.
8. **Personal data.** The prompt gets the visitor's email masked; the brief's `buyer.email_masked` is always set by
   code; every string in the brief is passed through `PiiMask.Text` (emails, digit runs of 10+ digits) before storing
   and sending. Logs carry ids, counts and error type names only; never addresses, webhook URLs or brief text.
9. **Delivery.** Recipients come from the tenant's connected integrations: `email` with config `{"to": [...]}` (valid
   plain addresses, max 20, one message to all) and `slack` with `secret_ref` -> secret `{"webhook_url": ...}`.
   `IEmailSender` = `SmtpEmailSender` over `System.Net.Mail.SmtpClient` (`SMTP_URL`, Mailpit locally; no new
   dependency, enough for a relay); empty `SMTP_URL` disables email. `ISlackNotifier` = `SlackWebhookNotifier`: https,
   default port, no user info, host in `SLACK_WEBHOOK_HOSTS` (default `hooks.slack.com`), no redirects (SSRF guard).
   Email is an HTML template (`Delivery/Templates/brief-email.html`, all values HTML-encoded) plus plain text;
   Slack text escapes `& < >` so buyer words cannot become mentions or links. Each channel is best effort and
   counted; failures never block storing or `BriefReady`.
10. **BriefReady and idempotency.** Order: store, deliver, publish `BriefReady` (`demo.sessions`, `brief.ready`,
    `crm_targets` = connected hubspot/salesforce/zoho/freshsales). A redelivered `SessionCompleted` for a session
    that already has a brief only republishes `BriefReady` with the stored `brief_id` (Integrations de-duplicates on
    it); nothing is re-sent. A concurrent insert (unique `session_id`) stops the second run. A crash between storing
    and delivering loses that delivery (no outbox yet, as in ADR 0014).
11. **Metrics** on meter `DemoAgent.PostProcessing`: `brief_delay_ms` (session `ended_at` to brief stored and
    delivered; for the BriefDelay alert and the p95 <= 2 min target), `briefs_total` (source, attempts),
    `brief_deliveries_total` (channel, outcome). Alert rules are task 1.13.

## Assumptions
- The email integration's config shape `{"to": [...]}` and the Slack secret key `webhook_url` are defined here; the
  admin console (task 1.12+) must write them this way.
- Console links are `ADMIN_CONSOLE_URL/sessions/<id>`; `links.transcript`/`links.recording` hold object keys (Core.Api
  signs URLs, 03-api.md).

## Consequences
- p95 <= 2 min depends on the model: on this CPU-only machine a local 8B model was not measured (benchmark running);
  a hosted model or a GPU Ollama is expected to meet it. Measure `brief_delay_ms` once the stack runs.
- RabbitMQ is not available here; the consumer is covered through `MessageDispatcher` (ADR 0014) and the handler is
  unit-tested directly.
