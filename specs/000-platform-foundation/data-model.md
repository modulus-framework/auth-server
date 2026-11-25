# Data model: Platform foundation

Owned schema: **core (and quartz)**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`. Column-level definitions below are the **implementation baseline**; the EF Core configuration and the first migration are generated from them, and any change goes through an expand/contract migration.

The foundation owns two shared schemas used by every module through building blocks: `core` (transactional outbox and idempotent-consumer bookkeeping, ADR-011) and `quartz` (the Quartz.NET clustered AdoJobStore tables, created by the library script). Putting the outbox here, and not in a business module, keeps "each module owns its schema" true while letting every module write its outbox row in its own transaction through the shared building block.

## Common columns and rules
- Organization-owned tables carry `organization_id uuid NOT NULL` and the RLS policy template of module 000 (`organization_isolation`, `USING` and `WITH CHECK` on `organization_id`, `FORCE ROW LEVEL SECURITY`). Tables marked *(platform scope)* are not RLS and are reachable only through `PlatformScope` (ADR-002, spike S3).
- Mutable tables carry `created_at timestamptz NOT NULL DEFAULT now()`, `updated_at timestamptz NOT NULL`, `row_version integer NOT NULL DEFAULT 1` (optimistic concurrency, exposed as ETag). Append-only tables omit `updated_at` and `row_version`.
- Primary keys are UUIDv7 `id uuid` unless stated. Uniqueness that is per organization includes `organization_id` (so constraint errors cannot reveal another organization's data). All names are snake_case; all timestamps are UTC `timestamptz`.
- Classification: **ID** identifier, **PII** personal data (erasure and retention per ADR-018), **SECRET** (encrypted or hashed, never logged or returned), **PUB** public, **OPS** operational metadata.
- No cross-schema foreign keys (Constitution VIII); ids from other modules are plain `uuid` columns validated through that module's Contracts.

## Tables

### `core.outbox_messages`
Transactional outbox (FR-FND-006 unit-of-work; ADR-011). Written in the same transaction as the change; dispatched by the Worker.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NULL for platform events; indexed | ID |
| `type` | text | NOT NULL, e.g. `user.created` | OPS |
| `payload` | jsonb | NOT NULL, envelope `{id,type,occurredAt,organizationId,correlationId,actor,data}`; no secrets or PII beyond ids | OPS |
| `correlation_id` | text | NOT NULL | OPS |
| `state` | text | NOT NULL CHECK in (Pending, Dispatched, DeadLettered) | OPS |
| `attempts` | integer | NOT NULL DEFAULT 0 | OPS |
| `available_at` | timestamptz | NOT NULL DEFAULT now() (backoff) | OPS |
| `dispatched_at` | timestamptz | NULL | OPS |
| `last_error` | text | NULL, truncated, no payload content | OPS |
| `created_at` | timestamptz | NOT NULL DEFAULT now() | OPS |

**Indexes and constraints:** `(state, available_at)` for the dispatcher poll; `(organization_id, created_at)`.

Organization-owned rows follow RLS by `organization_id` when not NULL; the dispatcher runs in `PlatformScope` and establishes `IOrganizationContext` per message (a message without `organization_id` is a platform event). Dead-lettered rows are kept for the DLQ runbook; retention job deletes Dispatched rows after 7 days *(proposed)*.

### `core.consumed_events`
Idempotent consumers: an event is applied at most once per consumer (at-least-once delivery).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `consumer` | text | NOT NULL (module + handler name) | OPS |
| `event_id` | uuid | NOT NULL | ID |
| `consumed_at` | timestamptz | NOT NULL DEFAULT now() | OPS |

**Indexes and constraints:** PK `(consumer, event_id)`.

Cleanup job removes rows older than the outbox retention plus a safety margin.

## Roles and grants
The four database roles (`synvro_migrator`, `synvro_app`, `synvro_retention`, `synvro_platform`) and their grants are defined by the S3 spike plan (`docs/architecture/spikes/S3-plan.md` §2) and created by the first migration run as the migrator. `synvro_app` is `NOSUPERUSER NOBYPASSRLS`, owns nothing, and has DML only (`INSERT, SELECT` on audit tables).

## RLS policy template
```sql
ALTER TABLE t ENABLE ROW LEVEL SECURITY;
ALTER TABLE t FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON t
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
```
The organization is set per transaction with `set_config('app.organization_id', @id, true)` (S3). Final policy text is confirmed by spike S3.

## Migrations
One migration history table per module in its own schema (`<schema>.__ef_migrations_history`). Migrations are forward-only expand/contract and run as `synvro_migrator` over a direct connection (never through a transaction pooler). Module 000 creates the schemas, roles, the `core` tables and the Quartz tables; every other module creates its own schema.
