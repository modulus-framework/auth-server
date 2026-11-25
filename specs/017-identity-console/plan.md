# Implementation Plan: Identity Console (React)

**Spec**: `specs/017-identity-console/spec.md` · **Status**: Accepted (conditional on spike S4) · **Last updated**: 2026-11-20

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
| VIII Module boundaries | Compliant (design) | Depends only on Contracts of: 016. |
| IX License gate | Compliant (design) | New packages recorded in the inventory before use. |
| X Simplicity | Compliant (design) | No setting or table without an FR. |
| XI Fail safe | Compliant (design) | Failure-mode table below is tested. |
| XII Observable | Compliant (design) | RED metrics and structured events listed in section 7. |

## 3. Module boundary
- Owned schema: (none; static SPA + BFF)
- Depends on (Contracts): 016
- Events published: `(consumes API only)`
- Public contract surface: see `contracts/contracts.md`.

## 4. Data model and migrations
See `data-model.md`. Forward-only expand/contract migrations in the module's own history table.

## 5. Key design decisions
State machines: `docs/architecture/state-machines.md`. ADRs that bind this module: 007
- **BFF:** hosted in `Synvro.Host.Web`; OIDC code flow with PKCE as a confidential client of the Platform Organization; tokens and refresh handled server-side with single-flight refresh (a lock per session) so tabs never trip reuse detection; `__Host-` cookie, antiforgery and Origin/Sec-Fetch-Site checks on every state-changing call. The antiforgery token is returned by `GET /bff/user` (`csrfToken`) and sent in the `X-CSRF-Token` request header (same for 018; see security-baseline.md). A missing or wrong token returns 403 `csrf.invalid`..
- **Routes (FR-CON-002):** generated from `/admin/v1/me/capabilities`; a route the caller cannot use is absent, and the API still enforces authorization.
- **Client:** typed API client generated from the admin OpenAPI; destructive actions use typed confirmation and the step-up flow.
- **Accessibility and i18n:** Radix primitives, Tailwind, WCAG 2.2 AA, message catalogs shared with the server.

## 6. Security considerations
Abuse cases: AB-03, AB-12, AB-14, AB-18. Step-up and audit requirements follow the spec; secrets handling per Constitution IV.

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
Scenarios `AS-CON-nn` map to tests as follows: domain rules → unit; persistence, RLS and pipelines → integration (Testcontainers); endpoints → contract tests; organization-scoped endpoints → also `Isolation.Tests`; UI → Playwright/axe where applicable.

## 11. Complexity and exceptions
None recorded.
