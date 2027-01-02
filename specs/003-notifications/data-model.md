# Data model: Notifications

Owned schema: **notify**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`. Column-level definitions below are the **implementation baseline**; the EF Core configuration and the first migration are generated from them, and any change goes through an expand/contract migration.

The outbox is owned by module 000 (`core.outbox_messages`); this module owns templates, deliveries and SMTP settings. Delivery history keeps metadata only: no verification or reset links after expiry (FR-NTF-004).

## Common columns and rules
- Organization-owned tables carry `organization_id uuid NOT NULL` and the RLS policy template of module 000 (`organization_isolation`, `USING` and `WITH CHECK` on `organization_id`, `FORCE ROW LEVEL SECURITY`). Tables marked *(platform scope)* are not RLS and are reachable only through `PlatformScope` (ADR-002, spike S3).
- Mutable tables carry `created_at timestamptz NOT NULL DEFAULT now()`, `updated_at timestamptz NOT NULL`, `row_version integer NOT NULL DEFAULT 1` (optimistic concurrency, exposed as ETag). Append-only tables omit `updated_at` and `row_version`.
- Primary keys are UUIDv7 `id uuid` unless stated. Uniqueness that is per organization includes `organization_id` (so constraint errors cannot reveal another organization's data). All names are snake_case; all timestamps are UTC `timestamptz`.
- Classification: **ID** identifier, **PII** personal data (erasure and retention per ADR-018), **SECRET** (encrypted or hashed, never logged or returned), **PUB** public, **OPS** operational metadata.
- No cross-schema foreign keys (Constitution VIII); ids from other modules are plain `uuid` columns validated through that module's Contracts.

## Tables

### `notify.email_settings`
Per-organization SMTP override (FR-NTF-001).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `organization_id` | uuid | PK | ID |
| `host` | text | NOT NULL | OPS |
| `port` | integer | NOT NULL CHECK (1..65535) | OPS |
| `security` | text | NOT NULL CHECK in (none, starttls, tls) | OPS |
| `username` | text | NULL | OPS |
| `password_ref` | text | NULL; OpenBao reference, never the secret | SECRET |
| `from_address` | text | NOT NULL | PII |
| `from_name` | text | NULL | OPS |
| `enabled` | boolean | NOT NULL DEFAULT true | OPS |

Organization-scoped. When absent, the platform SMTP configuration is used.

> **Implementation note (2026-11-23):** built-in system templates are code (`SystemTemplates`), so `notify.templates` and `template_versions` hold organization rows only (`organization_id NOT NULL`, standard RLS) and `template_versions` carries `organization_id` for RLS. Template content is unique per `(organization_id, key, locale)`.

### `notify.templates`
Current template per organization, key and locale. `organization_id` NULL rows are the built-in system templates (platform scope, read-only to organizations).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NULL | ID |
| `key` | text | NOT NULL (verification, reset, login-alert, mfa-change, suspension, security-alert, account-notice, enrollment, device-request; `organization-deletion` is built in only: platform-only, never stored by an organization, FR-RLM-012) | OPS |
| `locale` | text | NOT NULL (BCP 47) | OPS |
| `current_version` | integer | NOT NULL | OPS |
| `is_system` | boolean | NOT NULL DEFAULT false | OPS |

**Indexes and constraints:** unique `(organization_id, key, locale)` (NULLS NOT DISTINCT for system rows).

### `notify.template_versions`
Immutable template history (versioned, FR-NTF-003).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `template_id` | uuid | NOT NULL | ID |
| `version` | integer | NOT NULL | OPS |
| `subject` | text | NOT NULL | OPS |
| `body_html` | text | NOT NULL, validated against the sandbox allow-list at save | OPS |
| `body_text` | text | NULL | OPS |
| `created_by` | uuid | NULL | ID |
| `created_at` | timestamptz | NOT NULL | OPS |

**Indexes and constraints:** PK `(template_id, version)`.

Append-only.

### `notify.deliveries`
One row per outgoing message.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `template_key` | text | NOT NULL | OPS |
| `locale` | text | NOT NULL | OPS |
| `recipient_hash` | bytea | NOT NULL; salted hash for dedupe and history | PII |
| `payload_enc` | bytea | NULL; encrypted variables incl. links; purged on send or expiry | SECRET |
| `dedupe_key` | text | NOT NULL | OPS |
| `status` | text | NOT NULL CHECK in (Queued, Sent, Failed, DeadLettered) | OPS |
| `attempts` | integer | NOT NULL DEFAULT 0 (max 8) | OPS |
| `next_attempt_at` | timestamptz | NULL | OPS |
| `error` | text | NULL, no recipient or payload content | OPS |
| `created_at` | timestamptz | NOT NULL | OPS |
| `sent_at` | timestamptz | NULL | OPS |

**Indexes and constraints:** unique `(organization_id, template_key, recipient_hash, dedupe_key)` (idempotent, AS-NTF-03); `(organization_id, status, next_attempt_at)`.

Retention: metadata kept per the retention policy; `payload_enc` removed after Sent or at expiry. The recipient address is held only inside `payload_enc` until sent.

