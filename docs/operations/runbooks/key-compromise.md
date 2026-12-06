# Runbook: Key compromise (signing or encryption key)

- **Trigger:** suspected or confirmed exposure of a private key or an OpenBao credential, or forged tokens seen.
- **Roles:** an administrator **of the affected organization** with `key.revoke`, signed in with a second factor in the last 5 minutes. A **platform owner** (acting on the platform, step-up) can revoke a signing key of another organization on the same route, when that organization's own administrators cannot act (`key.revoke_tenant`; the record goes into both trails). Keys of the Platform Organization itself need a second approver, which is **not built**: they are refused on that route. Platform owner for the platform organization and the infrastructure.
- **Last reviewed:** 2026-12-05. The commands marked ✓ run in `scripts/compose-runbook-check.py` on the development stack. Not exercised by a person; validate in a game day before R1.

## Procedure
1. Declare an incident and keep a timeline. Save the logs and the audit trail first.
2. Find the scope: `GET /admin/v1/organizations/{id}/keys` ✓ lists each key's `kid`, purpose, state and dates. There is no key usage report: use the web logs and OpenBao's own audit device if you have configured one.
3. Revoke: `POST /admin/v1/organizations/{id}/keys/{kid}:revoke` ✓ with `{"reason": "…"}`. The key leaves the published keys at once ✓, on every web instance (`compose-multi-instance-check.py`), and if it was the signing key a new one takes over in the same step ✓. It is refused with `keys.unavailable` while OpenBao is down: restore OpenBao first.
   - **An encryption (data) key can be revoked too** (same call, the `kid` of an encryption key from the list). Be aware of the cost: codes and refresh tokens it sealed can no longer be opened, so those people sign in again. A fresh data key takes over in the same step. Other web instances drop the old one at their next request for that organization (at the latest after the 60 s cache). Not yet performed in the rehearsal.
4. Tokens signed with the revoked key are refused by the platform ✓. **Resource servers that check tokens themselves keep accepting them** until they fetch the published keys again or the token expires (10 minutes by default): tell their owners to refresh now.
5. **Revoking a key does not end sessions or refresh tokens unless you ask.** Add `"signOutEveryone": true` to the revoke request (needs `session.revoke_all` as well; the sign-out runs first, so after a failure repeat the request; not yet performed in the rehearsal), or, if an attacker may hold them, sign everyone out separately (`POST …/organizations/{organizationId}/sessions:revoke-all` with a reason, step-up; not yet performed in the rehearsal), or end each affected user's sessions and tokens (`POST …/users/{userId}/sessions:revoke-all`, step-up; not yet performed in the rehearsal), or suspend and re-activate the user (`…/users/{userId}:suspend`, then `:activate`), which also ends that user's sessions and tokens, or suspend the organization while you work. There is no "sign everyone out".
6. Replace other secrets that may be exposed: application client secrets (`…/applications/{appId}/credentials/{credentialId}:rotate`), the Console and Portal secrets (`POST …/system-clients/{client}:rotate-secret`), the OpenBao AppRole secret ids of web and worker, database and Valkey passwords (`../deployment.md`).
7. To replace a key that is not known to be exposed, use `POST …/keys:rotate` instead: tokens already issued stay valid.
8. Inform affected organization administrators and, where required, regulators and customers.
9. Review the cause and add a test or control.

## Verification
The published keys (`jwks_uri` in discovery) do not list the revoked `kid` ✓; a new token names another one ✓; the audit trail has `key.revoke` ✓.

## Escalation
If the procedure does not restore service within the RTO, escalate to the platform owner and open a full-platform recovery (see `../backup-recovery-dr.md`).
