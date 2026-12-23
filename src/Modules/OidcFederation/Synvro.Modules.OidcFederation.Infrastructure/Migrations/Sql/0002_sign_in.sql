-- Module 014, sign-in with a provider (FR-FED-002, FR-FED-003). `external_accounts` links a provider's subject to a person; `sign_in_states` holds what is in flight:
-- a browser sent to the provider ('redirect'), a link waiting for the person to sign in here ('link'), and the second step of a sign-in that started at a provider ('second-step').
-- Only hashes of the values a browser holds are stored. Forward-only, runs as the migrator (owner) role; RLS with FORCE on app.organization_id (ADR-002).

CREATE TABLE federation.external_accounts (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  user_id         uuid        NOT NULL,
  idp_id          uuid        NOT NULL REFERENCES federation.identity_providers (id) ON DELETE CASCADE,
  subject         text        NOT NULL CHECK (length(subject) BETWEEN 1 AND 255),
  linked_at       timestamptz NOT NULL DEFAULT now(),
  last_login_at   timestamptz NULL
);
CREATE UNIQUE INDEX ux_external_accounts_subject ON federation.external_accounts (idp_id, subject);
CREATE UNIQUE INDEX ux_external_accounts_user ON federation.external_accounts (organization_id, user_id, idp_id);

CREATE TABLE federation.sign_in_states (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  idp_id          uuid        NULL REFERENCES federation.identity_providers (id) ON DELETE CASCADE,
  kind            text        NOT NULL CHECK (kind IN ('redirect', 'link', 'second-step')),
  key_hash        bytea       NOT NULL,
  user_id         uuid        NULL,
  subject         text        NULL,
  return_url      text        NULL,
  challenge_hash  bytea       NULL,
  expires_at      timestamptz NOT NULL
);
CREATE UNIQUE INDEX ux_sign_in_states_key ON federation.sign_in_states (organization_id, kind, key_hash);
CREATE INDEX ix_sign_in_states_expiry ON federation.sign_in_states (organization_id, expires_at);

DO $$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['external_accounts', 'sign_in_states'] LOOP
    EXECUTE format('ALTER TABLE federation.%I ENABLE ROW LEVEL SECURITY', t);
    EXECUTE format('ALTER TABLE federation.%I FORCE ROW LEVEL SECURITY', t);
    EXECUTE format('CREATE POLICY organization_isolation ON federation.%I TO synvro_app USING (organization_id = NULLIF(current_setting(''app.organization_id'', true), '''')::uuid) WITH CHECK (organization_id = NULLIF(current_setting(''app.organization_id'', true), '''')::uuid)', t);
    EXECUTE format('CREATE POLICY platform_scope ON federation.%I TO synvro_platform USING (true) WITH CHECK (true)', t);
    EXECUTE format('CREATE POLICY erasing ON federation.%I TO synvro_eraser USING (organization_id = NULLIF(current_setting(''app.organization_id'', true), '''')::uuid AND organizations.erasure_started(organization_id))', t);
    EXECUTE format('CREATE POLICY no_new_data ON federation.%I AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform WITH CHECK (NOT organizations.erasure_started(organization_id))', t);
    EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON federation.%I TO synvro_app', t);
    EXECUTE format('GRANT SELECT ON federation.%I TO synvro_platform', t);
    EXECUTE format('GRANT SELECT (organization_id, id), DELETE ON federation.%I TO synvro_eraser', t);
  END LOOP;
END $$;
