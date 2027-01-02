-- Module 008, FR-APP-002, AS-APP-04: a client may publish its public keys at an address instead of registering them one by one. Forward-only (expand). Null: none.

ALTER TABLE apps.applications
  ADD COLUMN jwks_uri text NULL CHECK (char_length(jwks_uri) <= 2000);
