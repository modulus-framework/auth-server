# Verification backlog

What has been built but **not verified**. Check these first at the start of a session; tick a line only after running it, with the date and the commit. Gaps that need something built or decided are in `security-integration-gaps.md`, not here.

Older "Not run" notes in `implementation-status.md` and `tasks.md` are history. Those covered by the runs of 2026-12-20 on `75fbd6d` (all .NET and web tests, type checks, backup scripts, `promtool`, gitleaks, Spectral, and every Compose step of CI except the production one) are closed; what is still open is listed below.

Last updated **2026-12-20** (code at `8c08e79`).

## 1. Can be run on the development machine

| Done | Check | How |
|---|---|---|
| [x] | **Done 2026-12-21 on `b880c9e` (Windows, Docker Desktop, Release, build 0 warnings; run per project, Isolation alone, not as one solution run):** all 15 projects pass: Isolation 974, Host.Web 365, 13 others 1,034 (Architecture 41). Whole solution on the final code in one run. After the last edits only Isolation (974), Host.Web (365) and Architecture (41) were run; the other 12 projects were not | `dotnet build Synvro.slnx -c Release && dotnet test Synvro.slnx -c Release --no-build`, with no Compose stack running (the shared rate limit tests failed to start their Valkey next to one) |
| [x] | **Done 2026-12-21 on `b880c9e` (Docker Desktop): all 26 rows `Dispatched`, none `Pending` after 3+ minutes.** On a live stack, after first-run setup and 3 minutes, **no outbox row stays `Pending`** (AS-OPS-06) | `KEEP=1 bash scripts/compose-smoke.sh`, wait, then `SELECT state, type, count(*) FROM core.outbox_messages GROUP BY 1,2` in the postgres container as `synvro_migrator` |
| [x] | **Done 2026-12-21 on `b880c9e`: event 110 logged (0 deleted), no 111.** The Worker's retention job starts and runs on a live stack without an error (FR-FND-010) | the same stack's worker log: event 110, no event 111 |
| [x] | **Done 2026-12-21 on `b880c9e` (Windows, Docker Desktop, `py`; tenant check needs a `python3` shim for `py`): smoke, tenant, console, account, erasure, restore, runbook, alert and multi-instance all pass. The alert check first FAILED: it made `OutboxLag` with an event type nobody subscribes to, which the 2026-12-20 fix (AS-OPS-06) now closes after 2 minutes; the check now uses `organization.created` and passes. Later the same day, also passing: mail, invitation, owner-recovery, registration, MFA, rotation, platform-key, and `compose-console-check.py --browser` (Chromium; it does not cover the Account Portal's Data export and Delete account screens, the Keys screens or the suspend dialog). Web tests (29, 148, 41) and type checks pass. Proxy checks (`compose-proxy-check.py haproxy` and `nginx`) pass. Not run: `compose-production-check.py`.** Compose checks on the new code: smoke, tenant, console, account, erasure, restore, runbook, alert, multi-instance (the others passed only on `75fbd6d`; run all if time allows) | `COMPOSE="podman compose" python3 scripts/compose-<name>-check.py` (smoke: `bash scripts/compose-smoke.sh`; tenant: `bash scripts/compose-tenant-check.sh`) |
| [x] | **Done 2026-12-21 on `b880c9e` (Docker Desktop, `py`): passes; its output names the linked-client rule, it does not name AS-OID-25 (token without `aud`) separately.** `compose-introspection-check.py` with the `aud` rule (AS-OID-25); not part of CI | as above |
| [x] | **Done 2026-12-21 on `b880c9e`: passes.** `compose-platform-key-check.py`; not part of CI, not run on 2026-12-20 | as above |
| [x] | **Done 2026-12-21 on Windows, Docker Desktop (the owner said "start all one by one"; it uses its own Compose project and removes only its own volumes): passes. It first failed only on Windows: Git's native `openssl` rewrote `-subj "/CN=..."` as a path, and `sh` was given backslash paths; the check script now puts Git's MSYS tools first on `PATH` and passes forward-slash paths; no deploy script changed. Still the stand-ins the script lists (self-signed certificate, loopback ports, local folders, no real mail, DNS or reboot).** `compose-production-check.py`; not run on 2026-12-20 because of the session's rule on prod Podman operations, so **ask the owner first** | as above, needs `openssl` |
| [x] | **Done 2026-12-21 (Docker Desktop): upgraded from `75fbd6d` to `b880c9e` on the same volumes. The migrator applied exactly organizations `0011`, audit `0008`, sessions `0006`; within 4 minutes the 19 unsubscribed `Pending` events were closed (none `Pending`), 7 finished outbox rows aged 40 days and 1 ended session aged 40 days were deleted, a 5-day-old finished row and a live session survived, hosts healthy, audit chains verify. The data was a first-run setup (one platform owner) plus rows I seeded by SQL, not a long-lived installation; the tenant check could not be used (it stopped at a missing `python3`).** An upgrade of a database **with data** from a build before 2026-12-20: migrator applies organizations `0011`, audit `0008`, sessions `0006`; old unsubscribed events are closed and the finished ones pruned | build `75fbd6d`, fill it, then run the new migrator and hosts on the same volumes |
| [x] | **Done 2026-12-21 (`compose-console-check.py --browser` passes in Chromium, axe and CSP clean): Data export (after "Prepare my data", download link shown), Delete account (blank submit, validation alert; nothing deleted), the platform key revoke dialog with "Also sign everyone out" and the screen after a request opens, and cancelling that request. The suspend dialog was already opened and scanned; it is not confirmed in the browser (it would end the tenant steps), and the key-approval by a second owner is not done in the browser (it is in `compose-platform-key-check.py`). The browser run now also starts `compose.account.yaml`.** A browser check and axe on the Account Portal's Data export and Delete account screens, the Keys screens and the suspend dialog | extend `web/e2e`; not covered by `compose-console-check.py --browser` |
| [x] | **Done 2026-12-21: 6 cases in `HostStartupKeyTests` (0, 3651, non-numeric, for both settings) pass; widening the outbox bound makes the 3651 case fail.** The Worker refuses a `Retention:OutboxDays` or `Retention:EndedSessionDays` outside 1 to 3650; no test exists | add cases to `tests/Host.Web.Tests/HostStartupKeyTests.cs` |
| [x] | **Done 2026-12-21: `pwsh` 7.7 runs on this Windows machine. It failed with two errors (AS-SES-32 cited FR-FND-010 of another spec; AS-APP-24 had no When), both fixed in the specs (FR-SES-014 added to spec 011 as a restatement of FR-FND-010); now OK, 39 specs, 152 FRs, 359 scenarios.** `check-all.ps1` on the changed specs | `pwsh scripts/check-all.ps1` (`pwsh` is not installed on the Linux machine) |

## 2. Needs GitHub

| Done | Check | How |
|---|---|---|
| [x] | **Done 2026-12-21: the owner reported the CI run green after the push of `457ebf8`. Reported, not read from the run: the job list, its duration and whether every step ran (the OpenAPI step needs a pull request) are not recorded here.** A **green CI run**. None had been seen; the repository is private and `gh` is not installed | push, then read the run or paste the failing job's log |
| [ ] | The OpenAPI breaking-change step on a pull request | open a pull request |

## 3. Needs a real server, store or operator

| Done | Check |
|---|---|
| [ ] | Backups shipped to real write-protected off-host storage, and a recorded restore drill (G-39) |
| [ ] | Audit anchors on storage that refuses changes, accepted with the test in `deployment.md` (G-28) |
| [ ] | Alerts delivered by production monitoring, including `OutboxLag` staying quiet on a healthy system (G-28, G-33) |
| [ ] | Password hashing tuned with `password-benchmark` and load-tested (G-32) |
| [ ] | The full breached-password download on the real storage (G-34) |
| [ ] | Load tests: per-request key query (G-45), audit search with a large trail (AS-AUD-05), outbox and session retention on large tables |
| [~] | **Partly done 2026-12-21: scenario A dry run (A1 to A3, A6: the previous images over the migrated database passed every check, one release pair, warm cache); A4 (incompatible migration: old images report ready but sign-in fails, 500) and A5 (restore to a time before the upgrade, previous release fully working) were run later the same day, owner delegated the decision ("decide by u for me"); scenario B (failover) not run.** Rollback and database failover rehearsal (plan approved), and restoring one organization (G-44) |
| [ ] | Back-channel logouts reaching a real relying party after a platform sign-out of a tenant; sign-in recovering after a client secret rotation |
| [ ] | OIDF conformance (Basic OP), an exit gate of milestone M3; no run is recorded |
