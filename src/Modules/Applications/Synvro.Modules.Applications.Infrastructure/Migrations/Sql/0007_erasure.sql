-- Module 008, FR-RLM-010: the erasing role may delete the rows of an organization whose erasure has started, and read only what it chooses them by. Forward-only (expand).
GRANT USAGE ON SCHEMA apps TO synvro_eraser;

CREATE POLICY erasing ON apps.application_credentials TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON apps.application_credentials TO synvro_eraser;

CREATE POLICY erasing ON apps.redirect_uris TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON apps.redirect_uris TO synvro_eraser;

CREATE POLICY erasing ON apps.post_logout_uris TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON apps.post_logout_uris TO synvro_eraser;

CREATE POLICY erasing ON apps.application_scopes TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, application_id), DELETE ON apps.application_scopes TO synvro_eraser;

CREATE POLICY erasing ON apps.applications TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON apps.applications TO synvro_eraser;
