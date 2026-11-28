-- FR-USR-003 (AS-USR-33): the hashes of a user's earlier passwords, so that a password is not chosen again. Only what the rule needs is kept: at most one fewer than the number in force,
-- trimmed at each change. Passwords replaced before this table existed are not in it. Forward-only (expand).

CREATE TABLE users.password_history (
  id               uuid        PRIMARY KEY,
  organization_id  uuid        NOT NULL,
  user_id          uuid        NOT NULL REFERENCES users.users (id) ON DELETE CASCADE,
  hash             text        NOT NULL,
  replaced_at      timestamptz NOT NULL
);
CREATE INDEX ix_password_history_user ON users.password_history (user_id, replaced_at DESC);

ALTER TABLE users.password_history ENABLE ROW LEVEL SECURITY;
ALTER TABLE users.password_history FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON users.password_history TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
GRANT SELECT, INSERT, DELETE ON users.password_history TO synvro_app;
