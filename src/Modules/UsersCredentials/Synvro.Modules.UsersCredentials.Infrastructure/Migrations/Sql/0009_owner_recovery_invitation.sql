-- Module 004, FR-RLM-009: marks the invitation of an owner recovery with the recovery it belongs to (organizations.owner_recoveries). Null for every other invitation.
ALTER TABLE users.invitation_tokens ADD COLUMN owner_recovery_id uuid NULL;
