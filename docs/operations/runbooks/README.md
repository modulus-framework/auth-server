# Runbooks

- [Device lock rollout and lockout recovery](device-lock-rollout-and-recovery.md)
- [Dead-letter queue drain (notifications, webhooks, outbox)](dlq-drain.md)
- [Erasing a deleted organization](organization-erasure.md)
- [Key compromise (signing or encryption key)](key-compromise.md)
- [Mass account lockout or credential-stuffing attack](mass-lockout.md)
- [OpenBao sealed or unavailable](openbao-sealed.md)
- [Recovering an organization whose owner lost access](owner-recovery.md)
- [PostgreSQL failover or restore](postgres-failover.md)
- [Organization restore or recovery from PendingDeletion](organization-restore.md)
- [Restoring one organization's rows from a backup](organization-data-restore.md) (a procedure only; no script, never rehearsed)
- [Upgrade and rollback](upgrade-rollback.md)
- [Valkey outage](valkey-outage.md)

## What has been tried (2026-12-05)
| Runbook | By a script on the development stack | By a person |
|---|---|---|
| Mass lockout, dead letters, organization restore, Valkey outage, OpenBao sealed, key compromise | steps marked ✓: `scripts/compose-runbook-check.py` | no |
| PostgreSQL failover or restore | the restore only: `compose-restore-check.py`; failover never | no |
| Organization erasure, owner recovery | parts: their own Compose checks (see each runbook) | no |
| Upgrade and rollback | no | no |
| Device lock | not applicable: not built | no |

Each runbook is still to be exercised in a game day before the R1 release (spec 021, AS-OPS-04). A script that passes is not a game day.
