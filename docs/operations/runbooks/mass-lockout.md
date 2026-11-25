# Runbook: Mass account lockout or credential-stuffing attack

- **Trigger:** AuthFailureSpike alert; many Locked accounts; user complaints.
- **Roles:** Security administrator.
- **Last reviewed:** 2026-11-19 (draft; validate in a game day before R1)

## Procedure
1. Identify attack pattern (IP ranges, user agents, targeted organizations) from security events.
2. Apply temporary mitigations: tighten per-IP rate limits for the organization, enable strict mode, block abusive networks at the proxy.
3. Do NOT bulk-unlock accounts until the attack stops; unlock verified victims individually (admin unlock is audited).
4. Force password reset for accounts with successful logins from attacker networks; revoke their sessions.
5. Notify affected users; review breached-password list freshness.
6. Record the incident and tune thresholds.

## Verification
failure rate back to baseline; no successful logins from blocked networks; lockouts decaying.

## Escalation
If the procedure does not restore service within the RTO, escalate to the platform owner and open a full-platform recovery (see `../backup-recovery-dr.md`).
