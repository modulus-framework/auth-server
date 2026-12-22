# Rehearsal, scenario A4b: rollback over a migration that narrows a role grant (2026-12-22)

Plan: `../rehearsal-plan-rollback-failover.md` (A4). Script: `NARROW=1 python3 scripts/compose-rollback-rehearsal.py` (on Windows `py`). Own Compose project `synvro-rehearsal-a4b-<time>`, removed afterwards. Windows, Docker Desktop, one machine, tiny data. Previous release `75fbd6d`, current tree `b26d109`.

## What was done
No release in the range `75fbd6d..HEAD` takes a privilege from a role that the previous release uses (the 0006 and 0008 migrations of this range narrow roles only the new code uses), so the case is made in a throwaway worktree of the current commit (nothing committed): migration `sessions/0099` runs `REVOKE UPDATE ON sessions.sessions FROM synvro_app` and `GRANT UPDATE (revoked_at, token_hash)`, and the copy's `TouchAsync` reads instead of writing `last_seen_at`, so the new release works. A1 to A3 as in the dry run; the previous images were then started over the migrated database without the migrator.
To see the failure a check was added to the shared checks (`compose-rollback-rehearsal.py`): sign in, set the session's `last_seen_at` back by five minutes in SQL, use the session again. The touch runs only when a session was last used more than a minute ago (`Sessions.cs`, `TouchInterval`), so the earlier checks, which always sign in new, never reached it (the first run of this rehearsal passed A3 for that reason and proved nothing).

## Result
| Step | Result |
|---|---|
| A1 previous release, A2 current copy | all checks pass, including the new one |
| A3 previous images over the narrowed database | readiness up; person sign-in, machine token, key list, rotation and `audit:verify` pass; **using an existing session again after a minute answers HTTP 500** `internal.error`, the web log has `Npgsql.PostgresException 42501: permission denied for table sessions`; the worker log is clean |
| Decision to healthy | A3 5 s on a warm cache (it is "healthy" by the health check while the failure above stays) |

What it means: the previous release does not fail at start, and new sign-ins work. It fails for **every person whose session is older than a minute and is used again**, which in production is nearly every signed-in user. Readiness and a test sign-in do not show it. The error is a 500 with a trace id, not a message about permissions.

## Runbook consequence
After a rollback, also use a session that is more than a minute old (or read the web log for `42501` and `permission denied`), and never roll the images back over a migration that revokes or narrows a privilege the previous release uses: restore or fix forward, as for a dropped column (`../runbooks/upgrade-rollback.md`).

## What this does not show
One table and one privilege; a narrowing on another role (the worker's, the eraser's), which fails in the worker's jobs rather than in a request, was not tried. The restore path for this case was shown by A5 (for a renamed column). Not re-run after this change: the other scripts that call the shared checks (A5, scenarios A7 and B) use the same helper; only this script ran it.
