-- Module 011, FR-SES-005 (ADR-019): devices enrolled with a public key whose possession was proven, and the single-use challenges for that proof. Forward-only (expand).
CREATE TABLE sessions.device_registrations (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  user_id         uuid        NOT NULL,
  state           text        NOT NULL CHECK (state IN ('Pending', 'Approved', 'Suspended', 'Revoked', 'Rejected', 'Expired')),
  proof_type      text        NOT NULL CHECK (proof_type IN ('webcrypto-p256', 'webauthn', 'native-key')),
  public_key_jwk  jsonb       NOT NULL,
  key_thumbprint  text        NOT NULL,
  label           text        NOT NULL CHECK (length(label) BETWEEN 1 AND 100),
  requested_at    timestamptz NOT NULL,
  expires_at      timestamptz NULL,
  decided_by      uuid        NULL,
  decided_at      timestamptz NULL,
  last_proof_at   timestamptz NULL,
  revoked_at      timestamptz NULL
);
CREATE UNIQUE INDEX ux_device_key ON sessions.device_registrations (organization_id, key_thumbprint);
CREATE INDEX ix_device_person ON sessions.device_registrations (organization_id, user_id, state);

CREATE TABLE sessions.device_challenges (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  user_id         uuid        NOT NULL,
  purpose         text        NOT NULL,
  nonce_hash      bytea       NOT NULL,
  expires_at      timestamptz NOT NULL
);
CREATE INDEX ix_device_challenge_person ON sessions.device_challenges (organization_id, user_id, expires_at);

ALTER TABLE sessions.device_registrations ENABLE ROW LEVEL SECURITY;
ALTER TABLE sessions.device_registrations FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON sessions.device_registrations TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY erasing ON sessions.device_registrations TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON sessions.device_registrations TO synvro_eraser;
CREATE POLICY no_new_data ON sessions.device_registrations AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

ALTER TABLE sessions.device_challenges ENABLE ROW LEVEL SECURITY;
ALTER TABLE sessions.device_challenges FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON sessions.device_challenges TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY erasing ON sessions.device_challenges TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON sessions.device_challenges TO synvro_eraser;
CREATE POLICY no_new_data ON sessions.device_challenges AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

-- DELETE: a used or expired challenge goes, and a deleted person's devices go (ADR-018).
GRANT SELECT, INSERT, UPDATE, DELETE ON sessions.device_registrations TO synvro_app;
GRANT SELECT, INSERT, DELETE ON sessions.device_challenges TO synvro_app;
