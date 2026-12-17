# 0037: Sarvam AI adapters in the control plane (document reading, embeddings, brief LLM)

Status: accepted (autonomous build; awaiting human review)
Date: 2026-12-16

## Context
The user asked for Sarvam AI support in the .NET control plane: Sarvam Vision ("Document AI") to read scanned and
Indian-language documents for RAG, Sarvam embeddings, and Sarvam's chat model for briefs. No Sarvam key exists, so
everything is built against the public API reference (docs.sarvam.ai, `.md` pages read 2026-12-16) and tested with
fake HTTP servers (hard rule 11). Prior decisions: ingestion ADR 0017, post-processing ADR 0019.

API facts used (from the docs): one key in the `api-subscription-key` header (V2 chat also takes `Authorization:
Bearer`); HTTP 402 = no credits. Document AI parse: `POST /doc-ai/v1/job/parse` (multipart `file`, `language`
BCP-47, `output_format=md`; `Idempotency-Key` header supported) returns `job_id`; `GET /doc-ai/v1/job/{id}/status`
(`pending`, `running`, terminal `completed`, `partially_completed`, `failed`, `rejected`; `usage.pages_total`);
`GET /doc-ai/v1/job/{id}/download-url` returns a pre-signed `url` to a ZIP with `manifest.json`,
`<file>/<file>.md` and `<file>/metadata/page_NNN.json`. Max 20 pages per parse job, 100 MiB per file; pdf, png,
jpg, tiff, docx, zip accepted; 429 carries `Retry-After`; results retained 8 days. Embeddings: `embeddinggemma-2`
on OpenAI-compatible `POST /v2/embeddings`, 768-dimension unit vectors, task prefixes not added by the API
(`task: search result | query: ` for queries, `title: none | text: ` for passages), 8,192 estimated tokens per input,
`dimensions` unsupported. Chat: `POST /v2/chat/completions`, OpenAI-compatible; `sarvam-105b` thinks by default
(`reasoning_effort: null` turns it off; reasoning tokens are billed and count against `max_tokens`).

## Decisions
1. **Retries: Polly.Core 8.9.1** (BSD-3, already in the stack table) in `DemoAgent.Shared.Http.TransientHttpRetry`:
   exponential backoff with jitter on connection errors, per-attempt timeouts and 408/429/500/502/503/504; a
   `Retry-After` up to 30 s is honoured. 402, 401/403, 400 and every other status fail at once. Each attempt builds
   a fresh request. Existing ollama/openai adapters keep their previous behaviour (no retries) except the brief LLM
   client, which now retries for every provider (`BRIEF_LLM_MAX_RETRIES`, default 2).
2. **Embeddings** (`EMBEDDING_MODEL=sarvam/embeddinggemma-2`, `EMBEDDING_DIM=768` enforced at startup):
   `SarvamEmbeddingProvider` wraps the existing OpenAI-shaped provider (now configurable path and key header).
   `IEmbeddingProvider` gains `EmbedAsync(texts, EmbeddingPurpose, ct)` as a default interface method (other
   providers ignore the purpose); Ingestion embeds `Document`, Core.Api search embeds `Query`, so the Sarvam model
   gets its task prefixes. Vectors keep the 1536-column zero-padding convention (ADR 0017). Inputs are cut at 20,000
   characters (chunks are ~500 tokens). **Switching EMBEDDING_MODEL (to or from Sarvam) requires re-ingesting every
   knowledge source**: vectors of different models are not comparable and the table does not record the model.
3. **Brief LLM** (`LLM_STRONG_MODEL=sarvam/sarvam-105b`): `LlmEndpoint` maps `sarvam/` to
   `SARVAM_BASE_URL/v2/` with Bearer auth; the request adds `reasoning_effort: null` for Sarvam (the brief needs no
   reasoning; saves cost and keeps the 2,000-token budget for the answer); JSON mode stays on. 402 becomes a
   non-retryable `LlmException` (`Retryable=false`, `StatusCode=402`, message "no credits left"), after which the
   facts-only fallback brief is stored as before (ADR 0019). The brief prompt is unchanged (it is verified verbatim
   against 05-prompts.md); it already passes the session language, which Sarvam-105B writes in.
4. **Document reading** (`DOC_PARSER_PROVIDER=local|sarvam`, default `local`). New `IDocumentParser` used by
   `DocumentCollector` for uploaded files: `LocalDocumentParser` (the ADR 0017 parsers) or `RoutingDocumentParser`:
   - images (png, jpg/jpeg, tif/tiff; now accepted by `POST /v1/knowledge/upload`) always go to Sarvam;
   - a PDF is read locally first and goes to Sarvam only if it averages fewer than `DOC_PARSER_MIN_CHARS_PER_PAGE`
     (100) characters per page (a scan) or its text is at least `DOC_PARSER_NON_LATIN_PERCENT` (30 %) non-Latin
     (Indic PDF fonts often extract garbled); docx, pptx, md, txt and crawled pages always stay local;
   - language: `SARVAM_DOC_LANGUAGE`, else the dominant script of the local text (Latin `en-IN`, Devanagari
     `hi-IN`, Bengali `bn-IN`, Gurmukhi `pa-IN`, Gujarati `gu-IN`, Odia `od-IN`, Tamil `ta-IN`, Telugu `te-IN`,
     Kannada `kn-IN`, Malayalam `ml-IN`, Arabic script `ur-IN`), else omitted (Sarvam's Indic default);
   - PDFs over 20 pages are cut into 20-page PDFs (PdfPig `PdfDocumentBuilder.AddPage`) and sent as sequential jobs;
   - job flow: submit with an `Idempotency-Key` (a retried submit cannot create a second job), poll status from 2 s
     growing by half to 15 s, stop after `SARVAM_DOC_TIMEOUT_SECONDS` (600) per job, all within the ingestion job's
     20-minute cap (ADR 0017); `failed`/`rejected` are errors, `partially_completed` is accepted;
   - the result ZIP is downloaded through the crawler's `IResourceFetcher` (no API key on that request, https only,
     redirects restricted to the same host, private addresses refused at connect time, 5 MB cap) and read with
     zip-bomb limits (500 entries, 50 MB declared and counted); only the primary `.md` files are used (metadata
     ignored); HTML table tags are dropped and entities decoded; the Markdown goes through the existing Markdown
     parser and chunker. Document text stays untrusted (hard rule 5);
   - if Sarvam is skipped or fails (page caps, 402, timeout, empty output), the local text is kept when there is any;
     otherwise the source gets a safe `last_error`.
5. **Cost caps** (₹0.50 per page): `SARVAM_DOC_MAX_PAGES_PER_FILE` (100) and `SARVAM_DOC_MONTHLY_PAGE_CAP` (1000
   pages per tenant per UTC calendar month; 0 disables). Usage is the new column `core.usage_monthly.doc_parse_pages`
   (migration `20261216130000_DocParseUsage`, SQL `0007_doc_parse_usage`, renumbered at merge; the table already has RLS and app-role grants; Core.Api maps
   it read-only as `UsageMonthly.DocParsePages` so the EF model matches the schema). Pages are reserved before sending with one conditional upsert (concurrent jobs cannot pass
   the cap together); when Sarvam reports more billed pages than reserved, the difference is added. Reserved pages are
   not returned when a job fails (Sarvam may bill partial work). Images count as 1 page when reserving (a multi-page
   TIFF is corrected from Sarvam's reported count afterwards).
6. **Secrets and logs.** `SARVAM_API_KEY` is read from the environment only (Options classes), sent per request (never
   as a default header of a client that talks to other hosts), and never appears in exceptions, `ToString()` of
   settings records, logs or `last_error`. Logs carry tenant ids, page counts, job ids and states only.

## Assumptions
- Sarvam's docs are the only source; status/response field names (`job_id`, `status`, `usage.pages_total`, `url`) and
  the ZIP layout are as documented on 2026-12-16 and untested against the live API.
- The monthly cap is one value for all tenants (env var); a per-tenant override (e.g. on `core.tenants`) is left open.
- Sarvam retains documents for 8 days (capabilities endpoint per the docs); its training/data-use policy for customer
  documents was not confirmed.

## Consequences
- Tests: fake-HTTP unit tests for retry classification, embeddings, chat, the job flow (submit/poll/download, 402,
  4xx hints, failed/rejected, timeout, bad links, idempotent retry), ZIP limits, routing rules, caps and setup; an
  end-to-end ingestion of an uploaded image with a fake Sarvam client; PostgreSQL tests for the usage store (cap,
  concurrency) and migration up/down. Live smoke tests (`Category=Live`) run only with `LIVE_TESTS=1` and
  `SARVAM_API_KEY`.
- Open questions: per-tenant cap override and an admin view of `doc_parse_pages`; record the embedding model per
  chunk (ADR 0017) before mixing providers; whether to also send docx with Indian-language text to Sarvam.
