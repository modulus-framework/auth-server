-- The retention job removes idempotency records past their 24 hours (FR-API-003), never those of an organization under legal hold. It reads no answer: only what it needs to find them.
CREATE POLICY retention_read ON core.idempotency_keys FOR SELECT TO synvro_retention USING (true);
CREATE POLICY retention_delete ON core.idempotency_keys FOR DELETE TO synvro_retention USING (created_at < now() - interval '24 hours');
CREATE POLICY legal_hold ON core.idempotency_keys AS RESTRICTIVE FOR DELETE TO synvro_retention USING (NOT organizations.under_legal_hold(organization_id));
REVOKE SELECT ON core.idempotency_keys FROM synvro_retention;
GRANT SELECT (organization_id, key, created_at) ON core.idempotency_keys TO synvro_retention;
