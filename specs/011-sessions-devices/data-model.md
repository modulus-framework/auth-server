# Data model: Sessions and devices

Owned schema: **sessions**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`. Column-level definitions below are the **implementation baseline**; the EF Core configuration and the first migration are generated from them, and any change goes through an expand/contract migration.

Sessions and device-lock data (ADR-019). PostgreSQL is authoritative for session and device state; Valkey is a read cache (ADR-005, ADR-009 updates). Device public keys and labels are personal data for erasure.

## Common columns and rules
- Organization-owned tables carry `organization_id uuid NOT NULL` and the RLS policy template of module 000 (`organization_isolation`, `USING` and `WITH CHECK` on `organization_id`, `FORCE ROW LEVEL SECURITY`). Tables marked *(platform scope)* are not RLS and are reachable only through `PlatformScope` (ADR-002, spike S3).
- Mutable tables carry `created_at timestamptz NOT NULL DEFAULT now()`, `updated_at timestamptz NOT NULL`, `row_version integer NOT NULL DEFAULT 1` (optimistic concurrency, exposed as ETag). Append-only tables omit `updated_at` and `row_version`.
- Primary keys are UUIDv7 `id uuid` unless stated. Uniqueness that is per organization includes `organization_id` (so constraint errors cannot reveal another organization's data). All names are snake_case; all timestamps are UTC `timestamptz`.
- Classification: **ID** identifier, **PII** personal data (erasure and retention per ADR-018), **SECRET** (encrypted or hashed, never logged or returned), **PUB** public, **OPS** operational metadata.
- No cross-schema foreign keys (Constitution VIII); ids from other modules are plain `uuid` columns validated through that module's Contracts.

## Tables

### `sessions.sessions`
Server-side sessions.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL | ID |
| `device_id` | uuid | NULL | ID |
| `status` | text | NOT NULL CHECK in (Active, Idle-Expired, Expired, Revoked) | OPS |
| `auth_time` | timestamptz | NOT NULL | OPS |
| `auth_methods` | text[] | NOT NULL (RFC 8176 amr) | OPS |
| `acr` | text | NOT NULL | OPS |
| `created_at` | timestamptz | NOT NULL | OPS |
| `last_seen_at` | timestamptz | NOT NULL | OPS |
| `idle_expires_at` | timestamptz | NOT NULL | OPS |
| `abs_expires_at` | timestamptz | NOT NULL | OPS |
| `revoked_at` | timestamptz | NULL | OPS |
| `revoked_reason` | text | NULL | OPS |
| `ip` | inet | NOT NULL | PII |
| `ip_network` | cidr | NOT NULL | PII |
| `ua_hash` | bytea | NOT NULL | OPS |
| `ua_summary` | text | NULL | OPS |
| `unusual` | boolean | NOT NULL DEFAULT false | OPS |

**Indexes and constraints:** `(organization_id, user_id, status)`; `(organization_id, device_id)`; `(idle_expires_at)` and `(abs_expires_at)` for expiry sweeps.

### `sessions.session_clients`
Applications a session has issued tokens to (for back-channel logout and listing).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `session_id` | uuid | NOT NULL | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `application_id` | uuid | NOT NULL | ID |
| `first_issued_at` | timestamptz | NOT NULL | OPS |

**Indexes and constraints:** PK `(session_id, application_id)`.

### `sessions.session_policies`
Organization session policy (FR-SES-002).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `organization_id` | uuid | PK | ID |
| `idle_minutes` | integer | NOT NULL DEFAULT 30 | OPS |
| `absolute_minutes` | integer | NOT NULL DEFAULT 480 | OPS |
| `concurrent_limit` | integer | NULL | OPS |
| `strategy` | text | NOT NULL CHECK in (block, evict-oldest) | OPS |
| `remember_me` | boolean | NOT NULL DEFAULT false | OPS |

### `sessions.device_registrations`
Enrolled devices (state machine: Pending, Approved, Suspended, Revoked, Rejected, Expired).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL | ID |
| `state` | text | NOT NULL CHECK in (Pending, Approved, Suspended, Revoked, Rejected, Expired) | OPS |
| `proof_type` | text | NOT NULL CHECK in (webcrypto-p256, webauthn, native-key) | OPS |
| `public_key_jwk` | jsonb | NOT NULL | PII |
| `key_thumbprint` | text | NOT NULL | ID |
| `label` | text | NOT NULL | PII |
| `ua_summary` | text | NULL | OPS |
| `backup_eligible` | boolean | NULL (WebAuthn BE flag; device-bound means false) | OPS |
| `requested_at` | timestamptz | NOT NULL | OPS |
| `expires_at` | timestamptz | NULL (Pending, 72 h *(proposed)*) | OPS |
| `decided_by` | uuid | NULL | ID |
| `decided_at` | timestamptz | NULL | OPS |
| `last_proof_at` | timestamptz | NULL | OPS |
| `revoked_at` | timestamptz | NULL | OPS |
| `revoked_reason` | text | NULL | OPS |

**Indexes and constraints:** unique `(organization_id, key_thumbprint)`; `(organization_id, user_id, state)`.

### `sessions.device_policies`
Device-lock policy by scope (strictest applicable wins; never loosened below the organization).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `scope_type` | text | NOT NULL CHECK in (organization, unit, group, application, user) | OPS |
| `scope_id` | uuid | NULL (NULL for organization) | ID |
| `mode` | text | NOT NULL CHECK in (off, monitor, enforce) | OPS |
| `approval_mode` | text | NOT NULL CHECK in (admin, existing-device, enrollment-code) | OPS |
| `max_devices_per_user` | smallint | NOT NULL DEFAULT 3 | OPS |

**Indexes and constraints:** unique `(organization_id, scope_type, scope_id)`.

As built (migration `0008`): no `id` column (the unique key above identifies a row), plus `reason` text NULL, `row_version` integer (the ETag) and `updated_at`. Only the `organization` scope is written.

### `sessions.device_sign_ins`
A completed authentication waiting for its device step (5 minutes; deleted when the session is made).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL | ID |
| `secret_hash` | bytea | NOT NULL (of the cookie's secret) | SECRET |
| `nonce_hash` | bytea | NULL (the pending challenge; cleared when answered) | SECRET |
| `challenged_at` | timestamptz | NULL (a signature is accepted for 60 s) | OPS |
| `amr` | text[] | NOT NULL | OPS |
| `expires_at` | timestamptz | NOT NULL | OPS |

### `sessions.device_enrollment_codes`
Single-use enrollment codes (24 h).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL | ID |
| `code_hash` | bytea | NOT NULL UNIQUE | SECRET |
| `expires_at` | timestamptz | NOT NULL | OPS |
| `used_at` | timestamptz | NULL | OPS |
| `created_by` | uuid | NOT NULL | ID |

### `sessions.device_enrollment_codes`
An enrollment code an administrator issues to a person (FR-SES-009). Single use, 24 hours, shown once.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL | ID |
| `code_hash` | bytea | NOT NULL, 32 bytes | SECRET |
| `issued_by` | uuid | NOT NULL | ID |
| `issued_at` | timestamptz | NOT NULL | OPS |
| `expires_at` | timestamptz | NOT NULL | OPS |
| `used_at` | timestamptz | NULL | OPS |
| `device_id` | uuid | NULL | ID |

As built (migration `0009`): the code is ten characters from a 32-letter alphabet, compared without dashes and case; a code is used only by the person it was issued to, and an unused expired one is removed when the next is issued. Erased with the person and with the organization.

### `sessions.device_challenges`
Single-use challenges (60 s); PostgreSQL authoritative.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `nonce_hash` | bytea | NOT NULL | SECRET |
| `expires_at` | timestamptz | NOT NULL | OPS |
| `consumed_at` | timestamptz | NULL | OPS |

**Indexes and constraints:** `(expires_at)` for the purge job.

As built (migration `0007`): used for enrollment proofs only, bound to `user_id` with a `purpose`; a challenge is deleted when answered (no `consumed_at`), and a person's expired ones when they ask for a new one (no purge job). `sessions.sessions` has `device_id` (migration `0008`).

