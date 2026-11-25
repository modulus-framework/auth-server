-- Idempotency records of commands that take an Idempotency-Key (FR-FND-006): the stored response of the first successful request, replayed for an identical repeat.
-- One row per (organization, key). The response holds what the API already returned to the caller (ids and non-secret fields; a command whose response carries a secret must not be idempotent).
CREATE TABLE IF NOT EXISTS core.idempotency_keys (
  organization_id  uuid        NOT NULL,
  key              text        NOT NULL CHECK (length(key) BETWEEN 1 AND 255),
  request_hash     text        NOT NULL,
  response_type    text        NOT NULL,
  response         jsonb       NOT NULL,
  created_at       timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (organization_id, key)
);
CREATE INDEX IF NOT EXISTS ix_idempotency_created ON core.idempotency_keys (created_at);

ALTER TABLE core.idempotency_keys ENABLE ROW LEVEL SECURITY;
ALTER TABLE core.idempotency_keys FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON core.idempotency_keys TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON core.idempotency_keys TO synvro_platform USING (true) WITH CHECK (true);

GRANT SELECT, INSERT ON core.idempotency_keys TO synvro_app, synvro_platform;
GRANT SELECT, DELETE ON core.idempotency_keys TO synvro_retention;
