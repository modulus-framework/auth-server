-- Module 008: clients the platform itself manages (FR-RLM-002, the Account Portal client). Expand only.
-- Pre-release: no backfill. A client provisioned before this migration is an ordinary client; recreate such development databases.
ALTER TABLE apps.applications ADD COLUMN system_purpose text NULL CHECK (system_purpose IN ('account-portal'));
CREATE UNIQUE INDEX ux_applications_system_purpose ON apps.applications (organization_id, system_purpose) WHERE system_purpose IS NOT NULL;
