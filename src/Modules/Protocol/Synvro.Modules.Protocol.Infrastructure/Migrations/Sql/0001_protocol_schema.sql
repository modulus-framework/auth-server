-- Module 007 protocol: schema `protocol`, first slice: single-use enforcement of authorization codes. Forward-only, runs as the migrator (owner) role.
-- A code (or later a refresh token) is recorded the first time it is redeemed; a second redemption finds the row and is refused. RLS with FORCE on app.organization_id (ADR-002).
-- Rows are only needed until the token would have expired anyway; the pruning job (FR-OID-008) deletes them with the retention role.

CREATE SCHEMA IF NOT EXISTS protocol;
GRANT USAGE ON SCHEMA protocol TO synvro_app, synvro_platform;

CREATE TABLE protocol.consumed_tokens (
  organization_id  uuid        NOT NULL,
  token_id         text        NOT NULL CHECK (length(token_id) BETWEEN 1 AND 256),
  consumed_at      timestamptz NOT NULL DEFAULT now(),
  expires_at       timestamptz NOT NULL,
  PRIMARY KEY (organization_id, token_id)
);
CREATE INDEX ix_consumed_tokens_expiry ON protocol.consumed_tokens (expires_at);

ALTER TABLE protocol.consumed_tokens ENABLE ROW LEVEL SECURITY;
ALTER TABLE protocol.consumed_tokens FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON protocol.consumed_tokens TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON protocol.consumed_tokens TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT ON protocol.consumed_tokens TO synvro_app;
GRANT SELECT ON protocol.consumed_tokens TO synvro_platform;
