# Implementation Plan: Users and credentials

**Spec**: `specs/004-users-credentials/spec.md` · **Status**: Accepted · **Last updated**: 2026-11-20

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
| VIII Module boundaries | Compliant (design) | Depends only on Contracts of: 001, 003. |
| IX License gate | Compliant (design) | New packages recorded in the inventory before use. |
| X Simplicity | Compliant (design) | No setting or table without an FR. |
| XI Fail safe | Compliant (design) | Failure-mode table below is tested. |
| XII Observable | Compliant (design) | RED metrics and structured events listed in section 7. |

## 3. Module boundary
- Owned schema: users
- Depends on (Contracts): 001, 003
- Events published: `user.created`, `user.updated`, `user.disabled`, `user.suspended`, `user.deleted`, `user.password_changed`, `user.locked`
- Public contract surface: see `contracts/contracts.md`.

## 4. Data model and migrations
See `data-model.md`. Forward-only expand/contract migrations in the module's own history table.

## 5. Key design decisions
State machines: `docs/architecture/state-machines.md`. ADRs that bind this module: 004, 018
- **User store (ADR-004):** custom user domain; `IPasswordHasher` with Argon2id tuned for about 100 ms (floor `m=19 MiB, t=2, p=1`); imported PBKDF2/bcrypt/Argon2 hashes verified then rehashed on login (`needs_rehash`). The cost is measured on the target hardware with the web host's `password-benchmark` command (`docs/operations/deployment.md`; built 2026-11-28, not yet run on reference hardware).
- **Lockout:** progressive, per account and IP: 5 failures per 15 min then a 15 min lock doubling to 24 h; counters in Valkey with `password_credentials.failed_attempts` as the authoritative fallback; uniform responses and timing (a dummy hash is computed for unknown users).
- **Breached passwords (FR-USR-003):** `NewPasswordPolicy` applies the basic rules and then searches `IBreachedPasswords`; every path that sets a password uses it. The list is the operator's sorted SHA-1 file, searched in place by bisection; fails closed (spec section 9).
- **Recovery (FR-USR-003):** tokens are random 256-bit, stored hashed, single use; a successful reset or password change invalidates all outstanding reset tokens and (configurably) all sessions and refresh families through events.
- **Registration and verification (FR-USR-002):** uniform responses whether or not the email exists; verification token 24 h; verified-email uniqueness enforced by a partial unique index.
- **Import/export (FR-USR-007):** async jobs on the Worker with per-row error reports; dry-run validates without writing; exports are authorised, audited, single-download.
- **Deletion (FR-USR-009):** 14 day grace; then anonymise PII, delete device and authenticator data through events, write the tombstone and publish `user.deleted`.

## 6. Security considerations
Abuse cases: AB-09, AB-10. Step-up and audit requirements follow the spec; secrets handling per Constitution IV.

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
Scenarios `AS-USR-nn` map to tests as follows: domain rules → unit; persistence, RLS and pipelines → integration (Testcontainers); endpoints → contract tests; organization-scoped endpoints → also `Isolation.Tests`; UI → Playwright/axe where applicable.

## 11. Complexity and exceptions
None recorded.
