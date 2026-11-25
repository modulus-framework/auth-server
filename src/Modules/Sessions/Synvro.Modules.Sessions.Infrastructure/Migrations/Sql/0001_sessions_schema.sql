-- Module 011 sessions and devices: schema `sessions` (first slice: server-side SSO sessions). Forward-only, runs as the migrator (owner) role.
-- The cookie token is 256 random bits; only its SHA-256 is stored. RLS with FORCE on app.organization_id (ADR-002); no DELETE for the app role (retention jobs prune later).

CREATE SCHEMA IF NOT EXISTS sessions;
GRANT USAGE ON SCHEMA sessions TO synvro_app, synvro_platform;

CREATE TABLE sessions.sessions (
  id                  uuid        PRIMARY KEY,
  organization_id     uuid        NOT NULL,
  user_id             uuid        NOT NULL,
  token_hash          bytea       NOT NULL CHECK (length(token_hash) = 32),
  created_at          timestamptz NOT NULL,
  auth_time           timestamptz NOT NULL,
  last_seen_at        timestamptz NOT NULL,
  absolute_expires_at timestamptz NOT NULL,
  amr                 text[]      NOT NULL DEFAULT ARRAY[]::text[],
  revoked_at          timestamptz NULL
);
CREATE UNIQUE INDEX ux_sessions_token ON sessions.sessions (organization_id, token_hash);
CREATE INDEX ix_sessions_user ON sessions.sessions (organization_id, user_id) WHERE revoked_at IS NULL;

ALTER TABLE sessions.sessions ENABLE ROW LEVEL SECURITY;
ALTER TABLE sessions.sessions FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON sessions.sessions TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON sessions.sessions TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE ON sessions.sessions TO synvro_app;
GRANT SELECT ON sessions.sessions TO synvro_platform;
