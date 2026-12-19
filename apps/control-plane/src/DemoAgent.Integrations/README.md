# apps/control-plane/src/DemoAgent.Integrations

**Purpose:** CRM sync (HubSpot, Salesforce, Zoho CRM, Freshsales) on `BriefReady`, the CRM OAuth callback, and
signed outbound webhooks with retries and SSRF protection (ADR 0026). Email and Slack brief delivery live in
PostProcessing (ADR 0019). Admin endpoints (`/v1/integrations`, `/v1/webhooks`, delivery log) are in Core.Api.

**How to run:** `dotnet run --project apps/control-plane/src/DemoAgent.Integrations` with `POSTGRES_CONNECTION`,
`POSTGRES_OPS_CONNECTION`, `SECRET_STORE_PATH` and (outside dev) `RABBITMQ_URL`. `CRM_CONNECTORS=fake` (default)
needs no vendor account: `POST /v1/integrations/hubspot/install` returns a URL that lands directly on the callback.

**How to test:** `make test` (unit tests in `tests/DemoAgent.UnitTests/Integrations`, recorded vendor request shapes,
no network); integration tests in `tests/DemoAgent.IntegrationTests/Integrations` and `Api/IntegrationApiTests.cs`
need local PostgreSQL.
