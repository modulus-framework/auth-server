-- Module 011, FR-RLM-010: the erasing role may delete the rows of an organization whose erasure has started, and read only what it chooses them by. Forward-only (expand).
GRANT USAGE ON SCHEMA sessions TO synvro_eraser;

CREATE POLICY erasing ON sessions.sessions TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON sessions.sessions TO synvro_eraser;
