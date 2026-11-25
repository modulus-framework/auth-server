# Runbook: Key compromise (signing or encryption key)

- **Trigger:** Suspected or confirmed exposure of a private key, vault credential, or forged tokens observed.
- **Roles:** Security administrator + platform owner (dual approval for platform-level keys).
- **Last reviewed:** 2026-11-19 (draft; validate in a game day before R1)

## Procedure
1. Declare an incident; open a timeline (who, when, evidence). Preserve logs and the audit chain export.
2. Identify scope: organization(s), key purposes, `kid`s, time window (key usage report, spec 006).
3. Revoke the compromised `kid` (step-up + reason). Result: removed from JWKS immediately, added to the `kid` deny-list, security event raised.
4. Confirm a new Active key exists (rotate manually if needed). Verify JWKS shows only the new key plus any unaffected Retiring keys.
5. Invalidate dependent sessions and refresh-token families if the key could have minted valid tokens (option in the revoke command); force re-authentication.
6. For resource servers using introspection, confirm `active=false` for tokens signed by the revoked key; for JWT-only resources, tell owners the staleness window equals the access-token lifetime and that they must refresh JWKS.
7. Rotate related secrets (OpenBao tokens, client secrets of affected apps, webhook secrets).
8. Notify affected organization administrators and, where required, regulators/customers per policy.
9. Review root cause; add a regression test or control; record the post-incident review.

## Verification
JWKS has no revoked kid; sign/validate works with the new kid; alert KeyRevoked acknowledged; audit has revoke + rotate events.

## Escalation
If the procedure does not restore service within the RTO, escalate to the platform owner and open a full-platform recovery (see `../backup-recovery-dr.md`).
