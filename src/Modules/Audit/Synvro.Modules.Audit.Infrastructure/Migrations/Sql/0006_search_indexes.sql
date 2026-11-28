-- Module 015: indexes for the two search filters that had none (FR-AUD-003): what a record was done to, and the correlation id of a request. Time, actor and action have theirs from
-- migration 0001. Forward-only. Creating an index blocks writes to the audit trail, and with them every audited change, until it is built.

CREATE INDEX ix_audit_target ON audit.audit_events (organization_id, target_id, occurred_at DESC);
CREATE INDEX ix_audit_correlation ON audit.audit_events (organization_id, correlation_id);
