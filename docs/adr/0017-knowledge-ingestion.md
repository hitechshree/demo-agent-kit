# 0017: Knowledge ingestion and search (task 1.8)

Status: accepted (autonomous build; awaiting human review)
Date: 2026-12-15

## Context
Task 1.8 builds `DemoAgent.Ingestion` (crawl, parse, chunk, embed, store), `POST /v1/knowledge/search` in Core.Api and
the worker's `knowledge/rag_client.py`. The schema (02-database.md) already has `knowledge.sources`,
`knowledge.chunks` with `embedding vector(1536)`, an HNSW cosine index and a trigram GIN index. `.env.example` names
`ollama/bge-m3` (1024 dimensions) as the embedding model.

## Decisions
1. **Queue.** Core.Api's `IIngestionQueue` publishes the new contract message `IngestKnowledgeSource`
   (`messages/ingest_knowledge_source.json`: envelope + `tenant_id`, `source_id`) on the default exchange to the quorum
   queue `knowledge.ingest` (dead-letters to `demo.dead`), mandatory with confirms; a down broker or missing queue
   is 503 and the endpoint rolls its state back (as before). Without `RABBITMQ_URL` (local/dev/test only) ingest stays
   503. The tenant in the message is the admin's validated JWT tenant (hard rule 7). The Ingestion service consumes
   with prefetch 1 (new optional `prefetch` argument of `RabbitMqConsumer<T>`, default unchanged at 20) so queued
   jobs do not hit RabbitMQ's 30 min consumer timeout; a job is capped at 20 min.
2. **Idempotent jobs.** The job claims the source with `UPDATE ... SET status='ingesting' WHERE status IN
   ('pending','ingesting')`; a redelivered message for a finished source changes nothing, a crash mid-run is
   retried. Expected failures (fetch, parse, embedding, limits, timeout) set `error` with a short safe message;
   unexpected ones set a generic message (details only in logs). Only a database failure while recording the error
   is rethrown (in-process retry, then dead letter).
3. **Database access.** Plain Npgsql with the app role; every call is one transaction that sets `app.tenant_id`
   locally first, so RLS applies. No migration was needed. Re-ingest computes all chunks, embeds only chunks whose
   `content_hash` (sha256 of the text, unique per source) is new, then in one transaction locks the source row,
   deletes chunks no longer present, inserts new ones and sets `ready`, `chunk_count`, `last_ingested_at`. A source
   deleted meanwhile is skipped.
4. **Embeddings.** `IEmbeddingProvider` in `DemoAgent.Shared.Embeddings`, used by Ingestion and by Core.Api (query
   embedding). `EMBEDDING_MODEL` = `ollama/<model>` (OpenAI-compatible `/v1/embeddings` at `OLLAMA_BASE_URL`, no
   key), `openai/<model>` (needs `OPENAI_API_KEY`) or `fake/hash` (deterministic hashed bag of words; local/dev/test
   only, and the default there when unset; production refuses it). Batches of 16; every vector must have
   `EMBEDDING_DIM` entries.
5. **Vector size: 1536 column, 1024-d model, zero padding.** The column stays `vector(1536)` (also used by
   `core.playbooks.intent_embedding`, owned by other tasks). Vectors shorter than 1536 are stored zero-padded:
   padding changes neither dot products nor norms, so cosine distances equal those of the native vectors.
   `EMBEDDING_DIM` must be 1..1536. Recorded model: `ollama/bge-m3`, 1024 dimensions, multilingual (en and hi). A
   model change requires re-ingesting every source (the table does not record the model; open question).
6. **Search.** `POST /v1/knowledge/search` `{query (1-500 chars), top_k (1-8, default 5), app_id?}` returns
   `{results: [{chunk_id, source_id, doc_uri, doc_title, heading_path, text, language, score}]}`. Candidates are the
   union of the HNSW nearest neighbours (`hnsw.ef_search = 200` in the transaction) and pg_trgm `<%` matches
   (word-similarity threshold 0.5), each limited to `max(4*top_k, 20)`; the score is
   `0.7 * cosine similarity + 0.3 * word_similarity(query, text)`, so exact terms re-rank. Scope: sources of the app
   plus tenant-wide sources (no app); an admin without `app_id` searches all sources of the tenant.
7. **Callers.** One policy admits admin tokens (viewer and up) and worker JWTs (scheme `Worker`). The endpoint
   decides which by authenticating the Worker scheme itself, so an admin token carrying worker-looking claims gains
   nothing. Workers get their tenant and app from the token's session, which must still be open; an `app_id` in the
   body that differs is 403. Tenant never comes from the body.
8. **Crawling and SSRF.** Allowlist = the start URL's origin (scheme, host, port), then include globs (if any) and
   never exclude globs (`**` any, `*` no slash; a glob starting with `/` matches path and query, else the absolute
   URL). Sitemaps: urlset or sitemap index (up to 10 child sitemaps, same origin), XML without DTDs. Fetching: no
   proxy, no cookies, no automatic redirects (each hop re-checked against the scope and `UrlPolicy`, max 5),
   resolved addresses re-checked at connect time against `UrlPolicy.IsPublicAddress` (DNS rebinding), 15 s per
   request, 5 MB per page (counted after decompression), sequential requests, `max_pages` capped at 5000. Private
   and loopback addresses and plain http are allowed only in local/dev/test (the fixture app on 127.0.0.1).
   Blocked addresses also cover the IPv4 documentation, benchmarking and IETF ranges and IPv6 forms embedding IPv4
   (compatible, NAT64, 6to4, Teredo). A crawl stops after 200 MB in total (`IngestionLimits.MaxCrawlBytes`).
   `robots.txt` is not read: tenants register their own sites.
9. **Parsing.** AngleSharp 1.11.1 (MIT) for HTML (main/article/body; scripts, styles, nav, header, footer, aside,
   forms dropped), PdfPig 0.1.16 (Apache-2.0) one section per page, DocumentFormat.OpenXml 3.5.1 (MIT) for docx
   (Heading1-6/Title styles) and pptx (one section per slide, title placeholder as heading, notes included; parts over
   20 M characters refused), packages over 2000 entries or 100 MB declared uncompressed size refused before opening;
   HTML nesting deeper than 256 elements is skipped, own parsers for Markdown (ATX headings, fences ignored) and text. Pgvector 0.3.2 (MIT).
   Text per document is capped at 2 M characters, chunks per source at 5000, uploads at 50 MB. Extracted text is
   untrusted (hard rule 5): it is only stored; the worker wraps chunks in `<untrusted_doc>`.
10. **Chunking.** Chunks never cross a heading; within a section, paragraphs and sentences are packed to about 500
    tokens and each next chunk repeats the last ~50 tokens. Tokens are estimated (one per started 4 characters of a
    word) so chunking does not depend on the embedding model. What is embedded is
    `doc title > heading path` + newline + text; what is stored and hashed is the text.
11. **Language tag** by script: mostly Devanagari is `hi`, mostly Latin is `en`, else none (the supported voice
    languages are en and hi). Latin-script languages other than English are tagged `en` (assumption).
12. **Code moved to Shared.** `UrlPolicy` (now `DemoAgent.Shared.Security`) and `IObjectStore`/`FileObjectStore`
    (now `DemoAgent.Shared.Storage`) are used by both services. Core.Api and the test projects get global usings, so
    code that still says `using DemoAgent.Core.Api.Services;` keeps compiling. Compose shares the `objectdata` volume
    (`/data/objects`) between core-api and ingestion (read-only there).

## Consequences
- Tests: parser, chunker, crawler, sitemap, fetcher (real loopback server), job and setup unit tests; Npgsql store,
  RLS and search end to end on PostgreSQL. A `LIVE_TESTS=1` smoke test checks bge-m3 through local Ollama (1024
  dimensions; English and Hindi queries rank the pricing passage first). RabbitMQ delivery itself is not tested here
  (no broker); the handler is tested directly.
- Binary sample documents (pdf, docx, pptx) are built in code by the tests; text samples are in `apps/control-plane/tests/data/knowledge`.
- Open questions: record the embedding model per chunk so a model change can be detected; a sweeper for sources left
  `ingesting` whose message was dead-lettered; object storage adapter (MinIO/S3) so Ingestion can run outside dev.
