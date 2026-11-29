-- Module 004, FR-PLT-003: marks the invitation of a platform administrator with the request id it was issued for (platform.platform_admins). Null for every other invitation.
ALTER TABLE users.invitation_tokens ADD COLUMN platform_admin_request_id uuid NULL;
