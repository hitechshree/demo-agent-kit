# apps/control-plane/src/DemoAgent.Ingestion

**Purpose:** Crawling, parsing, chunking, embedding (task 1.8, ADR 0017). Consumes `knowledge.ingest`
(`IngestKnowledgeSource` from Core.Api), reads a website, sitemap or uploaded file (pdf, docx, pptx, md, txt), chunks
it by heading (~500 tokens, 50 overlap), embeds new chunks and replaces the source's chunks in `knowledge.chunks`.

**Needs:** `POSTGRES_CONNECTION` (app role), `RABBITMQ_URL`, `EMBEDDING_MODEL` / `EMBEDDING_DIM` (+ `OLLAMA_BASE_URL`),
`OBJECT_STORE_PATH` (local/dev/test file store shared with Core.Api).

**How to run:** `dotnet run --project apps/control-plane/src/DemoAgent.Ingestion`

**How to test:** `DemoAgent.UnitTests/Ingestion` and `DemoAgent.IntegrationTests/Api/KnowledgeSearchApiTests.cs`.
