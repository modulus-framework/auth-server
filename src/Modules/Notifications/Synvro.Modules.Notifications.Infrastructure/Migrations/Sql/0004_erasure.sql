-- Module 003, FR-RLM-010: the erasing role may delete the rows of an organization whose erasure has started, and read only what it chooses them by. Forward-only (expand).
GRANT USAGE ON SCHEMA notify TO synvro_eraser;

CREATE POLICY erasing ON notify.deliveries TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON notify.deliveries TO synvro_eraser;

CREATE POLICY erasing ON notify.template_versions TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, template_id), DELETE ON notify.template_versions TO synvro_eraser;

CREATE POLICY erasing ON notify.templates TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON notify.templates TO synvro_eraser;

CREATE POLICY erasing ON notify.email_settings TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id), DELETE ON notify.email_settings TO synvro_eraser;
