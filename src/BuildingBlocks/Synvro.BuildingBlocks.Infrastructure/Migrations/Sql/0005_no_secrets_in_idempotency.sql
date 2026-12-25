-- FR-AUD-006: until now the response kept to replay the creation of an application held its client secret. Remove it from what is stored. Forward-only.
-- Row security is forced on the table and has no rule for its owner, so it is lifted for this statement and put back in the same transaction.
ALTER TABLE core.idempotency_keys NO FORCE ROW LEVEL SECURITY;
UPDATE core.idempotency_keys SET response = jsonb_set(response, '{clientSecret}', 'null') WHERE response ->> 'clientSecret' IS NOT NULL;
ALTER TABLE core.idempotency_keys FORCE ROW LEVEL SECURITY;
