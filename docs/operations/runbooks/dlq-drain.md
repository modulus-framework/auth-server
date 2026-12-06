# Runbook: Dead letters (events and mail)

- **Trigger:** alert `DLQDepth` (events) or `NotificationDeadLettered` (mail).
- **Roles:** Operator with database access.
- **Last reviewed:** 2026-12-06. The listing query and the command run in `scripts/compose-runbook-check.py` (not run since this change). Not exercised by a person; validate in a game day before R1.

There is **no admin API or Console screen** to retry or remove a dead letter. Putting an event back is an operator command of the Worker image (FR-OPS-004). It is recorded in the audit trail (action `outbox.dead_letter.requeue`, target the event id, actor the platform administrator named by `--operator`: their user id, never a name or a reason, so note why in your own incident log). Giving one up for good is the command `discard-dead-letter` (below).

## A. Events (`core.outbox_messages`)
1. Find the cause in the web log: event 50 names the message id, event type and error type. Fix it first (dependency down, wrong setting, a defect to be released); a replay fails the same way otherwise. An event is given up after 8 attempts.
2. Look. Connect as the application's login `synvro_app` (the database owner of the production definition sees no rows):
```sql
BEGIN; SET LOCAL ROLE synvro_platform;
SELECT id, organization_id, type, attempts, last_error, created_at FROM core.outbox_messages WHERE state = 'DeadLettered' ORDER BY created_at;
COMMIT;
```
3. Put back **one at a time**, oldest first, from the Worker image (it needs only `Database:ConnectionString`, which the Worker has). A part of the application that already handled the event does not handle it again.
```
docker compose exec worker dotnet /app/Synvro.Host.Worker.dll requeue-dead-letter <event id>
```
   Exit 0: pending again, attempts cleared, audit record written in the same transaction. Exit 1: the event is not dead-lettered or does not exist, or the operator is not an active platform administrator (nothing changed). Exit 2: bad arguments or settings.
4. Think before replaying an **old** event: it does today what it would have done then (for example, sends an invitation). If it must not happen any more, leave it; the alert then stays until the row is gone, so silence it with a note.
   To give an event up instead, because it must never run: `docker compose exec worker dotnet /app/Synvro.Host.Worker.dll discard-dead-letter <event id> --operator <your user id>`. The row stays as evidence in state `Discarded` with its content emptied, the `DLQDepth` alert stops counting it, an audit record `outbox.dead_letter.discard` names you, and it goes with the organization when that is erased. It cannot be undone. Same exit codes. Not run in `compose-runbook-check.py` yet.

## B. Mail (`notify.deliveries`)
A mail that was given up **cannot be sent again**: its content is erased at that moment.
1. List them: `GET /admin/v1/organizations/{id}/notifications/deliveries?status=DeadLettered`.
2. Fix the mail server or its settings (`GET`/`PUT …/notifications/email`).
3. Have the mail produced anew where that is possible: resend the invitation (`POST …/users/{userId}/invitation`, `POST /admin/v1/organizations/{id}/owner-invitation:resend`); the person asks for a new password reset or verification mail themselves. Notices (for example "your password was changed") are lost: tell the person another way if it matters.

## Verification
`synvro_outbox_dead_lettered` is 0 and `DLQDepth` clears; the delivery list shows new mails as `Sent`.

## Escalation
If events keep failing after the cause was fixed, keep them, and report the event type and error type to the maintainers.
