-- Module 008, FR-APP-010 (owner decision 2026-12-25): per application, whether PKCE is required and which algorithm signs its ID and logout tokens. Expand only: the previous release ignores
-- both columns and keeps requiring PKCE from everyone.
ALTER TABLE apps.applications ADD COLUMN require_pkce boolean NOT NULL DEFAULT true;
ALTER TABLE apps.applications ADD COLUMN id_token_signing_alg text NOT NULL DEFAULT 'ES256' CHECK (id_token_signing_alg IN ('ES256', 'RS256'));
