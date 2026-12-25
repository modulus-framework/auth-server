-- Module 015, FR-AUD-003: audit exports, built by the Worker and kept for a day. They hold records, client addresses included, so they are erased with the organization. Forward-only (expand).
-- Their own schema: the roles that expire and erase them get no way into the audit trail's schema.
CREATE SCHEMA IF NOT EXISTS audit_export;
GRANT USAGE ON SCHEMA audit_export TO synvro_app, synvro_platform, synvro_retention, synvro_eraser;

CREATE TABLE audit_export.jobs (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  requested_by    uuid        NOT NULL,
  format          text        NOT NULL CHECK (format IN ('csv', 'json')),
  range_from      timestamptz NOT NULL,
  range_to        timestamptz NOT NULL,
  actor           uuid        NULL,
  target          text        NULL,
  action          text        NULL,
  outcome         text        NULL,
  correlation_id  text        NULL,
  status          text        NOT NULL CHECK (status IN ('Queued', 'Running', 'Completed', 'Failed', 'Expired')),
  records         integer     NULL,
  content         bytea       NULL,
  created_at      timestamptz NOT NULL,
  completed_at    timestamptz NULL,
  expires_at      timestamptz NOT NULL
);
CREATE INDEX ix_export_jobs_organization ON audit_export.jobs (organization_id, expires_at);

ALTER TABLE audit_export.jobs ENABLE ROW LEVEL SECURITY;
ALTER TABLE audit_export.jobs FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON audit_export.jobs TO synvro_app
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY no_new_data ON audit_export.jobs AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
GRANT SELECT, INSERT ON audit_export.jobs TO synvro_app;
GRANT UPDATE (status, records, content, completed_at) ON audit_export.jobs TO synvro_app;

-- The hourly removal of files past their period.
CREATE POLICY expiry ON audit_export.jobs TO synvro_retention USING (expires_at < now()) WITH CHECK (expires_at < now());
GRANT SELECT (id, status, expires_at), UPDATE (status, content) ON audit_export.jobs TO synvro_retention;

CREATE POLICY erasing ON audit_export.jobs TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON audit_export.jobs TO synvro_eraser;
