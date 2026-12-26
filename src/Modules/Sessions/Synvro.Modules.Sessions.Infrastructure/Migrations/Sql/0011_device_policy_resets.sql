-- Module 011, FR-SES-015: the platform returns a locked-out organization to monitor, on a request and two approvals. Organization-scoped (RLS). Only the platform role reaches the
-- table. It holds administrator ids, a reason and a ticket reference.
CREATE TABLE sessions.device_policy_resets (
  id                      uuid        PRIMARY KEY,
  organization_id         uuid        NOT NULL,
  requested_by            uuid        NOT NULL,
  reason                  text        NOT NULL,
  ticket_reference        text        NOT NULL,
  requested_at            timestamptz NOT NULL,
  first_approver          uuid        NULL,
  first_approver_is_owner boolean     NULL,
  second_approver         uuid        NULL,
  closed_at               timestamptz NULL,
  CONSTRAINT ck_device_policy_resets_first CHECK ((first_approver IS NULL) = (first_approver_is_owner IS NULL)),
  CONSTRAINT ck_device_policy_resets_second CHECK (second_approver IS NULL OR (first_approver IS NOT NULL AND closed_at IS NOT NULL)),
  -- NULL <> x is unknown, which a check accepts: an approval not yet given passes.
  CONSTRAINT ck_device_policy_resets_distinct CHECK (first_approver <> requested_by AND second_approver <> requested_by AND second_approver <> first_approver)
);

CREATE UNIQUE INDEX ux_device_policy_resets_open ON sessions.device_policy_resets (organization_id) WHERE closed_at IS NULL;

ALTER TABLE sessions.device_policy_resets ENABLE ROW LEVEL SECURITY;
ALTER TABLE sessions.device_policy_resets FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON sessions.device_policy_resets TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON sessions.device_policy_resets TO synvro_platform USING (true) WITH CHECK (true);
CREATE POLICY erasing ON sessions.device_policy_resets TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON sessions.device_policy_resets TO synvro_eraser;
CREATE POLICY no_new_data ON sessions.device_policy_resets AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

GRANT SELECT, INSERT ON sessions.device_policy_resets TO synvro_platform;
GRANT UPDATE (first_approver, first_approver_is_owner, second_approver, closed_at) ON sessions.device_policy_resets TO synvro_platform;

-- The one change of another organization's policy this allows: its mode, with the version and the time that go with it.
CREATE POLICY platform_scope ON sessions.device_policies TO synvro_platform USING (true) WITH CHECK (mode = 'monitor');
GRANT SELECT ON sessions.device_policies TO synvro_platform;
GRANT UPDATE (mode, reason, row_version, updated_at) ON sessions.device_policies TO synvro_platform;
