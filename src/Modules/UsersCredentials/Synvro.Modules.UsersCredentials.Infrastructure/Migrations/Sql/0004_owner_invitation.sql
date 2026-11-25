-- Module 004, FR-RLM-001: marks the invitation of an organization's first owner with the request id it was issued for (organizations.owner_invitations). Null for every other invitation.
ALTER TABLE users.invitation_tokens ADD COLUMN owner_request_id uuid NULL;
