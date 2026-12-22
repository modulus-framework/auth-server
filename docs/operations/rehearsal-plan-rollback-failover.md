# Execution plan: rehearse rollback after a bad release and PostgreSQL failover

**Status:** **Plan approved by the owner on 2026-12-06 ("I accept your recommendation"): previous release = the last commit on `origin/main` before this branch; one machine accepted as R1 evidence with its limits written into the runbook; a dry run first. The destructive scenarios still need a separate approval after the dry run. Scenario A steps A1 to A3 and A6 were run once as the dry run on 2026-12-21 (see `rehearsals/2026-12-21-scenario-A-dry-run.md`); A4 was run on 2026-12-21 (`rehearsals/2026-12-21-scenario-A4-incompatible-migration.md`: the old images report ready but sign-in fails); A5 was run on 2026-12-21 (`rehearsals/2026-12-21-scenario-A5-restore.md`: restore to a time before the upgrade, previous release fully working, 12 s on tiny data); scenario B was run the same day (`rehearsals/2026-12-21-scenario-B-failover.md`: no rows lost on one machine, application recovers in 4 s, the old primary comes back as a writer); a rolling upgrade and rollback of three instances (A7) and a rollback over a narrowed role grant (A4b: old images ready, sessions older than a minute fail with 500) were run on 2026-12-22, and so was a failover after a network partition (B8: web host noticed in 2 s, the isolated primary acknowledged 535 rows the new primary never had) (`rehearsals/2026-12-22-scenario-A7-rolling.md`, `rehearsals/2026-12-22-scenario-A4b-narrowed-grant.md`: tokens crossed between releases, no request failed at a low rate).** It answers gap G-44 ("no rollback or database failover has been rehearsed") and would let `runbooks/upgrade-rollback.md` and `runbooks/postgres-failover.md` drop "never rehearsed".

## 0. What can and cannot be shown
| Question | Can the rehearsal answer it? |
|---|---|
| Does the previous image start and serve on a database that a newer release migrated (additive migrations)? | **Yes**, on the real stack. |
| What does it do after a migration that **narrowed** a role (0006, 0008 style) or added a constraint the old code violates? | **Yes**, with the migrations of this branch, run forward and then the previous image against them. |
| Does a restore to a point before the migration bring the old release back? | **Yes** (the restore script is exercised by `compose-restore-check.py` already; this adds the migration case). |
| Does a **streaming replica** take over? | **Only if a replica is configured. The repository sets none up** (runbook says so; production compose has one PostgreSQL with WAL archiving). So this rehearsal must build a throwaway primary and standby of its own. **What it then shows:** promotion, the connection-string change, how long the outage lasts, what a replica that lagged loses, and that web and worker recover. **What it does not show:** automatic failover (no Patroni, repmgr, or proxy is part of the product), network partitions and split brain on real hardware, a standby on another host or with other storage, or cloud-provider failover. |
| Data loss figures (RPO) | **Measured for this setup only** (one machine, local disk). They say nothing about off-host storage. |
| The audit chain after a failover or a restore | **Yes** (`audit:verify` after each scenario). |

## 1. Isolation and volumes
- **A new Compose project** for every scenario, `synvro-rehearsal-<scenario>-<yyyymmddhhmmss>`, passed with `-p` (the development file is named `synvro`, and the existing checks remove the volumes of `synvro`; the rehearsal never uses that name and never runs those scripts' cleanup).
- **Own volumes only**: Compose creates them with the project prefix. Cleanup removes volumes **by exact name from `podman volume ls --filter label=com.docker.compose.project=<this project>`**, never by pattern, never `podman volume prune`, never `podman system prune`. (This machine holds other projects' volumes, `food-delivery-*` and `fooddelivery-*`; a prune would take them.)
- Before the first step the script prints the project name, the container names and the volume names it will touch and **refuses to continue** if any volume lacks the project label, or if a container or volume of the project `synvro` or `synvro-production` is in the list.
- Ports: none published except what the check needs, on random free ports.
- Secrets: generated per run (as `compose-production-check.py` does); nothing reused from a real installation. No real mail, no real certificate.
- Not touched: the working tree's `.env`, any development or production volume, the host's PostgreSQL if any.

## 2. Prerequisites (checked, not assumed)
1. A clean checkout of this branch and the **previous release** image built from a named commit (`git worktree`, the commit hash in the log). Which commits to use is a question below.
2. Base backup, WAL archive and OpenBao snapshot taken from the rehearsal's own stack (`compose.backup.yaml`), with the archive confirmed advancing (`pg_stat_archiver`) before the scenario starts.
3. A seeded organization: users, an application, a signed-in session, one audit chain, one platform key request. Re-created by the same Python helpers the existing checks use.
4. Time and disk: about 20 minutes and 2 GB per scenario on this machine (an estimate, to be replaced by the first dry run, which does not destroy anything).

## 3. Scenario A: roll back an application release
| Step | Action | Evidence |
|---|---|---|
| A1 | Start the **previous** release, migrate, seed. Take backup. | migration version, backup ids |
| A2 | Upgrade: new images, run the migrator (this branch's migrations 0005 to 0008 are the case: they narrow `synvro_platform` and add a table), restart web then worker. | version, readiness |
| A3 | Declare the release bad. **Roll back the images only** (the runbook's first path). Check: readiness, sign-in, token issue, a platform key request (the old code does not know the table), a key rotation, `audit:verify`. | pass/fail for each, logs of the first error |
| A4 | Repeat A2 and A3 with a deliberately **incompatible** migration (a throwaway one added in the rehearsal's own copy: drops a column the old code reads). Expected: the previous image fails. | the failure and its message |
| A5 | Take the runbook's second path: stop everything, **restore** to a point in time just before the upgrade (`restore.sh`), start the previous image. Check as in A3. | restore log, time of target, data written after it is gone (expected) |
| A6 | Time each path from "decision" to "healthy". | seconds |

Validation: the A3 outcome decides whether "redeploy the previous image" may be written as supported for additive releases; A4 and A5 decide the text for destructive ones. A failure is a result, not a rehearsal failure.

## 4. Scenario B: PostgreSQL failover
Not part of the product today; the rehearsal builds what an operator would have to build.
| Step | Action | Evidence |
|---|---|---|
| B1 | Primary (as `compose.backup.yaml`) plus a **streaming standby** from `pg_basebackup` with a replication slot, `synvro_replicator` role created in the rehearsal's own database only (a separate role, never `synvro_migrator`; the production script gives `synvro_migrator` the REPLICATION attribute, which a rehearsal should not copy without the owner's view; see question 3). | `pg_stat_replication`, lag |
| B2 | Write load: a script signs people in and writes audit records for 60 seconds, recording the last acknowledged write. | write log |
| B3 | Kill the primary container (SIGKILL, `podman kill`, **its own project only**). Stop web and worker as the runbook says. | time of kill |
| B4 | Promote the standby (`pg_ctl promote`). Point web and worker at it (connection string change, restart). | promotion time, readiness time |
| B5 | Compare: the last acknowledged write before the kill against the standby. **Asynchronous replication can lose the last writes; the number is the RPO.** Repeat once with `synchronous_commit=remote_apply` to show what it costs and what it saves. | rows lost, latency of writes |
| B6 | `audit:verify`; migrations version; the outbox dispatcher resumes; dead letters empty or explained; the session of a person signed in before the kill still works. | verify output |
| B7 | The old primary must not come back as a second writer: restart it and show how it is fenced or rebuilt (`pg_rewind` or fresh base backup). | what happened |

What B shows and does not: section 0.

## 5. Expected downtime and data loss (hypotheses to be measured, not promises)
| Scenario | Downtime | Data loss |
|---|---|---|
| A3 images only | minutes (restart of web then worker) | none |
| A5 restore | tens of minutes (restore plus replay) | everything after the chosen time |
| B asynchronous | minutes (manual promotion and re-pointing) | the replica's lag at the kill, expected seconds, to be measured |
| B synchronous (`remote_apply`) | minutes | none for acknowledged writes; writes slow down |

## 6. Validation criteria
A scenario **passes** when each listed check ran, its result is recorded and the stack ended in a state the runbook describes. A scenario that finds a failure still passes if it recorded the failure and the runbook is then corrected. It **fails** if a check could not run, evidence is missing, or the script touched anything outside its project.
Evidence kept in `docs/operations/rehearsals/<date>-<scenario>.md` (new folder): commit hashes, image digests, project and volume names, timings, row counts, command transcripts without secrets, `audit:verify` output, the table of A3/A4/A5 outcomes, and what the runbooks changed.

## 7. Cleanup and failure handling
- Always (also after a failure or Ctrl-C, in a `finally`): `compose -p <project> down -v`, then check by label that no container, network or volume of that project remains, then print what was removed.
- If the script dies midway: the project label identifies the leftovers; the operator removes them with the printed command for that project name, not by pattern.
- If the rehearsal stack cannot be removed, stop and report; nothing outside it is touched to make room.
- If a scenario corrupts only its own stack, that is the finding; recovery is to discard the project and start the scenario again from step 1.

## 8. Deliverables if approved
`scripts/compose-rollback-rehearsal.py` and `scripts/compose-failover-rehearsal.py` (separate, no shared cleanup with other checks), the evidence notes, corrected runbooks (`upgrade-rollback.md`, `postgres-failover.md`, and `deployment.md` section on rollback), a line in `CLAUDE.md` and the Compose README, and the gap row updated.

## Decisions needed from the owner
1. Approve the plan as written, or change it.
2. Which release is "previous": the last commit on `origin/main` before this branch (my suggestion), or a tagged release.
3. May the rehearsal create a replication role for the throwaway standby (and may I note that the production init script already gives `synvro_migrator` the REPLICATION attribute, which looks wider than needed and deserves its own review)?
4. Is a rehearsal of scenario B on a single machine acceptable as the R1 evidence, with the "does not show" list written into the runbook, or does the owner want a second host?
5. Separate approval to **run** it; a dry run (steps 1 to 3, creating and removing only the rehearsal's own project) first?
