-- Module 010 MFA (first slice: TOTP factor, FR-MFA-001/002). Forward-only, runs as the migrator (owner) role.
-- The secret is stored sealed (AES-256-GCM, bound to organization and user); RLS with FORCE on app.organization_id (ADR-002).
-- No DELETE for the app role yet: removal of a factor (FR-MFA-004) comes with its own slice.

CREATE SCHEMA IF NOT EXISTS mfa;
GRANT USAGE ON SCHEMA mfa TO synvro_app, synvro_platform;

CREATE TABLE mfa.totp_factors (
  id                   uuid        PRIMARY KEY,
  organization_id      uuid        NOT NULL,
  user_id              uuid        NOT NULL,
  secret_cipher        bytea       NOT NULL,
  status               text        NOT NULL CHECK (status IN ('Pending', 'Active')),
  last_step            bigint      NULL,
  failures             integer     NOT NULL DEFAULT 0,
  failure_window_start timestamptz NULL,
  locked_until         timestamptz NULL,
  created_at           timestamptz NOT NULL DEFAULT now(),
  confirmed_at         timestamptz NULL,
  UNIQUE (organization_id, user_id)
);

ALTER TABLE mfa.totp_factors ENABLE ROW LEVEL SECURITY;
ALTER TABLE mfa.totp_factors FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON mfa.totp_factors TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON mfa.totp_factors TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE ON mfa.totp_factors TO synvro_app;
GRANT SELECT ON mfa.totp_factors TO synvro_platform;
