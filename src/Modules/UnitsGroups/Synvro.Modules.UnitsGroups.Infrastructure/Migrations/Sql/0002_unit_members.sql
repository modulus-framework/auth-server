-- Module 005, FR-ORG-002: membership of units. A person may belong to several units of one organization, with a role in each. Forward-only (expand).
-- No foreign key to another module's user table (Constitution VIII): the user is checked through module 004's contract when a member is added. The unit is in this schema,
-- but a deleted unit is handled by the command (members first), so a missing key is not what keeps the data right.

CREATE TABLE units.unit_members (
  unit_id         uuid        NOT NULL,
  organization_id uuid        NOT NULL,
  user_id         uuid        NOT NULL,
  role            text        NOT NULL CHECK (role IN ('member', 'unit-admin')),
  added_at        timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (unit_id, user_id)
);
CREATE INDEX ix_unit_members_user ON units.unit_members (organization_id, user_id);

ALTER TABLE units.unit_members ENABLE ROW LEVEL SECURITY;
ALTER TABLE units.unit_members FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON units.unit_members TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON units.unit_members TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE, DELETE ON units.unit_members TO synvro_app;
GRANT SELECT ON units.unit_members TO synvro_platform;

-- FR-RLM-010: erasure.
CREATE POLICY erasing ON units.unit_members TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, unit_id, user_id), DELETE ON units.unit_members TO synvro_eraser;

-- FR-RLM-010 (AS-RLM-36): from the start of an organization's erasure no row of it is created.
CREATE POLICY no_new_data ON units.unit_members AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
