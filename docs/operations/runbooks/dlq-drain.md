# Runbook: Dead-letter queue drain (notifications, webhooks, outbox)

- **Trigger:** DLQDepth alert.
- **Roles:** Operator.
- **Last reviewed:** 2026-11-19 (draft; validate in a game day before R1)

## Procedure
1. Inspect dead-letter items by type and error (SMTP rejected, receiver 4xx, SSRF block, serialisation error).
2. Fix the root cause (credentials, endpoint, template).
3. Replay selected items (`:retry` / `:replay`); idempotency keys prevent duplicates.
4. Purge items that are no longer relevant (e.g. expired verification links); record counts.

## Verification
DLQ depth 0; delivery metrics recovered.

## Escalation
If the procedure does not restore service within the RTO, escalate to the platform owner and open a full-platform recovery (see `../backup-recovery-dr.md`).
