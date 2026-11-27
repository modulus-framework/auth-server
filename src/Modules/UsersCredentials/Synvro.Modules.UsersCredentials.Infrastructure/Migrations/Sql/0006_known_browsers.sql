-- FR-USR-004 (gap G-18; owner decision 2026-11-27): browsers that completed a sign-in to an account. Such a browser has its own count of wrong passwords, so that wrong passwords from
-- elsewhere cannot lock it out. Only the SHA-256 of the browser's random value is kept; a row says nothing about the device or where it is. Forward-only (expand).

CREATE TABLE users.known_browsers (
  user_id          uuid        NOT NULL REFERENCES users.users (id) ON DELETE CASCADE,
  token_hash       bytea       NOT NULL CHECK (octet_length(token_hash) = 32),
  organization_id  uuid        NOT NULL,
  failed_attempts  integer     NOT NULL DEFAULT 0,
  locked_until     timestamptz NULL,
  created_at       timestamptz NOT NULL,
  expires_at       timestamptz NOT NULL,
  PRIMARY KEY (user_id, token_hash)
);

ALTER TABLE users.known_browsers ENABLE ROW LEVEL SECURITY;
ALTER TABLE users.known_browsers FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON users.known_browsers TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
GRANT SELECT, INSERT, UPDATE, DELETE ON users.known_browsers TO synvro_app;
