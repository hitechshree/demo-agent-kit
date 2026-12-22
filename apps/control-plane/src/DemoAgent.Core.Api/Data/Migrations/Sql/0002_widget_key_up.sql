-- 0002: publishable widget key per tenant (03-api.md section 1; the spec DDL has no column for it, ADR 0012).
-- Keys are public (embedded in tenants' web pages). They are resolved before a tenant is known, through the ops role
-- (WidgetKeyResolver), because FORCE ROW LEVEL SECURITY applies to every non-BYPASSRLS role, the owner included.
-- Services cannot change a key: the app role's column grants on core.tenants do not include it.
ALTER TABLE core.tenants
  ADD COLUMN widget_key text UNIQUE CHECK (widget_key ~ '^pk_(live|test|local)_[A-Za-z0-9]{16,64}$');
