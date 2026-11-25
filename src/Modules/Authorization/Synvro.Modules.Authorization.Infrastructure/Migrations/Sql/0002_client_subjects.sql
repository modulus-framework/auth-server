-- Integration clients (OAuth applications) can hold roles: the admin API accepts client-credentials tokens (FR-API-002).
ALTER TABLE authz.role_assignments DROP CONSTRAINT IF EXISTS role_assignments_subject_type_check;
ALTER TABLE authz.role_assignments ADD CONSTRAINT role_assignments_subject_type_check CHECK (subject_type IN ('user', 'group', 'client'));
