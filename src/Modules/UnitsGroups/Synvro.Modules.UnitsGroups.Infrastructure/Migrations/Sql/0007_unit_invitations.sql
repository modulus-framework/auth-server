-- Module 005, FR-ORG-002, AS-ORG-03: invitations to a unit. Forward-only (expand). Only hashes of the token and of the invited address are stored (no mail is sent again from a row).

CREATE TABLE units.unit_invitations (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  unit_id         uuid        NOT NULL,
  email_hash      bytea       NOT NULL CHECK (length(email_hash) = 32),
  role            text        NOT NULL CHECK (role IN ('member', 'unit-admin')),
  token_hash      bytea       NOT NULL UNIQUE CHECK (length(token_hash) = 32),
  invited_by      uuid        NOT NULL,
  created_at      timestamptz NOT NULL,
  expires_at      timestamptz NOT NULL,
  accepted_at     timestamptz NULL,
  accepted_by     uuid        NULL,
  revoked_at      timestamptz NULL
);
CREATE INDEX ix_unit_invitations_unit ON units.unit_invitations (organization_id, unit_id, email_hash);

ALTER TABLE units.unit_invitations ENABLE ROW LEVEL SECURITY;
ALTER TABLE units.unit_invitations FORCE ROW LEVEL SECURITY;

CREATE POLICY organization_isolation ON units.unit_invitations TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON units.unit_invitations TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE, DELETE ON units.unit_invitations TO synvro_app;
GRANT SELECT ON units.unit_invitations TO synvro_platform;

-- FR-RLM-010: erasure.
CREATE POLICY erasing ON units.unit_invitations TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON units.unit_invitations TO synvro_eraser;

-- FR-RLM-010 (AS-RLM-36): from the start of an organization's erasure no row of it is created.
CREATE POLICY no_new_data ON units.unit_invitations AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
