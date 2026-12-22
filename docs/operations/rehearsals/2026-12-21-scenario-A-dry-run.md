# Rehearsal: roll back an application release, scenario A, dry run (2026-12-21)

Plan: [`../rehearsal-plan-rollback-failover.md`](../rehearsal-plan-rollback-failover.md), section 3. Script: `scripts/compose-rollback-rehearsal.py` (steps A1 to A3 and A6). **Not done:** A4 (an incompatible migration), A5 (point-in-time restore), all of scenario B. Those need the owner's separate approval after this dry run.

## What was run
- Machine: Windows 11, Docker Desktop, one machine, local disk. Own Compose project `synvro-rehearsal-a-<time>`; the script refuses to start next to the projects `synvro`, `synvro-production` and `synvro-production-check` and removes only its own project, by label. After every run: containers none, volumes none left.
- Previous release: `75fbd6d` (the build before the 2026-12-20 hardening), in a temporary git worktree. Current tree: `f8fd17c` plus the uncommitted rehearsal script and the local `global.json` pin. Same `.env` for both (secrets shared).
- Run three times; the first two were used to make the script prove its premise (see "How it shows A3 ran the previous code"). The results below are those of the third run; the first two gave the same check results.

## Results
| Step | Action | Result |
|---|---|---|
| A1 | previous release on new volumes; first-run setup; owner enrols an authenticator; a machine client is made | all 6 checks pass (readiness with migrations up, sign-in with the authenticator and token exchange, machine token, key list, signing key rotation, `audit:verify`; `anchorMatch` false, no anchor yet) |
| A2 | current tree over the same volumes: migrator, then web and worker replaced | migrations applied: organization-tenancy `0011_legal_hold_lookup`, audit `0008_outbox_retention`, sessions `0006_retention`. All 6 checks pass; `anchorMatch` true |
| A3 | the **previous images only** (`up --no-deps web worker` from the previous tree, migrator not run) over the migrated database | **all 6 checks pass**: readiness with migrations up, sign-in and token, machine token, key list, key rotation, `audit:verify` (verified, `anchorMatch` true). No error lines in the web or worker log |

## How it shows A3 ran the previous code
A rollback that changed nothing would pass every check. The script therefore fails unless (1) the web and worker image ids change at A2 and again at A3, and (2) the worker of A3 has **no** event 110 (operational retention), which the upgraded worker of A2 logged and the previous release does not have. The A3 images are rebuilt from the previous tree, so their ids are not equal to A1's (builds are not byte-identical); the missing event 110 is the evidence that the code is the previous one.

## Timings (A6), and why they prove little
Decision to healthy: A2 upgrade 9 to 10 s, A3 image rollback 4 to 6 s (A1, the first start, 14 to 18 s). **These ran with a warm image build cache and an empty database**: a cold build, a real database and a rolling restart of several instances take longer. Not a measure of any objective.

## What this shows, and what it does not
- **Shows:** for **this release pair** (three additive migrations: a table or column and role grants) redeploying the previous web and worker images over the already migrated database worked for every check listed, and the audit chain still verified. A later rotation by the old code and the old code's reads of the new schema caused no error.
- **Does not show:** (a) a release whose migrations narrow a role (a column change was rehearsed later the same day, see the A4 note); (b) the restore path (A5, rehearsed later the same day); (c) a rolling rollback of several web instances (rehearsed on 2026-12-22, A7); (d) data written by the new release that the old release then reads (the seed was small: one owner, one machine client, a few keys); (e) timings on a cold build or a real server; (f) anything about PostgreSQL failover (scenario B).

## Runbook
`../runbooks/upgrade-rollback.md` now says the images-only rollback was rehearsed once, for this pair, and what that does not show.
