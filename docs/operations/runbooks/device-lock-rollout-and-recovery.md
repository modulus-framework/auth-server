# Runbook: Device lock rollout and lockout recovery

> **Not applicable yet: device lock is not built.** Nothing in this runbook can be performed. It is kept as the intended procedure for when FR-SES-005..012 are implemented.

- **Trigger:** an administrator plans to switch device lock to `enforce`; or users or administrators cannot sign in with `device_not_authorized`; or a device is lost or stolen.
- **Roles:** Organization owner or security administrator (policy, approvals, recovery). Platform owner only for the last-resort path in section C.
- **Related:** spec 011 (FR-SES-005..012), ADR-019, `docs/architecture/state-machines.md` (Device registration).
- **Last reviewed:** 2026-11-20 (draft; validate in a game day before R1)

## A. Safe rollout to `enforce`
1. Enrol the administrators first. Each organization administrator and security administrator enrols at least two devices (a primary and a spare) while the mode is `off`.
2. Switch the organization to `monitor`. Access is unchanged; every would-be denial is recorded as `device.access_denied` with `enforced=false`.
3. Watch the device-readiness report (`GET /admin/v1/organizations/{id}/reports/device-readiness`) for at least one full working cycle (suggested: 1–2 weeks). Chase users with no `Approved` device: issue enrollment codes (`approval_mode=enrollment-code`) or approve their pending requests.
4. Roll out by scope rather than all at once: set `enforce` on a pilot group or unit first (a lower scope may tighten the organization default), then widen.
5. Switch the organization to `enforce` (step-up and reason required). The self-lockout guard refuses the change if you have no `Approved` device, so fix that first; do not work around it.
6. Keep the emergency downgrade path (section B) tested and known to at least two administrators.

## B. Users cannot sign in (`device_not_authorized`)
1. Confirm the cause in security events: `device.access_denied` for the user, and whether the user has any `Approved` device.
2. **New or replaced device:** the user signs in with credentials and MFA, then requests enrollment. Approve it per the organization's `approval_mode`, after verifying the person out of band (call-back or in person). Never approve on the strength of the request alone.
3. **No approved device left (lost, wiped browser data, or last device revoked):** an administrator issues a single-use enrollment code (24 h), delivered out of band. The user enrols with it.
4. **Wide impact (many users blocked, for example after a browser update that cleared site data):** an organization owner or security administrator switches `enforce` to `monitor` (step-up, audited). It takes effect for new requests immediately. Fix the cause, re-check readiness, then re-enable.
5. If a user keeps failing with an `Approved` device, check the device's `last_proof_at`, clock skew on the device, and whether the user is using a different browser profile (each browser profile is its own device).

## C. Administrators locked out
1. Another administrator with `device.approve` approves or issues a code (preferred). This is why section A step 1 requires two enrolled devices per administrator.
2. If no administrator of the organization can sign in, a **platform owner** uses the break-glass procedure (dual approval, time-boxed, audited, user notified; spec 002 FR-PLT-007) to downgrade the organization policy to `monitor`. Platform roles cannot otherwise read or alter an organization's user devices.
3. After recovery, enrol replacement devices and re-enable `enforce`. Review the audit trail of the incident.

## D. Lost or stolen device
1. Revoke the device immediately (user from the Account Portal, or an administrator). Its sessions and refresh-token families end at once; access tokens already issued expire within their lifetime (default 10 min, shorter for sensitive resources).
2. Revoke the user's other sessions if the credentials may also be exposed, and force a password reset and MFA re-enrolment as appropriate.
3. Issue an enrollment code for the replacement device.

## Verification
- `monitor` report shows no unexpected users without an `Approved` device before enforcing.
- After `enforce`: an unenrolled browser gets `device_not_authorized` and no session; an enrolled one signs in.
- After revoking a test device: its next refresh fails and `session.revoked` is published.
- Every action above appears in the audit log with the actor and reason; no key material or enrollment code appears in logs.

## Escalation
If administrators cannot be re-enrolled and break-glass is unavailable, escalate to the platform owner and follow `../backup-recovery-dr.md` only as a last resort (do not restore a database to undo a policy change).
