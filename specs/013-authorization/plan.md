# Implementation Plan: Authorization: RBAC and basic ABAC

**Spec**: `specs/013-authorization/spec.md` · **Status**: Accepted · **Last updated**: 2026-11-20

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
| VIII Module boundaries | Compliant (design) | Depends only on Contracts of: 001, 004, 005. |
| IX License gate | Compliant (design) | New packages recorded in the inventory before use. |
| X Simplicity | Compliant (design) | No setting or table without an FR. |
| XI Fail safe | Compliant (design) | Failure-mode table below is tested. |
| XII Observable | Compliant (design) | RED metrics and structured events listed in section 7. |

## 3. Module boundary
- Owned schema: authz
- Depends on (Contracts): 001, 004, 005
- Events published: `role.created|updated|deleted`, `role.assigned|unassigned`, `policy.published|rolled_back`, `authz.decision_denied (sampled allows)`
- Public contract surface: see `contracts/contracts.md`.

## 4. Data model and migrations
See `data-model.md`. Forward-only expand/contract migrations in the module's own history table.

## 5. Key design decisions
State machines: `docs/architecture/state-machines.md`. ADRs that bind this module: 008
- **Implements `IPermissionAuthorizer`** (declared in `BuildingBlocks.Application`, see 000 plan §5) for FR-AZ-002, and consumes 004/005 data to resolve subjects and group membership. 004 and 005 do not depend on 013.
- **Provides `IClaimsResolver`** to 007 (FR-AZ-001 claim resolution).

- **Evaluation:** organization guard → RBAC (cached per subject with a version) → ABAC (pure engine behind `IPolicyEngine`, depth/size/time budgets) → deny by default; explicit deny wins.
- **Permission catalogue:** code-defined; `contracts/permission-catalogue.md` is checked against the OpenAPI `x-required-permission` values in CI.
- **Policy lifecycle:** `Draft → Tested → Published → Superseded`; publish takes a per-policy lock, validates (no cross-organization references), swaps the active version atomically and bumps `policy_set_version`; rollback re-publishes older content as a new version.
- **Decision log:** all denies and a sampled share of allows (default 1 %), written asynchronously through the outbox; partitions monthly.

## 6. Security considerations
Abuse cases: AB-14, AB-02. Step-up and audit requirements follow the spec; secrets handling per Constitution IV.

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
Scenarios `AS-AZ-nn` map to tests as follows: domain rules → unit; persistence, RLS and pipelines → integration (Testcontainers); endpoints → contract tests; organization-scoped endpoints → also `Isolation.Tests`; UI → Playwright/axe where applicable.

## 11. Complexity and exceptions
None recorded.
