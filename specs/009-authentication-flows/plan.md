# Implementation Plan: Authentication flows and Auth Portal

**Spec**: `specs/009-authentication-flows/spec.md` · **Status**: Accepted (conditional on spike S4) · **Last updated**: 2026-11-20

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
| VIII Module boundaries | Compliant (design) | Depends only on Contracts of: 004, 007, 010, 011, 013. |
| IX License gate | Compliant (design) | New packages recorded in the inventory before use. |
| X Simplicity | Compliant (design) | No setting or table without an FR. |
| XI Fail safe | Compliant (design) | Failure-mode table below is tested. |
| XII Observable | Compliant (design) | RED metrics and structured events listed in section 7. |

## 3. Module boundary
- Owned schema: authn (login_attempts, login_challenges)
- Depends on (Contracts): 004, 007, 010, 011, 013
- Events published: `auth.login_succeeded|failed`, `auth.logout`, `auth.step_up_completed`, `auth.new_device_login`
- Public contract surface: see `contracts/contracts.md`.

## 4. Data model and migrations
See `data-model.md`. Forward-only expand/contract migrations in the module's own history table.

## 5. Key design decisions
State machines: `docs/architecture/state-machines.md`. ADRs that bind this module: 007
- **Step pipeline:** an ordered, capability-driven list built from 010's `IAuthenticatorRegistry` and the effective policies (MFA, device lock, step-up `acr`); state lives in `authn.login_challenges`, not in hidden form fields.
- **Errors:** every primary-authentication failure shows the same message and takes similar time; device and MFA failures after primary success use their own generic messages that reveal nothing about other accounts.
- **Pages:** server-rendered templates with a per-request nonce CSP, antiforgery on every POST, `Cache-Control: no-store`, and only first-party scripts (device proof, form helpers); theme through a same-origin stylesheet of CSS variables.
- **SSO and logout:** the SSO session is the 011 session; RP-initiated logout revokes it, and back-channel logout tokens are delivered by the Worker with retry and dead-letter.
- **Step-up (FR-AUT-007):** `/auth/reauthenticate` returns when `auth_time` is within `max_age`; the pipeline raises the required `acr` when policy demands it.
- **Device gate (FR-AUT-009):** called after credentials and MFA through 011 `IDeviceGate`.

## 6. Security considerations
Abuse cases: AB-09, AB-10, AB-12, AB-18. Step-up and audit requirements follow the spec; secrets handling per Constitution IV.

## 7. Observability
RED metrics per endpoint and organization; structured log events for each state transition; audit events for each privileged command; alert candidates listed in `docs/operations/observability.md`.

## 8. Failure modes
| Condition | Required behaviour | Test |
|---|---|---|
| PostgreSQL unavailable | Readiness fails; requests return 503 problem+json; no partial writes | integration |
| Valkey unavailable | Per ADR-009 (security counters fail closed, read caches fail open) | fault-injection |
| OpenBao unavailable | Cached material until TTL, then 503; never weaker crypto | fault-injection |
| Downstream HTTP/SMTP failure | Outbox retry with backoff and dead-letter; alert on DLQ depth | integration |

## 9. Rollout and rollback
Feature flag for any risky behaviour change; expand/contract migrations so the previous release keeps working during rollout.

## 10. Test strategy
Scenarios `AS-AUT-nn` map to tests as follows: domain rules → unit; persistence, RLS and pipelines → integration (Testcontainers); endpoints → contract tests; organization-scoped endpoints → also `Isolation.Tests`; UI → Playwright/axe where applicable.

## 11. Complexity and exceptions
None recorded.
