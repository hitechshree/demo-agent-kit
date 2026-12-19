-- 0006: slide decks for meetings (task 2.4, ADR 0032; docs/build/04-worker.md section 12.5). Owned by Core.Api (upload,
-- worker reads) and DemoAgent.Ingestion (rendering). Renumber
-- at merge if needed.
-- A deck is a PDF or PPTX upload rendered to 1280x720 PNG slides (object store keys, never URLs) with the slide text and
-- speaker notes the agent narrates from. Text and notes are untrusted document text (hard rule 5).
CREATE TABLE knowledge.decks (
  id uuid PRIMARY KEY,
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  app_id uuid,
  title text NOT NULL CHECK (length(title) BETWEEN 1 AND 300),
  source_key text NOT NULL CHECK (length(source_key) BETWEEN 1 AND 500),
  source_type text NOT NULL CHECK (source_type IN ('pdf','pptx')),
  status text NOT NULL DEFAULT 'pending' CHECK (status IN ('pending','rendering','ready','error')),
  slide_count int NOT NULL DEFAULT 0 CHECK (slide_count >= 0),
  last_error text CHECK (length(last_error) <= 300),
  created_at timestamptz NOT NULL DEFAULT now(),
  rendered_at timestamptz,
  UNIQUE (tenant_id, id),
  FOREIGN KEY (tenant_id, app_id) REFERENCES core.target_apps(tenant_id, id) ON DELETE SET NULL (app_id)
);
CREATE INDEX decks_tenant_app ON knowledge.decks(tenant_id, app_id);

CREATE TABLE knowledge.deck_slides (
  tenant_id uuid NOT NULL REFERENCES core.tenants(id),
  deck_id uuid NOT NULL,
  slide_index int NOT NULL CHECK (slide_index >= 0),
  image_key text NOT NULL CHECK (length(image_key) BETWEEN 1 AND 500),
  title text CHECK (length(title) <= 300),
  text text NOT NULL DEFAULT '' CHECK (length(text) <= 20000),
  notes text NOT NULL DEFAULT '' CHECK (length(notes) <= 20000),
  PRIMARY KEY (deck_id, slide_index),
  FOREIGN KEY (tenant_id, deck_id) REFERENCES knowledge.decks(tenant_id, id) ON DELETE CASCADE
);
CREATE INDEX deck_slides_tenant_deck ON knowledge.deck_slides(tenant_id, deck_id);

-- Persona option "start meetings with slides N..M": {"deck_id": "<uuid>", "from_slide": N, "to_slide": M}, 1-based and
-- inclusive as the admin sees them; the worker converts to 0-based slide_index. NULL = start with the product.
ALTER TABLE core.personas
  ADD COLUMN meeting_slides jsonb CHECK (meeting_slides IS NULL OR jsonb_typeof(meeting_slides) = 'object');

-- ===== row-level security (02-database.md section 2) =====
DO $rls$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['knowledge.decks', 'knowledge.deck_slides'] LOOP
    EXECUTE format('ALTER TABLE %s ENABLE ROW LEVEL SECURITY', t);
    EXECUTE format('ALTER TABLE %s FORCE ROW LEVEL SECURITY', t);
    EXECUTE format($p$CREATE POLICY tenant_isolation ON %s
      USING (tenant_id = current_setting('app.tenant_id')::uuid)
      WITH CHECK (tenant_id = current_setting('app.tenant_id')::uuid)$p$, t);
  END LOOP;
END
$rls$;
