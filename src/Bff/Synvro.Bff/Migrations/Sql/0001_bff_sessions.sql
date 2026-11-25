-- Backend-for-frontend of the Identity Console (FR-CON-001, ADR-007): schema `bff`. Forward-only, runs as the migrator (owner) role.
-- The cookie holds 256 random bits; only their SHA-256 is stored. Tokens and the antiforgery token are sealed by the host (AES-256-GCM, bound to the row).
-- RLS with FORCE on app.organization_id (ADR-002). The app role may delete: an ended session must not keep tokens.

CREATE SCHEMA IF NOT EXISTS bff;
GRANT USAGE ON SCHEMA bff TO synvro_app;

CREATE TABLE bff.sessions (
  id_hash         bytea       PRIMARY KEY CHECK (length(id_hash) = 32),
  organization_id uuid        NOT NULL,
  payload         bytea       NOT NULL,
  created_at      timestamptz NOT NULL,
  expires_at      timestamptz NOT NULL
);
CREATE INDEX ix_bff_sessions_expiry ON bff.sessions (organization_id, expires_at);

ALTER TABLE bff.sessions ENABLE ROW LEVEL SECURITY;
ALTER TABLE bff.sessions FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON bff.sessions TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
GRANT SELECT, INSERT, DELETE ON bff.sessions TO synvro_app;
