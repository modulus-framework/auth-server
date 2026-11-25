-- Module 013 authorization: schema `authz` (data-model.md). Forward-only, runs as the migrator (owner) role.
-- Built-in roles and the control-plane permission catalogue are code-defined; only custom roles, their permissions and assignments live here.
-- Every table is organization-scoped: RLS with FORCE, policy on app.organization_id (ADR-002); synvro_platform has its own policy for PlatformScope.

CREATE SCHEMA IF NOT EXISTS authz;
GRANT USAGE ON SCHEMA authz TO synvro_app, synvro_platform;

CREATE TABLE authz.roles (
  id               uuid        PRIMARY KEY,
  organization_id  uuid        NOT NULL,
  name             text        NOT NULL CHECK (length(btrim(name)) BETWEEN 1 AND 80),
  scope_type       text        NOT NULL DEFAULT 'organization' CHECK (scope_type IN ('organization', 'unit', 'application')),
  scope_id         uuid        NULL,
  parent_role_id   uuid        NULL REFERENCES authz.roles (id),
  built_in         boolean     NOT NULL DEFAULT false CHECK (built_in = false),
  created_at       timestamptz NOT NULL DEFAULT now(),
  updated_at       timestamptz NOT NULL DEFAULT now(),
  row_version      integer     NOT NULL DEFAULT 1
);
CREATE UNIQUE INDEX ux_roles_name ON authz.roles (organization_id, scope_type, COALESCE(scope_id, '00000000-0000-0000-0000-000000000000'::uuid), lower(name));
CREATE INDEX ix_roles_parent ON authz.roles (parent_role_id);

CREATE TABLE authz.role_permissions (
  role_id          uuid NOT NULL REFERENCES authz.roles (id) ON DELETE CASCADE,
  organization_id  uuid NOT NULL,
  permission_key   text NOT NULL,
  PRIMARY KEY (role_id, permission_key)
);

CREATE TABLE authz.role_assignments (
  id               uuid        PRIMARY KEY,
  organization_id  uuid        NOT NULL,
  subject_type     text        NOT NULL CHECK (subject_type IN ('user', 'group')),
  subject_id       uuid        NOT NULL,
  -- a built-in role is referenced by its code name, a custom role by the role id
  role_ref         text        NOT NULL,
  scope_type       text        NOT NULL DEFAULT 'organization' CHECK (scope_type IN ('organization', 'unit', 'application')),
  scope_id         uuid        NULL,
  assigned_by      uuid        NOT NULL,
  assigned_at      timestamptz NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX ux_role_assignments ON authz.role_assignments
  (organization_id, subject_type, subject_id, role_ref, scope_type, COALESCE(scope_id, '00000000-0000-0000-0000-000000000000'::uuid));
CREATE INDEX ix_role_assignments_subject ON authz.role_assignments (organization_id, subject_type, subject_id);

DO $$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['roles', 'role_permissions', 'role_assignments'] LOOP
    EXECUTE format('ALTER TABLE authz.%I ENABLE ROW LEVEL SECURITY', t);
    EXECUTE format('ALTER TABLE authz.%I FORCE ROW LEVEL SECURITY', t);
    EXECUTE format($p$CREATE POLICY organization_isolation ON authz.%I TO synvro_app
      USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
      WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)$p$, t);
    EXECUTE format('CREATE POLICY platform_scope ON authz.%I TO synvro_platform USING (true) WITH CHECK (true)', t);
    EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON authz.%I TO synvro_app', t);
    EXECUTE format('GRANT SELECT ON authz.%I TO synvro_platform', t);
  END LOOP;
END $$;
