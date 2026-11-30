-- Module 007, FR-RLM-010: the erasing role may delete the rows of an organization whose erasure has started, and read only what it chooses them by. Forward-only (expand).
GRANT USAGE ON SCHEMA protocol TO synvro_eraser;

CREATE POLICY erasing ON protocol.backchannel_logout_deliveries TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON protocol.backchannel_logout_deliveries TO synvro_eraser;

CREATE POLICY erasing ON protocol.consumed_tokens TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, token_id), DELETE ON protocol.consumed_tokens TO synvro_eraser;

CREATE POLICY erasing ON protocol.oidc_tokens TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON protocol.oidc_tokens TO synvro_eraser;

CREATE POLICY erasing ON protocol.oidc_authorizations TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON protocol.oidc_authorizations TO synvro_eraser;

CREATE POLICY erasing ON protocol.oidc_scopes TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON protocol.oidc_scopes TO synvro_eraser;

CREATE POLICY erasing ON protocol.oidc_applications TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON protocol.oidc_applications TO synvro_eraser;
