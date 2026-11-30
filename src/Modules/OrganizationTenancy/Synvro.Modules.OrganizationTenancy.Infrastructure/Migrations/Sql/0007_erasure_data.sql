-- Module 001, FR-RLM-010. The shared tables of module 000 are granted here, because its migrations run before the function the policies ask exists. Forward-only (expand).
GRANT USAGE ON SCHEMA core TO synvro_eraser;

CREATE POLICY erasing ON core.outbox_messages TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id, state), DELETE ON core.outbox_messages TO synvro_eraser;

CREATE POLICY erasing ON core.idempotency_keys TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, key), DELETE ON core.idempotency_keys TO synvro_eraser;

-- A step's row is written with its first batch and counts what the batches removed; the step is complete once it has a time.
ALTER TABLE organizations.erasure_steps ALTER COLUMN completed_at DROP NOT NULL;
GRANT UPDATE (items, completed_at) ON organizations.erasure_steps TO synvro_eraser;
