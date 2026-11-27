-- Module 015: deleting client addresses past their period (FR-AUD-001; spec 015 section 9, decided 2026-11-27) finds them by age across all organizations. Forward-only.
CREATE INDEX ix_audit_address_age ON audit.event_addresses (occurred_at);
