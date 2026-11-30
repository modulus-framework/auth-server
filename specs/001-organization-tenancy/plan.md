# Implementation Plan: Organization and tenancy

**Spec**: `specs/001-organization-tenancy/spec.md` · **Status**: Accepted (spike S3 passed 2026-11-21) · **Last updated**: 2026-11-20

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
| VIII Module boundaries | Compliant (design) | Depends only on Contracts of: none (provisioning completes via 001's own `organization.provisioning_step_completed` event; no reference to 006 or 013). |
| IX License gate | Compliant (design) | New packages recorded in the inventory before use. |
| X Simplicity | Compliant (design) | No setting or table without an FR. |
| XI Fail safe | Compliant (design) | Failure-mode table below is tested. |
| XII Observable | Compliant (design) | RED metrics and structured events listed in section 7. |

## 3. Module boundary
- Owned schema: organizations
- Depends on (Contracts): none (provisioning completes via 001's own `organization.provisioning_step_completed` event; no reference to 006 or 013)
- Events published: `organization.created`, `organization.provisioning_requested`, `organization.status_changed`, `organization.settings_changed`, `organization.deleted (tombstone)`
- Public contract surface: see `contracts/contracts.md`.

## 4. Data model and migrations
See `data-model.md`. Forward-only expand/contract migrations in the module's own history table.

## 5. Key design decisions
State machines: `docs/architecture/state-machines.md`. ADRs that bind this module: 002, 011, 016
- **Resolution (FR-RLM-004):** middleware first in the pipeline: normalise host → in-memory cache → Valkey → PostgreSQL (`PlatformScope`, read-only policy) → `IOrganizationContext`. Unknown host 421; non-`Active` organization 403 page; negative results cached for 30 s. Status changes publish an invalidation on Valkey pub/sub.
- **Provisioning saga (FR-RLM-002):** `provisioning_runs` rows per step; steps are idempotent and resumable; `keys` and `rbac-defaults` complete on `organization.provisioning_step_completed`; failure leaves `Provisioning` and the compensations run in reverse order. Activation requires all steps `Done`.
- **Lifecycle (FR-RLM-003):** transitions follow `state-machines.md` exactly, each with a reason, step-up and audit event; `PendingDeletion` schedules the hard-delete job, keys destroyed last, tombstone written.
- **Settings (FR-RLM-005):** one JSON document with a schema version; every write validated against platform ceilings and stored with an incremented `settings_version` (ETag); change events carry field names, never secret values.
- **Export/import (FR-RLM-006):** versioned document without secrets or users; dry-run computes a diff in memory and never writes.
- **Isolation harness:** the reusable two-organization fixture and route registry built here is used by every later module (M1 exit).

- **Owner recovery (FR-RLM-009):** its own aggregate and table, apart from the creation-time owner invitation; the domain holds every time and approver rule and takes the clock as a parameter. The Worker expires and ends recoveries and sends the invitation when due; sending and accepting follow the Q9 decision (spec section 9). The invitation link belongs to module 004 (its own mark on the token); acceptance asks module 001, in the same transaction, whether the recovery may still be accepted. Task order: `tasks.md`, R001 to R008.

- **Erasure (FR-RLM-010 to FR-RLM-012):**
  - *Records:* module 001 stores the legal hold, and the erasure with one row per completed step. No new organization state; the organization row stays `PendingDeletion` until completion. Restore checks the erasure record under the organization row's lock, so that a restore and a start cannot both succeed; setting a hold takes the same lock.
  - *Identity:* a new role `synvro_eraser`. The migration creates it **without login**; the operator gives it a login and a password only when switching erasure on, so no password is ever created for it by default. Its row-level policies require the transaction's `app.organization_id` **and** a started erasure for that organization, so even a faulty statement cannot delete a living organization's rows. It has no privilege on the audit chain. The Worker connects with `Database:EraserConnectionString`; erasure is on only with `Organizations:Erasure:Enabled=true`.
  - *Steps:* each module offers its erasure step through a contract in BuildingBlocks.Application (as with statistics); a step names the tables it empties, and one test compares the names with the database catalogue (AS-RLM-33). Steps delete in batches and are repeatable. One runner does the deleting from each step's list of tables; every batch adds its count to the step's row in the same transaction.
  - *No new data (AS-RLM-36):* restrictive policies refuse inserts for an organization under erasure (audit records and `organization.deleted` excepted); the jobs skip it, and the dispatcher marks every pending message of it `Dispatched` without delivering it, so that a late event is dropped and not retried into the dead-letter queue. The latter also settles the messages nobody subscribes to, which would otherwise stay `Pending` for good.
  - *OpenBao (Q3-B):* after the data steps the erasure waits. An operator command of the Worker image, run with the operator's own OpenBao token, destroys the KV secrets and then the Transit keys named by `keys.key_versions`, **verifies each is gone**, and records the step. The Worker needs no OpenBao right: it trusts that record. (The proposal left this to the plan.) The Worker then erases the key records, runs the final check and completes. As built: the command destroys every Transit key under the organization's id prefix, also those without a record; it refuses an OpenBao that holds none of the recorded keys unless the operator confirms, because a wrong one would look the same; and the database lets the eraser delete key records only once the keys are recorded as destroyed.
  - *Evidence (FR-RLM-010 (8)):* a database trigger writes the platform audit record of a step in the transaction that completes it, with the step's name and count. The eraser gets no right on the outbox or the audit store. The final check takes its tables from the catalogue and counts one it cannot see into against completion.
  - *Job (as built):* because a start cannot be undone, the Worker starts nothing unless its eraser connection works and signs in as `synvro_eraser` itself. It runs with the switch off too, only to report overdue and stalled erasures, so that switching erasure off hides none left half done.
  - *Completion:* the present purge command is replaced: tombstone, slug reservation, removal of module 001's rows and `organization.deleted` happen only here.

- **What the hosts' database login cannot force (FR-RLM-013):** triggers on `organizations.organizations` hold for `synvro_app` and `synvro_platform`; the migrator is not bound by them. Only `synvro_eraser` starts an erasure, through the `SECURITY DEFINER` function `organizations.start_erasure`, which replaces the Worker's start command and writes the start's audit record. The database stamps a deletion's times (30 days at least) and a hold's release (7 days before a start), refuses to delete a record before the start, and writes its own platform audit record of each deletion and release. The Worker reports releases of the last 7 days as a metric with an alert. Direct deletion of tenant data by that login is not covered (G-39).

## 6. Security considerations
Abuse cases: AB-01, AB-02, AB-03, AB-19. Step-up and audit requirements follow the spec; secrets handling per Constitution IV.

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
Scenarios `AS-RLM-nn` map to tests as follows: domain rules → unit; persistence, RLS and pipelines → integration (Testcontainers); endpoints → contract tests; organization-scoped endpoints → also `Isolation.Tests`; UI → Playwright/axe where applicable.

## 11. Complexity and exceptions
None recorded.
