-- Module 008, FR-APP-005 (docs/requirements/proposal-scopes.md, accepted 2026-12-28): registered scopes. Forward-only (expand).
-- A name must be registered before it is newly given to an application or a resource. Every name already held is registered here, so nothing that exists stops working.

CREATE TABLE apps.scopes (
  id               uuid        PRIMARY KEY,
  organization_id  uuid        NOT NULL,
  name             text        NOT NULL CHECK (length(name) BETWEEN 1 AND 64),
  display_name     text        NULL CHECK (display_name IS NULL OR length(display_name) BETWEEN 1 AND 100),
  description      text        NULL CHECK (description IS NULL OR length(description) BETWEEN 1 AND 500),
  created_at       timestamptz NOT NULL DEFAULT now(),
  updated_at       timestamptz NOT NULL DEFAULT now(),
  row_version      integer     NOT NULL DEFAULT 1
);
CREATE UNIQUE INDEX ux_scopes_name ON apps.scopes (organization_id, name);

-- The source tables force row-level security on their owner too, which is what runs this: forced security is set aside for this one statement, inside the migration's transaction, so that
-- a migrator without superuser rights does not silently register nothing. The new table gets its policies afterwards. Ids of backfilled rows are random (the database has no UUIDv7).
ALTER TABLE apps.application_scopes NO FORCE ROW LEVEL SECURITY;
ALTER TABLE apps.resource_scopes NO FORCE ROW LEVEL SECURITY;

INSERT INTO apps.scopes (id, organization_id, name)
SELECT gen_random_uuid(), held.organization_id, held.scope_name
FROM (SELECT organization_id, scope_name FROM apps.application_scopes
      UNION
      SELECT organization_id, scope_name FROM apps.resource_scopes) AS held
WHERE held.scope_name NOT IN ('openid', 'profile', 'email', 'phone', 'address', 'offline_access', 'roles', 'permissions', 'groups', 'admin', 'account', 'authz.evaluate')
  AND length(held.scope_name) BETWEEN 1 AND 64
  AND NOT organizations.erasure_started(held.organization_id);

ALTER TABLE apps.application_scopes FORCE ROW LEVEL SECURITY;
ALTER TABLE apps.resource_scopes FORCE ROW LEVEL SECURITY;

ALTER TABLE apps.scopes ENABLE ROW LEVEL SECURITY;
ALTER TABLE apps.scopes FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON apps.scopes TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON apps.scopes TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE, DELETE ON apps.scopes TO synvro_app;
GRANT SELECT ON apps.scopes TO synvro_platform;

-- FR-RLM-010: as for the other apps tables.
CREATE POLICY erasing ON apps.scopes TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
CREATE POLICY no_new_data ON apps.scopes AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON apps.scopes TO synvro_eraser;
