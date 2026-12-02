-- Module 012 consent: schema `consent` (first slice: what a person granted to an application, list and revoke). Forward-only, runs as the migrator (owner) role.
-- Granted scopes, not requested ones. At most one live consent per person and application. RLS with FORCE on app.organization_id (ADR-002); no DELETE for the app role.

CREATE SCHEMA IF NOT EXISTS consent;
GRANT USAGE ON SCHEMA consent TO synvro_app, synvro_platform, synvro_eraser;

CREATE TABLE consent.user_consents (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  user_id         uuid        NOT NULL,
  application_id  uuid        NOT NULL,
  granted_scopes  text[]      NOT NULL CHECK (cardinality(granted_scopes) > 0),
  granted_at      timestamptz NOT NULL,
  expires_at      timestamptz NULL,
  revoked_at      timestamptz NULL,
  revoked_by      uuid        NULL
);
CREATE UNIQUE INDEX ux_user_consents_live ON consent.user_consents (organization_id, user_id, application_id) WHERE revoked_at IS NULL;
CREATE INDEX ix_user_consents_application ON consent.user_consents (organization_id, application_id);

ALTER TABLE consent.user_consents ENABLE ROW LEVEL SECURITY;
ALTER TABLE consent.user_consents FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON consent.user_consents TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON consent.user_consents TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE ON consent.user_consents TO synvro_app;
GRANT SELECT ON consent.user_consents TO synvro_platform;

-- FR-RLM-010: the erasing role may delete the rows of an organization whose erasure has started, and read only what it chooses them by.
CREATE POLICY erasing ON consent.user_consents TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON consent.user_consents TO synvro_eraser;

-- FR-RLM-010 (AS-RLM-36): from the start of an organization's erasure no row of it is created.
CREATE POLICY no_new_data ON consent.user_consents AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
