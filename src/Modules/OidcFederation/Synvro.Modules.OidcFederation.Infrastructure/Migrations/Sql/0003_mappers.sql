-- Module 014, claim mappers (FR-FED-006): which claims of a provider are copied into custom attributes. Forward-only, runs as the migrator (owner) role; RLS with FORCE (ADR-002).

CREATE TABLE federation.idp_mappers (
  id               uuid PRIMARY KEY,
  organization_id  uuid NOT NULL,
  idp_id           uuid NOT NULL REFERENCES federation.identity_providers (id) ON DELETE CASCADE,
  source_claim     text NOT NULL CHECK (length(source_claim) BETWEEN 1 AND 128),
  target_attribute text NOT NULL CHECK (length(target_attribute) BETWEEN 1 AND 64),
  mode             text NOT NULL CHECK (mode IN ('import', 'sync-on-login'))
);
CREATE UNIQUE INDEX ux_idp_mappers_target ON federation.idp_mappers (idp_id, target_attribute);

ALTER TABLE federation.idp_mappers ENABLE ROW LEVEL SECURITY;
ALTER TABLE federation.idp_mappers FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON federation.idp_mappers TO synvro_app USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid) WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON federation.idp_mappers TO synvro_platform USING (true) WITH CHECK (true);
CREATE POLICY erasing ON federation.idp_mappers TO synvro_eraser USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
CREATE POLICY no_new_data ON federation.idp_mappers AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform WITH CHECK (NOT organizations.erasure_started(organization_id));
GRANT SELECT, INSERT, UPDATE, DELETE ON federation.idp_mappers TO synvro_app;
GRANT SELECT ON federation.idp_mappers TO synvro_platform;
GRANT SELECT (organization_id, id), DELETE ON federation.idp_mappers TO synvro_eraser;
