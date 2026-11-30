-- Module 004, FR-RLM-010: the erasing role may delete the rows of an organization whose erasure has started, and read only what it chooses them by. Forward-only (expand).
GRANT USAGE ON SCHEMA users TO synvro_eraser;

CREATE POLICY erasing ON users.password_reset_tokens TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON users.password_reset_tokens TO synvro_eraser;

CREATE POLICY erasing ON users.invitation_tokens TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON users.invitation_tokens TO synvro_eraser;

CREATE POLICY erasing ON users.registration_tokens TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON users.registration_tokens TO synvro_eraser;

CREATE POLICY erasing ON users.known_browsers TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, user_id), DELETE ON users.known_browsers TO synvro_eraser;

CREATE POLICY erasing ON users.lockout_notices TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, user_id), DELETE ON users.lockout_notices TO synvro_eraser;

CREATE POLICY erasing ON users.password_history TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON users.password_history TO synvro_eraser;

CREATE POLICY erasing ON users.password_credentials TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, user_id), DELETE ON users.password_credentials TO synvro_eraser;

CREATE POLICY erasing ON users.user_emails TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON users.user_emails TO synvro_eraser;

CREATE POLICY erasing ON users.users TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON users.users TO synvro_eraser;
