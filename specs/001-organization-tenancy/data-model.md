# Data model: Organization and tenancy

Owned schema: **organizations**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`. Column-level definitions below are the **implementation baseline**; the EF Core configuration and the first migration are generated from them, and any change goes through an expand/contract migration.

`organizations` is the tenant root. Host resolution (FR-RLM-004) runs before any organization context exists, so resolution reads of `organizations` and `organization_domains` use `PlatformScope` with a read-only allow-listed policy for `synvro_platform`; every other table in the system is organization-scoped.

## Common columns and rules
- Organization-owned tables carry `organization_id uuid NOT NULL` and the RLS policy template of module 000 (`organization_isolation`, `USING` and `WITH CHECK` on `organization_id`, `FORCE ROW LEVEL SECURITY`). Tables marked *(platform scope)* are not RLS and are reachable only through `PlatformScope` (ADR-002, spike S3).
- Mutable tables carry `created_at timestamptz NOT NULL DEFAULT now()`, `updated_at timestamptz NOT NULL`, `row_version integer NOT NULL DEFAULT 1` (optimistic concurrency, exposed as ETag). Append-only tables omit `updated_at` and `row_version`.
- Primary keys are UUIDv7 `id uuid` unless stated. Uniqueness that is per organization includes `organization_id` (so constraint errors cannot reveal another organization's data). All names are snake_case; all timestamps are UTC `timestamptz`.
- Classification: **ID** identifier, **PII** personal data (erasure and retention per ADR-018), **SECRET** (encrypted or hashed, never logged or returned), **PUB** public, **OPS** operational metadata.
- No cross-schema foreign keys (Constitution VIII); ids from other modules are plain `uuid` columns validated through that module's Contracts.

## Tables

### `organizations.organizations`
Tenant root.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK (this is the `organization_id` used everywhere) | ID |
| `slug` | text | NOT NULL, UNIQUE (case-insensitive), CHECK `^[a-z][a-z0-9-]{2,30}[a-z0-9]$`, not reserved or tombstoned | ID |
| `name` | text | NOT NULL, 1-120 chars | OPS |
| `status` | text | NOT NULL CHECK in (Provisioning, Active, Suspended, Archived, PendingDeletion, Deleted) | OPS |
| `primary_hostname` | text | NOT NULL, UNIQUE, lower-case IDNA, validated LDH | ID |
| `issuer` | text | NOT NULL, UNIQUE, `https://<primary_hostname>/` | ID |
| `settings_jsonb` | jsonb | NOT NULL; schema-versioned; validated against platform ceilings | OPS |
| `settings_version` | integer | NOT NULL DEFAULT 1 | OPS |
| `status_reason` | text | NULL | OPS |
| `pending_deletion_at` | timestamptz | NULL (start of grace) | OPS |
| `delete_after` | timestamptz | NULL (grace end, default +30 d *(proposed)*) | OPS |
| `created_by` | uuid | NULL (platform admin id) | ID |

**Indexes and constraints:** unique `(slug)`, `(primary_hostname)`, `(issuer)`; `(status)`.

Platform scope: not RLS. `organization.status` is cached (Valkey plus in-memory) and invalidated by pub/sub on change (FR-RLM-004).

### `organizations.organization_domains`
Every hostname that resolves to an organization.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `hostname` | text | NOT NULL, UNIQUE across all organizations, lower-case IDNA | ID |
| `kind` | text | NOT NULL CHECK in (primary, alias, custom) | OPS |
| `verified_at` | timestamptz | NULL (custom domains: CNAME verified) | OPS |
| `verification_token_hash` | bytea | NULL | SECRET |

**Indexes and constraints:** unique `(hostname)`; `(organization_id)`.

Platform scope for resolution; admin changes go through organization-scoped commands.

### `organizations.reserved_slugs`
Slugs that cannot be used.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `slug` | text | PK | ID |
| `reason` | text | NOT NULL | OPS |
| `reserved_until` | timestamptz | NULL (NULL = permanent) | OPS |

Platform scope. Seeded: `auth`, `admin`, `api`, `www`, `platform`, `console`, `account`, `static`, `assets`, `connect`, `health`, `metrics`.

### `organizations.organization_tombstones`
Left behind after hard delete (A-11).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `organization_id` | uuid | PK | ID |
| `slug` | text | NOT NULL | ID |
| `hostnames` | text[] | NOT NULL | ID |
| `deleted_at` | timestamptz | NOT NULL | OPS |
| `slug_reserved_until` | timestamptz | NOT NULL (default +365 d *(proposed)*) | OPS |

Platform scope; append-only; no personal data.

### `organizations.owner_invitations`
The owner invitation of a normal organization (FR-RLM-001), one row per organization. Organization-scoped (RLS). The application role may read it and record the acceptance only.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `organization_id` | uuid | PK | ID |
| `email` | text | NULL exactly when accepted | PII |
| `request_id` | uuid | NOT NULL; new on every resend or replacement; a link works only for the current one | ID |
| `accepted_user_id` | uuid | NULL until accepted | ID |
| `accepted_at` | timestamptz | NULL until accepted | OPS |
| `created_at`, `updated_at` | timestamptz | NOT NULL | OPS |

Removed with the organization (compensation and hard delete).

### `organizations.owner_recoveries` (FR-RLM-009)
Organization-scoped (RLS). Only the platform role has privileges (the application role has none; the transaction that accepts a recovery enters that role for its part); it cannot update what was requested (organization, requester, reason, ticket, time). Every repository statement names the organization, because that role sees all of them. At most one open row per organization (partial unique index over the three open states). Checks mirror the state and approval rules; that one approver is a platform owner is checked by the domain only. Removed with the organization.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `status` | text | NOT NULL; the states of `state-machines.md` | OPS |
| `email` | text | NULL exactly when the state is final | PII |
| `reason`, `ticket_reference` | text | NOT NULL | OPS |
| `requested_by` | uuid | NOT NULL | ID |
| `requested_owners` | uuid[] | NOT NULL; the owners at the time of the request, who are told again at sending; never updated | ID |
| `first_approver`, `second_approver` | uuid | NULL until given; both differ from `requested_by` and from each other (CHECK) | ID |
| `first_approver_is_owner` | boolean | NULL until the first approval | OPS |
| `requested_at` | timestamptz | NOT NULL | OPS |
| `approved_at`, `invitation_expires_at`, `closed_at` | timestamptz | NULL until reached | OPS |
| `row_version` | integer | NOT NULL | OPS |

### `organizations.provisioning_runs`
Saga state for organization provisioning (FR-RLM-002), idempotent and resumable.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `step` | text | NOT NULL CHECK in (hostname, issuer, keys, rbac-defaults, console-client, notifications-defaults, activate) | OPS |
| `state` | text | NOT NULL CHECK in (Pending, Done, Failed, Compensated) | OPS |
| `attempts` | integer | NOT NULL DEFAULT 0 | OPS |
| `last_error` | text | NULL | OPS |
| `started_at` | timestamptz | NOT NULL | OPS |
| `completed_at` | timestamptz | NULL | OPS |

**Indexes and constraints:** unique `(organization_id, step)`.

Steps `keys` and `rbac-defaults` complete when 006 and 013 publish `organization.provisioning_step_completed` (ADR/boundaries); `console-client` registers the first-party Account Portal client through 008 events (spike S4 follow-up).

