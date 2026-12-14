# Data model: Users and credentials

Owned schema: **users**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`. Column-level definitions below are the **implementation baseline**; the EF Core configuration and the first migration are generated from them, and any change goes through an expand/contract migration.

Username is unique per organization case-insensitively; a verified email is unique per organization. Deleted users are anonymised (PII removed) and a tombstone remains (ADR-018). Password hashes are Argon2id behind `IPasswordHasher` (ADR-004).

## Common columns and rules
- Organization-owned tables carry `organization_id uuid NOT NULL` and the RLS policy template of module 000 (`organization_isolation`, `USING` and `WITH CHECK` on `organization_id`, `FORCE ROW LEVEL SECURITY`). Tables marked *(platform scope)* are not RLS and are reachable only through `PlatformScope` (ADR-002, spike S3).
- Mutable tables carry `created_at timestamptz NOT NULL DEFAULT now()`, `updated_at timestamptz NOT NULL`, `row_version integer NOT NULL DEFAULT 1` (optimistic concurrency, exposed as ETag). Append-only tables omit `updated_at` and `row_version`.
- Primary keys are UUIDv7 `id uuid` unless stated. Uniqueness that is per organization includes `organization_id` (so constraint errors cannot reveal another organization's data). All names are snake_case; all timestamps are UTC `timestamptz`.
- Classification: **ID** identifier, **PII** personal data (erasure and retention per ADR-018), **SECRET** (encrypted or hashed, never logged or returned), **PUB** public, **OPS** operational metadata.
- No cross-schema foreign keys (Constitution VIII); ids from other modules are plain `uuid` columns validated through that module's Contracts.

## Tables

### `users.users`
Core user record.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `username` | citext | NOT NULL | PII |
| `status` | text | NOT NULL CHECK in (Pending, Active, Inactive, Locked, Suspended, Archived, Deleted) | OPS |
| `display_name` | text | NULL | PII |
| `locale` | text | NULL | OPS |
| `timezone` | text | NULL | OPS |
| `attributes_jsonb` | jsonb | NOT NULL DEFAULT '{}', validated against the organization attribute schema | PII |
| `locked_until` | timestamptz | NULL (automatic, time-boxed) | OPS |
| `last_login_at` | timestamptz | NULL | OPS |
| `deleted_at` | timestamptz | NULL | OPS |
| `status_reason` | text | NULL | OPS |

**Indexes and constraints:** unique `(organization_id, username)`; `(organization_id, status)`; `(organization_id, id)` for cursor paging; prefix search: `(organization_id, lower(username) text_pattern_ops)`.

RLS: standard `organization_isolation` policy.

### `users.user_emails`
Email addresses of a user.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL | ID |
| `email` | text | NOT NULL | PII |
| `email_normalized` | text | NOT NULL (lower-case, NFKC) | PII |
| `is_primary` | boolean | NOT NULL | OPS |
| `verified_at` | timestamptz | NULL | OPS |

**Indexes and constraints:** unique `(organization_id, email_normalized)` WHERE `verified_at IS NOT NULL`; unique `(user_id)` WHERE `is_primary`.

### `users.user_phones`
Phone numbers (E.164); SMS delivery is R2 (spec 104).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL | ID |
| `e164` | text | NOT NULL | PII |
| `verified_at` | timestamptz | NULL | OPS |
| `is_primary` | boolean | NOT NULL | OPS |

**Indexes and constraints:** unique `(organization_id, e164)` WHERE verified.

### `users.password_credentials`
Current password hash.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `user_id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `hash` | text | NOT NULL (self-describing Argon2id/PBKDF2/bcrypt string) | SECRET |
| `algorithm` | text | NOT NULL | OPS |
| `needs_rehash` | boolean | NOT NULL DEFAULT false | OPS |
| `changed_at` | timestamptz | NOT NULL; when the password was set (converting a stored hash keeps it, AS-USR-45); expiry counts from it | OPS |
| `must_change` | boolean | NOT NULL DEFAULT false; the password is replaced before the next password sign-in completes (migration 0013) | OPS |
| `failed_attempts` | integer | NOT NULL DEFAULT 0 | OPS |
| `last_failed_at` | timestamptz | NULL | OPS |

Lockout counters are also kept in Valkey (ADR-009); PostgreSQL is authoritative for `locked_until`.

### `users.password_change_challenges`
The step between a completed sign-in and its session when the password must be replaced (FR-USR-003, AS-USR-39, 40; migration 0013).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `token_hash` | bytea | PK; SHA-256 of the browser's one-time value | SECRET |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL; FK, deleted with the user | ID |
| `amr` | text[] | NOT NULL; how the person authenticated before the step | OPS |
| `password_changed_at` | timestamptz | NOT NULL; the password's `changed_at` when the step began, the step is void if it differs | OPS |
| `user_version` | integer | NOT NULL; the user's version when the step began, the step is void if it differs | OPS |
| `created_at` | timestamptz | NOT NULL | OPS |
| `expires_at` | timestamptz | NOT NULL (`created_at` + 5 minutes) | OPS |

**Indexes:** `(user_id)`. A new step replaces the user's earlier one, and completing a step removes it. Row-level security as the other tables; no platform-scope access; erased with the organization.

### `users.known_browsers`
Browsers that completed a sign-in to an account (FR-USR-004, AS-USR-24 to 26).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `user_id` | uuid | PK with `token_hash`; FK, deleted with the user | ID |
| `token_hash` | bytea | SHA-256 of the browser's random value for this account | SECRET |
| `organization_id` | uuid | NOT NULL | ID |
| `failed_attempts` | integer | NOT NULL DEFAULT 0 | OPS |
| `locked_until` | timestamptz | NULL | OPS |
| `created_at` | timestamptz | NOT NULL (the sign-in that made this value) | OPS |
| `expires_at` | timestamptz | NOT NULL (`created_at` + 90 days) | OPS |

At most 20 rows per account. Lapsed rows are removed at the account's next completed sign-in; a password reset removes all of them. Row-level security as the other tables; no platform-scope access.

### `users.lockout_notices`
The last temporary lock of each type that the user was told about by email (FR-USR-004, AS-USR-27 to 29; migration 0007).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `user_id` | uuid | PK with `lock_type`; FK, deleted with the user | ID |
| `lock_type` | text | NOT NULL CHECK in (account_password, known_browser_password, second_step) | OPS |
| `organization_id` | uuid | NOT NULL | ID |
| `event_id` | uuid | NOT NULL (the lock event that was told, so its handling can be repeated) | ID |
| `locked_at` | timestamptz | NOT NULL (start of that lock; no further email of the type for 24 hours from it) | OPS |

At most one row per user and type. Row-level security as the other tables; no platform-scope access.

**Not in the database:** the breached-password list (FR-USR-003) is the operator's file, read by the web host; nothing of it is stored.

### `users.password_history`
Earlier hashes, to block reuse of the last N passwords, the current one included (N = 5, up to 24 per organization): at most N − 1 rows per user.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL | ID |
| `hash` | text | NOT NULL | SECRET |
| `replaced_at` | timestamptz | NOT NULL | OPS |

**Indexes and constraints:** `(user_id, replaced_at DESC)`.

### `users.verification_tokens`
Single-use email verification (24 h) and password reset (1 h) tokens.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL | ID |
| `purpose` | text | NOT NULL CHECK in (verify_email, reset_password, change_email) | OPS |
| `token_hash` | bytea | NOT NULL UNIQUE | SECRET |
| `expires_at` | timestamptz | NOT NULL | OPS |
| `used_at` | timestamptz | NULL | OPS |

**Indexes and constraints:** `(organization_id, user_id, purpose)`.

### `users.attribute_schemas`
Custom attribute definitions per organization (FR-USR-005).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `organization_id` | uuid | PK | ID |
| `schema_jsonb` | jsonb | NOT NULL (name, type, required, PII flag, unique, max length) | OPS |
| `version` | integer | NOT NULL | OPS |

### `users.user_jobs`
Async import, export and data-export jobs.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `kind` | text | NOT NULL CHECK in (import, export, data_export) | OPS |
| `status` | text | NOT NULL CHECK in (Queued, Running, Completed, Failed, Expired) | OPS |
| `requested_by` | uuid | NOT NULL | ID |
| `dry_run` | boolean | NOT NULL DEFAULT false | OPS |
| `result_ref` | text | NULL (storage reference, single download) | OPS |
| `error_report_ref` | text | NULL | OPS |
| `created_at` | timestamptz | NOT NULL | OPS |
| `completed_at` | timestamptz | NULL | OPS |

Imports are capped at 10 000 rows per job.

### `users.deletion_requests`
Account deletion grace (FR-USR-009).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `user_id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `requested_at` | timestamptz | NOT NULL | OPS |
| `scheduled_for` | timestamptz | NOT NULL (default +14 d *(proposed)*) | OPS |
| `cancelled_at` | timestamptz | NULL | OPS |
| `completed_at` | timestamptz | NULL; set in the transaction that removes the data | OPS |

### `users.data_exports`
Only the fact that an export was asked for; the document is built on download and never stored.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL | ID |
| `requested_at` | timestamptz | NOT NULL | OPS |
| `expires_at` | timestamptz | NOT NULL (24 h) | OPS |

### Tombstone
No separate table: the `users.users` row stays, emptied, with status `Deleted` and `deleted_at`; its address and credential rows are overwritten (the hosts may not delete them, FR-FND-009). Audit rows reference the id only.

