-- Module 010, FR-RLM-010 (AS-RLM-36): from the start of an organization's erasure no row of it is created. Forward-only (expand).

CREATE POLICY no_new_data ON mfa.login_challenges AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY no_new_data ON mfa.recovery_codes AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY no_new_data ON mfa.totp_factors AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
