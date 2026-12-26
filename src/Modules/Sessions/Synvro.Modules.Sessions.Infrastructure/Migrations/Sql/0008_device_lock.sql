-- Module 011, FR-SES-006 to FR-SES-008 (ADR-019): the device-lock policy, the pending sign-ins waiting for a device, and the device a session was made on. Forward-only (expand).
ALTER TABLE sessions.sessions ADD COLUMN device_id uuid NULL;
CREATE INDEX ix_session_device ON sessions.sessions (organization_id, device_id) WHERE device_id IS NOT NULL;

-- Only the organization's own policy is used yet; the scopes of the overrides are in the key so that they need no new table.
CREATE TABLE sessions.device_policies (
  organization_id      uuid        NOT NULL,
  scope_type           text        NOT NULL CHECK (scope_type IN ('organization', 'unit', 'group', 'application', 'user')),
  scope_id             uuid        NULL,
  mode                 text        NOT NULL CHECK (mode IN ('off', 'monitor', 'enforce')),
  approval_mode        text        NOT NULL CHECK (approval_mode IN ('admin', 'existing-device', 'enrollment-code')),
  max_devices_per_user smallint    NOT NULL,
  reason               text        NULL,
  row_version          integer     NOT NULL,
  updated_at           timestamptz NOT NULL,
  UNIQUE NULLS NOT DISTINCT (organization_id, scope_type, scope_id)
);

CREATE TABLE sessions.device_sign_ins (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  user_id         uuid        NOT NULL,
  secret_hash     bytea       NOT NULL,
  nonce_hash      bytea       NULL,
  challenged_at   timestamptz NULL,
  amr             text[]      NOT NULL,
  expires_at      timestamptz NOT NULL
);
CREATE INDEX ix_device_sign_in_person ON sessions.device_sign_ins (organization_id, user_id, expires_at);

ALTER TABLE sessions.device_policies ENABLE ROW LEVEL SECURITY;
ALTER TABLE sessions.device_policies FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON sessions.device_policies TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY erasing ON sessions.device_policies TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id), DELETE ON sessions.device_policies TO synvro_eraser;
CREATE POLICY no_new_data ON sessions.device_policies AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

ALTER TABLE sessions.device_sign_ins ENABLE ROW LEVEL SECURITY;
ALTER TABLE sessions.device_sign_ins FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON sessions.device_sign_ins TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY erasing ON sessions.device_sign_ins TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON sessions.device_sign_ins TO synvro_eraser;
CREATE POLICY no_new_data ON sessions.device_sign_ins AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

GRANT SELECT, INSERT, UPDATE ON sessions.device_policies TO synvro_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON sessions.device_sign_ins TO synvro_app;
