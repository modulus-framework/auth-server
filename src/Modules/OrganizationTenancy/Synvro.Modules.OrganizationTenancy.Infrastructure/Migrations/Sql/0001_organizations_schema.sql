-- Module 001 organization-tenancy: schema `organizations` (data-model.md). Forward-only, runs as the migrator (owner) role.
-- Platform-scope tables (organizations, organization_domains, reserved_slugs, organization_tombstones) have no RLS and NO privileges for synvro_app:
-- they are reachable only through PlatformScope (SET LOCAL ROLE synvro_platform), per ADR-002 and spike S3. provisioning_runs is organization-scoped (RLS).

CREATE SCHEMA IF NOT EXISTS organizations;
GRANT USAGE ON SCHEMA organizations TO synvro_app, synvro_platform;

CREATE TABLE organizations.organizations (
  id                  uuid        PRIMARY KEY,
  slug                text        NOT NULL CHECK (slug ~ '^[a-z][a-z0-9-]{2,30}[a-z0-9]$'),
  name                text        NOT NULL CHECK (length(btrim(name)) BETWEEN 1 AND 120),
  status              text        NOT NULL CHECK (status IN ('Provisioning', 'Active', 'Suspended', 'Archived', 'PendingDeletion', 'Deleted')),
  primary_hostname    text        NOT NULL CHECK (primary_hostname = lower(primary_hostname)),
  issuer              text        NOT NULL,
  settings_jsonb      jsonb       NOT NULL DEFAULT '{}'::jsonb,
  settings_version    integer     NOT NULL DEFAULT 1,
  status_reason       text        NULL,
  pending_deletion_at timestamptz NULL,
  delete_after        timestamptz NULL,
  created_by          uuid        NULL,
  created_at          timestamptz NOT NULL DEFAULT now(),
  updated_at          timestamptz NOT NULL DEFAULT now(),
  row_version         integer     NOT NULL DEFAULT 1,
  CONSTRAINT ck_organizations_issuer CHECK (issuer = 'https://' || primary_hostname || '/')
);
CREATE UNIQUE INDEX ux_organizations_slug ON organizations.organizations (lower(slug));
CREATE UNIQUE INDEX ux_organizations_primary_hostname ON organizations.organizations (primary_hostname);
CREATE UNIQUE INDEX ux_organizations_issuer ON organizations.organizations (issuer);
CREATE INDEX ix_organizations_status ON organizations.organizations (status);

CREATE TABLE organizations.organization_domains (
  id                       uuid        PRIMARY KEY,
  organization_id          uuid        NOT NULL REFERENCES organizations.organizations (id),
  hostname                 text        NOT NULL CHECK (hostname = lower(hostname)),
  kind                     text        NOT NULL CHECK (kind IN ('primary', 'alias', 'custom')),
  verified_at              timestamptz NULL,
  verification_token_hash  bytea       NULL
);
CREATE UNIQUE INDEX ux_organization_domains_hostname ON organizations.organization_domains (hostname);
CREATE INDEX ix_organization_domains_organization ON organizations.organization_domains (organization_id);

CREATE TABLE organizations.reserved_slugs (
  slug            text        PRIMARY KEY CHECK (slug = lower(slug)),
  reason          text        NOT NULL,
  reserved_until  timestamptz NULL
);
INSERT INTO organizations.reserved_slugs (slug, reason) VALUES
  ('auth', 'platform'), ('admin', 'platform'), ('api', 'platform'), ('www', 'platform'), ('platform', 'platform'), ('console', 'platform'),
  ('account', 'platform'), ('static', 'platform'), ('assets', 'platform'), ('connect', 'platform'), ('health', 'platform'), ('metrics', 'platform'),
  ('scim', 'platform'), ('saml', 'platform');

CREATE TABLE organizations.organization_tombstones (
  organization_id      uuid        PRIMARY KEY,
  slug                 text        NOT NULL,
  hostnames            text[]      NOT NULL,
  deleted_at           timestamptz NOT NULL,
  slug_reserved_until  timestamptz NOT NULL
);

CREATE TABLE organizations.provisioning_runs (
  id               uuid        PRIMARY KEY,
  organization_id  uuid        NOT NULL,
  step             text        NOT NULL CHECK (step IN ('hostname', 'issuer', 'keys', 'rbac-defaults', 'console-client', 'notifications-defaults', 'activate')),
  state            text        NOT NULL CHECK (state IN ('Pending', 'Done', 'Failed', 'Compensated')),
  attempts         integer     NOT NULL DEFAULT 0,
  last_error       text        NULL,
  started_at       timestamptz NOT NULL,
  completed_at     timestamptz NULL,
  CONSTRAINT ux_provisioning_runs_step UNIQUE (organization_id, step)
);

ALTER TABLE organizations.provisioning_runs ENABLE ROW LEVEL SECURITY;
ALTER TABLE organizations.provisioning_runs FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON organizations.provisioning_runs TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON organizations.provisioning_runs TO synvro_platform USING (true) WITH CHECK (true);

-- synvro_app gets nothing on the platform-scope tables. synvro_platform: resolution reads, administrative writes (each entry into the scope is audited).
GRANT SELECT, INSERT, UPDATE ON organizations.organizations TO synvro_platform;
GRANT SELECT, INSERT, UPDATE, DELETE ON organizations.organization_domains TO synvro_platform;
GRANT SELECT, INSERT, UPDATE, DELETE ON organizations.reserved_slugs TO synvro_platform;
GRANT SELECT, INSERT ON organizations.organization_tombstones TO synvro_platform;
GRANT SELECT, INSERT, UPDATE ON organizations.provisioning_runs TO synvro_app, synvro_platform;
