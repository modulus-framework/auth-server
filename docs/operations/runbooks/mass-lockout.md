# Runbook: Mass account lockout or credential-stuffing attack

- **Trigger:** alert `AuthFailureSpike`; users report that they cannot sign in.
- **Roles:** security administrator of the organization; an operator for the proxy and settings.
- **Last reviewed:** 2026-12-05. The commands marked ✓ run in `scripts/compose-runbook-check.py` on the development stack. Not exercised by a person; validate in a game day before R1.

## What the platform does by itself
Five wrong passwords lock an account for 15 minutes, longer on each further failure, up to 24 hours. A browser that signed in before has its own count, so an attacker does not lock the owner out of it. Sign-in pages accept 10 requests a minute and 30 in 10 minutes from one client address. Failed second factors lock the second factor.

## Procedure
1. See what is happening: `GET /admin/v1/organizations/{id}/audit-events?action=user.sign_in` ✓ (add `from`, `to`, `outcome`). Each record carries the client address (`ip`, kept 90 days by default; behind a proxy only if `Network:TrustedProxies` is set), and the proxy's access log has it too.
2. Block abusive networks **at the proxy or firewall**. To tighten the sign-in limit for everybody, lower `AuthFlows:PageRateLimit:PermitLimit` / `BurstPermitLimit` and restart the web instances. There is no per-organization limit and no "strict mode".
3. Do **not** unlock in bulk while the attack goes on. Unlock one verified person at a time: `POST …/users/{userId}:unlock` ✓ with a reason.
4. If sessions across the organization may be taken, `POST …/organizations/{organizationId}/sessions:revoke-all` signs everyone out (step-up, reason; not yet in the rehearsal). To sign an account out without suspending it: `POST …/users/{userId}/sessions:revoke-all` ends its sessions and tokens (step-up; not yet performed in the rehearsal). For an account the attacker may have opened: `POST …/users/{userId}:suspend` ✓ ends its sessions and tokens at once; `POST …/users/{userId}:require-password-change` ✓; `POST …/users/{userId}:activate` ✓ when the person is verified. Have them check their authenticator, or reset it (`…/mfa:reset`).
5. Tell affected people. Consider requiring a second factor for the application under attack.
6. Record the incident and adjust the alert threshold if it fired late or without cause.

## Verification
The failure rate is back to normal and `AuthFailureSpike` has cleared; no successful sign-ins from blocked networks.

## Escalation
If the procedure does not restore service within the RTO, escalate to the platform owner and open a full-platform recovery (see `../backup-recovery-dr.md`).
