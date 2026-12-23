-- Module 014 OIDC federation: schema `federation`, first slice: the providers an organization registers (FR-FED-001). Forward-only, runs as the migrator (owner) role.
-- The client secret is in OpenBao; secret_ref only says where. RLS with FORCE on app.organization_id (ADR-002).

CREATE SCHEMA IF NOT EXISTS federation;
GRANT USAGE ON SCHEMA federation TO synvro_app, synvro_platform, synvro_eraser;

CREATE TABLE federation.identity_providers (
  id                 uuid        PRIMARY KEY,
  organization_id    uuid        NOT NULL,
  alias              text        NOT NULL CHECK (alias ~ '^[a-z0-9]([a-z0-9-]{0,38}[a-z0-9])?$'),
  display_name       text        NOT NULL CHECK (length(display_name) BETWEEN 1 AND 100),
  type               text        NOT NULL CHECK (type IN ('oidc', 'google', 'entra', 'synvro')),
  issuer             text        NOT NULL CHECK (issuer LIKE 'https://%'),
  config_jsonb       jsonb       NOT NULL,
  client_id          text        NOT NULL,
  secret_ref         text        NULL,
  first_login_policy text        NOT NULL CHECK (first_login_policy IN ('link-existing-after-verified-email', 'create', 'deny')),
  enabled            boolean     NOT NULL DEFAULT true,
  created_at         timestamptz NOT NULL DEFAULT now(),
  updated_at         timestamptz NOT NULL DEFAULT now(),
  row_version        integer     NOT NULL DEFAULT 1
);
CREATE UNIQUE INDEX ux_identity_providers_alias ON federation.identity_providers (organization_id, alias);

ALTER TABLE federation.identity_providers ENABLE ROW LEVEL SECURITY;
ALTER TABLE federation.identity_providers FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON federation.identity_providers TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON federation.identity_providers TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE, DELETE ON federation.identity_providers TO synvro_app;
GRANT SELECT ON federation.identity_providers TO synvro_platform;

-- FR-RLM-010: the erasing role may delete the rows of an organization whose erasure has started, and read only what it chooses them by.
CREATE POLICY erasing ON federation.identity_providers TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON federation.identity_providers TO synvro_eraser;

-- FR-RLM-010 (AS-RLM-36): from the start of an organization's erasure no row of it is created.
CREATE POLICY no_new_data ON federation.identity_providers AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
