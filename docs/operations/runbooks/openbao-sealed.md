# Runbook: OpenBao sealed or unavailable

- **Trigger:** Alert OpenBaoUnavailable; sign errors; readiness shows openbao failing.
- **Roles:** Operator with unseal-share custody.
- **Last reviewed:** 2026-11-19 (draft; validate in a game day before R1)

## Procedure
1. Check `bao status` and logs: sealed, network, or storage fault?
2. If sealed: assemble the quorum of unseal-share custodians; unseal one share at a time on the affected node; never log shares.
3. If raft quorum lost: follow the raft recovery procedure from the latest snapshot (see backup-recovery-dr.md section 2.1).
4. While OpenBao is sealed or unreachable, token issuance returns 503 by design (no key cache); validation of existing tokens and JWKS continue.
5. After recovery confirm readiness, signing latency metric, and that no weaker fallback was used (log search for `key.fallback`, which must not exist).

## Verification
readiness green; key_sign_duration normal; token endpoint 200; alert resolved.

## Escalation
If the procedure does not restore service within the RTO, escalate to the platform owner and open a full-platform recovery (see `../backup-recovery-dr.md`).
