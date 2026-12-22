# Rehearsal, scenario B8: failover after a network partition (2026-12-22)

Plan: `../rehearsal-plan-rollback-failover.md` (B). Script: `PARTITION=1 python3 scripts/compose-failover-rehearsal.py` (on Windows `py`). Own Compose project `synvro-rehearsal-bp-<time>`, removed afterwards. Windows, Docker Desktop, one machine, tiny data. Asynchronous replication. Current tree `08e7364`.

## What was done
Like scenario B (`2026-12-21-scenario-B-failover.md`), but the primary is **not killed**: after 30 s of acknowledged writes it is disconnected from the Compose network (`docker network disconnect`) and keeps running. The web host, the worker and the standby lose it. The writer reaches it through the container runtime, not the network, so it goes on writing for 10 s more, as a client on the primary's side of a partition would. Then the standby is promoted, the name `postgres` is moved to it, web and worker are started (scripted and attended, as in B), the same checks are run, and the old primary is connected to the network again.

## Result
| What | Measured |
|---|---|
| Time for the web host's `/health/ready` to report "not up" after the cut | **2.0 s** (polled every 0.5 s) |
| Rows acknowledged before the cut that the promoted standby lacks (the RPO of this moment) | **5** of 1,245 (asynchronous; replay lag was under 1 ms in quiet times, but 2.5 ms writes were in flight at the cut) |
| Rows acknowledged **only by the isolated primary** after the cut | **535** in 10 s: split brain, lost for good, and the writer believed each was saved |
| Promotion to ready on the new primary | 4 s |
| After the failover | readiness, a token issued before the cut, a new sign-in with the authenticator, a key rotation (a write), `audit:verify` (8 records) and the outbox all pass, no dead letters |
| The old primary connected again | **still a writer** (not in recovery) holding 540 rows the new primary never saw; nothing fenced it |

What it shows: the application side notices a lost database in seconds and recovers with a scripted promotion, as in B. The dangerous part is the old primary: during a real partition any client that can still reach it gets acknowledged writes that vanish at the failover, and nothing in the product or in this set-up stops it. After the failover it must be fenced (stopped, its network or storage cut) before the promotion, and rebuilt as a standby from a new base backup, never reconnected.

## What this does not show
- **Not a real network.** The cut is instant and total and on one machine; real partitions are partial, slow or one-way, and detection by the readiness check says nothing about how long a person or a monitor takes to decide.
- The writer reached the old primary on purpose; whether any production client could (a second application route, a stale connection pool, a different address) depends on the deployment. A connection pool in the web host would normally fail its connections to a cut primary, as it did here (the web host noticed in 2 s), so the split-brain rows come from a client outside the product.
- Automatic failover, fencing tools (STONITH, a proxy health check), synchronous replication under partition (a synchronous standby would block writes on the primary instead of losing them: not run here; `SYNC=1` with `PARTITION=1` is the way to show it), Valkey and OpenBao.
