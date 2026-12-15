# Backup, recovery and disaster recovery

Targets: **RPO ≤ 5 min, RTO ≤ 1 h** *(proposed, NFR-DR-001/002)*. Verified by drills (AC-023).

## 1. What must be backed up

| Asset | Method | Frequency | Retention | Encryption |
|---|---|---|---|---|
| PostgreSQL (all schemas) | Base backup + continuous WAL archiving (PITR) | Base daily; WAL continuous | 30 days *(proposed)* | At rest, key separate from OpenBao unseal keys |
| OpenBao | Raft snapshots | **Every 5 minutes** *(proposed; see 1.1)* + before and after every upgrade and key rotation | 14 days | Snapshot is encrypted by OpenBao; store off-host |
| OpenBao unseal/recovery keys | Shamir shares (e.g. 3-of-5) held by separate custodians | At init and on rekey | Until rekey | Offline, never in the same location as snapshots |
| Valkey | Nothing to back up (see 1.3) | — | — | — |
| Host configuration keys | Copy of the secret manager's values (see 1.2) | Per change | As long as any backup or record needs them | Apart from the data backups |
| Configuration | Git (without secrets) + organization/platform config export | Per change | Git history | — |
| Audit anchors | Daily chain-anchor hash exported off-host | Daily | ≥ audit retention | — |
| Container images and SBOMs | Registry with digest pinning | Per release | Releases kept | Signed |

**Condition for production** *(owner decision 2026-12-01, gap G-39)*: the hosts' database login can overwrite any organization's data and delete much of it, so recovery is the answer. Before production: (1) base backups and continuous WAL archiving (point-in-time recovery) go to storage that the web host and Worker **cannot write, change or delete**, with credentials they do not hold; (2) one full restore drill (section 3) has passed and is recorded in `docs/operations/drill-log.md`. **Neither exists yet** for any installation. The repository has the scripts of 1.4 and a drill on the development stack (section 3.1), which satisfy neither condition. The values in the table above stay proposed. A restore to a point in time also loses later legitimate changes, and no tool restores one organization yet.

### 1.1 Why OpenBao snapshots must be frequent
Provisioning an organization creates its keys and secrets in OpenBao; a key rotation adds a key version. A database restored to 10:55 with an OpenBao snapshot from 10:00 has organizations and key ids whose keys do not exist. The earlier "hourly" value therefore could not meet RPO ≤ 5 min. What the platform does with an organization whose keys are missing has **not been tried**.

### 1.2 Configuration keys: not in the database, not in OpenBao
Without these, restored data cannot be used. Keep a copy, with every retired version (`deployment.md`, "Mandatory keys and their rotation"):

| Setting | Lost without it |
|---|---|
| `Mfa:SecretKey` | every enrolled authenticator |
| `Applications:SecretPepper` | every client secret |
| `Notifications:PayloadKey` | mail still queued |
| `Notifications:RecipientSalt` | matching new mail to old delivery records |

Database passwords, AppRole secret ids and the Console and Account Portal session keys can be set anew; changing a session key signs everyone out there. Also keep the OpenBao unseal shares of the **original** cluster: a restored cluster accepts only those.

### 1.3 Valkey
It holds the shared rate-limit counters only (lockouts are in PostgreSQL). Start it empty after a restore: counting starts again, so for up to one window an attacker gets a fresh allowance. Persistence (`--appendonly yes`, as the development stack runs it) is optional.

### 1.4 Scripts
`scripts/ops/` uses PostgreSQL's and OpenBao's own tools:

| Script | Does |
|---|---|
| `archive-wal.sh` | PostgreSQL `archive_command`. Never replaces an archived segment with other content. Set `wal_level=replica`, `archive_mode=on`, `archive_command=sh <path>/archive-wal.sh "%p" "%f" <wal directory>`, and `archive_timeout` **below** the data loss objective (240 s for 5 minutes), which leaves time to move the segment off the host |
| `backup.sh postgres` | one base backup (`pg_basebackup`) into `$BACKUP_DIR/base/<time>` |
| `backup.sh openbao` | one Raft snapshot into `$BACKUP_DIR/openbao/<time>.snap`; token with the policy `deploy/openbao/policies/synvro-backup-operator.hcl` only |
| `restore.sh postgres <base> <wal> <empty data directory> [time]` | prepares a data directory for point-in-time recovery; removes the settings an earlier restore left |
| `restore.sh openbao <snapshot>` | restores into a new, initialised and unsealed cluster; then unseal with the original shares |
| `ship.sh` | *(2026-12-15)* runs your `SHIP_COMMAND` for each base backup, snapshot and WAL segment not yet shipped (`$1` the path, `$2` the name below `BACKUP_DIR`); records an item in `shipped.list` only when the command succeeds; a failing item is retried, the others go. Run it on the backup side, as an account the web host and Worker are not |
| `prune.sh` | *(2026-12-15)* removes local copies that are shipped and older than `RETENTION_DAYS` (30, proposed); keeps the newest `KEEP_MIN` (2) base backups and snapshots; removes WAL only when shipped and older than the oldest kept base backup by a day |
| `backup-status.sh` | *(2026-12-15)* writes `synvro_backup_*` metrics for the node exporter's textfile collector: newest **shipped** base backup and snapshot, files and age waiting to leave the host, failed WAL archiving; rules in `deploy/prometheus/backup-alerts.yml` |

`sh scripts/ops/test-ops.sh` tests the three new scripts (run in CI); `backup-alerts.test.yml` tests the rules with `promtool`. Neither has run against a real off-host store.

**Not provided:** scheduling (cron or timers for backup, ship, prune and status), the storage itself and the rule that it refuses changes by the hosts (object lock, a write-only account), encryption of base backups and WAL, and routing of the alerts. The scripts only move, count and remove.

## 2. Recovery procedures

### 2.1 Full-platform restore (RTO ≤ 1 h)
1. Provision hosts; deploy the pinned release.
2. Restore OpenBao from the latest snapshot (`restore.sh openbao`); unseal with the original custodians' shares; verify transit/KV paths and policies. Give the hosts their configuration keys (1.2).
3. Restore PostgreSQL to the target time (`restore.sh postgres`), into an empty data directory, as the account PostgreSQL runs as.
4. Start web and worker; readiness must pass (migrations at the expected version).
5. Verify: JWKS `kid`s equal the pre-incident set; sign in as platform owner; token issuance and validation succeed; audit chain verifies for the restored range.
6. Before re-enabling traffic, handle what the restore **undid** (see below).
7. Re-enable traffic; take a new base backup.

**A restore to an earlier time undoes security actions.** Everything after the target time is gone, including: revoked sessions, refresh tokens and consents (they work again), password changes and resets, suspended or disabled users and administrators, removed roles, deactivated applications and replaced client secrets, enrolled or reset authenticators, and used one-time links. Collect these from logs and audit anchors kept outside the restored database and repeat them. **No tool lists them, and there is no single "sign everyone out" operation.** Audit checks against anchors newer than the target fail; keep those anchors and record the restore (`deployment.md`, "Audit anchors").

**Erased organizations** (spec 001, FR-RLM-010): backups keep erased data until they expire, and a restore brings it back. Before reopening traffic, follow section E of `runbooks/organization-erasure.md`, using the list of erased organization ids kept **outside** the backups. Two conditions:
- Keep database and OpenBao backups **no longer than the 30 day grace period**. With longer retention, a restore point can predate a deletion request, and the product cannot erase that organization again without another full grace period. (The retention in the table above is only proposed.)
- Start the worker with erasure **off** until legal holds set after the restore point are set again.

### 2.2 Single-organization restore
Organization export/import (spec 001) for configuration; for data loss within one organization use PITR on a scratch database and the platform-scope export tool to re-import that organization's rows. Never restore another organization's data.

### 2.3 Key compromise
See `runbooks/key-compromise.md` (revocation, JWKS update, session and token invalidation, notifications).

## 3. Drills
| Drill | Cadence | Success criteria | Record |
|---|---|---|---|
| Full restore on a clean host | Quarterly and before R1 release | RPO/RTO met; checks in 2.1 pass | `docs/operations/drill-log.md` (create at first drill) |
| OpenBao unseal ceremony | Quarterly | Custodians reach quorum without the secret leaving their control | drill log |
| PostgreSQL failover | Semi-annually | Automatic or documented manual failover < 5 min | drill log |
| Valkey loss | Semi-annually | Platform stays up in degraded mode per ADR-009 | drill log |

### 3.1 The development drill (not a production drill)
`python3 scripts/compose-restore-check.py` (AS-OPS-02, in part) runs the stack with WAL archiving and a Raft-backed OpenBao (`deploy/compose/compose.backup.yaml`), takes a base backup, creates an organization after it, takes a snapshot, damages data after a chosen time, destroys the database, OpenBao and Valkey volumes and restores them with the scripts. It checks the recovery to the chosen time, the same signing key ids, the owner's sign-in with the same password and authenticator, the admin API, both audit chains and that a new organization can be created.

**It does not show:** RPO (it switches the WAL segment by hand) or RTO on real data, loss of the host (the backups are on the same machine and survive by construction), more than one unseal share, or restore of the configuration keys (`.env` is unchanged). Its result does **not** belong in `drill-log.md`.

## 4. Failure scenarios (summary)
| Scenario | Impact | Response |
|---|---|---|
| PostgreSQL down | Platform unavailable (readiness fails) | Failover/restore |
| OpenBao down or sealed | Issuance stops immediately (503); validation and JWKS continue | `runbooks/openbao-sealed.md` |
| Valkey down | Counters degrade per ADR-009; caches miss | `runbooks/valkey-outage.md` |
| SMTP down | Emails queue and retry; DLQ alert | `runbooks/dlq-drain.md` |
| Region/host loss | Full restore | 2.1 |
