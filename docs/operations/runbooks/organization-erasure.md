# Runbook: Erasing a deleted organization

- **Trigger:** switching erasure on for the first time; the worker waits for the operator (log event 81); an erasure alert; a database or OpenBao restore.
- **Roles:** a platform operator with database and OpenBao rights. A platform owner for legal holds.
- **Related:** spec 001 FR-RLM-010 to FR-RLM-012, `../deployment.md` section 6a, `scripts/compose-erasure-check.py`, `deploy/openbao/policies/synvro-erasure-operator.hcl`.
- **Last reviewed:** 2026-11-30. Sections B and C run in the Compose check (development stack, grace period skipped, the command run inside the worker container). Sections A, D and E have not been tried by anyone; validate in a game day before R1.

**A started erasure cannot be undone.** It removes the organization's data, secrets and keys. Only the audit chain, a tombstone (id, slug, hostnames, dates) and the ids of consumed events stay. The product has no export of users: whoever is responsible for the data must obtain it during the grace period. Copies in backups last until the backups expire.

## A. Before switching erasure on
1. Whoever handles privacy has confirmed that the audit chain may be kept indefinitely, and the tombstone's slug and hostnames (spec 001 section 9). **Not confirmed as of 2026-11-30.**
2. Know the limit G-39: the hosts' database password cannot force an erasure early (FR-RLM-013), but it can read and overwrite tenant data, and delete much of it (not accounts or applications, FR-FND-009), also under legal hold. Guard it accordingly.
3. Check that backups are kept **no longer than the 30 day grace period** (see E).
4. A platform mail server is configured and delivers (the deletion notice uses nothing else).
5. Read `synvro_erasure_organizations_overdue` and list the organizations: `SELECT id, slug, delete_after FROM organizations.organizations WHERE status = 'PendingDeletion' ORDER BY delete_after;`. **Every overdue one that is not held starts within about a minute of switching on.**
6. Set the legal holds now: `PUT /admin/v1/organizations/{id}/legal-hold` (platform owner, sign-in within 5 minutes). Restore any that must not be deleted. After a hold is released, nothing starts for 7 days.
7. Organizations marked for deletion before the deletion notice existed were never told. Tell their owners yourself, and give them time to object and to take their data (a hold keeps one from starting meanwhile).
8. Load `deploy/prometheus/erasure-alerts.yml`.
9. Create the list of erased organization ids, **kept outside the database and its backups**. You need it after a restore.
10. Run the web host and the worker on the same release, with the migrations applied.

## B. Switch on
1. Give the role a login with a new password of its own (as the database owner; do not put the password in shell history or a ticket):
   `ALTER ROLE synvro_eraser LOGIN PASSWORD '<new secret>';`
2. On the **worker only**, set `SYNVRO_Database__EraserConnectionString` (signing in as `synvro_eraser` itself) and `SYNVRO_Organizations__Erasure__Enabled=true`. Restart the worker. A wrong setting stops the host, or the run, before anything starts.
3. The web host must be running: it settles the organization's pending events, and the erasure waits for that.

## C. The operator's step (for each waiting erasure)
The worker erases stored data, then waits (event 81, `synvro_erasure_organizations_waiting_for_operator`).
1. **Do not trust the database alone** (G-39). Match the id against a deletion ticket kept outside the installation, and check that the deletion was requested at least 30 days ago. If you find no ticket, switch erasure off and investigate.
2. Once, write the policy: `bao policy write synvro-erasure-operator deploy/openbao/policies/synvro-erasure-operator.hcl`. It allows deleting **any** organization's secrets and keys: never give it to a service.
3. Issue a short-lived token with that policy only: `bao token create -policy=synvro-erasure-operator -no-default-policy -ttl=15m`.
4. Run the command from the worker image, in a one-off container, with `SYNVRO_Database__EraserConnectionString`, `SYNVRO_OpenBao__Address` and your token in `SYNVRO_Organizations__Erasure__OperatorToken`, taken from the environment, **never an argument**:
   `dotnet /app/Synvro.Host.Worker.dll erase-secrets <organization-id>`
   Exit 0: both steps recorded. Exit 1: it stopped and says why; fix that and run again (repeating is safe). Exit 2: a setting or argument is missing.
5. Within a minute or so the worker runs the final check and completes the erasure: the organization is gone from the list and has a tombstone. Event 82 lists what is left if it cannot.
6. Add the id and the date to your list of erased ids. Revoke the token.

Secrets stored outside `organizations/<id>/` and `synvro/organizations/<id>/` (for example after changing `Notifications:Smtp:OrganizationSecretPrefix`) are **not found**. Delete them by hand.

`--keys-already-destroyed` overrides the refusal of an OpenBao that holds none of the recorded keys. Use it only after checking that the address and Transit mount are the right ones and that the keys really were destroyed.

## D. Alerts and failures
| Sign | Meaning | Do |
|---|---|---|
| `LegalHoldReleased` | A hold was released in the last 7 days; nothing of that organization starts until they have passed | **Act within the 7 days.** Match each `organization.erasure.hold_release_recorded` in the platform trail with a ticket. For one that was not intended, set the hold again and treat the database login as compromised. It also stays on for 7 days after an intended release |
| `ErasureStalled` | Not complete 24 hours after its start | Event 81: do C. Event 82: read what is left. Event 83: read the error; the next run retries. A step that waits: is the web host running? |
| `ErasureJobStale` | No complete run for two hours | Event 84; check the eraser connection string and the role's password |
| `ErasureJobMissing` | No run reported | Is the worker running and scraped? |

Switching erasure off stops new starts and stops progress; a started erasure stays started and `ErasureStalled` still fires.

## E. After a restore: erase again before reopening traffic
**Keep traffic closed until step 5.**

1. Start the worker with erasure **off**.
2. A restore brings back holds as they were at the restore point. Compare with your own record, and **set again every hold set since then** (and release those released since, if intended). A missing hold lets an erasure start.
3. For each id on your list of erased organizations, find its state: `SELECT status, delete_after, erasure_started_at FROM organizations.organizations WHERE id = '<id>';`
   - `PendingDeletion`: switch erasure on (B), then do C. Because backups are kept no longer than the grace period, its grace period has already passed and it starts again.
   - No row, or `Deleted`: the restore point is after the completion. Go to step 4.
   - Any other state means the backup was older than the deletion request, which the retention in A.3 prevents. **The product cannot erase it before another full grace period.** Keep that organization suspended and escalate.
4. **Check OpenBao yourself for every id on the list**, whatever the database says, because an OpenBao snapshot may be older than the database:
   `bao list transit/keys` (names start with the id without hyphens), `bao kv list secret/organizations/<id>` and `bao kv list secret/synvro/organizations/<id>`.
   If the database already records the keys as destroyed (or the organization's rows are gone), `erase-secrets` destroys **nothing**: delete what you find by hand with the operator token (`bao write transit/keys/<name>/config deletion_allowed=true`, `bao delete transit/keys/<name>`, `bao kv metadata delete <path>`).
5. When every id is gone from the database (except audit and tombstone) and from OpenBao, reopen traffic.

## Verification
The organization's host answers 421, its slug is refused until the reservation ends, `audit.verify_chain` returns nothing for any chain, and no secret or Transit key carries its id.

## Escalation
An erasure that should not have started cannot be undone from inside the product. Stop the worker at once (it stops further starts and steps), do not run `erase-secrets`, and restore from backup (`../backup-recovery-dr.md`) while the keys still exist.
