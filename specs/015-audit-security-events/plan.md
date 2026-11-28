# Implementation Plan: Audit and security events

**Spec**: `specs/015-audit-security-events/spec.md` · **Status**: Accepted · **Last updated**: 2026-11-20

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
| VIII Module boundaries | Compliant (design) | Depends only on Contracts of: 001 (consumes events from all modules). |
| IX License gate | Compliant (design) | New packages recorded in the inventory before use. |
| X Simplicity | Compliant (design) | No setting or table without an FR. |
| XI Fail safe | Compliant (design) | Failure-mode table below is tested. |
| XII Observable | Compliant (design) | RED metrics and structured events listed in section 7. |

## 3. Module boundary
- Owned schema: audit
- Depends on (Contracts): 001 (consumes events from all modules)
- Events published: `audit.exported`, `security.event_raised`
- Public contract surface: see `contracts/contracts.md`.

## 4. Data model and migrations
See `data-model.md`. Forward-only expand/contract migrations in the module's own history table.

## 5. Key design decisions
State machines: `docs/architecture/state-machines.md`. ADRs that bind this module: 010
- **Append (FR-AUD-001/002):** writers insert the audit record into the transactional outbox, as before; a **deferred constraint trigger** on `core.outbox_messages` appends it to `audit.audit_events` as the transaction commits. It takes a row lock on `chain_heads(scope_key)`, computes `hash = SHA-256(prev_hash ‖ canonical fields)` (jsonb text, UTC time, `hash_version`), inserts and updates the head, so chains cannot fork. *(Changed 2026-11-26 from "the unit-of-work computes the hash": eight places write audit records, six on their own transactions, and the trigger cannot be left out by any of them. It also lets the application role hold `SELECT` only, stricter than the `INSERT, SELECT` of ADR-010. Deferred to commit so a command never holds the chain lock while it works or waits for another connection.)*
- **Client address (FR-AUD-001, owner decision 2026-11-26):** `ClientAddress` follows the request (also into work it starts); `AuditOutbox`, the only writer of audit records, hands it to the trigger as a transaction setting, never in the outbox. The chain holds a digest of the address with a per-record random value; both sit in `audit.event_addresses`, which only the retention role may delete. A per-record value replaced the keyed digest first proposed: there is no key to manage, and after erasure nobody can test candidate addresses. Behind a proxy, `Network:TrustedProxies` (CIDR) decides whose `X-Forwarded-For` counts; nothing is trusted by default.
- **Verification:** the verify endpoint recomputes a range and compares with the daily anchors exported off-host by the Worker. As built (2026-11-27): one SQL check (`audit.verify_span`). A time range becomes a span of sequence numbers that includes the record on each side, and is followed to the first anchor at or after it, because only a later anchor vouches for a record. An anchor matches only if the check reached its record without finding anything broken and the hash is the same. A listed anchor whose file is gone, or a file that does not hold the anchor its name says, is a contradiction; no folder is "nothing compared" (`anchorMatch` false), not a contradiction. The Worker tries every hour and writes each chain's anchor once a day.
- **Refused changes (AS-AUD-10, as built 2026-11-28):** the command pipeline hands a refusal for access to `IRefusalAuditor`, which stores it in a unit of work of its own, at most 10 a minute per caller and organization (shared counters), and never changes the refusal. Every audited command states what it attempted, naming only identifiers already checked.
- **Search (part of FR-AUD-003, as built 2026-11-28):** Dapper reader, keyset pages on time and sequence number, an explicit organization condition beside RLS. Export is not built.
- **Redaction (FR-AUD-006):** one central redactor with a canary corpus; audit `data_jsonb` is built from an allow-list of field names.
- **Client address retention (FR-AUD-001, decided 2026-11-27):** the Worker deletes addresses older than `Audit:ClientAddresses:RetentionDays` (90; 30 to 365) at start and hourly, in batches of 5,000, over a second data source that signs in as `synvro_retention` (`Database:RetentionConnectionString`, required). The web host's role was not given the right: it still cannot delete an address. Separate from the retention classes of FR-AUD-004 below.
- **Retention (FR-AUD-004):** the retention role drops expired partitions; legal hold blocks drops and erasure; privacy erasure pseudonymises actor references (ADR-018).
- **Scheduled check (FR-AUD-002, owner decision 2026-11-27):** the endpoint and the Worker use one `ChainVerifier`. The Worker takes the chains from heads, anchor rows, records and anchor file names, so a chain wiped from the database is still checked; each chain is read as `synvro_platform` in its own transaction, which is rolled back. Metrics are gauges without labels (`synvro_audit_*`); a chain stays counted as failed until a check of it passes, and a run with an unchecked chain is not a success. Alert rules: `deploy/prometheus/audit-alerts.yml`. The Worker is a web application only to serve `/metrics` on port 9464.
- **Security events (FR-AUD-005):** typed catalogue with severity; critical events also raise alerts.

## 6. Security considerations
Abuse cases: AB-15, AB-19. Step-up and audit requirements follow the spec; secrets handling per Constitution IV.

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
Scenarios `AS-AUD-nn` map to tests as follows: domain rules → unit; persistence, RLS and pipelines → integration (Testcontainers); endpoints → contract tests; organization-scoped endpoints → also `Isolation.Tests`; UI → Playwright/axe where applicable.

## 11. Complexity and exceptions
None recorded.
