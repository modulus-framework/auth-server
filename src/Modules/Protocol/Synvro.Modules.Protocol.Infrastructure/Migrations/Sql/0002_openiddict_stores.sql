-- Module 007 protocol: OpenIddict stores (FR-OID-008, spike S1 E5). Mirrors the EF model of ProtocolDbContext, with organization_id on every table and uniqueness per organization.
-- Forward-only, runs as the migrator (owner) role. RLS with FORCE on app.organization_id (ADR-002), same policy template as 0001.

CREATE TABLE protocol.oidc_applications (
  id                      uuid  PRIMARY KEY,
  organization_id         uuid  NOT NULL,
  application_type        text,
  client_id               text,
  client_secret           text,
  client_type             text,
  concurrency_token       text,
  consent_type            text,
  display_name            text,
  display_names           text,
  json_web_key_set        text,
  permissions             text,
  post_logout_redirect_uris text,
  properties              text,
  redirect_uris           text,
  requirements            text,
  settings                text
);
CREATE UNIQUE INDEX ux_oidc_applications_client ON protocol.oidc_applications (organization_id, client_id);

CREATE TABLE protocol.oidc_authorizations (
  id                uuid  PRIMARY KEY,
  organization_id   uuid  NOT NULL,
  application_id    uuid  REFERENCES protocol.oidc_applications (id) ON DELETE CASCADE,
  concurrency_token text,
  creation_date     timestamptz,
  properties        text,
  scopes            text,
  status            text,
  subject           text,
  type              text
);
CREATE INDEX ix_oidc_authorizations_lookup ON protocol.oidc_authorizations (application_id, status, subject, type);

CREATE TABLE protocol.oidc_scopes (
  id                uuid  PRIMARY KEY,
  organization_id   uuid  NOT NULL,
  concurrency_token text,
  description       text,
  descriptions      text,
  display_name      text,
  display_names     text,
  name              text,
  properties        text,
  resources         text
);
CREATE UNIQUE INDEX ux_oidc_scopes_name ON protocol.oidc_scopes (organization_id, name);

CREATE TABLE protocol.oidc_tokens (
  id                uuid  PRIMARY KEY,
  organization_id   uuid  NOT NULL,
  application_id    uuid  REFERENCES protocol.oidc_applications (id) ON DELETE CASCADE,
  authorization_id  uuid  REFERENCES protocol.oidc_authorizations (id) ON DELETE CASCADE,
  concurrency_token text,
  creation_date     timestamptz,
  expiration_date   timestamptz,
  payload           text,
  properties        text,
  redemption_date   timestamptz,
  reference_id      text,
  status            text,
  subject           text,
  type              text
);
CREATE UNIQUE INDEX ux_oidc_tokens_reference ON protocol.oidc_tokens (reference_id) WHERE reference_id IS NOT NULL;
CREATE INDEX ix_oidc_tokens_lookup ON protocol.oidc_tokens (application_id, status, subject, type);
CREATE INDEX ix_oidc_tokens_authorization ON protocol.oidc_tokens (authorization_id);
CREATE INDEX ix_oidc_tokens_organization_expiry ON protocol.oidc_tokens (organization_id, expiration_date);

DO $$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['oidc_applications', 'oidc_authorizations', 'oidc_scopes', 'oidc_tokens'] LOOP
    EXECUTE format('ALTER TABLE protocol.%I ENABLE ROW LEVEL SECURITY', t);
    EXECUTE format('ALTER TABLE protocol.%I FORCE ROW LEVEL SECURITY', t);
    EXECUTE format($p$CREATE POLICY organization_isolation ON protocol.%I TO synvro_app
      USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
      WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)$p$, t);
    EXECUTE format('CREATE POLICY platform_scope ON protocol.%I TO synvro_platform USING (true) WITH CHECK (true)', t);
    EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON protocol.%I TO synvro_app', t);
    EXECUTE format('GRANT SELECT ON protocol.%I TO synvro_platform', t);
  END LOOP;
END $$;
