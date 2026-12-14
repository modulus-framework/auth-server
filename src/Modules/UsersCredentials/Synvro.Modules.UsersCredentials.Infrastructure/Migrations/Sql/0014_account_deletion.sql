-- FR-USR-009 (AS-USR-47 to AS-USR-51): a person's request to delete their account, and the exports they asked for. An export holds no data: it is built when it is downloaded.
-- Forward-only (expand).

CREATE TABLE users.deletion_requests (
  user_id          uuid        PRIMARY KEY REFERENCES users.users (id),
  organization_id  uuid        NOT NULL,
  requested_at     timestamptz NOT NULL,
  scheduled_for    timestamptz NOT NULL,
  cancelled_at     timestamptz NULL,
  completed_at     timestamptz NULL
);
CREATE INDEX ix_deletion_requests_due ON users.deletion_requests (organization_id, scheduled_for) WHERE cancelled_at IS NULL AND completed_at IS NULL;

CREATE TABLE users.data_exports (
  id               uuid        PRIMARY KEY,
  organization_id  uuid        NOT NULL,
  user_id          uuid        NOT NULL REFERENCES users.users (id),
  requested_at     timestamptz NOT NULL,
  expires_at       timestamptz NOT NULL
);
CREATE INDEX ix_data_exports_user ON users.data_exports (user_id, requested_at DESC);

ALTER TABLE users.deletion_requests ENABLE ROW LEVEL SECURITY;
ALTER TABLE users.deletion_requests FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON users.deletion_requests TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY no_new_data ON users.deletion_requests AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

ALTER TABLE users.data_exports ENABLE ROW LEVEL SECURITY;
ALTER TABLE users.data_exports FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON users.data_exports TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY no_new_data ON users.data_exports AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY erasure ON users.deletion_requests TO synvro_eraser
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id))
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
CREATE POLICY erasure ON users.data_exports TO synvro_eraser
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id))
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));

GRANT SELECT, INSERT, UPDATE ON users.deletion_requests TO synvro_app;
GRANT SELECT, INSERT, DELETE ON users.data_exports TO synvro_app;
GRANT SELECT (organization_id, user_id), DELETE ON users.deletion_requests TO synvro_eraser;
GRANT SELECT (organization_id, id), DELETE ON users.data_exports TO synvro_eraser;

-- Open links of a deleted person are removed, not only marked used.
GRANT DELETE ON users.password_reset_tokens, users.invitation_tokens, users.registration_tokens, users.lockout_notices, users.password_change_challenges TO synvro_app;
