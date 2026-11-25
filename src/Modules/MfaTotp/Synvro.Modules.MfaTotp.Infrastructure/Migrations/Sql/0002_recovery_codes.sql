-- Module 010, FR-MFA-003: recovery codes. Only the SHA-256 of the normalised code is stored (80 random bits). Regenerating deletes the whole old set.
CREATE TABLE mfa.recovery_codes (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  user_id         uuid        NOT NULL,
  code_hash       bytea       NOT NULL CHECK (length(code_hash) = 32),
  created_at      timestamptz NOT NULL DEFAULT now(),
  used_at         timestamptz NULL,
  UNIQUE (organization_id, user_id, code_hash)
);

ALTER TABLE mfa.recovery_codes ENABLE ROW LEVEL SECURITY;
ALTER TABLE mfa.recovery_codes FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON mfa.recovery_codes TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON mfa.recovery_codes TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE, DELETE ON mfa.recovery_codes TO synvro_app;
GRANT SELECT ON mfa.recovery_codes TO synvro_platform;
