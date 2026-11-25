# Data model: OIDC / OAuth 2.0 protocol

Owned schema: **protocol**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`. Column-level definitions below are the **implementation baseline**; the EF Core configuration and the first migration are generated from them, and any change goes through an expand/contract migration.

OpenIddict stores use **custom entity types carrying `organization_id`** (ADR-003 option a). The exact column set follows the OpenIddict release confirmed in spike S1; the list below is the intended shape. Entity caching must be disabled or keyed by organization (S1 hypothesis 3). OpenIddict packages are referenced only from this module's Infrastructure project.

## Common columns and rules
- Organization-owned tables carry `organization_id uuid NOT NULL` and the RLS policy template of module 000 (`organization_isolation`, `USING` and `WITH CHECK` on `organization_id`, `FORCE ROW LEVEL SECURITY`). Tables marked *(platform scope)* are not RLS and are reachable only through `PlatformScope` (ADR-002, spike S3).
- Mutable tables carry `created_at timestamptz NOT NULL DEFAULT now()`, `updated_at timestamptz NOT NULL`, `row_version integer NOT NULL DEFAULT 1` (optimistic concurrency, exposed as ETag). Append-only tables omit `updated_at` and `row_version`.
- Primary keys are UUIDv7 `id uuid` unless stated. Uniqueness that is per organization includes `organization_id` (so constraint errors cannot reveal another organization's data). All names are snake_case; all timestamps are UTC `timestamptz`.
- Classification: **ID** identifier, **PII** personal data (erasure and retention per ADR-018), **SECRET** (encrypted or hashed, never logged or returned), **PUB** public, **OPS** operational metadata.
- No cross-schema foreign keys (Constitution VIII); ids from other modules are plain `uuid` columns validated through that module's Contracts.

## Tables

### `protocol.applications`
OpenIddict application record (mirror of `apps.applications`, FR-APP-007).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `client_id` | text | NOT NULL | ID |
| `client_secret_hash` | text | NULL | SECRET |
| `type` | text | NOT NULL (confidential, public) | OPS |
| `consent_type` | text | NULL | OPS |
| `display_name` | text | NULL | OPS |
| `permissions` | jsonb | NOT NULL | OPS |
| `redirect_uris` | jsonb | NOT NULL | OPS |
| `post_logout_redirect_uris` | jsonb | NOT NULL | OPS |
| `requirements` | jsonb | NOT NULL (PKCE required) | OPS |
| `properties` | jsonb | NULL | OPS |
| `concurrency_token` | text | NULL | OPS |

**Indexes and constraints:** unique `(organization_id, client_id)` (BRS-v1.1 A-03).

### `protocol.authorizations`
Permanent authorizations.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `application_id` | uuid | NOT NULL | ID |
| `subject` | text | NOT NULL | ID |
| `session_id` | uuid | NULL | ID |
| `device_id` | uuid | NULL | ID |
| `status` | text | NOT NULL | OPS |
| `type` | text | NOT NULL | OPS |
| `scopes` | jsonb | NOT NULL | OPS |
| `creation_date` | timestamptz | NOT NULL | OPS |
| `properties` | jsonb | NULL | OPS |

**Indexes and constraints:** `(organization_id, subject, application_id, status)`.

### `protocol.scopes`
OpenIddict scope mirror of `apps.scopes`.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `name` | text | NOT NULL | OPS |
| `display_name` | text | NULL | OPS |
| `resources` | jsonb | NOT NULL | OPS |

**Indexes and constraints:** unique `(organization_id, name)`.

### `protocol.tokens`
Authorization codes, refresh tokens and reference access tokens (no token values stored; hashes and ids only in audit).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `application_id` | uuid | NOT NULL | ID |
| `authorization_id` | uuid | NULL | ID |
| `family_id` | uuid | NULL (refresh family) | ID |
| `session_id` | uuid | NULL | ID |
| `device_id` | uuid | NULL | ID |
| `subject` | text | NULL | ID |
| `type` | text | NOT NULL (authorization_code, refresh_token, access_token) | OPS |
| `status` | text | NOT NULL (Valid, Redeemed, Rejected, Revoked) | OPS |
| `reference_id` | text | NULL UNIQUE (reference tokens; hashed) | SECRET |
| `payload` | text | NULL (protected) | SECRET |
| `creation_date` | timestamptz | NOT NULL | OPS |
| `expiration_date` | timestamptz | NULL | OPS |
| `redemption_date` | timestamptz | NULL | OPS |

**Indexes and constraints:** `(organization_id, family_id)`; `(organization_id, session_id)`; `(expiration_date)` for the pruning job (runs per organization).

### `protocol.token_families`
Refresh-token families (rotation and reuse detection).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL | ID |
| `application_id` | uuid | NOT NULL | ID |
| `session_id` | uuid | NULL | ID |
| `device_id` | uuid | NULL | ID |
| `state` | text | NOT NULL CHECK in (Active, Revoked) | OPS |
| `created_at` | timestamptz | NOT NULL | OPS |
| `revoked_at` | timestamptz | NULL | OPS |
| `revoked_reason` | text | NULL (reuse_detected, session_revoked, device_revoked, consent_revoked, app_disabled, user_suspended) | OPS |

**Indexes and constraints:** `(organization_id, session_id)`; `(organization_id, device_id)`.

### `protocol.application_map`
Mapping between `apps.applications` and `protocol.applications` (kept in sync transactionally with a reconciliation job).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `organization_id` | uuid | NOT NULL | ID |
| `application_id` | uuid | NOT NULL (apps) | ID |
| `protocol_application_id` | uuid | NOT NULL | ID |

**Indexes and constraints:** PK `(organization_id, application_id)`.

