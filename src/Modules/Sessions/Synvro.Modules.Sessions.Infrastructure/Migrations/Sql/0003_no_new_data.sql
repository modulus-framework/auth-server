-- Module 011, FR-RLM-010 (AS-RLM-36): from the start of an organization's erasure no row of it is created. Forward-only (expand).

CREATE POLICY no_new_data ON sessions.sessions AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
