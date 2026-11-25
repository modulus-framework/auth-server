# Data model: Reporting and dashboards

Owned schema: **reporting**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`. Column-level definitions below are the **implementation baseline**; the EF Core configuration and the first migration are generated from them, and any change goes through an expand/contract migration.

020 does not read the `audit` schema. Counters are computed by the Worker from integration events and 015 Contracts. Report jobs are owned by 016 (`api.report_jobs`); this module supplies report generators.

## Common columns and rules
- Organization-owned tables carry `organization_id uuid NOT NULL` and the RLS policy template of module 000 (`organization_isolation`, `USING` and `WITH CHECK` on `organization_id`, `FORCE ROW LEVEL SECURITY`). Tables marked *(platform scope)* are not RLS and are reachable only through `PlatformScope` (ADR-002, spike S3).
- Mutable tables carry `created_at timestamptz NOT NULL DEFAULT now()`, `updated_at timestamptz NOT NULL`, `row_version integer NOT NULL DEFAULT 1` (optimistic concurrency, exposed as ETag). Append-only tables omit `updated_at` and `row_version`.
- Primary keys are UUIDv7 `id uuid` unless stated. Uniqueness that is per organization includes `organization_id` (so constraint errors cannot reveal another organization's data). All names are snake_case; all timestamps are UTC `timestamptz`.
- Classification: **ID** identifier, **PII** personal data (erasure and retention per ADR-018), **SECRET** (encrypted or hashed, never logged or returned), **PUB** public, **OPS** operational metadata.
- No cross-schema foreign keys (Constitution VIII); ids from other modules are plain `uuid` columns validated through that module's Contracts.

## Tables

### `reporting.counters_hourly`
Hourly aggregates. Aggregates only; no personal data.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `organization_id` | uuid | NULL for platform totals | ID |
| `bucket_start` | timestamptz | NOT NULL (hour) | OPS |
| `metric` | text | NOT NULL (users_total, users_active, logins_success, logins_failed, mfa_enrolled, tokens_issued, tokens_revoked, registrations) | OPS |
| `dimension` | text | NOT NULL DEFAULT '' (e.g. application id or outcome) | OPS |
| `value` | bigint | NOT NULL | OPS |

**Indexes and constraints:** PK `(organization_id, bucket_start, metric, dimension)`.

Organization rows follow RLS; platform rows (NULL `organization_id`) are `PlatformScope`.

### `reporting.rollup_watermarks`
Progress of each rollup consumer (idempotent).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `consumer` | text | PK | OPS |
| `last_event_at` | timestamptz | NOT NULL | OPS |
| `updated_at` | timestamptz | NOT NULL | OPS |

