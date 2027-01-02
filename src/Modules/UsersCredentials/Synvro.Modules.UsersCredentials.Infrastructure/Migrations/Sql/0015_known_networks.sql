-- FR-AUT-006, FR-SES-004: the networks an account has completed a sign-in from, so that a sign-in from a new one is told to its owner. Only the SHA-256 of the address prefix
-- (IPv4 /24, IPv6 /48) is kept, and only for as long as a browser is remembered. Forward-only (expand).

CREATE TABLE users.known_networks (
  user_id          uuid        NOT NULL REFERENCES users.users (id) ON DELETE CASCADE,
  network_hash     bytea       NOT NULL CHECK (octet_length(network_hash) = 32),
  organization_id  uuid        NOT NULL,
  last_seen_at     timestamptz NOT NULL,
  expires_at       timestamptz NOT NULL,
  PRIMARY KEY (user_id, network_hash)
);

ALTER TABLE users.known_networks ENABLE ROW LEVEL SECURITY;
ALTER TABLE users.known_networks FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON users.known_networks TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
GRANT SELECT, INSERT, UPDATE, DELETE ON users.known_networks TO synvro_app;

CREATE POLICY erasing ON users.known_networks TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, user_id), DELETE ON users.known_networks TO synvro_eraser;

CREATE POLICY no_new_data ON users.known_networks AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
