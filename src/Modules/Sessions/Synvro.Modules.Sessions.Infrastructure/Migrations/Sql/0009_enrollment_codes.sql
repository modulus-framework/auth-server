-- Module 011, FR-SES-009 (ADR-019): enrollment codes an administrator issues to a person. Single use, bound to the person, stored as a hash, 24 hours. Forward-only (expand).
CREATE TABLE sessions.device_enrollment_codes (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  user_id         uuid        NOT NULL,
  code_hash       bytea       NOT NULL,
  issued_by       uuid        NOT NULL,
  issued_at       timestamptz NOT NULL,
  expires_at      timestamptz NOT NULL,
  used_at         timestamptz NULL,
  device_id       uuid        NULL,
  CHECK (octet_length(code_hash) = 32)
);
CREATE INDEX ix_device_enrollment_code_person ON sessions.device_enrollment_codes (organization_id, user_id, expires_at) WHERE used_at IS NULL;

ALTER TABLE sessions.device_enrollment_codes ENABLE ROW LEVEL SECURITY;
ALTER TABLE sessions.device_enrollment_codes FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON sessions.device_enrollment_codes TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY erasing ON sessions.device_enrollment_codes TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON sessions.device_enrollment_codes TO synvro_eraser;
CREATE POLICY no_new_data ON sessions.device_enrollment_codes AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

GRANT SELECT, INSERT, UPDATE, DELETE ON sessions.device_enrollment_codes TO synvro_app;
