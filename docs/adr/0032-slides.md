# 0032: Slide decks for meetings (task 2.4)

- Status: accepted (autonomous build; awaiting human review)
- Date: 2026-12-16

## Context
Task 2.4: an admin uploads a deck (PDF or PPTX); it is rendered to 1280x720 PNG slides with text and speaker notes;
the agent shows slides on the stage page with the `present_slides(deck_id, slide_index)` tool (01-contracts.md,
04-worker.md 12.5) and narrates them; a persona can "start meetings with slides N..M". The stage page already has
slide mode (task 2.2, ADR 0025) and only accepts same-origin slide URLs. LibreOffice is not installed on the build
machine and cannot be installed there.

## Decisions
1. **Storage.** New tables `knowledge.decks` and `knowledge.deck_slides` (RLS `tenant_isolation`, composite FKs on
   `(tenant_id, id)`), plus `core.personas.meeting_slides jsonb` (`{deck_id, from_slide, to_slide}`, 1-based
   inclusive as the admin sees it; at most 30 slides). Migration `20261216120000_Slides`, SQL
   `0006_slides_up.sql` / `0006_slides_down.sql` (renumbered from 0005 at merge; 0005 is explore_jobs). Slide images are
   object-store keys (`DeckKeys`), never URLs, in the database.
2. **API (Core.Api).** `GET/POST /v1/decks` (multipart upload, max 50 MB, `.pdf`/`.pptx` by extension and magic
   bytes), `GET/DELETE /v1/decks/{id}`, `POST /v1/decks/{id}/render`. Upload stores the file and publishes the new
   `RenderDeck` message (queue `slides.render`, dead-letters to `demo.dead`). Worker reads its decks with its worker
   JWT: `GET /internal/v1/worker/decks[/{id}]` (only the session app's decks and tenant-wide decks, 409 after the
   session ended).
3. **Rendering (Ingestion), behind interfaces with fakes in tests.** `IDocumentConverter` converts PPTX to PDF;
   the production adapter `SofficeDocumentConverter` runs `soffice --headless --convert-to pdf` with no shell, a
   fresh temp directory and LibreOffice profile per job, and a 3-minute kill timeout (`SOFFICE_PATH`). Only the
   Ingestion image installs LibreOffice (`INSTALL_LIBREOFFICE=1` build arg). Without it, PPTX decks end in `error`
   with "upload the deck as a PDF"; PDF decks never need it. `ISlideRenderer` (`PdfiumSlideRenderer`, PDFtoImage
   6.0.0 / PDFium, native binaries from NuGet) renders each page aspect-fit and centred on a black 1280x720 PNG.
   Text: PdfPig for PDF pages (first line = title); PPTX title, body and notes-page text from OpenXml. Limits:
   200 slides, 100 MB PDF, 20 000 chars text/notes per slide, 20-minute job timeout. Slide rows are swapped and
   the deck set `ready` in one transaction; failures set `error` with a safe message.
4. **Same-origin slide URLs via signed tokens.** The stage page loads slides with a plain `<img>` (no auth
   header) and its CSP is `img-src 'self'`. Core.Api issues relative URLs
   `/v1/slides/{tenant}.{deck}.{index}.{expires}.{hmac}` (HMAC-SHA256, `SLIDE_URL_SIGNING_KEY`, 3 h lifetime);
   the Gateway routes `GET /v1/slides/{**rest}` anonymously to Core.Api, which verifies the token, sets the
   tenant from it (a server-signed claim, hard rule 7) and streams the PNG. Every failure is a bare 404.
5. **Worker.** `tools/present_slides.py`: `SlidePresenter` publishes `{type:"slide", deck_id, slide_index, url,
   slide_count, next_url}` (or `slide_index: -1` for the product) on the `stage` data topic via
   `LiveKitRunner.publish`, and returns the slide's notes and text in `<untrusted_doc>` (hard rule 5) as
   `narration_source`. Meeting channel only (guardrails already list it). `meeting/slides.py`
   `present_opening_slides` shows slides N..M of the persona option, stops early when asked, and always returns to
   the product. `knowledge/deck_client.py` reads decks from Core.Api.
6. **Stage page extras (backward compatible).** Optional `slide_count` (shows a "3 / 12" counter) and `next_url`
   (preloaded image); bad values are dropped, never invalidating the message.

## Assumptions / open questions
- Calling `present_opening_slides` at meeting start and registering `PresentSlides` in the meeting-mode tool
  dispatch belongs to the meeting loop (task 2.3); this task provides the functions and the route helper.
- Admin console deck upload UI is not part of this task (API only).
- LibreOffice conversion and PDFium native loading in the Linux container are untested here (no Docker).
