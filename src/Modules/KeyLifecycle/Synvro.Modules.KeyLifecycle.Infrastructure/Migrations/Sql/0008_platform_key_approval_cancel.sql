-- FR-KEY-004, AS-KEY-19 (G-44): an open request to revoke a platform key can be cancelled by a platform owner. Forward-only (expand): a new status and who/when; nothing existing changes meaning.
ALTER TABLE keys.platform_key_approvals DROP CONSTRAINT platform_key_approvals_status_check;
ALTER TABLE keys.platform_key_approvals ADD CONSTRAINT platform_key_approvals_status_check CHECK (status IN ('Pending', 'Approved', 'Expired', 'Cancelled'));
ALTER TABLE keys.platform_key_approvals ADD COLUMN cancelled_by uuid NULL, ADD COLUMN cancelled_at timestamptz NULL;
ALTER TABLE keys.platform_key_approvals ADD CONSTRAINT ck_platform_key_approvals_cancelled CHECK ((status = 'Cancelled') = (cancelled_by IS NOT NULL AND cancelled_at IS NOT NULL));
GRANT UPDATE (cancelled_by, cancelled_at) ON keys.platform_key_approvals TO synvro_app;
