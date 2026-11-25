# ADR-012: API conventions

- **Status:** Accepted (2026-11-20, on the owner's instruction to make the spec pack implementation-ready)
- **Date:** 2026-11-19
- **Deciders:** project owner

## Context
Consistency across ~100 endpoints and generated clients.

## Options considered
Decide error format, pagination, concurrency, idempotency, versioning.

## Decision
RFC 9457 problem details with stable codes; cursor pagination; ETag/row_version for optimistic concurrency; Idempotency-Key on creating POSTs; URL versioning /v1; actions as POST resource:verb; OpenAPI 3.1 generated and diffed in CI; correlation id header.

## Consequences
Uniform clients; breaking changes are visible in CI.
