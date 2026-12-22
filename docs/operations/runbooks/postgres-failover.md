# Runbook: PostgreSQL failover or restore

- **Trigger:** Primary unavailable; replication lag; corruption.
- **Roles:** Database operator.
- **Last reviewed:** 2026-12-05 (draft; the restore command has run only in the development drill, a failover to a streaming standby was rehearsed once on 2026-12-21 on one machine, see [`../rehearsals/2026-12-21-scenario-B-failover.md`](../rehearsals/2026-12-21-scenario-B-failover.md): the application recovered in 4 s with a scripted promotion and lost no rows, but that machine says nothing about lag, detection or a partition, and **the old primary, restarted, accepted writes: never restart it, rebuild it as a standby**; a network partition, where the primary stays alive, was rehearsed on 2026-12-22 ([B8](../rehearsals/2026-12-22-scenario-B8-partition.md)): the web host noticed in 2 s, and the isolated primary went on acknowledging writes (535 in 10 s) that the promoted standby never had and was still a writer when reconnected: **fence the old primary (stop it or cut its network and storage) before promoting, and rebuild it from a new base backup**; validate in a game day before R1)

## Procedure
1. Stop writes: stop the web instances and the worker (`docker compose stop web1 web2 worker`). There is no maintenance mode.
2. If you run a replica of your own (the repository sets none up), promote it. Otherwise restore to a point in time: stop the server, run `sh scripts/ops/restore.sh postgres <base backup> <WAL directory> <empty data directory> '<UTC time>'` as the account PostgreSQL runs as, then start it. **Do not delete the old data directory** until the result is accepted. A restore to an earlier time undoes revocations, password changes and suspensions: follow `../backup-recovery-dr.md` 2.1, step 6.
3. Update the connection string/endpoint; restart web and worker; confirm migrations are at the expected version.
4. Check the audit trail (`POST /admin/v1/audit:verify`). The dispatcher resumes by itself; check the dead letters (`dlq-drain.md`).
5. Document data-loss window (≤ RPO) and notify stakeholders.

## Verification
readiness green; AUD verify passes; outbox lag back to normal.

## Escalation
If the procedure does not restore service within the RTO, escalate to the platform owner and open a full-platform recovery (see `../backup-recovery-dr.md`).
