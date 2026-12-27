-- Module 016, FR-API-007: report jobs. A file holds personal data, so it is removed when it is downloaded, after a day, and with the organization. Forward-only (expand).
CREATE TABLE api.report_jobs (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  report_type     text        NOT NULL,
  format          text        NOT NULL CHECK (format IN ('csv', 'json', 'pdf')),
  filters_jsonb   jsonb       NOT NULL DEFAULT '{}'::jsonb,
  status          text        NOT NULL CHECK (status IN ('Queued', 'Running', 'Completed', 'Failed', 'Expired')),
  requested_by    uuid        NOT NULL,
  requested_at    timestamptz NOT NULL,
  completed_at    timestamptz NULL,
  downloaded_at   timestamptz NULL,
  content         bytea       NULL,
  expires_at      timestamptz NOT NULL
);
CREATE INDEX ix_report_jobs_organization ON api.report_jobs (organization_id, requested_at DESC);

ALTER TABLE api.report_jobs ENABLE ROW LEVEL SECURITY;
ALTER TABLE api.report_jobs FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON api.report_jobs TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY no_new_data ON api.report_jobs AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
GRANT SELECT, INSERT ON api.report_jobs TO synvro_app;
GRANT UPDATE (status, content, completed_at, downloaded_at) ON api.report_jobs TO synvro_app;

-- The hourly removal of files past their period.
GRANT USAGE ON SCHEMA api TO synvro_retention;
CREATE POLICY expiry ON api.report_jobs TO synvro_retention USING (expires_at < now()) WITH CHECK (expires_at < now());
GRANT SELECT (id, status, expires_at), UPDATE (status, content) ON api.report_jobs TO synvro_retention;

CREATE POLICY erasing ON api.report_jobs TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON api.report_jobs TO synvro_eraser;
