-- Module 005, FR-ORG-003: groups, organization-wide or inside a unit, nested (depth at most 5, no cycle), and their members. Forward-only (expand).
-- Like units, a group keeps `depth` and `path` (ids from the root down, each followed by a slash), so a move rewrites a subtree in one statement.
-- No foreign keys to other modules (Constitution VIII): people are checked through module 004's contract, units live in this schema but are settled by the commands.

CREATE TABLE units.groups (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  unit_id         uuid        NULL,
  parent_id       uuid        NULL,
  name            text        NOT NULL CHECK (length(name) BETWEEN 1 AND 100),
  depth           smallint    NOT NULL CHECK (depth BETWEEN 1 AND 5),
  path            text        NOT NULL,
  created_at      timestamptz NOT NULL DEFAULT now(),
  updated_at      timestamptz NOT NULL DEFAULT now(),
  row_version     integer     NOT NULL DEFAULT 1
);
-- Siblings of one scope differ by name, ignoring case; null scope and null parent are one value each.
CREATE UNIQUE INDEX ux_groups_sibling_name ON units.groups (
  organization_id, COALESCE(unit_id, '00000000-0000-0000-0000-000000000000'::uuid), COALESCE(parent_id, '00000000-0000-0000-0000-000000000000'::uuid), lower(name));
CREATE INDEX ix_groups_path ON units.groups (organization_id, path text_pattern_ops);

CREATE TABLE units.group_members (
  group_id        uuid        NOT NULL,
  organization_id uuid        NOT NULL,
  user_id         uuid        NOT NULL,
  added_at        timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (group_id, user_id)
);
CREATE INDEX ix_group_members_user ON units.group_members (organization_id, user_id);

ALTER TABLE units.groups ENABLE ROW LEVEL SECURITY;
ALTER TABLE units.groups FORCE ROW LEVEL SECURITY;
ALTER TABLE units.group_members ENABLE ROW LEVEL SECURITY;
ALTER TABLE units.group_members FORCE ROW LEVEL SECURITY;

CREATE POLICY organization_isolation ON units.groups TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY organization_isolation ON units.group_members TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON units.groups TO synvro_platform USING (true) WITH CHECK (true);
CREATE POLICY platform_scope ON units.group_members TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE, DELETE ON units.groups, units.group_members TO synvro_app;
GRANT SELECT ON units.groups, units.group_members TO synvro_platform;

-- FR-RLM-010: erasure.
CREATE POLICY erasing ON units.groups TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
CREATE POLICY erasing ON units.group_members TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON units.groups TO synvro_eraser;
GRANT SELECT (organization_id, group_id, user_id), DELETE ON units.group_members TO synvro_eraser;

-- FR-RLM-010 (AS-RLM-36): from the start of an organization's erasure no row of it is created.
CREATE POLICY no_new_data ON units.groups AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
CREATE POLICY no_new_data ON units.group_members AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
