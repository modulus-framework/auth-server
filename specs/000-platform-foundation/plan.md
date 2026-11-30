# Implementation Plan: Platform foundation

**Spec**: `specs/000-platform-foundation/spec.md` · **Status**: Accepted · **Last updated**: 2026-11-20

## 1. Technical context
.NET 10 / ASP.NET Core minimal APIs, EF Core (writes) + Dapper (reads), PostgreSQL, Valkey, OpenBao, Serilog/OpenTelemetry. Tests: xUnit, Testcontainers, Architecture.Tests, Isolation.Tests. Every package must have an approved entry in `docs/compliance/dependency-inventory.md`.

## 2. Constitution check
| Principle | Compliant? | How / Exception |
|---|---|---|
| I Organization isolation | Compliant (design) | N/A: owns no organization data; relies on the organization guard of the modules it calls. |
| II Deny by default | Compliant (design) | Negative-path scenarios exist for every authorisation decision in this module. |
| III OpenIddict boundary | Compliant (design) | OpenIddict packages referenced only by the Protocol module Infrastructure project. |
| IV Secrets | Compliant (design) | Sensitive fields marked `[Sensitive]`; redaction canary tests extended for this module. |
| V Audit atomicity | Compliant (design) | Privileged commands write audit + outbox rows in the same transaction. |
| VI Tests first | Compliant (design) | One tagged test per AS-id; tasks order tests before implementation. |
| VII Contract-first | Compliant (design) | `contracts/` reviewed before implementation. |
| VIII Module boundaries | Compliant (design) | Depends only on Contracts of: none. |
| IX License gate | Compliant (design) | New packages recorded in the inventory before use. |
| X Simplicity | Compliant (design) | No setting or table without an FR. |
| XI Fail safe | Compliant (design) | Failure-mode table below is tested. |
| XII Observable | Compliant (design) | RED metrics and structured events listed in section 7. |

## 3. Module boundary
- Owned schema: core (outbox, consumed events) and quartz (job store); no business schema
- Depends on (Contracts): none
- Events published: `(none)`
- Public contract surface: see `contracts/contracts.md`.

## 4. Data model and migrations
See `data-model.md`. Forward-only expand/contract migrations in the module's own history table.

## 5. Key design decisions
State machines: `docs/architecture/state-machines.md`. ADRs that bind this module: 001, 011, 012
- **Authorization seam (FR-FND-006):** the authorization pipeline behaviour calls `IPermissionAuthorizer` (in `BuildingBlocks.Application`) using permissions declared on commands/queries. 013 provides the implementation (FR-AZ-002), so no module references 013 to enforce permissions. Until it is registered the default implementation denies everything (Constitution I/XI: deny by default, fail closed).

- **Pipeline order (FR-FND-006):** organization-context → validation → authorization (`IPermissionAuthorizer`) → idempotency → unit-of-work (EF transaction, `set_config` organization, outbox and audit rows in the same transaction) → handler → audit. A missing organization context throws before any query.
- **Error model (FR-FND-003):** domain `Result<T>` errors map to RFC 9457 problems with stable codes in one central mapper; unhandled exceptions become `500 internal.error` with a trace id and no detail.
- **Outbox (ADR-011):** `core.outbox_messages` written by the unit-of-work; the Worker polls `(state, available_at)`, dispatches idempotently with exponential backoff, and dead-letters after the configured attempts. Consumers record `core.consumed_events`.
- **Configuration (FR-FND-005):** `IOptions` with data-annotation validation run at start-up (`ValidateOnStart`); OpenBao references resolved before validation; failures stop the host with the setting name, never its value.
- **Health:** `/health/live` has no dependency checks; `/health/ready` checks PostgreSQL, Valkey, OpenBao and pending migrations with a 2 s per-check timeout. SIGTERM stops accepting, drains in-flight work for up to 30 s.
- **Architecture tests:** NetArchTest rules for module boundaries, OpenIddict isolation, `IgnoreQueryFilters`/raw SQL allow-list, and "no static state holding organization data".
- **CI (FR-FND-007):** build, unit, arch, integration, contract, isolation, redaction, licence, vulnerability, secret scan, SBOM, OpenAPI lint and breaking-change diff run on every pull request; the permission catalogue is checked against the OpenAPI `x-required-permission` values.

## Database login limits (FR-FND-009)
- **Permissions:** each module that owns a protected table revokes `DELETE` from `synvro_app` and `synvro_platform` in a migration of its own (core 0003, users 0012, applications 0009, protocol 0008). `synvro_eraser` keeps its own grants. A later feature that deletes from one of these tables must change the requirement first.
- **Administrators:** migration 0003 of module 002. A trigger stamps `change_recorded_at` with the database's clock on an insert and on a change of role, status or user, and refuses a host that writes that column. A `SECURITY DEFINER` trigger writes the platform audit record `platform.admin.change_recorded` (actor system; the row's id and its role). The migrator is not bound by the refusal.
- **Reporting:** the Worker counts every minute the rows stamped in the last 7 days (the window of the hold release alert), read only as `synvro_platform`: `synvro_platform_admins_changed_recently`; event 95 on failure; rules in `deploy/prometheus/platform-admin-alerts.yml`.
- **Not covered:** reading and overwriting. Taking over an **existing** administrator by overwriting that user's password hash or e-mail address changes no administrator row and is not recorded. Rows in `authz.role_assignments` are not covered.

## 6. Security considerations
Abuse cases: AB-19, AB-20. Step-up and audit requirements follow the spec; secrets handling per Constitution IV.

## 7. Observability
RED metrics per endpoint and organization; structured log events for each state transition; audit events for each privileged command; alert candidates listed in `docs/operations/observability.md`.

## 8. Failure modes
| Condition | Required behaviour | Test |
|---|---|---|
| PostgreSQL unavailable | Readiness fails; requests return 503 problem+json; no partial writes | integration |
| Valkey unavailable | Per ADR-009 (security counters fail closed, read caches fail open) | fault-injection |

## 9. Rollout and rollback
Feature flag for any risky behaviour change; expand/contract migrations so the previous release keeps working during rollout.

## 10. Test strategy
Scenarios `AS-FND-nn` map to tests as follows: domain rules → unit; persistence, RLS and pipelines → integration (Testcontainers); endpoints → contract tests; organization-scoped endpoints → also `Isolation.Tests`; UI → Playwright/axe where applicable.

## 11. Complexity and exceptions
None recorded.
