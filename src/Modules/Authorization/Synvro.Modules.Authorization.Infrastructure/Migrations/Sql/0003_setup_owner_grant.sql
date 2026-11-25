-- Module 013, FR-PLT-001: first-run setup grants the first owner organization-owner inside its own transaction, which runs as synvro_platform. Insert only; that role still cannot
-- change or delete assignments.
GRANT INSERT ON authz.role_assignments TO synvro_platform;
