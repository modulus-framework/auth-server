# Data model: MFA, TOTP and recovery codes

Owned schema: **mfa**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`. Column-level definitions below are the **implementation baseline**; the EF Core configuration and the first migration are generated from them, and any change goes through an expand/contract migration.

Authenticators of every method (TOTP now; email OTP R1.1; passkeys, phone OTP and push later) share the `authenticators` table behind the `IAuthenticator` contract (FR-MFA-008). Method-specific data is in `config_enc`. 009 owns `authn`.

## Common columns and rules
- Organization-owned tables carry `organization_id uuid NOT NULL` and the RLS policy template of module 000 (`organization_isolation`, `USING` and `WITH CHECK` on `organization_id`, `FORCE ROW LEVEL SECURITY`). Tables marked *(platform scope)* are not RLS and are reachable only through `PlatformScope` (ADR-002, spike S3).
- Mutable tables carry `created_at timestamptz NOT NULL DEFAULT now()`, `updated_at timestamptz NOT NULL`, `row_version integer NOT NULL DEFAULT 1` (optimistic concurrency, exposed as ETag). Append-only tables omit `updated_at` and `row_version`.
- Primary keys are UUIDv7 `id uuid` unless stated. Uniqueness that is per organization includes `organization_id` (so constraint errors cannot reveal another organization's data). All names are snake_case; all timestamps are UTC `timestamptz`.
- Classification: **ID** identifier, **PII** personal data (erasure and retention per ADR-018), **SECRET** (encrypted or hashed, never logged or returned), **PUB** public, **OPS** operational metadata.
- No cross-schema foreign keys (Constitution VIII); ids from other modules are plain `uuid` columns validated through that module's Contracts.

## Tables

### `mfa.authenticators`
One row per enrolled factor.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL | ID |
| `method_id` | text | NOT NULL (totp, email_otp, passkey, security_key, sms_otp, voice_otp, push) | OPS |
| `label` | text | NULL | OPS |
| `state` | text | NOT NULL CHECK in (Pending, Active, Disabled) | OPS |
| `config_enc` | bytea | NULL (method data: TOTP secret etc.; AES-256-GCM, organization data key in OpenBao Transit) | SECRET |
| `last_used_at` | timestamptz | NULL | OPS |
| `last_used_step` | bigint | NULL (TOTP replay protection) | OPS |
| `confirmed_at` | timestamptz | NULL | OPS |
| `failed_attempts` | integer | NOT NULL DEFAULT 0 | OPS |

**Indexes and constraints:** `(organization_id, user_id, method_id)`; unique `(user_id)` WHERE `method_id = 'totp' AND state <> 'Disabled'` (one TOTP at R1).

### `mfa.recovery_codes`
Single-use recovery codes (10, 80-bit).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL | ID |
| `set_id` | uuid | NOT NULL (regenerate invalidates the old set) | ID |
| `code_hash` | bytea | NOT NULL | SECRET |
| `used_at` | timestamptz | NULL | OPS |

**Indexes and constraints:** `(user_id, set_id)`.

### `mfa.trusted_browsers`
"Remember this browser" (convenience, not device trust).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL | ID |
| `token_hash` | bytea | NOT NULL UNIQUE | SECRET |
| `issued_at` | timestamptz | NOT NULL | OPS |
| `expires_at` | timestamptz | NOT NULL (max 30 d *(proposed)*) | OPS |
| `revoked_at` | timestamptz | NULL | OPS |
| `ua_hash` | bytea | NULL | OPS |

### `mfa.mfa_events`
History shown to administrators (FR-MFA-007). Append-only; no secrets.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `user_id` | uuid | NOT NULL | ID |
| `at` | timestamptz | NOT NULL | OPS |
| `event` | text | NOT NULL (enrolled, removed, reset, challenge_failed, recovery_used, trusted_browser_issued, trusted_browser_revoked) | OPS |
| `method_id` | text | NULL | OPS |
| `actor_id` | uuid | NULL | ID |

**Indexes and constraints:** `(organization_id, user_id, at DESC)`.

