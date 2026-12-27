# Data model: Management API and platform services

Owned schema: **api**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`. Column-level definitions below are the **implementation baseline**; the EF Core configuration and the first migration are generated from them, and any change goes through an expand/contract migration.

`api` holds webhooks, delivery history, idempotency keys and the generic report-job framework. Feature flags stay in 002 (`platform`). Modules contribute report contents through the `IReportGenerator` building-block contract (consent report in 012, device readiness in 011, statistics in 020), so 016 does not depend on them.

## Common columns and rules
- Organization-owned tables carry `organization_id uuid NOT NULL` and the RLS policy template of module 000 (`organization_isolation`, `USING` and `WITH CHECK` on `organization_id`, `FORCE ROW LEVEL SECURITY`). Tables marked *(platform scope)* are not RLS and are reachable only through `PlatformScope` (ADR-002, spike S3).
- Mutable tables carry `created_at timestamptz NOT NULL DEFAULT now()`, `updated_at timestamptz NOT NULL`, `row_version integer NOT NULL DEFAULT 1` (optimistic concurrency, exposed as ETag). Append-only tables omit `updated_at` and `row_version`.
- Primary keys are UUIDv7 `id uuid` unless stated. Uniqueness that is per organization includes `organization_id` (so constraint errors cannot reveal another organization's data). All names are snake_case; all timestamps are UTC `timestamptz`.
- Classification: **ID** identifier, **PII** personal data (erasure and retention per ADR-018), **SECRET** (encrypted or hashed, never logged or returned), **PUB** public, **OPS** operational metadata.
- No cross-schema foreign keys (Constitution VIII); ids from other modules are plain `uuid` columns validated through that module's Contracts.

## Tables

### `api.webhooks`
Per-organization outbound webhooks.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `url` | text | NOT NULL (https; destination validated by the SSRF-safe fetcher) | OPS |
| `subscribed_events` | text[] | NOT NULL | OPS |
| `secret_ref` | text | NOT NULL (OpenBao reference to the per-endpoint HMAC secret) | SECRET |
| `enabled` | boolean | NOT NULL DEFAULT true | OPS |

**Indexes and constraints:** `(organization_id, enabled)`.

### `api.webhook_deliveries`
Delivery attempts (payload not stored beyond the retry window).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `webhook_id` | uuid | NOT NULL | ID |
| `event_id` | uuid | NOT NULL | ID |
| `status` | text | NOT NULL CHECK in (Queued, Delivered, Failed, DeadLettered) | OPS |
| `attempts` | integer | NOT NULL DEFAULT 0 | OPS |
| `next_attempt_at` | timestamptz | NULL | OPS |
| `last_status_code` | integer | NULL | OPS |
| `last_error` | text | NULL | OPS |
| `created_at` | timestamptz | NOT NULL | OPS |

**Indexes and constraints:** `(organization_id, webhook_id, created_at DESC)`; `(status, next_attempt_at)`.

### `api.idempotency_keys`
24 h idempotency window (FR-API-003).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `organization_id` | uuid | NULL (platform routes) | ID |
| `key` | text | NOT NULL | OPS |
| `caller_id` | uuid | NOT NULL | ID |
| `request_hash` | bytea | NOT NULL | OPS |
| `response_status` | integer | NOT NULL | OPS |
| `response_ref` | text | NOT NULL (stored response body) | OPS |
| `created_at` | timestamptz | NOT NULL | OPS |
| `expires_at` | timestamptz | NOT NULL | OPS |

**Indexes and constraints:** PK `(organization_id, caller_id, key)`; `(expires_at)`.

### `api.report_jobs`
Generic asynchronous report jobs (FR-API-007, FR-RPT-002).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NULL (platform reports) | ID |
| `report_type` | text | NOT NULL (user-list, login-activity, mfa-adoption, consent, device-readiness, session, audit-summary, ...) | OPS |
| `format` | text | NOT NULL CHECK in (csv, json, pdf) | OPS |
| `filters_jsonb` | jsonb | NOT NULL DEFAULT '{}' | OPS |
| `status` | text | NOT NULL CHECK in (Queued, Running, Completed, Failed, Expired) | OPS |
| `requested_by` | uuid | NOT NULL | ID |
| `requested_at` | timestamptz | NOT NULL | OPS |
| `completed_at` | timestamptz | NULL | OPS |
| `content` | bytea | NULL; the file, removed at download or after 24 h (as module 015's exports; there is no object store) | PII |
| `downloaded_at` | timestamptz | NULL | OPS |

**Indexes and constraints:** `(organization_id, requested_at DESC)`.

