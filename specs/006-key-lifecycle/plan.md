# Implementation Plan: Key lifecycle

**Spec**: `specs/006-key-lifecycle/spec.md` · **Status**: Accepted (conditional on spike S2) · **Last updated**: 2026-11-20

## 1. Technical context
.NET 10 / ASP.NET Core minimal APIs, EF Core (writes) + Dapper (reads), PostgreSQL, Valkey, OpenBao, Serilog/OpenTelemetry. Tests: xUnit, Testcontainers, Architecture.Tests, Isolation.Tests. Every package must have an approved entry in `docs/compliance/dependency-inventory.md`.

## 2. Constitution check
| Principle | Compliant? | How / Exception |
|---|---|---|
| I Organization isolation | Compliant (design) | Planned: all tables carry `organization_id` with RLS; handlers resolve `IOrganizationContext`; isolation tests cover every endpoint. |
| II Deny by default | Compliant (design) | Negative-path scenarios exist for every authorisation decision in this module. |
| III OpenIddict boundary | Compliant (design) | OpenIddict packages referenced only by the Protocol module Infrastructure project. |
| IV Secrets | Compliant (design) | Sensitive fields marked `[Sensitive]`; redaction canary tests extended for this module. |
| V Audit atomicity | Compliant (design) | Privileged commands write audit + outbox rows in the same transaction. |
| VI Tests first | Compliant (design) | One tagged test per AS-id; tasks order tests before implementation. |
| VII Contract-first | Compliant (design) | `contracts/` reviewed before implementation. |
| VIII Module boundaries | Compliant (design) | Depends only on Contracts of: 001 (event contracts only). |
| IX License gate | Compliant (design) | New packages recorded in the inventory before use. |
| X Simplicity | Compliant (design) | No setting or table without an FR. |
| XI Fail safe | Compliant (design) | Failure-mode table below is tested. |
| XII Observable | Compliant (design) | RED metrics and structured events listed in section 7. |

## 3. Module boundary
- Owned schema: keys
- Depends on (Contracts): 001 (event contracts only)
- Events published: `keys.organization_keys_ready`, `key.rotated`, `key.activated`, `key.retired`, `key.revoked`, `key.destroyed`
- Public contract surface: see `contracts/contracts.md`.

## 4. Data model and migrations
See `data-model.md`. Forward-only expand/contract migrations in the module's own history table.

## 5. Key design decisions
State machines: `docs/architecture/state-machines.md`. ADRs that bind this module: 006
- **Signer abstraction:** `IKeySigner` with the Transit implementation (ADR-006; no KV signer); `SigningCredentials` adapter for the protocol module; JWKS is built from `key_versions.public_jwk` only.
- **Lifecycle (FR-KEY-001..003):** a Worker job drives `Generated → Active → Retiring → Retired → Destroyed` by the key policy; a unique partial index guarantees one `Active` key per `(organization, purpose, algorithm)`; rotation takes a per-organization advisory lock.
- **Revocation (FR-KEY-004):** state `Revoked` is written in PostgreSQL first (authoritative), then published on Valkey pub/sub; every authorization-server endpoint reads PostgreSQL when Valkey is unavailable (ADR-005 update).
- **Provisioning:** consumes `organization.provisioning_requested`, creates the initial signing and encryption keys, publishes `organization.provisioning_step_completed` with `step=keys`.
- **Data Protection (FR-KEY-006):** ring in `keys.data_protection_keys` encrypted by a Transit key, cached in memory after load; start-up fails closed if it cannot be decrypted.

## 6. Security considerations
Abuse cases: AB-13, AB-22. Step-up and audit requirements follow the spec; secrets handling per Constitution IV.

## 7. Observability
RED metrics per endpoint and organization; structured log events for each state transition; audit events for each privileged command; alert candidates listed in `docs/operations/observability.md`.

## 8. Failure modes
| Condition | Required behaviour | Test |
|---|---|---|
| PostgreSQL unavailable | Readiness fails; requests return 503 problem+json; no partial writes | integration |
| Valkey unavailable | Per ADR-009 (security counters fail closed, read caches fail open) | fault-injection |
| OpenBao unavailable or sealed | Issuance 503 immediately (no cache); validation and JWKS unaffected; never weaker crypto | fault-injection |

## 9. Rollout and rollback
Feature flag for any risky behaviour change; expand/contract migrations so the previous release keeps working during rollout.

## 10. Test strategy
Scenarios `AS-KEY-nn` map to tests as follows: domain rules → unit; persistence, RLS and pipelines → integration (Testcontainers); endpoints → contract tests; organization-scoped endpoints → also `Isolation.Tests`; UI → Playwright/axe where applicable.

## 11. Complexity and exceptions
None recorded.
