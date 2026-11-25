-- FR-USR-002: self-registration links. Only the SHA-256 of the token is stored (the token itself exists only in the emailed link); single use, 24 hours, bound to the address it was sent to.
-- A user with rows here registered themselves: only such a Pending user may be sent a new link by the public form.
CREATE TABLE users.registration_tokens (
  id               uuid        PRIMARY KEY,
  organization_id  uuid        NOT NULL,
  user_id          uuid        NOT NULL REFERENCES users.users (id),
  email_normalized text        NOT NULL,
  token_hash       bytea       NOT NULL,
  created_at       timestamptz NOT NULL,
  expires_at       timestamptz NOT NULL,
  used_at          timestamptz NULL
);
CREATE UNIQUE INDEX ux_registration_tokens_hash ON users.registration_tokens (token_hash);
CREATE INDEX ix_registration_tokens_user ON users.registration_tokens (organization_id, user_id, created_at);

ALTER TABLE users.registration_tokens ENABLE ROW LEVEL SECURITY;
ALTER TABLE users.registration_tokens FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON users.registration_tokens TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON users.registration_tokens TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE ON users.registration_tokens TO synvro_app;
GRANT SELECT ON users.registration_tokens TO synvro_platform;
