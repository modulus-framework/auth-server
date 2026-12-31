-- Module 008, FR-APP-005 (docs/requirements/proposal-scopes.md point 5): the claims a scope adds to tokens. Forward-only (expand).
-- One claim name belongs to one scope of an organization. The mappings go with their scope.

CREATE TABLE apps.scope_claims (
  id               uuid        PRIMARY KEY,
  organization_id  uuid        NOT NULL,
  scope_id         uuid        NOT NULL REFERENCES apps.scopes (id) ON DELETE CASCADE,
  position         integer     NOT NULL,
  claim            text        NOT NULL CHECK (claim ~ '^[a-z0-9_]{1,64}$'),
  kind             text        NOT NULL CHECK (kind IN ('attribute', 'constant')),
  attribute        text        NULL,
  value            jsonb       NULL,
  CHECK ((kind = 'attribute' AND attribute IS NOT NULL AND value IS NULL) OR (kind = 'constant' AND attribute IS NULL AND value IS NOT NULL))
);
CREATE UNIQUE INDEX ux_scope_claims_claim ON apps.scope_claims (organization_id, claim);
CREATE INDEX ix_scope_claims_scope ON apps.scope_claims (scope_id);

ALTER TABLE apps.scope_claims ENABLE ROW LEVEL SECURITY;
ALTER TABLE apps.scope_claims FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON apps.scope_claims TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON apps.scope_claims TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, DELETE ON apps.scope_claims TO synvro_app;
GRANT SELECT ON apps.scope_claims TO synvro_platform;

-- FR-RLM-010: as for the other apps tables.
CREATE POLICY erasing ON apps.scope_claims TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
CREATE POLICY no_new_data ON apps.scope_claims AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON apps.scope_claims TO synvro_eraser;
