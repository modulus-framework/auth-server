# Quickstart: Audit and security events

Runs on a clean `docker compose up` stack. Each step is also an automated smoke test at the module checkpoint.

1. Create a user as admin; find the audit event with actor, target, correlation id
2. Run verify (`POST /admin/v1/audit:verify`); flip a byte in the DB (test DB); verify reports the break
