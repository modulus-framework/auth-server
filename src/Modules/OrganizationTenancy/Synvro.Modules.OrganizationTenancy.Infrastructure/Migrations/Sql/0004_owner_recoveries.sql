-- Module 001, FR-RLM-009: recovery of an organization whose owner lost access. The address is personal data: it exists only while the recovery is open.
-- Organization-scoped (RLS). Only the platform role reaches the table; the application role gets nothing. The checks mirror the domain rules that a single row can express
-- (which of the two approvers is a platform owner is checked by the domain only).
CREATE TABLE organizations.owner_recoveries (
  id                      uuid        PRIMARY KEY,
  organization_id         uuid        NOT NULL,
  status                  text        NOT NULL CHECK (status IN ('AwaitingApproval', 'Waiting', 'Invited', 'Accepted', 'Cancelled', 'Expired')),
  email                   text        NULL,
  reason                  text        NOT NULL,
  ticket_reference        text        NOT NULL,
  requested_by            uuid        NOT NULL,
  first_approver          uuid        NULL,
  first_approver_is_owner boolean     NULL,
  second_approver         uuid        NULL,
  requested_at            timestamptz NOT NULL,
  approved_at             timestamptz NULL,
  invitation_expires_at   timestamptz NULL,
  closed_at               timestamptz NULL,
  row_version             integer     NOT NULL DEFAULT 1,
  CONSTRAINT ck_owner_recoveries_email CHECK ((email IS NOT NULL) = (status IN ('AwaitingApproval', 'Waiting', 'Invited'))),
  CONSTRAINT ck_owner_recoveries_closed CHECK ((closed_at IS NULL) = (status IN ('AwaitingApproval', 'Waiting', 'Invited'))),
  CONSTRAINT ck_owner_recoveries_first_approval CHECK ((first_approver IS NULL) = (first_approver_is_owner IS NULL)),
  CONSTRAINT ck_owner_recoveries_second_approval CHECK ((second_approver IS NULL) = (approved_at IS NULL) AND (second_approver IS NULL OR first_approver IS NOT NULL)),
  -- NULL <> x is unknown, which a check accepts: an approval not yet given passes.
  CONSTRAINT ck_owner_recoveries_distinct CHECK (first_approver <> requested_by AND second_approver <> requested_by AND second_approver <> first_approver),
  CONSTRAINT ck_owner_recoveries_approved CHECK (
    (status <> 'AwaitingApproval' OR second_approver IS NULL) AND (status NOT IN ('Waiting', 'Invited', 'Accepted') OR second_approver IS NOT NULL)),
  CONSTRAINT ck_owner_recoveries_invited CHECK (
    (status NOT IN ('AwaitingApproval', 'Waiting') OR invitation_expires_at IS NULL) AND (status NOT IN ('Invited', 'Accepted') OR invitation_expires_at IS NOT NULL))
);

-- AS-RLM-22: at most one open recovery per organization, also for requests made at the same time.
CREATE UNIQUE INDEX ux_owner_recoveries_open ON organizations.owner_recoveries (organization_id) WHERE status IN ('AwaitingApproval', 'Waiting', 'Invited');
CREATE INDEX ix_owner_recoveries_organization ON organizations.owner_recoveries (organization_id, requested_at);

ALTER TABLE organizations.owner_recoveries ENABLE ROW LEVEL SECURITY;
ALTER TABLE organizations.owner_recoveries FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON organizations.owner_recoveries TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON organizations.owner_recoveries TO synvro_platform USING (true) WITH CHECK (true);

-- What was requested (organization, requester, reason, ticket, time) cannot be updated. The address can only be erased by the repository; DELETE is for removing the organization.
GRANT SELECT, INSERT, DELETE ON organizations.owner_recoveries TO synvro_platform;
GRANT UPDATE (status, email, first_approver, first_approver_is_owner, second_approver, approved_at, invitation_expires_at, closed_at, row_version)
  ON organizations.owner_recoveries TO synvro_platform;
