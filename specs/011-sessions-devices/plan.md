# Implementation Plan: Sessions and devices

**Spec**: `specs/011-sessions-devices/spec.md` · **Status**: Accepted · **Last updated**: 2026-11-20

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
| VIII Module boundaries | Compliant (design) | Depends only on Contracts of: 004. |
| IX License gate | Compliant (design) | New packages recorded in the inventory before use. |
| X Simplicity | Compliant (design) | No setting or table without an FR. |
| XI Fail safe | Compliant (design) | Failure-mode table below is tested. |
| XII Observable | Compliant (design) | RED metrics and structured events listed in section 7. |

## 3. Module boundary
- Owned schema: sessions
- Depends on (Contracts): 004
- Events published: `session.created`, `session.revoked`, `session.expired`, `session.unusual_detected`
- Public contract surface: see `contracts/contracts.md`.

## 4. Data model and migrations
See `data-model.md`. Forward-only expand/contract migrations in the module's own history table.

## 5. Key design decisions
State machines: `docs/architecture/state-machines.md`. ADRs that bind this module: 001, 011, 012, 019 (device-bound access), 005 and 009 (revocation and Valkey outage)
- **Session store:** PostgreSQL authoritative, Valkey cache; reads use Valkey first and PostgreSQL when it is unavailable; idle expiry is evaluated against `last_seen_at` with a write throttle (update at most once a minute).
- **Device gate (ADR-019):** `IDeviceGate.Evaluate` resolves the effective policy (strictest of organization, unit, group, application, user), checks the signature against the registered public key over a single-use challenge, and fails closed; results are cached for at most 30 s and invalidated on device or policy change.
- **Binding:** `device_id` stored on sessions and token families; suspend/revoke revokes both and publishes `session.revoked`.
- **Enrollment:** only after full authentication; approval by `device.approve` holders, an Approved device with proof, or a single-use hashed code; a device never approves itself; `max_devices_per_user` enforced under a row lock.
- **Safety:** self-lockout guard on `enforce`; `monitor` records `device.access_denied` with `enforced=false`; emergency downgrade by organization owner or security admin.
- **Unusual sessions (FR-SES-004):** new `(device fingerprint hash, IP network, UA)` triple raises a flag and a notification; GeoIP only from an operator-supplied file.

## 6. Security considerations
Abuse cases: AB-06, AB-18, AB-23, AB-24. Step-up and audit requirements follow the spec; secrets handling per Constitution IV.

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
Scenarios `AS-SES-nn` map to tests as follows: domain rules → unit; persistence, RLS and pipelines → integration (Testcontainers); endpoints → contract tests; organization-scoped endpoints → also `Isolation.Tests`; UI → Playwright/axe where applicable.

## 11. Complexity and exceptions
None recorded.
