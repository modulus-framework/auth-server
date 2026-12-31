# Data model: Consent

Owned schema: **consent**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`. Column-level definitions below are the **implementation baseline**; the EF Core configuration and the first migration are generated from them, and any change goes through an expand/contract migration.



## Common columns and rules
- Organization-owned tables carry `organization_id uuid NOT NULL` and the RLS policy template of module 000 (`organization_isolation`, `USING` and `WITH CHECK` on `organization_id`, `FORCE ROW LEVEL SECURITY`). Tables marked *(platform scope)* are not RLS and are reachable only through `PlatformScope` (ADR-002, spike S3).
- Mutable tables carry `created_at timestamptz NOT NULL DEFAULT now()`, `updated_at timestamptz NOT NULL`, `row_version integer NOT NULL DEFAULT 1` (optimistic concurrency, exposed as ETag). Append-only tables omit `updated_at` and `row_version`.
- Primary keys are UUIDv7 `id uuid` unless stated. Uniqueness that is per organization includes `organization_id` (so constraint errors cannot reveal another organization's data). All names are snake_case; all timestamps are UTC `timestamptz`.
- Classification: **ID** identifier, **PII** personal data (erasure and retention per ADR-018), **SECRET** (encrypted or hashed, never logged or returned), **PUB** public, **OPS** operational metadata.
- No cross-schema foreign keys (Constitution VIII); ids from other modules are plain `uuid` columns validated through that module's Contracts.

## Tables

### `consent.user_consents`
Consent granted by a user to an application (granted scopes, distinct from requested).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL | ID |
| `application_id` | uuid | NOT NULL | ID |
| `granted_scopes` | text[] | NOT NULL | OPS |
| `approved_scopes` | text[] | NOT NULL DEFAULT '{}'; the granted scopes the person ticked on the screen (AS-CNS-06, AS-CNS-08) | OPS |
| `granted_at` | timestamptz | NOT NULL | OPS |
| `expires_at` | timestamptz | NULL | OPS |
| `revoked_at` | timestamptz | NULL | OPS |
| `revoked_by` | uuid | NULL | ID |

**Indexes and constraints:** unique `(organization_id, user_id, application_id)` WHERE `revoked_at IS NULL`; `(organization_id, application_id)`.

Revoking a consent publishes `consent.revoked`, which 007 uses to revoke dependent refresh-token families.

