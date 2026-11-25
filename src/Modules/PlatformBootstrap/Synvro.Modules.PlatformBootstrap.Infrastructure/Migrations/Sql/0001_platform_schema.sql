-- Module 002 (platform bootstrap): setup state and platform administrators. All tables are platform-scope (no RLS, no grants to synvro_app): reachable only through
-- PlatformScope (SET LOCAL ROLE synvro_platform), per ADR-002. Further tables (settings, flags, maintenance, break-glass) arrive with their requirements.

CREATE SCHEMA IF NOT EXISTS platform;
GRANT USAGE ON SCHEMA platform TO synvro_platform;

CREATE TABLE platform.setup_state (
  id                       smallint    PRIMARY KEY CHECK (id = 1),
  setup_completed_at       timestamptz NULL,
  token_hash               bytea       NULL,
  token_expires_at         timestamptz NULL,
  platform_organization_id uuid        NULL
);
INSERT INTO platform.setup_state (id) VALUES (1);

CREATE TABLE platform.platform_admins (
  id          uuid        PRIMARY KEY,
  user_ref    uuid        NOT NULL UNIQUE,
  role        text        NOT NULL CHECK (role IN ('platform-owner', 'platform-admin', 'platform-security', 'platform-auditor')),
  status      text        NOT NULL CHECK (status IN ('Invited', 'Active', 'Disabled')),
  invited_by  uuid        NULL,
  created_at  timestamptz NOT NULL DEFAULT now(),
  updated_at  timestamptz NOT NULL DEFAULT now(),
  row_version integer     NOT NULL DEFAULT 1
);
CREATE INDEX ix_platform_admins_owners ON platform.platform_admins (role, status);

GRANT SELECT, UPDATE ON platform.setup_state TO synvro_platform;
GRANT SELECT, INSERT, UPDATE ON platform.platform_admins TO synvro_platform;
