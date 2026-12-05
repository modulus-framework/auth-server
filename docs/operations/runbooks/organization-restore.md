# Runbook: Organization restore (suspended, archived or deleted by mistake)

- **Trigger:** an organization was suspended, archived or deleted by mistake, or lost data.
- **Roles:** platform administrator, signed in with a second factor in the last 5 minutes.
- **Last reviewed:** 2026-12-05. The commands marked ✓ run in `scripts/compose-runbook-check.py` on the development stack. Not exercised by a person; validate in a game day before R1.

## Procedure
0. Once an erasure has **started** (`erasure_started_at` is set), the organization cannot be restored. See `organization-erasure.md`.
1. All commands are `POST /admin/v1/organizations/{id}:<action>` with `{"reason": "…"}`:
   - `Suspended`: `:activate` ✓
   - `Archived`: `:activate` ✓
   - `PendingDeletion`: `:restore` ✓ (it becomes `Archived`), then `:activate` ✓. The slug and host names stay reserved during the grace period.
2. If **data** was lost (not the status): **there is no tool that restores one organization.** The choices are to restore the whole platform to an earlier time, which loses everyone's later changes (`postgres-failover.md`), or to restore into a separate, isolated installation and re-enter the data by hand through the API. `config:export` and `organizations:import` carry configuration only, and only if you exported before the loss.
3. If the organization's keys were destroyed in OpenBao, restore OpenBao first. Without them its stored secrets cannot be read.
4. Record the incident.

## Verification
The organization is `Active` ✓; its discovery document answers ✓; one of its users signs in.

## Escalation
If the procedure does not restore service within the RTO, escalate to the platform owner and open a full-platform recovery (see `../backup-recovery-dr.md`).
