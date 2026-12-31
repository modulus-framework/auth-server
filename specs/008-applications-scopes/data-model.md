# Data model: Applications and scopes

Owned schema: **apps**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`. Column-level definitions below are the **implementation baseline**; the EF Core configuration and the first migration are generated from them, and any change goes through an expand/contract migration.

Client identifiers are unique per organization, never per installation. Redirect URIs, post-logout URIs and origins are exact strings: https only, except loopback and registered native schemes; no wildcards anywhere (validated at write).

## Common columns and rules
- Organization-owned tables carry `organization_id uuid NOT NULL` and the RLS policy template of module 000 (`organization_isolation`, `USING` and `WITH CHECK` on `organization_id`, `FORCE ROW LEVEL SECURITY`). Tables marked *(platform scope)* are not RLS and are reachable only through `PlatformScope` (ADR-002, spike S3).
- Mutable tables carry `created_at timestamptz NOT NULL DEFAULT now()`, `updated_at timestamptz NOT NULL`, `row_version integer NOT NULL DEFAULT 1` (optimistic concurrency, exposed as ETag). Append-only tables omit `updated_at` and `row_version`.
- Primary keys are UUIDv7 `id uuid` unless stated. Uniqueness that is per organization includes `organization_id` (so constraint errors cannot reveal another organization's data). All names are snake_case; all timestamps are UTC `timestamptz`.
- Classification: **ID** identifier, **PII** personal data (erasure and retention per ADR-018), **SECRET** (encrypted or hashed, never logged or returned), **PUB** public, **OPS** operational metadata.
- No cross-schema foreign keys (Constitution VIII); ids from other modules are plain `uuid` columns validated through that module's Contracts.

## Tables

### `apps.applications`
Client registrations.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `client_id` | text | NOT NULL | ID |
| `name` | text | NOT NULL | OPS |
| `type` | text | NOT NULL CHECK in (web, spa, native, mobile, m2m, service, api) | OPS |
| `status` | text | NOT NULL CHECK in (Active, Disabled) | OPS |
| `first_party` | boolean | NOT NULL DEFAULT false | OPS |
| `consent_mode` | text | NOT NULL CHECK in (implicit, required, explicit-every-time) | OPS |
| `grant_types` | text[] | NOT NULL (no implicit, no password) | OPS |
| `settings_jsonb` | jsonb | NOT NULL DEFAULT '{}' (per-application policy) | OPS |
| `backchannel_logout_uri` | text | NULL (OIDC Back-Channel Logout 1.0; https, loopback http excepted; migration 0003) | OPS |
| `backchannel_logout_session_required` | boolean | NOT NULL DEFAULT false | OPS |

**Indexes and constraints:** unique `(organization_id, client_id)`.

### `apps.application_credentials`
Client credentials; at most two valid per application.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `application_id` | uuid | NOT NULL | ID |
| `kind` | text | NOT NULL CHECK in (secret, private_key_jwt) | OPS |
| `secret_hash` | bytea | NULL (HMAC-SHA-256 with `pepper_id`) | SECRET |
| `pepper_id` | smallint | NULL | OPS |
| `jwk` | jsonb | NULL (public key for private_key_jwt) | PUB |
| `state` | text | NOT NULL CHECK in (Active, Expiring, Expired, Revoked) | OPS |
| `expires_at` | timestamptz | NULL | OPS |
| `created_at` | timestamptz | NOT NULL | OPS |

**Indexes and constraints:** `(application_id, state)`.

### `apps.redirect_uris`
Registered redirect URIs.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `application_id` | uuid | NOT NULL | ID |
| `uri` | text | NOT NULL | OPS |

**Indexes and constraints:** unique `(application_id, uri)`.

### `apps.post_logout_uris`
Registered post-logout redirect URIs.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `application_id` | uuid | NOT NULL | ID |
| `uri` | text | NOT NULL | OPS |

**Indexes and constraints:** unique `(application_id, uri)`.

### `apps.allowed_origins`
Allowed CORS origins.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `application_id` | uuid | NOT NULL | ID |
| `origin` | text | NOT NULL | OPS |

**Indexes and constraints:** unique `(application_id, origin)`.

### `apps.scopes`
Scopes.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `name` | text | NOT NULL | ID |
| `display_name` | text | NULL | OPS |
| `description` | text | NULL | OPS |
| `consent_required` | boolean | NOT NULL DEFAULT false (AS-APP-09) | OPS |
| `created_at`, `updated_at` | timestamptz | NOT NULL DEFAULT now() | OPS |
| `row_version` | integer | NOT NULL DEFAULT 1 | OPS |

**Indexes and constraints:** unique `(organization_id, name)`. Built-in scopes are not stored; the code lists them.

### `apps.scope_claims`
Claim mappings of a scope (FR-APP-005, AS-APP-34 to 37; migration 0018). At most 10 per scope and 30 per organization.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `scope_id` | uuid | NOT NULL, references `apps.scopes`, deleted with it | ID |
| `position` | integer | NOT NULL (the order given) | OPS |
| `claim` | text | NOT NULL CHECK `^[a-z0-9_]{1,64}$` | OPS |
| `kind` | text | NOT NULL CHECK in (attribute, constant) | OPS |
| `attribute` | text | NULL; set for `attribute` | OPS |
| `value` | jsonb | NULL; a text, number or boolean for `constant` | OPS |

**Indexes and constraints:** unique `(organization_id, claim)`. A `constant` value goes into every token of the scope: it must not hold a secret.

### `apps.resources`
Resources (audiences, RFC 8707).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `identifier` | text | NOT NULL | ID |
| `name` | text | NOT NULL | OPS |
| `sensitive` | boolean | NOT NULL DEFAULT false (reference tokens, introspection) | OPS |

**Indexes and constraints:** unique `(organization_id, identifier)`.

### `apps.resource_scopes`
Scopes offered by a resource.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `resource_id` | uuid | NOT NULL | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `scope_name` | text | NOT NULL | OPS |

**Indexes and constraints:** PK `(resource_id, scope_name)`.

### `apps.application_scopes`
Scopes an application may request.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `application_id` | uuid | NOT NULL | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `scope_name` | text | NOT NULL | OPS |

**Indexes and constraints:** PK `(application_id, scope_name)`.

### `apps.application_history`
Change history (append-only; secrets excluded).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `application_id` | uuid | NOT NULL | ID |
| `at` | timestamptz | NOT NULL | OPS |
| `actor_id` | uuid | NULL | ID |
| `change_jsonb` | jsonb | NOT NULL (field names and before/after, secrets redacted) | OPS |

### `apps.application_usage_daily`
Usage counters.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `organization_id` | uuid | NOT NULL | ID |
| `application_id` | uuid | NOT NULL | ID |
| `day` | date | NOT NULL | OPS |
| `tokens_issued` | bigint | NOT NULL | OPS |
| `auth_requests` | bigint | NOT NULL | OPS |

**Indexes and constraints:** PK `(organization_id, application_id, day)`.

