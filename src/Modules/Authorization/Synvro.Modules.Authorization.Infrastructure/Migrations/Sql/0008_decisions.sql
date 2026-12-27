-- Module 013, FR-AZ-004: the decision log of the evaluate API (spec 013 section 9). Append-only for the application: a decision is never changed or removed
-- except by its organization's erasure. Organization-scoped with RLS (FORCE). Forward-only (expand).
CREATE TABLE authz.decisions (
  id                uuid        NOT NULL PRIMARY KEY,
  organization_id   uuid        NOT NULL,
  at                timestamptz NOT NULL,
  subject           uuid        NOT NULL,
  action            text        NOT NULL CHECK (char_length(action) BETWEEN 1 AND 160),
  decision          text        NOT NULL CHECK (decision IN ('allow', 'deny')),
  reasons           text[]      NOT NULL,
  policy_versions  text[]      NOT NULL DEFAULT '{}',
  caller_type       text        NOT NULL CHECK (caller_type IN ('client', 'user', 'platform_admin', 'system', 'anonymous')),
  caller_id         uuid        NULL
);

CREATE INDEX ix_decisions_org_id ON authz.decisions (organization_id, id DESC);

ALTER TABLE authz.decisions ENABLE ROW LEVEL SECURITY;
ALTER TABLE authz.decisions FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON authz.decisions TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY erasing ON authz.decisions TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
CREATE POLICY no_new_data ON authz.decisions AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform WITH CHECK (NOT organizations.erasure_started(organization_id));

GRANT SELECT, INSERT ON authz.decisions TO synvro_app;
GRANT SELECT (organization_id, id), DELETE ON authz.decisions TO synvro_eraser;
