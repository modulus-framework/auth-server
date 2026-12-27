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
| `legal_hold_reason` | text | NULL when not held; 1-500 characters; removed on release (FR-RLM-011) | OPS |
| `erasure_started_at` | timestamptz | NULL until erasure starts (FR-RLM-010); a trigger lets it be set only when `PendingDeletion`, due by the database's clock and not held, and then never changed; status stays `PendingDeletion` or becomes `Deleted`, and no hold is taken | OPS |

**Indexes and constraints:** unique `(slug)`, `(primary_hostname)`, `(issuer)`; `(status)`.

Platform scope: not RLS. `organization.status` is cached (Valkey plus in-memory) and invalidated by pub/sub on change (FR-RLM-004).

### `organizations.erasure_steps` (FR-RLM-010)
Besides the modules' data steps it holds `openbao-secrets` and `openbao-keys` (written by the operator's command) and `key-records`. When a row gets its `completed_at`, a trigger writes `organization.erasure.step_completed` (actor `system`, the organization as target, `step`, `items`) to the platform's audit trail. The final check clears `completed_at` of a step whose table has rows again, which is audited again when it completes.

One row per erasure step, written with its first batch (or on completion, if it had nothing to remove). Each batch adds to `items` in its own transaction; the step is complete once `completed_at` is set. Removed with the organization at completion.

| Column | Type | Constraints | Class |
|---|---|---|---|
| `organization_id` | uuid | PK part | ID |
| `step` | text | PK part; lower-case name | OPS |
| `items` | bigint | NOT NULL, >= 0: how many were removed | OPS |
| `completed_at` | timestamptz | NULL while the step is under way | OPS |

RLS. The platform role reads and deletes. `synvro_eraser` reads and inserts, only for the organization in `app.organization_id` and only once its erasure has started (`organizations.erasure_started`, the only thing that role can ask about the organizations table). `synvro_eraser` is created **without login**, never bypasses row-level security, is a member of no role and has nothing on the audit schema.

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


## Erasure inventory (FR-RLM-010)
"Can delete today" is as of 2026-11-30, before the erasure was built, read from the migration files. A new table with an organization column must be added here and to the erasure (AS-RLM-33).

| Where | What it holds | Can delete today | Decided |
|---|---|---|---|
| `organizations.organizations`, `organization_domains`, `provisioning_runs`, `owner_invitations`, `owner_recoveries`, `erasure_steps` | Name, hostnames, settings; **owner and recovery email addresses**, recovery reason and ticket | Yes (platform role) | Erase |
| `organizations.organization_tombstones`, `reserved_slugs` | Id, slug, hostnames, dates | n/a | Keep |
| `users.users`, `user_emails`, `password_credentials`, `known_browsers`, `password_history`, `lockout_notices` | **Personal data, password hashes** | Yes (the last three by cascade or grant) | Erase |
| `users.password_reset_tokens`, `invitation_tokens`, `registration_tokens` | Token hashes, **email addresses** | **No.** Their foreign key to `users` does not cascade, so they also block deleting the users | Erase |
| `mfa` (3 tables) | **Sealed authenticator secrets**, recovery code hashes, challenges | Yes | Erase |
| `sessions.sessions` | Session token hashes | **No** | Erase |
| `bff.sessions` | Console sessions, with their payload | Yes | Erase |
| `apps` (5 tables) | Clients, secret hashes, addresses | Yes (some by cascade) | Erase |
| `protocol.oidc_*` (4), `backchannel_logout_deliveries` | Authorizations, token entries and payloads, signed logout tokens | Yes | Erase |
| `protocol.consumed_tokens` | Used token ids | **No** | Erase |
| `authz` (3 tables) | Roles and assignments | Yes | Erase |
| `notify` (4 tables) | SMTP settings, templates, delivery history, **sealed unsent messages** | **No** | Erase |
| `keys.key_versions`, `key_events` | Public keys, wrapped data keys, key history | **No** | Erase, after the OpenBao keys are destroyed |
| `core.outbox_messages` | Event payloads, **including a copy of audit records** | Retention role only; no job uses it for this | Erase the organization's delivered rows. The `organization.deleted` row written at completion stays (id, slug, reservation date) |
| `core.idempotency_keys` | Stored responses of commands | Retention role only | Erase |
| `core.consumed_events` | Event and consumer ids; no organization column | Yes | Keep: ids only |
| `audit.audit_events`, `chain_heads`, `anchors` | The organization's hash chain: actor and target ids, role names, outcomes. The trigger copies no other free data except the reason of a platform-scope entry | **No**, by design | Keep |
| `audit.event_addresses` | **Client addresses** | Retention role; after 90 days anyway | Keep its own 90 day rule |
| `platform.*` | Platform administrators. The Platform Organization cannot be deleted (AS-RLM-17) | n/a | Not touched |
| `api.webhooks`, `webhook_deliveries` (added 2026-12-27) | Webhook addresses, secret references, delivery history | Yes, by the erasure step `webhooks` | Erase. The signing secrets in OpenBao are not written yet; the management API must add their destruction with them |
| OpenBao Transit `<organization>-<kid>` | Signing and wrapping keys | **No service** | Destroy (by the operator) |
| OpenBao KV `organizations/<id>/account-portal-client`, `…/console-client` | Client secrets, written by the web host | **No service** | Destroy (by the operator) |
| OpenBao KV `synvro/organizations/<id>/smtp` | SMTP password, put there by the operator | **No service** | Destroy (by the operator) |
| Valkey; memory of running hosts | Rate limit counters with client addresses; cached keys and settings | Expire by themselves | Leave to expire |
| Backups, logs, anchors off-host, mail already sent | Copies of the above | Outside the product | Not promised |
