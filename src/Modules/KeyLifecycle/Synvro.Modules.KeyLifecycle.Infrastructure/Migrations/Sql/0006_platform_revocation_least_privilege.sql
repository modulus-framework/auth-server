-- G-44 (owner decision, 2026-12-06): migration 0005 gave synvro_platform UPDATE on every column of keys.key_versions. Revoking a key sets five columns only, so the grant narrows to those.
-- The platform login cannot change key material (vault_ref, wrapped_key, public_jwk), the key's organization, purpose, algorithm or the destroyed state, and still cannot DELETE. Forward-only: 0005 is released.
REVOKE UPDATE ON keys.key_versions FROM synvro_platform;
GRANT UPDATE (state, revoked_at, revoked_reason, updated_at, row_version) ON keys.key_versions TO synvro_platform;
