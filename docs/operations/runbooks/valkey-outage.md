# Runbook: Valkey outage

- **Trigger:** alert `ReadinessFailing` with `component="valkey"`, or `RateLimitCountersUnavailable`.
- **Roles:** operator.
- **Last reviewed:** 2026-12-05. The commands marked ✓ run in `scripts/compose-runbook-check.py` on the development stack. Not exercised by a person; validate in a game day before R1. The alerts were delivered with Valkey stopped (`compose-alert-check.py`).

## What to expect
Valkey holds only shared rate limit counters. Sign-in and tokens go on without it ✓. Each web instance counts by itself and allows **half** of each limit (web log event 80, metric `synvro_rate_limit_fallback_total`; event 81 on recovery), so with several instances an address gets more attempts in total. Sessions, token families, keys and organization status are read from PostgreSQL, so nothing revoked comes back. A wrong `Valkey:Password` looks the same as an outage.

## Procedure
1. Check the Valkey process, memory and password; restart or replace it. Nothing needs to be restored: the counters start again from zero.
2. While it is down, watch `AuthFailureSpike` and block abusive networks at the proxy if needed.
3. After recovery nothing needs restarting.

## Verification
Readiness is green; `ReadinessFailing` has cleared; `RateLimitCountersUnavailable` clears 5 minutes after the last request counted by one instance.

## Escalation
If the procedure does not restore service within the RTO, escalate to the platform owner and open a full-platform recovery (see `../backup-recovery-dr.md`).
