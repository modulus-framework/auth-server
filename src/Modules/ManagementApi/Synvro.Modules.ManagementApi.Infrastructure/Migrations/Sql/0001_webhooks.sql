-- Module 016 management API: schema `api`, outbound webhooks and their deliveries (FR-API-005). Forward-only, runs as the migrator (owner) role.
-- RLS with FORCE on app.organization_id (ADR-002). The signing secret itself is in OpenBao; only its reference is kept here.

CREATE SCHEMA IF NOT EXISTS api;
GRANT USAGE ON SCHEMA api TO synvro_app, synvro_platform, synvro_eraser;

CREATE TABLE api.webhooks (
  id                uuid        PRIMARY KEY,
  organization_id   uuid        NOT NULL,
  url               text        NOT NULL,
  subscribed_events text[]      NOT NULL CHECK (cardinality(subscribed_events) > 0),
  secret_ref        text        NOT NULL,
  enabled           boolean     NOT NULL DEFAULT true,
  created_at        timestamptz NOT NULL DEFAULT now(),
  updated_at        timestamptz NOT NULL DEFAULT now(),
  row_version       integer     NOT NULL DEFAULT 1,
  UNIQUE (organization_id, id)
);
CREATE INDEX ix_webhooks_enabled ON api.webhooks (organization_id, enabled);

-- The key with organization_id keeps a delivery from hanging on another organization's webhook: foreign keys are not subject to RLS.
CREATE TABLE api.webhook_deliveries (
  id               uuid        PRIMARY KEY,
  organization_id  uuid        NOT NULL,
  webhook_id       uuid        NOT NULL,
  event_id         uuid        NOT NULL,
  status           text        NOT NULL CHECK (status IN ('Queued', 'Delivered', 'Failed', 'DeadLettered')),
  attempts         integer     NOT NULL DEFAULT 0 CHECK (attempts >= 0),
  next_attempt_at  timestamptz NULL,
  last_status_code integer     NULL,
  last_error       text        NULL,
  created_at       timestamptz NOT NULL DEFAULT now(),
  FOREIGN KEY (organization_id, webhook_id) REFERENCES api.webhooks (organization_id, id) ON DELETE CASCADE
);
CREATE INDEX ix_webhook_deliveries_webhook ON api.webhook_deliveries (organization_id, webhook_id, created_at DESC);
CREATE INDEX ix_webhook_deliveries_due ON api.webhook_deliveries (status, next_attempt_at);

GRANT SELECT, INSERT, UPDATE, DELETE ON api.webhooks TO synvro_app;
GRANT SELECT, INSERT, UPDATE ON api.webhook_deliveries TO synvro_app;
GRANT SELECT ON api.webhooks, api.webhook_deliveries TO synvro_platform;

ALTER TABLE api.webhooks ENABLE ROW LEVEL SECURITY;
ALTER TABLE api.webhooks FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON api.webhooks TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON api.webhooks TO synvro_platform USING (true) WITH CHECK (true);

-- FR-RLM-010: the erasing role may delete the rows of an organization whose erasure has started, and read only what it chooses them by.
CREATE POLICY erasing ON api.webhooks TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON api.webhooks TO synvro_eraser;

-- FR-RLM-010 (AS-RLM-36): from the start of an organization's erasure no row of it is created.
CREATE POLICY no_new_data ON api.webhooks AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

ALTER TABLE api.webhook_deliveries ENABLE ROW LEVEL SECURITY;
ALTER TABLE api.webhook_deliveries FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON api.webhook_deliveries TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON api.webhook_deliveries TO synvro_platform USING (true) WITH CHECK (true);

-- FR-RLM-010: the erasing role may delete the rows of an organization whose erasure has started, and read only what it chooses them by.
CREATE POLICY erasing ON api.webhook_deliveries TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON api.webhook_deliveries TO synvro_eraser;

-- FR-RLM-010 (AS-RLM-36): from the start of an organization's erasure no row of it is created.
CREATE POLICY no_new_data ON api.webhook_deliveries AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
