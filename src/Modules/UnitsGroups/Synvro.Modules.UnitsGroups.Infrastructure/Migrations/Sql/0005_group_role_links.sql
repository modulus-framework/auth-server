-- Module 005, FR-ORG-004: the roles of a group. Forward-only (expand). A role is named as in authz.role_assignments (a built-in role name or a custom role id); no foreign key to
-- module 013 (Constitution VIII): the commands check the role, and module 013 keeps a linked role from being deleted.

CREATE TABLE units.group_role_links (
  group_id        uuid        NOT NULL,
  organization_id uuid        NOT NULL,
  role_ref        text        NOT NULL CHECK (length(role_ref) BETWEEN 1 AND 100 AND role_ref <> 'organization-owner' AND role_ref NOT LIKE 'platform-%'),
  assigned_by     uuid        NOT NULL,
  assigned_at     timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (group_id, role_ref)
);
CREATE INDEX ix_group_role_links_role ON units.group_role_links (organization_id, role_ref);

ALTER TABLE units.group_role_links ENABLE ROW LEVEL SECURITY;
ALTER TABLE units.group_role_links FORCE ROW LEVEL SECURITY;

CREATE POLICY organization_isolation ON units.group_role_links TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON units.group_role_links TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, DELETE ON units.group_role_links TO synvro_app;
GRANT SELECT ON units.group_role_links TO synvro_platform;

-- FR-RLM-010: erasure.
CREATE POLICY erasing ON units.group_role_links TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, group_id, role_ref), DELETE ON units.group_role_links TO synvro_eraser;

-- FR-RLM-010 (AS-RLM-36): from the start of an organization's erasure no row of it is created.
CREATE POLICY no_new_data ON units.group_role_links AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
