-- Module 016: what delivery needs (FR-API-005). The body to send is kept at most 30 days, for retries and replay, then cleared. Forward-only, expand only.
ALTER TABLE api.webhook_deliveries ADD COLUMN event_type text NOT NULL DEFAULT '';
ALTER TABLE api.webhook_deliveries ADD COLUMN payload jsonb NULL;
-- One delivery of an event to a webhook: the outbox hands an event over at least once.
CREATE UNIQUE INDEX ux_webhook_deliveries_event ON api.webhook_deliveries (organization_id, webhook_id, event_id);
