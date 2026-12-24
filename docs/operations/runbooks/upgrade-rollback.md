# Runbook: Upgrade and rollback

- **Trigger:** planned release.
- **Roles:** operator.
- **Last reviewed:** 2026-12-05 against the code and `../deployment.md`. **An upgrade by these steps and an images-only rollback were rehearsed once, on 2026-12-21, for one release pair (dry run, [`../rehearsals/2026-12-21-scenario-A-dry-run.md`](../rehearsals/2026-12-21-scenario-A-dry-run.md)). A rollback over a migration that renames a column the old code uses was rehearsed on 2026-12-21 ([A4](../rehearsals/2026-12-21-scenario-A4-incompatible-migration.md)): the old images start and report ready, but every sign-in fails with HTTP 500 (`42703`). **After any rollback sign in as a person and read the web log; never roll the images back over a migration that drops or renames a column, restore or fix forward.** The restore path (database restored to a time before the upgrade, previous release started over it) was rehearsed the same day ([A5](../rehearsals/2026-12-21-scenario-A5-restore.md)) and worked; the database and OpenBao must be restored to the same point, or every token request answers 503 `keys.unavailable` while readiness says up. A rolling upgrade and a rolling rollback of three instances behind HAProxy were rehearsed on 2026-12-22 ([A7](../rehearsals/2026-12-22-scenario-A7-rolling.md)): tokens crossed between releases in every mixed state and no request failed at a low request rate. A rollback over a migration that narrows a role grant the previous release uses was rehearsed on 2026-12-22 ([A4b](../rehearsals/2026-12-22-scenario-A4b-narrowed-grant.md)): the old images start, report ready and sign people in, but every session older than a minute that is used again fails with HTTP 500 (`42501 permission denied`). After a rollback use an old session and read the web log for `42501`; never roll back over a migration that revokes a privilege the old release uses.**

## Procedure
1. Read the release's upgrade notes (`../deployment.md` sections 4 to 6b): new mandatory settings, migrations and anything to review.
2. Take a base backup and an OpenBao snapshot, and check that WAL is being archived (`../backup-recovery-dr.md`).
3. Build or pull the new images. Run the migrator (`docker compose run --rm --no-deps migrate`) and check that it ended without error. Do not use `up -d migrate`: with `podman-compose` it can start the previous release's migrator again, which applies nothing and reports success (seen on 2026-12-24, podman-compose 1.6.0, development stack).
4. Restart the web instances one at a time, waiting for each to be ready, then the worker. Readiness reports `migrations` down while migrations are pending.
5. Watch the alerts and error logs; sign in, and issue a token for one application.
6. After a stable period, remove what the release notes say.

## Rollback
Redeploying the previous image over the new schema is intended to work where a release only added to the schema, but **it has been tried for one release (2026-12-21, three additive migrations, previous web and worker images, every check passed) and for no other**, and some migrations narrow what the application's database role may do. Try the previous image on a restored copy first. Where that fails, the way back is a point-in-time restore to before the migration, which loses every change since (`postgres-failover.md`).

## Verification
All instances run the new version; readiness is green; no new alerts.

## Escalation
If the procedure does not restore service within the RTO, escalate to the platform owner and open a full-platform recovery (see `../backup-recovery-dr.md`).
