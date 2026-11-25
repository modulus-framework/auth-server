# Data model: Authorization (RBAC and basic ABAC)

Owned schema: **authz**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`. Column-level definitions below are the **implementation baseline**; the EF Core configuration and the first migration are generated from them, and any change goes through an expand/contract migration.

Built-in roles and the permission catalogue are code-defined (`contracts/permission-catalogue.md`); only custom roles, application permissions, assignments and policies live in tables. Group membership and group-role links are read from 005 through `IGroupDirectory`.

## Common columns and rules
- Organization-owned tables carry `organization_id uuid NOT NULL` and the RLS policy template of module 000 (`organization_isolation`, `USING` and `WITH CHECK` on `organization_id`, `FORCE ROW LEVEL SECURITY`). Tables marked *(platform scope)* are not RLS and are reachable only through `PlatformScope` (ADR-002, spike S3).
- Mutable tables carry `created_at timestamptz NOT NULL DEFAULT now()`, `updated_at timestamptz NOT NULL`, `row_version integer NOT NULL DEFAULT 1` (optimistic concurrency, exposed as ETag). Append-only tables omit `updated_at` and `row_version`.
- Primary keys are UUIDv7 `id uuid` unless stated. Uniqueness that is per organization includes `organization_id` (so constraint errors cannot reveal another organization's data). All names are snake_case; all timestamps are UTC `timestamptz`.
- Classification: **ID** identifier, **PII** personal data (erasure and retention per ADR-018), **SECRET** (encrypted or hashed, never logged or returned), **PUB** public, **OPS** operational metadata.
- No cross-schema foreign keys (Constitution VIII); ids from other modules are plain `uuid` columns validated through that module's Contracts.

## Tables

### `authz.roles`
Roles (built-in rows are seeded per organization and immutable).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `name` | text | NOT NULL | OPS |
| `scope_type` | text | NOT NULL CHECK in (organization, unit, application) | OPS |
| `scope_id` | uuid | NULL | ID |
| `parent_role_id` | uuid | NULL (acyclic, depth <= 5) | ID |
| `built_in` | boolean | NOT NULL DEFAULT false | OPS |

**Indexes and constraints:** unique `(organization_id, scope_type, scope_id, lower(name))`.

### `authz.permissions`
Application permissions (control-plane permissions are the code catalogue).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `application_id` | uuid | NULL | ID |
| `key` | text | NOT NULL (`<resource>.<action>`) | OPS |
| `description` | text | NULL | OPS |

**Indexes and constraints:** unique `(organization_id, application_id, key)`.

### `authz.role_permissions`
Permissions of a role.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `role_id` | uuid | NOT NULL | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `permission_key` | text | NOT NULL | OPS |

**Indexes and constraints:** PK `(role_id, permission_key)`.

### `authz.role_assignments`
Assignments to users or groups.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `subject_type` | text | NOT NULL CHECK in (user, group) | OPS |
| `subject_id` | uuid | NOT NULL | ID |
| `role_id` | uuid | NOT NULL | ID |
| `scope_type` | text | NOT NULL | OPS |
| `scope_id` | uuid | NULL | ID |
| `assigned_by` | uuid | NOT NULL | ID |
| `assigned_at` | timestamptz | NOT NULL | OPS |

**Indexes and constraints:** unique `(organization_id, subject_type, subject_id, role_id, scope_type, scope_id)`; `(organization_id, subject_type, subject_id)`.

### `authz.policies`
ABAC policy identities.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `key` | text | NOT NULL | OPS |
| `description` | text | NULL | OPS |
| `active_version` | integer | NULL | OPS |

**Indexes and constraints:** unique `(organization_id, key)`.

### `authz.policy_versions`
Immutable versions (Draft, Tested, Published, Superseded).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `policy_id` | uuid | NOT NULL | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `version` | integer | NOT NULL | OPS |
| `state` | text | NOT NULL CHECK in (Draft, Tested, Published, Superseded) | OPS |
| `definition_jsonb` | jsonb | NOT NULL (validated; no cross-organization attribute references) | OPS |
| `hash` | text | NOT NULL | OPS |
| `created_by` | uuid | NOT NULL | ID |
| `created_at` | timestamptz | NOT NULL | OPS |

**Indexes and constraints:** PK `(policy_id, version)`; unique `(policy_id)` WHERE `state = 'Published'`.

Content is immutable once Tested; rollback publishes an earlier definition as a new version.

### `authz.decision_log`
Decisions (all denies, sampled allows). Monthly partitions.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `decision_id` | uuid | PK (with `at`) | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `at` | timestamptz | NOT NULL | OPS |
| `subject_ref` | text | NOT NULL | ID |
| `action` | text | NOT NULL | OPS |
| `resource_type` | text | NOT NULL | OPS |
| `resource_id_hash` | bytea | NULL | OPS |
| `decision` | text | NOT NULL CHECK in (allow, deny) | OPS |
| `reasons` | jsonb | NOT NULL | OPS |
| `policy_versions` | jsonb | NOT NULL | OPS |

**Indexes and constraints:** `(organization_id, at DESC)`.

Append-only; partitions dropped by the retention role.

