-- FR-USR-003, forced change (AS-USR-39, 40, 42): a password that must be replaced before a sign-in completes, and the one-time state of the step that replaces it. Passwords set before
-- this migration are not marked. Forward-only (expand); an older host ignores both.

ALTER TABLE users.password_credentials ADD COLUMN must_change boolean NOT NULL DEFAULT false;

-- Only the SHA-256 of the browser's value is stored. password_changed_at and user_version are what they were when the step began: if either differs, the step is void.
CREATE TABLE users.password_change_challenges (
  token_hash           bytea       PRIMARY KEY,
  organization_id      uuid        NOT NULL,
  user_id              uuid        NOT NULL REFERENCES users.users (id) ON DELETE CASCADE,
  amr                  text[]      NOT NULL,
  password_changed_at  timestamptz NOT NULL,
  user_version         integer     NOT NULL,
  created_at           timestamptz NOT NULL,
  expires_at           timestamptz NOT NULL
);
CREATE INDEX ix_password_change_challenges_user ON users.password_change_challenges (user_id);

ALTER TABLE users.password_change_challenges ENABLE ROW LEVEL SECURITY;
ALTER TABLE users.password_change_challenges FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON users.password_change_challenges TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
-- UPDATE is for the row lock that makes the step single use.
GRANT SELECT, INSERT, UPDATE, DELETE ON users.password_change_challenges TO synvro_app;

-- FR-RLM-010: erased with the organization, and nothing new from the start of its erasure.
CREATE POLICY no_new_data ON users.password_change_challenges AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
CREATE POLICY erasing ON users.password_change_challenges TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, token_hash), DELETE ON users.password_change_challenges TO synvro_eraser;
