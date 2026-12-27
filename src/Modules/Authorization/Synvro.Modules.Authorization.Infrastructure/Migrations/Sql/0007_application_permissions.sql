-- Module 013, FR-AZ-006: permissions an organization registers for its applications and resources (spec 013 section 9).
-- Organization-scoped with RLS (FORCE). Forward-only (expand). A row is removed only by its organization's deletion or by the delete route.
CREATE TABLE authz.application_permissions (
  organization_id  uuid        NOT NULL,
  key              text        NOT NULL CHECK (key ~ '^[a-z][a-z0-9_-]{0,47}\.[a-z][a-z0-9_-]{0,47}$'),
  description      text        NULL CHECK (description IS NULL OR char_length(description) <= 200),
  application_id   uuid        NULL,
  created_at       timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (organization_id, key)
);

ALTER TABLE authz.application_permissions ENABLE ROW LEVEL SECURITY;
ALTER TABLE authz.application_permissions FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON authz.application_permissions TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON authz.application_permissions TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT ON authz.application_permissions TO synvro_platform;
CREATE POLICY erasing ON authz.application_permissions TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
CREATE POLICY no_new_data ON authz.application_permissions AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform WITH CHECK (NOT organizations.erasure_started(organization_id));

GRANT SELECT, INSERT, DELETE ON authz.application_permissions TO synvro_app;
GRANT SELECT (organization_id, key), DELETE ON authz.application_permissions TO synvro_eraser;
