-- Module 001, FR-RLM-001: the owner invitation of a normal organization, one row per organization. The address is personal data: it stays only until an owner accepts.
-- Organization-scoped (RLS). The platform role creates, renews and purges the row; the application role may only record the acceptance, in the transaction that redeems the invitation.
CREATE TABLE organizations.owner_invitations (
  organization_id  uuid        PRIMARY KEY,
  email            text        NULL,
  request_id       uuid        NOT NULL,
  accepted_user_id uuid        NULL,
  accepted_at      timestamptz NULL,
  created_at       timestamptz NOT NULL,
  updated_at       timestamptz NOT NULL,
  CONSTRAINT ck_owner_invitations_accepted CHECK ((accepted_at IS NULL) = (accepted_user_id IS NULL)),
  CONSTRAINT ck_owner_invitations_email CHECK ((accepted_at IS NULL) = (email IS NOT NULL))
);

ALTER TABLE organizations.owner_invitations ENABLE ROW LEVEL SECURITY;
ALTER TABLE organizations.owner_invitations FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON organizations.owner_invitations TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON organizations.owner_invitations TO synvro_platform USING (true) WITH CHECK (true);

GRANT SELECT ON organizations.owner_invitations TO synvro_app;
GRANT UPDATE (email, accepted_user_id, accepted_at, updated_at) ON organizations.owner_invitations TO synvro_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON organizations.owner_invitations TO synvro_platform;
