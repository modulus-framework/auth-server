# Data model: Platform bootstrap and administrators

Owned schema: **platform (settings, administrators, feature flags, break-glass)**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`. Column-level definitions below are the **implementation baseline**; the EF Core configuration and the first migration are generated from them, and any change goes through an expand/contract migration.

All tables here are platform-scoped (not RLS). Platform administrators are users of the Platform Organization; this module stores only their platform role.

## Common columns and rules
- Organization-owned tables carry `organization_id uuid NOT NULL` and the RLS policy template of module 000 (`organization_isolation`, `USING` and `WITH CHECK` on `organization_id`, `FORCE ROW LEVEL SECURITY`). Tables marked *(platform scope)* are not RLS and are reachable only through `PlatformScope` (ADR-002, spike S3).
- Mutable tables carry `created_at timestamptz NOT NULL DEFAULT now()`, `updated_at timestamptz NOT NULL`, `row_version integer NOT NULL DEFAULT 1` (optimistic concurrency, exposed as ETag). Append-only tables omit `updated_at` and `row_version`.
- Primary keys are UUIDv7 `id uuid` unless stated. Uniqueness that is per organization includes `organization_id` (so constraint errors cannot reveal another organization's data). All names are snake_case; all timestamps are UTC `timestamptz`.
- Classification: **ID** identifier, **PII** personal data (erasure and retention per ADR-018), **SECRET** (encrypted or hashed, never logged or returned), **PUB** public, **OPS** operational metadata.
- No cross-schema foreign keys (Constitution VIII); ids from other modules are plain `uuid` columns validated through that module's Contracts.

## Tables

### `platform.setup_state`
Singleton row controlling first-run setup (FR-PLT-001).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | smallint | PK, CHECK (id = 1) | OPS |
| `setup_completed_at` | timestamptz | NULL; once set, setup mode is permanently disabled | OPS |
| `token_hash` | bytea | NULL; hash of the one-time token | SECRET |
| `token_expires_at` | timestamptz | NULL (30 min) | OPS |

### `platform.platform_settings`
Global settings and ceilings (singleton document).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | smallint | PK, CHECK (id = 1) | OPS |
| `document_jsonb` | jsonb | NOT NULL (ceilings, security policy, console base URL) | OPS |
| `version` | integer | NOT NULL DEFAULT 1 | OPS |
| `updated_by` | uuid | NULL | ID |
| `updated_at` | timestamptz | NOT NULL | OPS |

### `platform.platform_admins`
Platform administrator roles.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `user_ref` | uuid | NOT NULL UNIQUE (user id in the Platform Organization) | ID |
| `role` | text | NOT NULL CHECK in (platform-owner, platform-admin, platform-security, platform-auditor) | OPS |
| `status` | text | NOT NULL CHECK in (Invited, Active, Disabled) | OPS |
| `invited_by` | uuid | NULL | ID |
| `invitation_email` | text | NULL; kept only while `Invited` (CHECK) | PII |
| `invitation_request_id` | uuid | NULL; the one invitation link that works; new each time it is sent | ID |

**Indexes and constraints:** partial unique rule enforced in code: at least one Active `platform-owner` at all times (409 `owner.last_owner`).

### `platform.feature_flags`
Feature flags (served to all instances within the cache TTL).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `key` | text | PK | OPS |
| `enabled` | boolean | NOT NULL DEFAULT false | OPS |
| `description` | text | NULL | OPS |
| `updated_by` | uuid | NULL | ID |
| `updated_at` | timestamptz | NOT NULL | OPS |

### `platform.maintenance_state`
Singleton maintenance mode.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | smallint | PK, CHECK (id = 1) | OPS |
| `enabled` | boolean | NOT NULL DEFAULT false | OPS |
| `mode` | text | NOT NULL CHECK in (soft, hard) | OPS |
| `banner` | text | NULL | OPS |
| `updated_at` | timestamptz | NOT NULL | OPS |

### `platform.break_glass_requests`
Time-boxed access to one organization's user data (FR-PLT-007).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL (target organization; data accessed in PlatformScope) | ID |
| `requested_by` | uuid | NOT NULL | ID |
| `reason` | text | NOT NULL | OPS |
| `ticket` | text | NOT NULL | OPS |
| `duration_minutes` | integer | NOT NULL CHECK (1..240) (default 240 *(proposed)*) | OPS |
| `status` | text | NOT NULL CHECK in (Requested, Approved, Granted, Rejected, Revoked, Expired) | OPS |
| `requested_at` | timestamptz | NOT NULL | OPS |
| `granted_at` | timestamptz | NULL | OPS |
| `expires_at` | timestamptz | NULL | OPS |
| `revoked_at` | timestamptz | NULL | OPS |
| `revoked_by` | uuid | NULL | ID |

### `platform.break_glass_approvals`
One row per approver decision.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `request_id` | uuid | NOT NULL | ID |
| `approver_id` | uuid | NOT NULL, must differ from the requester | ID |
| `approver_role` | text | NOT NULL | OPS |
| `decision` | text | NOT NULL CHECK in (approve, reject) | OPS |
| `decided_at` | timestamptz | NOT NULL | OPS |
| `comment` | text | NULL | OPS |

**Indexes and constraints:** PK `(request_id, approver_id)`.

Grant rule: at least two distinct approving approvers, neither the requester, at least one `platform-owner` (AS-PLT-12).

