# Runbook: PostgreSQL failover or restore

- **Trigger:** Primary unavailable; replication lag; corruption.
- **Roles:** Database operator.
- **Last reviewed:** 2026-12-05 (draft; the restore command has run only in the development drill, failover never; validate in a game day before R1)

## Procedure
1. Stop writes: set maintenance mode (platform setting) if the API is still reachable.
2. Promote the replica, or restore to a point in time: stop the server, run `sh scripts/ops/restore.sh postgres <base backup> <WAL directory> <empty data directory> '<UTC time>'` as the account PostgreSQL runs as, then start it. **Do not delete the old data directory** until the result is accepted. A restore to an earlier time undoes revocations, password changes and suspensions: follow `../backup-recovery-dr.md` 2.1, step 6.
3. Update the connection string/endpoint; restart web and worker; confirm migrations are at the expected version.
4. Run the audit verify endpoint for the affected range; re-run the outbox dispatcher (idempotent) and check DLQ.
5. Document data-loss window (≤ RPO) and notify stakeholders.

## Verification
readiness green; AUD verify passes; outbox lag back to normal.

## Escalation
If the procedure does not restore service within the RTO, escalate to the platform owner and open a full-platform recovery (see `../backup-recovery-dr.md`).
