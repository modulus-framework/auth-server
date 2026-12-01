-- FR-APP-008, AS-APP-17 (spec 004 FR-USR-003, owner decision 2026-12-01): existing Account Portal clients get the reserved scope 'account'. New ones get it when they are provisioned.
-- Safe to run again. The tables force row-level security on their owner too, which is what runs this: forced security is set aside for this one statement, inside the migration's
-- transaction, so that a migrator without superuser rights does not silently change nothing.
ALTER TABLE apps.applications NO FORCE ROW LEVEL SECURITY;
ALTER TABLE apps.application_scopes NO FORCE ROW LEVEL SECURITY;

INSERT INTO apps.application_scopes (application_id, organization_id, scope_name)
SELECT id, organization_id, 'account' FROM apps.applications WHERE system_purpose = 'account-portal'
ON CONFLICT (application_id, scope_name) DO NOTHING;

ALTER TABLE apps.applications FORCE ROW LEVEL SECURITY;
ALTER TABLE apps.application_scopes FORCE ROW LEVEL SECURITY;
