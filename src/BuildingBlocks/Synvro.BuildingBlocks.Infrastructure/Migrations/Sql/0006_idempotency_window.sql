-- A key stands for its request for 24 hours (FR-API-003). A later request with the same key takes the row over, until the retention job has removed it.
GRANT UPDATE (request_hash, response_type, response, created_at) ON core.idempotency_keys TO synvro_app, synvro_platform;
