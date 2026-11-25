-- Module 000 foundation: shared schemas, database roles, transactional outbox and consumed-event bookkeeping.
-- Baseline per docs/architecture/spikes/S3-plan.md; the RLS policy text is confirmed by spike S3 and may be amended by a later migration.
-- Runs as the migrator role (the owner). Role passwords come from session settings set by the runner; they are never in this file.

CREATE SCHEMA IF NOT EXISTS core;
CREATE SCHEMA IF NOT EXISTS quartz;

DO $$
DECLARE
  app_pw text := current_setting('synvro.app_password', true);
  ret_pw text := current_setting('synvro.retention_password', true);
  plat_pw text := current_setting('synvro.platform_password', true);
BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'synvro_app') THEN
    EXECUTE format('CREATE ROLE synvro_app LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE PASSWORD %L', coalesce(nullif(app_pw, ''), 'change-me'));
  END IF;
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'synvro_retention') THEN
    EXECUTE format('CREATE ROLE synvro_retention LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE PASSWORD %L', coalesce(nullif(ret_pw, ''), 'change-me'));
  END IF;
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'synvro_platform') THEN
    -- Used only by PlatformScope (SET LOCAL ROLE); not a login role and never BYPASSRLS.
    CREATE ROLE synvro_platform NOLOGIN NOSUPERUSER NOBYPASSRLS;
  END IF;
END
$$;

GRANT synvro_platform TO synvro_app WITH INHERIT FALSE, SET TRUE;
GRANT USAGE ON SCHEMA core, quartz TO synvro_app;
GRANT USAGE ON SCHEMA core TO synvro_retention, synvro_platform;
GRANT SELECT ON core.schema_migrations TO synvro_app;

CREATE TABLE IF NOT EXISTS core.outbox_messages (
  id              uuid        PRIMARY KEY,
  organization_id        uuid        NULL,
  type            text        NOT NULL,
  payload         jsonb       NOT NULL,
  correlation_id  text        NOT NULL,
  state           text        NOT NULL DEFAULT 'Pending' CHECK (state IN ('Pending', 'Dispatched', 'DeadLettered')),
  attempts        integer     NOT NULL DEFAULT 0,
  available_at    timestamptz NOT NULL DEFAULT now(),
  dispatched_at   timestamptz NULL,
  last_error      text        NULL,
  created_at      timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_outbox_dispatch ON core.outbox_messages (state, available_at);
CREATE INDEX IF NOT EXISTS ix_outbox_organization ON core.outbox_messages (organization_id, created_at);

CREATE TABLE IF NOT EXISTS core.consumed_events (
  consumer     text        NOT NULL,
  event_id     uuid        NOT NULL,
  consumed_at  timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (consumer, event_id)
);

ALTER TABLE core.outbox_messages ENABLE ROW LEVEL SECURITY;
ALTER TABLE core.outbox_messages FORCE ROW LEVEL SECURITY;
-- Organization rows are visible and writable only inside their organization; platform events (organization_id NULL) only through PlatformScope.
CREATE POLICY organization_isolation ON core.outbox_messages TO synvro_app
  USING      (organization_id IS NOT NULL AND organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id IS NOT NULL AND organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON core.outbox_messages TO synvro_platform USING (true) WITH CHECK (true);

GRANT SELECT, INSERT, UPDATE ON core.outbox_messages TO synvro_app, synvro_platform;
GRANT SELECT, INSERT, DELETE ON core.consumed_events TO synvro_app, synvro_platform;
GRANT DELETE ON core.outbox_messages TO synvro_retention;
GRANT SELECT ON core.outbox_messages TO synvro_retention;
