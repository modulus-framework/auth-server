# ADR-003: OpenIddict multi-organization integration strategy

- **Status:** Accepted 2026-11-21, option (a), with the residual verification listed below (spike S1: E1, E2 validation path, E3, E4, E5, E7 pass; results in specs/007-oidc-protocol/research.md)
- **Date:** 2026-11-19
- **Deciders:** project owner (pending review)

## Context
OpenIddict is a protocol engine configured through process-wide options. Synvro needs per-organization issuers, per-organization signing/encryption keys, and per-organization client/scope/token stores.

## Options considered
(a) Custom OpenIddict event handlers resolving issuer and credentials from IOrganizationContext, custom EF entity types carrying organization_id. (b) A separate OpenIddict service container per organization (shell-per-tenant). (c) Build the protocol layer ourselves.

## Decision
Option (a), verified by spike S1 (OpenIddict 7.9.0). Success criteria: distinct issuer and JWKS per Host; a token signed for organization A is rejected by organization B validation; stores filter by organization; no static per-organization state; p95 within NFR-PERF-002. If (a) fails, fall back to (b). (c) is rejected (BRS §1).

## Findings from spike S1
1. Issuer and credentials are supplied per request by replacing `IOptionsMonitor<OpenIddictServerOptions>` with a monitor that returns one fully built options instance per organization (from `IOptionsFactory<OpenIddictServerOptions>`, then the organization's `Issuer` and credentials). No OpenIddict patch is needed.
2. The per-organization options instances are expensive to build: they live in a singleton cache with explicit invalidation on key rotation, settings change and suspension. No organization context means an exception, never a default.
3. Custom EF entity types carry `organization_id`; the default global unique index on `client_id` is replaced by `(organization_id, client_id)`; query filter plus RLS (ADR-002).
4. OpenIddict's entity cache is scope-bound; no cache survives across requests, so it is not a cross-organization path.
5. Key rotation: list order decides the signing key, every listed key is published; publish, activate, retire with the overlap longer than the longest token lifetime.
6. Not provided by OpenIddict 7.9.0: OP-side back-channel logout, dynamic client registration, DPoP. PAR, mTLS client authentication, token exchange and the device flow are built in and can be enabled by configuration when their release arrives.
7. Residual verification (module 007 isolation tests): introspection, userinfo and revocation replay across organizations, ID and refresh tokens, suspended-organization behaviour, logging review.

## Consequences
Locks the shape of modules 006, 007, 008. Features not provided by OpenIddict are custom extensions in the Protocol module (back-channel logout, dynamic client registration) or dropped (DPoP); PAR, mTLS and token exchange are available by configuration (R2 or later, decided in specs 007 and 110).
