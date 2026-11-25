-- Module 007, FR-OID-008 / AS-OID-11: retention of operational identity data (tokens, authorizations). Security audit-log retention is separate and untouched.
-- OpenIddict records no time for revocation or redemption, so the database stamps it: inactive_at is set once, when status first leaves 'valid'.
ALTER TABLE protocol.oidc_tokens ADD COLUMN inactive_at timestamptz;
ALTER TABLE protocol.oidc_authorizations ADD COLUMN inactive_at timestamptz;

CREATE FUNCTION protocol.stamp_inactive_at() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  IF NEW.status IS NOT DISTINCT FROM 'valid' THEN
    NEW.inactive_at := NULL;
  ELSIF NEW.inactive_at IS NULL THEN
    NEW.inactive_at := now();
  END IF;
  RETURN NEW;
END
$$;

CREATE TRIGGER trg_oidc_tokens_inactive BEFORE INSERT OR UPDATE OF status ON protocol.oidc_tokens FOR EACH ROW EXECUTE FUNCTION protocol.stamp_inactive_at();
CREATE TRIGGER trg_oidc_authorizations_inactive BEFORE INSERT OR UPDATE OF status ON protocol.oidc_authorizations FOR EACH ROW EXECUTE FUNCTION protocol.stamp_inactive_at();

-- Rows already inactive get "now": they are kept for the full retention period from this migration (conservative).
UPDATE protocol.oidc_tokens SET inactive_at = now() WHERE status IS DISTINCT FROM 'valid';
UPDATE protocol.oidc_authorizations SET inactive_at = now() WHERE status IS DISTINCT FROM 'valid';

CREATE INDEX ix_oidc_tokens_inactive ON protocol.oidc_tokens (organization_id, inactive_at) WHERE inactive_at IS NOT NULL;
CREATE INDEX ix_oidc_authorizations_inactive ON protocol.oidc_authorizations (organization_id, inactive_at) WHERE inactive_at IS NOT NULL;
CREATE INDEX ix_oidc_authorizations_adhoc ON protocol.oidc_authorizations (organization_id, creation_date) WHERE type = 'ad-hoc';
