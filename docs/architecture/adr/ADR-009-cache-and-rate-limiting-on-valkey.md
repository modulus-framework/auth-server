# ADR-009: Cache and rate limiting on Valkey

- **Status:** Accepted (2026-11-20, on the owner's instruction to make the spec pack implementation-ready)
- **Date:** 2026-11-19
- **Deciders:** project owner

## Context
Valkey is shared state for counters, caches and deny-lists. Its outage behaviour must be explicit.

## Options considered
(a) Fail open everywhere. (b) Fail closed everywhere. (c) Per-use policy.

## Decision
Option (c): security counters (lockout, OTP, token rate limits) fail closed in strict mode and fall back to a conservative per-instance limiter otherwise; read caches fail open to PostgreSQL; deny-lists fall back to introspection-time checks. Keys are prefixed r:{organizationId}:. Pub/sub invalidates organization-status and policy caches.

## Consequences
Requires explicit tests (fault injection) and an operations runbook.

## Decision update (2026-11-20, proposed)
"Deny-lists fall back to introspection-time checks" is made precise: when Valkey is unavailable, every authorization-server endpoint (authorize, token, userinfo, introspect, SSO continuation, device gate) reads session, token-family, `kid` and device state directly from PostgreSQL, which is authoritative (ADR-005). These checks are slower but never skipped, and they fail closed when PostgreSQL is also unavailable. Staleness exists only for local JWT validation inside resource servers and is bounded by the access-token lifetime. Security counters keep the policy above (strict mode fails closed).
