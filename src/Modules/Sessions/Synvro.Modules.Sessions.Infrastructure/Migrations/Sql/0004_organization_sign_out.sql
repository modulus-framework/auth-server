-- Module 011, FR-SES-013: signing out everyone in an organization. One row per organization: nothing signed in at or before `valid_from` is accepted any more. Forward-only (expand).

CREATE TABLE sessions.organization_sign_outs (
  organization_id uuid        PRIMARY KEY,
  valid_from      timestamptz NOT NULL
);
ALTER TABLE sessions.organization_sign_outs ENABLE ROW LEVEL SECURITY;
ALTER TABLE sessions.organization_sign_outs FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON sessions.organization_sign_outs TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON sessions.organization_sign_outs TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE ON sessions.organization_sign_outs TO synvro_app;
GRANT SELECT ON sessions.organization_sign_outs TO synvro_platform;

-- FR-RLM-010: erasure may delete the row of an organization whose erasure has started, and no row is created from then on.
CREATE POLICY erasing ON sessions.organization_sign_outs TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id), DELETE ON sessions.organization_sign_outs TO synvro_eraser;
CREATE POLICY no_new_data ON sessions.organization_sign_outs AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
