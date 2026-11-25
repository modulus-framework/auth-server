-- Module 003 notifications: schema `notify` (deliveries, email settings). Forward-only, runs as the migrator (owner) role.
-- Templates come with FR-NTF-003. The recipient address lives only in payload_enc until sent (FR-NTF-004).

CREATE SCHEMA IF NOT EXISTS notify;
GRANT USAGE ON SCHEMA notify TO synvro_app, synvro_platform;

CREATE TABLE notify.email_settings (
  organization_id uuid PRIMARY KEY,
  host            text    NOT NULL,
  port            integer NOT NULL CHECK (port BETWEEN 1 AND 65535),
  security        text    NOT NULL CHECK (security IN ('none', 'starttls', 'tls')),
  username        text    NULL,
  password_ref    text    NULL,
  from_address    text    NOT NULL,
  from_name       text    NULL,
  enabled         boolean NOT NULL DEFAULT true
);

CREATE TABLE notify.deliveries (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  template_key    text        NOT NULL,
  locale          text        NOT NULL,
  recipient_hash  bytea       NOT NULL,
  payload_enc     bytea       NULL,
  dedupe_key      text        NOT NULL,
  status          text        NOT NULL CHECK (status IN ('Queued', 'Sent', 'Failed', 'DeadLettered')),
  attempts        integer     NOT NULL DEFAULT 0 CHECK (attempts BETWEEN 0 AND 8),
  next_attempt_at timestamptz NULL,
  error           text        NULL,
  created_at      timestamptz NOT NULL,
  sent_at         timestamptz NULL
);
CREATE UNIQUE INDEX ux_deliveries_dedupe ON notify.deliveries (organization_id, template_key, recipient_hash, dedupe_key);
CREATE INDEX ix_deliveries_due ON notify.deliveries (organization_id, status, next_attempt_at);

ALTER TABLE notify.email_settings ENABLE ROW LEVEL SECURITY;
ALTER TABLE notify.email_settings FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON notify.email_settings TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON notify.email_settings TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE ON notify.email_settings TO synvro_app;
GRANT SELECT ON notify.email_settings TO synvro_platform;

ALTER TABLE notify.deliveries ENABLE ROW LEVEL SECURITY;
ALTER TABLE notify.deliveries FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON notify.deliveries TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON notify.deliveries TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE ON notify.deliveries TO synvro_app;
GRANT SELECT ON notify.deliveries TO synvro_platform;
