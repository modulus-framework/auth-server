-- FR-KEY-004, AS-KEY-14..17 (G-44, owner decision 2026-12-06): revoking a key of the Platform Organization needs a request by one platform owner and the approval of a different one.
-- Organization-scoped (RLS), for the Platform Organization only in practice. The request (key, reason, who, when) can never be updated; the approval only sets status, approver and time.
CREATE TABLE keys.platform_key_approvals (
  id                 uuid        PRIMARY KEY,
  organization_id    uuid        NOT NULL,
  kid                text        NOT NULL,
  reason             text        NOT NULL,
  sign_out_everyone  boolean     NOT NULL,
  requested_by       uuid        NOT NULL,
  requested_at       timestamptz NOT NULL,
  expires_at         timestamptz NOT NULL,
  status             text        NOT NULL CHECK (status IN ('Pending', 'Approved', 'Expired')),
  approved_by        uuid        NULL,
  approved_at        timestamptz NULL,
  row_version        integer     NOT NULL DEFAULT 1,
  CONSTRAINT ck_platform_key_approvals_distinct CHECK (approved_by IS NULL OR approved_by <> requested_by),
  CONSTRAINT ck_platform_key_approvals_approved CHECK ((status = 'Approved') = (approved_by IS NOT NULL AND approved_at IS NOT NULL)),
  CONSTRAINT ck_platform_key_approvals_window CHECK (expires_at > requested_at)
);
-- One open request per key, also for requests made at the same time.
CREATE UNIQUE INDEX ux_platform_key_approvals_open ON keys.platform_key_approvals (organization_id, kid) WHERE status = 'Pending';

ALTER TABLE keys.platform_key_approvals ENABLE ROW LEVEL SECURITY;
ALTER TABLE keys.platform_key_approvals FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON keys.platform_key_approvals TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
GRANT SELECT, INSERT ON keys.platform_key_approvals TO synvro_app;
GRANT UPDATE (status, approved_by, approved_at, row_version) ON keys.platform_key_approvals TO synvro_app;

-- Organization erasure (FR-RLM-010): the same rule as the key records. Requests exist for the Platform Organization only, which is never erased, but the rule for every organization-scoped table is uniform.
CREATE POLICY erasing ON keys.platform_key_approvals FOR SELECT TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
CREATE POLICY erasing_delete ON keys.platform_key_approvals FOR DELETE TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id)
    AND EXISTS (SELECT 1 FROM organizations.erasure_steps s WHERE s.organization_id = platform_key_approvals.organization_id AND s.step = 'openbao-keys' AND s.completed_at IS NOT NULL));
GRANT SELECT (organization_id, id), DELETE ON keys.platform_key_approvals TO synvro_eraser;

-- AS-RLM-36: from the start of an organization's erasure no row of it is created.
CREATE POLICY no_new_data ON keys.platform_key_approvals AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
