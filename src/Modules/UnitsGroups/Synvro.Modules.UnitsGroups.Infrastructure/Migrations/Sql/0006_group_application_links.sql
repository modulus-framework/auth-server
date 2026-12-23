-- Module 005, FR-ORG-004: the applications a group is assigned to. Forward-only (expand). No foreign key to module 008 (Constitution VIII): the command checks the application.

CREATE TABLE units.group_application_links (
  group_id        uuid        NOT NULL,
  organization_id uuid        NOT NULL,
  application_id  uuid        NOT NULL,
  assigned_by     uuid        NOT NULL,
  assigned_at     timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (group_id, application_id)
);
CREATE INDEX ix_group_application_links_application ON units.group_application_links (organization_id, application_id);

ALTER TABLE units.group_application_links ENABLE ROW LEVEL SECURITY;
ALTER TABLE units.group_application_links FORCE ROW LEVEL SECURITY;

CREATE POLICY organization_isolation ON units.group_application_links TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON units.group_application_links TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, DELETE ON units.group_application_links TO synvro_app;
GRANT SELECT ON units.group_application_links TO synvro_platform;

-- FR-RLM-010: erasure.
CREATE POLICY erasing ON units.group_application_links TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, group_id, application_id), DELETE ON units.group_application_links TO synvro_eraser;

-- FR-RLM-010 (AS-RLM-36): from the start of an organization's erasure no row of it is created.
CREATE POLICY no_new_data ON units.group_application_links AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
