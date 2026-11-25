# Data model: OIDC federation

Owned schema: **federation**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`. Column-level definitions below are the **implementation baseline**; the EF Core configuration and the first migration are generated from them, and any change goes through an expand/contract migration.

External identity provider configuration and links. Federation secrets live in OpenBao and are referenced, never stored. Outbound calls use the SSRF-safe fetcher.

## Common columns and rules
- Organization-owned tables carry `organization_id uuid NOT NULL` and the RLS policy template of module 000 (`organization_isolation`, `USING` and `WITH CHECK` on `organization_id`, `FORCE ROW LEVEL SECURITY`). Tables marked *(platform scope)* are not RLS and are reachable only through `PlatformScope` (ADR-002, spike S3).
- Mutable tables carry `created_at timestamptz NOT NULL DEFAULT now()`, `updated_at timestamptz NOT NULL`, `row_version integer NOT NULL DEFAULT 1` (optimistic concurrency, exposed as ETag). Append-only tables omit `updated_at` and `row_version`.
- Primary keys are UUIDv7 `id uuid` unless stated. Uniqueness that is per organization includes `organization_id` (so constraint errors cannot reveal another organization's data). All names are snake_case; all timestamps are UTC `timestamptz`.
- Classification: **ID** identifier, **PII** personal data (erasure and retention per ADR-018), **SECRET** (encrypted or hashed, never logged or returned), **PUB** public, **OPS** operational metadata.
- No cross-schema foreign keys (Constitution VIII); ids from other modules are plain `uuid` columns validated through that module's Contracts.

## Tables

### `federation.identity_providers`
Registered external IdPs.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `alias` | text | NOT NULL | ID |
| `display_name` | text | NOT NULL | OPS |
| `type` | text | NOT NULL CHECK in (oidc, google, entra, synvro) | OPS |
| `issuer` | text | NULL | OPS |
| `config_jsonb` | jsonb | NOT NULL (endpoints, scopes, JWKS URI; no secrets) | OPS |
| `client_id` | text | NOT NULL | OPS |
| `secret_ref` | text | NULL (OpenBao reference) | SECRET |
| `first_login_policy` | text | NOT NULL CHECK in (link-existing-after-verified-email, create, deny) | OPS |
| `enabled` | boolean | NOT NULL DEFAULT true | OPS |

**Indexes and constraints:** unique `(organization_id, alias)`.

### `federation.external_accounts`
Links between local users and external subjects.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL | ID |
| `idp_id` | uuid | NOT NULL | ID |
| `subject` | text | NOT NULL | PII |
| `linked_at` | timestamptz | NOT NULL | OPS |
| `last_login_at` | timestamptz | NULL | OPS |

**Indexes and constraints:** unique `(idp_id, subject)`; `(organization_id, user_id)`.

### `federation.idp_mappers`
Claim mappers (protected local attributes cannot be overridden, FR-FED-006).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `idp_id` | uuid | NOT NULL | ID |
| `source_claim` | text | NOT NULL | OPS |
| `target_attribute` | text | NOT NULL | OPS |
| `mode` | text | NOT NULL CHECK in (import, sync-on-login) | OPS |

### `federation.login_states`
In-flight federation logins (state, nonce, PKCE verifier).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `idp_id` | uuid | NOT NULL | ID |
| `state_hash` | bytea | NOT NULL UNIQUE | SECRET |
| `nonce_hash` | bytea | NOT NULL | SECRET |
| `code_verifier_enc` | bytea | NOT NULL | SECRET |
| `challenge_id` | uuid | NULL (009 login challenge) | ID |
| `expires_at` | timestamptz | NOT NULL (10 min) | OPS |
| `consumed_at` | timestamptz | NULL | OPS |

Single use: a replayed callback is rejected (AS-FED).

