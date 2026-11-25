-- Module 008: the admin sign-in client of the Platform Organization (FR-APP-008). Expand only. At most one per organization (ux_applications_system_purpose).
-- Pre-release: no backfill. Stored applications that allow 'admin' in a user sign-in stay stored, and the authorization and token endpoints refuse them.
ALTER TABLE apps.applications DROP CONSTRAINT applications_system_purpose_check;
ALTER TABLE apps.applications ADD CONSTRAINT applications_system_purpose_check CHECK (system_purpose IN ('account-portal', 'admin-sign-in'));
