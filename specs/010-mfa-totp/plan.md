# Implementation Plan: MFA / TOTP and recovery codes

**Spec**: `specs/010-mfa-totp/spec.md` · **Status**: Accepted · **Last updated**: 2026-11-20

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
| VIII Module boundaries | Compliant (design) | Depends only on Contracts of: 004, 003. |
| IX License gate | Compliant (design) | New packages recorded in the inventory before use. |
| X Simplicity | Compliant (design) | No setting or table without an FR. |
| XI Fail safe | Compliant (design) | Failure-mode table below is tested. |
| XII Observable | Compliant (design) | RED metrics and structured events listed in section 7. |

## 3. Module boundary
- Owned schema: mfa (authenticators, recovery_codes, trusted browsers)
- Depends on (Contracts): 004, 003
- Events published: `mfa.enrolled|removed|reset`, `mfa.challenge_failed`, `recovery_code.used`, `trusted_browser.issued|revoked`
- Public contract surface: see `contracts/contracts.md`.

## 4. Data model and migrations
See `data-model.md`. Forward-only expand/contract migrations in the module's own history table.

## 5. Key design decisions
State machines: `docs/architecture/state-machines.md`. ADRs that bind this module: 001, 011, 012, 020 (authentication methods architecture)
- **Contract (FR-MFA-008):** `IAuthenticator` plus `IAuthenticatorRegistry` live in 010 Contracts; TOTP and recovery codes are registered through the same mechanism; capability descriptors are code-defined, not tenant data (ADR-020).
- **TOTP (FR-MFA-001/002):** secret generated server-side, stored encrypted; verification window ±1; the accepted time-step is stored per user so a step is accepted once; failures rate-limited per account.
- **Recovery codes (FR-MFA-003):** 10 codes, 80 bits each, stored hashed; regenerating replaces the whole set; each use is audited and notified.
- **Trusted browser (FR-MFA-005):** signed server-issued token bound to user and policy, revoked on password change or MFA reset; explicitly not device proof.
- **Admin reset (FR-MFA-004):** step-up, audited, user notified, sessions optionally revoked.

## 6. Security considerations
Abuse cases: AB-10, AB-11. Step-up and audit requirements follow the spec; secrets handling per Constitution IV.

## 7. Observability
RED metrics per endpoint and organization; structured log events for each state transition; audit events for each privileged command; alert candidates listed in `docs/operations/observability.md`.

## 8. Failure modes
| Condition | Required behaviour | Test |
|---|---|---|
| PostgreSQL unavailable | Readiness fails; requests return 503 problem+json; no partial writes | integration |
| Valkey unavailable | Per ADR-009 (security counters fail closed, read caches fail open) | fault-injection |
| OpenBao unavailable | Cached material until TTL, then 503; never weaker crypto | fault-injection |

## 9. Rollout and rollback
Feature flag for any risky behaviour change; expand/contract migrations so the previous release keeps working during rollout.

## 10. Test strategy
Scenarios `AS-MFA-nn` map to tests as follows: domain rules → unit; persistence, RLS and pipelines → integration (Testcontainers); endpoints → contract tests; organization-scoped endpoints → also `Isolation.Tests`; UI → Playwright/axe where applicable.

## 11. Complexity and exceptions
None recorded.
