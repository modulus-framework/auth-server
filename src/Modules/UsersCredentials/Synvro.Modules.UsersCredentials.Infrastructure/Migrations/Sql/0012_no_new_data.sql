-- Module 004, FR-RLM-010 (AS-RLM-36): from the start of an organization's erasure no row of it is created. Forward-only (expand).

CREATE POLICY no_new_data ON users.password_reset_tokens AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY no_new_data ON users.invitation_tokens AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY no_new_data ON users.registration_tokens AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY no_new_data ON users.known_browsers AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY no_new_data ON users.lockout_notices AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY no_new_data ON users.password_history AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY no_new_data ON users.password_credentials AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY no_new_data ON users.user_emails AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY no_new_data ON users.users AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
