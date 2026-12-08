-- Module 008, FR-APP-005 (owner decision 2026-12-08, docs/requirements/proposal-resource-audiences.md): resources (audiences) and the scopes they own. Forward-only (expand).
-- The identifier is unique in an organization and is the access token's aud; a scope belongs to at most one resource of an organization (unique index), so the audience of a token
-- follows from its scopes. introspection_client_id names the confidential client that may introspect tokens meant for the resource (FR-OID-010); it is checked by the command.

CREATE TABLE apps.resources (
  id                       uuid        PRIMARY KEY,
  organization_id          uuid        NOT NULL,
  identifier               text        NOT NULL CHECK (length(identifier) BETWEEN 1 AND 200),
  name                     text        NOT NULL CHECK (length(btrim(name)) BETWEEN 1 AND 100),
  sensitive                boolean     NOT NULL DEFAULT false,
  introspection_client_id  text        NULL CHECK (introspection_client_id IS NULL OR length(introspection_client_id) BETWEEN 1 AND 128),
  created_at               timestamptz NOT NULL DEFAULT now(),
  updated_at               timestamptz NOT NULL DEFAULT now(),
  row_version              integer     NOT NULL DEFAULT 1
);
CREATE UNIQUE INDEX ux_resources_identifier ON apps.resources (organization_id, identifier);

CREATE TABLE apps.resource_scopes (
  resource_id      uuid NOT NULL REFERENCES apps.resources (id),
  organization_id  uuid NOT NULL,
  scope_name       text NOT NULL,
  PRIMARY KEY (resource_id, scope_name)
);
CREATE UNIQUE INDEX ux_resource_scopes_scope ON apps.resource_scopes (organization_id, scope_name);

DO $$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['resources', 'resource_scopes'] LOOP
    EXECUTE format('ALTER TABLE apps.%I ENABLE ROW LEVEL SECURITY', t);
    EXECUTE format('ALTER TABLE apps.%I FORCE ROW LEVEL SECURITY', t);
    EXECUTE format($p$CREATE POLICY organization_isolation ON apps.%I TO synvro_app
      USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
      WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)$p$, t);
    EXECUTE format('CREATE POLICY platform_scope ON apps.%I TO synvro_platform USING (true) WITH CHECK (true)', t);
    EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON apps.%I TO synvro_app', t);
    EXECUTE format('GRANT SELECT ON apps.%I TO synvro_platform', t);

    -- FR-RLM-010: the erasing role removes them once the organization's erasure has started; nothing new is written after that (AS-RLM-36).
    EXECUTE format($p$CREATE POLICY erasing ON apps.%I TO synvro_eraser
      USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id))$p$, t);
    EXECUTE format($p$CREATE POLICY no_new_data ON apps.%I AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
      WITH CHECK (NOT organizations.erasure_started(organization_id))$p$, t);
  END LOOP;
END $$;

GRANT SELECT (organization_id, resource_id), DELETE ON apps.resource_scopes TO synvro_eraser;
GRANT SELECT (organization_id, id), DELETE ON apps.resources TO synvro_eraser;
