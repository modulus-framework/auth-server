-- Module 010 / 009: the second step of a sign-in. The opaque token (256 random bits) is only stored as its SHA-256; it expires and works once.
CREATE TABLE mfa.login_challenges (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  user_id         uuid        NOT NULL,
  token_hash      bytea       NOT NULL CHECK (length(token_hash) = 32),
  expires_at      timestamptz NOT NULL,
  consumed_at     timestamptz NULL,
  UNIQUE (organization_id, token_hash)
);
CREATE INDEX ix_login_challenges_expiry ON mfa.login_challenges (expires_at);

ALTER TABLE mfa.login_challenges ENABLE ROW LEVEL SECURITY;
ALTER TABLE mfa.login_challenges FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON mfa.login_challenges TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON mfa.login_challenges TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE, DELETE ON mfa.login_challenges TO synvro_app;
GRANT SELECT ON mfa.login_challenges TO synvro_platform;
