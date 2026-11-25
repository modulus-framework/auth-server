# ADR-005: Token strategy and revocation

- **Status:** Accepted (2026-11-20, on the owner's instruction to make the spec pack implementation-ready)
- **Date:** 2026-11-19
- **Deciders:** project owner

## Context
Fast local validation (NFR-PERF-003) conflicts with immediate revocation (SEC-015, AC-019) and BR-017.

## Options considered
(a) Long-lived JWTs. (b) Short-lived JWT access tokens plus revocable refresh tokens plus a Valkey deny-list for emergencies. (c) Reference tokens everywhere.

## Decision
Option (b) by default: JWT ES256, 10-minute lifetime, rotating refresh tokens with reuse detection, deny-list by session id and kid. Applications or resources flagged sensitive use reference tokens validated by introspection. Resource-server helper documents the staleness window.

## Consequences
Worst-case staleness for JWT resources equals the access-token lifetime unless the resource opts into introspection. Documented in the integration guide.

## Decision update (2026-11-20, proposed)
How the major servers (Okta, Auth0, Keycloak, Entra ID) handle this is the same trade-off: short-lived self-contained access tokens, revocation enforced at the authorization server, and immediate effect only where the resource checks. We adopt that explicitly.

- **PostgreSQL is the source of truth for revocation state** (session status, refresh-token family, `kid` state, device state). Valkey only accelerates reads and fans out invalidation by pub/sub. Losing Valkey never loses a revocation.
- **Every authorization-server endpoint checks authoritative state.** Authorization, token (code and refresh), userinfo, introspection and SSO continuation read Valkey first and PostgreSQL when Valkey is unavailable, and are never skipped. If PostgreSQL is unavailable they fail closed.
- **Only local JWT validation inside a resource server has bounded staleness**, equal to the access-token lifetime (default 10 min, ceiling 60 min). This is documented as an accepted residual risk, not hidden. `kid` revocation is not subject to it for new validation because the key leaves JWKS immediately (resources refresh JWKS within its `max-age` of 5 min or less).
- **Resource-server helper (FR-OID-009)** offers `RevocationCheck: None | Introspect | SessionFeed`, with `Introspect` required for resources flagged sensitive (reference tokens). Organizations with high assurance may lower the access-token lifetime (recommended 5 min).
- **Device lock (ADR-019)** adds device state to the same mechanism: revoking a device revokes its sessions and refresh families at once.
