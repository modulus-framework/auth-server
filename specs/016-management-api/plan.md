# Implementation Plan: Management API and platform services

**Spec**: `specs/016-management-api/spec.md` · **Status**: Accepted · **Last updated**: 2026-11-20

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
| VIII Module boundaries | Compliant (design) | Depends only on Contracts of: 001, 013, 015. |
| IX License gate | Compliant (design) | New packages recorded in the inventory before use. |
| X Simplicity | Compliant (design) | No setting or table without an FR. |
| XI Fail safe | Compliant (design) | Failure-mode table below is tested. |
| XII Observable | Compliant (design) | RED metrics and structured events listed in section 7. |

## 3. Module boundary
- Owned schema: api (webhooks, webhook deliveries, idempotency keys, report jobs). Feature flags stay in 002 (`platform`).
- Depends on (Contracts): 001, 013, 015
- Events published: `webhook.delivery_failed`, `api.rate_limited`
- Public contract surface: see `contracts/contracts.md`.

## 4. Data model and migrations
See `data-model.md`. Forward-only expand/contract migrations in the module's own history table.

## 5. Key design decisions
State machines: `docs/architecture/state-machines.md`. ADRs that bind this module: 012
- **OpenAPI (FR-API-001):** each module contributes its contract; CI merges and lints them and diffs against the last release; the aggregated document is served at `/admin/v1/openapi.json`. *Changed 2026-12-27 (`proposal-openapi.md`):* the served document is generated from the code, because a merge of hand-written files cannot meet AS-API-01; the module contracts remain the design surface.
- **Idempotency (FR-API-003):** `Idempotency-Key` plus caller and request hash stored for 24 h; same hash returns the stored response, different hash returns 422.
- **Webhooks (FR-API-005):** HMAC-SHA-256 over `timestamp.body`, per-endpoint secret in OpenBao, 5 min replay window documented with a sample verifier, retry with backoff and dead-letter, manual replay, SSRF-safe delivery.
- **Rate limiting (FR-API-004):** token-bucket per principal and per organization in Valkey, headers on 429; strict-mode failure policy per ADR-009.
- **Reports:** `IReportGenerator` contract implemented by modules; 016 owns jobs, authorisation, audit and single-download storage.

## 6. Security considerations
Abuse cases: AB-16, AB-17, AB-19. Step-up and audit requirements follow the spec; secrets handling per Constitution IV.

## 7. Observability
RED metrics per endpoint and organization; structured log events for each state transition; audit events for each privileged command; alert candidates listed in `docs/operations/observability.md`.

## 8. Failure modes
| Condition | Required behaviour | Test |
|---|---|---|
| PostgreSQL unavailable | Readiness fails; requests return 503 problem+json; no partial writes | integration |
| Valkey unavailable | Per ADR-009 (security counters fail closed, read caches fail open) | fault-injection |
| Downstream HTTP/SMTP failure | Outbox retry with backoff and dead-letter; alert on DLQ depth | integration |

## 9. Rollout and rollback
Feature flag for any risky behaviour change; expand/contract migrations so the previous release keeps working during rollout.

## 10. Test strategy
Scenarios `AS-API-nn` map to tests as follows: domain rules → unit; persistence, RLS and pipelines → integration (Testcontainers); endpoints → contract tests; organization-scoped endpoints → also `Isolation.Tests`; UI → Playwright/axe where applicable.

## 11. Complexity and exceptions
None recorded.
