# Runbook: Valkey outage

- **Trigger:** Alert `RateLimitCountersUnavailable`; readiness shows valkey failing; cache miss ratio 0; rate-limit errors.
- **Roles:** Operator.
- **Last reviewed:** 2026-11-19 (draft; validate in a game day before R1). 2026-11-28: the alert was delivered after Valkey was stopped in the development stack (`compose-alert-check.py`); the procedure itself has not been exercised.

## Procedure
1. Confirm platform is in degraded mode per ADR-009: caches fail open to PostgreSQL; the sign-in rate limits fall back to each instance counting by itself at half of each limit (web log event 80, metric `synvro_rate_limit_fallback_total`; event 81 on recovery). Strict mode, in which an organization would refuse logins, is not built. A wrong `Valkey:Password` has the same effect as an outage.
   Revocation is not weakened: session, token-family, `kid` and device state are read from PostgreSQL (authoritative, ADR-005/009 updates), so authorize, token, userinfo, introspection and the device gate stay correct, only slower. If PostgreSQL is also down they deny.
2. Restart or fail over Valkey; check memory/eviction and persistence.
3. After recovery, counters restart from zero: temporarily raise monitoring on lockout and OTP failures.
4. Verify organization-status and policy caches repopulate; pub/sub invalidation works (suspend/activate a test organization).

## Verification
readiness green; `RateLimitCountersUnavailable` cleared (it clears 5 minutes after the last request counted by one instance); test organization suspend propagates ≤ 5 s.

## Escalation
If the procedure does not restore service within the RTO, escalate to the platform owner and open a full-platform recovery (see `../backup-recovery-dr.md`).
