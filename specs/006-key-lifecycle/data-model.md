# Data model: Key lifecycle

Owned schema: **keys**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`. Column-level definitions below are the **implementation baseline**; the EF Core configuration and the first migration are generated from them, and any change goes through an expand/contract migration.

Private key material lives only in OpenBao (`vault_ref`); PostgreSQL holds metadata and public keys. PostgreSQL is the authoritative source of key state (ADR-005 update): JWKS and validation never call OpenBao. Naming of OpenBao keys (one Transit key per `kid` versus Transit key versions) is decided by spike S2.

## Common columns and rules
- Organization-owned tables carry `organization_id uuid NOT NULL` and the RLS policy template of module 000 (`organization_isolation`, `USING` and `WITH CHECK` on `organization_id`, `FORCE ROW LEVEL SECURITY`). Tables marked *(platform scope)* are not RLS and are reachable only through `PlatformScope` (ADR-002, spike S3).
- Mutable tables carry `created_at timestamptz NOT NULL DEFAULT now()`, `updated_at timestamptz NOT NULL`, `row_version integer NOT NULL DEFAULT 1` (optimistic concurrency, exposed as ETag). Append-only tables omit `updated_at` and `row_version`.
- Primary keys are UUIDv7 `id uuid` unless stated. Uniqueness that is per organization includes `organization_id` (so constraint errors cannot reveal another organization's data). All names are snake_case; all timestamps are UTC `timestamptz`.
- Classification: **ID** identifier, **PII** personal data (erasure and retention per ADR-018), **SECRET** (encrypted or hashed, never logged or returned), **PUB** public, **OPS** operational metadata.
- No cross-schema foreign keys (Constitution VIII); ids from other modules are plain `uuid` columns validated through that module's Contracts.

## Tables

### `keys.key_versions`
One row per key (`kid`).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `kid` | text | NOT NULL UNIQUE | ID |
| `purpose` | text | NOT NULL CHECK in (signing, encryption) | OPS |
| `algorithm` | text | NOT NULL CHECK in (ES256, RS256, EdDSA, ECDH-ES+A256GCM) | OPS |
| `state` | text | NOT NULL CHECK in (Generated, Active, Retiring, Retired, Revoked, Destroyed) | OPS |
| `public_jwk` | jsonb | NOT NULL | PUB |
| `vault_ref` | text | NOT NULL (OpenBao path or key name) | SECRET |
| `activate_at` | timestamptz | NULL | OPS |
| `retire_at` | timestamptz | NULL | OPS |
| `retired_at` | timestamptz | NULL | OPS |
| `revoked_at` | timestamptz | NULL | OPS |
| `revoked_reason` | text | NULL | OPS |
| `destroyed_at` | timestamptz | NULL | OPS |

**Indexes and constraints:** unique `(organization_id, purpose, algorithm)` WHERE `state = 'Active'` (exactly one Active key); `(organization_id, state)`.

### `keys.key_events`
Lifecycle history (append-only).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `kid` | text | NOT NULL | ID |
| `event` | text | NOT NULL (generated, activated, retiring, retired, revoked, destroyed, rotated) | OPS |
| `actor_id` | uuid | NULL | ID |
| `reason` | text | NULL | OPS |
| `at` | timestamptz | NOT NULL | OPS |

Append-only.

### `keys.key_policies`
Rotation policy per organization.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `organization_id` | uuid | PK | ID |
| `rotation_days` | integer | NOT NULL DEFAULT 90 | OPS |
| `overlap_hours` | integer | NOT NULL DEFAULT 24 | OPS |
| `validation_retention_hours` | integer | NOT NULL (longest token lifetime + 1 h) | OPS |
| `algorithms` | text[] | NOT NULL DEFAULT {ES256} | OPS |

### `keys.key_usage_daily`
Counts for the usage report (FR-KEY-005); no token content.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `organization_id` | uuid | NOT NULL | ID |
| `kid` | text | NOT NULL | ID |
| `day` | date | NOT NULL | OPS |
| `application_id` | uuid | NULL | ID |
| `sign_count` | bigint | NOT NULL | OPS |

**Indexes and constraints:** PK `(organization_id, kid, day, application_id)`.

### `keys.data_protection_keys`
ASP.NET Data Protection key ring, encrypted with an OpenBao Transit key (FR-KEY-006).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `friendly_name` | text | NOT NULL UNIQUE | OPS |
| `xml_encrypted` | bytea | NOT NULL | SECRET |
| `created_at` | timestamptz | NOT NULL | OPS |

Platform scope (shared by all organizations; the ring protects cookies and antiforgery tokens).

