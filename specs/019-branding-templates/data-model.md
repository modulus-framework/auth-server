# Data model: Branding and templates

Owned schema: **branding**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`. Column-level definitions below are the **implementation baseline**; the EF Core configuration and the first migration are generated from them, and any change goes through an expand/contract migration.

Email template text is not stored here: it lives in 003 (`notify.templates`) and is edited through 003 Contracts (`ITemplateStore`). Theme values are validated to typed tokens; there is no free-form CSS or JavaScript (FR-BRD-003).

## Common columns and rules
- Organization-owned tables carry `organization_id uuid NOT NULL` and the RLS policy template of module 000 (`organization_isolation`, `USING` and `WITH CHECK` on `organization_id`, `FORCE ROW LEVEL SECURITY`). Tables marked *(platform scope)* are not RLS and are reachable only through `PlatformScope` (ADR-002, spike S3).
- Mutable tables carry `created_at timestamptz NOT NULL DEFAULT now()`, `updated_at timestamptz NOT NULL`, `row_version integer NOT NULL DEFAULT 1` (optimistic concurrency, exposed as ETag). Append-only tables omit `updated_at` and `row_version`.
- Primary keys are UUIDv7 `id uuid` unless stated. Uniqueness that is per organization includes `organization_id` (so constraint errors cannot reveal another organization's data). All names are snake_case; all timestamps are UTC `timestamptz`.
- Classification: **ID** identifier, **PII** personal data (erasure and retention per ADR-018), **SECRET** (encrypted or hashed, never logged or returned), **PUB** public, **OPS** operational metadata.
- No cross-schema foreign keys (Constitution VIII); ids from other modules are plain `uuid` columns validated through that module's Contracts.

## Tables

### `branding.branding_settings`
Theme per organization.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `organization_id` | uuid | PK | ID |
| `theme_tokens_jsonb` | jsonb | NOT NULL (typed: colours as #rrggbb, sizes with units, font reference from the allow-list or an uploaded asset) | PUB |
| `terms_url` | text | NULL (https) | PUB |
| `privacy_url` | text | NULL (https) | PUB |
| `messages_jsonb` | jsonb | NOT NULL DEFAULT '{}' (per-locale override strings, escaped on output) | PUB |
| `font_ref` | text | NULL | OPS |
| `row_version` | integer | NOT NULL DEFAULT 1 | OPS |

### `branding.branding_assets`
Uploaded assets, served path-scoped per organization.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `kind` | text | NOT NULL CHECK in (logo, favicon, background, font) | OPS |
| `content_type` | text | NOT NULL CHECK in (image/png, image/webp, image/svg+xml, font/woff2) | OPS |
| `size_bytes` | integer | NOT NULL CHECK (size_bytes <= 1048576) | OPS |
| `sha256` | bytea | NOT NULL | OPS |
| `storage_ref` | text | NOT NULL | OPS |
| `created_at` | timestamptz | NOT NULL | OPS |

SVG is sanitised before storage; content type is sniffed server-side; another organization's asset URL returns 404 (AS-BRD-02).

