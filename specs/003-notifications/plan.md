# Implementation Plan: Notifications

**Spec**: `specs/003-notifications/spec.md` · **Status**: Accepted · **Last updated**: 2026-11-20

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
| VIII Module boundaries | Compliant (design) | Depends only on Contracts of: 001. |
| IX License gate | Compliant (design) | New packages recorded in the inventory before use. |
| X Simplicity | Compliant (design) | No setting or table without an FR. |
| XI Fail safe | Compliant (design) | Failure-mode table below is tested. |
| XII Observable | Compliant (design) | RED metrics and structured events listed in section 7. |

## 3. Module boundary
- Owned schema: notify
- Depends on (Contracts): 001
- Events published: `notification.delivered`, `notification.failed`, `notification.dead_lettered`
- Public contract surface: see `contracts/contracts.md`.

## 4. Data model and migrations
See `data-model.md`. Forward-only expand/contract migrations in the module's own history table.

## 5. Key design decisions
State machines: `docs/architecture/state-machines.md`. ADRs that bind this module: 001, 011, 012
- **Channel contract:** `INotificationChannel` (SMTP via MailKit in R1; SMS and push channels plug in later); organization SMTP settings override the platform default; credentials are OpenBao references.
- **Delivery (FR-NTF-002):** callers enqueue by `(template, subject, dedupe_key)` through the outbox; the Worker renders at send time, sends, then purges `payload_enc`; backoff 1 m, 5 m, 30 m, 2 h up to 8 attempts, then `DeadLettered` and an alert.
- **Delivery worker (implemented):** lease-based claim with `FOR UPDATE SKIP LOCKED`, attempt counted at claim, send outside any transaction, result recorded only for the same attempt; payloads sealed with a versioned key ring (`Notifications:PayloadKey`, `RetiredPayloadKeys`); provider port `INotificationChannel` and renderer port `IMessageRenderer`.
- **Templates (FR-NTF-003):** Liquid-style engine chosen in spike S4, allow-listed variables and filters, validated at save (422), locale fallback `locale → organization default → en`, versions immutable.
- **Privacy (FR-NTF-004):** history keeps hashes and status only; links and tokens exist only inside `payload_enc` until sent or expired.
- **`ITemplateStore`:** the only way other modules (019) read or write templates.

## 6. Security considerations
Abuse cases: AB-12, AB-16. Step-up and audit requirements follow the spec; secrets handling per Constitution IV.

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
Scenarios `AS-NTF-nn` map to tests as follows: domain rules → unit; persistence, RLS and pipelines → integration (Testcontainers); endpoints → contract tests; organization-scoped endpoints → also `Isolation.Tests`; UI → Playwright/axe where applicable.

## 11. Complexity and exceptions
None recorded.
