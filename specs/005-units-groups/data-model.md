# Data model: Units and groups

Owned schema: **units**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`. Column-level definitions below are the **implementation baseline**; the EF Core configuration and the first migration are generated from them, and any change goes through an expand/contract migration.

Hierarchy depth is at most 5 *(proposed)* and acyclic. Group role and application links are stored here and read by 013 through `IGroupDirectory`; 013 owns role definitions and direct assignments. Grant-ceiling checks use the `IPermissionAuthorizer` seam (module 000), so this module does not depend on 013.

## Common columns and rules
- Organization-owned tables carry `organization_id uuid NOT NULL` and the RLS policy template of module 000 (`organization_isolation`, `USING` and `WITH CHECK` on `organization_id`, `FORCE ROW LEVEL SECURITY`). Tables marked *(platform scope)* are not RLS and are reachable only through `PlatformScope` (ADR-002, spike S3).
- Mutable tables carry `created_at timestamptz NOT NULL DEFAULT now()`, `updated_at timestamptz NOT NULL`, `row_version integer NOT NULL DEFAULT 1` (optimistic concurrency, exposed as ETag). Append-only tables omit `updated_at` and `row_version`.
- Primary keys are UUIDv7 `id uuid` unless stated. Uniqueness that is per organization includes `organization_id` (so constraint errors cannot reveal another organization's data). All names are snake_case; all timestamps are UTC `timestamptz`.
- Classification: **ID** identifier, **PII** personal data (erasure and retention per ADR-018), **SECRET** (encrypted or hashed, never logged or returned), **PUB** public, **OPS** operational metadata.
- No cross-schema foreign keys (Constitution VIII); ids from other modules are plain `uuid` columns validated through that module's Contracts.

## Tables

### `units.units`
Unit tree per organization.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `parent_id` | uuid | NULL | ID |
| `name` | text | NOT NULL | OPS |
| `status` | text | NOT NULL CHECK in (Active, Disabled) | OPS |
| `depth` | smallint | NOT NULL CHECK (depth <= 5) | OPS |
| `path` | text | NOT NULL (materialised path of ids, cycle check) | OPS |
| `policy_jsonb` | jsonb | NOT NULL DEFAULT '{}' (tighten-only) | OPS |

**Indexes and constraints:** unique `(organization_id, parent_id, lower(name))`; `(organization_id, path text_pattern_ops)`.

### `units.unit_members`
Membership.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `unit_id` | uuid | NOT NULL | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL | ID |
| `role` | text | NOT NULL DEFAULT 'member' | OPS |
| `added_at` | timestamptz | NOT NULL | OPS |

**Indexes and constraints:** PK `(unit_id, user_id)`; `(organization_id, user_id)`.

### `units.invitations`
Single-use invitations bound to an email.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `unit_id` | uuid | NOT NULL | ID |
| `email_hash` | bytea | NOT NULL | PII |
| `email_enc` | bytea | NOT NULL (until accepted or expired) | PII |
| `role` | text | NOT NULL | OPS |
| `token_hash` | bytea | NOT NULL UNIQUE | SECRET |
| `invited_by` | uuid | NOT NULL | ID |
| `expires_at` | timestamptz | NOT NULL | OPS |
| `accepted_at` | timestamptz | NULL | OPS |
| `accepted_by` | uuid | NULL | ID |

### `units.groups`
Groups (nested when enabled).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `unit_id` | uuid | NULL | ID |
| `parent_id` | uuid | NULL | ID |
| `name` | text | NOT NULL | OPS |

**Indexes and constraints:** unique `(organization_id, unit_id, parent_id, lower(name))`.

### `units.group_members`
Group membership.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `group_id` | uuid | NOT NULL | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL | ID |
| `added_at` | timestamptz | NOT NULL | OPS |

**Indexes and constraints:** PK `(group_id, user_id)`; `(organization_id, user_id)`.

### `units.group_role_links`
Roles granted to a group (role ids are owned by 013).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `group_id` | uuid | NOT NULL | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `role_id` | uuid | NOT NULL | ID |
| `assigned_by` | uuid | NOT NULL | ID |
| `assigned_at` | timestamptz | NOT NULL | OPS |

**Indexes and constraints:** PK `(group_id, role_id)`.

### `units.group_application_links`
Applications a group may access (application ids are owned by 008).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `group_id` | uuid | NOT NULL | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `application_id` | uuid | NOT NULL | ID |
| `assigned_at` | timestamptz | NOT NULL | OPS |

**Indexes and constraints:** PK `(group_id, application_id)`.

