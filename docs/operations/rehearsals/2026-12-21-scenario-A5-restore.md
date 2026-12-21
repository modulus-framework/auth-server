# Rehearsal, scenario A5: point-in-time restore of the database, then the previous release (2026-12-21)

Plan: `../rehearsal-plan-rollback-failover.md` (A5). Script: `INCOMPATIBLE=1 RESTORE=1 python3 scripts/compose-rollback-rehearsal.py`. Own Compose project `synvro-rehearsal-a45-<time>`, removed afterwards. Windows, Docker Desktop, one machine, tiny data.

## What was done
- A1: previous release `75fbd6d` on new volumes; the project's PostgreSQL archives its WAL (an overlay the script writes; the full `compose.backup.yaml` also changes OpenBao and is not used). A base backup (`scripts/ops/backup.sh`) and a recovery time were taken after A1's checks: 23 audit events.
- A2: upgrade to a throwaway copy of the current commit with the incompatible migration of A4 (`sessions:0099`); all checks pass; 3 audit events more (26).
- A5: web, worker and PostgreSQL stopped and removed, the database volume destroyed, the database restored with `scripts/ops/restore.sh postgres` to the recovery time into an empty volume, the previous release started over it (`up -d`, its migrator finds nothing to apply).

## Result (third run; the first two are explained below)
| Check | Result |
|---|---|
| database after the restore | 23 audit events (the recovery time's, not 26); exactly the previous release's migrations |
| readiness, person sign-in with the authenticator, machine token | pass |
| admin API key list | 3 keys, the list of the recovery time; a signing key rotation then works |
| audit:verify | verified |

Seconds from the decision to ready: **12** (tiny data: no measure of the 1 hour objective).

## Findings
1. **The restore path does what the runbook says for the case A4 broke**: after a migration the old code cannot use, restoring the database to a time before the upgrade and starting the previous release gives a fully working previous release. Everything written after the recovery time is gone, here the three audit events and the key rotation of the upgrade's checks.
2. **The database and OpenBao must be restored to the same point.** The first two runs destroyed the development OpenBao (its data is in memory and a `compose down` recreates it empty): the restored database then had its key records but no key material, and every token request answered 503 `keys.unavailable`, sign-in included, while readiness said up. That was an error in the rehearsal, not in the product, but it shows what a database restored without its OpenBao looks like. The run that counts left OpenBao running.
3. **What this does not cover:** OpenBao was not restored (it kept the key written after the recovery time, which the restored database does not list; sign-in and rotation still worked). The OpenBao restore, with the snapshot and the original unseal share, is `scripts/compose-restore-check.py`, which passed on 2026-12-21. Valkey's volume was kept. Backups were on the same machine, unprotected. Real data volumes, scenario B (failover) and a rolling rollback of several instances are not rehearsed.
