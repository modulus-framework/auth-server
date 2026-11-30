# Runbook: Organization restore or recovery from PendingDeletion

- **Trigger:** An organization was suspended/deleted by mistake, or an organization lost data.
- **Roles:** Platform administrator (dual approval for data restore).
- **Last reviewed:** 2026-11-19 (draft; validate in a game day before R1)

## Procedure
0. Once an erasure has **started** (`erasure_started_at` is set), the organization cannot be restored by command. See `organization-erasure.md`.
1. If state is Suspended/Archived/PendingDeletion: restore via the lifecycle command (reason + step-up). Slug and hostnames remain reserved during grace.
2. If data was lost: restore PostgreSQL PITR to a scratch instance; export only that organization's rows with the platform-scope tool (audited); import into production.
3. Re-verify keys exist in OpenBao for the organization; if destroyed, the organization requires re-keying: all tokens are invalid and users must re-authenticate.
4. Run isolation checks for the organization; confirm no other organization's rows were touched.
5. Record the incident.

## Verification
organization Active; discovery/JWKS served; sample login works; isolation test passes.

## Escalation
If the procedure does not restore service within the RTO, escalate to the platform owner and open a full-platform recovery (see `../backup-recovery-dr.md`).
