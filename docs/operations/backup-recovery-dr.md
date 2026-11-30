# Backup, recovery and disaster recovery

Targets: **RPO ≤ 5 min, RTO ≤ 1 h** *(proposed, NFR-DR-001/002)*. Verified by drills (AC-023).

## 1. What must be backed up

| Asset | Method | Frequency | Retention | Encryption |
|---|---|---|---|---|
| PostgreSQL (all schemas) | Base backup + continuous WAL archiving (PITR) | Base daily; WAL continuous | 30 days *(proposed)* | At rest, key separate from OpenBao unseal keys |
| OpenBao | Raft snapshots | Hourly + before every upgrade/rotation | 14 days | Snapshot is encrypted by OpenBao; store off-host |
| OpenBao unseal/recovery keys | Shamir shares (e.g. 3-of-5) held by separate custodians | At init and on rekey | Until rekey | Offline, never in the same location as snapshots |
| Valkey | Not a source of truth; optional RDB for faster warm-up | — | — | — |
| Configuration | Git (without secrets) + organization/platform config export | Per change | Git history | — |
| Audit anchors | Daily chain-anchor hash exported off-host | Daily | ≥ audit retention | — |
| Container images and SBOMs | Registry with digest pinning | Per release | Releases kept | Signed |

**Condition for production** *(owner decision 2026-12-01, gap G-39)*: the hosts' database login can overwrite any organization's data and delete much of it, so recovery is the answer. Before production: (1) base backups and continuous WAL archiving (point-in-time recovery) go to storage that the web host and Worker **cannot write, change or delete**, with credentials they do not hold; (2) one full restore drill (section 3) has passed and is recorded in `docs/operations/drill-log.md`. **Neither exists yet:** the repository configures no archiving and holds no drill record. The values in the table above stay proposed. A restore to a point in time also loses later legitimate changes, and no tool restores one organization yet.

## 2. Recovery procedures

### 2.1 Full-platform restore (RTO ≤ 1 h)
1. Provision hosts; deploy the pinned release.
2. Restore OpenBao from the latest snapshot; unseal with the custodians' shares; verify transit/KV paths and policies.
3. Restore PostgreSQL to the target time (PITR).
4. Start web and worker; readiness must pass (migrations at the expected version).
5. Verify: JWKS `kid`s equal the pre-incident set; sign in as platform owner; token issuance and validation succeed; audit chain verifies for the restored range.
6. Warm Valkey; re-enable traffic.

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

## 4. Failure scenarios (summary)
| Scenario | Impact | Response |
|---|---|---|
| PostgreSQL down | Platform unavailable (readiness fails) | Failover/restore |
| OpenBao down or sealed | Issuance stops immediately (503); validation and JWKS continue | `runbooks/openbao-sealed.md` |
| Valkey down | Counters degrade per ADR-009; caches miss | `runbooks/valkey-outage.md` |
| SMTP down | Emails queue and retry; DLQ alert | `runbooks/dlq-drain.md` |
| Region/host loss | Full restore | 2.1 |
