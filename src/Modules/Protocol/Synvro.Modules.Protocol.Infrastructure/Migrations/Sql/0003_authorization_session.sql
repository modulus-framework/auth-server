-- Module 007, FR-OID-007 / AS-OID-04 / AS-AUT-05: the SSO session an authorization (token family) was created under, so ending the session can revoke its families.
ALTER TABLE protocol.oidc_authorizations ADD COLUMN session_id uuid;
CREATE INDEX ix_oidc_authorizations_session ON protocol.oidc_authorizations (organization_id, session_id) WHERE session_id IS NOT NULL;
