-- Module 006 key-lifecycle: schema `keys` (first slice: signing keys on OpenBao Transit). Forward-only, runs as the migrator (owner) role.
-- Private key material is never here: `vault_ref` is the Transit key name. PostgreSQL is the authoritative source of key state; JWKS and validation never call OpenBao (ADR-006).
CREATE SCHEMA IF NOT EXISTS keys;
GRANT USAGE ON SCHEMA keys TO synvro_app, synvro_platform;

CREATE TABLE keys.key_versions (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  kid             text        NOT NULL UNIQUE,
  purpose         text        NOT NULL CHECK (purpose IN ('signing', 'encryption')),
  algorithm       text        NOT NULL CHECK (algorithm IN ('ES256', 'RS256', 'EdDSA', 'ECDH-ES+A256GCM')),
  state           text        NOT NULL CHECK (state IN ('Generated', 'Active', 'Retiring', 'Retired', 'Revoked', 'Destroyed')),
  public_jwk      jsonb       NOT NULL,
  vault_ref       text        NOT NULL,
  activate_at     timestamptz NULL,
  retire_at       timestamptz NULL,
  retired_at      timestamptz NULL,
  revoked_at      timestamptz NULL,
  revoked_reason  text        NULL,
  destroyed_at    timestamptz NULL,
  created_at      timestamptz NOT NULL DEFAULT now(),
  updated_at      timestamptz NOT NULL DEFAULT now(),
  row_version     integer     NOT NULL DEFAULT 1
);
-- Exactly one Active key per (organization, purpose, algorithm), enforced by the database.
CREATE UNIQUE INDEX ux_key_versions_one_active ON keys.key_versions (organization_id, purpose, algorithm) WHERE state = 'Active';
CREATE INDEX ix_key_versions_state ON keys.key_versions (organization_id, state);

CREATE TABLE keys.key_events (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  kid             text        NOT NULL,
  event           text        NOT NULL CHECK (event IN ('generated', 'activated', 'retiring', 'retired', 'revoked', 'destroyed', 'rotated')),
  actor_id        uuid        NULL,
  reason          text        NULL,
  at              timestamptz NOT NULL
);
CREATE INDEX ix_key_events_kid ON keys.key_events (organization_id, kid);

DO $$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['key_versions', 'key_events'] LOOP
    EXECUTE format('ALTER TABLE keys.%I ENABLE ROW LEVEL SECURITY', t);
    EXECUTE format('ALTER TABLE keys.%I FORCE ROW LEVEL SECURITY', t);
    EXECUTE format($p$CREATE POLICY organization_isolation ON keys.%I TO synvro_app
      USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
      WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)$p$, t);
    EXECUTE format('CREATE POLICY platform_scope ON keys.%I TO synvro_platform USING (true) WITH CHECK (true)', t);
    EXECUTE format('GRANT SELECT ON keys.%I TO synvro_platform', t);
  END LOOP;
END $$;
-- The application role never deletes keys (destruction is an operator step) and never edits events.
GRANT SELECT, INSERT, UPDATE ON keys.key_versions TO synvro_app;
GRANT SELECT, INSERT ON keys.key_events TO synvro_app;
