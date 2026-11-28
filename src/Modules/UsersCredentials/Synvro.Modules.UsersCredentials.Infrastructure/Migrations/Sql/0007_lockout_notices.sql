-- FR-USR-004 (owner decision 2026-11-27): a user is told by email that a temporary sign-in lock started, at most once in 24 hours for each type of lock. One row per user and type
-- holds the last lock that was told. Forward-only (expand).

CREATE TABLE users.lockout_notices (
  user_id          uuid        NOT NULL REFERENCES users.users (id) ON DELETE CASCADE,
  lock_type        text        NOT NULL CHECK (lock_type IN ('account_password', 'known_browser_password', 'second_step')),
  organization_id  uuid        NOT NULL,
  event_id         uuid        NOT NULL,
  locked_at        timestamptz NOT NULL,
  PRIMARY KEY (user_id, lock_type)
);

ALTER TABLE users.lockout_notices ENABLE ROW LEVEL SECURITY;
ALTER TABLE users.lockout_notices FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON users.lockout_notices TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
GRANT SELECT, INSERT, UPDATE ON users.lockout_notices TO synvro_app;
