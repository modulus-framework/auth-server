-- Module 006, FR-RLM-010: the key records of an erased organization. The eraser reads them (the operator's command needs the key names) once the erasure has started, and may delete
-- them only once the keys themselves are recorded as destroyed, whatever the code does. Forward-only (expand).
GRANT USAGE ON SCHEMA keys TO synvro_eraser;

CREATE POLICY erasing ON keys.key_versions FOR SELECT TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
CREATE POLICY erasing_delete ON keys.key_versions FOR DELETE TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id)
    AND EXISTS (SELECT 1 FROM organizations.erasure_steps s WHERE s.organization_id = key_versions.organization_id AND s.step = 'openbao-keys' AND s.completed_at IS NOT NULL));
GRANT SELECT (organization_id, id, vault_ref), DELETE ON keys.key_versions TO synvro_eraser;

CREATE POLICY erasing ON keys.key_events FOR SELECT TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
CREATE POLICY erasing_delete ON keys.key_events FOR DELETE TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id)
    AND EXISTS (SELECT 1 FROM organizations.erasure_steps s WHERE s.organization_id = key_events.organization_id AND s.step = 'openbao-keys' AND s.completed_at IS NOT NULL));
GRANT SELECT (organization_id, id), DELETE ON keys.key_events TO synvro_eraser;
