-- T-INV: invitation tokens. Only the SHA-256 of the token is stored; single use; bound to the invited email (the address the link was sent to).
CREATE TABLE users.invitation_tokens (
  id               uuid        PRIMARY KEY,
  organization_id  uuid        NOT NULL,
  user_id          uuid        NOT NULL REFERENCES users.users (id),
  email_normalized text        NOT NULL,
  token_hash       bytea       NOT NULL,
  created_at       timestamptz NOT NULL,
  expires_at       timestamptz NOT NULL,
  used_at          timestamptz NULL,
  revoked_at       timestamptz NULL
);
CREATE UNIQUE INDEX ux_invitation_tokens_hash ON users.invitation_tokens (token_hash);
CREATE INDEX ix_invitation_tokens_user ON users.invitation_tokens (organization_id, user_id) WHERE used_at IS NULL AND revoked_at IS NULL;

ALTER TABLE users.invitation_tokens ENABLE ROW LEVEL SECURITY;
ALTER TABLE users.invitation_tokens FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON users.invitation_tokens TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON users.invitation_tokens TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE ON users.invitation_tokens TO synvro_app;
GRANT SELECT ON users.invitation_tokens TO synvro_platform;
