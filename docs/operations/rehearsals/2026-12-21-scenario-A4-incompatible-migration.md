# Rehearsal, scenario A4: images-only rollback after an incompatible migration (2026-12-21)

Plan: `../rehearsal-plan-rollback-failover.md` (A4). Script: `INCOMPATIBLE=1 python3 scripts/compose-rollback-rehearsal.py`. Own Compose project `synvro-rehearsal-a4-<time>`, removed afterwards (no containers or volumes left). One run, one machine (Windows, Docker Desktop), tiny data.

## What was done
- The previous release is `75fbd6d`; "current" is a throwaway worktree of `90ecf84` (nothing committed from it) with migration `sessions/0099` renaming `sessions.sessions.amr` to `amr_v2` and the five queries that name `amr` changed to match. No column that the previous release reads and the current one does not exists in the `75fbd6d..HEAD` range, so the incompatibility was made in the copy.
- A1 previous release, A2 upgrade to the copy (applied `audit:0008`, `organization-tenancy:0011`, `sessions:0006`, `sessions:0099`), A3 previous images started again over the migrated database, the migrator not run.

## Result
| Step | Readiness | Owner sign-in | Machine token | Key list, rotation, audit:verify |
|---|---|---|---|---|
| A1 | pass | pass | pass | pass |
| A2 | pass | pass | pass | pass |
| A3 | **pass (reports up)** | **fail: HTTP 500** | pass | not run: no token |

Web log at A3: `Npgsql.PostgresException 42703: column "amr" of relation "sessions" does not exist`. The worker log had no error lines. Seconds: A2 151 (build, migrate, replace), A3 6.

## Findings
1. **An images-only rollback after a migration that renames or drops a column the old code uses starts and reports ready, but every sign-in fails.** Readiness does not look at columns, so it cannot be used alone to decide that a rollback worked.
2. Paths that do not touch the changed column (here the machine token) keep working, so a partial check can pass. After a rollback, sign in as a person (second step included) and read the web log for `42703` and `42P01`.
3. The way back from this state is not the images: it is the restore path (A5, not run) or a corrected forward release.

## Not shown
A5 (point-in-time restore), scenario B (failover), a rolling rollback of several instances, a migration that narrows a role grant (a different error, not tried), real data volumes.
