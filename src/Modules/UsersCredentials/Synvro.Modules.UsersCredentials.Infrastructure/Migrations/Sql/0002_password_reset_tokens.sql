-- FR-USR-003: password reset tokens. Only the SHA-256 of the token is stored (the token itself exists only in the emailed link); single use, 1 hour.
CREATE TABLE users.password_reset_tokens (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  user_id         uuid        NOT NULL REFERENCES users.users (id),
  token_hash      bytea       NOT NULL,
  created_at      timestamptz NOT NULL,
  expires_at      timestamptz NOT NULL,
  used_at         timestamptz NULL
);
CREATE UNIQUE INDEX ux_password_reset_tokens_hash ON users.password_reset_tokens (token_hash);
CREATE INDEX ix_password_reset_tokens_user ON users.password_reset_tokens (organization_id, user_id) WHERE used_at IS NULL;

ALTER TABLE users.password_reset_tokens ENABLE ROW LEVEL SECURITY;
ALTER TABLE users.password_reset_tokens FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON users.password_reset_tokens TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON users.password_reset_tokens TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE ON users.password_reset_tokens TO synvro_app;
GRANT SELECT ON users.password_reset_tokens TO synvro_platform;
