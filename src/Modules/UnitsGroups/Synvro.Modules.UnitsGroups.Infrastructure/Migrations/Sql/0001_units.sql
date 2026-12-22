-- Module 005 units and groups: schema `units`, first slice: the unit tree (FR-ORG-001). Forward-only, runs as the migrator (owner) role.
-- `path` lists the ids from the root down, each followed by a slash, so the units below one are those whose path starts with its path. RLS with FORCE on app.organization_id (ADR-002).
-- No DELETE for the application role: deleting a unit comes with its own task (strategy block or reassign, AS-ORG-08).

CREATE SCHEMA IF NOT EXISTS units;
GRANT USAGE ON SCHEMA units TO synvro_app, synvro_platform, synvro_eraser;

CREATE TABLE units.units (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  parent_id       uuid        NULL,
  name            text        NOT NULL CHECK (length(name) BETWEEN 1 AND 100),
  status          text        NOT NULL CHECK (status IN ('Active', 'Disabled')),
  depth           smallint    NOT NULL CHECK (depth BETWEEN 1 AND 5),
  path            text        NOT NULL,
  policy_jsonb    jsonb       NOT NULL DEFAULT '{}'::jsonb,
  created_at      timestamptz NOT NULL DEFAULT now(),
  updated_at      timestamptz NOT NULL DEFAULT now(),
  row_version     integer     NOT NULL DEFAULT 1
);
-- Siblings differ by name, ignoring case; roots are siblings of one another (a null parent is one value here).
CREATE UNIQUE INDEX ux_units_sibling_name ON units.units (organization_id, COALESCE(parent_id, '00000000-0000-0000-0000-000000000000'::uuid), lower(name));
CREATE INDEX ix_units_path ON units.units (organization_id, path text_pattern_ops);

ALTER TABLE units.units ENABLE ROW LEVEL SECURITY;
ALTER TABLE units.units FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON units.units TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON units.units TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE ON units.units TO synvro_app;
GRANT SELECT ON units.units TO synvro_platform;

-- FR-RLM-010: the erasing role may delete the rows of an organization whose erasure has started, and read only what it chooses them by.
CREATE POLICY erasing ON units.units TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON units.units TO synvro_eraser;

-- FR-RLM-010 (AS-RLM-36): from the start of an organization's erasure no row of it is created.
CREATE POLICY no_new_data ON units.units AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
