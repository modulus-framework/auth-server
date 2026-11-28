# Implementation readiness

> **Historical snapshot:** the notes and table below describe the spec pack before and early in implementation, and several statements are no longer true. For what is built now read `implementation-status.md`, and for what is still open `security-integration-gaps.md`.
>
> Snapshot of the spec pack on 2026-11-20. "Ready" means the module can start implementation in its milestone (`release-roadmap.md`): the spec has no open `[NEEDS CLARIFICATION]`, the plan is accepted, the data model has column-level definitions, the HTTP contract exists as OpenAPI 3.1, and tasks exist for every requirement. Implementation starts with **M0** (spikes S1–S4 and module 000).

## What "ready" does not mean
- **Four ADRs stay Proposed until their spike runs** (ADR-002 S3, ADR-003 S1, ADR-006 S2, ADR-007 S4). Their designs are the implementation baseline and each spike plan states the fallback; a failed spike amends the ADR and the dependent spec before that module starts. Modules 000 and the spikes themselves do not depend on them.
- **Implementation status (2026-11-22), tracked in `implementation-status.md`:** M0 foundation has started in code. Module 000 (T001–T022), module 001 (all but the quickstart checkpoint), module 002 (setup, platform administrators) and a first slice of module 013 (permission catalogue, role rules, RBAC authorizer, `authz` schema, role and assignment commands) a first slice of module 004 (users schema, password hasher, platform identity port) a first slice of module 007 (OpenIddict per organization: discovery, JWKS, client credentials, authorization code with PKCE), a first slice of module 009 (login page, logout), module 011 sessions and a first slice of module 008 (OAuth clients with hashed secrets and rotation) are implemented and tested; see each `tasks.md`. Not yet built: 013 HTTP endpoints, ABAC and evaluate API; 002 maintenance, settings, flags, health, break-glass. Module 004 beyond the first slice. Traceability rows stay `specified` until a requirement is fully done (the CSV has no partial status).
- **Earlier statement, true when written:** no code, test or contract had been executed. The OpenAPI files were generated from the contract lists and spec text and checked for structural consistency only (references resolve, path parameters declared, operation ids unique); they have not been linted with Spectral or exercised.
- **Column definitions are a baseline, not final DDL.** EF configurations and first migrations are produced from them in each module's first tasks, and tuning (indexes, partitioning) happens against real data (spike S3, load tests).
- **R2 and R3 specs (100–106, 200–202) remain outlines**, as the pack convention requires: they are expanded before their release starts. Their decisions are recorded in the outlines and `open-questions.md`.
- **Dependency versions are not locked** and no licence is "Verified" yet; that is an M0 task (`docs/compliance/dependency-inventory.md`).
- The `pwsh` checks (`scripts/check-all.ps1`) were not run in the authoring environment; equivalent checks were run with a script (see below). Run them in CI before accepting.

## Per-module status
| Module | Release | FRs / scenarios | Tables | OpenAPI | Plan | Tasks | Conditional on |
|---|---|---|---|---|---|---|---|
| 000 platform-foundation | R1 | 8 / 10 | 2 | 3 ops | Accepted | 22 | none |
| 001 organization-tenancy | R1 | 8 / 14 | 5 | 16 ops | Accepted | 26 | S3 |
| 002 platform-bootstrap | R1 | 7 / 14 | 7 | 16 ops | Accepted | 24 | none |
| 003 notifications | R1 | 4 / 6 | 4 | 7 ops | Accepted | 18 | none |
| 004 users-credentials | R1 | 10 / 17 | 10 | 23 ops | Accepted | 30 | none |
| 005 units-groups | R1 | 5 / 8 | 7 | 18 ops | Accepted | 20 | none |
| 006 key-lifecycle | R1 | 7 / 10 | 5 | 7 ops | Accepted | 24 | S2 |
| 007 oidc-protocol | R1 | 9 / 15 | 6 | 12 ops | Accepted | 28 | S1 |
| 008 applications-scopes | R1 | 7 / 12 | 11 | 24 ops | Accepted | 24 | none |
| 009 authentication-flows | R1 | 9 / 13 | 3 | 20 ops | Accepted | 28 | S4 |
| 010 mfa-totp | R1 | 8 / 10 | 4 | 9 ops | Accepted | 26 | none |
| 011 sessions-devices | R1 | 12 / 17 | 7 | 23 ops | Accepted | 34 | none |
| 012 consent | R1 | 4 / 5 | 1 | 7 ops | Accepted | 18 | none |
| 013 authorization | R1 | 5 / 11 | 7 | 21 ops | Accepted | 20 | none |
| 014 oidc-federation | R1 | 6 / 9 | 4 | 11 ops | Accepted | 22 | none |
| 015 audit-security-events | R1 | 6 / 9 | 6 | 6 ops | Accepted | 22 | none |
| 016 management-api | R1 | 7 / 9 | 4 | 14 ops | Accepted | 24 | none |
| 017 identity-console | R1 | 6 / 7 | 0 | 5 ops | Accepted | 18 | S4 |
| 018 account-portal | R1 | 2 / 2 | 0 | 5 ops | Accepted | 10 | S4 |
| 019 branding-templates | R1.1 | 3 / 3 | 2 | 4 ops | Accepted | 16 | none |
| 020 reporting-dashboards | R1 | 2 / 2 | 2 | 3 ops | Accepted | 14 | none |
| 021 operations | R1 | 5 / 5 | 0 | n/a (no HTTP API) | Accepted | 15 | none |

## Shared artefacts
- `docs/architecture/api/openapi-common.yaml`: shared error, pagination, idempotency, concurrency and security components.
- `specs/013-authorization/contracts/permission-catalogue.md`: the control-plane permission catalogue (generated from the OpenAPI `x-required-permission` values) with the default role mapping.
- `docs/architecture/spikes/S1-plan.md` to `S4-plan.md`: executable plans for the four M0 spikes.
- `docs/operations/runbooks/`: nine runbooks, each to be exercised in a game day before R1.

## Start here (M0)
1. Run spikes S3 and S1 first (critical path), then S2 and S4; update ADR-002/003/006/007 and the conditional specs.
2. Implement module 000 (`specs/000-platform-foundation/tasks.md`, T001 onward): solution layout, building blocks, CI gates, Compose.
3. Lock and verify dependency versions and licences in the inventory.
4. Re-validate milestone estimates at the M0 exit (schedule moves, scope does not, owner decision D3).

## Checks run on 2026-11-20 (script equivalents)
Every FR has at least one scenario and every scenario references an existing FR; every FR appears in its module's `tasks.md`; no `[NEEDS CLARIFICATION]` remains in a non-outline spec; every OpenAPI reference resolves; the module dependency graph is acyclic; each schema has one owning module.
