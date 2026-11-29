-- Module 001, FR-RLM-009: who owned the organization when a recovery was requested. They are told again when the invitation is sent. User ids only; set at the request and never
-- updated (the platform role has no UPDATE grant on this column). Recoveries requested before this migration have none recorded.
ALTER TABLE organizations.owner_recoveries ADD COLUMN requested_owners uuid[] NOT NULL DEFAULT '{}';
