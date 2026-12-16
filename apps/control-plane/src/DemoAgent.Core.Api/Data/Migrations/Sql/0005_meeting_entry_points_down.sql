-- Reverts 0005 (meeting entry points).
DROP TABLE IF EXISTS meetings.bot_status_subscriptions;
DROP TABLE IF EXISTS meetings.entry_settings;
DROP TABLE IF EXISTS meetings.calendar_events;
ALTER TABLE meetings.calendar_connections
  DROP CONSTRAINT IF EXISTS calendar_connections_app,
  DROP CONSTRAINT IF EXISTS calendar_connections_user_provider,
  DROP COLUMN IF EXISTS last_error,
  DROP COLUMN IF EXISTS last_synced_at,
  DROP COLUMN IF EXISTS status,
  DROP COLUMN IF EXISTS app_id;
DROP INDEX IF EXISTS meetings.meeting_bots_tenant_created;
ALTER TABLE meetings.meeting_bots DROP COLUMN IF EXISTS title, DROP COLUMN IF EXISTS source;
