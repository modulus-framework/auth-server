# Runbook: Upgrade and rollback

- **Trigger:** planned release.
- **Roles:** operator.
- **Last reviewed:** 2026-12-05 against the code and `../deployment.md`. **An upgrade by these steps and an images-only rollback were rehearsed once, on 2026-12-21, for one release pair (dry run, [`../rehearsals/2026-12-21-scenario-A-dry-run.md`](../rehearsals/2026-12-21-scenario-A-dry-run.md)). A rollback over a migration that narrows a role or breaks the old code, a restore and a rolling rollback of several instances have not been rehearsed.**

## Procedure
1. Read the release's upgrade notes (`../deployment.md` sections 4 to 6b): new mandatory settings, migrations and anything to review.
2. Take a base backup and an OpenBao snapshot, and check that WAL is being archived (`../backup-recovery-dr.md`).
3. Build or pull the new images. Run the migrator (`docker compose up -d migrate`) and check that it ended without error.
4. Restart the web instances one at a time, waiting for each to be ready, then the worker. Readiness reports `migrations` down while migrations are pending.
5. Watch the alerts and error logs; sign in, and issue a token for one application.
6. After a stable period, remove what the release notes say.

## Rollback
Redeploying the previous image over the new schema is intended to work where a release only added to the schema, but **it has been tried for one release (2026-12-21, three additive migrations, previous web and worker images, every check passed) and for no other**, and some migrations narrow what the application's database role may do. Try the previous image on a restored copy first. Where that fails, the way back is a point-in-time restore to before the migration, which loses every change since (`postgres-failover.md`).

## Verification
All instances run the new version; readiness is green; no new alerts.

## Escalation
If the procedure does not restore service within the RTO, escalate to the platform owner and open a full-platform recovery (see `../backup-recovery-dr.md`).
