# Data model: Authentication flows and Auth Portal

Owned schema: **authn**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`. Column-level definitions below are the **implementation baseline**; the EF Core configuration and the first migration are generated from them, and any change goes through an expand/contract migration.

009 owns only login attempts, flow state and back-channel logout delivery. MFA tables belong to 010 (`mfa` schema); sessions to 011.

## Common columns and rules
- Organization-owned tables carry `organization_id uuid NOT NULL` and the RLS policy template of module 000 (`organization_isolation`, `USING` and `WITH CHECK` on `organization_id`, `FORCE ROW LEVEL SECURITY`). Tables marked *(platform scope)* are not RLS and are reachable only through `PlatformScope` (ADR-002, spike S3).
- Mutable tables carry `created_at timestamptz NOT NULL DEFAULT now()`, `updated_at timestamptz NOT NULL`, `row_version integer NOT NULL DEFAULT 1` (optimistic concurrency, exposed as ETag). Append-only tables omit `updated_at` and `row_version`.
- Primary keys are UUIDv7 `id uuid` unless stated. Uniqueness that is per organization includes `organization_id` (so constraint errors cannot reveal another organization's data). All names are snake_case; all timestamps are UTC `timestamptz`.
- Classification: **ID** identifier, **PII** personal data (erasure and retention per ADR-018), **SECRET** (encrypted or hashed, never logged or returned), **PUB** public, **OPS** operational metadata.
- No cross-schema foreign keys (Constitution VIII); ids from other modules are plain `uuid` columns validated through that module's Contracts.

## Tables

### `authn.login_attempts`
Append-only record of attempts (lockout, anomaly, history). Monthly partitions; retention per policy.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK (with `at` for partitioning) | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `subject_hash` | bytea | NOT NULL (salted hash of the identifier typed) | PII |
| `user_id` | uuid | NULL (set only on success or when known after primary auth) | ID |
| `ip` | inet | NOT NULL | PII |
| `ip_network` | cidr | NOT NULL (/24 or /64) | PII |
| `user_agent_hash` | bytea | NULL | OPS |
| `outcome` | text | NOT NULL CHECK in (success, wrong_credentials, locked, mfa_failed, device_denied, federation_failed, blocked) | OPS |
| `reason_code` | text | NULL | OPS |
| `correlation_id` | text | NOT NULL | OPS |
| `at` | timestamptz | NOT NULL | OPS |

**Indexes and constraints:** `(organization_id, subject_hash, at DESC)`; `(organization_id, user_id, at DESC)`.

Append-only; `outcome` values never leave the server (pages show a generic error).

### `authn.login_challenges`
Server-side state of an in-progress login (replaces hidden form state).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `kind` | text | NOT NULL CHECK in (login, step_up, device_enrollment, consent, reset) | OPS |
| `state` | text | NOT NULL CHECK in (Primary, Mfa, Device, Consent, Enrollment, Completed, Failed, Expired) | OPS |
| `user_id` | uuid | NULL (after primary authentication) | ID |
| `application_id` | uuid | NULL | ID |
| `authorization_request_enc` | bytea | NULL (the original authorize request, encrypted) | SECRET |
| `required_acr` | text | NULL | OPS |
| `achieved_amr` | text[] | NOT NULL DEFAULT {} | OPS |
| `ip_hash` | bytea | NOT NULL | OPS |
| `expires_at` | timestamptz | NOT NULL | OPS |
| `completed_at` | timestamptz | NULL | OPS |

**Indexes and constraints:** `(expires_at)` for the purge job.

### `authn.backchannel_logout_deliveries`
Outbound signed `logout_token` deliveries (FR-AUT-004).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `application_id` | uuid | NOT NULL | ID |
| `session_id` | uuid | NOT NULL | ID |
| `logout_token_jti` | text | NOT NULL | OPS |
| `status` | text | NOT NULL CHECK in (Queued, Delivered, Failed, DeadLettered) | OPS |
| `attempts` | integer | NOT NULL DEFAULT 0 | OPS |
| `next_attempt_at` | timestamptz | NULL | OPS |
| `last_error` | text | NULL | OPS |

Destination validated by the SSRF-safe fetcher; no token value stored.

