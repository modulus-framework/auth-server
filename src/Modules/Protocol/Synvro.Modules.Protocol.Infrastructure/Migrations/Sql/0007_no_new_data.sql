-- Module 007, FR-RLM-010 (AS-RLM-36): from the start of an organization's erasure no row of it is created. Forward-only (expand).

CREATE POLICY no_new_data ON protocol.backchannel_logout_deliveries AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY no_new_data ON protocol.consumed_tokens AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY no_new_data ON protocol.oidc_tokens AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY no_new_data ON protocol.oidc_authorizations AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY no_new_data ON protocol.oidc_scopes AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY no_new_data ON protocol.oidc_applications AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
