# Data model: Audit and security events

Owned schema: **audit**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`. Column-level definitions below are the **implementation baseline**; the EF Core configuration and the first migration are generated from them, and any change goes through an expand/contract migration.

The audit table is append-only with a per-scope hash chain (ADR-010). The application role has `INSERT, SELECT` only; partition drops use the retention role. Audit rows hold ids only and never secrets, tokens or key material; personal data is pseudonymised on erasure (ADR-018).

## Common columns and rules
- Organization-owned tables carry `organization_id uuid NOT NULL` and the RLS policy template of module 000 (`organization_isolation`, `USING` and `WITH CHECK` on `organization_id`, `FORCE ROW LEVEL SECURITY`). Tables marked *(platform scope)* are not RLS and are reachable only through `PlatformScope` (ADR-002, spike S3).
- Mutable tables carry `created_at timestamptz NOT NULL DEFAULT now()`, `updated_at timestamptz NOT NULL`, `row_version integer NOT NULL DEFAULT 1` (optimistic concurrency, exposed as ETag). Append-only tables omit `updated_at` and `row_version`.
- Primary keys are UUIDv7 `id uuid` unless stated. Uniqueness that is per organization includes `organization_id` (so constraint errors cannot reveal another organization's data). All names are snake_case; all timestamps are UTC `timestamptz`.
- Classification: **ID** identifier, **PII** personal data (erasure and retention per ADR-018), **SECRET** (encrypted or hashed, never logged or returned), **PUB** public, **OPS** operational metadata.
- No cross-schema foreign keys (Constitution VIII); ids from other modules are plain `uuid` columns validated through that module's Contracts.

## Tables

### `audit.audit_events`
Audit trail. Monthly partitions by `occurred_at`.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK (with `occurred_at`) | ID |
| `scope_key` | text | NOT NULL (`platform` or the organization id; chain scope) | ID |
| `organization_id` | uuid | NULL for platform events | ID |
| `seq` | bigint | NOT NULL (monotonic per scope_key) | OPS |
| `occurred_at` | timestamptz | NOT NULL | OPS |
| `actor_type` | text | NOT NULL CHECK in (user, platform_admin, application, system, break_glass) | OPS |
| `actor_id` | uuid | NULL | ID |
| `action` | text | NOT NULL (stable action code) | OPS |
| `target_type` | text | NULL | OPS |
| `target_id` | text | NULL | ID |
| `outcome` | text | NOT NULL CHECK in (success, failure, denied) | OPS |
| `correlation_id` | text | NOT NULL | OPS |
| `ip` | inet | NULL | PII |
| `data_jsonb` | jsonb | NOT NULL (redacted ids and field names; before/after without secrets) | OPS |
| `prev_hash` | bytea | NOT NULL | OPS |
| `hash` | bytea | NOT NULL (SHA-256 of `prev_hash` and canonical JSON) | OPS |

**As built (migration 0001, 2026-11-26):** also `hash_version`; `actor_type` also allows `anonymous` (first-run setup and other requests without a caller), and a service client is stored as `application`; `data_jsonb` keeps only `roles`, the `methods` of a sign-in, the fixed code of why one `failure` happened, and the `reason` of a platform-scope entry; `target_type` is `organization`, `user`, `client`, `application`, `role`, `key` or `notification_template` (also `session` for session records), and `target_id` that thing's id (a key's kid, a template's `key/locale`, a built-in role's name). A token its client revokes at `/connect/revoke` is recorded as `token.access.revoke` or `token.refresh.revoke`: the actor is that application and the target the user whose token it was, or for a client-credentials token the application itself. A change of someone's access targets that user or client and lists the role references in `roles` (after a replacement, the roles then held). No target: replacing the reserved names, a configuration import dry run, platform-scope entries and sign-ins that matched no account. `ip` is **not used** (a constraint keeps it empty); instead `ip_digest` (SHA-256 of the record's random value and the address, `hash_version` 2) and the table `audit.event_addresses`. User-agent hash is not captured yet. Monthly partitions for 2026 to 2035 and a default partition. A unique index must contain the partition key, so `(scope_key, seq)` is a plain index and the chain-head lock prevents a fork. The application role has `SELECT` only. Since migration 0007 (2026-11-30) the record `organization.erasure.step_completed` also keeps `step` (a constant of the code) and `items` (a count) (FR-RLM-010). Since migration 0013 (2026-12-31) `scope.create` and `scope.update` also keep `claims`, the claim and attribute names of the scope's mappings and never a value (FR-APP-005).

**Indexes and constraints:** unique `(scope_key, seq)`; `(organization_id, occurred_at DESC)`; `(organization_id, actor_id, occurred_at DESC)`; `(organization_id, action, occurred_at DESC)`.

**As built (migration 0006, 2026-11-28):** two more indexes, for searching by target and by correlation id. Building them blocks audited changes while it runs.

Organization-scoped rows follow RLS by `organization_id`; platform rows (NULL) are readable only in `PlatformScope`. Written in the same transaction as the change (Constitution V).

### `audit.event_addresses`
The client's address of a record, kept where it can be erased (owner decision 2026-11-26, migration 0003). Not part of the chain.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `event_id` | uuid | PK (the record's id) | ID |
| `scope_key` | text | NOT NULL | ID |
| `organization_id` | uuid | NULL for platform records | ID |
| `occurred_at` | timestamptz | NOT NULL | OPS |
| `ip` | inet | NOT NULL | PII |
| `salt` | bytea | NOT NULL, 32 bytes (244 random bits); erased with the address | PII |

RLS as `audit_events`. The application and platform roles read only. `synvro_retention` may read and delete, nothing else; the Worker uses it to delete addresses older than `Audit:ClientAddresses:RetentionDays` (index on `occurred_at`, migration 0005). A record written without a client (Worker, provisioning) has no row.

The address reaches the store as the transaction setting `app.client_ip`, never in the outbox payload. `audit.verify_chain` reports `address` when a kept address and value do not give the record's digest. It cannot tell an erasure from any other removal of an address.

### `audit.chain_heads`
Last hash per chain scope (serialises appends).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `scope_key` | text | PK | ID |
| `last_seq` | bigint | NOT NULL | OPS |
| `last_hash` | bytea | NOT NULL | OPS |
| `updated_at` | timestamptz | NOT NULL | OPS |

Appends take a row lock on the scope head, so a chain cannot fork.

### `audit.anchors`
Daily off-host anchor hashes (exported by the Worker).

**As built (migration 0004, 2026-11-27):** the copies that are compared are files outside the database (`{scope_key}_{yyyy-MM-dd}.json` in `Audit:Anchors:Directory`, holding version, scope, day, last sequence number, hash in hex and time of writing); this table records which were exported, so that a removed file is noticed. A row is added after its file, and a scope and day that has a row is never exported again. An organization reads its own rows; `synvro_platform` reads and adds; nobody but the owner changes or removes.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `day` | date | NOT NULL | OPS |
| `scope_key` | text | NOT NULL | ID |
| `last_seq` | bigint | NOT NULL | OPS |
| `anchor_hash` | bytea | NOT NULL | OPS |
| `exported_at` | timestamptz | NULL | OPS |

**Indexes and constraints:** PK `(day, scope_key)`.

### `audit.security_events`
Security event catalogue with severity. Monthly partitions.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK (with `occurred_at`) | ID |
| `organization_id` | uuid | NULL | ID |
| `occurred_at` | timestamptz | NOT NULL | OPS |
| `type` | text | NOT NULL (refresh_reuse_detected, lockout, new_device_login, device_access_denied, key_revoked, break_glass_granted, ...) | OPS |
| `severity` | text | NOT NULL CHECK in (info, low, medium, high, critical) | OPS |
| `subject_ref` | text | NULL | ID |
| `data_jsonb` | jsonb | NOT NULL (ids only) | OPS |

**Indexes and constraints:** `(organization_id, occurred_at DESC)`; `(organization_id, severity, occurred_at DESC)`.

**As built (migration 0009, 2026-12-25):** `organization_id` is NOT NULL (a record without an organization raises nothing); monthly partitions for 2026 to 2035 and a default. A trigger on `audit.audit_events` raises the events; the application and platform roles read only. `data_jsonb` holds `auditEventId` and, for a burst, `count`. Indexes: `(organization_id, occurred_at DESC, id DESC)` and `(organization_id, type, subject_ref, occurred_at)`; none on severity.

### `audit.retention_policies`
**As built (migration 0012, 2026-12-25):** `audit_retention.policies` with `audit_days` and `security_days` (null: kept forever, else at least 365) in place of `classes_jsonb`, plus `row_version`. `audit.chain_starts` (`scope_key`, `pruned_seq`, `pruned_hash`, `pruned_at`) records where a pruned chain begins.

Retention per data class with legal hold (platform floors apply).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `organization_id` | uuid | PK | ID |
| `classes_jsonb` | jsonb | NOT NULL (class → days; never below the platform floor) | OPS |
| `legal_hold` | boolean | NOT NULL DEFAULT false | OPS |
| `legal_hold_reason` | text | NULL | OPS |
| `updated_at` | timestamptz | NOT NULL | OPS |

### `audit.export_jobs`
**As built (migration 0011, 2026-12-25):** the table is `audit_export.jobs`, in its own schema so that the expiring and erasing roles get no way into `audit`. The result is `content` (bytes) in place of `result_ref`; filters have their own columns; `records`, `completed_at` and `expires_at` were added.

Asynchronous audit exports (themselves audited).

| Column | Type | Constraints | Class |
|---|---|---|---|
| `id` | uuid | PK | ID |
| `organization_id` | uuid | NOT NULL | ID |
| `requested_by` | uuid | NOT NULL | ID |
| `format` | text | NOT NULL CHECK in (csv, json) | OPS |
| `range_from` | timestamptz | NOT NULL | OPS |
| `range_to` | timestamptz | NOT NULL | OPS |
| `status` | text | NOT NULL CHECK in (Queued, Running, Completed, Failed, Expired) | OPS |
| `result_ref` | text | NULL | OPS |
| `created_at` | timestamptz | NOT NULL | OPS |

