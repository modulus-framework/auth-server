# Rehearsal, scenario B: PostgreSQL failover (2026-12-21)

Plan: `../rehearsal-plan-rollback-failover.md` (B1 to B7). Script: `python3 scripts/compose-failover-rehearsal.py` (and `SYNC=1`). Own Compose project (`synvro-rehearsal-b-<time>`, `-bs-` for the synchronous run), removed afterwards. Current tree `09d85ed`, Windows, Docker Desktop, **one machine, one Docker network, 30 s of load, tiny data**. The script is a scripted, attended failover: nobody had to notice, decide or find the runbook.

## What was done
B1 a streaming standby (`pg_basebackup -R -C -S`, role `synvro_replicator` made in the rehearsal's own database only, `synvro_migrator` untouched). B2 a writer inserted numbered rows one at a time for 30 s, each acknowledged by the primary before the next. B3 the primary container was killed with SIGKILL, web and worker stopped. B4 the standby was promoted (`pg_promote()`), the network alias `postgres` moved to it (the effect of a connection string or DNS change), web and worker started. B5 the last acknowledged row was compared with the standby's. B6 checks. B7 the old primary was started again.

## Results
| | Asynchronous | Synchronous (`remote_apply`) |
|---|---|---|
| rows acknowledged in 30 s | 1,259 | 1,205 |
| write latency, median / p95 | 3.1 / 6.5 ms | 3.9 / 9.3 ms |
| replay lag just before the kill | 0.8 ms, 0 bytes | 0.9 ms, 0 bytes |
| **rows lost** | **0** | **0** |
| promotion to web ready; kill to web ready | 3 s; 4 s | 3 s; 4 s |
| B6: readiness, token of a person signed in before the kill, new sign-in with the authenticator, a write (key rotation), audit:verify, outbox | all pass; no old Pending message, 0 dead letters | the same |

## Findings
1. **Failover works for the application**: nothing needed a restart beyond web and worker, a token issued before the kill is still accepted, writes work on the promoted standby, the audit chain verifies, the outbox goes on.
2. **The RPO was not measured**: on one machine the standby is under a millisecond behind, so asynchronous replication lost nothing. That does not show it cannot lose rows. Measure the lag between your own servers, under your own load, before relying on "seconds".
3. **Synchronous replication cost about 0.8 ms per write here** (3.1 to 3.9 ms median); over a real network the cost is the round trip. With it an acknowledged write is on the standby; if the standby is down the primary stops acknowledging writes until `synchronous_standby_names` is changed.
4. **The old primary comes back as a writer.** Started again after the promotion it was not in recovery and accepted writes (B7). Nothing in the stack fences it, and with the alias or DNS pointing at both there would be two writers. Do not restart it: remove it and rebuild it as a standby from a new base backup (or `pg_rewind`).
5. Stopping web and worker before promoting, as the runbook says, was done by the script; web and worker both need the new address.

## Not shown
A real network, real data and load, an operator who has to notice and decide (the dominant part of a real RTO), a partition instead of a kill (rehearsed on 2026-12-22, B8: the case where the old primary stays up), fencing, Valkey and OpenBao failover (OpenBao here is a development one, left running), the replication role and `pg_hba` of the production set-up (the production script gives `synvro_migrator` the REPLICATION attribute; this rehearsal did not copy that).
