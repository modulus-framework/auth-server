# Runbook: Upgrade and rollback

- **Trigger:** Planned release.
- **Roles:** Operator.
- **Last reviewed:** 2026-11-19 (draft; validate in a game day before R1)

## Procedure
1. Read release notes; check support matrix (PostgreSQL, Valkey, OpenBao versions).
2. Take verified backups (database base backup, OpenBao snapshot).
3. Apply expand migrations with the migration role; confirm.
4. Rolling restart: web instances one at a time, then worker; watch error rate and readiness.
5. Run smoke tests (quickstart suites) and the isolation suite against the live stack.
6. If errors: redeploy previous image (expand-only schema keeps it compatible). If a destructive migration ran, follow the restore plan from the release notes.
7. After a stable period, schedule contract migrations in the next release.

## Verification
all instances on the new version; smoke tests pass; no SLO burn.

## Escalation
If the procedure does not restore service within the RTO, escalate to the platform owner and open a full-platform recovery (see `../backup-recovery-dr.md`).
