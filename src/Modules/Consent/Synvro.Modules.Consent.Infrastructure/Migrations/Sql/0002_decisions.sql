-- Module 012: the single-use decision between the consent screen and the authorization endpoint (FR-CNS-001, FR-CNS-002). Forward-only. Only hashes of the browser's value and of the request are kept.

CREATE TABLE consent.decisions (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  user_id         uuid        NOT NULL,
  session_id      uuid        NOT NULL,
  application_id  uuid        NOT NULL,
  token_hash      bytea       NOT NULL UNIQUE,
  request_hash    bytea       NOT NULL,
  scopes          text[]      NOT NULL,
  expires_at      timestamptz NOT NULL
);
CREATE INDEX ix_decisions_user ON consent.decisions (organization_id, user_id);

ALTER TABLE consent.decisions ENABLE ROW LEVEL SECURITY;
ALTER TABLE consent.decisions FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON consent.decisions TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON consent.decisions TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, DELETE ON consent.decisions TO synvro_app;
GRANT SELECT ON consent.decisions TO synvro_platform;

CREATE POLICY erasing ON consent.decisions TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON consent.decisions TO synvro_eraser;

CREATE POLICY no_new_data ON consent.decisions AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
