-- Module 002, FR-PLT-003: the invitation of a platform administrator. The address is personal data: it is kept only while the administrator is Invited. The request id names the
-- one link that still works. Administrators invited before this migration have neither, and cannot be activated.
ALTER TABLE platform.platform_admins ADD COLUMN invitation_email text NULL;
ALTER TABLE platform.platform_admins ADD COLUMN invitation_request_id uuid NULL;
ALTER TABLE platform.platform_admins ADD CONSTRAINT ck_platform_admins_invitation
  CHECK (invitation_email IS NULL OR (status = 'Invited' AND invitation_request_id IS NOT NULL));
