-- Module 008 applications: schema `apps` (data-model.md), first slice: applications, credentials, redirect URIs, application scopes.
-- Forward-only, runs as the migrator (owner) role. Every table is organization-scoped: RLS with FORCE, policy on app.organization_id (ADR-002).
-- client_id is unique per organization, not globally (BRS-v1.1 A-03). Secrets are stored only as HMAC-SHA-256 with a pepper id (security-baseline).

CREATE SCHEMA IF NOT EXISTS apps;
GRANT USAGE ON SCHEMA apps TO synvro_app, synvro_platform;

CREATE TABLE apps.applications (
  id               uuid        PRIMARY KEY,
  organization_id  uuid        NOT NULL,
  client_id        text        NOT NULL CHECK (length(client_id) BETWEEN 1 AND 128),
  name             text        NOT NULL CHECK (length(btrim(name)) BETWEEN 1 AND 100),
  type             text        NOT NULL CHECK (type IN ('web', 'spa', 'native', 'mobile', 'm2m', 'service', 'api')),
  status           text        NOT NULL CHECK (status IN ('Active', 'Disabled')),
  first_party      boolean     NOT NULL DEFAULT false,
  consent_mode     text        NOT NULL DEFAULT 'required' CHECK (consent_mode IN ('implicit', 'required', 'explicit-every-time')),
  grant_types      text[]      NOT NULL CHECK (grant_types <@ ARRAY['authorization_code', 'refresh_token', 'client_credentials']::text[]),
  settings_jsonb   jsonb       NOT NULL DEFAULT '{}'::jsonb,
  created_at       timestamptz NOT NULL DEFAULT now(),
  updated_at       timestamptz NOT NULL DEFAULT now(),
  row_version      integer     NOT NULL DEFAULT 1
);
CREATE UNIQUE INDEX ux_applications_client_id ON apps.applications (organization_id, client_id);
CREATE INDEX ix_applications_status ON apps.applications (organization_id, status);

CREATE TABLE apps.application_credentials (
  id               uuid        PRIMARY KEY,
  organization_id  uuid        NOT NULL,
  application_id   uuid        NOT NULL REFERENCES apps.applications (id) ON DELETE CASCADE,
  kind             text        NOT NULL CHECK (kind IN ('secret', 'private_key_jwt')),
  secret_hash      bytea       NULL,
  pepper_id        smallint    NULL,
  jwk              jsonb       NULL,
  state            text        NOT NULL CHECK (state IN ('Active', 'Expiring', 'Expired', 'Revoked')),
  expires_at       timestamptz NULL,
  created_at       timestamptz NOT NULL DEFAULT now(),
  CHECK (kind <> 'secret' OR (secret_hash IS NOT NULL AND pepper_id IS NOT NULL))
);
CREATE INDEX ix_application_credentials_app ON apps.application_credentials (organization_id, application_id);

CREATE TABLE apps.redirect_uris (
  id               uuid        PRIMARY KEY,
  organization_id  uuid        NOT NULL,
  application_id   uuid        NOT NULL REFERENCES apps.applications (id) ON DELETE CASCADE,
  uri              text        NOT NULL,
  UNIQUE (application_id, uri)
);

CREATE TABLE apps.application_scopes (
  application_id   uuid        NOT NULL REFERENCES apps.applications (id) ON DELETE CASCADE,
  organization_id  uuid        NOT NULL,
  scope_name       text        NOT NULL,
  PRIMARY KEY (application_id, scope_name)
);

DO $$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['applications', 'application_credentials', 'redirect_uris', 'application_scopes'] LOOP
    EXECUTE format('ALTER TABLE apps.%I ENABLE ROW LEVEL SECURITY', t);
    EXECUTE format('ALTER TABLE apps.%I FORCE ROW LEVEL SECURITY', t);
    EXECUTE format($p$CREATE POLICY organization_isolation ON apps.%I TO synvro_app
      USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
      WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)$p$, t);
    EXECUTE format('CREATE POLICY platform_scope ON apps.%I TO synvro_platform USING (true) WITH CHECK (true)', t);
    EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON apps.%I TO synvro_app', t);
    EXECUTE format('GRANT SELECT ON apps.%I TO synvro_platform', t);
  END LOOP;
END $$;
