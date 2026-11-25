-- Module 004 users and credentials: schema `users` (data-model.md), first slice: users, emails, password credentials. Forward-only, runs as the migrator (owner) role.
-- username is `text` with a unique index on lower(username) (equivalent to citext without the extension). Other tables follow with their features (expand migrations).
-- Every table is organization-scoped: RLS with FORCE, policy on app.organization_id (ADR-002). synvro_platform may only SELECT and INSERT (platform setup and invitations create users in the Platform Organization).

CREATE SCHEMA IF NOT EXISTS users;
GRANT USAGE ON SCHEMA users TO synvro_app, synvro_platform;

CREATE TABLE users.users (
  id               uuid        PRIMARY KEY,
  organization_id  uuid        NOT NULL,
  username         text        NOT NULL CHECK (length(btrim(username)) BETWEEN 1 AND 254),
  status           text        NOT NULL CHECK (status IN ('Pending', 'Active', 'Inactive', 'Locked', 'Suspended', 'Archived', 'Deleted')),
  display_name     text        NULL,
  locale           text        NULL,
  timezone         text        NULL,
  attributes_jsonb jsonb       NOT NULL DEFAULT '{}'::jsonb,
  locked_until     timestamptz NULL,
  last_login_at    timestamptz NULL,
  deleted_at       timestamptz NULL,
  status_reason    text        NULL,
  created_at       timestamptz NOT NULL DEFAULT now(),
  updated_at       timestamptz NOT NULL DEFAULT now(),
  row_version      integer     NOT NULL DEFAULT 1
);
CREATE UNIQUE INDEX ux_users_username ON users.users (organization_id, lower(username));
CREATE INDEX ix_users_status ON users.users (organization_id, status);
CREATE INDEX ix_users_paging ON users.users (organization_id, id);

CREATE TABLE users.user_emails (
  id               uuid        PRIMARY KEY,
  organization_id  uuid        NOT NULL,
  user_id          uuid        NOT NULL REFERENCES users.users (id),
  email            text        NOT NULL,
  email_normalized text        NOT NULL,
  is_primary       boolean     NOT NULL,
  verified_at      timestamptz NULL
);
CREATE UNIQUE INDEX ux_user_emails_verified ON users.user_emails (organization_id, email_normalized) WHERE verified_at IS NOT NULL;
CREATE UNIQUE INDEX ux_user_emails_primary ON users.user_emails (user_id) WHERE is_primary;

CREATE TABLE users.password_credentials (
  user_id          uuid        PRIMARY KEY REFERENCES users.users (id),
  organization_id  uuid        NOT NULL,
  hash             text        NOT NULL,
  algorithm        text        NOT NULL,
  needs_rehash     boolean     NOT NULL DEFAULT false,
  changed_at       timestamptz NOT NULL DEFAULT now(),
  failed_attempts  integer     NOT NULL DEFAULT 0,
  last_failed_at   timestamptz NULL
);

DO $$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['users', 'user_emails', 'password_credentials'] LOOP
    EXECUTE format('ALTER TABLE users.%I ENABLE ROW LEVEL SECURITY', t);
    EXECUTE format('ALTER TABLE users.%I FORCE ROW LEVEL SECURITY', t);
    EXECUTE format($p$CREATE POLICY organization_isolation ON users.%I TO synvro_app
      USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
      WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)$p$, t);
    EXECUTE format('CREATE POLICY platform_scope ON users.%I TO synvro_platform USING (true) WITH CHECK (true)', t);
    EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON users.%I TO synvro_app', t);
    EXECUTE format('GRANT SELECT, INSERT ON users.%I TO synvro_platform', t);
  END LOOP;
END $$;
