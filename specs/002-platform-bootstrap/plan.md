# Implementation Plan: Platform bootstrap and administrators

**Spec**: `specs/002-platform-bootstrap/spec.md` · **Status**: Accepted · **Last updated**: 2026-11-20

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
| VIII Module boundaries | Compliant (design) | Depends only on Contracts of: 001, 004, 013. |
| IX License gate | Compliant (design) | New packages recorded in the inventory before use. |
| X Simplicity | Compliant (design) | No setting or table without an FR. |
| XI Fail safe | Compliant (design) | Failure-mode table below is tested. |
| XII Observable | Compliant (design) | RED metrics and structured events listed in section 7. |

## 3. Module boundary
- Owned schema: platform
- Depends on (Contracts): 001, 004, 013
- Events published: `platform.setup_completed`, `platform.admin_changed`, `platform.maintenance_changed`, `platform.break_glass_granted|revoked`
- Public contract surface: see `contracts/contracts.md`.

## 4. Data model and migrations
See `data-model.md`. Forward-only expand/contract migrations in the module's own history table.

## 5. Key design decisions
State machines: `docs/architecture/state-machines.md`. ADRs that bind this module: 016
- **Setup (FR-PLT-001):** on an empty database the host issues a one-time token (hash stored, 30 min) into a `0600` file in `Platform:SetupTokenDirectory`, never into a log; the `setup-token` command of the web host prints it once and removes the file; `POST /setup/owner` creates the owner in the Platform Organization and sets `setup_completed_at` in the same transaction; afterwards setup mode is unreachable.
- **Platform Organization (FR-PLT-002):** created through the normal organization provisioning saga (001) with the Console registered as a confidential client; there is no special case in code.
- **Break-glass (FR-PLT-007):** state machine Requested → Approved → Granted → Expired/Revoked; approvals are rows with a uniqueness rule per approver; a grant requires two distinct non-requester approvals, one a platform owner; access is delivered as a time-limited scope checked by `PlatformScope` on every read; a background job expires grants; every read is audited with record ids.
- **Last owner (FR-PLT-003):** enforced in the command handler under a row lock on the owners set so concurrent demotions cannot both succeed.
- **Maintenance and flags (FR-PLT-004):** cached for the configured TTL (default 5 s); `hard` mode refuses authentication endpoints, `soft` returns 503 only for writes.

## 6. Security considerations
Abuse cases: AB-14, AB-21, AB-22. Step-up and audit requirements follow the spec; secrets handling per Constitution IV.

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
Scenarios `AS-PLT-nn` map to tests as follows: domain rules → unit; persistence, RLS and pipelines → integration (Testcontainers); endpoints → contract tests; organization-scoped endpoints → also `Isolation.Tests`; UI → Playwright/axe where applicable.

## 11. Complexity and exceptions
None recorded.
